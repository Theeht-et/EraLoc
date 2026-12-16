using System.Text.Json;
using System.Text.Json.Nodes;
using EraLoc.Core.Models;
using EraLoc.Emuera;
using EraLoc.Host;
using EraLoc.Host.Translation;
using EraLoc.Store;
using Xunit;

namespace EraLoc.Tests;

[Collection("EmueraEngine")]
public sealed class EraTestEngineTests
{
    [Fact]
    public void StandardProfile_RunsLintIncrementalStaticRuntimeAndCoverage_WithoutChineseFalsePositive()
    {
        using var scope = new TestTempScope("eraloc_te_std_");
        string baseDir = scope.CreateSubDir("base");
        string outDir = scope.OutDir;
        string dbPath = scope.DbPath;

        Directory.CreateDirectory(Path.Combine(baseDir, "CSV"));
        Directory.CreateDirectory(Path.Combine(baseDir, "ERB"));
        File.WriteAllText(Path.Combine(baseDir, "CSV", "GameBase.csv"), "コード,1\nタイトル,TestGame\n");
        File.WriteAllText(Path.Combine(baseDir, "ERB", "MAIN.ERB"), """
            @SYSTEM_TITLE
            PRINTFORML [0] はじめから
            PRINTL テスト
            INPUT
            IF RESULT == 0
                CALL SUB_MENU
            ENDIF
            QUIT

            @SUB_MENU
            PRINTL サブメニュー
            RETURN
            """);

        var extract = new AstExtractor().ExtractFromGame(baseDir);
        using (var store = new SqliteStore(dbPath))
        {
            store.SaveExtraction(extract);
            var items = store.QueryTexts(limit: 50).Items;
            var commits = new List<AgentCommitItem>();
            foreach (var it in items)
            {
                string? tr = it.Original switch
                {
                    "[0] はじめから" => "[0] 从头开始",
                    "テスト" => "测试完成",
                    "サブメニュー" => "子菜单",
                    _ => null
                };
                if (tr is not null)
                    commits.Add(new AgentCommitItem(it.TextHash, tr, TextStage.Translated));
            }
            store.CommitTranslations(commits);
        }

        var apply = ApplyWorkflow.Execute(baseDir, outDir, dbPath);
        Assert.True(apply.Ok);

        var report = EraTestEngine.Run(
            gameDir: outDir,
            baselineDir: baseDir,
            dbPath: dbPath,
            profile: EraTestProfile.Standard,
            includePreview: true);

        Assert.True(report.Ok, string.Join("; ", report.Issues.Select(i => $"{i.Stage}:{i.Severity}:{i.Code}:{i.Message}")));
        Assert.Equal("standard", report.Profile);
        Assert.Equal(0, report.ErrorCount);
        Assert.Equal(0, report.WarningCount);
        Assert.NotNull(report.Coverage);
        Assert.Equal(100.0, report.Coverage!.TranslatedCoveragePercent);
        Assert.Contains(report.OutputPreview!, l => l.Contains("从头开始"));
    }

    [Fact]
    public void FastProfile_DetectsMalformedHtmlPrint()
    {
        using var scope = new TestTempScope("eraloc_te_html_");
        string gameDir = scope.Root;

        Directory.CreateDirectory(Path.Combine(gameDir, "CSV"));
        Directory.CreateDirectory(Path.Combine(gameDir, "ERB"));
        File.WriteAllText(Path.Combine(gameDir, "CSV", "GameBase.csv"), "コード,1\nタイトル,TestGame\n");
        File.WriteAllText(Path.Combine(gameDir, "ERB", "MAIN.ERB"), """
            @SYSTEM_TITLE
            HTML_PRINT "<p align='center'><unknown_tag>abc</p>"
            QUIT
            """);

        var report = EraTestEngine.Run(
            gameDir: gameDir,
            profile: EraTestProfile.Fast);

        Assert.False(report.Ok);
        Assert.Contains(report.Issues, i => i.Stage == "runtime" && i.Message.Contains("HTML_PRINT_ERROR"));
    }

