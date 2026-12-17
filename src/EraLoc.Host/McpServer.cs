using System.Text.Json;
using System.Text.Json.Nodes;
using EraLoc.Core.Models;
using EraLoc.Core.Validation;
using EraLoc.Host.Translation;
using EraLoc.Store;
using MinorShift.Emuera.Headless;

namespace EraLoc.Host;

public sealed partial class McpServer
{
    private readonly string _defaultDbPath;

    public McpServer(string defaultDbPath = "eraloc.db")
    {
        _defaultDbPath = defaultDbPath;
    }

    public void Run(TextReader input, TextWriter output)
    {
        string? line;
        while ((line = input.ReadLine()) != null)
        {
            if (string.IsNullOrWhiteSpace(line))
                continue;

            string? response = ProcessLine(line);
            if (response != null)
            {
                output.WriteLine(response);
                output.Flush();
            }
        }
    }

    public string? ProcessLine(string rawJson)
    {
        JsonNode? idNode = null;
        try
        {
            var req = JsonNode.Parse(rawJson)?.AsObject();
            if (req == null)
                return MakeError(null, -32600, "Invalid Request");

            idNode = req["id"]?.DeepClone();
            string? method = req["method"]?.GetValue<string>();
            if (string.IsNullOrEmpty(method))
                return idNode == null ? null : MakeError(idNode, -32600, "Missing method");

            // Notifications (no id) must not receive a JSON-RPC response
            if (idNode == null || method.StartsWith("notifications/", StringComparison.Ordinal))
                return null;

            var @params = req["params"] as JsonObject;
            object result = method switch
            {
                "initialize" => new
                {
                    protocolVersion = "2024-11-05",
                    capabilities = new { tools = new { } },
                    serverInfo = new { name = "eraloc-mcp", version = "2.0.0" }
                },
                "ping" => new { },
                "tools/list" => new { tools = GetToolDefinitions() },
                "tools/call" => HandleToolCall(@params),
                _ => throw new McpMethodNotFoundException($"Method not found: {method}")
            };

            return JsonSerializer.Serialize(new
            {
                jsonrpc = "2.0",
                id = idNode,
                result
            }, AgentTranslationDefaults.CompactJsonOpts);
        }
        catch (McpMethodNotFoundException ex)
        {
            return idNode == null ? null : MakeError(idNode, -32601, ex.Message);
        }
        catch (Exception ex)
        {
            return idNode == null ? null : MakeError(idNode, -32603, ex.Message);
        }
    }

    private object HandleToolCall(JsonObject? @params)
    {
        string? toolName = @params?["name"]?.GetValue<string>();
        var args = @params?["arguments"] as JsonObject ?? new JsonObject();

        try
        {
            object payload = toolName switch
            {
                "eraloc_init" => CallInit(args),
                "eraloc_stats" => CallStats(args),
                "eraloc_next_ir" => CallNextIr(args),
                "eraloc_commit_ir" => CallCommitIr(args),
                "eraloc_auto_translate" => CallAutoTranslate(args),
                "eraloc_export" => CallExport(args),
                "eraloc_export_pending" => CallExportPending(args),
                "eraloc_import" => CallImport(args),
                "eraloc_lint" => CallLint(args),
                "eraloc_apply" => CallApply(args),
                "eraloc_glossary_list" => CallGlossaryList(args),
                "eraloc_glossary_seed" => CallGlossarySeed(args),
                "eraloc_glossary_upsert" => CallGlossaryUpsert(args),
                "eraloc_release_batch" => CallReleaseBatch(args),
                "eraloc_list_batches" => CallListBatches(args),
                "eraloc_progress_by_file" => CallProgressByFile(args),
                "eraloc_inspect_context" => CallInspectContext(args),
                "eraloc_query_texts" => CallQueryTexts(args),
                "eraloc_update_text" => CallUpdateText(args),
                "eraloc_reset_texts" => CallResetTexts(args),
                "eraloc_run_batch" => CallRunBatch(args),
                "eraloc_test" => CallTest(args),
                "eraloc_read_source" => CallReadSource(args),
                "eraloc_scan_unextracted" => CallScanUnextracted(args),
                "eraloc_diagnostics" => CallDiagnostics(args),
                "eraloc_set_call_rules" => CallSetCallRules(args),
                _ => throw new ArgumentException($"Unknown tool: {toolName}")
            };

            return new
            {
                content = new[]
                {
                    new { type = "text", text = JsonSerializer.Serialize(payload, AgentTranslationDefaults.JsonOpts) }
                },
                isError = false
            };
        }
        catch (Exception ex)
        {
            return new
            {
                content = new[]
                {
                    new { type = "text", text = JsonSerializer.Serialize(new { ok = false, error = ex.Message }, AgentTranslationDefaults.JsonOpts) }
                },
                isError = true
            };
        }
    }

