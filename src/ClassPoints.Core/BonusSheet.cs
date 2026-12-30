using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace ClassPoints.Core;

/// <summary>OCR 识别出的一个词块（像素坐标：左上角 X/Y + 宽高）。</summary>
public sealed record OcrToken(string Text, double X, double Y, double Width, double Height)
{
    public double CenterY => Y + Height / 2;
}

public enum BonusConvertMode
{
    /// <summary>识别出的数字原样作加减分（正加负扣）。</summary>
    Direct = 0,

    /// <summary>分数达到分数线加固定分，未达线默认不勾入。</summary>
    Threshold = 1,

    /// <summary>每满 N 分加 1 分（向下取整，85 每满 10 → 加 8）。</summary>
    PerPoints = 2,
}

/// <summary>手写成绩单转加分表格时的一行（名称文本可改、分值可改、匹配可重新跑）。</summary>
public sealed class HandwrittenRow
{
    public required string RawName { get; set; }
    public string RawScoreText { get; set; } = "";
    public double? Score { get; set; }
    public int Delta { get; set; }
    public bool Include { get; set; } = true;
    public Student? Matched { get; set; }
    public ScoreMatchKind Kind { get; set; }
    public IReadOnlyList<Student> Candidates { get; set; } = Array.Empty<Student>();

    /// <summary>按花名册近似纠正后匹配上的（例如识别「王云旋」→名单「王云璇」），界面需提醒人工核对。</summary>
    public bool IsFuzzyMatched { get; set; }

    /// <summary>本次识别里同一学生重复出现的后面几行（默认不勾选，防止重复入账）。</summary>
    public bool IsDuplicateOfEarlier { get; set; }

    public string DisplayScore => Score is double v ? v.ToString("0.#") : RawScoreText;

    /// <summary>深拷贝一行：核对弹窗取消时不把改动写回页面预览或识别结果（Student 本体只读可共享引用）。</summary>
    public HandwrittenRow Clone() => new()
    {
        RawName = RawName,
        RawScoreText = RawScoreText,
        Score = Score,
        Delta = Delta,
        Include = Include,
        Matched = Matched,
        Kind = Kind,
        Candidates = Candidates.ToArray(),
        IsFuzzyMatched = IsFuzzyMatched,
        IsDuplicateOfEarlier = IsDuplicateOfEarlier,
    };

    public void ApplyMatch(IReadOnlyList<Student> activeStudents)
    {
        IsFuzzyMatched = false;
        IsDuplicateOfEarlier = false;
        var key = NameNormalizer.NormalizeKey(RawName);
        var hits = activeStudents
            .Where(s => s.Active && s.DeletedAt is null && NameNormalizer.NormalizeKey(s.Name) == key)
            .ToList();
        Candidates = hits;
        if (hits.Count == 1)
        {
            Matched = hits[0];
            Kind = ScoreMatchKind.Matched;
        }
        else if (hits.Count > 1)
        {
            Matched = null;
            Kind = ScoreMatchKind.Duplicate;
        }
        else
        {
            Matched = null;
            Kind = NameNormalizer.IsLikelySummaryRow(RawName) ? ScoreMatchKind.Summary : ScoreMatchKind.Unmatched;
        }
    }
}

public static partial class HandwrittenSheetParser
{
    private static readonly string[] HeaderWords =
        ["姓名", "学生姓名", "名字", "分数", "成绩", "得分", "加减分", "序号", "学号"];

