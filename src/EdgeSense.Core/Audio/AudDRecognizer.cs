using System.Net.Http.Headers;
using System.Text.Json;
using EdgeSense.Core.Config;

namespace EdgeSense.Core.Audio;

/// <summary>
/// Fallback BGM recognizer powered by the AudD audio recognition API using a DPAPI-protected API token.
/// </summary>
public sealed class AudDRecognizer : IBgmFingerprintRecognizer
{
    public const string DefaultEndpointUrl = "https://api.audd.io/";
    private const int UploadSampleRate = 16000;

    private static readonly HttpClient SharedHttpClient = new()
    {
        Timeout = TimeSpan.FromSeconds(25)
    };

    private readonly Func<EdgeSenseConfig> _getConfig;
    private readonly ConfigStore _configStore;
    private readonly HttpClient _httpClient;
    private readonly string _endpointUrl;

    public string ProviderName => "AudD";

    public AudDRecognizer(
        Func<EdgeSenseConfig> getConfig,
        ConfigStore configStore,
        HttpClient? httpClient = null,
        string? endpointUrl = null)
    {
        ArgumentNullException.ThrowIfNull(getConfig);
        ArgumentNullException.ThrowIfNull(configStore);

        _getConfig = getConfig;
        _configStore = configStore;
        _httpClient = httpClient ?? SharedHttpClient;
        _endpointUrl = string.IsNullOrWhiteSpace(endpointUrl)
            ? DefaultEndpointUrl
            : endpointUrl.Trim();
    }

    public async Task<BgmTrackResult?> RecognizeAsync(
        BgmAudioClip clip,
        string sourceTrackLabel,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(clip);
        if (clip.InterleavedSamples is null || clip.InterleavedSamples.Length == 0)
        {
            throw new ArgumentException("Audio clip samples cannot be empty.", nameof(clip));
        }

        var config = _getConfig() ?? new EdgeSenseConfig();
        var apiToken = _configStore.UnprotectSecret(config.EncryptedBgmApiKey).Trim();
        if (string.IsNullOrWhiteSpace(apiToken))
        {
            throw new BgmProviderException(
                ProviderName,
                isTransientOrRateLimited: false,
                "未配置 AudD API Token。");
        }

        var mono = AudioResampler.DownmixStereoToMono(clip.InterleavedSamples, clip.Channels);
        var resampled = AudioResampler.ResampleLinear(mono, clip.SampleRate, UploadSampleRate);
        var wavBytes = AudioResampler.EncodeWav16BitPcm(resampled, UploadSampleRate);

        using var multipart = new MultipartFormDataContent();
        multipart.Add(new StringContent(apiToken), "api_token");
        multipart.Add(new StringContent("apple_music,spotify"), "return");

        var fileContent = new ByteArrayContent(wavBytes);
        fileContent.Headers.ContentType = new MediaTypeHeaderValue("audio/wav");
        multipart.Add(fileContent, "file", "sample.wav");

        using var request = new HttpRequestMessage(HttpMethod.Post, _endpointUrl)
        {
            Content = multipart
        };

        var (statusCode, reasonPhrase, body) = await BgmHttpHelpers
            .SendAndReadBodyAsync(_httpClient, request, ProviderName, ct, apiToken)
            .ConfigureAwait(false);

        var code = (int)statusCode;
        if (code is < 200 or >= 300)
        {
            var isTransient = code is 429 or >= 500;
            var detail = string.IsNullOrWhiteSpace(body) ? reasonPhrase ?? "请求失败" : body;
            throw new BgmProviderException(
                ProviderName,
                isTransient,
                $"AudD 请求失败 (HTTP {code}): {BgmHttpHelpers.Redact(detail, apiToken)}");
        }

        return ParseResponse(body, sourceTrackLabel, apiToken);
    }

