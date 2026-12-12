using System.Windows;
using Microsoft.Win32;

namespace GitModule.Infrastructure;

/// <summary>ViewModel 需要的对话框能力。ViewModel 不直接调用 MessageBox，便于测试。</summary>
public interface IGitDialogService
{
    /// <summary>不可逆操作的二次确认。默认按钮应是"取消"。</summary>
    bool Confirm(string message, string title);

    /// <summary>选择文件夹；用户取消返回 null。</summary>
    string? PickFolder(string title);

    /// <summary>输入克隆参数（URL + 目标文件夹）；用户取消返回 null。</summary>
    (string Url, string TargetPath)? RequestClone(string? initialTargetFolder);
}

public sealed class WpfGitDialogService : IGitDialogService
{
    public bool Confirm(string message, string title)
    {
        var owner = Application.Current?.MainWindow;
        var result = owner is null
            ? MessageBox.Show(message, title, MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No)
            : MessageBox.Show(owner, message, title, MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No);
        return result == MessageBoxResult.Yes;
    }

    public string? PickFolder(string title)
    {
        var dialog = new OpenFolderDialog { Title = title };
        var owner = Application.Current?.MainWindow;
        var ok = owner is null ? dialog.ShowDialog() : dialog.ShowDialog(owner);
        return ok == true ? dialog.FolderName : null;
    }

    public (string Url, string TargetPath)? RequestClone(string? initialTargetFolder)
    {
        var owner = Application.Current?.MainWindow;
        var window = new Views.GitCloneWindow(initialTargetFolder)
        {
            Owner = owner is { IsLoaded: true } ? owner : null
        };

        return window.ShowDialog() == true ? (window.Url, window.TargetPath) : null;
    }
}
