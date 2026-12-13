using EraTrans.Core.Overlay;
using System.Text.Json;
using EraTrans.Core.Models;
using EraTrans.Core.Validation;
using EraTrans.Emuera;
using EraTrans.Host.Translation;
using EraTrans.Store;
using MinorShift.Emuera.Headless;

namespace EraTrans.Host;

public static class Program
{
    public static int Main(string[] args)
    {
        if (args.Length == 0 || args.Contains("--help") || args.Contains("-h"))
        {
            PrintHelp();
            return 0;
        }

        string cmd = args[0].ToLowerInvariant();
        string? GetArg(string name)
        {
            int idx = Array.IndexOf(args, name);
            return (idx >= 0 && idx + 1 < args.Length) ? args[idx + 1] : null;
        }

        try
        {
            return cmd switch
            {
                "init" => RunInit(GetArg("--game"), GetArg("--db") ?? "eratrans.db"),
                "stats" => RunStats(GetArg("--db") ?? "eratrans.db"),
                "next-ir" => RunNextIr(
                    GetArg("--db") ?? "eratrans.db",
                    GetArg("--tier"),
                    int.TryParse(GetArg("--max-chars"), out int mc2) ? mc2 : AgentTranslationDefaults.DefaultMaxChunkChars,
                    int.TryParse(GetArg("--max-entries"), out int me2) ? me2 : AgentTranslationDefaults.DefaultMaxChunkEntries,
                    !args.Contains("--no-csv-first"),
                    GetArg("--file-prefix"),
                    int.TryParse(GetArg("--lease-seconds"), out int ls) ? ls : 600),
                "commit-ir" => RunCommitIr(
                    GetArg("--db") ?? "eratrans.db",
                    GetArg("--batch") ?? throw new InvalidOperationException("Missing --batch <batchId>"),
                    GetArg("--in") ?? GetArg("--translations"),
                    args.Contains("--allow-partial", StringComparer.OrdinalIgnoreCase)),
                "release-batch" => RunReleaseBatch(
                    GetArg("--db") ?? "eratrans.db",
                    GetArg("--batch") ?? throw new InvalidOperationException("Missing --batch <batchId>")),
                "list-batches" => RunListBatches(
                    GetArg("--db") ?? "eratrans.db",
                    GetArg("--status") ?? "leased",
                    int.TryParse(GetArg("--limit"), out int lblim) ? lblim : 50),
                "progress-by-file" => RunProgressByFile(
                    GetArg("--db") ?? "eratrans.db",
                    GetArg("--tier"),
                    GetArg("--file-prefix"),
                    int.TryParse(GetArg("--group-depth"), out int gd) ? gd : 0,
                    args.Contains("--only-pending"),
                    int.TryParse(GetArg("--limit"), out int pflim) ? pflim : 200),
                "inspect-context" => RunInspectContext(
                    GetArg("--db") ?? "eratrans.db",
                    GetArg("--file"),
                    GetArg("--func"),
                    int.TryParse(GetArg("--line"), out int al) ? al : null,
                    int.TryParse(GetArg("--window"), out int win) ? win : 20,
                    int.TryParse(GetArg("--limit"), out int iclim) ? iclim : 80,
                    int.TryParse(GetArg("--offset"), out int icoff) ? icoff : 0),
                "translate" => RunTranslate(
                    dbPath: GetArg("--db") ?? "eratrans.db",
                    tierArg: GetArg("--tier"),
                    apiBase: GetArg("--api-base")
                        ?? Environment.GetEnvironmentVariable("ERATRANS_API_BASE")
                        ?? Environment.GetEnvironmentVariable("OPENAI_API_BASE")
                        ?? "https://api.openai.com/v1",
                    apiKey: GetArg("--api-key")
                        ?? Environment.GetEnvironmentVariable("ERATRANS_API_KEY")
                        ?? Environment.GetEnvironmentVariable("OPENAI_API_KEY"),
                    model: GetArg("--model")
                        ?? Environment.GetEnvironmentVariable("ERATRANS_MODEL")
                        ?? Environment.GetEnvironmentVariable("OPENAI_MODEL")
                        ?? "gpt-4o-mini",
                    maxChars: int.TryParse(GetArg("--max-chars"), out int tmc) ? tmc : AgentTranslationDefaults.DefaultMaxChunkChars,
                    maxEntries: int.TryParse(GetArg("--max-entries"), out int tme) ? tme : AgentTranslationDefaults.DefaultMaxChunkEntries,
                    maxChunks: int.TryParse(GetArg("--max-chunks"), out int tmch) ? tmch : 0,
                    concurrency: int.TryParse(GetArg("--concurrency"), out int tcon) ? tcon : 1,
                    csvFirst: !args.Contains("--no-csv-first"),
                    dryRun: args.Contains("--dry-run")),
                "export" => RunExport(GetArg("--db") ?? "eratrans.db", GetArg("--out") ?? "overlay.json"),
                "apply" => RunApply(
                    GetArg("--game"),
                    GetArg("--db") ?? "eratrans.db",
                    GetArg("--out"),
                    preserveCsvIdentifiers: !args.Contains("--raw-csv"),
                    verify: args.Contains("--verify")),
                "query" => RunQuery(
                    GetArg("--db") ?? "eratrans.db",
                    GetArg("--file"),
                    GetArg("--func"),
                    GetArg("--stage"),
                    GetArg("--search"),
                    GetArg("--hash"),
                    int.TryParse(GetArg("--limit"), out int qlim) ? qlim : 50,
                    int.TryParse(GetArg("--offset"), out int qoff) ? qoff : 0),
                "update-text" => RunUpdateText(
                    GetArg("--db") ?? "eratrans.db",
                    GetArg("--hash"),
                    GetArg("--translation"),
                    GetArg("--stage"),
                    strict: !args.Contains("--no-strict")),
                "reset-texts" => RunResetTexts(
                    GetArg("--db") ?? "eratrans.db",
                    GetArg("--hash"),
                    GetArg("--file"),
                    GetArg("--func"),
                    GetArg("--from-stage"),
                    includeVerified: args.Contains("--include-verified")),
                "verify" => RunVerify(GetArg("--game"), GetArg("--baseline")),
                "lint" => RunLint(GetArg("--db") ?? "eratrans.db", int.TryParse(GetArg("--max-printc-width"), out int lpw) ? lpw : TranslationLinter.DefaultMaxPrintCWidth, int.TryParse(GetArg("--limit"), out int llim) ? llim : 200),
                "glossary-list" => RunGlossaryList(
                    GetArg("--db") ?? "eratrans.db",
                    GetArg("--table"),
                    args.Contains("--translated-only"),
                    int.TryParse(GetArg("--limit"), out int lim) ? lim : 200),
                "glossary-set" => RunGlossarySet(
                    GetArg("--db") ?? "eratrans.db",
                    GetArg("--table"),
                    GetArg("--original"),
                    GetArg("--translation"),
                    args.Contains("--verified")),
                "run-batch" => RunBatchCli(
                    GetArg("--game"),
                    GetArg("--cases"),
                    int.TryParse(GetArg("--max-width"), out int mw) ? mw : 0,
                    args.Contains("--smoke"),
                    GetArg("--overlay")),
                "mcp" => RunMcp(GetArg("--db") ?? "eratrans.db"),
                _ => Fail($"Unknown command: {cmd}")
            };
        }
        catch (Exception ex)
        {
            return Fail(ex.Message);
        }
    }

