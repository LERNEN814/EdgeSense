using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using EdgeSense.Core.Ai;
using EdgeSense.Core.Config;
using EdgeSense.Core.Paths;
using Xunit;

namespace EdgeSense.Core.Tests;

public sealed class LlamaServerManagerTests : IDisposable
{
    private readonly List<string> _tempRoots = new();
    private readonly List<IAsyncDisposable> _asyncDisposables = new();
    private readonly List<IDisposable> _disposables = new();
    private readonly List<Process> _spawnedProcesses = new();

    private (EdgeSensePaths Paths, EdgeSenseConfig Config, string ExePath, string ModelPath, string MmprojPath)
        CreateReadyAssetFixture(bool createExe = true, bool createModel = true, bool createMmproj = true)
    {
        var root = Path.Combine(@"E:\Project\temp-builds", "llama-mgr-test-" + Guid.NewGuid().ToString("N"));
        _tempRoots.Add(root);

        var paths = new EdgeSensePaths(root);
        paths.EnsureCreated();

        var exePath = Path.Combine(paths.LlamaRuntimeDir, "llama-server.exe");
        if (createExe)
        {
            File.WriteAllBytes(exePath, "MZ-fake-llama-server"u8.ToArray());
        }

        var modelPath = Path.Combine(paths.LlmModelsDir, "custom-model.gguf");
        if (createModel)
        {
            File.WriteAllBytes(modelPath, "GGUF-fake-model"u8.ToArray());
        }

        var mmprojPath = Path.Combine(paths.LlmModelsDir, "custom-mmproj.gguf");
        if (createMmproj)
        {
            File.WriteAllBytes(mmprojPath, "GGUF-fake-mmproj"u8.ToArray());
        }

        var config = new EdgeSenseConfig
        {
            AiMode = AiMode.LocalOnly,
            LocalGgufPath = createModel ? modelPath : string.Empty,
            LocalMmprojPath = createMmproj ? mmprojPath : string.Empty,
            LocalVisionEnabled = createMmproj,
            LocalLlmContextSize = 8192,
            LocalLlmBackend = LocalLlmBackend.Auto,
            AiWorkerIdleTimeoutSeconds = 90
        };

        return (paths, config, exePath, modelPath, mmprojPath);
    }

    public void Dispose()
    {
        foreach (var proc in _spawnedProcesses)
        {
            try
            {
                if (!proc.HasExited)
                {
                    proc.Kill(entireProcessTree: true);
                    proc.WaitForExit(2000);
                }
            }
            catch
            {
                // Best-effort process cleanup in test teardown.
            }
            finally
            {
                proc.Dispose();
            }
        }

        foreach (var asyncDisp in _asyncDisposables)
        {
            try
            {
                asyncDisp.DisposeAsync().AsTask().GetAwaiter().GetResult();
            }
            catch
            {
                // Ignore cleanup exceptions.
            }
        }

        foreach (var disp in _disposables)
        {
            try
            {
                disp.Dispose();
            }
            catch
            {
                // Ignore cleanup exceptions.
            }
        }

        foreach (var root in _tempRoots)
        {
            try
            {
                if (Directory.Exists(root))
                {
                    Directory.Delete(root, recursive: true);
                }
            }
            catch
            {
                // Ignore locked file cleanup in temp builds.
            }
        }
    }

    [Fact]
    public void Win32JobObject_KillsAssignedChildProcess_WhenJobDisposed()
    {
        var (paths, _, _, _, _) = CreateReadyAssetFixture(createExe: false, createModel: false, createMmproj: false);

        var psi = new ProcessStartInfo
        {
            FileName = "powershell.exe",
            UseShellExecute = false,
            CreateNoWindow = true
        };
        psi.ArgumentList.Add("-NoProfile");
        psi.ArgumentList.Add("-NonInteractive");
        psi.ArgumentList.Add("-Command");
        psi.ArgumentList.Add("Start-Sleep -Seconds 30");
        psi.Environment["TEMP"] = paths.CacheDir;
        psi.Environment["TMP"] = paths.CacheDir;

        var process = Process.Start(psi);
        Assert.NotNull(process);
        _spawnedProcesses.Add(process!);

        try
        {
            Assert.False(process!.HasExited);

            using (var job = new Win32JobObject())
            {
                job.AssignProcess(process);
                Assert.False(process.HasExited);
            }

            Assert.True(process.WaitForExit(2000), "Child process should exit promptly once Win32JobObject is disposed.");
            Assert.True(process.HasExited);
        }
        finally
        {
            if (!process!.HasExited)
            {
                process.Kill(entireProcessTree: true);
                process.WaitForExit(2000);
            }
        }
    }

