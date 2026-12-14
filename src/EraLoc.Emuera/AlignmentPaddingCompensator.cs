using System.Text;
using EraLoc.Core.Models;
using EraLoc.Core.Text;

namespace EraLoc.Emuera;

/// <summary>
/// 对齐空格补偿器（移植自 EraTrans 三段式严格规则）：
/// 基于 EraDisplayWidth（CP932 / 框线 / 窄三角 / 进度条规则）自动补偿 ERB 菜单与选项中的硬编码对齐空格，
/// 避免翻译后字符宽度变化导致界面错位，同时不误伤普通对话、缩进和 PRINTC 等引擎自动对齐指令：
/// 1. 同函数内“实锤右对齐”的前导空格（至少 2 行前导空格数不同但总显示宽度完全相等）；
/// 2. 行内双栏间距（动态占位符之外的 >=2 个连续全角空格或 >=3 个连续半角空格）；
/// 3. 不换行内联 PRINT 系列（PRINT/PRINTFORM/PRINTPLAIN 等，不含 PRINTL/PRINTC/PRINTBUTTON）的尾部列宽空格。
/// </summary>
public static class AlignmentPaddingCompensator
{
    private const char FullWidthSpace = '\u3000';

    private static readonly char[] RightAnchorChars =
        ['：', ':', '|', '｜', '【', '[', '（', '(', '/', '／', '─', '―', '-'];

    private static readonly HashSet<string> InlinePrintCommands = new(StringComparer.OrdinalIgnoreCase)
    {
        "PRINT", "PRINTFORM", "PRINTPLAIN", "PRINTPLAINFORM", "PRINTSINGLE", "PRINTSINGLEFORM"
    };

    public static int GetDisplayWidth(string? text) => EraDisplayWidth.GetWidth(text);

    public static int GetStaticDisplayWidth(string? text)
    {
        if (string.IsNullOrEmpty(text)) return 0;
        string stripped = EraFormParser.ExtractStaticText(text);
        return EraDisplayWidth.GetWidth(stripped);
    }

    public static IReadOnlyList<WriteBackOccurrence> CompensateFileOccurrences(
        string[] lines,
        IReadOnlyList<WriteBackOccurrence> occurrences)
    {
        ArgumentNullException.ThrowIfNull(lines);
        ArgumentNullException.ThrowIfNull(occurrences);

        if (occurrences.Count == 0)
            return occurrences;

        var result = occurrences.ToArray();

        // Pass 1: 同 @FUNCTION 内实锤右对齐的前导空格
        ApplyProvenLeadingRightAlignment(lines, result);

        // Pass 2: 行内双栏间距（内部连续对齐空格）
        for (int i = 0; i < result.Length; i++)
        {
            var occ = result[i];
            if (TryCompensateInternalColumnPadding(occ.Original, occ.Translation, out string adjusted))
            {
                result[i] = occ with { Translation = adjusted };
            }
        }

        // Pass 3: 不换行内联 PRINT 单元格的尾部对齐空格（含兄弟行推导的满宽单元格）
        var provenInlineCellWidths = CollectProvenInlineCellWidths(lines);
        for (int i = 0; i < result.Length; i++)
        {
            var occ = result[i];
            if (TryCompensateTrailingInlinePrintPadding(lines, result, i, provenInlineCellWidths, out var adjusted))
            {
                result[i] = adjusted;
            }
        }

        return result;
    }

    private static string BuildPadding(int targetWidth, bool preferFullWidth)
    {
        if (targetWidth <= 0)
            return string.Empty;

        if (!preferFullWidth)
            return new string(' ', targetWidth);

        int fullCount = targetWidth / 2;
        int halfCount = targetWidth % 2;
        var sb = new StringBuilder(fullCount + halfCount);
        if (fullCount > 0)
            sb.Append(FullWidthSpace, fullCount);
        if (halfCount > 0)
            sb.Append(' ');
        return sb.ToString();
    }

