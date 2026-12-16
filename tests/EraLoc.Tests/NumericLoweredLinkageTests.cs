using EraLoc.Core.Models;
using EraLoc.Emuera;
using EraLoc.Host.Translation;
using EraLoc.Store;
using MinorShift.Emuera.Headless;
using Xunit;

namespace EraLoc.Tests;

[Collection("EmueraEngine")]
public sealed class NumericLoweredLinkageTests
{
    [Fact]
    public void NumericLowered_DefaultApply_ProducesZeroAls_LowersSubscriptsAndGetnum_SyncsLogicAndPassesRuntime()
    {
        using var scope = new TestTempScope("eraloc_num_lowered_");
        string root = scope.CreateSubDir("game");
        string outDir = scope.CreateSubDir("out");

        Directory.CreateDirectory(Path.Combine(root, "CSV", "Chara"));
        Directory.CreateDirectory(Path.Combine(root, "ERB"));

        File.WriteAllText(Path.Combine(root, "emuera.config"),
            "フォント名:ＭＳ ゴシック\nPRINTCの文字数:30\nPRINTCを並べる数:3\n");
        File.WriteAllText(Path.Combine(root, "CSV", "GameBase.csv"), "タイトル,テストゲーム\nコード,1\nバージョン,100\n");
        File.WriteAllText(Path.Combine(root, "CSV", "Talent.csv"), "0,恋慕\n1,臆病\n");
        File.WriteAllText(Path.Combine(root, "CSV", "Abl.csv"), "0,親密\n");
        File.WriteAllText(Path.Combine(root, "CSV", "Cstr.csv"), "0,現在位置\n99,特殊スキル\n");
        File.WriteAllText(Path.Combine(root, "CSV", "Exp.csv"), "0,奉仕経験\n");
        File.WriteAllText(Path.Combine(root, "CSV", "Chara0.csv"), """
            番号,0
            名前,博麗霊夢
            呼び名,霊夢
            能力,親密,3
            素質,恋慕
            CSTR,現在位置,神社
            CSTR,99,SEAL_ZERO
            """);

        File.WriteAllText(Path.Combine(root, "ERB", "MAIN.ERB"), """
            @SYSTEM_TITLE
            ADDCHARA 0
            TALENT:0:恋慕 = 1
            LOCAL = GETNUM(TALENT, "恋慕")
            PRINTFORML 能力:{ABL:0:親密}/位置:%CSTR:0:現在位置%/ID:{LOCAL}
            PRINTFORML \@ NAME:0 == "博麗霊夢" ? 主角一致 # 主角不一致 \@
            IF ABLNAME:0 == "親密" && GROUPMATCH(TALENTNAME:0, "恋慕", "臆病")
                PRINTL 逻辑比对成功
            ENDIF
            SELECTCASE CALLNAME:0
                CASE "霊夢"
                    PRINTL 昵称分支成功
            ENDSELECT
            TRYCALLFORM SKILL_%CSTR:0:99%
            INPUT

            @SKILL_SEAL_ZERO
            PRINTL 锁定的CSTR99路由成功
            RETURN
            """);

        var extract = new AstExtractor().ExtractFromGame(root);
        using (var store = new SqliteStore(scope.DbPath))
        {
            store.SaveExtraction(extract);

            // CSTR:99 is locked by TRYCALLFORM %CSTR:0:99%, so "SEAL_ZERO" must NOT be extracted as translatable CSV
            Assert.Equal(0, store.QueryTexts(search: "SEAL_ZERO", limit: 10).TotalMatched);

            var items = store.QueryTexts(limit: 100).Items;
            var commits = new List<AgentCommitItem>();
            foreach (var item in items)
            {
                string? tr = item.Original switch
                {
                    "テストゲーム" => "测试游戏",
                    "恋慕" => "爱慕",
                    "臆病" => "胆怯",
                    "親密" => "亲密",
                    "現在位置" => "当前位置",
                    "特殊スキル" => "特殊技能",
                    "奉仕経験" => "侍奉经验",
                    "博麗霊夢" => "博丽灵梦",
                    "霊夢" => "灵梦",
                    "神社" => "博丽神社",
                    "能力:{ABL:0:親密}/位置:%CSTR:0:現在位置%/ID:{LOCAL}" => "能力:{ABL:0:親密}/位置:%CSTR:0:現在位置%/ID:{LOCAL}",
                    "\\@ NAME:0 == \"博麗霊夢\" ? 主角一致 # 主角不一致 \\@" => "\\@ NAME:0 == \"博麗霊夢\" ? 主角一致 # 主角不一致 \\@",
                    "逻辑比对成功" => "逻辑比对成功",
                    "昵称分支成功" => "昵称分支成功",
                    "锁定的CSTR99路由成功" => "锁定的CSTR99路由成功",
                    _ => null
                };
                if (tr != null)
                    commits.Add(new AgentCommitItem(item.TextHash, tr, TextStage.Translated));
            }
            store.CommitTranslations(commits);
        }

        var result = ApplyWorkflow.Execute(root, outDir, scope.DbPath);
        Assert.True(result.Ok);
        Assert.Empty(Directory.EnumerateFiles(Path.Combine(outDir, "CSV"), "*.als", SearchOption.AllDirectories));

        Assert.True(result.Report.LoweredCharaRows >= 3);
        Assert.Equal(3, result.Report.LoweredErbSubscripts);
        Assert.True(result.Report.LoweredGetnumCalls >= 1);
        Assert.True(result.Report.SyncedLogicComparisons >= 3);

        string charaOut = File.ReadAllText(Path.Combine(outDir, "CSV", "Chara0.csv"));
        Assert.Contains("能力,0,3", charaOut);
        Assert.Contains("素質,0", charaOut);
        Assert.Contains("CSTR,0,博丽神社", charaOut);
        Assert.Contains("CSTR,99,SEAL_ZERO", charaOut);

        string erbOut = File.ReadAllText(Path.Combine(outDir, "ERB", "MAIN.ERB"));
        Assert.Contains("TALENT:0:0 = 1", erbOut);
        Assert.Contains("LOCAL = 0", erbOut);
        Assert.Contains("能力:{ABL:0:0}/位置:%CSTR:0:0%/ID:{LOCAL}", erbOut);
        Assert.Contains(@"NAME:0 == ""博丽灵梦""", erbOut);
        Assert.Contains(@"ABLNAME:0 == ""亲密""", erbOut);
        Assert.Contains(@"GROUPMATCH(TALENTNAME:0, ""爱慕"", ""胆怯"")", erbOut);
        Assert.Contains(@"CASE ""灵梦""", erbOut);

        var verify = new EmueraVerifier().Verify(outDir);
        Assert.True(verify.Success);
        Assert.Equal(0, verify.Level2Count);
        Assert.Equal(0, verify.Level3Count);

        using var session = new HeadlessRuntimeSession();
        Assert.True(session.Initialize(outDir));
        var snap = session.BeginTitle();
        Assert.Empty(snap.Errors);
        string output = string.Join("\n", snap.OutputLines);
        Assert.Contains("能力:3/位置:博丽神社/ID:0", output);
        Assert.Contains("主角一致", output);
        Assert.Contains("逻辑比对成功", output);
        Assert.Contains("昵称分支成功", output);
        Assert.Contains("锁定的CSTR99路由成功", output);
    }