    /// <summary>
    /// 把 OCR 词块（像素坐标）还原成「姓名 + 分数」行，再交给 <see cref="ScoreSheetParser"/> 匹配学生。
    /// 支持单栏（张三 86）、双栏并排（张三 86 李四 92）、带序号（1 张三 86）、
    /// 以及 OCR 把姓名分数连成一个词（"张三86"）的情况；序号、表头、页码不会当成学生。
    /// </summary>
    public static List<HandwrittenRow> ParseTokens(
        IReadOnlyList<OcrToken> tokens,
        IReadOnlyList<Student> students,
        BonusConvertMode mode = BonusConvertMode.Direct,
        double threshold = 60,
        int thresholdDelta = 5,
        double perPoints = 10,
        double coefficient = 1)
    {
        var cleaned = tokens
            .Where(t => !string.IsNullOrWhiteSpace(t.Text) && t.Width >= 0)
            .ToList();

        var active = students.Where(s => s.Active && s.DeletedAt is null).ToList();
        var rows = new List<HandwrittenRow>();
        if (cleaned.Count == 0) return rows;

        // 1) 先把「张三86」这种连在一起的词拆成姓名块 + 数字块
        var pieces = new List<OcrToken>();
        foreach (var t0 in cleaned)
        {
            var stripped = StripLeadingSerial(t0.Text);
            if (string.IsNullOrWhiteSpace(stripped)) continue;
            var t = stripped != t0.Text.Trim() ? t0 with { Text = stripped } : t0;
            var text = t.Text.Trim();
            var norm = NameNormalizer.NormalizeKey(text);
            if (HeaderWords.Contains(norm)) continue;
            if (text is "|" or "│" or "┃" or "、" or "，") continue;

            var m = GluedNameScoreRegex().Match(text);
            if (m.Success && CountCjk(m.Groups[1].Value) >= 2)
            {
                var namePart = m.Groups[1].Value;
                var scorePart = CombineSignWord(m.Groups[2].Value, m.Groups[3].Value);
                var ratio = (double)namePart.Length / Math.Max(1, namePart.Length + scorePart.Length);
                pieces.Add(t with { Text = namePart, Width = t.Width * ratio });
                pieces.Add(t with
                {
                    Text = scorePart,
                    X = t.X + t.Width * ratio,
                    Width = t.Width * (1 - ratio),
                });
            }
            else
            {
                pieces.Add(t);
            }
        }

        if (pieces.Count == 0) return rows;

        // 2) 估行高：用中位数，不受大标题或小标点干扰
        var heights = pieces.Select(p => p.Height).Where(v => v > 0).OrderBy(v => v).ToList();
        var h = heights.Count > 0 ? heights[heights.Count / 2] : 24d;
        var tolerance = Math.Max(h * 0.55, 8);

        // 3) 按 Y 聚成视觉行，再按 X 排
        var groups = new List<List<OcrToken>>();
        var centers = new List<double>();
        foreach (var item in pieces.OrderBy(p => p.CenterY).ThenBy(p => p.X))
        {
            var best = -1;
            for (var g = Math.Max(0, groups.Count - 4); g < groups.Count; g++)
            {
                if (Math.Abs(centers[g] - item.CenterY) <= tolerance)
                {
                    best = g;
                    break;
                }
            }

            if (best < 0)
            {
                groups.Add([item]);
                centers.Add(item.CenterY);
            }
            else
            {
                groups[best].Add(item);
                centers[best] = groups[best].Average(x => x.CenterY);
            }
        }

        // 4) 每行内先合并被拆开的近邻中文字（"王" "小明" → "王小明"）和脱离数字的加减号
        var pairs = new List<(string Name, string ScoreText)>();
        foreach (var group in groups.Select((g, idx) => (g, idx)).OrderBy(x => centers[x.idx]))
        {
            var line = MergeLineTokens(group.g.OrderBy(t => t.X).ToList(), h);
            for (var i = 0; i < line.Count; i++)
            {
                var key = NameNormalizer.NormalizeKey(line[i].Text);
                if (HeaderWords.Contains(key)) continue;
                if (CountCjk(key) < 2 || IsLikelyNumber(line[i].Text)) continue;

                var name = NameNormalizer.Clean(StripLeadingSerial(line[i].Text));
                if (string.IsNullOrWhiteSpace(name)) continue;
                // 在下一个姓名块之前找第一个数字
                var rawScore = "";
                for (var j = i + 1; j < line.Count; j++)
                {
                    var nextKey = NameNormalizer.NormalizeKey(line[j].Text);
                    if (HeaderWords.Contains(nextKey)) break;
                    if (CountCjk(nextKey) >= 2 && !IsLikelyNumber(line[j].Text)) break;
                    if (TryParseOcrScore(line[j].Text, out _))
                    {
                        rawScore = line[j].Text.Trim();
                        break;
                    }
                }

                pairs.Add((name, rawScore));
            }
        }

        foreach (var (name, scoreText) in pairs)
        {
            if (string.IsNullOrWhiteSpace(name)) continue;
            var row = new HandwrittenRow { RawName = name, RawScoreText = scoreText };
            row.ApplyMatch(active);

            var parsedScore = TryParseOcrScore(scoreText, out var s) ? s : (double?)null;
            row.Score = parsedScore;
            if (row.Kind is ScoreMatchKind.Summary)
            {
                row.Include = false;
                row.Delta = 0;
            }
            else
            {
                row.Delta = ConvertScore(parsedScore, mode, threshold, thresholdDelta, perPoints, coefficient);
                if (mode == BonusConvertMode.Threshold && (parsedScore is null || parsedScore < threshold))
                    row.Include = false;
                if (row.Delta == 0 && mode != BonusConvertMode.Threshold) row.Include = false;
            }

            rows.Add(row);
        }

        return rows;
    }