    private static Dictionary<(int FuncLineIdx, int TotalWidth), bool> CollectProvenInlineCellWidths(string[] lines)
    {
        var counts = new Dictionary<(int FuncLineIdx, int TotalWidth), (int Count, int FullWidthVotes)>();
        int currentFuncLineIdx = 0;

        for (int lineIdx = 0; lineIdx < lines.Length; lineIdx++)
        {
            string line = lines[lineIdx];
            int p = 0;
            while (p < line.Length && (line[p] == ' ' || line[p] == '\t'))
                p++;

            if (p >= line.Length)
                continue;

            if (line[p] == '@')
            {
                currentFuncLineIdx = lineIdx;
                continue;
            }

            int tokEnd = p;
            while (tokEnd < line.Length && (char.IsLetter(line[tokEnd]) || line[tokEnd] == '_'))
                tokEnd++;

            if (tokEnd == p || tokEnd >= line.Length || (line[tokEnd] != ' ' && line[tokEnd] != '\t'))
                continue;

            string cmd = line[p..tokEnd];
            if (!InlinePrintCommands.Contains(cmd))
                continue;

            ReadOnlySpan<char> payload = line.AsSpan(tokEnd + 1);
            if (payload.IsEmpty || ContainsDynamicPlaceholder(payload))
                continue;

            int fullCount = 0;
            int halfCount = 0;
            int bodyEnd = payload.Length;
            while (bodyEnd > 0)
            {
                char c = payload[bodyEnd - 1];
                if (c == FullWidthSpace)
                {
                    fullCount++;
                    bodyEnd--;
                }
                else if (c == ' ')
                {
                    halfCount++;
                    bodyEnd--;
                }
                else
                {
                    break;
                }
            }

            if (bodyEnd == 0 || (fullCount == 0 && halfCount < 2))
                continue;

            int totalWidth = EraDisplayWidth.GetWidth(payload.ToString());
            var key = (currentFuncLineIdx, totalWidth);
            counts.TryGetValue(key, out var entry);
            counts[key] = (entry.Count + 1, entry.FullWidthVotes + (fullCount > 0 ? 1 : 0));
        }

        var proven = new Dictionary<(int FuncLineIdx, int TotalWidth), bool>();
        foreach (var (key, entry) in counts)
        {
            if (entry.Count >= 2)
            {
                proven[key] = entry.FullWidthVotes * 2 >= entry.Count;
            }
        }
        return proven;
    }

    private static bool TryCompensateTrailingInlinePrintPadding(
        string[] lines,
        WriteBackOccurrence[] allOccurrences,
        int currentIndex,
        Dictionary<(int FuncLineIdx, int TotalWidth), bool> provenInlineCellWidths,
        out WriteBackOccurrence adjusted)
    {
        var occ = allOccurrences[currentIndex];
        adjusted = occ;

        int lineIdx = occ.LineNo - 1;
        if (lineIdx < 0 || lineIdx >= lines.Length)
            return false;

        string line = lines[lineIdx];
        if (occ.SpanStart < 0 || occ.SpanEnd > line.Length || occ.SpanStart > occ.SpanEnd)
            return false;

        if (!string.Equals(line[occ.SpanStart..occ.SpanEnd], occ.Original, StringComparison.Ordinal))
            return false;

        if (occ.Original.IndexOfAny(['\r', '\n']) >= 0 ||
            occ.Translation.IndexOfAny(['\r', '\n']) >= 0 ||
            ContainsDynamicPlaceholder(occ.Original) ||
            ContainsDynamicPlaceholder(occ.Translation))
        {
            return false;
        }

        if (!IsInlinePrintCommandLine(line, occ.SpanStart))
            return false;

        // 若同一行在 occ.SpanEnd 之后还有其他待写回跨度，则不扩展到行尾
        for (int k = 0; k < allOccurrences.Length; k++)
        {
            if (k == currentIndex) continue;
            if (allOccurrences[k].LineNo == occ.LineNo && allOccurrences[k].SpanStart >= occ.SpanEnd)
                return false;
        }

        // 要求 occ.SpanEnd 到行尾全是纯空格
        int fullCount = 0;
        int halfCount = 0;
        for (int i = occ.SpanEnd; i < line.Length; i++)
        {
            char c = line[i];
            if (c == FullWidthSpace)
                fullCount++;
            else if (c == ' ')
                halfCount++;
            else
                return false;
        }

        string trailingSpaces = line[occ.SpanEnd..];
        int trailingWidth = EraDisplayWidth.GetWidth(trailingSpaces);
        int origTotalWidth = EraDisplayWidth.GetWidth(occ.Original) + trailingWidth;

        bool useFullWidth;
        int minPadWidth;
        if (fullCount > 0 || halfCount >= 2)
        {
            useFullWidth = fullCount > 0;
            minPadWidth = useFullWidth ? 2 : 1;
        }
        else
        {
            int funcLineIdx = FindEnclosingFunctionLineIndex(lines, lineIdx);
            if (!provenInlineCellWidths.TryGetValue((funcLineIdx, origTotalWidth), out useFullWidth))
                return false;

            minPadWidth = trailingWidth > 0 ? 1 : 0;
        }

        string trimmedReplacement = occ.Translation.TrimEnd(FullWidthSpace, ' ');
        int transWidth = EraDisplayWidth.GetWidth(trimmedReplacement);
        int newTrailingWidth = Math.Max(minPadWidth, origTotalWidth - transWidth);

        string newTranslation = trimmedReplacement + BuildPadding(newTrailingWidth, useFullWidth);
        string expandedOriginal = occ.Original + trailingSpaces;

        if (string.Equals(newTranslation, occ.Translation + trailingSpaces, StringComparison.Ordinal))
            return false;

        adjusted = occ with
        {
            SpanEnd = line.Length,
            Original = expandedOriginal,
            Translation = newTranslation
        };
        return true;
    }

