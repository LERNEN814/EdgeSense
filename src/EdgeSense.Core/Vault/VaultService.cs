using System.Globalization;
using System.Numerics.Tensors;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using EdgeSense.Core.Clipboard;
using EdgeSense.Core.Paths;
using EdgeSense.Core.Semantic;
using EdgeSense.Core.Storage;
using Microsoft.Data.Sqlite;

namespace EdgeSense.Core.Vault;

/// <summary>
/// Manages Smart Shelf storage, copy-locking, delete-safe external references,
/// drag-out descriptor preparation, and SQLite FTS5 full-text search.
/// </summary>
public sealed class VaultService
{
    private const int MaxGeneratedTitleLength = 80;
    private const int Sha256PrefixHexLength = 16;

    private const string SelectColumns = """
        v.id,
        v.kind,
        v.title,
        v.text_content,
        v.stored_relative_path,
        v.external_source_path,
        v.url,
        v.sha256_prefix,
        v.byte_size,
        v.tags,
        v.is_locked_copy,
        v.created_at_utc
        """;

    private static readonly Regex FtsTokenRegex = new(@"[\p{L}\p{N}_]+", RegexOptions.Compiled);
    private static readonly Regex WhitespaceRunRegex = new(@"\s+", RegexOptions.Compiled);

    private readonly EdgeSensePaths _paths;
    private readonly EdgeSenseDb _db;
    private readonly SemaphoreSlim _writeLock = new(1, 1);

    public VaultService(EdgeSensePaths paths, EdgeSenseDb db)
    {
        ArgumentNullException.ThrowIfNull(paths);
        ArgumentNullException.ThrowIfNull(db);

        _paths = paths;
        _db = db;
    }

