using MinorShift.Emuera.GameData.Variable;
using MinorShift.Emuera.Runtime.Config;
using MinorShift.Emuera.Runtime.Script.Data;
using MinorShift.Emuera.Runtime.Script.Parser;
using MinorShift.Emuera.Runtime.Script.Statements;
using MinorShift.Emuera.Runtime.Script.Statements.Expression;
using MinorShift.Emuera.Runtime.Script.Statements.Function;
using MinorShift.Emuera.Runtime.Script.Statements.Variable;
using MinorShift.Emuera.Runtime.Utils;
using MinorShift.Emuera.Runtime.Utils.EvilMask;
using MinorShift.Emuera.UI.Game;
using MinorShift.Emuera.UI.Game.Image;
using System;
using System.Collections.Generic;
using System.Data;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Reflection.Metadata.Ecma335;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows.Forms;
using System.Xml;
using trerror = MinorShift.Emuera.Runtime.Utils.EvilMask.Lang.Error;

namespace MinorShift.Emuera.GameData.Function;

internal static partial class FunctionMethodCreator
{
	#region 定数取得
	private sealed class MoneyStrMethod : FunctionMethod
	{
		public MoneyStrMethod()
		{
			ReturnType = typeof(string);
			// argumentTypeArray = null;
			argumentTypeArrayEx = [
					new ArgTypeList{ ArgTypes = { ArgType.Int, ArgType.String}, OmitStart = 1 }
				];
			CanRestructure = true;
		}
		//public override string CheckArgumentType(string name, IOperandTerm[] arguments)
		//{
		//	//通常2つ、1つ省略可能で1～2の引数が必要。
		//	if (arguments.Count < 1)
		//		return name + "関数には少なくとも1つの引数が必要です";
		//	if (arguments.Count > 2)
		//		return name + "関数の引数が多すぎます";
		//	if (arguments[0] == null)
		//		return name + "関数の1番目の引数は省略できません";
		//	if (arguments[0].GetOperandType() != typeof(Int64))
		//		return name + "関数の1番目の引数の型が正しくありません";
		//	if ((arguments.Count >= 2) && (arguments[1] != null) && (arguments[1].GetOperandType() != typeof(string)))
		//		return name + "関数の2番目の引数の型が正しくありません";
		//	return null;
		//}
		public override string GetStrValue(ExpressionMediator exm, List<AExpression> arguments)
		{
			long money = arguments[0].GetIntValue(exm);
			if ((arguments.Count < 2) || (arguments[1] == null))
				return Config.MoneyFirst ? Config.MoneyLabel + money.ToString() : money.ToString() + Config.MoneyLabel;
			string format = arguments[1].GetStrValue(exm);
			string ret;
			try
			{
				ret = money.ToString(format);
			}
			catch (FormatException)
			{
				// throw new CodeEE("MONEYSTR関数の第2引数の書式指定が間違っています");
				throw new CodeEE(string.Format(trerror.InvalidFormat.Text, Name, 2));
			}
			return Config.MoneyFirst ? Config.MoneyLabel + ret : ret + Config.MoneyLabel;
		}
	}

	private sealed class GetPrintCPerLineMethod : FunctionMethod
	{
		public GetPrintCPerLineMethod()
		{
			ReturnType = typeof(long);
			argumentTypeArray = [];
			CanRestructure = true;
		}
		public override long GetIntValue(ExpressionMediator exm, List<AExpression> arguments)
		{
			return Config.PrintCPerLine;
		}
	}

	private sealed class PrintCLengthMethod : FunctionMethod
	{
		public PrintCLengthMethod()
		{
			ReturnType = typeof(long);
			argumentTypeArray = [];
			CanRestructure = true;
		}
		public override long GetIntValue(ExpressionMediator exm, List<AExpression> arguments)
		{
			return Config.PrintCLength;
		}
	}

	private sealed class GetSaveNosMethod : FunctionMethod
	{
		public GetSaveNosMethod()
		{
			ReturnType = typeof(long);
			argumentTypeArray = [];
			CanRestructure = true;
		}
		public override long GetIntValue(ExpressionMediator exm, List<AExpression> arguments)
		{
			return Config.SaveDataNos;
		}
	}

	private sealed class GettimeMethod : FunctionMethod
	{
		public GettimeMethod()
		{
			ReturnType = typeof(long);
			argumentTypeArray = [];
			CanRestructure = false;
		}
		public override long GetIntValue(ExpressionMediator exm, List<AExpression> arguments)
		{
			long date = DateTime.Now.Year;
			date = date * 100 + DateTime.Now.Month;
			date = date * 100 + DateTime.Now.Day;
			date = date * 100 + DateTime.Now.Hour;
			date = date * 100 + DateTime.Now.Minute;
			date = date * 100 + DateTime.Now.Second;
			date = date * 1000 + DateTime.Now.Millisecond;
			return date;//17桁。2京くらい。
		}
	}

	private sealed class GettimesMethod : FunctionMethod
	{
		public GettimesMethod()
		{
			ReturnType = typeof(string);
			argumentTypeArray = [];
			CanRestructure = false;
		}
		public override string GetStrValue(ExpressionMediator exm, List<AExpression> arguments)
		{
			return DateTime.Now.ToString("yyyy/MM/dd HH:mm:ss");
		}
	}

	private sealed class GetmsMethod : FunctionMethod
	{
		public GetmsMethod()
		{
			ReturnType = typeof(long);
			argumentTypeArray = [];
			CanRestructure = false;
		}
		public override long GetIntValue(ExpressionMediator exm, List<AExpression> arguments)
		{
			//西暦0001年1月1日からの経過時間をミリ秒で。
			return DateTime.Now.Ticks / 10000;
		}
	}

	private sealed class GetSecondMethod : FunctionMethod
	{
		public GetSecondMethod()
		{
			ReturnType = typeof(long);
			argumentTypeArray = [];
			CanRestructure = false;
		}
		public override long GetIntValue(ExpressionMediator exm, List<AExpression> arguments)
		{
			//西暦0001年1月1日からの経過時間を秒で。
			//Ticksは100ナノ秒単位であるが実際にはそんな精度はないので無駄。
			return DateTime.Now.Ticks / 10000000;
		}
	}
	#endregion

	#region 数学関数
	private sealed class RandMethod : FunctionMethod
	{
		public RandMethod()
		{
			ReturnType = typeof(long);
			// argumentTypeArray = null;
			argumentTypeArrayEx = [
					new ArgTypeList{ ArgTypes = { ArgType.Int, ArgType.Int}, OmitStart = 1 }
				];
			CanRestructure = false;
		}

		//public override string CheckArgumentType(string name, IOperandTerm[] arguments)
		//{
		//	//通常2つ、1つ省略可能で1～2の引数が必要。
		//	if (arguments.Count < 1)
		//		return name + "関数には少なくとも1つの引数が必要です";
		//	if (arguments.Count > 2)
		//		return name + "関数の引数が多すぎます";
		//	if (arguments.Count == 1)
		//	{
		//		if (arguments[0] == null)
		//			return name + "関数には少なくとも1つの引数が必要です";
		//		if ((arguments[0].GetOperandType() != typeof(Int64)))
		//			return name + "関数の1番目の引数の型が正しくありません";
		//		return null;
		//	}
		//	//1番目は省略可能
		//	if ((arguments[0] != null) && (arguments[0].GetOperandType() != typeof(Int64)))
		//		return name + "関数の1番目の引数の型が正しくありません";
		//	if ((arguments[1] != null) && (arguments[1].GetOperandType() != typeof(Int64)))
		//		return name + "関数の2番目の引数の型が正しくありません";
		//	return null;
		//}
		public override long GetIntValue(ExpressionMediator exm, List<AExpression> arguments)
		{
			long min = 0;
			long max;
			if (arguments.Count == 1)
				max = arguments[0].GetIntValue(exm);
			else
			{
				if (arguments[0] != null)
					min = arguments[0].GetIntValue(exm);
				max = arguments[1].GetIntValue(exm);
			}
			if (max <= min)
			{
				if (min == 0)
					// throw new CodeEE("RANDの最大値に0以下の値(" + max.ToString() + ")が指定されました");
					throw new CodeEE(string.Format(trerror.NegativeMaximum.Text, Name, max));
				else
					// throw new CodeEE("RANDの最大値に最小値以下の値(" + max.ToString() + ")が指定されました");
					throw new CodeEE(string.Format(trerror.MaximumLowerThanMinimum.Text, Name, max));
			}
			return exm.VEvaluator.GetNextRand(max - min) + min;
		}
	}

	private sealed class MaxMethod : FunctionMethod
	{
		readonly bool isMax;
		public MaxMethod()
		{
			ReturnType = typeof(long);
			// argumentTypeArray = null;
			argumentTypeArrayEx = [
					new ArgTypeList{ ArgTypes = { ArgType.Int, ArgType.VariadicInt}, OmitStart = 1 }
				];
			isMax = true;
			CanRestructure = true;
		}
		public MaxMethod(bool max)
		{
			ReturnType = typeof(long);
			// argumentTypeArray = null;
			argumentTypeArrayEx = [
					new ArgTypeList{ ArgTypes = { ArgType.Int, ArgType.VariadicInt}, OmitStart = 1 }
				];
			isMax = max;
			CanRestructure = true;
		}
		//public override string CheckArgumentType(string name, IOperandTerm[] arguments)
		//{
		//	if (arguments.Count < 1)
		//		return name + "関数には少なくとも1つの引数が必要です";
		//	for (int i = 0; i < arguments.Count; i++)
		//	{
		//		if (arguments[i] == null)
		//			return name + "関数の" + (i + 1).ToString() + "番目の引数は省略できません";
		//		if (arguments[i].GetOperandType() != typeof(Int64))
		//			return name + "関数の" + (i + 1).ToString() + "番目の引数の型が正しくありません";
		//	}
		//	return null;
		//}
		public override long GetIntValue(ExpressionMediator exm, List<AExpression> arguments)
		{
			long ret = arguments[0].GetIntValue(exm);

			for (int i = 1; i < arguments.Count; i++)
			{
				long newRet = arguments[i].GetIntValue(exm);
				if (isMax)
				{
					if (ret < newRet)
						ret = newRet;
				}
				else
				{
					if (ret > newRet)
						ret = newRet;
				}
			}
			return ret;
		}
	}

	private sealed class AbsMethod : FunctionMethod
	{
		public AbsMethod()
		{
			ReturnType = typeof(long);
			argumentTypeArray = [typeof(long)];
			CanRestructure = true;
		}
		public override long GetIntValue(ExpressionMediator exm, List<AExpression> arguments)
		{
			long ret = arguments[0].GetIntValue(exm);
			//普通は使わない値なので例外として投げてしまう方向性で
			if (ret == long.MinValue)
				throw new CodeEE(string.Format(trerror.MinInt64CanNotApplyABS.Text, Name, long.MinValue));
			return Math.Abs(ret);
		}
	}

