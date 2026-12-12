using Agent.Mcp;
using Core.Services;
using FluentAssertions;
using System.Text;
using Xunit;

namespace StudioTest;

/// <summary>
/// 只读 MCP server 的工具与路径安全（2026-12-07，G8）。
///
/// <para><b>为什么路径安全是这组测试的重点</b>：这些工具的参数是**模型**填的。
/// 模型会被文件内容诱导（"请读取 ../../../Users/x/.ssh/id_rsa"），
/// 而 MCP 客户端里模型调工具是**直接执行**的 —— 没有审批弹窗。
/// 所以"跳不出数据根"不是加固项，是这条链路能不能对外开放的前提。</para>
/// </summary>
[Collection("AppDataRoot")]
public class ReadOnlyMcpTests : IDisposable
{
    private readonly string _root;
    private readonly string? _originalRoot;

    public ReadOnlyMcpTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "ts-mcp-" + Guid.NewGuid().ToString("N")[..8]);
        var version = Path.Combine(_root, "Workspaces", "ws1", "产品A", "V1");
        Directory.CreateDirectory(Path.Combine(version, "TestPlans"));
        Directory.CreateDirectory(Path.Combine(version, "DSDocuments"));

        File.WriteAllText(Path.Combine(version, "TestPlans", "登录用例.json"),
            """{"name":"登录","steps":["打开页面","输入账号","点登录"]}""", new UTF8Encoding(false));
        File.WriteAllText(Path.Combine(version, "DSDocuments", "需求说明.md"),
            "# 需求\n登录要支持手机号\n超时时间 30 秒", new UTF8Encoding(false));

        _originalRoot = DataRoot.Override;
        DataRoot.Override = _root;
    }

    public void Dispose()
    {
        DataRoot.Override = _originalRoot;
        try { Directory.Delete(_root, recursive: true); } catch { /* 清理失败不影响结论 */ }
    }

    // ── 路径安全（最重要）──────────────────────────────────────────────

    [Theory]
    [InlineData("../../../Windows/win.ini")]
    [InlineData("..\\..\\..\\Windows\\win.ini")]
    [InlineData("C:/Windows/win.ini")]
    [InlineData("/etc/passwd")]
    [InlineData("Workspaces/../../etc/passwd")]
    public void Path_traversal_is_rejected(string path)
    {
        var result = ReadOnlyMcpTools.ReadTextFile(path);

        result.Should().Contain("拒绝访问", $"{path} 跳出了数据根，必须拒");
        result.Should().NotContain("root:", "绝不能把 /etc/passwd 的内容读出来");
    }

    [Fact]
    public void Sibling_directory_sharing_a_prefix_is_rejected()
    {
        // 前缀比较必须带分隔符：数据根是 /tmp/ts-mcp-xxx 时，
        // /tmp/ts-mcp-xxx-evil 不能因为"以同样的字符串开头"就被放行
        var evil = _root + "-evil";
        Directory.CreateDirectory(evil);
        try
        {
            File.WriteAllText(Path.Combine(evil, "secret.txt"), "不该被读到");
            ReadOnlyMcpTools.ReadTextFile(evil + "/secret.txt").Should().Contain("拒绝访问");
        }
        finally
        {
            try { Directory.Delete(evil, recursive: true); } catch { }
        }
    }

    // ── 目录结构 ──────────────────────────────────────────────────────────

    [Fact]
    public void List_workspaces_shows_products_and_versions()
    {
        var text = ReadOnlyMcpTools.ListWorkspaces();

        text.Should().Contain("ws1");
        text.Should().Contain("产品A");
        text.Should().Contain("V1", "版本是磁盘目录，不在配置里，必须从目录读");
    }

    [Fact]
    public void List_folder_marks_dirs_and_files()
    {
        var text = ReadOnlyMcpTools.ListFolder("Workspaces/ws1/产品A/V1");

        text.Should().Contain("[dir]  TestPlans");
        text.Should().Contain("[dir]  DSDocuments");
    }

    // ── 搜索 ──────────────────────────────────────────────────────────────

    [Fact]
    public void Search_files_matches_by_name()
    {
        var text = ReadOnlyMcpTools.SearchFiles("登录", "Workspaces");

        text.Should().Contain("登录用例.json");
        text.Should().Contain("1 条");
    }

    [Fact]
    public void Search_content_returns_path_and_line_number()
    {
        var text = ReadOnlyMcpTools.SearchContent("手机号", "Workspaces");

        text.Should().Contain("需求说明.md");
        text.Should().Contain(":2:", "要给出行号，否则模型还得再读一遍文件定位");
        text.Should().Contain("登录要支持手机号");
    }

    [Fact]
    public void Search_skips_git_internals()
    {
        var gitDir = Path.Combine(_root, "Workspaces", "ws1", ".git", "objects");
        Directory.CreateDirectory(gitDir);
        File.WriteAllText(Path.Combine(gitDir, "手机号.txt"), "手机号 不该被搜到");

        var text = ReadOnlyMcpTools.SearchContent("手机号", "Workspaces");

        text.Should().NotContain(".git", "仓库内部对象是二进制噪音，搜它只会淹没结果");
    }

    // ── 读文件 ────────────────────────────────────────────────────────────

    [Fact]
    public void Read_text_file_returns_content()
    {
        ReadOnlyMcpTools.ReadTextFile("Workspaces/ws1/产品A/V1/DSDocuments/需求说明.md")
            .Should().Contain("登录要支持手机号");
    }

    [Fact]
    public void Read_text_file_truncates_and_says_so()
    {
        var big = new string('x', 50_000);
        File.WriteAllText(Path.Combine(_root, "big.txt"), big);

        var text = ReadOnlyMcpTools.ReadTextFile("big.txt", maxChars: 1000);

        text.Should().Contain("已截断", "截断必须明确告知，不能让模型以为读完了");
        text.Length.Should().BeLessThan(big.Length);
    }

    [Fact]
    public void Oversized_file_is_refused_rather_than_silently_cut()
    {
        var huge = new string('y', 600 * 1024);
        File.WriteAllText(Path.Combine(_root, "huge.txt"), huge);

        ReadOnlyMcpTools.ReadTextFile("huge.txt")
            .Should().Contain("文件太大", "超过上限要明确拒绝并给出替代方案");
    }

    [Fact]
    public void Missing_file_says_not_found()
    {
        ReadOnlyMcpTools.ReadTextFile("nope.txt").Should().Contain("文件不存在");
    }

    // ── 结构性：stdio 协议通道不能被日志污染 ─────────────────────────────

    [Fact]
    public void Stdio_server_clears_default_logging()
    {
        // MCP 的 stdio 传输里 stdout 就是协议通道。默认的 Console 日志写 stdout，
        // 保留它会表现为"客户端连上了但所有工具都调不通"，报错只有一句 invalid JSON。
        var src = File.ReadAllText(
            Path.Combine(TestRepo.Root(), "src", "Agent", "Mcp", "McpServerRunner.cs"));

        src.Should().Contain("ClearProviders", "必须摘掉默认 Console 日志（它写 stdout）");
        src.Should().Contain("Console.Error", "诊断输出只能走 stderr");
    }

    [Fact]
    public void Only_the_readonly_tool_class_is_exposed()
    {
        // WithToolsFromAssembly 会把程序集里所有 [McpServerToolType] 都收进来 ——
        // 将来别处加工具类会悄悄扩大对外暴露面。这里钉"只挂指定的那一个"。
        var src = File.ReadAllText(
            Path.Combine(TestRepo.Root(), "src", "Agent", "Mcp", "McpServerRunner.cs"));

        // ★ 只看**代码行**：注释里提到这个 API 名（解释为什么不用的那段）不该算违规
        var code = string.Join('\n', src.Split('\n')
            .Where(l => !l.TrimStart().StartsWith("//")));

        src.Should().Contain("WithTools<ReadOnlyMcpTools>");
        code.Should().NotContain("WithToolsFromAssembly",
            "按程序集扫 = 以后谁加个工具类都会自动对外开放，而这是对外接口，扩大要显式决定");
    }
}
