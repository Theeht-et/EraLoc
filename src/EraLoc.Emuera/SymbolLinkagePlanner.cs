using System.Text.RegularExpressions;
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
/// AST 驱动的符号联动计划收集器：遍历 EmueraAnalyzer 产出的真实 AST，
/// 产出按 (RelFile, LineNo) 索引的 LineRewritePlan（下标下沉目标、逻辑比对与赋值同步项、动态 GETNUM 告警）。
/// </summary>
internal static class SymbolLinkagePlanner
{
    private static readonly Regex NonCharaNameVarRegex = new(
        $@"\b({string.Join('|', EraCsvSchema.NameVarToTable
            .Where(kv => kv.Value is not ("CHARANAME" or "CSTR"))
            .Select(kv => Regex.Escape(kv.Key))
            .OrderByDescending(k => k.Length))})\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public static (bool AstInspected, Dictionary<(string RelFile, int LineNo), LineRewritePlan> Plans) CollectAstLinePlans(
        string srcGameDir,
        string srcErb,
        Dictionary<string, Dictionary<string, int>> allVars,
        Dictionary<string, Dictionary<string, string>> tableToOrigToTrans,
        List<string> warnings)
    {
        var plans = new Dictionary<(string RelFile, int LineNo), LineRewritePlan>();
        var warningSet = new HashSet<string>(warnings, StringComparer.Ordinal);
        var resolvedFileCache = new Dictionary<string, (string FullPath, string RelPath, string[] Lines)>(StringComparer.OrdinalIgnoreCase);
        bool inspected = false;

        void AddWarningUnique(string w)
        {
            if (warningSet.Add(w))
                warnings.Add(w);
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

        void TryAddSync(LineRewritePlan plan, string tableKey, string original, bool allowUnquotedAssign = false)
        {
            if (string.IsNullOrEmpty(original))
                return;
            if (tableToOrigToTrans.TryGetValue(tableKey, out var map) &&
                map.TryGetValue(original, out string? trans) &&
                !string.IsNullOrEmpty(trans) &&
                !string.Equals(original, trans, StringComparison.Ordinal))
            {
                plan.SyncReplacements.Add((tableKey, original, trans, allowUnquotedAssign));
            }
        }

        string? TryGetSemanticTable(AExpression? expr)
        {
            if (expr is not VariableTerm vt)
                return null;
            string? name = vt.Identifier?.Name;
            if (string.IsNullOrEmpty(name))
                return null;
            return EraCsvSchema.NameVarToTable.TryGetValue(name, out string? tbl) ? tbl : null;
        }

        void InspectExprNode(AExpression expr, string rel, int lineNo, LineRewritePlan plan)
        {
            switch (expr)
            {
                case VariableTerm vt:
                {
                    var varArgs = AstBridge.InspectVariableArgs(vt);
                    string? varName = vt.Identifier?.Name;
                    if (!string.IsNullOrEmpty(varName) && allVars.ContainsKey(varName))
                    {
                        if (vt is FixedVariableTerm || varArgs.Any(a => a is SingleLongTerm || a is VariableStrArgTerm || a is SingleStrTerm))
                            plan.SubscriptVars.Add(varName);
                    }
                    break;
                }

                case FunctionMethodTerm fm:
                {
                    var (_, methName, typeName, args) = AstBridge.InspectFunctionMethod(fm);

                    if (methName.Equals("GETNUM", StringComparison.OrdinalIgnoreCase) && args.Count >= 2)
                    {
                        if (args[1] is not SingleStrTerm)
                        {
                            string varLabel = (args[0] as VariableTerm)?.Identifier?.Name ?? args[0]?.ToString() ?? "?";
                            AddWarningUnique($"Dynamic GETNUM in ERB/{rel}:{lineNo}: GETNUM({varLabel}, ...) (ensure upstream variable uses translated CSV names).");
                        }
                    }
                    else if (typeName is "EqualStrStr" or "NotEqualStrStr" && args.Count == 2)
                    {
                        string? leftTbl = TryGetSemanticTable(args[0]);
                        string? rightTbl = TryGetSemanticTable(args[1]);
                        if (leftTbl != null && args[1] is SingleStrTerm rLit)
                            TryAddSync(plan, leftTbl, rLit.Str);
                        if (rightTbl != null && args[0] is SingleStrTerm lLit)
                            TryAddSync(plan, rightTbl, lLit.Str);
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
                                    TryAddSync(plan, tbl, lit.Str);
                            }
                        }
                    }
                    else if (methName.Equals("FINDELEMENT", StringComparison.OrdinalIgnoreCase) && args.Count >= 2)
                    {
                        string? tbl = TryGetSemanticTable(args[0]);
                        if (tbl != null && args[1] is SingleStrTerm lit)
                            TryAddSync(plan, tbl, lit.Str);
                    }
                    else if ((methName.Equals("STRFIND", StringComparison.OrdinalIgnoreCase) ||
                              methName.Equals("STRFINDU", StringComparison.OrdinalIgnoreCase) ||
                              methName.Equals("SUBSTRING", StringComparison.OrdinalIgnoreCase) ||
                              methName.Equals("SUBSTRINGU", StringComparison.OrdinalIgnoreCase)) && args.Count >= 1)
                    {
                        string? tbl = TryGetSemanticTable(args[0]);
                        if (tbl != null && tbl != "CHARANAME" && tbl != "CSTR")
                        {
                            AddWarningUnique($"STRFIND/SUBSTRING with *NAME in ERB/{rel}:{lineNo}: verify keyword consistency with translated CSV.");
                        }
                    }
                    break;
                }
            }
        }

        EmueraAnalyzer.AnalyzeAndInspect(srcGameDir, (_, _, labelDic, _) =>
        {
            if (labelDic == null)
                return;

            var allLabels = labelDic.GetAllLabels(false);
            if (allLabels.Count == 0)
                return;

            inspected = true;

            bool hasItemPrice = allVars.ContainsKey("ITEMPRICE");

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
                            var plan = GetOrCreatePlan(rel, lineNo);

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
                                                TryAddSync(plan, activeTbl, ls.Str);
                                            if (ce?.RightTerm is SingleStrTerm rs)
                                                TryAddSync(plan, activeTbl, rs.Str);
                                        }
                                    }
                                    break;
                                }
                            }

                            if (instr.Argument is SpSetArgument setArg && setArg.VariableDest != null)
                            {
                                string? destTbl = TryGetSemanticTable(setArg.VariableDest);
                                if (destTbl is "CHARANAME" or "CSTR" && setArg.Term is SingleStrTerm setLit)
                                {
                                    TryAddSync(plan, destTbl, setLit.Str, allowUnquotedAssign: true);
                                }
                            }
                            AstWalker.WalkInstructionExpressions(instr, e => InspectExprNode(e, rel, lineNo, plan));

                            // 统一处理：{ ... } 多行续行块（Emuera 将 Position 记在闭合 '}' 行）以及常量折叠的 *NAME / ITEMPRICE
                            if (lineNo <= fileLines.Length)
                            {
                                var (startLineNo, _) = AstWalker.ResolveBraceContinuationRange(fileLines, lineNo);

                                for (int ln = startLineNo; ln <= lineNo; ln++)
                                {
                                    var targetPlan = ln == lineNo ? plan : GetOrCreatePlan(rel, ln);
                                    if (ln != lineNo)
                                    {
                                        foreach (var sv in plan.SubscriptVars)
                                            targetPlan.SubscriptVars.Add(sv);
                                        foreach (var sr in plan.SyncReplacements)
                                        {
                                            if (!targetPlan.SyncReplacements.Any(x => x.TableKey == sr.TableKey && x.Original == sr.Original && x.AllowUnquotedAssign == sr.AllowUnquotedAssign))
                                                targetPlan.SyncReplacements.Add(sr);
                                        }
                                    }

                                    string codeNoComment = EraLineSpanScanner.StripInlineComment(fileLines[ln - 1]);
                                    if (hasItemPrice &&
                                        codeNoComment.Contains("ITEMPRICE:", StringComparison.OrdinalIgnoreCase))
                                    {
                                        targetPlan.SubscriptVars.Add("ITEMPRICE");
                                    }
                                    if ((codeNoComment.Contains("STRFIND", StringComparison.OrdinalIgnoreCase) ||
                                         codeNoComment.Contains("SUBSTRING", StringComparison.OrdinalIgnoreCase)) &&
                                        NonCharaNameVarRegex.IsMatch(codeNoComment))
                                    {
                                        AddWarningUnique($"STRFIND/SUBSTRING with *NAME in ERB/{rel}:{ln}: verify keyword consistency with translated CSV.");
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
                                            if (EraCsvSchema.NameVarToTable.TryGetValue(m.Groups[1].Value, out string? tblKey) &&
                                                tableToOrigToTrans.TryGetValue(tblKey, out var tblMap))
                                            {
                                                foreach (var (orig, trans) in tblMap)
                                                {
                                                    if (codeNoComment.Contains(orig, StringComparison.Ordinal) &&
                                                        codeNoComment.Contains($"\"{orig}\"", StringComparison.Ordinal) &&
                                                        !targetPlan.SyncReplacements.Any(x => x.TableKey == tblKey && x.Original == orig))
                                                    {
                                                        targetPlan.SyncReplacements.Add((tblKey, orig, trans, false));
                                                    }
                                                }
                                            }
                                        }
                                    }
                                }
                            }
                        }
                    }
                    cur = cur.NextLine;
                }
            }
        });

        return (inspected, plans);
    }
}
