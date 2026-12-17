using System.Text;
using EraLoc.Core.Text;
using MinorShift.Emuera.Runtime.Script.Statements;
using MinorShift.Emuera.Runtime.Script.Statements.Expression;

namespace EraLoc.Emuera;

/// <summary>
/// 基于 Emuera AST 控制流（FunctionCode / Argument / JumpTo）的分支栈裁剪器：
/// 1. 直接按 AST 指令类型与配对关系维护控制流栈，消除文本栈错位；
/// 2. 对冗长布尔条件做运算符边界瘦身，避免脚本噪音污染 IR；
/// 3. 对超深嵌套分支做中段守卫折叠（保留核心语境），并统一提供 PRINTDATA/STRDATA 块标签。
/// </summary>
internal sealed class AstBranchPruner
{
    public const int DefaultMaxConditionChars = int.MaxValue;
    public const int DefaultMaxBranchDepth = int.MaxValue;

    private enum FrameKind
    {
        IfBlock,
        SelectCase,
        CaseArm,
        Loop,
        TryCatch
    }

    private sealed record BranchFrame(FrameKind Kind, string Label, bool IsLoop = false);

    private readonly Stack<BranchFrame> _stack = new();
    private string? _pendingSif;
    private string? _currentLargeBlock;

    public string? CurrentLargeBlock => _currentLargeBlock;

    public bool TryProcessControlFlow(InstructionLine instr, string rawTrimmed, bool trackTopBlock)
    {
        var code = instr.FunctionCode;
        string cleanRaw = EraLineSpanScanner.StripInlineComment(rawTrimmed).Trim();

        switch (code)
        {
            case FunctionCode.SIF:
            {
                string cond = ExtractConditionSummary(instr, cleanRaw, "SIF");
                _pendingSif = string.IsNullOrEmpty(cond) ? "SIF" : $"SIF {cond}";
                return true;
            }

            case FunctionCode.IF:
            {
                _pendingSif = null;
                string cond = ExtractConditionSummary(instr, cleanRaw, "IF");
                string label = string.IsNullOrEmpty(cond) ? "IF" : $"IF {cond}";
                _stack.Push(new BranchFrame(FrameKind.IfBlock, label));
                if (trackTopBlock && _stack.Count == 1) _currentLargeBlock = label;
                return true;
            }

            case FunctionCode.ELSEIF:
            {
                _pendingSif = null;
                if (_stack.Count > 0 && _stack.Peek().Kind == FrameKind.IfBlock)
                    _stack.Pop();
                string cond = ExtractConditionSummary(instr, cleanRaw, "ELSEIF");
                string label = string.IsNullOrEmpty(cond) ? "ELSEIF" : $"ELSEIF {cond}";
                _stack.Push(new BranchFrame(FrameKind.IfBlock, label));
                if (trackTopBlock && _stack.Count == 1) _currentLargeBlock = label;
                return true;
            }

            case FunctionCode.ELSE:
            {
                _pendingSif = null;
                if (_stack.Count > 0 && _stack.Peek().Kind == FrameKind.IfBlock)
                    _stack.Pop();
                _stack.Push(new BranchFrame(FrameKind.IfBlock, "ELSE"));
                if (trackTopBlock && _stack.Count == 1) _currentLargeBlock = "ELSE";
                return true;
            }

            case FunctionCode.ENDIF:
            {
                _pendingSif = null;
                while (_stack.Count > 0)
                {
                    var popped = _stack.Pop();
                    if (popped.Kind == FrameKind.IfBlock) break;
                }
                if (trackTopBlock && _stack.Count == 0) _currentLargeBlock = null;
                return true;
            }

            case FunctionCode.SELECTCASE:
            {
                _pendingSif = null;
                string cond = ExtractConditionSummary(instr, cleanRaw, "SELECTCASE");
                string label = string.IsNullOrEmpty(cond) ? "SELECTCASE" : $"SELECTCASE {cond}";
                _stack.Push(new BranchFrame(FrameKind.SelectCase, label));
                if (trackTopBlock && _stack.Count == 1) _currentLargeBlock = label;
                return true;
            }

            case FunctionCode.CASE:
            {
                _pendingSif = null;
                if (_stack.Count > 0 && _stack.Peek().Kind == FrameKind.CaseArm)
                    _stack.Pop();
                string cond = ExtractCaseSummary(instr, cleanRaw);
                string label = string.IsNullOrEmpty(cond) ? "CASE" : $"CASE {cond}";
                _stack.Push(new BranchFrame(FrameKind.CaseArm, label));
                if (trackTopBlock) _currentLargeBlock = label;
                return true;
            }

            case FunctionCode.CASEELSE:
            {
                _pendingSif = null;
                if (_stack.Count > 0 && _stack.Peek().Kind == FrameKind.CaseArm)
                    _stack.Pop();
                _stack.Push(new BranchFrame(FrameKind.CaseArm, "CASEELSE"));
                if (trackTopBlock) _currentLargeBlock = "CASEELSE";
                return true;
            }

            case FunctionCode.ENDSELECT:
            {
                _pendingSif = null;
                while (_stack.Count > 0)
                {
                    var popped = _stack.Pop();
                    if (popped.Kind == FrameKind.SelectCase) break;
                }
                if (trackTopBlock && _stack.Count == 0) _currentLargeBlock = null;
                return true;
            }

            case FunctionCode.FOR:
            {
                _pendingSif = null;
                string loopVar = ExtractForSummary(instr, cleanRaw);
                string label = string.IsNullOrEmpty(loopVar) ? "FOR" : $"FOR {loopVar}";
                _stack.Push(new BranchFrame(FrameKind.Loop, label, IsLoop: true));
                return true;
            }

            case FunctionCode.REPEAT:
            {
                _pendingSif = null;
                _stack.Push(new BranchFrame(FrameKind.Loop, "REPEAT", IsLoop: true));
                return true;
            }

            case FunctionCode.WHILE:
            {
                _pendingSif = null;
                string cond = ExtractConditionSummary(instr, cleanRaw, "WHILE");
                string label = string.IsNullOrEmpty(cond) ? "WHILE" : $"WHILE {cond}";
                _stack.Push(new BranchFrame(FrameKind.Loop, label, IsLoop: true));
                return true;
            }

            case FunctionCode.DO:
            {
                _pendingSif = null;
                _stack.Push(new BranchFrame(FrameKind.Loop, "DO", IsLoop: true));
                return true;
            }

            case FunctionCode.NEXT:
            case FunctionCode.REND:
            case FunctionCode.WEND:
            case FunctionCode.LOOP:
            {
                _pendingSif = null;
                while (_stack.Count > 0)
                {
                    var popped = _stack.Pop();
                    if (popped.Kind == FrameKind.Loop) break;
                }
                return true;
            }

            case FunctionCode.TRYCCALL:
            case FunctionCode.TRYCCALLFORM:
            case FunctionCode.TRYCJUMP:
            case FunctionCode.TRYCJUMPFORM:
            case FunctionCode.TRYCGOTO:
            case FunctionCode.TRYCGOTOFORM:
            {
                _pendingSif = null;
                // Only track TRYCCALL if JumpToEndCatch is present; CATCH pops/replaces it.
                return false;
            }

            case FunctionCode.CATCH:
            {
                _pendingSif = null;
                _stack.Push(new BranchFrame(FrameKind.TryCatch, "TRYC CATCH"));
                return true;
            }

            case FunctionCode.ENDCATCH:
            {
                _pendingSif = null;
                while (_stack.Count > 0)
                {
                    var popped = _stack.Pop();
                    if (popped.Kind == FrameKind.TryCatch) break;
                }
                return true;
            }

            default:
                return false;
        }
    }

