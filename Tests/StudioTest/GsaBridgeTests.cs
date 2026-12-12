using System.Xml.Linq;
using Core.Models;
using FluentAssertions;
using Tools.Services;
using Xunit;

namespace StudioTest;

/// <summary>
/// GSA(9392) 接入（2026-11-19）：XML→cmd 转换 + 主/备顺序 + AWVS 账号口令登录。
///
/// <para><b>为什么专门测这一层</b>：GSA 的"连得上但命令全失败"都出在这里 ——
/// 命令名对了、字段名错了，gsad 不会报错，只会返回一个空的 `<x_response/>`。
/// 这类错**不产生任何日志**，只能靠断言。</para>
/// </summary>
public class GsaBridgeTests
{
    // ── GMP XML → GSA cmd + 表单字段 ────────────────────────────────────

    [Fact]
    public void CreateTarget_MapsTextChildrenAndIdAttribute()
    {
        var cmd = GsaCommand.FromXml(XElement.Parse(
            "<create_target><name>扫描目标</name><hosts>1.1.1.1</hosts><port_list id=\"p1\"/></create_target>"));

        cmd.Name.Should().Be("create_target");
        cmd.IsWrite.Should().BeTrue("写操作必须走 multipart，否则 gsad 不认");
        cmd.Fields["name"].Should().Be("扫描目标");
        cmd.Fields["hosts"].Should().Be("1.1.1.1");
        cmd.Fields["port_list_id"].Should().Be("p1", "带 id 属性的子元素要取 id");
    }

    [Fact]
    public void GetReport_MapsRootAttributes()
    {
        var cmd = GsaCommand.FromXml(XElement.Parse("<get_report report_id=\"r1\" format_id=\"f1\"/>"));

        cmd.IsWrite.Should().BeFalse();
        cmd.Fields["report_id"].Should().Be("r1");
        cmd.Fields["format_id"].Should().Be("f1");
    }

    [Fact]
    public void StartTask_IsWrite_AndCarriesTaskId()
    {
        var cmd = GsaCommand.FromXml(XElement.Parse("<start_task task_id=\"t1\"/>"));

        cmd.IsWrite.Should().BeTrue();
        cmd.Fields["task_id"].Should().Be("t1");
    }

    [Fact]
    public void NestedElement_IsFlattened_NotDropped()
    {
        // 静默丢参数比报错更难查：至少把它摊成 父_子
        var cmd = GsaCommand.FromXml(XElement.Parse(
            "<get_reports><tasks task_id=\"t9\"/></get_reports>"));

        cmd.Fields.Should().ContainKey("tasks_task_id");
        cmd.Fields["tasks_task_id"].Should().Be("t9");
    }

    [Fact]
    public void ReadCommands_HaveNoFields()
    {
        var cmd = GsaCommand.FromXml(XElement.Parse("<get_targets/>"));
        cmd.IsWrite.Should().BeFalse();

        // 2026-11-19 真机校准：命令名本身必须作为 `cmd` 字段发出去。
        // 漏了它 gsad 回 `No valid command for gmp.` —— 看起来像"命令不存在"，
        // 实际是"没告诉它要执行哪条命令"（真机上卡了很久）。
        cmd.Fields.Should().ContainKey("cmd").WhoseValue.Should().Be("get_targets");
        cmd.Fields.Count.Should().Be(1, "读命令除 cmd 外不该有别的字段");
    }

    // ── 连接顺序：GSA 主 / GMP 备 ────────────────────────────────────────

    [Fact]
    public void ConnectOrder_IsGsaFirstThenGmp()
    {
        GvmService.PlanOrder(GvmAccessMode.Auto)
            .Should().Equal([GvmAccessMode.Gsa, GvmAccessMode.Gmp],
                "默认 GSA 为主：企业里 9390 常常只监听本机");

        GvmService.PlanOrder(GvmAccessMode.Gsa).Should().Equal([GvmAccessMode.Gsa]);
        GvmService.PlanOrder(GvmAccessMode.Gmp).Should().Equal([GvmAccessMode.Gmp]);
    }

    [Fact]
    public void Config_SeparatesGsaPortFromGmpPort()
    {
        var cfg = new GvmConfig();
        cfg.Port.Should().Be(9390, "GMP 端口");
        cfg.GsaPort.Should().Be(9392, "gsad 端口，与 GMP 不是同一个");
        cfg.AccessMode.Should().Be(GvmAccessMode.Auto);
    }

    [Fact]
    public void GsaClient_HandlesVersionLocally()
    {
        // gsad 24.16 不认 get_version（必回 400）⇒ 必须本地应答，不能发网络
        var code = File.ReadAllText(
            Path.Combine(TestRepo.Root(), "src", "Tools", "Services", "GsaGmpClient.cs"));

        code.Should().Contain("get_version");
        code.Should().Contain("ProtocolVersion");
        code.Should().Contain("MultipartFormDataContent", "写操作必须 multipart");
        code.Should().Contain("X-GVM-Token");
    }

    // ── AWVS 账号口令登录 ───────────────────────────────────────────────

    [Fact]
    public void Awvs_SupportsPasswordLogin_WithSha256AndOrigin()
    {
        var code = File.ReadAllText(
            Path.Combine(TestRepo.Root(), "src", "Tools", "Services", "AwvsApiService.cs"));

        code.Should().Contain("LoginWithPasswordAsync");
        code.Should().Contain("SHA256", "密码要先 sha256 再提交，明文必失败");
        code.Should().Contain("Origin", "缺 Origin/Referer 会被服务端当跨站请求拒掉");
        code.Should().Contain("Referer");
        code.Should().Contain("/graphql/", "登录走站点根，不在 /api/v1 下");

        var cfg = new AwvsConfig();
        cfg.User.Should().BeEmpty();
        cfg.Password.Should().BeEmpty("默认不留任何凭据");
    }
}
