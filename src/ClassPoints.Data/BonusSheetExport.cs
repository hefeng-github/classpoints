using ClosedXML.Excel;

namespace ClassPoints.Data;

public sealed record BonusExportRow(string Name, int Delta, string Note);

/// <summary>
/// 加减分表格（加分表）的 Excel 生成：只有「姓名 / 加减分 / 备注」三列，
/// 既能打印出来填，也能直接交给杂项页的「导入表格加平时分」读回入账。
/// </summary>
public static class BonusSheetExport
{
    public static byte[] Build(IEnumerable<BonusExportRow> rows)
    {
        using var wb = new XLWorkbook();
        var ws = wb.Worksheets.Add("加分表");
        Fill(ws, rows.ToList(), "正数加分、负数扣分（例如 5 或 -2），只按姓名匹配。");

        using var ms = new MemoryStream();
        wb.SaveAs(ms);
        return ms.ToArray();
    }

    public static byte[] BuildTemplate(IEnumerable<string> sampleNames)
    {
        var names = sampleNames.Take(4).ToList();
        while (names.Count < 4) names.Add(new[] { "张三", "李四", "王五", "赵六" }[names.Count]);

        var rows = new List<BonusExportRow>
        {
            new(names[0], 5, "课堂表现优秀"),
            new(names[1], 3, "作业按时完成"),
            new(names[2], -1, "迟到"),
            new(names[3], 2, "主动回答问题"),
        };

        using var wb = new XLWorkbook();
        var ws = wb.Worksheets.Add("加分表");
        Fill(ws, rows, "按姓名匹配：正数加分、负数扣分，可写 +5 或 -1。示例行可直接改掉。");

        using var ms = new MemoryStream();
        wb.SaveAs(ms);
        return ms.ToArray();
    }

    private static void Fill(IXLWorksheet ws, List<BonusExportRow> rows, string tip)
    {
        string[] headers = ["姓名", "加减分", "备注"];
        for (var i = 0; i < headers.Length; i++)
        {
            var cell = ws.Cell(1, i + 1);
            cell.Value = headers[i];
            cell.Style.Font.Bold = true;
            cell.Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
            cell.Style.Fill.SetBackgroundColor(XLColor.FromHtml("#EEF3F9"));
            cell.CreateComment().AddText(tip);
        }

        for (var r = 0; r < rows.Count; r++)
        {
            var row = r + 2;
            ws.Cell(row, 1).Value = rows[r].Name;
            ws.Cell(row, 2).Value = rows[r].Delta;
            ws.Cell(row, 2).Style.NumberFormat.Format = "0";
            ws.Cell(row, 3).Value = rows[r].Note;
        }

        SheetFit.Columns(ws, headers.Length, [10, 10, 24]);
        ws.SheetView.FreezeRows(1);
    }
}
