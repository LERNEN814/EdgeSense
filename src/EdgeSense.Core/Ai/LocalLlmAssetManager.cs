using System.Diagnostics;
using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using EdgeSense.Core.Config;
using EdgeSense.Core.Paths;

namespace EdgeSense.Core.Ai;

public enum LocalLlmAssetKind
{
    ModelGguf,
    MmprojGguf,
    RuntimeZip
}

public sealed record LocalLlmAsset(
    string Id,
    string DisplayName,
    LocalLlmAssetKind Kind,
    string FileName,
    string Url,
    string ExpectedSha256,
    long ExpectedMinBytes);

public sealed record LocalLlmAssetStatus(
    string Id,
    string DisplayName,
    LocalLlmAssetKind Kind,
    string FullPath,
    bool IsReady,
    long BytesOnDisk,
    long? ExpectedBytes,
    bool Sha256Verified);

public sealed record LocalLlmDownloadProgress(
    string AssetId,
    string DisplayName,
    long BytesDownloaded,
    long? TotalBytes,
    double BytesPerSecond);

/// <summary>
/// Manages local multimodal LLM assets (GGUF model, vision projector, and llama-server runtime)
/// under <see cref="EdgeSensePaths.LlmModelsDir"/> and <see cref="EdgeSensePaths.LlamaRuntimeDir"/>
/// with HTTP Range resumable downloads, SHA-256 verification, and Zip-Slip safe extraction.
/// </summary>
public sealed class LocalLlmAssetManager
{
    private const string LlamaServerExeName = "llama-server.exe";
    private const string LegacyRuntimeVerifiedMarkerFileName = ".runtime-verified.sha256";
    private const string RuntimeVerifiedMarkerPrefix = ".runtime-verified.";
    private const string VerifiedMarkerSuffix = ".verified.sha256";

    private static readonly HttpClient SharedHttpClient = new()
    {
        Timeout = TimeSpan.FromHours(2)
    };

    /// <summary>
    /// Default local LLM asset catalog verified empirically on RTX 5060 Blackwell (sm_120)
    /// using llama.cpp b12939 CUDA 13.5 + Qwen/Qwen3-VL-8B-Instruct-GGUF (Q4_K_M + Q8_0 mmproj).
    /// </summary>
    public static IReadOnlyList<LocalLlmAsset> DefaultCatalog { get; } =
    [
        new LocalLlmAsset(
            Id: "qwen3-vl-8b-model",
            DisplayName: "Qwen3-VL-8B-Instruct (Q4_K_M)",
            Kind: LocalLlmAssetKind.ModelGguf,
            FileName: "Qwen3VL-8B-Instruct-Q4_K_M.gguf",
            Url: "https://huggingface.co/Qwen/Qwen3-VL-8B-Instruct-GGUF/resolve/main/Qwen3VL-8B-Instruct-Q4_K_M.gguf",
            ExpectedSha256: "67d1659bfe71b89d50b45a4ad1a9e5b997e5bb16ce5da66a6a6167abd569e9e2",
            ExpectedMinBytes: 5_027_784_800L),
        new LocalLlmAsset(
            Id: "qwen3-vl-8b-mmproj",
            DisplayName: "Qwen3-VL-8B Vision Projector (mmproj Q8_0)",
            Kind: LocalLlmAssetKind.MmprojGguf,
            FileName: "mmproj-Qwen3VL-8B-Instruct-Q8_0.gguf",
            Url: "https://huggingface.co/Qwen/Qwen3-VL-8B-Instruct-GGUF/resolve/main/mmproj-Qwen3VL-8B-Instruct-Q8_0.gguf",
            ExpectedSha256: "c6ba85508d82f42590e6eb77d5340369ab6fecf107a7561d809523d8aa5f3bfd",
            ExpectedMinBytes: 752_289_728L),
        new LocalLlmAsset(
            Id: "llama-server-win",
            DisplayName: "llama.cpp Windows CUDA 13.5 Runtime (llama-server)",
            Kind: LocalLlmAssetKind.RuntimeZip,
            FileName: "llama-b12939-bin-win-cuda-13.5-x64.zip",
            Url: "https://github.com/ggml-org/llama.cpp/releases/download/b12939/llama-b12939-bin-win-cuda-13.5-x64.zip",
            ExpectedSha256: "5886cf4e6b2493620a437b1f0653401458d64c1e54d5c20c0e4e2d4cd9380696",
            ExpectedMinBytes: 234_604_322L),
        new LocalLlmAsset(
            Id: "llama-cudart-win",
            DisplayName: "llama.cpp Windows CUDA 13.5 Runtime Libraries (cudart)",
            Kind: LocalLlmAssetKind.RuntimeZip,
            FileName: "cudart-llama-bin-win-cuda-13.5-x64.zip",
            Url: "https://github.com/ggml-org/llama.cpp/releases/download/b12939/cudart-llama-bin-win-cuda-13.5-x64.zip",
            ExpectedSha256: "c2bf4cc202bfbaaa7a0b75f5082457c3811326947bb216059b72839d844e9cba",
            ExpectedMinBytes: 426_314_199L)
    ];

