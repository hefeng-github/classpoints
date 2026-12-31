using System.Net;
using System.Text;
using System.Text.RegularExpressions;

namespace ClassPoints.Core;

/// <summary>
/// 把 OCR 返回（Paddle Markdown/HTML 表格、带坐标的词块）或老师直接粘贴的文本还原成 SheetGrid。
/// 产出的 SheetGrid 继续走 <see cref="AdvancedDatasetBuilder"/> 识别表头、姓名列和数值列。
/// </summary>
public static partial class AdvancedTableParser
{
    public static List<SheetGrid> FromMarkdown(string? markdown)
    {
        var result = new List<SheetGrid>();
        if (string.IsNullOrWhiteSpace(markdown)) return result;

        // 1) HTML <table>：支持 colspan / rowspan 展开
        var tableMatches = HtmlTableRegex().Matches(markdown);
        foreach (Match table in tableMatches)
        {
            var grid = ParseHtmlTable(table.Value);
            if (grid is not null) result.Add(grid);
        }
        if (result.Count > 0) return result;

        // 2) Markdown 管道表格 | 姓名 | 语文 | 数学 |
        var pipeRows = new List<List<string>>();
        foreach (var rawLine in SplitLines(markdown))
        {
            var line = rawLine.Trim();
            if (!line.Contains('|') || line.StartsWith("![", StringComparison.Ordinal)) continue;
            if (Regex.IsMatch(line, @"^[\s|:\-]+$")) continue;
            var cells = SplitPipeLine(line);
            if (cells.Count < 2) continue;
            pipeRows.Add(cells);
        }
        if (pipeRows.Count >= 2)
        {
            var g = BuildGrid("OCR表格", pipeRows);
            if (g.ColumnCount >= 2) result.Add(g);
        }
        if (result.Count > 0) return result;

        // 3) 纯文本行兜底
        var plain = HtmlTagRegex().Replace(markdown, " ");
        var g2 = FromPlainText(WebUtility.HtmlDecode(plain));
        if (g2.RowCount > 0 && g2.ColumnCount >= 2) result.Add(g2);
        return result;
    }

    private static SheetGrid? ParseHtmlTable(string htmlTable)
    {
        var values = new Dictionary<(int R, int C), string>();
        var occupied = new HashSet<(int R, int C)>();
        var trs = HtmlTrRegex().Matches(htmlTable);
        var rOut = 0;
        foreach (Match tr in trs)
        {
            var r = rOut++;
            var cursor = 0;
            foreach (Match td in HtmlCellRegex().Matches(tr.Value))
            {
                var attrs = td.Groups[1].Value;
                var text = CleanCell(td.Groups[2].Value);
                var colspan = ReadSpan(attrs, "colspan");
                var rowspan = ReadSpan(attrs, "rowspan");
                while (occupied.Contains((r, cursor))) cursor++;

                for (var rr = 0; rr < rowspan; rr++)
                {
                    for (var cc = 0; cc < colspan; cc++)
                    {
                        occupied.Add((r + rr, cursor + cc));
                        if (cc == 0) values[(r + rr, cursor + cc)] = text;
                        else values.TryAdd((r + rr, cursor + cc), "");
                    }
                }
                cursor += colspan;
            }
        }

        if (values.Count == 0) return null;
        var maxR = values.Keys.Max(k => k.R);
        var maxC = values.Keys.Max(k => k.C);
        if (maxC < 1) return null;

        var rows = new List<List<string>>();
        for (var r = 0; r <= maxR && r <= AdvancedDatasetBuilder.MaxRowsPerDataset + 20; r++)
        {
            var row = Enumerable.Range(0, Math.Min(maxC + 1, AdvancedDatasetBuilder.MaxColumnsPerDataset))
                .Select(c => values.TryGetValue((r, c), out var v) ? v : "")
                .ToList();
            while (row.Count > 1 && string.IsNullOrWhiteSpace(row[^1])) row.RemoveAt(row.Count - 1);
            if (row.All(string.IsNullOrWhiteSpace)) continue;
            rows.Add(row);
        }
        return rows.Count == 0 ? null : BuildGrid("OCR表格", rows);
    }

