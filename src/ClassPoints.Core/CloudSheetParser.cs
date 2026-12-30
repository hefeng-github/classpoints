using System.Net;
using System.Text.RegularExpressions;

namespace ClassPoints.Core;

/// <summary>云端识别解析结果：行列表 + 从卷面标题/日期猜出来的考试名称和日期。</summary>
public sealed record CloudSheetParseResult(
    IReadOnlyList<HandwrittenRow> Rows,
    string? SuggestedTitle,
    string? SuggestedDate);

/// <summary>
/// 百度云端 OCR 返回结果与 PaddleOCR-VL Markdown 的纯解析逻辑。
/// 全部放在 Core、不碰网络与 UI，方便用真实返回样本离线做单测。
/// </summary>
public static partial class CloudSheetParser
{
    private static readonly string[] NonNameWords =
    [
        "教学反思", "数学周练成绩单", "周练成绩单", "成绩单", "姓名", "学生姓名", "分数", "成绩", "得分",
        "参考成绩", "优秀成绩", "优异成绩", "及格成绩", "平均成绩", "本次测试", "难度适中", "难度偏难", "难度偏易",
        "家长", "在校学习", "扫描全能王", "印刷厂", "承印", "序号", "学号", "班级", "日期",
    ];

    // ---------------- 百度手写文字识别 JSON ----------------

    /// <summary>
    /// 解析百度 /rest/2.0/ocr/v1/handwriting 返回的 JSON。
    /// 成功返回带像素坐标的词块列表；失败返回中文错误说明（含免费额度用尽等可操作的提示）。
    /// </summary>
    public static (List<OcrToken>? Tokens, string? Error) ParseBaiduHandwritingJson(string json)
    {
        using var doc = System.Text.Json.JsonDocument.Parse(json);
        var root = doc.RootElement;
        if (root.ValueKind != System.Text.Json.JsonValueKind.Object)
            return (null, "云端返回格式不正确（不是 JSON 对象）。");

        if (root.TryGetProperty("error_code", out var ec) && ec.ValueKind == System.Text.Json.JsonValueKind.Number)
        {
            var code = ec.GetInt64();
            if (code != 0)
            {
                var msg = root.TryGetProperty("error_msg", out var em) ? em.GetString() ?? "" : "";
                return (null, FriendlyBaiduError(code, msg));
            }
        }

        var tokens = new List<OcrToken>();
        if (root.TryGetProperty("words_result", out var arr) && arr.ValueKind == System.Text.Json.JsonValueKind.Array)
        {
            foreach (var item in arr.EnumerateArray())
            {
                var text = item.TryGetProperty("words", out var w) && w.ValueKind == System.Text.Json.JsonValueKind.String
                    ? w.GetString() ?? "" : "";
                if (string.IsNullOrWhiteSpace(text)) continue;
                double left = 0, top = 0, width = 0, height = 0;
                if (item.TryGetProperty("location", out var loc) && loc.ValueKind == System.Text.Json.JsonValueKind.Object)
                {
                    if (loc.TryGetProperty("left", out var l) && l.ValueKind == System.Text.Json.JsonValueKind.Number) left = l.GetDouble();
                    if (loc.TryGetProperty("top", out var t) && t.ValueKind == System.Text.Json.JsonValueKind.Number) top = t.GetDouble();
                    if (loc.TryGetProperty("width", out var wd) && wd.ValueKind == System.Text.Json.JsonValueKind.Number) width = wd.GetDouble();
                    if (loc.TryGetProperty("height", out var h) && h.ValueKind == System.Text.Json.JsonValueKind.Number) height = h.GetDouble();
                }
                tokens.Add(new OcrToken(text, left, top, width, height));
            }
        }
        return (tokens, null);
    }

