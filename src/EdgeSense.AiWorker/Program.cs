using System.Globalization;
using EdgeSense.Core.Audio;
using EdgeSense.Core.Ipc;
using EdgeSense.Core.Ocr;
using EdgeSense.Core.Paths;
using EdgeSense.Core.Semantic;

namespace EdgeSense.AiWorker;

internal static class Program
{
    private const int DefaultIdleSeconds = 90;

    public static async Task<int> Main(string[] args)
    {
        if (!TryParseArgs(args, out var options, out var parseError))
        {
            Console.Error.WriteLine(parseError);
            return 1;
        }

        string rootDir;
        try
        {
            rootDir = EdgeSensePaths.DetectRootDir(explicitRootDir: options.RootDir);
        }
        catch (RootDirectoryNotFoundException ex)
        {
            Console.Error.WriteLine(ex.Message);
            return 2;
        }

        var paths = new EdgeSensePaths(rootDir);
        paths.EnsureCreated();

        using var cts = new CancellationTokenSource();
        ConsoleCancelEventHandler cancelHandler = (_, e) =>
        {
            e.Cancel = true;
            cts.Cancel();
        };
        Console.CancelKeyPress += cancelHandler;

        PpOcrEngine? ocrEngine = null;
        MdxVocalSeparator? vocalSeparator = null;
        OpenVinoEmbeddingEngine? embeddingEngine = null;
        try
        {
            Func<OcrFrameTransport, ReadOnlyMemory<byte>, CancellationToken, Task<OcrDocumentResult>>? ocrHandler =
                options.StubMode switch
                {
                    OcrStubMode.Empty => null,
                    OcrStubMode.Dense => static (frame, _, _) => Task.FromResult(BuildSyntheticDenseResult(frame, lineCount: 250, charsPerLine: 90)),
                    OcrStubMode.Oversize => static (frame, _, _) => Task.FromResult(BuildSyntheticDenseResult(frame, lineCount: 2400, charsPerLine: 100)),
                    _ => CreateRealOcrHandler(paths, out ocrEngine)
                };

            Func<AudioSeparationTransport, ReadOnlyMemory<float>, CancellationToken, Task<(float[] InstrumentalPcm, AudioSeparationResult Metadata)>>? audioHandler =
                options.AudioStub
                    ? null
                    : CreateRealAudioHandler(paths, out vocalSeparator);

            Func<EmbeddingBatchRequest, CancellationToken, Task<EmbeddingBatchResult>>? embeddingHandler =
                options.EmbeddingStub
                    ? null
                    : CreateRealEmbeddingHandler(paths, out embeddingEngine);

            var server = new NamedPipeWorkerServer(
                options.PipeName,
                TimeSpan.FromSeconds(options.IdleSeconds),
                options.ParentPid,
                ocrHandler,
                audioHandler,
                embeddingHandler);

            await server.RunAsync(cts.Token).ConfigureAwait(false);
            return 0;
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
            return 0;
        }
        finally
        {
            embeddingEngine?.Dispose();
            vocalSeparator?.Dispose();
            ocrEngine?.Dispose();
            Console.CancelKeyPress -= cancelHandler;
        }
    }

    private static Func<OcrFrameTransport, ReadOnlyMemory<byte>, CancellationToken, Task<OcrDocumentResult>> CreateRealOcrHandler(
        EdgeSensePaths paths,
        out PpOcrEngine engine)
    {
        var localEngine = new PpOcrEngine(paths, new OcrModelManager(paths));
        engine = localEngine;
        return (frame, bgraPixels, token) => localEngine.RecognizeAsync(
            bgraPixels,
            frame.WidthPx,
            frame.HeightPx,
            frame.StrideBytes,
            frame.DevicePreference,
            token);
    }

    private static Func<AudioSeparationTransport, ReadOnlyMemory<float>, CancellationToken, Task<(float[] InstrumentalPcm, AudioSeparationResult Metadata)>> CreateRealAudioHandler(
        EdgeSensePaths paths,
        out MdxVocalSeparator separator)
    {
        var localSeparator = new MdxVocalSeparator(paths, new BgmModelManager(paths));
        separator = localSeparator;
        return (audio, inputPcm, token) => localSeparator.SeparateAsync(
            inputPcm,
            audio.SampleRate,
            audio.Channels,
            audio.DevicePreference,
            token);
    }

    private static Func<EmbeddingBatchRequest, CancellationToken, Task<EmbeddingBatchResult>> CreateRealEmbeddingHandler(
        EdgeSensePaths paths,
        out OpenVinoEmbeddingEngine engine)
    {
        var localEngine = new OpenVinoEmbeddingEngine(paths, new EmbeddingModelManager(paths));
        engine = localEngine;
        return (request, token) => localEngine.ComputeEmbeddingsAsync(request, token);
    }

