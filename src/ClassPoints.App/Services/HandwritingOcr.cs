using Windows.ApplicationModel.DataTransfer;
using Windows.Globalization;
using Windows.Graphics.Imaging;
using Windows.Media.Ocr;
using Windows.Storage.Streams;
using ClassPoints.Core;

namespace ClassPoints.App.Services;

public sealed record OcrOutcome(List<OcrToken> Tokens, string EngineLanguage, bool ChineseEngine);

/// <summary>
/// Windows 系统自带的离线 OCR（Windows.Media.Ocr），不联网、不装第三方包、学生照片不出本机。
/// 返回带像素坐标的词块列表，排布/配对/匹配全部交给 Core 的 <see cref="HandwrittenSheetParser"/>，
/// 因此解析逻辑可以脱离 UI 单测。
/// </summary>
public static class HandwritingOcr
{
    public static bool HasChineseEngine =>
        OcrEngine.AvailableRecognizerLanguages.Any(l =>
            l.LanguageTag.StartsWith("zh", StringComparison.OrdinalIgnoreCase));

    public static bool CanCreateEngine =>
        OcrEngine.TryCreateFromUserProfileLanguages() is not null ||
        OcrEngine.AvailableRecognizerLanguages.Count > 0;

    private static OcrEngine CreateEngine(out bool chineseEngine)
    {
        var zh = OcrEngine.AvailableRecognizerLanguages
            .FirstOrDefault(l => l.LanguageTag.StartsWith("zh", StringComparison.OrdinalIgnoreCase));
        if (zh is not null && OcrEngine.TryCreateFromLanguage(zh) is { } zhEngine)
        {
            chineseEngine = true;
            return zhEngine;
        }

        chineseEngine = false;
        var profile = OcrEngine.TryCreateFromUserProfileLanguages();
        if (profile is not null) return profile;

        var any = OcrEngine.AvailableRecognizerLanguages.FirstOrDefault();
        return any is not null && OcrEngine.TryCreateFromLanguage(any) is { } fallback
            ? fallback
            : throw new InvalidOperationException("这台电脑没有可用的 OCR 识别语言，请在 Windows 设置里安装语言包。");
    }

    public static async Task<OcrOutcome> RecognizeFileAsync(string path)
    {
        var bytes = await File.ReadAllBytesAsync(path);
        var engine = CreateEngine(out var chinese);
        using var stream = new InMemoryRandomAccessStream();
        await WriteBytesAsync(stream, bytes);
        stream.Seek(0);
        var tokens = await RunAsync(engine, stream);
        return new OcrOutcome(tokens, engine.RecognizerLanguage?.LanguageTag ?? "", chinese);
    }

    /// <summary>剪贴板里既支持截图位图，也支持在文件夹里右键复制的图片文件。</summary>
    public static async Task<OcrOutcome> RecognizeClipboardAsync()
    {
        var view = Clipboard.GetContent();
        IRandomAccessStream? stream = null;

        if (view.Contains(StandardDataFormats.Bitmap))
        {
            var reference = await view.GetBitmapAsync();
            stream = await reference.OpenReadAsync();
        }
        else if (view.Contains(StandardDataFormats.StorageItems))
        {
            var items = await view.GetStorageItemsAsync();
            var file = items.OfType<Windows.Storage.StorageFile>().FirstOrDefault();
            if (file is null) throw new InvalidOperationException("剪贴板里没有图片文件。");
            stream = new InMemoryRandomAccessStream();
            using (var input = await file.OpenReadAsync())
            using (var reader = new DataReader(input.GetInputStreamAt(0)))
            {
                var len = (uint)System.Math.Min(input.Size, 50L * 1024 * 1024);
                await reader.LoadAsync(len);
                var buffer = new byte[len];
                reader.ReadBytes(buffer);
                var mem = new InMemoryRandomAccessStream();
                await WriteBytesAsync(mem, buffer);
                stream = mem;
            }
            stream.Seek(0);
        }

        if (stream is null) throw new InvalidOperationException("剪贴板里没有图片。先截图或复制一张成绩单照片再粘贴。");

        using (stream)
        {
            var engine = CreateEngine(out var chinese);
            var tokens = await RunAsync(engine, stream);
            return new OcrOutcome(tokens, engine.RecognizerLanguage?.LanguageTag ?? "", chinese);
        }
    }

    private static async Task WriteBytesAsync(InMemoryRandomAccessStream target, byte[] bytes)
    {
        using var writer = new DataWriter(target.GetOutputStreamAt(0));
        writer.WriteBytes(bytes);
        await writer.StoreAsync();
    }

    private static async Task<List<OcrToken>> RunAsync(OcrEngine engine, IRandomAccessStream stream)
    {
        stream.Seek(0);
        var decoder = await BitmapDecoder.CreateAsync(stream);
        var maxDim = (double)OcrEngine.MaxImageDimension;

        SoftwareBitmap bitmap;
        if (decoder.PixelWidth > maxDim || decoder.PixelHeight > maxDim)
        {
            var scale = maxDim / System.Math.Max(decoder.PixelWidth, decoder.PixelHeight) * 0.98;
            var transform = new BitmapTransform
            {
                ScaledWidth = (uint)System.Math.Max(1, (int)(decoder.PixelWidth * scale)),
                ScaledHeight = (uint)System.Math.Max(1, (int)(decoder.PixelHeight * scale)),
                InterpolationMode = BitmapInterpolationMode.Fant,
            };
            bitmap = await decoder.GetSoftwareBitmapAsync(
                BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied,
                transform, ExifOrientationMode.RespectExifOrientation, ColorManagementMode.DoNotColorManage);
        }
        else
        {
            bitmap = await decoder.GetSoftwareBitmapAsync(
                BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied,
                new BitmapTransform(), ExifOrientationMode.RespectExifOrientation, ColorManagementMode.DoNotColorManage);
        }

        using (bitmap)
        {
            var result = await engine.RecognizeAsync(bitmap);
            var tokens = new List<OcrToken>();
            foreach (var line in result.Lines)
            {
                foreach (var word in line.Words)
                {
                    var r = word.BoundingRect;
                    tokens.Add(new OcrToken(word.Text, r.X, r.Y, r.Width, r.Height));
                }
            }
            return tokens;
        }
    }
}
