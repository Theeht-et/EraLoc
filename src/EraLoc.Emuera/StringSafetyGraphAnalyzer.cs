using System.Text.RegularExpressions;
using EraLoc.Core.Text;

namespace EraLoc.Emuera;

/// <summary>
/// 全库字符串引用安全图分析器：
/// 扫描所有 ERB 脚本中的分支比较与字符串检索键（SELECTCASE/CASE、==/!=、GROUPMATCH/STRFIND/STRCOUNT/FINDELEMENT），
/// 识别“同时出现在显示文本与逻辑分支比较中”的跨文件/跨语句敏感字符串，防止翻译后破坏分支逻辑。
/// </summary>
internal static partial class StringSafetyGraphAnalyzer
{
    private static readonly Regex QuotedStringRegex = new(
        @"""([^""\r\n]+)""",
        RegexOptions.Compiled);

    private static readonly Regex ComparisonSegmentRegex = new(
        @"(?:==|!=)\s*""([^""\r\n]+)""|""([^""\r\n]+)""\s*(?:==|!=)",
        RegexOptions.Compiled);

    private static readonly Regex StringFuncCallRegex = new(
        @"\b(?:GROUPMATCH|STRFIND|STRCOUNT|FINDELEMENT)\s*\(([^)\r\n]+)\)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex DynamicCstrCallRegex = new(
        @"\b(?:TRYC?CALLFORM|TRYJUMPFORM|CALLFORM|JUMPFORM|CALLFORMF)\s+[^\r\n]*%CSTR:(?:[^:%]+:)?([^:%]+)%",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public static HashSet<string> CollectLockedCstrSlots(IEnumerable<string[]> allFileLines)
    {
        var locked = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var lines in allFileLines)
        {
            foreach (string raw in lines)
            {
                string stripped = EraLineSpanScanner.StripInlineComment(raw).Trim();
                if (string.IsNullOrEmpty(stripped))
                    continue;

                foreach (Match m in DynamicCstrCallRegex.Matches(stripped))
                {
                    string slot = m.Groups[1].Value.Trim();
                    if (!string.IsNullOrEmpty(slot))
                        locked.Add(slot);
                }
            }
        }
        return locked;
    }

    public static HashSet<string> CollectLogicKeyStrings(IEnumerable<string[]> allFileLines)
    {
        var keys = new HashSet<string>(StringComparer.Ordinal);

        foreach (var lines in allFileLines)
        {
            int selectDepth = 0;
            foreach (string raw in lines)
            {
                string stripped = EraLineSpanScanner.StripInlineComment(raw).Trim();
                if (string.IsNullOrEmpty(stripped))
                    continue;

                if (stripped.StartsWith("SELECTCASE ", StringComparison.OrdinalIgnoreCase) ||
                    stripped.Equals("SELECTCASE", StringComparison.OrdinalIgnoreCase))
                {
                    selectDepth++;
                }
                else if (stripped.Equals("ENDSELECT", StringComparison.OrdinalIgnoreCase))
                {
                    if (selectDepth > 0) selectDepth--;
                    continue;
                }
                else if (selectDepth > 0 &&
                         (stripped.StartsWith("CASE ", StringComparison.OrdinalIgnoreCase) ||
                          stripped.StartsWith("CASE\t", StringComparison.OrdinalIgnoreCase)))
                {
                    string caseExpr = stripped[4..].Trim();
                    if (!caseExpr.StartsWith("ELSE", StringComparison.OrdinalIgnoreCase))
                    {
                        foreach (Match m in QuotedStringRegex.Matches(caseExpr))
                        {
                            string val = m.Groups[1].Value;
                            if (!string.IsNullOrEmpty(val))
                                keys.Add(val);
                        }
                    }
                }

                // 收集 == / != 字符串比较字面量
                foreach (Match m in ComparisonSegmentRegex.Matches(stripped))
                {
                    string val = m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Value;
                    if (!string.IsNullOrEmpty(val))
                        keys.Add(val);
                }

                // 收集 GROUPMATCH / STRFIND / STRCOUNT / FINDELEMENT 中的字符串字面量
                foreach (Match fm in StringFuncCallRegex.Matches(stripped))
                {
                    string argsText = fm.Groups[1].Value;
                    foreach (Match qm in QuotedStringRegex.Matches(argsText))
                    {
                        string val = qm.Groups[1].Value;
                        if (!string.IsNullOrEmpty(val))
                            keys.Add(val);
                    }
                }
            }
        }

        return keys;
    }
}
