using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using EraLoc.Core.Models;
using EraLoc.Core.Text;
using EraLoc.Core.Validation;
using EraLoc.Store;

namespace EraLoc.Host.Translation;

public sealed record PrunedIrEntryMeta(
    string Hash,
    string Original,
    string CommandKind,
    string? RelFile = null,
    string? FuncName = null
);

public sealed record PrunedIrPayload(
    bool Ok,
    string BatchId,
    string FuncName,
    string RelFile,
    TranslationTier Tier,
    int ItemCount,
    int IrChars,
    string IrPrompt
);

public sealed record PrunedIrCompiledChunk(
    bool Ok,
    string ChunkId,
    string FuncName,
    string RelFile,
    TranslationTier Tier,
    int ItemCount,
    int IrChars,
    string IrPrompt,
    Dictionary<string, PrunedIrEntryMeta> IdMap
);

public sealed record IrLinterIssue(
    string Id,
    string Hash,
    string Original,
    string Translation,
    string Reason,
    string? RelFile = null,
    string? FuncName = null,
    string? CommandKind = null,
    string? Hint = null
);

public sealed record CommitIrReport(
    [property: JsonPropertyName("ok")] bool Ok,
    [property: JsonPropertyName("acceptedCount")] int AcceptedCount,
    [property: JsonPropertyName("propagatedOccurrences")] int PropagatedOccurrences,
    [property: JsonPropertyName("linterRejectedCount")] int LinterRejectedCount,
    [property: JsonPropertyName("linterRejections")] IReadOnlyList<IrLinterIssue> LinterRejections,
    [property: JsonPropertyName("storeRejectedCount")] int StoreRejectedCount,
    [property: JsonPropertyName("storeRejections")] IReadOnlyList<CommitRejection> StoreRejections,
    [property: JsonPropertyName("warningCount")] int WarningCount = 0,
    [property: JsonPropertyName("warnings")] IReadOnlyList<IrLinterIssue>? Warnings = null,
    [property: JsonPropertyName("storeRejectionDetails")] IReadOnlyList<IrLinterIssue>? StoreRejectionDetails = null,
    [property: JsonPropertyName("batchStatus")] string? BatchStatus = null,
    [property: JsonPropertyName("remainingIds")] IReadOnlyList<string>? RemainingIds = null
);

public sealed partial class PrunedIrProtocol
{
    private static readonly HashSet<string> InlinePrintKinds = new(StringComparer.OrdinalIgnoreCase)
    {
        "PRINT", "PRINTFORM", "PRINTS", "PRINTV", "PRINTK", "PRINTD", "PRINTFORMK", "PRINTFORMD",
        "PRINTSINGLE", "PRINTSINGLEFORM"
    };

    private static readonly HashSet<string> TerminatingPrintKinds = new(StringComparer.OrdinalIgnoreCase)
    {
        "PRINTL", "PRINTW", "PRINTFORML", "PRINTFORMW", "PRINTKL", "PRINTKW", "PRINTDL", "PRINTDW",
        "PRINTFORMKL", "PRINTFORMKW", "PRINTFORMDL", "PRINTFORMDW"
    };

    [GeneratedRegex(@",\s*(\d+)\s*(?:,\s*(?:LEFT|RIGHT)\s*)?(?=%|\})", RegexOptions.IgnoreCase)]
    private static partial Regex FormatWidthRegex();