    private static int RunInit(string? gameDir, string dbPath)
    {
        if (string.IsNullOrWhiteSpace(gameDir)) return Fail("Missing --game <dir>");
        var extractor = new AstExtractor();
        var bundle = extractor.ExtractFromGame(gameDir);
        using var store = new SqliteStore(dbPath);
        var diff = store.SaveExtractionWithDiff(bundle);
        Console.WriteLine(JsonSerializer.Serialize(new
        {
            ok = true,
            dbPath,
            functionCount = bundle.Functions.Count,
            occurrenceCount = bundle.Items.Count,
            diagnostics = bundle.Diagnostics,
            diff
        }, AgentTranslationDefaults.JsonOpts));
        return 0;
    }

    private static int RunStats(string dbPath)
    {
        using var store = new SqliteStore(dbPath);
        var stats = store.GetStats();
        Console.WriteLine(JsonSerializer.Serialize(new { ok = true, dbPath, stats }, AgentTranslationDefaults.JsonOpts));
        return 0;
    }

    private static int RunNextIr(
        string dbPath,
        string? tierArg,
        int maxChars,
        int maxEntries,
        bool csvFirst,
        string? filePrefix,
        int leaseSeconds)
    {
        var tier = ParseOptionalTranslationTier(tierArg, "--tier")
            ?? TranslationTier.L1_CoreSkeleton;

        using var store = new SqliteStore(dbPath);
        var proto = new PrunedIrProtocol();
        var payload = proto.BuildNextIr(store, tier, maxChars, maxEntries, csvFirst, filePrefix, leaseSeconds);
        if (payload is null)
        {
            Console.WriteLine(JsonSerializer.Serialize(new { ok = true, payload = (object?)null }, AgentTranslationDefaults.JsonOpts));
            return 0;
        }
        Console.WriteLine(JsonSerializer.Serialize(payload, AgentTranslationDefaults.JsonOpts));
        return 0;
    }