    public async Task<VaultItem> AddImageAsync(
        byte[] pngBytes,
        string title,
        string tags = "",
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(pngBytes);
        if (pngBytes.Length == 0)
        {
            throw new ArgumentException("Image payload cannot be empty.", nameof(pngBytes));
        }

        ArgumentException.ThrowIfNullOrWhiteSpace(title);

        var now = DateTimeOffset.UtcNow;
        var normalizedTitle = title.Trim();
        var normalizedTags = NormalizeTags(tags);
        var sha256Prefix = ComputeSha256Prefix(pngBytes);
        var byteSize = pngBytes.LongLength;

        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            _paths.EnsureCreated();
            var storedRelativePath = BuildVaultRelativePath(now, ".png");
            var storedFullPath = _paths.ResolveDataRelativePath(storedRelativePath);

            try
            {
                await File.WriteAllBytesAsync(storedFullPath, pngBytes, ct).ConfigureAwait(false);
                return await InsertItemAsync(
                    kind: VaultItemKind.Image,
                    title: normalizedTitle,
                    textContent: null,
                    storedRelativePath: storedRelativePath,
                    externalSourcePath: null,
                    url: null,
                    sha256Prefix: sha256Prefix,
                    byteSize: byteSize,
                    tags: normalizedTags,
                    isLockedCopy: true,
                    createdAtUtc: now,
                    ct: ct).ConfigureAwait(false);
            }
            catch
            {
                DeleteVaultFileIfExists(storedRelativePath);
                throw;
            }
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public async Task<VaultItem> AddFileReferenceAsync(
        string sourcePath,
        bool copyToVault = false,
        string tags = "",
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sourcePath);

        var fullSourcePath = Path.GetFullPath(sourcePath);
        var fileName = Path.GetFileName(fullSourcePath);
        var title = string.IsNullOrWhiteSpace(fileName) ? fullSourcePath : fileName;
        var normalizedTags = NormalizeTags(tags);
        var now = DateTimeOffset.UtcNow;

        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            string? storedRelativePath = null;
            string? sha256Prefix = null;
            long byteSize = 0;

            try
            {
                if (copyToVault)
                {
                    if (!File.Exists(fullSourcePath))
                    {
                        throw new FileNotFoundException("Source file does not exist.", fullSourcePath);
                    }

                    _paths.EnsureCreated();
                    storedRelativePath = BuildVaultRelativePath(now, Path.GetExtension(fullSourcePath));
                    var destFullPath = _paths.ResolveDataRelativePath(storedRelativePath);
                    (sha256Prefix, byteSize) = await HashFileCoreAsync(fullSourcePath, destFullPath, ct)
                        .ConfigureAwait(false);
                }
                else if (File.Exists(fullSourcePath))
                {
                    (sha256Prefix, byteSize) = await HashFileCoreAsync(fullSourcePath, destFullPath: null, ct)
                        .ConfigureAwait(false);
                }

                return await InsertItemAsync(
                    kind: VaultItemKind.FileRef,
                    title: title,
                    textContent: null,
                    storedRelativePath: storedRelativePath,
                    externalSourcePath: fullSourcePath,
                    url: null,
                    sha256Prefix: sha256Prefix,
                    byteSize: byteSize,
                    tags: normalizedTags,
                    isLockedCopy: copyToVault,
                    createdAtUtc: now,
                    ct: ct).ConfigureAwait(false);
            }
            catch
            {
                DeleteVaultFileIfExists(storedRelativePath);
                throw;
            }
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public async Task<VaultItem> AddUrlAsync(
        string url,
        string? title = null,
        string tags = "",
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(url);

        var trimmedUrl = url.Trim();
        if (!Uri.TryCreate(trimmedUrl, UriKind.Absolute, out var parsedUri))
        {
            throw new ArgumentException($"Invalid absolute URL: '{url}'.", nameof(url));
        }

        var resolvedTitle = !string.IsNullOrWhiteSpace(title)
            ? title.Trim()
            : (string.IsNullOrWhiteSpace(parsedUri.Host) ? trimmedUrl : parsedUri.Host);
        var normalizedTags = NormalizeTags(tags);
        var utf8Bytes = Encoding.UTF8.GetBytes(trimmedUrl);
        var now = DateTimeOffset.UtcNow;

        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            return await InsertItemAsync(
                kind: VaultItemKind.Url,
                title: resolvedTitle,
                textContent: null,
                storedRelativePath: null,
                externalSourcePath: null,
                url: trimmedUrl,
                sha256Prefix: ComputeSha256Prefix(utf8Bytes),
                byteSize: utf8Bytes.LongLength,
                tags: normalizedTags,
                isLockedCopy: false,
                createdAtUtc: now,
                ct: ct).ConfigureAwait(false);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public async Task<VaultItem> AddTextAsync(
        string text,
        string? title = null,
        string tags = "",
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(text);

        var resolvedTitle = !string.IsNullOrWhiteSpace(title)
            ? title.Trim()
            : BuildGeneratedTitle(text);
        var normalizedTags = NormalizeTags(tags);
        var utf8Bytes = Encoding.UTF8.GetBytes(text);
        var now = DateTimeOffset.UtcNow;

        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            return await InsertItemAsync(
                kind: VaultItemKind.Text,
                title: resolvedTitle,
                textContent: text,
                storedRelativePath: null,
                externalSourcePath: null,
                url: null,
                sha256Prefix: ComputeSha256Prefix(utf8Bytes),
                byteSize: utf8Bytes.LongLength,
                tags: normalizedTags,
                isLockedCopy: false,
                createdAtUtc: now,
                ct: ct).ConfigureAwait(false);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public async Task<VaultItem> PromoteFromClipboardAsync(ClipboardEntry entry, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(entry);

        switch (entry.Kind)
        {
            case ClipboardKind.Text:
            {
                var text = entry.TextContent ?? entry.ContentPreview;
                if (string.IsNullOrWhiteSpace(text))
                {
                    throw new InvalidOperationException($"Clipboard entry {entry.Id} has empty text content.");
                }

                var title = string.IsNullOrWhiteSpace(entry.ContentPreview) ? null : entry.ContentPreview;
                if (TryGetHttpUrl(text, out var httpUrl))
                {
                    return await AddUrlAsync(httpUrl, title, ct: ct).ConfigureAwait(false);
                }

                return await AddTextAsync(text, title, ct: ct).ConfigureAwait(false);
            }

            case ClipboardKind.Image:
            {
                if (string.IsNullOrWhiteSpace(entry.ImageRelativePath))
                {
                    throw new InvalidOperationException($"Clipboard image entry {entry.Id} has no image path.");
                }

                var sourceImagePath = _paths.ResolveDataRelativePath(entry.ImageRelativePath);
                if (!File.Exists(sourceImagePath))
                {
                    throw new FileNotFoundException("Clipboard image file could not be found.", sourceImagePath);
                }

                var imageBytes = await File.ReadAllBytesAsync(sourceImagePath, ct).ConfigureAwait(false);
                var title = string.IsNullOrWhiteSpace(entry.ContentPreview)
                    ? Path.GetFileName(sourceImagePath)
                    : entry.ContentPreview;

                return await AddImageAsync(imageBytes, title, ct: ct).ConfigureAwait(false);
            }

            case ClipboardKind.FileList:
            {
                var firstFile = entry.FilePaths.FirstOrDefault(static p => !string.IsNullOrWhiteSpace(p));
                if (firstFile is null)
                {
                    throw new InvalidOperationException($"Clipboard file entry {entry.Id} contains no valid file paths.");
                }

                return await AddFileReferenceAsync(firstFile, copyToVault: false, ct: ct).ConfigureAwait(false);
            }

            default:
                throw new ArgumentOutOfRangeException(nameof(entry), entry.Kind, "Unsupported clipboard entry kind.");
        }
    }

    public async Task<VaultItem> LockCopyAsync(long itemId, CancellationToken ct = default)
    {
        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var conn = _db.CreateConnection();
            await conn.OpenAsync(ct).ConfigureAwait(false);

            var existing = await ReadByIdAsync(conn, itemId, ct).ConfigureAwait(false)
                ?? throw new KeyNotFoundException($"Vault item {itemId} was not found.");

            if (existing.IsLockedCopy && !string.IsNullOrWhiteSpace(existing.StoredRelativePath))
            {
                var existingPath = ResolveExistingVaultFile(existing.StoredRelativePath);
                if (existingPath is not null)
                {
                    return existing with { IsMissing = false };
                }
            }

            if (existing.Kind != VaultItemKind.FileRef)
            {
                throw new InvalidOperationException(
                    $"Vault item {itemId} of kind '{existing.Kind}' cannot be lock-copied.");
            }

            if (string.IsNullOrWhiteSpace(existing.ExternalSourcePath))
            {
                throw new InvalidOperationException($"Vault item {itemId} has no external source path to copy.");
            }

            if (!File.Exists(existing.ExternalSourcePath))
            {
                throw new FileNotFoundException(
                    "Cannot lock copy because external source file does not exist.",
                    existing.ExternalSourcePath);
            }

            _paths.EnsureCreated();
            var storedRelativePath = BuildVaultRelativePath(
                DateTimeOffset.UtcNow,
                Path.GetExtension(existing.ExternalSourcePath));
            var destFullPath = _paths.ResolveDataRelativePath(storedRelativePath);

            try
            {
                var (sha256Prefix, byteSize) = await HashFileCoreAsync(existing.ExternalSourcePath, destFullPath, ct)
                    .ConfigureAwait(false);

                await using var cmd = conn.CreateCommand();
                cmd.CommandText = """
                    UPDATE vault_items
                    SET stored_relative_path = @storedRelativePath,
                        sha256_prefix = @sha256Prefix,
                        byte_size = @byteSize,
                        is_locked_copy = 1
                    WHERE id = @id;
                    """;
                cmd.Parameters.AddWithValue("@storedRelativePath", storedRelativePath);
                cmd.Parameters.AddWithValue("@sha256Prefix", sha256Prefix);
                cmd.Parameters.AddWithValue("@byteSize", byteSize);
                cmd.Parameters.AddWithValue("@id", itemId);

                await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);

                return existing with
                {
                    StoredRelativePath = storedRelativePath,
                    Sha256Prefix = sha256Prefix,
                    ByteSize = byteSize,
                    IsLockedCopy = true,
                    IsMissing = false
                };
            }
            catch
            {
                DeleteVaultFileIfExists(storedRelativePath);
                throw;
            }
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public async Task<VaultItem> RelocateFileAsync(
        long itemId,
        string newPath,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(newPath);

        var fullNewPath = Path.GetFullPath(newPath);
        if (!File.Exists(fullNewPath))
        {
            throw new FileNotFoundException("Relocated target file does not exist.", fullNewPath);
        }

        var fileName = Path.GetFileName(fullNewPath);
        var newTitle = string.IsNullOrWhiteSpace(fileName) ? fullNewPath : fileName;

        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var conn = _db.CreateConnection();
            await conn.OpenAsync(ct).ConfigureAwait(false);

            var existing = await ReadByIdAsync(conn, itemId, ct).ConfigureAwait(false)
                ?? throw new KeyNotFoundException($"Vault item {itemId} was not found.");

            if (existing.Kind != VaultItemKind.FileRef)
            {
                throw new InvalidOperationException(
                    $"Vault item {itemId} of kind '{existing.Kind}' cannot be relocated.");
            }

            var (sha256Prefix, byteSize) = await HashFileCoreAsync(fullNewPath, destFullPath: null, ct)
                .ConfigureAwait(false);

            var storedRelativePath = existing.StoredRelativePath;
            var isLockedCopy = existing.IsLockedCopy;
            if (isLockedCopy && ResolveExistingVaultFile(storedRelativePath) is null)
            {
                storedRelativePath = null;
                isLockedCopy = false;
            }

            await using var tx = (SqliteTransaction)await conn.BeginTransactionAsync(ct).ConfigureAwait(false);

            await using (var updateCmd = conn.CreateCommand())
            {
                updateCmd.Transaction = tx;
                updateCmd.CommandText = """
                    UPDATE vault_items
                    SET title = @title,
                        external_source_path = @externalSourcePath,
                        stored_relative_path = @storedRelativePath,
                        sha256_prefix = @sha256Prefix,
                        byte_size = @byteSize,
                        is_locked_copy = @isLockedCopy
                    WHERE id = @id;
                    """;
                updateCmd.Parameters.AddWithValue("@title", newTitle);
                updateCmd.Parameters.AddWithValue("@externalSourcePath", fullNewPath);
                updateCmd.Parameters.AddWithValue("@storedRelativePath", (object?)storedRelativePath ?? DBNull.Value);
                updateCmd.Parameters.AddWithValue("@sha256Prefix", sha256Prefix);
                updateCmd.Parameters.AddWithValue("@byteSize", byteSize);
                updateCmd.Parameters.AddWithValue("@isLockedCopy", isLockedCopy ? 1 : 0);
                updateCmd.Parameters.AddWithValue("@id", itemId);
                await updateCmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }

            await using (var deleteFtsCmd = conn.CreateCommand())
            {
                deleteFtsCmd.Transaction = tx;
                deleteFtsCmd.CommandText = "DELETE FROM vault_fts WHERE rowid = @id;";
                deleteFtsCmd.Parameters.AddWithValue("@id", itemId);
                await deleteFtsCmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }

            await using (var insertFtsCmd = conn.CreateCommand())
            {
                insertFtsCmd.Transaction = tx;
                insertFtsCmd.CommandText = """
                    INSERT INTO vault_fts (rowid, title, text_content, tags, url)
                    VALUES (@id, @title, @textContent, @tags, @url);
                    """;
                insertFtsCmd.Parameters.AddWithValue("@id", itemId);
                insertFtsCmd.Parameters.AddWithValue("@title", newTitle);
                insertFtsCmd.Parameters.AddWithValue("@textContent", existing.TextContent ?? string.Empty);
                insertFtsCmd.Parameters.AddWithValue("@tags", existing.Tags);
                insertFtsCmd.Parameters.AddWithValue("@url", existing.Url ?? string.Empty);
                await insertFtsCmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }

            await using (var deleteEmbeddingsCmd = conn.CreateCommand())
            {
                deleteEmbeddingsCmd.Transaction = tx;
                deleteEmbeddingsCmd.CommandText = "DELETE FROM vault_embeddings WHERE vault_item_id = @id;";
                deleteEmbeddingsCmd.Parameters.AddWithValue("@id", itemId);
                await deleteEmbeddingsCmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }

            await tx.CommitAsync(ct).ConfigureAwait(false);

            return existing with
            {
                Title = newTitle,
                StoredRelativePath = storedRelativePath,
                ExternalSourcePath = fullNewPath,
                Sha256Prefix = sha256Prefix,
                ByteSize = byteSize,
                IsLockedCopy = isLockedCopy,
                IsMissing = ComputeIsMissing(existing.Kind, storedRelativePath, fullNewPath)
            };
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public async Task<IReadOnlyList<VaultItem>> SearchAsync(string? query = null, CancellationToken ct = default)
    {
        await using var conn = _db.CreateConnection();
        await conn.OpenAsync(ct).ConfigureAwait(false);

        if (string.IsNullOrWhiteSpace(query))
        {
            await using var listCmd = conn.CreateCommand();
            listCmd.CommandText = $"""
                SELECT {SelectColumns}
                FROM vault_items v
                ORDER BY v.created_at_utc DESC, v.id DESC;
                """;

            var allItems = new List<VaultItem>();
            await using var listReader = await listCmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await listReader.ReadAsync(ct).ConfigureAwait(false))
            {
                allItems.Add(MapItem(listReader));
            }

            return allItems;
        }

        var trimmedQuery = query.Trim();
        var items = new List<VaultItem>();
        var seenIds = new HashSet<long>();

        var matchExpression = BuildSafeFtsMatchQuery(trimmedQuery);
        if (matchExpression is not null)
        {
            await using var ftsCmd = conn.CreateCommand();
            ftsCmd.CommandText = $"""
                SELECT {SelectColumns}
                FROM vault_fts
                INNER JOIN vault_items v ON v.id = vault_fts.rowid
                WHERE vault_fts MATCH @matchQuery
                ORDER BY bm25(vault_fts), v.created_at_utc DESC, v.id DESC;
                """;
            ftsCmd.Parameters.AddWithValue("@matchQuery", matchExpression);

            await using var ftsReader = await ftsCmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await ftsReader.ReadAsync(ct).ConfigureAwait(false))
            {
                var item = MapItem(ftsReader);
                if (seenIds.Add(item.Id))
                {
                    items.Add(item);
                }
            }
        }

        bool hasCjkWithoutSpaces = ContainsCjk(trimmedQuery) && !trimmedQuery.Any(char.IsWhiteSpace);
        if (items.Count == 0 || hasCjkWithoutSpaces)
        {
            await using var likeCmd = conn.CreateCommand();
            likeCmd.CommandText = $"""
                SELECT {SelectColumns}
                FROM vault_items v
                WHERE (
                    COALESCE(v.title, '') LIKE @likePattern ESCAPE '\'
                    OR COALESCE(v.text_content, '') LIKE @likePattern ESCAPE '\'
                    OR COALESCE(v.tags, '') LIKE @likePattern ESCAPE '\'
                    OR COALESCE(v.url, '') LIKE @likePattern ESCAPE '\'
                    OR EXISTS (
                        SELECT 1
                        FROM vault_embeddings e
                        WHERE e.vault_item_id = v.id
                          AND COALESCE(e.extracted_text, '') LIKE @likePattern ESCAPE '\'
                    )
                )
                ORDER BY v.created_at_utc DESC, v.id DESC;
                """;
            likeCmd.Parameters.AddWithValue("@likePattern", $"%{EscapeLikePattern(trimmedQuery)}%");

            await using var likeReader = await likeCmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await likeReader.ReadAsync(ct).ConfigureAwait(false))
            {
                var item = MapItem(likeReader);
                if (seenIds.Add(item.Id))
                {
                    items.Add(item);
                }
            }
        }

        return items;
    }

    public async Task<IReadOnlyList<VaultSearchHit>> SearchHybridAsync(
        string? query,
        float[]? queryVector,
        VaultEmbeddingStore? embeddingStore = null,
        double minCosineThreshold = 0.40,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(query))
        {
            var allItems = await SearchAsync(null, ct).ConfigureAwait(false);
            return allItems
                .Select(static item => new VaultSearchHit(item, VaultSearchMatchKind.Keyword, 1.0))
                .ToList();
        }

        const double rrfK = 60.0;
        const int maxSemanticCandidates = 25;

        var keywordItems = await SearchAsync(query, ct).ConfigureAwait(false);
        var keywordRanks = new Dictionary<long, (VaultItem Item, int Rank)>(keywordItems.Count);
        for (var i = 0; i < keywordItems.Count; i++)
        {
            keywordRanks.TryAdd(keywordItems[i].Id, (keywordItems[i], i));
        }

        var semanticRanks = new Dictionary<long, (int Rank, double Cosine)>();
        if (queryVector is { Length: > 0 } && embeddingStore is not null)
        {
            var indexedEntries = await embeddingStore
                .LoadAllIndexedVectorsAsync(EmbeddingModelManager.ModelId, ct)
                .ConfigureAwait(false);

            var candidates = new List<(long ItemId, double Cosine)>();
            foreach (var entry in indexedEntries)
            {
                if (entry.Vector.Length != queryVector.Length)
                {
                    continue;
                }

                double similarity = TensorPrimitives.CosineSimilarity(queryVector.AsSpan(), entry.Vector.AsSpan());
                if (!double.IsNaN(similarity) && similarity >= minCosineThreshold)
                {
                    candidates.Add((entry.VaultItemId, similarity));
                }
            }

            candidates.Sort(static (a, b) => b.Cosine.CompareTo(a.Cosine));
            var takeCount = Math.Min(candidates.Count, maxSemanticCandidates);
            for (var i = 0; i < takeCount; i++)
            {
                semanticRanks[candidates[i].ItemId] = (i, candidates[i].Cosine);
            }
        }

        var semanticOnlyIds = new List<long>();
        foreach (var id in semanticRanks.Keys)
        {
            if (!keywordRanks.ContainsKey(id))
            {
                semanticOnlyIds.Add(id);
            }
        }

        var semanticOnlyItems = semanticOnlyIds.Count > 0
            ? (await GetByIdsAsync(semanticOnlyIds, ct).ConfigureAwait(false)).ToDictionary(static item => item.Id)
            : new Dictionary<long, VaultItem>();

        var allCandidateIds = new HashSet<long>(keywordRanks.Keys);
        allCandidateIds.UnionWith(semanticRanks.Keys);

        var hits = new List<VaultSearchHit>(allCandidateIds.Count);
        foreach (var id in allCandidateIds)
        {
            var hasKeyword = keywordRanks.TryGetValue(id, out var kw);
            var hasSemantic = semanticRanks.TryGetValue(id, out var sem);

            VaultItem? item = hasKeyword
                ? kw.Item
                : (semanticOnlyItems.TryGetValue(id, out var fetched) ? fetched : null);
            if (item is null)
            {
                continue;
            }

            if (hasKeyword && hasSemantic)
            {
                var score = 1.0 / (rrfK + kw.Rank + 1) + 1.0 / (rrfK + sem.Rank + 1);
                hits.Add(new VaultSearchHit(item, VaultSearchMatchKind.Hybrid, score, sem.Cosine));
            }
            else if (hasKeyword)
            {
                var score = 1.0 / (rrfK + kw.Rank + 1);
                hits.Add(new VaultSearchHit(item, VaultSearchMatchKind.Keyword, score));
            }
            else
            {
                var score = 1.0 / (rrfK + sem.Rank + 1);
                hits.Add(new VaultSearchHit(item, VaultSearchMatchKind.Semantic, score, sem.Cosine));
            }
        }

        hits.Sort(static (a, b) =>
        {
            var scoreCmp = b.Score.CompareTo(a.Score);
            if (scoreCmp != 0)
            {
                return scoreCmp;
            }

            var timeCmp = b.Item.CreatedAtUtc.CompareTo(a.Item.CreatedAtUtc);
            return timeCmp != 0 ? timeCmp : b.Item.Id.CompareTo(a.Item.Id);
        });

        return hits;
    }

