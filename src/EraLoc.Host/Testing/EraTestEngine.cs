using System.Diagnostics;
using System.Globalization;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using EraLoc.Core.Models;
using EraLoc.Core.Validation;
using EraLoc.Emuera;
using EraLoc.Store;
using MinorShift.Emuera.Analysis;
using MinorShift.Emuera.Headless;

namespace EraLoc.Host.Translation;

public enum EraTestProfile
{
    Fast = 0,
    Standard = 1,
    Full = 2
}

public sealed record EraTestIssue(
    [property: JsonPropertyName("stage")] string Stage,
    [property: JsonPropertyName("severity")] string Severity,
    [property: JsonPropertyName("code")] string Code,
    [property: JsonPropertyName("file")] string? File,
    [property: JsonPropertyName("line")] int? Line,
    [property: JsonPropertyName("function")] string? Function,
    [property: JsonPropertyName("message")] string Message,
    [property: JsonPropertyName("hint")] string? Hint = null
);

public sealed record EraTestStageSummary(
    [property: JsonPropertyName("stage")] string Stage,
    [property: JsonPropertyName("status")] string Status,
    [property: JsonPropertyName("elapsedMs")] double ElapsedMs,
    [property: JsonPropertyName("issueCount")] int IssueCount,
    [property: JsonPropertyName("summary")] string Summary
);

public sealed record UncoveredTranslatedSample(
    [property: JsonPropertyName("relFile")] string RelFile,
    [property: JsonPropertyName("lineNo")] int LineNo,
    [property: JsonPropertyName("funcName")] string FuncName,
    [property: JsonPropertyName("branchPath")] string BranchPath
);

public sealed record TranslatedCoverageSummary(
    [property: JsonPropertyName("totalTranslatedErbLines")] int TotalTranslatedErbLines,
    [property: JsonPropertyName("coveredTranslatedErbLines")] int CoveredTranslatedErbLines,
    [property: JsonPropertyName("translatedCoveragePercent")] double TranslatedCoveragePercent,
    [property: JsonPropertyName("uncoveredSamples")] IReadOnlyList<UncoveredTranslatedSample> UncoveredSamples
);

public sealed record EraTestReport(
    [property: JsonPropertyName("ok")] bool Ok,
    [property: JsonPropertyName("profile")] string Profile,
    [property: JsonPropertyName("gameDir")] string GameDir,
    [property: JsonPropertyName("baselineDir")] string? BaselineDir,
    [property: JsonPropertyName("dbPath")] string? DbPath,
    [property: JsonPropertyName("elapsedMs")] double ElapsedMs,
    [property: JsonPropertyName("errorCount")] int ErrorCount,
    [property: JsonPropertyName("warningCount")] int WarningCount,
    [property: JsonPropertyName("stages")] IReadOnlyList<EraTestStageSummary> Stages,
    [property: JsonPropertyName("issues")] IReadOnlyList<EraTestIssue> Issues,
    [property: JsonPropertyName("coverage")] TranslatedCoverageSummary? Coverage = null,
    [property: JsonPropertyName("outputPreview")] IReadOnlyList<string>? OutputPreview = null
);

public static class EraTestEngine
{
    public static EraTestProfile ParseProfile(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return EraTestProfile.Standard;

        return raw.Trim().ToLowerInvariant() switch
        {
            "fast" or "quick" => EraTestProfile.Fast,
            "standard" or "std" => EraTestProfile.Standard,
            "full" or "deep" => EraTestProfile.Full,
            _ => throw new ArgumentException($"Invalid test profile '{raw}'. Allowed values: fast, standard, full.")
        };
    }

