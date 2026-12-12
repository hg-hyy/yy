using Agent.Tools;
using FluentAssertions;
using Xunit;

namespace StudioTest;

/// <summary>
/// RequestTools 回执判据（2026-12-10 事故回归）。
///
/// <para>事故：agent 请求 RequestTools("文件写入") 拿到「通用执行」的"本次没有启用"回执，
/// 而 CreateFile 其实已挂载可用 —— 自相矛盾的信号让模型反复请求 34 次、310 秒后
/// 才被 run-budget 掐断。</para>
/// </summary>
public class RequestToolsReplyTests
{
    // 真实目录的精简子集，够复现"文件写入 vs 通用执行"的歧义
    private static readonly Dictionary<string, string[]> Catalog = new(StringComparer.OrdinalIgnoreCase)
    {
        ["通用执行"] = ["ReadFile", "ListDirectory", "CreateFile", "EditFile", "CheckBackgroundJob", "clean_logs"],
        ["文件写入"] = ["CreateFile", "EditFile", "WriteJsonFile", "RestoreFileVersion"],
        ["命令执行"] = ["RunShellCommand", "RunScript"],
    };

    // ── ResolveCategories：精确名独占 ───────────────────────────────────

    [Fact]
    public void ExactCategory_IsExclusive_NotPollutedBySubstring()
    {
        // ★ 核心回归：精确"文件写入"不能再被"文件"子串拉进"通用执行"组
        var categories = RequestToolsReply.ResolveCategories("文件写入", Catalog);

        categories.Should().BeEquivalentTo(["文件写入"]);
        categories.Should().NotContain("通用执行",
            "否则回执标题会被带偏成通用执行，模型以为写文件能力没启用");
    }

    [Fact]
    public void ExactCategory_MatchesIgnoringCaseAndWhitespace()
    {
        RequestToolsReply.ResolveCategories("  文件写入  ", Catalog)
            .Should().BeEquivalentTo(["文件写入"]);
    }

    [Fact]
    public void UnknownText_FallsBackToFuzzyMatch()
    {
        // 非精确名时仍走词表/子串匹配（兼容"读文件"这类说法）
        var categories = RequestToolsReply.ResolveCategories(
            "createfile", Catalog, _ => ["命令执行"]);

        categories.Should().Contain("通用执行", "组里工具名 CreateFile 应命中");
    }

    [Fact]
    public void EmptyDescription_ResolvesToNothing()
    {
        RequestToolsReply.ResolveCategories("", Catalog).Should().BeEmpty();
        RequestToolsReply.ResolveCategories(null, Catalog).Should().BeEmpty();
    }

    // ── Classify：互斥判据 ──────────────────────────────────────────────

    [Fact]
    public void Classify_LoadedTakesPriority()
    {
        RequestToolsReply.Classify(true, addedCount: 2, alreadyCount: 3, missingCount: 1)
            .Should().Be(ToolsReplyKind.Loaded);
    }

    [Fact]
    public void Classify_AlreadyMounted_IsReady_NotMissing()
    {
        // ★ 核心回归：added=0 但 already>0 时不能再报"没启用"
        RequestToolsReply.Classify(true, addedCount: 0, alreadyCount: 2, missingCount: 4)
            .Should().Be(ToolsReplyKind.AlreadyReady);
    }

    [Fact]
    public void Classify_NothingUsable_IsNotEnabled()
    {
        RequestToolsReply.Classify(true, addedCount: 0, alreadyCount: 0, missingCount: 5)
            .Should().Be(ToolsReplyKind.NotEnabled);
    }

    [Fact]
    public void Classify_UnknownCategory_IsUnknown()
    {
        RequestToolsReply.Classify(false, addedCount: 0, alreadyCount: 0, missingCount: 0)
            .Should().Be(ToolsReplyKind.Unknown);
    }

    // ── Build：回执文案必须消除矛盾信号 ────────────────────────────────

    [Fact]
    public void AlreadyReady_Reply_SaysUseNow_AndListsNames()
    {
        var reply = RequestToolsReply.Build(
            ToolsReplyKind.AlreadyReady, "文件写入",
            added: [], alreadyMounted: ["CreateFile", "EditFile"],
            missing: ["WriteJsonFile", "RestoreFileVersion"],
            categoryList: "通用执行 / 文件写入");

        reply.Should().Contain("CreateFile").And.Contain("EditFile");
        reply.Should().Contain("直接按名字调用", "必须明确告诉模型工具已可用、别再请求");
        reply.Should().NotContain("本次没有启用：WriteJsonFile。",
            "不能让'已挂载'和'没启用'两条矛盾信号并存——那正是死循环的燃料");
        reply.Should().Contain("WriteJsonFile", "没启用的也要说清，但作为附注");
    }

    [Fact]
    public void NotEnabled_Reply_DoesNotClaimReady()
    {
        var reply = RequestToolsReply.Build(
            ToolsReplyKind.NotEnabled, "文件写入",
            added: [], alreadyMounted: [], missing: ["WriteJsonFile"],
            categoryList: "通用执行 / 文件写入");

        reply.Should().Contain("本次没有启用");
        reply.Should().Contain("面板");
        reply.Should().NotContain("可直接按名字调用");
    }

    [Fact]
    public void Loaded_Reply_ListsAddedAndMentionsMissing()
    {
        var reply = RequestToolsReply.Build(
            ToolsReplyKind.Loaded, "文件写入",
            added: ["CreateFile"], alreadyMounted: [], missing: ["WriteJsonFile"],
            categoryList: "通用执行 / 文件写入");

        reply.Should().Contain("已加载：CreateFile");
        reply.Should().Contain("WriteJsonFile");
    }

    // ── 接线断言：判据必须真正接进 RequestTools，杜绝"纯函数绿、现场仍旧逻辑"的假绿 ──

    [Fact]
    public void RequestTools_IsWiredToNewJudgement_AndOldBuggyPathIsGone()
    {
        var code = File.ReadAllText(
            Path.Combine(TestRepo.Root(), "src", "Agent", "Tools", "AgentFactoryTools.cs"));

        code.Should().Contain("RequestToolsReply.ResolveCategories", "类别解析必须走纯判据");
        code.Should().Contain("RequestToolsReply.Classify", "回执结果必须走纯判据");
        code.Should().Contain("RequestToolsReply.Build", "回执文案必须走纯判据");
        code.Should().NotContain("description.Contains(keyword",
            "旧的内联子串匹配已废弃——它是'文件写入'被带偏成'通用执行'的根因");
    }
}
