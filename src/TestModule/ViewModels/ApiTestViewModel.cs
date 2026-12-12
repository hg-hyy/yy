using Core.Enums;
using Core.Events;
using Core.Interfaces;
using Core.Models;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using ProtocolKit;
using Shared.Services;
using Core.Services;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Text.RegularExpressions;
using Tools.Services;

namespace TestModule.ViewModels;


public class GlobalVariableModel : BindableBase
{
    private string _key;
    public string Key { get => _key; set => SetProperty(ref _key, value); }

    private string _value;
    public string Value { get => _value; set => SetProperty(ref _value, value); }

    private string _description; // 增加描述字段
    public string Description { get => _description; set => SetProperty(ref _description, value); }
}


public static class VariableResolver
{
    // 匹配 {{variable_name}} 的正则表达式
    private static readonly Regex VarRegex = new Regex(@"\{\{(.+?)\}\}", RegexOptions.Compiled);

    public static string Resolve(string input, Dictionary<string, string> variables)
    {
        if (string.IsNullOrWhiteSpace(input) || variables == null) return input;

        return VarRegex.Replace(input, match =>
        {
            string key = match.Groups[1].Value.Trim();
            return variables.TryGetValue(key, out var value) ? value : match.Value;
        });
    }
}


public class ApiTestTabModel : BindableBase
{
    public string Id { get; set; } = Guid.NewGuid().ToString();

    // 对应的实际 API 请求数据
    private ApiRequestModel _apiRequestModel;
    public ApiRequestModel Request
    {
        get => _apiRequestModel;
        set => SetProperty(ref _apiRequestModel, value);
    }

    // 协议图标（Codicon 编码）
    public string Icon => Request?.Protocol switch
    {
        ApiProtocol.HTTP => "\uea60",      // globe
        ApiProtocol.MQTT => "\ueb05",      // plug
        ApiProtocol.WebSocket => "\ueafc", // broadcast
        _ => "\uea79"
    };

    // 图标颜色
    public string IconColor => Request?.Protocol switch
    {
        ApiProtocol.HTTP => "#22C55E",      // 绿
        ApiProtocol.MQTT => "#3B82F6",      // 蓝
        ApiProtocol.WebSocket => "#EAB308", // 黄
        _ => "#CCCCCC"
    };


    /// 该页签是否有未保存的修改
    private bool _isDirty;
    public bool IsDirty
    {
        get => _isDirty;
        set => SetProperty(ref _isDirty, value);
    }

    // 每个页签独立的响应/消息流，避免切换 Tab 后状态串台
    public ApiResponseModel Response { get; } = new();

    // 当前页签正在编辑的请求副本（未保存的修改保存在这里）
    public ApiRequestModel Working { get; set; }


    public ApiTestTabModel(ApiRequestModel request)
    {
        Request = request;
        Working = request;

        // 监听内部模型名称变化，实时同步到页签标题
        Request.PropertyChanged += (s, e) =>
        {
            if (e.PropertyName == nameof(ApiRequestModel.Name))
            {
                RaisePropertyChanged(nameof(Title));
            }
        };
    }
    public string Title => Request?.Name ?? "未命名接口";

    // 提供一个手动刷新标题的方法
    public void RefreshTitle() => RaisePropertyChanged(nameof(Title));

}

public class ApiTestViewModel : BindableBase
{
    private bool _isSuppressingNotify = false;

    private CancellationTokenSource _cts;

    // 没有任何页签时用于兜底的响应对象，保证绑定路径始终有效
    private readonly ApiResponseModel _emptyResponse = new();

    // 当前持有 WebSocket/MQTT 连接的页签，避免多个页签互相顶掉连接
    private ApiTestTabModel _connectedTab;

    public ApiResponseModel Response => ActiveApiTab?.Response ?? _emptyResponse;

    private ConnectionState _connState;
    public ConnectionState ConnState { get => _connState; set => SetProperty(ref _connState, value); }

    // 协议列表
    public List<string> Protocols { get; } = new() { "HTTP", "WebSocket", "MQTT" };
    public List<string> HttpMethods { get; } = new() { "GET", "POST", "PUT", "DELETE", "PATCH" };
    public List<string> AssertionOperators { get; } = new() { "equals", "notEquals", "contains", "startsWith", "notEmpty" };
    // 索引 0 对应 QoS 0, 索引 1 对应 QoS 1...
    public List<string> QoSLevels { get; } = new() {
        "0 - 最多一次 (At most once)",
        "1 - 至少一次 (At least once)",
        "2 - 恰好一次 (Exactly once)"
    };


    public IEnumerable<TestType> ApiType => Enum.GetValues(typeof(TestType)).Cast<TestType>();

    public ObservableCollection<ApiTestTabModel> OpenApiTabs { get; } = new();

    public ObservableCollection<AssertionModel> Assertions { get; } = new();

    public ObservableCollection<string> SubscribeTopics { get; } = new();


    // 在 ApiTestViewModel 中
    public ObservableCollection<GlobalVariableModel> GlobalVariables { get; } = new();
    public DelegateCommand AddGlobalVarCommand { get; }
    public DelegateCommand<GlobalVariableModel> RemoveGlobalVarCommand { get; }