    private static int RunCommitIr(string dbPath, string batchId, string? inPath, bool allowPartial)
    {
        string aiJson = !string.IsNullOrWhiteSpace(inPath)
            ? File.ReadAllText(inPath)
            : Console.In.ReadToEnd();
        if (string.IsNullOrWhiteSpace(aiJson))
            throw new InvalidOperationException("Missing translations JSON (pass --in <file> or pipe via stdin).");

        using var store = new SqliteStore(dbPath);
        var proto = new PrunedIrProtocol();
        var result = proto.CommitIr(store, batchId, aiJson, allowPartial);
        Console.WriteLine(JsonSerializer.Serialize(result, AgentTranslationDefaults.JsonOpts));
        return result.Ok ? 0 : 2;
    }

    private static int RunTranslate(
        string dbPath,
        string? tierArg,
        string apiBase,
        string? apiKey,
        string model,
        int maxChars,
        int maxEntries,
        int maxChunks,
        int concurrency,
        bool csvFirst,
        bool dryRun)
    {
        var tier = ParseOptionalTranslationTier(tierArg, "--tier")
            ?? TranslationTier.L1_CoreSkeleton;

        if (!dryRun && string.IsNullOrWhiteSpace(apiKey) && apiBase.Contains("openai.com", StringComparison.OrdinalIgnoreCase))
        {
            return Fail("Missing API key. Pass --api-key <key> or set ERATRANS_API_KEY / OPENAI_API_KEY (or use --dry-run).");
        }

        using var store = new SqliteStore(dbPath);
        using var llm = dryRun ? null : new OpenAiCompatibleLlmClient(apiBase, apiKey ?? "", model);
        var translator = new BatchTranslator(store, llm);

        var options = new BatchTranslateOptions(
            Tier: tier,
            MaxChars: maxChars,
            MaxEntries: maxEntries,
            MaxChunks: maxChunks,
            Concurrency: concurrency,
            CsvFirst: csvFirst,
            DryRun: dryRun
        );

        var progressLock = new object();
        var report = translator.RunAsync(options, p =>
        {
            lock (progressLock)
            {
                string repairedTag = p.ChunkRepaired > 0 ? $" (repaired {p.ChunkRepaired})" : "";
                Console.Error.WriteLine(
                    $"[{p.Phase}] #{p.ChunksProcessed} {p.RelFile} | +{p.ChunkAccepted}/{p.ChunkAttempted}{repairedTag} | total={p.TotalAccepted} | pending={p.TotalPendingRemaining} | {p.Elapsed.TotalSeconds:F1}s");
            }
        }).GetAwaiter().GetResult();

        Console.WriteLine(JsonSerializer.Serialize(new
        {
            ok = !report.StoppedDueToZeroProgress,
            dbPath,
            model = dryRun ? null : model,
            report
        }, AgentTranslationDefaults.JsonOpts));
        return report.StoppedDueToZeroProgress ? 2 : 0;
    }

    private static int RunExport(string dbPath, string outPath)
    {
        using var store = new SqliteStore(dbPath);
        int exported = store.ExportOverlayPack(outPath);
        Console.WriteLine(JsonSerializer.Serialize(new { ok = true, dbPath, outPath, exported }, AgentTranslationDefaults.JsonOpts));
        return 0;
    }

