using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using EraTrans.Core.Models;
using EraTrans.Core.Text;
using EraTrans.Core.Validation;
using EraTrans.Store;

namespace EraTrans.Host.Translation;

public sealed record PrunedIrEntryMeta(
    string Hash,
    string Original,
    string CommandKind,
    string? RelFile = null,
    string? FuncName = null
);

public sealed record PrunedIrPayload(
    bool Ok,
    string ChunkId,
    string FuncName,
    string RelFile,
    TranslationTier Tier,
    int ItemCount,
    int LegacyJsonChars,
    int IrChars,
    double SavingsPercent,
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
    [property: JsonPropertyName("warnings")] IReadOnlyList<IrLinterIssue>? Warnings = null
);

public sealed partial class PrunedIrProtocol
{
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private static readonly HashSet<string> InlinePrintKinds = new(StringComparer.OrdinalIgnoreCase)
    {
        "PRINT", "PRINTFORM", "PRINTS", "PRINTV", "PRINTK", "PRINTD", "PRINTFORMK", "PRINTFORMD",
        "PRINTSINGLE", "PRINTSINGLEFORM"
    };

    [GeneratedRegex(@"(?:,|\b)\s*(\d+)\s*(?:,|\s*(?:LEFT|RIGHT)\s*)?(?:%|\})", RegexOptions.IgnoreCase)]
    private static partial Regex FormatWidthRegex();

    public PrunedIrPayload? BuildNextIr(SqliteStore store, TranslationTier tier, int maxChars, int maxEntries)
    {
        var chunk = store.GetNextWorkChunk(tier, maxChars, maxEntries, csvOnly: true)
            ?? store.GetNextWorkChunk(tier, maxChars, maxEntries, csvOnly: false);
        return chunk is null ? null : BuildIrFromChunk(chunk);
    }

    public PrunedIrPayload BuildIrFromChunk(AgentWorkChunk chunk)
    {
        string legacyJson = JsonSerializer.Serialize(new { ok = true, chunk }, JsonOpts);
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
        var idPool = BuildChunkIdPool(chunk.ChunkId, chunk.Items.Count);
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
            }

            bool isInline = InlinePrintKinds.Contains(item.CommandKind);
            bool nextIsInlineSameBranch = false;
            if (i + 1 < chunk.Items.Count)
            {
                var nextItem = chunk.Items[i + 1];
                string nextFile = string.IsNullOrWhiteSpace(nextItem.RelFile) ? chunk.RelFile : nextItem.RelFile;
                string nextFunc = string.IsNullOrWhiteSpace(nextItem.FuncName) ? chunk.FuncName : nextItem.FuncName;
                nextIsInlineSameBranch = InlinePrintKinds.Contains(nextItem.CommandKind)
                    && curBranch.SequenceEqual(nextItem.BranchPath)
                    && string.Equals(itemFile, nextFile, StringComparison.OrdinalIgnoreCase)
                    && string.Equals(itemFunc, nextFunc, StringComparison.OrdinalIgnoreCase);
            }

            if (!inConcat && isInline && nextIsInlineSameBranch)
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
                string sid = idPool[nextIdIdx++];
                seenInChunk[item.Hash] = sid;
                idMap[sid] = new PrunedIrEntryMeta(item.Hash, item.Original, item.CommandKind, itemFile, itemFunc);