    public static EraTestReport Run(
        string gameDir,
        string? baselineDir = null,
        string? dbPath = null,
        EraTestProfile profile = EraTestProfile.Standard,
        int maxFunctions = 0,
        int autoExploreSteps = 2,
        bool includePreview = false,
        int maxWidthChars = 0,
        Action<string>? progress = null)
    {
        if (string.IsNullOrWhiteSpace(gameDir) || !Directory.Exists(gameDir))
            throw new DirectoryNotFoundException($"Game directory not found: {gameDir}");

        var totalSw = Stopwatch.StartNew();
        var stages = new List<EraTestStageSummary>();
        var issues = new List<EraTestIssue>();
        TranslatedCoverageSummary? coverageSummary = null;
        IReadOnlyList<string>? outputPreview = null;

        int effectiveMaxFuncs = maxFunctions > 0
            ? maxFunctions
            : profile switch
            {
                EraTestProfile.Fast => 0,
                EraTestProfile.Standard => 25,
                EraTestProfile.Full => 60,
                _ => 25
            };

        var emueraConfig = EmueraConfigReader.ReadFromDirectory(gameDir);
        int printCWidth = emueraConfig.PrintCLength ?? TranslationLinter.DefaultMaxPrintCWidth;

        SqliteStore.TranslatedTestTargets? dbTargets = null;
        IReadOnlyList<BaselineDiagnostic>? cachedBaseline = null;
        bool hasDb = !string.IsNullOrWhiteSpace(dbPath) && File.Exists(dbPath);

        // 1. Lint stage (DB-only, millisecond-level)
        progress?.Invoke("[test] Stage: lint...");
        var lintSw = Stopwatch.StartNew();
        if (hasDb)
        {
            using var store = new SqliteStore(dbPath!);
            dbTargets = store.GetTranslatedTestTargets(Math.Max(1, effectiveMaxFuncs));
            if (store.HasPersistedBaselineDiagnostics())
                cachedBaseline = store.GetBaselineDiagnostics();

            var lint = store.LintTranslations(
                maxPrintCWidth: printCWidth,
                maxIssues: 50,
                includeFormatChecks: false,
                includeGlossaryChecks: false);
            lintSw.Stop();

            int lintIssues = 0;
            foreach (var item in lint.Issues)
            {
                string sev = item.Severity == LintSeverity.Error ? "error" : "warning";
                issues.Add(new EraTestIssue(
                    Stage: "lint",
                    Severity: sev,
                    Code: item.Code,
                    File: item.RelFile,
                    Line: item.LineNo,
                    Function: null,
                    Message: item.Message,
                    Hint: item.Hint ?? "Check PRINTC width or excessive label/prose expansion in translation."));
                lintIssues++;
            }

            stages.Add(new EraTestStageSummary(
                Stage: "lint",
                Status: lint.ErrorCount == 0 ? "passed" : "failed",
                ElapsedMs: Math.Round(lintSw.Elapsed.TotalMilliseconds, 1),
                IssueCount: lintIssues,
                Summary: $"Checked {lint.CheckedOccurrences} occurrences: {lint.ErrorCount} errors, {lint.WarningCount} warnings."));
        }
        else
        {
            lintSw.Stop();
            stages.Add(new EraTestStageSummary("lint", "skipped", 0, 0, "No dbPath provided; skipped DB lint."));
        }

        // Static stage policy:
        // - Fast profile: incremental AnalysisFiles against cached baseline (zero baselineDir re-parse if persisted)
        // - Standard/Full profile: reuse HeadlessRuntimeSession.Initialize diagnostics (single full load!)
        bool hasStaticBaseline = cachedBaseline != null || !string.IsNullOrWhiteSpace(baselineDir);
        bool runStatic = profile == EraTestProfile.Full || hasStaticBaseline;
        bool deferStaticToRuntimeInit = runStatic && profile != EraTestProfile.Fast;
        EraTestStageSummary? deferredStaticStage = null;

        if (!deferStaticToRuntimeInit)
        {
            progress?.Invoke("[test] Stage: static...");
            var staticSw = Stopwatch.StartNew();
            if (runStatic)
            {
                var verifier = new EmueraVerifier();
                bool useIncremental = dbTargets is { TranslatedErbFiles.Count: > 0 };
                if (cachedBaseline != null)
                {
                    var diff = verifier.VerifyAgainstCachedBaseline(
                        gameDir,
                        cachedBaseline,
                        useIncremental ? dbTargets!.TranslatedErbFiles : null);
                    staticSw.Stop();
                    stages.Add(BuildBaselineStaticStageSummary(diff, useIncremental, dbTargets?.TranslatedErbFiles.Count ?? 0, staticSw.Elapsed.TotalMilliseconds, issues, cached: true));
                }
                else if (!string.IsNullOrWhiteSpace(baselineDir))
                {
                    var diff = useIncremental
                        ? verifier.VerifyTargetsWithBaseline(gameDir, baselineDir!, dbTargets!.TranslatedErbFiles)
                        : verifier.VerifyWithBaseline(gameDir, baselineDir!);
                    staticSw.Stop();
                    stages.Add(BuildBaselineStaticStageSummary(diff, useIncremental, dbTargets?.TranslatedErbFiles.Count ?? 0, staticSw.Elapsed.TotalMilliseconds, issues, cached: false));
                }
                else
                {
                    var rep = verifier.Verify(gameDir);
                    staticSw.Stop();
                    stages.Add(BuildNoBaselineStaticStageSummary(rep, staticSw.Elapsed.TotalMilliseconds, issues));
                }
            }
            else
            {
                staticSw.Stop();
                stages.Add(new EraTestStageSummary("static", "skipped", 0, 0, "No baselineDir or cached baseline provided for fast profile."));
            }
        }

        // 3. Headless Runtime stage (single init + snapshot reuse)
        progress?.Invoke("[test] Stage: runtime...");
        var rtSw = Stopwatch.StartNew();
        bool checkBaselineUnimplemented = false;
        string? unimplementedSample = null;
        string? runtimeExceptionMessage = null;
        List<BatchTestCase>? failedBatchCases = null;
        var failedExplorePaths = new List<IReadOnlyList<string>>();
        var currentExploreInputs = new List<string>();
        bool staticCompletedFromRuntime = false;
        IReadOnlyList<Diagnostic>? capturedInitDiagnostics = null;
        bool capturedInitOk = false;
        double capturedInitMs = 0;

        try
        {
            using (var session = new HeadlessRuntimeSession())
            {
            var initSw = Stopwatch.StartNew();
            bool initOk = session.Initialize(gameDir);
            initSw.Stop();

            if (deferStaticToRuntimeInit)
            {
                capturedInitDiagnostics = session.InitDiagnostics.ToArray();
                capturedInitOk = initOk;
                capturedInitMs = initSw.Elapsed.TotalMilliseconds;
            }

            if (!initOk)
            {
                var initErrors = session.InitErrors;
                if (initErrors.Any(IsUnimplementedError) && !string.IsNullOrWhiteSpace(baselineDir))
                {
                    checkBaselineUnimplemented = true;
                    unimplementedSample = initErrors.FirstOrDefault(IsUnimplementedError);
                }
                else
                {
                    rtSw.Stop();
                    string firstErr = initErrors.Count > 0 ? initErrors[0] : "HeadlessRuntimeSession.Initialize returned false.";
                    var (fPath, fLine) = TryExtractFileAndLine(gameDir, firstErr);
                    issues.Add(new EraTestIssue(
                        "runtime", "error", "RUNTIME_INIT_FAILED", fPath, fLine, null,
                        initErrors.Count > 0 ? $"HeadlessRuntimeSession.Initialize failed: {firstErr}" : firstErr));
                    stages.Add(new EraTestStageSummary("runtime", "failed", Math.Round(rtSw.Elapsed.TotalMilliseconds, 1), 1, "Failed to initialize headless runtime."));
                }
            }
            else
            {
                var cases = new List<BatchTestCase>
                {
                    new("smoke_title", "SYSTEM_TITLE", UseTitleFlow: true, AutoEnsureCharacter: true)
                };

                if (profile != EraTestProfile.Fast && dbTargets is { TranslatedFunctions.Count: > 0 })
                {
                    foreach (string fn in dbTargets.TranslatedFunctions)
                    {
                        if (fn.Equals("SYSTEM_TITLE", StringComparison.OrdinalIgnoreCase))
                            continue;
                        cases.Add(new BatchTestCase($"fn_{fn}", fn, UseTitleFlow: false, AutoEnsureCharacter: true));
                    }
                }

                var batchReport = session.RunBatch(new BatchRunRequest(
                    Cases: cases,
                    MaxLineWidthChars: maxWidthChars,
                    CheckUnresolvedPlaceholders: true,
                    IncludeOutputPreview: true,
                    DetectResidualJapanese: profile != EraTestProfile.Fast));

                int rtIssueCount = 0;
                var failedCaseMap = new Dictionary<string, BatchTestCase>(StringComparer.OrdinalIgnoreCase);
                foreach (var fail in batchReport.Failures)
                {
                    var matchingCase = cases.FirstOrDefault(c => c.FuncName.Equals(fail.FuncName, StringComparison.OrdinalIgnoreCase));
                    foreach (var bi in fail.Issues)
                    {
                        string sev = bi.Code is "RUNTIME_ERROR" or "HTML_PRINT_ERROR" or "PLACEHOLDER_UNRESOLVED"
                            ? "error"
                            : "warning";
                        var (fPath, fLine) = TryExtractFileAndLine(gameDir, bi.Message);
                        issues.Add(new EraTestIssue(
                            Stage: "runtime",
                            Severity: sev,
                            Code: bi.Code,
                            File: fPath,
                            Line: fLine,
                            Function: fail.FuncName,
                            Message: bi.Message,
                            Hint: bi.LineText));
                        rtIssueCount++;

                        if (sev == "error" && matchingCase != null)
                            failedCaseMap.TryAdd(matchingCase.CaseId, matchingCase);
                    }
                }

                if (includePreview || profile == EraTestProfile.Fast || failedCaseMap.Count > 0)
                {
                    if (batchReport.CaseOutputs is { Count: > 0 })
                    {
                        var failedOutput = failedCaseMap.Count > 0
                            ? batchReport.CaseOutputs.FirstOrDefault(o => failedCaseMap.ContainsKey(o.CaseId) && o.OutputLines.Count > 0)
                            : null;
                        outputPreview = (failedOutput ?? batchReport.CaseOutputs[0]).OutputLines;
                    }
                }

                // Auto-explore button probe from SYSTEM_TITLE in Standard/Full
                int exploreStepsExecuted = 0;
                if (profile != EraTestProfile.Fast && autoExploreSteps > 0)
                {
                    byte[] snap = session.CaptureSnapshot();
                    try
                    {
                        var step = session.BeginTitle();
                        var topButtons = step.Buttons
                            .Where(b => b.IsInteger && !string.IsNullOrWhiteSpace(b.Value))
                            .Select(b => b.Value)
                            .Distinct()
                            .Take(2)
                            .ToList();
                        if (topButtons.Count == 0 && step.IsWaitingForInput)
                        {
                            topButtons = ExtractBracketButtonChoices(step.OutputLines).Take(2).ToList();
                        }

                        foreach (string btnVal in topButtons)
                        {
                            session.RestoreSnapshot(snap);
                            currentExploreInputs.Clear();
                            var cur = session.BeginTitle();
                            string nextVal = btnVal;
                            for (int s = 0; s < autoExploreSteps && cur.IsWaitingForInput; s++)
                            {
                                currentExploreInputs.Add(nextVal);
                                cur = long.TryParse(nextVal, NumberStyles.Integer, CultureInfo.InvariantCulture, out long n)
                                    ? session.SendInteger(n)
                                    : session.SendString(nextVal);
                                exploreStepsExecuted++;

                                bool stepHitUnimplemented = false;
                                if (cur.Errors.Count > 0 && (outputPreview == null || outputPreview.Count == 0))
                                    outputPreview = cur.OutputLines;

                                foreach (string err in cur.Errors)
                                {
                                    if (IsUnimplementedError(err))
                                        stepHitUnimplemented = true;
                                    var (fPath, fLine) = TryExtractFileAndLine(gameDir, err);
                                    issues.Add(new EraTestIssue(
                                        Stage: "runtime",
                                        Severity: "error",
                                        Code: err.StartsWith("HTML_PRINT_ERROR", StringComparison.Ordinal) ? "HTML_PRINT_ERROR" : "RUNTIME_ERROR",
                                        File: fPath,
                                        Line: fLine,
                                        Function: $"EXPLORE_BTN_{btnVal}_STEP_{s + 1}",
                                        Message: err));
                                    rtIssueCount++;
                                }
                                if (stepHitUnimplemented)
                                    failedExplorePaths.Add(currentExploreInputs.ToArray());

                                nextVal = cur.Buttons.FirstOrDefault(b => !string.IsNullOrWhiteSpace(b.Value))?.Value
                                    ?? ExtractBracketButtonChoices(cur.OutputLines).FirstOrDefault()
                                    ?? "0";
                            }
                            currentExploreInputs.Clear();
                        }
                    }
                    finally
                    {
                        session.RestoreSnapshot(snap);
                    }
                }

                // Coverage cross-reference against translated ERB lines
                if (profile != EraTestProfile.Fast && dbTargets is { TranslatedErbLines.Count: > 0 })
                {
                    var uncoveredSet = new HashSet<(string File, int Line)>();
                    foreach (var f in batchReport.Coverage.UncoveredByFile)
                    {
                        foreach (int ln in f.UncoveredLines)
                            uncoveredSet.Add((f.File.Replace('\\', '/'), ln));
                    }

                    int totalTr = dbTargets.TranslatedErbLines.Count;
                    int uncoveredTr = 0;
                    var samples = new List<UncoveredTranslatedSample>();
                    foreach (var tl in dbTargets.TranslatedErbLines)
                    {
                        if (uncoveredSet.Contains((tl.RelFile, tl.LineNo)))
                        {
                            uncoveredTr++;
                            if (samples.Count < 15)
                                samples.Add(new UncoveredTranslatedSample(tl.RelFile, tl.LineNo, tl.FuncName, tl.BranchPath));
                        }
                    }
                    int coveredTr = totalTr - uncoveredTr;
                    double pct = totalTr == 0 ? 100.0 : Math.Round(coveredTr * 100.0 / totalTr, 1);
                    coverageSummary = new TranslatedCoverageSummary(totalTr, coveredTr, pct, samples);
                }

                var rtErrors = issues.Where(i => i.Stage == "runtime" && i.Severity == "error").ToList();
                bool onlyUnimplementedErrors = rtErrors.Count > 0
                    && rtErrors.All(e => e.Code == "RUNTIME_ERROR")
                    && rtErrors.GroupBy(e => e.Function ?? string.Empty, StringComparer.OrdinalIgnoreCase).All(g => g.Any(e => IsUnimplementedError(e.Message)));
                if (onlyUnimplementedErrors && !string.IsNullOrWhiteSpace(baselineDir))
                {
                    checkBaselineUnimplemented = true;
                    unimplementedSample = rtErrors.First(e => IsUnimplementedError(e.Message)).Message;
                    failedBatchCases = failedCaseMap.Values.ToList();
                }
                else
                {
                    rtSw.Stop();
                    bool rtOk = rtErrors.Count == 0;
                    stages.Add(new EraTestStageSummary(
                        Stage: "runtime",
                        Status: rtOk ? "passed" : "failed",
                        ElapsedMs: Math.Round(rtSw.Elapsed.TotalMilliseconds, 1),
                        IssueCount: rtIssueCount,
                        Summary: $"Ran {batchReport.TotalCases} cases ({batchReport.PassedCases} passed, {batchReport.FailedCases} failed) + {exploreStepsExecuted} auto-explore steps."));
                }
            }
            }
            if (deferStaticToRuntimeInit && capturedInitDiagnostics != null)
            {
                staticCompletedFromRuntime = true;
                deferredStaticStage = BuildStaticStageFromRuntimeInit(
                    gameDir,
                    baselineDir,
                    cachedBaseline,
                    capturedInitDiagnostics,
                    capturedInitOk,
                    capturedInitMs,
                    issues);
            }
        }
        catch (Exception ex)
        {
            if (deferStaticToRuntimeInit && !staticCompletedFromRuntime)
            {
                staticCompletedFromRuntime = true;
                deferredStaticStage = BuildFallbackStaticStage(gameDir, baselineDir, cachedBaseline, issues);
            }

            if (IsUnimplementedError(ex.Message) && !string.IsNullOrWhiteSpace(baselineDir))
            {
                checkBaselineUnimplemented = true;
                unimplementedSample = ex.Message;
                runtimeExceptionMessage = ex.Message;
                if (currentExploreInputs.Count > 0)
                    failedExplorePaths.Add(currentExploreInputs.ToArray());
                if (profile != EraTestProfile.Fast && dbTargets is { TranslatedFunctions.Count: > 0 })
                {
                    failedBatchCases = dbTargets.TranslatedFunctions
                        .Select(fn => new BatchTestCase($"fn_{fn}", fn, UseTitleFlow: fn.Equals("SYSTEM_TITLE", StringComparison.OrdinalIgnoreCase), AutoEnsureCharacter: true))
                        .ToList();
                }
            }
            else
            {
                rtSw.Stop();
                var (fPath, fLine) = TryExtractFileAndLine(gameDir, ex.Message);
                issues.Add(new EraTestIssue("runtime", "error", "RUNTIME_EXCEPTION", fPath, fLine, null, ex.Message));
                stages.Add(new EraTestStageSummary("runtime", "failed", Math.Round(rtSw.Elapsed.TotalMilliseconds, 1), 1, $"Runtime crashed: {ex.Message}"));
            }
        }

        if (checkBaselineUnimplemented)
        {
            bool baselineHitsUnimplemented = BaselineAlsoHitsUnimplemented(baselineDir!, failedBatchCases, failedExplorePaths);
            rtSw.Stop();
            if (baselineHitsUnimplemented)
            {
                for (int idx = 0; idx < issues.Count; idx++)
                {
                    if (issues[idx].Stage == "runtime" && issues[idx].Severity == "error" && issues[idx].Code == "RUNTIME_ERROR")
                    {
                        issues[idx] = issues[idx] with
                        {
                            Severity = "warning",
                            Code = "RUNTIME_BASELINE_UNIMPLEMENTED",
                            Hint = "Baseline also hits '未実装' (unimplemented EM/EE instruction in headless runtime); not caused by translation."
                        };
                    }
                }
                if (!issues.Any(i => i.Stage == "runtime" && i.Code == "RUNTIME_BASELINE_UNIMPLEMENTED"))
                {
                    var (fPath, fLine) = TryExtractFileAndLine(gameDir, unimplementedSample ?? string.Empty);
                    issues.Add(new EraTestIssue(
                        Stage: "runtime",
                        Severity: "warning",
                        Code: "RUNTIME_BASELINE_UNIMPLEMENTED",
                        File: fPath,
                        Line: fLine,
                        Function: null,
                        Message: unimplementedSample ?? "Headless runtime hit '未実装' (unimplemented instruction), and baseline directory also fails with '未実装'.",
                        Hint: "Baseline also hits '未実装' (unimplemented EM/EE instruction in headless runtime); not caused by translation."));
                }
                int rtIssueCount = issues.Count(i => i.Stage == "runtime");
                stages.Add(new EraTestStageSummary(
                    Stage: "runtime",
                    Status: "warning",
                    ElapsedMs: Math.Round(rtSw.Elapsed.TotalMilliseconds, 1),
                    IssueCount: rtIssueCount,
                    Summary: "Runtime hit '未実装' (unimplemented instruction), matching baseline; downgraded to warning."));
            }
            else
            {
                if (!issues.Any(i => i.Stage == "runtime" && i.Severity == "error"))
                {
                    var (fPath, fLine) = TryExtractFileAndLine(gameDir, unimplementedSample ?? string.Empty);
                    issues.Add(new EraTestIssue(
                        Stage: "runtime",
                        Severity: "error",
                        Code: runtimeExceptionMessage != null ? "RUNTIME_EXCEPTION" : "RUNTIME_INIT_FAILED",
                        File: fPath,
                        Line: fLine,
                        Function: null,
                        Message: unimplementedSample ?? "Headless runtime failed with '未実装' (baseline did not)."));
                }
                int rtIssueCount = issues.Count(i => i.Stage == "runtime");
                stages.Add(new EraTestStageSummary(
                    Stage: "runtime",
                    Status: "failed",
                    ElapsedMs: Math.Round(rtSw.Elapsed.TotalMilliseconds, 1),
                    IssueCount: rtIssueCount,
                    Summary: "Runtime failed with '未実装' while baseline did not."));
            }
        }

        if (deferredStaticStage != null)
        {
            int insertIdx = Math.Min(1, stages.Count);
            stages.Insert(insertIdx, deferredStaticStage);
        }

        // 4. Unextracted Japanese scan (Full only)
        if (profile == EraTestProfile.Full && hasDb)
        {
            progress?.Invoke("[test] Stage: unextracted scan...");
            var scanSw = Stopwatch.StartNew();
            var scan = HostWorkflows.ScanUnextracted(gameDir, dbPath!, limit: 30);
            scanSw.Stop();
            int scanIssues = 0;
            foreach (var item in scan.Items)
            {
                issues.Add(new EraTestIssue(
                    Stage: "unextracted",
                    Severity: "info",
                    Code: "UNEXTRACTED_JAPANESE",
                    File: item.RelFile,
                    Line: item.LineNo,
                    Function: null,
                    Message: $"{item.Category}: {item.Text}",
                    Hint: "Add via set-call-rules if this is a custom print/menu function."));
                scanIssues++;
            }
            stages.Add(new EraTestStageSummary(
                Stage: "unextracted",
                Status: "passed",
                ElapsedMs: Math.Round(scanSw.Elapsed.TotalMilliseconds, 1),
                IssueCount: scanIssues,
                Summary: $"Found {scan.TotalUnextractedLines} unextracted Japanese lines (showing top {scanIssues})."));
        }

        totalSw.Stop();
        int errorCount = issues.Count(i => i.Severity == "error");
        int warningCount = issues.Count(i => i.Severity == "warning");

        return new EraTestReport(
            Ok: errorCount == 0,
            Profile: profile.ToString().ToLowerInvariant(),
            GameDir: gameDir,
            BaselineDir: baselineDir,
            DbPath: dbPath,
            ElapsedMs: Math.Round(totalSw.Elapsed.TotalMilliseconds, 1),
            ErrorCount: errorCount,
            WarningCount: warningCount,
            Stages: stages,
            Issues: issues,
            Coverage: coverageSummary,
            OutputPreview: outputPreview);
    }

