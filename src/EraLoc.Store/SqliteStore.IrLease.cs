using System.Text.Json;
using EraLoc.Core.Models;
using EraLoc.Core.Text;
using EraLoc.Core.Validation;
using Microsoft.Data.Sqlite;

namespace EraLoc.Store;

public sealed partial class SqliteStore
{
    public AgentWorkChunk? GetNextWorkChunk(
        TranslationTier tier,
        int maxChars = AgentTranslationDefaults.DefaultMaxChunkChars,
        int maxEntries = AgentTranslationDefaults.DefaultMaxChunkEntries,
        bool? csvOnly = null,
        IReadOnlySet<string>? excludeHashes = null,
        string? filePrefix = null)
    {
        return ReadNextWorkChunkInternal(tier, maxChars, maxEntries, csvOnly, excludeHashes, filePrefix, excludeActiveLeases: false, nowUtc: null);
    }

    private AgentWorkChunk? ReadNextWorkChunkInternal(
        TranslationTier tier,
        int maxChars,
        int maxEntries,
        bool? csvOnly,
        IReadOnlySet<string>? excludeHashes,
        string? filePrefix,
        bool excludeActiveLeases,
        string? nowUtc)
    {
        string csvFilter = csvOnly switch
        {
            true => "AND o.command_kind = 'CSV'",
            false => "AND o.command_kind != 'CSV'",
            null => ""
        };
        string fileFilter = string.IsNullOrWhiteSpace(filePrefix)
            ? ""
            : "AND o.rel_file LIKE $filePrefix ESCAPE '\\'";
        string leaseFilter = excludeActiveLeases
            ? """
              AND NOT EXISTS (
                  SELECT 1 FROM ir_batch_items bi
                  JOIN ir_batches b ON b.batch_id = bi.batch_id
                  WHERE bi.text_hash = t.text_hash
                    AND b.status = 'leased'
                    AND b.leased_until >= $nowUtc
              )
              """
            : "";

        int fetchLimit = excludeHashes is { Count: > 0 }
            ? maxEntries + excludeHashes.Count
            : maxEntries;

        using var cmd = _conn.CreateCommand();
        cmd.CommandText = $"""
            SELECT t.text_hash, t.original, o.rel_file, o.func_name, o.branch_path, o.csv_field, o.command_kind, o.block_label
            FROM texts t
            JOIN occurrences o ON o.text_hash = t.text_hash
            WHERE t.stage = 0 AND t.tier = $tier {csvFilter} {fileFilter} {leaseFilter}
            GROUP BY t.text_hash
            ORDER BY o.rel_file, o.func_name, o.line_no
            LIMIT $limit;
            """;
        cmd.Parameters.AddWithValue("$tier", (int)tier);
        cmd.Parameters.AddWithValue("$limit", fetchLimit);
        if (!string.IsNullOrWhiteSpace(filePrefix))
        {
            string normalized = filePrefix.Replace('\\', '/')
                .Replace("\\", "\\\\")
                .Replace("%", "\\%")
                .Replace("_", "\\_");
            cmd.Parameters.AddWithValue("$filePrefix", normalized + "%");
        }
        if (excludeActiveLeases)
            cmd.Parameters.AddWithValue("$nowUtc", nowUtc!);

        var items = new List<AgentWorkItem>();
        int totalChars = 0;
        string? firstFunc = null;
        string? firstFile = null;
        string? firstBlock = null;
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            string hash = reader.GetString(0);
            if (excludeHashes is not null && excludeHashes.Contains(hash)) continue;

            string orig = reader.GetString(1);
            string relFile = reader.GetString(2);
            string funcName = reader.GetString(3);
            string commandKind = reader.GetString(6);

            if (items.Count >= maxEntries) break;
            if (items.Count > 0 && totalChars + orig.Length > maxChars) break;
            firstFunc ??= funcName;
            firstFile ??= relFile;
            string? blockLabel = reader.IsDBNull(7) ? null : reader.GetString(7);
            firstBlock ??= blockLabel;

            var branch = JsonSerializer.Deserialize<string[]>(reader.GetString(4)) ?? [];
            string? csvField = reader.IsDBNull(5) ? null : reader.GetString(5);

            items.Add(new AgentWorkItem(
                Hash: hash,
                Original: orig,
                BranchPath: branch,
                CsvField: csvField,
                CommandKind: commandKind,
                RelFile: relFile,
                FuncName: funcName,
                BlockLabel: blockLabel
            ));
            totalChars += orig.Length;
        }

        if (items.Count == 0) return null;

        var hints = MatchGlossaryHints(items);

