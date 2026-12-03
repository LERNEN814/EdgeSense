using System.Net;
using EdgeSense.Core.Ai;

namespace EdgeSense.Core.Audio;

public sealed record BgmAudioClip(
    float[] InterleavedSamples,
    int SampleRate,
    int Channels);

public sealed record BgmTrackResult(
    string Title,
    string Artist,
    string? Album,
    string? CoverArtUrl,
    string ProviderLabel,
    string SourceTrackLabel,
    string? ExternalUrl);

public sealed record BgmRecognitionOutcome(
    bool IsMatch,
    BgmTrackResult? Track,
    string StatusMessage,
    bool NeedsFallbackKeyConfiguration,
    IReadOnlyList<string> Attempts);

public enum BgmRecognitionStage
{
    SeparatingVocals,
    QueryingPrimary,
    RetryingOriginalMix,
    QueryingFallback
}

public sealed record BgmRecognitionProgress(
    BgmRecognitionStage Stage,
    string Message);

/// <summary>
/// Distinguishes provider failures (HTTP errors, timeouts, missing credentials)
/// from clean "no match" results while keeping secrets redacted.
/// </summary>
public sealed class BgmProviderException : Exception
{
    public string ProviderName { get; }
    public bool IsTransientOrRateLimited { get; }

    public BgmProviderException(
        string providerName,
        bool isTransientOrRateLimited,
        string message,
        Exception? innerException = null)
        : base(message, innerException)
    {
        ProviderName = providerName;
        IsTransientOrRateLimited = isTransientOrRateLimited;
    }
}

internal static class BgmHttpHelpers
{
    public static string Redact(string? text, params string?[] secrets) =>
        OpenAiCompatibleClient.RedactSecrets(text, secrets);

    public static async Task<(HttpStatusCode StatusCode, string? ReasonPhrase, string Body)> SendAndReadBodyAsync(
        HttpClient httpClient,
        HttpRequestMessage request,
        string providerName,
        CancellationToken ct,
        params string?[] secrets)
    {
        HttpResponseMessage response;
        try
        {
            response = await httpClient.SendAsync(request, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException ex)
        {
            throw new BgmProviderException(
                providerName,
                isTransientOrRateLimited: true,
                $"{providerName} 请求超时: {Redact(ex.Message, secrets)}",
                ex);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException)
        {
            throw new BgmProviderException(
                providerName,
                isTransientOrRateLimited: true,
                $"{providerName} 网络请求失败: {Redact(ex.Message, secrets)}",
                ex);
        }

        using (response)
        {
            string body;
            try
            {
                body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                throw new BgmProviderException(
                    providerName,
                    isTransientOrRateLimited: true,
                    $"读取 {providerName} 响应失败: {Redact(ex.Message, secrets)}",
                    ex);
            }

            return (response.StatusCode, response.ReasonPhrase, body);
        }
    }
}
