using Core.Helpers;
using Core.Models;
using Core.Services;
using FluentAssertions;
using Xunit;

namespace StudioTest;

/// <summary>
/// Web 端文件变更/回退（2026-12-08，FreeHand Web UI 借鉴）的契约测试。
///
/// <para>Web 宿主要起 Kestrel + 前端才能端到端，这里沿用 <see cref="WebSecurityTests"/> 的
/// 源码形状断言 + FileHistory 行为测试两段：① 端点确实注册、归属校验 fail-closed、
/// 显式传归一化 key；② <see cref="FileHistory.ListSession"/> / <see cref="FileHistory.RestoreSession"/>
/// 在指定 sessionId 时不受 AgentSessionScope 污染（HTTP 请求栈里没有会话作用域）。</para>
/// </summary>
[Collection("AppDataRoot")]
public class WebFileHistoryTests : IDisposable
{
    private readonly string _root;
    private readonly string? _originalRoot;

    public WebFileHistoryTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "ts-webfh-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(_root);
        _originalRoot = DataRoot.Override;
        DataRoot.Override = _root;
    }

    public void Dispose()
    {
        DataRoot.Override = _originalRoot;
        AgentSessionScope.Use(null).Dispose();
        try { Directory.Delete(_root, recursive: true); } catch { /* 清理失败不影响结论 */ }
    }

    private static string HostSource()
        => File.ReadAllText(Path.Combine(TestRepo.Root(), "src", "Agent", "Web", "AgentWebHost.cs"));

    private string Write(string relative, string content)
    {
        var path = Path.Combine(_root, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content, new System.Text.UTF8Encoding(false));
        return path;
    }

    // ── 端点接线 ──────────────────────────────────────────────────────────

    [Fact]
    public void Both_endpoints_are_registered()
    {
        var src = HostSource();
        src.Should().Contain("app.MapGet(\"/v1/sessions/{key}/file-changes\"",
            "列表端点不见了 —— 编译不会报错，只会 404");
        src.Should().Contain("app.MapPost(\"/v1/sessions/{key}/file-changes/restore\"",
            "回退端点不见了 —— Web 用户改坏文件后没有任何自救手段");
    }

    [Fact]
    public void Both_endpoints_normalize_the_key_and_reuse_FileHistory()
    {
        var src = HostSource();
        var list = EndpointBlock(src,
            "MapGet(\"/v1/sessions/{key}/file-changes\"",
            "MapPost(\"/v1/sessions/{key}/file-changes/restore\"");
        var restore = EndpointBlock(src,
            "MapPost(\"/v1/sessions/{key}/file-changes/restore\"",
            "MapGet(\"/v1/runs/resumable\"");

        foreach (var block in new[] { list, restore })
        {
            block.Should().Contain("NormalizeKey(key)",
                "key 必须归一化，否则前端的 web- 前缀与宿主 key 对不上");
        }

        list.Should().Contain("FileHistory.ListSession(sid)",
            "列表必须复用 FileHistory，不另扫 meta.json");
        restore.Should().Contain("FileHistory.RestoreSession(sid",
            "回退必须复用 FileHistory，继承回退前留底 / 新建标记=删除等铁律");
        // ★ 2026-12-09（G9）：force 必须来自请求参数，且默认 false —— 默认不覆盖跨会话冲突
        restore.Should().Contain("force == true",
            "只有显式 force 才允许覆盖别的会话的改动；写成恒 true 等于没做预检");
        src.Should().NotContain("FileHistory.ListSession(null)");
        src.Should().NotContain("FileHistory.RestoreSession(null)",
            "传 null 会退回进程级全局作用域 —— A 会话能看到 B 会话的改动");
    }

    /// <summary>分别切出两个端点的闭包体 —— 合在一起检查会假绿（拆掉一个、另一个还在）。</summary>
    private static string EndpointBlock(string source, string signature, string nextSignature)
    {
        var start = source.IndexOf($"app.{signature}", StringComparison.Ordinal);
        start.Should().BeGreaterThanOrEqualTo(0, $"端点 {signature} 不存在");
        var end = source.IndexOf($"app.{nextSignature}", start + 1, StringComparison.Ordinal);
        return source[start..(end > start ? end : source.Length)];
    }

    [Fact]
    public void Each_endpoint_is_fail_closed_on_session_ownership()
    {
        var src = HostSource();
        var list = EndpointBlock(src,
            "MapGet(\"/v1/sessions/{key}/file-changes\"",
            "MapPost(\"/v1/sessions/{key}/file-changes/restore\"");
        var restore = EndpointBlock(src,
            "MapPost(\"/v1/sessions/{key}/file-changes/restore\"",
            "MapGet(\"/v1/runs/resumable\"");

        foreach (var (block, name) in new[] { (list, "列表"), (restore, "回退") })
        {
            // ★ 每个端点各自都要有一份校验：回退是写操作，漏了等于任何令牌都能清别人的文件。
            //   合并断言会假绿 —— 拆掉一个端点的校验，另一个还在，整段字符串仍然匹配。
            block.Should().Contain("!sessionUsers.TryGetValue(sid, out var owner)",
                $"{name}端点：归属未知必须拒绝（fail-closed），不能查不到就放行");
            block.Should().Contain("string.Equals(owner, me, StringComparison.OrdinalIgnoreCase)",
                $"{name}端点：必须按用户相等性校验");
            block.Should().Contain("identity.HasUsers",
                $"{name}端点：单人模式不该被归属校验卡住");
            block.Should().Contain("Results.NotFound",
                $"{name}端点：拒绝时只回 404，连'别人有这个会话'都不泄露");
        }
    }

    // ── 行为：显式 sessionId 不受作用域污染 ──────────────────────────────

    [Fact]
    public void ListSession_with_explicit_id_ignores_the_ambient_scope()
    {
        var a = Write("a.txt", "original-A");
        var b = Write("b.txt", "original-B");

        using (AgentSessionScope.Use("sess-A")) FileHistory.Capture(a);
        using (AgentSessionScope.Use("sess-B")) FileHistory.Capture(b);
        File.WriteAllText(a, "changed-A");
        File.WriteAllText(b, "changed-B");

        // 模拟 HTTP 请求栈：作用域是 C（或压根没有），但端点显式传 sess-A
        using (AgentSessionScope.Use("sess-C"))
        {
            var changes = FileHistory.ListSession("sess-A");
            changes.Should().ContainSingle(c => c.Path == Path.GetFullPath(a));
            changes.Should().NotContain(c => c.Path == Path.GetFullPath(b));
        }
    }

    [Fact]
    public void RestoreSession_with_explicit_id_only_rolls_back_that_session()
    {
        var a = Write("a.txt", "original-A");
        var b = Write("b.txt", "original-B");

        using (AgentSessionScope.Use("sess-A")) FileHistory.Capture(a);
        using (AgentSessionScope.Use("sess-B")) FileHistory.Capture(b);
        File.WriteAllText(a, "changed-A");
        File.WriteAllText(b, "changed-B");

        using (AgentSessionScope.Use("sess-C"))
        {
            var result = FileHistory.RestoreSession("sess-A");
            result.Restored.Should().Be(1);
            result.Conflicts.Should().BeEmpty();
            result.Errors.Should().BeEmpty();
        }

        File.ReadAllText(a).Should().Be("original-A");
        File.ReadAllText(b).Should().Be("changed-B", "别的会话的文件不能被连带回退");
    }
}
