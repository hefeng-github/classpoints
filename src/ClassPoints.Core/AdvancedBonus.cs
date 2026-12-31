using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace ClassPoints.Core;

public enum AdvancedSourceKind
{
    Spreadsheet = 0,
    Ocr = 1,
    TextPaste = 2,
    Manual = 3,
    Existing = 4,
}

public enum AdvancedMissingMode
{
    MissingAsZero = 0,
    IgnoreMissing = 1,
}

public enum AdvancedRoundMode
{
    AwayFromZero = 0,
    Floor = 1,
    Ceiling = 2,
}

public enum AdvancedConvertMode
{
    Direct = 0,
    ScaleOffset = 1,
    Threshold = 2,
    PerPoints = 3,
    /// <summary>按参照列（某表分数）的名次所在区间，采用不同的加减分算法。</summary>
    RankBands = 4,
}

public enum AdvancedRankOrder
{
    /// <summary>分数高者名次靠前（第 1 名最高分）。</summary>
    HighToLow = 0,
    /// <summary>分数低者名次靠前（适合扣分表、用时表等「越低越好」的数据）。</summary>
    LowToHigh = 1,
}

public enum AdvancedRankBandAction
{
    /// <summary>本段每人固定加/扣分（Value 为分值，可负）。</summary>
    FixedDelta = 0,
    /// <summary>按参照表自己的分数 × 系数（Value）+ 偏移（Offset）。</summary>
    ScoreTimesFactor = 1,
    /// <summary>按上方公式算出的结果 × 系数（Value）+ 偏移（Offset）。</summary>
    FormulaTimesFactor = 2,
    /// <summary>本段不加不减（0 分，默认不勾选）。</summary>
    Skip = 3,
}

public sealed class AdvancedRankBand
{
    public int FromRank { get; set; } = 1;
    /// <summary>结束名次（含）；0 表示「到最后一名（不限人数）」。</summary>
    public int ToRank { get; set; } = 10;
    public AdvancedRankBandAction Action { get; set; } = AdvancedRankBandAction.FixedDelta;
    public double Value { get; set; } = 10;
    public double Offset { get; set; }

    public AdvancedRankBand Clone() => (AdvancedRankBand)MemberwiseClone();
}

public static class AdvancedExistingKinds
{
    public const string PeriodPoints = "period_points";
    public const string CumulativePoints = "cumulative_points";
    public const string TodayDelta = "today_delta";
    public const string ExamScore = "exam_score";
    public const string CounterCount = "counter_count";
}

public static class AdvancedDuplicateModes
{
    public const string First = "first";
    public const string Last = "last";
    public const string Average = "avg";
    public const string Sum = "sum";
}

public sealed class AdvancedRawRow
{
    public List<string> Cells { get; set; } = [];
    /// <summary>人工指定的学生 Id；空 = 按学号/姓名自动匹配。存 Row 对象上，改表头或删行都不会错位。</summary>
    public string? AssignedStudentId { get; set; }

    public AdvancedRawRow Clone() => new()
    {
        Cells = new List<string>(Cells),
        AssignedStudentId = AssignedStudentId,
    };
}

public sealed class AdvancedDataset
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Name { get; set; } = "";
    public AdvancedSourceKind Kind { get; set; }
    public string? SourceFile { get; set; }
    public string? EngineLabel { get; set; }

    /// <summary>Kind == Existing 时的指标类型（见 <see cref="AdvancedExistingKinds"/>）。</summary>
    public string? ExistingKind { get; set; }
    public string? ExistingRefId { get; set; }

    public List<string> Headers { get; set; } = [];
    public List<AdvancedRawRow> RawGridRows { get; set; } = [];

    /// <summary>主表头在 RawGridRows 里的下标；-1 表示无表头（从第 0 行起全是数据）。</summary>
    public int HeaderRow { get; set; }

    /// <summary>数据起始行在 RawGridRows 里的下标（两行表头时跳过子表头那一行）。</summary>
    public int DataStartRow { get; set; } = 1;

    public int NameColumn { get; set; }
    public int StudentNoColumn { get; set; } = -1;
    public int ClassColumn { get; set; } = -1;
    /// <summary>非空时只取这一班级的行；空字符串 = 全部班级。</summary>
    public string ClassFilter { get; set; } = "";
    /// <summary>同一学生出现多行：first / last / avg / sum。</summary>
    public string DuplicateMode { get; set; } = AdvancedDuplicateModes.First;

    public AdvancedDataset Clone() => AdvancedBonusJson.Clone(this);

    public List<string> DistinctClasses()
    {
        if (ClassColumn < 0) return [];
        return DataRowIndices()
            .Select(i => Cell(RawGridRows[i], ClassColumn))
            .Where(v => v.Length > 0)
            .Distinct()
            .OrderBy(v => v, StringComparer.CurrentCulture)
            .ToList();
    }

    public IEnumerable<int> DataRowIndices()
    {
        for (var i = Math.Max(0, DataStartRow); i < RawGridRows.Count; i++)
        {
            var r = RawGridRows[i];
            if (r.Cells.All(string.IsNullOrWhiteSpace)) continue;
            if (ClassColumn >= 0 && ClassFilter.Length > 0 && Cell(r, ClassColumn) != ClassFilter) continue;
            yield return i;
        }
    }

    internal static string Cell(AdvancedRawRow row, int col) =>
        col >= 0 && col < row.Cells.Count ? row.Cells[col]?.Trim() ?? "" : "";
}

public sealed class AdvancedMetric
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Code { get; set; } = "A";
    public string Label { get; set; } = "";
    public string DatasetId { get; set; } = "";
    public int ColumnIndex { get; set; }

    public AdvancedMetric Clone() => new() { Id = Id, Code = Code, Label = Label, DatasetId = DatasetId, ColumnIndex = ColumnIndex };
}

