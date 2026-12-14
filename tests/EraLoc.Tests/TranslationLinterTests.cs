using EraLoc.Core.Models;
using EraLoc.Core.Validation;
using EraLoc.Emuera;
using EraLoc.Store;
using Xunit;

namespace EraLoc.Tests;

public sealed class TranslationLinterTests
{
    [Fact]
    public void DisplayWidth_Counts_HalfWidth_FullWidth_And_Strips_Placeholders()
    {
        Assert.Equal(5, TranslationLinter.GetDisplayWidth("Hello"));
        Assert.Equal(4, TranslationLinter.GetDisplayWidth("中文"));
        Assert.Equal(9, TranslationLinter.GetDisplayWidth("HP: 100点"));
        // 动态占位符剥离后仅计算静态文本宽度
        Assert.Equal(6, TranslationLinter.GetStaticDisplayWidth("%CALLNAME:TARGET%你好呀"));
        Assert.Equal(4, TranslationLinter.GetStaticDisplayWidth("{LOCAL}经验"));
    }

    [Fact]
    public void ValidateFormat_Catches_Dangling_Delimiters_And_Raw_Newlines()
    {
        var rawNl = TranslationLinter.ValidateFormat("こんにちは", "你好\n世界", "PRINTL");
        Assert.Contains(rawNl, i => i.Code == "RAW_NEWLINE" && i.Severity == LintSeverity.Error);

        var unclosedPct = TranslationLinter.ValidateFormat("こんにちは", "%CALLNAME:MASTER 你好", "PRINTFORML");
        Assert.Contains(unclosedPct, i => i.Code == "UNCLOSED_PERCENT" && i.Severity == LintSeverity.Error);

        var unbalancedBrace = TranslationLinter.ValidateFormat("{LOCAL}歳", "{LOCAL岁", "PRINTFORML");
        Assert.Contains(unbalancedBrace, i => i.Code == "UNBALANCED_BRACE" && i.Severity == LintSeverity.Error);

        var unclosedTernary = TranslationLinter.ValidateFormat(@"\@TALENT:恋慕?好き#嫌い\@", @"\@TALENT:恋慕?喜欢#讨厌", "PRINTFORML");
        Assert.Contains(unclosedTernary, i => i.Code == "UNCLOSED_TERNARY" && i.Severity == LintSeverity.Error);

        var droppedTernary = TranslationLinter.ValidateFormat(@"\@FLAG:0?はい#いいえ\@", "是", "PRINTFORML");
        Assert.Contains(droppedTernary, i => i.Code == "UNCLOSED_TERNARY" && i.Severity == LintSeverity.Error);

        // 非 FORM 的普通 PRINTL 中包含字面量 % 应放行
        var literalPct = TranslationLinter.ValidateFormat("確率50%", "概率50%", "PRINTL");
        Assert.Empty(literalPct);

        // 合法 FORM 字符串与转义 \% 应放行
        var validForm = TranslationLinter.ValidateFormat(@"%CALLNAME:MASTER%の確率50\%", @"%CALLNAME:MASTER%的概率50\%", "PRINTFORML");
        Assert.Empty(validForm);
    }

