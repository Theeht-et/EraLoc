using EraLoc.Core.Models;
using MinorShift.Emuera.Headless;

namespace EraLoc.Emuera;

/// <summary>
/// 局部无头探针分析器：
/// 对静态数据流未能定性（未决 CALL 或仅命中 STRCOUNT/STRFIND 软关键字的 UI 函数）
/// 注入唯一探针字符串并单函数拉起执行，若探针出现在 HeadlessConsole 输出或按钮中，
/// 则实锤该形参下标最终流向玩家屏幕，安全晋升为 SafeCall。
/// </summary>
internal static class HeadlessProbeAnalyzer
{
    public const int MaxProbeFunctions = 60;
    private const string ProbePrefix = "__ERALOC_PROBE_";
    private const string ProbeSuffix = "__";

    public static Dictionary<string, HashSet<int>> ProbeSafeCallArgs(
        string gameDirectory,
        IReadOnlyDictionary<string, HashSet<int>> probeCandidates,
        IReadOnlyDictionary<string, Dictionary<int, string>> formalParamNames,
        int maxFunctions = MaxProbeFunctions)
    {
        var verified = new Dictionary<string, HashSet<int>>(StringComparer.OrdinalIgnoreCase);
        if (probeCandidates.Count == 0 || string.IsNullOrWhiteSpace(gameDirectory) || !Directory.Exists(gameDirectory))
            return verified;

        var targets = probeCandidates
            .Where(kv => kv.Value.Count > 0)
            .OrderByDescending(kv => kv.Value.Count)
            .Take(maxFunctions)
            .ToList();

        if (targets.Count == 0)
            return verified;

        try
        {
            using var session = new HeadlessRuntimeSession();
            if (!session.Initialize(gameDirectory))
                return verified;

            foreach (var (funcName, argIndices) in targets)
            {
                formalParamNames.TryGetValue(funcName, out var idxToParam);
                var overrides = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
                var probeToArgIdx = new Dictionary<string, int>(StringComparer.Ordinal);

                // Populate integer params with 1L so conditional UI branches (e.g. IF ARG:0) activate
                for (int i = 0; i < 16; i++)
                    overrides[$"ARG:{i}"] = 1L;

                foreach (int idx in argIndices.OrderBy(i => i).Take(16))
                {
                    string paramKey = idxToParam != null && idxToParam.TryGetValue(idx, out string? pk)
                        ? pk
                        : $"ARGS:{idx}";

                    if (paramKey.Equals("ARG", StringComparison.OrdinalIgnoreCase) ||
                        paramKey.StartsWith("ARG:", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    string token = $"{ProbePrefix}{idx}{ProbeSuffix}";
                    overrides[paramKey] = token;
                    probeToArgIdx[token] = idx;
                }

                if (probeToArgIdx.Count == 0)
                    continue;

                try
                {
                    var res = session.CallFunction(
                        funcName,
                        inputs: ["0", "0", "0"],
                        localOverrides: overrides,
                        autoEnsureCharacter: true);

                    string combined = string.Join("\n", res.OutputLines)
                        + "\n"
                        + string.Join("\n", res.Buttons.Select(b => b.Text));

                    if (string.IsNullOrEmpty(combined))
                        continue;

                    foreach (var (token, argIdx) in probeToArgIdx)
                    {
                        if (combined.Contains(token, StringComparison.Ordinal))
                        {
                            if (!verified.TryGetValue(funcName, out var set))
                                verified[funcName] = set = [];
                            set.Add(argIdx);
                        }
                    }
                }
                catch
                {
                    // Single-function probe failure is non-fatal; keep static fallback
                }
            }
        }
        catch
        {
            // Headless init failure is non-fatal; keep static fallback
        }

        return verified;
    }
}