public sealed class AdvancedBonusWorkspace
{
    public int Version { get; set; } = 1;
    public List<AdvancedDataset> Datasets { get; set; } = [];
    public List<AdvancedMetric> Metrics { get; set; } = [];
    /// <summary>曾经分配过的代号。删除变量后代号进黑名单不回收，防止旧公式悄悄指向新加的列。</summary>
    public List<string> ReservedCodes { get; set; } = [];

    public string Formula { get; set; } = "";
    public bool MissingAsZero { get; set; }
    public AdvancedRoundMode RoundMode { get; set; } = AdvancedRoundMode.AwayFromZero;
    public AdvancedConvertMode ConvertMode { get; set; } = AdvancedConvertMode.ScaleOffset;
    public double Coefficient { get; set; } = 0.1;
    public double Offset { get; set; }
    public double Threshold { get; set; } = 90;
    public double PassDelta { get; set; } = 5;
    public double FailDelta { get; set; }
    public double PerPoints { get; set; } = 10;
    public double PerBonus { get; set; } = 1;

    /// <summary>ConvertMode == RankBands 时，按哪个变量（某张表的分数列）的名次分段。</summary>
    public string? RankMetricId { get; set; }
    public AdvancedRankOrder RankOrder { get; set; } = AdvancedRankOrder.HighToLow;
    public List<AdvancedRankBand> RankBands { get; set; } = [];
    /// <summary>参照表里缺考/没匹配上、因而没名次的学生：0=不处理（默认不勾），非 0=给固定加减分但仍默认不勾选。</summary>
    public double UnrankedDelta { get; set; }

    public string BonusLabel { get; set; } = "综合表现加分";
    public long UpdatedAt { get; set; }

    public AdvancedBonusWorkspace Clone() => AdvancedBonusJson.Clone(this);

    public void EnsureDefaultFormula()
    {
        if (!string.IsNullOrWhiteSpace(Formula)) return;
        Formula = AdvancedBonusEngine.SuggestDefaultFormula(Metrics);
    }

    public string AllocateCode()
    {
        var used = new HashSet<string>(ReservedCodes, StringComparer.OrdinalIgnoreCase);
        used.UnionWith(Metrics.Select(m => m.Code));
        string code;
        for (var c = 'A'; c <= 'Z'; c++)
        {
            code = c.ToString();
            if (!used.Contains(code)) { ReservedCodes.Add(code); return code; }
        }
        for (var i = 1; ; i++)
        {
            code = "V" + i.ToString(CultureInfo.InvariantCulture);
            if (!used.Contains(code)) { ReservedCodes.Add(code); return code; }
        }
    }
}

public static class AdvancedBonusJson
{
    public static readonly JsonSerializerOptions Options = new()
    {
        PropertyNameCaseInsensitive = true,
        Converters = { new JsonStringEnumConverter() },
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public static string Serialize(AdvancedBonusWorkspace ws) => JsonSerializer.Serialize(ws, Options);
    public static AdvancedBonusWorkspace? Deserialize(string json) =>
        JsonSerializer.Deserialize<AdvancedBonusWorkspace>(json, Options);
    public static T Clone<T>(T value) =>
        JsonSerializer.Deserialize<T>(JsonSerializer.Serialize(value, Options), Options)!;
}

public sealed class AdvancedDatasetLayoutSuggestion
{
    public int HeaderRow { get; set; }
    public int DataStartRow { get; set; }
    public List<string> Headers { get; set; } = [];
    public int NameColumn { get; set; }
    public int StudentNoColumn { get; set; } = -1;
    public int ClassColumn { get; set; } = -1;
    public List<int> MetricColumns { get; set; } = [];
}

public static class AdvancedDatasetBuilder
{
    public const int MaxRowsPerDataset = 2000;
    public const int MaxColumnsPerDataset = 80;

    private static readonly string[] SubHeaderWords = ["分数", "赋分", "原始分", "得分", "成绩", "分值"];

    public static AdvancedDataset FromGrid(
        SheetGrid grid, string name, AdvancedSourceKind kind,
        string? sourceFile = null, string? engineLabel = null, int sheetIndexForLayout = 0)
    {
        _ = sheetIndexForLayout;
        var colCount = Math.Min(MaxColumnsPerDataset, Math.Max(1, grid.ColumnCount));
        var rawRows = new List<AdvancedRawRow>();
        foreach (var r in grid.Rows)
        {
            if (rawRows.Count >= MaxRowsPerDataset) break;
            var cells = Enumerable.Range(0, colCount).Select(c => c < r.Count ? (r[c] ?? "").Trim() : "").ToList();
            while (cells.Count > 1 && string.IsNullOrWhiteSpace(cells[^1])) cells.RemoveAt(cells.Count - 1);
            if (cells.All(string.IsNullOrWhiteSpace)) continue;
            rawRows.Add(new AdvancedRawRow { Cells = cells });
        }

        var ds = new AdvancedDataset
        {
            Name = string.IsNullOrWhiteSpace(name) ? "未命名数据" : name.Trim(),
            Kind = kind,
            SourceFile = sourceFile,
            EngineLabel = engineLabel,
            RawGridRows = rawRows,
        };

        var suggestion = DetectLayout(ds);
        ApplySuggestion(ds, suggestion);
        return ds;
    }

    public static AdvancedDataset CreateExisting(string name, string existingKind, string? refId, string metricLabel, string metricId, string code)
    {
        var ds = new AdvancedDataset
        {
            Name = name,
            Kind = AdvancedSourceKind.Existing,
            ExistingKind = existingKind,
            ExistingRefId = refId,
            Headers = ["姓名", metricLabel],
            HeaderRow = 0,
            DataStartRow = 1,
            NameColumn = 0,
        };
        _ = metricId;
        _ = code;
        return ds;
    }