    [Fact]
    public async Task AcquireLease_SerializesConcurrentSpawns_ReusesHealthyServer_AndRestartsOnConfigChange()
    {
        var (paths, config, _, _, _) = CreateReadyAssetFixture();
        var assetManager = new LocalLlmAssetManager(paths);

        var spawnCount = 0;
        var spawnedSpecs = new ConcurrentQueue<LlamaLaunchSpec>();
        var fakeProcesses = new ConcurrentQueue<FakeLlamaServerProcess>();
        var activeServers = new ConcurrentBag<LoopbackHttpMockServer>();

        await using var manager = new LlamaServerManager(
            paths,
            assetManager,
            () => config,
            processFactory: (spec, _) =>
            {
                Interlocked.Increment(ref spawnCount);
                spawnedSpecs.Enqueue(spec);

                var server = new LoopbackHttpMockServer(spec.Port, spec.ApiKey);
                activeServers.Add(server);
                _disposables.Add(server);

                var fakeProc = new FakeLlamaServerProcess(1000 + spawnCount, () => server.Dispose());
                fakeProcesses.Enqueue(fakeProc);
                return fakeProc;
            });
        _asyncDisposables.Add(manager);

        // 4 concurrent acquisitions must spawn only 1 llama-server instance
        var leaseTasks = Enumerable.Range(0, 4)
            .Select(_ => manager.AcquireLeaseAsync())
            .ToArray();
        var leases = await Task.WhenAll(leaseTasks);

        Assert.Equal(1, spawnCount);
        Assert.All(leases, l => Assert.Equal(leases[0].BaseUri, l.BaseUri));
        Assert.All(leases, l => Assert.Equal(leases[0].ApiKey, l.ApiKey));
        Assert.True(leases[0].HasVisionProjector);

        foreach (var lease in leases)
        {
            await lease.DisposeAsync();
        }

        // Re-acquire with identical config reuses the healthy server without respawning
        await using (var reusedLease = await manager.AcquireLeaseAsync())
        {
            Assert.Equal(1, spawnCount);
            Assert.Equal(leases[0].BaseUri, reusedLease.BaseUri);
        }

        // Mutate config fingerprint (context size) -> old process killed, new process spawned
        config.LocalLlmContextSize = 4096;
        await using (var restartedLease = await manager.AcquireLeaseAsync())
        {
            Assert.Equal(2, spawnCount);
            Assert.True(fakeProcesses.TryDequeue(out var firstProcess));
            Assert.True(firstProcess!.KillCalled || firstProcess.Disposed);
            Assert.True(firstProcess.HasExited);
            Assert.NotEqual(leases[0].ApiKey, restartedLease.ApiKey);
        }

        Assert.True(spawnedSpecs.TryDequeue(out var firstSpec));
        Assert.Equal(paths.CacheDir, firstSpec!.EnvironmentVariables["TEMP"]);
        Assert.Equal(paths.CacheDir, firstSpec.EnvironmentVariables["TMP"]);
        Assert.Equal(paths.CacheDir, firstSpec.EnvironmentVariables["CUDA_CACHE_PATH"]);
        Assert.Equal(paths.CacheDir, firstSpec.EnvironmentVariables["XDG_CACHE_HOME"]);
    }

