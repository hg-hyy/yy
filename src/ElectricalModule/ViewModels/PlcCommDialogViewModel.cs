using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows.Threading;
using ElectricalModule.Services;
using Prism.Commands;
using Prism.Mvvm;
using Prism.Dialogs;
using ProtocolKit;

namespace ElectricalModule.ViewModels;

/// <summary>映射表一行（DataGrid 绑定 + 实时值刷新）。</summary>
public class PlcMappingRow : BindableBase
{
    private string _nodeId = "";
    private string _portId = "";
    private string _plcAddress = "";
    private bool _currentValue;
    private bool _isSelected;

    public string NodeId { get => _nodeId; set => SetProperty(ref _nodeId, value); }
    public string PortId { get => _portId; set => SetProperty(ref _portId, value); }
    /// <summary>地址编辑后回调（面板把改动写回 PlcCommunicationService，否则只改显示不生效）。</summary>
    public Action<PlcMappingRow>? AddressChanged;
    public string PlcAddress
    {
        get => _plcAddress;
        set
        {
            if (SetProperty(ref _plcAddress, value)) AddressChanged?.Invoke(this);
        }
    }
    public bool CurrentValue { get => _currentValue; set { if (SetProperty(ref _currentValue, value)) RaisePropertyChanged(nameof(ValueText)); } }
    /// <summary>位状态原值：只显示 0 / 1（颜色由 XAML 决定：0 红、1 绿）。</summary>
    public string ValueText => _currentValue ? "1" : "0";

    private string _writeInput = "1";
    /// <summary>待写值（0/1、true/false、数字；按地址类型自动推断 bool/byte/word/dword）。</summary>
    public string WriteInput { get => _writeInput; set => SetProperty(ref _writeInput, value); }
    public bool IsSelected { get => _isSelected; set => SetProperty(ref _isSelected, value); }
}

/// <summary>仿真实例行（仿 PLCSIM Advanced「1 Active PLC Instance(s)」列表）。</summary>
public class PlcInstanceRow : BindableBase
{
    private string _name = "";
    private string _ip = "";
    private bool _isRunning;
    public string Name { get => _name; set => SetProperty(ref _name, value); }
    public string Ip { get => _ip; set => SetProperty(ref _ip, value); }
    public bool IsRunning
    {
        get => _isRunning;
        set { if (SetProperty(ref _isRunning, value)) { RaisePropertyChanged(nameof(StatusText)); RaisePropertyChanged(nameof(StatusColor)); } }
    }
    public string StatusText => _isRunning ? "运行中" : "已停止";
    public string StatusColor => _isRunning ? "#22C55E" : "#EAB308";
}

/// <summary>
/// 一个连接参数输入项（由协议描述子里的 ProtocolParam 生成）。
/// 面板不为任何协议写死字段：加一个 provider，这里自动多一项。
/// </summary>
public class PlcConnectionField : BindableBase
{
    public string Key { get; init; } = "";
    public string Label { get; init; } = "";
    public string Hint { get; init; } = "";
    public string Placeholder { get; init; } = "";
    public bool Required { get; init; }

    /// <summary>控件形态：text（输入框）/ enum（下拉）/ bool（勾选）。Secret/Multiline 一律按文本处理。</summary>
    public string EditorKind { get; init; } = "text";

    public IReadOnlyList<string> Options { get; init; } = Array.Empty<string>();

    private string _value = "";
    public string Value
    {
        get => _value;
        set { if (SetProperty(ref _value, value)) { RaisePropertyChanged(nameof(Display)); RaisePropertyChanged(nameof(BoolValue)); } }
    }

    /// <summary>bool 型参数的勾选态（底层仍存字符串，provider 自己按 0/1/true/false 解析）。</summary>
    public bool BoolValue
    {
        get => Value.Trim().ToLowerInvariant() is "1" or "true" or "on" or "yes";
        set => Value = value ? "true" : "false";
    }

    /// <summary>状态栏/日志里给人看的一行。</summary>
    public string Display => $"{Label}={Value}";
}