    public PrunedIrPayload? BuildNextIr(
        SqliteStore store,
        TranslationTier tier,
        int maxChars = AgentTranslationDefaults.DefaultMaxChunkChars,
        int maxEntries = AgentTranslationDefaults.DefaultMaxChunkEntries,
        bool csvFirst = true,
        string? filePrefix = null,
        int leaseSeconds = 600)
    {
        (string BatchId, AgentWorkChunk Chunk, IReadOnlyList<IrBatchItem> Items)? leased = null;
        PrunedIrCompiledChunk? compiled = null;

        IReadOnlyList<IrBatchItem> MapChunk(AgentWorkChunk c, string batchId)
        {
            compiled = BuildIrFromChunk(c, batchId);
            return compiled.IdMap.Select(kv => new IrBatchItem(
                ShortId: kv.Key,
                TextHash: kv.Value.Hash,
                Original: kv.Value.Original,
                CommandKind: kv.Value.CommandKind,
                RelFile: kv.Value.RelFile ?? c.RelFile,
                FuncName: kv.Value.FuncName ?? c.FuncName)).ToList();
        }

        if (csvFirst)
        {
            leased = store.LeaseNextIrBatch(TranslationTier.L1_CoreSkeleton, maxChars, maxEntries, csvOnly: true, filePrefix, leaseSeconds, MapChunk);
            if (leased is null && tier != TranslationTier.L1_CoreSkeleton)
            {
                leased = store.LeaseNextIrBatch(tier, maxChars, maxEntries, csvOnly: true, filePrefix, leaseSeconds, MapChunk);
            }
        }
        leased ??= store.LeaseNextIrBatch(tier, maxChars, maxEntries, csvOnly: csvFirst ? false : null, filePrefix, leaseSeconds, MapChunk);

        if (leased is null || compiled is null)
            return null;

        return new PrunedIrPayload(
            Ok: true,
            BatchId: leased.Value.BatchId,
            FuncName: compiled.FuncName,
            RelFile: compiled.RelFile,
            Tier: compiled.Tier,
            ItemCount: compiled.ItemCount,
            IrChars: compiled.IrChars,
            IrPrompt: compiled.IrPrompt
        );
    }

