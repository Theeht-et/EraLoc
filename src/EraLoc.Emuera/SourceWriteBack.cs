using System.Collections.Concurrent;
using System.Text;
using EraLoc.Core.Models;
using EraLoc.Core.Text;

namespace EraLoc.Emuera;

/// <summary>
/// 源码写回引擎：非破坏性地将原始游戏复制到独立输出目录，并依据 AST 精确行号与字符跨度
/// 将已译词条写回 .erb/.csv 文件（UTF-8 with BOM）。
/// 针对核心变量下标 CSV（ABL/TALENT/TRAIN/ITEM 等），统一采用零 .als 数字下沉 + 静态联动替换（SymbolLinkageRewriter）；
/// 编译期/ERD 配置（_Rename/VariableSize/*.erd）保持原样不写回。
/// </summary>
public sealed class SourceWriteBack
{
    public WriteBackReport ApplyToDirectory(
        string gameDir,
        string outDir,
        IReadOnlyList<WriteBackOccurrence> occurrences)
        => ApplyToDirectory(
            gameDir,
            outDir,
            occurrences,
            new WriteBackOptions());

    public WriteBackReport ApplyToDirectory(
        string gameDir,
        string outDir,
        IReadOnlyList<WriteBackOccurrence> occurrences,
        WriteBackOptions options,
        Action<string>? progress = null,
        IReadOnlyList<SymbolLinkageSite>? persistedLinkageSites = null)
    {
        if (string.IsNullOrWhiteSpace(gameDir) || !Directory.Exists(gameDir))
            throw new DirectoryNotFoundException($"Game directory not found: {gameDir}");
        if (string.IsNullOrWhiteSpace(outDir))
            throw new ArgumentException("Output directory cannot be empty.", nameof(outDir));

        string srcFull = Path.GetFullPath(gameDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        string dstFull = Path.GetFullPath(outDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

        if (string.Equals(srcFull, dstFull, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Refusing in-place overwrite: --out must be a separate directory from --game.");
        if (dstFull.StartsWith(srcFull + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Output directory cannot be nested inside the source game directory.");

        progress?.Invoke("[apply] 1/3 Copying source files...");
        int copiedFiles = CopyDirectory(srcFull, dstFull);
        progress?.Invoke($"[apply] 2/3 Patching translated occurrences ({occurrences.Count} items)...");
        var warnings = new List<string>();
        var skippedItems = new List<WriteBackSkippedItem>();
        var patchedFilePaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        int applied = 0;
        int skipped = 0;
        int preservedCsv = 0;

        var byFile = occurrences
            .GroupBy(o => NormalizeRelPath(o.RelFile), StringComparer.OrdinalIgnoreCase)
            .ToList();

        var utf8Bom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: true);
        var preloadedOutTexts = new ConcurrentDictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var mergeLock = new object();
        var parallelOpts = new ParallelOptions { MaxDegreeOfParallelism = Math.Clamp(Environment.ProcessorCount, 2, 8) };

        Parallel.ForEach(byFile, parallelOpts, fileGroup =>
        {
            string stem = Path.GetFileNameWithoutExtension(fileGroup.Key);
            if (stem.Equals("_RENAME", StringComparison.OrdinalIgnoreCase) ||
                stem.Equals("VARIABLESIZE", StringComparison.OrdinalIgnoreCase) ||
                fileGroup.Key.EndsWith(".erd", StringComparison.OrdinalIgnoreCase))
            {
                int skipCount = fileGroup.Count();
                Interlocked.Add(ref preservedCsv, skipCount);
                lock (mergeLock)
                {
                    warnings.Add($"Preserved non-alias config '{fileGroup.Key}' ({skipCount} occurrences skipped to keep keys intact).");
                }
                return;
            }

            string targetPath = Path.Combine(dstFull, fileGroup.Key.Replace('/', Path.DirectorySeparatorChar));
            if (!File.Exists(targetPath))
            {
                int count = 0;
                var localSkipped = new List<WriteBackSkippedItem>();
                foreach (var occ in fileGroup)
                {
                    count++;
                    localSkipped.Add(new WriteBackSkippedItem(
                        occ.RelFile,
                        occ.LineNo,
                        occ.SpanStart,
                        occ.SpanEnd,
                        occ.Original,
                        occ.Translation,
                        Reason: "FILE_NOT_FOUND",
                        Hint: $"Target file '{fileGroup.Key}' was not found in output directory. Re-run init if files were moved or renamed."));
                }
                Interlocked.Add(ref skipped, count);
                lock (mergeLock)
                {
                    skippedItems.AddRange(localSkipped);
                    warnings.Add($"Target file not found: {fileGroup.Key} ({count} occurrences skipped)");
                }
                return;
            }

            bool isCoreCsv = IsCsvIdentifierFile(fileGroup.Key);

            string rawText = EraTextUtils.ReadGameText(targetPath);
            string lineEnding = rawText.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
            string[] lines = rawText.Replace("\r\n", "\n").Split('\n');

            IReadOnlyList<WriteBackOccurrence> fileOccurrences = fileGroup.ToList();
            if (options.CompensateAlignmentPadding && !fileGroup.Key.EndsWith(".csv", StringComparison.OrdinalIgnoreCase))
            {
                fileOccurrences = AlignmentPaddingCompensator.CompensateFileOccurrences(lines, fileOccurrences);
            }

            bool fileModified = false;
            int localApplied = 0;
            int localSkippedCount = 0;
            int localPreservedCsv = 0;
            List<WriteBackSkippedItem>? localSkippedItems = null;
            List<string>? localWarnings = null;

            foreach (var lineGroup in fileOccurrences.GroupBy(o => o.LineNo))
            {
                int idx = lineGroup.Key - 1;
                if (idx < 0 || idx >= lines.Length)
                {
                    foreach (var occ in lineGroup)
                    {
                        localSkippedCount++;
                        (localSkippedItems ??= []).Add(new WriteBackSkippedItem(
                            occ.RelFile,
                            occ.LineNo,
                            occ.SpanStart,
                            occ.SpanEnd,
                            occ.Original,
                            occ.Translation,
                            Reason: "LINE_OUT_OF_RANGE",
                            Hint: $"Line {occ.LineNo} is out of range (file has {lines.Length} lines). Re-run init or patch '{fileGroup.Key}' manually."));
                    }
                    (localWarnings ??= []).Add($"{fileGroup.Key}:{lineGroup.Key} out of range (total {lines.Length} lines)");
                    continue;
                }

                string line = lines[idx];
                // 按 SpanStart 降序替换，确保同一行多个替换不会相互偏移
                foreach (var occ in lineGroup.OrderByDescending(o => o.SpanStart))
                {
                    if (occ.SpanStart < 0 || occ.SpanEnd > line.Length || occ.SpanStart > occ.SpanEnd)
                    {
                        localSkippedCount++;
                        (localSkippedItems ??= []).Add(new WriteBackSkippedItem(
                            occ.RelFile,
                            occ.LineNo,
                            occ.SpanStart,
                            occ.SpanEnd,
                            occ.Original,
                            occ.Translation,
                            Reason: "SPAN_OUT_OF_BOUNDS",
                            Hint: $"Span [{occ.SpanStart}..{occ.SpanEnd}] is out of bounds for line length {line.Length}. Re-run init or patch '{fileGroup.Key}:{occ.LineNo}' manually."));
                        (localWarnings ??= []).Add($"{fileGroup.Key}:{occ.LineNo} span [{occ.SpanStart}..{occ.SpanEnd}] out of bounds (len={line.Length})");
                        continue;
                    }

                    string slice = line[occ.SpanStart..occ.SpanEnd];
                    if (!string.Equals(slice, occ.Original, StringComparison.Ordinal))
                    {
                        localSkippedCount++;
                        (localSkippedItems ??= []).Add(new WriteBackSkippedItem(
                            occ.RelFile,
                            occ.LineNo,
                            occ.SpanStart,
                            occ.SpanEnd,
                            occ.Original,
                            occ.Translation,
                            Reason: "SPAN_MISMATCH",
                            Hint: $"Expected '{occ.Original}' at [{occ.SpanStart}..{occ.SpanEnd}], found '{slice}'. Re-run init or patch '{fileGroup.Key}:{occ.LineNo}' manually."));
                        (localWarnings ??= []).Add($"{fileGroup.Key}:{occ.LineNo} span mismatch: expected '{occ.Original}', found '{slice}'");
                        continue;
                    }

                    if (isCoreCsv)
                    {
                        if (!TryExtractCsvRowIndex(line, out _) ||
                            occ.Original.Contains(',') ||
                            occ.Original.Contains('\n') ||
                            occ.Original.Contains('\r'))
                        {
                            localPreservedCsv++;
                            continue;
                        }
                    }

                    string finalTranslation = occ.Translation;
                    line = string.Concat(line.AsSpan(0, occ.SpanStart), finalTranslation, line.AsSpan(occ.SpanEnd));
                    localApplied++;
                    fileModified = true;
                }

                lines[idx] = line;
            }

            if (localApplied > 0) Interlocked.Add(ref applied, localApplied);
            if (localSkippedCount > 0) Interlocked.Add(ref skipped, localSkippedCount);
            if (localPreservedCsv > 0) Interlocked.Add(ref preservedCsv, localPreservedCsv);

            if (localSkippedItems != null || localWarnings != null)
            {
                lock (mergeLock)
                {
                    if (localSkippedItems != null) skippedItems.AddRange(localSkippedItems);
                    if (localWarnings != null) warnings.AddRange(localWarnings);
                }
            }

            if (fileModified)
            {
                string fullTarget = Path.GetFullPath(targetPath);
                string written = string.Join(lineEnding, lines);
                File.WriteAllText(fullTarget, written, utf8Bom);
                preloadedOutTexts[fullTarget] = written;
                lock (mergeLock)
                {
                    patchedFilePaths.Add(fullTarget);
                }
            }
        });

        var linkageStats = SymbolLinkageRewriter.Apply(srcFull, dstFull, warnings, progress, persistedLinkageSites, preloadedOutTexts);
        foreach (string p in linkageStats.PatchedFilePaths)
            patchedFilePaths.Add(Path.GetFullPath(p));

        return new WriteBackReport(
            OutDir: dstFull,
            CopiedFiles: copiedFiles,
            PatchedFiles: patchedFilePaths.Count,
            AppliedOccurrences: applied,
            SkippedOccurrences: skipped,
            Warnings: warnings,
            SkippedItems: skippedItems,
            PreservedCsvOccurrences: preservedCsv,
            LoweredCharaRows: linkageStats.LoweredCharaRows,
            LoweredErbSubscripts: linkageStats.LoweredErbSubscripts,
            LoweredGetnumCalls: linkageStats.LoweredGetnumCalls,
            SyncedLogicComparisons: linkageStats.SyncedLogicComparisons
        );
    }

    private static bool TryExtractCsvRowIndex(string rawLine, out int index)
    {
        index = -1;
        int semi = rawLine.IndexOf(';');
        string withoutComment = semi >= 0 ? rawLine[..semi] : rawLine;
        int comma = withoutComment.IndexOf(',');
        if (comma <= 0)
            return false;

        return int.TryParse(withoutComment[..comma].Trim(), out index);
    }

    /// <summary>
    /// 仅匹配 EraTextUtils.CoreIdentifierCsvTables 中的系统核心变量下标表（如 Talent/Abl/Flag 等），
    /// 排除 CHARA* / STR / GameBase 等纯展示或角色文本 CSV。
    /// </summary>
    private static bool IsCsvIdentifierFile(string relFile)
    {
        string norm = NormalizeRelPath(relFile);
        if (!norm.EndsWith(".csv", StringComparison.OrdinalIgnoreCase))
            return false;

        string fileStem = Path.GetFileNameWithoutExtension(norm);
        return EraTextUtils.IsCoreIdentifierCsvTable(fileStem);
    }

    private static int CopyDirectory(string srcDir, string dstDir)
    {
        Directory.CreateDirectory(dstDir);
        foreach (string dir in Directory.EnumerateDirectories(srcDir, "*", SearchOption.AllDirectories))
        {
            string relDir = Path.GetRelativePath(srcDir, dir);
            Directory.CreateDirectory(Path.Combine(dstDir, relDir));
        }

        int count = 0;
        var files = Directory.EnumerateFiles(srcDir, "*", SearchOption.AllDirectories);
        var opts = new ParallelOptions { MaxDegreeOfParallelism = Math.Clamp(Environment.ProcessorCount, 2, 8) };
        Parallel.ForEach(files, opts, file =>
        {
            string rel = Path.GetRelativePath(srcDir, file);
            string dest = Path.Combine(dstDir, rel);
            File.Copy(file, dest, overwrite: true);
            Interlocked.Increment(ref count);
        });

        return count;
    }

    private static string NormalizeRelPath(string rel) =>
        rel.Replace('\\', '/').TrimStart('/');
}