    /// <summary>
    /// 把识别到的分数按老师选的换算规则折成加减分（整数）。
    /// <paramref name="coefficient"/> 为「分数系数」：先用「识别分 × 系数」得到有效分，再按规则换算（1 = 不乘系数）。
    /// </summary>
    public static int ConvertScore(double? score, BonusConvertMode mode, double threshold,
        int thresholdDelta, double perPoints, double coefficient = 1)
    {
        if (score is not double raw) return 0;
        var v = raw * (double.IsFinite(coefficient) ? coefficient : 1);
        return mode switch
        {
            BonusConvertMode.Threshold => v >= threshold ? thresholdDelta : 0,
            BonusConvertMode.PerPoints => perPoints <= 0 ? 0 : ClampInt(Math.Floor(v / perPoints)),
            _ => ClampInt(Math.Round(v, MidpointRounding.AwayFromZero)),
        };
    }

    private static int ClampInt(double v) =>
        double.IsNaN(v) || double.IsInfinity(v) ? 0 : (int)Math.Clamp(v, -100000, 100000);

    /// <summary>
    /// 去掉姓名前面的序号，如「1. 张三」「12、李四」「(3)王五」「8 张三」「12张三」→ 纯姓名。
    /// 只剥离开头 1~3 位数字序号格式，纯数字或纯姓名原样返回。
    /// </summary>
    public static string StripLeadingSerial(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "";
        var s = raw.Normalize(NormalizationForm.FormKC).Trim();
        for (var round = 0; round < 2; round++)
        {
            var before = s;
            // 带明确分隔符：1. / 12、 / 3: / 4- / 5)
            s = Regex.Replace(s, @"^\d{1,3}\s*[.、,，:：)）\-]\s*", "");
            // 括号序号：(1) 张三 或 (12)张三
            s = Regex.Replace(s, @"^\(\s*\d{1,3}\s*\)\s*", "");
            // 1~2 位数字紧贴汉字或空格后接汉字：12张三 / 12 张三
            s = Regex.Replace(s, @"^\d{1,2}\s*(?=[\u4e00-\u9fff]{2})", "");
            s = s.Trim();
            if (s == before) break;
        }
        return s;
    }

    /// <summary>把「扣/减/加」词与数字部分合成带符号分数字符串，供 TryParseOcrScore 解析。</summary>
    internal static string CombineSignWord(string signWord, string rawNum)
    {
        var n = (rawNum ?? "").Replace('－', '-').Replace('−', '-').Replace('—', '-').Replace('＋', '+').Trim();
        return signWord switch
        {
            "扣" or "减" => "-" + n.TrimStart('-', '+'),
            "加" => "+" + n.TrimStart('-', '+'),
            _ => n,
        };
    }