/// <summary>
/// PLC 通讯面板（运行时）：连接参数 / 映射表 / 仿真 / 点动写位。
/// 与「PLC 通道编址」（设计期，扫 PLC_Input/PLC_Output 模块）是两件事，别混。
/// ★ 2026-11-03：连接参数区改成**按协议描述子动态生成** —— 顶部选协议，下面表单随之重建。
/// </summary>
public class PlcCommDialogViewModel : BindableBase, IDialogAware, IDisposable
{
    private readonly PlcCommunicationService _service;
    private Func<Task<string>>? _importFromCanvas;
    private DispatcherTimer? _refreshTimer;

    public PlcCommDialogViewModel(PlcCommunicationService service)
    {
        _service = service ?? new PlcCommunicationService();
        WireCommands();
    }

    /// <summary>
    /// 统一异常守卫：面板内任何命令/刷新异常都不允许逃出（逃出会打断 UI 甚至崩进程，
    /// 现场排查时也看不到上下文）。统一转成 StatusMessage + LastError。
    /// </summary>
    private async Task GuardAsync(string op, Func<Task> body)
    {
        try { await body(); }
        catch (Exception ex)
        {
            StatusMessage = $"{op}失败：{ex.Message}";
            LastError = $"[{op}] {ex.GetType().Name}: {ex.Message}{Environment.NewLine}{ex.StackTrace}";
        }
    }

    /// <summary>同步版守卫（Refresh 等）。</summary>
    private void Guard(string op, Action body)
    {
        try { body(); }
        catch (Exception ex)
        {
            LastError = $"[{op}] {ex.GetType().Name}: {ex.Message}{Environment.NewLine}{ex.StackTrace}";
        }
    }

    private void WireCommands()
    {
        ConnectCommand = new DelegateCommand(async () => await GuardAsync("连接", ConnectAsync));
        DisconnectCommand = new DelegateCommand(() => { _service.Disconnect(); Refresh(); StatusMessage = "已断开"; }, () => IsConnected).ObservesProperty(() => IsConnected);
        StartSimCommand = new DelegateCommand(() =>
        {
            // 虚拟时间缩放 → 轮询周期（1=实时 500ms；10=加速到 50ms；0.5=放慢到 1000ms）
            var interval = (int)Math.Clamp(500 / TimeScale, 50, 5000);
            _service.StartSimulation(interval);
            Instances.Clear();
            Instances.Add(new PlcInstanceRow { Name = InstanceName, Ip = ConnectionSummaryText, IsRunning = true });
            RaisePropertyChanged(nameof(InstanceSummary));
            Refresh();      // 状态一律从 service 读，避免"仿真=已连接"的假象
            StatusMessage = $"仿真已启动：{InstanceName}（{ProtocolText}），周期 {interval}ms（时间缩放 ×{TimeScaleText}）";
        });
        StopSimCommand = new DelegateCommand(() =>
        {
            _service.StopSimulation();
            foreach (var it in Instances) it.IsRunning = false;
            RaisePropertyChanged(nameof(InstanceSummary));
            Refresh();
            StatusMessage = "仿真已停止";
        });
        ImportCommand = new DelegateCommand(async () => await GuardAsync("导入", ImportAsync));
        RemoveMappingCommand = new DelegateCommand(RemoveSelected);
        ToggleBitCommand = new DelegateCommand(async () => await GuardAsync("写位", ToggleSelectedBitAsync));
        WriteValueCommand = new DelegateCommand<PlcMappingRow>(async row => await GuardAsync("写入", () => WriteRowValueAsync(row)));
        // ★ 博图习惯：双击「当前值」直接对 bool 取反
        ToggleValueCommand = new DelegateCommand<PlcMappingRow>(async row => await GuardAsync("取反", () => ToggleRowAsync(row)));
        AddMappingCommand = new DelegateCommand(AddManualMapping);
        RequestCloseCommand = new DelegateCommand(() => RequestClose.Invoke(new DialogResult(ButtonResult.OK)));
        RefreshCommand = new DelegateCommand(() => Guard("刷新", Refresh));
    }

