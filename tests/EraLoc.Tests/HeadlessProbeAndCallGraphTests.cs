using Xunit;
using EraLoc.Core.Models;
using EraLoc.Emuera;
using EraLoc.Host.Translation;
using EraLoc.Store;
using MinorShift.Emuera.Headless;


namespace EraLoc.Tests;

[Collection("EmueraEngine")]
public sealed class HeadlessProbeAndCallGraphTests
{
    [Fact]
    public void SourceCheck_ReachesDynamicKojoComTargets_NotL0()
    {
        using var tmp = new TestTempScope("SourceCheckKojo");
        string csvDir = Path.Combine(tmp.Root, "CSV");
        string erbDir = Path.Combine(tmp.Root, "ERB");
        string kojoDir = Path.Combine(erbDir, "口上", "1 マシュ");
        Directory.CreateDirectory(csvDir);
        Directory.CreateDirectory(kojoDir);

        File.WriteAllText(Path.Combine(csvDir, "GameBase.csv"), "コード,1000\nバージョン,100\n");
        File.WriteAllText(Path.Combine(erbDir, "MAIN.ERB"), """
            @SYSTEM_TITLE
            PRINTL タイトル
            WAIT

            @SOURCE_CHECK
            CALL KOJO_COM

            @KOJO_COM
            TRYCALLFORM KOJO_COM_TARGET_K{1}
            """);

        File.WriteAllText(Path.Combine(kojoDir, "KOJO_K1.ERB"), """
            @KOJO_COM_TARGET_K1
            PRINTFORML 「テスト口上です」
            """);

        var bundle = new AstExtractor().ExtractFromGame(tmp.Root);
        var kojoFunc = bundle.Functions.FirstOrDefault(f => f.FuncName == "KOJO_COM_TARGET_K1");
        Assert.NotNull(kojoFunc);
        Assert.True(kojoFunc.IsReachable);
        Assert.Equal(TranslationTier.L3_BulkContentAndKojo, kojoFunc.Tier);

        var kojoItem = bundle.Items.FirstOrDefault(i => i.Original.Contains("テスト口上です"));
        Assert.NotNull(kojoItem);
        Assert.Equal(TranslationTier.L3_BulkContentAndKojo, kojoItem.Tier);
    }

    [Fact]
    public void HeadlessProbe_RecoversStrcountDisplayMenu_WhileKeepingHardLogicKeyBlocked()
    {
        using var tmp = new TestTempScope("HeadlessProbeSafeCall");
        string csvDir = Path.Combine(tmp.Root, "CSV");
        string erbDir = Path.Combine(tmp.Root, "ERB");
        Directory.CreateDirectory(csvDir);
        Directory.CreateDirectory(erbDir);

        File.WriteAllText(Path.Combine(csvDir, "GameBase.csv"), "コード,1000\nバージョン,100\n");
        File.WriteAllText(Path.Combine(erbDir, "MAIN.ERB"), """
            @SYSTEM_TITLE
            CALL MY_ASK_JUDGE("選択肢Ａ", 1, "選択肢Ｂ", 1)
            CALL MY_LOGIC_GATE("秘密鍵")
            WAIT

            @MY_ASK_JUDGE(ARGS:0, ARG:0, ARGS:1, ARG:1)
            FOR LOCAL, 0, 2
            	IF ARGS:LOCAL != ""
            		IF ARG:LOCAL
            			IF STRCOUNT(ARGS:LOCAL, "特別")
            				PRINTBUTTON @"[%ARGS:LOCAL%]", LOCAL
            			ELSE
            				PRINTBUTTON @"[%ARGS:LOCAL%]", LOCAL
            			ENDIF
            		ENDIF
            	ENDIF
            NEXT
            INPUT
            RETURN RESULT

            @MY_LOGIC_GATE(ARGS:0)
            IF ARGS:0 == "秘密鍵"
            	PRINTFORML %ARGS:0%
            ENDIF
            """);

        var bundle = new AstExtractor().ExtractFromGame(tmp.Root);

        Assert.Contains(bundle.Items, i => i.Original == "選択肢Ａ" && i.CommandKind == "SAFE_CALL_ARG");
        Assert.Contains(bundle.Items, i => i.Original == "選択肢Ｂ" && i.CommandKind == "SAFE_CALL_ARG");
        Assert.DoesNotContain(bundle.Items, i => i.Original == "秘密鍵");
    }