    [Fact]
    public void ValidateCommit_ComparesAgainstOriginal_AllowsLiteralPercentagesInReturnfAndForm()
    {
        // 普通 RETURNF 中的单个与多个字面量 % 应直接放行
        Assert.Empty(TranslationLinter.ValidateCommit("【効果】攻撃力(+30%)", "【效果】攻击力(+30%)", "RETURNF"));
        Assert.Empty(TranslationLinter.ValidateCommit("+20%、防御力+25%", "+20%、防御力+25%", "RETURNF"));

        // 原文本身含单个或多个字面量 % 时，译文同样保留 % 不应触发 UNCLOSED_PERCENT 或 PLACEHOLDER_MISMATCH
        Assert.Empty(TranslationLinter.ValidateCommit("成功率50%", "成功率50%", "PRINTFORML"));
        Assert.Empty(TranslationLinter.ValidateCommit("成功率50%、失敗率50%", "成功率50%、失敗率50%", "PRINTFORML").Select(x => x));
        Assert.Empty(TranslationLinter.ValidateCommit("+20%、攻撃力+25%", "+20%、攻撃力+25%", "PRINTFORML"));
        Assert.Empty(TranslationLinter.ValidateCommit("%CALLNAME:MASTER%は50%の確率で%ABL:0%", "%CALLNAME:MASTER%有50%的概率触发%ABL:0%", "PRINTFORML"));

        // 原文无未闭合 % 但译文引入未闭合 % 时仍应拦截
        var broken = TranslationLinter.ValidateCommit("こんにちは", "%CALLNAME:MASTER 你好", "PRINTFORML");
        Assert.Contains(broken, i => i.Code == "UNCLOSED_PERCENT" && i.Severity == LintSeverity.Error);

        // 不依赖指令白名单：RETURNF @"..." 或自定义函数中的变量缺字母/改字母同样能拦截
        var returnfTypo = TranslationLinter.ValidateCommit("こんばんは、%CALLNAME:MASTER%", "晚上好，%CALNAME:MASTER%", "RETURNF");
        Assert.Contains(returnfTypo, i => i.Code == "PLACEHOLDER_MISMATCH" && i.Severity == LintSeverity.Error);

        var customTypo = TranslationLinter.ValidateCommit("体力{BASE:0}", "体力{BAS:0}", "ADD_HELP_LINE");
        Assert.Contains(customTypo, i => i.Code == "PLACEHOLDER_MISMATCH" && i.Severity == LintSeverity.Error);
    }

    [Fact]
    public void LintOccurrence_Is_CommandAware_No_False_Positive_On_Normal_Dialogue()
    {
        // 普通剧情长句（52 宽度 > 44）不应触发 UI_OVERFLOW 误报
        var dialogueIssues = TranslationLinter.LintOccurrence(
            "今日はとてもいい天気ですね、一緒に出かけましょうか。",
            "今天天气真好啊，要不要一起出去走走呢？顺便去买点东西吧。",
            "PRINTFORML");
        Assert.Empty(dialogueIssues);

        // PRINTC 固定栏宽溢出应报 PRINTC_OVERFLOW
        var printCIssues = TranslationLinter.LintOccurrence(
            "[0] 攻撃",
            "[0] 使用超强力必杀技进行连续攻击",
            "PRINTC",
            maxPrintCWidth: 28);
        Assert.Contains(printCIssues, i => i.Code == "PRINTC_OVERFLOW" && i.Severity == LintSeverity.Warning);

        // PRINTBUTTON 过度膨胀应报 BUTTON_EXPANSION
        var btnIssues = TranslationLinter.LintOccurrence(
            "はい",
            "好的，我完全同意并立刻执行这项操作",
            "PRINTBUTTON");
        Assert.Contains(btnIssues, i => i.Code == "BUTTON_EXPANSION" && i.Severity == LintSeverity.Warning);
    }

