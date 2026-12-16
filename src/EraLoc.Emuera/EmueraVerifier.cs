using EraLoc.Core.Models;
using MinorShift.Emuera.Analysis;

namespace EraLoc.Emuera;

/// <summary>
/// 无头 Emuera 引擎校验器：对原始或导出后的游戏目录执行完整加载与解析，
/// 用于验证翻译写回是否引入新的标识符错误或脚本语法错误。
/// </summary>
public sealed class EmueraVerifier
{
    public EmueraVerifyReport Verify(string gameDirectory, int sampleLimit = 30)
    {
        if (string.IsNullOrWhiteSpace(gameDirectory) || !Directory.Exists(gameDirectory))
            throw new DirectoryNotFoundException($"Game directory not found: {gameDirectory}");

        var res = EmueraAnalyzer.AnalyzeProject(gameDirectory);
        return BuildReport(res, sampleLimit);
    }

    public EmueraBaselineDiffReport VerifyWithBaseline(string gameDirectory, string baselineDirectory, int sampleLimit = 30)
    {
        if (string.IsNullOrWhiteSpace(gameDirectory) || !Directory.Exists(gameDirectory))
            throw new DirectoryNotFoundException($"Game directory not found: {gameDirectory}");
        if (string.IsNullOrWhiteSpace(baselineDirectory) || !Directory.Exists(baselineDirectory))
            throw new DirectoryNotFoundException($"Baseline directory not found: {baselineDirectory}");

        var targetRes = EmueraAnalyzer.AnalyzeProject(gameDirectory);
        var baseRes = EmueraAnalyzer.AnalyzeProject(baselineDirectory);
        return BuildBaselineDiff(targetRes, baseRes, gameDirectory, baselineDirectory, sampleLimit);
    }

    public EmueraBaselineDiffReport VerifyTargetsWithBaseline(
        string gameDirectory,
        string baselineDirectory,
        IReadOnlyList<string> relTargets,
        int sampleLimit = 30)
    {
        if (string.IsNullOrWhiteSpace(gameDirectory) || !Directory.Exists(gameDirectory))
            throw new DirectoryNotFoundException($"Game directory not found: {gameDirectory}");
        if (string.IsNullOrWhiteSpace(baselineDirectory) || !Directory.Exists(baselineDirectory))
            throw new DirectoryNotFoundException($"Baseline directory not found: {baselineDirectory}");

        if (relTargets == null || relTargets.Count == 0)
            return VerifyWithBaseline(gameDirectory, baselineDirectory, sampleLimit);

        var targetRes = EmueraAnalyzer.AnalyzeFiles(gameDirectory, relTargets);
        var baseRes = EmueraAnalyzer.AnalyzeFiles(baselineDirectory, relTargets);
        return BuildBaselineDiff(targetRes, baseRes, gameDirectory, baselineDirectory, sampleLimit);
    }

    public EmueraBaselineDiffReport VerifyAgainstCachedBaseline(
        string gameDirectory,
        IReadOnlyList<BaselineDiagnostic> baselineDiagnostics,
        IReadOnlyList<string>? relTargets = null,
        int sampleLimit = 30)
    {
        if (string.IsNullOrWhiteSpace(gameDirectory) || !Directory.Exists(gameDirectory))
            throw new DirectoryNotFoundException($"Game directory not found: {gameDirectory}");

        bool isIncremental = relTargets is { Count: > 0 };
        var targetRes = isIncremental
            ? EmueraAnalyzer.AnalyzeFiles(gameDirectory, relTargets!)
            : EmueraAnalyzer.AnalyzeProject(gameDirectory);

        IReadOnlyList<BaselineDiagnostic> effectiveBaseline = baselineDiagnostics;
        if (isIncremental)
        {
            var targetSet = new HashSet<string>(
                relTargets!.Select(t => t.Replace('\\', '/').TrimStart('/')),
                StringComparer.OrdinalIgnoreCase);
            effectiveBaseline = baselineDiagnostics
                .Where(b => targetSet.Contains(b.RelFile.Replace('\\', '/').TrimStart('/')))
                .ToList();
        }

        return DiffDiagnosticsAgainstCachedBaseline(
            gameDirectory,
            targetRes.Diagnostics,
            targetRes.FileCount,
            targetRes.ElapsedMs,
            targetRes.Success,
            effectiveBaseline,
            sampleLimit);
    }