    private static int ReadSpan(string attrs, string name)
    {
        var m = Regex.Match(attrs, name + @"\s*=\s*[""']?(\d+)", RegexOptions.IgnoreCase);
        if (m.Success && int.TryParse(m.Groups[1].Value, out var v)) return Math.Clamp(v, 1, 50);
        return 1;
    }

    private static string CleanCell(string html)
    {
        var withSpace = BrRegex().Replace(html, " ");
        var noTags = HtmlTagRegex().Replace(withSpace, "");
        return Regex.Replace(WebUtility.HtmlDecode(noTags), @"\s+", " ").Trim();
    }

    private static List<string> SplitPipeLine(string line)
    {
        var s = line.Trim();
        if (s.StartsWith('|')) s = s[1..];
        if (s.EndsWith('|')) s = s[..^1];
        return s.Split('|').Select(c => c.Replace(@"\|", "|").Trim()).ToList();
    }

    public static SheetGrid FromTokens(IReadOnlyList<OcrToken> tokens, string name = "OCR识别")
    {
        var cleaned = new List<OcrToken>();
        foreach (var t in tokens)
        {
            if (string.IsNullOrWhiteSpace(t.Text) || t.Width < 0) continue;
            var text = t.Text.Trim();
            // 姓名和数字连成一个词（「张三86」「李四-2」）先拆开，避免进同一格
            var m = Regex.Match(text, @"^([^\d]{2,6}?)([+\-−－]?\d+(?:[.,。]\d+)?分?)$");
            if (m.Success && HandwrittenSheetParser.CountCjk(m.Groups[1].Value) >= 2)
            {
                var ratio = (double)m.Groups[1].Value.Length / Math.Max(1, m.Groups[1].Value.Length + m.Groups[2].Value.Length);
                cleaned.Add(t with { Text = m.Groups[1].Value, Width = t.Width * ratio });
                cleaned.Add(t with { Text = m.Groups[2].Value, X = t.X + t.Width * ratio, Width = t.Width * (1 - ratio) });
            }
            else cleaned.Add(t with { Text = text });
        }

        if (cleaned.Count == 0) return new SheetGrid(name, []);

        var heights = cleaned.Select(t => t.Height).Where(h => h > 0).OrderBy(h => h).ToList();
        var h = heights.Count > 0 ? heights[heights.Count / 2] : 24d;
        var yTol = Math.Max(h * 0.55, 8);

        // 按视觉行分组
        var lines = new List<List<OcrToken>>();
        var centers = new List<double>();
        foreach (var item in cleaned.OrderBy(t => t.CenterY).ThenBy(t => t.X))
        {
            var best = -1;
            for (var g = Math.Max(0, lines.Count - 4); g < lines.Count; g++)
            {
                if (Math.Abs(centers[g] - item.CenterY) <= yTol) { best = g; break; }
            }
            if (best < 0) { lines.Add([item]); centers.Add(item.CenterY); }
            else
            {
                lines[best].Add(item);
                centers[best] = lines[best].Average(t => t.CenterY);
            }
        }

        // 每行内合并紧邻的汉字碎片与游离加减号
        var mergedLines = new List<List<OcrToken>>();
        foreach (var line in lines)
        {
            var sorted = line.OrderBy(t => t.X).ToList();
            var row = new List<OcrToken>();
            for (var i = 0; i < sorted.Count; i++)
            {
                var cur = sorted[i];
                var curText = cur.Text.Trim();
                if (curText is "+" or "＋" or "-" or "－" or "−" or "扣" or "减" or "加" && i + 1 < sorted.Count)
                {
                    var next = sorted[i + 1];
                    if (next.X - (cur.X + cur.Width) < h * 1.2 && TryAnyNum(next.Text))
                    {
                        var sign = curText is "扣" or "减" or "-" or "－" or "−" ? "-" : "+";
                        cur = cur with { Text = sign + next.Text.TrimStart('+', '-'), Width = next.X + next.Width - cur.X };
                        row.Add(cur);
                        i++;
                        continue;
                    }
                }

                if (row.Count > 0)
                {
                    var prev = row[^1];
                    var gap = cur.X - (prev.X + prev.Width);
                    if (HandwrittenSheetParser.CountCjk(prev.Text) > 0 && HandwrittenSheetParser.CountCjk(cur.Text) > 0 &&
                        !TryAnyNum(prev.Text) && !TryAnyNum(cur.Text) && gap < h * 0.85)
                    {
                        row[^1] = prev with { Text = prev.Text + cur.Text, Width = cur.X + cur.Width - prev.X };
                        continue;
                    }
                }
                row.Add(cur with { Text = curText });
            }
            mergedLines.Add(row.OrderBy(t => t.X).ToList());
        }

        // 列锚点：优先用含「姓名」那一行的词块中心；没有则用全体词块中心聚类
        var nameHeaderLine = mergedLines.FirstOrDefault(l =>
            l.Count >= 2 && l.Any(t => NameNormalizer.NormalizeKey(t.Text) is "姓名" or "学生姓名" or "名字"));
        var anchors = new List<double>();
        if (nameHeaderLine is not null)
            anchors = nameHeaderLine.Select(t => t.X + t.Width / 2).OrderBy(x => x).ToList();
        else
        {
            var allCenters = mergedLines.SelectMany(l => l).Select(t => t.X + t.Width / 2).OrderBy(x => x).ToList();
            var groups = new List<List<double>>();
            var groupMean = new List<double>();
            var tol = Math.Max(h * 1.6, 28);
            foreach (var x in allCenters)
            {
                var idx = -1;
                for (var g = 0; g < groups.Count; g++)
                    if (Math.Abs(groupMean[g] - x) <= tol) { idx = g; break; }
                if (idx < 0) { groups.Add([x]); groupMean.Add(x); }
                else
                {
                    groups[idx].Add(x);
                    groupMean[idx] = groups[idx].Average();
                }
            }
            anchors = groupMean.OrderBy(x => x).ToList();
        }

        if (anchors.Count == 0) return new SheetGrid(name, []);
        if (anchors.Count > AdvancedDatasetBuilder.MaxColumnsPerDataset)
            anchors = anchors.Take(AdvancedDatasetBuilder.MaxColumnsPerDataset).ToList();

        var gridRows = new List<List<string>>();
        foreach (var line in mergedLines)
        {
            var cells = new List<string>(new string[anchors.Count]);
            for (var c = 0; c < cells.Count; c++) cells[c] = "";
            foreach (var t in line)
            {
                var cx = t.X + t.Width / 2;
                var bestCol = 0;
                var bestDist = double.MaxValue;
                for (var c = 0; c < anchors.Count; c++)
                {
                    var d = Math.Abs(cx - anchors[c]);
                    if (d < bestDist) { bestDist = d; bestCol = c; }
                }
                cells[bestCol] = string.IsNullOrEmpty(cells[bestCol]) ? t.Text : cells[bestCol] + " " + t.Text;
            }
            if (cells.All(string.IsNullOrWhiteSpace)) continue;
            gridRows.Add(cells);
        }

        return BuildGrid(name, gridRows);
    }

