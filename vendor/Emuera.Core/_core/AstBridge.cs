using System.Collections.Generic;
using System.Runtime.CompilerServices;
using MinorShift.Emuera.Runtime.Script.Data;
using MinorShift.Emuera.Runtime.Script.Statements.Expression;
using MinorShift.Emuera.Runtime.Script.Statements.Function;
using MinorShift.Emuera.Runtime.Script.Statements.Variable;

namespace MinorShift.Emuera.Headless;

internal static class AstBridge
{
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "method")]
    private static extern ref FunctionMethod GetMethodField(FunctionMethodTerm term);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "arguments")]
    private static extern ref List<AExpression> GetMethodArgsField(FunctionMethodTerm term);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "get_Name")]
    private static extern string GetFunctionMethodNameField(FunctionMethod method);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "strs")]
    private static extern ref string[] GetStrFormStrsField(StrForm sf);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "terms")]
    private static extern ref AExpression[] GetStrFormTermsField(StrForm sf);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "arguments")]
    private static extern ref AExpression[] GetVarArgsField(VariableTerm vt);

    internal static (FunctionMethod Method, string MethodName, string MethodTypeName, IReadOnlyList<AExpression> Args) InspectFunctionMethod(FunctionMethodTerm term)
    {
        var meth = GetMethodField(term);
        var args = GetMethodArgsField(term);
        string methName = meth != null ? (GetFunctionMethodNameField(meth) ?? "") : "";
        string typeName = meth != null ? meth.GetType().Name : "";
        return (meth!, methName, typeName, args ?? []);
    }

    internal static (string[] Strs, AExpression[] Terms) InspectStrForm(StrForm sf)
    {
        return (GetStrFormStrsField(sf) ?? [], GetStrFormTermsField(sf) ?? []);
    }

    internal static AExpression[] InspectVariableArgs(VariableTerm vt)
    {
        return GetVarArgsField(vt) ?? [];
    }
}