    [Fact]
    public void FullProfile_And_McpServer_EralocTest_DetectsUnextractedJapaneseAndIncrementalStaticDiff()
    {
        using var scope = new TestTempScope("eraloc_te_full_");
        string baseDir = scope.CreateSubDir("base");
        string outDir = scope.OutDir;
        string dbPath = scope.DbPath;

        Directory.CreateDirectory(Path.Combine(baseDir, "CSV"));
        Directory.CreateDirectory(Path.Combine(baseDir, "ERB"));
        File.WriteAllText(Path.Combine(baseDir, "CSV", "GameBase.csv"), "コード,1\nタイトル,TestGame\n");
        File.WriteAllText(Path.Combine(baseDir, "ERB", "MAIN.ERB"), """
            @SYSTEM_TITLE
            PRINTL こんにちは
            QUIT
            """);

        var extract = new AstExtractor().ExtractFromGame(baseDir);
        using (var store = new SqliteStore(dbPath))
        {
            store.SaveExtraction(extract);
            var item = Assert.Single(store.QueryTexts(limit: 10).Items, i => i.Original == "こんにちは");
            store.CommitTranslations([new AgentCommitItem(item.TextHash, "你好", TextStage.Translated)]);
        }

        var apply = ApplyWorkflow.Execute(baseDir, outDir, dbPath);
        Assert.True(apply.Ok);

        // 注入一条未提取的日文硬编码文本，验证 full 档位的 unextracted 扫描
        File.AppendAllText(Path.Combine(outDir, "ERB", "MAIN.ERB"), "\n@EXTRA_UNEXTRACTED\nRESULTS = 未抽出のテキスト\nRETURN\n");

        var server = new McpServer(dbPath);
        string req = JsonSerializer.Serialize(new
        {
            jsonrpc = "2.0",
            id = 201,
            method = "tools/call",
            @params = new
            {
                name = "eraloc_test",
                arguments = new
                {
                    gameDir = outDir,
                    baselineDir = baseDir,
                    dbPath,
                    profile = "full",
                    includePreview = true
                }
            }
        });

        var resp = JsonNode.Parse(server.ProcessLine(req)!)!;
        Assert.False(resp["result"]!["isError"]!.GetValue<bool>());
        var payload = JsonNode.Parse(resp["result"]!["content"]![0]!["text"]!.GetValue<string>())!;
        Assert.True(payload["ok"]!.GetValue<bool>());
        Assert.Equal("full", payload["profile"]!.GetValue<string>());
        var stages = payload["stages"]!.AsArray();
        Assert.Contains(stages, st => st!["stage"]!.GetValue<string>() == "static" && st["status"]!.GetValue<string>() == "passed");
        Assert.Contains(stages, st => st!["stage"]!.GetValue<string>() == "unextracted" && st["issueCount"]!.GetValue<int>() >= 1);
        var issues = payload["issues"]!.AsArray();
        Assert.Contains(issues, i => i!["stage"]!.GetValue<string>() == "unextracted" && i["code"]!.GetValue<string>() == "UNEXTRACTED_JAPANESE");
    }

    [Fact]
    public void StandardProfile_ReportsWarningStatus_NotFailed_WhenOnlyNewLevel2StaticWarningOccurs()
    {
        using var scope = new TestTempScope("eraloc_te_l2warn_");
        string baseDir = scope.CreateSubDir("base");
        string outDir = scope.OutDir;
        string dbPath = scope.DbPath;

        Directory.CreateDirectory(Path.Combine(baseDir, "CSV"));
        Directory.CreateDirectory(Path.Combine(baseDir, "ERB"));
        File.WriteAllText(Path.Combine(baseDir, "CSV", "GameBase.csv"), "コード,1\nタイトル,TestGame\n");
        File.WriteAllText(Path.Combine(baseDir, "ERB", "MAIN.ERB"), """
            @SYSTEM_TITLE
            PRINTL こんにちは
            QUIT
            """);

        var extract = new AstExtractor().ExtractFromGame(baseDir);
        using (var store = new SqliteStore(dbPath))
        {
            store.SaveExtraction(extract);
            var item = Assert.Single(store.QueryTexts(limit: 10).Items, i => i.Original == "こんにちは");
            store.CommitTranslations([new AgentCommitItem(item.TextHash, "你好", TextStage.Translated)]);
        }

        var apply = ApplyWorkflow.Execute(baseDir, outDir, dbPath);
        Assert.True(apply.Ok);

        // 注入一个仅产生 Level 2 警告的未知预处理命令
        File.AppendAllText(Path.Combine(outDir, "ERB", "MAIN.ERB"), "\n@EXTRA_WARN\nIF FLAG:0 == 1\n    PRINTL 测试\n");

        var report = EraTestEngine.Run(
            gameDir: outDir,
            baselineDir: baseDir,
            dbPath: dbPath,
            profile: EraTestProfile.Standard);

        Assert.True(report.Ok, string.Join("; ", report.Issues.Select(i => $"{i.Stage}:{i.Severity}:{i.Code}:{i.Message}")));
        Assert.Equal(0, report.ErrorCount);
        Assert.True(report.WarningCount >= 1);
        var staticStage = Assert.Single(report.Stages, s => s.Stage == "static");
        Assert.Equal("warning", staticStage.Status);
    }

