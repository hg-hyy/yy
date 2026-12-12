// ─────────────────────────────────────────────────────────────────────────────
// PLC 通讯面板「连接参数」离屏渲染回归（铁律 11 最小复现台范式）
//
// 背景（2026-11-04 用户报障：连接参数只剩名称，值输入框和说明都不见了）：
//   表单是 2026-11-03 改成按协议描述子动态生成的，ItemsControl 挂在卡片 Grid 的
//   Row=2 却没写 ColumnSpan=3 ⇒ 整张表被塞进 110px 的第 0 列：值列溢出单元格，
//   说明列（* ）分到 0 宽，文字竖排成 12px 一条、行高撑到 457px。
//   源码字符串检查（verify-electrical-ui-contract.js）看不出这种错，所以判据取
//   渲染后的真实视觉树：每个参数都要有可见可点的编辑器，说明要有横向空间。
//   遍历注册表 ⇒ 以后新增协议不用回来加用例。
// ─────────────────────────────────────────────────────────────────────────────
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using ElectricalModule.Services;
using ElectricalModule.ViewModels;
using ElectricalModule.Views;
using FluentAssertions;
using Prism.Mvvm;
using Xunit;

namespace StudioTest;

[Collection("WpfApplication")]
public class PlcCommConnectionFormTests
{
    public PlcCommConnectionFormTests()
    {
        // 测试进程无 App.xaml：由共享宿主加载产品同一批 Shared 字典，
        // 否则 XAML 的 StaticResource 在 parse 期即抛。★ 不再自己 new Application。
        WpfTestApp.EnsureStarted();
    }

    [Theory]
    [MemberData(nameof(RegisteredProtocols))]
    public void ConnectionForm_EveryParamRendersEditableValueAndHint(string protocolKey)
    {
        Exception? err = null;
        var report = new StringBuilder();
        var t = new System.Threading.Thread(() =>
        {
            try
            {
                var vm = new PlcCommDialogViewModel(new PlcCommunicationService()) { ProtocolKey = protocolKey };
                ViewModelLocationProvider.SetDefaultViewModelFactory(_ => vm);
                var dlg = new PlcCommDialog();
                dlg.Measure(new Size(880, 680));
                dlg.Arrange(new Rect(0, 0, 880, 680));
                dlg.UpdateLayout();

                vm.ConnectionFields.Count.Should().BeGreaterThan(0, $"{protocolKey} 的连接参数表单要有字段");

                foreach (var f in vm.ConnectionFields)
                {
                    var editor = dlg.FindVisualChildren<Control>()
                        .Where(c => ReferenceEquals(c.DataContext, f) && c is TextBox or ComboBox or CheckBox)
                        .FirstOrDefault(c => c.Visibility == Visibility.Visible && c.ActualWidth > 80);
                    report.AppendLine($"{f.Label}: kind={f.EditorKind} editor={(editor?.GetType().Name ?? "无")} " +
                                      $"w={editor?.ActualWidth ?? 0:0} 说明宽={HintWidth(dlg, f):0}");
                    editor.Should().NotBeNull($"「{f.Label}」的值输入框必须可见、够宽（kind={f.EditorKind}）");

                    if (string.IsNullOrWhiteSpace(f.Hint)) continue;
                    var hint = dlg.FindVisualChildren<TextBlock>()
                        .Where(x => ReferenceEquals(x.DataContext, f) && x.Text == f.Hint)
                        .OrderByDescending(x => x.ActualWidth)
                        .FirstOrDefault();
                    hint.Should().NotBeNull($"「{f.Label}」的说明「{f.Hint}」要渲染出来");
                    hint!.ActualWidth.Should().BeGreaterThan(120, $"说明列被压扁了（w={hint.ActualWidth:0} h={hint.ActualHeight:0}）");
                    hint.ActualHeight.Should().BeLessThan(100, $"说明竖排成一条了（w={hint.ActualWidth:0} h={hint.ActualHeight:0}）");
                }
            }
            catch (Exception e) { err = e; }
        });
        t.SetApartmentState(System.Threading.ApartmentState.STA);
        t.Start();
        t.Join();

        err.Should().BeNull(report.ToString() + Environment.NewLine + err?.Message);
    }

    private static double HintWidth(DependencyObject root, PlcConnectionField f)
        => root.FindVisualChildren<TextBlock>()
            .Where(x => ReferenceEquals(x.DataContext, f) && x.Text == f.Hint)
            .Select(x => x.ActualWidth)
            .DefaultIfEmpty(0)
            .Max();

    /// <summary>注册表里有什么协议就测什么，不在测试里写死协议名。</summary>
    public static TheoryData<string> RegisteredProtocols()
    {
        var data = new TheoryData<string>();
        foreach (var p in PlcCommunicationService.AvailableProtocols) data.Add(p.Key);
        return data;
    }
}
