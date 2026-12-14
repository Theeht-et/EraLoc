using System.Text.Json.Serialization;
using EraTrans.Core.Models;
using EraTrans.Core.Overlay;
using EraTrans.Core.Text;
using EraTrans.Emuera;
using EraTrans.Store;
using MinorShift.Emuera.Headless;

namespace EraTrans.Host.Translation;

public sealed record InitWorkflowResult(
    [property: JsonPropertyName("ok")] bool Ok,
    [property: JsonPropertyName("dbPath")] string DbPath,
    [property: JsonPropertyName("functionCount")] int FunctionCount,
    [property: JsonPropertyName("occurrenceCount")] int OccurrenceCount,
    [property: JsonPropertyName("diagnostics")] ExtractionDiagnostics? Diagnostics,
    [property: JsonPropertyName("diff")] ExtractionDiffReport Diff,
    [property: JsonPropertyName("stats")] ProjectStatsReport? Stats,
    [property: JsonPropertyName("builtinGlossary")] BuiltinGlossarySeedReport? BuiltinGlossary = null
);

public sealed record VerifyWorkflowResult(
    [property: JsonPropertyName("ok")] bool Ok,
    [property: JsonPropertyName("report")] EmueraVerifyReport Report,
    [property: JsonPropertyName("baseline")] EmueraVerifyReport? Baseline,
    [property: JsonPropertyName("newLevel1")] int? NewLevel1,
    [property: JsonPropertyName("newLevel2")] int? NewLevel2,
    [property: JsonPropertyName("newLevel3")] int? NewLevel3,
    [property: JsonPropertyName("newDiagnostics")] IReadOnlyList<EmueraDiagnosticItem>? NewDiagnostics
);

public sealed record SetCallRulesWorkflowResult(
    [property: JsonPropertyName("ok")] bool Ok,
    [property: JsonPropertyName("dbPath")] string DbPath,
    [property: JsonPropertyName("rules")] IReadOnlyList<CallRule> Rules,
    [property: JsonPropertyName("reextracted")] bool Reextracted,
    [property: JsonPropertyName("initResult")] InitWorkflowResult? InitResult
);

public sealed record RunBatchWorkflowResult(
    [property: JsonPropertyName("ok")] bool Ok,
    [property: JsonPropertyName("smokeMode")] bool SmokeMode,
    [property: JsonPropertyName("overlayApplied")] bool OverlayApplied,
    [property: JsonPropertyName("overlayExactCount")] int OverlayExactCount,
    [property: JsonPropertyName("overlayTemplateCount")] int OverlayTemplateCount,
    [property: JsonPropertyName("report")] BatchRunReport Report
);

