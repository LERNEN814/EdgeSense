using System.Runtime.CompilerServices;
using EdgeSense.Core.Ai;
using EdgeSense.Core.Config;
using EdgeSense.Core.Paths;
using Xunit;

namespace EdgeSense.Core.Tests;

public sealed class AiChatRouterTests : IDisposable
{
    private readonly List<string> _tempRoots = new();

    private (EdgeSenseConfig Config, ConfigStore Store, EdgeSensePaths Paths) CreateTestConfig(
        Action<EdgeSenseConfig, ConfigStore>? configure = null)
    {
        var root = Path.Combine(@"E:\Project\temp-builds", "router-test-" + Guid.NewGuid().ToString("N"));
        _tempRoots.Add(root);
        var paths = new EdgeSensePaths(root);
        var store = new ConfigStore(paths);
        var config = new EdgeSenseConfig();
        configure?.Invoke(config, store);
        return (config, store, paths);
    }

    public void Dispose()
    {
        foreach (var root in _tempRoots)
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    [Fact]
    public async Task DefaultConfig_CloudDisabled_RoutesToLocalProvider_EvenWhenCredentialsExist()
    {
        var (config, store, _) = CreateTestConfig((cfg, st) =>
        {
            cfg.AiMode = AiMode.Hybrid;
            cfg.CloudApiEnabled = false;
            cfg.CloudBaseUrl = "https://api.example.com/v1";
            cfg.CloudModel = "gpt-4o-mini";
            cfg.EncryptedCloudApiKey = st.ProtectSecret("sk-cloud-secret");
        });

        var local = new StubAiChatProvider(["本地", "回复"]);
        var cloud = new StubAiChatProvider(["云端回复"]);
        var router = new AiChatRouter(local, cloud, () => config, store, _ => true);

        Assert.False(router.IsCloudPrimaryActive(config));

        var chunks = await CollectChunksAsync(router, CreateSampleRequest());

        Assert.Equal("本地回复", string.Concat(chunks));
        Assert.Equal(1, local.CallCount);
        Assert.Equal(0, cloud.CallCount);
    }

    [Fact]
    public async Task CloudEnabled_AndConfigured_RoutesToCloudPrimary()
    {
        var (config, store, _) = CreateTestConfig((cfg, st) =>
        {
            cfg.AiMode = AiMode.Hybrid;
            cfg.CloudApiEnabled = true;
            cfg.CloudBaseUrl = "https://api.example.com/v1";
            cfg.CloudModel = "gpt-4o-mini";
            cfg.EncryptedCloudApiKey = st.ProtectSecret("sk-cloud-secret");
        });

        var local = new StubAiChatProvider(["本地回复"]);
        var cloud = new StubAiChatProvider(["云端", "流式", "回复"]);
        var router = new AiChatRouter(local, cloud, () => config, store, _ => true);

        Assert.True(router.IsCloudPrimaryActive(config));

        var chunks = await CollectChunksAsync(router, CreateSampleRequest());

        Assert.Equal("云端流式回复", string.Concat(chunks));
        Assert.Equal(1, cloud.CallCount);
        Assert.Equal(0, local.CallCount);
    }

    [Fact]
    public async Task CloudFailsBeforeFirstToken_FallsBackToLocalWithNotice_WhenAssetsReady()
    {
        var (config, store, _) = CreateTestConfig((cfg, st) =>
        {
            cfg.AiMode = AiMode.Hybrid;
            cfg.CloudApiEnabled = true;
            cfg.FallbackToLocalOnCloudError = true;
            cfg.CloudBaseUrl = "https://api.example.com/v1";
            cfg.CloudModel = "gpt-4o-mini";
            cfg.EncryptedCloudApiKey = st.ProtectSecret("sk-cloud-secret");
        });

        var local = new StubAiChatProvider(["本地", "兜底"]);
        var cloud = new StubAiChatProvider(
            chunks: Array.Empty<string>(),
            exceptionToThrow: new HttpRequestException("503 Service Unavailable"));
        var router = new AiChatRouter(local, cloud, () => config, store, _ => true);

        var chunks = await CollectChunksAsync(router, CreateSampleRequest());

        Assert.Equal(AiChatRouter.FallbackNoticePrefix + "本地兜底", string.Concat(chunks));
        Assert.Equal(AiChatRouter.FallbackNoticePrefix, chunks[0]);
        Assert.Equal(1, cloud.CallCount);
        Assert.Equal(1, local.CallCount);
    }

    [Fact]
    public async Task CloudFailsAfterFirstTokenYielded_DoesNotFallback_AndRethrows()
    {
        var (config, store, _) = CreateTestConfig((cfg, st) =>
        {
            cfg.AiMode = AiMode.Hybrid;
            cfg.CloudApiEnabled = true;
            cfg.FallbackToLocalOnCloudError = true;
            cfg.CloudBaseUrl = "https://api.example.com/v1";
            cfg.CloudModel = "gpt-4o-mini";
            cfg.EncryptedCloudApiKey = st.ProtectSecret("sk-cloud-secret");
        });

        var local = new StubAiChatProvider(["不应被调用"]);
        var cloud = new StubAiChatProvider(
            chunks: ["已输出片段"],
            exceptionToThrow: new HttpRequestException("Mid-stream connection reset"));
        var router = new AiChatRouter(local, cloud, () => config, store, _ => true);

        var yieldedBeforeError = new List<string>();
        var ex = await Assert.ThrowsAsync<HttpRequestException>(async () =>
        {
            await foreach (var chunk in router.StreamChatAsync(CreateSampleRequest()))
            {
                yieldedBeforeError.Add(chunk);
            }
        });

        Assert.Contains("Mid-stream connection reset", ex.Message);
        Assert.Equal(["已输出片段"], yieldedBeforeError);
        Assert.Equal(1, cloud.CallCount);
        Assert.Equal(0, local.CallCount);
    }

    [Fact]
    public async Task LocalOnlyMode_AlwaysUsesLocalProvider_EvenWhenCloudEnabledWithCredentials()
    {
        var (config, store, _) = CreateTestConfig((cfg, st) =>
        {
            cfg.AiMode = AiMode.LocalOnly;
            cfg.CloudApiEnabled = true;
            cfg.CloudBaseUrl = "https://api.example.com/v1";
            cfg.CloudModel = "gpt-4o-mini";
            cfg.EncryptedCloudApiKey = st.ProtectSecret("sk-cloud-secret");
        });

        var local = new StubAiChatProvider(["仅本地", "输出"]);
        var cloud = new StubAiChatProvider(["云端不应被调用"]);
        var router = new AiChatRouter(local, cloud, () => config, store, _ => true);

        Assert.False(router.IsCloudPrimaryActive(config));

        var chunks = await CollectChunksAsync(router, CreateSampleRequest());

        Assert.Equal("仅本地输出", string.Concat(chunks));
        Assert.Equal(1, local.CallCount);
        Assert.Equal(0, cloud.CallCount);
    }

    [Fact]
    public async Task CloudFailsBeforeFirstToken_RethrowsWhenFallbackDisabledOrLocalNotReady()
    {
        var (configDisabledFallback, store, paths) = CreateTestConfig((cfg, st) =>
        {
            cfg.AiMode = AiMode.Hybrid;
            cfg.CloudApiEnabled = true;
            cfg.FallbackToLocalOnCloudError = false;
            cfg.CloudBaseUrl = "https://api.example.com/v1";
            cfg.CloudModel = "gpt-4o-mini";
            cfg.EncryptedCloudApiKey = st.ProtectSecret("sk-cloud-secret");
        });

        var local = new StubAiChatProvider(["本地"]);
        var cloud = new StubAiChatProvider(
            chunks: Array.Empty<string>(),
            exceptionToThrow: new InvalidOperationException("Cloud upstream error"));

        var routerDisabled = new AiChatRouter(local, cloud, () => configDisabledFallback, store, _ => true);
        var ex1 = await Assert.ThrowsAsync<InvalidOperationException>(
            () => CollectChunksAsync(routerDisabled, CreateSampleRequest()));
        Assert.Contains("Cloud upstream error", ex1.Message);
        Assert.Equal(0, local.CallCount);

        var configNotReady = new EdgeSenseConfig
        {
            AiMode = AiMode.Hybrid,
            CloudApiEnabled = true,
            FallbackToLocalOnCloudError = true,
            CloudBaseUrl = "https://api.example.com/v1",
            CloudModel = "gpt-4o-mini",
            EncryptedCloudApiKey = store.ProtectSecret("sk-cloud-secret")
        };

        var assetManager = new LocalLlmAssetManager(paths);
        var routerNotReady = new AiChatRouter(local, cloud, () => configNotReady, store, assetManager);
        var ex2 = await Assert.ThrowsAsync<InvalidOperationException>(
            () => CollectChunksAsync(routerNotReady, CreateSampleRequest()));
        Assert.Contains("Cloud upstream error", ex2.Message);
        Assert.Equal(0, local.CallCount);
    }

    [Fact]
    public async Task CloudThrowsOperationCanceledException_NeverSwallowedOrFallenBackToLocal()
    {
        var (config, store, _) = CreateTestConfig((cfg, st) =>
        {
            cfg.AiMode = AiMode.Hybrid;
            cfg.CloudApiEnabled = true;
            cfg.FallbackToLocalOnCloudError = true;
            cfg.CloudBaseUrl = "https://api.example.com/v1";
            cfg.CloudModel = "gpt-4o-mini";
            cfg.EncryptedCloudApiKey = st.ProtectSecret("sk-cloud-secret");
        });

        var local = new StubAiChatProvider(["本地"]);
        var cloud = new StubAiChatProvider(
            chunks: Array.Empty<string>(),
            exceptionToThrow: new OperationCanceledException("Request canceled"));
        var router = new AiChatRouter(local, cloud, () => config, store, _ => true);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => CollectChunksAsync(router, CreateSampleRequest()));
        Assert.Equal(1, cloud.CallCount);
        Assert.Equal(0, local.CallCount);
    }

