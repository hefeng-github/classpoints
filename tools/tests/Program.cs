using ClassPoints.Core;
using ClassPoints.Core.Config;
using ClassPoints.Data;
using ClassPoints.Data.Sync;

namespace ClassPoints.Tests;

/// <summary>
/// 自带的断言工具：不引 xunit，一条命令就能跑。
///
///   dotnet run --project tools/tests                 只跑 Core 纯函数（离线，秒级）
///   dotnet run --project tools/tests -- --sync http://127.0.0.1:8787
///                                                    外加一轮真连 Worker 的端到端同步
///
/// 不引测试框架是刻意的：这个项目要在没有 VS、没有 NuGet 外网的教室电脑上也能自检。
/// </summary>
internal static class Program
{
    private static int _pass;
    private static readonly List<string> Failures = [];
    private static string _section = "";

    private static async Task<int> Main(string[] args)
    {
        var syncUrl = "";
        var updateFeed = "";
        for (var i = 0; i < args.Length; i++)
        {
            if (args[i] == "--sync" && i + 1 < args.Length) syncUrl = args[i + 1];
            else if (args[i].StartsWith("--sync=", StringComparison.Ordinal)) syncUrl = args[i]["--sync=".Length..];
            else if (args[i] == "--update-feed" && i + 1 < args.Length) updateFeed = args[i + 1];
            else if (args[i].StartsWith("--update-feed=", StringComparison.Ordinal)) updateFeed = args[i]["--update-feed=".Length..];
        }

        // 排障用：把一份表格读成网格打出来，并说明识别器认成了什么。
        // 老师的成绩单格式千奇百怪，光看"分数无法识别"四个字什么都定不了，得看到原始格子。
        var dumpSheet = args.FirstOrDefault(a => a.StartsWith("--dump-sheet=", StringComparison.Ordinal));
        if (dumpSheet is not null)
        {
            DumpSheet(dumpSheet["--dump-sheet=".Length..]);
            return 0;
        }

        Section("封顶");
        CapTests();
        Section("权重与口径");
        SchemeTests();
        Section("排名");
        RankingTests();
        Section("姓名归一");
        NameTests();
        Section("读卡器协议");
        ReaderTests();
        Section("密码与恢复码");
        SecurityTests();
        Section("成绩单解析");
        ScoreSheetTests();
        Section("CSV");
        CsvTests();
        Section("粘贴文本切行");
        TextLinesTests();
        Section("产品规则（周期 / 班级码 / 角色 / 配置包）");
        DomainTests.Run(Check);
        Section("预配置包");
        ConfigTests.Run(Check);
        Section("全校大表识别");
        GradeSheetTests.Run(Check);
        Section("Excel 读写");
        ExcelTests.Run(Check);
        Section("成绩导出排版");
        ExcelExportTests.Run(Check);
        Section("事件计数");
        CounterTests.Run(Check);
        Section("撤销");
        UndoTests.Run(Check);
        Section("名单软删除");
        StudentListTests.Run(Check);
        Section("班主任唯一");
        MemberTests.Run(Check);
        Section("座位图与自动排座");
        SeatLayoutTests.Run(Check);
        Section("座位约束（区域 / 同桌 / 偏好）");
        SeatRuleTests.Run(Check);
        Section("座位快照");
        SeatSnapshotTests.Run(Check);
        Section("座次表导出");
        SeatSheetTests.Run(Check);
        Section("推送失败分类与出队标记");
        SyncPushTests.Run(Check);
        Section("同步凭据");
        SyncStoreTests.Run(Check);
        Section("周期换编号");
        PeriodRelocatorTests.Run(Check);
        CounterRelocatorTests.Run(Check);
        Section("彻底删除");
        PurgeTests.Run(Check);
        Section("本机重置");
        ResetTests.Run(Check);
        Section("数据目录");
        DataPathTests.Run(Check);
        Section("页面顺序 / 手写成绩单转加分 / 表格加平时分 / 跨周期成绩隔离");
        BonusAndOrderTests.Run(Check);
        CloudOcrParserTests.Run(Check);
        ConsistencyAndBonusTests.Run(Check);
        Section("高级加分（多表/OCR/公式/本机存储）");
        AdvancedBonusTests.Run(Check);
        Section("设备特征码");
        FingerprintTests.Run(Check);
        Section("版本与更新");
        await UpdateTests.RunAsync(Check);

        // 造一份真实的配置包，给"家里导出 → 学校导入"这条链路做验收用
        var makeConfig = args.FirstOrDefault(a => a.StartsWith("--make-config=", StringComparison.Ordinal));
        if (makeConfig is not null)
        {
            var parts = makeConfig["--make-config=".Length..].Split('|');
            var bundle = new ConfigBundle
            {
                CreatedAt = Clock.NowMs(),
                Note = parts.Length > 4 ? parts[4] : "",
                ClassName = parts.Length > 5 ? parts[5] : "初二（3）班",
                SeatRows = 6,
                SeatCols = 8,
                Sync = new ConfigSync { BaseUrl = parts[0], ClassCode = parts[1] },
            };
            if (parts.Length > 2 && parts[2].Length > 0) bundle.Protect(parts[2], null, parts[3]);
            ClassPoints.Data.Config.ConfigBundleFile.Save(bundle, parts[^1]);
            Console.WriteLine("已生成配置包：" + parts[^1]);
            return 0;
        }

        // 造一份样例导出，方便在真实 Excel 里看列宽/表头 —— 版式问题只能靠眼睛验收
        var dumpExport = args.FirstOrDefault(a => a.StartsWith("--dump-export=", StringComparison.Ordinal));
        if (dumpExport is not null)
        {
            var path = dumpExport["--dump-export=".Length..];
            ExcelExportTests.SaveSample(path);
            Console.WriteLine("已生成样例导出：" + path);
            return 0;
        }

        if (!string.IsNullOrWhiteSpace(syncUrl))
        {
            Section("端到端同步（真连 " + syncUrl + "）");
            await SyncTests.RunAsync(syncUrl, Check);
        }

        if (!string.IsNullOrWhiteSpace(updateFeed))
        {
            Section("更新直连（真连 " + updateFeed + "）");
            await ClassPoints.Tests.UpdateTests.RunLiveAsync(updateFeed, Check);
        }

        Console.WriteLine();
        if (Failures.Count == 0)
        {
            Console.WriteLine($"✅ 全部通过：{_pass} 项");
            return 0;
        }

        Console.WriteLine($"❌ 通过 {_pass} 项，失败 {Failures.Count} 项");
        foreach (var f in Failures) Console.WriteLine("   - " + f);
        return 1;
    }

