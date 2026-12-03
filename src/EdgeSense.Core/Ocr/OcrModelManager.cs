using System.Security.Cryptography;
using EdgeSense.Core.Paths;

namespace EdgeSense.Core.Ocr;

/// <summary>
/// Describes a downloadable OCR model or dictionary artifact.
/// </summary>
public sealed record OcrModelArtifact(
    string Id,
    string FileName,
    string Url,
    string ExpectedSha256,
    long ExpectedMinBytes);

/// <summary>
/// On-disk presence and integrity status for a single OCR model artifact.
/// </summary>
public sealed record OcrModelStatus(
    string Id,
    string FileName,
    string FullPath,
    bool IsPresent,
    long ActualBytes,
    bool Sha256Verified);

/// <summary>
/// Download progress update for an OCR model artifact.
/// </summary>
public sealed record OcrDownloadProgress(
    string ModelId,
    string FileName,
    long BytesDownloaded,
    long? TotalBytes);

/// <summary>
/// Manages local PP-OCRv4 model storage strictly under <c>RootDir\data\models\ocr</c>
/// with atomic <c>.part.&lt;guid&gt;</c> downloads and SHA-256 verification.
/// </summary>
public sealed class OcrModelManager
{
    private static readonly HttpClient SharedHttpClient = new()
    {
        Timeout = TimeSpan.FromMinutes(10)
    };

    /// <summary>
    /// Default PP-OCRv4 artifact catalog with verified public URLs and SHA-256 digests.
    /// </summary>
    public static IReadOnlyList<OcrModelArtifact> DefaultCatalog { get; } =
    [
        new OcrModelArtifact(
            Id: "ppocrv4-det",
            FileName: "ch_PP-OCRv4_det_infer.onnx",
            Url: "https://huggingface.co/SWHL/RapidOCR/resolve/main/PP-OCRv4/ch_PP-OCRv4_det_infer.onnx",
            ExpectedSha256: "d2a7720d45a54257208b1e13e36a8479894cb74155a5efe29462512d42f49da9",
            ExpectedMinBytes: 4_700_000),
        new OcrModelArtifact(
            Id: "ppocrv4-rec",
            FileName: "ch_PP-OCRv4_rec_infer.onnx",
            Url: "https://huggingface.co/SWHL/RapidOCR/resolve/main/PP-OCRv4/ch_PP-OCRv4_rec_infer.onnx",
            ExpectedSha256: "48fc40f24f6d2a207a2b1091d3437eb3cc3eb6b676dc3ef9c37384005483683b",
            ExpectedMinBytes: 10_800_000),
        new OcrModelArtifact(
            Id: "ppocr-keys",
            FileName: "ppocr_keys_v1.txt",
            Url: "https://raw.githubusercontent.com/PaddlePaddle/PaddleOCR/v2.8.1/ppocr/utils/ppocr_keys_v1.txt",
            ExpectedSha256: "a1c84d9bdb9ab29043c58896224d32941783eb821629618416dcb08f12886492",
            ExpectedMinBytes: 26_000)
    ];

    private readonly EdgeSensePaths _paths;
    private readonly HttpClient _httpClient;
    private readonly IReadOnlyList<OcrModelArtifact> _catalog;

    public OcrModelManager(
        EdgeSensePaths paths,
        HttpClient? httpClient = null,
        IReadOnlyList<OcrModelArtifact>? catalog = null)
    {
        ArgumentNullException.ThrowIfNull(paths);
        _paths = paths;
        _httpClient = httpClient ?? SharedHttpClient;
        _catalog = catalog ?? DefaultCatalog;
    }

    /// <summary>
    /// Returns the OCR model storage directory strictly inside <see cref="EdgeSensePaths.ModelsDir"/>.
    /// </summary>
    public string GetOcrModelsDir() => Path.Combine(_paths.ModelsDir, "ocr");

    /// <summary>
    /// Returns <see langword="true"/> if every catalog artifact exists on disk, meets its minimum byte count,
    /// and passes SHA-256 verification when an expected digest is configured.
    /// </summary>
    public bool AreAllModelsPresent() => GetStatus().All(static s => s.IsPresent);

    /// <summary>
    /// Inspects on-disk status and optional SHA-256 integrity for each configured artifact.
    /// </summary>
    public IReadOnlyList<OcrModelStatus> GetStatus()
    {
        var results = new List<OcrModelStatus>(_catalog.Count);
        foreach (var artifact in _catalog)
        {
            results.Add(InspectArtifact(artifact));
        }

        return results;
    }

    /// <summary>
    /// Downloads any missing or invalid artifacts atomically via <c>.part.&lt;guid&gt;</c> temporary files
    /// inside <see cref="GetOcrModelsDir"/>, verifying byte length and SHA-256 before moving into place.
    /// </summary>
    public async Task EnsureModelsDownloadedAsync(
        IProgress<OcrDownloadProgress>? progress = null,
        CancellationToken ct = default)
    {
        var ocrDir = GetOcrModelsDir();
        Directory.CreateDirectory(ocrDir);

        foreach (var artifact in _catalog)
        {
            ct.ThrowIfCancellationRequested();

            var status = InspectArtifact(artifact);
            if (status.IsPresent)
            {
                progress?.Report(new OcrDownloadProgress(artifact.Id, artifact.FileName, status.ActualBytes, status.ActualBytes));
                continue;
            }

            await DownloadArtifactAtomicallyAsync(artifact, ocrDir, status.FullPath, progress, ct).ConfigureAwait(false);
        }
    }

