using GitModule.Infrastructure;
using GitModule.Models;
using System.Security;
using System.Windows;

namespace GitModule.Views;

/// <summary>
/// 远程凭据输入窗口。模态显示；调用方（后台线程）通过 Dispatcher.Invoke 阻塞等待结果。
/// 密码使用 SecureString，窗口关闭后不保留任何副本。
/// </summary>
public partial class GitCredentialsWindow : Window
{
    public GitCredentialsWindow(string url, string? usernameFromUrl)
    {
        InitializeComponent();
        UrlText.Text = GitRemoteInfo.Sanitize(url);

        if (!string.IsNullOrWhiteSpace(usernameFromUrl))
            UsernameBox.Text = usernameFromUrl;

        Loaded += (_, _) =>
        {
            if (string.IsNullOrEmpty(UsernameBox.Text))
                UsernameBox.Focus();
            else
                PasswordBox.Focus();
        };
    }

    /// <summary>用户确认时返回凭据；取消返回 null。</summary>
    public GitCredential? Credential { get; private set; }

    private void OnOkClick(object sender, RoutedEventArgs e)
    {
        var username = UsernameBox.Text.Trim();
        if (username.Length == 0)
        {
            MessageBox.Show(this, "请输入用户名。", "需要 Git 远程凭据", MessageBoxButton.OK, MessageBoxImage.Information);
            UsernameBox.Focus();
            return;
        }

        var secure = new SecureString();
        foreach (var c in PasswordBox.Password)
            secure.AppendChar(c);
        secure.MakeReadOnly();

        Credential = new GitCredential(username, secure);
        DialogResult = true;
    }

    private void OnCancelClick(object sender, RoutedEventArgs e)
    {
        Credential = null;
        DialogResult = false;
    }
}

/// <summary>
/// UI 版凭据提供者：远程操作在后台线程触发时，把凭据窗口模态弹在 UI 线程上并阻塞等待。
/// 用户取消 → 返回 null → 上层以明确的"未提供凭据/认证失败"结束，不挂住不重试。
/// </summary>
public sealed class UiGitCredentialProvider : IGitCredentialProvider
{
    public GitCredential? GetCredential(string url, string? usernameFromUrl)
    {
        var application = Application.Current;
        if (application is null) return null;

        // 后台线程调用：切到 UI 线程模态弹窗，Invoke 会阻塞当前后台线程直到窗口关闭。
        return application.Dispatcher.Invoke(() =>
        {
            var owner = application.MainWindow;
            var window = new GitCredentialsWindow(url, usernameFromUrl)
            {
                Owner = owner is { IsLoaded: true } ? owner : null
            };
            var result = window.ShowDialog();
            return result == true ? window.Credential : null;
        });
    }
}
