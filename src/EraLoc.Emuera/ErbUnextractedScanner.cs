using EraLoc.Core.Models;
using EraLoc.Core.Text;

namespace EraLoc.Emuera;

/// <summary>
/// 扫描游戏 ERB 源码中尚未进入提取库（且含日文字符）的残余行，
/// 统一复用 Emuera 侧预处理块（[SKIPSTART]/[IF_DEBUG]）与命令分类规则。
/// </summary>
public static class ErbUnextractedScanner
{
    public static UnextractedScanReport Scan(
        string gameDir,
        IReadOnlySet<(string RelFile, int LineNo)> extractedKeys,
        string? filePrefix = null,
        string? category = null,
        int limit = 100,
        int offset = 0)
    {
        if (string.IsNullOrWhiteSpace(gameDir) || !Directory.Exists(gameDir))
            throw new DirectoryNotFoundException($"Game directory not found: {gameDir}");

        limit = Math.Clamp(limit, 1, 500);
        offset = Math.Max(0, offset);

        string fullGame = Path.GetFullPath(gameDir);
        string erbDir = EraTextUtils.ResolveSubDir(fullGame, "ERB");
        string scanRoot = Directory.Exists(erbDir) ? erbDir : fullGame;

        string? normPrefix = string.IsNullOrWhiteSpace(filePrefix)
            ? null
            : filePrefix.Replace('\\', '/').TrimStart('/');

        var erbFiles = Directory.EnumerateFiles(
                scanRoot,
                "*.erb",
                new EnumerationOptions { RecurseSubdirectories = true, MatchCasing = MatchCasing.CaseInsensitive })
            .OrderBy(f => f, StringComparer.OrdinalIgnoreCase)
            .ToList();

        int scannedFiles = 0;
        int totalUnextracted = 0;
        int commentOnlyJp = 0;
        var counts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var items = new List<UnextractedLineItem>();
        int matchedIndex = 0;

        foreach (string file in erbFiles)
        {
            string rel = Path.GetRelativePath(fullGame, file).Replace('\\', '/');
            if (normPrefix != null && !rel.StartsWith(normPrefix, StringComparison.OrdinalIgnoreCase))
                continue;

            scannedFiles++;
            string[] lines = EraTextUtils.ReadGameLines(file);
            foreach (var (lineNo, raw) in EnumerateActiveLines(lines))
            {
                if (extractedKeys.Contains((rel, lineNo)))
                    continue;

                string code = EraLineSpanScanner.StripInlineComment(raw).Trim();
                if (string.IsNullOrEmpty(code))
                {
                    if (EraTextUtils.JapaneseCharRegex().IsMatch(raw))
                        commentOnlyJp++;
                    continue;
                }

                if (!EraTextUtils.JapaneseCharRegex().IsMatch(code))
                    continue;

                string cat = ClassifyLine(code);
                totalUnextracted++;
                counts[cat] = counts.TryGetValue(cat, out int c) ? c + 1 : 1;

                if (!string.IsNullOrWhiteSpace(category) && !string.Equals(cat, category, StringComparison.OrdinalIgnoreCase))
                    continue;

                if (matchedIndex >= offset && items.Count < limit)
                {
                    items.Add(new UnextractedLineItem(rel, lineNo, cat, code));
                }
                matchedIndex++;
            }
        }

        return new UnextractedScanReport(
            ScannedFiles: scannedFiles,
            TotalUnextractedLines: totalUnextracted,
            CommentOnlyJapaneseLines: commentOnlyJp,
            CategoryCounts: counts,
            Items: items);
    }

