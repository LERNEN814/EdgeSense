using System.Globalization;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using EdgeSense.Core.Config;

namespace EdgeSense.Core.Audio;

/// <summary>
/// Fallback BGM recognizer powered by the ACRCloud Identify v1 HMAC-SHA1 API.
/// </summary>
public sealed class AcrCloudRecognizer : IBgmFingerprintRecognizer
{
    private const int UploadSampleRate = 16000;
    private const string IdentifyPath = "/v1/identify";

    private static readonly HttpClient SharedHttpClient = new()
    {
        Timeout = TimeSpan.FromSeconds(25)
    };

    private readonly Func<EdgeSenseConfig> _getConfig;
    private readonly ConfigStore _configStore;
    private readonly HttpClient _httpClient;
    private readonly Func<long> _utcUnixSecondsProvider;

    public string ProviderName => "ACRCloud";

    public AcrCloudRecognizer(
        Func<EdgeSenseConfig> getConfig,
        ConfigStore configStore,
        HttpClient? httpClient = null,
        Func<long>? utcUnixSecondsProvider = null)
    {
        ArgumentNullException.ThrowIfNull(getConfig);
        ArgumentNullException.ThrowIfNull(configStore);

        _getConfig = getConfig;
        _configStore = configStore;
        _httpClient = httpClient ?? SharedHttpClient;
        _utcUnixSecondsProvider = utcUnixSecondsProvider ?? (() => DateTimeOffset.UtcNow.ToUnixTimeSeconds());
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
        var hostRaw = config.BgmAcrHost?.Trim() ?? string.Empty;
        var accessKey = config.BgmAcrAccessKey?.Trim() ?? string.Empty;
        var accessSecret = _configStore.UnprotectSecret(config.EncryptedBgmApiKey).Trim();

        if (string.IsNullOrWhiteSpace(hostRaw) ||
            string.IsNullOrWhiteSpace(accessKey) ||
            string.IsNullOrWhiteSpace(accessSecret))
        {
            throw new BgmProviderException(
                ProviderName,
                isTransientOrRateLimited: false,
                "ACRCloud 凭据未配置完整（需 Host、Access Key 与 Access Secret）。");
        }

        var endpointUri = BuildIdentifyUri(hostRaw, accessKey, accessSecret);

        var mono = AudioResampler.DownmixStereoToMono(clip.InterleavedSamples, clip.Channels);
        var resampled = AudioResampler.ResampleLinear(mono, clip.SampleRate, UploadSampleRate);
        var wavBytes = AudioResampler.EncodeWav16BitPcm(resampled, UploadSampleRate);

        var timestamp = _utcUnixSecondsProvider().ToString(CultureInfo.InvariantCulture);
        var signature = ComputeSignature(accessKey, accessSecret, timestamp);

        using var multipart = new MultipartFormDataContent();
        var sampleContent = new ByteArrayContent(wavBytes);
        sampleContent.Headers.ContentType = new MediaTypeHeaderValue("audio/wav");
        multipart.Add(sampleContent, "sample", "sample.wav");
        multipart.Add(new StringContent(accessKey), "access_key");
        multipart.Add(new StringContent("audio"), "data_type");
        multipart.Add(new StringContent("1"), "signature_version");
        multipart.Add(new StringContent(signature), "signature");
        multipart.Add(new StringContent(wavBytes.Length.ToString(CultureInfo.InvariantCulture)), "sample_bytes");
        multipart.Add(new StringContent(timestamp), "timestamp");

        using var request = new HttpRequestMessage(HttpMethod.Post, endpointUri)
        {
            Content = multipart
        };

        var (statusCode, reasonPhrase, body) = await BgmHttpHelpers
            .SendAndReadBodyAsync(_httpClient, request, ProviderName, ct, accessKey, accessSecret, signature)
            .ConfigureAwait(false);

        var httpCode = (int)statusCode;
        if (httpCode is < 200 or >= 300)
        {
            var isTransient = httpCode is 429 or >= 500;
            var detail = string.IsNullOrWhiteSpace(body) ? reasonPhrase ?? "请求失败" : body;
            throw new BgmProviderException(
                ProviderName,
                isTransient,
                $"ACRCloud 请求失败 (HTTP {httpCode}): {BgmHttpHelpers.Redact(detail, accessKey, accessSecret, signature)}");
        }

        return ParseResponse(body, sourceTrackLabel, accessKey, accessSecret, signature);
    }

    internal static string ComputeSignature(string accessKey, string accessSecret, string timestamp)
    {
        var stringToSign = $"POST\n{IdentifyPath}\n{accessKey}\naudio\n1\n{timestamp}";
        using var hmac = new HMACSHA1(Encoding.UTF8.GetBytes(accessSecret));
        var hash = hmac.ComputeHash(Encoding.UTF8.GetBytes(stringToSign));
        return Convert.ToBase64String(hash);
    }

