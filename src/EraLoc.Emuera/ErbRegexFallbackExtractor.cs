using System.Text.RegularExpressions;
using EraLoc.Core.Models;
using EraLoc.Core.Text;

namespace EraLoc.Emuera;

/// <summary>
/// ERB 正则兜底提取器（当 Emuera AST 解析不可用时启用）以及 ERH 头文件常量提取器。
/// </summary>
internal static partial class ErbRegexFallbackExtractor
{
    [GeneratedRegex(@"^@([A-Za-z0-9_\u3000-\u9fff\uff00-\uffef]+)")]
    private static partial Regex FuncDefRegex();

    [GeneratedRegex(@"^\s*#DEFINE\s+([^\s;]+)\s+""((?:[^""\\]|\\.)*)""\s*(?:;.*)?$", RegexOptions.IgnoreCase)]
    private static partial Regex ErhDefineStringRegex();

    [GeneratedRegex(@"^\s*#DIMS\s+(?:(?:CONST|SAVEDATA|CHARADATA|GLOBAL|DYNAMIC|REF)\s+)*([^\s,=;]+)", RegexOptions.IgnoreCase)]
    private static partial Regex ErhDimsHeaderRegex();

    [GeneratedRegex(@"^(?:CALL|CALLFORM|JUMP|JUMPFORM|TRYCALL|TRYCALLFORM|TRYCCALL|TRYCCALLFORM|TRYJUMP|TRYJUMPFORM|CALLEVENT|CALLF|CALLFORMF)\s+([A-Za-z0-9_\u3000-\u9fff\uff00-\uffef]+)", RegexOptions.IgnoreCase)]
    private static partial Regex CallTargetRegex();

    [GeneratedRegex(@"^(PRINT(?:FORM|FORMW|FORML|FORMLC|PLAINFORM|PLAIN|SINGLEFORM|SINGLE|BUTTONLC|BUTTONC|BUTTON|W|L|C|S|V|D|K|DATA|DATAL)?|HTML_PRINT|DRAWLINEFORM|REUSELASTLINE|DATAFORM|DATA)\b(.*)$", RegexOptions.IgnoreCase)]
    private static partial Regex PrintCmdRegex();

    public static void ExtractErbWithRegexFallback(
        string gameDirectory,
        string erbRoot,
        List<ExtractedFunction> outFuncs,
        List<ExtractedItem> outItems)
    {
        var funcDefs = new Dictionary<string, (string RelFile, List<(int LineNo, string Line)> Lines)>(StringComparer.OrdinalIgnoreCase);
        var callEdges = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);

        foreach (string file in Directory.EnumerateFiles(erbRoot, "*.erb", new EnumerationOptions { RecurseSubdirectories = true, MatchCasing = MatchCasing.CaseInsensitive }))
        {
            string rel = Path.GetRelativePath(gameDirectory, file).Replace('\\', '/');
            string curFunc = $"__TOPLEVEL__:{rel}";
            funcDefs[curFunc] = (rel, new List<(int, string)>());
            callEdges.TryAdd(curFunc, new HashSet<string>(StringComparer.OrdinalIgnoreCase));

            string[] lines = EraTextUtils.ReadGameLines(file);
            for (int i = 0; i < lines.Length; i++)
            {
                string raw = lines[i];
                string s = raw.Trim();
                if (s.StartsWith(';'))
                {
                    funcDefs[curFunc].Lines.Add((i + 1, raw));
                    continue;
                }

                var fm = FuncDefRegex().Match(s);
                if (fm.Success)
                {
                    curFunc = fm.Groups[1].Value;
                    funcDefs[curFunc] = (rel, new List<(int, string)> { (i + 1, raw) });
                    callEdges.TryAdd(curFunc, new HashSet<string>(StringComparer.OrdinalIgnoreCase));
                    continue;
                }

                funcDefs[curFunc].Lines.Add((i + 1, raw));
                var cm = CallTargetRegex().Match(s);
                if (cm.Success)
                    callEdges[curFunc].Add(cm.Groups[1].Value);
            }
        }

        var logicKeyStrings = StringSafetyGraphAnalyzer.CollectLogicKeyStrings(
            funcDefs.Values.Select(v => v.Lines.Select(x => x.Line).ToArray()));
        var reachable = CallGraphAnalyzer.ComputeReachableFunctions(funcDefs.Keys, callEdges);
        var skeletonDepths = CallGraphAnalyzer.ComputeSkeletonDepths(funcDefs.Keys, callEdges);

