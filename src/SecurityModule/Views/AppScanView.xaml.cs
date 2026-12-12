using System.Windows.Controls;

namespace SecurityModule.Views;

/// <summary>
/// AppScanView.xaml 的交互逻辑
/// </summary>
public partial class AppScanView : UserControl
{
    public AppScanView()
    {
        InitializeComponent();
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
