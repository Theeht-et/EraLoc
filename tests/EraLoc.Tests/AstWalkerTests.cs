using EraLoc.Core.Models;
using EraLoc.Emuera;
using EraLoc.Host.Translation;
using EraLoc.Store;
using Xunit;

namespace EraLoc.Tests;

[Collection("EmueraEngine")]
public sealed class AstWalkerTests
{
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