        foreach (var (fn, (rel, flines)) in funcDefs)
        {
            bool isReach = reachable.Contains(fn);
            int? depth = skeletonDepths.TryGetValue(fn, out int d) ? d : null;
            TranslationTier ftier = EraTextUtils.ClassifyTier(rel, isReach, depth);
            outFuncs.Add(new ExtractedFunction(fn, rel, isReach, ftier, flines.Count));

            bool splitLarge = flines.Count > 300;
            var branchStack = new Stack<string>();
            string? currentBlock = null;
            string? pendingSif = null;

            foreach (var (lineNo, raw) in flines)
            {
                string s = raw.Trim();
                if (string.IsNullOrEmpty(s) || s.StartsWith(';')) continue;

                if (s.StartsWith("SIF ", StringComparison.OrdinalIgnoreCase))
                {
                    pendingSif = s;
                    continue;
                }

                if (UpdateBranchStack(s, branchStack, splitLarge, ref currentBlock))
                {
                    pendingSif = null;
                    continue;
                }

                var pm = PrintCmdRegex().Match(s);
                if (!pm.Success)
                {
                    pendingSif = null;
                    continue;
                }

                string cmd = pm.Groups[1].Value.ToUpperInvariant();
                string payload;
                int spanStart;
                int spanEnd;
                if (cmd.StartsWith("PRINTBUTTON", StringComparison.Ordinal) || cmd is "HTML_PRINT" or "HTML_PRINT_ISLAND")
                {
                    var arg = EraLineSpanScanner.ExtractFirstArgument(raw, cmd);
                    if (arg is { IsQuoted: true })
                    {
                        payload = arg.Content;
                        spanStart = arg.ContentSpan.Start;
                        spanEnd = arg.ContentSpan.End;
                    }
                    else
                    {
                        payload = string.Empty;
                        spanStart = 0;
                        spanEnd = 0;
                    }
                }
                else
                {
                    (payload, spanStart, spanEnd) = EraLineSpanScanner.ExtractPayloadAfterKeyword(raw, cmd);
                }

                var branchItems = pendingSif != null
                    ? branchStack.Reverse().Append(pendingSif)
                    : branchStack.Reverse();
                var branchPath = EraTextUtils.BuildCollapsedBranchPath(branchItems);
                pendingSif = null;

                AstExtractor.AddErbItemIfTranslatable(
                    outItems,
                    payload,
                    ftier,
                    rel,
                    fn,
                    lineNo,
                    spanStart,
                    spanEnd,
                    cmd,
                    branchPath,
                    splitLarge ? currentBlock : null,
                    logicKeyStrings);
            }
        }
    }

    public static void ExtractErhHeaderConstants(
        string gameDirectory,
        string erbRoot,
        List<ExtractedItem> outItems)
    {
        var erbFiles = Directory.EnumerateFiles(erbRoot, "*.erb", new EnumerationOptions { RecurseSubdirectories = true, MatchCasing = MatchCasing.CaseInsensitive });
        var logicKeyStrings = StringSafetyGraphAnalyzer.CollectLogicKeyStrings(erbFiles.Select(EraTextUtils.ReadGameLines));

        foreach (string file in Directory.EnumerateFiles(erbRoot, "*.erh", new EnumerationOptions { RecurseSubdirectories = true, MatchCasing = MatchCasing.CaseInsensitive }))
        {
            string rel = Path.GetRelativePath(gameDirectory, file).Replace('\\', '/');
            string[] lines = EraTextUtils.ReadGameLines(file);
            for (int i = 0; i < lines.Length; i++)
            {
                string raw = lines[i];
                var defMatch = ErhDefineStringRegex().Match(raw);
                if (defMatch.Success)
                {
                    Group valGroup = defMatch.Groups[2];
                    AstExtractor.AddErbItemIfTranslatable(
                        outItems,
                        valGroup.Value,
                        TranslationTier.L1_CoreSkeleton,
                        rel,
                        "__ERH__",
                        i + 1,
                        valGroup.Index,
                        valGroup.Index + valGroup.Length,
                        "ERH_DEFINE",
                        Array.Empty<string>(),
                        null,
                        logicKeyStrings);
                    continue;
                }

                var dimsMatch = ErhDimsHeaderRegex().Match(raw);
                if (!dimsMatch.Success)
                    continue;

                int eqIdx = FindCharOutsideQuotes(raw, '=');
                if (eqIdx < 0)
                    continue;

                foreach (var (val, spanStart, spanEnd) in ScanQuotedLiteralsAfter(raw, eqIdx + 1))
                {
                    AstExtractor.AddErbItemIfTranslatable(
                        outItems,
                        val,
                        TranslationTier.L1_CoreSkeleton,
                        rel,
                        "__ERH__",
                        i + 1,
                        spanStart,
                        spanEnd,
                        "ERH_DIMS",
                        Array.Empty<string>(),
                        null,
                        logicKeyStrings);
                }
            }
        }
    }

    private static bool UpdateBranchStack(string s, Stack<string> stack, bool trackTopBlock, ref string? currentBlock)
    {
        if (s.StartsWith("IF ", StringComparison.OrdinalIgnoreCase))
        {
            stack.Push(s);
            if (trackTopBlock && stack.Count == 1) currentBlock = s;
            return true;
        }
        if (s.StartsWith("ELSEIF ", StringComparison.OrdinalIgnoreCase) || s.Equals("ELSE", StringComparison.OrdinalIgnoreCase))
        {
            if (stack.Count > 0) stack.Pop();
            stack.Push(s);
            if (trackTopBlock && stack.Count == 1) currentBlock = s;
            return true;
        }
        if (s.Equals("ENDIF", StringComparison.OrdinalIgnoreCase))
        {
            if (stack.Count > 0) stack.Pop();
            if (trackTopBlock && stack.Count == 0) currentBlock = null;
            return true;
        }
        if (s.StartsWith("SELECTCASE ", StringComparison.OrdinalIgnoreCase))
        {
            stack.Push(s);
            return true;
        }
        if (s.StartsWith("CASE ", StringComparison.OrdinalIgnoreCase) || s.Equals("CASEELSE", StringComparison.OrdinalIgnoreCase))
        {
            if (stack.Count > 0 && (stack.Peek().StartsWith("CASE ", StringComparison.OrdinalIgnoreCase) || stack.Peek().Equals("CASEELSE", StringComparison.OrdinalIgnoreCase)))
                stack.Pop();
            stack.Push(s);
            if (trackTopBlock) currentBlock = s;
            return true;
        }
        if (s.Equals("ENDSELECT", StringComparison.OrdinalIgnoreCase))
        {
            while (stack.Count > 0)
            {
                string top = stack.Pop();
                if (top.StartsWith("SELECTCASE ", StringComparison.OrdinalIgnoreCase)) break;
            }
            if (trackTopBlock && stack.Count == 0) currentBlock = null;
            return true;
        }
        return false;
    }

    private static int FindCharOutsideQuotes(string line, char target)
    {
        bool inQuotes = false;
        for (int i = 0; i < line.Length; i++)
        {
            char c = line[i];
            if (c == '\\' && inQuotes && i + 1 < line.Length)
            {
                i++;
                continue;
            }
            if (c == '"')
            {
                inQuotes = !inQuotes;
                continue;
            }
            if (!inQuotes && c == ';')
                return -1;
            if (!inQuotes && c == target)
                return i;
        }
        return -1;
    }

    private static List<(string Value, int SpanStart, int SpanEnd)> ScanQuotedLiteralsAfter(string line, int startIdx)
    {
        var results = new List<(string, int, int)>();
        bool inQuotes = false;
        int contentStart = -1;

        for (int i = startIdx; i < line.Length; i++)
        {
            char c = line[i];
            if (c == '\\' && inQuotes && i + 1 < line.Length)
            {
                i++;
                continue;
            }
            if (c == '"')
            {
                if (!inQuotes)
                {
                    inQuotes = true;
                    contentStart = i + 1;
                }
                else
                {
                    inQuotes = false;
                    if (contentStart >= 0 && i >= contentStart)
                    {
                        results.Add((line[contentStart..i], contentStart, i));
                    }
                    contentStart = -1;
                }
                continue;
            }
            if (!inQuotes && c == ';')
                break;
        }
        return results;
    }
}