    // ── PLCSIM 风格面板状态（2026-10-25 按用户给的 S7-PLCSIM Advanced 截图对齐）──────

    /// <summary>左侧导航分区：0=在线访问 1=仿真设置 2=信号映射 3=诊断。</summary>
    private int _selectedSection;
    public int SelectedSection { get => _selectedSection; set => SetProperty(ref _selectedSection, value); }

    /// <summary>在线访问方式（0=PLCSIM 本地 1=TCP/IP 单适配器 2=TCP/IP 多适配器）。</summary>
    private int _onlineAccessMode = 1;
    public int OnlineAccessMode { get => _onlineAccessMode; set => SetProperty(ref _onlineAccessMode, value); }

    private string _commInterface = "以太网";
    public string CommInterface { get => _commInterface; set => SetProperty(ref _commInterface, value); }

    /// <summary>虚拟时间缩放：0.01~100（1=实时；>1 加速，<1 减速）。</summary>
    private double _timeScale = 1.0;
    public double TimeScale
    {
        get => _timeScale;
        set
        {
            var v = Math.Clamp(value, 0.01, 100);
            if (SetProperty(ref _timeScale, v)) RaisePropertyChanged(nameof(TimeScaleText));
        }
    }
    public string TimeScaleText => TimeScale.ToString("0.##");

    private bool _strictTiming = true;
    public bool StrictTiming { get => _strictTiming; set => SetProperty(ref _strictTiming, value); }

    private string _instanceName = "TIA-SIM-1";
    public string InstanceName { get => _instanceName; set => SetProperty(ref _instanceName, value); }

    private string _subnetMask = "255.255.255.0";
    public string SubnetMask { get => _subnetMask; set => SetProperty(ref _subnetMask, value); }

    private string _defaultGateway = "";
    public string DefaultGateway { get => _defaultGateway; set => SetProperty(ref _defaultGateway, value); }

    // ── 协议选择 + schema 动态表单 ──────────────────────────────────────────

    /// <summary>协议下拉的选项：注册了什么 provider 就有什么，不是写死的枚举。</summary>
    public IReadOnlyList<ProtocolDescriptor> Protocols => PlcCommunicationService.AvailableProtocols;

    private string _protocolKey = "";
    public string ProtocolKey
    {
        get => _protocolKey;
        set
        {
            if (SetProperty(ref _protocolKey, value))
            {
                RebuildConnectionFields();
                RaisePropertyChanged(nameof(ProtocolText));
                RaisePropertyChanged(nameof(AddressHintText));
                RaisePropertyChanged(nameof(ProtocolNoteText));
                RaisePropertyChanged(nameof(ConnectionSummaryText));
            }
        }
    }

    public string ProtocolText
    {
        get
        {
            var d = ProtocolRegistry.FindDescriptor(ProtocolKey);
            return d == null ? (string.IsNullOrWhiteSpace(ProtocolKey) ? "未选择协议" : $"未注册：{ProtocolKey}") : d.DisplayName;
        }
    }

    /// <summary>地址写法说明（由描述子给，面板不再手写文案）。</summary>
    public string AddressHintText => ProtocolRegistry.FindDescriptor(ProtocolKey)?.AddressHint ?? "先在上方选择协议";

    /// <summary>诊断页的协议说明：概述 + 地址写法 + 该协议支持的操作，全部取自描述子。</summary>
    public string ProtocolNoteText
    {
        get
        {
            var d = ProtocolRegistry.FindDescriptor(ProtocolKey);
            if (d == null) return "先在「连接参数」里选择协议";
            var ops = string.Join(" / ", d.Operations.Select(o => o.Label));
            return $"· {d.Summary}\n· 地址写法：{d.AddressHint}\n· 支持操作：{ops}";
        }
    }

    /// <summary>当前表单的连接参数（键 = 描述子参数 Key）。</summary>
    public ObservableCollection<PlcConnectionField> ConnectionFields { get; } = new();