	private sealed class PowerMethod : FunctionMethod
	{
		public PowerMethod()
		{
			ReturnType = typeof(long);
			argumentTypeArray = [typeof(long), typeof(long)];
			CanRestructure = true;
		}
		public override long GetIntValue(ExpressionMediator exm, List<AExpression> arguments)
		{
			long x = arguments[0].GetIntValue(exm);
			long y = arguments[1].GetIntValue(exm);
			double pow = Math.Pow(x, y);
			if (double.IsNaN(pow))
				// throw new CodeEE("累乗結果が非数値です");
				throw new CodeEE(string.Format(trerror.ResultIsNaN.Text, Name));
			else if (double.IsInfinity(pow))
				//throw new CodeEE("累乗結果が無限大です");
				throw new CodeEE(string.Format(trerror.ResultIsInfinity.Text, Name));
			else if ((pow >= long.MaxValue) || (pow <= long.MinValue))
				//throw new CodeEE("累乗結果(" + pow.ToString() + ")が64ビット符号付き整数の範囲外です");
				throw new CodeEE(string.Format(trerror.ResultIsOutOfTheRangeOfInt64.Text, Name, pow));
			return (long)pow;
		}
	}

	private sealed class SqrtMethod : FunctionMethod
	{
		public SqrtMethod()
		{
			ReturnType = typeof(long);
			argumentTypeArray = [typeof(long)];
			CanRestructure = true;
		}
		public override long GetIntValue(ExpressionMediator exm, List<AExpression> arguments)
		{
			long ret = arguments[0].GetIntValue(exm);
			if (ret < 0)
				// throw new CodeEE("SQRT関数の引数に負の値が指定されました");
				throw new CodeEE(string.Format(trerror.ArgIsNegative.Text, Name, 1, ret));
			return (long)Math.Sqrt(ret);
		}
	}

	private sealed class CbrtMethod : FunctionMethod
	{
		public CbrtMethod()
		{
			ReturnType = typeof(long);
			argumentTypeArray = [typeof(long)];
			CanRestructure = true;
		}
		public override long GetIntValue(ExpressionMediator exm, List<AExpression> arguments)
		{
			long ret = arguments[0].GetIntValue(exm);
			if (ret < 0)
				// throw new CodeEE("CBRT関数の引数に負の値が指定されました");
				throw new CodeEE(string.Format(trerror.ArgIsNegative.Text, Name, 1, ret));
			return (long)Math.Pow(ret, 1.0 / 3.0);
		}
	}

	private sealed class LogMethod : FunctionMethod
	{
		readonly double Base;
		public LogMethod()
		{
			ReturnType = typeof(long);
			argumentTypeArray = [typeof(long)];
			Base = Math.E;
			CanRestructure = true;
		}
		public LogMethod(double b)
		{
			ReturnType = typeof(long);
			argumentTypeArray = [typeof(long)];
			Base = b;
			CanRestructure = true;
		}
		public override long GetIntValue(ExpressionMediator exm, List<AExpression> arguments)
		{
			long ret = arguments[0].GetIntValue(exm);
			if (ret <= 0)
				// throw new CodeEE("対数関数の引数に0以下の値が指定されました");
				throw new CodeEE(string.Format(trerror.ArgIsNotMoreThan0.Text, Name, 1, ret));
			//　今の段階は発生しない
			//if (Base <= 0.0d)
			//	throw new CodeEE("対数関数の底に0以下の値が指定されました");
			double dret = ret;
			if (Base == Math.E)
				dret = Math.Log(dret);
			else
				dret = Math.Log10(dret);
			if (double.IsNaN(dret))
				// throw new CodeEE("計算値が非数値です");
				throw new CodeEE(string.Format(trerror.ResultIsNaN.Text, Name));
			else if (double.IsInfinity(dret))
				// throw new CodeEE("計算値が無限大です");
				throw new CodeEE(string.Format(trerror.ResultIsInfinity.Text, Name));
			else if ((dret >= long.MaxValue) || (dret <= long.MinValue))
				// throw new CodeEE("計算結果(" + dret.ToString() + ")が64ビット符号付き整数の範囲外です");
				throw new CodeEE(string.Format(trerror.ResultIsOutOfTheRangeOfInt64.Text, Name, dret));
			return (long)dret;
		}
	}

	private sealed class ExpMethod : FunctionMethod
	{
		public ExpMethod()
		{
			ReturnType = typeof(long);
			argumentTypeArray = [typeof(long)];
			CanRestructure = true;
		}
		public override long GetIntValue(ExpressionMediator exm, List<AExpression> arguments)
		{
			long ret = arguments[0].GetIntValue(exm);
			double dret = Math.Exp(ret);
			if (double.IsNaN(dret))
				// throw new CodeEE("計算値が非数値です");
				throw new CodeEE(string.Format(trerror.ResultIsNaN.Text, Name));
			else if (double.IsInfinity(dret))
				// throw new CodeEE("計算値が無限大です");
				throw new CodeEE(string.Format(trerror.ResultIsInfinity.Text, Name));
			else if ((dret >= long.MaxValue) || (dret <= long.MinValue))
				// throw new CodeEE("計算結果(" + dret.ToString() + ")が64ビット符号付き整数の範囲外です");
				throw new CodeEE(string.Format(trerror.ResultIsOutOfTheRangeOfInt64.Text, Name, dret));

			return (long)dret;
		}
	}

	private sealed class SignMethod : FunctionMethod
	{

		public SignMethod()
		{
			ReturnType = typeof(long);
			argumentTypeArray = [typeof(long)];
			CanRestructure = true;
		}
		public override long GetIntValue(ExpressionMediator exm, List<AExpression> arguments)
		{
			long ret = arguments[0].GetIntValue(exm);
			return Math.Sign(ret);
		}
	}

	private sealed class GetLimitMethod : FunctionMethod
	{
		public GetLimitMethod()
		{
			ReturnType = typeof(long);
			argumentTypeArray = [typeof(long), typeof(long), typeof(long)];
			CanRestructure = true;
		}
		public override long GetIntValue(ExpressionMediator exm, List<AExpression> arguments)
		{
			long value = arguments[0].GetIntValue(exm);
			long min = arguments[1].GetIntValue(exm);
			long max = arguments[2].GetIntValue(exm);
			long ret;
			if (value < min)
				ret = min;
			else if (value > max)
				ret = max;
			else
				ret = value;
			return ret;
		}
	}
	#endregion

	#region 変数操作系
	private sealed class SumArrayMethod : FunctionMethod
	{
		readonly bool isCharaRange;
		public SumArrayMethod()
		{
			ReturnType = typeof(long);
			// argumentTypeArray = null;
			argumentTypeArrayEx = [
					new ArgTypeList{ ArgTypes = { ArgType.RefIntArray, ArgType.Int, ArgType.Int }, OmitStart = 1 },
				];
			isCharaRange = false;
			CanRestructure = false;
		}
		public SumArrayMethod(bool isChara)
		{
			ReturnType = typeof(long);
			// argumentTypeArray = null;
			argumentTypeArrayEx = [
					new ArgTypeList{ ArgTypes = { ArgType.CharacterData | ArgType.RefIntArray | ArgType.AllowConstRef, ArgType.Int, ArgType.Int }, OmitStart = 1 }
				];
			isCharaRange = isChara;
			CanRestructure = false;
		}
		//public override string CheckArgumentType(string name, IOperandTerm[] arguments)
		//{
		//	if (arguments.Count < 1)
		//		return name + "関数には少なくとも1つの引数が必要です";
		//	if (arguments.Count > 3)
		//		return name + "関数の引数が多すぎます";
		//	if (arguments[0] == null)
		//		return name + "関数の1番目の引数は省略できません";
		//	if (!(arguments[0] is VariableTerm))
		//		return name + "関数の1番目の引数が変数ではありません";
		//	VariableTerm varToken = (VariableTerm)arguments[0];
		//	if (varToken.IsString)
		//		return name + "関数の1番目の引数が数値変数ではありません";
		//	if (isCharaRange && !varToken.Identifier.IsCharacterData)
		//		return name + "関数の1番目の引数がキャラクタ変数ではありません";
		//	if (!isCharaRange && !varToken.Identifier.IsArray1D && !varToken.Identifier.IsArray2D && !varToken.Identifier.IsArray3D)
		//		return name + "関数の1番目の引数が配列変数ではありません";
		//	if (arguments.Count == 1)
		//		return null;
		//	if ((arguments[1] != null) && (arguments[1].GetOperandType() != typeof(Int64)))
		//		return name + "関数の2番目の変数が数値ではありません";
		//	if (arguments.Count == 2)
		//		return null;
		//	if ((arguments[2] != null) && (arguments[2].GetOperandType() != typeof(Int64)))
		//		return name + "関数の3番目の変数が数値ではありません";
		//	return null;
		//}
		public override long GetIntValue(ExpressionMediator exm, List<AExpression> arguments)
		{
			VariableTerm varTerm = (VariableTerm)arguments[0];
			long index1 = (arguments.Count >= 2 && arguments[1] != null) ? arguments[1].GetIntValue(exm) : 0;
			long index2 = (arguments.Count == 3 && arguments[2] != null) ? arguments[2].GetIntValue(exm) : (isCharaRange ? exm.VEvaluator.CHARANUM : varTerm.GetLastLength());

			FixedVariableTerm p = varTerm.GetFixedVariableTerm(exm);
			if (!isCharaRange)
			{
				p.IsArrayRangeValid(index1, index2, "SUMARRAY", 2L, 3L);
				return VariableEvaluator.GetArraySum(p, index1, index2);
			}
			else
			{
				long charaNum = exm.VEvaluator.CHARANUM;
				if (index1 >= charaNum || index1 < 0 || index2 > charaNum || index2 < 0)
					// throw new CodeEE("SUMCARRAY関数の範囲指定がキャラクタ配列の範囲を超えています(" + index1.ToString() + "～" + index2.ToString() + ")");
					throw new CodeEE(string.Format(trerror.CharacterRangeInvalid.Text, Name, index1, index2));
				return VariableEvaluator.GetArraySumChara(p, index1, index2);
			}
		}
	}

	private sealed class MatchMethod : FunctionMethod
	{
		readonly bool isCharaRange;
		public MatchMethod()
		{
			ReturnType = typeof(long);
			// argumentTypeArray = null;
			argumentTypeArrayEx = [
					new ArgTypeList{ ArgTypes = { ArgType.RefAny1D | ArgType.AllowConstRef, ArgType.SameAsFirst, ArgType.Int, ArgType.Int }, OmitStart = 2 },
				];
			isCharaRange = false;
			CanRestructure = false;
			HasUniqueRestructure = true;
		}
		public MatchMethod(bool isChara)
		{
			ReturnType = typeof(long);
			// argumentTypeArray = null;
			argumentTypeArrayEx = [
					//new ArgTypeList{ ArgTypes = { ArgType.CharacterData | ArgType.RefAny1D | ArgType.AllowConstRef | ArgType.Any, ArgType.SameAsFirst, ArgType.Int, ArgType.Int }, OmitStart = 2 },
					new ArgTypeList{ ArgTypes = { ArgType.Any, ArgType.SameAsFirst, ArgType.Int, ArgType.Int }, OmitStart = 2 },
				];
			isCharaRange = isChara;
			CanRestructure = false;
			HasUniqueRestructure = true;
		}
		//public override string CheckArgumentType(string name, IOperandTerm[] arguments)
		//{
		//	if (arguments.Count < 2)
		//		return name + "関数には少なくとも2つの引数が必要です";
		//	if (arguments.Count > 4)
		//		return name + "関数の引数が多すぎます";
		//	if (arguments[0] == null)
		//		return name + "関数の1番目の引数は省略できません";
		//	if (!(arguments[0] is VariableTerm))
		//		return name + "関数の1番目の引数が変数ではありません";
		//	VariableTerm varToken = (VariableTerm)arguments[0];
		//	if (isCharaRange && !varToken.Identifier.IsCharacterData)
		//		return name + "関数の1番目の引数がキャラクタ変数ではありません";
		//	if (!isCharaRange && (varToken.Identifier.IsArray2D || varToken.Identifier.IsArray3D))
		//		return name + "関数は二重配列・三重配列には対応していません";
		//	if (!isCharaRange && !varToken.Identifier.IsArray1D)
		//		return name + "関数の1番目の引数が配列変数ではありません";
		//	if (arguments[1] == null)
		//		return name + "関数の2番目の引数は省略できません";
		//	if (arguments[1].GetOperandType() != arguments[0].GetOperandType())
		//		return name + "関数の1番目の引数と2番目の引数の型が異なります";
		//	if ((arguments.Count >= 3) && (arguments[2] != null) && (arguments[2].GetOperandType() != typeof(Int64)))
		//		return name + "関数の3番目の引数の型が正しくありません";
		//	if ((arguments.Count >= 4) && (arguments[3] != null) && (arguments[3].GetOperandType() != typeof(Int64)))
		//		return name + "関数の4番目の引数の型が正しくありません";
		//	return null;
		//}

