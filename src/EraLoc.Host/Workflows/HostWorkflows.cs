using System.Text.Json.Serialization;
using EraLoc.Core.Models;
using EraLoc.Core.Overlay;
using EraLoc.Core.Text;
using EraLoc.Emuera;
using EraLoc.Store;
using MinorShift.Emuera.Headless;

namespace EraLoc.Host.Translation;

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
        int glossarySynced = store.SyncGlossaryToPendingTexts();
        if (glossarySynced > 0)
        {
            seeded = seeded is not null
                ? seeded with { TextsPreTranslated = seeded.TextsPreTranslated + glossarySynced }
                : new BuiltinGlossarySeedReport(0, glossarySynced, 0);
        }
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

        return ErbUnextractedScanner.Scan(gameDir, extractedKeys, filePrefix, category, limit, offset);
    }
}
