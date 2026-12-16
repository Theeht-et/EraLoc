using MinorShift.Emuera.Forms;
using MinorShift.Emuera.GameView;
using MinorShift.Emuera.Runtime;
using MinorShift.Emuera.Runtime.Config;
using MinorShift.Emuera.Runtime.Config.JSON;
using MinorShift.Emuera.Runtime.Script.Parser;
using MinorShift.Emuera.Runtime.Utils;
using MinorShift.Emuera.Runtime.Utils.EvilMask;
using MinorShift.Emuera.UI.Game;
using MinorShift.Emuera.UI.Game.Image;
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using static MinorShift.Emuera.Runtime.Utils.EvilMask.Utils;
using EProcess = MinorShift.Emuera.GameProc.Process;

namespace MinorShift.Emuera.Headless;

public sealed record HeadlessButton(string Text, string Value, bool IsInteger);

public sealed record HeadlessStepResult(
    bool IsWaitingForInput,
    string? PendingInputType,
    int WaitSkippedCount,
    IReadOnlyList<string> OutputLines,
    IReadOnlyList<HeadlessButton> Buttons,
    IReadOnlyList<string> Errors
);

/// <summary>
/// 阶段 2 完整无头运行时控制台：
/// 1) 精确维护 LineCount / NewLine / deleteLine / ClearDisplay 状态，避免 WHILE LINECOUNT < N 死循环；
/// 2) 自动跳过 WAIT / TWAIT 阻塞并计数；
/// 3) 结构化捕获输出文本、按钮列表、运行时错误与待输入请求；
/// 4) 使用纯托管 StringMeasure，零 WinForms / Win32 PInvoke 依赖。
/// </summary>
internal sealed class HeadlessRuntimeConsole : IConsoleOutput
{
    private readonly StringMeasure _strMeasure = new();
    private int _lineCount;

    private readonly List<(int ZDepth, string Kind, int? ButtonValue)> _cbgEntries = [];
    private GraphicsImage? _cbgButtonMap;
    private readonly Dictionary<string, (long Depth, float Opacity)> _backgroundImages = new(StringComparer.OrdinalIgnoreCase);
    private string _windowTitle = string.Empty;
    private string _stBar = string.Empty;

    public List<string> Lines { get; } = [];
    public List<HeadlessButton> Buttons { get; } = [];
    public List<string> Errors { get; } = [];
    public List<MinorShift.Emuera.Analysis.Diagnostic> InitDiagnostics { get; } = [];
    private bool _collectingInitDiagnostics = true;
    public List<string> HtmlIslands { get; } = [];
    public InputRequest? PendingInput { get; private set; }
    public int WaitCount { get; private set; }
    public int InputCount { get; private set; }

    public bool IsRunning { get; set; } = true;
    public bool RunERBFromMemory { get; set; }
    public bool IsActive => true;
    public bool IsTimeOut => false;
    public bool Enabled => false;
    public bool EmptyLine => Lines.Count == 0;
    public bool noOutputLog { get; set; } = true;
    public bool MesSkip { get; set; } = true;
    public bool AlwaysRefresh { get; set; }
    public bool UseSetColorStyle { get; set; }
    public bool UseUserStyle { get; set; }
    public bool updatedGeneration { get; set; }
    public bool LastLineIsEmpty => false;
    public bool LastLineIsTemporary => false;
    public int LastButtonGeneration => 0;
    public int NewButtonGeneration => 0;
    public int GetLineNo => _lineCount;
    public long LineCount => _lineCount;
    public int ClientWidth => Config.WindowX > 0 ? Config.WindowX : 800;
    public int ClientHeight => Config.WindowY > 0 ? Config.WindowY : 600;
    public Color bgColor { get; set; }
    public DisplayLineAlignment Alignment { get; set; }
    public ConsoleRedraw Redraw => ConsoleRedraw.Normal;
    public StringStyle StringStyle => default;
    public StringMeasure StrMeasure => _strMeasure;
    public PrintStringBuffer PrintBuffer => null!;
    public List<ConsoleDisplayLine> DisplayLineList => [];
    public Dictionary<int, List<AConsoleDisplayNode>> EscapedParts => [];
    public ConsoleButtonString PointingSring => null!;
    public ConsoleDisplayLine[] GetDisplayLines(long lineNo) => [];
    public ConsoleDisplayLine[] PopDisplayingLines() => [];
    public int GetLinePointY(int lineNo) => 0;
    public MainWindow Window => null!;
    public ConsoleButtonString[] bitmapCacheArray => [];
    public nint bitmapCacheArrayIndex { get; set; }
    public bool bitmapCacheEnabledForNextLine { get; set; }

