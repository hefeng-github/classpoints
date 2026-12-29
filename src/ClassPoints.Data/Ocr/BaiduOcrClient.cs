using System.Runtime.Versioning;
using System.Text;
using System.Text.Json;
using ClassPoints.Core;
using ClassPoints.Data.Sync;

namespace ClassPoints.Data.Ocr;

public enum CloudOcrEngineKind
{
    /// <summary>百度 PaddleOCR-VL 文档解析（多模态，送 200 页，最准）。</summary>
    PaddleVl = 0,

    /// <summary>百度手写文字识别（免费 1000 次/月，同步接口）。</summary>
    BaiduHandwriting = 1,

    /// <summary>本机 Windows 离线 OCR（不联网、免费，仅适合工整楷体）。</summary>
    LocalOffline = 2,
}

/// <summary>
/// 百度 OCR 密钥的本机加密保存（DPAPI，跟同步凭据同一套加密）。
/// 只存数据目录下的 <c>ocr-baidu.bin</c>，不进 SQLite、不进同步、不导出配置包；
/// 因此 --db 隔离测试会自动读写测试目录自己的密钥文件，绝不碰正式目录的密钥。
/// </summary>
[SupportedOSPlatform("windows")]
public static class BaiduOcrSecretStore
{
    public const string FileName = "ocr-baidu.bin";

    public static string FilePath => Path.Combine(Database.RootDir, FileName);

    public static (string ApiKey, string SecretKey)? Load()
    {
        try
        {
            if (!File.Exists(FilePath)) return null;
            var plain = Dpapi.Unprotect(File.ReadAllBytes(FilePath));
            using var doc = JsonDocument.Parse(Encoding.UTF8.GetString(plain));
            var ak = doc.RootElement.TryGetProperty("ak", out var a) ? a.GetString() ?? "" : "";
            var sk = doc.RootElement.TryGetProperty("sk", out var s) ? s.GetString() ?? "" : "";
            return ak.Length > 0 && sk.Length > 0 ? (ak, sk) : null;
        }
        catch
        {
            // 换 Windows 账号登录、密文损坏：当作未配置，让老师在界面里重填即可
            return null;
        }
    }

    public static void Save(string apiKey, string secretKey)
    {
        var json = JsonSerializer.SerializeToUtf8Bytes(new { ak = apiKey.Trim(), sk = secretKey.Trim() });
        var cipher = Dpapi.Protect(json);
        Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
        var tmp = FilePath + ".tmp";
        File.WriteAllBytes(tmp, cipher);
        File.Move(tmp, FilePath, overwrite: true);
    }

    public static void Clear()
    {
        if (File.Exists(FilePath)) File.Delete(FilePath);
    }
}