    public EmueraBaselineDiffReport DiffDiagnosticsAgainstCachedBaseline(
        string gameDirectory,
        IReadOnlyList<Diagnostic> targetDiagnostics,
        int fileCount,
        double elapsedMs,
        bool success,
        IReadOnlyList<BaselineDiagnostic> baselineDiagnostics,
        int sampleLimit = 30)
    {
        var report = BuildReport(targetDiagnostics, fileCount, elapsedMs, success, sampleLimit);
        var baseline = BuildReportFromBaseline(baselineDiagnostics, fileCount, sampleLimit);

        var baseCounts = new Dictionary<(int Level, string File, int Line, string Message), int>(DiagKeyComparer.Instance);
        foreach (var b in baselineDiagnostics)
        {
            var key = (b.Level, b.RelFile.Replace('\\', '/'), b.LineNo, b.Message ?? string.Empty);
            baseCounts[key] = baseCounts.GetValueOrDefault(key) + 1;
        }

        var newDiagnostics = new List<EmueraDiagnosticItem>();
        foreach (var d in targetDiagnostics.OrderByDescending(x => x.Level).ThenBy(x => x.File).ThenBy(x => x.Line))
        {
            string normFile = NormalizeDiagFile(d.File, gameDirectory);
            string msg = d.Message ?? string.Empty;
            var key = (d.Level, normFile, d.Line, msg);
            if (baseCounts.TryGetValue(key, out int remaining) && remaining > 0)
            {
                baseCounts[key] = remaining - 1;
                continue;
            }

            newDiagnostics.Add(new EmueraDiagnosticItem(d.Level, normFile, d.Line, msg));
        }

        return new EmueraBaselineDiffReport(
            Report: report,
            Baseline: baseline,
            NewLevel1: report.Level1Count - baseline.Level1Count,
            NewLevel2: report.Level2Count - baseline.Level2Count,
            NewLevel3: report.Level3Count - baseline.Level3Count,
            NewDiagnostics: newDiagnostics.Take(Math.Max(0, sampleLimit)).ToList()
        );
    }

    public static EmueraVerifyReport BuildReportFromDiagnostics(
        IReadOnlyList<Diagnostic> diagnostics,
        int fileCount,
        double elapsedMs,
        bool success,
        int sampleLimit = 30) =>
        BuildReport(diagnostics, fileCount, elapsedMs, success, sampleLimit);

    private static EmueraBaselineDiffReport BuildBaselineDiff(
        AnalysisResult targetRes,
        AnalysisResult baseRes,
        string gameDirectory,
        string baselineDirectory,
        int sampleLimit)
    {
        var report = BuildReport(targetRes, sampleLimit);
        var baseline = BuildReport(baseRes, sampleLimit);

        var baseCounts = new Dictionary<(int Level, string File, int Line, string Message), int>(DiagKeyComparer.Instance);
        foreach (var d in baseRes.Diagnostics)
        {
            var key = (d.Level, NormalizeDiagFile(d.File, baselineDirectory), d.Line, d.Message ?? string.Empty);
            baseCounts[key] = baseCounts.GetValueOrDefault(key) + 1;
        }

        var newDiagnostics = new List<EmueraDiagnosticItem>();
        foreach (var d in targetRes.Diagnostics.OrderByDescending(x => x.Level).ThenBy(x => x.File).ThenBy(x => x.Line))
        {
            string normFile = NormalizeDiagFile(d.File, gameDirectory);
            string msg = d.Message ?? string.Empty;
            var key = (d.Level, normFile, d.Line, msg);
            if (baseCounts.TryGetValue(key, out int remaining) && remaining > 0)
            {
                baseCounts[key] = remaining - 1;
                continue;
            }

            newDiagnostics.Add(new EmueraDiagnosticItem(d.Level, normFile, d.Line, msg));
        }

        return new EmueraBaselineDiffReport(
            Report: report,
            Baseline: baseline,
            NewLevel1: report.Level1Count - baseline.Level1Count,
            NewLevel2: report.Level2Count - baseline.Level2Count,
            NewLevel3: report.Level3Count - baseline.Level3Count,
            NewDiagnostics: newDiagnostics.Take(Math.Max(0, sampleLimit)).ToList()
        );
    }

