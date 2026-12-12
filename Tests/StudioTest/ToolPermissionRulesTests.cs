using Agent.Tools;
using FluentAssertions;
using Xunit;

namespace StudioTest;

/// <summary>
/// 资源级授权规则表（2026-12-04，P1-10）。
///
/// <para><b>要钉的三件事</b>：① 匹配语义是 last-match-wins（不是"第一条命中就停"）；
/// ② 漏配永远是 ask，不是 allow；③ <c>allow</c> 对不可逆档无效 —— 这条是"规则是配置、
/// 不是授权"的唯一实现点，写松了就等于给通配规则发了一张"什么都能做"的通行证。</para>
///
/// <para>写真实文件而不是注入桩：规则表的**失效方式就是文件读错**（字段名、大小写、
/// 注释、尾逗号），只有真走一遍 <c>File.ReadAllText + JsonSerializer</c> 才测得到。</para>
/// </summary>
[Collection("AppDataRoot")]
public class ToolPermissionRulesTests : IDisposable
{
    private readonly string _path = ToolPermissionRules.FilePath;

    public ToolPermissionRulesTests() => Cleanup();

    public void Dispose() => Cleanup();

    private void Cleanup()
    {
        try { if (File.Exists(_path)) File.Delete(_path); } catch { }
        ToolPermissionRules.Reload();
    }

