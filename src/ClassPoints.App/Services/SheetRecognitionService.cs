using ClassPoints.Core;
using ClassPoints.Data;
using ClassPoints.Data.Ocr;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.ApplicationModel.DataTransfer;
using Windows.Foundation;
using Windows.Graphics.Imaging;
using Windows.Storage;
using Windows.Storage.Streams;

namespace ClassPoints.App.Services;

/// <summary>识别完成待人工核对的结果（入库前不碰任何数据库表）。</summary>
public sealed record RecognizedSheet(
    List<HandwrittenRow> Rows,
    string? SuggestedTitle,
    string? SuggestedDate,
    List<BitmapImage> PageImages,
    string EngineLabel,
    string? Notice);

public static class SheetRecognitionService
{
    public static CloudOcrEngineKind CurrentEngine
    {
        get => App.Services.Settings.OcrEngine switch
        {
            "handwriting" => CloudOcrEngineKind.BaiduHandwriting,
            "local" => CloudOcrEngineKind.LocalOffline,
            _ => CloudOcrEngineKind.PaddleVl,
        };
        set => App.Services.Settings.OcrEngine = value switch
        {
            CloudOcrEngineKind.BaiduHandwriting => "handwriting",
            CloudOcrEngineKind.LocalOffline => "local",
            _ => "paddle-vl",
        };
    }

    public static bool EngineNeedsCloud(CloudOcrEngineKind kind) => kind != CloudOcrEngineKind.LocalOffline;

    public static (string ApiKey, string SecretKey)? LoadKeys() => BaiduOcrSecretStore.Load();

    public static void SaveKeys(string apiKey, string secretKey) => BaiduOcrSecretStore.Save(apiKey, secretKey);

