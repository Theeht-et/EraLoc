using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using EraLoc.Core.Models;
using EraLoc.Core.Overlay;
using MinorShift.Emuera.GameView;
using EraLoc.Emuera;
using EraLoc.Host;
using EraLoc.Store;
using Xunit;

namespace EraLoc.Tests;

[Collection("EmueraEngine")]
public sealed class AstAndStoreTests
{
    [Fact]
    public void IsNoiseOrAsciiArt_FiltersPureSymbolsAndNonJapanese()
    {
        Assert.True(AstExtractor.IsNoiseOrAsciiArt("──────────"));
        Assert.True(AstExtractor.IsNoiseOrAsciiArt("1. New Game"));
        Assert.False(AstExtractor.IsNoiseOrAsciiArt("ニューゲーム"));
    }

    [Fact]
    public void IsNoiseOrAsciiArt_FiltersPureInterpolationCodeLines_ButKeepsQuotedOrMixedText()
    {
        Assert.True(AstExtractor.IsNoiseOrAsciiArt("%テキスト:LOCAL%"));
        Assert.True(AstExtractor.IsNoiseOrAsciiArt("{総量}/{CALC_ANUS_SIZE(ARG:0)}ml"));
        Assert.True(AstExtractor.IsNoiseOrAsciiArt("%ITEMNAME:商品ID, 18, LEFT%"));
        Assert.False(AstExtractor.IsNoiseOrAsciiArt(@"%""（空きスロット）"", 18, LEFT%"));
        Assert.False(AstExtractor.IsNoiseOrAsciiArt("%CALLNAME:TARGET%の体力"));
    }

    [Fact]
    public void ExtractPlaceholderSignature_PreservesOrderIndependentMatch()
    {
        string sig1 = AstExtractor.ExtractPlaceholderSignature("%CALLNAME:TARGET%的体力为{BASE:0}");
        string sig2 = AstExtractor.ExtractPlaceholderSignature("{BASE:0}：%CALLNAME:TARGET%");
        Assert.Equal(sig1, sig2);
        Assert.NotEmpty(sig1);
    }

    [Fact]
    public void ExtractPlaceholderSignature_AllowsTernaryBranchTextTranslation_WhileProtectingConditionAndNestedPlaceholders()
    {
        string orig = @"[\@ 降順ソート ? 降順 # 昇順\@]";
        string validTr = @"[\@ 降順ソート ? 降序 # 升序\@]";
        string badCond = @"[\@ OTHER ? 降序 # 升序\@]";
        string missingBranch = @"[\@ 降順ソート ? 降序\@]";

        Assert.Equal(AstExtractor.ExtractPlaceholderSignature(orig), AstExtractor.ExtractPlaceholderSignature(validTr));
        Assert.NotEqual(AstExtractor.ExtractPlaceholderSignature(orig), AstExtractor.ExtractPlaceholderSignature(badCond));
        Assert.NotEqual(AstExtractor.ExtractPlaceholderSignature(orig), AstExtractor.ExtractPlaceholderSignature(missingBranch));

        string nestedOrig = @"\@ FLAG:1 ? %CALLNAME:MASTER%は強い # まだ弱い\@";
        string nestedValid = @"\@ FLAG:1 ? %CALLNAME:MASTER%很强 # 还很弱\@";
        string nestedDropped = @"\@ FLAG:1 ? 很强 # 还很弱\@";

        Assert.Equal(AstExtractor.ExtractPlaceholderSignature(nestedOrig), AstExtractor.ExtractPlaceholderSignature(nestedValid));
        Assert.NotEqual(AstExtractor.ExtractPlaceholderSignature(nestedOrig), AstExtractor.ExtractPlaceholderSignature(nestedDropped));
    }