		public override long GetIntValue(ExpressionMediator exm, List<AExpression> arguments)
		{
			VariableTerm varTerm = arguments[0] as VariableTerm;
			long start = (arguments.Count > 2 && arguments[2] != null) ? arguments[2].GetIntValue(exm) : 0;
			long end = (arguments.Count > 3 && arguments[3] != null) ? arguments[3].GetIntValue(exm) : (isCharaRange ? exm.VEvaluator.CHARANUM : varTerm.GetLength());

			FixedVariableTerm p = varTerm.GetFixedVariableTerm(exm);
			if (!isCharaRange)
			{
				p.IsArrayRangeValid(start, end, "MATCH", 3L, 4L);
				if (arguments[0].GetOperandType() == typeof(long))
				{
					long targetValue = arguments[1].GetIntValue(exm);
					return VariableEvaluator.GetMatch(p, targetValue, start, end);
				}
				else
				{
					string targetStr = arguments[1].GetStrValue(exm);
					return VariableEvaluator.GetMatch(p, targetStr, start, end);
				}
			}
			else
			{
				long charaNum = exm.VEvaluator.CHARANUM;
				if (start >= charaNum || start < 0 || end > charaNum || end < 0)
					// throw new CodeEE("CMATCH関数の範囲指定がキャラクタ配列の範囲を超えています(" + start.ToString() + "～" + end.ToString() + ")");
					throw new CodeEE(string.Format(trerror.CharacterRangeInvalid.Text, Name, start, end));
				if (arguments[0].GetOperandType() == typeof(long))
				{
					long targetValue = arguments[1].GetIntValue(exm);
					return VariableEvaluator.GetMatchChara(p, targetValue, start, end);
				}
				else
				{
					string targetStr = arguments[1].GetStrValue(exm);
					return VariableEvaluator.GetMatchChara(p, targetStr, start, end);
				}
			}
		}

		public override bool UniqueRestructure(ExpressionMediator exm, List<AExpression> arguments)
		{
			arguments[0].Restructure(exm);
			for (int i = 1; i < arguments.Count; i++)
			{
				if (arguments[i] == null)
					continue;
				arguments[i] = arguments[i].Restructure(exm);
			}
			return false;
		}
	}

	private sealed class GroupMatchMethod : FunctionMethod
	{
		public GroupMatchMethod()
		{
			ReturnType = typeof(long);
			// argumentTypeArray = null;
			argumentTypeArrayEx = [
					new ArgTypeList{ ArgTypes = { ArgType.Any, ArgType.VariadicSameAsFirst } },
				];
			CanRestructure = false;
		}
		//public override string CheckArgumentType(string name, IOperandTerm[] arguments)
		//{
		//	if (arguments.Count < 2)
		//		return name + "関数には少なくとも2つの引数が必要です";
		//	if (arguments[0] == null)
		//		return name + "関数の1番目の引数は省略できません";
		//	Type baseType = arguments[0].GetOperandType();
		//	for (int i = 1; i < arguments.Count; i++)
		//	{
		//		if (arguments[i] == null)
		//			return name + "関数の" + (i + 1).ToString() + "番目の引数は省略できません";
		//		if (arguments[i].GetOperandType() != baseType)
		//			return name + "関数の" + (i + 1).ToString() + "番目の引数の型が正しくありません";
		//	}
		//	return null;
		//}
		public override long GetIntValue(ExpressionMediator exm, List<AExpression> arguments)
		{
			long ret = 0;
			if (arguments[0].GetOperandType() == typeof(long))
			{
				long baseValue = arguments[0].GetIntValue(exm);
				for (int i = 1; i < arguments.Count; i++)
				{
					if (baseValue == arguments[i].GetIntValue(exm))
						ret += 1;
				}
			}
			else
			{
				string baseString = arguments[0].GetStrValue(exm);
				for (int i = 1; i < arguments.Count; i++)
				{
					if (baseString == arguments[i].GetStrValue(exm))
						ret += 1;
				}
			}
			return ret;
		}
	}

	private sealed class NosamesMethod : FunctionMethod
	{
		public NosamesMethod()
		{
			ReturnType = typeof(long);
			// argumentTypeArray = null;
			argumentTypeArrayEx = [
					new ArgTypeList{ ArgTypes = { ArgType.Any, ArgType.VariadicSameAsFirst } },
				];
			CanRestructure = false;
		}
		//public override string CheckArgumentType(string name, IOperandTerm[] arguments)
		//{
		//	if (arguments.Count < 2)
		//		return name + "関数には少なくとも2つの引数が必要です";
		//	if (arguments[0] == null)
		//		return name + "関数の1番目の引数は省略できません";
		//	Type baseType = arguments[0].GetOperandType();
		//	for (int i = 1; i < arguments.Count; i++)
		//	{
		//		if (arguments[i] == null)
		//			return name + "関数の" + (i + 1).ToString() + "番目の引数は省略できません";
		//		if (arguments[i].GetOperandType() != baseType)
		//			return name + "関数の" + (i + 1).ToString() + "番目の引数の型が正しくありません";
		//	}
		//	return null;
		//}
		public override long GetIntValue(ExpressionMediator exm, List<AExpression> arguments)
		{
			if (arguments[0].GetOperandType() == typeof(long))
			{
				long[] valueArray = new long[arguments.Count];
				for (int i = 0; i < arguments.Count; i++)
				{
					valueArray[i] = arguments[i].GetIntValue(exm);
				}
				var resultArray = valueArray.Distinct();
				if (resultArray.Count() != arguments.Count)
					return 0L;
			}
			else
			{
				string[] stringArray = new string[arguments.Count];
				for (int i = 0; i < arguments.Count; i++)
				{
					stringArray[i] = arguments[i].GetStrValue(exm);
				}
				var resultArray = stringArray.Distinct();
				if (resultArray.Count() != arguments.Count)
					return 0L;
			}
			return 1L;
		}
	}

	private sealed class AllsamesMethod : FunctionMethod
	{
		public AllsamesMethod()
		{
			ReturnType = typeof(long);
			// argumentTypeArray = null;
			argumentTypeArrayEx = [
					new ArgTypeList{ ArgTypes = { ArgType.Any, ArgType.VariadicSameAsFirst } },
				];
			CanRestructure = false;
		}
		//public override string CheckArgumentType(string name, IOperandTerm[] arguments)
		//{
		//	if (arguments.Count < 2)
		//		return name + "関数には少なくとも2つの引数が必要です";
		//	if (arguments[0] == null)
		//		return name + "関数の1番目の引数は省略できません";
		//	Type baseType = arguments[0].GetOperandType();
		//	for (int i = 1; i < arguments.Count; i++)
		//	{
		//		if (arguments[i] == null)
		//			return name + "関数の" + (i + 1).ToString() + "番目の引数は省略できません";
		//		if (arguments[i].GetOperandType() != baseType)
		//			return name + "関数の" + (i + 1).ToString() + "番目の引数の型が正しくありません";
		//	}
		//	return null;
		//}
		public override long GetIntValue(ExpressionMediator exm, List<AExpression> arguments)
		{
			if (arguments[0].GetOperandType() == typeof(long))
			{
				long baseValue = arguments[0].GetIntValue(exm);
				for (int i = 1; i < arguments.Count; i++)
				{
					if (baseValue != arguments[i].GetIntValue(exm))
						return 0L;
				}
			}
			else
			{
				string baseValue = arguments[0].GetStrValue(exm);
				for (int i = 1; i < arguments.Count; i++)
				{
					if (baseValue != arguments[i].GetStrValue(exm))
						return 0L;
				}
			}
			return 1L;
		}
	}

	private sealed class MaxArrayMethod : FunctionMethod
	{
		readonly bool isCharaRange;
		readonly bool isMax;
		readonly string funcName;
		public MaxArrayMethod()
		{
			ReturnType = typeof(long);
			// argumentTypeArray = null;
			argumentTypeArrayEx = [
					new ArgTypeList{ ArgTypes = { ArgType.RefInt1D | ArgType.AllowConstRef, ArgType.Int, ArgType.Int }, OmitStart = 1 },
				];
			isCharaRange = false;
			isMax = true;
			funcName = "MAXARRAY";
			CanRestructure = false;
		}
		public MaxArrayMethod(bool isChara)
		{
			ReturnType = typeof(long);
			// argumentTypeArray = null;
			argumentTypeArrayEx = [
					new ArgTypeList{ ArgTypes = { ArgType.CharacterData | ArgType.RefInt1D | ArgType.AllowConstRef, ArgType.Int, ArgType.Int }, OmitStart = 1 },
				];
			isCharaRange = isChara;
			isMax = true;
			if (isCharaRange)
				funcName = "MAXCARRAY";
			else
				funcName = "MAXARRAY";
			CanRestructure = false;
		}
		public MaxArrayMethod(bool isChara, bool isMaxFunc)
		{
			ReturnType = typeof(long);
			// argumentTypeArray = null;
			argumentTypeArrayEx = isChara
				? [
						new ArgTypeList{ ArgTypes = { ArgType.CharacterData | ArgType.RefInt1D | ArgType.AllowConstRef, ArgType.Int, ArgType.Int }, OmitStart = 1 },
				]
				: [
						new ArgTypeList{ ArgTypes = { ArgType.RefInt1D | ArgType.AllowConstRef, ArgType.Int, ArgType.Int }, OmitStart = 1 },
				];
			isCharaRange = isChara;
			isMax = isMaxFunc;
			funcName = (isMax ? "MAX" : "MIN") + (isCharaRange ? "C" : "") + "ARRAY";
			CanRestructure = false;
		}
		//public override string CheckArgumentType(string name, IOperandTerm[] arguments)
		//{
		//	if (arguments.Count < 1)
		//		return name + "関数には少なくとも1つの引数が必要です";
		//	if (arguments.Count > 3)
		//		return name + "関数の引数が多すぎます";
		//	if (arguments[0] == null)
		//		return name + "関数の1番目の引数は省略できません";
		//	if (!(arguments[0] is VariableTerm))
		//		return name + "関数の1番目の引数が変数ではありません";
		//	VariableTerm varToken = (VariableTerm)arguments[0];
		//	if (isCharaRange && !varToken.Identifier.IsCharacterData)
		//		return name + "関数の1番目の引数がキャラクタ変数ではありません";
		//	if (!varToken.IsInteger)
		//		return name + "関数の1番目の引数が数値変数ではありません";
		//	if (!isCharaRange && (varToken.Identifier.IsArray2D || varToken.Identifier.IsArray3D))
		//		return name + "関数は二重配列・三重配列には対応していません";
		//	if (!varToken.Identifier.IsArray1D)
		//		return name + "関数の1番目の引数が配列変数ではありません";
		//	if ((arguments.Count >= 2) && (arguments[1] != null) && (arguments[1].GetOperandType() != typeof(Int64)))
		//		return name + "関数の2番目の引数の型が正しくありません";
		//	if ((arguments.Count >= 3) && (arguments[2] != null) && (arguments[2].GetOperandType() != typeof(Int64)))
		//		return name + "関数の3番目の引数の型が正しくありません";
		//	return null;
		//}
		public override long GetIntValue(ExpressionMediator exm, List<AExpression> arguments)
		{
			VariableTerm vTerm = (VariableTerm)arguments[0];
			long start = (arguments.Count > 1 && arguments[1] != null) ? arguments[1].GetIntValue(exm) : 0;
			long end = (arguments.Count > 2 && arguments[2] != null) ? arguments[2].GetIntValue(exm) : (isCharaRange ? exm.VEvaluator.CHARANUM : vTerm.GetLength());
			FixedVariableTerm p = vTerm.GetFixedVariableTerm(exm);
			if (!isCharaRange)
			{
				p.IsArrayRangeValid(start, end, funcName, 2L, 3L);
				return VariableEvaluator.GetMaxArray(p, start, end, isMax);
			}
			else
			{
				long charaNum = exm.VEvaluator.CHARANUM;
				if (start >= charaNum || start < 0 || end > charaNum || end < 0)
					throw new CodeEE(string.Format(trerror.CharacterRangeInvalid.Text, funcName, start, end));
				return VariableEvaluator.GetMaxArrayChara(p, start, end, isMax);
			}
		}
	}

