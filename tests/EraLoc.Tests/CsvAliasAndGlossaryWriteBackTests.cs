using EraLoc.Core.Models;
using EraLoc.Emuera;
using EraLoc.Host.Translation;
using EraLoc.Store;
using MinorShift.Emuera.Headless;
using Xunit;

namespace EraLoc.Tests;

[Collection("EmueraEngine")]
public sealed class CsvAliasAndGlossaryWriteBackTests
{
    [Fact]
    public void AliasSidecar_WritesChineseCoreCsv_AndGeneratesAls_AndPassesEmueraVerifierAndRuntime()
    {
        string root = Path.Combine(Path.GetTempPath(), $"eraloc_als_test_{Guid.NewGuid():N}");
        string outDir = Path.Combine(Path.GetTempPath(), $"eraloc_als_out_{Guid.NewGuid():N}");
        string dbDir = Path.Combine(Path.GetTempPath(), $"eraloc_als_db_{Guid.NewGuid():N}"); Directory.CreateDirectory(dbDir); string dbPath = Path.Combine(dbDir, "eraloc.db");
        try
        {
            Directory.CreateDirectory(Path.Combine(root, "CSV"));
            Directory.CreateDirectory(Path.Combine(root, "ERB"));

            File.WriteAllText(Path.Combine(root, "emuera.config"),
                "フォント名:ＭＳ ゴシック\nPRINTCの文字数:30\nPRINTCを並べる数:3\n");
            File.WriteAllText(Path.Combine(root, "CSV", "GameBase.csv"), "タイトル,テストゲーム\nコード,1\nバージョン,100\n");
            File.WriteAllText(Path.Combine(root, "CSV", "Talent.csv"), "0,恋慕\n1,臆病\n");
            File.WriteAllText(Path.Combine(root, "CSV", "Abl.csv"), "0,親密\n");
            File.WriteAllText(Path.Combine(root, "ERB", "MAIN.ERB"), """
                @SYSTEM_TITLE
                ADDVOIDCHARA
                TALENT:0:恋慕 = 1
                IF TALENT:0:恋慕
                    PRINTFORML 拥有素質:%TALENTNAME:0%/%ABLNAME:0%
                ENDIF
                INPUT
                """);

            var extract = new AstExtractor().ExtractFromGame(root);
            using (var store = new SqliteStore(dbPath))
            {
                store.SaveExtraction(extract);
                var items = store.QueryTexts(limit: 50).Items;
                var commits = new List<AgentCommitItem>();
                foreach (var item in items)
                {
                    string? tr = item.Original switch
                    {
                        "恋慕" => "爱慕",
                        "臆病" => "胆怯",
                        "親密" => "亲密",
                        "拥有素質:%TALENTNAME:0%/%ABLNAME:0%" => "拥有素质:%TALENTNAME:0%/%ABLNAME:0%",
                        _ => null
                    };
                    if (tr is not null)
                    {
                        commits.Add(new AgentCommitItem(item.TextHash, tr, TextStage.Translated));
                    }
                }
                var commitReport = store.CommitTranslations(commits);
                Assert.Equal(4, commitReport.AcceptedCount);
            }

            var applyResult = ApplyWorkflow.Execute(root, outDir, dbPath, verify: true);

            Assert.True(applyResult.Ok);
            Assert.Equal(0, applyResult.NewLevel2);
            Assert.Equal(0, applyResult.NewLevel3);
            Assert.Equal(2, applyResult.Report.GeneratedAliasFiles);
            Assert.Equal(3, applyResult.Report.GeneratedAliasEntries);
            Assert.Contains(applyResult.Report.Warnings, w => w.Contains("ＭＳ ゴシック", StringComparison.Ordinal));

            string talentCsv = File.ReadAllText(Path.Combine(outDir, "CSV", "Talent.csv"));
            Assert.Contains("0,爱慕", talentCsv);
            Assert.Contains("1,胆怯", talentCsv);

            string talentAlsPath = Path.Combine(outDir, "CSV", "Talent.als");
            Assert.True(File.Exists(talentAlsPath));
            string talentAls = File.ReadAllText(talentAlsPath);
            Assert.Contains("0,恋慕", talentAls);
            Assert.Contains("1,臆病", talentAls);

            using var session = new HeadlessRuntimeSession();
            Assert.True(session.Initialize(outDir));
            var snap = session.BeginTitle();
            Assert.Empty(snap.Errors);
            string allText = string.Join("\n", snap.OutputLines);
            Assert.Contains("拥有素质:爱慕/亲密", allText);
        }
        finally
        {
            try { if (Directory.Exists(root)) Directory.Delete(root, true); } catch { }
            try { if (Directory.Exists(outDir)) Directory.Delete(outDir, true); } catch { }
            try { Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools(); if (Directory.Exists(dbDir)) Directory.Delete(dbDir, true); } catch { }
        }
    }