    private static OcrDocumentResult BuildSyntheticDenseResult(
        OcrFrameTransport frame,
        int lineCount,
        int charsPerLine)
    {
        var lines = new List<OcrLineResult>(lineCount);
        for (var lineIdx = 0; lineIdx < lineCount; lineIdx++)
        {
            var y = (double)lineIdx / Math.Max(1, lineCount);
            var h = 1.0 / Math.Max(1, lineCount) * 0.8;
            var chars = new List<OcrCharBox>(charsPerLine);
            var textChars = new char[charsPerLine];
            for (var cIdx = 0; cIdx < charsPerLine; cIdx++)
            {
                var ch = (char)('A' + (cIdx % 26));
                textChars[cIdx] = ch;
                var x = (double)cIdx / Math.Max(1, charsPerLine);
                var w = 1.0 / Math.Max(1, charsPerLine) * 0.9;
                chars.Add(new OcrCharBox(ch.ToString(), new OcrNormalizedRect(x, y, w, h)));
            }

            lines.Add(new OcrLineResult(
                new string(textChars),
                0.98f,
                new OcrNormalizedRect(0.0, y, 1.0, h),
                chars));
        }

        return new OcrDocumentResult(frame.WidthPx, frame.HeightPx, "StubDense", 1.0, lines);
    }

    private static bool TryParseArgs(string[] args, out WorkerCliOptions options, out string error)
    {
        string? rootDir = null;
        string? pipeName = null;
        int? parentPid = null;
        var idleSeconds = DefaultIdleSeconds;
        var stubMode = OcrStubMode.None;
        var audioStub = false;
        var embeddingStub = false;

        for (var i = 0; i < args.Length; i++)
        {
            var arg = args[i];
            switch (arg)
            {
                case "--root":
                    if (!TryReadValue(args, ref i, "--root", out rootDir, out error))
                    {
                        options = default;
                        return false;
                    }
                    break;

                case "--pipe":
                    if (!TryReadValue(args, ref i, "--pipe", out pipeName, out error))
                    {
                        options = default;
                        return false;
                    }
                    break;

                case "--parent-pid":
                    if (!TryReadValue(args, ref i, "--parent-pid", out var pidText, out error))
                    {
                        options = default;
                        return false;
                    }

                    if (!int.TryParse(pidText, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedPid) || parsedPid <= 0)
                    {
                        options = default;
                        error = $"Invalid --parent-pid value '{pidText}'.";
                        return false;
                    }

                    parentPid = parsedPid;
                    break;

                case "--idle-sec":
                    if (!TryReadValue(args, ref i, "--idle-sec", out var idleText, out error))
                    {
                        options = default;
                        return false;
                    }

                    if (!int.TryParse(idleText, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedIdle))
                    {
                        options = default;
                        error = $"Invalid --idle-sec value '{idleText}'.";
                        return false;
                    }

                    idleSeconds = Math.Clamp(parsedIdle, 1, 3600);
                    break;

                case "--ocr-stub":
                    stubMode = OcrStubMode.Empty;
                    break;

                case "--ocr-stub-dense":
                    stubMode = OcrStubMode.Dense;
                    break;

                case "--ocr-stub-oversize":
                    stubMode = OcrStubMode.Oversize;
                    break;

                case "--audio-stub":
                    audioStub = true;
                    break;

                case "--embedding-stub":
                    embeddingStub = true;
                    break;

                default:
                    options = default;
                    error = $"Unknown argument '{arg}'.";
                    return false;
            }
        }

        if (string.IsNullOrWhiteSpace(pipeName))
        {
            options = default;
            error = "Missing required --pipe argument.";
            return false;
        }

        options = new WorkerCliOptions(rootDir, pipeName, parentPid, idleSeconds, stubMode, audioStub, embeddingStub);
        error = string.Empty;
        return true;
    }

    private static bool TryReadValue(string[] args, ref int index, string flag, out string value, out string error)
    {
        if (index + 1 >= args.Length)
        {
            value = string.Empty;
            error = $"Missing value for {flag}.";
            return false;
        }

        value = args[++index];
        error = string.Empty;
        return true;
    }

    private enum OcrStubMode
    {
        None,
        Empty,
        Dense,
        Oversize
    }

    private readonly record struct WorkerCliOptions(
        string? RootDir,
        string PipeName,
        int? ParentPid,
        int IdleSeconds,
        OcrStubMode StubMode,
        bool AudioStub,
        bool EmbeddingStub);
}
