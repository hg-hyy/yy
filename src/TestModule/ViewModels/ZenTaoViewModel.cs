using Core.Events;
using Core.Interfaces;
using Core.Models;
using Shared.Services;
using Core.Services;
using System.Collections.ObjectModel;
using System.Windows;

namespace TestModule.ViewModels;

public class ZenTaoViewModel : BindableBase, IDialogAware
{
    private ZenTaoConfig _config = new();
    public ZenTaoConfig Config { get => _config; set => SetProperty(ref _config, value); }

    // 产品列表集合
    public ObservableCollection<ZenDaoProduct> Products { get; } = new();

    private ZenDaoProduct _selectedProduct;
    public ZenDaoProduct SelectedProduct
    {
        get => _selectedProduct;
        set
        {
            if (SetProperty(ref _selectedProduct, value) && value != null)
            {
                // 当用户在下拉框选择时，自动同步 ID/名称到配置模型
                Config.ProductId = value.Id;
                Config.ProductName = value.Name ?? string.Empty;
            }
        }
    }

    private bool _isPasswordVisible = false;

    public bool IsPasswordVisible
    {
        get => _isPasswordVisible;
        set => SetProperty(ref _isPasswordVisible, value);
    }

    // 如果不想写 Converter，可以直接在 ViewModel 增加：
    private bool _isLoaded;
    public bool IsLoaded { get => _isLoaded; set => SetProperty(ref _isLoaded, value); }

    // 在 OnTestConnection 成功后设为 true
    public DelegateCommand TestConnectionCommand { get; }
    public DelegateCommand SaveConfigCommand { get; }
    public DelegateCommand TogglePasswordCommand { get; }


    public DelegateCommand CancelCommand { get; }

    private bool _isTesting;
    /// <summary>测试连接进行中，用于禁用按钮，避免重复登录互相覆盖 Token。</summary>
    public bool IsTesting
    {
        get => _isTesting;
        set => SetProperty(ref _isTesting, value);
    }

    private readonly IStorageService _storage;

    private IZenTaoService _zenTaoService;
    private readonly IEventAggregator _ea;

    // 保存时用于判断凭据是否真的被改过（弹窗模式下 Config 是副本，嵌入模式下是原对象）
    private string _savedBaseUrl;
    private string _savedAccount;
    private string _savedPassword;

    // 最近一次登录成功时使用的凭据，用于避免保存时误清掉刚拿到的 Token
    private string _authedBaseUrl;
    private string _authedAccount;
    private string _authedPassword;

    private bool _isDialogOpen;

    /// <summary>以 Prism 弹窗方式打开时为 true（ConfigView 内嵌复用时为 false）。</summary>
    public bool IsDialogMode
    {
        get => _isDialogOpen;
        private set => SetProperty(ref _isDialogOpen, value);
    }

    public ZenTaoViewModel(IStorageService storage, IZenTaoService zenTaoService, IEventAggregator ea)
    {
        _storage = storage;
        _zenTaoService = zenTaoService;
        _ea = ea;
        // 初始化时从本地存储加载
        Config = _storage.ConfigModel.ZenTaoConfig ??= new ZenTaoConfig();
        SnapshotSavedCredentials();
        HydrateProductsFromConfig();

        _ea.GetEvent<SaveAllConfigEvent>().Subscribe(OnSave);

        TestConnectionCommand = new DelegateCommand(async () => await OnTestConnection(), () => !IsTesting)
            .ObservesProperty(() => IsTesting);

        SaveConfigCommand = new DelegateCommand(OnSave);

        CancelCommand = new DelegateCommand(OnCancel);

        TogglePasswordCommand = new DelegateCommand(() =>
        {
            IsPasswordVisible = !IsPasswordVisible;
        });
    }

    private void SnapshotSavedCredentials()
    {
        _savedBaseUrl = Config?.BaseUrl?.Trim();
        _savedAccount = Config?.Account;
        _savedPassword = Config?.Password;
    }

    private static bool SameCredential(string a, string b) => string.Equals(a ?? string.Empty, b ?? string.Empty, StringComparison.Ordinal);

    /// <summary>先用配置里的 ID→名称映射回显下拉，避免没连接时产品框是空的。</summary>
    private void HydrateProductsFromConfig()
    {
        var map = Config?.ProductMap;
        if (map == null || map.Count == 0) return;

        Products.Clear();
        foreach (var item in map.OrderBy(kv => kv.Key))
            Products.Add(new ZenDaoProduct { Id = item.Key, Name = item.Value });

        if (Config.ProductId > 0 &&
            string.IsNullOrWhiteSpace(Config.ProductName) &&
            map.TryGetValue(Config.ProductId, out var name))
        {
            Config.ProductName = name;
        }

        SelectedProduct = Products.FirstOrDefault(p => p.Id == Config.ProductId);
    }