    public static AdvancedDataset CreateManualFromRoster(string name, IReadOnlyList<Student> roster)
    {
        var rows = new List<AdvancedRawRow> { new() { Cells = ["姓名", "数值"] } };
        foreach (var s in roster.Where(s => s.Active && s.DeletedAt is null))
            rows.Add(new AdvancedRawRow { Cells = [s.Name, ""], AssignedStudentId = s.Id });
        var ds = new AdvancedDataset
        {
            Name = name,
            Kind = AdvancedSourceKind.Manual,
            RawGridRows = rows,
            Headers = ["姓名", "数值"],
            HeaderRow = 0,
            DataStartRow = 1,
            NameColumn = 0,
            StudentNoColumn = -1,
        };
        return ds;
    }

    public static AdvancedDatasetLayoutSuggestion DetectLayout(AdvancedDataset ds)
    {
        var colCount = Math.Max(ds.RawGridRows.Count == 0 ? 1 : ds.RawGridRows.Max(r => r.Cells.Count), 1);
        var headerRow = DetectHeaderIndex(ds.RawGridRows);
        return BuildSuggestion(ds.RawGridRows, colCount, headerRow);
    }

    public static void ApplySuggestion(AdvancedDataset ds, AdvancedDatasetLayoutSuggestion s)
    {
        ds.HeaderRow = s.HeaderRow;
        ds.DataStartRow = s.DataStartRow;
        ds.Headers = s.Headers.ToList();
        ds.NameColumn = s.NameColumn;
        ds.StudentNoColumn = s.StudentNoColumn;
        ds.ClassColumn = s.ClassColumn;
        if (ds.ClassColumn < 0) ds.ClassFilter = "";
        else if (ds.ClassFilter.Length > 0 && !ds.DistinctClasses().Contains(ds.ClassFilter)) ds.ClassFilter = "";
    }

    /// <summary>用户改表头行时调用；重建表头文字和推荐列（保留仍合法的旧选择由调用方决定）。</summary>
    public static AdvancedDatasetLayoutSuggestion BuildSuggestionForHeader(AdvancedDataset ds, int headerRow)
    {
        var colCount = Math.Max(ds.RawGridRows.Count == 0 ? 1 : ds.RawGridRows.Max(r => r.Cells.Count), 1);
        return BuildSuggestion(ds.RawGridRows, colCount, headerRow);
    }

    private static int DetectHeaderIndex(List<AdvancedRawRow> rows)
    {
        var scan = Math.Min(10, rows.Count);
        for (var r = 0; r < scan; r++)
        {
            var nonEmpty = rows[r].Cells.Count(c => !string.IsNullOrWhiteSpace(c));
            if (nonEmpty <= 1) continue;
            foreach (var cell in rows[r].Cells)
            {
                var k = NameNormalizer.NormalizeKey(cell);
                if (k is "姓名" or "学生姓名" or "名字" or "学生") return r;
            }
        }

        // 第一行看着就像「张三 86」而不是标题，才按无表头处理；认不出时默认第 0 行是表头。
        if (rows.Count > 0)
        {
            var first = rows[0].Cells;
            var hasCjkName = first.Any(c => HandwrittenSheetParser.CountCjk(NameNormalizer.NormalizeKey(c)) is >= 2 and <= 4 && !TryNum(c));
            var hasNum = first.Any(TryNum);
            if (hasCjkName && hasNum) return -1;
        }
        return 0;
    }

    private static bool TryNum(string? s) =>
        ScoreSheetParser.TryParseScore(s, out _) || HandwrittenSheetParser.TryParseOcrScore(s, out _);

    private static AdvancedDatasetLayoutSuggestion BuildSuggestion(List<AdvancedRawRow> rows, int colCount, int headerRow)
    {
        var headers = BuildHeaders(rows, colCount, headerRow, out var dataStart);

        string Norm(string? s) => NameNormalizer.NormalizeKey(s);
        var nameCol = -1;
        for (var c = 0; c < headers.Count; c++)
        {
            var k = Norm(headers[c]);
            if (k is "姓名" or "学生姓名" or "名字" or "学生") { nameCol = c; break; }
        }
        if (nameCol < 0)
        {
            for (var c = 0; c < headers.Count; c++)
            {
                var k = Norm(headers[c]);
                if (k.Contains("姓名") && !k.Contains("名次")) { nameCol = c; break; }
            }
        }
        if (nameCol < 0 && headerRow >= 0)
        {
            // 两行表头合并单元格右推后可能变「语文2」，再看原始表头单元格
            for (var c = 0; c < headers.Count; c++)
            {
                var raw = AdvancedDataset.Cell(rows[headerRow], c);
                if (Norm(raw) is "姓名" or "学生姓名" or "名字" or "学生") { nameCol = c; break; }
            }
        }
        if (nameCol < 0)
        {
            var bestScore = -1;
            for (var c = 0; c < colCount; c++)
            {
                var score = Enumerable.Range(dataStart, Math.Max(0, Math.Min(30, rows.Count - dataStart)))
                    .Count(i => i < rows.Count && LooksLikePersonName(AdvancedDataset.Cell(rows[i], c)));
                if (score > bestScore && score >= 2) { bestScore = score; nameCol = c; }
            }
        }
        if (nameCol < 0 || nameCol >= colCount) nameCol = 0;

        var noCol = -1;
        var classCol = -1;
        for (var c = 0; c < headers.Count; c++)
        {
            var k = Norm(headers[c]);
            if (noCol < 0 && (k is "学号" or "考号" or "学生学号" or "学籍号" || k == "编号")) noCol = c;
            if (classCol < 0 && k is "班级" or "行政班" or "班别" or "班号") classCol = c;
        }

        var metricCols = SuggestMetricColumns(rows, headers, dataStart, nameCol, noCol, classCol);
        return new AdvancedDatasetLayoutSuggestion
        {
            HeaderRow = headerRow,
            DataStartRow = dataStart,
            Headers = headers,
            NameColumn = nameCol,
            StudentNoColumn = noCol,
            ClassColumn = classCol,
            MetricColumns = metricCols,
        };
    }