    private static EraTestStageSummary BuildStaticStageFromRuntimeInit(
        string gameDir,
        string? baselineDir,
        IReadOnlyList<BaselineDiagnostic>? cachedBaseline,
        IReadOnlyList<Diagnostic> initDiagnostics,
        bool initOk,
        double elapsedMs,
        List<EraTestIssue> issues)
    {
        var verifier = new EmueraVerifier();
        int erbCount = CountErbFiles(gameDir);
        if (cachedBaseline != null)
        {
            var diff = verifier.DiffDiagnosticsAgainstCachedBaseline(
                gameDir,
                initDiagnostics,
                erbCount,
                elapsedMs,
                initOk,
                cachedBaseline);
            return BuildBaselineStaticStageSummary(diff, isIncremental: false, erbCount, elapsedMs, issues, cached: true);
        }

        if (!string.IsNullOrWhiteSpace(baselineDir))
        {
            var baseReport = verifier.Verify(baselineDir);
            var fallbackBaseline = baseReport.SampleDiagnostics
                .Select(d => new BaselineDiagnostic(d.Level, NormalizeDiagRel(d.File, baselineDir), d.Line, d.Message))
                .ToList();
            if (baseReport.Level1Count + baseReport.Level2Count + baseReport.Level3Count <= fallbackBaseline.Count)
            {
                var diff = verifier.DiffDiagnosticsAgainstCachedBaseline(
                    gameDir,
                    initDiagnostics,
                    erbCount,
                    elapsedMs,
                    initOk,
                    fallbackBaseline);
                return BuildBaselineStaticStageSummary(diff, isIncremental: false, erbCount, elapsedMs, issues, cached: false);
            }
            var fullDiff = verifier.VerifyWithBaseline(gameDir, baselineDir);
            return BuildBaselineStaticStageSummary(fullDiff, isIncremental: false, erbCount, fullDiff.Report.ElapsedMs, issues, cached: false);
        }

        var rep = EmueraVerifier.BuildReportFromDiagnostics(initDiagnostics, erbCount, elapsedMs, initOk);
        return BuildNoBaselineStaticStageSummary(rep, elapsedMs, issues);
    }

