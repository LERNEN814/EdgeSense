using EdgeSense.Core.Ai;
using EdgeSense.Core.Collections;
using EdgeSense.Core.Memory;
using EdgeSense.Core.Motion;
using EdgeSense.Core.Paths;
using EdgeSense.Shell.Windows;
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

    [Fact]
    public void CacheMaintenanceService_ClearAll_ProtectsVerificationMarkersAndSiblingDirs_AndRunMaintenanceCountsLockedBlobOnce()
    {
        var root = CreateTempRoot();
        var paths = new EdgeSensePaths(root);
        paths.EnsureCreated();

        var lockedOlderBlob = Path.Combine(paths.OpenVinoCacheDir, "older.blob");
        var newerBlob = Path.Combine(paths.OpenVinoCacheDir, "newer.blob");
        File.WriteAllBytes(lockedOlderBlob, new byte[4096]);
        File.WriteAllBytes(newerBlob, new byte[2048]);
        File.SetLastWriteTimeUtc(lockedOlderBlob, DateTime.UtcNow.AddHours(-3));
        File.SetLastWriteTimeUtc(newerBlob, DateTime.UtcNow.AddMinutes(-2));

        var verifiedSha = Path.Combine(paths.CacheDir, "model.verified.sha256");
        var runtimeMarker = Path.Combine(paths.CacheDir, ".runtime-verified.b12939");
        File.WriteAllText(verifiedSha, "sha256");
        File.WriteAllText(runtimeMarker, "ok");

        // Sibling directory sharing OpenVinoCacheDir string prefix ("openvino" vs "openvino-extra")
        var siblingDir = Path.Combine(paths.CacheDir, "openvino-extra");
        Directory.CreateDirectory(siblingDir);
        var siblingBlob = Path.Combine(siblingDir, "stale.blob");
        File.WriteAllBytes(siblingBlob, new byte[1024]);

        var service = new CacheMaintenanceService(paths);
        CacheMaintenanceReport maintenanceReport;
        using (new FileStream(lockedOlderBlob, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            maintenanceReport = service.RunMaintenance(maxBytes: 100);
        }

        // Locked older.blob must be counted ONCE across Step 1 + Step 2, not twice.
        Assert.Equal(1, maintenanceReport.SkippedLockedFiles);
        Assert.True(File.Exists(lockedOlderBlob));
        Assert.True(File.Exists(newerBlob));

        // Recreate siblingBlob to test ClearAll(includeOpenVinoBlobs: false) prefix boundary and marker protection.
        Directory.CreateDirectory(siblingDir);
        File.WriteAllBytes(siblingBlob, new byte[1024]);

        var clearReport = service.ClearAll(includeOpenVinoBlobs: false);
        Assert.True(File.Exists(verifiedSha));
        Assert.True(File.Exists(runtimeMarker));
        Assert.True(File.Exists(newerBlob));
        Assert.False(File.Exists(siblingBlob));
        Assert.True(clearReport.DeletedFiles >= 1);
    }

    [Fact]
    public void SingleInstanceGuard_HandlesContentionAndUnauthorizedAccess_WithoutThrowing()
    {
        var mutexName = $@"Local\EdgeSense_UnitTest_{Guid.NewGuid():N}";
        using (var first = SingleInstanceGuard.TryAcquire(mutexName))
        {
            Assert.NotNull(first);
            using var duplicate = SingleInstanceGuard.TryAcquire(mutexName);
            Assert.Null(duplicate);
        }

        using (var reacquired = SingleInstanceGuard.TryAcquire(mutexName))
        {
            Assert.NotNull(reacquired);
        }

        var denied = SingleInstanceGuard.TryAcquire(
            mutexName,
            static _ => throw new UnauthorizedAccessException("Elevated instance owns mutex."));
        Assert.Null(denied);
    }

    [Fact]
    public void DrawerSettingsGuard_IgnoresNonInputChrome_AndPreservesUnsavedEditsAcrossReopen()
    {
        var guard = new DrawerSettingsGuard();
        Assert.True(guard.ShouldRepopulateOnTabOpen(anySecretDirty: false));

        guard.MarkPopulated();
        Assert.False(guard.IsDirty(anySecretDirty: false));

        // Scrolling, progress bar ticks, ComboBox dropdown toggle, and read-only boxes must NOT dirty Settings.
        Assert.False(guard.RecordInputChange(SettingsInputSourceKind.ScrollBar, isPopulating: false, isSettingsVisible: true));
        Assert.False(guard.RecordInputChange(SettingsInputSourceKind.ProgressBar, isPopulating: false, isSettingsVisible: true));
        Assert.False(guard.RecordInputChange(SettingsInputSourceKind.ComboBoxDropdownToggle, isPopulating: false, isSettingsVisible: true));
        Assert.False(guard.RecordInputChange(SettingsInputSourceKind.ReadOnlyTextBox, isPopulating: false, isSettingsVisible: true));
        Assert.False(guard.RecordInputChange(SettingsInputSourceKind.Other, isPopulating: false, isSettingsVisible: true));
        Assert.False(guard.IsDirty(anySecretDirty: false));
        Assert.True(guard.ShouldRepopulateOnTabOpen(anySecretDirty: false));

        // Real editable input marks Settings dirty and prevents SelectTab(Settings) from wiping unsaved edits.
        Assert.True(guard.RecordInputChange(SettingsInputSourceKind.EditableTextBox, isPopulating: false, isSettingsVisible: true));
        Assert.True(guard.IsDirty(anySecretDirty: false));
        Assert.False(guard.ShouldRepopulateOnTabOpen(anySecretDirty: false));

        // Saving/repopulating clears dirty state; secret-only edits also block repopulation.
        guard.MarkPopulated();
        Assert.False(guard.IsDirty(anySecretDirty: false));
        Assert.True(guard.ShouldRepopulateOnTabOpen(anySecretDirty: false));
        Assert.False(guard.ShouldRepopulateOnTabOpen(anySecretDirty: true));
    }

    [Fact]
    public void EdgeDockGeometry_ComputeDrawerPhysicalAnchor_ComputesPhysicalOriginAndSlideAcrossMonitors()
    {
        var primaryAnchor = EdgeDockGeometry.ComputeDrawerPhysicalAnchor(
            workAreaLeftPx: 0,
            workAreaTopPx: 0,
            workAreaDip: new DockRect(0, 0, 1920, 1040),
            scale: 1.0,
            drawerWidth: 380,
            margin: 12);
        Assert.Equal(1528, primaryAnchor.BaseLeftPx);
        Assert.Equal(12, primaryAnchor.BaseTopPx);
        Assert.Equal(1570, primaryAnchor.SlideLeftPx(42.0));

        // Negative-X secondary monitor at 150% DPI scaling
        var secondaryWorkAreaDip = new DockRect(-2560 / 1.5, 120 / 1.5, 2560 / 1.5, 1400 / 1.5);
        var secondaryAnchor = EdgeDockGeometry.ComputeDrawerPhysicalAnchor(
            workAreaLeftPx: -2560,
            workAreaTopPx: 120,
            workAreaDip: secondaryWorkAreaDip,
            scale: 1.5,
            drawerWidth: 380,
            margin: 12);
        // Right edge is 0 px; margin 12*1.5=18px, width 380*1.5=570px => BaseLeftPx = -588, BaseTopPx = 138
        Assert.Equal(-588, secondaryAnchor.BaseLeftPx);
        Assert.Equal(138, secondaryAnchor.BaseTopPx);
        Assert.Equal(-588 + 63, secondaryAnchor.SlideLeftPx(42.0));
    }

    [Fact]
    public async Task BoundedAsyncLoader_ThrottlesConcurrency_CachesHits_AndHonorsCancellation()
    {
        var loader = new BoundedAsyncLoader<string, string>(capacity: 8, maxConcurrency: 3, StringComparer.OrdinalIgnoreCase);
        int inFlight = 0;
        int maxObserved = 0;
        int factoryCalls = 0;

        var tasks = Enumerable.Range(0, 16)
            .Select(i => loader.LoadAsync(
                $"img-{i}",
                (key, _) =>
                {
                    int current = Interlocked.Increment(ref inFlight);
                    Interlocked.Increment(ref factoryCalls);
                    int snapshot;
                    while (current > (snapshot = Volatile.Read(ref maxObserved)))
                    {
                        Interlocked.CompareExchange(ref maxObserved, current, snapshot);
                    }

                    Thread.Sleep(35);
                    Interlocked.Decrement(ref inFlight);
                    return $"decoded:{key}";
                },
                CancellationToken.None))
            .ToArray();

        var results = await Task.WhenAll(tasks);
        Assert.Equal(16, results.Length);
        Assert.All(results, static r => Assert.StartsWith("decoded:img-", r));
        Assert.InRange(maxObserved, 1, 3);

        // Cache hit on one of the newest 8 keys must NOT invoke factory again
        int callsBeforeHit = Volatile.Read(ref factoryCalls);
        var hit = await loader.LoadAsync("IMG-15", (_, _) => throw new InvalidOperationException("Should hit cache"), CancellationToken.None);
        Assert.Equal("decoded:img-15", hit);
        Assert.Equal(callsBeforeHit, Volatile.Read(ref factoryCalls));

        // Pre-cancelled token returns null without calling loader
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var cancelled = await loader.LoadAsync("never-loaded", (_, _) => throw new InvalidOperationException("Should not run"), cts.Token);
        Assert.Null(cancelled);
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