    public static List<string> BuildHeaders(List<AdvancedRawRow> rows, int colCount, int headerRow, out int dataStart)
    {
        dataStart = Math.Max(0, headerRow + 1);
        if (headerRow < 0 || headerRow >= rows.Count)
        {
            return Enumerable.Range(0, colCount).Select(c => "列" + new SheetGrid("", []).ColumnLetter(c)).ToList();
        }

        var subRow = headerRow + 1;
        var hasSub = subRow < rows.Count && rows[subRow].Cells.Count(c => IsSubHeader(c)) >= 2;
        if (hasSub) dataStart = subRow + 1;

        var rawParent = new List<string>();
        var last = "";
        for (var c = 0; c < colCount; c++)
        {
            var v = AdvancedDataset.Cell(rows[headerRow], c);
            if (v.Length > 0) last = v;
            // 合并单元格右推：HTML/Excel 合并格只在左上角有字，右侧空格沿用左侧分组标题
            rawParent.Add(v.Length > 0 ? v : last);
        }

        var result = new List<string>(colCount);
        var seen = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        for (var c = 0; c < colCount; c++)
        {
            var h = rawParent[c].Trim();
            if (hasSub && IsSubHeader(AdvancedDataset.Cell(rows[subRow], c)))
            {
                // 主标签用科目名，子标签「分数」默认不进变量名（更清爽）；赋分保留区分原始分
                var sub = AdvancedDataset.Cell(rows[subRow], c);
                if (sub.Contains("赋分")) h = h.Length > 0 ? h + "(赋分)" : sub;
            }
            else if (h.Length == 0)
            {
                h = hasSub ? AdvancedDataset.Cell(rows[subRow], c) : "";
            }
            if (h.Length == 0) h = "列" + new SheetGrid("", []).ColumnLetter(c);

            if (seen.TryGetValue(h, out var n))
            {
                seen[h] = n + 1;
                h = h + (n + 1).ToString(CultureInfo.InvariantCulture);
            }
            else seen[h] = 0;
            result.Add(h);
        }
        return result;
    }

    private static bool IsSubHeader(string? text)
    {
        var k = NameNormalizer.NormalizeKey(text);
        return k.Length <= 4 && SubHeaderWords.Contains(k);
    }

    private static bool LooksLikePersonName(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return false;
        var clean = HandwrittenSheetParser.StripLeadingSerial(raw);
        var k = NameNormalizer.NormalizeKey(clean);
        return HandwrittenSheetParser.CountCjk(k) is >= 2 and <= 6 && !TryNum(k) && !NameNormalizer.IsLikelySummaryRow(k);
    }

    public static List<int> SuggestMetricColumns(
        List<AdvancedRawRow> rows, IReadOnlyList<string> headers, int dataStart,
        int nameCol, int noCol, int classCol)
    {
        string[] skipWords = ["序号", "名次", "排名", "考号", "学号", "编号", "日期", "时间", "备注", "班级", "学校", "考室", "考场", "座位"];
        var result = new List<int>();
        for (var c = 0; c < headers.Count; c++)
        {
            if (c == nameCol || c == noCol || c == classCol) continue;
            var k = NameNormalizer.NormalizeKey(headers[c]);
            if (skipWords.Any(w => k.Contains(w))) continue;

            var nonEmpty = 0;
            var numeric = 0;
            for (var i = dataStart; i < rows.Count && i < dataStart + 60; i++)
            {
                var v = AdvancedDataset.Cell(rows[i], c);
                if (v.Length == 0 || ScoreSheetParser.IsAbsentMark(v) && v != "-") continue;
                if (v == "-") continue;
                nonEmpty++;
                if (ScoreSheetParser.TryParseScore(v, out _) || HandwrittenSheetParser.TryParseOcrScore(v, out _)) numeric++;
            }
            if (nonEmpty > 0 && numeric >= Math.Max(1, (int)Math.Ceiling(nonEmpty * 0.6))) result.Add(c);
        }

        if (result.Count == 0)
        {
            for (var c = 0; c < headers.Count; c++)
            {
                if (c == nameCol || c == noCol || c == classCol) continue;
                result.Add(c);
                break;
            }
        }
        return result;
    }

    public static string UniqueLabel(string baseLabel, IEnumerable<AdvancedMetric> existingMetrics, string? selfMetricId = null)
    {
        var clean = string.IsNullOrWhiteSpace(baseLabel) ? "数值" : baseLabel.Trim();
        clean = System.Text.RegularExpressions.Regex.Replace(clean, @"\s+", "");
        if (clean.Length > 16) clean = clean[..16];
        var others = existingMetrics.Where(m => m.Id != selfMetricId).ToList();
        var used = new HashSet<string>(others.Select(m => AdvancedFormula.NormalizeSymbol(m.Label)), StringComparer.Ordinal);
        used.UnionWith(others.Select(m => AdvancedFormula.NormalizeSymbol(m.Code)));

        string candidate = clean;
        var i = 2;
        while (used.Contains(AdvancedFormula.NormalizeSymbol(candidate)) || AdvancedFormula.CanonicalFunction(candidate) is not null)
        {
            candidate = clean + i.ToString(CultureInfo.InvariantCulture);
            i++;
        }
        return candidate;
    }
}

public enum AdvancedRowMatchStatus
{
    Matched,
    MatchedByNo,
    ManualAssigned,
    DuplicateName,
    Unmatched,
    Summary,
}

public sealed class AdvancedMatchedRow
{
    public int RowIndex { get; set; }
    public string RawName { get; set; } = "";
    public string StudentNo { get; set; } = "";
    public string? StudentId { get; set; }
    public string StudentDisplay { get; set; } = "";
    public AdvancedRowMatchStatus Status { get; set; }
    public List<Student> Candidates { get; set; } = [];
    public bool IsDuplicateOfEarlierStudent { get; set; }
}

public static class AdvancedRowMatcher
{
    /// <summary>用户在逐行修正里明确选择「忽略此行」时的哨兵值；不能为 null（null 表示交回自动匹配）。</summary>
    public const string IgnoreSentinel = "__ignore_row__";

