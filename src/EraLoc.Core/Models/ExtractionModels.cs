namespace EraLoc.Core.Models;

public enum SymbolLinkageKind
{
    Subscript = 0,
    Getnum = 1,
    LogicSync = 2,
    DynamicWarning = 3
}

public sealed record SymbolLinkageSite(
    string RelFile,
    int LineNo,
    SymbolLinkageKind Kind,
    string TargetKey,
    string? OriginalText = null,
    bool AllowUnquotedAssign = false
);

public sealed record ExtractedFunction(
    string FuncName,
    string RelFile,
    bool IsReachable,
    TranslationTier Tier,
    int LineCount
);

public sealed record ExtractedItem(
    string TextHash,
    string Original,
    TranslationTier Tier,
    TextStage Stage,
    string PlaceholderSig,
    string RelFile,
    string FuncName,
    int LineNo,
    int SpanStart,
    int SpanEnd,
    string CommandKind,
    IReadOnlyList<string> BranchPath,
    string? CsvField,
    string? BlockLabel = null
);

public sealed record UnresolvedCallStat(string FuncName, int Count);

public sealed record CallRule(
    string FuncName,
    string Mode = "Allow",
    IReadOnlyList<int>? ArgIndices = null,
    string? Note = null
);

public sealed record ExtractionDiagnostics(
    int SafeCallFuncCount,
    int SafeCallArgCount,
    int BlockedCallArgCount,
    IReadOnlyList<UnresolvedCallStat> TopUnresolvedCalls,
    int SafeReturnFuncCount = 0,
    int SafeReturnTextCount = 0,
    int LogicKeyLockedCount = 0,
    IReadOnlyList<string>? LogicKeyLockedSamples = null
);

public sealed record BaselineDiagnostic(
    int Level,
    string RelFile,
    int LineNo,
    string Message
);

public sealed record ExtractionBundle(
    IReadOnlyList<ExtractedFunction> Functions,
    IReadOnlyList<ExtractedItem> Items,
    ExtractionDiagnostics? Diagnostics = null,
    IReadOnlyList<SymbolLinkageSite>? SymbolLinkageSites = null,
    IReadOnlyList<BaselineDiagnostic>? BaselineDiagnostics = null
);

public sealed record TmCandidate(
    string TextHash,
    string Original,
    string MatchedOriginal,
    string MatchedTranslation,
    double Similarity,
    TextStage MatchedStage
);

public sealed record ExtractionDiffReport(
    int AddedCount,
    int PreservedTranslatedCount,
    int PreservedPendingCount,
    int ObsoleteCount,
    int TmMatchedCount,
    IReadOnlyList<TmCandidate> TmCandidates
);