    private static List<OcrToken> MergeLineTokens(List<OcrToken> sorted, double h)
    {
        var result = new List<OcrToken>();
        for (var i = 0; i < sorted.Count; i++)
        {
            var t = sorted[i];
            var tText = t.Text.Trim();
            var isSignWord = tText is "扣" or "减" or "加" or "正" or "负" or "-" or "－" or "—" or "–" or "−" or "+" or "＋";

            // 孤立的符号字（扣 / 加 / - / + 等）紧跟数字：先合并成一个带符号分值词块
            if (isSignWord && i + 1 < sorted.Count)
            {
                var next = sorted[i + 1];
                var gapToNext = next.X - (t.X + t.Width);
                if (IsLikelyNumber(next.Text) && gapToNext < h * 1.5 && gapToNext > -h * 0.5)
                {
                    string merged;
                    if (tText is "扣" or "减" or "-" or "－" or "—" or "–" or "−")
                        merged = CombineSignWord("扣", next.Text);
                    else if (tText is "加" or "+" or "＋")
                        merged = "+" + next.Text.Trim().TrimStart('+');
                    else if (tText == "负")
                        merged = "-" + next.Text.Trim().TrimStart('-');
                    else
                        merged = next.Text.Trim();
                    result.Add(t with { Text = merged, Width = next.X + next.Width - t.X });
                    i++; // 吃掉数字词块
                    continue;
                }
            }

            // 孤立的符号字没配上数字：不当姓名（避免「张三」与后面的「扣」拼成「张三扣」）
            if (isSignWord) continue;

            if (result.Count > 0)
            {
                var prev = result[^1];
                var gap = t.X - (prev.X + prev.Width);
                var prevKey = NameNormalizer.NormalizeKey(prev.Text);
                var curKey = NameNormalizer.NormalizeKey(t.Text);

                // 相邻纯中文碎片且间距很小：是同一个名字被拆开了
                if (CountCjk(prevKey) >= 1 && CountCjk(curKey) >= 1 && gap < h * 1.0 &&
                    !IsLikelyNumber(prev.Text) && !IsLikelyNumber(t.Text))
                {
                    result[^1] = prev with { Text = prev.Text.Trim() + t.Text.Trim(), Width = t.X + t.Width - prev.X };
                    continue;
                }
            }

            result.Add(t);
        }
        return result;
    }

    private static bool IsLikelyNumber(string? raw) => TryParseOcrScore(raw, out _);

    /// <summary>容错解析手写 OCR 数字：支持「加3」「扣1」「+2」「-1」「5分」，修正常见识别混淆（O→0、l→1）。</summary>
    public static bool TryParseOcrScore(string? raw, out double score)
    {
        score = 0;
        if (string.IsNullOrWhiteSpace(raw)) return false;
        var s = raw.Normalize(NormalizationForm.FormKC).Trim();
        if (s.Length == 0) return false;

        s = s.Replace("分", "").Replace(" ", "");
        var sign = 1d;
        if (s.StartsWith("加") || s.StartsWith("正")) s = s[1..];
        else if (s.StartsWith("扣") || s.StartsWith("减") || s.StartsWith("负")) { sign = -1; s = s[1..]; }

        s = s.Replace("＋", "+").Replace("－", "-").Replace("−", "-").Replace("—", "-").Replace("–", "-")
            .Replace("。", ".").Replace("，", "").Replace(",", "");

        // 手写常见的后置负号（如「5-」）：识别成负数
        if (s.Length > 1 && s.EndsWith("-") && s.IndexOf('-') == s.Length - 1)
        {
            sign = -sign;
            s = s[..^1];
        }

        // 纯数字上下文里的字母混淆；带中文字的一律不当数字（避免把姓名字符硬掰成数字）
        if (s.Any(c => c is >= 'A' and <= 'Z' or >= 'a' and <= 'z'))
        {
            if (s.All(c => char.IsDigit(c) || c is '.' or '+' or '-'
                    or 'O' or 'o' or 'Q' or 'l' or 'I' or '|' or 'S'))
            {
                s = s.Replace('O', '0').Replace('o', '0').Replace('Q', '0')
                    .Replace('l', '1').Replace('I', '1').Replace('|', '1').Replace('S', '5');
            }
            else return false;
        }

        if (s.Length == 0) return false;
        if (double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var v))
        {
            score = v * sign;
            return true;
        }
        return false;
    }

    internal static int CountCjk(string s) => s.Count(c => c >= 0x2E80 && c <= 0x9FFF);

    [GeneratedRegex(@"^([^\d]{2,10}?)\s*(加|扣|减)?\s*([+\-－−—＋]?\d+(?:[.,。]\d+)?)\s*分?$", RegexOptions.CultureInvariant)]
    private static partial Regex GluedNameScoreRegex();
}

// ================= 表格导入加平时分 =================