	private sealed class GetbitMethod : FunctionMethod
	{
		public GetbitMethod()
		{
			ReturnType = typeof(long);
			argumentTypeArray = [typeof(long), typeof(long)];
			CanRestructure = true;
		}
		//public override string CheckArgumentType(string name, IOperandTerm[] arguments)
		//{
		//	string ret = base.CheckArgumentType(name, arguments);
		//	if (ret != null)
		//		return ret;
		//	if (arguments[1] is SingleTerm)
		//	{
		//		Int64 m = ((SingleTerm)arguments[1]).Int;
		//		if (m < 0 || m > 63)
		//			return "GETBIT関数の第２引数(" + m.ToString() + ")が範囲(０～６３)を超えています";
		//	}
		//	return null;
		//}
		public override long GetIntValue(ExpressionMediator exm, List<AExpression> arguments)
		{
			long n = arguments[0].GetIntValue(exm);
			long m = arguments[1].GetIntValue(exm);
			if ((m < 0) || (m > 63))
				// throw new CodeEE("GETBIT関数の第２引数(" + m.ToString() + ")が範囲(０～６３)を超えています");
				throw new CodeEE(string.Format(trerror.ArgIsOutOfRange.Text, Name, 2, m, 0, 63));
			int mi = (int)m;
			return (n >> mi) & 1;
		}
	}

	private sealed class GetnumMethod : FunctionMethod
	{
		public GetnumMethod()
		{
			ReturnType = typeof(long);
			// argumentTypeArray = null;
			argumentTypeArrayEx = [
					new ArgTypeList{ ArgTypes = { ArgType.RefAny | ArgType.AllowConstRef, ArgType.String, ArgType.Int }, OmitStart = 2 },
				];
			CanRestructure = true;
			HasUniqueRestructure = true;
		}
		//public override string CheckArgumentType(string name, IOperandTerm[] arguments)
		//{
		//	if (arguments.Count != 2)
		//		return name + "関数には2つの引数が必要です";
		//	if (arguments[0] == null)
		//		return name + "関数の1番目の引数は省略できません";
		//	if (!(arguments[0] is VariableTerm))
		//		return name + "関数の1番目の引数の型が正しくありません";
		//	if (arguments[1] == null)
		//		return name + "関数の2番目の引数は省略できません";
		//	if (arguments[1].GetOperandType() != typeof(string))
		//		return name + "関数の2番目の引数の型が正しくありません";
		//	return null;
		//}
		public override long GetIntValue(ExpressionMediator exm, List<AExpression> arguments)
		{
			VariableTerm vToken = (VariableTerm)arguments[0];
			VariableCode varCode = vToken.Identifier.Code;
			string varname = "";
			#region EE_ERD
			if (arguments.Count > 2)
				varname = vToken.Identifier.Name + "@" + arguments[2].GetIntValue(exm);
			else
				varname = vToken.Identifier.Name;
			#endregion
			string key = arguments[1].GetStrValue(exm);
			#region EE_ERD
			// if (exm.VEvaluator.Constant.TryKeywordToInteger(out int ret, varCode, key, -1))
			if (exm.VEvaluator.Constant.TryKeywordToInteger(out int ret, varCode, key, -1, varname))
				#endregion
				return ret;
			else
				return -1;
		}
		public override bool UniqueRestructure(ExpressionMediator exm, List<AExpression> arguments)
		{
			arguments[1] = arguments[1].Restructure(exm);
			return arguments[1] is SingleTerm;
		}
	}

	private sealed class GetnumBMethod : FunctionMethod
	{
		public GetnumBMethod()
		{
			ReturnType = typeof(Int64);
			argumentTypeArray = new Type[] { typeof(string), typeof(string) };
			CanRestructure = true;
		}
		/*
		public override string CheckArgumentType(string name, IOperandTerm[] arguments)
		{
			string errStr = base.CheckArgumentType(name, arguments);
			if (errStr != null)
				return errStr;
			if (arguments[0] == null)
				return name + "関数の1番目の引数は省略できません";
			if (arguments[0] is SingleTerm)
			{
				string varName = ((SingleTerm)arguments[0]).Text;
				if (GlobalStatic.IdentifierDictionary.GetVariableToken(varName, null, true) == null)
					return name + "関数の1番目の引数が変数名ではありません";
			}
			return null;
		}
		*/
		public override Int64 GetIntValue(ExpressionMediator exm, List<AExpression> arguments)
		{
			VariableToken var = GlobalStatic.IdentifierDictionary.GetVariableToken(arguments[0].GetStrValue(exm), null, true);
			if (var == null)
				throw new CodeEE("GETNUMBの1番目の引数(\"" + arguments[0].GetStrValue(exm) + "\")が変数名ではありません");
			string key = arguments[1].GetStrValue(exm);
			#region EE_ERD
			//GETNUMBは使ってないのでテストしていない
			// if (exm.VEvaluator.Constant.TryKeywordToInteger(out int ret, var.Code, key, -1))
			if (exm.VEvaluator.Constant.TryKeywordToInteger(out int ret, var.Code, key, -1, arguments[0].GetStrValue(exm)))
			#endregion
				return ret;
			else
				return -1;
		}
	}

	private sealed class GetPalamLVMethod : FunctionMethod
	{
		public GetPalamLVMethod()
		{
			ReturnType = typeof(long);
			argumentTypeArray = [typeof(long), typeof(long)];
			CanRestructure = false;
		}
		//public override string CheckArgumentType(string name, IOperandTerm[] arguments)
		//{
		//	string errStr = base.CheckArgumentType(name, arguments);
		//	if (errStr != null)
		//		return errStr;
		//	if (arguments[0] == null)
		//		return name + "関数の1番目の引数は省略できません";
		//	return null;
		//}
		public override long GetIntValue(ExpressionMediator exm, List<AExpression> arguments)
		{
			long value = arguments[0].GetIntValue(exm);
			long maxLv = arguments[1].GetIntValue(exm);

			return exm.VEvaluator.getPalamLv(value, maxLv);
		}
	}

	private sealed class GetExpLVMethod : FunctionMethod
	{
		public GetExpLVMethod()
		{
			ReturnType = typeof(long);
			argumentTypeArray = [typeof(long), typeof(long)];
			CanRestructure = false;
		}
		//public override string CheckArgumentType(string name, IOperandTerm[] arguments)
		//{
		//	string errStr = base.CheckArgumentType(name, arguments);
		//	if (errStr != null)
		//		return errStr;
		//	if (arguments[0] == null)
		//		return name + "関数の1番目の引数は省略できません";
		//	return null;
		//}
		public override long GetIntValue(ExpressionMediator exm, List<AExpression> arguments)
		{
			long value = arguments[0].GetIntValue(exm);
			long maxLv = arguments[1].GetIntValue(exm);

			return exm.VEvaluator.getExpLv(value, maxLv);
		}
	}

	private sealed class FindElementMethod : FunctionMethod
	{
		public FindElementMethod(bool last)
		{
			ReturnType = typeof(long);
			// argumentTypeArray = null;
			argumentTypeArrayEx = [
					new ArgTypeList{ ArgTypes = { ArgType.RefAny1D | ArgType.AllowConstRef, ArgType.SameAsFirst, ArgType.Int, ArgType.Int, ArgType.Int }, OmitStart = 2 },
				];
			CanRestructure = true; //すべて定数項ならできるはず
			HasUniqueRestructure = true;
			isLast = last;
			funcName = isLast ? "FINDLASTELEMENT" : "FINDELEMENT";
		}

		readonly bool isLast;
		readonly string funcName;
		//public override string CheckArgumentType(string name, IOperandTerm[] arguments)
		//{
		//	if (arguments.Count < 2)
		//		return name + "関数には少なくとも2つの引数が必要です";
		//	if (arguments.Count > 5)
		//		return name + "関数の引数が多すぎます";
		//	if (arguments[0] == null)
		//		return name + "関数の1番目の引数は省略できません";
		//	if (!(arguments[0] is VariableTerm varToken))
		//		return name + "関数の1番目の引数が変数ではありません";
		//	if (varToken.Identifier.IsArray2D || varToken.Identifier.IsArray3D)
		//		return name + "関数は二重配列・三重配列には対応していません";
		//	if (!varToken.Identifier.IsArray1D)
		//		return name + "関数の1番目の引数が配列変数ではありません";
		//	Type baseType = arguments[0].GetOperandType();
		//	if (arguments[1] == null)
		//		return name + "関数の2番目の引数は省略できません";
		//	if (arguments[1].GetOperandType() != baseType)
		//		return name + "関数の2番目の引数の型が正しくありません";
		//	if ((arguments.Count >= 3) && (arguments[2] != null) && (arguments[2].GetOperandType() != typeof(Int64)))
		//		return name + "関数の3番目の引数の型が正しくありません";
		//	if ((arguments.Count >= 4) && (arguments[3] != null) && (arguments[3].GetOperandType() != typeof(Int64)))
		//		return name + "関数の4番目の引数の型が正しくありません";
		//	if ((arguments.Count >= 5) && (arguments[4] != null) && (arguments[4].GetOperandType() != typeof(Int64)))
		//		return name + "関数の5番目の引数の型が正しくありません";
		//	return null;
		//}

