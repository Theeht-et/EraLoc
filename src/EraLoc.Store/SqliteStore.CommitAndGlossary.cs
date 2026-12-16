using System.Text.Json;
using EraLoc.Core.Models;
using EraLoc.Core.Text;
using EraLoc.Core.Validation;
using Microsoft.Data.Sqlite;

namespace EraLoc.Store;

public sealed partial class SqliteStore
{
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
            glossaryHints = GetGlossaryEntries(onlyTranslated: true, limit: 20000)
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

    public int UpsertGlossaryEntries(IEnumerable<GlossaryEntry> entries, bool syncPending = false)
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

        using var syncTextsCmd = _conn.CreateCommand();
        syncTextsCmd.Transaction = tx;
        syncTextsCmd.CommandText = """
            UPDATE texts
            SET translation = $tr,
                stage = CASE
                    WHEN $ver = 1 THEN 2
                    WHEN stage = -1 THEN -1
                    ELSE 1
                END,
                updated_utc = $utc
            WHERE original = $orig
              AND (stage >= 1 OR ($syncPending = 1 AND stage = 0))
              AND EXISTS (
                  SELECT 1 FROM occurrences o
                  WHERE o.text_hash = texts.text_hash
                    AND o.command_kind = 'CSV'
              );
            """;
        var stTr = syncTextsCmd.Parameters.Add("$tr", SqliteType.Text);
        var stVer = syncTextsCmd.Parameters.Add("$ver", SqliteType.Integer);
        var stUtc = syncTextsCmd.Parameters.Add("$utc", SqliteType.Text);
        var stOrig = syncTextsCmd.Parameters.Add("$orig", SqliteType.Text);
        var stSyncPending = syncTextsCmd.Parameters.Add("$syncPending", SqliteType.Integer);
        stSyncPending.Value = syncPending ? 1 : 0;

        string now = DateTime.UtcNow.ToString("O");
        foreach (var e in entries)
        {
            if (string.IsNullOrWhiteSpace(e.Table) || string.IsNullOrWhiteSpace(e.Original))
                continue;
            string orig = e.Original.Trim();
            string tr = e.Translation.Trim();
            int ver = e.Verified ? 1 : 0;

            pTbl.Value = e.Table.Trim().ToUpperInvariant();
            pOrig.Value = orig;
            pTr.Value = tr;
            pVer.Value = ver;
            cmd.ExecuteNonQuery();
            count++;

            if (!string.IsNullOrEmpty(tr))
            {
                stTr.Value = tr;
                stVer.Value = ver;
                stUtc.Value = now;
                stOrig.Value = orig;
                syncTextsCmd.ExecuteNonQuery();
            }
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
        cmd.Parameters.AddWithValue("$limit", Math.Clamp(limit, 1, 20000));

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
        int maxIssues = 200,
        bool includeFormatChecks = true,
        bool includeGlossaryChecks = true)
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