    [Fact]
    public void SqliteStore_Commit_Rejects_Format_Defects_And_LintTranslations_Reports_Overflow()
    {
        using var scope = new TestTempScope("eraloc_lint_test_");
        string dbPath = scope.DbPath;
        try
        {
            using var store = new SqliteStore(dbPath);
            var bundle = new ExtractionBundle(
                Functions: [new ExtractedFunction("TEST_FUNC", "ERB/TEST.ERB", true, TranslationTier.L1_CoreSkeleton, 10)],
                Items:
                [
                    new ExtractedItem(
                        TextHash: "h_form",
                        Original: "こんにちは",
                        Tier: TranslationTier.L1_CoreSkeleton,
                        Stage: TextStage.Pending,
                        PlaceholderSig: "",
                        RelFile: "ERB/TEST.ERB",
                        FuncName: "TEST_FUNC",
                        LineNo: 2,
                        SpanStart: 11,
                        SpanEnd: 16,
                        CommandKind: "PRINTFORML",
                        BranchPath: [],
                        CsvField: null),
                    new ExtractedItem(
                        TextHash: "h_printc",
                        Original: "攻撃",
                        Tier: TranslationTier.L1_CoreSkeleton,
                        Stage: TextStage.Pending,
                        PlaceholderSig: "",
                        RelFile: "ERB/TEST.ERB",
                        FuncName: "TEST_FUNC",
                        LineNo: 3,
                        SpanStart: 7,
                        SpanEnd: 9,
                        CommandKind: "PRINTC",
                        BranchPath: [],
                        CsvField: null)
                ]);
            store.SaveExtraction(bundle);

            // 1. 严格提交应拦截未闭合 %
            var badCommit = store.CommitTranslations(
                [new AgentCommitItem("h_form", "你好%CALLNAME:MASTER")],
                strict: true);
            Assert.Equal(0, badCommit.AcceptedCount);
            Assert.Equal(1, badCommit.RejectedCount);
            Assert.Contains("UNCLOSED_PERCENT", badCommit.Rejections[0].Reason);

            // 2. 合法提交 + 超长 PRINTC 提交
            var goodCommit = store.CommitTranslations(
                [
                    new AgentCommitItem("h_form", "你好"),
                    new AgentCommitItem("h_printc", "使用超长名称的特殊物理连续攻击指令")
                ],
                strict: true);
            Assert.Equal(2, goodCommit.AcceptedCount);
            Assert.Equal(0, goodCommit.RejectedCount);

            // 3. 全库 Lint 应检出 PRINTC_OVERFLOW
            var lint = store.LintTranslations(maxPrintCWidth: 28);
            Assert.Equal(2, lint.CheckedOccurrences);
            Assert.Equal(0, lint.ErrorCount);
            Assert.Equal(1, lint.WarningCount);
            Assert.Equal("PRINTC_OVERFLOW", lint.Issues[0].Code);
            Assert.Equal("h_printc", lint.Issues[0].TextHash);
        }
        finally { }
    }

    [Fact]
    public void ValidateCommit_And_StoreRejections_Include_Location_And_Actionable_Hint()
    {
        var emptyIssues = TranslationLinter.ValidateCommit("テスト", "   ", "PRINTL");
        Assert.Contains(emptyIssues, i => i.Code == "EMPTY_TRANSLATION" && !string.IsNullOrWhiteSpace(i.Hint));

        using var scope = new TestTempScope("eraloc_reject_meta_");
        string dbPath = scope.DbPath;
        try
        {
            using var store = new SqliteStore(dbPath);
            var bundle = new ExtractionBundle(
                Functions: [new ExtractedFunction("SHOW_UI", "ERB/UI.ERB", true, TranslationTier.L1_CoreSkeleton, 10)],
                Items:
                [
                    new ExtractedItem(
                        TextHash: "h_btn",
                        Original: "決定",
                        Tier: TranslationTier.L1_CoreSkeleton,
                        Stage: TextStage.Pending,
                        PlaceholderSig: "",
                        RelFile: "ERB/UI.ERB",
                        FuncName: "SHOW_UI",
                        LineNo: 42,
                        SpanStart: 11,
                        SpanEnd: 13,
                        CommandKind: "HTML_PRINT",
                        BranchPath: [],
                        CsvField: null)
                ]);
            store.SaveExtraction(bundle);

            var bad = store.CommitTranslations(
                [new AgentCommitItem("h_btn", "<button value='1'>确定")],
                strict: true);
            Assert.Equal(1, bad.RejectedCount);
            var rej = bad.Rejections[0];
            Assert.Equal("ERB/UI.ERB", rej.RelFile);
            Assert.Equal("SHOW_UI", rej.FuncName);
            Assert.Equal(42, rej.LineNo);
            Assert.Equal("HTML_PRINT", rej.CommandKind);
            Assert.False(string.IsNullOrWhiteSpace(rej.Hint));

            // TextStage.Ignored 允许空译文提交
            var ignored = store.CommitTranslations(
                [new AgentCommitItem("h_btn", "", TextStage.Ignored)],
                strict: true);
            Assert.Equal(1, ignored.AcceptedCount);
            Assert.Equal(0, ignored.RejectedCount);
        }
        finally { }
    }