    /// <summary>把刚拉到的产品 ID/名称写入配置并落盘，下次打开配置页可直接下拉。</summary>
    private void UpdateProductMap(IEnumerable<ZenDaoProduct> list)
    {
        var map = (list ?? Enumerable.Empty<ZenDaoProduct>())
            .Where(p => p.Id > 0 && !string.IsNullOrWhiteSpace(p.Name))
            .GroupBy(p => p.Id)
            .ToDictionary(g => g.Key, g => g.First().Name);

        Config.ProductMap = map;
        if (Config.ProductId > 0 && map.TryGetValue(Config.ProductId, out var name))
            Config.ProductName = name;

        // 产品映射只是缓存，弹窗里取消配置也不影响：先落盘，保证下次能直接下拉
        var stored = _storage.ConfigModel.ZenTaoConfig;
        if (stored == null) return;
        stored.ProductMap = new Dictionary<int, string>(map);
        _storage.SaveAppConfig("禅道");
    }

    /// <summary>只填站点地址时自动补 /api.php/v1，避免手误导致 404。</summary>
    private static string NormalizeUrl(string raw)
    {
        var url = (raw ?? string.Empty).Trim().TrimEnd('/');
        if (url.Length == 0) return url;
        if (!url.EndsWith("/api.php/v1", StringComparison.OrdinalIgnoreCase))
            url += "/api.php/v1";
        return url;
    }

    private static ZenTaoConfig CloneConfig(ZenTaoConfig source) => new()
    {
        BaseUrl = source.BaseUrl,
        Account = source.Account,
        Password = source.Password,
        Token = source.Token,
        ProductId = source.ProductId,
        ProductName = source.ProductName,
        ProductMap = source.ProductMap == null
            ? new Dictionary<int, string>()
            : new Dictionary<int, string>(source.ProductMap),
        ZenDaoUser = source.ZenDaoUser,
        ConnectionStatus = source.ConnectionStatus,
        StatusColor = source.StatusColor
    };

    private async Task OnTestConnection()
    {
        if (IsTesting) return;

        var url = NormalizeUrl(Config.BaseUrl);
        if (string.IsNullOrWhiteSpace(url))
        {
            Config.ConnectionStatus = "请先填写 API 服务器地址";
            Config.StatusColor = "#EF4444";
            return;
        }

        // 回显实际使用的地址，方便发现少写 /api.php/v1 或协议/端口填错
        Config.BaseUrl = url;

        if (string.IsNullOrWhiteSpace(Config.Account) || string.IsNullOrEmpty(Config.Password))
        {
            Config.ConnectionStatus = "请先填写用户名和密码";
            Config.StatusColor = "#EF4444";
            return;
        }

        IsTesting = true;
        Config.ConnectionStatus = "正在尝试登录...";
        Config.StatusColor = "#EAB308"; // 黄色

        try
        {
            // 传入当前输入的地址，避免“测试连接”实际测的是上一次保存的地址
            bool success = await _zenTaoService.LoginAsync(Config.Account, Config.Password, url);

            if (!success)
            {
                var reason = _zenTaoService.LastLoginError;
                Config.ConnectionStatus = string.IsNullOrWhiteSpace(reason) ? "认证失败" : $"连接失败：{reason}";
                Config.StatusColor = "#EF4444";
                IsLoaded = false;
                return;
            }

            // 记录本次登录使用的凭据：保存时这些凭据对应的 Token 仍然有效，不能清掉
            _authedBaseUrl = url;
            _authedAccount = Config.Account;
            _authedPassword = Config.Password;
            // 测试连接不再直接写盘，Token/用户只在保存时随配置一起落盘
            Config.Token = _zenTaoService.CurrentToken;
            if (_zenTaoService.CurrentUser != null)
                Config.ZenDaoUser = _zenTaoService.CurrentUser;

            // 登录成功后尝试获取一次产品信息
            var list = await _zenTaoService.GetProductsAsync(url);

            Products.Clear();
            foreach (var p in list) Products.Add(p);

            // 产品 ID→名称落盘，配置页以后即使不连接也能直接下拉
            UpdateProductMap(list);

            // 自动回显：如果配置里已有 ProductId，选中对应项
            SelectedProduct = Products.FirstOrDefault(x => x.Id == Config.ProductId);

            if (list.Count == 0)
            {
                // 登录成功但无产品，多半是账号权限或产品未创建，不能报“连接就绪”误导用户
                Config.ConnectionStatus = "登录成功，但未获取到产品（请检查账号权限）";
                Config.StatusColor = "#EAB308";
                IsLoaded = false;
            }
            else
            {
                Config.ConnectionStatus = $"连接就绪（{list.Count} 个产品）";
                Config.StatusColor = "#22C55E";
                IsLoaded = true;
            }
        }
        catch (Exception ex)
        {
            Config.ConnectionStatus = $"错误: {ex.Message}";
            Config.StatusColor = "#EF4444";
            IsLoaded = false;
            LogService.Instance.AddLog("ZenTao", $"测试连接异常: {ex.Message}", "error");
        }
        finally
        {
            IsTesting = false;
        }
    }