    // 订阅主题
    private string _newSubscribeTopic = "";
    public string NewSubscribeTopic
    {
        get => _newSubscribeTopic;
        set => SetProperty(ref _newSubscribeTopic, value);
    }

    // 订阅主题
    private int _selectedIndex = 0;
    public int SelectedIndex
    {
        get => _selectedIndex;
        set => SetProperty(ref _selectedIndex, value);
    }

    // 发送消息输入（WS/MQTT 已连接后）
    private string _sendMessage = "";
    public string SendMessage
    {
        get => _sendMessage;
        set => SetProperty(ref _sendMessage, value);
    }

    private bool _isBusy;
    public bool IsBusy
    {
        get => _isBusy;
        set => SetProperty(ref _isBusy, value);
    }

    // 脏数据标识
    private bool _isDirty;
    public bool IsDirty { get => _isDirty; set => SetProperty(ref _isDirty, value); }

    // 控制 Tab 显示的布尔值
    private bool _showParams = true;
    public bool ShowParams { get => _showParams; set => SetProperty(ref _showParams, value); }

    private bool _showHeaders = true;
    public bool ShowHeaders { get => _showHeaders; set => SetProperty(ref _showHeaders, value); }

    private readonly HttpService _httpService = new();

    private readonly WebSocketService _wsService = new();

    private readonly MqttService _mqttService = new();

    /// <summary>ProtocolKit 类请求的唯一执行入口：注册表里有什么协议，它就服务什么协议。</summary>
    private readonly ProtocolKitApiService _kitService = new();

    /// <summary>
    /// 「协议」下拉选 ProtocolKit 后出现的第二级候选（key/显示名/操作/地址写法都来自描述子）。
    /// 新增协议不改这里 —— 注册表登记过就会自动出现。
    /// </summary>
    public IReadOnlyList<ProtocolDescriptor> ProtocolKitCatalog =>
        ProtocolRegistry.Providers.Select(p => p.Descriptor).ToList();

    /// <summary>方法下拉的候选：ProtocolKit 用协议声明的操作，其余用写死的 HTTP/MQTT/WS 方法。</summary>
    public List<string> MethodChoices
    {
        get
        {
            if (CurrentRequest?.Protocol == ApiProtocol.ProtocolKit)
                return ProtocolRegistry.FindDescriptor(CurrentRequest.ProtocolKey)
                    ?.Operations.Select(o => o.Key).ToList() ?? new List<string>();
            return CurrentRequest?.AvailableMethods ?? new List<string>();
        }
    }

    /// <summary>ProtocolKit 时的字段语义提示（地址怎么写、参数填什么）；其余协议为空串。</summary>
    public string ProtocolKitHint
    {
        get
        {
            if (CurrentRequest?.Protocol != ApiProtocol.ProtocolKit) return "";
            var d = ProtocolRegistry.FindDescriptor(CurrentRequest.ProtocolKey);
            if (d == null) return "请先选择协议（注册表里已支持：" + string.Join(" / ", ProtocolKitCatalog.Select(x => x.Key)) + "）";
            var conn = string.Join(" / ", d.ConnectionParams.Select(p => p.Key));
            return $"{d.DisplayName}｜地址写法：{d.AddressHint}｜连接参数在「Params」里填：{conn}";
        }
    }

    private void RaiseProtocolKitUi()
    {
        RaisePropertyChanged(nameof(MethodChoices));
        RaisePropertyChanged(nameof(ProtocolKitHint));
    }

    // 1. 已经打开的所有 API 标签页
    private ApiTestTabModel _activeApiTab;
    public ApiTestTabModel ActiveApiTab
    {
        get => _activeApiTab;
        set
        {
            if (!SetProperty(ref _activeApiTab, value)) return;

            // 核心：当前操作的请求对象变为选中 Tab 的编辑副本，保留未保存内容
            CurrentRequest = value?.Working ?? value?.Request;

            // 响应区整体切换到当前页签的响应对象
            RaisePropertyChanged(nameof(Response));

            if (value != null)
            {
                value.Request.ConnState = value.Response.IsConnected
                    ? ConnectionState.Connected
                    : ConnectionState.Disconnected;

                if (CurrentRequest != null)
                    CurrentRequest.ConnState = value.Request.ConnState;

                // 切换页签时回到对应协议的默认结果页，避免选中被隐藏的 Tab
                SelectedIndex = value.Request.Protocol is ApiProtocol.HTTP or ApiProtocol.ProtocolKit ? 0 : 2;
            }

            DisconnectCommand?.RaiseCanExecuteChanged();
        }
    }

    // 当前正在编辑的 API 接口
    private ApiRequestModel _currentRequest;
    public ApiRequestModel CurrentRequest
    {
        get => _currentRequest;
        set
        {
            // 1. 移除旧对象的监听
            if (_currentRequest != null)
            {
                _currentRequest.PropertyChanged -= OnRequestPropertyChanged;
                DetachCollectionHandlers(_currentRequest);
            }

            if (!SetProperty(ref _currentRequest, value)) return;

            if (value != null)
            {
                // 2. 挂载新对象的监听
                _currentRequest.PropertyChanged += OnRequestPropertyChanged;
                AttachCollectionHandlers(_currentRequest);
            }

            // 3. 断言编辑区跟随当前请求
            SyncAssertionsFromRequest(value);

            // 4. 恢复该页签自身的脏状态
            IsDirty = ActiveApiTab?.IsDirty ?? false;
        }
    }

