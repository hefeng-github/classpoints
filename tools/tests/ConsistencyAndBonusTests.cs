using System.Reflection;
using System.Text.Json.Nodes;
using ClassPoints.Core;
using ClassPoints.Data;
using ClassPoints.Data.Sync;
using Microsoft.Data.Sqlite;

namespace ClassPoints.Tests;

/// <summary>
/// 本轮新增/修复项离线回归（全部虚构姓名、临时库）：
/// - 序号前缀剥离与手写正负号（+ / - / 扣 / 减 / 加 / 正 / 负）解析；
/// - 分数乘系数换算；
/// - PageOrder.HasExplicit（事件计数默认收杂项、显式放回侧栏）；
/// - 导出排名本周期场次口径（5 参 BuildRanking）与空分防呆；
/// - QueueRefsForPendingItems 为考试补推周期且不覆盖已有队列载荷；
/// - deleted.exams / deleted.exam_scores 墓碑清理本地子表与权重；
/// - 手写加减分一次性规则负分入账与撤销。
/// </summary>
internal static class ConsistencyAndBonusTests
{
    public static void Run(Action<string, bool, string> report)
    {
        void check(string name, bool ok, string detail = "") => report(name, ok, detail);

        var roster = new List<Student>
        {
            new() { Id = "st-1", Name = "林晓月", Active = true },
            new() { Id = "st-2", Name = "陈宇轩", Active = true },
            new() { Id = "st-3", Name = "赵思齐", Active = true },
        };

        // ---------- 1. 序号兼容 ----------
        check("序号剥离：点号/顿号/括号/空格/紧贴数字都能剥",
            HandwrittenSheetParser.StripLeadingSerial("1. 林晓月") == "林晓月" &&
            HandwrittenSheetParser.StripLeadingSerial("12、陈宇轩") == "陈宇轩" &&
            HandwrittenSheetParser.StripLeadingSerial("（3）赵思齐") == "赵思齐" &&
            HandwrittenSheetParser.StripLeadingSerial("4 林晓月") == "林晓月" &&
            HandwrittenSheetParser.StripLeadingSerial("5陈宇轩") == "陈宇轩" &&
            HandwrittenSheetParser.StripLeadingSerial("(6)林晓月") == "林晓月" &&
            HandwrittenSheetParser.StripLeadingSerial("林晓月") == "林晓月", "");

        var tokSerial = new List<OcrToken>
        {
            new("1.", 10, 10, 20, 20), new("林晓月", 40, 10, 60, 20), new("95", 110, 10, 30, 20),
            new("2、陈宇轩", 10, 40, 100, 20), new("扣", 120, 40, 20, 20), new("3", 145, 40, 20, 20),
            new("(3) 赵思齐 -4", 10, 70, 140, 20),
        };
        var parsedTok = HandwrittenSheetParser.ParseTokens(tokSerial, roster, BonusConvertMode.Direct);
        check("手写词块带序号与正负号：序号不影响分数，「扣」不并入姓名且解析为负数",
            parsedTok.Count == 3 &&
            parsedTok[0].Matched?.Id == "st-1" && parsedTok[0].Delta == 95 &&
            parsedTok[1].Matched?.Id == "st-2" && parsedTok[1].Delta == -3 &&
            parsedTok[2].Matched?.Id == "st-3" && parsedTok[2].Delta == -4,
            string.Join(" | ", parsedTok.Select(r => $"{r.RawName}:{r.RawScoreText}/{r.Delta}/{r.Kind}")));

        // Markdown 里的序号列与带序号姓名单元格
        const string mdSerial = """
            <table>
              <tr><td>序号</td><td>姓名</td><td>加减分</td></tr>
              <tr><td>1</td><td>林晓月</td><td>+5</td></tr>
              <tr><td>2.</td><td>12、陈宇轩</td><td>-2.5</td></tr>
              <tr><td>13、赵思齐 +4</td></tr>
            </table>
            """;
        var pmd = CloudSheetParser.ParsePaddleMarkdown(mdSerial, roster, BonusConvertMode.Direct);
        check("Paddle Markdown 序号列与序号前缀兼容且保留小数/正负加减",
            pmd.Rows.Count == 3 &&
            pmd.Rows[0].Matched?.Id == "st-1" && pmd.Rows[0].Delta == 5 &&
            pmd.Rows[1].Matched?.Id == "st-2" && pmd.Rows[1].Score == -2.5 && pmd.Rows[1].Delta == -3 &&
            pmd.Rows[2].Matched?.Id == "st-3" && pmd.Rows[2].Delta == 4,
            string.Join(" | ", pmd.Rows.Select(r => $"{r.RawName}:{r.Score}/{r.Delta}/{r.Kind}")));

        // ---------- 2. 系数功能 ----------
        check("分数系数：先乘系数再按规则换算（直接/分数线/每满分）",
            HandwrittenSheetParser.ConvertScore(100, BonusConvertMode.Direct, 0, 0, 10, 0.2) == 20 &&
            HandwrittenSheetParser.ConvertScore(100, BonusConvertMode.Threshold, 20, 5, 10, 0.2) == 5 &&
            HandwrittenSheetParser.ConvertScore(99, BonusConvertMode.Threshold, 20, 5, 10, 0.2) == 0 &&
            HandwrittenSheetParser.ConvertScore(-50, BonusConvertMode.Direct, 0, 0, 10, 0.1) == -5 &&
            HandwrittenSheetParser.ConvertScore(100, BonusConvertMode.PerPoints, 0, 0, 5, 0.15) == 3, "");

        var pmdCoeff = CloudSheetParser.ParsePaddleMarkdown(
            "<table><tr><td>林晓月</td><td>80</td></tr></table>", roster, BonusConvertMode.Direct, 60, 5, 10, 0.25);
        check("系数传入 Markdown 解析后初始加减分即为乘系数结果", pmdCoeff.Rows.Count == 1 && pmdCoeff.Rows[0].Delta == 20);

        // Clone 隔离：改副本不影响原件
        var cloneSrc = new HandwrittenRow { RawName = "林晓月", Score = 80, Delta = 8, Include = true };
        var cloneCopy = cloneSrc.Clone();
        cloneCopy.Delta = -3;
        cloneCopy.RawName = "改名";
        check("HandwrittenRow.Clone 深拷贝：改弹窗副本不动原预览行", cloneSrc.Delta == 8 && cloneSrc.RawName == "林晓月");

        // 正负加减分（含负数加分单直接 Direct）合并负号后置/前置写法
        check("OCR 数字容错支持正/负前缀与后置负号「5-」",
            HandwrittenSheetParser.TryParseOcrScore("负3", out var v1) && v1 == -3 &&
            HandwrittenSheetParser.TryParseOcrScore("正4", out var v2) && v2 == 4 &&
            HandwrittenSheetParser.TryParseOcrScore("5-", out var v3) && v3 == -5, "");

        // ---------- 3. PageOrder 事件计数收杂项逻辑 ----------
        check("PageOrder.HasExplicit：空顺序不视为显式包含，写入序号后才算显式",
            !PageOrder.HasExplicit(null, 1) && !PageOrder.HasExplicit("", 1) &&
            PageOrder.HasExplicit("0,3,1,2", 1) && !PageOrder.HasExplicit("0,10,2", 1), "");

        // ---------- 临时数据库测试 ----------
        var dir = Path.Combine(Path.GetTempPath(), "cp-consistency-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var db = new Database(Path.Combine(dir, "classpoints.db"));
            db.Initialize();
            var students = new StudentRepository(db);
            var exams = new ExamRepository(db);
            var periods = new PeriodRepository(db);
            var entries = new EntryService(db, new AuditRepository(db));
            var outbox = new SyncOutbox(db);

            var s1 = students.Insert(new Student { Name = "林晓月", Active = true, SeatNo = 1 });
            var s2 = students.Insert(new Student { Name = "陈宇轩", Active = true, SeatNo = 2 });
            var p1 = periods.Active()!;
            // 初始周期可能自带种子流水不影响考试排名断言

            // P1: 跨周期同名考试 + 导出总评只算本周期（5 参 BuildRanking）
            exams.ImportScores(p1.Id, "期中考试", 100, "2026-11-01",
                [(s1.Id, 60, false), (s2.Id, 40, false)], "p1.xlsx");
            var p2 = periods.Rollover("第 2 周期");
            exams.ImportScores(p2.Id, "期中考试", 100, "2026-12-01",
                [(s1.Id, 90, false), (s2.Id, 80, false)], "p2.xlsx");
            var curExams = exams.ListExams(p2.Id);
            var allRank = exams.BuildRanking(students.ListActive(), new Dictionary<string, int>(), exams.ActiveScheme(), AbsencePolicy.Zero);
            var curRank = exams.BuildRanking(students.ListActive(), new Dictionary<string, int>(), exams.ActiveScheme(), AbsencePolicy.Zero, curExams);
            check("导出排名口径（P1）：本周期场次列表只含新周期考试，5 参 BuildRanking 不混旧周期分",
                curExams.Count == 1 && curExams[0].PeriodId == p2.Id &&
                curRank.Rows.Single(r => r.StudentId == s1.Id).Total != allRank.Rows.Single(r => r.StudentId == s1.Id).Total &&
                Math.Abs(curRank.Rows.Single(r => r.StudentId == s1.Id).ExamPercent - 90) < 0.01,
                $"cur={curRank.Rows.Single(r => r.StudentId == s1.Id).ExamPercent} all={allRank.Rows.Single(r => r.StudentId == s1.Id).ExamPercent}");

            // 空分防呆：非缺考但 Score=null 抛清晰中文异常而不是撞 CHECK 约束
            var threwClear = false;
            try
            {
                exams.ImportScores(p2.Id, "缺分考", 100, null, [(s1.Id, null, false)], null);
            }
            catch (InvalidOperationException ex)
            {
                threwClear = ex.Message.Contains("分数为空");
            }
            catch (SqliteException) { threwClear = false; }
            check("空分非缺考导入被明确拦截（抛中文 InvalidOperationException 而非 SQLite CHECK 错）", threwClear);

            // 手写正负加减分：一次性 custom 规则负分入账 + 明细撤销
            var op = new Member { Id = "m_owner", DisplayName = "班主任", Role = MemberRole.Owner };
            var oneOffNeg = new Rule { Id = "", Label = "手写加减分", Delta = -3 };
            var award = entries.ApplyBatch([new AwardLine(s1.Id, oneOffNeg, -3, ForceOverCap: true)], op, "test", p2.Id);
            check("手写扣分（负数一次性 custom 规则）入账成功并写负分流水",
                award.Count == 1 && entries.PeriodTotals(p2.Id).GetValueOrDefault(s1.Id) == -3);
            entries.ReverseBatch(award.BatchId, op, "test");
            check("手写负分入账可在明细按批撤销恢复原值", entries.PeriodTotals(p2.Id).GetValueOrDefault(s1.Id) == 0);

            // P2: QueueRefsForPendingItems 为 exam 补推 period 且不覆盖已有队列载荷
            var p3Id = Guid.NewGuid().ToString();
            var p4Id = Guid.NewGuid().ToString();
            using (var conn = db.Open())
            {
                Database.Exec(conn, "INSERT INTO periods (id, name, term_key, start_at, status, created_at) VALUES ($i, '补推已有队列', '2026-AUT', $t, 'archived', $t)",
                    ("$i", p3Id), ("$t", Clock.NowMs()));
                Database.Exec(conn, "INSERT INTO periods (id, name, term_key, start_at, status, created_at) VALUES ($i, '纯考试新周期', '2026-AUT', $t, 'archived', $t)",
                    ("$i", p4Id), ("$t", Clock.NowMs()));
            }

            AddExamWithOutbox(db, Guid.NewGuid().ToString(), p3Id);
            AddExamWithOutbox(db, Guid.NewGuid().ToString(), p4Id);
            // p3 预先有一条带 rollover 参数的在途周期队列：补推绝不能覆盖它
            using (var conn = db.Open())
            {
                var rolloverNode = new JsonObject
                {
                    ["action"] = "rollover",
                    ["period"] = new JsonObject { ["id"] = p3Id, ["name"] = "补推已有队列", ["status"] = "active" },
                };
                Database.Exec(conn, "INSERT INTO outbox (id, kind, payload, attempts, next_at, created_at) VALUES ($i, 'period', $p, 0, $t, $t)",
                    ("$i", $"periods:{p3Id}"), ("$p", rolloverNode.ToJsonString()), ("$t", Clock.NowMs()));
            }

            var syncSvc = new SyncService(db, outbox, new SyncStore(Path.Combine(dir, "sync.json")));
            InvokePrivate(syncSvc, "QueueRefsForPendingItems");

            var items = outbox.Due(500);
            var p3Item = items.FirstOrDefault(i => i.Id == $"periods:{p3Id}");
            var p4Item = items.FirstOrDefault(i => i.Id == $"periods:{p4Id}");
            check("考试在待推队列时自动补推缺失周期（action=upsert）且不覆盖已有周期队列载荷",
                p4Item is not null && p4Item.Payload.Contains("upsert") &&
                p3Item is not null && p3Item.Payload.Contains("rollover"),
                $"p4={p4Item?.Payload ?? "null"} p3={p3Item?.Payload ?? "null"}");

            // 墓碑清理：本地建一场考试 + 分数 + 权重，喂入 deleted.exams / deleted.exam_scores
            var imp = exams.ImportScores(p2.Id, "待删考试", 100, null, [(s1.Id, 77, false), (s2.Id, 66, false)], null);
            var delExamId = imp.ExamId;
            using (var conn = db.Open())
                Database.Exec(conn, "INSERT INTO scheme_weights (scheme_id, exam_id, weight) SELECT id, $e, 50 FROM schemes LIMIT 1", ("$e", delExamId));

            var pullBatch = new JsonObject
            {
                ["periods"] = new JsonArray(),
                ["students"] = new JsonArray(),
                ["members"] = new JsonArray(),
                ["rules"] = new JsonArray(),
                ["exams"] = new JsonArray(),
                ["exam_scores"] = new JsonArray(),
                ["entries"] = new JsonArray(),
                ["deleted"] = new JsonObject
                {
                    ["exams"] = new JsonArray { delExamId },
                    ["exam_scores"] = new JsonArray { $"{delExamId}:{s1.Id}" },
                },
                ["hasMore"] = false,
            };
            InvokeApply(syncSvc, pullBatch);

            int examLeft = ScalarInt(db, "SELECT COUNT(*) FROM exams WHERE id = $e", ("$e", delExamId));
            int scoresLeft = ScalarInt(db, "SELECT COUNT(*) FROM exam_scores WHERE exam_id = $e", ("$e", delExamId));
            int weightsLeft = ScalarInt(db, "SELECT COUNT(*) FROM scheme_weights WHERE exam_id = $e", ("$e", delExamId));
            check("客户端收到 deleted.exams 墓碑连带删除本地考试、全部成绩与折算权重（与 1.3.13 同逻辑）",
                examLeft == 0 && scoresLeft == 0 && weightsLeft == 0, $"e={examLeft} sc={scoresLeft} w={weightsLeft}");
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { /* 临时目录 */ }
        }
    }

