using Xunit;
using System.Text.Json;
using System.Text.Json.Nodes;
using EraLoc.Core.Models;
using EraLoc.Emuera;
using EraLoc.Host;
using EraLoc.Host.Translation;
using EraLoc.Store;
using MinorShift.Emuera.Headless;

namespace EraLoc.Tests;

[Collection("EmueraEngine")]
public sealed class AgentNativeDiagnosticsTests
{
    [Fact]
    public void SourceWriteBack_PreservesCstrCsv_WithDefaultAlignmentCompensation()
    {
        string root = CreateTempDir("eraloc_wb_src_");
        string outDir = CreateTempDir("eraloc_wb_out_");
        string dbPath = Path.Combine(root, "eraloc.db");

        try
        {
            Directory.CreateDirectory(Path.Combine(root, "CSV"));
            Directory.CreateDirectory(Path.Combine(root, "ERB"));

            File.WriteAllText(Path.Combine(root, "CSV", "GameBase.csv"), "コード,1\nタイトル,テストゲーム\n");
            File.WriteAllText(Path.Combine(root, "CSV", "CSTR.csv"), "50,現在位置\n");
            File.WriteAllText(Path.Combine(root, "ERB", "MAIN.ERB"), """
                @SYSTEM_TITLE
                PRINTL 強化する    
                PRINTFORML %CSTR:0:現在位置%
                WAIT
                QUIT
                """);

            var bundle = new AstExtractor().ExtractFromGame(root);
            using var store = new SqliteStore(dbPath);
            store.SaveExtraction(bundle);

            var commits = new List<AgentCommitItem>();
            foreach (var entry in bundle.Items.GroupBy(i => i.TextHash).Select(g => g.First()))
            {
                string tr = entry.Original switch
                {
                    "テストゲーム" => "测试游戏",
                    "現在位置" => "当前位置",
                    "強化する    " => "强化    ",
                    "%CSTR:0:現在位置%" => "%CSTR:0:現在位置%",
                    _ => entry.Original
                };
                commits.Add(new AgentCommitItem(entry.TextHash, tr));
            }

            var commitReport = store.CommitTranslations(commits, strict: true);
            Assert.Equal(0, commitReport.RejectedCount);

            var defaultOpts = new WriteBackOptions();
            Assert.True(defaultOpts.CompensateAlignmentPadding);

            var wbReport = new SourceWriteBack().ApplyToDirectory(
                root,
                outDir,
                store.GetWriteBackOccurrences(),
                defaultOpts);

            Assert.Equal(0, wbReport.SkippedOccurrences);
            Assert.Empty(Directory.EnumerateFiles(Path.Combine(outDir, "CSV"), "*.als", SearchOption.AllDirectories));

            // CSTR.csv is translated and ERB CSTR:0:現在位置 is lowered to CSTR:0:50
            Assert.Contains("50,当前位置", File.ReadAllText(Path.Combine(outDir, "CSV", "CSTR.csv")));
            // No silent trailing-space compensation added to "强化"
            string mainErb = File.ReadAllText(Path.Combine(outDir, "ERB", "MAIN.ERB"));
            Assert.Contains("PRINTL 强化    ", mainErb);
            Assert.Contains("%CSTR:0:50%", mainErb);

            var verifyReport = new EmueraVerifier().Verify(outDir);
            Assert.True(verifyReport.Success);
            Assert.Equal(0, verifyReport.Level2Count);
        }
        finally
        {
            CleanupDir(root);
            CleanupDir(outDir);
        }
    }

