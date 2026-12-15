using MinorShift.Emuera.Runtime.Utils;
using System.Text.RegularExpressions;
using EraLoc.Core.Text;
using MinorShift.Emuera.Headless;
using MinorShift.Emuera.Runtime.Script.Data;
using MinorShift.Emuera.Runtime.Script.Statements;
using MinorShift.Emuera.Runtime.Script.Statements.Expression;
using MinorShift.Emuera.Runtime.Script.Statements.Function;
using MinorShift.Emuera.Runtime.Script.Statements.Variable;

namespace EraLoc.Emuera;

public sealed record AstSpanItem(
    string Payload,
    int SpanStart,
    int SpanEnd,
    string CommandKind
);

public sealed record AstDataflowResult(
    Dictionary<string, HashSet<int>> SafeCallMap,
    Dictionary<string, HashSet<int>> UnsafeCallMap,
    Dictionary<string, Dictionary<int, string>> FormalParamNames,
    Dictionary<string, Dictionary<int, List<AstSpanItem>>> SafeReturnSpans,
    Dictionary<string, Dictionary<int, List<AstSpanItem>>> SafeAssignSpans,
    int SafeReturnFuncCount
);

internal static class AstDataflowAnalyzer
{
    private static readonly HashSet<string> KeySinkMethodNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "GETNUM", "FINDELEMENT", "STRFORM", "EXISTVAR", "VARSIZE",
        "GETVAR", "SETVAR", "GETVARS", "SETVARS",
        "CSVNAME", "CSVCALLNAME", "CSVABL", "CSVTALENT", "CSVBASE", "CSVEXP", "CSVMARK", "CSVCSTR",
        "DT_CREATE", "DT_COLUMN_ADD", "DT_CELL_GET", "DT_CELL_GETS", "DT_CELL_SET", "DT_SELECT",
        "MAP_CREATE", "MAP_GET", "MAP_HAS", "MAP_SET",
        "XML_DOCUMENT", "XML_GET", "XML_SET",
        "STRFIND", "STRCOUNT", "GROUPMATCH"
    };

    private static readonly HashSet<string> ComparisonMethodTypeNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "EqualStrStr", "NotEqualStrStr", "GreaterStrStr", "LessStrStr", "GreaterEqualStrStr", "LessEqualStrStr"
    };

    private static readonly HashSet<string> SafeLocalAssignVars = new(StringComparer.OrdinalIgnoreCase)
    {
        "LOCALS", "RESULTS", "TSTR"
    };

    public static AstDataflowResult Analyze(
        IReadOnlyList<FunctionLabelLine> labels,
        Func<ScriptPosition?, string> getRawLine,
        IReadOnlySet<FunctionCode> printCodes,
        IReadOnlySet<FunctionCode> buttonCodes,
        IReadOnlySet<FunctionCode> htmlCodes,
        IReadOnlySet<FunctionCode> printDataCodes)
    {
        // Per-function formal parameters: func -> (varKey -> paramIdx)
        var funcParams = new Dictionary<string, Dictionary<string, int>>(StringComparer.OrdinalIgnoreCase);
        var formalParamNames = new Dictionary<string, Dictionary<int, string>>(StringComparer.OrdinalIgnoreCase);
        var stringReturnFuncs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // Node representation in global dataflow graph:
        // Var node: (FuncName, VarKey) where VarKey is e.g. "ARGS:0", "LOCALS:0", "TXT0", "ARGS:*"
        // Return node: (FuncName, "$RET")
        var uiSinks = new HashSet<(string Func, string Node)>(FuncNodeComparer.Instance);
        var keySinks = new HashSet<(string Func, string Node)>(FuncNodeComparer.Instance);

        // Directed propagation edges: if `Target` is in UI_SINK/KEY_SINK, then `Source` also gets it.
        // Edge: (SourceFunc, SourceNode) -> (TargetFunc, TargetNode)
        // i.e. Source flows INTO Target.
        var flowEdges = new List<((string Func, string Node) Source, (string Func, string Node) Target)>();

        // Candidate assignments: (Func, DestVarKey, LineNo, RhsExpr, RawLine)
        var assignCandidates = new List<(string Func, string DestKey, int LineNo, AExpression Rhs, string RawLine)>();
        // Candidate RETURNF: (Func, LineNo, Expr, RawLine)
        var returnCandidates = new List<(string Func, int LineNo, AExpression Expr, string RawLine)>();

        // 1. Collect formal parameters from Emuera AST (no ARGS:0..7 cap!)
        foreach (var label in labels)
        {
            string fn = label.LabelName;
            if (label.IsMethod && label.MethodType == typeof(string))
                stringReturnFuncs.Add(fn);

            var pMap = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            var idxToName = new Dictionary<int, string>();

            if (label.Arg != null && label.Arg.Length > 0)
            {
                for (int i = 0; i < label.Arg.Length; i++)
                {
                    var vt = label.Arg[i];
                    if (vt == null || vt.Identifier == null)
                        continue;

                    string varName = vt.Identifier.Name ?? "";
                    if (varName.Equals("ARG", StringComparison.OrdinalIgnoreCase))
                        continue;

                    string key = GetVarKey(vt);
                    if (!string.IsNullOrEmpty(key))
                    {
                        pMap[key] = i;
                        idxToName[i] = key;
                    }
                }
            }

            // Always ensure ARGS:0..31 fallback for functions accessing ARGS without formal declaration
            for (int i = 0; i < 32; i++)
            {
                string k = $"ARGS:{i}";
                pMap.TryAdd(k, i);
            }
            pMap.TryAdd("ARGS", 0);

            funcParams[fn] = pMap;
            formalParamNames[fn] = idxToName;
        }

        // 2. Walk every InstructionLine in every function using typed Argument & AExpression AST
        foreach (var label in labels)
        {
            string fn = label.LabelName;
            LogicalLine? cur = label.NextLine;
            while (cur != null && cur is not NullLine && cur is not FunctionLabelLine)
            {
                if (cur is InstructionLine instr && instr.Position != null)
                {
                    var code = instr.FunctionCode;
                    int lineNo = instr.Position.Value.LineNo;
                    string rawLine = getRawLine(instr.Position);

                    if (printCodes.Contains(code) || printDataCodes.Contains(code))
                    {
                        foreach (var expr in EnumerateArgumentExpressions(instr.Argument))
                            CollectDisplayExprRefs(fn, expr, uiSinks, keySinks, flowEdges);
                    }
                    else if (buttonCodes.Contains(code))
                    {
                        if (instr.Argument is SpButtonArgument btnArg)
                        {
                            if (btnArg.PrintStrTerm != null)
                                CollectDisplayExprRefs(fn, btnArg.PrintStrTerm, uiSinks, keySinks, flowEdges);
                            if (btnArg.ButtonWord != null)
                                CollectExprSideEffects(fn, btnArg.ButtonWord, isLogicSink: false, uiSinks, keySinks, flowEdges);
                        }
                        else
                        {
                            foreach (var expr in EnumerateArgumentExpressions(instr.Argument))
                                CollectDisplayExprRefs(fn, expr, uiSinks, keySinks, flowEdges);
                        }
                    }
                    else if (htmlCodes.Contains(code))
                    {
                        if (instr.Argument is HTML_PRINTArgument htmlArg && htmlArg.Term != null)
                            CollectDisplayExprRefs(fn, htmlArg.Term, uiSinks, keySinks, flowEdges);
                        else if (instr.Argument is SpHtmlPrint spHtml && spHtml.Str != null)
                            CollectDisplayExprRefs(fn, spHtml.Str, uiSinks, keySinks, flowEdges);
                    }
                    else if (code == FunctionCode.RETURNF)
                    {
                        if (instr.Argument is ExpressionArgument retArg && retArg.Term != null)
                        {
                            if (stringReturnFuncs.Contains(fn))
                                returnCandidates.Add((fn, lineNo, retArg.Term, rawLine));

                            CollectExprFlowsToTarget(fn, (fn, "$RET"), retArg.Term, keySinks, flowEdges);
                        }
                    }
                    else if (instr.Argument is SpSetArgument setArg && setArg.VariableDest != null && setArg.Term != null)
                    {
                        string destKey = GetVarKey(setArg.VariableDest);
                        if (!string.IsNullOrEmpty(destKey))
                        {
                            CollectExprFlowsToTarget(fn, (fn, destKey), setArg.Term, keySinks, flowEdges);

                            string baseName = setArg.VariableDest.Identifier?.Name ?? "";
                            bool isStringVar = setArg.VariableDest.Identifier?.IsString == true;
                            if (isStringVar && !EraTextUtils.IsCoreIdentifierCsvTable(baseName))
                            {
                                if (ContainsTranslatableJapaneseLiteral(setArg.Term))
                                    assignCandidates.Add((fn, destKey, lineNo, setArg.Term, rawLine));
                            }
                        }
                        // Also check variable index expressions on LHS (e.g. CFLAG:(ARGS:0) = 1 -> ARGS:0 is KEY_SINK!)
                        CollectVarIndexKeySinks(fn, setArg.VariableDest, keySinks, flowEdges);
                    }
                    else if (instr.Argument is SpCallArgment callArg)
                    {
                        string? callee = callArg.CallFunc?.TopLabel?.LabelName
                            ?? (callArg.FuncnameTerm is SingleStrTerm s ? s.Str : null);
                        var args = callArg.UDFArgument?.Arguments ?? (IReadOnlyList<AExpression>?)callArg.RowArgs;
                        if (!string.IsNullOrEmpty(callee) && args != null)
                        {
                            var calleeParamByIdx = GetIdxToKeyMap(funcParams, callee);
                            for (int i = 0; i < args.Count; i++)
                            {
                                if (args[i] == null) continue;
                                string targetParamKey = calleeParamByIdx.TryGetValue(i, out var pk) ? pk : $"ARGS:{i}";
                                CollectExprFlowsToTarget(fn, (callee, targetParamKey), args[i], keySinks, flowEdges);
                            }
                        }
                    }
                    else if (instr.Argument is SpCallFArgment callFArg)
                    {
                        string? callee = callFArg.FuncnameTerm is SingleStrTerm s ? s.Str : null;
                        if (!string.IsNullOrEmpty(callee) && callFArg.RowArgs != null)
                        {
                            var calleeParamByIdx = GetIdxToKeyMap(funcParams, callee);
                            for (int i = 0; i < callFArg.RowArgs.Count; i++)
                            {
                                if (callFArg.RowArgs[i] == null) continue;
                                string targetParamKey = calleeParamByIdx.TryGetValue(i, out var pk) ? pk : $"ARGS:{i}";
                                CollectExprFlowsToTarget(fn, (callee, targetParamKey), callFArg.RowArgs[i], keySinks, flowEdges);
                            }
                        }
                    }
                    else if (code == FunctionCode.THROW)
                    {
                        foreach (var expr in EnumerateArgumentExpressions(instr.Argument))
                            CollectExprSideEffects(fn, expr, isLogicSink: true, uiSinks, keySinks, flowEdges);
                    }
                    else
                    {
                        // Conditions (IF, ELSEIF, SIF, WHILE, CASE, etc.) and other statements
                        foreach (var expr in EnumerateArgumentExpressions(instr.Argument))
                            CollectExprSideEffects(fn, expr, isLogicSink: false, uiSinks, keySinks, flowEdges);
                    }
                }
                cur = cur.NextLine;
            }
        }

        // 3. Wildcard edges: if ARGS:* hits UI_SINK/KEY_SINK in a function, propagate to all ARGS:0..31 in that function
        foreach (var (fn, pMap) in funcParams)
        {
            foreach (var (key, _) in pMap)
            {
                int colon = key.IndexOf(':');
                if (colon > 0)
                {
                    string baseName = key[..colon];
                    string idxPart = key[(colon + 1)..];
                    if (idxPart != "*")
                        flowEdges.Add(((fn, key), (fn, $"{baseName}:*")));
                }
            }
            if (pMap.ContainsKey("ARGS:0"))
                flowEdges.Add(((fn, "ARGS"), (fn, "ARGS:0")));
        }

        // 3b. Zero-call-site #FUNCTIONS display-semantic fallback (e.g. @ITEM_DESCRIPTION_1)
        var calledFuncs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (srcNode, tgtNode) in flowEdges)
        {
            if (!string.Equals(srcNode.Func, tgtNode.Func, StringComparison.OrdinalIgnoreCase))
                calledFuncs.Add(tgtNode.Func);
            if (srcNode.Node == "$RET" && !string.Equals(srcNode.Func, tgtNode.Func, StringComparison.OrdinalIgnoreCase))
                calledFuncs.Add(srcNode.Func);
        }
        foreach (var (sFn, sNode) in uiSinks)
        {
            if (sNode == "$RET")
                calledFuncs.Add(sFn);
        }
        foreach (var (kFn, kNode) in keySinks)
        {
            if (kNode == "$RET")
                calledFuncs.Add(kFn);
        }

        foreach (var sFn in stringReturnFuncs)
        {
            if (uiSinks.Contains((sFn, "$RET")) || keySinks.Contains((sFn, "$RET")))
                continue;
            if (!calledFuncs.Contains(sFn) && IsDisplaySemanticFuncName(sFn))
                uiSinks.Add((sFn, "$RET"));
        }

        // 4. Fixed-point propagation for UI_SINK and KEY_SINK
        PropagateToFixedPoint(uiSinks, flowEdges);
        PropagateToFixedPoint(keySinks, flowEdges);

        // 5. Build SafeCallMap & UnsafeCallMap
        var safeCallMap = new Dictionary<string, HashSet<int>>(StringComparer.OrdinalIgnoreCase);
        var unsafeCallMap = new Dictionary<string, HashSet<int>>(StringComparer.OrdinalIgnoreCase);

        foreach (var (fn, pMap) in funcParams)
        {
            foreach (var (varKey, idx) in pMap)
            {
                var node = (fn, varKey);
                bool isUi = uiSinks.Contains(node);
                bool isKey = keySinks.Contains(node);

                if (isKey)
                {
                    AddMapIndex(unsafeCallMap, fn, idx);
                }
                else if (isUi)
                {
                    AddMapIndex(safeCallMap, fn, idx);
                }
            }
            if (safeCallMap.TryGetValue(fn, out var sSet) && unsafeCallMap.TryGetValue(fn, out var uSet))
                sSet.ExceptWith(uSet);
        }

        // 6. Build SafeReturnSpans (for #FUNCTIONS whose $RET reaches UI_SINK and NOT KEY_SINK)
        var safeReturnSpans = new Dictionary<string, Dictionary<int, List<AstSpanItem>>>(StringComparer.OrdinalIgnoreCase);
        foreach (var (fn, lineNo, expr, rawLine) in returnCandidates)
        {
            var retNode = (fn, "$RET");
            if (!uiSinks.Contains(retNode) || keySinks.Contains(retNode))
                continue;

            var spans = ExtractExpressionLiteralSpans(expr, rawLine, "RETURNF");
            if (spans.Count > 0)
            {
                if (!safeReturnSpans.TryGetValue(fn, out var byLine))
                    safeReturnSpans[fn] = byLine = [];
                if (!byLine.TryGetValue(lineNo, out var list))
                    byLine[lineNo] = list = [];
                list.AddRange(spans);
            }
        }

        // 7a. Identify global RESULTS:N (N >= 1) keys that appear in UI_SINK and never in KEY_SINK across the project
        var globalUiResultsKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var globalKeyResultsKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (_, node) in uiSinks)
        {
            if (IsIndexedResultsDisplayKey(node))
                globalUiResultsKeys.Add(node);
        }
        foreach (var (_, node) in keySinks)
        {
            if (IsIndexedResultsDisplayKey(node))
                globalKeyResultsKeys.Add(node);
        }
        globalUiResultsKeys.ExceptWith(globalKeyResultsKeys);

        // 7b. Build SafeAssignSpans (for LOCALS/RESULTS/TSTR assignments flowing to UI_SINK and NOT KEY_SINK)
        var safeAssignSpans = new Dictionary<string, Dictionary<int, List<AstSpanItem>>>(StringComparer.OrdinalIgnoreCase);
        foreach (var (fn, destKey, lineNo, rhs, rawLine) in assignCandidates)
        {
            var destNode = (fn, destKey);
            bool isUiSafe = uiSinks.Contains(destNode) || globalUiResultsKeys.Contains(destKey);
            if (!isUiSafe || keySinks.Contains(destNode))
                continue;

            var spans = ExtractAssignLiteralSpans(rhs, rawLine, stringReturnFuncs.Contains(fn) ? "RETURNF_LOCAL" : "SAFE_ASSIGN");
            if (spans.Count > 0)
            {
                if (!safeAssignSpans.TryGetValue(fn, out var byLine))
                    safeAssignSpans[fn] = byLine = [];
                if (!byLine.TryGetValue(lineNo, out var list))
                    byLine[lineNo] = list = [];
                list.AddRange(spans);
            }
        }

        int safeReturnFuncCount = stringReturnFuncs.Count(f => uiSinks.Contains((f, "$RET")) && !keySinks.Contains((f, "$RET")));
        return new AstDataflowResult(
            SafeCallMap: safeCallMap,
            UnsafeCallMap: unsafeCallMap,
            FormalParamNames: formalParamNames,
            SafeReturnSpans: safeReturnSpans,
            SafeAssignSpans: safeAssignSpans,
            SafeReturnFuncCount: safeReturnFuncCount);
    }

    private static bool IsDisplaySemanticFuncName(string fn)
    {
        string u = fn.ToUpperInvariant();
        return u.Contains("DESC") || u.Contains("MSG") || u.Contains("MESSAGE") ||
               u.Contains("TITLE") || u.Contains("TEXT") || u.Contains("LABEL") ||
               u.Contains("GREETING") || u.Contains("INFO") || u.Contains("HELP") ||
               u.Contains("HINT") || u.Contains("CAPTION") || u.Contains("SUMMARY") ||
               u.Contains("DIALOG") || u.Contains("NAME");
    }

    private static List<AstSpanItem> ExtractAssignLiteralSpans(AExpression rhs, string rawLine, string commandKind)
    {
        int eqIdx = rawLine.IndexOf('=');
        int minOffset = eqIdx >= 0 ? eqIdx + 1 : 0;
        var quoted = ExtractExpressionLiteralSpans(rhs, rawLine, commandKind, minOffset);
        if (quoted.Count > 0)
            return quoted;

        // Unquoted ERB string assignment: e.g. `MSG = ローカルメッセージ`
        if (rhs is SingleStrTerm s && !string.IsNullOrWhiteSpace(s.Str) && eqIdx >= 0)
        {
            int start = eqIdx + 1;
            while (start < rawLine.Length && char.IsWhiteSpace(rawLine[start]))
                start++;
            int end = rawLine.Length;
            while (end > start && char.IsWhiteSpace(rawLine[end - 1]))
                end--;
            // Strip inline comment if present
            string stripped = EraSafetyRules.StripInlineComment(rawLine[start..end]).TrimEnd();
            end = start + stripped.Length;
            if (end > start && string.Equals(rawLine[start..end], s.Str, StringComparison.Ordinal))
                return [new AstSpanItem(s.Str, start, end, commandKind)];
        }
        return [];
    }

    public static List<AstSpanItem> ExtractExpressionLiteralSpans(
        AExpression? expr,
        string rawLine,
        string commandKind,
        int minSearchOffset = 0,
        bool stopAtTopLevelComma = false)
    {
        var results = new List<AstSpanItem>();
        if (expr == null || string.IsNullOrEmpty(rawLine))
            return results;

        var leaves = new List<string>();
        CollectJapaneseLiteralLeaves(expr, leaves);
        if (leaves.Count == 0)
            return results;

        int maxOffset = stopAtTopLevelComma
            ? FindTopLevelCommaOrCommentEnd(rawLine, minSearchOffset)
            : rawLine.Length;

        int cursor = Math.Clamp(minSearchOffset, 0, maxOffset);
        foreach (string leafText in leaves)
        {
            if (!TryFindQuotedLiteralSpan(rawLine, leafText, cursor, maxOffset, out int spanStart, out int spanEnd, out int nextCursor))
                continue;

            results.Add(new AstSpanItem(rawLine[spanStart..spanEnd], spanStart, spanEnd, commandKind));
            cursor = nextCursor;
        }

        // Fallback for constant-folded SingleStrTerm (e.g. `" " * 23 + "20XX年..." + " " * 23` reduced by Emuera to a single string)
        if (results.Count == 0 && expr is SingleStrTerm folded && !string.IsNullOrEmpty(folded.Str))
        {
            int pos = Math.Clamp(minSearchOffset, 0, maxOffset);
            while (pos < maxOffset)
            {
                char c = rawLine[pos];
                if (c == ';') break;
                if (c == '"')
                {
                    int cs = pos + 1;
                    int j = cs;
                    while (j < maxOffset)
                    {
                        if (rawLine[j] == '\\' && j + 1 < maxOffset) { j += 2; continue; }
                        if (rawLine[j] == '"') break;
                        j++;
                    }
                    if (j >= maxOffset) break;
                    string inner = rawLine[cs..j];
                    if (EraTextUtils.JapaneseCharRegex().IsMatch(inner) && folded.Str.Contains(inner, StringComparison.Ordinal))
                    {
                        results.Add(new AstSpanItem(inner, cs, j, commandKind));
                    }
                    pos = j + 1;
                    continue;
                }
                pos++;
            }
        }

        return results;
    }

    private static int FindTopLevelCommaOrCommentEnd(string rawLine, int startOffset)
    {
        bool inQuotes = false;
        int parenDepth = 0;
        for (int i = Math.Clamp(startOffset, 0, rawLine.Length); i < rawLine.Length; i++)
        {
            char c = rawLine[i];
            if (c == '"')
            {
                if (inQuotes && i > 0 && rawLine[i - 1] == '\\') continue;
                inQuotes = !inQuotes;
                continue;
            }
            if (inQuotes) continue;
            if (c == ';') return i;
            if (c == '(') parenDepth++;
            else if (c == ')' && parenDepth > 0) parenDepth--;
            else if (c == ',' && parenDepth == 0) return i;
        }
        return rawLine.Length;
    }

    private static void CollectJapaneseLiteralLeaves(AExpression expr, List<string> leaves)
    {
        switch (expr)
        {
            case SingleStrTerm s:
                if (!string.IsNullOrWhiteSpace(s.Str) && EraTextUtils.JapaneseCharRegex().IsMatch(s.Str))
                    leaves.Add(s.Str);
                break;

            case StrFormTerm sf:
                var (strs, terms) = AstBridge.InspectStrForm(sf.StrForm);
                // Reconstruct raw inner form text or check if any literal segment / full form has Japanese
                bool hasJp = strs.Any(seg => !string.IsNullOrEmpty(seg) && EraTextUtils.JapaneseCharRegex().IsMatch(seg));
                if (hasJp)
                {
                    // For StrFormTerm, the source literal in rawLine starts with strs[0] and ends with strs[^1]
                    leaves.Add(ReconstructStrFormHint(strs));
                }
                // Also inspect nested UserDefinedMethodTerm / FunctionMethodTerm inside %...% if needed?
                // No: placeholders like %NAME% stay intact inside the StrFormTerm span!
                break;

            case FunctionMethodTerm fm:
                var (_, _, typeName, args) = AstBridge.InspectFunctionMethod(fm);
                // Only decompose string-building operators (+, *, ?:) and formatting
                if (typeName.StartsWith("Plus", StringComparison.Ordinal) ||
                    typeName.StartsWith("Mult", StringComparison.Ordinal) ||
                    typeName.Contains("Ternary", StringComparison.OrdinalIgnoreCase) ||
                    typeName.Contains("Cond", StringComparison.OrdinalIgnoreCase))
                {
                    foreach (var a in args)
                    {
                        if (a != null)
                            CollectJapaneseLiteralLeaves(a, leaves);
                    }
                }
                break;
        }
    }

    private static string ReconstructStrFormHint(string[] strs)
    {
        // Marker format handled by TryFindQuotedLiteralSpan when matching StrFormTerm
        return "\u0001STRFORM\u0001" + string.Join("\u0002", strs);
    }

    private static bool TryFindQuotedLiteralSpan(
        string rawLine,
        string leafHint,
        int startOffset,
        int maxOffset,
        out int spanStart,
        out int spanEnd,
        out int nextCursor)
    {
        spanStart = 0;
        spanEnd = 0;
        nextCursor = startOffset;

        bool isStrForm = leafHint.StartsWith("\u0001STRFORM\u0001", StringComparison.Ordinal);
        string[]? formSegs = isStrForm
            ? leafHint["\u0001STRFORM\u0001".Length..].Split('\u0002')
            : null;

        int i = startOffset;
        while (i < maxOffset)
        {
            char c = rawLine[i];
            if (c == ';')
                break;

            if (c == '"')
            {
                int contentStart = i + 1;
                int j = contentStart;
                while (j < maxOffset)
                {
                    if (rawLine[j] == '\\' && j + 1 < maxOffset)
                    {
                        j += 2;
                        continue;
                    }
                    if (rawLine[j] == '"')
                        break;
                    j++;
                }

                if (j >= maxOffset)
                    break;

                string inner = rawLine[contentStart..j];
                bool matched = isStrForm
                    ? MatchesStrFormSegments(inner, formSegs!)
                    : string.Equals(inner, leafHint, StringComparison.Ordinal);

                if (matched)
                {
                    spanStart = contentStart;
                    spanEnd = j;
                    nextCursor = j + 1;
                    return true;
                }

                i = j + 1;
                continue;
            }
            i++;
        }

        return false;
    }

    private static bool MatchesStrFormSegments(string inner, string[] segs)
    {
        int pos = 0;
        foreach (string seg in segs)
        {
            if (string.IsNullOrEmpty(seg))
                continue;
            int found = inner.IndexOf(seg, pos, StringComparison.Ordinal);
            if (found < 0)
                return false;
            pos = found + seg.Length;
        }
        return true;
    }

    private static bool ContainsTranslatableJapaneseLiteral(AExpression expr)
    {
        var leaves = new List<string>();
        CollectJapaneseLiteralLeaves(expr, leaves);
        return leaves.Count > 0;
    }

    private static void CollectDisplayExprRefs(
        string fn,
        AExpression expr,
        HashSet<(string Func, string Node)> uiSinks,
        HashSet<(string Func, string Node)> keySinks,
        List<((string Func, string Node) Source, (string Func, string Node) Target)> flowEdges)
    {
        switch (expr)
        {
            case VariableTerm vt:
                string vk = GetVarKey(vt);
                if (!string.IsNullOrEmpty(vk))
                    uiSinks.Add((fn, vk));
                CollectVarIndexKeySinks(fn, vt, keySinks, flowEdges);
                break;

            case StrFormTerm sf:
                var (_, terms) = AstBridge.InspectStrForm(sf.StrForm);
                foreach (var t in terms)
                {
                    if (t != null)
                        CollectDisplayExprRefs(fn, t, uiSinks, keySinks, flowEdges);
                }
                break;

            case FunctionMethodTerm fm:
                var (_, methName, typeName, args) = AstBridge.InspectFunctionMethod(fm);
                if (KeySinkMethodNames.Contains(methName) || ComparisonMethodTypeNames.Contains(typeName))
                {
                    CollectExprSideEffects(fn, fm, isLogicSink: true, uiSinks, keySinks, flowEdges);
                }
                else
                {
                    foreach (var a in args)
                    {
                        if (a != null)
                            CollectDisplayExprRefs(fn, a, uiSinks, keySinks, flowEdges);
                    }
                }
                break;

            case SuperUserDefinedMethodTerm udm:
                string? callee = udm.Call?.TopLabel?.LabelName;
                if (!string.IsNullOrEmpty(callee))
                {
                    uiSinks.Add((callee, "$RET"));
                    var uArgs = udm.Argument?.Arguments;
                    if (uArgs != null)
                    {
                        for (int i = 0; i < uArgs.Length; i++)
                        {
                            if (uArgs[i] != null)
                                CollectExprFlowsToTarget(fn, (callee, $"ARGS:{i}"), uArgs[i], keySinks, flowEdges);
                        }
                    }
                }
                break;
        }
    }

    private static void CollectExprFlowsToTarget(
        string callerFn,
        (string Func, string Node) targetNode,
        AExpression expr,
        HashSet<(string Func, string Node)> keySinks,
        List<((string Func, string Node) Source, (string Func, string Node) Target)> flowEdges)
    {
        switch (expr)
        {
            case VariableTerm vt:
                string vk = GetVarKey(vt);
                if (!string.IsNullOrEmpty(vk))
                    flowEdges.Add(((callerFn, vk), targetNode));
                CollectVarIndexKeySinks(callerFn, vt, keySinks, flowEdges);
                break;

            case StrFormTerm sf:
                var (_, terms) = AstBridge.InspectStrForm(sf.StrForm);
                foreach (var t in terms)
                {
                    if (t != null)
                        CollectExprFlowsToTarget(callerFn, targetNode, t, keySinks, flowEdges);
                }
                break;

            case FunctionMethodTerm fm:
                var (_, methName, typeName, args) = AstBridge.InspectFunctionMethod(fm);
                if (KeySinkMethodNames.Contains(methName) || ComparisonMethodTypeNames.Contains(typeName))
                {
                    foreach (var a in args)
                    {
                        if (a != null)
                            CollectExprSideEffects(callerFn, a, isLogicSink: true, new HashSet<(string, string)>(FuncNodeComparer.Instance), keySinks, flowEdges);
                    }
                }
                else
                {
                    foreach (var a in args)
                    {
                        if (a != null)
                            CollectExprFlowsToTarget(callerFn, targetNode, a, keySinks, flowEdges);
                    }
                }
                break;

            case SuperUserDefinedMethodTerm udm:
                string? callee = udm.Call?.TopLabel?.LabelName;
                if (!string.IsNullOrEmpty(callee))
                {
                    flowEdges.Add(((callee, "$RET"), targetNode));
                    var uArgs = udm.Argument?.Arguments;
                    if (uArgs != null)
                    {
                        for (int i = 0; i < uArgs.Length; i++)
                        {
                            if (uArgs[i] != null)
                                CollectExprFlowsToTarget(callerFn, (callee, $"ARGS:{i}"), uArgs[i], keySinks, flowEdges);
                        }
                    }
                }
                break;
        }
    }

    private static void CollectExprSideEffects(
        string fn,
        AExpression expr,
        bool isLogicSink,
        HashSet<(string Func, string Node)> uiSinks,
        HashSet<(string Func, string Node)> keySinks,
        List<((string Func, string Node) Source, (string Func, string Node) Target)> flowEdges)
    {
        switch (expr)
        {
            case VariableTerm vt:
                if (isLogicSink)
                {
                    string vk = GetVarKey(vt);
                    if (!string.IsNullOrEmpty(vk))
                        keySinks.Add((fn, vk));
                }
                CollectVarIndexKeySinks(fn, vt, keySinks, flowEdges);
                break;

            case StrFormTerm sf:
                var (_, terms) = AstBridge.InspectStrForm(sf.StrForm);
                foreach (var t in terms)
                {
                    if (t != null)
                        CollectExprSideEffects(fn, t, isLogicSink, uiSinks, keySinks, flowEdges);
                }
                break;

            case FunctionMethodTerm fm:
                var (_, methName, typeName, args) = AstBridge.InspectFunctionMethod(fm);
                bool nextLogic = isLogicSink || KeySinkMethodNames.Contains(methName);
                if (!nextLogic && ComparisonMethodTypeNames.Contains(typeName) && args.Count == 2)
                {
                    // Only treat string comparison as KEY_SINK if comparing against a NON-EMPTY string literal
                    // (e.g. IF ARGS:2 == "桜" is KEY_SINK, whereas IF ARGS:0 != "" is just an empty check!)
                    nextLogic = IsNonEmptyStringLiteral(args[0]) || IsNonEmptyStringLiteral(args[1]);
                }
                foreach (var a in args)
                {
                    if (a != null)
                        CollectExprSideEffects(fn, a, nextLogic, uiSinks, keySinks, flowEdges);
                }
                break;

            case SuperUserDefinedMethodTerm udm:
                string? callee = udm.Call?.TopLabel?.LabelName;
                if (!string.IsNullOrEmpty(callee))
                {
                    if (isLogicSink)
                        keySinks.Add((callee, "$RET"));
                    var uArgs = udm.Argument?.Arguments;
                    if (uArgs != null)
                    {
                        for (int i = 0; i < uArgs.Length; i++)
                        {
                            if (uArgs[i] != null)
                                CollectExprFlowsToTarget(fn, (callee, $"ARGS:{i}"), uArgs[i], keySinks, flowEdges);
                        }
                    }
                }
                break;
        }
    }

    private static void CollectVarIndexKeySinks(
        string fn,
        VariableTerm vt,
        HashSet<(string Func, string Node)> keySinks,
        List<((string Func, string Node) Source, (string Func, string Node) Target)> flowEdges)
    {
        var args = AstBridge.InspectVariableArgs(vt);
        foreach (var a in args)
        {
            if (a == null || a is SingleLongTerm)
                continue;
            // If a string variable/call is used as an index into another variable (e.g. TALENT:(ARGS:0)), it's a KEY_SINK!
            if (a.GetOperandType() == typeof(string))
                CollectExprSideEffects(fn, a, isLogicSink: true, new HashSet<(string, string)>(FuncNodeComparer.Instance), keySinks, flowEdges);
        }
    }

    private static bool IsNonEmptyStringLiteral(AExpression? expr) => expr switch
    {
        SingleStrTerm s => !string.IsNullOrEmpty(s.Str),
        StrFormTerm sf => sf.StrForm != null && AstBridge.InspectStrForm(sf.StrForm).Strs.Any(seg => !string.IsNullOrEmpty(seg)),
        _ => false
    };

    internal static IEnumerable<AExpression> EnumerateArgumentExpressions(Argument? arg)
    {
        switch (arg)
        {
            case null:
                yield break;
            case ExpressionArgument ea when ea.Term != null:
                yield return ea.Term;
                break;
            case ExpressionsArgument esa when esa.ArgumentArray != null:
                foreach (var t in esa.ArgumentArray)
                    if (t != null) yield return t;
                break;
            case SpPrintVArgument pv when pv.Terms != null:
                foreach (var t in pv.Terms)
                    if (t != null) yield return t;
                break;
            case SpButtonArgument btn:
                if (btn.PrintStrTerm != null) yield return btn.PrintStrTerm;
                if (btn.ButtonWord != null) yield return btn.ButtonWord;
                break;
            case HTML_PRINTArgument hp when hp.Term != null:
                yield return hp.Term;
                break;
            case SpHtmlPrint shp when shp.Str != null:
                yield return shp.Str;
                break;
            case SpSetArgument sa when sa.Term != null:
                yield return sa.Term;
                break;
            case SpSetArrayArgument saa when saa.TermList != null:
                foreach (var t in saa.TermList)
                    if (t != null) yield return t;
                break;
            case CaseArgument ca when ca.CaseExps != null:
                foreach (var ce in ca.CaseExps)
                {
                    if (ce?.LeftTerm != null) yield return ce.LeftTerm;
                    if (ce?.RightTerm != null) yield return ce.RightTerm;
                }
                break;
            case SpCallArgment sca:
                if (sca.FuncnameTerm != null) yield return sca.FuncnameTerm;
                if (sca.UDFArgument?.Arguments != null)
                    foreach (var t in sca.UDFArgument.Arguments)
                        if (t != null) yield return t;
                if (sca.RowArgs != null)
                    foreach (var t in sca.RowArgs)
                        if (t != null) yield return t;
                break;
            case SpCallFArgment scfa:
                if (scfa.FuncnameTerm != null) yield return scfa.FuncnameTerm;
                if (scfa.FuncTerm != null) yield return scfa.FuncTerm;
                if (scfa.RowArgs != null)
                    foreach (var t in scfa.RowArgs)
                        if (t != null) yield return t;
                break;
            case SpCallSharpArgment scsa:
                if (scsa.FuncnameTerm != null) yield return scsa.FuncnameTerm;
                if (scsa.UDFArgument?.Arguments != null)
                    foreach (var t in scsa.UDFArgument.Arguments)
                        if (t != null) yield return t;
                if (scsa.RowArgs != null)
                    foreach (var t in scsa.RowArgs)
                        if (t != null) yield return t;
                break;
            case ExpressionArrayArgument eaa when eaa.TermList != null:
                foreach (var t in eaa.TermList)
                    if (t != null) yield return t;
                break;
            case MethodArgument ma when ma.MethodTerm != null:
                yield return ma.MethodTerm;
                break;
            case SpTimesArgument ta when ta.VariableDest != null:
                yield return ta.VariableDest;
                break;
            case SpBarArgument ba when ba.Terms != null:
                foreach (var t in ba.Terms)
                    if (t != null) yield return t;
                break;
            case SpSwapCharaArgument sca2:
                if (sca2.X != null) yield return sca2.X;
                if (sca2.Y != null) yield return sca2.Y;
                break;
            case SpSwapVarArgument sva:
                if (sva.var1 != null) yield return sva.var1;
                if (sva.var2 != null) yield return sva.var2;
                break;
            case SpSortcharaArgument ssa when ssa.SortKey != null:
                yield return ssa.SortKey;
                break;
            case SpForNextArgment fna:
                if (fna.Cnt != null) yield return fna.Cnt;
                if (fna.Start != null) yield return fna.Start;
                if (fna.End != null) yield return fna.End;
                if (fna.Step != null) yield return fna.Step;
                break;
            case SpPowerArgument pa:
                if (pa.VariableDest != null) yield return pa.VariableDest;
                if (pa.X != null) yield return pa.X;
                if (pa.Y != null) yield return pa.Y;
                break;
            case PrintDataArgument pda when pda.Var != null:
                yield return pda.Var;
                break;
            case StrDataArgument sda when sda.Var != null:
                yield return sda.Var;
                break;
            case BitArgument bita:
                if (bita.VariableDest != null) yield return bita.VariableDest;
                if (bita.Term != null)
                    foreach (var t in bita.Term)
                        if (t != null) yield return t;
                break;
            case SpVarSetArgument vsa:
                if (vsa.VariableDest != null) yield return vsa.VariableDest;
                if (vsa.Term != null) yield return vsa.Term;
                if (vsa.Start != null) yield return vsa.Start;
                if (vsa.End != null) yield return vsa.End;
                break;
            case SpCVarSetArgument cvsa:
                if (cvsa.VariableDest != null) yield return cvsa.VariableDest;
                if (cvsa.Index != null) yield return cvsa.Index;
                if (cvsa.Term != null) yield return cvsa.Term;
                if (cvsa.Start != null) yield return cvsa.Start;
                if (cvsa.End != null) yield return cvsa.End;
                break;
            case SpColorArgument cola:
                if (cola.R != null) yield return cola.R;
                if (cola.G != null) yield return cola.G;
                if (cola.B != null) yield return cola.B;
                if (cola.RGB != null) yield return cola.RGB;
                break;
            case SpSplitArgument spla:
                if (spla.TargetStr != null) yield return spla.TargetStr;
                if (spla.Split != null) yield return spla.Split;
                if (spla.Num != null) yield return spla.Num;
                break;
            case SpHtmlSplitArgument hspla:
                if (hspla.TargetStr != null) yield return hspla.TargetStr;
                if (hspla.Num != null) yield return hspla.Num;
                break;
            case SpGetIntArgument gia when gia.VarToken != null:
                yield return gia.VarToken;
                break;
            case SpArrayControlArgument aca:
                if (aca.VarToken != null) yield return aca.VarToken;
                if (aca.Num1 != null) yield return aca.Num1;
                if (aca.Num2 != null) yield return aca.Num2;
                break;
            case SpArrayShiftArgument asa:
                if (asa.VarToken != null) yield return asa.VarToken;
                if (asa.Num1 != null) yield return asa.Num1;
                if (asa.Num2 != null) yield return asa.Num2;
                if (asa.Num3 != null) yield return asa.Num3;
                if (asa.Num4 != null) yield return asa.Num4;
                break;
            case SpArraySortArgument asoa:
                if (asoa.VarToken != null) yield return asoa.VarToken;
                if (asoa.Num1 != null) yield return asoa.Num1;
                if (asoa.Num2 != null) yield return asoa.Num2;
                break;
            case SpCopyArrayArgument caa:
                if (caa.VarName1 != null) yield return caa.VarName1;
                if (caa.VarName2 != null) yield return caa.VarName2;
                break;
            case SpSaveDataArgument sda2:
                if (sda2.Target != null) yield return sda2.Target;
                if (sda2.StrExpression != null) yield return sda2.StrExpression;
                break;
            case SpSaveVarArgument sva2:
                if (sva2.Term != null) yield return sva2.Term;
                if (sva2.SavMes != null) yield return sva2.SavMes;
                break;
            case SpInputsArgument ia:
                if (ia.Def != null) yield return ia.Def;
                if (ia.Mouse != null) yield return ia.Mouse;
                if (ia.CanSkip != null) yield return ia.CanSkip;
                break;
            case SpTInputsArgument tia:
                if (tia.Time != null) yield return tia.Time;
                if (tia.Def != null) yield return tia.Def;
                if (tia.Disp != null) yield return tia.Disp;
                if (tia.Timeout != null) yield return tia.Timeout;
                if (tia.Mouse != null) yield return tia.Mouse;
                if (tia.CanSkip != null) yield return tia.CanSkip;
                break;
            case SpPrintShapeArgument psa when psa.Param != null:
                foreach (var p in psa.Param)
                    if (p?.num != null) yield return p.num;
                break;
            case SpPrintImgArgument pia:
                if (pia.Name != null) yield return pia.Name;
                if (pia.Nameb != null) yield return pia.Nameb;
                if (pia.Namem != null) yield return pia.Namem;
                if (pia.Param != null)
                    foreach (var p in pia.Param)
                        if (p?.num != null) yield return p.num;
                break;
            case SpDtColumnOptions dtco:
                if (dtco.DT != null) yield return dtco.DT;
                if (dtco.Column != null) yield return dtco.Column;
                if (dtco.Values != null)
                    foreach (var v in dtco.Values)
                        if (v != null) yield return v;
                break;
            case RefArgument ra when ra.SrcTerm != null:
                yield return ra.SrcTerm;
                break;
            case StrDoubleArgument stda when stda.Term != null:
                yield return stda.Term;
                break;
            case IntAsignArgument iaa when iaa.Exp != null:
                yield return iaa.Exp;
                break;
        }
    }

    private static bool IsIndexedResultsDisplayKey(string node)
    {
        if (!node.StartsWith("RESULTS:", StringComparison.OrdinalIgnoreCase))
            return false;
        string idx = node["RESULTS:".Length..];
        return int.TryParse(idx, out int n) && n >= 1;
    }

    private static string GetVarKey(VariableTerm vt)
    {
        string name = vt.Identifier?.Name ?? "";
        if (string.IsNullOrEmpty(name))
            return "";

        if (vt is FixedVariableTerm fvt)
            return $"{name}:{fvt.Index1}";

        var args = AstBridge.InspectVariableArgs(vt);
        if (args.Length == 0)
            return $"{name}:0";

        if (args[0] is SingleLongTerm sl)
            return $"{name}:{sl.Int}";

        return $"{name}:*";
    }

    private static Dictionary<int, string> GetIdxToKeyMap(
        Dictionary<string, Dictionary<string, int>> funcParams,
        string callee)
    {
        var map = new Dictionary<int, string>();
        if (!funcParams.TryGetValue(callee, out var pMap))
            return map;
        foreach (var (k, idx) in pMap)
        {
            if (!map.ContainsKey(idx) || k.Length > map[idx].Length)
                map[idx] = k;
        }
        return map;
    }

    private static void PropagateToFixedPoint(
        HashSet<(string Func, string Node)> set,
        List<((string Func, string Node) Source, (string Func, string Node) Target)> edges)
    {
        bool changed = true;
        int guard = 0;
        while (changed && guard++ < 64)
        {
            changed = false;
            foreach (var (src, tgt) in edges)
            {
                if (set.Contains(tgt) && set.Add(src))
                    changed = true;
            }
        }
    }

    private static void AddMapIndex(Dictionary<string, HashSet<int>> map, string fn, int idx)
    {
        if (!map.TryGetValue(fn, out var set))
            map[fn] = set = [];
        set.Add(idx);
    }

    private sealed class FuncNodeComparer : IEqualityComparer<(string Func, string Node)>
    {
        public static readonly FuncNodeComparer Instance = new();
        public bool Equals((string Func, string Node) x, (string Func, string Node) y) =>
            string.Equals(x.Func, y.Func, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(x.Node, y.Node, StringComparison.OrdinalIgnoreCase);
        public int GetHashCode((string Func, string Node) obj) =>
            HashCode.Combine(
                StringComparer.OrdinalIgnoreCase.GetHashCode(obj.Func),
                StringComparer.OrdinalIgnoreCase.GetHashCode(obj.Node));
    }
}
