using System.Text.Json;
using System.Text.Json.Nodes;
using EraTrans.Core.Models;
using EraTrans.Core.Validation;
using EraTrans.Emuera;
using EraTrans.Host.Translation;
using EraTrans.Store;
using Xunit;

namespace EraTrans.v2.Tests;

[Collection("EmueraEngine")]
public sealed class PrunedIrChunkingTests
{
    [Fact]
    public void BuildNextIr_SeparatesCsvFromErb_AndEmitsPerFileHeadersAcrossErbFiles()
    {
        string root = Path.Combine(Path.GetTempPath(), $"era_ir_chunk_{Guid.NewGuid():N}");
        string erbDir = Path.Combine(root, "ERB", "SYSTEM");
        string csvDir = Path.Combine(root, "CSV");
        string dbPath = Path.Combine(root, "eratrans.db");
        Directory.CreateDirectory(erbDir);
        Directory.CreateDirectory(csvDir);

        File.WriteAllText(Path.Combine(csvDir, "Exp.csv"), "0,絶頂経験\n1,精液経験\n");
        File.WriteAllText(Path.Combine(erbDir, "A_MENU.ERB"), """
            @SYSTEM_TITLE
            IF FLAG:0 == 1
                PRINT テストの
                PRINT 画面です
            ENDIF
            """);
        File.WriteAllText(Path.Combine(erbDir, "B_SHOP.ERB"), """
            @SHOW_SHOP
            PRINTL ショップへようこそ
            """);

        try
        {
            var bundle = new AstExtractor().ExtractFromGame(root);
            using var store = new SqliteStore(dbPath);
            store.SaveExtraction(bundle);

            var proto = new PrunedIrProtocol();

            // 1. 第一个 chunk 只应包含 CSV/Exp.csv，绝不把后面的 ERB 混进来
            var csvPayload = proto.BuildNextIr(store, TranslationTier.L1_CoreSkeleton, maxChars: 12000, maxEntries: 200);
            Assert.NotNull(csvPayload);
            Assert.Equal("__CSV__", csvPayload!.FuncName);
            Assert.Equal("CSV/Exp.csv", csvPayload.RelFile);
            Assert.Equal(2, csvPayload.ItemCount);
            Assert.Contains("[FUNC] @__CSV__ (CSV/Exp.csv)", csvPayload.IrPrompt);
            Assert.DoesNotContain("SYSTEM_TITLE", csvPayload.IrPrompt);
            Assert.DoesNotContain("SHOW_SHOP", csvPayload.IrPrompt);

            // 提交 CSV 译文后，下一个 chunk 跨越两个 ERB 文件
            var csvCommits = csvPayload.IdMap.Select(kv => new AgentCommitItem(kv.Value.Hash, kv.Value.Original + "_译")).ToList();
            store.CommitTranslations(csvCommits, strict: true);

            // 2. 第二个 chunk 跨越 A_MENU.ERB 和 B_SHOP.ERB，正文中应分段输出各自 [FUNC] 标题并正确闭合前一个分支
            var erbPayload = proto.BuildNextIr(store, TranslationTier.L1_CoreSkeleton, maxChars: 12000, maxEntries: 200);
            Assert.NotNull(erbPayload);
            Assert.Equal("SYSTEM_TITLE (+1 funcs)", erbPayload!.FuncName);
            Assert.Equal("ERB/SYSTEM/A_MENU.ERB (+1 files)", erbPayload.RelFile);
            Assert.Equal(3, erbPayload.ItemCount);
            Assert.Contains("[FUNC] @SYSTEM_TITLE (ERB/SYSTEM/A_MENU.ERB)", erbPayload.IrPrompt);
            Assert.Contains("[/CONCAT_GROUP]", erbPayload.IrPrompt);
            Assert.Contains("# ENDIF", erbPayload.IrPrompt);
            Assert.Contains("[FUNC] @SHOW_SHOP (ERB/SYSTEM/B_SHOP.ERB)", erbPayload.IrPrompt);

            int ifCloseIdx = erbPayload.IrPrompt.IndexOf("# ENDIF", StringComparison.Ordinal);
            int secondFuncIdx = erbPayload.IrPrompt.IndexOf("[FUNC] @SHOW_SHOP", StringComparison.Ordinal);
            Assert.True(ifCloseIdx > 0 && secondFuncIdx > ifCloseIdx);
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void ValidateCommit_AllowsTernaryDisplayTranslation_WhileBlockingConditionOrPlaceholderCorruption()
    {
        string origSimple = @"\@ FLAG:0 == 1 ? 無所属 # 変更 \@";
        Assert.DoesNotContain(TranslationLinter.ValidateCommit(origSimple, @"\@ FLAG:0 == 1 ? 无所属 # 变更 \@", "PRINTFORM"), i => i.Severity == LintSeverity.Error);
        Assert.Contains(TranslationLinter.ValidateCommit(origSimple, @"\@ FLAG:1 == 1 ? 无所属 # 变更 \@", "PRINTFORM"), i => i.Severity == LintSeverity.Error);
        Assert.Contains(TranslationLinter.ValidateCommit(origSimple, @"\@ FLAG:0 == 1 ? 无所属 # 变更", "PRINTFORM"), i => i.Severity == LintSeverity.Error);

        string origNested = @"\@ A ? %CALLNAME:TARGET%は好き # %CALLNAME:TARGET%が嫌い \@";
        Assert.DoesNotContain(TranslationLinter.ValidateCommit(origNested, @"\@ A ? 喜欢%CALLNAME:TARGET% # 讨厌%CALLNAME:TARGET% \@", "PRINTFORM"), i => i.Severity == LintSeverity.Error);
        Assert.Contains(TranslationLinter.ValidateCommit(origNested, @"\@ A ? 喜欢对方 # 讨厌%CALLNAME:TARGET% \@", "PRINTFORM"), i => i.Severity == LintSeverity.Error);
    }

    [Fact]
    public void CommitIr_PartialRetry_SkipsAlreadyTranslated_AndSupportsAllowPartial()
    {
        string root = Path.Combine(Path.GetTempPath(), $"era_partial_{Guid.NewGuid():N}");
        string erbDir = Path.Combine(root, "ERB", "SYSTEM");
        string csvDir = Path.Combine(root, "CSV");
        string dbPath = Path.Combine(root, "eratrans.db");
        Directory.CreateDirectory(erbDir);
        Directory.CreateDirectory(csvDir);

        File.WriteAllText(Path.Combine(erbDir, "MAIN.ERB"), """
            @SYSTEM_TITLE
            PRINTL 最初のメッセージ
            PRINTFORML \@ FLAG:0 == 1 ? 無所属 # 変更 \@
            """);

        try
        {
            var bundle = new AstExtractor().ExtractFromGame(root);
            using var store = new SqliteStore(dbPath);
            store.SaveExtraction(bundle);

            var proto = new PrunedIrProtocol();
            var payload = proto.BuildNextIr(store, TranslationTier.L1_CoreSkeleton, maxChars: 12000, maxEntries: 50);
            Assert.NotNull(payload);
            Assert.Equal(2, payload!.ItemCount);

            string mapJson = JsonSerializer.Serialize(payload.IdMap);
            var ids = payload.IdMap.Keys.ToList();

            // 1. 仅提交第1条且 allowPartial=false 时，第2条仍在 Pending，应报 Missing translation
            string firstOnlyJson = JsonSerializer.Serialize(new Dictionary<string, string>
            {
                [ids[0]] = "第一条消息"
            });
            var firstNode = JsonNode.Parse(JsonSerializer.Serialize(proto.CommitIr(store, firstOnlyJson, mapJson)))!;
            Assert.False(firstNode["ok"]!.GetValue<bool>());
            Assert.Equal(1, firstNode["acceptedCount"]!.GetValue<int>());
            Assert.Equal(1, firstNode["linterRejectedCount"]!.GetValue<int>());

            // 2. 使用同一份 idmap 仅补交第2条（含三元内联条件译文）时，已翻译的第1条应自动跳过不再报错
            string secondOnlyJson = JsonSerializer.Serialize(new Dictionary<string, string>
            {
                [ids[1]] = @"\@ FLAG:0 == 1 ? 无所属 # 变更 \@"
            });
            var retryNode = JsonNode.Parse(JsonSerializer.Serialize(proto.CommitIr(store, secondOnlyJson, mapJson)))!;
            Assert.True(retryNode["ok"]!.GetValue<bool>());
            Assert.Equal(1, retryNode["acceptedCount"]!.GetValue<int>());
            Assert.Equal(0, retryNode["linterRejectedCount"]!.GetValue<int>());

            // 3. allowPartial=true 时，即使漏掉未翻译条目也应允许局部提交且不报 Missing
            string emptyPartialJson = "{}";
            var allowPartialNode = JsonNode.Parse(JsonSerializer.Serialize(proto.CommitIr(store, emptyPartialJson, mapJson, allowPartial: true)))!;
            Assert.True(allowPartialNode["ok"]!.GetValue<bool>());
            Assert.Equal(0, allowPartialNode["linterRejectedCount"]!.GetValue<int>());
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void CommitIr_AcceptsFullNextIrPayloadAsMap_AndStripsMarkdownFences()
    {
        string root = Path.Combine(Path.GetTempPath(), $"era_ir_ergo_{Guid.NewGuid():N}");
        string erbDir = Path.Combine(root, "ERB", "SYSTEM");
        string dbPath = Path.Combine(root, "eratrans.db");
        Directory.CreateDirectory(erbDir);

        File.WriteAllText(Path.Combine(erbDir, "MAIN.ERB"), """
            @SYSTEM_TITLE
            PRINTL 最初のメッセージ
            """);

        try
        {
            var bundle = new AstExtractor().ExtractFromGame(root);
            using var store = new SqliteStore(dbPath);
            store.SaveExtraction(bundle);

            var proto = new PrunedIrProtocol();
            var payload = proto.BuildNextIr(store, TranslationTier.L1_CoreSkeleton, maxChars: 12000, maxEntries: 50);
            Assert.NotNull(payload);

            string fullPayloadJson = JsonSerializer.Serialize(payload);
            string firstId = payload.IdMap.Keys.First();
            string fencedAiJson = $"```json\n{{\"{firstId}\": \"第一条消息\"}}\n```";

            var result = proto.CommitIr(store, fencedAiJson, fullPayloadJson);
            Assert.True(result.Ok);
            Assert.Equal(1, result.AcceptedCount);
            Assert.Equal(0, result.LinterRejectedCount);
            Assert.Equal(0, result.StoreRejectedCount);
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void BuildNextIr_EmitsTwoCharAlphanumericIds_AndCommitIrReportsGlossaryWarningWithoutBlocking()
    {
        string root = Path.Combine(Path.GetTempPath(), $"era_ir_shortid_{Guid.NewGuid():N}");
        string erbDir = Path.Combine(root, "ERB", "SYSTEM");
        string csvDir = Path.Combine(root, "CSV");
        string dbPath = Path.Combine(root, "eratrans.db");
        Directory.CreateDirectory(erbDir);
        Directory.CreateDirectory(csvDir);

        File.WriteAllText(Path.Combine(csvDir, "Abl.csv"), "0,親密\n1,従順\n");
        File.WriteAllText(Path.Combine(erbDir, "MAIN.ERB"), """
            @SYSTEM_TITLE
            PRINTL 親密が上がった
            PRINTFORML [99] %CALLNAME:MASTER%の従順Lv
            PRINTFORML {MARK:親密}
            """);

        try
        {
            var bundle = new AstExtractor().ExtractFromGame(root);
            using var store = new SqliteStore(dbPath);
            store.SaveExtraction(bundle);
            store.UpsertGlossaryEntries([
                new GlossaryEntry("ABL", "親密", "亲密度", Verified: true),
                new GlossaryEntry("ABL", "従順", "顺从", Verified: true)
            ]);

            var proto = new PrunedIrProtocol();
            // 先完成 CSV chunk（这里故意把 CSV 留给上面已写入的术语表，直接测 ERB）
            var csvPayload = proto.BuildNextIr(store, TranslationTier.L1_CoreSkeleton, maxChars: 12000, maxEntries: 50);
            Assert.NotNull(csvPayload);
            store.CommitTranslations(csvPayload!.IdMap.Select(kv => new AgentCommitItem(kv.Value.Hash, kv.Key == "x" ? "" : (kv.Value.Original == "親密" ? "亲密度" : "顺从"))).ToList(), strict: true);

            var erbPayload = proto.BuildNextIr(store, TranslationTier.L1_CoreSkeleton, maxChars: 12000, maxEntries: 50);
            Assert.NotNull(erbPayload);
            Assert.Equal(3, erbPayload!.ItemCount);

            // 验证所有 ID 均为 2 位数字+字母混杂短 ID（1 个数字 + 1 个大写字母）
            foreach (string id in erbPayload.IdMap.Keys)
            {
                Assert.Equal(2, id.Length);
                Assert.True(id.Count(char.IsDigit) == 1 && id.Count(c => c is >= 'A' and <= 'Z') == 1,
                    $"Expected 2-char digit+letter ID, got '{id}'");
                Assert.Contains($"[{id}]", erbPayload.IrPrompt);
            }

            // 提交译文：第1条故意不用“亲密度”而用“好感”，第2条正确用“顺从”，第3条仅在占位符内含“親密”
            // 并且测试小写 key（如 2a）也能正常匹配 2A
            var aiDict = new Dictionary<string, string>();
            foreach (var (id, meta) in erbPayload.IdMap)
            {
                if (meta.Original.Contains("親密が上がった"))
                    aiDict[id.ToLowerInvariant()] = "好感提升了";
                else if (meta.Original.Contains("従順Lv"))
                    aiDict[id] = "[99] %CALLNAME:MASTER%的顺从Lv";
                else
                    aiDict[id] = "{MARK:親密}";
            }

            var report = proto.CommitIr(store, JsonSerializer.Serialize(aiDict), JsonSerializer.Serialize(erbPayload.IdMap));
            Assert.True(report.Ok);
            Assert.Equal(3, report.AcceptedCount);
            Assert.Equal(0, report.LinterRejectedCount);
            Assert.Equal(1, report.WarningCount);
            Assert.NotNull(report.Warnings);
            Assert.Contains(report.Warnings!, w => w.Reason.StartsWith("GLOSSARY_INCONSISTENCY:") && w.Original.Contains("親密が上がった"));
            Assert.DoesNotContain(report.Warnings!, w => w.Original == "{MARK:親密}");
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void BuildNextIr_PrioritizesL1CsvBeforeTargetTierErb_WhenCsvFirstIsTrue()
    {
        string root = Path.Combine(Path.GetTempPath(), $"era_csvfirst_{Guid.NewGuid():N}");
        string erbDir = Path.Combine(root, "ERB", "SHOP");
        string csvDir = Path.Combine(root, "CSV");
        string dbPath = Path.Combine(root, "eratrans.db");
        Directory.CreateDirectory(erbDir);
        Directory.CreateDirectory(csvDir);

        File.WriteAllText(Path.Combine(csvDir, "Abl.csv"), "0,親密\n");
        File.WriteAllText(Path.Combine(erbDir, "SHOP.ERB"), """
            @SHOP_MAIN
            PRINTL ショップ画面
            """);

        try
        {
            var bundle = new AstExtractor().ExtractFromGame(root);
            using var store = new SqliteStore(dbPath);
            store.SaveExtraction(bundle);

            var proto = new PrunedIrProtocol();
            // Request L2 directly with csvFirst=true: should still pull L1 CSV first
            var first = proto.BuildNextIr(store, TranslationTier.L2_ReachableGameplay, csvFirst: true);
            Assert.NotNull(first);
            Assert.Equal(TranslationTier.L1_CoreSkeleton, first!.Tier);
            Assert.Contains("Abl.csv", first.RelFile, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void BuildNextIr_IncludesCsvEntriesInTargetTier_WhenCsvFirstIsFalse()
    {
        string root = Path.Combine(Path.GetTempPath(), $"era_nocsvfirst_{Guid.NewGuid():N}");
        string csvDir = Path.Combine(root, "CSV");
        string dbPath = Path.Combine(root, "eratrans.db");
        Directory.CreateDirectory(csvDir);

        File.WriteAllText(Path.Combine(csvDir, "Abl.csv"), "0,親密\n");

        try
        {
            var bundle = new AstExtractor().ExtractFromGame(root);
            using var store = new SqliteStore(dbPath);
            store.SaveExtraction(bundle);

            var proto = new PrunedIrProtocol();
            var chunk = proto.BuildNextIr(store, TranslationTier.L1_CoreSkeleton, csvFirst: false);
            Assert.NotNull(chunk);
            Assert.Contains("Abl.csv", chunk!.RelFile, StringComparison.OrdinalIgnoreCase);
            Assert.Contains(chunk.IdMap, kv => kv.Value.Original == "親密");
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void CommitTranslations_DetectsGlossaryInconsistency_WhenCsvAndErbCommittedInSameBatch()
    {
        string root = Path.Combine(Path.GetTempPath(), $"era_samebatch_{Guid.NewGuid():N}");
        string erbDir = Path.Combine(root, "ERB");
        string csvDir = Path.Combine(root, "CSV");
        string dbPath = Path.Combine(root, "eratrans.db");
        Directory.CreateDirectory(erbDir);
        Directory.CreateDirectory(csvDir);

        File.WriteAllText(Path.Combine(csvDir, "Abl.csv"), "0,親密\n");
        File.WriteAllText(Path.Combine(erbDir, "MAIN.ERB"), """
            @EVENTFIRST
            PRINTL 親密が上がった
            """);

        try
        {
            var bundle = new AstExtractor().ExtractFromGame(root);
            using var store = new SqliteStore(dbPath);
            store.SaveExtraction(bundle);

            var csvItem = store.GetNextWorkChunk(TranslationTier.L1_CoreSkeleton, csvOnly: true)!.Items.Single(i => i.Original == "親密");
            var erbItem = store.GetNextWorkChunk(TranslationTier.L1_CoreSkeleton, csvOnly: false)!.Items.Single(i => i.Original == "親密が上がった");

            // Commit CSV term and conflicting ERB translation in the exact same batch
            var report = store.CommitTranslations(new[]
            {
                new AgentCommitItem(csvItem.Hash, "亲密度", TextStage.Translated),
                new AgentCommitItem(erbItem.Hash, "好感度提升了", TextStage.Translated)
            }, strict: true, checkGlossary: true);

            Assert.Equal(2, report.AcceptedCount);
            Assert.NotNull(report.Warnings);
            Assert.Contains(report.Warnings!, w => w.Code == "GLOSSARY_INCONSISTENCY" && w.TextHash == erbItem.Hash);
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }
}