    // 属性变化回调
    private void OnRequestPropertyChanged(object sender, PropertyChangedEventArgs e)
    {
        if (_isSuppressingNotify) return;

        // ConnState 是运行态而非配置，不应触发脏标记
        if (e.PropertyName == nameof(ApiRequestModel.ConnState)) return;

        MarkDirty();

        // 如果改的是名字，同步 Tab 标题
        if (e.PropertyName == nameof(ApiRequestModel.Name))
        {
            if (ActiveApiTab != null && CurrentRequest != null)
            {
                // 编辑的是 Working 副本，标题读的是原始 Request，这里保持同步
                ActiveApiTab.Request.Name = CurrentRequest.Name;
                ActiveApiTab.RefreshTitle();
            }
        }

        // 换协议/换具体协议 ⇒ 方法候选与写法提示都要跟着描述子重算
        if (e.PropertyName == nameof(ApiRequestModel.Protocol)
            || e.PropertyName == nameof(ApiRequestModel.ProtocolKey))
        {
            NormalizeKitMethod();
            RaiseProtocolKitUi();
        }
    }

    /// <summary>ProtocolKit 的「方法」只能是该协议声明过的操作，否则发出去只会得到一句"缺少 operation"。</summary>
    private void NormalizeKitMethod()
    {
        var r = CurrentRequest;
        if (r == null || r.Protocol != ApiProtocol.ProtocolKit) return;
        var ops = MethodChoices;
        if (ops.Count > 0 && !ops.Contains(r.Method, StringComparer.OrdinalIgnoreCase))
            r.Method = ops[0];
    }

    private void MarkDirty()
    {
        if (_isSuppressingNotify) return;
        IsDirty = true;
        if (ActiveApiTab != null) ActiveApiTab.IsDirty = true;
    }

    // 处理集合（Headers/Params）的变动监听
    private void AttachCollectionHandlers(ApiRequestModel req)
    {
        req.Headers.CollectionChanged += OnRequestCollectionChanged;
        req.Params.CollectionChanged += OnRequestCollectionChanged;

        // 监听集合中现有每一行的内容变化
        foreach (var item in req.Headers) item.PropertyChanged += OnRequestPropertyChanged;
        foreach (var item in req.Params) item.PropertyChanged += OnRequestPropertyChanged;
    }

    private void DetachCollectionHandlers(ApiRequestModel req)
    {
        req.Headers.CollectionChanged -= OnRequestCollectionChanged;
        req.Params.CollectionChanged -= OnRequestCollectionChanged;
        foreach (var item in req.Headers) item.PropertyChanged -= OnRequestPropertyChanged;
        foreach (var item in req.Params) item.PropertyChanged -= OnRequestPropertyChanged;
    }

    // 当集合新增或删除行时触发
    private void OnRequestCollectionChanged(object sender, NotifyCollectionChangedEventArgs e)
    {
        if (e.OldItems != null)
        {
            foreach (KeyValueModel item in e.OldItems) item.PropertyChanged -= OnRequestPropertyChanged;
        }

        // 如果是新增行，也要给新行挂载 PropertyChanged 监听
        if (e.NewItems != null)
        {
            foreach (KeyValueModel item in e.NewItems) item.PropertyChanged += OnRequestPropertyChanged;
        }

        MarkDirty();
    }

    // 断言集合与当前请求双向同步
    private void SyncAssertionsFromRequest(ApiRequestModel request)
    {
        bool prevSuppress = _isSuppressingNotify;
        _isSuppressingNotify = true;
        try
        {
            foreach (var assertion in Assertions) assertion.PropertyChanged -= OnAssertionPropertyChanged;
            Assertions.Clear();

            if (request?.Assertions != null)
            {
                foreach (var assertion in request.Assertions)
                {
                    assertion.PropertyChanged += OnAssertionPropertyChanged;
                    Assertions.Add(assertion);
                }
            }
        }
        finally
        {
            _isSuppressingNotify = prevSuppress;
        }
    }

    private void OnAssertionsCollectionChanged(object sender, NotifyCollectionChangedEventArgs e)
    {
        if (e.OldItems != null)
        {
            foreach (AssertionModel item in e.OldItems) item.PropertyChanged -= OnAssertionPropertyChanged;
        }

        if (e.NewItems != null)
        {
            foreach (AssertionModel item in e.NewItems) item.PropertyChanged += OnAssertionPropertyChanged;
        }

        MarkDirty();
    }

    private void OnAssertionPropertyChanged(object sender, PropertyChangedEventArgs e) => MarkDirty();

    // 每个页签的响应对象变化时，把连接状态同步回请求模型
    private void ObserveTab(ApiTestTabModel tab)
    {
        tab.Response.PropertyChanged += (s, e) =>
        {
            if (e.PropertyName != nameof(ApiResponseModel.IsConnected)) return;

            tab.Request.ConnState = tab.Response.IsConnected
                ? ConnectionState.Connected
                : ConnectionState.Disconnected;

            if (ReferenceEquals(tab, ActiveApiTab) && CurrentRequest != null)
                CurrentRequest.ConnState = tab.Request.ConnState;

            if (ReferenceEquals(tab, ActiveApiTab))
                DisconnectCommand?.RaiseCanExecuteChanged();
        };
    }