    private readonly EdgeSensePaths _paths;
    private readonly HttpClient _httpClient;
    private readonly IReadOnlyList<LocalLlmAsset> _catalog;

    public LocalLlmAssetManager(
        EdgeSensePaths paths,
        HttpClient? httpClient = null,
        IReadOnlyList<LocalLlmAsset>? catalog = null)
    {
        ArgumentNullException.ThrowIfNull(paths);
        _paths = paths;
        _httpClient = httpClient ?? SharedHttpClient;
        _catalog = catalog ?? DefaultCatalog;
    }

    public string GetLlmModelsDir() => _paths.LlmModelsDir;

    public string GetLlamaRuntimeDir() => _paths.LlamaRuntimeDir;

    public IReadOnlyList<LocalLlmAssetStatus> GetStatus(
        EdgeSenseConfig? config = null,
        bool verifyIntegrity = false)
    {
        var results = new List<LocalLlmAssetStatus>(_catalog.Count);
        foreach (var asset in _catalog)
        {
            results.Add(InspectAsset(asset, config, verifyIntegrity));
        }

        return results;
    }

    public string? ResolveEffectiveModelPath(EdgeSenseConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);

        var custom = config.LocalGgufPath?.Trim();
        if (!string.IsNullOrEmpty(custom) && File.Exists(custom))
        {
            return custom;
        }

