using System.Runtime.CompilerServices;
using EdgeSense.Core.Config;

namespace EdgeSense.Core.Ai;

/// <summary>
/// Streams chat completions from the local <c>llama-server</c> OpenAI-compatible SSE endpoint
/// while holding an active <see cref="LlamaServerLease"/> across the entire stream lifetime.
/// </summary>
public sealed class LocalLlamaChatClient : IAiChatProvider
{
    private static readonly HttpClient SharedHttpClient = new()
    {
        Timeout = TimeSpan.FromSeconds(300)
    };

    private readonly LlamaServerManager _serverManager;
    private readonly Func<EdgeSenseConfig> _getConfig;
    private readonly HttpClient _httpClient;

    public LocalLlamaChatClient(
        LlamaServerManager serverManager,
        Func<EdgeSenseConfig> getConfig,
        HttpClient? httpClient = null)
    {
        ArgumentNullException.ThrowIfNull(serverManager);
        ArgumentNullException.ThrowIfNull(getConfig);

        _serverManager = serverManager;
        _getConfig = getConfig;
        _httpClient = httpClient ?? SharedHttpClient;
    }

    public async IAsyncEnumerable<string> StreamChatAsync(
        AiChatRequest request,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(request.Messages);

        var config = _getConfig() ?? throw new InvalidOperationException("无法读取 EdgeSense 配置。");

        await using var lease = await _serverManager.AcquireLeaseAsync(ct).ConfigureAwait(false);

        var modelName = string.IsNullOrWhiteSpace(lease.ModelPath)
            ? "local-gguf"
            : Path.GetFileName(lease.ModelPath);
        if (string.IsNullOrWhiteSpace(modelName))
        {
            modelName = "local-gguf";
        }

        var includeImages = lease.HasVisionProjector && config.LocalVisionEnabled;
        var payloadJson = OpenAiCompatibleClient.BuildChatCompletionsJson(modelName, request, includeImages);
        var endpointUri = new Uri(lease.BaseUri, "/v1/chat/completions");

        await foreach (var chunk in OpenAiCompatibleClient.StreamChatCompletionsAsync(
            _httpClient,
            endpointUri,
            lease.ApiKey,
            payloadJson,
            providerLabel: "本地 AI",
            ct).ConfigureAwait(false))
        {
            yield return chunk;
        }
    }
}
