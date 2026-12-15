using EraLoc.Core.Text;
using MinorShift.Emuera.Headless;
using MinorShift.Emuera.Runtime.Script.Statements;
using MinorShift.Emuera.Runtime.Script.Statements.Expression;
using MinorShift.Emuera.Runtime.Script.Statements.Function;
using MinorShift.Emuera.Runtime.Script.Statements.Variable;

namespace EraLoc.Emuera;

/// <summary>
/// Unified Emuera AST traversal and ERB source-line mapping utilities.
/// Encapsulates Argument subclass enumeration, recursive AExpression walking,
/// and { ... } brace-continuation line resolution so downstream analyzers and
/// rewriters do not duplicate Emuera.Core AST boilerplate.
/// </summary>
public static class AstWalker
{
    internal static void WalkInstructionExpressions(InstructionLine instr, Action<AExpression> visitor)
    {
        if (instr.Argument is SpSetArgument setArg)
        {
            if (setArg.VariableDest != null)
                WalkExpression(setArg.VariableDest, visitor);
            if (setArg.Term != null)
                WalkExpression(setArg.Term, visitor);
            return;
        }

        if (instr.Argument is SpSetArrayArgument setArr)
        {
            if (setArr.VariableDest != null)
                WalkExpression(setArr.VariableDest, visitor);
            if (setArr.TermList != null)
            {
                foreach (var t in setArr.TermList)
                {
                    if (t != null)
                        WalkExpression(t, visitor);
                }
            }
            return;
        }

        foreach (var expr in EnumerateArgumentExpressions(instr.Argument))
            WalkExpression(expr, visitor);
    }

    internal static void WalkExpression(AExpression? expr, Action<AExpression> visitor)
    {
        if (expr == null)
            return;

        visitor(expr);

        switch (expr)
        {
            case VariableTerm vt:
                foreach (var a in AstBridge.InspectVariableArgs(vt))
                {
                    if (a != null)
                        WalkExpression(a, visitor);
                }
                break;

            case StrFormTerm sf:
                var (_, sfTerms) = AstBridge.InspectStrForm(sf.StrForm);
                foreach (var t in sfTerms)
                {
                    if (t != null)
                        WalkExpression(t, visitor);
                }
                break;

            case FunctionMethodTerm fm:
                var (_, _, _, fmArgs) = AstBridge.InspectFunctionMethod(fm);
                foreach (var a in fmArgs)
                {
                    if (a != null)
                        WalkExpression(a, visitor);
                }
                break;

            case SuperUserDefinedMethodTerm udm:
                var uArgs = udm.Argument?.Arguments;
                if (uArgs != null)
                {
                    foreach (var a in uArgs)
                    {
                        if (a != null)
                            WalkExpression(a, visitor);
                    }
                }
                break;
        }
    }

    public static (int StartLineNo, int EndLineNo) ResolveBraceContinuationRange(
        string[] fileLines,
        int closingLineNo,
        int maxLookback = 64)
    {
        if (closingLineNo < 1 || closingLineNo > fileLines.Length)
            return (closingLineNo, closingLineNo);

        int startLineNo = closingLineNo;
        if (EraLineSpanScanner.StripInlineComment(fileLines[closingLineNo - 1]).Trim() == "}")
        {
            for (int back = closingLineNo - 1; back >= 1 && closingLineNo - back <= maxLookback; back--)
            {
                if (EraLineSpanScanner.StripInlineComment(fileLines[back - 1]).Trim() == "{")
                {
                    startLineNo = back;
                    break;
                }
            }
        }
        return (startLineNo, closingLineNo);
    }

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
}
