using System.Text;
using System.Text.RegularExpressions;
using EraLoc.Core.Models;
using EraLoc.Core.Text;

namespace EraLoc.Emuera;

internal sealed record SymbolLinkageStats(
    IReadOnlyCollection<string> PatchedFilePaths,
    int LoweredCharaRows,
    int LoweredErbSubscripts,
    int LoweredGetnumCalls,
    int SyncedLogicComparisons
);

/// <summary>
/// Phase B AST 驱动确定性符号联动重写器（零 .als 模式）：
/// 借助 GameSymbolRegistry 与 SymbolLinkagePlanner 提供的映射与行级计划，
/// 执行 ERB/ERH 下标数字下沉、GETNUM 折叠、*NAME/CSTR/CHARANAME 逻辑同步与 Chara/*.csv 下标降级。
/// </summary>
internal static class SymbolLinkageRewriter
{
    public static SymbolLinkageStats Apply(string srcGameDir, string outDir, List<string> warnings, Action<string>? progress = null, IReadOnlyList<SymbolLinkageSite>? persistedSites = null, IReadOnlyDictionary<string, string>? preloadedOutTexts = null)
    {
        string srcCsv = EraTextUtils.ResolveSubDir(srcGameDir, "CSV");
        string outCsv = EraTextUtils.ResolveSubDir(outDir, "CSV");
        string srcErb = EraTextUtils.ResolveSubDir(srcGameDir, "ERB");
        string outErb = EraTextUtils.ResolveSubDir(outDir, "ERB");

        var registry = GameSymbolRegistry.Load(srcCsv, outCsv, srcErb, outErb, warnings);

        var utf8Bom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: true);
        var patchedSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        int loweredChara = 0;
        int loweredSubscripts = 0;
        int loweredGetnum = 0;
        int syncedComparisons = 0;

        if (Directory.Exists(outCsv))
        {
            loweredChara = LowerCharaFiles(outCsv, registry.VarToIndex, utf8Bom, patchedSet, preloadedOutTexts);
        }

        if (Directory.Exists(outErb) && (registry.AllVars.Count > 0 || registry.TableToOrigToTrans.Count > 0))
        {
            bool astInspected;
            Dictionary<(string RelFile, int LineNo), LineRewritePlan> linePlans;
            bool targetedOnly = false;
            if (persistedSites != null)
            {
                progress?.Invoke($"[apply] 3/3 Using {persistedSites.Count} persisted symbol linkage sites (zero re-parse)...");
                astInspected = true;
                targetedOnly = true;
                linePlans = new Dictionary<(string RelFile, int LineNo), LineRewritePlan>();
                SymbolLinkagePlanner.BuildPlansFromSites(persistedSites, registry.TableToOrigToTrans, linePlans, warnings);
            }
            else
            {
                astInspected = false;
                linePlans = new Dictionary<(string RelFile, int LineNo), LineRewritePlan>();
            }

            (loweredSubscripts, loweredGetnum, syncedComparisons) = RewriteErbAndErhFiles(
                outErb, registry.AllVars, registry.ErdToIndex.Keys, astInspected, linePlans, utf8Bom, patchedSet, progress, targetedOnly, preloadedOutTexts);
        }