    private object CallInit(JsonObject args)
    {
        string gameDir = args["gameDir"]?.GetValue<string>()
            ?? throw new ArgumentException("Missing required argument: gameDir");
        string dbPath = args["dbPath"]?.GetValue<string>() ?? _defaultDbPath;
        bool seedBuiltinGlossary = args["seedBuiltinGlossary"]?.GetValue<bool>() ?? true;

        return HostWorkflows.Init(gameDir, dbPath, includeStats: true, seedBuiltinGlossary: seedBuiltinGlossary);
    }

    private object CallStats(JsonObject args)
    {
        string dbPath = args["dbPath"]?.GetValue<string>() ?? _defaultDbPath;
        using var store = new SqliteStore(dbPath);
        return new { ok = true, dbPath, stats = store.GetStats() };
    }

    private object CallNextIr(JsonObject args)
    {
        string dbPath = args["dbPath"]?.GetValue<string>() ?? _defaultDbPath;
        var tier = HostWorkflows.ParseOptionalTranslationTier(args["tier"]?.GetValue<string>(), "tier")
            ?? TranslationTier.L1_CoreSkeleton;
        int maxChars = args["maxChars"]?.GetValue<int>() ?? AgentTranslationDefaults.DefaultMaxChunkChars;
        int maxEntries = args["maxEntries"]?.GetValue<int>() ?? AgentTranslationDefaults.DefaultMaxChunkEntries;
        bool csvFirst = args["csvFirst"]?.GetValue<bool>() ?? true;
        string? filePrefix = args["filePrefix"]?.GetValue<string>();
        int leaseSeconds = args["leaseSeconds"]?.GetValue<int>() ?? 600;

        using var store = new SqliteStore(dbPath);
        var proto = new PrunedIrProtocol();
        var payload = proto.BuildNextIr(store, tier, maxChars, maxEntries, csvFirst, filePrefix, leaseSeconds);
        if (payload is not null)
            return new { ok = true, payload };

        var stats = store.GetStats();
        var pendingByTier = new Dictionary<string, int>();
        string? nextAvailableTier = null;
        foreach (var ts in stats.Tiers)
        {
            if (ts.Tier == TranslationTier.L0_DeadOrNoise)
                continue;
            pendingByTier[ts.Tier.ToString()] = ts.Pending;
            if (nextAvailableTier is null && ts.Pending > 0)
                nextAvailableTier = ts.Tier.ToString();
        }
        return new { ok = true, payload, nextAvailableTier, pendingByTier };
    }

    private object CallCommitIr(JsonObject args)
    {
        string dbPath = args["dbPath"]?.GetValue<string>() ?? _defaultDbPath;
        string batchId = args["batchId"]?.GetValue<string>()
            ?? throw new ArgumentException("Missing required argument: batchId");
        var translationsNode = args["translations"]
            ?? throw new ArgumentException("Missing required argument: translations");
        bool allowPartial = args["allowPartial"]?.GetValue<bool>() ?? false;