    public IReadOnlyList<string> ConsumeBranchPath(int maxDepth = DefaultMaxBranchDepth)
    {
        var items = new List<string>(_stack.Count + 1);
        foreach (var frame in _stack.Reverse())
        {
            items.Add(frame.Label);
        }
        if (!string.IsNullOrEmpty(_pendingSif))
        {
            items.Add(_pendingSif);
            _pendingSif = null;
        }

        if (items.Count <= maxDepth)
            return items;

        // Collapse middle pure-guard conditions: keep outermost context + innermost (maxDepth - 1) conditions
        var pruned = new List<string>(maxDepth) { items[0] };
        int tailStart = items.Count - (maxDepth - 1);
        for (int i = tailStart; i < items.Count; i++)
        {
            pruned.Add(items[i]);
        }
        return pruned;
    }

    public void ClearPendingSif() => _pendingSif = null;

    internal static string ExtractConditionSummary(InstructionLine instr, string cleanRaw, string keyword, int maxLen = DefaultMaxConditionChars)
    {
        string body = StripLeadingKeyword(cleanRaw, keyword);
        if (string.IsNullOrEmpty(body) && instr.Argument is ExpressionArgument exprArg && exprArg.Term != null)
        {
            body = exprArg.Term.ToString() ?? string.Empty;
        }
        return ThinExpressionText(body, maxLen);
    }

    internal static string ExtractCaseSummary(InstructionLine instr, string cleanRaw, int maxLen = DefaultMaxConditionChars)
    {
        string body = StripLeadingKeyword(cleanRaw, "CASE");
        if (string.IsNullOrEmpty(body) && instr.Argument is CaseArgument caseArg && caseArg.CaseExps != null)
        {
            body = string.Join(", ", caseArg.CaseExps.Select(c => c.ToString()));
        }
        return ThinExpressionText(body, maxLen);
    }

