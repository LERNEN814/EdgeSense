using System.Globalization;
using System.Runtime.InteropServices;
using EdgeSense.Core.Storage;
using Microsoft.Data.Sqlite;

namespace EdgeSense.Core.Semantic;

public sealed record VectorEntry(
    long VaultItemId,
    string ModelId,
    float[] Vector,
    string SourceHash);

public sealed record EmbeddingIndexStats(
    int TotalVaultItems,
    int IndexedItems,
    int FailedItems,
    int PendingItems);

/// <summary>
/// Persists 512-dimensional embedding blobs in SQLite <c>vault_embeddings</c>,
/// enriches <c>vault_fts</c> for document/image items without mutating <c>vault_items</c>,
/// and maintains a cascade-aware in-memory vector cache.
/// </summary>
public sealed class VaultEmbeddingStore
{
    private readonly EdgeSenseDb _db;
    private readonly object _cacheLock = new();
    private CachedVectors? _cache;

    public VaultEmbeddingStore(EdgeSenseDb db)
    {
        ArgumentNullException.ThrowIfNull(db);
        _db = db;
    }

    public async Task UpsertEmbeddingAsync(
        long vaultItemId,
        string modelId,
        float[] vector,
        string sourceHash,
        string? extractedText,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(modelId);
        ArgumentNullException.ThrowIfNull(vector);
        ArgumentException.ThrowIfNullOrWhiteSpace(sourceHash);

        if (vector.Length != EmbeddingModelManager.EmbeddingDimension)
        {
            throw new ArgumentException(
                $"Embedding vector length {vector.Length} must equal {EmbeddingModelManager.EmbeddingDimension}.",
                nameof(vector));
        }

        var blob = MemoryMarshal.Cast<float, byte>(vector.AsSpan()).ToArray();
        var updatedAtUtc = DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture);

        await using var conn = _db.CreateConnection();
        await conn.OpenAsync(ct).ConfigureAwait(false);
        await using var tx = (SqliteTransaction)await conn.BeginTransactionAsync(ct).ConfigureAwait(false);

        await using (var upsertCmd = conn.CreateCommand())
        {
            upsertCmd.Transaction = tx;
            upsertCmd.CommandText = """
                INSERT INTO vault_embeddings (
                    vault_item_id,
                    model_id,
                    dim,
                    vector_blob,
                    source_hash,
                    extracted_text,
                    status,
                    updated_at_utc
                )
                VALUES (
                    @id,
                    @modelId,
                    @dim,
                    @blob,
                    @sourceHash,
                    @extractedText,
                    0,
                    @updatedAtUtc
                )
                ON CONFLICT(vault_item_id) DO UPDATE SET
                    model_id = excluded.model_id,
                    dim = excluded.dim,
                    vector_blob = excluded.vector_blob,
                    source_hash = excluded.source_hash,
                    extracted_text = excluded.extracted_text,
                    status = 0,
                    updated_at_utc = excluded.updated_at_utc;
                """;
            upsertCmd.Parameters.AddWithValue("@id", vaultItemId);
            upsertCmd.Parameters.AddWithValue("@modelId", modelId);
            upsertCmd.Parameters.AddWithValue("@dim", vector.Length);
            upsertCmd.Parameters.AddWithValue("@blob", blob);
            upsertCmd.Parameters.AddWithValue("@sourceHash", sourceHash);
            upsertCmd.Parameters.AddWithValue("@extractedText", (object?)extractedText ?? DBNull.Value);
            upsertCmd.Parameters.AddWithValue("@updatedAtUtc", updatedAtUtc);
            await upsertCmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }

