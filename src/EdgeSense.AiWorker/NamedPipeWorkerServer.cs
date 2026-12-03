using System.ComponentModel;
using System.Diagnostics;
using System.IO.MemoryMappedFiles;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Text.Json;
using EdgeSense.Core.Ipc;
using EdgeSense.Core.Ocr;
using EdgeSense.Core.Semantic;

namespace EdgeSense.AiWorker;

/// <summary>
/// Named Pipe + <see cref="MemoryMappedFile"/> IPC server hosting on-demand AI inference
/// with idle self-termination and parent-process watchdogs.
/// </summary>
public sealed class NamedPipeWorkerServer
{
    public const int MaxDimensionPx = 16384;
    public const long MaxFrameBytes = 128L * 1024 * 1024;
    private static readonly TimeSpan WatchdogPollInterval = TimeSpan.FromMilliseconds(200);

    private readonly string _pipeName;
    private readonly TimeSpan _idleTimeout;
    private readonly int? _parentPid;
    private readonly Func<OcrFrameTransport, ReadOnlyMemory<byte>, CancellationToken, Task<OcrDocumentResult>> _ocrHandler;
    private readonly Func<AudioSeparationTransport, ReadOnlyMemory<float>, CancellationToken, Task<(float[] InstrumentalPcm, AudioSeparationResult Metadata)>> _separateVocalsHandler;
    private readonly Func<EmbeddingBatchRequest, CancellationToken, Task<EmbeddingBatchResult>> _embeddingHandler;

    public NamedPipeWorkerServer(
        string pipeName,
        TimeSpan idleTimeout,
        int? parentPid,
        Func<OcrFrameTransport, ReadOnlyMemory<byte>, CancellationToken, Task<OcrDocumentResult>>? ocrHandler = null,
        Func<AudioSeparationTransport, ReadOnlyMemory<float>, CancellationToken, Task<(float[] InstrumentalPcm, AudioSeparationResult Metadata)>>? separateVocalsHandler = null,
        Func<EmbeddingBatchRequest, CancellationToken, Task<EmbeddingBatchResult>>? embeddingHandler = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(pipeName);
        if (idleTimeout <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(idleTimeout), "Idle timeout must be positive.");
        }