    public void BeginNewStep()
    {
        _collectingInitDiagnostics = false;
        Lines.Clear();
        Buttons.Clear();
        Errors.Clear();
        PendingInput = null;
        WaitCount = 0;
        IsRunning = true;
    }

    public void UpdateGeneration() { }
    public void forceUpdateGeneration() { }
    public void SetRedraw(long i) { }
    public void setRedrawTimer(int tickcount) { }
    public void RefreshStrings(bool force_Paint) { }
    public void ReloadErbFinished() { }

    public void Print(string str, bool lineEnd = true)
    {
        if (!string.IsNullOrEmpty(str)) Lines.Add(str);
    }

    public void PrintC(string str, bool alignmentRight)
    {
        if (!string.IsNullOrEmpty(str)) Lines.Add(str);
    }

    public void PrintSingleLine(string str)
    {
        if (!string.IsNullOrEmpty(str)) Lines.Add(str);
        _lineCount++;
    }

    public void PrintSingleLine(string str, bool temporary)
    {
        if (!string.IsNullOrEmpty(str)) Lines.Add(str);
        if (!temporary) _lineCount++;
    }

    public void PrintPlain(string str)
    {
        if (!string.IsNullOrEmpty(str)) Lines.Add(str);
    }

    public void PrintPlainWithSingleLineFix(string str)
    {
        if (!string.IsNullOrEmpty(str)) Lines.Add(str);
        _lineCount++;
    }

    public void PrintError(string str)
    {
        if (!string.IsNullOrEmpty(str))
        {
            Errors.Add(str);
            if (_collectingInitDiagnostics)
                InitDiagnostics.Add(new MinorShift.Emuera.Analysis.Diagnostic { Level = 3, File = null, Line = 0, Message = str });
        }
    }

    public void PrintSystemLine(string str)
    {
        if (!string.IsNullOrEmpty(str)) Lines.Add(str);
    }

    public void PrintWarning(string str, ScriptPosition? position, int level)
    {
        if (_collectingInitDiagnostics && level >= 1)
            InitDiagnostics.Add(new MinorShift.Emuera.Analysis.Diagnostic { Level = level, File = position?.Filename, Line = position?.LineNo ?? 0, Message = str });
        if (level >= 2)
            Errors.Add($"L{level} {position?.Filename}:{position?.LineNo} {str}");
    }

    public void PrintErrorButton(string str, ScriptPosition? pos, int level = 0)
    {
        if (_collectingInitDiagnostics && level >= 1)
            InitDiagnostics.Add(new MinorShift.Emuera.Analysis.Diagnostic { Level = level, File = pos?.Filename, Line = pos?.LineNo ?? 0, Message = str });
        Errors.Add($"ERRBTN L{level} {pos?.Filename}:{pos?.LineNo} {str}");
    }

    public void PrintFlush(bool force) { }
    public void PrintTemporaryLine(string str) { }
    public void PrintBar() { Lines.Add("----"); }
    public void printCustomBar(string barStr, bool isConst) { Lines.Add(barStr); }

    public void PrintButton(string str, string p)
    {
        Buttons.Add(new HeadlessButton(str, p, false));
        Lines.Add(str);
    }

    public void PrintButton(string str, long p)
    {
        Buttons.Add(new HeadlessButton(str, p.ToString(CultureInfo.InvariantCulture), true));
        Lines.Add(str);
    }