    /// <summary>
    /// 把一份 Excel / CSV 原样打成网格，并说明两个识别器各自认成了什么。
    ///
    /// 存在的理由：老师在界面上只会看到「分数无法识别」「名单里没有这个人」，
    /// 这类现象九成是表头行 / 姓名列 / 分数列挑错了，而光看现象无从判断。
    /// 这里把前十几行格子直接摊开，一眼就能看出该改哪条判定。
    /// </summary>
    private static void DumpSheet(string path)
    {
        var grid = path.EndsWith(".csv", StringComparison.OrdinalIgnoreCase)
            ? CsvFile.Read(path)
            : ExcelReader.Read(path);

        Console.WriteLine($"{Path.GetFileName(path)} · {grid.RowCount} 行 × {grid.ColumnCount} 列");

        var cols = System.Math.Min(grid.ColumnCount, 30);
        for (var r = 0; r < System.Math.Min(grid.RowCount, 12); r++)
        {
            var cells = new List<string>();
            for (var c = 0; c < cols; c++)
            {
                var v = grid.Cell(r, c).Trim().Replace("\r", " ").Replace("\n", " ");
                if (v.Length > 16) v = v[..16] + "…";
                cells.Add(v);
            }
            Console.WriteLine($"  行{r,2}: " + string.Join(" | ", cells));
        }

        Console.WriteLine();
        if (GradeSheet.TryParse(grid, out var grade) && grade is not null)
        {
            Console.WriteLine($"GradeSheet: 表头行 {grade.HeaderRow}，班级列 {grade.ClassColumn}，"
                            + $"姓名列 {grade.NameColumn}，考号列 {grade.NoColumn}，首数据行 {grade.FirstDataRow}");
            Console.WriteLine($"  班级 {grade.Classes.Count} 个：{string.Join(" / ", grade.Classes.Take(12))}");
            Console.WriteLine($"  科目 {grade.Subjects.Count} 个：{string.Join(" / ", grade.Subjects.Take(12).Select(x => x.Label))}");

            // 真投影一次：认对了列的话，这里看到的就是老师会看到的分数
            var first = grade.Subjects[0];
            Console.WriteLine($"  投影「{grade.Classes[0]} · {first.Label}」前 5 行：");
            foreach (var r in grade.DataRows(grade.Classes[0]).Take(5))
                Console.WriteLine($"    {grade.NameOf(r)} = {grade.ScoreOf(r, first)}");
        }
        else
        {
            Console.WriteLine("GradeSheet: 没认出全校大表");
        }

        var layout = ScoreSheetParser.DetectLayout(grid);
        Console.WriteLine($"ScoreSheetLayout: 表头行 {layout.HeaderRow}，姓名列 {layout.NameColumn}，分数列 {layout.ScoreColumn}");
        Console.WriteLine("  表头：" + string.Join(" | ",
            Enumerable.Range(0, cols).Select(c => grid.Cell(layout.HeaderRow, c).Trim()).Where(x => x.Length > 0)));
    }