    public static IEnumerable<(int LineNo, string RawLine)> EnumerateActiveLines(IReadOnlyList<string> lines)
    {
        bool inSkipBlock = false;
        var debugStack = new Stack<(bool IsDisabled, bool FlipOnElse)>();
        for (int i = 0; i < lines.Count; i++)
        {
            int lineNo = i + 1;
            string raw = lines[i];
            string rawTrim = raw.Trim();

            if (rawTrim.Equals("[SKIPSTART]", StringComparison.OrdinalIgnoreCase))
            {
                inSkipBlock = true;
                continue;
            }
            if (rawTrim.Equals("[SKIPEND]", StringComparison.OrdinalIgnoreCase))
            {
                inSkipBlock = false;
                continue;
            }
            if (inSkipBlock)
                continue;

            if (rawTrim.Equals("[IF_DEBUG]", StringComparison.OrdinalIgnoreCase))
            {
                debugStack.Push((true, true));
                continue;
            }
            if (rawTrim.Equals("[IF_NDEBUG]", StringComparison.OrdinalIgnoreCase))
            {
                bool parentDisabled = debugStack.Count > 0 && debugStack.Peek().IsDisabled;
                debugStack.Push((parentDisabled, true));
                continue;
            }
            if (rawTrim.StartsWith("[IF ", StringComparison.OrdinalIgnoreCase))
            {
                bool parentDisabled = debugStack.Count > 0 && debugStack.Peek().IsDisabled;
                debugStack.Push((parentDisabled, false));
                continue;
            }
            if (rawTrim.Equals("[ELSE]", StringComparison.OrdinalIgnoreCase))
            {
                if (debugStack.Count > 0)
                {
                    var (wasDisabled, flipOnElse) = debugStack.Pop();
                    bool parentDisabled = debugStack.Count > 0 && debugStack.Peek().IsDisabled;
                    bool elseDisabled = flipOnElse ? (parentDisabled || !wasDisabled) : parentDisabled;
                    debugStack.Push((elseDisabled, false));
                }
                continue;
            }
            if (rawTrim.Equals("[ENDIF]", StringComparison.OrdinalIgnoreCase))
            {
                if (debugStack.Count > 0)
                    debugStack.Pop();
                continue;
            }
            if (debugStack.Count > 0 && debugStack.Peek().IsDisabled)
                continue;

            yield return (lineNo, raw);
        }
    }

    public static string ClassifyLine(string code)
    {
        if (code.StartsWith('{') || code.StartsWith('}') || code.StartsWith('"'))
            return "MULTILINE_EXPR";

        string upper = code.ToUpperInvariant();
        if (HasKeywordPrefix(upper, "PRINTBUTTON"))
            return "PRINTBUTTON_EXPR";
        if (HasKeywordPrefix(upper, "CALL") || HasKeywordPrefix(upper, "CALLF") ||
            HasKeywordPrefix(upper, "CALLFORM") || HasKeywordPrefix(upper, "CALLFORMF") ||
            HasKeywordPrefix(upper, "JUMP") || HasKeywordPrefix(upper, "JUMPFORM") ||
            HasKeywordPrefix(upper, "TRYCALL") || HasKeywordPrefix(upper, "TRYCALLFORM") ||
            HasKeywordPrefix(upper, "TRYCCALL") || HasKeywordPrefix(upper, "TRYCCALLFORM") ||
            HasKeywordPrefix(upper, "TRYJUMP") || HasKeywordPrefix(upper, "TRYJUMPFORM") ||
            HasKeywordPrefix(upper, "CATCH"))
            return "CALL_ARG";
        if (HasKeywordPrefix(upper, "IF") || HasKeywordPrefix(upper, "ELSEIF") ||
            HasKeywordPrefix(upper, "SIF") || HasKeywordPrefix(upper, "SELECTCASE") ||
            HasKeywordPrefix(upper, "CASE") || HasKeywordPrefix(upper, "WHILE") ||
            HasKeywordPrefix(upper, "REPEAT"))
            return "CASE_OR_COND";
        if (code.Contains('='))
            return "VAR_ASSIGN";

        return "OTHER";
    }

    private static bool HasKeywordPrefix(string upper, string kw)
    {
        if (!upper.StartsWith(kw, StringComparison.Ordinal))
            return false;
        if (upper.Length == kw.Length)
            return true;
        char next = upper[kw.Length];
        return char.IsWhiteSpace(next) || next is '(' or ',' or ':';
    }
}
