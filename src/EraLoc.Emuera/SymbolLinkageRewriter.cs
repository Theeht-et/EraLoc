using System.Text;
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

internal sealed record SymbolLinkageStats(
    int PatchedFiles,
    int LoweredCharaRows,
    int LoweredErbSubscripts,
    int LoweredGetnumCalls,
    int SyncedLogicComparisons
);

/// <summary>
/// Phase B AST 驱动确定性符号联动器（零 .als 模式）：
/// 1. 对比原版与译后 CSV / ERD / Chara，按表作用域构建「原名 ↔ 编号 ↔ 译名」映射；
/// 2. 借助 Emuera.Core 原生解析器（EmueraAnalyzer）遍历真实 AST：
///    - 识别受 CSV/ERD 索引的 VariableTerm，精准下沉符号下标为数字编号；
///    - 识别未折叠的动态 GETNUM 节点并告警（零回溯误报），折叠字面量 GETNUM 为数字常量；
///    - 基于 FunctionCode.SELECTCASE/CASE 栈与 BinaryTerm/FunctionMethodTerm/SpSetArgument，
///      按对应表作用域同步 *NAME / CSTR / NAME / CALLNAME 逻辑比对与赋值字面量；
/// 3. 将 Chara/*.csv 属性列下标下沉为数字编号。
/// </summary>
internal static partial class SymbolLinkageRewriter
{
    private static readonly Dictionary<string, string[]> CsvToVarNames = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Abl"] = ["ABL"],
        ["Exp"] = ["EXP"],
        ["Talent"] = ["TALENT"],
        ["Palam"] = ["PALAM", "UP", "DOWN", "JUEL", "GOTJUEL", "CUP", "CDOWN"],
        ["Train"] = ["TRAINNAME"],
        ["Mark"] = ["MARK"],
        ["Item"] = ["ITEM", "ITEMSALES", "ITEMPRICE"],
        ["Base"] = ["BASE", "MAXBASE", "DOWNBASE", "LOSEBASE"],
        ["Source"] = ["SOURCE"],
        ["Ex"] = ["EX", "NOWEX"],
        ["Equip"] = ["EQUIP"],
        ["Tequip"] = ["TEQUIP"],
        ["Flag"] = ["FLAG"],
        ["Tflag"] = ["TFLAG"],
        ["Cflag"] = ["CFLAG"],
        ["Tcvar"] = ["TCVAR"],
        ["Cstr"] = ["CSTR"],
        ["Stain"] = ["STAIN"],
        ["Cdflag1"] = ["CDFLAG1"],
        ["Cdflag2"] = ["CDFLAG2"]
    };

    private static readonly Dictionary<string, string> NameVarToTable = new(StringComparer.OrdinalIgnoreCase)
    {
        ["ABLNAME"] = "Abl",
        ["TALENTNAME"] = "Talent",
        ["ITEMNAME"] = "Item",
        ["EXPNAME"] = "Exp",
        ["TRAINNAME"] = "Train",
        ["BASENAME"] = "Base",
        ["PALAMNAME"] = "Palam",
        ["MARKNAME"] = "Mark",
        ["EXNAME"] = "Ex",
        ["SOURCENAME"] = "Source",
        ["EQUIPNAME"] = "Equip",
        ["TEQUIPNAME"] = "Tequip",
        ["FLAGNAME"] = "Flag",
        ["TFLAGNAME"] = "Tflag",
        ["CFLAGNAME"] = "Cflag",
        ["TCVARNAME"] = "Tcvar",
        ["CSTRNAME"] = "Cstr",
        ["STAINNAME"] = "Stain",
        ["NAME"] = "CHARANAME",
        ["CALLNAME"] = "CHARANAME",
        ["NICKNAME"] = "CHARANAME",
        ["MASTERNAME"] = "CHARANAME",
        ["CSTR"] = "CSTR"
    };

    private static readonly Dictionary<string, string> CharaPrefixToVar = new(StringComparer.Ordinal)
    {
        ["基礎"] = "BASE",
        ["BASE"] = "BASE",
        ["能力"] = "ABL",
        ["ABL"] = "ABL",
        ["素質"] = "TALENT",
        ["TALENT"] = "TALENT",
        ["経験"] = "EXP",
        ["EXP"] = "EXP",
        ["珠"] = "JUEL",
        ["JUEL"] = "JUEL",
        ["装着物"] = "EQUIP",
        ["EQUIP"] = "EQUIP",
        ["刻印"] = "MARK",
        ["MARK"] = "MARK",
        ["フラグ"] = "CFLAG",
        ["CFLAG"] = "CFLAG",
        ["CSTR"] = "CSTR"
    };

    private sealed class LineRewritePlan
    {
        public HashSet<string> SubscriptVars { get; } = new(StringComparer.OrdinalIgnoreCase);
        public List<(string TableKey, string Original, string Translation, bool AllowUnquotedAssign)> SyncReplacements { get; } = [];
    }

    [GeneratedRegex(@"^\s*(?:#DIM|#DIMS)\s+(?:CONST\s+)?([A-Za-z0-9_\u3040-\u30ff\u4e00-\u9fff]+)", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex ErhDimRegex();

    public static SymbolLinkageStats Apply(string srcGameDir, string outDir, List<string> warnings)
    {
        string srcCsv = EraTextUtils.ResolveSubDir(srcGameDir, "CSV");
        string outCsv = EraTextUtils.ResolveSubDir(outDir, "CSV");
        string srcErb = EraTextUtils.ResolveSubDir(srcGameDir, "ERB");
        string outErb = EraTextUtils.ResolveSubDir(outDir, "ERB");

        var varToIndex = new Dictionary<string, Dictionary<string, int>>(StringComparer.OrdinalIgnoreCase);
        var tableToOrigToTrans = new Dictionary<string, Dictionary<string, string>>(StringComparer.OrdinalIgnoreCase);
        var erdToIndex = new Dictionary<string, Dictionary<string, int>>(StringComparer.OrdinalIgnoreCase);

        if (Directory.Exists(srcCsv) && Directory.Exists(outCsv))
        {
            BuildSystemCsvMaps(srcCsv, outCsv, varToIndex, tableToOrigToTrans, warnings);
            BuildCharaMaps(srcCsv, outCsv, tableToOrigToTrans);
        }

        if (Directory.Exists(srcErb) && Directory.Exists(outErb))
        {
            BuildErdMaps(srcErb, outErb, erdToIndex, tableToOrigToTrans, warnings);
        }

        var utf8Bom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: true);
        var patchedSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        int loweredChara = 0;
        int loweredSubscripts = 0;
        int loweredGetnum = 0;
        int syncedComparisons = 0;

        if (Directory.Exists(outCsv))
        {
            loweredChara = LowerCharaFiles(outCsv, varToIndex, utf8Bom, patchedSet);
        }

        if (Directory.Exists(outErb))
        {
            var allVars = new Dictionary<string, Dictionary<string, int>>(varToIndex, StringComparer.OrdinalIgnoreCase);
            foreach (var (k, v) in erdToIndex)
            {
                allVars.TryAdd(k, v);
            }

            if (allVars.Count > 0 || tableToOrigToTrans.Count > 0)
            {
                var (astInspected, linePlans) = CollectAstLinePlans(
                    srcGameDir, srcErb, allVars, tableToOrigToTrans, warnings);

                (loweredSubscripts, loweredGetnum, syncedComparisons) = RewriteErbAndErhFiles(
                    outErb, allVars, erdToIndex.Keys, astInspected, linePlans, utf8Bom, patchedSet);
            }
        }

        return new SymbolLinkageStats(
            PatchedFiles: patchedSet.Count,
            LoweredCharaRows: loweredChara,
            LoweredErbSubscripts: loweredSubscripts,
            LoweredGetnumCalls: loweredGetnum,
            SyncedLogicComparisons: syncedComparisons);
    }

    private static (bool AstInspected, Dictionary<(string RelFile, int LineNo), LineRewritePlan> Plans) CollectAstLinePlans(
        string srcGameDir,
        string srcErb,
        Dictionary<string, Dictionary<string, int>> allVars,
        Dictionary<string, Dictionary<string, string>> tableToOrigToTrans,
        List<string> warnings)
    {
        var plans = new Dictionary<(string RelFile, int LineNo), LineRewritePlan>();
        bool inspected = false;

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

            string fullPath = Path.Combine(srcErb, trimmed);
            if (!File.Exists(fullPath))
                fullPath = EraTextUtils.ResolveCaseInsensitivePath(srcErb, trimmed);
            return fullPath;
        }

        string GetRelErbPath(ScriptPosition? pos)
        {
            string full = ResolveErbFullPath(pos);
            if (string.IsNullOrEmpty(full))
                return string.Empty;
            return Path.GetRelativePath(srcErb, full).Replace('\\', '/').ToLowerInvariant();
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
            return NameVarToTable.TryGetValue(name, out string? tbl) ? tbl : null;
        }

        void InspectExpr(AExpression? expr, string rel, int lineNo, LineRewritePlan plan)
        {
            if (expr == null)
                return;

            switch (expr)
            {
                case VariableTerm vt:
                {
                    var varArgs = AstBridge.InspectVariableArgs(vt);
                    foreach (var a in varArgs)
                        InspectExpr(a, rel, lineNo, plan);

                    string? varName = vt.Identifier?.Name;
                    if (!string.IsNullOrEmpty(varName) && allVars.ContainsKey(varName))
                    {
                        if (vt is FixedVariableTerm || varArgs.Any(a => a is SingleLongTerm || a is VariableStrArgTerm || a is SingleStrTerm))
                            plan.SubscriptVars.Add(varName);
                    }
                    break;
                }

                case StrFormTerm sf:
                {
                    var (_, terms) = AstBridge.InspectStrForm(sf.StrForm);
                    foreach (var t in terms)
                        InspectExpr(t, rel, lineNo, plan);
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
                            warnings.Add($"Dynamic GETNUM in ERB/{rel}:{lineNo}: GETNUM({varLabel}, ...) (ensure upstream variable uses translated CSV names).");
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
                            warnings.Add($"STRFIND/SUBSTRING with *NAME in ERB/{rel}:{lineNo}: verify keyword consistency with translated CSV.");
                        }
                    }

                    foreach (var a in args)
                        InspectExpr(a, rel, lineNo, plan);
                    break;
                }

                case SuperUserDefinedMethodTerm udm:
                {
                    var uArgs = udm.Argument?.Arguments;
                    if (uArgs != null)
                    {
                        foreach (var a in uArgs)
                            InspectExpr(a, rel, lineNo, plan);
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

            foreach (var label in allLabels)
            {
                var selectTableStack = new Stack<string?>();
                LogicalLine? cur = label.NextLine;
                while (cur != null && cur is not FunctionLabelLine)
                {
                    if (cur is InstructionLine instr && instr.Position != null)
                    {
                        string rel = GetRelErbPath(instr.Position);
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

                            if (instr.Argument is SpSetArgument setArg)
                            {
                                if (setArg.VariableDest != null)
                                {
                                    InspectExpr(setArg.VariableDest, rel, lineNo, plan);
                                    string? destTbl = TryGetSemanticTable(setArg.VariableDest);
                                    if (destTbl is "CHARANAME" or "CSTR" && setArg.Term is SingleStrTerm setLit)
                                    {
                                        TryAddSync(plan, destTbl, setLit.Str, allowUnquotedAssign: true);
                                    }
                                }
                                InspectExpr(setArg.Term, rel, lineNo, plan);
                            }
                            else if (instr.Argument is SpSetArrayArgument setArr)
                            {
                                if (setArr.VariableDest != null)
                                    InspectExpr(setArr.VariableDest, rel, lineNo, plan);
                                if (setArr.TermList != null)
                                {
                                    foreach (var t in setArr.TermList)
                                        InspectExpr(t, rel, lineNo, plan);
                                }
                            }
                            else
                            {
                                foreach (var expr in AstDataflowAnalyzer.EnumerateArgumentExpressions(instr.Argument))
                                    InspectExpr(expr, rel, lineNo, plan);
                            }

                            // 统一处理：{ ... } 多行续行块（Emuera 将 Position 记在闭合 '}' 行）以及常量折叠的 *NAME / ITEMPRICE
                            string fullPath = ResolveErbFullPath(instr.Position);
                            if (!string.IsNullOrEmpty(fullPath) && File.Exists(fullPath))
                            {
                                string[] fileLines = EraTextUtils.ReadGameLines(fullPath);
                                if (lineNo >= 1 && lineNo <= fileLines.Length)
                                {
                                    int startLineNo = lineNo;
                                    if (EraLineSpanScanner.StripInlineComment(fileLines[lineNo - 1]).Trim() == "}")
                                    {
                                        for (int back = lineNo - 1; back >= 1 && lineNo - back <= 64; back--)
                                        {
                                            if (EraLineSpanScanner.StripInlineComment(fileLines[back - 1]).Trim() == "{")
                                            {
                                                startLineNo = back;
                                                break;
                                            }
                                        }
                                    }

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
                                        if (allVars.ContainsKey("ITEMPRICE") &&
                                            codeNoComment.Contains("ITEMPRICE:", StringComparison.OrdinalIgnoreCase))
                                        {
                                            targetPlan.SubscriptVars.Add("ITEMPRICE");
                                        }
                                        if ((codeNoComment.Contains("STRFIND", StringComparison.OrdinalIgnoreCase) ||
                                             codeNoComment.Contains("SUBSTRING", StringComparison.OrdinalIgnoreCase)) &&
                                            NameVarToTable.Any(kv => kv.Value is not ("CHARANAME" or "CSTR") &&
                                                Regex.IsMatch(codeNoComment, $@"\b{Regex.Escape(kv.Key)}\b", RegexOptions.IgnoreCase)))
                                        {
                                            string w = $"STRFIND/SUBSTRING with *NAME in ERB/{rel}:{ln}: verify keyword consistency with translated CSV.";
                                            if (!warnings.Contains(w))
                                                warnings.Add(w);
                                        }
                                        if (codeNoComment.Contains("==", StringComparison.Ordinal) ||
                                            codeNoComment.Contains("!=", StringComparison.Ordinal) ||
                                            codeNoComment.Contains("GROUPMATCH", StringComparison.OrdinalIgnoreCase) ||
                                            codeNoComment.Contains("FINDELEMENT", StringComparison.OrdinalIgnoreCase) ||
                                            codeNoComment.Contains("MATCH", StringComparison.OrdinalIgnoreCase))
                                        {
                                            foreach (var (nv, tblKey) in NameVarToTable)
                                            {
                                                if (tblKey is "CHARANAME" or "CSTR")
                                                    continue;
                                                if (Regex.IsMatch(codeNoComment, $@"\b{Regex.Escape(nv)}\b", RegexOptions.IgnoreCase) &&
                                                    tableToOrigToTrans.TryGetValue(tblKey, out var tblMap))
                                                {
                                                    foreach (var (orig, trans) in tblMap)
                                                    {
                                                        if (codeNoComment.Contains($"\"{orig}\"", StringComparison.Ordinal) &&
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
                    }
                    cur = cur.NextLine;
                }
            }
        });

        return (inspected, plans);
    }

    private static (int Subscripts, int Getnums, int Comparisons) RewriteErbAndErhFiles(
        string outErb,
        Dictionary<string, Dictionary<string, int>> allVars,
        IEnumerable<string> erdVarNames,
        bool astInspected,
        Dictionary<(string RelFile, int LineNo), LineRewritePlan> linePlans,
        Encoding utf8Bom,
        HashSet<string> patchedSet)
    {
        int totalSubscripts = 0;
        int totalGetnums = 0;
        int totalComparisons = 0;

        var varNamesSorted = allVars.Keys.OrderByDescending(k => k.Length).ToArray();
        string varAlternation = string.Join('|', varNamesSorted.Select(Regex.Escape));

        Regex? getnumLitRegex = varNamesSorted.Length > 0
            ? new Regex($@"\bGETNUM\s*\(\s*({varAlternation})\s*,\s*""([^""\r\n]+)""\s*\)", RegexOptions.IgnoreCase | RegexOptions.Compiled)
            : null;
        var erdVarSet = new HashSet<string>(erdVarNames, StringComparer.OrdinalIgnoreCase);
        Regex? colonRegex = varNamesSorted.Length > 0
            ? new Regex($@"(?<![A-Za-z0-9_\u3040-\u30ff\u4e00-\u9fff])({varAlternation})\s*:(\s*(?:(?:[A-Za-z0-9_\u3040-\u30ff\u4e00-\u9fff]*\((?:[^()\r\n]+|(?<o>\()|(?<-o>\)))+(?(o)(?!))\)|[^:\s(),+\-*/=<>!&|""'@%{{}}]+?)\s*:\s*)?)([^\s:(),+\-*/=<>!&|""'\[\]{{}}%\\]+)", RegexOptions.IgnoreCase | RegexOptions.Compiled)
            : null;

        foreach (string file in EnumerateErbAndErh(outErb))
        {
            bool isErh = file.EndsWith(".erh", StringComparison.OrdinalIgnoreCase);
            string rel = Path.GetRelativePath(outErb, file).Replace('\\', '/').ToLowerInvariant();
            string rawText = EraTextUtils.ReadGameText(file);
            string lineEnding = rawText.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
            string[] lines = rawText.Replace("\r\n", "\n").Split('\n');
            bool modified = false;

            for (int i = 0; i < lines.Length; i++)
            {
                string origLine = lines[i];
                string trimmed = origLine.Trim();
                if (string.IsNullOrEmpty(trimmed) || trimmed.StartsWith(';'))
                    continue;

                int lineNo = i + 1;
                linePlans.TryGetValue((rel, lineNo), out var plan);
                string updated = origLine;

                // 1) 折叠字面量 GETNUM(VAR, "lit") -> 数字编号（仅对带引号的静态字面量，动态 GETNUM 已由 AST 精准告警）
                if (getnumLitRegex is not null)
                {
                    updated = RewriteCodeSegments(updated, codeSeg =>
                    {
                        return getnumLitRegex.Replace(codeSeg, m =>
                        {
                            string vn = m.Groups[1].Value;
                            string key = m.Groups[2].Value;
                            if (allVars.TryGetValue(vn, out var dict) && dict.TryGetValue(key, out int idx))
                            {
                                totalGetnums++;
                                return idx.ToString();
                            }
                            return m.Value;
                        });
                    }, includeInterpolations: true, transformQuotedExpressionsToo: true);
                }

                // 2) 将 VAR:key / VAR:target:key 转为数字编号：
                //    若 AST 已覆盖，仅对 AST 确认存在常量下标的变量名执行替换；.erh 或未覆盖时回退到全量字典
                bool canLowerSubscripts = colonRegex is not null &&
                    (!astInspected || isErh || (plan is { SubscriptVars.Count: > 0 }) || erdVarSet.Count > 0);
                if (canLowerSubscripts)
                {
                    HashSet<string>? allowedVars = null;
                    if (astInspected && !isErh)
                    {
                        allowedVars = plan is { SubscriptVars.Count: > 0 }
                            ? new HashSet<string>(plan.SubscriptVars, StringComparer.OrdinalIgnoreCase)
                            : new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                        foreach (string ev in erdVarSet)
                            allowedVars.Add(ev);
                    }
                    string ReplaceColons(string seg)
                    {
                        return colonRegex!.Replace(seg, m =>
                        {
                            string vn = m.Groups[1].Value;
                            string mid = m.Groups[2].Value;
                            string key = m.Groups[3].Value;
                            string newMid = string.IsNullOrEmpty(mid) ? mid : ReplaceColons(mid);

                            if ((allowedVars == null || allowedVars.Contains(vn)) &&
                                !int.TryParse(key, out _) &&
                                allVars.TryGetValue(vn, out var dict) &&
                                dict.TryGetValue(key, out int idx))
                            {
                                totalSubscripts++;
                                return $"{vn}:{newMid}{idx}";
                            }
                            return newMid == mid ? m.Value : $"{vn}:{newMid}{key}";
                        });
                    }

                    updated = RewriteCodeSegments(updated, ReplaceColons, includeInterpolations: true);
                }

                // 3) 仅按 AST 授权的 (TableKey, Original -> Translation) 同步逻辑比对与赋值字面量
                if (plan is { SyncReplacements.Count: > 0 })
                {
                    updated = ApplyAstScopedSyncs(updated, plan.SyncReplacements, ref totalComparisons);
                }

                if (!string.Equals(updated, origLine, StringComparison.Ordinal))
                {
                    lines[i] = updated;
                    modified = true;
                }
            }

            if (modified)
            {
                File.WriteAllText(file, string.Join(lineEnding, lines), utf8Bom);
                patchedSet.Add(file);
            }
        }

        return (totalSubscripts, totalGetnums, totalComparisons);
    }

    private static string ApplyAstScopedSyncs(
        string line,
        List<(string TableKey, string Original, string Translation, bool AllowUnquotedAssign)> syncs,
        ref int syncedCount)
    {
        int localSynced = syncedCount;
        string result = line;

        foreach (var (_, orig, trans, allowUnquoted) in syncs)
        {
            string quotedOrig = $"\"{orig}\"";
            string quotedTrans = $"\"{trans}\"";
            bool replaced = false;

            string next = RewriteCodeSegments(result, codeSeg =>
            {
                if (!codeSeg.Contains(quotedOrig, StringComparison.Ordinal))
                    return codeSeg;
                replaced = true;
                localSynced++;
                return codeSeg.Replace(quotedOrig, quotedTrans, StringComparison.Ordinal);
            }, includeInterpolations: true, transformQuotedExpressionsToo: true);

            if (replaced)
            {
                result = next;
                continue;
            }

            if (allowUnquoted)
            {
                int commentIdx = FindCommentIndexOutsideQuotes(result);
                string code = commentIdx >= 0 ? result[..commentIdx] : result;
                string comment = commentIdx >= 0 ? result[commentIdx..] : string.Empty;
                int eqIdx = code.IndexOf('=');
                if (eqIdx > 0)
                {
                    string lhs = code[..(eqIdx + 1)];
                    string rhsRaw = code[(eqIdx + 1)..];
                    if (string.Equals(rhsRaw.Trim(), orig, StringComparison.Ordinal))
                    {
                        int leadingWs = rhsRaw.Length - rhsRaw.TrimStart().Length;
                        string ws = rhsRaw[..leadingWs];
                        int trailingWs = rhsRaw.Length - rhsRaw.TrimEnd().Length;
                        string tailWs = trailingWs > 0 ? rhsRaw[^trailingWs..] : string.Empty;
                        localSynced++;
                        result = lhs + ws + trans + tailWs + comment;
                    }
                }
            }
        }

        syncedCount = localSynced;
        return result;
    }

    private static void BuildSystemCsvMaps(
        string srcCsv,
        string outCsv,
        Dictionary<string, Dictionary<string, int>> varToIndex,
        Dictionary<string, Dictionary<string, string>> tableToOrigToTrans,
        List<string> warnings)
    {
        var srcByStem = Directory.EnumerateFiles(srcCsv, "*.csv", SearchOption.TopDirectoryOnly)
            .GroupBy(f => Path.GetFileNameWithoutExtension(f), StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);

        var outByStem = Directory.EnumerateFiles(outCsv, "*.csv", SearchOption.TopDirectoryOnly)
            .GroupBy(f => Path.GetFileNameWithoutExtension(f), StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);

        foreach (var (stem, varNames) in CsvToVarNames)
        {
            if (!srcByStem.TryGetValue(stem, out string? srcFile))
                continue;

            var srcRows = ReadCsvIndexToName(srcFile, warnings, out _);
            var outRows = outByStem.TryGetValue(stem, out string? outFile)
                ? ReadCsvIndexToName(outFile, null, out _)
                : srcRows;

            var dict = new Dictionary<string, int>(StringComparer.Ordinal);
            var tableMap = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var (idx, origName) in srcRows)
            {
                if (!dict.TryAdd(origName, idx))
                {
                    warnings.Add($"Duplicate CSV key '{origName}' in {Path.GetFileName(srcFile)} (keeping first index {dict[origName]} over {idx}).");
                }
                if (outRows.TryGetValue(idx, out string? transName) &&
                    !string.IsNullOrEmpty(transName) &&
                    !string.Equals(origName, transName, StringComparison.Ordinal))
                {
                    tableMap.TryAdd(origName, transName);
                }
            }

            if (tableMap.Count > 0)
                tableToOrigToTrans[stem] = tableMap;

            foreach (string vn in varNames)
                varToIndex[vn] = dict;
        }
    }

    private static void BuildCharaMaps(
        string srcCsv,
        string outCsv,
        Dictionary<string, Dictionary<string, string>> tableToOrigToTrans)
    {
        var srcFiles = Directory.EnumerateFiles(srcCsv, "*.csv", SearchOption.AllDirectories)
            .Where(IsCharaFile)
            .ToDictionary(f => Path.GetRelativePath(srcCsv, f).Replace('\\', '/'), f => f, StringComparer.OrdinalIgnoreCase);
        var outFiles = Directory.EnumerateFiles(outCsv, "*.csv", SearchOption.AllDirectories)
            .Where(IsCharaFile)
            .ToDictionary(f => Path.GetRelativePath(outCsv, f).Replace('\\', '/'), f => f, StringComparer.OrdinalIgnoreCase);

        var charaMap = new Dictionary<string, string>(StringComparer.Ordinal);
        var cstrMap = new Dictionary<string, string>(StringComparer.Ordinal);

        foreach (var (rel, srcPath) in srcFiles)
        {
            if (!outFiles.TryGetValue(rel, out string? outPath))
                continue;

            string[] srcLines = EraTextUtils.ReadGameLines(srcPath);
            string[] outLines = EraTextUtils.ReadGameLines(outPath);
            int count = Math.Min(srcLines.Length, outLines.Length);
            for (int i = 0; i < count; i++)
            {
                string[] sCols = EraLineSpanScanner.StripInlineComment(srcLines[i]).Trim().Split(',');
                string[] oCols = EraLineSpanScanner.StripInlineComment(outLines[i]).Trim().Split(',');
                if (sCols.Length < 2 || oCols.Length < 2)
                    continue;

                string tag = sCols[0].Trim();
                int valCol = tag switch
                {
                    "名前" or "NAME" or "呼び名" or "CALLNAME" or "あだ名" or "NICKNAME" or "主人の呼び方" or "MASTERNAME" => 1,
                    "CSTR" when sCols.Length >= 3 && oCols.Length >= 3 => 2,
                    _ => -1
                };
                if (valCol < 0)
                    continue;

                string orig = sCols[valCol].Trim();
                string trans = oCols[valCol].Trim();
                if (!string.IsNullOrEmpty(orig) &&
                    !string.IsNullOrEmpty(trans) &&
                    !string.Equals(orig, trans, StringComparison.Ordinal))
                {
                    if (tag == "CSTR")
                        cstrMap.TryAdd(orig, trans);
                    else
                        charaMap.TryAdd(orig, trans);
                }
            }
        }

        if (charaMap.Count > 0)
            tableToOrigToTrans["CHARANAME"] = charaMap;
        if (cstrMap.Count > 0)
            tableToOrigToTrans["CSTR"] = cstrMap;
    }

    private static void BuildErdMaps(
        string srcErb,
        string outErb,
        Dictionary<string, Dictionary<string, int>> erdToIndex,
        Dictionary<string, Dictionary<string, string>> tableToOrigToTrans,
        List<string> warnings)
    {
        var srcErds = Directory.EnumerateFiles(srcErb, "*.erd", new EnumerationOptions { RecurseSubdirectories = true, MatchCasing = MatchCasing.CaseInsensitive })
            .ToDictionary(f => Path.GetRelativePath(srcErb, f).Replace('\\', '/'), f => f, StringComparer.OrdinalIgnoreCase);
        var outErds = Directory.EnumerateFiles(outErb, "*.erd", new EnumerationOptions { RecurseSubdirectories = true, MatchCasing = MatchCasing.CaseInsensitive })
            .ToDictionary(f => Path.GetRelativePath(outErb, f).Replace('\\', '/'), f => f, StringComparer.OrdinalIgnoreCase);

        var dimNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string erh in Directory.EnumerateFiles(srcErb, "*.erh", new EnumerationOptions { RecurseSubdirectories = true, MatchCasing = MatchCasing.CaseInsensitive }))
        {
            foreach (string line in EraTextUtils.ReadGameLines(erh))
            {
                string clean = EraLineSpanScanner.StripInlineComment(line).Trim();
                Match m = ErhDimRegex().Match(clean);
                if (m.Success)
                    dimNames.Add(m.Groups[1].Value);
            }
        }

        var erdMap = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (rel, srcPath) in srcErds)
        {
            string stem = Path.GetFileNameWithoutExtension(srcPath);
            if (string.IsNullOrWhiteSpace(stem) || stem.Contains('\uFFFD'))
                continue;
            string baseStem = stem.Contains('@') ? stem[..stem.IndexOf('@')] : stem;

            var srcRows = ReadCsvIndexToName(srcPath, warnings, out _);
            var outRows = outErds.TryGetValue(rel, out string? outPath)
                ? ReadCsvIndexToName(outPath, null, out _)
                : srcRows;

            var dict = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (var (idx, origName) in srcRows)
            {
                dict.TryAdd(origName, idx);
                if (outRows.TryGetValue(idx, out string? transName) &&
                    !string.IsNullOrEmpty(transName) &&
                    !string.Equals(origName, transName, StringComparison.Ordinal))
                {
                    erdMap.TryAdd(origName, transName);
                }
            }

            if (dict.Count > 0)
            {
                erdToIndex.TryAdd(stem, dict);
                if (!string.Equals(baseStem, stem, StringComparison.OrdinalIgnoreCase) && dimNames.Contains(baseStem))
                    erdToIndex.TryAdd(baseStem, dict);
            }
        }

        if (erdMap.Count > 0)
            tableToOrigToTrans["ERD"] = erdMap;
    }

    private static int LowerCharaFiles(
        string outCsv,
        Dictionary<string, Dictionary<string, int>> varToIndex,
        Encoding utf8Bom,
        HashSet<string> patchedSet)
    {
        int lowered = 0;
        foreach (string file in Directory.EnumerateFiles(outCsv, "*.csv", SearchOption.AllDirectories).Where(IsCharaFile))
        {
            string rawText = EraTextUtils.ReadGameText(file);
            string lineEnding = rawText.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
            string[] lines = rawText.Replace("\r\n", "\n").Split('\n');
            bool modified = false;

            for (int i = 0; i < lines.Length; i++)
            {
                string raw = lines[i];
                int semi = raw.IndexOf(';');
                string codePart = semi >= 0 ? raw[..semi] : raw;
                string commentPart = semi >= 0 ? raw[semi..] : string.Empty;

                string[] cols = codePart.Split(',');
                if (cols.Length < 2)
                    continue;

                string prefix = cols[0].Trim();
                if (!CharaPrefixToVar.TryGetValue(prefix, out string? varName))
                    continue;
                if (!varToIndex.TryGetValue(varName, out var dict))
                    continue;

                string key = cols[1].Trim();
                if (string.IsNullOrEmpty(key) || int.TryParse(key, out _))
                    continue;

                if (dict.TryGetValue(key, out int idx))
                {
                    cols[1] = idx.ToString();
                    lines[i] = string.Join(',', cols) + commentPart;
                    lowered++;
                    modified = true;
                }
            }

            if (modified)
            {
                File.WriteAllText(file, string.Join(lineEnding, lines), utf8Bom);
                patchedSet.Add(file);
            }
        }
        return lowered;
    }

    private static string RewriteCodeSegments(
        string line,
        Func<string, string> transform,
        bool includeInterpolations,
        bool transformQuotedExpressionsToo = false)
    {
        string trimmed = line.TrimStart();
        bool isPrintLine = IsPrintCommandLine(trimmed);
        if (!isPrintLine)
        {
            int commentIdx = FindCommentIndexOutsideQuotes(line);
            string code = commentIdx >= 0 ? line[..commentIdx] : line;
            string comment = commentIdx >= 0 ? line[commentIdx..] : string.Empty;

            if (transformQuotedExpressionsToo)
                return transform(code) + comment;

            var masked = new StringBuilder(code.Length);
            var quoteTokens = new List<string>();
            int pos = 0;
            bool inQuotes = false;
            bool isInterpolatedQuote = false;
            for (int i = 0; i < code.Length; i++)
            {
                char ch = code[i];
                if (ch == '\\' && i + 1 < code.Length)
                {
                    i++;
                    continue;
                }
                if (ch == '"')
                {
                    if (!inQuotes)
                    {
                        if (i > pos)
                            masked.Append(code[pos..i]);
                        pos = i;
                        inQuotes = true;
                        isInterpolatedQuote = i > 0 && code[i - 1] == '@';
                    }
                    else
                    {
                        string quoted = code[pos..(i + 1)];
                        string processedQuote = includeInterpolations && isInterpolatedQuote
                            ? TransformInterpolations(quoted, transform)
                            : quoted;
                        int tokenId = quoteTokens.Count;
                        quoteTokens.Add(processedQuote);
                        masked.Append('\uE000').Append(tokenId).Append('\uE001');
                        pos = i + 1;
                        inQuotes = false;
                        isInterpolatedQuote = false;
                    }
                }
            }
            if (pos < code.Length)
            {
                if (inQuotes)
                {
                    int tokenId = quoteTokens.Count;
                    quoteTokens.Add(code[pos..]);
                    masked.Append('\uE000').Append(tokenId).Append('\uE001');
                }
                else
                {
                    masked.Append(code[pos..]);
                }
            }

            string transformed = transform(masked.ToString());
            if (quoteTokens.Count > 0)
            {
                for (int t = 0; t < quoteTokens.Count; t++)
                {
                    transformed = transformed.Replace($"\uE000{t}\uE001", quoteTokens[t], StringComparison.Ordinal);
                }
            }
            return transformed + comment;
        }

        if (!includeInterpolations)
            return line;

        return TransformInterpolations(line, transform);
    }

    private static string TransformInterpolations(string line, Func<string, string> transform)
    {
        var printSb = new StringBuilder(line.Length);
        int idx = 0;
        while (idx < line.Length)
        {
            char c = line[idx];
            if (c == '\\' && idx + 1 < line.Length)
            {
                char next = line[idx + 1];
                if (next == '@')
                {
                    int end = line.IndexOf("\\@", idx + 2, StringComparison.Ordinal);
                    if (end > idx)
                    {
                        string inner = line[(idx + 2)..end];
                        int qMark = inner.IndexOf('?');
                        if (qMark >= 0)
                        {
                            string cond = transform(inner[..qMark]);
                            string branches = TransformInterpolations(inner[qMark..], transform);
                            printSb.Append("\\@").Append(cond).Append(branches).Append("\\@");
                        }
                        else
                        {
                            printSb.Append("\\@").Append(transform(inner)).Append("\\@");
                        }
                        idx = end + 2;
                        continue;
                    }
                }
                else
                {
                    // 跳过转义字符（\%、\{、\\ 等），防止误将转义后的 % / { 配对为插值边界
                    printSb.Append(c).Append(next);
                    idx += 2;
                    continue;
                }
            }
            else if (c == '%')
            {
                int end = FindUnescapedChar(line, '%', idx + 1);
                if (end > idx)
                {
                    printSb.Append('%').Append(transform(line[(idx + 1)..end])).Append('%');
                    idx = end + 1;
                    continue;
                }
            }
            else if (c == '{')
            {
                int end = FindUnescapedChar(line, '}', idx + 1);
                if (end > idx)
                {
                    printSb.Append('{').Append(transform(line[(idx + 1)..end])).Append('}');
                    idx = end + 1;
                    continue;
                }
            }

            printSb.Append(c);
            idx++;
        }
        return printSb.ToString();
    }

    private static int FindUnescapedChar(string s, char target, int startIndex)
    {
        for (int i = startIndex; i < s.Length; i++)
        {
            if (s[i] == '\\' && i + 1 < s.Length)
            {
                i++;
                continue;
            }
            if (s[i] == target)
                return i;
        }
        return -1;
    }

    private static bool IsPrintCommandLine(string trimmed)
    {
        if (trimmed.StartsWith("PRINT", StringComparison.OrdinalIgnoreCase) &&
            !trimmed.StartsWith("PRINTBUTTON", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }
        return trimmed.StartsWith("DATAFORM", StringComparison.OrdinalIgnoreCase) ||
               trimmed.StartsWith("DEBUGPRINT", StringComparison.OrdinalIgnoreCase);
    }

    private static int FindCommentIndexOutsideQuotes(string line)
    {
        bool inQuotes = false;
        for (int i = 0; i < line.Length; i++)
        {
            char c = line[i];
            if (c == '\\' && i + 1 < line.Length)
            {
                i++;
                continue;
            }
            if (c == '"')
                inQuotes = !inQuotes;
            else if (c == ';' && !inQuotes)
                return i;
        }
        return -1;
    }

    private static Dictionary<int, string> ReadCsvIndexToName(
        string filePath,
        List<string>? warnings,
        out int duplicateCount)
    {
        duplicateCount = 0;
        var map = new Dictionary<int, string>();
        foreach (string raw in EraTextUtils.ReadGameLines(filePath))
        {
            string clean = EraLineSpanScanner.StripInlineComment(raw).Trim();
            if (string.IsNullOrEmpty(clean))
                continue;
            string[] cols = clean.Split(',');
            if (cols.Length < 2)
                continue;
            if (!int.TryParse(cols[0].Trim(), out int idx))
                continue;
            string name = cols[1].Trim();
            if (string.IsNullOrEmpty(name))
                continue;

            if (!map.TryAdd(idx, name))
            {
                duplicateCount++;
                warnings?.Add($"Duplicate CSV index {idx} in {Path.GetFileName(filePath)}.");
            }
        }
        return map;
    }

    private static bool IsCharaFile(string path)
    {
        string stem = Path.GetFileNameWithoutExtension(path);
        string norm = path.Replace('\\', '/');
        return stem.StartsWith("CHARA", StringComparison.OrdinalIgnoreCase) ||
               norm.Contains("/Chara/", StringComparison.OrdinalIgnoreCase);
    }

    private static IEnumerable<string> EnumerateErbAndErh(string erbDir)
    {
        var opts = new EnumerationOptions { RecurseSubdirectories = true, MatchCasing = MatchCasing.CaseInsensitive };
        foreach (string f in Directory.EnumerateFiles(erbDir, "*.erb", opts))
            yield return f;
        foreach (string f in Directory.EnumerateFiles(erbDir, "*.erh", opts))
            yield return f;
    }
}
