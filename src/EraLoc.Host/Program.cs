using System.Text;
using System.Text.Json;
using EraLoc.Core.Models;
using EraLoc.Core.Validation;
using EraLoc.Host.Translation;
using EraLoc.Store;
using MinorShift.Emuera.Headless;

namespace EraLoc.Host;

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
                "init" => RunInit(GetArg("--game"), GetArg("--db") ?? "eraloc.db", !args.Contains("--no-builtin-glossary")),
                "stats" => RunStats(GetArg("--db") ?? "eraloc.db"),
                "next-ir" => RunNextIr(
                    GetArg("--db") ?? "eraloc.db",
                    GetArg("--tier"),
                    int.TryParse(GetArg("--max-chars"), out int mc2) ? mc2 : AgentTranslationDefaults.DefaultMaxChunkChars,
                    int.TryParse(GetArg("--max-entries"), out int me2) ? me2 : AgentTranslationDefaults.DefaultMaxChunkEntries,
                    !args.Contains("--no-csv-first"),
                    GetArg("--file-prefix"),
                    int.TryParse(GetArg("--lease-seconds"), out int ls) ? ls : 600),
                "commit-ir" => RunCommitIr(
                    GetArg("--db") ?? "eraloc.db",
                    GetArg("--batch") ?? throw new InvalidOperationException("Missing --batch <batchId>"),
                    GetArg("--in") ?? GetArg("--translations"),
                    args.Contains("--allow-partial", StringComparer.OrdinalIgnoreCase)),
                "release-batch" => RunReleaseBatch(
                    GetArg("--db") ?? "eraloc.db",
                    GetArg("--batch") ?? throw new InvalidOperationException("Missing --batch <batchId>")),
                "list-batches" => RunListBatches(
                    GetArg("--db") ?? "eraloc.db",
                    GetArg("--status") ?? "leased",
                    int.TryParse(GetArg("--limit"), out int lblim) ? lblim : 50),
                "progress-by-file" => RunProgressByFile(
                    GetArg("--db") ?? "eraloc.db",
                    GetArg("--tier"),
                    GetArg("--file-prefix"),
                    int.TryParse(GetArg("--group-depth"), out int gd) ? gd : 0,
                    args.Contains("--only-pending"),
                    int.TryParse(GetArg("--limit"), out int pflim) ? pflim : 200),
                "inspect-context" => RunInspectContext(
                    GetArg("--db") ?? "eraloc.db",
                    GetArg("--file"),
                    GetArg("--func"),
                    int.TryParse(GetArg("--line"), out int al) ? al : null,
                    int.TryParse(GetArg("--window"), out int win) ? win : 20,
                    int.TryParse(GetArg("--limit"), out int iclim) ? iclim : 80,
                    int.TryParse(GetArg("--offset"), out int icoff) ? icoff : 0),
                "translate" => RunTranslate(
                    dbPath: GetArg("--db") ?? "eraloc.db",
                    tierArg: GetArg("--tier"),
                    apiBase: GetArg("--api-base")
                        ?? Environment.GetEnvironmentVariable("ERALOC_API_BASE")
                        ?? Environment.GetEnvironmentVariable("OPENAI_API_BASE")
                        ?? "https://api.openai.com/v1",
                    apiKey: GetArg("--api-key")
                        ?? Environment.GetEnvironmentVariable("ERALOC_API_KEY")
                        ?? Environment.GetEnvironmentVariable("OPENAI_API_KEY"),
                    model: GetArg("--model")
                        ?? Environment.GetEnvironmentVariable("ERALOC_MODEL")
                        ?? Environment.GetEnvironmentVariable("OPENAI_MODEL")
                        ?? "gpt-4o-mini",
                    maxChars: int.TryParse(GetArg("--max-chars"), out int tmc) ? tmc : AgentTranslationDefaults.DefaultMaxChunkChars,
                    maxEntries: int.TryParse(GetArg("--max-entries"), out int tme) ? tme : AgentTranslationDefaults.DefaultMaxChunkEntries,
                    maxChunks: int.TryParse(GetArg("--max-chunks"), out int tmch) ? tmch : 0,
                    concurrency: int.TryParse(GetArg("--concurrency"), out int tcon) ? tcon : 1,
                    csvFirst: !args.Contains("--no-csv-first"),
                    dryRun: args.Contains("--dry-run"),
                    filePrefix: GetArg("--file-prefix")),
                "export" => RunExport(GetArg("--db") ?? "eraloc.db", GetArg("--out") ?? "overlay.json"),
                "export-pending" => RunExportPendingCli(
                    GetArg("--db") ?? "eraloc.db",
                    GetArg("--out") ?? "pending",
                    GetArg("--tier"),
                    GetArg("--file-prefix"),
                    csvOnly: args.Contains("--csv-only") ? true : args.Contains("--erb-only") ? false : null,
                    singleFile: args.Contains("--single-file"),
                    clean: args.Contains("--clean")),
                "apply" => RunApply(
                    GetArg("--game"),
                    GetArg("--db") ?? "eraloc.db",
                    GetArg("--out"),
                    progress: !args.Contains("--no-progress")),
                "lint" => RunLintCli(
                    GetArg("--db") ?? "eraloc.db",
                    GetArg("--game"),
                    int.TryParse(GetArg("--limit"), out int llim) ? llim : 200,
                    includeFormat: !args.Contains("--no-format"),
                    includeGlossary: !args.Contains("--no-glossary")),
                "import" => RunImportCli(
                    GetArg("--db") ?? "eraloc.db",
                    GetArg("--in"),
                    strict: !args.Contains("--no-strict"),
                    checkGlossary: !args.Contains("--no-glossary")),
                "query" => RunQuery(
                    GetArg("--db") ?? "eraloc.db",
                    GetArg("--file"),
                    GetArg("--func"),
                    GetArg("--stage"),
                    GetArg("--search"),
                    GetArg("--hash"),
                    int.TryParse(GetArg("--limit"), out int qlim) ? qlim : 50,
                    int.TryParse(GetArg("--offset"), out int qoff) ? qoff : 0),
                "update-text" => RunUpdateText(
                    GetArg("--db") ?? "eraloc.db",
                    GetArg("--hash"),
                    GetArg("--translation"),
                    GetArg("--stage"),
                    strict: !args.Contains("--no-strict")),
                "reset-texts" => RunResetTexts(
                    GetArg("--db") ?? "eraloc.db",
                    GetArg("--hash"),
                    GetArg("--file"),
                    GetArg("--func"),
                    GetArg("--from-stage"),
                    includeVerified: args.Contains("--include-verified")),
                "test" => RunTestCli(
                    GetArg("--game"),
                    GetArg("--baseline"),
                    GetArg("--db"),
                    GetArg("--profile"),
                    int.TryParse(GetArg("--max-funcs"), out int tmf) ? tmf : 0,
                    int.TryParse(GetArg("--auto-explore"), out int tae) ? tae : 2,
                    args.Contains("--preview"),
                    int.TryParse(GetArg("--max-width"), out int tmw) ? tmw : 0,
                    progress: !args.Contains("--no-progress"),
                    shardSpec: GetArg("--shard")),
                "glossary-seed" => RunGlossarySeed(
                    GetArg("--db") ?? "eraloc.db",
                    !args.Contains("--csv-only")),
                "glossary-list" => RunGlossaryList(
                    GetArg("--db") ?? "eraloc.db",
                    GetArg("--table"),
                    args.Contains("--translated-only"),
                    int.TryParse(GetArg("--limit"), out int lim) ? lim : 200),
                "glossary-set" => RunGlossarySet(
                    GetArg("--db") ?? "eraloc.db",
                    GetArg("--table"),
                    GetArg("--original"),
                    GetArg("--translation"),
                    args.Contains("--verified")),
                "run-batch" => RunBatchCli(
                    GetArg("--game"),
                    GetArg("--cases"),
                    int.TryParse(GetArg("--max-width"), out int mw) ? mw : 0,
                    args.Contains("--smoke"),
                    GetArg("--overlay"),
                    args.Contains("--preview"),
                    args.Contains("--detect-residual-japanese")),
                "read-source" => RunReadSourceCli(
                    GetArg("--game"),
                    GetArg("--file"),
                    int.TryParse(GetArg("--start"), out int rsl) ? rsl : null,
                    int.TryParse(GetArg("--end"), out int rel) ? rel : null,
                    int.TryParse(GetArg("--line"), out int ral) ? ral : null,
                    int.TryParse(GetArg("--context"), out int rctx) ? rctx : 15,
                    int.TryParse(GetArg("--max-lines"), out int rml) ? rml : 120),
                "scan-unextracted" => RunScanUnextractedCli(
                    GetArg("--game"),
                    GetArg("--db") ?? "eraloc.db",
                    GetArg("--file-prefix"),
                    GetArg("--category"),
                    int.TryParse(GetArg("--limit"), out int sulim) ? sulim : 100,
                    int.TryParse(GetArg("--offset"), out int suoff) ? suoff : 0),
                "diagnostics" => RunDiagnosticsCli(
                    GetArg("--db") ?? "eraloc.db",
                    !args.Contains("--no-ignored"),
                    args.Contains("--include-l0"),
                    GetArg("--search"),
                    int.TryParse(GetArg("--limit"), out int dlim) ? dlim : 100,
                    int.TryParse(GetArg("--offset"), out int doff) ? doff : 0),
                "set-call-rules" => RunSetCallRulesCli(
                    GetArg("--db") ?? "eraloc.db",
                    GetArg("--rules") ?? GetArg("--in"),
                    !args.Contains("--replace"),
                    GetArg("--game")),
                "mcp" => RunMcp(GetArg("--db") ?? "eraloc.db"),
                _ => Fail($"Unknown command: {cmd}")
            };
        }
        catch (Exception ex)
        {
            return Fail(ex.Message);
        }
    }

    private static int RunInit(string? gameDir, string dbPath, bool seedBuiltinGlossary)
    {
        if (string.IsNullOrWhiteSpace(gameDir)) return Fail("Missing --game <dir>");
        var result = HostWorkflows.Init(gameDir, dbPath, includeStats: false, seedBuiltinGlossary: seedBuiltinGlossary);
        Console.WriteLine(JsonSerializer.Serialize(new
        {
            ok = result.Ok,
            dbPath = result.DbPath,
            functionCount = result.FunctionCount,
            occurrenceCount = result.OccurrenceCount,
            diagnostics = result.Diagnostics,
            diff = result.Diff,
            builtinGlossary = result.BuiltinGlossary
        }, AgentTranslationDefaults.JsonOpts));
        return 0;
    }

    private static int RunGlossarySeed(string dbPath, bool includeErbExact)
    {
        var report = HostWorkflows.SeedBuiltinGlossary(dbPath, includeErbExact);
        Console.WriteLine(JsonSerializer.Serialize(new { ok = true, dbPath, report }, AgentTranslationDefaults.JsonOpts));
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
        var tier = HostWorkflows.ParseOptionalTranslationTier(tierArg, "--tier")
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
        bool dryRun,
        string? filePrefix = null)
    {
        var tier = HostWorkflows.ParseOptionalTranslationTier(tierArg, "--tier")
            ?? TranslationTier.L1_CoreSkeleton;

        if (!dryRun && string.IsNullOrWhiteSpace(apiKey) && apiBase.Contains("openai.com", StringComparison.OrdinalIgnoreCase))
        {
            return Fail("Missing API key. Pass --api-key <key> or set ERALOC_API_KEY / OPENAI_API_KEY (or use --dry-run).");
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
            DryRun: dryRun,
            FilePrefix: filePrefix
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
        bool progress = true)
    {
        if (string.IsNullOrWhiteSpace(gameDir)) return Fail("Missing --game <dir>");
        if (string.IsNullOrWhiteSpace(outDir)) return Fail("Missing --out <dir>");

        Action<string>? onProgress = progress
            ? msg => { Console.Error.WriteLine(msg); Console.Error.Flush(); }
            : null;
        var result = ApplyWorkflow.Execute(gameDir, outDir, dbPath, onProgress);
        Console.WriteLine(JsonSerializer.Serialize(result, AgentTranslationDefaults.JsonOpts));
        return result.Ok ? 0 : 2;
    }

    private static int RunLintCli(
        string dbPath,
        string? gameDir,
        int limit,
        bool includeFormat,
        bool includeGlossary)
    {
        var (exitCode, payload) = LintCore(dbPath, gameDir, limit, includeFormat, includeGlossary);
        Console.WriteLine(JsonSerializer.Serialize(payload, AgentTranslationDefaults.JsonOpts));
        return exitCode;
    }

    internal static (int ExitCode, object Payload) LintCore(
        string dbPath,
        string? gameDir,
        int limit = 200,
        bool includeFormat = true,
        bool includeGlossary = true)
    {
        int maxPrintCWidth = !string.IsNullOrWhiteSpace(gameDir) && Directory.Exists(gameDir)
            ? EraLoc.Emuera.EmueraConfigReader.ReadFromDirectory(gameDir).PrintCLength ?? TranslationLinter.DefaultMaxPrintCWidth
            : TranslationLinter.DefaultMaxPrintCWidth;

        using var store = new SqliteStore(dbPath);
        var report = store.LintTranslations(
            maxPrintCWidth: maxPrintCWidth,
            maxIssues: limit,
            includeFormatChecks: includeFormat,
            includeGlossaryChecks: includeGlossary);
        bool ok = report.ErrorCount == 0;
        return (ok ? 0 : 2, new { ok, dbPath, report });
    }

    private static int RunExportPendingCli(
        string dbPath,
        string outPath,
        string? tierArg,
        string? filePrefix,
        bool? csvOnly,
        bool singleFile,
        bool clean = false)
    {
        var payload = ExportPendingCore(dbPath, outPath, tierArg, filePrefix, csvOnly, singleFile, clean);
        Console.WriteLine(JsonSerializer.Serialize(payload, AgentTranslationDefaults.JsonOpts));
        return 0;
    }

    internal static object ExportPendingCore(
        string dbPath,
        string outPath,
        string? tierArg,
        string? filePrefix,
        bool? csvOnly,
        bool singleFile,
        bool clean = false)
    {
        TranslationTier? tier = string.Equals(tierArg, "all", StringComparison.OrdinalIgnoreCase)
            ? null
            : HostWorkflows.ParseOptionalTranslationTier(tierArg, "tier") ?? TranslationTier.L1_CoreSkeleton;

        using var store = new SqliteStore(dbPath);
        var items = store.GetPendingWorkItems(tier, filePrefix, csvOnly);

        int fileCount = 0;
        if (singleFile)
        {
            string fullOut = Path.GetFullPath(outPath);
            string? dir = Path.GetDirectoryName(fullOut);
            if (!string.IsNullOrWhiteSpace(dir)) Directory.CreateDirectory(dir);
            var glossary = store.GetGlossaryHintsForItems(items, maxHints: 100);
            File.WriteAllText(fullOut, FormatPendingPackV2(
                relFile: null,
                tierName: tier?.ToString() ?? "All",
                items: items,
                glossary: glossary,
                includeRelFilePerFunc: true));
            fileCount = 1;
        }
        string? manifestPath = null;
        if (!singleFile)
        {
            string outRoot = Path.GetFullPath(outPath);
            if (clean && Directory.Exists(outRoot))
            {
                foreach (string staleJson in Directory.EnumerateFiles(outRoot, "*.json", SearchOption.AllDirectories))
                {
                    File.Delete(staleJson);
                }
                foreach (string subDir in Directory.EnumerateDirectories(outRoot, "*", SearchOption.AllDirectories)
                             .OrderByDescending(d => d.Length))
                {
                    if (!Directory.EnumerateFileSystemEntries(subDir).Any())
                        Directory.Delete(subDir, recursive: false);
                }
            }

            Directory.CreateDirectory(outRoot);
            var manifestFiles = new List<object>();
            foreach (var group in items.GroupBy(i => i.RelFile, StringComparer.OrdinalIgnoreCase)
                         .OrderBy(g => g.Key, StringComparer.OrdinalIgnoreCase))
            {
                var groupList = group.ToList();
                string relKey = group.Key ?? "unknown";
                string relJson = relKey.Replace('\\', '/').TrimStart('/') + ".json";
                string relOut = relJson.Replace('/', Path.DirectorySeparatorChar);
                string targetFile = Path.Combine(outRoot, relOut);
                string? targetDir = Path.GetDirectoryName(targetFile);
                if (!string.IsNullOrWhiteSpace(targetDir)) Directory.CreateDirectory(targetDir);

                var glossary = store.GetGlossaryHintsForItems(groupList, maxHints: 40);
                File.WriteAllText(targetFile, FormatPendingPackV2(
                    relFile: group.Key,
                    tierName: tier?.ToString() ?? "All",
                    items: groupList,
                    glossary: glossary,
                    includeRelFilePerFunc: false));
                manifestFiles.Add(new
                {
                    file = relJson,
                    relFile = group.Key,
                    itemCount = groupList.Count
                });
                fileCount++;
            }

            manifestPath = Path.Combine(outRoot, "_manifest.json");
            var manifest = new
            {
                schemaVersion = 1,
                format = "eraloc-pending-manifest",
                tier = tier?.ToString() ?? "All",
                fileCount,
                totalItems = items.Count,
                files = manifestFiles
            };
            File.WriteAllText(manifestPath, JsonSerializer.Serialize(manifest, AgentTranslationDefaults.JsonOpts));
        }

        return new
        {
            ok = true,
            dbPath,
            outPath,
            tier = tier?.ToString() ?? "All",
            singleFile,
            clean,
            fileCount,
            itemCount = items.Count,
            manifestPath
        };
    }

    private static int RunImportCli(
        string dbPath,
        string? inPath,
        bool strict,
        bool checkGlossary)
    {
        string? stdinJson = string.IsNullOrWhiteSpace(inPath) ? Console.In.ReadToEnd() : null;
        var (exitCode, payload) = ImportCore(dbPath, inPath, strict, checkGlossary, stdinJson);
        Console.WriteLine(JsonSerializer.Serialize(payload, AgentTranslationDefaults.JsonOpts));
        return exitCode;
    }

    internal static (int ExitCode, object Payload) ImportCore(
        string dbPath,
        string? inPath,
        bool strict = true,
        bool checkGlossary = true,
        string? rawJsonFallback = null)
    {
        var items = new List<AgentCommitItem>();
        int filesProcessed = 0;
        int skippedEmptyCount = 0;

        if (!string.IsNullOrWhiteSpace(inPath) && Directory.Exists(inPath))
        {
            var jsonFiles = Directory.EnumerateFiles(inPath, "*.json", SearchOption.AllDirectories)
                .Where(p => !string.Equals(Path.GetFileName(p), "_manifest.json", StringComparison.OrdinalIgnoreCase))
                .OrderBy(p => p, StringComparer.OrdinalIgnoreCase)
                .ToList();
            if (jsonFiles.Count == 0)
            {
                if (File.Exists(Path.Combine(inPath, "_manifest.json")))
                {
                    return (0, new
                    {
                        ok = true,
                        dbPath,
                        filesProcessed = 0,
                        submittedCount = 0,
                        skippedEmptyCount = 0,
                        acceptedCount = 0,
                        propagatedOccurrences = 0,
                        rejectedCount = 0
                    });
                }
                return (1, new { ok = false, error = $"No *.json files found under directory: {inPath}" });
            }

            foreach (string f in jsonFiles)
            {
                string content = File.ReadAllText(f);
                if (string.IsNullOrWhiteSpace(content)) continue;
                filesProcessed++;
                ParseImportItems(content, items, ref skippedEmptyCount);
            }
        }
        else
        {
            string? rawJson = !string.IsNullOrWhiteSpace(inPath)
                ? File.ReadAllText(inPath)
                : rawJsonFallback;
            if (string.IsNullOrWhiteSpace(rawJson))
                return (1, new { ok = false, error = "Missing translations JSON (pass --in <file|dir> or pipe via stdin)." });
            filesProcessed = 1;
            ParseImportItems(rawJson, items, ref skippedEmptyCount);
        }

        if (items.Count == 0)
        {
            return (0, new
            {
                ok = true,
                dbPath,
                filesProcessed,
                submittedCount = 0,
                skippedEmptyCount,
                acceptedCount = 0,
                propagatedOccurrences = 0,
                rejectedCount = 0
            });
        }

        using var store = new SqliteStore(dbPath);
        var report = store.CommitTranslations(items, strict: strict, checkGlossary: checkGlossary);
        bool ok = report.Rejections.Count == 0;
        return (ok ? 0 : 2, new
        {
            ok,
            dbPath,
            filesProcessed,
            submittedCount = items.Count,
            skippedEmptyCount,
            acceptedCount = report.AcceptedCount,
            propagatedOccurrences = report.PropagatedOccurrences,
            rejectedCount = report.Rejections.Count,
            rejections = report.Rejections,
            warningCount = report.Warnings?.Count ?? 0,
            warnings = report.Warnings
        });
    }

    private static string FormatPendingPackV2(
        string? relFile,
        string tierName,
        IReadOnlyList<AgentWorkItem> items,
        IReadOnlyList<GlossaryHint> glossary,
        bool includeRelFilePerFunc)
    {
        var sb = new StringBuilder();
        sb.AppendLine("{");
        sb.AppendLine("  \"schemaVersion\": 2,");
        sb.AppendLine("  \"format\": \"eraloc-pending-pack\",");
        if (!string.IsNullOrEmpty(relFile))
            sb.AppendLine($"  \"relFile\": {JsonSerializer.Serialize(relFile, AgentTranslationDefaults.CompactJsonOpts)},");
        sb.AppendLine($"  \"tier\": {JsonSerializer.Serialize(tierName, AgentTranslationDefaults.CompactJsonOpts)},");
        sb.AppendLine($"  \"itemCount\": {items.Count},");

        if (glossary.Count > 0)
        {
            var gItems = glossary.Select(g => JsonSerializer.Serialize(
                new { table = g.Table, original = g.Original, translation = g.Translation },
                AgentTranslationDefaults.CompactJsonOpts));
            sb.AppendLine($"  \"glossary\": [{string.Join(", ", gItems)}],");
        }

        sb.AppendLine("  \"functions\": [");
        var groups = includeRelFilePerFunc
            ? items.GroupBy(i => (RelFile: i.RelFile ?? string.Empty, Func: i.FuncName ?? string.Empty)).ToList()
            : items.GroupBy(i => (RelFile: string.Empty, Func: i.FuncName ?? string.Empty)).ToList();

        for (int fi = 0; fi < groups.Count; fi++)
        {
            var g = groups[fi];
            var gList = g.ToList();
            sb.AppendLine("    {");
            if (includeRelFilePerFunc && !string.IsNullOrEmpty(g.Key.RelFile))
                sb.AppendLine($"      \"relFile\": {JsonSerializer.Serialize(g.Key.RelFile, AgentTranslationDefaults.CompactJsonOpts)},");
            sb.AppendLine($"      \"func\": {JsonSerializer.Serialize(g.Key.Func, AgentTranslationDefaults.CompactJsonOpts)},");
            sb.AppendLine("      \"items\": [");
            for (int ii = 0; ii < gList.Count; ii++)
            {
                var it = gList[ii];
                var obj = new Dictionary<string, object?>(6)
                {
                    ["hash"] = it.Hash
                };
                if (!string.IsNullOrEmpty(it.CommandKind) && !string.Equals(it.CommandKind, "CSV", StringComparison.OrdinalIgnoreCase))
                    obj["command"] = it.CommandKind;
                if (it.BranchPath is { Count: > 0 })
                    obj["branch"] = it.BranchPath;
                if (!string.IsNullOrEmpty(it.CsvField))
                    obj["csvField"] = it.CsvField;
                obj["original"] = it.Original;
                obj["translation"] = "";

                string comma = ii + 1 < gList.Count ? "," : "";
                sb.AppendLine($"        {JsonSerializer.Serialize(obj, AgentTranslationDefaults.CompactJsonOpts)}{comma}");
            }
            sb.AppendLine("      ]");
            string fComma = fi + 1 < groups.Count ? "," : "";
            sb.AppendLine($"    }}{fComma}");
        }
        sb.AppendLine("  ]");
        sb.AppendLine("}");
        return sb.ToString();
    }

    private static void ParseImportItems(string rawJson, List<AgentCommitItem> items, ref int skippedEmptyCount)
    {
        using var doc = JsonDocument.Parse(rawJson);
        var root = doc.RootElement;

        if (root.ValueKind == JsonValueKind.Object)
        {
            if (root.TryGetProperty("items", out var arr) && arr.ValueKind == JsonValueKind.Array)
            {
                AddArrayItems(arr, items, ref skippedEmptyCount);
            }
            else if (root.TryGetProperty("functions", out var funcsArr) && funcsArr.ValueKind == JsonValueKind.Array)
            {
                foreach (var fnObj in funcsArr.EnumerateArray())
                {
                    if (fnObj.ValueKind == JsonValueKind.Object &&
                        fnObj.TryGetProperty("items", out var fnItems) &&
                        fnItems.ValueKind == JsonValueKind.Array)
                    {
                        AddArrayItems(fnItems, items, ref skippedEmptyCount);
                    }
                }
            }
            else
            {
                foreach (var prop in root.EnumerateObject())
                {
                    if (prop.Value.ValueKind == JsonValueKind.String)
                    {
                        string val = prop.Value.GetString() ?? string.Empty;
                        if (string.IsNullOrEmpty(val))
                        {
                            skippedEmptyCount++;
                            continue;
                        }
                        items.Add(new AgentCommitItem(prop.Name, val, TextStage.Translated));
                    }
                }
            }
        }
        else if (root.ValueKind == JsonValueKind.Array)
        {
            AddArrayItems(root, items, ref skippedEmptyCount);
        }
    }

    private static void AddArrayItems(JsonElement arr, List<AgentCommitItem> items, ref int skippedEmptyCount)
    {
        foreach (var el in arr.EnumerateArray())
        {
            if (el.ValueKind != JsonValueKind.Object)
                continue;
            string? hash = null;
            if (el.TryGetProperty("hash", out var hProp) || el.TryGetProperty("textHash", out hProp) || el.TryGetProperty("text_hash", out hProp))
                hash = hProp.GetString();
            if (string.IsNullOrWhiteSpace(hash))
                continue;

            string tr = string.Empty;
            if (el.TryGetProperty("translation", out var tProp) || el.TryGetProperty("zh", out tProp))
                tr = tProp.GetString() ?? string.Empty;

            if (string.IsNullOrEmpty(tr))
            {
                skippedEmptyCount++;
                continue;
            }

            var stage = TextStage.Translated;
            if (el.TryGetProperty("stage", out var sProp) && sProp.ValueKind == JsonValueKind.Number && sProp.TryGetInt32(out int stInt))
                stage = (TextStage)stInt;

            items.Add(new AgentCommitItem(hash, tr, stage));
        }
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
        TranslationTier? tier = HostWorkflows.ParseOptionalTranslationTier(tierArg, "--tier");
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
        TextStage? stage = HostWorkflows.ParseOptionalTextStage(stageArg, "--stage");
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
        TextStage? stage = HostWorkflows.ParseOptionalTextStage(stageArg, "--stage");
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
        TextStage? fromStage = HostWorkflows.ParseOptionalTextStage(fromStageArg, "--from-stage");
        IReadOnlyList<string>? hashes = string.IsNullOrWhiteSpace(textHash) ? null : [textHash];
        using var store = new SqliteStore(dbPath);
        var report = store.ResetTexts(hashes, relFile, funcName, fromStage, includeVerified);
        Console.WriteLine(JsonSerializer.Serialize(new { ok = true, dbPath, report }, AgentTranslationDefaults.JsonOpts));
        return 0;
    }

    private static int RunTestCli(
        string? gameDir,
        string? baselineDir,
        string? dbPath,
        string? profile,
        int maxFuncs,
        int autoExplore,
        bool preview,
        int maxWidth,
        bool progress = true,
        string? shardSpec = null)
    {
        if (string.IsNullOrWhiteSpace(gameDir)) return Fail("Missing --game <dir>");
        int shardIndex = 0;
        int shardCount = 1;
        if (!string.IsNullOrWhiteSpace(shardSpec))
        {
            var parts = shardSpec.Split('/', StringSplitOptions.TrimEntries);
            if (parts.Length != 2
                || !int.TryParse(parts[0], out int si)
                || !int.TryParse(parts[1], out int sc)
                || sc < 1 || si < 1 || si > sc)
            {
                return Fail($"Invalid --shard '{shardSpec}'. Expected format: 1/4");
            }
            shardIndex = si - 1;
            shardCount = sc;
        }
        Action<string>? onProgress = progress
            ? msg => { Console.Error.WriteLine(msg); Console.Error.Flush(); }
            : null;
        var report = EraTestEngine.Run(
            gameDir: gameDir,
            baselineDir: baselineDir,
            dbPath: dbPath,
            profile: EraTestEngine.ParseProfile(profile),
            maxFunctions: maxFuncs,
            autoExploreSteps: autoExplore,
            includePreview: preview,
            maxWidthChars: maxWidth,
            progress: onProgress,
            exploreShardIndex: shardIndex,
            exploreShardCount: shardCount);
        Console.WriteLine(JsonSerializer.Serialize(report, AgentTranslationDefaults.JsonOpts));
        return report.Ok ? 0 : 2;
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

    private static int RunBatchCli(string? gameDir, string? casesPath, int maxWidthChars, bool smoke, string? overlayPath, bool includePreview, bool detectResidualJapanese)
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

        var result = HostWorkflows.RunBatch(
            gameDir: gameDir,
            cases: cases,
            smoke: smoke,
            overlayPath: overlayPath,
            maxLineWidthChars: maxWidthChars,
            includeOutputPreview: includePreview,
            detectResidualJapanese: detectResidualJapanese);
        Console.WriteLine(JsonSerializer.Serialize(new
        {
            ok = result.Ok,
            smokeMode = result.SmokeMode,
            overlayApplied = result.OverlayApplied,
            report = result.Report
        }, AgentTranslationDefaults.JsonOpts));
        return result.Ok ? 0 : 2;
    }

    private static int RunReadSourceCli(string? gameDir, string? relFile, int? startLine, int? endLine, int? aroundLine, int contextLines, int maxLines)
    {
        if (string.IsNullOrWhiteSpace(gameDir)) return Fail("Missing --game <dir>");
        if (string.IsNullOrWhiteSpace(relFile)) return Fail("Missing --file <relFile>");
        var report = HostWorkflows.ReadSource(gameDir, relFile, startLine, endLine, aroundLine, contextLines, maxLines);
        Console.WriteLine(JsonSerializer.Serialize(new { ok = true, report }, AgentTranslationDefaults.JsonOpts));
        return 0;
    }

    private static int RunScanUnextractedCli(string? gameDir, string dbPath, string? filePrefix, string? category, int limit, int offset)
    {
        if (string.IsNullOrWhiteSpace(gameDir)) return Fail("Missing --game <dir>");
        var report = HostWorkflows.ScanUnextracted(gameDir, dbPath, filePrefix, category, limit, offset);
        Console.WriteLine(JsonSerializer.Serialize(new { ok = true, report }, AgentTranslationDefaults.JsonOpts));
        return 0;
    }

    private static int RunDiagnosticsCli(string dbPath, bool includeIgnored, bool includeL0, string? search, int limit, int offset)
    {
        using var store = new SqliteStore(dbPath);
        var report = store.GetDiagnosticsReport(includeIgnored, includeL0, search, limit, offset);
        Console.WriteLine(JsonSerializer.Serialize(new { ok = true, dbPath, report }, AgentTranslationDefaults.JsonOpts));
        return 0;
    }

    private static int RunSetCallRulesCli(string dbPath, string? rulesPath, bool merge, string? gameDir)
    {
        string raw = !string.IsNullOrWhiteSpace(rulesPath)
            ? File.ReadAllText(rulesPath)
            : Console.In.ReadToEnd();
        if (string.IsNullOrWhiteSpace(raw))
            return Fail("Missing rules JSON (pass --rules <file> or pipe via stdin).");

        var rules = JsonSerializer.Deserialize<List<CallRule>>(raw, AgentTranslationDefaults.JsonOpts) ?? [];
        var result = HostWorkflows.SetCallRules(dbPath, rules, merge, gameDir);
        Console.WriteLine(JsonSerializer.Serialize(result, AgentTranslationDefaults.JsonOpts));
        return 0;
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
            EraLoc — Emuera/ERA Localization Tool (CLI & MCP)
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
              export-pending --db <path> --out <dir|file> [--tier L1_...|all] [--file-prefix P] [--csv-only|--erb-only] [--single-file] [--clean]  Export pending entries (schemaVersion 2 grouped by func) + _manifest.json
              import    --db <path> --in <file|dir> [--no-strict] [--no-glossary]  Bulk import translated JSON file/dir (v1/v2, skips _manifest.json & empty) with lint validation
              lint      --db <path> [--game <dir>] [--limit 200] [--no-format] [--no-glossary]  Validate translations in DB (lease-free)
              apply     --game <dir> --db <path> --out <dir> [--no-progress]  Write translations back with zero-.als numeric linkage
              test      --game <dir> [--profile fast|standard|full] [--baseline <origDir>] [--db <path>]
                        [--max-funcs N] [--auto-explore N] [--preview] [--max-width N] [--no-progress]  Unified tiered test engine
              glossary-seed --db <path> [--csv-only]          Seed matching terms from built-in ERA dictionary
              glossary-list --db <path> [--table T] [--translated-only]  List glossary terms
              glossary-set  --db <path> [--table T --original O --translation X]  Upsert glossary terms
              run-batch   --game <dir> [--smoke] [--cases f.json] [--max-width N] [--overlay f.json] [--preview]  Custom batch cases / overlay test
              read-source --game <dir> --file <relFile> [--line N] [--context 15]  Read raw ERB/CSV source lines
              scan-unextracted --game <dir> [--db <path>] [--file-prefix P] [--category C]  Standalone unextracted scan (included in 'test --profile full')
              diagnostics --db <path> [--include-l0] [--search Q]  Inspect extraction diagnostics & ignored/L0 items
              set-call-rules --db <path> --rules <f.json> [--replace] [--game <dir>]  Set Agent CALL allow/block rules
              mcp       [--db <path>]                Run stdio MCP Server for AI Agents
            """);
    }
}
