using ClassPoints.Core;

namespace ClassPoints.Tests;

/// <summary>
/// 云端 OCR 解析（PaddleOCR-VL Markdown、百度手写 JSON、花名册近似纠错）。
/// 全部使用虚构姓名，不含真实班级数据。
/// </summary>
public static class CloudOcrParserTests
{
    private static List<Student> Roster(params string[] names) =>
        names.Select((n, i) => new Student { Id = $"st{i}", Name = n, Active = true }).ToList();

    public static void Run(Action<string, bool, string> check)
    {
        // 1. PaddleOCR-VL HTML 表格：colspan 表头、5 列（第 5 列「姓名+分」粘在一起）、右下评语不混进来
        const string htmlTable = """
            <table border=1>
              <tr><td colspan="3">物理周练成绩单</td><td>12.3</td><td>教学反思</td></tr>
              <tr><td>张三</td><td>98</td><td>李四</td><td>87</td><td>王小明100</td></tr>
              <tr><td>王五</td><td>95</td><td>赵六</td><td>76</td><td>本次测试试题难度适中</td></tr>
              <tr><td>孙七</td><td>112</td><td>周八</td><td>88</td><td>参考成绩100分</td></tr>
            </table>
            """;
        var roster = Roster("张三", "李四", "王小明", "王五", "赵六", "孙七", "周八");
        var r1 = CloudSheetParser.ParsePaddleMarkdown(htmlTable, roster);
        check("Paddle：HTML 表格 7 人全部成行", r1.Rows.Count == 7, $"rows={r1.Rows.Count}");
        check("Paddle：自动猜出标题与日期", r1.SuggestedTitle == "物理周练成绩单" && r1.SuggestedDate == $"{DateTime.Now.Year}-12-03",
            $"title={r1.SuggestedTitle} date={r1.SuggestedDate}");
        check("Paddle：第5列连写「王小明100」拆成名字和100", r1.Rows.Any(x => x.Matched?.Name == "王小明" && x.Score == 100), "missing 王小明100");
        check("Paddle：粘着的评语「本次测试试题难度适中」不成行", r1.Rows.All(x => !x.RawName.Contains("难度")), "难度 row leaked");
        check("Paddle：参考成绩100分不成行", r1.Rows.All(x => !x.RawName.Contains("参考成绩")), "参考成绩 leaked");
        check("Paddle：全部匹配并默认勾选", r1.Rows.All(x => x.Kind == ScoreMatchKind.Matched && x.Include), "some not matched");

        // 2. 转平时分换算模式：分数线换算只自动勾达标的人，分数值不变
        var rThreshold = CloudSheetParser.ParsePaddleMarkdown(htmlTable, roster, BonusConvertMode.Threshold, 90, 5, 10);
        check("Paddle 平时分换算：达 90 分自动勾、未达不勾",
            rThreshold.Rows.First(x => x.Matched?.Name == "张三").Include &&
            rThreshold.Rows.First(x => x.Matched?.Name == "张三").Delta == 5 &&
            !rThreshold.Rows.First(x => x.Matched?.Name == "李四").Include, "threshold logic wrong");

        // 3. 管道表格与非表格文本兜底
        const string pipeMd = "| 姓名 | 分数 |\n| --- | --- |\n| 张三 | 91 |\n| 李四 | 83 |";
        var rp = CloudSheetParser.ParsePaddleMarkdown(pipeMd, roster);
        check("Paddle：管道表格跳过表头与分隔行得到 2 行", rp.Rows.Count == 2 && rp.Rows.All(x => x.Score.HasValue), $"rows={rp.Rows.Count}");

        const string textMd = "张三 92 李四 84 王小明 101";
        var rt = CloudSheetParser.ParsePaddleMarkdown(textMd, roster);
        check("Paddle：纯文本行兜底也能拆出多组人分", rt.Rows.Count == 3, $"rows={rt.Rows.Count} [{string.Join(",", rt.Rows.Select(x => x.RawName + ":" + x.Score))}]");

        // 4. 花名册近似纠错安全边界
        var fuzzyRoster = Roster("王云璇", "刘阳", "刘腾", "何雨绮", "李家辉");
        var rowFuzzy1 = new HandwrittenRow { RawName = "王云旋", RawScoreText = "100", Score = 100 };
        CloudSheetParser.ApplyRosterMatch(rowFuzzy1, fuzzyRoster);
        check("模糊纠错：3 字名错 1 字唯一候选自动纠正并打近似标记", rowFuzzy1.Matched?.Name == "王云璇" && rowFuzzy1.IsFuzzyMatched, "王云旋 not fuzzy matched");

        var rowFuzzy2 = new HandwrittenRow { RawName = "刘阳" };
        CloudSheetParser.ApplyRosterMatch(rowFuzzy2, fuzzyRoster);
        check("模糊纠错安全：2 字名相近但非包含不自动乱配（刘阳→刘腾防呆）", rowFuzzy2.Matched is null || rowFuzzy2.Matched.Name == "刘阳",
            $"got {rowFuzzy2.Matched?.Name}");

        var rowUnknown = new HandwrittenRow { RawName = "孙陌生" };
        CloudSheetParser.ApplyRosterMatch(rowUnknown, fuzzyRoster);
        check("模糊纠错：名单外学生不乱配", rowUnknown.Matched is null, $"got {rowUnknown.Matched?.Name}");

        var rowScribble = new HandwrittenRow { RawName = "王小明☰" };
        CloudSheetParser.ApplyRosterMatch(rowScribble, fuzzyRoster.Append(new Student { Id = "x9", Name = "王小明", Active = true }).ToList());
        check("模糊纠错：去掉涂改符后精确对应", rowScribble.Matched?.Name == "王小明", $"got {rowScribble.Matched?.Name}");

        // 5. 同一学生重复出现时只勾第一行
        const string dupMd = "<table><tr><td>张三</td><td>90</td></tr><tr><td>张三</td><td>92</td></tr></table>";
        var rd = CloudSheetParser.ParsePaddleMarkdown(dupMd, roster);
        check("重复行：同一学生第二行自动取消勾选并标注重复", rd.Rows.Count == 2 && rd.Rows[0].Include && !rd.Rows[1].Include && rd.Rows[1].IsDuplicateOfEarlier, "dup handling failed");

        // 6. 百度手写 JSON 解析 + 错误码翻译
        const string hwOk = """{"words_result":[{"words":"张三98","location":{"left":10,"top":20,"width":120,"height":30}},{"words":"李四","location":{"left":300,"top":21,"width":70,"height":28}}],"words_result_num":2,"log_id":123}""";
        var (tokens, err) = CloudSheetParser.ParseBaiduHandwritingJson(hwOk);
        check("百度手写 JSON：解析出 2 个带坐标词块", err is null && tokens is { Count: 2 } && tokens[1].X == 300 && tokens[1].Height == 28, err ?? "null tokens");

        var (_, errQuota) = CloudSheetParser.ParseBaiduHandwritingJson("""{"error_code":17,"error_msg":"Open api daily request limit reached"}""");
        check("百度错误码 17 翻成中文且不泄露技术细节", errQuota is not null && errQuota.Contains("免费额度已用完") && errQuota.Contains("不会扣费"), errQuota ?? "no err");

        // 7. Paddle 任务提交/轮询 JSON 解析
        var taskId = CloudSheetParser.ParsePaddleSubmitTaskId("""{"error_code":0,"result":{"task_id":"task-abc"}}""", out var subErr);
        check("Paddle 提交返回 task_id", taskId == "task-abc" && subErr is null, taskId ?? "null task");
        var qRunning = CloudSheetParser.ParsePaddleQueryJson("""{"error_code":0,"result":{"status":"running"}}""");
        check("Paddle 轮询 running 状态", qRunning.Status == "running" && qRunning.Error is null, qRunning.Status);
        var qDone = CloudSheetParser.ParsePaddleQueryJson("""{"error_code":0,"result":{"status":"success","markdown_url":"https://example/md.md","parse_result_url":"https://example/r.json"}}""");
        check("Paddle 轮询 success 给出下载地址", qDone.Status == "success" && qDone.MarkdownUrl == "https://example/md.md", qDone.Status);

        // 8. parse_result JSON 兜底提取 text
        var fallbackMd = CloudSheetParser.ExtractMarkdownFromParseResultJson("""{"pages":[{"text":"<table><tr><td>张三</td><td>90</td></tr></table>"}]}""");
        check("parse_result JSON 兜底提取页面文本", fallbackMd is not null && fallbackMd.Contains("张三"), fallbackMd ?? "null");
    }
}
