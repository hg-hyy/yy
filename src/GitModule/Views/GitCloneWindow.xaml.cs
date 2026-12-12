using Microsoft.Win32;
using System.IO;
using System.Windows;

namespace GitModule.Views;

/// <summary>
/// 克隆仓库对话框：收集 URL 与本地目标文件夹。只负责输入，不做任何 Git 操作。
/// </summary>
public partial class GitCloneWindow : Window
{
    public GitCloneWindow(string? initialTargetFolder)
    {
        InitializeComponent();

        if (!string.IsNullOrWhiteSpace(initialTargetFolder))
            TargetBox.Text = initialTargetFolder;

        Loaded += (_, _) => UrlBox.Focus();
    }

    public string Url => UrlBox.Text.Trim();

    public string TargetPath => TargetBox.Text.Trim();

    private void OnBrowseClick(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFolderDialog { Title = "选择克隆到哪个文件夹" };
        if (dialog.ShowDialog(this) == true)
            TargetBox.Text = dialog.FolderName;
    }

    private void OnCloneClick(object sender, RoutedEventArgs e)
    {
        if (Url.Length == 0)
        {
            HintText.Text = "请输入仓库 URL。";
            UrlBox.Focus();
            return;
        }

        if (TargetPath.Length == 0)
        {
            HintText.Text = "请选择本地目标文件夹。";
            TargetBox.Focus();
            return;
        }

        DialogResult = true;
    }

    private void OnCancelClick(object sender, RoutedEventArgs e) => DialogResult = false;
}
