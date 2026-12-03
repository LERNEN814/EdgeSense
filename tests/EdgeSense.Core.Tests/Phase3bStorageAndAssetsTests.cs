using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using EdgeSense.Core.Audio;
using EdgeSense.Core.Paths;
using EdgeSense.Core.Semantic;
using EdgeSense.Core.Storage;
using Microsoft.Data.Sqlite;
using Xunit;

namespace EdgeSense.Core.Tests;

public sealed class Phase3bStorageAndAssetsTests : IDisposable
{
    private readonly List<string> _tempRoots = new();

    private string CreateTempRoot()
    {
        var root = Path.Combine(@"E:\Project\EdgeSense\.caches\test-tmp", "phase3b-test-" + Guid.NewGuid().ToString("N"));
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

    [Fact]
    public void SqliteV1ToV2Migration_PreservesRows_CreatesVaultEmbeddings_AndCascadesOnDelete()
    {
        var root = CreateTempRoot();
        var paths = new EdgeSensePaths(root);
        paths.EnsureCreated();

        // Manually construct a genuine v1 database with PRAGMA user_version = 1 and existing rows.
        var connStr = new SqliteConnectionStringBuilder
        {
            DataSource = paths.IndexDbPath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Pooling = false,
            ForeignKeys = true
        }.ToString();

        long insertedItemId;
        using (var v1Conn = new SqliteConnection(connStr))
        {
            v1Conn.Open();
            using var setupCmd = v1Conn.CreateCommand();
            setupCmd.CommandText = """
                PRAGMA journal_mode = WAL;
                CREATE TABLE clipboard_items (
                    id INTEGER PRIMARY KEY AUTOINCREMENT,
                    kind INTEGER NOT NULL,
                    content_preview TEXT NOT NULL,
                    text_content TEXT NULL,
                    image_relative_path TEXT NULL,
                    image_size_bytes INTEGER NOT NULL DEFAULT 0,
                    file_paths_json TEXT NOT NULL DEFAULT '[]',
                    is_pinned INTEGER NOT NULL DEFAULT 0,
                    content_hash TEXT NOT NULL,
                    created_at_utc TEXT NOT NULL,
                    updated_at_utc TEXT NOT NULL
                );
                CREATE TABLE vault_items (
                    id INTEGER PRIMARY KEY AUTOINCREMENT,
                    kind INTEGER NOT NULL,
                    title TEXT NOT NULL,
                    text_content TEXT NULL,
                    stored_relative_path TEXT NULL,
                    external_source_path TEXT NULL,
                    url TEXT NULL,
                    sha256_prefix TEXT NULL,
                    byte_size INTEGER NOT NULL DEFAULT 0,
                    tags TEXT NOT NULL DEFAULT '',
                    is_locked_copy INTEGER NOT NULL DEFAULT 0,
                    created_at_utc TEXT NOT NULL
                );
                CREATE VIRTUAL TABLE vault_fts USING fts5(
                    title,
                    text_content,
                    tags,
                    url,
                    tokenize='unicode61'
                );
                INSERT INTO vault_items (kind, title, text_content, tags, created_at_utc)
                VALUES (0, 'Legacy Note', 'Existing v1 vault body', 'legacy', '2026-12-01T00:00:00Z');
                INSERT INTO vault_fts (rowid, title, text_content, tags, url)
                VALUES (last_insert_rowid(), 'Legacy Note', 'Existing v1 vault body', 'legacy', '');
                PRAGMA user_version = 1;
                """;
            setupCmd.ExecuteNonQuery();

            using var idCmd = v1Conn.CreateCommand();
            idCmd.CommandText = "SELECT id FROM vault_items WHERE title = 'Legacy Note';";
            insertedItemId = (long)idCmd.ExecuteScalar()!;
        }

        // Run EdgeSenseDb.Initialize() to migrate v1 -> v2.
        var db = new EdgeSenseDb(paths);
        db.Initialize();
        // Verify idempotency on already-v2 DB as well.
        db.Initialize();

        using var conn = db.CreateConnection();
        conn.Open();

        using (var verCmd = conn.CreateCommand())
        {
            verCmd.CommandText = "PRAGMA user_version;";
            Assert.Equal(2L, verCmd.ExecuteScalar());
        }

        using (var countCmd = conn.CreateCommand())
        {
            countCmd.CommandText = "SELECT title || '|' || text_content FROM vault_items WHERE id = @id;";
            countCmd.Parameters.AddWithValue("@id", insertedItemId);
            Assert.Equal("Legacy Note|Existing v1 vault body", countCmd.ExecuteScalar());
        }

        using (var ftsCmd = conn.CreateCommand())
        {
            ftsCmd.CommandText = "SELECT rowid FROM vault_fts WHERE vault_fts MATCH 'legacy';";
            Assert.Equal(insertedItemId, ftsCmd.ExecuteScalar());
        }

        using (var idxCmd = conn.CreateCommand())
        {
            idxCmd.CommandText = "SELECT name FROM sqlite_master WHERE type='index' AND name='idx_vault_embeddings_status';";
            Assert.Equal("idx_vault_embeddings_status", idxCmd.ExecuteScalar());
        }

        var vectorBlob = new byte[512 * sizeof(float)];
        vectorBlob[0] = 0x3F;
        using (var insertEmb = conn.CreateCommand())
        {
            insertEmb.CommandText = """
                INSERT INTO vault_embeddings (vault_item_id, model_id, dim, vector_blob, source_hash, extracted_text, status, updated_at_utc)
                VALUES (@id, 'bge-small-zh-v1.5', 512, @blob, 'abc123', 'Existing v1 vault body', 1, '2026-12-03T00:00:00Z');
                """;
            insertEmb.Parameters.AddWithValue("@id", insertedItemId);
            insertEmb.Parameters.AddWithValue("@blob", vectorBlob);
            insertEmb.ExecuteNonQuery();
        }

        // Deleting parent vault_items row must cascade and delete vault_embeddings row.
        using (var delCmd = conn.CreateCommand())
        {
            delCmd.CommandText = "DELETE FROM vault_items WHERE id = @id;";
            delCmd.Parameters.AddWithValue("@id", insertedItemId);
            delCmd.ExecuteNonQuery();
        }

        using (var checkEmb = conn.CreateCommand())
        {
            checkEmb.CommandText = "SELECT COUNT(*) FROM vault_embeddings WHERE vault_item_id = @id;";
            checkEmb.Parameters.AddWithValue("@id", insertedItemId);
            Assert.Equal(0L, checkEmb.ExecuteScalar());
        }
    }

    [Fact]
    public async Task BgmModelManager_DownloadsVerifiesSidecar_DetectsTampering_AndResumesRange()
    {
        var root = CreateTempRoot();
        var paths = new EdgeSensePaths(root);
        paths.EnsureCreated();

        var modelBytes = Enumerable.Range(0, 1024).Select(i => (byte)(i % 251)).ToArray();
        var sha = Convert.ToHexString(SHA256.HashData(modelBytes)).ToLowerInvariant();
        var catalog = new[]
        {
            new BgmModelArtifact(
                "uvr-mdx-inst-hq4",
                "UVR-MDX-NET Inst HQ 4",
                "UVR-MDX-NET-Inst_HQ_4.onnx",
                "https://example.test/bgm.onnx",
                sha,
                modelBytes.Length)
        };

        // Pre-seed half in .part to verify HTTP 206 Range resume.
        var targetPath = Path.Combine(paths.AudioModelsDir, "UVR-MDX-NET-Inst_HQ_4.onnx");
        var partPath = $"{targetPath}.part";
        File.WriteAllBytes(partPath, modelBytes[..512]);

        var seenRangeHeaders = new Dictionary<string, string?>();
        var handler = new RangeStubHttpMessageHandler(
            new Dictionary<string, byte[]> { ["https://example.test/bgm.onnx"] = modelBytes },
            seenRangeHeaders);
        using var httpClient = new HttpClient(handler);

        var manager = new BgmModelManager(paths, httpClient, catalog);
        Assert.Equal(paths.AudioModelsDir, manager.GetAudioModelsDir());
        Assert.False(manager.AreAllModelsPresent());
        Assert.Null(manager.ResolvePrimaryModelPath());

        var progressEvents = new List<BgmDownloadProgress>();
        await manager.EnsureModelsDownloadedAsync(new SynchronousProgress<BgmDownloadProgress>(progressEvents.Add));

        Assert.Equal("bytes=512-", seenRangeHeaders["https://example.test/bgm.onnx"]);
        Assert.False(File.Exists(partPath));
        Assert.Equal(modelBytes, File.ReadAllBytes(targetPath));
        Assert.Equal(targetPath, manager.ResolvePrimaryModelPath());
        Assert.True(manager.AreAllModelsPresent());
        Assert.NotEmpty(progressEvents);
        Assert.True(File.Exists($"{targetPath}.verified.sha256"));

        // Non-blocking sidecar fast path reports verified without re-hashing.
        var fastStatus = Assert.Single(manager.GetStatus(verifyIntegrity: false));
        Assert.True(fastStatus.IsReady);
        Assert.True(fastStatus.Sha256Verified);

        // Silent corruption preserving file length + timestamp is trusted by fast path, caught by verifyIntegrity: true.
        var originalTimestamp = File.GetLastWriteTimeUtc(targetPath);
        var tampered = (byte[])modelBytes.Clone();
        tampered[123] ^= 0xFF;
        File.WriteAllBytes(targetPath, tampered);
        File.SetLastWriteTimeUtc(targetPath, originalTimestamp);

        var fastTampered = Assert.Single(manager.GetStatus(verifyIntegrity: false));
        Assert.True(fastTampered.IsReady);
        Assert.True(fastTampered.Sha256Verified);

        var deepTampered = Assert.Single(manager.GetStatus(verifyIntegrity: true));
        Assert.False(deepTampered.IsReady);
        Assert.False(deepTampered.Sha256Verified);
        Assert.False(File.Exists($"{targetPath}.verified.sha256"));
    }

    [Fact]
    public async Task BgmModelManager_ShaMismatch_CleansUpTempAndTargetFiles()
    {
        var root = CreateTempRoot();
        var paths = new EdgeSensePaths(root);
        paths.EnsureCreated();

        var badBytes = Encoding.UTF8.GetBytes(new string('B', 256));
        var expectedSha = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(new string('A', 256))));
        var catalog = new[]
        {
            new BgmModelArtifact("bad", "Bad BGM", "bad.onnx", "https://example.test/bad.onnx", expectedSha, 128)
        };