    public async Task<IReadOnlyList<VaultItem>> GetByIdsAsync(
        IReadOnlyList<long> ids,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(ids);
        if (ids.Count == 0)
        {
            return Array.Empty<VaultItem>();
        }

        var distinctIds = ids.Distinct().ToList();
        await using var conn = _db.CreateConnection();
        await conn.OpenAsync(ct).ConfigureAwait(false);

        const int chunkSize = 500;
        var results = new List<VaultItem>(distinctIds.Count);

        for (var offset = 0; offset < distinctIds.Count; offset += chunkSize)
        {
            var count = Math.Min(chunkSize, distinctIds.Count - offset);
            await using var cmd = conn.CreateCommand();
            var paramNames = new string[count];
            for (var i = 0; i < count; i++)
            {
                var paramName = $"@id{i}";
                paramNames[i] = paramName;
                cmd.Parameters.AddWithValue(paramName, distinctIds[offset + i]);
            }

            cmd.CommandText = $"""
                SELECT {SelectColumns}
                FROM vault_items v
                WHERE v.id IN ({string.Join(", ", paramNames)});
                """;

            await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                results.Add(MapItem(reader));
            }
        }

        return results;
    }

    public async Task<IReadOnlyList<long>> GetAllIdsAsync(CancellationToken ct = default)
    {
        await using var conn = _db.CreateConnection();
        await conn.OpenAsync(ct).ConfigureAwait(false);

        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT id
            FROM vault_items
            ORDER BY created_at_utc DESC, id DESC;
            """;

        var ids = new List<long>();
        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            ids.Add(reader.GetInt64(0));
        }

        return ids;
    }

    public DragOutDescriptor? PrepareDragOut(VaultItem item)
    {
        ArgumentNullException.ThrowIfNull(item);

        if (item.IsMissing)
        {
            return null;
        }

        switch (item.Kind)
        {
            case VaultItemKind.Image:
            {
                var path = ResolveExistingVaultFile(item.StoredRelativePath);
                return path is null ? null : new DragOutDescriptor(VaultItemKind.Image, path, null);
            }

            case VaultItemKind.FileRef:
            {
                if (item.IsLockedCopy && !string.IsNullOrWhiteSpace(item.StoredRelativePath))
                {
                    var lockedPath = ResolveExistingVaultFile(item.StoredRelativePath);
                    return lockedPath is null ? null : new DragOutDescriptor(VaultItemKind.FileRef, lockedPath, null);
                }

                if (string.IsNullOrWhiteSpace(item.ExternalSourcePath) || !File.Exists(item.ExternalSourcePath))
                {
                    return null;
                }

                return new DragOutDescriptor(VaultItemKind.FileRef, item.ExternalSourcePath, null);
            }

            case VaultItemKind.Url:
                return string.IsNullOrWhiteSpace(item.Url)
                    ? null
                    : new DragOutDescriptor(VaultItemKind.Url, null, item.Url);

            case VaultItemKind.Text:
                return string.IsNullOrWhiteSpace(item.TextContent)
                    ? null
                    : new DragOutDescriptor(VaultItemKind.Text, null, item.TextContent);

            default:
                return null;
        }
    }

    /// <summary>
    /// Deletes the vault item row, its <c>vault_fts</c> entry, and ONLY its internal copy
    /// strictly inside <see cref="EdgeSensePaths.VaultDir"/>. Never deletes <c>ExternalSourcePath</c>.
    /// </summary>
    public async Task DeleteAsync(long itemId, CancellationToken ct = default)
    {
        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var conn = _db.CreateConnection();
            await conn.OpenAsync(ct).ConfigureAwait(false);
            await using var tx = (SqliteTransaction)await conn.BeginTransactionAsync(ct).ConfigureAwait(false);

            string? storedRelativePath = null;
            await using (var selectCmd = conn.CreateCommand())
            {
                selectCmd.Transaction = tx;
                selectCmd.CommandText = "SELECT stored_relative_path FROM vault_items WHERE id = @id LIMIT 1;";
                selectCmd.Parameters.AddWithValue("@id", itemId);
                var scalar = await selectCmd.ExecuteScalarAsync(ct).ConfigureAwait(false);
                if (scalar is string relPath && !string.IsNullOrWhiteSpace(relPath))
                {
                    storedRelativePath = relPath;
                }
            }

            await using (var deleteFtsCmd = conn.CreateCommand())
            {
                deleteFtsCmd.Transaction = tx;
                deleteFtsCmd.CommandText = "DELETE FROM vault_fts WHERE rowid = @id;";
                deleteFtsCmd.Parameters.AddWithValue("@id", itemId);
                await deleteFtsCmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }

            await using (var deleteItemCmd = conn.CreateCommand())
            {
                deleteItemCmd.Transaction = tx;
                deleteItemCmd.CommandText = "DELETE FROM vault_items WHERE id = @id;";
                deleteItemCmd.Parameters.AddWithValue("@id", itemId);
                await deleteItemCmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }

            await tx.CommitAsync(ct).ConfigureAwait(false);

            DeleteVaultFileIfExists(storedRelativePath);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    private async Task<VaultItem> InsertItemAsync(
        VaultItemKind kind,
        string title,
        string? textContent,
        string? storedRelativePath,
        string? externalSourcePath,
        string? url,
        string? sha256Prefix,
        long byteSize,
        string tags,
        bool isLockedCopy,
        DateTimeOffset createdAtUtc,
        CancellationToken ct)
    {
        var normalizedCreated = createdAtUtc.ToUniversalTime();

        await using var conn = _db.CreateConnection();
        await conn.OpenAsync(ct).ConfigureAwait(false);
        await using var tx = (SqliteTransaction)await conn.BeginTransactionAsync(ct).ConfigureAwait(false);

        long id;
        await using (var cmd = conn.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText = """
                INSERT INTO vault_items (
                    kind,
                    title,
                    text_content,
                    stored_relative_path,
                    external_source_path,
                    url,
                    sha256_prefix,
                    byte_size,
                    tags,
                    is_locked_copy,
                    created_at_utc
                )
                VALUES (
                    @kind,
                    @title,
                    @textContent,
                    @storedRelativePath,
                    @externalSourcePath,
                    @url,
                    @sha256Prefix,
                    @byteSize,
                    @tags,
                    @isLockedCopy,
                    @createdAtUtc
                );
                SELECT last_insert_rowid();
                """;
            cmd.Parameters.AddWithValue("@kind", (int)kind);
            cmd.Parameters.AddWithValue("@title", title);
            cmd.Parameters.AddWithValue("@textContent", (object?)textContent ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@storedRelativePath", (object?)storedRelativePath ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@externalSourcePath", (object?)externalSourcePath ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@url", (object?)url ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@sha256Prefix", (object?)sha256Prefix ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@byteSize", byteSize);
            cmd.Parameters.AddWithValue("@tags", tags);
            cmd.Parameters.AddWithValue("@isLockedCopy", isLockedCopy ? 1 : 0);
            cmd.Parameters.AddWithValue(
                "@createdAtUtc",
                normalizedCreated.ToString("O", CultureInfo.InvariantCulture));

            var scalar = await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false);
            id = Convert.ToInt64(scalar, CultureInfo.InvariantCulture);
        }

        await using (var ftsCmd = conn.CreateCommand())
        {
            ftsCmd.Transaction = tx;
            ftsCmd.CommandText = """
                INSERT INTO vault_fts (rowid, title, text_content, tags, url)
                VALUES (@id, @title, @textContent, @tags, @url);
                """;
            ftsCmd.Parameters.AddWithValue("@id", id);
            ftsCmd.Parameters.AddWithValue("@title", title);
            ftsCmd.Parameters.AddWithValue("@textContent", textContent ?? string.Empty);
            ftsCmd.Parameters.AddWithValue("@tags", tags);
            ftsCmd.Parameters.AddWithValue("@url", url ?? string.Empty);
            await ftsCmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }

        await tx.CommitAsync(ct).ConfigureAwait(false);

        var isMissing = ComputeIsMissing(kind, storedRelativePath, externalSourcePath);
        return new VaultItem(
            id,
            kind,
            title,
            textContent,
            storedRelativePath,
            externalSourcePath,
            url,
            sha256Prefix,
            byteSize,
            tags,
            isLockedCopy,
            isMissing,
            normalizedCreated);
    }

    private async Task<VaultItem?> ReadByIdAsync(SqliteConnection conn, long id, CancellationToken ct)
    {
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = $"""
            SELECT {SelectColumns}
            FROM vault_items v
            WHERE v.id = @id
            LIMIT 1;
            """;
        cmd.Parameters.AddWithValue("@id", id);

        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        return await reader.ReadAsync(ct).ConfigureAwait(false)
            ? MapItem(reader)
            : null;
    }

    private VaultItem MapItem(SqliteDataReader reader)
    {
        var id = reader.GetInt64(0);
        var kind = (VaultItemKind)reader.GetInt32(1);
        var title = reader.GetString(2);
        var textContent = reader.IsDBNull(3) ? null : reader.GetString(3);
        var storedRelativePath = reader.IsDBNull(4) ? null : reader.GetString(4);
        var externalSourcePath = reader.IsDBNull(5) ? null : reader.GetString(5);
        var url = reader.IsDBNull(6) ? null : reader.GetString(6);
        var sha256Prefix = reader.IsDBNull(7) ? null : reader.GetString(7);
        var byteSize = reader.GetInt64(8);
        var tags = reader.GetString(9);
        var isLockedCopy = reader.GetInt32(10) != 0;
        var createdAtUtc = DateTimeOffset.Parse(
            reader.GetString(11),
            CultureInfo.InvariantCulture,
            DateTimeStyles.RoundtripKind);

        var isMissing = ComputeIsMissing(kind, storedRelativePath, externalSourcePath);

        return new VaultItem(
            id,
            kind,
            title,
            textContent,
            storedRelativePath,
            externalSourcePath,
            url,
            sha256Prefix,
            byteSize,
            tags,
            isLockedCopy,
            isMissing,
            createdAtUtc);
    }

    private bool ComputeIsMissing(VaultItemKind kind, string? storedRelativePath, string? externalSourcePath)
    {
        if (!string.IsNullOrWhiteSpace(storedRelativePath))
        {
            return ResolveExistingVaultFile(storedRelativePath) is null;
        }

        if (kind == VaultItemKind.FileRef)
        {
            return string.IsNullOrWhiteSpace(externalSourcePath) || !File.Exists(externalSourcePath);
        }

        return false;
    }

    private string? ResolveExistingVaultFile(string? storedRelativePath)
    {
        if (string.IsNullOrWhiteSpace(storedRelativePath))
        {
            return null;
        }

        var fullPath = _paths.ResolveDataRelativePath(storedRelativePath);
        return IsStrictlyInsideVaultDir(fullPath) && File.Exists(fullPath)
            ? fullPath
            : null;
    }

    private void DeleteVaultFileIfExists(string? storedRelativePath)
    {
        if (string.IsNullOrWhiteSpace(storedRelativePath))
        {
            return;
        }

        try
        {
            var fullPath = _paths.ResolveDataRelativePath(storedRelativePath);
            if (IsStrictlyInsideVaultDir(fullPath) && File.Exists(fullPath))
            {
                File.Delete(fullPath);
            }
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    private bool IsStrictlyInsideVaultDir(string fullPath)
    {
        var vaultRoot = EnsureTrailingSeparator(_paths.VaultDir);
        var candidate = Path.GetFullPath(fullPath);
        return candidate.StartsWith(vaultRoot, StringComparison.OrdinalIgnoreCase);
    }

    private static string BuildVaultRelativePath(DateTimeOffset timestamp, string? extension)
    {
        var cleanExt = string.IsNullOrWhiteSpace(extension) ? string.Empty : extension.Trim();
        return Path.Combine("vault", $"{timestamp:yyyyMMddHHmmssfff}_{Guid.NewGuid():N}{cleanExt}");
    }

    private static string? BuildSafeFtsMatchQuery(string query)
    {
        var matches = FtsTokenRegex.Matches(query);
        if (matches.Count == 0)
        {
            return null;
        }

        var terms = new List<string>(matches.Count);
        foreach (Match match in matches)
        {
            var token = match.Value;
            terms.Add(token.Length >= 2 ? $"\"{token}\"*" : $"\"{token}\"");
        }

        return string.Join(' ', terms);
    }

    private static bool ContainsCjk(string text)
    {
        foreach (char c in text)
        {
            if ((c >= '\u4E00' && c <= '\u9FFF') ||
                (c >= '\u3400' && c <= '\u4DBF') ||
                (c >= '\uF900' && c <= '\uFAFF') ||
                (c >= '\u3040' && c <= '\u30FF') ||
                (c >= '\uAC00' && c <= '\uD7AF'))
            {
                return true;
            }
        }

        return false;
    }

    private static string EscapeLikePattern(string value) =>
        value
            .Replace("\\", "\\\\", StringComparison.Ordinal)
            .Replace("%", "\\%", StringComparison.Ordinal)
            .Replace("_", "\\_", StringComparison.Ordinal);

    private static string BuildGeneratedTitle(string text)
    {
        var collapsed = WhitespaceRunRegex.Replace(text, " ").Trim();
        if (collapsed.Length <= MaxGeneratedTitleLength)
        {
            return collapsed;
        }

        return string.Concat(collapsed.AsSpan(0, MaxGeneratedTitleLength - 3), "...");
    }

    private static string NormalizeTags(string? tags) =>
        string.IsNullOrWhiteSpace(tags) ? string.Empty : tags.Trim();

    private static bool TryGetHttpUrl(string text, out string normalizedUrl)
    {
        var trimmed = text.Trim();
        if (Uri.TryCreate(trimmed, UriKind.Absolute, out var uri) &&
            (string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) ||
             string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)))
        {
            normalizedUrl = trimmed;
            return true;
        }

        normalizedUrl = string.Empty;
        return false;
    }

    private static async Task<(string Sha256Prefix, long ByteSize)> HashFileCoreAsync(
        string sourceFullPath,
        string? destFullPath,
        CancellationToken ct)
    {
        using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        long totalBytes = 0;

        await using var sourceStream = new FileStream(
            sourceFullPath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read,
            bufferSize: 81920,
            useAsync: true);

        await using var destStream = destFullPath is null
            ? null
            : new FileStream(
                destFullPath,
                FileMode.CreateNew,
                FileAccess.Write,
                FileShare.None,
                bufferSize: 81920,
                useAsync: true);

        var buffer = new byte[81920];
        int bytesRead;
        while ((bytesRead = await sourceStream.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
        {
            hasher.AppendData(buffer.AsSpan(0, bytesRead));
            if (destStream is not null)
            {
                await destStream.WriteAsync(buffer.AsMemory(0, bytesRead), ct).ConfigureAwait(false);
            }

            totalBytes += bytesRead;
        }

        var prefix = Convert.ToHexString(hasher.GetHashAndReset())[..Sha256PrefixHexLength];
        return (prefix, totalBytes);
    }

    private static string ComputeSha256Prefix(byte[] bytes) =>
        Convert.ToHexString(SHA256.HashData(bytes))[..Sha256PrefixHexLength];

    private static string EnsureTrailingSeparator(string path) =>
        Path.TrimEndingDirectorySeparator(Path.GetFullPath(path)) + Path.DirectorySeparatorChar;
}