    public static string FriendlyBaiduError(long code, string msg) => code switch
    {
        6 => $"百度 OCR 接口未授权给当前应用（错误码 6）：{msg}。请到控制台「应用管理」确认勾选了对应接口。",
        17 or 19 => $"百度 OCR 免费额度已用完（错误码 {code}）。未开通后付费所以不会扣费；可换另一档识别引擎，或到控制台处理额度。",
        18 => $"百度 OCR 调用太频繁触发了 QPS 限制（错误码 18），稍等几秒再试即可。",
        4 => $"百度 OCR 服务当前繁忙（错误码 4），稍后重试即可。",
        216630 => $"图片里的手写文字太少或分辨率太低（错误码 {code}）：{msg}。",
        282004 or 282003 => $"百度 OCR 参数或图片格式不符（错误码 {code}）：{msg}。",
        282120 or 282121 => $"图片尺寸或文件大小不符合百度要求（错误码 {code}）：{msg}。",
        110 or 111 => "百度 access_token 无效或过期（程序会自动刷新重试，请稍后再点一次）。",
        _ => $"百度 OCR 返回错误 {code}：{msg}",
    };

    // ---------------- PaddleOCR-VL 任务 JSON ----------------

    public static string? ParsePaddleSubmitTaskId(string json, out string? error)
    {
        using var doc = System.Text.Json.JsonDocument.Parse(json);
        var root = doc.RootElement;
        if (root.TryGetProperty("error_code", out var ec) && ec.ValueKind == System.Text.Json.JsonValueKind.Number && ec.GetInt64() != 0)
        {
            error = FriendlyBaiduError(ec.GetInt64(),
                root.TryGetProperty("error_msg", out var em) ? em.GetString() ?? "" : "");
            return null;
        }
        if (root.TryGetProperty("result", out var res) && res.ValueKind == System.Text.Json.JsonValueKind.Object &&
            res.TryGetProperty("task_id", out var tid) && tid.ValueKind == System.Text.Json.JsonValueKind.String)
        {
            error = null;
            return tid.GetString();
        }
        error = "提交解析任务失败：百度没有返回 task_id。";
        return null;
    }

    public static (string Status, string? MarkdownUrl, string? ParseResultUrl, string? Error) ParsePaddleQueryJson(string json)
    {
        using var doc = System.Text.Json.JsonDocument.Parse(json);
        var root = doc.RootElement;
        if (root.TryGetProperty("error_code", out var ec) && ec.ValueKind == System.Text.Json.JsonValueKind.Number && ec.GetInt64() != 0)
        {
            var msg = root.TryGetProperty("error_msg", out var em) ? em.GetString() ?? "" : "";
            return ("failed", null, null, FriendlyBaiduError(ec.GetInt64(), msg));
        }
        if (!root.TryGetProperty("result", out var res) || res.ValueKind != System.Text.Json.JsonValueKind.Object)
            return ("failed", null, null, "查询解析进度时百度返回了空结果。");

        var status = res.TryGetProperty("status", out var st) ? st.GetString() ?? "" : "";
        string? mdUrl = res.TryGetProperty("markdown_url", out var mu) && mu.ValueKind == System.Text.Json.JsonValueKind.String
            ? mu.GetString() : null;
        string? jsUrl = res.TryGetProperty("parse_result_url", out var ju) && ju.ValueKind == System.Text.Json.JsonValueKind.String
            ? ju.GetString() : null;

        if (status == "failed" || status == "error")
        {
            string detail = res.TryGetProperty("task_error", out var te) ? te.ToString() : "";
            return ("failed", null, null, "PaddleOCR-VL 解析失败：" + (string.IsNullOrWhiteSpace(detail) ? "未知原因" : detail));
        }
        return (status, mdUrl, jsUrl, null);
    }