    private static bool IsInlinePrintCommandLine(string line, int spanStart)
    {
        if (spanStart <= 0 || spanStart > line.Length)
            return false;

        int p = 0;
        while (p < spanStart && (line[p] == ' ' || line[p] == '\t'))
            p++;

        int tokEnd = p;
        while (tokEnd < spanStart && (char.IsLetter(line[tokEnd]) || line[tokEnd] == '_'))
            tokEnd++;

        if (tokEnd == p)
            return false;

        string cmd = line[p..tokEnd];
        return InlinePrintCommands.Contains(cmd);
    }

    private static void ApplyProvenLeadingRightAlignment(string[] lines, WriteBackOccurrence[] occurrences)
    {
        var groups = new Dictionary<(int FuncLineIdx, int TotalWidth), List<(int Index, int LeadWidth, bool UseFullWidth)>>();

        for (int i = 0; i < occurrences.Length; i++)
        {
            var occ = occurrences[i];
            int lineIdx = occ.LineNo - 1;
            if (lineIdx < 0 || lineIdx >= lines.Length)
                continue;

            string line = lines[lineIdx];
            if (occ.SpanStart < 0 || occ.SpanEnd > line.Length || occ.SpanStart > occ.SpanEnd)
                continue;
            if (!string.Equals(line[occ.SpanStart..occ.SpanEnd], occ.Original, StringComparison.Ordinal))
                continue;

            if (occ.Original.IndexOfAny(['\r', '\n']) >= 0 ||
                occ.Translation.IndexOfAny(['\r', '\n']) >= 0)
                continue;

            if (!TrySplitLeadingPadding(occ.Original, out string origPad, out string origBody, out bool useFullWidth))
                continue;

            if (ContainsDynamicPlaceholder(origBody) || ContainsDynamicPlaceholder(occ.Translation))
                continue;

            int funcLineIdx = FindEnclosingFunctionLineIndex(lines, lineIdx);
            int leadWidth = EraDisplayWidth.GetWidth(origPad);
            int totalWidth = leadWidth + EraDisplayWidth.GetWidth(origBody);
            var key = (funcLineIdx, totalWidth);
            if (!groups.TryGetValue(key, out var list))
            {
                list = new List<(int, int, bool)>();
                groups[key] = list;
            }
            list.Add((i, leadWidth, useFullWidth));
        }

        foreach (((int _, int targetTotalWidth), var list) in groups)
        {
            if (list.Count < 2)
                continue;

            int firstLead = list[0].LeadWidth;
            bool hasVaryingLead = false;
            for (int k = 1; k < list.Count; k++)
            {
                if (list[k].LeadWidth != firstLead)
                {
                    hasVaryingLead = true;
                    break;
                }
            }

            if (!hasVaryingLead)
                continue;

            foreach ((int occIndex, int _, bool useFullWidth) in list)
            {
                var occ = occurrences[occIndex];
                string transBody = TrimLeadingAlignmentSpaces(occ.Translation);
                if (transBody.Length == 0)
                    continue;

                int newLeadWidth = Math.Max(0, targetTotalWidth - EraDisplayWidth.GetWidth(transBody));
                string compensated = BuildPadding(newLeadWidth, useFullWidth) + transBody;
                if (!string.Equals(compensated, occ.Translation, StringComparison.Ordinal))
                {
                    occurrences[occIndex] = occ with { Translation = compensated };
                }
            }
        }
    }

