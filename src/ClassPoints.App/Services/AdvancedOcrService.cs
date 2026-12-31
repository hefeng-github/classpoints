using ClassPoints.Core;
using ClassPoints.Data;
using ClassPoints.Data.Ocr;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage.Streams;

namespace ClassPoints.App.Services;

public sealed record AdvancedOcrTable(SheetGrid Grid, string SourceName, string EngineLabel);

/// <summary>
/// 高级加分的多列 OCR 导入：保留整张表的列结构（不压成「姓名+一门分」），交给 Core 的
/// <see cref="AdvancedTableParser"/> 还原网格，再进入可人工修正的数据源。
///
/// 与杂项原有识别共用引擎偏好和 DPAPI 密钥文件。密钥文件在 <see cref="Database.RootDir"/> 下，
/// 所以 --db 指向临时目录时只会读写测试目录的密钥，绝不碰正式目录的密钥，也不会调用云端扣老师额度。
/// </summary>
public static class AdvancedOcrService
{
    public static async Task<List<AdvancedOcrTable>> FromFilesAsync(
        IEnumerable<string> paths, IProgress<string>? progress, CancellationToken ct = default)
    {
        var result = new List<AdvancedOcrTable>();
        var list = paths.Where(File.Exists).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var engineKind = SheetRecognitionService.CurrentEngine;

        for (var i = 0; i < list.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            var path = Path.GetFullPath(list[i]);
            var baseName = Path.GetFileNameWithoutExtension(path);
            progress?.Report($"正在读取文件 {i + 1}/{list.Count}：{Path.GetFileName(path)}…");

            List<byte[]> pages;
            if (path.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase))
            {
                progress?.Report($"正在把 PDF 转成高清图片（{Path.GetFileName(path)}）…");
                var (rendered, _) = await SheetRecognitionService.RenderPdfPagesAsync(path);
                pages = rendered;
            }
            else if (SheetRecognitionService.IsImageExt(path))
            {
                // 直接用普通文件流读取，绕开 StorageFile.GetFileFromPathAsync 的沙盒路径授权限制
                // （文件来自 FileOpenPicker，部分运行模式下 StorageFile 会被拒绝访问）。
                using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                using var stream = fs.AsRandomAccessStream();
                pages = [await SheetRecognitionService.NormalizeImageAsync(stream, engineKind == CloudOcrEngineKind.PaddleVl)];
            }
            else continue;

            var part = await RecognizePagesAsync(pages, baseName, progress, ct);
            result.AddRange(part);
        }
        return result;
    }

    public static async Task<List<AdvancedOcrTable>> FromClipboardImageAsync(
        IProgress<string>? progress, CancellationToken ct = default)
    {
        var view = Clipboard.GetContent();
        if (!view.Contains(StandardDataFormats.Bitmap))
            throw new InvalidOperationException("剪贴板里没有图片。先截图，再点这个按钮。");
        progress?.Report("正在读取剪贴板图片…");
        var reference = await view.GetBitmapAsync();
        using var stream = await reference.OpenReadAsync();
        var png = await SheetRecognitionService.NormalizeImageAsync(stream, preferJpeg: SheetRecognitionService.CurrentEngine == CloudOcrEngineKind.PaddleVl);
        return await RecognizePagesAsync([png], $"剪贴板图片-{DateTime.Now:HHmmss}", progress, ct);
    }

    public static async Task<string?> ReadClipboardTextAsync()
    {
        try
        {
            var view = Clipboard.GetContent();
            if (!view.Contains(StandardDataFormats.Text)) return null;
            var text = await view.GetTextAsync();
            return string.IsNullOrWhiteSpace(text) ? null : text;
        }
        catch { return null; }
    }

    private static async Task<List<AdvancedOcrTable>> RecognizePagesAsync(
        List<byte[]> pages, string baseName, IProgress<string>? progress, CancellationToken ct)
    {
        var kind = SheetRecognitionService.CurrentEngine;
        var label = kind switch
        {
            CloudOcrEngineKind.PaddleVl => "PaddleOCR-VL",
            CloudOcrEngineKind.BaiduHandwriting => "百度手写识别",
            _ => "本机离线识别",
        };

        var result = new List<AdvancedOcrTable>();
        var errors = new List<string>();

        if (kind == CloudOcrEngineKind.PaddleVl)
        {
            var keys = SheetRecognitionService.LoadKeys() ?? throw new OcrKeysMissingException();
            for (var i = 0; i < pages.Count; i++)
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    var b64 = Convert.ToBase64String(pages[i]);
                    progress?.Report($"PaddleOCR-VL 提交第 {i + 1}/{pages.Count} 页…");
                    var submit = await BaiduOcrClient.SubmitPaddleVlAsync(keys.ApiKey, keys.SecretKey, b64, $"advanced-{i + 1}.jpg", ct);
                    var taskId = CloudSheetParser.ParsePaddleSubmitTaskId(submit, out var subErr)
                        ?? throw new InvalidOperationException(subErr ?? "提交失败");

                    string? mdUrl = null, jsUrl = null;
                    var sw = System.Diagnostics.Stopwatch.StartNew();
                    while (true)
                    {
                        await Task.Delay(2500, ct);
                        progress?.Report($"PaddleOCR-VL 解析第 {i + 1}/{pages.Count} 页（已等 {sw.Elapsed.TotalSeconds:0} 秒）…");
                        var q = await BaiduOcrClient.QueryPaddleVlAsync(keys.ApiKey, keys.SecretKey, taskId, ct);
                        var pq = CloudSheetParser.ParsePaddleQueryJson(q);
                        if (pq.Status == "failed") throw new InvalidOperationException(pq.Error ?? "云端解析失败");
                        if (pq.Status == "success") { mdUrl = pq.MarkdownUrl; jsUrl = pq.ParseResultUrl; break; }
                        if (sw.Elapsed.TotalSeconds > 120) throw new TimeoutException("PaddleOCR-VL 超过 2 分钟未完成，可换其他引擎重试。");
                    }

                    string? markdown = null;
                    if (!string.IsNullOrEmpty(mdUrl)) markdown = await BaiduOcrClient.DownloadTextAsync(mdUrl, ct);
                    if (string.IsNullOrWhiteSpace(markdown) && !string.IsNullOrEmpty(jsUrl))
                        markdown = CloudSheetParser.ExtractMarkdownFromParseResultJson(await BaiduOcrClient.DownloadTextAsync(jsUrl, ct));

                    var grids = AdvancedTableParser.FromMarkdown(markdown)
                        .Where(g => g.RowCount >= 2 && g.ColumnCount >= 2).ToList();
                    for (var k = 0; k < grids.Count; k++)
                    {
                        var suffix = pages.Count > 1 ? $"·第{i + 1}页" : "";
                        if (grids.Count > 1) suffix += $"·表{k + 1}";
                        result.Add(new AdvancedOcrTable(grids[k], baseName + suffix, label));
                    }
                    if (grids.Count == 0) errors.Add($"第 {i + 1} 页没识别出多列表格。");
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex) when (pages.Count > 1)
                {
                    errors.Add($"第 {i + 1} 页失败：{ex.Message}");
                }
            }
        }
        else
        {
            for (var i = 0; i < pages.Count; i++)
            {
                ct.ThrowIfCancellationRequested();
                progress?.Report($"{label}第 {i + 1}/{pages.Count} 页…");
                List<OcrToken> tokens;
                if (kind == CloudOcrEngineKind.BaiduHandwriting)
                {
                    var keys = SheetRecognitionService.LoadKeys() ?? throw new OcrKeysMissingException();
                    var json = await BaiduOcrClient.RecognizeHandwritingAsync(keys.ApiKey, keys.SecretKey, Convert.ToBase64String(pages[i]), ct);
                    var (t, err) = CloudSheetParser.ParseBaiduHandwritingJson(json);
                    if (t is null) throw new InvalidOperationException(err ?? "手写识别失败");
                    tokens = t;
                }
                else
                {
                    var tmpDir = Path.Combine(Database.TempDir, "ocr-local");
                    Directory.CreateDirectory(tmpDir);
                    var tmpFile = Path.Combine(tmpDir, $"adv-{Guid.NewGuid():N}.jpg");
                    await File.WriteAllBytesAsync(tmpFile, pages[i], ct);
                    try
                    {
                        var outcome = await HandwritingOcr.RecognizeFileAsync(tmpFile);
                        tokens = outcome.Tokens;
                    }
                    finally
                    {
                        try { File.Delete(tmpFile); } catch { }
                    }
                }

                var grid = AdvancedTableParser.FromTokens(tokens, baseName);
                if (grid.RowCount >= 2 && grid.ColumnCount >= 2)
                {
                    var suffix = pages.Count > 1 ? $"·第{i + 1}页" : "";
                    result.Add(new AdvancedOcrTable(grid, baseName + suffix, label));
                }
                else errors.Add($"第 {i + 1} 页读到了文字但没排成多列（可改用「粘贴 OCR 文字/表格」手工粘贴）。");
            }
        }

        if (result.Count == 0)
            throw new InvalidOperationException("没有识别出可用的表格数据。" + (errors.Count > 0 ? "\n" + string.Join("\n", errors.Take(3)) : ""));

        return result;
    }
}
