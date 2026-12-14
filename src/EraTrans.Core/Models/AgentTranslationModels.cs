using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using EraTrans.Core.Validation;

namespace EraTrans.Core.Models;

/// <summary>
/// 调用图可达性与优先级分层（L0 自动隔离，L1-L3 按游玩优先级推进）
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum TranslationTier
{
    /// <summary>不可达死代码或纯 ASCII Art / 无日文噪点</summary>
    L0_DeadOrNoise = 0,
    /// <summary>核心骨架：标题、系统设置、商店、主界面、基础 CSV</summary>
    L1_CoreSkeleton = 1,
    /// <summary>可达主玩法：战斗、事件、系统提示（含 OLD FILE 中被调用的活函数）</summary>
    L2_ReachableGameplay = 2,
    /// <summary>扩展词库与角色口上：Str.csv、预设、各角色独立口上</summary>
    L3_BulkContentAndKojo = 3
}

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum TextStage
{
    Ignored = -1,
    Pending = 0,
    Translated = 1,
    Verified = 2
}

/// <summary>
/// 下发给 AI Agent 的工作块：带折叠条件分支骨架，剥离无用运算/排版代码，巨型函数按 CASE/IF 块切分
/// </summary>
public sealed record AgentWorkChunk(
    string ChunkId,
    string FuncName,
    string RelFile,
    TranslationTier Tier,
    string? BlockLabel,
    int EstimatedTokens,
    IReadOnlyList<AgentWorkItem> Items,
    IReadOnlyList<GlossaryHint> GlossaryHints
);

public sealed record AgentWorkItem(
    string Hash,
    string Original,
    IReadOnlyList<string> BranchPath,
    string? CsvField,
    string CommandKind,
    string? RelFile = null,
    string? FuncName = null,
    string? BlockLabel = null
);

public sealed record GlossaryHint(
    string Table,
    string Original,
    string Translation
);

public sealed record GlossaryEntry(
    string Table,
    string Original,
    string Translation,
    bool Verified = false
);

/// <summary>
/// AI Agent 回填负载：仅需 hash 与 translation，写入即自动跨全库传播
/// </summary>
public sealed record AgentCommitItem(
    string Hash,
    string Translation,
    TextStage Stage = TextStage.Translated
);

public sealed record CommitReport(
    int AcceptedCount,
    int RejectedCount,
    int PropagatedOccurrences,
    IReadOnlyList<CommitRejection> Rejections,
    IReadOnlyList<LintIssue>? Warnings = null
);

public sealed record CommitRejection(
    string Hash,
    string Reason,
    string? RelFile = null,
    string? FuncName = null,
    int LineNo = 0,
    string? CommandKind = null,
    string? Hint = null
);

public sealed record TierStats(
    TranslationTier Tier,
    int TotalUnique,
    int Pending,
    int Translated,
    int Verified,
    int Ignored,
    int PendingChars,
    int DoneChars
);

public sealed record ProjectStatsReport(
    int TotalFunctions,
    int ReachableFunctions,
    int TotalOccurrences,
    int TotalUniqueTexts,
    int PendingUnique,
    int DoneUnique,
    int IgnoredUnique,
    double CompletionPercent,
    IReadOnlyList<TierStats> Tiers,
    int ActiveLeasedBatches = 0,
    int LeasedUnique = 0
);

public sealed record WriteBackOccurrence(
    string RelFile,
    int LineNo,
    int SpanStart,
    int SpanEnd,
    string Original,
    string Translation
);

public enum CsvWriteBackMode
{
    PreserveOriginal = 0,
    AliasSidecar = 1,
    OverwriteRaw = 2
}

public sealed record WriteBackOptions(
    bool PreserveCsvIdentifiers = true,
    bool CompensateAlignmentPadding = false,
    CsvWriteBackMode? CsvMode = null
)
{
    public CsvWriteBackMode EffectiveCsvMode =>
        CsvMode ?? (PreserveCsvIdentifiers ? CsvWriteBackMode.PreserveOriginal : CsvWriteBackMode.OverwriteRaw);
}

public sealed record WriteBackSkippedItem(
    string RelFile,
    int LineNo,
    int SpanStart,
    int SpanEnd,
    string Original,
    string Translation,
    string Reason,
    string Hint
);