    private static void Section(string name)
    {
        _section = name;
        Console.WriteLine();
        Console.WriteLine($"-- {name} --");
    }

    internal static void Check(string name, bool ok, string detail = "")
    {
        if (ok)
        {
            _pass++;
            Console.WriteLine($"  ✓ {name}");
        }
        else
        {
            Failures.Add($"[{_section}] {name}{(detail.Length > 0 ? " — " + detail : "")}");
            Console.WriteLine($"  ✗ {name}{(detail.Length > 0 ? " — " + detail : "")}");
        }
    }

    // ---------------- 封顶 ----------------

    private static void CapTests()
    {
        var single = new Rule { Label = "回答问题", Delta = 5, CapValue = 10, CapScope = CapScope.Single };
        var r1 = CapPolicy.Apply(single, 5, 0);
        Check("单次上限内原样通过", r1.AppliedDelta == 5 && !r1.Capped);

        var r2 = CapPolicy.Apply(single, 15, 0);
        Check("单次上限被压回", r2.AppliedDelta == 10 && r2.Capped && r2.Message is not null, r2.Message ?? "");

        var r3 = CapPolicy.Apply(single, 15, 0, forceOverCap: true);
        Check("管理者硬顶算原值并标 over_cap", r3.AppliedDelta == 15 && r3.OverCap && !r3.Capped);

        var r4 = CapPolicy.Apply(single, -5, 100);
        Check("扣分不受上限约束", r4.AppliedDelta == -5 && !r4.Capped);

        var periodRule = new Rule { Label = "值日", Delta = 5, CapValue = 10, CapScope = CapScope.Period };
        var r5 = CapPolicy.Apply(periodRule, 5, 8);
        Check("周期上限只补剩余额度", r5.AppliedDelta == 2 && r5.Capped, $"applied={r5.AppliedDelta}");

        var r6 = CapPolicy.Apply(periodRule, 5, 10);
        Check("周期额度用完就拦住", r6.IsBlocked && r6.Message is not null, r6.Message ?? "");
        Check("额度用完的判词说得清楚", CapPolicy.IsExhausted(periodRule, 10));
        Check("没封顶的规则不显示角标", CapPolicy.RemainingBadge(new Rule { Label = "x", Delta = 1 }, 0) is null);
    }

    // ---------------- 权重 ----------------

    private static void SchemeTests()
    {
        var scheme = new Scheme { ExamWeight = 0.7, DailyWeight = 0.3 };
        var exams = new List<Exam>
        {
            new() { Id = "e1", Name = "期中" },
            new() { Id = "e2", Name = "期末" },
        };

        var even = SchemeMath.BuildExamWeights(exams, new Dictionary<string, double>());
        Check("没配置时按场次均分", System.Math.Abs(even["e1"] - 0.5) < 1e-9);

        var configured = SchemeMath.BuildExamWeights(exams, new Dictionary<string, double> { ["e1"] = 3, ["e2"] = 1 });
        Check("配了权重就归一到 1", System.Math.Abs(configured["e1"] - 0.75) < 1e-9, configured["e1"].ToString("0.000"));

        var balanced = SchemeMath.AutoBalance(new Dictionary<string, double> { ["a"] = 30, ["b"] = 70 });
        Check("自动配平合计 100%", System.Math.Abs(balanced.Values.Sum() - 1) < 1e-9);

        // 原值加权下 700 分考试和 100 分积分不是 7:3，这一行必须如实显示
        var (ex, da) = SchemeMath.ActualImpact(700, 100, scheme);
        Check("原值加权的实际影响不是名义 70:30", ex > 90, $"考试影响 {ex:0}%");
        Check("实际影响有一句人话", SchemeMath.ImpactText(700, 100, scheme).Contains("实际影响"));

        var normalized = new Scheme { ExamWeight = 0.7, DailyWeight = 0.3, Normalize = true };
        var (nex, nda) = SchemeMath.ActualImpact(700, 100, normalized);
        Check("归一后名义即实际", System.Math.Abs(nex - 70) < 1e-6 && System.Math.Abs(nda - 30) < 1e-6);
    }

