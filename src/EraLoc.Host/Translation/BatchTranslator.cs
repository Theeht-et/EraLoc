using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using EraLoc.Core.Models;
using EraLoc.Store;

namespace EraLoc.Host.Translation;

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
    private volatile bool _useJsonObjectResponseFormat;

    public OpenAiCompatibleLlmClient(
        string apiBase,
        string apiKey,
        string model,
        HttpClient? httpClient = null,
        int maxRetries = 3,
        bool useJsonObjectResponseFormat = true)
    {
        if (string.IsNullOrWhiteSpace(apiBase)) throw new ArgumentException("API base URL is required.", nameof(apiBase));
        if (string.IsNullOrWhiteSpace(model)) throw new ArgumentException("Model name is required.", nameof(model));

        _endpoint = $"{apiBase.TrimEnd('/')}/chat/completions";
        _apiKey = apiKey;
        _model = model;
        _maxRetries = Math.Max(0, maxRetries);
        _useJsonObjectResponseFormat = useJsonObjectResponseFormat;
        _ownsHttp = httpClient is null;
        _http = httpClient ?? new HttpClient { Timeout = TimeSpan.FromMinutes(3) };
    }

    public async Task<string> CompleteAsync(string systemPrompt, string userPrompt, CancellationToken ct = default)
    {
        Exception? lastError = null;
        bool downgradedResponseFormat = false;

        for (int attempt = 0; attempt <= _maxRetries; attempt++)
        {
            ct.ThrowIfCancellationRequested();

            string jsonBody = BuildRequestJson(systemPrompt, userPrompt, _useJsonObjectResponseFormat);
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

                // 部分老旧中转不支持 response_format: json_object，自动降级重发（不消耗重试次数）
                if (!downgradedResponseFormat &&
                    _useJsonObjectResponseFormat &&
                    resp.StatusCode == HttpStatusCode.BadRequest &&
                    respText.Contains("response_format", StringComparison.OrdinalIgnoreCase))
                {
                    downgradedResponseFormat = true;
                    _useJsonObjectResponseFormat = false;
                    attempt--;
                    continue;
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

    private string BuildRequestJson(string systemPrompt, string userPrompt, bool withJsonObjectFormat)
    {
        var messages = new object[]
        {
            new { role = "system", content = systemPrompt },
            new { role = "user", content = userPrompt }
        };

        if (withJsonObjectFormat)
        {
            return JsonSerializer.Serialize(new
            {
                model = _model,
                temperature = 0.2,
                response_format = new { type = "json_object" },
                messages
            });
        }

        return JsonSerializer.Serialize(new
        {
            model = _model,
            temperature = 0.2,
            messages
        });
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
    bool DryRun = false,
    string? FilePrefix = null,
    int LeaseSeconds = 600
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
    int ConcurrencyUsed,
    double ElapsedSeconds,
    bool StoppedDueToZeroProgress,
    IReadOnlyList<string> Warnings,
    string? SampleSystemPrompt = null,
    string? SampleUserPrompt = null
);

/// <summary>
/// 外部 API 批量翻译执行器：
/// 与 Agent 路线完全共用 PrunedIrProtocol 的租约领批次（BuildNextIr）、提交门禁（CommitIr）与释放（ReleaseBatch），
/// 仅把中间“读取 IR -> 生成 JSON 译文”这一步交由外部 OpenAI 兼容接口执行。
/// </summary>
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
        var proto = new PrunedIrProtocol();

        if (options.DryRun)
        {
            var payload = proto.BuildNextIr(
                _store,
                options.Tier,
                options.MaxChars,
                options.MaxEntries,
                options.CsvFirst,
                options.FilePrefix,
                options.LeaseSeconds);

            string? sampleSys = null;
            string? sampleUser = null;
            int chunks = 0;
            int items = 0;
            if (payload is not null)
            {
                sampleSys = BuildSystemPrompt();
                sampleUser = payload.IrPrompt;
                chunks = 1;
                items = payload.ItemCount;
                _store.ReleaseBatch(payload.BatchId);
            }

            return new BatchTranslateReport(
                Tier: options.Tier,
                DryRun: true,
                ChunksProcessed: chunks,
                ItemsAttempted: items,
                AcceptedCount: 0,
                RejectedCount: 0,
                RetriedCount: 0,
                RepairedCount: 0,
                PropagatedOccurrences: 0,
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

        int chunksClaimed = 0;
        int chunksProcessed = 0;
        int itemsAttempted = 0;
        int acceptedTotal = 0;
        int rejectedTotal = 0;
        int retriedTotal = 0;
        int repairedTotal = 0;
        int propagatedTotal = 0;
        bool stoppedZeroProgress = false;

        using var runCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        string sysPrompt = BuildSystemPrompt();

        async Task WorkerAsync()
        {
            while (!runCts.Token.IsCancellationRequested)
            {
                PrunedIrPayload? payload;
                await _storeLock.WaitAsync(runCts.Token).ConfigureAwait(false);
                try
                {
                    if (stoppedZeroProgress) break;
                    if (options.MaxChunks > 0 && chunksClaimed >= options.MaxChunks)
                        break;

                    payload = proto.BuildNextIr(
                        _store,
                        options.Tier,
                        options.MaxChars,
                        options.MaxEntries,
                        options.CsvFirst,
                        options.FilePrefix,
                        options.LeaseSeconds);

                    if (payload is null)
                        break;

                    chunksClaimed++;
                }
                finally
                {
                    _storeLock.Release();
                }

                int chunkAccepted = 0;
                int chunkRetried = 0;
                int chunkRepaired = 0;
                int chunkUnresolvedRejected = 0;
                int chunkPropagated = 0;
                var chunkWarnings = new List<string>();
                string? batchStatus = "leased";

                try
                {
                    string rawResponse = await _llm.CompleteAsync(sysPrompt, payload.IrPrompt, runCts.Token).ConfigureAwait(false);

                    CommitIrReport commitReport;
                    await _storeLock.WaitAsync(runCts.Token).ConfigureAwait(false);
                    try
                    {
                        commitReport = proto.CommitIr(_store, payload.BatchId, rawResponse, allowPartial: true);
                    }
                    finally
                    {
                        _storeLock.Release();
                    }

                    chunkAccepted += commitReport.AcceptedCount;
                    chunkPropagated += commitReport.PropagatedOccurrences;
                    batchStatus = commitReport.BatchStatus;
                    CollectCommitWarnings(payload.BatchId, commitReport, chunkWarnings);

                    int failedCount = commitReport.LinterRejectedCount + commitReport.StoreRejectedCount;
                    if (failedCount > 0)
                    {
                        chunkRetried = failedCount;
                        string repairPrompt = BuildRepairPrompt(commitReport);
                        string repairResponse = await _llm.CompleteAsync(sysPrompt, repairPrompt, runCts.Token).ConfigureAwait(false);

                        CommitIrReport repairReport;
                        await _storeLock.WaitAsync(runCts.Token).ConfigureAwait(false);
                        try
                        {
                            repairReport = proto.CommitIr(_store, payload.BatchId, repairResponse, allowPartial: true);
                        }
                        finally
                        {
                            _storeLock.Release();
                        }

                        chunkAccepted += repairReport.AcceptedCount;
                        chunkRepaired = repairReport.AcceptedCount;
                        chunkPropagated += repairReport.PropagatedOccurrences;
                        chunkUnresolvedRejected = repairReport.LinterRejectedCount + repairReport.StoreRejectedCount;
                        batchStatus = repairReport.BatchStatus;
                        CollectCommitWarnings(payload.BatchId, repairReport, chunkWarnings);
                    }
                }
                catch (OperationCanceledException)
                {
                    await ReleaseBatchSafeAsync(payload.BatchId).ConfigureAwait(false);
                    throw;
                }
                catch (Exception ex)
                {
                    chunkWarnings.Add($"Batch {payload.BatchId} ({payload.RelFile}) failed: {ex.Message}");
                }

                // 未完全提交的批次主动释放租约，退回待翻池供后续或 Agent 接手
                if (!string.Equals(batchStatus, "committed", StringComparison.OrdinalIgnoreCase))
                {
                    await ReleaseBatchSafeAsync(payload.BatchId).ConfigureAwait(false);
                }

                BatchProgressUpdate? progressUpdate = null;
                await _storeLock.WaitAsync(CancellationToken.None).ConfigureAwait(false);
                try
                {
                    chunksProcessed++;
                    itemsAttempted += payload.ItemCount;
                    acceptedTotal += chunkAccepted;
                    retriedTotal += chunkRetried;
                    repairedTotal += chunkRepaired;
                    rejectedTotal += chunkUnresolvedRejected;
                    propagatedTotal += chunkPropagated;

                    foreach (var w in chunkWarnings)
                        warnings.Add(w);

                    if (chunkAccepted == 0)
                    {
                        stoppedZeroProgress = true;
                        warnings.Add($"Zero-progress guard triggered on batch {payload.BatchId} ({payload.RelFile}): aborting batch to prevent infinite loop.");
                        runCts.Cancel();
                    }
                    else if (onProgress is not null)
                    {
                        var stats = _store.GetStats();
                        string phase = payload.RelFile.EndsWith(".csv", StringComparison.OrdinalIgnoreCase) ? "CSV-Glossary" : "ERB";
                        progressUpdate = new BatchProgressUpdate(
                            Phase: phase,
                            ChunksProcessed: chunksProcessed,
                            ChunkAccepted: chunkAccepted,
                            ChunkAttempted: payload.ItemCount,
                            ChunkRepaired: chunkRepaired,
                            TotalAccepted: acceptedTotal,
                            TotalPendingRemaining: stats.PendingUnique,
                            Elapsed: sw.Elapsed,
                            RelFile: payload.RelFile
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

        async Task ReleaseBatchSafeAsync(string batchId)
        {
            await _storeLock.WaitAsync(CancellationToken.None).ConfigureAwait(false);
            try
            {
                _store.ReleaseBatch(batchId);
            }
            finally
            {
                _storeLock.Release();
            }
        }

        var workers = Enumerable.Range(0, concurrency).Select(_ => WorkerAsync()).ToArray();
        try
        {
            await Task.WhenAll(workers).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (stoppedZeroProgress && !ct.IsCancellationRequested)
        {
            // Zero-progress guard graceful stop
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
            ConcurrencyUsed: concurrency,
            ElapsedSeconds: Math.Round(sw.Elapsed.TotalSeconds, 2),
            StoppedDueToZeroProgress: stoppedZeroProgress,
            Warnings: warnings
        );
    }

    private static void CollectCommitWarnings(string batchId, CommitIrReport report, List<string> target)
    {
        if (report.Warnings is { Count: > 0 })
        {
            foreach (var w in report.Warnings)
                target.Add($"Batch {batchId} [{w.Id}] {w.Reason}");
        }
        foreach (var r in report.LinterRejections)
        {
            target.Add($"Batch {batchId} [{r.Id}] {r.Reason}");
        }
        foreach (var r in report.StoreRejections)
        {
            target.Add($"Batch {batchId} hash {r.Hash} rejected: {r.Reason}");
        }
    }

    public static string BuildSystemPrompt()
    {
        return """
            You are an expert Japanese-to-Simplified-Chinese localization translator for Emuera (ERA) text games.
            The user prompt uses the compact Pruned-IR format:
            - `[GLOSSARY] term=translation | ...`: established terminology; follow it consistently.
            - `[FUNC] @name (file)` and `IF ...` / `CASE ...`: execution and branch context.
            - `[CONCAT_GROUP] ... [/CONCAT_GROUP]`: inline fragments printed sequentially on the same line; keep them fluent together.
            - `[7A3.2A]` / `[7A3.B9]` (batch-scoped short IDs, optionally followed by `[BTN]`, `[HTML]`, `[ALIGN_C]`, `[WIDTH:N]`): entries you MUST translate.
            - `[=] ... -> (同[7A3.2A])`: already deduplicated reference; DO NOT output an entry for `[=]`.

            Strict rules:
            1. Output ONLY a valid JSON object mapping each batch-scoped ID to its Simplified Chinese translation, e.g. {"7A3.2A":"...","7A3.B9":"..."}.
            2. Preserve EVERY Emuera placeholder and formatting expression verbatim and in the exact same count/order:
               - `%...%` (e.g. %CALLNAME:MASTER%, %NAME:TARGET%, %"",10,LEFT%)
               - `{...}` (e.g. {LOCAL}, {ARG:0})
               - `\@...\@` ternary inline expressions (translate only the human-readable Japanese text inside if safe, NEVER alter `\@`, `?`, `#`, `\@` structure or condition expressions)
            3. Keep leading/trailing spaces or full-width alignment padding if the original clearly uses them for layout.
            """;
    }

    private static string BuildRepairPrompt(CommitIrReport commitReport)
    {
        var rejected = new List<object>();
        foreach (var l in commitReport.LinterRejections)
        {
            rejected.Add(new
            {
                id = l.Id,
                original = l.Original,
                previousTranslation = l.Translation,
                error = l.Reason
            });
        }

        if (commitReport.StoreRejectionDetails is { Count: > 0 })
        {
            foreach (var d in commitReport.StoreRejectionDetails)
            {
                rejected.Add(new
                {
                    id = d.Id,
                    original = d.Original,
                    previousTranslation = d.Translation,
                    error = d.Reason
                });
            }
        }
        else
        {
            foreach (var s in commitReport.StoreRejections)
            {
                rejected.Add(new
                {
                    id = s.Hash,
                    original = "",
                    previousTranslation = "",
                    error = s.Reason
                });
            }
        }

        var payload = new
        {
            instruction = "Fix the rejected translations below so that every placeholder signature and format rule matches `original` exactly. Output ONLY a JSON object mapping each batch-scoped ID to its fixed translation.",
            rejectedItems = rejected
        };

        return JsonSerializer.Serialize(payload, AgentTranslationDefaults.JsonOpts);
    }
}