    [Fact]
    public void StandardProfile_DowngradesRuntimeUnimplementedToWarning_WhenBaselineAlsoFails()
    {
        using var scope = new TestTempScope("eraloc_te_unimpl_");
        string baseDir = scope.CreateSubDir("base");
        string outDir = scope.CreateSubDir("out");

        foreach (string dir in new[] { baseDir, outDir })
        {
            Directory.CreateDirectory(Path.Combine(dir, "CSV"));
            Directory.CreateDirectory(Path.Combine(dir, "ERB"));
            File.WriteAllText(Path.Combine(dir, "CSV", "GameBase.csv"), "コード,1\nタイトル,TestGame\n");
            File.WriteAllText(Path.Combine(dir, "ERB", "MAIN.ERB"), """
                @SYSTEM_TITLE
                THROW 未実装の命令です
                QUIT
                """);
        }

        var report = EraTestEngine.Run(
            gameDir: outDir,
            baselineDir: baseDir,
            profile: EraTestProfile.Standard);

        Assert.True(report.Ok, string.Join("; ", report.Issues.Select(i => $"{i.Stage}:{i.Severity}:{i.Code}:{i.Message}")));
        Assert.Equal(0, report.ErrorCount);
        Assert.True(report.WarningCount >= 1);
        var rtStage = Assert.Single(report.Stages, s => s.Stage == "runtime");
        Assert.Equal("warning", rtStage.Status);
        Assert.Contains(report.Issues, i => i.Stage == "runtime" && i.Code == "RUNTIME_BASELINE_UNIMPLEMENTED" && i.Severity == "warning");
    }

    [Fact]
    public void StandardProfile_DowngradesAutoExploreUnimplementedToWarning_WhenBaselineHitsSameButtonPath()
    {
        using var scope = new TestTempScope("eraloc_te_explore_unimpl_");
        string baseDir = scope.CreateSubDir("base");
        string outDir = scope.CreateSubDir("out");

        foreach (string dir in new[] { baseDir, outDir })
        {
            Directory.CreateDirectory(Path.Combine(dir, "CSV"));
            Directory.CreateDirectory(Path.Combine(dir, "ERB"));
            File.WriteAllText(Path.Combine(dir, "CSV", "GameBase.csv"), "コード,1\nタイトル,TestGame\n");
            File.WriteAllText(Path.Combine(dir, "ERB", "MAIN.ERB"), """
                @SYSTEM_TITLE
                PRINTBUTTON "[1] Start", 1
                PRINTL
                INPUT
                IF RESULT == 1
                    THROW 未実装の命令です
                ENDIF
                QUIT
                """);
        }

        var report = EraTestEngine.Run(
            gameDir: outDir,
            baselineDir: baseDir,
            profile: EraTestProfile.Standard,
            autoExploreSteps: 1);

        Assert.True(report.Ok, string.Join("; ", report.Issues.Select(i => $"{i.Stage}:{i.Severity}:{i.Code}:{i.Message}")));
        Assert.Equal(0, report.ErrorCount);
        Assert.True(report.WarningCount >= 1);
        var rtStage = Assert.Single(report.Stages, s => s.Stage == "runtime");
        Assert.Equal("warning", rtStage.Status);
        Assert.Contains(report.Issues, i => i.Stage == "runtime" && i.Code == "RUNTIME_BASELINE_UNIMPLEMENTED" && i.Severity == "warning");
    }

