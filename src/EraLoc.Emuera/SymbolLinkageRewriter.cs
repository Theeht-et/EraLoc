using System.Text;
using System.Text.RegularExpressions;
using EraLoc.Core.Text;

namespace EraLoc.Emuera;

internal sealed record SymbolLinkageStats(
    int PatchedFiles,
    int LoweredCharaRows,
    int LoweredErbSubscripts,
    int LoweredGetnumCalls,
    int SyncedLogicComparisons
);

/// <summary>
/// Phase B 确定性符号联动器（零 .als 模式）：
/// 1. 对比原版与译后 CSV / ERD / Chara，构建「原名 ↔ 编号 ↔ 译名」总表；
/// 2. 将 Chara/*.csv 属性列、ERB 冒号下标（含 PRINTFORM 内插值）及字面量 GETNUM 折叠为数字编号；
/// 3. 将 ERB 中的 *NAME / CSTR / NAME / CALLNAME 逻辑比对与赋值字面量同步替换为译文；
/// 4. 对动态 GETNUM、STRFIND/SUBSTRING 及 CSV 重复键发出结构化告警。
/// </summary>
internal static partial class SymbolLinkageRewriter
{
    private static readonly Dictionary<string, string[]> CsvToVarNames = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Abl"] = ["ABL"],
        ["Exp"] = ["EXP"],
        ["Talent"] = ["TALENT"],
        ["Palam"] = ["PALAM", "UP", "DOWN", "JUEL", "GOTJUEL", "CUP", "CDOWN"],
        ["Train"] = ["TRAINNAME"],
        ["Mark"] = ["MARK"],
        ["Item"] = ["ITEM", "ITEMSALES", "ITEMPRICE"],
        ["Base"] = ["BASE", "MAXBASE", "DOWNBASE", "LOSEBASE"],
        ["Source"] = ["SOURCE"],
        ["Ex"] = ["EX", "NOWEX"],
        ["Equip"] = ["EQUIP"],
        ["Tequip"] = ["TEQUIP"],
        ["Flag"] = ["FLAG"],
        ["Tflag"] = ["TFLAG"],
        ["Cflag"] = ["CFLAG"],
        ["Tcvar"] = ["TCVAR"],
        ["Cstr"] = ["CSTR"],
        ["Stain"] = ["STAIN"],
        ["Cdflag1"] = ["CDFLAG1"],
        ["Cdflag2"] = ["CDFLAG2"]
    };

    private static readonly Dictionary<string, string> CharaPrefixToVar = new(StringComparer.Ordinal)
    {
        ["基礎"] = "BASE",
        ["BASE"] = "BASE",
        ["能力"] = "ABL",
        ["ABL"] = "ABL",
        ["素質"] = "TALENT",
        ["TALENT"] = "TALENT",
        ["経験"] = "EXP",
        ["EXP"] = "EXP",
        ["珠"] = "JUEL",
        ["JUEL"] = "JUEL",
        ["装着物"] = "EQUIP",
        ["EQUIP"] = "EQUIP",
        ["刻印"] = "MARK",
        ["MARK"] = "MARK",
        ["フラグ"] = "CFLAG",
        ["CFLAG"] = "CFLAG",
        ["CSTR"] = "CSTR"
    };

    private const string NameVarAlternation =
        "ABLNAME|TALENTNAME|ITEMNAME|EXPNAME|TRAINNAME|BASENAME|PALAMNAME|MARKNAME|EXNAME|SOURCENAME|EQUIPNAME|TEQUIPNAME|FLAGNAME|TFLAGNAME|CFLAGNAME|TCVARNAME|CSTRNAME|STAINNAME";

    [GeneratedRegex(@"""([^""\r\n]*)""", RegexOptions.Compiled)]
    private static partial Regex QuotedLiteralRegex();

    [GeneratedRegex($@"(?:==|!=|\b(?:GROUPMATCH|FINDELEMENT|STRFIND|STRFINDU|STRCOUNT|MATCH)\b).*?(?:\b(?:{NameVarAlternation}|NAME|CALLNAME|NICKNAME|MASTERNAME)\b|\bCSTR:)|\b(?:{NameVarAlternation}|NAME|CALLNAME|NICKNAME|MASTERNAME)\b.*?(?:==|!=)|\bCSTR:[^\r\n]*?(?:==|!=)", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex LogicCompareLineRegex();

    [GeneratedRegex(@"\b(?:STRFIND|STRFINDU|SUBSTRING|SUBSTRINGU)\s*\([^\r\n]*\b(?:" + NameVarAlternation + @")\b", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex StrfindNameRegex();

    [GeneratedRegex(@"^\s*(?:NAME|CALLNAME|NICKNAME|MASTERNAME|CSTR)(?::[^\s=]+)+\s*=\s*(.+)$", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex CharaStrAssignRegex();

    [GeneratedRegex(@"^\s*(?:#DIM|#DIMS)\s+(?:CONST\s+)?([A-Za-z0-9_\u3040-\u30ff\u4e00-\u9fff]+)", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex ErhDimRegex();

    public static SymbolLinkageStats Apply(string srcGameDir, string outDir, List<string> warnings)
    {
        string srcCsv = EraTextUtils.ResolveSubDir(srcGameDir, "CSV");
        string outCsv = EraTextUtils.ResolveSubDir(outDir, "CSV");
        string srcErb = EraTextUtils.ResolveSubDir(srcGameDir, "ERB");
        string outErb = EraTextUtils.ResolveSubDir(outDir, "ERB");

        var varToIndex = new Dictionary<string, Dictionary<string, int>>(StringComparer.OrdinalIgnoreCase);
        var origToTrans = new Dictionary<string, string>(StringComparer.Ordinal);
        var erdToIndex = new Dictionary<string, Dictionary<string, int>>(StringComparer.OrdinalIgnoreCase);

        if (Directory.Exists(srcCsv) && Directory.Exists(outCsv))
        {
            BuildSystemCsvMaps(srcCsv, outCsv, varToIndex, origToTrans, warnings);
            BuildCharaMaps(srcCsv, outCsv, origToTrans);
        }

        if (Directory.Exists(srcErb) && Directory.Exists(outErb))
        {
            BuildErdMaps(srcErb, outErb, erdToIndex, origToTrans, warnings);
        }

        var utf8Bom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: true);
        var patchedSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        int loweredChara = 0;
        int loweredSubscripts = 0;
        int loweredGetnum = 0;
        int syncedComparisons = 0;

        if (Directory.Exists(outCsv))
        {
            loweredChara = LowerCharaFiles(outCsv, varToIndex, utf8Bom, patchedSet);
        }

        if (Directory.Exists(outErb))
        {
            var allVars = new Dictionary<string, Dictionary<string, int>>(varToIndex, StringComparer.OrdinalIgnoreCase);
            foreach (var (k, v) in erdToIndex)
            {
                allVars.TryAdd(k, v);
            }

            if (allVars.Count > 0 || origToTrans.Count > 0)
            {
                (loweredSubscripts, loweredGetnum, syncedComparisons) = RewriteErbFiles(
                    outErb, allVars, origToTrans, utf8Bom, patchedSet, warnings);
            }
        }

        return new SymbolLinkageStats(
            PatchedFiles: patchedSet.Count,
            LoweredCharaRows: loweredChara,
            LoweredErbSubscripts: loweredSubscripts,
            LoweredGetnumCalls: loweredGetnum,
            SyncedLogicComparisons: syncedComparisons);
    }

    private static void BuildSystemCsvMaps(
        string srcCsv,
        string outCsv,
        Dictionary<string, Dictionary<string, int>> varToIndex,
        Dictionary<string, string> origToTrans,
        List<string> warnings)
    {
        var srcByStem = Directory.EnumerateFiles(srcCsv, "*.csv", SearchOption.TopDirectoryOnly)
            .GroupBy(f => Path.GetFileNameWithoutExtension(f), StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);

        var outByStem = Directory.EnumerateFiles(outCsv, "*.csv", SearchOption.TopDirectoryOnly)
            .GroupBy(f => Path.GetFileNameWithoutExtension(f), StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);

        foreach (var (stem, varNames) in CsvToVarNames)
        {
            if (!srcByStem.TryGetValue(stem, out string? srcFile))
                continue;

            var srcRows = ReadCsvIndexToName(srcFile, warnings, out _);
            var outRows = outByStem.TryGetValue(stem, out string? outFile)
                ? ReadCsvIndexToName(outFile, null, out _)
                : srcRows;

            var dict = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (var (idx, origName) in srcRows)
            {
                if (!dict.TryAdd(origName, idx))
                {
                    warnings.Add($"Duplicate CSV key '{origName}' in {Path.GetFileName(srcFile)} (keeping first index {dict[origName]} over {idx}).");
                }
                if (outRows.TryGetValue(idx, out string? transName) &&
                    !string.IsNullOrEmpty(transName) &&
                    !string.Equals(origName, transName, StringComparison.Ordinal))
                {
                    origToTrans.TryAdd(origName, transName);
                }
            }

            foreach (string vn in varNames)
            {
                varToIndex[vn] = dict;
            }
        }
    }

    private static void BuildCharaMaps(
        string srcCsv,
        string outCsv,
        Dictionary<string, string> origToTrans)
    {
        var srcFiles = Directory.EnumerateFiles(srcCsv, "*.csv", SearchOption.AllDirectories)
            .Where(IsCharaFile)
            .ToDictionary(f => Path.GetRelativePath(srcCsv, f).Replace('\\', '/'), f => f, StringComparer.OrdinalIgnoreCase);
        var outFiles = Directory.EnumerateFiles(outCsv, "*.csv", SearchOption.AllDirectories)
            .Where(IsCharaFile)
            .ToDictionary(f => Path.GetRelativePath(outCsv, f).Replace('\\', '/'), f => f, StringComparer.OrdinalIgnoreCase);

        foreach (var (rel, srcPath) in srcFiles)
        {
            if (!outFiles.TryGetValue(rel, out string? outPath))
                continue;

            string[] srcLines = EraTextUtils.ReadGameLines(srcPath);
            string[] outLines = EraTextUtils.ReadGameLines(outPath);
            int count = Math.Min(srcLines.Length, outLines.Length);
            for (int i = 0; i < count; i++)
            {
                string[] sCols = EraLineSpanScanner.StripInlineComment(srcLines[i]).Trim().Split(',');
                string[] oCols = EraLineSpanScanner.StripInlineComment(outLines[i]).Trim().Split(',');
                if (sCols.Length < 2 || oCols.Length < 2)
                    continue;

                string tag = sCols[0].Trim();
                int valCol = tag switch
                {
                    "名前" or "NAME" or "呼び名" or "CALLNAME" or "あだ名" or "NICKNAME" or "主人の呼び方" or "MASTERNAME" => 1,
                    "CSTR" when sCols.Length >= 3 && oCols.Length >= 3 => 2,
                    _ => -1
                };
                if (valCol < 0)
                    continue;

                string orig = sCols[valCol].Trim();
                string trans = oCols[valCol].Trim();
                if (!string.IsNullOrEmpty(orig) &&
                    !string.IsNullOrEmpty(trans) &&
                    !string.Equals(orig, trans, StringComparison.Ordinal))
                {
                    origToTrans.TryAdd(orig, trans);
                }
            }
        }
    }

    private static void BuildErdMaps(
        string srcErb,
        string outErb,
        Dictionary<string, Dictionary<string, int>> erdToIndex,
        Dictionary<string, string> origToTrans,
        List<string> warnings)
    {
        var srcErds = Directory.EnumerateFiles(srcErb, "*.erd", new EnumerationOptions { RecurseSubdirectories = true, MatchCasing = MatchCasing.CaseInsensitive })
            .ToDictionary(f => Path.GetRelativePath(srcErb, f).Replace('\\', '/'), f => f, StringComparer.OrdinalIgnoreCase);
        var outErds = Directory.EnumerateFiles(outErb, "*.erd", new EnumerationOptions { RecurseSubdirectories = true, MatchCasing = MatchCasing.CaseInsensitive })
            .ToDictionary(f => Path.GetRelativePath(outErb, f).Replace('\\', '/'), f => f, StringComparer.OrdinalIgnoreCase);

        // 也读取同目录下的 .erh 声明，辅助匹配文件名与 #DIM 变量名
        var dimNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string erh in Directory.EnumerateFiles(srcErb, "*.erh", new EnumerationOptions { RecurseSubdirectories = true, MatchCasing = MatchCasing.CaseInsensitive }))
        {
            foreach (string line in EraTextUtils.ReadGameLines(erh))
            {
                string clean = EraLineSpanScanner.StripInlineComment(line).Trim();
                Match m = ErhDimRegex().Match(clean);
                if (m.Success)
                    dimNames.Add(m.Groups[1].Value);
            }
        }

        foreach (var (rel, srcPath) in srcErds)
        {
            string stem = Path.GetFileNameWithoutExtension(srcPath);
            if (string.IsNullOrWhiteSpace(stem) || stem.Contains('\uFFFD'))
                continue;
            // 若文件名包含 @1/@2（二维数组），按其基础名或完整名注册
            string baseStem = stem.Contains('@') ? stem[..stem.IndexOf('@')] : stem;

            var srcRows = ReadCsvIndexToName(srcPath, warnings, out _);
            var outRows = outErds.TryGetValue(rel, out string? outPath)
                ? ReadCsvIndexToName(outPath, null, out _)
                : srcRows;

            var dict = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (var (idx, origName) in srcRows)
            {
                dict.TryAdd(origName, idx);
                if (outRows.TryGetValue(idx, out string? transName) &&
                    !string.IsNullOrEmpty(transName) &&
                    !string.Equals(origName, transName, StringComparison.Ordinal))
                {
                    origToTrans.TryAdd(origName, transName);
                }
            }

            if (dict.Count > 0)
            {
                erdToIndex.TryAdd(stem, dict);
                if (!string.Equals(baseStem, stem, StringComparison.OrdinalIgnoreCase) && dimNames.Contains(baseStem))
                {
                    erdToIndex.TryAdd(baseStem, dict);
                }
            }
        }
    }

    private static int LowerCharaFiles(
        string outCsv,
        Dictionary<string, Dictionary<string, int>> varToIndex,
        Encoding utf8Bom,
        HashSet<string> patchedSet)
    {
        int lowered = 0;
        foreach (string file in Directory.EnumerateFiles(outCsv, "*.csv", SearchOption.AllDirectories).Where(IsCharaFile))
        {
            string rawText = EraTextUtils.ReadGameText(file);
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
                if (!CharaPrefixToVar.TryGetValue(prefix, out string? varName))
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
                patchedSet.Add(file);
            }
        }
        return lowered;
    }

    private static (int Subscripts, int Getnums, int Comparisons) RewriteErbFiles(
        string outErb,
        Dictionary<string, Dictionary<string, int>> allVars,
        Dictionary<string, string> origToTrans,
        Encoding utf8Bom,
        HashSet<string> patchedSet,
        List<string> warnings)
    {
        int totalSubscripts = 0;
        int totalGetnums = 0;
        int totalComparisons = 0;

        var varNamesSorted = allVars.Keys.OrderByDescending(k => k.Length).ToArray();
        string varAlternation = string.Join('|', varNamesSorted.Select(Regex.Escape));

        Regex? getnumLitRegex = varNamesSorted.Length > 0
            ? new Regex($@"\bGETNUM\s*\(\s*({varAlternation})\s*,\s*""([^""\r\n]+)""\s*\)", RegexOptions.IgnoreCase | RegexOptions.Compiled)
            : null;
        Regex? getnumDynRegex = varNamesSorted.Length > 0
            ? new Regex($@"\bGETNUM\s*\(\s*({varAlternation})\s*,\s*(?!"")([^)\r\n]+)\)", RegexOptions.IgnoreCase | RegexOptions.Compiled)
            : null;
        Regex? colonRegex = varNamesSorted.Length > 0
            ? new Regex($@"(?<![A-Za-z0-9_\u3040-\u30ff\u4e00-\u9fff])({varAlternation})\s*:(\s*(?:(?:[A-Za-z0-9_\u3040-\u30ff\u4e00-\u9fff]*\((?:[^()\r\n]+|(?<o>\()|(?<-o>\)))+(?(o)(?!))\)|[^:\s(),+\-*/=<>!&|""'@%{{}}]+?)\s*:\s*)?)([^\s:(),+\-*/=<>!&|""'\[\]{{}}%\\]+)", RegexOptions.IgnoreCase | RegexOptions.Compiled)
            : null;

        foreach (string file in EnumerateErbAndErh(outErb))
        {
            string rawText = EraTextUtils.ReadGameText(file);
            string lineEnding = rawText.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
            string[] lines = rawText.Replace("\r\n", "\n").Split('\n');
            bool modified = false;
            int selectDepth = 0;
            bool inNameSelect = false;

            for (int i = 0; i < lines.Length; i++)
            {
                string origLine = lines[i];
                string trimmed = origLine.Trim();
                if (string.IsNullOrEmpty(trimmed) || trimmed.StartsWith(';'))
                    continue;

                string rel = Path.GetRelativePath(outErb, file).Replace('\\', '/');
                string updated = origLine;

                // 1) 折叠字面量 GETNUM(VAR, "lit") -> 数字编号；并告警动态 GETNUM
                if (getnumLitRegex is not null)
                {
                    updated = RewriteCodeSegments(updated, codeSeg =>
                    {
                        if (getnumDynRegex is not null)
                        {
                            foreach (Match dm in getnumDynRegex.Matches(codeSeg))
                            {
                                string expr = dm.Groups[2].Value.Trim();
                                if (!string.IsNullOrEmpty(expr))
                                {
                                    warnings.Add($"Dynamic GETNUM in ERB/{rel}:{i + 1}: {dm.Value} (ensure upstream variable uses translated CSV names).");
                                }
                            }
                        }

                        return getnumLitRegex.Replace(codeSeg, m =>
                        {
                            string vn = m.Groups[1].Value;
                            string key = m.Groups[2].Value;
                            if (allVars.TryGetValue(vn, out var dict) && dict.TryGetValue(key, out int idx))
                            {
                                totalGetnums++;
                                return idx.ToString();
                            }
                            return m.Value;
                        });
                    }, includeInterpolations: true, transformQuotedExpressionsToo: true);
                }

                // 2) 将 VAR:key / VAR:target:key 转为数字编号（含 PRINTFORM 中的 {...} / %...% / \@...\@ 表达式及嵌套下标）
                if (colonRegex is not null)
                {
                    string ReplaceColons(string seg)
                    {
                        return colonRegex.Replace(seg, m =>
                        {
                            string vn = m.Groups[1].Value;
                            string mid = m.Groups[2].Value;
                            string key = m.Groups[3].Value;
                            string newMid = string.IsNullOrEmpty(mid) ? mid : ReplaceColons(mid);
                            if (!int.TryParse(key, out _) &&
                                allVars.TryGetValue(vn, out var dict) &&
                                dict.TryGetValue(key, out int idx))
                            {
                                totalSubscripts++;
                                return $"{vn}:{newMid}{idx}";
                            }
                            return newMid == mid ? m.Value : $"{vn}:{newMid}{key}";
                        });
                    }

                    updated = RewriteCodeSegments(updated, ReplaceColons, includeInterpolations: true);
                }

                // 3) 同步 *NAME / CSTR / NAME / CALLNAME 逻辑比对及赋值字面量
                string cleanNoComment = EraLineSpanScanner.StripInlineComment(updated).Trim();
                if (cleanNoComment.StartsWith("SELECTCASE ", StringComparison.OrdinalIgnoreCase))
                {
                    selectDepth++;
                    if (Regex.IsMatch(cleanNoComment, $@"\b(?:{NameVarAlternation}|NAME|CALLNAME|NICKNAME|MASTERNAME|CSTR)\b", RegexOptions.IgnoreCase))
                        inNameSelect = true;
                }
                else if (cleanNoComment.Equals("ENDSELECT", StringComparison.OrdinalIgnoreCase))
                {
                    if (selectDepth > 0) selectDepth--;
                    if (selectDepth == 0) inNameSelect = false;
                }

                bool isCaseInNameSelect = inNameSelect && selectDepth > 0 &&
                    (cleanNoComment.StartsWith("CASE ", StringComparison.OrdinalIgnoreCase) ||
                     cleanNoComment.StartsWith("CASE\t", StringComparison.OrdinalIgnoreCase));
                bool isLogicCompare = LogicCompareLineRegex().IsMatch(cleanNoComment);
                bool isCharaAssign = CharaStrAssignRegex().IsMatch(cleanNoComment);

                if (StrfindNameRegex().IsMatch(cleanNoComment))
                {
                    warnings.Add($"STRFIND/SUBSTRING with *NAME in ERB/{rel}:{i + 1}: verify keyword consistency with translated CSV.");
                }

                if ((isLogicCompare || isCaseInNameSelect || isCharaAssign) && origToTrans.Count > 0)
                {
                    updated = RewriteComparisonLiterals(updated, origToTrans, isCharaAssign, ref totalComparisons);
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
                patchedSet.Add(file);
            }
        }

        return (totalSubscripts, totalGetnums, totalComparisons);
    }

    private static string RewriteComparisonLiterals(
        string line,
        Dictionary<string, string> origToTrans,
        bool isCharaAssign,
        ref int syncedCount)
    {
        int localSynced = syncedCount;
        string result = RewriteCodeSegments(line, codeSeg =>
        {
            return QuotedLiteralRegex().Replace(codeSeg, m =>
            {
                string val = m.Groups[1].Value;
                if (origToTrans.TryGetValue(val, out string? trans))
                {
                    localSynced++;
                    return $"\"{trans}\"";
                }
                return m.Value;
            });
        }, includeInterpolations: true, transformQuotedExpressionsToo: true);

        if (isCharaAssign && result == line)
        {
            int commentIdx = FindCommentIndexOutsideQuotes(result);
            string code = commentIdx >= 0 ? result[..commentIdx] : result;
            string comment = commentIdx >= 0 ? result[commentIdx..] : string.Empty;
            int eqIdx = code.IndexOf('=');
            if (eqIdx > 0)
            {
                string lhs = code[..(eqIdx + 1)];
                string rhsRaw = code[(eqIdx + 1)..];
                string rhsTrimmed = rhsRaw.Trim();
                if (!rhsTrimmed.StartsWith('"') && origToTrans.TryGetValue(rhsTrimmed, out string? trans))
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

        syncedCount = localSynced;
        return result;
    }

    /// <summary>
    /// 扫描单行代码，跳过 ; 注释以及普通字符串字面量 "..."；
    /// 若 includeInterpolations=true，则同时进入 PRINTFORM 的 %...% / {...} / \@...\@ 表达式区间。
    /// </summary>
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
            // 非 PRINT 行：按引号切分，跳过普通 "..."（除非需要改写比较字面量）与 ; 注释
            int commentIdx = FindCommentIndexOutsideQuotes(line);
            string code = commentIdx >= 0 ? line[..commentIdx] : line;
            string comment = commentIdx >= 0 ? line[commentIdx..] : string.Empty;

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

        // PRINT* / PRINTFORM* 行：只改写 %...%、{...} 与 \@...\@ 表达式插值块内部
        return TransformInterpolations(line, transform);
    }

    private static string TransformInterpolations(string line, Func<string, string> transform)
    {
        var printSb = new StringBuilder(line.Length);
        int idx = 0;
        while (idx < line.Length)
        {
            char c = line[idx];
            if (c == '\\' && idx + 1 < line.Length && line[idx + 1] == '@')
            {
                // 三元插值 \@ cond ? true # false \@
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
            else if (c == '%')
            {
                int end = line.IndexOf('%', idx + 1);
                if (end > idx)
                {
                    printSb.Append('%').Append(transform(line[(idx + 1)..end])).Append('%');
                    idx = end + 1;
                    continue;
                }
            }
            else if (c == '{')
            {
                int end = line.IndexOf('}', idx + 1);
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

    private static int FindCommentIndexOutsideQuotes(string line)
    {
        bool inQuotes = false;
        for (int i = 0; i < line.Length; i++)
        {
            char c = line[i];
            if (c == '\\' && i + 1 < line.Length)
            {
                i++;
                continue;
            }
            if (c == '"')
                inQuotes = !inQuotes;
            else if (c == ';' && !inQuotes)
                return i;
        }
        return -1;
    }

    private static Dictionary<int, string> ReadCsvIndexToName(
        string filePath,
        List<string>? warnings,
        out int duplicateCount)
    {
        duplicateCount = 0;
        var map = new Dictionary<int, string>();
        foreach (string raw in EraTextUtils.ReadGameLines(filePath))
        {
            string clean = EraLineSpanScanner.StripInlineComment(raw).Trim();
            if (string.IsNullOrEmpty(clean))
                continue;
            string[] cols = clean.Split(',');
            if (cols.Length < 2)
                continue;
            if (!int.TryParse(cols[0].Trim(), out int idx))
                continue;
            string name = cols[1].Trim();
            if (string.IsNullOrEmpty(name))
                continue;

            if (!map.TryAdd(idx, name))
            {
                duplicateCount++;
                warnings?.Add($"Duplicate CSV index {idx} in {Path.GetFileName(filePath)}.");
            }
        }
        return map;
    }

    private static bool IsCharaFile(string path)
    {
        string stem = Path.GetFileNameWithoutExtension(path);
        string norm = path.Replace('\\', '/');
        return stem.StartsWith("CHARA", StringComparison.OrdinalIgnoreCase) ||
               norm.Contains("/Chara/", StringComparison.OrdinalIgnoreCase);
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