    /// <summary>当 markdown_url 不可用时，从 parse_result JSON 里提取各页 text / tables markdown 拼起来。</summary>
    public static string? ExtractMarkdownFromParseResultJson(string json)
    {
        using var doc = System.Text.Json.JsonDocument.Parse(json);
        if (!doc.RootElement.TryGetProperty("pages", out var pages) || pages.ValueKind != System.Text.Json.JsonValueKind.Array)
            return null;
        var parts = new List<string>();
        foreach (var page in pages.EnumerateArray())
        {
            if (page.TryGetProperty("text", out var text) && text.ValueKind == System.Text.Json.JsonValueKind.String &&
                !string.IsNullOrWhiteSpace(text.GetString()))
            {
                parts.Add(text.GetString()!);
                continue;
            }
            if (page.TryGetProperty("tables", out var tables) && tables.ValueKind == System.Text.Json.JsonValueKind.Array)
            {
                foreach (var t in tables.EnumerateArray())
                {
                    if (t.TryGetProperty("markdown", out var m) && m.ValueKind == System.Text.Json.JsonValueKind.String)
                        parts.Add(m.GetString() ?? "");
                }
            }
        }
        return parts.Count > 0 ? string.Join("\n", parts) : null;
    }

    // ---------------- PaddleOCR-VL Markdown 解析 ----------------

    public static CloudSheetParseResult ParsePaddleMarkdown(
        string markdown,
        IReadOnlyList<Student> students,
        BonusConvertMode mode = BonusConvertMode.Direct,
        double threshold = 60,
        int thresholdDelta = 5,
        double perPoints = 10,
        double coefficient = 1)
    {
        var active = students.Where(s => s.Active && s.DeletedAt is null).ToList();
        var rowsData = new List<(string Name, string ScoreText)>();
        string? title = null;
        string? date = null;

        var tableMatches = TableRegex().Matches(markdown);
        foreach (Match table in tableMatches)
        {
            var trs = TrRegex().Matches(table.Value);
            foreach (Match tr in trs)
            {
                var cells = CellRegex().Matches(tr.Value)
                    .Select(c => CleanCell(c.Groups[1].Value)).ToList();
                foreach (var c in cells)
                {
                    if (string.IsNullOrWhiteSpace(c)) continue;
                    if (title is null && IsTitleCell(c)) title = c;
                    date ??= ExtractDate(c);
                }
                CollectFromCells(cells, rowsData);
            }
        }

        // 管道表格（PaddleOCR-VL 有时输出 "| a | b |" 格式）
        if (rowsData.Count == 0 && markdown.Contains('|'))
        {
            foreach (var rawLine in markdown.Split('\n'))
            {
                var line = rawLine.Trim();
                if (!line.StartsWith('|')) continue;
                if (PipeSeparatorRegex().IsMatch(line)) continue;
                var cells = line.Trim('|').Split('|').Select(c => CleanCell(c)).ToList();
                foreach (var c in cells)
                {
                    if (title is null && IsTitleCell(c)) title = c;
                    date ??= ExtractDate(c);
                }
                CollectFromCells(cells, rowsData);
            }
        }

        // 非表格文本兜底：把 HTML 换成换行，逐行按空白或「中文+数字」拆
        if (rowsData.Count == 0)
        {
            var plain = HtmlTagRegex().Replace(markdown, " ");
            plain = WebUtility.HtmlDecode(plain);
            foreach (var rawLine in plain.Split('\n'))
            {
                var line = rawLine.Trim();
                if (line.Length == 0) continue;
                foreach (Match m in LinePairRegex().Matches(line))
                {
                    var n = m.Groups[1].Value.Trim();
                    if (title is null && IsTitleCell(n)) title = n;
                    date ??= ExtractDate(line);
                    if (IsNameCell(n)) rowsData.Add((NameNormalizer.Clean(HandwrittenSheetParser.StripLeadingSerial(n)), m.Groups[2].Value));
                }
            }
        }

        var rows = new List<HandwrittenRow>(rowsData.Count);
        foreach (var (name, scoreText) in rowsData)
        {
            var cleanName = NameNormalizer.Clean(HandwrittenSheetParser.StripLeadingSerial(name));
            if (cleanName.Length == 0 || NameNormalizer.IsLikelySummaryRow(cleanName)) continue;
            var row = new HandwrittenRow { RawName = cleanName, RawScoreText = scoreText };
            ApplyRosterMatch(row, active);

            double? score = TryParseScoreOnly(scoreText, out var s) ? s : null;
            row.Score = score;
            row.Delta = HandwrittenSheetParser.ConvertScore(score, mode, threshold, thresholdDelta, perPoints, coefficient);
            if (row.Kind != ScoreMatchKind.Matched) row.Include = false;
            else if (mode == BonusConvertMode.Threshold) row.Include = score >= threshold && row.Delta != 0;
            else row.Include = score is not null && row.Delta != 0;
            rows.Add(row);
        }

        // 同一学生在解析结果里出现多次：只保留第一行为已勾选，后面的取消勾选并提示
        var seenStudents = new HashSet<string>();
        foreach (var r in rows)
        {
            if (r.Matched is null) continue;
            if (!seenStudents.Add(r.Matched.Id))
            {
                r.Include = false;
                r.IsDuplicateOfEarlier = true;
            }
        }

        return new CloudSheetParseResult(rows, title, date);
    }