    private static EmueraVerifyReport BuildReport(AnalysisResult res, int sampleLimit) =>
        BuildReport(res.Diagnostics, res.FileCount, res.ElapsedMs, res.Success, sampleLimit);

    private static EmueraVerifyReport BuildReport(
        IReadOnlyList<Diagnostic> diagnostics,
        int fileCount,
        double elapsedMs,
        bool success,
        int sampleLimit)
    {
        int l1 = diagnostics.Count(d => d.Level == 1);
        int l2 = diagnostics.Count(d => d.Level == 2);
        int l3 = diagnostics.Count(d => d.Level >= 3);

        var samples = diagnostics
            .OrderByDescending(d => d.Level)
            .Take(Math.Max(0, sampleLimit))
            .Select(d => new EmueraDiagnosticItem(d.Level, d.File, d.Line, d.Message ?? string.Empty))
            .ToList();

        return new EmueraVerifyReport(
            Success: success,
            FileCount: fileCount,
            ElapsedMs: (long)Math.Round(elapsedMs),
            Level1Count: l1,
            Level2Count: l2,
            Level3Count: l3,
            SampleDiagnostics: samples
        );
    }

    private static EmueraVerifyReport BuildReportFromBaseline(
        IReadOnlyList<BaselineDiagnostic> baselineDiagnostics,
        int fileCount,
        int sampleLimit)
    {
        int l1 = baselineDiagnostics.Count(d => d.Level == 1);
        int l2 = baselineDiagnostics.Count(d => d.Level == 2);
        int l3 = baselineDiagnostics.Count(d => d.Level >= 3);

        var samples = baselineDiagnostics
            .OrderByDescending(d => d.Level)
            .Take(Math.Max(0, sampleLimit))
            .Select(d => new EmueraDiagnosticItem(d.Level, d.RelFile, d.LineNo, d.Message))
            .ToList();

        return new EmueraVerifyReport(
            Success: l3 == 0,
            FileCount: fileCount,
            ElapsedMs: 0,
            Level1Count: l1,
            Level2Count: l2,
            Level3Count: l3,
            SampleDiagnostics: samples
        );
    }

    private static string NormalizeDiagFile(string? file, string rootDir)
    {
        if (string.IsNullOrWhiteSpace(file))
            return string.Empty;

        string norm = file.Replace('\\', '/');
        string rootNorm = Path.GetFullPath(rootDir).Replace('\\', '/').TrimEnd('/');
        if (norm.StartsWith(rootNorm + "/", StringComparison.OrdinalIgnoreCase))
            norm = norm[(rootNorm.Length + 1)..];

        return norm;
    }

    private sealed class DiagKeyComparer : IEqualityComparer<(int Level, string File, int Line, string Message)>
    {
        public static readonly DiagKeyComparer Instance = new();

        public bool Equals((int Level, string File, int Line, string Message) x, (int Level, string File, int Line, string Message) y) =>
            x.Level == y.Level &&
            x.Line == y.Line &&
            string.Equals(x.File, y.File, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(x.Message, y.Message, StringComparison.Ordinal);

        public int GetHashCode((int Level, string File, int Line, string Message) obj) =>
            HashCode.Combine(
                obj.Level,
                StringComparer.OrdinalIgnoreCase.GetHashCode(obj.File ?? string.Empty),
                obj.Line,
                StringComparer.Ordinal.GetHashCode(obj.Message ?? string.Empty));
    }
}
