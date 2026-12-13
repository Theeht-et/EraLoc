using Xunit;
using EraTrans.Core.Models;
using EraTrans.Core.Overlay;
using EraTrans.Emuera;
using EraTrans.Store;
using MinorShift.Emuera.Headless;

namespace EraTrans.v2.Tests;

[Collection("EmueraEngine")]
public class P2EvolutionAndSafetyTests
{
    [Fact]
    public void SaveExtractionWithDiff_ReportsAddedPreservedObsoleteAndTmCandidates()
    {
        string dbPath = Path.Combine(Path.GetTempPath(), $"eratrans_p2_tm_{Guid.NewGuid():N}.db");
        try
        {
            using var store = new SqliteStore(dbPath);

            var hKeep = AstExtractor.ComputeTextHash("おはようございます");
            var hOld = AstExtractor.ComputeTextHash("今日もいい天気ですね。");
            var hRemoved = AstExtractor.ComputeTextHash("これは削除される行です");

            var bundle1 = new ExtractionBundle(
                Functions: [new ExtractedFunction("MAIN", "ERB/MAIN.ERB", true, TranslationTier.L1_CoreSkeleton, 10)],
                Items:
                [
                    new ExtractedItem(hKeep, "おはようございます", TranslationTier.L1_CoreSkeleton, TextStage.Pending, "", "ERB/MAIN.ERB", "MAIN", 2, 7, 17, "PRINTL", [], null),
                    new ExtractedItem(hOld, "今日もいい天気ですね。", TranslationTier.L1_CoreSkeleton, TextStage.Pending, "", "ERB/MAIN.ERB", "MAIN", 3, 7, 18, "PRINTL", [], null),
                    new ExtractedItem(hRemoved, "これは削除される行です", TranslationTier.L1_CoreSkeleton, TextStage.Pending, "", "ERB/MAIN.ERB", "MAIN", 4, 7, 19, "PRINTL", [], null)
                ]);

            var diff1 = store.SaveExtractionWithDiff(bundle1);
            Assert.Equal(3, diff1.AddedCount);
            Assert.Equal(0, diff1.ObsoleteCount);

            store.UpdateText(hKeep, "早上好", TextStage.Verified);
            store.UpdateText(hOld, "今天天气也真好啊。", TextStage.Translated);

            var hPunctChanged = AstExtractor.ComputeTextHash("今日もいい天気ですね！");
            var hBrandNew = AstExtractor.ComputeTextHash("まったく新しい文章");

            var bundle2 = new ExtractionBundle(
                Functions: [new ExtractedFunction("MAIN", "ERB/MAIN.ERB", true, TranslationTier.L1_CoreSkeleton, 12)],
                Items:
                [
                    new ExtractedItem(hKeep, "おはようございます", TranslationTier.L1_CoreSkeleton, TextStage.Pending, "", "ERB/MAIN.ERB", "MAIN", 2, 7, 17, "PRINTL", [], null),
                    new ExtractedItem(hPunctChanged, "今日もいい天気ですね！", TranslationTier.L1_CoreSkeleton, TextStage.Pending, "", "ERB/MAIN.ERB", "MAIN", 3, 7, 18, "PRINTL", [], null),
                    new ExtractedItem(hBrandNew, "まったく新しい文章", TranslationTier.L1_CoreSkeleton, TextStage.Pending, "", "ERB/MAIN.ERB", "MAIN", 5, 7, 16, "PRINTL", [], null)
                ]);

            var diff2 = store.SaveExtractionWithDiff(bundle2);
            Assert.Equal(2, diff2.AddedCount);
            Assert.Equal(1, diff2.PreservedTranslatedCount);
            Assert.Equal(0, diff2.PreservedPendingCount);
            Assert.Equal(2, diff2.ObsoleteCount); // hOld and hRemoved no longer have occurrences
            Assert.True(diff2.TmMatchedCount >= 1);

            var tm = diff2.TmCandidates.FirstOrDefault(c => c.TextHash == hPunctChanged);
            Assert.NotNull(tm);
            Assert.Equal("今天天气也真好啊。", tm.MatchedTranslation);
            Assert.True(tm.Similarity >= 0.90);
        }
        finally
        {
            if (File.Exists(dbPath)) File.Delete(dbPath);
        }
    }