    [Fact]
    public async Task IdleWatchdog_HoldsOffWhileLeaseActive_AndStopsServerAfterIdleTimeout()
    {
        var (paths, config, _, _, _) = CreateReadyAssetFixture();
        var assetManager = new LocalLlmAssetManager(paths);

        FakeLlamaServerProcess? spawnedProcess = null;
        await using var manager = new LlamaServerManager(
            paths,
            assetManager,
            () => config,
            idleTimeoutSecondsOverride: () => 1,
            processFactory: (spec, _) =>
            {
                var server = new LoopbackHttpMockServer(spec.Port, spec.ApiKey);
                _disposables.Add(server);
                spawnedProcess = new FakeLlamaServerProcess(2001, () => server.Dispose());
                return spawnedProcess;
            });
        _asyncDisposables.Add(manager);

        var lease = await manager.AcquireLeaseAsync();
        Assert.NotNull(spawnedProcess);
        Assert.False(spawnedProcess!.HasExited);

        // Hold active lease beyond the 1s idle timeout -> watchdog MUST NOT stop server
        await Task.Delay(1500);
        Assert.False(spawnedProcess.HasExited);

        // Release lease -> watchdog stops server within ~2.5s
        await lease.DisposeAsync();

        var deadline = DateTime.UtcNow.AddMilliseconds(2600);
        while (!spawnedProcess.HasExited && DateTime.UtcNow < deadline)
        {
            await Task.Delay(50);
        }

        Assert.True(spawnedProcess.HasExited, "Idle watchdog should stop llama-server after lease release and idle timeout.");
    }

    [Fact]
    public async Task AcquireLease_ThrowsLocalLlmNotReadyException_WhenRuntimeOrModelMissing()
    {
        // Missing llama-server.exe
        var (pathsNoExe, cfgNoExe, _, _, _) = CreateReadyAssetFixture(createExe: false, createModel: true, createMmproj: false);
        var mgrNoExe = new LlamaServerManager(pathsNoExe, new LocalLlmAssetManager(pathsNoExe), () => cfgNoExe);
        _asyncDisposables.Add(mgrNoExe);

        await Assert.ThrowsAsync<LocalLlmNotReadyException>(() => mgrNoExe.AcquireLeaseAsync());

        // Missing .gguf model
        var (pathsNoModel, cfgNoModel, _, _, _) = CreateReadyAssetFixture(createExe: true, createModel: false, createMmproj: false);
        var mgrNoModel = new LlamaServerManager(pathsNoModel, new LocalLlmAssetManager(pathsNoModel), () => cfgNoModel);
        _asyncDisposables.Add(mgrNoModel);

        await Assert.ThrowsAsync<LocalLlmNotReadyException>(() => mgrNoModel.AcquireLeaseAsync());
    }

    [Fact]
    public async Task LocalLlamaChatClient_StreamsSseAndMultimodalPayload_AndRedactsEphemeralToken()
    {
        var (paths, config, _, _, _) = CreateReadyAssetFixture();
        var assetManager = new LocalLlmAssetManager(paths);

        var capturedRequests = new ConcurrentQueue<(string? AuthHeader, string Body)>();
        var returnTokenEchoError = false;
        var fakeProcesses = new List<FakeLlamaServerProcess>();

        await using var manager = new LlamaServerManager(
            paths,
            assetManager,
            () => config,
            processFactory: (spec, _) =>
            {
                var server = new LoopbackHttpMockServer(
                    spec.Port,
                    spec.ApiKey,
                    onChatRequest: (auth, body) =>
                    {
                        capturedRequests.Enqueue((auth, body));
                        if (returnTokenEchoError)
                        {
                            var errJson = JsonSerializer.Serialize(new
                            {
                                error = new { message = $"Unauthorized token {spec.ApiKey} at Bearer {spec.ApiKey}" }
                            });
                            return (401, "application/json", errJson);
                        }

                        var sse = string.Join("\n",
                        [
                            ": ping",
                            "data: {\"choices\":[{\"delta\":{\"content\":\"本地\"}}]}",
                            "data: {\"choices\":[{\"delta\":{\"content\":\"总结完成\"}}]}",
                            "data: [DONE]",
                            ""
                        ]);
                        return (200, "text/event-stream", sse);
                    });
                _disposables.Add(server);
                var proc = new FakeLlamaServerProcess(3000 + fakeProcesses.Count, () => server.Dispose());
                fakeProcesses.Add(proc);
                return proc;
            });
        _asyncDisposables.Add(manager);

        var client = new LocalLlamaChatClient(manager, () => config);
        var pngBytes = new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A };
        var request = new AiChatRequest(
            Messages: [new AiChatMessage("user", "请总结截图", pngBytes)],
            SystemPrompt: "你是 EdgeSense 本地助手",
            Temperature: 0.2);

