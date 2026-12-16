using System.Text.RegularExpressions;
using EraLoc.Core.Text;

namespace EraLoc.Emuera;

/// <summary>
/// 统一的游戏符号表注册表：对比原版与译后 CSV / Chara / ERD，
/// 构建变量名→下标映射（VarToIndex / AllVars）与表作用域→原译名对照（TableToOrigToTrans）。
/// </summary>
internal sealed partial class GameSymbolRegistry
{
    public Dictionary<string, Dictionary<string, int>> VarToIndex { get; }
    public Dictionary<string, Dictionary<string, int>> ErdToIndex { get; }
    public Dictionary<string, Dictionary<string, int>> AllVars { get; }
    public Dictionary<string, Dictionary<string, string>> TableToOrigToTrans { get; }

    private GameSymbolRegistry(
        Dictionary<string, Dictionary<string, int>> varToIndex,
        Dictionary<string, Dictionary<string, int>> erdToIndex,
        Dictionary<string, Dictionary<string, int>> allVars,
        Dictionary<string, Dictionary<string, string>> tableToOrigToTrans)
    {
        VarToIndex = varToIndex;
        ErdToIndex = erdToIndex;
        AllVars = allVars;
        TableToOrigToTrans = tableToOrigToTrans;
    }

    [GeneratedRegex(@"^\s*(?:#DIM|#DIMS)\s+(?:CONST\s+)?([A-Za-z0-9_\u3040-\u30ff\u4e00-\u9fff]+)", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex ErhDimRegex();

    public static HashSet<string> LoadKnownVarNames(string srcCsv, string srcErb)
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (Directory.Exists(srcCsv))
        {
            var stems = Directory.EnumerateFiles(srcCsv, "*.csv", SearchOption.TopDirectoryOnly)
                .Select(f => Path.GetFileNameWithoutExtension(f))
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var (stem, varNames) in EraCsvSchema.CsvToVarNames)
            {
                if (!stems.Contains(stem))
                    continue;
                foreach (string vn in varNames)
                    names.Add(vn);
            }
        }

        if (Directory.Exists(srcErb))
        {
            var erdToIndex = new Dictionary<string, Dictionary<string, int>>(StringComparer.OrdinalIgnoreCase);
            var dummyTable = new Dictionary<string, Dictionary<string, string>>(StringComparer.OrdinalIgnoreCase);
            BuildErdMaps(srcErb, srcErb, erdToIndex, dummyTable, []);
            foreach (string k in erdToIndex.Keys)
                names.Add(k);
        }

        return names;
    }

    public static GameSymbolRegistry Load(
        string srcCsv,
        string outCsv,
        string srcErb,
        string outErb,
        List<string> warnings)
    {
        var varToIndex = new Dictionary<string, Dictionary<string, int>>(StringComparer.OrdinalIgnoreCase);
        var tableToOrigToTrans = new Dictionary<string, Dictionary<string, string>>(StringComparer.OrdinalIgnoreCase);
        var erdToIndex = new Dictionary<string, Dictionary<string, int>>(StringComparer.OrdinalIgnoreCase);

        if (Directory.Exists(srcCsv) && Directory.Exists(outCsv))
        {
            BuildSystemCsvMaps(srcCsv, outCsv, varToIndex, tableToOrigToTrans, warnings);
            BuildCharaMaps(srcCsv, outCsv, tableToOrigToTrans);
        }

        if (Directory.Exists(srcErb) && Directory.Exists(outErb))
        {
            BuildErdMaps(srcErb, outErb, erdToIndex, tableToOrigToTrans, warnings);
        }

        var allVars = new Dictionary<string, Dictionary<string, int>>(varToIndex, StringComparer.OrdinalIgnoreCase);
        foreach (var (k, v) in erdToIndex)
        {
            allVars.TryAdd(k, v);
        }

        return new GameSymbolRegistry(varToIndex, erdToIndex, allVars, tableToOrigToTrans);
    }

    private static void BuildSystemCsvMaps(
        string srcCsv,
        string outCsv,
        Dictionary<string, Dictionary<string, int>> varToIndex,
        Dictionary<string, Dictionary<string, string>> tableToOrigToTrans,
        List<string> warnings)
    {
        var srcByStem = Directory.EnumerateFiles(srcCsv, "*.csv", SearchOption.TopDirectoryOnly)
            .GroupBy(f => Path.GetFileNameWithoutExtension(f), StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);

        var outByStem = Directory.EnumerateFiles(outCsv, "*.csv", SearchOption.TopDirectoryOnly)
            .GroupBy(f => Path.GetFileNameWithoutExtension(f), StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);

        foreach (var (stem, varNames) in EraCsvSchema.CsvToVarNames)
        {
            if (!srcByStem.TryGetValue(stem, out string? srcFile))
                continue;

            var srcRows = EraCsvSchema.ReadCsvIndexToName(srcFile, warnings, out _);
            var outRows = outByStem.TryGetValue(stem, out string? outFile)
                ? EraCsvSchema.ReadCsvIndexToName(outFile, null, out _)
                : srcRows;

            var dict = new Dictionary<string, int>(StringComparer.Ordinal);
            var tableMap = new Dictionary<string, string>(StringComparer.Ordinal);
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
                    tableMap.TryAdd(origName, transName);
                }
            }

