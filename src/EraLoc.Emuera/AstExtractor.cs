using System.Text.RegularExpressions;
using EraLoc.Core.Models;
using EraLoc.Core.Text;
using MinorShift.Emuera.Analysis;
using MinorShift.Emuera.Headless;
using MinorShift.Emuera.Runtime.Script.Data;
using MinorShift.Emuera.Runtime.Script.Statements;
using MinorShift.Emuera.Runtime.Script.Statements.Expression;
using MinorShift.Emuera.Runtime.Script.Statements.Function;
using MinorShift.Emuera.Runtime.Utils;

namespace EraLoc.Emuera;

public sealed partial class AstExtractor
{
    private static readonly HashSet<FunctionCode> StandardPrintCodes =
    [
        FunctionCode.PRINT, FunctionCode.PRINTL, FunctionCode.PRINTW,
        FunctionCode.PRINTC, FunctionCode.PRINTLC,
        FunctionCode.PRINTK, FunctionCode.PRINTKL, FunctionCode.PRINTKW,
        FunctionCode.PRINTD, FunctionCode.PRINTDL, FunctionCode.PRINTDW,
        FunctionCode.PRINTFORM, FunctionCode.PRINTFORML, FunctionCode.PRINTFORMW,
        FunctionCode.PRINTFORMC, FunctionCode.PRINTFORMLC,
        FunctionCode.PRINTFORMK, FunctionCode.PRINTFORMKL, FunctionCode.PRINTFORMKW,
        FunctionCode.PRINTFORMD, FunctionCode.PRINTFORMDL, FunctionCode.PRINTFORMDW,
        FunctionCode.PRINTPLAIN, FunctionCode.PRINTPLAINFORM,
        FunctionCode.PRINTSINGLE, FunctionCode.PRINTSINGLEFORM,
        FunctionCode.REUSELASTLINE, FunctionCode.DRAWLINEFORM
    ];

    private static readonly HashSet<FunctionCode> PrintButtonCodes =
    [
        FunctionCode.PRINTBUTTON, FunctionCode.PRINTBUTTONC, FunctionCode.PRINTBUTTONLC
    ];

    private static readonly HashSet<FunctionCode> HtmlPrintCodes =
    [
        FunctionCode.HTML_PRINT, FunctionCode.HTML_PRINT_ISLAND
    ];

    private static readonly HashSet<FunctionCode> PrintDataCodes =
    [
        FunctionCode.PRINTDATA, FunctionCode.PRINTDATAL, FunctionCode.PRINTDATAW,
        FunctionCode.PRINTDATAK, FunctionCode.PRINTDATAKL, FunctionCode.PRINTDATAKW,
        FunctionCode.PRINTDATAD, FunctionCode.PRINTDATADL, FunctionCode.PRINTDATADW,
        FunctionCode.STRDATA
    ];

    private static readonly HashSet<FunctionCode> DataSubLineCodes =
    [
        FunctionCode.DATA, FunctionCode.DATAFORM, FunctionCode.DATALIST,
        FunctionCode.ENDLIST, FunctionCode.ENDDATA
    ];

    [GeneratedRegex(@"<[^>]*>")]
    private static partial Regex HtmlTagStripRegex();