    [Fact]
    public void PrunedIrProtocol_EmitsAccurateWidthCsvGlossaryDataAndBlockTags()
    {
        var chunk = new AgentWorkChunk(
            ChunkId: "L1_test_chunk",
            FuncName: "SYSTEM_TITLE",
            RelFile: "ERB/MAIN.ERB",
            Tier: TranslationTier.L1_CoreSkeleton,
            BlockLabel: null,
            EstimatedTokens: 200,
            Items:
            [
                new AgentWorkItem("h1", "現在位置", [], "CSTR:50", "CSV", "CSV/CSTR.csv", "CSV"),
                new AgentWorkItem("h2", "博麗霊夢", [], "CHARA:1:NAME", "CSV", "CSV/Chara001.csv", "CSV"),
                new AgentWorkItem("h3", "%TRAINNAME:0%を実行", [], null, "PRINTFORML", "ERB/MAIN.ERB", "SYSTEM_TITLE"),
                new AgentWorkItem("h4", "ページ {HELPPAGE / MAX + 1}", [], null, "PRINTFORML", "ERB/MAIN.ERB", "SYSTEM_TITLE"),
                new AgentWorkItem("h5", "名前：%NAME, 12, LEFT%", [], null, "PRINTFORML", "ERB/MAIN.ERB", "SYSTEM_TITLE"),
                new AgentWorkItem("h6", "コマンド", [], null, "PRINTC", "ERB/MAIN.ERB", "SYSTEM_TITLE"),
                new AgentWorkItem("h7", "ランダム台詞", [], null, "DATAFORM", "ERB/MAIN.ERB", "SYSTEM_TITLE", "PRINTDATA")
            ],
            GlossaryHints: []);

        var compiled = new PrunedIrProtocol().BuildIrFromChunk(chunk);
        string ir = compiled.IrPrompt;

        Assert.Contains("[CSTR:50][GLOSSARY_ONLY] 現在位置", ir);
        Assert.Contains("[CHARA:1:NAME] 博麗霊夢", ir);
        Assert.DoesNotContain("[CHARA:1:NAME][GLOSSARY_ONLY]", ir);
        Assert.DoesNotContain("[WIDTH:0]", ir);
        Assert.DoesNotContain("[WIDTH:1]", ir);
        Assert.Contains("[WIDTH:12] 名前：%NAME, 12, LEFT%", ir);
        Assert.Contains("[ALIGN_C:MAX28] コマンド", ir);
        Assert.Contains("# PRINTDATA", ir);
        Assert.Contains("[DATA] ランダム台詞", ir);
    }