public sealed record BonusSheetLayout(
    int HeaderRow,
    int NameColumn,
    int DeltaColumn,
    int NoteColumn,
    IReadOnlyList<ColumnOption> Columns);

public sealed class BonusRow
{
    public required string RawName { get; init; }
    public required string RawValue { get; init; }
    public string RawNote { get; init; } = "";
    public int Delta { get; set; }
    public bool ValidDelta { get; set; }
    public ScoreMatchKind Kind { get; set; }
    public Student? Matched { get; set; }
    public IReadOnlyList<Student> Candidates { get; set; } = Array.Empty<Student>();
    public bool Include { get; set; } = true;

    public string DeltaText => ValidDelta ? (Delta > 0 ? $"+{Delta}" : Delta.ToString()) : RawValue;
    public bool Importable => Include && Kind == ScoreMatchKind.Matched && Matched is not null && ValidDelta && Delta != 0;
}

public sealed class BonusParseResult
{
    public required BonusSheetLayout Layout { get; init; }
    public required IReadOnlyList<BonusRow> Rows { get; init; }

    public int MatchedCount => Rows.Count(r => r.Kind == ScoreMatchKind.Matched);
    public int ImportableCount => Rows.Count(r => r.Importable);
    public int TotalDelta => Rows.Where(r => r.Importable).Sum(r => r.Delta);
    public int PendingCount => Rows.Count(r =>
        r.Kind is not ScoreMatchKind.Summary && !r.Importable);

    public string SummaryText =>
        $"可入账 {ImportableCount} 人，合计 {(TotalDelta >= 0 ? "+" : "")}{TotalDelta} 分" +
        (PendingCount > 0 ? $" · {PendingCount} 行未勾入/待处理（未匹配或分值无效）" : "");
}

public static class BonusSheetParser
{
    private static readonly (string Key, int Priority)[] DeltaHeaders =
    [
        ("加减分", 0), ("加扣分", 0), ("奖扣分", 0), ("加分", 0), ("分值", 0), ("平时分", 0),
        ("分数", 1), ("得分", 1), ("成绩", 1), ("积分", 1), ("变动", 1),
    ];

    private static readonly string[] NoteHeaders = ["备注", "原因", "说明", "理由"];

    public static BonusSheetLayout DetectLayout(SheetGrid grid)
    {
        var headerRow = ScoreSheetParser.DetectHeaderRow(grid);
        var cols = Math.Max(1, grid.ColumnCount);
        var options = new List<ColumnOption>();
        for (var c = 0; c < cols; c++)
        {
            var sample = "";
            for (var r = headerRow + 1; r < grid.RowCount && r <= headerRow + 4; r++)
            {
                var v = grid.Cell(r, c).Trim();
                if (v.Length == 0) continue;
                sample = v.Length > 12 ? v[..12] : v;
                break;
            }
            options.Add(new ColumnOption(c, grid.Cell(headerRow, c).Trim(), sample));
        }

        var nameCol = -1;
        var deltaCol = -1;
        var noteCol = -1;
        var bestPriority = int.MaxValue;

        for (var c = 0; c < cols; c++)
        {
            var k = NameNormalizer.NormalizeKey(grid.Cell(headerRow, c));
            if (k is "姓名" or "学生姓名" or "学生" or "名字") nameCol = c;
            foreach (var (key, pri) in DeltaHeaders)
            {
                if (!k.Contains(key)) continue;
                if (pri < bestPriority || (pri == bestPriority && c > deltaCol))
                {
                    bestPriority = pri;
                    deltaCol = c;
                }
            }
            if (noteCol < 0 && NoteHeaders.Contains(k)) noteCol = c;
        }

        // 表头没认出分值列：姓名右边第一个能读出数字的列
        if (deltaCol < 0 && nameCol >= 0)
        {
            for (var c = nameCol + 1; c < cols; c++)
            {
                var any = Enumerable.Range(headerRow + 1, Math.Max(0, Math.Min(6, grid.RowCount - headerRow - 1)))
                    .Any(r => HandwrittenSheetParser.TryParseOcrScore(grid.Cell(r, c), out _));
                if (any) { deltaCol = c; break; }
            }
        }

        if (nameCol < 0) nameCol = 0;
        if (deltaCol < 0 || deltaCol == nameCol)
            deltaCol = cols > 1 && nameCol != 1 ? 1 : 0;

        // 没有表头（第一行就是「张三 5」）：HeaderRow 设 -1，从第 0 行开始读
        if (nameCol >= 0 && !string.IsNullOrWhiteSpace(grid.Cell(headerRow, nameCol)))
        {
            var looksLikeHeader = options[nameCol].Header.Contains("姓名") || options[nameCol].Header.Contains("学生");
            if (!looksLikeHeader)
            {
                var headerVals = Enumerable.Range(0, cols).Select(c => grid.Cell(headerRow, c).Trim()).ToList();
                var looksLikeData = headerVals.Any(v => HandwrittenSheetParser.TryParseOcrScore(v, out _)) &&
                                    HandwrittenSheetParser.CountCjk(NameNormalizer.NormalizeKey(headerVals[Math.Min(nameCol, cols - 1)])) >= 2;
                if (looksLikeData)
                {
                    return new BonusSheetLayout(-1, nameCol, deltaCol, noteCol, options);
                }
            }
        }

        return new BonusSheetLayout(headerRow, nameCol, deltaCol, noteCol, options);
    }

