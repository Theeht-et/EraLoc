using System.Text.RegularExpressions;
using EraLoc.Core.Text;
using MinorShift.Emuera.Runtime.Script.Statements;
using MinorShift.Emuera.Runtime.Script.Statements.Expression;
using MinorShift.Emuera.Runtime.Script.Statements.Function;

namespace EraLoc.Emuera;

/// <summary>
/// ERB 函数调用图分析器：收集静态/动态调用边，计算可达函数集合与核心骨架深度（Opening + ShopLoop）。
/// </summary>
internal static partial class CallGraphAnalyzer
{
    private static readonly HashSet<string> EntryFunctions = new(StringComparer.OrdinalIgnoreCase)
    {
        "SYSTEM_TITLE", "EVENTFIRST", "EVENTLOAD", "EVENTSHOP", "SHOW_SHOP", "USERSHOP",
        "EVENTBUY", "SHOW_USERCOM", "USERCOM", "EVENTTRAIN", "EVENTCOM", "EVENTCOMEND",
        "EVENTTURNEND", "EVENTEND", "TITLE_LOADGAME", "SOURCE_CHECK"
    };

    private static readonly string[] EntryPrefixes = ["EVENT", "COM", "ABLUP", "SHOW_", "USER", "SYSTEM_"];

    private static readonly HashSet<string> OpeningSkeletonRoots = new(StringComparer.OrdinalIgnoreCase)
    {
        "SYSTEM_TITLE", "TITLE_LOADGAME", "EVENTFIRST", "EVENTLOAD"
    };

    private static readonly HashSet<string> ShopLoopSkeletonRoots = new(StringComparer.OrdinalIgnoreCase)
    {
        "SHOW_SHOP", "USERSHOP", "SHOW_USERCOM", "USERCOM", "SYSTEM_AUTOSAVE"
    };

    public const int MaxDynamicFanoutForSkeleton = 5;

    [GeneratedRegex(@"^(?:CALL|CALLFORM|JUMP|JUMPFORM|TRYCALL|TRYCALLFORM|TRYCCALL|TRYCCALLFORM|TRYJUMP|TRYJUMPFORM|CALLEVENT|CALLF|CALLFORMF)\s+([A-Za-z0-9_\u3000-\u9fff\uff00-\uffef]+)", RegexOptions.IgnoreCase)]
    private static partial Regex CallTargetRegex();

    [GeneratedRegex(@"^(?:CALLFORM|JUMPFORM|TRYCALLFORM|TRYCCALLFORM|TRYJUMPFORM|CALLFORMF)\s+([A-Za-z0-9_\u3000-\u9fff\uff00-\uffef]{3,})[{％%]", RegexOptions.IgnoreCase)]
    private static partial Regex DynamicCallPrefixRegex();

    public static void CollectCallTargets(InstructionLine instr, HashSet<string> targets, HashSet<string> dynamicPrefixes, string rawLine)
    {
        if (instr.Argument is SpCallArgment callArg)
        {
            if (callArg.CallFunc?.TopLabel != null)
                targets.Add(callArg.CallFunc.TopLabel.LabelName);
            else if (callArg.FuncnameTerm is SingleStrTerm sst)
                targets.Add(sst.Str);
        }
        else if (instr.Argument is SpCallFArgment callFArg)
        {
            if (callFArg.FuncnameTerm is SingleStrTerm sst)
                targets.Add(sst.Str);
        }

        if (instr.callList != null)
        {
            foreach (var sub in instr.callList)
            {
                if (sub.Argument is SpCallArgment subArg)
                {
                    if (subArg.CallFunc?.TopLabel != null)
                        targets.Add(subArg.CallFunc.TopLabel.LabelName);
                    else if (subArg.FuncnameTerm is SingleStrTerm sst)
                        targets.Add(sst.Str);
                }
            }
        }

        foreach (var expr in AstWalker.EnumerateArgumentExpressions(instr.Argument))
        {
            AstWalker.WalkExpression(expr, e =>
            {
                if (e is SuperUserDefinedMethodTerm udm)
                {
                    string? callee = udm.Call?.TopLabel?.LabelName;
                    if (!string.IsNullOrEmpty(callee))
                        targets.Add(callee);
                }
            });
        }

        if (!string.IsNullOrWhiteSpace(rawLine))
        {
            string trimmed = rawLine.Trim();
            var dm = DynamicCallPrefixRegex().Match(trimmed);
            if (dm.Success)
            {
                dynamicPrefixes.Add(dm.Groups[1].Value);
            }
            else
            {
                var cm = CallTargetRegex().Match(trimmed);
                if (cm.Success)
                    targets.Add(cm.Groups[1].Value);
            }
        }
    }