        var handler = new RangeStubHttpMessageHandler(
            new Dictionary<string, byte[]> { ["https://example.test/bad.onnx"] = badBytes });
        using var httpClient = new HttpClient(handler);
        var manager = new BgmModelManager(paths, httpClient, catalog);

        await Assert.ThrowsAsync<InvalidDataException>(() => manager.EnsureModelsDownloadedAsync());
        Assert.False(File.Exists(Path.Combine(paths.AudioModelsDir, "bad.onnx")));
        Assert.False(File.Exists(Path.Combine(paths.AudioModelsDir, "bad.onnx.part")));
        Assert.False(File.Exists(Path.Combine(paths.AudioModelsDir, "bad.onnx.verified.sha256")));
    }

    [Fact]
    public async Task EmbeddingModelManager_DownloadsModelAndVocab_VerifiesSidecar_DetectsTampering_AndResumesRange()
    {
        var root = CreateTempRoot();
        var paths = new EdgeSensePaths(root);
        paths.EnsureCreated();

        var onnxBytes = Enumerable.Range(0, 768).Select(i => (byte)(i % 241)).ToArray();
        var vocabBytes = Encoding.UTF8.GetBytes("[PAD]\n[UNK]\n[CLS]\n[SEP]\n你好\n世界\n");
        var onnxSha = Convert.ToHexString(SHA256.HashData(onnxBytes)).ToLowerInvariant();
        var vocabSha = Convert.ToHexString(SHA256.HashData(vocabBytes)).ToLowerInvariant();

        var catalog = new[]
        {
            new EmbeddingModelArtifact("bge-small-zh-v1.5-onnx", "BGE Small ZH ONNX", "model.onnx", "https://example.test/model.onnx", onnxSha, onnxBytes.Length),
            new EmbeddingModelArtifact("bge-small-zh-v1.5-vocab", "BGE Small ZH Vocab", "vocab.txt", "https://example.test/vocab.txt", vocabSha, vocabBytes.Length)
        };

        var modelPath = Path.Combine(paths.EmbeddingModelsDir, "model.onnx");
        var vocabPath = Path.Combine(paths.EmbeddingModelsDir, "vocab.txt");
        File.WriteAllBytes($"{modelPath}.part", onnxBytes[..256]);

        var seenRangeHeaders = new Dictionary<string, string?>();
        var handler = new RangeStubHttpMessageHandler(
            new Dictionary<string, byte[]>
            {
                ["https://example.test/model.onnx"] = onnxBytes,
                ["https://example.test/vocab.txt"] = vocabBytes
            },
            seenRangeHeaders);
        using var httpClient = new HttpClient(handler);

        var manager = new EmbeddingModelManager(paths, httpClient, catalog);
        Assert.Equal(paths.EmbeddingModelsDir, manager.GetEmbeddingModelsDir());
        Assert.False(manager.AreAllModelsPresent());
        Assert.Null(manager.ResolveModelPath());
        Assert.Null(manager.ResolveVocabPath());

        var progressEvents = new List<EmbeddingDownloadProgress>();
        await manager.EnsureModelsDownloadedAsync(new SynchronousProgress<EmbeddingDownloadProgress>(progressEvents.Add));

        Assert.Equal("bytes=256-", seenRangeHeaders["https://example.test/model.onnx"]);
        Assert.Null(seenRangeHeaders["https://example.test/vocab.txt"]);
        Assert.Equal(onnxBytes, File.ReadAllBytes(modelPath));
        Assert.Equal(vocabBytes, File.ReadAllBytes(vocabPath));
        Assert.Equal(modelPath, manager.ResolveModelPath());
        Assert.Equal(vocabPath, manager.ResolveVocabPath());
        Assert.True(manager.AreAllModelsPresent());
        Assert.NotEmpty(progressEvents);

        var fastStatuses = manager.GetStatus(verifyIntegrity: false);
        Assert.Equal(2, fastStatuses.Count);
        Assert.All(fastStatuses, s =>
        {
            Assert.True(s.IsReady);
            Assert.True(s.Sha256Verified);
        });

        // Tamper with vocab bytes while preserving length & timestamp -> verifyIntegrity: true detects it.
        var origTs = File.GetLastWriteTimeUtc(vocabPath);
        var badVocab = (byte[])vocabBytes.Clone();
        badVocab[0] = (byte)'X';
        File.WriteAllBytes(vocabPath, badVocab);
        File.SetLastWriteTimeUtc(vocabPath, origTs);

        var deepStatuses = manager.GetStatus(verifyIntegrity: true);
        var vocabStatus = deepStatuses.Single(s => s.Id == "bge-small-zh-v1.5-vocab");
        Assert.False(vocabStatus.IsReady);
        Assert.False(vocabStatus.Sha256Verified);

        // Bad SHA download cleans up .part
        var badCatalog = new[]
        {
            new EmbeddingModelArtifact("bad", "Bad Emb", "bad-emb.onnx", "https://example.test/bad-emb.onnx", onnxSha, 10)
        };
        var badHandler = new RangeStubHttpMessageHandler(
            new Dictionary<string, byte[]> { ["https://example.test/bad-emb.onnx"] = Encoding.UTF8.GetBytes("corrupt-bytes-12345") });
        using var badClient = new HttpClient(badHandler);
        var badManager = new EmbeddingModelManager(paths, badClient, badCatalog);

        await Assert.ThrowsAsync<InvalidDataException>(() => badManager.EnsureModelsDownloadedAsync());
        Assert.False(File.Exists(Path.Combine(paths.EmbeddingModelsDir, "bad-emb.onnx")));
        Assert.False(File.Exists(Path.Combine(paths.EmbeddingModelsDir, "bad-emb.onnx.part")));
    }

    [Fact]
    public void DefaultCatalogs_ContainVerifiedSha256AndMetadata()
    {
        var bgm = Assert.Single(BgmModelManager.DefaultCatalog);
        Assert.Equal("uvr-mdx-inst-hq4", bgm.Id);
        Assert.Equal("UVR-MDX-NET-Inst_HQ_4.onnx", bgm.FileName);
        Assert.Equal("3c4b5b9b05090fdf238f38ba5046813982d50e2a652e9cb3324ea79720c3c9c8", bgm.ExpectedSha256);
        Assert.Equal(59_074_342L, bgm.ExpectedMinBytes);
        Assert.Equal(44100, BgmModelManager.DefaultSampleRate);
        Assert.Equal(5120, BgmModelManager.DefaultFftSize);
        Assert.Equal(1024, BgmModelManager.DefaultHopLength);
        Assert.Equal(2560, BgmModelManager.DefaultDimF);
        Assert.Equal(256, BgmModelManager.DefaultDimT);

        var embModel = Assert.Single(EmbeddingModelManager.DefaultCatalog, a => a.Id == "bge-small-zh-v1.5-onnx");
        Assert.Equal("model.onnx", embModel.FileName);
        Assert.Contains("model_fp16.onnx", embModel.Url, StringComparison.Ordinal);
        Assert.Equal("60d0fe5eb8d4e251d4b24dff010a2625c10a013503f0d09f625e8a9b0311315f", embModel.ExpectedSha256);
        Assert.Equal(47_497_427L, embModel.ExpectedMinBytes);

        var embVocab = Assert.Single(EmbeddingModelManager.DefaultCatalog, a => a.Id == "bge-small-zh-v1.5-vocab");
        Assert.Equal("vocab.txt", embVocab.FileName);
        Assert.Equal("45bbac6b341c319adc98a532532882e91a9cefc0329aa57bac9ae761c27b291c", embVocab.ExpectedSha256);
        Assert.Equal(109_540L, embVocab.ExpectedMinBytes);
        Assert.Equal(512, EmbeddingModelManager.EmbeddingDimension);
        Assert.Equal(256, EmbeddingModelManager.DefaultStaticSequenceLength);
        Assert.True(EmbeddingModelManager.UseClsPooling);
    }

    private sealed class SynchronousProgress<T>(Action<T> handler) : IProgress<T>
    {
        public void Report(T value) => handler(value);
    }

    private sealed class RangeStubHttpMessageHandler(
        IReadOnlyDictionary<string, byte[]> responses,
        IDictionary<string, string?>? seenRangeHeaders = null) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var url = request.RequestUri?.ToString() ?? string.Empty;
            if (!responses.TryGetValue(url, out var payload))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
            }

            if (seenRangeHeaders is not null)
            {
                seenRangeHeaders[url] = request.Headers.Range?.ToString();
            }

            if (request.Headers.Range is not null)
            {
                var range = request.Headers.Range.Ranges.FirstOrDefault();
                if (range?.From is long from)
                {
                    if (from >= payload.Length || from < 0)
                    {
                        var rns = new HttpResponseMessage(HttpStatusCode.RequestedRangeNotSatisfiable);
                        rns.Content = new ByteArrayContent(Array.Empty<byte>());
                        rns.Content.Headers.ContentRange = new ContentRangeHeaderValue(payload.Length);
                        return Task.FromResult(rns);
                    }

                    var slice = payload[(int)from..];
                    var partialContent = new ByteArrayContent(slice);
                    partialContent.Headers.ContentLength = slice.Length;
                    partialContent.Headers.ContentRange = new ContentRangeHeaderValue(from, payload.Length - 1, payload.Length);
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.PartialContent)
                    {
                        Content = partialContent
                    });
                }
            }

            var content = new ByteArrayContent(payload);
            content.Headers.ContentLength = payload.Length;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = content });
        }
    }
}
