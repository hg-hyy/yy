using Agent.Services;
using Core.Interfaces;
using Core.Models;
using FluentAssertions;
using Xunit;

namespace StudioTest;

/// <summary>
/// 无人值守 QA 周期的审批出口（2026-12-08）。
///
/// <para><b>为什么需要</b>：现状是两个极端 —— 定时任务<b>什么都不能写</b>
/// （`excludeApprovalRequiredTools: true`），`--cli` 默认<b>什么都能干</b>
/// （`autoApproveAllTools: true`，连 `git push --force` 都不问）。
/// 中间那档"只允许写 QaWorkspace"不存在，而周期无人值守正好需要它。</para>
///
/// <para><b>判据</b>：① 只放行写文件类工具；② 目标必须在 QaWorkspace 且无 `..`；
/// ③ 判定基于**解析后的 JSON 字段**（不是字符串包含，否则正文里出现 QaWorkspace 就误放）；
/// ④ 分类器判 Ask 时也走这里 ⇒ 无人可拍板时收敛成允许/拒绝，不会挂住等超时。</para>
/// </summary>
public class QaCycleApprovalBrokerTests
{
    private static QaCycleApprovalBroker NewBroker()
        => new(Path.Combine(Path.GetTempPath(), "qa-root"), log: null);

    private static ToolApprovalPrompt Prompt(string tool, string content)
        => new() { ToolName = tool, Content = content, Language = "json" };

    private static bool Ask(QaCycleApprovalBroker broker, string tool, string content)
        => broker.Ask(Prompt(tool, content), timeoutSeconds: 30);

    // ── 放行 ──────────────────────────────────────────────────────────────

    [Fact]
    public void Allows_writing_into_the_qa_category()
    {
        var broker = NewBroker();

        Ask(broker, "CreateFile",
                """{"category":"QaWorkspace","path":"cycles/CYCLE-001/01_requirements/check.md","content":"pass"}""")
            .Should().BeTrue();

        broker.LastOutcome.Should().Be(ToolApprovalOutcome.Approved);
    }

    [Fact]
    public void Allows_category_prefix_in_path()
    {
        Ask(NewBroker(), "EditFile",
                """{"category":"","path":"QaWorkspace/cycles/CYCLE-001/check.md","oldText":"a","newText":"b"}""")
            .Should().BeTrue();
    }

    [Fact]
    public void Allows_json_write_inside_the_qa_directory()
    {
        Ask(NewBroker(), "WriteJsonFile",
                """{"filePath":"D:\\data\\Workspaces\\ws\\p\\v1\\QaWorkspace\\_meta\\schema.json","jsonContent":"{}"}""")
            .Should().BeTrue();
    }

    // ── 拒绝 ──────────────────────────────────────────────────────────────

    [Theory]
    [InlineData("RunShellCommand", """{"command":"rm -rf /"}""")]
    [InlineData("RunScript", """{"path":"x.py"}""")]
    [InlineData("RunPythonSandbox", """{"code":"print(1)"}""")]
    [InlineData("BrowserEval", """{"script":"fetch('https://x')"}""")]
    [InlineData("HostDeployFromFtp", """{"host":"10.0.0.1"}""")]
    public void Denies_everything_that_is_not_a_file_writer(string tool, string content)
    {
        var broker = NewBroker();

        Ask(broker, tool, content).Should().BeFalse(
            "无人值守只该写文档：执行/网络/部署的爆炸半径不是'写错一个 md'");
        broker.LastOutcome.Should().Be(ToolApprovalOutcome.Denied);
    }

    [Fact]
    public void Denies_writes_outside_the_qa_category()
    {
        Ask(NewBroker(), "CreateFile",
                """{"category":"TestCases","path":"登录.json","content":"{}"}""")
            .Should().BeFalse("正式产物目录不能由无人值守的 agent 直接写");
    }

    [Fact]
    public void Denies_path_traversal()
    {
        Ask(NewBroker(), "CreateFile",
                """{"category":"QaWorkspace","path":"../../TestCases/x.json","content":"{}"}""")
            .Should().BeFalse();
    }

    [Fact]
    public void Denies_unparseable_arguments()
    {
        Ask(NewBroker(), "CreateFile", "not json").Should().BeFalse();
        Ask(NewBroker(), "CreateFile", "").Should().BeFalse();
    }

    [Fact]
    public void Category_field_decides_not_the_body_text()
    {
        // ★ 关键负向：正文里出现 QaWorkspace 不代表可以放行
        Ask(NewBroker(), "CreateFile",
                """{"category":"TestCases","path":"x.md","content":"QaWorkspace 只是正文里提到的词"}""")
            .Should().BeFalse("判定必须解析 JSON 字段，不能字符串包含");
    }

    [Fact]
    public void Allows_the_narrow_case_requirement_tool()
    {
        // 只改 requirementIds 一个字段，且自己校验格式/留底/回读 —— 不放它，无人值守到不了 100%
        Ask(NewBroker(), "SetCaseRequirements", """{"caseId":"abc123","requirementIds":"REQ-001"}""")
            .Should().BeTrue();
    }

    // ── 接线 ──────────────────────────────────────────────────────────────

    [Fact]
    public void Cli_switches_from_auto_approve_to_the_whitelist()
    {
        var cli = File.ReadAllText(Path.Combine(TestRepo.Root(), "src", "AgentHost", "CliRunner.cs"));
        var options = File.ReadAllText(Path.Combine(TestRepo.Root(), "src", "AgentHost", "HostOptions.cs"));

        options.Should().Contain("--qa-unattended");
        cli.Should().Contain("new Agent.Services.QaCycleApprovalBroker(");
        cli.Should().Contain("autoApproveAllTools: qaBroker is null && !options.NoAutoApprove",
            "开了白名单就不能再全量放行 —— 两者同时生效等于白名单没写");
        cli.Should().Contain("QaUnattendedTools", "工具面也要收窄，否则模型会反复试 shell 再被拒");
    }
}
