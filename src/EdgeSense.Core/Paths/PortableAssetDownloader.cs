using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;

namespace EdgeSense.Core.Paths;

internal sealed record PortableAssetSpec(
    string Id,
    string DisplayName,
    string FileName,
    string Url,
    string ExpectedSha256,
    long ExpectedMinBytes);

internal sealed record PortableAssetStatus(
    string Id,
    string DisplayName,
    string FileName,
    string FullPath,
    bool IsReady,
    long BytesOnDisk,
    long? ExpectedBytes,
    bool Sha256Verified);

internal sealed record PortableDownloadProgress(
    string ArtifactId,
    string DisplayName,
    long BytesDownloaded,
    long? TotalBytes,
    double BytesPerSecond);

/// <summary>
/// Shared atomic downloader with HTTP Range resume, SHA-256 verification, and
/// <c>.verified.sha256</c> sidecar caching strictly inside a managed directory.
/// </summary>
internal static class PortableAssetDownloader
{
    private const string VerifiedMarkerSuffix = ".verified.sha256";

    public static PortableAssetStatus InspectAsset(
        string baseDir,
        PortableAssetSpec spec,
        bool verifyIntegrity)
    {
        var fullPath = ResolveAssetPath(baseDir, spec.FileName);
        var partPath = $"{fullPath}.part";
        long? expectedBytes = spec.ExpectedMinBytes > 0 ? spec.ExpectedMinBytes : null;

        if (!File.Exists(fullPath))
        {
            var partialBytes = File.Exists(partPath) ? new FileInfo(partPath).Length : 0L;
            return new PortableAssetStatus(
                spec.Id,
                spec.DisplayName,
                spec.FileName,
                fullPath,
                IsReady: false,
                BytesOnDisk: partialBytes,
                ExpectedBytes: expectedBytes,
                Sha256Verified: false);
        }

        var fileInfo = new FileInfo(fullPath);
        var actualBytes = fileInfo.Length;
        if (actualBytes < spec.ExpectedMinBytes)
        {
            return new PortableAssetStatus(
                spec.Id,
                spec.DisplayName,
                spec.FileName,
                fullPath,
                IsReady: false,
                BytesOnDisk: actualBytes,
                ExpectedBytes: expectedBytes,
                Sha256Verified: false);
        }

        if (string.IsNullOrWhiteSpace(spec.ExpectedSha256))
        {
            return new PortableAssetStatus(
                spec.Id,
                spec.DisplayName,
                spec.FileName,
                fullPath,
                IsReady: true,
                BytesOnDisk: actualBytes,
                ExpectedBytes: expectedBytes,
                Sha256Verified: false);
        }

        var shaVerified = CheckModelShaVerified(fullPath, fileInfo, spec.ExpectedSha256, verifyIntegrity);
        var isReady = !verifyIntegrity || shaVerified;
        return new PortableAssetStatus(
            spec.Id,
            spec.DisplayName,
            spec.FileName,
            fullPath,
            IsReady: isReady,
            BytesOnDisk: actualBytes,
            ExpectedBytes: expectedBytes,
            Sha256Verified: shaVerified);
    }

    public static string? ResolveReadyArtifactPath(string baseDir, PortableAssetSpec? spec)
    {
        if (spec is null)
        {
            return null;
        }

        var fullPath = ResolveAssetPath(baseDir, spec.FileName);
        if (!File.Exists(fullPath))
        {
            return null;
        }

        var length = new FileInfo(fullPath).Length;
        return length >= spec.ExpectedMinBytes ? fullPath : null;
    }

    public static async Task EnsureAssetsDownloadedAsync(
        HttpClient httpClient,
        string baseDir,
        IEnumerable<PortableAssetSpec> specs,
        IProgress<PortableDownloadProgress>? progress,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(httpClient);
        ArgumentException.ThrowIfNullOrWhiteSpace(baseDir);
        ArgumentNullException.ThrowIfNull(specs);

        Directory.CreateDirectory(baseDir);

        foreach (var spec in specs)
        {
            ct.ThrowIfCancellationRequested();

            var status = InspectAsset(baseDir, spec, verifyIntegrity: true);
            if (status.IsReady)
            {
                progress?.Report(new PortableDownloadProgress(
                    spec.Id,
                    spec.DisplayName,
                    status.BytesOnDisk,
                    status.BytesOnDisk,
                    0));
                continue;
            }

            await DownloadAndInstallAssetAsync(httpClient, spec, status.FullPath, progress, ct)
                .ConfigureAwait(false);
        }
    }

    public static string ResolveAssetPath(string baseDir, string fileName)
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

