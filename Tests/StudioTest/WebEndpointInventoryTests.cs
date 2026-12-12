using FluentAssertions;
using Xunit;

namespace StudioTest;

/// <summary>
/// Web 宿主的端点清单护栏（2026-12-04，P2-17）。
///
/// <para><b>为什么钉"清单"而不是"拆文件"</b>：<c>AgentWebHost.Start</c> 里 30 个端点与 5 个局部函数
/// 构成一个闭包，物理拆分要连带抽一片、且拆错只表现为"某个端点 404"或"审批落到别人会话"——
/// 两者都不报错。所以这一轮做的是**可发现性**：类注释里的端点清单 + <c>#region</c> 分组 +
/// 本测试钉住端点集合。</para>
///
/// <para><b>这条测试真正防的是什么</b>：改 Web 宿主时最典型的两种事故 ——
/// ① 搬代码时把某个 <c>app.Map*</c> 一起搬丢了（编译通过、运行时 404）；
/// ② 把 <c>ChatCore</c> 复制成两份（/v1/chat 与 /v1/ag-ui 开始走不同逻辑，
///    AG-UI 的中断恢复只在一侧生效）。</para>
/// </summary>
public class WebEndpointInventoryTests
{
    private static string Source()
        => File.ReadAllText(Path.Combine(TestRepo.Root(), "src", "Agent", "Web", "AgentWebHost.cs"));

    [Fact]
    public void AllFiveDomainRegions_ArePresent()
    {
        var src = Source();

        foreach (var region in new[]
                 {
                     "#region 基础元数据 / 用例 / 选择 / 工作区 / 配置",
                     "#region 会话 / 运行 / 审批 / 上下文",
                     "#region 运维视图",
                     "#region 对话 / AG-UI",
                     "#region A2A 服务端",
                 })
            src.Should().Contain(region, $"域分组丢了「{region}」⇒ 30 个端点又变回一坨，找东西只能靠滚");
    }

    [Fact]
    public void KeyEndpoints_AreAllStillRegistered()
    {
        var src = Source();

        // 按域各挑代表：丢任何一个都意味着那一整块被误删
        var required = new[]
        {
            "/healthz", "/v1/meta", "/v1/catalog", "/v1/cases", "/v1/selection",
            "/v1/workspaces", "/v1/agent-config",
            "/v1/sessions", "/v1/runs", "/v1/approvals", "/v1/contexts", "/v1/resources",
            "/v1/usage", "/v1/diagnostics", "/metrics", "/v1/alerts", "/v1/logs",
            "/v1/chat", "/v1/ag-ui",
            "/v1/a2a/tasks/{taskId}/events",
        };

        foreach (var path in required)
            src.Should().Contain($"\"{path}\"", $"端点 {path} 不见了 —— 编译不会报错，只会 404");
    }

    [Fact]
    public void EndpointCount_DoesNotShrink()
    {
        var src = Source();
        var maps = System.Text.RegularExpressions.Regex.Matches(src, @"^\s+app\.Map", System.Text.RegularExpressions.RegexOptions.Multiline).Count;

        // 只防"少"：加端点不该让这条测试变红（那是正常演进）
        maps.Should().BeGreaterThanOrEqualTo(30,
            $"端点注册只剩 {maps} 处（基线 33：30 个 MapGet/Post/Delete + MapA2A / MapWellKnownAgentCard / MapGrpcA2A）");
    }

    [Fact]
    public void ChatCore_IsDefinedOnce()
    {
        var src = Source();
        var defs = System.Text.RegularExpressions.Regex.Matches(src, @"async Task ChatCore\(").Count;

        defs.Should().Be(1,
            "ChatCore 只能有一份：/v1/chat 与 /v1/ag-ui 复制成两份后，AG-UI 的中断恢复只会在其中一侧生效");
    }

    [Fact]
    public void ChatCore_IsStillSharedByBothChatEndpoints()
    {
        var src = Source();

        // 两个端点都必须委托给同一个 ChatCore（而不是各自内联）
        System.Text.RegularExpressions.Regex.Matches(src, @"ChatCore\(ctx").Count
            .Should().BeGreaterThanOrEqualTo(2,
                "/v1/chat 与 /v1/ag-ui 必须共用 ChatCore；各自内联 = 两套流式壳，必然漂移");
    }
}
