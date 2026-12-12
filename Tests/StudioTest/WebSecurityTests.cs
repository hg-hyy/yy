using System.IO;
using System.Text;
using FluentAssertions;
using Xunit;

namespace StudioTest;

/// <summary>
/// Web 宿主三条 P0 安全契约（2026-11-29 深度审计修复）。
/// 这些都是源码形状断言：Web 宿主要起 Kestrel + 前端，端到端太重，钉住关键写法防回潮。
/// 判前剥注释——注释里会提到旧写法（AllowAnyOrigin 等），不剥会误判。
/// </summary>
public class WebSecurityTests
{
    private static string WebHostCode()
    {
        var raw = File.ReadAllText(
            Path.Combine(TestRepo.Root(), "src", "Agent", "Web", "AgentWebHost.cs"), Encoding.UTF8);
        return StripComments(raw);
    }

    private static string StripComments(string text)
    {
        var sb = new StringBuilder();
        foreach (var line in text.Replace("\r\n", "\n").Split('\n'))
        {
            var idx = line.IndexOf("//", StringComparison.Ordinal);
            sb.AppendLine(idx >= 0 ? line[..idx] : line);
        }
        return sb.ToString();
    }

    [Fact]
    public void P0_Cors_DoesNotAllowAnyOrigin()
    {
        var code = WebHostCode();

        code.Should().NotContain("AllowAnyOrigin",
            "★ P0：任意 Origin 等于取消同源保护，恶意网页可跨源读取/触发 /v1/*");
        code.Should().NotContain("AddDefaultPolicy",
            "★ P0：不再配置通配 CORS 策略；同源请求本就不需要 CORS 头");
        code.Should().NotContain("app.UseCors()",
            "★ P0：无策略时不要挂 UseCors()，跨源请求应被浏览器同源策略拦下");
    }

    [Fact]
    public void P0_SharedToken_OnlyInjectedToLoopbackRequests()
    {
        var code = WebHostCode();

        code.Should().Contain("fromLoopback",
            "★ P0：token 是否注入必须取决于请求是否来自回环，而不是监听地址");
        code.Should().Contain("localOnly = isLoopback && fromLoopback",
            "★ P0：反向代理下所有请求都来自 127.0.0.1；只看请求来源会把共享令牌发给任何人");
        code.Should().Contain("identity.HasUsers || !localOnly",
            "★ P0：个人身份模式、非回环监听或非回环请求都不得下发共享 token");
        code.Should().Contain("requiresToken",
            "前端据 requiresToken 提示用户手动填令牌，避免静默 401");
    }

    [Fact]
    public void P0_Approvals_AreScopedToOwningUser()
    {
        var code = WebHostCode();

        // 回执与列表都必须拿 HttpContext 才能知道请求用户
        code.Should().Contain("app.MapPost(\"/v1/approvals/{id}\", (HttpContext ctx",
            "★ P0：审批回执必须能拿到请求用户做归属校验");
        code.Should().Contain("app.MapGet(\"/v1/approvals\", (HttpContext ctx",
            "★ P0：审批列表必须能拿到请求用户做归属过滤");
        code.Should().Contain("sessionUsers.TryGetValue(kv.Key, out var owner)",
            "★ P0：用 session→user 映射校验归属，阻止 B 批准 A 的审批");
        code.Should().Contain("string.Equals(owner, reqUser, StringComparison.OrdinalIgnoreCase)",
            "★ P0：按用户相等性校验，跨用户审批不能结算");

        // ★ 2026-11-30：归属未知时必须**拒绝**。旧写法是 "查不到 owner 就放行"（fail-open），
        //   会话在绑定用户前失败退出会留下无主 broker，那条分支把审批开放给任何持令牌的人。
        code.Should().Contain("!sessionUsers.TryGetValue(kv.Key, out var owner)",
            "★ P0：归属未知（无主 broker）不能结算，必须是 fail-closed");
    }

    [Fact]
    public void P0_SessionDelete_RequiresOwnership()
    {
        var code = WebHostCode();

        code.Should().Contain("app.MapDelete(\"/v1/sessions/{key}\", (HttpContext ctx",
            "★ P0：删除会话是不可逆动作，必须能拿到请求用户做归属校验");
        code.Should().Contain("会话不存在（或不属于当前用户）",
            "★ P0：别人的会话一律 404，连存在与否都不泄露");
    }

    [Fact]
    public void P1_Healthz_DoesNotLeakSessionKeysToRemote()
    {
        var code = WebHostCode();

        code.Should().Contain("sessions = fromLoopback ? keys : null",
            "★ 探活接口不鉴权：对外监听时不能把所有人的会话 key 挂在匿名端点上");
        code.Should().NotContain("ok = true, sessions = hosted.Keys",
            "★ 旧写法在匿名探活接口上无条件返回会话 key 列表");
    }

    /// <summary>
    /// ★ 2026-12-05：事件回放的归属校验必须 fail-closed。
    /// 旧写法 `TryGetValue && owner != me` 在 sessionUsers 查不到时放行 —— 而这张表是进程内的，
    /// 宿主一重启就空 ⇒ 任意令牌都能读任意会话的工具参数与审批内容。
    /// </summary>
    [Fact]
    public void P0_SessionEvents_RequireOwnership()
    {
        var code = WebHostCode();

        code.Should().Contain("app.MapGet(\"/v1/sessions/{key}/events\", (HttpContext ctx",
            "★ 事件回放里有工具参数与审批内容，必须能拿到请求用户做归属校验");
        code.Should().Contain("(!sessionUsers.TryGetValue(sid, out var owner)",
            "★ 查不到归属必须拒绝（fail-closed）：重启后归属表为空，不能拿「没绑定」当「没数据」");
        code.Should().NotContain("&& sessionUsers.TryGetValue(sid, out var owner)",
            "★ 旧写法在查不到归属时放行（fail-open）");
    }

    /// <summary>
    /// ★ 2026-12-05：选择读写端点同样校验归属（旧实现只归一化 key）。
    /// 否则知道别人的 key 就能读到他选了哪些资料、并改写他的产品/版本让下一轮按错基线生成。
    /// </summary>
    [Fact]
    public void P1_Selection_RequiresOwnership()
    {
        var code = WebHostCode();

        code.Should().Contain("app.MapPost(\"/v1/selection\", (HttpContext ctx",
            "★ 选择写端点必须能拿到请求用户");
        code.Should().Contain("var bound = sessionUsers.GetOrAdd(key, me)",
            "★ 首轮未绑定时原子抢占绑定，已绑定且不是我的就拒绝");
    }
}
