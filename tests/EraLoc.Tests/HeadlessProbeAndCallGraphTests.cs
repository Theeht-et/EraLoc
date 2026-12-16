using Xunit;
using EraLoc.Core.Models;
using EraLoc.Emuera;

namespace EraLoc.Tests;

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
}