/// <summary>
/// 百度智能云 OCR HTTP 客户端：只做鉴权 token 获取/缓存、两个识别接口和结果文件下载。
/// 返回原始 JSON 交给 <see cref="CloudSheetParser"/> 纯逻辑解析；不触碰学生名单库。
/// </summary>
public sealed class BaiduOcrClient
{
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(120) };
    private static readonly Dictionary<string, (string Token, DateTimeOffset ExpiresAt)> TokenCache = new(StringComparer.Ordinal);
    private static readonly SemaphoreSlim TokenLock = new(1, 1);

    /// <summary>只换取 access_token（不消耗任何 OCR 识别额度），用于「测试连接」。</summary>
    public static async Task<string> GetAccessTokenAsync(string apiKey, string secretKey, bool forceRefresh = false,
        CancellationToken ct = default)
    {
        apiKey = apiKey.Trim();
        secretKey = secretKey.Trim();
        if (apiKey.Length == 0 || secretKey.Length == 0)
            throw new InvalidOperationException("请先填写百度的 API Key 和 Secret Key。");

        await TokenLock.WaitAsync(ct);
        try
        {
            if (!forceRefresh && TokenCache.TryGetValue(apiKey, out var cached) && cached.ExpiresAt > DateTimeOffset.Now)
                return cached.Token;

            var url = "https://aip.baidubce.com/oauth/2.0/token?grant_type=client_credentials" +
                      $"&client_id={Uri.EscapeDataString(apiKey)}&client_secret={Uri.EscapeDataString(secretKey)}";
            using var resp = await Http.PostAsync(url, new FormUrlEncodedContent(new Dictionary<string, string>()), ct);
            var body = await resp.Content.ReadAsStringAsync(ct);
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.TryGetProperty("access_token", out var tp) && tp.ValueKind == JsonValueKind.String)
            {
                var token = tp.GetString()!;
                var seconds = doc.RootElement.TryGetProperty("expires_in", out var ex) && ex.ValueKind == JsonValueKind.Number
                    ? ex.GetDouble() : 86400 * 20;
                var expires = DateTimeOffset.Now.AddSeconds(Math.Max(3600, seconds - 86400));
                TokenCache[apiKey] = (token, expires);
                return token;
            }

            var errCode = doc.RootElement.TryGetProperty("error", out var e) ? e.GetString() ?? "" : "";
            var desc = doc.RootElement.TryGetProperty("error_description", out var ed) ? ed.GetString() ?? body : body;
            var hint = errCode is "invalid_client" or "invalid_grant" ? "（API Key 或 Secret Key 不正确，请到百度控制台应用管理复制最新的一对密钥）" : "";
            throw new InvalidOperationException($"百度鉴权失败{hint}：{desc}");
        }
        finally
        {
            TokenLock.Release();
        }
    }

    public static async Task<string> RecognizeHandwritingAsync(string apiKey, string secretKey, string imageBase64,
        CancellationToken ct = default) =>
        await PostWithTokenRetryAsync(apiKey, secretKey, "/rest/2.0/ocr/v1/handwriting",
            new Dictionary<string, string> { ["image"] = imageBase64, ["probability"] = "true" }, ct);

    public static async Task<string> SubmitPaddleVlAsync(string apiKey, string secretKey, string fileBase64, string fileName,
        CancellationToken ct = default) =>
        await PostWithTokenRetryAsync(apiKey, secretKey, "/rest/2.0/brain/online/v2/paddle-vl-parser/task",
            new Dictionary<string, string> { ["file_data"] = fileBase64, ["file_name"] = fileName }, ct);

    public static async Task<string> QueryPaddleVlAsync(string apiKey, string secretKey, string taskId,
        CancellationToken ct = default) =>
        await PostWithTokenRetryAsync(apiKey, secretKey, "/rest/2.0/brain/online/v2/paddle-vl-parser/task/query",
            new Dictionary<string, string> { ["task_id"] = taskId }, ct);

    public static async Task<string> DownloadTextAsync(string url, CancellationToken ct = default)
    {
        using var resp = await Http.GetAsync(url, ct);
        if (!resp.IsSuccessStatusCode)
            throw new InvalidOperationException($"下载识别结果失败（HTTP {(int)resp.StatusCode}），请重试。");
        return await resp.Content.ReadAsStringAsync(ct);
    }

    private static async Task<string> PostWithTokenRetryAsync(string apiKey, string secretKey, string path,
        Dictionary<string, string> form, CancellationToken ct)
    {
        for (var attempt = 0; attempt < 2; attempt++)
        {
            var token = await GetAccessTokenAsync(apiKey, secretKey, forceRefresh: attempt > 0, ct);
            var url = "https://aip.baidubce.com" + path + "?access_token=" + Uri.EscapeDataString(token);
            using var resp = await Http.PostAsync(url, new FormUrlEncodedContent(form), ct);
            var body = await resp.Content.ReadAsStringAsync(ct);
            if (!resp.IsSuccessStatusCode)
                throw new InvalidOperationException($"百度 OCR 网络请求失败（HTTP {(int)resp.StatusCode}）。");

            // access_token 过期（110/111）时自动强制刷新重试一次
            using (var doc = JsonDocument.Parse(body))
            {
                if (doc.RootElement.TryGetProperty("error_code", out var ec) &&
                    ec.ValueKind == JsonValueKind.Number && ec.GetInt64() is 110 or 111 && attempt == 0)
                    continue;
            }
            return body;
        }
        throw new InvalidOperationException("百度 access_token 刷新后仍被拒绝，请检查密钥权限。");
    }
}