    private OcrModelStatus InspectArtifact(OcrModelArtifact artifact)
    {
        var fullPath = ResolveArtifactPath(artifact.FileName);
        if (!File.Exists(fullPath))
        {
            return new OcrModelStatus(artifact.Id, artifact.FileName, fullPath, false, 0, false);
        }

        var actualBytes = new FileInfo(fullPath).Length;
        if (actualBytes < artifact.ExpectedMinBytes)
        {
            return new OcrModelStatus(artifact.Id, artifact.FileName, fullPath, false, actualBytes, false);
        }

        if (string.IsNullOrWhiteSpace(artifact.ExpectedSha256))
        {
            return new OcrModelStatus(artifact.Id, artifact.FileName, fullPath, true, actualBytes, false);
        }

        var shaVerified = VerifyFileSha256(fullPath, artifact.ExpectedSha256);
        return new OcrModelStatus(artifact.Id, artifact.FileName, fullPath, shaVerified, actualBytes, shaVerified);
    }

    private string ResolveArtifactPath(string fileName)
    {
        if (string.IsNullOrWhiteSpace(fileName))
        {
            throw new InvalidOperationException("Artifact file name cannot be null or whitespace.");
        }

        if (Path.IsPathRooted(fileName) ||
            fileName is "." or ".." ||
            fileName.Contains('/') ||
            fileName.Contains('\\') ||
            !string.Equals(Path.GetFileName(fileName), fileName, StringComparison.Ordinal))
        {
            throw new InvalidOperationException($"Artifact file name '{fileName}' must be a single relative file name without path traversal.");
        }

        var ocrDir = Path.TrimEndingDirectorySeparator(Path.GetFullPath(GetOcrModelsDir()));
        var normalizedOcrDir = ocrDir + Path.DirectorySeparatorChar;
        var candidate = Path.GetFullPath(Path.Combine(ocrDir, fileName));

        if (!candidate.StartsWith(normalizedOcrDir, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException($"Artifact file name '{fileName}' resolves outside '{ocrDir}'.");
        }

        return candidate;
    }

    private async Task DownloadArtifactAtomicallyAsync(
        OcrModelArtifact artifact,
        string ocrDir,
        string targetPath,
        IProgress<OcrDownloadProgress>? progress,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(artifact.Url) ||
            !Uri.TryCreate(artifact.Url, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            throw new InvalidOperationException($"Artifact '{artifact.FileName}' does not have a valid HTTP/HTTPS download URL.");
        }

        var partPath = Path.Combine(ocrDir, $"{artifact.FileName}.part.{Guid.NewGuid():N}");
        try
        {
            using var response = await _httpClient
                .GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, ct)
                .ConfigureAwait(false);
            response.EnsureSuccessStatusCode();

            var totalBytes = response.Content.Headers.ContentLength;
            long bytesDownloaded = 0;

            using (var networkStream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false))
            using (var fileStream = new FileStream(
                partPath,
                FileMode.CreateNew,
                FileAccess.Write,
                FileShare.None,
                bufferSize: 81920,
                useAsync: true))
            using (var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256))
            {
                var buffer = new byte[81920];
                int read;
                while ((read = await networkStream.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
                {
                    await fileStream.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                    hasher.AppendData(buffer, 0, read);
                    bytesDownloaded += read;
                    progress?.Report(new OcrDownloadProgress(artifact.Id, artifact.FileName, bytesDownloaded, totalBytes));
                }

                await fileStream.FlushAsync(ct).ConfigureAwait(false);

                if (bytesDownloaded < artifact.ExpectedMinBytes)
                {
                    throw new InvalidDataException(
                        $"Downloaded '{artifact.FileName}' is smaller than expected ({bytesDownloaded} < {artifact.ExpectedMinBytes} bytes).");
                }

                if (!string.IsNullOrWhiteSpace(artifact.ExpectedSha256))
                {
                    var actualSha = Convert.ToHexString(hasher.GetHashAndReset());
                    var expectedSha = artifact.ExpectedSha256.Trim();
                    if (!string.Equals(actualSha, expectedSha, StringComparison.OrdinalIgnoreCase))
                    {
                        throw new InvalidDataException(
                            $"SHA-256 mismatch for '{artifact.FileName}'. Expected '{expectedSha}', got '{actualSha}'.");
                    }
                }
            }

            File.Move(partPath, targetPath, overwrite: true);
        }
        finally
        {
            CleanupPartFile(partPath);
        }
    }

    private static bool VerifyFileSha256(string filePath, string expectedSha256)
    {
        using var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read);
        var hashBytes = SHA256.HashData(stream);
        var actualHex = Convert.ToHexString(hashBytes);
        return string.Equals(actualHex, expectedSha256.Trim(), StringComparison.OrdinalIgnoreCase);
    }

    private static void CleanupPartFile(string partPath)
    {
        if (!File.Exists(partPath))
        {
            return;
        }

        try
        {
            File.Delete(partPath);
        }
        catch
        {
            // Best-effort cleanup of incomplete .part.<guid> file inside OcrModelsDir.
        }
    }
}
