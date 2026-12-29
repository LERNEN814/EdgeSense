using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Xml;
using EdgeSense.Core.Config;
using EdgeSense.Core.Ipc;
using EdgeSense.Core.Paths;
using EdgeSense.Core.Semantic;
using EdgeSense.Core.Storage;
using EdgeSense.Core.Vault;
using Xunit;

namespace EdgeSense.Core.Tests;

public sealed class SemanticSearchAndExtractorTests : IDisposable
{
    private readonly List<string> _tempRoots = new();

    private string CreateTempRoot()
    {
        var root = Path.Combine(
            @"E:\Project\EdgeSense\.caches\test-tmp",
            "semantic-test-" + Guid.NewGuid().ToString("N"));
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

    private (EdgeSensePaths Paths, EdgeSenseDb Db, VaultService Vault, VaultEmbeddingStore Store, string Root)
        CreateVaultHarness()
    {
        var root = CreateTempRoot();
        var paths = new EdgeSensePaths(root);
        var db = new EdgeSenseDb(paths);
        db.Initialize();
        var vault = new VaultService(paths, db);
        var store = new VaultEmbeddingStore(db);
        return (paths, db, vault, store, root);
    }

    [Fact]
    public async Task Extractor_TxtFile_TruncatesAt16KbSafely_AndCapsAt4000Chars()
    {
        var (paths, _, vault, _, root) = CreateVaultHarness();
        var txtPath = Path.Combine(root, "large-notes.txt");

        // Build > 16 KB UTF-8 text using 3-byte CJK chars so 16 KB boundary cuts mid-character if naive.
        var body = new string('中', 6000); // 18,000 bytes in UTF-8
        await File.WriteAllTextAsync(txtPath, body, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));

        var item = await vault.AddFileReferenceAsync(txtPath, copyToVault: false, tags: "notes");
        var extractor = new VaultTextExtractor(paths);

        var extracted = await extractor.ExtractAsync(item);

        Assert.True(extracted.NormalizedText.Length <= VaultTextExtractor.MaxExtractedChars);
        Assert.DoesNotContain('\uFFFD', extracted.NormalizedText);
        Assert.Contains("large-notes.txt", extracted.NormalizedText);
        Assert.Contains("中", extracted.NormalizedText);

        var expectedHash = Convert.ToHexString(
            SHA256.HashData(Encoding.UTF8.GetBytes($"{EmbeddingModelManager.ModelId}:{extracted.NormalizedText}")))
            .ToLowerInvariant();
        Assert.Equal(expectedHash, extracted.SourceHash);
    }

    [Fact]
    public async Task Extractor_DocxFile_ExtractsParagraphs_AndBlocksZipBombAndXxe()
    {
        var (paths, _, vault, _, root) = CreateVaultHarness();
        var extractor = new VaultTextExtractor(paths);

        var validDocxPath = Path.Combine(root, "spec.docx");
        CreateDocxWithDocumentXml(
            validDocxPath,
            """
            <?xml version="1.0" encoding="utf-8" standalone="yes"?>
            <w:document xmlns:w="http://schemas.openxmlformats.org/wordprocessingml/2006/main">
              <w:body>
                <w:p><w:r><w:t>Quarterly </w:t></w:r><w:r><w:t>Architecture</w:t></w:r></w:p>
                <w:p><w:r><w:t>OpenVINO NPU Indexing</w:t></w:r></w:p>
              </w:body>
            </w:document>
            """);

        var validItem = await vault.AddFileReferenceAsync(validDocxPath, copyToVault: false, tags: "design");
        var validExtracted = await extractor.ExtractAsync(validItem);
        Assert.Contains("Quarterly Architecture", validExtracted.NormalizedText);
        Assert.Contains("OpenVINO NPU Indexing", validExtracted.NormalizedText);
        Assert.Contains("design", validExtracted.NormalizedText);

        // Zip-Bomb (> 10 MB uncompressed XML) must fail safely without OOM.
        var bombDocxPath = Path.Combine(root, "bomb.docx");
        var oversizedRun = new string('A', VaultTextExtractor.MaxDocxXmlBytes + 2048);
        CreateDocxWithDocumentXml(
            bombDocxPath,
            $"""
            <?xml version="1.0" encoding="utf-8"?>
            <w:document xmlns:w="http://schemas.openxmlformats.org/wordprocessingml/2006/main">
              <w:body><w:p><w:r><w:t>{oversizedRun}</w:t></w:r></w:p></w:body>
            </w:document>
            """);

        var bombItem = await vault.AddFileReferenceAsync(bombDocxPath, copyToVault: false);
        await Assert.ThrowsAsync<InvalidDataException>(() => extractor.ExtractAsync(bombItem));

        // XXE DTD must be prohibited by XmlReaderSettings.
        var xxeDocxPath = Path.Combine(root, "xxe.docx");
        CreateDocxWithDocumentXml(
            xxeDocxPath,
            """
            <?xml version="1.0" encoding="utf-8"?>
            <!DOCTYPE foo [<!ENTITY secret "leaked">]>
            <w:document xmlns:w="http://schemas.openxmlformats.org/wordprocessingml/2006/main">
              <w:body><w:p><w:r><w:t>&secret;</w:t></w:r></w:p></w:body>
            </w:document>
            """);

        var xxeItem = await vault.AddFileReferenceAsync(xxeDocxPath, copyToVault: false);
        await Assert.ThrowsAsync<XmlException>(() => extractor.ExtractAsync(xxeItem));
    }