    /// <summary>给状态栏/仿真实例用的一行连接摘要（IP:端口 等）。</summary>
    public string ConnectionSummaryText
    {
        get
        {
            var parts = ConnectionFields.Where(f => !string.IsNullOrWhiteSpace(f.Value)).Select(f => f.Value);
            return string.Join(" · ", parts);
        }
    }

    /// <summary>按协议描述子重建表单；已填过的同名字段保留原值（切协议不该把 IP 清空）。</summary>
    private void RebuildConnectionFields()
    {
        var old = ConnectionFields.ToDictionary(f => f.Key, f => f.Value, StringComparer.OrdinalIgnoreCase);
        ConnectionFields.Clear();
        var d = ProtocolRegistry.FindDescriptor(ProtocolKey);
        if (d == null) { RaisePropertyChanged(nameof(ConnectionSummaryText)); return; }
        foreach (var p in d.ConnectionParams)
        {
            var kind = p.Kind switch
            {
                ProtocolParamKind.Enum => "enum",
                ProtocolParamKind.Bool => "bool",
                _ => "text",
            };
            var val = old.TryGetValue(p.Key, out var prev) && !string.IsNullOrWhiteSpace(prev) ? prev : p.Default;
            ConnectionFields.Add(new PlcConnectionField
            {
                Key = p.Key,
                Label = p.Label,
                // 说明列不留空：没写 Hint 就退回「必填 / 默认值」。Secret 的默认值不上屏（铁律：界面不回显明文凭据）。
                Hint = !string.IsNullOrEmpty(p.Hint) ? p.Hint
                    : p.Required ? "必填"
                    : p.Kind == ProtocolParamKind.Secret || string.IsNullOrEmpty(p.Default) ? ""
                    : $"默认 {p.Default}",
                Placeholder = p.Placeholder,
                Required = p.Required,
                EditorKind = kind,
                Options = p.Options,
                Value = val,
            });
        }
        RaisePropertyChanged(nameof(ConnectionSummaryText));
    }

    /// <summary>把表单收成字符串字典交给服务（provider 会按描述子补默认值）。</summary>
    private Dictionary<string, string> CollectConnectionParams()
        => ConnectionFields
            .Where(f => !string.IsNullOrWhiteSpace(f.Value))
            .ToDictionary(f => f.Key, f => f.Value.Trim(), StringComparer.OrdinalIgnoreCase);

    private string _runtimeManagerPort = "50000";
    public string RuntimeManagerPort { get => _runtimeManagerPort; set => SetProperty(ref _runtimeManagerPort, value); }

    private bool _showNotifications = true;
    public bool ShowNotifications { get => _showNotifications; set => SetProperty(ref _showNotifications, value); }

    /// <summary>仿真实例列表（启动仿真后出现一行）。</summary>
    public ObservableCollection<PlcInstanceRow> Instances { get; } = new();
    public string InstanceSummary => Instances.Count == 0 ? "0 个活动实例" : $"{Instances.Count} 个活动实例";

    // ── 连接参数（表单字段由协议描述子生成，见 ConnectionFields）─────────────

    private bool _isConnected;
    // ════════════════════════════════════════════════════════════════════
    //  ★ 2026-10-25 用户定版：运行模式 / 编辑模式（只能二选一）
    //    编辑模式（默认）= 普通绘图：不能连 PLC，画布不上电、不通电高亮；
    //    运行模式 = 才能连接，画布才做通断传播与通电着色。
    // ════════════════════════════════════════════════════════════════════
    /// <summary>是否运行模式（连 PLC / 元件通电高亮）。</summary>
    public bool IsRunMode
    {
        get => _service.RunMode;
        set
        {
            if (value == _service.RunMode) return;
            _service.SetRunMode(value);
            RaisePropertyChanged();
            RaisePropertyChanged(nameof(IsEditMode));
            RaisePropertyChanged(nameof(CanConnect));
            RaisePropertyChanged(nameof(RunModeHint));
            StatusMessage = value
                ? "已切到运行模式：可以连接 PLC，画布按真实通断/输出点亮"
                : "已切到编辑模式：普通绘图，不连 PLC、元件不上电";
        }
    }

