using EraTrans.Core.Models;
using EraTrans.Emuera;
using EraTrans.Host.Translation;
using EraTrans.Store;
using Xunit;

namespace EraTrans.v2.Tests;

[Collection("EmueraEngine")]
public sealed class EraTestEngineTests
{
    [Fact]
    public void StandardProfile_RunsLintIncrementalStaticRuntimeAndCoverage_WithoutChineseFalsePositive()
    {
        string baseDir = Path.Combine(Path.GetTempPath(), $"eraloc_te_base_{Guid.NewGuid():N}");
        string outDir = Path.Combine(Path.GetTempPath(), $"eraloc_te_out_{Guid.NewGuid():N}");
        string dbPath = Path.Combine(Path.GetTempPath(), $"eraloc_te_db_{Guid.NewGuid():N}.db");
        try
        {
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

            var apply = ApplyWorkflow.Execute(baseDir, outDir, dbPath, preserveCsvIdentifiers: true, verify: false);
            Assert.True(apply.Ok);

            var report = EraTestEngine.Run(
                gameDir: outDir,
                baselineDir: baseDir,
                dbPath: dbPath,
                profile: EraTestProfile.Standard,
                includePreview: true);

            Assert.True(report.Ok);
            Assert.Equal("standard", report.Profile);
            Assert.Equal(0, report.ErrorCount);
            Assert.Equal(0, report.WarningCount);
            Assert.NotNull(report.Coverage);
            Assert.Equal(100.0, report.Coverage!.TranslatedCoveragePercent);
            Assert.Contains(report.OutputPreview!, l => l.Contains("从头开始"));
        }
        finally
        {
            try { if (Directory.Exists(baseDir)) Directory.Delete(baseDir, true); } catch { }
            try { if (Directory.Exists(outDir)) Directory.Delete(outDir, true); } catch { }
            try { if (File.Exists(dbPath)) File.Delete(dbPath); } catch { }
        }
    }

    [Fact]
    public void FastProfile_DetectsMalformedHtmlPrint()
    {
        string gameDir = Path.Combine(Path.GetTempPath(), $"eraloc_te_html_{Guid.NewGuid():N}");
        try
        {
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
        finally
        {
            try { if (Directory.Exists(gameDir)) Directory.Delete(gameDir, true); } catch { }
        }
    }
}
