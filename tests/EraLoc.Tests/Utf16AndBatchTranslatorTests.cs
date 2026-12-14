using EraLoc.Host;
using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using EraLoc.Core.Models;
using EraLoc.Emuera;
using EraLoc.Host.Translation;
using EraLoc.Store;
using Xunit;

namespace EraLoc.Tests;

[Collection("EmueraEngine")]
public sealed class Utf16AndBatchTranslatorTests
{
    private sealed class ScriptedLlmClient : ILlmClient
    {
        private readonly Func<string, string, int, string> _handler;
        private int _callCount;
        public int CallCount => _callCount;
        public ConcurrentQueue<(string System, string User)> Calls { get; } = new();

        public ScriptedLlmClient(Func<string, string, int, string> handler)
        {
            _handler = handler;
        }

        public Task<string> CompleteAsync(string systemPrompt, string userPrompt, CancellationToken ct = default)
        {
            int idx = Interlocked.Increment(ref _callCount);
            Calls.Enqueue((systemPrompt, userPrompt));
            return Task.FromResult(_handler(systemPrompt, userPrompt, idx));
        }
    }

    [Fact]
    public void Utf16LeBom_ErbFile_ExtractsWritesBackAndReparsesCleanly()
    {
        string root = Path.Combine(Path.GetTempPath(), $"era_utf16_src_{Guid.NewGuid():N}");
        string outDir = Path.Combine(Path.GetTempPath(), $"era_utf16_out_{Guid.NewGuid():N}");
        string erbDir = Path.Combine(root, "ERB", "SYSTEM");
        string csvDir = Path.Combine(root, "CSV");
        Directory.CreateDirectory(erbDir);
        Directory.CreateDirectory(csvDir);

        string erbPath = Path.Combine(erbDir, "SYSTEM_UTF16.ERB");
        var utf16LeBom = new UnicodeEncoding(bigEndian: false, byteOrderMark: true);
        File.WriteAllText(erbPath, """
            @EVENTFIRST
            PRINTFORML こんにちは、%CALLNAME:MASTER%！
            PRINTW UTF16テスト完了
            """, utf16LeBom);
        File.WriteAllText(Path.Combine(csvDir, "Abl.csv"), "0,体力\n", utf16LeBom);
        string dbPath = Path.Combine(root, "eraloc.db");

        try
        {
            var extractor = new AstExtractor();
            var bundle = extractor.ExtractFromGame(root);
            Assert.Contains(bundle.Items, i => i.Original == "こんにちは、%CALLNAME:MASTER%！");
            Assert.Contains(bundle.Items, i => i.Original == "UTF16テスト完了");

            using var store = new SqliteStore(dbPath);
            store.SaveExtraction(bundle);

            var chunk = store.GetNextWorkChunk(TranslationTier.L1_CoreSkeleton)!;
            var commits = chunk.Items.Select(i => i.Original switch
            {
                "こんにちは、%CALLNAME:MASTER%！" => new AgentCommitItem(i.Hash, "你好，%CALLNAME:MASTER%！"),
                "UTF16テスト完了" => new AgentCommitItem(i.Hash, "UTF16测试完成"),
                _ => new AgentCommitItem(i.Hash, "体力值")
            }).ToList();

            var commitReport = store.CommitTranslations(commits, strict: true);
            Assert.Equal(0, commitReport.RejectedCount);

            var wbReport = new SourceWriteBack().ApplyToDirectory(root, outDir, store.GetWriteBackOccurrences());
            Assert.Equal(0, wbReport.SkippedOccurrences);
            Assert.Empty(wbReport.Warnings);
            Assert.True(wbReport.AppliedOccurrences >= 2);

            string patchedPath = Path.Combine(outDir, "ERB", "SYSTEM", "SYSTEM_UTF16.ERB");
            string patchedText = File.ReadAllText(patchedPath, Encoding.UTF8);
            Assert.DoesNotContain('\0', patchedText);
            Assert.Contains("你好，%CALLNAME:MASTER%！", patchedText);
            Assert.Contains("UTF16测试完成", patchedText);

            var reparse = extractor.ExtractFromGame(outDir);
            Assert.Equal(bundle.Functions.Count, reparse.Functions.Count);
            Assert.Equal(bundle.Items.Count, reparse.Items.Count);
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
            if (Directory.Exists(outDir)) Directory.Delete(outDir, recursive: true);
        }
    }