    /// <summary>是否编辑模式（与 IsRunMode 互斥，供 RadioButton 双向绑定）。</summary>
    public bool IsEditMode
    {
        get => !_service.RunMode;
        set { if (value) IsRunMode = false; }
    }

    /// <summary>连接按钮是否可用：只有运行模式才允许连接。</summary>
    public bool CanConnect => _service.RunMode;

    public string RunModeHint => _service.RunMode
        ? "运行模式：可连接 PLC / 仿真；画布按「电流流过元件」通电高亮"
        : "编辑模式：普通绘图。需要联调 PLC 或查看通电效果时切到运行模式";

    public bool IsConnected { get => _isConnected; private set { if (SetProperty(ref _isConnected, value)) RaisePropertyChanged(nameof(ConnectionText)); } }
    /// <summary>
    /// 连接状态与仿真模式是两个独立维度，组合显示：
    ///   未连接 / 未连接 · 仿真中 / 已连接 / 已连接 · 仿真中
    /// </summary>
    public string ConnectionText
    {
        get
        {
            var conn = _service.IsConnected ? "已连接" : "未连接";
            return _service.IsSimulation ? conn + " · 仿真中" : conn;
        }
    }

    private string _statusMessage = "就绪";
    public string StatusMessage { get => _statusMessage; set => SetProperty(ref _statusMessage, value); }

    private string _lastError = "";
    public string LastError { get => _lastError; set => SetProperty(ref _lastError, value); }

    public ObservableCollection<PlcMappingRow> Mappings { get; } = new();

    public DelegateCommand ConnectCommand { get; private set; } = null!;
    public DelegateCommand DisconnectCommand { get; private set; } = null!;
    public DelegateCommand StartSimCommand { get; private set; } = null!;
    public DelegateCommand StopSimCommand { get; private set; } = null!;
    public DelegateCommand ImportCommand { get; private set; } = null!;
    public DelegateCommand RemoveMappingCommand { get; private set; } = null!;
    public DelegateCommand ToggleBitCommand { get; private set; } = null!;
    public DelegateCommand<PlcMappingRow> WriteValueCommand { get; private set; } = null!;
    /// <summary>双击「当前值」取反（bool 位）。</summary>
    public DelegateCommand<PlcMappingRow> ToggleValueCommand { get; private set; } = null!;
    public DelegateCommand AddMappingCommand { get; private set; } = null!;
    public DelegateCommand RequestCloseCommand { get; private set; } = null!;
    public DelegateCommand RefreshCommand { get; private set; } = null!;

    // 新增映射输入
    private string _newNodeId = "";
    public string NewNodeId { get => _newNodeId; set => SetProperty(ref _newNodeId, value); }
    private string _newPortId = "DQ0";
    public string NewPortId { get => _newPortId; set => SetProperty(ref _newPortId, value); }
    private string _newAddress = "";
    public string NewAddress { get => _newAddress; set => SetProperty(ref _newAddress, value); }

    // ── 行为 ────────────────────────────────────────────────────────────────

    private async Task ConnectAsync()
    {
        var missing = ConnectionFields.FirstOrDefault(f => f.Required && string.IsNullOrWhiteSpace(f.Value));
        if (missing != null) { StatusMessage = $"请填写「{missing.Label}」"; return; }
        StatusMessage = $"正在连接 {ProtocolText}（{ConnectionSummaryText}）…";
        var ok = await _service.ConnectAsync(ProtocolKey, CollectConnectionParams());
        Refresh();
        StatusMessage = ok ? $"已连接 {ProtocolText}，开始轮询" : $"{ProtocolText} 连接失败";
        LastError = _service.LastError;
    }

    private async Task ImportAsync()
    {
        if (_importFromCanvas == null) { StatusMessage = "当前上下文不支持从画布导入"; return; }
        StatusMessage = await _importFromCanvas();
        Refresh();
    }