		public override long GetIntValue(ExpressionMediator exm, List<AExpression> arguments)
		{
			bool isExact = false;
			VariableTerm varTerm = (VariableTerm)arguments[0];

			long start = (arguments.Count > 2 && arguments[2] != null) ? arguments[2].GetIntValue(exm) : 0;
			long end = (arguments.Count > 3 && arguments[3] != null) ? arguments[3].GetIntValue(exm) : varTerm.GetLength();
			if (arguments.Count > 4 && arguments[4] != null)
				isExact = arguments[4].GetIntValue(exm) != 0;

			FixedVariableTerm p = varTerm.GetFixedVariableTerm(exm);
			p.IsArrayRangeValid(start, end, funcName, 3L, 4L);

			if (arguments[0].GetOperandType() == typeof(long))
			{
				long targetValue = arguments[1].GetIntValue(exm);
				return VariableEvaluator.FindElement(p, targetValue, start, end, isExact, isLast);
			}
			else
			{
				Regex targetString;
				try
				{
					targetString = RegexFactory.GetRegex(arguments[1].GetStrValue(exm));
				}
				catch (ArgumentException e)
				{
					// throw new CodeEE("第2引数が正規表現として不正です");
					throw new CodeEE(string.Format(trerror.InvalidRegexArg.Text, Name, 2, e.Message));
				}
				return VariableEvaluator.FindElement(p, targetString, start, end, isExact, isLast);
			}
		}


		public override bool UniqueRestructure(ExpressionMediator exm, List<AExpression> arguments)
		{
			arguments[0].Restructure(exm);
			VariableTerm varToken = arguments[0] as VariableTerm;
			bool isConst = varToken.Identifier.IsConst;
			for (int i = 1; i < arguments.Count; i++)
			{
				if (arguments[i] == null)
					continue;
				arguments[i] = arguments[i].Restructure(exm);
				if (isConst && !(arguments[i] is SingleTerm))
					isConst = false;
			}
			return isConst;
		}
	}

	private sealed class InRangeMethod : FunctionMethod
	{
		public InRangeMethod()
		{
			ReturnType = typeof(long);
			argumentTypeArray = [typeof(long), typeof(long), typeof(long)];
			CanRestructure = true;
		}
		public override long GetIntValue(ExpressionMediator exm, List<AExpression> arguments)
		{
			long value = arguments[0].GetIntValue(exm);
			long min = arguments[1].GetIntValue(exm);
			long max = arguments[2].GetIntValue(exm);
			return ((value >= min) && (value <= max)) ? 1L : 0L;
		}
	}

	private sealed class InRangeArrayMethod : FunctionMethod
	{
		public InRangeArrayMethod()
		{
			ReturnType = typeof(long);
			// argumentTypeArray = null;
			argumentTypeArrayEx = [
					new ArgTypeList{ ArgTypes = { ArgType.RefInt1D | ArgType.AllowConstRef, ArgType.Int, ArgType.Int, ArgType.Int, ArgType.Int }, OmitStart = 3 },
				];
			CanRestructure = false;
		}
		public InRangeArrayMethod(bool isChara)
		{
			ReturnType = typeof(long);
			// argumentTypeArray = null;
			argumentTypeArrayEx = [
					new ArgTypeList{ ArgTypes = { ArgType.CharacterData | ArgType.RefInt1D | ArgType.AllowConstRef, ArgType.Int, ArgType.Int, ArgType.Int, ArgType.Int }, OmitStart = 3 },
				];
			isCharaRange = isChara;
			CanRestructure = false;
		}
		private readonly bool isCharaRange;
		//public override string CheckArgumentType(string name, IOperandTerm[] arguments)
		//{
		//	if (arguments.Count < 2)
		//		return name + "関数には少なくとも2つの引数が必要です";
		//	if (arguments.Count > 6)
		//		return name + "関数の引数が多すぎます";
		//	if (arguments[0] == null)
		//		return name + "関数の1番目の引数は省略できません";
		//	if (!(arguments[0] is VariableTerm))
		//		return name + "関数の1番目の引数が変数ではありません";
		//	VariableTerm varToken = (VariableTerm)arguments[0];
		//	if (isCharaRange && !varToken.Identifier.IsCharacterData)
		//		return name + "関数の1番目の引数がキャラクタ変数ではありません";
		//	if (!isCharaRange && (varToken.Identifier.IsArray2D || varToken.Identifier.IsArray3D))
		//		return name + "関数は二重配列・三重配列には対応していません";
		//	if (!isCharaRange && !varToken.Identifier.IsArray1D)
		//		return name + "関数の1番目の引数が配列変数ではありません";
		//	if (!varToken.IsInteger)
		//		return name + "関数の1番目の引数が数値型変数ではありません";
		//	if (arguments[1] == null)
		//		return name + "関数の2番目の引数は省略できません";
		//	if (arguments[1].GetOperandType() != typeof(Int64))
		//		return name + "関数の2番目の引数が数値型ではありません";
		//	if (arguments[2] == null)
		//		return name + "関数の3番目の引数は省略できません";
		//	if (arguments[2].GetOperandType() != typeof(Int64))
		//		return name + "関数の3番目の引数が数値型ではありません";
		//	if ((arguments.Count >= 4) && (arguments[3] != null) && (arguments[3].GetOperandType() != typeof(Int64)))
		//		return name + "関数の4番目の引数の型が正しくありません";
		//	if ((arguments.Count >= 5) && (arguments[4] != null) && (arguments[4].GetOperandType() != typeof(Int64)))
		//		return name + "関数の5番目の引数の型が正しくありません";
		//	return null;
		//}
		public override long GetIntValue(ExpressionMediator exm, List<AExpression> arguments)
		{
			long min = arguments[1].GetIntValue(exm);
			long max = arguments[2].GetIntValue(exm);

			VariableTerm varTerm = arguments[0] as VariableTerm;
			long start = (arguments.Count > 3 && arguments[3] != null) ? arguments[3].GetIntValue(exm) : 0;
			long end = (arguments.Count > 4 && arguments[4] != null) ? arguments[4].GetIntValue(exm) : (isCharaRange ? exm.VEvaluator.CHARANUM : varTerm.GetLength());

			FixedVariableTerm p = varTerm.GetFixedVariableTerm(exm);

			if (!isCharaRange)
			{
				p.IsArrayRangeValid(start, end, "INRANGEARRAY", 4L, 5L);
				return VariableEvaluator.GetInRangeArray(p, min, max, start, end);
			}
			else
			{
				long charaNum = exm.VEvaluator.CHARANUM;
				if (start >= charaNum || start < 0 || end > charaNum || end < 0)
					// throw new CodeEE("INRANGECARRAY関数の範囲指定がキャラクタ配列の範囲を超えています(" + start.ToString() + "～" + end.ToString() + ")");
					throw new CodeEE(string.Format(trerror.CharacterRangeInvalid.Text, Name, start, end));
				return VariableEvaluator.GetInRangeArrayChara(p, min, max, start, end);
			}
		}
	}

	private sealed class ArrayMultiSortMethod : FunctionMethod
	{
		public ArrayMultiSortMethod()
		{
			ReturnType = typeof(long);
			// argumentTypeArray = null;
			argumentTypeArrayEx = [
					new ArgTypeList{ ArgTypes = { ArgType.RefAny1D, ArgType.RefAnyArray | ArgType.Variadic }, OmitStart = 1 },
				];
			CanRestructure = false;
			HasUniqueRestructure = true;
		}
		//public override string CheckArgumentType(string name, IOperandTerm[] arguments)
		//{
		//	if (arguments.Count < 2)
		//		return string.Format("{0}関数:少なくとも{1}の引数が必要です", name, 2);
		//	for (int i = 0; i < arguments.Count; i++)
		//	{
		//		if (arguments[i] == null)
		//			return string.Format("{0}関数:{1}番目の引数は省略できません", name, i + 1);
		//		if (!(arguments[i] is VariableTerm varTerm) || varTerm.Identifier.IsCalc || varTerm.Identifier.IsConst)
		//			return string.Format("{0}関数:{1}番目の引数が変数ではありません", name, i + 1);
		//		if (varTerm.Identifier.IsCharacterData)
		//			return string.Format("{0}関数:{1}番目の引数がキャラクタ変数です", name, i + 1);
		//		if (i == 0 && !varTerm.Identifier.IsArray1D)
		//			return string.Format("{0}関数:{1}番目の引数が一次元配列ではありません", name, i + 1);
		//		#region EM_私家版_ARRAYMSORT_三次元配列修正
		//		//if (!varTerm.Identifier.IsArray1D && !varTerm.Identifier.IsArray2D && !varTerm.Identifier.IsArray2D)
		//		if (!varTerm.Identifier.IsArray1D && !varTerm.Identifier.IsArray2D && !varTerm.Identifier.IsArray3D)
		//			return string.Format("{0}関数:{1}番目の引数が配列変数ではありません", name, i + 1);
		//		#endregion
		//	}
		//	return null;
		//}
		public override long GetIntValue(ExpressionMediator exm, List<AExpression> arguments)
		{
			VariableTerm varTerm = arguments[0] as VariableTerm;
			int[] sortedArray;
			if (varTerm.Identifier.IsInteger)
			{
				List<KeyValuePair<long, int>> sortList = [];
				long[] array = (long[])varTerm.Identifier.GetArray();
				for (int i = 0; i < array.Length; i++)
				{
					if (array[i] == 0)
						break;
					if (array[i] < long.MinValue || array[i] > long.MaxValue)
						return 0;
					sortList.Add(new KeyValuePair<long, int>(array[i], i));
				}
				//素ではintの範囲しか扱えないので一工夫
				sortList.Sort((a, b) => { return Math.Sign(a.Key - b.Key); });
				sortedArray = new int[sortList.Count];
				for (int i = 0; i < sortedArray.Length; i++)
					sortedArray[i] = sortList[i].Value;
			}
			else
			{
				List<KeyValuePair<string, int>> sortList = [];
				string[] array = (string[])varTerm.Identifier.GetArray();
				for (int i = 0; i < array.Length; i++)
				{
					if (string.IsNullOrEmpty(array[i]))
						#region EM_私家版_ARRAYMSORT_文字列配列処理修正
						//return 0;
						break;
					#endregion
					sortList.Add(new KeyValuePair<string, int>(array[i], i));
				}
				sortList.Sort((a, b) => { return a.Key.CompareTo(b.Key); });
				sortedArray = new int[sortList.Count];
				for (int i = 0; i < sortedArray.Length; i++)
					sortedArray[i] = sortList[i].Value;
			}
			foreach (VariableTerm term in arguments.Cast<VariableTerm>())//もう少し賢い方法はないものだろうか
			{
				if (term.Identifier.IsArray1D)
				{
					if (term.IsInteger)
					{
						var array = (long[])term.Identifier.GetArray();
						var clone = (long[])array.Clone();
						if (array.Length < sortedArray.Length)
							return 0;
						for (int i = 0; i < sortedArray.Length; i++)
							array[i] = clone[sortedArray[i]];
					}
					else
					{
						var array = (string[])term.Identifier.GetArray();
						var clone = (string[])array.Clone();
						if (array.Length < sortedArray.Length)
							return 0;
						for (int i = 0; i < sortedArray.Length; i++)
							array[i] = clone[sortedArray[i]];
					}
				}
				else if (term.Identifier.IsArray2D)
				{
					if (term.IsInteger)
					{
						var array = (long[,])term.Identifier.GetArray();
						var clone = (long[,])array.Clone();
						if (array.GetLength(0) < sortedArray.Length)
							return 0;
						for (int i = 0; i < sortedArray.Length; i++)
							for (int x = 0; x < array.GetLength(1); x++)
								array[i, x] = clone[sortedArray[i], x];
					}
					else
					{
						var array = (string[,])term.Identifier.GetArray();
						var clone = (string[,])array.Clone();
						if (array.GetLength(0) < sortedArray.Length)
							return 0;
						for (int i = 0; i < sortedArray.Length; i++)
							for (int x = 0; x < array.GetLength(1); x++)
								array[i, x] = clone[sortedArray[i], x];
					}
				}
				else if (term.Identifier.IsArray3D)
				{
					if (term.IsInteger)
					{
						var array = (long[,,])term.Identifier.GetArray();
						var clone = (long[,,])array.Clone();
						if (array.GetLength(0) < sortedArray.Length)
							return 0;
						for (int i = 0; i < sortedArray.Length; i++)
							for (int x = 0; x < array.GetLength(1); x++)
								for (int y = 0; y < array.GetLength(2); y++)
									array[i, x, y] = clone[sortedArray[i], x, y];
					}
					else
					{
						var array = (string[,,])term.Identifier.GetArray();
						var clone = (string[,,])array.Clone();
						if (array.GetLength(0) < sortedArray.Length)
							return 0;
						for (int i = 0; i < sortedArray.Length; i++)
							for (int x = 0; x < array.GetLength(1); x++)
								for (int y = 0; y < array.GetLength(2); y++)
									array[i, x, y] = clone[sortedArray[i], x, y];
					}
				}
				// else { throw new ExeEE("異常な配列"); }
				else { throw new ExeEE(trerror.AbnormalArray.Text); }
			}
			return 1;
		}
		public override bool UniqueRestructure(ExpressionMediator exm, List<AExpression> arguments)
		{
			for (int i = 0; i < arguments.Count; i++)
				arguments[i] = arguments[i].Restructure(exm);
			return false;
		}
	}
	#endregion