    public PrunedIrCompiledChunk BuildIrFromChunk(AgentWorkChunk chunk, string? batchId = null)
    {
        var sb = new StringBuilder();

        // 1. Mini-Glossary: only terms appearing in this chunk
        var matchedTerms = new List<string>();
        foreach (var h in chunk.GlossaryHints)
        {
            if (string.IsNullOrWhiteSpace(h.Translation)) continue;
            if (chunk.Items.Any(it => it.Original.Contains(h.Original, StringComparison.Ordinal)))
            {
                matchedTerms.Add($"{h.Original}={h.Translation}");
            }
        }
        if (matchedTerms.Count > 0)
        {
            sb.AppendLine($"[GLOSSARY] {string.Join(" | ", matchedTerms.Distinct().Take(20))}");
        }

        var idMap = new Dictionary<string, PrunedIrEntryMeta>();
        var seenInChunk = new Dictionary<string, string>(StringComparer.Ordinal);
        var prevBranch = Array.Empty<string>();
        string? prevFile = null;
        string? prevFunc = null;
        string? prevBlockLabel = null;
        string? batchPrefix = ExtractBatchShortPrefix(batchId);
        var idPool = BuildChunkIdPool(batchId ?? chunk.ChunkId, chunk.Items.Count);
        int nextIdIdx = 0;
        bool inConcat = false;

        for (int i = 0; i < chunk.Items.Count; i++)
        {
            var item = chunk.Items[i];
            string itemFile = string.IsNullOrWhiteSpace(item.RelFile) ? chunk.RelFile : item.RelFile;
            string itemFunc = string.IsNullOrWhiteSpace(item.FuncName) ? chunk.FuncName : item.FuncName;
            bool locationChanged = !string.Equals(prevFile, itemFile, StringComparison.OrdinalIgnoreCase)
                || !string.Equals(prevFunc, itemFunc, StringComparison.OrdinalIgnoreCase);

            if (locationChanged)
            {
                if (inConcat)
                {
                    sb.AppendLine($"{Indent(prevBranch.Length)}[/CONCAT_GROUP]");
                    inConcat = false;
                }
                if (prevBranch.Length > 0)
                {
                    EmitBranchDiff(sb, prevBranch, Array.Empty<string>());
                    prevBranch = Array.Empty<string>();
                }
                if (prevFile is not null)
                {
                    sb.AppendLine();
                }
                sb.AppendLine($"[FUNC] @{itemFunc} ({itemFile})");
                prevFile = itemFile;
                prevFunc = itemFunc;
                prevBlockLabel = null;
            }

            var curBranch = item.BranchPath.ToArray();

            bool branchChanged = !prevBranch.SequenceEqual(curBranch);
            if (branchChanged && inConcat)
            {
                sb.AppendLine($"{Indent(prevBranch.Length)}[/CONCAT_GROUP]");
                inConcat = false;
            }

            if (branchChanged)
            {
                EmitBranchDiff(sb, prevBranch, curBranch);
                prevBranch = curBranch;
                prevBlockLabel = null;
            }

            if (!string.IsNullOrWhiteSpace(item.BlockLabel) &&
                !string.Equals(prevBlockLabel, item.BlockLabel, StringComparison.Ordinal) &&
                (curBranch.Length == 0 || !string.Equals(curBranch[^1], item.BlockLabel, StringComparison.Ordinal)))
            {
                sb.AppendLine($"{Indent(curBranch.Length)}# {item.BlockLabel}");
                prevBlockLabel = item.BlockLabel;
            }

            bool isInline = InlinePrintKinds.Contains(item.CommandKind);
            bool isTerminating = TerminatingPrintKinds.Contains(item.CommandKind);
            bool nextContinuesConcat = false;
            if (isInline && i + 1 < chunk.Items.Count)
            {
                var nextItem = chunk.Items[i + 1];
                string nextFile = string.IsNullOrWhiteSpace(nextItem.RelFile) ? chunk.RelFile : nextItem.RelFile;
                string nextFunc = string.IsNullOrWhiteSpace(nextItem.FuncName) ? chunk.FuncName : nextItem.FuncName;
                nextContinuesConcat = (InlinePrintKinds.Contains(nextItem.CommandKind) || TerminatingPrintKinds.Contains(nextItem.CommandKind))
                    && curBranch.SequenceEqual(nextItem.BranchPath)
                    && string.Equals(itemFile, nextFile, StringComparison.OrdinalIgnoreCase)
                    && string.Equals(itemFunc, nextFunc, StringComparison.OrdinalIgnoreCase);
            }

            if (!inConcat && isInline && nextContinuesConcat)
            {
                sb.AppendLine($"{Indent(curBranch.Length)}[CONCAT_GROUP]");
                inConcat = true;
            }

            string indent = Indent(curBranch.Length + (inConcat ? 1 : 0));
            if (seenInChunk.TryGetValue(item.Hash, out string? firstId))
            {
                sb.AppendLine($"{indent}[=] {item.Original} -> (同[{firstId}])");
            }
            else
            {
                string baseSid = idPool[nextIdIdx++];
                string sid = string.IsNullOrEmpty(batchPrefix) ? baseSid : $"{batchPrefix}.{baseSid}";
                seenInChunk[item.Hash] = sid;
                idMap[sid] = new PrunedIrEntryMeta(item.Hash, item.Original, item.CommandKind, itemFile, itemFunc);

                string tags = BuildSemanticTags(item);
                sb.AppendLine($"{indent}[{sid}]{tags} {item.Original}");
            }

            if (inConcat && (isTerminating || !isInline || !nextContinuesConcat))
            {
                sb.AppendLine($"{Indent(curBranch.Length)}[/CONCAT_GROUP]");
                inConcat = false;
            }
        }

        if (inConcat)
        {
            sb.AppendLine($"{Indent(prevBranch.Length)}[/CONCAT_GROUP]");
        }
        EmitBranchDiff(sb, prevBranch, Array.Empty<string>());

        string irPrompt = sb.ToString().TrimEnd();
        var distinctFiles = chunk.Items
            .Select(it => string.IsNullOrWhiteSpace(it.RelFile) ? chunk.RelFile : it.RelFile)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        var distinctFuncs = chunk.Items
            .Select(it => string.IsNullOrWhiteSpace(it.FuncName) ? chunk.FuncName : it.FuncName)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        string summaryRelFile = distinctFiles.Count > 1
            ? $"{distinctFiles[0]} (+{distinctFiles.Count - 1} files)"
            : (distinctFiles.FirstOrDefault() ?? chunk.RelFile);
        string summaryFuncName = distinctFuncs.Count > 1
            ? $"{distinctFuncs[0]} (+{distinctFuncs.Count - 1} funcs)"
            : (distinctFuncs.FirstOrDefault() ?? chunk.FuncName);

        return new PrunedIrCompiledChunk(
            Ok: true,
            ChunkId: chunk.ChunkId,
            FuncName: summaryFuncName,
            RelFile: summaryRelFile,
            Tier: chunk.Tier,
            ItemCount: idMap.Count,
            IrChars: irPrompt.Length,
            IrPrompt: irPrompt,
            IdMap: idMap
        );
    }