public static class HostWorkflows
{
    public static TranslationTier? ParseOptionalTranslationTier(string? raw, string paramName)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return null;
        if (!Enum.TryParse<TranslationTier>(raw.Trim(), true, out var parsed) || !Enum.IsDefined(parsed))
            throw new ArgumentException($"Invalid {paramName} '{raw}'. Allowed values: L0_DeadOrNoise, L1_CoreSkeleton, L2_ReachableGameplay, L3_BulkContentAndKojo.");
        return parsed;
    }

    public static TextStage? ParseOptionalTextStage(string? raw, string paramName)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return null;
        if (!Enum.TryParse<TextStage>(raw.Trim(), true, out var parsed) || !Enum.IsDefined(parsed))
            throw new ArgumentException($"Invalid {paramName} '{raw}'. Allowed values: Pending, Ignored, Translated, Verified.");
        return parsed;
    }

    public static InitWorkflowResult Init(string gameDir, string dbPath, bool includeStats = true, bool seedBuiltinGlossary = true)
    {
        using var store = new SqliteStore(dbPath);
        var callRules = store.GetCallRules();
        var bundle = new AstExtractor().ExtractFromGame(gameDir, callRules);
        var diff = store.SaveExtractionWithDiff(bundle);
        var seeded = seedBuiltinGlossary
            ? BuiltinGlossary.ApplyToStore(store, syncPendingCsv: true, syncPendingExact: true)
            : null;
        var stats = includeStats ? store.GetStats() : null;

        return new InitWorkflowResult(
            Ok: true,
            DbPath: dbPath,
            FunctionCount: bundle.Functions.Count,
            OccurrenceCount: bundle.Items.Count,
            Diagnostics: bundle.Diagnostics,
            Diff: diff,
            Stats: stats,
            BuiltinGlossary: seeded
        );
    }

    public static BuiltinGlossarySeedReport SeedBuiltinGlossary(string dbPath, bool includeErbExact = true)
    {
        using var store = new SqliteStore(dbPath);
        return BuiltinGlossary.ApplyToStore(store, syncPendingCsv: true, syncPendingExact: includeErbExact);
    }

    public static SetCallRulesWorkflowResult SetCallRules(
        string dbPath,
        IReadOnlyList<CallRule> rules,
        bool merge = true,
        string? gameDir = null)
    {
        IReadOnlyList<CallRule> activeRules;
        using (var store = new SqliteStore(dbPath))
        {
            activeRules = store.SetCallRules(rules, merge);
        }

        InitWorkflowResult? initResult = null;
        if (!string.IsNullOrWhiteSpace(gameDir))
        {
            initResult = Init(gameDir, dbPath, includeStats: true);
        }

        return new SetCallRulesWorkflowResult(
            Ok: true,
            DbPath: dbPath,
            Rules: activeRules,
            Reextracted: initResult != null,
            InitResult: initResult);
    }

    public static VerifyWorkflowResult Verify(string gameDir, string? baselineDir = null)
    {
        var verifier = new EmueraVerifier();
        if (!string.IsNullOrWhiteSpace(baselineDir))
        {
            var diff = verifier.VerifyWithBaseline(gameDir, baselineDir);
            bool ok = diff.NewLevel2 <= 0 && diff.NewLevel3 <= 0;
            return new VerifyWorkflowResult(
                Ok: ok,
                Report: diff.Report,
                Baseline: diff.Baseline,
                NewLevel1: diff.NewLevel1,
                NewLevel2: diff.NewLevel2,
                NewLevel3: diff.NewLevel3,
                NewDiagnostics: diff.NewDiagnostics
            );
        }

        var report = verifier.Verify(gameDir);
        return new VerifyWorkflowResult(
            Ok: report.Success,
            Report: report,
            Baseline: null,
            NewLevel1: null,
            NewLevel2: null,
            NewLevel3: null,
            NewDiagnostics: null
        );
    }

    public static RunBatchWorkflowResult RunBatch(
        string gameDir,
        IReadOnlyList<BatchTestCase>? cases,
        bool smoke = false,
        string? overlayPath = null,
        int maxLineWidthChars = 0,
        int maxLineWidthPx = 0,
        bool checkUnresolvedPlaceholders = true,
        IReadOnlyList<string>? coverageScopeFunctions = null,
        bool includeOutputPreview = false,
        bool detectResidualJapanese = false)
    {
        var effectiveCases = cases?.ToList() ?? [];
        bool isSmoke = smoke || effectiveCases.Count == 0;
        if (isSmoke)
        {
            effectiveCases =
            [
                new BatchTestCase("smoke_title", "SYSTEM_TITLE", Inputs: null, UseTitleFlow: true, AutoEnsureCharacter: true)
            ];
        }

        I18nOverlay? overlay = null;
        if (!string.IsNullOrWhiteSpace(overlayPath))
        {
            if (!File.Exists(overlayPath))
                throw new FileNotFoundException($"Overlay file not found: {overlayPath}", overlayPath);
            overlay = I18nOverlay.LoadFromFile(overlayPath);
        }

        using var session = new HeadlessRuntimeSession();
        session.Initialize(gameDir, overlay != null ? overlay.Translate : null);
        var report = session.RunBatch(new BatchRunRequest(
            Cases: effectiveCases,
            MaxLineWidthChars: maxLineWidthChars,
            MaxLineWidthPx: maxLineWidthPx,
            CheckUnresolvedPlaceholders: checkUnresolvedPlaceholders,
            CoverageScopeFunctions: coverageScopeFunctions,
            IncludeOutputPreview: includeOutputPreview,
            DetectResidualJapanese: detectResidualJapanese));

        return new RunBatchWorkflowResult(
            Ok: report.FailedCases == 0,
            SmokeMode: isSmoke,
            OverlayApplied: overlay != null,
            OverlayExactCount: overlay?.ExactCount ?? 0,
            OverlayTemplateCount: overlay?.TemplateCount ?? 0,
            Report: report
        );
    }

    public static SourceReadReport ReadSource(
        string gameDir,
        string relFile,
        int? startLine = null,
        int? endLine = null,
        int? aroundLine = null,
        int contextLines = 15,
        int maxLines = 120)
    {
        if (string.IsNullOrWhiteSpace(gameDir) || !Directory.Exists(gameDir))
            throw new DirectoryNotFoundException($"Game directory not found: {gameDir}");
        if (string.IsNullOrWhiteSpace(relFile))
            throw new ArgumentException("relFile cannot be empty.", nameof(relFile));

        string fullGame = Path.GetFullPath(gameDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        string resolved = Path.GetFullPath(EraTextUtils.ResolveCaseInsensitivePath(fullGame, relFile));

        var cmp = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (!resolved.StartsWith(fullGame + Path.DirectorySeparatorChar, cmp))
            throw new InvalidOperationException($"Access denied: '{relFile}' escapes game directory.");
        if (!File.Exists(resolved))
            throw new FileNotFoundException($"Source file not found: {relFile}", resolved);

        string normRel = Path.GetRelativePath(fullGame, resolved).Replace('\\', '/');
        string[] allLines = EraTextUtils.ReadGameLines(resolved);
        int total = allLines.Length;
        if (total == 0)
            return new SourceReadReport(normRel, 0, 0, 0, []);

        int ctx = Math.Clamp(contextLines, 0, 100);
        int cap = Math.Clamp(maxLines, 1, 300);

        int start;
        int end;
        if (aroundLine.HasValue && !startLine.HasValue && !endLine.HasValue)
        {
            start = Math.Max(1, aroundLine.Value - ctx);
            end = Math.Min(total, aroundLine.Value + ctx);
        }
        else
        {
            start = Math.Clamp(startLine ?? 1, 1, total);
            end = Math.Clamp(endLine ?? Math.Min(total, start + cap - 1), start, total);
        }

        if (end - start + 1 > cap)
            end = start + cap - 1;

        var resultLines = new List<SourceLineEntry>(end - start + 1);
        for (int ln = start; ln <= end; ln++)
        {
            resultLines.Add(new SourceLineEntry(ln, allLines[ln - 1]));
        }

        return new SourceReadReport(normRel, total, start, end, resultLines);
    }

    public static UnextractedScanReport ScanUnextracted(
        string gameDir,
        string? dbPath = null,
        string? filePrefix = null,
        string? category = null,
        int limit = 100,
        int offset = 0)
    {
        if (string.IsNullOrWhiteSpace(gameDir) || !Directory.Exists(gameDir))
            throw new DirectoryNotFoundException($"Game directory not found: {gameDir}");

        limit = Math.Clamp(limit, 1, 500);
        offset = Math.Max(0, offset);

        HashSet<(string RelFile, int LineNo)> extractedKeys;
        if (!string.IsNullOrWhiteSpace(dbPath) && File.Exists(dbPath))
        {
            using var store = new SqliteStore(dbPath);
            extractedKeys = store.GetExtractedLineKeys();
        }
        else
        {
            extractedKeys = [];
        }

        string fullGame = Path.GetFullPath(gameDir);
        string erbDir = EraTextUtils.ResolveSubDir(fullGame, "ERB");
        string scanRoot = Directory.Exists(erbDir) ? erbDir : fullGame;

        string? normPrefix = string.IsNullOrWhiteSpace(filePrefix)
            ? null
            : filePrefix.Replace('\\', '/').TrimStart('/');

        var erbFiles = Directory.EnumerateFiles(
                scanRoot,
                "*.erb",
                new EnumerationOptions { RecurseSubdirectories = true, MatchCasing = MatchCasing.CaseInsensitive })
            .OrderBy(f => f, StringComparer.OrdinalIgnoreCase)
            .ToList();

        int scannedFiles = 0;
        int totalUnextracted = 0;
        int commentOnlyJp = 0;
        var counts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var items = new List<UnextractedLineItem>();
        int matchedIndex = 0;

        foreach (string file in erbFiles)
        {
            string rel = Path.GetRelativePath(fullGame, file).Replace('\\', '/');
            if (normPrefix != null && !rel.StartsWith(normPrefix, StringComparison.OrdinalIgnoreCase))
                continue;

            scannedFiles++;
            string[] lines = EraTextUtils.ReadGameLines(file);
            bool inSkipBlock = false;
            var debugStack = new Stack<(bool IsDisabled, bool FlipOnElse)>();
            for (int i = 0; i < lines.Length; i++)
            {
                int lineNo = i + 1;
                string raw = lines[i];
                string rawTrim = raw.Trim();
                if (rawTrim.Equals("[SKIPSTART]", StringComparison.OrdinalIgnoreCase))
                {
                    inSkipBlock = true;
                    continue;
                }
                if (rawTrim.Equals("[SKIPEND]", StringComparison.OrdinalIgnoreCase))
                {
                    inSkipBlock = false;
                    continue;
                }
                if (inSkipBlock)
                    continue;

                if (rawTrim.Equals("[IF_DEBUG]", StringComparison.OrdinalIgnoreCase))
                {
                    debugStack.Push((true, true));
                    continue;
                }
                if (rawTrim.Equals("[IF_NDEBUG]", StringComparison.OrdinalIgnoreCase))
                {
                    bool parentDisabled = debugStack.Count > 0 && debugStack.Peek().IsDisabled;
                    debugStack.Push((parentDisabled, true));
                    continue;
                }
                if (rawTrim.StartsWith("[IF ", StringComparison.OrdinalIgnoreCase))
                {
                    bool parentDisabled = debugStack.Count > 0 && debugStack.Peek().IsDisabled;
                    debugStack.Push((parentDisabled, false));
                    continue;
                }
                if (rawTrim.Equals("[ELSE]", StringComparison.OrdinalIgnoreCase))
                {
                    if (debugStack.Count > 0)
                    {
                        var (wasDisabled, flipOnElse) = debugStack.Pop();
                        bool parentDisabled = debugStack.Count > 0 && debugStack.Peek().IsDisabled;
                        bool elseDisabled = flipOnElse ? (parentDisabled || !wasDisabled) : parentDisabled;
                        debugStack.Push((elseDisabled, false));
                    }
                    continue;
                }
                if (rawTrim.Equals("[ENDIF]", StringComparison.OrdinalIgnoreCase))
                {
                    if (debugStack.Count > 0)
                        debugStack.Pop();
                    continue;
                }
                if (debugStack.Count > 0 && debugStack.Peek().IsDisabled)
                    continue;

                if (extractedKeys.Contains((rel, lineNo)))
                    continue;

                string code = EraLineSpanScanner.StripInlineComment(raw).Trim();
                if (string.IsNullOrEmpty(code))
                {
                    if (EraTextUtils.JapaneseCharRegex().IsMatch(raw))
                        commentOnlyJp++;
                    continue;
                }

                if (!EraTextUtils.JapaneseCharRegex().IsMatch(code))
                    continue;

                string cat = ClassifyUnextractedLine(code);
                totalUnextracted++;
                counts[cat] = counts.TryGetValue(cat, out int c) ? c + 1 : 1;

                if (!string.IsNullOrWhiteSpace(category) && !string.Equals(cat, category, StringComparison.OrdinalIgnoreCase))
                    continue;

                if (matchedIndex >= offset && items.Count < limit)
                {
                    items.Add(new UnextractedLineItem(rel, lineNo, cat, code));
                }
                matchedIndex++;
            }
        }

        return new UnextractedScanReport(
            ScannedFiles: scannedFiles,
            TotalUnextractedLines: totalUnextracted,
            CommentOnlyJapaneseLines: commentOnlyJp,
            CategoryCounts: counts,
            Items: items);
    }

    private static string ClassifyUnextractedLine(string code)
    {
        if (code.StartsWith('{') || code.StartsWith('}') || code.StartsWith('"'))
            return "MULTILINE_EXPR";

        string upper = code.ToUpperInvariant();
        if (HasKeywordPrefix(upper, "PRINTBUTTON"))
            return "PRINTBUTTON_EXPR";
        if (HasKeywordPrefix(upper, "CALL") || HasKeywordPrefix(upper, "CALLF") ||
            HasKeywordPrefix(upper, "CALLFORM") || HasKeywordPrefix(upper, "CALLFORMF") ||
            HasKeywordPrefix(upper, "JUMP") || HasKeywordPrefix(upper, "JUMPFORM") ||
            HasKeywordPrefix(upper, "TRYCALL") || HasKeywordPrefix(upper, "TRYCALLFORM") ||
            HasKeywordPrefix(upper, "TRYCCALL") || HasKeywordPrefix(upper, "TRYCCALLFORM") ||
            HasKeywordPrefix(upper, "TRYJUMP") || HasKeywordPrefix(upper, "TRYJUMPFORM") ||
            HasKeywordPrefix(upper, "CATCH"))
            return "CALL_ARG";
        if (HasKeywordPrefix(upper, "IF") || HasKeywordPrefix(upper, "ELSEIF") ||
            HasKeywordPrefix(upper, "SIF") || HasKeywordPrefix(upper, "SELECTCASE") ||
            HasKeywordPrefix(upper, "CASE") || HasKeywordPrefix(upper, "WHILE") ||
            HasKeywordPrefix(upper, "REPEAT"))
            return "CASE_OR_COND";
        if (code.Contains('='))
            return "VAR_ASSIGN";

        return "OTHER";
    }

    private static bool HasKeywordPrefix(string upper, string kw)
    {
        if (!upper.StartsWith(kw, StringComparison.Ordinal))
            return false;
        if (upper.Length == kw.Length)
            return true;
        char next = upper[kw.Length];
        return char.IsWhiteSpace(next) || next is '(' or ',' or ':';
    }
}
