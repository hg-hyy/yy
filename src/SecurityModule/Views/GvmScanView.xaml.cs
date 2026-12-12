using System.Collections.Specialized;
using System.Windows.Controls;
using SecurityModule.ViewModels;

namespace SecurityModule.Views;

/// <summary>
/// GvmScanView.xaml 的交互逻辑
/// </summary>
public partial class GvmScanView : UserControl
{
    private GvmScanViewModel? _vm;

    public GvmScanView()
    {
        InitializeComponent();

        // ★ 2026-11-20：**不要在构造函数里强转 DataContext**。
        //   Prism 的 AutoWireViewModel 何时把 DataContext 设进来取决于版本/宿主；
        //   原来写 `(GvmScanViewModel)this.DataContext`，一旦此刻还是 null 就是
        //   NullReferenceException —— 整个安全页打不开，而异常会被 XAML 吞成白屏。
        //   改成"先看当前值，再订阅后续变化"。
        DataContextChanged += (_, e) => Attach(e.NewValue as GvmScanViewModel);
        Attach(DataContext as GvmScanViewModel);
    }

    private void Attach(GvmScanViewModel? vm)
    {
        if (vm is null || ReferenceEquals(vm, _vm)) return;

        if (_vm is not null)
            ((INotifyCollectionChanged)_vm.LiveLogs).CollectionChanged -= OnLogsChanged;

        _vm = vm;
        ((INotifyCollectionChanged)vm.LiveLogs).CollectionChanged += OnLogsChanged;
    }

    private void OnLogsChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (e.Action != NotifyCollectionChangedAction.Add) return;

        // ★ 只在"用户本来就在底部"时自动滚。
        //   无条件 ScrollToEnd 会在用户往上翻查历史时把他拽回底部 —— 日志刷得快时非常烦。
        try
        {
            var sv = LogScrollViewer;
            bool nearBottom = sv.ScrollableHeight - sv.VerticalOffset < 24;
            if (nearBottom || sv.ScrollableHeight <= 0)
                sv.ScrollToEnd();
        }
        catch { /* 滚动失败不影响日志本身 */ }
    }

    private void LogTextBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (sender is TextBox textBox)
        {
            // 自动滚动到文本末尾
            textBox.SelectionStart = textBox.Text.Length;
            textBox.ScrollToEnd();
        }
    }
}