    public static string StudentNoKey(string? raw)
    {
        var s = (raw ?? "").Trim().Normalize(NormalizationForm.FormKC).Replace(" ", "");
        if (s.Length == 0) return "";
        if (s.All(char.IsAsciiDigit)) s = s.TrimStart('0');
        return s.ToUpperInvariant();
    }

    public static List<AdvancedMatchedRow> Match(AdvancedDataset ds, IReadOnlyList<Student> students)
    {
        var active = students.Where(s => s.Active && s.DeletedAt is null).ToList();
        var byId = active.ToDictionary(s => s.Id);
        var byName = new Dictionary<string, List<Student>>();
        var byNo = new Dictionary<string, List<Student>>();
        foreach (var s in active)
        {
            var nk = NameNormalizer.NormalizeKey(s.Name);
            if (nk.Length > 0)
            {
                if (!byName.TryGetValue(nk, out var list)) byName[nk] = list = [];
                list.Add(s);
            }
            var noKey = StudentNoKey(s.StudentNo);
            if (noKey.Length > 0)
            {
                if (!byNo.TryGetValue(noKey, out var list)) byNo[noKey] = list = [];
                list.Add(s);
            }
        }

        var result = new List<AdvancedMatchedRow>();
        var seenStudentIds = new HashSet<string>();
        foreach (var i in ds.DataRowIndices())
        {
            var row = ds.RawGridRows[i];
            var rawName = AdvancedDataset.Cell(row, ds.NameColumn);
            var nameClean = NameNormalizer.Clean(HandwrittenSheetParser.StripLeadingSerial(rawName));
            var no = ds.StudentNoColumn >= 0 ? AdvancedDataset.Cell(row, ds.StudentNoColumn) : "";
            if (nameClean.Length == 0 && no.Length == 0 && string.IsNullOrEmpty(row.AssignedStudentId)) continue;

            var item = new AdvancedMatchedRow { RowIndex = i, RawName = rawName, StudentNo = no };
            if (row.AssignedStudentId == IgnoreSentinel)
            {
                item.Status = AdvancedRowMatchStatus.Unmatched;
            }
            else if (row.AssignedStudentId is { Length: > 0 } aid && byId.TryGetValue(aid, out var manualStudent))
            {
                item.StudentId = manualStudent.Id;
                item.StudentDisplay = manualStudent.Name;
                item.Status = AdvancedRowMatchStatus.ManualAssigned;
            }
            else if (nameClean.Length > 0 && NameNormalizer.IsLikelySummaryRow(nameClean) && no.Length == 0)
            {
                item.Status = AdvancedRowMatchStatus.Summary;
            }
            else
            {
                var noKey = StudentNoKey(no);
                if (noKey.Length > 0 && byNo.TryGetValue(noKey, out var noHits) && noHits.Count == 1)
                {
                    item.StudentId = noHits[0].Id;
                    item.StudentDisplay = noHits[0].Name;
                    item.Status = AdvancedRowMatchStatus.MatchedByNo;
                    item.Candidates = noHits;
                }
                else
                {
                    var key = NameNormalizer.NormalizeKey(nameClean);
                    if (key.Length > 0 && byName.TryGetValue(key, out var nameHits) && nameHits.Count > 0)
                    {
                        item.Candidates = nameHits;
                        if (nameHits.Count == 1)
                        {
                            item.StudentId = nameHits[0].Id;
                            item.StudentDisplay = nameHits[0].Name;
                            item.Status = AdvancedRowMatchStatus.Matched;
                        }
                        else item.Status = AdvancedRowMatchStatus.DuplicateName;
                    }
                    else item.Status = AdvancedRowMatchStatus.Unmatched;
                }
            }

            if (item.StudentId is { } sid)
                item.IsDuplicateOfEarlierStudent = !seenStudentIds.Add(sid);
            result.Add(item);
        }
        return result;
    }
}

public sealed class AdvancedResultRow
{
    public string StudentId { get; set; } = "";
    public string StudentName { get; set; } = "";
    public string StudentNo { get; set; } = "";
    public string SeatText { get; set; } = "";
    public double? RawValue { get; set; }
    /// <summary>RankBands 模式下在参照列中的名次（同分并列同名次）。</summary>
    public int? Rank { get; set; }
    public int ComputedDelta { get; set; }
    public bool CanCalculate { get; set; }
    public bool HasAnyInput { get; set; }
    public string StatusText { get; set; } = "";
    public bool Include { get; set; }

    public string RawValueText => RawValue is double d ? FormatNumber(d) : "—";

