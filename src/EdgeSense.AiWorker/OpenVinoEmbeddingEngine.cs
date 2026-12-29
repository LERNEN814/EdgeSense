using System.Diagnostics;
using EdgeSense.Core.Config;
using EdgeSense.Core.Ipc;
using EdgeSense.Core.Paths;
using EdgeSense.Core.Semantic;
using OpenVinoSharp;
using OvCore = OpenVinoSharp.Core;

namespace EdgeSense.AiWorker;

/// <summary>
/// Lazy OpenVINO semantic embedding engine running <c>bge-small-zh-v1.5</c> FP16 on
/// Intel AI Boost NPU, Intel Arc 140T iGPU, or CPU — never touching DirectML, DXGI, or RTX 5060 (<c>GPU.1</c>).
/// </summary>
public sealed class OpenVinoEmbeddingEngine : IDisposable
{
    private readonly EdgeSensePaths _paths;
    private readonly EmbeddingModelManager _modelManager;
    private readonly SemaphoreSlim _inferLock = new(1, 1);
    private readonly long[] _inputIdsBuffer = new long[EmbeddingModelManager.DefaultStaticSequenceLength];
    private readonly long[] _attentionMaskBuffer = new long[EmbeddingModelManager.DefaultStaticSequenceLength];
    private readonly long[] _tokenTypeIdsBuffer = new long[EmbeddingModelManager.DefaultStaticSequenceLength];

    private OvCore? _core;
    private Model? _model;
    private CompiledModel? _compiledModel;
    private InferRequest? _inferRequest;
    private Tensor? _inIdsTensor;
    private Tensor? _inMaskTensor;
    private Tensor? _inTypeTensor;
    private Tensor? _outTensor;
    private bool _canReuseRequestTensors;
    private BertWordPieceTokenizer? _tokenizer;
    private EmbeddingDevicePreference? _loadedPreference;
    private string? _activeDeviceLabel;
    private bool _disposed;

    public OpenVinoEmbeddingEngine(EdgeSensePaths paths, EmbeddingModelManager modelManager)
    {
        ArgumentNullException.ThrowIfNull(paths);
        ArgumentNullException.ThrowIfNull(modelManager);

        _paths = paths;
        _modelManager = modelManager;
    }