    [Fact]
    public void NumericLowered_SupportsErdSubscripts_DynamicAssignSync_AndEmitsWarnings()
    {
        using var scope = new TestTempScope("eraloc_erd_warn_");
        string root = scope.CreateSubDir("game");
        string outDir = scope.CreateSubDir("out");

        Directory.CreateDirectory(Path.Combine(root, "CSV"));
        Directory.CreateDirectory(Path.Combine(root, "ERB"));

        File.WriteAllText(Path.Combine(root, "CSV", "GameBase.csv"), "タイトル,Test\n");
        File.WriteAllText(Path.Combine(root, "CSV", "Exp.csv"), "0,奉仕経験\n1,奉仕経験\n");
        File.WriteAllText(Path.Combine(root, "CSV", "Talent.csv"), "0,恋慕\n");
        File.WriteAllText(Path.Combine(root, "ERB", "DUNGEON.erd"), "0,王都\n1,森\n");
        File.WriteAllText(Path.Combine(root, "ERB", "MAIN.ERB"), """
            #DIM DUNGEON, 10
            @SYSTEM_TITLE
            ADDVOIDCHARA
            DUNGEON:王都 = 1
            NAME:0 = 博麗霊夢
            IF STRFIND(EXPNAME:0, "経験") >= 0
                PRINTL 命中
            ENDIF
            LOCAL = GETNUM(TALENT, LOCALS)
            RETURN
            """);

        var extract = new AstExtractor().ExtractFromGame(root);
        using (var store = new SqliteStore(scope.DbPath))
        {
            store.SaveExtraction(extract);
            var items = store.QueryTexts(limit: 50).Items;
            var commits = new List<AgentCommitItem>();
            foreach (var item in items)
            {
                if (item.Original == "奉仕経験")
                    commits.Add(new AgentCommitItem(item.TextHash, "侍奉经验", TextStage.Translated));
                else if (item.Original == "恋慕")
                    commits.Add(new AgentCommitItem(item.TextHash, "爱慕", TextStage.Translated));
            }
            store.CommitTranslations(commits);
        }

        // Write a pre-translated Chara/NAME mapping via GameBase/Chara or simulate via File copy?
        // Add Chara0 so "博麗霊夢" -> "博丽灵梦" is in origToTrans
        File.WriteAllText(Path.Combine(root, "CSV", "Chara0.csv"), "番号,0\n名前,博麗霊夢\n");
        var extract2 = new AstExtractor().ExtractFromGame(root);
        using (var store2 = new SqliteStore(scope.DbPath + "_2"))
        {
            store2.SaveExtraction(extract2);
            var commits2 = new List<AgentCommitItem>();
            foreach (var item in store2.QueryTexts(limit: 50).Items)
            {
                string? tr = item.Original switch
                {
                    "奉仕経験" => "侍奉经验",
                    "恋慕" => "爱慕",
                    "博麗霊夢" => "博丽灵梦",
                    _ => null
                };
                if (tr != null)
                    commits2.Add(new AgentCommitItem(item.TextHash, tr, TextStage.Translated));
            }
            store2.CommitTranslations(commits2);

            var res = ApplyWorkflow.Execute(root, outDir, scope.DbPath + "_2");
            Assert.True(res.Ok);
            string erbOut = File.ReadAllText(Path.Combine(outDir, "ERB", "MAIN.ERB"));
            Assert.Contains("DUNGEON:0 = 1", erbOut);
            Assert.Contains("NAME:0 = 博丽灵梦", erbOut);
            Assert.Contains(res.Report.Warnings, w => w.Contains("Duplicate CSV key", StringComparison.Ordinal));
            Assert.Contains(res.Report.Warnings, w => w.Contains("STRFIND", StringComparison.Ordinal));
            Assert.Contains(res.Report.Warnings, w => w.Contains("Dynamic GETNUM", StringComparison.Ordinal));
        }
    }

