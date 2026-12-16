using EraLoc.Core.Models;
using EraLoc.Emuera;
using EraLoc.Host;
using EraLoc.Host.Translation;
using EraLoc.Store;
using Xunit;

namespace EraLoc.Tests;

[Collection("EmueraEngine")]
public sealed class AstReturnDataflowTests
{
    [Fact]
    public void SafeDisplayFunctions_ExtractReturnfAndLocalStrings_WriteBackAndPassVerifier()
    {
        string root = Path.Combine(Path.GetTempPath(), $"eraloc_ret_safe_{Guid.NewGuid():N}");
        string outDir = Path.Combine(Path.GetTempPath(), $"eraloc_ret_safe_out_{Guid.NewGuid():N}");
        string dbPath = Path.Combine(root, "test.db");

        try
        {
            string csvDir = Path.Combine(root, "CSV");
            string erbDir = Path.Combine(root, "ERB");
            Directory.CreateDirectory(csvDir);
            Directory.CreateDirectory(erbDir);

            File.WriteAllText(Path.Combine(csvDir, "GameBase.csv"), "タイトル,テスト\n");
            File.WriteAllText(Path.Combine(erbDir, "MAIN.ERB"), """
                @SYSTEM_TITLE
                PRINTFORML %GET_GREETING(1)%
                PRINTFORML %GET_WRAPPER()%
                PRINTFORML %GET_LOCAL_MSG()%

                @GET_GREETING(ARG)
                #FUNCTIONS
                IF ARG == 1
                    RETURNF "おはようございます"
                ELSE
                    RETURNF @"こんばんは、%CALLNAME:MASTER%"
                ENDIF

                @GET_WRAPPER
                #FUNCTIONS
                RETURNF GET_INNER_TITLE()

                @GET_INNER_TITLE
                #FUNCTIONS
                RETURNF "内部タイトル"

                @GET_LOCAL_MSG
                #FUNCTIONS
                #DIMS MSG
                MSG = ローカルメッセージ
                RETURNF MSG
                """);

            var bundle = new AstExtractor().ExtractFromGame(root);

            Assert.Contains(bundle.Items, i => i.Original == "おはようございます" && i.CommandKind == "RETURNF");
            Assert.Contains(bundle.Items, i => i.Original == "こんばんは、%CALLNAME:MASTER%" && i.CommandKind == "RETURNF");
            Assert.Contains(bundle.Items, i => i.Original == "内部タイトル" && i.CommandKind == "RETURNF");
            Assert.Contains(bundle.Items, i => i.Original == "ローカルメッセージ" && i.CommandKind == "RETURNF_LOCAL");
            Assert.NotNull(bundle.Diagnostics);
            Assert.True(bundle.Diagnostics!.SafeReturnFuncCount >= 4);
            Assert.True(bundle.Diagnostics!.SafeReturnTextCount >= 4);

            using var store = new SqliteStore(dbPath);
            store.SaveExtraction(bundle);

            var commits = new List<AgentCommitItem>();
            foreach (var entry in bundle.Items.GroupBy(i => i.TextHash).Select(g => g.First()))
            {
                if (entry.Original == "おはようございます") commits.Add(new AgentCommitItem(entry.TextHash, "早上好"));
                else if (entry.Original == "こんばんは、%CALLNAME:MASTER%") commits.Add(new AgentCommitItem(entry.TextHash, "晚上好，%CALLNAME:MASTER%"));
                else if (entry.Original == "内部タイトル") commits.Add(new AgentCommitItem(entry.TextHash, "内部标题"));
                else if (entry.Original == "ローカルメッセージ") commits.Add(new AgentCommitItem(entry.TextHash, "本地消息"));
            }

            var commitReport = store.CommitTranslations(commits, strict: true);
            Assert.Equal(0, commitReport.RejectedCount);
            Assert.Equal(4, commitReport.AcceptedCount);

            var wbReport = new SourceWriteBack().ApplyToDirectory(
                root,
                outDir,
                store.GetWriteBackOccurrences(),
                new WriteBackOptions());

            Assert.Equal(0, wbReport.SkippedOccurrences);

            string rewritten = File.ReadAllText(Path.Combine(outDir, "ERB", "MAIN.ERB"));
            Assert.Contains("RETURNF \"早上好\"", rewritten);
            Assert.Contains("RETURNF @\"晚上好，%CALLNAME:MASTER%\"", rewritten);
            Assert.Contains("RETURNF \"内部标题\"", rewritten);
            Assert.Contains("MSG = 本地消息", rewritten);

            var verifyReport = new EmueraVerifier().Verify(outDir);
            Assert.True(verifyReport.Success);
            Assert.Equal(0, verifyReport.Level2Count);
            Assert.Equal(0, verifyReport.Level3Count);
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
            if (Directory.Exists(outDir)) Directory.Delete(outDir, recursive: true);
        }
    }