    // ---------------- 排名 ----------------

    private static void RankingTests()
    {
        var students = new List<Student>
        {
            new() { Id = "s1", Name = "杨欣怡", Active = true, SeatNo = 1 },
            new() { Id = "s2", Name = "陈芷若", Active = true, SeatNo = 2 },
            new() { Id = "s3", Name = "刘书豪", Active = true, SeatNo = 3 },
        };
        var points = new Dictionary<string, int> { ["s1"] = 40, ["s2"] = 30, ["s3"] = 20 };
        var exams = new List<Exam> { new() { Id = "e1", Name = "期中", FullScore = 750 } };
        var scores = new List<ExamScore>
        {
            new() { ExamId = "e1", StudentId = "s1", Score = 600 },
            new() { ExamId = "e1", StudentId = "s2", Score = 450 },
            new() { ExamId = "e1", StudentId = "s3", Score = 300 },
        };
        var scheme = new Scheme { Id = "sc", ExamWeight = 0.7, DailyWeight = 0.3 };

        var result = RankingCalculator.Compute(students, points, exams, scores,
            new Dictionary<string, double>(), scheme, AbsencePolicy.Redistribute);

        Check("三个人都在榜上", result.Rows.Count == 3);
        var top = result.Rows[0];
        Check("第一名是积分和考试都高的那个", top.StudentId == "s1", top.Name);
        // 原值加权：600*0.7 + 40*0.3 = 432
        Check("原值加权算式正确", System.Math.Abs(top.Total - 432) < 1e-6, top.Total.ToString("0.0"));
        Check("名次连续且从 1 开始", result.Rows.Select(r => r.Rank).SequenceEqual([1, 2, 3]));

        // 缺考：三策略必须给出不同结果，否则这个开关就是假的。
        // 两场考试才看得出差别 —— 只有一场时「再分配」等于「按 0 分计入」。
        var twoExams = new List<Exam>
        {
            new() { Id = "x1", Name = "期中", FullScore = 750 },
            new() { Id = "x2", Name = "期末", FullScore = 750 },
        };
        var twoScores = new List<ExamScore>
        {
            new() { ExamId = "x1", StudentId = "s1", Score = 600 },
            new() { ExamId = "x1", StudentId = "s2", Score = 450 },
            new() { ExamId = "x1", StudentId = "s3", Score = null, Absent = true },
            new() { ExamId = "x2", StudentId = "s1", Score = 600 },
            new() { ExamId = "x2", StudentId = "s2", Score = 450 },
            new() { ExamId = "x2", StudentId = "s3", Score = 450 },
        };

        var redistribute = RankingCalculator.Compute(students, points, twoExams, twoScores,
            new Dictionary<string, double>(), scheme, AbsencePolicy.Redistribute);
        var zero = RankingCalculator.Compute(students, points, twoExams, twoScores,
            new Dictionary<string, double>(), scheme, AbsencePolicy.Zero);
        var average = RankingCalculator.Compute(students, points, twoExams, twoScores,
            new Dictionary<string, double>(), scheme, AbsencePolicy.ClassAverage);

        var r3 = redistribute.Rows.First(r => r.StudentId == "s3").Total;
        var z3 = zero.Rows.First(r => r.StudentId == "s3").Total;
        var a3 = average.Rows.First(r => r.StudentId == "s3").Total;
        Check("缺考三策略给出三种结果", r3 != z3 && z3 != a3, $"{r3:0.0} / {z3:0.0} / {a3:0.0}");
        // 再分配：缺考那场的权重摊给剩下那场，450*0.7 + 20*0.3 = 321
        Check("缺考再分配按剩余场次算", System.Math.Abs(r3 - 321) < 1e-6, r3.ToString("0.0"));
        // 按 0 分：0*0.5 + 450*0.5 = 225 → 225*0.7 + 6 = 163.5
        Check("缺考按 0 分计入", System.Math.Abs(z3 - 163.5) < 1e-6, z3.ToString("0.0"));
        Check("缺考按全班均值替代", System.Math.Abs(a3 - 347.25) < 1e-6, a3.ToString("0.0"));
        Check("缺考名单会写进结果", redistribute.Rows.First(r => r.StudentId == "s3").AbsentExams.Contains("期中"));

        // 归一：600/750*100*0.7 + 40*0.3 = 56 + 12 = 68
        var norm = new Scheme { Id = "sc2", ExamWeight = 0.7, DailyWeight = 0.3, Normalize = true };
        var normResult = RankingCalculator.Compute(students, points, exams, scores,
            new Dictionary<string, double>(), norm, AbsencePolicy.Redistribute);
        // 归一口径：考试折百分制(600/750*100=80)，平时分占全班最高积分的百分比(40/40=100)
        Check("归一后总分是百分制", System.Math.Abs(normResult.Rows[0].Total - 86) < 1e-6,
            normResult.Rows[0].Total.ToString("0.0"));
    }

