using Core.Enums;
using Core.Events;
using Core.Interfaces;
using Core.Models;
using ProtocolKit;
using Shared.Services;
using Core.Services;
using System.Collections.ObjectModel;
using System.IO;
using System.Windows;
using Tools.Services;

namespace TestModule.ViewModels;

public class FlowViewModel : BindableBase
{
    private CancellationTokenSource? _cts;
    public ObservableCollection<FlowNode> Nodes { get; } = new();
    public ObservableCollection<FlowConnection> Connections { get; } = new();
    public ObservableCollection<NodeTemplate> NodeTemplates { get; } = new();


    public Action? RequestFocusOnNodes { get; set; }

    // 图形数据
    public FlowModel Graph { get; set; } = new();

    // 选中状态
    private FlowNode? _selectedNode;

    public FlowNode? SelectedNode
    {
        get => _selectedNode;
        set
        {
            SetProperty(ref _selectedNode, value);
            RaisePropertyChanged(nameof(HasSelectedNode));
            SyncProtocolFormFromNode();
        }
    }

    public void SelectNode(FlowNode node, bool multi)
    {
        if (!multi)
        {
            // 清除所有已选高亮
            foreach (var n in SelectedNodes) n.IsSelected = false;
            SelectedNodes.Clear();
        }

        if (!SelectedNodes.Contains(node))
        {
            node.IsSelected = true;
            SelectedNodes.Add(node);
        }

        SetProperty(ref _selectedNode, node);
        RaisePropertyChanged(nameof(HasSelectedNode));

        ShowConfigPanel = true;
        RaisePropertyChanged(nameof(IsMultiSelect));
    }


    #region 多选


    private double _offsetX;
    public double OffsetX
    {
        get => _offsetX;
        set => SetProperty(ref _offsetX, value);
    }

    private double _offsetY;
    public double OffsetY
    {
        get => _offsetY;
        set => SetProperty(ref _offsetY, value);
    }

    private double _scale = 1.0;
    public double Scale
    {
        get => _scale;
        set => SetProperty(ref _scale, Math.Clamp(value, 0.3, 3.0));
    }

    public void UpdateConnectionPoints(FlowNode node)
    {
        if (node == null) return;

        foreach (var conn in Connections)
        {
            bool changed = false;

            // 该节点作为源节点
            if (conn.SourceNodeId == node.Id)
            {
                // 找到对应输出端口索引
                var portIndex = node.OutputPorts
                    .Select((p, i) => new { p, i })
                    .FirstOrDefault(x => x.p.Id == conn.SourcePortId)?.i ?? 0;

                conn.StartPoint = GetOutputPortPosition(node, portIndex);
                changed = true;
            }

            // 该节点作为目标节点
            if (conn.TargetNodeId == node.Id)
            {
                conn.EndPoint = GetInputPortPosition(node);
                changed = true;
            }

            if (changed)
                conn.UpdateLabelPosition();
        }
    }

    public CorePoint GetOutputPortPosition(FlowNode node, int portIndex = 0)
    {
        double portSpacing = node.Height / (node.OutputPorts.Count + 1);
        double portY = node.Y + portSpacing * (portIndex + 1);
        double portX = node.X + node.Width;

        return new CorePoint(portX, portY);
    }

    public CorePoint GetInputPortPosition(FlowNode node)
    {
        return new CorePoint(node.X, node.Y + node.Height / 2);
    }

    public void UpdateAllConnectionPoints()
    {
        foreach (var node in Nodes)
            UpdateConnectionPoints(node);
    }

    public bool IsMultiSelect => SelectedNodes.Count > 1;

    // 封装公开方法供 View 调用
    public void NotifyMultiSelectChanged()
    {
        // 在 ViewModel 内部调用，合法
        RaisePropertyChanged(nameof(IsMultiSelect));
    }

    // ToggleSelection 内部调用，合法
    public void ToggleSelection(FlowNode node)
    {
        if (SelectedNodes.Contains(node))
        {
            node.IsSelected = false;
            SelectedNodes.Remove(node);

            var last = SelectedNodes.Count > 0 ? SelectedNodes[^1] : null;
            SetProperty(ref _selectedNode, last);
            RaisePropertyChanged(nameof(HasSelectedNode));
            ShowConfigPanel = last != null;
        }
        else
        {
            node.IsSelected = true;
            SelectedNodes.Add(node);

            SetProperty(ref _selectedNode, node);
            RaisePropertyChanged(nameof(HasSelectedNode));
            ShowConfigPanel = true;
        }
        NotifyMultiSelectChanged();
    }

    public void ClearAllSelection()
    {
        foreach (var node in SelectedNodes.ToList())
            node.IsSelected = false;

        SelectedNodes.Clear();

        // ✅ 直接赋 null，不触发 IsSelected 操作
        SetProperty(ref _selectedNode, null);
        RaisePropertyChanged(nameof(HasSelectedNode));

        ShowConfigPanel = false;
        NotifyMultiSelectChanged();
    }

    public ObservableCollection<FlowNode> SelectedNodes { get; } = new();


    #endregion

    private double _gridSpacing = 40.0;
    public double GridSpacing
    {
        get => _gridSpacing;
        set => SetProperty(ref _gridSpacing, Math.Clamp(value, 10, 200));
    }

    // 增加调整间距的命令
    public DelegateCommand<string> AdjustGridSpacingCommand => new((p) =>
    {
        if (p == "+") GridSpacing += 10;
        else GridSpacing -= 10;
    });

    public bool HasSelectedNode => SelectedNode != null;

    private FlowConnection? _selectedConnection;
    public FlowConnection? SelectedConnection
    {
        get => _selectedConnection;
        set => SetProperty(ref _selectedConnection, value);
    }

    // 画布状态
    private double _canvasScale = 1.0;
    public double CanvasScale
    {
        get => _canvasScale;
        set => SetProperty(ref _canvasScale, Math.Clamp(value, 0.3, 3.0));
    }

    private double _canvasOffsetX;
    public double CanvasOffsetX
    {
        get => _canvasOffsetX;
        set => SetProperty(ref _canvasOffsetX, value);
    }

    private double _canvasOffsetY;
    public double CanvasOffsetY
    {
        get => _canvasOffsetY;
        set => SetProperty(ref _canvasOffsetY, value);
    }

    // 连线状态（拖拽连线）
    private bool _isConnecting;
    public bool IsConnecting
    {
        get => _isConnecting;
        set => SetProperty(ref _isConnecting, value);
    }

    private string _connectingFromPort = "";
    public string ConnectingFromPort
    {
        get => _connectingFromPort;
        set => SetProperty(ref _connectingFromPort, value);
    }

    private string _connectingFromNode = "";
    public string ConnectingFromNode
    {
        get => _connectingFromNode;
        set => SetProperty(ref _connectingFromNode, value);
    }

    private Point _connectingEnd;
    public Point ConnectingEnd
    {
        get => _connectingEnd;
        set
        {
            SetProperty(ref _connectingEnd, value);
            RaisePropertyChanged(nameof(TempConnectionPath));
        }
    }

    private Point _connectingStart;
    public Point ConnectingStart
    {
        get => _connectingStart;
        set
        {
            SetProperty(ref _connectingStart, value);
            RaisePropertyChanged(nameof(TempConnectionPath));
        }
    }

    public string TempConnectionPath
    {
        get
        {
            var s = ConnectingStart;
            var e = ConnectingEnd;
            double cp = Math.Max(Math.Abs(e.X - s.X) * 0.5, 60);
            return $"M {s.X},{s.Y} C {s.X + cp},{s.Y} {e.X - cp},{e.Y} {e.X},{e.Y}";
        }
    }

    // 执行状态
    private bool _isRunning;
    public bool IsRunning
    {
        get => _isRunning;
        set
        {
            SetProperty(ref _isRunning, value);
            RaisePropertyChanged(nameof(CanRun));
        }
    }

    public bool CanRun => !IsRunning;

    private string _runLog = "";
    public string RunLog
    {
        get => _runLog;
        set => SetProperty(ref _runLog, value);
    }

    private int _successCount;
    public int SuccessCount
    {
        get => _successCount;
        set => SetProperty(ref _successCount, value);
    }

