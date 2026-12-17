using MinorShift.Emuera.Analysis;
using MinorShift.Emuera.Runtime.Script.Data;
using MinorShift.Emuera.Runtime.Utils;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using EraLoc.Core.Models;
using EraLoc.Core.Text;
using MinorShift.Emuera.Headless;
using MinorShift.Emuera.Runtime.Script.Statements;

namespace EraLoc.Emuera;

/// <summary>
/// Launcher-AST-driven Minimal ERB Skeleton builder.
/// Uses Emuera.Core's real FunctionLabelLine -> InstructionLine AST to construct
/// paired control-flow blocks (IF/ELSEIF/ELSE/ENDIF, SELECTCASE/CASE/ENDSELECT,
/// TRYC*/CATCH/ENDCATCH, PRINTDATA/ENDDATA, FOR/NEXT, etc.), prunes blocks with
/// zero pending items, and emits a clean, lossless minimal ERB skeleton with short IDs.
/// </summary>
public static partial class AstSkeletonBuilder
{
    public sealed record SkeletonPendingItem(
        string Hash,
        string Original,
        string CommandKind,
        string RelFile,
        string FuncName,
        int LineNo);

    private enum BlockKind
    {
        Root,
        If,
        SelectCase,
        Loop,
        TryCatch,
        Data
    }

    private sealed class ArmNode
    {
        public string Header { get; set; } = string.Empty;
        public List<AstNode> Children { get; } = [];
        public bool HasPending { get; set; }
    }

    private abstract class AstNode
    {
        public bool HasPending { get; set; }
    }

    private sealed class BlockNode : AstNode
    {
        public BlockKind Kind { get; init; }
        public List<ArmNode> Arms { get; } = [];
        public string Footer { get; set; } = string.Empty;
    }

    private sealed class SifNode : AstNode
    {
        public string Header { get; init; } = string.Empty;
        public List<AstNode> Children { get; } = [];
    }

    private sealed class ItemNode : AstNode
    {
        public required SkeletonPendingItem Item { get; init; }
    }

    private sealed class AliasNoteNode : AstNode
    {
        public required string VarName { get; init; }
        public required string RawAssign { get; init; }
    }

    private static readonly HashSet<string> InlinePrintKinds = new(StringComparer.OrdinalIgnoreCase)
    {
        "PRINT", "PRINTFORM", "PRINTS", "PRINTFORMS", "PRINTV",
        "PRINTK", "PRINTFORMK", "PRINTD", "PRINTFORMD",
        "PRINTSINGLE", "PRINTSINGLEFORM", "PRINTSINGLES", "PRINTSINGLEFORMS",
        "PRINTPLAIN", "PRINTPLAINFORM", "PRINTC", "PRINTBUTTON", "PRINTBUTTONC",
        "REUSELASTLINE"
    };

    private static readonly HashSet<string> TerminatingPrintKinds = new(StringComparer.OrdinalIgnoreCase)
    {
        "PRINTL", "PRINTW", "PRINTN",
        "PRINTFORML", "PRINTFORMW", "PRINTFORMN",
        "PRINTSL", "PRINTSW", "PRINTFORMSL", "PRINTFORMSW",
        "PRINTKL", "PRINTKW", "PRINTDL", "PRINTDW",
        "PRINTFORMKL", "PRINTFORMKW", "PRINTFORMDL", "PRINTFORMDW",
        "PRINTLC", "PRINTBUTTONLC", "HTML_PRINT"
    };

    [GeneratedRegex(@"\\@.+?\?.+?#.*?\\@")]
    private static partial Regex TernaryExprRegex();

    [GeneratedRegex(@"^(LOCAL|LOCALS|ARG|ARGS)(:\d+)?\s*'?\s*=")]
    private static partial Regex LocalAssignRegex();

