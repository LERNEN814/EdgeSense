using System.Buffers;
using System.Diagnostics;
using System.Text;
using EdgeSense.Core.Config;
using EdgeSense.Core.Ocr;
using EdgeSense.Core.Paths;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;

namespace EdgeSense.AiWorker;

/// <summary>
/// PP-OCRv4 ONNX Runtime + DirectML OCR engine operating directly on raw <c>BGRA32</c> frame buffers.
/// Lazy-loads sessions on the resolved adapter (with CPU fallback) and disposes cleanly on exit or device switch.
/// </summary>
public sealed partial class PpOcrEngine : IDisposable
{
    private const string DetModelFileName = "ch_PP-OCRv4_det_infer.onnx";
    private const string RecModelFileName = "ch_PP-OCRv4_rec_infer.onnx";
    private const string KeysFileName = "ppocr_keys_v1.txt";

    private const string DetInputName = "x";
    private const string DetOutputName = "sigmoid_0.tmp_0";
    private const string RecInputName = "x";
    private const string RecOutputName = "softmax_11.tmp_0";

    private const int DetLimitSideLen = 960;
    private const int RecImageHeight = 48;
    private const int RecMinPadWidth = 320;
    private const int RecMaxBatchSize = 32;
    private const int RecMaxScaledWidth = 4096;

    private static readonly float[] DetMeanBgr = [0.485f, 0.456f, 0.406f];
    private static readonly float[] DetStdBgr = [0.229f, 0.224f, 0.225f];

    private readonly OcrModelManager _modelManager;
    private readonly DxgiAdapterSelector _adapterSelector;
    private readonly SemaphoreSlim _sessionLock = new(1, 1);

    private InferenceSession? _detSession;
    private InferenceSession? _recSession;
    private IReadOnlyList<string>? _charset;
    private OcrExecutionTarget? _loadedTarget;
    private OcrExecutionTarget? _loadedRequestedPrimary;
    private bool _disposed;

    public PpOcrEngine(
        EdgeSensePaths paths,
        OcrModelManager modelManager,
        DxgiAdapterSelector? adapterSelector = null)
    {
        ArgumentNullException.ThrowIfNull(paths);
        ArgumentNullException.ThrowIfNull(modelManager);

        _modelManager = modelManager;
        _adapterSelector = adapterSelector ?? new DxgiAdapterSelector();
    }

