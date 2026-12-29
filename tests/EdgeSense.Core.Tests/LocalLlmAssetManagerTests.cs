using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using EdgeSense.Core.Ai;
using EdgeSense.Core.Config;
using EdgeSense.Core.Paths;
using Xunit;

namespace EdgeSense.Core.Tests;

public sealed class LocalLlmAssetManagerTests : IDisposable
{
    private readonly List<string> _tempRoots = new();

    private string CreateTempRoot()
    {
        var root = Path.Combine(@"E:\Project\temp-builds", "llm-asset-test-" + Guid.NewGuid().ToString("N"));
        _tempRoots.Add(root);
        return root;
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
    public void Paths_EnsureCreated_CreatesRuntimeLlamaAndLlmModelsDirs()
    {
        var root = CreateTempRoot();
        var paths = new EdgeSensePaths(root);
        paths.EnsureCreated();

        Assert.Equal(Path.Combine(paths.RootDir, "runtime"), paths.RuntimeDir);
        Assert.Equal(Path.Combine(paths.RuntimeDir, "llama"), paths.LlamaRuntimeDir);
        Assert.Equal(Path.Combine(paths.ModelsDir, "llm"), paths.LlmModelsDir);
        Assert.True(Directory.Exists(paths.RuntimeDir));
        Assert.True(Directory.Exists(paths.LlamaRuntimeDir));
        Assert.True(Directory.Exists(paths.LlmModelsDir));

        var manager = new LocalLlmAssetManager(paths);
        Assert.Equal(paths.LlmModelsDir, manager.GetLlmModelsDir());
        Assert.Equal(paths.LlamaRuntimeDir, manager.GetLlamaRuntimeDir());
    }

    [Fact]
    public async Task DownloadAssets_ResumesPartialFileViaHttpRange_VerifiesSha256_AndExtractsZipSafely()
    {
        var root = CreateTempRoot();
        var paths = new EdgeSensePaths(root);
        paths.EnsureCreated();

        var modelBytes = Enumerable.Range(0, 1024).Select(i => (byte)(i % 251)).ToArray();
        var mmprojBytes = Enumerable.Range(0, 512).Select(i => (byte)((i * 7) % 251)).ToArray();
        var zipBytes = CreateZipBytes(
            ("llama-bin/llama-server.exe", "MZ-fake-llama-server"u8.ToArray()),
            ("llama-bin/ggml.dll", "MZ-fake-ggml"u8.ToArray()));

        var modelSha = Convert.ToHexString(SHA256.HashData(modelBytes)).ToLowerInvariant();
        var mmprojSha = Convert.ToHexString(SHA256.HashData(mmprojBytes)).ToLowerInvariant();
        var zipSha = Convert.ToHexString(SHA256.HashData(zipBytes)).ToLowerInvariant();

        var catalog = new[]
        {
            new LocalLlmAsset("qwen3-vl-8b-model", "Qwen3-VL-8B Model", LocalLlmAssetKind.ModelGguf, "model.gguf", "https://example.test/model.gguf", modelSha, modelBytes.Length),
            new LocalLlmAsset("qwen3-vl-8b-mmproj", "Qwen3-VL-8B Mmproj", LocalLlmAssetKind.MmprojGguf, "mmproj.gguf", "https://example.test/mmproj.gguf", mmprojSha, mmprojBytes.Length),
            new LocalLlmAsset("llama-server-win", "llama-server Runtime", LocalLlmAssetKind.RuntimeZip, "llama-win.zip", "https://example.test/llama-win.zip", zipSha, zipBytes.Length)
        };

        // Pre-seed half of model.gguf.part so the manager resumes via Range: bytes=512-
        var modelPartPath = Path.Combine(paths.LlmModelsDir, "model.gguf.part");
        File.WriteAllBytes(modelPartPath, modelBytes[..512]);

        var seenRangeHeaders = new Dictionary<string, string?>();
        var handler = new RangeStubHttpMessageHandler(
            new Dictionary<string, byte[]>
            {
                ["https://example.test/model.gguf"] = modelBytes,
                ["https://example.test/mmproj.gguf"] = mmprojBytes,
                ["https://example.test/llama-win.zip"] = zipBytes
            },
            seenRangeHeaders);
        using var httpClient = new HttpClient(handler);

        var manager = new LocalLlmAssetManager(paths, httpClient, catalog);
        var progressEvents = new List<LocalLlmDownloadProgress>();
        IProgress<LocalLlmDownloadProgress> progress = new SynchronousProgress<LocalLlmDownloadProgress>(progressEvents.Add);

        await manager.EnsureAssetsDownloadedAsync(progress);

        Assert.Equal("bytes=512-", seenRangeHeaders["https://example.test/model.gguf"]);
        Assert.Null(seenRangeHeaders["https://example.test/mmproj.gguf"]);

        var modelPath = Path.Combine(paths.LlmModelsDir, "model.gguf");
        var mmprojPath = Path.Combine(paths.LlmModelsDir, "mmproj.gguf");
        Assert.True(File.Exists(modelPath));
        Assert.True(File.Exists(mmprojPath));
        Assert.Equal(modelBytes, File.ReadAllBytes(modelPath));
        Assert.Equal(mmprojBytes, File.ReadAllBytes(mmprojPath));
        Assert.False(File.Exists(modelPartPath));

        var exePath = manager.ResolveLlamaServerExePath();
        Assert.NotNull(exePath);
        Assert.True(File.Exists(exePath));
        Assert.Equal("llama-server.exe", Path.GetFileName(exePath), StringComparer.OrdinalIgnoreCase);
        Assert.StartsWith(paths.LlamaRuntimeDir, exePath, StringComparison.OrdinalIgnoreCase);

        var config = new EdgeSenseConfig();
        Assert.True(manager.AreLocalAssetsReady(config));
        Assert.Equal(modelPath, manager.ResolveEffectiveModelPath(config));
        Assert.Equal(mmprojPath, manager.ResolveEffectiveMmprojPath(config));

        var statuses = manager.GetStatus(config);
        Assert.Equal(3, statuses.Count);
        Assert.All(statuses, s => Assert.True(s.IsReady));
        Assert.Contains(statuses, s => s.Id == "qwen3-vl-8b-model" && s.Sha256Verified);
        Assert.Contains(statuses, s => s.Id == "qwen3-vl-8b-mmproj" && s.Sha256Verified);
        Assert.NotEmpty(progressEvents);
        Assert.All(progressEvents, p => Assert.True(p.BytesPerSecond >= 0));
    }

    [Fact]
    public async Task DownloadAssets_RecoversFrom416And200WhenResuming()
    {
        var root = CreateTempRoot();
        var paths = new EdgeSensePaths(root);
        paths.EnsureCreated();

        var payloadA = Encoding.UTF8.GetBytes(new string('X', 256));
        var shaA = Convert.ToHexString(SHA256.HashData(payloadA));
        var payloadB = Encoding.UTF8.GetBytes(new string('Y', 256));
        var shaB = Convert.ToHexString(SHA256.HashData(payloadB));

        // Oversized stale .part -> server responds 416 -> manager truncates/deletes and retries without Range.
        File.WriteAllBytes(Path.Combine(paths.LlmModelsDir, "a.gguf.part"), new byte[999]);
        // Partial .part -> server ignores Range and responds 200 OK -> manager overwrites cleanly from 0.
        File.WriteAllBytes(Path.Combine(paths.LlmModelsDir, "b.gguf.part"), new byte[50]);

        var handler = new RangeStubHttpMessageHandler(
            new Dictionary<string, byte[]>
            {
                ["https://example.test/a.gguf"] = payloadA,
                ["https://example.test/b.gguf"] = payloadB
            },
            ignoreRangeUrls: new HashSet<string> { "https://example.test/b.gguf" });
        using var httpClient = new HttpClient(handler);

        var catalog = new[]
        {
            new LocalLlmAsset("a", "A", LocalLlmAssetKind.ModelGguf, "a.gguf", "https://example.test/a.gguf", shaA, payloadA.Length),
            new LocalLlmAsset("b", "B", LocalLlmAssetKind.MmprojGguf, "b.gguf", "https://example.test/b.gguf", shaB, payloadB.Length)
        };
        var manager = new LocalLlmAssetManager(paths, httpClient, catalog);

        await manager.EnsureAssetsDownloadedAsync();

        Assert.Equal(payloadA, File.ReadAllBytes(Path.Combine(paths.LlmModelsDir, "a.gguf")));
        Assert.Equal(payloadB, File.ReadAllBytes(Path.Combine(paths.LlmModelsDir, "b.gguf")));
    }

    [Fact]
    public async Task DownloadAssets_PreservesPartOnCancellation_AndDeletesCorruptPartOnShaMismatch()
    {
        var root = CreateTempRoot();
        var paths = new EdgeSensePaths(root);
        paths.EnsureCreated();

        // 1. Cancellation preserves .part for later HTTP Range resume.
        using var cts = new CancellationTokenSource();
        var cancelCatalog = new[]
        {
            new LocalLlmAsset("cancel-model", "Cancel Model", LocalLlmAssetKind.ModelGguf, "cancel.gguf", "https://example.test/cancel.gguf", string.Empty, 1024)
        };
        using var cancelClient = new HttpClient(new CancelingHttpMessageHandler(cts));
        var cancelManager = new LocalLlmAssetManager(paths, cancelClient, cancelCatalog);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => cancelManager.EnsureAssetsDownloadedAsync(ct: cts.Token));

        var cancelPartPath = Path.Combine(paths.LlmModelsDir, "cancel.gguf.part");
        var cancelFinalPath = Path.Combine(paths.LlmModelsDir, "cancel.gguf");
        Assert.True(File.Exists(cancelPartPath));
        Assert.True(new FileInfo(cancelPartPath).Length > 0);
        Assert.False(File.Exists(cancelFinalPath));

        // 2. SHA-256 mismatch throws InvalidDataException and deletes corrupt .part file.
        var badBytes = Encoding.UTF8.GetBytes(new string('B', 256));
        var expectedGoodSha = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(new string('A', 256))));
        var badHandler = new RangeStubHttpMessageHandler(new Dictionary<string, byte[]>
        {
            ["https://example.test/bad.gguf"] = badBytes
        });
        using var badClient = new HttpClient(badHandler);
        var badCatalog = new[]
        {
            new LocalLlmAsset("bad-model", "Bad Model", LocalLlmAssetKind.ModelGguf, "bad.gguf", "https://example.test/bad.gguf", expectedGoodSha, 128)
        };
        var badManager = new LocalLlmAssetManager(paths, badClient, badCatalog);

        await Assert.ThrowsAsync<InvalidDataException>(() => badManager.EnsureAssetsDownloadedAsync());
        Assert.False(File.Exists(Path.Combine(paths.LlmModelsDir, "bad.gguf.part")));
        Assert.False(File.Exists(Path.Combine(paths.LlmModelsDir, "bad.gguf")));
    }

    [Fact]
    public async Task ExtractRuntimeZip_RejectsZipSlipTraversalEntry()
    {
        var root = CreateTempRoot();
        var paths = new EdgeSensePaths(root);
        paths.EnsureCreated();

        var evilZipBytes = CreateZipBytes(
            ("llama-server.exe", "MZ-ok"u8.ToArray()),
            ("../../evil.dll", "MZ-evil"u8.ToArray()));
        var zipSha = Convert.ToHexString(SHA256.HashData(evilZipBytes));

        var handler = new RangeStubHttpMessageHandler(new Dictionary<string, byte[]>
        {
            ["https://example.test/evil.zip"] = evilZipBytes
        });
        using var httpClient = new HttpClient(handler);
        var catalog = new[]
        {
            new LocalLlmAsset("llama-server-win", "Runtime", LocalLlmAssetKind.RuntimeZip, "evil.zip", "https://example.test/evil.zip", zipSha, evilZipBytes.Length)
        };
        var manager = new LocalLlmAssetManager(paths, httpClient, catalog);

        await Assert.ThrowsAsync<InvalidDataException>(() => manager.EnsureAssetsDownloadedAsync());

        var escapedPath = Path.GetFullPath(Path.Combine(paths.LlamaRuntimeDir, "../../evil.dll"));
        Assert.False(File.Exists(escapedPath));
        Assert.Null(manager.ResolveLlamaServerExePath());
    }

    [Fact]
    public void ResolveEffectivePaths_RespectsCustomOverrides_AndLocalVisionToggle()
    {
        var root = CreateTempRoot();
        var paths = new EdgeSensePaths(root);
        paths.EnsureCreated();

        var defaultModel = Path.Combine(paths.LlmModelsDir, "default-model.gguf");
        var defaultMmproj = Path.Combine(paths.LlmModelsDir, "default-mmproj.gguf");
        var customDir = Path.Combine(root, "custom");
        Directory.CreateDirectory(customDir);
        var customModel = Path.Combine(customDir, "custom-model.gguf");
        var customMmproj = Path.Combine(customDir, "custom-mmproj.gguf");

        var catalog = new[]
        {
            new LocalLlmAsset("qwen3-vl-8b-model", "Model", LocalLlmAssetKind.ModelGguf, "default-model.gguf", "https://example.test/m.gguf", string.Empty, 16),
            new LocalLlmAsset("qwen3-vl-8b-mmproj", "Mmproj", LocalLlmAssetKind.MmprojGguf, "default-mmproj.gguf", "https://example.test/p.gguf", string.Empty, 16),
            new LocalLlmAsset("llama-server-win", "Runtime", LocalLlmAssetKind.RuntimeZip, "llama.zip", "https://example.test/r.zip", string.Empty, 16)
        };
        var manager = new LocalLlmAssetManager(paths, catalog: catalog);

        var config = new EdgeSenseConfig();
        Assert.Null(manager.ResolveEffectiveModelPath(config));
        Assert.Null(manager.ResolveEffectiveMmprojPath(config));
        Assert.False(manager.AreLocalAssetsReady(config));

        // Put default model (too small) -> still null
        File.WriteAllBytes(defaultModel, new byte[4]);
        Assert.Null(manager.ResolveEffectiveModelPath(config));

        // Put valid default model, mmproj, and runtime exe
        File.WriteAllBytes(defaultModel, new byte[32]);
        File.WriteAllBytes(defaultMmproj, new byte[32]);
        File.WriteAllBytes(Path.Combine(paths.LlamaRuntimeDir, "llama-server.exe"), new byte[8]);

        Assert.Equal(defaultModel, manager.ResolveEffectiveModelPath(config));
        Assert.Equal(defaultMmproj, manager.ResolveEffectiveMmprojPath(config));
        Assert.True(manager.AreLocalAssetsReady(config));

        // Disable vision -> mmproj becomes null, AreLocalAssetsReady stays true
        config.LocalVisionEnabled = false;
        Assert.Null(manager.ResolveEffectiveMmprojPath(config));
        Assert.True(manager.AreLocalAssetsReady(config));

        // Re-enable vision and use custom overrides with surrounding whitespace
        config.LocalVisionEnabled = true;
        File.WriteAllBytes(customModel, new byte[8]);
        File.WriteAllBytes(customMmproj, new byte[8]);
        config.LocalGgufPath = $"  {customModel}  ";
        config.LocalMmprojPath = $"  {customMmproj}  ";

        Assert.Equal(customModel, manager.ResolveEffectiveModelPath(config));
        Assert.Equal(customMmproj, manager.ResolveEffectiveMmprojPath(config));

        // Non-existent override falls back to default
        config.LocalGgufPath = Path.Combine(customDir, "missing.gguf");
        config.LocalMmprojPath = Path.Combine(customDir, "missing-mmproj.gguf");
        Assert.Equal(defaultModel, manager.ResolveEffectiveModelPath(config));
        Assert.Equal(defaultMmproj, manager.ResolveEffectiveMmprojPath(config));
    }

    [Theory]
    [InlineData("../evil.gguf")]
    [InlineData(@"..\evil.gguf")]
    [InlineData("sub/evil.gguf")]
    [InlineData(@"sub\evil.gguf")]
    [InlineData(@"C:\evil.gguf")]
    [InlineData("..")]
    [InlineData("")]
    public async Task PathTraversal_InAssetFileName_IsRejected(string badFileName)
    {
        var root = CreateTempRoot();
        var paths = new EdgeSensePaths(root);
        var catalog = new[]
        {
            new LocalLlmAsset("bad", "Bad", LocalLlmAssetKind.ModelGguf, badFileName, "https://example.test/evil.gguf", string.Empty, 1)
        };
        var manager = new LocalLlmAssetManager(paths, catalog: catalog);

        Assert.Throws<InvalidOperationException>(() => manager.GetStatus());
        await Assert.ThrowsAsync<InvalidOperationException>(() => manager.EnsureAssetsDownloadedAsync());
    }

    [Fact]
    public void DefaultCatalog_ContainsVerifiedQwen3VlAndCuda135Coordinates()
    {
        Assert.Equal(4, LocalLlmAssetManager.DefaultCatalog.Count);
        Assert.Contains(LocalLlmAssetManager.DefaultCatalog, a => a.Id == "qwen3-vl-8b-model" && a.FileName == "Qwen3VL-8B-Instruct-Q4_K_M.gguf");
        Assert.Contains(LocalLlmAssetManager.DefaultCatalog, a => a.Id == "qwen3-vl-8b-mmproj" && a.FileName == "mmproj-Qwen3VL-8B-Instruct-Q8_0.gguf");
        Assert.Contains(LocalLlmAssetManager.DefaultCatalog, a => a.Id == "llama-server-win" && a.Kind == LocalLlmAssetKind.RuntimeZip);
        Assert.Contains(LocalLlmAssetManager.DefaultCatalog, a => a.Id == "llama-cudart-win" && a.Kind == LocalLlmAssetKind.RuntimeZip);

        foreach (var asset in LocalLlmAssetManager.DefaultCatalog)
        {
            Assert.True(Uri.TryCreate(asset.Url, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps);
            Assert.Equal(64, asset.ExpectedSha256.Length);
            Assert.True(asset.ExpectedMinBytes > 0);
        }
    }

    [Fact]
    public async Task DownloadAssets_SupportsMultipleRuntimeZips_WithPerAssetVerifiedMarkers()
    {
        var root = CreateTempRoot();
        var paths = new EdgeSensePaths(root);
        paths.EnsureCreated();

        var serverZip = CreateZipBytes(("llama-server.exe", "MZ-server"u8.ToArray()));
        var cudartZip = CreateZipBytes(("cudart64_13.dll", "MZ-cudart"u8.ToArray()));
        var serverSha = Convert.ToHexString(SHA256.HashData(serverZip)).ToLowerInvariant();
        var cudartSha = Convert.ToHexString(SHA256.HashData(cudartZip)).ToLowerInvariant();

        var catalog = new[]
        {
            new LocalLlmAsset("llama-server-win", "Server", LocalLlmAssetKind.RuntimeZip, "server.zip", "https://example.test/server.zip", serverSha, serverZip.Length),
            new LocalLlmAsset("llama-cudart-win", "Cudart", LocalLlmAssetKind.RuntimeZip, "cudart.zip", "https://example.test/cudart.zip", cudartSha, cudartZip.Length)
        };

        // Pre-seed only llama-server.exe + server marker to simulate partial runtime install.
        File.WriteAllBytes(Path.Combine(paths.LlamaRuntimeDir, "llama-server.exe"), "MZ-server"u8.ToArray());
        File.WriteAllText(Path.Combine(paths.LlamaRuntimeDir, ".runtime-verified.llama-server-win.sha256"), serverSha);

        var handler = new RangeStubHttpMessageHandler(new Dictionary<string, byte[]>
        {
            ["https://example.test/server.zip"] = serverZip,
            ["https://example.test/cudart.zip"] = cudartZip
        });
        using var httpClient = new HttpClient(handler);
        var manager = new LocalLlmAssetManager(paths, httpClient, catalog);

        var before = manager.GetStatus();
        Assert.True(before.Single(s => s.Id == "llama-server-win").IsReady);
        Assert.False(before.Single(s => s.Id == "llama-cudart-win").IsReady);

        await manager.EnsureAssetsDownloadedAsync();

        Assert.True(File.Exists(Path.Combine(paths.LlamaRuntimeDir, "cudart64_13.dll")));
        var after = manager.GetStatus();
        Assert.All(after, s =>
        {
            Assert.True(s.IsReady);
            Assert.True(s.Sha256Verified);
        });
    }

    [Fact]
    public void GetStatus_UsesVerifiedMarkerFastPath_AndVerifyIntegrityPopulatesMarker()
    {
        var root = CreateTempRoot();
        var paths = new EdgeSensePaths(root);
        paths.EnsureCreated();

        var payload = Enumerable.Range(0, 256).Select(i => (byte)(i % 200)).ToArray();
        var sha = Convert.ToHexString(SHA256.HashData(payload)).ToLowerInvariant();
        var modelPath = Path.Combine(paths.LlmModelsDir, "model.gguf");
        File.WriteAllBytes(modelPath, payload);

        var catalog = new[]
        {
            new LocalLlmAsset("qwen3-vl-8b-model", "Model", LocalLlmAssetKind.ModelGguf, "model.gguf", "https://example.test/model.gguf", sha, payload.Length)
        };
        var manager = new LocalLlmAssetManager(paths, catalog: catalog);

        // Without sidecar marker, fast GetStatus does not hash and reports IsReady=true, Sha256Verified=false.
        var fastInitial = Assert.Single(manager.GetStatus());
        Assert.True(fastInitial.IsReady);
        Assert.False(fastInitial.Sha256Verified);

        // Explicit integrity verification hashes and writes sidecar marker.
        var verified = Assert.Single(manager.GetStatus(verifyIntegrity: true));
        Assert.True(verified.IsReady);
        Assert.True(verified.Sha256Verified);
        Assert.True(File.Exists($"{modelPath}.verified.sha256"));

        // Subsequent fast GetStatus reads sidecar marker immediately as verified.
        var fastCached = Assert.Single(manager.GetStatus());
        Assert.True(fastCached.IsReady);
        Assert.True(fastCached.Sha256Verified);
    }

    [Fact]
    public async Task LocalLlmAssetManager_FiltersRuntimeZipExtraction_AndPrunesUnusedCliFilesWithoutBreakingMarker()
    {
        var root = CreateTempRoot();
        var paths = new EdgeSensePaths(root);
        paths.EnsureCreated();

        var runtimeZip = CreateZipBytes(
            ("llama-server.exe", "MZ-server"u8.ToArray()),
            ("llama-server-impl.dll", "MZ-impl"u8.ToArray()),
            ("ggml-cpu-alderlake.dll", "MZ-cpu"u8.ToArray()),
            ("llama-connect.exe", "MZ-unused-connect"u8.ToArray()),
            ("llama-cli.exe", "MZ-unused-cli"u8.ToArray()),
            ("llama-cli-impl.dll", "MZ-unused-cli-impl"u8.ToArray()),
            ("LICENSE", "MIT"u8.ToArray()));
        var zipSha = Convert.ToHexString(SHA256.HashData(runtimeZip)).ToLowerInvariant();

        var handler = new RangeStubHttpMessageHandler(new Dictionary<string, byte[]>
        {
            ["https://example.test/llama.zip"] = runtimeZip
        });
        using var httpClient = new HttpClient(handler);
        var catalog = new[]
        {
            new LocalLlmAsset("llama-server-win", "Server", LocalLlmAssetKind.RuntimeZip, "llama.zip", "https://example.test/llama.zip", zipSha, runtimeZip.Length)
        };
        var manager = new LocalLlmAssetManager(paths, httpClient, catalog);

        await manager.EnsureAssetsDownloadedAsync();

        Assert.True(File.Exists(Path.Combine(paths.LlamaRuntimeDir, "llama-server.exe")));
        Assert.True(File.Exists(Path.Combine(paths.LlamaRuntimeDir, "llama-server-impl.dll")));
        Assert.True(File.Exists(Path.Combine(paths.LlamaRuntimeDir, "ggml-cpu-alderlake.dll")));
        Assert.True(File.Exists(Path.Combine(paths.LlamaRuntimeDir, "LICENSE")));
        Assert.False(File.Exists(Path.Combine(paths.LlamaRuntimeDir, "llama-connect.exe")));
        Assert.False(File.Exists(Path.Combine(paths.LlamaRuntimeDir, "llama-cli.exe")));
        Assert.False(File.Exists(Path.Combine(paths.LlamaRuntimeDir, "llama-cli-impl.dll")));

        // Seed stray CLI files simulating an older pre-v2 extraction and verify PruneUnusedRuntimeFiles cleans them cleanly.
        var strayConnect = Path.Combine(paths.LlamaRuntimeDir, "llama-connect.exe");
        var strayCliDll = Path.Combine(paths.LlamaRuntimeDir, "llama-cli-impl.dll");
        File.WriteAllBytes(strayConnect, new byte[2048]);
        File.WriteAllBytes(strayCliDll, new byte[1024]);

        var (deleted, freed) = manager.PruneUnusedRuntimeFiles();

        Assert.Equal(2, deleted);
        Assert.Equal(3072, freed);
        Assert.False(File.Exists(strayConnect));
        Assert.False(File.Exists(strayCliDll));
        Assert.True(File.Exists(Path.Combine(paths.LlamaRuntimeDir, "llama-server.exe")));
        Assert.True(File.Exists(Path.Combine(paths.LlamaRuntimeDir, "ggml-cpu-alderlake.dll")));
        var status = Assert.Single(manager.GetStatus());
        Assert.True(status.IsReady);
        Assert.True(status.Sha256Verified);
    }

    private static byte[] CreateZipBytes(params (string EntryName, byte[] Content)[] entries)
    {
        using var ms = new MemoryStream();
        using (var archive = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var (entryName, content) in entries)
            {
                var entry = archive.CreateEntry(entryName);
                using var stream = entry.Open();
                stream.Write(content, 0, content.Length);
            }
        }

        return ms.ToArray();
    }

    private sealed class SynchronousProgress<T>(Action<T> handler) : IProgress<T>
    {
        public void Report(T value) => handler(value);
    }

    private sealed class RangeStubHttpMessageHandler(
        IReadOnlyDictionary<string, byte[]> responses,
        IDictionary<string, string?>? seenRangeHeaders = null,
        IReadOnlySet<string>? ignoreRangeUrls = null) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var url = request.RequestUri?.ToString() ?? string.Empty;
            if (!responses.TryGetValue(url, out var payload))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
            }

            if (seenRangeHeaders is not null)
            {
                seenRangeHeaders[url] = request.Headers.Range?.ToString();
            }

            if (request.Headers.Range is not null &&
                (ignoreRangeUrls is null || !ignoreRangeUrls.Contains(url)))
            {
                var range = request.Headers.Range.Ranges.FirstOrDefault();
                if (range?.From is long from)
                {
                    if (from >= payload.Length || from < 0)
                    {
                        var rns = new HttpResponseMessage(HttpStatusCode.RequestedRangeNotSatisfiable);
                        rns.Content = new ByteArrayContent(Array.Empty<byte>());
                        rns.Content.Headers.ContentRange = new ContentRangeHeaderValue(payload.Length);
                        return Task.FromResult(rns);
                    }

                    var slice = payload[(int)from..];
                    var partialContent = new ByteArrayContent(slice);
                    partialContent.Headers.ContentLength = slice.Length;
                    partialContent.Headers.ContentRange = new ContentRangeHeaderValue(from, payload.Length - 1, payload.Length);
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.PartialContent)
                    {
                        Content = partialContent
                    });
                }
            }

            var content = new ByteArrayContent(payload);
            content.Headers.ContentLength = payload.Length;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = content });
        }
    }

    private sealed class CancelingHttpMessageHandler(CancellationTokenSource cts) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var stream = new CancelingStream(cts);
            var content = new StreamContent(stream);
            content.Headers.ContentLength = 8192;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = content });
        }

        private sealed class CancelingStream(CancellationTokenSource cts) : Stream
        {
            private int _calls;
            public override bool CanRead => true;
            public override bool CanSeek => false;
            public override bool CanWrite => false;
            public override long Length => 8192;
            public override long Position { get => 0; set => throw new NotSupportedException(); }
            public override void Flush() { }
            public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
            public override void SetLength(long value) => throw new NotSupportedException();
            public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

            public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
            {
                if (_calls++ == 0)
                {
                    var len = Math.Min(64, buffer.Length);
                    buffer.Span[..len].Fill(0x42);
                    return ValueTask.FromResult(len);
                }

                cts.Cancel();
                cancellationToken.ThrowIfCancellationRequested();
                return ValueTask.FromResult(0);
            }
        }
    }
}
