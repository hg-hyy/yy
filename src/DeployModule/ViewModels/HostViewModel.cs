using Core.Interfaces;
using Core.Models;
using Shared.Services;
using Core.Services;
using System.Windows;

namespace DeployModule.ViewModels;

public class HostViewModel : BindableBase, IDialogAware
{

    /// <summary>★ 2026-11-17：非空 = 编辑模式（改的是这台已有主机）。</summary>
    private HostTarget? _editing;

    public string Title => _editing is null ? "主机配置" : "编辑主机";

    private string _groupId = "SCWG_1";
    public string GroupId { get => _groupId; set => SetProperty(ref _groupId, value); }


    private string _deviceName;
    public string DeviceName
    {
        get { return _deviceName; }
        set => SetProperty(ref _deviceName, value);
    }
    private string _ip;
    public string Ip
    {
        get { return _ip; }
        set => SetProperty(ref _ip, value);
    }

    private HostOs _os;
    public HostOs Os
    {
        get { return _os; }
        set => SetProperty(ref _os, value);
    }

    private HostType _type;
    public HostType Type
    {
        get { return _type; }
        set => SetProperty(ref _type, value);
    }


    private HostTag _tag = HostTag.Test;
    public HostTag Tag { get => _tag; set => SetProperty(ref _tag, value); }

    private string _userName = "root";
    public string UserName

    {
        get { return _userName; }
        set => SetProperty(ref _userName, value);
    }

    private string _passWord = "aqscwg@OPC";
    public string PassWord

    {
        get { return _passWord; }
        set => SetProperty(ref _passWord, value);
    }

    private int _port = 22;
    public int Port
    {
        get => _port;
        set => SetProperty(ref _port, value);
    }

    /// <summary>
    /// ★ 2026-11-17：免密登录用的私钥。可留空 —— 留空时自动在 %USERPROFILE%\.ssh 下
    /// 找 id_ed25519 / id_ecdsa / id_rsa / id_dsa，找到就用私钥认证（不必再填密码）。
    /// </summary>
    private string _privateKeyPath = string.Empty;
    public string PrivateKeyPath
    {
        get => _privateKeyPath;
        set => SetProperty(ref _privateKeyPath, value);
    }

    /// <summary>私钥口令（私钥带 passphrase 时才填）。留空 = 免口令私钥。</summary>
    private string _privateKeyPassphrase = string.Empty;
    public string PrivateKeyPassphrase
    {
        get => _privateKeyPassphrase;
        set => SetProperty(ref _privateKeyPassphrase, value);
    }

    /// <summary>★ 2026-11-17：同时纳入监控（勾上后保存会派生一条监控条目，指标端口见 MonitorPort）。</summary>
    private bool _monitorEnabled;
    public bool MonitorEnabled
    {
        get => _monitorEnabled;
        set => SetProperty(ref _monitorEnabled, value);
    }

    /// <summary>指标端口（node_exporter 默认 9100）。</summary>
    private int _monitorPort = 9100;
    public int MonitorPort
    {
        get => _monitorPort;
        set => SetProperty(ref _monitorPort, value);
    }


    private bool _isPasswordVisible = false;

    public bool IsPasswordVisible
    {
        get => _isPasswordVisible;
        set => SetProperty(ref _isPasswordVisible, value);
    }




    public DelegateCommand TogglePasswordCommand { get; }

    public DelegateCommand CancelCommand { get; }
    public DelegateCommand SaveConfigCommand { get; set; }

    private IStorageService _localStorageService;

    public HostViewModel(IStorageService localStorageService)
    {
        CancelCommand = new DelegateCommand(OnCancel);

        SaveConfigCommand = new DelegateCommand(OnSaveConfig);

        TogglePasswordCommand = new DelegateCommand(() =>
        {
            IsPasswordVisible = !IsPasswordVisible;
        });
        _localStorageService = localStorageService;
    }

    // 2. 关闭请求事件（这是关键，由 Prism 自动挂载）
    public DialogCloseListener RequestClose { get; }
    // 3. 是否允许关闭
    public bool CanCloseDialog() => true;

    // 4. 弹窗打开时的逻辑
    public void OnDialogOpened(IDialogParameters parameters)
    {
        var existing = parameters?.GetValue<HostTarget>("EditHost");
        if (existing is not null) BeginEdit(existing);
    }