    private static int RunApply(
        string? gameDir,
        string dbPath,
        string? outDir,
        bool preserveCsvIdentifiers,
        bool verify)
    {
        if (string.IsNullOrWhiteSpace(gameDir)) return Fail("Missing --game <dir>");
        if (string.IsNullOrWhiteSpace(outDir)) return Fail("Missing --out <dir>");

        var result = ApplyWorkflow.Execute(gameDir, outDir, dbPath, preserveCsvIdentifiers, verify);
        Console.WriteLine(JsonSerializer.Serialize(result, AgentTranslationDefaults.JsonOpts));
        return result.Ok ? 0 : 2;
    }

    private static int RunReleaseBatch(string dbPath, string batchId)
    {
        using var store = new SqliteStore(dbPath);
        bool released = store.ReleaseBatch(batchId);
        Console.WriteLine(JsonSerializer.Serialize(new { ok = true, dbPath, batchId, released }, AgentTranslationDefaults.JsonOpts));
        return 0;
    }

    private static int RunListBatches(string dbPath, string status, int limit)
    {
        using var store = new SqliteStore(dbPath);
        var batches = store.ListIrBatches(status, limit);
        Console.WriteLine(JsonSerializer.Serialize(new { ok = true, dbPath, count = batches.Count, batches }, AgentTranslationDefaults.JsonOpts));
        return 0;
    }

    private static int RunProgressByFile(
        string dbPath,
        string? tierArg,
        string? filePrefix,
        int groupDepth,
        bool onlyPending,
        int limit)
    {
        TranslationTier? tier = ParseOptionalTranslationTier(tierArg, "--tier");
        using var store = new SqliteStore(dbPath);
        var files = store.GetProgressByFile(tier, filePrefix, groupDepth, onlyPending, limit);
        Console.WriteLine(JsonSerializer.Serialize(new { ok = true, dbPath, count = files.Count, files }, AgentTranslationDefaults.JsonOpts));
        return 0;
    }

    private static int RunInspectContext(
        string dbPath,
        string? relFile,
        string? funcName,
        int? aroundLine,
        int window,
        int limit,
        int offset)
    {
        using var store = new SqliteStore(dbPath);
        var items = store.InspectContext(relFile, funcName, aroundLine, window, limit, offset);
        Console.WriteLine(JsonSerializer.Serialize(new { ok = true, dbPath, count = items.Count, items }, AgentTranslationDefaults.JsonOpts));
        return 0;
    }

    private static int RunQuery(
        string dbPath,
        string? relFile,
        string? funcName,
        string? stageArg,
        string? search,
        string? textHash,
        int limit,
        int offset)
    {
        TextStage? stage = ParseOptionalTextStage(stageArg, "--stage");
        using var store = new SqliteStore(dbPath);
        var result = store.QueryTexts(relFile, funcName, stage, search, textHash, limit, offset);
        Console.WriteLine(JsonSerializer.Serialize(new { ok = true, dbPath, totalMatched = result.TotalMatched, items = result.Items }, AgentTranslationDefaults.JsonOpts));
        return 0;
    }

    private static int RunUpdateText(
        string dbPath,
        string? textHash,
        string? translation,
        string? stageArg,
        bool strict)
    {
        if (string.IsNullOrWhiteSpace(textHash)) return Fail("Missing --hash <textHash>");
        TextStage? stage = ParseOptionalTextStage(stageArg, "--stage");
        using var store = new SqliteStore(dbPath);
        var report = store.UpdateText(textHash, translation, stage, strict);
        Console.WriteLine(JsonSerializer.Serialize(new { ok = report.RejectedCount == 0, dbPath, report }, AgentTranslationDefaults.JsonOpts));
        return report.RejectedCount == 0 ? 0 : 2;
    }

    private static int RunResetTexts(
        string dbPath,
        string? textHash,
        string? relFile,
        string? funcName,
        string? fromStageArg,
        bool includeVerified)
    {
        TextStage? fromStage = ParseOptionalTextStage(fromStageArg, "--from-stage");
        IReadOnlyList<string>? hashes = string.IsNullOrWhiteSpace(textHash) ? null : [textHash];
        using var store = new SqliteStore(dbPath);
        var report = store.ResetTexts(hashes, relFile, funcName, fromStage, includeVerified);
        Console.WriteLine(JsonSerializer.Serialize(new { ok = true, dbPath, report }, AgentTranslationDefaults.JsonOpts));
        return 0;
    }