    [Fact]
    public void UpsertGlossaryEntries_BidirectionallySyncsCsvTexts_ForWriteBack()
    {
        string root = Path.Combine(Path.GetTempPath(), $"eraloc_glos_sync_{Guid.NewGuid():N}");
        string outDir = Path.Combine(Path.GetTempPath(), $"eraloc_glos_out_{Guid.NewGuid():N}");
        string dbDir = Path.Combine(Path.GetTempPath(), $"eraloc_glos_db_{Guid.NewGuid():N}"); Directory.CreateDirectory(dbDir); string dbPath = Path.Combine(dbDir, "eraloc.db");
        try
        {
            Directory.CreateDirectory(Path.Combine(root, "CSV"));
            Directory.CreateDirectory(Path.Combine(root, "ERB"));
            File.WriteAllText(Path.Combine(root, "CSV", "GameBase.csv"), "タイトル,Test\n");
            File.WriteAllText(Path.Combine(root, "CSV", "Abl.csv"), "0,技巧\n");
            File.WriteAllText(Path.Combine(root, "ERB", "MAIN.ERB"), "@SYSTEM_TITLE\nPRINTL テスト\nRETURN\n");

            var extract = new AstExtractor().ExtractFromGame(root);
            using (var store = new SqliteStore(dbPath))
            {
                store.SaveExtraction(extract);
                int upserted = store.UpsertGlossaryEntries([
                    new GlossaryEntry("ABL", "技巧", "技艺", Verified: true)
                ], syncPending: true);
                Assert.Equal(1, upserted);

                var occs = store.GetWriteBackOccurrences();
                Assert.Contains(occs, o => o.Original == "技巧" && o.Translation == "技艺");
            }

            var res = ApplyWorkflow.Execute(root, outDir, dbPath, verify: false);
            Assert.True(res.Ok);
            Assert.Contains("0,技艺", File.ReadAllText(Path.Combine(outDir, "CSV", "Abl.csv")));
            Assert.Contains("0,技巧", File.ReadAllText(Path.Combine(outDir, "CSV", "Abl.als")));
        }
        finally
        {
            try { if (Directory.Exists(root)) Directory.Delete(root, true); } catch { }
            try { if (Directory.Exists(outDir)) Directory.Delete(outDir, true); } catch { }
            try { Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools(); if (Directory.Exists(dbDir)) Directory.Delete(dbDir, true); } catch { }
        }
    }

    [Fact]
    public void EmueraConfigReader_ParsesJapaneseAndEnglishKeys()
    {
        string root = Path.Combine(Path.GetTempPath(), $"eraloc_cfg_{Guid.NewGuid():N}");
        try
        {
            Directory.CreateDirectory(root);
            File.WriteAllText(Path.Combine(root, "emuera.config"),
                "; comment\nPrintCLength:34\nPRINTCを並べる数:4\nFontName:MS Gothic\n");

            var cfg = EmueraConfigReader.ReadFromDirectory(root);
            Assert.Equal(34, cfg.PrintCLength);
            Assert.Equal(4, cfg.PrintCPerLine);
            Assert.Equal("MS Gothic", cfg.FontName);
            Assert.True(EmueraConfigReader.IsJapaneseDefaultFont(cfg.FontName));
        }
        finally
        {
            try { if (Directory.Exists(root)) Directory.Delete(root, true); } catch { }
        }
    }

