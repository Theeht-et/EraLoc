namespace EraLoc.Host;

public sealed partial class McpServer
{
    private static object[] GetToolDefinitions() =>
    [
        new
        {
            name = "eraloc_init",
            description = "Analyze an ERA game's ERB/CSV files via Emuera.Core AST + call graph and initialize/refresh the deduplicated SQLite localization database.",
            inputSchema = new
            {
                type = "object",
                properties = new
                {
                    gameDir = new { type = "string", description = "Path to the ERA game root directory (containing ERB/ and CSV/)." },
                    dbPath = new { type = "string", description = "Optional path to eraloc.db." },
                    seedBuiltinGlossary = new { type = "boolean", description = "Automatically pre-fill matching glossary terms and exact Pending entries from the built-in ERA dictionary (default true)." }
                },
                required = new[] { "gameDir" }
            }
        },
        new
        {
            name = "eraloc_stats",
            description = "Get translation progress statistics broken down by L0-L3 tier and stage.",
            inputSchema = new
            {
                type = "object",
                properties = new
                {
                    dbPath = new { type = "string", description = "Optional path to eraloc.db." }
                }
            }
        },
        new
        {
            name = "eraloc_next_ir",
            description = "Lease the next pending translation chunk in token-saving Pruned-IR format (batch-scoped short IDs e.g. 7A3.2A/7A3.B9, branch diff, inline [CONCAT_GROUP], mini-glossary) with concurrency-safe server-side batchId.",
            inputSchema = new
            {
                type = "object",
                properties = new
                {
                    dbPath = new { type = "string", description = "Optional path to eraloc.db." },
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
            name = "eraloc_commit_ir",
            description = "Commit Pruned-IR translations ({\"7A3.2A\": \"...\"}) by batchId returned from eraloc_next_ir, running Emuera Linter and glossary consistency checks during SQLite strict commit.",
            inputSchema = new
            {
                type = "object",
                properties = new
                {
                    dbPath = new { type = "string", description = "Optional path to eraloc.db." },
                    batchId = new { type = "string", description = "Leased batchId returned by eraloc_next_ir." },
                    translations = new { type = "object", description = "JSON object (or JSON string) mapping batch-scoped short IDs like 7A3.2A or 7A3.B9 to translated strings." },
                    allowPartial = new { type = "boolean", description = "Optional. Skip missing ID errors for partial commits (already-translated IDs are always skipped automatically)." }
                },
                required = new[] { "batchId", "translations" }
            }
        },
        new
        {
            name = "eraloc_auto_translate",
            description = "Run external OpenAI-compatible API batch translation using the exact same Pruned-IR lease/commit/release pipeline as eraloc_next_ir + eraloc_commit_ir. API settings default to ERALOC_API_BASE/OPENAI_API_BASE, ERALOC_API_KEY/OPENAI_API_KEY, ERALOC_MODEL/OPENAI_MODEL.",
            inputSchema = new
            {
                type = "object",
                properties = new
                {
                    dbPath = new { type = "string", description = "Optional path to eraloc.db." },
                    tier = new { type = "string", description = "TranslationTier (L1_CoreSkeleton, L2_ReachableGameplay, L3_BulkContentAndKojo). Default: L1_CoreSkeleton." },
                    filePrefix = new { type = "string", description = "Optional relative file prefix filter (e.g. ERB/KOJO/)." },
                    maxChars = new { type = "integer", description = "Maximum Japanese characters per chunk (default 4000)." },
                    maxEntries = new { type = "integer", description = "Maximum unique entries per chunk (default 80)." },
                    maxChunks = new { type = "integer", description = "Maximum chunks to process in this call (0 = unlimited, default 0)." },
                    concurrency = new { type = "integer", description = "Parallel API worker count (default 3)." },
                    csvFirst = new { type = "boolean", description = "Prioritize CSV entries before ERB entries (default true)." },
                    leaseSeconds = new { type = "integer", description = "Batch lease duration in seconds (default 600)." },
                    apiBase = new { type = "string", description = "Optional OpenAI-compatible API base URL." },
                    apiKey = new { type = "string", description = "Optional API key." },
                    model = new { type = "string", description = "Optional model name." },
                    dryRun = new { type = "boolean", description = "Preview one leased Pruned-IR prompt without calling the API (default false)." }
                }
            }
        },
        new
        {
            name = "eraloc_export",
            description = "Export translated entries from SQLite to a non-destructive runtime overlay.json pack.",
            inputSchema = new
            {
                type = "object",
                properties = new
                {
                    dbPath = new { type = "string", description = "Optional path to eraloc.db." },
                    outPath = new { type = "string", description = "Output path for overlay.json." }
                }
            }
        },
        new
        {
            name = "eraloc_export_pending",
            description = "Export pending entries into launcher-AST skeletons (*.ast.txt) with scrambled unambiguous short IDs, _idmap.json, and _manifest.json.",
            inputSchema = new
            {
                type = "object",
                properties = new
                {
                    dbPath = new { type = "string", description = "Optional path to eraloc.db." },
                    outPath = new { type = "string", description = "Target output directory (or file path when singleFile=true)." },
                    tier = new { type = "string", description = "Optional tier filter: L1_CoreSkeleton (default), L2_ReachableGameplay, L3_BulkContentAndKojo, or 'all'." },
                    filePrefix = new { type = "string", description = "Optional relative file prefix filter (e.g. 'ERB/KOJO/' or 'CSV/')." },
                    csvOnly = new { type = "boolean", description = "Export CSV entries only." },
                    erbOnly = new { type = "boolean", description = "Export ERB/ERH entries only." },
                    singleFile = new { type = "boolean", description = "Export all matching items into one JSON file instead of per-file directory + _manifest.json (default false)." },
                    gameDir = new { type = "string", description = "Game root directory (required when exporting ERB files to build launcher AST skeletons)." },
                    clean = new { type = "boolean", description = "Delete stale *.json, *.ast.txt, and empty subdirectories under outPath before exporting (default false)." }
                },
                required = new[] { "outPath" }
            }
        },
        new
        {
            name = "eraloc_import",
            description = "Bulk import flat {\"ID\":\"zh\"} or {\"text_hash\":\"zh\"} JSON file/directory (auto-maps short IDs via _idmap.json; skips _manifest.json, _idmap.json, and empty translations) with TranslationLinter validation.",
            inputSchema = new
            {
                type = "object",
                properties = new
                {
                    dbPath = new { type = "string", description = "Optional path to eraloc.db." },
                    inPath = new { type = "string", description = "Path to a translated JSON file or directory containing exported JSON packs." },
                    strict = new { type = "boolean", description = "Enable strict placeholder/structure lint gate (default true)." },
                    checkGlossary = new { type = "boolean", description = "Validate against translated CSV glossary terms (default true)." }
                },
                required = new[] { "inPath" }
            }
        },
        new
        {
            name = "eraloc_lint",
            description = "Run standalone lease-free TranslationLinter checks across translated entries in SQLite.",
            inputSchema = new
            {
                type = "object",
                properties = new
                {
                    dbPath = new { type = "string", description = "Optional path to eraloc.db." },
                    gameDir = new { type = "string", description = "Optional game directory to read emuera.config PRINTC width." },
                    limit = new { type = "integer", description = "Maximum lint issues to return (default 200)." },
                    includeFormat = new { type = "boolean", description = "Include placeholder/format/PRINTC checks (default true)." },
                    includeGlossary = new { type = "boolean", description = "Include CSV glossary consistency checks (default true)." }
                }
            }
        },
        new
        {
            name = "eraloc_apply",
            description = "Write translated entries back to a new output directory using exact UTF-8 spans with zero-.als numeric-lowered linkage (lowering CSV/ERB subscripts and GETNUM to numeric indices while syncing *NAME/CSTR logic comparisons).",
            inputSchema = new
            {
                type = "object",
                properties = new
                {
                    gameDir = new { type = "string", description = "Original source game directory." },
                    outDir = new { type = "string", description = "Target output directory (must differ from gameDir)." },
                    dbPath = new { type = "string", description = "Optional path to eraloc.db." }
                },
                required = new[] { "gameDir", "outDir" }
            }
        },
        new
        {
            name = "eraloc_glossary_list",
            description = "List extracted CSV glossary terms (ABL, TALENT, TRAIN, ITEM, CHARA, etc.) from SQLite.",
            inputSchema = new
            {
                type = "object",
                properties = new
                {
                    dbPath = new { type = "string", description = "Optional path to eraloc.db." },
                    table = new { type = "string", description = "Optional table filter (e.g. ABL, TALENT, CHARA)." },
                    onlyTranslated = new { type = "boolean", description = "Only return terms that already have translations." },
                    limit = new { type = "integer", description = "Maximum entries to return (default 200)." }
                }
            }
        },
        new
        {
            name = "eraloc_glossary_seed",
            description = "Seed matching terms and pre-translate exact Pending entries from the built-in ERA dictionary without overwriting existing or verified translations.",
            inputSchema = new
            {
                type = "object",
                properties = new
                {
                    dbPath = new { type = "string", description = "Optional path to eraloc.db." },
                    includeErbExact = new { type = "boolean", description = "Also pre-translate exact non-CSV (ERB/UI) Pending matches (default true)." }
                }
            }
        },
        new
        {
            name = "eraloc_glossary_upsert",
            description = "Insert or update verified glossary terms in SQLite.",
            inputSchema = new
            {
                type = "object",
                properties = new
                {
                    dbPath = new { type = "string", description = "Optional path to eraloc.db." },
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
            name = "eraloc_release_batch",
            description = "Manually release an active leased batchId so remaining pending entries can be leased immediately by other agents.",
            inputSchema = new
            {
                type = "object",
                properties = new
                {
                    dbPath = new { type = "string", description = "Optional path to eraloc.db." },
                    batchId = new { type = "string", description = "Leased batchId to release." }
                },
                required = new[] { "batchId" }
            }
        },
        new
        {
            name = "eraloc_list_batches",
            description = "List active or historical IR batch leases (batchId, tier, status, leasedUntil, itemCount, pendingItemCount, sampleRelFile).",
            inputSchema = new
            {
                type = "object",
                properties = new
                {
                    dbPath = new { type = "string", description = "Optional path to eraloc.db." },
                    status = new { type = "string", description = "Optional status filter: leased (default), committed, released, all." },
                    limit = new { type = "integer", description = "Max batches to return (default 50, max 200)." }
                }
            }
        },
        new
        {
            name = "eraloc_progress_by_file",
            description = "Aggregate translation progress (totalUnique, pending, translated, verified, ignored, leased, pendingChars) by file or directory prefix for subagent sharding.",
            inputSchema = new
            {
                type = "object",
                properties = new
                {
                    dbPath = new { type = "string", description = "Optional path to eraloc.db." },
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
            name = "eraloc_inspect_context",
            description = "Read-only context browser: inspect adjacent translated and pending lines in line-number order for a file or function (useful for checking character/CSV context and dialogue flow).",
            inputSchema = new
            {
                type = "object",
                properties = new
                {
                    dbPath = new { type = "string", description = "Optional path to eraloc.db." },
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
            name = "eraloc_query_texts",
            description = "Search or inspect extracted text entries and their current translation/stage by file, function, stage, keyword, or textHash.",
            inputSchema = new
            {
                type = "object",
                properties = new
                {
                    dbPath = new { type = "string", description = "Optional path to eraloc.db." },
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
            name = "eraloc_update_text",
            description = "Directly update a single text entry translation and/or stage (Pending, Ignored, Translated, Verified) by textHash.",
            inputSchema = new
            {
                type = "object",
                properties = new
                {
                    dbPath = new { type = "string", description = "Optional path to eraloc.db." },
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
            name = "eraloc_reset_texts",
            description = "Reset translated/ignored entries back to Pending by textHashes, relFile, funcName, or fromStage (Verified entries are protected unless includeVerified=true).",
            inputSchema = new
            {
                type = "object",
                properties = new
                {
                    dbPath = new { type = "string", description = "Optional path to eraloc.db." },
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
            name = "eraloc_test",
            description = "Unified tiered test engine (fast / standard / full) combining DB lint, incremental or full Emuera baseline verification, headless runtime smoke + DB-targeted translated function execution + HTML_PRINT parsing + auto-explore button probing, translated-line coverage cross-check, and unextracted Japanese scan.",
            inputSchema = new
            {
                type = "object",
                properties = new
                {
                    gameDir = new { type = "string", description = "Target/patched game directory to test." },
                    baselineDir = new { type = "string", description = "Optional original game directory for baseline diff." },
                    dbPath = new { type = "string", description = "Optional path to eraloc.db for lint, targeted function selection, and coverage cross-check." },
                    profile = new { type = "string", @enum = new[] { "fast", "standard", "full" }, description = "Test profile: fast (lint + incremental static + title smoke), standard (default: + DB-targeted functions + HTML_PRINT + auto-explore + residual JP + coverage), full (+ full baseline verify + unextracted scan)." },
                    maxFunctions = new { type = "integer", description = "Max translated functions to probe in standard/full (default 25 / 60)." },
                    autoExploreSteps = new { type = "integer", description = "Auto-explore button steps from title in standard/full (default 2)." },
                    includePreview = new { type = "boolean", description = "Include title output preview lines." },
                    maxWidthChars = new { type = "integer", description = "Optional max display width in half-width chars." },
                    shard = new { type = "string", description = "Optional BaseSweep shard selector in 'index/total' format (e.g. '1/4')." }
                },
                required = new[] { "gameDir" }
            }
        },
        new
        {
            name = "eraloc_run_batch",
            description = "Execute custom batch test cases in headless Emuera (prefer eraloc_test for routine fast/standard/full verification; use this when supplying custom test cases or overlays).",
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
                    overlayPath = new { type = "string", description = "Optional path to overlay.json to verify non-destructive runtime translation overlay in headless Emuera." },
                    includeOutputPreview = new { type = "boolean", description = "Include up to 40 rendered output lines and residual Japanese line counts per case (default false)." },
                    detectResidualJapanese = new { type = "boolean", description = "Flag any rendered output line still containing Japanese characters as RESIDUAL_JAPANESE (default false)." }
                },
                required = new[] { "gameDir" }
            }
        },
        new
        {
            name = "eraloc_read_source",
            description = "Read raw .erb or .csv source lines (auto-detecting UTF-8/UTF-16/Shift-JIS) around a line number or line range to inspect errors (SPAN_MISMATCH, Verify Level 2/3) or function definitions.",
            inputSchema = new
            {
                type = "object",
                properties = new
                {
                    gameDir = new { type = "string", description = "Path to the ERA game root directory." },
                    relFile = new { type = "string", description = "Relative path to the .erb or .csv file (e.g. ERB/MAIN.ERB or CSV/Talent.csv)." },
                    aroundLine = new { type = "integer", description = "Optional 1-based center line number to read around." },
                    contextLines = new { type = "integer", description = "Lines before/after aroundLine (default 15, max 100)." },
                    startLine = new { type = "integer", description = "Optional 1-based start line." },
                    endLine = new { type = "integer", description = "Optional 1-based end line." },
                    maxLines = new { type = "integer", description = "Maximum lines to return (default 120, max 300)." }
                },
                required = new[] { "gameDir", "relFile" }
            }
        },
        new
        {
            name = "eraloc_scan_unextracted",
            description = "Scan .erb files for non-comment Japanese lines not extracted into eraloc.db (also included in eraloc_test profile=full; use this for targeted unextracted-line inspection).",
            inputSchema = new
            {
                type = "object",
                properties = new
                {
                    gameDir = new { type = "string", description = "Path to the ERA game root directory." },
                    dbPath = new { type = "string", description = "Optional path to eraloc.db for cross-referencing extracted lines." },
                    filePrefix = new { type = "string", description = "Optional relative file prefix filter (e.g. ERB/KOJO/)." },
                    category = new { type = "string", description = "Optional category filter: CALL_ARG, VAR_ASSIGN, MULTILINE_EXPR, PRINTBUTTON_EXPR, CASE_OR_COND, OTHER." },
                    limit = new { type = "integer", description = "Max items to return (default 100, max 500)." },
                    offset = new { type = "integer", description = "Pagination offset (default 0)." }
                },
                required = new[] { "gameDir" }
            }
        },
        new
        {
            name = "eraloc_diagnostics",
            description = "Inspect persisted extraction diagnostics (TopUnresolvedCalls, SafeCall/SafeReturn stats, LogicKeyLocked samples) and browse Ignored or L0_DeadOrNoise texts so the Agent can rescue false positives via eraloc_update_text.",
            inputSchema = new
            {
                type = "object",
                properties = new
                {
                    dbPath = new { type = "string", description = "Optional path to eraloc.db." },
                    includeIgnored = new { type = "boolean", description = "Include stage=Ignored entries (default true)." },
                    includeL0 = new { type = "boolean", description = "Also include tier=L0_DeadOrNoise entries (default false)." },
                    search = new { type = "string", description = "Optional substring filter on original text." },
                    limit = new { type = "integer", description = "Max items to return (default 100, max 300)." },
                    offset = new { type = "integer", description = "Pagination offset (default 0)." }
                }
            }
        },
        new
        {
            name = "eraloc_set_call_rules",
            description = "Configure persistent Agent-reviewed CALL function allowlist/blocklist rules (after inspecting TopUnresolvedCalls with eraloc_read_source) and optionally re-extract immediately when gameDir is provided.",
            inputSchema = new
            {
                type = "object",
                properties = new
                {
                    dbPath = new { type = "string", description = "Optional path to eraloc.db." },
                    rules = new
                    {
                        type = "array",
                        description = "List of CALL function rules [{funcName, mode ('Allow'|'Block'|'Remove'), argIndices (optional 0-based int[] for Allow), note}].",
                        items = new
                        {
                            type = "object",
                            properties = new
                            {
                                funcName = new { type = "string" },
                                mode = new { type = "string", description = "Allow (extract specified argIndices or all args), Block (never extract and hide from TopUnresolvedCalls), or Remove (delete rule)." },
                                argIndices = new { type = "array", items = new { type = "integer" }, description = "Optional 0-based argument indices to extract when mode='Allow' (omit to allow all string args)." },
                                note = new { type = "string" }
                            },
                            required = new[] { "funcName", "mode" }
                        }
                    },
                    merge = new { type = "boolean", description = "Merge/upsert into existing rules (default true) or replace all rules (false)." },
                    gameDir = new { type = "string", description = "Optional game directory path; when provided, immediately re-runs extraction with the updated rules." }
                },
                required = new[] { "rules" }
            }
        }
    ];
}
