using System.Text.Json;
using EraLoc.Core.Models;
using EraLoc.Core.Text;
using EraLoc.Core.Validation;
using Microsoft.Data.Sqlite;

namespace EraLoc.Store;

public sealed partial class SqliteStore
{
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

        if (bundle.Diagnostics is not null)
        {
            using var metaCmd = _conn.CreateCommand();
            metaCmd.Transaction = tx;
            metaCmd.CommandText = """
                INSERT INTO meta(key, value)
                VALUES ('extraction_diagnostics', $val)
                ON CONFLICT(key) DO UPDATE SET value = excluded.value;
                """;
            metaCmd.Parameters.AddWithValue("$val", JsonSerializer.Serialize(bundle.Diagnostics, AgentTranslationDefaults.JsonOpts));
            metaCmd.ExecuteNonQuery();
        }

        if (bundle.SymbolLinkageSites is not null)
        {
            using (var delSls = _conn.CreateCommand())
            {
                delSls.Transaction = tx;
                delSls.CommandText = "DELETE FROM symbol_linkage_sites;";
                delSls.ExecuteNonQuery();
            }

            using (var slsCmd = _conn.CreateCommand())
            {
                slsCmd.Transaction = tx;
                slsCmd.CommandText = """
                    INSERT INTO symbol_linkage_sites(rel_file, line_no, kind, target_key, original_text, allow_unquoted)
                    VALUES ($rf, $ln, $k, $tk, $ot, $au);
                    """;
                var pRf = slsCmd.Parameters.Add("$rf", SqliteType.Text);
                var pLn = slsCmd.Parameters.Add("$ln", SqliteType.Integer);
                var pK = slsCmd.Parameters.Add("$k", SqliteType.Integer);
                var pTk = slsCmd.Parameters.Add("$tk", SqliteType.Text);
                var pOt = slsCmd.Parameters.Add("$ot", SqliteType.Text);
                var pAu = slsCmd.Parameters.Add("$au", SqliteType.Integer);

                foreach (var site in bundle.SymbolLinkageSites)
                {
                    pRf.Value = site.RelFile;
                    pLn.Value = site.LineNo;
                    pK.Value = (int)site.Kind;
                    pTk.Value = site.TargetKey;
                    pOt.Value = (object?)site.OriginalText ?? DBNull.Value;
                    pAu.Value = site.AllowUnquotedAssign ? 1 : 0;
                    slsCmd.ExecuteNonQuery();
                }
            }

            using var slsMetaCmd = _conn.CreateCommand();
            slsMetaCmd.Transaction = tx;
            slsMetaCmd.CommandText = """
                INSERT INTO meta(key, value)
                VALUES ('symbol_linkage_persisted', '1')
                ON CONFLICT(key) DO UPDATE SET value = excluded.value;
                """;
            slsMetaCmd.ExecuteNonQuery();
        }