    private void AddManualMapping()
    {
        if (string.IsNullOrWhiteSpace(NewNodeId) || string.IsNullOrWhiteSpace(NewAddress))
        {
            StatusMessage = "请填写元件 ID 与 PLC 地址";
            return;
        }
        var addr = _service.NormalizeAddress(NewAddress);
        _service.Map(NewNodeId.Trim(), NewPortId.Trim(), addr);
        // 地址写法与当前协议不符：仍然登记（用户可能先建映射后连 PLC），但要说清楚
        StatusMessage = _service.IsPointAddress(addr)
            ? $"已添加映射 {NewNodeId} → {addr}"
            : $"已添加映射 {NewNodeId} → {addr}，但 {ProtocolText} 认不出这个写法（{AddressHintText}）";
        NewNodeId = "";
        Refresh();
    }

    private void RemoveSelected()
    {
        var rows = Mappings.Where(r => r.IsSelected).ToList();
        if (rows.Count == 0) { StatusMessage = "请先勾选要删除的映射"; return; }
        foreach (var r in rows) _service.Mappings.TryRemove(r.NodeId, out _);
        StatusMessage = $"已删除 {rows.Count} 条映射";
        Refresh();
    }

    private async Task ToggleSelectedBitAsync()
    {
        var row = Mappings.FirstOrDefault(r => r.IsSelected) ?? Mappings.FirstOrDefault();
        if (row == null) { StatusMessage = "没有可写的映射"; return; }
        var next = !row.CurrentValue;
        await _service.ForceWriteSignalAsync(row.NodeId, next);
        StatusMessage = $"已写入 {row.NodeId} ({row.PlcAddress}) = {(next ? 1 : 0)}" +
                        (_service.IsSimulation ? "（仿真模式，直接翻转）" : "");
        Refresh();
    }

    /// <summary>
    /// <summary>双击取反：读当前值 → 写反值。</summary>
    private async Task ToggleRowAsync(PlcMappingRow? row)
    {
        if (row == null) return;
        var next = !row.CurrentValue;
        var (ok, msg) = await _service.WriteValueAsync(row.NodeId, next ? "1" : "0");
        StatusMessage = (ok ? "✔ 取反 " : "✖ ") + msg;
        LastError = ok ? "" : _service.LastError;
        Refresh();
    }

    /// <summary>按行写入用户输入的值。</summary>
    private async Task WriteRowValueAsync(PlcMappingRow? row)
    {
        if (row == null) { StatusMessage = "没有选中行"; return; }
        var (ok, msg) = await _service.WriteValueAsync(row.NodeId, row.WriteInput);
        StatusMessage = (ok ? "✔ " : "✖ ") + msg;
        LastError = ok ? "" : _service.LastError;
        Refresh();
    }

    /// 从服务快照同步到表格。★ 增量更新：不清空集合（否则 400ms 刷新会打断单元格编辑、丢焦点），
    /// 只按 NodeId 增删/更新「当前值」，**不动用户正在编辑的 PlcAddress**。
    /// </summary>
    public void Refresh()
    {
        var snapshot = _service.Snapshot();
        var byId = snapshot.ToDictionary(m => m.NodeId, m => m, StringComparer.OrdinalIgnoreCase);

        // 删除已不存在的
        for (int i = Mappings.Count - 1; i >= 0; i--)
        {
            if (!byId.ContainsKey(Mappings[i].NodeId)) Mappings.RemoveAt(i);
        }
        // 更新已有（只同步当前值/端口，地址交给用户编辑）
        foreach (var row in Mappings)
        {
            if (!byId.TryGetValue(row.NodeId, out var m)) continue;
            row.CurrentValue = m.CurrentValue;
            if (string.IsNullOrWhiteSpace(row.WriteInput)) row.WriteInput = m.CurrentValue ? "1" : "0";
            if (!string.IsNullOrEmpty(m.PortId) && row.PortId != m.PortId) row.PortId = m.PortId;
        }
        // 新增
        foreach (var m in snapshot.OrderBy(x => x.NodeId, StringComparer.OrdinalIgnoreCase))
        {
            if (Mappings.Any(r => string.Equals(r.NodeId, m.NodeId, StringComparison.OrdinalIgnoreCase))) continue;
            var row = new PlcMappingRow
            {
                NodeId = m.NodeId,
                PortId = m.PortId,
                PlcAddress = m.PlcAddress,
                CurrentValue = m.CurrentValue
            };
            row.AddressChanged = r =>
            {
                var addr = _service.NormalizeAddress(r.PlcAddress);
                _service.Map(r.NodeId, r.PortId, addr);
                StatusMessage = $"地址已更新：{r.NodeId} → {addr}" +
                                (_service.IsPointAddress(addr) ? "" : $"（{ProtocolText} 认不出这个写法）");
            };
            Mappings.Add(row);
        }
        IsConnected = _service.IsConnected;
        LastError = _service.LastError;
        RaisePropertyChanged(nameof(ConnectionText));   // 仿真开关变化也要刷新
        RaisePropertyChanged(nameof(MappingCountText));
        RaisePropertyChanged(nameof(AddressConflictText));
        RaisePropertyChanged(nameof(HasAddressConflict));
        if (HasAddressConflict) StatusMessage = AddressConflictText;
    }