    public void PrintButtonC(string str, string p, bool isRight)
    {
        Buttons.Add(new HeadlessButton(str, p, false));
        Lines.Add(str);
    }

    public void PrintButtonC(string str, long p, bool isRight)
    {
        Buttons.Add(new HeadlessButton(str, p.ToString(CultureInfo.InvariantCulture), true));
        Lines.Add(str);
    }

    private void ExtractHtmlButtons(string html)
    {
        try
        {
            var displayLines = HtmlManager.Html2DisplayLine(html, _strMeasure, this);
            if (displayLines != null)
            {
                foreach (var dl in displayLines)
                {
                    if (dl?.Buttons == null) continue;
                    foreach (var btn in dl.Buttons)
                    {
                        if (btn != null && btn.IsButton)
                        {
                            string val = btn.IsInteger
                                ? btn.Input.ToString(CultureInfo.InvariantCulture)
                                : (btn.Inputs ?? string.Empty);
                            Buttons.Add(new HeadlessButton(btn.ToString(), val, btn.IsInteger));
                        }
                    }
                }
            }
        }
        catch (CodeEE ex)
        {
            Errors.Add($"HTML_PRINT_ERROR: {ex.Message}");
        }
        catch (EmueraException ex)
        {
            Errors.Add($"HTML_PRINT_ERROR: {ex.Message}");
        }
        catch (Exception ex) when (ex is PlatformNotSupportedException or TypeInitializationException or DllNotFoundException)
        {
            // Fallback button extraction when Win32/GDI+ FontFactory PInvoke is unavailable on Linux headless
            foreach (Match m in Regex.Matches(html, @"<button\b[^>]*\bvalue\s*=\s*(?:'([^']*)'|""([^""]*)"")[^>]*>(.*?)</button>", RegexOptions.IgnoreCase | RegexOptions.Singleline))
            {
                string val = m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Value;
                string inner = Regex.Replace(m.Groups[3].Value, "<[^>]+>", string.Empty).Trim();
                bool isInt = long.TryParse(val, NumberStyles.Integer, CultureInfo.InvariantCulture, out _);
                Buttons.Add(new HeadlessButton(inner, val, isInt));
            }
        }
    }

    public void PrintHtml(string str, bool toPrintBuffer)
    {
        if (!string.IsNullOrEmpty(str))
        {
            ExtractHtmlButtons(str);
            Lines.Add(str);
        }
        if (!toPrintBuffer) _lineCount++;
    }

    public void PrintHTMLIsland(string html)
    {
        if (string.IsNullOrEmpty(html)) return;
        HtmlIslands.Add(html);
        ExtractHtmlButtons(html);
    }

    public void ClearHTMLIsland()
    {
        HtmlIslands.Clear();
    }

    public void PrintImg(string name, string nameb, string namem, MixedNum height, MixedNum width, MixedNum ypos) { }
    public void PrintShape(string type, MixedNum[] param) { }

    public void NewLine()
    {
        _lineCount++;
    }

    public void deleteLine(int argNum)
    {
        _lineCount = Math.Max(0, _lineCount - Math.Max(0, argNum));
    }

    public void ClearText()
    {
        _lineCount = 0;
        Lines.Clear();
        Buttons.Clear();
    }

    public void ClearDisplay()
    {
        _lineCount = 0;
        Lines.Clear();
        Buttons.Clear();
    }

    public void ResetStyle() { }
    public void SetStringStyle(FontStyle fs) { }
    public void SetStringStyle(Color color) { }
    public void SetBgColor(Color color) { }
    public void SetFont(string fontname) { }
    public void SetToolTipColor(Color foreColor, Color backColor) { }
    public void SetToolTipDelay(int delay) { }
    public void SetToolTipDuration(int duration) { }
    public void SetToolTipFontName(string fn) { }
    public void SetToolTipFontSize(long fs) { }
    public void SetToolTipFormat(long f) { }
    public void SetToolTipImg(bool b) { }
    public void CustomToolTip(bool b) { }
    public void AddBackgroundImage(string name, long depth, float opacity)
    {
        if (!string.IsNullOrEmpty(name))
            _backgroundImages[name] = (depth, opacity);
    }

