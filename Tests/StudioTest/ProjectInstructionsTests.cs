// ─────────────────────────────────────────────────────────────────────────────
// ProjectInstructionsTests —— 工作区 AGENTS.md 的发现与预算（2026-11-15）
//
// 这套测试守的是三条"错了也不会报错、只会悄悄变笨"的规则：
//   ① 顺序：全局 → 工作区 → 子目录，越靠后越具体（冲突时靠模型按这句话判）；
//   ② 预算：先丢**外层**，保最近的 —— 反过来就等于"为了保住通用规则牺牲当前目录"；
//   ③ 开关：off 时一个字都不注入（否则用户关不掉只能改代码）。
// ─────────────────────────────────────────────────────────────────────────────

using Agent.Services;
using FluentAssertions;
using Xunit;

namespace StudioTest;

public class ProjectInstructionsTests
{
    private sealed class Tree : IDisposable
    {
        public string Root { get; }
        public string App { get; }
        public string Workspace { get; }

        public Tree()
        {
            Root = Path.Combine(Path.GetTempPath(), "ts-agents", Guid.NewGuid().ToString("N")[..8]);
            App = Path.Combine(Root, "TestStudio");
            Workspace = Path.Combine(Root, "TestStudio", "Workspaces", "ws1");
            Directory.CreateDirectory(App);
            Directory.CreateDirectory(Workspace);
        }

        public Tree File(string dir, string content, string name = "AGENTS.md")
        {
            Directory.CreateDirectory(dir);
            System.IO.File.WriteAllText(Path.Combine(dir, name), content);
            return this;
        }

        public void Dispose()
        {
            try { Directory.Delete(Root, true); } catch { }
        }
    }

    [Fact]
    public void Discover_OrdersOutermostToInnermost()
    {
        using var t = new Tree();
        t.File(t.App, "全局规则")
         .File(t.Workspace, "工作区规则")
         .File(Path.Combine(t.Workspace, "B项目"), "B 的规则")
         .File(Path.Combine(t.Workspace, "A项目"), "A 的规则");

        var files = ProjectInstructions.Discover(t.App, t.Workspace, depth: 1);

        files.Should().HaveCount(4);
        files[0].Scope.Should().Be("(全局)");
        files[0].Content.Should().Be("全局规则");
        files[1].Scope.Should().Be("(工作区)");
        // 子目录按名字排序，保证同样的磁盘状态每次渲染出同样的前缀（缓存友好）
        files[2].Scope.Should().Be("A项目");
        files[3].Scope.Should().Be("B项目");
        files[^1].Content.Should().Be("B 的规则", "越靠后越具体，B 必须排在 A 之后");
    }

    [Fact]
    public void Discover_PrefersOverrideThenAgentsThenClaude_PerDirectory()
    {
        using var t = new Tree();
        t.File(t.Workspace, "AGENTS 的内容")
         .File(t.Workspace, "CLAUDE 的内容", "CLAUDE.md")
         .File(t.Workspace, "override 的内容", "AGENTS.override.md");

        var files = ProjectInstructions.Discover(null, t.Workspace, depth: 0);

        files.Should().ContainSingle("同目录只取一个候选");
        files[0].Content.Should().Be("override 的内容", "override 优先级最高（临时改本机行为的出口）");

        // 删掉 override 之后应该轮到 AGENTS.md，而不是 CLAUDE.md
        System.IO.File.Delete(Path.Combine(t.Workspace, "AGENTS.override.md"));
        ProjectInstructions.Discover(null, t.Workspace, depth: 0)[0].Content.Should().Be("AGENTS 的内容");
    }

    [Fact]
    public void Discover_DepthZero_IgnoresSubdirectories()
    {
        using var t = new Tree();
        t.File(t.Workspace, "根规则").File(Path.Combine(t.Workspace, "子项目"), "子规则");

        var files = ProjectInstructions.Discover(null, t.Workspace, depth: 0);

        files.Should().ContainSingle();
        files[0].Content.Should().Be("根规则");
    }

    [Fact]
    public void Render_DropsOutermostFirst_AndSaysWhatWasOmitted()
    {
        using var t = new Tree();
        // 全局那条很长、工作区那条很短：预算只够一条时，必须留下**工作区**的
        t.File(t.App, new string('G', 2000))
         .File(t.Workspace, "工作区的关键规则");

        var files = ProjectInstructions.Discover(t.App, t.Workspace, depth: 0);
        var text = ProjectInstructions.Render(files, maxChars: 400);

        text.Should().Contain("工作区的关键规则", "预算紧张时必须保住最具体的那份");
        text.Should().NotContain(new string('G', 2000));
        text.Should().Contain("省略", "丢了谁要让模型知道，否则它以为自己看全了");
        text.Length.Should().BeLessThanOrEqualTo(400);
    }

