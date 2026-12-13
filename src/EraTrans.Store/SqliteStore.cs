using System.Text.Json;
using EraTrans.Core.Models;
using EraTrans.Core.Text;
using EraTrans.Core.Validation;
using Microsoft.Data.Sqlite;

namespace EraTrans.Store;

public sealed class SqliteStore : IDisposable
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
            """;
        cmd.ExecuteNonQuery();
    }

    public void SaveExtraction(ExtractionBundle bundle) =>
        SaveExtractionWithDiff(bundle, includeTm: false);

    public ExtractionDiffReport SaveExtractionWithDiff(ExtractionBundle bundle, bool includeTm = true)
    {
        var existingTexts = new Dictionary<string, (string Original, string Translation, TextStage Stage, string PlaceholderSig)>(StringComparer.Ordinal);
        using (var readTxt = _conn.CreateCommand())
        {
            readTxt.CommandText = "SELECT text_hash, original, COALESCE(translation, ''), stage, placeholder_sig FROM texts;";
            using var r = readTxt.ExecuteReader();
            while (r.Read())
            {
                existingTexts[r.GetString(0)] = (
                    r.GetString(1),
                    r.GetString(2),
                    (TextStage)r.GetInt32(3),
                    r.GetString(4));
            }
        }

        var previousActiveHashes = new HashSet<string>(StringComparer.Ordinal);
        using (var readOcc = _conn.CreateCommand())
        {
            readOcc.CommandText = "SELECT DISTINCT text_hash FROM occurrences;";
            using var r = readOcc.ExecuteReader();
            while (r.Read())
                previousActiveHashes.Add(r.GetString(0));
        }

        using var tx = _conn.BeginTransaction();

        using (var delOcc = _conn.CreateCommand())
        {
            delOcc.Transaction = tx;
            delOcc.CommandText = "DELETE FROM occurrences; DELETE FROM functions; UPDATE ir_batches SET status = 'released' WHERE status = 'leased';";
            delOcc.ExecuteNonQuery();
        }

        using (var fnCmd = _conn.CreateCommand())
        {
            fnCmd.Transaction = tx;
            fnCmd.CommandText = """
                INSERT INTO functions(func_name, rel_file, reachable, tier, line_count)
                VALUES ($fn, $file, $reach, $tier, $lines)
                ON CONFLICT(func_name) DO UPDATE SET
                    rel_file=excluded.rel_file, reachable=excluded.reachable,
                    tier=excluded.tier, line_count=excluded.line_count;
                """;
            var pFn = fnCmd.Parameters.Add("$fn", SqliteType.Text);
            var pFile = fnCmd.Parameters.Add("$file", SqliteType.Text);
            var pReach = fnCmd.Parameters.Add("$reach", SqliteType.Integer);
            var pTier = fnCmd.Parameters.Add("$tier", SqliteType.Integer);
            var pLines = fnCmd.Parameters.Add("$lines", SqliteType.Integer);

            foreach (var f in bundle.Functions)
            {
                pFn.Value = f.FuncName;
                pFile.Value = f.RelFile;
                pReach.Value = f.IsReachable ? 1 : 0;
                pTier.Value = (int)f.Tier;
                pLines.Value = f.LineCount;
                fnCmd.ExecuteNonQuery();
            }
        }

        using (var txtCmd = _conn.CreateCommand())
        using (var occCmd = _conn.CreateCommand())
        {
            txtCmd.Transaction = tx;
            txtCmd.CommandText = """
                INSERT INTO texts(text_hash, original, tier, stage, char_len, placeholder_sig)
                VALUES ($h, $o, $t, $s, $len, $ps)
                ON CONFLICT(text_hash) DO UPDATE SET
                    tier = MIN(texts.tier, excluded.tier);
                """;
            var pH = txtCmd.Parameters.Add("$h", SqliteType.Text);
            var pO = txtCmd.Parameters.Add("$o", SqliteType.Text);
            var pT = txtCmd.Parameters.Add("$t", SqliteType.Integer);
            var pS = txtCmd.Parameters.Add("$s", SqliteType.Integer);
            var pL = txtCmd.Parameters.Add("$len", SqliteType.Integer);
            var pPs = txtCmd.Parameters.Add("$ps", SqliteType.Text);

            occCmd.Transaction = tx;
            occCmd.CommandText = """
                INSERT INTO occurrences(text_hash, rel_file, func_name, line_no, span_start, span_end, command_kind, branch_path, csv_field, block_label)
                VALUES ($h, $rf, $fn, $ln, $ss, $se, $ck, $bp, $cf, $bl);
                """;
            var oH = occCmd.Parameters.Add("$h", SqliteType.Text);
            var oRf = occCmd.Parameters.Add("$rf", SqliteType.Text);
            var oFn = occCmd.Parameters.Add("$fn", SqliteType.Text);
            var oLn = occCmd.Parameters.Add("$ln", SqliteType.Integer);
            var oSs = occCmd.Parameters.Add("$ss", SqliteType.Integer);
            var oSe = occCmd.Parameters.Add("$se", SqliteType.Integer);
            var oCk = occCmd.Parameters.Add("$ck", SqliteType.Text);
            var oBp = occCmd.Parameters.Add("$bp", SqliteType.Text);
            var oCf = occCmd.Parameters.Add("$cf", SqliteType.Text);
            var oBl = occCmd.Parameters.Add("$bl", SqliteType.Text);

            foreach (var item in bundle.Items)
            {
                pH.Value = item.TextHash;
                pO.Value = item.Original;
                pT.Value = (int)item.Tier;
                pS.Value = (int)item.Stage;
                pL.Value = item.Original.Length;
                pPs.Value = item.PlaceholderSig;
                txtCmd.ExecuteNonQuery();

                oH.Value = item.TextHash;
                oRf.Value = item.RelFile;
                oFn.Value = item.FuncName;
                oLn.Value = item.LineNo;
                oSs.Value = item.SpanStart;
                oSe.Value = item.SpanEnd;
                oCk.Value = item.CommandKind;
                oBp.Value = JsonSerializer.Serialize(item.BranchPath);
                oCf.Value = (object?)item.CsvField ?? DBNull.Value;
                oBl.Value = (object?)item.BlockLabel ?? DBNull.Value;
                occCmd.ExecuteNonQuery();
            }
        }

        using (var glosCmd = _conn.CreateCommand())
        {
            glosCmd.Transaction = tx;
            glosCmd.CommandText = """
                INSERT INTO glossary(table_name, original, translation, verified)
                VALUES ($tbl, $orig, '', 0)
                ON CONFLICT(table_name, original) DO NOTHING;
                """;
            var gTbl = glosCmd.Parameters.Add("$tbl", SqliteType.Text);
            var gOrig = glosCmd.Parameters.Add("$orig", SqliteType.Text);

            foreach (var item in bundle.Items)
            {
                if (item.Stage == TextStage.Ignored || item.CommandKind != "CSV" || string.IsNullOrWhiteSpace(item.CsvField))
                    continue;
                if (TryExtractGlossaryTable(item.CsvField, item.Original, out string tableName))
                {
                    gTbl.Value = tableName;
                    gOrig.Value = item.Original;
                    glosCmd.ExecuteNonQuery();
                }
            }
        }

        tx.Commit();

        var distinctNewItems = new Dictionary<string, ExtractedItem>(StringComparer.Ordinal);
        foreach (var item in bundle.Items)
            distinctNewItems.TryAdd(item.TextHash, item);

        int addedCount = 0;
        int preservedTranslatedCount = 0;
        int preservedPendingCount = 0;
        var newPendingForTm = new List<ExtractedItem>();

        foreach (var (hash, item) in distinctNewItems)
        {
            if (existingTexts.TryGetValue(hash, out var prev))
            {
                if (prev.Stage is TextStage.Translated or TextStage.Verified)
                    preservedTranslatedCount++;
                else if (prev.Stage == TextStage.Pending)
                    preservedPendingCount++;
            }
            else
            {
                addedCount++;
                if (item.Stage == TextStage.Pending)
                    newPendingForTm.Add(item);
            }
        }

        int obsoleteCount = 0;
        foreach (string oldHash in previousActiveHashes)
        {
            if (!distinctNewItems.ContainsKey(oldHash))
                obsoleteCount++;
        }

        var tmMatches = includeTm
            ? ComputeTmCandidates(newPendingForTm, existingTexts)
            : [];

        return new ExtractionDiffReport(
            AddedCount: addedCount,
            PreservedTranslatedCount: preservedTranslatedCount,
            PreservedPendingCount: preservedPendingCount,
            ObsoleteCount: obsoleteCount,
            TmMatchedCount: tmMatches.Count,
            TmCandidates: tmMatches.Take(30).ToList());
    }

    private static List<TmCandidate> ComputeTmCandidates(
        List<ExtractedItem> newPendingItems,
        Dictionary<string, (string Original, string Translation, TextStage Stage, string PlaceholderSig)> existingTexts)
    {
        if (newPendingItems.Count == 0 || existingTexts.Count == 0)
            return [];

        var pool = new List<(string Original, string Translation, TextStage Stage, string PlaceholderSig, string Normalized, HashSet<string> Bigrams)>();
        var normIndex = new Dictionary<string, List<int>>(StringComparer.Ordinal);

        foreach (var (_, entry) in existingTexts)
        {
            if (entry.Stage is not (TextStage.Translated or TextStage.Verified) || string.IsNullOrWhiteSpace(entry.Translation))
                continue;

            string norm = NormalizeForTm(entry.Original);
            var bigrams = BuildBigrams(norm);
            int idx = pool.Count;
            pool.Add((entry.Original, entry.Translation, entry.Stage, entry.PlaceholderSig, norm, bigrams));

            if (!string.IsNullOrEmpty(norm))
            {
                if (!normIndex.TryGetValue(norm, out var list))
                {
                    list = [];
                    normIndex[norm] = list;
                }
                list.Add(idx);
            }
        }

        if (pool.Count == 0)
            return [];

        var results = new List<TmCandidate>();
        foreach (var item in newPendingItems)
        {
            string norm = NormalizeForTm(item.Original);
            if (string.IsNullOrEmpty(norm))
                continue;

            if (normIndex.TryGetValue(norm, out var exactIndices))
            {
                int? bestExact = exactIndices.FirstOrDefault(i => pool[i].PlaceholderSig == item.PlaceholderSig);
                if (bestExact is int idx && pool[idx].PlaceholderSig == item.PlaceholderSig)
                {
                    var m = pool[idx];
                    results.Add(new TmCandidate(item.TextHash, item.Original, m.Original, m.Translation, 0.98, m.Stage));
                    continue;
                }
            }

            if (norm.Length < 3)
                continue;

            var itemBigrams = BuildBigrams(norm);
            if (itemBigrams.Count == 0)
                continue;

            int minLen = (int)Math.Floor(norm.Length * 0.65);
            int maxLen = (int)Math.Ceiling(norm.Length * 1.50);
            double bestSim = 0.0;
            int bestPoolIdx = -1;

            for (int i = 0; i < pool.Count; i++)
            {
                var cand = pool[i];
                if (cand.PlaceholderSig != item.PlaceholderSig)
                    continue;
                if (cand.Normalized.Length < minLen || cand.Normalized.Length > maxLen || cand.Bigrams.Count == 0)
                    continue;

                int inter = 0;
                foreach (string bg in itemBigrams)
                {
                    if (cand.Bigrams.Contains(bg))
                        inter++;
                }

                double sim = (2.0 * inter) / (itemBigrams.Count + cand.Bigrams.Count);
                if (sim > bestSim)
                {
                    bestSim = sim;
                    bestPoolIdx = i;
                }
            }

            if (bestPoolIdx >= 0 && bestSim >= 0.72)
            {
                var best = pool[bestPoolIdx];
                results.Add(new TmCandidate(
                    item.TextHash,
                    item.Original,
                    best.Original,
                    best.Translation,
                    Math.Round(bestSim, 3),
                    best.Stage));
            }
        }

        results.Sort((a, b) => b.Similarity.CompareTo(a.Similarity));
        return results;
    }

    private static string NormalizeForTm(string text)
    {
        if (string.IsNullOrEmpty(text))
            return string.Empty;

        var sb = new System.Text.StringBuilder(text.Length);
        foreach (char ch in text)
        {
            if (char.IsWhiteSpace(ch))
                continue;
            if ("。！？…、,.!?「」『』()（）【】[]・".Contains(ch))
                continue;
            sb.Append(ch);
        }
        return sb.ToString();
    }

    private static HashSet<string> BuildBigrams(string norm)
    {
        var set = new HashSet<string>(StringComparer.Ordinal);
        if (norm.Length < 2)
        {
            if (norm.Length == 1) set.Add(norm);
            return set;
        }
        for (int i = 0; i < norm.Length - 1; i++)
            set.Add(norm.Substring(i, 2));
        return set;
    }

    private static bool TryExtractGlossaryTable(string csvField, string original, out string tableName)
    {
        tableName = string.Empty;
        if (string.IsNullOrWhiteSpace(original) || original.Length > 24)
            return false;

        int colon = csvField.IndexOf(':');
        string prefix = (colon >= 0 ? csvField[..colon] : csvField).ToUpperInvariant();
        if (prefix == "GAMEBASE")
            return false;

        if (prefix == "CHARA")
        {
            if (!csvField.EndsWith(":NAME", StringComparison.OrdinalIgnoreCase) &&
                !csvField.EndsWith(":CALLNAME", StringComparison.OrdinalIgnoreCase))
                return false;
        }

        tableName = prefix;
        return true;
    }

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
            firstBlock ??= reader.IsDBNull(7) ? null : reader.GetString(7);

            var branch = JsonSerializer.Deserialize<string[]>(reader.GetString(4)) ?? [];
            string? csvField = reader.IsDBNull(5) ? null : reader.GetString(5);

            items.Add(new AgentWorkItem(
                Hash: hash,
                Original: orig,
                BranchPath: branch,
                CsvField: csvField,
                CommandKind: commandKind,
                RelFile: relFile,
                FuncName: funcName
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

    public CommitReport CommitTranslations(
        IEnumerable<AgentCommitItem> commits,
        bool strict = true,
        bool checkGlossary = true)
    {
        var commitList = commits as IReadOnlyList<AgentCommitItem> ?? commits.ToList();
        int accepted = 0;
        int propagated = 0;
        var rejections = new List<CommitRejection>();
        var warnings = new List<LintIssue>();

        List<GlossaryHint>? glossaryHints = null;
        if (checkGlossary && commitList.Any(c => c.Stage != TextStage.Ignored && !string.IsNullOrWhiteSpace(c.Translation)))
        {
            glossaryHints = GetGlossaryEntries(onlyTranslated: true, limit: 2000)
                .Select(e => new GlossaryHint(e.Table, e.Original, e.Translation))
                .ToList();
        }

        using var tx = _conn.BeginTransaction();
        using var checkCmd = _conn.CreateCommand();
        checkCmd.Transaction = tx;
        checkCmd.CommandText = """
            SELECT t.original, t.placeholder_sig,
                   COALESCE((SELECT o.command_kind FROM occurrences o WHERE o.text_hash = t.text_hash ORDER BY o.id LIMIT 1), ''),
                   COALESCE((SELECT o.rel_file FROM occurrences o WHERE o.text_hash = t.text_hash ORDER BY o.id LIMIT 1), ''),
                   COALESCE((SELECT o.func_name FROM occurrences o WHERE o.text_hash = t.text_hash ORDER BY o.id LIMIT 1), ''),
                   COALESCE((SELECT o.line_no FROM occurrences o WHERE o.text_hash = t.text_hash ORDER BY o.id LIMIT 1), 0)
            FROM texts t
            WHERE t.text_hash = $h;
            """;
        var pCheckH = checkCmd.Parameters.Add("$h", SqliteType.Text);

        using var updCmd = _conn.CreateCommand();
        updCmd.Transaction = tx;
        updCmd.CommandText = """
            UPDATE texts SET translation = $tr, stage = $st, updated_utc = $utc
            WHERE text_hash = $h;
            """;
        var pTr = updCmd.Parameters.Add("$tr", SqliteType.Text);
        var pSt = updCmd.Parameters.Add("$st", SqliteType.Integer);
        var pUtc = updCmd.Parameters.Add("$utc", SqliteType.Text);
        var pH = updCmd.Parameters.Add("$h", SqliteType.Text);

        using var cntCmd = _conn.CreateCommand();
        cntCmd.Transaction = tx;
        cntCmd.CommandText = "SELECT COUNT(*) FROM occurrences WHERE text_hash = $h;";
        var pCntH = cntCmd.Parameters.Add("$h", SqliteType.Text);

        using var syncGlosCmd = _conn.CreateCommand();
        syncGlosCmd.Transaction = tx;
        syncGlosCmd.CommandText = """
            UPDATE glossary
            SET translation = $tr
            WHERE original = (SELECT original FROM texts WHERE text_hash = $h)
              AND (translation = '' OR verified = 0);
            """;
        var sgTr = syncGlosCmd.Parameters.Add("$tr", SqliteType.Text);
        var sgH = syncGlosCmd.Parameters.Add("$h", SqliteType.Text);

        using var glosTableCmd = _conn.CreateCommand();
        glosTableCmd.Transaction = tx;
        glosTableCmd.CommandText = "SELECT table_name FROM glossary WHERE original = $o;";
        var pGtO = glosTableCmd.Parameters.Add("$o", SqliteType.Text);

        string now = DateTime.UtcNow.ToString("O");
        foreach (var item in commitList)
        {
            pCheckH.Value = item.Hash;
            string? origText = null;
            string expectedSig = string.Empty;
            string cmdKind = string.Empty;
            string relFile = string.Empty;
            string funcName = string.Empty;
            int lineNo = 0;
            using (var r = checkCmd.ExecuteReader())
            {
                if (r.Read())
                {
                    origText = r.GetString(0);
                    expectedSig = r.GetString(1);
                    cmdKind = r.GetString(2);
                    relFile = r.GetString(3);
                    funcName = r.GetString(4);
                    lineNo = r.GetInt32(5);
                }
            }
            if (origText is null)
            {
                rejections.Add(new CommitRejection(item.Hash, "text_hash not found"));
                continue;
            }

            if (strict && item.Stage != TextStage.Ignored)
            {
                var commitIssues = TranslationLinter.ValidateCommit(
                    origText,
                    item.Translation,
                    cmdKind,
                    expectedSig,
                    item.Hash,
                    string.IsNullOrEmpty(relFile) ? null : relFile,
                    string.IsNullOrEmpty(funcName) ? null : funcName,
                    lineNo);
                var firstError = commitIssues.FirstOrDefault(i => i.Severity == LintSeverity.Error);
                if (firstError is not null)
                {
                    rejections.Add(new CommitRejection(
                        item.Hash,
                        $"{firstError.Code}: {firstError.Message}",
                        firstError.RelFile,
                        firstError.FuncName,
                        firstError.LineNo,
                        firstError.CommandKind,
                        firstError.Hint));
                    continue;
                }
            }

            pTr.Value = item.Translation;
            pSt.Value = (int)item.Stage;
            pUtc.Value = now;
            pH.Value = item.Hash;
            updCmd.ExecuteNonQuery();
            accepted++;

            pCntH.Value = item.Hash;
            propagated += Convert.ToInt32(cntCmd.ExecuteScalar());

            if (item.Stage >= TextStage.Translated && !string.IsNullOrWhiteSpace(item.Translation))
            {
                sgTr.Value = item.Translation;
                sgH.Value = item.Hash;
                int synced = syncGlosCmd.ExecuteNonQuery();
                if (synced > 0 && glossaryHints is not null)
                {
                    pGtO.Value = origText;
                    var tables = new List<string>();
                    using (var gr = glosTableCmd.ExecuteReader())
                    {
                        while (gr.Read())
                        {
                            tables.Add(gr.GetString(0));
                        }
                    }
                    glossaryHints.RemoveAll(h => string.Equals(h.Original, origText, StringComparison.Ordinal));
                    foreach (var tbl in tables)
                    {
                        glossaryHints.Add(new GlossaryHint(tbl, origText, item.Translation));
                    }
                }
            }

            if (glossaryHints is { Count: > 0 }
                && item.Stage != TextStage.Ignored
                && !string.IsNullOrWhiteSpace(item.Translation))
            {
                warnings.AddRange(TranslationLinter.CheckGlossaryConsistency(
                    origText,
                    item.Translation,
                    glossaryHints,
                    cmdKind,
                    item.Hash,
                    string.IsNullOrEmpty(relFile) ? null : relFile,
                    string.IsNullOrEmpty(funcName) ? null : funcName,
                    lineNo));
            }
        }

        tx.Commit();
        return new CommitReport(accepted, rejections.Count, propagated, rejections, warnings);
    }

    public HashSet<string> GetTranslatedHashes(IEnumerable<string> hashes)
    {
        var result = new HashSet<string>(StringComparer.Ordinal);
        var distinct = hashes.Where(h => !string.IsNullOrWhiteSpace(h)).Distinct(StringComparer.Ordinal).ToList();
        if (distinct.Count == 0)
            return result;

        for (int i = 0; i < distinct.Count; i += 500)
        {
            var batch = distinct.Skip(i).Take(500).ToList();
            using var cmd = _conn.CreateCommand();
            var paramNames = new List<string>(batch.Count);
            for (int j = 0; j < batch.Count; j++)
            {
                string pName = $"@h{j}";
                paramNames.Add(pName);
                cmd.Parameters.AddWithValue(pName, batch[j]);
            }
            cmd.CommandText = $"SELECT text_hash FROM texts WHERE stage >= {(int)TextStage.Translated} AND text_hash IN ({string.Join(",", paramNames)});";
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                result.Add(reader.GetString(0));
            }
        }

        return result;
    }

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
            format = "eratrans-runtime-overlay",
            entryCount = globalStrings.Count,
            globalStrings
        };
        string json = JsonSerializer.Serialize(payload, AgentTranslationDefaults.JsonOpts);
        File.WriteAllText(outPath, json);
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

    public int UpsertGlossaryEntries(IEnumerable<GlossaryEntry> entries)
    {
        int count = 0;
        using var tx = _conn.BeginTransaction();
        using var cmd = _conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            INSERT INTO glossary(table_name, original, translation, verified)
            VALUES ($tbl, $orig, $tr, $ver)
            ON CONFLICT(table_name, original) DO UPDATE SET
                translation = excluded.translation,
                verified = MAX(glossary.verified, excluded.verified);
            """;
        var pTbl = cmd.Parameters.Add("$tbl", SqliteType.Text);
        var pOrig = cmd.Parameters.Add("$orig", SqliteType.Text);
        var pTr = cmd.Parameters.Add("$tr", SqliteType.Text);
        var pVer = cmd.Parameters.Add("$ver", SqliteType.Integer);

        foreach (var e in entries)
        {
            if (string.IsNullOrWhiteSpace(e.Table) || string.IsNullOrWhiteSpace(e.Original))
                continue;
            pTbl.Value = e.Table.Trim().ToUpperInvariant();
            pOrig.Value = e.Original.Trim();
            pTr.Value = e.Translation.Trim();
            pVer.Value = e.Verified ? 1 : 0;
            cmd.ExecuteNonQuery();
            count++;
        }

        tx.Commit();
        return count;
    }

    public IReadOnlyList<GlossaryEntry> GetGlossaryEntries(string? tableFilter = null, bool onlyTranslated = false, int limit = 200)
    {
        using var cmd = _conn.CreateCommand();
        var conditions = new List<string>();
        if (!string.IsNullOrWhiteSpace(tableFilter))
        {
            conditions.Add("table_name = $tbl");
            cmd.Parameters.AddWithValue("$tbl", tableFilter.Trim().ToUpperInvariant());
        }
        if (onlyTranslated)
        {
            conditions.Add("translation != ''");
        }

        string where = conditions.Count > 0 ? "WHERE " + string.Join(" AND ", conditions) : "";
        cmd.CommandText = $"""
            SELECT table_name, original, translation, verified
            FROM glossary
            {where}
            ORDER BY verified DESC, table_name, LENGTH(original) DESC, original
            LIMIT $limit;
            """;
        cmd.Parameters.AddWithValue("$limit", Math.Clamp(limit, 1, 2000));

        var list = new List<GlossaryEntry>();
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            list.Add(new GlossaryEntry(
                Table: reader.GetString(0),
                Original: reader.GetString(1),
                Translation: reader.GetString(2),
                Verified: reader.GetInt32(3) != 0
            ));
        }
        return list;
    }

    private IReadOnlyList<GlossaryHint> MatchGlossaryHints(IReadOnlyList<AgentWorkItem> items, int maxHints = 40)
    {
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = """
            SELECT table_name, original, translation
            FROM glossary
            WHERE translation != ''
            ORDER BY verified DESC, LENGTH(original) DESC, table_name;
            """;

        var corpus = new List<string>(items.Count * 2);
        foreach (var item in items)
        {
            corpus.Add(item.Original);
            if (item.BranchPath.Count > 0)
                corpus.Add(string.Join(" ", item.BranchPath));
        }

        var hints = new List<GlossaryHint>();
        var seen = new HashSet<(string, string)>();
        using var reader = cmd.ExecuteReader();
        while (reader.Read() && hints.Count < maxHints)
        {
            string tbl = reader.GetString(0);
            string orig = reader.GetString(1);
            string tr = reader.GetString(2);

            if (!seen.Add((tbl, orig)))
                continue;

            bool matched = false;
            for (int i = 0; i < corpus.Count; i++)
            {
                if (corpus[i].Contains(orig, StringComparison.Ordinal))
                {
                    matched = true;
                    break;
                }
            }

            if (matched)
                hints.Add(new GlossaryHint(tbl, orig, tr));
        }

        return hints;
    }


    public LintReport LintTranslations(
        int maxPrintCWidth = TranslationLinter.DefaultMaxPrintCWidth,
        int maxIssues = 200)
    {
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = """
            SELECT t.text_hash, t.original, t.translation,
                   o.rel_file, o.func_name, o.line_no, o.command_kind
            FROM occurrences o
            JOIN texts t ON t.text_hash = o.text_hash
            WHERE t.stage >= 1 AND t.translation != ''
            ORDER BY t.tier, o.rel_file, o.line_no, o.span_start;
            """;

        var glossaryHints = GetGlossaryEntries(onlyTranslated: true, limit: 2000)
            .Select(e => new GlossaryHint(e.Table, e.Original, e.Translation))
            .ToList();

        int checkedCount = 0;
        int errorCount = 0;
        int warningCount = 0;
        var issues = new List<LintIssue>();

        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            checkedCount++;
            string hash = reader.GetString(0);
            string orig = reader.GetString(1);
            string trans = reader.GetString(2);
            string relFile = reader.GetString(3);
            string funcName = reader.GetString(4);
            int lineNo = reader.GetInt32(5);
            string cmdKind = reader.GetString(6);

            var found = TranslationLinter.LintOccurrence(
                orig, trans, cmdKind, maxPrintCWidth, hash, relFile, funcName, lineNo, glossaryHints);

            foreach (var issue in found)
            {
                if (issue.Severity == LintSeverity.Error) errorCount++;
                else warningCount++;

                if (issues.Count < maxIssues)
                    issues.Add(issue);
            }
        }

        return new LintReport(checkedCount, errorCount, warningCount, issues);
    }

    public (string BatchId, AgentWorkChunk Chunk, IReadOnlyList<IrBatchItem> Items)? LeaseNextIrBatch(
        TranslationTier tier,
        int maxChars,
        int maxEntries,
        bool? csvOnly,
        string? filePrefix,
        int leaseSeconds,
        Func<AgentWorkChunk, IReadOnlyList<IrBatchItem>> itemMapper,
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

            var mappedItems = itemMapper(chunk);
            string batchId = $"b_{Guid.NewGuid():N}"[..16];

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
            var occWhere = new List<string> { "o.text_hash = t.text_hash" };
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
            where.Add($"EXISTS (SELECT 1 FROM occurrences o WHERE {string.Join(" AND ", occWhere)})");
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
        cmd.Parameters.AddWithValue("$now", nowIso);

        cmd.CommandText = $"""
            SELECT DISTINCT o.rel_file, t.text_hash, t.stage, t.char_len,
                   CASE WHEN EXISTS (
                       SELECT 1 FROM ir_batch_items bi
                       JOIN ir_batches b ON b.batch_id = bi.batch_id
                       WHERE bi.text_hash = t.text_hash
                         AND b.status = 'leased'
                         AND b.leased_until >= $now
                   ) THEN 1 ELSE 0 END AS is_leased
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
                set.Add((
                    r.GetString(1),
                    (TextStage)r.GetInt32(2),
                    r.GetInt32(3),
                    r.GetInt32(4) != 0));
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

    public void Dispose() => _conn.Dispose();
}
