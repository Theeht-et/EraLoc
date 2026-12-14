using System.Text;
using EraLoc.Core.Models;
using EraLoc.Core.Text;

namespace EraLoc.Emuera;

/// <summary>
/// 源码写回引擎：非破坏性地将原始游戏复制到独立输出目录，并依据 AST 精确行号与字符跨度
/// 将已译词条写回 .erb/.csv 文件（UTF-8 with BOM）。
/// 针对核心变量下标 CSV（ABL/TALENT/ITEM 等），支持 AliasSidecar（写回中文并生成 .als 保留日文下标键）、
/// PreserveOriginal（保留日文原文）与 OverwriteRaw（直接覆盖）三种统一模式。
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
            new WriteBackOptions(PreserveCsvIdentifiers: false));

    public WriteBackReport ApplyToDirectory(
        string gameDir,
        string outDir,
        IReadOnlyList<WriteBackOccurrence> occurrences,
        WriteBackOptions options)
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

        int copiedFiles = CopyDirectory(srcFull, dstFull);
        var warnings = new List<string>();
        var skippedItems = new List<WriteBackSkippedItem>();
        int patchedFiles = 0;
        int applied = 0;
        int skipped = 0;
        int preservedCsv = 0;
        int generatedAliasFiles = 0;
        int generatedAliasEntries = 0;

        CsvWriteBackMode csvMode = options.EffectiveCsvMode;
        List<WriteBackOccurrence> activeOccurrences;
        if (csvMode == CsvWriteBackMode.PreserveOriginal)
        {
            activeOccurrences = new List<WriteBackOccurrence>(occurrences.Count);
            foreach (var occ in occurrences)
            {
                if (IsCsvIdentifierFile(occ.RelFile))
                    preservedCsv++;
                else
                    activeOccurrences.Add(occ);
            }
            if (preservedCsv > 0)
            {
                warnings.Add(
                    $"Preserved {preservedCsv} core identifier CSV occurrences (ABL/TALENT/CSTR/etc.) in original Japanese (csvMode=PreserveOriginal).");
            }
        }
        else
        {
            activeOccurrences = occurrences as List<WriteBackOccurrence> ?? occurrences.ToList();
        }

        var byFile = activeOccurrences
            .GroupBy(o => NormalizeRelPath(o.RelFile), StringComparer.OrdinalIgnoreCase);

        var utf8Bom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: true);

        foreach (var fileGroup in byFile)
        {
            string stem = Path.GetFileNameWithoutExtension(fileGroup.Key);
            if (stem.Equals("_RENAME", StringComparison.OrdinalIgnoreCase) ||
                stem.Equals("VARIABLESIZE", StringComparison.OrdinalIgnoreCase))
            {
                int skipCount = fileGroup.Count();
                preservedCsv += skipCount;
                warnings.Add($"Preserved compile-time CSV config '{fileGroup.Key}' ({skipCount} occurrences skipped to keep macro/config keys intact).");
                continue;
            }

            string targetPath = Path.Combine(dstFull, fileGroup.Key.Replace('/', Path.DirectorySeparatorChar));
            if (!File.Exists(targetPath))
            {
                int count = 0;
                foreach (var occ in fileGroup)
                {
                    count++;
                    skipped++;
                    skippedItems.Add(new WriteBackSkippedItem(
                        occ.RelFile,
                        occ.LineNo,
                        occ.SpanStart,
                        occ.SpanEnd,
                        occ.Original,
                        occ.Translation,
                        Reason: "FILE_NOT_FOUND",
                        Hint: $"Target file '{fileGroup.Key}' was not found in output directory. Re-run init if files were moved or renamed."));
                }
                warnings.Add($"Target file not found: {fileGroup.Key} ({count} occurrences skipped)");
                continue;
            }

            bool isCoreCsv = csvMode == CsvWriteBackMode.AliasSidecar && IsCsvIdentifierFile(fileGroup.Key);
            var aliasCandidates = isCoreCsv ? new List<(int Index, string Original)>() : null;

            string rawText = EraTextUtils.ReadGameText(targetPath);
            string lineEnding = rawText.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
            string[] lines = rawText.Replace("\r\n", "\n").Split('\n');

            bool fileModified = false;
            foreach (var lineGroup in fileGroup.GroupBy(o => o.LineNo))
            {
                int idx = lineGroup.Key - 1;
                if (idx < 0 || idx >= lines.Length)
                {
                    foreach (var occ in lineGroup)
                    {
                        skipped++;
                        skippedItems.Add(new WriteBackSkippedItem(
                            occ.RelFile,
                            occ.LineNo,
                            occ.SpanStart,
                            occ.SpanEnd,
                            occ.Original,
                            occ.Translation,
                            Reason: "LINE_OUT_OF_RANGE",
                            Hint: $"Line {occ.LineNo} is out of range (file has {lines.Length} lines). Re-run init or patch '{fileGroup.Key}' manually."));
                    }
                    warnings.Add($"{fileGroup.Key}:{lineGroup.Key} out of range (total {lines.Length} lines)");
                    continue;
                }

                string line = lines[idx];
                // 按 SpanStart 降序替换，确保同一行多个替换不会相互偏移
                foreach (var occ in lineGroup.OrderByDescending(o => o.SpanStart))
                {
                    if (occ.SpanStart < 0 || occ.SpanEnd > line.Length || occ.SpanStart > occ.SpanEnd)
                    {
                        skipped++;
                        skippedItems.Add(new WriteBackSkippedItem(
                            occ.RelFile,
                            occ.LineNo,
                            occ.SpanStart,
                            occ.SpanEnd,
                            occ.Original,
                            occ.Translation,
                            Reason: "SPAN_OUT_OF_BOUNDS",
                            Hint: $"Span [{occ.SpanStart}..{occ.SpanEnd}] is out of bounds for line length {line.Length}. Re-run init or patch '{fileGroup.Key}:{occ.LineNo}' manually."));
                        warnings.Add($"{fileGroup.Key}:{occ.LineNo} span [{occ.SpanStart}..{occ.SpanEnd}] out of bounds (len={line.Length})");
                        continue;
                    }

                    string slice = line[occ.SpanStart..occ.SpanEnd];
                    if (!string.Equals(slice, occ.Original, StringComparison.Ordinal))
                    {
                        skipped++;
                        skippedItems.Add(new WriteBackSkippedItem(
                            occ.RelFile,
                            occ.LineNo,
                            occ.SpanStart,
                            occ.SpanEnd,
                            occ.Original,
                            occ.Translation,
                            Reason: "SPAN_MISMATCH",
                            Hint: $"Expected '{occ.Original}' at [{occ.SpanStart}..{occ.SpanEnd}], found '{slice}'. Re-run init or patch '{fileGroup.Key}:{occ.LineNo}' manually."));
                        warnings.Add($"{fileGroup.Key}:{occ.LineNo} span mismatch: expected '{occ.Original}', found '{slice}'");
                        continue;
                    }

                    int csvRowIndex = -1;
                    if (isCoreCsv)
                    {
                        if (!TryExtractCsvRowIndex(line, out csvRowIndex) ||
                            occ.Original.Contains(',') ||
                            occ.Original.Contains('\n') ||
                            occ.Original.Contains('\r'))
                        {
                            preservedCsv++;
                            continue;
                        }
                    }

                    string finalTranslation = occ.Translation;
                    int endPos = occ.SpanEnd;
                    if (options.CompensateAlignmentPadding && !fileGroup.Key.EndsWith(".csv", StringComparison.OrdinalIgnoreCase))
                    {
                        var (adjusted, consumedAfter) = AlignmentPaddingCompensator.CompensateSpan(
                            line, occ.SpanStart, occ.SpanEnd, occ.Original, occ.Translation);
                        finalTranslation = adjusted;
                        endPos += consumedAfter;
                    }

                    line = string.Concat(line.AsSpan(0, occ.SpanStart), finalTranslation, line.AsSpan(endPos));
                    applied++;
                    fileModified = true;

                    if (isCoreCsv && !string.Equals(occ.Original, finalTranslation, StringComparison.Ordinal))
                    {
                        aliasCandidates!.Add((csvRowIndex, occ.Original));
                    }
                }

                lines[idx] = line;
            }

            if (fileModified)
            {
                File.WriteAllText(targetPath, string.Join(lineEnding, lines), utf8Bom);
                patchedFiles++;

                if (aliasCandidates is { Count: > 0 })
                {
                    int addedAliases = WriteAliasSidecarFile(targetPath, aliasCandidates, lineEnding, utf8Bom, warnings);
                    if (addedAliases > 0)
                    {
                        generatedAliasFiles++;
                        generatedAliasEntries += addedAliases;
                    }
                }
            }
        }

        return new WriteBackReport(
            OutDir: dstFull,
            CopiedFiles: copiedFiles,
            PatchedFiles: patchedFiles,
            AppliedOccurrences: applied,
            SkippedOccurrences: skipped,
            Warnings: warnings,
            SkippedItems: skippedItems,
            PreservedCsvOccurrences: preservedCsv,
            GeneratedAliasFiles: generatedAliasFiles,
            GeneratedAliasEntries: generatedAliasEntries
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

    private static int WriteAliasSidecarFile(
        string csvPath,
        IReadOnlyList<(int Index, string Original)> newEntries,
        string lineEnding,
        Encoding utf8Bom,
        List<string> warnings)
    {
        string dir = Path.GetDirectoryName(csvPath)!;
        string expectedName = Path.GetFileNameWithoutExtension(csvPath) + ".als";
        string? existingPath = Directory.EnumerateFiles(dir, "*.als", new EnumerationOptions
        {
            RecurseSubdirectories = false,
            MatchCasing = MatchCasing.CaseInsensitive
        }).FirstOrDefault(p => string.Equals(Path.GetFileName(p), expectedName, StringComparison.OrdinalIgnoreCase));

        string aliasPath = existingPath ?? Path.Combine(dir, expectedName);

        var byIndex = new SortedDictionary<int, string>();
        var usedAliases = new HashSet<string>(StringComparer.Ordinal);

        if (existingPath is not null)
        {
            foreach (string rawLine in EraTextUtils.ReadGameLines(existingPath))
            {
                int semi = rawLine.IndexOf(';');
                string clean = (semi >= 0 ? rawLine[..semi] : rawLine).Trim();
                if (string.IsNullOrEmpty(clean))
                    continue;

                string[] tokens = clean.Split(',');
                if (tokens.Length < 2 || !int.TryParse(tokens[0].Trim(), out int idx))
                    continue;

                string alias = tokens[1];
                if (!string.IsNullOrWhiteSpace(alias) && !byIndex.ContainsKey(idx) && usedAliases.Add(alias))
                {
                    byIndex[idx] = alias;
                }
            }
        }

        int addedCount = 0;
        foreach (var (idx, original) in newEntries)
        {
            if (string.IsNullOrWhiteSpace(original))
                continue;
            if (byIndex.ContainsKey(idx))
                continue;
            if (!usedAliases.Add(original))
            {
                warnings.Add($"Skipped duplicate .als alias '{original}' at index {idx} in {Path.GetFileName(aliasPath)}");
                continue;
            }
            byIndex[idx] = original;
            addedCount++;
        }

        if (addedCount == 0 && existingPath is null)
            return 0;

        var sb = new StringBuilder();
        sb.Append("; Generated by EraLoc for CSV alias backward compatibility").Append(lineEnding);
        foreach (var (idx, alias) in byIndex)
        {
            sb.Append(idx).Append(',').Append(alias).Append(lineEnding);
        }

        File.WriteAllText(aliasPath, sb.ToString(), utf8Bom);
        return addedCount;
    }

    /// <summary>
    /// 仅匹配 EraSafetyRules.CoreIdentifierCsvTables 中的系统核心变量下标表（如 Talent/Abl/Flag 等），
    /// 排除 CHARA* / STR / GameBase 等纯展示或角色文本 CSV。
    /// </summary>
    private static bool IsCsvIdentifierFile(string relFile)
    {
        string norm = NormalizeRelPath(relFile);
        if (norm.EndsWith(".erd", StringComparison.OrdinalIgnoreCase))
            return true;
        if (!norm.EndsWith(".csv", StringComparison.OrdinalIgnoreCase))
            return false;

        string fileStem = Path.GetFileNameWithoutExtension(norm);
        return EraSafetyRules.CoreIdentifierCsvTables.Contains(fileStem);
    }

    private static int CopyDirectory(string srcDir, string dstDir)
    {
        int count = 0;
        Directory.CreateDirectory(dstDir);

        foreach (string file in Directory.EnumerateFiles(srcDir, "*", SearchOption.AllDirectories))
        {
            string rel = Path.GetRelativePath(srcDir, file);
            string dest = Path.Combine(dstDir, rel);
            Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
            File.Copy(file, dest, overwrite: true);
            count++;
        }

        return count;
    }

    private static string NormalizeRelPath(string rel) =>
        rel.Replace('\\', '/').TrimStart('/');
}