    public static string FormatNumber(double d) =>
        Math.Abs(d - Math.Round(d)) < 1e-9 ? ((long)Math.Round(d)).ToString(CultureInfo.InvariantCulture)
        : d.ToString("0.##", CultureInfo.InvariantCulture);
}

public sealed class AdvancedCalculationSummary
{
    public required List<AdvancedResultRow> Rows { get; init; }
    public int ComputableCount => Rows.Count(r => r.CanCalculate && r.HasAnyInput);
    public string? CompileError { get; init; }
    /// <summary>排名段配置本身有误（如没选参照列、名次区间倒置）时的提示，区别于公式语法错误。</summary>
    public string? ConfigError { get; init; }
    public IReadOnlyList<string> ReferencedMetricIds { get; init; } = [];
}

public static class AdvancedBonusEngine
{
    public static string SuggestDefaultFormula(IReadOnlyList<AdvancedMetric> metrics) =>
        metrics.Count switch
        {
            0 => "",
            1 => metrics[0].Code,
            _ => $"AVERAGE({string.Join(",", metrics.Select(m => m.Code))})",
        };

    /// <summary>
    /// 把某一份导入/手工/OCR 数据源按选中列汇总成 metricId → (studentId → 值)。
    /// 重复学生按 dataset.DuplicateMode 合并；只返回能匹配到在册学生的值。
    /// </summary>
    public static Dictionary<string, Dictionary<string, double?>> ExtractDatasetValues(
        AdvancedDataset ds, IReadOnlyList<AdvancedMetric> datasetMetrics, IReadOnlyList<Student> students)
    {
        var result = datasetMetrics.ToDictionary(m => m.Id, _ => new Dictionary<string, List<double>>(), StringComparer.Ordinal);
        var matched = AdvancedRowMatcher.Match(ds, students);
        var ordered = matched
            .Where(r => r.StudentId is not null)
            .OrderBy(r => r.RowIndex);

        foreach (var rowInfo in ordered)
        {
            var sid = rowInfo.StudentId!;
            var raw = ds.RawGridRows[rowInfo.RowIndex];
            foreach (var m in datasetMetrics)
            {
                var text = AdvancedDataset.Cell(raw, m.ColumnIndex);
                if (TryParseValue(text, ds.Kind == AdvancedSourceKind.Ocr, out var v))
                {
                    if (!result[m.Id].TryGetValue(sid, out var list)) result[m.Id][sid] = list = [];
                    list.Add(v);
                }
            }
        }

        var output = datasetMetrics.ToDictionary(m => m.Id, _ => new Dictionary<string, double?>(), StringComparer.Ordinal);
        foreach (var m in datasetMetrics)
        {
            foreach (var (sid, vals) in result[m.Id])
            {
                if (vals.Count == 0) continue;
                output[m.Id][sid] = ds.DuplicateMode switch
                {
                    AdvancedDuplicateModes.Last => vals[^1],
                    AdvancedDuplicateModes.Average => vals.Average(),
                    AdvancedDuplicateModes.Sum => vals.Sum(),
                    _ => vals[0],
                };
            }
        }
        return output;
    }

    public static bool TryParseValue(string? raw, bool ocrTolerant, out double value)
    {
        value = 0;
        if (string.IsNullOrWhiteSpace(raw)) return false;
        if (ScoreSheetParser.IsAbsentMark(raw)) return false;
        if (ScoreSheetParser.TryParseScore(raw, out value)) return true;
        return ocrTolerant && HandwrittenSheetParser.TryParseOcrScore(raw, out value);
    }

