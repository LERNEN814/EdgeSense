namespace EdgeSense.Core.Paths;

public sealed record CacheMaintenanceReport(
    int DeletedFiles,
    long FreedBytes,
    int SkippedLockedFiles,
    long RemainingBytes);

/// <summary>
/// Governs <see cref="EdgeSensePaths.CacheDir"/> by deduplicating stale OpenVINO NPU blobs,
/// enforcing an LRU size quota, and supporting full manual cleanup while protecting active downloads
/// and gracefully skipping locked files.
/// </summary>
public sealed class CacheMaintenanceService
{
    public const long DefaultQuotaBytes = 256L * 1024 * 1024;

    private readonly EdgeSensePaths _paths;

    public CacheMaintenanceService(EdgeSensePaths paths)
    {
        ArgumentNullException.ThrowIfNull(paths);
        _paths = paths;
    }

    public CacheMaintenanceReport RunMaintenance(long maxBytes = DefaultQuotaBytes)
    {
        long quota = Math.Max(0, maxBytes);
        if (!Directory.Exists(_paths.CacheDir))
        {
            return new CacheMaintenanceReport(0, 0, 0, 0);
        }

        int deletedFiles = 0;
        long freedBytes = 0;
        int skippedLocked = 0;

        // 1. Deduplicate OpenVINO compiled blobs, keeping only the most recently written blob.
        string? protectedNewestBlob = null;
        var failedLockedPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (Directory.Exists(_paths.OpenVinoCacheDir))
        {
            var blobs = EnumerateFilesSafe(_paths.OpenVinoCacheDir, "*.blob", SearchOption.TopDirectoryOnly)
                .OrderByDescending(static f => f.LastWriteTimeUtc)
                .ToList();

            if (blobs.Count > 0)
            {
                protectedNewestBlob = blobs[0].FullName;
                for (int i = 1; i < blobs.Count; i++)
                {
                    if (!TryDeleteFile(blobs[i], ref deletedFiles, ref freedBytes, ref skippedLocked))
                    {
                        failedLockedPaths.Add(blobs[i].FullName);
                    }
                }
            }
        }

        // 2. Enforce total cache directory quota using LRU order (oldest LastWriteTimeUtc first).
        var allFiles = EnumerateFilesSafe(_paths.CacheDir, "*", SearchOption.AllDirectories);
        long totalBytes = 0;
        foreach (var file in allFiles)
        {
            totalBytes += SafeGetLength(file);
        }

        if (totalBytes > quota)
        {
            var candidates = allFiles
                .Where(f => !failedLockedPaths.Contains(f.FullName) &&
                            !IsMaintenanceProtectedFile(f.FullName, protectedNewestBlob))
                .OrderBy(static f => f.LastWriteTimeUtc)
                .ToList();

            foreach (var candidate in candidates)
            {
                if (totalBytes <= quota)
                {
                    break;
                }

                long len = SafeGetLength(candidate);
                if (TryDeleteFile(candidate, ref deletedFiles, ref freedBytes, ref skippedLocked))
                {
                    totalBytes = Math.Max(0, totalBytes - len);
                }
            }
        }

        PruneEmptySubdirectories(_paths.CacheDir, _paths.OpenVinoCacheDir);
        long remainingBytes = ComputeDirectorySize(_paths.CacheDir);
        return new CacheMaintenanceReport(deletedFiles, freedBytes, skippedLocked, remainingBytes);
    }