    // ---------------- 姓名 ----------------

    private static void NameTests()
    {
        Check("全角空格和前后空白被清掉", NameNormalizer.Clean("　张 三　") == "张 三", NameNormalizer.Clean("　张 三　"));
        Check("序号前缀被去掉", NameNormalizer.StripListIndex("03 杨欣怡") == "杨欣怡", NameNormalizer.StripListIndex("03 杨欣怡"));
        Check("顿号分隔的序号被去掉", NameNormalizer.StripListIndex("1、陈芷若") == "陈芷若", NameNormalizer.StripListIndex("1、陈芷若"));
        Check("不误伤以数字开头的真名字", NameNormalizer.StripListIndex("3班张三") == "3班张三");
        Check("归一化的键忽略空白与间隔点", NameNormalizer.NormalizeKey("买买提·艾力") == NameNormalizer.NormalizeKey("买买提 艾力"));
        Check("合计行会被识别出来", NameNormalizer.IsLikelySummaryRow("合计"));
        Check("平均分行会被识别出来", NameNormalizer.IsLikelySummaryRow("平均分"));
        Check("普通姓名不会被误判", !NameNormalizer.IsLikelySummaryRow("杨欣怡"));
        Check("超 8 字的长姓名不会被当汇总行", !NameNormalizer.IsLikelySummaryRow("买买提·艾力·买买提明"));
    }

    // ---------------- 安全 ----------------

    private static void SecurityTests()
    {
        var hash = PasswordHasher.Hash("123456");
        Check("密码哈希可以校验通过", PasswordHasher.Verify("123456", hash));
        Check("错密码校验失败", !PasswordHasher.Verify("123457", hash));
        Check("空密码永远失败", !PasswordHasher.Verify("123456", null));

        var code = RecoveryCode.Generate();
        Check("恢复码能生成", RecoveryCode.LooksValid(code), code);
        Check("恢复码忽略大小写和分隔符", RecoveryCode.Normalize(code) == RecoveryCode.Normalize(code.ToLowerInvariant().Replace("-", " ")));
        Check("恢复码格式化带分隔符", RecoveryCode.Format(RecoveryCode.Normalize(code)).Contains('-'));

        var uid1 = Ids.NewUuid7();
        var uid2 = Ids.NewUuid7();
        Check("UUIDv7 版本位是 7", uid1[14] == '7', uid1);
        Check("UUIDv7 两次不相同", uid1 != uid2);
        Check("卡号归一化去掉冒号和空格",
            Crypto.NormalizeUid("04:A2:B3:C4") == Crypto.NormalizeUid("04a2b3c4"));

        var digest = Crypto.HashCredential("04A2B3C4D5E680");
        Check("卡号只存哈希不存明文", digest.Length == 64 && !digest.Contains("04a2", StringComparison.OrdinalIgnoreCase));
        Check("同一张卡两次哈希一致", Crypto.HashCredential("04A2B3C4D5E680") == digest);
    }

    // ---------------- 成绩单 ----------------

