using EraLoc.Core.Models;
using EraLoc.Core.Text;
using EraLoc.Core.Validation;
using EraLoc.Store;
using Xunit;

namespace EraLoc.Tests;

public class PerformanceOptimizationTests
{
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