    private BgmTrackResult? ParseResponse(string body, string sourceTrackLabel, string apiToken)
    {
        if (string.IsNullOrWhiteSpace(body))
        {
            throw new BgmProviderException(ProviderName, isTransientOrRateLimited: true, "AudD 返回了空响应。");
        }

        try
        {
            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;
            var status = GetOptionalString(root, "status");

            if (string.Equals(status, "error", StringComparison.OrdinalIgnoreCase))
            {
                var errorMessage = "未知错误";
                var isTransient = false;
                if (root.TryGetProperty("error", out var errorObj) && errorObj.ValueKind == JsonValueKind.Object)
                {
                    errorMessage = GetOptionalString(errorObj, "error_message") ?? errorObj.GetRawText();
                    if (errorObj.TryGetProperty("error_code", out var errCodeProp) && errCodeProp.TryGetInt32(out var errCode))
                    {
                        isTransient = errCode is 429 or >= 500;
                    }
                }

                throw new BgmProviderException(
                    ProviderName,
                    isTransient,
                    $"AudD 识别失败: {BgmHttpHelpers.Redact(errorMessage, apiToken)}");
            }

            if (!root.TryGetProperty("result", out var result) || result.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            var title = GetOptionalString(result, "title");
            if (string.IsNullOrWhiteSpace(title))
            {
                return null;
            }

            var artist = GetOptionalString(result, "artist") ?? string.Empty;
            var album = GetOptionalString(result, "album");
            var coverArtUrl = ExtractCoverArtUrl(result);
            var externalUrl = GetOptionalString(result, "song_link")
                ?? ExtractSpotifyTrackUrl(result)
                ?? ExtractAppleMusicUrl(result);

            return new BgmTrackResult(
                Title: title,
                Artist: artist,
                Album: album,
                CoverArtUrl: coverArtUrl,
                ProviderLabel: ProviderName,
                SourceTrackLabel: sourceTrackLabel,
                ExternalUrl: externalUrl);
        }
        catch (JsonException ex)
        {
            throw new BgmProviderException(
                ProviderName,
                isTransientOrRateLimited: false,
                $"AudD 响应 JSON 解析失败: {BgmHttpHelpers.Redact(ex.Message, apiToken)}",
                ex);
        }
    }

    private static string? ExtractCoverArtUrl(JsonElement result)
    {
        if (result.TryGetProperty("spotify", out var spotify) &&
            spotify.ValueKind == JsonValueKind.Object &&
            spotify.TryGetProperty("album", out var spAlbum) &&
            spAlbum.ValueKind == JsonValueKind.Object &&
            spAlbum.TryGetProperty("images", out var images) &&
            images.ValueKind == JsonValueKind.Array &&
            images.GetArrayLength() > 0)
        {
            var url = GetOptionalString(images[0], "url");
            if (!string.IsNullOrWhiteSpace(url))
            {
                return url;
            }
        }

        if (result.TryGetProperty("apple_music", out var apple) &&
            apple.ValueKind == JsonValueKind.Object &&
            apple.TryGetProperty("artwork", out var artwork) &&
            artwork.ValueKind == JsonValueKind.Object)
        {
            var url = GetOptionalString(artwork, "url");
            if (!string.IsNullOrWhiteSpace(url))
            {
                return url.Replace("{w}", "300", StringComparison.Ordinal)
                    .Replace("{h}", "300", StringComparison.Ordinal);
            }
        }

        return null;
    }

    private static string? ExtractSpotifyTrackUrl(JsonElement result)
    {
        if (result.TryGetProperty("spotify", out var spotify) &&
            spotify.ValueKind == JsonValueKind.Object &&
            spotify.TryGetProperty("external_urls", out var extUrls) &&
            extUrls.ValueKind == JsonValueKind.Object)
        {
            return GetOptionalString(extUrls, "spotify");
        }

        return null;
    }

    private static string? ExtractAppleMusicUrl(JsonElement result)
    {
        if (result.TryGetProperty("apple_music", out var apple) &&
            apple.ValueKind == JsonValueKind.Object)
        {
            return GetOptionalString(apple, "url");
        }

        return null;
    }

    private static string? GetOptionalString(JsonElement obj, string propName)
    {
        if (obj.TryGetProperty(propName, out var prop) && prop.ValueKind == JsonValueKind.String)
        {
            var value = prop.GetString()?.Trim();
            return string.IsNullOrEmpty(value) ? null : value;
        }

        return null;
    }
}