    public static AdvancedCalculationSummary Calculate(
        AdvancedBonusWorkspace ws, IReadOnlyDictionary<string, Dictionary<string, double?>> valuesByMetricId,
        IReadOnlyList<Student> students)
    {
        var rankMode = ws.ConvertMode == AdvancedConvertMode.RankBands;
        var needFormula = !rankMode || ws.RankBands.Any(b => b.Action == AdvancedRankBandAction.FormulaTimesFactor);
        if (needFormula) ws.EnsureDefaultFormula();

        AdvancedFormulaProgram? program = null;
        IReadOnlyList<string> refIds = [];
        if (needFormula)
        {
            var compiled = AdvancedFormula.Compile(ws.Formula, ws.Metrics);
            if (!compiled.Success || compiled.Program is null)
                return new AdvancedCalculationSummary { Rows = [], CompileError = compiled.Error, ReferencedMetricIds = compiled.ReferencedMetricIds };
            program = compiled.Program;
            refIds = compiled.ReferencedMetricIds;
        }
        else
        {
            var c = AdvancedFormula.Compile(ws.Formula, ws.Metrics);
            refIds = c.ReferencedMetricIds;
        }

        string rankLabel = "";
        Dictionary<string, (int Rank, double Score)>? ranks = null;
        string? configError = null;
        if (rankMode)
        {
            var rm = ws.Metrics.FirstOrDefault(m => m.Id == ws.RankMetricId);
            if (rm is null)
            {
                configError = "请先选择「按哪张表的分数排名」（下方第一个下拉框）。";
            }
            else
            {
                rankLabel = string.IsNullOrWhiteSpace(rm.Label) ? rm.Code : rm.Label;
                for (var i = 0; i < ws.RankBands.Count; i++)
                {
                    var b = ws.RankBands[i];
                    if (b.FromRank < 1 || (b.ToRank != 0 && b.ToRank < b.FromRank))
                    {
                        configError = $"第 {i + 1} 段名次区间不对（起始 {b.FromRank}，结束 {b.ToRank}）。结束名次要么不小于起始名次，要么勾「到最后」。";
                        break;
                    }
                }
            }

            if (configError is null)
            {
                var rankMap = valuesByMetricId.TryGetValue(rm!.Id, out var rmv) ? rmv : null;
                ranks = new Dictionary<string, (int, double)>(StringComparer.Ordinal);
                var scored = students
                    .Where(s => s.Active && s.DeletedAt is null)
                    .Select(s => (s.Id, Score: rankMap is not null && rankMap.TryGetValue(s.Id, out var v) && v is double d && !double.IsNaN(d) ? d : (double?)null))
                    .Where(x => x.Score.HasValue)
                    .Select(x => (x.Id, Score: x.Score!.Value))
                    .OrderByDescending(x => ws.RankOrder == AdvancedRankOrder.HighToLow ? x.Score : -x.Score)
                    .ToList();
                var prevRank = 0;
                double prevScore = 0;
                for (var i = 0; i < scored.Count; i++)
                {
                    var rank = i > 0 && Math.Abs(scored[i].Score - prevScore) < 1e-9 ? prevRank : i + 1;
                    ranks[scored[i].Id] = (rank, scored[i].Score);
                    prevRank = rank;
                    prevScore = scored[i].Score;
                }
            }
        }

        var rows = new List<AdvancedResultRow>(students.Count);
        foreach (var s in students.Where(s => s.Active && s.DeletedAt is null))
        {
            var lookup = new Dictionary<string, double?>(StringComparer.Ordinal);
            foreach (var m in ws.Metrics)
                lookup[m.Id] = valuesByMetricId.TryGetValue(m.Id, out var map) && map.TryGetValue(s.Id, out var v) ? v : null;

            var hasInput = refIds.Count > 0 && refIds.Any(id => lookup.TryGetValue(id, out var v) && v.HasValue);
            var row = new AdvancedResultRow
            {
                StudentId = s.Id,
                StudentName = s.Name,
                StudentNo = s.StudentNo ?? "",
                SeatText = s.SeatText,
            };

            if (configError is not null)
            {
                row.StatusText = configError;
                row.CanCalculate = false;
                rows.Add(row);
                continue;
            }

            if (rankMode && ranks is not null)
            {
                BuildRankRow(row, s.Id, ws, ranks, rankLabel, valuesByMetricId, program, lookup);
                rows.Add(row);
                continue;
            }

            var ev = program!.Evaluate(lookup, ws.MissingAsZero);
            if (ev.Error is not null)
            {
                row.StatusText = ev.Error;
                row.CanCalculate = false;
                row.HasAnyInput = hasInput;
            }
            else if (ev.IsMissing)
            {
                row.StatusText = "数据不全（有变量缺失）";
                row.CanCalculate = false;
                row.HasAnyInput = hasInput;
            }
            else
            {
                row.RawValue = ev.Value;
                row.HasAnyInput = hasInput;
                if (!TryConvertToDelta(ev.Value, ws, out var delta, out var convErr))
                {
                    row.StatusText = convErr ?? "折算失败";
                    row.CanCalculate = false;
                }
                else
                {
                    row.ComputedDelta = delta;
                    row.CanCalculate = true;
                    if (!hasInput) row.StatusText = refIds.Count == 0 ? "公式未引用变量，需手动勾选" : "没有该生的输入数据，需手动勾选";
                    else if (delta == 0) row.StatusText = "算出 0 分，默认不入账";
                    else row.StatusText = "可入账";
                    row.Include = hasInput && delta != 0;
                }
            }
            rows.Add(row);
        }

        return new AdvancedCalculationSummary { Rows = rows, ReferencedMetricIds = refIds, ConfigError = configError };
    }

    private static void BuildRankRow(
        AdvancedResultRow row, string studentId, AdvancedBonusWorkspace ws,
        Dictionary<string, (int Rank, double Score)> ranks, string rankLabel,
        IReadOnlyDictionary<string, Dictionary<string, double?>> valuesByMetricId,
        AdvancedFormulaProgram? program, Dictionary<string, double?> lookup)
    {
        _ = valuesByMetricId;
        if (!ranks.TryGetValue(studentId, out var info))
        {
            if (ws.UnrankedDelta != 0)
            {
                var d = RoundValue(ws.UnrankedDelta, ws.RoundMode);
                row.CanCalculate = true;
                row.HasAnyInput = false;
                row.ComputedDelta = (int)Math.Clamp(d, -100000, 100000);
                row.Include = false;
                row.StatusText = $"{rankLabel}里无成绩/未匹配（未参与排名），按设置给固定 {SignText(row.ComputedDelta)} 分（默认不勾，确认后再手动勾）";
            }
            else
            {
                row.CanCalculate = false;
                row.HasAnyInput = false;
                row.Include = false;
                row.StatusText = $"{rankLabel}里无成绩/未匹配，未参与排名（可在上方「未排名学生固定加减分」里设置分值）";
            }
            return;
        }

        var r = info.Rank;
        var score = info.Score;
        row.Rank = r;
        row.RawValue = score;

        var band = ws.RankBands.FirstOrDefault(b => r >= b.FromRank && (b.ToRank <= 0 || r <= b.ToRank));
        if (band is null)
        {
            row.CanCalculate = false;
            row.HasAnyInput = true;
            row.Include = false;
            row.StatusText = $"{rankLabel}第 {r} 名（{FormatPlainShort(score)} 分）不在任何分段区间内，请调整名次范围";
            return;
        }

        var rangeText = band.ToRank <= 0 ? $"第{band.FromRank}名起" : $"第{band.FromRank}~{band.ToRank}名";
        if (band.Action == AdvancedRankBandAction.Skip)
        {
            row.CanCalculate = true;
            row.HasAnyInput = true;
            row.ComputedDelta = 0;
            row.Include = false;
            row.StatusText = $"{rankLabel}第 {r} 名（{score:0.##} 分）→ {rangeText}段：本段不加不减";
            return;
        }

        double v;
        string how;
        string? exactNote = null;
        switch (band.Action)
        {
            case AdvancedRankBandAction.FixedDelta:
                v = band.Value;
                how = $"固定{(band.Value >= 0 ? "加" : "扣")} {FormatPlainShort(Math.Abs(band.Value))} 分";
                exactNote = "";
                break;
            case AdvancedRankBandAction.ScoreTimesFactor:
                v = score * band.Value + band.Offset;
                how = $"{FormatPlainShort(score)} × {FormatPlainShort(band.Value)}" + (Math.Abs(band.Offset) > 1e-9 ? $" {(band.Offset >= 0 ? "+" : "−")} {FormatPlainShort(Math.Abs(band.Offset))}" : "");
                break;
            case AdvancedRankBandAction.FormulaTimesFactor:
            {
                if (program is null) { row.CanCalculate = false; row.StatusText = "主公式未就绪"; return; }
                var ev = program.Evaluate(lookup, ws.MissingAsZero);
                if (ev.Error is not null || ev.IsMissing)
                {
                    row.CanCalculate = false;
                    row.HasAnyInput = true;
                    row.Include = false;
                    row.StatusText = $"{rankLabel}第 {r} 名 → {rangeText}段需乘公式结果，但该生公式算不出（{ev.Error ?? "有变量缺失"}）";
                    return;
                }
                v = ev.Value * band.Value + band.Offset;
                how = $"公式值 {FormatPlainShort(ev.Value)} × {FormatPlainShort(band.Value)}" + (Math.Abs(band.Offset) > 1e-9 ? $" + 偏移 {FormatPlainShort(band.Offset)}" : "");
                break;
            }
            default:
                row.CanCalculate = false;
                row.StatusText = "未知分段算法";
                return;
        }

        var rounded = (int)Math.Clamp(RoundValue(v, ws.RoundMode), -100000, 100000);
        row.ComputedDelta = rounded;
        row.CanCalculate = true;
        row.HasAnyInput = true;
        row.Include = rounded != 0;
        var resultSuffix = exactNote is not null
            ? ""
            : (Math.Abs(v - rounded) > 1e-9 ? $" = {FormatPlainShort(v)} → {rounded} 分" : $" = {(rounded >= 0 ? "+" : "")}{rounded} 分");
        row.StatusText = $"{rankLabel}第 {r} 名（{FormatPlainShort(score)} 分）→ {rangeText}段：{how}" + resultSuffix +
                         (rounded == 0 ? "（0 分默认不入账）" : "");
    }

