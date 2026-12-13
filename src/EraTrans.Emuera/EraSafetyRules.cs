namespace EraTrans.Emuera;

/// <summary>
/// AST 数据流分析、CSV 保护与回写共用的核心规则与词法辅助函数。
/// </summary>
internal static class EraSafetyRules
{
    /// <summary>
    /// 系统变量核心 CSV 表名（精细保护规则仅针对这些会作为变量下标的表，排除 CHARA / STR / _RENAME / GAMEBASE）。
    /// </summary>
    internal static IReadOnlySet<string> CoreIdentifierCsvTables => EraTrans.Core.Text.EraTextUtils.CoreIdentifierCsvTables;

    internal static string StripInlineComment(string line) =>
        EraTrans.Core.Text.EraLineSpanScanner.StripInlineComment(line);
}
