using System.Text.Json;
using EraLoc.Core.Models;
using EraLoc.Core.Text;
using EraLoc.Core.Validation;
using Microsoft.Data.Sqlite;

namespace EraLoc.Store;

public sealed partial class SqliteStore
{
    public int ExportOverlayPack(string outPath)
    {
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = """
            SELECT text_hash, original, translation
            FROM texts
            WHERE stage >= 1 AND translation != ''
            ORDER BY tier, text_hash;
            """;

        var globalStrings = new Dictionary<string, object>();
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            globalStrings[reader.GetString(0)] = new
            {
                o = reader.GetString(1),
                t = reader.GetString(2)
            };
        }

        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(outPath))!);
        var payload = new
        {
            schemaVersion = 2,
            format = "eraloc-runtime-overlay",
            entryCount = globalStrings.Count,
            globalStrings
        };
        using (var fs = File.Create(outPath))
        {
            JsonSerializer.Serialize(fs, payload, AgentTranslationDefaults.JsonOpts);
        }
        return globalStrings.Count;
    }

    public ProjectStatsReport GetStats()
    {
        int totalFuncs = 0;
        int reachFuncs = 0;
        using (var fcmd = _conn.CreateCommand())
        {
            fcmd.CommandText = "SELECT COUNT(*), COALESCE(SUM(CASE WHEN reachable = 1 THEN 1 ELSE 0 END), 0) FROM functions;";
            using var fr = fcmd.ExecuteReader();
            if (fr.Read())
            {
                totalFuncs = fr.GetInt32(0);
                reachFuncs = fr.GetInt32(1);
            }
        }

        int totalOccurrences = 0;
        using (var ocmd = _conn.CreateCommand())
        {
            ocmd.CommandText = "SELECT COUNT(*) FROM occurrences;";
            totalOccurrences = Convert.ToInt32(ocmd.ExecuteScalar());
        }

        var tierMap = new Dictionary<TranslationTier, (int total, int pending, int translated, int verified, int ignored, int pChars, int dChars)>();
        foreach (TranslationTier t in Enum.GetValues<TranslationTier>())
            tierMap[t] = (0, 0, 0, 0, 0, 0, 0);

        using (var tcmd = _conn.CreateCommand())
        {
            tcmd.CommandText = """
                SELECT tier,
                       COUNT(*),
                       COALESCE(SUM(CASE WHEN stage = 0 THEN 1 ELSE 0 END), 0),
                       COALESCE(SUM(CASE WHEN stage = 1 THEN 1 ELSE 0 END), 0),
                       COALESCE(SUM(CASE WHEN stage = 2 THEN 1 ELSE 0 END), 0),
                       COALESCE(SUM(CASE WHEN stage = -1 THEN 1 ELSE 0 END), 0),
                       COALESCE(SUM(CASE WHEN stage = 0 THEN char_len ELSE 0 END), 0),
                       COALESCE(SUM(CASE WHEN stage >= 1 THEN char_len ELSE 0 END), 0)
                FROM texts
                GROUP BY tier;
                """;
            using var tr = tcmd.ExecuteReader();
            while (tr.Read())
            {
                var tier = (TranslationTier)tr.GetInt32(0);
                tierMap[tier] = (
                    tr.GetInt32(1),
                    tr.GetInt32(2),
                    tr.GetInt32(3),
                    tr.GetInt32(4),
                    tr.GetInt32(5),
                    tr.GetInt32(6),
                    tr.GetInt32(7));
            }
        }

        var tiers = Enum.GetValues<TranslationTier>()
            .OrderBy(t => (int)t)
            .Select(t =>
            {
                var v = tierMap[t];
                return new TierStats(t, v.total, v.pending, v.translated, v.verified, v.ignored, v.pChars, v.dChars);
            })
            .ToArray();

        int totalUnique = tiers.Sum(t => t.TotalUnique);
        int pendingUnique = tiers.Sum(t => t.Pending);
        int doneUnique = tiers.Sum(t => t.Translated + t.Verified);
        int ignoredUnique = tiers.Sum(t => t.Ignored);
        int translatable = pendingUnique + doneUnique;
        double pct = translatable > 0 ? Math.Round(doneUnique * 100.0 / translatable, 2) : 100.0;

        string nowIso = DateTime.UtcNow.ToString("O");
        using (var expCmd = _conn.CreateCommand())
        {
            expCmd.CommandText = "UPDATE ir_batches SET status = 'released' WHERE status = 'leased' AND leased_until < $now;";
            expCmd.Parameters.AddWithValue("$now", nowIso);
            expCmd.ExecuteNonQuery();
        }

        int activeLeasedBatches = 0;
        using (var lbCmd = _conn.CreateCommand())
        {
            lbCmd.CommandText = "SELECT COUNT(*) FROM ir_batches WHERE status = 'leased' AND leased_until >= $now;";
            lbCmd.Parameters.AddWithValue("$now", nowIso);
            activeLeasedBatches = Convert.ToInt32(lbCmd.ExecuteScalar());
        }

        int leasedUnique = 0;
        using (var luCmd = _conn.CreateCommand())
        {
            luCmd.CommandText = """
                SELECT COUNT(DISTINCT bi.text_hash)
                FROM ir_batch_items bi
                JOIN ir_batches b ON b.batch_id = bi.batch_id
                JOIN texts t ON t.text_hash = bi.text_hash
                WHERE b.status = 'leased' AND b.leased_until >= $now AND t.stage = 0;
                """;
            luCmd.Parameters.AddWithValue("$now", nowIso);
            leasedUnique = Convert.ToInt32(luCmd.ExecuteScalar());
        }

        return new ProjectStatsReport(
            TotalFunctions: totalFuncs,
            ReachableFunctions: reachFuncs,
            TotalOccurrences: totalOccurrences,
            TotalUniqueTexts: totalUnique,
            PendingUnique: pendingUnique,
            DoneUnique: doneUnique,
            IgnoredUnique: ignoredUnique,
            CompletionPercent: pct,
            Tiers: tiers,
            ActiveLeasedBatches: activeLeasedBatches,
            LeasedUnique: leasedUnique
        );
    }

    public IReadOnlyList<WriteBackOccurrence> GetWriteBackOccurrences()
    {
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = """
            SELECT o.rel_file, o.line_no, o.span_start, o.span_end, t.original, t.translation
            FROM occurrences o
            JOIN texts t ON t.text_hash = o.text_hash
            WHERE t.stage >= 1 AND t.translation != ''
            ORDER BY o.rel_file, o.line_no, o.span_start DESC;
            """;

        var list = new List<WriteBackOccurrence>();
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            list.Add(new WriteBackOccurrence(
                RelFile: reader.GetString(0),
                LineNo: reader.GetInt32(1),
                SpanStart: reader.GetInt32(2),
                SpanEnd: reader.GetInt32(3),
                Original: reader.GetString(4),
                Translation: reader.GetString(5)
            ));
        }
        return list;
    }

    public TextQueryResult QueryTexts(
        string? relFile = null,
        string? funcName = null,
        TextStage? stage = null,
        string? search = null,
        string? textHash = null,
        int limit = 50,
        int offset = 0)
    {
        if (limit <= 0) limit = 50;
        if (limit > 200) limit = 200;
        if (offset < 0) offset = 0;

        var where = new List<string> { "1=1" };
        using var cmd = _conn.CreateCommand();
        using var countCmd = _conn.CreateCommand();

        void AddParam(string name, object value)
        {
            cmd.Parameters.AddWithValue(name, value);
            countCmd.Parameters.AddWithValue(name, value);
        }

        if (!string.IsNullOrWhiteSpace(textHash))
        {
            where.Add("t.text_hash = $hash");
            AddParam("$hash", textHash.Trim());
        }
        if (stage.HasValue)
        {
            where.Add("t.stage = $stage");
            AddParam("$stage", (int)stage.Value);
        }
        if (!string.IsNullOrWhiteSpace(search))
        {
            where.Add("(t.original LIKE $search ESCAPE '\\' OR t.translation LIKE $search ESCAPE '\\')");
            string esc = search.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_");
            AddParam("$search", $"%{esc}%");
        }
        if (!string.IsNullOrWhiteSpace(relFile) || !string.IsNullOrWhiteSpace(funcName))
        {
            var occWhere = new List<string>();
            if (!string.IsNullOrWhiteSpace(relFile))
            {
                occWhere.Add("o.rel_file LIKE $relFile ESCAPE '\\'");
                string esc = relFile.Replace('\\', '/').Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_");
                AddParam("$relFile", $"%{esc}%");
            }
            if (!string.IsNullOrWhiteSpace(funcName))
            {
                occWhere.Add("o.func_name LIKE $funcName ESCAPE '\\'");
                string esc = funcName.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_");
                AddParam("$funcName", $"%{esc}%");
            }
            where.Add($"t.text_hash IN (SELECT o.text_hash FROM occurrences o WHERE {string.Join(" AND ", occWhere)})");
        }

        string whereClause = string.Join(" AND ", where);
        countCmd.CommandText = $"SELECT COUNT(*) FROM texts t WHERE {whereClause};";
        int totalMatched = Convert.ToInt32(countCmd.ExecuteScalar());

        cmd.CommandText = $"""
            SELECT t.text_hash, t.original, t.translation, t.tier, t.stage,
                   (SELECT COUNT(*) FROM occurrences o WHERE o.text_hash = t.text_hash) AS occ_count
            FROM texts t
            WHERE {whereClause}
            ORDER BY t.tier, t.text_hash
            LIMIT $limit OFFSET $offset;
            """;
        cmd.Parameters.AddWithValue("$limit", limit);
        cmd.Parameters.AddWithValue("$offset", offset);

        var rows = new List<(string Hash, string Orig, string Trans, TranslationTier Tier, TextStage Stage, int OccCount)>();
        using (var reader = cmd.ExecuteReader())
        {
            while (reader.Read())
            {
                rows.Add((
                    reader.GetString(0),
                    reader.GetString(1),
                    reader.GetString(2),
                    (TranslationTier)reader.GetInt32(3),
                    (TextStage)reader.GetInt32(4),
                    reader.GetInt32(5)));
            }
        }

        var items = new List<TextQueryEntry>(rows.Count);
        using var occCmd = _conn.CreateCommand();
        occCmd.CommandText = """
            SELECT rel_file, func_name, line_no, command_kind
            FROM occurrences
            WHERE text_hash = $h
            ORDER BY rel_file, line_no
            LIMIT 5;
            """;
        var pOccH = occCmd.Parameters.Add("$h", SqliteType.Text);

        foreach (var row in rows)
        {
            pOccH.Value = row.Hash;
            var occs = new List<TextOccurrenceSummary>();
            using var or = occCmd.ExecuteReader();
            while (or.Read())
            {
                occs.Add(new TextOccurrenceSummary(
                    or.GetString(0),
                    or.GetString(1),
                    or.GetInt32(2),
                    or.GetString(3)));
            }

            items.Add(new TextQueryEntry(
                row.Hash, row.Orig, row.Trans, row.Tier, row.Stage, row.OccCount, occs));
        }

        return new TextQueryResult(totalMatched, items);
    }

    public CommitReport UpdateText(
        string textHash,
        string? translation = null,
        TextStage? stage = null,
        bool strict = true,
        bool checkGlossary = true)
    {
        if (string.IsNullOrWhiteSpace(textHash))
            throw new ArgumentException("Missing textHash.");

        using var readCmd = _conn.CreateCommand();
        readCmd.CommandText = "SELECT translation, stage FROM texts WHERE text_hash = $h;";
        readCmd.Parameters.AddWithValue("$h", textHash);
        using var r = readCmd.ExecuteReader();
        if (!r.Read())
            return new CommitReport(0, 1, 0, [new CommitRejection(textHash, "text_hash not found")]);

        string currentTrans = r.GetString(0);
        var currentStage = (TextStage)r.GetInt32(1);
        r.Close();

        TextStage targetStage = stage ?? (translation is not null ? TextStage.Translated : currentStage);
        string targetTrans = translation ?? (targetStage == TextStage.Pending ? "" : currentTrans);

        var report = CommitTranslations(
            [new AgentCommitItem(textHash, targetTrans, targetStage)],
            strict: strict,
            checkGlossary: checkGlossary);

        if (report.AcceptedCount > 0 && targetStage == TextStage.Pending)
        {
            using var relCmd = _conn.CreateCommand();
            relCmd.CommandText = """
                UPDATE ir_batches SET status = 'released'
                WHERE status = 'leased'
                  AND batch_id IN (SELECT batch_id FROM ir_batch_items WHERE text_hash = $h);
                """;
            relCmd.Parameters.AddWithValue("$h", textHash);
            relCmd.ExecuteNonQuery();
        }

        return report;
    }

    public TextResetReport ResetTexts(
        IReadOnlyList<string>? textHashes = null,
        string? relFile = null,
        string? funcName = null,
        TextStage? fromStage = null,
        bool includeVerified = false)
    {
        bool hasHashes = textHashes is { Count: > 0 };
        if (!hasHashes && string.IsNullOrWhiteSpace(relFile) && string.IsNullOrWhiteSpace(funcName) && !fromStage.HasValue)
            throw new ArgumentException("At least one filter (textHashes, relFile, funcName, or fromStage) is required.");

        var where = new List<string> { "t.stage != 0" };
        using var selCmd = _conn.CreateCommand();

        if (hasHashes)
        {
            var pNames = new List<string>(textHashes!.Count);
            for (int i = 0; i < textHashes.Count; i++)
            {
                string pName = $"$h{i}";
                pNames.Add(pName);
                selCmd.Parameters.AddWithValue(pName, textHashes[i]);
            }
            where.Add($"t.text_hash IN ({string.Join(",", pNames)})");
        }
        if (fromStage.HasValue)
        {
            where.Add("t.stage = $fromStage");
            selCmd.Parameters.AddWithValue("$fromStage", (int)fromStage.Value);
        }
        if (!string.IsNullOrWhiteSpace(relFile) || !string.IsNullOrWhiteSpace(funcName))
        {
            var occWhere = new List<string> { "o.text_hash = t.text_hash" };
            if (!string.IsNullOrWhiteSpace(relFile))
            {
                occWhere.Add("o.rel_file LIKE $relFile ESCAPE '\\'");
                string esc = relFile.Replace('\\', '/').Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_");
                selCmd.Parameters.AddWithValue("$relFile", $"%{esc}%");
            }
            if (!string.IsNullOrWhiteSpace(funcName))
            {
                occWhere.Add("o.func_name LIKE $funcName ESCAPE '\\'");
                string esc = funcName.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_");
                selCmd.Parameters.AddWithValue("$funcName", $"%{esc}%");
            }
            where.Add($"EXISTS (SELECT 1 FROM occurrences o WHERE {string.Join(" AND ", occWhere)})");
        }

        selCmd.CommandText = $"SELECT t.text_hash, t.stage FROM texts t WHERE {string.Join(" AND ", where)};";
        var toReset = new List<string>();
        int skippedVerified = 0;
        using (var r = selCmd.ExecuteReader())
        {
            while (r.Read())
            {
                string h = r.GetString(0);
                var st = (TextStage)r.GetInt32(1);
                if (st == TextStage.Verified && !includeVerified)
                {
                    skippedVerified++;
                    continue;
                }
                toReset.Add(h);
            }
        }

        if (toReset.Count == 0)
            return new TextResetReport(0, skippedVerified, 0);

        using var tx = _conn.BeginTransaction();
        using var updCmd = _conn.CreateCommand();
        updCmd.Transaction = tx;
        updCmd.CommandText = "UPDATE texts SET stage = 0, translation = '', updated_utc = $utc WHERE text_hash = $h;";
        var pUtc = updCmd.Parameters.Add("$utc", SqliteType.Text);
        var pH = updCmd.Parameters.Add("$h", SqliteType.Text);
        string utcNow = DateTime.UtcNow.ToString("O");

        var batchIds = new HashSet<string>(StringComparer.Ordinal);
        using var findBatchCmd = _conn.CreateCommand();
        findBatchCmd.Transaction = tx;
        findBatchCmd.CommandText = """
            SELECT DISTINCT b.batch_id
            FROM ir_batches b
            JOIN ir_batch_items bi ON bi.batch_id = b.batch_id
            WHERE b.status = 'leased' AND bi.text_hash = $h;
            """;
        var pFbH = findBatchCmd.Parameters.Add("$h", SqliteType.Text);

        foreach (string h in toReset)
        {
            pUtc.Value = utcNow;
            pH.Value = h;
            updCmd.ExecuteNonQuery();

            pFbH.Value = h;
            using var br = findBatchCmd.ExecuteReader();
            while (br.Read())
                batchIds.Add(br.GetString(0));
        }

        int releasedBatches = 0;
        if (batchIds.Count > 0)
        {
            using var relCmd = _conn.CreateCommand();
            relCmd.Transaction = tx;
            relCmd.CommandText = "UPDATE ir_batches SET status = 'released' WHERE batch_id = $bid AND status = 'leased';";
            var pBid = relCmd.Parameters.Add("$bid", SqliteType.Text);
            foreach (string bid in batchIds)
            {
                pBid.Value = bid;
                releasedBatches += relCmd.ExecuteNonQuery();
            }
        }

        tx.Commit();
        return new TextResetReport(toReset.Count, skippedVerified, releasedBatches);
    }

    public IReadOnlyList<FileProgressEntry> GetProgressByFile(
        TranslationTier? tier = null,
        string? filePrefix = null,
        int groupDepth = 0,
        bool onlyPending = false,
        int limit = 200)
    {
        if (limit <= 0) limit = 200;
        if (limit > 500) limit = 500;

        string nowIso = DateTime.UtcNow.ToString("O");
        using (var expCmd = _conn.CreateCommand())
        {
            expCmd.CommandText = "UPDATE ir_batches SET status = 'released' WHERE status = 'leased' AND leased_until < $now;";
            expCmd.Parameters.AddWithValue("$now", nowIso);
            expCmd.ExecuteNonQuery();
        }

        var where = new List<string> { "1=1" };
        using var cmd = _conn.CreateCommand();
        if (tier.HasValue)
        {
            where.Add("t.tier = $tier");
            cmd.Parameters.AddWithValue("$tier", (int)tier.Value);
        }
        if (!string.IsNullOrWhiteSpace(filePrefix))
        {
            where.Add("o.rel_file LIKE $filePrefix ESCAPE '\\'");
            string normalized = filePrefix.Replace('\\', '/')
                .Replace("\\", "\\\\")
                .Replace("%", "\\%")
                .Replace("_", "\\_");
            cmd.Parameters.AddWithValue("$filePrefix", normalized + "%");
        }
        var leasedHashes = new HashSet<string>(StringComparer.Ordinal);
        using (var leaseCmd = _conn.CreateCommand())
        {
            leaseCmd.CommandText = """
                SELECT DISTINCT bi.text_hash
                FROM ir_batch_items bi
                JOIN ir_batches b ON b.batch_id = bi.batch_id
                WHERE b.status = 'leased' AND b.leased_until >= $now;
                """;
            leaseCmd.Parameters.AddWithValue("$now", nowIso);
            using var lr = leaseCmd.ExecuteReader();
            while (lr.Read())
                leasedHashes.Add(lr.GetString(0));
        }

        cmd.CommandText = $"""
            SELECT DISTINCT o.rel_file, t.text_hash, t.stage, t.char_len
            FROM occurrences o
            JOIN texts t ON t.text_hash = o.text_hash
            WHERE {string.Join(" AND ", where)};
            """;

        var groups = new Dictionary<string, HashSet<(string Hash, TextStage Stage, int CharLen, bool Leased)>>(StringComparer.OrdinalIgnoreCase);
        using (var r = cmd.ExecuteReader())
        {
            while (r.Read())
            {
                string relFile = r.GetString(0).Replace('\\', '/');
                string key = groupDepth > 0 ? GetPathPrefixAtDepth(relFile, groupDepth) : relFile;
                if (!groups.TryGetValue(key, out var set))
                {
                    set = [];
                    groups[key] = set;
                }
                string hash = r.GetString(1);
                set.Add((
                    hash,
                    (TextStage)r.GetInt32(2),
                    r.GetInt32(3),
                    leasedHashes.Contains(hash)));
            }
        }

        var list = new List<FileProgressEntry>(groups.Count);
        foreach (var (path, entries) in groups)
        {
            int total = entries.Count;
            int pending = 0, translated = 0, verified = 0, ignored = 0, leased = 0, pendingChars = 0;
            foreach (var e in entries)
            {
                switch (e.Stage)
                {
                    case TextStage.Pending:
                        pending++;
                        pendingChars += e.CharLen;
                        if (e.Leased) leased++;
                        break;
                    case TextStage.Translated:
                        translated++;
                        break;
                    case TextStage.Verified:
                        verified++;
                        break;
                    case TextStage.Ignored:
                        ignored++;
                        break;
                }
            }

            if (onlyPending && pending == 0)
                continue;

            int done = translated + verified;
            int translatable = pending + done;
            double pct = translatable > 0 ? Math.Round(done * 100.0 / translatable, 2) : 100.0;

            list.Add(new FileProgressEntry(
                Path: path,
                TotalUnique: total,
                Pending: pending,
                Translated: translated,
                Verified: verified,
                Ignored: ignored,
                Leased: leased,
                PendingChars: pendingChars,
                CompletionPercent: pct));
        }

        return list
            .OrderByDescending(e => e.Pending)
            .ThenBy(e => e.Path, StringComparer.OrdinalIgnoreCase)
            .Take(limit)
            .ToList();
    }

    private static string GetPathPrefixAtDepth(string relPath, int depth)
    {
        var parts = relPath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length <= depth)
            return relPath;
        return string.Join('/', parts.Take(depth));
    }

    public IReadOnlyList<ContextOccurrenceItem> InspectContext(
        string? relFile = null,
        string? funcName = null,
        int? aroundLine = null,
        int window = 20,
        int limit = 80,
        int offset = 0)
    {
        if (string.IsNullOrWhiteSpace(relFile) && string.IsNullOrWhiteSpace(funcName))
            throw new ArgumentException("At least one of relFile or funcName is required.");

        if (window <= 0) window = 20;
        if (window > 100) window = 100;
        if (limit <= 0) limit = 80;
        if (limit > 200) limit = 200;
        if (offset < 0) offset = 0;

        var where = new List<string> { "1=1" };
        using var cmd = _conn.CreateCommand();

        if (!string.IsNullOrWhiteSpace(relFile))
        {
            where.Add("o.rel_file LIKE $relFile ESCAPE '\\'");
            string esc = relFile.Replace('\\', '/').Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_");
            cmd.Parameters.AddWithValue("$relFile", $"%{esc}%");
        }
        if (!string.IsNullOrWhiteSpace(funcName))
        {
            where.Add("o.func_name = $funcName COLLATE NOCASE");
            cmd.Parameters.AddWithValue("$funcName", funcName.Trim().TrimStart('@'));
        }
        if (aroundLine.HasValue)
        {
            where.Add("o.line_no BETWEEN $minLine AND $maxLine");
            cmd.Parameters.AddWithValue("$minLine", Math.Max(0, aroundLine.Value - window));
            cmd.Parameters.AddWithValue("$maxLine", aroundLine.Value + window);
        }

        cmd.Parameters.AddWithValue("$limit", limit);
        cmd.Parameters.AddWithValue("$offset", offset);

        cmd.CommandText = $"""
            SELECT o.id, o.line_no, o.rel_file, o.func_name, o.command_kind, o.branch_path, o.csv_field,
                   t.text_hash, t.original, t.translation, t.stage, t.tier
            FROM occurrences o
            JOIN texts t ON t.text_hash = o.text_hash
            WHERE {string.Join(" AND ", where)}
            ORDER BY o.rel_file, o.line_no, o.span_start
            LIMIT $limit OFFSET $offset;
            """;

        var list = new List<ContextOccurrenceItem>();
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            var branch = JsonSerializer.Deserialize<string[]>(r.GetString(5)) ?? [];
            list.Add(new ContextOccurrenceItem(
                OccurrenceId: r.GetInt64(0),
                LineNo: r.GetInt32(1),
                RelFile: r.GetString(2),
                FuncName: r.GetString(3),
                CommandKind: r.GetString(4),
                BranchPath: branch,
                CsvField: r.IsDBNull(6) ? null : r.GetString(6),
                TextHash: r.GetString(7),
                Original: r.GetString(8),
                Translation: r.GetString(9),
                Stage: (TextStage)r.GetInt32(10),
                Tier: (TranslationTier)r.GetInt32(11)));
        }
        return list;
    }

    public ExtractionDiagnostics? GetExtractionDiagnostics()
    {
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = "SELECT value FROM meta WHERE key = 'extraction_diagnostics';";
        var raw = cmd.ExecuteScalar() as string;
        if (string.IsNullOrWhiteSpace(raw))
            return null;
        return JsonSerializer.Deserialize<ExtractionDiagnostics>(raw, AgentTranslationDefaults.JsonOpts);
    }

    public IReadOnlyList<CallRule> GetCallRules()
    {
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = "SELECT value FROM meta WHERE key = 'call_rules';";
        var raw = cmd.ExecuteScalar() as string;
        if (string.IsNullOrWhiteSpace(raw))
            return [];
        return JsonSerializer.Deserialize<List<CallRule>>(raw, AgentTranslationDefaults.JsonOpts) ?? [];
    }

    public IReadOnlyList<CallRule> SetCallRules(IReadOnlyList<CallRule> rules, bool merge = true)
    {
        var map = new Dictionary<string, CallRule>(StringComparer.OrdinalIgnoreCase);

        if (merge)
        {
            foreach (var existing in GetCallRules())
            {
                if (!string.IsNullOrWhiteSpace(existing.FuncName))
                    map[existing.FuncName.Trim().TrimStart('@')] = existing;
            }
        }

        foreach (var rule in rules)
        {
            if (string.IsNullOrWhiteSpace(rule.FuncName))
                throw new ArgumentException("CallRule.FuncName cannot be empty.");

            string funcName = rule.FuncName.Trim().TrimStart('@');
            string mode = string.IsNullOrWhiteSpace(rule.Mode) ? "Allow" : rule.Mode.Trim();
            if (string.Equals(mode, "Remove", StringComparison.OrdinalIgnoreCase))
            {
                map.Remove(funcName);
                continue;
            }
            if (!string.Equals(mode, "Allow", StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(mode, "Block", StringComparison.OrdinalIgnoreCase))
            {
                throw new ArgumentException($"Invalid CallRule.Mode '{rule.Mode}'. Allowed values: Allow, Block, Remove.");
            }

            string canonicalMode = string.Equals(mode, "Allow", StringComparison.OrdinalIgnoreCase) ? "Allow" : "Block";
            IReadOnlyList<int>? indices = canonicalMode == "Allow" && rule.ArgIndices is { Count: > 0 }
                ? rule.ArgIndices.Distinct().OrderBy(x => x).ToList()
                : null;

            map[funcName] = new CallRule(funcName, canonicalMode, indices, rule.Note);
        }

        var normalized = map.Values
            .OrderBy(r => r.FuncName, StringComparer.OrdinalIgnoreCase)
            .ToList();

        using var cmd = _conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO meta(key, value) VALUES ('call_rules', $val)
            ON CONFLICT(key) DO UPDATE SET value = excluded.value;
            """;
        cmd.Parameters.AddWithValue("$val", JsonSerializer.Serialize(normalized, AgentTranslationDefaults.JsonOpts));
        cmd.ExecuteNonQuery();

        return normalized;
    }

    public DiagnosticsReport GetDiagnosticsReport(
        bool includeIgnored = true,
        bool includeL0 = false,
        string? search = null,
        int limit = 100,
        int offset = 0)
    {
        limit = Math.Clamp(limit, 1, 300);
        offset = Math.Max(0, offset);

        var diag = GetExtractionDiagnostics();

        int ignoredTotal = 0;
        int l0Total = 0;
        using (var cntCmd = _conn.CreateCommand())
        {
            cntCmd.CommandText = """
                SELECT
                    COALESCE(SUM(CASE WHEN stage = -1 THEN 1 ELSE 0 END), 0),
                    COALESCE(SUM(CASE WHEN tier = 0 THEN 1 ELSE 0 END), 0)
                FROM texts;
                """;
            using var cr = cntCmd.ExecuteReader();
            if (cr.Read())
            {
                ignoredTotal = cr.GetInt32(0);
                l0Total = cr.GetInt32(1);
            }
        }

        var items = new List<DiagnosticTextItem>();
        if (includeIgnored || includeL0)
        {
            using var cmd = _conn.CreateCommand();
            var filterParts = new List<string>();
            if (includeIgnored) filterParts.Add("t.stage = -1");
            if (includeL0) filterParts.Add("t.tier = 0");

            var where = new List<string> { $"({string.Join(" OR ", filterParts)})" };
            if (!string.IsNullOrWhiteSpace(search))
            {
                where.Add("t.original LIKE $search ESCAPE '\\'");
                string escaped = search.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_");
                cmd.Parameters.AddWithValue("$search", $"%{escaped}%");
            }

            cmd.Parameters.AddWithValue("$limit", limit);
            cmd.Parameters.AddWithValue("$offset", offset);

            cmd.CommandText = $"""
                SELECT t.text_hash, t.original, t.tier, t.stage,
                       MIN(o.rel_file), MIN(o.func_name), MIN(o.line_no), MIN(o.command_kind)
                FROM texts t
                LEFT JOIN occurrences o ON o.text_hash = t.text_hash
                WHERE {string.Join(" AND ", where)}
                GROUP BY t.text_hash
                ORDER BY t.stage ASC, t.tier ASC, MIN(o.rel_file), MIN(o.line_no)
                LIMIT $limit OFFSET $offset;
                """;

            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                items.Add(new DiagnosticTextItem(
                    TextHash: r.GetString(0),
                    Original: r.GetString(1),
                    Tier: (TranslationTier)r.GetInt32(2),
                    Stage: (TextStage)r.GetInt32(3),
                    RelFile: r.IsDBNull(4) ? "" : r.GetString(4),
                    FuncName: r.IsDBNull(5) ? "" : r.GetString(5),
                    LineNo: r.IsDBNull(6) ? 0 : r.GetInt32(6),
                    CommandKind: r.IsDBNull(7) ? "" : r.GetString(7)));
            }
        }

        var activeRules = GetCallRules();
        return new DiagnosticsReport(
            ExtractionDiagnostics: diag,
            IgnoredTotalCount: ignoredTotal,
            L0TotalCount: l0Total,
            Items: items,
            ActiveCallRules: activeRules.Count > 0 ? activeRules : null);
    }

    public HashSet<(string RelFile, int LineNo)> GetExtractedLineKeys()
    {
        var keys = new HashSet<(string RelFile, int LineNo)>(RelFileLineComparer.Instance);
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = "SELECT DISTINCT rel_file, line_no FROM occurrences;";
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            string rel = r.GetString(0).Replace('\\', '/').TrimStart('/');
            int line = r.GetInt32(1);
            keys.Add((rel, line));
        }
        return keys;
    }


    public sealed record TranslatedTestLine(string RelFile, int LineNo, string FuncName, string BranchPath);

    public sealed record TranslatedTestTargets(
        IReadOnlyList<string> TranslatedErbFiles,
        IReadOnlyList<string> TranslatedFunctions,
        IReadOnlyList<TranslatedTestLine> TranslatedErbLines
    );

    public TranslatedTestTargets GetTranslatedTestTargets(int maxFunctions = 40)
    {
        if (maxFunctions <= 0) maxFunctions = 40;

        var files = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var funcs = new List<(string FuncName, int MinTier)>();
        var funcSeen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var lines = new List<TranslatedTestLine>();
        var lineSeen = new HashSet<(string RelFile, int LineNo)>();

        using var cmd = _conn.CreateCommand();
        cmd.CommandText = """
            SELECT o.rel_file, o.func_name, o.line_no, o.branch_path, t.tier
            FROM texts t
            JOIN occurrences o ON o.text_hash = t.text_hash
            WHERE t.stage >= 1 AND t.translation != ''
              AND o.command_kind != 'CSV'
            ORDER BY t.tier ASC, o.rel_file ASC, o.line_no ASC;
            """;
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            string rel = r.GetString(0).Replace('\\', '/').TrimStart('/');
            string func = r.GetString(1);
            int lineNo = r.GetInt32(2);
            string branch = r.GetString(3);
            int tier = r.GetInt32(4);

            if (rel.EndsWith(".erb", StringComparison.OrdinalIgnoreCase))
                files.Add(rel);

            if (!string.IsNullOrWhiteSpace(func) &&
                !func.Equals("__CSV__", StringComparison.OrdinalIgnoreCase) &&
                funcSeen.Add(func))
            {
                funcs.Add((func, tier));
            }

            if (lineSeen.Add((rel, lineNo)))
                lines.Add(new TranslatedTestLine(rel, lineNo, func, branch));
        }

        return new TranslatedTestTargets(
            TranslatedErbFiles: files.OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToList(),
            TranslatedFunctions: funcs.OrderBy(x => x.MinTier).ThenBy(x => x.FuncName, StringComparer.OrdinalIgnoreCase).Take(maxFunctions).Select(x => x.FuncName).ToList(),
            TranslatedErbLines: lines);
    }

    public IReadOnlyList<(string Hash, string Original, string CommandKind, string RelFile, string FuncName, int LineNo)> GetPendingLineLocations(
        TranslationTier? tier = null,
        string? filePrefix = null,
        bool? csvOnly = null)
    {
        var where = new List<string> { "t.stage = 0" };
        using var cmd = _conn.CreateCommand();
        if (tier.HasValue)
        {
            where.Add("t.tier = $tier");
            cmd.Parameters.AddWithValue("$tier", (int)tier.Value);
        }
        if (csvOnly == true)
            where.Add("o.command_kind = 'CSV'");
        else if (csvOnly == false)
            where.Add("o.command_kind != 'CSV'");
        if (!string.IsNullOrWhiteSpace(filePrefix))
        {
            where.Add("o.rel_file LIKE $filePrefix ESCAPE '\\'");
            string normalized = filePrefix.Replace('\\', '/').Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_");
            cmd.Parameters.AddWithValue("$filePrefix", normalized + "%");
        }
        cmd.CommandText = $"""
            SELECT t.text_hash, t.original, o.command_kind, o.rel_file, o.func_name, o.line_no
            FROM texts t
            JOIN occurrences o ON o.text_hash = t.text_hash
            WHERE {string.Join(" AND ", where)}
            GROUP BY t.text_hash
            ORDER BY o.rel_file, o.line_no, o.span_start;
            """;
        var res = new List<(string, string, string, string, string, int)>();
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            res.Add((reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetString(3), reader.GetString(4), reader.GetInt32(5)));
        }
        return res;
    }

    public IReadOnlyList<AgentWorkItem> GetPendingWorkItems(
        TranslationTier? tier = null,
        string? filePrefix = null,
        bool? csvOnly = null)
    {
        var where = new List<string> { "t.stage = 0" };
        using var cmd = _conn.CreateCommand();

        if (tier.HasValue)
        {
            where.Add("t.tier = $tier");
            cmd.Parameters.AddWithValue("$tier", (int)tier.Value);
        }
        if (csvOnly == true)
            where.Add("o.command_kind = 'CSV'");
        else if (csvOnly == false)
            where.Add("o.command_kind != 'CSV'");

        if (!string.IsNullOrWhiteSpace(filePrefix))
        {
            where.Add("o.rel_file LIKE $filePrefix ESCAPE '\\'");
            string normalized = filePrefix.Replace('\\', '/')
                .Replace("\\", "\\\\")
                .Replace("%", "\\%")
                .Replace("_", "\\_");
            cmd.Parameters.AddWithValue("$filePrefix", normalized + "%");
        }

        cmd.CommandText = $"""
            SELECT t.text_hash, t.original, o.rel_file, o.func_name, o.branch_path, o.csv_field, o.command_kind, o.block_label
            FROM texts t
            JOIN occurrences o ON o.text_hash = t.text_hash
            WHERE {string.Join(" AND ", where)}
            GROUP BY t.text_hash
            ORDER BY CASE WHEN o.command_kind = 'CSV' THEN 0 ELSE 1 END, o.rel_file, o.func_name, o.line_no;
            """;

        var items = new List<AgentWorkItem>();
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            var branch = JsonSerializer.Deserialize<string[]>(reader.GetString(4)) ?? [];
            string? csvField = reader.IsDBNull(5) ? null : reader.GetString(5);
            string? blockLabel = reader.IsDBNull(7) ? null : reader.GetString(7);
            items.Add(new AgentWorkItem(
                Hash: reader.GetString(0),
                Original: reader.GetString(1),
                BranchPath: branch,
                CsvField: csvField,
                CommandKind: reader.GetString(6),
                RelFile: reader.GetString(2),
                FuncName: reader.GetString(3),
                BlockLabel: blockLabel));
        }
        return items;
    }

    public IReadOnlyList<GlossaryHint> GetGlossaryHintsForItems(IReadOnlyList<AgentWorkItem> items, int maxHints = 40)
        => MatchGlossaryHints(items, maxHints);

    private sealed class RelFileLineComparer : IEqualityComparer<(string RelFile, int LineNo)>
    {
        public static readonly RelFileLineComparer Instance = new();
        public bool Equals((string RelFile, int LineNo) x, (string RelFile, int LineNo) y) =>
            x.LineNo == y.LineNo && string.Equals(x.RelFile, y.RelFile, StringComparison.OrdinalIgnoreCase);
        public int GetHashCode((string RelFile, int LineNo) obj) =>
            HashCode.Combine(StringComparer.OrdinalIgnoreCase.GetHashCode(obj.RelFile), obj.LineNo);
    }
}
