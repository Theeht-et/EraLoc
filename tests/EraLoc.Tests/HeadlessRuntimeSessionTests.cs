using System.Text.Json;
using System.Text.Json.Nodes;
using EraLoc.Core.Overlay;
using EraLoc.Emuera;
using EraLoc.Host;
using MinorShift.Emuera.Headless;
using Xunit;
using Xunit.Abstractions;

namespace EraLoc.Tests;

[Collection("EmueraEngine")]
public sealed class HeadlessRuntimeSessionTests
{
    private readonly ITestOutputHelper _out;
    public HeadlessRuntimeSessionTests(ITestOutputHelper output) => _out = output;

    [Fact]
    public void HeadlessRuntimeSession_Executes_LineCount_Wait_Input_TextBox_And_MemorySnapshot()
    {
        string tmpDir = Path.Combine(Path.GetTempPath(), $"era_headless_rt_{Guid.NewGuid():N}");
        Directory.CreateDirectory(Path.Combine(tmpDir, "CSV"));
        Directory.CreateDirectory(Path.Combine(tmpDir, "ERB"));

        try
        {
            File.WriteAllText(Path.Combine(tmpDir, "CSV", "GAMEBASE.CSV"),
                "コード,1\nバージョン,1000\nタイトル,HeadlessTest\n");

            File.WriteAllText(Path.Combine(tmpDir, "ERB", "MAIN.ERB"), """
                @SYSTEM_TITLE
                ADDVOIDCHARA
                FLAG:0 = 10
                WHILE LINECOUNT < 5
                    PRINTL 填充行
                WEND
                WAIT
                TWAIT 500, 1
                PRINTFORML 文本框:{STRLENS(GETTEXTBOX())}
                PRINTBUTTON "[1] 加100", 1
                PRINTL
                INPUT
                IF RESULT == 1
                    FLAG:0 += 100
                ENDIF
                PRINTFORML 当前FLAG:{FLAG:0}
                INPUT
                QUIT
                """);

            using var session = new HeadlessRuntimeSession();
            Assert.True(session.Initialize(tmpDir));

            // 1. 标题启动：LineCount 循环正常退出、WAIT/TWAIT 自动跳过、停在第一个 INPUT
            var step1 = session.BeginTitle();
            _out.WriteLine($"Synth step1: wait={step1.IsWaitingForInput} ({step1.PendingInputType}), waits={step1.WaitSkippedCount}, lines=[{string.Join(" | ", step1.OutputLines)}], errs=[{string.Join(" | ", step1.Errors)}]");
            Assert.Empty(step1.Errors);
            Assert.True(step1.IsWaitingForInput);
            Assert.True(step1.WaitSkippedCount >= 2);
            Assert.Contains(step1.Buttons, b => b.Value == "1" && b.Text == "[1] 加100");
            Assert.True(session.MeasureDisplayWidth("中文ABC") > 0);

            // 2. 在第一个 INPUT 前拍下 MemoryStream 快照
            byte[] snapBeforeChoice = session.CaptureSnapshot();
            Assert.True(snapBeforeChoice.Length > 0);

            // 3. 发送 1 -> FLAG:0 变为 110
            var step2 = session.SendInteger(1);
            Assert.Empty(step2.Errors);
            Assert.Contains(step2.OutputLines, l => l.Contains("当前FLAG:110"));

            // 4. 恢复快照并发送 0 -> FLAG:0 保持 10（验证内存回滚有效）
            session.RestoreSnapshot(snapBeforeChoice);
            var step1Again = session.BeginTitle();
            Assert.Empty(step1Again.Errors);
            var stepAlt = session.SendInteger(0);
            Assert.Empty(stepAlt.Errors);
            Assert.Contains(stepAlt.OutputLines, l => l.Contains("当前FLAG:10"));
        }
        finally
        {
            if (Directory.Exists(tmpDir)) Directory.Delete(tmpDir, true);
        }
    }