    public string MappingCountText => $"{Mappings.Count} 个信号";

    /// <summary>
    /// ★ 2026-10-25：地址冲突检查（用户问"是不是 UI PLC 输入模块的问题"）。
    ///   两条映射**指向同一个 PLC 地址**时，写任意一个都会改到另一个 —— 表现就是
    ///   "按下一个开关，另一个跟着变"。这里把它显式报出来，不用猜。
    /// </summary>
    public string AddressConflictText
    {
        get
        {
            var dup = Mappings
                .Where(r => !string.IsNullOrWhiteSpace(r.PlcAddress))
                .GroupBy(r => _service.NormalizeAddress(r.PlcAddress), StringComparer.OrdinalIgnoreCase)
                .Where(g => g.Count() > 1)
                .Select(g => $"{g.Key} ← {string.Join("/", g.Select(x => x.NodeId))}")
                .ToList();
            return dup.Count == 0 ? "" : "⚠ PLC 地址冲突（会互相影响）：" + string.Join("；", dup);
        }
    }

    public bool HasAddressConflict => AddressConflictText.Length > 0;

    // ── IDialogAware ────────────────────────────────────────────────────────

    public string Title => "PLC 通讯面板（真实协议 / 仿真）";
    public DialogCloseListener RequestClose { get; } = new();

    public bool CanCloseDialog() => true;

    public void OnDialogClosed() => Dispose();

    public void OnDialogOpened(IDialogParameters parameters)
    {
        if (parameters.ContainsKey("ImportFromCanvas"))
            _importFromCanvas = parameters.GetValue<Func<Task<string>>>("ImportFromCanvas");

        if (parameters.ContainsKey("Protocol")) ProtocolKey = parameters.GetValue<string>("Protocol");

        // ★★ 2026-10-28：从 &lt;工程名&gt;.plc 恢复连接参数；2026-11-03 起协议与参数一并按描述子回填
        //   （宿主已在载入工程时调 _service.ApplySavedConnection，这里只是把同一份内容显示出来）。
        try
        {
            var lc = _service.LastConnection;
            var key = ProtocolRegistry.Find(lc.Protocol)?.Descriptor.Key;
            if (!string.IsNullOrEmpty(key)) ProtocolKey = key;
            if (string.IsNullOrEmpty(ProtocolKey)) ProtocolKey = Protocols.Count > 0 ? Protocols[0].Key : "";
            foreach (var f in ConnectionFields)
            {
                if (lc.Parameters.TryGetValue(f.Key, out var v) && !string.IsNullOrWhiteSpace(v)) f.Value = v;
            }
            RaisePropertyChanged(nameof(ConnectionSummaryText));
        }
        catch { /* 预填失败不影响面板打开 */ }

        Refresh();
        // 实时刷新（仿真/真实轮询都会改 CurrentValue）
        _refreshTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(400) };
        _refreshTimer.Tick += (s, e) => Guard("定时刷新", Refresh);
        _refreshTimer.Start();
    }

    public void Dispose()
    {
        _refreshTimer?.Stop();
        _refreshTimer = null;
    }
}