    [Fact]
    public void SymbolLinkage_CoversErbDimGetnum_ResultsGetnum_And_WrapperArgsCharaLookup()
    {
        using var tmp = new TestTempScope("SymbolLinkageEdgeCases");
        string outDir = tmp.CreateSubDir("out");
        Directory.CreateDirectory(Path.Combine(tmp.Root, "CSV"));
        Directory.CreateDirectory(Path.Combine(tmp.Root, "ERB"));

        File.WriteAllText(Path.Combine(tmp.Root, "CSV", "GameBase.csv"), "タイトル,Test\n");
        File.WriteAllText(Path.Combine(tmp.Root, "CSV", "Talent.csv"), "10,友好陥落\n");
        File.WriteAllText(Path.Combine(tmp.Root, "CSV", "Exp.csv"), "5,Ｃ感経験値\n");
        File.WriteAllText(Path.Combine(tmp.Root, "CSV", "Chara1.csv"), "番号,1\n名前,エリザベート\n呼び名,エリザベート\nCSTR,99,エリザベート\n");
        File.WriteAllText(Path.Combine(tmp.Root, "CSV", "Chara2.csv"), "番号,2\n名前,ヴラド三世\n呼び名,ヴラド三世\nCSTR,99,ヴラド三世\n");
        File.WriteAllText(Path.Combine(tmp.Root, "ERB", "MAIN.ERB"), """
            @SYSTEM_TITLE
            #DIM 表示素質 = GETNUM(TALENT, "友好陥落")
            #DIM EXP番号
            DT_CREATE "キャラＤＢ"
            DT_COLUMN_ADD "キャラＤＢ", "識別名"
            DT_COLUMN_ADD "キャラＤＢ", "登録番号", 1
            ADDCHARA 1
            ADDCHARA 2
            DT_ROW_ADD "キャラＤＢ", "識別名", CSTR:0:99, "登録番号", 0
            DT_ROW_ADD "キャラＤＢ", "識別名", CSTR:1:99, "登録番号", 1
            TALENT:0:表示素質 = 1
            CALL ABLUP_EXPNAME0
            EXP番号 = GETNUM(EXP, RESULTS)
            EXP:0:EXP番号 = 12
            CALL INIT_RELATION("エリザベート", "ヴラド三世")
            PRINTFORML OK:{TALENT:0:表示素質}:{EXP:0:EXP番号}:{RESULT}
            INPUT

            @ABLUP_EXPNAME0
            RESULTS = Ｃ感経験値

            @INIT_RELATION(ARGS:0, ARGS:1)
            LOCAL:0 = SEARCH_CHARA("名前", 0, ARGS:0)
            LOCAL:1 = SEARCH_CHARA("名前", 0, ARGS:1)
            RETURN (LOCAL:0 >= 0 && LOCAL:1 >= 0) ? 1 # 0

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

        var extract = new AstExtractor().ExtractFromGame(tmp.Root);
        using (var store = new SqliteStore(tmp.DbPath))
        {
            store.SaveExtraction(extract);
            var commits = new List<AgentCommitItem>();
            foreach (var item in store.QueryTexts(limit: 50).Items)
            {
                string? tr = item.Original switch
                {
                    "友好陥落" => "友好陷落",
                    "Ｃ感経験値" => "C感经验值",
                    "エリザベート" => "伊丽莎白",
                    "ヴラド三世" => "弗拉德三世",
                    _ => null
                };
                if (tr != null)
                    commits.Add(new AgentCommitItem(item.TextHash, tr, TextStage.Translated));
            }
            store.CommitTranslations(commits);
        }

        ApplyWorkflow.Execute(tmp.Root, outDir, tmp.DbPath);

        string outErb = File.ReadAllText(Path.Combine(outDir, "ERB", "MAIN.ERB"));
        Assert.Contains("#DIM 表示素質 = 10", outErb);
        Assert.Contains("RESULTS = C感经验值", outErb);
        Assert.Contains("CALL INIT_RELATION(\"伊丽莎白\", \"弗拉德三世\")", outErb);

        using var session = new HeadlessRuntimeSession();
        Assert.True(session.Initialize(outDir), string.Join("; ", session.InitErrors));
        var step = session.BeginTitle();
        Assert.Empty(step.Errors);
        Assert.Contains(step.OutputLines, l => l.Contains("OK:1:12:1", StringComparison.Ordinal));
    }
}