    [Fact]
    public void McpServer_DiagnosticTools_ReadSourceScanUnextractedDiagnosticsAndNextTierHint()
    {
        string root = CreateTempDir("eraloc_diag_src_");
        string dbPath = Path.Combine(root, "eraloc.db");

        try
        {
            Directory.CreateDirectory(Path.Combine(root, "CSV"));
            Directory.CreateDirectory(Path.Combine(root, "ERB"));

            File.WriteAllText(Path.Combine(root, "CSV", "GameBase.csv"), "コード,1\nタイトル,テスト\n");
            File.WriteAllText(Path.Combine(root, "ERB", "MAIN.ERB"), """
                @SYSTEM_TITLE
                ; 日本語コメント
                PRINTL タイトル表示
                CALL UNDEFINED_HELPER("引数テキスト")
                RESULTS = 変数代入テキスト
                SIF LOCALS == "無し"
                    PRINTL 無し
                WAIT
                QUIT
                """);

            var server = new McpServer(dbPath);

            // 1. init
            var initResp = CallTool(server, 1, "eraloc_init", new { gameDir = root, dbPath });
            Assert.True(initResp["ok"]!.GetValue<bool>());

            // 2. next_ir on L3 (empty) should return nextAvailableTier & pendingByTier
            var nextL3 = CallTool(server, 2, "eraloc_next_ir", new { dbPath, tier = "L3_BulkContentAndKojo", csvFirst = false });
            Assert.True(nextL3["ok"]!.GetValue<bool>());
            Assert.Null(nextL3["payload"]?.AsObject());
            Assert.Equal("L1_CoreSkeleton", nextL3["nextAvailableTier"]!.GetValue<string>());
            Assert.True(nextL3["pendingByTier"]!["L1_CoreSkeleton"]!.GetValue<int>() > 0);

            // 3. eraloc_read_source around line 4
            var readResp = CallTool(server, 3, "eraloc_read_source", new
            {
                gameDir = root,
                relFile = "ERB/MAIN.ERB",
                aroundLine = 4,
                contextLines = 1
            });
            Assert.True(readResp["ok"]!.GetValue<bool>());
            var lines = readResp["report"]!["Lines"]!.AsArray();
            Assert.Equal(3, lines.Count);
            Assert.Equal(3, lines[0]!["LineNo"]!.GetValue<int>());
            Assert.Contains("CALL UNDEFINED_HELPER", lines[1]!["Text"]!.GetValue<string>());

            // 4. eraloc_read_source rejects path traversal
            string errJson = server.ProcessLine(JsonSerializer.Serialize(new
            {
                jsonrpc = "2.0",
                id = 4,
                method = "tools/call",
                @params = new { name = "eraloc_read_source", arguments = new { gameDir = root, relFile = "../outside.erb" } }
            }))!;
            var errNode = JsonNode.Parse(errJson)!;
            Assert.True(errNode["result"]!["isError"]!.GetValue<bool>());

            // 5. eraloc_scan_unextracted detects CALL_ARG and VAR_ASSIGN while skipping pure comments & extracted lines
            var scanResp = CallTool(server, 5, "eraloc_scan_unextracted", new { gameDir = root, dbPath });
            Assert.True(scanResp["ok"]!.GetValue<bool>());
            var scanReport = scanResp["report"]!;
            Assert.Equal(1, scanReport["CommentOnlyJapaneseLines"]!.GetValue<int>());
            Assert.True(scanReport["CategoryCounts"]!["CALL_ARG"]!.GetValue<int>() >= 1);
            Assert.True(scanReport["CategoryCounts"]!["VAR_ASSIGN"]!.GetValue<int>() >= 1);
            var scanItems = scanReport["Items"]!.AsArray();
            Assert.DoesNotContain(scanItems, it => it!["Text"]!.GetValue<string>().Contains("タイトル表示"));

            // 6. eraloc_diagnostics returns persisted extractionDiagnostics & Ignored items
            var diagResp = CallTool(server, 6, "eraloc_diagnostics", new { dbPath, includeIgnored = true, includeL0 = true });
            Assert.True(diagResp["ok"]!.GetValue<bool>());
            var diagReport = diagResp["report"]!;
            Assert.NotNull(diagReport["ExtractionDiagnostics"]);
            Assert.True(diagReport["ExtractionDiagnostics"]!["LogicKeyLockedCount"]!.GetValue<int>() >= 1);
            Assert.True(diagReport["IgnoredTotalCount"]!.GetValue<int>() >= 1);
            var diagItems = diagReport["Items"]!.AsArray();
            Assert.Contains(diagItems, it => it!["Original"]!.GetValue<string>() == "無し");
        }
        finally
        {
            CleanupDir(root);
        }
    }

    [Fact]
    public void HeadlessBatchRunner_StripsHtmlTagsBeforeWidthCheck_AndIncludesOutputPreview()
    {
        string root = CreateTempDir("eraloc_batch_html_");
        try
        {
            Directory.CreateDirectory(Path.Combine(root, "CSV"));
            Directory.CreateDirectory(Path.Combine(root, "ERB"));

            File.WriteAllText(Path.Combine(root, "CSV", "GameBase.csv"), "コード,1\nタイトル,Test\n");
            File.WriteAllText(Path.Combine(root, "ERB", "MAIN.ERB"), """
                @SYSTEM_TITLE
                HTML_PRINT "<p align='center'><button value='0' title='Start'>[Start Game]</button></p>"
                PRINTL テスト出力
                QUIT
                """);

            using var session = new HeadlessRuntimeSession();
            session.Initialize(root);
            var report = session.RunBatch(new BatchRunRequest(
                Cases: [new BatchTestCase("c1", "SYSTEM_TITLE")],
                MaxLineWidthChars: 20,
                IncludeOutputPreview: true));

            Assert.Equal(1, report.PassedCases);
            Assert.Equal(0, report.FailedCases);
            Assert.NotNull(report.CaseOutputs);
            Assert.Single(report.CaseOutputs!);
            Assert.Equal(1, report.CaseOutputs![0].ResidualJapaneseCount);
            Assert.Contains(report.CaseOutputs[0].OutputLines, l => l.Contains("テスト出力"));
        }
        finally
        {
            CleanupDir(root);
        }
    }

