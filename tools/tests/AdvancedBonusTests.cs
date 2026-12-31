using ClassPoints.Core;
using ClassPoints.Data;

namespace ClassPoints.Tests;

internal static class AdvancedBonusTests
{
    public static void Run(Action<string, bool, string> report)
    {
        void Check(string name, bool ok, string detail = "") => report(name, ok, detail);

        // ---------- 1. 公式解析与函数 ----------
        double? Eval(string formula, Dictionary<string, double?>? vals = null, bool missingAsZero = false,
            IReadOnlyList<AdvancedMetric>? metrics = null)
        {
            metrics ??= [new AdvancedMetric { Id = "mA", Code = "A", Label = "语文" },
                         new AdvancedMetric { Id = "mB", Code = "B", Label = "数学" }];
            var c = AdvancedFormula.Compile(formula, metrics);
            if (!c.Success) return null;
            vals ??= new Dictionary<string, double?> { ["mA"] = 80, ["mB"] = 90 };
            var r = c.Program!.Evaluate(vals, missingAsZero);
            return r.IsMissing || r.Error is not null ? null : r.Value;
        }

        Check("高级公式：加减乘除优先级与括号", Eval("1+2*3") == 7 && Eval("(1+2)*3") == 9 && Eval("10/-2+5") == 0);
        Check("高级公式：幂运算与百分号", Eval("2^3") == 8 && Eval("A*50%+B*50%", new() { ["mA"] = 80, ["mB"] = 90 }) == 85);
        Check("高级公式：变量代号与中文别名都可引用", Eval("A+数学") == 170);
        Check("高级公式：方括号别名支持空格与标点",
            Eval("[期中 语文]*0.5+[期末(数学)]*0.5", new() { ["m1"] = 80, ["m2"] = 90 }, false,
                [new() { Id = "m1", Code = "A", Label = "期中 语文" }, new() { Id = "m2", Code = "B", Label = "期末(数学)" }]) == 85);
        Check("高级公式：AVG/SUM/MIN/MAX/COUNT", Eval("AVG(A,B)") == 85 && Eval("SUM(1,2,3)") == 6
              && Eval("MIN(A,B)") == 80 && Eval("MAX(A,B)") == 90 && Eval("COUNT(A,B)") == 2);
        Check("高级公式：中文函数名与四舍五入", Eval("平均(80,90)") == 85 && Eval("四舍五入(2.5)") == 3 && Eval("向下取整(3.9)") == 3 && Eval("向上取整(3.1)") == 4);
        Check("高级公式：IF 条件与懒求值避免除零",
            Eval("IF(A>=60,5,-2)") == 5 && Eval("如果(A>100,5,-2)") == -2
            && Eval("IF(B=0, 0, A/B)", new() { ["mA"] = 80, ["mB"] = 0 }) == 0);
        Check("高级公式：ABS/SQRT/POW", Eval("ABS(-3)+SQRT(16)+POW(2,3)") == 15);

        var unknown = AdvancedFormula.Compile("A+不存在", [new() { Id = "mA", Code = "A", Label = "语文" }]);
        Check("高级公式：未知变量给出明确错误", !unknown.Success && unknown.Error!.Contains("不存在"), unknown.Error ?? "");
        var dupLabel = AdvancedFormula.Compile("A", [
            new() { Id = "m1", Code = "A", Label = "同名" }, new() { Id = "m2", Code = "B", Label = "同名" }]);
        Check("高级公式：别名冲突被拦截", !dupLabel.Success);
        var divZero = AdvancedFormula.Compile("A/B", [new() { Id = "mA", Code = "A" }, new() { Id = "mB", Code = "B" }]).Program!
            .Evaluate(new Dictionary<string, double?> { ["mA"] = 10, ["mB"] = 0 }, false);
        Check("高级公式：除数为 0 报错误而非 NaN", divZero.Error == "除数为 0");

        // 缺失值两种模式
        var partial = new Dictionary<string, double?> { ["mA"] = 80, ["mB"] = null };
        Check("高级公式：缺失按 0 时算术与 AVG 都含 0",
            Eval("A+B", partial, missingAsZero: true) == 80 && Eval("AVG(A,B)", partial, missingAsZero: true) == 40);
        Check("高级公式：忽略缺失时算术标数据不全、AVG 跳过缺失",
            Eval("A+B", partial, missingAsZero: false) is null
            && Eval("AVG(A,B)", partial, missingAsZero: false) == 80
            && Eval("SUM(A,B)", partial, missingAsZero: false) == 80);

        // ---------- 2. 代号永不回收 ----------
        var wsCodes = new AdvancedBonusWorkspace();
        var m1 = new AdvancedMetric { Id = "1", Code = wsCodes.AllocateCode(), Label = "一" };
        var m2 = new AdvancedMetric { Id = "2", Code = wsCodes.AllocateCode(), Label = "二" };
        wsCodes.Metrics.Add(m1); wsCodes.Metrics.Add(m2);
        wsCodes.Metrics.Remove(m1);
        var m3 = new AdvancedMetric { Id = "3", Code = wsCodes.AllocateCode(), Label = "三" };
        Check("高级加分：删除 A 后新变量分配 C，绝不顶用旧字母", m1.Code == "A" && m2.Code == "B" && m3.Code == "C", m3.Code);

        // ---------- 3. 表头识别（两行表头 + 班级列） ----------
        var schoolRows = new List<IReadOnlyList<string>>
        {
            new[] { "学校", "班级", "姓名", "语文", "", "数学", "" },
            new[] { "", "", "", "分数", "名次", "分数", "名次" },
            new[] { "一中", "3", "张三", "88", "1", "92", "1" },
            new[] { "一中", "3", "李四", "70", "2", "85", "2" },
            new[] { "一中", "4", "外班生", "60", "9", "60", "9" },
            new[] { "一中", "", "平均分", "79", "", "88", "" },
        };
        var schoolDs = AdvancedDatasetBuilder.FromGrid(new SheetGrid("统考", schoolRows), "统考", AdvancedSourceKind.Spreadsheet);
        Check("高级表格：自动跳过两行表头的子表头", schoolDs.HeaderRow == 0 && schoolDs.DataStartRow == 2, $"{schoolDs.HeaderRow}/{schoolDs.DataStartRow}");
        Check("高级表格：认出姓名列、班级列并合并科目表头",
            schoolDs.NameColumn == 2 && schoolDs.ClassColumn == 1 && schoolDs.Headers.Contains("语文") && schoolDs.Headers.Contains("数学"),
            string.Join("|", schoolDs.Headers));
        var metricsForSchool = new List<AdvancedMetric>();
        foreach (var (h, c) in schoolDs.Headers.Select((h, i) => (h, i)).Where(x => x.h is "语文" or "数学"))
            metricsForSchool.Add(new AdvancedMetric { Code = "A", Label = h, DatasetId = schoolDs.Id, ColumnIndex = c });
        Check("高级表格：名次、班级列不会被自动选作数值列", metricsForSchool.Count == 2, metricsForSchool.Count.ToString());

        schoolDs.ClassFilter = "3";
        var roster = new List<Student>
        {
            new() { Id = "s1", Name = "张三", StudentNo = "01", SeatNo = 1 },
            new() { Id = "s2", Name = "李四", StudentNo = "02", SeatNo = 2 },
            new() { Id = "s3", Name = "王芳", StudentNo = "03", SeatNo = 3 },
            new() { Id = "s4", Name = "同名", StudentNo = "04", SeatNo = 4 },
            new() { Id = "s5", Name = "同名", StudentNo = "05", SeatNo = 5 },
        };
        var schoolVals = AdvancedBonusEngine.ExtractDatasetValues(schoolDs, metricsForSchool, roster);
        var mYu = metricsForSchool.First(m => m.Label == "语文");
        Check("高级表格：按班级筛选且汇总行不进学生数据",
            schoolVals[mYu.Id].Count == 2 && schoolVals[mYu.Id]["s1"] == 88, string.Join(",", schoolVals[mYu.Id].Keys));

        // ---------- 4. 重复学生模式、序号剥离、同名与学号匹配 ----------
        var dupGrid = new SheetGrid("两次", [
            new[] { "姓名", "得分" },
            new[] { "1、张三", "80" },
            new[] { "张三", "100" },
            new[] { "王 芳", "90" },
            new[] { "同名", "55" },
        ]);
        var dupDs = AdvancedDatasetBuilder.FromGrid(dupGrid, "两次", AdvancedSourceKind.Spreadsheet);
        var mDup = new AdvancedMetric { Code = "A", Label = "得分", DatasetId = dupDs.Id, ColumnIndex = dupDs.Headers.Count > 1 ? 1 : 0 };
        var matchedPreview = AdvancedRowMatcher.Match(dupDs, roster);
        Check("高级匹配：序号被剥掉、带空格姓名归一、同名不硬猜",
            matchedPreview.Count(r => r.StudentId == "s1") == 2 && matchedPreview.Any(r => r.StudentId == "s3")
            && matchedPreview.Any(r => r.Status == AdvancedRowMatchStatus.DuplicateName));

        double? DupVal(string mode)
        {
            dupDs.DuplicateMode = mode;
            var map = AdvancedBonusEngine.ExtractDatasetValues(dupDs, [mDup], roster);
            return map[mDup.Id].GetValueOrDefault("s1");
        }
        Check("高级匹配：重复学生 取首次/取末次/平均/累加 四种口径",
            DupVal(AdvancedDuplicateModes.First) == 80 && DupVal(AdvancedDuplicateModes.Last) == 100
            && DupVal(AdvancedDuplicateModes.Average) == 90 && DupVal(AdvancedDuplicateModes.Sum) == 180);

        // 用学号区分同名
        var noGrid = new SheetGrid("同名表", [
            new[] { "考号", "姓名", "分数" },
            new[] { "05", "同名", "77" },
        ]);
        var noDs = AdvancedDatasetBuilder.FromGrid(noGrid, "同名表", AdvancedSourceKind.Spreadsheet);
        var noM = new AdvancedMetric { Code = "A", Label = "分数", DatasetId = noDs.Id, ColumnIndex = 2 };
        var noVals = AdvancedBonusEngine.ExtractDatasetValues(noDs, [noM], roster);
        Check("高级匹配：同名学生可按学号精确区分", noDs.StudentNoColumn == 0 && noVals[noM.Id].GetValueOrDefault("s5") == 77 && noVals[noM.Id].Count == 1,
            string.Join(",", noVals[noM.Id].Select(kv => $"{kv.Key}={kv.Value}")));

        // ---------- 5. 多源 + 现有数据混合计算与折算 ----------
        var mixWs = new AdvancedBonusWorkspace { MissingAsZero = false };
        var ds1 = AdvancedDatasetBuilder.FromGrid(new SheetGrid("语文表", [["姓名", "分数"], ["张三", "80"], ["李四", "缺考"]]), "语文表", AdvancedSourceKind.Spreadsheet);
        var ds2 = AdvancedDatasetBuilder.FromGrid(new SheetGrid("数学表", [["姓名", "分数"], ["张三", "100"], ["李四", "80"]]), "数学表", AdvancedSourceKind.Spreadsheet);
        mixWs.Datasets.AddRange([ds1, ds2]);
        var cA = new AdvancedMetric { Id = "m1", Code = "A", Label = "语文", DatasetId = ds1.Id, ColumnIndex = 1 };
        var cB = new AdvancedMetric { Id = "m2", Code = "B", Label = "数学", DatasetId = ds2.Id, ColumnIndex = 1 };
        var cC = new AdvancedMetric { Id = "m3", Code = "C", Label = "积分", DatasetId = "existing", ColumnIndex = 0 };
        mixWs.Metrics.AddRange([cA, cB, cC]);
        mixWs.Formula = "A*40%+B*40%+C*20%";
        mixWs.ConvertMode = AdvancedConvertMode.ScaleOffset;
        mixWs.Coefficient = 0.2;
        var mergedVals = new Dictionary<string, Dictionary<string, double?>>
        {
            [cA.Id] = new() { ["s1"] = 80 }, // 张三 80，李四缺考（无值）
            [cB.Id] = new() { ["s1"] = 100, ["s2"] = 80 },
            [cC.Id] = new() { ["s1"] = 10, ["s2"] = 20 },
        };
        var calc = AdvancedBonusEngine.Calculate(mixWs, mergedVals, roster);
        var zhang = calc.Rows.First(r => r.StudentId == "s1");
        var li = calc.Rows.First(r => r.StudentId == "s2");
        Check("高级计算：多表+现有积分加权，结果可预期且先不勾选缺数据的人",
            zhang.RawValue == 74 && zhang.ComputedDelta == 15 && zhang.Include
            && !li.CanCalculate && !li.Include && calc.CompileError is null,
            $"张三={zhang.RawValue}/{zhang.ComputedDelta} 李四={li.StatusText}");

        mixWs.MissingAsZero = true;
        var calcZero = AdvancedBonusEngine.Calculate(mixWs, mergedVals, roster);
        Check("高级计算：切缺失按 0 后李四也能算出值",
            calcZero.Rows.First(r => r.StudentId == "s2").CanCalculate);

        mixWs.ConvertMode = AdvancedConvertMode.Threshold;
        mixWs.Threshold = 70;
        mixWs.PassDelta = 5;
        mixWs.FailDelta = -1;
        Check("高级折算：分数线达标加 5、不达标 -1、按 0 模式李四也算",
            AdvancedBonusEngine.Calculate(mixWs, mergedVals, roster).Rows.First(r => r.StudentId == "s1").ComputedDelta == 5
            && AdvancedBonusEngine.Calculate(mixWs, mergedVals, roster).Rows.First(r => r.StudentId == "s2").ComputedDelta == -1);
        mixWs.ConvertMode = AdvancedConvertMode.PerPoints;
        mixWs.PerPoints = 20; mixWs.PerBonus = 2;
        Check("高级折算：每满 N 分加 M 分", AdvancedBonusEngine.Calculate(mixWs, mergedVals, roster).Rows.First(r => r.StudentId == "s1").ComputedDelta == 6);

        // 公式完全不引用变量时不默认给全班乱加分
        mixWs.ConvertMode = AdvancedConvertMode.Direct;
        mixWs.Formula = "5";
        var constRows = AdvancedBonusEngine.Calculate(mixWs, mergedVals, roster).Rows;
        Check("高级安全：公式未引用任何变量时默认不勾选，防误给全班加分", constRows.All(r => !r.Include));

        // ---------- 6. OCR Markdown / 坐标词块 / 粘贴文本 ----------
        var md = """
            <table>
            <tr><td colspan="2">第一页成绩</td></tr>
            <tr><td>姓名</td><td>分数</td></tr>
            <tr><td>张三</td><td>88</td></tr>
            <tr><td>李四</td><td>91</td></tr>
            </table>
            <table><tr><td>姓名</td><td>作业分</td></tr><tr><td>张三</td><td>6</td></tr></table>
            """;
        var mdGrids = AdvancedTableParser.FromMarkdown(md);
        Check("高级 OCR：一张识别结果里多个 HTML 表格拆成多张数据源", mdGrids.Count == 2, mdGrids.Count.ToString());
        var mdDs = AdvancedDatasetBuilder.FromGrid(mdGrids[0], "P1", AdvancedSourceKind.Ocr);
        var mdMetric = new AdvancedMetric { Code = "A", Label = "分数", DatasetId = mdDs.Id, ColumnIndex = 1 };
        var mdVals = AdvancedBonusEngine.ExtractDatasetValues(mdDs, [mdMetric], roster);
        Check("高级 OCR：标题合并行被跳过，表头与分数对齐", mdVals[mdMetric.Id].GetValueOrDefault("s1") == 88 && mdVals[mdMetric.Id].Count == 2);

        var pipe = AdvancedTableParser.FromMarkdown("| 姓名 | 语文 | 数学 |\n| --- | --- | --- |\n| 张三 | 81 | 92 |\n| 李四 | 75 | 80 |");
        Check("高级 OCR：Markdown 管道表格也能读", pipe.Count == 1 && pipe[0].ColumnCount == 3 && pipe[0].RowCount == 3);

        var tokens = new List<OcrToken>
        {
            new("姓名", 100, 20, 40, 20), new("语文", 240, 20, 40, 20), new("数学", 380, 20, 40, 20),
            new("张", 102, 60, 20, 20), new("三", 125, 60, 20, 20), new("88", 245, 60, 30, 20), new("92", 385, 60, 30, 20),
            new("李四", 100, 100, 40, 20), new("75", 245, 100, 30, 20), new("80", 385, 100, 30, 20),
        };
        var tokGrid = AdvancedTableParser.FromTokens(tokens);
        var tokDs = AdvancedDatasetBuilder.FromGrid(tokGrid, "词块", AdvancedSourceKind.Ocr);
        var tokMetrics = tokDs.Headers.Select((h, i) => new { h, i }).Where(x => x.h is "语文" or "数学")
            .Select((x, k) => new AdvancedMetric { Code = k == 0 ? "A" : "B", Label = x.h, DatasetId = tokDs.Id, ColumnIndex = x.i }).ToList();
        var tokVals = AdvancedBonusEngine.ExtractDatasetValues(tokDs, tokMetrics, roster);
        Check("高级 OCR：多列词块按 X 对齐到语文与数学两列且不串列",
            tokMetrics.Count == 2 && tokVals[tokMetrics[0].Id].GetValueOrDefault("s1") == 88
            && tokVals[tokMetrics[1].Id].GetValueOrDefault("s1") == 92 && tokVals[tokMetrics[1].Id].GetValueOrDefault("s2") == 80,
            string.Join(" / ", tokMetrics.Select(m => m.Label + "=" + string.Join(",", tokVals[m.Id].Select(kv => $"{kv.Key}:{kv.Value}")))));

        var pasteGrid = AdvancedTableParser.FromPlainText("姓名\t周测\t作业\r\n张三\t85\t9\r\n李四\t缺考\t10");
        var pasteDs = AdvancedDatasetBuilder.FromGrid(pasteGrid, "剪贴板", AdvancedSourceKind.TextPaste);
        Check("高级粘贴：Excel 制表符粘贴识别多列", pasteDs.Headers.Count >= 3 && pasteDs.NameColumn == 0 && pasteDs.DataStartRow == 1,
            string.Join("|", pasteDs.Headers));

        var spaceGrid = AdvancedTableParser.FromPlainText("序号 姓名 成绩\n1. 王 芳 78\n2. 张三 缺考");
        var spaceDs = AdvancedDatasetBuilder.FromGrid(spaceGrid, "空格文本", AdvancedSourceKind.TextPaste);
        Check("高级粘贴：序号/空格姓名/缺考混合文本解析", spaceDs.RawGridRows.Count == 3 && spaceDs.NameColumn == 0 && spaceDs.SuggestMetricColumnsOrDefault().Contains(1),
            string.Join(" | ", spaceDs.Headers));

        // ---------- 7. 本地存储：绝不写 outbox、不动 user_version、按班隔离、重置后重建 ----------
        var tmpDir = Path.Combine(Path.GetTempPath(), "cp-advb-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(tmpDir);
        var dbPath = Path.Combine(tmpDir, "test.db");
        try
        {
            var db = new Database(dbPath);
            db.Initialize();
            using (var clearConn = db.Open())
            using (var cmd = clearConn.CreateCommand())
            {
                cmd.CommandText = "DELETE FROM outbox";
                cmd.ExecuteNonQuery();
            }

            static int ScalarInt(Database d, string sql)
            {
                using var conn = d.Open();
                using var c = conn.CreateCommand();
                c.CommandText = sql;
                return Convert.ToInt32(c.ExecuteScalar());
            }

            var store = new AdvancedBonusStore(db);
            var versionBefore = ScalarInt(db, "PRAGMA user_version");
            var settingsBefore = ScalarInt(db, "SELECT COUNT(*) FROM settings");
            wsCodes.Formula = "B*0.1";
            wsCodes.Datasets.Add(ds1);
            store.Save("CLASS_K1", wsCodes);
            store.Save("CLASS_K1", wsCodes);

            Check("高级存储：保存多次后本班只有一份草稿、user_version 不变",
                store.RowCount("CLASS_K1") == 1 && ScalarInt(db, "PRAGMA user_version") == versionBefore);
            Check("高级存储：写草稿完全不产生 outbox 同步任务、不写 settings 键",
                ScalarInt(db, "SELECT COUNT(*) FROM outbox") == 0 && ScalarInt(db, "SELECT COUNT(*) FROM settings") == settingsBefore);
            var loaded = store.Load("CLASS_K1");
            Check("高级存储：读回草稿公式、数据集、保留代号完整",
                loaded is { Formula: "B*0.1" } && loaded.Datasets.Count == 1 && loaded.ReservedCodes.SequenceEqual(wsCodes.ReservedCodes));
            Check("高级存储：不同班级键互相隔离", store.Load("CLASS_K2") is null);
            store.Delete("CLASS_K1");
            Check("高级存储：清空本班草稿不碰其他表", store.Load("CLASS_K1") is null && ScalarInt(db, "SELECT COUNT(*) FROM outbox") == 0);

            db.WipeInPlace();
            db.Initialize();
            Check("高级存储：本机重置后能重建本地草稿表且为空", new AdvancedBonusStore(db).RowCount("CLASS_K1") == 0);

            // 手动忽略行哨兵：忽略后不再按姓名自动匹配，清除 AssignedStudentId 后恢复自动匹配
            var ignoreGrid = new SheetGrid("t", [
                new List<string> { "姓名", "分数" },
                new List<string> { "张三", "88" },
                new List<string> { "张三", "20" },
            ]);
            var ignoreDs = AdvancedDatasetBuilder.FromGrid(ignoreGrid, "测试", AdvancedSourceKind.Spreadsheet);
            ignoreDs.RawGridRows[1].AssignedStudentId = AdvancedRowMatcher.IgnoreSentinel;
            var mIgnore = AdvancedRowMatcher.Match(ignoreDs, roster);
            Check("逐行修正：标记忽略的行即使姓名能对上也不入账",
                mIgnore[0].StudentId is null && mIgnore[1].StudentId == roster[0].Id);
            ignoreDs.RawGridRows[1].AssignedStudentId = null;
            var mRestore = AdvancedRowMatcher.Match(ignoreDs, roster);
            Check("逐行修正：清除忽略哨兵后恢复按姓名自动匹配",
                mRestore[0].StudentId == roster[0].Id);
            Check("默认公式：多变量默认取全部变量的平均值",
                AdvancedBonusEngine.SuggestDefaultFormula([
                    new AdvancedMetric { Code = "A" }, new AdvancedMetric { Code = "B" }, new AdvancedMetric { Code = "C" }
                ]) == "AVERAGE(A,B,C)");

            // 图形积木：分词显示中文、重组后计算结果不变、半成品不抛异常
            var fm = new List<AdvancedMetric>
            {
                new() { Id = "m1", Code = "A", Label = "语文作文" },
                new() { Id = "m2", Code = "B", Label = "数学测验" },
            };
            var toks = AdvancedFormula.TokenizeForDisplay("AVERAGE(A, B) * 0.2 + 数学测验", fm);
            Check("图形积木：代号与中文别名都显示中文名积木",
                toks.Where(t => t.Kind == AdvancedFormulaTokenKind.Variable).All(t => t.Display == "语文作文" || t.Display == "数学测验")
                && toks.Any(t => t.Kind == AdvancedFormulaTokenKind.Function && t.Display == "平均值"));
            var joined = AdvancedFormula.JoinTokens(toks);
            Check("图形积木：积木拼回公式后可正常编译求值",
                AdvancedFormula.Compile(joined, fm).Success
                && AdvancedFormula.Compile(joined, fm).Program!.Evaluate(new Dictionary<string, double?> { ["m1"] = 80, ["m2"] = 100 }, false).Value == 118);
            // 删掉中间一块再拼回也不抛错
            toks.RemoveAt(3);
            var removedJoined = AdvancedFormula.JoinTokens(toks);
            Check("图形积木：删除一块后剩余 token 仍可安全拼接", removedJoined.Length > 0);
            var badToks = AdvancedFormula.TokenizeForDisplay("A + [未闭合 * 99 @", fm);
            Check("图形积木：括号未闭合或陌生字符分词不抛异常且能标出未知块",
                badToks.Count > 0 && badToks.Any(t => t.Kind == AdvancedFormulaTokenKind.Unknown));

            var descAvg = AdvancedFormula.DescribeChinese("AVERAGE(A,B)*0.2", fm);
            Check("大白话解读：显示中文科目名且出现平均值说法，不露英文代号",
                descAvg.Contains("语文作文") && descAvg.Contains("数学测验") && descAvg.Contains("平均值") && !descAvg.Contains("AVG"));
            var descIf = AdvancedFormula.DescribeChinese("IF(B>=90, 10, -2)", fm);
            Check("大白话解读：IF 翻译成「如果…就取…否则…」条件句",
                descIf.Contains("如果") && descIf.Contains("≥") && descIf.Contains("否则"));
            var subText = AdvancedFormula.SubstituteValues("AVERAGE(A,B)", fm, new Dictionary<string, double?> { ["m1"] = 80, ["m2"] = null });
            Check("学生代入试算：变量替换成该生分数，缺失显示「缺失」",
                subText.Contains("80") && subText.Contains("缺失"));

            // 排名段区分运算：同分并列同名次、多种段内算法、缺考/漏段处理、纯分段不依赖公式
            var rankStudents = Enumerable.Range(1, 6).Select(i => new Student { Id = $"r{i}", Name = $"学生{i}", StudentNo = i.ToString(), Active = true }).ToList();
            var scoreMap = new Dictionary<string, double?>
            {
                ["r1"] = 100, ["r2"] = 90, ["r3"] = 90, ["r4"] = 70, ["r5"] = 50, ["r6"] = null,
            };
            var rankVals = new Dictionary<string, Dictionary<string, double?>> { ["m2"] = scoreMap };
            var rankWs = new AdvancedBonusWorkspace
            {
                Metrics = fm.Select(m => m.Clone()).ToList(),
                ConvertMode = AdvancedConvertMode.RankBands,
                RankMetricId = "m2",
                RankOrder = AdvancedRankOrder.HighToLow,
                Formula = "A+", // 故意写错公式：纯固定分/系数分段不应被公式错误拖死
                RoundMode = AdvancedRoundMode.AwayFromZero,
                RankBands =
                [
                    new() { FromRank = 1, ToRank = 1, Action = AdvancedRankBandAction.FixedDelta, Value = 20 },
                    new() { FromRank = 2, ToRank = 3, Action = AdvancedRankBandAction.ScoreTimesFactor, Value = 0.1 },
                    new() { FromRank = 4, ToRank = 0, Action = AdvancedRankBandAction.Skip, Value = 0 },
                ],
            };
            var rSum = AdvancedBonusEngine.Calculate(rankWs, rankVals, rankStudents);
            Check("排名段：纯分段模式不依赖公式语法，并列第2后下一名是第4",
                rSum.CompileError is null && rSum.ConfigError is null
                && rSum.Rows.First(r => r.StudentId == "r1").Rank == 1
                && rSum.Rows.First(r => r.StudentId == "r2").Rank == 2
                && rSum.Rows.First(r => r.StudentId == "r3").Rank == 2
                && rSum.Rows.First(r => r.StudentId == "r4").Rank == 4
                && rSum.Rows.First(r => r.StudentId == "r5").Rank == 5);
            Check("排名段：不同分段分别按固定分、表内分数×系数、不加分计算",
                rSum.Rows.First(r => r.StudentId == "r1").ComputedDelta == 20
                && rSum.Rows.First(r => r.StudentId == "r2").ComputedDelta == 9
                && rSum.Rows.First(r => r.StudentId == "r3").ComputedDelta == 9
                && rSum.Rows.First(r => r.StudentId == "r4").ComputedDelta == 0
                && !rSum.Rows.First(r => r.StudentId == "r4").Include
                && rSum.Rows.First(r => r.StudentId == "r2").StatusText.Contains("第 2 名"));
            Check("排名段：缺考未排名学生默认不处理；设固定扣分时也默认不勾选防误扣",
                !rSum.Rows.First(r => r.StudentId == "r6").CanCalculate
                && !rSum.Rows.First(r => r.StudentId == "r6").Include);
            rankWs.UnrankedDelta = -5;
            var rUnrank = AdvancedBonusEngine.Calculate(rankWs, rankVals, rankStudents);
            Check("排名段：未排名固定扣 5 分生效但不自动勾选",
                rUnrank.Rows.First(r => r.StudentId == "r6").CanCalculate
                && rUnrank.Rows.First(r => r.StudentId == "r6").ComputedDelta == -5
                && !rUnrank.Rows.First(r => r.StudentId == "r6").Include);
            rankWs.UnrankedDelta = 0;

            rankWs.RankOrder = AdvancedRankOrder.LowToHigh;
            var rLow = AdvancedBonusEngine.Calculate(rankWs, rankVals, rankStudents);
            Check("排名段：分数低者排第 1（适合扣分表/用时表）", rLow.Rows.First(r => r.StudentId == "r5").Rank == 1);
            rankWs.RankOrder = AdvancedRankOrder.HighToLow;

            // 区间漏段与 FormulaTimesFactor 引用公式结果
            var gapWs = rankWs.Clone();
            gapWs.RankBands = [new AdvancedRankBand { FromRank = 1, ToRank = 2, Action = AdvancedRankBandAction.FixedDelta, Value = 5 }];
            var rGap = AdvancedBonusEngine.Calculate(gapWs, rankVals, rankStudents);
            Check("排名段：没落入任何分段的学生不自动入账并说明原因",
                !rGap.Rows.First(r => r.StudentId == "r4").CanCalculate && rGap.Rows.First(r => r.StudentId == "r4").StatusText.Contains("不在任何分段"));

            var fBandWs = new AdvancedBonusWorkspace
            {
                Metrics = fm.Select(m => m.Clone()).ToList(),
                Formula = "B * 0.5",
                ConvertMode = AdvancedConvertMode.RankBands,
                RankMetricId = "m2",
                RankBands = [new AdvancedRankBand { FromRank = 2, ToRank = 0, Action = AdvancedRankBandAction.FormulaTimesFactor, Value = 0.2 }],
            };
            var rF = AdvancedBonusEngine.Calculate(fBandWs, rankVals, rankStudents);
            Check("排名段：某段按公式结果×系数折算（数学90×0.5×0.2=9）",
                rF.Rows.First(r => r.StudentId == "r2").ComputedDelta == 9);

            var badCfgWs = rankWs.Clone();
            badCfgWs.RankBands = [new AdvancedRankBand { FromRank = 10, ToRank = 5 }];
            Check("排名段：起始大于结束名次给出明确配置错误",
                AdvancedBonusEngine.Calculate(badCfgWs, rankVals, rankStudents).ConfigError is not null);

            // JSON 兼容：新字段随草稿保存/恢复，旧草稿 JSON 缺字段也不出错
            var jsonRank = AdvancedBonusJson.Deserialize(AdvancedBonusJson.Serialize(rankWs))!;
            Check("排名段草稿 JSON 持久化：ConvertMode 与 RankBands 完整往返",
                jsonRank.ConvertMode == AdvancedConvertMode.RankBands && jsonRank.RankBands.Count == 3
                && jsonRank.RankMetricId == "m2" && jsonRank.RankOrder == AdvancedRankOrder.HighToLow);
            var oldJson = "{\"Version\":1,\"Formula\":\"A+B\",\"ConvertMode\":1}";
            var oldBack = AdvancedBonusJson.Deserialize(oldJson)!;
            Check("旧草稿 JSON 反序列化自动带默认排名段配置", oldBack.RankBands != null && oldBack.ConvertMode == AdvancedConvertMode.ScaleOffset);

            // Excel 导出
            var xlsx = AdvancedBonusExport.Build("A+B", "第1周期", [cA],
                [new AdvancedExportRow("张三", "01", "74", "+15", "可入账", "A+B")]);
            var expDir = Path.Combine(tmpDir, "export");
            Directory.CreateDirectory(expDir);
            var xlsxPath = Path.Combine(expDir, "out.xlsx");
            File.WriteAllBytes(xlsxPath, xlsx);
            var back = ExcelReader.Read(xlsxPath);
            Check("高级导出：结果 Excel 生成并可回读", back.RowCount == 2 && back.Cell(1, 0) == "张三" && back.Cell(1, 3) == "15",
                $"{back.RowCount} 行 / {back.Cell(1, 3)}");
        }
        finally
        {
            try { Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools(); } catch { }
            try { Directory.Delete(tmpDir, recursive: true); } catch { }
        }
    }

    private static List<int> SuggestMetricColumnsOrDefault(this AdvancedDataset ds) =>
        AdvancedDatasetBuilder.SuggestMetricColumns(ds.RawGridRows, ds.Headers, ds.DataStartRow, ds.NameColumn, ds.StudentNoColumn, ds.ClassColumn);
}