    public static HashSet<string> ComputeReachableFunctions(
        IEnumerable<string> allFuncs,
        Dictionary<string, HashSet<string>> callEdges,
        Func<string, bool>? extraRootPredicate = null,
        Dictionary<string, HashSet<string>>? dynamicCallPrefixes = null)
    {
        var funcSet = new HashSet<string>(allFuncs, StringComparer.OrdinalIgnoreCase);
        var reachable = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var queue = new Queue<string>();

        var prefixMatches = BuildDynamicPrefixMatches(funcSet, dynamicCallPrefixes);

        foreach (string fn in funcSet)
        {
            if (EntryFunctions.Contains(fn) ||
                EntryPrefixes.Any(p => fn.StartsWith(p, StringComparison.OrdinalIgnoreCase)) ||
                (extraRootPredicate?.Invoke(fn) ?? false))
            {
                reachable.Add(fn);
                queue.Enqueue(fn);
            }
        }

        while (queue.Count > 0)
        {
            string cur = queue.Dequeue();
            if (callEdges.TryGetValue(cur, out var targets))
            {
                foreach (string nxt in targets)
                {
                    if (funcSet.Contains(nxt) && reachable.Add(nxt))
                        queue.Enqueue(nxt);
                }
            }
            if (dynamicCallPrefixes != null && dynamicCallPrefixes.TryGetValue(cur, out var prefixes))
            {
                foreach (string p in prefixes)
                {
                    if (!prefixMatches.TryGetValue(p, out var matched)) continue;
                    foreach (string nxt in matched)
                    {
                        if (reachable.Add(nxt))
                            queue.Enqueue(nxt);
                    }
                }
            }
        }

        return reachable;
    }

    public static Dictionary<string, int> ComputeSkeletonDepths(
        IEnumerable<string> allFuncs,
        Dictionary<string, HashSet<string>> callEdges,
        Dictionary<string, HashSet<string>>? dynamicCallPrefixes = null,
        int maxDepth = EraTextUtils.CoreSkeletonMaxDepth,
        int maxDynamicFanout = MaxDynamicFanoutForSkeleton)
    {
        var funcSet = new HashSet<string>(allFuncs, StringComparer.OrdinalIgnoreCase);
        var depths = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var queue = new Queue<string>();

        var prefixMatches = BuildDynamicPrefixMatches(funcSet, dynamicCallPrefixes);

        // Phase 1: Full opening-flow closure (SYSTEM_TITLE / TITLE_LOADGAME / EVENTFIRST / EVENTLOAD)
        foreach (string fn in funcSet)
        {
            if (OpeningSkeletonRoots.Contains(fn) && depths.TryAdd(fn, 0))
                queue.Enqueue(fn);
        }

        while (queue.Count > 0)
        {
            string cur = queue.Dequeue();
            int curDepth = depths[cur];

            void TryEnqueueOpening(string nxt)
            {
                if (!funcSet.Contains(nxt)) return;
                if (ShopLoopSkeletonRoots.Contains(nxt))
                {
                    depths.TryAdd(nxt, 0);
                    return;
                }
                if (depths.TryAdd(nxt, curDepth + 1))
                    queue.Enqueue(nxt);
            }

            if (callEdges.TryGetValue(cur, out var targets))
            {
                foreach (string nxt in targets)
                    TryEnqueueOpening(nxt);
            }

            if (dynamicCallPrefixes != null && dynamicCallPrefixes.TryGetValue(cur, out var prefixes))
            {
                foreach (string p in prefixes)
                {
                    if (!prefixMatches.TryGetValue(p, out var matched)) continue;
                    if (matched.Count == 0 || matched.Count > maxDynamicFanout) continue;
                    foreach (string nxt in matched)
                        TryEnqueueOpening(nxt);
                }
            }
        }

        // Phase 2: Bounded BFS (maxDepth) from main shop/command loop roots (SHOW_SHOP, USERSHOP, etc.)
        var shopQueue = new Queue<(string Func, int ShopDepth)>();
        foreach (string fn in funcSet)
        {
            if (ShopLoopSkeletonRoots.Contains(fn))
            {
                depths.TryAdd(fn, 0);
                shopQueue.Enqueue((fn, 0));
            }
        }

        while (shopQueue.Count > 0)
        {
            var (cur, curShopDepth) = shopQueue.Dequeue();
            if (curShopDepth >= maxDepth) continue;

            if (callEdges.TryGetValue(cur, out var targets))
            {
                foreach (string nxt in targets)
                {
                    if (funcSet.Contains(nxt) && depths.TryAdd(nxt, curShopDepth + 1))
                        shopQueue.Enqueue((nxt, curShopDepth + 1));
                }
            }

            if (dynamicCallPrefixes != null && dynamicCallPrefixes.TryGetValue(cur, out var prefixes))
            {
                foreach (string p in prefixes)
                {
                    if (!prefixMatches.TryGetValue(p, out var matched)) continue;
                    if (matched.Count == 0 || matched.Count > maxDynamicFanout) continue;
                    foreach (string nxt in matched)
                    {
                        if (depths.TryAdd(nxt, curShopDepth + 1))
                            shopQueue.Enqueue((nxt, curShopDepth + 1));
                    }
                }
            }
        }

        return depths;
    }

    private static Dictionary<string, List<string>> BuildDynamicPrefixMatches(
        HashSet<string> funcSet,
        Dictionary<string, HashSet<string>>? dynamicCallPrefixes)
    {
        var prefixMatches = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        if (dynamicCallPrefixes == null)
            return prefixMatches;

        foreach (var prefixes in dynamicCallPrefixes.Values)
        {
            foreach (string p in prefixes)
                prefixMatches.TryAdd(p, new List<string>());
        }

        if (prefixMatches.Count > 0)
        {
            var uniquePrefixes = prefixMatches.Keys.ToArray();
            foreach (string fn in funcSet)
            {
                foreach (string p in uniquePrefixes)
                {
                    if (fn.StartsWith(p, StringComparison.OrdinalIgnoreCase))
                        prefixMatches[p].Add(fn);
                }
            }
        }

        return prefixMatches;
    }
}
