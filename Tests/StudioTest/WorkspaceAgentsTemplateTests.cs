// ─────────────────────────────────────────────────────────────────────────────
// WorkspaceAgentsTemplateTests —— 新建工作区的 AGENTS.md 播种（2026-11-15）
//
// 守两条：
//   ① **不覆盖**：用户改过的文件不能被"下次新建"抹掉；
//   ② **关键规则还在**：这份模板存在的意义就是那几条取数规则（一次算完 /
//      剪枝后按 locator 读 / 不原样重跑），谁把它们删了，模板就退化成一张白纸。
// ─────────────────────────────────────────────────────────────────────────────

using FluentAssertions;
using Shared.Services;
using Core.Services;
using Xunit;

namespace StudioTest;

public class WorkspaceAgentsTemplateTests : IDisposable
{
    // 静态开关会被用例改，跑完恢复，避免影响别的测试类
    public void Dispose() => WorkspaceAgentsTemplate.SetSeedingEnabledForTests(true);

    private static string NewDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), "ts-ws-agents", Guid.NewGuid().ToString("N")[..8]);
        return dir;   // 故意不创建：EnsureCreated 要能自己建
    }

    [Fact]
    public void EnsureCreated_WritesTemplate_OnFirstUse()
    {
        var root = NewDir();

        var path = WorkspaceAgentsTemplate.EnsureCreated(root);

        path.Should().NotBeNull();
        File.Exists(path!).Should().BeTrue();
        Path.GetFileName(path!).Should().Be("AGENTS.md");
        File.ReadAllText(path!).Should().Contain("工作区说明");

        // 不带 BOM：这文件会被拼进提示词，BOM 会变成模型看到的一个隐形字符
        var bytes = File.ReadAllBytes(path!);
        bytes[0].Should().NotBe((byte)0xEF, "不该有 UTF-8 BOM");

        Directory.Delete(root, true);
    }

    [Fact]
    public void EnsureCreated_DoesNotOverwrite_UserEdits()
    {
        var root = NewDir();
        Directory.CreateDirectory(root);
        var path = Path.Combine(root, "AGENTS.md");
        File.WriteAllText(path, "我自己写的规则");

        WorkspaceAgentsTemplate.EnsureCreated(root).Should().BeNull("已存在就不该再动它");
        File.ReadAllText(path).Should().Be("我自己写的规则");
    }

    [Fact]
    public void EnsureCreated_IgnoresEmptyRoot()
    {
        WorkspaceAgentsTemplate.EnsureCreated(null).Should().BeNull();
        WorkspaceAgentsTemplate.EnsureCreated("").Should().BeNull();
        WorkspaceAgentsTemplate.EnsureCreated("   ").Should().BeNull();
    }

    [Fact]
    public void Content_KeepsTheRulesThatSaveTokens()
    {
        var text = WorkspaceAgentsTemplate.Content;

        text.Should().Contain("一次算完", "这是压轮次的核心规则");
        text.Should().Contain("locator", "剪枝后要按 locator 读全文，否则模型会重跑");
        text.Should().Contain("不要原样重跑");
        text.Should().Contain("ListDirectory").And.Contain("RunPythonSandbox", "工具选择表必须具体到工具名");
        // ★ 实测补的：模型会自己拼绝对路径（少猜一级 Workspaces/<名>），白跑一轮
        text.Should().Contain("一律相对工作区", "不写这条，它就会自己拼绝对路径");
        text.Should().Contain("留空就是工作区根");
        text.Should().Contain("不要自己拼绝对路径");
        // ★ 实测补的：模型引用旧统计时说"已覆盖"，用户以为出了故障
        text.Should().Contain("注明数据时间", "引用旧数据必须交代时间");
        text.Should().Contain("不要用「已覆盖」");
        text.Length.Should().BeLessThan(4000, "模板每一行都随请求计费，长了没人读也没人改");
    }

    [Fact]
    public void EnsureCreated_IsSkipped_WhenSeedingDisabled()
    {
        var root = NewDir();
        WorkspaceAgentsTemplate.SetSeedingEnabledForTests(false);

        WorkspaceAgentsTemplate.EnsureCreated(root).Should().BeNull("seed=off 时不该偷偷写文件");
        File.Exists(Path.Combine(root, "AGENTS.md")).Should().BeFalse();

        WorkspaceAgentsTemplate.SetSeedingEnabledForTests(true);
        WorkspaceAgentsTemplate.EnsureCreated(root).Should().NotBeNull("打开之后应能补上");
    }

    [Fact]
    public void EnsureCreated_BackfillsExistingWorkspace()
    {
        // "缺失即补"：切进一个没有 AGENTS.md 的存量工作区，应当补一份
        var root = NewDir();
        Directory.CreateDirectory(root);
        Directory.CreateDirectory(Path.Combine(root, "应用开发平台", "V3.0"));

        WorkspaceAgentsTemplate.EnsureCreated(root).Should().NotBeNull();
        File.ReadAllText(Path.Combine(root, "AGENTS.md")).Should().Contain("路径约定");
    }
}