    private int _failCount;
    public int FailCount
    {
        get => _failCount;
        set => SetProperty(ref _failCount, value);
    }

    // AI 生成
    private string _aiInput = "";
    public string AiInput
    {
        get => _aiInput;
        set => SetProperty(ref _aiInput, value);
    }

    private bool _isGenerating;
    public bool IsGenerating
    {
        get => _isGenerating;
        set => SetProperty(ref _isGenerating, value);
    }

    private string _aiMode = "desc"; // "desc" | "gherkin"
    public string AiMode
    {
        get => _aiMode;
        set => SetProperty(ref _aiMode, value);
    }

    private bool _showAiPanel;
    public bool ShowAiPanel
    {
        get => _showAiPanel;
        set => SetProperty(ref _showAiPanel, value);
    }

    private bool _showConfigPanel;
    public bool ShowConfigPanel
    {
        get => _showConfigPanel;
        set => SetProperty(ref _showConfigPanel, value);
    }

    private bool _showLogPanel;
    public bool ShowLogPanel
    {
        get => _showLogPanel;
        set => SetProperty(ref _showLogPanel, value);
    }

    // 命令   
    public DelegateCommand RunCommand { get; }
    public DelegateCommand StopCommand { get; }
    public DelegateCommand ClearCommand { get; }
    public DelegateCommand AutoLayoutCommand { get; }
    public DelegateCommand GenerateFlowCommand { get; }
    public DelegateCommand ToggleAiPanelCommand { get; }
    public DelegateCommand ZoomInCommand { get; }
    public DelegateCommand ZoomOutCommand { get; }
    public DelegateCommand ZoomResetCommand { get; }
    public DelegateCommand<NodeTemplate> AddNodeCommand { get; }
    public DelegateCommand<FlowNode> DeleteNodeCommand { get; }
    public DelegateCommand DeleteCommand { get; }
    public DelegateCommand<FlowNode> SelectNodeCommand { get; }
    public DelegateCommand<FlowConnection> DeleteConnectionCommand { get; }
    public DelegateCommand DeselectAllCommand { get; }
    public DelegateCommand SaveCommand { get; }

    public DelegateCommand<string> AlignCommand { get; }




    private readonly IEventAggregator _ea;

    private IStorageService _storageService;

    private readonly IFlowService _engine;

    private readonly IGenerateService _generator;

    private IStudioInterface _appContext;

    public FlowViewModel(
        IFlowService engine, 
        IGenerateService generator, 
        IEventAggregator ea, 
        IStorageService storageService,
        IStudioInterface studioInterface)
    {
        _engine = engine;
        _generator = generator;
        _ea = ea;
        _storageService = storageService;
        _appContext = studioInterface;

        // 初始化节点模板
        InitTemplates();

        // 创建默认流程
        CreateSampleGraph();

        RunCommand = new DelegateCommand(async () => await OnRun(),
            () => CanRun).ObservesProperty(() => IsRunning);

        StopCommand = new DelegateCommand(() => _cts?.Cancel(),
            () => IsRunning).ObservesProperty(() => IsRunning);

        ClearCommand = new DelegateCommand(OnClear);

        AutoLayoutCommand = new DelegateCommand(() =>
        {
            _generator.AutoLayout(Graph);

            RefreshConnectionPoints();
        });

        GenerateFlowCommand = new DelegateCommand(
            async () => await OnGenerateFlow(),
            () => !IsGenerating && !string.IsNullOrWhiteSpace(AiInput))
            .ObservesProperty(() => IsGenerating)
            .ObservesProperty(() => AiInput);

        ToggleAiPanelCommand = new DelegateCommand(() => ShowAiPanel = !ShowAiPanel);

        ZoomInCommand = new DelegateCommand(() => CanvasScale += 0.1);

        ZoomOutCommand = new DelegateCommand(() => CanvasScale -= 0.1);

        //ZoomResetCommand = new DelegateCommand(() =>
        //{
        //    CanvasScale = 1;
        //    CanvasOffsetX = -9500;
        //    CanvasOffsetY = -9800;
        //});


        ZoomResetCommand = new DelegateCommand(() =>
        {
            // 重置缩放并重新聚焦节点群（由 View 的 FocusOnNodes 完成）
            CanvasScale = 1.0;
            RequestFocusOnNodes?.Invoke();
        });


        AddNodeCommand = new DelegateCommand<NodeTemplate>(OnAddNode);

        DeleteNodeCommand = new DelegateCommand<FlowNode>(OnDeleteNode);

        DeleteCommand = new DelegateCommand(ExecuteDelete);

        SelectNodeCommand = new DelegateCommand<FlowNode>(node =>
        {
            SelectedNode = node;
            ShowConfigPanel = node != null;
        });

        DeleteConnectionCommand = new DelegateCommand<FlowConnection>(conn =>
        {
            if (conn != null) Graph.Connections.Remove(conn);
        });

        DeselectAllCommand = new DelegateCommand(ClearAllSelection);

        AlignCommand = new DelegateCommand<string>(OnAlign, (p) => IsMultiSelect)
        .ObservesProperty(() => IsMultiSelect);


        // 增加保存命令
        SaveCommand = new DelegateCommand(() => PersistCurrentGraph(refreshExplorer: true));

        Attach();

    }


    public IEnumerable<IGrouping<string, NodeTemplate>> GroupedTemplates =>
        NodeTemplates.GroupBy(t => t.Category);

    private void OnAlign(string direction)
    {
        if (SelectedNodes.Count < 2) return;

        switch (direction)
        {
            case "Top":
                {
                    double minY = SelectedNodes.Min(n => n.Y);
                    foreach (var n in SelectedNodes) n.Y = minY;
                    break;
                }
            case "Bottom":
                {
                    double maxBottom = SelectedNodes.Max(n => n.Y + n.Height);
                    foreach (var n in SelectedNodes) n.Y = maxBottom - n.Height;
                    break;
                }
            case "Left":
                {
                    double minX = SelectedNodes.Min(n => n.X);
                    foreach (var n in SelectedNodes) n.X = minX;
                    break;
                }
            case "Right":
                {
                    double maxRight = SelectedNodes.Max(n => n.X + n.Width);
                    foreach (var n in SelectedNodes) n.X = maxRight - n.Width;
                    break;
                }
            case "CenterH": // 所有节点 Y 中心线对齐（水平对齐基准线）
                {
                    double avgCenterY = SelectedNodes.Average(n => n.Y + n.Height / 2.0);
                    foreach (var n in SelectedNodes) n.Y = avgCenterY - n.Height / 2.0;
                    break;
                }
            case "CenterV": // 所有节点 X 中心线对齐（垂直对齐基准线）
                {
                    double avgCenterX = SelectedNodes.Average(n => n.X + n.Width / 2.0);
                    foreach (var n in SelectedNodes) n.X = avgCenterX - n.Width / 2.0;
                    break;
                }
            case "DistH": // 横向等间距
                {
                    var sorted = SelectedNodes.OrderBy(n => n.X).ToList();
                    if (sorted.Count < 3) break;
                    double totalWidth = sorted.Sum(n => n.Width);
                    double span = sorted.Last().X + sorted.Last().Width - sorted.First().X;
                    double gap = (span - totalWidth) / (sorted.Count - 1);
                    double cur = sorted.First().X;
                    foreach (var n in sorted) { n.X = cur; cur += n.Width + gap; }
                    break;
                }
            case "DistV": // 纵向等间距
                {
                    var sorted = SelectedNodes.OrderBy(n => n.Y).ToList();
                    if (sorted.Count < 3) break;
                    double totalHeight = sorted.Sum(n => n.Height);
                    double span = sorted.Last().Y + sorted.Last().Height - sorted.First().Y;
                    double gap = (span - totalHeight) / (sorted.Count - 1);
                    double cur = sorted.First().Y;
                    foreach (var n in sorted) { n.Y = cur; cur += n.Height + gap; }
                    break;
                }
        }

        RefreshConnectionPoints();
    }