        if (!string.IsNullOrWhiteSpace(extractedText))
        {
            string? title = null;
            string? existingTextContent = null;
            string? tags = null;
            string? url = null;
            var foundItem = false;

            await using (var selectItemCmd = conn.CreateCommand())
            {
                selectItemCmd.Transaction = tx;
                selectItemCmd.CommandText = """
                    SELECT title, text_content, tags, url
                    FROM vault_items
                    WHERE id = @id
                    LIMIT 1;
                    """;
                selectItemCmd.Parameters.AddWithValue("@id", vaultItemId);

                await using var reader = await selectItemCmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
                if (await reader.ReadAsync(ct).ConfigureAwait(false))
                {
                    foundItem = true;
                    title = reader.GetString(0);
                    existingTextContent = reader.IsDBNull(1) ? null : reader.GetString(1);
                    tags = reader.GetString(2);
                    url = reader.IsDBNull(3) ? null : reader.GetString(3);
                }
            }

            if (foundItem && string.IsNullOrWhiteSpace(existingTextContent))
            {
                await using (var deleteFtsCmd = conn.CreateCommand())
                {
                    deleteFtsCmd.Transaction = tx;
                    deleteFtsCmd.CommandText = "DELETE FROM vault_fts WHERE rowid = @id;";
                    deleteFtsCmd.Parameters.AddWithValue("@id", vaultItemId);
                    await deleteFtsCmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
                }

                await using (var insertFtsCmd = conn.CreateCommand())
                {
                    insertFtsCmd.Transaction = tx;
                    insertFtsCmd.CommandText = """
                        INSERT INTO vault_fts (rowid, title, text_content, tags, url)
                        VALUES (@id, @title, @textContent, @tags, @url);
                        """;
                    insertFtsCmd.Parameters.AddWithValue("@id", vaultItemId);
                    insertFtsCmd.Parameters.AddWithValue("@title", title ?? string.Empty);
                    insertFtsCmd.Parameters.AddWithValue("@textContent", extractedText);
                    insertFtsCmd.Parameters.AddWithValue("@tags", tags ?? string.Empty);
                    insertFtsCmd.Parameters.AddWithValue("@url", url ?? string.Empty);
                    await insertFtsCmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
                }
            }
        }