    [Fact]
    public void InitPersistsBaselineDiagnostics_StandardUsesCachedBaselineAndPopulatesFailurePreview()
    {
        using var scope = new TestTempScope("eraloc_te_cached_");
        string baseDir = scope.CreateSubDir("base");
        string outDir = scope.OutDir;
        string dbPath = scope.DbPath;

        Directory.CreateDirectory(Path.Combine(baseDir, "CSV"));
        Directory.CreateDirectory(Path.Combine(baseDir, "ERB"));
        File.WriteAllText(Path.Combine(baseDir, "CSV", "GameBase.csv"), "コード,1\nタイトル,TestGame\n");
        File.WriteAllText(Path.Combine(baseDir, "ERB", "MAIN.ERB"), """
            @SYSTEM_TITLE
            PRINTL タイトル画面
            CALL SUB_FN
            QUIT

            @SUB_FN
            PRINTL サブ関数
            IF CHARANUM > 0
                THROW 未実装の拡張命令です
            ENDIF
            RETURN
            """);

        var initRes = HostWorkflows.Init(baseDir, dbPath);
        Assert.True(initRes.FunctionCount > 0);
        using (var store = new SqliteStore(dbPath))
        {
            Assert.True(store.HasPersistedBaselineDiagnostics());
            var items = store.QueryTexts(limit: 50).Items;
            var commits = new List<AgentCommitItem>();
            foreach (var it in items)
            {
                string? tr = it.Original switch
                {
                    "タイトル画面" => "标题画面",
                    "サブ関数" => "子函数",
                    _ => null
                };
                if (tr is not null)
                    commits.Add(new AgentCommitItem(it.TextHash, tr, TextStage.Translated));
            }
            store.CommitTranslations(commits);
        }

        var apply = ApplyWorkflow.Execute(baseDir, outDir, dbPath);
        Assert.True(apply.Ok);

        // Standard profile with includePreview: false; SUB_FN hits 未実装 only when AutoEnsureCharacter: true (CHARANUM > 0)
        var report = EraTestEngine.Run(
            gameDir: outDir,
            baselineDir: baseDir,
            dbPath: dbPath,
            profile: EraTestProfile.Standard,
            includePreview: false);

        Assert.True(report.Ok, string.Join("; ", report.Issues.Select(i => $"{i.Stage}:{i.Severity}:{i.Code}:{i.Message}")));
        var staticStage = Assert.Single(report.Stages, s => s.Stage == "static");
        Assert.Contains("cached baseline", staticStage.Summary);
        var rtStage = Assert.Single(report.Stages, s => s.Stage == "runtime");
        Assert.Equal("warning", rtStage.Status);
        Assert.Contains(report.Issues, i => i.Stage == "runtime" && i.Code == "RUNTIME_BASELINE_UNIMPLEMENTED");
        Assert.NotNull(report.OutputPreview);
    }