    [Fact]
    public void RenameCsv_IsSkippedFromExtractionAndPreservedOnWriteBack()
    {
        string root = Path.Combine(Path.GetTempPath(), $"eraloc_rename_{Guid.NewGuid():N}");
        string outDir = Path.Combine(Path.GetTempPath(), $"eraloc_rename_out_{Guid.NewGuid():N}");
        string dbDir = Path.Combine(Path.GetTempPath(), $"eraloc_rename_db_{Guid.NewGuid():N}"); Directory.CreateDirectory(dbDir); string dbPath = Path.Combine(dbDir, "eraloc.db");
        try
        {
            Directory.CreateDirectory(Path.Combine(root, "CSV", "Chara"));
            Directory.CreateDirectory(Path.Combine(root, "ERB"));
            File.WriteAllText(Path.Combine(root, "CSV", "GameBase.csv"), "タイトル,Test\n");
            File.WriteAllText(Path.Combine(root, "CSV", "_Rename.csv"), "[[レイセン]],100\n");
            File.WriteAllText(Path.Combine(root, "CSV", "Chara", "Chara100.csv"), "番号,100\n名前,レイセン\n");
            File.WriteAllText(Path.Combine(root, "ERB", "MAIN.ERB"), "@SYSTEM_TITLE\nPRINTL テスト\nRETURN\n");

            var extract = new AstExtractor().ExtractFromGame(root);
            using (var store = new SqliteStore(dbPath))
            {
                store.SaveExtraction(extract);
                Assert.Equal(0, store.QueryTexts(relFile: "_Rename.csv", limit: 10).TotalMatched);
                var items = store.QueryTexts(relFile: "Chara100.csv", limit: 10).Items;
                var charaName = Assert.Single(items, i => i.Original == "レイセン");
                store.CommitTranslations([new AgentCommitItem(charaName.TextHash, "铃仙", TextStage.Translated)]);
            }

            // Simulate legacy DB occurrence pointing to _Rename.csv
            var writeBack = new SourceWriteBack().ApplyToDirectory(
                root,
                outDir,
                [
                    new WriteBackOccurrence("CSV/_Rename.csv", 1, 2, 6, "レイセン", "铃仙"),
                    new WriteBackOccurrence("CSV/Chara/Chara100.csv", 2, 3, 7, "レイセン", "铃仙")
                ],
                new WriteBackOptions());

            Assert.Equal(1, writeBack.AppliedOccurrences);
            Assert.Equal(1, writeBack.PreservedCsvOccurrences);
            Assert.Equal("[[レイセン]],100\n", File.ReadAllText(Path.Combine(outDir, "CSV", "_Rename.csv")).Replace("\r\n", "\n"));
            Assert.Contains("名前,铃仙", File.ReadAllText(Path.Combine(outDir, "CSV", "Chara", "Chara100.csv")));
        }
        finally
        {
            try { if (Directory.Exists(root)) Directory.Delete(root, true); } catch { }
            try { if (Directory.Exists(outDir)) Directory.Delete(outDir, true); } catch { }
            try { Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools(); if (Directory.Exists(dbDir)) Directory.Delete(dbDir, true); } catch { }
        }
    }

    [Fact]
    public void TrainCsv_IsIncludedInCoreIdentifierAliasSidecarWriteBack()
    {
        using var scope = new TestTempScope("eraloc_train_als_");
        string root = scope.CreateSubDir("game");
        string outDir = scope.CreateSubDir("out");
        Directory.CreateDirectory(Path.Combine(root, "CSV"));
        Directory.CreateDirectory(Path.Combine(root, "ERB"));
        File.WriteAllText(Path.Combine(root, "CSV", "GameBase.csv"), "タイトル,Test\n");
        File.WriteAllText(Path.Combine(root, "CSV", "Train.csv"), "0,愛撫\n");
        File.WriteAllText(Path.Combine(root, "ERB", "MAIN.ERB"), "@SYSTEM_TITLE\nPRINTFORML %TRAINNAME:0%\nRETURN\n");

        var extract = new AstExtractor().ExtractFromGame(root);
        using var store = new SqliteStore(scope.DbPath);
        store.SaveExtraction(extract);
        var trainItem = Assert.Single(store.QueryTexts(relFile: "Train.csv", limit: 10).Items, i => i.Original == "愛撫");
        store.CommitTranslations([new AgentCommitItem(trainItem.TextHash, "爱抚", TextStage.Translated)], strict: true);

        var report = ApplyWorkflow.Execute(root, outDir, scope.DbPath, verify: false);
        Assert.Equal(1, report.Report.GeneratedAliasFiles);
        Assert.Contains("0,爱抚", File.ReadAllText(Path.Combine(outDir, "CSV", "Train.csv")));
        Assert.Contains("0,愛撫", File.ReadAllText(Path.Combine(outDir, "CSV", "Train.als")));
    }
}