    [GeneratedRegex(@"title\s*=\s*(['""])(.*?)\1", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex HtmlTitleAttrRegex();

    public ExtractionBundle ExtractFromGame(string gameDirectory, IReadOnlyList<CallRule>? callRules = null)
    {
        if (!Directory.Exists(gameDirectory))
            throw new DirectoryNotFoundException($"Game directory not found: {gameDirectory}");

        string erbRoot = EraTextUtils.ResolveSubDir(gameDirectory, "ERB");
        string csvRoot = EraTextUtils.ResolveSubDir(gameDirectory, "CSV");

        var outFuncs = new List<ExtractedFunction>();
        var outItems = new List<ExtractedItem>();
        ExtractionDiagnostics? lastDiagnostics = null;
        List<SymbolLinkageSite>? linkageSites = null;

        HashSet<string>? lockedCstrSlots = null;
        if (Directory.Exists(erbRoot))
        {
            var erbScanFiles = Directory.EnumerateFiles(
                erbRoot,
                "*.erb",
                new EnumerationOptions { RecurseSubdirectories = true, MatchCasing = MatchCasing.CaseInsensitive });
            lockedCstrSlots = StringSafetyGraphAnalyzer.CollectLockedCstrSlots(
                erbScanFiles.Select(EraTextUtils.ReadGameLines));
        }

        var csvItems = new List<ExtractedItem>();
        if (Directory.Exists(csvRoot))
        {
            CsvExtractor.ExtractCsvEntries(gameDirectory, csvRoot, csvItems, lockedCstrSlots);
        }
        var csvIdentifierTables = SafeCallAnalyzer.BuildCoreCsvIdentifierTables(csvItems);
        if (Directory.Exists(erbRoot))
        {
            foreach (var (erdTable, erdTerms) in CsvExtractor.ExtractErdProtectedIdentifiers(erbRoot))
            {
                if (!csvIdentifierTables.TryGetValue(erdTable, out var existing))
                {
                    csvIdentifierTables[erdTable] = erdTerms;
                }
                else
                {
                    foreach (string term in erdTerms)
                        existing.Add(term);
                }
            }
        }

        bool astSucceeded = false;
        List<BaselineDiagnostic>? baselineDiagnostics = null;
        if (Directory.Exists(erbRoot) && Directory.Exists(csvRoot))
        {
            astSucceeded = TryExtractWithEmueraAst(gameDirectory, csvRoot, erbRoot, csvIdentifierTables, outFuncs, outItems, out lastDiagnostics, out linkageSites, out baselineDiagnostics, callRules);
        }

        if (!astSucceeded && Directory.Exists(erbRoot))
        {
            ErbRegexFallbackExtractor.ExtractErbWithRegexFallback(gameDirectory, erbRoot, outFuncs, outItems);
        }

        if (Directory.Exists(erbRoot))
        {
            ErbRegexFallbackExtractor.ExtractErhHeaderConstants(gameDirectory, erbRoot, outItems);
        }

        outItems.AddRange(csvItems);

        return new ExtractionBundle(outFuncs, outItems, lastDiagnostics, linkageSites, baselineDiagnostics);
    }

    private bool TryExtractWithEmueraAst(
        string gameDirectory,
        string csvRoot,
        string erbRoot,
        IReadOnlyDictionary<string, HashSet<string>> csvIdentifierTables,
        List<ExtractedFunction> outFuncs,
        List<ExtractedItem> outItems,
        out ExtractionDiagnostics? diagnostics,
        out List<SymbolLinkageSite>? linkageSites,
        out List<BaselineDiagnostic>? baselineDiagnostics,
        IReadOnlyList<CallRule>? callRules = null)
    {
        bool inspected = false;
        ExtractionDiagnostics? localDiag = null;
        List<SymbolLinkageSite>? localSites = null;
        List<BaselineDiagnostic>? localBaselineDiags = null;
        var knownVarNames = GameSymbolRegistry.LoadKnownVarNames(csvRoot, erbRoot);

        var allowRules = new Dictionary<string, HashSet<int>?>(StringComparer.OrdinalIgnoreCase);
        var blockRules = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (callRules != null)
        {
            foreach (var rule in callRules)
            {
                if (string.IsNullOrWhiteSpace(rule.FuncName))
                    continue;
                string name = rule.FuncName.Trim().TrimStart('@');
                if (string.Equals(rule.Mode, "Block", StringComparison.OrdinalIgnoreCase))
                {
                    blockRules.Add(name);
                    allowRules.Remove(name);
                }
                else if (string.Equals(rule.Mode, "Allow", StringComparison.OrdinalIgnoreCase))
                {
                    blockRules.Remove(name);
                    allowRules[name] = rule.ArgIndices is { Count: > 0 }
                        ? new HashSet<int>(rule.ArgIndices)
                        : null;
                }
            }
        }
        var lineCache = new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase);

        string[] GetLines(string fullPath)
        {
            if (!lineCache.TryGetValue(fullPath, out var lines))
            {
                lines = File.Exists(fullPath) ? EraTextUtils.ReadGameLines(fullPath) : [];
                lineCache[fullPath] = lines;
            }
            return lines;
        }

        string ResolveErbFullPath(ScriptPosition? pos)
        {
            if (pos == null || string.IsNullOrEmpty(pos.Value.Filename))
                return string.Empty;

            string rawPath = pos.Value.Filename.Replace('\\', Path.DirectorySeparatorChar);
            if (Path.IsPathRooted(rawPath) && File.Exists(rawPath))
                return rawPath;

            string trimmed = rawPath.TrimStart(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            string fromRoot = Path.DirectorySeparatorChar + trimmed;
            if (File.Exists(fromRoot))
                return fromRoot;

            string fullPath = Path.Combine(erbRoot, trimmed);
            if (!File.Exists(fullPath))
                fullPath = EraTextUtils.ResolveCaseInsensitivePath(erbRoot, trimmed);
            return fullPath;
        }

        string GetRawLine(ScriptPosition? pos)
        {
            if (pos == null || pos.Value.LineNo <= 0)
                return string.Empty;

            string fullPath = ResolveErbFullPath(pos);
            if (string.IsNullOrEmpty(fullPath))
                return string.Empty;

            var lines = GetLines(fullPath);
            int idx = pos.Value.LineNo - 1;
            return idx >= 0 && idx < lines.Length ? lines[idx] : string.Empty;
        }

        string GetRelFile(ScriptPosition? pos)
        {
            string fullPath = ResolveErbFullPath(pos);
            if (string.IsNullOrEmpty(fullPath))
                return string.Empty;

            return Path.GetRelativePath(gameDirectory, fullPath).Replace('\\', '/');
        }

        EmueraAnalyzer.AnalyzeAndInspect(gameDirectory, (analysisResult, _, labelDic, _) =>
        {
            string rootNorm = Path.GetFullPath(gameDirectory).Replace('\\', '/').TrimEnd('/');
            localBaselineDiags = analysisResult.Diagnostics
                .Where(d => d.Level >= 1)
                .Select(d =>
                {
                    string f = (d.File ?? string.Empty).Replace('\\', '/');
                    if (f.StartsWith(rootNorm + "/", StringComparison.OrdinalIgnoreCase))
                        f = f[(rootNorm.Length + 1)..];
                    return new BaselineDiagnostic(d.Level, f, d.Line, d.Message ?? string.Empty);
                })
                .ToList();

            if (labelDic == null)
                return;

            var allLabels = labelDic.GetAllLabels(false);
            if (allLabels.Count == 0)
                return;

            inspected = true;
            localSites = SymbolLinkagePlanner.CollectSitesFromLoadedAst(erbRoot, allLabels, knownVarNames);

            var funcMeta = new Dictionary<string, (string RelFile, int LineCount, bool IsEvent)>(StringComparer.OrdinalIgnoreCase);
            var callEdges = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
            var dynamicCallPrefixes = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);

            var df = AstDataflowAnalyzer.Analyze(
                allLabels, GetRawLine, StandardPrintCodes, PrintButtonCodes, HtmlPrintCodes, DataSubLineCodes);
            var safeCallMap = df.SafeCallMap;
            var unsafeCallMap = df.UnsafeCallMap;
            var formalParamNames = df.FormalParamNames;
            var probeCandidates = new Dictionary<string, HashSet<int>>(StringComparer.OrdinalIgnoreCase);
            if (df.SoftOnlyProbeMap != null)
            {
                foreach (var (pFn, pIndices) in df.SoftOnlyProbeMap)
                {
                    if (blockRules.Contains(pFn) || allowRules.ContainsKey(pFn) || pIndices.Count == 0)
                        continue;
                    probeCandidates[pFn] = new HashSet<int>(pIndices);
                }
            }
            if (probeCandidates.Count > 0)
            {
                var probedSafe = HeadlessProbeAnalyzer.ProbeSafeCallArgs(gameDirectory, probeCandidates, formalParamNames);
                foreach (var (pFn, pIndices) in probedSafe)
                {
                    if (!safeCallMap.TryGetValue(pFn, out var sSet))
                        safeCallMap[pFn] = sSet = [];
                    sSet.UnionWith(pIndices);
                    if (unsafeCallMap.TryGetValue(pFn, out var uSet))
                        uSet.ExceptWith(pIndices);
                }
            }
            int safeCallArgCount = 0;
            int blockedCallArgCount = 0;
            int safeReturnTextCount = 0;
            int logicKeyLockedCount = 0;
            var logicKeyLockedSamples = new HashSet<string>(StringComparer.Ordinal);
            var unresolvedCalls = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

            var allFilePaths = allLabels
                .Select(l => ResolveErbFullPath(l.Position))
                .Where(p => !string.IsNullOrEmpty(p))
                .Distinct(StringComparer.OrdinalIgnoreCase);
            var logicKeyStrings = StringSafetyGraphAnalyzer.CollectLogicKeyStrings(allFilePaths.Select(GetLines));

            foreach (var label in allLabels)
            {
                string fn = label.LabelName;
                string rel = GetRelFile(label.Position);
                callEdges.TryAdd(fn, new HashSet<string>(StringComparer.OrdinalIgnoreCase));
                dynamicCallPrefixes.TryAdd(fn, new HashSet<string>(StringComparer.OrdinalIgnoreCase));

                int count = 1;
                LogicalLine? cur = label.NextLine;
                while (cur != null && cur is not NullLine && cur is not FunctionLabelLine)
                {
                    count++;
                    if (cur is InstructionLine instr)
                    {
                        CallGraphAnalyzer.CollectCallTargets(instr, callEdges[fn], dynamicCallPrefixes[fn], GetRawLine(instr.Position));
                    }
                    cur = cur.NextLine;
                }

                if (funcMeta.TryGetValue(fn, out var existing))
                {
                    funcMeta[fn] = (existing.RelFile, existing.LineCount + count, existing.IsEvent || label.IsEvent);
                }
                else
                {
                    funcMeta[fn] = (rel, count, label.IsEvent);
                }
            }

            var reachable = CallGraphAnalyzer.ComputeReachableFunctions(funcMeta.Keys, callEdges, fn => funcMeta[fn].IsEvent, dynamicCallPrefixes);
            var skeletonDepths = CallGraphAnalyzer.ComputeSkeletonDepths(funcMeta.Keys, callEdges, dynamicCallPrefixes);

            foreach (var (fn, (rel, lineCount, _)) in funcMeta)
            {
                bool isReach = reachable.Contains(fn);
                int? depth = skeletonDepths.TryGetValue(fn, out int d) ? d : null;
                outFuncs.Add(new ExtractedFunction(fn, rel, isReach, ClassifyTier(rel, isReach, depth), lineCount));
            }

            foreach (var label in allLabels)
            {
                string fn = label.LabelName;
                string rel = GetRelFile(label.Position);
                bool isReach = reachable.Contains(fn);
                int? depth = skeletonDepths.TryGetValue(fn, out int d) ? d : null;
                TranslationTier ftier = ClassifyTier(rel, isReach, depth);
                int totalLines = funcMeta[fn].LineCount;
                bool splitLarge = totalLines > 300;

                df.SafeReturnSpans.TryGetValue(fn, out var safeReturnByLine);
                df.SafeAssignSpans.TryGetValue(fn, out var safeAssignByLine);

                var branchPruner = new AstBranchPruner();

                LogicalLine? cur = label.NextLine;
                while (cur != null && cur is not NullLine && cur is not FunctionLabelLine)
                {
                    if (cur is not InstructionLine instr || instr.Position == null)
                    {
                        cur = cur.NextLine;
                        continue;
                    }

                    var code = instr.FunctionCode;

                    if (branchPruner.TryProcessControlFlow(instr, GetRawLine(instr.Position), splitLarge))
                    {
                        cur = cur.NextLine;
                        continue;
                    }

                    if (DataSubLineCodes.Contains(code))
                    {
                        cur = cur.NextLine;
                        continue;
                    }

                    var branchPath = branchPruner.ConsumeBranchPath();
                    string? currentBlock = branchPruner.CurrentLargeBlock;

                    if (PrintDataCodes.Contains(code))
                    {
                        if (instr.dataList != null)
                        {
                            foreach (var group in instr.dataList)
                            {
                                foreach (var dataLine in group)
                                {
                                    if (dataLine.Position == null) continue;
                                    string rawData = GetRawLine(dataLine.Position);
                                    var (payload, spanStart, spanEnd) = EraLineSpanScanner.ExtractPayloadAfterKeyword(rawData, dataLine.FunctionCode.ToString());
                                    AddErbItemIfTranslatable(
                                        outItems,
                                        payload,
                                        ftier,
                                        GetRelFile(dataLine.Position),
                                        fn,
                                        dataLine.Position.Value.LineNo,
                                        spanStart,
                                        spanEnd,
                                        dataLine.FunctionCode.ToString().ToUpperInvariant(),
                                        branchPath,
                                        code == FunctionCode.STRDATA ? "STRDATA" : "PRINTDATA",
                                        logicKeyStrings,
                                        locked => { logicKeyLockedCount++; if (logicKeyLockedSamples.Count < 10) logicKeyLockedSamples.Add(locked); });
                                }
                            }
                        }
                    }
                    else if (PrintButtonCodes.Contains(code))
                    {
                        string rawLine = GetRawLine(instr.Position);
                        foreach (var sp in ExtractPrintButtonSpans(instr, rawLine))
                        {
                            AddErbItemIfTranslatable(
                                outItems,
                                sp.Payload,
                                ftier,
                                rel,
                                fn,
                                instr.Position.Value.LineNo,
                                sp.SpanStart,
                                sp.SpanEnd,
                                sp.CommandKind,
                                branchPath,
                                splitLarge ? currentBlock : null,
                                logicKeyStrings,
                                locked => { logicKeyLockedCount++; if (logicKeyLockedSamples.Count < 10) logicKeyLockedSamples.Add(locked); });
                        }
                    }
                    else if (HtmlPrintCodes.Contains(code))
                    {
                        string rawLine = GetRawLine(instr.Position);
                        foreach (var sp in ExtractHtmlPrintSpans(instr, rawLine))
                        {
                            AddErbItemIfTranslatable(
                                outItems,
                                sp.Payload,
                                ftier,
                                rel,
                                fn,
                                instr.Position.Value.LineNo,
                                sp.SpanStart,
                                sp.SpanEnd,
                                sp.CommandKind,
                                branchPath,
                                splitLarge ? currentBlock : null,
                                logicKeyStrings,
                                locked => { logicKeyLockedCount++; if (logicKeyLockedSamples.Count < 10) logicKeyLockedSamples.Add(locked); });
                        }
                    }
                    else if (StandardPrintCodes.Contains(code))
                    {
                        string rawLine = GetRawLine(instr.Position);
                        var (payload, spanStart, spanEnd) = EraLineSpanScanner.ExtractPrintPayloadAfterKeyword(rawLine, code.ToString());
                        AddErbItemIfTranslatable(
                            outItems,
                            payload,
                            ftier,
                            rel,
                            fn,
                            instr.Position.Value.LineNo,
                            spanStart,
                            spanEnd,
                            code.ToString().ToUpperInvariant(),
                            branchPath,
                            splitLarge ? currentBlock : null,
                            logicKeyStrings,
                            locked => { logicKeyLockedCount++; if (logicKeyLockedSamples.Count < 10) logicKeyLockedSamples.Add(locked); });
                    }
                    else if (code is FunctionCode.CALL or FunctionCode.CALLFORM or FunctionCode.TRYCALL or FunctionCode.TRYCALLFORM
                        or FunctionCode.TRYCCALL or FunctionCode.TRYCCALLFORM or FunctionCode.CALLF or FunctionCode.CALLFORMF)
                    {
                        string rawLine = GetRawLine(instr.Position);
                        var (callee, argSpans) = SafeCallAnalyzer.ExtractCallQuotedArgs(rawLine);
                        if (!string.IsNullOrEmpty(callee) && argSpans.Count > 0)
                        {
                            foreach (var a in argSpans)
                            {
                                if (!EraTextUtils.JapaneseCharRegex().IsMatch(a.Payload) || IsNoiseOrAsciiArt(a.Payload))
                                    continue;

                                bool isAgentBlocked = blockRules.Contains(callee);
                                bool hasAgentAllow = allowRules.TryGetValue(callee, out var allowedIdx);
                                bool isAgentAllowedArg = hasAgentAllow && (allowedIdx == null || allowedIdx.Contains(a.ArgIndex));

                                if (isAgentBlocked)
                                {
                                    blockedCallArgCount++;
                                }
                                else if (isAgentAllowedArg)
                                {
                                    safeCallArgCount++;
                                    AddErbItemIfTranslatable(
                                        outItems,
                                        a.Payload,
                                        ftier,
                                        rel,
                                        fn,
                                        instr.Position.Value.LineNo,
                                        a.SpanStart,
                                        a.SpanEnd,
                                        "SAFE_CALL_ARG",
                                        branchPath,
                                        splitLarge ? currentBlock : null,
                                        logicKeyStrings,
                                        locked => { logicKeyLockedCount++; if (logicKeyLockedSamples.Count < 10) logicKeyLockedSamples.Add(locked); });
                                }
                                else if (safeCallMap.TryGetValue(callee, out var safeIdx) && safeIdx.Contains(a.ArgIndex))
                                {
                                    if (SafeCallAnalyzer.IsProtectedCsvCallArgument(callee, a, argSpans, csvIdentifierTables, formalParamNames))
                                    {
                                        blockedCallArgCount++;
                                        continue;
                                    }
                                    safeCallArgCount++;
                                    AddErbItemIfTranslatable(
                                        outItems,
                                        a.Payload,
                                        ftier,
                                        rel,
                                        fn,
                                        instr.Position.Value.LineNo,
                                        a.SpanStart,
                                        a.SpanEnd,
                                        "SAFE_CALL_ARG",
                                        branchPath,
                                        splitLarge ? currentBlock : null,
                                        logicKeyStrings,
                                        locked => { logicKeyLockedCount++; if (logicKeyLockedSamples.Count < 10) logicKeyLockedSamples.Add(locked); });
                                }
                                else if (unsafeCallMap.TryGetValue(callee, out var badIdx) && badIdx.Contains(a.ArgIndex))
                                {
                                    blockedCallArgCount++;
                                }
                                else if (hasAgentAllow)
                                {
                                    blockedCallArgCount++;
                                }
                                else
                                {
                                    unresolvedCalls[callee] = unresolvedCalls.GetValueOrDefault(callee) + 1;
                                }
                            }
                        }
                    }
                    else if (safeReturnByLine != null && safeReturnByLine.TryGetValue(instr.Position.Value.LineNo, out var retSpans))
                    {
                        foreach (var sp in retSpans)
                        {
                            if (!EraTextUtils.JapaneseCharRegex().IsMatch(sp.Payload) || IsNoiseOrAsciiArt(sp.Payload))
                                continue;
                            safeReturnTextCount++;
                            AddErbItemIfTranslatable(
                                outItems,
                                sp.Payload,
                                ftier,
                                rel,
                                fn,
                                instr.Position.Value.LineNo,
                                sp.SpanStart,
                                sp.SpanEnd,
                                sp.CommandKind,
                                branchPath,
                                splitLarge ? currentBlock : null,
                                logicKeyStrings,
                                locked => { logicKeyLockedCount++; if (logicKeyLockedSamples.Count < 10) logicKeyLockedSamples.Add(locked); });
                        }
                    }
                    else if (safeAssignByLine != null && safeAssignByLine.TryGetValue(instr.Position.Value.LineNo, out var assignSpans))
                    {
                        foreach (var sp in assignSpans)
                        {
                            if (!EraTextUtils.JapaneseCharRegex().IsMatch(sp.Payload) || IsNoiseOrAsciiArt(sp.Payload))
                                continue;
                            if (sp.CommandKind == "RETURNF_LOCAL")
                                safeReturnTextCount++;
                            AddErbItemIfTranslatable(
                                outItems,
                                sp.Payload,
                                ftier,
                                rel,
                                fn,
                                instr.Position.Value.LineNo,
                                sp.SpanStart,
                                sp.SpanEnd,
                                sp.CommandKind,
                                branchPath,
                                splitLarge ? currentBlock : null,
                                logicKeyStrings,
                                locked => { logicKeyLockedCount++; if (logicKeyLockedSamples.Count < 10) logicKeyLockedSamples.Add(locked); });
                        }
                    }

                    cur = cur.NextLine;
                }
            }
            localDiag = new ExtractionDiagnostics(
                SafeCallFuncCount: safeCallMap.Count,
                SafeCallArgCount: safeCallArgCount,
                BlockedCallArgCount: blockedCallArgCount,
                TopUnresolvedCalls: unresolvedCalls
                    .OrderByDescending(kv => kv.Value)
                    .Take(10)
                    .Select(kv => new UnresolvedCallStat(kv.Key, kv.Value))
                    .ToList(),
                SafeReturnFuncCount: df.SafeReturnFuncCount,
                SafeReturnTextCount: safeReturnTextCount,
                LogicKeyLockedCount: logicKeyLockedCount,
                LogicKeyLockedSamples: logicKeyLockedSamples.Take(10).ToList());
        });

        diagnostics = localDiag;
        linkageSites = localSites;
        baselineDiagnostics = localBaselineDiags;
        return inspected;
    }

    private static List<AstSpanItem> ExtractPrintButtonSpans(InstructionLine instr, string rawLine)
    {
        string cmd = instr.FunctionCode.ToString().ToUpperInvariant();
        var arg = EraLineSpanScanner.ExtractFirstArgument(rawLine, instr.FunctionCode.ToString());
        if (arg is { IsQuoted: true })
            return [new AstSpanItem(arg.Content, arg.ContentSpan.Start, arg.ContentSpan.End, cmd)];

        if (instr.Argument is SpButtonArgument btnArg && btnArg.PrintStrTerm != null)
        {
            int kwEnd = EraLineSpanScanner.FindStatementKeywordEnd(rawLine, instr.FunctionCode.ToString());
            return AstDataflowAnalyzer.ExtractExpressionLiteralSpans(btnArg.PrintStrTerm, rawLine, cmd, kwEnd, stopAtTopLevelComma: true);
        }
        return [];
    }

    private static List<AstSpanItem> ExtractHtmlPrintSpans(InstructionLine instr, string rawLine)
    {
        string cmd = instr.FunctionCode.ToString().ToUpperInvariant();
        var arg = EraLineSpanScanner.ExtractFirstArgument(rawLine, instr.FunctionCode.ToString());
        if (arg is { IsQuoted: true })
            return RefineHtmlTitleSpans([new AstSpanItem(arg.Content, arg.ContentSpan.Start, arg.ContentSpan.End, cmd)]);

        AExpression? expr = instr.Argument switch
        {
            HTML_PRINTArgument hp => hp.Term,
            SpHtmlPrint shp => shp.Str,
            _ => null
        };
        if (expr != null)
        {
            int kwEnd = EraLineSpanScanner.FindStatementKeywordEnd(rawLine, instr.FunctionCode.ToString());
            return RefineHtmlTitleSpans(AstDataflowAnalyzer.ExtractExpressionLiteralSpans(expr, rawLine, cmd, kwEnd, stopAtTopLevelComma: true));
        }
        return [];
    }

    private static List<AstSpanItem> RefineHtmlTitleSpans(List<AstSpanItem> rawSpans)
    {
        if (rawSpans.Count == 0)
            return rawSpans;

        var refined = new List<AstSpanItem>(rawSpans.Count);
        foreach (var sp in rawSpans)
        {
            if (sp.Payload.Contains("title", StringComparison.OrdinalIgnoreCase))
            {
                string withoutTags = HtmlTagStripRegex().Replace(sp.Payload, string.Empty);
                if (!EraTextUtils.JapaneseCharRegex().IsMatch(withoutTags))
                {
                    bool matchedTitle = false;
                    foreach (Match m in HtmlTitleAttrRegex().Matches(sp.Payload))
                    {
                        Group valGroup = m.Groups[2];
                        if (valGroup.Length > 0 && EraTextUtils.JapaneseCharRegex().IsMatch(valGroup.Value))
                        {
                            refined.Add(new AstSpanItem(
                                valGroup.Value,
                                sp.SpanStart + valGroup.Index,
                                sp.SpanStart + valGroup.Index + valGroup.Length,
                                "HTML_TITLE"));
                            matchedTitle = true;
                        }
                    }
                    if (matchedTitle)
                        continue;
                }
            }
            refined.Add(sp);
        }
        return refined;
    }

    internal static void AddErbItemIfTranslatable(
        List<ExtractedItem> outItems,
        string payload,
        TranslationTier ftier,
        string relFile,
        string funcName,
        int lineNo,
        int spanStart,
        int spanEnd,
        string commandKind,
        IReadOnlyList<string> branchPath,
        string? blockLabel,
        HashSet<string>? logicKeyStrings = null,
        Action<string>? onLogicKeyLocked = null)
    {
        if (string.IsNullOrEmpty(payload) || !EraTextUtils.JapaneseCharRegex().IsMatch(payload))
            return;

        bool isNoise = IsNoiseOrAsciiArt(payload);
        bool isLogicKey = !isNoise && logicKeyStrings != null && logicKeyStrings.Contains(payload);
        if (isLogicKey)
            onLogicKeyLocked?.Invoke(payload);
        TextStage stage = (isNoise || isLogicKey) ? TextStage.Ignored : TextStage.Pending;
        TranslationTier itemTier = isNoise ? TranslationTier.L0_DeadOrNoise : ftier;

        outItems.Add(new ExtractedItem(
            TextHash: ComputeTextHash(payload),
            Original: payload,
            Tier: itemTier,
            Stage: stage,
            PlaceholderSig: ExtractPlaceholderSignature(payload),
            RelFile: relFile,
            FuncName: funcName,
            LineNo: lineNo,
            SpanStart: spanStart,
            SpanEnd: spanEnd,
            CommandKind: commandKind,
            BranchPath: branchPath,
            CsvField: null,
            BlockLabel: blockLabel
        ));
    }

    public static Dictionary<string, int> ComputeSkeletonDepths(
        IEnumerable<string> allFuncs,
        Dictionary<string, HashSet<string>> callEdges,
        Dictionary<string, HashSet<string>>? dynamicCallPrefixes = null,
        int maxDepth = EraTextUtils.CoreSkeletonMaxDepth,
        int maxDynamicFanout = CallGraphAnalyzer.MaxDynamicFanoutForSkeleton) =>
        CallGraphAnalyzer.ComputeSkeletonDepths(allFuncs, callEdges, dynamicCallPrefixes, maxDepth, maxDynamicFanout);

    public static IReadOnlyList<string> BuildCollapsedBranchPath(IEnumerable<string> activeBranchStack) =>
        EraTextUtils.BuildCollapsedBranchPath(activeBranchStack);

    public static bool IsNoiseOrAsciiArt(string text) =>
        EraTextUtils.IsNoiseOrAsciiArt(text);

    public static string ComputeTextHash(string original) =>
        EraTextUtils.ComputeTextHash(original);

    public static string ExtractPlaceholderSignature(string text) =>
        EraTextUtils.ExtractPlaceholderSignature(text);

    public static TranslationTier ClassifyTier(string relFile, bool isReachable, int? skeletonDepth = null) =>
        EraTextUtils.ClassifyTier(relFile, isReachable, skeletonDepth);
}