    public CommitIrReport CommitIr(SqliteStore store, string batchId, string aiJson, bool allowPartial = false)
    {
        var batch = store.GetIrBatch(batchId);
        if (batch is null)
        {
            return new CommitIrReport(
                Ok: false, AcceptedCount: 0, PropagatedOccurrences: 0,
                LinterRejectedCount: 1,
                LinterRejections: [new IrLinterIssue("", "", "", "", $"Unknown batchId '{batchId}'.", Hint: "Call eraloc_next_ir to acquire a valid batchId.")],
                StoreRejectedCount: 0, StoreRejections: []);
        }
        if (batch.Status == "committed")
        {
            return new CommitIrReport(
                Ok: false, AcceptedCount: 0, PropagatedOccurrences: 0,
                LinterRejectedCount: 1,
                LinterRejections: [new IrLinterIssue("", "", "", "", $"Batch '{batchId}' has already been committed.", Hint: "Call eraloc_next_ir to acquire the next pending batch.")],
                StoreRejectedCount: 0, StoreRejections: []);
        }
        if (batch.Status != "leased")
        {
            return new CommitIrReport(
                Ok: false, AcceptedCount: 0, PropagatedOccurrences: 0,
                LinterRejectedCount: 1,
                LinterRejections: [new IrLinterIssue("", "", "", "", $"Batch '{batchId}' lease has expired or been released (status: {batch.Status}).", Hint: "Call eraloc_next_ir to acquire a fresh batch.")],
                StoreRejectedCount: 0, StoreRejections: []);
        }

        string cleanAiJson = StripMarkdownCodeFence(aiJson);
        var rawAiDict = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(cleanAiJson, AgentTranslationDefaults.JsonOpts)
            ?? throw new InvalidOperationException("Failed to parse AI JSON object.");
        var aiDict = new Dictionary<string, JsonElement>(rawAiDict, StringComparer.OrdinalIgnoreCase);

        var pendingCommits = new List<AgentCommitItem>();
        var idByHash = new Dictionary<string, (string Sid, IrBatchItem Item, string Translation)>(StringComparer.Ordinal);
        var linterIssues = new List<IrLinterIssue>();
        HashSet<string>? alreadyTranslated = null;

        foreach (var key in aiDict.Keys)
        {
            if (!batch.Items.ContainsKey(key.Trim()))
            {
                linterIssues.Add(new IrLinterIssue(
                    key.Trim(), "", "", "",
                    $"Unknown id [{key.Trim()}] not found in batch '{batchId}'.",
                    Hint: "Remove unknown IDs or check that you are committing against the matching batchId."));
            }
        }

        foreach (var (sid, item) in batch.Items)
        {
            if (!aiDict.TryGetValue(sid, out var valEl))
            {
                if (allowPartial)
                    continue;
                alreadyTranslated ??= store.GetTranslatedHashes(batch.Items.Values.Select(m => m.TextHash));
                if (alreadyTranslated.Contains(item.TextHash))
                    continue;

                linterIssues.Add(new IrLinterIssue(
                    sid, item.TextHash, item.Original, "",
                    $"Missing translation for id [{sid}]",
                    item.RelFile, item.FuncName, item.CommandKind,
                    "Provide a translation for this ID or pass allowPartial=true."));
                continue;
            }

            string translation = valEl.ValueKind == JsonValueKind.String
                ? valEl.GetString() ?? ""
                : valEl.ToString();

            pendingCommits.Add(new AgentCommitItem(item.TextHash, translation, TextStage.Translated));
            idByHash[item.TextHash] = (sid, item, translation);
        }

        CommitReport storeReport = pendingCommits.Count > 0
            ? store.CommitTranslations(pendingCommits, strict: true, checkGlossary: true)
            : new CommitReport(0, 0, 0, []);

        var storeRejectionDetails = new List<IrLinterIssue>();
        foreach (var rej in storeReport.Rejections)
        {
            string sid = "";
            string original = "";
            string translation = "";
            if (idByHash.TryGetValue(rej.Hash, out var info))
            {
                sid = info.Sid;
                original = info.Item.Original;
                translation = info.Translation;
            }
            storeRejectionDetails.Add(new IrLinterIssue(
                sid, rej.Hash, original, translation, rej.Reason,
                rej.RelFile, rej.FuncName, rej.CommandKind, rej.Hint));
        }

        var warningIssues = new List<IrLinterIssue>();
        if (storeReport.Warnings is { Count: > 0 })
        {
            foreach (var gw in storeReport.Warnings)
            {
                string sid = "";
                string original = "";
                string translation = "";
                if (!string.IsNullOrEmpty(gw.TextHash) && idByHash.TryGetValue(gw.TextHash, out var info))
                {
                    sid = info.Sid;
                    original = info.Item.Original;
                    translation = info.Translation;
                }

                warningIssues.Add(new IrLinterIssue(
                    sid,
                    gw.TextHash ?? "",
                    original,
                    translation,
                    $"{gw.Code}: {gw.Message}",
                    gw.RelFile,
                    gw.FuncName,
                    gw.CommandKind,
                    gw.Hint));
            }
        }

        bool ok = linterIssues.Count == 0 && storeReport.RejectedCount == 0;
        var doneHashes = store.GetTranslatedHashes(batch.Items.Values.Select(m => m.TextHash));
        var remainingIds = batch.Items.Values
            .Where(m => !doneHashes.Contains(m.TextHash))
            .Select(m => m.ShortId)
            .ToList();

        string batchStatus;
        if (ok && (remainingIds.Count == 0 || !allowPartial))
        {
            store.MarkBatchCommitted(batchId);
            batchStatus = "committed";
        }
        else
        {
            store.RefreshBatchLease(batchId);
            batchStatus = "leased";
        }

        return new CommitIrReport(
            Ok: ok,
            AcceptedCount: storeReport.AcceptedCount,
            PropagatedOccurrences: storeReport.PropagatedOccurrences,
            LinterRejectedCount: linterIssues.Count,
            LinterRejections: linterIssues,
            StoreRejectedCount: storeReport.RejectedCount,
            StoreRejections: storeReport.Rejections,
            WarningCount: warningIssues.Count,
            Warnings: warningIssues,
            StoreRejectionDetails: storeRejectionDetails,
            BatchStatus: batchStatus,
            RemainingIds: remainingIds
        );
    }

