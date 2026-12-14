using EraTrans.Core.Text;

namespace EraTrans.Emuera;

public sealed record EmueraConfigSummary(
    int? PrintCLength,
    int? PrintCPerLine,
    string? FontName
);

public static class EmueraConfigReader
{
    public static EmueraConfigSummary ReadFromDirectory(string gameDir)
    {
        if (string.IsNullOrWhiteSpace(gameDir) || !Directory.Exists(gameDir))
            return new EmueraConfigSummary(null, null, null);

        string? configPath = Directory.EnumerateFiles(gameDir, "emuera.config", new EnumerationOptions
        {
            RecurseSubdirectories = false,
            MatchCasing = MatchCasing.CaseInsensitive
        }).FirstOrDefault();

        if (configPath is null)
            return new EmueraConfigSummary(null, null, null);

        int? printCLength = null;
        int? printCPerLine = null;
        string? fontName = null;

        foreach (string rawLine in EraTextUtils.ReadGameLines(configPath))
        {
            string line = rawLine.Trim();
            if (string.IsNullOrEmpty(line) || line.StartsWith(';'))
                continue;

            int colon = line.IndexOf(':');
            if (colon <= 0)
                continue;

            string key = line[..colon].Trim();
            string val = line[(colon + 1)..].Trim();

            if (key.Equals("PRINTCの文字数", StringComparison.OrdinalIgnoreCase) ||
                key.Equals("PrintCLength", StringComparison.OrdinalIgnoreCase))
            {
                if (int.TryParse(val, out int n) && n > 0)
                    printCLength = n;
            }
            else if (key.Equals("PRINTCを並べる数", StringComparison.OrdinalIgnoreCase) ||
                     key.Equals("PrintCPerLine", StringComparison.OrdinalIgnoreCase))
            {
                if (int.TryParse(val, out int n) && n > 0)
                    printCPerLine = n;
            }
            else if (key.Equals("フォント名", StringComparison.OrdinalIgnoreCase) ||
                     key.Equals("FontName", StringComparison.OrdinalIgnoreCase))
            {
                if (!string.IsNullOrWhiteSpace(val))
                    fontName = val;
            }
        }

        return new EmueraConfigSummary(printCLength, printCPerLine, fontName);
    }

    public static bool IsJapaneseDefaultFont(string? fontName)
    {
        if (string.IsNullOrWhiteSpace(fontName))
            return false;

        string normalized = fontName.Trim();
        return normalized.Equals("ＭＳ ゴシック", StringComparison.OrdinalIgnoreCase)
            || normalized.Equals("MS Gothic", StringComparison.OrdinalIgnoreCase)
            || normalized.Equals("ＭＳ Ｐゴシック", StringComparison.OrdinalIgnoreCase)
            || normalized.Equals("MS PGothic", StringComparison.OrdinalIgnoreCase)
            || normalized.Equals("MS UI Gothic", StringComparison.OrdinalIgnoreCase);
    }
}