    private static void CollectFromCells(List<string> cells, List<(string, string)> into)
    {
        for (var i = 0; i < cells.Count; i++)
        {
            var c = HandwrittenSheetParser.StripLeadingSerial(cells[i].Trim());
            if (c.Length == 0) continue;
            if (PipeDashCellRegex().IsMatch(c)) continue;

            // 「李家辉105」「张三-3」「李四扣2」连写在一个格子里
            var comb = CombinedCellRegex().Match(c);
            if (comb.Success)
            {
                var nm = comb.Groups[1].Value;
                if (IsNameCell(nm))
                    into.Add((nm, HandwrittenSheetParser.CombineSignWord(comb.Groups[2].Value, comb.Groups[3].Value)));
                continue;
            }

            // 「姓名」格 + 相邻「分数/加减分」格（支持正负号、扣/加 前缀）
            if (IsNameCell(c) && i + 1 < cells.Count && TryParseScoreOnly(cells[i + 1], out _))
            {
                into.Add((c, cells[i + 1].Trim()));
                i++; // 吃掉分数格
            }
        }
    }

    /// <summary>明显的页眉页脚/评语噪声（不是学生姓名）。只按明确关键词判，绝不按字数一刀切丢长姓名。</summary>
    public static bool IsNonStudentNoise(string? rawName)
    {
        if (string.IsNullOrWhiteSpace(rawName)) return false;
        string[] marks = ["成绩单", "印刷厂", "承印", "扫描全能王", "都在用", "难度", "参考成绩", "优秀成绩", "优异成绩", "家长可", "在校学习", "教学反思", "本次测试"];
        return marks.Any(m => rawName.Contains(m, StringComparison.Ordinal));
    }

    private static bool IsNameCell(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return false;
        var s = HandwrittenSheetParser.StripLeadingSerial(raw.Trim());
        if (IsNonStudentNoise(s)) return false;
        if (s.Length < 2 || s.Length > 6) return false;
        // 涂改占位符（☰ 等）允许存在，但不能超过一半；至少要 2 个汉字
        var cjk = CountCjk(s);
        if (cjk < 2) return false;
        if (cjk < s.Length - 2 && s.Length - cjk > 2) return false;
        if (NameNormalizer.IsLikelySummaryRow(s)) return false;
        foreach (var w in NonNameWords)
            if (s.Contains(w, StringComparison.Ordinal)) return false;
        if (s.Contains("及以上") || s.Contains("难度") || s.Contains("测试") || s.Contains("反思") ||
            s.Contains("家长") || s.Contains("在校") || s.Contains("印刷") || s.Contains("扫描") ||
            s.Contains("周练") || s.Contains("考试") || s.Contains("练习") || s.Contains("成绩"))
            return false;
        return CjkOrMarkRegex().IsMatch(s);
    }