    [Fact]
    public void CheckGlossaryConsistency_WarnsOnMissingTerm_IgnoresPlaceholders_AndPrefersLongestMatch()
    {
        var hints = new List<GlossaryHint>
        {
            new("ABL", "親密", "亲密度"),
            new("EXP", "経験", "经验值"),
            new("EXP", "絶頂経験", "高潮经验")
        };

        // 1. 静态文本含术语但译文未用对应译名 -> Warning
        var miss = TranslationLinter.CheckGlossaryConsistency("親密が不足しています", "好感度不够", hints, "PRINTL");
        Assert.Single(miss);
        Assert.Equal(LintSeverity.Warning, miss[0].Severity);
        Assert.Equal("GLOSSARY_INCONSISTENCY", miss[0].Code);

        // 2. 术语仅出现在动态占位符内 -> 不误报
        var placeholderOnly = TranslationLinter.CheckGlossaryConsistency(
            "[99]%MARKNAME:3%-{MARK:親密}LV",
            "[99]%MARKNAME:3%-{MARK:親密}LV",
            hints,
            "PRINTFORML");
        Assert.Empty(placeholderOnly);

        // 3. 长词优先匹配：“絶頂経験”匹配“高潮经验”后，不再对子串“経験”误报缺失“经验值”
        var longestMatch = TranslationLinter.CheckGlossaryConsistency(
            "絶頂経験不足",
            "高潮经验不足",
            hints,
            "PRINTL");
        Assert.Empty(longestMatch);

        // 4. 集成到 SqliteStore.LintTranslations
        using var scope2 = new TestTempScope("eraloc_glossary_lint_");
        string dbPath = scope2.DbPath;
        try
        {
            using var store = new SqliteStore(dbPath);
            var bundle = new ExtractionBundle(
                Functions: [new ExtractedFunction("TEST_FUNC", "ERB/TEST.ERB", true, TranslationTier.L1_CoreSkeleton, 10)],
                Items:
                [
                    new ExtractedItem(
                        TextHash: "h_gl",
                        Original: "親密不足",
                        Tier: TranslationTier.L1_CoreSkeleton,
                        Stage: TextStage.Pending,
                        PlaceholderSig: "",
                        RelFile: "ERB/TEST.ERB",
                        FuncName: "TEST_FUNC",
                        LineNo: 5,
                        SpanStart: 7,
                        SpanEnd: 11,
                        CommandKind: "PRINTL",
                        BranchPath: [],
                        CsvField: null)
                ]);
            store.SaveExtraction(bundle);
            store.UpsertGlossaryEntries([new GlossaryEntry("ABL", "親密", "亲密度", Verified: true)]);
            store.CommitTranslations([new AgentCommitItem("h_gl", "好感不足")], strict: true);

            var report = store.LintTranslations();
            Assert.Equal(0, report.ErrorCount);
            Assert.Equal(1, report.WarningCount);
            Assert.Contains(report.Issues, i => i.Code == "GLOSSARY_INCONSISTENCY" && i.Severity == LintSeverity.Warning);
        }
        finally { }

        // 5. 纯假名短词（如 アナ、キス、あなた）不应对普通句子中的子串误报 GLOSSARY_INCONSISTENCY
        var shortKanaHints = new List<GlossaryHint>
        {
            new("ABL", "アナ", "后庭"),
            new("EXP", "キス", "接吻"),
            new("STR", "あなた", "你")
        };
        var noKanaNoise = TranslationLinter.CheckGlossaryConsistency(
            "アナウンスが聞こえる。キッスは初めて。",
            "听到了广播。初吻。",
            shortKanaHints,
            "PRINTL");
        Assert.Empty(noKanaNoise);
    }
}
