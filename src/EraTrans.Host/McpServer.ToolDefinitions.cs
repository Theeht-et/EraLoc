namespace EraTrans.Host;

public sealed partial class McpServer
{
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
}
