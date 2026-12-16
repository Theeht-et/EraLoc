using System.Text;
using EraLoc.Core.Models;
using EraLoc.Core.Text;
using EraLoc.Emuera;
using Xunit;

namespace EraLoc.Tests;

public class P1IoPerformanceTests
{
    static P1IoPerformanceTests()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
    }

    [Fact]
    public void ReadGameText_DetectsUtf8Bom_Utf8_Utf16_AndCp932WithoutExceptions()
    {
        string dir = Path.Combine(Path.GetTempPath(), $"eraloc_enc_{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            const string sample = "PRINTL 恋慕と体力";

            string pUtf8Bom = Path.Combine(dir, "utf8bom.erb");
            File.WriteAllText(pUtf8Bom, sample, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));

            string pUtf8 = Path.Combine(dir, "utf8.erb");
            File.WriteAllText(pUtf8, sample, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));

            string pUtf16Le = Path.Combine(dir, "utf16le.erb");
            File.WriteAllText(pUtf16Le, sample, new UnicodeEncoding(bigEndian: false, byteOrderMark: true));

            string pUtf16Be = Path.Combine(dir, "utf16be.erb");
            File.WriteAllText(pUtf16Be, sample, new UnicodeEncoding(bigEndian: true, byteOrderMark: true));

            string pCp932 = Path.Combine(dir, "cp932.erb");
            File.WriteAllBytes(pCp932, Encoding.GetEncoding(932).GetBytes(sample));

            Assert.Equal(sample, EraTextUtils.ReadGameText(pUtf8Bom));
            Assert.Equal(sample, EraTextUtils.ReadGameText(pUtf8));
            Assert.Equal(sample, EraTextUtils.ReadGameText(pUtf16Le));
            Assert.Equal(sample, EraTextUtils.ReadGameText(pUtf16Be));
            Assert.Equal(sample, EraTextUtils.ReadGameText(pCp932));
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void SourceWriteBack_ParallelCopyAndPatch_PreservesWarningsAndPreloadedLinkage()
    {
        string root = Path.Combine(Path.GetTempPath(), $"eraloc_wb_p1_{Guid.NewGuid():N}");
        string gameDir = Path.Combine(root, "game");
        string outDir = Path.Combine(root, "out");
        Directory.CreateDirectory(Path.Combine(gameDir, "CSV"));
        Directory.CreateDirectory(Path.Combine(gameDir, "ERB"));

        try
        {
            var cp932 = Encoding.GetEncoding(932);
            File.WriteAllBytes(Path.Combine(gameDir, "CSV", "Talent.csv"), cp932.GetBytes("0,恋慕\n"));

            var occurrences = new List<WriteBackOccurrence>
            {
                new(RelFile: "CSV/Talent.csv", LineNo: 1, SpanStart: 2, SpanEnd: 4, Original: "恋慕", Translation: "爱慕")
            };
            for (int i = 0; i < 20; i++)
            {
                string rel = $"ERB/F_{i}.ERB";
                string orig = $"メッセージ{i}";
                string content = $"@F_{i}\n\tPRINTL {orig}\n\tIF TALENT:恋慕\n\tENDIF\nRETURN 0\n";
                File.WriteAllBytes(Path.Combine(gameDir, rel), cp932.GetBytes(content));

                occurrences.Add(new WriteBackOccurrence(
                    RelFile: rel,
                    LineNo: 2,
                    SpanStart: 8,
                    SpanEnd: 8 + orig.Length,
                    Original: orig,
                    Translation: $"消息{i}"));
            }

            // Include a missing-file occurrence to verify concurrent skipped/warning aggregation
            occurrences.Add(new WriteBackOccurrence(
                RelFile: "ERB/MISSING.ERB",
                LineNo: 1,
                SpanStart: 0,
                SpanEnd: 3,
                Original: "abc",
                Translation: "def"));

            var report = new SourceWriteBack().ApplyToDirectory(gameDir, outDir, occurrences);

            Assert.Equal(21, report.CopiedFiles);
            Assert.Equal(21, report.AppliedOccurrences);
            Assert.Equal(1, report.SkippedOccurrences);
            Assert.NotNull(report.SkippedItems);
            Assert.Single(report.SkippedItems);
            Assert.Equal("FILE_NOT_FOUND", report.SkippedItems[0].Reason);
            Assert.Equal(20, report.LoweredErbSubscripts);

            string patched0 = EraTextUtils.ReadGameText(Path.Combine(outDir, "ERB", "F_0.ERB"));
            Assert.Contains("PRINTL 消息0", patched0);
            Assert.Contains("TALENT:0", patched0);
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch { }
        }
    }
}
