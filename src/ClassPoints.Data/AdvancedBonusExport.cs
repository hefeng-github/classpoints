using ClassPoints.Core;
using ClosedXML.Excel;

namespace ClassPoints.Data;

public sealed record AdvancedExportRow(string Name, string StudentNo, string RawValue, string DeltaText, string Status, string Formula);

/// <summary>高级加分计算结果导出（导出的是本机文件，不碰数据库、不触发同步）。</summary>
public static class AdvancedBonusExport
{
    public static byte[] Build(string formula, string periodName, IReadOnlyList<AdvancedMetric> metrics, IEnumerable<AdvancedExportRow> rows, string? extraNotes = null)
    {
        using var wb = new XLWorkbook();
        var ws = wb.Worksheets.Add("高级加分结果");
        string[] headers = ["姓名", "学号", "计算值", "加减分", "说明"];
        for (var i = 0; i < headers.Length; i++)
        {
            var c = ws.Cell(1, i + 1);
            c.Value = headers[i];
            c.Style.Font.Bold = true;
            c.Style.Fill.SetBackgroundColor(XLColor.FromHtml("#EEF3F9"));
        }

        var list = rows.ToList();
        for (var r = 0; r < list.Count; r++)
        {
            var row = r + 2;
            ws.Cell(row, 1).Value = list[r].Name;
            ws.Cell(row, 2).Value = list[r].StudentNo;
            ws.Cell(row, 3).Value = list[r].RawValue;
            if (int.TryParse(list[r].DeltaText.TrimStart('+'), out var d)) ws.Cell(row, 4).Value = d;
            else ws.Cell(row, 4).Value = list[r].DeltaText;
            ws.Cell(row, 5).Value = list[r].Status;
        }
        SheetFit.Columns(ws, headers.Length, [12, 14, 12, 10, 34]);
        ws.SheetView.FreezeRows(1);

        var info = wb.Worksheets.Add("计算说明");
        info.Cell(1, 1).Value = "项目";
        info.Cell(1, 2).Value = "内容";
        info.Cell(1, 1).Style.Font.Bold = true;
        info.Cell(1, 2).Style.Font.Bold = true;
        info.Cell(2, 1).Value = "导出时间";
        info.Cell(2, 2).Value = DateTime.Now.ToString("yyyy-MM-dd HH:mm");
        info.Cell(3, 1).Value = "计算周期";
        info.Cell(3, 2).Value = periodName;
        info.Cell(4, 1).Value = "公式";
        info.Cell(4, 2).Value = formula;
        info.Cell(5, 1).Value = "说明";
        info.Cell(5, 2).Value = "原始导入数据只保存在老师本机；导出的 Excel 也不会自动同步。";
        var nextRow = 6;
        if (!string.IsNullOrWhiteSpace(extraNotes))
        {
            nextRow++;
            info.Cell(nextRow, 1).Value = "规则白话说明";
            info.Cell(nextRow, 2).Value = extraNotes;
            info.Cell(nextRow, 2).Style.Alignment.WrapText = true;
        }

        var rowIdx = Math.Max(7, nextRow + 2);
        info.Cell(rowIdx, 1).Value = "变量代号";
        info.Cell(rowIdx, 2).Value = "变量含义";
        info.Cell(rowIdx, 1).Style.Font.Bold = true;
        info.Cell(rowIdx, 2).Style.Font.Bold = true;
        foreach (var m in metrics)
        {
            rowIdx++;
            info.Cell(rowIdx, 1).Value = m.Code;
            info.Cell(rowIdx, 2).Value = m.Label;
        }
        SheetFit.Columns(info, 2, [14, 50], max: 70);

        using var ms = new MemoryStream();
        wb.SaveAs(ms);
        return ms.ToArray();
    }
}