    public void RemoveBackground(string key)
    {
        if (!string.IsNullOrEmpty(key))
            _backgroundImages.Remove(key);
    }

    public void ClearBackgroundImage() => _backgroundImages.Clear();

    public void CBG_Clear()
    {
        _cbgEntries.Clear();
        _cbgButtonMap = null;
    }

    public void CBG_ClearBMap() => _cbgButtonMap = null;

    public void CBG_ClearButton() => _cbgEntries.RemoveAll(e => e.ButtonValue.HasValue);

    public void CBG_ClearRange(int zmin, int zmax)
    {
        int lo = Math.Min(zmin, zmax);
        int hi = Math.Max(zmin, zmax);
        _cbgEntries.RemoveAll(e => e.ZDepth >= lo && e.ZDepth <= hi);
    }

    public bool CBG_SetButtonImage(int buttonValue, ASprite imageN, ASprite imageB, int x, int y, int zdepth, string tooltip = null!)
    {
        if (imageN == null && imageB == null) return false;
        _cbgEntries.Add((zdepth, "ButtonImage", buttonValue));
        string label = string.IsNullOrEmpty(tooltip) ? $"[CBG:{buttonValue}]" : tooltip;
        Buttons.Add(new HeadlessButton(label, buttonValue.ToString(CultureInfo.InvariantCulture), true));
        return true;
    }

    public bool CBG_SetButtonMap(GraphicsImage gra)
    {
        if (gra == null || !gra.IsCreated) return false;
        _cbgButtonMap = gra;
        return true;
    }

    public bool CBG_SetGraphics(GraphicsImage gra, int x, int y, int zdepth)
    {
        if (gra == null || !gra.IsCreated) return false;
        _cbgEntries.Add((zdepth, "Graphics", null));
        return true;
    }

    public bool CBG_SetImage(ASprite image, int x, int y, int zdepth)
    {
        if (image == null || !image.IsCreated) return false;
        _cbgEntries.Add((zdepth, "Image", null));
        return true;
    }

    public bool ButtonIsPointing(ConsoleButtonString button) => false;
    public bool ButtonIsSelected(ConsoleButtonString button) => false;
    public Point GetMousePosition() => Point.Empty;
    public bool MoveMouse(Point point) => false;

    public void setStBar(string barStr) => _stBar = barStr ?? string.Empty;
    public string getStBar(string barStr) => string.IsNullOrEmpty(barStr) ? _stBar : barStr;
    public string getDefStBar() => _stBar;

    public void SetWindowTitle(string str) => _windowTitle = str ?? string.Empty;
    public string GetWindowTitle() => _windowTitle;

    public void ThrowError(bool playSound)
    {
        IsRunning = false;
    }

    public void ThrowTitleError(bool error)
    {
        IsRunning = false;
    }

    public void WaitInput(InputRequest req)
    {
        if (req.InputType is InputType.EnterKey or InputType.AnyKey or InputType.Void)
        {
            WaitCount++;
            return;
        }
        InputCount++;
        PendingInput = req;
        IsRunning = false;
    }

    public void ReadAnyKey(bool anykey = false, bool stopMesskip = false)
    {
        WaitCount++;
    }

    public void Await(int time)
    {
        WaitCount++;
    }

    public void forceStopTimer() { }
    public void Quit() { IsRunning = false; }
    public void ForceQuit() { IsRunning = false; }
    public bool OutputLog(string filename, bool hideInfo) => true;
    public bool OutputSystemLog(string filename) => true;
    public void DebugAddTraceLog(string str) { }
    public void DebugRemoveTraceLog() { }
    public void DebugClearTraceLog() { }
    public void DebugClear() { }
    public void DebugNewLine() { }
    public void DebugPrint(string str) { }
    public void Dispose() => _strMeasure.Dispose();
}

