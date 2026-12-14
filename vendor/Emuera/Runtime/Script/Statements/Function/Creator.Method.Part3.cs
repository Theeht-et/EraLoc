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
	#region html系

	private sealed class HtmlGetPrintedStrMethod : FunctionMethod
	{
		public HtmlGetPrintedStrMethod()
		{
			ReturnType = typeof(string);
			// argumentTypeArray = null;
			argumentTypeArrayEx = [
					new ArgTypeList{ ArgTypes = { ArgType.Int }, OmitStart = 0 }
				];
			CanRestructure = false;
		}

		//public override string CheckArgumentType(string name, IOperandTerm[] arguments)
		//{
		//	//通常１つ。省略可能。
		//	if (arguments.Count > 1)
		//		return name + "関数の引数が多すぎます";
		//	if (arguments.Count == 0|| arguments[0] == null)
		//		return null;
		//	if (arguments[0].GetOperandType() != typeof(Int64))
		//		return name + "関数の1番目の引数の型が正しくありません";
		//	return null;
		//}
		public override string GetStrValue(ExpressionMediator exm, List<AExpression> arguments)
		{
			long lineNo = 0;
			if (arguments.Count > 0)
				lineNo = arguments[0].GetIntValue(exm);
			if (lineNo < 0)
				// throw new CodeEE("引数を0未満にできません");
				throw new CodeEE(string.Format(trerror.ArgIsNegative.Text, Name, 1, lineNo));
			ConsoleDisplayLine[] dispLines = exm.Console.GetDisplayLines(lineNo);
			if (dispLines == null)
				return "";
			return HtmlManager.DisplayLine2Html(dispLines, true);
		}
	}

	private sealed class HtmlPopPrintingStrMethod : FunctionMethod
	{
		public HtmlPopPrintingStrMethod()
		{
			ReturnType = typeof(string);
			argumentTypeArray = [];
			CanRestructure = false;
		}

		public override string GetStrValue(ExpressionMediator exm, List<AExpression> arguments)
		{
			ConsoleDisplayLine[] dispLines = exm.Console.PopDisplayingLines();
			if (dispLines == null)
				return "";
			return HtmlManager.DisplayLine2Html(dispLines, false);
		}
	}

	private sealed class HtmlToPlainTextMethod : FunctionMethod
	{
		public HtmlToPlainTextMethod()
		{
			ReturnType = typeof(string);
			argumentTypeArray = [typeof(string)];
			CanRestructure = false;
		}
		public override string GetStrValue(ExpressionMediator exm, List<AExpression> arguments)
		{
			return HtmlManager.Html2PlainText(arguments[0].GetStrValue(exm));
		}
	}
	private sealed class HtmlEscapeMethod : FunctionMethod
	{
		public HtmlEscapeMethod()
		{
			ReturnType = typeof(string);
			argumentTypeArray = [typeof(string)];
			CanRestructure = false;
		}
		public override string GetStrValue(ExpressionMediator exm, List<AExpression> arguments)
		{
			return HtmlManager.Escape(arguments[0].GetStrValue(exm));
		}
	}
	#endregion

	#region 画像処理系
	/// <summary>
	/// argNo番目の引数をGraphicsImageのIDを示す整数値として読み取り、 GraphicsImage又はnullを返す。
	/// </summary>
	private static GraphicsImage ReadGraphics(string Name, ExpressionMediator exm, List<AExpression> arguments, int argNo)
	{
		long target = arguments[argNo].GetIntValue(exm);
		if (target < 0)//funcname + "関数:GraphicsIDに負の値(" + target.ToString() + ")が指定されました"
					   // throw new CodeEE(string.Format(Properties.Resources.RuntimeErrMesMethodGraphicsID0, Name, target));
			throw new CodeEE(string.Format(trerror.GIdIsNegative.Text, Name, target));
		else if (target > int.MaxValue)//funcname + "関数:GraphicsIDの値(" + target.ToString() + ")が大きすぎます"
									   // throw new CodeEE(string.Format(Properties.Resources.RuntimeErrMesMethodGraphicsID1, Name, target));
			throw new CodeEE(string.Format(trerror.GIdIsTooLarge.Text, Name, target));
		return AppContents.GetGraphics((int)target);
	}
	/// <summary>
	/// 引数で指定したIDのGraphicsImageを読み取り、 GraphicsImage又はnullを返す。
	/// </summary>
	public static GraphicsImage ReadGraphics(int target)
	{
		if (target < 0)//funcname + "関数:GraphicsIDに負の値(" + target.ToString() + ")が指定されました"
					   // throw new CodeEE(string.Format(Properties.Resources.RuntimeErrMesMethodGraphicsID0, Name, target));
			throw new CodeEE(string.Format(trerror.GIdIsNegative.Text, "HTML_PRINT", target));
		else if (target > int.MaxValue)//funcname + "関数:GraphicsIDの値(" + target.ToString() + ")が大きすぎます"
									   // throw new CodeEE(string.Format(Properties.Resources.RuntimeErrMesMethodGraphicsID1, Name, target));
			throw new CodeEE(string.Format(trerror.GIdIsTooLarge.Text, "HTML_PRINT", target));
		return AppContents.GetGraphics(target);
	}

	/// <summary>
	/// argNo番目の引数を整数値として読み取り、 アルファ値を含むColor構造体にして返す。
	/// </summary>
	private static Color ReadColor(string Name, ExpressionMediator exm, List<AExpression> arguments, int argNo)
	{
		long c64 = arguments[argNo].GetIntValue(exm);
		if (c64 < 0 || c64 > 0xFFFFFFFF)
			// throw new CodeEE(string.Format(Properties.Resources.RuntimeErrMesMethodColorARGB0, Name, c64));
			throw new CodeEE(string.Format(trerror.InvalidColorARGB.Text, Name, c64));
		return Color.FromArgb((int)(c64 >> 24) & 0xFF, (int)(c64 >> 16) & 0xFF, (int)(c64 >> 8) & 0xFF, (int)c64 & 0xFF);
	}

	/// <summary>
	/// argNo番目を含む2つの引数を整数値として読み取り、Point形式にして返す。
	/// </summary>
	private static Point ReadPoint(string Name, ExpressionMediator exm, List<AExpression> arguments, int argNo)
	{
		long x64 = arguments[argNo].GetIntValue(exm);
		if (x64 < int.MinValue || x64 > int.MaxValue)
			// throw new CodeEE(string.Format(Properties.Resources.RuntimeErrMesMethodDefaultArgumentOutOfRange0, Name,x64, argNo+1));
			throw new CodeEE(string.Format(trerror.ArgIsOutOfRange.Text, Name, argNo + 1, x64, int.MinValue, int.MaxValue));
		long y64 = arguments[argNo + 1].GetIntValue(exm);
		if (y64 < int.MinValue || y64 > int.MaxValue)
			// throw new CodeEE(string.Format(Properties.Resources.RuntimeErrMesMethodDefaultArgumentOutOfRange0, Name,y64, argNo+1+1));
			throw new CodeEE(string.Format(trerror.ArgIsOutOfRange.Text, Name, argNo + 2, y64, int.MinValue, int.MaxValue));
		return new Point((int)x64, (int)y64);
	}

	/// <summary>
	/// argNo番目を含む4つの引数を整数値として読み取り、Rectangle形式にして返す。
	/// </summary>
	private static Rectangle ReadRectangle(string Name, ExpressionMediator exm, List<AExpression> arguments, int argNo)
	{
		long x64 = arguments[argNo].GetIntValue(exm);
		if (x64 < int.MinValue || x64 > int.MaxValue)
			// throw new CodeEE(string.Format(Properties.Resources.RuntimeErrMesMethodDefaultArgumentOutOfRange0, Name, x64, argNo + 1));
			throw new CodeEE(string.Format(trerror.ArgIsOutOfRange.Text, Name, argNo + 1, x64, int.MinValue, int.MaxValue));
		long y64 = arguments[argNo + 1].GetIntValue(exm);
		if (y64 < int.MinValue || y64 > int.MaxValue)
			// throw new CodeEE(string.Format(Properties.Resources.RuntimeErrMesMethodDefaultArgumentOutOfRange0, Name, y64, argNo + 1 + 1));
			throw new CodeEE(string.Format(trerror.ArgIsOutOfRange.Text, Name, argNo + 2, y64, int.MinValue, int.MaxValue));

		long w64 = arguments[argNo + 2].GetIntValue(exm);
		if (w64 < int.MinValue || w64 > int.MaxValue || w64 == 0)
			// throw new CodeEE(string.Format(Properties.Resources.RuntimeErrMesMethodDefaultArgumentOutOfRange0, Name, w64, argNo + 2 + 1));
			throw new CodeEE(string.Format(trerror.ArgIsOutOfRangeExcept.Text, Name, argNo + 3, w64, int.MinValue, int.MaxValue, 0));
		long h64 = arguments[argNo + 3].GetIntValue(exm);
		if (h64 < int.MinValue || h64 > int.MaxValue || h64 == 0)
			// throw new CodeEE(string.Format(Properties.Resources.RuntimeErrMesMethodDefaultArgumentOutOfRange0, Name, h64, argNo + 3 + 1));
			throw new CodeEE(string.Format(trerror.ArgIsOutOfRangeExcept.Text, Name, argNo + 4, h64, int.MinValue, int.MaxValue, 0));
		return new Rectangle((int)x64, (int)y64, (int)w64, (int)h64);
	}

	/// <summary>
	/// argNo番目の引数を5x5のカラーマトリクス配列変数として読み取り、 5x5のfloat[][]形式にして返す。
	/// </summary>
	private static float[][] ReadColormatrix(string Name, ExpressionMediator exm, List<AExpression> arguments, int argNo)
	{
		//数値型二次元以上配列変数のはず
		FixedVariableTerm p = ((VariableTerm)arguments[argNo]).GetFixedVariableTerm(exm);
		long e1, e2;
		float[][] cm = new float[5][];
		if (p.Identifier.IsArray2D)
		{
			long[,] array;
			if (p.Identifier.IsCharacterData)
			{
				array = p.Identifier.GetArrayChara((int)p.Index1) as long[,];
				e1 = p.Index2;
				e2 = p.Index3;
			}
			else
			{
				array = p.Identifier.GetArray() as long[,];
				e1 = p.Index1;
				e2 = p.Index2;
			}
			if (e1 < 0 || e2 < 0 || e1 + 5 > array.GetLength(0) || e2 + 5 > array.GetLength(1))
				// throw new CodeEE(string.Format(Properties.Resources.RuntimeErrMesMethodGColorMatrix0, Name, e1, e2));
				throw new CodeEE(string.Format(trerror.InvalidColorMatrix.Text, Name, e1, e2));
			for (int x = 0; x < 5; x++)
			{
				cm[x] = new float[5];
				for (int y = 0; y < 5; y++)
				{
					cm[x][y] = array[e1 + x, e2 + y] / 256f;
				}
			}
		}
		if (p.Identifier.IsArray3D)
		{
			long[,,] array; long e3;
			if (p.Identifier.IsCharacterData)
			{
				throw new NotImplCodeEE();
			}
			else
			{
				array = p.Identifier.GetArray() as long[,,];
				e1 = p.Index1;
				e2 = p.Index2;
				e3 = p.Index3;
			}
			if (e1 < 0 || e1 >= array.GetLength(0))
				// throw new CodeEE(string.Format(Properties.Resources.RuntimeErrMesMethodGColorMatrix0, Name, e2, e3));
				throw new CodeEE(string.Format(trerror.InvalidColorMatrix.Text, Name, e2, e3));
			if (e2 < 0 || e3 < 0 || e2 + 5 > array.GetLength(1) || e3 + 5 > array.GetLength(2))
				// throw new CodeEE(string.Format(Properties.Resources.RuntimeErrMesMethodGColorMatrix0, Name, e2, e3));
				throw new CodeEE(string.Format(trerror.InvalidColorMatrix.Text, Name, e2, e3));
			for (int x = 0; x < 5; x++)
			{
				cm[x] = new float[5];
				for (int y = 0; y < 5; y++)
				{
					cm[x][y] = array[e1, e2 + x, e3 + y] / 256f;
				}
			}
		}
		return cm;
	}

	public sealed class GraphicsStateMethod : FunctionMethod
	{
		public GraphicsStateMethod()
		{
			ReturnType = typeof(long);
			argumentTypeArray = [typeof(long)];
			CanRestructure = false;
		}
		public override long GetIntValue(ExpressionMediator exm, List<AExpression> arguments)
		{
			if (Config.TextDrawingMode == TextDrawingMode.WINAPI)
				// throw new CodeEE(string.Format(Properties.Resources.RuntimeErrMesMethodGDIPLUSOnly, Name));
				throw new CodeEE(string.Format(trerror.GDIPlusOnly.Text, Name));
			GraphicsImage g = ReadGraphics(Name, exm, arguments, 0);
			if (!g.IsCreated)
				return 0;
			switch (Name)
			{
				case "GCREATED":
					return 1;
				case "GWIDTH":
					return g.Width;
				case "GHEIGHT":
					return g.Height;
				#region EE_GDRAWTEXTに付随する要素
				case "GGETFONTSIZE":
					return g.Fontsize;
				case "GGETFONTSTYLE":
					return g.Fontstyle;
				case "GGETPEN":
					return g.Pen.Color.ToArgb() & 0xffffffffL;
				case "GGETPENWIDTH":
					return (long)g.Pen.Width;
				case "GGETBRUSH":
					SolidBrush b = (SolidBrush)g.Brush;
					return b.Color.ToArgb() & 0xffffffffL;
					#endregion
			}
			throw new ExeEE("GraphicsState:" + Name + ":異常な分岐");
		}
	}
	#region EE_GGETFONT
	public sealed class GraphicsStateStrMethod : FunctionMethod
	{
		public GraphicsStateStrMethod()
		{
			ReturnType = typeof(string);
			argumentTypeArray = [typeof(long)];
			CanRestructure = false;
		}
		public override string GetStrValue(ExpressionMediator exm, List<AExpression> arguments)
		{
			if (Config.TextDrawingMode == TextDrawingMode.WINAPI)
				// throw new CodeEE(string.Format(Properties.Resources.RuntimeErrMesMethodGDIPLUSOnly, Name));
				throw new CodeEE(string.Format(trerror.GDIPlusOnly.Text, Name));
			GraphicsImage g = ReadGraphics(Name, exm, arguments, 0);
			if (!g.IsCreated)
				return "";
			switch (Name)
			{
				case "GGETFONT":
					return g.Fontname;
			}
			throw new ExeEE("GraphicsState:" + Name + ":Abnormal branching");
		}
	}
	#endregion

	public sealed class GraphicsGetColorMethod : FunctionMethod
	{
		public GraphicsGetColorMethod()
		{
			ReturnType = typeof(long);
			argumentTypeArray = [typeof(long), typeof(long), typeof(long)];
			CanRestructure = false;
		}
		public override long GetIntValue(ExpressionMediator exm, List<AExpression> arguments)
		{
			if (Config.TextDrawingMode == TextDrawingMode.WINAPI)
				// throw new CodeEE(string.Format(Properties.Resources.RuntimeErrMesMethodGDIPLUSOnly, Name));
				throw new CodeEE(string.Format(trerror.GDIPlusOnly.Text, Name));
			GraphicsImage g = ReadGraphics(Name, exm, arguments, 0);
			//失敗したら負の値を返す。他と戻り値違うけど仕方ないね
			if (!g.IsCreated)
				return -1;
			Point p = ReadPoint(Name, exm, arguments, 1);
			if (p.X < 0 || p.X >= g.Width || p.X < 0 || p.Y >= g.Height)
				return -1;
			Color c = g.GGetColor(p.X, p.Y);
			//Color.ToArgb()はInt32の負の値をとることがあり、Int64にうまく変換できない?（と思ったが気のせいだった
			return c.ToArgb() & 0xFFFFFFFFL;
		}
	}

	public sealed class GraphicsSetColorMethod : FunctionMethod
	{
		public GraphicsSetColorMethod()
		{
			ReturnType = typeof(long);
			argumentTypeArray = [typeof(long), typeof(long), typeof(long), typeof(long)];
			CanRestructure = false;
		}
		public override long GetIntValue(ExpressionMediator exm, List<AExpression> arguments)
		{
			if (Config.TextDrawingMode == TextDrawingMode.WINAPI)
				// throw new CodeEE(string.Format(Properties.Resources.RuntimeErrMesMethodGDIPLUSOnly, Name));
				throw new CodeEE(string.Format(trerror.GDIPlusOnly.Text, Name));
			GraphicsImage g = ReadGraphics(Name, exm, arguments, 0);
			if (!g.IsCreated)
				return 0;
			Color c = ReadColor(Name, exm, arguments, 1);
			Point p = ReadPoint(Name, exm, arguments, 2);
			if (p.X < 0 || p.X >= g.Width || p.X < 0 || p.Y >= g.Height)
				return 0;
			g.GSetColor(c, p.X, p.Y);
			return 1;
		}
	}

	public sealed class GraphicsSetBrushMethod : FunctionMethod
	{
		public GraphicsSetBrushMethod()
		{
			ReturnType = typeof(long);
			argumentTypeArray = [typeof(long), typeof(long)];
			CanRestructure = false;
		}
		public override long GetIntValue(ExpressionMediator exm, List<AExpression> arguments)
		{
			if (Config.TextDrawingMode == TextDrawingMode.WINAPI)
				// throw new CodeEE(string.Format(Properties.Resources.RuntimeErrMesMethodGDIPLUSOnly, Name));
				throw new CodeEE(string.Format(trerror.GDIPlusOnly.Text, Name));
			GraphicsImage g = ReadGraphics(Name, exm, arguments, 0);
			if (!g.IsCreated)
				return 0;
			Color c = ReadColor(Name, exm, arguments, 1);
			g.GSetBrush(new SolidBrush(c));
			return 1;
		}
	}

	#region EE_GDRAWTEXT追加に伴いGSETFONTを改良
	public sealed class GraphicsSetFontMethod : FunctionMethod
	{
		public GraphicsSetFontMethod()
		{
			ReturnType = typeof(long);
			// argumentTypeArray = new Type[] { typeof(Int64), typeof(string), typeof(Int64) };
			// argumentTypeArray = new Type[] { typeof(Int64), typeof(string), typeof(Int64), typeof(Int64) };
			argumentTypeArrayEx = [
					new ArgTypeList{ ArgTypes = { ArgType.Int, ArgType.String, ArgType.Int, ArgType.Int }, OmitStart = 2 }
				];
			CanRestructure = false;
		}
		//public override string CheckArgumentType(string name, IOperandTerm[] arguments)
		//{
		//	if (arguments.Count > 2)
		//		return null;
		//	return string.Format(Properties.Resources.SyntaxErrMesMethodDefaultArgumentNum1, name, 2);
		//}
		public override long GetIntValue(ExpressionMediator exm, List<AExpression> arguments)
		{
			if (Config.TextDrawingMode == TextDrawingMode.WINAPI)
				// throw new CodeEE(string.Format(Properties.Resources.RuntimeErrMesMethodGDIPLUSOnly, Name));
				throw new CodeEE(string.Format(trerror.GDIPlusOnly.Text, Name));
			GraphicsImage g = ReadGraphics(Name, exm, arguments, 0);
			if (!g.IsCreated)
				return 0;
			string fontname = arguments[1].GetStrValue(exm);
			long fontsize = arguments[2].GetIntValue(exm);
			FontStyle fs = FontStyle.Regular;
			if (arguments.Count > 3)
			{
				long style = arguments[3].GetIntValue(exm);

				if ((style & 1) != 0)
					fs |= FontStyle.Bold;
				if ((style & 2) != 0)
					fs |= FontStyle.Italic;
				if ((style & 4) != 0)
					fs |= FontStyle.Strikeout;
				if ((style & 8) != 0)
					fs |= FontStyle.Underline;
			}

			Font styledFont;
			try
			{
				#region EE_フォントファイル対応
				foreach (FontFamily ff in GlobalStatic.Pfc.Families)
				{
					if (ff.Name == fontname)
					{
						styledFont = new Font(ff, fontsize, fs, GraphicsUnit.Pixel);
						goto foundfont;
					}
				}
				// styledFont = new Font(fontname, fontsize, FontStyle.Regular, GraphicsUnit.Pixel);
				styledFont = new Font(fontname, fontsize, fs, GraphicsUnit.Pixel);
			}
			catch
			{
				return 0;
			}
		foundfont:
			#endregion
			// g.GSetFont(styledFont);
			g.GSetFont(styledFont, fs);
			return 1;
		}
	}
	#endregion

	public sealed class GraphicsSetPenMethod : FunctionMethod
	{
		public GraphicsSetPenMethod()
		{
			ReturnType = typeof(long);
			// 私家版のバグだと思う
			// argumentTypeArray = new Type[] { typeof(Int64), typeof(Int64) };
			argumentTypeArray = [typeof(long), typeof(long), typeof(long)];
			CanRestructure = false;
		}
		public override long GetIntValue(ExpressionMediator exm, List<AExpression> arguments)
		{
			if (Config.TextDrawingMode == TextDrawingMode.WINAPI)
				// throw new CodeEE(string.Format(Properties.Resources.RuntimeErrMesMethodGDIPLUSOnly, Name));
				throw new CodeEE(string.Format(trerror.GDIPlusOnly.Text, Name));
			GraphicsImage g = ReadGraphics(Name, exm, arguments, 0);
			if (!g.IsCreated)
				return 0;
			Color c = ReadColor(Name, exm, arguments, 1);
			long width = arguments[2].GetIntValue(exm);
			g.GSetPen(new Pen(c, width));
			return 1;
		}
	}

	#region EE_GDASHSTYLE
	public sealed class GraphicsSetDashStyleMethod : FunctionMethod
	{
		public GraphicsSetDashStyleMethod()
		{
			ReturnType = typeof(long);
			argumentTypeArray = [typeof(long), typeof(long), typeof(long)];
			CanRestructure = false;
		}
		public override long GetIntValue(ExpressionMediator exm, List<AExpression> arguments)
		{
			if (Config.TextDrawingMode == TextDrawingMode.WINAPI)
				// throw new CodeEE(string.Format(Properties.Resources.RuntimeErrMesMethodGDIPLUSOnly, Name));
				throw new CodeEE(string.Format(trerror.GDIPlusOnly.Text, Name));
			GraphicsImage g = ReadGraphics(Name, exm, arguments, 0);
			if (!g.IsCreated)
				return 0;

			g.GDashStyle(arguments[1].GetIntValue(exm), arguments[2].GetIntValue(exm));
			return 1;
		}
	}
	#endregion

	#region EE_GDRAWTEXT
	public sealed class GraphicsDrawStringMethod : FunctionMethod
	{
		public GraphicsDrawStringMethod()
		{
			ReturnType = typeof(long);
			// argumentTypeArray = new Type[] { typeof(Int64), typeof(string), typeof(Int64), typeof(Int64) };
			argumentTypeArrayEx = [
					new ArgTypeList{ ArgTypes = { ArgType.Int, ArgType.String, ArgType.Int, ArgType.Int }, OmitStart = 2 }
				];
			CanRestructure = false;
		}

		//public override string CheckArgumentType(string name, IOperandTerm[] arguments)
		//{
		//	if (arguments.Count < 2)
		//		return string.Format(Properties.Resources.SyntaxErrMesMethodDefaultArgumentNum1, name, 2);
		//	if (arguments.Count > 4)
		//		return string.Format(Properties.Resources.SyntaxErrMesMethodDefaultArgumentNum2, name);
		//	if (arguments.Count != 2 && arguments.Count != 4)
		//		return string.Format(Properties.Resources.SyntaxErrMesMethodDefaultArgumentNum0, name);

		//	for (int i = 0; i < arguments.Count; i++)
		//	{
		//		if (arguments[i] == null)
		//			return string.Format(Properties.Resources.SyntaxErrMesMethodDefaultArgumentNotNullable0, name, i + 1);

		//		if (i < argumentTypeArray.Length && argumentTypeArray[i] != arguments[i].GetOperandType())
		//			return string.Format(Properties.Resources.SyntaxErrMesMethodDefaultArgumentType0, name, i + 1);
		//	}
		//	if (arguments.Count <= 4)
		//		return null;
		//	return null;
		//}

		public override long GetIntValue(ExpressionMediator exm, List<AExpression> arguments)
		{
			if (Config.TextDrawingMode == TextDrawingMode.WINAPI)
				// throw new CodeEE(string.Format(Properties.Resources.RuntimeErrMesMethodGDIPLUSOnly, Name));
				throw new CodeEE(string.Format(trerror.GDIPlusOnly.Text, Name));
			GraphicsImage g = ReadGraphics(Name, exm, arguments, 0);
			if (!g.IsCreated)
				return 0;
			string text = arguments[1].GetStrValue(exm);
			if (arguments.Count == 2)
			{
				g.GDrawString(text, 0, 0);
			}
			else if (arguments.Count == 4)
			{
				Point p = ReadPoint(Name, exm, arguments, 2);
				g.GDrawString(text, p.X, p.Y);
			}
			//生成する画像のサイズを取得
			var bitmap = new Bitmap(16, 16);
			//Graphics canvas = Graphics.FromImage(bitmap);
			var graphics = Graphics.FromImage(bitmap);
			Font font = g.Fnt;
			if (font == null)
				font = new Font(Config.FontName, 100, GlobalStatic.Console.StringStyle.FontStyle, GraphicsUnit.Pixel);
			var size = graphics.MeasureString(text, font, int.MaxValue, StringFormat.GenericTypographic);

			//TextRenderer
			//Size tsize = TextRenderer.MeasureText(canvas, text, g.Fnt,
			//    new Size(2000, 2000), TextFormatFlags.NoPadding);
			//test用
			long[] resultArray = exm.VEvaluator.RESULT_ARRAY;
			resultArray[1] = (long)size.Width;
			resultArray[2] = (long)size.Height;
			return 1;
		}
	}
	#endregion
	#region EE_GGETTEXTSIZE
	public sealed class GraphicsGetTextSizeMethod : FunctionMethod
	{
		public GraphicsGetTextSizeMethod()
		{
			ReturnType = typeof(long);
			// argumentTypeArray = new Type[] { typeof(string), typeof(string), typeof(Int64), typeof(Int64) };
			argumentTypeArrayEx = [
					new ArgTypeList{ ArgTypes = { ArgType.String, ArgType.String, ArgType.Int, ArgType.Int }, OmitStart = 3 }
				];
			CanRestructure = false;
		}
		//public override string CheckArgumentType(string name, IOperandTerm[] arguments)
		//{
		//	if (arguments.Count > 2)
		//		return null;
		//	return string.Format(Properties.Resources.SyntaxErrMesMethodDefaultArgumentNum1, name, 2);
		//}
		public override long GetIntValue(ExpressionMediator exm, List<AExpression> arguments)
		{
			if (Config.TextDrawingMode == TextDrawingMode.WINAPI)
				// throw new CodeEE(string.Format(Properties.Resources.RuntimeErrMesMethodGDIPLUSOnly, Name));
				throw new CodeEE(string.Format(trerror.GDIPlusOnly.Text, Name));
			string text = arguments[0].GetStrValue(exm);
			//生成する画像のサイズを取得
			string fontname = arguments[1].GetStrValue(exm);
			long fontsize = arguments[2].GetIntValue(exm);
			FontStyle fs = FontStyle.Regular;
			if (arguments.Count > 3)
			{
				long style = arguments[3].GetIntValue(exm);
				if ((style & 1) != 0)
					fs |= FontStyle.Bold;
				if ((style & 2) != 0)
					fs |= FontStyle.Italic;
				if ((style & 4) != 0)
					fs |= FontStyle.Strikeout;
				if ((style & 8) != 0)
					fs |= FontStyle.Underline;
			}
			Font fnt = new(fontname, fontsize, fs, GraphicsUnit.Pixel);
			var bitmap = new Bitmap(16, 16);
			//Graphics canvas = Graphics.FromImage(bitmap);
			var graphics = Graphics.FromImage(bitmap);
			var size = graphics.MeasureString(text, fnt, int.MaxValue, StringFormat.GenericTypographic);

			//TextRenderer
			//Size tsize = TextRenderer.MeasureText(canvas, text, fnt,
			//    new Size(2000, 2000), TextFormatFlags.NoPadding);
			long[] resultArray = exm.VEvaluator.RESULT_ARRAY;
			//resultArray[1] = (Int64)tsize.Width;
			resultArray[1] = (long)size.Height;
			return (long)size.Width;
		}
	}
	#endregion
	#region EE_GDRAWGWITHROTATE
	// 使われてない
	//public sealed class GraphicsRotateMethod : FunctionMethod
	//{
	//	public GraphicsRotateMethod()
	//	{
	//		ReturnType = typeof(Int64);
	//		argumentTypeArray = new Type[] { typeof(Int64), typeof(Int64), typeof(Int64), typeof(Int64) };
	//		CanRestructure = false;
	//	}
	//	public override string CheckArgumentType(string name, IOperandTerm[] arguments)
	//	{
	//		if (arguments.Count < 2)
	//			return string.Format(Properties.Resources.SyntaxErrMesMethodDefaultArgumentNum1, name, 2);
	//		if (arguments.Count > 4)
	//			return string.Format(Properties.Resources.SyntaxErrMesMethodDefaultArgumentNum2, name);
	//		if (arguments.Count != 2 && arguments.Count != 4)
	//			return string.Format(Properties.Resources.SyntaxErrMesMethodDefaultArgumentNum0, name);
	//		return null;
	//	}
	//	public override Int64 GetIntValue(ExpressionMediator exm, IOperandTerm[] arguments)
	//	{
	//		if (Config.TextDrawingMode == TextDrawingMode.WINAPI)
	//			throw new CodeEE(string.Format(Properties.Resources.RuntimeErrMesMethodGDIPLUSOnly, Name));
	//		GraphicsImage g = ReadGraphics(Name, exm, arguments, 0);
	//		if (!g.IsCreated)
	//			return 0;
	//		Int64 angle = arguments[1].GetIntValue(exm);

	//		//座標省略してたらx/2,y/2で渡す
	//		if (arguments.Count == 2)
	//		{
	//			g.GRotate(angle, g.Width / 2, g.Height / 2);
	//		}
	//		else
	//		{
	//			Point p = ReadPoint(Name, exm, arguments, 2);
	//			g.GRotate(angle, p.X, p.Y);
	//		}
	//		return 1;
	//	}
	//}
	public sealed class GraphicsDrawGWithRotateMethod : FunctionMethod
	{
		public GraphicsDrawGWithRotateMethod()
		{
			ReturnType = typeof(long);
			// argumentTypeArray = new Type[] { typeof(Int64), typeof(Int64), typeof(Int64), typeof(Int64), typeof(Int64) };
			argumentTypeArrayEx = [
					new ArgTypeList{ ArgTypes = { ArgType.Int, ArgType.Int, ArgType.Int, ArgType.Int, ArgType.Int }, OmitStart = 3 }
				];
			CanRestructure = false;
		}
		//public override string CheckArgumentType(string name, IOperandTerm[] arguments)
		//{
		//	if (arguments.Count < 3)
		//		return string.Format(Properties.Resources.SyntaxErrMesMethodDefaultArgumentNum1, name, 3);
		//	if (arguments.Count > 5)
		//		return string.Format(Properties.Resources.SyntaxErrMesMethodDefaultArgumentNum2, name);
		//	if (arguments.Count != 3 && arguments.Count != 5)
		//		return string.Format(Properties.Resources.SyntaxErrMesMethodDefaultArgumentNum0, name);
		//	return null;
		//}
		public override long GetIntValue(ExpressionMediator exm, List<AExpression> arguments)
		{
			if (Config.TextDrawingMode == TextDrawingMode.WINAPI)
				// throw new CodeEE(string.Format(Properties.Resources.RuntimeErrMesMethodGDIPLUSOnly, Name));
				throw new CodeEE(string.Format(trerror.GDIPlusOnly.Text, Name));
			GraphicsImage dest = ReadGraphics(Name, exm, arguments, 0);
			if (!dest.IsCreated)
				return 0;
			GraphicsImage src = ReadGraphics(Name, exm, arguments, 1);
			if (!src.IsCreated)
				return 0;
			long angle = arguments[2].GetIntValue(exm);

			//座標省略してたらx/2,y/2で渡す
			if (arguments.Count == 3)
			{
				dest.GDrawGWithRotate(src, angle, src.Width / 2, src.Height / 2);
			}
			else
			{
				Point p = ReadPoint(Name, exm, arguments, 3);
				dest.GDrawGWithRotate(src, angle, p.X, p.Y);
			}
			return 1;
		}
	}
	#endregion
	#region EE_失敗作
	//brushの参照がうまくいかないので保留
	/**
	public sealed class GraphicsGetBrushMethod : FunctionMethod
	{
		public GraphicsGetBrushMethod()
		{
			ReturnType = typeof(Int64);
			 argumentTypeArray = [typeof(Int64)];
			CanRestructure = false;
		}
		public override Int64 GetIntValue(ExpressionMediator exm, IOperandTerm[] arguments)
		{
			Color c = 
			GraphicsImage g = ReadGraphics(Name, exm, arguments, 0);
			return (SolidBrush());
		}
	}
	**/
	#endregion
	#region EE_GDRAWLINE
	public sealed class GraphicsDrawLineMethod : FunctionMethod
	{
		public GraphicsDrawLineMethod()
		{
			ReturnType = typeof(long);
			argumentTypeArray = [typeof(long), typeof(long), typeof(long), typeof(long), typeof(long)];
			CanRestructure = false;
		}
		public override long GetIntValue(ExpressionMediator exm, List<AExpression> arguments)
		{
			if (Config.TextDrawingMode == TextDrawingMode.WINAPI)
				throw new CodeEE(string.Format(trerror.GDIPlusOnly.Text, Name));
			GraphicsImage g = ReadGraphics(Name, exm, arguments, 0);
			if (!g.IsCreated)
				return 0;
			Point fromP = ReadPoint(Name, exm, arguments, 1);
			Point forP = ReadPoint(Name, exm, arguments, 3);
			g.GDrawLine(fromP.X, fromP.Y, forP.X, forP.Y);
			return 1;
		}
	}
	#endregion

	public sealed class SpriteStateMethod : FunctionMethod
	{
		public SpriteStateMethod()
		{
			ReturnType = typeof(long);
			argumentTypeArray = [typeof(string)];
			CanRestructure = false;
		}
		public override long GetIntValue(ExpressionMediator exm, List<AExpression> arguments)
		{
			string imgname = arguments[0].GetStrValue(exm);
			ASprite img = AppContents.GetSprite(imgname);
			if (img == null || !img.IsCreated)
				return 0;
			switch (Name)
			{
				case "SPRITECREATED":
					return 1;
				case "SPRITEWIDTH":
					return img.DestBaseSize.Width;
				case "SPRITEHEIGHT":
					return img.DestBaseSize.Height;
				case "SPRITEPOSX":
					return img.DestBasePosition.X;
				case "SPRITEPOSY":
					return img.DestBasePosition.Y;
			}
			throw new ExeEE("SpriteStateMethod:" + Name + ":異常な分岐");
		}
	}

	public sealed class SpriteSetPosMethod : FunctionMethod
	{
		public SpriteSetPosMethod()
		{
			ReturnType = typeof(long);
			argumentTypeArray = [typeof(string), typeof(long), typeof(long)];
			CanRestructure = false;
		}
		public override long GetIntValue(ExpressionMediator exm, List<AExpression> arguments)
		{
			string imgname = arguments[0].GetStrValue(exm);
			ASprite img = AppContents.GetSprite(imgname);
			if (img == null || !img.IsCreated)
				return 0;
			Point p = ReadPoint(Name, exm, arguments, 1);
			switch (Name)
			{
				case "SPRITEMOVE":
					img.DestBasePosition.Offset(p);
					return 1;
				case "SPRITESETPOS":
					img.DestBasePosition = p;
					return 1;
			}
			throw new ExeEE("SpriteStateMethod:" + Name + ":異常な分岐");
		}
	}

	public sealed class SpriteGetColorMethod : FunctionMethod
	{
		public SpriteGetColorMethod()
		{
			ReturnType = typeof(long);
			argumentTypeArray = [typeof(string), typeof(long), typeof(long)];
			CanRestructure = false;
		}
		public override long GetIntValue(ExpressionMediator exm, List<AExpression> arguments)
		{
			string imgname = arguments[0].GetStrValue(exm);
			ASprite img = AppContents.GetSprite(imgname);
			//他と違って失敗は0ではなく負の値
			if (img == null || !img.IsCreated)
				return -1;
			Point p = ReadPoint(Name, exm, arguments, 1);
			if (p.X < 0 || p.X >= img.DestBaseSize.Width)
				return -1;
			if (p.Y < 0 || p.Y >= img.DestBaseSize.Height)
				return -1;
			Color c = img.SpriteGetColor(p.X, p.Y);
			//Color.ToArgb()はInt32の負の値をとることがあり、Int64にうまく変換できない？（と思ったが気のせいだった
			//return ((long)c.A) << 24 + c.R << 16 + c.G << 8 + c.B;
			return c.ToArgb() & 0xFFFFFFFFL;
		}
	}

	public sealed class ClientSizeMethod : FunctionMethod
	{
		public ClientSizeMethod()
		{
			ReturnType = typeof(long);
			argumentTypeArray = [];
			CanRestructure = false;
		}
		public override long GetIntValue(ExpressionMediator exm, List<AExpression> arguments)
		{
			switch (Name)
			{
				case "CLIENTWIDTH":
					return exm.Console.ClientWidth;
				case "CLIENTHEIGHT":
					return exm.Console.ClientHeight;
			}
			throw new ExeEE("ClientSize:" + Name + ":異常な分岐");
		}
	}

	public sealed class GraphicsCreateMethod : FunctionMethod
	{
		public GraphicsCreateMethod()
		{
			ReturnType = typeof(long);
			argumentTypeArray = [typeof(long), typeof(long), typeof(long)];
			CanRestructure = false;
		}
		public override long GetIntValue(ExpressionMediator exm, List<AExpression> arguments)
		{
			if (Config.TextDrawingMode == TextDrawingMode.WINAPI)
				// throw new CodeEE(string.Format(Properties.Resources.RuntimeErrMesMethodGDIPLUSOnly, Name));
				throw new CodeEE(string.Format(trerror.GDIPlusOnly.Text, Name));
			GraphicsImage g = ReadGraphics(Name, exm, arguments, 0);
			if (g.IsCreated)
				return 0;

			Point p = ReadPoint(Name, exm, arguments, 1);
			int width = p.X; int height = p.Y;
			if (width <= 0)//{0}関数:GraphicsのWidthに0以下の値({1})が指定されました
						   // throw new CodeEE(string.Format(Properties.Resources.RuntimeErrMesMethodGWidth0, Name, width));
				throw new CodeEE(string.Format(trerror.GParamIsNegative.Text, Name, "Width", width));
			else if (width > AbstractImage.MAX_IMAGESIZE)//{0}関数:GraphicsのWidthに{2}以上の値({1})が指定されました
														 // throw new CodeEE(string.Format(Properties.Resources.RuntimeErrMesMethodGWidth1, Name, width, AbstractImage.MAX_IMAGESIZE));
				throw new CodeEE(string.Format(trerror.GParamTooLarge.Text, Name, "Width", AbstractImage.MAX_IMAGESIZE, width));
			if (height <= 0)//{0}関数:GraphicsのHeightに0以下の値({1})が指定されました
							// throw new CodeEE(string.Format(Properties.Resources.RuntimeErrMesMethodGHeight0, Name, height));
				throw new CodeEE(string.Format(trerror.GParamIsNegative.Text, Name, "Height", height));
			else if (height > AbstractImage.MAX_IMAGESIZE)//{0}関数:GraphicsのHeightに{2}以上の値({1})が指定されました
														  // throw new CodeEE(string.Format(Properties.Resources.RuntimeErrMesMethodGHeight1, Name, height, AbstractImage.MAX_IMAGESIZE));
				throw new CodeEE(string.Format(trerror.GParamTooLarge.Text, Name, "Height", AbstractImage.MAX_IMAGESIZE, height));

			g.GCreate(width, height, false);
			return 1;

		}
	}

	public sealed class GraphicsCreateFromFileMethod : FunctionMethod
	{
		public GraphicsCreateFromFileMethod()
		{
			ReturnType = typeof(long);
			argumentTypeArrayEx = [
					new ArgTypeList{ ArgTypes = { ArgType.Int, ArgType.String, ArgType.Int }, OmitStart = 2 }
				];
			CanRestructure = false;
		}
		public override long GetIntValue(ExpressionMediator exm, List<AExpression> arguments)
		{
			if (Config.TextDrawingMode == TextDrawingMode.WINAPI)
				// throw new CodeEE(string.Format(Properties.Resources.RuntimeErrMesMethodGDIPLUSOnly, Name));
				throw new CodeEE(string.Format(trerror.GDIPlusOnly.Text, Name));
			GraphicsImage g = ReadGraphics(Name, exm, arguments, 0);
			if (g.IsCreated)
				return 0;

			string filename = arguments[1].GetStrValue(exm);
			bool isRelative = false;
			if (arguments.Count > 2)
				isRelative = arguments[2].GetIntValue(exm) != 0;

			Bitmap bmp = null;
			try
			{
				string filepath = filename;
				if (!Path.IsPathRooted(filepath))
				{
					if (isRelative)
						filepath = filename;
					else
						filepath = Program.ContentDir + filename;
				}
				if (!File.Exists(filepath))
					return 0;
				#region EM_私家版_webp
				// bmp = new Bitmap(filepath);
				bmp = Utils.LoadImage(filepath);
				if (bmp == null) return 0;
				#endregion
				if (bmp.Width > AbstractImage.MAX_IMAGESIZE || bmp.Height > AbstractImage.MAX_IMAGESIZE)
					return 0;
				g.GCreateFromF(bmp, Config.TextDrawingMode == TextDrawingMode.WINAPI);
			}
			catch (Exception e)
			{
				if (e is CodeEE)
					throw;
			}
			finally
			{
				if (bmp != null)
					bmp.Dispose();
			}
			//画像ファイルではなかった、などによる失敗
			if (!g.IsCreated)
				return 0;
			return 1;
		}
	}

	public sealed class GraphicsDisposeMethod : FunctionMethod
	{
		public GraphicsDisposeMethod()
		{
			ReturnType = typeof(long);
			argumentTypeArray = [typeof(long)];
			CanRestructure = false;
		}
		public override long GetIntValue(ExpressionMediator exm, List<AExpression> arguments)
		{
			if (Config.TextDrawingMode == TextDrawingMode.WINAPI)
				// throw new CodeEE(string.Format(Properties.Resources.RuntimeErrMesMethodGDIPLUSOnly, Name));
				throw new CodeEE(string.Format(trerror.GDIPlusOnly.Text, Name));
			GraphicsImage g = ReadGraphics(Name, exm, arguments, 0);
			if (!g.IsCreated)
				return 0;
			g.GDispose();
			return 1;
		}
	}
	/// <summary>
	/// SPRITECREATE(str imgName, int gID, int x, int y, int width, int height)
	/// SPRITECREATE(str imgName, int gID)
	/// </summary>
	public sealed class SpriteCreateMethod : FunctionMethod
	{
		public SpriteCreateMethod()
		{
			ReturnType = typeof(long);
			//  argumentTypeArray = [typeof(string)];
			argumentTypeArrayEx = [
					new ArgTypeList{ ArgTypes = { ArgType.String, ArgType.Int } },
					new ArgTypeList{ ArgTypes = { ArgType.String, ArgType.Int, ArgType.Int, ArgType.Int, ArgType.Int, ArgType.Int } },
				];
			CanRestructure = false;
		}
		//public override string CheckArgumentType(string name, IOperandTerm[] arguments)
		//{

		//	if (arguments.Count < 2)
		//		return string.Format(Properties.Resources.SyntaxErrMesMethodDefaultArgumentNum1, name, 2);
		//	if (arguments.Count > 6)
		//		return string.Format(Properties.Resources.SyntaxErrMesMethodDefaultArgumentNum2, name);
		//	if (arguments[0] == null)
		//		return string.Format(Properties.Resources.SyntaxErrMesMethodDefaultArgumentNotNullable0, name, 0 + 1);
		//	if (arguments[1] == null)
		//		return string.Format(Properties.Resources.SyntaxErrMesMethodDefaultArgumentNotNullable0, name, 1 + 1);
		//	if (arguments[0].GetOperandType() != typeof(string))
		//		return string.Format(Properties.Resources.SyntaxErrMesMethodDefaultArgumentType0, name, 0 + 1);
		//	if (arguments[1].GetOperandType() != typeof(Int64))
		//		return string.Format(Properties.Resources.SyntaxErrMesMethodDefaultArgumentType0, name, 1 + 1);
		//	if (arguments.Count == 2)
		//		return null;
		//	if (arguments.Count != 6)
		//		return string.Format(Properties.Resources.SyntaxErrMesMethodDefaultArgumentNum0, name);
		//	for (int i = 2; i < arguments.Count; i++)
		//	{
		//		if (arguments[i] == null)
		//			return string.Format(Properties.Resources.SyntaxErrMesMethodDefaultArgumentNotNullable0, name, i + 1);
		//		if (arguments[i].GetOperandType() != typeof(Int64))
		//			return string.Format(Properties.Resources.SyntaxErrMesMethodDefaultArgumentType0, name, i + 1);
		//	}
		//	return null;
		//}
		public override long GetIntValue(ExpressionMediator exm, List<AExpression> arguments)
		{
			if (Config.TextDrawingMode == TextDrawingMode.WINAPI)
				// throw new CodeEE(string.Format(Properties.Resources.RuntimeErrMesMethodGDIPLUSOnly, Name));
				throw new CodeEE(string.Format(trerror.GDIPlusOnly.Text, Name));
			string imgname = arguments[0].GetStrValue(exm);
			if (string.IsNullOrEmpty(imgname))
				return 0;
			ASprite img = AppContents.GetSprite(imgname);
			if (img != null && img.IsCreated)
				return 0;
			GraphicsImage g = ReadGraphics(Name, exm, arguments, 1);
			if (!g.IsCreated)
				return 0;

			Rectangle rect = new(0, 0, g.Width, g.Height);
			if (arguments.Count == 6)
			{//四角形は正でも負でもよいが親画像の外を指してはいけない
				rect = ReadRectangle(Name, exm, arguments, 2);
				#region EM_私家版_SPRITECREATE範囲制限緩和
				//if (rect.X + rect.Width < 0 || rect.X + rect.Width > g.Width || rect.Y + rect.Height < 0 || rect.Y + rect.Height > g.Height)
				//	throw new CodeEE(string.Format(Properties.Resources.RuntimeErrMesMethodCIMGCreateOutOfRange0, Name));

				if (!rect.IntersectsWith(new Rectangle(0, 0, g.Width, g.Height)))
					// throw new CodeEE(string.Format(Properties.Resources.RuntimeErrMesMethodCIMGCreateOutOfRange0, Name));
					throw new CodeEE(string.Format(trerror.ImgRefOutOfRange.Text, Name));
				#endregion
			}
			AppContents.CreateSpriteG(imgname, g, rect);
			return 1;
		}
	}

	public sealed class SpriteDisposeMethod : FunctionMethod
	{
		public SpriteDisposeMethod()
		{
			ReturnType = typeof(long);
			argumentTypeArray = [typeof(string)];
			CanRestructure = false;
		}
		public override long GetIntValue(ExpressionMediator exm, List<AExpression> arguments)
		{
			string imgname = arguments[0].GetStrValue(exm);
			ASprite img = AppContents.GetSprite(imgname);
			if (img == null || !img.IsCreated)
				return 0;
			AppContents.SpriteDispose(imgname);
			return 1;
		}
	}

	public sealed class SpriteDisposeAllMethod : FunctionMethod
	{
		public SpriteDisposeAllMethod()
		{
			ReturnType = typeof(long);
			argumentTypeArray = [typeof(long)];
			CanRestructure = false;
		}
		public override long GetIntValue(ExpressionMediator exm, List<AExpression> arguments)
		{
			return AppContents.SpriteDisposeAll(arguments[0].GetIntValue(exm) != 0);
		}
	}


	/// <summary>
	/// GCLEAR(int ID, int cARGB)
	/// </summary>
	public sealed class GraphicsClearMethod : FunctionMethod
	{
		#region EM_私家版_GCLEAR拡張
		public GraphicsClearMethod()
		{
			ReturnType = typeof(long);
			// argumentTypeArray = new Type[] { typeof(Int64), typeof(Int64) };
			argumentTypeArrayEx = [
					new ArgTypeList{ ArgTypes = { ArgType.Int, ArgType.Int } },
					new ArgTypeList{ ArgTypes = { ArgType.Int, ArgType.Int, ArgType.Int, ArgType.Int, ArgType.Int, ArgType.Int } }
				];
			argumentTypeArray = null;
			CanRestructure = false;
		}
		//public override string CheckArgumentType(string name, IOperandTerm[] arguments)
		//{

		//	if (arguments.Count != 2 && arguments.Count != 6)
		//		return string.Format("{0}関数には2つもしくは6つの引数が必要です", name);
		//	for (int i = 0; i < arguments.Count; i++)
		//	{
		//		if (arguments[i] == null)
		//			return string.Format(Properties.Resources.SyntaxErrMesMethodDefaultArgumentNotNullable0, name, i + 1);
		//		if (arguments[i].GetOperandType() != typeof(Int64))
		//			return string.Format(Properties.Resources.SyntaxErrMesMethodDefaultArgumentType0, name, i + 1);
		//	}
		//	return null;
		//}
		public override long GetIntValue(ExpressionMediator exm, List<AExpression> arguments)
		{
			if (Config.TextDrawingMode == TextDrawingMode.WINAPI)
				// throw new CodeEE(string.Format(Properties.Resources.RuntimeErrMesMethodGDIPLUSOnly, Name));
				throw new CodeEE(string.Format(trerror.GDIPlusOnly.Text, Name));
			GraphicsImage g = ReadGraphics(Name, exm, arguments, 0);
			Color c = ReadColor(Name, exm, arguments, 1);
			if (!g.IsCreated)
				return 0;
			if (arguments.Count == 2)
				g.GClear(c);
			else
				g.GClear(c, (int)arguments[2].GetIntValue(exm), (int)arguments[3].GetIntValue(exm), (int)arguments[4].GetIntValue(exm), (int)arguments[5].GetIntValue(exm));
			return 1;
		}
		#endregion
	}

	/// <summary>
	/// GFILLRECTANGLE(int ID, int cARGB, int x, int y, int width, int height)
	/// </summary>
	public sealed class GraphicsFillRectangleMethod : FunctionMethod
	{
		public GraphicsFillRectangleMethod()
		{
			ReturnType = typeof(long);
			argumentTypeArray = [typeof(long), typeof(long), typeof(long), typeof(long), typeof(long)];
			CanRestructure = false;
		}
		public override long GetIntValue(ExpressionMediator exm, List<AExpression> arguments)
		{
			if (Config.TextDrawingMode == TextDrawingMode.WINAPI)
				// throw new CodeEE(string.Format(Properties.Resources.RuntimeErrMesMethodGDIPLUSOnly, Name));
				throw new CodeEE(string.Format(trerror.GDIPlusOnly.Text, Name));
			GraphicsImage g = ReadGraphics(Name, exm, arguments, 0);
			if (!g.IsCreated)
				return 0;
			Rectangle rect = ReadRectangle(Name, exm, arguments, 1);
			g.GFillRectangle(rect);
			return 1;
		}
	}

	/// <summary>
	/// GDRAWG(int ID, int srcID, int destX, int destY, int destWidth, int destHeight, int srcX, int srcY, int srcWidth, int srcHeight)
	/// GDRAWG(int ID, int srcID, int destX, int destY, int destWidth, int destHeight, int srcX, int srcY, int srcWidth, int srcHeight, var CM)
	/// </summary>
	public sealed class GraphicsDrawGMethod : FunctionMethod
	{
		public GraphicsDrawGMethod()
		{
			ReturnType = typeof(long);
			// argumentTypeArray = null;
			argumentTypeArrayEx = [
					new ArgTypeList{ ArgTypes = { ArgType.Int, ArgType.Int,
							ArgType.Int, ArgType.Int, ArgType.Int, ArgType.Int,
							ArgType.Int, ArgType.Int, ArgType.Int, ArgType.Int, ArgType.RefInt2D | ArgType.AllowConstRef }, OmitStart = 10 },
					new ArgTypeList{ ArgTypes = { ArgType.Int, ArgType.Int,
							ArgType.Int, ArgType.Int, ArgType.Int, ArgType.Int,
							ArgType.Int, ArgType.Int, ArgType.Int, ArgType.Int, ArgType.RefInt3D | ArgType.AllowConstRef }, OmitStart = 10 },
				];
			CanRestructure = false;
			HasUniqueRestructure = true;
		}

		//public override string CheckArgumentType(string name, IOperandTerm[] arguments)
		//{
		//	if (arguments.Count < 10)
		//		return string.Format(Properties.Resources.SyntaxErrMesMethodDefaultArgumentNum1, name, 10);
		//	if (arguments.Count > 11)
		//		return string.Format(Properties.Resources.SyntaxErrMesMethodDefaultArgumentNum2, name);
		//	for (int i = 0; i < 10; i++)
		//	{
		//		if (arguments[i] == null)
		//			return string.Format(Properties.Resources.SyntaxErrMesMethodDefaultArgumentNotNullable0, name, i + 1);
		//		if (typeof(Int64) != arguments[i].GetOperandType())
		//			return string.Format(Properties.Resources.SyntaxErrMesMethodDefaultArgumentType0, name, i + 1);
		//	}
		//	if (arguments.Count == 10)
		//		return null;
		//	if (!(arguments[10] is VariableTerm varToken) || !varToken.IsInteger || (!varToken.Identifier.IsArray2D && !varToken.Identifier.IsArray3D))
		//		return string.Format(Properties.Resources.SyntaxErrMesMethodGraphicsColorMatrix0, name);
		//	return null;
		//}
		public override long GetIntValue(ExpressionMediator exm, List<AExpression> arguments)
		{
			if (Config.TextDrawingMode == TextDrawingMode.WINAPI)
				// throw new CodeEE(string.Format(Properties.Resources.RuntimeErrMesMethodGDIPLUSOnly, Name));
				throw new CodeEE(string.Format(trerror.GDIPlusOnly.Text, Name));
			GraphicsImage dest = ReadGraphics(Name, exm, arguments, 0);
			if (!dest.IsCreated)
				return 0;
			GraphicsImage src = ReadGraphics(Name, exm, arguments, 1);
			if (!src.IsCreated)
				return 0;
			Rectangle destRect = ReadRectangle(Name, exm, arguments, 2);
			Rectangle srcRect = ReadRectangle(Name, exm, arguments, 6);
			if (arguments.Count == 10 || arguments[10] == null)
			{
				dest.GDrawG(src, destRect, srcRect);
				return 1;
			}
			float[][] cm = ReadColormatrix(Name, exm, arguments, 10);
			dest.GDrawG(src, destRect, srcRect, cm);
			return 1;
		}

		public override bool UniqueRestructure(ExpressionMediator exm, List<AExpression> arguments)
		{
			for (int i = 0; i < arguments.Count; i++)
			{
				if (arguments[i] == null)
					continue;
				//11番目の引数はColorMatrixの配列を指しているので定数にしてはいけない
				if (i == 10)
					arguments[i].Restructure(exm);
				else
					arguments[i] = arguments[i].Restructure(exm);
			}
			return false;
		}
	}

	/// <summary>
	/// GDRAWGWITHMASK(int ID, int srcID, int maskID, int destX, int destY)
	/// </summary>
	public sealed class GraphicsDrawGWithMaskMethod : FunctionMethod
	{
		public GraphicsDrawGWithMaskMethod()
		{
			ReturnType = typeof(long);
			argumentTypeArray = [typeof(long), typeof(long), typeof(long), typeof(long), typeof(long)];
			CanRestructure = false;
		}


		public override long GetIntValue(ExpressionMediator exm, List<AExpression> arguments)
		{
			if (Config.TextDrawingMode == TextDrawingMode.WINAPI)
				// throw new CodeEE(string.Format(Properties.Resources.RuntimeErrMesMethodGDIPLUSOnly, Name));
				throw new CodeEE(string.Format(trerror.GDIPlusOnly.Text, Name));
			GraphicsImage dest = ReadGraphics(Name, exm, arguments, 0);
			if (!dest.IsCreated)
				return 0;
			GraphicsImage src = ReadGraphics(Name, exm, arguments, 1);
			if (!src.IsCreated)
				return 0;
			GraphicsImage mask = ReadGraphics(Name, exm, arguments, 2);
			if (!mask.IsCreated)
				return 0;
			if (src.Width != mask.Width || src.Height != mask.Height)
				return 0;
			Point destPoint = ReadPoint(Name, exm, arguments, 3);
			if (destPoint.X + src.Width > dest.Width || destPoint.Y + src.Height > dest.Height)
				return 0;
			dest.GDrawGWithMask(src, mask, destPoint);
			return 1;
		}


	}

	/// <summary>
	/// GDRAWCIMG(int ID, str imgName)
	/// GDRAWCIMG(int ID, str imgName, int destX, int destY)
	/// GDRAWCIMG(int ID, str imgName, int destX, int destY, int destWidth, int destHeight)
	/// GDRAWCIMG(int ID, str imgName, int destX, int destY, int destWidth, int destHeight, var CM)
	/// </summary>
	public sealed class GraphicsDrawSpriteMethod : FunctionMethod
	{
		public GraphicsDrawSpriteMethod()
		{
			ReturnType = typeof(long);
			// argumentTypeArray = new Type[] { typeof(Int64), typeof(string), typeof(Int64), typeof(Int64), typeof(Int64), typeof(Int64) };
			argumentTypeArrayEx = [
					new ArgTypeList{ ArgTypes = { ArgType.Int, ArgType.String } },
					new ArgTypeList{ ArgTypes = { ArgType.Int, ArgType.String, ArgType.Int, ArgType.Int } },
					new ArgTypeList{ ArgTypes = { ArgType.Int, ArgType.String, ArgType.Int, ArgType.Int, ArgType.Int, ArgType.Int, ArgType.RefInt2D | ArgType.AllowConstRef }, OmitStart = 6 },
					new ArgTypeList{ ArgTypes = { ArgType.Int, ArgType.String, ArgType.Int, ArgType.Int, ArgType.Int, ArgType.Int, ArgType.RefInt3D | ArgType.AllowConstRef }, OmitStart = 6 },
				];
			CanRestructure = false;
			HasUniqueRestructure = true;
		}

		//public override string CheckArgumentType(string name, IOperandTerm[] arguments)
		//{
		//	if (arguments.Count < 2)
		//		return string.Format(Properties.Resources.SyntaxErrMesMethodDefaultArgumentNum1, name, 2);
		//	if (arguments.Count > 7)
		//		return string.Format(Properties.Resources.SyntaxErrMesMethodDefaultArgumentNum2, name);
		//	if (arguments.Count != 2 && arguments.Count != 4 && arguments.Count != 6 && arguments.Count != 7)
		//		return string.Format(Properties.Resources.SyntaxErrMesMethodDefaultArgumentNum0, name);

		//	for (int i = 0; i < arguments.Count; i++)
		//	{
		//		if (arguments[i] == null)
		//			return string.Format(Properties.Resources.SyntaxErrMesMethodDefaultArgumentNotNullable0, name, i + 1);

		//		if (i < argumentTypeArray.Length && argumentTypeArray[i] != arguments[i].GetOperandType())
		//			return string.Format(Properties.Resources.SyntaxErrMesMethodDefaultArgumentType0, name, i + 1);
		//	}
		//	if (arguments.Count <= 6)
		//		return null;
		//	if (!(arguments[6] is VariableTerm varToken) || !varToken.IsInteger || (!varToken.Identifier.IsArray2D && !varToken.Identifier.IsArray3D))
		//		return string.Format(Properties.Resources.SyntaxErrMesMethodGraphicsColorMatrix0, name);
		//	return null;
		//}
		public override long GetIntValue(ExpressionMediator exm, List<AExpression> arguments)
		{
			if (Config.TextDrawingMode == TextDrawingMode.WINAPI)
				// throw new CodeEE(string.Format(Properties.Resources.RuntimeErrMesMethodGDIPLUSOnly, Name));
				throw new CodeEE(string.Format(trerror.GDIPlusOnly.Text, Name));
			GraphicsImage dest = ReadGraphics(Name, exm, arguments, 0);
			if (!dest.IsCreated)
				return 0;

			string imgname = arguments[1].GetStrValue(exm);
			ASprite img = AppContents.GetSprite(imgname);
			if (img == null || !img.IsCreated)
				return 0;

			Rectangle destRect = new(0, 0, img.DestBaseSize.Width, img.DestBaseSize.Height);
			if (arguments.Count == 2)
			{
				dest.GDrawCImg(img, destRect);
				return 1;
			}
			if (arguments.Count == 4)
			{
				Point p = ReadPoint(Name, exm, arguments, 2);
				destRect.X = p.X;
				destRect.Y = p.Y;
				dest.GDrawCImg(img, destRect);
				return 1;
			}
			if (arguments.Count == 6)
			{
				destRect = ReadRectangle(Name, exm, arguments, 2);
				dest.GDrawCImg(img, destRect);
				return 1;
			}
			//if (arguments.Count == 7)
			destRect = ReadRectangle(Name, exm, arguments, 2);
			float[][] cm = ReadColormatrix(Name, exm, arguments, 6);
			dest.GDrawCImg(img, destRect, cm);
			return 1;
		}

		public override bool UniqueRestructure(ExpressionMediator exm, List<AExpression> arguments)
		{
			for (int i = 0; i < arguments.Count; i++)
			{
				if (arguments[i] == null)
					continue;
				//7番目の引数はColorMatrixの配列を指しているので定数にしてはいけない
				if (i == 6)
					arguments[i].Restructure(exm);
				else
					arguments[i] = arguments[i].Restructure(exm);
			}
			return false;
		}
	}

	/// <summary>
	/// int SPRITEANIMECREATE (string name, int width, int height)
	/// </summary>
	public sealed class SpriteAnimeCreateMethod : FunctionMethod
	{
		public SpriteAnimeCreateMethod()
		{
			ReturnType = typeof(long);
			argumentTypeArray = [typeof(string), typeof(long), typeof(long)];
			CanRestructure = false;
		}
		public override long GetIntValue(ExpressionMediator exm, List<AExpression> arguments)
		{
			if (Config.TextDrawingMode == TextDrawingMode.WINAPI)
				// throw new CodeEE(string.Format(Properties.Resources.RuntimeErrMesMethodGDIPLUSOnly, Name));
				throw new CodeEE(string.Format(trerror.GDIPlusOnly.Text, Name));
			string imgname = arguments[0].GetStrValue(exm);
			if (string.IsNullOrEmpty(imgname))
				return 0;
			//リソースチェック・既に存在しているならば失敗
			ASprite img = AppContents.GetSprite(imgname);
			if (img != null && img.IsCreated)
				return 0;
			Point pos = ReadPoint(Name, exm, arguments, 1);
			if (pos.X <= 0)//{0}関数:GraphicsのWidthに0以下の値({1})が指定されました
						   // throw new CodeEE(string.Format(Properties.Resources.RuntimeErrMesMethodGWidth0, Name, pos.X));
				throw new CodeEE(string.Format(trerror.GParamIsNegative.Text, Name, "Width", pos.X));
			else if (pos.X > AbstractImage.MAX_IMAGESIZE)//{0}関数:GraphicsのWidthに{2}以上の値({1})が指定されました
														 // throw new CodeEE(string.Format(Properties.Resources.RuntimeErrMesMethodGWidth1, Name, pos.X, AbstractImage.MAX_IMAGESIZE));
				throw new CodeEE(string.Format(trerror.GParamTooLarge.Text, Name, "Width", AbstractImage.MAX_IMAGESIZE, pos.X));
			if (pos.Y <= 0)//{0}関数:GraphicsのHeightに0以下の値({1})が指定されました
						   // throw new CodeEE(string.Format(Properties.Resources.RuntimeErrMesMethodGHeight0, Name, pos.Y));
				throw new CodeEE(string.Format(trerror.GParamIsNegative.Text, Name, "Height", pos.Y));
			else if (pos.Y > AbstractImage.MAX_IMAGESIZE)//{0}関数:GraphicsのHeightに{2}以上の値({1})が指定されました
														 // throw new CodeEE(string.Format(Properties.Resources.RuntimeErrMesMethodGHeight1, Name, pos.Y, AbstractImage.MAX_IMAGESIZE));
				throw new CodeEE(string.Format(trerror.GParamTooLarge.Text, Name, "Height", AbstractImage.MAX_IMAGESIZE, pos.Y));
			AppContents.CreateSpriteAnime(imgname, pos.X, pos.Y);
			return 1;
		}
	}


	/// <summary>
	/// SPRITEANIMEADDFRAME (string name, int graphID, int x, int y, int width, int height, int offsetx, int offsety, int delay)
	/// </summary>
	public sealed class SpriteAnimeAddFrameMethod : FunctionMethod
	{
		public SpriteAnimeAddFrameMethod()
		{
			ReturnType = typeof(long);
			argumentTypeArray = [typeof(string), typeof(long), typeof(long), typeof(long), typeof(long), typeof(long), typeof(long), typeof(long), typeof(long)];
			CanRestructure = false;
		}

		public override long GetIntValue(ExpressionMediator exm, List<AExpression> arguments)
		{
			if (Config.TextDrawingMode == TextDrawingMode.WINAPI)
				// throw new CodeEE(string.Format(Properties.Resources.RuntimeErrMesMethodGDIPLUSOnly, Name));
				throw new CodeEE(string.Format(trerror.GDIPlusOnly.Text, Name));
			string imgname = arguments[0].GetStrValue(exm);
			if (string.IsNullOrEmpty(imgname))
				return 0;
			if (AppContents.GetSprite(imgname) == null)
				return 0;
			SpriteAnime img = AppContents.GetSprite(imgname) as SpriteAnime;
			if (img == null && !img.IsCreated)
				return 0;
			GraphicsImage g = ReadGraphics(Name, exm, arguments, 1);
			if (!g.IsCreated)
				return 0;
			Rectangle rect = ReadRectangle(Name, exm, arguments, 2);
			//四角形は正でなければならず、かつ親画像の外を指してはいけない
			if (rect.Width <= 0 || rect.Height <= 0 ||
				rect.X < 0 || rect.X + rect.Width > g.Width || rect.Y < 0 || rect.Y + rect.Height > g.Height)
				return 0;
			//throw new CodeEE(string.Format(Properties.Resources.RuntimeErrMesMethodCIMGCreateOutOfRange0, Name));
			Point offset = ReadPoint(Name, exm, arguments, 6);
			long delay = arguments[8].GetIntValue(exm);
			if (delay <= 0 || delay > int.MaxValue)
				return 0;
			img.AddFrame(g, rect, offset, (int)delay);
			return 1;
		}
	}


	/// <summary>
	/// CBGCLEAR
	/// </summary>
	public sealed class CBGClearMethod : FunctionMethod
	{
		public CBGClearMethod()
		{
			ReturnType = typeof(long);
			argumentTypeArray = [];
			CanRestructure = false;
		}
		public override long GetIntValue(ExpressionMediator exm, List<AExpression> arguments)
		{
			//if (Config.TextDrawingMode == TextDrawingMode.WINAPI)
			//	throw new CodeEE(string.Format(Properties.Resources.RuntimeErrMesMethodGDIPLUSOnly, Name));
			exm.Console.CBG_Clear();
			return 1;
		}
	}

	/// <summary>
	/// CBGREMOVERANGE(int zmin, int zmax)
	/// </summary>
	public sealed class CBGRemoveRangeMethod : FunctionMethod
	{
		public CBGRemoveRangeMethod()
		{
			ReturnType = typeof(long);
			argumentTypeArray = [typeof(long), typeof(long)];
			CanRestructure = false;
		}
		public override long GetIntValue(ExpressionMediator exm, List<AExpression> arguments)
		{

			long x64 = arguments[0].GetIntValue(exm);
			long y64 = arguments[1].GetIntValue(exm);
			unchecked
			{
				exm.Console.CBG_ClearRange((int)x64, (int)y64);
			}
			return 1;
		}
	}
	/// <summary>
	/// CBGCLEARBUTTON
	/// </summary>
	public sealed class CBGClearButtonMethod : FunctionMethod
	{
		public CBGClearButtonMethod()
		{
			ReturnType = typeof(long);
			argumentTypeArray = [];
			CanRestructure = false;
		}
		public override long GetIntValue(ExpressionMediator exm, List<AExpression> arguments)
		{
			//if (Config.TextDrawingMode == TextDrawingMode.WINAPI)
			//	throw new CodeEE(string.Format(Properties.Resources.RuntimeErrMesMethodGDIPLUSOnly, Name));
			exm.Console.CBG_ClearButton();
			return 1;
		}
	}
	/// <summary>
	/// CBGREMOVEBMAP
	/// </summary>
	public sealed class CBGRemoveBMapMethod : FunctionMethod
	{
		public CBGRemoveBMapMethod()
		{
			ReturnType = typeof(long);
			argumentTypeArray = [];
			CanRestructure = false;
		}
		public override long GetIntValue(ExpressionMediator exm, List<AExpression> arguments)
		{
			//if (Config.TextDrawingMode == TextDrawingMode.WINAPI)
			//	throw new CodeEE(string.Format(Properties.Resources.RuntimeErrMesMethodGDIPLUSOnly, Name));
			exm.Console.CBG_ClearBMap();
			return 1;
		}
	}
	/// <summary>
	/// CBGSETG(int ID, int x, int y, int zdepth)
	/// </summary>
	public sealed class CBGSetGraphicsMethod : FunctionMethod
	{
		public CBGSetGraphicsMethod()
		{
			ReturnType = typeof(long);
			argumentTypeArray = [typeof(long), typeof(long), typeof(long), typeof(long)];
			CanRestructure = false;
		}
		public override long GetIntValue(ExpressionMediator exm, List<AExpression> arguments)
		{
			if (Config.TextDrawingMode == TextDrawingMode.WINAPI)
				// throw new CodeEE(string.Format(Properties.Resources.RuntimeErrMesMethodGDIPLUSOnly, Name));
				throw new CodeEE(string.Format(trerror.GDIPlusOnly.Text, Name));

			GraphicsImage g = ReadGraphics(Name, exm, arguments, 0);
			if (!g.IsCreated || g.Bitmap == null)
				return 0;
			Point p = ReadPoint(Name, exm, arguments, 1);
			long z64 = arguments[3].GetIntValue(exm);
			if (z64 < int.MinValue || z64 > int.MaxValue || z64 == 0)
				// throw new CodeEE(string.Format(Properties.Resources.RuntimeErrMesMethodDefaultArgumentOutOfRange0, Name, z64, 3 + 1));
				throw new CodeEE(string.Format(trerror.ArgIsOutOfRangeExcept.Text, Name, 4, z64, int.MinValue, int.MaxValue, 0));
			exm.Console.CBG_SetGraphics(g, p.X, p.Y, (int)z64);
			return 1;

		}
	}

	/// <summary>
	/// CBGSETBMAPG(int ID, int x, int y, int zdepth)
	/// </summary>
	public sealed class CBGSetBMapGMethod : FunctionMethod
	{
		public CBGSetBMapGMethod()
		{
			ReturnType = typeof(long);
			argumentTypeArray = [typeof(long)];
			CanRestructure = false;
		}
		public override long GetIntValue(ExpressionMediator exm, List<AExpression> arguments)
		{
			if (Config.TextDrawingMode == TextDrawingMode.WINAPI)
				// throw new CodeEE(string.Format(Properties.Resources.RuntimeErrMesMethodGDIPLUSOnly, Name));
				throw new CodeEE(string.Format(trerror.GDIPlusOnly.Text, Name));

			GraphicsImage g = ReadGraphics(Name, exm, arguments, 0);
			if (!g.IsCreated || g.Bitmap == null)
				return 0;
			exm.Console.CBG_SetButtonMap(g);
			return 1;

		}
	}

	/// <summary>
	/// CBGSETCIMG(str imgName, int x, int y, int zdepth)
	/// </summary>
	public sealed class CBGSetCIMGMethod : FunctionMethod
	{
		public CBGSetCIMGMethod()
		{
			ReturnType = typeof(long);
			argumentTypeArray = [typeof(string), typeof(long), typeof(long), typeof(long)];
			CanRestructure = false;
		}
		public override long GetIntValue(ExpressionMediator exm, List<AExpression> arguments)
		{
			//if (Config.TextDrawingMode == TextDrawingMode.WINAPI)
			//	throw new CodeEE(string.Format(Properties.Resources.RuntimeErrMesMethodGDIPLUSOnly, Name));

			string imgname = arguments[0].GetStrValue(exm);
			ASprite img = AppContents.GetSprite(imgname);
			if (img == null || !img.IsCreated)
				return 0;
			Point p = ReadPoint(Name, exm, arguments, 1);
			long z64 = arguments[3].GetIntValue(exm);
			if (z64 < int.MinValue || z64 > int.MaxValue || z64 == 0)
				// throw new CodeEE(string.Format(Properties.Resources.RuntimeErrMesMethodDefaultArgumentOutOfRange0, Name, z64, 3 + 1));
				throw new CodeEE(string.Format(trerror.ArgIsOutOfRangeExcept.Text, Name, 4, z64, int.MinValue, int.MaxValue, 0));
			if (!exm.Console.CBG_SetImage(img, p.X, p.Y, (int)z64))
				return 0;
			return 1;

		}
	}

	/// <summary>
	/// CBGSETBUTTONCIMG(int button, str imgName, str imgName, int x, int y,int zdepth str tooltipmes)
	/// </summary>
	public sealed class CBGSETButtonSpriteMethod : FunctionMethod
	{
		public CBGSETButtonSpriteMethod()
		{
			ReturnType = typeof(long);
			// argumentTypeArray = new Type[] { typeof(Int64), typeof(string), typeof(string), typeof(Int64), typeof(Int64), typeof(Int64), typeof(string) };
			argumentTypeArrayEx = [
					new ArgTypeList{ ArgTypes = { ArgType.Int, ArgType.String, ArgType.String, ArgType.Int, ArgType.Int, ArgType.Int, ArgType.String }, OmitStart = 6 },
				];
			CanRestructure = false;
		}
		//public override string CheckArgumentType(string name, IOperandTerm[] arguments)
		//{

		//	if (arguments.Count < 6)
		//		return string.Format(Properties.Resources.SyntaxErrMesMethodDefaultArgumentNum1, name, 6);
		//	if (arguments.Count > 7)
		//		return string.Format(Properties.Resources.SyntaxErrMesMethodDefaultArgumentNum2, name);
		//	if (arguments.Count != 6 && arguments.Count != 7)
		//		return string.Format(Properties.Resources.SyntaxErrMesMethodDefaultArgumentNum0, name);

		//	for (int i = 0; i < arguments.Count; i++)
		//	{
		//		if (arguments[i] == null)
		//			return string.Format(Properties.Resources.SyntaxErrMesMethodDefaultArgumentNotNullable0, name, i + 1);

		//		if (i < argumentTypeArray.Length && argumentTypeArray[i] != arguments[i].GetOperandType())
		//			return string.Format(Properties.Resources.SyntaxErrMesMethodDefaultArgumentType0, name, i + 1);
		//	}
		//	return null;
		//}
		public override long GetIntValue(ExpressionMediator exm, List<AExpression> arguments)
		{
			if (Config.TextDrawingMode == TextDrawingMode.WINAPI)
				// throw new CodeEE(string.Format(Properties.Resources.RuntimeErrMesMethodGDIPLUSOnly, Name));
				throw new CodeEE(string.Format(trerror.GDIPlusOnly.Text, Name));

			long b64 = arguments[0].GetIntValue(exm);
			if (b64 < 0 || b64 > 0xFFFFFF)
				return 0;
			string imgnameN = arguments[1].GetStrValue(exm);
			ASprite imgN = AppContents.GetSprite(imgnameN);
			string imgnameB = arguments[2].GetStrValue(exm);
			ASprite imgB = AppContents.GetSprite(imgnameB);

			Point p = ReadPoint(Name, exm, arguments, 3);
			long z64 = arguments[5].GetIntValue(exm);
			if (z64 < int.MinValue || z64 > int.MaxValue || z64 == 0)
				// throw new CodeEE(string.Format(Properties.Resources.RuntimeErrMesMethodDefaultArgumentOutOfRange0, Name, z64, 5 + 1));
				throw new CodeEE(string.Format(trerror.ArgIsOutOfRangeExcept.Text, Name, 6, z64, int.MinValue, int.MaxValue, 0));
			string tooltip = null;
			if (arguments.Count > 6)
				tooltip = arguments[6].GetStrValue(exm);
			if (!exm.Console.CBG_SetButtonImage((int)b64, imgN, imgB, p.X, p.Y, (int)z64, tooltip))
				return 0;
			return 1;

		}
	}

	static readonly short[] keytoggle = new short[256];
	private sealed class GetKeyStateMethod : FunctionMethod
	{
		public GetKeyStateMethod()
		{
			ReturnType = typeof(long);
			argumentTypeArray = [typeof(long)];
			CanRestructure = false;
		}
		public override long GetIntValue(ExpressionMediator exm, List<AExpression> arguments)
		{
			if (!exm.Console.IsActive)//アクティブでないならスルー
				return 0;
			long keycode = arguments[0].GetIntValue(exm);
			if (keycode < 0 || keycode > 255)
				return 0;
			short s = WinInput.GetKeyState((int)keycode);
			short toggle = keytoggle[keycode];
			keytoggle[keycode] = (short)((s & 1) + 1);//初期値0、トグル状態に応じて1か2を代入。
			switch (Name)
			{
				case "GETKEY": return (s < 0) ? 1 : 0;
				case "GETKEYTRIGGERED": return (s < 0) && (toggle != keytoggle[keycode]) ? 1 : 0;//初回はtrue、2回目以降はトグル状態が前回と違う場合のみ1
			}
			throw new ExeEE("異常な分岐");
		}
	}

	private sealed class MousePosMethod : FunctionMethod
	{
		public MousePosMethod()
		{
			ReturnType = typeof(long);
			argumentTypeArray = [];
			CanRestructure = false;
		}
		public override long GetIntValue(ExpressionMediator exm, List<AExpression> arguments)
		{
			switch (Name)
			{
				case "MOUSEX": return exm.Console.GetMousePosition().X;
				case "MOUSEY": return exm.Console.GetMousePosition().Y;
			}
			throw new ExeEE("異常な名前");
		}
	}
	#region EE_MOUSEB
	private sealed class MouseButtonMethod : FunctionMethod
	{
		public MouseButtonMethod()
		{
			ReturnType = typeof(string);
			argumentTypeArray = [];
			CanRestructure = false;
		}
		public override string GetStrValue(ExpressionMediator exm, List<AExpression> arguments)
		{
			//if (exm.Console.SelectingButton != null)
			//	return exm.Console.SelectingButton.ToString();
			bool b = exm.Console.AlwaysRefresh;
			var picBox = exm.Console.Window?.MainPicBox;
			if (picBox == null) return "";
			Point point = picBox.PointToClient(Control.MousePosition);
			exm.Console.AlwaysRefresh = true;
			if (picBox.ClientRectangle.Contains(point))
				exm.Console.MoveMouse(point);
			exm.Console.AlwaysRefresh = b;
			if (exm.Console.PointingSring != null)
			{
				if (!exm.Console.PointingSring.IsButton)
					return "";
				if (exm.Console.PointingSring.IsInteger)
					return exm.Console.PointingSring.Input.ToString();
				return exm.Console.PointingSring.Inputs;
			}
			return "";
		}
	}
	#endregion


	private sealed class IsActiveMethod : FunctionMethod
	{
		public IsActiveMethod()
		{
			ReturnType = typeof(long);
			argumentTypeArray = [];
			CanRestructure = false;
		}
		public override long GetIntValue(ExpressionMediator exm, List<AExpression> arguments)
		{
			return exm.Console.IsActive ? 1 : 0;
		}
	}

	private sealed class SetAnimeTimerMethod : FunctionMethod
	{
		public SetAnimeTimerMethod()
		{
			ReturnType = typeof(long);
			argumentTypeArray = [typeof(long)];
			CanRestructure = false;
		}
		public override long GetIntValue(ExpressionMediator exm, List<AExpression> arguments)
		{
			long i64 = arguments[0].GetIntValue(exm);
			if (i64 < int.MinValue || i64 > short.MaxValue)
				// throw new CodeEE(string.Format(Properties.Resources.RuntimeErrMesMethodDefaultArgumentOutOfRange0, Name, i64, 1));
				throw new CodeEE(string.Format(trerror.ArgIsOutOfRange.Text, Name, 1, i64, int.MinValue, int.MaxValue));
			exm.Console.setRedrawTimer((int)i64);
			return 1;
		}
	}

	/// <summary>
	/// int SAVETEXT str text, int fileNo{, int force_savdir, int force_UTF8}
	/// </summary>
	private sealed class SaveTextMethod : FunctionMethod
	{
		public SaveTextMethod()
		{
			ReturnType = typeof(long);
			// argumentTypeArray = new Type[] { typeof(string) ,typeof(Int64), typeof(Int64), typeof(Int64) };
			argumentTypeArrayEx = [
					new ArgTypeList{ ArgTypes = { ArgType.String, ArgType.Any, ArgType.Int, ArgType.Int }, OmitStart = 2 },
				];
			CanRestructure = false;
		}
		//public override string CheckArgumentType(string name, IOperandTerm[] arguments)
		//{

		//	if (arguments.Count < 2)
		//		return string.Format(Properties.Resources.SyntaxErrMesMethodDefaultArgumentNum1, name, 2);
		//	if (arguments.Count > 4)
		//		return string.Format(Properties.Resources.SyntaxErrMesMethodDefaultArgumentNum2, name);
		//	for (int i = 0; i < arguments.Count; i++)
		//	{
		//		if (arguments[i] == null)
		//			return string.Format(Properties.Resources.SyntaxErrMesMethodDefaultArgumentNotNullable0, name, i + 1);
		//		#region EM_私家版_LoadText＆SaveText機能拡張
		//		if (i == 1 && arguments[i].GetOperandType() == typeof(string)) continue;
		//		#endregion
		//		if (i < argumentTypeArray.Length && argumentTypeArray[i] != arguments[i].GetOperandType())
		//			return string.Format(Properties.Resources.SyntaxErrMesMethodDefaultArgumentType0, name, i + 1);
		//	}
		//	return null;
		//}
		public override long GetIntValue(ExpressionMediator exm, List<AExpression> arguments)
		{
			#region EM_私家版_LoadText＆SaveText機能拡張
			//string savText = arguments[0].GetStrValue(exm);
			//Int64 i64 = arguments[1].GetIntValue(exm);
			//if (i64 < 0 || i64 > int.MaxValue)
			//	return 0;
			//bool forceSavdir = arguments.Count > 2 && (arguments[2].GetIntValue(exm) != 0);
			//bool forceUTF8 = arguments.Count > 3 && (arguments[3].GetIntValue(exm) != 0);
			//int fileIndex = (int)i64;
			//string filepath = forceSavdir ?
			//	GetSaveDataPathText(fileIndex, Config.ForceSavDir) :
			//	GetSaveDataPathText(fileIndex, Config.SavDir);
			//Encoding encoding = forceUTF8 ?
			//	Encoding.GetEncoding("UTF-8") :
			//	Config.SaveEncode;
			//try
			//{
			//	if (forceSavdir)
			//		Config.ForceCreateSavDir();
			//	else
			//		Config.Config.CreateSavDir();
			//	System.IO.File.WriteAllText(filepath, savText, encoding);
			//}
			//catch { return 0; }
			string savText = arguments[0].GetStrValue(exm), filepath;
			long i64 = -1;
			bool forceSavdir = arguments.Count > 2 && (arguments[2].GetIntValue(exm) != 0);
			bool forceUTF8 = arguments.Count > 3 && (arguments[3].GetIntValue(exm) != 0);


			if (arguments[1].GetOperandType() == typeof(long))
			{
				i64 = arguments[1].GetIntValue(exm);
				if (i64 < 0 || i64 > int.MaxValue)
					return 0;
				int fileIndex = (int)i64;
				filepath = forceSavdir ?
				GetSaveDataPathText(fileIndex, Config.ForceSavDir) :
				GetSaveDataPathText(fileIndex, Config.SavDir);
			}
			else
			{
				filepath = Utils.GetValidPath(arguments[1].GetStrValue(exm));
				if (filepath == null) return 0;
				string tmp = Path.HasExtension(filepath) ? Path.GetExtension(filepath).ToLower().Substring(1) : "";
				if (!Config.ValidExtension.Contains(tmp))
					filepath = Path.ChangeExtension(filepath, "txt");
				forceUTF8 = true;
			}

			// Encoding encoding = forceUTF8 ?
			// 	Encoding.GetEncoding("UTF-8") :
			// 	Config.SaveEncode;
			try
			{
				if (i64 >= 0)
				{
					if (forceSavdir)
						Config.ForceCreateSavDir();
					else
						Config.CreateSavDir();
				}
				else
				{
					if (filepath.LastIndexOf('\\') >= 0)
						Directory.CreateDirectory(filepath.Substring(0, filepath.LastIndexOf('\\')));
				}

				File.WriteAllText(filepath, savText, Config.SaveEncode);
			}
			catch { return 0; }
			#endregion
			return 1;
		}
	}
	/// <summary>
	/// str LOADTEXT int fileNo{, int force_savdir, int force_UTF8}
	/// </summary>
	private sealed class LoadTextMethod : FunctionMethod
	{
		public LoadTextMethod()
		{
			ReturnType = typeof(string);
			// argumentTypeArray = new Type[] { typeof(Int64), typeof(Int64), typeof(Int64) };
			argumentTypeArrayEx = [
					new ArgTypeList{ ArgTypes = { ArgType.Any, ArgType.Int, ArgType.Int }, OmitStart = 1 },
				];
			CanRestructure = false;
		}
		//public override string CheckArgumentType(string name, IOperandTerm[] arguments)
		//{

		//	if (arguments.Count < 1)
		//		return string.Format(Properties.Resources.SyntaxErrMesMethodDefaultArgumentNum1, name, 1);
		//	if (arguments.Count > 3)
		//		return string.Format(Properties.Resources.SyntaxErrMesMethodDefaultArgumentNum2, name);
		//	for (int i = 0; i < arguments.Count; i++)
		//	{
		//		if (arguments[i] == null)
		//			return string.Format(Properties.Resources.SyntaxErrMesMethodDefaultArgumentNotNullable0, name, i + 1);
		//		#region EM_私家版_LoadText＆SaveText機能拡張
		//		if (i == 0 && arguments[i].GetOperandType() == typeof(string)) continue;
		//		#endregion
		//		if (i < argumentTypeArray.Length && argumentTypeArray[i] != arguments[i].GetOperandType())
		//			return string.Format(Properties.Resources.SyntaxErrMesMethodDefaultArgumentType0, name, i + 1);
		//	}
		//	return null;
		//}
		public override string GetStrValue(ExpressionMediator exm, List<AExpression> arguments)
		{
			#region EM_私家版_LoadText＆SaveText機能拡張
			//Int64 i64 = arguments[0].GetIntValue(exm);
			//if (i64 < 0 || i64 > int.MaxValue)
			//	return "";
			//bool forceSavdir = arguments.Count > 1 && (arguments[1].GetIntValue(exm) != 0);
			//bool forceUTF8 = arguments.Count > 2 && (arguments[2].GetIntValue(exm) != 0);
			//int fileIndex = (int)i64;
			//string filepath = forceSavdir ?
			//	GetSaveDataPathText(fileIndex, Config.ForceSavDir) :
			//	GetSaveDataPathText(fileIndex, Config.SavDir);
			//Encoding encoding = forceUTF8 ?
			//	Encoding.GetEncoding("UTF-8") :
			//	Config.SaveEncode;
			//if (!System.IO.File.Exists(filepath))
			//	return "";
			//string ret;
			//try
			//{
			//	ret = System.IO.File.ReadAllText(filepath, encoding);
			//}
			//catch { return ""; }
			//return ret;
			string ret = "", filepath;
			long i64 = -1;
			bool forceSavdir = arguments.Count > 1 && (arguments[1].GetIntValue(exm) != 0);
			bool forceUTF8 = arguments.Count > 2 && (arguments[2].GetIntValue(exm) != 0);
			if (arguments[0].GetOperandType() == typeof(long))
			{
				i64 = arguments[0].GetIntValue(exm);
				if (i64 < 0 || i64 > int.MaxValue)
					return "";
				int fileIndex = (int)i64;
				filepath = forceSavdir ?
				GetSaveDataPathText(fileIndex, Config.ForceSavDir) :
				GetSaveDataPathText(fileIndex, Config.SavDir);
			}
			else
			{
				filepath = Utils.GetValidPath(arguments[0].GetStrValue(exm));
				if (filepath == null) return string.Empty;
				string tmp = Path.HasExtension(filepath) ? Path.GetExtension(filepath).ToLower().Substring(1) : "";
				if (!Config.ValidExtension.Contains(tmp))
					return "";
			}

			if (!File.Exists(filepath))
				return "";
			try
			{
				ret = File.ReadAllText(filepath, EncodingHandler.DetectEncoding(filepath));
			}
			catch { return ""; }
			//一貫性の観点で\rには死んでもらう
			return ret.Replace("\r", "");
			#endregion
		}
	}



	private static string GetSaveDataPathText(int index, string dir) { return string.Format("{0}txt{1:00}.txt", dir, index); }
	private static string GetSaveDataPathGraphics(int index) { return string.Format("{0}img{1:0000}.png", Config.SavDir, index); }

	/// <summary>
	/// int GSAVE int ID, int fileNo
	/// </summary>
	public sealed class GraphicsSaveMethod : FunctionMethod
	{
		public GraphicsSaveMethod()
		{
			ReturnType = typeof(long);
			argumentTypeArray = [typeof(long), typeof(long)];
			CanRestructure = false;
		}
		public override long GetIntValue(ExpressionMediator exm, List<AExpression> arguments)
		{
			if (Config.TextDrawingMode == TextDrawingMode.WINAPI)
				// throw new CodeEE(string.Format(Properties.Resources.RuntimeErrMesMethodGDIPLUSOnly, Name));
				throw new CodeEE(string.Format(trerror.GDIPlusOnly.Text, Name));
			GraphicsImage g = ReadGraphics(Name, exm, arguments, 0);
			if (!g.IsCreated)
				return 0;

			long i64 = arguments[1].GetIntValue(exm);
			if (i64 < 0 || i64 > int.MaxValue)
				return 0;

			string filepath = GetSaveDataPathGraphics((int)i64);
			try
			{
				Config.CreateSavDir();
				g.Bitmap.Save(filepath);
			}
			catch
			{
				return 0;
			}
			return 1;
		}
	}
	/// <summary>
	/// int GLOAD int ID, int fileNo
	/// </summary>
	public sealed class GraphicsLoadMethod : FunctionMethod
	{
		public GraphicsLoadMethod()
		{
			ReturnType = typeof(long);
			argumentTypeArray = [typeof(long), typeof(long)];
			CanRestructure = false;
		}
		public override long GetIntValue(ExpressionMediator exm, List<AExpression> arguments)
		{
			if (Config.TextDrawingMode == TextDrawingMode.WINAPI)
				// throw new CodeEE(string.Format(Properties.Resources.RuntimeErrMesMethodGDIPLUSOnly, Name));
				throw new CodeEE(string.Format(trerror.GDIPlusOnly.Text, Name));
			GraphicsImage g = ReadGraphics(Name, exm, arguments, 0);
			if (g.IsCreated)
				return 0;

			long i64 = arguments[1].GetIntValue(exm);
			if (i64 < 0 || i64 > int.MaxValue)
				return 0;

			string filepath = GetSaveDataPathGraphics((int)i64);
			Bitmap bmp = null;
			try
			{
				if (!File.Exists(filepath))
					return 0;
				#region EM_私家版_webp
				// bmp = new Bitmap(filepath);
				bmp = Utils.LoadImage(filepath);
				if (bmp == null) return 0;
				#endregion
				if (bmp.Width > AbstractImage.MAX_IMAGESIZE || bmp.Height > AbstractImage.MAX_IMAGESIZE)
					return 0;
				g.GCreateFromF(bmp, Config.TextDrawingMode == TextDrawingMode.WINAPI);
			}
			catch (Exception e)
			{
				if (e is CodeEE)
					throw;
			}
			finally
			{
				if (bmp != null)
					bmp.Dispose();
			}
			if (!g.IsCreated)
				return 0;
			return 1;
		}
	}

	#endregion

	#region EE_EXISTSOUND
	private sealed class ExistSoundMethod : FunctionMethod
	{
		public ExistSoundMethod()
		{
			ReturnType = typeof(long);
			argumentTypeArray = [typeof(string)];
			CanRestructure = false;
		}
		public override long GetIntValue(ExpressionMediator exm, List<AExpression> arguments)
		{
			string str = arguments[0].GetStrValue(exm);
			string filepath = Path.GetFullPath(".\\sound\\" + str);
			if (File.Exists(filepath))
				return 1;
			return 0;
		}
	}
	#endregion

	#region EE_EXISTFUNCTION

	public sealed class ExistFunctionMethod : FunctionMethod
	{

		public ExistFunctionMethod()
		{
			ReturnType = typeof(long);
			argumentTypeArrayEx = [
					new ArgTypeList{ ArgTypes = { ArgType.String, ArgType.Int}, OmitStart = 1 },
				];
			CanRestructure = false;
		}
		public override long GetIntValue(ExpressionMediator exm, List<AExpression> arguments)
		{
			string functionname = arguments[0].GetStrValue(exm);
			if (arguments.Count == 1 || arguments[1].GetIntValue(exm) == 0)
			{
				FunctionLabelLine func;
				if (Config.StringComparison == StringComparison.OrdinalIgnoreCase)
					func = GlobalStatic.LabelDictionary.GetNonEventLabel(functionname.ToUpper());
				else
					func = GlobalStatic.LabelDictionary.GetNonEventLabel(functionname);
				if (func == null)
					return 0;
				if (func.IsMethod)
				{
					if (func.MethodType == typeof(string))
						return 3;
					else if (func.MethodType == typeof(long))
						return 2;

				}
				return 1;
			}
			else
			{
				foreach (string funcname in GlobalStatic.Process.LabelDictionary.NoneventKeys)
				{
					if (funcname.ToUpper() == functionname.ToUpper())
					{
						FunctionLabelLine func = GlobalStatic.LabelDictionary.GetNonEventLabel(funcname);

						if (func.IsMethod)
						{
							if (func.MethodType == typeof(string))
								return 3;
							else if (func.MethodType == typeof(long))
								return 2;

						}
						return 1;
					}
				}
				return 0;
			}
		}
	}
	#endregion

	#region EE_GETMEMORYUSAGE
	private sealed class GetUsingMemoryMethod : FunctionMethod
	{
		public GetUsingMemoryMethod()
		{
			ReturnType = typeof(long);
			argumentTypeArray = [];
			CanRestructure = false;
		}
		public override long GetIntValue(ExpressionMediator exm, List<AExpression> arguments)
		{
			using (System.Diagnostics.Process memory = System.Diagnostics.Process.GetCurrentProcess())
			{
				return memory.WorkingSet64;
			}
		}
	}
	#endregion
	#region EE_CLEARMEMORY
	private sealed class ClearMemoryMethod : FunctionMethod
	{
		public ClearMemoryMethod()
		{
			ReturnType = typeof(long);
			argumentTypeArray = [];
			CanRestructure = false;
		}
		public override long GetIntValue(ExpressionMediator exm, List<AExpression> arguments)
		{
			using (System.Diagnostics.Process destmemory = System.Diagnostics.Process.GetCurrentProcess())
			{
				long destmemorysize = destmemory.WorkingSet64;
				GC.Collect();
				using (System.Diagnostics.Process memory = System.Diagnostics.Process.GetCurrentProcess())
				{
					return destmemorysize - memory.WorkingSet64;
				}
			}
		}
	}
	#endregion
	#region EE_textbox拡張
	private sealed class GetTextBoxMethod : FunctionMethod
	{
		public GetTextBoxMethod()
		{
			ReturnType = typeof(string);
			argumentTypeArray = [];
			CanRestructure = false;
		}
		public override string GetStrValue(ExpressionMediator exm, List<AExpression> arguments)
		{
			return exm.Console.Window?.TextBox?.Text ?? "";
		}
	}
	private sealed class ChangeTextBoxMethod : FunctionMethod
	{
		public ChangeTextBoxMethod()
		{
			ReturnType = typeof(long);
			argumentTypeArray = [typeof(string)];
			CanRestructure = false;
		}
		public override long GetIntValue(ExpressionMediator exm, List<AExpression> arguments)
		{
			exm.Console.Window?.ChangeTextBox(arguments[0].GetStrValue(exm));
			return 1;
		}
	}
	#endregion
	#region EE_GETERDNAME
	private sealed class ErdNameMethod : FunctionMethod
	{
		public ErdNameMethod()
		{
			ReturnType = typeof(string);
			// argumentTypeArray = null;
			argumentTypeArrayEx = [
					new ArgTypeList{ ArgTypes = { ArgType.RefAny | ArgType.AllowConstRef, ArgType.Int, ArgType.Int }, OmitStart = 2 },
				];
			CanRestructure = true;
			HasUniqueRestructure = true;
		}
		public override string GetStrValue(ExpressionMediator exm, List<AExpression> arguments)
		{
			VariableTerm vToken = (VariableTerm)arguments[0];
			string varname = "";
			if (arguments.Count > 2)
				varname = vToken.Identifier.Name + "@" + arguments[2].GetIntValue(exm);
			else
				varname = vToken.Identifier.Name;
			long value = arguments[1].GetIntValue(exm);
			if (exm.VEvaluator.Constant.TryIntegerToKeyword(out string ret, value, varname))
				return ret;
			else
				return "";
		}
		public override bool UniqueRestructure(ExpressionMediator exm, List<AExpression> arguments)
		{
			arguments[1] = arguments[1].Restructure(exm);
			return arguments[1] is SingleTerm;
		}
	}
	#endregion
	#region EE_GETDISPLAYLINE
	private sealed class GetDisplayLineMethod : FunctionMethod
	{
		public GetDisplayLineMethod()
		{
			ReturnType = typeof(string);
			// argumentTypeArray = null;
			argumentTypeArrayEx = [
					new ArgTypeList{ ArgTypes = { ArgType.Int }},
				];
			CanRestructure = false;
		}
		public override string GetStrValue(ExpressionMediator exm, List<AExpression> arguments)
		{
			//修正に失敗したので差し戻す
			//long num = arguments[0].GetIntValue(exm)-exm.Console.DeletedLines;
			long num = arguments[0].GetIntValue(exm);
			if (num < 0 || num >= exm.Console.DisplayLineList.Count)
				return "";
			else
				return exm.Console.DisplayLineList[(int)num].ToString();
		}
	}
	#endregion
	#region EE_GETDOINGFUNCTION
	private sealed class GetDoingFunctionMethod : FunctionMethod
	{
		public GetDoingFunctionMethod()
		{
			ReturnType = typeof(string);
			argumentTypeArray = [];
			CanRestructure = true;
		}
		public override string GetStrValue(ExpressionMediator exm, List<AExpression> arguments)
		{
			LogicalLine line = exm.Process.GetScaningLine();
			if ((line == null) || (line.ParentLabelLine == null))
				return "";//システム待機中のデバッグモードから呼び出し
			return line.ParentLabelLine.LabelName;
		}
	}
	#endregion
	#region EE_SystemInput拡張
	private sealed class FlowInputMethod : FunctionMethod
	{
		public FlowInputMethod()
		{
			ReturnType = typeof(long);
			argumentTypeArrayEx = new ArgTypeList[] {
					new() { ArgTypes = { ArgType.Int, ArgType.Int, ArgType.Int, ArgType.Int }, OmitStart = 1 },
				};
			CanRestructure = false;
		}
		public override long GetIntValue(ExpressionMediator exm, List<AExpression> arguments)
		{

			exm.Process.flowinputDef = arguments[0].GetIntValue(exm);
			if (arguments.Count > 1)
				exm.Process.flowinput = arguments[1].GetIntValue(exm) != 0 ? true : false ;
			if (arguments.Count > 2)
				exm.Process.flowinputCanSkip = arguments[2].GetIntValue(exm) != 0 ? true : false ;
			if (arguments.Count > 3)
				exm.Process.flowinputForceSkip = arguments[3].GetIntValue(exm) != 0 ? true : false;
			return 0;
		}
	}
	private sealed class FlowInputsMethod : FunctionMethod
	{
		public FlowInputsMethod()
		{
			ReturnType = typeof(long);
			argumentTypeArrayEx = new ArgTypeList[] {
					new() { ArgTypes = { ArgType.Int, ArgType.String }, OmitStart = 1 },
				};
			CanRestructure = false;
		}
		public override long GetIntValue(ExpressionMediator exm, List<AExpression> arguments)
		{

			exm.Process.flowinputString = arguments[0].GetIntValue(exm) != 0 ? true : false ;
			if (arguments.Count > 1)
				exm.Process.flowinputDefString = arguments[1].GetStrValue(exm);
			return 0;
		}
	}
	#endregion

	#region daughter-patch追加
	private sealed class GetMethMethod : FunctionMethod
	{
		public GetMethMethod()
		{
			ReturnType = typeof(Int64);
			// argumentTypeArray = null;
			argumentTypeArrayEx = new ArgTypeList[] {
					new ArgTypeList{ ArgTypes = { ArgType.String, ArgType.Int, ArgType.VariadicAny }, OmitStart = 1 },
				};
			CanRestructure = false;
		}

		public override Int64 GetIntValue(ExpressionMediator exm, List<AExpression> arguments)
		{
			string name = arguments[0].GetStrValue(exm);
			List<AExpression> methArgs = new List<AExpression>(arguments.Skip(2).ToArray());
			var term = GlobalStatic.IdentifierDictionary.GetFunctionMethod(GlobalStatic.LabelDictionary, name, methArgs, true);

			if (term == null)
			{
				if (arguments.Count < 2 || arguments[1] == null)
					throw new CodeEE(string.Format(trerror.NotDefinedUserFunc.Text, name));
				else
					return arguments[1].GetIntValue(exm);
			}
			else if (!term.IsInteger)
				throw new CodeEE(string.Format(trerror.IsNotInt.Text, name));
			else
				return term.GetIntValue(exm);
		}
	}
	private sealed class GetMethsMethod : FunctionMethod
	{
		public GetMethsMethod()
		{
			ReturnType = typeof(string);
			// argumentTypeArray = null;
			argumentTypeArrayEx = new ArgTypeList[] {
					new ArgTypeList{ ArgTypes = { ArgType.String, ArgType.String, ArgType.VariadicAny }, OmitStart = 1 },
				};
			CanRestructure = false;
		}
		public override string GetStrValue(ExpressionMediator exm, List<AExpression> arguments)
		{
			string name = arguments[0].GetStrValue(exm);
			List<AExpression> methArgs = new List<AExpression>(arguments.Skip(2).ToArray());
			var term = GlobalStatic.IdentifierDictionary.GetFunctionMethod(GlobalStatic.LabelDictionary, name, methArgs, true);

			if (term == null)
			{
				if (arguments.Count < 2 || arguments[1] == null)
					throw new CodeEE(string.Format(trerror.NotDefinedUserFunc.Text, name));
				else
					return arguments[1].GetStrValue(exm);
			}
			else if (!term.IsString)
				throw new CodeEE(string.Format(trerror.IsNotStr.Text, name));
			else
				return term.GetStrValue(exm);
		}
	}
	private sealed class ExistMethMethod : FunctionMethod
	{
		public ExistMethMethod()
		{
			ReturnType = typeof(Int64);
			argumentTypeArray = new Type[] { typeof(string) };
			CanRestructure = true;
		}

		public override Int64 GetIntValue(ExpressionMediator exm, List<AExpression> arguments)
		{
			string name = arguments[0].GetStrValue(exm);
			AExpression term;
			try
			{
				term = GlobalStatic.IdentifierDictionary.GetFunctionMethod(GlobalStatic.LabelDictionary, name, new List<AExpression>(), true);
			}
			catch (CodeEE)
			{
				return 0;
			}

			if (term == null)
			{
				return 0;
			}
			else
			{
				Int64 res = 0;
				if (term.IsInteger) res |= 1;
				if (term.IsString) res |= 2;
				return res;
			}
		}
	}

	#endregion
	//Bitmap Cache
	#region Bitmap Cache
	private sealed class BitmapCacheEnableMethod : FunctionMethod
	{
		public BitmapCacheEnableMethod()
		{
			ReturnType = typeof(long);
			// argumentTypeArray = null;
			argumentTypeArrayEx = [
					new ArgTypeList{ ArgTypes = { ArgType.Int }, OmitStart = 1 },
				];
			CanRestructure = false;
		}
		public override long GetIntValue(ExpressionMediator exm, List<AExpression> arguments)
		{
			long argument0 = arguments[0].GetIntValue(exm);
			GlobalStatic.Console.bitmapCacheEnabledForNextLine = argument0 != 0;
			return 0;
		}
	}
	#endregion

	//HOTKEY STATE
	private sealed class HotkeyStateMethod : FunctionMethod
	{
		public HotkeyStateMethod()
		{
			ReturnType = typeof(Int64);
			// argumentTypeArray = null;
			argumentTypeArrayEx = [
					new ArgTypeList{ ArgTypes = { ArgType.Int, ArgType.Int}, OmitStart = 1 },
				];
			CanRestructure = false;
		}
		public override Int64 GetIntValue(ExpressionMediator exm, List<AExpression> arguments)
		{
			Int64 argument0 = arguments[0].GetIntValue(exm);
			Int64 argument1 = arguments[1].GetIntValue(exm);
			GlobalStatic.Console.Window?.hotkeyState?.HotkeyStateSet((nint)argument0, (nint)argument1);
			return 0;
		}
	}

	private sealed class HotkeyStateInitMethod : FunctionMethod
	{
		public HotkeyStateInitMethod()
		{
			ReturnType = typeof(Int64);
			// argumentTypeArray = null;
			argumentTypeArrayEx = [
					new ArgTypeList{ ArgTypes = { ArgType.Int}, OmitStart = 1 },
				];
			CanRestructure = false;
		}
		public override Int64 GetIntValue(ExpressionMediator exm, List<AExpression> arguments)
		{
			Int64 argument0 = arguments[0].GetIntValue(exm);
			GlobalStatic.Console.Window?.hotkeyState?.HotkeyStateInit((nint)argument0);
			return 0;
		}
	}
	#region EE_OUTPUTLOG拡張
	private sealed class OutputlogMethod : FunctionMethod
	{
		public OutputlogMethod()
		{
			ReturnType = typeof(Int64);
			// argumentTypeArray = null;
			argumentTypeArrayEx = [
					new ArgTypeList{ ArgTypes = { ArgType.String, ArgType.Int}, OmitStart = 0 },
				];
			CanRestructure = false;
		}
		public override Int64 GetIntValue(ExpressionMediator exm, List<AExpression> arguments)
		{
			string filename = "";
			if (arguments.Count > 0)
				filename = arguments[0].GetStrValue(exm);
			bool hideInfo = false;
			if (arguments.Count > 1)
				hideInfo = arguments[1].GetIntValue(exm) == 1;

	
			exm.Console.OutputLog(filename, hideInfo);
			return 1;
		}

	}
		#endregion
	}
