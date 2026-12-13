using System.Text.Encodings.Web;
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
    private static readonly JsonSerializerOptions CompactJson = new()
    {
        WriteIndented = false,
        PropertyNameCaseInsensitive = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private static readonly JsonSerializerOptions PrettyJson = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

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
            }, CompactJson);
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
                "eratrans_run_batch" => CallRunBatch(args),
                _ => throw new ArgumentException($"Unknown tool: {toolName}")
            };

            return new
            {
                content = new[]
                {
                    new { type = "text", text = JsonSerializer.Serialize(payload, PrettyJson) }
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
                    new { type = "text", text = JsonSerializer.Serialize(new { ok = false, error = ex.Message }, PrettyJson) }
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
        store.SaveExtraction(bundle);
        var stats = store.GetStats();

        return new
        {
            ok = true,
            dbPath,
            functionCount = bundle.Functions.Count,
            occurrenceCount = bundle.Items.Count,
            diagnostics = bundle.Diagnostics,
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
        string? tierStr = args["tier"]?.GetValue<string>();
        var tier = Enum.TryParse<TranslationTier>(tierStr, true, out var parsed)
            ? parsed
            : TranslationTier.L1_CoreSkeleton;
        int maxChars = args["maxChars"]?.GetValue<int>() ?? 3500;
        int maxEntries = args["maxEntries"]?.GetValue<int>() ?? 80;

        using var store = new SqliteStore(dbPath);
        var proto = new PrunedIrProtocol();
        var payload = proto.BuildNextIr(store, tier, maxChars, maxEntries);
        return new { ok = true, payload };
    }

    private object CallCommitIr(JsonObject args)
    {
        string dbPath = args["dbPath"]?.GetValue<string>() ?? _defaultDbPath;
        var translationsNode = args["translations"]
            ?? throw new ArgumentException("Missing required argument: translations");
        var idMapNode = args["idMap"]
            ?? throw new ArgumentException("Missing required argument: idMap");
        bool allowPartial = args["allowPartial"]?.GetValue<bool>() ?? false;

        string aiJson = translationsNode is JsonValue tv && tv.TryGetValue<string>(out var aiStr)
            ? aiStr
            : translationsNode.ToJsonString();
        string mapJson = idMapNode is JsonValue mv && mv.TryGetValue<string>(out var mapStr)
            ? mapStr
            : idMapNode.ToJsonString();

        using var store = new SqliteStore(dbPath);
        var proto = new PrunedIrProtocol();
        return proto.CommitIr(store, aiJson, mapJson, allowPartial);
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

        using var store = new SqliteStore(dbPath);
        var occurrences = store.GetWriteBackOccurrences();
        var report = new SourceWriteBack().ApplyToDirectory(
            gameDir,
            outDir,
            occurrences,
            new WriteBackOptions(preserveCsvIds));
        var lintReport = store.LintTranslations(maxIssues: 50);
        EmueraBaselineDiffReport? verifyDiff = verify ? new EmueraVerifier().VerifyWithBaseline(outDir, gameDir) : null;
        bool ok = lintReport.ErrorCount == 0 && (verifyDiff is null || (verifyDiff.NewLevel2 <= 0 && verifyDiff.NewLevel3 <= 0));
        return new
        {
            ok,
            dbPath,
            report,
            lintReport,
            verifyReport = verifyDiff?.Report,
            baselineReport = verifyDiff?.Baseline,
            newLevel1 = verifyDiff?.NewLevel1,
            newLevel2 = verifyDiff?.NewLevel2,
            newLevel3 = verifyDiff?.NewLevel3,
            newDiagnostics = verifyDiff?.NewDiagnostics
        };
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
        var entries = JsonSerializer.Deserialize<List<GlossaryEntry>>(entriesNode.ToJsonString(), PrettyJson) ?? [];

        using var store = new SqliteStore(dbPath);
        int upserted = store.UpsertGlossaryEntries(entries);
        return new { ok = true, dbPath, upserted };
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

        if (args["cases"] is not JsonNode casesNode)
            throw new ArgumentException("Missing required argument: cases");

        var cases = JsonSerializer.Deserialize<List<BatchTestCase>>(casesNode.ToJsonString(), PrettyJson) ?? [];

        using var session = new HeadlessRuntimeSession();
        session.Initialize(gameDir);
        var report = session.RunBatch(new BatchRunRequest(
            Cases: cases,
            MaxLineWidthChars: maxLineWidthChars,
            MaxLineWidthPx: maxLineWidthPx,
            CheckUnresolvedPlaceholders: checkPlaceholders,
            CoverageScopeFunctions: scopeFunctions));

        return new { ok = report.FailedCases == 0, report };
    }

    private static string MakeError(JsonNode? id, int code, string message) =>
        JsonSerializer.Serialize(new
        {
            jsonrpc = "2.0",
            id,
            error = new { code, message }
        }, CompactJson);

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
            description = "Fetch the next pending translation chunk in token-saving Pruned-IR format (2-char alphanumeric IDs e.g. 2A/B9, branch diff, inline [CONCAT_GROUP], mini-glossary) along with IdMap.",
            inputSchema = new
            {
                type = "object",
                properties = new
                {
                    dbPath = new { type = "string", description = "Optional path to eratrans.db." },
                    tier = new { type = "string", description = "TranslationTier (L1_CoreSkeleton, L2_ReachableGameplay, L3_BulkContentAndKojo)." },
                    maxChars = new { type = "integer", description = "Maximum Japanese characters per chunk (default 3500)." },
                    maxEntries = new { type = "integer", description = "Maximum unique entries per chunk (default 80)." }
                }
            }
        },
        new
        {
            name = "eratrans_commit_ir",
            description = "Commit Pruned-IR translations ({\"2A\": \"...\"}) using the IdMap returned by eratrans_next_ir, running Emuera Linter (placeholders, \\@...\\@ balance, HTML_PRINT attributes) before SQLite strict commit.",
            inputSchema = new
            {
                type = "object",
                properties = new
                {
                    dbPath = new { type = "string", description = "Optional path to eratrans.db." },
                    translations = new { type = "object", description = "JSON object (or JSON string) mapping 2-char alphanumeric IDs like 2A or B9 to translated strings." },
                    idMap = new { type = "object", description = "IdMap object (or JSON string) returned by eratrans_next_ir." },
                    allowPartial = new { type = "boolean", description = "Optional. Skip missing ID errors for partial commits (already-translated IDs are always skipped automatically)." }
                },
                required = new[] { "translations", "idMap" }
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
            name = "eratrans_run_batch",
            description = "Execute batch test cases in headless Emuera using snapshot/restore, variable overrides, forced_rand, runtime UI/placeholder assertions, and line coverage tracking.",
            inputSchema = new
            {
                type = "object",
                properties = new
                {
                    gameDir = new { type = "string", description = "Path to the ERA game root directory." },
                    cases = new
                    {
                        type = "array",
                        description = "Batch test cases [{caseId, funcName, varOverrides, forcedRand, inputs, useTitleFlow, autoEnsureCharacter}].",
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
                    coverageScopeFunctions = new { type = "array", items = new { type = "string" }, description = "Optional list of function names to scope the coverage denominator." }
                },
                required = new[] { "gameDir", "cases" }
            }
        }
    ];

    private sealed class McpMethodNotFoundException(string message) : Exception(message);
}