    public DelegateCommand NewTempFileCommand { get; }

    public DelegateCommand<string> CloseBatchCommand { get; }

    public DelegateCommand<string> RemoveTabCommand { get; }
    public DelegateCommand SendCommand { get; }
    public DelegateCommand ConnectCommand { get; }
    public DelegateCommand NewApiCommand { get; }

    // WS/MQTT 发送
    public DelegateCommand SendMessageCommand { get; }
    public DelegateCommand ClearMessagesCommand { get; }
    public DelegateCommand SaveCommand { get; }
    public DelegateCommand<object> DeleteRowCommand { get; }
    public DelegateCommand<ApiTestTabModel> CloseApiTabCommand { get; }
    public DelegateCommand DisconnectCommand { get; }
    public DelegateCommand AddHeaderCommand { get; }
    public DelegateCommand AddParamCommand { get; }
    public DelegateCommand AddAssertionCommand { get; }
    public DelegateCommand AddSubscribeTopicCommand { get; }
    public DelegateCommand<object> RemoveHeaderCommand { get; }
    public DelegateCommand<object> RemoveParamCommand { get; }
    public DelegateCommand<object> RemoveAssertionCommand { get; }
    public DelegateCommand<string> RemoveTopicCommand { get; }
    public DelegateCommand FormatBodyCommand { get; }

    private IEventAggregator _ea;

    private readonly IDialogServiceEx _dialog;

    private IStorageService _localStorageService;

    #region ctor
    public ApiTestViewModel(IEventAggregator eventAggregator, IDialogServiceEx dialog, IStorageService localStorageService)
    {
        _ea = eventAggregator;

        _dialog = dialog;

        _localStorageService = localStorageService;

        NewApiCommand = new DelegateCommand(OnNewApi);

        SaveCommand = new DelegateCommand(OnSave);

        SendCommand = new DelegateCommand(async () => await OnSend(), () => !IsBusy)
            .ObservesProperty(() => IsBusy);

        CloseBatchCommand = new DelegateCommand<string>(OnCloseBatch);

        NewTempFileCommand = new DelegateCommand(() =>
        {
            var newTab = new ApiTestTabModel(new ApiRequestModel
            {
                Name = $"HTTP-{OpenApiTabs.Count + 1}",
                Url = "http://127.0.0.1",
                Protocol= ApiProtocol.HTTP,
                Method = "GET",
                Body = "",
                Headers = new ObservableCollection<KeyValueModel>(),
                Params = new ObservableCollection<KeyValueModel>()
            });
            ObserveTab(newTab);
            OpenApiTabs.Add(newTab);
            ActiveApiTab = newTab;
        });

        ConnectCommand = new DelegateCommand(async () => await OnConnect(),
                () => !IsBusy && CurrentRequest != null)
            .ObservesProperty(() => IsBusy)
            .ObservesProperty(() => CurrentRequest);

        DisconnectCommand = new DelegateCommand(OnDisconnect, () => Response.IsConnected);

        ClearMessagesCommand = new DelegateCommand(() => Response.MessageStream.Clear());

        AddHeaderCommand = new DelegateCommand(
            () => CurrentRequest?.Headers.Add(new KeyValueModel()));
        AddParamCommand = new DelegateCommand(
            () => CurrentRequest?.Params.Add(new KeyValueModel()));
        AddAssertionCommand = new DelegateCommand(() =>
        {
            if (CurrentRequest == null) return;
            Assertions.Add(new AssertionModel());
            MarkDirty();
        });

        Assertions.CollectionChanged += OnAssertionsCollectionChanged;

        AddSubscribeTopicCommand = new DelegateCommand(() =>
        {
            if (CurrentRequest == null) return;

            var topic = NewSubscribeTopic?.Trim();
            if (string.IsNullOrWhiteSpace(topic)) return;

            CurrentRequest.SubscribeTopics ??= new ObservableCollection<string>();
            if (CurrentRequest.SubscribeTopics.Contains(topic))
            {
                NewSubscribeTopic = "";
                return;
            }

            CurrentRequest.SubscribeTopics.Add(topic);
            NewSubscribeTopic = "";
            MarkDirty();

            // 已连接时新增订阅立即生效
            if (ReferenceEquals(_connectedTab, ActiveApiTab)
                && CurrentRequest.Protocol == ApiProtocol.MQTT)
            {
                _ = SubscribeMqttTopicAsync(topic);
            }
        });

        RemoveHeaderCommand = new DelegateCommand<object>(
            o => { if (o is KeyValueModel p) CurrentRequest?.Headers.Remove(p); });

        RemoveParamCommand = new DelegateCommand<object>(
            o => { if (o is KeyValueModel p) CurrentRequest?.Params.Remove(p); });

        RemoveAssertionCommand = new DelegateCommand<object>(
            o =>
            {
                if (o is AssertionModel a)
                {
                    Assertions.Remove(a);
                    MarkDirty();
                }
            });

        RemoveTopicCommand = new DelegateCommand<string>(t =>
        {
            if (CurrentRequest?.SubscribeTopics == null) return;
            CurrentRequest.SubscribeTopics.Remove(t);
            MarkDirty();
        });

        FormatBodyCommand = new DelegateCommand(() =>
        {
            if (CurrentRequest == null) return;

            try
            {
                var token = JToken.Parse(CurrentRequest.Body);
                CurrentRequest.Body = token.ToString(Newtonsoft.Json.Formatting.Indented);
            }
            catch (JsonException ex)
            {
                LogService.Instance.AddLog("ApiTester", $"Body 不是合法 JSON: {ex.Message}", "warning");
            }
        });

        SendMessageCommand = new DelegateCommand(async () => await OnSend(), () => !IsBusy)
            .ObservesProperty(() => IsBusy);

        DeleteRowCommand = new DelegateCommand<object>(OnDeleteRow);

        RemoveTabCommand = new DelegateCommand<string>(OnRemoveTab);

        CloseApiTabCommand = new DelegateCommand<ApiTestTabModel>(OnCloseTab);

        // 订阅侧边栏点击事件
        _ea.GetEvent<SelectApiEvent>().Subscribe(OnSelectApi, ThreadOption.UIThread);

        _ea.GetEvent<FileDeletedEvent>().Subscribe(OnFileDeleted, ThreadOption.UIThread);

        _ea.GetEvent<NavigateTabEvent>().Subscribe(OnNavigateTab);


        // 加载初始数据（从配置中读取）
        LoadGlobalVariables();

        // 添加变量命令
        AddGlobalVarCommand = new DelegateCommand(() =>
        {
            var newVar = new GlobalVariableModel { Key = "new_var", Value = "" };
            // 监听新变量内部属性的变化
            newVar.PropertyChanged += (s, e) => IsDirty = true;

            GlobalVariables.Add(newVar);
            IsDirty = true; // 标记需要保存
        });

        // 删除变量命令
        RemoveGlobalVarCommand = new DelegateCommand<GlobalVariableModel>(item =>
        {
            if (item != null)
            {
                GlobalVariables.Remove(item);
                IsDirty = true;
            }
        });
    }

