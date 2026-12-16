using EraLoc.Core.Models;
using Microsoft.Data.Sqlite;

namespace EraLoc.Store;

public sealed partial class SqliteStore : IDisposable
{
    private readonly SqliteConnection _conn;

    public SqliteStore(string dbPath)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(dbPath))!);
        _conn = new SqliteConnection($"Data Source={dbPath}");
        _conn.Open();
        InitializeSchema();
    }

    private void InitializeSchema()
    {
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = """
            PRAGMA journal_mode=WAL;
            PRAGMA synchronous=NORMAL;
            PRAGMA busy_timeout=10000;
            PRAGMA temp_store=MEMORY;
            PRAGMA cache_size=-32768;
            PRAGMA mmap_size=268435456;

            CREATE TABLE IF NOT EXISTS functions (
                func_name   TEXT PRIMARY KEY,
                rel_file    TEXT NOT NULL,
                reachable   INTEGER NOT NULL,
                tier        INTEGER NOT NULL,
                line_count  INTEGER NOT NULL
            );

            CREATE TABLE IF NOT EXISTS texts (
                text_hash       TEXT PRIMARY KEY,
                original        TEXT NOT NULL,
                translation     TEXT NOT NULL DEFAULT '',
                tier            INTEGER NOT NULL,
                stage           INTEGER NOT NULL DEFAULT 0,
                char_len        INTEGER NOT NULL,
                placeholder_sig TEXT NOT NULL DEFAULT '',
                updated_utc     TEXT NOT NULL DEFAULT ''
            );

            CREATE TABLE IF NOT EXISTS occurrences (
                id           INTEGER PRIMARY KEY AUTOINCREMENT,
                text_hash    TEXT NOT NULL,
                rel_file     TEXT NOT NULL,
                func_name    TEXT NOT NULL,
                line_no      INTEGER NOT NULL,
                span_start   INTEGER NOT NULL,
                span_end     INTEGER NOT NULL,
                command_kind TEXT NOT NULL,
                branch_path  TEXT NOT NULL DEFAULT '[]',
                csv_field    TEXT,
                block_label  TEXT,
                FOREIGN KEY(text_hash) REFERENCES texts(text_hash)
            );

            CREATE TABLE IF NOT EXISTS glossary (
                table_name  TEXT NOT NULL,
                original    TEXT NOT NULL,
                translation TEXT NOT NULL,
                verified    INTEGER NOT NULL DEFAULT 0,
                PRIMARY KEY(table_name, original)
            );

            CREATE INDEX IF NOT EXISTS idx_occ_func ON occurrences(func_name);
            CREATE INDEX IF NOT EXISTS idx_occ_file ON occurrences(rel_file);
            CREATE INDEX IF NOT EXISTS idx_occ_hash ON occurrences(text_hash, rel_file, line_no);
            CREATE INDEX IF NOT EXISTS idx_texts_tier_stage ON texts(tier, stage);

            CREATE TABLE IF NOT EXISTS ir_batches (
                batch_id     TEXT PRIMARY KEY,
                tier         INTEGER NOT NULL,
                status       TEXT NOT NULL DEFAULT 'leased',
                leased_at    TEXT NOT NULL,
                leased_until TEXT NOT NULL,
                committed_at TEXT
            );

            CREATE TABLE IF NOT EXISTS ir_batch_items (
                batch_id     TEXT NOT NULL,
                short_id     TEXT NOT NULL,
                text_hash    TEXT NOT NULL,
                original     TEXT NOT NULL,
                command_kind TEXT NOT NULL,
                rel_file     TEXT NOT NULL,
                func_name    TEXT NOT NULL,
                PRIMARY KEY (batch_id, short_id),
                UNIQUE (batch_id, text_hash)
            );

            CREATE INDEX IF NOT EXISTS idx_ir_batches_status ON ir_batches(status, leased_until);
            CREATE INDEX IF NOT EXISTS idx_ir_batch_items_hash ON ir_batch_items(text_hash);

            CREATE TABLE IF NOT EXISTS symbol_linkage_sites (
                id             INTEGER PRIMARY KEY AUTOINCREMENT,
                rel_file       TEXT NOT NULL,
                line_no        INTEGER NOT NULL,
                kind           INTEGER NOT NULL,
                target_key     TEXT NOT NULL,
                original_text  TEXT,
                allow_unquoted INTEGER NOT NULL DEFAULT 0
            );

            CREATE INDEX IF NOT EXISTS idx_sls_file ON symbol_linkage_sites(rel_file, line_no);

            CREATE TABLE IF NOT EXISTS baseline_diagnostics (
                id       INTEGER PRIMARY KEY AUTOINCREMENT,
                level    INTEGER NOT NULL,
                rel_file TEXT NOT NULL,
                line_no  INTEGER NOT NULL,
                message  TEXT NOT NULL
            );

            CREATE INDEX IF NOT EXISTS idx_bd_file ON baseline_diagnostics(rel_file, line_no);

            CREATE TABLE IF NOT EXISTS meta (
                key   TEXT PRIMARY KEY,
                value TEXT NOT NULL
            );
            """;
        cmd.ExecuteNonQuery();
    }

    public void Dispose() => _conn.Dispose();
}