    private static TranslationTier? ParseOptionalTranslationTier(string? raw, string argName)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return null;
        if (!Enum.TryParse<TranslationTier>(raw.Trim(), true, out var parsed) || !Enum.IsDefined(parsed))
            throw new ArgumentException($"Invalid {argName} '{raw}'. Allowed values: L0_DeadOrNoise, L1_CoreSkeleton, L2_ReachableGameplay, L3_BulkContentAndKojo.");
        return parsed;
    }

    private static TextStage? ParseOptionalTextStage(string? raw, string argName)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return null;
        if (!Enum.TryParse<TextStage>(raw.Trim(), true, out var parsed) || !Enum.IsDefined(parsed))
            throw new ArgumentException($"Invalid {argName} '{raw}'. Allowed values: Pending, Ignored, Translated, Verified.");
        return parsed;
    }

    private static int RunVerify(string? gameDir, string? baselineDir)
    {
        if (string.IsNullOrWhiteSpace(gameDir)) return Fail("Missing --game <dir>");

        var verifier = new EmueraVerifier();
        if (!string.IsNullOrWhiteSpace(baselineDir))
        {
            var diff = verifier.VerifyWithBaseline(gameDir, baselineDir);
            bool ok = diff.NewLevel2 <= 0 && diff.NewLevel3 <= 0;
            Console.WriteLine(JsonSerializer.Serialize(new
            {
                ok,
                report = diff.Report,
                baseline = diff.Baseline,
                newLevel1 = diff.NewLevel1,
                newLevel2 = diff.NewLevel2,
                newLevel3 = diff.NewLevel3,
                newDiagnostics = diff.NewDiagnostics
            }, AgentTranslationDefaults.JsonOpts));
            return ok ? 0 : 1;
        }

        var report = verifier.Verify(gameDir);
        Console.WriteLine(JsonSerializer.Serialize(new
        {
            ok = report.Success,
            report,
            baseline = (EmueraVerifyReport?)null,
            newLevel1 = (int?)null,
            newLevel2 = (int?)null,
            newLevel3 = (int?)null,
            newDiagnostics = (IReadOnlyList<EmueraDiagnosticItem>?)null
        }, AgentTranslationDefaults.JsonOpts));
        return report.Success ? 0 : 1;
    }

    private static int RunLint(string dbPath, int maxPrintCWidth, int limit)
    {
        using var store = new SqliteStore(dbPath);
        var report = store.LintTranslations(maxPrintCWidth, limit);
        Console.WriteLine(JsonSerializer.Serialize(new { ok = report.ErrorCount == 0, dbPath, report }, AgentTranslationDefaults.JsonOpts));
        return report.ErrorCount == 0 ? 0 : 2;
    }

    private static int RunGlossaryList(string dbPath, string? table, bool onlyTranslated, int limit)
    {
        using var store = new SqliteStore(dbPath);
        var entries = store.GetGlossaryEntries(table, onlyTranslated, limit);
        Console.WriteLine(JsonSerializer.Serialize(new { ok = true, dbPath, count = entries.Count, entries }, AgentTranslationDefaults.JsonOpts));
        return 0;
    }

    private static int RunGlossarySet(string dbPath, string? table, string? original, string? translation, bool verified)
    {
        List<GlossaryEntry> entries;
        if (!string.IsNullOrWhiteSpace(table) && !string.IsNullOrWhiteSpace(original) && translation != null)
        {
            entries = [new GlossaryEntry(table, original, translation, verified)];
        }
        else
        {
            string stdin = Console.In.ReadToEnd();
            entries = JsonSerializer.Deserialize<List<GlossaryEntry>>(stdin, AgentTranslationDefaults.JsonOpts) ?? [];
        }

        using var store = new SqliteStore(dbPath);
        int upserted = store.UpsertGlossaryEntries(entries);
        Console.WriteLine(JsonSerializer.Serialize(new { ok = true, dbPath, upserted }, AgentTranslationDefaults.JsonOpts));
        return 0;
    }

    private static int RunBatchCli(string? gameDir, string? casesPath, int maxWidthChars, bool smoke, string? overlayPath)
    {
        if (string.IsNullOrWhiteSpace(gameDir)) return Fail("Missing --game <dir>");
        List<BatchTestCase> cases = [];
        if (!smoke && !string.IsNullOrWhiteSpace(casesPath))
        {
            cases = JsonSerializer.Deserialize<List<BatchTestCase>>(File.ReadAllText(casesPath), AgentTranslationDefaults.JsonOpts) ?? [];
        }
        else if (!smoke && Console.IsInputRedirected)
        {
            string stdin = Console.In.ReadToEnd();
            if (!string.IsNullOrWhiteSpace(stdin))
                cases = JsonSerializer.Deserialize<List<BatchTestCase>>(stdin, AgentTranslationDefaults.JsonOpts) ?? [];
        }

        bool isSmoke = smoke || cases.Count == 0;
        if (isSmoke)
        {
            cases = [new BatchTestCase("smoke_title", "SYSTEM_TITLE", Inputs: null, UseTitleFlow: true, AutoEnsureCharacter: true)];
        }

        I18nOverlay? overlay = !string.IsNullOrWhiteSpace(overlayPath)
            ? I18nOverlay.LoadFromFile(overlayPath)
            : null;
        using var session = new HeadlessRuntimeSession();
        session.Initialize(gameDir, overlay != null ? overlay.Translate : null);
        var report = session.RunBatch(new BatchRunRequest(cases, MaxLineWidthChars: maxWidthChars));
        Console.WriteLine(JsonSerializer.Serialize(new
        {
            ok = report.FailedCases == 0,
            smokeMode = isSmoke,
            overlayApplied = overlay != null,
            report
        }, AgentTranslationDefaults.JsonOpts));
        return report.FailedCases == 0 ? 0 : 2;
    }

    private static int RunMcp(string dbPath)
    {
        var server = new McpServer(dbPath);
        server.Run(Console.In, Console.Out);
        return 0;
    }

    private static int Fail(string error)
    {
        Console.WriteLine(JsonSerializer.Serialize(new { ok = false, error }, AgentTranslationDefaults.JsonOpts));
        return 1;
    }

    private static void PrintHelp()
    {
        Console.WriteLine("""
            EraTrans v2 — AI-Agent Native ERA Localization Tool
            Commands:
              init      --game <dir> --db <path>     Analyze call graph & extract deduplicated SQLite DB
              stats     --db <path>                  Show L0-L3 translation progress statistics
              next-ir   --db <path> [--tier L1_...] [--no-csv-first] [--file-prefix P]  Lease Pruned-IR batch for AI
              commit-ir --db <path> --batch <batchId> [--in <tr.json>] [--allow-partial] Commit {"id":"trans"} JSON by batchId
              release-batch --db <path> --batch <batchId>  Release an active leased batchId early
              list-batches  --db <path> [--status leased] [--limit 50]  List IR batch leases
              progress-by-file --db <path> [--tier L1_...] [--file-prefix P] [--group-depth N] [--only-pending]  Progress by file/dir
              inspect-context  --db <path> [--file F] [--func FN] [--line N] [--window 20]  Inspect adjacent context lines
              query     --db <path> [--file F] [--func FN] [--stage S] [--search Q] [--hash H]  Query text entries
              update-text --db <path> --hash H [--translation T] [--stage S]  Update single entry
              reset-texts --db <path> [--hash H] [--file F] [--func FN] [--from-stage S]  Reset entries to Pending
              translate --db <path> [--tier L1_...]  Run automated LLM batch translation with CSV-first glossary & retry
                        [--api-base <url>] [--api-key <key>] [--model <name>]
                        [--max-chars 4000] [--max-entries 80] [--max-chunks 0]
                        [--concurrency 1] [--no-csv-first] [--dry-run]
              export    --db <path> --out <file>     Export non-destructive runtime overlay.json
              apply     --game <dir> --db <path> --out <dir>  Write translations back (preserves CSV IDs by default)
                        [--raw-csv] [--verify]
              verify    --game <dir> [--baseline <origDir>]  Run headless EmueraAnalyzer verification
              lint      --db <path> [--max-printc-width 28] [--limit 200]  Run static format & width lint
              glossary-list --db <path> [--table T] [--translated-only]  List glossary terms
              glossary-set  --db <path> [--table T --original O --translation X]  Upsert glossary terms
              run-batch   --game <dir> [--smoke] [--cases f.json] [--max-width N]  Run headless batch/smoke test
              mcp       [--db <path>]                Run stdio MCP Server for AI Agents
            """);
    }
}
