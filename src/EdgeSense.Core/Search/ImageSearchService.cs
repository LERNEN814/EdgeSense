using System.Text.Json;
using EdgeSense.Core.Ai;
using EdgeSense.Core.Config;

namespace EdgeSense.Core.Search;

/// <summary>
/// Outcome of preparing a reverse image search target URL, including clipboard fallback state.
/// </summary>
public sealed record ImageSearchResult(string TargetUrl, bool UsedDirectUpload, string? FallbackReason);

/// <summary>
/// Uploads screenshots to ImgBB (when configured) for direct reverse image search,
/// or falls back gracefully to the engine homepage with clipboard guidance.
/// </summary>
public sealed class ImageSearchService
{
    private const int DefaultExpirationSeconds = 600;
    private const int MinExpirationSeconds = 60;
    private const int MaxExpirationSeconds = 15_552_000;

    private readonly Func<EdgeSenseConfig> _getConfig;
    private readonly ConfigStore _configStore;
    private readonly HttpClient _httpClient;

    public ImageSearchService(
        Func<EdgeSenseConfig> getConfig,
        ConfigStore configStore,
        HttpClient? httpClient = null)
    {
        ArgumentNullException.ThrowIfNull(getConfig);
        ArgumentNullException.ThrowIfNull(configStore);

        _getConfig = getConfig;
        _configStore = configStore;
        _httpClient = httpClient ?? new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
    }

    public static string BuildHomepageUrl(VisualSearchEngine engine) => engine switch
    {
        VisualSearchEngine.BingVisual => "https://www.bing.com/visualsearch",
        VisualSearchEngine.BaiduShitu => "https://graph.baidu.com/pc/index",
        _ => "https://lens.google.com/"
    };

    public static string BuildVisualSearchUrl(VisualSearchEngine engine, string uploadedUrl)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(uploadedUrl);

        var encodedUrl = Uri.EscapeDataString(uploadedUrl.Trim());
        return engine switch
        {
            VisualSearchEngine.BingVisual => $"https://www.bing.com/images/search?view=detailv2&iss=sbi&q=imgurl:{encodedUrl}",
            VisualSearchEngine.BaiduShitu => $"https://graph.baidu.com/details?isfromtusoupc=1&tn=pc&carousel=0&image={encodedUrl}",
            _ => $"https://lens.google.com/uploadbyurl?url={encodedUrl}"
        };
    }

    public async Task<ImageSearchResult> PrepareVisualSearchAsync(byte[] pngBytes, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(pngBytes);
        if (pngBytes.Length == 0)
        {
            throw new ArgumentException("PNG payload cannot be empty.", nameof(pngBytes));
        }

        var config = _getConfig() ?? new EdgeSenseConfig();
        var homepage = BuildHomepageUrl(config.ImageSearchEngine);

        var apiKey = _configStore.UnprotectSecret(config.EncryptedImageHostApiKey);
        if (string.IsNullOrWhiteSpace(apiKey))
        {
            return new ImageSearchResult(
                homepage,
                UsedDirectUpload: false,
                FallbackReason: "未配置临时图床 API Key，已复制截图到剪贴板。");
        }

        var expiration = config.ImageHostExpirationSeconds <= 0
            ? DefaultExpirationSeconds
            : Math.Clamp(config.ImageHostExpirationSeconds, MinExpirationSeconds, MaxExpirationSeconds);

        var uploadEndpoint =
            $"https://api.imgbb.com/1/upload?expiration={expiration}&key={Uri.EscapeDataString(apiKey)}";

        try
        {
            using var multipart = new MultipartFormDataContent();
            multipart.Add(new StringContent(Convert.ToBase64String(pngBytes)), "image");

            using var request = new HttpRequestMessage(HttpMethod.Post, uploadEndpoint)
            {
                Content = multipart
            };

            using var response = await _httpClient.SendAsync(request, ct).ConfigureAwait(false);
            var body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);

            if (!response.IsSuccessStatusCode)
            {
                var reason = OpenAiCompatibleClient.RedactSecrets(
                    $"HTTP {(int)response.StatusCode} {body}".Trim(),
                    apiKey);
                return CreateUploadFallback(homepage, reason);
            }

            var uploadedUrl = ExtractUploadedUrl(body, apiKey, out var parseError);
            if (uploadedUrl is null)
            {
                return CreateUploadFallback(homepage, parseError ?? "响应缺少有效图片链接");
            }

            var directUrl = BuildVisualSearchUrl(config.ImageSearchEngine, uploadedUrl);
            return new ImageSearchResult(directUrl, UsedDirectUpload: true, FallbackReason: null);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            var reason = OpenAiCompatibleClient.RedactSecrets(ex.Message, apiKey);
            return CreateUploadFallback(homepage, reason);
        }
    }

    private static ImageSearchResult CreateUploadFallback(string homepage, string redactedReason)
        => new(homepage, UsedDirectUpload: false, FallbackReason: $"临时图床上传失败（{redactedReason}），已复制截图到剪贴板。");

    private static string? ExtractUploadedUrl(string jsonBody, string apiKey, out string? errorReason)
    {
        errorReason = null;
        if (string.IsNullOrWhiteSpace(jsonBody))
        {
            errorReason = "空响应";
            return null;
        }

        try
        {
            using var doc = JsonDocument.Parse(jsonBody);
            var root = doc.RootElement;

            if (root.TryGetProperty("success", out var successProp) &&
                successProp.ValueKind == JsonValueKind.False)
            {
                var errMsg = root.TryGetProperty("error", out var errProp)
                    ? errProp.ToString()
                    : "图床返回失败状态";
                errorReason = OpenAiCompatibleClient.RedactSecrets(errMsg, apiKey);
                return null;
            }

            if (root.TryGetProperty("data", out var dataProp) &&
                dataProp.ValueKind == JsonValueKind.Object)
            {
                var candidate = TryGetString(dataProp, "url") ?? TryGetString(dataProp, "display_url");
                if (!string.IsNullOrWhiteSpace(candidate) &&
                    Uri.TryCreate(candidate, UriKind.Absolute, out var uri) &&
                    (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps))
                {
                    return candidate;
                }
            }

            errorReason = "响应缺少 data.url";
            return null;
        }
        catch (JsonException ex)
        {
            errorReason = OpenAiCompatibleClient.RedactSecrets(ex.Message, apiKey);
            return null;
        }
    }

    private static string? TryGetString(JsonElement obj, string propertyName)
        => obj.TryGetProperty(propertyName, out var prop) && prop.ValueKind == JsonValueKind.String
            ? prop.GetString()
            : null;
}