    private static bool IsTitleCell(string c)
    {
        var s = c.Trim();
        if (s.Length < 3 || s.Length > 24) return false;
        return s.Contains("成绩单") || s.Contains("成绩表") || s.Contains("考试") || s.Contains("周练") || s.Contains("测验");
    }

    private static string? ExtractDate(string cell)
    {
        var m = MonthDayRegex().Match(cell);
        if (!m.Success) return null;
        if (!int.TryParse(m.Groups[1].Value, out var mo) || !int.TryParse(m.Groups[2].Value, out var d)) return null;
        if (mo < 1 || mo > 12 || d < 1 || d > 31) return null;
        return $"{System.DateTime.Now.Year}-{mo:D2}-{d:D2}";
    }

    private static bool TryParseScoreOnly(string? raw, out double score)
    {
        score = 0;
        if (!HandwrittenSheetParser.TryParseOcrScore(raw, out var v)) return false;
        if (v is < -10000 or > 100000) return false;
        score = v;
        return true;
    }

    private static string CleanCell(string html)
    {
        var withSpace = BrRegex().Replace(html, " ");
        var noTags = HtmlTagRegex().Replace(withSpace, "");
        return Regex.Replace(WebUtility.HtmlDecode(noTags), @"\s+", " ").Trim();
    }

    private static int CountCjk(string s) => s.Count(c => c >= 0x4E00 && c <= 0x9FFF);

    // ---------------- 花名册近似纠错 ----------------

    /// <summary>
    /// 先用姓名匹配器的精确规则匹配；对不上时按花名册做保守的近似纠错：
    /// ① 去掉涂改符等非汉字后完全一致 → 直接纠正；
    /// ② 3 字及以上姓名编辑距离 = 1（形近字错一个，如「王云旋」vs「王云璇」）→ 仅当候选唯一时自动选上并标 IsFuzzyMatched；
    /// ③ 2 字短名只允许「子串包含」且只差 1 字（如「何雨」⊂「何雨绮」、「李辉」⊂「李家辉」）→ 防止「刘阳」错成「刘腾」这种乱配。
    /// 多个并列候选时交给 Candidates 由人工下拉选择，绝不瞎猜。
    /// </summary>
    public static void ApplyRosterMatch(HandwrittenRow row, IReadOnlyList<Student> activeStudents)
    {
        row.ApplyMatch(activeStudents);
        if (row.Kind is ScoreMatchKind.Matched or ScoreMatchKind.Summary or ScoreMatchKind.Duplicate)
            return;

        var rawCjk = OnlyCjk(row.RawName);
        if (rawCjk.Length < 2) return;

        var active = activeStudents.Where(s => s.Active && s.DeletedAt is null).ToList();

        // ① 去掉非汉字后完全等于某人的规范化姓名
        var exactCjk = active.Where(s => OnlyCjk(s.Name) == rawCjk).ToList();
        if (exactCjk.Count == 1)
        {
            AssignFuzzy(row, exactCjk[0]);
            return;
        }
        if (exactCjk.Count > 1)
        {
            row.Kind = ScoreMatchKind.Duplicate;
            row.Candidates = exactCjk;
            return;
        }

        // ②③ 候选打分：距离越小越靠前，取最小距离的并列集合
        var scored = new List<(Student Student, int Distance)>();
        foreach (var s in active)
        {
            var rosterCjk = OnlyCjk(s.Name);
            if (rosterCjk.Length < 2) continue;
            var d = Levenshtein(rawCjk, rosterCjk);
            var contained = rawCjk.Length != rosterCjk.Length &&
                            Math.Min(rawCjk.Length, rosterCjk.Length) >= 2 &&
                            (rosterCjk.Contains(rawCjk, StringComparison.Ordinal) ||
                             rawCjk.Contains(rosterCjk, StringComparison.Ordinal));

            bool eligible = d <= 1 && rawCjk.Length >= 3 && rosterCjk.Length >= 3
                            || contained && Math.Abs(rawCjk.Length - rosterCjk.Length) == 1;
            if (eligible) scored.Add((s, contained ? 0 : d));
        }

        if (scored.Count == 0) return;
        var min = scored.Min(x => x.Distance);
        var best = scored.Where(x => x.Distance == min).Select(x => x.Student).Distinct().ToList();
        if (best.Count == 1)
        {
            AssignFuzzy(row, best[0]);
        }
        else if (best.Count > 1)
        {
            row.Kind = ScoreMatchKind.Duplicate;
            row.Candidates = best;
        }
    }

