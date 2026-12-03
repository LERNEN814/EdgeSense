using System.Data;
using EdgeSense.Core.Paths;
using Microsoft.Data.Sqlite;

namespace EdgeSense.Core.Storage;

/// <summary>
/// Manages the portable SQLite database at <see cref="EdgeSensePaths.IndexDbPath"/>
/// with WAL journaling and FTS5 full-text search schema.
/// </summary>
public sealed class EdgeSenseDb
{
    private readonly EdgeSensePaths _paths;
    private readonly string _connectionString;

    public EdgeSenseDb(EdgeSensePaths paths)
    {
        ArgumentNullException.ThrowIfNull(paths);
        _paths = paths;
        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = _paths.IndexDbPath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Pooling = false,
            DefaultTimeout = 5,
            ForeignKeys = true
        }.ToString();
    }

    public SqliteConnection CreateConnection()
    {
        var conn = new SqliteConnection(_connectionString);
        conn.StateChange += static (sender, args) =>
        {
            if (args.OriginalState != ConnectionState.Open &&
                args.CurrentState == ConnectionState.Open &&
                sender is SqliteConnection opened)
            {
                ExecuteNonQuery(opened, """
                    PRAGMA synchronous = NORMAL;
                    PRAGMA temp_store = MEMORY;
                    """);
            }
        };
        return conn;
    }

    public void Initialize()
    {
        _paths.EnsureCreated();

        using var conn = CreateConnection();
        conn.Open();

        ExecuteNonQuery(conn, "PRAGMA journal_mode = WAL;");

        using var tx = conn.BeginTransaction();
        var userVersion = GetUserVersion(conn, tx);

        ExecuteNonQuery(conn, """
            CREATE TABLE IF NOT EXISTS clipboard_items (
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

            CREATE INDEX IF NOT EXISTS idx_clipboard_items_pinned_updated
                ON clipboard_items (is_pinned DESC, updated_at_utc DESC, id DESC);

            CREATE INDEX IF NOT EXISTS idx_clipboard_items_hash
                ON clipboard_items (content_hash);

            CREATE TABLE IF NOT EXISTS vault_items (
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

            CREATE INDEX IF NOT EXISTS idx_vault_items_created
                ON vault_items (created_at_utc DESC, id DESC);

            CREATE VIRTUAL TABLE IF NOT EXISTS vault_fts USING fts5(
                title,
                text_content,
                tags,
                url,
                tokenize='unicode61'
            );
            """, tx);

        if (userVersion < 2)
        {
            ExecuteNonQuery(conn, """
                CREATE TABLE IF NOT EXISTS vault_embeddings (
                    vault_item_id INTEGER PRIMARY KEY REFERENCES vault_items(id) ON DELETE CASCADE,
                    model_id TEXT NOT NULL,
                    dim INTEGER NOT NULL,
                    vector_blob BLOB NOT NULL,
                    source_hash TEXT NOT NULL,
                    extracted_text TEXT NULL,
                    status INTEGER NOT NULL DEFAULT 0,
                    updated_at_utc TEXT NOT NULL
                );

                CREATE INDEX IF NOT EXISTS idx_vault_embeddings_status
                    ON vault_embeddings (status, updated_at_utc);

                PRAGMA user_version = 2;
                """, tx);
        }

        tx.Commit();
    }

    private static long GetUserVersion(SqliteConnection conn, SqliteTransaction transaction)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = transaction;
        cmd.CommandText = "PRAGMA user_version;";
        var result = cmd.ExecuteScalar();
        return result is long version ? version : Convert.ToInt64(result ?? 0L);
    }

    private static void ExecuteNonQuery(SqliteConnection conn, string sql, SqliteTransaction? transaction = null)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = transaction;
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }
}