    private void Write(string json)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        File.WriteAllText(_path, json);
        ToolPermissionRules.Reload();
    }

    // ── 默认与容错 ────────────────────────────────────────────────────

    [Fact]
    public void NoFile_MeansAskForEverything()
    {
        var m = ToolPermissionRules.Evaluate("run_shell", "{\"command\":\"dir\"}");

        m.Effect.Should().Be(PermissionEffect.Ask, "没有规则表就是改动前的行为：问一下");
        m.Matched.Should().BeNull();
    }

    [Fact]
    public void BrokenJson_FallsBackToAsk_AndReportsError()
    {
        Write("{ this is not json");

        var m = ToolPermissionRules.Evaluate("run_shell", "{\"command\":\"dir\"}");

        m.Effect.Should().Be(PermissionEffect.Ask, "规则文件坏了绝不能变成放行");
        ToolPermissionRules.LastError.Should().NotBeNull();
    }

    [Fact]
    public void IllegalEffect_IsTreatedAsAsk()
    {
        Write("""{"rules":[{"action":"run_shell","resource":"*","effect":"yes"}]}""");

        ToolPermissionRules.Evaluate("run_shell", "{\"command\":\"dir\"}").Effect
            .Should().Be(PermissionEffect.Ask, "写错一个词就静默放行，是最难查的一类事故");

        ToolPermissionRules.LastError.Should().Contain("effect", "要告警，不能静默");
    }

    // ── 匹配语义 ──────────────────────────────────────────────────────

    [Fact]
    public void LastMatchWins_BroadThenNarrow()
    {
        Write("""
        {"rules":[
          {"action":"run_shell","resource":"*","effect":"ask"},
          {"action":"run_shell","resource":"**build*","effect":"allow"}
        ]}
        """);

        // 注意：本仓只支持单级 *（见 ToolPermissionRules 注释），
        // 所以这里用 "**build*" 是为了验证"星号按字面量通配"，等价于任意前缀 + build + 任意后缀
        ToolPermissionRules.Evaluate("run_shell", "{\"command\":\"dotnet build D:\\\\build\\\\x.csproj\"}").Effect
            .Should().Be(PermissionEffect.Allow, "后面的窄规则必须覆盖前面的宽规则");

        ToolPermissionRules.Evaluate("run_shell", "{\"command\":\"format c:\"}").Effect
            .Should().Be(PermissionEffect.Ask);
    }

    [Fact]
    public void LaterRule_CanNarrowBackToDeny()
    {
        Write("""
        {"rules":[
          {"action":"run_shell","resource":"*","effect":"allow"},
          {"action":"run_shell","resource":"*rm -rf*","effect":"deny"}
        ]}
        """);

        ToolPermissionRules.Evaluate("run_shell", "{\"command\":\"ls -la\"}").Effect
            .Should().Be(PermissionEffect.Allow);

        ToolPermissionRules.Evaluate("run_shell", "{\"command\":\"rm -rf /tmp/x\"}").Effect
            .Should().Be(PermissionEffect.Deny);
    }

    [Fact]
    public void ActionGlob_MatchesToolFamilies()
    {
        Write("""{"rules":[{"action":"run_*","resource":"*","effect":"deny"}]}""");

        ToolPermissionRules.Evaluate("run_shell", "{\"command\":\"dir\"}").Effect.Should().Be(PermissionEffect.Deny);
        ToolPermissionRules.Evaluate("run_script", "{\"script\":\"x\"}").Effect.Should().Be(PermissionEffect.Deny);
        ToolPermissionRules.Evaluate("read_file", "{\"path\":\"a.txt\"}").Effect.Should().Be(PermissionEffect.Ask,
            "规则只该影响它点名的工具族");
    }

    [Fact]
    public void ActionMatch_IsCaseInsensitive()
    {
        Write("""{"rules":[{"action":"Run_Shell","resource":"*","effect":"deny"}]}""");

        ToolPermissionRules.Evaluate("run_shell", "{\"command\":\"dir\"}").Effect
            .Should().Be(PermissionEffect.Deny);
    }

    // ── 资源抽取 ──────────────────────────────────────────────────────

    [Fact]
    public void ExtractResource_PrefersCommandOverOtherFields()
    {
        var r = ToolPermissionRules.ExtractResource("run_shell",
            """{"command":"dotnet test","timeout":600,"encoding":"utf-8"}""");

        r.Should().Be("dotnet test", "拿整份 JSON 匹配会把 timeout/encoding 也算进资源");
    }

    [Fact]
    public void ExtractResource_UsesPathForFileTools()
    {
        ToolPermissionRules.ExtractResource("write_file", """{"path":"D:\\a\\b.txt","content":"一大堆正文"}""")
            .Should().Be(@"D:\a\b.txt", "匹配的该是路径，不是正文");
    }

    [Fact]
    public void ExtractResource_UsesUrlForUrlTools()
    {
        ToolPermissionRules.ExtractResource("read_url", """{"url":"https://example.com/a"}""")
            .Should().Be("https://example.com/a");
    }

    [Fact]
    public void ExtractResource_FallsBackToWholeJson()
    {
        var json = """{"weird":"value"}""";
        ToolPermissionRules.ExtractResource("unknown_tool", json).Should().Be(json,
            "抽不到就退化为原文 —— 宁可规则难写，也不要让「没抽到」变成「放行」");
    }

    [Fact]
    public void ExtractResource_HandlesEmptyAndNull()
    {
        ToolPermissionRules.ExtractResource("x", null).Should().BeEmpty();
        ToolPermissionRules.ExtractResource("x", "").Should().BeEmpty();
    }

    // ── 不可逆档：allow 无效，deny 有效 ───────────────────────────────

    [Fact]
    public void Allow_IsIgnoredForIrreversibleCalls()
    {
        Write("""{"rules":[{"action":"*","resource":"*","effect":"allow"}]}""");

        var m = ToolPermissionRules.Evaluate("delete_sos_version", "{}", isIrreversible: true);

        m.Effect.Should().Be(PermissionEffect.Ask,
            "「不可逆不吃 Auto」同一条铁律：一条通配规则不该让删除操作免审批");
        m.IgnoredAllow.Should().BeTrue("要能说清「命中了 allow 但被忽略」，否则用户以为规则没生效");
    }

    [Fact]
    public void Deny_StillAppliesToIrreversibleCalls()
    {
        Write("""{"rules":[{"action":"*","resource":"*","effect":"deny"}]}""");

        ToolPermissionRules.Evaluate("delete_sos_version", "{}", isIrreversible: true).Effect
            .Should().Be(PermissionEffect.Deny, "收窄永远安全：deny 对任何档位都该生效");
    }

    [Fact]
    public void RegularCall_AllowTakesEffect()
    {
        Write("""{"rules":[{"action":"read_file","resource":"*","effect":"allow"}]}""");

        ToolPermissionRules.Evaluate("read_file", """{"path":"a.txt"}""", isIrreversible: false).Effect
            .Should().Be(PermissionEffect.Allow);
    }

    // ── 其它 ──────────────────────────────────────────────────────────

    [Fact]
    public void GlobMatch_IsLiteralOutsideStar()
    {
        ToolPermissionRules.GlobMatch("a.b", "axb").Should().BeFalse("点号是字面量，不是正则的任意字符");
        ToolPermissionRules.GlobMatch("a*b", "a/b").Should().BeTrue("星号匹配任意字符，含路径分隔符");
        ToolPermissionRules.GlobMatch("", "").Should().BeTrue();
        ToolPermissionRules.GlobMatch("", "x").Should().BeFalse("空模式不该等于「全部」");
    }

    [Fact]
    public void Describe_MentionsRuleAndResource()
    {
        Write("""{"rules":[{"action":"run_shell","resource":"*secret*","effect":"deny","note":"别碰凭据"}]}""");

        var m = ToolPermissionRules.Evaluate("run_shell", "{\"command\":\"cat secret.txt\"}");

        m.Describe().Should().Contain("deny").And.Contain("别碰凭据");
    }
}
