using EdgeSense.Core.Paths;

namespace EdgeSense.Core.Semantic;

public sealed record EmbeddingModelArtifact(
    string Id,
    string DisplayName,
    string FileName,
    string Url,
    string ExpectedSha256,
    long ExpectedMinBytes);

public sealed record EmbeddingModelStatus(
    string Id,
    string DisplayName,
    string FileName,
    string FullPath,
    bool IsReady,
    long BytesOnDisk,
    long? ExpectedBytes,
    bool Sha256Verified);

public sealed record EmbeddingDownloadProgress(
    string ArtifactId,
    string DisplayName,
    long BytesDownloaded,
    long? TotalBytes,
    double BytesPerSecond);

/// <summary>
/// Manages local text-embedding ONNX model and tokenizer vocabulary assets under
/// <see cref="EdgeSensePaths.EmbeddingModelsDir"/> with HTTP Range resumable downloads
/// and cached SHA-256 verification.
/// </summary>
public sealed class EmbeddingModelManager
{
    public const string ModelId = "bge-small-zh-v1.5";
    public const int EmbeddingDimension = 512;
    public const int DefaultStaticSequenceLength = 256;
    public const int VocabTokenCount = 21128;
    public const bool UseClsPooling = true;
    public const bool DoLowerCase = true;

    private static readonly HttpClient SharedHttpClient = new()
    {
        Timeout = TimeSpan.FromMinutes(30)
    };

    /// <summary>
    /// Verified bge-small-zh-v1.5 FP16 ONNX + WordPiece vocabulary catalog
    /// empirically validated on Intel AI Boost NPU via OpenVINO with static reshape [1, 256].
    /// </summary>
    public static IReadOnlyList<EmbeddingModelArtifact> DefaultCatalog { get; } =
    [
        new EmbeddingModelArtifact(
            Id: "bge-small-zh-v1.5-onnx",
            DisplayName: "BGE-Small-ZH v1.5 (ONNX FP16)",
            FileName: "model.onnx",
            Url: "https://huggingface.co/Xenova/bge-small-zh-v1.5/resolve/main/onnx/model_fp16.onnx",
            ExpectedSha256: "60d0fe5eb8d4e251d4b24dff010a2625c10a013503f0d09f625e8a9b0311315f",
            ExpectedMinBytes: 47_497_427L),
        new EmbeddingModelArtifact(
            Id: "bge-small-zh-v1.5-vocab",
            DisplayName: "BGE-Small-ZH v1.5 (WordPiece Vocab)",
            FileName: "vocab.txt",
            Url: "https://huggingface.co/Xenova/bge-small-zh-v1.5/resolve/main/vocab.txt",
            ExpectedSha256: "45bbac6b341c319adc98a532532882e91a9cefc0329aa57bac9ae761c27b291c",
            ExpectedMinBytes: 109_540L)
    ];

    private readonly EdgeSensePaths _paths;
    private readonly HttpClient _httpClient;
    private readonly IReadOnlyList<EmbeddingModelArtifact> _catalog;

    public EmbeddingModelManager(
        EdgeSensePaths paths,
        HttpClient? httpClient = null,
        IReadOnlyList<EmbeddingModelArtifact>? catalog = null)
    {
        ArgumentNullException.ThrowIfNull(paths);
        _paths = paths;
        _httpClient = httpClient ?? SharedHttpClient;
        _catalog = catalog ?? DefaultCatalog;
    }

    public string GetEmbeddingModelsDir() => _paths.EmbeddingModelsDir;

    public bool AreAllModelsPresent() => GetStatus(verifyIntegrity: false).All(static s => s.IsReady);

    public IReadOnlyList<EmbeddingModelStatus> GetStatus(bool verifyIntegrity = false)
    {
        var results = new List<EmbeddingModelStatus>(_catalog.Count);
        foreach (var artifact in _catalog)
        {
            var status = PortableAssetDownloader.InspectAsset(
                _paths.EmbeddingModelsDir,
                ToSpec(artifact),
                verifyIntegrity);
            results.Add(new EmbeddingModelStatus(
                status.Id,
                status.DisplayName,
                status.FileName,
                status.FullPath,
                status.IsReady,
                status.BytesOnDisk,
                status.ExpectedBytes,
                status.Sha256Verified));
        }

        return results;
    }

    public string? ResolveModelPath()
    {
        var artifact = _catalog.FirstOrDefault(static a =>
            a.Id == "bge-small-zh-v1.5-onnx" ||
            a.FileName.EndsWith(".onnx", StringComparison.OrdinalIgnoreCase));
        return PortableAssetDownloader.ResolveReadyArtifactPath(
            _paths.EmbeddingModelsDir,
            artifact is null ? null : ToSpec(artifact));
    }

    public string? ResolveVocabPath()
    {
        var artifact = _catalog.FirstOrDefault(static a =>
            a.Id == "bge-small-zh-v1.5-vocab" ||
            a.FileName.EndsWith(".txt", StringComparison.OrdinalIgnoreCase));
        return PortableAssetDownloader.ResolveReadyArtifactPath(
            _paths.EmbeddingModelsDir,
            artifact is null ? null : ToSpec(artifact));
    }

    public Task EnsureModelsDownloadedAsync(
        IProgress<EmbeddingDownloadProgress>? progress = null,
        CancellationToken ct = default)
    {
        var mappedProgress = progress is null
            ? null
            : new ProgressAdapter(p => progress.Report(new EmbeddingDownloadProgress(
                p.ArtifactId,
                p.DisplayName,
                p.BytesDownloaded,
                p.TotalBytes,
                p.BytesPerSecond)));

        return PortableAssetDownloader.EnsureAssetsDownloadedAsync(
            _httpClient,
            _paths.EmbeddingModelsDir,
            _catalog.Select(ToSpec),
            mappedProgress,
            ct);
    }

    private static PortableAssetSpec ToSpec(EmbeddingModelArtifact artifact) =>
        new(
            artifact.Id,
            artifact.DisplayName,
            artifact.FileName,
            artifact.Url,
            artifact.ExpectedSha256,
            artifact.ExpectedMinBytes);

    private sealed class ProgressAdapter(Action<PortableDownloadProgress> handler) : IProgress<PortableDownloadProgress>
    {
        public void Report(PortableDownloadProgress value) => handler(value);
    }
}