    #endregion

    #region 业务逻辑


    private void OnNavigateTab(string dir)
    {

        if (OpenApiTabs.Count <= 1) return;
        int index = OpenApiTabs.IndexOf(ActiveApiTab);
        if (dir == "Next")
            ActiveApiTab = OpenApiTabs[(index + 1) % OpenApiTabs.Count];
        else
            ActiveApiTab = OpenApiTabs[(index - 1 + OpenApiTabs.Count) % OpenApiTabs.Count];
    }


    private void OnCloseBatch(string type)
    {
        if (ActiveApiTab == null && type != "All") return;

        var currentTabs = OpenApiTabs.ToList();
        var currentIndex = OpenApiTabs.IndexOf(ActiveApiTab);

        IEnumerable<ApiTestTabModel> targets = type switch
        {
            "All" => currentTabs,
            "Others" => currentTabs.Where(t => t != ActiveApiTab),
            "Right" => currentTabs.Skip(currentIndex + 1),
            "Left" => currentTabs.Take(currentIndex),
            _ => Enumerable.Empty<ApiTestTabModel>()
        };

        foreach (var tab in targets.ToList())
        {
            OnCloseTab(tab); // 内部已含 IsDirty 检查
        }
    }


    // 辅助方法：从持久化配置加载到内存集合
    private void LoadGlobalVariables()
    {
        GlobalVariables.Clear();
        var vars = _localStorageService.ConfigModel.GlobalVariables;
        if (vars == null) return;

        foreach (var kv in vars)
        {
            var model = new GlobalVariableModel { Key = kv.Key, Value = kv.Value };
            // 同样要监听已存在变量的变化
            model.PropertyChanged += (s, e) => IsDirty = true;
            GlobalVariables.Add(model);
        }
    }

    private void OnNewApi()
    {

        _ea.GetEvent<NewApiEvent>().Publish(new ExplorerItemModel { Name = "Http" });
    }

    private void OnSelectApi(ApiRequestModel model)
    {
        var tab = string.IsNullOrEmpty(model.Id)
            ? null
            : OpenApiTabs.FirstOrDefault(t => t.Request.Id == model.Id);
        bool created = false;

        if (tab == null)
        {
            tab = new ApiTestTabModel(model);
            ObserveTab(tab);
            OpenApiTabs.Add(tab);
            created = true;
        }

        ActiveApiTab = tab;

        var tabIndex = model.Protocol switch
        {
            ApiProtocol.HTTP => 0,
            ApiProtocol.MQTT => 2,
            ApiProtocol.WebSocket => 2,
            ApiProtocol.ProtocolKit => 0,
            _ => 0,
        };

        SelectedIndex = tabIndex;

        // 已打开的页签保留未保存的编辑内容，不重新覆盖
        if (created)
            OnLoadApi(model);
    }