/// <summary>
/// 无头 Emuera 运行时会话：支持加载游戏、启动标题、单步/批量输入、以及基于 MemoryStream 的内存快照与恢复。
/// </summary>
public sealed partial class HeadlessRuntimeSession : IDisposable
{
    private static object EngineLock => MinorShift.Emuera.Analysis.EmueraAnalyzer.Gate;
    private GlobalStatic.ScopeHandle? _globalScope;
    private HeadlessRuntimeConsole? _console;
    private EProcess? _process;
    private bool _initialized;
    private string? _gameDirectory;

    public bool Initialize(string gameDirectory, Func<string, string>? overlayTranslator = null)
    {
        if (string.IsNullOrWhiteSpace(gameDirectory) || !Directory.Exists(gameDirectory))
            throw new DirectoryNotFoundException($"Game directory not found: {gameDirectory}");

        lock (EngineLock)
        {
            _globalScope?.Dispose();
            _globalScope = GlobalStatic.OpenScope();
            _gameDirectory = Path.GetFullPath(gameDirectory);
            Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
            CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
            CultureInfo.DefaultThreadCurrentCulture = CultureInfo.InvariantCulture;

            GlobalStatic.Reset();
            ParserMediator.ClearWarningList();
            ParserMediator.RenameDic.Clear();
            LexicalAnalyzer.UseMacro = false;
            Program.AnalysisFiles = null;
            Program.AnalysisMode = false;

            Program.SetDirPaths(gameDirectory);
            Program.CsvDir = CaseInsensitivePath.Resolve(Program.CsvDir);
            Program.ErbDir = CaseInsensitivePath.Resolve(Program.ErbDir);

            ConfigData.Instance.LoadConfig();
            ConfigData.Instance.GetConfigItem(ConfigCode.IgnoreUncalledFunction).SetValue(false);
            Config.SetConfig(ConfigData.Instance);
            JSONConfig.Load();
            Lang.LoadLanguageFiles();
            Lang.SetLanguage();

            _console?.Dispose();
            _console = new HeadlessRuntimeConsole();
            IConsoleOutput activeConsole = overlayTranslator != null
                ? new OverlayConsoleOutput(_console, overlayTranslator)
                : _console;
            ParserMediator.Initialize(activeConsole);
            Preload.Clear();
            Preload.Load(Program.ErbDir).GetAwaiter().GetResult();
            Preload.Load(Program.CsvDir).GetAwaiter().GetResult();

            GlobalStatic.Console = activeConsole;
            _process = new EProcess(activeConsole);
            GlobalStatic.Process = _process;

            _initialized = _process.Initialize(null).GetAwaiter().GetResult();
            return _initialized;
        }
    }

    public HeadlessStepResult BeginTitle()
    {
        EnsureReady();
        lock (EngineLock)
        {
            using var _ = _globalScope?.Enter();
            _console!.BeginNewStep();
            _process!.BeginTitle();
            _process.DoScript();
            return BuildStepResult();
        }
    }

    public HeadlessStepResult SendInteger(long value)
    {
        EnsureReady();
        lock (EngineLock)
        {
            using var _ = _globalScope?.Enter();
            _console!.BeginNewStep();
            _process!.InputInteger(value);
            _process.DoScript();
            return BuildStepResult();
        }
    }

    public HeadlessStepResult SendString(string value)
    {
        EnsureReady();
        lock (EngineLock)
        {
            using var _ = _globalScope?.Enter();
            _console!.BeginNewStep();
            _process!.InputString(value);
            _process.DoScript();
            return BuildStepResult();
        }
    }

    public byte[] CaptureSnapshot()
    {
        EnsureReady();
        lock (EngineLock)
        {
            using var _ = _globalScope?.Enter();
            var vData = GlobalStatic.VEvaluator.VariableData;
            using var ms = new MemoryStream();
            using (var writer = new EraDataWriter(ms, leaveOpen: true))
            {
                vData.SaveToStreamExtended(writer);
            }
            return ms.ToArray();
        }
    }