    [Fact]
    public void Run_Standard_FiltersBaselineSweepNoise_AndFlagsTranslationSuspects()
    {
        var root = Path.Combine(Path.GetTempPath(), $"eraloc_sweep_filter_{Guid.NewGuid():N}");
        var baseDir = Path.Combine(root, "base");
        var outDir = Path.Combine(root, "out");
        Directory.CreateDirectory(Path.Combine(baseDir, "CSV"));
        Directory.CreateDirectory(Path.Combine(baseDir, "ERB"));
        Directory.CreateDirectory(Path.Combine(outDir, "CSV"));
        Directory.CreateDirectory(Path.Combine(outDir, "ERB"));

        File.WriteAllText(Path.Combine(baseDir, "CSV", "GameBase.csv"), "コード,1\nバージョン,100\nタイトル,Test\n", new System.Text.UTF8Encoding(false));
        File.WriteAllText(Path.Combine(outDir, "CSV", "GameBase.csv"), "コード,1\nバージョン,100\nタイトル,Test\n", new System.Text.UTF8Encoding(false));

        string baseErb = string.Join("\n",
            "@SYSTEM_TITLE",
            "PRINTL [0] Start",
            "INPUT",
            "BEGIN SHOP",
            "",
            "@SHOW_SHOP",
            "PRINTL Shop",
            "RETURN",
            "",
            "@SWEEP_NOISE_FN",
            "PRINTFORML %CALLNAME:(-1)%",
            "RETURN",
            "",
            "@SWEEP_SUSPECT_FN",
            "PRINTL 正常",
            "RETURN",
            "");

        string outErb = string.Join("\n",
            "@SYSTEM_TITLE",
            "PRINTL [0] Start",
            "INPUT",
            "BEGIN SHOP",
            "",
            "@SHOW_SHOP",
            "PRINTL Shop",
            "RETURN",
            "",
            "@SWEEP_NOISE_FN",
            "PRINTFORML %CALLNAME:(-1)%",
            "RETURN",
            "",
            "@SWEEP_SUSPECT_FN",
            "LOCALS = MISSING_TRANSLATED_FN",
            "CALLFORM %LOCALS%",
            "RETURN",
            "");

        File.WriteAllText(Path.Combine(baseDir, "ERB", "MAIN.ERB"), baseErb, new System.Text.UTF8Encoding(true));
        File.WriteAllText(Path.Combine(outDir, "ERB", "MAIN.ERB"), outErb, new System.Text.UTF8Encoding(true));

        try
        {
            var report = EraTestEngine.Run(
                gameDir: outDir,
                baselineDir: baseDir,
                profile: EraTestProfile.Standard);

            Assert.DoesNotContain(report.Issues, i => i.Function == "@SWEEP_NOISE_FN");
            var suspect = Assert.Single(report.Issues, i => i.Code == "BASE_SWEEP_TRANSLATION_SUSPECT");
            Assert.Equal("@SWEEP_SUSPECT_FN", suspect.Function);
            var rtStage = Assert.Single(report.Stages, s => s.Stage == "runtime");
            Assert.Contains("baseline-filtered", rtStage.Summary);
        }
        finally
        {
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void Run_Standard_BaseSweep_AutoPopulatesCharactersAndTrainerTargets()
    {
        using var scope = new TestTempScope("eraloc_sweep_chars_");
        string gameDir = scope.Root;
        Directory.CreateDirectory(Path.Combine(gameDir, "CSV"));
        Directory.CreateDirectory(Path.Combine(gameDir, "ERB"));
        File.WriteAllText(Path.Combine(gameDir, "CSV", "GameBase.csv"), "コード,1\nバージョン,100\nタイトル,Test\n", new System.Text.UTF8Encoding(false));
        File.WriteAllText(Path.Combine(gameDir, "CSV", "Chara0.csv"), "番号,0\n名前,Master\n呼び名,Master\n", new System.Text.UTF8Encoding(false));
        File.WriteAllText(Path.Combine(gameDir, "CSV", "Chara1.csv"), "番号,1\n名前,Target\n呼び名,Target\n", new System.Text.UTF8Encoding(false));
        File.WriteAllText(Path.Combine(gameDir, "ERB", "MAIN.ERB"), string.Join("\n",
            "@SYSTEM_TITLE",
            "PRINTL [0] Start",
            "INPUT",
            "BEGIN SHOP",
            "",
            "@SHOW_SHOP",
            "PRINTL Shop",
            "RETURN",
            "",
            "@SWEEP_USES_CHARAS",
            "PRINTFORML %CALLNAME:MASTER% %CALLNAME:TARGET% %CALLNAME:ASSI% %CALLNAME:PLAYER%",
            "RETURN",
            ""), new System.Text.UTF8Encoding(true));

        var report = EraTestEngine.Run(gameDir: gameDir, profile: EraTestProfile.Standard);

        Assert.True(report.Ok, string.Join("; ", report.Issues.Select(i => $"{i.Code}:{i.Message}")));
        Assert.DoesNotContain(report.Issues, i => i.Function == "@SWEEP_USES_CHARAS");
    }

    [Fact]
    public void ParseShardSpec_ValidatesFormat_AndMcpAcceptsShard()
    {
        Assert.Equal((0, 1), EraTestEngine.ParseShardSpec(null));
        Assert.Equal((1, 4), EraTestEngine.ParseShardSpec("2/4"));
        Assert.Throws<ArgumentException>(() => EraTestEngine.ParseShardSpec("5/4"));
        Assert.Throws<ArgumentException>(() => EraTestEngine.ParseShardSpec("bad"));

        using var scope = new TestTempScope("eraloc_mcp_shard_");
        string gameDir = scope.Root;
        Directory.CreateDirectory(Path.Combine(gameDir, "CSV"));
        Directory.CreateDirectory(Path.Combine(gameDir, "ERB"));
        File.WriteAllText(Path.Combine(gameDir, "CSV", "GameBase.csv"), "コード,1\nバージョン,100\nタイトル,Test\n", new System.Text.UTF8Encoding(false));
        File.WriteAllText(Path.Combine(gameDir, "ERB", "MAIN.ERB"), "@SYSTEM_TITLE\nPRINTL OK\nRETURN\n", new System.Text.UTF8Encoding(true));

        var server = new EraLoc.Host.McpServer(scope.DbPath);
        string req = System.Text.Json.JsonSerializer.Serialize(new
        {
            jsonrpc = "2.0",
            id = 1,
            method = "tools/call",
            @params = new
            {
                name = "eraloc_test",
                arguments = new { gameDir, profile = "fast", shard = "1/2" }
            }
        });
        var resp = System.Text.Json.Nodes.JsonNode.Parse(server.ProcessLine(req)!)!;
        Assert.False(resp["result"]!["isError"]!.GetValue<bool>());
    }
}
