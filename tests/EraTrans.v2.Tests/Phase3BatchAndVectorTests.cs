using System.Text.Json;
using System.Text.Json.Nodes;
using EraTrans.Emuera;
using EraTrans.Host;
using MinorShift.Emuera.Headless;
using Xunit;

namespace EraTrans.v2.Tests;

[Collection("EmueraEngine")]
public sealed class Phase3BatchAndVectorTests
{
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

        // Bug 1: SHOP_ITEM_0 UI_OVERFLOW (width > 44)
        File.WriteAllText(Path.Combine(erbDir, "SHOP.ERB"), """
            @SHOP_MENU
            PRINTL 这是一件名字超级无敌长到会直接撑爆四十四字符栏宽的神秘魔法道具
            RETURN 0
            """);

        // Bug 2: KOJO_LOVE_D10 (%CALLNAME: MASTER% unresolved space)
        // Bug 3: KOJO_LOVE_RARE (nested RAND:4 == 0 inside TALENT:恋慕 == 1 && DAY >= 10, width > 44)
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

        // Bug 4: END_TRUE (TALENT:恋慕 == 1 && ABL:従順 >= 3 && CFLAG:イベント == 1 -> unresolved placeholder)
        File.WriteAllText(Path.Combine(erbDir, "ENDING.ERB"), """
            @ENDING_CHECK
            IF TALENT:恋慕 == 1 && ABL:従順 >= 3 && CFLAG:イベント == 1
                PRINTFORML %BROKEN_PLACEHOLDER%真结局达成
            ELSE
                PRINTL 普通结局
            ENDIF
            RETURN 0
            """);

        // SELECTCASE test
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
            var server = new McpServer(Path.Combine(root, "eratrans.db"));

            string batchReq = JsonSerializer.Serialize(new
            {
                jsonrpc = "2.0",
                id = 102,
                method = "tools/call",
                @params = new
                {
                    name = "eratrans_run_batch",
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