    [Fact]
    public void IsCloudPrimaryActive_RequiresAllRequiredFields()
    {
        var (config, store, _) = CreateTestConfig((cfg, st) =>
        {
            cfg.AiMode = AiMode.Hybrid;
            cfg.CloudApiEnabled = true;
            cfg.CloudBaseUrl = "https://api.example.com/v1";
            cfg.CloudModel = "gpt-4o-mini";
            cfg.EncryptedCloudApiKey = st.ProtectSecret("sk-cloud-secret");
        });

        var router = new AiChatRouter(
            new StubAiChatProvider([]),
            new StubAiChatProvider([]),
            () => config,
            store,
            _ => true);

        Assert.True(router.IsCloudPrimaryActive(config));

        config.CloudBaseUrl = "   ";
        Assert.False(router.IsCloudPrimaryActive(config));

        config.CloudBaseUrl = "https://api.example.com/v1";
        config.CloudModel = string.Empty;
        Assert.False(router.IsCloudPrimaryActive(config));

        config.CloudModel = "gpt-4o-mini";
        config.EncryptedCloudApiKey = "not-valid-base64-or-dpapi";
        Assert.False(router.IsCloudPrimaryActive(config));
    }

    private static AiChatRequest CreateSampleRequest() =>
        new([new AiChatMessage("user", "总结当前页面")], SystemPrompt: "你是助手");

    private static async Task<List<string>> CollectChunksAsync(
        IAiChatProvider provider,
        AiChatRequest request,
        CancellationToken ct = default)
    {
        var results = new List<string>();
        await foreach (var chunk in provider.StreamChatAsync(request, ct))
        {
            results.Add(chunk);
        }

        return results;
    }

    private sealed class StubAiChatProvider : IAiChatProvider
    {
        private readonly IReadOnlyList<string> _chunks;
        private readonly Exception? _exceptionToThrow;

        public StubAiChatProvider(IReadOnlyList<string> chunks, Exception? exceptionToThrow = null)
        {
            _chunks = chunks;
            _exceptionToThrow = exceptionToThrow;
        }

        public int CallCount { get; private set; }

        public async IAsyncEnumerable<string> StreamChatAsync(
            AiChatRequest request,
            [EnumeratorCancellation] CancellationToken ct = default)
        {
            CallCount++;
            await Task.Yield();

            foreach (var chunk in _chunks)
            {
                ct.ThrowIfCancellationRequested();
                yield return chunk;
            }

            if (_exceptionToThrow is not null)
            {
                throw _exceptionToThrow;
            }
        }
    }
}