        return new SymbolLinkageStats(
            PatchedFilePaths: patchedSet,
            LoweredCharaRows: loweredChara,
            LoweredErbSubscripts: loweredSubscripts,
            LoweredGetnumCalls: loweredGetnum,
            SyncedLogicComparisons: syncedComparisons);
    }

    private static (int Subscripts, int Getnums, int Comparisons) RewriteErbAndErhFiles(
        string outErb,
        Dictionary<string, Dictionary<string, int>> allVars,
        IEnumerable<string> erdVarNames,
        bool astInspected,
        Dictionary<(string RelFile, int LineNo), LineRewritePlan> linePlans,
        Encoding utf8Bom,
        HashSet<string> patchedSet,
        Action<string>? progress = null,
        bool targetedOnly = false,
        IReadOnlyDictionary<string, string>? preloadedOutTexts = null)
    {
        int totalSubscripts = 0;
        int totalGetnums = 0;
        int totalComparisons = 0;

        var varNamesSorted = allVars.Keys.OrderByDescending(k => k.Length).ToArray();
        string varAlternation = string.Join('|', varNamesSorted.Select(Regex.Escape));

        Regex? getnumLitRegex = varNamesSorted.Length > 0
            ? new Regex($@"\bGETNUM\s*\(\s*({varAlternation})\s*,\s*""([^""\r\n]+)""\s*\)", RegexOptions.IgnoreCase | RegexOptions.Compiled)
            : null;
        var erdVarSet = new HashSet<string>(erdVarNames, StringComparer.OrdinalIgnoreCase);
        Regex? colonRegex = varNamesSorted.Length > 0
            ? new Regex($@"(?<![A-Za-z0-9_\u3040-\u30ff\u4e00-\u9fff])({varAlternation})\s*:(\s*(?:(?:[A-Za-z0-9_\u3040-\u30ff\u4e00-\u9fff]*\((?:[^()\r\n]+|(?<o>\()|(?<-o>\)))+(?(o)(?!))\)|[^:\s(),+\-*/=<>!&|""'@%{{}}]+?)\s*:\s*)?)([^\s:(),+\-*/=<>!&|""'\[\]{{}}%\\]+)", RegexOptions.IgnoreCase | RegexOptions.Compiled)
            : null;

        var linesByFile = targetedOnly
            ? linePlans.Keys
                .GroupBy(k => k.RelFile, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.Select(k => k.LineNo).OrderBy(n => n).ToArray(), StringComparer.OrdinalIgnoreCase)
            : null;
        var files = targetedOnly
            ? linesByFile!.Keys
                .Select(rel => EraTextUtils.ResolveCaseInsensitivePath(outErb, rel))
                .Where(p => !string.IsNullOrEmpty(p) && File.Exists(p))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList()
            : EnumerateErbAndErh(outErb).ToList();
        int totalFiles = files.Count;
        int processedFiles = 0;
        var patchedLock = new object();
        var progressLock = new object();

        progress?.Invoke($"[apply] 3/3 Rewriting symbol linkage across {totalFiles} ERB/ERH files...");

        Parallel.ForEach(files, file =>
        {
            bool isErh = file.EndsWith(".erh", StringComparison.OrdinalIgnoreCase);
            string rel = Path.GetRelativePath(outErb, file).Replace('\\', '/').ToLowerInvariant();
            string rawText = preloadedOutTexts != null && preloadedOutTexts.TryGetValue(Path.GetFullPath(file), out string? cachedText)
                ? cachedText
                : EraTextUtils.ReadGameText(file);
            string lineEnding = rawText.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
            string[] lines = rawText.Replace("\r\n", "\n").Split('\n');
            bool modified = false;
            int fileSubscripts = 0;
            int fileGetnums = 0;
            int fileComparisons = 0;

            int[]? targetIndices = (targetedOnly && linesByFile != null && linesByFile.TryGetValue(rel, out var hitLines))
                ? hitLines
                : null;
            int loopCount = targetIndices?.Length ?? lines.Length;
            for (int idxPos = 0; idxPos < loopCount; idxPos++)
            {
                int i = targetIndices != null ? targetIndices[idxPos] - 1 : idxPos;
                if (i < 0 || i >= lines.Length)
                    continue;
                string origLine = lines[i];
                string trimmed = origLine.Trim();
                if (string.IsNullOrEmpty(trimmed) || trimmed.StartsWith(';'))
                    continue;

                int lineNo = i + 1;
                linePlans.TryGetValue((rel, lineNo), out var plan);
                string updated = origLine;

                // 1) 折叠字面量 GETNUM(VAR, "lit") -> 数字编号（前置字符串门卫跳过 98%+ 无关行）
                if (getnumLitRegex is not null && updated.Contains("GETNUM", StringComparison.OrdinalIgnoreCase))
                {
                    updated = RewriteCodeSegments(updated, codeSeg =>
                    {
                        return getnumLitRegex.Replace(codeSeg, m =>
                        {
                            string vn = m.Groups[1].Value;
                            string key = m.Groups[2].Value;
                            if (allVars.TryGetValue(vn, out var dict) && dict.TryGetValue(key, out int idx))
                            {
                                fileGetnums++;
                                return idx.ToString();
                            }
                            return m.Value;
                        });
                    }, includeInterpolations: true, transformQuotedExpressionsToo: true);
                }

                // 2) 将 VAR:key / VAR:target:key 转为数字编号（前置 ':' 门卫 + 零逐行 HashSet 分配）
                bool canLowerSubscripts = colonRegex is not null &&
                    updated.Contains(':') &&
                    (!astInspected || isErh || (plan is { SubscriptVars.Count: > 0 }) || erdVarSet.Count > 0);
                if (canLowerSubscripts)
                {
                    string ReplaceColons(string seg)
                    {
                        return colonRegex!.Replace(seg, m =>
                        {
                            string vn = m.Groups[1].Value;
                            string mid = m.Groups[2].Value;
                            string key = m.Groups[3].Value;
                            string newMid = string.IsNullOrEmpty(mid) ? mid : ReplaceColons(mid);

                            bool varAllowed = !astInspected || isErh ||
                                (plan?.SubscriptVars.Contains("*") ?? false) ||
                                (plan?.SubscriptVars.Contains(vn) ?? false) ||
                                erdVarSet.Contains(vn);

                            if (varAllowed &&
                                !int.TryParse(key, out _) &&
                                allVars.TryGetValue(vn, out var dict) &&
                                dict.TryGetValue(key, out int idx))
                            {
                                fileSubscripts++;
                                return $"{vn}:{newMid}{idx}";
                            }
                            return newMid == mid ? m.Value : $"{vn}:{newMid}{key}";
                        });
                    }

                    updated = RewriteCodeSegments(updated, ReplaceColons, includeInterpolations: true);
                }

                // 3) 仅按 AST 授权的 (TableKey, Original -> Translation) 同步逻辑比对与赋值字面量
                if (plan is { SyncReplacements.Count: > 0 })
                {
                    updated = ApplyAstScopedSyncs(updated, plan.SyncReplacements, ref fileComparisons);
                }

                if (!string.Equals(updated, origLine, StringComparison.Ordinal))
                {
                    lines[i] = updated;
                    modified = true;
                }
            }

            if (modified)
            {
                File.WriteAllText(file, string.Join(lineEnding, lines), utf8Bom);
                lock (patchedLock)
                {
                    patchedSet.Add(Path.GetFullPath(file));
                }
            }

            if (fileSubscripts != 0) Interlocked.Add(ref totalSubscripts, fileSubscripts);
            if (fileGetnums != 0) Interlocked.Add(ref totalGetnums, fileGetnums);
            if (fileComparisons != 0) Interlocked.Add(ref totalComparisons, fileComparisons);

            int done = Interlocked.Increment(ref processedFiles);
            if (progress != null && (done % 250 == 0 || done == totalFiles))
            {
                lock (progressLock)
                {
                    progress($"[apply] 3/3 Symbol linkage: {done}/{totalFiles} files...");
                }
            }
        });

        return (totalSubscripts, totalGetnums, totalComparisons);
    }

    private static string ApplyAstScopedSyncs(
        string line,
        List<(string TableKey, string Original, string Translation, bool AllowUnquotedAssign)> syncs,
        ref int syncedCount)
    {
        int localSynced = syncedCount;
        string result = line;

        foreach (var (_, orig, trans, allowUnquoted) in syncs)
        {
            string quotedOrig = $"\"{orig}\"";
            string quotedTrans = $"\"{trans}\"";
            bool replaced = false;

            string next = RewriteCodeSegments(result, codeSeg =>
            {
                if (!codeSeg.Contains(quotedOrig, StringComparison.Ordinal))
                    return codeSeg;
                replaced = true;
                localSynced++;
                return codeSeg.Replace(quotedOrig, quotedTrans, StringComparison.Ordinal);
            }, includeInterpolations: true, transformQuotedExpressionsToo: true);

            if (replaced)
            {
                result = next;
                continue;
            }

            if (allowUnquoted)
            {
                var (code, comment) = EraLineSpanScanner.SplitCodeAndComment(result);
                int eqIdx = code.IndexOf('=');
                if (eqIdx > 0)
                {
                    string lhs = code[..(eqIdx + 1)];
                    string rhsRaw = code[(eqIdx + 1)..];
                    if (string.Equals(rhsRaw.Trim(), orig, StringComparison.Ordinal))
                    {
                        int leadingWs = rhsRaw.Length - rhsRaw.TrimStart().Length;
                        string ws = rhsRaw[..leadingWs];
                        int trailingWs = rhsRaw.Length - rhsRaw.TrimEnd().Length;
                        string tailWs = trailingWs > 0 ? rhsRaw[^trailingWs..] : string.Empty;
                        localSynced++;
                        result = lhs + ws + trans + tailWs + comment;
                    }
                }
            }
        }

        syncedCount = localSynced;
        return result;
    }

    private static int LowerCharaFiles(
        string outCsv,
        Dictionary<string, Dictionary<string, int>> varToIndex,
        Encoding utf8Bom,
        HashSet<string> patchedSet,
        IReadOnlyDictionary<string, string>? preloadedOutTexts = null)
    {
        int lowered = 0;
        foreach (string file in Directory.EnumerateFiles(outCsv, "*.csv", SearchOption.AllDirectories).Where(EraTextUtils.IsCharaCsvPath))
        {
            string rawText = preloadedOutTexts != null && preloadedOutTexts.TryGetValue(Path.GetFullPath(file), out string? cachedText)
                ? cachedText
                : EraTextUtils.ReadGameText(file);
            string lineEnding = rawText.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
            string[] lines = rawText.Replace("\r\n", "\n").Split('\n');
            bool modified = false;

            for (int i = 0; i < lines.Length; i++)
            {
                string raw = lines[i];
                int semi = raw.IndexOf(';');
                string codePart = semi >= 0 ? raw[..semi] : raw;
                string commentPart = semi >= 0 ? raw[semi..] : string.Empty;

                string[] cols = codePart.Split(',');
                if (cols.Length < 2)
                    continue;

                string prefix = cols[0].Trim();
                if (!EraCsvSchema.CharaPrefixToVar.TryGetValue(prefix, out string? varName))
                    continue;
                if (!varToIndex.TryGetValue(varName, out var dict))
                    continue;

                string key = cols[1].Trim();
                if (string.IsNullOrEmpty(key) || int.TryParse(key, out _))
                    continue;

                if (dict.TryGetValue(key, out int idx))
                {
                    cols[1] = idx.ToString();
                    lines[i] = string.Join(',', cols) + commentPart;
                    lowered++;
                    modified = true;
                }
            }

            if (modified)
            {
                File.WriteAllText(file, string.Join(lineEnding, lines), utf8Bom);
                patchedSet.Add(Path.GetFullPath(file));
            }
        }
        return lowered;
    }

    private static string RewriteCodeSegments(
        string line,
        Func<string, string> transform,
        bool includeInterpolations,
        bool transformQuotedExpressionsToo = false)
    {
        string trimmed = line.TrimStart();
        bool isPrintLine = IsPrintCommandLine(trimmed);
        if (!isPrintLine)
        {
            var (code, comment) = EraLineSpanScanner.SplitCodeAndComment(line);

            if (transformQuotedExpressionsToo)
                return transform(code) + comment;

            var masked = new StringBuilder(code.Length);
            var quoteTokens = new List<string>();
            int pos = 0;
            bool inQuotes = false;
            bool isInterpolatedQuote = false;
            for (int i = 0; i < code.Length; i++)
            {
                char ch = code[i];
                if (ch == '\\' && i + 1 < code.Length)
                {
                    i++;
                    continue;
                }
                if (ch == '"')
                {
                    if (!inQuotes)
                    {
                        if (i > pos)
                            masked.Append(code[pos..i]);
                        pos = i;
                        inQuotes = true;
                        isInterpolatedQuote = i > 0 && code[i - 1] == '@';
                    }
                    else
                    {
                        string quoted = code[pos..(i + 1)];
                        string processedQuote = includeInterpolations && isInterpolatedQuote
                            ? TransformInterpolations(quoted, transform)
                            : quoted;
                        int tokenId = quoteTokens.Count;
                        quoteTokens.Add(processedQuote);
                        masked.Append('\uE000').Append(tokenId).Append('\uE001');
                        pos = i + 1;
                        inQuotes = false;
                        isInterpolatedQuote = false;
                    }
                }
            }
            if (pos < code.Length)
            {
                if (inQuotes)
                {
                    int tokenId = quoteTokens.Count;
                    quoteTokens.Add(code[pos..]);
                    masked.Append('\uE000').Append(tokenId).Append('\uE001');
                }
                else
                {
                    masked.Append(code[pos..]);
                }
            }

            string transformed = transform(masked.ToString());
            if (quoteTokens.Count > 0)
            {
                for (int t = 0; t < quoteTokens.Count; t++)
                {
                    transformed = transformed.Replace($"\uE000{t}\uE001", quoteTokens[t], StringComparison.Ordinal);
                }
            }
            return transformed + comment;
        }

        if (!includeInterpolations)
            return line;

        return TransformInterpolations(line, transform);
    }

    private static string TransformInterpolations(string line, Func<string, string> transform)
    {
        var printSb = new StringBuilder(line.Length);
        int idx = 0;
        while (idx < line.Length)
        {
            char c = line[idx];
            if (c == '\\' && idx + 1 < line.Length)
            {
                char next = line[idx + 1];
                if (next == '@')
                {
                    int end = line.IndexOf("\\@", idx + 2, StringComparison.Ordinal);
                    if (end > idx)
                    {
                        string inner = line[(idx + 2)..end];
                        int qMark = inner.IndexOf('?');
                        if (qMark >= 0)
                        {
                            string cond = transform(inner[..qMark]);
                            string branches = TransformInterpolations(inner[qMark..], transform);
                            printSb.Append("\\@").Append(cond).Append(branches).Append("\\@");
                        }
                        else
                        {
                            printSb.Append("\\@").Append(transform(inner)).Append("\\@");
                        }
                        idx = end + 2;
                        continue;
                    }
                }
                else
                {
                    // 跳过转义字符（\%、\{、\\ 等），防止误将转义后的 % / { 配对为插值边界
                    printSb.Append(c).Append(next);
                    idx += 2;
                    continue;
                }
            }
            else if (c == '%')
            {
                int end = FindUnescapedChar(line, '%', idx + 1);
                if (end > idx)
                {
                    printSb.Append('%').Append(transform(line[(idx + 1)..end])).Append('%');
                    idx = end + 1;
                    continue;
                }
            }
            else if (c == '{')
            {
                int end = FindUnescapedChar(line, '}', idx + 1);
                if (end > idx)
                {
                    printSb.Append('{').Append(transform(line[(idx + 1)..end])).Append('}');
                    idx = end + 1;
                    continue;
                }
            }

            printSb.Append(c);
            idx++;
        }
        return printSb.ToString();
    }

    private static int FindUnescapedChar(string s, char target, int startIndex)
    {
        for (int i = startIndex; i < s.Length; i++)
        {
            if (s[i] == '\\' && i + 1 < s.Length)
            {
                i++;
                continue;
            }
            if (s[i] == target)
                return i;
        }
        return -1;
    }

    private static bool IsPrintCommandLine(string trimmed)
    {
        if (trimmed.StartsWith("PRINT", StringComparison.OrdinalIgnoreCase) &&
            !trimmed.StartsWith("PRINTBUTTON", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }
        return trimmed.StartsWith("DATAFORM", StringComparison.OrdinalIgnoreCase) ||
               trimmed.StartsWith("DEBUGPRINT", StringComparison.OrdinalIgnoreCase);
    }

    private static IEnumerable<string> EnumerateErbAndErh(string erbDir)
    {
        var opts = new EnumerationOptions { RecurseSubdirectories = true, MatchCasing = MatchCasing.CaseInsensitive };
        foreach (string f in Directory.EnumerateFiles(erbDir, "*.erb", opts))
            yield return f;
        foreach (string f in Directory.EnumerateFiles(erbDir, "*.erh", opts))
            yield return f;
    }
}