    private static void AssignFuzzy(HandwrittenRow row, Student student)
    {
        row.Matched = student;
        row.Kind = ScoreMatchKind.Matched;
        row.IsFuzzyMatched = true;
        row.Candidates = new[] { student };
    }

    private static string OnlyCjk(string? s) =>
        s is null ? "" : new string(s.Where(c => c >= 0x4E00 && c <= 0x9FFF).ToArray());

    public static int Levenshtein(string a, string b)
    {
        if (a == b) return 0;
        if (a.Length == 0) return b.Length;
        if (b.Length == 0) return a.Length;
        var prev = new int[b.Length + 1];
        var cur = new int[b.Length + 1];
        for (var j = 0; j <= b.Length; j++) prev[j] = j;
        for (var i = 1; i <= a.Length; i++)
        {
            cur[0] = i;
            for (var j = 1; j <= b.Length; j++)
            {
                var cost = a[i - 1] == b[j - 1] ? 0 : 1;
                cur[j] = Math.Min(Math.Min(cur[j - 1] + 1, prev[j] + 1), prev[j - 1] + cost);
            }
            (prev, cur) = (cur, prev);
        }
        return prev[b.Length];
    }

    [GeneratedRegex("<table[^>]*>(.*?)</table>", RegexOptions.Singleline | RegexOptions.IgnoreCase)]
    private static partial Regex TableRegex();
    [GeneratedRegex("<tr[^>]*>(.*?)</tr>", RegexOptions.Singleline | RegexOptions.IgnoreCase)]
    private static partial Regex TrRegex();
    [GeneratedRegex("<t[dh][^>]*>(.*?)</t[dh]>", RegexOptions.Singleline | RegexOptions.IgnoreCase)]
    private static partial Regex CellRegex();
    [GeneratedRegex(@"<br\s*/?>", RegexOptions.IgnoreCase)]
    private static partial Regex BrRegex();
    [GeneratedRegex("<[^>]+>")]
    private static partial Regex HtmlTagRegex();
    [GeneratedRegex(@"^\|[\s:\-\|]+\|$")]
    private static partial Regex PipeSeparatorRegex();
    [GeneratedRegex(@"^-+$")]
    private static partial Regex PipeDashCellRegex();
    [GeneratedRegex(@"^([一-龥]{2,6}?)\s*(加|扣|减)?\s*([+\-－−—＋]?\d+(?:\.\d+)?)\s*分?$")]
    private static partial Regex CombinedCellRegex();
    [GeneratedRegex(@"^[+-]?\d+(?:\.\d+)?$")]
    private static partial Regex ScoreOnlyRegex();
    [GeneratedRegex(@"^[\p{IsCJKUnifiedIdeographs}·☰☱☲☳☴☵☶☷\-—~?]+$")]
    private static partial Regex CjkOrMarkRegex();
    [GeneratedRegex(@"([一-龥]{2,6}(?:☰*)[一-龥]{0,3})\s*[:：]?\s*((?:扣|减|加)\s*\d+(?:[.,。]\d+)?|[+\-－−—＋]\d+(?:[.,。]\d+)?|\d{2,3}(?:\.\d+)?)\s*分?")]
    private static partial Regex LinePairRegex();
    [GeneratedRegex(@"(?<!\d)(1[0-2]|[1-9])\s*[.月/-]\s*(3[01]|[12]\d|[1-9])(?!\d)\s*日?")]
    private static partial Regex MonthDayRegex();
}