    private void OnSelectFlowGraph111(FlowModel flowGraph)
    {
        if (flowGraph == null) return;

        Graph.Nodes.Clear();
        Graph.Connections.Clear();

        Graph.Id = flowGraph.Id;
        Graph.Name = flowGraph.Name;

        foreach (var n in flowGraph.Nodes) Graph.Nodes.Add(n);
        foreach (var c in flowGraph.Connections) Graph.Connections.Add(c);

        RefreshConnectionPoints();

        CanvasScale = 1.0;
        // ── 原 ──  CanvasOffsetX = -9500; CanvasOffsetY = -9800;
        // ── 改 ── 由 View 的 FocusOnNodes 负责定位，不在 ViewModel 写死
        RequestFocusOnNodes?.Invoke();
    }

    private void OnSelectFlowGraph(FlowModel flowGraph)
    {
        if (flowGraph == null) return;

        // 1. 同步身份标识
        Graph.Id = flowGraph.Id;
        Graph.Name = flowGraph.Name;
        Graph.FilePath = flowGraph.FilePath; // 👈 必须同步路径
        Graph.Description = flowGraph.Description;
        Graph.Type = flowGraph.Type;
        Graph.CreateBy = flowGraph.CreateBy;
        Graph.Origin = flowGraph.Origin;
        Graph.ImportOrCreatedDate = flowGraph.ImportOrCreatedDate;
        Graph.LastModifiedDate = flowGraph.LastModifiedDate;
        Graph.Status = flowGraph.Status;
        Graph.Variables = flowGraph.Variables != null
            ? new Dictionary<string, object>(flowGraph.Variables)
            : new Dictionary<string, object>();

        // 确保 UI 线程更新数据
        Application.Current.Dispatcher.Invoke(() =>
        {
            Graph.Nodes.Clear();
            Graph.Connections.Clear();

            // 确保 flowGraph.Nodes 真的有数据（检查反序列化）
            foreach (var n in flowGraph.Nodes)
            {
                EnsureNodePorts(n);
                Graph.Nodes.Add(n);
            }
            foreach (var c in flowGraph.Connections) Graph.Connections.Add(c);

            RefreshConnectionPoints();

            // 延迟一点点执行，等待 WPF 完成 ItemsControl 的元素生成
            Task.Delay(100).ContinueWith(_ =>
            {
                Application.Current.Dispatcher.Invoke(() => RequestFocusOnNodes?.Invoke());
            });
        });

        SelectedNode = null;
        ShowConfigPanel = false;
        RunLog = "";
        SuccessCount = 0;
        FailCount = 0;
        RefreshTriggers();
    }

    /// <summary>加载旧流程时补齐端口/输入端口归属，避免无法连线或分支路由失效。</summary>
    private void EnsureNodePorts(FlowNode node)
    {
        if (node.InputPort == null)
            node.InputPort = new NodePort { OwnerNodeId = node.Id };
        else if (string.IsNullOrEmpty(node.InputPort.OwnerNodeId))
            node.InputPort.OwnerNodeId = node.Id;

        if (node.Type == NodeType.End) return;

        if (node.OutputPorts.Count == 0)
        {
            InitOutputPorts(node);
            return;
        }

        if (node.Type == NodeType.Loop
            && !node.OutputPorts.Any(p => p.Id.EndsWith("_loop", StringComparison.OrdinalIgnoreCase)))
        {
            node.OutputPorts.Insert(0, new NodePort
            {
                Id = $"{node.Id}_loop",
                Label = "循环体",
                PortType = ConnectorType.Output,
                OwnerNodeId = node.Id
            });
        }
    }

    // ─────────────────── 协议节点表单（控件与参数全部由 ProtocolKit 描述子生成）───────────────────

    /// <summary>协议下拉：注册表里有几个 provider 就有几个选项。</summary>
    public IReadOnlyList<ProtocolDescriptor> ProtocolChoices { get; } =
        ProtocolRegistry.Providers.Select(p => p.Descriptor).ToList();

    public ObservableCollection<ProtocolOperation> ProtocolOperationChoices { get; } = new();

    /// <summary>参数区：当前协议的连接参数 + 当前操作的参数。</summary>
    public ObservableCollection<ProtocolField> ProtocolFieldViews { get; } = new();

    private ProtocolDescriptor? _protocolChoice;
    public ProtocolDescriptor? ProtocolChoice
    {
        get => _protocolChoice;
        set
        {
            if (!SetProperty(ref _protocolChoice, value)) return;
            var node = SelectedNode;
            if (node?.Type != NodeType.Protocol || value == null) return;
            node.Config.ProtocolKey = value.Key;
            // 换协议要丢掉上一个协议独有的键，否则 wordSwap / valueType 会混进别的协议调用里
            ProtocolFields.PruneTo(node.Config.ProtocolParams, value);
            ProtocolOperationChoice = value.FindOperation(node.Config.ProtocolOperation)
                                      ?? value.Operations.FirstOrDefault();
        }
    }

    private ProtocolOperation? _protocolOperationChoice;
    public ProtocolOperation? ProtocolOperationChoice
    {
        get => _protocolOperationChoice;
        set
        {
            if (!SetProperty(ref _protocolOperationChoice, value)) return;
            var node = SelectedNode;
            if (node?.Type == NodeType.Protocol && value != null) node.Config.ProtocolOperation = value.Key;
            RebuildProtocolFieldViews();
        }
    }

    private void RebuildProtocolFieldViews()
    {
        ProtocolFieldViews.Clear();
        var node = SelectedNode;
        if (node?.Type != NodeType.Protocol) return;
        foreach (var f in ProtocolFields.Build(_protocolChoice, _protocolOperationChoice?.Key, node.Config.ProtocolParams))
            ProtocolFieldViews.Add(f);
    }

    /// <summary>选中某个协议节点（或画布重载）后，把下拉与参数表拉成节点里存的值。</summary>
    private void SyncProtocolFormFromNode()
    {
        var node = SelectedNode;
        if (node?.Type != NodeType.Protocol)
        {
            _protocolChoice = null; _protocolOperationChoice = null;
            ProtocolOperationChoices.Clear();
            ProtocolFieldViews.Clear();
            RaisePropertyChanged(nameof(ProtocolChoice));
            RaisePropertyChanged(nameof(ProtocolOperationChoice));
            return;
        }

        var d = ProtocolRegistry.Find(node.Config.ProtocolKey)?.Descriptor ?? ProtocolChoices.FirstOrDefault();
        var op = d?.FindOperation(node.Config.ProtocolOperation) ?? d?.Operations.FirstOrDefault();
        if (op != null) node.Config.ProtocolOperation = op.Key;

        _protocolChoice = d;
        _protocolOperationChoice = op;
        RaisePropertyChanged(nameof(ProtocolChoice));
        RaisePropertyChanged(nameof(ProtocolOperationChoice));

        ProtocolOperationChoices.Clear();
        if (d != null) foreach (var o in d.Operations) ProtocolOperationChoices.Add(o);

        ProtocolFields.PruneTo(node.Config.ProtocolParams, d);
        RebuildProtocolFieldViews();
    }