    [Fact]
    public void PersistedInitLinkage_SyncsCustomSearchChara_FindChara_And_CsvName_WithoutReparse()
    {
        using var scope = new TestTempScope("eraloc_search_chara_");
        string root = scope.CreateSubDir("game");
        string outDir = scope.CreateSubDir("out");

        Directory.CreateDirectory(Path.Combine(root, "CSV"));
        Directory.CreateDirectory(Path.Combine(root, "ERB"));

        File.WriteAllText(Path.Combine(root, "CSV", "GameBase.csv"), "タイトル,Test\n");
        File.WriteAllText(Path.Combine(root, "CSV", "Cflag.csv"), "24,父親\n");
        File.WriteAllText(Path.Combine(root, "CSV", "Chara2.csv"), "番号,2\n名前,アルトリア\n呼び名,アルトリア\nCSTR,99,アルトリア\n");
        File.WriteAllText(Path.Combine(root, "CSV", "Chara73.csv"), "番号,73\n名前,モードレッド\n呼び名,モードレッド\nCSTR,99,モードレッド\n");
        File.WriteAllText(Path.Combine(root, "ERB", "MAIN.ERB"), """
            @SYSTEM_TITLE
            DT_CREATE "キャラＤＢ"
            DT_COLUMN_ADD "キャラＤＢ", "識別名"
            DT_COLUMN_ADD "キャラＤＢ", "登録番号", 1
            ADDCHARA 2
            ADDCHARA 73
            DT_ROW_ADD "キャラＤＢ", "識別名", CSTR:0:99, "登録番号", 0
            DT_ROW_ADD "キャラＤＢ", "識別名", CSTR:1:99, "登録番号", 1
            CFLAG:(SEARCH_CHARA("名前", 0, "モードレッド")):父親 = SEARCH_CHARA("名前", 0, "アルトリア")
            LOCAL:0 = FINDCHARA(NAME, "アルトリア")
            SIF CSVNAME(2) == "アルトリア"
                PRINTFORML 查找成功:{CFLAG:1:24}:{LOCAL:0}
            INPUT

            @SEARCH_CHARA(キー, 数字 = -1, 文字 = "")
            #FUNCTION
            #DIMS キー
            #DIM 数字
            #DIMS 文字
            #DIMS DYNAMIC 検索文字列
            #DIM DYNAMIC 検索結果
            IF キー == "名前"
                検索文字列 '= @"識別名 = '%文字%'"
            ENDIF
            SIF DT_SELECT("キャラＤＢ", @"%検索文字列%", , 検索結果) != 1
                RETURNF -1
            RETURNF DT_CELL_GET("キャラＤＢ", 検索結果, "登録番号", 1)
            """);

        var extract = new AstExtractor().ExtractFromGame(root);
        Assert.NotNull(extract.SymbolLinkageSites);
        Assert.NotEmpty(extract.SymbolLinkageSites!);

        using (var store = new SqliteStore(scope.DbPath))
        {
            store.SaveExtraction(extract);
            Assert.True(store.HasPersistedSymbolLinkageSites());

            var commits = new List<AgentCommitItem>();
            foreach (var item in store.QueryTexts(limit: 50).Items)
            {
                string? tr = item.Original switch
                {
                    "アルトリア" => "阿尔托莉雅",
                    "モードレッド" => "莫德雷德",
                    "父親" => "父亲",
                    _ => null
                };
                if (tr != null)
                    commits.Add(new AgentCommitItem(item.TextHash, tr, TextStage.Translated));
            }
            store.CommitTranslations(commits);
        }

        var res = ApplyWorkflow.Execute(root, outDir, scope.DbPath);
        Assert.True(res.Ok);

        string erbOut = File.ReadAllText(Path.Combine(outDir, "ERB", "MAIN.ERB"));
        Assert.Contains("SEARCH_CHARA(\"名前\", 0, \"莫德雷德\")", erbOut);
        Assert.Contains("SEARCH_CHARA(\"名前\", 0, \"阿尔托莉雅\")", erbOut);
        Assert.Contains("FINDCHARA(NAME, \"阿尔托莉雅\")", erbOut);
        Assert.Contains("CSVNAME(2) == \"阿尔托莉雅\"", erbOut);
        Assert.Contains("CFLAG:(SEARCH_CHARA(\"名前\", 0, \"莫德雷德\")):24 =", erbOut);

        using var session = new HeadlessRuntimeSession();
        Assert.True(session.Initialize(outDir));
        var snap = session.BeginTitle();
        Assert.Empty(snap.Errors);
        string output = string.Join("\n", snap.OutputLines);
        Assert.Contains("查找成功:0:0", output);
    }