    [Fact]
    public void HeadlessRuntimeSession_Tracks_HtmlIsland_And_WindowTitle_Stubs()
    {
        string tmpDir = Path.Combine(Path.GetTempPath(), $"era_headless_stubs_{Guid.NewGuid():N}");
        Directory.CreateDirectory(Path.Combine(tmpDir, "CSV"));
        Directory.CreateDirectory(Path.Combine(tmpDir, "ERB"));

        try
        {
            File.WriteAllText(Path.Combine(tmpDir, "CSV", "GAMEBASE.CSV"),
                "コード,1\nバージョン,1000\nタイトル,StubTest\n");

            File.WriteAllText(Path.Combine(tmpDir, "ERB", "MAIN.ERB"), """
                @SYSTEM_TITLE
                WINDOW_TITLE '= "自定义标题"
                HTML_PRINT_ISLAND "<button value='100'>[100] 岛内按钮</button>"
                INPUT
                IF RESULT == 100
                    HTML_PRINT_ISLAND_CLEAR
                    PRINTL 收到岛内按钮
                ENDIF
                INPUT
                QUIT
                """);

            using var session = new HeadlessRuntimeSession();
            Assert.True(session.Initialize(tmpDir));

            var step1 = session.BeginTitle();
            Assert.Empty(step1.Errors);
            Assert.True(step1.IsWaitingForInput);
            Assert.Equal("自定义标题", session.WindowTitle);
            Assert.Single(session.HtmlIslands);
            Assert.Contains(step1.Buttons, b => b.Value == "100" && b.Text == "[100] 岛内按钮");

            var step2 = session.SendInteger(100);
            Assert.Empty(step2.Errors);
            Assert.Empty(session.HtmlIslands);
            Assert.Contains(step2.OutputLines, l => l.Contains("收到岛内按钮"));
        }
        finally
        {
            if (Directory.Exists(tmpDir)) Directory.Delete(tmpDir, true);
        }
    }


    [Fact]
    public void HeadlessRuntimeSession_AppliesI18nOverlayToOutputAndButtons()
    {
        string gameDir = Path.Combine(Path.GetTempPath(), $"eraloc_p2_overlay_{Guid.NewGuid():N}");
        Directory.CreateDirectory(Path.Combine(gameDir, "CSV"));
        Directory.CreateDirectory(Path.Combine(gameDir, "ERB"));

        try
        {
            File.WriteAllText(Path.Combine(gameDir, "CSV", "GAMEBASE.CSV"), "タイトル,OverlayTest\nコード,1\n");
            File.WriteAllText(Path.Combine(gameDir, "ERB", "TITLE.ERB"), """
                @SYSTEM_TITLE
                PRINTL ようこそテストへ
                PRINTBUTTON "[100] ゲーム開始", 100
                INPUT
                QUIT
                """);

            string overlayJson = """
                {
                  "format": "eraloc-runtime-overlay",
                  "globalStrings": {
                    "h1": { "o": "ようこそテストへ", "t": "欢迎来到测试" },
                    "h2": { "o": "[100] ゲーム開始", "t": "[100] 开始游戏" }
                  }
                }
                """;
            var overlay = I18nOverlay.LoadFromJson(overlayJson);

            using var session = new HeadlessRuntimeSession();
            Assert.True(session.Initialize(gameDir, overlay.Translate));
            var step = session.BeginTitle();

            Assert.Empty(step.Errors);
            Assert.Contains("欢迎来到测试", step.OutputLines);
            Assert.Contains(step.Buttons, b => b.Text == "[100] 开始游戏" && b.Value == "100");
        }
        finally
        {
            if (Directory.Exists(gameDir)) Directory.Delete(gameDir, recursive: true);
        }
    }