    private static void AddExamWithOutbox(Database db, string examId, string periodId)
    {
        var node = new JsonObject
        {
            ["action"] = "upsert",
            ["exam"] = new JsonObject { ["id"] = examId, ["periodId"] = periodId, ["name"] = "补推考试场次" },
        };
        using var conn = db.Open();
        Database.Exec(conn, "INSERT INTO exams (id, period_id, name, full_score, imported_at) VALUES ($e, $p, '补推考试场次', 100, $at)",
            ("$e", examId), ("$p", periodId), ("$at", Clock.NowMs()));
        Database.Exec(conn, "INSERT OR REPLACE INTO outbox (id, kind, payload, attempts, next_at, created_at) VALUES ($i, 'exam', $p, 0, $t, $t)",
            ("$i", $"exams:{examId}"), ("$p", node.ToJsonString()), ("$t", Clock.NowMs()));
    }

    private static int ScalarInt(Database db, string sql, params (string, object?)[] args)
    {
        using var conn = db.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        foreach (var (k, v) in args) cmd.Parameters.AddWithValue(k, v ?? DBNull.Value);
        return Convert.ToInt32(cmd.ExecuteScalar());
    }

    private static void InvokePrivate(SyncService svc, string name)
    {
        var m = typeof(SyncService).GetMethod(name, BindingFlags.NonPublic | BindingFlags.Instance);
        if (m is null) throw new MissingMethodException($"SyncService.{name} 不存在");
        m.Invoke(svc, null);
    }

    private static void InvokeApply(SyncService svc, JsonObject batch)
    {
        var m = typeof(SyncService).GetMethod("Apply", BindingFlags.NonPublic | BindingFlags.Instance)
                ?? throw new MissingMethodException("SyncService.Apply 不存在");
        m.Invoke(svc, new object?[] { batch, false });
    }
}