    private void InitTemplates()
    {
        var templates = new List<NodeTemplate>
    {
        // ── 流程控制 ──
        new() { Name="触发器",    Type=NodeType.Trigger,      Icon="⚡", Color="#22C55E", Category="控制" },
        new() { Name="开始",      Type=NodeType.Start,        Icon="▶",  Color="#22C55E", Category="控制" },
        new() { Name="结束",      Type=NodeType.End,          Icon="⏹",  Color="#EF4444", Category="控制" },
        new() { Name="条件分支",  Type=NodeType.Condition,    Icon="◈",  Color="#F59E0B", Category="控制" },
        new() { Name="Switch",    Type=NodeType.Switch,       Icon="⇄",  Color="#F97316", Category="控制" },
        new() { Name="循环",      Type=NodeType.Loop,         Icon="🔁", Color="#8B5CF6", Category="控制" },
        new() { Name="并行",      Type=NodeType.Parallel,     Icon="⊞",  Color="#06B6D4", Category="控制" },
        new() { Name="子流程",    Type=NodeType.SubFlow,      Icon="⧉",  Color="#6366F1", Category="控制" },

        // ── 接口测试 ──
        new() { Name="HTTP 请求", Type=NodeType.HttpRequest,  Icon="🌐", Color="#3B82F6", Category="接口" },
        new() { Name="登录",      Type=NodeType.Login,        Icon="🔑", Color="#8B5CF6", Category="接口" },
        new() { Name="MQTT",      Type=NodeType.Mqtt,         Icon="📡", Color="#14B8A6", Category="接口" },
        new() { Name="WebSocket", Type=NodeType.WebSocket,    Icon="🔌", Color="#0EA5E9", Category="接口" },
        new() { Name="Kafka",     Type=NodeType.Kafka,        Icon="🅺", Color="#E11D48", Category="接口" },
        new() { Name="TCP/UDP",   Type=NodeType.TcpUdp,       Icon="🌐", Color="#0EA5E9", Category="接口" },

        // ── UI 自动化 ──
        new() { Name="打开浏览器", Type=NodeType.BrowserOpen,  Icon="🌍", Color="#0EA5E9", Category="UI自动化" },
        new() { Name="页面跳转",   Type=NodeType.Navigate,     Icon="➡",  Color="#0EA5E9", Category="UI自动化" },
        new() { Name="查找元素",   Type=NodeType.FindElement,  Icon="🔍", Color="#6366F1", Category="UI自动化" },
        new() { Name="点击元素",   Type=NodeType.Click,        Icon="🖱", Color="#6366F1", Category="UI自动化" },
        new() { Name="输入文本",   Type=NodeType.Input,        Icon="⌨",  Color="#6366F1", Category="UI自动化" },
        new() { Name="表单",       Type=NodeType.Form,         Icon="📋", Color="#8B5CF6", Category="UI自动化" },
        new() { Name="下拉选择",   Type=NodeType.Select,       Icon="▾",  Color="#6366F1", Category="UI自动化" },
        new() { Name="上传文件",   Type=NodeType.UploadFile,   Icon="📎", Color="#6366F1", Category="UI自动化" },
        new() { Name="等待元素",   Type=NodeType.WaitElement,  Icon="⏳", Color="#F59E0B", Category="UI自动化" },
        new() { Name="滚动页面",   Type=NodeType.Scroll,       Icon="⇵",  Color="#6B7280", Category="UI自动化" },
        new() { Name="获取文本",   Type=NodeType.GetText,      Icon="📄", Color="#10B981", Category="UI自动化" },
        new() { Name="获取属性",   Type=NodeType.GetAttribute, Icon="🏷", Color="#10B981", Category="UI自动化" },
        new() { Name="截图",       Type=NodeType.Screenshot,   Icon="📸", Color="#EC4899", Category="UI自动化" },
        new() { Name="关闭浏览器", Type=NodeType.CloseBrowser, Icon="✖",  Color="#EF4444", Category="UI自动化" },

        // ── 数据处理 ──
        new() { Name="变量赋值",   Type=NodeType.SetVariable,  Icon="𝑥",  Color="#0EA5E9", Category="数据" },
        new() { Name="数据提取",   Type=NodeType.Extractor,    Icon="⛏",  Color="#14B8A6", Category="数据" },
        new() { Name="数据库",     Type=NodeType.Database,     Icon="🗄", Color="#06B6D4", Category="数据" },
        new() { Name="文件/数据",  Type=NodeType.FileData,     Icon="📁", Color="#F59E0B", Category="数据" },
        new() { Name="JSON 格式化",Type=NodeType.JsonProcess,  Icon="{ }",Color="#F59E0B", Category="数据" },

        // ── 工具 ──
        new() { Name="延时",       Type=NodeType.Delay,        Icon="⏱",  Color="#6B7280", Category="工具" },
        new() { Name="日志",       Type=NodeType.Log,          Icon="📝", Color="#6B7280", Category="工具" },
        new() { Name="脚本",       Type=NodeType.Script,       Icon="{ }",Color="#94A3B8", Category="工具" },
        new() { Name="进程/Shell", Type=NodeType.Process,      Icon="⌘",  Color="#94A3B8", Category="工具" },
        new() { Name="断言",       Type=NodeType.Assertion,    Icon="✓",  Color="#10B981", Category="工具" },

        // ── AI ──
        new() { Name="AI 分析",    Type=NodeType.AiStep,       Icon="🤖", Color="#EC4899", Category="AI" },
    };

        // 工业协议：一个描述子一条，图标/配色/名称全部取自 ProtocolKit。
        // 以后新增协议只要写 provider 并在注册表里 Register，本文件不用改。
        foreach (var d in ProtocolRegistry.Providers.Select(p => p.Descriptor))
            templates.Add(new()
            {
                Name = d.DisplayName,
                Type = NodeType.Protocol,
                Icon = d.Icon,
                Color = d.Color,
                Category = "接口",
                Description = d.Summary,
                ProtocolKey = d.Key,
            });

        foreach (var t in templates) NodeTemplates.Add(t);
    }


    /// <summary>根据节点类型初始化输出端口，只调用一次</summary>
    private void InitOutputPorts(FlowNode node)
    {
        // 已经有端口了就不再加（保护）
        if (node.OutputPorts.Count > 0) return;

        switch (node.Type)
        {
            case NodeType.Condition:
                node.OutputPorts.Add(new NodePort
                {
                    Id = $"{node.Id}_true",
                    Label = "true",
                    PortType = ConnectorType.TrueOutput,
                    OwnerNodeId = node.Id
                });
                node.OutputPorts.Add(new NodePort
                {
                    Id = $"{node.Id}_false",
                    Label = "false",
                    PortType = ConnectorType.FalseOutput,
                    OwnerNodeId = node.Id
                });
                break;

            case NodeType.Switch:
                foreach (var c in node.Config.SwitchCases)
                    node.OutputPorts.Add(new NodePort
                    {
                        Id = $"{node.Id}_{c.Value}",
                        Label = c.Label,
                        PortType = ConnectorType.Output,
                        OwnerNodeId = node.Id
                    });
                node.OutputPorts.Add(new NodePort
                {
                    Id = $"{node.Id}_default",
                    Label = "default",
                    PortType = ConnectorType.Output,
                    OwnerNodeId = node.Id
                });
                break;

            case NodeType.Loop:
                // 循环体与退出分支必须是两个端口，否则 UI 画的循环永远退不出去
                node.OutputPorts.Add(new NodePort
                {
                    Id = $"{node.Id}_loop",
                    Label = "循环体",
                    PortType = ConnectorType.Output,
                    OwnerNodeId = node.Id
                });
                node.OutputPorts.Add(new NodePort
                {
                    Id = $"{node.Id}_out",
                    Label = "退出循环",
                    PortType = ConnectorType.Output,
                    OwnerNodeId = node.Id
                });
                break;

            case NodeType.Parallel:
                node.OutputPorts.Add(new NodePort
                {
                    Id = $"{node.Id}_p1",
                    Label = "分支1",
                    PortType = ConnectorType.ParallelOutput,
                    OwnerNodeId = node.Id
                });
                node.OutputPorts.Add(new NodePort
                {
                    Id = $"{node.Id}_p2",
                    Label = "分支2",
                    PortType = ConnectorType.ParallelOutput,
                    OwnerNodeId = node.Id
                });
                break;

            case NodeType.End:
                // End 节点没有输出端口
                break;

            default:
                node.OutputPorts.Add(new NodePort
                {
                    Id = $"{node.Id}_out",
                    Label = "→",
                    PortType = ConnectorType.Output,
                    OwnerNodeId = node.Id
                });
                break;
        }
    }