    public async Task<EmbeddingBatchResult> ComputeEmbeddingsAsync(
        EmbeddingBatchRequest request,
        CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(request.Texts);

        if (request.Texts.Count is < 1 or > WorkerProtocol.MaxEmbeddingBatchSize)
        {
            throw new ArgumentOutOfRangeException(
                nameof(request),
                $"Texts batch size {request.Texts.Count} must be between 1 and {WorkerProtocol.MaxEmbeddingBatchSize}.");
        }

        var modelPath = _modelManager.ResolveModelPath();
        var vocabPath = _modelManager.ResolveVocabPath();
        if (string.IsNullOrWhiteSpace(modelPath) || !File.Exists(modelPath) ||
            string.IsNullOrWhiteSpace(vocabPath) || !File.Exists(vocabPath))
        {
            throw new FileNotFoundException(
                $"Embedding model or vocabulary is missing or unverified in '{_modelManager.GetEmbeddingModelsDir()}'.",
                modelPath ?? Path.Combine(_modelManager.GetEmbeddingModelsDir(), "model.onnx"));
        }

        await _inferLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            ct.ThrowIfCancellationRequested();

            var stopwatch = Stopwatch.StartNew();
            EnsureInitialized(modelPath, vocabPath, request.DevicePreference);

            const int seqLen = EmbeddingModelManager.DefaultStaticSequenceLength;
            const int dim = EmbeddingModelManager.EmbeddingDimension;
            var vectors = new List<float[]>(request.Texts.Count);
            using var inputShape = new Shape(new long[] { 1L, seqLen });

            for (var i = 0; i < request.Texts.Count; i++)
            {
                ct.ThrowIfCancellationRequested();
                var text = request.Texts[i] ?? string.Empty;
                _tokenizer!.EncodeInto(text, _inputIdsBuffer, _attentionMaskBuffer, _tokenTypeIdsBuffer);

                float[] clsVector;
                if (_canReuseRequestTensors &&
                    _inIdsTensor is not null &&
                    _inMaskTensor is not null &&
                    _inTypeTensor is not null &&
                    _outTensor is not null)
                {
                    try
                    {
                        _inIdsTensor.set_data(_inputIdsBuffer);
                        _inMaskTensor.set_data(_attentionMaskBuffer);
                        _inTypeTensor.set_data(_tokenTypeIdsBuffer);
                        _inferRequest!.infer();
                        // Output shape is [1, 256, 512]; token index 0 ([CLS]) occupies the first 512 floats.
                        clsVector = _outTensor.get_data<float>(dim);
                    }
                    catch
                    {
                        _canReuseRequestTensors = false;
                        clsVector = InferWithFreshTensors(inputShape, dim);
                    }
                }
                else
                {
                    clsVector = InferWithFreshTensors(inputShape, dim);
                }

                L2NormalizeInPlace(clsVector);
                vectors.Add(clsVector);
            }

            stopwatch.Stop();
            return new EmbeddingBatchResult(
                EmbeddingModelManager.ModelId,
                dim,
                _activeDeviceLabel!,
                stopwatch.Elapsed.TotalMilliseconds,
                vectors);
        }
        finally
        {
            _inferLock.Release();
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _inferLock.Wait();
        try
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            DisposeCompiledPipeline();
            _model?.Dispose();
            _model = null;
            _core?.Dispose();
            _core = null;
            _tokenizer = null;
        }
        finally
        {
            _inferLock.Release();
            _inferLock.Dispose();
        }
    }

    private void EnsureInitialized(
        string modelPath,
        string vocabPath,
        EmbeddingDevicePreference preference)
    {
        _tokenizer ??= new BertWordPieceTokenizer(vocabPath);

        if (_core is null)
        {
            Directory.CreateDirectory(_paths.OpenVinoCacheDir);
            _core = new OvCore();
            TrySetCacheDir(_core, string.Empty, _paths.OpenVinoCacheDir);
        }

        if (_model is null)
        {
            var model = _core.read_model(modelPath);
            var staticShape = new PartialShape(new Shape(new long[] { 1L, EmbeddingModelManager.DefaultStaticSequenceLength }));
            model.reshape(new Dictionary<string, PartialShape>
            {
                ["input_ids"] = staticShape,
                ["attention_mask"] = staticShape,
                ["token_type_ids"] = staticShape
            });
            _model = model;
        }

        if (_compiledModel is not null &&
            _inferRequest is not null &&
            _loadedPreference == preference)
        {
            return;
        }

        DisposeCompiledPipeline();

        var chain = BuildDeviceChain(_core, preference);
        var compileProps = new Dictionary<string, string>
        {
            ["CACHE_DIR"] = _paths.OpenVinoCacheDir
        };

        Exception? lastError = null;
        foreach (var deviceName in chain)
        {
            CompiledModel? compiled = null;
            InferRequest? request = null;
            try
            {
                TrySetCacheDir(_core, deviceName, _paths.OpenVinoCacheDir);
                compiled = _core.compile_model(_model, deviceName, compileProps);
                request = compiled.create_infer_request();

                _compiledModel = compiled;
                _inferRequest = request;
                TryCacheRequestTensors(request);
                _loadedPreference = preference;
                _activeDeviceLabel = FormatDeviceLabel(_core, deviceName);
                return;
            }
            catch (Exception ex)
            {
                request?.Dispose();
                compiled?.Dispose();
                lastError = ex;
            }
        }

        throw new InvalidOperationException(
            $"Failed to compile OpenVINO embedding model '{modelPath}' across devices [{string.Join(", ", chain)}].",
            lastError);
    }

    private static List<string> BuildDeviceChain(OvCore core, EmbeddingDevicePreference preference)
    {
        if (preference == EmbeddingDevicePreference.Cpu)
        {
            return ["CPU"];
        }

        var available = core.get_available_devices();
        var hasNpu = available.Any(static d => string.Equals(d, "NPU", StringComparison.OrdinalIgnoreCase));
        string? intelGpu = null;

        foreach (var dev in available)
        {
            if (!dev.StartsWith("GPU", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var fullName = SafeGetFullDeviceName(core, dev);
            if (IsIntelGpuDeviceName(fullName))
            {
                intelGpu = dev;
                // Stop scanning immediately so discrete NVIDIA GPU.1 is never queried once Intel Arc iGPU is found.
                break;
            }
        }

        var chain = new List<string>(3);
        if (preference == EmbeddingDevicePreference.AutoNpuFirst && hasNpu)
        {
            chain.Add("NPU");
        }

        if (!string.IsNullOrEmpty(intelGpu))
        {
            chain.Add(intelGpu);
        }

        chain.Add("CPU");
        return chain;
    }

    internal static bool IsIntelGpuDeviceName(string? fullDeviceName)
    {
        if (string.IsNullOrWhiteSpace(fullDeviceName))
        {
            return false;
        }

        if (fullDeviceName.Contains("NVIDIA", StringComparison.OrdinalIgnoreCase) ||
            fullDeviceName.Contains("RTX", StringComparison.OrdinalIgnoreCase) ||
            fullDeviceName.Contains("GeForce", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return fullDeviceName.Contains("Intel", StringComparison.OrdinalIgnoreCase) ||
               fullDeviceName.Contains("Arc", StringComparison.OrdinalIgnoreCase);
    }

    private static string SafeGetFullDeviceName(OvCore core, string deviceName)
    {
        try
        {
            return core.get_property(deviceName, PropertyKey.FULL_DEVICE_NAME)?.ToString() ?? string.Empty;
        }
        catch
        {
            return string.Empty;
        }
    }

    private static string FormatDeviceLabel(OvCore core, string deviceName)
    {
        var fullName = SafeGetFullDeviceName(core, deviceName).Trim();
        return string.IsNullOrWhiteSpace(fullName)
            ? deviceName
            : $"{fullName} ({deviceName})";
    }

    private static void TrySetCacheDir(OvCore core, string deviceName, string cacheDir)
    {
        try
        {
            core.set_property(deviceName, new KeyValuePair<string, string>("CACHE_DIR", cacheDir));
        }
        catch
        {
            // Some plugins ignore Core-level CACHE_DIR until compile_model properties are supplied.
        }
    }

    private static void L2NormalizeInPlace(float[] vector)
    {
        double sumSq = 0;
        for (var i = 0; i < vector.Length; i++)
        {
            sumSq += (double)vector[i] * vector[i];
        }

        var norm = Math.Sqrt(sumSq);
        if (norm > 1e-12)
        {
            var inv = (float)(1.0 / norm);
            for (var i = 0; i < vector.Length; i++)
            {
                vector[i] *= inv;
            }
        }
    }

    private float[] InferWithFreshTensors(Shape inputShape, int dim)
    {
        using var inputIdsTensor = new Tensor(inputShape, _inputIdsBuffer);
        using var maskTensor = new Tensor(inputShape, _attentionMaskBuffer);
        using var typeTensor = new Tensor(inputShape, _tokenTypeIdsBuffer);

        _inferRequest!.set_tensor("input_ids", inputIdsTensor);
        _inferRequest.set_tensor("attention_mask", maskTensor);
        _inferRequest.set_tensor("token_type_ids", typeTensor);

        _inferRequest.infer();

        using var outTensor = _inferRequest.get_tensor("last_hidden_state");
        return outTensor.get_data<float>(dim);
    }

    private void TryCacheRequestTensors(InferRequest request)
    {
        try
        {
            _inIdsTensor = request.get_tensor("input_ids");
            _inMaskTensor = request.get_tensor("attention_mask");
            _inTypeTensor = request.get_tensor("token_type_ids");
            _outTensor = request.get_tensor("last_hidden_state");
            _canReuseRequestTensors = true;
        }
        catch
        {
            DisposeCachedTensors();
        }
    }

    private void DisposeCachedTensors()
    {
        _canReuseRequestTensors = false;
        _outTensor?.Dispose();
        _outTensor = null;
        _inTypeTensor?.Dispose();
        _inTypeTensor = null;
        _inMaskTensor?.Dispose();
        _inMaskTensor = null;
        _inIdsTensor?.Dispose();
        _inIdsTensor = null;
    }

    private void DisposeCompiledPipeline()
    {
        DisposeCachedTensors();
        _inferRequest?.Dispose();
        _inferRequest = null;
        _compiledModel?.Dispose();
        _compiledModel = null;
        _loadedPreference = null;
        _activeDeviceLabel = null;
    }
}