    private static async Task DownloadAndInstallAssetAsync(
        HttpClient httpClient,
        PortableAssetSpec spec,
        string targetPath,
        IProgress<PortableDownloadProgress>? progress,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(spec.Url) ||
            !Uri.TryCreate(spec.Url, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            throw new InvalidOperationException(
                $"Asset '{spec.FileName}' does not have a valid HTTP/HTTPS download URL.");
        }

        var supportsResume = !string.IsNullOrWhiteSpace(spec.ExpectedSha256);
        var partPath = supportsResume
            ? $"{targetPath}.part"
            : $"{targetPath}.part.{Guid.NewGuid():N}";

        try
        {
            var existingLen = supportsResume && File.Exists(partPath)
                ? new FileInfo(partPath).Length
                : 0L;

            using var initialResponse = await SendDownloadRequestAsync(httpClient, uri, existingLen, ct)
                .ConfigureAwait(false);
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
                        CleanupFileBestEffort(partPath);
                        retryResponse = await SendDownloadRequestAsync(httpClient, uri, 0, ct).ConfigureAwait(false);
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
                    CleanupFileBestEffort(partPath);
                    retryResponse = await SendDownloadRequestAsync(httpClient, uri, 0, ct).ConfigureAwait(false);
                    retryResponse.EnsureSuccessStatusCode();
                    activeResponse = retryResponse;
                    appendMode = false;
                    existingLen = 0;
                    totalBytes = activeResponse.Content.Headers.ContentLength;
                }
                else
                {
                    activeResponse.EnsureSuccessStatusCode();
                    appendMode = false;
                    existingLen = 0;
                    totalBytes = activeResponse.Content.Headers.ContentLength;
                }

                await StreamToPartFileAsync(
                        spec,
                        activeResponse,
                        partPath,
                        appendMode,
                        existingLen,
                        totalBytes,
                        progress,
                        ct)
                    .ConfigureAwait(false);
            }
            finally
            {
                retryResponse?.Dispose();
            }

            var finalBytes = new FileInfo(partPath).Length;
            if (finalBytes < spec.ExpectedMinBytes)
            {
                CleanupFileBestEffort(partPath);
                throw new InvalidDataException(
                    $"Downloaded '{spec.FileName}' is smaller than expected ({finalBytes} < {spec.ExpectedMinBytes} bytes).");
            }

            if (supportsResume && !VerifyFileSha256(partPath, spec.ExpectedSha256))
            {
                CleanupFileBestEffort(partPath);
                throw new InvalidDataException(
                    $"SHA-256 mismatch for '{spec.FileName}'. Expected '{spec.ExpectedSha256.Trim()}'.");
            }

            File.Move(partPath, targetPath, overwrite: true);

            if (supportsResume)
            {
                var installedInfo = new FileInfo(targetPath);
                WriteModelVerifiedMarkerBestEffort(
                    $"{targetPath}{VerifiedMarkerSuffix}",
                    FormatModelVerifiedStamp(spec.ExpectedSha256, installedInfo));
            }
        }
        finally
        {
            if (!supportsResume)
            {
                CleanupFileBestEffort(partPath);
            }
        }
    }

    private static Task<HttpResponseMessage> SendDownloadRequestAsync(
        HttpClient httpClient,
        Uri uri,
        long rangeFrom,
        CancellationToken ct)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, uri);
        if (rangeFrom > 0)
        {
            request.Headers.Range = new RangeHeaderValue(rangeFrom, null);
        }

        return httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
    }

    private static async Task StreamToPartFileAsync(
        PortableAssetSpec spec,
        HttpResponseMessage response,
        string partPath,
        bool appendMode,
        long initialBytes,
        long? totalBytes,
        IProgress<PortableDownloadProgress>? progress,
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
            progress?.Report(new PortableDownloadProgress(
                spec.Id,
                spec.DisplayName,
                bytesDownloaded,
                totalBytes,
                sessionBytes / elapsedSeconds));
        }

        await fileStream.FlushAsync(ct).ConfigureAwait(false);
    }

    private static bool CheckModelShaVerified(
        string filePath,
        FileInfo fileInfo,
        string expectedSha256,
        bool verifyIntegrity)
    {
        var expected = expectedSha256.Trim();
        var markerPath = $"{filePath}{VerifiedMarkerSuffix}";
        var expectedStamp = FormatModelVerifiedStamp(expected, fileInfo);

        if (!verifyIntegrity)
        {
            if (!File.Exists(markerPath))
            {
                return false;
            }

            var recorded = File.ReadAllText(markerPath).Trim();
            return string.Equals(recorded, expectedStamp, StringComparison.OrdinalIgnoreCase);
        }

        if (VerifyFileSha256(filePath, expected))
        {
            WriteModelVerifiedMarkerBestEffort(markerPath, expectedStamp);
            return true;
        }

        CleanupFileBestEffort(markerPath);
        return false;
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

    private static bool VerifyFileSha256(string filePath, string expectedSha256)
    {
        using var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read);
        var hashBytes = SHA256.HashData(stream);
        var actualHex = Convert.ToHexString(hashBytes);
        return string.Equals(actualHex, expectedSha256.Trim(), StringComparison.OrdinalIgnoreCase);
    }

    private static string EnsureTrailingSeparator(string path) =>
        Path.TrimEndingDirectorySeparator(Path.GetFullPath(path)) + Path.DirectorySeparatorChar;

    private static void CleanupFileBestEffort(string path)
    {
        if (!File.Exists(path))
        {
            return;
        }

        try
        {
            File.Delete(path);
        }
        catch
        {
            // Best-effort cleanup of incomplete or invalid files inside managed directories.
        }
    }
}