    [Fact]
    public void Render_TruncatesMostSpecific_WhenItAloneExceedsBudget()
    {
        using var t = new Tree();
        var huge = "开头部分。" + new string('x', 3000) + "结尾部分。";
        t.File(t.Workspace, huge);

        var files = ProjectInstructions.Discover(null, t.Workspace, depth: 0);
        var text = ProjectInstructions.Render(files, maxChars: 500);

        text.Length.Should().BeLessThanOrEqualTo(500);
        text.Should().Contain("开头部分。", "截断保留头部：指令文件通常先给总则");
        text.Should().Contain("截断");
        text.Should().Contain("<project_instructions", "截断之后仍要是合法分节，否则模型读不出边界");
    }

    [Fact]
    public void Render_KeepsPrecedenceSentence_AndPerFilePaths()
    {
        using var t = new Tree();
        t.File(t.Workspace, "工作区规则").File(Path.Combine(t.Workspace, "A项目"), "A 规则");

        var text = ProjectInstructions.Render(
            ProjectInstructions.Discover(null, t.Workspace, depth: 1), maxChars: 4000);

        text.Should().Contain("越靠后越具体", "这条是给模型的冲突裁决依据，不能省");
        text.Should().Contain("不覆盖系统提示", "它不是 system prompt 的一部分，别让模型搞混优先级");
        text.Should().Contain("<project_instructions path=\"AGENTS.md\" scope=\"(工作区)\">");
        text.Should().Contain("path=\"A项目/AGENTS.md\"");
    }

    [Fact]
    public void Discover_EmptyFile_DoesNotFallThroughToNextCandidate()
    {
        using var t = new Tree();
        t.File(t.Workspace, "   ").File(t.Workspace, "CLAUDE 的内容", "CLAUDE.md");

        ProjectInstructions.Discover(null, t.Workspace, depth: 0)
            .Should().BeEmpty("空 AGENTS.md 表示『本目录不加规则』，不该继续去读 CLAUDE.md");
    }

    [Fact]
    public void LoadOptions_ParsesOffBudgetDepth()
    {
        var path = Path.Combine(Path.GetTempPath(), $"agents-md-{Guid.NewGuid():N}.txt");

        ProjectInstructions.LoadOptions(path).Enabled.Should().BeTrue("没有配置文件时默认开启");

        System.IO.File.WriteAllText(path, "budget=1234\ndepth=0\n");
        var o = ProjectInstructions.LoadOptions(path);
        o.MaxChars.Should().Be(1234);
        o.Depth.Should().Be(0);
        o.Enabled.Should().BeTrue();

        System.IO.File.WriteAllText(path, "off\n");
        ProjectInstructions.LoadOptions(path).Enabled.Should().BeFalse();

        System.IO.File.Delete(path);
    }

    [Fact]
    public void Discover_DepthTwo_ReachesProductVersionLevel()
    {
        // 真实工作区是「工作区/产品/版本/分类」三层。depth=1 只能到产品，
        // 想让「V3.0」这一层带自己的规则就必须 depth=2。
        using var t = new Tree();
        t.File(Path.Combine(t.Workspace, "应用开发平台", "V3.0"), "V3.0 的规则");

        ProjectInstructions.Discover(null, t.Workspace, depth: 1).Should().BeEmpty("一层下钻够不到版本目录");
        ProjectInstructions.Discover(null, t.Workspace, depth: 0).Should().BeEmpty();

        var two = ProjectInstructions.Discover(null, t.Workspace, depth: 2);
        two.Should().ContainSingle();
        two[0].Scope.Should().Be("应用开发平台/V3.0");
        two[0].DisplayPath.Should().Be("应用开发平台/V3.0/AGENTS.md", "显示路径用正斜杠且相对工作区");
    }

    [Fact]
    public void Discover_DeeperAlwaysComesAfterShallower()
    {
        using var t = new Tree();
        t.File(t.Workspace, "根")
         .File(Path.Combine(t.Workspace, "产品"), "产品层")
         .File(Path.Combine(t.Workspace, "产品", "V1.0"), "版本层");

        var scopes = ProjectInstructions.Discover(null, t.Workspace, depth: 2).Select(f => f.Scope).ToList();

        scopes.Should().Equal("(工作区)", "产品", "产品/V1.0");
    }
}
