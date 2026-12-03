using EdgeSense.Core.Clipboard;
using EdgeSense.Core.Paths;
using EdgeSense.Core.Storage;
using Xunit;

namespace EdgeSense.Core.Tests;

public sealed class ClipboardServiceTests : IDisposable
{
    private readonly List<string> _tempRoots = new();

    private string CreateTempRoot()
    {
        var root = Path.Combine(@"E:\Project\temp-builds", "clip-test-" + Guid.NewGuid().ToString("N"));
        _tempRoots.Add(root);
        return root;
    }

    public void Dispose()
    {
        foreach (var root in _tempRoots)
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    private (ClipboardCoordinator Coord, EdgeSensePaths Paths, ClipboardRepository Repo) CreateHarness(
        int maxUnpinnedItems = 200,
        long maxImageBytes = 500L * 1024 * 1024)
    {
        var root = CreateTempRoot();
        var paths = new EdgeSensePaths(root);
        var db = new EdgeSenseDb(paths);
        db.Initialize();
        var repo = new ClipboardRepository(db);
        var coord = new ClipboardCoordinator(
            paths,
            repo,
            () => maxUnpinnedItems,
            () => maxImageBytes);
        return (coord, paths, repo);
    }

    private static ClipboardPayload TextPayload(string text) =>
        new(
            ClipboardKind.Text,
            text,
            null,
            null,
            new ClipboardPrivacyFlags(ExcludeFromMonitoring: false, CanIncludeInHistory: true));

    private static ClipboardPayload ImagePayload(int byteCount, int seed = 0)
    {
        var bytes = new byte[byteCount];
        var rng = new Random(seed);
        rng.NextBytes(bytes);
        return new ClipboardPayload(
            ClipboardKind.Image,
            null,
            bytes,
            null,
            new ClipboardPrivacyFlags(ExcludeFromMonitoring: false, CanIncludeInHistory: true));
    }

    [Fact]
    public async Task PrivacyMarkedClipboard_IsIgnored()
    {
        var (coord, _, _) = CreateHarness();
        Assert.Null(await coord.HandleIncomingAsync(new ClipboardPayload(
            ClipboardKind.Text, "secret-pw", null, null,
            new ClipboardPrivacyFlags(ExcludeFromMonitoring: true, CanIncludeInHistory: true))));
        Assert.Null(await coord.HandleIncomingAsync(new ClipboardPayload(
            ClipboardKind.Text, "secret-pw-2", null, null,
            new ClipboardPrivacyFlags(ExcludeFromMonitoring: false, CanIncludeInHistory: false))));
        Assert.Empty(await coord.ListAsync());
    }

    [Fact]
    public async Task SelfWriteSuppression_AndRapidDuplicates_DoNotDuplicateHistory()
    {
        var (coord, _, _) = CreateHarness();
        var first = await coord.HandleIncomingAsync(TextPayload("hello world"));
        Assert.NotNull(first);
        Assert.Null(await coord.HandleIncomingAsync(TextPayload("hello world")));

        var edited = await coord.EditTextAsync(first!.Id, "hello   edited\r\n  world ", stripFormatting: false);
        Assert.Equal("hello   edited\r\n  world ", edited!.TextContent);
        coord.BeginSelfWriteSuppression(edited.ContentHash, TimeSpan.FromSeconds(2));
        Assert.Null(await coord.HandleIncomingAsync(TextPayload("hello   edited\r\n  world ")));
        Assert.Single(await coord.ListAsync());
    }

    [Fact]
    public async Task EditText_StripFormatting_PreservesNewlinesAndCleansHorizontalSpace()
    {
        var (coord, _, _) = CreateHarness();
        var first = await coord.HandleIncomingAsync(TextPayload("raw"));
        var cleaned = await coord.EditTextAsync(
            first!.Id,
            "  hello\t\t edited \r\n  second   line\r\n\r\n\r\n  third\tline  ",
            stripFormatting: true);

        Assert.Equal("hello edited\nsecond line\n\nthird line", cleaned!.TextContent);
    }

    [Fact]
    public async Task UnpinnedCountCap_EvictsOldestUnpinned_PreservesPinned()
    {
        var (coord, _, _) = CreateHarness(maxUnpinnedItems: 3);
        var pinned = await coord.HandleIncomingAsync(TextPayload("keep-me"));
        await coord.SetPinnedAsync(pinned!.Id, true);

        await coord.HandleIncomingAsync(TextPayload("u1"));
        await coord.HandleIncomingAsync(TextPayload("u2"));
        await coord.HandleIncomingAsync(TextPayload("u3"));
        await coord.HandleIncomingAsync(TextPayload("u4"));

        var items = await coord.ListAsync();
        Assert.Equal(4, items.Count);
        Assert.Contains(items, x => x.TextContent == "keep-me" && x.IsPinned);
        Assert.DoesNotContain(items, x => x.TextContent == "u1");
    }

    [Fact]
    public async Task ImageQuotaEviction_DeletesOldestUnpinnedFilesOnDisk_PreservesPinned()
    {
        var (coord, paths, _) = CreateHarness(maxImageBytes: 250);
        var pImg = await coord.HandleIncomingAsync(ImagePayload(150));
        await coord.SetPinnedAsync(pImg!.Id, true);

        var u1 = await coord.HandleIncomingAsync(ImagePayload(120, seed: 1));
        var u2 = await coord.HandleIncomingAsync(ImagePayload(160, seed: 2));

        Assert.False(File.Exists(paths.ResolveDataRelativePath(u1!.ImageRelativePath!)));
        Assert.True(File.Exists(paths.ResolveDataRelativePath(pImg.ImageRelativePath!)));
        Assert.True(File.Exists(paths.ResolveDataRelativePath(u2!.ImageRelativePath!)));
    }

    [Fact]
    public async Task FileList_QueryFiltering_Delete_AndNonConsecutiveRepeat_WorkAsExpected()
    {
        var (coord, paths, _) = CreateHarness();

        var a = await coord.HandleIncomingAsync(TextPayload("alpha note"));
        var files = await coord.HandleIncomingAsync(new ClipboardPayload(
            ClipboardKind.FileList,
            null,
            null,
            new[] { @"E:\Docs\invoice-2026.pdf", @"E:\Docs\summary.txt" },
            new ClipboardPrivacyFlags(ExcludeFromMonitoring: false, CanIncludeInHistory: true)));
        var aAgain = await coord.HandleIncomingAsync(TextPayload("alpha note"));
        var img = await coord.HandleIncomingAsync(ImagePayload(64, seed: 9));

        Assert.NotNull(a);
        Assert.NotNull(files);
        Assert.NotNull(aAgain);
        Assert.NotEqual(a!.Id, aAgain!.Id);
        Assert.Equal(2, files!.FilePaths.Count);

        await coord.SetPinnedAsync(a.Id, true);
        var filtered = await coord.ListAsync("INVOICE");
        Assert.Single(filtered);
        Assert.Equal(files.Id, filtered[0].Id);

        var ordered = await coord.ListAsync();
        Assert.True(ordered[0].IsPinned);
        Assert.Equal(a.Id, ordered[0].Id);

        var imagePath = paths.ResolveDataRelativePath(img!.ImageRelativePath!);
        Assert.True(File.Exists(imagePath));
        await coord.DeleteAsync(img.Id);
        Assert.False(File.Exists(imagePath));
        Assert.DoesNotContain(await coord.ListAsync(), x => x.Id == img.Id);
    }
}