    private static string CreateSyntheticBenchGame(string root)
    {
        string csvDir = Path.Combine(root, "CSV");
        string erbDir = Path.Combine(root, "ERB");
        Directory.CreateDirectory(csvDir);
        Directory.CreateDirectory(erbDir);

        File.WriteAllText(Path.Combine(csvDir, "GameBase.csv"), "タイトル,ベンチマーク\n");
        File.WriteAllText(Path.Combine(csvDir, "Talent.csv"), "0,恋慕\n1,反発\n");
        File.WriteAllText(Path.Combine(csvDir, "Abl.csv"), "0,従順\n");
        File.WriteAllText(Path.Combine(csvDir, "Cflag.csv"), "0,好感度\n1,イベント\n");

        File.WriteAllText(Path.Combine(erbDir, "SHOP.ERB"), """
            @SHOP_MENU
            PRINTL 这是一件名字超级无敌长到会直接撑爆四十四字符栏宽的神秘魔法道具
            RETURN 0
            """);

        File.WriteAllText(Path.Combine(erbDir, "KOJO.ERB"), """
            @KOJO_TALK
            IF TALENT:反発 == 1
                PRINTL 别碰我。
            ELSEIF TALENT:恋慕 == 1 && DAY >= 10
                PRINTL %CALLNAME:MASTER%温柔地看着你。
                IF RAND:4 == 0
                    PRINTL 这是一句只有在百分之二十五稀有随机分支才会触发的超级无敌冗长到肯定会超出栏宽的隐藏台词
                ELSE
                    PRINTL 平时的话语。
                ENDIF
            ELSEIF CFLAG:好感度 >= 100
                PRINTL 关系还不错。
            ELSE
                PRINTL 普通对话。
            ENDIF
            RETURN 0
            """);

        File.WriteAllText(Path.Combine(erbDir, "ENDING.ERB"), """
            @ENDING_CHECK
            IF TALENT:恋慕 == 1 && ABL:従順 >= 3 && CFLAG:イベント == 1
                PRINTFORML %BROKEN_PLACEHOLDER%真结局达成
            ELSE
                PRINTL 普通结局
            ENDIF
            RETURN 0
            """);

        File.WriteAllText(Path.Combine(erbDir, "SELECT_DEMO.ERB"), """
            @SELECT_DEMO
            SELECTCASE ARG
                CASE 1
                    PRINTL 分支一
                CASE 2 TO 5
                    PRINTL 分支二到五
                CASEELSE
                    PRINTL 其他分支
            ENDSELECT
            RETURN 0
            """);

        return root;
    }

    private static List<BatchTestCase> CreateManualCases() =>
    [
        new BatchTestCase("SHOP_0", "SHOP_MENU"),
        new BatchTestCase("KOJO_LOVE_RARE", "KOJO_TALK", VarOverrides: new Dictionary<string, object?> { ["TALENT:反発"] = 0, ["TALENT:恋慕"] = 1, ["DAY"] = 10 }, ForcedRand: [0]),
        new BatchTestCase("KOJO_LOVE_NORMAL", "KOJO_TALK", VarOverrides: new Dictionary<string, object?> { ["TALENT:反発"] = 0, ["TALENT:恋慕"] = 1, ["DAY"] = 10 }, ForcedRand: [1]),
        new BatchTestCase("KOJO_CFLAG", "KOJO_TALK", VarOverrides: new Dictionary<string, object?> { ["TALENT:反発"] = 0, ["TALENT:恋慕"] = 0, ["CFLAG:好感度"] = 100 }),
        new BatchTestCase("KOJO_DEFAULT", "KOJO_TALK", VarOverrides: new Dictionary<string, object?> { ["TALENT:反発"] = 0, ["TALENT:恋慕"] = 0, ["CFLAG:好感度"] = 0 }),
        new BatchTestCase("KOJO_REPEL", "KOJO_TALK", VarOverrides: new Dictionary<string, object?> { ["TALENT:反発"] = 1 }),
        new BatchTestCase("END_TRUE", "ENDING_CHECK", VarOverrides: new Dictionary<string, object?> { ["TALENT:恋慕"] = 1, ["ABL:従順"] = 3, ["CFLAG:イベント"] = 1 }),
        new BatchTestCase("END_NORMAL", "ENDING_CHECK", VarOverrides: new Dictionary<string, object?> { ["TALENT:恋慕"] = 0 }),
        new BatchTestCase("SEL_1", "SELECT_DEMO", VarOverrides: new Dictionary<string, object?> { ["ARG"] = 1 }),
        new BatchTestCase("SEL_2", "SELECT_DEMO", VarOverrides: new Dictionary<string, object?> { ["ARG"] = 2 }),
        new BatchTestCase("SEL_ELSE", "SELECT_DEMO", VarOverrides: new Dictionary<string, object?> { ["ARG"] = 99 })
    ];

