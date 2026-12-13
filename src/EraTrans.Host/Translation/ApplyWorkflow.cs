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
        bool verify = false)
    {
        var cmp = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        string fullGame = Path.GetFullPath(gameDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        string fullOut = Path.GetFullPath(outDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

        if (fullOut.StartsWith(fullGame + Path.DirectorySeparatorChar, cmp))
        {
            throw new InvalidOperationException(
                $"outDir ('{outDir}') cannot be a subdirectory inside gameDir ('{gameDir}'). Choose a sibling or separate output directory.");
        }


        using var store = new SqliteStore(dbPath);
        var occurrences = store.GetWriteBackOccurrences();
        var report = new SourceWriteBack().ApplyToDirectory(
            gameDir,
            outDir,
            occurrences,
            new WriteBackOptions(preserveCsvIdentifiers));

        var lintReport = store.LintTranslations(maxIssues: AgentTranslationDefaults.DefaultLintLimit);
        EmueraBaselineDiffReport? verifyDiff = verify
            ? new EmueraVerifier().VerifyWithBaseline(outDir, gameDir)
            : null;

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