    public static List<(string Id, AgentCommitItem Commit)> ParseIdTranslations(
        string rawResponse,
        IReadOnlyDictionary<string, PrunedIrEntryMeta> idMap)
    {
        if (string.IsNullOrWhiteSpace(rawResponse) || idMap.Count == 0)
            return [];

        string cleaned = StripMarkdownCodeFence(rawResponse).Trim();
        int objStart = cleaned.IndexOf('{');
        int objEnd = cleaned.LastIndexOf('}');
        if (objStart < 0 || objEnd <= objStart)
            return [];

        string jsonObj = cleaned[objStart..(objEnd + 1)];
        Dictionary<string, JsonElement>? rawDict;
        try
        {
            rawDict = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(jsonObj, AgentTranslationDefaults.JsonOpts);
        }
        catch (JsonException)
        {
            return [];
        }

        if (rawDict is null || rawDict.Count == 0)
            return [];

        var ciIdMap = new Dictionary<string, (string CanonicalId, PrunedIrEntryMeta Meta)>(StringComparer.OrdinalIgnoreCase);
        foreach (var (sid, meta) in idMap)
        {
            ciIdMap[sid] = (sid, meta);
        }

        var dedupByHash = new Dictionary<string, (string Id, AgentCommitItem Commit)>(StringComparer.Ordinal);
        foreach (var (key, valEl) in rawDict)
        {
            if (!ciIdMap.TryGetValue(key.Trim(), out var target))
                continue;
            if (valEl.ValueKind == JsonValueKind.Null || valEl.ValueKind == JsonValueKind.Undefined)
                continue;

            string translation = valEl.ValueKind == JsonValueKind.String
                ? valEl.GetString() ?? ""
                : valEl.ToString();

            dedupByHash[target.Meta.Hash] = (
                target.CanonicalId,
                new AgentCommitItem(target.Meta.Hash, translation, TextStage.Translated));
        }

        return [.. dedupByHash.Values];
    }