    [Fact]
    public void RunBatch_WithManualCases_Reaches100PercentCoverage_AndCatchesAll4Bugs()
    {
        string root = Path.Combine(Path.GetTempPath(), $"era_p3_bench_{Guid.NewGuid():N}");
        try
        {
            CreateSyntheticBenchGame(root);

            using var session = new HeadlessRuntimeSession();
            session.Initialize(root);

            var batchReport = session.RunBatch(new BatchRunRequest(
                Cases: CreateManualCases(),
                MaxLineWidthChars: 44,
                CheckUnresolvedPlaceholders: true,
                CoverageScopeFunctions: ["SHOP_MENU", "KOJO_TALK", "ENDING_CHECK", "SELECT_DEMO"]));

            Assert.Empty(batchReport.Coverage.UncoveredByFile);
            Assert.Equal(100.0, batchReport.Coverage.CoveragePercent);

            var allIssues = batchReport.Failures.SelectMany(f => f.Issues.Select(i => (f.FuncName, i.Code, i.LineText ?? i.Message))).ToList();

            Assert.Contains(allIssues, x => x.FuncName == "SHOP_MENU" && x.Code == "UI_OVERFLOW");
            Assert.Contains(allIssues, x => x.FuncName == "KOJO_TALK" && x.Code == "PLACEHOLDER_UNRESOLVED" && x.Item3.Contains("%CALLNAME:MASTER%"));
            Assert.Contains(allIssues, x => x.FuncName == "KOJO_TALK" && x.Code == "UI_OVERFLOW" && x.Item3.Contains("隐藏台词"));
            Assert.Contains(allIssues, x => x.FuncName == "ENDING_CHECK" && x.Code == "RUNTIME_ERROR" && x.Item3.Contains("BROKEN_PLACEHOLDER"));
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void McpServer_RunBatch_WorksEndToEnd()
    {
        string root = Path.Combine(Path.GetTempPath(), $"era_p3_mcp_{Guid.NewGuid():N}");
        try
        {
            CreateSyntheticBenchGame(root);
            var server = new McpServer(Path.Combine(root, "eraloc.db"));

            string batchReq = JsonSerializer.Serialize(new
            {
                jsonrpc = "2.0",
                id = 102,
                method = "tools/call",
                @params = new
                {
                    name = "eraloc_run_batch",
                    arguments = new
                    {
                        gameDir = root,
                        cases = CreateManualCases(),
                        maxLineWidthChars = 44,
                        coverageScopeFunctions = new[] { "SHOP_MENU", "KOJO_TALK", "ENDING_CHECK", "SELECT_DEMO" }
                    }
                }
            });
            var batchResp = JsonNode.Parse(server.ProcessLine(batchReq)!)!;
            Assert.False(batchResp["result"]!["isError"]!.GetValue<bool>());
            var batchPayload = JsonNode.Parse(batchResp["result"]!["content"]![0]!["text"]!.GetValue<string>())!;
            Assert.False(batchPayload["ok"]!.GetValue<bool>());
            Assert.Equal(100.0, batchPayload["report"]!["Coverage"]!["CoveragePercent"]!.GetValue<double>());
            Assert.True(batchPayload["report"]!["FailedCases"]!.GetValue<int>() >= 3);
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }
}