    public void RestoreSnapshot(byte[] snapshot)
    {
        EnsureReady();
        ArgumentNullException.ThrowIfNull(snapshot);
        lock (EngineLock)
        {
            using var _ = _globalScope?.Enter();
            var vData = GlobalStatic.VEvaluator.VariableData;
            using var ms = new MemoryStream(snapshot, writable: false);
            using var reader = new EraDataReader(ms, leaveOpen: true);
            vData.LoadFromStreamExtended(reader, 1808);
        }
    }

    public bool IsAtShopMenu
    {
        get
        {
            if (!_initialized || _process == null) return false;
            return _process.IsAtShopWaitInput();
        }
    }

    public HeadlessStepResult RestoreFullGameSnapshotToShop(byte[] snapshot)
    {
        EnsureReady();
        ArgumentNullException.ThrowIfNull(snapshot);
        lock (EngineLock)
        {
            using var _ = _globalScope?.Enter();
            using var ms = new MemoryStream(snapshot, writable: false);
            using var reader = new EraDataReader(ms, leaveOpen: true);
            GlobalStatic.VEvaluator.LoadFromStream(reader);
            _console!.BeginNewStep();
            _process!.EnterShopFromLoadedData();
            _process.DoScript();
            return BuildStepResult();
        }
    }

    public byte[] CaptureFullGameSnapshot()
    {
        EnsureReady();
        lock (EngineLock)
        {
            using var _ = _globalScope?.Enter();
            using var ms = new MemoryStream();
            using (var writer = new EraDataWriter(ms, leaveOpen: true))
            {
                GlobalStatic.VEvaluator.SaveToStream(writer, "headless_full_snapshot");
            }
            return ms.ToArray();
        }
    }

    public void RestoreFullGameSnapshot(byte[] snapshot)
    {
        EnsureReady();
        ArgumentNullException.ThrowIfNull(snapshot);
        lock (EngineLock)
        {
            using var _ = _globalScope?.Enter();
            using var ms = new MemoryStream(snapshot, writable: false);
            using var reader = new EraDataReader(ms, leaveOpen: true);
            GlobalStatic.VEvaluator.LoadFromStream(reader);
        }
    }

