using EdgeSense.Core.Clipboard;
using EdgeSense.Core.Paths;
using EdgeSense.Core.Storage;
using EdgeSense.Core.Vault;
using Xunit;

namespace EdgeSense.Core.Tests;

public sealed class VaultServiceTests : IDisposable
{
    private readonly List<string> _tempRoots = new();

    private string CreateTempRoot()
    {
        var root = Path.Combine(@"E:\Project\temp-builds", "vault-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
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

    private (VaultService Vault, EdgeSensePaths Paths, string Root) CreateHarness()
    {
        var root = CreateTempRoot();
        var paths = new EdgeSensePaths(root);
        var db = new EdgeSenseDb(paths);
        db.Initialize();
        var vault = new VaultService(paths, db);
        return (vault, paths, root);
    }

    [Fact]
    public async Task ImagesAndTextCopyIntoVault_WhileDocumentsStorePathReferenceUntilLocked()
    {
        var (vault, paths, root) = CreateHarness();
        var docPath = Path.Combine(root, "external-paper.pdf");
        await File.WriteAllTextAsync(docPath, "dummy-pdf-bytes");

        var img = await vault.AddImageAsync(new byte[] { 1, 2, 3, 4 }, "screenshot.png", "invoice");
        Assert.NotNull(img.StoredRelativePath);
        Assert.True(File.Exists(paths.ResolveDataRelativePath(img.StoredRelativePath!)));

        var fileRef = await vault.AddFileReferenceAsync(docPath, copyToVault: false, tags: "research");
        Assert.False(fileRef.IsLockedCopy);
        Assert.Null(fileRef.StoredRelativePath);
        Assert.Equal(docPath, fileRef.ExternalSourcePath);

        var locked = await vault.LockCopyAsync(fileRef.Id);
        Assert.True(locked.IsLockedCopy);
        Assert.NotNull(locked.StoredRelativePath);
        Assert.True(File.Exists(paths.ResolveDataRelativePath(locked.StoredRelativePath!)));
    }

    [Fact]
    public async Task MissingExternalFile_ReportsIsMissing_AndDisablesDragOutCleanly()
    {
        var (vault, _, root) = CreateHarness();
        var docPath = Path.Combine(root, "temp-report.docx");
        await File.WriteAllTextAsync(docPath, "report");

        await vault.AddFileReferenceAsync(docPath);
        File.Delete(docPath);

        var loaded = Assert.Single(await vault.SearchAsync());
        Assert.True(loaded.IsMissing);
        Assert.Null(vault.PrepareDragOut(loaded));
    }

    [Fact]
    public async Task DeleteAsync_NeverDeletesOriginalExternalFile_EvenWhenLockedCopyExists()
    {
        var (vault, paths, root) = CreateHarness();
        var refOnlyPath = Path.Combine(root, "user-original-ref.txt");
        var lockedSrcPath = Path.Combine(root, "user-original-locked.txt");
        await File.WriteAllTextAsync(refOnlyPath, "keep me 1");
        await File.WriteAllTextAsync(lockedSrcPath, "keep me 2");

        var refItem = await vault.AddFileReferenceAsync(refOnlyPath, copyToVault: false);
        await vault.DeleteAsync(refItem.Id);
        Assert.True(File.Exists(refOnlyPath));

        var lockedItem = await vault.AddFileReferenceAsync(lockedSrcPath, copyToVault: true);
        var internalCopyPath = paths.ResolveDataRelativePath(lockedItem.StoredRelativePath!);
        Assert.True(File.Exists(internalCopyPath));

        await vault.DeleteAsync(lockedItem.Id);
        Assert.False(File.Exists(internalCopyPath));
        Assert.True(File.Exists(lockedSrcPath));
    }

    [Fact]
    public async Task Fts5Search_AndPromoteFromClipboard_WorkTogether()
    {
        var (vault, _, _) = CreateHarness();
        await vault.AddTextAsync("Quarterly reimbursement receipt from cloud vendor", "Cloud Receipt", "finance");
        await vault.AddUrlAsync("https://example.com/rl-paper", "Reinforcement Learning Notes", "ai");

        var clipEntry = new ClipboardEntry(
            Id: 42, ClipboardKind.Text, "API Gateway Notes", "API Gateway Rate Limit Specs",
            ImageRelativePath: null, ImageSizeBytes: 0, FilePaths: Array.Empty<string>(),
            IsPinned: false, ContentHash: "abc123", DateTimeOffset.UtcNow, DateTimeOffset.UtcNow);
        var promoted = await vault.PromoteFromClipboardAsync(clipEntry);
        Assert.Equal(VaultItemKind.Text, promoted.Kind);

        var hits = await vault.SearchAsync("reimbursement");
        Assert.Single(hits);
        Assert.Equal("Cloud Receipt", hits[0].Title);
        Assert.Single(await vault.SearchAsync("Gateway"));
    }

    [Fact]
    public async Task PromoteFromClipboard_HandlesUrlImageAndFileList_AndPreparesDragOut()
    {
        var (vault, paths, root) = CreateHarness();
        paths.EnsureCreated();

        var urlClip = new ClipboardEntry(
            Id: 1, ClipboardKind.Text, "https://docs.example.org/guide", "https://docs.example.org/guide",
            ImageRelativePath: null, ImageSizeBytes: 0, FilePaths: Array.Empty<string>(),
            IsPinned: false, ContentHash: "h1", DateTimeOffset.UtcNow, DateTimeOffset.UtcNow);
        var urlItem = await vault.PromoteFromClipboardAsync(urlClip);
        Assert.Equal(VaultItemKind.Url, urlItem.Kind);
        var urlDrag = vault.PrepareDragOut(urlItem);
        Assert.NotNull(urlDrag);
        Assert.Equal("https://docs.example.org/guide", urlDrag!.TextOrUrl);

        var clipImgRel = Path.Combine("clipboard", "clip.png");
        await File.WriteAllBytesAsync(paths.ResolveDataRelativePath(clipImgRel), new byte[] { 10, 20, 30, 40 });
        var imgClip = new ClipboardEntry(
            Id: 2, ClipboardKind.Image, "clip.png", null,
            ImageRelativePath: clipImgRel, ImageSizeBytes: 4, FilePaths: Array.Empty<string>(),
            IsPinned: false, ContentHash: "h2", DateTimeOffset.UtcNow, DateTimeOffset.UtcNow);
        var imgItem = await vault.PromoteFromClipboardAsync(imgClip);
        Assert.Equal(VaultItemKind.Image, imgItem.Kind);
        Assert.NotNull(imgItem.StoredRelativePath);
        Assert.StartsWith("vault" + Path.DirectorySeparatorChar, imgItem.StoredRelativePath!, StringComparison.OrdinalIgnoreCase);
        Assert.True(File.Exists(paths.ResolveDataRelativePath(imgItem.StoredRelativePath!)));
        var imgDrag = vault.PrepareDragOut(imgItem);
        Assert.NotNull(imgDrag);
        Assert.Equal(paths.ResolveDataRelativePath(imgItem.StoredRelativePath!), imgDrag!.FilePath);

        var srcDoc = Path.Combine(root, "brief.md");
        await File.WriteAllTextAsync(srcDoc, "# Brief");
        var fileClip = new ClipboardEntry(
            Id: 3, ClipboardKind.FileList, "brief.md", null,
            ImageRelativePath: null, ImageSizeBytes: 0, FilePaths: new[] { srcDoc },
            IsPinned: false, ContentHash: "h3", DateTimeOffset.UtcNow, DateTimeOffset.UtcNow);
        var fileItem = await vault.PromoteFromClipboardAsync(fileClip);
        Assert.Equal(VaultItemKind.FileRef, fileItem.Kind);
        Assert.Equal(srcDoc, fileItem.ExternalSourcePath);
        var fileDrag = vault.PrepareDragOut(fileItem);
        Assert.NotNull(fileDrag);
        Assert.Equal(srcDoc, fileDrag!.FilePath);
    }

    [Fact]
    public async Task Fts5Search_HandlesTagsUrlsAndSpecialCharactersSafely_AndDeletesRemoveFtsRows()
    {
        var (vault, _, _) = CreateHarness();
        var item1 = await vault.AddUrlAsync("https://example.com/rl-paper", "RL Notes", "machine-learning");
        var item2 = await vault.AddTextAsync("C++ memory model notes", "Systems", "cpp");

        Assert.Single(await vault.SearchAsync("machine-learning"));
        Assert.Single(await vault.SearchAsync("rl-paper"));
        Assert.Single(await vault.SearchAsync("C++"));
        Assert.Empty(await vault.SearchAsync("..."));

        await vault.DeleteAsync(item1.Id);
        Assert.Empty(await vault.SearchAsync("machine-learning"));
        Assert.Single(await vault.SearchAsync());
        Assert.Equal(item2.Id, (await vault.SearchAsync())[0].Id);
    }

    [Fact]
    public async Task DeleteAsync_RefusesToDeleteFilesOutsideVaultDir()
    {
        var root = CreateTempRoot();
        var paths = new EdgeSensePaths(root);
        var db = new EdgeSenseDb(paths);
        db.Initialize();
        var vault = new VaultService(paths, db);

        var outsideVaultFile = paths.ResolveDataRelativePath(Path.Combine("clipboard", "keep-clipboard.png"));
        await File.WriteAllBytesAsync(outsideVaultFile, new byte[] { 1, 2, 3 });

        await using var conn = db.CreateConnection();
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO vault_items (
                kind, title, text_content, stored_relative_path, external_source_path,
                url, sha256_prefix, byte_size, tags, is_locked_copy, created_at_utc
            ) VALUES (
                0, 'tampered', NULL, 'clipboard/keep-clipboard.png', NULL,
                NULL, 'abc', 3, '', 1, '2026-12-01T00:00:00Z'
            );
            SELECT last_insert_rowid();
            """;
        var id = Convert.ToInt64(await cmd.ExecuteScalarAsync());

        await vault.DeleteAsync(id);
        Assert.True(File.Exists(outsideVaultFile));
    }

    [Fact]
    public async Task SearchAsync_FindsCjkMidPhraseMatchesAcrossTitleAndText()
    {
        var (vault, _, root) = CreateHarness();
        var invoicePath = Path.Combine(root, "季度报销发票.png");
        await File.WriteAllBytesAsync(invoicePath, new byte[] { 1, 2, 3 });
        await vault.AddFileReferenceAsync(invoicePath, copyToVault: false, tags: "报销");
        await vault.AddTextAsync("这是一段关于强化学习的笔记整理", "学习记录", "算法");

        var invoiceHits = await vault.SearchAsync("发票");
        Assert.Single(invoiceHits);
        Assert.Equal("季度报销发票.png", invoiceHits[0].Title);

        var rlHits = await vault.SearchAsync("强化学习");
        Assert.Single(rlHits);
        Assert.Contains("强化学习", rlHits[0].TextContent);
    }

    [Fact]
    public async Task RelocateFileAsync_UpdatesPathMetadataAndFts_WhilePreservingIdAndTags()
    {
        var (vault, _, root) = CreateHarness();
        var originalPath = Path.Combine(root, "old-contract.pdf");
        await File.WriteAllTextAsync(originalPath, "v1");

        var item = await vault.AddFileReferenceAsync(originalPath, copyToVault: false, tags: "legal,important");
        File.Delete(originalPath);

        var missing = Assert.Single(await vault.SearchAsync());
        Assert.True(missing.IsMissing);

        var relocatedPath = Path.Combine(root, "2026-final-agreement.pdf");
        await File.WriteAllTextAsync(relocatedPath, "v2-updated-content");

        var relocated = await vault.RelocateFileAsync(item.Id, relocatedPath);
        Assert.Equal(item.Id, relocated.Id);
        Assert.Equal("legal,important", relocated.Tags);
        Assert.Equal(relocatedPath, relocated.ExternalSourcePath);
        Assert.Equal("2026-final-agreement.pdf", relocated.Title);
        Assert.False(relocated.IsMissing);
        Assert.Equal("v2-updated-content".Length, relocated.ByteSize);

        Assert.Empty(await vault.SearchAsync("old-contract"));
        var ftsHits = await vault.SearchAsync("agreement");
        Assert.Single(ftsHits);
        Assert.Equal(item.Id, ftsHits[0].Id);
        Assert.Equal("legal,important", ftsHits[0].Tags);
    }
}
