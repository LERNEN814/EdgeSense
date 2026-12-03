using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using EdgeSense.Core.Config;

namespace EdgeSense.Core.Ai;

/// <summary>
/// Routes chat completions between the default local <c>llama-server</c> provider and an
/// optional cloud OpenAI-compatible provider, with pre-first-token fallback to local assets
/// and strict <see cref="AiMode.LocalOnly"/> isolation.
/// </summary>
public sealed class AiChatRouter : IAiChatProvider
{
    private readonly IAiChatProvider _localProvider;
    private readonly IAiChatProvider _cloudProvider;
    private readonly Func<EdgeSenseConfig> _getConfig;
    private readonly ConfigStore _configStore;
    private readonly Func<EdgeSenseConfig, bool> _isLocalReady;

    public AiChatRouter(
        IAiChatProvider localProvider,
        IAiChatProvider cloudProvider,
        Func<EdgeSenseConfig> getConfig,
        ConfigStore configStore,
        LocalLlmAssetManager assetManager)
        : this(
            localProvider,
            cloudProvider,
            getConfig,
            configStore,
            assetManager is null
                ? throw new ArgumentNullException(nameof(assetManager))
                : assetManager.AreLocalAssetsReady)
    {
    }

    public AiChatRouter(
        IAiChatProvider localProvider,
        IAiChatProvider cloudProvider,
        Func<EdgeSenseConfig> getConfig,
        ConfigStore configStore,
        Func<EdgeSenseConfig, bool> isLocalReady)
    {
        ArgumentNullException.ThrowIfNull(localProvider);
        ArgumentNullException.ThrowIfNull(cloudProvider);
        ArgumentNullException.ThrowIfNull(getConfig);
        ArgumentNullException.ThrowIfNull(configStore);
        ArgumentNullException.ThrowIfNull(isLocalReady);

        _localProvider = localProvider;
        _cloudProvider = cloudProvider;
        _getConfig = getConfig;
        _configStore = configStore;
        _isLocalReady = isLocalReady;
    }

    public static string FallbackNoticePrefix => "（云端请求失败，已自动切换本地模型）\n\n";

    public bool IsCloudPrimaryActive(EdgeSenseConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);

        return config.AiMode != AiMode.LocalOnly
            && config.CloudApiEnabled
            && !string.IsNullOrWhiteSpace(config.CloudBaseUrl)
            && !string.IsNullOrWhiteSpace(config.CloudModel)
            && !string.IsNullOrWhiteSpace(_configStore.UnprotectSecret(config.EncryptedCloudApiKey));
    }

    public async IAsyncEnumerable<string> StreamChatAsync(
        AiChatRequest request,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(request.Messages);

        var config = _getConfig() ?? throw new InvalidOperationException("无法读取 EdgeSense 配置。");

        if (config.AiMode == AiMode.LocalOnly || !IsCloudPrimaryActive(config))
        {
            await foreach (var chunk in _localProvider.StreamChatAsync(request, ct).ConfigureAwait(false))
            {
                yield return chunk;
            }

            yield break;
        }

        bool anyYielded = false;
        bool fallbackTriggered = false;
        IAsyncEnumerator<string>? cloudEnumerator = null;

        try
        {
            try
            {
                cloudEnumerator = _cloudProvider.StreamChatAsync(request, ct).GetAsyncEnumerator(ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                if (ShouldFallbackToLocal(config, anyYielded, ct))
                {
                    fallbackTriggered = true;
                }
                else
                {
                    ct.ThrowIfCancellationRequested();
                    ExceptionDispatchInfo.Capture(ex).Throw();
                }
            }

            if (cloudEnumerator is not null)
            {
                while (true)
                {
                    ct.ThrowIfCancellationRequested();

                    bool hasNext;
                    try
                    {
                        hasNext = await cloudEnumerator.MoveNextAsync().ConfigureAwait(false);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        if (ShouldFallbackToLocal(config, anyYielded, ct))
                        {
                            fallbackTriggered = true;
                            break;
                        }

                        ct.ThrowIfCancellationRequested();
                        ExceptionDispatchInfo.Capture(ex).Throw();
                        throw;
                    }

                    if (!hasNext)
                    {
                        break;
                    }

                    anyYielded = true;
                    yield return cloudEnumerator.Current;
                }
            }
        }
        finally
        {
            if (cloudEnumerator is not null)
            {
                await cloudEnumerator.DisposeAsync().ConfigureAwait(false);
            }
        }

        if (!fallbackTriggered)
        {
            yield break;
        }

        ct.ThrowIfCancellationRequested();
        yield return FallbackNoticePrefix;

        await foreach (var chunk in _localProvider.StreamChatAsync(request, ct).ConfigureAwait(false))
        {
            yield return chunk;
        }
    }

    private bool ShouldFallbackToLocal(EdgeSenseConfig config, bool anyYielded, CancellationToken ct) =>
        !anyYielded
        && !ct.IsCancellationRequested
        && config.FallbackToLocalOnCloudError
        && _isLocalReady(config);
}