    /// <summary>剪贴板里若是复制了整个 PDF/图片文件则返回其路径，否则返回 null。</summary>
    public static async Task<string?> ClipboardFilePathAsync()
    {
        var view = Clipboard.GetContent();
        if (!view.Contains(StandardDataFormats.StorageItems)) return null;
        try
        {
            var items = await view.GetStorageItemsAsync();
            var path = items.OfType<StorageFile>().FirstOrDefault()?.Path;
            if (!string.IsNullOrEmpty(path) &&
                (path.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase) || IsImageExt(path)))
                return path;
        }
        catch (Exception ex)
        {
            App.Services.Log("剪贴板取文件路径失败：" + ex.Message);
        }
        return null;
    }

    public static async Task<RecognizedSheet> FromClipboardAsync(
        BonusConvertMode mode, double threshold, int thresholdDelta, double perPoints,
        IProgress<string>? progress, CancellationToken ct = default, double coefficient = 1)
    {
        var filePath = await ClipboardFilePathAsync();
        if (filePath is not null)
            return await FromFileAsync(filePath, mode, threshold, thresholdDelta, perPoints, progress, ct, coefficient);

        progress?.Report("正在读取剪贴板图片…");
        var view = Clipboard.GetContent();
        if (!view.Contains(StandardDataFormats.Bitmap))
            throw new InvalidOperationException("剪贴板里没有图片，也不是 PDF/图片文件。先截图或在文件夹里复制文件再粘贴。");

        var reference = await view.GetBitmapAsync();
        using var stream = await reference.OpenReadAsync();
        var pngBytes = await NormalizeImageAsync(stream, preferJpeg: false);
        var sourceName = "剪贴板图片";
        return await RunOnPagesAsync([pngBytes], sourceName, mode, threshold, thresholdDelta, perPoints, progress, ct, coefficient);
    }

    public static async Task<RecognizedSheet> FromFileAsync(
        string filePath,
        BonusConvertMode mode, double threshold, int thresholdDelta, double perPoints,
        IProgress<string>? progress, CancellationToken ct = default, double coefficient = 1)
    {
        var fullPath = Path.GetFullPath(filePath);
        if (!File.Exists(fullPath)) throw new FileNotFoundException("找不到文件：" + fullPath);

        List<byte[]> pages;
        string? notice = null;
        if (fullPath.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase))
        {
            progress?.Report("正在把 PDF 转成高清图片…");
            var (rendered, truncated) = await RenderPdfPagesAsync(fullPath);
            pages = rendered;
            if (truncated) notice = "这份 PDF 页数较多，本次只处理了前 20 页，其余页请分批导入。";
        }
        else
        {
            var storageFile = await StorageFile.GetFileFromPathAsync(fullPath);
            using var stream = await storageFile.OpenReadAsync();
            var encoded = await NormalizeImageAsync(stream, preferJpeg: CurrentEngine == CloudOcrEngineKind.PaddleVl);
            pages = [encoded];
        }

        var label = Path.GetFileName(fullPath);
        var (result, notice2) = await RunCoreOnPagesAsync(pages, mode, threshold, thresholdDelta, perPoints, progress, ct, coefficient);
        var mergedNotice = string.Join(" ", new[] { notice, notice2 }.Where(s => !string.IsNullOrWhiteSpace(s)));
        return result with
        {
            Notice = mergedNotice.Length > 0 ? mergedNotice : null,
            PageImages = await BuildPreviewsAsync(pages),
            EngineLabel = result.EngineLabel + " · " + label,
        };
    }

    private static async Task<(RecognizedSheet Result, string? Notice)> RunCoreOnPagesAsync(
        List<byte[]> pages, BonusConvertMode mode, double threshold, int thresholdDelta, double perPoints,
        IProgress<string>? progress, CancellationToken ct, double coefficient = 1)
    {
        var label = CurrentEngine switch
        {
            CloudOcrEngineKind.PaddleVl => "PaddleOCR-VL",
            CloudOcrEngineKind.BaiduHandwriting => "百度手写识别",
            _ => "本机离线识别",
        };
        // 先跑一次核心流程再补预览图（预览图在主线程构造）
        var rows = new List<HandwrittenRow>();
        string? title = null;
        string? date = null;
        string? extraNotice = null;

        var active = App.Services.Students.ListActive();

        if (CurrentEngine == CloudOcrEngineKind.LocalOffline)
        {
            var allTokens = new List<OcrToken>();
            for (var i = 0; i < pages.Count; i++)
            {
                ct.ThrowIfCancellationRequested();
                progress?.Report($"本机离线识别第 {i + 1}/{pages.Count} 页…");
                var tmpDir = Path.Combine(Database.TempDir, "ocr-local");
                Directory.CreateDirectory(tmpDir);
                var tmpFile = Path.Combine(tmpDir, $"p-{Guid.NewGuid():N}.jpg");
                await File.WriteAllBytesAsync(tmpFile, pages[i], ct);
                try
                {
                    var outcome = await HandwritingOcr.RecognizeFileAsync(tmpFile);
                    foreach (var t in outcome.Tokens)
                        allTokens.Add(t with { Y = t.Y + i * 100000 });
                }
                finally
                {
                    try { File.Delete(tmpFile); } catch { /* 临时文件清理失败不影响 */ }
                }
            }
            var parsed = HandwrittenSheetParser.ParseTokens(allTokens, active, mode, threshold, thresholdDelta, perPoints, coefficient);
            foreach (var r in parsed)
            {
                CloudSheetParser.ApplyRosterMatch(r, active);
                if (r.Matched is null && CloudSheetParser.IsNonStudentNoise(r.RawName)) continue;
                rows.Add(r);
            }
            foreach (var t in allTokens.Where(t => t.Text.Contains("成绩")).OrderBy(t => t.Y).Take(1))
                title = t.Text;
        }
        else
        {
            var keys = LoadKeys() ?? throw new OcrKeysMissingException();
            for (var i = 0; i < pages.Count; i++)
            {
                ct.ThrowIfCancellationRequested();
                var b64 = Convert.ToBase64String(pages[i]);
                if (CurrentEngine == CloudOcrEngineKind.PaddleVl)
                {
                    progress?.Report($"正在上传第 {i + 1}/{pages.Count} 页到 PaddleOCR-VL…");
                    App.Services.Log($"Paddle 第 {i + 1}/{pages.Count} 页开始提交（图片 {b64.Length} base64 字符）");
                    var submit = await BaiduOcrClient.SubmitPaddleVlAsync(keys.ApiKey, keys.SecretKey, b64, $"sheet-{i + 1}.jpg", ct);
                    var taskId = CloudSheetParser.ParsePaddleSubmitTaskId(submit, out var subErr)
                                 ?? throw new InvalidOperationException(subErr);
                    App.Services.Log("Paddle task 已受理 taskId=" + taskId);

                    var sw = System.Diagnostics.Stopwatch.StartNew();
                    string? mdUrl = null, jsUrl = null;
                    while (true)
                    {
                        await Task.Delay(2500, ct);
                        progress?.Report($"PaddleOCR-VL 正在解析第 {i + 1}/{pages.Count} 页（已等待 {sw.Elapsed.TotalSeconds:0} 秒）…");
                        var q = await BaiduOcrClient.QueryPaddleVlAsync(keys.ApiKey, keys.SecretKey, taskId, ct);
                        var parsedQ = CloudSheetParser.ParsePaddleQueryJson(q);
                        if (parsedQ.Status == "failed")
                            throw new InvalidOperationException(parsedQ.Error ?? "云端解析失败。");
                        if (parsedQ.Status == "success")
                        {
                            mdUrl = parsedQ.MarkdownUrl;
                            jsUrl = parsedQ.ParseResultUrl;
                            break;
                        }
                        if (sw.Elapsed.TotalSeconds > 120)
                            throw new TimeoutException("PaddleOCR-VL 解析超过 2 分钟未完成，请稍后重试或换「手写文字识别」引擎。");
                    }

                    string? markdown = null;
                    if (!string.IsNullOrEmpty(mdUrl))
                        markdown = await BaiduOcrClient.DownloadTextAsync(mdUrl, ct);
                    if (string.IsNullOrWhiteSpace(markdown) && !string.IsNullOrEmpty(jsUrl))
                    {
                        var js = await BaiduOcrClient.DownloadTextAsync(jsUrl, ct);
                        markdown = CloudSheetParser.ExtractMarkdownFromParseResultJson(js);
                    }
                    if (string.IsNullOrWhiteSpace(markdown))
                        throw new InvalidOperationException($"第 {i + 1} 页解析成功但没取到文本结果。");

                    App.Services.Log($"Paddle 第 {i + 1} 页 markdown 下载完成，长度 {markdown.Length}");
                    var pageResult = CloudSheetParser.ParsePaddleMarkdown(markdown, active, mode, threshold, thresholdDelta, perPoints, coefficient);
                    App.Services.Log($"Paddle 第 {i + 1} 页解析出 {pageResult.Rows.Count} 行");
                    title ??= pageResult.SuggestedTitle;
                    date ??= pageResult.SuggestedDate;
                    if (pageResult.Rows.Count == 0)
                        extraNotice = $"第 {i + 1} 页没有识别到「姓名 + 分数」行，可在核对窗口里手动加行。";
                    rows.AddRange(pageResult.Rows);
                }
                else
                {
                    progress?.Report($"百度手写识别第 {i + 1}/{pages.Count} 页…");
                    var json = await BaiduOcrClient.RecognizeHandwritingAsync(keys.ApiKey, keys.SecretKey, b64, ct);
                    var (tokens, err) = CloudSheetParser.ParseBaiduHandwritingJson(json);
                    if (tokens is null) throw new InvalidOperationException(err);
                    var shifted = tokens.Select(t => t with { Y = t.Y + i * 100000 }).ToList();
                    var parsed = HandwrittenSheetParser.ParseTokens(shifted, active, mode, threshold, thresholdDelta, perPoints, coefficient);
                    foreach (var r in parsed)
                    {
                        CloudSheetParser.ApplyRosterMatch(r, active);
                        if (r.Matched is null && CloudSheetParser.IsNonStudentNoise(r.RawName)) continue;
                        rows.Add(r);
                    }
                    if (title is null)
                        title = shifted.Where(t => t.Text.Contains("成绩单") || t.Text.Contains("考试") || t.Text.Contains("测验"))
                            .OrderBy(t => t.Y).Select(t => t.Text).FirstOrDefault();
                }
            }
        }

        // 跨页同人重复去重（三引擎统一兜底）：同一名学生只勾第一次出现的行，后面页出现的同名同人默认不勾，
        // 防止多页 PDF 分段或两页拍到同一批人时平时分被累加两遍。
        var seenIds = new HashSet<string>();
        foreach (var r in rows)
        {
            if (r.Matched is null) continue;
            if (!seenIds.Add(r.Matched.Id))
            {
                r.IsDuplicateOfEarlier = true;
                r.Include = false;
            }
        }

        return (new RecognizedSheet(rows, title, date, [], label, extraNotice), extraNotice);
    }

    private static async Task<RecognizedSheet> RunOnPagesAsync(
        List<byte[]> pages, string label, BonusConvertMode mode, double threshold, int thresholdDelta, double perPoints,
        IProgress<string>? progress, CancellationToken ct, double coefficient = 1)
    {
        var (result, notice) = await RunCoreOnPagesAsync(pages, mode, threshold, thresholdDelta, perPoints, progress, ct, coefficient);
        var previews = await BuildPreviewsAsync(pages);
        return result with
        {
            PageImages = previews,
            Notice = string.IsNullOrWhiteSpace(notice) ? null : notice,
            EngineLabel = result.EngineLabel + " · " + label,
        };
    }

    private static async Task<List<BitmapImage>> BuildPreviewsAsync(List<byte[]> pages)
    {
        var list = new List<BitmapImage>(pages.Count);
        foreach (var bytes in pages)
        {
            var bmp = new BitmapImage();
            using var ms = new InMemoryRandomAccessStream();
            using (var writer = new DataWriter(ms.GetOutputStreamAt(0)))
            {
                writer.WriteBytes(bytes);
                await writer.StoreAsync();
                await writer.FlushAsync();
            }
            ms.Seek(0);
            await bmp.SetSourceAsync(ms);
            list.Add(bmp);
        }
        return list;
    }

    internal static async Task<(List<byte[]> Pages, bool Truncated)> RenderPdfPagesAsync(string pdfPath)
    {
        var tmpDir = Path.Combine(Database.TempDir, "pdf-pages");
        Directory.CreateDirectory(tmpDir);
        var runDir = Path.Combine(tmpDir, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(runDir);

        App.Services.Log($"PDF 开始渲染：{Path.GetFileName(pdfPath)}");
        using var pdfFs = new FileStream(Path.GetFullPath(pdfPath), FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var pdfRas = pdfFs.AsRandomAccessStream();
        var doc = await Windows.Data.Pdf.PdfDocument.LoadFromStreamAsync(pdfRas);
        App.Services.Log($"PDF 加载完成，共 {doc.PageCount} 页");

        var result = new List<byte[]>();
        var count = Math.Min(doc.PageCount, 20u);
        try
        {
            for (uint p = 0; p < count; p++)
            {
                var pngPath = Path.Combine(runDir, $"page-{p + 1}.png");
                using (var page = doc.GetPage(p))
                {
                    using var fs = new FileStream(pngPath, FileMode.Create, FileAccess.ReadWrite);
                    using (var ras = fs.AsRandomAccessStream())
                    {
                        await page.RenderToStreamAsync(ras, new Windows.Data.Pdf.PdfPageRenderOptions
                        {
                            DestinationWidth = 2000,
                        });
                        await ras.FlushAsync();
                    }
                }
                using var decoderStream = File.OpenRead(pngPath);
                var rasIn = decoderStream.AsRandomAccessStream();
                var jpg = await ReEncodeStreamAsync(rasIn, preferJpeg: true);
                result.Add(jpg);
                App.Services.Log($"PDF 第 {p + 1} 页已转成 {jpg.Length} 字节图片");
            }
        }
        finally
        {
            try { Directory.Delete(runDir, recursive: true); } catch { /* 临时文件残留可下次清 */ }
        }
        return (result, doc.PageCount > 20);
    }

    internal static bool IsImageExt(string path) =>
        path.EndsWith(".png", StringComparison.OrdinalIgnoreCase) ||
        path.EndsWith(".jpg", StringComparison.OrdinalIgnoreCase) ||
        path.EndsWith(".jpeg", StringComparison.OrdinalIgnoreCase) ||
        path.EndsWith(".bmp", StringComparison.OrdinalIgnoreCase) ||
        path.EndsWith(".webp", StringComparison.OrdinalIgnoreCase);

    internal static async Task<byte[]> NormalizeImageAsync(IRandomAccessStream stream, bool preferJpeg)
    {
        stream.Seek(0);
        var decoder = await BitmapDecoder.CreateAsync(stream);
        double longSide = Math.Max(decoder.PixelWidth, decoder.PixelHeight);
        uint targetW = (uint)decoder.PixelWidth, targetH = (uint)decoder.PixelHeight;
        if (longSide > 2800 || longSide < 1400)
        {
            var desired = longSide > 2800 ? 2400 : 2000;
            var scale = desired / longSide;
            targetW = (uint)Math.Max(1, (int)(decoder.PixelWidth * scale));
            targetH = (uint)Math.Max(1, (int)(decoder.PixelHeight * scale));
        }
        var transform = new BitmapTransform
        {
            ScaledWidth = targetW,
            ScaledHeight = targetH,
            InterpolationMode = BitmapInterpolationMode.Fant,
        };
        using var bmp = await decoder.GetSoftwareBitmapAsync(
            BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied,
            transform, ExifOrientationMode.RespectExifOrientation, ColorManagementMode.DoNotColorManage);
        return await EncodeSoftwareBitmapAsync(bmp, preferJpeg);
    }

    private static async Task<byte[]> ReEncodeStreamAsync(IRandomAccessStream stream, bool preferJpeg)
    {
        stream.Seek(0);
        var decoder = await BitmapDecoder.CreateAsync(stream);
        using var bmp = await decoder.GetSoftwareBitmapAsync(
            BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied,
            new BitmapTransform(), ExifOrientationMode.IgnoreExifOrientation, ColorManagementMode.DoNotColorManage);
        return await EncodeSoftwareBitmapAsync(bmp, preferJpeg);
    }

    private static async Task<byte[]> EncodeSoftwareBitmapAsync(SoftwareBitmap bmp, bool preferJpeg)
    {
        using var outMs = new InMemoryRandomAccessStream();
        BitmapEncoder encoder;
        if (preferJpeg)
        {
            var props = new BitmapPropertySet
            {
                { "ImageQuality", new BitmapTypedValue(0.92f, PropertyType.Single) },
            };
            encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.JpegEncoderId, outMs, props);
        }
        else
        {
            encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, outMs);
        }
        encoder.SetSoftwareBitmap(bmp);
        await encoder.FlushAsync();

        outMs.Seek(0);
        var buffer = new byte[outMs.Size];
        using var reader = new DataReader(outMs);
        await reader.LoadAsync((uint)buffer.Length);
        reader.ReadBytes(buffer);
        return buffer;
    }
}

public sealed class OcrKeysMissingException : Exception
{
    public OcrKeysMissingException() : base("还没配置百度 OCR 的 API Key / Secret Key。") { }
}