    public static SheetGrid FromPlainText(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return new SheetGrid("粘贴数据", []);
        var lines = SplitLines(text)
            .Select(l => l.Trim().TrimStart('#').Trim())
            .Where(l => l.Length > 0 && !l.StartsWith("![", StringComparison.Ordinal) && !(l.All(ch => ch is '*' or ' ')))
            .ToList();
        if (lines.Count == 0) return new SheetGrid("粘贴数据", []);

        // Excel 直接复制：制表符分隔
        if (lines.Count(l => l.Contains('\t')) >= Math.Max(1, lines.Count / 2))
        {
            var rows = lines.Select(l => l.TrimEnd('\r', '\n').Split('\t').Select(c => c.Trim()).ToList() as List<string>).ToList();
            return BuildGrid("粘贴数据", rows);
        }

        // CSV 逗号分隔
        if (lines.Count(l => l.Contains(',')) >= Math.Max(1, lines.Count / 2))
        {
            var parsed = CsvFile.ParseCsv(string.Join("\n", lines)).Select(r => r.ToList()).ToList();
            if (parsed.Count > 0 && parsed.Max(r => r.Count) >= 2) return BuildGrid("粘贴数据", parsed);
        }

        if (lines.Count(l => l.Contains('|')) >= Math.Max(1, lines.Count / 2))
        {
            var rows = lines.Where(l => !Regex.IsMatch(l, @"^[\s|:\-]+$")).Select(SplitPipeLine).ToList();
            if (rows.Count > 0) return BuildGrid("粘贴数据", rows);
        }

        // 空白分隔（兼容「王 芳 86」与「1. 张三 88」）
        var outRows = new List<List<string>>();
        foreach (var line in lines)
        {
            var tokens = Regex.Split(line, @"\s+").Where(t => t.Length > 0).ToList();
            var merged = new List<string>();
            for (var i = 0; i < tokens.Count; i++)
            {
                var t = tokens[i];
                // 独立的行序号（「序号」「1.」「12、」）直接丢掉，不进单元格：
                // 否则表头 3 列、数据剥完序号剩 2 列会整排错位
                if (t == "序号") continue;
                if ((Regex.IsMatch(t, @"^\d{1,3}[.、)]$") || Regex.IsMatch(t, @"^\d{1,3}$")) &&
                    i + 1 < tokens.Count && HandwrittenSheetParser.CountCjk(tokens[i + 1]) >= 1)
                {
                    continue;
                }
                if (merged.Count > 0 && i > 0 &&
                    HandwrittenSheetParser.CountCjk(tokens[i - 1]) == 1 &&
                    HandwrittenSheetParser.CountCjk(t) == 1 &&
                    HandwrittenSheetParser.CountCjk(merged[^1]) == 1)
                {
                    merged[^1] = merged[^1] + t;
                    continue;
                }
                merged.Add(t);
            }
            if (merged.Count > 0) outRows.Add(merged);
        }
        return BuildGrid("粘贴数据", outRows);
    }