    private static EraTestStageSummary BuildFallbackStaticStage(
        string gameDir,
        string? baselineDir,
        IReadOnlyList<BaselineDiagnostic>? cachedBaseline,
        List<EraTestIssue> issues)
    {
        var staticSw = Stopwatch.StartNew();
        var verifier = new EmueraVerifier();
        if (cachedBaseline != null)
        {
            var diff = verifier.VerifyAgainstCachedBaseline(gameDir, cachedBaseline);
            staticSw.Stop();
            return BuildBaselineStaticStageSummary(diff, isIncremental: false, diff.Report.FileCount, staticSw.Elapsed.TotalMilliseconds, issues, cached: true);
        }
        if (!string.IsNullOrWhiteSpace(baselineDir))
        {
            var diff = verifier.VerifyWithBaseline(gameDir, baselineDir);
            staticSw.Stop();
            return BuildBaselineStaticStageSummary(diff, isIncremental: false, diff.Report.FileCount, staticSw.Elapsed.TotalMilliseconds, issues, cached: false);
        }
        var rep = verifier.Verify(gameDir);
        staticSw.Stop();
        return BuildNoBaselineStaticStageSummary(rep, staticSw.Elapsed.TotalMilliseconds, issues);
    }

    private static EraTestStageSummary BuildBaselineStaticStageSummary(
        EmueraBaselineDiffReport diff,
        bool isIncremental,
        int targetFileCount,
        double elapsedMs,
        List<EraTestIssue> issues,
        bool cached)
    {
        int staticIssues = 0;
        foreach (var d in diff.NewDiagnostics)
        {
            if (d.Level < 2) continue;
            issues.Add(new EraTestIssue(
                Stage: "static",
                Severity: d.Level >= 3 ? "error" : "warning",
                Code: $"NEW_ENGINE_L{d.Level}",
                File: d.File,
                Line: d.Line,
                Function: null,
                Message: d.Message,
                Hint: "New diagnostic compared against baseline; inspect the translated line or surrounding syntax."));
            staticIssues++;
        }

        string staticStatus = diff.NewLevel3 > 0
            ? "failed"
            : diff.NewLevel2 > 0
                ? "warning"
                : "passed";
        string modeLabel = isIncremental ? $"incremental ({targetFileCount} files)" : $"full ({diff.Report.FileCount} files)";
        string cacheTag = cached ? ", cached baseline" : string.Empty;
        return new EraTestStageSummary(
            Stage: "static",
            Status: staticStatus,
            ElapsedMs: Math.Round(elapsedMs, 1),
            IssueCount: staticIssues,
            Summary: $"{modeLabel}{cacheTag}: newL2={diff.NewLevel2}, newL3={diff.NewLevel3} (baseline L2={diff.Baseline.Level2Count}).");
    }