    private static void ScoreSheetTests()
    {
        var grid = new SheetGrid("Sheet1", new List<IReadOnlyList<string>>
        {
            new[] { "2026 秋季学期期中考试成绩表" },
            new[] { "序号", "姓名", "语文", "总分" },
            new[] { "1", "杨欣怡", "112", "712" },
            new[] { "2", "陈芷若", "98", "688" },
            new[] { "3", "刘书豪", "缺考", "缺考" },
            new[] { "", "合计", "", "1400" },
        });

        var layout = ScoreSheetParser.DetectLayout(grid);
        Check("表头行能自动找到", layout.HeaderRow == 1, layout.HeaderRow.ToString());
        Check("姓名列能自动找到", grid.Cell(layout.HeaderRow, layout.NameColumn) == "姓名");
        Check("总分列能自动找到", grid.Cell(layout.HeaderRow, layout.ScoreColumn) == "总分");

        var students = new List<Student>
        {
            new() { Id = "s1", Name = "杨欣怡", Active = true },
            new() { Id = "s2", Name = "陈芷若", Active = true },
            new() { Id = "s3", Name = "刘书豪", Active = true },
        };

        var parsed = ScoreSheetParser.Parse(grid, students, layout);
        var matched = parsed.Rows.Count(r => r.Kind == ScoreMatchKind.Matched);
        var absent = parsed.Rows.Count(r => r.Kind == ScoreMatchKind.Absent);
        Check("两个有分的匹配上", matched == 2, matched.ToString());
        Check("缺考被单独识别", absent == 1, absent.ToString());
        Check("合计行被跳过", parsed.Rows.Where(r => r.Kind == ScoreMatchKind.Matched).All(r => !r.CleanName.Contains("合计")));
        Check("第一名分数正确", parsed.Rows.First(r => r.CleanName == "杨欣怡").Score == 712);

        Check("缺考标记识别", ScoreSheetParser.IsAbsentMark("缺考") && ScoreSheetParser.IsAbsentMark("—") && !ScoreSheetParser.IsAbsentMark("88"));
        Check("分数解析", ScoreSheetParser.TryParseScore("688.5", out var s) && System.Math.Abs(s - 688.5) < 1e-9);
        Check("非数字不当作分数", !ScoreSheetParser.TryParseScore("优秀", out _));

        // 名单里没有的名字：不猜、不硬塞，交给人处理
        var strangerGrid = new SheetGrid("S", new List<IReadOnlyList<string>>
        {
            new[] { "姓名", "总分" },
            new[] { "查无此人", "600" },
        });
        var stranger = ScoreSheetParser.Parse(strangerGrid, students);
        Check("名单外的人不会被悄悄塞进来", stranger.Rows.All(r => r.Kind != ScoreMatchKind.Matched));
    }

    // ---------------- 读卡器 ----------------