        var glossaryHints = includeGlossaryChecks
            ? GetGlossaryEntries(onlyTranslated: true, limit: 20000)
                .Select(e => new GlossaryHint(e.Table, e.Original, e.Translation))
                .ToList()
            : [];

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
                orig, trans, cmdKind, maxPrintCWidth, hash, relFile, funcName, lineNo, glossaryHints,
                includeFormatChecks, includeGlossaryChecks);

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

    public BuiltinGlossarySeedReport SeedBuiltinGlossary(
        IReadOnlyDictionary<string, string> exactMap,
        bool syncPendingCsv = true,
        bool syncPendingExact = true)
    {
        if (exactMap.Count == 0)
            return new BuiltinGlossarySeedReport(0, 0, 0);

        int glossaryUpdated = 0;
        int textsPreTranslated = 0;
        int skippedExisting = 0;

        using var tx = _conn.BeginTransaction();

        // 1. Update extracted glossary rows (excluding CHARA character names and already verified/translated rows)
        var glossaryUpdates = new List<(string Table, string Original, string Translation)>();
        using (var gReadCmd = _conn.CreateCommand())
        {
            gReadCmd.Transaction = tx;
            gReadCmd.CommandText = """
                SELECT table_name, original, translation, verified
                FROM glossary
                WHERE UPPER(table_name) <> 'CHARA';
                """;
            using var r = gReadCmd.ExecuteReader();
            while (r.Read())
            {
                string tbl = r.GetString(0);
                string orig = r.GetString(1);
                string curTr = r.GetString(2);
                int verified = r.GetInt32(3);

                if (!exactMap.TryGetValue(orig, out string? builtinTr) || string.IsNullOrWhiteSpace(builtinTr))
                    continue;

                if (verified == 1 || !string.IsNullOrWhiteSpace(curTr))
                {
                    skippedExisting++;
                    continue;
                }

                glossaryUpdates.Add((tbl, orig, builtinTr));
            }
        }

        if (glossaryUpdates.Count > 0)
        {
            using var gUpdCmd = _conn.CreateCommand();
            gUpdCmd.Transaction = tx;
            gUpdCmd.CommandText = """
                UPDATE glossary
                SET translation = $tr
                WHERE table_name = $tbl
                  AND original = $orig
                  AND (translation = '' AND verified = 0);
                """;
            var pTr = gUpdCmd.Parameters.Add("$tr", SqliteType.Text);
            var pTbl = gUpdCmd.Parameters.Add("$tbl", SqliteType.Text);
            var pOrig = gUpdCmd.Parameters.Add("$orig", SqliteType.Text);

            foreach (var (tbl, orig, tr) in glossaryUpdates)
            {
                pTr.Value = tr;
                pTbl.Value = tbl;
                pOrig.Value = orig;
                glossaryUpdated += gUpdCmd.ExecuteNonQuery();
            }
        }

        // 2. Pre-translate Pending texts whose full original text matches the built-in glossary
        if (syncPendingCsv || syncPendingExact)
        {
            var pendingMatches = new List<(string Hash, string Translation)>();
            using (var tReadCmd = _conn.CreateCommand())
            {
                tReadCmd.Transaction = tx;
                tReadCmd.CommandText = """
                    SELECT t.text_hash,
                           t.original,
                           t.stage,
                           MAX(CASE WHEN o.command_kind = 'CSV' AND UPPER(COALESCE(o.csv_field, '')) NOT LIKE 'CHARA:%' THEN 1 ELSE 0 END) AS is_csv,
                           MAX(CASE WHEN UPPER(COALESCE(o.csv_field, '')) LIKE 'CHARA:%' THEN 1 ELSE 0 END) AS is_chara_csv,
                           COALESCE(MIN(o.command_kind), '') AS cmd_kind,
                           COALESCE(MIN(o.rel_file), '') AS rel_file,
                           COALESCE(MIN(o.func_name), '') AS func_name,
                           COALESCE(MIN(o.line_no), 0) AS line_no
                    FROM texts t
                    LEFT JOIN occurrences o ON o.text_hash = t.text_hash
                    WHERE t.placeholder_sig = ''
                    GROUP BY t.text_hash;
                    """;
                using var r = tReadCmd.ExecuteReader();
                while (r.Read())
                {
                    string hash = r.GetString(0);
                    string orig = r.GetString(1);
                    int stage = r.GetInt32(2);
                    bool isCsv = r.GetInt32(3) == 1;
                    bool isCharaCsv = r.GetInt32(4) == 1;
                    string cmdKind = r.GetString(5);
                    string relFile = r.GetString(6);
                    string funcName = r.GetString(7);
                    int lineNo = r.GetInt32(8);

                    if (isCharaCsv)
                        continue;

                    if (!exactMap.TryGetValue(orig, out string? builtinTr) || string.IsNullOrWhiteSpace(builtinTr))
                        continue;

                    if (stage != (int)TextStage.Pending)
                    {
                        skippedExisting++;
                        continue;
                    }

                    if ((isCsv && !syncPendingCsv) || (!isCsv && !syncPendingExact))
                        continue;

                    var issues = TranslationLinter.LintOccurrence(
                        orig, builtinTr, cmdKind, TranslationLinter.DefaultMaxPrintCWidth, hash, relFile, funcName, lineNo);
                    if (issues.Any(i => i.Severity == LintSeverity.Error))
                        continue;

                    pendingMatches.Add((hash, builtinTr));
                }
            }

            if (pendingMatches.Count > 0)
            {
                string now = DateTime.UtcNow.ToString("O");
                using var tUpdCmd = _conn.CreateCommand();
                tUpdCmd.Transaction = tx;
                tUpdCmd.CommandText = """
                    UPDATE texts
                    SET translation = $tr,
                        stage = 1,
                        updated_utc = $utc
                    WHERE text_hash = $h
                      AND stage = 0;
                    """;
                var pTr = tUpdCmd.Parameters.Add("$tr", SqliteType.Text);
                var pUtc = tUpdCmd.Parameters.Add("$utc", SqliteType.Text);
                var pHash = tUpdCmd.Parameters.Add("$h", SqliteType.Text);
                pUtc.Value = now;

                foreach (var (hash, tr) in pendingMatches)
                {
                    pTr.Value = tr;
                    pHash.Value = hash;
                    textsPreTranslated += tUpdCmd.ExecuteNonQuery();
                }
            }
        }

        tx.Commit();
        return new BuiltinGlossarySeedReport(glossaryUpdated, textsPreTranslated, skippedExisting);
    }

    public int SyncGlossaryToPendingTexts()
    {
        var glossaryByOrig = new Dictionary<string, (string Translation, int Verified)>(StringComparer.Ordinal);
        var ambiguous = new HashSet<string>(StringComparer.Ordinal);

        using (var gCmd = _conn.CreateCommand())
        {
            gCmd.CommandText = """
                SELECT original, translation, verified
                FROM glossary
                WHERE TRIM(translation) <> ''
                ORDER BY verified DESC;
                """;
            using var r = gCmd.ExecuteReader();
            while (r.Read())
            {
                string orig = r.GetString(0);
                string tr = r.GetString(1).Trim();
                int ver = r.GetInt32(2);
                if (string.IsNullOrEmpty(orig) || string.IsNullOrEmpty(tr) || ambiguous.Contains(orig))
                    continue;

                if (glossaryByOrig.TryGetValue(orig, out var existing))
                {
                    if (!string.Equals(existing.Translation, tr, StringComparison.Ordinal))
                    {
                        // Verified entry wins over unverified; conflicting entries at same level are ambiguous
                        if (existing.Verified > ver)
                            continue;
                        glossaryByOrig.Remove(orig);
                        ambiguous.Add(orig);
                    }
                }
                else
                {
                    glossaryByOrig[orig] = (tr, ver);
                }
            }
        }

        if (glossaryByOrig.Count == 0)
            return 0;

        var pendingMatches = new List<(string Hash, string Translation, int TargetStage)>();
        using (var tCmd = _conn.CreateCommand())
        {
            tCmd.CommandText = """
                SELECT t.text_hash,
                       t.original,
                       COALESCE(MIN(o.command_kind), '') AS cmd_kind,
                       COALESCE(MIN(o.rel_file), '') AS rel_file,
                       COALESCE(MIN(o.func_name), '') AS func_name,
                       COALESCE(MIN(o.line_no), 0) AS line_no
                FROM texts t
                LEFT JOIN occurrences o ON o.text_hash = t.text_hash
                WHERE t.stage = 0 AND t.placeholder_sig = ''
                GROUP BY t.text_hash;
                """;
            using var r = tCmd.ExecuteReader();
            while (r.Read())
            {
                string hash = r.GetString(0);
                string orig = r.GetString(1);
                if (!glossaryByOrig.TryGetValue(orig, out var entry))
                    continue;

                string cmdKind = r.GetString(2);
                string relFile = r.GetString(3);
                string funcName = r.GetString(4);
                int lineNo = r.GetInt32(5);

                var issues = TranslationLinter.LintOccurrence(
                    orig, entry.Translation, cmdKind, TranslationLinter.DefaultMaxPrintCWidth, hash, relFile, funcName, lineNo);
                if (issues.Any(i => i.Severity == LintSeverity.Error))
                    continue;

                pendingMatches.Add((hash, entry.Translation, entry.Verified == 1 ? (int)TextStage.Verified : (int)TextStage.Translated));
            }
        }

        if (pendingMatches.Count == 0)
            return 0;

        int updated = 0;
        string now = DateTime.UtcNow.ToString("O");
        using var tx = _conn.BeginTransaction();
        using var upd = _conn.CreateCommand();
        upd.Transaction = tx;
        upd.CommandText = """
            UPDATE texts
            SET translation = $tr,
                stage = $st,
                updated_utc = $utc
            WHERE text_hash = $h
              AND stage = 0;
            """;
        var pTr = upd.Parameters.Add("$tr", SqliteType.Text);
        var pSt = upd.Parameters.Add("$st", SqliteType.Integer);
        var pUtc = upd.Parameters.Add("$utc", SqliteType.Text);
        var pHash = upd.Parameters.Add("$h", SqliteType.Text);
        pUtc.Value = now;

        foreach (var (hash, tr, st) in pendingMatches)
        {
            pTr.Value = tr;
            pSt.Value = st;
            pHash.Value = hash;
            updated += upd.ExecuteNonQuery();
        }
        tx.Commit();
        return updated;
    }
}