    private void OnFileDeleted(string fileId)
    {

        // 寻找 ID 匹配的页签,这里假设你的 ApiTesterTabModel 内部属性叫 Request
        var tabToClose = OpenApiTabs.FirstOrDefault(t => t.Request != null && t.Request.Id == fileId);

        if (tabToClose != null)
        {
            if (ReferenceEquals(_connectedTab, tabToClose))
            {
                _connectedTab = null;
                _ = ReleaseConnectionAsync(tabToClose.Request?.Protocol);
            }

            // 强制移除，不弹保存提示（因为文件已经从磁盘删除了）
            System.Windows.Application.Current.Dispatcher.Invoke(() =>
            {
                OpenApiTabs.Remove(tabToClose);

                // 如果关闭的是当前激活的，切到最后一项
                if (ActiveApiTab == null || ReferenceEquals(ActiveApiTab, tabToClose))
                {
                    ActiveApiTab = OpenApiTabs.LastOrDefault();
                }
            });

            LogService.Instance.AddLog("ApiTester", $"源文件已删除，已自动关闭页签: {tabToClose.Title}");
        }
    }

    private void OnRemoveTab(string tabName)
    {

        if (tabName == "Params")
        {
            ShowParams = false;
            CurrentRequest?.Params.Clear(); // 或者仅仅隐藏
        }
        else if (tabName == "Headers")
        {
            ShowHeaders = false;
            CurrentRequest?.Headers.Clear();
        }
        LogService.Instance.AddLog("ApiTester", $"已移除 {tabName} 配置页");

    }

    private void OnDeleteRow(object param)
    {
        if (param is not KeyValueModel row || CurrentRequest == null) return;

        var headerMatch = CurrentRequest.Headers
            .FirstOrDefault(x => x.InternalId == row.InternalId);
        if (headerMatch != null)
        {
            CurrentRequest.Headers.Remove(headerMatch);
            IsDirty = true;
            return;
        }

        var paramMatch = CurrentRequest.Params
            .FirstOrDefault(x => x.InternalId == row.InternalId);
        if (paramMatch != null)
        {
            CurrentRequest.Params.Remove(paramMatch);
            IsDirty = true;
        }
    }

    public void OnCloseTab(ApiTestTabModel tab)
    {
        if (tab == null) return;

        // 1. 该页签持有连接时，关闭前主动断开
        if (ReferenceEquals(_connectedTab, tab))
        {
            _connectedTab = null;
            _ = ReleaseConnectionAsync(tab.Request?.Protocol);
        }

        // 2. 从集合中移除
        OpenApiTabs.Remove(tab);

        // 3. 焦点切换逻辑
        if (OpenApiTabs.Any())
        {
            // 如果关闭的是当前激活的 Tab，则切换到最后一个
            if (ActiveApiTab == null || ActiveApiTab == tab)
            {
                ActiveApiTab = OpenApiTabs.Last();
            }
        }
        else
        {
            // 4. 关闭了最后一个 Tab，执行彻底清空
            ActiveApiTab = null;
            CurrentRequest = null;

            IsDirty = false;

            LogService.Instance.AddLog("API", "所有页签已关闭，内容已清空");
        }
    }

    private void AddStreamLog(string msg, MessageDirection dir = MessageDirection.Outbound)
    {
        Response.MessageStream.Add(new ApiMessageModel { Direction = dir, Content = msg });
    }

    private async Task ReleaseConnectionAsync(ApiProtocol? protocol)
    {
        try
        {
            switch (protocol)
            {
                case ApiProtocol.WebSocket:
                    await _wsService.DisconnectAsync();
                    break;
                case ApiProtocol.MQTT:
                    await _mqttService.DisconnectAsync();
                    break;
                case ApiProtocol.ProtocolKit:
                    await _kitService.DisconnectAsync();
                    break;
            }
        }
        catch (Exception ex)
        {
            LogService.Instance.AddLog("ApiTester", $"断开连接失败: {ex.Message}", "warning");
        }
    }

    private async Task SubscribeMqttTopicAsync(string topic)
    {
        try
        {
            await _mqttService.SubscribeAsync(topic, CurrentRequest?.QoS ?? 0);
            AddStreamLog($"↳ 已订阅: {topic}", MessageDirection.System);
        }
        catch (Exception ex)
        {
            AddStreamLog($"订阅失败: {ex.Message}", MessageDirection.System);
        }
    }

    private void OnSave()
    {
        if (CurrentRequest == null || ActiveApiTab == null) return;

        try
        {
            CurrentRequest.Name = ActiveApiTab.Request.Name;

            // 断言编辑区是独立集合，保存前回写到请求模型
            CurrentRequest.Assertions = Assertions.ToList();

            // 1. 物理保存到磁盘 (CurrentRequest 是 UI 正在操作的克隆体)
            _localStorageService.SaveApiRequest(CurrentRequest);

            // 2. 同步数据回 ActiveApiTab 里的原始 Request 对象 (引用同步)
            // 否则在不切换 Tab 的情况下，左侧树刷新后又会变回旧数据
            var original = ActiveApiTab.Request;

            SyncRequestData(CurrentRequest, original);

            // 3. 重置状态
            IsDirty = false;

            ActiveApiTab.IsDirty = false;


            // 保存全局变量到配置
            // 注意：过滤掉 Key 为空的无效数据
            _localStorageService.ConfigModel.GlobalVariables = GlobalVariables
                .Where(x => !string.IsNullOrWhiteSpace(x.Key))
                .GroupBy(x => x.Key)
                .ToDictionary(g => g.Key, g => g.Last().Value);

            // 物理保存 config.json
            _localStorageService.SaveAppConfig("API");

            // 4. 通知资源管理器刷新列表（更新左侧树名称）
            _ea.GetEvent<RefreshExplorerEvent>().Publish();

            LogService.Instance.AddLog("ApiTester", $"接口【{CurrentRequest.Name}】保存成功", "success");
        }
        catch (Exception ex)
        {
            LogService.Instance.AddLog("ApiTester", $"保存失败: {ex.Message}", "error");
        }
    }

