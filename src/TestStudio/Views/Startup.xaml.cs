using Shared.Services;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace TestStudio.Views;

public partial class Startup : Window
{
    public Startup()
    {
        InitializeComponent();

        // ★★★ 2026-11-14：这个窗口同样是无边框 + WindowChrome，且「应用启动后」先看到的就是它。
        //   不挂这行，最大化到副屏时窗口会比工作区大 14px（右侧/下侧各被切 7px）。
        BorderlessWindowFix.Attach(this);
    }

    /// <summary>右键点击条目时先选中它，保证「删除项目」作用于光标下的那条，而不是上一次选中项。</summary>
    private void ProductItem_PreviewMouseRightButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (sender is ListBoxItem item)
            item.IsSelected = true;
    }


    // 如果没有使用 WindowChrome 也可以通过此方法实现拖动
    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonDown(e);
        if (e.ButtonState == MouseButtonState.Pressed) this.DragMove();
    }

    // 按钮事件
    private void MinimizeBtn_Click(object sender, RoutedEventArgs e)
    {
        this.WindowState = WindowState.Minimized;
    }

    private void MaximizeBtn_Click(object sender, RoutedEventArgs e)
        => this.WindowState = this.WindowState == WindowState.Maximized
            ? WindowState.Normal
            : WindowState.Maximized;

    private void CloseBtn_Click(object sender, RoutedEventArgs e)
        => this.Close();
}
