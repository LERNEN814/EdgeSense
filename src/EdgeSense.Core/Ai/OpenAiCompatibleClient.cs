using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using EdgeSense.Core.Config;

namespace EdgeSense.Core.Ai;

/// <summary>
/// Streams chat completions from an OpenAI-compatible <c>/chat/completions</c> SSE endpoint.
/// </summary>
public sealed partial class OpenAiCompatibleClient : IAiChatProvider
{
    private const string RedactedPlaceholder = "[REDACTED]";
    private static readonly MediaTypeWithQualityHeaderValue EventStreamAcceptHeader = new("text/event-stream");

    private readonly Func<EdgeSenseConfig> _getConfig;
    private readonly ConfigStore _configStore;
    private readonly HttpClient _httpClient;

    public OpenAiCompatibleClient(
        Func<EdgeSenseConfig> getConfig,
        ConfigStore configStore,
        HttpClient? httpClient = null)
    {
        ArgumentNullException.ThrowIfNull(getConfig);
        ArgumentNullException.ThrowIfNull(configStore);

        _getConfig = getConfig;
        _configStore = configStore;
        _httpClient = httpClient ?? new HttpClient { Timeout = TimeSpan.FromSeconds(120) };
    }

    public async IAsyncEnumerable<string> StreamChatAsync(
        AiChatRequest request,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(request.Messages);

        var config = _getConfig() ?? throw new InvalidOperationException("无法读取 EdgeSense 配置。");
        if (config.AiMode == AiMode.LocalOnly)
        {
            throw new InvalidOperationException(
                "当前为仅本地模式 (LocalOnly)，方案 A 本地模型推理需要 Phase 3 llama-server（或配置本地兼容端点并切换至 Hybrid 模式）。");
        }

        var apiKey = _configStore.UnprotectSecret(config.EncryptedCloudApiKey);
        if (string.IsNullOrWhiteSpace(config.CloudBaseUrl))
        {
            throw new InvalidOperationException("未配置云端 API Base URL（CloudBaseUrl）。");
        }

        if (string.IsNullOrWhiteSpace(apiKey))
        {
            throw new InvalidOperationException("未配置云端 API Key。");
        }

        if (string.IsNullOrWhiteSpace(config.CloudModel))
        {
            throw new InvalidOperationException("未配置云端模型名称（CloudModel）。");
        }

        var endpointUri = BuildCompletionsUri(config.CloudBaseUrl, apiKey);
        var payloadJson = BuildChatCompletionsJson(config.CloudModel.Trim(), request, config.CloudVisionEnabled);

        await foreach (var chunk in StreamChatCompletionsAsync(
            _httpClient,
            endpointUri,
            apiKey,
            payloadJson,
            providerLabel: "云端 AI",
            ct).ConfigureAwait(false))
        {
            yield return chunk;
        }
    }

    internal static string BuildChatCompletionsJson(
        string model,
        AiChatRequest request,
        bool includeImages)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(model);
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(request.Messages);

        var messages = new List<object>();
        if (!string.IsNullOrWhiteSpace(request.SystemPrompt))
        {
            messages.Add(new { role = "system", content = request.SystemPrompt });
        }

        foreach (var message in request.Messages)
        {
            var text = message.Text ?? string.Empty;
            if (includeImages && message.ImagePngBytes is { Length: > 0 } pngBytes)
            {
                var dataUrl = $"data:image/png;base64,{Convert.ToBase64String(pngBytes)}";
                object[] parts =
                [
                    new { type = "text", text },
                    new { type = "image_url", image_url = new { url = dataUrl } }
                ];
                messages.Add(new { role = message.Role, content = parts });
            }
            else
            {
                messages.Add(new { role = message.Role, content = text });
            }
        }

        var payload = new
        {
            model = model.Trim(),
            temperature = request.Temperature,
            stream = true,
            messages
        };