        _pipeName = pipeName;
        _idleTimeout = idleTimeout;
        _parentPid = parentPid;
        _ocrHandler = ocrHandler ?? DefaultStubHandler;
        _separateVocalsHandler = separateVocalsHandler ?? DefaultAudioStubHandler;
        _embeddingHandler = embeddingHandler ?? DefaultEmbeddingStubHandler;
    }

    public async Task RunAsync(CancellationToken ct = default)
    {
        using var parentProcess = TryOpenParentProcess(_parentPid, out var parentAlreadyDead);
        if (parentAlreadyDead)
        {
            return;
        }

        using var shutdownCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var lastActivityMs = Environment.TickCount64;
        var activeRequests = 0;

        var watchdogTask = MonitorWatchdogsAsync(
            parentProcess,
            () => Volatile.Read(ref activeRequests),
            () => Volatile.Read(ref lastActivityMs),
            shutdownCts);

        NamedPipeServerStream? pipe = null;
        CancellationTokenRegistration cancelPipeReg = default;
        try
        {
            var shutdownRequested = false;

            while (!shutdownCts.Token.IsCancellationRequested && !shutdownRequested)
            {
                if (pipe is null)
                {
                    pipe = CreatePipeServerStream();
                    cancelPipeReg = shutdownCts.Token.Register(
                        static state =>
                        {
                            try
                            {
                                ((NamedPipeServerStream)state!).Dispose();
                            }
                            catch
                            {
                                // Best-effort abort of pending pipe waits on shutdown.
                            }
                        },
                        pipe);
                }

                try
                {
                    await pipe.WaitForConnectionAsync(shutdownCts.Token).ConfigureAwait(false);
                }
                catch (Exception ex) when ((ex is OperationCanceledException or ObjectDisposedException or IOException) && shutdownCts.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception ex) when (ex is IOException or InvalidDataException)
                {
                    cancelPipeReg.Dispose();
                    cancelPipeReg = default;
                    pipe.Dispose();
                    pipe = null;
                    continue;
                }

                try
                {
                    shutdownRequested = await ProcessConnectionAsync(
                        pipe,
                        () =>
                        {
                            Interlocked.Increment(ref activeRequests);
                            Volatile.Write(ref lastActivityMs, Environment.TickCount64);
                        },
                        () =>
                        {
                            Volatile.Write(ref lastActivityMs, Environment.TickCount64);
                            Interlocked.Decrement(ref activeRequests);
                        },
                        shutdownCts.Token).ConfigureAwait(false);
                }
                catch (Exception ex) when ((ex is OperationCanceledException or ObjectDisposedException or IOException) && shutdownCts.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception ex) when (ex is IOException or InvalidDataException)
                {
                    cancelPipeReg.Dispose();
                    cancelPipeReg = default;
                    pipe.Dispose();
                    pipe = null;
                    continue;
                }
                finally
                {
                    if (pipe is not null && !shutdownRequested && !shutdownCts.IsCancellationRequested)
                    {
                        try
                        {
                            if (pipe.IsConnected)
                            {
                                pipe.Disconnect();
                            }
                        }
                        catch (Exception ex) when (ex is ObjectDisposedException or InvalidOperationException or IOException)
                        {
                            cancelPipeReg.Dispose();
                            cancelPipeReg = default;
                            pipe.Dispose();
                            pipe = null;
                        }
                    }
                }
            }
        }
        finally
        {
            shutdownCts.Cancel();
            cancelPipeReg.Dispose();
            pipe?.Dispose();
            try
            {
                await watchdogTask.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // Expected on shutdown.
            }
        }
    }

    private NamedPipeServerStream CreatePipeServerStream() =>
        new(
            _pipeName,
            PipeDirection.InOut,
            maxNumberOfServerInstances: 1,
            PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);

    private async Task<bool> ProcessConnectionAsync(
        NamedPipeServerStream pipe,
        Action onRequestStarted,
        Action onRequestCompleted,
        CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            byte[]? payload;
            try
            {
                payload = await WorkerProtocol.ReadMessageAsync(pipe, WorkerProtocol.MaxRequestBytes, ct).ConfigureAwait(false);
            }
            catch (EndOfStreamException)
            {
                return false;
            }

            if (payload is null)
            {
                return false;
            }

            onRequestStarted();
            try
            {
                WorkerRequest? request;
                try
                {
                    request = WorkerProtocol.DeserializeRequest(payload);
                }
                catch (JsonException ex)
                {
                    await SendResponseAsync(
                        pipe,
                        new WorkerResponse(string.Empty, false, Error: $"Malformed request JSON: {ex.Message}"),
                        ct).ConfigureAwait(false);
                    continue;
                }

                if (request is null)
                {
                    await SendResponseAsync(
                        pipe,
                        new WorkerResponse(string.Empty, false, Error: "Empty worker request."),
                        ct).ConfigureAwait(false);
                    continue;
                }

                var (response, shouldShutdown) = await HandleRequestAsync(request, ct).ConfigureAwait(false);
                await SendResponseAsync(pipe, response, ct).ConfigureAwait(false);

                if (shouldShutdown)
                {
                    return true;
                }
            }
            finally
            {
                onRequestCompleted();
            }
        }

        return false;
    }

    private async Task<(WorkerResponse Response, bool ShouldShutdown)> HandleRequestAsync(
        WorkerRequest request,
        CancellationToken ct)
    {
        switch (request.Command)
        {
            case WorkerCommand.Ping:
                return (new WorkerResponse(request.RequestId, true), false);

            case WorkerCommand.Shutdown:
                return (new WorkerResponse(request.RequestId, true), true);

            case WorkerCommand.RunOcr:
                try
                {
                    var result = await ExecuteRunOcrAsync(request.OcrFrame, ct).ConfigureAwait(false);
                    return (new WorkerResponse(request.RequestId, true, result), false);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    return (new WorkerResponse(request.RequestId, false, Error: ex.Message), false);
                }

            case WorkerCommand.SeparateVocals:
                try
                {
                    var result = await ExecuteSeparateVocalsAsync(request.AudioSeparation, ct).ConfigureAwait(false);
                    return (new WorkerResponse(request.RequestId, true, AudioSeparationResult: result), false);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    return (new WorkerResponse(request.RequestId, false, Error: ex.Message), false);
                }

            case WorkerCommand.ComputeEmbeddings:
                try
                {
                    var result = await ExecuteComputeEmbeddingsAsync(request.EmbeddingRequest, ct).ConfigureAwait(false);
                    return (new WorkerResponse(request.RequestId, true, EmbeddingResult: result), false);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    return (new WorkerResponse(request.RequestId, false, Error: ex.Message), false);
                }

            default:
                return (new WorkerResponse(request.RequestId, false, Error: $"Unsupported command '{request.Command}'."), false);
        }
    }

    private async Task<AudioSeparationResult> ExecuteSeparateVocalsAsync(
        AudioSeparationTransport? audio,
        CancellationToken ct)
    {
        ValidateAudioSeparation(audio);

        var floatCount = audio!.SampleCountPerChannel * audio.Channels;
        var inputPcm = GC.AllocateUninitializedArray<float>(floatCount);

        using (var inMmf = MemoryMappedFile.OpenExisting(audio.InputSharedMemoryName, MemoryMappedFileRights.Read))
        using (var inView = inMmf.CreateViewStream(0, audio.ByteLength, MemoryMappedFileAccess.Read))
        {
            inView.ReadExactly(MemoryMarshal.AsBytes(inputPcm.AsSpan()));
        }

        var (instrumentalPcm, metadata) = await _separateVocalsHandler(audio, inputPcm, ct).ConfigureAwait(false);
        if (instrumentalPcm.Length != floatCount)
        {
            throw new InvalidOperationException(
                $"Vocal separation handler returned {instrumentalPcm.Length} floats, expected {floatCount}.");
        }

        using (var outMmf = MemoryMappedFile.OpenExisting(audio.OutputSharedMemoryName, MemoryMappedFileRights.ReadWrite))
        using (var outView = outMmf.CreateViewStream(0, audio.ByteLength, MemoryMappedFileAccess.Write))
        {
            outView.Write(MemoryMarshal.AsBytes(instrumentalPcm.AsSpan()));
            outView.Flush();
        }

        return metadata;
    }

    private async Task<EmbeddingBatchResult> ExecuteComputeEmbeddingsAsync(
        EmbeddingBatchRequest? request,
        CancellationToken ct)
    {
        ValidateEmbeddingRequest(request);
        return await _embeddingHandler(request!, ct).ConfigureAwait(false);
    }

    private static void ValidateAudioSeparation(AudioSeparationTransport? audio)
    {
        if (audio is null)
        {
            throw new InvalidDataException("SeparateVocals requires non-null AudioSeparation metadata.");
        }

        if (audio.SampleRate <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(audio), $"SampleRate {audio.SampleRate} must be positive.");
        }

        if (audio.Channels != 2)
        {
            throw new ArgumentOutOfRangeException(nameof(audio), $"Channels {audio.Channels} must be 2 (stereo).");
        }

        if (audio.SampleCountPerChannel <= 0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(audio),
                $"SampleCountPerChannel {audio.SampleCountPerChannel} must be positive.");
        }

        var expectedBytes = (long)audio.SampleCountPerChannel * audio.Channels * sizeof(float);
        if (expectedBytes > int.MaxValue || expectedBytes > WorkerProtocol.MaxAudioBytes)
        {
            throw new ArgumentOutOfRangeException(
                nameof(audio),
                $"Audio byte size {expectedBytes} exceeds maximum allowed {WorkerProtocol.MaxAudioBytes} bytes.");
        }

        if (audio.ByteLength != expectedBytes)
        {
            throw new ArgumentOutOfRangeException(
                nameof(audio),
                $"ByteLength {audio.ByteLength} does not match expected {expectedBytes} bytes.");
        }

        if (string.IsNullOrWhiteSpace(audio.InputSharedMemoryName) || audio.InputSharedMemoryName.Contains('\\'))
        {
            throw new InvalidDataException("InputSharedMemoryName must be non-empty and must not contain '\\'.");
        }

        if (string.IsNullOrWhiteSpace(audio.OutputSharedMemoryName) || audio.OutputSharedMemoryName.Contains('\\'))
        {
            throw new InvalidDataException("OutputSharedMemoryName must be non-empty and must not contain '\\'.");
        }

        if (string.Equals(audio.InputSharedMemoryName, audio.OutputSharedMemoryName, StringComparison.Ordinal))
        {
            throw new InvalidDataException("InputSharedMemoryName and OutputSharedMemoryName must be distinct.");
        }
    }

    private static void ValidateEmbeddingRequest(EmbeddingBatchRequest? request)
    {
        if (request is null)
        {
            throw new InvalidDataException("ComputeEmbeddings requires non-null EmbeddingRequest.");
        }

        if (request.Texts is null || request.Texts.Count is < 1 or > WorkerProtocol.MaxEmbeddingBatchSize)
        {
            throw new ArgumentOutOfRangeException(
                nameof(request),
                $"Texts batch size must be between 1 and {WorkerProtocol.MaxEmbeddingBatchSize}.");
        }

        for (var i = 0; i < request.Texts.Count; i++)
        {
            if (request.Texts[i] is null)
            {
                throw new InvalidDataException("Embedding Texts batch must not contain null entries.");
            }
        }
    }

    private async Task<OcrDocumentResult> ExecuteRunOcrAsync(OcrFrameTransport? frame, CancellationToken ct)
    {
        ValidateFrame(frame);

        byte[] pixelBuffer;
        using (var mmf = MemoryMappedFile.OpenExisting(frame!.SharedMemoryName, MemoryMappedFileRights.Read))
        using (var view = mmf.CreateViewStream(0, frame.ByteLength, MemoryMappedFileAccess.Read))
        {
            pixelBuffer = GC.AllocateUninitializedArray<byte>((int)frame.ByteLength);
            await view.ReadExactlyAsync(pixelBuffer, ct).ConfigureAwait(false);
        }

        return await _ocrHandler(frame, pixelBuffer, ct).ConfigureAwait(false);
    }

    private static void ValidateFrame(OcrFrameTransport? frame)
    {
        if (frame is null)
        {
            throw new InvalidDataException("RunOcr requires non-null OcrFrame metadata.");
        }

        if (frame.WidthPx is < 1 or > MaxDimensionPx)
        {
            throw new ArgumentOutOfRangeException(
                nameof(frame),
                $"WidthPx {frame.WidthPx} is outside allowed range (1..{MaxDimensionPx}).");
        }

        if (frame.HeightPx is < 1 or > MaxDimensionPx)
        {
            throw new ArgumentOutOfRangeException(
                nameof(frame),
                $"HeightPx {frame.HeightPx} is outside allowed range (1..{MaxDimensionPx}).");
        }

        if (!string.Equals(frame.PixelFormat, WorkerProtocol.PixelFormatBgra32, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException(
                $"Unsupported PixelFormat '{frame.PixelFormat}'. Expected '{WorkerProtocol.PixelFormatBgra32}'.");
        }

        var minStride = (long)frame.WidthPx * 4;
        if (frame.StrideBytes < minStride)
        {
            throw new ArgumentOutOfRangeException(
                nameof(frame),
                $"StrideBytes {frame.StrideBytes} must be at least {minStride}.");
        }

        var requiredBytes = (long)frame.StrideBytes * frame.HeightPx;
        if (requiredBytes > int.MaxValue)
        {
            throw new ArgumentOutOfRangeException(nameof(frame), "Frame byte size exceeds Int32.MaxValue.");
        }

        if (frame.ByteLength < requiredBytes)
        {
            throw new ArgumentOutOfRangeException(
                nameof(frame),
                $"ByteLength {frame.ByteLength} must be at least {requiredBytes}.");
        }

        if (frame.ByteLength > MaxFrameBytes)
        {
            throw new ArgumentOutOfRangeException(
                nameof(frame),
                $"ByteLength {frame.ByteLength} exceeds maximum allowed {MaxFrameBytes} bytes.");
        }

        if (string.IsNullOrWhiteSpace(frame.SharedMemoryName) || frame.SharedMemoryName.Contains('\\'))
        {
            throw new InvalidDataException("SharedMemoryName must be non-empty and must not contain '\\'.");
        }
    }

    private static async Task SendResponseAsync(
        NamedPipeServerStream pipe,
        WorkerResponse response,
        CancellationToken ct)
    {
        try
        {
            var bytes = WorkerProtocol.SerializeResponseToUtf8Bytes(response);
            await WorkerProtocol.WriteMessageAsync(pipe, bytes, ct).ConfigureAwait(false);
        }
        catch (InvalidDataException ex)
        {
            var fallback = new WorkerResponse(
                response.RequestId,
                false,
                Error: $"IPC response payload exceeded {WorkerProtocol.MaxMessageBytes} byte limit: {ex.Message}");
            var fallbackBytes = WorkerProtocol.SerializeResponseToUtf8Bytes(fallback);
            await WorkerProtocol.WriteMessageAsync(pipe, fallbackBytes, ct).ConfigureAwait(false);
        }
    }

    private async Task MonitorWatchdogsAsync(
        Process? parentProcess,
        Func<int> getActiveRequests,
        Func<long> getLastActivityMs,
        CancellationTokenSource shutdownCts)
    {
        var idleTimeoutMs = (long)_idleTimeout.TotalMilliseconds;

        while (!shutdownCts.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(WatchdogPollInterval, shutdownCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }

            if (_parentPid is > 0 && !IsParentAlive(_parentPid.Value, parentProcess))
            {
                shutdownCts.Cancel();
                break;
            }

            if (getActiveRequests() == 0)
            {
                var idleElapsedMs = Environment.TickCount64 - getLastActivityMs();
                if (idleElapsedMs >= idleTimeoutMs)
                {
                    shutdownCts.Cancel();
                    break;
                }
            }
        }
    }

    private static Process? TryOpenParentProcess(int? parentPid, out bool alreadyDead)
    {
        alreadyDead = false;
        if (parentPid is not > 0)
        {
            return null;
        }

        try
        {
            var process = Process.GetProcessById(parentPid.Value);
            if (process.HasExited)
            {
                process.Dispose();
                alreadyDead = true;
                return null;
            }

            return process;
        }
        catch (ArgumentException)
        {
            alreadyDead = true;
            return null;
        }
        catch (InvalidOperationException)
        {
            alreadyDead = true;
            return null;
        }
        catch (Win32Exception)
        {
            // Process exists but query handle could not be opened; fall back to PID polling.
            return null;
        }
    }

    private static bool IsParentAlive(int parentPid, Process? trackedParent)
    {
        if (trackedParent is not null)
        {
            try
            {
                return !trackedParent.HasExited;
            }
            catch (InvalidOperationException)
            {
                return false;
            }
            catch (Win32Exception)
            {
                return true;
            }
        }

        try
        {
            using var proc = Process.GetProcessById(parentPid);
            return !proc.HasExited;
        }
        catch (ArgumentException)
        {
            return false;
        }
        catch (InvalidOperationException)
        {
            return false;
        }
        catch (Win32Exception)
        {
            return true;
        }
    }

    private static Task<OcrDocumentResult> DefaultStubHandler(
        OcrFrameTransport frame,
        ReadOnlyMemory<byte> _,
        CancellationToken __) =>
        Task.FromResult(new OcrDocumentResult(
            frame.WidthPx,
            frame.HeightPx,
            "Stub",
            0,
            Array.Empty<OcrLineResult>()));

    private static Task<(float[] InstrumentalPcm, AudioSeparationResult Metadata)> DefaultAudioStubHandler(
        AudioSeparationTransport audio,
        ReadOnlyMemory<float> inputPcm,
        CancellationToken _) =>
        Task.FromResult((
            inputPcm.ToArray(),
            new AudioSeparationResult(
                audio.SampleRate,
                audio.Channels,
                audio.SampleCountPerChannel,
                audio.ByteLength,
                "Stub",
                0)));

    private static Task<EmbeddingBatchResult> DefaultEmbeddingStubHandler(
        EmbeddingBatchRequest request,
        CancellationToken _)
    {
        const int dim = EmbeddingModelManager.EmbeddingDimension;
        var vectors = new List<float[]>(request.Texts.Count);
        foreach (var text in request.Texts)
        {
            var vec = new float[dim];
            var seed = text.Length == 0 ? 1 : text[0];
            vec[0] = 0.8f;
            vec[Math.Abs(seed) % (dim - 1) + 1] = 0.6f;
            vectors.Add(vec);
        }

        return Task.FromResult(new EmbeddingBatchResult(
            EmbeddingModelManager.ModelId,
            dim,
            "Stub",
            0,
            vectors));
    }
}
