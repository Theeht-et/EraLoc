using System.Text.Json;
using EraLoc.Core.Models;
using EraLoc.Core.Text;
using EraLoc.Store;
using Xunit;

namespace EraLoc.Tests;

public sealed class P2SpanWidthAndSqlProgressTests
{
    [Fact]
    public void EraDisplayWidth_SpanAndGraphemeEdgeCases_MatchExpectedWidths()
    {
        Assert.Equal(0, EraDisplayWidth.GetWidth((string?)null));
        Assert.Equal(0, EraDisplayWidth.GetWidth(string.Empty));
        Assert.Equal(5, EraDisplayWidth.GetWidth("Hello"));
        Assert.Equal(4, EraDisplayWidth.GetWidth("\t"));
        Assert.Equal(0, EraDisplayWidth.GetWidth("\r\n"));
        Assert.Equal(6, EraDisplayWidth.GetWidth("日本語"));
        Assert.Equal(3, EraDisplayWidth.GetWidth("ｱｲｳ"));
        Assert.Equal(1, EraDisplayWidth.GetWidth("▶"));
        Assert.Equal(1, EraDisplayWidth.GetWidth("▅"));
        Assert.Equal(6, EraDisplayWidth.GetWidth("┌─┐"));
        Assert.Equal(1, EraDisplayWidth.GetWidth("e\u0301"));
        Assert.Equal(2, EraDisplayWidth.GetWidth("か\u3099"));
        Assert.Equal(2, EraDisplayWidth.GetWidth("☀\uFE0F"));
        Assert.Equal(1, EraDisplayWidth.GetWidth("☀\uFE0E"));
        Assert.Equal(2, EraDisplayWidth.GetWidth("👨\u200D👩\u200D👧"));

        // Warmup then assert zero heap allocation on typical Era line
        ReadOnlySpan<char> sample = "　[100] 調教を開始する ▶ マスター：あなた\tOK";
        int w1 = EraDisplayWidth.GetWidth(sample);
        long before = GC.GetAllocatedBytesForCurrentThread();
        int w2 = EraDisplayWidth.GetWidth(sample);
        long after = GC.GetAllocatedBytesForCurrentThread();

        Assert.Equal(w1, w2);
        Assert.Equal(0, after - before);
    }

    [Fact]
    public void SqliteStore_GetProgressByFileAndExportOverlayPack_WorkWithLeasedBatches()
    {
        string tmpDir = Path.Combine(Path.GetTempPath(), "eraloc_p2_test_" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(tmpDir);
        try
        {
            string dbPath = Path.Combine(tmpDir, "loc.db");
            using var store = new SqliteStore(dbPath);

            var h1 = EraTextUtils.ComputeTextHash("テキスト1");
            var h2 = EraTextUtils.ComputeTextHash("テキスト2");
            var h3 = EraTextUtils.ComputeTextHash("テキスト3");

            var bundle = new ExtractionBundle(
                Functions:
                [
                    new ExtractedFunction("F1", "ERB/A/F1.ERB", true, TranslationTier.L1_CoreSkeleton, 20),
                    new ExtractedFunction("F2", "ERB/B/F2.ERB", true, TranslationTier.L1_CoreSkeleton, 20)
                ],
                Items:
                [
                    new ExtractedItem(h1, "テキスト1", TranslationTier.L1_CoreSkeleton, TextStage.Pending, "", "ERB/A/F1.ERB", "F1", 1, 0, 5, "PRINTL", [], null),
                    new ExtractedItem(h2, "テキスト2", TranslationTier.L1_CoreSkeleton, TextStage.Pending, "", "ERB/A/F1.ERB", "F1", 2, 0, 5, "PRINTL", [], null),
                    new ExtractedItem(h3, "テキスト3", TranslationTier.L1_CoreSkeleton, TextStage.Pending, "", "ERB/B/F2.ERB", "F2", 1, 0, 5, "PRINTL", [], null)
                ]);

            store.SaveExtractionWithDiff(bundle);

            // Lease 1 item from ERB/A/F1.ERB
            var leased = store.LeaseNextIrBatch(
                TranslationTier.L1_CoreSkeleton,
                maxChars: 1000,
                maxEntries: 1,
                csvOnly: null,
                filePrefix: "ERB/A/",
                leaseSeconds: 600,
                itemMapper: (chunk, _) => chunk.Items.Select((it, idx) =>
                    new IrBatchItem($"S{idx}", it.Hash, it.Original, it.CommandKind, it.RelFile ?? "", it.FuncName ?? "")).ToList());
            Assert.NotNull(leased);

            // Translate h3
            store.CommitTranslations([new AgentCommitItem(h3, "文本3")]);

            var byFile = store.GetProgressByFile();
            Assert.Equal(2, byFile.Count);

            var f1 = byFile.Single(x => x.Path == "ERB/A/F1.ERB");
            Assert.Equal(2, f1.TotalUnique);
            Assert.Equal(2, f1.Pending);
            Assert.Equal(1, f1.Leased);
            Assert.Equal(0, f1.Translated);

            var f2 = byFile.Single(x => x.Path == "ERB/B/F2.ERB");
            Assert.Equal(1, f2.TotalUnique);
            Assert.Equal(0, f2.Pending);
            Assert.Equal(0, f2.Leased);
            Assert.Equal(1, f2.Translated);

            var pendingOnly = store.GetProgressByFile(onlyPending: true);
            Assert.Single(pendingOnly);
            Assert.Equal("ERB/A/F1.ERB", pendingOnly[0].Path);

            // ExportOverlayPack streaming check
            string overlayPath = Path.Combine(tmpDir, "overlay.json");
            int exported = store.ExportOverlayPack(overlayPath);
            Assert.Equal(1, exported);
            using var doc = JsonDocument.Parse(File.ReadAllText(overlayPath));
            Assert.Equal(2, doc.RootElement.GetProperty("schemaVersion").GetInt32());
            Assert.Equal(1, doc.RootElement.GetProperty("entryCount").GetInt32());
            Assert.Equal("文本3", doc.RootElement.GetProperty("globalStrings").GetProperty(h3).GetProperty("t").GetString());
        }
        finally
        {
            try { Directory.Delete(tmpDir, true); } catch { }
        }
    }
}