        string aiJson = translationsNode is JsonValue tv && tv.TryGetValue<string>(out var aiStr)
            ? aiStr
            : translationsNode.ToJsonString();

        using var store = new SqliteStore(dbPath);
        var proto = new PrunedIrProtocol();
        return proto.CommitIr(store, batchId, aiJson, allowPartial);
    }

    private object CallAutoTranslate(JsonObject args)
    {
        string dbPath = args["dbPath"]?.GetValue<string>() ?? _defaultDbPath;
        var tier = HostWorkflows.ParseOptionalTranslationTier(args["tier"]?.GetValue<string>(), "tier")
            ?? TranslationTier.L1_CoreSkeleton;
        string? filePrefix = args["filePrefix"]?.GetValue<string>();
        int maxChars = args["maxChars"]?.GetValue<int>() ?? AgentTranslationDefaults.DefaultMaxChunkChars;
        int maxEntries = args["maxEntries"]?.GetValue<int>() ?? AgentTranslationDefaults.DefaultMaxChunkEntries;
        int maxChunks = args["maxChunks"]?.GetValue<int>() ?? 0;
        int concurrency = args["concurrency"]?.GetValue<int>() ?? 3;
        bool csvFirst = args["csvFirst"]?.GetValue<bool>() ?? true;
        int leaseSeconds = args["leaseSeconds"]?.GetValue<int>() ?? 600;
        bool dryRun = args["dryRun"]?.GetValue<bool>() ?? false;

        string apiBase = args["apiBase"]?.GetValue<string>()
            ?? Environment.GetEnvironmentVariable("ERALOC_API_BASE")
            ?? Environment.GetEnvironmentVariable("OPENAI_API_BASE")
            ?? "https://api.openai.com/v1";
        string? apiKey = args["apiKey"]?.GetValue<string>()
            ?? Environment.GetEnvironmentVariable("ERALOC_API_KEY")
            ?? Environment.GetEnvironmentVariable("OPENAI_API_KEY");
        string model = args["model"]?.GetValue<string>()
            ?? Environment.GetEnvironmentVariable("ERALOC_MODEL")
            ?? Environment.GetEnvironmentVariable("OPENAI_MODEL")
            ?? "gpt-4o-mini";

