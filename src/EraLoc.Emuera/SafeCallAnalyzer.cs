using EraLoc.Core.Text;
using System.Text.RegularExpressions;
using EraLoc.Core.Models;

namespace EraLoc.Emuera;

public sealed record CallArgSpan(int ArgIndex, string Payload, int SpanStart, int SpanEnd);

/// <summary>
/// CALL 语句参数坐标切分与核心 CSV 标识符保护辅助器。
/// </summary>
internal static partial class SafeCallAnalyzer
{
    private static readonly Regex CallStmtRegex = new(
        @"^(?:TRYC?CALL(?:FORM)?F?|CALL(?:FORM)?F?)\s+([A-Za-z0-9_\u3000-\u9fff\uff00-\uffef]+)\s*(?:,\s*(.*)|\((.*)\))?$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex TableCueInNameRegex = new(
        @"(?:^|_)(?:BY_)?(ABL|TALENT|MARK|EXP|PALAM|BASE|MAXBASE|JUEL|SOURCE|EQUIP|TEQUIP|STAIN|ITEM|FLAG|CFLAG|TFLAG|TCVAR|EX|RELATION)(?:_|$|KEY|NAME|TYPE)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>
    /// 判断指定 CALL 参数是否命中“系统变量核心 CSV 标识符”精细保护规则（满足任意一条则跳过抽取）。
    /// </summary>
    public static bool IsProtectedCsvCallArgument(
        string callee,
        CallArgSpan targetArg,
        IReadOnlyList<CallArgSpan> allArgsAtCallSite,
        IReadOnlyDictionary<string, HashSet<string>> csvIdentifierTables,
        IReadOnlyDictionary<string, Dictionary<int, string>> formalParamNames)
    {
        if (csvIdentifierTables.Count == 0)
            return false;

        // 1. 成对暗号：同一次 CALL 中，另一参数是系统变量大类字符串（如 "MARK"、"TALENT"、"ABL"）
        foreach (var other in allArgsAtCallSite)
        {
            if (other.ArgIndex == targetArg.ArgIndex) continue;
            string candidateTable = other.Payload.Trim();
            if (EraTextUtils.CoreIdentifierCsvTables.Contains(candidateTable) &&
                csvIdentifierTables.TryGetValue(candidateTable, out var terms) &&
                terms.Contains(targetArg.Payload))
            {
                return true;
            }
        }

        // 2. 函数名指名：如 COM_ORDER_CALC_VALUE_BY_MARK、SHOW_TALENT_EFFECT
        foreach (Match m in TableCueInNameRegex.Matches(callee))
        {
            string tableCue = m.Groups[1].Value;
            if (EraTextUtils.CoreIdentifierCsvTables.Contains(tableCue) &&
                csvIdentifierTables.TryGetValue(tableCue, out var terms) &&
                terms.Contains(targetArg.Payload))
            {
                return true;
            }
        }

        // 3. 形参名指名：如 @FUNC(markKey, ...) / @FUNC(talentName, ...)
        if (formalParamNames.TryGetValue(callee, out var idxToParam) &&
            idxToParam.TryGetValue(targetArg.ArgIndex, out string? paramName))
        {
            foreach (Match m in TableCueInNameRegex.Matches(paramName))
            {
                string tableCue = m.Groups[1].Value;
                if (EraTextUtils.CoreIdentifierCsvTables.Contains(tableCue) &&
                    csvIdentifierTables.TryGetValue(tableCue, out var terms) &&
                    terms.Contains(targetArg.Payload))
                {
                    return true;
                }
            }
        }

        return false;
    }

    public static Dictionary<string, HashSet<string>> BuildCoreCsvIdentifierTables(IEnumerable<ExtractedItem> csvItems)
    {
        var tables = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in csvItems)
        {
            if (string.IsNullOrEmpty(item.CsvField) || string.IsNullOrEmpty(item.Original))
                continue;

            int colon = item.CsvField.IndexOf(':');
            if (colon <= 0) continue;

            string tableName = item.CsvField[..colon];
            if (!EraTextUtils.CoreIdentifierCsvTables.Contains(tableName))
                continue;

            if (!tables.TryGetValue(tableName, out var set))
            {
                set = new HashSet<string>(StringComparer.Ordinal);
                tables[tableName] = set;
            }
            set.Add(item.Original);
        }
        return tables;
    }

    public static (string? Callee, List<CallArgSpan> Spans) ExtractCallQuotedArgs(string rawLine)
    {
        var m = CallStmtRegex.Match(rawLine.Trim());
        if (!m.Success) return (null, []);

        string callee = m.Groups[1].Value;
        Group argGroup = m.Groups[2].Success ? m.Groups[2] : m.Groups[3];
        if (!argGroup.Success || string.IsNullOrWhiteSpace(argGroup.Value))
            return (callee, []);

        int leadingTrim = rawLine.Length - rawLine.TrimStart().Length;
        int baseOffset = leadingTrim + argGroup.Index;

        var result = new List<CallArgSpan>();
        string boundedLine = rawLine[..(baseOffset + argGroup.Length)];
        foreach (var arg in EraLoc.Core.Text.EraLineSpanScanner.SplitTopLevelArgs(boundedLine, baseOffset, stopAtInlineComment: true))
        {
            if (arg.IsQuoted)
                result.Add(new CallArgSpan(arg.ArgIndex, arg.Content, arg.ContentSpan.Start, arg.ContentSpan.End));
        }

        return (callee, result);
    }
}
