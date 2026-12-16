using EraLoc.Core.Models;
using EraLoc.Core.Text;

namespace EraLoc.Core.Validation;

public enum LintSeverity
{
    Warning = 0,
    Error = 1
}

public sealed record LintIssue(
    LintSeverity Severity,
    string Code,
    string Message,
    string? TextHash = null,
    string? RelFile = null,
    string? FuncName = null,
    int LineNo = 0,
    string? CommandKind = null,
    int OriginalWidth = 0,
    int TranslationWidth = 0,
    string? Hint = null);

public sealed record LintReport(
    int CheckedOccurrences,
    int ErrorCount,
    int WarningCount,
    IReadOnlyList<LintIssue> Issues);

/// <summary>
/// 本地化翻译静态质检器（零开销、纯托管逻辑，直接集成到 Commit 与 Lint 流程）：
/// 1. 校验格式完整性（禁止单行词条出现原始换行、未闭合 \@...\@、%...% 或 {...}）；
/// 2. 结合指令类型（PRINTC/PRINTLC 等定宽列 vs PRINTBUTTON vs 普通对话）检测显示宽度溢出。
/// </summary>
public static class TranslationLinter
{
    public const int DefaultMaxPrintCWidth = 28;

    private static readonly HashSet<string> FixedColumnCommands = new(StringComparer.OrdinalIgnoreCase)
    {
        "PRINTC", "PRINTLC", "PRINTFORMC", "PRINTFORMLC",
        "PRINTBUTTONC", "PRINTBUTTONLC", "PRINTSINGLEC"
    };

    private static readonly HashSet<string> FormLikeCommands = new(StringComparer.OrdinalIgnoreCase)
    {
        "PRINTFORM", "PRINTFORML", "PRINTFORMW", "PRINTFORMC", "PRINTFORMLC",
        "PRINTFORMD", "PRINTFORMDL", "PRINTFORMDW", "PRINTFORMS", "PRINTFORMSL",
        "PRINTFORMSW", "HTML_PRINT", "RETURNFORM", "LOCALS", "RESULTS",
        "STRFORM"
    };

    /// <summary>
    /// 计算字符串在 Emuera 控制台下的精确显示宽度（统一委托给 EraDisplayWidth）。
    /// </summary>
    public static int GetDisplayWidth(string? text) => EraDisplayWidth.GetWidth(text);

    /// <summary>
    /// 剥离 %VAR% / {EXPR} / \@COND?A#B\@ 动态占位符后，测量静态文本部分的显示宽度。
    /// </summary>
    public static int GetStaticDisplayWidth(string? text) => GetStaticDisplayWidth(text, commandKind: null);

    public static int GetStaticDisplayWidth(string? text, string? commandKind)
    {
        if (string.IsNullOrEmpty(text)) return 0;
        string target = !string.IsNullOrWhiteSpace(commandKind) &&
                        commandKind.StartsWith("HTML_PRINT", StringComparison.OrdinalIgnoreCase)
            ? EraHtmlParser.ExtractPlainText(text)
            : text;
        string stripped = EraFormParser.ExtractStaticText(target);
        if (string.IsNullOrWhiteSpace(commandKind) ||
            IsFormLikeCommand(commandKind) ||
            commandKind.StartsWith("HTML_PRINT", StringComparison.OrdinalIgnoreCase))
        {
            stripped = EraFormParser.UnescapeStaticText(stripped);
        }
        return EraDisplayWidth.GetWidth(stripped);
    }

    public static bool IsFixedColumnCommand(string? commandKind) =>
        !string.IsNullOrWhiteSpace(commandKind) && FixedColumnCommands.Contains(commandKind.Trim());

