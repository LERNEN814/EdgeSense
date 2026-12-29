using EdgeSense.Core.Ai;
using EdgeSense.Core.Collections;
using EdgeSense.Core.Memory;
using EdgeSense.Core.Paths;
using Xunit;

namespace EdgeSense.Core.Tests;

public sealed class V2CoreInfraTests : IDisposable
{
    private readonly List<string> _tempRoots = [];

    [Fact]
    public void NativePixelBuffer_ReadsWrites_HandlesDoubleDispose_AndDefersFreeUntilLeaseReleased()
    {
        var buffer = NativePixelBuffer.Allocate(4096);
        buffer.Memory.Span.Fill(0x5A);
        Assert.NotEqual(IntPtr.Zero, buffer.Pointer);
        Assert.Equal(4096, buffer.ByteLength);
        Assert.False(buffer.IsDisposed);

        var lease = buffer.TryAcquireLease();
        Assert.NotNull(lease);

        buffer.Dispose();
        buffer.Dispose(); // idempotent double-dispose
        Assert.True(buffer.IsDisposed);
        Assert.Null(buffer.TryAcquireLease());

        // Native memory stays alive and readable until lease is released
        Assert.NotEqual(IntPtr.Zero, buffer.Pointer);
        Assert.Equal(0x5A, buffer.Memory.Span[4095]);

        lease!.Dispose();
        lease.Dispose(); // idempotent lease dispose
        Assert.Equal(IntPtr.Zero, buffer.Pointer);
    }

