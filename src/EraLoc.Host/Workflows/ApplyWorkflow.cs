using EraLoc.Core.Validation;
using EraLoc.Core.Models;
using EraLoc.Emuera;
using EraLoc.Store;

namespace EraLoc.Host.Translation;

public sealed record ApplyWorkflowResult(
    bool Ok,
    string DbPath,
    WriteBackReport Report,
    LintReport LintReport
);

public static class ApplyWorkflow
{
    public static ApplyWorkflowResult Execute(
        string gameDir,
        string outDir,
        string dbPath,
        Action<string>? progress = null)
    {
        var cmp = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        string fullGame = Path.GetFullPath(gameDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        string fullOut = Path.GetFullPath(outDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

        if (fullOut.StartsWith(fullGame + Path.DirectorySeparatorChar, cmp))
        {
            throw new InvalidOperationException(
                $"outDir ('{outDir}') cannot be a subdirectory inside gameDir ('{gameDir}'). Choose a sibling or separate output directory.");
        }

        var emueraConfig = EmueraConfigReader.ReadFromDirectory(gameDir);

        using var store = new SqliteStore(dbPath);
        var occurrences = store.GetWriteBackOccurrences();
        bool hasPersistedSites = store.HasPersistedSymbolLinkageSites();
        var persistedSites = hasPersistedSites ? store.GetSymbolLinkageSites() : null;
        var report = new SourceWriteBack().ApplyToDirectory(
            gameDir,
            outDir,
            occurrences,
            new WriteBackOptions(CompensateAlignmentPadding: true),
            progress,
            persistedSites);

        if (!hasPersistedSites)
        {
            var updatedWarnings = report.Warnings.ToList();
            updatedWarnings.Add(
                "Database has no persisted symbol linkage sites (legacy DB or init without AST); AST-scoped LogicSync replacements (*NAME/CHARANAME/CSTR/SELECTCASE/FINDCHARA) were skipped. Re-run 'init' to enable full symbol linkage.");
            report = report with { Warnings = updatedWarnings };
        }

        if (report.AppliedOccurrences > 0 && EmueraConfigReader.IsJapaneseDefaultFont(emueraConfig.FontName))
        {
            var updatedWarnings = report.Warnings.ToList();
            updatedWarnings.Add(
                $"emuera.config uses Japanese default font '{emueraConfig.FontName}'. Consider switching FontName to a Chinese monospace font if text alignment or glyph fallback issues appear.");
            report = report with { Warnings = updatedWarnings };
        }

        progress?.Invoke("[apply] Running post-apply translation lint...");
        int maxPrintCWidth = emueraConfig.PrintCLength ?? TranslationLinter.DefaultMaxPrintCWidth;
        var lintReport = store.LintTranslations(
            maxPrintCWidth: maxPrintCWidth,
            maxIssues: AgentTranslationDefaults.DefaultLintLimit);

        return new ApplyWorkflowResult(
            Ok: lintReport.ErrorCount == 0,
            DbPath: dbPath,
            Report: report,
            LintReport: lintReport
        );
    }
}
