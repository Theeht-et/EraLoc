using System.Reflection;
using EraTrans.Core.Models;
using EraTrans.Store;

namespace EraTrans.Host.Translation;

public static class BuiltinGlossary
{
    private const string ResourceName = "EraTrans.Host.Assets.builtin_glossary.tsv";

    private static readonly Lazy<IReadOnlyDictionary<string, string>> _exactMap = new(LoadEmbeddedDictionary);

    public static IReadOnlyDictionary<string, string> ExactMap => _exactMap.Value;

    public static BuiltinGlossarySeedReport ApplyToStore(
        SqliteStore store,
        bool syncPendingCsv = true,
        bool syncPendingExact = true)
    {
        return store.SeedBuiltinGlossary(ExactMap, syncPendingCsv, syncPendingExact);
    }

    private static IReadOnlyDictionary<string, string> LoadEmbeddedDictionary()
    {
        var asm = Assembly.GetExecutingAssembly();
        using var stream = asm.GetManifestResourceStream(ResourceName)
            ?? throw new InvalidOperationException($"Missing embedded resource: {ResourceName}");
        using var reader = new StreamReader(stream);

        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        while (reader.ReadLine() is { } line)
        {
            if (string.IsNullOrWhiteSpace(line) || line.StartsWith('#'))
                continue;
            int tab = line.IndexOf('\t');
            if (tab <= 0 || tab >= line.Length - 1)
                continue;
            string orig = line[..tab].Trim();
            string trans = line[(tab + 1)..].Trim();
            if (!string.IsNullOrEmpty(orig) && !string.IsNullOrEmpty(trans))
                map.TryAdd(orig, trans);
        }

        return map;
    }
}
