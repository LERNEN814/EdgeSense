using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace EdgeSense.Core.Audio;

/// <summary>
/// Recognizes audio clips using the Shazam Discovery v5 acoustic fingerprint endpoint.
/// </summary>
public sealed class ShazamRecognizer : IBgmFingerprintRecognizer
{
    public const string DefaultBaseEndpoint = "https://amp.shazam.com/discovery/v5/en/US/iphone/-/tag";
    private const string DefaultUserAgent = "Dalvik/2.1.0 (Linux; U; Android 13; Pixel 7 Build/TQ3A.230901.001)";

    private static readonly HttpClient SharedHttpClient = new()
    {
        Timeout = TimeSpan.FromSeconds(15)
    };

    private readonly HttpClient _httpClient;
    private readonly string _baseEndpoint;

    public string ProviderName => "Shazam";

    public ShazamRecognizer(HttpClient? httpClient = null, string? baseEndpoint = null)
    {
        _httpClient = httpClient ?? SharedHttpClient;
        _baseEndpoint = string.IsNullOrWhiteSpace(baseEndpoint)
            ? DefaultBaseEndpoint
            : baseEndpoint.Trim().TrimEnd('/');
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

        var signature = ShazamSignatureGenerator.Generate(
            clip.InterleavedSamples,
            clip.SampleRate,
            clip.Channels);

        var uuid1 = Guid.NewGuid().ToString("D").ToUpperInvariant();
        var uuid2 = Guid.NewGuid().ToString("D").ToUpperInvariant();
        var requestUrl =
            $"{_baseEndpoint}/{uuid1}/{uuid2}?sync=true&webv3=true&sampling=true&connected=&shazamapiversion=v3&sharehub=true&hubv5minorversion=v5.1&hidelb=true&video=v3";

        var payloadJson = JsonSerializer.Serialize(new
        {
            signature = new
            {
                uri = signature.Uri,
                samplems = signature.SampleMs
            },
            timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            timezone = "America/New_York",
            geolocation = new
            {
                altitude = 300.0,
                latitude = 45.0,
                longitude = 2.0
            }
        });

        using var request = new HttpRequestMessage(HttpMethod.Post, requestUrl)
        {
            Content = new StringContent(payloadJson, Encoding.UTF8, "application/json")
        };
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        request.Headers.AcceptLanguage.ParseAdd("en-US,en;q=0.9");
        request.Headers.TryAddWithoutValidation("User-Agent", DefaultUserAgent);

        var (statusCode, reasonPhrase, body) = await BgmHttpHelpers
            .SendAndReadBodyAsync(_httpClient, request, ProviderName, ct)
            .ConfigureAwait(false);

        var code = (int)statusCode;
        if (code is < 200 or >= 300)
        {
            var isTransient = code is 403 or 408 or 429 or >= 500;
            var detail = string.IsNullOrWhiteSpace(body) ? reasonPhrase ?? "请求失败" : body;
            throw new BgmProviderException(
                ProviderName,
                isTransient,
                $"Shazam 接口返回 HTTP {code}: {TruncateDetail(detail)}");
        }

        return ParseResponse(body, sourceTrackLabel);
    }

    private BgmTrackResult? ParseResponse(string body, string sourceTrackLabel)
    {
        if (string.IsNullOrWhiteSpace(body))
        {
            throw new BgmProviderException(ProviderName, isTransientOrRateLimited: true, "Shazam 返回了空响应。");
        }

        try
        {
            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;
            if (!root.TryGetProperty("track", out var track) || track.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            var title = GetOptionalString(track, "title");
            if (string.IsNullOrWhiteSpace(title))
            {
                return null;
            }

            var artist = GetOptionalString(track, "subtitle") ?? string.Empty;
            var coverArtUrl = TryGetNestedString(track, "images", "coverarthq")
                ?? TryGetNestedString(track, "images", "coverart");
            var externalUrl = TryGetNestedString(track, "share", "href")
                ?? GetOptionalString(track, "url");
            var album = ExtractAlbumFromSections(track);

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
                $"Shazam 响应 JSON 解析失败: {ex.Message}",
                ex);
        }
    }

    private static string? ExtractAlbumFromSections(JsonElement track)
    {
        if (!track.TryGetProperty("sections", out var sections) || sections.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        foreach (var section in sections.EnumerateArray())
        {
            if (section.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            var sectionType = GetOptionalString(section, "type");
            if (!string.Equals(sectionType, "METADATA", StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(sectionType, "SONG", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (!section.TryGetProperty("metadata", out var metadata) || metadata.ValueKind != JsonValueKind.Array)
            {
                continue;
            }

            foreach (var item in metadata.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }

                var metaTitle = GetOptionalString(item, "title");
                if (string.Equals(metaTitle, "Album", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(metaTitle, "专辑", StringComparison.OrdinalIgnoreCase))
                {
                    var text = GetOptionalString(item, "text");
                    if (!string.IsNullOrWhiteSpace(text))
                    {
                        return text;
                    }
                }
            }
        }

        return null;
    }

    private static string? TryGetNestedString(JsonElement obj, string childName, string propName)
    {
        if (obj.TryGetProperty(childName, out var child) && child.ValueKind == JsonValueKind.Object)
        {
            return GetOptionalString(child, propName);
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

    private static string TruncateDetail(string text)
    {
        var trimmed = text.Trim();
        return trimmed.Length <= 200 ? trimmed : trimmed[..200];
    }
}
