using EraTrans.Core.Validation;
using EraTrans.Core.Models;
using EraTrans.Emuera;
using EraTrans.Store;

namespace EraTrans.Host.Translation;

public sealed record ApplyWorkflowResult(
    bool Ok,
    string DbPath,
    WriteBackReport Report,
    LintReport LintReport,
    EmueraVerifyReport? VerifyReport,
    EmueraVerifyReport? BaselineReport,
    int? NewLevel1,
    int? NewLevel2,
    int? NewLevel3,
    IReadOnlyList<EmueraDiagnosticItem>? NewDiagnostics
);

public static class ApplyWorkflow
{
    public static ApplyWorkflowResult Execute(
        string gameDir,
        string outDir,
        string dbPath,
        bool preserveCsvIdentifiers = true,
        bool verify = false,
        CsvWriteBackMode? csvMode = null)
    {
        var cmp = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        string fullGame = Path.GetFullPath(gameDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        string fullOut = Path.GetFullPath(outDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

        if (fullOut.StartsWith(fullGame + Path.DirectorySeparatorChar, cmp))
        {
            throw new InvalidOperationException(
                $"outDir ('{outDir}') cannot be a subdirectory inside gameDir ('{gameDir}'). Choose a sibling or separate output directory.");
        }

        CsvWriteBackMode effectiveCsvMode = csvMode
            ?? (preserveCsvIdentifiers ? CsvWriteBackMode.AliasSidecar : CsvWriteBackMode.OverwriteRaw);

        var emueraConfig = EmueraConfigReader.ReadFromDirectory(gameDir);

        using var store = new SqliteStore(dbPath);
        var occurrences = store.GetWriteBackOccurrences();
        var report = new SourceWriteBack().ApplyToDirectory(
            gameDir,
            outDir,
            occurrences,
            new WriteBackOptions(
                PreserveCsvIdentifiers: preserveCsvIdentifiers,
                CompensateAlignmentPadding: true,
                CsvMode: effectiveCsvMode));

        if (report.AppliedOccurrences > 0 && EmueraConfigReader.IsJapaneseDefaultFont(emueraConfig.FontName))
        {
            var updatedWarnings = report.Warnings.ToList();
            updatedWarnings.Add(
                $"emuera.config uses Japanese default font '{emueraConfig.FontName}'. Consider switching FontName to a Chinese monospace font if text alignment or glyph fallback issues appear.");
            report = report with { Warnings = updatedWarnings };
        }

        int maxPrintCWidth = emueraConfig.PrintCLength ?? TranslationLinter.DefaultMaxPrintCWidth;
        var lintReport = store.LintTranslations(
            maxPrintCWidth: maxPrintCWidth,
            maxIssues: AgentTranslationDefaults.DefaultLintLimit);
        EmueraBaselineDiffReport? verifyDiff = null;
        if (verify)
        {
            var targets = store.GetTranslatedTestTargets(maxFunctions: 500);
            var verifier = new EmueraVerifier();
            verifyDiff = targets.TranslatedErbFiles.Count > 0
                ? verifier.VerifyTargetsWithBaseline(outDir, gameDir, targets.TranslatedErbFiles)
                : verifier.VerifyWithBaseline(outDir, gameDir);
        }

        bool ok = lintReport.ErrorCount == 0
            && (verifyDiff is null || (verifyDiff.NewLevel2 <= 0 && verifyDiff.NewLevel3 <= 0));

        return new ApplyWorkflowResult(
            Ok: ok,
            DbPath: dbPath,
            Report: report,
            LintReport: lintReport,
            VerifyReport: verifyDiff?.Report,
            BaselineReport: verifyDiff?.Baseline,
            NewLevel1: verifyDiff?.NewLevel1,
            NewLevel2: verifyDiff?.NewLevel2,
            NewLevel3: verifyDiff?.NewLevel3,
            NewDiagnostics: verifyDiff?.NewDiagnostics
        );
    }
}