    private static void ReaderTests()
    {
        // 帧格式：00 00 FF LEN LCS D4 CMD DCS 00
        var frame = Pn532Serial.BuildFrame(new byte[] { 0x02 });
        Check("握手帧的字节序列", frame.SequenceEqual(new byte[]
            { 0x00, 0x00, 0xFF, 0x02, 0xFE, 0xD4, 0x02, 0x2A, 0x00 }),
            BitConverter.ToString(frame));

        // PN532 先回 ACK（00 00 FF 00 FF 00 00），再回正式帧。
        // 解析器必须跳过 ACK，否则每一次握手都会被那条空帧打断。
        var stream = new List<byte> { 0x00, 0x00, 0xFF, 0x00, 0xFF, 0x00, 0x00 };
        var response = new byte[] { 0x03, 0x32, 0x01, 0x06, 0x07, 0x00 };  // GetFirmwareVersion 的响应体
        // BuildFrame 按"主机→模块"算 DCS，这里手工拼"模块→主机"的帧
        var body = new List<byte> { 0x00, 0x00, 0xFF, (byte)(response.Length + 1) };
        body.Add((byte)(~(byte)(response.Length + 1) + 1));
        body.Add(0xD5);
        body.AddRange(response);
        var sum = 0xD5 + response.Sum(b => b);
        body.Add((byte)(~sum + 1));
        body.Add(0x00);
        stream.AddRange(body);

        var got = Pn532Serial.ContainsFullFrame(stream, out var payload);
        Check("能跨过 ACK 帧找到正式响应", got && payload.Length == response.Length, got.ToString());
        Check("响应体首字节是命令字 +1", got && payload[0] == 0x03, got ? payload[0].ToString("X2") : "-");

        // 波特率：上次成功过的排第一；没记录时从 115200 开始，并且一定要试 9600
        var order = Pn532Serial.BaudCandidates(0);
        Check("默认先试 115200", order[0] == 115200, order[0].ToString());
        Check("候选里有 9600（被改过速率的模块很常见）", order.Contains(9600));
        var preferred = Pn532Serial.BaudCandidates(9600);
        Check("记住的波特率排第一", preferred[0] == 9600, preferred[0].ToString());
        Check("候选不重复", preferred.Distinct().Count() == preferred.Count);

        // 唤醒序列：两个 0x55 让模块对齐波特率，其余补 0
        var wake = Pn532Serial.WakeSequence();
        Check("唤醒序列是 0x55 0x55 打头", wake[0] == 0x55 && wake[1] == 0x55);
        Check("唤醒序列后面补 0", wake.Skip(2).All(b => b == 0));

        // 诊断：一个字节都没收到 vs 收到垃圾字节，指向的下一步完全不同
        Check("零字节提示查拨码和 TX/RX", Pn532Serial.Diagnose(0).Contains("拨码"));
        Check("有字节提示波特率", Pn532Serial.Diagnose(7).Contains("波特率"));

        // 开机那一包必须和官方软件逐字节一致 —— 它决定模块认不认这台主机。
        // 官方 pcr532.exe 里的常量：55 55 + 14×00 + FF 03 FD D4 14 01 17 00
        var boot = Pn532Serial.BootSequence();
        Check("开机包长度 24", boot.Length == 24, boot.Length.ToString());
        Check("开机包 = 官方字节序列", boot.SequenceEqual(new byte[]
            {
                0x55, 0x55, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0,
                0xFF, 0x03, 0xFD, 0xD4, 0x14, 0x01, 0x17, 0x00,
            }), BitConverter.ToString(boot));
        Check("唤醒填充在 2..15", boot.Skip(2).Take(14).All(b => b == 0));
        Check("SAMConfig 的 LCS/DCS 自洽",
            (byte)(boot[17] + boot[18]) == 0 && (byte)(boot[19] + boot[20] + boot[21] + boot[22]) == 0);

        // ---- 引导帧的应答只有 1 个字节，握手必须认它 ----
        // 真机原样：ACK + 00 00 FF 02 FE D5 15 16 00（D5 15 = SAMConfiguration 应答）
        //
        // 上一版握手写的是 payload.Length >= 2，于是这帧明明解析成功了却被判失败，
        // 转头去发 GetFirmwareVersion，模块不理，最后跑到错误波特率档上收一堆乱码，
        // 界面报「收到 38 个字节但都不是有效帧」。读卡器是好的，锅在我们自己的长度判断上。
        var bootStream = new List<byte> { 0x00, 0x00, 0xFF, 0x00, 0xFF, 0x00, 0x00 };
        bootStream.AddRange(new byte[]
        {
            0x00, 0x00, 0xFF, 0x02, 0xFE, 0xD5, 0x15, 0x16, 0x00,
        });
        var bootFramed = Pn532Serial.ContainsFullFrame(bootStream, out var bootPayload);
        Check("SAMConfig 应答能被解析出来", bootFramed, bootFramed ? "ok" : "解析失败");
        Check("应答体只有 1 字节（0x15）", bootFramed && bootPayload.Length == 1 && bootPayload[0] == 0x15,
            bootFramed ? BitConverter.ToString(bootPayload) : "-");

        // 原始字节预览：界面那一行要能看出是 PN532 帧还是纯乱码
        Check("原始字节每 2 位一个大写十六进制",
            Pn532Serial.HexPreview(new byte[] { 0x00, 0xFF, 0x0C }) == "00 FF 0C",
            Pn532Serial.HexPreview(new byte[] { 0x00, 0xFF, 0x0C }));
        Check("空数据不显示任何字", Pn532Serial.HexPreview(Array.Empty<byte>()) == "");
        var longBytes = Enumerable.Range(0, 60).Select(i => (byte)i).ToArray();
        var preview = Pn532Serial.HexPreview(longBytes);
        Check("超过 48 字节要截断并注明总数",
            preview.Contains("共 60 字节") && preview.Split(' ').Length < 60,
            preview[^20..]);

        // ---- 寻卡应答解析（用真机抓到的那一帧，别再让 off-by-one 回来） ----
        // 真机原样：ACK + 00 00 FF 0C F4 D5 4B 01 01 00 04 08 04 59 5D 6A 4C 62 00
        var pollStream = new List<byte> { 0x00, 0x00, 0xFF, 0x00, 0xFF, 0x00, 0x00 };
        pollStream.AddRange(new byte[]
        {
            0x00, 0x00, 0xFF, 0x0C, 0xF4, 0xD5, 0x4B, 0x01, 0x01,
            0x00, 0x04, 0x08, 0x04, 0x59, 0x5D, 0x6A, 0x4C, 0x62, 0x00,
        });
        var framed = Pn532Serial.ContainsFullFrame(pollStream, out var pollPayload);
        Check("跳过 ACK 拿到寻卡应答帧", framed && pollPayload.Length == 11,
            framed ? pollPayload.Length.ToString() : "未解析出帧");
        Check("UID = 595D6A4C（长度字节在第 6 位）",
            Pn532Serial.ParseUidFromInListResponse(pollPayload) == "595D6A4C",
            Pn532Serial.ParseUidFromInListResponse(pollPayload));

        // 7 字节 UID 的卡也要能读出来
        var seven = new byte[]
        {
            0x4B, 0x01, 0x01, 0x00, 0x04, 0x08, 0x07,
            0x04, 0x11, 0x22, 0x33, 0x44, 0x55, 0x66,
        };
        Check("7 字节 UID", Pn532Serial.ParseUidFromInListResponse(seven) == "04112233445566",
            Pn532Serial.ParseUidFromInListResponse(seven));

        // 没有卡：NbTg = 0，不能崩，也不能编出一个卡号
        Check("没卡时返回空", Pn532Serial.ParseUidFromInListResponse(new byte[] { 0x4B, 0x00 }) == "");
        Check("长度字段越界时返回空",
            Pn532Serial.ParseUidFromInListResponse(new byte[] { 0x4B, 0x01, 0x01, 0x00, 0x04, 0x08, 0x0A, 0x01 }) == "");


        // 各家输出格式都不一样，规则是"取这一行里最像卡号的那一段"。
        Check("十进制 10 位卡号", Pn532Serial.ParseAutoUid("1234567890\r\n") == "1234567890",
            Pn532Serial.ParseAutoUid("1234567890\r\n"));
        Check("十六进制 8 位卡号", Pn532Serial.ParseAutoUid("04A1B2C3") == "04A1B2C3",
            Pn532Serial.ParseAutoUid("04A1B2C3"));
        Check("按字节分开的卡号能拼回去",
            Pn532Serial.ParseAutoUid("04 A1 B2 C3 D4 E5 F6") == "04A1B2C3D4E5F6",
            Pn532Serial.ParseAutoUid("04 A1 B2 C3 D4 E5 F6"));
        Check("带 UID: 前缀", Pn532Serial.ParseAutoUid("UID: 04A1B2C3D4E5F6\r\n") == "04A1B2C3D4E5F6",
            Pn532Serial.ParseAutoUid("UID: 04A1B2C3D4E5F6\r\n"));
        Check("前缀粘在卡号上（UID04A1…）",
            Pn532Serial.ParseAutoUid("UID04A1B2C3D4E5F6") == "04A1B2C3D4E5F6",
            Pn532Serial.ParseAutoUid("UID04A1B2C3D4E5F6"));
        Check("CardID= 前缀", Pn532Serial.ParseAutoUid("CardID=0012345678\r\n") == "0012345678",
            Pn532Serial.ParseAutoUid("CardID=0012345678\r\n"));
        Check("没有卡号就返回空", Pn532Serial.ParseAutoUid("OK\r\n") == "",
            Pn532Serial.ParseAutoUid("OK\r\n"));
        Check("太短的不当卡号", Pn532Serial.ParseAutoUid("abc") == "",
            Pn532Serial.ParseAutoUid("abc"));
        Check("空行返回空", Pn532Serial.ParseAutoUid("  \r\n") == "");
    }

