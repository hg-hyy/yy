using Core.Interfaces;
using Core.Models;
using Renci.SshNet;
using Shared.Services;
using Core.Services;
using System.Collections.ObjectModel;
using System.IO;
using Tools.Services;

namespace DeployModule.ViewModels;

public class RemoteItemModel
{
    public string Name { get; set; }
    public string FullPath { get; set; }
    public bool IsDirectory { get; set; }
    public long Size { get; set; }

    public string SizeDisplay
    {
        get
        {
            if (IsDirectory) return "--";
            if (Size < 1024) return $"{Size} B";
            if (Size < 1024L * 1024) return $"{Size / 1024d:F1} KB";
            if (Size < 1024L * 1024 * 1024) return $"{Size / 1024d / 1024:F1} MB";
            return $"{Size / 1024d / 1024 / 1024:F2} GB";
        }
    }

    public string Icon => IsDirectory ? "📁" : "📄";
    public string Color => IsDirectory ? "#FAD000" : "#94A3B8"; // 文件夹黄色，文件灰色
}

public class FtpPathViewModel : BindableBase, IDialogAware
{
    private readonly IStorageService _storage;
    private CancellationTokenSource? _loadCts;

    public string Title => "选择远程仓库目录";

    private string _currentPath = "/";
    /// <summary>当前已成功加载的目录（点“确定”时返回的就是它）。</summary>
    public string CurrentPath
    {
        get => _currentPath;
        set => SetProperty(ref _currentPath, value);
    }

    private string _pathInput = "/";
    /// <summary>可编辑路径输入框：支持直接从终端/资源管理器粘贴路径后回车跳转。</summary>
    public string PathInput
    {
        get => _pathInput;
        set => SetProperty(ref _pathInput, value);
    }

    private string _errorMessage = string.Empty;
    public string ErrorMessage
    {
        get => _errorMessage;
        set
        {
            if (SetProperty(ref _errorMessage, value))
                RaisePropertyChanged(nameof(HasError));
        }
    }

    public bool HasError => !string.IsNullOrEmpty(ErrorMessage);

    private bool _isBusy;
    public bool IsBusy
    {
        get => _isBusy;
        set
        {
            if (!SetProperty(ref _isBusy, value)) return;

            NavigateToPathCommand?.RaiseCanExecuteChanged();
            RefreshCommand?.RaiseCanExecuteChanged();
            GoBackCommand?.RaiseCanExecuteChanged();
            ConfirmCommand?.RaiseCanExecuteChanged();
        }
    }

    private bool _isPathValid = true;
    public bool IsPathValid
    {
        get => _isPathValid;
        set
        {
            if (SetProperty(ref _isPathValid, value))
                ConfirmCommand?.RaiseCanExecuteChanged();
        }
    }

    public ObservableCollection<RemoteItemModel> Items { get; } = new();

    public DelegateCommand<RemoteItemModel> OpenFolderCommand { get; }
    public DelegateCommand GoBackCommand { get; }
    public DelegateCommand NavigateToPathCommand { get; }
    public DelegateCommand RefreshCommand { get; }
    public DelegateCommand ConfirmCommand { get; }
    public DelegateCommand CancelCommand { get; }

    public FtpPathViewModel(IStorageService storage)
    {
        _storage = storage;

        OpenFolderCommand = new DelegateCommand<RemoteItemModel>(OnOpenFolder);

        GoBackCommand = new DelegateCommand(
            () => _ = LoadItemsAsync(RemotePathHelper.GetParent(CurrentPath)),
            () => !IsBusy);

        // 粘贴路径后点“跳转”或直接回车，都会走到这里
        NavigateToPathCommand = new DelegateCommand(
            () => _ = NavigateAsync(PathInput),
            () => !IsBusy);

        RefreshCommand = new DelegateCommand(
            () => _ = LoadItemsAsync(CurrentPath),
            () => !IsBusy);

        ConfirmCommand = new DelegateCommand(OnConfirm, () => !IsBusy && IsPathValid);

        CancelCommand = new DelegateCommand(OnCancel);
    }

    public DialogCloseListener RequestClose { get; } = new();

    public bool CanCloseDialog() => true;

    public void OnDialogOpened(IDialogParameters parameters)
    {
        // 默认打开当前配置的仓库目录，而不是永远从根目录开始
        string initial = parameters?.GetValue<string>("InitialPath") ?? string.Empty;

        if (string.IsNullOrWhiteSpace(initial))
            initial = _storage.ConfigModel.DeployConfig.RemotePath;

        string normalized;
        try
        {
            normalized = RemotePathHelper.Normalize(initial);
        }
        catch (Exception ex)
        {
            normalized = "/";
            ErrorMessage = ex.Message;
        }

        CurrentPath = normalized;
        PathInput = normalized;

        _ = LoadItemsAsync(normalized);
    }

    public void OnDialogClosed()
    {
        try { _loadCts?.Cancel(); }
        catch (ObjectDisposedException) { /* ignore */ }

        _loadCts = null;
    }