        // 1. Vision enabled + mmproj present -> includes image_url and holds lease during enumeration
        var chunks = new List<string>();
        await using (var enumerator = client.StreamChatAsync(request).GetAsyncEnumerator())
        {
            Assert.True(await enumerator.MoveNextAsync());
            chunks.Add(enumerator.Current);
            Assert.Equal(1, manager.ActiveLeaseCount);

            while (await enumerator.MoveNextAsync())
            {
                chunks.Add(enumerator.Current);
            }
        }

        Assert.Equal(0, manager.ActiveLeaseCount);
        Assert.Equal("本地总结完成", string.Concat(chunks));

        Assert.True(capturedRequests.TryDequeue(out var visionReq));
        Assert.StartsWith("Bearer ", visionReq.AuthHeader, StringComparison.Ordinal);
        using (var doc = JsonDocument.Parse(visionReq.Body))
        {
            var content = doc.RootElement.GetProperty("messages")[1].GetProperty("content");
            Assert.Equal(JsonValueKind.Array, content.ValueKind);
            Assert.Equal("image_url", content[1].GetProperty("type").GetString());
            Assert.Equal(
                $"data:image/png;base64,{Convert.ToBase64String(pngBytes)}",
                content[1].GetProperty("image_url").GetProperty("url").GetString());
        }

        // 2. LocalVisionEnabled = false -> omits image_url
        config.LocalVisionEnabled = false;
        await foreach (var _ in client.StreamChatAsync(request)) { }
        Assert.Equal(0, manager.ActiveLeaseCount);

        Assert.True(capturedRequests.TryDequeue(out var textOnlyReq));
        using (var doc = JsonDocument.Parse(textOnlyReq.Body))
        {
            var content = doc.RootElement.GetProperty("messages")[1].GetProperty("content");
            Assert.Equal(JsonValueKind.String, content.ValueKind);
            Assert.Equal("请总结截图", content.GetString());
        }

        // 3. mmproj absent even with LocalVisionEnabled = true -> omits image_url
        var (pathsNoMmproj, cfgNoMmproj, _, _, _) = CreateReadyAssetFixture(createExe: true, createModel: true, createMmproj: false);
        cfgNoMmproj.LocalVisionEnabled = true;
        var noMmprojRequests = new ConcurrentQueue<string>();
        await using var mgrNoMmproj = new LlamaServerManager(
            pathsNoMmproj,
            new LocalLlmAssetManager(pathsNoMmproj),
            () => cfgNoMmproj,
            processFactory: (spec, _) =>
            {
                var server = new LoopbackHttpMockServer(
                    spec.Port,
                    spec.ApiKey,
                    onChatRequest: (_, body) =>
                    {
                        noMmprojRequests.Enqueue(body);
                        return (200, "text/event-stream", "data: {\"choices\":[{\"delta\":{\"content\":\"ok\"}}]}\ndata: [DONE]\n");
                    });
                _disposables.Add(server);
                return new FakeLlamaServerProcess(3500, () => server.Dispose());
            });
        _asyncDisposables.Add(mgrNoMmproj);
        var clientNoMmproj = new LocalLlamaChatClient(mgrNoMmproj, () => cfgNoMmproj);
        await foreach (var _ in clientNoMmproj.StreamChatAsync(request)) { }
        Assert.True(noMmprojRequests.TryDequeue(out var noMmprojBody));
        using (var doc = JsonDocument.Parse(noMmprojBody))
        {
            var content = doc.RootElement.GetProperty("messages")[1].GetProperty("content");
            Assert.Equal(JsonValueKind.String, content.ValueKind);
            Assert.Equal("请总结截图", content.GetString());
        }