    /// <summary>
    /// 生成确定性、非连续的 2 位数字+字母混杂短 ID（如 2A、B9、Z5），
    /// 避免大模型沿纯数字序列顺延漏行，并与 ERA 脚本中的 [0]/[99] 菜单编号视觉隔离。
    /// </summary>
    private static string? ExtractBatchShortPrefix(string? batchId)
    {
        if (string.IsNullOrWhiteSpace(batchId))
            return null;
        string trimmed = batchId.Trim();
        if (trimmed.StartsWith("b_", StringComparison.OrdinalIgnoreCase))
            trimmed = trimmed[2..];
        Span<char> buf = stackalloc char[3];
        int len = 0;
        foreach (char ch in trimmed)
        {
            if (char.IsLetterOrDigit(ch))
            {
                buf[len++] = char.ToUpperInvariant(ch);
                if (len == 3)
                    break;
            }
        }
        return len > 0 ? new string(buf[..len]) : null;
    }

    private static List<string> BuildChunkIdPool(string chunkId, int minCount)
    {
        const string digits = "23456789";
        const string letters = "ABCDEFGHJKMNPQRSTUVWXYZ";

        var primary = new List<string>(digits.Length * letters.Length * 2);
        foreach (char d in digits)
        {
            foreach (char l in letters)
            {
                primary.Add($"{d}{l}");
                primary.Add($"{l}{d}");
            }
        }

        // Deterministic FNV-1a seed from chunkId + xorshift32 Fisher-Yates shuffle
        uint state = 2166136261u;
        foreach (char ch in chunkId ?? string.Empty)
        {
            state ^= ch;
            state *= 16777619u;
        }
        if (state == 0) state = 0x9E3779B9u;

        for (int i = primary.Count - 1; i > 0; i--)
        {
            state ^= state << 13;
            state ^= state >> 17;
            state ^= state << 5;
            int j = (int)(state % (uint)(i + 1));
            (primary[i], primary[j]) = (primary[j], primary[i]);
        }

        if (minCount <= primary.Count)
            return primary;

        // Fallback pool if a single chunk ever exceeds 368 unique entries
        const string allDigits = "0123456789";
        const string allLetters = "ABCDEFGHIJKLMNOPQRSTUVWXYZ";
        var seen = new HashSet<string>(primary, StringComparer.OrdinalIgnoreCase);
        foreach (char d in allDigits)
        {
            foreach (char l in allLetters)
            {
                string a = $"{d}{l}";
                if (seen.Add(a)) primary.Add(a);
                string b = $"{l}{d}";
                if (seen.Add(b)) primary.Add(b);
                if (primary.Count >= minCount) return primary;
            }
        }

        int extra = 0;
        while (primary.Count < minCount)
        {
            string code = $"{allLetters[extra % allLetters.Length]}{allDigits[(extra / allLetters.Length) % 10]}{allLetters[(extra / (allLetters.Length * 10)) % allLetters.Length]}";
            if (seen.Add(code)) primary.Add(code);
            extra++;
        }

        return primary;
    }

