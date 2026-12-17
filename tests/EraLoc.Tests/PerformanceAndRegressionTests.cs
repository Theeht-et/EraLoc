using System.Text;
using System.Text.Json;
using EraLoc.Core.Models;
using EraLoc.Core.Text;
using EraLoc.Core.Validation;
using EraLoc.Emuera;
using EraLoc.Store;
using Xunit;

namespace EraLoc.Tests;

public sealed class PerformanceAndRegressionTests
{
    static PerformanceAndRegressionTests()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
    }

    [Fact]
    public void ReadGameText_DetectsUtf8Bom_Utf8_Utf16_AndCp932WithoutExceptions()
    {
        string dir = Path.Combine(Path.GetTempPath(), $"eraloc_enc_{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            const string sample = "PRINTL 恋慕と体力";

            string pUtf8Bom = Path.Combine(dir, "utf8bom.erb");
            File.WriteAllText(pUtf8Bom, sample, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));

            string pUtf8 = Path.Combine(dir, "utf8.erb");
            File.WriteAllText(pUtf8, sample, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));

            string pUtf16Le = Path.Combine(dir, "utf16le.erb");
            File.WriteAllText(pUtf16Le, sample, new UnicodeEncoding(bigEndian: false, byteOrderMark: true));

            string pUtf16Be = Path.Combine(dir, "utf16be.erb");
            File.WriteAllText(pUtf16Be, sample, new UnicodeEncoding(bigEndian: true, byteOrderMark: true));

            string pCp932 = Path.Combine(dir, "cp932.erb");
            File.WriteAllBytes(pCp932, Encoding.GetEncoding(932).GetBytes(sample));

            Assert.Equal(sample, EraTextUtils.ReadGameText(pUtf8Bom));
            Assert.Equal(sample, EraTextUtils.ReadGameText(pUtf8));
            Assert.Equal(sample, EraTextUtils.ReadGameText(pUtf16Le));
            Assert.Equal(sample, EraTextUtils.ReadGameText(pUtf16Be));
            Assert.Equal(sample, EraTextUtils.ReadGameText(pCp932));
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void SourceWriteBack_ParallelCopyAndPatch_PreservesWarningsAndPreloadedLinkage()
    {
        string root = Path.Combine(Path.GetTempPath(), $"eraloc_wb_p1_{Guid.NewGuid():N}");
        string gameDir = Path.Combine(root, "game");
        string outDir = Path.Combine(root, "out");
        Directory.CreateDirectory(Path.Combine(gameDir, "CSV"));
        Directory.CreateDirectory(Path.Combine(gameDir, "ERB"));

        try
        {
            var cp932 = Encoding.GetEncoding(932);
            File.WriteAllBytes(Path.Combine(gameDir, "CSV", "Talent.csv"), cp932.GetBytes("0,恋慕\n"));

            var occurrences = new List<WriteBackOccurrence>
            {
                new(RelFile: "CSV/Talent.csv", LineNo: 1, SpanStart: 2, SpanEnd: 4, Original: "恋慕", Translation: "爱慕")
            };
            for (int i = 0; i < 20; i++)
            {
                string rel = $"ERB/F_{i}.ERB";
                string orig = $"メッセージ{i}";
                string content = $"@F_{i}\n\tPRINTL {orig}\n\tIF TALENT:恋慕\n\tENDIF\nRETURN 0\n";
                File.WriteAllBytes(Path.Combine(gameDir, rel), cp932.GetBytes(content));

                occurrences.Add(new WriteBackOccurrence(
                    RelFile: rel,
                    LineNo: 2,
                    SpanStart: 8,
                    SpanEnd: 8 + orig.Length,
                    Original: orig,
                    Translation: $"消息{i}"));
            }

            // Include a missing-file occurrence to verify concurrent skipped/warning aggregation
            occurrences.Add(new WriteBackOccurrence(
                RelFile: "ERB/MISSING.ERB",
                LineNo: 1,
                SpanStart: 0,
                SpanEnd: 3,
                Original: "abc",
                Translation: "def"));

            var report = new SourceWriteBack().ApplyToDirectory(gameDir, outDir, occurrences);

            Assert.Equal(21, report.CopiedFiles);
            Assert.Equal(21, report.AppliedOccurrences);
            Assert.Equal(1, report.SkippedOccurrences);
            Assert.NotNull(report.SkippedItems);
            Assert.Single(report.SkippedItems);
            Assert.Equal("FILE_NOT_FOUND", report.SkippedItems[0].Reason);
            Assert.Equal(20, report.LoweredErbSubscripts);

            string patched0 = EraTextUtils.ReadGameText(Path.Combine(outDir, "ERB", "F_0.ERB"));
            Assert.Contains("PRINTL 消息0", patched0);
            Assert.Contains("TALENT:0", patched0);
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch { }
        }
    }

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

    [Fact]
    public void CompiledGlossaryIndex_MatchesDirectCheck_AndSupportsUpdateOrAdd()
    {
        var hints = new List<GlossaryHint>
        {
            new("EXP", "経験", "经验"),
            new("EXP", "絶頂経験", "绝顶经验"),
            new("BASE", "気力", "精力"),
            new("TALENT", "キス", "亲吻"), // 2-char all-kana should be filtered out
        };

        var index = TranslationLinter.CompileGlossaryIndex(hints);
        Assert.Equal(3, index.Count);

        const string orig = "絶頂経験が増えた。";
        const string badTrans = "经验增加了。";
        var direct = TranslationLinter.CheckGlossaryConsistency(orig, badTrans, hints, "PRINTL", "h1");
        var indexed = TranslationLinter.CheckGlossaryConsistency(orig, badTrans, index, "PRINTL", "h1");

        Assert.Single(direct);
        Assert.Single(indexed);
        Assert.Equal(direct[0].Code, indexed[0].Code);
        Assert.Equal(direct[0].Message, indexed[0].Message);

        // Update existing glossary translation in-place and add a new term
        index.UpdateOrAdd("絶頂経験", "高潮经验");
        index.UpdateOrAdd("魔力", "魔力值");
        Assert.Equal(4, index.Count);

        var afterUpdate = TranslationLinter.CheckGlossaryConsistency(
            "絶頂経験と魔力が増えた。",
            "高潮经验增加了。",
            index,
            "PRINTL",
            "h2");
        Assert.Single(afterUpdate);
        Assert.Contains("魔力", afterUpdate[0].Message);
    }

    [Fact]
    public void SaveExtractionWithDiff_InvertedBigramTm_MatchesFuzzyAndRespectsPlaceholderSig()
    {
        string dbPath = Path.Combine(Path.GetTempPath(), $"eraloc_tm_perf_{Guid.NewGuid():N}.db");
        try
        {
            using var store = new SqliteStore(dbPath);

            string baseOrig = "マスターの体力が限界まで回復した。";
            string baseHash = EraTextUtils.ComputeTextHash(baseOrig);
            string baseSig = EraTextUtils.ExtractPlaceholderSignature(baseOrig);

            string phOrig = "マスターの体力が%CALLNAME:TARGET%によって回復した。";
            string phHash = EraTextUtils.ComputeTextHash(phOrig);
            string phSig = EraTextUtils.ExtractPlaceholderSignature(phOrig);

            var seed = new List<ExtractedItem>
            {
                new(baseHash, baseOrig, TranslationTier.L2_ReachableGameplay, TextStage.Pending, baseSig,
                    "ERB/A.ERB", "@A", 1, 0, baseOrig.Length, "PRINTL", Array.Empty<string>(), null),
                new(phHash, phOrig, TranslationTier.L2_ReachableGameplay, TextStage.Pending, phSig,
                    "ERB/A.ERB", "@A", 2, 0, phOrig.Length, "PRINTL", Array.Empty<string>(), null),
            };
            store.SaveExtraction(new ExtractionBundle(Array.Empty<ExtractedFunction>(), seed));
            store.CommitTranslations(
                new[]
                {
                    new AgentCommitItem(baseHash, "御主的体力已恢复到极限。", TextStage.Translated),
                    new AgentCommitItem(phHash, "御主的体力被%CALLNAME:TARGET%恢复了。", TextStage.Translated),
                },
                strict: false,
                checkGlossary: false);

            // Fuzzy variation of baseOrig (no placeholders) + another with mismatched placeholder
            string fuzzyOrig = "マスターの体力が限界まで回復した！";
            string fuzzyHash = EraTextUtils.ComputeTextHash(fuzzyOrig);

            string mismatchOrig = "マスターの体力が%NAME:MASTER%によって回復した！";
            string mismatchHash = EraTextUtils.ComputeTextHash(mismatchOrig);
            string mismatchSig = EraTextUtils.ExtractPlaceholderSignature(mismatchOrig);

            var next = new List<ExtractedItem>(seed)
            {
                new(fuzzyHash, fuzzyOrig, TranslationTier.L2_ReachableGameplay, TextStage.Pending, baseSig,
                    "ERB/B.ERB", "@B", 1, 0, fuzzyOrig.Length, "PRINTL", Array.Empty<string>(), null),
                new(mismatchHash, mismatchOrig, TranslationTier.L2_ReachableGameplay, TextStage.Pending, mismatchSig,
                    "ERB/B.ERB", "@B", 2, 0, mismatchOrig.Length, "PRINTL", Array.Empty<string>(), null),
            };

            var diff = store.SaveExtractionWithDiff(new ExtractionBundle(Array.Empty<ExtractedFunction>(), next), includeTm: true);

            Assert.Equal(1, diff.TmMatchedCount);
            Assert.Single(diff.TmCandidates);
            Assert.Equal(fuzzyHash, diff.TmCandidates[0].TextHash);
            Assert.True(diff.TmCandidates[0].Similarity >= 0.72);
        }
        finally
        {
            try { File.Delete(dbPath); } catch { }
        }
    }
}