    // ---------------- 粘贴文本切行 ----------------

    private static void TextLinesTests()
    {
        // WinUI 的 TextBox 里换行是 \r：只按 \n 切会把整段当成一行
        var cr = TextLines.Split("王小明\r李思远\r张伟");
        Check("TextBox 的 \\r 换行能切开", cr.Length == 3, cr.Length.ToString());

        var crlf = TextLines.Split("王小明\r\n李思远\r\n张伟\r\n");
        Check("Excel 粘来的 \\r\\n 能切开", crlf.Length == 3 && crlf[0] == "王小明");

        var mixed = TextLines.Split("\r\n\r\n王小明\n\n李思远\r张伟\n");
        Check("空行被丢掉、混用换行也对", mixed.Length == 3, string.Join("/", mixed));

        Check("全空白没有行", TextLines.Split("  \r\n \r\n").Length == 0);
        Check("null 不炸", TextLines.Split(null).Length == 0);
        Check("行首尾空白被修掉", TextLines.Split("  王小明  \r 李思远 ")[0] == "王小明");
    }

    // ---------------- CSV ----------------

    private static void CsvTests()
    {
        var rows = CsvFile.ParseCsv("姓名,总分\n\"杨欣怡\",712\n陈芷若,688\n");
        Check("CSV 行数正确", rows.Count == 3, rows.Count.ToString());
        Check("引号内的逗号不当分隔", rows[1][0] == "杨欣怡" && rows[1][1] == "712");
        Check("表头读出中文不炸", rows[0][0] == "姓名");
    }
}