            if (tableMap.Count > 0)
                tableToOrigToTrans[stem] = tableMap;

            foreach (string vn in varNames)
                varToIndex[vn] = dict;
        }
    }

    private static void BuildCharaMaps(
        string srcCsv,
        string outCsv,
        Dictionary<string, Dictionary<string, string>> tableToOrigToTrans)
    {
        var srcFiles = Directory.EnumerateFiles(srcCsv, "*.csv", SearchOption.AllDirectories)
            .Where(EraTextUtils.IsCharaCsvPath)
            .ToDictionary(f => Path.GetRelativePath(srcCsv, f).Replace('\\', '/'), f => f, StringComparer.OrdinalIgnoreCase);
        var outFiles = Directory.EnumerateFiles(outCsv, "*.csv", SearchOption.AllDirectories)
            .Where(EraTextUtils.IsCharaCsvPath)
            .ToDictionary(f => Path.GetRelativePath(outCsv, f).Replace('\\', '/'), f => f, StringComparer.OrdinalIgnoreCase);

        var charaMap = new Dictionary<string, string>(StringComparer.Ordinal);
        var cstrMap = new Dictionary<string, string>(StringComparer.Ordinal);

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
                    if (tag == "CSTR")
                        cstrMap.TryAdd(orig, trans);
                    else
                        charaMap.TryAdd(orig, trans);
                }
            }
        }

        if (charaMap.Count > 0)
            tableToOrigToTrans["CHARANAME"] = charaMap;
        if (cstrMap.Count > 0)
            tableToOrigToTrans["CSTR"] = cstrMap;
    }

    private static void BuildErdMaps(
        string srcErb,
        string outErb,
        Dictionary<string, Dictionary<string, int>> erdToIndex,
        Dictionary<string, Dictionary<string, string>> tableToOrigToTrans,
        List<string> warnings)
    {
        var srcErds = Directory.EnumerateFiles(srcErb, "*.erd", new EnumerationOptions { RecurseSubdirectories = true, MatchCasing = MatchCasing.CaseInsensitive })
            .ToDictionary(f => Path.GetRelativePath(srcErb, f).Replace('\\', '/'), f => f, StringComparer.OrdinalIgnoreCase);
        var outErds = Directory.EnumerateFiles(outErb, "*.erd", new EnumerationOptions { RecurseSubdirectories = true, MatchCasing = MatchCasing.CaseInsensitive })
            .ToDictionary(f => Path.GetRelativePath(outErb, f).Replace('\\', '/'), f => f, StringComparer.OrdinalIgnoreCase);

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

        var erdMap = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (rel, srcPath) in srcErds)
        {
            string stem = Path.GetFileNameWithoutExtension(srcPath);
            if (string.IsNullOrWhiteSpace(stem) || stem.Contains('\uFFFD'))
                continue;
            string baseStem = stem.Contains('@') ? stem[..stem.IndexOf('@')] : stem;

            var srcRows = EraCsvSchema.ReadCsvIndexToName(srcPath, warnings, out _);
            var outRows = outErds.TryGetValue(rel, out string? outPath)
                ? EraCsvSchema.ReadCsvIndexToName(outPath, null, out _)
                : srcRows;

            var dict = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (var (idx, origName) in srcRows)
            {
                dict.TryAdd(origName, idx);
                if (outRows.TryGetValue(idx, out string? transName) &&
                    !string.IsNullOrEmpty(transName) &&
                    !string.Equals(origName, transName, StringComparison.Ordinal))
                {
                    erdMap.TryAdd(origName, transName);
                }
            }

            if (dict.Count > 0)
            {
                erdToIndex.TryAdd(stem, dict);
                if (!string.Equals(baseStem, stem, StringComparison.OrdinalIgnoreCase) && dimNames.Contains(baseStem))
                    erdToIndex.TryAdd(baseStem, dict);
            }
        }

        if (erdMap.Count > 0)
            tableToOrigToTrans["ERD"] = erdMap;
    }
}