        return ResolveCatalogModelPath(LocalLlmAssetKind.ModelGguf);
    }

    public string? ResolveEffectiveMmprojPath(EdgeSenseConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);

        if (!config.LocalVisionEnabled)
        {
            return null;
        }

        var custom = config.LocalMmprojPath?.Trim();
        if (!string.IsNullOrEmpty(custom) && File.Exists(custom))
        {
            return custom;
        }

        return ResolveCatalogModelPath(LocalLlmAssetKind.MmprojGguf);
    }

    public string? ResolveLlamaServerExePath()
    {
        var runtimeDir = _paths.LlamaRuntimeDir;
        if (!Directory.Exists(runtimeDir))
        {
            return null;
        }

        var direct = Path.Combine(runtimeDir, LlamaServerExeName);
        if (File.Exists(direct))
        {
            return direct;
        }

        foreach (var subDir in Directory.EnumerateDirectories(runtimeDir).OrderBy(static d => d, StringComparer.OrdinalIgnoreCase))
        {
            var nested = Path.Combine(subDir, LlamaServerExeName);
            if (File.Exists(nested))
            {
                return nested;
            }
        }

        return null;
    }

    public bool AreLocalAssetsReady(EdgeSenseConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);
        return ResolveLlamaServerExePath() is not null && ResolveEffectiveModelPath(config) is not null;
    }

    /// <summary>
    /// Determines whether an extracted runtime file is required by EdgeSense's managed <c>llama-server.exe</c>.
    /// Drops unused CLI executables and <c>llama-cli-impl.dll</c> while retaining all CPU/CUDA runtime DLLs and markers.
    /// </summary>
    internal static bool ShouldKeepRuntimeEntry(string relativeEntryPath)
    {
        if (string.IsNullOrWhiteSpace(relativeEntryPath))
        {
            return false;
        }

        var fileName = Path.GetFileName(relativeEntryPath);
        if (string.IsNullOrWhiteSpace(fileName))
        {
            return false;
        }

        if (fileName.Equals(LlamaServerExeName, StringComparison.OrdinalIgnoreCase) ||
            fileName.StartsWith("LICENSE", StringComparison.OrdinalIgnoreCase) ||
            fileName.StartsWith(RuntimeVerifiedMarkerPrefix, StringComparison.OrdinalIgnoreCase) ||
            fileName.Equals(LegacyRuntimeVerifiedMarkerFileName, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (fileName.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
        {
            return !fileName.Equals("llama-cli-impl.dll", StringComparison.OrdinalIgnoreCase);
        }

        return false;
    }

    /// <summary>
    /// Removes unused CLI executables and redundant CLI implementation DLLs from <see cref="EdgeSensePaths.LlamaRuntimeDir"/>
    /// without affecting <c>llama-server.exe</c>, runtime DLLs, or SHA-256 verification markers.
    /// </summary>
    public (int DeletedFiles, long FreedBytes) PruneUnusedRuntimeFiles()
    {
        var runtimeDir = _paths.LlamaRuntimeDir;
        if (!Directory.Exists(runtimeDir))
        {
            return (0, 0);
        }

        int deleted = 0;
        long freed = 0;
        foreach (var filePath in Directory.EnumerateFiles(runtimeDir, "*", SearchOption.AllDirectories))
        {
            var fileName = Path.GetFileName(filePath);
            if (fileName.EndsWith(".part", StringComparison.OrdinalIgnoreCase) ||
                fileName.EndsWith(".download", StringComparison.OrdinalIgnoreCase) ||
                ShouldKeepRuntimeEntry(fileName))
            {
                continue;
            }

            try
            {
                var info = new FileInfo(filePath);
                long length = info.Length;
                info.Attributes = FileAttributes.Normal;
                info.Delete();
                deleted++;
                freed += length;
            }
            catch
            {
                // Best-effort cleanup; skip locked files.
            }
        }

        return (deleted, freed);
    }

    public async Task EnsureAssetsDownloadedAsync(
        IProgress<LocalLlmDownloadProgress>? progress = null,
        CancellationToken ct = default)
    {
        Directory.CreateDirectory(_paths.LlmModelsDir);
        Directory.CreateDirectory(_paths.LlamaRuntimeDir);

        foreach (var asset in _catalog)
        {
            ct.ThrowIfCancellationRequested();

            var status = InspectAsset(asset, config: null, verifyIntegrity: true);
            if (status.IsReady)
            {
                progress?.Report(new LocalLlmDownloadProgress(
                    asset.Id,
                    asset.DisplayName,
                    status.BytesOnDisk,
                    status.BytesOnDisk,
                    0));
                continue;
            }

            var targetDir = GetAssetBaseDir(asset.Kind);
            var targetPath = ResolveAssetPath(targetDir, asset.FileName);
            await DownloadAndInstallAssetAsync(asset, targetDir, targetPath, progress, ct).ConfigureAwait(false);
        }
    }

    private string? ResolveCatalogModelPath(LocalLlmAssetKind kind)
    {
        var asset = _catalog.FirstOrDefault(a => a.Kind == kind);
        if (asset is null)
        {
            return null;
        }

        var path = ResolveAssetPath(_paths.LlmModelsDir, asset.FileName);
        if (!File.Exists(path))
        {
            return null;
        }

        var length = new FileInfo(path).Length;
        return length >= asset.ExpectedMinBytes ? path : null;
    }

    private string GetAssetBaseDir(LocalLlmAssetKind kind) =>
        kind == LocalLlmAssetKind.RuntimeZip ? _paths.LlamaRuntimeDir : _paths.LlmModelsDir;

    private LocalLlmAssetStatus InspectAsset(
        LocalLlmAsset asset,
        EdgeSenseConfig? config,
        bool verifyIntegrity)
    {
        var baseDir = GetAssetBaseDir(asset.Kind);
        var fullPath = ResolveAssetPath(baseDir, asset.FileName);
        var partPath = $"{fullPath}.part";
        long? expectedBytes = asset.ExpectedMinBytes > 0 ? asset.ExpectedMinBytes : null;

        if (asset.Kind == LocalLlmAssetKind.RuntimeZip)
        {
            var exePath = ResolveLlamaServerExePath();
            if (exePath is not null)
            {
                var exeBytes = new FileInfo(exePath).Length;
                var runtimeCount = _catalog.Count(static a => a.Kind == LocalLlmAssetKind.RuntimeZip);
                var runtimeShaVerified = CheckRuntimeShaVerified(asset, fullPath, runtimeCount);
                var requiresPerAssetMarker = runtimeCount > 1 && !string.IsNullOrWhiteSpace(asset.ExpectedSha256);
                var isReady = !requiresPerAssetMarker || runtimeShaVerified;
                return new LocalLlmAssetStatus(
                    asset.Id,
                    asset.DisplayName,
                    asset.Kind,
                    exePath,
                    IsReady: isReady,
                    BytesOnDisk: exeBytes,
                    ExpectedBytes: expectedBytes,
                    Sha256Verified: runtimeShaVerified);
            }

            var partialBytes = File.Exists(partPath) ? new FileInfo(partPath).Length : 0L;
            return new LocalLlmAssetStatus(
                asset.Id,
                asset.DisplayName,
                asset.Kind,
                fullPath,
                IsReady: false,
                BytesOnDisk: partialBytes,
                ExpectedBytes: expectedBytes,
                Sha256Verified: false);
        }

        if (config is not null)
        {
            var overridePath = asset.Kind == LocalLlmAssetKind.ModelGguf
                ? config.LocalGgufPath?.Trim()
                : config.LocalMmprojPath?.Trim();

            if (!string.IsNullOrEmpty(overridePath) && File.Exists(overridePath))
            {
                var overrideInfo = new FileInfo(overridePath);
                var overrideSha = CheckModelShaVerified(overridePath, overrideInfo, asset.ExpectedSha256, verifyIntegrity);
                return new LocalLlmAssetStatus(
                    asset.Id,
                    asset.DisplayName,
                    asset.Kind,
                    overridePath,
                    IsReady: true,
                    BytesOnDisk: overrideInfo.Length,
                    ExpectedBytes: expectedBytes,
                    Sha256Verified: overrideSha);
            }
        }

        if (!File.Exists(fullPath))
        {
            var partialBytes = File.Exists(partPath) ? new FileInfo(partPath).Length : 0L;
            return new LocalLlmAssetStatus(
                asset.Id,
                asset.DisplayName,
                asset.Kind,
                fullPath,
                IsReady: false,
                BytesOnDisk: partialBytes,
                ExpectedBytes: expectedBytes,
                Sha256Verified: false);
        }

        var fileInfo = new FileInfo(fullPath);
        var actualBytes = fileInfo.Length;
        if (actualBytes < asset.ExpectedMinBytes)
        {
            return new LocalLlmAssetStatus(
                asset.Id,
                asset.DisplayName,
                asset.Kind,
                fullPath,
                IsReady: false,
                BytesOnDisk: actualBytes,
                ExpectedBytes: expectedBytes,
                Sha256Verified: false);
        }

        if (string.IsNullOrWhiteSpace(asset.ExpectedSha256))
        {
            return new LocalLlmAssetStatus(
                asset.Id,
                asset.DisplayName,
                asset.Kind,
                fullPath,
                IsReady: true,
                BytesOnDisk: actualBytes,
                ExpectedBytes: expectedBytes,
                Sha256Verified: false);
        }

        var shaVerified = CheckModelShaVerified(fullPath, fileInfo, asset.ExpectedSha256, verifyIntegrity);
        var modelReady = !verifyIntegrity || shaVerified;
        return new LocalLlmAssetStatus(
            asset.Id,
            asset.DisplayName,
            asset.Kind,
            fullPath,
            IsReady: modelReady,
            BytesOnDisk: actualBytes,
            ExpectedBytes: expectedBytes,
            Sha256Verified: shaVerified);
    }

    private bool CheckRuntimeShaVerified(LocalLlmAsset asset, string zipPath, int runtimeCount)
    {
        if (string.IsNullOrWhiteSpace(asset.ExpectedSha256))
        {
            return false;
        }

        var expected = asset.ExpectedSha256.Trim();
        var perAssetMarkerPath = GetRuntimeVerifiedMarkerPath(_paths.LlamaRuntimeDir, asset.Id);
        if (MatchesShaMarker(perAssetMarkerPath, expected))
        {
            return true;
        }

        if (runtimeCount <= 1)
        {
            var legacyMarkerPath = Path.Combine(_paths.LlamaRuntimeDir, LegacyRuntimeVerifiedMarkerFileName);
            if (MatchesShaMarker(legacyMarkerPath, expected))
            {
                return true;
            }
        }

        return File.Exists(zipPath) && VerifyFileSha256(zipPath, expected);
    }

    private static bool CheckModelShaVerified(
        string filePath,
        FileInfo fileInfo,
        string expectedSha256,
        bool verifyIntegrity)
    {
        if (string.IsNullOrWhiteSpace(expectedSha256))
        {
            return false;
        }

        var expected = expectedSha256.Trim();
        var markerPath = $"{filePath}{VerifiedMarkerSuffix}";
        var expectedStamp = FormatModelVerifiedStamp(expected, fileInfo);
        if (File.Exists(markerPath))
        {
            var recorded = File.ReadAllText(markerPath).Trim();
            if (string.Equals(recorded, expectedStamp, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        if (!verifyIntegrity)
        {
            return false;
        }

        if (VerifyFileSha256(filePath, expected))
        {
            WriteModelVerifiedMarkerBestEffort(markerPath, expectedStamp);
            return true;
        }

        CleanupFileBestEffort(markerPath);
        return false;
    }

    private static bool MatchesShaMarker(string markerPath, string expectedSha256)
    {
        if (!File.Exists(markerPath))
        {
            return false;
        }

        var recorded = File.ReadAllText(markerPath).Trim();
        return string.Equals(recorded, expectedSha256, StringComparison.OrdinalIgnoreCase);
    }

    private static string GetRuntimeVerifiedMarkerPath(string runtimeDir, string assetId)
    {
        var tokenChars = assetId
            .Select(static c => char.IsLetterOrDigit(c) || c is '-' or '_' ? c : '_')
            .ToArray();
        var token = tokenChars.Length > 0 ? new string(tokenChars) : "runtime";
        return Path.Combine(runtimeDir, $"{RuntimeVerifiedMarkerPrefix}{token}.sha256");
    }

    private static string FormatModelVerifiedStamp(string expectedSha256, FileInfo info) =>
        $"{expectedSha256.Trim().ToLowerInvariant()}|{info.Length}|{info.LastWriteTimeUtc.Ticks}";

    private static void WriteModelVerifiedMarkerBestEffort(string markerPath, string stamp)
    {
        try
        {
            File.WriteAllText(markerPath, stamp);
        }
        catch
        {
            // Best-effort verified marker cache inside managed directories.
        }
    }

    private static string ResolveAssetPath(string baseDir, string fileName)
    {
        if (string.IsNullOrWhiteSpace(fileName))
        {
            throw new InvalidOperationException("Asset file name cannot be null or whitespace.");
        }

        if (Path.IsPathRooted(fileName) ||
            fileName is "." or ".." ||
            fileName.Contains('/') ||
            fileName.Contains('\\') ||
            !string.Equals(Path.GetFileName(fileName), fileName, StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                $"Asset file name '{fileName}' must be a single relative file name without path traversal.");
        }

        var normalizedBaseDir = EnsureTrailingSeparator(baseDir);
        var candidate = Path.GetFullPath(Path.Combine(baseDir, fileName));

        if (!candidate.StartsWith(normalizedBaseDir, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException($"Asset file name '{fileName}' resolves outside '{baseDir}'.");
        }

        return candidate;
    }

    private async Task DownloadAndInstallAssetAsync(
        LocalLlmAsset asset,
        string targetDir,
        string targetPath,
        IProgress<LocalLlmDownloadProgress>? progress,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(asset.Url) ||
            !Uri.TryCreate(asset.Url, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            throw new InvalidOperationException(
                $"Asset '{asset.FileName}' does not have a valid HTTP/HTTPS download URL.");
        }

        var partPath = $"{targetPath}.part";
        var existingLen = File.Exists(partPath) ? new FileInfo(partPath).Length : 0L;

        using var initialResponse = await SendDownloadRequestAsync(uri, existingLen, ct).ConfigureAwait(false);
        HttpResponseMessage activeResponse = initialResponse;
        HttpResponseMessage? retryResponse = null;

        try
        {
            bool appendMode;
            long? totalBytes;

            if (existingLen > 0 && activeResponse.StatusCode == HttpStatusCode.PartialContent)
            {
                var contentRange = activeResponse.Content.Headers.ContentRange;
                if (contentRange is not null && contentRange.HasRange && contentRange.From.HasValue &&
                    contentRange.From.Value != existingLen)
                {
                    // Unexpected range offset from server: restart cleanly from byte 0.
                    CleanupFileBestEffort(partPath);
                    retryResponse = await SendDownloadRequestAsync(uri, 0, ct).ConfigureAwait(false);
                    retryResponse.EnsureSuccessStatusCode();
                    activeResponse = retryResponse;
                    appendMode = false;
                    existingLen = 0;
                    totalBytes = activeResponse.Content.Headers.ContentLength;
                }
                else
                {
                    appendMode = true;
                    totalBytes = contentRange?.Length ??
                        (activeResponse.Content.Headers.ContentLength.HasValue
                            ? existingLen + activeResponse.Content.Headers.ContentLength.Value
                            : null);
                }
            }
            else if (existingLen > 0 && activeResponse.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable)
            {
                // Stale or oversized .part file: discard and re-request from byte 0.
                CleanupFileBestEffort(partPath);
                retryResponse = await SendDownloadRequestAsync(uri, 0, ct).ConfigureAwait(false);
                retryResponse.EnsureSuccessStatusCode();
                activeResponse = retryResponse;
                appendMode = false;
                existingLen = 0;
                totalBytes = activeResponse.Content.Headers.ContentLength;
            }
            else
            {
                activeResponse.EnsureSuccessStatusCode();
                // Server returned 200 OK (ignored Range) or no prior .part existed: write from byte 0.
                appendMode = false;
                existingLen = 0;
                totalBytes = activeResponse.Content.Headers.ContentLength;
            }

            await StreamToPartFileAsync(asset, activeResponse, partPath, appendMode, existingLen, totalBytes, progress, ct)
                .ConfigureAwait(false);
        }
        finally
        {
            retryResponse?.Dispose();
        }

        // File stream is now closed: validate size and full-file SHA-256 before moving into place.
        var finalBytes = new FileInfo(partPath).Length;
        if (finalBytes < asset.ExpectedMinBytes)
        {
            CleanupFileBestEffort(partPath);
            throw new InvalidDataException(
                $"Downloaded '{asset.FileName}' is smaller than expected ({finalBytes} < {asset.ExpectedMinBytes} bytes).");
        }

        if (!string.IsNullOrWhiteSpace(asset.ExpectedSha256) &&
            !VerifyFileSha256(partPath, asset.ExpectedSha256))
        {
            CleanupFileBestEffort(partPath);
            throw new InvalidDataException(
                $"SHA-256 mismatch for '{asset.FileName}'. Expected '{asset.ExpectedSha256.Trim()}'.");
        }

        File.Move(partPath, targetPath, overwrite: true);

        if (asset.Kind == LocalLlmAssetKind.RuntimeZip)
        {
            try
            {
                ExtractRuntimeZipSafely(targetPath, targetDir);
                if (!string.IsNullOrWhiteSpace(asset.ExpectedSha256))
                {
                    File.WriteAllText(
                        GetRuntimeVerifiedMarkerPath(targetDir, asset.Id),
                        asset.ExpectedSha256.Trim());
                }
            }
            catch
            {
                CleanupFileBestEffort(targetPath);
                throw;
            }

            CleanupFileBestEffort(targetPath);
        }
        else if (!string.IsNullOrWhiteSpace(asset.ExpectedSha256))
        {
            var installedInfo = new FileInfo(targetPath);
            WriteModelVerifiedMarkerBestEffort(
                $"{targetPath}{VerifiedMarkerSuffix}",
                FormatModelVerifiedStamp(asset.ExpectedSha256, installedInfo));
        }
    }

    private Task<HttpResponseMessage> SendDownloadRequestAsync(Uri uri, long rangeFrom, CancellationToken ct)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, uri);
        if (rangeFrom > 0)
        {
            request.Headers.Range = new RangeHeaderValue(rangeFrom, null);
        }

        return _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
    }

    private static async Task StreamToPartFileAsync(
        LocalLlmAsset asset,
        HttpResponseMessage response,
        string partPath,
        bool appendMode,
        long initialBytes,
        long? totalBytes,
        IProgress<LocalLlmDownloadProgress>? progress,
        CancellationToken ct)
    {
        var fileMode = appendMode ? FileMode.Append : FileMode.Create;
        using var networkStream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var fileStream = new FileStream(
            partPath,
            fileMode,
            FileAccess.Write,
            FileShare.None,
            bufferSize: 81920,
            useAsync: true);

        var stopwatch = Stopwatch.StartNew();
        var buffer = new byte[81920];
        long bytesDownloaded = initialBytes;
        long sessionBytes = 0;

        int read;
        while ((read = await networkStream.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
        {
            await fileStream.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
            bytesDownloaded += read;
            sessionBytes += read;
            var elapsedSeconds = Math.Max(stopwatch.Elapsed.TotalSeconds, 0.001);
            progress?.Report(new LocalLlmDownloadProgress(
                asset.Id,
                asset.DisplayName,
                bytesDownloaded,
                totalBytes,
                sessionBytes / elapsedSeconds));
        }

        await fileStream.FlushAsync(ct).ConfigureAwait(false);
    }

    private static void ExtractRuntimeZipSafely(string zipPath, string destinationDir)
    {
        Directory.CreateDirectory(destinationDir);
        var stagingDir = Path.Combine(destinationDir, $".extract-staging-{Guid.NewGuid():N}");
        Directory.CreateDirectory(stagingDir);

        try
        {
            var normalizedStaging = EnsureTrailingSeparator(stagingDir);
            var normalizedDest = EnsureTrailingSeparator(destinationDir);

            using (var archive = ZipFile.OpenRead(zipPath))
            {
                // Validate every entry upfront before extracting anything (fail closed on Zip-Slip).
                foreach (var entry in archive.Entries)
                {
                    ValidateZipEntryPath(entry.FullName, destinationDir, normalizedDest);
                    ValidateZipEntryPath(entry.FullName, stagingDir, normalizedStaging);
                }

                foreach (var entry in archive.Entries)
                {
                    var targetEntryPath = Path.GetFullPath(Path.Combine(stagingDir, entry.FullName));
                    if (string.IsNullOrEmpty(entry.Name) &&
                        (entry.FullName.EndsWith('/') || entry.FullName.EndsWith('\\')))
                    {
                        continue;
                    }

                    if (!ShouldKeepRuntimeEntry(entry.FullName))
                    {
                        continue;
                    }

                    var entryParent = Path.GetDirectoryName(targetEntryPath);
                    if (!string.IsNullOrEmpty(entryParent))
                    {
                        Directory.CreateDirectory(entryParent);
                    }

                    entry.ExtractToFile(targetEntryPath, overwrite: true);
                }
            }

            var contentRoot = ResolveExtractedContentRoot(stagingDir);
            CopyDirectoryContents(contentRoot, destinationDir);
        }
        finally
        {
            CleanupDirectoryBestEffort(stagingDir);
        }
    }

    private static void ValidateZipEntryPath(string entryFullName, string baseDir, string normalizedBaseDir)
    {
        if (string.IsNullOrWhiteSpace(entryFullName) || Path.IsPathRooted(entryFullName))
        {
            throw new InvalidDataException($"Zip entry '{entryFullName}' is invalid or rooted.");
        }

        var candidate = Path.GetFullPath(Path.Combine(baseDir, entryFullName));
        var isDirectoryEntry = entryFullName.EndsWith('/') || entryFullName.EndsWith('\\');
        var candidateToCheck = isDirectoryEntry ? EnsureTrailingSeparator(candidate) : candidate;

        if (!candidateToCheck.StartsWith(normalizedBaseDir, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException(
                $"Zip entry '{entryFullName}' resolves outside destination directory '{baseDir}'.");
        }
    }

    private static string ResolveExtractedContentRoot(string stagingDir)
    {
        var current = stagingDir;
        while (Directory.GetFiles(current).Length == 0)
        {
            var subDirs = Directory.GetDirectories(current);
            if (subDirs.Length != 1)
            {
                break;
            }

            current = subDirs[0];
        }

        if (File.Exists(Path.Combine(current, LlamaServerExeName)))
        {
            return current;
        }

        var nestedExe = Directory
            .EnumerateFiles(current, LlamaServerExeName, SearchOption.AllDirectories)
            .OrderBy(static p => p, StringComparer.OrdinalIgnoreCase)
            .FirstOrDefault();

        return nestedExe is not null
            ? Path.GetDirectoryName(nestedExe)!
            : current;
    }

    private static void CopyDirectoryContents(string sourceDir, string destinationDir)
    {
        foreach (var dirPath in Directory.EnumerateDirectories(sourceDir, "*", SearchOption.AllDirectories))
        {
            var relative = Path.GetRelativePath(sourceDir, dirPath);
            Directory.CreateDirectory(Path.Combine(destinationDir, relative));
        }

        foreach (var filePath in Directory.EnumerateFiles(sourceDir, "*", SearchOption.AllDirectories))
        {
            var relative = Path.GetRelativePath(sourceDir, filePath);
            var destFile = Path.Combine(destinationDir, relative);
            var destParent = Path.GetDirectoryName(destFile);
            if (!string.IsNullOrEmpty(destParent))
            {
                Directory.CreateDirectory(destParent);
            }

            File.Copy(filePath, destFile, overwrite: true);
        }
    }

    private static bool VerifyFileSha256(string filePath, string expectedSha256)
    {
        using var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read);
        var hashBytes = SHA256.HashData(stream);
        var actualHex = Convert.ToHexString(hashBytes);
        return string.Equals(actualHex, expectedSha256.Trim(), StringComparison.OrdinalIgnoreCase);
    }

    private static string EnsureTrailingSeparator(string path) =>
        Path.TrimEndingDirectorySeparator(Path.GetFullPath(path)) + Path.DirectorySeparatorChar;

    private static void CleanupFileBestEffort(string filePath)
    {
        if (!File.Exists(filePath))
        {
            return;
        }

        try
        {
            File.Delete(filePath);
        }
        catch
        {
            // Best-effort cleanup inside managed directories.
        }
    }

    private static void CleanupDirectoryBestEffort(string dirPath)
    {
        if (!Directory.Exists(dirPath))
        {
            return;
        }

        try
        {
            Directory.Delete(dirPath, recursive: true);
        }
        catch
        {
            // Best-effort cleanup of staging directory.
        }
    }
}
