using System.Diagnostics;
using System.Globalization;
using System.IO.MemoryMappedFiles;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Text;
using EdgeSense.Core.Config;
using EdgeSense.Core.Ocr;
using EdgeSense.Core.Paths;

namespace EdgeSense.Core.Ipc;

/// <summary>
/// Manages the on-demand <c>EdgeSense.AiWorker.exe</c> child process, serializing Named Pipe
/// + <see cref="MemoryMappedFile"/> IPC and enforcing zero-C:-drive worker cache environment variables.
/// </summary>
public sealed class AiWorkerClient : IAsyncDisposable
{
    private const int MaxDimensionPx = 16384;
    private const long MaxFrameBytes = 128L * 1024 * 1024;
    private static readonly TimeSpan PipeConnectTimeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan ShutdownWaitTimeout = TimeSpan.FromSeconds(3);

    private readonly EdgeSensePaths _paths;
    private readonly Func<int> _idleTimeoutSeconds;
    private readonly string? _workerExeOverride;
    private readonly bool _extraStubArg;
    private readonly IReadOnlyList<string>? _extraArgs;
    private readonly SemaphoreSlim _ioLock = new(1, 1);

    private Process? _workerProcess;
    private string? _pipeName;
    private StringBuilder? _workerStderr;
    private int _disposed;

    private bool IsDisposed => Volatile.Read(ref _disposed) != 0;

    public AiWorkerClient(
        EdgeSensePaths paths,
        Func<int> idleTimeoutSeconds,
        string? workerExeOverride = null,
        bool extraStubArg = false,
        IReadOnlyList<string>? extraArgs = null)
    {
        ArgumentNullException.ThrowIfNull(paths);
        ArgumentNullException.ThrowIfNull(idleTimeoutSeconds);

        _paths = paths;
        _idleTimeoutSeconds = idleTimeoutSeconds;
        _workerExeOverride = workerExeOverride;
        _extraStubArg = extraStubArg;
        _extraArgs = extraArgs;
    }

    public int? CurrentWorkerPid
    {
        get
        {
            var proc = Volatile.Read(ref _workerProcess);
            if (proc is null || HasProcessExited(proc))
            {
                return null;
            }

            try
            {
                return proc.Id;
            }
            catch (InvalidOperationException)
            {
                return null;
            }
        }
    }