public sealed record WriteBackReport(
    string OutDir,
    int CopiedFiles,
    int PatchedFiles,
    int AppliedOccurrences,
    int SkippedOccurrences,
    IReadOnlyList<string> Warnings,
    IReadOnlyList<WriteBackSkippedItem>? SkippedItems = null,
    int PreservedCsvOccurrences = 0,
    int GeneratedAliasFiles = 0,
    int GeneratedAliasEntries = 0
);

public sealed record EmueraDiagnosticItem(
    int Level,
    string? File,
    int Line,
    string Message
);

public sealed record EmueraVerifyReport(
    bool Success,
    int FileCount,
    long ElapsedMs,
    int Level1Count,
    int Level2Count,
    int Level3Count,
    IReadOnlyList<EmueraDiagnosticItem> SampleDiagnostics
);

public sealed record EmueraBaselineDiffReport(
    EmueraVerifyReport Report,
    EmueraVerifyReport Baseline,
    int NewLevel1,
    int NewLevel2,
    int NewLevel3,
    IReadOnlyList<EmueraDiagnosticItem> NewDiagnostics
);

public sealed record IrBatchItem(
    string ShortId,
    string TextHash,
    string Original,
    string CommandKind,
    string RelFile,
    string FuncName
);

public sealed record IrBatchRecord(
    string BatchId,
    TranslationTier Tier,
    string Status,
    string LeasedAt,
    string LeasedUntil,
    string? CommittedAt,
    IReadOnlyDictionary<string, IrBatchItem> Items
);

public sealed record IrBatchSummary(
    string BatchId,
    TranslationTier Tier,
    string Status,
    string LeasedAt,
    string LeasedUntil,
    string? CommittedAt,
    int ItemCount,
    int PendingItemCount,
    string? SampleRelFile
);

public sealed record TextOccurrenceSummary(
    string RelFile,
    string FuncName,
    int LineNo,
    string CommandKind
);

public sealed record TextQueryEntry(
    string TextHash,
    string Original,
    string Translation,
    TranslationTier Tier,
    TextStage Stage,
    int OccurrenceCount,
    IReadOnlyList<TextOccurrenceSummary> SampleOccurrences
);

public sealed record TextQueryResult(
    int TotalMatched,
    IReadOnlyList<TextQueryEntry> Items
);

public sealed record TextResetReport(
    int ResetCount,
    int SkippedVerifiedCount,
    int ReleasedBatchCount
);

public sealed record FileProgressEntry(
    string Path,
    int TotalUnique,
    int Pending,
    int Translated,
    int Verified,
    int Ignored,
    int Leased,
    int PendingChars,
    double CompletionPercent
);

public sealed record ContextOccurrenceItem(
    long OccurrenceId,
    int LineNo,
    string RelFile,
    string FuncName,
    string CommandKind,
    IReadOnlyList<string> BranchPath,
    string? CsvField,
    string TextHash,
    string Original,
    string Translation,
    TextStage Stage,
    TranslationTier Tier
);

public static class AgentTranslationDefaults
{
    public const int DefaultMaxChunkChars = 4000;
    public const int DefaultMaxChunkEntries = 80;
    public const int DefaultLintLimit = 50;

    public static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    public static readonly JsonSerializerOptions CompactJsonOpts = new()
    {
        WriteIndented = false,
        PropertyNameCaseInsensitive = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };
}

public sealed record SourceLineEntry(
    int LineNo,
    string Text
);

public sealed record SourceReadReport(
    string RelFile,
    int TotalLines,
    int StartLine,
    int EndLine,
    IReadOnlyList<SourceLineEntry> Lines
);

public sealed record UnextractedLineItem(
    string RelFile,
    int LineNo,
    string Category,
    string Text
);

public sealed record UnextractedScanReport(
    int ScannedFiles,
    int TotalUnextractedLines,
    int CommentOnlyJapaneseLines,
    IReadOnlyDictionary<string, int> CategoryCounts,
    IReadOnlyList<UnextractedLineItem> Items
);

public sealed record DiagnosticTextItem(
    string TextHash,
    string Original,
    TranslationTier Tier,
    TextStage Stage,
    string RelFile,
    string FuncName,
    int LineNo,
    string CommandKind
);

public sealed record DiagnosticsReport(
    ExtractionDiagnostics? ExtractionDiagnostics,
    int IgnoredTotalCount,
    int L0TotalCount,
    IReadOnlyList<DiagnosticTextItem> Items,
    IReadOnlyList<CallRule>? ActiveCallRules = null
);

public sealed record BuiltinGlossarySeedReport(
    int GlossaryUpdated,
    int TextsPreTranslated,
    int SkippedExisting
);