    private void ConfigureNodeDefaults(FlowNode node, NodeTemplate? template = null)
    {
        switch (node.Type)
        {
            case NodeType.Trigger:
                node.Title = "触发器";
                node.Config.TriggerMode = "Manual";
                break;
            case NodeType.Start:
                node.Title = "开始";
                break;
            case NodeType.End:
                node.Title = "结束";
                break;
            case NodeType.HttpRequest:
                node.Title = "HTTP 请求";
                node.Config.HttpMethod = "GET";
                node.Config.HttpUrl = "https://api.example.com/endpoint";
                node.Config.OutputVariable = "response";
                break;
            case NodeType.Login:
                node.Title = "登录";
                node.Config.LoginUrl = "https://api.example.com/login";
                node.Config.Username = "admin";
                node.Config.Password = "";   // ★ 2026-11-18:默认口令已清（空=待填）
                node.Config.TokenPath = "$.data.token";
                break;
            case NodeType.Assertion:
                node.Title = "断言";
                node.Config.AssertPath = "__last_status_code__";
                node.Config.AssertOperator = "equals";
                node.Config.AssertExpected = "200";
                break;
            case NodeType.Condition:
                node.Title = "条件判断";
                node.Config.ConditionExpression = "${__last_status_code__} == 200";
                break;
            case NodeType.Switch:
                node.Title = "Switch 分支";
                node.Config.SwitchExpression = "${status}";
                break;
            case NodeType.Loop:
                node.Title = "循环";
                node.Config.LoopCount = 3;
                node.Config.LoopMode = "Count";
                node.Config.OutputVariable = "i";
                break;
            case NodeType.Parallel:
                node.Title = "并行执行";
                break;
            case NodeType.Database:
                node.Title = "数据库查询";
                node.Config.DbType = "PostgreSQL";
                node.Config.DbConnectionString = "Host=127.0.0.1;Port=5432;Database=mydb;Username=postgres;Password=123456;";
                node.Config.SqlQuery = "SELECT * FROM users WHERE id = ${user_id}";
                node.Config.OutputVariable = "db_result";
                break;
            case NodeType.SetVariable:
                node.Title = "变量赋值";
                node.Config.VariableName = "my_var";
                node.Config.VariableValue = "value";
                break;
            case NodeType.Extractor:
                node.Title = "数据提取";
                node.Config.ExtractorType = "JsonPath";
                node.Config.ExtractorPattern = "$.data.id";
                node.Config.ExtractorSource = "__last_response__";
                node.Config.OutputVariable = "extracted_value";
                break;
            case NodeType.JsonProcess:
                node.Title = "JSON 格式化";
                node.Config.OutputVariable = "formatted_json";
                break;
            case NodeType.BrowserOpen:
                node.Title = "打开浏览器";
                node.Config.BrowserType = "Chrome";
                node.Config.NavigateUrl = "https://www.example.com";
                break;
            case NodeType.Navigate:
                node.Title = "页面跳转";
                node.Config.NavigateUrl = "https://www.example.com";
                break;
            case NodeType.FindElement:
                node.Title = "查找元素";
                node.Config.SelectorType = "CSS";
                node.Config.Selector = "#login-btn";
                node.Config.OutputVariable = "element";
                break;
            case NodeType.Click:
                node.Title = "点击元素";
                node.Config.SelectorType = "CSS";
                node.Config.Selector = "#submit-btn";
                break;
            case NodeType.Input:
                node.Title = "输入文本";
                node.Config.SelectorType = "CSS";
                node.Config.Selector = "input[name='username']";
                node.Config.InputValue = "admin";
                break;
            case NodeType.Form:
                node.Title = "填写表单";
                node.Config.Form.Add(new FormData { Username = "admin", Password = "", Email = "admin@example.com" }   /* ★ 2026-11-18:默认口令已清 */);
                break;
            case NodeType.Select:
                node.Title = "下拉选择";
                node.Config.SelectorType = "CSS";
                node.Config.Selector = "select#country";
                node.Config.SelectValue = "China";
                break;
            case NodeType.UploadFile:
                node.Title = "上传文件";
                node.Config.SelectorType = "CSS";
                node.Config.Selector = "input[type='file']";
                node.Config.UploadFilePath = "C:\\test\\file.pdf";
                break;
            case NodeType.WaitElement:
                node.Title = "等待元素";
                node.Config.SelectorType = "CSS";
                node.Config.Selector = "#result";
                node.Config.WaitTimeout = 10000;
                break;
            case NodeType.Scroll:
                node.Title = "滚动页面";
                node.Config.ScrollDirection = "Down";
                node.Config.ScrollAmount = 500;
                break;
            case NodeType.GetText:
                node.Title = "获取文本";
                node.Config.SelectorType = "CSS";
                node.Config.Selector = "#result-text";
                node.Config.OutputVariable = "element_text";
                break;
            case NodeType.GetAttribute:
                node.Title = "获取属性";
                node.Config.SelectorType = "CSS";
                node.Config.Selector = "#link";
                node.Config.AttributeName = "href";
                node.Config.OutputVariable = "attr_value";
                break;
            case NodeType.Screenshot:
                node.Title = "截图";
                node.Config.ScreenshotPath = "screenshots/step_{timestamp}.png";
                break;
            case NodeType.CloseBrowser:
                node.Title = "关闭浏览器";
                break;
            case NodeType.Delay:
                node.Title = "延时等待";
                node.Config.DelayMs = 1000;
                break;
            case NodeType.Log:
                node.Title = "日志输出";
                node.Config.LogMessage = "执行到此步骤，响应: ${__last_response__}";
                node.Config.LogLevel = "Info";
                break;
            case NodeType.Script:
                node.Title = "脚本执行";
                node.Config.ScriptCode = "// JavaScript\nconsole.log('hello');";
                node.Config.OutputVariable = "script_result";
                break;
            case NodeType.AiStep:
                node.Title = "AI 分析";
                node.Config.AiPrompt = "分析以下响应数据：${__last_response__}";
                node.Config.AiExpectedOutput = "分析报告";
                node.Config.OutputVariable = "ai_result";
                break;
            case NodeType.SubFlow:
                node.Title = "子流程";
                break;
            case NodeType.Mqtt:
                node.Title = "MQTT";
                node.Config.MqttOperation = "Connect";
                node.Config.MqttConnectionName = "mqtt1";
                node.Config.MqttServer = "mqtt://127.0.0.1:1883";
                node.Config.MqttTopic = "test/topic";
                node.Config.MqttPayload = "{\"hello\":\"world\"}";
                node.Config.MqttQos = 0;
                node.Config.MqttTimeoutMs = 10000;
                node.Config.OutputVariable = "mqtt_message";
                break;
            case NodeType.WebSocket:
                node.Title = "WebSocket";
                node.Config.WsOperation = "Connect";
                node.Config.WsConnectionName = "ws1";
                node.Config.WsUrl = "wss://echo.websocket.events";
                node.Config.WsSendMessage = "hello";
                node.Config.WsTimeoutMs = 10000;
                node.Config.OutputVariable = "ws_message";
                break;
            case NodeType.FileData:
                node.Title = "文件/数据驱动";
                node.Config.FileOperation = "Read";
                node.Config.FilePath = "data/users.csv";
                node.Config.FileFormat = "Auto";
                node.Config.FileCsvDelimiter = ",";
                node.Config.FileHasHeader = true;
                node.Config.OutputVariable = "file_rows";
                break;
            case NodeType.Process:
                node.Title = "进程/Shell";
                node.Config.ProcessCommand = "echo hello";
                node.Config.ProcessUseShell = true;
                node.Config.ProcessTimeoutMs = 60000;
                node.Config.ProcessFailOnNonZero = true;
                node.Config.OutputVariable = "process_output";
                break;
            case NodeType.TcpUdp:
                node.Title = "TCP/UDP";
                node.Config.SocketProtocol = "TCP";
                node.Config.SocketOperation = "Connect";
                node.Config.SocketConnectionName = "tcp1";
                node.Config.SocketHost = "127.0.0.1";
                node.Config.SocketPort = 9000;
                node.Config.SocketData = "hello";
                node.Config.SocketEncoding = "UTF8";
                node.Config.SocketTerminator = "\\n";
                node.Config.SocketTimeoutMs = 10000;
                node.Config.OutputVariable = "socket_message";
                break;
            case NodeType.Kafka:
                node.Title = "Kafka";
                node.Config.KafkaOperation = "Produce";
                node.Config.KafkaConnectionName = "kafka1";
                node.Config.KafkaBootstrapServers = "127.0.0.1:9092";
                node.Config.KafkaTopic = "test-topic";
                node.Config.KafkaGroupId = "flow-test";
                node.Config.KafkaMessage = "{\"hello\":\"world\"}";
                node.Config.KafkaTimeoutMs = 10000;
                node.Config.OutputVariable = "kafka_message";
                break;
            case NodeType.Protocol:
                {
                    // 名称/图标/默认操作/默认连接名都取自描述子：新增协议不用回到这里加 case
                    var d = ProtocolRegistry.Find(template?.ProtocolKey ?? "")?.Descriptor
                            ?? ProtocolRegistry.Providers.FirstOrDefault()?.Descriptor;
                    if (d == null) break;
                    node.Config.ProtocolKey = d.Key;
                    node.Title = d.DisplayName;
                    node.Config.ProtocolOperation = d.Operations.FirstOrDefault()?.Key ?? "";
                    node.Config.ProtocolConnectionName = d.DefaultConnectionName;
                    node.Config.ProtocolTimeoutMs = 5000;
                    node.Config.OutputVariable = "protocol_value";
                    break;
                }
        }
    }