    [Fact]
    public async Task Extractor_PdfFile_ParsesValidPdf_AndDegradesGracefullyOnCorruptPdf()
    {
        var (paths, _, vault, _, root) = CreateVaultHarness();
        var extractor = new VaultTextExtractor(paths);

        var validPdfPath = Path.Combine(root, "invoice-summary.pdf");
        await File.WriteAllBytesAsync(validPdfPath, BuildMinimalSinglePagePdf("Cloud GPU Invoice 2026"));

        var validItem = await vault.AddFileReferenceAsync(validPdfPath, copyToVault: false, tags: "finance");
        var validExtracted = await extractor.ExtractAsync(validItem);
        Assert.Contains("Cloud GPU Invoice 2026", validExtracted.NormalizedText);
        Assert.Contains("finance", validExtracted.NormalizedText);

        var corruptPdfPath = Path.Combine(root, "corrupt-report.pdf");
        await File.WriteAllTextAsync(corruptPdfPath, "%PDF-1.4\nnot-a-valid-pdf-body");

        var corruptItem = await vault.AddFileReferenceAsync(corruptPdfPath, copyToVault: false, tags: "broken");
        var corruptExtracted = await extractor.ExtractAsync(corruptItem);
        Assert.Contains("corrupt-report.pdf", corruptExtracted.NormalizedText);
        Assert.Contains("broken", corruptExtracted.NormalizedText);
    }

    [Fact]
    public async Task Extractor_ImageAndUrl_CallsSilentOcrForImages_AndNeverHitsNetworkForUrls()
    {
        var (paths, _, vault, _, root) = CreateVaultHarness();
        var ocrCalls = 0;
        var extractor = new VaultTextExtractor(
            paths,
            (bytes, _) =>
            {
                ocrCalls++;
                Assert.Equal(new byte[] { 1, 2, 3, 4 }, bytes);
                return Task.FromResult<string?>("Detected Receipt Total 128.50");
            });

        var imgItem = await vault.AddImageAsync(new byte[] { 1, 2, 3, 4 }, "receipt.png", "expense");
        var imgExtracted = await extractor.ExtractAsync(imgItem);
        Assert.Equal(1, ocrCalls);
        Assert.Contains("Detected Receipt Total 128.50", imgExtracted.NormalizedText);
        Assert.Contains("receipt.png", imgExtracted.NormalizedText);

        var imgRefPath = Path.Combine(root, "scan.jpg");
        await File.WriteAllBytesAsync(imgRefPath, new byte[] { 1, 2, 3, 4 });
        var imgRefItem = await vault.AddFileReferenceAsync(imgRefPath, copyToVault: false, tags: "scan");
        var imgRefExtracted = await extractor.ExtractAsync(imgRefItem);
        Assert.Equal(2, ocrCalls);
        Assert.Contains("Detected Receipt Total 128.50", imgRefExtracted.NormalizedText);

        // Unreachable URL must succeed strictly offline without any HTTP request.
        var urlItem = await vault.AddUrlAsync("https://nonexistent.invalid/paper", "Offline Paper", "research");
        var urlExtracted = await extractor.ExtractAsync(urlItem);
        Assert.Contains("Offline Paper", urlExtracted.NormalizedText);
        Assert.Contains("https://nonexistent.invalid/paper", urlExtracted.NormalizedText);
        Assert.Contains("research", urlExtracted.NormalizedText);
        Assert.Equal(2, ocrCalls);
    }