        if (!dryRun && string.IsNullOrWhiteSpace(apiKey) && apiBase.Contains("openai.com", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Missing API key. Pass apiKey or set ERALOC_API_KEY / OPENAI_API_KEY (or use dryRun: true).");

        using var store = new SqliteStore(dbPath);
        using var llm = dryRun ? null : new OpenAiCompatibleLlmClient(apiBase, apiKey ?? "", model);
        var translator = new BatchTranslator(store, llm);
        var report = translator.RunAsync(new BatchTranslateOptions(
            Tier: tier,
            MaxChars: maxChars,
            MaxEntries: maxEntries,
            MaxChunks: maxChunks,
            Concurrency: concurrency,
            CsvFirst: csvFirst,
            DryRun: dryRun,
            FilePrefix: filePrefix,
            LeaseSeconds: leaseSeconds
        )).GetAwaiter().GetResult();

        return new
        {
            ok = !report.StoppedDueToZeroProgress,
            dbPath,
            model = dryRun ? null : model,
            report
        };
    }

    private object CallExport(JsonObject args)
    {
        string dbPath = args["dbPath"]?.GetValue<string>() ?? _defaultDbPath;
        string outPath = args["outPath"]?.GetValue<string>() ?? "overlay.json";
        using var store = new SqliteStore(dbPath);
        int exported = store.ExportOverlayPack(outPath);
        return new { ok = true, dbPath, outPath, exported };
    }

    private object CallExportPending(JsonObject args)
    {
        string dbPath = args["dbPath"]?.GetValue<string>() ?? _defaultDbPath;
        string outPath = args["outPath"]?.GetValue<string>()
            ?? throw new ArgumentException("Missing required argument: outPath");
        string? tier = args["tier"]?.GetValue<string>();
        string? filePrefix = args["filePrefix"]?.GetValue<string>();
        bool? csvOnly = args["csvOnly"]?.GetValue<bool>() == true
            ? true
            : args["erbOnly"]?.GetValue<bool>() == true ? false : null;
        bool singleFile = args["singleFile"]?.GetValue<bool>() ?? false;
        bool clean = args["clean"]?.GetValue<bool>() ?? false;
        string? gameDir = args["gameDir"]?.GetValue<string>();

        return Program.ExportPendingCore(dbPath, outPath, tier, filePrefix, csvOnly, singleFile, clean, gameDir);
    }

    private object CallImport(JsonObject args)
    {
        string dbPath = args["dbPath"]?.GetValue<string>() ?? _defaultDbPath;
        string inPath = args["inPath"]?.GetValue<string>()
            ?? throw new ArgumentException("Missing required argument: inPath");
        bool strict = args["strict"]?.GetValue<bool>() ?? true;
        bool checkGlossary = args["checkGlossary"]?.GetValue<bool>() ?? true;

        var (_, payload) = Program.ImportCore(dbPath, inPath, strict, checkGlossary);
        return payload;
    }

    private object CallLint(JsonObject args)
    {
        string dbPath = args["dbPath"]?.GetValue<string>() ?? _defaultDbPath;
        string? gameDir = args["gameDir"]?.GetValue<string>();
        int limit = args["limit"]?.GetValue<int>() ?? 200;
        bool includeFormat = args["includeFormat"]?.GetValue<bool>() ?? true;
        bool includeGlossary = args["includeGlossary"]?.GetValue<bool>() ?? true;

        var (_, payload) = Program.LintCore(dbPath, gameDir, limit, includeFormat, includeGlossary);
        return payload;
    }

    private object CallApply(JsonObject args)
    {
        string gameDir = args["gameDir"]?.GetValue<string>()
            ?? throw new ArgumentException("Missing required argument: gameDir");
        string outDir = args["outDir"]?.GetValue<string>()
            ?? throw new ArgumentException("Missing required argument: outDir");
        string dbPath = args["dbPath"]?.GetValue<string>() ?? _defaultDbPath;
        return ApplyWorkflow.Execute(gameDir, outDir, dbPath);
    }

    private object CallGlossaryList(JsonObject args)
    {
        string dbPath = args["dbPath"]?.GetValue<string>() ?? _defaultDbPath;
        string? table = args["table"]?.GetValue<string>();
        bool onlyTranslated = args["onlyTranslated"]?.GetValue<bool>() ?? false;
        int limit = args["limit"]?.GetValue<int>() ?? 200;

        using var store = new SqliteStore(dbPath);
        var entries = store.GetGlossaryEntries(table, onlyTranslated, limit);
        return new { ok = true, dbPath, count = entries.Count, entries };
    }

    private object CallGlossarySeed(JsonObject args)
    {
        string dbPath = args["dbPath"]?.GetValue<string>() ?? _defaultDbPath;
        bool includeErbExact = args["includeErbExact"]?.GetValue<bool>() ?? true;
        var report = HostWorkflows.SeedBuiltinGlossary(dbPath, includeErbExact);
        return new { ok = true, dbPath, report };
    }

    private object CallGlossaryUpsert(JsonObject args)
    {
        string dbPath = args["dbPath"]?.GetValue<string>() ?? _defaultDbPath;
        var entriesNode = args["entries"]
            ?? throw new ArgumentException("Missing required argument: entries");
        var entries = JsonSerializer.Deserialize<List<GlossaryEntry>>(entriesNode.ToJsonString(), AgentTranslationDefaults.JsonOpts) ?? [];

        using var store = new SqliteStore(dbPath);
        int upserted = store.UpsertGlossaryEntries(entries);
        return new { ok = true, dbPath, upserted };
    }

    private object CallReleaseBatch(JsonObject args)
    {
        string dbPath = args["dbPath"]?.GetValue<string>() ?? _defaultDbPath;
        string batchId = args["batchId"]?.GetValue<string>()
            ?? throw new ArgumentException("Missing required argument: batchId");

        using var store = new SqliteStore(dbPath);
        bool released = store.ReleaseBatch(batchId);
        return new { ok = true, dbPath, batchId, released };
    }

    private object CallListBatches(JsonObject args)
    {
        string dbPath = args["dbPath"]?.GetValue<string>() ?? _defaultDbPath;
        string? status = args["status"]?.GetValue<string>() ?? "leased";
        int limit = args["limit"]?.GetValue<int>() ?? 50;

        using var store = new SqliteStore(dbPath);
        var batches = store.ListIrBatches(status, limit);
        return new { ok = true, dbPath, count = batches.Count, batches };
    }

    private object CallProgressByFile(JsonObject args)
    {
        string dbPath = args["dbPath"]?.GetValue<string>() ?? _defaultDbPath;
        TranslationTier? tier = HostWorkflows.ParseOptionalTranslationTier(args["tier"]?.GetValue<string>(), "tier");
        string? filePrefix = args["filePrefix"]?.GetValue<string>();
        int groupDepth = args["groupDepth"]?.GetValue<int>() ?? 0;
        bool onlyPending = args["onlyPending"]?.GetValue<bool>() ?? false;
        int limit = args["limit"]?.GetValue<int>() ?? 200;

        using var store = new SqliteStore(dbPath);
        var files = store.GetProgressByFile(tier, filePrefix, groupDepth, onlyPending, limit);
        return new { ok = true, dbPath, count = files.Count, files };
    }

    private object CallInspectContext(JsonObject args)
    {
        string dbPath = args["dbPath"]?.GetValue<string>() ?? _defaultDbPath;
        string? relFile = args["relFile"]?.GetValue<string>();
        string? funcName = args["funcName"]?.GetValue<string>();
        int? aroundLine = args["aroundLine"]?.GetValue<int>();
        int window = args["window"]?.GetValue<int>() ?? 20;
        int limit = args["limit"]?.GetValue<int>() ?? 80;
        int offset = args["offset"]?.GetValue<int>() ?? 0;

        using var store = new SqliteStore(dbPath);
        var items = store.InspectContext(relFile, funcName, aroundLine, window, limit, offset);
        return new { ok = true, dbPath, count = items.Count, items };
    }

    private object CallQueryTexts(JsonObject args)
    {
        string dbPath = args["dbPath"]?.GetValue<string>() ?? _defaultDbPath;
        string? relFile = args["relFile"]?.GetValue<string>();
        string? funcName = args["funcName"]?.GetValue<string>();
        TextStage? stage = HostWorkflows.ParseOptionalTextStage(args["stage"]?.GetValue<string>(), "stage");
        string? search = args["search"]?.GetValue<string>();
        string? textHash = args["textHash"]?.GetValue<string>();
        int limit = args["limit"]?.GetValue<int>() ?? 50;
        int offset = args["offset"]?.GetValue<int>() ?? 0;

        using var store = new SqliteStore(dbPath);
        var result = store.QueryTexts(relFile, funcName, stage, search, textHash, limit, offset);
        return new { ok = true, dbPath, totalMatched = result.TotalMatched, items = result.Items };
    }

    private object CallUpdateText(JsonObject args)
    {
        string dbPath = args["dbPath"]?.GetValue<string>() ?? _defaultDbPath;
        string textHash = args["textHash"]?.GetValue<string>()
            ?? throw new ArgumentException("Missing required argument: textHash");
        string? translation = args["translation"]?.GetValue<string>();
        TextStage? stage = HostWorkflows.ParseOptionalTextStage(args["stage"]?.GetValue<string>(), "stage");
        bool strict = args["strict"]?.GetValue<bool>() ?? true;

        using var store = new SqliteStore(dbPath);
        var report = store.UpdateText(textHash, translation, stage, strict);
        return new { ok = report.RejectedCount == 0, dbPath, report };
    }

    private object CallResetTexts(JsonObject args)
    {
        string dbPath = args["dbPath"]?.GetValue<string>() ?? _defaultDbPath;
        var textHashes = args["textHashes"] is JsonArray arr
            ? arr.Select(n => n?.GetValue<string>()).Where(s => !string.IsNullOrWhiteSpace(s)).Select(s => s!).ToList()
            : null;
        string? relFile = args["relFile"]?.GetValue<string>();
        string? funcName = args["funcName"]?.GetValue<string>();
        TextStage? fromStage = HostWorkflows.ParseOptionalTextStage(args["fromStage"]?.GetValue<string>(), "fromStage");
        bool includeVerified = args["includeVerified"]?.GetValue<bool>() ?? false;

        using var store = new SqliteStore(dbPath);
        var report = store.ResetTexts(textHashes, relFile, funcName, fromStage, includeVerified);
        return new { ok = true, dbPath, report };
    }

    private object CallTest(JsonObject args)
    {
        string gameDir = args["gameDir"]?.GetValue<string>() ?? throw new ArgumentException("Missing required argument: gameDir");
        string? baselineDir = args["baselineDir"]?.GetValue<string>();
        string? dbPath = args["dbPath"]?.GetValue<string>() ?? (File.Exists(_defaultDbPath) ? _defaultDbPath : null);
        string? profile = args["profile"]?.GetValue<string>();
        int maxFuncs = args["maxFunctions"]?.GetValue<int>() ?? 0;
        int autoExplore = args["autoExploreSteps"]?.GetValue<int>() ?? 2;
        bool preview = args["includePreview"]?.GetValue<bool>() ?? false;
        int maxWidth = args["maxWidthChars"]?.GetValue<int>() ?? 0;
        var (shardIndex, shardCount) = EraTestEngine.ParseShardSpec(args["shard"]?.GetValue<string>());

        return EraTestEngine.Run(
            gameDir: gameDir,
            baselineDir: baselineDir,
            dbPath: dbPath,
            profile: EraTestEngine.ParseProfile(profile),
            maxFunctions: maxFuncs,
            autoExploreSteps: autoExplore,
            includePreview: preview,
            maxWidthChars: maxWidth,
            exploreShardIndex: shardIndex,
            exploreShardCount: shardCount);
    }

    private object CallRunBatch(JsonObject args)
    {
        string gameDir = args["gameDir"]?.GetValue<string>()
            ?? throw new ArgumentException("Missing required argument: gameDir");
        int maxLineWidthChars = args["maxLineWidthChars"]?.GetValue<int>() ?? 0;
        int maxLineWidthPx = args["maxLineWidthPx"]?.GetValue<int>() ?? 0;
        bool checkPlaceholders = args["checkUnresolvedPlaceholders"]?.GetValue<bool>() ?? true;
        var scopeFunctions = args["coverageScopeFunctions"] is JsonArray scopeArr
            ? scopeArr.Select(n => n?.GetValue<string>()).Where(s => !string.IsNullOrWhiteSpace(s)).Select(s => s!).ToList()
            : null;

        bool smoke = args["smoke"]?.GetValue<bool>() ?? false;
        List<BatchTestCase> cases = args["cases"] is JsonNode casesNode
            ? (JsonSerializer.Deserialize<List<BatchTestCase>>(casesNode.ToJsonString(), AgentTranslationDefaults.JsonOpts) ?? [])
            : [];
        string? overlayPath = args["overlayPath"]?.GetValue<string>();
        bool includeOutputPreview = args["includeOutputPreview"]?.GetValue<bool>() ?? false;
        bool detectResidualJapanese = args["detectResidualJapanese"]?.GetValue<bool>() ?? false;

        return HostWorkflows.RunBatch(
            gameDir: gameDir,
            cases: cases,
            smoke: smoke,
            overlayPath: overlayPath,
            maxLineWidthChars: maxLineWidthChars,
            maxLineWidthPx: maxLineWidthPx,
            checkUnresolvedPlaceholders: checkPlaceholders,
            coverageScopeFunctions: scopeFunctions,
            includeOutputPreview: includeOutputPreview,
            detectResidualJapanese: detectResidualJapanese);
    }

    private object CallReadSource(JsonObject args)
    {
        string gameDir = args["gameDir"]?.GetValue<string>()
            ?? throw new ArgumentException("Missing required argument: gameDir");
        string relFile = args["relFile"]?.GetValue<string>()
            ?? throw new ArgumentException("Missing required argument: relFile");
        int? startLine = args["startLine"]?.GetValue<int>();
        int? endLine = args["endLine"]?.GetValue<int>();
        int? aroundLine = args["aroundLine"]?.GetValue<int>();
        int contextLines = args["contextLines"]?.GetValue<int>() ?? 15;
        int maxLines = args["maxLines"]?.GetValue<int>() ?? 120;

        var report = HostWorkflows.ReadSource(gameDir, relFile, startLine, endLine, aroundLine, contextLines, maxLines);
        return new { ok = true, report };
    }

    private object CallScanUnextracted(JsonObject args)
    {
        string gameDir = args["gameDir"]?.GetValue<string>()
            ?? throw new ArgumentException("Missing required argument: gameDir");
        string? dbPath = args["dbPath"]?.GetValue<string>() ?? _defaultDbPath;
        string? filePrefix = args["filePrefix"]?.GetValue<string>();
        string? category = args["category"]?.GetValue<string>();
        int limit = args["limit"]?.GetValue<int>() ?? 100;
        int offset = args["offset"]?.GetValue<int>() ?? 0;

        var report = HostWorkflows.ScanUnextracted(gameDir, dbPath, filePrefix, category, limit, offset);
        return new { ok = true, report };
    }

    private object CallDiagnostics(JsonObject args)
    {
        string dbPath = args["dbPath"]?.GetValue<string>() ?? _defaultDbPath;
        bool includeIgnored = args["includeIgnored"]?.GetValue<bool>() ?? true;
        bool includeL0 = args["includeL0"]?.GetValue<bool>() ?? false;
        string? search = args["search"]?.GetValue<string>();
        int limit = args["limit"]?.GetValue<int>() ?? 100;
        int offset = args["offset"]?.GetValue<int>() ?? 0;

        using var store = new SqliteStore(dbPath);
        var report = store.GetDiagnosticsReport(includeIgnored, includeL0, search, limit, offset);
        return new { ok = true, dbPath, report };
    }

    private object CallSetCallRules(JsonObject args)
    {
        string dbPath = args["dbPath"]?.GetValue<string>() ?? _defaultDbPath;
        var rulesNode = args["rules"]
            ?? throw new ArgumentException("Missing required argument: rules");
        var rules = JsonSerializer.Deserialize<List<CallRule>>(rulesNode.ToJsonString(), AgentTranslationDefaults.JsonOpts) ?? [];
        bool merge = args["merge"]?.GetValue<bool>() ?? true;
        string? gameDir = args["gameDir"]?.GetValue<string>();

        return HostWorkflows.SetCallRules(dbPath, rules, merge, gameDir);
    }

    private static string MakeError(JsonNode? id, int code, string message) =>
        JsonSerializer.Serialize(new
        {
            jsonrpc = "2.0",
            id,
            error = new { code, message }
        }, AgentTranslationDefaults.CompactJsonOpts);

    private sealed class McpMethodNotFoundException(string message) : Exception(message);
}