    public CacheMaintenanceReport ClearAll(bool includeOpenVinoBlobs = true)
    {
        if (!Directory.Exists(_paths.CacheDir))
        {
            return new CacheMaintenanceReport(0, 0, 0, 0);
        }

        int deletedFiles = 0;
        long freedBytes = 0;
        int skippedLocked = 0;

        var openVinoPrefix = _paths.OpenVinoCacheDir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
            + Path.DirectorySeparatorChar;
        var allFiles = EnumerateFilesSafe(_paths.CacheDir, "*", SearchOption.AllDirectories);
        foreach (var file in allFiles)
        {
            if (IsProtectedMarkerOrDownloadFile(file.FullName))
            {
                continue;
            }

            if (!includeOpenVinoBlobs &&
                file.FullName.StartsWith(openVinoPrefix, StringComparison.OrdinalIgnoreCase) &&
                file.Extension.Equals(".blob", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            TryDeleteFile(file, ref deletedFiles, ref freedBytes, ref skippedLocked);
        }

        PruneEmptySubdirectories(_paths.CacheDir, _paths.OpenVinoCacheDir);
        long remainingBytes = ComputeDirectorySize(_paths.CacheDir);
        return new CacheMaintenanceReport(deletedFiles, freedBytes, skippedLocked, remainingBytes);
    }

    public (int FileCount, long TotalBytes) MeasureCacheUsage()
    {
        if (!Directory.Exists(_paths.CacheDir))
        {
            return (0, 0);
        }

        var files = EnumerateFilesSafe(_paths.CacheDir, "*", SearchOption.AllDirectories);
        long totalBytes = 0;
        foreach (var file in files)
        {
            totalBytes += SafeGetLength(file);
        }

        return (files.Count, totalBytes);
    }

    private static bool IsProtectedMarkerOrDownloadFile(string fullPath)
    {
        var name = Path.GetFileName(fullPath);
        return name.EndsWith(".part", StringComparison.OrdinalIgnoreCase) ||
               name.EndsWith(".download", StringComparison.OrdinalIgnoreCase) ||
               name.EndsWith(".verified.sha256", StringComparison.OrdinalIgnoreCase) ||
               name.StartsWith(".runtime-verified.", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsMaintenanceProtectedFile(string fullPath, string? protectedNewestBlob)
    {
        if (IsProtectedMarkerOrDownloadFile(fullPath))
        {
            return true;
        }

        return !string.IsNullOrEmpty(protectedNewestBlob) &&
               string.Equals(fullPath, protectedNewestBlob, StringComparison.OrdinalIgnoreCase);
    }

    private static bool TryDeleteFile(
        FileInfo file,
        ref int deletedFiles,
        ref long freedBytes,
        ref int skippedLocked)
    {
        try
        {
            if (!file.Exists)
            {
                return false;
            }

            long len = SafeGetLength(file);
            file.Attributes = FileAttributes.Normal;
            file.Delete();
            deletedFiles++;
            freedBytes += len;
            return true;
        }
        catch (IOException)
        {
            skippedLocked++;
            return false;
        }
        catch (UnauthorizedAccessException)
        {
            skippedLocked++;
            return false;
        }
    }

    private static List<FileInfo> EnumerateFilesSafe(string directory, string pattern, SearchOption option)
    {
        var results = new List<FileInfo>();
        try
        {
            foreach (var path in Directory.EnumerateFiles(directory, pattern, option))
            {
                try
                {
                    results.Add(new FileInfo(path));
                }
                catch
                {
                }
            }
        }
        catch
        {
        }

        return results;
    }

    private static long SafeGetLength(FileInfo file)
    {
        try
        {
            return file.Exists ? file.Length : 0;
        }
        catch
        {
            return 0;
        }
    }

    private static long ComputeDirectorySize(string directory)
    {
        long total = 0;
        foreach (var file in EnumerateFilesSafe(directory, "*", SearchOption.AllDirectories))
        {
            total += SafeGetLength(file);
        }

        return total;
    }

    private static void PruneEmptySubdirectories(string cacheRoot, string openVinoDir)
    {
        try
        {
            var dirs = Directory.EnumerateDirectories(cacheRoot, "*", SearchOption.AllDirectories)
                .OrderByDescending(static d => d.Length)
                .ToList();

            foreach (var dir in dirs)
            {
                if (string.Equals(dir, openVinoDir, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                try
                {
                    if (!Directory.EnumerateFileSystemEntries(dir).Any())
                    {
                        Directory.Delete(dir, recursive: false);
                    }
                }
                catch
                {
                }
            }
        }
        catch
        {
        }
    }
}