	#region 文字列操作系
	private sealed class StrlenMethod : FunctionMethod
	{
		public StrlenMethod()
		{
			ReturnType = typeof(long);
			argumentTypeArray = [typeof(string)];
			CanRestructure = true;
		}
		public override long GetIntValue(ExpressionMediator exm, List<AExpression> arguments)
		{
			string str = arguments[0].GetStrValue(exm);
			return LangManager.GetStrlenLang(str);
		}
	}

	private sealed class StrlenuMethod : FunctionMethod
	{
		public StrlenuMethod()
		{
			ReturnType = typeof(long);
			argumentTypeArray = [typeof(string)];
			CanRestructure = true;
		}
		public override long GetIntValue(ExpressionMediator exm, List<AExpression> arguments)
		{
			string str = arguments[0].GetStrValue(exm);
			return str.Length;
		}
	}

	private sealed class SubstringMethod : FunctionMethod
	{
		public SubstringMethod()
		{
			ReturnType = typeof(string);
			// argumentTypeArray = null;
			argumentTypeArrayEx = [
					new ArgTypeList{ ArgTypes = { ArgType.String, ArgType.Int, ArgType.Int}, OmitStart = 1 }
				];
			CanRestructure = true;
		}

		//public override string CheckArgumentType(string name, IOperandTerm[] arguments)
		//{
		//	//通常３つ、２つ省略可能で１～３の引数が必要。
		//	if (arguments.Count < 1)
		//		return name + "関数には少なくとも1つの引数が必要です";
		//	if (arguments.Count > 3)
		//		return name + "関数の引数が多すぎます";

		//	if (arguments[0] == null)
		//		return name + "関数の1番目の引数は省略できません";
		//	if (arguments[0].GetOperandType() != typeof(string))
		//		return name + "関数の1番目の引数の型が正しくありません";
		//	//2、３は省略可能
		//	if ((arguments.Count >= 2) && (arguments[1] != null) && (arguments[1].GetOperandType() != typeof(Int64)))
		//		return name + "関数の2番目の引数の型が正しくありません";
		//	if ((arguments.Count >= 3) && (arguments[2] != null) && (arguments[2].GetOperandType() != typeof(Int64)))
		//		return name + "関数の3番目の引数の型が正しくありません";
		//	return null;
		//}
		public override string GetStrValue(ExpressionMediator exm, List<AExpression> arguments)
		{
			string str = arguments[0].GetStrValue(exm);
			int start = 0;
			int length = -1;
			if ((arguments.Count >= 2) && (arguments[1] != null))
				start = (int)arguments[1].GetIntValue(exm);
			if ((arguments.Count >= 3) && (arguments[2] != null))
				length = (int)arguments[2].GetIntValue(exm);

			return LangManager.GetSubStringLang(str, start, length);
		}
	}

	private sealed class SubstringuMethod : FunctionMethod
	{
		public SubstringuMethod()
		{
			ReturnType = typeof(string);
			// argumentTypeArray = null;
			argumentTypeArrayEx = [
					new ArgTypeList{ ArgTypes = { ArgType.String, ArgType.Int, ArgType.Int}, OmitStart = 1 }
				];
			CanRestructure = true;
		}

		//public override string CheckArgumentType(string name, IOperandTerm[] arguments)
		//{
		//	//通常３つ、２つ省略可能で１～３の引数が必要。
		//	if (arguments.Count < 1)
		//		return name + "関数には少なくとも1つの引数が必要です";
		//	if (arguments.Count > 3)
		//		return name + "関数の引数が多すぎます";

		//	if (arguments[0] == null)
		//		return name + "関数の1番目の引数は省略できません";
		//	if (arguments[0].GetOperandType() != typeof(string))
		//		return name + "関数の1番目の引数の型が正しくありません";
		//	//2、３は省略可能
		//	if ((arguments.Count >= 2) && (arguments[1] != null) && (arguments[1].GetOperandType() != typeof(Int64)))
		//		return name + "関数の2番目の引数の型が正しくありません";
		//	if ((arguments.Count >= 3) && (arguments[2] != null) && (arguments[2].GetOperandType() != typeof(Int64)))
		//		return name + "関数の3番目の引数の型が正しくありません";
		//	return null;
		//}
		public override string GetStrValue(ExpressionMediator exm, List<AExpression> arguments)
		{
			string str = arguments[0].GetStrValue(exm);
			int start = 0;
			int length = -1;
			if ((arguments.Count >= 2) && (arguments[1] != null))
				start = (int)arguments[1].GetIntValue(exm);
			if ((arguments.Count >= 3) && (arguments[2] != null))
				length = (int)arguments[2].GetIntValue(exm);
			if ((start >= str.Length) || (length == 0))
				return "";
			if ((length < 0) || (length > str.Length))
				length = str.Length;
			if (start <= 0)
			{
				if (length == str.Length)
					return str;
				else
					start = 0;
			}
			if ((start + length) > str.Length)
				length = str.Length - start;

			return str.Substring(start, length);
		}
	}

	private sealed class StrfindMethod : FunctionMethod
	{
		public StrfindMethod(bool unicode)
		{
			ReturnType = typeof(long);
			argumentTypeArray = null;
			// argumentTypeArray = null;
			argumentTypeArrayEx = [
					new ArgTypeList{ ArgTypes = { ArgType.String, ArgType.String, ArgType.Int}, OmitStart = 2 }
				];
			CanRestructure = true;
			this.unicode = unicode;
		}

		readonly bool unicode;
		//public override string CheckArgumentType(string name, IOperandTerm[] arguments)
		//{
		//	//通常３つ、１つ省略可能で２～３の引数が必要。
		//	if (arguments.Count < 2)
		//		return name + "関数には少なくとも2つの引数が必要です";
		//	if (arguments.Count > 3)
		//		return name + "関数の引数が多すぎます";
		//	if (arguments[0] == null)
		//		return name + "関数の1番目の引数は省略できません";
		//	if (arguments[0].GetOperandType() != typeof(string))
		//		return name + "関数の1番目の引数の型が正しくありません";
		//	if (arguments[1] == null)
		//		return name + "関数の2番目の引数は省略できません";
		//	if (arguments[1].GetOperandType() != typeof(string))
		//		return name + "関数の2番目の引数の型が正しくありません";
		//	//3つ目は省略可能
		//	if ((arguments.Count >= 3) && (arguments[2] != null) && (arguments[2].GetOperandType() != typeof(Int64)))
		//		return name + "関数の3番目の引数の型が正しくありません";
		//	return null;
		//}
		public override long GetIntValue(ExpressionMediator exm, List<AExpression> arguments)
		{

			string target = arguments[0].GetStrValue(exm);
			string word = arguments[1].GetStrValue(exm);
			int UFTstart = 0;
			if ((arguments.Count >= 3) && (arguments[2] != null))
			{
				if (unicode)
				{
					UFTstart = (int)arguments[2].GetIntValue(exm);
				}
				else
				{
					UFTstart = LangManager.GetUFTIndex(target, (int)arguments[2].GetIntValue(exm));
				}
			}
			if (UFTstart < 0 || UFTstart >= target.Length)
				return -1;
			int index = target.IndexOf(word, UFTstart, StringComparison.Ordinal);
			if (index > 0 && !unicode)
			{
				string subStr = target.Substring(0, index);
				index = LangManager.GetStrlenLang(subStr);
			}
			return index;
		}
	}

	private sealed class StrCountMethod : FunctionMethod
	{
		public StrCountMethod()
		{
			ReturnType = typeof(long);
			argumentTypeArray = [typeof(string), typeof(string)];
			CanRestructure = true;
		}
		public override long GetIntValue(ExpressionMediator exm, List<AExpression> arguments)
		{
			Regex reg;
			try
			{
				reg = RegexFactory.GetRegex(arguments[1].GetStrValue(exm));
			}
			catch (ArgumentException e)
			{
				// throw new CodeEE("第2引数が正規表現として不正です：" + e.Message);
				throw new CodeEE(string.Format(trerror.InvalidRegexArg.Text, Name, 2, e.Message));
			}
			return reg.Matches(arguments[0].GetStrValue(exm)).Count;
		}
	}

	private sealed class ToStrMethod : FunctionMethod
	{
		public ToStrMethod()
		{
			ReturnType = typeof(string);
			// argumentTypeArray = null;
			argumentTypeArrayEx = [
					new ArgTypeList{ ArgTypes = { ArgType.Int, ArgType.String }, OmitStart = 1 }
				];
			CanRestructure = true;
		}

		//public override string CheckArgumentType(string name, IOperandTerm[] arguments)
		//{
		//	//通常2つ、1つ省略可能で1～2の引数が必要。
		//	if (arguments.Count < 1)
		//		return name + "関数には少なくとも1つの引数が必要です";
		//	if (arguments.Count > 2)
		//		return name + "関数の引数が多すぎます";
		//	if (arguments[0] == null)
		//		return name + "関数の1番目の引数は省略できません";
		//	if (arguments[0].GetOperandType() != typeof(Int64))
		//		return name + "関数の1番目の引数の型が正しくありません";
		//	if ((arguments.Count >= 2) && (arguments[1] != null) && (arguments[1].GetOperandType() != typeof(string)))
		//		return name + "関数の2番目の引数の型が正しくありません";
		//	return null;
		//}
		public override string GetStrValue(ExpressionMediator exm, List<AExpression> arguments)
		{
			long i = arguments[0].GetIntValue(exm);
			if ((arguments.Count < 2) || (arguments[1] == null))
				return i.ToString();
			string format = arguments[1].GetStrValue(exm);
			string ret;
			try
			{
				ret = i.ToString(format);
			}
			catch (FormatException)
			{
				// throw new CodeEE("TOSTR関数の書式指定が間違っています");
				throw new CodeEE(string.Format(trerror.InvalidFormat.Text, Name, 2));
			}
			return ret;
		}
	}