    public void ApplyTrainerBoost()
    {
        EnsureReady();
        lock (EngineLock)
        {
            using var _ = _globalScope?.Enter();
            var vEval = GlobalStatic.VEvaluator;
            var vData = vEval.VariableData;
            var constant = vEval.Constant;

            var moneyArr = vData.DataIntegerArray[(int)(MinorShift.Emuera.Runtime.Script.Statements.Variable.VariableCode.MONEY & MinorShift.Emuera.Runtime.Script.Statements.Variable.VariableCode.__LOWERCASE__)];
            if (moneyArr != null && moneyArr.Length > 0 && moneyArr[0] < 999_999_999)
                moneyArr[0] = 999_999_999;

            var items = vData.DataIntegerArray[(int)(MinorShift.Emuera.Runtime.Script.Statements.Variable.VariableCode.ITEM & MinorShift.Emuera.Runtime.Script.Statements.Variable.VariableCode.__LOWERCASE__)];
            var itemNames = vEval.ITEMNAME;
            if (items != null && itemNames != null)
            {
                int limit = Math.Min(items.Length, itemNames.Length);
                for (int i = 0; i < limit; i++)
                {
                    if (!string.IsNullOrEmpty(itemNames[i]) && items[i] < 99)
                        items[i] = 99;
                }
            }

            if (vData.CharacterList.Count == 0)
                vEval.AddCharacterFromCsvNo(0);
            if (vData.CharacterList.Count == 1)
            {
                long secondNo = 1;
                for (long candidateNo = 1; candidateNo <= 10; candidateNo++)
                {
                    if (constant.GetCharacterTemplateFromCsvNo(candidateNo) != null)
                    {
                        secondNo = candidateNo;
                        break;
                    }
                }
                vEval.AddCharacterFromCsvNo(secondNo);
            }

            if (vData.CharacterList.Count > 0 && vEval.MASTER < 0)
                vEval.MASTER = 0;
            if (vData.CharacterList.Count > 1 && vEval.TARGET <= 0)
                vEval.TARGET = 1;
            if (vData.CharacterList.Count > 1 && vEval.ASSI < 0)
                vEval.ASSI = 1;
            var playerArr = vData.DataIntegerArray[(int)(MinorShift.Emuera.Runtime.Script.Statements.Variable.VariableCode.PLAYER & MinorShift.Emuera.Runtime.Script.Statements.Variable.VariableCode.__LOWERCASE__)];
            if (vData.CharacterList.Count > 0 && playerArr != null && playerArr.Length > 0 && playerArr[0] < 0)
                playerArr[0] = 0;

            var ablNames = constant.GetCsvNameList(MinorShift.Emuera.Runtime.Script.Statements.Variable.VariableCode.ABLNAME);
            var expNames = constant.GetCsvNameList(MinorShift.Emuera.Runtime.Script.Statements.Variable.VariableCode.EXPNAME);
            var baseNames = constant.GetCsvNameList(MinorShift.Emuera.Runtime.Script.Statements.Variable.VariableCode.BASENAME);

            for (int c = 0; c < vData.CharacterList.Count; c++)
            {
                var ch = vData.CharacterList[c];
                var abl = ch.DataIntegerArray[(int)(MinorShift.Emuera.Runtime.Script.Statements.Variable.VariableCode.ABL & MinorShift.Emuera.Runtime.Script.Statements.Variable.VariableCode.__LOWERCASE__)];
                if (abl != null && ablNames != null)
                {
                    int len = Math.Min(abl.Length, ablNames.Length);
                    for (int i = 0; i < len; i++)
                        if (!string.IsNullOrEmpty(ablNames[i]) && abl[i] < 5)
                            abl[i] = 5;
                }

                var exp = ch.DataIntegerArray[(int)(MinorShift.Emuera.Runtime.Script.Statements.Variable.VariableCode.EXP & MinorShift.Emuera.Runtime.Script.Statements.Variable.VariableCode.__LOWERCASE__)];
                if (exp != null && expNames != null)
                {
                    int len = Math.Min(exp.Length, expNames.Length);
                    for (int i = 0; i < len; i++)
                        if (!string.IsNullOrEmpty(expNames[i]) && exp[i] < 100)
                            exp[i] = 100;
                }

                var baseArr = ch.DataIntegerArray[(int)(MinorShift.Emuera.Runtime.Script.Statements.Variable.VariableCode.BASE & MinorShift.Emuera.Runtime.Script.Statements.Variable.VariableCode.__LOWERCASE__)];
                var maxBase = ch.DataIntegerArray[(int)(MinorShift.Emuera.Runtime.Script.Statements.Variable.VariableCode.MAXBASE & MinorShift.Emuera.Runtime.Script.Statements.Variable.VariableCode.__LOWERCASE__)];
                if (baseArr != null && maxBase != null && baseNames != null)
                {
                    int len = Math.Min(Math.Min(baseArr.Length, maxBase.Length), baseNames.Length);
                    for (int i = 0; i < len; i++)
                    {
                        if (!string.IsNullOrEmpty(baseNames[i]))
                        {
                            if (maxBase[i] < 5000) maxBase[i] = 5000;
                            if (baseArr[i] < maxBase[i]) baseArr[i] = maxBase[i];
                        }
                    }
                }
            }
        }
    }

    private readonly HashSet<string> _expCoveredFunctions = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _expCoveredLines = new(StringComparer.Ordinal);

    public int CoveredFunctionCount => _expCoveredFunctions.Count;
    public int CoveredLineCount => _expCoveredLines.Count;
    public bool IsFunctionCovered(string name) => _expCoveredFunctions.Contains(name);

    public bool IsLineCovered(string relFile, int lineNo)
    {
        string norm = NormalizeRelErb(relFile);
        return _expCoveredLines.Contains($"{norm}:{lineNo}");
    }

