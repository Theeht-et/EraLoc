using System.Text.RegularExpressions;
using EraLoc.Core.Models;
using EraLoc.Core.Text;
using MinorShift.Emuera.Analysis;
using MinorShift.Emuera.Headless;
using MinorShift.Emuera.Runtime.Script.Statements;
using MinorShift.Emuera.Runtime.Script.Statements.Expression;
using MinorShift.Emuera.Runtime.Script.Statements.Function;
using MinorShift.Emuera.Runtime.Script.Statements.Variable;
using MinorShift.Emuera.Runtime.Utils;

namespace EraLoc.Emuera;

internal sealed class LineRewritePlan
{
    public HashSet<string> SubscriptVars { get; } = new(StringComparer.OrdinalIgnoreCase);
    public List<(string TableKey, string Original, string Translation, bool AllowUnquotedAssign)> SyncReplacements { get; } = [];
}

/// <summary>
/// AST 驱动的符号联动计划收集器：
/// 在 init 单次 Emuera 解析中一次性收集全部 5 类符号联动点（下标、GETNUM、内置/自定义查找与 CSV 返回比对、*NAME/CSTR 逻辑同步、动态告警）
/// 以及 .erh 头文件位点，并持久化到 SQLite。
/// </summary>
internal static class SymbolLinkagePlanner
{
    private static readonly Regex NonCharaNameVarRegex = new(
        $@"\b({string.Join('|', EraCsvSchema.NameVarToTable
            .Where(kv => kv.Value is not ("CHARANAME" or "CSTR"))
            .Select(kv => Regex.Escape(kv.Key))
            .OrderByDescending(k => k.Length))})\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly HashSet<string> CharaCsvReturnMethods = new(StringComparer.OrdinalIgnoreCase)
    {
        "CSVNAME", "CSVCALLNAME", "CSVNICKNAME", "CSVMASTERNAME"
    };

    private static readonly Regex CharaCsvReturnRegex = new(
        @"\b(CSVNAME|CSVCALLNAME|CSVNICKNAME|CSVMASTERNAME|CSVCSTR)\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly HashSet<string> FindCharaMethods = new(StringComparer.OrdinalIgnoreCase)
    {
        "FINDCHARA", "FINDLASTCHARA", "FIND_CHARADATA"
    };

    public static List<SymbolLinkageSite> CollectSitesFromLoadedAst(
        string srcErb,
        IReadOnlyList<FunctionLabelLine> allLabels,
        IReadOnlySet<string> knownVarNames)
    {
        var sites = new List<SymbolLinkageSite>();
        var siteDedup = new HashSet<(string RelFile, int LineNo, SymbolLinkageKind Kind, string TargetKey, string? OriginalText, bool AllowUnquoted)>();
        var resolvedFileCache = new Dictionary<string, (string FullPath, string RelPath, string[] Lines)>(StringComparer.OrdinalIgnoreCase);

        void AddSite(string rel, int lineNo, SymbolLinkageKind kind, string targetKey, string? originalText = null, bool allowUnquoted = false)
        {
            if (string.IsNullOrEmpty(rel) || lineNo <= 0 || string.IsNullOrEmpty(targetKey))
                return;
            var key = (rel, lineNo, kind, targetKey, originalText, allowUnquoted);
            if (siteDedup.Add(key))
            {
                sites.Add(new SymbolLinkageSite(rel, lineNo, kind, targetKey, originalText, allowUnquoted));
            }
        }

        (string FullPath, string RelPath, string[] Lines) GetFileInfo(ScriptPosition? pos)
        {
            if (pos == null || string.IsNullOrEmpty(pos.Value.Filename))
                return (string.Empty, string.Empty, Array.Empty<string>());

            string key = pos.Value.Filename;
            if (resolvedFileCache.TryGetValue(key, out var cached))
                return cached;

            string rawPath = key.Replace('\\', Path.DirectorySeparatorChar);
            string fullPath;
            if (Path.IsPathRooted(rawPath) && File.Exists(rawPath))
            {
                fullPath = rawPath;
            }
            else
            {
                string trimmed = rawPath.TrimStart(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                string fromRoot = Path.DirectorySeparatorChar + trimmed;
                if (File.Exists(fromRoot))
                {
                    fullPath = fromRoot;
                }
                else
                {
                    string candidate = Path.Combine(srcErb, trimmed);
                    fullPath = File.Exists(candidate)
                        ? candidate
                        : EraTextUtils.ResolveCaseInsensitivePath(srcErb, trimmed);
                }
            }

            string rel = string.IsNullOrEmpty(fullPath)
                ? string.Empty
                : Path.GetRelativePath(srcErb, fullPath).Replace('\\', '/').ToLowerInvariant();
            string[] lines = (!string.IsNullOrEmpty(fullPath) && File.Exists(fullPath))
                ? EraTextUtils.ReadGameLines(fullPath)
                : Array.Empty<string>();

            var entry = (fullPath, rel, lines);
            resolvedFileCache[key] = entry;
            return entry;
        }

        var customLookupParams = DiscoverCustomLookupParams(allLabels);
        bool hasItemPrice = knownVarNames.Contains("ITEMPRICE");
        var dynamicGetnumResultsTables = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var resultsLiteralAssigns = new List<(string Rel, int LineNo, string Literal)>();

        foreach (var label in allLabels)
        {
            var selectTableStack = new Stack<string?>();
            LogicalLine? cur = label.NextLine;
            while (cur != null && cur is not FunctionLabelLine)
            {
                if (cur is InstructionLine instr && instr.Position != null)
                {
                    var (_, rel, fileLines) = GetFileInfo(instr.Position);
                    int lineNo = instr.Position.Value.LineNo;
                    if (!string.IsNullOrEmpty(rel) && lineNo > 0)
                    {
                        var lineSites = new List<(SymbolLinkageKind Kind, string TargetKey, string? OriginalText, bool AllowUnquoted)>();

                        void RecordLocal(SymbolLinkageKind k, string tk, string? ot = null, bool au = false)
                        {
                            AddSite(rel, lineNo, k, tk, ot, au);
                            lineSites.Add((k, tk, ot, au));
                        }

                        switch (instr.FunctionCode)
                        {
                            case FunctionCode.SELECTCASE:
                            {
                                string? tbl = null;
                                if (instr.Argument is ExpressionArgument ea)
                                    tbl = TryGetSemanticTable(ea.Term);
                                selectTableStack.Push(tbl);
                                break;
                            }
                            case FunctionCode.ENDSELECT:
                                if (selectTableStack.Count > 0)
                                    selectTableStack.Pop();
                                break;
                            case FunctionCode.CASE:
                            {
                                if (selectTableStack.TryPeek(out string? activeTbl) &&
                                    activeTbl != null &&
                                    instr.Argument is CaseArgument ca &&
                                    ca.CaseExps != null)
                                {
                                    foreach (var ce in ca.CaseExps)
                                    {
                                        if (ce?.LeftTerm is SingleStrTerm ls)
                                            RecordLocal(SymbolLinkageKind.LogicSync, activeTbl, ls.Str);
                                        if (ce?.RightTerm is SingleStrTerm rs)
                                            RecordLocal(SymbolLinkageKind.LogicSync, activeTbl, rs.Str);
                                    }
                                }
                                break;
                            }
                        }

                        if (instr.IsError && lineNo <= fileLines.Length && fileLines[lineNo - 1].Contains(':'))
                            RecordLocal(SymbolLinkageKind.Subscript, "*");

                        if (instr.Argument is SpSetArgument setArg && setArg.VariableDest != null)
                        {
                            string? destVarName = setArg.VariableDest.Identifier?.Name;
                            if (!string.IsNullOrEmpty(destVarName) && knownVarNames.Contains(destVarName))
                                RecordLocal(SymbolLinkageKind.Subscript, destVarName);

                            string? destTable = TryGetSemanticTable(setArg.VariableDest);
                            if (destTable is "CHARANAME" or "CSTR" && setArg.Term != null)
                            {
                                string? rhsLiteral = setArg.Term switch
                                {
                                    SingleStrTerm st => st.Str,
                                    StrFormTerm sf => TryExtractSingleLiteralStrForm(sf),
                                    _ => null
                                };
                                if (!string.IsNullOrEmpty(rhsLiteral))
                                    RecordLocal(SymbolLinkageKind.LogicSync, destTable, rhsLiteral, au: true);
                            }
                            else if (string.Equals(destVarName, "RESULTS", StringComparison.OrdinalIgnoreCase) && setArg.Term != null)
                            {
                                bool isIdxZero = setArg.VariableDest is FixedVariableTerm fvtRes
                                    ? fvtRes.Index1 == 0
                                    : AstBridge.InspectVariableArgs(setArg.VariableDest).FirstOrDefault() is not SingleLongTerm slRes || slRes.Int == 0;
                                if (isIdxZero)
                                {
                                    string? rhsLiteral = setArg.Term switch
                                    {
                                        SingleStrTerm st => st.Str,
                                        StrFormTerm sf => TryExtractSingleLiteralStrForm(sf),
                                        _ => null
                                    };
                                    if (!string.IsNullOrEmpty(rhsLiteral))
                                        resultsLiteralAssigns.Add((rel, lineNo, rhsLiteral));
                                }
                            }
                        }

                        if (instr.Argument is SpCallArgment callArg)
                        {
                            string? callee = callArg.CallFunc?.TopLabel?.LabelName
                                ?? (callArg.FuncnameTerm is SingleStrTerm s ? s.Str : null);
                            var cArgs = callArg.UDFArgument?.Arguments ?? (IReadOnlyList<AExpression>?)callArg.RowArgs;
                            if (!string.IsNullOrEmpty(callee) &&
                                cArgs != null &&
                                customLookupParams.TryGetValue(callee, out var paramTables))
                            {
                                foreach (var (argIdx, tbl) in paramTables)
                                {
                                    if (argIdx >= 0 && argIdx < cArgs.Count && cArgs[argIdx] is SingleStrTerm lit && !string.IsNullOrEmpty(lit.Str))
                                        RecordLocal(SymbolLinkageKind.LogicSync, tbl, lit.Str);
                                }
                            }
                        }

                        AstWalker.WalkInstructionExpressions(instr, e =>
                        {
                            switch (e)
                            {
                                case VariableTerm vt:
                                {
                                    var varArgs = AstBridge.InspectVariableArgs(vt);
                                    string? varName = vt.Identifier?.Name;
                                    if (!string.IsNullOrEmpty(varName) && knownVarNames.Contains(varName))
                                    {
                                        if (vt is FixedVariableTerm || varArgs.Any(a => a is SingleLongTerm || a is VariableStrArgTerm || a is SingleStrTerm))
                                            RecordLocal(SymbolLinkageKind.Subscript, varName);
                                    }
                                    break;
                                }

                                case FunctionMethodTerm fm:
                                {
                                    var (_, methName, typeName, args) = AstBridge.InspectFunctionMethod(fm);

                                    if (methName.Equals("GETNUM", StringComparison.OrdinalIgnoreCase) && args.Count >= 2)
                                    {
                                        string varLabel = (args[0] as VariableTerm)?.Identifier?.Name ?? args[0]?.ToString() ?? "?";
                                        if (args[1] is SingleStrTerm)
                                        {
                                            RecordLocal(SymbolLinkageKind.Getnum, varLabel);
                                        }
                                        else
                                        {
                                            if (args[1] is VariableTerm vtKey &&
                                                string.Equals(vtKey.Identifier?.Name, "RESULTS", StringComparison.OrdinalIgnoreCase) &&
                                                !string.IsNullOrEmpty(varLabel) && varLabel != "?")
                                            {
                                                dynamicGetnumResultsTables.Add(varLabel);
                                            }
                                            RecordLocal(SymbolLinkageKind.DynamicWarning, $"Dynamic GETNUM in ERB/{rel}:{lineNo}: GETNUM({varLabel}, ...) (ensure upstream variable uses translated CSV names).");
                                        }
                                    }
                                    else if (FindCharaMethods.Contains(methName) && args.Count >= 2)
                                    {
                                        string? tbl = TryGetSemanticTable(args[0]);
                                        if (tbl != null && args[1] is SingleStrTerm lit && !string.IsNullOrEmpty(lit.Str))
                                            RecordLocal(SymbolLinkageKind.LogicSync, tbl, lit.Str);
                                    }
                                    else if (typeName is "EqualStrStr" or "NotEqualStrStr" && args.Count == 2)
                                    {
                                        string? leftTbl = TryGetSemanticTable(args[0]);
                                        string? rightTbl = TryGetSemanticTable(args[1]);
                                        if (leftTbl != null && args[1] is SingleStrTerm rLit)
                                            RecordLocal(SymbolLinkageKind.LogicSync, leftTbl, rLit.Str);
                                        if (rightTbl != null && args[0] is SingleStrTerm lLit)
                                            RecordLocal(SymbolLinkageKind.LogicSync, rightTbl, lLit.Str);
                                    }
                                    else if ((methName.Equals("GROUPMATCH", StringComparison.OrdinalIgnoreCase) ||
                                              methName.Equals("MATCH", StringComparison.OrdinalIgnoreCase)) && args.Count >= 2)
                                    {
                                        string? tbl = TryGetSemanticTable(args[0]);
                                        if (tbl != null)
                                        {
                                            for (int k = 1; k < args.Count; k++)
                                            {
                                                if (args[k] is SingleStrTerm lit)
                                                    RecordLocal(SymbolLinkageKind.LogicSync, tbl, lit.Str);
                                            }
                                        }
                                    }
                                    else if (methName.Equals("FINDELEMENT", StringComparison.OrdinalIgnoreCase) && args.Count >= 2)
                                    {
                                        string? tbl = TryGetSemanticTable(args[0]);
                                        if (tbl != null && args[1] is SingleStrTerm lit)
                                            RecordLocal(SymbolLinkageKind.LogicSync, tbl, lit.Str);
                                    }
                                    else if ((methName.Equals("STRFIND", StringComparison.OrdinalIgnoreCase) ||
                                              methName.Equals("STRFINDU", StringComparison.OrdinalIgnoreCase) ||
                                              methName.Equals("SUBSTRING", StringComparison.OrdinalIgnoreCase) ||
                                              methName.Equals("SUBSTRINGU", StringComparison.OrdinalIgnoreCase)) && args.Count >= 1)
                                    {
                                        string? tbl = TryGetSemanticTable(args[0]);
                                        if (tbl != null && tbl != "CHARANAME" && tbl != "CSTR")
                                            RecordLocal(SymbolLinkageKind.DynamicWarning, $"STRFIND/SUBSTRING with *NAME in ERB/{rel}:{lineNo}: verify keyword consistency with translated CSV.");
                                    }
                                    break;
                                }

                                case SuperUserDefinedMethodTerm udm:
                                {
                                    string? callee = udm.Call?.TopLabel?.LabelName;
                                    var uArgs = udm.Argument?.Arguments?.ToList();
                                    if (!string.IsNullOrEmpty(callee) &&
                                        uArgs != null &&
                                        customLookupParams.TryGetValue(callee, out var paramTables))
                                    {
                                        foreach (var (argIdx, tbl) in paramTables)
                                        {
                                            if (argIdx >= 0 && argIdx < uArgs.Count && uArgs[argIdx] is SingleStrTerm lit && !string.IsNullOrEmpty(lit.Str))
                                                RecordLocal(SymbolLinkageKind.LogicSync, tbl, lit.Str);
                                        }
                                    }
                                    break;
                                }
                            }
                        });

                        // 统一处理：{ ... } 多行续行块（Emuera 将 Position 记在闭合 '}' 行）以及常量折叠的 *NAME / ITEMPRICE / GETNUM
                        if (lineNo <= fileLines.Length)
                        {
                            var (startLineNo, _) = AstWalker.ResolveBraceContinuationRange(fileLines, lineNo);

                            for (int ln = startLineNo; ln <= lineNo; ln++)
                            {
                                if (ln != lineNo)
                                {
                                    foreach (var ls in lineSites)
                                        AddSite(rel, ln, ls.Kind, ls.TargetKey, ls.OriginalText, ls.AllowUnquoted);
                                }

                                string codeNoComment = EraLineSpanScanner.StripInlineComment(fileLines[ln - 1]);
                                if (hasItemPrice &&
                                    codeNoComment.Contains("ITEMPRICE:", StringComparison.OrdinalIgnoreCase))
                                {
                                    AddSite(rel, ln, SymbolLinkageKind.Subscript, "ITEMPRICE");
                                }
                                if (codeNoComment.Contains("GETNUM", StringComparison.OrdinalIgnoreCase))
                                {
                                    AddSite(rel, ln, SymbolLinkageKind.Getnum, "*");
                                }
                                if ((codeNoComment.Contains("STRFIND", StringComparison.OrdinalIgnoreCase) ||
                                     codeNoComment.Contains("SUBSTRING", StringComparison.OrdinalIgnoreCase)) &&
                                    NonCharaNameVarRegex.IsMatch(codeNoComment))
                                {
                                    AddSite(rel, ln, SymbolLinkageKind.DynamicWarning, $"STRFIND/SUBSTRING with *NAME in ERB/{rel}:{ln}: verify keyword consistency with translated CSV.");
                                }
                                if (codeNoComment.Contains('"', StringComparison.Ordinal) &&
                                    (codeNoComment.Contains("==", StringComparison.Ordinal) ||
                                     codeNoComment.Contains("!=", StringComparison.Ordinal) ||
                                     codeNoComment.Contains("GROUPMATCH", StringComparison.OrdinalIgnoreCase) ||
                                     codeNoComment.Contains("FINDELEMENT", StringComparison.OrdinalIgnoreCase) ||
                                     codeNoComment.Contains("MATCH", StringComparison.OrdinalIgnoreCase)))
                                {
                                    foreach (Match m in NonCharaNameVarRegex.Matches(codeNoComment))
                                    {
                                        if (EraCsvSchema.NameVarToTable.TryGetValue(m.Groups[1].Value, out string? tblKey))
                                        {
                                            AddSite(rel, ln, SymbolLinkageKind.LogicSync, tblKey, originalText: null);
                                        }
                                    }
                                    foreach (Match m in CharaCsvReturnRegex.Matches(codeNoComment))
                                    {
                                        string tblKey = m.Groups[1].Value.Equals("CSVCSTR", StringComparison.OrdinalIgnoreCase)
                                            ? "CSTR"
                                            : "CHARANAME";
                                        AddSite(rel, ln, SymbolLinkageKind.LogicSync, tblKey, originalText: null);
                                    }
                                }
                            }
                        }
                    }
                }

                cur = cur.NextLine;
            }
        }

        if (dynamicGetnumResultsTables.Count > 0 && resultsLiteralAssigns.Count > 0)
        {
            foreach (var (rRel, rLine, rLit) in resultsLiteralAssigns)
            {
                foreach (string tbl in dynamicGetnumResultsTables)
                    AddSite(rRel, rLine, SymbolLinkageKind.LogicSync, tbl, rLit, allowUnquoted: true);
            }
        }

        // 扫描 .erb 中的 #DIM/#DIMS 声明行以及 .erh 头文件：记录含 ':' 下标或 GETNUM 的行号
        if (Directory.Exists(srcErb))
        {
            foreach (string erbFile in Directory.EnumerateFiles(srcErb, "*.erb", new EnumerationOptions { RecurseSubdirectories = true, MatchCasing = MatchCasing.CaseInsensitive }))
            {
                string rel = Path.GetRelativePath(srcErb, erbFile).Replace('\\', '/').ToLowerInvariant();
                string[] lines = EraTextUtils.ReadGameLines(erbFile);
                for (int i = 0; i < lines.Length; i++)
                {
                    string trimmed = lines[i].Trim();
                    if (!trimmed.StartsWith("#DIM", StringComparison.OrdinalIgnoreCase))
                        continue;
                    string codeNoComment = EraLineSpanScanner.StripInlineComment(trimmed);
                    int ln = i + 1;
                    if (codeNoComment.Contains("GETNUM", StringComparison.OrdinalIgnoreCase))
                        AddSite(rel, ln, SymbolLinkageKind.Getnum, "*");
                    if (codeNoComment.Contains(':'))
                        AddSite(rel, ln, SymbolLinkageKind.Subscript, "*");
                }
            }

            foreach (string erhFile in Directory.EnumerateFiles(srcErb, "*.erh", new EnumerationOptions { RecurseSubdirectories = true, MatchCasing = MatchCasing.CaseInsensitive }))
            {
                string rel = Path.GetRelativePath(srcErb, erhFile).Replace('\\', '/').ToLowerInvariant();
                string[] lines = EraTextUtils.ReadGameLines(erhFile);
                for (int i = 0; i < lines.Length; i++)
                {
                    string trimmed = lines[i].Trim();
                    if (string.IsNullOrEmpty(trimmed) || trimmed.StartsWith(';'))
                        continue;
                    int ln = i + 1;
                    if (trimmed.Contains("GETNUM", StringComparison.OrdinalIgnoreCase))
                        AddSite(rel, ln, SymbolLinkageKind.Getnum, "*");
                    if (trimmed.Contains(':'))
                        AddSite(rel, ln, SymbolLinkageKind.Subscript, "*");
                }
            }
        }

        return sites;
    }

    internal static void BuildPlansFromSites(
        IReadOnlyList<SymbolLinkageSite> sites,
        Dictionary<string, Dictionary<string, string>> tableToOrigToTrans,
        Dictionary<(string RelFile, int LineNo), LineRewritePlan> plans,
        List<string> warnings)
    {
        var warningSet = new HashSet<string>(warnings, StringComparer.Ordinal);

        LineRewritePlan GetOrCreatePlan(string rel, int lineNo)
        {
            var key = (rel, lineNo);
            if (!plans.TryGetValue(key, out var plan))
            {
                plan = new LineRewritePlan();
                plans[key] = plan;
            }
            return plan;
        }

        void TryAddSync(LineRewritePlan plan, string tableKey, string original, bool allowUnquotedAssign)
        {
            if (string.IsNullOrEmpty(original))
                return;

            Dictionary<string, string>? map = null;
            string effectiveKey = tableKey;
            if (tableToOrigToTrans.TryGetValue(tableKey, out var directMap) && directMap.ContainsKey(original))
            {
                map = directMap;
            }
            else if (tableKey == "CHARANAME" && tableToOrigToTrans.TryGetValue("CSTR", out var cstrMap) && cstrMap.ContainsKey(original))
            {
                map = cstrMap;
                effectiveKey = "CSTR";
            }
            else if (tableKey == "CSTR" && tableToOrigToTrans.TryGetValue("CHARANAME", out var charaMap) && charaMap.ContainsKey(original))
            {
                map = charaMap;
                effectiveKey = "CHARANAME";
            }

            if (map != null &&
                map.TryGetValue(original, out string? trans) &&
                !string.IsNullOrEmpty(trans) &&
                !string.Equals(original, trans, StringComparison.Ordinal))
            {
                if (!plan.SyncReplacements.Any(x => x.TableKey == effectiveKey && x.Original == original && x.AllowUnquotedAssign == allowUnquotedAssign))
                    plan.SyncReplacements.Add((effectiveKey, original, trans, allowUnquotedAssign));
            }
        }

        foreach (var site in sites)
        {
            switch (site.Kind)
            {
                case SymbolLinkageKind.Subscript:
                {
                    var plan = GetOrCreatePlan(site.RelFile, site.LineNo);
                    plan.SubscriptVars.Add(site.TargetKey);
                    break;
                }
                case SymbolLinkageKind.Getnum:
                {
                    GetOrCreatePlan(site.RelFile, site.LineNo);
                    break;
                }
                case SymbolLinkageKind.LogicSync:
                {
                    var plan = GetOrCreatePlan(site.RelFile, site.LineNo);
                    if (!string.IsNullOrEmpty(site.OriginalText))
                    {
                        TryAddSync(plan, site.TargetKey, site.OriginalText, site.AllowUnquotedAssign);
                    }
                    else if (tableToOrigToTrans.TryGetValue(site.TargetKey, out var tblMap))
                    {
                        foreach (var (orig, _) in tblMap)
                            TryAddSync(plan, site.TargetKey, orig, site.AllowUnquotedAssign);
                    }
                    break;
                }
                case SymbolLinkageKind.DynamicWarning:
                {
                    if (warningSet.Add(site.TargetKey))
                        warnings.Add(site.TargetKey);
                    break;
                }
            }
        }
    }

    private static string? TryGetSemanticTable(AExpression? expr)
    {
        if (expr is VariableTerm vt)
        {
            string? name = vt.Identifier?.Name;
            if (string.IsNullOrEmpty(name))
                return null;
            return EraCsvSchema.NameVarToTable.TryGetValue(name, out string? tbl) ? tbl : null;
        }
        if (expr is FunctionMethodTerm fm)
        {
            var (_, methName, _, _) = AstBridge.InspectFunctionMethod(fm);
            if (CharaCsvReturnMethods.Contains(methName))
                return "CHARANAME";
            if (methName.Equals("CSVCSTR", StringComparison.OrdinalIgnoreCase))
                return "CSTR";
        }
        return null;
    }

    private static Dictionary<string, Dictionary<int, string>> DiscoverCustomLookupParams(
        IReadOnlyList<FunctionLabelLine> allLabels)
    {
        // 1) Identify DataTables that store CHARANAME / CSTR columns (e.g. キャラＤＢ "識別名" <- CSTR:99 / NAME)
        var dtCharaTables = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        void InspectDtWrite(string methOrCmd, IReadOnlyList<AExpression?> args)
        {
            if (args.Count < 3 || args[0] is not SingleStrTerm dtNameTerm)
                return;
            string dtName = dtNameTerm.Str;
            if (string.IsNullOrEmpty(dtName))
                return;

            if (methOrCmd.Equals("DT_CELL_SET", StringComparison.OrdinalIgnoreCase) && args.Count >= 4)
            {
                string? tbl = FindCharaOrCstrSource(args[3]);
                if (tbl != null)
                    dtCharaTables.TryAdd(dtName, tbl);
            }
            else if (methOrCmd is "DT_ROW_ADD" or "DT_ROW_SET")
            {
                for (int i = 1; i + 1 < args.Count; i += 2)
                {
                    string? tbl = FindCharaOrCstrSource(args[i + 1]);
                    if (tbl != null)
                    {
                        dtCharaTables.TryAdd(dtName, tbl);
                        break;
                    }
                }
            }
        }

        foreach (var label in allLabels)
        {
            LogicalLine? cur = label.NextLine;
            while (cur != null && cur is not FunctionLabelLine)
            {
                if (cur is InstructionLine instr)
                {

                    AstWalker.WalkInstructionExpressions(instr, e =>
                    {
                        if (e is FunctionMethodTerm fm)
                        {
                            var (_, mName, _, mArgs) = AstBridge.InspectFunctionMethod(fm);
                            if (mName is "DT_ROW_ADD" or "DT_CELL_SET" or "DT_ROW_SET")
                                InspectDtWrite(mName, mArgs);
                        }
                    });
                }
                cur = cur.NextLine;
            }
        }

        // 2) Per-function param taint tracking -> sinks (DT_SELECT on dtCharaTables, FINDCHARA, *NAME/CSTR comparison)
        var result = new Dictionary<string, Dictionary<int, string>>(StringComparer.OrdinalIgnoreCase);
        var callEdges = new List<(string Caller, string ParamKey, string Callee, int CalleeArgIdx)>();

        foreach (var label in allLabels)
        {
            string fn = label.LabelName;
            var formalVars = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            if (label.Arg != null)
            {
                for (int i = 0; i < label.Arg.Length; i++)
                {
                    string? pName = label.Arg[i]?.Identifier?.Name;
                    if (string.IsNullOrEmpty(pName))
                        continue;
                    if (pName.Equals("ARGS", StringComparison.OrdinalIgnoreCase))
                    {
                        if (label.Arg[i] is FixedVariableTerm fvtArg)
                        {
                            formalVars[$"ARGS:{fvtArg.Index1}"] = i;
                        }
                        else
                        {
                            var argsIdx = AstBridge.InspectVariableArgs(label.Arg[i]!);
                            if (argsIdx.FirstOrDefault() is SingleLongTerm sl)
                                formalVars[$"ARGS:{sl.Int}"] = i;
                        }
                    }
                    else if (!pName.Equals("ARG", StringComparison.OrdinalIgnoreCase))
                    {
                        formalVars[pName] = i;
                    }
                }
            }

            if (label.Arg == null || label.Arg.Length == 0)
            {
                for (int i = 0; i < 16; i++)
                    formalVars.TryAdd($"ARGS:{i}", i);
            }

            if (formalVars.Count == 0)
                continue;

            // Track local variable aliases: localVar -> set of formal param indices
            var varToParams = new Dictionary<string, HashSet<int>>(StringComparer.OrdinalIgnoreCase);
            foreach (var (pk, idx) in formalVars)
                varToParams[pk] = [idx];

            void CollectReferencedParams(AExpression? expr, HashSet<int> outParams)
            {
                if (expr == null)
                    return;
                AstWalker.WalkExpression(expr, sub =>
                {
                    if (sub is VariableTerm vt)
                    {
                        string? vn = vt.Identifier?.Name;
                        if (string.IsNullOrEmpty(vn))
                            return;
                        if (vn.Equals("ARGS", StringComparison.OrdinalIgnoreCase))
                        {
                            long? argIdxVal = vt is FixedVariableTerm fvt
                                ? fvt.Index1
                                : AstBridge.InspectVariableArgs(vt).FirstOrDefault() is SingleLongTerm sl ? sl.Int : null;
                            if (argIdxVal.HasValue &&
                                varToParams.TryGetValue($"ARGS:{argIdxVal.Value}", out var ps))
                            {
                                foreach (int p in ps) outParams.Add(p);
                            }
                        }
                        else if (varToParams.TryGetValue(vn, out var ps))
                        {
                            foreach (int p in ps) outParams.Add(p);
                        }
                    }
                });
            }

            void MarkParamsAsTable(HashSet<int> ps, string tbl)
            {
                if (ps.Count == 0)
                    return;
                if (!result.TryGetValue(fn, out var map))
                {
                    map = new Dictionary<int, string>();
                    result[fn] = map;
                }
                foreach (int p in ps)
                    map.TryAdd(p, tbl);
            }

            // Two quick passes inside the function so local assignments before sinks are resolved
            for (int pass = 0; pass < 2; pass++)
            {
                LogicalLine? cur = label.NextLine;
                while (cur != null && cur is not FunctionLabelLine)
                {
                    if (cur is InstructionLine instr)
                    {
                        if (instr.Argument is SpSetArgument setArg && setArg.VariableDest != null)
                        {
                            string? destName = setArg.VariableDest.Identifier?.Name;
                            if (!string.IsNullOrEmpty(destName) && !formalVars.ContainsKey(destName))
                            {
                                var rhsParams = new HashSet<int>();
                                CollectReferencedParams(setArg.Term, rhsParams);
                                if (rhsParams.Count > 0)
                                {
                                    if (!varToParams.TryGetValue(destName, out var existing))
                                    {
                                        existing = [];
                                        varToParams[destName] = existing;
                                    }
                                    foreach (int p in rhsParams) existing.Add(p);
                                }
                            }
                        }

                        if (pass == 1)
                        {
                            if (instr.Argument is SpCallArgment callArg)
                            {
                                string? callee = callArg.CallFunc?.TopLabel?.LabelName
                                    ?? (callArg.FuncnameTerm is SingleStrTerm s ? s.Str : null);
                                var cArgs = callArg.UDFArgument?.Arguments ?? (IReadOnlyList<AExpression>?)callArg.RowArgs;
                                if (!string.IsNullOrEmpty(callee) && cArgs != null)
                                {
                                    for (int i = 0; i < cArgs.Count; i++)
                                    {
                                        var ps = new HashSet<int>();
                                        CollectReferencedParams(cArgs[i], ps);
                                        foreach (int p in ps)
                                            callEdges.Add((fn, p.ToString(), callee, i));
                                    }
                                }
                            }

                            AstWalker.WalkInstructionExpressions(instr, e =>
                            {
                                if (e is FunctionMethodTerm fm)
                                {
                                    var (_, mName, tName, mArgs) = AstBridge.InspectFunctionMethod(fm);
                                    if (mName.Equals("DT_SELECT", StringComparison.OrdinalIgnoreCase) &&
                                        mArgs.Count >= 2 &&
                                        mArgs[0] is SingleStrTerm dtTerm &&
                                        dtCharaTables.TryGetValue(dtTerm.Str, out string? dtTbl))
                                    {
                                        var ps = new HashSet<int>();
                                        CollectReferencedParams(mArgs[1], ps);
                                        MarkParamsAsTable(ps, dtTbl);
                                    }
                                    else if (FindCharaMethods.Contains(mName) && mArgs.Count >= 2)
                                    {
                                        string? tbl = TryGetSemanticTable(mArgs[0]);
                                        if (tbl != null)
                                        {
                                            var ps = new HashSet<int>();
                                            CollectReferencedParams(mArgs[1], ps);
                                            MarkParamsAsTable(ps, tbl);
                                        }
                                    }
                                    else if (tName is "EqualStrStr" or "NotEqualStrStr" && mArgs.Count == 2)
                                    {
                                        string? lTbl = TryGetSemanticTable(mArgs[0]);
                                        string? rTbl = TryGetSemanticTable(mArgs[1]);
                                        if (lTbl != null)
                                        {
                                            var ps = new HashSet<int>();
                                            CollectReferencedParams(mArgs[1], ps);
                                            MarkParamsAsTable(ps, lTbl);
                                        }
                                        if (rTbl != null)
                                        {
                                            var ps = new HashSet<int>();
                                            CollectReferencedParams(mArgs[0], ps);
                                            MarkParamsAsTable(ps, rTbl);
                                        }
                                    }
                                }
                                else if (e is SuperUserDefinedMethodTerm udm)
                                {
                                    string? callee = udm.Call?.TopLabel?.LabelName;
                                    var uArgs = udm.Argument?.Arguments?.ToList();
                                    if (!string.IsNullOrEmpty(callee) && uArgs != null)
                                    {
                                        for (int i = 0; i < uArgs.Count; i++)
                                        {
                                            var ps = new HashSet<int>();
                                            CollectReferencedParams(uArgs[i], ps);
                                            foreach (int p in ps)
                                                callEdges.Add((fn, p.ToString(), callee, i));
                                        }
                                    }
                                }
                            });
                        }
                    }
                    cur = cur.NextLine;
                }
            }
        }

        // Propagate 2 hops across wrapper functions
        for (int hop = 0; hop < 4; hop++)
        {
            foreach (var (caller, paramIdxStr, callee, calleeArgIdx) in callEdges)
            {
                if (result.TryGetValue(callee, out var calleeMap) &&
                    calleeMap.TryGetValue(calleeArgIdx, out string? tbl) &&
                    int.TryParse(paramIdxStr, out int pIdx))
                {
                    if (!result.TryGetValue(caller, out var callerMap))
                    {
                        callerMap = new Dictionary<int, string>();
                        result[caller] = callerMap;
                    }
                    callerMap.TryAdd(pIdx, tbl);
                }
            }
        }

        return result;
    }

    private static string? FindCharaOrCstrSource(AExpression? expr)
    {
        if (expr == null)
            return null;
        string? found = null;
        AstWalker.WalkExpression(expr, sub =>
        {
            if (found != null)
                return;
            if (sub is VariableTerm vt)
            {
                string? vn = vt.Identifier?.Name;
                if (!string.IsNullOrEmpty(vn) &&
                    EraCsvSchema.NameVarToTable.TryGetValue(vn, out string? tbl) &&
                    tbl is "CHARANAME" or "CSTR")
                {
                    found = tbl;
                }
            }
            else if (sub is SuperUserDefinedMethodTerm udm)
            {
                string? fn = udm.Call?.TopLabel?.LabelName;
                if (fn != null && (fn.Equals("ANAME", StringComparison.OrdinalIgnoreCase) ||
                                   fn.Equals("SNAME", StringComparison.OrdinalIgnoreCase)))
                {
                    found = "CHARANAME";
                }
            }
            else if (sub is FunctionMethodTerm fm)
            {
                var (_, mName, _, _) = AstBridge.InspectFunctionMethod(fm);
                if (CharaCsvReturnMethods.Contains(mName))
                    found = "CHARANAME";
                else if (mName.Equals("CSVCSTR", StringComparison.OrdinalIgnoreCase))
                    found = "CSTR";
            }
        });
        return found;
    }

    private static string? TryExtractSingleLiteralStrForm(StrFormTerm sf)
    {
        if (sf.StrForm == null)
            return null;
        var (strs, terms) = AstBridge.InspectStrForm(sf.StrForm);
        var strList = strs.ToList();
        if (!terms.Any() && strList.Count == 1)
            return strList[0];
        return null;
    }
}