        return new AgentWorkChunk(
            ChunkId: $"{tier}_{Guid.NewGuid():N}"[..16],
            FuncName: firstFunc!,
            RelFile: firstFile!,
            Tier: tier,
            BlockLabel: firstBlock,
            EstimatedTokens: (int)(totalChars * 1.1),
            Items: items,
            GlossaryHints: hints
        );
    }

    public (string BatchId, AgentWorkChunk Chunk, IReadOnlyList<IrBatchItem> Items)? LeaseNextIrBatch(
        TranslationTier tier,
        int maxChars,
        int maxEntries,
        bool? csvOnly,
        string? filePrefix,
        int leaseSeconds,
        Func<AgentWorkChunk, string, IReadOnlyList<IrBatchItem>> itemMapper,
        IReadOnlySet<string>? excludeHashes = null)
    {
        if (leaseSeconds <= 0) leaseSeconds = 600;

        using var beginCmd = _conn.CreateCommand();
        beginCmd.CommandText = "BEGIN IMMEDIATE;";
        beginCmd.ExecuteNonQuery();

        try
        {
            var now = DateTime.UtcNow;
            string nowIso = now.ToString("O");
            string untilIso = now.AddSeconds(leaseSeconds).ToString("O");

            using (var expCmd = _conn.CreateCommand())
            {
                expCmd.CommandText = "UPDATE ir_batches SET status = 'released' WHERE status = 'leased' AND leased_until < $now;";
                expCmd.Parameters.AddWithValue("$now", nowIso);
                expCmd.ExecuteNonQuery();
            }

            var chunk = ReadNextWorkChunkInternal(
                tier, maxChars, maxEntries, csvOnly, excludeHashes, filePrefix, excludeActiveLeases: true, nowUtc: nowIso);

            if (chunk is null)
            {
                using var commitEmpty = _conn.CreateCommand();
                commitEmpty.CommandText = "COMMIT;";
                commitEmpty.ExecuteNonQuery();
                return null;
            }

            string batchId = $"b_{Guid.NewGuid():N}"[..16];
            var mappedItems = itemMapper(chunk, batchId);

            using (var insBatch = _conn.CreateCommand())
            {
                insBatch.CommandText = """
                    INSERT INTO ir_batches(batch_id, tier, status, leased_at, leased_until)
                    VALUES ($bid, $tier, 'leased', $la, $lu);
                    """;
                insBatch.Parameters.AddWithValue("$bid", batchId);
                insBatch.Parameters.AddWithValue("$tier", (int)tier);
                insBatch.Parameters.AddWithValue("$la", nowIso);
                insBatch.Parameters.AddWithValue("$lu", untilIso);
                insBatch.ExecuteNonQuery();
            }

            using (var insItem = _conn.CreateCommand())
            {
                insItem.CommandText = """
                    INSERT INTO ir_batch_items(batch_id, short_id, text_hash, original, command_kind, rel_file, func_name)
                    VALUES ($bid, $sid, $h, $orig, $ck, $rf, $fn);
                    """;
                var pBid = insItem.Parameters.Add("$bid", SqliteType.Text);
                var pSid = insItem.Parameters.Add("$sid", SqliteType.Text);
                var pH = insItem.Parameters.Add("$h", SqliteType.Text);
                var pOrig = insItem.Parameters.Add("$orig", SqliteType.Text);
                var pCk = insItem.Parameters.Add("$ck", SqliteType.Text);
                var pRf = insItem.Parameters.Add("$rf", SqliteType.Text);
                var pFn = insItem.Parameters.Add("$fn", SqliteType.Text);

                foreach (var item in mappedItems)
                {
                    pBid.Value = batchId;
                    pSid.Value = item.ShortId;
                    pH.Value = item.TextHash;
                    pOrig.Value = item.Original;
                    pCk.Value = item.CommandKind;
                    pRf.Value = item.RelFile;
                    pFn.Value = item.FuncName;
                    insItem.ExecuteNonQuery();
                }
            }

            using var commitCmd = _conn.CreateCommand();
            commitCmd.CommandText = "COMMIT;";
            commitCmd.ExecuteNonQuery();

            return (batchId, chunk, mappedItems);
        }
        catch
        {
            try
            {
                using var rbCmd = _conn.CreateCommand();
                rbCmd.CommandText = "ROLLBACK;";
                rbCmd.ExecuteNonQuery();
            }
            catch { }
            throw;
        }
    }

    public IrBatchRecord? GetIrBatch(string batchId)
    {
        if (string.IsNullOrWhiteSpace(batchId)) return null;

        string nowIso = DateTime.UtcNow.ToString("O");
        using (var expCmd = _conn.CreateCommand())
        {
            expCmd.CommandText = "UPDATE ir_batches SET status = 'released' WHERE batch_id = $bid AND status = 'leased' AND leased_until < $now;";
            expCmd.Parameters.AddWithValue("$bid", batchId);
            expCmd.Parameters.AddWithValue("$now", nowIso);
            expCmd.ExecuteNonQuery();
        }

        using var bCmd = _conn.CreateCommand();
        bCmd.CommandText = """
            SELECT tier, status, leased_at, leased_until, committed_at
            FROM ir_batches
            WHERE batch_id = $bid;
            """;
        bCmd.Parameters.AddWithValue("$bid", batchId);
        using var r = bCmd.ExecuteReader();
        if (!r.Read()) return null;

        var tier = (TranslationTier)r.GetInt32(0);
        string status = r.GetString(1);
        string leasedAt = r.GetString(2);
        string leasedUntil = r.GetString(3);
        string? committedAt = r.IsDBNull(4) ? null : r.GetString(4);
        r.Close();

        var items = new Dictionary<string, IrBatchItem>(StringComparer.OrdinalIgnoreCase);
        using var iCmd = _conn.CreateCommand();
        iCmd.CommandText = """
            SELECT short_id, text_hash, original, command_kind, rel_file, func_name
            FROM ir_batch_items
            WHERE batch_id = $bid
            ORDER BY rowid;
            """;
        iCmd.Parameters.AddWithValue("$bid", batchId);
        using var ir = iCmd.ExecuteReader();
        while (ir.Read())
        {
            var item = new IrBatchItem(
                ShortId: ir.GetString(0),
                TextHash: ir.GetString(1),
                Original: ir.GetString(2),
                CommandKind: ir.GetString(3),
                RelFile: ir.GetString(4),
                FuncName: ir.GetString(5));
            items[item.ShortId] = item;
        }

        return new IrBatchRecord(batchId, tier, status, leasedAt, leasedUntil, committedAt, items);
    }

    public void MarkBatchCommitted(string batchId)
    {
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = """
            UPDATE ir_batches
            SET status = 'committed', committed_at = $now
            WHERE batch_id = $bid;
            """;
        cmd.Parameters.AddWithValue("$bid", batchId);
        cmd.Parameters.AddWithValue("$now", DateTime.UtcNow.ToString("O"));
        cmd.ExecuteNonQuery();
    }

    public void RefreshBatchLease(string batchId, int leaseSeconds = 600)
    {
        if (leaseSeconds <= 0) leaseSeconds = 600;
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = """
            UPDATE ir_batches
            SET leased_until = $lu
            WHERE batch_id = $bid AND status = 'leased';
            """;
        cmd.Parameters.AddWithValue("$bid", batchId);
        cmd.Parameters.AddWithValue("$lu", DateTime.UtcNow.AddSeconds(leaseSeconds).ToString("O"));
        cmd.ExecuteNonQuery();
    }

    public bool ReleaseBatch(string batchId)
    {
        if (string.IsNullOrWhiteSpace(batchId))
            throw new ArgumentException("Missing required argument: batchId");
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = "UPDATE ir_batches SET status = 'released' WHERE batch_id = $bid AND status = 'leased';";
        cmd.Parameters.AddWithValue("$bid", batchId.Trim());
        return cmd.ExecuteNonQuery() > 0;
    }

    public IReadOnlyList<IrBatchSummary> ListIrBatches(string? status = "leased", int limit = 50)
    {
        if (limit <= 0) limit = 50;
        if (limit > 200) limit = 200;

        string nowIso = DateTime.UtcNow.ToString("O");
        using (var expCmd = _conn.CreateCommand())
        {
            expCmd.CommandText = "UPDATE ir_batches SET status = 'released' WHERE status = 'leased' AND leased_until < $now;";
            expCmd.Parameters.AddWithValue("$now", nowIso);
            expCmd.ExecuteNonQuery();
        }

        string normalizedStatus = string.IsNullOrWhiteSpace(status) ? "" : status.Trim().ToLowerInvariant();
        if (normalizedStatus is not ("" or "all" or "leased" or "committed" or "released"))
            throw new ArgumentException($"Invalid status '{status}'. Allowed values: leased, committed, released, all.");

        using var cmd = _conn.CreateCommand();
        string where = normalizedStatus is "" or "all" ? "" : "WHERE b.status = $status";
        if (where.Length > 0)
            cmd.Parameters.AddWithValue("$status", normalizedStatus);
        cmd.Parameters.AddWithValue("$limit", limit);

        cmd.CommandText = $"""
            SELECT b.batch_id, b.tier, b.status, b.leased_at, b.leased_until, b.committed_at,
                   (SELECT COUNT(*) FROM ir_batch_items bi WHERE bi.batch_id = b.batch_id) AS item_count,
                   (SELECT COUNT(*) FROM ir_batch_items bi JOIN texts t ON t.text_hash = bi.text_hash WHERE bi.batch_id = b.batch_id AND t.stage = 0) AS pending_count,
                   (SELECT bi.rel_file FROM ir_batch_items bi WHERE bi.batch_id = b.batch_id ORDER BY bi.rowid LIMIT 1) AS sample_file
            FROM ir_batches b
            {where}
            ORDER BY b.leased_at DESC
            LIMIT $limit;
            """;

        var list = new List<IrBatchSummary>();
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            list.Add(new IrBatchSummary(
                BatchId: r.GetString(0),
                Tier: (TranslationTier)r.GetInt32(1),
                Status: r.GetString(2),
                LeasedAt: r.GetString(3),
                LeasedUntil: r.GetString(4),
                CommittedAt: r.IsDBNull(5) ? null : r.GetString(5),
                ItemCount: r.GetInt32(6),
                PendingItemCount: r.GetInt32(7),
                SampleRelFile: r.IsDBNull(8) ? null : r.GetString(8)));
        }
        return list;
    }
}