    // 辅助方法：手动同步属性
    private void SyncRequestData(ApiRequestModel source, ApiRequestModel target)
    {
        _isSuppressingNotify = true; // 防止同步过程触发脏检查
        target.Name = source.Name;
        target.Description = source.Description;
        target.Protocol = source.Protocol;
        target.ProtocolKey = source.ProtocolKey;
        target.Status = source.Status;
        target.Type = source.Type;
        target.Url = source.Url;
        target.Method = source.Method;
        target.Body = source.Body;
        target.AuthType = source.AuthType;
        target.AuthToken = source.AuthToken;
        target.AuthUsername = source.AuthUsername;
        target.AuthPassword = source.AuthPassword;
        target.Username = source.Username;
        target.Password = source.Password;
        target.IgnoreSslErrors = source.IgnoreSslErrors;
        target.Topic = source.Topic;
        target.ClientId = source.ClientId;
        target.QoS = source.QoS;
        target.Retain = source.Retain;

        // 集合类必须 Clear 后 Add，或者重新实例化
        target.Headers = new ObservableCollection<KeyValueModel>(source.Headers);
        target.Params = new ObservableCollection<KeyValueModel>(source.Params);
        target.Assertions = source.Assertions.ToList();
        target.SubscribeTopics = new ObservableCollection<string>(source.SubscribeTopics ?? new());
        _isSuppressingNotify = false;
    }

    private void OnLoadApi(ApiRequestModel model)
    {
        _isSuppressingNotify = true;

        try
        {
            // 使用深拷贝是为了支持“放弃修改”功能
            var json = JsonConvert.SerializeObject(model);
            var clone = JsonConvert.DeserializeObject<ApiRequestModel>(json);
            if (clone == null) return;

            if (ActiveApiTab != null)
                ActiveApiTab.Working = clone;

            CurrentRequest = clone;

            // 确保集合不为空
            CurrentRequest.Params ??= new ObservableCollection<KeyValueModel>();
            CurrentRequest.Headers ??= new ObservableCollection<KeyValueModel>();
            CurrentRequest.SubscribeTopics ??= new ObservableCollection<string>();
            CurrentRequest.Assertions ??= new List<AssertionModel>();

            IsDirty = false;
            if (ActiveApiTab != null) ActiveApiTab.IsDirty = false;
        }
        finally
        {
            _isSuppressingNotify = false;
        }
    }

    private async Task OnConnect()
    {
        var tab = ActiveApiTab;
        if (tab?.Request == null) return;

        IsBusy = true;

        try
        {
            // 已连接则本次点击表示断开
            if (tab.Response.IsConnected || tab.Request.ConnState == ConnectionState.Connected)
            {
                await DisconnectTabAsync(tab);
                return;
            }

            // 同一时刻只维持一条实时连接，切换页签连接前先释放上一条
            if (_connectedTab != null && !ReferenceEquals(_connectedTab, tab))
            {
                await DisconnectTabAsync(_connectedTab);
            }

            _cts?.Cancel();
            _cts?.Dispose();
            _cts = new CancellationTokenSource();

            tab.Request.ConnState = ConnectionState.Connecting;
            if (CurrentRequest != null)
                CurrentRequest.ConnState = ConnectionState.Connecting;

            if (tab.Request.Protocol == ApiProtocol.WebSocket)
            {
                await _wsService.ConnectInternalAsync(CurrentRequest, tab.Response, _cts.Token);
            }
            else if (tab.Request.Protocol == ApiProtocol.MQTT)
            {
                await _mqttService.ConnectAsync(CurrentRequest, tab.Response, _cts.Token);
            }

            if (tab.Response.IsConnected)
            {
                _connectedTab = tab;
                tab.Request.ConnState = ConnectionState.Connected;
            }
            else
            {
                tab.Request.ConnState = ConnectionState.Disconnected;
            }

            if (CurrentRequest != null)
                CurrentRequest.ConnState = tab.Request.ConnState;
        }
        catch (Exception ex)
        {
            tab.Request.ConnState = ConnectionState.Disconnected;
            tab.Response.MessageStream.Add(new ApiMessageModel
            {
                Direction = MessageDirection.System,
                Content = $"✗ 连接失败: {ex.Message}"
            });
        }
        finally
        {
            IsBusy = false;
            DisconnectCommand.RaiseCanExecuteChanged();
        }
    }

    private async Task DisconnectTabAsync(ApiTestTabModel tab)
    {
        if (tab == null) return;

        await ReleaseConnectionAsync(tab.Request?.Protocol);

        tab.Response.IsConnected = false;
        tab.Request.ConnState = ConnectionState.Disconnected;
        tab.Response.Status = ApiTestStatus.Idle;

        if (ReferenceEquals(tab, ActiveApiTab) && CurrentRequest != null)
            CurrentRequest.ConnState = ConnectionState.Disconnected;

        if (ReferenceEquals(_connectedTab, tab))
            _connectedTab = null;
    }

