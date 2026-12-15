using System.Text;
using System.Text.RegularExpressions;
using EraLoc.Core.Models;
using EraLoc.Core.Text;
using MinorShift.Emuera.Analysis;
using MinorShift.Emuera.Headless;
using MinorShift.Emuera.Runtime.Script.Statements.Variable;
using MinorShift.Emuera.Runtime.Script.Data;
using MinorShift.Emuera.Runtime.Script.Statements;
using MinorShift.Emuera.Runtime.Script.Statements.Expression;
using MinorShift.Emuera.Runtime.Script.Statements.Function;
using MinorShift.Emuera.Runtime.Utils;

namespace EraLoc.Emuera;

public sealed partial class AstExtractor
{
    private static readonly HashSet<string> EntryFunctions = new(StringComparer.OrdinalIgnoreCase)
    {
        "SYSTEM_TITLE", "EVENTFIRST", "EVENTLOAD", "EVENTSHOP", "SHOW_SHOP", "USERSHOP",
        "EVENTBUY", "SHOW_USERCOM", "USERCOM", "EVENTTRAIN", "EVENTCOM", "EVENTCOMEND",
        "EVENTTURNEND", "EVENTEND", "TITLE_LOADGAME"
    };

    private static readonly string[] EntryPrefixes = ["EVENT", "COM", "ABLUP", "SHOW_", "USER", "SYSTEM_"];

    private static readonly HashSet<string> OpeningSkeletonRoots = new(StringComparer.OrdinalIgnoreCase)
    {
        "SYSTEM_TITLE", "TITLE_LOADGAME", "EVENTFIRST", "EVENTLOAD"
    };

    private static readonly HashSet<string> ShopLoopSkeletonRoots = new(StringComparer.OrdinalIgnoreCase)
    {
        "SHOW_SHOP", "USERSHOP", "SHOW_USERCOM", "USERCOM", "SYSTEM_AUTOSAVE"
    };

    private const int MaxDynamicFanoutForSkeleton = 5;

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

    [GeneratedRegex(@"^@([A-Za-z0-9_\u3000-\u9fff\uff00-\uffef]+)")]
    private static partial Regex FuncDefRegex();

    [GeneratedRegex(@"<[^>]*>")]
    private static partial Regex HtmlTagStripRegex();