    [Fact]
    public void SourceWriteBack_DeduplicatesPatchedFiles_AndWarnsWhenPersistedSitesMissing()
    {
        using var scope = new TestTempScope("eraloc_wb_dedup_");
        string gameDir = Path.Combine(scope.Root, "game");
        string outDir = Path.Combine(scope.Root, "out");
        Directory.CreateDirectory(Path.Combine(gameDir, "CSV"));
        Directory.CreateDirectory(Path.Combine(gameDir, "ERB"));

        File.WriteAllText(Path.Combine(gameDir, "CSV", "GameBase.csv"), "コード,1\nバージョン,100\nタイトル,Test\n", new System.Text.UTF8Encoding(false));
        File.WriteAllText(Path.Combine(gameDir, "CSV", "Talent.csv"), "0,処女\n", new System.Text.UTF8Encoding(false));
        File.WriteAllText(Path.Combine(gameDir, "ERB", "MAIN.ERB"), "@SYSTEM_TITLE\nPRINTL テスト\nIF TALENT:処女\nENDIF\n", new System.Text.UTF8Encoding(true));

        var occurrences = new List<WriteBackOccurrence>
        {
            new("ERB/MAIN.ERB", 2, 7, 10, "テスト", "测试")
        };

        var report = new SourceWriteBack().ApplyToDirectory(
            gameDir,
            outDir,
            occurrences,
            new WriteBackOptions(CompensateAlignmentPadding: false),
            persistedLinkageSites: null);

        Assert.Equal(1, report.AppliedOccurrences);
        Assert.Equal(1, report.LoweredErbSubscripts);
        Assert.Equal(1, report.PatchedFiles);

        string legacyDbPath = scope.DbPath;
        using (var store = new EraLoc.Store.SqliteStore(legacyDbPath)) { }
        var awResult = EraLoc.Host.Translation.ApplyWorkflow.Execute(gameDir, outDir + "_aw", legacyDbPath);
        Assert.Contains(awResult.Report.Warnings, w => w.Contains("no persisted symbol linkage sites", StringComparison.OrdinalIgnoreCase));
    }
}
