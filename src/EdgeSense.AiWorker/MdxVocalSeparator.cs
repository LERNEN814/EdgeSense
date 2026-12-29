using System.Diagnostics;
using EdgeSense.Core.Audio;
using EdgeSense.Core.Config;
using EdgeSense.Core.Ipc;
using EdgeSense.Core.Ocr;
using EdgeSense.Core.Paths;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;

namespace EdgeSense.AiWorker;

/// <summary>
/// Lazy DirectML/CPU MDX-Net vocal-separation engine running <c>UVR-MDX-NET-Inst_HQ_4.onnx</c>
/// on stereo <c>44.1 kHz</c> float32 PCM buffers via 5120-point STFT/iSTFT and 50% overlap-add chunking.
/// </summary>
public sealed partial class MdxVocalSeparator : IDisposable
{
    private static readonly int[] ChunkInputDims = [1, 4, DimF, DimT];

    private readonly BgmModelManager _modelManager;
    private readonly DxgiAdapterSelector _adapterSelector;
    private readonly SemaphoreSlim _sessionLock = new(1, 1);

    private InferenceSession? _session;
    private OcrExecutionTarget? _loadedTarget;
    private OcrExecutionTarget? _loadedRequestedPrimary;
    private bool _disposed;

    public MdxVocalSeparator(
        EdgeSensePaths paths,
        BgmModelManager modelManager,
        DxgiAdapterSelector? adapterSelector = null)
    {
        ArgumentNullException.ThrowIfNull(paths);
        ArgumentNullException.ThrowIfNull(modelManager);

        _modelManager = modelManager;
        _adapterSelector = adapterSelector ?? new DxgiAdapterSelector();
    }

    /// <summary>
    /// Separates instrumental audio from interleaved stereo float32 PCM on the resolved DirectML/CPU target.
    /// </summary>
    public async Task<(float[] InstrumentalPcm, AudioSeparationResult Metadata)> SeparateAsync(
        ReadOnlyMemory<float> interleavedPcm,
        int sampleRate,
        int channels,
        OcrDevicePreference pref,
        CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (sampleRate <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(sampleRate), "SampleRate must be positive.");
        }

        if (channels != 2)
        {
            throw new ArgumentOutOfRangeException(nameof(channels), "Channels must be 2 (stereo).");
        }

        if (interleavedPcm.IsEmpty || interleavedPcm.Length % channels != 0)
        {
            throw new ArgumentException(
                "Interleaved PCM buffer must be non-empty and a multiple of channel count (2).",
                nameof(interleavedPcm));
        }

        var modelPath = _modelManager.ResolvePrimaryModelPath();
        if (string.IsNullOrWhiteSpace(modelPath) || !File.Exists(modelPath))
        {
            var expectedPath = Path.Combine(
                _modelManager.GetAudioModelsDir(),
                BgmModelManager.DefaultCatalog[0].FileName);
            throw new FileNotFoundException(
                $"BGM vocal-separation model is missing or unverified in '{_modelManager.GetAudioModelsDir()}'.",
                expectedPath);
        }

        var sampleCount = interleavedPcm.Length / channels;
        var byteLength = (long)interleavedPcm.Length * sizeof(float);

        await _sessionLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            ct.ThrowIfCancellationRequested();

            var stopwatch = Stopwatch.StartNew();
            var chain = _adapterSelector.ResolveExecutionChain(pref);
            EnsureSessionLoaded(modelPath, chain);

            var activeTarget = _loadedTarget!;

            var left = new float[sampleCount];
            var right = new float[sampleCount];
            var pcmSpan = interleavedPcm.Span;
            for (var i = 0; i < sampleCount; i++)
            {
                left[i] = pcmSpan[i * 2];
                right[i] = pcmSpan[i * 2 + 1];
            }

            ForwardStft(left, out var lReal, out var lImag, out var numFrames);
            ForwardStft(right, out var rReal, out var rImag, out _);

            var (outLReal, outLImag, outRReal, outRImag) = RunChunkedSpectrogramPass(
                lReal,
                lImag,
                rReal,
                rImag,
                numFrames,
                BgmModelManager.DefaultCompensate,
                (chunkInput, consumeOutput) => RunModelChunk(chunkInput, consumeOutput, ct));

            var instLeft = InverseStft(outLReal, outLImag, numFrames, sampleCount);
            var instRight = InverseStft(outRReal, outRImag, numFrames, sampleCount);

            var outputPcm = GC.AllocateUninitializedArray<float>(interleavedPcm.Length);
            for (var i = 0; i < sampleCount; i++)
            {
                outputPcm[i * 2] = instLeft[i];
                outputPcm[i * 2 + 1] = instRight[i];
            }

            stopwatch.Stop();
            var metadata = new AudioSeparationResult(
                sampleRate,
                channels,
                sampleCount,
                byteLength,
                activeTarget.DeviceLabel,
                stopwatch.Elapsed.TotalMilliseconds);

            return (outputPcm, metadata);
        }
        finally
        {
            _sessionLock.Release();
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _sessionLock.Wait();
        try
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            DisposeSession();
        }
        finally
        {
            _sessionLock.Release();
            _sessionLock.Dispose();
        }
    }

    private void RunModelChunk(
        ReadOnlyMemory<float> chunkInput,
        Action<ReadOnlySpan<float>> consumeOutput,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var tensorMemory = System.Runtime.InteropServices.MemoryMarshal.TryGetArray(chunkInput, out var segment) && segment.Array is not null
            ? segment.Array.AsMemory(segment.Offset, segment.Count)
            : chunkInput.ToArray().AsMemory();
        var tensor = new DenseTensor<float>(tensorMemory, ChunkInputDims);

        var inputs = new[] { NamedOnnxValue.CreateFromTensor(BgmModelManager.DefaultInputName, tensor) };

        using var results = _session!.Run(inputs);
        var outTensor = results.First(static r => r.Name == BgmModelManager.DefaultOutputName).AsTensor<float>();
        var span = outTensor is DenseTensor<float> dense
            ? dense.Buffer.Span
            : outTensor.ToArray().AsSpan();
        consumeOutput(span);
    }

    private void EnsureSessionLoaded(string modelPath, IReadOnlyList<OcrExecutionTarget> chain)
    {
        var requestedPrimary = chain[0];
        if (_session is not null && Equals(_loadedRequestedPrimary, requestedPrimary))
        {
            return;
        }

        DisposeSession();

        Exception? lastError = null;
        foreach (var target in chain)
        {
            InferenceSession? session = null;
            try
            {
                using var options = CreateSessionOptions(target);
                session = new InferenceSession(modelPath, options);
                _session = session;
                _loadedTarget = target;
                _loadedRequestedPrimary = requestedPrimary;
                return;
            }
            catch (Exception ex)
            {
                session?.Dispose();
                lastError = ex;
                if (!target.UseDirectML)
                {
                    throw;
                }
            }
        }

        throw new InvalidOperationException(
            $"Failed to initialize MDX-Net ONNX Runtime session from '{modelPath}'.",
            lastError);
    }

    private static SessionOptions CreateSessionOptions(OcrExecutionTarget target)
    {
        var options = new SessionOptions
        {
            ExecutionMode = ExecutionMode.ORT_SEQUENTIAL,
            GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL
        };

        if (target.UseDirectML)
        {
            options.EnableMemoryPattern = false;
            options.AppendExecutionProvider_DML(target.AdapterIndex!.Value);
        }

        return options;
    }

    private void DisposeSession()
    {
        _session?.Dispose();
        _session = null;
        _loadedTarget = null;
        _loadedRequestedPrimary = null;
    }
}
