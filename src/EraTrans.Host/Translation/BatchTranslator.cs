using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using EraTrans.Core.Models;
using EraTrans.Store;

namespace EraTrans.Host.Translation;

public interface ILlmClient
{
    Task<string> CompleteAsync(string systemPrompt, string userPrompt, CancellationToken ct = default);
}

public sealed class OpenAiCompatibleLlmClient : ILlmClient, IDisposable
{
    private readonly HttpClient _http;
    private readonly bool _ownsHttp;
    private readonly string _endpoint;
    private readonly string _apiKey;
    private readonly string _model;
    private readonly int _maxRetries;

    public OpenAiCompatibleLlmClient(
        string apiBase,
        string apiKey,
        string model,
        HttpClient? httpClient = null,
        int maxRetries = 3)
    {
        if (string.IsNullOrWhiteSpace(apiBase)) throw new ArgumentException("API base URL is required.", nameof(apiBase));
        if (string.IsNullOrWhiteSpace(model)) throw new ArgumentException("Model name is required.", nameof(model));

        _endpoint = $"{apiBase.TrimEnd('/')}/chat/completions";
        _apiKey = apiKey;
        _model = model;
        _maxRetries = Math.Max(0, maxRetries);
        _ownsHttp = httpClient is null;
        _http = httpClient ?? new HttpClient { Timeout = TimeSpan.FromMinutes(3) };
    }

    public async Task<string> CompleteAsync(string systemPrompt, string userPrompt, CancellationToken ct = default)
    {
        var payload = new
        {
            model = _model,
            temperature = 0.2,
            messages = new object[]
            {
                new { role = "system", content = systemPrompt },
                new { role = "user", content = userPrompt }
            }
        };

        string jsonBody = JsonSerializer.Serialize(payload);
        Exception? lastError = null;

        for (int attempt = 0; attempt <= _maxRetries; attempt++)
        {
            ct.ThrowIfCancellationRequested();

            using var req = new HttpRequestMessage(HttpMethod.Post, _endpoint);
            req.Content = new StringContent(jsonBody, Encoding.UTF8, "application/json");
            if (!string.IsNullOrWhiteSpace(_apiKey))
            {
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _apiKey);
            }

            try
            {
                using var resp = await _http.SendAsync(req, ct).ConfigureAwait(false);
                string respText = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);

                if (resp.IsSuccessStatusCode)
                {
                    using var doc = JsonDocument.Parse(respText);
                    var content = doc.RootElement
                        .GetProperty("choices")[0]
                        .GetProperty("message")
                        .GetProperty("content")
                        .GetString();

                    return content ?? string.Empty;
                }

                bool retryable = resp.StatusCode == HttpStatusCode.TooManyRequests ||
                                 (int)resp.StatusCode >= 500;
                if (!retryable || attempt == _maxRetries)
                {
                    throw new HttpRequestException($"LLM API returned {(int)resp.StatusCode} ({resp.StatusCode}): {respText}");
                }

                lastError = new HttpRequestException($"LLM API returned {(int)resp.StatusCode}: {respText}");
            }
            catch (HttpRequestException ex) when (attempt < _maxRetries)
            {
                lastError = ex;
            }
            catch (TaskCanceledException ex) when (!ct.IsCancellationRequested && attempt < _maxRetries)
            {
                lastError = ex;
            }

            int delayMs = (int)(Math.Pow(2, attempt) * 1000);
            await Task.Delay(delayMs, ct).ConfigureAwait(false);
        }

        throw lastError ?? new InvalidOperationException("LLM request failed after retries.");
    }

    public void Dispose()
    {
        if (_ownsHttp) _http.Dispose();
    }
}

public sealed record BatchTranslateOptions(
    TranslationTier Tier = TranslationTier.L1_CoreSkeleton,
    int MaxChars = AgentTranslationDefaults.DefaultMaxChunkChars,
    int MaxEntries = AgentTranslationDefaults.DefaultMaxChunkEntries,
    int MaxChunks = 0,
    int Concurrency = 1,
    bool CsvFirst = true,
    bool DryRun = false
);