    private void OnSave()
    {
        // 必须原地更新已有配置对象：替换对象会让本 VM 与 ZenTaoService 各自持有不同的 Model，
        // 保存后继续修改将不会生效，同时会丢掉已登录的 Token。
        var stored = _storage.ConfigModel.ZenTaoConfig ??= new ZenTaoConfig();

        var newBaseUrl = Config.BaseUrl?.Trim();
        bool credentialsChanged =
            !SameCredential(_savedBaseUrl, newBaseUrl)
            || !SameCredential(_savedAccount, Config.Account)
            || !SameCredential(_savedPassword, Config.Password);

        stored.BaseUrl = string.IsNullOrWhiteSpace(newBaseUrl) ? stored.BaseUrl : newBaseUrl;
        stored.Account = Config.Account;
        stored.Password = Config.Password;
        stored.ProductId = Config.ProductId;
        stored.ProductName = Config.ProductName ?? string.Empty;
        stored.ProductMap = new Dictionary<int, string>(Config.ProductMap ?? new Dictionary<int, string>());
        stored.ConnectionStatus = Config.ConnectionStatus;
        stored.StatusColor = Config.StatusColor;

        bool tokenMatchesCurrentCredentials =
            SameCredential(_authedBaseUrl, newBaseUrl)
            && SameCredential(_authedAccount, Config.Account)
            && SameCredential(_authedPassword, Config.Password);

        if (tokenMatchesCurrentCredentials && !string.IsNullOrEmpty(Config.Token))
        {
            // 刚用当前凭据登录成功：把内存里的 Token 和当前用户一起落盘
            stored.Token = Config.Token;
            if (Config.ZenDaoUser != null) stored.ZenDaoUser = Config.ZenDaoUser;
        }
        else if (credentialsChanged)
        {
            // 凭据变了但没验证成功过，保留旧 Token 会变成“配置是 A、实际以 B 身份操作”
            stored.Token = string.Empty;
        }

        if (!ReferenceEquals(Config, stored))
            Config = stored;

        SnapshotSavedCredentials();
        _storage.SaveAppConfig("禅道");
        LogService.Instance.AddLog("ZenTao", "禅道配置已保存", "success");

        if (_isDialogOpen)
            RequestClose.Invoke(new DialogResult(ButtonResult.OK)); // 弹窗模式保存后关闭
    }

    // 2. 关闭请求事件（这是关键，由 Prism 自动挂载）
    public DialogCloseListener RequestClose { get; }

    // 3. 是否允许关闭
    public bool CanCloseDialog() => true;

    // 4. 弹窗打开时的逻辑
    public void OnDialogOpened(IDialogParameters parameters)
    {
        IsDialogMode = true;

        // 弹窗实例是短生命周期的，不再监听全局保存事件，避免每次打开都累积一份订阅
        _ea.GetEvent<SaveAllConfigEvent>().Unsubscribe(OnSave);

        // 弹窗里编辑副本：关闭/取消不会污染已保存的配置，点“保存配置”才写回
        var stored = _storage.ConfigModel.ZenTaoConfig;
        if (stored != null)
        {
            Config = CloneConfig(stored);
            SnapshotSavedCredentials();
        }
    }

    // 5. 弹窗关闭后的逻辑
    public void OnDialogClosed()
    {
        IsDialogMode = false;
    }

    // --- 业务逻辑 ---

    private void OnCancel()
    {
        RequestClose.Invoke(ButtonResult.Cancel);
    }
}