    // 快速添加节点并返回该节点对象
    public FlowNode QuickAddNodeAt(NodeTemplate template, double x, double y)
    {
        var node = new FlowNode
        {
            Id = Guid.NewGuid().ToString(),
            Type = template.Type,
            Title = template.Name,
            X = x,
            Y = y,
            Width = 180, // 设置初始宽高，防止连线断开
            //Height = 56
        };

        // ✅ 先配置默认值（不含端口）
        ConfigureNodeDefaults(node, template);

        // ✅ 再统一初始化端口（只在这里加一次）
        InitOutputPorts(node);

        node.InputPort.OwnerNodeId = node.Id;

        // 执行特定节点的默认配置
        ConfigureNodeDefaults(node, template);

        Graph.Nodes.Add(node);
        SelectedNode = node;

        return node;
    }


    // 供工具箱点击使用 (默认位置)
    private void OnAddNode(NodeTemplate? template)
    {
        if (template == null) return;
        // 默认在画布中心或偏移位置添加
        AddNodeAt(template, 10100, 10050);
    }

    // 核心添加逻辑：供拖拽和点击通用
    public FlowNode AddNodeAt(NodeTemplate template, double x, double y)
    {
        var node = new FlowNode
        {
            Id = Guid.NewGuid().ToString(),
            Type = template.Type,
            Title = template.Name,
            X = x,
            Y = y,
            Width = 180,  // 对应模型重构后的值
            //Height = 80   // 对应模型重构后的值
        };

        // 1. 初始化特定类型的配置 (URL, 方法等)
        ConfigureNodeDefaults(node, template);

        InitOutputPorts(node);


        node.InputPort.OwnerNodeId = node.Id;

        // 3. 加入集合并选中
        Graph.Nodes.Add(node);
        SelectedNode = node;
        ShowConfigPanel = true;

        return node;
    }

    // 删除节点
    private void OnDeleteNode(FlowNode? node)
    {
        if (node == null) return;

        // 删除相关连线
        var toRemove = Graph.Connections
            .Where(c => c.SourceNodeId == node.Id || c.TargetNodeId == node.Id)
            .ToList();
        foreach (var c in toRemove) Graph.Connections.Remove(c);

        Graph.Nodes.Remove(node);

        if (SelectedNode == node)
        {
            SelectedNode = null;
            ShowConfigPanel = false;
        }
    }

    private void ExecuteDelete()
    {
        // 构建待删集合
        var toDelete = SelectedNodes.Count > 0
            ? SelectedNodes.ToList()
            : SelectedNode != null
                ? new List<FlowNode> { SelectedNode }
                : null;

        if (toDelete == null || toDelete.Count == 0) return;

        var deletedIds = toDelete.Select(n => n.Id).ToHashSet();

        // ① 删除所有涉及这些节点的连线
        var deadConns = Graph.Connections
            .Where(c => deletedIds.Contains(c.SourceNodeId)
                     || deletedIds.Contains(c.TargetNodeId))
            .ToList();                              // ToList 避免边迭代边删除
        foreach (var conn in deadConns)
            Graph.Connections.Remove(conn);

        // ② 删除节点
        foreach (var node in toDelete)
            Graph.Nodes.Remove(node);

        // ③ 清空选中状态（同时把 IsSelected 全部置 false）
        ClearAllSelection();
        RefreshConnectionPoints();
    }

    // 新增：手动建立两点之间的连线
    public void ManualConnect(string sourceNodeId, string sourcePortId, string targetNodeId)
    {
        if (string.IsNullOrEmpty(sourceNodeId) || string.IsNullOrEmpty(targetNodeId)) return;

        // 检查是否已存在
        bool exists = Graph.Connections.Any(c =>
            c.SourceNodeId == sourceNodeId &&
            c.TargetNodeId == targetNodeId &&
            c.SourcePortId == sourcePortId);

        if (!exists)
        {
            var conn = new FlowConnection
            {
                SourceNodeId = sourceNodeId,
                SourcePortId = sourcePortId,
                TargetNodeId = targetNodeId
            };
            Graph.Connections.Add(conn);
            RefreshConnectionPoints();
        }
    }

    // 开始连线
    public void BeginConnection(string nodeId, string portId, Point startPoint)
    {
        IsConnecting = true;
        ConnectingFromNode = nodeId;
        ConnectingFromPort = portId;
        ConnectingStart = startPoint;
        ConnectingEnd = startPoint;
    }

    public void UpdateConnectionDrag(Point point)
    {
        ConnectingEnd = point;
    }

    public void DeleteSelectedConnections()
    {
        var toDelete = Graph.Connections.Where(c => c.IsSelected).ToList();
        foreach (var c in toDelete)
            Graph.Connections.Remove(c);

    }

    public void DeleteConnection(FlowConnection conn)
    {
        Graph.Connections.Remove(conn);
    }


    public bool FinishConnection(string targetNodeId)
    {
        if (!IsConnecting) return false;
        IsConnecting = false;

        if (string.IsNullOrEmpty(targetNodeId) || targetNodeId == ConnectingFromNode)
            return false;

        bool exists = Graph.Connections.Any(c =>
            c.SourceNodeId == ConnectingFromNode &&
            c.TargetNodeId == targetNodeId &&
            c.SourcePortId == ConnectingFromPort);

        if (exists) return false;

        var srcNode = Graph.Nodes.FirstOrDefault(n => n.Id == ConnectingFromNode);
        var srcPort = srcNode?.OutputPorts.FirstOrDefault(p => p.Id == ConnectingFromPort);

        var conn = new FlowConnection
        {
            SourceNodeId = ConnectingFromNode,
            SourcePortId = ConnectingFromPort,
            TargetNodeId = targetNodeId,
            Color = srcPort?.PortType switch
            {
                ConnectorType.TrueOutput => "#34D399",  // 绿
                ConnectorType.FalseOutput => "#F87171",  // 红
                ConnectorType.ParallelOutput => "#FB923C",  // 橙
                ConnectorType.Output => "#4FC3F7",  // 蓝
                _ => "#4FC3F7"
            }
        };

        Graph.Connections.Add(conn);
        RefreshConnectionPoints();

        return true;
    }


    public void CancelConnection()
    {
        IsConnecting = false;
    }

    public void RefreshConnectionPoints()
    {
        const double portHeight = 26.0;

        foreach (var conn in Graph.Connections)
        {
            var src = Graph.Nodes.FirstOrDefault(n => n.Id == conn.SourceNodeId);
            var tgt = Graph.Nodes.FirstOrDefault(n => n.Id == conn.TargetNodeId);
            if (src == null || tgt == null) continue;

            double startX = src.X + src.Width;

            // ✅ 使用实际渲染高度
            double srcH = src.ActualRenderHeight;
            double nodeCenterY = src.Y + srcH / 2.0;
            double startY;

            if (src.OutputPorts.Count > 1)
            {
                int idx = src.OutputPorts.ToList().FindIndex(p => p.Id == conn.SourcePortId);
                idx = idx < 0 ? 0 : idx;
                double offset = (idx - (src.OutputPorts.Count - 1) / 2.0) * portHeight;
                startY = nodeCenterY + offset;
            }
            else
            {
                startY = nodeCenterY;
            }

            conn.StartPoint = new CorePoint(startX, startY);

            // ✅ 终点也用实际渲染高度
            double tgtH = tgt.ActualRenderHeight;
            conn.EndPoint = new CorePoint(tgt.X, tgt.Y + tgtH / 2.0);
        }
    }