    [Fact]
    public void EndToEnd_ExtractCallGraph_FoldBranches_Commit_AndExportOverlay()
    {
        string root = Path.Combine(Path.GetTempPath(), $"era_e2e_{Guid.NewGuid():N}");
        string erbDir = Path.Combine(root, "ERB");
        string oldDir = Path.Combine(erbDir, "OLD FILE");
        string shopDir = Path.Combine(erbDir, "07_Shop");
        string csvDir = Path.Combine(root, "CSV");
        Directory.CreateDirectory(oldDir);
        Directory.CreateDirectory(shopDir);
        Directory.CreateDirectory(csvDir);

        File.WriteAllText(Path.Combine(shopDir, "Shop.erb"), """
            @SHOW_SHOP
            CALL ALIVE_OLD_FUNC
            IF TALENT:0 == 1
                PRINTFORML %CALLNAME:MASTER%が目を覚ました
            ENDIF
            PRINTL ──────────
            """);

        File.WriteAllText(Path.Combine(oldDir, "Old.erb"), """
            @ALIVE_OLD_FUNC
            PRINTL 生きている古い関数

            @DEAD_OLD_FUNC
            PRINTL 呼ばれない死んだ関数
            """);

        File.WriteAllText(Path.Combine(csvDir, "Abl.csv"), "0,体力\n");

        string dbPath = Path.Combine(root, "eraloc.db");
        string overlayPath = Path.Combine(root, "overlay.json");

        try
        {
            var bundle = new AstExtractor().ExtractFromGame(root);

            var aliveOld = bundle.Functions.Single(f => f.FuncName == "ALIVE_OLD_FUNC");
            var deadOld = bundle.Functions.Single(f => f.FuncName == "DEAD_OLD_FUNC");
            Assert.True(aliveOld.IsReachable);
            Assert.Equal(TranslationTier.L1_CoreSkeleton, aliveOld.Tier);
            Assert.False(deadOld.IsReachable);
            Assert.Equal(TranslationTier.L0_DeadOrNoise, deadOld.Tier);

            using var store = new SqliteStore(dbPath);
            store.SaveExtraction(bundle);

            var l1Chunk = store.GetNextWorkChunk(TranslationTier.L1_CoreSkeleton);
            Assert.NotNull(l1Chunk);

            var branchItem = l1Chunk!.Items.Single(i => i.Original.Contains("目を覚ました"));
            Assert.Equal(["IF TALENT:0 == 1"], branchItem.BranchPath);

            var badReport = store.CommitTranslations([new AgentCommitItem(branchItem.Hash, "醒来了")], strict: true);
            Assert.Equal(1, badReport.RejectedCount);

            var okReport = store.CommitTranslations([new AgentCommitItem(branchItem.Hash, "%CALLNAME:MASTER%醒来了")], strict: true);
            Assert.Equal(1, okReport.AcceptedCount);

            int exportedCount = store.ExportOverlayPack(overlayPath);
            Assert.Equal(1, exportedCount);
            using var doc = JsonDocument.Parse(File.ReadAllText(overlayPath));
            Assert.Equal(2, doc.RootElement.GetProperty("schemaVersion").GetInt32());
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void ReadGameLines_SupportsUtf8WithoutBomAndShiftJis()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        string root = Path.Combine(Path.GetTempPath(), $"era_enc_{Guid.NewGuid():N}");
        string erbDir = Path.Combine(root, "ERB", "07_Shop");
        Directory.CreateDirectory(erbDir);

        try
        {
            File.WriteAllText(Path.Combine(erbDir, "Utf8NoBom.erb"),
                "@SHOW_SHOP\nPRINTL ニューゲーム\n",
                new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));

            byte[] sjisBytes = Encoding.GetEncoding(932).GetBytes("@EVENTFIRST\nPRINTL はじめる\n");
            File.WriteAllBytes(Path.Combine(erbDir, "ShiftJis.erb"), sjisBytes);

            var bundle = new AstExtractor().ExtractFromGame(root);
            Assert.Contains(bundle.Items, i => i.Original == "ニューゲーム");
            Assert.Contains(bundle.Items, i => i.Original == "はじめる");
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void EmueraAst_ExtractsPrintData_PrintButton_HtmlPrint_Sif_AndCleanCsv()
    {
        string root = Path.Combine(Path.GetTempPath(), $"era_ast_{Guid.NewGuid():N}");
        string erbDir = Path.Combine(root, "ERB", "07_Shop");
        string csvDir = Path.Combine(root, "CSV");
        string charaDir = Path.Combine(csvDir, "Chara");
        Directory.CreateDirectory(erbDir);
        Directory.CreateDirectory(csvDir);
        Directory.CreateDirectory(charaDir);

        File.WriteAllText(Path.Combine(csvDir, "Abl.csv"), """
            0,Ｃ感覚,
            20,触手中毒,;恭順,欲情,屈服に補正
            """);

        File.WriteAllText(Path.Combine(charaDir, "Chara000.csv"), """
            番号,0,;キャラ番号
            名前,汎用キャラ(女),;本名
            呼び名,汎用キャラ,;呼び名
            基礎,0,1000,;体力
            CSTR,0,初期テスト文字列
            """);

        File.WriteAllText(Path.Combine(erbDir, "AstFeatures.erb"), """
            @SHOW_SHOP
            SIF FLAG:0 == 1
                PRINTL 条件付きの一行
            PRINTL 通常の次の行

            IF FLAG:1 == 2
                PRINTDATAL
                    DATA 最初のランダム文
                    DATALIST
                        DATAFORM %CALLNAME:MASTER%が微笑んだ
                    ENDLIST
                ENDDATA
            ENDIF

            PRINTBUTTON "選択肢Ａ", 1
            PRINTBUTTONLC @"%CALLNAME:MASTER%を呼ぶ", 2
            HTML_PRINT "<button value='3'>HTMLボタン</button>"
            """);

        try
        {
            var bundle = new AstExtractor().ExtractFromGame(root);

            // 1. SIF applies ONLY to the immediately following line
            var sifItem = bundle.Items.Single(i => i.Original == "条件付きの一行");
            Assert.Equal(["SIF FLAG:0 == 1"], sifItem.BranchPath);

            var normalItem = bundle.Items.Single(i => i.Original == "通常の次の行");
            Assert.Empty(normalItem.BranchPath);

            // 2. PRINTDATA / DATALIST / DATA / DATAFORM extracted once with enclosing IF branch
            var dataItems = bundle.Items.Where(i => i.Original == "最初のランダム文").ToList();
            Assert.Single(dataItems);
            Assert.Equal("DATA", dataItems[0].CommandKind);
            Assert.Equal(["IF FLAG:1 == 2"], dataItems[0].BranchPath);

            var dataFormItems = bundle.Items.Where(i => i.Original == "%CALLNAME:MASTER%が微笑んだ").ToList();
            Assert.Single(dataFormItems);
            Assert.Equal("DATAFORM", dataFormItems[0].CommandKind);
            Assert.Equal(["IF FLAG:1 == 2"], dataFormItems[0].BranchPath);

            // 3. PRINTBUTTON / PRINTBUTTONLC extract button text only (without ", value")
            var btn1 = bundle.Items.Single(i => i.CommandKind == "PRINTBUTTON");
            Assert.Equal("選択肢Ａ", btn1.Original);

            var btn2 = bundle.Items.Single(i => i.CommandKind == "PRINTBUTTONLC");
            Assert.Equal("%CALLNAME:MASTER%を呼ぶ", btn2.Original);

            // 4. HTML_PRINT extracts HTML payload cleanly
            var htmlItem = bundle.Items.Single(i => i.CommandKind == "HTML_PRINT");
            Assert.Equal("<button value='3'>HTMLボタン</button>", htmlItem.Original);

            // 5. Clean CSV extraction (no numeric index or ;comment pollution)
            var abl20 = bundle.Items.Single(i => i.CsvField == "ABL:20");
            Assert.Equal("触手中毒", abl20.Original);

            var charaName = bundle.Items.Single(i => i.CsvField == "CHARA:0:NAME");
            Assert.Equal("汎用キャラ(女)", charaName.Original);

            var charaCall = bundle.Items.Single(i => i.CsvField == "CHARA:0:CALLNAME");
            Assert.Equal("汎用キャラ", charaCall.Original);

            var charaCstr = bundle.Items.Single(i => i.CsvField == "CHARA:0:CSTR:0");
            Assert.Equal("初期テスト文字列", charaCstr.Original);

            Assert.DoesNotContain(bundle.Items, i => i.Original.Contains("体力") || i.Original.Contains("恭順"));
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void ClassifyTier_UsesSkeletonDepthWithoutFilenameWhitelist()
    {
        Assert.Equal(TranslationTier.L1_CoreSkeleton, AstExtractor.ClassifyTier("ERB/ANY_NAME.ERB", true, skeletonDepth: 0));
        Assert.Equal(TranslationTier.L1_CoreSkeleton, AstExtractor.ClassifyTier("ERB/OPENING.ERB", true, skeletonDepth: 2));
        Assert.Equal(TranslationTier.L1_CoreSkeleton, AstExtractor.ClassifyTier("ERB/SYSTEM/NEWGAME.ERB", true, skeletonDepth: 3));
        Assert.Equal(TranslationTier.L2_ReachableGameplay, AstExtractor.ClassifyTier("ERB/SHOP/SHOP.ERB", true, skeletonDepth: null));
        Assert.Equal(TranslationTier.L2_ReachableGameplay, AstExtractor.ClassifyTier("ERB/DEBUG/CONFIG/CONFIG_DATA_EDIT.ERB", true, skeletonDepth: 1));
        Assert.Equal(TranslationTier.L3_BulkContentAndKojo, AstExtractor.ClassifyTier("ERB/KOJO/K1.ERB", true, skeletonDepth: 1));
        Assert.Equal(TranslationTier.L0_DeadOrNoise, AstExtractor.ClassifyTier("ERB/old_backup/TEST.ERB", false, skeletonDepth: 0));
    }

    [Fact]
    public void ComputeSkeletonDepths_TracksCoreRootsAndCapsPolymorphicFanout()
    {
        var allFuncs = new[]
        {
            "EVENTFIRST", "MASTER_MAKE", "SET_MASTER_NAME", "DEEP_OPENING_SCENE",
            "SHOW_SHOP", "SHOP_MENU", "SHOP_HELPER", "SHOP_GAMEPLAY_DEEP",
            "EVENTTURNEND", "NIGHT_EVENT",
            "SCENARIO_1", "SCENARIO_2", "SCENARIO_3", "SCENARIO_4", "SCENARIO_5", "SCENARIO_6"
        };
        var callEdges = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase)
        {
            ["EVENTFIRST"] = new(StringComparer.OrdinalIgnoreCase) { "MASTER_MAKE", "SHOW_SHOP" },
            ["MASTER_MAKE"] = new(StringComparer.OrdinalIgnoreCase) { "SET_MASTER_NAME" },
            ["SET_MASTER_NAME"] = new(StringComparer.OrdinalIgnoreCase) { "DEEP_OPENING_SCENE" },
            ["SHOW_SHOP"] = new(StringComparer.OrdinalIgnoreCase) { "SHOP_MENU" },
            ["SHOP_MENU"] = new(StringComparer.OrdinalIgnoreCase) { "SHOP_HELPER" },
            ["SHOP_HELPER"] = new(StringComparer.OrdinalIgnoreCase) { "SHOP_GAMEPLAY_DEEP" },
            ["EVENTTURNEND"] = new(StringComparer.OrdinalIgnoreCase) { "NIGHT_EVENT" }
        };
        var dynPrefixes = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase)
        {
            ["EVENTFIRST"] = new(StringComparer.OrdinalIgnoreCase) { "SCENARIO_" }
        };

        var depths = AstExtractor.ComputeSkeletonDepths(allFuncs, callEdges, dynPrefixes);

        // Opening closure is unbounded up to shop boundary
        Assert.Equal(0, depths["EVENTFIRST"]);
        Assert.Equal(1, depths["MASTER_MAKE"]);
        Assert.Equal(2, depths["SET_MASTER_NAME"]);
        Assert.Equal(3, depths["DEEP_OPENING_SCENE"]);

        // Shop loop remains bounded to maxDepth = 2
        Assert.Equal(0, depths["SHOW_SHOP"]);
        Assert.Equal(1, depths["SHOP_MENU"]);
        Assert.Equal(2, depths["SHOP_HELPER"]);
        Assert.False(depths.ContainsKey("SHOP_GAMEPLAY_DEEP"));

        Assert.False(depths.ContainsKey("EVENTTURNEND"));
        Assert.False(depths.ContainsKey("NIGHT_EVENT"));
        Assert.False(depths.ContainsKey("SCENARIO_1"));
    }

    [Fact]
    public void AstExtractor_OpeningClosure_ExpressionCall_ResultsDisplay_And_CharaNames()
    {
        string root = Path.Combine(Path.GetTempPath(), $"era_t1_{Guid.NewGuid():N}");
        Directory.CreateDirectory(Path.Combine(root, "CSV"));
        Directory.CreateDirectory(Path.Combine(root, "ERB"));
        try
        {
            File.WriteAllText(Path.Combine(root, "CSV", "GameBase.csv"), "タイトル,テスト\n");
            File.WriteAllText(Path.Combine(root, "CSV", "Chara1.csv"), "番号,1\n名前,早苗\n呼び名,早苗ちゃん\nCSTR,0,長い紹介文\n");
            File.WriteAllText(Path.Combine(root, "ERB", "MAIN.ERB"), """
                @SYSTEM_TITLE
                CALL EVENTFIRST

                @EVENTFIRST
                CALL OPENING_1

                @OPENING_1
                CALL OPENING_2

                @OPENING_2
                CALL OPENING_3

                @OPENING_3
                PRINTFORML 服装：%MASTER_CLOTHES_NAME()%
                PRINTFORML 口上：%RESULTS:1%

                @MASTER_CLOTHES_NAME
                #FUNCTIONS
                RETURNF "神官セット"

                @M_KOJO_K1_1
                RESULTS = _早苗追加
                RESULTS:1 = 別人版（押し倒され好き向け）
                RETURN 1
                """);

            var bundle = new AstExtractor().ExtractFromGame(root);

            var fOpen3 = Assert.Single(bundle.Functions, f => f.FuncName == "OPENING_3");
            Assert.Equal(TranslationTier.L1_CoreSkeleton, fOpen3.Tier);

            var fClothes = Assert.Single(bundle.Functions, f => f.FuncName == "MASTER_CLOTHES_NAME");
            Assert.True(fClothes.IsReachable);
            Assert.Equal(TranslationTier.L1_CoreSkeleton, fClothes.Tier);

            Assert.Contains(bundle.Items, i => i.Original == "神官セット" && i.Tier == TranslationTier.L1_CoreSkeleton);
            Assert.Contains(bundle.Items, i => i.Original == "別人版（押し倒され好き向け）");
            Assert.DoesNotContain(bundle.Items, i => i.Original == "_早苗追加");

            var charaName = Assert.Single(bundle.Items, i => i.Original == "早苗" && i.CsvField == "CHARA:1:NAME");
            Assert.Equal(TranslationTier.L1_CoreSkeleton, charaName.Tier);

            var charaCstr = Assert.Single(bundle.Items, i => i.Original == "長い紹介文" && i.CsvField == "CHARA:1:CSTR:0");
            Assert.Equal(TranslationTier.L3_BulkContentAndKojo, charaCstr.Tier);
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void McpServer_FullJsonRpcWorkflow_InitStatsNextCommitExport()
    {
        string root = Path.Combine(Path.GetTempPath(), $"era_mcp_{Guid.NewGuid():N}");
        string erbDir = Path.Combine(root, "ERB", "SYSTEM");
        string csvDir = Path.Combine(root, "CSV");
        Directory.CreateDirectory(erbDir);
        Directory.CreateDirectory(csvDir);

        File.WriteAllText(Path.Combine(erbDir, "NEWGAME.ERB"), """
            @EVENTFIRST
            PRINTFORML %CALLNAME:MASTER%の冒険が始まる
            """);
        File.WriteAllText(Path.Combine(csvDir, "Abl.csv"), "0,体力\n");

        string dbPath = Path.Combine(root, "eraloc.db");
        string outPath = Path.Combine(root, "overlay.json");

        try
        {
            var server = new McpServer(dbPath);

            // 1. initialize
            var initResp = JsonNode.Parse(server.ProcessLine("""{"jsonrpc":"2.0","id":1,"method":"initialize","params":{}}""")!)!;
            Assert.Equal("2024-11-05", initResp["result"]!["protocolVersion"]!.GetValue<string>());

            // 2. notification returns null
            Assert.Null(server.ProcessLine("""{"jsonrpc":"2.0","method":"notifications/initialized"}"""));

            // 3. tools/list
            var listResp = JsonNode.Parse(server.ProcessLine("""{"jsonrpc":"2.0","id":2,"method":"tools/list"}""")!)!;
            Assert.Equal(26, listResp["result"]!["tools"]!.AsArray().Count);

            // 4. eraloc_init
            string callInit = JsonSerializer.Serialize(new
            {
                jsonrpc = "2.0",
                id = 3,
                method = "tools/call",
                @params = new { name = "eraloc_init", arguments = new { gameDir = root, dbPath, seedBuiltinGlossary = false } }
            });
            var rInit = JsonNode.Parse(server.ProcessLine(callInit)!)!;
            var initPayload = JsonNode.Parse(rInit["result"]!["content"]![0]!["text"]!.GetValue<string>())!;
            Assert.True(initPayload["ok"]!.GetValue<bool>());
            Assert.NotNull(initPayload["diagnostics"]);

            // 5. eraloc_stats
            string callStats = JsonSerializer.Serialize(new
            {
                jsonrpc = "2.0",
                id = 4,
                method = "tools/call",
                @params = new { name = "eraloc_stats", arguments = new { dbPath } }
            });
            var rStats = JsonNode.Parse(server.ProcessLine(callStats)!)!;
            var statsPayload = JsonNode.Parse(rStats["result"]!["content"]![0]!["text"]!.GetValue<string>())!;
            Assert.Equal(2, statsPayload["stats"]!["PendingUnique"]!.GetValue<int>());

            // 6. eraloc_next_ir
            string callNext = JsonSerializer.Serialize(new
            {
                jsonrpc = "2.0",
                id = 5,
                method = "tools/call",
                @params = new { name = "eraloc_next_ir", arguments = new { dbPath, tier = "L1_CoreSkeleton" } }
            });
            var rNext = JsonNode.Parse(server.ProcessLine(callNext)!)!;
            var nextPayload = JsonNode.Parse(rNext["result"]!["content"]![0]!["text"]!.GetValue<string>())!;
            Assert.Null(nextPayload["payload"]!["IdMap"]);
            string batchId = nextPayload["payload"]!["BatchId"]!.GetValue<string>();
            string irPrompt = nextPayload["payload"]!["IrPrompt"]!.GetValue<string>();
            var idMatch = System.Text.RegularExpressions.Regex.Match(irPrompt, @"\[([0-9A-Za-z]{3}\.[0-9A-Za-z]{2})\](?:\[[^\]]+\])*\s*体力");
            Assert.True(idMatch.Success, $"Could not find short ID for 体力 in IrPrompt: {irPrompt}");
            string csvId = idMatch.Groups[1].Value;

            // 7. eraloc_commit_ir (no idMap needed!)
            string callCommit = JsonSerializer.Serialize(new
            {
                jsonrpc = "2.0",
                id = 6,
                method = "tools/call",
                @params = new
                {
                    name = "eraloc_commit_ir",
                    arguments = new
                    {
                        dbPath,
                        batchId,
                        translations = new Dictionary<string, string> { [csvId] = "体力值" }
                    }
                }
            });
            var rCommit = JsonNode.Parse(server.ProcessLine(callCommit)!)!;
            var commitPayload = JsonNode.Parse(rCommit["result"]!["content"]![0]!["text"]!.GetValue<string>())!;
            Assert.True(commitPayload["ok"]!.GetValue<bool>());
            Assert.Equal(1, commitPayload["acceptedCount"]!.GetValue<int>());

            // 8. eraloc_export
            string callExport = JsonSerializer.Serialize(new
            {
                jsonrpc = "2.0",
                id = 7,
                method = "tools/call",
                @params = new { name = "eraloc_export", arguments = new { dbPath, outPath } }
            });
            var rExport = JsonNode.Parse(server.ProcessLine(callExport)!)!;
            var exportPayload = JsonNode.Parse(rExport["result"]!["content"]![0]!["text"]!.GetValue<string>())!;
            Assert.Equal(1, exportPayload["exported"]!.GetValue<int>());
            Assert.True(File.Exists(outPath));
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void I18nOverlay_And_OverlayConsoleOutput_TranslatesStaticAndInterpolatedText()
    {
        string json = """
            {
              "schemaVersion": 2,
              "format": "eraloc-runtime-overlay",
              "entryCount": 2,
              "globalStrings": {
                "h1": { "o": "ニューゲーム", "t": "新游戏" },
                "h2": { "o": "%CALLNAME:MASTER%の体力:{BASE:0}", "t": "%CALLNAME:MASTER%的体力:{BASE:0}" }
              }
            }
            """;

        var overlay = I18nOverlay.LoadFromJson(json);
        Assert.Equal("新游戏", overlay.Translate("ニューゲーム"));
        Assert.Equal("主角的体力:1200", overlay.Translate("主角の体力:1200"));
        Assert.Equal("未翻译原文", overlay.Translate("未翻译原文"));

        var inner = new HeadlessConsole();
        var decorated = new OverlayConsoleOutput(inner, overlay.Translate);
        // Ensure decorated console intercepts without throwing in headless mode
        decorated.Print("ニューゲーム");
        decorated.PrintButton("ニューゲーム", 1);
        decorated.PrintHtml("<b>ニューゲーム</b>", false);
    }

    [Fact]
    public void SourceWriteBack_AppliesExactSpansNonDestructively_AndRefusesInPlaceOverwrite()
    {
        string root = Path.Combine(Path.GetTempPath(), $"era_wb_src_{Guid.NewGuid():N}");
        string outDir = Path.Combine(Path.GetTempPath(), $"era_wb_out_{Guid.NewGuid():N}");
        string erbDir = Path.Combine(root, "ERB", "SYSTEM");
        string csvDir = Path.Combine(root, "CSV");
        Directory.CreateDirectory(erbDir);
        Directory.CreateDirectory(csvDir);

        File.WriteAllText(Path.Combine(erbDir, "NEWGAME.ERB"), """
            @EVENTFIRST
            PRINTFORML %CALLNAME:MASTER%の冒険が始まる
            PRINTBUTTON "選択肢Ａ", 1
            """);
        File.WriteAllText(Path.Combine(csvDir, "Abl.csv"), "0,体力,\n");
        string dbPath = Path.Combine(root, "eraloc.db");

        try
        {
            var bundle = new AstExtractor().ExtractFromGame(root);
            using var store = new SqliteStore(dbPath);
            store.SaveExtraction(bundle);

            var chunk = store.GetNextWorkChunk(TranslationTier.L1_CoreSkeleton)!;
            var commits = new List<AgentCommitItem>();
            foreach (var item in chunk.Items)
            {
                if (item.Original.Contains("冒険"))
                    commits.Add(new AgentCommitItem(item.Hash, "%CALLNAME:MASTER%的冒险开始了"));
                else if (item.Original == "選択肢Ａ")
                    commits.Add(new AgentCommitItem(item.Hash, "选项A"));
                else if (item.Original == "体力")
                    commits.Add(new AgentCommitItem(item.Hash, "体力值"));
            }

            var commitReport = store.CommitTranslations(commits, strict: true);
            Assert.Equal(3, commitReport.AcceptedCount);

            var wb = new SourceWriteBack();
            var occs = store.GetWriteBackOccurrences();

            Assert.Throws<InvalidOperationException>(() => wb.ApplyToDirectory(root, root, occs));

            var report = wb.ApplyToDirectory(root, outDir, occs);
            Assert.Equal(2, report.PatchedFiles);
            Assert.Equal(3, report.AppliedOccurrences);
            Assert.Equal(0, report.SkippedOccurrences);

            // Original source remains untouched
            string origErb = File.ReadAllText(Path.Combine(erbDir, "NEWGAME.ERB"));
            Assert.Contains("冒険が始まる", origErb);

            // Patched copy has Chinese translations and remains valid ERB/CSV
            string patchedErb = File.ReadAllText(Path.Combine(outDir, "ERB", "SYSTEM", "NEWGAME.ERB"));
            string patchedCsv = File.ReadAllText(Path.Combine(outDir, "CSV", "Abl.csv"));
            Assert.Contains("%CALLNAME:MASTER%的冒险开始了", patchedErb);
            Assert.Contains("PRINTBUTTON \"选项A\", 1", patchedErb);
            Assert.Contains("0,体力值,", patchedCsv);

            // Re-extracting patched directory succeeds cleanly
            var reparsed = new AstExtractor().ExtractFromGame(outDir);
            Assert.Contains(reparsed.Items, i => i.Original == "选项A");
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
            if (Directory.Exists(outDir)) Directory.Delete(outDir, recursive: true);
        }
    }

    [Fact]
    public void Glossary_AutoSeedsFromCsv_SyncsOnCommit_AndInjectsHintsIntoNextChunk()
    {
        string root = Path.Combine(Path.GetTempPath(), $"era_glos_{Guid.NewGuid():N}");
        string erbDir = Path.Combine(root, "ERB", "SYSTEM");
        string csvDir = Path.Combine(root, "CSV");
        string charaDir = Path.Combine(csvDir, "Chara");
        Directory.CreateDirectory(erbDir);
        Directory.CreateDirectory(charaDir);

        File.WriteAllText(Path.Combine(csvDir, "Abl.csv"), "0,気力,\n");
        File.WriteAllText(Path.Combine(csvDir, "Talent.csv"), "0,恋慕,\n");
        File.WriteAllText(Path.Combine(charaDir, "Chara001.csv"), "番号,1\n名前,博麗霊夢\n呼び名,霊夢\n");
        File.WriteAllText(Path.Combine(erbDir, "NEWGAME.ERB"), """
            @EVENTFIRST
            IF TALENT:恋慕 == 1
                PRINTFORML 霊夢の気力が満ちた
            ENDIF
            """);

        string dbPath = Path.Combine(root, "eraloc.db");
        try
        {
            var bundle = new AstExtractor().ExtractFromGame(root);
            using var store = new SqliteStore(dbPath);
            store.SaveExtraction(bundle);

            // 1. Auto-seeded from CSV (ABL, TALENT, CHARA)
            var seeded = store.GetGlossaryEntries();
            Assert.Contains(seeded, g => g.Table == "ABL" && g.Original == "気力");
            Assert.Contains(seeded, g => g.Table == "TALENT" && g.Original == "恋慕");
            Assert.Contains(seeded, g => g.Table == "CHARA" && g.Original == "霊夢");

            // 2. Commit translation for "気力" -> automatically syncs to glossary
            var l1 = store.GetNextWorkChunk(TranslationTier.L1_CoreSkeleton)!;
            var ablItem = l1.Items.Single(i => i.Original == "気力");
            var commitRep = store.CommitTranslations([new AgentCommitItem(ablItem.Hash, "精力")], strict: true);
            Assert.Equal(1, commitRep.AcceptedCount);

            // 3. Upsert verified glossary entry for "恋慕" and "霊夢" via McpServer
            var server = new McpServer(dbPath);
            string upsertCall = JsonSerializer.Serialize(new
            {
                jsonrpc = "2.0",
                id = 10,
                method = "tools/call",
                @params = new
                {
                    name = "eraloc_glossary_upsert",
                    arguments = new
                    {
                        dbPath,
                        entries = new[]
                        {
                            new { table = "TALENT", original = "恋慕", translation = "爱慕", verified = true },
                            new { table = "CHARA", original = "霊夢", translation = "灵梦", verified = true }
                        }
                    }
                }
            });
            var upsertResp = JsonNode.Parse(server.ProcessLine(upsertCall)!)!;
            Assert.False(upsertResp["result"]!["isError"]!.GetValue<bool>());

            // 4. Next ERB chunk should receive GlossaryHints from both Original and BranchPath
            var nextChunk = store.GetNextWorkChunk(TranslationTier.L1_CoreSkeleton)!;
            Assert.Contains(nextChunk.GlossaryHints, h => h.Table == "ABL" && h.Original == "気力" && h.Translation == "精力");
            Assert.Contains(nextChunk.GlossaryHints, h => h.Table == "CHARA" && h.Original == "霊夢" && h.Translation == "灵梦");
            Assert.Contains(nextChunk.GlossaryHints, h => h.Table == "TALENT" && h.Original == "恋慕" && h.Translation == "爱慕");
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void PrintButton_ConstantFoldedInterpolation_ExtractsRawSpanAndWritesBackCleanly()
    {
        string root = Path.Combine(Path.GetTempPath(), $"era_btn_src_{Guid.NewGuid():N}");
        string outDir = Path.Combine(Path.GetTempPath(), $"era_btn_out_{Guid.NewGuid():N}");
        string erbDir = Path.Combine(root, "ERB", "SYSTEM");
        string csvDir = Path.Combine(root, "CSV");
        Directory.CreateDirectory(erbDir);
        Directory.CreateDirectory(csvDir);

        File.WriteAllText(Path.Combine(erbDir, "NEWGAME.ERB"), """
            @EVENTFIRST
            PRINTBUTTON @"%"1.　一人減らす　　",30,LEFT%%"(二人で開始)",40,RIGHT%", 1
            """);
        File.WriteAllText(Path.Combine(csvDir, "Abl.csv"), "0,体力\n");
        string dbPath = Path.Combine(root, "eraloc.db");

        try
        {
            var bundle = new AstExtractor().ExtractFromGame(root);
            using var store = new SqliteStore(dbPath);
            store.SaveExtraction(bundle);

            var chunk = store.GetNextWorkChunk(TranslationTier.L1_CoreSkeleton)!;
            var btnItem = chunk.Items.Single(i => i.CommandKind == "PRINTBUTTON");
            Assert.Equal("""%"1.　一人減らす　　",30,LEFT%%"(二人で開始)",40,RIGHT%""", btnItem.Original);

            var commitReport = store.CommitTranslations(
                [new AgentCommitItem(btnItem.Hash, """%"1.　减少一人　　",30,LEFT%%"(两人开始)",40,RIGHT%""")],
                strict: true);
            Assert.Equal(1, commitReport.AcceptedCount);

            var wbReport = new SourceWriteBack().ApplyToDirectory(root, outDir, store.GetWriteBackOccurrences());
            Assert.Equal(1, wbReport.AppliedOccurrences);
            Assert.Equal(0, wbReport.SkippedOccurrences);
            Assert.Empty(wbReport.Warnings);

            string patched = File.ReadAllText(Path.Combine(outDir, "ERB", "SYSTEM", "NEWGAME.ERB"));
            Assert.Contains("""PRINTBUTTON @"%"1.　减少一人　　",30,LEFT%%"(两人开始)",40,RIGHT%", 1""", patched);
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
            if (Directory.Exists(outDir)) Directory.Delete(outDir, recursive: true);
        }
    }

    [Fact]
    public void SafeCallAnalyzer_BlocksStrformAndMultiArgEvaluateChain_WhileAllowingPureDisplayElement()
    {
        string root = Path.Combine(Path.GetTempPath(), $"era_safecall_{Guid.NewGuid():N}");
        string erbDir = Path.Combine(root, "ERB");
        string csvDir = Path.Combine(root, "CSV");
        Directory.CreateDirectory(erbDir);
        Directory.CreateDirectory(csvDir);

        File.WriteAllText(Path.Combine(csvDir, "Mark.csv"), "0,快楽刻印\n");
        File.WriteAllText(Path.Combine(csvDir, "Abl.csv"), "0,欲望\n");
        File.WriteAllText(Path.Combine(csvDir, "Palam.csv"), "0,崩壊\n");

        File.WriteAllText(Path.Combine(erbDir, "MAIN.ERB"), """
            @SHOW_SHOP
            CALL DISPLAY_FALLEN_PARTS(0, "MARK", "快楽刻印", 3)
            CALL COM_ORDER_CALC_VALUE_BY_MARK(0, "快楽刻印", 2)
            CALL COM_ORDER_ELEMENT(0, "欲望", ABL:0:欲望 * 4)
            CALL COLOR_PRINT_S("崩壊", 0xF03333)

            @DISPLAY_FALLEN_PARTS(targetChara, ruleType = "", ruleName = "", minRuleValue = 0)
            #DIM targetChara
            #DIMS ruleType
            #DIMS ruleName
            #DIM minRuleValue
            #DIMS ruleText
            #DIMS displayText
            ruleText = %ruleType%:%TOSTR(targetChara)%:%ruleName%
            displayText = %ruleName%
            CALL DISPLAY_FALLEN_PARTS_CORE(displayText, ruleText, targetChara)

            @DISPLAY_FALLEN_PARTS_CORE(displayText, ruleText, targetChara)
            #DIMS displayText
            #DIMS ruleText
            #DIM targetChara
            #DIM calcResult
            calcResult = EVALUATE(ruleText, targetChara)
            PRINTFORML %displayText%:{calcResult}

            @EVALUATE(evalString, targetChara)
            #FUNCTION
            #DIMS evalString
            #DIM targetChara
            RETURNF TOINT(STRFORM("{" + evalString + "}"))

            @COM_ORDER_CALC_VALUE_BY_MARK(comValue, markKey, mult)
            #DIM REF comValue
            #DIMS markKey
            #DIM mult
            PRINTFORML %markKey%

            @COM_ORDER_ELEMENT(chara, labelText, val)
            #DIM chara
            #DIMS labelText
            #DIM val
            PRINTFORML %labelText%({val})

            @COLOR_PRINT_S(text, col)
            #DIMS text
            #DIM col
            PRINTFORML %text%
            """);

        try
        {
            var bundle = new AstExtractor().ExtractFromGame(root);
            var safeCallArgs = bundle.Items.Where(i => i.CommandKind == "SAFE_CALL_ARG").Select(i => i.Original).ToList();

            Assert.DoesNotContain("快楽刻印", safeCallArgs);
            Assert.Contains("欲望", safeCallArgs);
            Assert.Contains("崩壊", safeCallArgs);
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void AlignmentPaddingCompensator_CompensatesRightAlignInternalColsAndInlinePrint_WhilePreservingDialogue()
    {
        string[] lines =
        [
            "@SHOW_MENU",
            "PRINTL 　　　　　髪",
            "PRINTL 　　　太もも",
            @"PRINTFORML [2] 襲撃イベント　　　　：\@ FLAG:0 ? ON # OFF\@",
            "PRINT [103] - アイテム　　　　",
            "PRINT [104] - アイテム　　　　",
            "PRINT [198] - キャラ除外・復帰",
            "PRINTFORML 「おはようございます」"
        ];

        var occs = new List<WriteBackOccurrence>
        {
            new("ERB/MENU.ERB", 2, 7, 13, "　　　　　髪", "发"),
            new("ERB/MENU.ERB", 3, 7, 13, "　　　太もも", "大腿"),
            new("ERB/MENU.ERB", 4, 11, 43, @"[2] 襲撃イベント　　　　：\@ FLAG:0 ? ON # OFF\@", @"[2] 袭击事件：\@ FLAG:0 ? ON # OFF\@"),
            new("ERB/MENU.ERB", 5, 6, 18, "[103] - アイテム", "[103] - 道具"),
            new("ERB/MENU.ERB", 7, 6, 22, "[198] - キャラ除外・復帰", "[198] - 角色除外"),
            new("ERB/MENU.ERB", 8, 11, 22, "「おはようございます」", "「早上好」")
        };

        var adjusted = AlignmentPaddingCompensator.CompensateFileOccurrences(lines, occs);

        // Pass 1: 右对齐兄弟行保持一致的总宽度（12）
        Assert.Equal(12, AlignmentPaddingCompensator.GetDisplayWidth(adjusted[0].Translation));
        Assert.Equal(12, AlignmentPaddingCompensator.GetDisplayWidth(adjusted[1].Translation));

        // Pass 2: 内部双栏间距恢复到原右栏起始列（24）
        int colonIdx = adjusted[2].Translation.IndexOf('：');
        Assert.True(colonIdx > 0);
        Assert.Equal(24, AlignmentPaddingCompensator.GetDisplayWidth(adjusted[2].Translation[..colonIdx]));

        // Pass 3: 不换行 PRINT 菜单单元格与满宽兄弟行保持相同总宽度（24）
        Assert.Equal(lines[4].Length, adjusted[3].SpanEnd);
        Assert.Equal(24, AlignmentPaddingCompensator.GetDisplayWidth(adjusted[3].Translation));
        Assert.Equal(24, AlignmentPaddingCompensator.GetDisplayWidth(adjusted[4].Translation));

        // 普通对话不被加空格
        Assert.Equal("「早上好」", adjusted[5].Translation);
    }

    [Fact]
    public void SourceWriteBack_PopulatesStructuredSkippedItems_WithReasonAndHint()
    {
        string root = Path.Combine(Path.GetTempPath(), $"era_wb_skip_{Guid.NewGuid():N}");
        string gameDir = Path.Combine(root, "game");
        string outDir = Path.Combine(root, "out");
        Directory.CreateDirectory(Path.Combine(gameDir, "ERB"));

        File.WriteAllText(Path.Combine(gameDir, "ERB", "A.ERB"), """
            @TEST_FN
            PRINTL こんにちは
            """);

        try
        {
            var occurrences = new List<WriteBackOccurrence>
            {
                new("ERB/A.ERB", 2, 7, 12, "違う文字", "你好"),
                new("ERB/MISSING.ERB", 1, 0, 3, "abc", "def")
            };

            var report = new SourceWriteBack().ApplyToDirectory(gameDir, outDir, occurrences);
            Assert.Equal(2, report.SkippedOccurrences);
            Assert.NotNull(report.SkippedItems);
            Assert.Equal(2, report.SkippedItems!.Count);
            Assert.Contains(report.SkippedItems, s => s.Reason == "SPAN_MISMATCH" && s.RelFile == "ERB/A.ERB" && !string.IsNullOrWhiteSpace(s.Hint));
            Assert.Contains(report.SkippedItems, s => s.Reason == "FILE_NOT_FOUND" && s.RelFile == "ERB/MISSING.ERB" && !string.IsNullOrWhiteSpace(s.Hint));
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void EmueraVerifier_VerifyWithBaseline_DetectsNewDiagnosticsAndLevelDeltas()
    {
        string root = Path.Combine(Path.GetTempPath(), $"era_vdiff_{Guid.NewGuid():N}");
        string baseDir = Path.Combine(root, "base");
        string outDir = Path.Combine(root, "out");
        Directory.CreateDirectory(Path.Combine(baseDir, "ERB"));
        Directory.CreateDirectory(Path.Combine(baseDir, "CSV"));
        Directory.CreateDirectory(Path.Combine(outDir, "ERB"));
        Directory.CreateDirectory(Path.Combine(outDir, "CSV"));

        File.WriteAllText(Path.Combine(baseDir, "CSV", "GameBase.csv"), "タイトル,TestGame\n");
        File.WriteAllText(Path.Combine(baseDir, "ERB", "MAIN.ERB"), """
            @SYSTEM_TITLE
            PRINTL テスト
            """);

        File.WriteAllText(Path.Combine(outDir, "CSV", "GameBase.csv"), "タイトル,TestGame\n");
        File.WriteAllText(Path.Combine(outDir, "ERB", "MAIN.ERB"), """
            @SYSTEM_TITLE
            IF FLAG:0 == 1
                PRINTL 测试
            """);

        try
        {
            var diff = new EmueraVerifier().VerifyWithBaseline(outDir, baseDir);
            Assert.True(diff.NewLevel2 > 0 || diff.NewLevel3 > 0);
            Assert.NotEmpty(diff.NewDiagnostics);
            Assert.All(diff.NewDiagnostics, d => Assert.False(Path.IsPathRooted(d.File ?? "")));
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }


    [Fact]
    public void McpServer_QueryUpdateAndResetTexts_SupportsSelfHealingAndVerifiedProtection()
    {
        string root = Path.Combine(Path.GetTempPath(), $"era_mcp_heal_{Guid.NewGuid():N}");
        string erbDir = Path.Combine(root, "ERB", "SYSTEM");
        string dbPath = Path.Combine(root, "eraloc.db");
        Directory.CreateDirectory(erbDir);

        File.WriteAllText(Path.Combine(erbDir, "MAIN.ERB"), """
            @SYSTEM_TITLE
            PRINTL 最初のテスト
            PRINTL 二番目のテスト
            """);

        try
        {
            var server = new McpServer(dbPath);

            // Init
            server.ProcessLine(JsonSerializer.Serialize(new
            {
                jsonrpc = "2.0", id = 1, method = "tools/call",
                @params = new { name = "eraloc_init", arguments = new { gameDir = root, dbPath, seedBuiltinGlossary = false } }
            }));

            // Lease & commit both
            var rNext = JsonNode.Parse(server.ProcessLine(JsonSerializer.Serialize(new
            {
                jsonrpc = "2.0", id = 2, method = "tools/call",
                @params = new { name = "eraloc_next_ir", arguments = new { dbPath, tier = "L1_CoreSkeleton" } }
            }))!)!;
            var nextPayload = JsonNode.Parse(rNext["result"]!["content"]![0]!["text"]!.GetValue<string>())!;
            string batchId = nextPayload["payload"]!["BatchId"]!.GetValue<string>();
            string irPrompt = nextPayload["payload"]!["IrPrompt"]!.GetValue<string>();

            var id1 = System.Text.RegularExpressions.Regex.Match(irPrompt, @"\[([0-9A-Za-z]{3}\.[0-9A-Za-z]{2})\]\s*最初のテスト").Groups[1].Value;
            var id2 = System.Text.RegularExpressions.Regex.Match(irPrompt, @"\[([0-9A-Za-z]{3}\.[0-9A-Za-z]{2})\]\s*二番目のテスト").Groups[1].Value;

            server.ProcessLine(JsonSerializer.Serialize(new
            {
                jsonrpc = "2.0", id = 3, method = "tools/call",
                @params = new
                {
                    name = "eraloc_commit_ir",
                    arguments = new
                    {
                        dbPath,
                        batchId,
                        translations = new Dictionary<string, string> { [id1] = "第一个测试", [id2] = "第二个测试" }
                    }
                }
            }));

            // Query by search
            var rQuery = JsonNode.Parse(server.ProcessLine(JsonSerializer.Serialize(new
            {
                jsonrpc = "2.0", id = 4, method = "tools/call",
                @params = new { name = "eraloc_query_texts", arguments = new { dbPath, search = "第一个" } }
            }))!)!;
            var queryPayload = JsonNode.Parse(rQuery["result"]!["content"]![0]!["text"]!.GetValue<string>())!;
            Assert.Equal(1, queryPayload["totalMatched"]!.GetValue<int>());
            string hash1 = queryPayload["items"]![0]!["TextHash"]!.GetValue<string>();

            // Update & lock first entry as Verified
            var rUpd = JsonNode.Parse(server.ProcessLine(JsonSerializer.Serialize(new
            {
                jsonrpc = "2.0", id = 5, method = "tools/call",
                @params = new
                {
                    name = "eraloc_update_text",
                    arguments = new { dbPath, textHash = hash1, translation = "精校第一条", stage = "Verified" }
                }
            }))!)!;
            var updPayload = JsonNode.Parse(rUpd["result"]!["content"]![0]!["text"]!.GetValue<string>())!;
            Assert.True(updPayload["ok"]!.GetValue<bool>());

            // Invalid stage / fromStage must fail with isError=true instead of silently becoming null
            var rBadStage = JsonNode.Parse(server.ProcessLine(JsonSerializer.Serialize(new
            {
                jsonrpc = "2.0", id = 6, method = "tools/call",
                @params = new { name = "eraloc_reset_texts", arguments = new { dbPath, relFile = "MAIN.ERB", fromStage = "Done" } }
            }))!)!;
            Assert.True(rBadStage["result"]!["isError"]!.GetValue<bool>());

            var rBadUpdate = JsonNode.Parse(server.ProcessLine(JsonSerializer.Serialize(new
            {
                jsonrpc = "2.0", id = 7, method = "tools/call",
                @params = new { name = "eraloc_update_text", arguments = new { dbPath, textHash = hash1, stage = "Verifiedd" } }
            }))!)!;
            Assert.True(rBadUpdate["result"]!["isError"]!.GetValue<bool>());

            // Reset by relFile (Verified should be skipped!)
            var rReset = JsonNode.Parse(server.ProcessLine(JsonSerializer.Serialize(new
            {
                jsonrpc = "2.0", id = 8, method = "tools/call",
                @params = new { name = "eraloc_reset_texts", arguments = new { dbPath, relFile = "MAIN.ERB" } }
            }))!)!;
            var resetPayload = JsonNode.Parse(rReset["result"]!["content"]![0]!["text"]!.GetValue<string>())!;
            Assert.Equal(1, resetPayload["report"]!["ResetCount"]!.GetValue<int>());
            Assert.Equal(1, resetPayload["report"]!["SkippedVerifiedCount"]!.GetValue<int>());

            // Lease remaining pending entry, partial-commit nothing (or release early via eraloc_release_batch)
            var rNext2 = JsonNode.Parse(server.ProcessLine(JsonSerializer.Serialize(new
            {
                jsonrpc = "2.0", id = 9, method = "tools/call",
                @params = new { name = "eraloc_next_ir", arguments = new { dbPath, tier = "L1_CoreSkeleton" } }
            }))!)!;
            string batch2 = JsonNode.Parse(rNext2["result"]!["content"]![0]!["text"]!.GetValue<string>())!["payload"]!["BatchId"]!.GetValue<string>();

            var rNextLocked = JsonNode.Parse(server.ProcessLine(JsonSerializer.Serialize(new
            {
                jsonrpc = "2.0", id = 10, method = "tools/call",
                @params = new { name = "eraloc_next_ir", arguments = new { dbPath, tier = "L1_CoreSkeleton" } }
            }))!)!;
            Assert.Null(JsonNode.Parse(rNextLocked["result"]!["content"]![0]!["text"]!.GetValue<string>())!["payload"]);

            var rRelease = JsonNode.Parse(server.ProcessLine(JsonSerializer.Serialize(new
            {
                jsonrpc = "2.0", id = 11, method = "tools/call",
                @params = new { name = "eraloc_release_batch", arguments = new { dbPath, batchId = batch2 } }
            }))!)!;
            Assert.True(JsonNode.Parse(rRelease["result"]!["content"]![0]!["text"]!.GetValue<string>())!["released"]!.GetValue<bool>());

            var rNextAfterRelease = JsonNode.Parse(server.ProcessLine(JsonSerializer.Serialize(new
            {
                jsonrpc = "2.0", id = 12, method = "tools/call",
                @params = new { name = "eraloc_next_ir", arguments = new { dbPath, tier = "L1_CoreSkeleton" } }
            }))!)!;
            Assert.NotNull(JsonNode.Parse(rNextAfterRelease["result"]!["content"]![0]!["text"]!.GetValue<string>())!["payload"]);
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void ApplyWorkflow_ProtectsSourceDirectoryFromOverwriteUnlessExplicit()
    {
        string root = Path.Combine(Path.GetTempPath(), $"era_apply_guard_{Guid.NewGuid():N}");
        string dbPath = Path.Combine(root, "eraloc.db");
        Directory.CreateDirectory(Path.Combine(root, "ERB"));
        File.WriteAllText(Path.Combine(root, "ERB", "MAIN.ERB"), "@SYSTEM_TITLE\nPRINTL テスト\n");

        try
        {
            var bundle = new AstExtractor().ExtractFromGame(root);
            using (var store = new SqliteStore(dbPath))
            {
                store.SaveExtraction(bundle);
            }

            // 1. Same directory without allowOverwrite must fail
            Assert.Throws<InvalidOperationException>(() =>
                EraLoc.Host.Translation.ApplyWorkflow.Execute(root, root, dbPath));

            // 2. Subdirectory inside gameDir must fail
            Assert.Throws<InvalidOperationException>(() =>
                EraLoc.Host.Translation.ApplyWorkflow.Execute(root, Path.Combine(root, "out"), dbPath));

            // 3. Separate sibling directory succeeds
            string siblingOut = root + "_out";
            try
            {
                var res = EraLoc.Host.Translation.ApplyWorkflow.Execute(root, siblingOut, dbPath);
                Assert.True(res.Ok);
            }
            finally
            {
                if (Directory.Exists(siblingOut)) Directory.Delete(siblingOut, recursive: true);
            }
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void McpServer_P1_StrictTierValidation_BatchListing_AndPartialCommitVisibility()
    {
        string root = Path.Combine(Path.GetTempPath(), $"era_mcp_p1_{Guid.NewGuid():N}");
        string erbDir = Path.Combine(root, "ERB", "SYSTEM");
        string dbPath = Path.Combine(root, "eraloc.db");
        Directory.CreateDirectory(erbDir);

        File.WriteAllText(Path.Combine(erbDir, "MAIN.ERB"), """
            @SYSTEM_TITLE
            PRINTL テスト一行目
            PRINTL テスト二行目
            """);

        try
        {
            var server = new McpServer(dbPath);
            server.ProcessLine(JsonSerializer.Serialize(new
            {
                jsonrpc = "2.0", id = 1, method = "tools/call",
                @params = new { name = "eraloc_init", arguments = new { gameDir = root, dbPath, seedBuiltinGlossary = false } }
            }));

            // 1. Invalid tier must return isError=true instead of silently falling back to L1_CoreSkeleton
            var rBadTier = JsonNode.Parse(server.ProcessLine(JsonSerializer.Serialize(new
            {
                jsonrpc = "2.0", id = 2, method = "tools/call",
                @params = new { name = "eraloc_next_ir", arguments = new { dbPath, tier = "L2" } }
            }))!)!;
            Assert.True(rBadTier["result"]!["isError"]!.GetValue<bool>());

            // 2. Lease valid batch and verify stats + eraloc_list_batches show active lease
            var rNext = JsonNode.Parse(server.ProcessLine(JsonSerializer.Serialize(new
            {
                jsonrpc = "2.0", id = 3, method = "tools/call",
                @params = new { name = "eraloc_next_ir", arguments = new { dbPath, tier = "L1_CoreSkeleton" } }
            }))!)!;
            var nextPayload = JsonNode.Parse(rNext["result"]!["content"]![0]!["text"]!.GetValue<string>())!;
            string batchId = nextPayload["payload"]!["BatchId"]!.GetValue<string>();
            string irPrompt = nextPayload["payload"]!["IrPrompt"]!.GetValue<string>();
            string id1 = System.Text.RegularExpressions.Regex.Match(irPrompt, @"\[([0-9A-Za-z]{3}\.[0-9A-Za-z]{2})\]\s*テスト一行目").Groups[1].Value;
            string id2 = System.Text.RegularExpressions.Regex.Match(irPrompt, @"\[([0-9A-Za-z]{3}\.[0-9A-Za-z]{2})\]\s*テスト二行目").Groups[1].Value;

            var rStatsLeased = JsonNode.Parse(server.ProcessLine(JsonSerializer.Serialize(new
            {
                jsonrpc = "2.0", id = 4, method = "tools/call",
                @params = new { name = "eraloc_stats", arguments = new { dbPath } }
            }))!)!;
            var statsLeased = JsonNode.Parse(rStatsLeased["result"]!["content"]![0]!["text"]!.GetValue<string>())!["stats"]!;
            Assert.Equal(1, statsLeased["ActiveLeasedBatches"]!.GetValue<int>());
            Assert.Equal(2, statsLeased["LeasedUnique"]!.GetValue<int>());

            var rListLeased = JsonNode.Parse(server.ProcessLine(JsonSerializer.Serialize(new
            {
                jsonrpc = "2.0", id = 5, method = "tools/call",
                @params = new { name = "eraloc_list_batches", arguments = new { dbPath, status = "leased" } }
            }))!)!;
            var listLeased = JsonNode.Parse(rListLeased["result"]!["content"]![0]!["text"]!.GetValue<string>())!;
            Assert.Equal(1, listLeased["count"]!.GetValue<int>());
            Assert.Equal(batchId, listLeased["batches"]![0]!["BatchId"]!.GetValue<string>());
            Assert.Equal(2, listLeased["batches"]![0]!["PendingItemCount"]!.GetValue<int>());

            // 3. Partial commit returns batchStatus="leased" and remainingIds=[id2]
            var rPartial = JsonNode.Parse(server.ProcessLine(JsonSerializer.Serialize(new
            {
                jsonrpc = "2.0", id = 6, method = "tools/call",
                @params = new
                {
                    name = "eraloc_commit_ir",
                    arguments = new
                    {
                        dbPath,
                        batchId,
                        allowPartial = true,
                        translations = new Dictionary<string, string> { [id1] = "测试第一行" }
                    }
                }
            }))!)!;
            var partialPayload = JsonNode.Parse(rPartial["result"]!["content"]![0]!["text"]!.GetValue<string>())!;
            Assert.True(partialPayload["ok"]!.GetValue<bool>());
            Assert.Equal("leased", partialPayload["batchStatus"]!.GetValue<string>());
            Assert.Equal(id2, partialPayload["remainingIds"]![0]!.GetValue<string>());

            // 4. Completing remaining ID transitions batchStatus to "committed" and clears active leases
            var rFull = JsonNode.Parse(server.ProcessLine(JsonSerializer.Serialize(new
            {
                jsonrpc = "2.0", id = 7, method = "tools/call",
                @params = new
                {
                    name = "eraloc_commit_ir",
                    arguments = new
                    {
                        dbPath,
                        batchId,
                        translations = new Dictionary<string, string> { [id2] = "测试第二行" }
                    }
                }
            }))!)!;
            var fullPayload = JsonNode.Parse(rFull["result"]!["content"]![0]!["text"]!.GetValue<string>())!;
            Assert.True(fullPayload["ok"]!.GetValue<bool>());
            Assert.Equal("committed", fullPayload["batchStatus"]!.GetValue<string>());
            Assert.Empty(fullPayload["remainingIds"]!.AsArray());

            var rStatsDone = JsonNode.Parse(server.ProcessLine(JsonSerializer.Serialize(new
            {
                jsonrpc = "2.0", id = 8, method = "tools/call",
                @params = new { name = "eraloc_stats", arguments = new { dbPath } }
            }))!)!;
            var statsDone = JsonNode.Parse(rStatsDone["result"]!["content"]![0]!["text"]!.GetValue<string>())!["stats"]!;
            Assert.Equal(0, statsDone["ActiveLeasedBatches"]!.GetValue<int>());
            Assert.Equal(0, statsDone["LeasedUnique"]!.GetValue<int>());
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void McpServer_P1_ProgressByFile_InspectContext_AndRunBatchSmokeMode()
    {
        string root = Path.Combine(Path.GetTempPath(), $"era_mcp_p1_extra_{Guid.NewGuid():N}");
        string sysDir = Path.Combine(root, "ERB", "SYSTEM");
        string kojoDir = Path.Combine(root, "ERB", "KOJO", "K1");
        string csvDir = Path.Combine(root, "CSV");
        string dbPath = Path.Combine(root, "eraloc.db");
        Directory.CreateDirectory(sysDir);
        Directory.CreateDirectory(kojoDir);
        Directory.CreateDirectory(csvDir);

        File.WriteAllText(Path.Combine(csvDir, "GAMEBASE.CSV"), "コード,1\nバージョン,1000\nタイトル,SmokeTest\n");
        File.WriteAllText(Path.Combine(sysDir, "MAIN.ERB"), """
            @SYSTEM_TITLE
            PRINTL タイトル一行目
            PRINTL タイトル二行目
            PRINTBUTTON "[0] 始める", 0
            PRINTL
            INPUT
            QUIT
            """);
        File.WriteAllText(Path.Combine(kojoDir, "K1.ERB"), """
            @KOJO_K1
            PRINTL 口上テスト一
            PRINTL 口上テスト二
            """);

        try
        {
            var server = new McpServer(dbPath);
            server.ProcessLine(JsonSerializer.Serialize(new
            {
                jsonrpc = "2.0", id = 1, method = "tools/call",
                @params = new { name = "eraloc_init", arguments = new { gameDir = root, dbPath, seedBuiltinGlossary = false } }
            }));

            // Commit one item in SYSTEM/MAIN.ERB so we have mixed Translated + Pending
            var qRes = JsonNode.Parse(server.ProcessLine(JsonSerializer.Serialize(new
            {
                jsonrpc = "2.0", id = 2, method = "tools/call",
                @params = new { name = "eraloc_query_texts", arguments = new { dbPath, search = "タイトル一行目" } }
            }))!)!;
            string hash1 = JsonNode.Parse(qRes["result"]!["content"]![0]!["text"]!.GetValue<string>())!["items"]![0]!["TextHash"]!.GetValue<string>();
            server.ProcessLine(JsonSerializer.Serialize(new
            {
                jsonrpc = "2.0", id = 3, method = "tools/call",
                @params = new { name = "eraloc_update_text", arguments = new { dbPath, textHash = hash1, translation = "标题第一行" } }
            }));

            // 1. eraloc_progress_by_file per-file and grouped by depth=2
            var rProgFile = JsonNode.Parse(server.ProcessLine(JsonSerializer.Serialize(new
            {
                jsonrpc = "2.0", id = 4, method = "tools/call",
                @params = new { name = "eraloc_progress_by_file", arguments = new { dbPath, onlyPending = true } }
            }))!)!;
            var progFilePayload = JsonNode.Parse(rProgFile["result"]!["content"]![0]!["text"]!.GetValue<string>())!;
            Assert.Equal(2, progFilePayload["count"]!.GetValue<int>());

            var rProgDir = JsonNode.Parse(server.ProcessLine(JsonSerializer.Serialize(new
            {
                jsonrpc = "2.0", id = 5, method = "tools/call",
                @params = new { name = "eraloc_progress_by_file", arguments = new { dbPath, groupDepth = 2 } }
            }))!)!;
            var progDirPayload = JsonNode.Parse(rProgDir["result"]!["content"]![0]!["text"]!.GetValue<string>())!;
            var dirPaths = progDirPayload["files"]!.AsArray().Select(n => n!["Path"]!.GetValue<string>()).ToList();
            Assert.Contains("ERB/KOJO", dirPaths);
            Assert.Contains("ERB/SYSTEM", dirPaths);

            // 2. eraloc_inspect_context returns sequential translated + pending items
            var rCtx = JsonNode.Parse(server.ProcessLine(JsonSerializer.Serialize(new
            {
                jsonrpc = "2.0", id = 6, method = "tools/call",
                @params = new { name = "eraloc_inspect_context", arguments = new { dbPath, funcName = "SYSTEM_TITLE", aroundLine = 2, window = 2 } }
            }))!)!;
            var ctxPayload = JsonNode.Parse(rCtx["result"]!["content"]![0]!["text"]!.GetValue<string>())!;
            var ctxItems = ctxPayload["items"]!.AsArray();
            Assert.True(ctxItems.Count >= 2);
            Assert.Equal("タイトル一行目", ctxItems[0]!["Original"]!.GetValue<string>());
            Assert.Equal("标题第一行", ctxItems[0]!["Translation"]!.GetValue<string>());
            Assert.Equal("Translated", ctxItems[0]!["Stage"]!.GetValue<string>());
            Assert.Equal("タイトル二行目", ctxItems[1]!["Original"]!.GetValue<string>());
            Assert.Equal("Pending", ctxItems[1]!["Stage"]!.GetValue<string>());

            // 3. eraloc_run_batch preset smoke mode (no cases required!)
            var rSmoke = JsonNode.Parse(server.ProcessLine(JsonSerializer.Serialize(new
            {
                jsonrpc = "2.0", id = 7, method = "tools/call",
                @params = new { name = "eraloc_run_batch", arguments = new { gameDir = root } }
            }))!)!;
            var smokePayload = JsonNode.Parse(rSmoke["result"]!["content"]![0]!["text"]!.GetValue<string>())!;
            Assert.True(smokePayload["ok"]!.GetValue<bool>());
            Assert.True(smokePayload["smokeMode"]!.GetValue<bool>());
            Assert.Equal(1, smokePayload["report"]!["TotalCases"]!.GetValue<int>());
            Assert.Equal(1, smokePayload["report"]!["PassedCases"]!.GetValue<int>());
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }
    [Fact]
    public void ExportPendingAndImportDirectory_RoundTripsByFilePacks_WithLinterValidation()
    {
        string root = Path.Combine(Path.GetTempPath(), $"era_exppend_{Guid.NewGuid():N}");
        string erbDir = Path.Combine(root, "ERB", "SYSTEM");
        string csvDir = Path.Combine(root, "CSV");
        string pendingDir = Path.Combine(root, "pending_l1");
        string dbPath = Path.Combine(root, "eraloc.db");
        Directory.CreateDirectory(erbDir);
        Directory.CreateDirectory(csvDir);

        File.WriteAllText(Path.Combine(csvDir, "Abl.csv"), "0,体力\n");
        File.WriteAllText(Path.Combine(erbDir, "MAIN.ERB"), """
            @SYSTEM_TITLE
            PRINTL 最初のメッセージ
            PRINTFORML %CALLNAME:MASTER%の体力
            """);

        try
        {
            var bundle = new AstExtractor().ExtractFromGame(root);
            using (var store = new SqliteStore(dbPath))
            {
                store.SaveExtraction(bundle);
            }

            // 1. Export pending L1 items grouped by file
            int expExit = Program.Main(["export-pending", "--db", dbPath, "--out", pendingDir, "--tier", "L1_CoreSkeleton"]);
            Assert.Equal(0, expExit);

            string csvPackPath = Path.Combine(pendingDir, "CSV", "Abl.csv.json");
            string erbPackPath = Path.Combine(pendingDir, "ERB", "SYSTEM", "MAIN.ERB.json");
            string manifestPath = Path.Combine(pendingDir, "_manifest.json");
            Assert.True(File.Exists(csvPackPath));
            Assert.True(File.Exists(erbPackPath));
            Assert.True(File.Exists(manifestPath));

            var manifest1 = JsonNode.Parse(File.ReadAllText(manifestPath))!;
            Assert.Equal("eraloc-pending-manifest", manifest1["format"]!.GetValue<string>());
            Assert.Equal(2, manifest1["fileCount"]!.GetValue<int>());
            Assert.Equal(3, manifest1["totalItems"]!.GetValue<int>());

            // 2. Verify v2 grouped-by-func format & omitted null/empty fields; fill CSV pack + 1 of 2 ERB items
            var csvJson = JsonNode.Parse(File.ReadAllText(csvPackPath))!;
            Assert.Equal(2, csvJson["schemaVersion"]!.GetValue<int>());
            var csvFirstItem = csvJson["functions"]![0]!["items"]![0]!.AsObject();
            Assert.False(csvFirstItem.ContainsKey("command"));
            Assert.False(csvFirstItem.ContainsKey("branch"));
            csvFirstItem["translation"] = "体力值";
            File.WriteAllText(csvPackPath, csvJson.ToJsonString());

            var erbJson = JsonNode.Parse(File.ReadAllText(erbPackPath))!;
            Assert.Equal(2, erbJson["schemaVersion"]!.GetValue<int>());
            var erbFnItems = erbJson["functions"]![0]!["items"]!.AsArray();
            Assert.False(erbFnItems[0]!.AsObject().ContainsKey("csvField"));
            Assert.False(erbFnItems[0]!.AsObject().ContainsKey("branch"));
            erbFnItems[0]!["translation"] = "第一条消息";
            // items[1] left as "" to verify skippedEmptyCount behavior
            File.WriteAllText(erbPackPath, erbJson.ToJsonString());

            int impExit = Program.Main(["import", "--db", dbPath, "--in", pendingDir]);
            Assert.Equal(0, impExit);

            // 2b. Re-export with --clean: completed CSV pack should be removed, ERB pack should shrink to 1 item
            int cleanExpExit = Program.Main(["export-pending", "--db", dbPath, "--out", pendingDir, "--tier", "L1_CoreSkeleton", "--clean"]);
            Assert.Equal(0, cleanExpExit);
            Assert.False(File.Exists(csvPackPath));
            Assert.True(File.Exists(erbPackPath));
            var manifest2 = JsonNode.Parse(File.ReadAllText(manifestPath))!;
            Assert.Equal(1, manifest2["fileCount"]!.GetValue<int>());
            Assert.Equal(1, manifest2["totalItems"]!.GetValue<int>());
            erbJson = JsonNode.Parse(File.ReadAllText(erbPackPath))!;
            Assert.Single(erbJson["functions"]![0]!["items"]!.AsArray());

            // 3. Corrupt placeholder in remaining item and verify strict import rejects it
            erbJson["functions"]![0]!["items"]![0]!["translation"] = "缺少占位符";
            File.WriteAllText(erbPackPath, erbJson.ToJsonString());
            int badImpExit = Program.Main(["import", "--db", dbPath, "--in", pendingDir]);
            Assert.Equal(2, badImpExit);

            // 4. Fix placeholder and re-import directory cleanly
            erbJson["functions"]![0]!["items"]![0]!["translation"] = "%CALLNAME:MASTER%的体力";
            File.WriteAllText(erbPackPath, erbJson.ToJsonString());
            int okImpExit = Program.Main(["import", "--db", dbPath, "--in", pendingDir]);
            Assert.Equal(0, okImpExit);

            // 5. Re-export with --clean when 100% complete: no pack files left, manifest reports 0, import is a no-op
            int finalExpExit = Program.Main(["export-pending", "--db", dbPath, "--out", pendingDir, "--tier", "L1_CoreSkeleton", "--clean"]);
            Assert.Equal(0, finalExpExit);
            Assert.False(File.Exists(erbPackPath));
            var manifest3 = JsonNode.Parse(File.ReadAllText(manifestPath))!;
            Assert.Equal(0, manifest3["fileCount"]!.GetValue<int>());
            Assert.Equal(0, manifest3["totalItems"]!.GetValue<int>());
            Assert.Equal(0, Program.Main(["import", "--db", dbPath, "--in", pendingDir]));

            using var verifyStore = new SqliteStore(dbPath);
            var stats = verifyStore.GetStats();
            Assert.Equal(0, stats.PendingUnique);
            Assert.Equal(3, stats.DoneUnique);
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void SaveExtractionWithDiff_ReportsAddedPreservedObsoleteAndTmCandidates()
    {
        using var scope = new TestTempScope("eraloc_p2_tm_");
        string dbPath = scope.DbPath;
        using var store = new SqliteStore(dbPath);

        var hKeep = AstExtractor.ComputeTextHash("おはようございます");
        var hOld = AstExtractor.ComputeTextHash("今日もいい天気ですね。");
        var hRemoved = AstExtractor.ComputeTextHash("これは削除される行です");

        var bundle1 = new ExtractionBundle(
            Functions: [new ExtractedFunction("MAIN", "ERB/MAIN.ERB", true, TranslationTier.L1_CoreSkeleton, 10)],
            Items:
            [
                new ExtractedItem(hKeep, "おはようございます", TranslationTier.L1_CoreSkeleton, TextStage.Pending, "", "ERB/MAIN.ERB", "MAIN", 2, 7, 17, "PRINTL", [], null),
                new ExtractedItem(hOld, "今日もいい天気ですね。", TranslationTier.L1_CoreSkeleton, TextStage.Pending, "", "ERB/MAIN.ERB", "MAIN", 3, 7, 18, "PRINTL", [], null),
                new ExtractedItem(hRemoved, "これは削除される行です", TranslationTier.L1_CoreSkeleton, TextStage.Pending, "", "ERB/MAIN.ERB", "MAIN", 4, 7, 19, "PRINTL", [], null)
            ]);

        var diff1 = store.SaveExtractionWithDiff(bundle1);
        Assert.Equal(3, diff1.AddedCount);
        Assert.Equal(0, diff1.ObsoleteCount);

        store.UpdateText(hKeep, "早上好", TextStage.Verified);
        store.UpdateText(hOld, "今天天气也真好啊。", TextStage.Translated);

        var hPunctChanged = AstExtractor.ComputeTextHash("今日もいい天気ですね！");
        var hBrandNew = AstExtractor.ComputeTextHash("まったく新しい文章");

        var bundle2 = new ExtractionBundle(
            Functions: [new ExtractedFunction("MAIN", "ERB/MAIN.ERB", true, TranslationTier.L1_CoreSkeleton, 12)],
            Items:
            [
                new ExtractedItem(hKeep, "おはようございます", TranslationTier.L1_CoreSkeleton, TextStage.Pending, "", "ERB/MAIN.ERB", "MAIN", 2, 7, 17, "PRINTL", [], null),
                new ExtractedItem(hPunctChanged, "今日もいい天気ですね！", TranslationTier.L1_CoreSkeleton, TextStage.Pending, "", "ERB/MAIN.ERB", "MAIN", 3, 7, 18, "PRINTL", [], null),
                new ExtractedItem(hBrandNew, "まったく新しい文章", TranslationTier.L1_CoreSkeleton, TextStage.Pending, "", "ERB/MAIN.ERB", "MAIN", 5, 7, 16, "PRINTL", [], null)
            ]);

        var diff2 = store.SaveExtractionWithDiff(bundle2);
        Assert.Equal(2, diff2.AddedCount);
        Assert.Equal(1, diff2.PreservedTranslatedCount);
        Assert.Equal(0, diff2.PreservedPendingCount);
        Assert.Equal(2, diff2.ObsoleteCount); // hOld and hRemoved no longer have occurrences
        Assert.True(diff2.TmMatchedCount >= 1);

        var tm = diff2.TmCandidates.FirstOrDefault(c => c.TextHash == hPunctChanged);
        Assert.NotNull(tm);
        Assert.Equal("今天天气也真好啊。", tm.MatchedTranslation);
        Assert.True(tm.Similarity >= 0.90);
    }

    [Fact]
    public void AstExtractor_LocksCrossFileLogicKeyStringsInPrintButtonAndComparisons()
    {
        string gameDir = Path.Combine(Path.GetTempPath(), $"eraloc_p2_safety_{Guid.NewGuid():N}");
        Directory.CreateDirectory(Path.Combine(gameDir, "CSV"));
        Directory.CreateDirectory(Path.Combine(gameDir, "ERB"));

        try
        {
            File.WriteAllText(Path.Combine(gameDir, "CSV", "GAMEBASE.CSV"), "タイトル,SafetyTest\nコード,1\n");
            File.WriteAllText(Path.Combine(gameDir, "ERB", "UI.ERB"), """
                @SYSTEM_TITLE
                PRINTBUTTON "はい", "はい"
                PRINTL いいえ
                PRINTBUTTON "攻撃する", "ATTACK"
                PRINTL こんにちは
                RETURN
                """);
            File.WriteAllText(Path.Combine(gameDir, "ERB", "LOGIC.ERB"), """
                @CHECK_CHOICE
                SELECTCASE RESULTS
                CASE "はい", "ATTACK"
                    PRINTL 選択されました
                ENDSELECT
                IF ARGS == "いいえ"
                    PRINTL キャンセル
                ENDIF
                RETURN
                """);

            var bundle = new AstExtractor().ExtractFromGame(gameDir);

            var yesItem = bundle.Items.First(i => i.Original == "はい");
            var noItem = bundle.Items.First(i => i.Original == "いいえ");
            var safeBtn = bundle.Items.First(i => i.Original == "攻撃する");
            var safePrint = bundle.Items.First(i => i.Original == "こんにちは");

            Assert.Equal(TextStage.Ignored, yesItem.Stage);
            Assert.Equal(TextStage.Ignored, noItem.Stage);
            Assert.Equal(TextStage.Pending, safeBtn.Stage);
            Assert.Equal(TextStage.Pending, safePrint.Stage);
            Assert.NotNull(bundle.Diagnostics);
            Assert.True(bundle.Diagnostics!.LogicKeyLockedCount >= 2);
        }
        finally
        {
            if (Directory.Exists(gameDir)) Directory.Delete(gameDir, recursive: true);
        }
    }
}
