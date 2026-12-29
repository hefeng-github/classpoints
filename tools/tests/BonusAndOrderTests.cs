using ClassPoints.Core;
using ClassPoints.Data;

namespace ClassPoints.Tests;

/// <summary>
/// 本次四件事里能脱离 UI 测的部分：
/// ① 页面顺序（兼容旧顺序串里还没有 Misc 序号、忽略乱码和重复）；
/// ② 手写成绩单 OCR 坐标词块 → 姓名+分数配对与三种换算；
/// ③ 加减分表格解析（表头/无表头/非法值）与导出 Excel 回读；
/// ④ 跨周期同名考试不再串到上一周期、周期重置后本周期列表为空、一次性加平时分入账与撤销。
/// </summary>
internal static class BonusAndOrderTests
{
    public static void Run(Action<string, bool, string> report)
    {
        void Check(string name, bool ok, string detail = "") => report(name, ok, detail);

        // ---- 1. 页面顺序 ----
        Check("页面顺序：未设置时用默认顺序", PageOrder.Apply([0, 2, 8], null).SequenceEqual([0, 2, 8]));
        Check("页面顺序：已保存的排在前面、没保存的新页按默认相对顺序补在末尾",
            PageOrder.Apply([0, 1, 2, 3, 10], "2,0").SequenceEqual([2, 0, 1, 3, 10]),
            string.Join(",", PageOrder.Apply([0, 1, 2, 3, 10], "2,0")));
        Check("页面顺序：忽略乱码、重复和不存在的序号且同位保持稳定",
            PageOrder.Apply([0, 1, 2], "99,2,2,abc,1").SequenceEqual([2, 1, 0]),
            string.Join(",", PageOrder.Apply([0, 1, 2], "99,2,2,abc,1")));
        Check("页面顺序：序列化回读一致",
            PageOrder.Apply([5, 0, 10], PageOrder.Serialize(new[] { 10, 0, 5 })).SequenceEqual([10, 0, 5]));

        // ---- 学生名单（纯内存对象，给 Core 解析器用） ----
        var roster = new List<Student>
        {
            new() { Id = "s_zhangsan", Name = "张三", SeatNo = 1 },
            new() { Id = "s_lisi", Name = "李四", SeatNo = 2 },
            new() { Id = "s_wangfang", Name = "王芳", SeatNo = 3 },
            new() { Id = "s_zhaoliu", Name = "赵六", SeatNo = 4 },
            new() { Id = "s_sunqi", Name = "孙七", SeatNo = 5 },
            new() { Id = "s_zhouba", Name = "周八", SeatNo = 6 },
            new() { Id = "s_wujiu", Name = "吴九", SeatNo = 7 },
            new() { Id = "s_zhengshi", Name = "郑十", SeatNo = 8 },
            new() { Id = "s_chenyi", Name = "陈一", SeatNo = 9 },
            new() { Id = "s_same1", Name = "同名", SeatNo = 10 },
            new() { Id = "s_same2", Name = "同名", SeatNo = 11 },
        };

        // ---- 2. 手写成绩单 OCR 坐标解析 ----
        var tokens = new List<OcrToken>
        {
            // 表头行：必须被滤掉
            new("姓名", 50, 40, 40, 20), new("分数", 140, 40, 40, 20),
            // 第 1 行：双栏 + 两侧都有序号，序号不能进分值、也不能挡住另一栏
            new("1", 20, 100, 12, 20), new("张三", 50, 100, 40, 20), new("86", 140, 100, 30, 20),
            new("26", 290, 100, 22, 20), new("李四", 330, 100, 40, 20), new("92", 430, 100, 30, 20),
            // 第 2 行：名字被 OCR 拆成「王」「芳」两个字块
            new("王", 50, 160, 20, 20), new("芳", 73, 160, 20, 20), new("78", 140, 160, 30, 20),
            // 第 3 行：姓名和分数连成一个词
            new("赵六88", 50, 220, 90, 20),
            // 第 4~6 行：+5、扣2、脱离的减号 + 数字
            new("孙七", 50, 280, 40, 20), new("+5", 140, 280, 30, 20),
            new("周八", 50, 340, 40, 20), new("扣2", 140, 340, 34, 20),
            new("吴九", 50, 400, 40, 20), new("-", 134, 400, 12, 20), new("3", 150, 400, 14, 20),
            // 第 7 行：缺分数（另一行的分数不能被顺手拿过来！下一行只隔 44 像素且是下一行 Y）
            new("郑十", 50, 460, 40, 20),
            // 第 8 行：OCR 把 0 认成 O
            new("陈一", 50, 520, 40, 20), new("8O", 140, 520, 30, 20),
            // 汇总行：不能当成学生入账
            new("平均分", 50, 580, 50, 20), new("82", 140, 580, 30, 20),
        };

        var ocrRows = HandwrittenSheetParser.ParseTokens(tokens, roster);
        string Detail(HandwrittenRow? r) => r is null ? "(没这行)" : $"{r.RawName}/{r.RawScoreText}/delta={r.Delta}/kind={r.Kind}/inc={r.Include}";

        var zs = ocrRows.FirstOrDefault(r => r.RawName == "张三");
        Check("OCR：单栏配姓名与分数且忽略行首序号", zs is { Score: 86, Delta: 86, Matched: not null }, Detail(zs));
        var ls = ocrRows.FirstOrDefault(r => r.RawName == "李四");
        Check("OCR：同一视觉行上的第二栏「序号+姓名+分数」单独成对", ls is { Score: 92, Delta: 92 }, Detail(ls));
        Check("OCR：拆开的相邻中文姓名字符合并", ocrRows.FirstOrDefault(r => r.RawName == "王芳") is { Delta: 78 });
        Check("OCR：「赵六88」连写拆出姓名和分数", ocrRows.FirstOrDefault(r => r.RawName == "赵六") is { Score: 88 });
        Check("OCR：+5 识别为正分", ocrRows.FirstOrDefault(r => r.RawName == "孙七") is { Delta: 5 });
        Check("OCR：「扣2」识别为 -2", ocrRows.FirstOrDefault(r => r.RawName == "周八") is { Delta: -2 });
        Check("OCR：分离的减号与数字合成 -3", ocrRows.FirstOrDefault(r => r.RawName == "吴九") is { Delta: -3 });
        Check("OCR：字母 O 混进数字按 0 处理", ocrRows.FirstOrDefault(r => r.RawName == "陈一") is { Delta: 80 });
        var zsMissing = ocrRows.FirstOrDefault(r => r.RawName == "郑十");
        Check("OCR：本行没数字时不串下一行的分数", zsMissing is { Score: null, Delta: 0, Include: false }, Detail(zsMissing));
        Check("OCR：表头与汇总行不产出入账行",
            !ocrRows.Any(r => r.Kind == ScoreMatchKind.Matched && r.RawName.Contains("姓名")) &&
            ocrRows.First(r => r.RawName == "平均分") is { Kind: ScoreMatchKind.Summary, Include: false });

        var th = HandwrittenSheetParser.ParseTokens(tokens, roster, BonusConvertMode.Threshold, 90, 3, 10);
        Check("OCR 换算：达标加分模式只勾线上的人且加固定分",
            th.First(r => r.RawName == "李四") is { Delta: 3, Include: true } &&
            th.First(r => r.RawName == "张三") is { Delta: 0, Include: false });
        var per = HandwrittenSheetParser.ParseTokens(tokens, roster, BonusConvertMode.PerPoints, 60, 5, 10);
        Check("OCR 换算：每满 10 分加 1（86→8，92→9）",
            per.First(r => r.RawName == "张三").Delta == 8 && per.First(r => r.RawName == "李四").Delta == 9);

        // 改名后重新匹配
        var missRow = new HandwrittenRow { RawName = "张3" };
        missRow.ApplyMatch(roster);
        missRow.RawName = "张三";
        missRow.ApplyMatch(roster);
        Check("OCR：改名后重新匹配能挂上学生", missRow.Kind == ScoreMatchKind.Matched && missRow.Matched?.Id == "s_zhangsan");

        // ---- 3. 加减分表格解析 ----
        var bonusGrid = new SheetGrid("t", new List<IReadOnlyList<string>>
        {
            new[] { "序号", "姓名", "加减分", "备注" },
            new[] { "1", "张三", "+5", "课堂" },
            new[] { "2", "李四", "扣2", "迟到" },
            new[] { "3", "名单外", "3", "" },
            new[] { "4", "同名", "2", "" },
            new[] { "5", "王芳", "abc", "" },
            new[] { "6", "郑十", "0", "不变" },
        });
        var bp = BonusSheetParser.Parse(bonusGrid, roster);
        Check("加分表：认出姓名列/加减分列/备注列",
            bp.Layout.NameColumn == 1 && bp.Layout.DeltaColumn == 2 && bp.Layout.NoteColumn == 3);
        Check("加分表：正负号、扣字、未匹配、同名、非法值、0 分各自归类",
            bp.ImportableCount == 2 && bp.TotalDelta == 3 &&
            bp.Rows[1].Delta == -2 && bp.Rows[1].RawNote == "迟到" &&
            bp.Rows[2].Kind == ScoreMatchKind.Unmatched && !bp.Rows[2].Importable &&
            bp.Rows[3].Kind == ScoreMatchKind.Duplicate && !bp.Rows[3].Importable &&
            bp.Rows[4].Kind == ScoreMatchKind.Invalid && !bp.Rows[4].Importable &&
            !bp.Rows[5].Importable, bp.SummaryText);

        var noHeader = new SheetGrid("nh", new List<IReadOnlyList<string>>
        {
            new[] { "张三", "4" },
            new[] { "李四", "-1" },
        });
        var nh = BonusSheetParser.Parse(noHeader, roster);
        Check("加分表：没有表头时第一行学生也不丢",
            nh.Layout.HeaderRow == -1 && nh.ImportableCount == 2 && nh.Rows[0].RawName == "张三", nh.SummaryText);

        // ---- 4. 临时库：考试跨周期隔离、周期重置后本周期无旧成绩单、平时分入账撤销、Excel 导出回读 ----
        var dir = Path.Combine(Path.GetTempPath(), "cp-bonus-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(dir);
        try
        {
            var db = new Database(Path.Combine(dir, "t.db"));
            db.Initialize();
            var periods = new PeriodRepository(db);
            var exams = new ExamRepository(db);
            var studentsRepo = new StudentRepository(db);
            var audit = new AuditRepository(db);
            var entries = new EntryService(db, audit);
            var op = new Member { Id = "m_owner", DisplayName = "班主任", Role = MemberRole.Owner };

            var st1 = studentsRepo.Insert(new Student { Name = "甲一", SeatNo = 1 });
            var st2 = studentsRepo.Insert(new Student { Name = "乙二", SeatNo = 2 });
            var p1 = periods.Active()!;

            var e1 = exams.ImportScores(p1.Id, "期中考试", 100, "2026-10-10",
                [(st1.Id, (double?)80, false), (st2.Id, (double?)70, false)], "上周期.xlsx");

            var p2 = periods.Rollover("第2周期");
            Check("周期重置：新周期考试列表为空（旧成绩单不再摆在本周期列表里）",
                exams.ListExams(p2.Id).Count == 0 && exams.ListExams(p1.Id).Count == 1);

            var e2 = exams.ImportScores(p2.Id, "期中考试", 100, "2026-12-29",
                [(st1.Id, (double?)95, false), (st2.Id, (double?)88, false)], "本周期.xlsx");
            Check("跨周期同名考试：新建独立场次、不共用旧 examId",
                e2.ExamId != e1.ExamId && exams.GetExam(e1.ExamId)!.PeriodId == p1.Id &&
                exams.GetExam(e2.ExamId)!.PeriodId == p2.Id);
            Check("跨周期同名考试：上一周期成绩单分数没被覆盖",
                exams.Scores(e1.ExamId).Count == 2 && exams.Scores(e1.ExamId).All(s => s.Score is 80 or 70),
                string.Join(",", exams.Scores(e1.ExamId).Select(s => s.Score)));

            var e2Again = exams.ImportScores(p2.Id, "期中考试", 100, "2026-12-29",
                [(st1.Id, (double?)96, false)], "重导.xlsx");
            Check("同周期重导同名考试：仍然整场覆盖本周期这一场",
                e2Again.ExamId == e2.ExamId && exams.ListExams(p2.Id).Count == 1 &&
                exams.Scores(e2.ExamId).Count == 1 && exams.Scores(e2.ExamId)[0].Score == 96);

            // 导出的加分表（模拟手写成绩单转出来的 Excel）直接读回
            var exportPath = Path.Combine(dir, "加分表.xlsx");
            File.WriteAllBytes(exportPath, BonusSheetExport.Build(
                [new BonusExportRow("甲一", 5, "好"), new BonusExportRow("乙二", -2, "迟")]));
            var roundGrid = ExcelReader.Read(exportPath);
            var roundParsed = BonusSheetParser.Parse(roundGrid, [st1, st2]);
            Check("加分 Excel 导出→读回：列宽行数与正负分值都对",
                roundParsed.ImportableCount == 2 && roundParsed.TotalDelta == 3 &&
                roundParsed.Rows[0].Delta == 5 && roundParsed.Rows[1].Delta == -2 && roundParsed.Rows[0].RawNote == "好",
                roundParsed.SummaryText);

            var templatePath = Path.Combine(dir, "模板.xlsx");
            File.WriteAllBytes(templatePath, BonusSheetExport.BuildTemplate(["甲一", "乙二"]));
            var tplParsed = BonusSheetParser.Parse(ExcelReader.Read(templatePath), [st1, st2]);
            Check("导入模板：前两位真实学生姓名预填且能直接读回",
                tplParsed.ImportableCount == 2, tplParsed.SummaryText);

            // 用导出回读的行走一次性 custom 入账
            var oneOff = new Rule { Id = "", Label = "平时分", Delta = 5 };
            var outcome = entries.ApplyBatch(roundParsed.Rows.Where(r => r.Importable)
                .Select(r => new AwardLine(r.Matched!.Id, oneOff, r.Delta, true, r.RawNote)).ToArray(),
                op, "desk.misc", p2.Id);
            Check("表格加分入账到当前周期：合计 +3，走 custom 且不建规则行",
                outcome.Count == 2 && entries.PeriodTotals(p2.Id).GetValueOrDefault(st1.Id) == 5 &&
                entries.PeriodTotals(p2.Id).GetValueOrDefault(st2.Id) == -2 &&
                entries.PeriodTotals(p1.Id).Values.Sum() == 0 &&
                outcome.Entries.All(e => e.RuleId is null && e.Source == "custom"));

            var undoneOne = entries.ReverseSingle(outcome.Entries[0].Id, op, "desk.misc");
            Check("表格加分可在明细里单笔撤销", undoneOne > 0 && entries.PeriodTotals(p2.Id).GetValueOrDefault(st1.Id) == 0);
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }
}