public sealed record BatchProgressUpdate(
    string Phase,
    int ChunksProcessed,
    int ChunkAccepted,
    int ChunkAttempted,
    int ChunkRepaired,
    int TotalAccepted,
    int TotalPendingRemaining,
    TimeSpan Elapsed,
    string RelFile
);

public sealed record BatchTranslateReport(
    TranslationTier Tier,
    bool DryRun,
    int ChunksProcessed,
    int ItemsAttempted,
    int AcceptedCount,
    int RejectedCount,
    int RetriedCount,
    int RepairedCount,
    int PropagatedOccurrences,
    int CsvGlossaryAccepted,
    int ConcurrencyUsed,
    double ElapsedSeconds,
    bool StoppedDueToZeroProgress,
    IReadOnlyList<string> Warnings,
    string? SampleSystemPrompt = null,
    string? SampleUserPrompt = null
);

public sealed class BatchTranslator
{
    private readonly SqliteStore _store;
    private readonly ILlmClient? _llm;
    private readonly SemaphoreSlim _storeLock = new(1, 1);

    public BatchTranslator(SqliteStore store, ILlmClient? llmClient)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _llm = llmClient;
    }

    public async Task<BatchTranslateReport> RunAsync(
        BatchTranslateOptions options,
        Action<BatchProgressUpdate>? onProgress = null,
        CancellationToken ct = default)
    {
        var sw = Stopwatch.StartNew();
        int concurrency = Math.Max(1, options.Concurrency);
        var warnings = new List<string>();

        int chunksProcessed = 0;
        int itemsAttempted = 0;
        int acceptedTotal = 0;
        int rejectedTotal = 0;
        int retriedTotal = 0;
        int repairedTotal = 0;
        int propagatedTotal = 0;
        int csvGlossaryAccepted = 0;
        bool stoppedZeroProgress = false;
        string? sampleSys = null;
        string? sampleUser = null;

        if (options.DryRun)
        {
            AgentWorkChunk? chunk = null;
            if (options.CsvFirst)
            {
                chunk = _store.GetNextWorkChunk(TranslationTier.L1_CoreSkeleton, options.MaxChars, options.MaxEntries, csvOnly: true)
                        ?? _store.GetNextWorkChunk(options.Tier, options.MaxChars, options.MaxEntries, csvOnly: true);
            }
            chunk ??= _store.GetNextWorkChunk(options.Tier, options.MaxChars, options.MaxEntries);

            if (chunk is not null)
            {
                sampleSys = BuildSystemPrompt();
                sampleUser = BuildUserPrompt(chunk);
                chunksProcessed = 1;
                itemsAttempted = chunk.Items.Count;
            }

            return new BatchTranslateReport(
                Tier: options.Tier,
                DryRun: true,
                ChunksProcessed: chunksProcessed,
                ItemsAttempted: itemsAttempted,
                AcceptedCount: 0,
                RejectedCount: 0,
                RetriedCount: 0,
                RepairedCount: 0,
                PropagatedOccurrences: 0,
                CsvGlossaryAccepted: 0,
                ConcurrencyUsed: concurrency,
                ElapsedSeconds: Math.Round(sw.Elapsed.TotalSeconds, 2),
                StoppedDueToZeroProgress: false,
                Warnings: warnings,
                SampleSystemPrompt: sampleSys,
                SampleUserPrompt: sampleUser
            );
        }

        if (_llm is null)
            throw new InvalidOperationException("ILlmClient is required when DryRun is false.");

        var excludedHashes = new HashSet<string>(StringComparer.Ordinal);

        async Task RunPhaseAsync(TranslationTier phaseTier, string phaseName, bool? csvOnly)
        {
            int claimedInPhase = 0;
            using var phaseCts = CancellationTokenSource.CreateLinkedTokenSource(ct);

            async Task WorkerAsync()
            {
                while (!phaseCts.Token.IsCancellationRequested)
                {
                    AgentWorkChunk? chunk;
                    await _storeLock.WaitAsync(phaseCts.Token).ConfigureAwait(false);
                    try
                    {
                        if (stoppedZeroProgress) break;
                        if (options.MaxChunks > 0 && chunksProcessed + claimedInPhase >= options.MaxChunks)
                            break;

                        chunk = _store.GetNextWorkChunk(
                            phaseTier,
                            options.MaxChars,
                            options.MaxEntries,
                            csvOnly: csvOnly,
                            excludeHashes: excludedHashes);

                        if (chunk is null) break;

                        claimedInPhase++;
                        foreach (var item in chunk.Items)
                            excludedHashes.Add(item.Hash);
                    }
                    finally
                    {
                        _storeLock.Release();
                    }

                    var irProtocol = new PrunedIrProtocol();
                    var irPayload = irProtocol.BuildIrFromChunk(chunk);
                    string sysPrompt = BuildSystemPrompt();
                    string userPrompt = irPayload.IrPrompt;
                    string rawResponse = await _llm.CompleteAsync(sysPrompt, userPrompt, phaseCts.Token).ConfigureAwait(false);

                    var parsedWithIds = PrunedIrProtocol.ParseIdTranslations(rawResponse, irPayload.IdMap);
                    var parsedItems = parsedWithIds.Select(x => x.Commit).ToList();

                    int chunkAccepted = 0;
                    int chunkRetried = 0;
                    int chunkRepaired = 0;
                    int chunkUnresolvedRejected = 0;
                    int chunkPropagated = 0;
                    var chunkWarnings = new List<string>();
                    var committedHashes = new HashSet<string>(StringComparer.Ordinal);

                    if (parsedItems.Count > 0)
                    {
                        var idByHash = new Dictionary<string, string>(StringComparer.Ordinal);
                        foreach (var (sid, meta) in irPayload.IdMap)
                            idByHash[meta.Hash] = sid;

                        CommitReport commitReport;
                        await _storeLock.WaitAsync(phaseCts.Token).ConfigureAwait(false);
                        try
                        {
                            commitReport = _store.CommitTranslations(parsedItems, strict: true, checkGlossary: true);
                        }
                        finally
                        {
                            _storeLock.Release();
                        }

                        chunkAccepted += commitReport.AcceptedCount;
                        chunkPropagated += commitReport.PropagatedOccurrences;
                        if (commitReport.Warnings is { Count: > 0 })
                        {
                            foreach (var w in commitReport.Warnings)
                            {
                                string tag = !string.IsNullOrEmpty(w.TextHash) && idByHash.TryGetValue(w.TextHash, out var sid) ? sid : (w.TextHash ?? "");
                                chunkWarnings.Add($"Chunk {chunk.ChunkId} [{tag}] {w.Code}: {w.Message}");
                            }
                        }
                        var rejectedSet = commitReport.Rejections.Select(r => r.Hash).ToHashSet(StringComparer.Ordinal);
                        foreach (var p in parsedItems)
                        {
                            if (!rejectedSet.Contains(p.Hash))
                                committedHashes.Add(p.Hash);
                        }

                        if (commitReport.RejectedCount > 0)
                        {
                            chunkRetried = commitReport.RejectedCount;

                            var rejectedIdMap = new Dictionary<string, PrunedIrEntryMeta>(StringComparer.OrdinalIgnoreCase);
                            foreach (var r in commitReport.Rejections)
                            {
                                if (idByHash.TryGetValue(r.Hash, out var sid) && irPayload.IdMap.TryGetValue(sid, out var meta))
                                    rejectedIdMap[sid] = meta;
                            }

                            var retryUserPrompt = BuildRepairPrompt(commitReport.Rejections, irPayload.IdMap, idByHash, parsedItems);
                            string repairResponse = await _llm.CompleteAsync(sysPrompt, retryUserPrompt, phaseCts.Token).ConfigureAwait(false);

                            var repairedWithIds = PrunedIrProtocol.ParseIdTranslations(repairResponse, rejectedIdMap);
                            var repairedItems = repairedWithIds.Select(x => x.Commit).ToList();
                            if (repairedItems.Count > 0)
                            {
                                CommitReport repairReport;
                                await _storeLock.WaitAsync(phaseCts.Token).ConfigureAwait(false);
                                try
                                {
                                    repairReport = _store.CommitTranslations(repairedItems, strict: true, checkGlossary: true);
                                }
                                finally
                                {
                                    _storeLock.Release();
                                }

                                if (repairReport.Warnings is { Count: > 0 })
                                {
                                    foreach (var w in repairReport.Warnings)
                                    {
                                        string tag = !string.IsNullOrEmpty(w.TextHash) && idByHash.TryGetValue(w.TextHash, out var sid) ? sid : (w.TextHash ?? "");
                                        chunkWarnings.Add($"Chunk {chunk.ChunkId} [{tag}] {w.Code}: {w.Message}");
                                    }
                                }

                                chunkAccepted += repairReport.AcceptedCount;
                                chunkRepaired = repairReport.AcceptedCount;
                                chunkPropagated += repairReport.PropagatedOccurrences;
                                chunkUnresolvedRejected = repairReport.RejectedCount;

                                var stillRejected = repairReport.Rejections.Select(r => r.Hash).ToHashSet(StringComparer.Ordinal);
                                foreach (var r in repairedItems)
                                {
                                    if (!stillRejected.Contains(r.Hash))
                                        committedHashes.Add(r.Hash);
                                }

                                foreach (var rej in repairReport.Rejections)
                                {
                                    chunkWarnings.Add($"Chunk {chunk.ChunkId} hash {rej.Hash} still rejected after retry: {rej.Reason}");
                                }
                            }
                            else
                            {
                                chunkUnresolvedRejected = commitReport.RejectedCount;
                                chunkWarnings.Add($"Chunk {chunk.ChunkId} repair response returned 0 valid items for {commitReport.RejectedCount} rejected hashes.");
                            }
                        }
                    }
                    else
                    {
                        chunkWarnings.Add($"Chunk {chunk.ChunkId} returned 0 parseable translation items.");
                    }

                    BatchProgressUpdate? progressUpdate = null;
                    await _storeLock.WaitAsync(CancellationToken.None).ConfigureAwait(false);
                    try
                    {
                        chunksProcessed++;
                        itemsAttempted += chunk.Items.Count;
                        acceptedTotal += chunkAccepted;
                        retriedTotal += chunkRetried;
                        repairedTotal += chunkRepaired;
                        rejectedTotal += chunkUnresolvedRejected;
                        propagatedTotal += chunkPropagated;

                        foreach (var w in chunkWarnings)
                            warnings.Add(w);

                        // Allow un-committed items to be claimed again if another worker retries
                        foreach (var item in chunk.Items)
                        {
                            if (!committedHashes.Contains(item.Hash))
                                excludedHashes.Remove(item.Hash);
                        }

                        if (csvOnly == true)
                        {
                            csvGlossaryAccepted += chunkAccepted;
                        }

                        if (chunkAccepted == 0)
                        {
                            stoppedZeroProgress = true;
                            warnings.Add($"Zero-progress guard triggered on chunk {chunk.ChunkId} ({chunk.RelFile}): aborting batch to prevent infinite loop.");
                            phaseCts.Cancel();
                        }
                        else if (onProgress is not null)
                        {
                            var stats = _store.GetStats();
                            progressUpdate = new BatchProgressUpdate(
                                Phase: phaseName,
                                ChunksProcessed: chunksProcessed,
                                ChunkAccepted: chunkAccepted,
                                ChunkAttempted: chunk.Items.Count,
                                ChunkRepaired: chunkRepaired,
                                TotalAccepted: acceptedTotal,
                                TotalPendingRemaining: stats.PendingUnique,
                                Elapsed: sw.Elapsed,
                                RelFile: chunk.RelFile
                            );
                        }
                    }
                    finally
                    {
                        _storeLock.Release();
                    }

                    if (progressUpdate is not null)
                    {
                        onProgress!(progressUpdate);
                    }
                }
            }

            var workers = Enumerable.Range(0, concurrency).Select(_ => WorkerAsync()).ToArray();
            try
            {
                await Task.WhenAll(workers).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stoppedZeroProgress && !ct.IsCancellationRequested)
            {
                // Graceful stop triggered by zero-progress guard
            }
        }

        if (options.CsvFirst)
        {
            await RunPhaseAsync(TranslationTier.L1_CoreSkeleton, "CSV-Glossary", csvOnly: true).ConfigureAwait(false);
            if (!stoppedZeroProgress && (options.MaxChunks <= 0 || chunksProcessed < options.MaxChunks) &&
                options.Tier != TranslationTier.L1_CoreSkeleton)
            {
                await RunPhaseAsync(options.Tier, "CSV-Glossary", csvOnly: true).ConfigureAwait(false);
            }
        }

        if (!stoppedZeroProgress && (options.MaxChunks <= 0 || chunksProcessed < options.MaxChunks))
        {
            await RunPhaseAsync(options.Tier, "ERB", csvOnly: null).ConfigureAwait(false);
        }

        return new BatchTranslateReport(
            Tier: options.Tier,
            DryRun: false,
            ChunksProcessed: chunksProcessed,
            ItemsAttempted: itemsAttempted,
            AcceptedCount: acceptedTotal,
            RejectedCount: rejectedTotal,
            RetriedCount: retriedTotal,
            RepairedCount: repairedTotal,
            PropagatedOccurrences: propagatedTotal,
            CsvGlossaryAccepted: csvGlossaryAccepted,
            ConcurrencyUsed: concurrency,
            ElapsedSeconds: Math.Round(sw.Elapsed.TotalSeconds, 2),
            StoppedDueToZeroProgress: stoppedZeroProgress,
            Warnings: warnings,
            SampleSystemPrompt: sampleSys,
            SampleUserPrompt: sampleUser
        );
    }

    public static string BuildSystemPrompt()
    {
        return """
            You are an expert Japanese-to-Simplified-Chinese localization translator for Emuera (ERA) text games.
            The user prompt uses the compact Pruned-IR format:
            - `[GLOSSARY] term=translation | ...`: established terminology; follow it consistently.
            - `[FUNC] @name (file)` and `IF ...` / `CASE ...`: execution and branch context.
            - `[CONCAT_GROUP] ... [/CONCAT_GROUP]`: inline fragments printed sequentially on the same line; keep them fluent together.
            - `[2A]` / `[B9]` (2-char alphanumeric IDs, optionally followed by `[BTN]`, `[HTML]`, `[ALIGN_C]`, `[WIDTH:N]`): entries you MUST translate.
            - `[=] ... -> (同[2A])`: already deduplicated reference; DO NOT output an entry for `[=]`.

            Strict rules:
            1. Output ONLY a valid JSON object mapping each 2-char ID to its Simplified Chinese translation, e.g. {"2A":"...","B9":"..."}. Do not include markdown fences or extra text.
            2. Preserve EVERY Emuera placeholder and formatting expression verbatim and in the exact same count/order:
               - `%...%` (e.g. %CALLNAME:MASTER%, %NAME:TARGET%, %"",10,LEFT%)
               - `{...}` (e.g. {LOCAL}, {ARG:0})
               - `\@...\@` ternary inline expressions (translate only the human-readable Japanese text inside if safe, NEVER alter `\@`, `?`, `#`, `\@` structure or condition expressions)
            3. Keep leading/trailing spaces or full-width alignment padding if the original clearly uses them for layout.
            """;
    }

    public static string BuildUserPrompt(AgentWorkChunk chunk)
    {
        return new PrunedIrProtocol().BuildIrFromChunk(chunk).IrPrompt;
    }

    private static string BuildRepairPrompt(
        IReadOnlyList<CommitRejection> rejections,
        IReadOnlyDictionary<string, PrunedIrEntryMeta> idMap,
        IReadOnlyDictionary<string, string> idByHash,
        List<AgentCommitItem> previousCommits)
    {
        var prevByHash = previousCommits.ToDictionary(c => c.Hash, StringComparer.Ordinal);
        var failed = rejections.Select(r =>
        {
            string sid = idByHash.TryGetValue(r.Hash, out var mappedId) ? mappedId : r.Hash;
            string original = idMap.TryGetValue(sid, out var meta) ? meta.Original : "";
            return new
            {
                id = sid,
                original,
                previousTranslation = prevByHash.TryGetValue(r.Hash, out var prev) ? prev.Translation : "",
                error = r.Reason
            };
        });

        var payload = new
        {
            instruction = "Fix the rejected translations below so that every placeholder signature matches `original` exactly. Output ONLY a JSON object mapping each 2-char ID to its fixed translation, e.g. {\"2A\":\"...\"}.",
            rejectedItems = failed
        };

        return JsonSerializer.Serialize(payload, AgentTranslationDefaults.JsonOpts);
    }
}