    public void DeleteSelectedNodes()
    {
        // 1. 复制一份列表，防止循环中修改集合
        var toDelete = SelectedNodes.ToList();

        foreach (var node in toDelete)
        {
            // 2. 删除连线
            var relatedConns = Graph.Connections
                .Where(c => c.SourceNodeId == node.Id || c.TargetNodeId == node.Id)
                .ToList();
            foreach (var c in relatedConns) Graph.Connections.Remove(c);

            // 3. 删除节点
            Graph.Nodes.Remove(node);
        }

        // 4. 重要：清空选中状态列表
        SelectedNodes.Clear();
        SelectedNode = null;
        ShowConfigPanel = false;
    }

    // 执行流程
    private async Task OnRun()
    {
        // 执行前清理 UI 表现
        foreach (var node in Graph.Nodes) node.Status = NodeStatus.Idle;
        foreach (var conn in Graph.Connections) conn.IsActive = false;

        IsRunning = true;
        SuccessCount = 0;
        FailCount = 0;
        ShowLogPanel = true;
        _cts = new CancellationTokenSource();

        _ea.GetEvent<OpenLogPanelEvent>().Publish();


        // 重置所有连线状态
        foreach (var c in Graph.Connections) c.IsActive = false;

        var progress = new Progress<NodeExecutionEvent>(evt =>
        {
            var node = Graph.Nodes.FirstOrDefault(n => n.Id == evt.NodeId);
            if (node != null) node.Status = evt.Status;

            if (!string.IsNullOrEmpty(evt.ActiveConnectionId))
            {
                var conn = Graph.Connections.FirstOrDefault(
                    c => c.Id == evt.ActiveConnectionId);
                if (conn != null) conn.IsActive = true;
            }

            if (!string.IsNullOrEmpty(evt.Message))
                LogService.Instance.AddLog("FlowView", @$"{evt.Message}", "alert");
        });

        try
        {
            await _engine.ExecuteAsync(Graph, progress, _cts.Token);
        }
        catch (OperationCanceledException)
        {
            LogService.Instance.AddLog("FlowView", @$"执行已停止", "warning");

        }
        catch (Exception ex)
        {
            LogService.Instance.AddLog("FlowView", @$"执行异常:{ex.Message}", "error");

        }
        finally
        {
            // 统计以节点最终状态为准：进度事件可能重复上报同一节点
            SuccessCount = Graph.Nodes.Count(n => n.Status == NodeStatus.Success);
            FailCount = Graph.Nodes.Count(n => n.Status == NodeStatus.Failed);
            if (FailCount > 0)
                Graph.Status = TestFlowStatus.Failed;
            else if (Graph.Status != TestFlowStatus.Failed)
                Graph.Status = TestFlowStatus.Passed;

            LogService.Instance.AddLog("FlowView",
                FailCount > 0
                    ? $"流程执行结束：通过 {SuccessCount} 个节点，失败 {FailCount} 个节点"
                    : $"流程执行结束：全部 {SuccessCount} 个节点通过",
                FailCount > 0 ? "error" : "success");

            _cts?.Dispose();
            _cts = null;
            IsRunning = false;
        }
    }

    // AI 生成流程
    private async Task OnGenerateFlow()
    {
        if (string.IsNullOrWhiteSpace(AiInput)) return;
        IsGenerating = true;

        try
        {
            // 上下文与 GenerateService.BuildFullContext 保持一致：
            // PRD/DS 取已提取内容，缺省时回退到文档正文或磁盘文本文件
            var prdContent = GetDocumentContent(
                _appContext.CurrentPRDocumentContent,
                _appContext.CurrentSelectedPRDocument?.Content,
                _appContext.CurrentSelectedPRDocument?.FilePath);
            var dsContent = GetDocumentContent(
                _appContext.CurrentDSDocumentContent,
                _appContext.CurrentSelectedDSDocument?.Content,
                _appContext.CurrentSelectedDSDocument?.FilePath);
            var gherkinContent = _appContext.CurrentGherkinContent;

            var sb = new System.Text.StringBuilder();
            if (!string.IsNullOrWhiteSpace(prdContent))
            {
                sb.AppendLine("【需求文档】");
                sb.AppendLine(prdContent);
                sb.AppendLine();
            }
            if (!string.IsNullOrWhiteSpace(dsContent))
            {
                sb.AppendLine("【设计文档】");
                sb.AppendLine(dsContent);
                sb.AppendLine();
            }
            if (!string.IsNullOrWhiteSpace(gherkinContent))
            {
                sb.AppendLine("【Gherkin 测试场景】");
                sb.AppendLine(gherkinContent);
                sb.AppendLine();
            }
            sb.AppendLine("【测试重点/补充说明】");
            sb.AppendLine(AiInput);
            var fullContext = sb.ToString();

            FlowModel generated;
            if (AiMode == "gherkin")
                generated = await _generator.GenerateFromGherkinAsync(fullContext, CancellationToken.None);
            else
                generated = await _generator.GenerateFromDescriptionAsync(fullContext, CancellationToken.None);

            if (generated.Nodes.Count == 0)
            {
                LogService.Instance.AddLog("FlowView", "AI 未返回有效节点，已保留当前流程", "warning");
                return;
            }

            // 补全元数据（GenerateTestFlow 里做的事，这里也要做）
            var product = _appContext.CurrentProductModel;
            var version = _appContext.CurrentVersionModel;
            if (product == null || version == null)
                throw new InvalidOperationException("未选择产品或版本，无法保存 AI 生成的流程");

            var path = _storageService.GetFolder(
                product.ProductName, version.VersionNumber, FolderCategory.FlowGraph);

            generated.Id = Guid.NewGuid().ToString("N");
            generated.Name = string.IsNullOrWhiteSpace(generated.Name)
                ? $"{product.ProductName}_{version.VersionNumber}_{DateTime.Now:yyMMdd_HHmm}"
                : generated.Name;
            generated.Description ??= "";
            generated.FilePath = Path.Combine(path, $"{generated.Id}.json");
            generated.CreateBy = "AI";
            generated.Origin = TestFlowGraph.Generate;
            generated.ImportOrCreatedDate = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss");
            generated.LastModifiedDate = DateTime.Now;
            generated.Status = TestFlowStatus.NotRun;

            // 保存当前流程（不丢失）；未保存过的示例图也会在此获得正式身份
            if (Graph.Nodes.Count > 0 && !PersistCurrentGraph())
                return;

            // 切换到新流程
            Graph.Id = generated.Id;
            Graph.Name = generated.Name;
            Graph.Description = generated.Description;
            Graph.Type = generated.Type;
            Graph.CreateBy = generated.CreateBy;
            Graph.FilePath = generated.FilePath;
            Graph.Origin = generated.Origin;
            Graph.ImportOrCreatedDate = generated.ImportOrCreatedDate;
            Graph.LastModifiedDate = generated.LastModifiedDate;
            Graph.Status = TestFlowStatus.NotRun;

            Graph.Nodes.Clear();
            Graph.Connections.Clear();
            Graph.Variables = generated.Variables != null
                ? new Dictionary<string, object>(generated.Variables)
                : new Dictionary<string, object>();

            foreach (var n in generated.Nodes)
            {
                EnsureNodePorts(n);
                Graph.Nodes.Add(n);
            }
            foreach (var c in generated.Connections) Graph.Connections.Add(c);

            // 立即保存新流程
            if (!PersistCurrentGraph(refreshExplorer: true))
            {
                LogService.Instance.AddLog("FlowView", "生成结果已载入画布，但保存失败，请手动保存", "warning");
                return;
            }

            LogService.Instance.AddLog("FlowView",
                $"AI 生成流程成功: {Graph.Name}（{Graph.Nodes.Count} 个节点）", "success");

            RefreshConnectionPoints();
            RefreshTriggers();
            ShowAiPanel = false;
        }
        catch (Exception ex)
        {
            LogService.Instance.AddLog("FlowView", $"生成失败: {ex.Message}", "error");
        }
        finally
        {
            IsGenerating = false;
        }
    }