    public static bool IsFormLikeCommand(string? commandKind)
    {
        if (string.IsNullOrWhiteSpace(commandKind)) return false;
        string cmd = commandKind.Trim();
        return FormLikeCommands.Contains(cmd)
            || cmd.StartsWith("PRINTFORM", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// 统一提交门禁（供 SqliteStore.CommitTranslations 与 PrunedIrProtocol.CommitIr 共用）：
    /// 校验空译文、FORM/PRINTBUTTON 占位符签名一致性以及格式/HTML 结构完整性。
    /// </summary>
    public static IReadOnlyList<LintIssue> ValidateCommit(
        string original,
        string translation,
        string? commandKind = null,
        string? expectedPlaceholderSig = null,
        string? textHash = null,
        string? relFile = null,
        string? funcName = null,
        int lineNo = 0)
    {
        var issues = new List<LintIssue>();
        if (string.IsNullOrWhiteSpace(translation))
        {
            issues.Add(new LintIssue(
                LintSeverity.Error,
                "EMPTY_TRANSLATION",
                "Translation cannot be empty.",
                textHash, relFile, funcName, lineNo, commandKind,
                Hint: GetHint("EMPTY_TRANSLATION")));
            return issues;
        }

        // 不依赖指令白名单，直接以原文为基准校验占位符签名：原文有的必须保留，原文没有的不能凭空多出
        string expectedSig = expectedPlaceholderSig ?? EraTextUtils.ExtractPlaceholderSignature(original);
        string actualSig = EraTextUtils.ExtractPlaceholderSignature(translation);
        if (!string.Equals(expectedSig, actualSig, StringComparison.Ordinal))
        {
            issues.Add(new LintIssue(
                LintSeverity.Error,
                "PLACEHOLDER_MISMATCH",
                $"Placeholder mismatch: expected [{expectedSig}], got [{actualSig}].",
                textHash, relFile, funcName, lineNo, commandKind,
                Hint: GetHint("PLACEHOLDER_MISMATCH")));
        }

        issues.AddRange(ValidateFormat(original, translation, commandKind, textHash, relFile, funcName, lineNo));
        return issues;
    }

    public static string? GetHint(string code) => code switch
    {
        "EMPTY_TRANSLATION" => "Provide a non-empty translation, or mark the entry as Ignored if untranslatable.",
        "PLACEHOLDER_MISMATCH" => "Preserve all %...%, {...}, and \\@...\\@ condition placeholders verbatim.",
        "RAW_NEWLINE" => "Remove raw line breaks; keep single-line ERB/CSV entries on one line.",
        "UNCLOSED_TERNARY" => "Ensure every \\@ ... ? ... # ... \\@ ternary block is properly paired and closed.",
        "UNCLOSED_PERCENT" => "Ensure every %...% variable/expression delimiter is closed (use \\% for a literal %).",
        "UNBALANCED_BRACE" => "Ensure every {...} expression delimiter is balanced.",
        "HTML_UNBALANCED_TAG" => "Close every opened HTML tag (except <br>, <img>, <shape>) with a matching closing tag.",
        "HTML_STRUCTURE_MISMATCH" => "Keep HTML tag structure and locked attributes (value/src/color/xpos/ypos) identical to the original.",
        "PRINTC_OVERFLOW" => "Shorten the translation so it fits within the fixed-column PRINTC display width.",
        "BUTTON_EXPANSION" => "Keep button/CSV labels concise to avoid breaking UI layout.",
        "PROSE_ANOMALY" => "Check for duplicated or hallucinated text that abnormally inflates display width.",
        "GLOSSARY_INCONSISTENCY" => "Use the glossary translation for this term to keep terminology consistent across the game.",
        _ => null
    };

    /// <summary>
    /// 格式完整性校验（用于 Commit 严格拦截与静态 Lint）：
    /// 基于 EraFormParser 检查非法换行、未闭合的 \@、% 和 { }。
    /// </summary>
    public static IReadOnlyList<LintIssue> ValidateFormat(
        string original,
        string translation,
        string? commandKind = null,
        string? textHash = null,
        string? relFile = null,
        string? funcName = null,
        int lineNo = 0)
    {
        var issues = new List<LintIssue>();
        if (string.IsNullOrEmpty(translation))
            return issues;

        // 1. 单行词条中绝不允许出现原始换行符
        if (!original.Contains('\n') && !original.Contains('\r')
            && (translation.Contains('\n') || translation.Contains('\r')))
        {
            issues.Add(new LintIssue(
                LintSeverity.Error,
                "RAW_NEWLINE",
                "Translation contains raw newline characters in a single-line ERB/CSV entry.",
                textHash, relFile, funcName, lineNo, commandKind, Hint: GetHint("RAW_NEWLINE")));
        }

        var origParsed = EraFormParser.Parse(original);
        var transParsed = EraFormParser.Parse(translation);

        // 2. 以原文为基准检查 \@...\@ 三元条件标记是否成对且数量一致
        int origTernaryCount = CountConditionals(origParsed.Segments);
        int transTernaryCount = CountConditionals(transParsed.Segments);
        if ((!origParsed.HasUnclosedTernary && transParsed.HasUnclosedTernary)
            || (origTernaryCount > 0 && transTernaryCount != origTernaryCount))
        {
            issues.Add(new LintIssue(
                LintSeverity.Error,
                "UNCLOSED_TERNARY",
                $"Ternary marker '\\@' count mismatch or unclosed (expected {origTernaryCount} blocks, got {transTernaryCount}, unclosed={transParsed.HasUnclosedTernary}).",
                textHash, relFile, funcName, lineNo, commandKind, Hint: GetHint("UNCLOSED_TERNARY")));
        }

        // 3. 以原文为基准对比 % 和 { }：只有原文自身闭合合法、而译文破坏了闭合时才拦截；
        // 若原文自身就含字面量 %（如 50%）或孤立括号，译文如实保留则放行
        if (!origParsed.HasUnclosedPercent && transParsed.HasUnclosedPercent)
        {
            issues.Add(new LintIssue(
                LintSeverity.Error,
                "UNCLOSED_PERCENT",
                "Unclosed '%' expression delimiter in FORM string.",
                textHash, relFile, funcName, lineNo, commandKind, Hint: GetHint("UNCLOSED_PERCENT")));
        }

        if (!origParsed.HasUnbalancedBrace && transParsed.HasUnbalancedBrace)
        {
            issues.Add(new LintIssue(
                LintSeverity.Error,
                "UNBALANCED_BRACE",
                "Unbalanced '{' / '}' expression delimiters in FORM string.",
                textHash, relFile, funcName, lineNo, commandKind, Hint: GetHint("UNBALANCED_BRACE")));
        }

        // 4. HTML_PRINT 子集结构与锁定属性校验
        if (!string.IsNullOrWhiteSpace(commandKind) &&
            commandKind.StartsWith("HTML_PRINT", StringComparison.OrdinalIgnoreCase))
        {
            var origHtml = EraHtmlParser.Parse(original);
            var trHtml = EraHtmlParser.Parse(translation);
            if (!origHtml.HasStructureError && trHtml.HasStructureError)
            {
                issues.Add(new LintIssue(
                    LintSeverity.Error,
                    "HTML_UNBALANCED_TAG",
                    $"HTML_PRINT contains unclosed or unmatched tags (unclosed={trHtml.HasUnclosedTag}, unmatchedClose={trHtml.HasUnmatchedCloseTag}).",
                    textHash, relFile, funcName, lineNo, commandKind, Hint: GetHint("HTML_UNBALANCED_TAG")));
            }

            var origSig = EraHtmlParser.ExtractStructureSignature(original);
            var trSig = EraHtmlParser.ExtractStructureSignature(translation);
            if (!origSig.SequenceEqual(trSig, StringComparer.OrdinalIgnoreCase))
            {
                issues.Add(new LintIssue(
                    LintSeverity.Error,
                    "HTML_STRUCTURE_MISMATCH",
                    $"HTML_PRINT structure mismatch: expected [{string.Join(" ", origSig)}], got [{string.Join(" ", trSig)}].",
                    textHash, relFile, funcName, lineNo, commandKind, Hint: GetHint("HTML_STRUCTURE_MISMATCH")));
            }
        }

        return issues;
    }

    /// <summary>
    /// 综合静态质检（格式错误 + 指令感知的显示宽度溢出检查）。
    /// </summary>
    public static IReadOnlyList<LintIssue> LintOccurrence(
        string original,
        string translation,
        string? commandKind,
        int maxPrintCWidth = DefaultMaxPrintCWidth,
        string? textHash = null,
        string? relFile = null,
        string? funcName = null,
        int lineNo = 0,
        IReadOnlyList<GlossaryHint>? glossaryHints = null,
        bool includeFormatChecks = true,
        bool includeGlossaryChecks = true)
    {
        var issues = includeFormatChecks
            ? new List<LintIssue>(ValidateFormat(
                original, translation, commandKind, textHash, relFile, funcName, lineNo))
            : new List<LintIssue>();

        if (string.IsNullOrEmpty(translation))
            return issues;

        int origW = GetStaticDisplayWidth(original, commandKind);
        int transW = GetStaticDisplayWidth(translation, commandKind);

        if (IsFixedColumnCommand(commandKind))
        {
            if (transW > maxPrintCWidth && transW > origW + 4)
            {
                issues.Add(new LintIssue(
                    LintSeverity.Warning,
                    "PRINTC_OVERFLOW",
                    $"Fixed-column '{commandKind}' static display width {transW} exceeds limit {maxPrintCWidth} (original={origW}).",
                    textHash, relFile, funcName, lineNo, commandKind, origW, transW, Hint: GetHint("PRINTC_OVERFLOW")));
            }
        }
        else if (string.Equals(commandKind, "PRINTBUTTON", StringComparison.OrdinalIgnoreCase)
                 || string.Equals(commandKind, "CSV", StringComparison.OrdinalIgnoreCase))
        {
            if (origW >= 4 && transW > origW * 2 + 8)
            {
                issues.Add(new LintIssue(
                    LintSeverity.Warning,
                    "BUTTON_EXPANSION",
                    $"'{commandKind}' label display width expanded excessively ({origW} -> {transW}).",
                    textHash, relFile, funcName, lineNo, commandKind, origW, transW, Hint: GetHint("BUTTON_EXPANSION")));
            }
        }
        else
        {
            // 普通剧情文本允许正常折行，仅拦截极端异常膨胀（如模型重复输出/幻觉）
            if (origW >= 4 && transW > origW * 3 + 40)
            {
                issues.Add(new LintIssue(
                    LintSeverity.Warning,
                    "PROSE_ANOMALY",
                    $"Translation display width ({transW}) is abnormally larger than original ({origW}).",
                    textHash, relFile, funcName, lineNo, commandKind, origW, transW, Hint: GetHint("PROSE_ANOMALY")));
            }
        }

        if (includeGlossaryChecks && glossaryHints is { Count: > 0 })
        {
            issues.AddRange(CheckGlossaryConsistency(
                original, translation, glossaryHints, commandKind, textHash, relFile, funcName, lineNo));
        }

        return issues;
    }

    public sealed class CompiledGlossaryIndex
    {
        private readonly List<GlossaryHint> _orderedHints;
        private readonly Dictionary<int, List<int>> _pairIndex;
        private readonly Dictionary<string, int> _origToIdx;

        internal CompiledGlossaryIndex(IEnumerable<GlossaryHint> hints)
        {
            _orderedHints = hints
                .Where(h => !string.IsNullOrWhiteSpace(h.Original)
                            && !string.IsNullOrWhiteSpace(h.Translation)
                            && !string.Equals(h.Original, h.Translation, StringComparison.Ordinal)
                            && IsGlossaryTermEligible(h.Original))
                .GroupBy(h => h.Original, StringComparer.Ordinal)
                .Select(g => g.First())
                .OrderByDescending(h => h.Original.Length)
                .ThenBy(h => h.Original, StringComparer.Ordinal)
                .ToList();

            _pairIndex = new Dictionary<int, List<int>>();
            _origToIdx = new Dictionary<string, int>(_orderedHints.Count, StringComparer.Ordinal);
            RebuildLookup();
        }

        public int Count => _orderedHints.Count;

        public void UpdateOrAdd(string original, string translation)
        {
            if (string.IsNullOrWhiteSpace(original) || !IsGlossaryTermEligible(original))
                return;

            if (_origToIdx.TryGetValue(original, out int existingIdx))
            {
                _orderedHints[existingIdx] = _orderedHints[existingIdx] with { Translation = translation };
                return;
            }

            if (string.IsNullOrWhiteSpace(translation) || string.Equals(original, translation, StringComparison.Ordinal))
                return;

            _orderedHints.Add(new GlossaryHint(string.Empty, original, translation));
            _orderedHints.Sort((a, b) =>
            {
                int cmp = b.Original.Length.CompareTo(a.Original.Length);
                return cmp != 0 ? cmp : string.CompareOrdinal(a.Original, b.Original);
            });
            RebuildLookup();
        }

        private void RebuildLookup()
        {
            _pairIndex.Clear();
            _origToIdx.Clear();
            for (int i = 0; i < _orderedHints.Count; i++)
            {
                string orig = _orderedHints[i].Original;
                _origToIdx[orig] = i;
                int key = MakePairKey(orig[0], orig[1]);
                if (!_pairIndex.TryGetValue(key, out var list))
                {
                    list = [];
                    _pairIndex[key] = list;
                }
                list.Add(i);
            }
        }

        internal static int MakePairKey(char c0, char c1) => (c0 << 16) | c1;

        internal IReadOnlyList<GlossaryHint> OrderedHints => _orderedHints;

        internal bool TryGetCandidates(int pairKey, out List<int> indices) =>
            _pairIndex.TryGetValue(pairKey, out indices!);
    }

    public static CompiledGlossaryIndex CompileGlossaryIndex(IEnumerable<GlossaryHint> glossaryHints) =>
        new(glossaryHints);

    /// <summary>
    /// 术语一致性提示（仅产生 Warning，不拦截提交）：
    /// 剥离动态占位符后，若原文包含术语表词条而译文中未出现对应译名，则提示统一术语。
    /// </summary>
    public static IReadOnlyList<LintIssue> CheckGlossaryConsistency(
        string original,
        string translation,
        IReadOnlyList<GlossaryHint>? glossaryHints,
        string? commandKind = null,
        string? textHash = null,
        string? relFile = null,
        string? funcName = null,
        int lineNo = 0)
    {
        if (string.IsNullOrWhiteSpace(original)
            || string.IsNullOrWhiteSpace(translation)
            || glossaryHints is null
            || glossaryHints.Count == 0)
        {
            return Array.Empty<LintIssue>();
        }

        return CheckGlossaryConsistency(
            original,
            translation,
            CompileGlossaryIndex(glossaryHints),
            commandKind,
            textHash,
            relFile,
            funcName,
            lineNo);
    }

    public static IReadOnlyList<LintIssue> CheckGlossaryConsistency(
        string original,
        string translation,
        CompiledGlossaryIndex? glossaryIndex,
        string? commandKind = null,
        string? textHash = null,
        string? relFile = null,
        string? funcName = null,
        int lineNo = 0)
    {
        if (string.IsNullOrWhiteSpace(original)
            || string.IsNullOrWhiteSpace(translation)
            || glossaryIndex is null
            || glossaryIndex.Count == 0)
        {
            return Array.Empty<LintIssue>();
        }

        string staticOrig = ExtractStaticForGlossary(original, commandKind);
        if (string.IsNullOrWhiteSpace(staticOrig) || staticOrig.Length < 2)
            return Array.Empty<LintIssue>();

        List<int>? candidateIndices = null;
        for (int i = 0; i < staticOrig.Length - 1; i++)
        {
            int key = CompiledGlossaryIndex.MakePairKey(staticOrig[i], staticOrig[i + 1]);
            if (glossaryIndex.TryGetCandidates(key, out var list))
            {
                candidateIndices ??= new List<int>(8);
                for (int j = 0; j < list.Count; j++)
                    candidateIndices.Add(list[j]);
            }
        }

        if (candidateIndices is null || candidateIndices.Count == 0)
            return Array.Empty<LintIssue>();

        if (candidateIndices.Count > 1)
            candidateIndices.Sort();

        var issues = new List<LintIssue>();
        string staticTrans = ExtractStaticForGlossary(translation, commandKind);
        string remainingOrig = staticOrig;
        var orderedHints = glossaryIndex.OrderedHints;
        int prevIdx = -1;

        for (int k = 0; k < candidateIndices.Count; k++)
        {
            int idx = candidateIndices[k];
            if (idx == prevIdx)
                continue;
            prevIdx = idx;

            var hint = orderedHints[idx];
            if (string.IsNullOrWhiteSpace(hint.Translation)
                || string.Equals(hint.Original, hint.Translation, StringComparison.Ordinal))
            {
                continue;
            }

            if (!remainingOrig.Contains(hint.Original, StringComparison.Ordinal))
                continue;

            // 长词优先消耗，避免“絶頂経験”匹配后又误报短词“経験”
            remainingOrig = remainingOrig.Replace(hint.Original, "\0", StringComparison.Ordinal);

            if (!staticTrans.Contains(hint.Translation, StringComparison.OrdinalIgnoreCase)
                && !translation.Contains(hint.Translation, StringComparison.OrdinalIgnoreCase))
            {
                issues.Add(new LintIssue(
                    LintSeverity.Warning,
                    "GLOSSARY_INCONSISTENCY",
                    $"Source contains glossary term '{hint.Original}' (expected '{hint.Translation}'), but translation does not include '{hint.Translation}'.",
                    textHash,
                    relFile,
                    funcName,
                    lineNo,
                    commandKind,
                    Hint: GetHint("GLOSSARY_INCONSISTENCY")));
            }
        }

        return issues;
    }

    private static bool IsGlossaryTermEligible(string original)
    {
        if (original.Length < 2)
            return false;

        // 纯假名短词（如 アナ、キス、あなた）在日文句子中极易作为普通词子串误报，至少需要 4 个字符；
        // 含汉字或其它非假名字符的 2+ 字词条仍正常参与术语一致性检查。
        bool allKana = original.All(c =>
            (c >= '぀' && c <= 'ゟ') ||
            (c >= '゠' && c <= 'ヿ') ||
            c == 'ー');
        return !allKana || original.Length >= 4;
    }

    private static string ExtractStaticForGlossary(string text, string? commandKind)
    {
        string target = !string.IsNullOrWhiteSpace(commandKind)
                        && commandKind.StartsWith("HTML_PRINT", StringComparison.OrdinalIgnoreCase)
            ? EraHtmlParser.ExtractPlainText(text)
            : text;
        string stripped = EraFormParser.ExtractStaticText(target);
        if (string.IsNullOrWhiteSpace(commandKind)
            || IsFormLikeCommand(commandKind)
            || commandKind.StartsWith("HTML_PRINT", StringComparison.OrdinalIgnoreCase))
        {
            stripped = EraFormParser.UnescapeStaticText(stripped);
        }
        return stripped;
    }

    private static int CountConditionals(IReadOnlyList<FormSegment> segments)
    {
        int count = 0;
        foreach (var seg in segments)
        {
            if (seg.Kind == FormSegmentKind.Conditional)
            {
                count++;
                if (seg.ThenSegments != null) count += CountConditionals(seg.ThenSegments);
                if (seg.ElseSegments != null) count += CountConditionals(seg.ElseSegments);
            }
        }
        return count;
    }
}