                string tags = BuildSemanticTags(item);
                sb.AppendLine($"{indent}[{sid}]{tags} {item.Original}");
            }

            if (inConcat && (!isInline || !nextIsInlineSameBranch))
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
        double savings = legacyJson.Length > 0
            ? Math.Round((1.0 - (double)irPrompt.Length / legacyJson.Length) * 100.0, 1)
            : 0.0;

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

        return new PrunedIrPayload(
            Ok: true,
            ChunkId: chunk.ChunkId,
            FuncName: summaryFuncName,
            RelFile: summaryRelFile,
            Tier: chunk.Tier,
            ItemCount: idMap.Count,
            LegacyJsonChars: legacyJson.Length,
            IrChars: irPrompt.Length,
            SavingsPercent: savings,
            IrPrompt: irPrompt,
            IdMap: idMap
        );
    }

    public CommitIrReport CommitIr(SqliteStore store, string aiJson, string mapJson, bool allowPartial = false)
    {
        string cleanAiJson = StripMarkdownCodeFence(aiJson);
        var rawAiDict = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(cleanAiJson, JsonOpts)
            ?? throw new InvalidOperationException("Failed to parse AI JSON object.");
        var aiDict = new Dictionary<string, JsonElement>(rawAiDict, StringComparer.OrdinalIgnoreCase);
        var mapDict = ParseIdMap(mapJson);

        var glossaryHints = store.GetGlossaryEntries(onlyTranslated: true, limit: 2000)
            .Select(e => new GlossaryHint(e.Table, e.Original, e.Translation))
            .ToList();

        var validCommits = new List<AgentCommitItem>();
        var linterIssues = new List<IrLinterIssue>();
        var warningIssues = new List<IrLinterIssue>();
        HashSet<string>? alreadyTranslated = null;

        foreach (var (sid, meta) in mapDict)
        {
            if (!aiDict.TryGetValue(sid, out var valEl))
            {
                if (allowPartial)
                    continue;
                alreadyTranslated ??= store.GetTranslatedHashes(mapDict.Values.Select(m => m.Hash));
                if (alreadyTranslated.Contains(meta.Hash))
                    continue;

                linterIssues.Add(new IrLinterIssue(sid, meta.Hash, meta.Original, "", $"Missing translation for id [{sid}]", meta.RelFile, meta.FuncName, meta.CommandKind, "Provide a translation for this ID or pass allowPartial=true."));
                continue;
            }

            string translation = valEl.ValueKind == JsonValueKind.String
                ? valEl.GetString() ?? ""
                : valEl.ToString();

            var firstIssue = TranslationLinter.ValidateCommit(
                    meta.Original,
                    translation,
                    meta.CommandKind,
                    textHash: meta.Hash,
                    relFile: meta.RelFile,
                    funcName: meta.FuncName)
                .FirstOrDefault(i => i.Severity == LintSeverity.Error);
            if (firstIssue is not null)
            {
                linterIssues.Add(new IrLinterIssue(
                    sid,
                    meta.Hash,
                    meta.Original,
                    translation,
                    $"{firstIssue.Code}: {firstIssue.Message}",
                    firstIssue.RelFile,
                    firstIssue.FuncName,
                    firstIssue.CommandKind,
                    firstIssue.Hint));
                continue;
            }

            if (glossaryHints.Count > 0)
            {
                var glossaryWarnings = TranslationLinter.CheckGlossaryConsistency(
                    meta.Original,
                    translation,
                    glossaryHints,
                    meta.CommandKind,
                    meta.Hash,
                    meta.RelFile,
                    meta.FuncName);
                foreach (var gw in glossaryWarnings)
                {
                    warningIssues.Add(new IrLinterIssue(
                        sid,
                        meta.Hash,
                        meta.Original,
                        translation,
                        $"{gw.Code}: {gw.Message}",
                        gw.RelFile,
                        gw.FuncName,
                        gw.CommandKind,
                        gw.Hint));
                }
            }

            validCommits.Add(new AgentCommitItem(meta.Hash, translation, TextStage.Translated));
        }

        CommitReport storeReport = validCommits.Count > 0
            ? store.CommitTranslations(validCommits, strict: true)
            : new CommitReport(0, 0, 0, []);

        return new CommitIrReport(
            Ok: linterIssues.Count == 0 && storeReport.RejectedCount == 0,
            AcceptedCount: storeReport.AcceptedCount,
            PropagatedOccurrences: storeReport.PropagatedOccurrences,
            LinterRejectedCount: linterIssues.Count,
            LinterRejections: linterIssues,
            StoreRejectedCount: storeReport.RejectedCount,
            StoreRejections: storeReport.Rejections,
            WarningCount: warningIssues.Count,
            Warnings: warningIssues
        );
    }

    public static string? LintTranslation(string original, string translation, string commandKind)
    {
        var firstError = TranslationLinter.ValidateCommit(original, translation, commandKind)
            .FirstOrDefault(i => i.Severity == LintSeverity.Error);
        return firstError is null ? null : $"{firstError.Code}: {firstError.Message}";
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
            rawDict = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(jsonObj, JsonOpts);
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
        if (item.CommandKind.StartsWith("PRINTBUTTON", StringComparison.OrdinalIgnoreCase))
            tags.Append("[BTN]");
        if (item.CommandKind.StartsWith("HTML_PRINT", StringComparison.OrdinalIgnoreCase))
            tags.Append("[HTML]");

        if (item.CommandKind.EndsWith("C", StringComparison.OrdinalIgnoreCase) &&
            !item.CommandKind.Equals("PRINTSINGLE", StringComparison.OrdinalIgnoreCase))
        {
            tags.Append("[ALIGN_C]");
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

    private static Dictionary<string, PrunedIrEntryMeta> ParseIdMap(string mapJson)
    {
        string cleanMap = StripMarkdownCodeFence(mapJson);
        using var doc = JsonDocument.Parse(cleanMap);
        if (doc.RootElement.ValueKind != JsonValueKind.Object)
            throw new InvalidOperationException("Failed to parse ID map JSON.");

        foreach (var prop in doc.RootElement.EnumerateObject())
        {
            if (string.Equals(prop.Name, "idMap", StringComparison.OrdinalIgnoreCase)
                && prop.Value.ValueKind == JsonValueKind.Object)
            {
                return prop.Value.Deserialize<Dictionary<string, PrunedIrEntryMeta>>(JsonOpts)
                    ?? throw new InvalidOperationException("Failed to parse nested idMap JSON.");
            }
        }

        return doc.RootElement.Deserialize<Dictionary<string, PrunedIrEntryMeta>>(JsonOpts)
            ?? throw new InvalidOperationException("Failed to parse ID map JSON.");
    }
}