    // 简单的正则替换逻辑
    private string ReplaceVars(string input, Dictionary<string, string> vars)
    {
        if (string.IsNullOrEmpty(input)) return input;
        return Regex.Replace(input, @"\{\{(.+?)\}\}", m =>
        {
            string key = m.Groups[1].Value.Trim();
            return vars.TryGetValue(key, out var val) ? val : m.Value;
        });
    }

    private ApiRequestModel CloneRequest(ApiRequestModel source)
    {
        if (source == null) return null;

        // 配置序列化设置，确保深度拷贝所有集合
        var settings = new JsonSerializerSettings
        {
            ObjectCreationHandling = ObjectCreationHandling.Replace,
            // 如果你的 KeyValueModel 等类有特殊的构造函数，可以在这里配置
        };

        // 1. 将原始对象序列化为 JSON 字符串
        string json = JsonConvert.SerializeObject(source, settings);

        // 2. 将 JSON 字符串反序列化为一个全新的实例
        var clone = JsonConvert.DeserializeObject<ApiRequestModel>(json, settings);

        // 特别注意：[JsonIgnore] 的属性（如 ConnState）不会被克隆
        // 但对于“发送请求”这个场景，这些 UI 状态属性通常不需要克隆

        return clone;
    }

    private async Task OnSend()
    {
        var tab = ActiveApiTab;
        if (CurrentRequest == null || tab == null) return;

        // 1. 获取变量字典（重复 Key 取最后一次定义，避免 ToDictionary 抛异常）
        var varDict = GlobalVariables
            .Where(x => !string.IsNullOrWhiteSpace(x.Key))
            .GroupBy(x => x.Key)
            .ToDictionary(g => g.Key, g => g.Last().Value);

        // 2. 深度克隆 Request 以防修改原始占位符
        var preparedRequest = CloneRequest(CurrentRequest);
        if (preparedRequest == null) return;

        if (preparedRequest.Protocol == ApiProtocol.MQTT
            && string.IsNullOrWhiteSpace(preparedRequest.Topic))
        {
            tab.Response.MessageStream.Add(new ApiMessageModel
            {
                Direction = MessageDirection.System,
                Content = "请先填写要发布的 Topic"
            });
            return;
        }

        // 3. 处理以 / 开头的相对路径
        string rawUrl = preparedRequest.Url?.Trim() ?? "";
        if (rawUrl.StartsWith("/"))
        {
            if (varDict.TryGetValue("baseurl", out var baseUrl))
            {
                baseUrl = baseUrl.TrimEnd('/');
                preparedRequest.Url = baseUrl + rawUrl;
            }
            else
            {
                LogService.Instance.AddLog("Warning", "检测到相对路径，但未定义全局变量 {{baseurl}}", "warning");
            }
        }

        // 4. 执行变量替换
        preparedRequest.Url = ReplaceVars(preparedRequest.Url, varDict);
        preparedRequest.Body = ReplaceVars(preparedRequest.Body, varDict);

        foreach (var h in preparedRequest.Headers)
            h.Value = VariableResolver.Resolve(h.Value, varDict);

        foreach (var p in preparedRequest.Params)
            p.Value = VariableResolver.Resolve(p.Value, varDict);

        _cts?.Cancel();
        _cts?.Dispose();
        _cts = new CancellationTokenSource();

        IsBusy = true;
        try
        {
            IProtocolService service = preparedRequest.Protocol switch
            {
                ApiProtocol.WebSocket => _wsService,
                ApiProtocol.MQTT => _mqttService,
                ApiProtocol.ProtocolKit => _kitService,
                _ => _httpService
            };

            if (preparedRequest.Protocol != ApiProtocol.HTTP
                && _connectedTab != null
                && !ReferenceEquals(_connectedTab, tab))
            {
                await DisconnectTabAsync(_connectedTab);
            }

            await service.ExecuteAsync(preparedRequest, tab.Response, _cts.Token);

            if (preparedRequest.Protocol != ApiProtocol.HTTP)
            {
                if (tab.Response.IsConnected)
                {
                    _connectedTab = tab;
                    tab.Request.ConnState = ConnectionState.Connected;
                }
                else
                {
                    tab.Request.ConnState = ConnectionState.Disconnected;
                }

                if (CurrentRequest != null)
                    CurrentRequest.ConnState = tab.Request.ConnState;
            }
        }
        catch (Exception ex)
        {
            LogService.Instance.AddLog("ApiTester", $"执行失败: {ex.Message}", "error");
            tab.Response.MessageStream.Add(new ApiMessageModel
            {
                Direction = MessageDirection.System,
                Content = $"执行失败: {ex.Message}"
            });
        }
        finally
        {
            IsBusy = false;
            DisconnectCommand.RaiseCanExecuteChanged();
        }
    }

    private async void OnDisconnect()
    {
        await DisconnectTabAsync(ActiveApiTab);
        DisconnectCommand.RaiseCanExecuteChanged();
    }

    #endregion
}


