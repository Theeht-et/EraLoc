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
	#region EM_私家版_追加関数
	private sealed class HtmlStringLenMethod : FunctionMethod
	{
		public HtmlStringLenMethod()
		{
			ReturnType = typeof(long);
			argumentTypeArrayEx = [
					new ArgTypeList{ ArgTypes = { ArgType.String, ArgType.Int}, OmitStart = 1 }
				];
			CanRestructure = true;
		}
		public override long GetIntValue(ExpressionMediator exm, List<AExpression> arguments)
		{
			int len = HtmlManager.HtmlLength(arguments[0].GetStrValue(exm));
			if (arguments.Count == 1 || arguments[1].GetIntValue(exm) == 0)
			{
				if (len >= 0)
					return 2 * len / Config.FontSize + ((2 * len % Config.FontSize != 0) ? 1 : 0);
				else
					return 2 * len / Config.FontSize - ((2 * len % Config.FontSize != 0) ? 1 : 0);
			}
			return len;
		}
	}
	private sealed class XmlGetMethod : FunctionMethod
	{
		public XmlGetMethod()
		{
			ReturnType = typeof(long);
			argumentTypeArrayEx = [
					new ArgTypeList{ ArgTypes = { ArgType.Any, ArgType.String, ArgType.Int, ArgType.Int}, OmitStart = 2 },
					new ArgTypeList{ ArgTypes = { ArgType.Any, ArgType.String, ArgType.RefString1D, ArgType.Int}, OmitStart = 3 },
				];
			CanRestructure = false;
		}
		public XmlGetMethod(bool byname) : this()
		{
			byName = byname;
			argumentTypeArrayEx = [
					new ArgTypeList{ ArgTypes = { ArgType.Any, ArgType.String, ArgType.Int, ArgType.Int}, OmitStart = 2 },
					new ArgTypeList{ ArgTypes = { ArgType.Any, ArgType.String, ArgType.RefString1D, ArgType.Int}, OmitStart = 3 },
				];
		}
		private bool byName;
		private static void OutPutNode(XmlNode node, string[] array, int i, long style)
		{
			switch (style)
			{
				case 1: array[i] = node.InnerText; break;
				case 2: array[i] = node.InnerXml; break;
				case 3: array[i] = node.OuterXml; break;
				case 4: array[i] = node.Name; break;
				default: array[i] = node.Value; break;
			}
		}
		public override long GetIntValue(ExpressionMediator exm, List<AExpression> arguments)
		{
			XmlDocument doc = null;
			XmlNodeList nodes = null;
			if (arguments[0].GetOperandType() == typeof(long) || (byName && arguments[0].GetOperandType() == typeof(string)))
			{
				var idx = arguments[0].GetOperandType() == typeof(string) ? arguments[0].GetStrValue(exm) : arguments[0].GetIntValue(exm).ToString();
				var dict = exm.VEvaluator.VariableData.DataXmlDocument;
				if (dict.ContainsKey(idx)) doc = dict[idx];
				else return -1;
			}
			else
			{
				doc = new XmlDocument();
				var xml = arguments[0].GetStrValue(exm);
				try
				{
					doc.LoadXml(xml);
				}
				catch (XmlException e)
				{
					throw new CodeEE(string.Format(trerror.XmlGetError.Text, xml, e.Message));
				}
			}
			string path = arguments[1].GetStrValue(exm);
			try
			{
				nodes = doc.SelectNodes(path);
			}
			catch (System.Xml.XPath.XPathException e)
			{
				throw new CodeEE(string.Format(trerror.XmlGetPathError.Text, path, e.Message));
			}
			long outputStyle = arguments.Count == 4 ? arguments[3].GetIntValue(exm) : 0;

			if (arguments.Count >= 3)
			{
				if (arguments[2].GetOperandType() == typeof(long) && arguments[2].GetIntValue(exm) != 0)
				{
					for (int i = 0; i < Math.Min(nodes.Count, exm.VEvaluator.RESULTS_ARRAY.Length); i++)
						OutPutNode(nodes[i], exm.VEvaluator.RESULTS_ARRAY, i, outputStyle);
				}
				else
				{
					var arr = (arguments[2] as VariableTerm).Identifier.GetArray() as string[];
					for (int i = 0; i < Math.Min(nodes.Count, arr.Length); i++)
						OutPutNode(nodes[i], arr, i, outputStyle);
				}
			}
			return nodes.Count;
		}
	}
	private sealed class IsDefinedMethod : FunctionMethod
	{
		public IsDefinedMethod()
		{
			ReturnType = typeof(long);
			argumentTypeArray = [typeof(string)];
			CanRestructure = true;
		}

		public override long GetIntValue(ExpressionMediator exm, List<AExpression> arguments)
		{
			return (GlobalStatic.IdentifierDictionary.GetMacro(arguments[0].GetStrValue(exm)) != null) ? 1 : 0;
		}
	}
	private sealed class EnumNameMethod : FunctionMethod
	{
		public enum EType
		{
			Function,
			Variable,
			Macro
		}
		public enum EAction
		{
			BeginsWith,
			EndsWith,
			With
		}
		private EType type;
		private EAction action;
		public EnumNameMethod(EType type, EAction act)
		{
			ReturnType = typeof(long);
			CanRestructure = false;
			argumentTypeArrayEx = [
					new ArgTypeList{ ArgTypes = { ArgType.String, ArgType.RefString1D }, OmitStart = 1 },
				];
			this.type = type;
			action = act;
		}
		public override long GetIntValue(ExpressionMediator exm, List<AExpression> arguments)
		{
			string arg = arguments[0].GetStrValue(exm).ToUpper();
			string[] array = null;
			switch (type)
			{
				case EType.Function:
					array = GlobalStatic.Process.LabelDictionary.NoneventKeys;
					break;
				case EType.Variable:
					array = GlobalStatic.IdentifierDictionary.VarKeys;
					break;
				case EType.Macro:
					array = GlobalStatic.IdentifierDictionary.MacroKeys;
					break;
			}
			List<string> strs = [];
			if (arg.Length > 0)
				foreach (string item in array)
				{
					if (item.Length < arg.Length) continue;
					switch (action)
					{
						case EAction.BeginsWith:
							if (item.ToUpper().IndexOf(arg, StringComparison.Ordinal) == 0) strs.Add(item);
							break;
						case EAction.EndsWith:
							if (item.ToUpper().LastIndexOf(arg, StringComparison.Ordinal) == item.Length - arg.Length) strs.Add(item);
							break;
						case EAction.With:
							if (item.ToUpper().IndexOf(arg, StringComparison.Ordinal) >= 0) strs.Add(item);
							break;
					}
				}
			// strs.Sort();
			string[] output;
			if (arguments.Count == 2)
				output = (arguments[1] as VariableTerm).Identifier.GetArray() as string[];
			else
				output = exm.VEvaluator.RESULTS_ARRAY;
			string[] ret = strs.ToArray();
			int outputlength = Math.Min(output.Length, ret.Length);
			Array.Copy(ret, output, outputlength);
			return outputlength;
		}
	}
	private sealed class EnumFilesMethod : FunctionMethod
	{
		public EnumFilesMethod()
		{
			ReturnType = typeof(long);
			argumentTypeArrayEx = [
					new ArgTypeList{ ArgTypes = { ArgType.String, ArgType.String, ArgType.Int, ArgType.RefString1D }, OmitStart = 1 },
				];
			CanRestructure = false;
		}
		public override long GetIntValue(ExpressionMediator exm, List<AExpression> arguments)
		{
			var dir = Utils.GetValidPath(arguments[0].GetStrValue(exm));
			if (dir == null || !Directory.Exists(dir)) return -1;
			var pattern = arguments.Count > 1 ? arguments[1].GetStrValue(exm) : "*";
			var option = arguments.Count > 2
				? (arguments[2].GetIntValue(exm) == 0 ? SearchOption.TopDirectoryOnly : SearchOption.AllDirectories)
				: SearchOption.TopDirectoryOnly;
			string[] files;
			try
			{
				files = Directory.EnumerateFiles(dir, pattern, option).ToArray();
				for (int i = 0; i < files.Length; i++)
				{
					files[i] = Path.GetRelativePath(Program.ExeDir, files[i]);
				}

			}
			catch
			{
				return -1;
			}
			string[] output;
			if (arguments.Count == 4)
				output = (arguments[3] as VariableTerm).Identifier.GetArray() as string[];
			else
				output = exm.VEvaluator.RESULTS_ARRAY;
			var ret = Math.Min(files.Length, output.Length);
			Array.Copy(files, output, ret);
			return ret;
		}
	}
	private sealed class GetVarMethod : FunctionMethod
	{
		public GetVarMethod()
		{
			ReturnType = typeof(long);
			argumentTypeArray = [typeof(string)];
			CanRestructure = false;
		}

		public override long GetIntValue(ExpressionMediator exm, List<AExpression> arguments)
		{
			string name = arguments[0].GetStrValue(exm);
			WordCollection wc = LexicalAnalyzer.Analyse(new CharStream(arguments[0].GetStrValue(exm)), LexEndWith.EoL, LexAnalyzeFlag.None);
			AExpression term = ExpressionParser.ReduceExpressionTerm(wc, TermEndWith.EoL);

			if (term is VariableTerm)
			{
				VariableTerm var = (VariableTerm)term;

				if (var.Identifier == null)
					throw new CodeEE(string.Format(trerror.IsNotVar.Text, name));
				if (!var.IsInteger)
					throw new CodeEE(string.Format(trerror.IsNotInt.Text, name));
				return var.GetIntValue(exm);
			}
			else
				throw new CodeEE(string.Format(trerror.IsNotVar.Text, name));
		}
	}
	private sealed class GetVarsMethod : FunctionMethod
	{
		public GetVarsMethod()
		{
			ReturnType = typeof(string);
			argumentTypeArray = [typeof(string)];
			CanRestructure = false;
		}
		public override string GetStrValue(ExpressionMediator exm, List<AExpression> arguments)
		{
			string name = arguments[0].GetStrValue(exm);
			WordCollection wc = LexicalAnalyzer.Analyse(new CharStream(arguments[0].GetStrValue(exm)), LexEndWith.EoL, LexAnalyzeFlag.None);
			AExpression term = ExpressionParser.ReduceExpressionTerm(wc, TermEndWith.EoL);

			if (term is VariableTerm)
			{
				VariableTerm var = (VariableTerm)term;

				if (var.Identifier == null)
					throw new CodeEE(string.Format(trerror.IsNotVar.Text, name));
				if (!var.IsString)
					throw new CodeEE(string.Format(trerror.IsNotStr.Text, name));
				return var.GetStrValue(exm);
			}
			else
				throw new CodeEE(string.Format(trerror.IsNotVar.Text, name));
		}
	}
	private sealed class ExistVarMethod : FunctionMethod
	{
		public ExistVarMethod()
		{
			ReturnType = typeof(long);
			argumentTypeArray = [typeof(string)];
			CanRestructure = true;
		}

		public override long GetIntValue(ExpressionMediator exm, List<AExpression> arguments)
		{
			VariableToken token = GlobalStatic.IdentifierDictionary.GetVariableToken(arguments[0].GetStrValue(exm), null, true);
			if (token != null)
			{
				long res = 0;
				if (token.IsInteger) res |= 1;
				if (token.IsString) res |= 2;
				if (token.IsConst) res |= 4;
				if (token.IsArray2D) res |= 8;
				if (token.IsArray3D) res |= 16;
				return res;
			}
			return 0;
		}
	}
	private sealed class ArrayMultiSortExMethod : FunctionMethod
	{
		public ArrayMultiSortExMethod()
		{
			ReturnType = typeof(long);
			argumentTypeArrayEx = [
					new ArgTypeList{ ArgTypes = { ArgType.String, ArgType.RefString1D, ArgType.Int, ArgType.Int | ArgType.DisallowVoid }, OmitStart = 2 },
					new ArgTypeList{ ArgTypes = { ArgType.RefInt1D, ArgType.RefString1D, ArgType.Int, ArgType.Int | ArgType.DisallowVoid }, OmitStart = 2 },
				];
			CanRestructure = false;
		}
		private string CheckVariableTerm(AExpression arg, string v)
		{
			var vname = v == null ? trerror.FirstArg.Text : v;
			if (!(arg is VariableTerm varTerm) || varTerm.Identifier.IsCalc || varTerm.Identifier.IsConst)
				return string.Format(trerror.NotVarFunc.Text, Name, vname);
			if (v == null && !varTerm.Identifier.IsArray1D)
				return string.Format(trerror.Not1DFuncArg.Text, Name, "1");
			if (varTerm.Identifier.IsCharacterData)
				return string.Format(trerror.IsCharaVarFunc.Text, Name, vname);
			if (!varTerm.Identifier.IsArray1D && !varTerm.Identifier.IsArray2D && !varTerm.Identifier.IsArray3D)
				return string.Format(trerror.NotDimVarFunc.Text, Name, vname);
			return null;
		}
		private VariableTerm GetConvertedTerm(ExpressionMediator exm, string name)
		{
			WordCollection wc = LexicalAnalyzer.Analyse(new CharStream(name), LexEndWith.EoL, LexAnalyzeFlag.None);
			var term = ExpressionParser.ReduceExpressionTerm(wc, TermEndWith.EoL);
			var err = CheckVariableTerm(term, name);
			if (err != null)
				throw new CodeEE(err);
			return term as VariableTerm;
		}
		public override long GetIntValue(ExpressionMediator exm, List<AExpression> arguments)
		{
			bool isAscending = arguments.Count < 3 || arguments[2] == null || arguments[2].GetIntValue(exm) != 0;
			long fixedLength = arguments.Count < 4 ? -1 : arguments[3].GetIntValue(exm);
			if (fixedLength == 0) return 0;
			VariableTerm varTerm = arguments[0] is VariableTerm ? arguments[0] as VariableTerm : GetConvertedTerm(exm, arguments[0].GetStrValue(exm));
			int[] sortedArray;
			if (varTerm.Identifier.IsInteger)
			{
				List<KeyValuePair<long, int>> sortList = [];
				long[] array = (long[])varTerm.Identifier.GetArray();
				var length = fixedLength > 0 ? Math.Min(fixedLength, array.Length) : array.Length;
				for (int i = 0; i < length; i++)
				{
					if (fixedLength == -1 && array[i] == 0)
						break;
					if (array[i] < long.MinValue || array[i] > long.MaxValue)
						return 0;
					sortList.Add(new KeyValuePair<long, int>(array[i], i));
				}
				//素ではintの範囲しか扱えないので一工夫
				sortList.Sort((a, b) => { return (isAscending ? 1 : -1) * Math.Sign(a.Key - b.Key); });
				sortedArray = sortList.Select(p => p.Value).ToArray();
			}
			else
			{
				List<KeyValuePair<string, int>> sortList = [];
				string[] array = (string[])varTerm.Identifier.GetArray();
				var length = fixedLength > 0 ? Math.Min(fixedLength, array.Length) : array.Length;
				for (int i = 0; i < length; i++)
				{
					if (fixedLength == -1 && string.IsNullOrEmpty(array[i]))
						return 0;
					sortList.Add(new KeyValuePair<string, int>(array[i], i));
				}
				sortList.Sort((a, b) => { return (isAscending ? 1 : -1) * a.Key.CompareTo(b.Key); });
				sortedArray = sortList.Select(p => p.Value).ToArray();
			}
			List<VariableTerm> varTerms = [];
			foreach (var nTerm in (string[])(arguments[1] as VariableTerm).Identifier.GetArray())
				varTerms.Add(GetConvertedTerm(exm, nTerm));
			foreach (var term in varTerms)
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
	private sealed class SetVarMethod : FunctionMethod
	{
		public SetVarMethod()
		{
			ReturnType = typeof(long);
			argumentTypeArrayEx = [
					new ArgTypeList{ ArgTypes = { ArgType.String, ArgType.Any } },
				];
			CanRestructure = false;
		}
		public override long GetIntValue(ExpressionMediator exm, List<AExpression> arguments)
		{
			string name = arguments[0].GetStrValue(exm);
			WordCollection wc = LexicalAnalyzer.Analyse(new CharStream(arguments[0].GetStrValue(exm)), LexEndWith.EoL, LexAnalyzeFlag.None);
			AExpression term = ExpressionParser.ReduceExpressionTerm(wc, TermEndWith.EoL);

			if (term is VariableTerm var)
			{
				if (var.Identifier == null || var.Identifier.IsConst)
					throw new CodeEE(string.Format(trerror.IsNotVar.Text, name));
				if (var.IsString)
				{
					if (arguments[1].GetOperandType() != typeof(string))
						throw new CodeEE(string.Format(trerror.IsNotInt.Text, name));
					var.SetValue(arguments[1].GetStrValue(exm), exm);
				}
				else
				{
					if (arguments[1].GetOperandType() != typeof(long))
						throw new CodeEE(string.Format(trerror.IsNotStr.Text, name));
					var.SetValue(arguments[1].GetIntValue(exm), exm);
				}
				return 1;
			}
			else
				throw new CodeEE(string.Format(trerror.IsNotVar.Text, name));
		}
	}
	private sealed class VarSetExMethod : FunctionMethod
	{
		public VarSetExMethod()
		{
			ReturnType = typeof(long);
			argumentTypeArrayEx = [
					new ArgTypeList{ ArgTypes = { ArgType.String, ArgType.Any, ArgType.Int, ArgType.Int, ArgType.Int }, OmitStart = 2 },
				];
			CanRestructure = false;
		}
		public override long GetIntValue(ExpressionMediator exm, List<AExpression> arguments)
		{
			string name = arguments[0].GetStrValue(exm);
			WordCollection wc = LexicalAnalyzer.Analyse(new CharStream(arguments[0].GetStrValue(exm)), LexEndWith.EoL, LexAnalyzeFlag.None);
			AExpression term = ExpressionParser.ReduceExpressionTerm(wc, TermEndWith.EoL);

			if (term is VariableTerm var)
			{
				if (var.Identifier == null || var.Identifier.IsConst)
					throw new CodeEE(string.Format(trerror.IsNotVar.Text, name));

				int start = (int)(arguments.Count >= 4 ? arguments[3].GetIntValue(exm) : 0);
				int end = (int)(arguments.Count == 5 ? arguments[4].GetIntValue(exm)
					: (var.Identifier.IsArray1D ? var.Identifier.GetLength()
					: (var.Identifier.IsArray2D ? var.Identifier.GetLength(1)
					: (var.Identifier.IsArray2D ? var.Identifier.GetLength(2) : 0))));
				bool setAllDims = arguments.Count >= 3 ? arguments[2].GetIntValue(exm) != 0 : true;
				if (var.IsString)
				{
					var val = string.Empty;
					if (arguments.Count > 1 && arguments[1].GetOperandType() != typeof(string))
						throw new CodeEE(string.Format(trerror.SetStrToInt.Text, name));
					if (arguments.Count > 1)
						val = arguments[1].GetStrValue(exm);
					if (var.Identifier.IsArray1D)
						var.Identifier.SetValueAll(val, start, end, 0);
					else if (var.Identifier.IsArray2D)
					{
						var array = var.Identifier.GetArray() as string[,];
						var idx1 = var.GetElementInt(0, exm);
						var idx2 = var.GetElementInt(1, exm);
						for (int i = Math.Max(start, (int)idx2); i < end; i++)
							array[idx1, i] = val;
					}
					if (var.Identifier.IsArray3D)
					{
						var idx1 = var.GetElementInt(0, exm);
						var idx2 = var.GetElementInt(1, exm);
						var idx3 = var.GetElementInt(2, exm);
						var array = var.Identifier.GetArray() as string[,,];
						for (int i = Math.Max(start, (int)idx3); i < end; i++)
							array[idx2, idx1, i] = val;
					}
				}
				else
				{
					long val = 0;
					if (arguments.Count > 1 && arguments[1].GetOperandType() != typeof(long))
						throw new CodeEE(string.Format(trerror.SetIntToStr.Text, name));
					if (arguments.Count > 1)
						val = arguments[1].GetIntValue(exm);
					if (var.Identifier.IsArray1D)
						var.Identifier.SetValueAll(val, start, end, 0);
					else if (var.Identifier.IsArray2D)
					{
						var array = var.Identifier.GetArray() as long[,];
						var idx1 = var.GetElementInt(0, exm);
						var idx2 = var.GetElementInt(1, exm);
						if (setAllDims)
						{
							for (int j = 0; j < array.GetLength(0); j++)
								for (int i = Math.Max(start, (int)idx2); i < end; i++)
									array[j, i] = val;
						}
						else
						{
							for (int i = Math.Max(start, (int)idx2); i < end; i++)
								array[idx1, i] = val;
						}
					}
					if (var.Identifier.IsArray3D)
					{
						var idx1 = var.GetElementInt(0, exm);
						var idx2 = var.GetElementInt(1, exm);
						var idx3 = var.GetElementInt(2, exm);
						var array = var.Identifier.GetArray() as long[,,];
						if (setAllDims)
						{
							for (int k = 0; k < array.GetLength(0); k++)
								for (int j = 0; j < array.GetLength(1); j++)
									for (int i = Math.Max(start, (int)idx3); i < end; i++)
										array[k, j, i] = val;
						}
						else
						{
							for (int i = Math.Max(start, (int)idx3); i < end; i++)
								array[idx2, idx1, i] = val;
						}
					}
				}
				return 1;
			}
			else
				throw new CodeEE(string.Format(trerror.IsNotVar.Text, name));
		}
	}
	private sealed class HtmlSubStringMethod : FunctionMethod
	{
		public HtmlSubStringMethod()
		{
			ReturnType = typeof(string);
			argumentTypeArray = [typeof(string), typeof(long)];
			CanRestructure = false;
		}

		public override string GetStrValue(ExpressionMediator exm, List<AExpression> arguments)
		{
			string str = arguments[0].GetStrValue(exm);
			string[] strs = HtmlManager.HtmlSubString(str, (int)arguments[1].GetIntValue(exm));
			string[] output = GlobalStatic.Process.VEvaluator.RESULTS_ARRAY;
			int outputlength = Math.Min(output.Length, strs.Length);
			Array.Copy(strs, output, outputlength);
			return output[0];
		}
	}
	private sealed class HtmlStringLinesMethod : FunctionMethod
	{
		public HtmlStringLinesMethod()
		{
			ReturnType = typeof(long);
			argumentTypeArray = [typeof(string), typeof(long)];
			CanRestructure = false;
		}

		public override long GetIntValue(ExpressionMediator exm, List<AExpression> arguments)
		{
			string str = arguments[0].GetStrValue(exm);
			if (string.IsNullOrEmpty(str)) return 0;
			var ret = 0;
			do
			{
				string[] strs = HtmlManager.HtmlSubString(str, (int)arguments[1].GetIntValue(exm));
				str = strs[1];
				ret++;
			} while (!string.IsNullOrEmpty(str));
			return ret;
		}
	}
	private sealed class RegexpMatchMethod : FunctionMethod
	{
		public RegexpMatchMethod()
		{
			ReturnType = typeof(long);
			argumentTypeArrayEx = [
					new ArgTypeList{ ArgTypes = { ArgType.String, ArgType.String, ArgType.Int }, OmitStart = 2 },
					new ArgTypeList{ ArgTypes = { ArgType.String, ArgType.String, ArgType.RefInt, ArgType.RefString1D } },
				];
			CanRestructure = false;
		}

		static void Output(MatchCollection matches, Regex reg, string[] values)
		{
			var idx = 0;
			foreach (Match match in matches)
				foreach (var name in reg.GetGroupNames())
				{
					if (idx >= values.Length) return;
					values[idx] = match.Groups[name].Value;
					idx++;
				}
		}
		public override long GetIntValue(ExpressionMediator exm, List<AExpression> arguments)
		{
			string baseString = arguments[0].GetStrValue(exm);
			Regex reg;
			try
			{
				reg = RegexFactory.GetRegex(arguments[1].GetStrValue(exm));
			}
			catch (ArgumentException e)
			{
				throw new CodeEE(string.Format(trerror.InvalidRegexArg.Text, Name, 2, e.Message));
			}
			var matches = reg.Matches(baseString);
			var ret = matches.Count;
			if (arguments.Count == 3 && arguments[2].GetIntValue(exm) != 0)
			{
				exm.VEvaluator.RESULT_ARRAY[1] = reg.GetGroupNumbers().Length;
				if (ret > 0) Output(matches, reg, exm.VEvaluator.RESULTS_ARRAY);
			}
			if (arguments.Count == 4)
			{
				(arguments[2] as VariableTerm).SetValue(reg.GetGroupNumbers().Length, exm);
				if (ret > 0) Output(matches, reg, (arguments[3] as VariableTerm).Identifier.GetArray() as string[]);
			}
			return ret;
		}
	}
	private sealed class XmlDocumentMethod : FunctionMethod
	{
		public enum Operation { Create, Check, Release };
		public XmlDocumentMethod(Operation type)
		{
			op = type;
			ReturnType = typeof(long);
			if (op == Operation.Create)
				argumentTypeArrayEx = [
						new ArgTypeList{ ArgTypes = { ArgType.Any, ArgType.String } },
					];
			else
				argumentTypeArrayEx = [
						new ArgTypeList{ ArgTypes = { ArgType.Any } },
					];
			CanRestructure = false;
		}
		private Operation op;
		public override long GetIntValue(ExpressionMediator exm, List<AExpression> arguments)
		{
			string idx = arguments[0].GetOperandType() == typeof(string) ? arguments[0].GetStrValue(exm) : arguments[0].GetIntValue(exm).ToString();
			var xmlDict = exm.VEvaluator.VariableData.DataXmlDocument;
			if (op == Operation.Create)
			{
				string xml = arguments[1].GetStrValue(exm);
				if (xmlDict.ContainsKey(idx))
				{
					return 0;
				}
				XmlDocument doc = new();
				try
				{
					doc.LoadXml(xml);
				}
				catch (XmlException e)
				{
					throw new CodeEE(string.Format(trerror.XmlGetError.Text, xml, e.Message));
				}
				xmlDict.Add(idx, doc);
			}
			else
			{
				if (xmlDict.ContainsKey(idx))
				{
					if (op == Operation.Check) return 1;
					xmlDict.Remove(idx);
				}
				else return 0;
			}
			return 1;
		}
	}
	private sealed class XmlSetMethod : FunctionMethod
	{
		public XmlSetMethod()
		{
			ReturnType = typeof(long);
			argumentTypeArrayEx = [
					new ArgTypeList{ ArgTypes = { ArgType.Int, ArgType.String, ArgType.String, ArgType.Int, ArgType.Int }, OmitStart = 3 },
					new ArgTypeList{ ArgTypes = { ArgType.RefString, ArgType.String, ArgType.String, ArgType.Int, ArgType.Int }, OmitStart = 3 },
				];
			CanRestructure = false;
		}
		public XmlSetMethod(bool byname) : this()
		{
			byName = byname;
			argumentTypeArrayEx = [
					new ArgTypeList{ ArgTypes = { ArgType.String, ArgType.String, ArgType.String, ArgType.Int, ArgType.Int }, OmitStart = 3 },
				];
		}
		private bool byName;
		private static void SetNode(XmlNode node, string val, long style)
		{
			switch (style)
			{
				case 1: node.InnerText = val; break;
				case 2: node.InnerXml = val; break;
				default: node.Value = val; break;
			}
		}
		public override long GetIntValue(ExpressionMediator exm, List<AExpression> arguments)
		{
			XmlDocument doc;
			bool saveToArg0 = true;
			if (arguments[0].GetOperandType() == typeof(long) || (byName && arguments[0].GetOperandType() == typeof(string)))
			{
				saveToArg0 = false;
				var idx = arguments[0].GetOperandType() == typeof(string) ? arguments[0].GetStrValue(exm) : arguments[0].GetIntValue(exm).ToString();
				var dict = exm.VEvaluator.VariableData.DataXmlDocument;
				if (dict.ContainsKey(idx)) doc = dict[idx];
				else return -1;
			}
			else
			{
				string xml = arguments[0].GetStrValue(exm);
				doc = new XmlDocument();
				try
				{
					doc.LoadXml(xml);
				}
				catch (XmlException e)
				{
					throw new CodeEE(string.Format(trerror.XmlParseError.Text, Name, xml, e.Message));
				}
			}

			string path = arguments[1].GetStrValue(exm);
			XmlNodeList nodes = null;
			try
			{
				nodes = doc.SelectNodes(path);
			}
			catch (System.Xml.XPath.XPathException e)
			{
				throw new CodeEE(string.Format(trerror.XmlXPathParseError.Text, Name, path, e.Message));
			}
			bool setAllNodes = arguments.Count >= 4 ? arguments[3].GetIntValue(exm) != 0 : false;
			var style = arguments.Count == 5 ? arguments[4].GetIntValue(exm) : 0;
			if (style > 2 || style < 0) style = 0;
			var val = arguments[2].GetStrValue(exm);
			if (nodes.Count > 0)
			{
				if (nodes.Count != 1)
				{
					if (setAllNodes)
						for (int i = 0; i < nodes.Count; i++) SetNode(nodes[i], val, style);
				}
				else SetNode(nodes[0], val, style);
				if (saveToArg0)
				{
					(arguments[0] as VariableTerm).SetValue(doc.OuterXml, exm);
				}
			}
			return nodes.Count;
		}
	}
	private sealed class XmlToStrMethod : FunctionMethod
	{
		public XmlToStrMethod()
		{
			ReturnType = typeof(string);
			argumentTypeArrayEx = [
					new ArgTypeList{ ArgTypes = { ArgType.Any } },
				];
			CanRestructure = false;
		}
		public override string GetStrValue(ExpressionMediator exm, List<AExpression> arguments)
		{
			string idx = arguments[0].GetOperandType() == typeof(string) ? arguments[0].GetStrValue(exm) : arguments[0].GetIntValue(exm).ToString();
			var xmlDict = exm.VEvaluator.VariableData.DataXmlDocument;
			if (!xmlDict.ContainsKey(idx)) return string.Empty;
			return xmlDict[idx].OuterXml;
		}
	}
	private sealed class XmlAddNodeMethod : FunctionMethod
	{
		public enum Operation { Node, Attribute };
		public XmlAddNodeMethod(Operation op)
		{
			ReturnType = typeof(long);
			if (op == Operation.Node)
				argumentTypeArrayEx = [
						new ArgTypeList{ ArgTypes = { ArgType.Int, ArgType.String, ArgType.String, ArgType.Int, ArgType.Int }, OmitStart = 3 },
						new ArgTypeList{ ArgTypes = { ArgType.RefString, ArgType.String, ArgType.String, ArgType.Int, ArgType.Int }, OmitStart = 3 }
					];
			else
				argumentTypeArrayEx = [
						new ArgTypeList{ ArgTypes = { ArgType.Int, ArgType.String, ArgType.String, ArgType.String, ArgType.Int, ArgType.Int }, OmitStart = 3 },
						new ArgTypeList{ ArgTypes = { ArgType.RefString, ArgType.String, ArgType.String, ArgType.String, ArgType.Int, ArgType.Int }, OmitStart = 3 }
					];
			CanRestructure = false;
			this.op = op;
		}
		public XmlAddNodeMethod(Operation op, bool byname) : this(op)
		{
			byName = byname;
			if (op == Operation.Node)
				argumentTypeArrayEx = [
						new ArgTypeList{ ArgTypes = { ArgType.String, ArgType.String, ArgType.String, ArgType.Int, ArgType.Int }, OmitStart = 3 },
					];
			else
				argumentTypeArrayEx = [
						new ArgTypeList{ ArgTypes = { ArgType.String, ArgType.String, ArgType.String, ArgType.String, ArgType.Int, ArgType.Int }, OmitStart = 3 },
					];
		}
		private bool byName;
		Operation op;
		bool Insert(XmlNode node, XmlNode child, int method)
		{
			if (op == Operation.Node)
			{
				switch (method)
				{
					case 0: node.AppendChild(child); break;
					case 1:
						if (node.ParentNode == null) return false;
						node.ParentNode.InsertBefore(child, node);
						break;
					case 2:
						if (node.ParentNode == null) return false;
						node.ParentNode.InsertAfter(child, node);
						break;
				}
				return true;
			}
			else
			{
				if (child is XmlAttribute newAttr)
				{
					XmlAttribute attr;
					if (method > 0 && !(node is XmlAttribute)) return false;
					attr = method == 0 ? null : node as XmlAttribute;
					switch (method)
					{
						case 0: node.Attributes.Append(newAttr); break;
						case 1: attr.OwnerElement.Attributes.InsertBefore(newAttr, attr); break;
						case 2: attr.OwnerElement.Attributes.InsertAfter(newAttr, attr); break;
					}
					return true;
				}
			}
			return false;
		}
		public override long GetIntValue(ExpressionMediator exm, List<AExpression> arguments)
		{
			XmlDocument doc;
			int methodPos = op == Operation.Node ? 4 : 5;
			int method = arguments.Count >= methodPos ? (int)arguments[methodPos - 1].GetIntValue(exm) : 0;
			if (method > 2 || method < 0) method = 0;
			bool saveToArg0 = true;
			if (arguments[0].GetOperandType() == typeof(long) || (byName && arguments[0].GetOperandType() == typeof(string)))
			{
				saveToArg0 = false;
				var idx = arguments[0].GetOperandType() == typeof(string) ? arguments[0].GetStrValue(exm) : arguments[0].GetIntValue(exm).ToString();
				var dict = exm.VEvaluator.VariableData.DataXmlDocument;
				if (dict.ContainsKey(idx)) doc = dict[idx];
				else return -1;
			}
			else
			{
				string xml = arguments[0].GetStrValue(exm);
				doc = new XmlDocument();
				try
				{
					doc.LoadXml(xml);
				}
				catch (XmlException e)
				{
					throw new CodeEE(string.Format(trerror.XmlParseError.Text, Name, xml, e.Message));
				}
			}

			string path = arguments[1].GetStrValue(exm);
			XmlNodeList nodes;
			try
			{
				nodes = doc.SelectNodes(path);
			}
			catch (System.Xml.XPath.XPathException e)
			{
				throw new CodeEE(string.Format(trerror.XmlXPathParseError.Text, Name, path, e.Message));
			}
			if (nodes.Count > 0)
			{
				int setAllPos = op == Operation.Node ? 5 : 6;
				bool setAllNodes = arguments.Count == setAllPos ? arguments[setAllPos - 1].GetIntValue(exm) != 0 : false;
				XmlNode child;
				if (op == Operation.Node)
				{
					var childNode = new XmlDocument();
					var xml = arguments[2].GetStrValue(exm);
					try
					{
						childNode.LoadXml(xml);
					}
					catch (XmlException e)
					{
						throw new CodeEE(string.Format(trerror.XmlParseError.Text, Name, xml, e.Message));
					}
					var newNode = childNode.DocumentElement;
					child = doc.CreateNode(newNode.NodeType, newNode.Name, newNode.NamespaceURI);
					for (int i = 0; i < newNode.Attributes.Count; i++)
					{
						var xattr = newNode.Attributes[i];
						var attr = doc.CreateAttribute(xattr.Name);
						attr.Value = xattr.Value;
						child.Attributes.Append(attr);
					}
					child.InnerXml = newNode.InnerXml;
				}
				else
				{
					child = doc.CreateAttribute(arguments[2].GetStrValue(exm));
					if (arguments.Count >= 4) child.Value = arguments[3].GetStrValue(exm);
				}
				if (nodes.Count != 1)
				{
					if (setAllNodes)
						for (int i = 0; i < nodes.Count; i++) Insert(nodes[i], child, method);
				}
				else if (!Insert(nodes[0], child, method) && method > 0) return 0;
				if (saveToArg0)
				{
					(arguments[0] as VariableTerm).SetValue(doc.OuterXml, exm);
				}
			}
			return nodes.Count;
		}
	}
	private sealed class XmlRemoveNodeMethod : FunctionMethod
	{
		public enum Operation { Node, Attribute };
		public XmlRemoveNodeMethod(Operation op)
		{
			ReturnType = typeof(long);
			argumentTypeArrayEx = [
						new ArgTypeList{ ArgTypes = { ArgType.Int, ArgType.String, ArgType.Int }, OmitStart = 2 },
						new ArgTypeList{ ArgTypes = { ArgType.RefString, ArgType.String, ArgType.Int }, OmitStart = 2 }
					];
			CanRestructure = false;
			this.op = op;
		}
		public XmlRemoveNodeMethod(Operation op, bool byname) : this(op)
		{
			byName = byname;
			argumentTypeArrayEx = [
						new ArgTypeList{ ArgTypes = { ArgType.String, ArgType.String, ArgType.Int }, OmitStart = 2 },
					];
		}
		private bool byName;
		Operation op;
		bool Remove(XmlNode node)
		{
			if (op == Operation.Attribute)
			{
				if (node is XmlAttribute attr)
				{
					attr.OwnerElement.Attributes.Remove(attr);
					return true;
				}
			}
			else
			{
				if (node.ParentNode != null)
				{
					var parent = node.ParentNode;
					node.ParentNode.RemoveChild(node);
					return true;
				}
			}
			return false;
		}
		public override long GetIntValue(ExpressionMediator exm, List<AExpression> arguments)
		{
			XmlDocument doc;
			int method = arguments.Count >= 4 ? (int)arguments[3].GetIntValue(exm) : 0;
			if (method > 2 || method < 0) method = 0;
			bool saveToArg0 = true;
			if (arguments[0].GetOperandType() == typeof(long) || (byName && arguments[0].GetOperandType() == typeof(string)))
			{
				saveToArg0 = false;
				var idx = arguments[0].GetOperandType() == typeof(string) ? arguments[0].GetStrValue(exm) : arguments[0].GetIntValue(exm).ToString();
				var dict = exm.VEvaluator.VariableData.DataXmlDocument;
				if (dict.ContainsKey(idx)) doc = dict[idx];
				else return -1;
			}
			else
			{
				string xml = arguments[0].GetStrValue(exm);
				doc = new XmlDocument();
				try
				{
					doc.LoadXml(xml);
				}
				catch (XmlException e)
				{
					throw new CodeEE(string.Format(trerror.XmlParseError.Text, Name, xml, e.Message));
				}
			}

			string path = arguments[1].GetStrValue(exm);
			XmlNodeList nodes;
			try
			{
				nodes = doc.SelectNodes(path);
			}
			catch (System.Xml.XPath.XPathException e)
			{
				throw new CodeEE(string.Format(trerror.XmlXPathParseError.Text, Name, path, e.Message));
			}
			if (nodes.Count > 0)
			{
				bool setAllNodes = arguments.Count == 3 ? arguments[2].GetIntValue(exm) != 0 : false;
				if (nodes.Count != 1)
				{
					if (setAllNodes)
						for (int i = 0; i < nodes.Count; i++) Remove(nodes[i]);
				}
				else if (!Remove(nodes[0])) return 0;
				if (saveToArg0)
				{
					(arguments[0] as VariableTerm).SetValue(doc.OuterXml, exm);
				}
			}
			return nodes.Count;
		}
	}
	private sealed class XmlReplaceMethod : FunctionMethod
	{
		public XmlReplaceMethod()
		{
			ReturnType = typeof(long);
			argumentTypeArrayEx = [
						new ArgTypeList{ ArgTypes = { ArgType.Any, ArgType.String } },
						new ArgTypeList{ ArgTypes = { ArgType.Int, ArgType.String, ArgType.String, ArgType.Int }, OmitStart = 3 },
						new ArgTypeList{ ArgTypes = { ArgType.RefString, ArgType.String, ArgType.String, ArgType.Int }, OmitStart = 3 },
					];
			CanRestructure = false;
		}
		public XmlReplaceMethod(bool byname) : this()
		{
			byName = byname;
			argumentTypeArrayEx = [
						new ArgTypeList{ ArgTypes = { ArgType.String, ArgType.String, ArgType.String, ArgType.Int }, OmitStart = 3 },
					];
		}
		private bool byName;

		static bool Replace(XmlNode node, XmlNode newNode)
		{
			if (node.ParentNode != null)
			{
				node.ParentNode.ReplaceChild(newNode, node);
				return true;
			}
			return false;
		}
		public override long GetIntValue(ExpressionMediator exm, List<AExpression> arguments)
		{
			XmlDocument newXml = new();
			{
				string xml = arguments.Count > 2 ? arguments[2].GetStrValue(exm) : arguments[1].GetStrValue(exm);
				try
				{
					newXml.LoadXml(xml);
				}
				catch (XmlException e)
				{
					throw new CodeEE(string.Format(trerror.XmlParseError.Text, Name, xml, e.Message));
				}
			}
			bool saveToArg0 = true;
			XmlDocument doc = null;
			if (arguments[0].GetOperandType() == typeof(long) || (byName && arguments[0].GetOperandType() == typeof(string)) || (arguments[0].GetOperandType() == typeof(string) && arguments.Count == 2))
			{
				saveToArg0 = false;
				var idx = arguments[0].GetOperandType() == typeof(string) ? arguments[0].GetStrValue(exm) : arguments[0].GetIntValue(exm).ToString();
				var dict = exm.VEvaluator.VariableData.DataXmlDocument;
				if (!dict.ContainsKey(idx)) return -1;
				if (arguments.Count == 2)
				{
					dict[idx] = newXml;
					return 1;
				}
				doc = dict[idx];
			}
			else
			{
				string xml = arguments[0].GetStrValue(exm);
				doc = new XmlDocument();
				try
				{
					doc.LoadXml(xml);
				}
				catch (XmlException e)
				{
					throw new CodeEE(string.Format(trerror.XmlParseError.Text, Name, xml, e.Message));
				}
			}
			string path = arguments[1].GetStrValue(exm);
			XmlNodeList nodes;
			try
			{
				nodes = doc.SelectNodes(path);
			}
			catch (System.Xml.XPath.XPathException e)
			{
				throw new CodeEE(string.Format(trerror.XmlXPathParseError.Text, Name, path, e.Message));
			}
			if (nodes.Count > 0)
			{
				var newNode = newXml.DocumentElement;
				var child = doc.CreateNode(newNode.NodeType, newNode.Name, newNode.NamespaceURI);
				for (int i = 0; i < newNode.Attributes.Count; i++)
				{
					var xattr = newNode.Attributes[i];
					var attr = doc.CreateAttribute(xattr.Name);
					attr.Value = xattr.Value;
					child.Attributes.Append(attr);
				}
				child.InnerXml = newNode.InnerXml;
				bool setAllNodes = arguments.Count >= 4 ? arguments[3].GetIntValue(exm) != 0 : false;
				if (nodes.Count != 1)
				{
					if (setAllNodes)
						for (int i = 0; i < nodes.Count; i++) Replace(nodes[i], child);
				}
				else if (!Replace(nodes[0], child)) return 0;
				if (saveToArg0)
				{
					(arguments[0] as VariableTerm).SetValue(doc.OuterXml, exm);
				}
			}
			return nodes.Count;
		}
	}
	private sealed class ExistFileMethod : FunctionMethod
	{
		public ExistFileMethod()
		{
			ReturnType = typeof(long);
			argumentTypeArray = [typeof(string)];
			CanRestructure = false;
		}
		public override long GetIntValue(ExpressionMediator exm, List<AExpression> arguments)
		{
			var filepath = Utils.GetValidPath(arguments[0].GetStrValue(exm));
			if (filepath != null && File.Exists(filepath)) return 1;
			return 0;
		}
	}
	private sealed class DataTableManagementMethod : FunctionMethod
	{
		public enum Operation { Create, Check, Release, Clear, Case };
		public DataTableManagementMethod(Operation type)
		{
			ReturnType = typeof(long);
			if (type == Operation.Case)
				argumentTypeArray = [typeof(string), typeof(long)];
			else
				argumentTypeArray = [typeof(string)];
			CanRestructure = false;
			op = type;
		}
		private Operation op;
		public override long GetIntValue(ExpressionMediator exm, List<AExpression> arguments)
		{
			string key = arguments[0].GetStrValue(exm);
			var dict = exm.VEvaluator.VariableData.DataDataTables;
			bool contains = dict.ContainsKey(key);
			switch (op)
			{
				case Operation.Clear:
					{
						if (contains)
						{
							dict[key].Clear();
							return 1;
						}
						return -1;
					}
				case Operation.Case:
					{
						if (contains)
						{
							dict[key].CaseSensitive = arguments[1].GetIntValue(exm) == 0;
							return 1;
						}
						return -1;
					}
				case Operation.Check: { return contains ? 1 : 0; }
				case Operation.Release: { if (contains) dict.Remove(key); return 1; }
			}
			if (contains) return 0;
			var dt = new DataTable(key)
			{
				CaseSensitive = true
			};
			var c = dt.Columns.Add("id", typeof(long));
			c.AllowDBNull = false;
			c.Unique = true;
			dict[key] = dt;
			dt.PrimaryKey = [c];
			return 1;
		}
	}
	private sealed class DataTableColumnManagementMethod : FunctionMethod
	{
		public enum Operation { Create, Check, Remove, Names };
		public DataTableColumnManagementMethod(Operation type)
		{
			ReturnType = typeof(long);
			if (type == Operation.Create)
				argumentTypeArrayEx = [
						new ArgTypeList{ ArgTypes = { ArgType.String, ArgType.String, ArgType.Any, ArgType.Int }, OmitStart = 2 },
					];
			else if (type == Operation.Names)
				argumentTypeArrayEx = [
						new ArgTypeList{ ArgTypes = { ArgType.String, ArgType.RefString1D }, OmitStart = 1 },
					];
			else
				argumentTypeArray = [typeof(string), typeof(string)];
			CanRestructure = false;
			op = type;
		}
		private Operation op;
		public override long GetIntValue(ExpressionMediator exm, List<AExpression> arguments)
		{
			string key = arguments[0].GetStrValue(exm);
			var dict = exm.VEvaluator.VariableData.DataDataTables;
			if (!dict.ContainsKey(key)) return -1;
			var dt = dict[key];
			if (op == Operation.Names)
			{
				string[] output;
				if (arguments.Count > 1 && arguments[1] is VariableTerm v) output = v.Identifier.GetArray() as string[];
				else output = exm.VEvaluator.RESULTS_ARRAY;
				for (int i = 0; i < dt.Columns.Count; i++) output[i] = dt.Columns[i].ColumnName;
				return dt.Columns.Count;
			}
			string cName = arguments[1].GetStrValue(exm);
			bool contains = dt.Columns.Contains(cName);
			switch (op)
			{
				case Operation.Check: { return contains ? Utils.DataTable.TypeToInt(dt.Columns[cName].DataType) : 0; }
				case Operation.Remove:
					{
						if (contains && cName.ToLower() != "id")
						{
							dt.Columns.Remove(cName);
							return 1;
						}
						return 0;
					}
			}
			if (contains) return 0;
			Type t = null;
			if (arguments.Count >= 3)
			{
				if (arguments[2].GetOperandType() == typeof(string)) t = Utils.DataTable.NameToType(arguments[2].GetStrValue(exm));
				else t = Utils.DataTable.IntToType(arguments[2].GetIntValue(exm));
				if (t == null)
				{
					throw new CodeEE(string.Format(trerror.UnsupportedType.Text, Name));
				}
			}
			bool nullable = arguments.Count == 4 ? arguments[3].GetIntValue(exm) != 0 : true;
			DataColumn dc;
			if (t != null) dc = dt.Columns.Add(cName, t);
			else dc = dt.Columns.Add(cName);
			dc.AllowDBNull = nullable;
			return 1;
		}
	}
	private sealed class DataTableRowSetMethod : FunctionMethod
	{
		public enum Operation { Add, Set };
		public DataTableRowSetMethod(Operation type)
		{
			ReturnType = typeof(long);
			if (type == Operation.Add)
				argumentTypeArrayEx = [
						new ArgTypeList{ ArgTypes = { ArgType.String, ArgType.VariadicString, ArgType.VariadicAny }, MatchVariadicGroup = true, OmitStart = 1 },
						new ArgTypeList{ ArgTypes = { ArgType.String, ArgType.RefString1D, ArgType.RefAny1D, ArgType.Int } },
					];
			else
				argumentTypeArrayEx = [
						new ArgTypeList{ ArgTypes = { ArgType.String, ArgType.Int, ArgType.VariadicString, ArgType.VariadicAny }, MatchVariadicGroup = true },
						new ArgTypeList{ ArgTypes = { ArgType.String, ArgType.Int, ArgType.RefString1D, ArgType.RefAny1D, ArgType.Int } },
					];
			CanRestructure = false;
			op = type;
		}
		private Operation op;
		void CheckName(DataTable dt, string name, string key)
		{
			if (name == "id")
				throw new CodeEE(string.Format(trerror.DTCanNotEditIdColumn.Text, Name, key));
			if (!dt.Columns.Contains(name))
				throw new CodeEE(string.Format(trerror.DTLackOfNamedColumn.Text, Name, key, name));
		}
		void SetValue(DataRow row, DataTable dt, string name, string key, ExpressionMediator exm, AExpression v)
		{
			CheckName(dt, name, key);
			if (v == null)
			{
				row[name] = DBNull.Value;
				return;
			}
			bool isString = dt.Columns[name].DataType == typeof(string);
			if (v.GetOperandType() != (isString ? typeof(string) : typeof(long)))
				throw new CodeEE(string.Format(trerror.DTInvalidDataType.Text, Name, key, name));

			if (isString)
				row[name] = v.GetStrValue(exm);
			else
				row[name] = Utils.DataTable.ConvertInt(v.GetIntValue(exm), dt.Columns[name].DataType);
		}
		void SetValue(DataRow row, DataTable dt, string name, string key, string str)
		{
			CheckName(dt, name, key);
			if (dt.Columns[name].DataType != typeof(string))
				throw new CodeEE(string.Format(trerror.DTInvalidDataType.Text, Name, key, name));
			row[name] = str;
		}
		void SetValue(DataRow row, DataTable dt, string name, string key, long v)
		{
			CheckName(dt, name, key);
			if (dt.Columns[name].DataType == typeof(string))
				throw new CodeEE(string.Format(trerror.DTInvalidDataType.Text, Name, key, name));
			row[name] = Utils.DataTable.ConvertInt(v, dt.Columns[name].DataType);
		}
		public override long GetIntValue(ExpressionMediator exm, List<AExpression> arguments)
		{
			var b = op == Operation.Add ? 0 : 1;
			string key = arguments[0].GetStrValue(exm);
			var dict = exm.VEvaluator.VariableData.DataDataTables;
			if (!dict.ContainsKey(key)) return -1;
			var dt = dict[key];
			var cCount = 0L;
			DataRow row;
			if (op == Operation.Set)
			{
				var idx = arguments[1].GetIntValue(exm);
				if (dt.Rows.Find(idx) is DataRow r)
					row = r;
				else return -2;
			}
			else
			{
				row = dt.NewRow();
				row[0] = Utils.TimePoint();
			}
			if (arguments.Count == b + 4)
			{
				var names = (arguments[b + 1] as VariableTerm).Identifier.GetArray() as string[];
				var count = Math.Min(names.Length, arguments[b + 3].GetIntValue(exm));
				if (arguments[b + 2].GetOperandType() == typeof(string))
				{
					var vals = (arguments[b + 2] as VariableTerm).Identifier.GetArray() as string[];
					count = Math.Min(vals.Length, count);
					for (int i = 0; i < count; i++)
						SetValue(row, dt, names[i], key, vals[i]);
					cCount += count;
				}
				else
				{
					var vals = (arguments[b + 2] as VariableTerm).Identifier.GetArray() as long[];
					count = Math.Min(vals.Length, count);
					for (int i = 0; i < count; i++)
						SetValue(row, dt, names[i], key, vals[i]);
					cCount += count;
				}
			}
			else
			{
				var pos = b + 1;
				while (pos < arguments.Count)
				{
					var name = arguments[pos].GetStrValue(exm);
					SetValue(row, dt, name, key, exm, arguments[pos + 1]);
					pos += 2;
					cCount++;
				}
			}
			if (op == Operation.Add)
			{
				dt.Rows.Add(row);
				return (long)row[0];
			}
			return cCount;
		}
	}
	private sealed class DataTableLengthMethod : FunctionMethod
	{
		public enum Operation { Row, Column };
		public DataTableLengthMethod(Operation type)
		{
			ReturnType = typeof(long);
			argumentTypeArray = [typeof(string)];
			CanRestructure = false;
			op = type;
		}
		private Operation op;
		public override long GetIntValue(ExpressionMediator exm, List<AExpression> arguments)
		{
			string key = arguments[0].GetStrValue(exm);
			var dict = exm.VEvaluator.VariableData.DataDataTables;
			if (!dict.ContainsKey(key)) return -1;
			return op == Operation.Row ? dict[key].Rows.Count : dict[key].Columns.Count;
		}
	}
	private sealed class DataTableRowRemoveMethod : FunctionMethod
	{
		public DataTableRowRemoveMethod()
		{
			ReturnType = typeof(long);
			argumentTypeArrayEx = [
						new ArgTypeList{ ArgTypes = { ArgType.String, ArgType.Int } },
						new ArgTypeList{ ArgTypes = { ArgType.String, ArgType.RefInt1D, ArgType.Int } },
					];
			CanRestructure = false;
		}
		public override long GetIntValue(ExpressionMediator exm, List<AExpression> arguments)
		{
			string key = arguments[0].GetStrValue(exm);
			var dict = exm.VEvaluator.VariableData.DataDataTables;
			if (!dict.ContainsKey(key)) return -1;
			var dt = dict[key];
			DataRow[] rows;
			if (arguments.Count == 3)
			{
				StringBuilder sb = new();
				var array = (arguments[1] as VariableTerm).Identifier.GetArray() as long[];
				var count = Math.Min((int)arguments[2].GetIntValue(exm), array.Length);
				if (count <= 0) return 0;
				sb.Append('(');
				for (int i = 0; i < count; i++)
					sb.Append(i == 0 ? array[i].ToString() : "," + array[i]);
				sb.Append(')');
				rows = dt.Select("id IN " + sb.ToString());
				if (rows == null) return 0;
			}
			else if (dt.Rows.Find(arguments[1].GetIntValue(exm)) is DataRow row)
				rows = [row];
			else return 0;
			foreach (var row in rows) dt.Rows.Remove(row);
			return rows.Length;
		}
	}
	private sealed class DataTableCellGetMethod : FunctionMethod
	{
		public enum Operation { Get, IsNull, Gets };
		public DataTableCellGetMethod(Operation type)
		{
			ReturnType = type == Operation.Gets ? typeof(string) : typeof(long);
			argumentTypeArrayEx = [
						new ArgTypeList{ ArgTypes = { ArgType.String, ArgType.Int, ArgType.String, ArgType.Int }, OmitStart = 3 },
					];
			CanRestructure = false;
			op = type;
		}
		private Operation op;
		public override long GetIntValue(ExpressionMediator exm, List<AExpression> arguments)
		{
			var key = arguments[0].GetStrValue(exm);
			var dict = exm.VEvaluator.VariableData.DataDataTables;
			if (!dict.ContainsKey(key)) return op == Operation.IsNull ? -1 : 0;
			bool asId = arguments.Count == 4 ? arguments[3].GetIntValue(exm) != 0 : false;
			var dt = dict[key];
			var idx = arguments[1].GetIntValue(exm);
			var name = arguments[2].GetStrValue(exm);
			if (asId)
			{
				if (dt.Rows.Find(idx) is DataRow row && dt.Columns.Contains(name))
				{
					var v = row[name];
					return op == Operation.Get ? v == DBNull.Value ? 0 : Convert.ToInt64(v) : (v == DBNull.Value ? 1 : 0);
				}
			}
			else
			{
				if (0 <= idx && idx < dt.Rows.Count && dt.Columns.Contains(name))
				{
					var v = dt.Rows[(int)idx][name];
					return op == Operation.Get ? v == DBNull.Value ? 0 : Convert.ToInt64(v) : (v == DBNull.Value ? 1 : 0);
				}
			}
			return op == Operation.IsNull ? -2 : 0;
		}
		public override string GetStrValue(ExpressionMediator exm, List<AExpression> arguments)
		{
			var key = arguments[0].GetStrValue(exm);
			var dict = exm.VEvaluator.VariableData.DataDataTables;
			if (!dict.ContainsKey(key)) return string.Empty;
			bool asId = arguments.Count == 4 ? arguments[3].GetIntValue(exm) != 0 : false;
			var dt = dict[key];
			var idx = arguments[1].GetIntValue(exm);
			var name = arguments[2].GetStrValue(exm);
			if (asId)
			{
				if (dt.Rows.Find(idx) is DataRow row && dt.Columns.Contains(name))
				{
					var v = row[name];
					if (v != DBNull.Value) return (string)v;
				}
			}
			else
			{
				if (0 <= idx && idx < dt.Rows.Count && dt.Columns.Contains(name))
				{
					var v = dt.Rows[(int)idx][name];
					if (v != DBNull.Value) return v.ToString();
				}
			}
			return string.Empty;
		}
	}
	private sealed class DataTableCellSetMethod : FunctionMethod
	{
		public DataTableCellSetMethod()
		{
			ReturnType = typeof(long);
			argumentTypeArrayEx = [
					new ArgTypeList{ ArgTypes = { ArgType.String, ArgType.Int, ArgType.String, ArgType.Any, ArgType.Int }, OmitStart = 3 },
				];
			CanRestructure = false;
		}
		public override long GetIntValue(ExpressionMediator exm, List<AExpression> arguments)
		{
			var key = arguments[0].GetStrValue(exm);
			var dict = exm.VEvaluator.VariableData.DataDataTables;
			if (!dict.ContainsKey(key)) return -1;
			bool asId = arguments.Count == 5 ? arguments[4].GetIntValue(exm) != 0 : false;
			var dt = dict[key];
			var idx = arguments[1].GetIntValue(exm);
			var name = arguments[2].GetStrValue(exm);
			if (name.ToLower() == "id") return 0;
			var v = arguments.Count > 3 ? arguments[3] : null;
			DataRow row = null;
			if (asId) row = dt.Rows.Find(idx);
			else if (idx >= 0 && idx < dt.Rows.Count) row = dt.Rows[(int)idx];
			if (row != null && dt.Columns.Contains(name))
			{
				if (v == null) row[name] = DBNull.Value;
				else
				{
					bool isString = dt.Columns[name].DataType == typeof(string);
					if (v.GetOperandType() != (isString ? typeof(string) : typeof(long))) return -2;

					if (isString)
						row[name] = v.GetStrValue(exm);
					else
						row[name] = Utils.DataTable.ConvertInt(v.GetIntValue(exm), dt.Columns[name].DataType);
				}
				return 1;
			}
			return -3;
		}
	}
	private sealed class DataTableSelectMethod : FunctionMethod
	{
		public DataTableSelectMethod()
		{
			ReturnType = typeof(long);
			argumentTypeArrayEx = [
					new ArgTypeList{ ArgTypes = { ArgType.String, ArgType.String, ArgType.String, ArgType.RefInt1D }, OmitStart = 1 },
				];
			CanRestructure = false;
		}
		public override long GetIntValue(ExpressionMediator exm, List<AExpression> arguments)
		{
			var key = arguments[0].GetStrValue(exm);
			var dict = exm.VEvaluator.VariableData.DataDataTables;
			if (!dict.ContainsKey(key)) return -1;
			var dt = dict[key];
			string filter = arguments.Count > 1 ? (arguments[1] != null ? arguments[1].GetStrValue(exm) : null) : null;
			string sort = arguments.Count > 2 ? (arguments[2] != null ? arguments[2].GetStrValue(exm) : null) : null;
			DataRow[] res;
			if (sort != null) res = dt.Select(filter, sort);
			else if (filter != null) res = dt.Select(filter);
			else res = dt.Select();
			bool toResult = arguments.Count != 4;
			long[] output = toResult ? GlobalStatic.VEvaluator.RESULT_ARRAY : (arguments[3] as VariableTerm).Identifier.GetArray() as long[];
			if (res != null)
			{
				int count = Math.Min(res.Length, toResult ? output.Length - 1 : output.Length);
				for (int i = 0; i < count; i++)
					output[toResult ? i + 1 : i] = (long)res[i][0];
				if (toResult) output[0] = res.Length;
				return res.Length;
			}
			if (toResult) output[0] = 0;
			return 0;
		}
	}
	private sealed class DataTableToXmlMethod : FunctionMethod
	{
		public DataTableToXmlMethod()
		{
			ReturnType = typeof(string);
			argumentTypeArrayEx = [
					new ArgTypeList{ ArgTypes = { ArgType.String, ArgType.RefString }, OmitStart = 1 },
				];
			CanRestructure = false;
		}
		public override string GetStrValue(ExpressionMediator exm, List<AExpression> arguments)
		{
			var key = arguments[0].GetStrValue(exm);
			var dict = exm.VEvaluator.VariableData.DataDataTables;
			if (!dict.ContainsKey(key)) return string.Empty;
			var dt = dict[key];
			var output = arguments.Count > 1 ? (arguments[1] as VariableTerm).Identifier.GetArray() as string[] : GlobalStatic.VEvaluator.RESULTS_ARRAY;
			var idx = arguments.Count > 1 ? 0 : 1;

			var sb = new StringBuilder();
			using (var sw = new StringWriter(sb))
			{
				dt.WriteXmlSchema(sw);
				output[idx] = sb.ToString();
				sb.Clear();
				dt.WriteXml(sw);
				return sb.ToString();
			}
		}
	}
	private sealed class DataTableFromXmlMethod : FunctionMethod
	{
		public DataTableFromXmlMethod()
		{
			ReturnType = typeof(long);
			argumentTypeArray = [typeof(string), typeof(string), typeof(string)];
			CanRestructure = false;
		}
		public override long GetIntValue(ExpressionMediator exm, List<AExpression> arguments)
		{
			var key = arguments[0].GetStrValue(exm);
			var dict = exm.VEvaluator.VariableData.DataDataTables;
			DataTable dt;
			try
			{
				dt = new DataTable(key);
				using (var reader = new StringReader(arguments[1].GetStrValue(exm)))
				{
					dt.ReadXmlSchema(reader);
				}
				using (var reader = new StringReader(arguments[2].GetStrValue(exm)))
				{
					dt.ReadXml(reader);
				}
			}
			catch
			{
				return 0;
			}
			if (dict.ContainsKey(key)) dict[key] = dt;
			else dict.Add(key, dt);
			return 1;
		}
	}

	private sealed class MapManagementMethod : FunctionMethod
	{
		public enum Operation { Create, Check, Release };
		public MapManagementMethod(Operation type)
		{
			ReturnType = typeof(long);
			argumentTypeArray = [typeof(string)];
			CanRestructure = false;
			op = type;
		}
		private Operation op;
		public override long GetIntValue(ExpressionMediator exm, List<AExpression> arguments)
		{
			string key = arguments[0].GetStrValue(exm);
			var dict = exm.VEvaluator.VariableData.DataStringMaps;
			bool contains = dict.ContainsKey(key);
			switch (op)
			{
				case Operation.Check: { return contains ? 1 : 0; }
				case Operation.Release: { if (contains) dict.Remove(key); return 1; }
			}
			if (contains) return 0;
			dict[key] = [];
			return 1;
		}
	}
	private sealed class MapDataOperationMethod : FunctionMethod
	{
		public enum Operation { Set, Has, Remove, Clear, Size };
		public MapDataOperationMethod(Operation type)
		{
			ReturnType = typeof(long);
			switch (type)
			{
				case Operation.Set:
					argumentTypeArray = [typeof(string), typeof(string), typeof(string)]; break;
				case Operation.Has:
				case Operation.Remove:
					argumentTypeArray = [typeof(string), typeof(string)]; break;
				default:
					argumentTypeArray = [typeof(string)]; break;
			}
			CanRestructure = false;
			op = type;
		}
		private Operation op;
		public override long GetIntValue(ExpressionMediator exm, List<AExpression> arguments)
		{
			var map = arguments[0].GetStrValue(exm);
			var dict = exm.VEvaluator.VariableData.DataStringMaps;
			if (!dict.ContainsKey(map)) return -1;
			var sMap = dict[map];
			if (op == Operation.Clear) sMap.Clear();
			else if (op == Operation.Size) return sMap.Count;
			else
			{
				var key = arguments[1].GetStrValue(exm);
				bool contains = sMap.ContainsKey(key);
				if (op == Operation.Has) return contains ? 1 : 0;
				if (op == Operation.Remove)
					sMap.Remove(key);
				else
					sMap[key] = arguments[2].GetStrValue(exm);
			}
			return 1;
		}
	}
	private sealed class MapGetStrMethod : FunctionMethod
	{
		public enum Operation { Get, ToXml, GetKeys };
		public MapGetStrMethod(Operation type)
		{
			ReturnType = typeof(string);
			switch (type)
			{
				case Operation.Get:
					argumentTypeArray = [typeof(string), typeof(string)]; break;
				case Operation.ToXml:
					argumentTypeArray = [typeof(string)]; break;
				case Operation.GetKeys:
					argumentTypeArrayEx = [
							new ArgTypeList{ ArgTypes = { ArgType.String, ArgType.Int }, OmitStart = 1 },
							new ArgTypeList{ ArgTypes = { ArgType.String, ArgType.RefString1D, ArgType.Int } },
						]; break;
			}
			CanRestructure = false;
			op = type;
		}
		private Operation op;
		public override string GetStrValue(ExpressionMediator exm, List<AExpression> arguments)
		{
			var dict = exm.VEvaluator.VariableData.DataStringMaps;
			var map = arguments[0].GetStrValue(exm);
			if (!dict.ContainsKey(map)) return "";
			var sMap = dict[map];
			if (op == Operation.Get)
			{
				var key = arguments[1].GetStrValue(exm);
				if (sMap.ContainsKey(key)) return sMap[key];
				return "";
			}
			else if (op == Operation.GetKeys && arguments.Count > 1)
			{
				int count = 0;
				string[] array;
				if (arguments.Count == 3) // to array
				{
					var Term = arguments[1] as VariableTerm;
					if (arguments[2].GetIntValue(exm) == 0) return "";
					array = Term.Identifier.GetArray() as string[];
				}
				else if (arguments.Count == 2) // to RESULTS array
				{
					if (arguments[1].GetIntValue(exm) == 0) return "";
					array = exm.VEvaluator.RESULTS_ARRAY;
				}
				else return "";
				foreach (var k in sMap.Keys)
				{
					if (count >= array.Length) break;
					array[count] = k;
					count++;
				}
				exm.VEvaluator.RESULT = sMap.Keys.Count;
				return arguments.Count == 2 ? exm.VEvaluator.RESULTS : "";
			}
			StringBuilder sb = new();
			if (op == Operation.GetKeys)
			{
				bool isNotEmpty = false;
				foreach (var k in sMap.Keys)
				{
					if (isNotEmpty) sb.Append(",").Append(k);
					else
					{
						isNotEmpty = true;
						sb.Append(k);
					}
				}
			}
			else
			{
				sb.Append("<map>");
				foreach (var p in sMap)
					sb.Append(string.Format("<p><k>{0}</k><v>{1}</v></p>", p.Key, p.Value));
				sb.Append("</map>");
			}
			return sb.ToString();
		}
	}
	private sealed class MapFromXmlMethod : FunctionMethod
	{
		public MapFromXmlMethod()
		{
			ReturnType = typeof(long);
			argumentTypeArray = [typeof(string), typeof(string)];
			CanRestructure = false;
		}
		public override long GetIntValue(ExpressionMediator exm, List<AExpression> arguments)
		{
			var map = arguments[0].GetStrValue(exm);
			var dict = exm.VEvaluator.VariableData.DataStringMaps;
			if (!dict.ContainsKey(map)) return 0;
			var xml = arguments[1].GetStrValue(exm);
			var sMap = dict[map];
			XmlDocument doc = new();
			XmlNodeList nodes;
			try
			{
				doc.LoadXml(xml);
				nodes = doc.SelectNodes("/map/p");
			}
			catch (XmlException e)
			{
				throw new CodeEE(string.Format(trerror.XmlParseError.Text, Name, xml, e.Message));
			}
			for (int i = 0; i < nodes.Count; i++)
			{
				XmlNodeList key, val;
				var node = nodes[i];
				key = node.SelectNodes("./k");
				val = node.SelectNodes("./v");
				if (key.Count != 1 || val.Count != 1) continue;
				sMap[key[0].InnerText] = val[0].InnerXml;
			}
			return 1;
		}
	}

	private sealed class MoveTextBoxMethod : FunctionMethod
	{
		public MoveTextBoxMethod(bool b = false)
		{
			ReturnType = typeof(long);
			argumentTypeArray = [typeof(long), typeof(long), typeof(long)];
			CanRestructure = false;
			resume = b;
		}
		bool resume;
		public override long GetIntValue(ExpressionMediator exm, List<AExpression> arguments)
		{
			if (exm.Console.Window == null) return 0;
			if (resume) exm.Console.Window.ResetTextBoxPos();
			else exm.Console.Window.SetTextBoxPos(
				(int)arguments[0].GetIntValue(exm),
				(int)arguments[1].GetIntValue(exm),
				(int)arguments[2].GetIntValue(exm));
			return 1;
		}
	}
	#endregion

	#region CSVデータ関係
	private sealed class GetcharaMethod : FunctionMethod
	{
		public GetcharaMethod()
		{
			ReturnType = typeof(long);
			// argumentTypeArray = null;
			argumentTypeArrayEx = [
					new ArgTypeList{ ArgTypes = { ArgType.Int, ArgType.Int }, OmitStart = 1 },
				];
			CanRestructure = false;
		}

		//public override string CheckArgumentType(string name, IOperandTerm[] arguments)
		//{
		//	//通常２つ、１つ省略可能で１～２の引数が必要。
		//	if (arguments.Count < 1)
		//		return name + "関数には少なくとも1つの引数が必要です";
		//	if (arguments.Count > 2)
		//		return name + "関数の引数が多すぎます";

		//	if (arguments[0] == null)
		//		return name + "関数の1番目の引数は省略できません";
		//	if (arguments[0].GetOperandType() != typeof(Int64))
		//		return name + "関数の1番目の引数の型が正しくありません";
		//	//2は省略可能
		//	if ((arguments.Count == 2) && (arguments[1] != null) && (arguments[1].GetOperandType() != typeof(Int64)))
		//		return name + "関数の2番目の引数の型が正しくありません";
		//	return null;
		//}
		public override long GetIntValue(ExpressionMediator exm, List<AExpression> arguments)
		{
			long integer = arguments[0].GetIntValue(exm);
			if (!Config.CompatiSPChara)
			{
				//if ((arguments.Count > 1) && (arguments[1] != null) && (arguments[1].GetIntValue(exm) != 0))
				return exm.VEvaluator.GetChara(integer);
			}
			//以下互換性用の旧処理
			bool CheckSp = false;
			if ((arguments.Count > 1) && (arguments[1] != null) && (arguments[1].GetIntValue(exm) != 0))
				CheckSp = true;
			if (CheckSp)
			{
				long chara = exm.VEvaluator.GetChara_UseSp(integer, false);
				if (chara != -1)
					return chara;
				else
					return exm.VEvaluator.GetChara_UseSp(integer, true);
			}
			else
				return exm.VEvaluator.GetChara_UseSp(integer, false);
		}
	}

	private sealed class GetspcharaMethod : FunctionMethod
	{
		public GetspcharaMethod()
		{
			ReturnType = typeof(long);
			argumentTypeArray = [typeof(long)];
			CanRestructure = false;
		}
		public override long GetIntValue(ExpressionMediator exm, List<AExpression> arguments)
		{
			if (!Config.CompatiSPChara)
				// throw new CodeEE("SPキャラ関係の機能は標準では使用できません(互換性オプション「SPキャラを使用する」をONにしてください)");
				throw new CodeEE(trerror.SPCharacterFeatureDisabled.Text);
			long integer = arguments[0].GetIntValue(exm);
			return exm.VEvaluator.GetChara_UseSp(integer, true);
		}
	}

	private sealed class CsvStrDataMethod : FunctionMethod
	{
		readonly CharacterStrData charaStr;
		public CsvStrDataMethod()
		{
			ReturnType = typeof(string);
			argumentTypeArray = null;
			charaStr = CharacterStrData.NAME;
			argumentTypeArrayEx = [
					new ArgTypeList{ ArgTypes = { ArgType.Int, ArgType.Int }, OmitStart = 1 },
				];
			CanRestructure = true;
		}
		public CsvStrDataMethod(CharacterStrData cStr)
		{
			ReturnType = typeof(string);
			// argumentTypeArray = null;
			argumentTypeArrayEx = [
					new ArgTypeList{ ArgTypes = { ArgType.Int, ArgType.Int }, OmitStart = 1 },
				];
			charaStr = cStr;
			CanRestructure = true;
		}
		//public override string CheckArgumentType(string name, IOperandTerm[] arguments)
		//{
		//	if (arguments.Count < 1)
		//		return name + "関数には少なくとも1つの引数が必要です";
		//	if (arguments.Count > 2)
		//		return name + "関数の引数が多すぎます";
		//	if (arguments[0] == null)
		//		return name + "関数の1番目の引数は省略できません";
		//	if (!arguments[0].IsInteger)
		//		return name + "関数の1番目の引数が数値ではありません";
		//	if (arguments.Count == 1)
		//		return null;
		//	if ((arguments[1] != null) && (arguments[1].GetOperandType() != typeof(Int64)))
		//		return name + "関数の2番目の変数が数値ではありません";
		//	return null;
		//}
		public override string GetStrValue(ExpressionMediator exm, List<AExpression> arguments)
		{
			long x = arguments[0].GetIntValue(exm);
			long y = (arguments.Count > 1 && arguments[1] != null) ? arguments[1].GetIntValue(exm) : 0;
			if (!Config.CompatiSPChara && y != 0)
				// throw new CodeEE("SPキャラ関係の機能は標準では使用できません(互換性オプション「SPキャラを使用する」をONにしてください)");
				throw new CodeEE(trerror.SPCharacterFeatureDisabled.Text);
			return exm.VEvaluator.GetCharacterStrfromCSVData(x, charaStr, y != 0, 0);
		}
	}

	private sealed class CsvcstrMethod : FunctionMethod
	{
		public CsvcstrMethod()
		{
			ReturnType = typeof(string);
			// argumentTypeArray = null;
			argumentTypeArrayEx = [
					new ArgTypeList{ ArgTypes = { ArgType.Int, ArgType.Int, ArgType.Int }, OmitStart = 2 },
				];
			CanRestructure = true;
		}
		//public override string CheckArgumentType(string name, IOperandTerm[] arguments)
		//{
		//	if (arguments.Count < 2)
		//		return name + "関数には少なくとも2つの引数が必要です";
		//	if (arguments.Count > 3)
		//		return name + "関数の引数が多すぎます";
		//	if (arguments[0] == null)
		//		return name + "関数の1番目の引数は省略できません";
		//	if (!arguments[0].IsInteger)
		//		return name + "関数の1番目の引数が数値ではありません";
		//	if (arguments[1] == null)
		//		return name + "関数の2番目の引数は省略できません";
		//	if (arguments[1].GetOperandType() != typeof(Int64))
		//		return name + "関数の2番目の変数が数値ではありません";
		//	if (arguments.Count == 2)
		//		return null;
		//	if ((arguments[2] != null) && (arguments[2].GetOperandType() != typeof(Int64)))
		//		return name + "関数の3番目の変数が数値ではありません";
		//	return null;
		//}
		public override string GetStrValue(ExpressionMediator exm, List<AExpression> arguments)
		{
			long x = arguments[0].GetIntValue(exm);
			long y = arguments[1].GetIntValue(exm);
			long z = (arguments.Count == 3 && arguments[2] != null) ? arguments[2].GetIntValue(exm) : 0;
			if (!Config.CompatiSPChara && z != 0)
				// throw new CodeEE("SPキャラ関係の機能は標準では使用できません(互換性オプション「SPキャラを使用する」をONにしてください)");
				throw new CodeEE(trerror.SPCharacterFeatureDisabled.Text);
			return exm.VEvaluator.GetCharacterStrfromCSVData(x, CharacterStrData.CSTR, z != 0, y);
		}
	}

	private sealed class CsvDataMethod : FunctionMethod
	{
		readonly CharacterIntData charaInt;
		public CsvDataMethod()
		{
			ReturnType = typeof(long);
			// argumentTypeArray = null;
			argumentTypeArrayEx = [
					new ArgTypeList{ ArgTypes = { ArgType.Int, ArgType.Int, ArgType.Int }, OmitStart = 2 },
				];
			charaInt = CharacterIntData.BASE;
			CanRestructure = true;
		}
		public CsvDataMethod(CharacterIntData cInt)
		{
			ReturnType = typeof(long);
			// argumentTypeArray = null;
			argumentTypeArrayEx = [
					new ArgTypeList{ ArgTypes = { ArgType.Int, ArgType.Int, ArgType.Int }, OmitStart = 2 },
				];
			charaInt = cInt;
			CanRestructure = true;
		}
		//public override string CheckArgumentType(string name, IOperandTerm[] arguments)
		//{
		//	if (arguments.Count < 2)
		//		return name + "関数には少なくとも2つの引数が必要です";
		//	if (arguments.Count > 3)
		//		return name + "関数の引数が多すぎます";
		//	if (arguments[0] == null)
		//		return name + "関数の1番目の引数は省略できません";
		//	if (!arguments[0].IsInteger)
		//		return name + "関数の1番目の引数が数値ではありません";
		//	if (arguments[1] == null)
		//		return name + "関数の2番目の引数は省略できません";
		//	if (arguments[1].GetOperandType() != typeof(Int64))
		//		return name + "関数の2番目の変数が数値ではありません";
		//	if (arguments.Count == 2)
		//		return null;
		//	if ((arguments[2] != null) && (arguments[2].GetOperandType() != typeof(Int64)))
		//		return name + "関数の3番目の変数が数値ではありません";
		//	return null;
		//}
		public override long GetIntValue(ExpressionMediator exm, List<AExpression> arguments)
		{
			long x = arguments[0].GetIntValue(exm);
			long y = arguments[1].GetIntValue(exm);
			long z = (arguments.Count == 3 && arguments[2] != null) ? arguments[2].GetIntValue(exm) : 0;
			if (!Config.CompatiSPChara && z != 0)
				// throw new CodeEE("SPキャラ関係の機能は標準では使用できません(互換性オプション「SPキャラを使用する」をONにしてください)");
				throw new CodeEE(trerror.SPCharacterFeatureDisabled.Text);
			return exm.VEvaluator.GetCharacterIntfromCSVData(x, charaInt, z != 0, y);
		}
	}

	private sealed class FindcharaMethod : FunctionMethod
	{
		public FindcharaMethod(bool last)
		{
			ReturnType = typeof(long);
			// argumentTypeArray = null;
			argumentTypeArrayEx = [
					new ArgTypeList{ ArgTypes = { ArgType.CharacterData | ArgType.Any, ArgType.SameAsFirst, ArgType.Int, ArgType.Int }, OmitStart = 2 },
				];
			CanRestructure = false;
			isLast = last;
		}

		readonly bool isLast;
		//public override string CheckArgumentType(string name, IOperandTerm[] arguments)
		//{
		//	//通常3つ、1つ省略可能で2～3の引数が必要。
		//	if (arguments.Count < 2)
		//		return name + "関数には少なくとも2つの引数が必要です";
		//	if (arguments.Count > 4)
		//		return name + "関数の引数が多すぎます";

		//	if (arguments[0] == null)
		//		return name + "関数の1番目の引数は省略できません";
		//	if (!(arguments[0] is VariableTerm))
		//		return name + "関数の1番目の引数の型が正しくありません";
		//	if (!(((VariableTerm)arguments[0]).Identifier.IsCharacterData))
		//		return name + "関数の1番目の引数の変数がキャラクタ変数ではありません";
		//	if (arguments[1] == null)
		//		return name + "関数の2番目の引数は省略できません";
		//	if (arguments[1].GetOperandType() != arguments[0].GetOperandType())
		//		return name + "関数の2番目の引数の型が正しくありません";
		//	//3番目は省略可能
		//	if ((arguments.Count >= 3) && (arguments[2] != null) && (arguments[2].GetOperandType() != typeof(Int64)))
		//		return name + "関数の3番目の引数の型が正しくありません";
		//	//4番目は省略可能
		//	if ((arguments.Count >= 4) && (arguments[3] != null) && (arguments[3].GetOperandType() != typeof(Int64)))
		//		return name + "関数の4番目の引数の型が正しくありません";
		//	return null;
		//}
		public override long GetIntValue(ExpressionMediator exm, List<AExpression> arguments)
		{
			VariableTerm vTerm = (VariableTerm)arguments[0];
			VariableToken varID = vTerm.Identifier;

			long elem = 0;
			if (vTerm.Identifier.IsArray1D)
				elem = vTerm.GetElementInt(1, exm);
			else if (vTerm.Identifier.IsArray2D)
			{
				elem = vTerm.GetElementInt(1, exm) << 32;
				elem += vTerm.GetElementInt(2, exm);
			}
			long startindex = 0;
			long lastindex = exm.VEvaluator.CHARANUM;
			if (arguments.Count >= 3 && arguments[2] != null)
				startindex = arguments[2].GetIntValue(exm);
			if (arguments.Count >= 4 && arguments[3] != null)
				lastindex = arguments[3].GetIntValue(exm);
			if (startindex < 0 || startindex >= exm.VEvaluator.CHARANUM)
				// throw new CodeEE((isLast ? "" : "") + "関数の第3引数(" + startindex.ToString() + ")はキャラクタ位置の範囲外です");
				throw new CodeEE(string.Format(trerror.CharacterIndexOutOfRange.Text, Name, 3, startindex));
			if (lastindex < 0 || lastindex > exm.VEvaluator.CHARANUM)
				// throw new CodeEE((isLast ? "" : "") + "関数の第4引数(" + lastindex.ToString() + ")はキャラクタ位置の範囲外です");
				throw new CodeEE(string.Format(trerror.CharacterIndexOutOfRange.Text, Name, 4, lastindex));
			long ret;
			if (varID.IsString)
			{
				string word = arguments[1].GetStrValue(exm);
				ret = VariableEvaluator.FindChara(varID, elem, word, startindex, lastindex, isLast);
			}
			else
			{
				long word = arguments[1].GetIntValue(exm);
				ret = VariableEvaluator.FindChara(varID, elem, word, startindex, lastindex, isLast);
			}
			return ret;
		}
	}

	private sealed class ExistCsvMethod : FunctionMethod
	{
		public ExistCsvMethod()
		{
			ReturnType = typeof(long);
			// argumentTypeArray = null;
			argumentTypeArrayEx = [
					new ArgTypeList{ ArgTypes = { ArgType.Int, ArgType.Int }, OmitStart = 1 },
				];
			CanRestructure = true;
		}
		//public override string CheckArgumentType(string name, IOperandTerm[] arguments)
		//{
		//	if (arguments.Count < 1)
		//		return name + "関数には少なくとも1つの引数が必要です";
		//	if (arguments.Count > 2)
		//		return name + "関数の引数が多すぎます";
		//	if (arguments[0] == null)
		//		return name + "関数の1番目の引数は省略できません";
		//	if (!arguments[0].IsInteger)
		//		return name + "関数の1番目の引数が数値ではありません";
		//	if (arguments.Count == 1)
		//		return null;
		//	if ((arguments[1] != null) && (arguments[1].GetOperandType() != typeof(Int64)))
		//		return name + "関数の2番目の変数が数値ではありません";
		//	return null;
		//}
		public override long GetIntValue(ExpressionMediator exm, List<AExpression> arguments)
		{
			long no = arguments[0].GetIntValue(exm);
			bool isSp = (arguments.Count == 2 && arguments[1] != null) ? (arguments[1].GetIntValue(exm) != 0) : false;
			if (!Config.CompatiSPChara && isSp)
				// throw new CodeEE("SPキャラ関係の機能は標準では使用できません(互換性オプション「SPキャラを使用する」をONにしてください)");
				throw new CodeEE(trerror.SPCharacterFeatureDisabled.Text);

			return exm.VEvaluator.ExistCsv(no, isSp);
		}
	}
	#endregion

	#region 汎用処理系
	private sealed class VarsizeMethod : FunctionMethod
	{
		public VarsizeMethod()
		{
			ReturnType = typeof(long);
			// argumentTypeArray = null;
			argumentTypeArrayEx = [
					new ArgTypeList{ ArgTypes = { ArgType.String, ArgType.Int }, OmitStart = 1 },
				];
			CanRestructure = true;
			//1808beta009 参照型変数の追加によりちょっと面倒になった
			HasUniqueRestructure = true;
		}
		//public override string CheckArgumentType(string name, IOperandTerm[] arguments)
		//{
		//	if (arguments.Count < 1)
		//		return name + "関数には少なくとも1つの引数が必要です";
		//	if (arguments.Count > 2)
		//		return name + "関数の引数が多すぎます";
		//	if (arguments[0] == null)
		//		return name + "関数の1番目の引数は省略できません";
		//	if (!arguments[0].IsString)
		//		return name + "関数の1番目の引数が文字列ではありません";
		//	if (arguments[0] is SingleTerm)
		//	{
		//		string varName = ((SingleTerm)arguments[0]).Text;
		//		if (GlobalStatic.IdentifierDictionary.GetVariableToken(varName, null, true) == null)
		//			return name + "関数の1番目の引数が変数名ではありません";
		//	}
		//	if (arguments.Count == 1)
		//		return null;
		//	if ((arguments[1] != null) && (arguments[1].GetOperandType() != typeof(Int64)))
		//		return name + "関数の2番目の変数が数値ではありません";
		//	if (arguments.Count == 2)
		//		return null;
		//	return null;
		//}
		public override long GetIntValue(ExpressionMediator exm, List<AExpression> arguments)
		{
			VariableToken var = GlobalStatic.IdentifierDictionary.GetVariableToken(arguments[0].GetStrValue(exm), null, true);
			if (var == null)
				// throw new CodeEE("VARSIZEの1番目の引数(\"" + arguments[0].GetStrValue(exm) + "\")が変数名ではありません");
				throw new CodeEE(string.Format(trerror.NotVariableName.Text, Name, 1, arguments[0].GetStrValue(exm)));
			int dim = 0;
			if (arguments.Count == 2 && arguments[1] != null)
				dim = (int)arguments[1].GetIntValue(exm);
			if (Config.VarsizeDimConfig && dim > 0)
				dim--;
			return var.GetLength(dim);
		}
		public override bool UniqueRestructure(ExpressionMediator exm, List<AExpression> arguments)
		{
			arguments[0].Restructure(exm);
			if (arguments.Count > 1)
				arguments[1].Restructure(exm);
			if (arguments[0] is SingleTerm && (arguments.Count == 1 || arguments[1] is SingleTerm))
			{
				VariableToken var = GlobalStatic.IdentifierDictionary.GetVariableToken(arguments[0].GetStrValue(exm), null, true);
				if (var == null || var.IsReference)//可変長の場合は定数化できない
					return false;
				return true;
			}
			return false;
		}
	}

	private sealed class CheckfontMethod : FunctionMethod
	{
		public CheckfontMethod()
		{
			ReturnType = typeof(long);
			argumentTypeArray = [typeof(string)];
			CanRestructure = true;//起動中に変わることもそうそうないはず……
		}
		public override long GetIntValue(ExpressionMediator exm, List<AExpression> arguments)
		{
			string str = arguments[0].GetStrValue(exm);
			long isInstalled = 0;
			// System.Drawingのフォント列挙はWindows(GDI+)専用。CHKFONTはCanRestructure=trueのため
			// 定数引数だと解析時に畳み込まれて実行される。非Windowsでは確認不能なので未インストール扱い。
			if (OperatingSystem.IsWindows())
			{
				using System.Drawing.Text.InstalledFontCollection ifc = new();
				foreach (FontFamily ff in ifc.Families)
				{
					#region EE_フォントファイル対応
					if (ff.Name == str)
					{
						isInstalled = 1;
						break;
					}
				}
				foreach (FontFamily ff in GlobalStatic.Pfc.Families)
				{
					if (ff.Name == str)
					{
						isInstalled = 1;
						break;
					}
				}
				#endregion
			}
			return (isInstalled);
		}

	}

	private sealed class CheckdataMethod : FunctionMethod
	{
		public CheckdataMethod(EraSaveFileType type)
		{
			ReturnType = typeof(long);
			argumentTypeArray = [typeof(long)];
			CanRestructure = false;
			this.type = type;
		}

		readonly EraSaveFileType type;
		public override long GetIntValue(ExpressionMediator exm, List<AExpression> arguments)
		{
			long target = arguments[0].GetIntValue(exm);
			if (target < 0)
				// throw new CodeEE(Name + "の引数に負の値(" + target.ToString() + ")が指定されました");
				throw new CodeEE(string.Format(trerror.ArgIsNegative.Text, Name, 1, target));
			else if (target > int.MaxValue)
				// throw new CodeEE(Name + "の引数(" + target.ToString() + ")が大きすぎます");
				throw new CodeEE(string.Format(trerror.ArgIsTooLarge.Text, Name, 1, target));
			EraDataResult result = exm.VEvaluator.CheckData((int)target, type);
			exm.VEvaluator.RESULTS = result.DataMes;
			exm.VEvaluator.RESULT_ARRAY[1] = result.Version;
			return (long)result.State;
		}
	}

	/// <summary>
	/// ファイル名をstringで指定する版・CHKVARDATAとCHKCHARADATAはこっちに分類
	/// </summary>
	private sealed class CheckdataStrMethod : FunctionMethod
	{
		public CheckdataStrMethod(EraSaveFileType type)
		{
			ReturnType = typeof(long);
			argumentTypeArray = [typeof(string)];
			CanRestructure = false;
			this.type = type;
		}

		readonly EraSaveFileType type;
		public override long GetIntValue(ExpressionMediator exm, List<AExpression> arguments)
		{
			string datFilename = arguments[0].GetStrValue(exm);
			EraDataResult result = exm.VEvaluator.CheckData(datFilename, type);
			exm.VEvaluator.RESULTS = result.DataMes;
			return (long)result.State;
		}
	}

	/// <summary>
	/// ファイル探索関数
	/// </summary>
	private sealed class FindFilesMethod : FunctionMethod
	{
		public FindFilesMethod(EraSaveFileType type)
		{
			ReturnType = typeof(long);
			// argumentTypeArray = null;
			argumentTypeArrayEx = [
					new ArgTypeList{ ArgTypes = { ArgType.String }, OmitStart = 0 },
				];
			CanRestructure = false;
			this.type = type;
		}

		readonly EraSaveFileType type;

		//public override string CheckArgumentType(string name, IOperandTerm[] arguments)
		//{
		//	if (arguments.Count > 1)
		//		return name + "関数の引数が多すぎます";
		//	if (arguments.Count == 0 || arguments[0] == null)
		//		return null;
		//	if (!arguments[0].IsString)
		//		return name + "関数の1番目の引数が文字列ではありません";
		//	return null;
		//}

		public override long GetIntValue(ExpressionMediator exm, List<AExpression> arguments)
		{
			string pattern = "*";
			if (arguments.Count > 0 && arguments[0] != null)
				pattern = arguments[0].GetStrValue(exm);
			List<string> filepathes = VariableEvaluator.GetDatFiles(type == EraSaveFileType.CharVar, pattern);
			string[] results = exm.VEvaluator.VariableData.DataStringArray[(int)(VariableCode.RESULTS & VariableCode.__LOWERCASE__)];
			if (filepathes.Count <= results.Length)
				filepathes.CopyTo(results);
			else
				filepathes.CopyTo(0, results, 0, results.Length);
			return filepathes.Count;
		}
	}


	private sealed class IsSkipMethod : FunctionMethod
	{
		public IsSkipMethod()
		{
			ReturnType = typeof(long);
			argumentTypeArray = [];
			CanRestructure = false;
		}
		public override long GetIntValue(ExpressionMediator exm, List<AExpression> arguments)
		{
			return exm.Process.SkipPrint ? 1L : 0L;
		}
	}

	private sealed class MesSkipMethod : FunctionMethod
	{
		public MesSkipMethod(bool warn)
		{
			ReturnType = typeof(long);
			argumentTypeArray = null;
			CanRestructure = false;
			this.warn = warn;
		}

		readonly bool warn;
		public override string CheckArgumentType(string name, List<AExpression> arguments)
		{
			if (arguments.Count > 0)
				// return name + "関数の引数が多すぎます";
				return string.Format(trerror.TooManyFuncArgs.Text, name);
			if (warn)
				// ParserMediator.Warn("関数MOUSESKIP()は推奨されません。代わりに関数MESSKIP()を使用してください", GlobalStatic.Process.GetScaningLine(), 1, false, false, null);
				ParserMediator.Warn(string.Format(trerror.FuncDeprecated.Text, name, "MESSKIP"), GlobalStatic.Process.GetScaningLine(), 1, false, false, null);
			return null;
		}
		public override long GetIntValue(ExpressionMediator exm, List<AExpression> arguments)
		{
			return GlobalStatic.Console.MesSkip ? 1L : 0L;
		}
	}


	private sealed class GetColorMethod : FunctionMethod
	{
		public GetColorMethod(bool isDef)
		{
			ReturnType = typeof(long);
			argumentTypeArray = [];
			CanRestructure = isDef;
			defaultColor = isDef;
		}

		readonly bool defaultColor;
		public override long GetIntValue(ExpressionMediator exm, List<AExpression> arguments)
		{
			Color color = defaultColor ? Config.ForeColor : GlobalStatic.Console.StringStyle.Color;
			return color.ToArgb() & 0xFFFFFF;
		}
	}

	private sealed class GetFocusColorMethod : FunctionMethod
	{
		public GetFocusColorMethod()
		{
			ReturnType = typeof(long);
			argumentTypeArray = [];
			CanRestructure = true;
		}
		public override long GetIntValue(ExpressionMediator exm, List<AExpression> arguments)
		{
			return Config.FocusColor.ToArgb() & 0xFFFFFF;
		}
	}

	private sealed class GetBGColorMethod : FunctionMethod
	{
		public GetBGColorMethod(bool isDef)
		{
			ReturnType = typeof(long);
			argumentTypeArray = [];
			CanRestructure = isDef;
			defaultColor = isDef;
		}

		readonly bool defaultColor;
		public override long GetIntValue(ExpressionMediator exm, List<AExpression> arguments)
		{
			Color color = defaultColor ? Config.BackColor : GlobalStatic.Console.bgColor;
			return color.ToArgb() & 0xFFFFFF;
		}
	}

	private sealed class GetStyleMethod : FunctionMethod
	{
		public GetStyleMethod()
		{
			ReturnType = typeof(long);
			argumentTypeArray = [];
			CanRestructure = false;
		}

		public override long GetIntValue(ExpressionMediator exm, List<AExpression> arguments)
		{
			FontStyle fontstyle = GlobalStatic.Console.StringStyle.FontStyle;
			long ret = 0;
			if ((fontstyle & FontStyle.Bold) == FontStyle.Bold)
				ret |= 1;
			if ((fontstyle & FontStyle.Italic) == FontStyle.Italic)
				ret |= 2;
			if ((fontstyle & FontStyle.Strikeout) == FontStyle.Strikeout)
				ret |= 4;
			if ((fontstyle & FontStyle.Underline) == FontStyle.Underline)
				ret |= 8;
			return ret;
		}
	}

	private sealed class GetFontMethod : FunctionMethod
	{
		public GetFontMethod()
		{
			ReturnType = typeof(string);
			argumentTypeArray = [];
			CanRestructure = false;
		}
		public override string GetStrValue(ExpressionMediator exm, List<AExpression> arguments)
		{
			return GlobalStatic.Console.StringStyle.Fontname;
		}
	}

	private sealed class BarStringMethod : FunctionMethod
	{
		public BarStringMethod()
		{
			ReturnType = typeof(string);
			argumentTypeArray = [typeof(long), typeof(long), typeof(long)];
			CanRestructure = true;
		}
		public override string GetStrValue(ExpressionMediator exm, List<AExpression> arguments)
		{
			long var = arguments[0].GetIntValue(exm);
			long max = arguments[1].GetIntValue(exm);
			long length = arguments[2].GetIntValue(exm);
			return ExpressionMediator.CreateBar(var, max, length);
		}
	}

	private sealed class CurrentAlignMethod : FunctionMethod
	{
		public CurrentAlignMethod()
		{
			ReturnType = typeof(string);
			argumentTypeArray = [];
			CanRestructure = false;
		}
		public override string GetStrValue(ExpressionMediator exm, List<AExpression> arguments)
		{
			if (exm.Console.Alignment == DisplayLineAlignment.LEFT)
				return "LEFT";
			else if (exm.Console.Alignment == DisplayLineAlignment.CENTER)
				return "CENTER";
			else
				return "RIGHT";
		}
	}

	private sealed class CurrentRedrawMethod : FunctionMethod
	{
		public CurrentRedrawMethod()
		{
			ReturnType = typeof(long);
			argumentTypeArray = [];
			CanRestructure = false;
		}
		public override long GetIntValue(ExpressionMediator exm, List<AExpression> arguments)
		{
			return (exm.Console.Redraw == GameView.ConsoleRedraw.None) ? 0L : 1L;
		}
	}

	private sealed class ColorFromNameMethod : FunctionMethod
	{
		public ColorFromNameMethod()
		{
			ReturnType = typeof(long);
			argumentTypeArray = [typeof(string)];
			CanRestructure = true;
		}
		public override long GetIntValue(ExpressionMediator exm, List<AExpression> arguments)
		{
			string colorName = arguments[0].GetStrValue(exm);
			Color color = Color.FromName(colorName);
			int i;
			if (color.A > 0)
				i = (color.R << 16) + (color.G << 8) + color.B;
			else
			{
				if (colorName.Equals("transparent", StringComparison.OrdinalIgnoreCase))
					// throw new CodeEE("無色透明(Transparent)は色として指定できません");
					throw new CodeEE(trerror.TransparentUnsupported.Text);
				//throw new CodeEE("指定された色名\"" + colorName + "\"は無効な色名です");
				i = -1;
			}
			return i;
		}
	}

	private sealed class ColorFromRGBMethod : FunctionMethod
	{
		public ColorFromRGBMethod()
		{
			ReturnType = typeof(long);
			argumentTypeArray = [typeof(long), typeof(long), typeof(long)];
			CanRestructure = true;
		}
		public override long GetIntValue(ExpressionMediator exm, List<AExpression> arguments)
		{
			long r = arguments[0].GetIntValue(exm);
			if (r < 0 || r > 255)
				// throw new CodeEE("第１引数が0から255の範囲外です");
				throw new CodeEE(string.Format(trerror.ArgIsOutOfRange.Text, Name, 1, r, 0, 255));
			long g = arguments[1].GetIntValue(exm);
			if (g < 0 || g > 255)
				// throw new CodeEE("第２引数が0から255の範囲外です");
				throw new CodeEE(string.Format(trerror.ArgIsOutOfRange.Text, Name, 2, g, 0, 255));
			long b = arguments[2].GetIntValue(exm);
			if (b < 0 || b > 255)
				// throw new CodeEE("第３引数が0から255の範囲外です");
				throw new CodeEE(string.Format(trerror.ArgIsOutOfRange.Text, Name, 3, b, 0, 255));
			return (r << 16) + (g << 8) + b;
		}
	}
	/// <summary>
	/// 1810 作ったけど保留
	/// </summary>
	// 使われてない
	//private sealed class GetRefMethod : FunctionMethod
	//{
	//	public GetRefMethod()
	//	{
	//		ReturnType = typeof(string);
	//		argumentTypeArray = null;
	//		CanRestructure = false;
	//	}
	//	public override string CheckArgumentType(string name, IOperandTerm[] arguments)
	//	{
	//		if (arguments.Count < 1)
	//			return name + "関数には少なくとも1つの引数が必要です";
	//		if (arguments.Count > 1)
	//			return name + "関数の引数が多すぎます";
	//		if (arguments[0] == null)
	//			return name + "関数の1番目の引数は省略できません";
	//		if (!(arguments[0] is UserDefinedRefMethodNoArgTerm))
	//			return name + "関数の1番目の引数が関数参照ではありません";
	//		return null;
	//	}
	//	public override string GetStrValue(ExpressionMediator exm, IOperandTerm[] arguments)
	//	{
	//		return ((UserDefinedRefMethodNoArgTerm)arguments[0]).GetRefName();
	//	}
	//}
	#endregion
	}