    public static bool TryCompensateInternalColumnPadding(
        string original,
        string translation,
        out string compensated)
    {
        compensated = translation;
        if (string.IsNullOrEmpty(original) ||
            string.IsNullOrEmpty(translation) ||
            original.IndexOfAny(['\r', '\n']) >= 0 ||
            translation.IndexOfAny(['\r', '\n']) >= 0)
        {
            return false;
        }

        if (!TryFindFirstInternalPaddingRun(
                original,
                out int origPadStart,
                out int origPadEnd,
                out bool useFullWidth))
        {
            return false;
        }

        ReadOnlySpan<char> origLeft = original.AsSpan(0, origPadStart);
        ReadOnlySpan<char> origPad = original.AsSpan(origPadStart, origPadEnd - origPadStart);
        ReadOnlySpan<char> origRight = original.AsSpan(origPadEnd);

        if (ContainsDynamicPlaceholder(origLeft))
            return false;

        int targetColumn = EraDisplayWidth.GetWidth(origLeft.ToString()) + EraDisplayWidth.GetWidth(origPad.ToString());
        int minPadWidth = useFullWidth ? 2 : 1;

        if (TryFindFirstInternalPaddingRun(translation, out int transPadStart, out int transPadEnd, out _))
        {
            ReadOnlySpan<char> transLeft = translation.AsSpan(0, transPadStart);
            if (ContainsDynamicPlaceholder(transLeft))
                return false;

            ReadOnlySpan<char> transRight = translation.AsSpan(transPadEnd);
            int newPadWidth = Math.Max(minPadWidth, targetColumn - EraDisplayWidth.GetWidth(transLeft.ToString()));
            string rebuilt = string.Concat(transLeft, BuildPadding(newPadWidth, useFullWidth), transRight);
            if (!string.Equals(rebuilt, translation, StringComparison.Ordinal))
            {
                compensated = rebuilt;
                return true;
            }
            return false;
        }

        if (TryFindRightAnchorSplit(origRight, translation, out int splitLeftEnd, out int splitRightStart))
        {
            ReadOnlySpan<char> transLeft = translation.AsSpan(0, splitLeftEnd);
            if (transLeft.IsEmpty || ContainsDynamicPlaceholder(transLeft))
                return false;

            ReadOnlySpan<char> transRight = translation.AsSpan(splitRightStart);
            int newPadWidth = Math.Max(minPadWidth, targetColumn - EraDisplayWidth.GetWidth(transLeft.ToString()));
            string rebuilt = string.Concat(transLeft, BuildPadding(newPadWidth, useFullWidth), transRight);
            if (!string.Equals(rebuilt, translation, StringComparison.Ordinal))
            {
                compensated = rebuilt;
                return true;
            }
        }

        return false;
    }

