using System.Globalization;
using System.Text.Json;
using EdgeSense.Core.Storage;
using Microsoft.Data.Sqlite;

namespace EdgeSense.Core.Clipboard;

/// <summary>
/// Persists and queries clipboard history entries in SQLite (<c>clipboard_items</c>).
/// </summary>
public sealed class ClipboardRepository
{
    private const string SelectColumns = """
        id,
        kind,
        content_preview,
        text_content,
        image_relative_path,
        image_size_bytes,
        file_paths_json,
        is_pinned,
        content_hash,
        created_at_utc,
        updated_at_utc
        """;

    private readonly EdgeSenseDb _db;

    public ClipboardRepository(EdgeSenseDb db)
    {
        ArgumentNullException.ThrowIfNull(db);
        _db = db;
    }

    public async Task<ClipboardEntry> InsertAsync(ClipboardEntry entry, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(entry);

        await using var conn = _db.CreateConnection();
        await conn.OpenAsync(ct).ConfigureAwait(false);

        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO clipboard_items (
                kind,
                content_preview,
                text_content,
                image_relative_path,
                image_size_bytes,
                file_paths_json,
                is_pinned,
                content_hash,
                created_at_utc,
                updated_at_utc
            )
            VALUES (
                @kind,
                @contentPreview,
                @textContent,
                @imageRelativePath,
                @imageSizeBytes,
                @filePathsJson,
                @isPinned,
                @contentHash,
                @createdAtUtc,
                @updatedAtUtc
            );
            SELECT last_insert_rowid();
            """;

        cmd.Parameters.AddWithValue("@kind", (int)entry.Kind);
        cmd.Parameters.AddWithValue("@contentPreview", entry.ContentPreview);
        cmd.Parameters.AddWithValue("@textContent", (object?)entry.TextContent ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@imageRelativePath", (object?)entry.ImageRelativePath ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@imageSizeBytes", entry.ImageSizeBytes);
        cmd.Parameters.AddWithValue("@filePathsJson", JsonSerializer.Serialize(entry.FilePaths));
        cmd.Parameters.AddWithValue("@isPinned", entry.IsPinned ? 1 : 0);
        cmd.Parameters.AddWithValue("@contentHash", entry.ContentHash);
        cmd.Parameters.AddWithValue("@createdAtUtc", entry.CreatedAtUtc.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture));
        cmd.Parameters.AddWithValue("@updatedAtUtc", entry.UpdatedAtUtc.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture));

        var scalar = await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false);
        var id = Convert.ToInt64(scalar, CultureInfo.InvariantCulture);
        return entry with { Id = id };
    }

    public async Task<ClipboardEntry?> GetByIdAsync(long id, CancellationToken ct = default)
    {
        await using var conn = _db.CreateConnection();
        await conn.OpenAsync(ct).ConfigureAwait(false);
        return await ReadByIdAsync(conn, id, ct).ConfigureAwait(false);
    }

    public async Task<ClipboardEntry?> GetLatestCapturedAsync(CancellationToken ct = default)
    {
        await using var conn = _db.CreateConnection();
        await conn.OpenAsync(ct).ConfigureAwait(false);

        await using var cmd = conn.CreateCommand();
        cmd.CommandText = $"""
            SELECT {SelectColumns}
            FROM clipboard_items
            ORDER BY id DESC
            LIMIT 1;
            """;

        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        return await reader.ReadAsync(ct).ConfigureAwait(false)
            ? MapEntry(reader)
            : null;
    }

    public async Task<ClipboardEntry?> UpdateTextAsync(
        long id,
        string textContent,
        string contentPreview,
        string contentHash,
        DateTimeOffset updatedAtUtc,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(textContent);
        ArgumentNullException.ThrowIfNull(contentPreview);
        ArgumentException.ThrowIfNullOrWhiteSpace(contentHash);

        await using var conn = _db.CreateConnection();
        await conn.OpenAsync(ct).ConfigureAwait(false);

        var existing = await ReadByIdAsync(conn, id, ct).ConfigureAwait(false);
        if (existing is null)
        {
            return null;
        }

        if (existing.Kind != ClipboardKind.Text)
        {
            throw new InvalidOperationException($"Clipboard entry {id} is {existing.Kind} and cannot be text-edited.");
        }

        var normalizedUpdated = updatedAtUtc.ToUniversalTime();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            UPDATE clipboard_items
            SET text_content = @textContent,
                content_preview = @contentPreview,
                content_hash = @contentHash,
                updated_at_utc = @updatedAtUtc
            WHERE id = @id;
            """;
        cmd.Parameters.AddWithValue("@textContent", textContent);
        cmd.Parameters.AddWithValue("@contentPreview", contentPreview);
        cmd.Parameters.AddWithValue("@contentHash", contentHash);
        cmd.Parameters.AddWithValue("@updatedAtUtc", normalizedUpdated.ToString("O", CultureInfo.InvariantCulture));
        cmd.Parameters.AddWithValue("@id", id);

        await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        return existing with
        {
            TextContent = textContent,
            ContentPreview = contentPreview,
            ContentHash = contentHash,
            UpdatedAtUtc = normalizedUpdated
        };
    }