    private static string BuildSemanticTags(AgentWorkItem item)
    {
        var tags = new StringBuilder();
        if (string.Equals(item.CommandKind, "CSV", StringComparison.OrdinalIgnoreCase) &&
            !string.IsNullOrWhiteSpace(item.CsvField))
        {
            tags.Append($"[{item.CsvField}]");
            int colon = item.CsvField.IndexOf(':');
            string table = colon >= 0 ? item.CsvField[..colon] : item.CsvField;
            if (EraLoc.Core.Text.EraTextUtils.IsCoreIdentifierCsvTable(table))
                tags.Append("[GLOSSARY_ONLY]");
        }
        if (item.CommandKind.StartsWith("PRINTBUTTON", StringComparison.OrdinalIgnoreCase))
            tags.Append("[BTN]");
        if (item.CommandKind.StartsWith("HTML_PRINT", StringComparison.OrdinalIgnoreCase))
            tags.Append("[HTML]");
        if (item.CommandKind.StartsWith("DATA", StringComparison.OrdinalIgnoreCase))
            tags.Append("[DATA]");

        if (item.CommandKind.EndsWith("C", StringComparison.OrdinalIgnoreCase) &&
            !item.CommandKind.Equals("PRINTSINGLE", StringComparison.OrdinalIgnoreCase))
        {
            tags.Append($"[ALIGN_C:MAX{TranslationLinter.DefaultMaxPrintCWidth}]");
        }
        else
        {
            var m = FormatWidthRegex().Match(item.Original);
            if (m.Success)
                tags.Append($"[WIDTH:{m.Groups[1].Value}]");
        }

        return tags.ToString();
    }

    private static void EmitBranchDiff(StringBuilder sb, string[] prev, string[] cur)
    {
        int common = 0;
        while (common < prev.Length && common < cur.Length && string.Equals(prev[common], cur[common], StringComparison.Ordinal))
        {
            common++;
        }

        for (int i = prev.Length - 1; i >= common; i--)
        {
            if (i < cur.Length && IsSameBlockSibling(prev[i], cur[i]))
                continue;
            string? closing = CloseKeywordFor(prev[i]);
            if (closing is not null)
                sb.AppendLine($"{Indent(i)}# {closing}");
        }

        for (int i = common; i < cur.Length; i++)
        {
            sb.AppendLine($"{Indent(i)}# {cur[i]}");
        }
    }

    private static bool IsSameBlockSibling(string prevCond, string curCond)
    {
        string pu = prevCond.TrimStart().ToUpperInvariant();
        string cu = curCond.TrimStart().ToUpperInvariant();
        bool prevIsIf = pu.StartsWith("IF") || pu.StartsWith("ELSEIF");
        bool curIsElse = cu.StartsWith("ELSEIF") || cu.StartsWith("ELSE");
        if (prevIsIf && curIsElse) return true;
        if (pu.StartsWith("CASE") && cu.StartsWith("CASE")) return true;
        return false;
    }

    private static string? CloseKeywordFor(string branchCond)
    {
        string u = branchCond.TrimStart().ToUpperInvariant();
        if (u.StartsWith("SELECTCASE")) return "ENDSELECT";
        if (u.StartsWith("CASE")) return null; // closed by SELECTCASE
        if (u.StartsWith("IF") || u.StartsWith("ELSEIF") || u.StartsWith("ELSE")) return "ENDIF";
        if (u.StartsWith("FOR")) return "NEXT";
        if (u.StartsWith("WHILE")) return "WEND";
        if (u.StartsWith("REPEAT")) return "REND";
        if (u.StartsWith("DO")) return "LOOP";
        if (u.StartsWith("CATCH")) return "ENDCATCH";
        return "END";
    }

    private static string Indent(int level) => level <= 0 ? string.Empty : new string(' ', level * 2);

    private static string StripMarkdownCodeFence(string raw)
    {
        string trimmed = (raw ?? string.Empty).Trim();
        if (!trimmed.StartsWith("```", StringComparison.Ordinal))
            return trimmed;

        int firstNewline = trimmed.IndexOf('\n');
        if (firstNewline < 0)
            return trimmed;

        string body = trimmed[(firstNewline + 1)..];
        int lastFence = body.LastIndexOf("```", StringComparison.Ordinal);
        if (lastFence >= 0)
            body = body[..lastFence];

        return body.Trim();
    }


}