    private static EraTestStageSummary BuildNoBaselineStaticStageSummary(
        EmueraVerifyReport rep,
        double elapsedMs,
        List<EraTestIssue> issues)
    {
        int staticIssues = 0;
        foreach (var d in rep.SampleDiagnostics.Where(x => x.Level >= 2))
        {
            issues.Add(new EraTestIssue(
                Stage: "static",
                Severity: d.Level >= 3 ? "error" : "warning",
                Code: $"ENGINE_L{d.Level}",
                File: d.File,
                Line: d.Line,
                Function: null,
                Message: d.Message));
            staticIssues++;
        }
        string noBaseStatus = rep.Level3Count > 0
            ? "failed"
            : rep.Level2Count > 0
                ? "warning"
                : "passed";
        return new EraTestStageSummary(
            Stage: "static",
            Status: noBaseStatus,
            ElapsedMs: Math.Round(elapsedMs, 1),
            IssueCount: staticIssues,
            Summary: $"Full verify without baseline ({rep.FileCount} files): L2={rep.Level2Count}, L3={rep.Level3Count}.");
    }

    private static int CountErbFiles(string gameDir)
    {
        string erbDir = Path.Combine(gameDir, "ERB");
        if (!Directory.Exists(erbDir))
            erbDir = Path.Combine(gameDir, "erb");
        if (!Directory.Exists(erbDir))
            return 0;
        return Directory.EnumerateFiles(erbDir, "*.erb", new EnumerationOptions { RecurseSubdirectories = true, MatchCasing = MatchCasing.CaseInsensitive }).Count();
    }

