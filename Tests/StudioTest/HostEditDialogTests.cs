using Core.Models;
using DeployModule.ViewModels;
using FluentAssertions;
using Xunit;

namespace StudioTest;

/// <summary>
/// 「编辑主机」复用新增主机的配置弹窗（2026-11-17）.
///
/// <para>用户报的痛点：部署页主机列表里 **用户名 / 密码 / 私钥** 都改不了
/// （DataGrid 只暴露名称/IP/系统/类型/标签）。修法是复用 HostView 弹窗，
/// 编辑模式把已有主机**回填**，保存时**就地改原对象**——不新建实例，
/// 否则进度、状态、选中态与绑定全会丢。</para>
///
/// <para>这里只测无 Prism 依赖的两个入口（BeginEdit / BuildTargetFromForm）：
/// 回填漏一个字段 = 弹窗里显示为空，用户一保存就把真实值清掉。</para>
/// </summary>
public class HostEditDialogTests
{
    private static HostTarget Sample() => new()
    {
        GroupId = "SCWG_1",
        DeviceName = "kylin-a",
        Ip = "10.1.1.5",
        Os = HostOs.Kylin,
        Type = HostType.Publish,
        Tag = HostTag.Test,
        User = "root",
        Password = "old-pwd",
        Port = 2222,
        PrivateKeyPath = "id_ed25519",
        PrivateKeyPassphrase = "pass",
        MonitorEnabled = true,
        MonitorPort = 9100,
    };

    private static HostViewModel NewVm() => new(null!);

    [Fact]
    public void EditMode_PrefillsEveryField()
    {
        var vm = NewVm();

        vm.BeginEdit(Sample());

        vm.Title.Should().Be("编辑主机");
        vm.UserName.Should().Be("root", "用户名必须带出来，否则改不了（这次报障的正是它）");
        vm.PassWord.Should().Be("old-pwd", "密码同理");
        vm.PrivateKeyPath.Should().Be("id_ed25519");
        vm.PrivateKeyPassphrase.Should().Be("pass");
        vm.Port.Should().Be(2222);
        vm.MonitorEnabled.Should().BeTrue();
        vm.MonitorPort.Should().Be(9100);
        vm.Ip.Should().Be("10.1.1.5");
        vm.DeviceName.Should().Be("kylin-a");
        vm.GroupId.Should().Be("SCWG_1");
        vm.Os.Should().Be(HostOs.Kylin);
        vm.Tag.Should().Be(HostTag.Test);
    }

    [Fact]
    public void AddMode_KeepsOriginalTitle_AndReturnsNewInstance()
    {
        var vm = NewVm();
        vm.Title.Should().Be("主机配置");

        vm.Ip = "10.9.9.9";
        vm.UserName = "root";

        var (target, isEdit) = vm.BuildTargetFromForm();

        isEdit.Should().BeFalse();
        target.Ip.Should().Be("10.9.9.9");
        target.User.Should().Be("root");
    }

    [Fact]
    public void EditMode_MutatesTheSameInstance_AndFlagsIsEdit()
    {
        var host = Sample();
        var vm = NewVm();
        vm.BeginEdit(host);

        vm.UserName = "deploy";
        vm.PassWord = "new-pwd";
        vm.Ip = "10.1.1.6";
        vm.MonitorPort = 9200;

        var (target, isEdit) = vm.BuildTargetFromForm();

        isEdit.Should().BeTrue("调用方靠它区分新增/编辑");
        target.Should().BeSameAs(host, "必须就地改原对象，否则列表里的进度/选中态会丢");
        host.User.Should().Be("deploy");
        host.Password.Should().Be("new-pwd");
        host.Ip.Should().Be("10.1.1.6");
        host.MonitorPort.Should().Be(9200);
    }

    [Fact]
    public void EditMode_ClearingPassword_ReallyClearsIt()
    {
        var host = Sample();
        var vm = NewVm();
        vm.BeginEdit(host);

        vm.PassWord = "";   // 用户把密码删空（改用免密私钥）

        var (target, _) = vm.BuildTargetFromForm();

        target.Password.Should().BeEmpty("清空密码要真的生效，否则'改用私钥'根本做不到");
    }

    [Fact]
    public void EditMode_NormalizesBlankPrivateKeyPath()
    {
        var host = Sample();
        var vm = NewVm();
        vm.BeginEdit(host);

        vm.PrivateKeyPath = "   ";

        var (target, _) = vm.BuildTargetFromForm();

        target.PrivateKeyPath.Should().BeEmpty("空白要归一成空串，否则会被当成'指定了私钥'去解析");
    }
}