    [Fact]
    public async Task EmbeddingStore_UpsertsEnrichesFts_InvalidatesCacheOnCascade_AndTracksStats()
    {
        var (_, _, vault, store, root) = CreateVaultHarness();
        var docPath = Path.Combine(root, "paper.pdf");
        await File.WriteAllTextAsync(docPath, "placeholder");

        var fileItem = await vault.AddFileReferenceAsync(docPath, copyToVault: false, tags: "npu");
        var noteItem = await vault.AddTextAsync("Local LLM note body", "LLM Note", "ai");

        var initialStats = await store.GetStatsAsync(EmbeddingModelManager.ModelId);
        Assert.Equal(2, initialStats.TotalVaultItems);
        Assert.Equal(0, initialStats.IndexedItems);
        Assert.Equal(0, initialStats.FailedItems);
        Assert.Equal(2, initialStats.PendingItems);

        var vec = CreateUnitVector(0);
        await store.UpsertEmbeddingAsync(
            fileItem.Id,
            EmbeddingModelManager.ModelId,
            vec,
            "hash-1",
            "extracted invoice reimbursement content 报销凭证");

        Assert.Equal("hash-1", await store.TryGetSourceHashAsync(fileItem.Id, EmbeddingModelManager.ModelId));

        // FTS5 + CJK LIKE search must now find the extracted PDF text even though vault_items.text_content is null.
        var ftsHits = await vault.SearchAsync("reimbursement");
        Assert.Single(ftsHits);
        Assert.Equal(fileItem.Id, ftsHits[0].Id);
        Assert.Null(ftsHits[0].TextContent);

        var cjkHits = await vault.SearchAsync("报销凭证");
        Assert.Single(cjkHits);
        Assert.Equal(fileItem.Id, cjkHits[0].Id);

        var loaded = await store.LoadAllIndexedVectorsAsync(EmbeddingModelManager.ModelId);
        Assert.Single(loaded);
        Assert.Equal(fileItem.Id, loaded[0].VaultItemId);
        Assert.Equal(EmbeddingModelManager.EmbeddingDimension, loaded[0].Vector.Length);
        Assert.Equal(vec[0], loaded[0].Vector[0]);

        await store.MarkFailedAsync(noteItem.Id, EmbeddingModelManager.ModelId, "err", null);
        var afterStats = await store.GetStatsAsync(EmbeddingModelManager.ModelId);
        Assert.Equal(2, afterStats.TotalVaultItems);
        Assert.Equal(1, afterStats.IndexedItems);
        Assert.Equal(1, afterStats.FailedItems);
        Assert.Equal(0, afterStats.PendingItems);

        // Deleting parent vault item triggers SQLite ON DELETE CASCADE; cache must reflect deletion immediately.
        await vault.DeleteAsync(fileItem.Id);
        Assert.Empty(await store.LoadAllIndexedVectorsAsync(EmbeddingModelManager.ModelId));

        // Re-invalidate and clear all work cleanly.
        await store.InvalidateItemAsync(noteItem.Id);
        var pendingIds = await store.GetPendingVaultItemIdsAsync(EmbeddingModelManager.ModelId);
        Assert.Equal(new[] { noteItem.Id }, pendingIds);

        await store.UpsertEmbeddingAsync(noteItem.Id, EmbeddingModelManager.ModelId, vec, "hash-2", "Local LLM note body");
        Assert.Single(await store.LoadAllIndexedVectorsAsync(EmbeddingModelManager.ModelId));

        await store.ClearAllEmbeddingsAsync();
        Assert.Empty(await store.LoadAllIndexedVectorsAsync(EmbeddingModelManager.ModelId));
    }