    [Fact]
    public async Task BatchTranslator_GlossaryHintsAndAutoRepairRetry_Succeeds()
    {
        string root = Path.Combine(Path.GetTempPath(), $"era_bt_src_{Guid.NewGuid():N}");
        string erbDir = Path.Combine(root, "ERB", "SYSTEM");
        string csvDir = Path.Combine(root, "CSV");
        Directory.CreateDirectory(erbDir);
        Directory.CreateDirectory(csvDir);

        File.WriteAllText(Path.Combine(erbDir, "MAIN.ERB"), """
            @EVENTFIRST
            PRINTFORML %CALLNAME:MASTER%の体力が回復した
            PRINTW ニューゲーム開始
            """);
        File.WriteAllText(Path.Combine(csvDir, "Abl.csv"), "0,体力\n");
        string dbPath = Path.Combine(root, "eraloc.db");

        try
        {
            var bundle = new AstExtractor().ExtractFromGame(root);
            using var store = new SqliteStore(dbPath);
            store.SaveExtraction(bundle);
            store.UpsertGlossaryEntries([new GlossaryEntry("ABL", "体力", "体力值", Verified: true)]);

            string? hpId = null;
            var llm = new ScriptedLlmClient((_, userPrompt, callIdx) =>
            {
                if (callIdx == 1)
                {
                    Assert.Contains("[GLOSSARY]", userPrompt);
                    Assert.Contains("体力=体力值", userPrompt);
                    var entries = ExtractIrEntries(userPrompt);
                    hpId = entries.Single(e => e.Original.Contains("%CALLNAME:MASTER%")).Id;
                    string startId = entries.Single(e => e.Original == "ニューゲーム開始").Id;

                    // Intentionally drop %CALLNAME:MASTER% on hpItem to trigger automatic repair retry
                    var firstPass = new Dictionary<string, string>
                    {
                        [hpId] = "主人的体力值恢复了",
                        [startId] = "开始新游戏"
                    };
                    return $"```json\n{JsonSerializer.Serialize(firstPass)}\n```";
                }

                // Second call is the automatic repair call using short ID
                Assert.Contains("Placeholder mismatch", userPrompt);
                Assert.Contains(hpId!, userPrompt);
                var repaired = new Dictionary<string, string>
                {
                    [hpId!] = "%CALLNAME:MASTER%的体力值恢复了"
                };
                return JsonSerializer.Serialize(repaired);
            });

            var translator = new BatchTranslator(store, llm);
            var report = await translator.RunAsync(new BatchTranslateOptions(
                Tier: TranslationTier.L1_CoreSkeleton,
                MaxChunks: 1,
                CsvFirst: false));

            Assert.False(report.DryRun);
            Assert.False(report.StoppedDueToZeroProgress);
            Assert.Equal(1, report.ChunksProcessed);
            Assert.Equal(1, report.RetriedCount);
            Assert.Equal(1, report.RepairedCount);
            Assert.Equal(0, report.RejectedCount);
            Assert.True(report.AcceptedCount >= 2);
            Assert.Equal(2, llm.CallCount);
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task BatchTranslator_CsvFirstPhase_TranslatesCsvAndInjectsGlossaryHintsIntoErb()
    {
        string root = Path.Combine(Path.GetTempPath(), $"era_bt_csv_{Guid.NewGuid():N}");
        string erbDir = Path.Combine(root, "ERB", "SYSTEM");
        string csvDir = Path.Combine(root, "CSV");
        Directory.CreateDirectory(erbDir);
        Directory.CreateDirectory(csvDir);

        File.WriteAllText(Path.Combine(erbDir, "MAIN.ERB"), """
            @EVENTFIRST
            PRINTFORML %CALLNAME:MASTER%の体力が回復した
            """);
        File.WriteAllText(Path.Combine(csvDir, "Abl.csv"), "0,体力\n");
        string dbPath = Path.Combine(root, "eraloc.db");

        try
        {
            var bundle = new AstExtractor().ExtractFromGame(root);
            using var store = new SqliteStore(dbPath);
            store.SaveExtraction(bundle);

            var progressPhases = new List<string>();
            var llm = new ScriptedLlmClient((_, userPrompt, callIdx) =>
            {
                var entries = ExtractIrEntries(userPrompt);
                if (callIdx == 1)
                {
                    Assert.Contains("CSV/Abl.csv", userPrompt);
                    string csvId = entries.Single().Id;
                    return JsonSerializer.Serialize(new Dictionary<string, string>
                    {
                        [csvId] = "体力值"
                    });
                }

                // Phase 2 ERB chunk must automatically receive the CSV translation as a [GLOSSARY] hint!
                Assert.Contains("ERB/SYSTEM/MAIN.ERB", userPrompt);
                Assert.Contains("[GLOSSARY]", userPrompt);
                Assert.Contains("体力=体力值", userPrompt);

                string erbId = entries.Single().Id;
                return JsonSerializer.Serialize(new Dictionary<string, string>
                {
                    [erbId] = "%CALLNAME:MASTER%的体力值恢复了"
                });
            });

            var translator = new BatchTranslator(store, llm);
            var report = await translator.RunAsync(
                new BatchTranslateOptions(Tier: TranslationTier.L1_CoreSkeleton, CsvFirst: true),
                onProgress: p => progressPhases.Add(p.Phase));

            Assert.Equal(2, report.ChunksProcessed);
            Assert.Equal(2, report.AcceptedCount);
            Assert.Equal(0, report.RejectedCount);
            Assert.Equal(["CSV-Glossary", "ERB"], progressPhases);
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task BatchTranslator_ConcurrentWorkers_ProcessWithoutDuplicateDispatch()
    {
        string root = Path.Combine(Path.GetTempPath(), $"era_bt_conc_{Guid.NewGuid():N}");
        string erbDir = Path.Combine(root, "ERB", "SYSTEM");
        Directory.CreateDirectory(erbDir);

        File.WriteAllText(Path.Combine(erbDir, "MAIN.ERB"), """
            @EVENTFIRST
            PRINTW メッセージ一
            PRINTW メッセージ二
            PRINTW メッセージ三
            PRINTW メッセージ四
            """);
        string dbPath = Path.Combine(root, "eraloc.db");

        try
        {
            var bundle = new AstExtractor().ExtractFromGame(root);
            using var store = new SqliteStore(dbPath);
            store.SaveExtraction(bundle);

            var seenOriginals = new ConcurrentDictionary<string, int>(StringComparer.Ordinal);
            var llm = new ScriptedLlmClient((_, userPrompt, _) =>
            {
                Thread.Sleep(20);
                var entries = ExtractIrEntries(userPrompt);
                var outDict = new Dictionary<string, string>();
                foreach (var (id, orig) in entries)
                {
                    seenOriginals.AddOrUpdate(orig, 1, (_, c) => c + 1);
                    outDict[id] = $"已译_{orig}";
                }
                return JsonSerializer.Serialize(outDict);
            });

            var translator = new BatchTranslator(store, llm);
            var report = await translator.RunAsync(new BatchTranslateOptions(
                Tier: TranslationTier.L1_CoreSkeleton,
                MaxEntries: 1,
                Concurrency: 3,
                CsvFirst: false));

            Assert.Equal(3, report.ConcurrencyUsed);
            Assert.Equal(4, report.ChunksProcessed);
            Assert.Equal(4, report.AcceptedCount);
            Assert.False(report.StoppedDueToZeroProgress);
            Assert.Equal(4, seenOriginals.Count);
            Assert.All(seenOriginals.Values, count => Assert.Equal(1, count));
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task BatchTranslator_ZeroProgressGuard_StopsCleanly()
    {
        string root = Path.Combine(Path.GetTempPath(), $"era_bt_zero_{Guid.NewGuid():N}");
        string erbDir = Path.Combine(root, "ERB", "SYSTEM");
        Directory.CreateDirectory(erbDir);

        File.WriteAllText(Path.Combine(erbDir, "MAIN.ERB"), """
            @EVENTFIRST
            PRINTW テストメッセージ
            """);
        string dbPath = Path.Combine(root, "eraloc.db");

        try
        {
            var bundle = new AstExtractor().ExtractFromGame(root);
            using var store = new SqliteStore(dbPath);
            store.SaveExtraction(bundle);

            var llm = new ScriptedLlmClient((_, _, _) => "not valid json at all");
            var translator = new BatchTranslator(store, llm);

            var report = await translator.RunAsync(new BatchTranslateOptions(
                Tier: TranslationTier.L1_CoreSkeleton,
                MaxChunks: 5));

            Assert.True(report.StoppedDueToZeroProgress);
            Assert.Equal(1, report.ChunksProcessed);
            Assert.Equal(0, report.AcceptedCount);
            Assert.Equal(1, llm.CallCount);
            Assert.Empty(store.ListIrBatches(status: "leased"));
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task BatchTranslator_DryRun_GeneratesPromptsWithoutLlm()
    {
        string root = Path.Combine(Path.GetTempPath(), $"era_bt_dry_{Guid.NewGuid():N}");
        string erbDir = Path.Combine(root, "ERB", "SYSTEM");
        Directory.CreateDirectory(erbDir);

        File.WriteAllText(Path.Combine(erbDir, "MAIN.ERB"), """
            @EVENTFIRST
            PRINTW ドライランテスト
            """);
        string dbPath = Path.Combine(root, "eraloc.db");

        try
        {
            var bundle = new AstExtractor().ExtractFromGame(root);
            using var store = new SqliteStore(dbPath);
            store.SaveExtraction(bundle);

            var translator = new BatchTranslator(store, llmClient: null);
            var report = await translator.RunAsync(new BatchTranslateOptions(
                Tier: TranslationTier.L1_CoreSkeleton,
                DryRun: true));

            Assert.True(report.DryRun);
            Assert.Equal(1, report.ChunksProcessed);
            Assert.Equal(1, report.ItemsAttempted);
            Assert.Equal(0, report.AcceptedCount);
            Assert.False(string.IsNullOrWhiteSpace(report.SampleSystemPrompt));
            Assert.Contains("ドライランテスト", report.SampleUserPrompt);
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void McpServer_AutoTranslate_DryRun_SharesPrunedIrPipelineWithoutMutatingLeases()
    {
        string root = Path.Combine(Path.GetTempPath(), $"era_mcp_auto_{Guid.NewGuid():N}");
        string erbDir = Path.Combine(root, "ERB", "SYSTEM");
        Directory.CreateDirectory(erbDir);
        File.WriteAllText(Path.Combine(erbDir, "MAIN.ERB"), """
            @EVENTFIRST
            PRINTW 外部APIテスト
            """);
        string dbPath = Path.Combine(root, "eraloc.db");

        try
        {
            var bundle = new AstExtractor().ExtractFromGame(root);
            using (var store = new SqliteStore(dbPath))
            {
                store.SaveExtraction(bundle);
            }

            var server = new McpServer(dbPath);
            string req = JsonSerializer.Serialize(new
            {
                jsonrpc = "2.0",
                id = 1,
                method = "tools/call",
                @params = new
                {
                    name = "eraloc_auto_translate",
                    arguments = new { dbPath, tier = "L1_CoreSkeleton", dryRun = true }
                }
            });

            var resp = System.Text.Json.Nodes.JsonNode.Parse(server.ProcessLine(req)!)!;
            Assert.False(resp["result"]!["isError"]!.GetValue<bool>());
            var payload = System.Text.Json.Nodes.JsonNode.Parse(resp["result"]!["content"]![0]!["text"]!.GetValue<string>())!;
            Assert.True(payload["ok"]!.GetValue<bool>());
            Assert.True(payload["report"]!["DryRun"]!.GetValue<bool>());
            Assert.Contains("外部APIテスト", payload["report"]!["SampleUserPrompt"]!.GetValue<string>());

            using var verifyStore = new SqliteStore(dbPath);
            Assert.Empty(verifyStore.ListIrBatches(status: "leased"));
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task OpenAiCompatibleLlmClient_ResponseFormatFallback_SucceedsWithZeroRetries()
    {
        int calls = 0;
        var handler = new StubHttpHandler(async req =>
        {
            calls++;
            string body = await req.Content!.ReadAsStringAsync();
            if (calls == 1)
            {
                Assert.Contains("response_format", body);
                return new System.Net.Http.HttpResponseMessage(System.Net.HttpStatusCode.BadRequest)
                {
                    Content = new StringContent("{\"error\":{\"message\":\"Unsupported parameter: response_format\"}}")
                };
            }

            Assert.DoesNotContain("response_format", body);
            return new System.Net.Http.HttpResponseMessage(System.Net.HttpStatusCode.OK)
            {
                Content = new StringContent("{\"choices\":[{\"message\":{\"content\":\"{\\\"2A\\\":\\\"测试\\\"}\"}}]}")
            };
        });

        using var http = new System.Net.Http.HttpClient(handler);
        using var client = new OpenAiCompatibleLlmClient("https://example.invalid/v1", "k", "m", httpClient: http, maxRetries: 0);
        string result = await client.CompleteAsync("sys", "usr");

        Assert.Equal("{\"2A\":\"测试\"}", result);
        Assert.Equal(2, calls);
    }

    private sealed class StubHttpHandler(Func<System.Net.Http.HttpRequestMessage, Task<System.Net.Http.HttpResponseMessage>> onSend)
        : System.Net.Http.HttpMessageHandler
    {
        protected override Task<System.Net.Http.HttpResponseMessage> SendAsync(
            System.Net.Http.HttpRequestMessage request,
            CancellationToken cancellationToken) => onSend(request);
    }

    private static List<(string Id, string Original)> ExtractIrEntries(string irPrompt)
    {
        var result = new List<(string, string)>();
        foreach (string rawLine in irPrompt.Split('\n'))
        {
            string line = rawLine.Trim();
            if (!line.StartsWith('[') || line.StartsWith("[GLOSSARY]", StringComparison.Ordinal)
                || line.StartsWith("[FUNC]", StringComparison.Ordinal)
                || line.StartsWith("[CONCAT_GROUP]", StringComparison.Ordinal)
                || line.StartsWith("[/CONCAT_GROUP]", StringComparison.Ordinal)
                || line.StartsWith("[=]", StringComparison.Ordinal))
            {
                continue;
            }

            int closeIdx = line.IndexOf(']');
            if (closeIdx <= 1) continue;
            string id = line[1..closeIdx];
            string rest = line[(closeIdx + 1)..];
            while (rest.StartsWith('['))
            {
                int nextClose = rest.IndexOf(']');
                if (nextClose < 0) break;
                rest = rest[(nextClose + 1)..];
            }
            result.Add((id, rest.TrimStart()));
        }
        return result;
    }
}
