using EdgeSense.Core.Paths;

namespace EdgeSense.Core.Audio;

public sealed record BgmModelArtifact(
    string Id,
    string DisplayName,
    string FileName,
    string Url,
    string ExpectedSha256,
    long ExpectedMinBytes);

public sealed record BgmModelStatus(
    string Id,
    string DisplayName,
    string FileName,
    string FullPath,
    bool IsReady,
    long BytesOnDisk,
    long? ExpectedBytes,
    bool Sha256Verified);

public sealed record BgmDownloadProgress(
    string ArtifactId,
    string DisplayName,
    long BytesDownloaded,
    long? TotalBytes,
    double BytesPerSecond);

/// <summary>
/// Manages local BGM vocal-separation model assets under <see cref="EdgeSensePaths.AudioModelsDir"/>
/// with HTTP Range resumable downloads and cached SHA-256 verification.
/// </summary>
public sealed class BgmModelManager
{
    public const int DefaultSampleRate = 44100;
    public const int DefaultFftSize = 5120;
    public const int DefaultHopLength = 1024;
    public const int DefaultDimF = 2560;
    public const int DefaultDimT = 256;
    public const float DefaultCompensate = 1.019f;
    public const string DefaultInputName = "input";
    public const string DefaultOutputName = "output";

    private static readonly HttpClient SharedHttpClient = new()
    {
        Timeout = TimeSpan.FromMinutes(30)
    };

    /// <summary>
    /// Verified UVR-MDX-NET vocal-separation catalog (<c>UVR-MDX-NET-Inst_HQ_4.onnx</c>)
    /// empirically validated on Intel Arc 140T DirectML[0] and RTX 5060 DirectML[1].
    /// </summary>
    public static IReadOnlyList<BgmModelArtifact> DefaultCatalog { get; } =
    [
        new BgmModelArtifact(
            Id: "uvr-mdx-inst-hq4",
            DisplayName: "UVR-MDX-NET Inst HQ 4 (Vocal Separation)",
            FileName: "UVR-MDX-NET-Inst_HQ_4.onnx",
            Url: "https://huggingface.co/aaatmy/uvr-mdx-net-onnx/resolve/main/UVR-MDX-NET-Inst_HQ_4.onnx",
            ExpectedSha256: "3c4b5b9b05090fdf238f38ba5046813982d50e2a652e9cb3324ea79720c3c9c8",
            ExpectedMinBytes: 59_074_342L)
    ];

    private readonly EdgeSensePaths _paths;
    private readonly HttpClient _httpClient;
    private readonly IReadOnlyList<BgmModelArtifact> _catalog;

    public BgmModelManager(
        EdgeSensePaths paths,
        HttpClient? httpClient = null,
        IReadOnlyList<BgmModelArtifact>? catalog = null)
    {
        ArgumentNullException.ThrowIfNull(paths);
        _paths = paths;
        _httpClient = httpClient ?? SharedHttpClient;
        _catalog = catalog ?? DefaultCatalog;
    }

    public string GetAudioModelsDir() => _paths.AudioModelsDir;

    public bool AreAllModelsPresent() => GetStatus(verifyIntegrity: false).All(static s => s.IsReady);

    public IReadOnlyList<BgmModelStatus> GetStatus(bool verifyIntegrity = false)
    {
        var results = new List<BgmModelStatus>(_catalog.Count);
        foreach (var artifact in _catalog)
        {
            var status = PortableAssetDownloader.InspectAsset(
                _paths.AudioModelsDir,
                ToSpec(artifact),
                verifyIntegrity);
            results.Add(new BgmModelStatus(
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

    public string? ResolvePrimaryModelPath()
    {
        var primary = _catalog.FirstOrDefault(
            static a => a.FileName.EndsWith(".onnx", StringComparison.OrdinalIgnoreCase));
        return PortableAssetDownloader.ResolveReadyArtifactPath(
            _paths.AudioModelsDir,
            primary is null ? null : ToSpec(primary));
    }

    public Task EnsureModelsDownloadedAsync(
        IProgress<BgmDownloadProgress>? progress = null,
        CancellationToken ct = default)
    {
        var mappedProgress = progress is null
            ? null
            : new ProgressAdapter(p => progress.Report(new BgmDownloadProgress(
                p.ArtifactId,
                p.DisplayName,
                p.BytesDownloaded,
                p.TotalBytes,
                p.BytesPerSecond)));

        return PortableAssetDownloader.EnsureAssetsDownloadedAsync(
            _httpClient,
            _paths.AudioModelsDir,
            _catalog.Select(ToSpec),
            mappedProgress,
            ct);
    }

    private static PortableAssetSpec ToSpec(BgmModelArtifact artifact) =>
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