    private static bool TrySplitLeadingPadding(
        string text,
        out string pad,
        out string body,
        out bool useFullWidth)
    {
        pad = string.Empty;
        body = string.Empty;
        useFullWidth = false;

        int i = 0;
        int fullCount = 0;
        int halfCount = 0;
        while (i < text.Length && (text[i] == FullWidthSpace || text[i] == ' '))
        {
            if (text[i] == FullWidthSpace)
                fullCount++;
            else
                halfCount++;
            i++;
        }

        if (i >= text.Length)
            return false;

        if (fullCount < 2 && halfCount < 3)
            return false;

        pad = text[..i];
        body = text[i..];
        useFullWidth = fullCount > 0;
        return body.Length > 0;
    }

    private static string TrimLeadingAlignmentSpaces(string text)
    {
        int i = 0;
        while (i < text.Length && (text[i] == FullWidthSpace || text[i] == ' '))
            i++;
        return i == 0 ? text : text[i..];
    }

    private static bool TryFindFirstInternalPaddingRun(
        string text,
        out int padStart,
        out int padEnd,
        out bool useFullWidth)
    {
        padStart = -1;
        padEnd = -1;
        useFullWidth = false;

        int n = text.Length;
        int i = 0;

        while (i < n && (text[i] == FullWidthSpace || text[i] == ' '))
            i++;

        bool inPercent = false;
        int braceDepth = 0;
        bool inTernary = false;

        while (i < n)
        {
            char c = text[i];
            if (c == '\\' && i + 1 < n)
            {
                if (text[i + 1] == '@')
                    inTernary = !inTernary;
                i += 2;
                continue;
            }

            if (c == '%')
            {
                inPercent = !inPercent;
                i++;
                continue;
            }

            if (!inPercent)
            {
                if (c == '{')
                {
                    braceDepth++;
                    i++;
                    continue;
                }
                if (c == '}' && braceDepth > 0)
                {
                    braceDepth--;
                    i++;
                    continue;
                }
            }

            if (!inPercent && braceDepth == 0 && !inTernary && (c == FullWidthSpace || c == ' '))
            {
                int runStart = i;
                int fullCount = 0;
                int halfCount = 0;
                while (i < n && (text[i] == FullWidthSpace || text[i] == ' '))
                {
                    if (text[i] == FullWidthSpace)
                        fullCount++;
                    else
                        halfCount++;
                    i++;
                }

                if (i < n && (fullCount >= 2 || halfCount >= 3))
                {
                    padStart = runStart;
                    padEnd = i;
                    useFullWidth = fullCount > 0;
                    return true;
                }

                continue;
            }

            i++;
        }

        return false;
    }

    private static bool TryFindRightAnchorSplit(
        ReadOnlySpan<char> origRight,
        string translation,
        out int leftEnd,
        out int rightStart)
    {
        leftEnd = -1;
        rightStart = -1;

        if (origRight.IsEmpty)
            return false;

        int anchorIdx = -1;
        if (origRight.Length >= 2 && origRight[0] == '\\' && origRight[1] == '@')
        {
            anchorIdx = translation.IndexOf("\\@", StringComparison.Ordinal);
        }
        else if (Array.IndexOf(RightAnchorChars, origRight[0]) >= 0)
        {
            anchorIdx = translation.IndexOf(origRight[0]);
        }

        if (anchorIdx <= 0)
            return false;

        int trimEnd = anchorIdx;
        while (trimEnd > 0 && (translation[trimEnd - 1] == FullWidthSpace || translation[trimEnd - 1] == ' '))
            trimEnd--;

        if (trimEnd == 0)
            return false;

        leftEnd = trimEnd;
        rightStart = anchorIdx;
        return true;
    }

    private static bool ContainsDynamicPlaceholder(ReadOnlySpan<char> text)
    {
        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            if (c is '%' or '{')
                return true;
            if (c == '\\' && i + 1 < text.Length && text[i + 1] == '@')
                return true;
        }
        return false;
    }

    private static int FindEnclosingFunctionLineIndex(string[] lines, int lineIdx)
    {
        for (int i = Math.Min(lineIdx, lines.Length - 1); i >= 0; i--)
        {
            string line = lines[i];
            int p = 0;
            while (p < line.Length && (line[p] == ' ' || line[p] == '\t'))
                p++;
            if (p < line.Length && line[p] == '@')
                return i;
        }
        return 0;
    }
}