        // 4. Error response echoing ephemeral apiKey -> token redacted AND lease released
        returnTokenEchoError = true;
        var activeApiKey = textOnlyReq.AuthHeader!["Bearer ".Length..];
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
        {
            await foreach (var _ in client.StreamChatAsync(request)) { }
        });

        Assert.Equal(0, manager.ActiveLeaseCount);
        Assert.DoesNotContain(activeApiKey, ex.ToString(), StringComparison.Ordinal);
        Assert.Contains("[REDACTED]", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task BuildLaunchArguments_IncludesVerifiedB12939Flags_AndResolvesVulkanDevice()
    {
        var (paths, config, _, modelPath, mmprojPath) = CreateReadyAssetFixture();
        var assetManager = new LocalLlmAssetManager(paths);

        // Verified b12939 flags for Auto/Cuda
        var cudaArgs = LlamaServerManager.BuildLaunchArguments(
            modelPath,
            mmprojPath,
            contextSize: 32000, // should clamp to 16384
            backend: LocalLlmBackend.Cuda,
            port: 18080,
            apiKey: "secret-key");

        Assert.DoesNotContain("--no-mmap", cudaArgs);
        AssertFlagPair(cudaArgs, "-m", modelPath);
        AssertFlagPair(cudaArgs, "--mmproj", mmprojPath);
        AssertFlagPair(cudaArgs, "--load-mode", "none");
        AssertFlagPair(cudaArgs, "-c", "16384");
        AssertFlagPair(cudaArgs, "-np", "1");
        AssertFlagPair(cudaArgs, "--host", "127.0.0.1");
        AssertFlagPair(cudaArgs, "--port", "18080");
        AssertFlagPair(cudaArgs, "--api-key", "secret-key");
        AssertFlagPair(cudaArgs, "--reasoning-budget", "0");
        AssertFlagPair(cudaArgs, "-ngl", "999");
        AssertFlagPair(cudaArgs, "-fa", "on");
        AssertFlagPair(cudaArgs, "-ctk", "q8_0");
        AssertFlagPair(cudaArgs, "-ctv", "q8_0");

        // CPU flags
        var cpuArgs = LlamaServerManager.BuildLaunchArguments(
            modelPath,
            mmprojPath: null,
            contextSize: 512, // should clamp to 2048
            backend: LocalLlmBackend.Cpu,
            port: 18081,
            apiKey: "secret-key");
        Assert.DoesNotContain("--mmproj", cpuArgs);
        AssertFlagPair(cpuArgs, "-c", "2048");
        AssertFlagPair(cpuArgs, "-ngl", "0");

        // Vulkan device parser from b12939 --list-devices output
        const string listDevicesOutput = """
            Available devices:
              Vulkan0: Intel(R) Arc(TM) 140T GPU (18347 MiB, 18347 MiB free)
              Vulkan1: NVIDIA GeForce RTX 5060 Laptop GPU (7899 MiB, 7899 MiB free)
            """;
        Assert.Equal("Vulkan1", LlamaServerManager.ParsePreferredVulkanDevice(listDevicesOutput));

        // End-to-end Vulkan spawn passes --device Vulkan1
        config.LocalLlmBackend = LocalLlmBackend.Vulkan;
        LlamaLaunchSpec? capturedVulkanSpec = null;

        await using var manager = new LlamaServerManager(
            paths,
            assetManager,
            () => config,
            processFactory: (spec, _) =>
            {
                capturedVulkanSpec = spec;
                var server = new LoopbackHttpMockServer(spec.Port, spec.ApiKey);
                _disposables.Add(server);
                return new FakeLlamaServerProcess(4001, () => server.Dispose());
            },
            vulkanDeviceResolver: (_, _) => Task.FromResult<string?>(
                LlamaServerManager.ParsePreferredVulkanDevice(listDevicesOutput)));
        _asyncDisposables.Add(manager);

        await using var lease = await manager.AcquireLeaseAsync();
        Assert.NotNull(capturedVulkanSpec);
        AssertFlagPair(capturedVulkanSpec!.Arguments, "--device", "Vulkan1");
        AssertFlagPair(capturedVulkanSpec.Arguments, "--load-mode", "none");
        AssertFlagPair(capturedVulkanSpec.Arguments, "-fa", "on");
        AssertFlagPair(capturedVulkanSpec.Arguments, "-ctk", "q8_0");
        AssertFlagPair(capturedVulkanSpec.Arguments, "-ctv", "q8_0");
        AssertFlagPair(capturedVulkanSpec.Arguments, "--reasoning-budget", "0");
    }

    [Fact]
    public async Task AcquireLease_FastFailsWithRedactedStderr_WhenProcessExitsBeforeHealthy()
    {
        var (paths, config, _, _, _) = CreateReadyAssetFixture();
        var assetManager = new LocalLlmAssetManager(paths);

        FakeLlamaServerProcess? failedProcess = null;
        await using var manager = new LlamaServerManager(
            paths,
            assetManager,
            () => config,
            processFactory: (spec, _) =>
            {
                failedProcess = new FakeLlamaServerProcess(
                    5001,
                    onKill: null,
                    initiallyExited: true,
                    stderrText: $"error: failed to load model with key {spec.ApiKey}");
                return failedProcess;
            });
        _asyncDisposables.Add(manager);

        var sw = Stopwatch.StartNew();
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => manager.AcquireLeaseAsync());
        sw.Stop();

        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(5), $"Expected fast fail on exited process, took {sw.Elapsed}");
        Assert.NotNull(failedProcess);
        Assert.True(failedProcess!.Disposed);
        Assert.Contains("failed to load model", ex.Message, StringComparison.Ordinal);
        Assert.Contains("[REDACTED]", ex.Message, StringComparison.Ordinal);
    }

    private static void AssertFlagPair(IReadOnlyList<string> args, string flag, string expectedValue)
    {
        for (var i = 0; i < args.Count - 1; i++)
        {
            if (string.Equals(args[i], flag, StringComparison.Ordinal))
            {
                Assert.Equal(expectedValue, args[i + 1]);
                return;
            }
        }

        Assert.Fail($"Expected flag '{flag} {expectedValue}' in [{string.Join(", ", args)}].");
    }

    private sealed class FakeLlamaServerProcess(
        int processId,
        Action? onKill,
        bool initiallyExited = false,
        string stderrText = "") : ILlamaServerProcess
    {
        private bool _hasExited = initiallyExited;

        public int ProcessId => processId;
        public bool HasExited => _hasExited;
        public bool KillCalled { get; private set; }
        public bool Disposed { get; private set; }

        public Task KillAsync()
        {
            KillCalled = true;
            _hasExited = true;
            onKill?.Invoke();
            return Task.CompletedTask;
        }

        public string ReadStderr() => stderrText;

        public ValueTask DisposeAsync()
        {
            Disposed = true;
            _hasExited = true;
            onKill?.Invoke();
            return ValueTask.CompletedTask;
        }
    }

    private sealed class LoopbackHttpMockServer : IDisposable
    {
        private readonly TcpListener _listener;
        private readonly string _expectedApiKey;
        private readonly Func<string?, string, (int StatusCode, string ContentType, string Body)>? _onChatRequest;
        private readonly CancellationTokenSource _cts = new();
        private readonly Task _acceptLoop;
        private int _disposed;

        public LoopbackHttpMockServer(
            int port,
            string expectedApiKey,
            Func<string?, string, (int StatusCode, string ContentType, string Body)>? onChatRequest = null)
        {
            _expectedApiKey = expectedApiKey;
            _onChatRequest = onChatRequest;
            _listener = new TcpListener(IPAddress.Loopback, port);
            _listener.Start();
            _acceptLoop = Task.Run(() => AcceptLoopAsync(_cts.Token));
        }

        private async Task AcceptLoopAsync(CancellationToken ct)
        {
            while (!ct.IsCancellationRequested)
            {
                TcpClient? client = null;
                try
                {
                    client = await _listener.AcceptTcpClientAsync(ct).ConfigureAwait(false);
                    _ = Task.Run(() => HandleClientAsync(client, ct), ct);
                }
                catch (OperationCanceledException)
                {
                    client?.Dispose();
                    break;
                }
                catch (ObjectDisposedException)
                {
                    client?.Dispose();
                    break;
                }
                catch (SocketException)
                {
                    client?.Dispose();
                    break;
                }
            }
        }

        private async Task HandleClientAsync(TcpClient client, CancellationToken ct)
        {
            using (client)
            {
                await using var stream = client.GetStream();
                var buffer = new byte[64 * 1024];
                var received = new MemoryStream();
                var headerEnd = -1;
                var contentLength = 0;

                while (!ct.IsCancellationRequested)
                {
                    var read = await stream.ReadAsync(buffer, ct).ConfigureAwait(false);
                    if (read == 0)
                    {
                        return;
                    }

                    received.Write(buffer, 0, read);
                    var raw = Encoding.ASCII.GetString(received.GetBuffer(), 0, (int)received.Length);
                    if (headerEnd < 0)
                    {
                        headerEnd = raw.IndexOf("\r\n\r\n", StringComparison.Ordinal);
                        if (headerEnd >= 0)
                        {
                            foreach (var line in raw[..headerEnd].Split("\r\n"))
                            {
                                if (line.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase) &&
                                    int.TryParse(line["Content-Length:".Length..].Trim(), out var len))
                                {
                                    contentLength = len;
                                }
                            }
                        }
                    }

                    if (headerEnd >= 0 && received.Length >= headerEnd + 4 + contentLength)
                    {
                        break;
                    }
                }

                var fullBytes = received.ToArray();
                var headerText = Encoding.ASCII.GetString(fullBytes, 0, headerEnd);
                var headerLines = headerText.Split("\r\n");
                var requestParts = headerLines[0].Split(' ');
                var path = requestParts.Length > 1 ? requestParts[1] : "/";
                string? authHeader = null;
                foreach (var line in headerLines.Skip(1))
                {
                    if (line.StartsWith("Authorization:", StringComparison.OrdinalIgnoreCase))
                    {
                        authHeader = line["Authorization:".Length..].Trim();
                        break;
                    }
                }

                var bodyText = contentLength > 0
                    ? Encoding.UTF8.GetString(fullBytes, headerEnd + 4, contentLength)
                    : string.Empty;

                int statusCode;
                string contentType;
                string responseBody;

                if (string.Equals(path, "/health", StringComparison.Ordinal))
                {
                    if (!string.Equals(authHeader, $"Bearer {_expectedApiKey}", StringComparison.Ordinal))
                    {
                        statusCode = 401;
                        contentType = "application/json";
                        responseBody = "{\"error\":\"unauthorized\"}";
                    }
                    else
                    {
                        statusCode = 200;
                        contentType = "application/json";
                        responseBody = "{\"status\":\"ok\"}";
                    }
                }
                else if (string.Equals(path, "/v1/chat/completions", StringComparison.Ordinal) && _onChatRequest is not null)
                {
                    (statusCode, contentType, responseBody) = _onChatRequest(authHeader, bodyText);
                }
                else
                {
                    statusCode = 404;
                    contentType = "application/json";
                    responseBody = "{\"error\":\"not found\"}";
                }

                var bodyBytes = Encoding.UTF8.GetBytes(responseBody);
                var statusText = statusCode switch
                {
                    200 => "OK",
                    401 => "Unauthorized",
                    404 => "Not Found",
                    _ => "Error"
                };
                var responseHeader =
                    $"HTTP/1.1 {statusCode} {statusText}\r\n" +
                    $"Content-Type: {contentType}; charset=utf-8\r\n" +
                    $"Content-Length: {bodyBytes.Length}\r\n" +
                    "Connection: close\r\n\r\n";
                var headerBytes = Encoding.ASCII.GetBytes(responseHeader);
                await stream.WriteAsync(headerBytes, ct).ConfigureAwait(false);
                await stream.WriteAsync(bodyBytes, ct).ConfigureAwait(false);
                await stream.FlushAsync(ct).ConfigureAwait(false);
            }
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            _cts.Cancel();
            try { _listener.Stop(); } catch { }
            try { _acceptLoop.Wait(500); } catch { }
            _cts.Dispose();
        }
    }
}