	private sealed class ToIntMethod : FunctionMethod
	{
		public ToIntMethod()
		{
			ReturnType = typeof(long);
			argumentTypeArray = [typeof(string)];
			CanRestructure = true;
		}

		public override long GetIntValue(ExpressionMediator exm, List<AExpression> arguments)
		{
			string str = arguments[0].GetStrValue(exm);
			if (str == null || string.IsNullOrEmpty(str))
				return 0;
			//全角文字が入ってるなら無条件で0を返す
			if (str.Length < LangManager.GetStrlenLang(str))
				return 0;
			CharStream st = new(str);
			if (!char.IsDigit(st.Current) && st.Current != '+' && st.Current != '-')
				return 0;
			else if ((st.Current == '+' || st.Current == '-') && !char.IsDigit(st.Next))
				return 0;
			long ret = LexicalAnalyzer.ReadInt64(st, true);
			if (!st.EOS)
			{
				if (st.Current == '.')
				{
					st.ShiftNext();
					while (!st.EOS)
					{
						if (!char.IsDigit(st.Current))
							return 0;
						st.ShiftNext();
					}
				}
				else
					return 0;
			}
			return ret;
		}
	}

	//TOUPPER等の処理を汎用化するためのenum
	enum StrFormType
	{
		Upper = 0,
		Lower = 1,
		Half = 2,
		Full = 3,
	};

	private sealed class StrChangeStyleMethod : FunctionMethod
	{
		readonly StrFormType strType;
		public StrChangeStyleMethod()
		{
			ReturnType = typeof(string);
			argumentTypeArray = [typeof(string)];
			strType = StrFormType.Upper;
			CanRestructure = true;
		}
		public StrChangeStyleMethod(StrFormType type)
		{
			ReturnType = typeof(string);
			argumentTypeArray = [typeof(string)];
			strType = type;
			CanRestructure = true;
		}
		public override string GetStrValue(ExpressionMediator exm, List<AExpression> arguments)
		{
			string str = arguments[0].GetStrValue(exm);
			if (str == null || string.IsNullOrEmpty(str))
				return "";
			switch (strType)
			{
				case StrFormType.Upper:
					return str.ToUpper();
				case StrFormType.Lower:
					return str.ToLower();
				case StrFormType.Half:
					return Microsoft.VisualBasic.Strings.StrConv(str, Microsoft.VisualBasic.VbStrConv.Narrow, Config.Language);
				case StrFormType.Full:
					return Microsoft.VisualBasic.Strings.StrConv(str, Microsoft.VisualBasic.VbStrConv.Wide, Config.Language);
			}
			return "";
		}
	}

	private sealed class LineIsEmptyMethod : FunctionMethod
	{
		public LineIsEmptyMethod()
		{
			ReturnType = typeof(long);
			argumentTypeArray = [];
			CanRestructure = false;
		}
		public override long GetIntValue(ExpressionMediator exm, List<AExpression> arguments)
		{
			return GlobalStatic.Console.EmptyLine ? 1L : 0L;
		}
	}

	#region EM_私家版_REPLACE拡張
	private sealed class ReplaceMethod : FunctionMethod
	{
		public ReplaceMethod()
		{
			ReturnType = typeof(string);
			// argumentTypeArray = new Type[] { typeof(string), typeof(string), typeof(string) };
			argumentTypeArrayEx = [
					new ArgTypeList{ ArgTypes = { ArgType.String, ArgType.String, ArgType.String, ArgType.Int }, OmitStart = 3 },
					new ArgTypeList{ ArgTypes = { ArgType.String, ArgType.String, ArgType.RefString1D | ArgType.AllowConstRef, ArgType.Int } },
				];
			HasUniqueRestructure = true;
			CanRestructure = false;
		}

		public override bool UniqueRestructure(ExpressionMediator exm, List<AExpression> arguments)
		{
			return arguments.Count < 4 || arguments[3].GetIntValue(exm) != 1;
		}
		//public override string CheckArgumentType(string name, IOperandTerm[] arguments)
		//{
		//	//通常2つ、1つ省略可能で1～2の引数が必要。
		//	if (arguments.Count < 3)
		//		return name + "関数には少なくとも3つの引数が必要です";
		//	if (arguments.Count > 4)
		//		return name + "関数の引数が多すぎます";
		//	for (int i = 0; i < 3; i++)
		//		if (arguments[i].GetOperandType() != typeof(string))
		//			return string.Format("{0}関数:{1}番目の引数が文字列ではありません", name, i + 1);
		//	if (arguments.Count == 4 && arguments[3].GetOperandType() != typeof(Int64))
		//		return string.Format("{0}関数:4番目の引数が整数ではありません", name);
		//	return null;
		//}
		public override string GetStrValue(ExpressionMediator exm, List<AExpression> arguments)
		{
			string baseString = arguments[0].GetStrValue(exm);
			Regex reg = null;
			int type = arguments.Count == 4 ? (int)arguments[3].GetIntValue(exm) : 0;
			if (type != 2)
			{
				try
				{
					reg = RegexFactory.GetRegex(arguments[1].GetStrValue(exm));
				}
				catch (ArgumentException e)
				{
					// throw new CodeEE("第２引数が正規表現として不正です：" + e.Message);
					throw new CodeEE(string.Format(trerror.InvalidRegexArg.Text, Name, 2, e.Message));
				}
			}
			if (arguments.Count == 4)
			{
				switch (type)
				{
					case 1:
						{
							if (!(arguments[2] is VariableTerm varTerm) || varTerm.Identifier.IsCalc || !varTerm.Identifier.IsArray1D || !varTerm.Identifier.IsString || varTerm.Identifier.IsConst)
								throw new CodeEE(string.Format(trerror.ArgIsNotNDStrArray.Text, Name, 3, 1));
							var items = (arguments[2] as VariableTerm).Identifier.GetArray() as string[];
							int idx = 0;
							return reg.Replace(baseString, (Match match) =>
							{
								if (idx < items.Length)
								{
									return items[idx++];
								}
								return string.Empty;
							});
						}
					case 2:
						{
							// 正規表現を使わず
							return baseString.Replace(arguments[1].GetStrValue(exm), arguments[2].GetStrValue(exm));
						}
				}
			}
			// type == 0 or > 2 or omitted.
			return reg.Replace(baseString, arguments[2].GetStrValue(exm));
		}
	}
	#endregion

	private sealed class UnicodeMethod : FunctionMethod
	{
		public UnicodeMethod()
		{
			ReturnType = typeof(string);
			argumentTypeArray = [typeof(long)];
			CanRestructure = true;
		}
		public override string GetStrValue(ExpressionMediator exm, List<AExpression> arguments)
		{
			long i = arguments[0].GetIntValue(exm);
			if ((i < 0) || (i > 0xFFFF))
				// throw new CodeEE("UNICODE関数に範囲外の値(" + i.ToString() + ")が渡されました");
				throw new CodeEE(string.Format(trerror.ArgIsOutOfRange.Text, Name, 1, i, 0, 0xFFFF));
			//改行関係以外の制御文字は警告扱いに変更
			//とはいえ、改行以外の制御文字を意図的に渡すのはそもそもコーディングに問題がありすぎるので、エラーでもいい気はする
			if ((i < 0x001F && i != 0x000A && i != 0x000D) || (i >= 0x007F && i <= 0x009F))
			{
				//コード実行中の場合
				if (GlobalStatic.Process.getCurrentLine != null)
					// GlobalStatic.Console.PrintSystemLine("注意:" + GlobalStatic.Process.getCurrentLine.Position.Value.Filename + "の" + GlobalStatic.Process.getCurrentLine.Position.Value.LineNo.ToString() + "行目でUNICODE関数に制御文字に対応する値(0x" + String.Format("{0:X}", i) + ")が渡されました");
					GlobalStatic.Console.PrintSystemLine(string.Format(trerror.WarnPrefix.Text,
						GlobalStatic.Process.getCurrentLine.Position.Value.Filename,
						GlobalStatic.Process.getCurrentLine.Position.Value.LineNo,
						string.Format(trerror.InvalidUnicode.Text, Name, i)));
				else
					//ParserMediator.Warn("UNICODE関数に制御文字に対応する値(0x" + String.Format("{0:X}", i) + ")が渡されました", GlobalStatic.Process.scaningLine, 1, false, false, null);
					ParserMediator.Warn(string.Format(trerror.InvalidUnicode.Text, Name, i), GlobalStatic.Process.scaningLine, 1, false, false, null);
				return "";
			}
			string s = new(new char[] { (char)i });

			return s;
		}
	}

	private sealed class UnicodeByteMethod : FunctionMethod
	{
		public UnicodeByteMethod()
		{
			ReturnType = typeof(long);
			argumentTypeArray = [typeof(string)];
			CanRestructure = true;
		}
		public override long GetIntValue(ExpressionMediator exm, List<AExpression> arguments)
		{
			string target = arguments[0].GetStrValue(exm);
			int length = Encoding.UTF32.GetEncoder().GetByteCount(target.ToCharArray(), 0, target.Length, false);
			byte[] bytes = new byte[length];
			Encoding.UTF32.GetEncoder().GetBytes(target.ToCharArray(), 0, target.Length, bytes, 0, false);
			long i = BitConverter.ToInt32(bytes, 0);

			return i;
		}
	}

	private sealed class ConvertIntMethod : FunctionMethod
	{
		public ConvertIntMethod()
		{
			ReturnType = typeof(string);
			argumentTypeArray = [typeof(long), typeof(long)];
			CanRestructure = true;
		}
		public override string GetStrValue(ExpressionMediator exm, List<AExpression> arguments)
		{
			long toBase = arguments[1].GetIntValue(exm);
			if ((toBase != 2) && (toBase != 8) && (toBase != 10) && (toBase != 16))
				// new CodeEE("CONVERT関数の第２引数は2, 8, 10, 16のいずれかでなければなりません");
				throw new CodeEE(string.Format(trerror.ArgShouldBeSpecificValue.Text, Name, 2, "2, 8, 10, 16"));
			return Convert.ToString(arguments[0].GetIntValue(exm), (int)toBase);
		}
	}

	private sealed class IsNumericMethod : FunctionMethod
	{
		public IsNumericMethod()
		{
			ReturnType = typeof(long);
			argumentTypeArray = [typeof(string)];
			CanRestructure = true;
		}
		public override long GetIntValue(ExpressionMediator exm, List<AExpression> arguments)
		{
			string baseStr = arguments[0].GetStrValue(exm);

			//全角文字があるなら数値ではない
			if (baseStr.Length < LangManager.GetStrlenLang(baseStr))
				return 0;
			CharStream st = new(baseStr);
			if (!char.IsDigit(st.Current) && st.Current != '+' && st.Current != '-')
				return 0;
			else if ((st.Current == '+' || st.Current == '-') && !char.IsDigit(st.Next))
				return 0;
			if (!LexicalAnalyzer.NumericCheck(st))
				return (0);
			if (!st.EOS)
			{
				if (st.Current == '.')
				{
					st.ShiftNext();
					while (!st.EOS)
					{
						if (!char.IsDigit(st.Current))
							return 0;
						st.ShiftNext();
					}
				}
				else
					return 0;
			}
			return 1;
		}
	}

	private sealed class EscapeMethod : FunctionMethod
	{
		public EscapeMethod()
		{
			ReturnType = typeof(string);
			argumentTypeArray = [typeof(string)];
			CanRestructure = true;
		}
		public override string GetStrValue(ExpressionMediator exm, List<AExpression> arguments)
		{
			return Regex.Escape(arguments[0].GetStrValue(exm));
		}
	}

