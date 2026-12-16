using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using EraLoc.Core.Models;
using EraLoc.Host;
using EraLoc.Host.Translation;
using EraLoc.Store;
using Xunit;

namespace EraLoc.Tests;

[Collection("EmueraEngine")]
public class BuiltinGlossaryTests
{
    private static void WriteFile(string path, string content)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content, new UTF8Encoding(false));
    }

    private static JsonNode CallTool(McpServer server, int id, string toolName, object args)
    {
        string req = JsonSerializer.Serialize(new
        {
            jsonrpc = "2.0",
            id,
            method = "tools/call",
            @params = new { name = toolName, arguments = args }
        });
        return JsonNode.Parse(server.ProcessLine(req)!)!;
    }

    [Fact]
    public void BuiltinGlossary_LoadsEmbeddedDictionary_WithCleanedEntries()
    {
        Assert.True(BuiltinGlossary.ExactMap.Count >= 2500);
        Assert.Equal("阴道", BuiltinGlossary.ExactMap["ヴァギナ"]);
        Assert.Equal("Ｕ绝顶", BuiltinGlossary.ExactMap["Ｕ絶頂"]);
        Assert.Equal("快Ｃ加成", BuiltinGlossary.ExactMap["快Ｃボーナス"]);
        Assert.Equal("是", BuiltinGlossary.ExactMap["はい"]);
    }

    [Fact]
    public void Init_SeedsBuiltinGlossary_And_DoesNotOverwriteVerifiedOrCharaNames()
    {
        using var tmp = new TestTempScope("eraloc_builtin_glossary_");
        string root = tmp.Root;
        string csvDir = Path.Combine(root, "CSV");
        string erbDir = Path.Combine(root, "ERB");

        WriteFile(Path.Combine(csvDir, "ABL.csv"), "0,Ｃ感覚\n1,未登録の特殊能力\n");
        WriteFile(Path.Combine(csvDir, "Chara0.csv"), "番号,0\n名前,博麗霊夢\n呼び名,少女\n");
        WriteFile(Path.Combine(erbDir, "MAIN.ERB"), "@SYSTEM_TITLE\nPRINTBUTTON \"はい\", 0\nPRINTL 独自の台詞です\n");

        string dbPath = tmp.DbPath;

        using (var store = new SqliteStore(dbPath))
        {
            store.UpsertGlossaryEntries([new GlossaryEntry("ABL", "Ｃ感覚", "自定义Ｃ感", Verified: true)]);
        }

        var init = HostWorkflows.Init(root, dbPath, includeStats: true, seedBuiltinGlossary: true);
        Assert.True(init.Ok);
        Assert.NotNull(init.BuiltinGlossary);
        Assert.True(init.BuiltinGlossary!.TextsPreTranslated >= 2);

        using (var store = new SqliteStore(dbPath))
        {
            var ablGlossary = store.GetGlossaryEntries("ABL", onlyTranslated: false, limit: 50);
            var cSense = ablGlossary.Single(g => g.Original == "Ｃ感覚");
            Assert.Equal("自定义Ｃ感", cSense.Translation);
            Assert.True(cSense.Verified);

            var translated = store.QueryTexts(stage: TextStage.Translated, limit: 50).Items;
            Assert.Contains(translated, t => t.Original == "はい" && t.Translation == "是");
            Assert.Contains(translated, t => t.Original == "Ｃ感覚" && t.Translation == "Ｃ感觉");
            Assert.DoesNotContain(translated, t => t.Original == "少女");

            var pending = store.QueryTexts(stage: TextStage.Pending, limit: 50).Items;
            Assert.Contains(pending, t => t.Original == "未登録の特殊能力");
            Assert.Contains(pending, t => t.Original == "独自の台詞です");
            Assert.Contains(pending, t => t.Original == "少女");
        }
    }

    [Fact]
    public void Mcp_EralocGlossarySeed_SeedsUnseededDbOnDemand()
    {
        using var tmp = new TestTempScope("eraloc_mcp_glossary_seed_");
        string root = tmp.Root;
        WriteFile(Path.Combine(root, "CSV", "TALENT.csv"), "0,処女\n");
        WriteFile(Path.Combine(root, "ERB", "MAIN.ERB"), "@SYSTEM_TITLE\nPRINTBUTTON \"戻る\", 0\n");

        string dbPath = tmp.DbPath;
        var server = new McpServer(dbPath);

        var initResp = CallTool(server, 1, "eraloc_init", new { gameDir = root, dbPath, seedBuiltinGlossary = false });
        Assert.False(initResp["result"]!["isError"]!.GetValue<bool>());

        using (var store = new SqliteStore(dbPath))
        {
            Assert.Equal(2, store.QueryTexts(stage: TextStage.Pending, limit: 20).Items.Count);
        }

        var seedResp = CallTool(server, 2, "eraloc_glossary_seed", new { dbPath, includeErbExact = true });
        Assert.False(seedResp["result"]!["isError"]!.GetValue<bool>());
        var seedPayload = JsonNode.Parse(seedResp["result"]!["content"]![0]!["text"]!.GetValue<string>())!;
        Assert.True(seedPayload["ok"]!.GetValue<bool>());
        Assert.Equal(1, seedPayload["report"]!["GlossaryUpdated"]!.GetValue<int>());
        Assert.Equal(2, seedPayload["report"]!["TextsPreTranslated"]!.GetValue<int>());
    }

    [Fact]
    public void Init_SyncsCustomAndCharaGlossaryEntriesToPending_SoLeaseSkipsKnownTerms()
    {
        using var tmp = new TestTempScope("eraloc_custom_glossary_sync_");
        string root = tmp.Root;
        WriteFile(Path.Combine(root, "CSV", "TALENT.csv"), "0,魔眼\n1,未登録素質\n");
        WriteFile(Path.Combine(root, "CSV", "Chara2.csv"), "番号,2\n名前,アルトリア\n");
        WriteFile(Path.Combine(root, "ERB", "MAIN.ERB"), "@SYSTEM_TITLE\nPRINTL テスト台詞\n");

        string dbPath = tmp.DbPath;
        using (var store = new SqliteStore(dbPath))
        {
            store.UpsertGlossaryEntries([
                new GlossaryEntry("TALENT", "魔眼", "魔眼", Verified: true),
                new GlossaryEntry("CHARA", "アルトリア", "阿尔托莉雅", Verified: true)
            ]);
        }

        var init = HostWorkflows.Init(root, dbPath, includeStats: true, seedBuiltinGlossary: true);
        Assert.True(init.Ok);

        using (var store = new SqliteStore(dbPath))
        {
            var pending = store.QueryTexts(stage: TextStage.Pending, limit: 50).Items;
            Assert.DoesNotContain(pending, t => t.Original == "魔眼");
            Assert.DoesNotContain(pending, t => t.Original == "アルトリア");
            Assert.Contains(pending, t => t.Original == "未登録素質");

            var verified = store.QueryTexts(stage: TextStage.Verified, limit: 50).Items;
            Assert.Contains(verified, t => t.Original == "魔眼" && t.Translation == "魔眼");
            Assert.Contains(verified, t => t.Original == "アルトリア" && t.Translation == "阿尔托莉雅");
        }
    }
}