    private Uri BuildIdentifyUri(string hostRaw, string accessKey, string accessSecret)
    {
        if (hostRaw.Any(char.IsWhiteSpace))
        {
            throw new BgmProviderException(
                ProviderName,
                isTransientOrRateLimited: false,
                $"ACRCloud Host 地址包含非法空白字符: {BgmHttpHelpers.Redact(hostRaw, accessKey, accessSecret)}");
        }

        var normalized = hostRaw.Contains("://", StringComparison.Ordinal)
            ? hostRaw
            : $"https://{hostRaw}";

        if (!Uri.TryCreate(normalized, UriKind.Absolute, out var parsed) ||
            (parsed.Scheme != Uri.UriSchemeHttp && parsed.Scheme != Uri.UriSchemeHttps) ||
            string.IsNullOrWhiteSpace(parsed.Host))
        {
            throw new BgmProviderException(
                ProviderName,
                isTransientOrRateLimited: false,
                $"ACRCloud Host 地址无效: {BgmHttpHelpers.Redact(hostRaw, accessKey, accessSecret)}");
        }

        var builder = new UriBuilder(parsed)
        {
            Path = IdentifyPath,
            Query = string.Empty,
            Fragment = string.Empty
        };
        return builder.Uri;
    }

    private BgmTrackResult? ParseResponse(
        string body,
        string sourceTrackLabel,
        string accessKey,
        string accessSecret,
        string signature)
    {
        if (string.IsNullOrWhiteSpace(body))
        {
            throw new BgmProviderException(ProviderName, isTransientOrRateLimited: true, "ACRCloud 返回了空响应。");
        }

        try
        {
            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;

            if (!root.TryGetProperty("status", out var status) || status.ValueKind != JsonValueKind.Object)
            {
                throw new BgmProviderException(
                    ProviderName,
                    isTransientOrRateLimited: false,
                    "ACRCloud 响应缺少 status 字段。");
            }

            var statusCode = status.TryGetProperty("code", out var codeProp) && codeProp.TryGetInt32(out var parsedCode)
                ? parsedCode
                : -1;

            if (statusCode == 1001)
            {
                return null;
            }

            if (statusCode != 0)
            {
                var msg = GetOptionalString(status, "msg") ?? "未知错误";
                var isTransient = statusCode is 2000 or 2002 or 2004 or 3000 or 3003 or 3015;
                throw new BgmProviderException(
                    ProviderName,
                    isTransient,
                    $"ACRCloud 识别失败 (code={statusCode}): {BgmHttpHelpers.Redact(msg, accessKey, accessSecret, signature)}");
            }

            if (!root.TryGetProperty("metadata", out var metadata) ||
                metadata.ValueKind != JsonValueKind.Object ||
                !metadata.TryGetProperty("music", out var music) ||
                music.ValueKind != JsonValueKind.Array ||
                music.GetArrayLength() == 0)
            {
                return null;
            }

            var track = music[0];
            var title = GetOptionalString(track, "title");
            if (string.IsNullOrWhiteSpace(title))
            {
                return null;
            }

            var artist = ExtractArtists(track);
            var album = track.TryGetProperty("album", out var albumObj) && albumObj.ValueKind == JsonValueKind.Object
                ? GetOptionalString(albumObj, "name")
                : null;
            var externalUrl = ExtractSpotifyTrackUrl(track);

            return new BgmTrackResult(
                Title: title,
                Artist: artist,
                Album: album,
                CoverArtUrl: null,
                ProviderLabel: ProviderName,
                SourceTrackLabel: sourceTrackLabel,
                ExternalUrl: externalUrl);
        }
        catch (JsonException ex)
        {
            throw new BgmProviderException(
                ProviderName,
                isTransientOrRateLimited: false,
                $"ACRCloud 响应 JSON 解析失败: {BgmHttpHelpers.Redact(ex.Message, accessKey, accessSecret, signature)}",
                ex);
        }
    }

    private static string ExtractArtists(JsonElement track)
    {
        if (!track.TryGetProperty("artists", out var artists) || artists.ValueKind != JsonValueKind.Array)
        {
            return string.Empty;
        }

        var names = new List<string>();
        foreach (var artist in artists.EnumerateArray())
        {
            if (artist.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            var name = GetOptionalString(artist, "name");
            if (!string.IsNullOrWhiteSpace(name))
            {
                names.Add(name);
            }
        }

        return string.Join(" / ", names);
    }

    private static string? ExtractSpotifyTrackUrl(JsonElement track)
    {
        if (track.TryGetProperty("external_metadata", out var extMeta) &&
            extMeta.ValueKind == JsonValueKind.Object &&
            extMeta.TryGetProperty("spotify", out var spotify) &&
            spotify.ValueKind == JsonValueKind.Object &&
            spotify.TryGetProperty("track", out var spTrack) &&
            spTrack.ValueKind == JsonValueKind.Object)
        {
            var trackId = GetOptionalString(spTrack, "id");
            if (!string.IsNullOrWhiteSpace(trackId))
            {
                return $"https://open.spotify.com/track/{Uri.EscapeDataString(trackId)}";
            }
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