    private static bool TryAnyNum(string? s) =>
        ScoreSheetParser.TryParseScore(s, out _) || HandwrittenSheetParser.TryParseOcrScore(s, out _);

    private static List<string> SplitLines(string text) =>
        text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n').ToList();

    private static SheetGrid BuildGrid(string name, List<List<string>> rows)
    {
        var colCount = rows.Count == 0 ? 0 : Math.Min(AdvancedDatasetBuilder.MaxColumnsPerDataset, rows.Max(r => r.Count));
        var normalized = new List<IReadOnlyList<string>>();
        foreach (var r in rows.Take(AdvancedDatasetBuilder.MaxRowsPerDataset + 20))
        {
            var cells = Enumerable.Range(0, colCount).Select(c => c < r.Count ? (r[c] ?? "").Trim() : "").ToList();
            while (cells.Count > 0 && string.IsNullOrWhiteSpace(cells[^1])) cells.RemoveAt(cells.Count - 1);
            if (cells.Count == 0 || cells.All(string.IsNullOrWhiteSpace)) continue;
            normalized.Add(cells);
        }
        return new SheetGrid(name, normalized);
    }

    [GeneratedRegex("<table\\b[^>]*>(.*?)</table>", RegexOptions.Singleline | RegexOptions.IgnoreCase)]
    private static partial Regex HtmlTableRegex();
    [GeneratedRegex("<tr\\b[^>]*>(.*?)</tr>", RegexOptions.Singleline | RegexOptions.IgnoreCase)]
    private static partial Regex HtmlTrRegex();
    [GeneratedRegex("<t[dh]\\b([^>]*)>(.*?)</t[dh]>", RegexOptions.Singleline | RegexOptions.IgnoreCase)]
    private static partial Regex HtmlCellRegex();
    [GeneratedRegex("<br\\s*/?>", RegexOptions.IgnoreCase)]
    private static partial Regex BrRegex();
    [GeneratedRegex("<[^>]+>")]
    private static partial Regex HtmlTagRegex();
}
