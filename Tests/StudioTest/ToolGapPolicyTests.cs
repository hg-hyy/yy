// ─────────────────────────────────────────────────────────────────────────────
// ToolGapPolicyTests —— 模式默认工具集迁移 + 缺工具纪律（2026-11-15 报障）
//
// 真机现象：切到测试模式后 GenerateTestCases 未挂载，模型手写一份自定义 JSON
// 落到 TestCases 目录；用户打开时导入器返回 null → 空引用崩溃。
// 这组测试钉住修法的两件可测事实：默认集补齐纯函数、纪律文本的关键约束。
// ─────────────────────────────────────────────────────────────────────────────

using Agent.Services;
using ChatModule.ViewModels;
using Core.Enums;
using Core.Models;
using FluentAssertions;
using Xunit;

namespace StudioTest;

public class ToolGapPolicyTests
{
    [Fact]
    public void TestModeDefaults_ContainGenerationChain()
    {
        var defaults = ChatModeCatalog.DefaultTools(ChatMode.Test);

        defaults.Should().Contain("GenerateTestCases");
        defaults.Should().Contain("GenerateTestPlan");
        defaults.Should().Contain("GenerateSmokeTests");
        defaults.Should().Contain("GenerateReport");

        // 聊天模式不该放行生成链（切模式的价值就在这条边界）
        ChatModeCatalog.DefaultTools(ChatMode.Chat).Should().NotContain("GenerateTestCases");
    }

    [Fact]
    public void MergeDefaults_FillsOldSavedSlotLikeRealConfig()
    {
        // 复刻 Toolconfig.json 里 enabledToolsByMode.test 的老清单
        var saved = new List<string>
        {
            "GetActiveToolsList", "OpenResource", "SummarizeTree", "RunScript",
            "RunShellCommand", "ReadFile", "ListDirectory", "CreateFile"
        };

        int added = ChatModeCatalog.MergeDefaults(saved, ChatModeCatalog.DefaultTools(ChatMode.Test));

        added.Should().BeGreaterThan(0, "老槽位里缺少生成链工具，迁移必须补入");
        saved.Should().Contain("GenerateTestCases");
        saved.Should().Contain("GenerateTestPlan");
        saved.Should().Contain("ReadFile", "补齐不能删掉用户已有的勾选");
    }

    [Fact]
    public void MergeDefaults_IsIdempotentAndCaseInsensitive()
    {
        var saved = new List<string> { "ReadFile", "generatetestcases" };

        int first = ChatModeCatalog.MergeDefaults(saved, ChatModeCatalog.DefaultTools(ChatMode.Test));
        int before = saved.Count;
        int second = ChatModeCatalog.MergeDefaults(saved, ChatModeCatalog.DefaultTools(ChatMode.Test));

        second.Should().Be(0, "第二次迁移不该再补任何东西（否则用户取消的勾选会被偷偷恢复）");
        saved.Count.Should().Be(before);
        // 注意：Contain(string) 是精确匹配；这里要验的是「大小写不同也算同一个」，
        // 所以按 OrdinalIgnoreCase 计数（保留原有小写项，不额外补一份大写的）。
        saved.Count(n => string.Equals(n, "GenerateTestCases", StringComparison.OrdinalIgnoreCase))
            .Should().Be(1, "大小写不同的同名工具不能被当成两个");
        first.Should().BeGreaterThan(0);
    }

    [Fact]
    public void MergeDefaults_KeepsCustomToolsAndHandlesNull()
    {
        var saved = new List<string> { "MyCustomTool" };
        ChatModeCatalog.MergeDefaults(saved, new[] { "ReadFile", "", "  " });

        saved.Should().Contain("MyCustomTool");
        saved.Should().Contain("ReadFile");
        saved.Should().NotContain("");
        ChatModeCatalog.MergeDefaults(new List<string>(), Array.Empty<string>()).Should().Be(0);
    }

    [Fact]
    public void ToolModel_HasVersionSlot_DefaultEmpty()
    {
        var model = new ToolModel();

        model.ModeDefaultToolVersions.Should().NotBeNull().And.BeEmpty();
        model.ModeDefaultToolVersions["TEST"] = 1;
        model.ModeDefaultToolVersions.Should().ContainKey("test", "key 必须大小写不敏感");
    }

    [Fact]
    public void ToolGapPolicy_RequiresAskUserAndForbidsHandWrittenFallback()
    {
        var text = ToolGapPolicy.Text;

        text.Should().Contain("AskUser");
        text.Should().Contain("询问用户");
        text.Should().Contain("RequestTools");
        text.Should().Contain("禁止");
        text.Should().Contain("手写");
        text.Should().Contain("降级");
        text.Should().Contain("CreateFile", "要点名最容易走的那条手写路径");
    }

    [Fact]
    public void DefaultToolsVersion_IsPositive()
    {
        // 版本号是迁移一次性生效的判据；加工具时必须 +1，不许改回 0
        ChatModeCatalog.DefaultToolsVersion.Should().BeGreaterThanOrEqualTo(1);
    }
}