    [Fact]
    public void UnsafeKeyAndLogicFunctions_AreBlockedFromExtraction()
    {
        string root = Path.Combine(Path.GetTempPath(), $"eraloc_ret_unsafe_{Guid.NewGuid():N}");

        try
        {
            string csvDir = Path.Combine(root, "CSV");
            string erbDir = Path.Combine(root, "ERB");
            Directory.CreateDirectory(csvDir);
            Directory.CreateDirectory(erbDir);

            File.WriteAllText(Path.Combine(csvDir, "GameBase.csv"), "タイトル,テスト\n");
            File.WriteAllText(Path.Combine(csvDir, "Abl.csv"), "0,体力\n");
            File.WriteAllText(Path.Combine(erbDir, "MAIN.ERB"), """
                @SYSTEM_TITLE
                IF GET_KEY_FLAG() == "はい"
                    PRINTL OK
                ENDIF
                LOCAL = GETNUM(ABL, GET_ABL_KEY())
                PRINTFORML %GET_KEY_LOCAL()%
                PRINTFORML %GET_DYNAMIC_DESC()%
                LOCALS = %CALC_INTERNAL_CODE()%

                @GET_KEY_FLAG
                #FUNCTIONS
                RETURNF "はい"

                @GET_ABL_KEY
                #FUNCTIONS
                RETURNF "体力"

                @GET_KEY_LOCAL
                #FUNCTIONS
                #DIMS KEYNAME
                KEYNAME = 気力
                LOCAL = GETNUM(ABL, KEYNAME)
                RETURNF KEYNAME

                @GET_DYNAMIC_DESC
                #FUNCTIONS
                RETURNF "動的説明文"

                @CALC_INTERNAL_CODE
                #FUNCTIONS
                RETURNF "内部コード"
                """);

            var bundle = new AstExtractor().ExtractFromGame(root);

            Assert.DoesNotContain(bundle.Items, i => i.Original == "はい");
            Assert.DoesNotContain(bundle.Items, i => i.Original == "体力" && i.CommandKind == "RETURNF");
            Assert.DoesNotContain(bundle.Items, i => i.Original == "気力" && i.CommandKind == "RETURNF_LOCAL");
            Assert.Contains(bundle.Items, i => i.Original == "動的説明文" && i.CommandKind == "RETURNF");
            Assert.DoesNotContain(bundle.Items, i => i.Original == "内部コード");
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void ZeroCallSiteFunctions_RespectDisplaySemanticFallback()
    {
        string root = Path.Combine(Path.GetTempPath(), $"eraloc_ret_fallback_{Guid.NewGuid():N}");

        try
        {
            string csvDir = Path.Combine(root, "CSV");
            string erbDir = Path.Combine(root, "ERB");
            Directory.CreateDirectory(csvDir);
            Directory.CreateDirectory(erbDir);

            File.WriteAllText(Path.Combine(csvDir, "GameBase.csv"), "タイトル,テスト\n");
            File.WriteAllText(Path.Combine(erbDir, "MAIN.ERB"), """
                @SYSTEM_TITLE
                PRINTL テスト

                @ITEM_DESCRIPTION_1
                #FUNCTIONS
                RETURNF "これは説明テキストです"

                @SYS_MODE_TAG
                #FUNCTIONS
                RETURNF "モード識別子"
                """);

            var bundle = new AstExtractor().ExtractFromGame(root);

            Assert.Contains(bundle.Items, i => i.Original == "これは説明テキストです" && i.CommandKind == "RETURNF");
            Assert.DoesNotContain(bundle.Items, i => i.Original == "モード識別子");
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void ResolveBraceContinuationRange_MapsClosingBraceToOpeningBrace()
    {
        string[] lines =
        [
            "@SYSTEM_TITLE",
            "{",
            "    IF TALENT:0:恋慕 &&",
            "       ABL:0:親密 > 0 ; comment",
            "} ; end block",
            "PRINTL done"
        ];

        var (start, end) = AstWalker.ResolveBraceContinuationRange(lines, 5);
        Assert.Equal(2, start);
        Assert.Equal(5, end);

        var (singleStart, singleEnd) = AstWalker.ResolveBraceContinuationRange(lines, 6);
        Assert.Equal(6, singleStart);
        Assert.Equal(6, singleEnd);
    }

    [Fact]
    public void AstWalker_HandlesReturnExpressionArrayAndBraceContinuationBlock_EndToEnd()
    {
        using var scope = new TestTempScope("eraloc_walker_e2e_");
        string root = scope.CreateSubDir("game");
        string outDir = scope.CreateSubDir("out");

        Directory.CreateDirectory(Path.Combine(root, "CSV"));
        Directory.CreateDirectory(Path.Combine(root, "ERB"));
        File.WriteAllText(Path.Combine(root, "CSV", "GameBase.csv"), "タイトル,Test\n");
        File.WriteAllText(Path.Combine(root, "CSV", "Talent.csv"), "0,恋慕\n");
        File.WriteAllText(Path.Combine(root, "CSV", "Abl.csv"), "0,親密\n");
        File.WriteAllText(Path.Combine(root, "ERB", "MAIN.ERB"), """
            @SYSTEM_TITLE
            {
                IF TALENT:0:恋慕 &&
                   ABL:0:親密 > 0
            }
                PRINTL 命中
            ENDIF
            LOCAL = CHECK_TALENT()
            RETURN

            @CHECK_TALENT
            #FUNCTION
            RETURNF TALENT:0:恋慕
            """);

        var extract = new AstExtractor().ExtractFromGame(root);
        using (var store = new SqliteStore(scope.DbPath))
        {
            store.SaveExtraction(extract);
            var commits = new List<AgentCommitItem>();
            foreach (var item in store.QueryTexts(limit: 50).Items)
            {
                string? tr = item.Original switch
                {
                    "恋慕" => "爱慕",
                    "親密" => "亲密",
                    "命中" => "命中",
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
        Assert.Contains("IF TALENT:0:0 &&", erbOut);
        Assert.Contains("ABL:0:0 > 0", erbOut);
        Assert.Contains("RETURNF TALENT:0:0", erbOut);

        var verify = new EmueraVerifier().Verify(outDir);
        Assert.True(verify.Success);
        Assert.Equal(0, verify.Level2Count);
    }
}