    internal static string ExtractForSummary(InstructionLine instr, string cleanRaw)
    {
        if (instr.Argument is SpForNextArgment forArg && forArg.Cnt != null)
        {
            string? v = forArg.Cnt.Identifier?.Name;
            if (!string.IsNullOrEmpty(v))
                return v;
        }
        string body = StripLeadingKeyword(cleanRaw, "FOR");
        int comma = body.IndexOf(',');
        string varPart = (comma >= 0 ? body[..comma] : body).Trim();
        return ThinExpressionText(varPart, maxLen: int.MaxValue);
    }

    internal static string ThinExpressionText(string expr, int maxLen = DefaultMaxConditionChars)
    {
        if (string.IsNullOrWhiteSpace(expr))
            return string.Empty;

        string normalized = CollapseWhitespace(expr.Trim());
        if (normalized.Length >= 2 && normalized[0] == '(' && normalized[^1] == ')' && AreOuterParensMatching(normalized))
        {
            normalized = normalized[1..^1].Trim();
        }

        if (maxLen == int.MaxValue || normalized.Length <= maxLen)
            return normalized;

        // Split by top-level && / || / , so we never cut inside an identifier or quoted literal
        var clauses = SplitTopLevelLogicalClauses(normalized);
        if (clauses.Count > 1)
        {
            var sb = new StringBuilder();
            for (int i = 0; i < clauses.Count; i++)
            {
                string part = clauses[i];
                if (i == 0)
                {
                    if (part.Length > maxLen - 4)
                        return SafeTruncate(part, maxLen);
                    sb.Append(part);
                }
                else
                {
                    if (sb.Length + 1 + part.Length + 4 > maxLen)
                    {
                        sb.Append(" ...");
                        return sb.ToString();
                    }
                    sb.Append(' ').Append(part);
                }
            }
            return sb.ToString();
        }

        return SafeTruncate(normalized, maxLen);
    }

    private static string StripLeadingKeyword(string cleanRaw, string keyword)
    {
        if (cleanRaw.StartsWith(keyword, StringComparison.OrdinalIgnoreCase))
        {
            return cleanRaw[keyword.Length..].TrimStart();
        }
        return cleanRaw;
    }

    private static string CollapseWhitespace(string s)
    {
        var sb = new StringBuilder(s.Length);
        bool inQuotes = false;
        bool prevSpace = false;
        foreach (char c in s)
        {
            if (c == '"')
            {
                inQuotes = !inQuotes;
                sb.Append(c);
                prevSpace = false;
                continue;
            }
            if (!inQuotes && char.IsWhiteSpace(c))
            {
                if (!prevSpace)
                {
                    sb.Append(' ');
                    prevSpace = true;
                }
                continue;
            }
            sb.Append(c);
            prevSpace = false;
        }
        return sb.ToString();
    }

    private static bool AreOuterParensMatching(string s)
    {
        int depth = 0;
        bool inQuotes = false;
        for (int i = 0; i < s.Length; i++)
        {
            char c = s[i];
            if (c == '"') { inQuotes = !inQuotes; continue; }
            if (inQuotes) continue;
            if (c == '(') depth++;
            else if (c == ')')
            {
                depth--;
                if (depth == 0 && i < s.Length - 1)
                    return false;
            }
        }
        return depth == 0;
    }

    private static List<string> SplitTopLevelLogicalClauses(string s)
    {
        var result = new List<string>();
        int depth = 0;
        bool inQuotes = false;
        int start = 0;

        for (int i = 0; i < s.Length; i++)
        {
            char c = s[i];
            if (c == '"') { inQuotes = !inQuotes; continue; }
            if (inQuotes) continue;
            if (c == '(') { depth++; continue; }
            if (c == ')') { if (depth > 0) depth--; continue; }

            if (depth == 0 && i + 1 < s.Length && ((c == '&' && s[i + 1] == '&') || (c == '|' && s[i + 1] == '|')))
            {
                string left = s[start..i].Trim();
                if (!string.IsNullOrEmpty(left))
                    result.Add(left);
                start = i;
                i++; // skip second char of && / ||
            }
        }

        string tail = s[start..].Trim();
        if (!string.IsNullOrEmpty(tail))
            result.Add(tail);
        return result;
    }

    private static string SafeTruncate(string s, int maxLen)
    {
        if (s.Length <= maxLen) return s;
        int cut = Math.Max(1, maxLen - 3);
        // Back up to whitespace or operator boundary if reasonably close
        for (int i = cut; i >= Math.Max(1, cut - 12); i--)
        {
            if (s[i] is ' ' or '&' or '|' or ',' or '=' or '<' or '>')
            {
                cut = i;
                break;
            }
        }
        return s[..cut].TrimEnd() + "...";
    }
}
