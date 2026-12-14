using EraLoc.Core.Models;
using EraLoc.Emuera;
using MinorShift.Emuera.GameView;
using MinorShift.Emuera.Headless;
using Xunit;

namespace EraLoc.Tests;

public sealed class EmueraEmEnhancementTests
{
    [Fact]
    public void CsvExtractor_Extracts_ReplaceDisplayKeys_And_GameBaseExtendedFields()
    {
        using var tmp = new TestTempScope();
        string gameDir = tmp.CreateSubDir("game");
        string csvDir = Path.Combine(gameDir, "CSV");
        Directory.CreateDirectory(csvDir);

        File.WriteAllText(Path.Combine(csvDir, "_Replace.csv"), string.Join('\n',
            "お金の単位,円",
            "起動時簡略表示,ロード中…",
            "システムメニュー0,最初からはじめる",
            "システムメニュー1,ロードしてはじめる",
            "時間切れ表示,時間切れ",
            "文字色,255,255,255",
            "背景色,0,0,0"
        ));

        File.WriteAllText(Path.Combine(csvDir, "GameBase.csv"), string.Join('\n',
            "タイトル,テストゲーム",
            "作者,作者名",
            "ウィンドウタイトル,テストウィンドウ",
            "追加情報,ゲームの説明文です"
        ));

        var items = new AstExtractor().ExtractFromGame(gameDir).Items;

        Assert.Contains(items, x => x.CsvField == "_REPLACE:お金の単位" && x.Original == "円" && x.Tier == TranslationTier.L1_CoreSkeleton);
        Assert.Contains(items, x => x.CsvField == "_REPLACE:起動時簡略表示" && x.Original == "ロード中…");
        Assert.Contains(items, x => x.CsvField == "_REPLACE:システムメニュー0" && x.Original == "最初からはじめる");
        Assert.Contains(items, x => x.CsvField == "_REPLACE:システムメニュー1" && x.Original == "ロードしてはじめる");
        Assert.Contains(items, x => x.CsvField == "_REPLACE:時間切れ表示" && x.Original == "時間切れ");
        Assert.DoesNotContain(items, x => x.CsvField is "_REPLACE:文字色" or "_REPLACE:背景色");

        Assert.Contains(items, x => x.CsvField == "GAMEBASE:タイトル" && x.Original == "テストゲーム");
        Assert.Contains(items, x => x.CsvField == "GAMEBASE:作者" && x.Original == "作者名");
        Assert.Contains(items, x => x.CsvField == "GAMEBASE:ウィンドウタイトル" && x.Original == "テストウィンドウ");
        Assert.Contains(items, x => x.CsvField == "GAMEBASE:追加情報" && x.Original == "ゲームの説明文です");
    }

    [Fact]
    public void SourceWriteBack_Writes_ReplaceDisplayKeys_And_Preserves_ErdIdentifiers()
    {
        using var tmp = new TestTempScope();
        string gameDir = tmp.CreateSubDir("game");
        string outDir = tmp.CreateSubDir("out");
        string csvDir = Path.Combine(gameDir, "CSV");
        string erbDir = Path.Combine(gameDir, "ERB");
        Directory.CreateDirectory(csvDir);
        Directory.CreateDirectory(erbDir);

        File.WriteAllText(Path.Combine(csvDir, "_Replace.csv"), "システムメニュー0,最初からはじめる\n");
        File.WriteAllText(Path.Combine(erbDir, "CustomVar.erd"), "0,カスタム能力\n");

        var items = new AstExtractor().ExtractFromGame(gameDir).Items;
        var menuItem = Assert.Single(items, x => x.CsvField == "_REPLACE:システムメニュー0");

        var occurrences = new List<WriteBackOccurrence>
        {
            new(menuItem.RelFile, menuItem.LineNo, menuItem.SpanStart, menuItem.SpanEnd, menuItem.Original, "从头开始"),
            new("ERB/CustomVar.erd", 1, 2, 7, "カスタム能力", "自定义能力")
        };

        var report = new SourceWriteBack().ApplyToDirectory(
            gameDir,
            outDir,
            occurrences,
            new WriteBackOptions(PreserveCsvIdentifiers: true, CsvMode: CsvWriteBackMode.PreserveOriginal));

        Assert.Equal(1, report.AppliedOccurrences);
        Assert.Equal(1, report.PreservedCsvOccurrences);

        string writtenReplace = File.ReadAllText(Path.Combine(outDir, "CSV", "_Replace.csv"));
        Assert.Contains("システムメニュー0,从头开始", writtenReplace);

        string writtenErd = File.ReadAllText(Path.Combine(outDir, "ERB", "CustomVar.erd"));
        Assert.Contains("0,カスタム能力", writtenErd);
    }

    [Fact]
    public void AstExtractor_Extracts_And_WritesBack_ErhHeaderConstants()
    {
        using var tmp = new TestTempScope();
        string gameDir = tmp.CreateSubDir("game");
        string outDir = tmp.CreateSubDir("out");
        string erbDir = Path.Combine(gameDir, "ERB");
        Directory.CreateDirectory(erbDir);

        File.WriteAllText(Path.Combine(erbDir, "Header.erh"), string.Join('\n',
            "#DEFINE TITLE_MSG \"タイトルメッセージ\"",
            "#DIMS CONST MENU_A = \"選択肢A\", \"選択肢B\" ; comment",
            "#DIM COUNT_MAX = 10"
        ));

        var items = new AstExtractor().ExtractFromGame(gameDir).Items;

        var defItem = Assert.Single(items, x => x.CommandKind == "ERH_DEFINE" && x.Original == "タイトルメッセージ");
        var dimsA = Assert.Single(items, x => x.CommandKind == "ERH_DIMS" && x.Original == "選択肢A");
        var dimsB = Assert.Single(items, x => x.CommandKind == "ERH_DIMS" && x.Original == "選択肢B");

        var occurrences = new List<WriteBackOccurrence>
        {
            new(defItem.RelFile, defItem.LineNo, defItem.SpanStart, defItem.SpanEnd, defItem.Original, "标题消息"),
            new(dimsA.RelFile, dimsA.LineNo, dimsA.SpanStart, dimsA.SpanEnd, dimsA.Original, "选项A"),
            new(dimsB.RelFile, dimsB.LineNo, dimsB.SpanStart, dimsB.SpanEnd, dimsB.Original, "选项B")
        };

        var report = new SourceWriteBack().ApplyToDirectory(gameDir, outDir, occurrences);
        Assert.Equal(3, report.AppliedOccurrences);

        string writtenErh = File.ReadAllText(Path.Combine(outDir, "ERB", "Header.erh"));
        Assert.Contains("#DEFINE TITLE_MSG \"标题消息\"", writtenErh);
        Assert.Contains("#DIMS CONST MENU_A = \"选项A\", \"选项B\" ; comment", writtenErh);
    }

    [Fact]
    public void OverlayConsoleOutput_Translates_HtmlNodes_And_TitleAttribute()
    {
        var inner = new HeadlessRuntimeConsole();
        var map = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["説明ツールチップ"] = "说明提示框",
            ["決定ボタン"] = "确定按钮"
        };
        var overlay = new OverlayConsoleOutput(
            inner,
            s => map.TryGetValue(s, out string? tr) ? tr : s);

        overlay.PrintHtml("<button value='10' title='説明ツールチップ'>  決定ボタン  </button>", toPrintBuffer: false);

        string output = Assert.Single(inner.Lines);
        Assert.Equal("<button value='10' title='说明提示框'>  确定按钮  </button>", output);
    }
}