    [Fact]
    public void McpServer_SetCallRules_AllowsSpecifiedArgsAndBlocksReviewedFunctions()
    {
        string root = CreateTempDir("eraloc_callrules_");
        string dbPath = Path.Combine(root, "eraloc.db");

        try
        {
            Directory.CreateDirectory(Path.Combine(root, "CSV"));
            Directory.CreateDirectory(Path.Combine(root, "ERB"));

            File.WriteAllText(Path.Combine(root, "CSV", "GameBase.csv"), "コード,1\nタイトル,テスト\n");
            File.WriteAllText(Path.Combine(root, "ERB", "MAIN.ERB"), """
                @SYSTEM_TITLE
                CALL ASK_MULTI("はい", "いいえ")
                CALL COLOR_PRINT("左", "赤い文字", "0xFF0000", "青い文字", "0x0000FF")
                CALL UNRESOLVED_UI("未解析UI", "内部オプション")
                CALL FUCK("対象", "内部処理文字列")
                WAIT
                QUIT

                @ASK_MULTI(ARGS:0, ARGS:1)
                #DIMS ARGS, 2
                IF ARGS:0 != ""
                    PRINTBUTTON ARGS:0, 0
                ENDIF
                IF ARGS:1 != ""
                    PRINTBUTTON ARGS:1, 1
                ENDIF
                RETURN 0

                @COLOR_PRINT(OPT = "", TXT0 = "", COL0 = "", TXT1 = "", COL1 = "")
                #DIMS OPT
                #DIMS TXT0
                #DIMS COL0
                #DIMS TXT1
                #DIMS COL1
                PRINTFORML %TXT0% %TXT1%
                RETURN 0

                @FUCK(TARGET_ARG, LOGIC_STR)
                #DIMS TARGET_ARG
                #DIMS LOGIC_STR
                LOCALS = %LOGIC_STR%
                RETURN 0
                """);

            var server = new McpServer(dbPath);

            // Initial extraction: AST-native engine extracts ASK_MULTI & COLOR_PRINT automatically; UNRESOLVED_UI & FUCK await rules
            var init1 = CallTool(server, 1, "eraloc_init", new { gameDir = root, dbPath });
            Assert.True(init1["ok"]!.GetValue<bool>());

            var qAskBefore = CallTool(server, 2, "eraloc_query_texts", new { dbPath, search = "はい" });
            Assert.Equal(1, qAskBefore["totalMatched"]!.GetValue<int>());
            var qColorBefore = CallTool(server, 20, "eraloc_query_texts", new { dbPath, search = "赤い文字" });
            Assert.Equal(1, qColorBefore["totalMatched"]!.GetValue<int>());
            var qUnresBefore = CallTool(server, 21, "eraloc_query_texts", new { dbPath, search = "未解析UI" });
            Assert.Equal(0, qUnresBefore["totalMatched"]!.GetValue<int>());

            // Agent inspects definitions via eraloc_read_source and configures CALL rules
            var setResp = CallTool(server, 3, "eraloc_set_call_rules", new
            {
                dbPath,
                gameDir = root,
                rules = new object[]
                {
                    new { funcName = "UNRESOLVED_UI", mode = "Allow", argIndices = new[] { 0 }, note = "Arg 0 is UI text; arg 1 is option" },
                    new { funcName = "COLOR_PRINT", mode = "Allow", argIndices = new[] { 1, 3 }, note = "Odd args are colored display text; arg 0 is alignment option" },
                    new { funcName = "FUCK", mode = "Block", note = "Internal logic parameters" }
                }
            });

            Assert.True(setResp["ok"]!.GetValue<bool>());
            Assert.True(setResp["reextracted"]!.GetValue<bool>());
            Assert.Equal(3, setResp["rules"]!.AsArray().Count);

            // ASK_MULTI args extracted
            var qUnres = CallTool(server, 4, "eraloc_query_texts", new { dbPath, search = "未解析UI" });
            Assert.Equal(1, qUnres["totalMatched"]!.GetValue<int>());
            var qUnresOpt = CallTool(server, 40, "eraloc_query_texts", new { dbPath, search = "内部オプション" });
            Assert.Equal(0, qUnresOpt["totalMatched"]!.GetValue<int>());

            // COLOR_PRINT odd args extracted, arg 0 ("左") NOT extracted
            var qColorText = CallTool(server, 5, "eraloc_query_texts", new { dbPath, search = "赤い文字" });
            Assert.Equal(1, qColorText["totalMatched"]!.GetValue<int>());
            var qColorOpt = CallTool(server, 6, "eraloc_query_texts", new { dbPath, search = "左" });
            Assert.Equal(0, qColorOpt["totalMatched"]!.GetValue<int>());

            // FUCK blocked and absent from TopUnresolvedCalls
            var qFuck = CallTool(server, 7, "eraloc_query_texts", new { dbPath, search = "内部処理文字列" });
            Assert.Equal(0, qFuck["totalMatched"]!.GetValue<int>());

            var diagResp = CallTool(server, 8, "eraloc_diagnostics", new { dbPath, includeIgnored = false });
            var diagReport = diagResp["report"]!;
            Assert.Equal(3, diagReport["ActiveCallRules"]!.AsArray().Count);
            var topUnresolved = diagReport["ExtractionDiagnostics"]!["TopUnresolvedCalls"]!.AsArray();
            Assert.DoesNotContain(topUnresolved, u => string.Equals(u!["FuncName"]!.GetValue<string>(), "FUCK", StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            CleanupDir(root);
        }
    }

    private static JsonNode CallTool(McpServer server, int id, string name, object arguments)
    {
        string req = JsonSerializer.Serialize(new
        {
            jsonrpc = "2.0",
            id,
            method = "tools/call",
            @params = new { name, arguments }
        });
        var resp = JsonNode.Parse(server.ProcessLine(req)!)!;
        Assert.False(resp["result"]!["isError"]!.GetValue<bool>());
        return JsonNode.Parse(resp["result"]!["content"]![0]!["text"]!.GetValue<string>())!;
    }


    [Fact]
    public void AstNativeEngine_Extracts_TitleLabels_ColorPrint_AskMulti31_And_FoldedPrintButton()
    {
        string root = CreateTempDir("eraloc_ast_native_");
        try
        {
            Directory.CreateDirectory(Path.Combine(root, "CSV"));
            Directory.CreateDirectory(Path.Combine(root, "ERB"));
            File.WriteAllText(Path.Combine(root, "CSV", "GameBase.csv"), "コード,1\nタイトル,テスト\n");
            File.WriteAllText(Path.Combine(root, "ERB", "MAIN.ERB"), """
                @SYSTEM_TITLE
                PRINTBUTTON " " * 23 + "20XX年　『人理継続保障機関』カルデア" + " " * 23 , "0"
                CALL TITLE_LABEL_START("ようこそ、eraFGO Kplusへ")
                CALL TITLE_CATEGORY_GENERAL("友好設定について")
                CALL COLOR_PRINT("L", "カラー出力テキスト", 0xFF0000)
                CALL ASK_MULTI("選択肢1", "選択肢2", "選択肢3", "選択肢4", "選択肢5", "選択肢6", "選択肢7", "選択肢8", "選択肢9", "選択肢10")
                WAIT
                QUIT

                @TITLE_LABEL_START(ARGS:0, ARG:1, ARGS:2, ARGS:3)
                ;ここに画像のパターン
                IF ARGS:2 == "桜"
                    PRINTL 桜
                ENDIF
                IF ARG:1
                    PRINTFORM %ARGS:0%
                ELSE
                    PRINTFORM %ARGS:0%
                    IF ARGS:3 != ""
                        PRINTFORML  %ARGS:3%
                    ENDIF
                ENDIF
                RETURN 0

                @TITLE_CATEGORY_GENERAL(ARGS:0, ARG:1)
                LOCALS:0 = ◇%ARGS:0%◇
                PRINTFORM %LOCALS:0, ARG:1, LEFT%
                RETURN 0

                @COLOR_PRINT(オプション = "", テキスト:0, カラー:0, テキスト:1, カラー:1)
                #DIMS DYNAMIC テキスト, 10
                #DIM DYNAMIC カラー, 10
                #DIMS DYNAMIC オプション
                FOR LOCAL, 0, VARSIZE("テキスト")
                    SIF テキスト:LOCAL == ""
                        BREAK
                    PRINTFORM %テキスト:LOCAL%
                NEXT
                RETURN

                @ASK_MULTI(ARGS:0, ARGS:1, ARGS:2, ARGS:3, ARGS:4, ARGS:5, ARGS:6, ARGS:7, ARGS:8, ARGS:9, ARGS:10)
                FOR LOCAL:0, 0, 11
                    PRINTBUTTON @"{LOCAL:0, 2, RIGHT}[%ARGS:(LOCAL:0)%]", LOCAL:0
                NEXT
                RETURN
                """);

            var bundle = new AstExtractor().ExtractFromGame(root);
            var originals = bundle.Items.Select(i => i.Original).ToHashSet(StringComparer.Ordinal);
            Assert.Contains("20XX年　『人理継続保障機関』カルデア", originals);
            Assert.Contains("ようこそ、eraFGO Kplusへ", originals);
            Assert.Contains("友好設定について", originals);
            Assert.Contains("カラー出力テキスト", originals);
            Assert.Contains("選択肢1", originals);
            Assert.Contains("選択肢9", originals);
            Assert.Contains("選択肢10", originals);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void RuntimeProbe_DetectsResidualJapanese_And_ScanUnextracted_SkipsPreprocessorDisabledBlocks()
    {
        string root = CreateTempDir("eraloc_probe_skip_");
        string dbPath = Path.Combine(root, "eraloc.db");
        try
        {
            Directory.CreateDirectory(Path.Combine(root, "CSV"));
            Directory.CreateDirectory(Path.Combine(root, "ERB"));
            File.WriteAllText(Path.Combine(root, "CSV", "GameBase.csv"), "コード,1\nタイトル,テスト\n");
            File.WriteAllText(Path.Combine(root, "ERB", "MAIN.ERB"), """
                @SYSTEM_TITLE
                CALLFORM DYNAMIC_%"SHOW"%_LINE
                WAIT
                QUIT

                @DYNAMIC_SHOW_LINE
                PRINTL 未翻訳の動的テキスト
                RETURN

                [SKIPSTART]
                @DISABLED_BY_SKIP
                PRINTL スキップ内の日本語
                [SKIPEND]

                [IF_DEBUG]
                @DEBUG_ONLY_FUNC
                PRINTL デバッグ専用の日本語
                [ELSE]
                @NDEBUG_FALLBACK_FUNC
                LOCALS = 非デバッグ分岐の日本語
                [ENDIF]

                [IF SOME_MACRO]
                @MACRO_TRUE_FUNC
                LOCALS = マクロ真の日本語
                [ELSE]
                @MACRO_ELSE_FUNC
                LOCALS = マクロ偽分岐の日本語
                [ENDIF]
                """);

            HostWorkflows.Init(root, dbPath);
            var scan = HostWorkflows.ScanUnextracted(root, dbPath);
            Assert.DoesNotContain(scan.Items, i => i.Text.Contains("スキップ内の日本語"));
            Assert.DoesNotContain(scan.Items, i => i.Text.Contains("デバッグ専用の日本語"));
            Assert.Contains(scan.Items, i => i.Text.Contains("非デバッグ分岐の日本語"));
            Assert.Contains(scan.Items, i => i.Text.Contains("マクロ偽分岐の日本語"));

            var batch = HostWorkflows.RunBatch(
                gameDir: root,
                cases: [new BatchTestCase("c1", "SYSTEM_TITLE", UseTitleFlow: false)],
                includeOutputPreview: true,
                detectResidualJapanese: true);
            Assert.False(batch.Ok);
            var failure = Assert.Single(batch.Report.Failures);
            Assert.Contains(failure.Issues, i => i.Code == "RESIDUAL_JAPANESE" && i.LineText!.Contains("未翻訳の動的テキスト"));
            Assert.NotNull(batch.Report.CaseOutputs);
            Assert.Contains("未翻訳の動的テキスト", batch.Report.CaseOutputs[0].ResidualJapaneseLines!);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void AstBranchPruner_ThinsLongConditions_CollapsesDeepNesting_And_GroupsConcatTerminator()
    {
        string root = CreateTempDir("eraloc_prune_ast_");
        try
        {
            Directory.CreateDirectory(Path.Combine(root, "CSV"));
            Directory.CreateDirectory(Path.Combine(root, "ERB"));
            File.WriteAllText(Path.Combine(root, "CSV", "GameBase.csv"), "コード,1\nタイトル,テスト\n");
            File.WriteAllText(Path.Combine(root, "ERB", "MAIN.ERB"), """
                @SYSTEM_TITLE
                IF FLAG:1 == 1 && FLAG:2 == 2 && FLAG:3 == 3 && FLAG:4 == 4 && FLAG:5 == 5 && FLAG:6 == 6
                    IF CFLAG:0:10 == 1
                        IF CFLAG:0:11 == 1
                            IF CFLAG:0:12 == 1
                                PRINTFORM %CALLNAME:MASTER%は
                                PRINTFORML 深い分岐のテキスト
                                PRINTDATAL
                                    DATAFORM ランダムセリフＡ
                                    DATAFORM ランダムセリフＢ
                                ENDDATA
                            ENDIF
                        ENDIF
                    ENDIF
                ENDIF
                FOR LOCAL, 0, 3
                    PRINTL ループ内テキスト
                NEXT
                WAIT
                QUIT
                """);

            var bundle = new AstExtractor().ExtractFromGame(root);
            var deepItem = bundle.Items.First(i => i.Original == "深い分岐のテキスト");
            Assert.Equal(4, deepItem.BranchPath.Count);
            Assert.DoesNotContain("...", deepItem.BranchPath[0]);
            Assert.Contains("FLAG:6 == 6", deepItem.BranchPath[0]);
            Assert.Equal("IF CFLAG:0:12 == 1", deepItem.BranchPath[^1]);

            var dataItem = bundle.Items.First(i => i.Original == "ランダムセリフＡ");
            Assert.Equal("PRINTDATA", dataItem.BlockLabel);

            var loopItem = bundle.Items.First(i => i.Original == "ループ内テキスト");
            Assert.Contains(loopItem.BranchPath, b => b == "FOR LOCAL");

            var chunk = new AgentWorkChunk(
                ChunkId: "prune_test",
                FuncName: "SYSTEM_TITLE",
                RelFile: "ERB/MAIN.ERB",
                Tier: TranslationTier.L1_CoreSkeleton,
                BlockLabel: null,
                EstimatedTokens: 200,
                Items: bundle.Items.Select(it => new AgentWorkItem(
                    it.TextHash, it.Original, it.BranchPath, it.CsvField, it.CommandKind, it.RelFile, it.FuncName, it.BlockLabel)).ToList(),
                GlossaryHints: []);

            string ir = new PrunedIrProtocol().BuildIrFromChunk(chunk).IrPrompt;
            Assert.Contains("[CONCAT_GROUP]", ir);
            Assert.Contains("深い分岐のテキスト", ir);
            Assert.Contains("[/CONCAT_GROUP]", ir);
            Assert.Contains("# PRINTDATA", ir);
            Assert.Contains("# FOR LOCAL", ir);
            Assert.Contains("# NEXT", ir);
        }
        finally
        {
            CleanupDir(root);
        }
    }


    [Fact]
    public void AstSkeletonExport_PreservesIntermediateElseIfHeaders_Spaces_AndErhFallback()
    {
        string root = CreateTempDir("eraloc_ast_skel_");
        string dbPath = Path.Combine(root, "test.db");
        string gameDir = Path.Combine(root, "game");
        string outDir = Path.Combine(root, "ast_out");
        try
        {
            Directory.CreateDirectory(Path.Combine(gameDir, "CSV"));
            Directory.CreateDirectory(Path.Combine(gameDir, "ERB"));
            File.WriteAllText(Path.Combine(gameDir, "CSV", "GameBase.csv"), "コード,1\nタイトル,テスト\n");
            File.WriteAllText(Path.Combine(gameDir, "ERB", "HEADER.ERH"), "#DIMS CONST TAG_LIST = \"既定タグ\"\n");
            File.WriteAllText(Path.Combine(gameDir, "ERB", "MAIN.ERB"), """
                @SYSTEM_TITLE
                IF FLAG:0 <= -750
                    PRINTFORML 超受け身
                ELSEIF FLAG:0 <= -450
                    PRINTFORML 123
                ELSEIF FLAG:0 <= -150
                    PRINTFORM  概念礼装: 
                ELSE
                    PRINTFORML 超積極的
                ENDIF
                WAIT
                QUIT
                """);

            var bundle = new AstExtractor().ExtractFromGame(gameDir);
            using (var store = new SqliteStore(dbPath))
            {
                store.SaveExtraction(bundle);
            }
            int expExit = Program.Main(["export-pending", "--db", dbPath, "--out", outDir, "--tier", "L1_CoreSkeleton", "--erb-only", "--game", gameDir, "--clean"]);
            Assert.Equal(0, expExit);

            string astMain = File.ReadAllText(Path.Combine(outDir, "ERB", "MAIN.ERB.ast.txt"));
            Assert.Contains("ELSEIF FLAG:0 <= -450", astMain);
            Assert.Contains("\" 概念礼装: \"", astMain);

            string astErh = Path.Combine(outDir, "ERB", "HEADER.ERH.ast.txt");
            Assert.True(File.Exists(astErh));
            Assert.Contains("既定タグ", File.ReadAllText(astErh));
        }
        finally
        {
            CleanupDir(root);
        }
    }

    [Fact]
    public void EncodeShortId_IsUnique_Unambiguous_Scrambled_AndExpandsCleanly()
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        char[] forbidden = ['0', '1', 'I', 'L', 'O'];
        for (int i = 0; i < 2000; i++)
        {
            string id = AstSkeletonBuilder.EncodeShortId(i);
            Assert.True(seen.Add(id), $"Collision at index {i}: {id}");
            Assert.DoesNotContain(id, c => forbidden.Contains(c));
            Assert.Equal(i < 961 ? 2 : 3, id.Length);
        }
        // Verify first few IDs are not sequential
        Assert.NotEqual(AstSkeletonBuilder.EncodeShortId(0)[0], AstSkeletonBuilder.EncodeShortId(1)[0]);
    }

    private static string CreateTempDir(string prefix)
    {
        string path = Path.Combine(Path.GetTempPath(), prefix + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(path);
        return path;
    }

    private static void CleanupDir(string path)
    {
        if (Directory.Exists(path))
            Directory.Delete(path, recursive: true);
    }
}