    public async Task<bool> PingAsync(CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(IsDisposed, this);

        await _ioLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(IsDisposed, this);
            var request = new WorkerRequest(Guid.NewGuid().ToString("N"), WorkerCommand.Ping);
            var response = await SendRequestWithAutoSpawnAsync(request, ct).ConfigureAwait(false);
            return response.Success;
        }
        finally
        {
            _ioLock.Release();
        }
    }

    public async Task<OcrDocumentResult> RunOcrAsync(
        ReadOnlyMemory<byte> bgraPixels,
        int widthPx,
        int heightPx,
        int strideBytes,
        OcrDevicePreference devicePreference,
        CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(IsDisposed, this);

        if (widthPx is < 1 or > MaxDimensionPx)
        {
            throw new ArgumentOutOfRangeException(nameof(widthPx), $"WidthPx must be between 1 and {MaxDimensionPx}.");
        }

        if (heightPx is < 1 or > MaxDimensionPx)
        {
            throw new ArgumentOutOfRangeException(nameof(heightPx), $"HeightPx must be between 1 and {MaxDimensionPx}.");
        }

        var minStride = (long)widthPx * 4;
        if (strideBytes < minStride)
        {
            throw new ArgumentOutOfRangeException(nameof(strideBytes), $"StrideBytes must be at least {minStride}.");
        }

        var requiredBytes = (long)strideBytes * heightPx;
        if (requiredBytes > int.MaxValue || bgraPixels.Length < requiredBytes)
        {
            throw new ArgumentException(
                $"Pixel buffer length {bgraPixels.Length} is smaller than required {requiredBytes} bytes.",
                nameof(bgraPixels));
        }

        if (bgraPixels.Length > MaxFrameBytes)
        {
            throw new ArgumentOutOfRangeException(
                nameof(bgraPixels),
                $"Pixel buffer length {bgraPixels.Length} exceeds maximum {MaxFrameBytes} bytes.");
        }

        await _ioLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(IsDisposed, this);
            var shmName = $"EdgeSense_Frame_{Guid.NewGuid():N}";
            using var mmf = MemoryMappedFile.CreateNew(shmName, bgraPixels.Length);
            using (var view = mmf.CreateViewStream(0, bgraPixels.Length, MemoryMappedFileAccess.Write))
            {
                await view.WriteAsync(bgraPixels, ct).ConfigureAwait(false);
                await view.FlushAsync(ct).ConfigureAwait(false);
            }

            var frame = new OcrFrameTransport(
                shmName,
                widthPx,
                heightPx,
                strideBytes,
                WorkerProtocol.PixelFormatBgra32,
                bgraPixels.Length,
                devicePreference);

            var request = new WorkerRequest(Guid.NewGuid().ToString("N"), WorkerCommand.RunOcr, frame);
            var response = await SendRequestWithAutoSpawnAsync(request, ct).ConfigureAwait(false);
            if (!response.Success || response.OcrResult is null)
            {
                throw new InvalidOperationException(
                    string.IsNullOrWhiteSpace(response.Error)
                        ? "AI worker failed to process OCR frame."
                        : response.Error);
            }

            return response.OcrResult;
        }
        finally
        {
            _ioLock.Release();
        }
    }

    public async Task<(float[] InstrumentalPcm, AudioSeparationResult Metadata)> SeparateVocalsAsync(
        ReadOnlyMemory<float> interleavedPcm,
        int sampleRate,
        int channels,
        OcrDevicePreference devicePreference,
        CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(IsDisposed, this);

        if (sampleRate <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(sampleRate), "SampleRate must be positive.");
        }

        if (channels != 2)
        {
            throw new ArgumentOutOfRangeException(nameof(channels), "Channels must be 2 (stereo interleaved PCM).");
        }

        if (interleavedPcm.IsEmpty || interleavedPcm.Length % channels != 0)
        {
            throw new ArgumentException(
                "Interleaved PCM buffer must be non-empty and a multiple of channel count (2).",
                nameof(interleavedPcm));
        }

        var byteLength = (long)interleavedPcm.Length * sizeof(float);
        if (byteLength > WorkerProtocol.MaxAudioBytes)
        {
            throw new ArgumentOutOfRangeException(
                nameof(interleavedPcm),
                $"Audio buffer byte length {byteLength} exceeds maximum {WorkerProtocol.MaxAudioBytes} bytes.");
        }

        var sampleCountPerChannel = interleavedPcm.Length / channels;

        await _ioLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(IsDisposed, this);

            var guid = Guid.NewGuid().ToString("N");
            var inputShmName = $"EdgeSense_AudioIn_{guid}";
            var outputShmName = $"EdgeSense_AudioOut_{guid}";

            using var inputMmf = MemoryMappedFile.CreateNew(inputShmName, byteLength);
            using var outputMmf = MemoryMappedFile.CreateNew(outputShmName, byteLength);

            using (var inView = inputMmf.CreateViewStream(0, byteLength, MemoryMappedFileAccess.Write))
            {
                inView.Write(MemoryMarshal.AsBytes(interleavedPcm.Span));
                inView.Flush();
            }

            var transport = new AudioSeparationTransport(
                inputShmName,
                outputShmName,
                sampleRate,
                channels,
                sampleCountPerChannel,
                byteLength,
                devicePreference);

            var request = new WorkerRequest(
                Guid.NewGuid().ToString("N"),
                WorkerCommand.SeparateVocals,
                AudioSeparation: transport);

            var response = await SendRequestWithAutoSpawnAsync(request, ct).ConfigureAwait(false);
            if (!response.Success || response.AudioSeparationResult is null)
            {
                throw new InvalidOperationException(
                    string.IsNullOrWhiteSpace(response.Error)
                        ? "AI worker failed to process audio vocal separation."
                        : response.Error);
            }

            var instrumentalPcm = GC.AllocateUninitializedArray<float>(interleavedPcm.Length);
            using (var outView = outputMmf.CreateViewStream(0, byteLength, MemoryMappedFileAccess.Read))
            {
                outView.ReadExactly(MemoryMarshal.AsBytes(instrumentalPcm.AsSpan()));
            }

            return (instrumentalPcm, response.AudioSeparationResult);
        }
        finally
        {
            _ioLock.Release();
        }
    }

    public async Task<EmbeddingBatchResult> ComputeEmbeddingsAsync(
        IReadOnlyList<string> texts,
        EmbeddingDevicePreference devicePreference,
        bool isQuery = false,
        CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(IsDisposed, this);
        ArgumentNullException.ThrowIfNull(texts);

        if (texts.Count is < 1 or > WorkerProtocol.MaxEmbeddingBatchSize)
        {
            throw new ArgumentOutOfRangeException(
                nameof(texts),
                $"Texts batch size {texts.Count} must be between 1 and {WorkerProtocol.MaxEmbeddingBatchSize}.");
        }

        for (var i = 0; i < texts.Count; i++)
        {
            if (texts[i] is null)
            {
                throw new ArgumentException("Texts batch must not contain null entries.", nameof(texts));
            }
        }

        await _ioLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(IsDisposed, this);

            var request = new WorkerRequest(
                Guid.NewGuid().ToString("N"),
                WorkerCommand.ComputeEmbeddings,
                EmbeddingRequest: new EmbeddingBatchRequest(texts, devicePreference, isQuery));

            var response = await SendRequestWithAutoSpawnAsync(request, ct).ConfigureAwait(false);
            if (!response.Success || response.EmbeddingResult is null)
            {
                throw new InvalidOperationException(
                    string.IsNullOrWhiteSpace(response.Error)
                        ? "AI worker failed to compute embeddings."
                        : response.Error);
            }

            return response.EmbeddingResult;
        }
        finally
        {
            _ioLock.Release();
        }
    }

    public async Task ShutdownIfRunningAsync(CancellationToken ct = default)
    {
        if (IsDisposed)
        {
            return;
        }

        await _ioLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (IsDisposed)
            {
                return;
            }

            await ShutdownCoreAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _ioLock.Release();
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        using var disposeCts = new CancellationTokenSource(ShutdownWaitTimeout);
        await _ioLock.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        try
        {
            await ShutdownCoreAsync(disposeCts.Token).ConfigureAwait(false);
        }
        catch
        {
            CleanupDeadWorker();
        }
        finally
        {
            _ioLock.Release();
            _ioLock.Dispose();
        }
    }

    private async Task ShutdownCoreAsync(CancellationToken ct)
    {
        var proc = _workerProcess;
        var pipeName = _pipeName;
        if (proc is null)
        {
            _pipeName = null;
            return;
        }

        try
        {
            if (!HasProcessExited(proc) && !string.IsNullOrWhiteSpace(pipeName))
            {
                try
                {
                    using var shutdownCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    shutdownCts.CancelAfter(ShutdownWaitTimeout);
                    var req = new WorkerRequest(Guid.NewGuid().ToString("N"), WorkerCommand.Shutdown);
                    await SendOverPipeAsync(pipeName, proc, req, TimeSpan.FromSeconds(2), shutdownCts.Token)
                        .ConfigureAwait(false);
                }
                catch
                {
                    // Fall through to process wait/kill if graceful IPC shutdown fails.
                }

                if (!HasProcessExited(proc))
                {
                    try
                    {
                        using var waitCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                        waitCts.CancelAfter(ShutdownWaitTimeout);
                        await proc.WaitForExitAsync(waitCts.Token).ConfigureAwait(false);
                    }
                    catch
                    {
                        // Kill below if wait timed out or was cancelled.
                    }
                }

                if (!HasProcessExited(proc))
                {
                    try
                    {
                        proc.Kill(entireProcessTree: true);
                        proc.WaitForExit(1000);
                    }
                    catch
                    {
                        // Best-effort kill.
                    }
                }
            }
        }
        finally
        {
            CleanupDeadWorker();
        }
    }

    private async Task<WorkerResponse> SendRequestWithAutoSpawnAsync(WorkerRequest request, CancellationToken ct)
    {
        var spawnedFresh = false;
        if (_workerProcess is null || HasProcessExited(_workerProcess) || string.IsNullOrWhiteSpace(_pipeName))
        {
            CleanupDeadWorker();
            SpawnWorkerProcess();
            spawnedFresh = true;
        }

        try
        {
            return await SendOverPipeAsync(_pipeName!, _workerProcess!, request, PipeConnectTimeout, ct)
                .ConfigureAwait(false);
        }
        catch (Exception ex) when (!spawnedFresh && !ct.IsCancellationRequested && (ex is IOException or TimeoutException))
        {
            // Worker likely exited on idle timeout between the liveness check and pipe connect; respawn once.
            CleanupDeadWorker();
            SpawnWorkerProcess();
            return await SendOverPipeAsync(_pipeName!, _workerProcess!, request, PipeConnectTimeout, ct)
                .ConfigureAwait(false);
        }
    }

    private async Task<WorkerResponse> SendOverPipeAsync(
        string pipeName,
        Process workerProcess,
        WorkerRequest request,
        TimeSpan connectTimeout,
        CancellationToken ct)
    {
        using var pipe = await ConnectPipeAsync(pipeName, workerProcess, connectTimeout, ct).ConfigureAwait(false);
        var payload = WorkerProtocol.SerializeRequestToUtf8Bytes(request);
        await WorkerProtocol.WriteMessageAsync(pipe, payload, ct).ConfigureAwait(false);

        var responseBytes = await WorkerProtocol.ReadMessageAsync(pipe, ct).ConfigureAwait(false)
            ?? throw new EndOfStreamException("AI worker closed the IPC pipe before sending a response.");

        return WorkerProtocol.DeserializeResponse(responseBytes)
            ?? throw new InvalidDataException("AI worker returned an empty response payload.");
    }

    private async Task<NamedPipeClientStream> ConnectPipeAsync(
        string pipeName,
        Process workerProcess,
        TimeSpan timeout,
        CancellationToken ct)
    {
        var deadline = Environment.TickCount64 + (long)timeout.TotalMilliseconds;
        while (true)
        {
            ct.ThrowIfCancellationRequested();

            if (HasProcessExited(workerProcess))
            {
                var stderr = ReadWorkerStderr();
                throw new IOException(
                    string.IsNullOrWhiteSpace(stderr)
                        ? $"EdgeSense.AiWorker exited unexpectedly with code {SafeGetExitCode(workerProcess)}."
                        : $"EdgeSense.AiWorker exited unexpectedly with code {SafeGetExitCode(workerProcess)}: {stderr}");
            }

            var pipe = new NamedPipeClientStream(
                ".",
                pipeName,
                PipeDirection.InOut,
                PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            try
            {
                var remainingMs = (int)Math.Clamp(deadline - Environment.TickCount64, 50, 1000);
                await pipe.ConnectAsync(remainingMs, ct).ConfigureAwait(false);
                return pipe;
            }
            catch (TimeoutException)
            {
                await pipe.DisposeAsync().ConfigureAwait(false);
            }
            catch (IOException)
            {
                await pipe.DisposeAsync().ConfigureAwait(false);
            }

            if (Environment.TickCount64 >= deadline)
            {
                throw new TimeoutException($"Timed out connecting to AI worker pipe '{pipeName}'.");
            }

            await Task.Delay(50, ct).ConfigureAwait(false);
        }
    }

    private void SpawnWorkerProcess()
    {
        _paths.EnsureCreated();
        var pipeName = $"EdgeSense.AiWorker.{Environment.ProcessId}.{Guid.NewGuid():N}";
        var psi = BuildWorkerStartInfo(pipeName);

        var stderrBuffer = new StringBuilder();
        var process = new Process { StartInfo = psi };
        process.ErrorDataReceived += (_, e) =>
        {
            if (e.Data is null)
            {
                return;
            }

            lock (stderrBuffer)
            {
                if (stderrBuffer.Length < 4096)
                {
                    stderrBuffer.AppendLine(e.Data);
                }
            }
        };

        if (!process.Start())
        {
            process.Dispose();
            throw new InvalidOperationException($"Failed to start '{psi.FileName}'.");
        }

        process.BeginErrorReadLine();
        Volatile.Write(ref _workerStderr, stderrBuffer);
        _pipeName = pipeName;
        Volatile.Write(ref _workerProcess, process);
    }

    internal ProcessStartInfo BuildWorkerStartInfo(string pipeName)
    {
        var exePath = ResolveWorkerExePath();
        var idleSec = Math.Clamp(_idleTimeoutSeconds(), 1, 3600);

        var psi = new ProcessStartInfo
        {
            FileName = exePath,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardError = true
        };

        psi.ArgumentList.Add("--root");
        psi.ArgumentList.Add(_paths.RootDir);
        psi.ArgumentList.Add("--pipe");
        psi.ArgumentList.Add(pipeName);
        psi.ArgumentList.Add("--parent-pid");
        psi.ArgumentList.Add(Environment.ProcessId.ToString(CultureInfo.InvariantCulture));
        psi.ArgumentList.Add("--idle-sec");
        psi.ArgumentList.Add(idleSec.ToString(CultureInfo.InvariantCulture));
        if (_extraStubArg)
        {
            psi.ArgumentList.Add("--ocr-stub");
        }

        if (_extraArgs is not null)
        {
            foreach (var arg in _extraArgs)
            {
                if (!string.IsNullOrWhiteSpace(arg))
                {
                    psi.ArgumentList.Add(arg);
                }
            }
        }

        // Enforce zero-C:-drive policy on all worker runtime and AI framework cache directories.
        psi.Environment["TEMP"] = _paths.CacheDir;
        psi.Environment["TMP"] = _paths.CacheDir;
        psi.Environment["OV_CACHE_DIR"] = _paths.OpenVinoCacheDir;
        psi.Environment["CUDA_CACHE_PATH"] = _paths.CacheDir;
        psi.Environment["XDG_CACHE_HOME"] = _paths.CacheDir;
        psi.Environment["HF_HOME"] = _paths.CacheDir;

        return psi;
    }

    private string ResolveWorkerExePath()
    {
        if (!string.IsNullOrWhiteSpace(_workerExeOverride))
        {
            var fullOverride = Path.GetFullPath(_workerExeOverride);
            if (!File.Exists(fullOverride))
            {
                throw new FileNotFoundException($"Configured EdgeSense.AiWorker executable not found at '{fullOverride}'.", fullOverride);
            }

            return fullOverride;
        }

        var inBaseDir = Path.Combine(AppContext.BaseDirectory, "EdgeSense.AiWorker.exe");
        if (IsRunnableWorkerExe(inBaseDir))
        {
            return inBaseDir;
        }

        var inAppDir = Path.Combine(_paths.AppDir, "EdgeSense.AiWorker.exe");
        if (IsRunnableWorkerExe(inAppDir))
        {
            return inAppDir;
        }

        var current = new DirectoryInfo(AppContext.BaseDirectory);
        while (current is not null)
        {
            if (File.Exists(Path.Combine(current.FullName, "EdgeSense.sln")))
            {
                var preferredConfig = AppContext.BaseDirectory.Contains(
                    $"{Path.DirectorySeparatorChar}Release{Path.DirectorySeparatorChar}",
                    StringComparison.OrdinalIgnoreCase)
                    ? "Release"
                    : "Debug";

                foreach (var config in new[] { preferredConfig, "Debug", "Release" })
                {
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
            }

            current = current.Parent;
        }

        throw new FileNotFoundException(
            $"Could not locate EdgeSense.AiWorker.exe in '{AppContext.BaseDirectory}' or '{_paths.AppDir}'.");
    }

    private static bool IsRunnableWorkerExe(string exePath) =>
        File.Exists(exePath) &&
        File.Exists(Path.ChangeExtension(exePath, ".dll")) &&
        File.Exists(Path.ChangeExtension(exePath, ".runtimeconfig.json"));

    private void CleanupDeadWorker()
    {
        var proc = Interlocked.Exchange(ref _workerProcess, null);
        _pipeName = null;
        Volatile.Write(ref _workerStderr, null);
        if (proc is not null)
        {
            try
            {
                if (!HasProcessExited(proc))
                {
                    proc.Kill(entireProcessTree: true);
                }
            }
            catch
            {
                // Best-effort cleanup.
            }
            finally
            {
                proc.Dispose();
            }
        }
    }

    private string? ReadWorkerStderr()
    {
        var buffer = Volatile.Read(ref _workerStderr);
        if (buffer is null)
        {
            return null;
        }

        lock (buffer)
        {
            return buffer.ToString().Trim();
        }
    }

    private static bool HasProcessExited(Process process)
    {
        try
        {
            return process.HasExited;
        }
        catch (InvalidOperationException)
        {
            return true;
        }
    }

    private static int SafeGetExitCode(Process process)
    {
        try
        {
            return process.ExitCode;
        }
        catch
        {
            return -1;
        }
    }
}
