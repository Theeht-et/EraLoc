using EraLoc.Core.Text;

namespace EraLoc.Emuera;

/// <summary>
/// CSV / Chara / ERD 共享映射架构定义与基础索引读取工具，
/// 由 CsvExtractor、GameSymbolRegistry 与 SymbolLinkagePlanner 共同复用。
/// </summary>
internal static class EraCsvSchema
{
    public static readonly IReadOnlySet<string> SkippedCsvFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "_RENAME", "VARIABLESIZE", "_DEFAULT", "_FIXED"
    };

    public static readonly IReadOnlySet<string> ReplaceDisplayKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "お金の単位",
        "起動時簡略表示",
        "システムメニュー0",
        "システムメニュー1",
        "時間切れ表示"
    };

    public static readonly IReadOnlyDictionary<string, string[]> CsvToVarNames = new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase)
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

    public static readonly IReadOnlyDictionary<string, string> NameVarToTable = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
    {
        ["ABLNAME"] = "Abl",
        ["TALENTNAME"] = "Talent",
        ["ITEMNAME"] = "Item",
        ["EXPNAME"] = "Exp",
        ["TRAINNAME"] = "Train",
        ["BASENAME"] = "Base",
        ["PALAMNAME"] = "Palam",
        ["MARKNAME"] = "Mark",
        ["EXNAME"] = "Ex",
        ["SOURCENAME"] = "Source",
        ["EQUIPNAME"] = "Equip",
        ["TEQUIPNAME"] = "Tequip",
        ["FLAGNAME"] = "Flag",
        ["TFLAGNAME"] = "Tflag",
        ["CFLAGNAME"] = "Cflag",
        ["TCVARNAME"] = "Tcvar",
        ["CSTRNAME"] = "Cstr",
        ["STAINNAME"] = "Stain",
        ["NAME"] = "CHARANAME",
        ["CALLNAME"] = "CHARANAME",
        ["NICKNAME"] = "CHARANAME",
        ["MASTERNAME"] = "CHARANAME",
        ["CSTR"] = "CSTR"
    };

    public static readonly IReadOnlyDictionary<string, string> CharaPrefixToVar = new Dictionary<string, string>(StringComparer.Ordinal)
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

    public static Dictionary<int, string> ReadCsvIndexToName(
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
}