        await tx.CommitAsync(ct).ConfigureAwait(false);
        InvalidateCache();
    }

    public async Task MarkFailedAsync(
        long vaultItemId,
        string modelId,
        string sourceHash,
        string? extractedText,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(modelId);
        ArgumentException.ThrowIfNullOrWhiteSpace(sourceHash);

        var updatedAtUtc = DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture);

        await using var conn = _db.CreateConnection();
        await conn.OpenAsync(ct).ConfigureAwait(false);

        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO vault_embeddings (
                vault_item_id,
                model_id,
                dim,
                vector_blob,
                source_hash,
                extracted_text,
                status,
                updated_at_utc
            )
            VALUES (
                @id,
                @modelId,
                0,
                @blob,
                @sourceHash,
                @extractedText,
                1,
                @updatedAtUtc
            )
            ON CONFLICT(vault_item_id) DO UPDATE SET
                model_id = excluded.model_id,
                dim = 0,
                vector_blob = excluded.vector_blob,
                source_hash = excluded.source_hash,
                extracted_text = excluded.extracted_text,
                status = 1,
                updated_at_utc = excluded.updated_at_utc;
            """;
        cmd.Parameters.AddWithValue("@id", vaultItemId);
        cmd.Parameters.AddWithValue("@modelId", modelId);
        cmd.Parameters.AddWithValue("@blob", Array.Empty<byte>());
        cmd.Parameters.AddWithValue("@sourceHash", sourceHash);
        cmd.Parameters.AddWithValue("@extractedText", (object?)extractedText ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@updatedAtUtc", updatedAtUtc);
        await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);

        InvalidateCache();
    }

    public async Task InvalidateItemAsync(long vaultItemId, CancellationToken ct = default)
    {
        await using var conn = _db.CreateConnection();
        await conn.OpenAsync(ct).ConfigureAwait(false);

        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "DELETE FROM vault_embeddings WHERE vault_item_id = @id;";
        cmd.Parameters.AddWithValue("@id", vaultItemId);
        await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);

        InvalidateCache();
    }

    public async Task ClearAllEmbeddingsAsync(CancellationToken ct = default)
    {
        await using var conn = _db.CreateConnection();
        await conn.OpenAsync(ct).ConfigureAwait(false);

        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "DELETE FROM vault_embeddings;";
        await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);

        InvalidateCache();
    }

    public async Task<IReadOnlyList<long>> GetPendingVaultItemIdsAsync(string modelId, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(modelId);

        await using var conn = _db.CreateConnection();
        await conn.OpenAsync(ct).ConfigureAwait(false);

        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT v.id
            FROM vault_items v
            WHERE NOT EXISTS (
                SELECT 1
                FROM vault_embeddings e
                WHERE e.vault_item_id = v.id
                  AND e.model_id = @modelId
                  AND e.status IN (0, 1)
            )
            ORDER BY v.created_at_utc DESC, v.id DESC;
            """;
        cmd.Parameters.AddWithValue("@modelId", modelId);

        var ids = new List<long>();
        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            ids.Add(reader.GetInt64(0));
        }

        return ids;
    }

    public async Task<string?> TryGetSourceHashAsync(long vaultItemId, string modelId, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(modelId);

        await using var conn = _db.CreateConnection();
        await conn.OpenAsync(ct).ConfigureAwait(false);

        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT source_hash
            FROM vault_embeddings
            WHERE vault_item_id = @id
              AND model_id = @modelId
              AND status = 0
            LIMIT 1;
            """;
        cmd.Parameters.AddWithValue("@id", vaultItemId);
        cmd.Parameters.AddWithValue("@modelId", modelId);

        var scalar = await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false);
        return scalar as string;
    }

    public async Task<IReadOnlyList<VectorEntry>> LoadAllIndexedVectorsAsync(
        string modelId,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(modelId);

        await using var conn = _db.CreateConnection();
        await conn.OpenAsync(ct).ConfigureAwait(false);

        var fingerprint = await ReadFingerprintAsync(conn, modelId, ct).ConfigureAwait(false);
        lock (_cacheLock)
        {
            if (_cache is not null &&
                string.Equals(_cache.ModelId, modelId, StringComparison.Ordinal) &&
                _cache.Fingerprint == fingerprint)
            {
                return _cache.Entries;
            }
        }

        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT vault_item_id, model_id, dim, vector_blob, source_hash
            FROM vault_embeddings
            WHERE model_id = @modelId
              AND status = 0
            ORDER BY vault_item_id ASC;
            """;
        cmd.Parameters.AddWithValue("@modelId", modelId);

        var entries = new List<VectorEntry>();
        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            var itemId = reader.GetInt64(0);
            var rowModelId = reader.GetString(1);
            var dim = reader.GetInt32(2);
            var blob = (byte[])reader[3];
            var sourceHash = reader.GetString(4);

            if (dim <= 0 || (long)blob.Length != (long)dim * sizeof(float))
            {
                continue;
            }

            var vector = new float[dim];
            MemoryMarshal.Cast<byte, float>(blob.AsSpan()).CopyTo(vector);
            entries.Add(new VectorEntry(itemId, rowModelId, vector, sourceHash));
        }

        var snapshot = entries.AsReadOnly();
        lock (_cacheLock)
        {
            _cache = new CachedVectors(modelId, fingerprint, snapshot);
        }

        return snapshot;
    }

    public async Task<EmbeddingIndexStats> GetStatsAsync(string modelId, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(modelId);

        await using var conn = _db.CreateConnection();
        await conn.OpenAsync(ct).ConfigureAwait(false);

        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT
                (SELECT COUNT(*) FROM vault_items) AS total_items,
                (SELECT COUNT(*) FROM vault_embeddings WHERE model_id = @modelId AND status = 0) AS indexed_items,
                (SELECT COUNT(*) FROM vault_embeddings WHERE model_id = @modelId AND status = 1) AS failed_items,
                (SELECT COUNT(*) FROM vault_items v WHERE NOT EXISTS (
                    SELECT 1 FROM vault_embeddings e
                    WHERE e.vault_item_id = v.id AND e.model_id = @modelId AND e.status IN (0, 1)
                )) AS pending_items;
            """;
        cmd.Parameters.AddWithValue("@modelId", modelId);

        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        await reader.ReadAsync(ct).ConfigureAwait(false);

        return new EmbeddingIndexStats(
            TotalVaultItems: reader.GetInt32(0),
            IndexedItems: reader.GetInt32(1),
            FailedItems: reader.GetInt32(2),
            PendingItems: reader.GetInt32(3));
    }

    private void InvalidateCache()
    {
        lock (_cacheLock)
        {
            _cache = null;
        }
    }

    private static async Task<CacheFingerprint> ReadFingerprintAsync(
        SqliteConnection conn,
        string modelId,
        CancellationToken ct)
    {
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT
                COUNT(*),
                COALESCE(SUM(vault_item_id), 0),
                COALESCE(MAX(vault_item_id), 0),
                COALESCE(MAX(updated_at_utc), '')
            FROM vault_embeddings
            WHERE model_id = @modelId
              AND status = 0;
            """;
        cmd.Parameters.AddWithValue("@modelId", modelId);

        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        await reader.ReadAsync(ct).ConfigureAwait(false);

        return new CacheFingerprint(
            Count: reader.GetInt64(0),
            SumIds: reader.GetInt64(1),
            MaxId: reader.GetInt64(2),
            MaxUpdatedAtUtc: reader.GetString(3));
    }

    private readonly record struct CacheFingerprint(long Count, long SumIds, long MaxId, string MaxUpdatedAtUtc);

    private sealed record CachedVectors(
        string ModelId,
        CacheFingerprint Fingerprint,
        IReadOnlyList<VectorEntry> Entries);
}