        if (bundle.BaselineDiagnostics is not null)
        {
            using (var delBd = _conn.CreateCommand())
            {
                delBd.Transaction = tx;
                delBd.CommandText = "DELETE FROM baseline_diagnostics;";
                delBd.ExecuteNonQuery();
            }

            using (var bdCmd = _conn.CreateCommand())
            {
                bdCmd.Transaction = tx;
                bdCmd.CommandText = """
                    INSERT INTO baseline_diagnostics(level, rel_file, line_no, message)
                    VALUES ($lvl, $rf, $ln, $msg);
                    """;
                var pLvl = bdCmd.Parameters.Add("$lvl", SqliteType.Integer);
                var pRf = bdCmd.Parameters.Add("$rf", SqliteType.Text);
                var pLn = bdCmd.Parameters.Add("$ln", SqliteType.Integer);
                var pMsg = bdCmd.Parameters.Add("$msg", SqliteType.Text);

                foreach (var d in bundle.BaselineDiagnostics)
                {
                    pLvl.Value = d.Level;
                    pRf.Value = d.RelFile;
                    pLn.Value = d.LineNo;
                    pMsg.Value = d.Message;
                    bdCmd.ExecuteNonQuery();
                }
            }

            using var bdMetaCmd = _conn.CreateCommand();
            bdMetaCmd.Transaction = tx;
            bdMetaCmd.CommandText = """
                INSERT INTO meta(key, value)
                VALUES ('baseline_diagnostics_persisted', '1')
                ON CONFLICT(key) DO UPDATE SET value = excluded.value;
                """;
            bdMetaCmd.ExecuteNonQuery();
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

        var pool = new List<(string Original, string Translation, TextStage Stage, string PlaceholderSig, int NormLen, int BigramCount)>();
        var normIndex = new Dictionary<string, List<int>>(StringComparer.Ordinal);
        var bigramIndex = new Dictionary<string, List<int>>(StringComparer.Ordinal);

        foreach (var (_, entry) in existingTexts)
        {
            if (entry.Stage is not (TextStage.Translated or TextStage.Verified) || string.IsNullOrWhiteSpace(entry.Translation))
                continue;

            string norm = NormalizeForTm(entry.Original);
            var bigrams = BuildBigrams(norm);
            int idx = pool.Count;
            pool.Add((entry.Original, entry.Translation, entry.Stage, entry.PlaceholderSig, norm.Length, bigrams.Count));

            if (!string.IsNullOrEmpty(norm))
            {
                if (!normIndex.TryGetValue(norm, out var list))
                {
                    list = [];
                    normIndex[norm] = list;
                }
                list.Add(idx);

                if (norm.Length >= 3)
                {
                    foreach (string bg in bigrams)
                    {
                        if (!bigramIndex.TryGetValue(bg, out var postings))
                        {
                            postings = [];
                            bigramIndex[bg] = postings;
                        }
                        postings.Add(idx);
                    }
                }
            }
        }

        if (pool.Count == 0)
            return [];

        var counts = new int[pool.Count];
        var seenStamp = new int[pool.Count];
        int stamp = 0;
        var candidates = new List<int>();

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
            // 2 * inter / (|A| + |B|) >= 0.72 and |B| >= inter => inter >= ceil(0.5625 * |A|)
            int minInter = Math.Max(1, (int)Math.Ceiling(0.5625 * itemBigrams.Count));

            stamp++;
            candidates.Clear();

            foreach (string bg in itemBigrams)
            {
                if (!bigramIndex.TryGetValue(bg, out var postings))
                    continue;

                for (int p = 0; p < postings.Count; p++)
                {
                    int idx = postings[p];
                    if (seenStamp[idx] != stamp)
                    {
                        seenStamp[idx] = stamp;
                        counts[idx] = 1;
                        if (minInter == 1)
                            candidates.Add(idx);
                    }
                    else
                    {
                        int c = ++counts[idx];
                        if (c == minInter)
                            candidates.Add(idx);
                    }
                }
            }

            double bestSim = 0.0;
            int bestPoolIdx = -1;

            for (int k = 0; k < candidates.Count; k++)
            {
                int idx = candidates[k];
                var cand = pool[idx];
                if (cand.PlaceholderSig != item.PlaceholderSig)
                    continue;
                if (cand.NormLen < minLen || cand.NormLen > maxLen || cand.BigramCount == 0)
                    continue;

                double sim = (2.0 * counts[idx]) / (itemBigrams.Count + cand.BigramCount);
                if (sim > bestSim || (sim == bestSim && (bestPoolIdx < 0 || idx < bestPoolIdx)))
                {
                    bestSim = sim;
                    bestPoolIdx = idx;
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

    public bool HasPersistedSymbolLinkageSites()
    {
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = "SELECT value FROM meta WHERE key = 'symbol_linkage_persisted' LIMIT 1;";
        return string.Equals(cmd.ExecuteScalar() as string, "1", StringComparison.Ordinal);
    }

    public bool HasPersistedBaselineDiagnostics()
    {
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = "SELECT value FROM meta WHERE key = 'baseline_diagnostics_persisted' LIMIT 1;";
        return string.Equals(cmd.ExecuteScalar() as string, "1", StringComparison.Ordinal);
    }

    public IReadOnlyList<BaselineDiagnostic> GetBaselineDiagnostics()
    {
        var list = new List<BaselineDiagnostic>();
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = """
            SELECT level, rel_file, line_no, message
            FROM baseline_diagnostics
            ORDER BY id;
            """;
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            list.Add(new BaselineDiagnostic(
                Level: r.GetInt32(0),
                RelFile: r.GetString(1),
                LineNo: r.GetInt32(2),
                Message: r.GetString(3)));
        }
        return list;
    }

    public IReadOnlyList<SymbolLinkageSite> GetSymbolLinkageSites()
    {
        var list = new List<SymbolLinkageSite>();
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = """
            SELECT rel_file, line_no, kind, target_key, original_text, allow_unquoted
            FROM symbol_linkage_sites
            ORDER BY rel_file, line_no, id;
            """;
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            list.Add(new SymbolLinkageSite(
                RelFile: r.GetString(0),
                LineNo: r.GetInt32(1),
                Kind: (SymbolLinkageKind)r.GetInt32(2),
                TargetKey: r.GetString(3),
                OriginalText: r.IsDBNull(4) ? null : r.GetString(4),
                AllowUnquotedAssign: r.GetInt32(5) != 0));
        }
        return list;
    }

}
