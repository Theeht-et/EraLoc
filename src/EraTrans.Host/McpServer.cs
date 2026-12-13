using System.Text.Json;
using System.Text.Json.Nodes;
using EraTrans.Core.Models;
using EraTrans.Core.Validation;
using EraTrans.Host.Translation;
using EraTrans.Store;
using MinorShift.Emuera.Headless;

namespace EraTrans.Host;

public sealed partial class McpServer
{
    private readonly string _defaultDbPath;

    public McpServer(string defaultDbPath = "eratrans.db")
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
                    serverInfo = new { name = "eratrans-mcp", version = "2.0.0" }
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
                "eratrans_init" => CallInit(args),
                "eratrans_stats" => CallStats(args),
                "eratrans_next_ir" => CallNextIr(args),
                "eratrans_commit_ir" => CallCommitIr(args),
                "eratrans_export" => CallExport(args),
                "eratrans_apply" => CallApply(args),
                "eratrans_verify" => CallVerify(args),
                "eratrans_lint" => CallLint(args),
                "eratrans_glossary_list" => CallGlossaryList(args),
                "eratrans_glossary_upsert" => CallGlossaryUpsert(args),
                "eratrans_release_batch" => CallReleaseBatch(args),
                "eratrans_list_batches" => CallListBatches(args),
                "eratrans_progress_by_file" => CallProgressByFile(args),
                "eratrans_inspect_context" => CallInspectContext(args),
                "eratrans_query_texts" => CallQueryTexts(args),
                "eratrans_update_text" => CallUpdateText(args),
                "eratrans_reset_texts" => CallResetTexts(args),
                "eratrans_run_batch" => CallRunBatch(args),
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

        return HostWorkflows.Init(gameDir, dbPath, includeStats: true);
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
        return new { ok = true, payload };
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

    private object CallExport(JsonObject args)
    {
        string dbPath = args["dbPath"]?.GetValue<string>() ?? _defaultDbPath;
        string outPath = args["outPath"]?.GetValue<string>() ?? "overlay.json";
        using var store = new SqliteStore(dbPath);
        int exported = store.ExportOverlayPack(outPath);
        return new { ok = true, dbPath, outPath, exported };
    }

    private object CallApply(JsonObject args)
    {
        string gameDir = args["gameDir"]?.GetValue<string>()
            ?? throw new ArgumentException("Missing required argument: gameDir");
        string outDir = args["outDir"]?.GetValue<string>()
            ?? throw new ArgumentException("Missing required argument: outDir");
        string dbPath = args["dbPath"]?.GetValue<string>() ?? _defaultDbPath;
        bool preserveCsvIds = args["preserveCsvIdentifiers"]?.GetValue<bool>() ?? true;
        bool verify = args["verify"]?.GetValue<bool>() ?? false;
        return ApplyWorkflow.Execute(gameDir, outDir, dbPath, preserveCsvIds, verify);
    }

    private object CallVerify(JsonObject args)
    {
        string gameDir = args["gameDir"]?.GetValue<string>()
            ?? throw new ArgumentException("Missing required argument: gameDir");
        string? baselineDir = args["baselineDir"]?.GetValue<string>();
        return HostWorkflows.Verify(gameDir, baselineDir);
    }

    private object CallLint(JsonObject args)
    {
        string dbPath = args["dbPath"]?.GetValue<string>() ?? _defaultDbPath;
        int maxPrintCWidth = args["maxPrintCWidth"]?.GetValue<int>() ?? TranslationLinter.DefaultMaxPrintCWidth;
        int limit = args["limit"]?.GetValue<int>() ?? 200;

        using var store = new SqliteStore(dbPath);
        var report = store.LintTranslations(maxPrintCWidth, limit);
        return new { ok = report.ErrorCount == 0, dbPath, report };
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

        return HostWorkflows.RunBatch(
            gameDir: gameDir,
            cases: cases,
            smoke: smoke,
            overlayPath: overlayPath,
            maxLineWidthChars: maxLineWidthChars,
            maxLineWidthPx: maxLineWidthPx,
            checkUnresolvedPlaceholders: checkPlaceholders,
            coverageScopeFunctions: scopeFunctions);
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