    public async Task SetPinnedAsync(long id, bool pinned, CancellationToken ct = default)
    {
        await using var conn = _db.CreateConnection();
        await conn.OpenAsync(ct).ConfigureAwait(false);

        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            UPDATE clipboard_items
            SET is_pinned = @isPinned
            WHERE id = @id;
            """;
        cmd.Parameters.AddWithValue("@isPinned", pinned ? 1 : 0);
        cmd.Parameters.AddWithValue("@id", id);
        await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    public async Task<string?> DeleteAsync(long id, CancellationToken ct = default)
    {
        await using var conn = _db.CreateConnection();
        await conn.OpenAsync(ct).ConfigureAwait(false);
        await using var tx = (SqliteTransaction)await conn.BeginTransactionAsync(ct).ConfigureAwait(false);

        string? imageRelativePath = null;
        await using (var selectCmd = conn.CreateCommand())
        {
            selectCmd.Transaction = tx;
            selectCmd.CommandText = "SELECT image_relative_path FROM clipboard_items WHERE id = @id LIMIT 1;";
            selectCmd.Parameters.AddWithValue("@id", id);
            var scalar = await selectCmd.ExecuteScalarAsync(ct).ConfigureAwait(false);
            if (scalar is string path && !string.IsNullOrWhiteSpace(path))
            {
                imageRelativePath = path;
            }
        }

        await using (var deleteCmd = conn.CreateCommand())
        {
            deleteCmd.Transaction = tx;
            deleteCmd.CommandText = "DELETE FROM clipboard_items WHERE id = @id;";
            deleteCmd.Parameters.AddWithValue("@id", id);
            await deleteCmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }

        await tx.CommitAsync(ct).ConfigureAwait(false);
        return imageRelativePath;
    }

    public async Task<IReadOnlyList<ClipboardEntry>> ListAsync(string? query = null, CancellationToken ct = default)
    {
        await using var conn = _db.CreateConnection();
        await conn.OpenAsync(ct).ConfigureAwait(false);

        await using var cmd = conn.CreateCommand();
        cmd.CommandText = $"""
            SELECT {SelectColumns}
            FROM clipboard_items
            ORDER BY is_pinned DESC, updated_at_utc DESC, id DESC;
            """;

        var entries = new List<ClipboardEntry>();
        var trimmedQuery = string.IsNullOrWhiteSpace(query) ? null : query.Trim();

        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            var entry = MapEntry(reader);
            if (trimmedQuery is null || MatchesQuery(entry, trimmedQuery))
            {
                entries.Add(entry);
            }
        }

        return entries;
    }

    /// <summary>
    /// Enforces unpinned item count and unpinned image byte quotas in FIFO order,
    /// returning relative paths of any evicted image files to delete from disk.
    /// </summary>
    public async Task<IReadOnlyList<string>> EvictExcessUnpinnedAsync(
        int maxUnpinnedItems,
        long maxUnpinnedImageBytes,
        CancellationToken ct = default)
    {
        var itemCap = Math.Max(0, maxUnpinnedItems);
        var byteCap = Math.Max(0L, maxUnpinnedImageBytes);
        var evictedImagePaths = new List<string>();

        await using var conn = _db.CreateConnection();
        await conn.OpenAsync(ct).ConfigureAwait(false);
        await using var tx = (SqliteTransaction)await conn.BeginTransactionAsync(ct).ConfigureAwait(false);

        var idsToDelete = new List<long>();

        var unpinnedCount = await CountUnpinnedAsync(conn, tx, ct).ConfigureAwait(false);
        var excessCount = unpinnedCount - itemCap;
        if (excessCount > 0)
        {
            await using var excessCmd = conn.CreateCommand();
            excessCmd.Transaction = tx;
            excessCmd.CommandText = """
                SELECT id, image_relative_path
                FROM clipboard_items
                WHERE is_pinned = 0
                ORDER BY updated_at_utc ASC, id ASC
                LIMIT @excess;
                """;
            excessCmd.Parameters.AddWithValue("@excess", excessCount);

            await using var reader = await excessCmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                idsToDelete.Add(reader.GetInt64(0));
                if (!reader.IsDBNull(1))
                {
                    var relPath = reader.GetString(1);
                    if (!string.IsNullOrWhiteSpace(relPath))
                    {
                        evictedImagePaths.Add(relPath);
                    }
                }
            }
        }

        await DeleteByIdsAsync(conn, tx, idsToDelete, ct).ConfigureAwait(false);
        idsToDelete.Clear();

        var unpinnedImages = new List<(long Id, string? RelativePath, long SizeBytes)>();
        long totalImageBytes = 0;

        await using (var imgCmd = conn.CreateCommand())
        {
            imgCmd.Transaction = tx;
            imgCmd.CommandText = """
                SELECT id, image_relative_path, image_size_bytes
                FROM clipboard_items
                WHERE is_pinned = 0 AND image_size_bytes > 0
                ORDER BY updated_at_utc ASC, id ASC;
                """;

            await using var reader = await imgCmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                var id = reader.GetInt64(0);
                var relPath = reader.IsDBNull(1) ? null : reader.GetString(1);
                var size = reader.GetInt64(2);
                totalImageBytes += size;
                unpinnedImages.Add((id, relPath, size));
            }
        }

        foreach (var img in unpinnedImages)
        {
            if (totalImageBytes <= byteCap)
            {
                break;
            }

            idsToDelete.Add(img.Id);
            totalImageBytes -= img.SizeBytes;
            if (!string.IsNullOrWhiteSpace(img.RelativePath))
            {
                evictedImagePaths.Add(img.RelativePath);
            }
        }

        await DeleteByIdsAsync(conn, tx, idsToDelete, ct).ConfigureAwait(false);
        await tx.CommitAsync(ct).ConfigureAwait(false);

        return evictedImagePaths;
    }

    private static async Task<ClipboardEntry?> ReadByIdAsync(SqliteConnection conn, long id, CancellationToken ct)
    {
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = $"""
            SELECT {SelectColumns}
            FROM clipboard_items
            WHERE id = @id
            LIMIT 1;
            """;
        cmd.Parameters.AddWithValue("@id", id);

        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        return await reader.ReadAsync(ct).ConfigureAwait(false)
            ? MapEntry(reader)
            : null;
    }

    private static async Task<int> CountUnpinnedAsync(SqliteConnection conn, SqliteTransaction tx, CancellationToken ct)
    {
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "SELECT COUNT(*) FROM clipboard_items WHERE is_pinned = 0;";
        var scalar = await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false);
        return Convert.ToInt32(scalar, CultureInfo.InvariantCulture);
    }

    private static async Task DeleteByIdsAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        IReadOnlyList<long> ids,
        CancellationToken ct)
    {
        if (ids.Count == 0)
        {
            return;
        }

        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "DELETE FROM clipboard_items WHERE id = @id;";
        var idParam = cmd.Parameters.Add("@id", SqliteType.Integer);

        foreach (var id in ids)
        {
            idParam.Value = id;
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
    }

    private static bool MatchesQuery(ClipboardEntry entry, string query)
    {
        if (entry.ContentPreview.Contains(query, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (entry.TextContent is not null &&
            entry.TextContent.Contains(query, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        foreach (var filePath in entry.FilePaths)
        {
            if (filePath.Contains(query, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static ClipboardEntry MapEntry(SqliteDataReader reader)
    {
        var id = reader.GetInt64(0);
        var kind = (ClipboardKind)reader.GetInt32(1);
        var preview = reader.GetString(2);
        var textContent = reader.IsDBNull(3) ? null : reader.GetString(3);
        var imageRelativePath = reader.IsDBNull(4) ? null : reader.GetString(4);
        var imageSizeBytes = reader.GetInt64(5);
        var filePathsJson = reader.GetString(6);
        var isPinned = reader.GetInt32(7) != 0;
        var contentHash = reader.GetString(8);
        var createdAtUtc = DateTimeOffset.Parse(reader.GetString(9), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);
        var updatedAtUtc = DateTimeOffset.Parse(reader.GetString(10), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);

        var filePaths = JsonSerializer.Deserialize<string[]>(filePathsJson) ?? Array.Empty<string>();

        return new ClipboardEntry(
            id,
            kind,
            preview,
            textContent,
            imageRelativePath,
            imageSizeBytes,
            filePaths,
            isPinned,
            contentHash,
            createdAtUtc,
            updatedAtUtc);
    }
}