    /// <summary>
    /// ★ 2026-11-17：进入编辑模式并把已有主机回填到表单。
    /// <para>独立成 public（不接 Prism 类型）是为了能单测：回填漏一个字段 =
    /// 那个字段在弹窗里显示为空，用户一保存就被清掉。</para>
    /// </summary>
    public void BeginEdit(HostTarget existing)
    {
        if (existing is null) return;

        _editing = existing;

        GroupId = existing.GroupId;
        DeviceName = existing.DeviceName;
        Ip = existing.Ip;
        Os = existing.Os;
        Type = existing.Type;
        Tag = existing.Tag;
        UserName = existing.User;
        PassWord = existing.Password;
        Port = existing.Port > 0 ? existing.Port : 22;
        PrivateKeyPath = existing.PrivateKeyPath;
        PrivateKeyPassphrase = existing.PrivateKeyPassphrase;
        MonitorEnabled = existing.MonitorEnabled;
        MonitorPort = existing.MonitorPort > 0 ? existing.MonitorPort : 9100;

        RaisePropertyChanged(nameof(Title));
    }

    /// <summary>
    /// 把表单字段映射成主机对象。编辑模式下**就地改原对象**（绑定/进度/选中态都不丢），
    /// 并返回 <c>IsEdit=true</c> 让调用方区分新增与编辑。
    /// </summary>
    public (HostTarget Target, bool IsEdit) BuildTargetFromForm()
    {
        var draft = new HostTarget
        {
            GroupId = GroupId,
            DeviceName = DeviceName,
            Ip = Ip,
            Os = Os,
            Type = Type,
            Tag = Tag,
            User = UserName,
            Password = PassWord,
            Port = Port > 0 ? Port : 22,
            PrivateKeyPath = PrivateKeyPath?.Trim() ?? string.Empty,
            PrivateKeyPassphrase = PrivateKeyPassphrase ?? string.Empty,
            MonitorEnabled = MonitorEnabled,
            MonitorPort = MonitorPort > 0 ? MonitorPort : 9100,
        };

        if (_editing is null) return (draft, false);

        _editing.GroupId = draft.GroupId;
        _editing.DeviceName = draft.DeviceName;
        _editing.Ip = draft.Ip;
        _editing.Os = draft.Os;
        _editing.Type = draft.Type;
        _editing.Tag = draft.Tag;
        _editing.User = draft.User;
        _editing.Password = draft.Password;
        _editing.Port = draft.Port;
        _editing.PrivateKeyPath = draft.PrivateKeyPath;
        _editing.PrivateKeyPassphrase = draft.PrivateKeyPassphrase;
        _editing.MonitorEnabled = draft.MonitorEnabled;
        _editing.MonitorPort = draft.MonitorPort;

        return (_editing, true);
    }

    // 5. 弹窗关闭后的逻辑
    public void OnDialogClosed()
    {

    }

    // --- 业务逻辑 ---

    private void OnSaveConfig()
    {
        try
        {

            if (string.IsNullOrEmpty(Ip))
            {
                MessageBox.Show("Please enter a valid IP.", "Warning", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            if (Port < 1 || Port > 65535)
            {
                MessageBox.Show("SSH 端口必须在 1-65535 之间。", "Warning", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            if (string.IsNullOrWhiteSpace(UserName))
            {
                MessageBox.Show("请填写 SSH 用户名。", "Warning", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            // 3. 封装参数
            var parameters = new DialogParameters();

            var (hostTarget, isEdit) = BuildTargetFromForm();
            parameters.Add("NewHost", hostTarget); // Key 为 "NewHost"
            parameters.Add("IsEdit", isEdit);
            LogService.Instance.AddLog("UserConfig", $"主机配置已保存: IP={Ip}", "success");

            // 3. 调用关闭并传入 OK 结果和参数
            RequestClose.Invoke(parameters, ButtonResult.OK);

        }
        catch (Exception ex)
        {
            LogService.Instance.AddLog("UserConfig", $"保存主机配置失败: {ex.Message}", "error");

        }
    }

    private void OnCancel()
    {
        RequestClose.Invoke(ButtonResult.Cancel);
    }

}
