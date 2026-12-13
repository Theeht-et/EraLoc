using EraTrans.Core.Overlay;
using System.Text.Json;
using System.Text.Json.Nodes;
using EraTrans.Core.Models;
using EraTrans.Core.Validation;
using EraTrans.Host.Translation;
using EraTrans.Emuera;
using EraTrans.Store;
using MinorShift.Emuera.Headless;

namespace EraTrans.Host;

public sealed class McpServer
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

        var bundle = new AstExtractor().ExtractFromGame(gameDir);
        using var store = new SqliteStore(dbPath);
        var diff = store.SaveExtractionWithDiff(bundle);
        var stats = store.GetStats();

        return new
        {
            ok = true,
            dbPath,
            functionCount = bundle.Functions.Count,
            occurrenceCount = bundle.Items.Count,
            diagnostics = bundle.Diagnostics,
            diff,
            stats
        };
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
        var tier = ParseOptionalTranslationTier(args["tier"]?.GetValue<string>(), "tier")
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
        var verifier = new EmueraVerifier();
        if (!string.IsNullOrWhiteSpace(baselineDir))
        {
            var diff = verifier.VerifyWithBaseline(gameDir, baselineDir);
            bool ok = diff.NewLevel2 <= 0 && diff.NewLevel3 <= 0;
            return new
            {
                ok,
                report = diff.Report,
                baseline = diff.Baseline,
                newLevel1 = diff.NewLevel1,
                newLevel2 = diff.NewLevel2,
                newLevel3 = diff.NewLevel3,
                newDiagnostics = diff.NewDiagnostics
            };
        }

        var report = verifier.Verify(gameDir);
        return new
        {
            ok = report.Success,
            report,
            baseline = (EmueraVerifyReport?)null,
            newLevel1 = (int?)null,
            newLevel2 = (int?)null,
            newLevel3 = (int?)null,
            newDiagnostics = (IReadOnlyList<EmueraDiagnosticItem>?)null
        };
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
        TranslationTier? tier = ParseOptionalTranslationTier(args["tier"]?.GetValue<string>(), "tier");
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
        TextStage? stage = ParseOptionalTextStage(args["stage"]?.GetValue<string>(), "stage");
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
        TextStage? stage = ParseOptionalTextStage(args["stage"]?.GetValue<string>(), "stage");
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
        TextStage? fromStage = ParseOptionalTextStage(args["fromStage"]?.GetValue<string>(), "fromStage");
        bool includeVerified = args["includeVerified"]?.GetValue<bool>() ?? false;

        using var store = new SqliteStore(dbPath);
        var report = store.ResetTexts(textHashes, relFile, funcName, fromStage, includeVerified);
        return new { ok = true, dbPath, report };
    }

    private static TranslationTier? ParseOptionalTranslationTier(string? raw, string paramName)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return null;
        if (!Enum.TryParse<TranslationTier>(raw.Trim(), true, out var parsed) || !Enum.IsDefined(parsed))
            throw new ArgumentException($"Invalid {paramName} '{raw}'. Allowed values: L0_DeadOrNoise, L1_CoreSkeleton, L2_ReachableGameplay, L3_BulkContentAndKojo.");
        return parsed;
    }

    private static TextStage? ParseOptionalTextStage(string? raw, string paramName)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return null;
        if (!Enum.TryParse<TextStage>(raw.Trim(), true, out var parsed) || !Enum.IsDefined(parsed))
            throw new ArgumentException($"Invalid {paramName} '{raw}'. Allowed values: Pending, Ignored, Translated, Verified.");
        return parsed;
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

        bool isSmoke = smoke || cases.Count == 0;
        if (isSmoke)
        {
            cases = [new BatchTestCase("smoke_title", "SYSTEM_TITLE", Inputs: null, UseTitleFlow: true, AutoEnsureCharacter: true)];
        }

        string? overlayPath = args["overlayPath"]?.GetValue<string>();
        I18nOverlay? overlay = null;
        if (!string.IsNullOrWhiteSpace(overlayPath))
        {
            if (!File.Exists(overlayPath))
                throw new FileNotFoundException($"Overlay file not found: {overlayPath}", overlayPath);
            overlay = I18nOverlay.LoadFromFile(overlayPath);
        }

        using var session = new HeadlessRuntimeSession();
        session.Initialize(gameDir, overlay != null ? overlay.Translate : null);
        var report = session.RunBatch(new BatchRunRequest(
            Cases: cases,
            MaxLineWidthChars: maxLineWidthChars,
            MaxLineWidthPx: maxLineWidthPx,
            CheckUnresolvedPlaceholders: checkPlaceholders,
            CoverageScopeFunctions: scopeFunctions));

        return new
        {
            ok = report.FailedCases == 0,
            smokeMode = isSmoke,
            overlayApplied = overlay != null,
            overlayExactCount = overlay?.ExactCount ?? 0,
            overlayTemplateCount = overlay?.TemplateCount ?? 0,
            report
        };
    }

    private static string MakeError(JsonNode? id, int code, string message) =>
        JsonSerializer.Serialize(new
        {
            jsonrpc = "2.0",
            id,
            error = new { code, message }
        }, AgentTranslationDefaults.CompactJsonOpts);

    private static object[] GetToolDefinitions() =>
    [
        new
        {
            name = "eratrans_init",
            description = "Analyze an ERA game's ERB/CSV files via Emuera.Core AST + call graph and initialize/refresh the deduplicated SQLite localization database.",
            inputSchema = new
            {
                type = "object",
                properties = new
                {
                    gameDir = new { type = "string", description = "Path to the ERA game root directory (containing ERB/ and CSV/)." },
                    dbPath = new { type = "string", description = "Optional path to eratrans.db." }
                },
                required = new[] { "gameDir" }
            }
        },
        new
        {
            name = "eratrans_stats",
            description = "Get translation progress statistics broken down by L0-L3 tier and stage.",
            inputSchema = new
            {
                type = "object",
                properties = new
                {
                    dbPath = new { type = "string", description = "Optional path to eratrans.db." }
                }
            }
        },
        new
        {
            name = "eratrans_next_ir",
            description = "Lease the next pending translation chunk in token-saving Pruned-IR format (2-char alphanumeric IDs e.g. 2A/B9, branch diff, inline [CONCAT_GROUP], mini-glossary) with concurrency-safe server-side batchId.",
            inputSchema = new
            {
                type = "object",
                properties = new
                {
                    dbPath = new { type = "string", description = "Optional path to eratrans.db." },
                    tier = new { type = "string", description = "TranslationTier (L1_CoreSkeleton, L2_ReachableGameplay, L3_BulkContentAndKojo)." },
                    maxChars = new { type = "integer", description = "Maximum Japanese characters per chunk (default 4000)." },
                    maxEntries = new { type = "integer", description = "Maximum unique entries per chunk (default 80)." },
                    csvFirst = new { type = "boolean", description = "Prioritize CSV entries before ERB entries (default true)." },
                    filePrefix = new { type = "string", description = "Optional relative file prefix filter (e.g. ERB/KOJO/) for parallel subagent sharding." },
                    leaseSeconds = new { type = "integer", description = "Batch lease duration in seconds (default 600)." }
                }
            }
        },
        new
        {
            name = "eratrans_commit_ir",
            description = "Commit Pruned-IR translations ({\"2A\": \"...\"}) by batchId returned from eratrans_next_ir, running Emuera Linter and glossary consistency checks during SQLite strict commit.",
            inputSchema = new
            {
                type = "object",
                properties = new
                {
                    dbPath = new { type = "string", description = "Optional path to eratrans.db." },
                    batchId = new { type = "string", description = "Leased batchId returned by eratrans_next_ir." },
                    translations = new { type = "object", description = "JSON object (or JSON string) mapping 2-char alphanumeric IDs like 2A or B9 to translated strings." },
                    allowPartial = new { type = "boolean", description = "Optional. Skip missing ID errors for partial commits (already-translated IDs are always skipped automatically)." }
                },
                required = new[] { "batchId", "translations" }
            }
        },
        new
        {
            name = "eratrans_export",
            description = "Export translated entries from SQLite to a non-destructive runtime overlay.json pack.",
            inputSchema = new
            {
                type = "object",
                properties = new
                {
                    dbPath = new { type = "string", description = "Optional path to eratrans.db." },
                    outPath = new { type = "string", description = "Output path for overlay.json." }
                }
            }
        },
        new
        {
            name = "eratrans_apply",
            description = "Write translated entries back to a new output directory using exact UTF-8 byte spans while preserving CSV identifiers by default, and optionally run EmueraVerifier baseline diff.",
            inputSchema = new
            {
                type = "object",
                properties = new
                {
                    gameDir = new { type = "string", description = "Original source game directory." },
                    outDir = new { type = "string", description = "Target output directory (must differ from gameDir)." },
                    dbPath = new { type = "string", description = "Optional path to eratrans.db." },
                    preserveCsvIdentifiers = new { type = "boolean", description = "Keep CSV identifiers (Abl/Talent/etc.) intact to prevent script breaks (default true)." },
                    verify = new { type = "boolean", description = "Run headless EmueraVerifier baseline diff on outDir against gameDir after write-back (default false)." }
                },
                required = new[] { "gameDir", "outDir" }
            }
        },
        new
        {
            name = "eratrans_verify",
            description = "Run headless EmueraAnalyzer verification on a game directory, optionally diffing against an original baseline directory to detect newly introduced Level 2/3 errors.",
            inputSchema = new
            {
                type = "object",
                properties = new
                {
                    gameDir = new { type = "string", description = "Target game directory to verify." },
                    baselineDir = new { type = "string", description = "Optional original unpatched game directory for baseline diffing." }
                },
                required = new[] { "gameDir" }
            }
        },
        new
        {
            name = "eratrans_lint",
            description = "Run static translation linter (placeholder parity, \\@...\\@ balance, HTML_PRINT attributes, PRINTC half-width limits, glossary consistency) across translated entries in SQLite.",
            inputSchema = new
            {
                type = "object",
                properties = new
                {
                    dbPath = new { type = "string", description = "Optional path to eratrans.db." },
                    maxPrintCWidth = new { type = "integer", description = "Max half-width char width for PRINTC/PRINTLC/PRINTBUTTONC entries (default 28)." },
                    limit = new { type = "integer", description = "Maximum lint issues to return (default 200)." }
                }
            }
        },
        new
        {
            name = "eratrans_glossary_list",
            description = "List extracted CSV glossary terms (ABL, TALENT, TRAIN, ITEM, CHARA, etc.) from SQLite.",
            inputSchema = new
            {
                type = "object",
                properties = new
                {
                    dbPath = new { type = "string", description = "Optional path to eratrans.db." },
                    table = new { type = "string", description = "Optional table filter (e.g. ABL, TALENT, CHARA)." },
                    onlyTranslated = new { type = "boolean", description = "Only return terms that already have translations." },
                    limit = new { type = "integer", description = "Maximum entries to return (default 200)." }
                }
            }
        },
        new
        {
            name = "eratrans_glossary_upsert",
            description = "Insert or update verified glossary terms in SQLite.",
            inputSchema = new
            {
                type = "object",
                properties = new
                {
                    dbPath = new { type = "string", description = "Optional path to eratrans.db." },
                    entries = new
                    {
                        type = "array",
                        items = new
                        {
                            type = "object",
                            properties = new
                            {
                                table = new { type = "string" },
                                original = new { type = "string" },
                                translation = new { type = "string" },
                                verified = new { type = "boolean" }
                            },
                            required = new[] { "table", "original", "translation" }
                        }
                    }
                },
                required = new[] { "entries" }
            }
        },
        new
        {
            name = "eratrans_release_batch",
            description = "Manually release an active leased batchId so remaining pending entries can be leased immediately by other agents.",
            inputSchema = new
            {
                type = "object",
                properties = new
                {
                    dbPath = new { type = "string", description = "Optional path to eratrans.db." },
                    batchId = new { type = "string", description = "Leased batchId to release." }
                },
                required = new[] { "batchId" }
            }
        },
        new
        {
            name = "eratrans_list_batches",
            description = "List active or historical IR batch leases (batchId, tier, status, leasedUntil, itemCount, pendingItemCount, sampleRelFile).",
            inputSchema = new
            {
                type = "object",
                properties = new
                {
                    dbPath = new { type = "string", description = "Optional path to eratrans.db." },
                    status = new { type = "string", description = "Optional status filter: leased (default), committed, released, all." },
                    limit = new { type = "integer", description = "Max batches to return (default 50, max 200)." }
                }
            }
        },
        new
        {
            name = "eratrans_progress_by_file",
            description = "Aggregate translation progress (totalUnique, pending, translated, verified, ignored, leased, pendingChars) by file or directory prefix for subagent sharding.",
            inputSchema = new
            {
                type = "object",
                properties = new
                {
                    dbPath = new { type = "string", description = "Optional path to eratrans.db." },
                    tier = new { type = "string", description = "Optional TranslationTier filter (L0_DeadOrNoise, L1_CoreSkeleton, L2_ReachableGameplay, L3_BulkContentAndKojo)." },
                    filePrefix = new { type = "string", description = "Optional relative file prefix filter (e.g. ERB/KOJO/)." },
                    groupDepth = new { type = "integer", description = "Directory grouping depth (0 = per file [default], 1 = top dir, 2 = e.g. ERB/KOJO)." },
                    onlyPending = new { type = "boolean", description = "Only return files/directories that still have Pending entries (default false)." },
                    limit = new { type = "integer", description = "Max rows to return (default 200, max 500)." }
                }
            }
        },
        new
        {
            name = "eratrans_inspect_context",
            description = "Read-only context browser: inspect adjacent translated and pending lines in line-number order for a file or function (useful for checking character/CSV context and dialogue flow).",
            inputSchema = new
            {
                type = "object",
                properties = new
                {
                    dbPath = new { type = "string", description = "Optional path to eratrans.db." },
                    relFile = new { type = "string", description = "Relative file filter (substring match, e.g. Chara001.csv or K1.ERB)." },
                    funcName = new { type = "string", description = "Function name filter (exact case-insensitive match, e.g. SYSTEM_TITLE)." },
                    aroundLine = new { type = "integer", description = "Optional center line number to inspect around." },
                    window = new { type = "integer", description = "Line window +/- around aroundLine (default 20, max 100)." },
                    limit = new { type = "integer", description = "Max occurrences to return (default 80, max 200)." },
                    offset = new { type = "integer", description = "Pagination offset (default 0)." }
                }
            }
        },
        new
        {
            name = "eratrans_query_texts",
            description = "Search or inspect extracted text entries and their current translation/stage by file, function, stage, keyword, or textHash.",
            inputSchema = new
            {
                type = "object",
                properties = new
                {
                    dbPath = new { type = "string", description = "Optional path to eratrans.db." },
                    relFile = new { type = "string", description = "Optional relative file filter." },
                    funcName = new { type = "string", description = "Optional function name filter." },
                    stage = new { type = "string", description = "Optional stage filter (Pending, Ignored, Translated, Verified)." },
                    search = new { type = "string", description = "Optional substring match on original or translation." },
                    textHash = new { type = "string", description = "Optional exact text_hash." },
                    limit = new { type = "integer", description = "Max items to return (default 50, max 200)." },
                    offset = new { type = "integer", description = "Pagination offset (default 0)." }
                }
            }
        },
        new
        {
            name = "eratrans_update_text",
            description = "Directly update a single text entry translation and/or stage (Pending, Ignored, Translated, Verified) by textHash.",
            inputSchema = new
            {
                type = "object",
                properties = new
                {
                    dbPath = new { type = "string", description = "Optional path to eratrans.db." },
                    textHash = new { type = "string", description = "Target text_hash." },
                    translation = new { type = "string", description = "Optional updated translation text." },
                    stage = new { type = "string", description = "Optional target stage (Pending, Ignored, Translated, Verified)." },
                    strict = new { type = "boolean", description = "Run strict Linter validation on Translated/Verified updates (default true)." }
                },
                required = new[] { "textHash" }
            }
        },
        new
        {
            name = "eratrans_reset_texts",
            description = "Reset translated/ignored entries back to Pending by textHashes, relFile, funcName, or fromStage (Verified entries are protected unless includeVerified=true).",
            inputSchema = new
            {
                type = "object",
                properties = new
                {
                    dbPath = new { type = "string", description = "Optional path to eratrans.db." },
                    textHashes = new { type = "array", items = new { type = "string" }, description = "Optional list of text_hash values to reset." },
                    relFile = new { type = "string", description = "Optional relative file filter." },
                    funcName = new { type = "string", description = "Optional function name filter." },
                    fromStage = new { type = "string", description = "Optional stage filter (e.g. Translated, Ignored)." },
                    includeVerified = new { type = "boolean", description = "Also reset Verified entries (default false)." }
                }
            }
        },
        new
        {
            name = "eratrans_run_batch",
            description = "Execute batch test cases (or preset smoke mode when cases are omitted or smoke=true) in headless Emuera using snapshot/restore, runtime UI/placeholder assertions, and line coverage tracking.",
            inputSchema = new
            {
                type = "object",
                properties = new
                {
                    gameDir = new { type = "string", description = "Path to the ERA game root directory." },
                    smoke = new { type = "boolean", description = "Run preset title-flow smoke test automatically (also used when cases is omitted or empty)." },
                    cases = new
                    {
                        type = "array",
                        description = "Optional batch test cases [{caseId, funcName, varOverrides, forcedRand, inputs, useTitleFlow, autoEnsureCharacter}]. Omit for preset smoke mode.",
                        items = new
                        {
                            type = "object",
                            properties = new
                            {
                                caseId = new { type = "string" },
                                funcName = new { type = "string" },
                                varOverrides = new { type = "object" },
                                forcedRand = new { type = "array", items = new { type = "integer" } },
                                inputs = new { type = "array", items = new { type = "string" } },
                                useTitleFlow = new { type = "boolean" },
                                autoEnsureCharacter = new { type = "boolean" }
                            },
                            required = new[] { "funcName" }
                        }
                    },
                    maxLineWidthChars = new { type = "integer", description = "Maximum display width in East Asian half-width chars before flagging UI_OVERFLOW (0 disables)." },
                    maxLineWidthPx = new { type = "integer", description = "Maximum display width in pixels before flagging UI_OVERFLOW_PX (0 disables)." },
                    checkUnresolvedPlaceholders = new { type = "boolean", description = "Flag unresolved %...% placeholders in runtime output (default true)." },
                    coverageScopeFunctions = new { type = "array", items = new { type = "string" }, description = "Optional list of function names to scope the coverage denominator." },
                    overlayPath = new { type = "string", description = "Optional path to overlay.json to verify non-destructive runtime translation overlay in headless Emuera." }
                },
                required = new[] { "gameDir" }
            }
        }
    ];

    private sealed class McpMethodNotFoundException(string message) : Exception(message);
}