    [Fact]
    public void AstExtractor_LocksCrossFileLogicKeyStringsInPrintButtonAndComparisons()
    {
        string gameDir = Path.Combine(Path.GetTempPath(), $"eratrans_p2_safety_{Guid.NewGuid():N}");
        Directory.CreateDirectory(Path.Combine(gameDir, "CSV"));
        Directory.CreateDirectory(Path.Combine(gameDir, "ERB"));

        try
        {
            File.WriteAllText(Path.Combine(gameDir, "CSV", "GAMEBASE.CSV"), "タイトル,SafetyTest\nコード,1\n");
            File.WriteAllText(Path.Combine(gameDir, "ERB", "UI.ERB"), """
                @SYSTEM_TITLE
                PRINTBUTTON "はい", "はい"
                PRINTL いいえ
                PRINTBUTTON "攻撃する", "ATTACK"
                PRINTL こんにちは
                RETURN
                """);
            File.WriteAllText(Path.Combine(gameDir, "ERB", "LOGIC.ERB"), """
                @CHECK_CHOICE
                SELECTCASE RESULTS
                CASE "はい", "ATTACK"
                    PRINTL 選択されました
                ENDSELECT
                IF ARGS == "いいえ"
                    PRINTL キャンセル
                ENDIF
                RETURN
                """);

            var bundle = new AstExtractor().ExtractFromGame(gameDir);

            var yesItem = bundle.Items.First(i => i.Original == "はい");
            var noItem = bundle.Items.First(i => i.Original == "いいえ");
            var safeBtn = bundle.Items.First(i => i.Original == "攻撃する");
            var safePrint = bundle.Items.First(i => i.Original == "こんにちは");

            Assert.Equal(TextStage.Ignored, yesItem.Stage);
            Assert.Equal(TextStage.Ignored, noItem.Stage);
            Assert.Equal(TextStage.Pending, safeBtn.Stage);
            Assert.Equal(TextStage.Pending, safePrint.Stage);
            Assert.NotNull(bundle.Diagnostics);
            Assert.True(bundle.Diagnostics!.LogicKeyLockedCount >= 2);
        }
        finally
        {
            if (Directory.Exists(gameDir)) Directory.Delete(gameDir, recursive: true);
        }
    }

    [Fact]
    public void HeadlessRuntimeSession_AppliesI18nOverlayToOutputAndButtons()
    {
        string gameDir = Path.Combine(Path.GetTempPath(), $"eratrans_p2_overlay_{Guid.NewGuid():N}");
        Directory.CreateDirectory(Path.Combine(gameDir, "CSV"));
        Directory.CreateDirectory(Path.Combine(gameDir, "ERB"));

        try
        {
            File.WriteAllText(Path.Combine(gameDir, "CSV", "GAMEBASE.CSV"), "タイトル,OverlayTest\nコード,1\n");
            File.WriteAllText(Path.Combine(gameDir, "ERB", "TITLE.ERB"), """
                @SYSTEM_TITLE
                PRINTL ようこそテストへ
                PRINTBUTTON "[100] ゲーム開始", 100
                INPUT
                QUIT
                """);

            string overlayJson = """
                {
                  "format": "eratrans-runtime-overlay",
                  "globalStrings": {
                    "h1": { "o": "ようこそテストへ", "t": "欢迎来到测试" },
                    "h2": { "o": "[100] ゲーム開始", "t": "[100] 开始游戏" }
                  }
                }
                """;
            var overlay = I18nOverlay.LoadFromJson(overlayJson);

            using var session = new HeadlessRuntimeSession();
            Assert.True(session.Initialize(gameDir, overlay.Translate));
            var step = session.BeginTitle();

            Assert.Empty(step.Errors);
            Assert.Contains("欢迎来到测试", step.OutputLines);
            Assert.Contains(step.Buttons, b => b.Text == "[100] 开始游戏" && b.Value == "100");
        }
        finally
        {
            if (Directory.Exists(gameDir)) Directory.Delete(gameDir, recursive: true);
        }
    }
}
