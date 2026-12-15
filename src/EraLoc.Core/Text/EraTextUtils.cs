using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using EraLoc.Core.Models;

namespace EraLoc.Core.Text;

public static partial class EraTextUtils
{
    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    static EraTextUtils()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
    }

    [GeneratedRegex(@"[\u3040-\u309f\u30a0-\u30ff\u4e00-\u9fff]")]
    public static partial Regex JapaneseCharRegex();

    [GeneratedRegex(@"^[\s\u3000│┃─━┌┐└┘├┤┬┴┼╭╮╯╰／＼＿￣｜─\-_=+*#.:,;!?^~`'""()\[\]{}<>/\\|]+$")]
    private static partial Regex AsciiArtOnlyRegex();

    [GeneratedRegex(@"""[^""]*""")]
    private static partial Regex QuotedLiteralInPlaceholderRegex();

    public static string ReadGameText(string path)
    {
        byte[] bytes = File.ReadAllBytes(path);
        if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
        {
            return Encoding.UTF8.GetString(bytes, 3, bytes.Length - 3);
        }
        if (bytes.Length >= 2 && bytes[0] == 0xFF && bytes[1] == 0xFE)
        {
            return Encoding.Unicode.GetString(bytes, 2, bytes.Length - 2);
        }
        if (bytes.Length >= 2 && bytes[0] == 0xFE && bytes[1] == 0xFF)
        {
            return Encoding.BigEndianUnicode.GetString(bytes, 2, bytes.Length - 2);
        }
        try
        {
            return StrictUtf8.GetString(bytes);
        }
        catch (DecoderFallbackException)
        {
            return Encoding.GetEncoding(932).GetString(bytes);
        }
    }

    public static string[] ReadGameLines(string path) =>
        ReadGameText(path).Split(["\r\n", "\n"], StringSplitOptions.None);

    public static string ResolveSubDir(string root, string target)
    {
        string direct = Path.Combine(root, target);
        if (Directory.Exists(direct)) return direct;
        return Directory.EnumerateDirectories(root)
            .FirstOrDefault(d => string.Equals(Path.GetFileName(d), target, StringComparison.OrdinalIgnoreCase))
            ?? direct;
    }

    public static string ResolveCaseInsensitivePath(string root, string relPath)
    {
        string current = root;
        foreach (string part in relPath.Split(['/', '\\'], StringSplitOptions.RemoveEmptyEntries))
        {
            string direct = Path.Combine(current, part);
            if (File.Exists(direct) || Directory.Exists(direct))
            {
                current = direct;
                continue;
            }
            string? match = Directory.EnumerateFileSystemEntries(current)
                .FirstOrDefault(e => string.Equals(Path.GetFileName(e), part, StringComparison.OrdinalIgnoreCase));
            if (match == null)
                return Path.Combine(root, relPath);
            current = match;
        }
        return current;
    }

    public static IReadOnlyList<string> BuildCollapsedBranchPath(IEnumerable<string> activeBranchStack) =>
        activeBranchStack
            .Where(b => !string.IsNullOrWhiteSpace(b))
            .Select(b => b.Trim())
            .ToArray();

    public static bool IsNoiseOrAsciiArt(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return true;
        string trimmed = text.Trim();
        if (!JapaneseCharRegex().IsMatch(trimmed)) return true;
        if (AsciiArtOnlyRegex().IsMatch(trimmed)) return true;
        if (trimmed.Contains('%') || trimmed.Contains('{') || trimmed.Contains(@"\@"))
        {
            var parsed = EraFormParser.Parse(trimmed);
            if (!HasTranslatableJapaneseSegments(parsed.Segments))
                return true;
        }
        return false;
    }

    private static bool HasTranslatableJapaneseSegments(IReadOnlyList<FormSegment> segments)
    {
        foreach (var seg in segments)
        {
            switch (seg.Kind)
            {
                case FormSegmentKind.Text:
                    if (JapaneseCharRegex().IsMatch(seg.RawText) && !AsciiArtOnlyRegex().IsMatch(seg.RawText.Trim()))
                        return true;
                    break;
                case FormSegmentKind.StringInterpolation:
                case FormSegmentKind.IntInterpolation:
                    foreach (Match m in QuotedLiteralInPlaceholderRegex().Matches(seg.RawText))
                    {
                        if (JapaneseCharRegex().IsMatch(m.Value))
                            return true;
                    }
                    break;
                case FormSegmentKind.Conditional:
                    if (seg.ThenSegments is { Count: > 0 } && HasTranslatableJapaneseSegments(seg.ThenSegments))
                        return true;
                    if (seg.ElseSegments is { Count: > 0 } && HasTranslatableJapaneseSegments(seg.ElseSegments))
                        return true;
                    break;
            }
        }
        return false;
    }

    public static string ComputeTextHash(string original)
    {
        byte[] bytes = SHA1.HashData(Encoding.UTF8.GetBytes(original));
        return Convert.ToHexString(bytes)[..16].ToLowerInvariant();
    }

    public static string ExtractPlaceholderSignature(string text)
    {
        if (string.IsNullOrEmpty(text))
            return string.Empty;

        var parsed = EraFormParser.Parse(text);
        var tokens = CollectSignatureTokens(parsed.Segments);
        if (tokens.Count == 0)
            return string.Empty;

        return string.Join("|", tokens.OrderBy(v => v, StringComparer.Ordinal));
    }

    private static List<string> CollectSignatureTokens(IReadOnlyList<FormSegment> segments)
    {
        var tokens = new List<string>();
        foreach (var seg in segments)
        {
            switch (seg.Kind)
            {
                case FormSegmentKind.StringInterpolation:
                case FormSegmentKind.IntInterpolation:
                    tokens.Add(QuotedLiteralInPlaceholderRegex().Replace(seg.RawText, "\"\""));
                    break;
                case FormSegmentKind.Triple:
                    tokens.Add("%%%");
                    break;
                case FormSegmentKind.Conditional:
                {
                    string cond = seg.Condition ?? string.Empty;
                    string thenNested = seg.ThenSegments is { Count: > 0 }
                        ? string.Join(",", CollectSignatureTokens(seg.ThenSegments).OrderBy(v => v, StringComparer.Ordinal))
                        : string.Empty;
                    if (seg.ElseSegments != null)
                    {
                        string elseNested = seg.ElseSegments.Count > 0
                            ? string.Join(",", CollectSignatureTokens(seg.ElseSegments).OrderBy(v => v, StringComparer.Ordinal))
                            : string.Empty;
                        tokens.Add($@"\@{cond}?{thenNested}#{elseNested}\@");
                    }
                    else
                    {
                        tokens.Add($@"\@{cond}?{thenNested}\@");
                    }
                    break;
                }
            }
        }
        return tokens;
    }

    public static readonly IReadOnlySet<string> CoreIdentifierCsvTables = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "ABL", "TALENT", "MARK", "EXP", "PALAM", "TRAIN", "BASE", "MAXBASE",
        "JUEL", "SOURCE", "EQUIP", "TEQUIP", "STAIN", "ITEM",
        "FLAG", "CFLAG", "TFLAG", "TCVAR", "EX", "RELATION", "CSTR",
        "CDFLAG1", "CDFLAG2", "STRNAME", "TSTR", "SAVESTR",
        "GLOBAL", "GLOBALS", "DAY", "TIME", "MONEY"
    };

    public static bool IsCoreIdentifierCsvTable(string? tableOrFileStem) =>
        !string.IsNullOrWhiteSpace(tableOrFileStem) && CoreIdentifierCsvTables.Contains(tableOrFileStem.Trim());

    public static bool IsCharaCsvPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return false;
        string stem = Path.GetFileNameWithoutExtension(path);
        string norm = path.Replace('\\', '/');
        return stem.StartsWith("CHARA", StringComparison.OrdinalIgnoreCase) ||
               norm.Contains("/Chara/", StringComparison.OrdinalIgnoreCase);
    }

    public const int CoreSkeletonMaxDepth = 2;

    public static TranslationTier ClassifyTier(string relFile, bool isReachable, int? skeletonDepth = null)
    {
        string norm = relFile.Replace('\\', '/');
        if (!isReachable)
            return TranslationTier.L0_DeadOrNoise;

        if (norm.StartsWith("CSV/", StringComparison.OrdinalIgnoreCase))
        {
            return norm.EndsWith("Str.csv", StringComparison.OrdinalIgnoreCase) ||
                   norm.Contains("/Chara", StringComparison.OrdinalIgnoreCase)
                ? TranslationTier.L3_BulkContentAndKojo
                : TranslationTier.L1_CoreSkeleton;
        }

        if (norm.Contains("口上", StringComparison.Ordinal) ||
            norm.Contains("初期セット", StringComparison.Ordinal) ||
            norm.Contains("/KOJO", StringComparison.OrdinalIgnoreCase))
        {
            return TranslationTier.L3_BulkContentAndKojo;
        }

        if (norm.Contains("/DEBUG/", StringComparison.OrdinalIgnoreCase))
        {
            return TranslationTier.L2_ReachableGameplay;
        }

        if (skeletonDepth is int)
        {
            return TranslationTier.L1_CoreSkeleton;
        }

        return TranslationTier.L2_ReachableGameplay;
    }
}