    public static Dictionary<string, (string SkeletonText, Dictionary<string, string> IdMap)> BuildByFile(
        string gameDirectory,
        IReadOnlyList<SkeletonPendingItem> pendingItems,
        IReadOnlyDictionary<string, IReadOnlyList<GlossaryHint>>? glossaryByFile = null)
    {
        var result = new Dictionary<string, (string, Dictionary<string, string>)>(StringComparer.OrdinalIgnoreCase);
        if (pendingItems.Count == 0)
            return result;

        var pendingByFileLine = new Dictionary<(string RelFile, int LineNo), List<SkeletonPendingItem>>();
        var targetFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var it in pendingItems)
        {
            string rel = it.RelFile.Replace('\\', '/').TrimStart('/');
            targetFiles.Add(rel);
            var key = (rel, it.LineNo);
            if (!pendingByFileLine.TryGetValue(key, out var list))
                pendingByFileLine[key] = list = [];
            list.Add(it);
        }

        string erbRoot = Path.Combine(gameDirectory, "ERB");
        var fileLinesCache = new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase);

        string[] GetLines(string fullPath)
        {
            if (fileLinesCache.TryGetValue(fullPath, out var cached))
                return cached;
            string[] lines = File.Exists(fullPath) ? File.ReadAllLines(fullPath) : [];
            fileLinesCache[fullPath] = lines;
            return lines;
        }

        string ResolveErbFullPath(ScriptPosition? pos)
        {
            if (pos == null || string.IsNullOrWhiteSpace(pos.Value.Filename))
                return string.Empty;
            string fname = pos.Value.Filename.Replace('\\', '/');
            if (Path.IsPathRooted(fname) && File.Exists(fname))
                return fname;
            string trimmed = fname.TrimStart('/');
            if (trimmed.StartsWith("ERB/", StringComparison.OrdinalIgnoreCase))
                trimmed = trimmed[4..];
            string fullPath = Path.Combine(erbRoot, trimmed);
            if (!File.Exists(fullPath))
                fullPath = EraTextUtils.ResolveCaseInsensitivePath(erbRoot, trimmed);
            return fullPath;
        }

        string GetRawLine(ScriptPosition? pos)
        {
            if (pos == null || pos.Value.LineNo <= 0)
                return string.Empty;
            string fullPath = ResolveErbFullPath(pos);
            if (string.IsNullOrEmpty(fullPath))
                return string.Empty;
            var lines = GetLines(fullPath);
            int lineNo = pos.Value.LineNo;
            int idx = lineNo - 1;
            if (idx < 0 || idx >= lines.Length)
                return string.Empty;
            string raw = lines[idx];
            if (EraLineSpanScanner.StripInlineComment(raw).Trim() == "}")
            {
                var (startLine, endLine) = AstWalker.ResolveBraceContinuationRange(lines, lineNo);
                if (startLine < endLine)
                {
                    var parts = new List<string>();
                    for (int ln = startLine; ln <= endLine; ln++)
                    {
                        string part = EraLineSpanScanner.StripInlineComment(lines[ln - 1]).Trim();
                        if (part is "{" or "}" or "")
                            continue;
                        parts.Add(part);
                    }
                    if (parts.Count > 0)
                        return string.Join(' ', parts);
                }
            }
            return raw;
        }

        string GetRelFile(ScriptPosition? pos)
        {
            string fullPath = ResolveErbFullPath(pos);
            if (string.IsNullOrEmpty(fullPath))
                return string.Empty;
            return Path.GetRelativePath(gameDirectory, fullPath).Replace('\\', '/');
        }

        bool hasErbTargets = targetFiles.Any(f => f.EndsWith(".ERB", StringComparison.OrdinalIgnoreCase));
        if (hasErbTargets && !string.IsNullOrWhiteSpace(gameDirectory) && Directory.Exists(gameDirectory))
        EmueraAnalyzer.AnalyzeAndInspect(gameDirectory, (_, _, labelDic, _) =>
        {
            if (labelDic == null)
                return;

            var labelsByFile = new Dictionary<string, List<FunctionLabelLine>>(StringComparer.OrdinalIgnoreCase);
            foreach (var label in labelDic.GetAllLabels(false))
            {
                string rel = GetRelFile(label.Position);
                if (string.IsNullOrEmpty(rel) || !targetFiles.Contains(rel))
                    continue;
                if (!labelsByFile.TryGetValue(rel, out var list))
                    labelsByFile[rel] = list = [];
                list.Add(label);
            }

            foreach (var (relFile, labels) in labelsByFile.OrderBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase))
            {
                labels.Sort((a, b) => (a.Position?.LineNo ?? 0).CompareTo(b.Position?.LineNo ?? 0));
                var sb = new StringBuilder();
                var idMap = new Dictionary<string, string>(StringComparer.Ordinal);
                var usedTags = new HashSet<string>(StringComparer.Ordinal);
                var bodySb = new StringBuilder();
                int nextId = 0;

                // Collect all originals in this file for glossary + alias filtering
                var filePending = pendingItems.Where(p => string.Equals(p.RelFile.Replace('\\', '/').TrimStart('/'), relFile, StringComparison.OrdinalIgnoreCase)).ToList();
                string allOrig = string.Join('\n', filePending.Select(p => p.Original));

                foreach (var label in labels)
                {
                    var rootBlock = BuildFunctionTree(label, relFile, pendingByFileLine, GetRawLine);
                    MarkActive(rootBlock);
                    if (!rootBlock.HasPending)
                        continue;

                    string funcSig = EraLineSpanScanner.StripInlineComment(GetRawLine(label.Position)).Trim();
                    if (string.IsNullOrEmpty(funcSig))
                        funcSig = $"@{label.LabelName}";
                    bodySb.AppendLine(funcSig);

                    EmitArmChildren(bodySb, rootBlock.Arms[0].Children, indentLevel: 1, idMap, usedTags, ref nextId, allOrig);
                    bodySb.AppendLine();
                }

                // Header + dynamic rules
                sb.AppendLine($"# {relFile}");
                var tagNotes = new List<string>();
                if (usedTags.Contains("BTN")) tagNotes.Add("[BTN]=button");
                if (usedTags.Contains("ARG")) tagNotes.Add("[ARG]=call arg");
                if (usedTags.Contains("RET")) tagNotes.Add("[RET]=return");
                if (usedTags.Contains("RAND")) tagNotes.Add("[RAND]=random");
                if (usedTags.Contains("LINE")) tagNotes.Add("[LINE]=same line");
                if (usedTags.Contains("HTML")) tagNotes.Add("[HTML]=html");
                if (usedTags.Contains("TERN")) tagNotes.Add("[TERN]=ternary");
                string tagLegend = tagNotes.Count > 0 ? " Tags: " + string.Join(", ", tagNotes) + "." : "";
                sb.AppendLine($"# RULES: Return {{\"ID\":\"zh\"}} plain text (no outer quotes/\\\" escapes, preserve leading/trailing spaces). Keep %var%, {{...}}, RIGHT/LEFT, \\s/\\S/\\t/\\n, button prefixes ([n], 11[...]) intact; DO translate Japanese literals inside %\"...\"% and \\@...?A#B\\@.{tagLegend}");

                if (glossaryByFile != null && glossaryByFile.TryGetValue(relFile, out var hints) && hints.Count > 0)
                {
                    var matched = new List<string>();
                    var seen = new HashSet<string>(StringComparer.Ordinal);
                    foreach (var g in hints)
                    {
                        if (!string.IsNullOrWhiteSpace(g.Translation) && g.Original.Length >= 2 &&
                            allOrig.Contains(g.Original, StringComparison.Ordinal) && seen.Add(g.Original))
                        {
                            matched.Add($"{g.Original}={g.Translation}");
                        }
                    }
                    if (matched.Count > 0)
                    {
                        string termLine = "[TERM] " + string.Join(" | ", matched);
                        if (termLine.Length > 320)
                            termLine = termLine[..320];
                        sb.AppendLine(termLine);
                    }
                }

                sb.Append(bodySb);
                result[relFile] = (sb.ToString().TrimEnd() + "\n", idMap);
            }
        });

        // Fallback for non-function files (e.g. .ERH headers, .CSV, etc.) not covered by labelDic
        foreach (string relFile in targetFiles.OrderBy(f => f, StringComparer.OrdinalIgnoreCase))
        {
            if (result.ContainsKey(relFile))
                continue;

            var filePending = pendingItems
                .Where(p => string.Equals(p.RelFile.Replace('\\', '/').TrimStart('/'), relFile, StringComparison.OrdinalIgnoreCase))
                .OrderBy(p => p.LineNo)
                .ToList();
            if (filePending.Count == 0)
                continue;

            var sb = new StringBuilder();
            var idMap = new Dictionary<string, string>(StringComparer.Ordinal);
            var usedTags = new HashSet<string>(StringComparer.Ordinal);
            var bodySb = new StringBuilder();
            int nextId = 0;
            string allOrig = string.Join('\n', filePending.Select(p => p.Original));

            foreach (var it in filePending)
            {
                string sid = EncodeShortId(nextId++);
                idMap[sid] = it.Hash;
                string tags = BuildTags(it.CommandKind ?? string.Empty, it.Original, usedTags);
                string quoted = JsonSerializer.Serialize(it.Original, new JsonSerializerOptions
                {
                    Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
                });
                bodySb.Append('[').Append(sid).Append(']').Append(tags).Append(' ').AppendLine(quoted);
            }

            sb.AppendLine($"# {relFile}");
            sb.AppendLine($"# RULES: Return {{\"ID\":\"zh\"}} plain text (no outer quotes/\\\" escapes, preserve leading/trailing spaces). Keep %var%, {{...}}, RIGHT/LEFT, \\s/\\S/\\t/\\n, button prefixes ([n], 11[...]) intact; DO translate Japanese literals inside %\"...\"% and \\@...?A#B\\@.");
            if (glossaryByFile != null && glossaryByFile.TryGetValue(relFile, out var hints) && hints.Count > 0)
            {
                var matched = new List<string>();
                var seen = new HashSet<string>(StringComparer.Ordinal);
                foreach (var g in hints)
                {
                    if (!string.IsNullOrWhiteSpace(g.Translation) && g.Original.Length >= 2 &&
                        allOrig.Contains(g.Original, StringComparison.Ordinal) && seen.Add(g.Original))
                    {
                        matched.Add($"{g.Original}={g.Translation}");
                    }
                }
                if (matched.Count > 0)
                {
                    string termLine = "[TERM] " + string.Join(" | ", matched);
                    if (termLine.Length > 320)
                        termLine = termLine[..320];
                    sb.AppendLine(termLine);
                }
            }
            sb.Append(bodySb);
            result[relFile] = (sb.ToString().TrimEnd() + "\n", idMap);
        }

        return result;
    }

    private static BlockNode BuildFunctionTree(
        FunctionLabelLine label,
        string relFile,
        Dictionary<(string RelFile, int LineNo), List<SkeletonPendingItem>> pendingByFileLine,
        Func<ScriptPosition?, string> getRawLine)
    {
        var root = new BlockNode { Kind = BlockKind.Root };
        root.Arms.Add(new ArmNode { Header = $"@{label.LabelName}" });

        var blockStack = new Stack<BlockNode>();
        blockStack.Push(root);
        SifNode? pendingSif = null;

        void AddToCurrentArm(AstNode node)
        {
            if (pendingSif != null)
            {
                pendingSif.Children.Add(node);
                blockStack.Peek().Arms[^1].Children.Add(pendingSif);
                pendingSif = null;
            }
            else
            {
                blockStack.Peek().Arms[^1].Children.Add(node);
            }
        }

        for (LogicalLine? cur = label.NextLine; cur != null && cur is not FunctionLabelLine; cur = cur.NextLine)
        {
            if (cur is not InstructionLine instr || instr.Position == null)
                continue;

            int lineNo = instr.Position.Value.LineNo;
            string rawClean = EraLineSpanScanner.StripInlineComment(getRawLine(instr.Position)).Trim();
            var code = instr.FunctionCode;

            switch (code)
            {
                case FunctionCode.SIF:
                    pendingSif = new SifNode { Header = rawClean };
                    continue;

                case FunctionCode.IF:
                {
                    pendingSif = null;
                    var blk = new BlockNode { Kind = BlockKind.If, Footer = "ENDIF" };
                    blk.Arms.Add(new ArmNode { Header = rawClean });
                    blockStack.Peek().Arms[^1].Children.Add(blk);
                    blockStack.Push(blk);
                    continue;
                }

                case FunctionCode.ELSEIF:
                {
                    pendingSif = null;
                    if (blockStack.Count > 1 && blockStack.Peek().Kind == BlockKind.If)
                        blockStack.Peek().Arms.Add(new ArmNode { Header = rawClean });
                    continue;
                }

                case FunctionCode.ELSE:
                {
                    pendingSif = null;
                    if (blockStack.Count > 1 && blockStack.Peek().Kind == BlockKind.If)
                        blockStack.Peek().Arms.Add(new ArmNode { Header = "ELSE" });
                    continue;
                }

                case FunctionCode.ENDIF:
                {
                    pendingSif = null;
                    while (blockStack.Count > 1)
                    {
                        var top = blockStack.Pop();
                        if (top.Kind == BlockKind.If) break;
                    }
                    continue;
                }

                case FunctionCode.SELECTCASE:
                {
                    pendingSif = null;
                    var blk = new BlockNode { Kind = BlockKind.SelectCase, Footer = "ENDSELECT" };
                    blk.Arms.Add(new ArmNode { Header = rawClean });
                    blockStack.Peek().Arms[^1].Children.Add(blk);
                    blockStack.Push(blk);
                    continue;
                }

                case FunctionCode.CASE:
                case FunctionCode.CASEELSE:
                {
                    pendingSif = null;
                    if (blockStack.Count > 1 && blockStack.Peek().Kind == BlockKind.SelectCase)
                    {
                        // If first arm is the SELECTCASE header with no items yet, keep it as arm[0] and add CASE arms
                        blockStack.Peek().Arms.Add(new ArmNode { Header = rawClean });
                    }
                    continue;
                }

                case FunctionCode.ENDSELECT:
                {
                    pendingSif = null;
                    while (blockStack.Count > 1)
                    {
                        var top = blockStack.Pop();
                        if (top.Kind == BlockKind.SelectCase) break;
                    }
                    continue;
                }

                case FunctionCode.FOR:
                case FunctionCode.REPEAT:
                case FunctionCode.WHILE:
                case FunctionCode.DO:
                {
                    pendingSif = null;
                    string footer = code switch
                    {
                        FunctionCode.FOR => "NEXT",
                        FunctionCode.REPEAT => "REND",
                        FunctionCode.WHILE => "WEND",
                        _ => "LOOP"
                    };
                    var blk = new BlockNode { Kind = BlockKind.Loop, Footer = footer };
                    blk.Arms.Add(new ArmNode { Header = rawClean });
                    blockStack.Peek().Arms[^1].Children.Add(blk);
                    blockStack.Push(blk);
                    continue;
                }

                case FunctionCode.NEXT:
                case FunctionCode.REND:
                case FunctionCode.WEND:
                case FunctionCode.LOOP:
                {
                    pendingSif = null;
                    while (blockStack.Count > 1)
                    {
                        var top = blockStack.Pop();
                        if (top.Kind == BlockKind.Loop) break;
                    }
                    continue;
                }

                case FunctionCode.TRYCCALL:
                case FunctionCode.TRYCCALLFORM:
                case FunctionCode.TRYCJUMP:
                case FunctionCode.TRYCJUMPFORM:
                case FunctionCode.TRYCGOTO:
                case FunctionCode.TRYCGOTOFORM:
                {
                    pendingSif = null;
                    var blk = new BlockNode { Kind = BlockKind.TryCatch, Footer = "ENDCATCH" };
                    blk.Arms.Add(new ArmNode { Header = rawClean });
                    blockStack.Peek().Arms[^1].Children.Add(blk);
                    blockStack.Push(blk);
                    continue;
                }

                case FunctionCode.CATCH:
                {
                    pendingSif = null;
                    if (blockStack.Count > 1 && blockStack.Peek().Kind == BlockKind.TryCatch)
                        blockStack.Peek().Arms.Add(new ArmNode { Header = "CATCH" });
                    continue;
                }

                case FunctionCode.ENDCATCH:
                {
                    pendingSif = null;
                    while (blockStack.Count > 1)
                    {
                        var top = blockStack.Pop();
                        if (top.Kind == BlockKind.TryCatch) break;
                    }
                    continue;
                }

                case FunctionCode.PRINTDATA:
                case FunctionCode.PRINTDATAL:
                case FunctionCode.PRINTDATAW:
                case FunctionCode.PRINTDATAK:
                case FunctionCode.PRINTDATAKL:
                case FunctionCode.PRINTDATAKW:
                case FunctionCode.PRINTDATAD:
                case FunctionCode.PRINTDATADL:
                case FunctionCode.PRINTDATADW:
                case FunctionCode.STRDATA:
                {
                    pendingSif = null;
                    var blk = new BlockNode { Kind = BlockKind.Data, Footer = "ENDDATA" };
                    blk.Arms.Add(new ArmNode { Header = rawClean });
                    blockStack.Peek().Arms[^1].Children.Add(blk);
                    blockStack.Push(blk);
                    continue;
                }

                case FunctionCode.ENDDATA:
                {
                    pendingSif = null;
                    while (blockStack.Count > 1)
                    {
                        var top = blockStack.Pop();
                        if (top.Kind == BlockKind.Data) break;
                    }
                    continue;
                }
            }

            if (pendingByFileLine.TryGetValue((relFile, lineNo), out var itemsAtLine))
            {
                foreach (var it in itemsAtLine)
                {
                    AddToCurrentArm(new ItemNode { Item = it });
                }
            }
            else if (!string.IsNullOrEmpty(rawClean) && LocalAssignRegex().IsMatch(rawClean))
            {
                // Lightweight local variable assignment note (only emitted if referenced by a pending item in the file)
                int eq = rawClean.IndexOf('=');
                if (eq > 0)
                {
                    string lhs = rawClean[..eq].Trim().TrimEnd('\'').Trim();
                    AddToCurrentArm(new AliasNoteNode { VarName = lhs, RawAssign = rawClean });
                }
            }
            else
            {
                pendingSif = null;
            }
        }

        return root;
    }

    private static bool MarkActive(AstNode node)
    {
        switch (node)
        {
            case ItemNode:
                node.HasPending = true;
                return true;

            case AliasNoteNode:
                node.HasPending = false;
                return false;

            case SifNode sif:
                bool sActive = false;
                foreach (var c in sif.Children)
                    if (MarkActive(c)) sActive = true;
                sif.HasPending = sActive;
                return sActive;

            case BlockNode blk:
                bool bActive = false;
                foreach (var arm in blk.Arms)
                {
                    bool aActive = false;
                    foreach (var c in arm.Children)
                        if (MarkActive(c)) aActive = true;
                    arm.HasPending = aActive;
                    if (aActive) bActive = true;
                }
                blk.HasPending = bActive;
                return bActive;

            default:
                return false;
        }
    }

    private static void EmitArmChildren(
        StringBuilder sb,
        List<AstNode> children,
        int indentLevel,
        Dictionary<string, string> idMap,
        HashSet<string> usedTags,
        ref int nextId,
        string allOrig)
    {
        bool inConcat = false;
        string indent = new string(' ', indentLevel * 2);

        for (int i = 0; i < children.Count; i++)
        {
            var node = children[i];
            if (node is AliasNoteNode alias)
            {
                // Only emit local alias note if this variable name is actually referenced in pending items
                if (allOrig.Contains(alias.VarName, StringComparison.Ordinal))
                {
                    sb.Append(indent).Append("// ").AppendLine(alias.RawAssign);
                }
                continue;
            }

            if (!node.HasPending)
                continue;

            if (node is ItemNode itemNode)
            {
                var it = itemNode.Item;
                string cmd = it.CommandKind ?? string.Empty;
                bool isInline = InlinePrintKinds.Contains(cmd);
                bool isTerm = TerminatingPrintKinds.Contains(cmd);
                bool nextCont = isInline && i + 1 < children.Count && children[i + 1] is ItemNode nxt &&
                                (InlinePrintKinds.Contains(nxt.Item.CommandKind ?? string.Empty) ||
                                 TerminatingPrintKinds.Contains(nxt.Item.CommandKind ?? string.Empty));

                if (!inConcat && isInline && nextCont)
                {
                    sb.Append(indent).AppendLine("[LINE]");
                    usedTags.Add("LINE");
                    inConcat = true;
                }

                string sid = EncodeShortId(nextId++);
                idMap[sid] = it.Hash;
                string tags = BuildTags(cmd, it.Original, usedTags);
                string quoted = JsonSerializer.Serialize(it.Original, new JsonSerializerOptions
                {
                    Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
                });
                sb.Append(indent);
                if (inConcat) sb.Append("  ");
                sb.Append('[').Append(sid).Append(']').Append(tags).Append(' ').AppendLine(quoted);

                if (inConcat && (isTerm || !isInline || !nextCont))
                {
                    sb.Append(indent).AppendLine("[/LINE]");
                    inConcat = false;
                }
                continue;
            }

            if (inConcat)
            {
                sb.Append(indent).AppendLine("[/LINE]");
                inConcat = false;
            }

            if (node is SifNode sif)
            {
                sb.Append(indent).AppendLine(sif.Header);
                EmitArmChildren(sb, sif.Children, indentLevel + 1, idMap, usedTags, ref nextId, allOrig);
            }
            else if (node is BlockNode blk)
            {
                if (blk.Kind == BlockKind.SelectCase)
                {
                    sb.Append(indent).AppendLine(blk.Arms[0].Header); // SELECTCASE ...
                    for (int a = 1; a < blk.Arms.Count; a++)
                    {
                        var arm = blk.Arms[a];
                        if (!arm.HasPending) continue;
                        sb.Append(indent).Append("  ").AppendLine(arm.Header);
                        EmitArmChildren(sb, arm.Children, indentLevel + 2, idMap, usedTags, ref nextId, allOrig);
                    }
                    sb.Append(indent).AppendLine(blk.Footer);
                }
                else
                {
                    // If / TryCatch / Loop / Data: always emit opening arm[0].Header so ELSEIF/ELSE/CATCH is never headless.
                    // For If blocks, also preserve intermediate ELSEIF headers up to the last active arm so threshold/interval chains stay intact.
                    int lastActiveArm = 0;
                    if (blk.Kind == BlockKind.If)
                    {
                        for (int a = blk.Arms.Count - 1; a >= 0; a--)
                        {
                            if (blk.Arms[a].HasPending)
                            {
                                lastActiveArm = a;
                                break;
                            }
                        }
                    }

                    sb.Append(indent).AppendLine(blk.Arms[0].Header);
                    if (blk.Arms[0].HasPending)
                    {
                        EmitArmChildren(sb, blk.Arms[0].Children, indentLevel + 1, idMap, usedTags, ref nextId, allOrig);
                    }
                    for (int a = 1; a < blk.Arms.Count; a++)
                    {
                        var arm = blk.Arms[a];
                        bool keepHeader = blk.Kind == BlockKind.If && a <= lastActiveArm;
                        if (!arm.HasPending && !keepHeader) continue;
                        sb.Append(indent).AppendLine(arm.Header);
                        if (arm.HasPending)
                        {
                            EmitArmChildren(sb, arm.Children, indentLevel + 1, idMap, usedTags, ref nextId, allOrig);
                        }
                    }
                    sb.Append(indent).AppendLine(blk.Footer);
                }
            }
        }

        if (inConcat)
            sb.Append(indent).AppendLine("[/LINE]");
    }

    private static string BuildTags(string cmd, string orig, HashSet<string> usedTags)
    {
        var tags = new List<string>(3);
        string u = cmd.ToUpperInvariant();
        if (u.StartsWith("PRINTBUTTON", StringComparison.Ordinal))
        {
            tags.Add("BTN"); usedTags.Add("BTN");
        }
        else if (u == "SAFE_CALL_ARG")
        {
            tags.Add("ARG"); usedTags.Add("ARG");
        }
        else if (u.StartsWith("RETURNF", StringComparison.Ordinal))
        {
            tags.Add("RET"); usedTags.Add("RET");
        }
        else if (u.StartsWith("DATA", StringComparison.Ordinal))
        {
            tags.Add("RAND"); usedTags.Add("RAND");
        }

        if (u is not ("PRINTPLAIN" or "PRINTPLAINFORM") &&
            orig.Contains('<') && orig.Contains('>') &&
            (orig.Contains("<br", StringComparison.OrdinalIgnoreCase) ||
             orig.Contains("<font", StringComparison.OrdinalIgnoreCase) ||
             orig.Contains("<button", StringComparison.OrdinalIgnoreCase) ||
             orig.Contains("<nonbutton", StringComparison.OrdinalIgnoreCase) ||
             orig.Contains("<img", StringComparison.OrdinalIgnoreCase)))
        {
            tags.Add("HTML"); usedTags.Add("HTML");
        }

        if (TernaryExprRegex().IsMatch(orig))
        {
            tags.Add("TERN"); usedTags.Add("TERN");
        }

        return tags.Count == 0 ? string.Empty : "[" + string.Join(',', tags) + "]";
    }

    private const string ShortIdAlphabet = "23456789ABCDEFGHJKMNPQRSTUVWXYZ"; // 31 chars, excludes 0/1/I/L/O

    /// <summary>
    /// Deterministically maps a sequential index to a scrambled, unambiguous short ID.
    /// Length-partitioned bijections guarantee zero collisions across 2-, 3-, and 4+-char tiers
    /// while preventing weaker models from auto-incrementing IDs out of alignment.
    /// </summary>
    public static string EncodeShortId(int n)
    {
        const int b = 31;
        const int tier2 = b * b;       // 961 (2 chars)
        const int tier3 = b * b * b;   // 29,791 (3 chars)

        if (n < tier2)
        {
            int mapped = (n * 547 + 193) % tier2; // gcd(547, 961) == 1
            return string.Create(2, mapped, static (span, val) =>
            {
                span[0] = ShortIdAlphabet[val / b];
                span[1] = ShortIdAlphabet[val % b];
            });
        }

        int k = n - tier2;
        if (k < tier3)
        {
            int mapped = (int)(((long)k * 18149 + 7919) % tier3); // gcd(18149, 29791) == 1
            return string.Create(3, mapped, static (span, val) =>
            {
                span[0] = ShortIdAlphabet[val / (b * b)];
                span[1] = ShortIdAlphabet[(val / b) % b];
                span[2] = ShortIdAlphabet[val % b];
            });
        }

        var sb = new StringBuilder();
        int v = k; // >= tier3 => always >= 4 digits in base 31
        while (v > 0)
        {
            sb.Insert(0, ShortIdAlphabet[v % b]);
            v /= b;
        }
        while (sb.Length < 4)
            sb.Insert(0, ShortIdAlphabet[0]);
        return sb.ToString();
    }
}