    /// <summary>
    /// Runs PP-OCRv4 text detection and recognition directly on raw <c>BGRA32</c> pixels.
    /// </summary>
    public async Task<OcrDocumentResult> RecognizeAsync(
        ReadOnlyMemory<byte> bgraPixels,
        int widthPx,
        int heightPx,
        int strideBytes,
        OcrDevicePreference pref,
        CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ValidateImageBuffer(bgraPixels, widthPx, heightPx, strideBytes);

        if (!_modelManager.AreAllModelsPresent())
        {
            var missing = _modelManager.GetStatus()
                .Where(static s => !s.IsPresent)
                .Select(static s => s.FileName);
            throw new InvalidOperationException(
                $"PP-OCRv4 model artifacts are missing or invalid in '{_modelManager.GetOcrModelsDir()}': {string.Join(", ", missing)}.");
        }

        await _sessionLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            ct.ThrowIfCancellationRequested();

            var stopwatch = Stopwatch.StartNew();
            var chain = _adapterSelector.ResolveExecutionChain(pref);
            EnsureSessionsAndCharsetLoaded(chain);

            var activeTarget = _loadedTarget!;
            var detBoxes = RunDetection(bgraPixels, widthPx, heightPx, strideBytes, ct);
            if (detBoxes.Count == 0)
            {
                stopwatch.Stop();
                return new OcrDocumentResult(
                    widthPx,
                    heightPx,
                    activeTarget.DeviceLabel,
                    stopwatch.Elapsed.TotalMilliseconds,
                    Array.Empty<OcrLineResult>());
            }

            var recognizedLines = RunRecognitionBatches(bgraPixels, widthPx, heightPx, strideBytes, detBoxes, ct);
            var sortedLines = OcrPostProcessor.SortReadingOrder(recognizedLines);
            stopwatch.Stop();

            return new OcrDocumentResult(
                widthPx,
                heightPx,
                activeTarget.DeviceLabel,
                stopwatch.Elapsed.TotalMilliseconds,
                sortedLines);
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
            DisposeSessions();
        }
        finally
        {
            _sessionLock.Release();
            _sessionLock.Dispose();
        }
    }

    private static void ValidateImageBuffer(
        ReadOnlyMemory<byte> bgraPixels,
        int widthPx,
        int heightPx,
        int strideBytes)
    {
        if (widthPx <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(widthPx), "WidthPx must be positive.");
        }

        if (heightPx <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(heightPx), "HeightPx must be positive.");
        }

        var minStride = (long)widthPx * 4;
        if (strideBytes < minStride)
        {
            throw new ArgumentOutOfRangeException(nameof(strideBytes), $"StrideBytes {strideBytes} must be at least {minStride}.");
        }

        var requiredBytes = (long)strideBytes * heightPx;
        if (bgraPixels.Length < requiredBytes)
        {
            throw new ArgumentException(
                $"BGRA32 buffer length {bgraPixels.Length} is smaller than required {requiredBytes} bytes.",
                nameof(bgraPixels));
        }
    }

    private void EnsureSessionsAndCharsetLoaded(IReadOnlyList<OcrExecutionTarget> chain)
    {
        var modelsDir = _modelManager.GetOcrModelsDir();
        if (_charset is null)
        {
            _charset = LoadCharset(Path.Combine(modelsDir, KeysFileName));
        }

        var requestedPrimary = chain[0];
        if (_detSession is not null && _recSession is not null && Equals(_loadedRequestedPrimary, requestedPrimary))
        {
            return;
        }

        DisposeSessions();

        var detPath = Path.Combine(modelsDir, DetModelFileName);
        var recPath = Path.Combine(modelsDir, RecModelFileName);
        Exception? lastError = null;

        foreach (var target in chain)
        {
            InferenceSession? detSession = null;
            InferenceSession? recSession = null;
            try
            {
                using var options = CreateSessionOptions(target);
                detSession = new InferenceSession(detPath, options);
                recSession = new InferenceSession(recPath, options);

                _detSession = detSession;
                _recSession = recSession;
                _loadedTarget = target;
                _loadedRequestedPrimary = requestedPrimary;
                return;
            }
            catch (Exception ex)
            {
                recSession?.Dispose();
                detSession?.Dispose();
                lastError = ex;
                if (!target.UseDirectML)
                {
                    throw;
                }
            }
        }

        throw new InvalidOperationException(
            $"Failed to initialize PP-OCRv4 ONNX Runtime sessions in '{modelsDir}'.",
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

    private static IReadOnlyList<string> LoadCharset(string keysPath)
    {
        var rawLines = File.ReadAllLines(keysPath, Encoding.UTF8);
        // PP-OCRv4 rec output has 6625 classes: idx 0 = CTC blank, 1..6623 = keys lines, 6624 = trailing space.
        var charset = new string[rawLines.Length + 1];
        Array.Copy(rawLines, charset, rawLines.Length);
        charset[rawLines.Length] = " ";
        return charset;
    }

    private IReadOnlyList<OcrNormalizedRect> RunDetection(
        ReadOnlyMemory<byte> bgraPixels,
        int origWidth,
        int origHeight,
        int strideBytes,
        CancellationToken ct)
    {
        var maxSide = Math.Max(origWidth, origHeight);
        var scale = maxSide > DetLimitSideLen ? (double)DetLimitSideLen / maxSide : 1.0;
        var detW = Math.Max(32, (int)Math.Round(origWidth * scale / 32.0) * 32);
        var detH = Math.Max(32, (int)Math.Round(origHeight * scale / 32.0) * 32);

        var detPlaneSize = detW * detH;
        var requiredFloats = 3 * detPlaneSize;
        var inputBuffer = ArrayPool<float>.Shared.Rent(requiredFloats);

        try
        {
            var meanB = DetMeanBgr[0];
            var meanG = DetMeanBgr[1];
            var meanR = DetMeanBgr[2];
            var invStdB = 1.0f / (255.0f * DetStdBgr[0]);
            var invStdG = 1.0f / (255.0f * DetStdBgr[1]);
            var invStdR = 1.0f / (255.0f * DetStdBgr[2]);
            var biasB = meanB / DetStdBgr[0];
            var biasG = meanG / DetStdBgr[1];
            var biasR = meanR / DetStdBgr[2];

            void ProcessRow(int dy)
            {
                var span = bgraPixels.Span;
                var srcY = Math.Clamp((dy + 0.5) * origHeight / detH - 0.5, 0.0, origHeight - 1.0);
                var outRowOffset = dy * detW;

                for (var dx = 0; dx < detW; dx++)
                {
                    var srcX = Math.Clamp((dx + 0.5) * origWidth / detW - 0.5, 0.0, origWidth - 1.0);
                    var (b, g, r) = SampleBilinearBgr(span, strideBytes, srcX, srcY, 0, origWidth - 1, 0, origHeight - 1);

                    var outIdx = outRowOffset + dx;
                    inputBuffer[outIdx] = b * invStdB - biasB;
                    inputBuffer[detPlaneSize + outIdx] = g * invStdG - biasG;
                    inputBuffer[2 * detPlaneSize + outIdx] = r * invStdR - biasR;
                }
            }

            if (detH >= 128)
            {
                Parallel.For(0, detH, new ParallelOptions { CancellationToken = ct }, ProcessRow);
            }
            else
            {
                for (var dy = 0; dy < detH; dy++)
                {
                    ct.ThrowIfCancellationRequested();
                    ProcessRow(dy);
                }
            }

            var detTensor = new DenseTensor<float>(inputBuffer.AsMemory(0, requiredFloats), [1, 3, detH, detW]);
            var inputs = new[] { NamedOnnxValue.CreateFromTensor(DetInputName, detTensor) };

            using var results = _detSession!.Run(inputs);
            var outputTensor = results.First(static r => r.Name == DetOutputName).AsTensor<float>();
            var probSpan = outputTensor is DenseTensor<float> dense
                ? dense.Buffer.Span
                : outputTensor.ToArray().AsSpan();

            return OcrPostProcessor.ExtractDetBoxes(probSpan, detW, detH, origWidth, origHeight);
        }
        finally
        {
            ArrayPool<float>.Shared.Return(inputBuffer);
        }
    }

    private List<OcrLineResult> RunRecognitionBatches(
        ReadOnlyMemory<byte> bgraPixels,
        int origWidth,
        int origHeight,
        int strideBytes,
        IReadOnlyList<OcrNormalizedRect> boxes,
        CancellationToken ct)
    {
        var crops = new List<CropSpec>(boxes.Count);
        foreach (var box in boxes)
        {
            var x0 = Math.Clamp((int)Math.Floor(box.X * origWidth), 0, origWidth - 1);
            var y0 = Math.Clamp((int)Math.Floor(box.Y * origHeight), 0, origHeight - 1);
            var x1 = Math.Clamp((int)Math.Ceiling((box.X + box.Width) * origWidth), x0 + 1, origWidth);
            var y1 = Math.Clamp((int)Math.Ceiling((box.Y + box.Height) * origHeight), y0 + 1, origHeight);

            var cropW = x1 - x0;
            var cropH = y1 - y0;
            var scaledW = Math.Clamp(
                (int)Math.Round(cropW * (double)RecImageHeight / cropH),
                1,
                RecMaxScaledWidth);

            crops.Add(new CropSpec(box, x0, y0, cropW, cropH, scaledW));
        }

        var batches = BuildWidthSortedBatches(crops, RecMaxBatchSize);
        var results = new List<OcrLineResult>(crops.Count);

        foreach (var batch in batches)
        {
            ct.ThrowIfCancellationRequested();
            var batchCount = batch.Count;
            var maxScaledW = batch[^1].ScaledWidth;

            var padW = Math.Max(RecMinPadWidth, ((maxScaledW + 31) / 32) * 32);
            var planeSize = RecImageHeight * padW;
            var sampleStride = 3 * planeSize;
            var requiredFloats = batchCount * sampleStride;
            var recBuffer = ArrayPool<float>.Shared.Rent(requiredFloats);

            try
            {
                // Clear exact batch slice so right-padded regions are guaranteed zeroed on pooled arrays.
                Array.Clear(recBuffer, 0, requiredFloats);

                void ProcessCrop(int bIdx)
                {
                    var span = bgraPixels.Span;
                    var crop = batch[bIdx];
                    var sampleOffset = bIdx * sampleStride;

                    for (var dy = 0; dy < RecImageHeight; dy++)
                    {
                        var srcY = crop.Y0 + Math.Clamp((dy + 0.5) * crop.CropHeight / RecImageHeight - 0.5, 0.0, crop.CropHeight - 1.0);
                        var outRowOffset = sampleOffset + dy * padW;

                        for (var dx = 0; dx < crop.ScaledWidth; dx++)
                        {
                            var srcX = crop.X0 + Math.Clamp((dx + 0.5) * crop.CropWidth / crop.ScaledWidth - 0.5, 0.0, crop.CropWidth - 1.0);
                            var (b, g, r) = SampleBilinearBgr(
                                span,
                                strideBytes,
                                srcX,
                                srcY,
                                crop.X0,
                                crop.X0 + crop.CropWidth - 1,
                                crop.Y0,
                                crop.Y0 + crop.CropHeight - 1);

                            var outIdx = outRowOffset + dx;
                            recBuffer[outIdx] = b / 127.5f - 1.0f;
                            recBuffer[planeSize + outIdx] = g / 127.5f - 1.0f;
                            recBuffer[2 * planeSize + outIdx] = r / 127.5f - 1.0f;
                        }
                    }
                }

                if (batchCount >= 4)
                {
                    Parallel.For(0, batchCount, new ParallelOptions { CancellationToken = ct }, ProcessCrop);
                }
                else
                {
                    for (var bIdx = 0; bIdx < batchCount; bIdx++)
                    {
                        ProcessCrop(bIdx);
                    }
                }

                var recTensor = new DenseTensor<float>(recBuffer.AsMemory(0, requiredFloats), [batchCount, 3, RecImageHeight, padW]);
                var inputs = new[] { NamedOnnxValue.CreateFromTensor(RecInputName, recTensor) };

                using var outputs = _recSession!.Run(inputs);
                var outTensor = outputs.First(static r => r.Name == RecOutputName).AsTensor<float>();
                var dims = outTensor.Dimensions;
                var timeSteps = dims[1];
                var vocabSize = dims[2];
                var stepStride = timeSteps * vocabSize;
                var flatLogits = outTensor is DenseTensor<float> denseOut
                    ? denseOut.Buffer.Span
                    : outTensor.ToArray().AsSpan();

                for (var bIdx = 0; bIdx < batchCount; bIdx++)
                {
                    var crop = batch[bIdx];
                    var (text, conf, chars) = OcrPostProcessor.DecodeCtcGreedy(
                        flatLogits.Slice(bIdx * stepStride, stepStride),
                        timeSteps,
                        vocabSize,
                        _charset!,
                        crop.Box);

                    if (!string.IsNullOrWhiteSpace(text))
                    {
                        results.Add(new OcrLineResult(text, conf, crop.Box, chars));
                    }
                }
            }
            finally
            {
                ArrayPool<float>.Shared.Return(recBuffer);
            }
        }

        return results;
    }

    private static (float B, float G, float R) SampleBilinearBgr(
        ReadOnlySpan<byte> bgraPixels,
        int strideBytes,
        double srcX,
        double srcY,
        int minX,
        int maxX,
        int minY,
        int maxY)
    {
        var x0 = Math.Clamp((int)Math.Floor(srcX), minX, maxX);
        var x1 = Math.Min(x0 + 1, maxX);
        var y0 = Math.Clamp((int)Math.Floor(srcY), minY, maxY);
        var y1 = Math.Min(y0 + 1, maxY);

        var wx1 = (float)(srcX - x0);
        var wx0 = 1.0f - wx1;
        var wy1 = (float)(srcY - y0);
        var wy0 = 1.0f - wy1;

        var row0Offset = y0 * strideBytes;
        var row1Offset = y1 * strideBytes;
        var p00 = row0Offset + x0 * 4;
        var p10 = row0Offset + x1 * 4;
        var p01 = row1Offset + x0 * 4;
        var p11 = row1Offset + x1 * 4;

        var w00 = wx0 * wy0;
        var w10 = wx1 * wy0;
        var w01 = wx0 * wy1;
        var w11 = wx1 * wy1;

        var b = bgraPixels[p00] * w00 + bgraPixels[p10] * w10 + bgraPixels[p01] * w01 + bgraPixels[p11] * w11;
        var g = bgraPixels[p00 + 1] * w00 + bgraPixels[p10 + 1] * w10 + bgraPixels[p01 + 1] * w01 + bgraPixels[p11 + 1] * w11;
        var r = bgraPixels[p00 + 2] * w00 + bgraPixels[p10 + 2] * w10 + bgraPixels[p01 + 2] * w01 + bgraPixels[p11 + 2] * w11;
        return (b, g, r);
    }

    private void DisposeSessions()
    {
        _recSession?.Dispose();
        _recSession = null;
        _detSession?.Dispose();
        _detSession = null;
        _loadedTarget = null;
        _loadedRequestedPrimary = null;
    }
}
