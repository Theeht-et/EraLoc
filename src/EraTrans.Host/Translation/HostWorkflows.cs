using System.Text.Json.Serialization;
using EraTrans.Core.Models;
using EraTrans.Core.Overlay;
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
    [property: JsonPropertyName("stats")] ProjectStatsReport? Stats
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

    public static InitWorkflowResult Init(string gameDir, string dbPath, bool includeStats = true)
    {
        var bundle = new AstExtractor().ExtractFromGame(gameDir);
        using var store = new SqliteStore(dbPath);
        var diff = store.SaveExtractionWithDiff(bundle);
        var stats = includeStats ? store.GetStats() : null;

        return new InitWorkflowResult(
            Ok: true,
            DbPath: dbPath,
            FunctionCount: bundle.Functions.Count,
            OccurrenceCount: bundle.Items.Count,
            Diagnostics: bundle.Diagnostics,
            Diff: diff,
            Stats: stats
        );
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
        IReadOnlyList<string>? coverageScopeFunctions = null)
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
            CoverageScopeFunctions: coverageScopeFunctions));

        return new RunBatchWorkflowResult(
            Ok: report.FailedCases == 0,
            SmokeMode: isSmoke,
            OverlayApplied: overlay != null,
            OverlayExactCount: overlay?.ExactCount ?? 0,
            OverlayTemplateCount: overlay?.TemplateCount ?? 0,
            Report: report
        );
    }
}