    /// <summary>归一化用户粘贴的路径并跳转；失败时停留在当前目录并给出提示。</summary>
    private async Task NavigateAsync(string? input)
    {
        string normalized;
        try
        {
            normalized = RemotePathHelper.Normalize(input);
        }
        catch (Exception ex)
        {
            ErrorMessage = ex.Message;
            IsPathValid = false;
            return;
        }

        await LoadItemsAsync(normalized);
    }

    private async Task LoadItemsAsync(string path)
    {
        // 快速连点/连续翻目录时，取消上一次请求，避免旧结果覆盖新结果
        try { _loadCts?.Cancel(); }
        catch (ObjectDisposedException) { /* ignore */ }

        var cts = new CancellationTokenSource();
        _loadCts = cts;

        IsBusy = true;
        ErrorMessage = string.Empty;
        IsPathValid = false;

        try
        {
            var cfg = _storage.ConfigModel.DeployConfig;

            var items = await Task.Run(() =>
            {
                cts.Token.ThrowIfCancellationRequested();

                using var client = CreateClient(cfg);
                client.Connect();

                try
                {
                    cts.Token.ThrowIfCancellationRequested();

                    if (!client.Exists(path))
                        throw new DirectoryNotFoundException($"远程目录不存在：{path}");

                    var attributes = client.GetAttributes(path);
                    if (!attributes.IsDirectory)
                        throw new InvalidOperationException($"远程路径不是目录：{path}");

                    var list = client.ListDirectory(path);

                    return list
                        .Where(f => !f.Name.StartsWith('.'))
                        .Where(f => !f.IsSymbolicLink) // 不跟随符号链接
                        .Select(f => new RemoteItemModel
                        {
                            Name = f.Name,
                            FullPath = f.FullName,
                            IsDirectory = f.IsDirectory,
                            Size = f.Attributes.Size
                        })
                        .OrderByDescending(i => i.IsDirectory)
                        .ThenBy(i => i.Name, StringComparer.OrdinalIgnoreCase)
                        .ToList();
                }
                finally
                {
                    if (client.IsConnected) client.Disconnect();
                }
            }, cts.Token);

            // 过期请求直接丢弃（用户已经跳到别的目录）
            if (_loadCts != cts)
                return;

            Items.Clear();
            foreach (var item in items)
                Items.Add(item);

            CurrentPath = path;
            PathInput = path;
            IsPathValid = true;

            LogService.Instance.AddLog("SFTP", $"读取目录成功: {path}（{items.Count} 项）", "info");
        }
        catch (OperationCanceledException)
        {
            // 正常的取消：不提示错误
        }
        catch (Exception ex)
        {
            if (_loadCts != cts) return;

            Items.Clear();
            CurrentPath = path;
            PathInput = path;
            IsPathValid = false;
            ErrorMessage = ex.Message;

            LogService.Instance.AddLog("SFTP", $"读取目录失败: {path}：{ex.Message}", "error");
        }
        finally
        {
            if (_loadCts == cts)
            {
                _loadCts = null;
                IsBusy = false;
            }

            cts.Dispose();
        }
    }

    private static SftpClient CreateClient(DeployConfig cfg)
    {
        if (string.IsNullOrWhiteSpace(cfg.Host))
            throw new InvalidOperationException("未配置仓库服务器地址。");

        int port = cfg.Port > 0 ? cfg.Port : 22;

        var connectionInfo = new ConnectionInfo(
            cfg.Host,
            port,
            cfg.User,
            new PasswordAuthenticationMethod(cfg.User, cfg.Password))
        {
            Timeout = TimeSpan.FromSeconds(10)
        };

        var client = new SftpClient(connectionInfo)
        {
            OperationTimeout = TimeSpan.FromMinutes(2)
        };

        // 与部署流程一致：校验主机密钥，避免目录弹窗成为中间人攻击入口
        SshKnownHostsStore.Attach(
            client,
            $"{cfg.User}@{cfg.Host}:{port}",
            cfg.SshHostKeyFingerprint,
            msg => LogService.Instance.AddLog("SFTP", msg, "warning"));

        return client;
    }

    // 处理双击事件：文件夹进入下一级
    private void OnOpenFolder(RemoteItemModel item)
    {
        if (item == null || !item.IsDirectory) return;

        PathInput = item.FullPath;
        _ = LoadItemsAsync(item.FullPath);
    }

    private void OnConfirm()
    {
        try
        {
            string normalized = RemotePathHelper.Normalize(CurrentPath);

            var parameters = new DialogParameters
            {
                { "SelectedPath", normalized }
            };

            RequestClose.Invoke(parameters, ButtonResult.OK);
        }
        catch (Exception ex)
        {
            ErrorMessage = ex.Message;
            IsPathValid = false;
        }
    }

    private void OnCancel()
    {
        RequestClose.Invoke(ButtonResult.Cancel);
    }
}