    /// <summary>保存当前画布；首次保存自动补 Id/名称/创建时间/路径。</summary>
    private bool PersistCurrentGraph(bool refreshExplorer = false)
    {
        try
        {
            var product = _appContext.CurrentProductModel;
            var version = _appContext.CurrentVersionModel;
            if (product == null || version == null)
                throw new InvalidOperationException("未选择产品或版本，无法保存流程");

            bool isNew = string.IsNullOrWhiteSpace(Graph.Id);
            if (isNew)
            {
                Graph.Id = Guid.NewGuid().ToString("N");
                if (string.IsNullOrWhiteSpace(Graph.Name) || Graph.Name == "新建流程")
                    Graph.Name = $"新建流程_{DateTime.Now:yyMMdd_HHmmss}";
                Graph.ImportOrCreatedDate = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss");
                Graph.Status = TestFlowStatus.NotRun;
            }
            if (string.IsNullOrWhiteSpace(Graph.ImportOrCreatedDate))
                Graph.ImportOrCreatedDate = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss");

            Graph.LastModifiedDate = DateTime.Now;

            string dir = _storageService.GetFolder(product.ProductName, version.VersionNumber, FolderCategory.FlowGraph);
            Graph.FilePath = Path.Combine(dir, $"{Graph.Id}.json");

            _storageService.SaveFlowGraph(Graph);
            LogService.Instance.AddLog("FlowView", $"流程已保存: {Graph.Name} → {Graph.FilePath}", "success");

            if (refreshExplorer)
                _ea.GetEvent<RefreshExplorerEvent>().Publish();
            return true;
        }
        catch (Exception ex)
        {
            LogService.Instance.AddLog("FlowView", $"流程保存失败: {ex.Message}", "error");
            return false;
        }
    }

    /// <summary>缓存内容 → 模型正文 → 磁盘文本文件；PDF/Office 等二进制交给文档服务处理，这里不硬读。</summary>
    private static string? GetDocumentContent(string? cached, string? inline, string? filePath)
    {
        if (!string.IsNullOrWhiteSpace(cached)) return cached;
        if (!string.IsNullOrWhiteSpace(inline)) return inline;
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath)) return null;

        string ext = Path.GetExtension(filePath).ToLowerInvariant();
        if (ext is ".pdf" or ".doc" or ".docx" or ".xls" or ".xlsx" or ".ppt" or ".pptx")
            return null;

        try { return File.ReadAllText(filePath); }
        catch { return null; }
    }




    // 清空画布
    private void OnClear()
    {
        Graph.Nodes.Clear();
        Graph.Connections.Clear();
        Graph.Variables.Clear();
        SelectedNode = null;
        ShowConfigPanel = false;
        RunLog = "";
        SuccessCount = 0;
        FailCount = 0;
    }

    // 示例流程：使用 data URL 离线演示真实 UI 自动化链路
    private void CreateSampleGraph()
    {
        var start = MakeNode(NodeType.Start, "开始", 80, 300);
        var browser = MakeNode(NodeType.BrowserOpen, "打开演示页面", 340, 300);
        var wait = MakeNode(NodeType.WaitElement, "等待标题元素", 600, 300);
        var find = MakeNode(NodeType.FindElement, "定位标题元素", 860, 300);
        var get = MakeNode(NodeType.GetText, "读取标题文本", 1120, 300);
        var assert = MakeNode(NodeType.Assertion, "断言标题内容", 1380, 300);
        var end = MakeNode(NodeType.End, "结束", 1640, 300);

        browser.Config.BrowserType = "Chrome";
        browser.Config.NavigateUrl =
            "data:text/html,<html><body><h1 id='title'>Hello Flow</h1></body></html>";

        wait.Config.Selector = "#title";
        wait.Config.WaitTimeout = 10000;

        find.Config.Selector = "#title";
        find.Config.OutputVariable = "titleElement";

        get.Config.OutputVariable = "titleText";

        assert.Config.AssertPath = "${titleText}";
        assert.Config.AssertOperator = "contains";
        assert.Config.AssertExpected = "Hello";

        var nodes = new[] { start, browser, wait, find, get, assert, end };
        foreach (var node in nodes)
        {
            InitOutputPorts(node);
            Graph.Nodes.Add(node);
        }

        Connect(start, browser, Graph);
        Connect(browser, wait, Graph);
        Connect(wait, find, Graph);
        Connect(find, get, Graph);
        Connect(get, assert, Graph);
        Connect(assert, end, Graph);

        RefreshConnectionPoints();
    }

    private static FlowNode MakeNode111(NodeType type, string title, double x, double y)
    {
        var n = new FlowNode { Type = type, Title = title, X = x, Y = y };
        if (type != NodeType.Condition)
            n.OutputPorts.Add(new NodePort
            { Id = $"{n.Id}_out", Label = "→", PortType = ConnectorType.Output, OwnerNodeId = n.Id });
        n.InputPort.OwnerNodeId = n.Id;
        return n;
    }


    private static FlowNode MakeNode(NodeType type, string title, double x, double y)
    {
        var n = new FlowNode { Type = type, Title = title, X = x, Y = y };
        // ✅ 删掉原来的端口代码，统一不在这里加
        // 由 CreateSampleGraph 自己补，或者调 InitOutputPorts
        n.InputPort.OwnerNodeId = n.Id;
        return n;
    }

    private static void Connect(FlowNode src, FlowNode tgt, FlowModel g)
    {
        var port = src.OutputPorts.FirstOrDefault();
        g.Connections.Add(new FlowConnection
        {
            SourceNodeId = src.Id,
            SourcePortId = port?.Id ?? "",
            TargetNodeId = tgt.Id
        });
    }

    private static void ConnectPort(FlowNode src, string portId,
        FlowNode tgt, FlowModel g, string label)
    {
        g.Connections.Add(new FlowConnection
        {
            SourceNodeId = src.Id,
            SourcePortId = portId,
            TargetNodeId = tgt.Id,
            Label = label
        });
    }

    public void SetupSchedule(FlowModel graph, int seconds)
    {
        Task.Run(async () =>
        {
            while (true)
            {
                await Task.Delay(TimeSpan.FromSeconds(seconds));
                if (!IsRunning)
                {
                    // 自动执行流程
                    Application.Current.Dispatcher.Invoke(() => RunCommand.Execute());
                }
            }
        });
    }

    // 记录所有活跃的定时任务，Key 是 NodeId
    private readonly Dictionary<string, CancellationTokenSource> _activeTimers = new();

    // 启动/刷新所有触发器
    public void RefreshTriggers()
    {
        // 先停止所有旧任务
        StopAllTriggers();

        // 查找所有配置为 Interval 的触发器节点
        var intervalNodes = Graph.Nodes.Where(n => n.Type == NodeType.Trigger && n.Config.TriggerMode == "Interval").ToList();

        foreach (var node in intervalNodes)
        {
            var cts = new CancellationTokenSource();
            _activeTimers[node.Id] = cts;

            StartIntervalTask(node, cts.Token);
        }
    }

    private async void StartIntervalTask(FlowNode node, CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            // 计算延迟时间
            int delayMs = node.Config.TriggerUnit == "Seconds"
                ? node.Config.TriggerInterval * 1000
                : node.Config.TriggerInterval * 60 * 1000;

            try
            {
                await Task.Delay(delayMs, token);

                // 如果当前没有正在运行的流程，则触发
                if (!IsRunning)
                {
                    // 使用 Dispatcher 调用 RunCommand
                    Application.Current.Dispatcher.Invoke(() => RunCommand.Execute());
                }
            }
            catch (OperationCanceledException) { break; }
        }
    }

    public void StopAllTriggers()
    {
        foreach (var cts in _activeTimers.Values) cts.Cancel();
        _activeTimers.Clear();
    }

    /// <summary>视图重新挂载时调用：保证只订阅一次，避免 Tab 切换后失去响应。</summary>
    public void Attach()
    {
        _ea.GetEvent<SelectFlowGraphEvent>().Unsubscribe(OnSelectFlowGraph);
        _ea.GetEvent<SelectFlowGraphEvent>().Subscribe(OnSelectFlowGraph);
    }

    /// <summary>视图卸载时调用：停止执行与触发器并退订，避免后台任务和内存泄漏。</summary>
    public void Detach()
    {
        try { _cts?.Cancel(); } catch (ObjectDisposedException) { }
        StopAllTriggers();
        _ea.GetEvent<SelectFlowGraphEvent>().Unsubscribe(OnSelectFlowGraph);
        RequestFocusOnNodes = null;
    }
}