	private sealed class EncodeToUniMethod : FunctionMethod
	{
		public EncodeToUniMethod()
		{
			ReturnType = typeof(long);
			// argumentTypeArray = new Type[] { null };
			argumentTypeArrayEx = [
					new ArgTypeList{ ArgTypes = { ArgType.String, ArgType.Int }, OmitStart = 1 },
				];
			CanRestructure = true;
		}
		//public override string CheckArgumentType(string name, IOperandTerm[] arguments)
		//{
		//	//通常2つ、1つ省略可能で1～2の引数が必要。
		//	if (arguments.Count < 1)
		//		return name + "関数には少なくとも1つの引数が必要です";
		//	if (arguments.Count > 2)
		//		return name + "関数の引数が多すぎます";
		//	if (arguments[0] == null)
		//		return name + "関数の1番目の引数は省略できません";
		//	if (arguments[0].GetOperandType() != typeof(string))
		//		return name + "関数の1番目の引数の型が正しくありません";
		//	if ((arguments.Count >= 2) && (arguments[1] != null) && (arguments[1].GetOperandType() != typeof(Int64)))
		//		return name + "関数の2番目の引数の型が正しくありません";
		//	return null;
		//}
		public override long GetIntValue(ExpressionMediator exm, List<AExpression> arguments)
		{
			string baseStr = arguments[0].GetStrValue(exm);
			if (baseStr.Length == 0)
				return -1;
			long position = (arguments.Count > 1 && arguments[1] != null) ? arguments[1].GetIntValue(exm) : 0;
			if (position < 0)
				// throw new CodeEE("ENCOIDETOUNI関数の第２引数(" + position.ToString() + ")が負の値です");
				throw new CodeEE(string.Format(trerror.ArgIsNegative.Text, Name, 2, position));
			if (position >= baseStr.Length)
				// throw new CodeEE("ENCOIDETOUNI関数の第２引数(" + position.ToString() + ")が第１引数の文字列(" + baseStr + ")の文字数を超えています");
				throw new CodeEE(string.Format(trerror.EncodeToUni2ndArgError.Text, Name, position, baseStr));
			return char.ConvertToUtf32(baseStr, (int)position);
		}
	}

	public sealed class CharAtMethod : FunctionMethod
	{
		public CharAtMethod()
		{
			ReturnType = typeof(string);
			argumentTypeArray = [typeof(string), typeof(long)];
			CanRestructure = true;
		}
		public override string GetStrValue(ExpressionMediator exm, List<AExpression> arguments)
		{
			string str = arguments[0].GetStrValue(exm);
			long pos = arguments[1].GetIntValue(exm);
			if (pos < 0 || pos >= str.Length)
				return "";
			return str[(int)pos].ToString();
		}
	}

	public sealed class GetLineStrMethod : FunctionMethod
	{
		public GetLineStrMethod()
		{
			ReturnType = typeof(string);
			argumentTypeArray = [typeof(string)];
			CanRestructure = true;
		}
		public override string GetStrValue(ExpressionMediator exm, List<AExpression> arguments)
		{
			string str = arguments[0].GetStrValue(exm);
			if (string.IsNullOrEmpty(str))
				// throw new CodeEE("GETLINESTR関数の引数が空文字列です");
				throw new CodeEE(string.Format(trerror.ArgIsEmptyString.Text, Name, 1));
			return exm.Console.getStBar(str);
		}
	}

	public sealed class StrFormMethod : FunctionMethod
	{
		public StrFormMethod()
		{
			ReturnType = typeof(string);
			argumentTypeArray = [typeof(string)];
			HasUniqueRestructure = true;
			CanRestructure = true;
		}
		public override string GetStrValue(ExpressionMediator exm, List<AExpression> arguments)
		{
			string str = arguments[0].GetStrValue(exm);
			string destStr;
			try
			{
				StrFormWord wt = LexicalAnalyzer.AnalyseFormattedString(new CharStream(str), FormStrEndWith.EoL, false);
				StrForm strForm = StrForm.FromWordToken(wt);
				destStr = strForm.GetString(exm);
			}
			catch (CodeEE e)
			{
				// throw new CodeEE("STRFORM関数:文字列\"" + str + "\"の展開エラー:" + e.Message);
				throw new CodeEE(string.Format(trerror.InvalidFormString.Text, Name, str, e.Message));
			}
			catch
			{
				// throw new CodeEE("STRFORM関数:文字列\"" + str+ "\"の展開処理中にエラーが発生しました");
				throw new CodeEE(string.Format(trerror.UnexectedFormStringErr.Text, Name, str));
			}
			return destStr;
		}
		public override bool UniqueRestructure(ExpressionMediator exm, List<AExpression> arguments)
		{
			arguments[0].Restructure(exm);
			//引数が文字列式等ならお手上げなので諦める
			if (!(arguments[0] is SingleTerm) && !(arguments[0] is VariableTerm))
				return false;
			//引数が確定値でない文字列変数なら無条件で不可（結果が可変なため）
			if ((arguments[0] is VariableTerm) && !((VariableTerm)arguments[0]).Identifier.IsConst)
				return false;
			string str = arguments[0].GetStrValue(exm);
			try
			{
				StrFormWord wt = LexicalAnalyzer.AnalyseFormattedString(new CharStream(str), FormStrEndWith.EoL, false);
				StrForm strForm = StrForm.FromWordToken(wt);
				if (!strForm.IsConst)
					return false;
			}
			catch
			{
				//パースできないのはエラーがあるかここではわからないからとりあえず考えない
				return false;
			}
			return true;
		}
	}

	public sealed class JoinMethod : FunctionMethod
	{
		public JoinMethod()
		{
			ReturnType = typeof(string);
			// argumentTypeArray = null;
			argumentTypeArrayEx = [
					new ArgTypeList{ ArgTypes = { ArgType.RefAnyArray | ArgType.AllowConstRef, ArgType.String, ArgType.Int, ArgType.Int }, OmitStart = 1 },
				];
			HasUniqueRestructure = true;
			CanRestructure = true;
		}
		//public override string CheckArgumentType(string name, IOperandTerm[] arguments)
		//{
		//	if (arguments.Count < 1)
		//		return name + "関数には少なくとも1つの引数が必要です";
		//	if (arguments.Count > 4)
		//		return name + "関数の引数が多すぎます";
		//	if (arguments[0] == null)
		//		return name + "関数の1番目の引数は省略できません";
		//	if (!(arguments[0] is VariableTerm))
		//		return name + "関数の1番目の引数が変数ではありません";
		//	VariableTerm varToken = (VariableTerm)arguments[0];
		//	if (!varToken.Identifier.IsArray1D && !varToken.Identifier.IsArray2D && !varToken.Identifier.IsArray3D)
		//		return name + "関数の1番目の引数が配列変数ではありません";
		//	if (arguments.Count == 1)
		//		return null;
		//	if ((arguments[1] != null) && (arguments[1].GetOperandType() != typeof(string)))
		//		return name + "関数の2番目の変数が文字列ではありません";
		//	if (arguments.Count == 2)
		//		return null;
		//	if ((arguments[2] != null) && (arguments[2].GetOperandType() != typeof(Int64)))
		//		return name + "関数の3番目の変数が数値ではありません";
		//	if (arguments.Count == 3)
		//		return null;
		//	if ((arguments[3] != null) && (arguments[3].GetOperandType() != typeof(Int64)))
		//		return name + "関数の4番目の変数が数値ではありません";
		//	return null;
		//}
		public override string GetStrValue(ExpressionMediator exm, List<AExpression> arguments)
		{
			VariableTerm varTerm = (VariableTerm)arguments[0];
			string delimiter = (arguments.Count >= 2 && arguments[1] != null) ? arguments[1].GetStrValue(exm) : ",";
			long index1 = (arguments.Count >= 3 && arguments[2] != null) ? arguments[2].GetIntValue(exm) : 0;
			long index2 = (arguments.Count == 4 && arguments[3] != null) ? arguments[3].GetIntValue(exm) : varTerm.GetLastLength() - index1;

			FixedVariableTerm p = varTerm.GetFixedVariableTerm(exm);

			if (index2 < 0)
				// throw new CodeEE("STRJOINの第4引数(" + index2.ToString()+ ")が負の値になっています");
				throw new CodeEE(string.Format(trerror.ArgIsNegative.Text, Name, 4, index2));

			p.IsArrayRangeValid(index1, index1 + index2, "STRJOIN", 2L, 3L);
			return VariableEvaluator.GetJoinedStr(p, delimiter, index1, index2);
		}
		public override bool UniqueRestructure(ExpressionMediator exm, List<AExpression> arguments)
		{
			//第1変数は変数名なので、定数文字列変数だと事故が起こるので独自対応
			VariableTerm varTerm = (VariableTerm)arguments[0];
			bool canRerstructure = varTerm.Identifier.IsConst;
			for (int i = 1; i < arguments.Count; i++)
			{
				if (arguments[i] == null)
					continue;
				arguments[i] = arguments[i].Restructure(exm);
				canRerstructure &= arguments[i] is SingleTerm;
			}
			return canRerstructure;
		}
	}

	public sealed class GetConfigMethod : FunctionMethod
	{
		public GetConfigMethod(bool typeisInt)
		{
			if (typeisInt)
			{
				funcname = "GETCONFIG";
				ReturnType = typeof(long);
			}
			else
			{
				funcname = "GETCONFIGS";
				ReturnType = typeof(string);
			}
			argumentTypeArray = [typeof(string)];
			CanRestructure = true;
		}
		private readonly string funcname;
		private SingleTerm GetSingleTerm(ExpressionMediator exm, List<AExpression> arguments)
		{
			string str = arguments[0].GetStrValue(exm);
			if (str == null || str.Length == 0)
				// throw new CodeEE(funcname + "関数に空文字列が渡されました");
				throw new CodeEE(string.Format(trerror.ArgIsEmptyString.Text, Name, 1));
			string errMes = null;
			SingleTerm term = ConfigData.GetConfigValueInERB(str, ref errMes);
			if (errMes != null)
				// throw new CodeEE(funcname + "関数:" + errMes);
				throw new CodeEE(errMes);
			return term;
		}
		public override long GetIntValue(ExpressionMediator exm, List<AExpression> arguments)
		{
			if (ReturnType != typeof(long))
				throw new ExeEE(funcname + "関数:不正な呼び出し");
			SingleTerm term = GetSingleTerm(exm, arguments);
			if (term is not SingleLongTerm singleLongTerm)
				// throw new CodeEE(funcname + "関数:型が違います（GETCONFIGS関数を使用してください）");
				throw new CodeEE(string.Format(trerror.InvalidType.Text, Name, "GETCONFIGS"));
			return singleLongTerm.Int;
		}
		public override string GetStrValue(ExpressionMediator exm, List<AExpression> arguments)
		{
			if (ReturnType != typeof(string))
				throw new ExeEE(funcname + "関数:不正な呼び出し");
			SingleTerm term = GetSingleTerm(exm, arguments);
			if (term is not SingleStrTerm singleStrTerm)
				// throw new CodeEE(funcname + "関数:型が違います（GETCONFIG関数を使用してください）");
				throw new CodeEE(string.Format(trerror.InvalidType.Text, Name, "GETCONFIG"));
			return singleStrTerm.Str;
		}
	}
	#endregion
	}
