using EdgeSense.Core.Paths;
using Xunit;

namespace EdgeSense.Core.Tests;

public sealed class EdgePathPolicyTests
{
    [Fact]
    public void AllResolvedPaths_StayStrictlyInsideRootDir_AndRejectTraversalAndSiblingBypass()
    {
        var tempRoot = Path.Combine(Path.GetFullPath("."), "test-root-" + Guid.NewGuid().ToString("N"));
        var siblingEvil = tempRoot + "-evil";
        var tempRootWithSep = Path.TrimEndingDirectorySeparator(tempRoot) + Path.DirectorySeparatorChar;
        try
        {
            var paths = new EdgeSensePaths(tempRoot);
            paths.EnsureCreated();

            Assert.StartsWith(tempRootWithSep, paths.VaultDir, StringComparison.OrdinalIgnoreCase);
            Assert.StartsWith(tempRootWithSep, paths.ClipboardDir, StringComparison.OrdinalIgnoreCase);
            Assert.StartsWith(tempRootWithSep, paths.IndexDbPath, StringComparison.OrdinalIgnoreCase);
            Assert.StartsWith(tempRootWithSep, paths.ModelsDir, StringComparison.OrdinalIgnoreCase);
            Assert.StartsWith(tempRootWithSep, paths.AudioModelsDir, StringComparison.OrdinalIgnoreCase);
            Assert.StartsWith(tempRootWithSep, paths.EmbeddingModelsDir, StringComparison.OrdinalIgnoreCase);
            Assert.StartsWith(tempRootWithSep, paths.CacheDir, StringComparison.OrdinalIgnoreCase);
            Assert.StartsWith(tempRootWithSep, paths.OpenVinoCacheDir, StringComparison.OrdinalIgnoreCase);
            Assert.StartsWith(tempRootWithSep, paths.LogsDir, StringComparison.OrdinalIgnoreCase);
            Assert.StartsWith(tempRootWithSep, paths.ConfigPath, StringComparison.OrdinalIgnoreCase);
            Assert.Equal(Path.Combine(paths.ModelsDir, "audio"), paths.AudioModelsDir);
            Assert.Equal(Path.Combine(paths.ModelsDir, "embedding"), paths.EmbeddingModelsDir);
            Assert.Equal(Path.Combine(paths.CacheDir, "openvino"), paths.OpenVinoCacheDir);
            Assert.True(Directory.Exists(paths.VaultDir));
            Assert.True(Directory.Exists(paths.ClipboardDir));
            Assert.True(Directory.Exists(Path.GetDirectoryName(paths.IndexDbPath)!));
            Assert.True(Directory.Exists(paths.AudioModelsDir));
            Assert.True(Directory.Exists(paths.EmbeddingModelsDir));
            Assert.True(Directory.Exists(paths.OpenVinoCacheDir));

            Assert.Throws<InvalidOperationException>(() => paths.ResolveDataRelativePath(@"..\..\Windows\System32"));
            Assert.Throws<InvalidOperationException>(() => paths.ResolveDataRelativePath(@"..\vault-evil\leak.txt"));
            Assert.Throws<InvalidOperationException>(() => paths.ResolveDataRelativePath(@"..\data-evil\x"));
            Assert.Throws<InvalidOperationException>(() => paths.ResolveDataRelativePath(@"C:\temp\evil.txt"));
            Assert.False(Directory.Exists(siblingEvil));

            var resolvedValid = paths.ResolveDataRelativePath(@"vault\note.txt");
            Assert.Equal(Path.Combine(paths.VaultDir, "note.txt"), resolvedValid, StringComparer.OrdinalIgnoreCase);
        }
        finally
        {
            if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, recursive: true);
        }
    }

    [Fact]
    public void DetectRootDir_RequiresMarkerFile_AndFailsClosedWhenMissing()
    {
        var tempRoot = Path.Combine(@"E:\Project\temp-builds", "marker-test-" + Guid.NewGuid().ToString("N"));
        var nestedApp = Path.Combine(tempRoot, "app", "sub");
        Directory.CreateDirectory(nestedApp);
        try
        {
            Assert.Throws<RootDirectoryNotFoundException>(() => EdgeSensePaths.DetectRootDir(nestedApp));

            File.WriteAllText(Path.Combine(tempRoot, EdgeSensePaths.RootMarkerFileName), "EdgeSense");
            var detected = EdgeSensePaths.DetectRootDir(nestedApp);
            Assert.Equal(Path.GetFullPath(tempRoot), detected, StringComparer.OrdinalIgnoreCase);
        }
        finally
        {
            if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, recursive: true);
        }
    }
}
