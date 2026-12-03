using System.Diagnostics;
using System.IO.MemoryMappedFiles;
using System.IO.Pipes;
using EdgeSense.Core.Config;
using EdgeSense.Core.Ipc;
using EdgeSense.Core.Paths;
using Xunit;

namespace EdgeSense.Core.Tests;

public sealed class AiWorkerIpcTests : IDisposable
{
    private readonly List<string> _tempRoots = new();
    private readonly List<Process> _trackedProcesses = new();

    private string CreateTempRoot(bool createMarker = true)
    {
        var root = Path.Combine(@"E:\Project\temp-builds", "aiworker-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        if (createMarker)
        {
            File.WriteAllText(Path.Combine(root, EdgeSensePaths.RootMarkerFileName), "EdgeSense");
        }

        _tempRoots.Add(root);
        return root;
    }

    private T TrackProcess<T>(T process) where T : Process
    {
        _trackedProcesses.Add(process);
        return process;
    }

    public void Dispose()
    {
        foreach (var process in _trackedProcesses)
        {
            try
            {
                if (!process.HasExited)
                {
                    process.Kill(entireProcessTree: true);
                    process.WaitForExit(3000);
                }
            }
            catch
            {
                // Best-effort process cleanup in test teardown.
            }
            finally
            {
                process.Dispose();
            }
        }

        foreach (var root in _tempRoots)
        {
            for (var attempt = 0; attempt < 5; attempt++)
            {
                try
                {
                    if (Directory.Exists(root))
                    {
                        Directory.Delete(root, recursive: true);
                    }

                    break;
                }
                catch (IOException) when (attempt < 4)
                {
                    Thread.Sleep(100);
                }
                catch (UnauthorizedAccessException) when (attempt < 4)
                {
                    Thread.Sleep(100);
                }
            }
        }
    }

    private static string ResolveWorkerExePath()
    {
        var inBase = Path.Combine(AppContext.BaseDirectory, "EdgeSense.AiWorker.exe");
        if (File.Exists(inBase) &&
            File.Exists(Path.ChangeExtension(inBase, ".dll")) &&
            File.Exists(Path.ChangeExtension(inBase, ".runtimeconfig.json")))
        {
            return inBase;
        }

        var current = new DirectoryInfo(AppContext.BaseDirectory);
        while (current is not null)
        {
            if (File.Exists(Path.Combine(current.FullName, "EdgeSense.sln")))
            {
                var config = AppContext.BaseDirectory.Contains(
                    $"{Path.DirectorySeparatorChar}Release{Path.DirectorySeparatorChar}",
                    StringComparison.OrdinalIgnoreCase)
                    ? "Release"
                    : "Debug";

                var candidate = Path.Combine(
                    current.FullName,
                    "src",
                    "EdgeSense.AiWorker",
                    "bin",
                    config,
                    "net10.0-windows",
                    "EdgeSense.AiWorker.exe");
                if (File.Exists(candidate))
                {
                    return candidate;
                }
            }

            current = current.Parent;
        }

        throw new FileNotFoundException("Could not locate built EdgeSense.AiWorker.exe for integration tests.");
    }

    [Fact]
    public async Task WorkerAutoExits_OnIdleTimeout_AndWhenParentProcessExits()
    {
        using var testCts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var root = CreateTempRoot(createMarker: true);
        var paths = new EdgeSensePaths(root);
        paths.EnsureCreated();
        var workerExe = ResolveWorkerExePath();

        // 1. Idle timeout auto-exit + explicit ShutdownIfRunningAsync + transparent respawn
        await using (var client = new AiWorkerClient(paths, () => 2, workerExeOverride: workerExe, extraStubArg: true))
        {
            Assert.Null(client.CurrentWorkerPid);

            var pingOk = await client.PingAsync(testCts.Token);
            Assert.True(pingOk);

            var firstPid = client.CurrentWorkerPid;
            Assert.NotNull(firstPid);

            using (var proc = Process.GetProcessById(firstPid.Value))
            {
                Assert.False(proc.HasExited);
            }

            // Wait past the 2-second idle timeout; worker should auto-exit cleanly.
            await Task.Delay(TimeSpan.FromMilliseconds(3200), testCts.Token);

            var exited = await WaitForPidExitAsync(firstPid.Value, TimeSpan.FromSeconds(2), testCts.Token);
            Assert.True(exited, $"Expected idle worker PID {firstPid.Value} to exit after idle timeout.");
            Assert.Null(client.CurrentWorkerPid);

            // Transparent respawn on next request
            Assert.True(await client.PingAsync(testCts.Token));
            var secondPid = client.CurrentWorkerPid;
            Assert.NotNull(secondPid);
            Assert.NotEqual(firstPid.Value, secondPid.Value);

            // Explicit shutdown stops worker immediately
            await client.ShutdownIfRunningAsync(testCts.Token);
            Assert.Null(client.CurrentWorkerPid);
            Assert.True(
                await WaitForPidExitAsync(secondPid.Value, TimeSpan.FromSeconds(3), testCts.Token),
                $"Expected worker PID {secondPid.Value} to exit on ShutdownIfRunningAsync.");
        }

        // 2. Parent PID watchdog: worker exits promptly when parent process exits
        using var dummyParent = TrackProcess(Process.Start(new ProcessStartInfo
        {
            FileName = "cmd.exe",
            Arguments = "/c \"ping -n 3 127.0.0.1 > nul\"",
            UseShellExecute = false,
            CreateNoWindow = true
        })!);

        var parentWatchPipe = $"EdgeSense.Test.ParentWatch.{Guid.NewGuid():N}";
        using var watchedWorker = TrackProcess(StartWorkerProcess(
            workerExe,
            paths,
            parentWatchPipe,
            dummyParent.Id,
            idleSec: 60,
            ocrStub: true,
            redirectStderr: true,
            out var watchedStderr));

        using (var pipe = await ConnectPipeAsync(parentWatchPipe, TimeSpan.FromSeconds(10), testCts.Token))
        {
            var pingResp = await SendRequestAsync(
                pipe,
                new WorkerRequest(Guid.NewGuid().ToString("N"), WorkerCommand.Ping),
                testCts.Token);
            Assert.True(pingResp.Success);
        }

        // Wait for dummy parent to exit naturally, then verify worker exits within ~2s.
        using (var parentExitCts = CancellationTokenSource.CreateLinkedTokenSource(testCts.Token))
        {
            parentExitCts.CancelAfter(TimeSpan.FromSeconds(6));
            await dummyParent.WaitForExitAsync(parentExitCts.Token);
        }

        using (var workerExitCts = CancellationTokenSource.CreateLinkedTokenSource(testCts.Token))
        {
            workerExitCts.CancelAfter(TimeSpan.FromSeconds(3));
            await watchedWorker.WaitForExitAsync(workerExitCts.Token);
        }

        watchedWorker.WaitForExit();
        string workerErrText;
        lock (watchedStderr)
        {
            workerErrText = watchedStderr.ToString();
        }

        Assert.True(watchedWorker.HasExited);
        Assert.True(watchedWorker.ExitCode == 0, $"Expected exit code 0, got {watchedWorker.ExitCode}. Stderr:\n{workerErrText}");

        // 3. Missing edgesense.root fails closed with exit code 2
        var missingRoot = CreateTempRoot(createMarker: false);
        using var badRootWorker = TrackProcess(Process.Start(new ProcessStartInfo
        {
            FileName = workerExe,
            Arguments = $"--root \"{missingRoot}\" --pipe \"EdgeSense.Test.BadRoot.{Guid.NewGuid():N}\"",
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardError = true
        })!);

        using (var exitCts = CancellationTokenSource.CreateLinkedTokenSource(testCts.Token))
        {
            exitCts.CancelAfter(TimeSpan.FromSeconds(5));
            await badRootWorker.WaitForExitAsync(exitCts.Token);
        }

        var stderr = await badRootWorker.StandardError.ReadToEndAsync(testCts.Token);
        Assert.Equal(2, badRootWorker.ExitCode);
        Assert.False(string.IsNullOrWhiteSpace(stderr));
    }

    [Fact]
    public async Task WorkerProcesses_RawBgraSharedMemory_AndValidatesBounds()
    {
        using var testCts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var root = CreateTempRoot(createMarker: true);
        var paths = new EdgeSensePaths(root);
        paths.EnsureCreated();
        var workerExe = ResolveWorkerExePath();

        // 1. End-to-end RunOcrAsync via AiWorkerClient with synthesized 64x32 BGRA32 frame
        const int width = 64;
        const int height = 32;
        const int stride = width * 4;
        var bgraPixels = new byte[stride * height];
        for (var i = 0; i < bgraPixels.Length; i += 4)
        {
            bgraPixels[i] = 0x10;
            bgraPixels[i + 1] = 0x20;
            bgraPixels[i + 2] = 0x30;
            bgraPixels[i + 3] = 0xFF;
        }

        await using (var client = new AiWorkerClient(paths, () => 30, workerExeOverride: workerExe, extraStubArg: true))
        {
            var result = await client.RunOcrAsync(
                bgraPixels,
                width,
                height,
                stride,
                OcrDevicePreference.Auto,
                testCts.Token);

            Assert.Equal(width, result.ImageWidthPx);
            Assert.Equal(height, result.ImageHeightPx);
            Assert.Equal("Stub", result.DeviceUsed);
            Assert.Empty(result.Lines);

            // Client-side validation checks
            await Assert.ThrowsAnyAsync<ArgumentException>(() =>
                client.RunOcrAsync(bgraPixels, 0, height, stride, OcrDevicePreference.Auto, testCts.Token));
            await Assert.ThrowsAnyAsync<ArgumentException>(() =>
                client.RunOcrAsync(bgraPixels, width, height, stride - 4, OcrDevicePreference.Auto, testCts.Token));
            await Assert.ThrowsAnyAsync<ArgumentException>(() =>
                client.RunOcrAsync(bgraPixels.AsMemory(0, bgraPixels.Length - 1), width, height, stride, OcrDevicePreference.Auto, testCts.Token));

            await client.ShutdownIfRunningAsync(testCts.Token);
        }

        // 2. Direct pipe verification: no leaked MMF handle + server-side bounds validation
        var pipeName = $"EdgeSense.Test.Bounds.{Guid.NewGuid():N}";
        using var worker = TrackProcess(StartWorkerProcess(
            workerExe,
            paths,
            pipeName,
            Environment.ProcessId,
            idleSec: 30,
            ocrStub: true));

        using var pipe = await ConnectPipeAsync(pipeName, TimeSpan.FromSeconds(10), testCts.Token);

        // Verify MMF is released immediately after worker processes RunOcr
        var probeShmName = $"EdgeSense_Frame_{Guid.NewGuid():N}";
        using (var mmf = MemoryMappedFile.CreateNew(probeShmName, bgraPixels.Length))
        {
            using (var view = mmf.CreateViewStream(0, bgraPixels.Length, MemoryMappedFileAccess.Write))
            {
                await view.WriteAsync(bgraPixels, testCts.Token);
            }

            var okResp = await SendRequestAsync(
                pipe,
                new WorkerRequest(
                    Guid.NewGuid().ToString("N"),
                    WorkerCommand.RunOcr,
                    new OcrFrameTransport(
                        probeShmName,
                        width,
                        height,
                        stride,
                        WorkerProtocol.PixelFormatBgra32,
                        bgraPixels.Length,
                        OcrDevicePreference.Auto)),
                testCts.Token);

            Assert.True(okResp.Success, okResp.Error);
            Assert.NotNull(okResp.OcrResult);
            Assert.Equal(width, okResp.OcrResult.ImageWidthPx);
            Assert.Equal(height, okResp.OcrResult.ImageHeightPx);
        }

        // Client disposed mmf; if worker leaked its handle, OpenExisting would succeed.
        Assert.Throws<FileNotFoundException>(() =>
            MemoryMappedFile.OpenExisting(probeShmName, MemoryMappedFileRights.Read));

        // Server-side validation checks
        var invalidFrames = new OcrFrameTransport?[]
        {
            null,
            new(probeShmName, width, height, stride, "RGB24", bgraPixels.Length, OcrDevicePreference.Auto),
            new(probeShmName, width, height, stride - 4, WorkerProtocol.PixelFormatBgra32, bgraPixels.Length, OcrDevicePreference.Auto),
            new(probeShmName, width, height, stride, WorkerProtocol.PixelFormatBgra32, bgraPixels.Length - 1, OcrDevicePreference.Auto),
            new(@"Local\EdgeSense_BadName", width, height, stride, WorkerProtocol.PixelFormatBgra32, bgraPixels.Length, OcrDevicePreference.Auto),
            new(probeShmName, 0, height, 4, WorkerProtocol.PixelFormatBgra32, 4, OcrDevicePreference.Auto),
            new(probeShmName, 16385, 1, 16385 * 4, WorkerProtocol.PixelFormatBgra32, 16385 * 4, OcrDevicePreference.Auto),
            new($"EdgeSense_Frame_Missing_{Guid.NewGuid():N}", width, height, stride, WorkerProtocol.PixelFormatBgra32, bgraPixels.Length, OcrDevicePreference.Auto)
        };

        foreach (var badFrame in invalidFrames)
        {
            var errResp = await SendRequestAsync(
                pipe,
                new WorkerRequest(Guid.NewGuid().ToString("N"), WorkerCommand.RunOcr, badFrame),
                testCts.Token);

            Assert.False(errResp.Success);
            Assert.False(string.IsNullOrWhiteSpace(errResp.Error));
        }

        // Clean Shutdown over pipe
        var shutdownResp = await SendRequestAsync(
            pipe,
            new WorkerRequest(Guid.NewGuid().ToString("N"), WorkerCommand.Shutdown),
            testCts.Token);
        Assert.True(shutdownResp.Success);

        using var exitCts = CancellationTokenSource.CreateLinkedTokenSource(testCts.Token);
        exitCts.CancelAfter(TimeSpan.FromSeconds(5));
        await worker.WaitForExitAsync(exitCts.Token);
        Assert.Equal(0, worker.ExitCode);
    }

    [Fact]
    public async Task DenseOcrResult_OverOnePointFiveMegabytes_RoundTripsOverWorkerNamedPipe()
    {
        using var testCts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var root = CreateTempRoot(createMarker: true);
        var paths = new EdgeSensePaths(root);
        paths.EnsureCreated();
        var workerExe = ResolveWorkerExePath();

        const int width = 3200;
        const int height = 2000;
        const int stride = width * 4;
        var bgraPixels = new byte[stride * height];

        var pipeName = $"EdgeSense.Test.DenseOcr.{Guid.NewGuid():N}";
        using var worker = TrackProcess(StartWorkerProcess(
            workerExe,
            paths,
            pipeName,
            Environment.ProcessId,
            idleSec: 30,
            stubFlag: "--ocr-stub-dense"));

        var shmName = $"EdgeSense_DenseFrame_{Guid.NewGuid():N}";
        using (var mmf = MemoryMappedFile.CreateNew(shmName, bgraPixels.Length))
        {
            using var pipe = await ConnectPipeAsync(pipeName, TimeSpan.FromSeconds(10), testCts.Token);
            var req = new WorkerRequest(
                Guid.NewGuid().ToString("N"),
                WorkerCommand.RunOcr,
                new OcrFrameTransport(
                    shmName,
                    width,
                    height,
                    stride,
                    WorkerProtocol.PixelFormatBgra32,
                    bgraPixels.Length,
                    OcrDevicePreference.Auto));

            var resp = await SendRequestAsync(pipe, req, testCts.Token);
            Assert.True(resp.Success, resp.Error);
            Assert.NotNull(resp.OcrResult);
            Assert.Equal(width, resp.OcrResult.ImageWidthPx);
            Assert.Equal(height, resp.OcrResult.ImageHeightPx);
            Assert.Equal(250, resp.OcrResult.Lines.Count);
            Assert.Equal(22_500, resp.OcrResult.Lines.Sum(static l => l.Chars.Count));

            var encodedBytes = WorkerProtocol.SerializeResponseToUtf8Bytes(resp);
            Assert.True(
                encodedBytes.Length > 1_572_864,
                $"Expected dense OCR IPC response > 1.5 MB (1,572,864 bytes), got {encodedBytes.Length} bytes.");
        }

        using (var shutdownPipe = await ConnectPipeAsync(pipeName, TimeSpan.FromSeconds(5), testCts.Token))
        {
            var shutdownResp = await SendRequestAsync(
                shutdownPipe,
                new WorkerRequest(Guid.NewGuid().ToString("N"), WorkerCommand.Shutdown),
                testCts.Token);
            Assert.True(shutdownResp.Success);
        }

        using var exitCts = CancellationTokenSource.CreateLinkedTokenSource(testCts.Token);
        exitCts.CancelAfter(TimeSpan.FromSeconds(5));
        await worker.WaitForExitAsync(exitCts.Token);
        Assert.Equal(0, worker.ExitCode);
    }

    [Fact]
    public async Task OversizedOcrResponse_ReturnsStructuredError_WithoutDroppingWorkerPipe()
    {
        using var testCts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var root = CreateTempRoot(createMarker: true);
        var paths = new EdgeSensePaths(root);
        paths.EnsureCreated();
        var workerExe = ResolveWorkerExePath();

        const int width = 64;
        const int height = 32;
        const int stride = width * 4;
        var bgraPixels = new byte[stride * height];

        var pipeName = $"EdgeSense.Test.OversizeOcr.{Guid.NewGuid():N}";
        using var worker = TrackProcess(StartWorkerProcess(
            workerExe,
            paths,
            pipeName,
            Environment.ProcessId,
            idleSec: 30,
            stubFlag: "--ocr-stub-oversize"));

        var shmName = $"EdgeSense_OversizeFrame_{Guid.NewGuid():N}";
        using (var mmf = MemoryMappedFile.CreateNew(shmName, bgraPixels.Length))
        {
            using var pipe = await ConnectPipeAsync(pipeName, TimeSpan.FromSeconds(10), testCts.Token);
            var req = new WorkerRequest(
                Guid.NewGuid().ToString("N"),
                WorkerCommand.RunOcr,
                new OcrFrameTransport(
                    shmName,
                    width,
                    height,
                    stride,
                    WorkerProtocol.PixelFormatBgra32,
                    bgraPixels.Length,
                    OcrDevicePreference.Auto));

            var errResp = await SendRequestAsync(pipe, req, testCts.Token);
            Assert.False(errResp.Success);
            Assert.Null(errResp.OcrResult);
            Assert.False(string.IsNullOrWhiteSpace(errResp.Error));
            Assert.Contains("exceeded", errResp.Error, StringComparison.OrdinalIgnoreCase);

            // Pipe remains usable on the same worker instance for subsequent requests.
            var pingResp = await SendRequestAsync(
                pipe,
                new WorkerRequest(Guid.NewGuid().ToString("N"), WorkerCommand.Ping),
                testCts.Token);
            Assert.True(pingResp.Success);

            var shutdownResp = await SendRequestAsync(
                pipe,
                new WorkerRequest(Guid.NewGuid().ToString("N"), WorkerCommand.Shutdown),
                testCts.Token);
            Assert.True(shutdownResp.Success);
        }

        using var exitCts = CancellationTokenSource.CreateLinkedTokenSource(testCts.Token);
        exitCts.CancelAfter(TimeSpan.FromSeconds(5));
        await worker.WaitForExitAsync(exitCts.Token);
        Assert.Equal(0, worker.ExitCode);
    }

    [Fact]
    public void WorkerProtocol_SerializesAndDeserializes_AudioAndEmbeddingPayloads()
    {
        var audioReq = new WorkerRequest(
            "req-audio-1",
            WorkerCommand.SeparateVocals,
            AudioSeparation: new AudioSeparationTransport(
                "EdgeSense_AudioIn_1",
                "EdgeSense_AudioOut_1",
                44100,
                2,
                4096,
                4096L * 2 * sizeof(float),
                OcrDevicePreference.Auto));

        var audioReqJson = WorkerProtocol.SerializeRequest(audioReq);
        var audioReqRoundtrip = WorkerProtocol.DeserializeRequest(audioReqJson);
        Assert.NotNull(audioReqRoundtrip);
        Assert.Equal(WorkerCommand.SeparateVocals, audioReqRoundtrip.Command);
        Assert.NotNull(audioReqRoundtrip.AudioSeparation);
        Assert.Equal(44100, audioReqRoundtrip.AudioSeparation.SampleRate);
        Assert.Equal(2, audioReqRoundtrip.AudioSeparation.Channels);
        Assert.Equal(4096, audioReqRoundtrip.AudioSeparation.SampleCountPerChannel);

        var audioResp = new WorkerResponse(
            "req-audio-1",
            true,
            AudioSeparationResult: new AudioSeparationResult(
                44100,
                2,
                4096,
                4096L * 2 * sizeof(float),
                "Intel Arc 140T",
                12.5));

        var audioRespRoundtrip = WorkerProtocol.DeserializeResponse(WorkerProtocol.SerializeResponse(audioResp));
        Assert.NotNull(audioRespRoundtrip);
        Assert.True(audioRespRoundtrip.Success);
        Assert.NotNull(audioRespRoundtrip.AudioSeparationResult);
        Assert.Equal("Intel Arc 140T", audioRespRoundtrip.AudioSeparationResult.DeviceLabel);

        var embReq = new WorkerRequest(
            "req-emb-1",
            WorkerCommand.ComputeEmbeddings,
            EmbeddingRequest: new EmbeddingBatchRequest(
                ["上周存的报销发票", "hello world"],
                EmbeddingDevicePreference.AutoNpuFirst,
                IsQuery: true));

        var embReqRoundtrip = WorkerProtocol.DeserializeRequest(WorkerProtocol.SerializeRequest(embReq));
        Assert.NotNull(embReqRoundtrip);
        Assert.Equal(WorkerCommand.ComputeEmbeddings, embReqRoundtrip.Command);
        Assert.NotNull(embReqRoundtrip.EmbeddingRequest);
        Assert.Equal(2, embReqRoundtrip.EmbeddingRequest.Texts.Count);
        Assert.Equal(EmbeddingDevicePreference.AutoNpuFirst, embReqRoundtrip.EmbeddingRequest.DevicePreference);
        Assert.True(embReqRoundtrip.EmbeddingRequest.IsQuery);

        var vec = new float[512];
        vec[0] = 1.0f;
        var embResp = new WorkerResponse(
            "req-emb-1",
            true,
            EmbeddingResult: new EmbeddingBatchResult(
                "bge-small-zh-v1.5",
                512,
                "Intel(R) AI Boost (NPU)",
                8.2,
                [vec]));

        var embRespRoundtrip = WorkerProtocol.DeserializeResponse(WorkerProtocol.SerializeResponse(embResp));
        Assert.NotNull(embRespRoundtrip);
        Assert.True(embRespRoundtrip.Success);
        Assert.NotNull(embRespRoundtrip.EmbeddingResult);
        Assert.Equal(512, embRespRoundtrip.EmbeddingResult.Dimensions);
        Assert.Single(embRespRoundtrip.EmbeddingResult.Vectors);
        Assert.Equal(1.0f, embRespRoundtrip.EmbeddingResult.Vectors[0][0]);
    }

    [Fact]
    public async Task WorkerProcesses_SeparateVocals_SharedMemoryRoundtrip_AndValidatesBounds()
    {
        using var testCts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var root = CreateTempRoot(createMarker: true);
        var paths = new EdgeSensePaths(root);
        paths.EnsureCreated();
        var workerExe = ResolveWorkerExePath();

        const int sampleRate = 44100;
        const int channels = 2;
        const int sampleCount = 4096;
        var inputPcm = new float[sampleCount * channels];
        for (var i = 0; i < sampleCount; i++)
        {
            inputPcm[i * 2] = MathF.Sin(2f * MathF.PI * 440f * i / sampleRate);
            inputPcm[i * 2 + 1] = MathF.Cos(2f * MathF.PI * 880f * i / sampleRate);
        }

        await using (var client = new AiWorkerClient(
            paths,
            () => 30,
            workerExeOverride: workerExe,
            extraStubArg: true,
            extraArgs: ["--audio-stub"]))
        {
            var (instrumental, metadata) = await client.SeparateVocalsAsync(
                inputPcm,
                sampleRate,
                channels,
                OcrDevicePreference.Auto,
                testCts.Token);

            Assert.Equal(sampleRate, metadata.SampleRate);
            Assert.Equal(channels, metadata.Channels);
            Assert.Equal(sampleCount, metadata.SampleCountPerChannel);
            Assert.Equal((long)inputPcm.Length * sizeof(float), metadata.ByteLength);
            Assert.Equal("Stub", metadata.DeviceLabel);
            Assert.Equal(inputPcm.Length, instrumental.Length);
            for (var i = 0; i < inputPcm.Length; i++)
            {
                Assert.Equal(inputPcm[i], instrumental[i], 5);
            }

            // Client-side validation checks
            await Assert.ThrowsAnyAsync<ArgumentException>(() =>
                client.SeparateVocalsAsync(inputPcm, 0, channels, OcrDevicePreference.Auto, testCts.Token));
            await Assert.ThrowsAnyAsync<ArgumentException>(() =>
                client.SeparateVocalsAsync(inputPcm, sampleRate, 1, OcrDevicePreference.Auto, testCts.Token));
            await Assert.ThrowsAnyAsync<ArgumentException>(() =>
                client.SeparateVocalsAsync(Array.Empty<float>(), sampleRate, channels, OcrDevicePreference.Auto, testCts.Token));
            await Assert.ThrowsAnyAsync<ArgumentException>(() =>
                client.SeparateVocalsAsync(inputPcm.AsMemory(0, inputPcm.Length - 1), sampleRate, channels, OcrDevicePreference.Auto, testCts.Token));

            var oversized = new float[(64 * 1024 * 1024 / sizeof(float)) + 2];
            await Assert.ThrowsAnyAsync<ArgumentException>(() =>
                client.SeparateVocalsAsync(oversized, sampleRate, channels, OcrDevicePreference.Auto, testCts.Token));

            await client.ShutdownIfRunningAsync(testCts.Token);
        }

        // Direct pipe verification: no leaked MMF handles + server-side validation
        var pipeName = $"EdgeSense.Test.AudioBounds.{Guid.NewGuid():N}";
        using var worker = TrackProcess(StartWorkerProcess(
            workerExe,
            paths,
            pipeName,
            Environment.ProcessId,
            idleSec: 30,
            stubFlag: "--audio-stub"));

        using var pipe = await ConnectPipeAsync(pipeName, TimeSpan.FromSeconds(10), testCts.Token);

        var inShm = $"EdgeSense_AudioIn_{Guid.NewGuid():N}";
        var outShm = $"EdgeSense_AudioOut_{Guid.NewGuid():N}";
        var byteLen = (long)inputPcm.Length * sizeof(float);

        using (var inMmf = MemoryMappedFile.CreateNew(inShm, byteLen))
        using (var outMmf = MemoryMappedFile.CreateNew(outShm, byteLen))
        {
            using (var view = inMmf.CreateViewStream(0, byteLen, MemoryMappedFileAccess.Write))
            {
                view.Write(System.Runtime.InteropServices.MemoryMarshal.AsBytes(inputPcm.AsSpan()));
            }

            var okResp = await SendRequestAsync(
                pipe,
                new WorkerRequest(
                    Guid.NewGuid().ToString("N"),
                    WorkerCommand.SeparateVocals,
                    AudioSeparation: new AudioSeparationTransport(
                        inShm,
                        outShm,
                        sampleRate,
                        channels,
                        sampleCount,
                        byteLen,
                        OcrDevicePreference.Auto)),
                testCts.Token);

            Assert.True(okResp.Success, okResp.Error);
            Assert.NotNull(okResp.AudioSeparationResult);
        }

        Assert.Throws<FileNotFoundException>(() =>
            MemoryMappedFile.OpenExisting(inShm, MemoryMappedFileRights.Read));
        Assert.Throws<FileNotFoundException>(() =>
            MemoryMappedFile.OpenExisting(outShm, MemoryMappedFileRights.Read));

        var invalidTransports = new AudioSeparationTransport?[]
        {
            null,
            new(inShm, outShm, 0, channels, sampleCount, byteLen, OcrDevicePreference.Auto),
            new(inShm, outShm, sampleRate, 1, sampleCount, sampleCount * sizeof(float), OcrDevicePreference.Auto),
            new(inShm, outShm, sampleRate, channels, sampleCount, byteLen - 4, OcrDevicePreference.Auto),
            new(@"Local\BadIn", outShm, sampleRate, channels, sampleCount, byteLen, OcrDevicePreference.Auto),
            new(inShm, @"Local\BadOut", sampleRate, channels, sampleCount, byteLen, OcrDevicePreference.Auto),
            new(inShm, inShm, sampleRate, channels, sampleCount, byteLen, OcrDevicePreference.Auto),
            new($"EdgeSense_AudioMissing_{Guid.NewGuid():N}", outShm, sampleRate, channels, sampleCount, byteLen, OcrDevicePreference.Auto)
        };

        foreach (var bad in invalidTransports)
        {
            var errResp = await SendRequestAsync(
                pipe,
                new WorkerRequest(Guid.NewGuid().ToString("N"), WorkerCommand.SeparateVocals, AudioSeparation: bad),
                testCts.Token);
            Assert.False(errResp.Success);
            Assert.False(string.IsNullOrWhiteSpace(errResp.Error));
        }

        var shutdownResp = await SendRequestAsync(
            pipe,
            new WorkerRequest(Guid.NewGuid().ToString("N"), WorkerCommand.Shutdown),
            testCts.Token);
        Assert.True(shutdownResp.Success);

        using var exitCts = CancellationTokenSource.CreateLinkedTokenSource(testCts.Token);
        exitCts.CancelAfter(TimeSpan.FromSeconds(5));
        await worker.WaitForExitAsync(exitCts.Token);
        Assert.Equal(0, worker.ExitCode);
    }

    [Fact]
    public async Task WorkerProcesses_ComputeEmbeddings_Roundtrip_ValidatesBounds_AndSetsOvCacheDir()
    {
        using var testCts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var root = CreateTempRoot(createMarker: true);
        var paths = new EdgeSensePaths(root);
        paths.EnsureCreated();
        var workerExe = ResolveWorkerExePath();

        await using var client = new AiWorkerClient(
            paths,
            () => 30,
            workerExeOverride: workerExe,
            extraStubArg: true,
            extraArgs: ["--embedding-stub"]);

        var startInfo = client.BuildWorkerStartInfo("test-pipe");
        Assert.Equal(paths.OpenVinoCacheDir, startInfo.Environment["OV_CACHE_DIR"]);
        Assert.Equal(paths.CacheDir, startInfo.Environment["TEMP"]);
        Assert.Equal(paths.CacheDir, startInfo.Environment["TMP"]);

        var texts = new[] { "上周存的报销发票", "EdgeSense NPU semantic search" };
        var result = await client.ComputeEmbeddingsAsync(
            texts,
            EmbeddingDevicePreference.AutoNpuFirst,
            isQuery: true,
            testCts.Token);

        Assert.Equal("bge-small-zh-v1.5", result.ModelId);
        Assert.Equal(512, result.Dimensions);
        Assert.Equal("Stub", result.DeviceLabel);
        Assert.Equal(2, result.Vectors.Count);
        foreach (var vector in result.Vectors)
        {
            Assert.Equal(512, vector.Length);
            var norm = MathF.Sqrt(vector.Sum(static v => v * v));
            Assert.InRange(norm, 0.999f, 1.001f);
        }

        await Assert.ThrowsAnyAsync<ArgumentException>(() =>
            client.ComputeEmbeddingsAsync(Array.Empty<string>(), EmbeddingDevicePreference.AutoNpuFirst, false, testCts.Token));
        await Assert.ThrowsAnyAsync<ArgumentException>(() =>
            client.ComputeEmbeddingsAsync(Enumerable.Repeat("x", 65).ToArray(), EmbeddingDevicePreference.AutoNpuFirst, false, testCts.Token));
        await Assert.ThrowsAnyAsync<ArgumentException>(() =>
            client.ComputeEmbeddingsAsync(new string[] { "ok", null! }, EmbeddingDevicePreference.AutoNpuFirst, false, testCts.Token));

        await client.ShutdownIfRunningAsync(testCts.Token);
    }

    private static Process StartWorkerProcess(
        string workerExe,
        EdgeSensePaths paths,
        string pipeName,
        int parentPid,
        int idleSec,
        bool ocrStub = false,
        string? stubFlag = null) =>
        StartWorkerProcess(
            workerExe,
            paths,
            pipeName,
            parentPid,
            idleSec,
            stubFlag ?? (ocrStub ? "--ocr-stub" : null),
            redirectStderr: false,
            out _);

    private static Process StartWorkerProcess(
        string workerExe,
        EdgeSensePaths paths,
        string pipeName,
        int parentPid,
        int idleSec,
        bool ocrStub,
        bool redirectStderr,
        out System.Text.StringBuilder stderrBuffer) =>
        StartWorkerProcess(
            workerExe,
            paths,
            pipeName,
            parentPid,
            idleSec,
            ocrStub ? "--ocr-stub" : null,
            redirectStderr,
            out stderrBuffer);

    private static Process StartWorkerProcess(
        string workerExe,
        EdgeSensePaths paths,
        string pipeName,
        int parentPid,
        int idleSec,
        string? stubFlag,
        bool redirectStderr,
        out System.Text.StringBuilder stderrBuffer)
    {
        var psi = new ProcessStartInfo
        {
            FileName = workerExe,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardError = redirectStderr
        };
        psi.ArgumentList.Add("--root");
        psi.ArgumentList.Add(paths.RootDir);
        psi.ArgumentList.Add("--pipe");
        psi.ArgumentList.Add(pipeName);
        psi.ArgumentList.Add("--parent-pid");
        psi.ArgumentList.Add(parentPid.ToString());
        psi.ArgumentList.Add("--idle-sec");
        psi.ArgumentList.Add(idleSec.ToString());
        if (!string.IsNullOrWhiteSpace(stubFlag))
        {
            psi.ArgumentList.Add(stubFlag);
        }

        psi.Environment["TEMP"] = paths.CacheDir;
        psi.Environment["TMP"] = paths.CacheDir;
        psi.Environment["OV_CACHE_DIR"] = paths.CacheDir;
        psi.Environment["CUDA_CACHE_PATH"] = paths.CacheDir;
        psi.Environment["XDG_CACHE_HOME"] = paths.CacheDir;
        psi.Environment["HF_HOME"] = paths.CacheDir;

        var buffer = new System.Text.StringBuilder();
        stderrBuffer = buffer;
        var proc = new Process { StartInfo = psi };
        if (redirectStderr)
        {
            proc.ErrorDataReceived += (_, e) =>
            {
                if (e.Data is not null)
                {
                    lock (buffer)
                    {
                        buffer.AppendLine(e.Data);
                    }
                }
            };
        }

        if (!proc.Start())
        {
            proc.Dispose();
            throw new InvalidOperationException("Failed to start EdgeSense.AiWorker.");
        }

        if (redirectStderr)
        {
            proc.BeginErrorReadLine();
        }

        return proc;
    }

    private static async Task<NamedPipeClientStream> ConnectPipeAsync(
        string pipeName,
        TimeSpan timeout,
        CancellationToken ct)
    {
        var deadline = Environment.TickCount64 + (long)timeout.TotalMilliseconds;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var pipe = new NamedPipeClientStream(
                ".",
                pipeName,
                PipeDirection.InOut,
                PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            try
            {
                var remainingMs = (int)Math.Clamp(deadline - Environment.TickCount64, 50, 1000);
                await pipe.ConnectAsync(remainingMs, ct);
                return pipe;
            }
            catch (TimeoutException)
            {
                await pipe.DisposeAsync();
            }
            catch (IOException)
            {
                await pipe.DisposeAsync();
            }

            if (Environment.TickCount64 >= deadline)
            {
                throw new TimeoutException($"Timed out connecting to named pipe '{pipeName}'.");
            }

            await Task.Delay(50, ct);
        }
    }

    private static async Task<WorkerResponse> SendRequestAsync(
        Stream pipe,
        WorkerRequest request,
        CancellationToken ct)
    {
        var payload = WorkerProtocol.SerializeRequestToUtf8Bytes(request);
        await WorkerProtocol.WriteMessageAsync(pipe, payload, ct);
        var respBytes = await WorkerProtocol.ReadMessageAsync(pipe, ct);
        Assert.NotNull(respBytes);
        var resp = WorkerProtocol.DeserializeResponse(respBytes);
        Assert.NotNull(resp);
        Assert.Equal(request.RequestId, resp.RequestId);
        return resp;
    }

    private static async Task<bool> WaitForPidExitAsync(int pid, TimeSpan timeout, CancellationToken ct)
    {
        var deadline = Environment.TickCount64 + (long)timeout.TotalMilliseconds;
        while (true)
        {
            try
            {
                using var proc = Process.GetProcessById(pid);
                if (proc.HasExited)
                {
                    return true;
                }
            }
            catch (ArgumentException)
            {
                return true;
            }
            catch (InvalidOperationException)
            {
                return true;
            }

            if (Environment.TickCount64 >= deadline)
            {
                return false;
            }

            await Task.Delay(100, ct);
        }
    }
}