    [GeneratedRegex(@"title\s*=\s*(['""])(.*?)\1", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex HtmlTitleAttrRegex();

    [GeneratedRegex(@"^\s*#DEFINE\s+([^\s;]+)\s+""((?:[^""\\]|\\.)*)""\s*(?:;.*)?$", RegexOptions.IgnoreCase)]
    private static partial Regex ErhDefineStringRegex();

    [GeneratedRegex(@"^\s*#DIMS\s+(?:(?:CONST|SAVEDATA|CHARADATA|GLOBAL|DYNAMIC|REF)\s+)*([^\s,=;]+)", RegexOptions.IgnoreCase)]
    private static partial Regex ErhDimsHeaderRegex();

    [GeneratedRegex(@"^(?:CALL|CALLFORM|JUMP|JUMPFORM|TRYCALL|TRYCALLFORM|TRYCCALL|TRYCCALLFORM|TRYJUMP|TRYJUMPFORM|CALLEVENT|CALLF|CALLFORMF)\s+([A-Za-z0-9_\u3000-\u9fff\uff00-\uffef]+)", RegexOptions.IgnoreCase)]
    private static partial Regex CallTargetRegex();

    [GeneratedRegex(@"^(?:CALLFORM|JUMPFORM|TRYCALLFORM|TRYCCALLFORM|TRYJUMPFORM|CALLFORMF)\s+([A-Za-z0-9_\u3000-\u9fff\uff00-\uffef]{3,})[{％%]", RegexOptions.IgnoreCase)]
    private static partial Regex DynamicCallPrefixRegex();

    [GeneratedRegex(@"^(PRINT(?:FORM|FORMW|FORML|FORMLC|PLAINFORM|PLAIN|SINGLEFORM|SINGLE|BUTTONLC|BUTTONC|BUTTON|W|L|C|S|V|D|K|DATA|DATAL)?|HTML_PRINT|DRAWLINEFORM|REUSELASTLINE|DATAFORM|DATA)\b(.*)$", RegexOptions.IgnoreCase)]
    private static partial Regex PrintCmdRegex();

    public ExtractionBundle ExtractFromGame(string gameDirectory, IReadOnlyList<CallRule>? callRules = null)
    {
        if (!Directory.Exists(gameDirectory))
            throw new DirectoryNotFoundException($"Game directory not found: {gameDirectory}");

        string erbRoot = EraTextUtils.ResolveSubDir(gameDirectory, "ERB");
        string csvRoot = EraTextUtils.ResolveSubDir(gameDirectory, "CSV");

        var outFuncs = new List<ExtractedFunction>();
        var outItems = new List<ExtractedItem>();
        ExtractionDiagnostics? lastDiagnostics = null;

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
        if (Directory.Exists(erbRoot) && Directory.Exists(csvRoot))
        {
            astSucceeded = TryExtractWithEmueraAst(gameDirectory, erbRoot, csvIdentifierTables, outFuncs, outItems, out lastDiagnostics, callRules);
        }

        if (!astSucceeded && Directory.Exists(erbRoot))
        {
            ExtractErbWithRegexFallback(gameDirectory, erbRoot, outFuncs, outItems);
        }

        if (Directory.Exists(erbRoot))
        {
            ExtractErhHeaderConstants(gameDirectory, erbRoot, outItems);
        }

        outItems.AddRange(csvItems);

        return new ExtractionBundle(outFuncs, outItems, lastDiagnostics);
    }

    private bool TryExtractWithEmueraAst(
        string gameDirectory,
        string erbRoot,
        IReadOnlyDictionary<string, HashSet<string>> csvIdentifierTables,
        List<ExtractedFunction> outFuncs,
        List<ExtractedItem> outItems,
        out ExtractionDiagnostics? diagnostics,
        IReadOnlyList<CallRule>? callRules = null)
    {
        bool inspected = false;
        ExtractionDiagnostics? localDiag = null;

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

        EmueraAnalyzer.AnalyzeAndInspect(gameDirectory, (_, _, labelDic, _) =>
        {
            if (labelDic == null)
                return;

            var allLabels = labelDic.GetAllLabels(false);
            if (allLabels.Count == 0)
                return;

            inspected = true;

            var funcMeta = new Dictionary<string, (string RelFile, int LineCount, bool IsEvent)>(StringComparer.OrdinalIgnoreCase);
            var callEdges = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
            var dynamicCallPrefixes = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);

            var df = AstDataflowAnalyzer.Analyze(
                allLabels, GetRawLine, StandardPrintCodes, PrintButtonCodes, HtmlPrintCodes, DataSubLineCodes);
            var safeCallMap = df.SafeCallMap;
            var unsafeCallMap = df.UnsafeCallMap;
            var formalParamNames = df.FormalParamNames;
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
                        CollectCallTargets(instr, callEdges[fn], dynamicCallPrefixes[fn], GetRawLine(instr.Position));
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

            var reachable = ComputeReachableFunctions(funcMeta.Keys, callEdges, fn => funcMeta[fn].IsEvent, dynamicCallPrefixes);
            var skeletonDepths = ComputeSkeletonDepths(funcMeta.Keys, callEdges, dynamicCallPrefixes);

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
                                    var (payload, spanStart, spanEnd) = ExtractPayloadAfterKeyword(rawData, dataLine.FunctionCode.ToString());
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
                        var (payload, spanStart, spanEnd) = ExtractPayloadAfterKeyword(rawLine, code.ToString());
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
        return inspected;
    }

    private static void CollectCallTargets(InstructionLine instr, HashSet<string> targets, HashSet<string> dynamicPrefixes, string rawLine)
    {
        if (instr.Argument is SpCallArgment callArg)
        {
            if (callArg.CallFunc?.TopLabel != null)
                targets.Add(callArg.CallFunc.TopLabel.LabelName);
            else if (callArg.FuncnameTerm is SingleStrTerm sst)
                targets.Add(sst.Str);
        }
        else if (instr.Argument is SpCallFArgment callFArg)
        {
            if (callFArg.FuncnameTerm is SingleStrTerm sst)
                targets.Add(sst.Str);
        }

        if (instr.callList != null)
        {
            foreach (var sub in instr.callList)
            {
                if (sub.Argument is SpCallArgment subArg)
                {
                    if (subArg.CallFunc?.TopLabel != null)
                        targets.Add(subArg.CallFunc.TopLabel.LabelName);
                    else if (subArg.FuncnameTerm is SingleStrTerm sst)
                        targets.Add(sst.Str);
                }
            }
        }

        foreach (var expr in AstDataflowAnalyzer.EnumerateArgumentExpressions(instr.Argument))
        {
            CollectExpressionCallTargets(expr, targets);
        }

        if (!string.IsNullOrWhiteSpace(rawLine))
        {
            string trimmed = rawLine.Trim();
            var dm = DynamicCallPrefixRegex().Match(trimmed);
            if (dm.Success)
            {
                dynamicPrefixes.Add(dm.Groups[1].Value);
            }
            else
            {
                var cm = CallTargetRegex().Match(trimmed);
                if (cm.Success)
                    targets.Add(cm.Groups[1].Value);
            }
        }
    }

    private static void CollectExpressionCallTargets(AExpression expr, HashSet<string> targets)
    {
        switch (expr)
        {
            case SuperUserDefinedMethodTerm udm:
                string? callee = udm.Call?.TopLabel?.LabelName;
                if (!string.IsNullOrEmpty(callee))
                    targets.Add(callee);
                if (udm.Argument?.Arguments != null)
                {
                    foreach (var a in udm.Argument.Arguments)
                    {
                        if (a != null)
                            CollectExpressionCallTargets(a, targets);
                    }
                }
                break;

            case StrFormTerm sf:
                var (_, sfTerms) = AstBridge.InspectStrForm(sf.StrForm);
                foreach (var t in sfTerms)
                {
                    if (t != null)
                        CollectExpressionCallTargets(t, targets);
                }
                break;

            case FunctionMethodTerm fm:
                var (_, _, _, fmArgs) = AstBridge.InspectFunctionMethod(fm);
                foreach (var a in fmArgs)
                {
                    if (a != null)
                        CollectExpressionCallTargets(a, targets);
                }
                break;

            case VariableTerm vt:
                foreach (var a in AstBridge.InspectVariableArgs(vt))
                {
                    if (a != null)
                        CollectExpressionCallTargets(a, targets);
                }
                break;
        }
    }

    private static (string Payload, int SpanStart, int SpanEnd) ExtractPayloadAfterKeyword(string rawLine, string keyword) =>
        EraLineSpanScanner.ExtractPayloadAfterKeyword(rawLine, keyword);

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

    private static HashSet<string> ComputeReachableFunctions(
        IEnumerable<string> allFuncs,
        Dictionary<string, HashSet<string>> callEdges,
        Func<string, bool>? extraRootPredicate = null,
        Dictionary<string, HashSet<string>>? dynamicCallPrefixes = null)
    {
        var funcSet = new HashSet<string>(allFuncs, StringComparer.OrdinalIgnoreCase);
        var reachable = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var queue = new Queue<string>();

        var prefixMatches = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        if (dynamicCallPrefixes != null)
        {
            foreach (var prefixes in dynamicCallPrefixes.Values)
            {
                foreach (string p in prefixes)
                {
                    prefixMatches.TryAdd(p, new List<string>());
                }
            }
            if (prefixMatches.Count > 0)
            {
                var uniquePrefixes = prefixMatches.Keys.ToArray();
                foreach (string fn in funcSet)
                {
                    foreach (string p in uniquePrefixes)
                    {
                        if (fn.StartsWith(p, StringComparison.OrdinalIgnoreCase))
                            prefixMatches[p].Add(fn);
                    }
                }
            }
        }

        foreach (string fn in funcSet)
        {
            if (EntryFunctions.Contains(fn) ||
                EntryPrefixes.Any(p => fn.StartsWith(p, StringComparison.OrdinalIgnoreCase)) ||
                (extraRootPredicate?.Invoke(fn) ?? false))
            {
                reachable.Add(fn);
                queue.Enqueue(fn);
            }
        }

        while (queue.Count > 0)
        {
            string cur = queue.Dequeue();
            if (callEdges.TryGetValue(cur, out var targets))
            {
                foreach (string nxt in targets)
                {
                    if (funcSet.Contains(nxt) && reachable.Add(nxt))
                        queue.Enqueue(nxt);
                }
            }
            if (dynamicCallPrefixes != null && dynamicCallPrefixes.TryGetValue(cur, out var prefixes))
            {
                foreach (string p in prefixes)
                {
                    if (!prefixMatches.TryGetValue(p, out var matched)) continue;
                    foreach (string nxt in matched)
                    {
                        if (reachable.Add(nxt))
                            queue.Enqueue(nxt);
                    }
                }
            }
        }

        return reachable;
    }

    public static Dictionary<string, int> ComputeSkeletonDepths(
        IEnumerable<string> allFuncs,
        Dictionary<string, HashSet<string>> callEdges,
        Dictionary<string, HashSet<string>>? dynamicCallPrefixes = null,
        int maxDepth = EraTextUtils.CoreSkeletonMaxDepth,
        int maxDynamicFanout = MaxDynamicFanoutForSkeleton)
    {
        var funcSet = new HashSet<string>(allFuncs, StringComparer.OrdinalIgnoreCase);
        var depths = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var queue = new Queue<string>();

        var prefixMatches = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        if (dynamicCallPrefixes != null)
        {
            foreach (var prefixes in dynamicCallPrefixes.Values)
            {
                foreach (string p in prefixes)
                    prefixMatches.TryAdd(p, new List<string>());
            }
            if (prefixMatches.Count > 0)
            {
                var uniquePrefixes = prefixMatches.Keys.ToArray();
                foreach (string fn in funcSet)
                {
                    foreach (string p in uniquePrefixes)
                    {
                        if (fn.StartsWith(p, StringComparison.OrdinalIgnoreCase))
                            prefixMatches[p].Add(fn);
                    }
                }
            }
        }

        // Phase 1: Full opening-flow closure (SYSTEM_TITLE / TITLE_LOADGAME / EVENTFIRST / EVENTLOAD)
        // Expands without depth cutoff so deep opening/character-creation menus stay T1,
        // but stops at ShopLoopSkeletonRoots so opening doesn't spill into L2 gameplay.
        foreach (string fn in funcSet)
        {
            if (OpeningSkeletonRoots.Contains(fn) && depths.TryAdd(fn, 0))
                queue.Enqueue(fn);
        }

        while (queue.Count > 0)
        {
            string cur = queue.Dequeue();
            int curDepth = depths[cur];

            void TryEnqueueOpening(string nxt)
            {
                if (!funcSet.Contains(nxt)) return;
                if (ShopLoopSkeletonRoots.Contains(nxt))
                {
                    depths.TryAdd(nxt, 0);
                    return;
                }
                if (depths.TryAdd(nxt, curDepth + 1))
                    queue.Enqueue(nxt);
            }

            if (callEdges.TryGetValue(cur, out var targets))
            {
                foreach (string nxt in targets)
                    TryEnqueueOpening(nxt);
            }

            if (dynamicCallPrefixes != null && dynamicCallPrefixes.TryGetValue(cur, out var prefixes))
            {
                foreach (string p in prefixes)
                {
                    if (!prefixMatches.TryGetValue(p, out var matched)) continue;
                    if (matched.Count == 0 || matched.Count > maxDynamicFanout) continue;
                    foreach (string nxt in matched)
                        TryEnqueueOpening(nxt);
                }
            }
        }

        // Phase 2: Bounded BFS (maxDepth) from main shop/command loop roots (SHOW_SHOP, USERSHOP, etc.)
        var shopQueue = new Queue<(string Func, int ShopDepth)>();
        foreach (string fn in funcSet)
        {
            if (ShopLoopSkeletonRoots.Contains(fn))
            {
                depths.TryAdd(fn, 0);
                shopQueue.Enqueue((fn, 0));
            }
        }

        while (shopQueue.Count > 0)
        {
            var (cur, curShopDepth) = shopQueue.Dequeue();
            if (curShopDepth >= maxDepth) continue;

            if (callEdges.TryGetValue(cur, out var targets))
            {
                foreach (string nxt in targets)
                {
                    if (funcSet.Contains(nxt) && depths.TryAdd(nxt, curShopDepth + 1))
                        shopQueue.Enqueue((nxt, curShopDepth + 1));
                }
            }

            if (dynamicCallPrefixes != null && dynamicCallPrefixes.TryGetValue(cur, out var prefixes))
            {
                foreach (string p in prefixes)
                {
                    if (!prefixMatches.TryGetValue(p, out var matched)) continue;
                    if (matched.Count == 0 || matched.Count > maxDynamicFanout) continue;
                    foreach (string nxt in matched)
                    {
                        if (depths.TryAdd(nxt, curShopDepth + 1))
                            shopQueue.Enqueue((nxt, curShopDepth + 1));
                    }
                }
            }
        }

        return depths;
    }

    private static void AddErbItemIfTranslatable(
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

    private void ExtractErbWithRegexFallback(
        string gameDirectory,
        string erbRoot,
        List<ExtractedFunction> outFuncs,
        List<ExtractedItem> outItems)
    {
        var funcDefs = new Dictionary<string, (string RelFile, List<(int LineNo, string Line)> Lines)>(StringComparer.OrdinalIgnoreCase);
        var callEdges = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);

        foreach (string file in Directory.EnumerateFiles(erbRoot, "*.erb", new EnumerationOptions { RecurseSubdirectories = true, MatchCasing = MatchCasing.CaseInsensitive }))
        {
            string rel = Path.GetRelativePath(gameDirectory, file).Replace('\\', '/');
            string curFunc = $"__TOPLEVEL__:{rel}";
            funcDefs[curFunc] = (rel, new List<(int, string)>());
            callEdges.TryAdd(curFunc, new HashSet<string>(StringComparer.OrdinalIgnoreCase));

            string[] lines = EraTextUtils.ReadGameLines(file);
            for (int i = 0; i < lines.Length; i++)
            {
                string raw = lines[i];
                string s = raw.Trim();
                if (s.StartsWith(';'))
                {
                    funcDefs[curFunc].Lines.Add((i + 1, raw));
                    continue;
                }

                var fm = FuncDefRegex().Match(s);
                if (fm.Success)
                {
                    curFunc = fm.Groups[1].Value;
                    funcDefs[curFunc] = (rel, new List<(int, string)> { (i + 1, raw) });
                    callEdges.TryAdd(curFunc, new HashSet<string>(StringComparer.OrdinalIgnoreCase));
                    continue;
                }

                funcDefs[curFunc].Lines.Add((i + 1, raw));
                var cm = CallTargetRegex().Match(s);
                if (cm.Success)
                    callEdges[curFunc].Add(cm.Groups[1].Value);
            }
        }

        var logicKeyStrings = StringSafetyGraphAnalyzer.CollectLogicKeyStrings(
            funcDefs.Values.Select(v => v.Lines.Select(x => x.Line).ToArray()));
        var reachable = ComputeReachableFunctions(funcDefs.Keys, callEdges);
        var skeletonDepths = ComputeSkeletonDepths(funcDefs.Keys, callEdges);

        foreach (var (fn, (rel, flines)) in funcDefs)
        {
            bool isReach = reachable.Contains(fn);
            int? depth = skeletonDepths.TryGetValue(fn, out int d) ? d : null;
            TranslationTier ftier = ClassifyTier(rel, isReach, depth);
            outFuncs.Add(new ExtractedFunction(fn, rel, isReach, ftier, flines.Count));

            bool splitLarge = flines.Count > 300;
            var branchStack = new Stack<string>();
            string? currentBlock = null;
            string? pendingSif = null;

            foreach (var (lineNo, raw) in flines)
            {
                string s = raw.Trim();
                if (string.IsNullOrEmpty(s) || s.StartsWith(';')) continue;

                if (s.StartsWith("SIF ", StringComparison.OrdinalIgnoreCase))
                {
                    pendingSif = s;
                    continue;
                }

                if (UpdateBranchStack(s, branchStack, splitLarge, ref currentBlock))
                {
                    pendingSif = null;
                    continue;
                }

                var pm = PrintCmdRegex().Match(s);
                if (!pm.Success)
                {
                    pendingSif = null;
                    continue;
                }

                string cmd = pm.Groups[1].Value.ToUpperInvariant();
                string payload;
                int spanStart;
                int spanEnd;
                if (cmd.StartsWith("PRINTBUTTON", StringComparison.Ordinal) || cmd is "HTML_PRINT" or "HTML_PRINT_ISLAND")
                {
                    var arg = EraLineSpanScanner.ExtractFirstArgument(raw, cmd);
                    if (arg is { IsQuoted: true })
                    {
                        payload = arg.Content;
                        spanStart = arg.ContentSpan.Start;
                        spanEnd = arg.ContentSpan.End;
                    }
                    else
                    {
                        payload = string.Empty;
                        spanStart = 0;
                        spanEnd = 0;
                    }
                }
                else
                {
                    (payload, spanStart, spanEnd) = EraLineSpanScanner.ExtractPayloadAfterKeyword(raw, cmd);
                }

                var branchItems = pendingSif != null
                    ? branchStack.Reverse().Append(pendingSif)
                    : branchStack.Reverse();
                var branchPath = BuildCollapsedBranchPath(branchItems);
                pendingSif = null;

                AddErbItemIfTranslatable(
                    outItems,
                    payload,
                    ftier,
                    rel,
                    fn,
                    lineNo,
                    spanStart,
                    spanEnd,
                    cmd,
                    branchPath,
                    splitLarge ? currentBlock : null,
                    logicKeyStrings);
            }
        }
    }

    private static bool UpdateBranchStack(string s, Stack<string> stack, bool trackTopBlock, ref string? currentBlock)
    {
        if (s.StartsWith("IF ", StringComparison.OrdinalIgnoreCase))
        {
            stack.Push(s);
            if (trackTopBlock && stack.Count == 1) currentBlock = s;
            return true;
        }
        if (s.StartsWith("ELSEIF ", StringComparison.OrdinalIgnoreCase) || s.Equals("ELSE", StringComparison.OrdinalIgnoreCase))
        {
            if (stack.Count > 0) stack.Pop();
            stack.Push(s);
            if (trackTopBlock && stack.Count == 1) currentBlock = s;
            return true;
        }
        if (s.Equals("ENDIF", StringComparison.OrdinalIgnoreCase))
        {
            if (stack.Count > 0) stack.Pop();
            if (trackTopBlock && stack.Count == 0) currentBlock = null;
            return true;
        }
        if (s.StartsWith("SELECTCASE ", StringComparison.OrdinalIgnoreCase))
        {
            stack.Push(s);
            return true;
        }
        if (s.StartsWith("CASE ", StringComparison.OrdinalIgnoreCase) || s.Equals("CASEELSE", StringComparison.OrdinalIgnoreCase))
        {
            if (stack.Count > 0 && (stack.Peek().StartsWith("CASE ", StringComparison.OrdinalIgnoreCase) || stack.Peek().Equals("CASEELSE", StringComparison.OrdinalIgnoreCase)))
                stack.Pop();
            stack.Push(s);
            if (trackTopBlock) currentBlock = s;
            return true;
        }
        if (s.Equals("ENDSELECT", StringComparison.OrdinalIgnoreCase))
        {
            while (stack.Count > 0)
            {
                string top = stack.Pop();
                if (top.StartsWith("SELECTCASE ", StringComparison.OrdinalIgnoreCase)) break;
            }
            if (trackTopBlock && stack.Count == 0) currentBlock = null;
            return true;
        }
        return false;
    }

    private static void ExtractErhHeaderConstants(
        string gameDirectory,
        string erbRoot,
        List<ExtractedItem> outItems)
    {
        var erbFiles = Directory.EnumerateFiles(erbRoot, "*.erb", new EnumerationOptions { RecurseSubdirectories = true, MatchCasing = MatchCasing.CaseInsensitive });
        var logicKeyStrings = StringSafetyGraphAnalyzer.CollectLogicKeyStrings(erbFiles.Select(EraTextUtils.ReadGameLines));

        foreach (string file in Directory.EnumerateFiles(erbRoot, "*.erh", new EnumerationOptions { RecurseSubdirectories = true, MatchCasing = MatchCasing.CaseInsensitive }))
        {
            string rel = Path.GetRelativePath(gameDirectory, file).Replace('\\', '/');
            string[] lines = EraTextUtils.ReadGameLines(file);
            for (int i = 0; i < lines.Length; i++)
            {
                string raw = lines[i];
                var defMatch = ErhDefineStringRegex().Match(raw);
                if (defMatch.Success)
                {
                    Group valGroup = defMatch.Groups[2];
                    AddErbItemIfTranslatable(
                        outItems,
                        valGroup.Value,
                        TranslationTier.L1_CoreSkeleton,
                        rel,
                        "__ERH__",
                        i + 1,
                        valGroup.Index,
                        valGroup.Index + valGroup.Length,
                        "ERH_DEFINE",
                        Array.Empty<string>(),
                        null,
                        logicKeyStrings);
                    continue;
                }

                var dimsMatch = ErhDimsHeaderRegex().Match(raw);
                if (!dimsMatch.Success)
                    continue;

                int eqIdx = FindCharOutsideQuotes(raw, '=');
                if (eqIdx < 0)
                    continue;

                foreach (var (val, spanStart, spanEnd) in ScanQuotedLiteralsAfter(raw, eqIdx + 1))
                {
                    AddErbItemIfTranslatable(
                        outItems,
                        val,
                        TranslationTier.L1_CoreSkeleton,
                        rel,
                        "__ERH__",
                        i + 1,
                        spanStart,
                        spanEnd,
                        "ERH_DIMS",
                        Array.Empty<string>(),
                        null,
                        logicKeyStrings);
                }
            }
        }
    }

    private static int FindCharOutsideQuotes(string line, char target)
    {
        bool inQuotes = false;
        for (int i = 0; i < line.Length; i++)
        {
            char c = line[i];
            if (c == '\\' && inQuotes && i + 1 < line.Length)
            {
                i++;
                continue;
            }
            if (c == '"')
            {
                inQuotes = !inQuotes;
                continue;
            }
            if (!inQuotes && c == ';')
                return -1;
            if (!inQuotes && c == target)
                return i;
        }
        return -1;
    }

    private static List<(string Value, int SpanStart, int SpanEnd)> ScanQuotedLiteralsAfter(string line, int startIdx)
    {
        var results = new List<(string, int, int)>();
        bool inQuotes = false;
        int contentStart = -1;

        for (int i = startIdx; i < line.Length; i++)
        {
            char c = line[i];
            if (c == '\\' && inQuotes && i + 1 < line.Length)
            {
                i++;
                continue;
            }
            if (c == '"')
            {
                if (!inQuotes)
                {
                    inQuotes = true;
                    contentStart = i + 1;
                }
                else
                {
                    inQuotes = false;
                    if (contentStart >= 0 && i >= contentStart)
                    {
                        results.Add((line[contentStart..i], contentStart, i));
                    }
                    contentStart = -1;
                }
                continue;
            }
            if (!inQuotes && c == ';')
                break;
        }
        return results;
    }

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