    private static string NormalizeDiagRel(string? file, string rootDir)
    {
        if (string.IsNullOrWhiteSpace(file))
            return string.Empty;
        string norm = file.Replace('\\', '/');
        string rootNorm = Path.GetFullPath(rootDir).Replace('\\', '/').TrimEnd('/');
        if (norm.StartsWith(rootNorm + "/", StringComparison.OrdinalIgnoreCase))
            norm = norm[(rootNorm.Length + 1)..];
        return norm;
    }

    private static bool IsUnimplementedError(string? message) =>
        !string.IsNullOrEmpty(message) && message.Contains("未実装", StringComparison.Ordinal);

    private static bool BaselineAlsoHitsUnimplemented(
        string baselineDir,
        IReadOnlyList<BatchTestCase>? failedBatchCases = null,
        IReadOnlyList<IReadOnlyList<string>>? explorePaths = null)
    {
        try
        {
            using var baseSession = new HeadlessRuntimeSession();
            bool baseInitOk = baseSession.Initialize(baselineDir);
            if (!baseInitOk)
                return baseSession.InitErrors.Any(IsUnimplementedError);

            if (failedBatchCases is { Count: > 0 })
            {
                var baseBatch = baseSession.RunBatch(new BatchRunRequest(
                    Cases: failedBatchCases,
                    CheckUnresolvedPlaceholders: false,
                    IncludeOutputPreview: false,
                    DetectResidualJapanese: false));
                if (baseBatch.Failures.Any(f => f.Issues.Any(bi => IsUnimplementedError(bi.Message))))
                    return true;
            }
            else
            {
                var step = baseSession.BeginTitle();
                if (step.Errors.Any(IsUnimplementedError))
                    return true;
            }

            if (explorePaths is { Count: > 0 })
            {
                byte[] baseSnap = baseSession.CaptureSnapshot();
                try
                {
                    foreach (var path in explorePaths)
                    {
                        baseSession.RestoreSnapshot(baseSnap);
                        var cur = baseSession.BeginTitle();
                        if (cur.Errors.Any(IsUnimplementedError))
                            return true;

                        foreach (string input in path)
                        {
                            if (!cur.IsWaitingForInput)
                                break;
                            cur = long.TryParse(input, NumberStyles.Integer, CultureInfo.InvariantCulture, out long n)
                                ? baseSession.SendInteger(n)
                                : baseSession.SendString(input);
                            if (cur.Errors.Any(IsUnimplementedError))
                                return true;
                        }
                    }
                }
                finally
                {
                    baseSession.RestoreSnapshot(baseSnap);
                }
            }

            return false;
        }
        catch (Exception ex)
        {
            return IsUnimplementedError(ex.Message);
        }
    }

    private static readonly Regex FileLineRegex =
        new(@"(?:^|[\s(])([A-Za-z0-9_./\\\-\u3040-\u30ff\u4e00-\u9fff]+\.(?:erb|erh|csv)):(\d+)", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static (string? File, int? Line) TryExtractFileAndLine(string gameDir, string? message)
    {
        if (string.IsNullOrWhiteSpace(message))
            return (null, null);

        var m = FileLineRegex.Match(message);
        if (!m.Success)
            return (null, null);

        string rel = NormalizeDiagRel(m.Groups[1].Value, gameDir);
        return int.TryParse(m.Groups[2].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int lineNo)
            ? (rel, lineNo)
            : (rel, null);
    }

    private static readonly Regex BracketBtnRegex =
        new(@"\[\s*(\d{1,4})\s*\]", RegexOptions.Compiled);

    private static IEnumerable<string> ExtractBracketButtonChoices(IReadOnlyList<string> lines)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (string line in lines)
        {
            foreach (Match m in BracketBtnRegex.Matches(line))
            {
                string val = m.Groups[1].Value;
                if (seen.Add(val))
                    yield return val;
            }
        }
    }
}