    private static double RoundValue(double v, AdvancedRoundMode mode) => mode switch
    {
        AdvancedRoundMode.Floor => Math.Floor(v),
        AdvancedRoundMode.Ceiling => Math.Ceiling(v),
        _ => Math.Round(v, MidpointRounding.AwayFromZero),
    };

    private static string SignText(double v) => v >= 0 ? "+" + FormatPlainShort(v) : "−" + FormatPlainShort(Math.Abs(v));

    private static string FormatPlainShort(double v) => AdvancedResultRow.FormatNumber(v);

    /// <summary>排名分段规则的一段中文摘要，供界面说明和导出 Excel 使用。</summary>
    public static string DescribeRankBands(AdvancedBonusWorkspace ws)
    {
        var rm = ws.Metrics.FirstOrDefault(m => m.Id == ws.RankMetricId);
        var label = rm is not null ? (string.IsNullOrWhiteSpace(rm.Label) ? rm.Code : rm.Label) : "（未选参照列）";
        var dir = ws.RankOrder == AdvancedRankOrder.HighToLow ? "分数高者第 1 名" : "分数低者第 1 名";
        var parts = ws.RankBands.Select(b =>
        {
            var range = b.ToRank <= 0 ? $"第{b.FromRank}名到最后" : $"第{b.FromRank}~{b.ToRank}名";
            var act = b.Action switch
            {
                AdvancedRankBandAction.FixedDelta => $"每人加/扣 {FormatPlainShort(b.Value)} 分",
                AdvancedRankBandAction.ScoreTimesFactor => $"{label}分数 × {FormatPlainShort(b.Value)}" + (Math.Abs(b.Offset) > 1e-9 ? $" {(b.Offset >= 0 ? "+" : "−")} {FormatPlainShort(Math.Abs(b.Offset))}" : ""),
                AdvancedRankBandAction.FormulaTimesFactor => $"公式结果 × {FormatPlainShort(b.Value)}" + (Math.Abs(b.Offset) > 1e-9 ? $" {(b.Offset >= 0 ? "+" : "−")} {FormatPlainShort(b.Offset)}" : ""),
                _ => "不加分（0 分）",
            };
            return $"{range}：{act}";
        });
        return $"按「{label}」排名（{dir}，同分并列同名次）：" + (ws.RankBands.Count > 0 ? string.Join("；", parts) : "（尚未添加分段）") +
               $"。未参加排名的学生：{(ws.UnrankedDelta == 0 ? "不处理" : $"固定 {SignText(ws.UnrankedDelta)} 分（默认不勾）")}。按当前取整规则取整。";
    }

    public static bool TryConvertToDelta(double raw, AdvancedBonusWorkspace ws, out int delta, out string? error)
    {
        delta = 0;
        error = null;
        if (double.IsNaN(raw) || double.IsInfinity(raw)) { error = "计算值无效"; return false; }

        double v;
        switch (ws.ConvertMode)
        {
            case AdvancedConvertMode.Direct:
                v = raw;
                break;
            case AdvancedConvertMode.ScaleOffset:
                v = raw * ws.Coefficient + ws.Offset;
                break;
            case AdvancedConvertMode.Threshold:
                v = raw >= ws.Threshold ? ws.PassDelta : ws.FailDelta;
                break;
            case AdvancedConvertMode.PerPoints:
                if (ws.PerPoints <= 0) { error = "「每满多少分」必须大于 0"; return false; }
                v = Math.Floor(raw / ws.PerPoints) * ws.PerBonus;
                break;
            default:
                error = "未知折算方式";
                return false;
        }

        if (double.IsNaN(v) || double.IsInfinity(v)) { error = "折算结果超出范围"; return false; }
        v = RoundValue(v, ws.RoundMode);
        delta = (int)Math.Clamp(v, -100000, 100000);
        return true;
    }
}