        return JsonSerializer.Serialize(payload);
    }

    internal static async IAsyncEnumerable<string> StreamChatCompletionsAsync(
        HttpClient httpClient,
        Uri endpointUri,
        string apiKey,
        string payloadJson,
        string providerLabel,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(httpClient);
        ArgumentNullException.ThrowIfNull(endpointUri);
        ArgumentNullException.ThrowIfNull(payloadJson);

        using var httpRequest = new HttpRequestMessage(HttpMethod.Post, endpointUri);
        if (!string.IsNullOrEmpty(apiKey))
        {
            httpRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
        }

        httpRequest.Headers.Accept.Add(EventStreamAcceptHeader);
        httpRequest.Content = new StringContent(payloadJson, Encoding.UTF8, "application/json");

        using var response = await SendRequestAsync(httpClient, httpRequest, apiKey, providerLabel, ct).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            var errorBody = await SafeReadBodyAsync(response, apiKey, ct).ConfigureAwait(false);
            var detail = string.IsNullOrWhiteSpace(errorBody) ? response.ReasonPhrase ?? "请求失败" : errorBody;
            throw new InvalidOperationException(
                $"{providerLabel} 请求失败 ({(int)response.StatusCode}): {RedactSecrets(detail, apiKey)}");
        }

        var mediaType = response.Content.Headers.ContentType?.MediaType;
        if (string.Equals(mediaType, "application/json", StringComparison.OrdinalIgnoreCase))
        {
            var body = await SafeReadBodyAsync(response, apiKey, ct).ConfigureAwait(false);
            var content = ParseNonStreamingJson(body, apiKey, providerLabel);
            if (!string.IsNullOrEmpty(content))
            {
                yield return content;
            }

            yield break;
        }

        await using var stream = await OpenResponseStreamAsync(response, apiKey, providerLabel, ct).ConfigureAwait(false);
        using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: false);

        while (true)
        {
            var line = await ReadNextLineAsync(reader, apiKey, providerLabel, ct).ConfigureAwait(false);
            if (line is null)
            {
                break;
            }

            if (string.IsNullOrWhiteSpace(line) || line.StartsWith(':'))
            {
                continue;
            }

            if (!line.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var data = line.AsSpan(5).Trim().ToString();
            if (string.IsNullOrEmpty(data))
            {
                continue;
            }

            var (isDone, chunk) = ParseSsePayload(data, apiKey, providerLabel);
            if (isDone)
            {
                yield break;
            }

            if (!string.IsNullOrEmpty(chunk))
            {
                yield return chunk;
            }
        }
    }

    internal static string RedactSecrets(string? text, params string?[] secrets)
    {
        if (string.IsNullOrEmpty(text))
        {
            return string.Empty;
        }

        var redacted = text;
        foreach (var secret in secrets)
        {
            if (string.IsNullOrEmpty(secret))
            {
                continue;
            }

            redacted = redacted.Replace(secret, RedactedPlaceholder, StringComparison.Ordinal);
            var escaped = Uri.EscapeDataString(secret);
            if (!string.Equals(escaped, secret, StringComparison.Ordinal))
            {
                redacted = redacted.Replace(escaped, RedactedPlaceholder, StringComparison.Ordinal);
            }
        }

        redacted = BearerTokenRegex().Replace(redacted, $"Bearer {RedactedPlaceholder}");
        redacted = QuerySecretRegex().Replace(redacted, $"$1{RedactedPlaceholder}");
        return redacted;
    }

    private static Uri BuildCompletionsUri(string baseUrl, string apiKey)
    {
        var trimmed = baseUrl.Trim();
        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var baseUri) ||
            (baseUri.Scheme != Uri.UriSchemeHttp && baseUri.Scheme != Uri.UriSchemeHttps))
        {
            throw new InvalidOperationException($"云端 API Base URL 无效: {RedactSecrets(trimmed, apiKey)}");
        }

        var path = baseUri.AbsolutePath.TrimEnd('/');
        string normalizedPath;
        if (path.EndsWith("/chat/completions", StringComparison.OrdinalIgnoreCase))
        {
            normalizedPath = path;
        }
        else if (path.EndsWith("/v1", StringComparison.OrdinalIgnoreCase))
        {
            normalizedPath = $"{path}/chat/completions";
        }
        else if (string.IsNullOrEmpty(path))
        {
            normalizedPath = "/v1/chat/completions";
        }
        else
        {
            normalizedPath = $"{path}/chat/completions";
        }

        var builder = new UriBuilder(baseUri) { Path = normalizedPath };
        return builder.Uri;
    }

    private static async Task<HttpResponseMessage> SendRequestAsync(
        HttpClient httpClient,
        HttpRequestMessage httpRequest,
        string apiKey,
        string providerLabel,
        CancellationToken ct)
    {
        try
        {
            return await httpClient.SendAsync(httpRequest, HttpCompletionOption.ResponseHeadersRead, ct)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException ex)
        {
            throw new InvalidOperationException($"{providerLabel} 请求超时: {RedactSecrets(ex.Message, apiKey)}");
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException($"{providerLabel} 网络请求失败: {RedactSecrets(ex.Message, apiKey)}");
        }
    }

    private static async Task<Stream> OpenResponseStreamAsync(
        HttpResponseMessage response,
        string apiKey,
        string providerLabel,
        CancellationToken ct)
    {
        try
        {
            return await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException($"读取{providerLabel}响应流失败: {RedactSecrets(ex.Message, apiKey)}");
        }
    }

    private static async Task<string?> ReadNextLineAsync(
        StreamReader reader,
        string apiKey,
        string providerLabel,
        CancellationToken ct)
    {
        try
        {
            return await reader.ReadLineAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException ex)
        {
            throw new InvalidOperationException($"{providerLabel} 流式读取超时: {RedactSecrets(ex.Message, apiKey)}");
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException($"读取{providerLabel}响应流失败: {RedactSecrets(ex.Message, apiKey)}");
        }
    }

    private static async Task<string> SafeReadBodyAsync(
        HttpResponseMessage response,
        string apiKey,
        CancellationToken ct)
    {
        try
        {
            return await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            return RedactSecrets(ex.Message, apiKey);
        }
    }

    private static (bool IsDone, string? Chunk) ParseSsePayload(string data, string apiKey, string providerLabel)
    {
        if (string.Equals(data, "[DONE]", StringComparison.Ordinal))
        {
            return (true, null);
        }

        try
        {
            using var doc = JsonDocument.Parse(data);
            var root = doc.RootElement;
            ThrowIfErrorElement(root, apiKey, providerLabel);
            return (false, ExtractChoiceText(root));
        }
        catch (JsonException ex)
        {
            throw new InvalidOperationException($"{providerLabel} 响应 JSON 解析失败: {RedactSecrets(ex.Message, apiKey)}");
        }
    }

    private static string? ParseNonStreamingJson(string body, string apiKey, string providerLabel)
    {
        if (string.IsNullOrWhiteSpace(body))
        {
            return null;
        }

        try
        {
            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;
            ThrowIfErrorElement(root, apiKey, providerLabel);
            return ExtractChoiceText(root);
        }
        catch (JsonException ex)
        {
            throw new InvalidOperationException($"{providerLabel} 响应 JSON 解析失败: {RedactSecrets(ex.Message, apiKey)}");
        }
    }

    private static void ThrowIfErrorElement(JsonElement root, string apiKey, string providerLabel)
    {
        if (!root.TryGetProperty("error", out var errorProp) ||
            errorProp.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
        {
            return;
        }

        string? errorMessage = errorProp.ValueKind switch
        {
            JsonValueKind.String => errorProp.GetString(),
            JsonValueKind.Object when errorProp.TryGetProperty("message", out var msgProp) &&
                                      msgProp.ValueKind == JsonValueKind.String => msgProp.GetString(),
            _ => errorProp.GetRawText()
        };

        throw new InvalidOperationException(
            $"{providerLabel} 返回错误: {RedactSecrets(errorMessage ?? "未知错误", apiKey)}");
    }

    private static string? ExtractChoiceText(JsonElement root)
    {
        if (!root.TryGetProperty("choices", out var choices) ||
            choices.ValueKind != JsonValueKind.Array ||
            choices.GetArrayLength() == 0)
        {
            return null;
        }

        var firstChoice = choices[0];
        if (TryGetContentText(firstChoice, "delta", out var deltaText))
        {
            return deltaText;
        }

        if (TryGetContentText(firstChoice, "message", out var messageText))
        {
            return messageText;
        }

        return null;
    }

    private static bool TryGetContentText(JsonElement choice, string containerProperty, out string? text)
    {
        text = null;
        if (choice.TryGetProperty(containerProperty, out var container) &&
            container.ValueKind == JsonValueKind.Object &&
            container.TryGetProperty("content", out var content) &&
            content.ValueKind == JsonValueKind.String)
        {
            text = content.GetString();
            return true;
        }

        return false;
    }

    [GeneratedRegex(@"Bearer\s+\S+", RegexOptions.IgnoreCase)]
    private static partial Regex BearerTokenRegex();

    [GeneratedRegex(@"([?&](?:api_key|apikey|key|token|access_token|secret)=)[^&\s""']+", RegexOptions.IgnoreCase)]
    private static partial Regex QuerySecretRegex();
}