    private static string NormalizeRelErb(string path)
    {
        string p = path.Replace('\\', '/').TrimStart('/');
        if (p.StartsWith("ERB/", StringComparison.OrdinalIgnoreCase))
            p = p.Substring(4);
        return p;
    }

    public void EnableCoverageTracking()
    {
        EnsureReady();
        _process!.OnLineExecuted = line =>
        {
            var fn = line.ParentLabelLine?.LabelName;
            if (!string.IsNullOrEmpty(fn))
                _expCoveredFunctions.Add(fn);
            if (line.Position is { } pos && !string.IsNullOrEmpty(pos.Filename))
                _expCoveredLines.Add($"{NormalizeRelErb(pos.Filename)}:{pos.LineNo}");
        };
    }

    public IReadOnlyList<string> GetAllNonEventFunctions()
    {
        EnsureReady();
        lock (EngineLock)
        {
            using var _ = _globalScope?.Enter();
            return _process!.GetNonEventFunctionNames();
        }
    }

    public (bool Found, string? Error, int AutoInputsUsed) InvokeFunctionAuto(string functionName, int maxInputSteps = 3)
    {
        EnsureReady();
        lock (EngineLock)
        {
            using var _ = _globalScope?.Enter();
            _console!.BeginNewStep();
            string? err = null;
            int? prevMaxLines = _process!.MaxLineCountPerStep;
            _process.MaxLineCountPerStep = 50_000;
            try
            {
            bool found = _process.CallAndRunFunction(functionName, null, onError: e => err = e);
            if (!found)
                return (false, null, 0);

            int inputs = 0;
            while (err == null && _console.PendingInput != null && inputs < maxInputSteps)
            {
                inputs++;
                var btns = _console.Buttons;
                string pick = btns.Count > 0 ? btns[0].Value : "0";
                _console.BeginNewStep();
                if (long.TryParse(pick, out long num))
                    _process.InputInteger(num);
                else
                    _process.InputString(pick);
                try
                {
                    _process.DoScript();
                }
                catch (Exception ex)
                {
                    err = ex.Message;
                }
                if (_console.Errors.Count > 0 && err == null)
                    err = string.Join(" | ", _console.Errors);
            }

            if (err == null && _console.Errors.Count > 0)
                err = string.Join(" | ", _console.Errors);
            return (true, err, inputs);
            }
            finally
            {
                _process.MaxLineCountPerStep = prevMaxLines;
            }
        }
    }

    public IReadOnlyList<string> InitErrors => _console?.Errors.ToArray() ?? [];
    public IReadOnlyList<MinorShift.Emuera.Analysis.Diagnostic> InitDiagnostics => _console?.InitDiagnostics ?? [];
    public string WindowTitle => _console?.GetWindowTitle() ?? string.Empty;
    public IReadOnlyList<string> HtmlIslands => _console?.HtmlIslands ?? (IReadOnlyList<string>)[];

    public int MeasureDisplayWidth(string text)
    {
        EnsureReady();
        return _console!.StrMeasure.GetDisplayLength(text, null);
    }

    private HeadlessStepResult BuildStepResult()
    {
        return new HeadlessStepResult(
            IsWaitingForInput: _console!.PendingInput != null,
            PendingInputType: _console.PendingInput?.InputType.ToString(),
            WaitSkippedCount: _console.WaitCount,
            OutputLines: _console.Lines.ToArray(),
            Buttons: _console.Buttons.ToArray(),
            Errors: _console.Errors.ToArray()
        );
    }

    private void EnsureReady()
    {
        if (!_initialized || _console == null || _process == null)
            throw new InvalidOperationException("HeadlessRuntimeSession is not initialized.");
    }

    public void Dispose()
    {
        lock (EngineLock)
        {
            _globalScope?.Dispose();
            _globalScope = null;
            ParserMediator.ClearWarningList();
            ParserMediator.Initialize(null);
            Preload.Clear();
            MinorShift.Emuera.UI.FontFactory.ClearFont();
            _console?.Dispose();
            _console = null;
            _process = null;
            _initialized = false;
        }
    }
}