    public static BonusParseResult Parse(SheetGrid grid, IReadOnlyList<Student> students, BonusSheetLayout? layout = null)
    {
        layout ??= DetectLayout(grid);

        var items = new List<(string RawName, string RawValue, string Note)>();
        for (var r = layout.HeaderRow + 1; r < grid.RowCount; r++)
        {
            if (grid.IsRowEmpty(r)) continue;
            var name = grid.Cell(r, layout.NameColumn).Trim();
            var val = grid.Cell(r, layout.DeltaColumn).Trim();
            var note = layout.NoteColumn >= 0 ? grid.Cell(r, layout.NoteColumn).Trim() : "";
            if (name.Length == 0 && val.Length == 0) continue;
            items.Add((name, val, note));
        }

        // 姓名匹配借用成绩单那套（同名、汇总行、繁简/空格归一全部一致），分值先用加减分口径自己算。
        // 注意：不能把「扣2」直接塞给 ScoreSheetParser 的分数格 —— 它认不出会在姓名匹配前就跳过。
        // 解析出了加减分的就给纯数字；没解析出的给空串（走它的 Absent 分支，照样跑姓名匹配），最后统一归为 Invalid。
        var deltas = new List<(bool Has, int Delta)>(items.Count);
        var fakeRows = new List<IReadOnlyList<string>> { new[] { "姓名", "分数" } };
        foreach (var i in items)
        {
            var has = HandwrittenSheetParser.TryParseOcrScore(i.RawValue, out var num);
            var d = has ? (int)Math.Clamp(Math.Round(num, MidpointRounding.AwayFromZero), -100000, 100000) : 0;
            deltas.Add((has, d));
            fakeRows.Add(new[] { i.RawName, has ? d.ToString(System.Globalization.CultureInfo.InvariantCulture) : "" });
        }

        var parsed = ScoreSheetParser.Parse(
            new SheetGrid("bonus", fakeRows),
            students,
            new ScoreSheetLayout(0, 0, 1, [new ColumnOption(0, "姓名", ""), new ColumnOption(1, "分数", "")]));

        var rows = new List<BonusRow>(items.Count);
        for (var i = 0; i < items.Count; i++)
        {
            var src = parsed.Rows[i];
            var (hasDelta, delta) = deltas[i];

            var kind = src.Kind;
            if (kind is ScoreMatchKind.Matched or ScoreMatchKind.Absent)
                kind = hasDelta ? ScoreMatchKind.Matched : ScoreMatchKind.Invalid;   // 「缺考」「-」「abc」不是加减分

            var row = new BonusRow
            {
                RawName = items[i].RawName,
                RawValue = items[i].RawValue,
                RawNote = items[i].Note,
                Delta = delta,
                ValidDelta = hasDelta,
                Kind = kind,
                Matched = src.Matched,
                Candidates = src.Candidates,
                Include = kind is ScoreMatchKind.Matched && hasDelta && delta != 0,
            };
            rows.Add(row);
        }

        return new BonusParseResult { Layout = layout, Rows = rows };
    }
}