    [Fact]
    public async Task SemanticIndexer_SkipsWhenDisabledOrModelsMissing_AndIndexesWhenReady()
    {
        var (paths, _, vault, store, _) = CreateVaultHarness();
        var item1 = await vault.AddTextAsync("Quarterly GPU budget plan", "Budget", "finance");
        var item2 = await vault.AddTextAsync("NPU embedding benchmark", "Benchmark", "ai");

        var config = new EdgeSenseConfig { SemanticIndexingEnabled = false };
        var modelManager = new EmbeddingModelManager(paths);
        var extractor = new VaultTextExtractor(paths);
        var fakeCalc = new FakeEmbeddingCalculator();

        await using var indexerDisabled = new VaultSemanticIndexer(
            vault, extractor, store, modelManager, () => config, fakeCalc);
        indexerDisabled.Start();
        indexerDisabled.EnqueueItem(item1.Id);
        await indexerDisabled.EnqueueAllPendingAsync();
        await Task.Delay(100);
        Assert.Equal(0, fakeCalc.CallCount);
        Assert.Equal("尚未运行", indexerDisabled.LastDeviceLabel);

        // Enabled in config, but model files missing -> still 0 calls.
        config.SemanticIndexingEnabled = true;
        indexerDisabled.EnqueueItem(item1.Id);
        await indexerDisabled.EnqueueAllPendingAsync();
        await Task.Delay(100);
        Assert.Equal(0, fakeCalc.CallCount);

        // Now place fake model files matching custom test catalog.
        paths.EnsureCreated();
        var modelBytes = Encoding.UTF8.GetBytes("fake-onnx-model");
        var vocabBytes = Encoding.UTF8.GetBytes("[PAD]\n[UNK]\n");
        var catalog = new[]
        {
            new EmbeddingModelArtifact(
                "bge-small-zh-v1.5-onnx", "Test ONNX", "model.onnx", "https://example.test/m.onnx",
                Convert.ToHexString(SHA256.HashData(modelBytes)).ToLowerInvariant(), modelBytes.Length),
            new EmbeddingModelArtifact(
                "bge-small-zh-v1.5-vocab", "Test Vocab", "vocab.txt", "https://example.test/v.txt",
                Convert.ToHexString(SHA256.HashData(vocabBytes)).ToLowerInvariant(), vocabBytes.Length)
        };
        await File.WriteAllBytesAsync(Path.Combine(paths.EmbeddingModelsDir, "model.onnx"), modelBytes);
        await File.WriteAllBytesAsync(Path.Combine(paths.EmbeddingModelsDir, "vocab.txt"), vocabBytes);

        var readyModelManager = new EmbeddingModelManager(paths, catalog: catalog);
        var progressTcs = new TaskCompletionSource<VaultIndexProgressEventArgs>(TaskCreationOptions.RunContinuationsAsynchronously);

        await using var indexer = new VaultSemanticIndexer(
            vault, extractor, store, readyModelManager, () => config, fakeCalc);
        indexer.ProgressChanged += (_, args) =>
        {
            if (args.Stats.IndexedItems == 2 && !args.IsIndexing)
            {
                progressTcs.TrySetResult(args);
            }
        };

        indexer.Start();
        await indexer.EnqueueAllPendingAsync();

        var finalProgress = await progressTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(2, finalProgress.Stats.IndexedItems);
        Assert.Equal(0, finalProgress.Stats.PendingItems);
        Assert.Equal("Intel(R) AI Boost (NPU)", indexer.LastDeviceLabel);
        Assert.True(fakeCalc.CallCount >= 1);

        // Enqueuing already-indexed unchanged items must skip redundant inference.
        var callsBeforeRequeue = fakeCalc.CallCount;
        indexer.EnqueueItem(item1.Id);
        await indexer.EnqueueAllPendingAsync();
        await Task.Delay(100);
        Assert.Equal(callsBeforeRequeue, fakeCalc.CallCount);

        // DisposeAsync completes promptly without hanging.
        await indexer.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(3));
    }

    [Fact]
    public async Task SemanticIndexer_MarksBadItemsFailedWithoutPoisoningQueue_AndRebuildAllReindexes()
    {
        var (paths, _, vault, store, root) = CreateVaultHarness();
        paths.EnsureCreated();

        var modelBytes = Encoding.UTF8.GetBytes("fake-onnx-model");
        var vocabBytes = Encoding.UTF8.GetBytes("[PAD]\n[UNK]\n");
        var catalog = new[]
        {
            new EmbeddingModelArtifact(
                "bge-small-zh-v1.5-onnx", "Test ONNX", "model.onnx", "https://example.test/m.onnx",
                Convert.ToHexString(SHA256.HashData(modelBytes)).ToLowerInvariant(), modelBytes.Length),
            new EmbeddingModelArtifact(
                "bge-small-zh-v1.5-vocab", "Test Vocab", "vocab.txt", "https://example.test/v.txt",
                Convert.ToHexString(SHA256.HashData(vocabBytes)).ToLowerInvariant(), vocabBytes.Length)
        };
        await File.WriteAllBytesAsync(Path.Combine(paths.EmbeddingModelsDir, "model.onnx"), modelBytes);
        await File.WriteAllBytesAsync(Path.Combine(paths.EmbeddingModelsDir, "vocab.txt"), vocabBytes);

        // One XXE docx (fails extraction) + one valid text item
        var badDocxPath = Path.Combine(root, "bad-xxe.docx");
        CreateDocxWithDocumentXml(
            badDocxPath,
            """
            <?xml version="1.0" encoding="utf-8"?>
            <!DOCTYPE foo [<!ENTITY secret "leaked">]>
            <w:document xmlns:w="http://schemas.openxmlformats.org/wordprocessingml/2006/main">
              <w:body><w:p><w:r><w:t>&secret;</w:t></w:r></w:p></w:body>
            </w:document>
            """);
        await vault.AddFileReferenceAsync(badDocxPath, copyToVault: false);
        await vault.AddTextAsync("Valid item survives bad item", "Valid Note", "ok");

        var config = new EdgeSenseConfig { SemanticIndexingEnabled = true };
        var modelManager = new EmbeddingModelManager(paths, catalog: catalog);
        var extractor = new VaultTextExtractor(paths);
        var fakeCalc = new FakeEmbeddingCalculator();

        var doneTcs = new TaskCompletionSource<VaultIndexProgressEventArgs>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var indexer = new VaultSemanticIndexer(
            vault, extractor, store, modelManager, () => config, fakeCalc);
        indexer.ProgressChanged += (_, args) =>
        {
            if (args.Stats.PendingItems == 0 && !args.IsIndexing)
            {
                doneTcs.TrySetResult(args);
            }
        };

        await indexer.EnqueueAllPendingAsync();
        var progress = await doneTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(2, progress.Stats.TotalVaultItems);
        Assert.Equal(1, progress.Stats.IndexedItems);
        Assert.Equal(1, progress.Stats.FailedItems);
        Assert.Equal(0, progress.Stats.PendingItems);

        // RebuildAllAsync clears embeddings and re-processes all items.
        var callsBeforeRebuild = fakeCalc.CallCount;
        var rebuildTcs = new TaskCompletionSource<VaultIndexProgressEventArgs>(TaskCreationOptions.RunContinuationsAsynchronously);
        indexer.ProgressChanged += (_, args) =>
        {
            if (args.Stats.PendingItems == 0 && !args.IsIndexing && fakeCalc.CallCount > callsBeforeRebuild)
            {
                rebuildTcs.TrySetResult(args);
            }
        };

        await indexer.RebuildAllAsync();
        var rebuildProgress = await rebuildTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(1, rebuildProgress.Stats.IndexedItems);
        Assert.Equal(1, rebuildProgress.Stats.FailedItems);
        Assert.True(fakeCalc.CallCount > callsBeforeRebuild);
    }

    [Fact]
    public async Task SemanticIndexer_BatchInferenceFailure_IsolatesBadItemAndIndexesHealthyBatchmate()
    {
        var (paths, _, vault, store, _) = CreateVaultHarness();
        var readyModelManager = CreateReadyTestModelManager(paths);

        var gateItem = await vault.AddTextAsync("Gate item", "GateItem", "test");
        var badItem = await vault.AddTextAsync("Bad token payload", "BadItem", "test");
        var healthyItem = await vault.AddTextAsync("Healthy payload", "HealthyItem", "test");

        var config = new EdgeSenseConfig { SemanticIndexingEnabled = true };
        var extractor = new VaultTextExtractor(paths);
        var gateEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var seenBatchSizes = new List<int>();

        var selectiveCalc = new DelegateEmbeddingCalculator(async (texts, _, _, ct) =>
        {
            lock (seenBatchSizes)
            {
                seenBatchSizes.Add(texts.Count);
            }

            if (texts.Count == 1 && texts[0].Contains("Gate item", StringComparison.Ordinal))
            {
                gateEntered.TrySetResult();
                await releaseGate.Task.WaitAsync(ct);
            }

            if (texts.Any(static t => t.Contains("Bad token payload", StringComparison.Ordinal)))
            {
                throw new InvalidOperationException("Simulated model error for bad item");
            }

            var vectors = texts
                .Select((_, idx) => CreateUnitVector(idx % EmbeddingModelManager.EmbeddingDimension))
                .ToList();
            return new EmbeddingBatchResult(
                EmbeddingModelManager.ModelId,
                EmbeddingModelManager.EmbeddingDimension,
                "Intel(R) AI Boost (NPU)",
                1.5,
                vectors);
        });

        var doneTcs = new TaskCompletionSource<VaultIndexProgressEventArgs>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        await using var indexer = new VaultSemanticIndexer(
            vault, extractor, store, readyModelManager, () => config, selectiveCalc);
        indexer.ProgressChanged += (_, args) =>
        {
            if (args.Stats.IndexedItems + args.Stats.FailedItems == 3 && !args.IsIndexing)
            {
                doneTcs.TrySetResult(args);
            }
        };

        indexer.EnqueueItem(gateItem.Id);
        await gateEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        indexer.EnqueueItem(badItem.Id);
        indexer.EnqueueItem(healthyItem.Id);
        releaseGate.TrySetResult();

        var progress = await doneTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Contains(2, seenBatchSizes);
        Assert.Equal(3, progress.Stats.TotalVaultItems);
        Assert.Equal(2, progress.Stats.IndexedItems);
        Assert.Equal(1, progress.Stats.FailedItems);
        Assert.Equal(0, progress.Stats.PendingItems);
    }

    [Fact]
    public async Task SemanticIndexer_TransientError_LeavesItemsPendingAndKeepsWorkerLoopAlive()
    {
        var (paths, _, vault, store, _) = CreateVaultHarness();
        var readyModelManager = CreateReadyTestModelManager(paths);

        var item1 = await vault.AddTextAsync("Transient first item", "Item1", "test");

        var config = new EdgeSenseConfig { SemanticIndexingEnabled = true };
        var extractor = new VaultTextExtractor(paths);
        var attempt = 0;
        var calc = new DelegateEmbeddingCalculator((texts, _, _, _) =>
        {
            var current = Interlocked.Increment(ref attempt);
            if (current == 1)
            {
                throw new IOException("Transient broken pipe");
            }

            if (current == 2)
            {
                throw new TimeoutException("Transient connect timeout");
            }

            var vectors = texts
                .Select((_, idx) => CreateUnitVector(idx % EmbeddingModelManager.EmbeddingDimension))
                .ToList();
            return Task.FromResult(new EmbeddingBatchResult(
                EmbeddingModelManager.ModelId,
                EmbeddingModelManager.EmbeddingDimension,
                "Intel(R) AI Boost (NPU)",
                1.5,
                vectors));
        });

        var firstEventTcs = new TaskCompletionSource<VaultIndexProgressEventArgs>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var secondEventTcs = new TaskCompletionSource<VaultIndexProgressEventArgs>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var secondDoneTcs = new TaskCompletionSource<VaultIndexProgressEventArgs>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        int progressCount = 0;

        await using var indexer = new VaultSemanticIndexer(
            vault, extractor, store, readyModelManager, () => config, calc);
        indexer.ProgressChanged += (_, args) =>
        {
            int count = Interlocked.Increment(ref progressCount);
            if (count == 1)
            {
                firstEventTcs.TrySetResult(args);
            }
            else if (count == 2)
            {
                secondEventTcs.TrySetResult(args);
            }

            if (args.Stats.IndexedItems == 2 && !args.IsIndexing)
            {
                secondDoneTcs.TrySetResult(args);
            }
        };

        indexer.EnqueueItem(item1.Id);
        var firstProgress = await firstEventTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(0, firstProgress.Stats.IndexedItems);
        Assert.Equal(0, firstProgress.Stats.FailedItems);
        Assert.Equal(1, firstProgress.Stats.PendingItems);

        // Enqueue another item + re-enqueue pending items; worker loop must still be alive.
        await vault.AddTextAsync("Second item after transient recovery", "Item2", "test");
        await indexer.EnqueueAllPendingAsync();

        // Wait deterministically for the second transient error batch to complete before triggering attempt 3.
        await secondEventTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
        if (Volatile.Read(ref attempt) < 3)
        {
            await indexer.EnqueueAllPendingAsync();
        }

        var finalProgress = await secondDoneTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(2, finalProgress.Stats.IndexedItems);
        Assert.Equal(0, finalProgress.Stats.FailedItems);
        Assert.Equal(0, finalProgress.Stats.PendingItems);
    }

    [Fact]
    public async Task SearchHybridAsync_FusesRrf_ExcludesBelowThreshold_AndRelocateClearsEmbeddings()
    {
        var (_, _, vault, store, root) = CreateVaultHarness();

        var doc1Path = Path.Combine(root, "PDF document 1.txt");
        await File.WriteAllTextAsync(doc1Path, "Invoice reimbursement details from last week.");
        var semanticOnlyDoc = await vault.AddFileReferenceAsync(doc1Path, copyToVault: false);

        var hybridDoc = await vault.AddTextAsync("上周发票报销流程与规范", "报销指南", "finance");
        var keywordOnlyDoc = await vault.AddTextAsync("上周发票报销汇总表格", "表格记录", "excel");
        var unrelatedDoc = await vault.AddTextAsync("Graphics shader tuning", "DirectX Notes", "gpu");

        // Basis 0 = target semantic query direction; Basis 1 = orthogonal; Basis 2 = slightly correlated (sim ~ 0.1 < 0.40)
        var queryVec = CreateUnitVector(0);
        var semanticVec = CreateUnitVector(0); // cosine = 1.0
        var hybridVec = CreateTwoAxisUnitVector(0, 1, 0.9f, 0.4358899f); // cosine ~ 0.9
        var keywordOnlyVec = CreateUnitVector(1); // cosine = 0.0 < 0.40
        var unrelatedVec = CreateTwoAxisUnitVector(0, 2, 0.1f, 0.9949874f); // cosine = 0.1 < 0.40

        await store.UpsertEmbeddingAsync(semanticOnlyDoc.Id, EmbeddingModelManager.ModelId, semanticVec, "h1", "PDF document 1");
        await store.UpsertEmbeddingAsync(hybridDoc.Id, EmbeddingModelManager.ModelId, hybridVec, "h2", "上周发票报销流程与规范");
        await store.UpsertEmbeddingAsync(keywordOnlyDoc.Id, EmbeddingModelManager.ModelId, keywordOnlyVec, "h3", "上周发票报销汇总表格");
        await store.UpsertEmbeddingAsync(unrelatedDoc.Id, EmbeddingModelManager.ModelId, unrelatedVec, "h4", "Graphics shader tuning");

        // Query "上周发票报销" has 0 keyword overlap with semanticOnlyDoc ("PDF document 1"),
        // matches keywordOnlyDoc by keyword, and matches hybridDoc by both keyword and semantic!
        var hits = await vault.SearchHybridAsync("上周发票报销", queryVec, store, minCosineThreshold: 0.40);

        Assert.DoesNotContain(hits, h => h.Item.Id == unrelatedDoc.Id);

        var hybridHit = Assert.Single(hits, h => h.Item.Id == hybridDoc.Id);
        Assert.Equal(VaultSearchMatchKind.Hybrid, hybridHit.MatchKind);
        Assert.NotNull(hybridHit.CosineSimilarity);
        Assert.True(hybridHit.CosineSimilarity >= 0.40);

        var semanticHit = Assert.Single(hits, h => h.Item.Id == semanticOnlyDoc.Id);
        Assert.Equal(VaultSearchMatchKind.Semantic, semanticHit.MatchKind);
        Assert.Equal(1.0, semanticHit.CosineSimilarity!.Value, precision: 4);

        // Hybrid hit (both keyword + semantic RRF terms) ranks first above single-signal hits.
        Assert.Equal(hybridDoc.Id, hits[0].Item.Id);

        // Empty query returns all items as Keyword with score 1.0.
        var allHits = await vault.SearchHybridAsync("   ", queryVec, store);
        Assert.Equal(4, allHits.Count);
        Assert.All(allHits, h =>
        {
            Assert.Equal(VaultSearchMatchKind.Keyword, h.MatchKind);
            Assert.Equal(1.0, h.Score);
        });

        // RelocateFileAsync must clear stale vault_embeddings row for that item.
        var relocatedPath = Path.Combine(root, "PDF document 1 relocated.txt");
        await File.WriteAllTextAsync(relocatedPath, "Relocated content");
        await vault.RelocateFileAsync(semanticOnlyDoc.Id, relocatedPath);

        Assert.Null(await store.TryGetSourceHashAsync(semanticOnlyDoc.Id, EmbeddingModelManager.ModelId));
        var remainingVectors = await store.LoadAllIndexedVectorsAsync(EmbeddingModelManager.ModelId);
        Assert.DoesNotContain(remainingVectors, v => v.VaultItemId == semanticOnlyDoc.Id);
    }

    private static float[] CreateUnitVector(int activeIndex)
    {
        var vec = new float[EmbeddingModelManager.EmbeddingDimension];
        vec[activeIndex] = 1.0f;
        return vec;
    }

    private static float[] CreateTwoAxisUnitVector(int axisA, int axisB, float weightA, float weightB)
    {
        var vec = new float[EmbeddingModelManager.EmbeddingDimension];
        var norm = MathF.Sqrt(weightA * weightA + weightB * weightB);
        vec[axisA] = weightA / norm;
        vec[axisB] = weightB / norm;
        return vec;
    }

    private static void CreateDocxWithDocumentXml(string filePath, string documentXml)
    {
        using var fs = new FileStream(filePath, FileMode.Create, FileAccess.Write, FileShare.None);
        using var archive = new ZipArchive(fs, ZipArchiveMode.Create);
        var entry = archive.CreateEntry("word/document.xml");
        using var writer = new StreamWriter(entry.Open(), new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        writer.Write(documentXml);
    }

    private static byte[] BuildMinimalSinglePagePdf(string asciiText)
    {
        var escaped = asciiText
            .Replace("\\", "\\\\", StringComparison.Ordinal)
            .Replace("(", "\\(", StringComparison.Ordinal)
            .Replace(")", "\\)", StringComparison.Ordinal);
        var contentStream = $"BT\n/F1 12 Tf\n72 720 Td\n({escaped}) Tj\nET\n";
        var contentLen = Encoding.ASCII.GetByteCount(contentStream);

        using var ms = new MemoryStream();
        void WriteAscii(string s)
        {
            var bytes = Encoding.ASCII.GetBytes(s);
            ms.Write(bytes, 0, bytes.Length);
        }

        WriteAscii("%PDF-1.4\n");

        var offsets = new List<long>(6) { 0 };

        offsets.Add(ms.Position);
        WriteAscii("1 0 obj\n<< /Type /Catalog /Pages 2 0 R >>\nendobj\n");

        offsets.Add(ms.Position);
        WriteAscii("2 0 obj\n<< /Type /Pages /Kids [3 0 R] /Count 1 >>\nendobj\n");

        offsets.Add(ms.Position);
        WriteAscii("3 0 obj\n<< /Type /Page /Parent 2 0 R /MediaBox [0 0 612 792] /Contents 4 0 R /Resources << /Font << /F1 5 0 R >> >> >>\nendobj\n");

        offsets.Add(ms.Position);
        WriteAscii($"4 0 obj\n<< /Length {contentLen} >>\nstream\n{contentStream}endstream\nendobj\n");

        offsets.Add(ms.Position);
        WriteAscii("5 0 obj\n<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica >>\nendobj\n");

        var xrefOffset = ms.Position;
        WriteAscii("xref\n0 6\n");
        WriteAscii("0000000000 65535 f \n");
        for (var i = 1; i < offsets.Count; i++)
        {
            WriteAscii($"{offsets[i]:D10} 00000 n \n");
        }

        WriteAscii($"trailer\n<< /Size 6 /Root 1 0 R >>\nstartxref\n{xrefOffset}\n%%EOF\n");
        return ms.ToArray();
    }

    private sealed class FakeEmbeddingCalculator : IEmbeddingCalculator
    {
        private int _callCount;
        public int CallCount => Volatile.Read(ref _callCount);

        public Task<EmbeddingBatchResult> ComputeEmbeddingsAsync(
            IReadOnlyList<string> texts,
            EmbeddingDevicePreference devicePreference,
            bool isQuery = false,
            CancellationToken ct = default)
        {
            Interlocked.Increment(ref _callCount);
            var vectors = texts.Select((_, idx) => CreateUnitVector(idx % EmbeddingModelManager.EmbeddingDimension)).ToList();
            return Task.FromResult(new EmbeddingBatchResult(
                EmbeddingModelManager.ModelId,
                EmbeddingModelManager.EmbeddingDimension,
                "Intel(R) AI Boost (NPU)",
                2.5,
                vectors));
        }
    }

    private static EmbeddingModelManager CreateReadyTestModelManager(EdgeSensePaths paths)
    {
        paths.EnsureCreated();
        var modelBytes = Encoding.UTF8.GetBytes("fake-onnx-model");
        var vocabBytes = Encoding.UTF8.GetBytes("[PAD]\n[UNK]\n");
        var catalog = new[]
        {
            new EmbeddingModelArtifact(
                "bge-small-zh-v1.5-onnx", "Test ONNX", "model.onnx", "https://example.test/m.onnx",
                Convert.ToHexString(SHA256.HashData(modelBytes)).ToLowerInvariant(), modelBytes.Length),
            new EmbeddingModelArtifact(
                "bge-small-zh-v1.5-vocab", "Test Vocab", "vocab.txt", "https://example.test/v.txt",
                Convert.ToHexString(SHA256.HashData(vocabBytes)).ToLowerInvariant(), vocabBytes.Length)
        };
        File.WriteAllBytes(Path.Combine(paths.EmbeddingModelsDir, "model.onnx"), modelBytes);
        File.WriteAllBytes(Path.Combine(paths.EmbeddingModelsDir, "vocab.txt"), vocabBytes);
        return new EmbeddingModelManager(paths, catalog: catalog);
    }

    private sealed class DelegateEmbeddingCalculator(
        Func<IReadOnlyList<string>, EmbeddingDevicePreference, bool, CancellationToken, Task<EmbeddingBatchResult>> handler)
        : IEmbeddingCalculator
    {
        public Task<EmbeddingBatchResult> ComputeEmbeddingsAsync(
            IReadOnlyList<string> texts,
            EmbeddingDevicePreference devicePreference,
            bool isQuery = false,
            CancellationToken ct = default) =>
            handler(texts, devicePreference, isQuery, ct);
    }
}