    [Fact]
    public void NativePixelBuffer_ZeroOrNegativeSize_ThrowsArgumentOutOfRange()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => NativePixelBuffer.Allocate(0));
        Assert.Throws<ArgumentOutOfRangeException>(() => NativePixelBuffer.Allocate(-16));
    }

    [Fact]
    public void CacheMaintenanceService_DedupsOpenVinoBlobs_EnforcesQuota_AndPreservesPartAndLockedFiles()
    {
        var root = CreateTempRoot();
        var paths = new EdgeSensePaths(root);
        paths.EnsureCreated();

        // Two OpenVINO blobs: older should be deduped, newer kept
        var olderBlob = Path.Combine(paths.OpenVinoCacheDir, "older.blob");
        var newerBlob = Path.Combine(paths.OpenVinoCacheDir, "newer.blob");
        File.WriteAllBytes(olderBlob, new byte[4096]);
        File.WriteAllBytes(newerBlob, new byte[4096]);
        File.SetLastWriteTimeUtc(olderBlob, DateTime.UtcNow.AddHours(-2));
        File.SetLastWriteTimeUtc(newerBlob, DateTime.UtcNow.AddMinutes(-5));

        // Shader/temp cache files exceeding 8 KB quota
        var subDir = Path.Combine(paths.CacheDir, "a", "b");
        Directory.CreateDirectory(subDir);
        var oldCache1 = Path.Combine(subDir, "old1.bin");
        var oldCache2 = Path.Combine(subDir, "old2.bin");
        var recentCache = Path.Combine(subDir, "recent.bin");
        File.WriteAllBytes(oldCache1, new byte[4096]);
        File.WriteAllBytes(oldCache2, new byte[4096]);
        File.WriteAllBytes(recentCache, new byte[2048]);
        File.SetLastWriteTimeUtc(oldCache1, DateTime.UtcNow.AddHours(-5));
        File.SetLastWriteTimeUtc(oldCache2, DateTime.UtcNow.AddHours(-4));
        File.SetLastWriteTimeUtc(recentCache, DateTime.UtcNow.AddMinutes(-1));

        // Protected files that must NEVER be deleted
        var activePart = Path.Combine(paths.CacheDir, "model.gguf.part");
        var activeDownload = Path.Combine(paths.CacheDir, "asset.download");
        var verifiedMarker = Path.Combine(paths.CacheDir, "model.verified.sha256");
        File.WriteAllBytes(activePart, new byte[1024]);
        File.WriteAllBytes(activeDownload, new byte[1024]);
        File.WriteAllText(verifiedMarker, "abc");

        // Locked file that must be skipped without aborting remaining cleanup
        var lockedFile = Path.Combine(subDir, "locked.bin");
        File.WriteAllBytes(lockedFile, new byte[2048]);
        File.SetLastWriteTimeUtc(lockedFile, DateTime.UtcNow.AddHours(-6));

        var service = new CacheMaintenanceService(paths);
        CacheMaintenanceReport report;
        using (new FileStream(lockedFile, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            report = service.RunMaintenance(maxBytes: 10_000);
        }

        Assert.False(File.Exists(olderBlob));
        Assert.True(File.Exists(newerBlob));
        Assert.False(File.Exists(oldCache1));
        Assert.True(File.Exists(activePart));
        Assert.True(File.Exists(activeDownload));
        Assert.True(File.Exists(verifiedMarker));
        Assert.True(File.Exists(lockedFile));
        Assert.True(report.DeletedFiles >= 2);
        Assert.True(report.FreedBytes >= 8192);
        Assert.True(report.SkippedLockedFiles >= 1);

        // ClearAll cleans everything except active .part/.download
        var clearReport = service.ClearAll(includeOpenVinoBlobs: true);
        Assert.False(File.Exists(newerBlob));
        Assert.False(File.Exists(recentCache));
        Assert.True(File.Exists(activePart));
        Assert.True(File.Exists(activeDownload));
        Assert.True(clearReport.DeletedFiles >= 2);
    }

    [Fact]
    public void BoundedLruCache_EvictsLeastRecentlyUsed_AndRefreshesRecencyOnGet()
    {
        var cache = new BoundedLruCache<string, int>(capacity: 2, StringComparer.OrdinalIgnoreCase);
        cache.Set("a", 1);
        cache.Set("b", 2);
        Assert.True(cache.TryGet("A", out var aVal) && aVal == 1); // refreshes "a"
        cache.Set("c", 3); // evicts "b"
        Assert.False(cache.TryGet("b", out _));
        Assert.True(cache.TryGet("a", out _));
        Assert.True(cache.TryGet("c", out _));
        Assert.Equal(2, cache.Count);

        cache.Clear();
        Assert.Equal(0, cache.Count);
    }

    [Fact]
    public void StreamingDeltaCoalescer_CombinesBurstChunks_AndDrainsCleanly()
    {
        var coalescer = new StreamingDeltaCoalescer();
        Assert.False(coalescer.HasPending);
        for (int i = 0; i < 50; i++)
        {
            coalescer.Append($"t{i}|");
        }

        Assert.True(coalescer.HasPending);
        var delta = coalescer.Drain();
        Assert.False(coalescer.HasPending);
        Assert.Equal(string.Concat(Enumerable.Range(0, 50).Select(i => $"t{i}|")), delta);
        Assert.Equal(string.Empty, coalescer.Drain());
    }

    [Fact]
    public void EdgeSensePaths_GetSingleInstanceMutexName_IsDeterministicAndRootScoped()
    {
        var rootA = CreateTempRoot();
        var rootB = CreateTempRoot();

        var pathsA1 = new EdgeSensePaths(rootA);
        var pathsA2 = new EdgeSensePaths(rootA.ToLowerInvariant() + Path.DirectorySeparatorChar);
        var pathsB = new EdgeSensePaths(rootB);

        var mutexA1 = pathsA1.GetSingleInstanceMutexName();
        var mutexA2 = pathsA2.GetSingleInstanceMutexName();
        var mutexB = pathsB.GetSingleInstanceMutexName();

        Assert.StartsWith(@"Local\EdgeSense_SingleInstance_", mutexA1, StringComparison.Ordinal);
        Assert.Equal(mutexA1, mutexA2);
        Assert.NotEqual(mutexA1, mutexB);
    }

    private string CreateTempRoot()
    {
        var repoRoot = EdgeSensePaths.DetectRootDir(AppContext.BaseDirectory);
        var tempRoot = Path.Combine(repoRoot, ".caches", "test-tmp", $"v2-core-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);
        File.WriteAllText(Path.Combine(tempRoot, EdgeSensePaths.RootMarkerFileName), "test");
        _tempRoots.Add(tempRoot);
        return tempRoot;
    }

    public void Dispose()
    {
        foreach (var root in _tempRoots)
        {
            try
            {
                if (Directory.Exists(root))
                {
                    Directory.Delete(root, recursive: true);
                }
            }
            catch
            {
            }
        }
    }
}
