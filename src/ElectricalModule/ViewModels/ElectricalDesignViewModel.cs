using Core.Interfaces;
using Core.Helpers;
using Core.Models;
using ElectricalModule.Services;
using Shared.Services.Canvas;
using ElectricalModule.Services.Plc;
using ElectricalModule.Views;
using Microsoft.Win32;
using Shared.Services;
using Core.Services;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Windows;

namespace ElectricalModule.ViewModels;

public class ElectricalDesignViewModel : BindableBase
{
    #region 属性

    private bool useODA = false;

    public static JsonSerializerOptions _jsonoptions => new JsonSerializerOptions
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
        PropertyNameCaseInsensitive = true
    };


    /// <summary>
    /// 画布宿主（接缝）。★ 本 VM 只依赖 <see cref="ICanvasHost"/>，
    /// 不出现 WebView2 / CoreWebView2 —— 换宿主不必改这 1.1 万行。
    /// </summary>
    private ICanvasHost? _canvas;

    // ════════ PLC 实时通电（P1 仿真，2026-10-25）════════
    private readonly PlcCommunicationService _plcService;
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, bool> _plcPending = new();
    private System.Windows.Threading.DispatcherTimer? _plcFlushTimer;
    /// <summary>★ 映射落盘节流定时器（连续导入/改地址只写一次盘）。</summary>
    private System.Windows.Threading.DispatcherTimer? _plcMappingsSaveTimer;
    /// <summary>★ 画布上报的"未合闸开关 → 门控电位名"（不必先保存图纸）。</summary>
    private readonly Dictionary<string, List<string>> _uiSwitchGates = new(StringComparer.Ordinal);
    private readonly object _plcGate = new();

    // 用于接收 exportDiagram() 的异步回调
    private TaskCompletionSource<string>? _exportTcs;
    private TaskCompletionSource<string>? _danglingTcs;

    private SelectedComponentInfo _selectedComponent = new();
    public SelectedComponentInfo SelectedComponent
    {
        get => _selectedComponent;
        set => SetProperty(ref _selectedComponent, value);
    }
    private ObservableCollection<AuditIssue> _auditIssues = new();
    public ObservableCollection<AuditIssue> AuditIssues
    {
        get => _auditIssues;
        set => SetProperty(ref _auditIssues, value);
    }

    private TaskCompletionSource<string>? _exportPngTcs;
    private TaskCompletionSource<string>? _exportSvgTcs;
    public string? _pendingComponentType;

    // 左侧工具箱的统一元件清单
    private ObservableCollection<ComponentTemplate> _componentTemplates = new();
    public ObservableCollection<ComponentTemplate> ComponentTemplates
    {
        get => _componentTemplates;
        set => SetProperty(ref _componentTemplates, value);
    }

    private ObservableCollection<ComponentGroup> _componentGroups = new();
    public ObservableCollection<ComponentGroup> ComponentGroups
    {
        get => _componentGroups;
        set => SetProperty(ref _componentGroups, value);
    }
    private string _statusText = "就绪";
    public string StatusText { get => _statusText; set => SetProperty(ref _statusText, value); }

    private int _errorCount;
    public int ErrorCount { get => _errorCount; set => SetProperty(ref _errorCount, value); }

    // ★ 状态栏坐标显示：画布光标逻辑坐标 + 悬停节点坐标（前端 canvasPointer 消息回传）
    private string _pointerInfoText = "X: --  Y: --";
    public string PointerInfoText
    {
        get => _pointerInfoText;
        set => SetProperty(ref _pointerInfoText, value);
    }

    #endregion

    #region 命令
    public DelegateCommand OpenElectricalAuditCommand { get; }
    public DelegateCommand<ComponentTemplate> EditComponentCommand { get; }
    public DelegateCommand<ComponentTemplate> DeleteComponentCommand { get; }
    public DelegateCommand ImportCadCommand { get; }
    public DelegateCommand ExportWireListCommand { get; }
    public DelegateCommand ManualCreateComponentCommand { get; }
    public DelegateCommand AiCreateComponentCommand { get; }
    public DelegateCommand ImportComponentJsonCommand { get; }
    public DelegateCommand ImportSymbolManifestCommand { get; }
    public DelegateCommand<string> SelectComponentTypeCommand { get; }
    public DelegateCommand DeleteSelectedCommand { get; }
    public DelegateCommand SaveCommand { get; }
    public DelegateCommand LoadCommand { get; }
    public DelegateCommand ClearCommand { get; }
    public DelegateCommand<string> AlignCommand { get; }
    public DelegateCommand AutoLayoutCommand { get; }
    public DelegateCommand AiGenerateCommand { get; }
    public DelegateCommand AiMultisheetGenerateCommand { get; }
    public DelegateCommand AiSystemDiagramCommand { get; }
    public DelegateCommand AiAuditCommand { get; }
    public DelegateCommand UpdateLabelCommand { get; }
    public DelegateCommand UpdateWireNumberCommand { get; }
    public DelegateCommand AddAttributeCommand { get; }
    public DelegateCommand<AttributeRow> DeleteAttributeCommand { get; }
    public DelegateCommand SaveAttributesCommand { get; }
    public DelegateCommand ExportPngCommand { get; }
    public DelegateCommand ExportSvgCommand { get; }
    public DelegateCommand SizingCheckCommand { get; }
    public DelegateCommand ExportStandardBomCommand { get; }
    public DelegateCommand GeneratePlcCodeCommand { get; }
    public DelegateCommand ExportPdfCommand { get; }

    public DelegateCommand OpenComponentCommand { get; }
    public DelegateCommand OpenPropertyCommand { get; }

    public DelegateCommand ApplyTextLayoutCommand { get; }

    public DelegateCommand<PortItemModel> UpdatePortLabelCommand { get; }
    public DelegateCommand<PortItemModel> UpdatePortPositionCommand { get; }

    public DelegateCommand<PortItemModel> UpdatePortLabelOffsetCommand { get; }

    /// <summary>在选中的系统符号上添加格兰头（电缆进线口）端口：参数 = top/bottom/left/right</summary>
    public DelegateCommand<string> AddGlandPortCommand { get; }

    /// <summary>删除选中的格兰头（电缆进线口）端口</summary>
    public DelegateCommand<PortItemModel> RemoveGlandPortCommand { get; }

    /// <summary>进入「放置端口」交互模式（在系统符号上单击落一个格兰头）</summary>
    public DelegateCommand ToggleGlandPlacementCommand { get; }

    /// <summary>快速放置电缆标记文本：参数 = 电缆型号（如 3x2.5mm²）</summary>
    public DelegateCommand<string> PlaceCableMarkerCommand { get; }

    /// <summary>切换"放置元件后弹出属性对话框"开关</summary>
    public DelegateCommand TogglePlacementDialogCommand { get; }

    /// <summary>内置常用电缆型号（电缆标记快速放置按钮数据源）</summary>
    public List<string> CableMarkerSpecs { get; } = new() { "3x2.5mm²", "2x1.5mm²", "5x2.5mm²" };

    public DelegateCommand<string> RotateComponentCommand { get; }
    public DelegateCommand FlipHorizontalCommand { get; }
    public DelegateCommand FlipVerticalCommand { get; }
    public DelegateCommand<string> StepScaleCommand { get; }
    public DelegateCommand ApplyScaleCommand { get; }
    public DelegateCommand ApplyWireLayoutCommand { get; }

    /// <summary>元件层级调整：top / bottom / up / down</summary>
    public DelegateCommand<string> ChangeZOrderCommand { get; }

    /// <summary>导线标签（线号）是否允许拖动 的运行时开关</summary>
    public DelegateCommand ToggleWireLabelDragCommand { get; }

    /// <summary>把当前原理图导出为真正的 CAD DWG 图纸（调用 OpenCADStudio）</summary>
    public DelegateCommand ExportCadDwgCommand { get; }

    /// <summary>按属性面板里输入的宽×高直接设置元件尺寸（安装板 / 前面板等）</summary>
    public DelegateCommand ApplyComponentSizeCommand { get; }

    /// <summary>设置选中端子的电位类型：L1 / L2 / L3 / L / N / PE / NONE</summary>
    public DelegateCommand<string> SetTerminalPotentialCommand { get; }

    /// <summary>按顺序给当前选中的端子批量分配电位（三相 L1/L2/L3/PE 等）</summary>
    public DelegateCommand<string> AssignPotentialSequenceCommand { get; }

    /// <summary>端子排布方向切换（垂直 / 水平）—— 修复此前 XAML 里的死绑定</summary>
    public DelegateCommand<string> RotateTerminalCommand { get; }

    /// <summary>导线走线模式：正交(manhattan) / 自由折线(normal)</summary>
    public DelegateCommand ToggleWireRoutingModeCommand { get; }

    /// <summary>直接指定导线走线模式：参数 "manhattan"(正交) 或 "normal"(自由折线)</summary>
    public DelegateCommand<string> SetWireRoutingModeCommand { get; }

    /// <summary>清除选中导线的全部拐点，恢复自动走线</summary>
    public DelegateCommand ClearWireVerticesCommand { get; }

    /// <summary>在选中导线的最长段中点插入一个显式拐点（Round 12：拐点走线入口）</summary>
    public DelegateCommand InsertWireVertexCommand { get; }

    #endregion

    #region ctor
    private readonly IAgentFactory _agentFactory;
    private IAgentService? _generateAgent;
    private IAgentService? _auditAgent;
    private readonly IDialogService _dialogService;
    private readonly IStorageService _storage;
    private readonly IStudioInterface _studio;
    private readonly IElectricalFileService _fileService;
    private readonly IElectricalAiBridge _aiBridge;

    /// <summary>WebView 未就绪时挂起的「资源管理器打开」目标 Tab，NavigationCompleted 后渲染。</summary>
    private DiagramTabItem? _pendingOpenTab;
    private bool _shellBound;   // SetCanvasHost 幂等守卫：MessageReceived/NavigationCompleted 只订阅一次

    public ElectricalDesignViewModel(IAgentFactory agentFactory, IDialogService dialogService,
        IStorageService storage, IStudioInterface studio, IElectricalFileService fileService,
        IElectricalAiBridge aiBridge, PlcCommunicationService? plcService = null)
    {
        // ★ 可选参数：DryIoC 有注册时自动注入单例；单元测试/设计时 new 不传也能用（新建独立实例）
        _plcService = plcService ?? new PlcCommunicationService();
        _agentFactory = agentFactory;
        _dialogService = dialogService;
        _storage = storage;
        _studio = studio;
        _fileService = fileService;
        _aiBridge = aiBridge;

        // 资源管理器双击 .elec.json / .json / .elec → 经单例服务通道加载进本工作台
        _fileService.ElectricalFileRequested += OnElectricalFileRequested;

        // ★ AI 助手桥（本地 API /electrical/*）：订阅单例桥事件 + 登记为当前宿主。
        //   桥持有本 VM 的事件订阅是强引用 —— 视图卸载时必须 DetachFromAiBridge() 退订，
        //   否则每次导航都泄一个 VM（Prism 导航实例铁律）。
        _aiBridge.ImportRequested += OnAiBridgeImportRequested;
        _aiBridge.GenerateRequested += OnAiBridgeGenerateRequested;
        _aiBridge.Attach(this);

        LoadCommand = new DelegateCommand(async () => await ExecuteLoadAsync());
        SaveCommand = new DelegateCommand(async () => await ExecuteSaveAsync());
        ClearCommand = new DelegateCommand(ExecuteClear);
        AlignCommand = new DelegateCommand<string>(ExecuteAlign);
        AutoLayoutCommand = new DelegateCommand(async () => await ExecuteAutoLayoutAsync());
        AiGenerateCommand = new DelegateCommand(async () => await ExecuteAiGenerateAsync());
        AiMultisheetGenerateCommand = new DelegateCommand(async () => await ExecuteAiMultisheetGenerateAsync());
        AiSystemDiagramCommand = new DelegateCommand(async () => await ExecuteAiSystemDiagramAsync());
        AiAuditCommand = new DelegateCommand(async () => await ExecuteAiAuditAsync());
        ImportCadCommand = new DelegateCommand(async () => await ExecuteImportCadAsync());
        ExportWireListCommand = new DelegateCommand(async () => await ExecuteExportWireListAsync());

        ManualCreateComponentCommand = new DelegateCommand(async () => await ExecuteManualCreateComponent());
        AiCreateComponentCommand = new DelegateCommand(async () => await ExecuteAiCreateComponentAsync());
        ImportComponentJsonCommand = new DelegateCommand(async () => await ExecuteImportComponentJsonAsync());
        ImportSymbolManifestCommand = new DelegateCommand(async () => await ExecuteImportSymbolManifestAsync());

        SelectComponentTypeCommand = new DelegateCommand<string>(ExecuteSelectComponentType);

        EditComponentCommand = new DelegateCommand<ComponentTemplate>(async (t) => await ExecuteEditComponentAsync(t), t => t != null && !t.IsBuiltIn);
        DeleteComponentCommand = new DelegateCommand<ComponentTemplate>(ExecuteDeleteComponent, t => t != null && !t.IsBuiltIn);
        DeleteSelectedCommand = new DelegateCommand(async () => await ExecuteDeleteSelectedAsync());

        UpdateLabelCommand = new DelegateCommand(async () => await ExecuteUpdateLabelAsync());
        UpdateWireNumberCommand = new DelegateCommand(async () => await ExecuteUpdateWireNumberAsync());
        AddAttributeCommand = new DelegateCommand(ExecuteAddAttribute);
        DeleteAttributeCommand = new DelegateCommand<AttributeRow>(ExecuteDeleteAttribute);
        SaveAttributesCommand = new DelegateCommand(async () => await ExecuteSaveAttributesAsync());

        ExportPngCommand = new DelegateCommand(async () => await ExecuteExportPngAsync());
        ExportSvgCommand = new DelegateCommand(async () => await ExecuteExportSvgAsync());

        SizingCheckCommand = new DelegateCommand(async () => await ExecuteSizingCheckAsync());
        ExportStandardBomCommand = new DelegateCommand(async () => await ExecuteExportStandardBomAsync());
        GeneratePlcCodeCommand = new DelegateCommand(async () => await ExecuteGeneratePlcCodeAsync());
        ExportPdfCommand = new DelegateCommand(async () => await ExecuteExportPdfAsync());

        OpenComponentCommand = new DelegateCommand(OnToggleComponentPanel);
        OpenPropertyCommand = new DelegateCommand(OnTogglePropertyPanel);

        OpenRibbonCommand = new DelegateCommand(OpenRibbon);

        // ★ 电气审查（2026-10-31）：Ribbon → 电气 → 电气审查 —— 铁律 + 设计规范全工程检查
        OpenElectricalAuditCommand = new DelegateCommand(OpenElectricalAuditDialog);

        ToggleRibbonCommand = new DelegateCommand(ToggleRibbon);

        NewTabCommand = new DelegateCommand(ExecuteNewTab);
        SwitchTabCommand = new DelegateCommand<DiagramTabItem>(async (t) => await SwitchToTabSafelyAsync(t));
        CloseTabCommand = new DelegateCommand<DiagramTabItem>(async (t) => await ExecuteCloseTabAsync(t));

        // ★ 标签右键菜单命令
        CloseAllTabsCommand = new DelegateCommand(async () => await ExecuteCloseTabsAsync(OpenTabs.ToList()));
        CloseLeftTabsCommand = new DelegateCommand<DiagramTabItem>(async (t) => await ExecuteCloseTabsAsync(GetTabsLeftOf(t)));
        CloseRightTabsCommand = new DelegateCommand<DiagramTabItem>(async (t) => await ExecuteCloseTabsAsync(GetTabsRightOf(t)));
        ApplyTextLayoutCommand = new DelegateCommand(async () => await ExecuteApplyTextLayoutAsync());

        UpdatePortLabelCommand = new DelegateCommand<PortItemModel>(async (port) => await ExecuteUpdatePortLabelAsync(port));
        UpdatePortPositionCommand = new DelegateCommand<PortItemModel>(async (port) => await ExecuteUpdatePortPositionAsync(port));
        UpdatePortLabelOffsetCommand = new DelegateCommand<PortItemModel>(async (port) => await ExecuteUpdatePortLabelOffsetAsync(port));

        // 系统图：格兰头（电缆进线口）端口管理 + 电缆标记快速放置
        AddGlandPortCommand = new DelegateCommand<string>(async (side) => await ExecuteAddGlandPortAsync(side));
        RemoveGlandPortCommand = new DelegateCommand<PortItemModel>(async (p) => await ExecuteRemoveGlandPortAsync(p));
        ToggleGlandPlacementCommand = new DelegateCommand(async () => await ExecuteToggleGlandPlacementAsync());
        PlaceCableMarkerCommand = new DelegateCommand<string>(async (spec) => await ExecutePlaceCableMarkerAsync(spec));
        TogglePlacementDialogCommand = new DelegateCommand(() => IsPlacementDialogEnabled = !IsPlacementDialogEnabled);

        RotateComponentCommand = new DelegateCommand<string>(async (angle) => await ExecuteRotateAsync(angle));
        FlipHorizontalCommand = new DelegateCommand(async () => await ExecuteFlipAsync("H"));
        FlipVerticalCommand = new DelegateCommand(async () => await ExecuteFlipAsync("V"));


        SaveTitleBlockCommand = new DelegateCommand(async () => await ExecuteSaveTitleBlockAsync());

        StepScaleCommand = new DelegateCommand<string>(async (step) => await ExecuteStepScaleAsync(step));
        ApplyScaleCommand = new DelegateCommand(async () => await ExecuteApplyScaleAsync());
        ApplyWireLayoutCommand = new DelegateCommand(async () => await ExecuteApplyWireLayoutAsync());

        // 新增：层级调整 / 导线标签拖动开关 / CAD DWG 导出
        ChangeZOrderCommand = new DelegateCommand<string>(async (action) => await ExecuteChangeZOrderAsync(action));
        ToggleWireLabelDragCommand = new DelegateCommand(async () => await ExecuteToggleWireLabelDragAsync());
        ExportCadDwgCommand = new DelegateCommand(async () => await ExecuteExportCadDwgAsync());

        // 新增：元件尺寸直设 / 端子电位类型 / 导线手动走向
        ApplyComponentSizeCommand = new DelegateCommand(async () => await ExecuteApplyComponentSizeAsync());
        SetTerminalPotentialCommand = new DelegateCommand<string>(async (p) => await ExecuteSetTerminalPotentialAsync(p));
        AssignPotentialSequenceCommand = new DelegateCommand<string>(async (seq) => await ExecuteAssignPotentialSequenceAsync(seq));
        RotateTerminalCommand = new DelegateCommand<string>(async (d) => await ExecuteRotateTerminalAsync(d));
        ToggleWireRoutingModeCommand = new DelegateCommand(async () => await ExecuteToggleWireRoutingModeAsync());
        SetWireRoutingModeCommand = new DelegateCommand<string>(async (m) => await ExecuteSetWireRoutingModeAsync(m));
        ClearWireVerticesCommand = new DelegateCommand(async () => await ExecuteClearWireVerticesAsync());
        InsertWireVertexCommand = new DelegateCommand(async () => await ExecuteInsertWireVertexAsync());



        ApplyWireRuleCommand = new DelegateCommand(async () => await ExecuteApplyWireRuleAsync());
        RenumberAllWiresCommand = new DelegateCommand(async () => await ExecuteRenumberAllWiresAsync());
        // ★ 线号规则"改完即生效"：前缀 / 起始 / 步长 / 位数任一改动都自动下发到画布，
        InitializeWireRuleLiveUpdate();
        OpenDesignateConnectionsCommand = new DelegateCommand(() => ExecuteOpenDesignateConnectionsAsync());
        OpenPlaceConnectionPointDialogCommand = new DelegateCommand(async () => await ExecuteOpenPlaceConnectionPointDialogAsync());

        SetZoomCommand = new DelegateCommand<string>(async (scale) => await ExecuteSetZoomAsync(scale));
        ZoomToFitCommand = new DelegateCommand(async () => await ExecuteZoomToFitAsync());
        StepZoomCommand = new DelegateCommand<string>(async (step) => await ExecuteStepZoomAsync(step));



        SwitchThemeCommand = new DelegateCommand<string>(async (theme) => await ExecuteSwitchThemeAsync(theme));
        ToggleGridCommand = new DelegateCommand(async () => await ExecuteToggleGridAsync());
        TogglePortsCommand = new DelegateCommand(async () => await ExecuteTogglePortsAsync());
        SetPortLineColorCommand = new DelegateCommand<string>(async (color) => await ExecuteSetPortLineColorAsync(color));
        SwitchGridTypeCommand = new DelegateCommand<string>(async (type) => await ExecuteSwitchGridTypeAsync(type));
        QuickGridSizeCommand = new DelegateCommand<string>((size) => CurrentGridSize = int.Parse(size));



        Generate2DPanelCommand = new DelegateCommand(async () => await ExecuteGenerate2DPanelAsync());


        ToggleLibraryModeCommand = new DelegateCommand(() => ToolboxKind = NextKind(_toolboxKind));
        SwitchLibraryKindCommand = new DelegateCommand<string>(k => ToolboxKind = ElectricalCatalog.NormalizeKind(k));
        SwitchTo2DLayoutViewCommand = new DelegateCommand(async () => await ExecuteSwitchTo2DLayoutViewAsync());
        CreateSystemDiagramCommand = new DelegateCommand(async () => await ExecuteCreateSystemDiagramAsync());
        InitLibraryKinds();

        ClearSearchCommand = new DelegateCommand(() => SearchKeyword = "");

        DrawPrimitiveCommand = new DelegateCommand<string>(async (tool) => await ExecuteDrawPrimitiveAsync(tool));


        DrawDimensionCommand = new DelegateCommand(async () => await ExecuteDrawDimensionAsync());

        // EPLAN 级「端子排穿越线」：横向划一条线，交点处自动成排生成 XT:1 / XT:2 …
        CreateTerminalsByLineCommand = new DelegateCommand(async () => await ExecuteCreateTerminalsByLineAsync());

        CreateCableDefinitionLineCommand = new DelegateCommand(async () => await ExecuteCreateCableDefinitionLineAsync());


        InsertCoverSheetCommand = new DelegateCommand(async () => await ExecuteInsertCoverSheetAsync());

        InsertDirectorySheetCommand = new DelegateCommand(async () => await ExecuteInsertDirectorySheetAsync());

        InsertA3BorderCommand = new DelegateCommand(async () => await ExecuteInsertA3BorderAsync());


        UndoCommand = new DelegateCommand(async () => await ExecuteUndoAsync());
        RedoCommand = new DelegateCommand(async () => await ExecuteRedoAsync());


        OpenTerminalEditorCommand = new DelegateCommand(async () => await ExecuteOpenTerminalEditorAsync());

        UpdateTerminalPropsCommand = new DelegateCommand(async () => await ExecuteUpdateTerminalPropsAsync());


        OpenPlcManagerCommand = new DelegateCommand(async () => await ExecuteOpenPlcManagerAsync());

        SavePlcModuleInfoCommand = new DelegateCommand(async () => await ExecuteSavePlcModuleInfoAsync());

        UpdateSinglePlcPortCommand = new DelegateCommand<PlcPortChannelModel>(async (ch) => await ExecuteUpdateSinglePlcPortAsync(ch));

        SaveAllPlcPortsCommand = new DelegateCommand(async () => await ExecuteSaveAllPlcPortsAsync());

        PlaceInterruptionArrayCommand = new DelegateCommand<string>(async (phases) => await ExecutePlaceInterruptionArrayAsync(phases));



        DrawPolylineCommand = new DelegateCommand(async () => await ExecuteDrawPolylineAsync());
        ApplyQuickCableSpecCommand = new DelegateCommand<string>(async (spec) => await ExecuteApplyQuickCableSpecAsync(spec));



        NewProjectCommand = new DelegateCommand(ExecuteNewProject);
        OpenProjectFileCommand = new DelegateCommand(async () => await ExecuteOpenProjectFileAsync());
        CloseProjectCommand = new DelegateCommand<ElectricalProjectModel>(ExecuteCloseProject);
        ReopenProjectCommand = new DelegateCommand<ProjectTreeNode>(async (node) => await ExecuteReopenProjectAsync(node));

        RefreshContactImageCommand = new DelegateCommand(async () => await ExecuteRefreshContactImageAsync());

        OpenStructureManagerCommand = new DelegateCommand(ExecuteOpenStructureManager);
        SelectTreeNodeCommand = new DelegateCommand<ProjectTreeNode>(async (node) => await ExecuteSelectTreeNodeAsync(node));
        OpenTreePageCommand = new DelegateCommand<ProjectTreeNode>(async (node) => await ExecuteOpenTreePageAsync(node));
        TreePageClickCommand = new DelegateCommand<ProjectTreeNode>(async (node) => await ExecuteTreePageClickAsync(node));
        OpenProjectPropertiesCommand = new DelegateCommand(ExecuteOpenProjectProperties);
        OpenPagePropertiesCommand = new DelegateCommand<ProjectTreeNode>(ExecuteOpenPageProperties);
        NewPageFromTreeCommand = new DelegateCommand<ProjectTreeNode>(async (node) => await ExecuteNewPageFromTreeAsync(node));
        DeletePageFromTreeCommand = new DelegateCommand<ProjectTreeNode>(ExecuteDeletePageFromTree);
        CopyPageCommand = new DelegateCommand<ProjectTreeNode>(ExecuteCopyPage);
        CutPageCommand = new DelegateCommand<ProjectTreeNode>(ExecuteCutPage);
        PastePageCommand = new DelegateCommand<ProjectTreeNode>(async (node) => await ExecutePastePageAsync(node));
        RenamePageCommand = new DelegateCommand<ProjectTreeNode>(ExecuteRenamePage);
        RenumberPagesCommand = new DelegateCommand<ProjectTreeNode>(ExecuteRenumberPages);

        GenerateReportCommand = new DelegateCommand(ExecuteGenerateReport);
        UpdateReportCommand = new DelegateCommand(async () => await ExecuteUpdateReportAsync());

        OpenProjectCommand = new DelegateCommand(async () => await ExecuteOpenProjectAsync());



        // ★ 设备树右键只有一个入口「新建...」——四类定义（端子排/电缆/母线/其他元件）
        //   在功能定义对话框里选，不再另开右键菜单项（用户明确要求）。
        // 「新建」挂在设备树的**每个节点**上（项目根 /= 高层/+ 位置/- 设备），新设备继承该节点结构
        CreateDeviceFromNavCommand = new DelegateCommand<DeviceTreeNode>(node => ExecuteCreateDeviceFromNav(node));
        LocateDeviceCommand = new DelegateCommand<DeviceTreeNode>(async (node) => await ExecuteLocateDeviceAsync(node));
        // 「删除设备」：仅设备节点可用，同步从图纸（画布）+ 设备库两处抹掉
        DeleteDeviceFromTreeCommand = new DelegateCommand<DeviceTreeNode>(node => _ = ExecuteDeleteDeviceFromTreeAsync(node));
        // 设备导航树手动刷新（读 Tab.JsonContent 前先软刷当前画布，保证刚放的元件在树里可见）
        RefreshDeviceTreeCommand = new DelegateCommand(() => _ = RebuildDeviceTreeFromCanvasAsync());

        // 1. 尝试从本地加载上次的项目
        var savedProjects = ProjectWorkspaceService.LoadWorkspace();

        if (savedProjects.Count > 0)
        {
            WorkspaceProjects.Clear();
            foreach (var p in savedProjects)
            {
                WorkspaceProjects.Add(p);
            }

            // 激活第一个未关闭的项目（★ 已关闭的项目保持归档，不自动铺开）
            ActiveProject = WorkspaceProjects.FirstOrDefault(p => !p.IsClosed) ?? WorkspaceProjects[0];
            CurrentProjectTitle = ActiveProject.ProjectName;

            // ★ 需求：程序启动默认不打开任何图纸 —— Tab 栏留空，画布保持空白，
            //   用户从左侧工程树点选图纸时才打开（避免启动即加载大图纸、拖慢启动）。
            OpenTabs.Clear();
            _currentTab = null;

            // ★★ 内置演示项目保活：老工作区（可能来自没有演示项目的版本）也要补上。
            //   按模板清单逐个补种（缺谁补谁，见 DemoProjectService.Templates），
            //   绝不覆盖用户的改动。
            if (DemoProjectService.EnsureSeeded(WorkspaceProjects))
            {
                ProjectWorkspaceService.SaveWorkspace(WorkspaceProjects);
            }
        }
        else
        {
            // 空工作区（全新安装）：优先用内置演示项目当第一个工程 ——
            //   用户打开工作台就能直接对着它试遍所有功能，而不是一张白纸。
            //   播种失败（模板缺失）时才退回「新建项目」兜底。
            if (DemoProjectService.EnsureSeeded(WorkspaceProjects))
            {
                ActiveProject = WorkspaceProjects[0];
                CurrentProjectTitle = ActiveProject.ProjectName;
                // ★ 默认不打开图纸：只把演示工程挂进树，Tab 栏留空
                OpenTabs.Clear();
                _currentTab = null;
                ProjectWorkspaceService.SaveWorkspace(WorkspaceProjects);
                LogService.Instance.AddLog("ElectricalDesignView",
                    $"已载入内置演示项目「{ActiveProject.ProjectName}」（{ActiveProject.Pages.Count} 页）", "success");
            }
            else
            {
                // 仅在本地完全没有记录时，创建第一个工程（默认不打开图纸）
                var initialTab = new DiagramTabItem
                {
                    Title = "380V主电源进线",
                    HigherLevel = "GP",
                    Location = "GPDB",
                    DocType = "EFS1",
                    PageIndex = 1,
                    Metadata = new DiagramMetadata { Title = "380V主电源进线", Author = Environment.UserName },
                    JsonContent = "{\"cells\":[]}"
                };

                var defaultProject = new ElectricalProjectModel { ProjectName = "新建项目" };
                defaultProject.Pages.Add(initialTab);
                WorkspaceProjects.Add(defaultProject);
                ActiveProject = defaultProject;
                CurrentProjectTitle = defaultProject.ProjectName;

                OpenTabs.Clear();
                _currentTab = null;
            }
        }


        LoadComponentTemplates(); // 构造函数里就把清单准备好，供工具箱立即绑定

        // 首次运行生成默认符号库清单（library.manifest.json），让用户/脚本有可编辑的模板
        ElectricalCatalog.EnsureManifestSeeded();

        RefreshProjectTree();
    }

    #endregion

    #region webview2

    /// <summary>
    /// 挂载画布宿主（由视图在 Loaded 时调用，视图只是组合根）。
    /// ★ 必须在宿主 InitializeAsync 之前调用 —— 内部会订阅 MessageReceived /
    ///   NavigationCompleted，晚订阅会错过首次导航完成后的下发时机。
    /// </summary>
    public void SetCanvasHost(ICanvasHost canvas)
    {
        _canvas = canvas;


        // ★ 幂等守卫：Loaded 重入可能多次调本方法，重复订阅会导致消息/导航回调双发
        if (_shellBound) return;
        _shellBound = true;

        // ★ PLC 信号 → 前端（一次性订阅；200ms 节流批量推送，见 FlushPlcSignalsAsync）
        _plcService.OnSignalStateChanged += OnPlcSignalStateChanged;
        // ★ 2026-10-25：连接后要**全量下发一次**（轮询只在值变化时推，初始值永远推不到画布）
        _plcService.OnConnectionChanged += OnPlcConnectionChanged;
        // ★ 2026-10-25：映射一改就存进当前工程（面板里导入/改地址/删除都走这里）
        _plcService.OnMappingsChanged += OnPlcMappingsChanged;
        // ★ 2026-10-25：运行/编辑模式切换 ⇒ 下发画布（编辑模式不上电、不点灯）
        _plcService.OnRunModeChanged += OnPlcRunModeChanged;

        // 注：曾尝试用 AreBrowserAcceleratorKeysEnabled = false 阻止 Backspace 后退，
        //     会连带影响画布内 F5 / Ctrl+F，已放弃。浏览器级设置归宿主（WebView2CanvasHost）所有，
        //     VM 不再持有任何 WebView2 配置项。

        _canvas.MessageReceived += OnCanvasMessageReceived;

        // 关键：只有在导航完成之后才能安全调用 ExecuteScriptAsync，
        // 否则 index.html 里的 window.loadSymbolLibrary 还没定义，脚本会静默失败。
        _canvas.NavigationCompleted += async (s, ok) =>
        {
            if (ok)
            {
                await SendCustomLibraryToWebViewAsync();
                // ★ 同步三类内置符号的名称/分类/所属种类（元件插入对话框随元件库更新）
                await SendCatalogSymbolsToWebViewAsync();
                // ★ 下发符号库清单：类型页签 / 分类排序 / 2D 布局物理映射 / 电缆规格候选
                await SendSymbolManifestToWebViewAsync();
                await ExecuteApplyWireRuleAsync();
                // ★ 启动对齐：网格步长 / 电缆预置规格 / 当前缩放倍率一次性下发，
                //   避免"宿主 UI 显示 5 / 画布实际按 10 吸附""工具栏 100% / 画布 84%"这类不一致
                await PushGridSizeQuietAsync();
                // 资源管理器双击打开时 WebView 可能尚未就绪，这里补渲染挂起的图纸
                if (_pendingOpenTab != null)
                {
                    var pending = _pendingOpenTab;
                    _pendingOpenTab = null;
                    await SwitchToTabSafelyAsync(pending);
                }
                else if (_currentTab != null)
                {
                    // 页面被整页重载（历史 Loaded 重入 Navigate / F5）后画布已空：
                    // 直接重推当前图纸内存副本（SwitchToTab 对同 Tab 会早退，不能复用）
                    await _tabSwitchLock.WaitAsync();
                    try
                    {
                        // ★ 防历史坏数据（"[]" 等）：无效内容按空画布恢复
                        var json = IsValidDiagramExport(_currentTab.JsonContent)
                            || IsSemanticDiagram(_currentTab.JsonContent)
                            ? _currentTab.JsonContent : "{\"cells\":[]}";
                        var escaped = JsonSerializer.Serialize(json);
                        var restoreScript = IsSemanticDiagram(json)
                            ? $"window.applyAiGeneratedDiagram({escaped});"
                            : $"window.loadDiagram({escaped});";
                        // ★ 恢复渲染期间的 diagramChanged 不是用户改动，抑制「已修改」标记
                        _dirtySuppressUntil = DateTime.Now.AddMilliseconds(1500);
                        // ★★ 先下发图纸类型再恢复图纸（2026-10-18 修，与切换图纸同源）：
                        //    系统电缆连接图走 applyAiGeneratedDiagram，其对齐后处理 / 丢边 /
                        //    拐点固化按 CURRENT_SHEET_KIND 分流 —— 整页重载后前端 kind 复位
                        //    为 schematic，不先下发就会把系统图拓扑扭曲、电缆丢空。
                        var restoreKind = ResolveSheetKind(_currentTab);
                        await RunScriptAsync(
                            $"window.setSheetKind({JsonSerializer.Serialize(restoreKind)});");
                        // ★ 2026-10-28：与 SwitchToTab 同源，loadDiagram 前下发开关运行态
                        await PushRuntimeStateToCanvasAsync();
                        await RunScriptAsync(restoreScript);
                        LogService.Instance.AddLog("ElectricalDesignView",
                            $"检测到页面重载，已恢复当前图纸: {_currentTab.Title}", "info");
                    }
                    finally { _tabSwitchLock.Release(); }
                }
            }
        };
    }

    /// <summary>画布是否就绪 —— AI 生成落图的前置条件，AI 桥状态查询用。</summary>
    /// <remarks>
    /// ★ 必须只读宿主上的普通字段：过去这里直读 <c>WebView2.CoreWebView2</c>（DispatcherObject），
    ///   AI 桥从后台线程轮询时会抛跨线程异常（见 StudioTest/ElectricalBridgeThreadingTests）。
    /// </remarks>
    public bool IsCanvasReady => _canvas?.IsReady == true;

    /// <summary>
    /// 脚本执行入口。★ VM 内唯一允许触达画布的通道；未挂载宿主时返回 null 任务结果，
    /// 不抛异常，避免 async void 的界面回调炸掉 UI 线程。
    /// </summary>
    private Task<string> RunScriptAsync(string script)
        => _canvas?.ExecuteScriptAsync(script) ?? Task.FromResult("null");

    // ══════════════ 命令面收敛（第二期）：批量通道 ══════════════
    //
    // ★ 为什么要有这两条通道：改造前"属性对话框点一下应用"要串行发 10 条命令
    //   （label → structure → functionText → portNames → displayProps → rotation →
    //     symbolVariant → attributes → terminal → parts），每条一次 IPC 往返 + 一次重绘。
    //   收敛后：1 条命令、1 次往返，顺序与副作用与原来逐条下发完全一致
    //   （前端 applyCellPatch 内部就是按原顺序调用同一批 setter，没有复制逻辑）。
    //
    // ★ 纪律：新代码优先走这两条；不要再为了"多个字段一起改"新增一条 window.* 命令。

    /// <summary>
    /// 执行一批画布命令（一次往返）。所有命令都必须是无返回值的副作用操作。
    /// </summary>
    /// <returns>全部成功返回 true；有空批 / 未就绪 / 任一条失败返回 false（细节进日志）。</returns>
    private async Task<bool> RunBatchAsync(CanvasBatch batch)
    {
        if (!IsCanvasReady || batch == null || batch.Count == 0) return false;

        var raw = await RunScriptAsync(batch.ToScript());
        return ParseBatchReceipt(raw, batch.Count, label: "canvasBatch");
    }

    /// <summary>
    /// 单元格属性补丁：一次往返写回一个图元的全部可编辑面（等价原 10 条命令）。
    /// <paramref name="patch"/> 的字段口径见前端 <c>window.applyCellPatch</c> 注释，全部可选。
    /// </summary>
    /// <returns>补丁全部生效返回 true。</returns>
    private async Task<bool> ApplyCellPatchAsync(string cellId, object patch)
    {
        if (!IsCanvasReady || string.IsNullOrEmpty(cellId)) return false;

        var raw = await RunScriptAsync(
            $"window.applyCellPatch({JsonSerializer.Serialize(cellId)}, {JsonSerializer.Serialize(patch)});");

        // 前端返回布尔字面量：true 命中；"null" = 未执行（宿主未就绪）。
        if (raw?.Trim() == "true") return true;

        // ★ 返回 false 的唯一现实原因是前端版本落后（没有 applyCellPatch，
        //   或图元已不存在）。记一条 warn 让"属性改不动"可定位，而不是静默失败。
        LogService.Instance.AddLog("ElectricalDesignView",
            $"画布 applyCellPatch 未生效（cell={cellId}，返回 {raw ?? "null"}）：请确认前端已同步到最新 wwwroot", "warn");
        return false;
    }

    /// <summary>解析批量回执 <c>{ok,ran,count,failed[]}</c>；失败项写日志。</summary>
    private static bool ParseBatchReceipt(string? raw, int expectedCount, string label)
    {
        if (string.IsNullOrWhiteSpace(raw) || raw == "null") return false;
        try
        {
            using var doc = JsonDocument.Parse(raw);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return false;

            bool ok = root.TryGetProperty("ok", out var okEl) && okEl.ValueKind == JsonValueKind.True;
            if (ok) return true;

            var failed = root.TryGetProperty("failed", out var f) && f.ValueKind == JsonValueKind.Array
                ? string.Join(" | ", f.EnumerateArray().Select(x => x.GetString()))
                : "";
            LogService.Instance.AddLog("ElectricalDesignView",
                $"{label} 有命令未执行（共 {expectedCount} 条）：{failed}", "warn");
            return false;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// 视图卸载时调用：退订 AI 桥事件并注销宿主登记。
    /// ★ 桥（单例）持有本 VM 的事件订阅是强引用，不退订则每次导航都泄一个 VM。
    /// </summary>
    public void DetachFromAiBridge()
    {
        _aiBridge.ImportRequested -= OnAiBridgeImportRequested;
        _aiBridge.GenerateRequested -= OnAiBridgeGenerateRequested;
        _aiBridge.Detach(this);
    }

    // ================= AI 助手桥（本地 API /electrical/*）事件处理 =================

    /// <summary>
    /// AI 桥导入请求：把 .elecproj（skill 产物 / 归档文件 / Web 查看器推送）导入工作区。
    /// 桥已负责封送到 UI 线程，这里直接 await 后回传结果（TCS）。
    /// </summary>
    private async void OnAiBridgeImportRequested(object? sender, ElectricalImportRequest req)
    {
        try
        {
            // replaceOnSameName + persistProjectFile：API 导入语义（同名换血 + 单独落盘）
            var result = await ImportProjectJsonAsync(req.Json, req.Name, req.SourcePath,
                replaceOnSameName: true, persistProjectFile: true);
            req.Tcs.TrySetResult(result);
        }
        catch (Exception ex)
        {
            LogService.Instance.AddLog("ElectricalDesignView", $"AI 桥导入异常: {ex.Message}", "error");
            req.Tcs.TrySetResult(new ElectricalImportResult(false, $"导入异常: {ex.Message}", req.Name, 0));
        }
    }

    /// <summary>
    /// AI 桥生成请求：驱动产品内 AI 生成管线（免弹窗）。
    /// 立即回传「已受理」让 HTTP 调用方不必等 LLM；进度经 StatusText → /electrical/status 轮询。
    /// </summary>
    private async void OnAiBridgeGenerateRequested(object? sender, ElectricalGenerateRequest req)
    {
        try
        {
            if (!IsCanvasReady)
            {
                req.Tcs.TrySetResult(new ElectricalGenerateResult(false,
                    "电气设计画布未就绪（请先在产品中打开电气设计工作台）"));
                return;
            }

            var modeText = req.Mode switch
            {
                "multisheet" => "成套多页工程",
                "system" => "系统电缆连接图",
                _ => "单页原理图"
            };
            StatusText = $"AI 助手请求生成{modeText}，正在设计…";
            LogService.Instance.AddLog("ElectricalDesignView",
                $"[AI桥] 生成请求 mode={req.Mode} prompt={req.Prompt}", "alert");

            // 先回受理，再后台跑（与弹窗版完全相同的核心逻辑）
            req.Tcs.TrySetResult(new ElectricalGenerateResult(true,
                $"已受理（{modeText}），生成进行中…进度可轮询 /electrical/status"));

            switch (req.Mode)
            {
                case "multisheet":
                    await RunAiMultisheetCoreAsync(req.Prompt);
                    break;
                case "system":
                    await RunAiSystemDiagramCoreAsync(req.Prompt);
                    break;
                default:
                    await RunAiGenerateCoreAsync(req.Prompt);
                    break;
            }
        }
        catch (Exception ex)
        {
            LogService.Instance.AddLog("ElectricalDesignView", $"AI 桥生成异常: {ex.Message}", "error");
            req.Tcs.TrySetResult(new ElectricalGenerateResult(false, $"生成异常: {ex.Message}"));
        }
    }

    /// <summary>
    /// 画布上行消息统一入口（<c>postToHost({type:...})</c> 的原始 JSON）。
    /// ★ 消息在 UI 线程同步到达；不要在 case 分支里同步打开窗口（消息泵重入会崩）。
    /// </summary>
    private void OnCanvasMessageReceived(object? sender, string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            // 安全获取 type 字段，不存在则直接忽略
            if (!root.TryGetProperty("type", out var typeProp)) return;
            var type = typeProp.GetString();

            switch (type)
            {
                case "nodeSelected":
                    IsFrameSelected = false; // 选了普通元件时，隐藏图框面板
                    HandleNodeSelected(doc.RootElement);
                    break;

                case "componentPlaced":
                    // ★ 放置元件后弹出「元件属性」对话框（需求：放置元件时弹窗修改属性）
                    _ = HandleComponentPlacedAsync(doc.RootElement);
                    break;

                case "openCableDefProperties":
                    // ★ 双击电缆定义线 → 弹出「属性(元件): 电缆」对话框（EPLAN 式电缆属性编辑）。
                    //   与放置弹窗共用 ComponentPropertiesDialog，但不受"放置弹窗开关"约束。
                    _ = HandleComponentPlacedAsync(doc.RootElement, ignoreSuppress: true);
                    break;

                case "openSystemSymbolProps":
                    // ★ 双击系统符号（控制箱）→ 「控制箱属性」对话框（常规 + 格兰头 Tab）
                    _ = OpenSystemSymbolPropsDialogAsync(doc.RootElement);
                    break;

                case "glandModeChanged":
                    // 前端 Esc / 右键退出放置端口模式时，同步 VM 的开关状态，避免按钮与实际不同步
                    _isGlandPlacementMode = root.TryGetProperty("active", out var ga) && ga.ValueKind == JsonValueKind.True;
                    break;

                case "diagramExported":
                    var exportedJson = doc.RootElement.GetProperty("json").GetString() ?? "";
                    _exportTcs?.TrySetResult(exportedJson);
                    break;

                // 前端快捷键请求：Ctrl+S 保存 / Ctrl+O 打开 / Ctrl+N 新建图纸
                case "requestSave":
                    var saveTask = ExecuteSaveAsync();
                    break;

                case "requestOpen":
                    var openTask = ExecuteLoadAsync();
                    break;

                case "requestNew":
                    ExecuteNewTab();
                    break;

                case "danglingReport":
                    _danglingTcs?.TrySetResult(doc.RootElement.GetProperty("report").GetRawText());
                    break;
                case "jsError":
                    var msg = doc.RootElement.GetProperty("message").GetString();
                    StatusText = $"[前端错误] {msg}";
                    LogService.Instance.AddLog("ElectricalDesignView", StatusText, "error");

                    break;

                case "terminalSelected":
                    HandleTerminalSelected(doc.RootElement);
                    break;

                case "plcModuleSelected":
                    HandlePlcModuleSelected(doc.RootElement);
                    break;

                case "edgeSelected":
                    HandleEdgeSelected(doc.RootElement);
                    break;

                case "selectionCleared":
                    SelectedComponent = new SelectedComponentInfo();
                    break;

                // ★ 画布内容发生变化（前端 X6 cell:added/removed/change:* 节流上报）→ 打上「*」修改标记
                case "diagramChanged":
                    // 程序化加载/还原期间的变更不算用户改动（见 _dirtySuppressUntil 注释）
                    if (DateTime.Now < _dirtySuppressUntil) break;
                    if (_currentTab != null && OpenTabs.Contains(_currentTab) && !_currentTab.IsDirty)
                    {
                        _currentTab.IsDirty = true;
                    }
                    break;

                case "statusNotice":
                    msg = doc.RootElement.GetProperty("message").GetString();
                    StatusText = msg ?? "就绪";
                    break;

                // ★ 状态栏坐标：画布光标逻辑坐标 + 悬停节点坐标（100ms 节流回传）
                case "canvasPointer":
                    {
                        var px = root.TryGetProperty("x", out var xEl) ? xEl.GetInt32() : 0;
                        var py = root.TryGetProperty("y", out var yEl) ? yEl.GetInt32() : 0;
                        if (root.TryGetProperty("node", out var nodeEl) && nodeEl.ValueKind == JsonValueKind.Object)
                        {
                            var nl = nodeEl.TryGetProperty("label", out var lEl) ? lEl.GetString() : "";
                            var nx = nodeEl.TryGetProperty("x", out var nxEl) ? nxEl.GetInt32() : 0;
                            var ny = nodeEl.TryGetProperty("y", out var nyEl) ? nyEl.GetInt32() : 0;
                            var nw = nodeEl.TryGetProperty("w", out var nwEl) ? nwEl.GetInt32() : 0;
                            var nh = nodeEl.TryGetProperty("h", out var nhEl) ? nhEl.GetInt32() : 0;
                            PointerInfoText = $"X: {px}  Y: {py}   ｜  {nl}  ({nx}, {ny})  {nw}×{nh}";
                        }
                        else
                        {
                            PointerInfoText = $"X: {px}  Y: {py}";
                        }
                        break;
                    }

                // 前端 Ctrl+L 切换导线标签拖动后，回传状态保持 Ribbon 开关同步
                case "wireLabelDragChanged":
                    if (root.TryGetProperty("enabled", out var wlEnabled))
                    {
                        IsWireLabelDraggable = wlEnabled.ValueKind == JsonValueKind.True;
                    }
                    if (root.TryGetProperty("message", out var wlMsg))
                    {
                        StatusText = wlMsg.GetString() ?? StatusText;
                    }
                    break;

                // 导线走线模式变化（Ribbon 切换 / 前端动作）→ 同步开关状态
                case "wireRoutingModeChanged":
                    if (root.TryGetProperty("mode", out var wrMode))
                    {
                        IsWireFreeRouting = string.Equals(wrMode.GetString(), "normal",
                            StringComparison.OrdinalIgnoreCase);
                    }
                    if (root.TryGetProperty("message", out var wrMsg))
                    {
                        StatusText = wrMsg.GetString() ?? StatusText;
                    }
                    break;

                // 端子电位变化 → 同步下拉框
                case "terminalPotentialChanged":
                    if (root.TryGetProperty("potential", out var tpKey))
                    {
                        SyncSelectedTerminalPotential(tpKey.GetString());
                    }
                    if (root.TryGetProperty("message", out var tpMsg))
                    {
                        StatusText = tpMsg.GetString() ?? StatusText;
                    }
                    break;

                case "diagramPngExported":
                    if (root.TryGetProperty("dataUri", out var uriProp))
                    {
                        _exportPngTcs?.TrySetResult(uriProp.GetString() ?? "");
                    }
                    else
                    {
                        _exportPngTcs?.TrySetResult("");
                    }
                    break;

                case "diagramSvgExported":
                    if (root.TryGetProperty("svg", out var svgProp))
                    {
                        _exportSvgTcs?.TrySetResult(svgProp.GetString() ?? "");
                    }
                    else
                    {
                        _exportSvgTcs?.TrySetResult("");
                    }
                    break;

                case "textLayoutChanged":
                    var cellId = root.GetProperty("id").GetString();
                    var tType = root.GetProperty("targetType").GetString();
                    var newX = root.GetProperty("x").GetDouble();
                    var newY = root.GetProperty("y").GetDouble();

                    if (SelectedComponent.Id == cellId)
                    {
                        if (tType == "label")
                        {
                            SelectedComponent.LabelX = newX;
                            SelectedComponent.LabelY = newY;
                        }
                        else if (tType == "spec")
                        {
                            SelectedComponent.SpecX = newX;
                            SelectedComponent.SpecY = newY;
                        }
                    }
                    break;

                case "sheetFrameSelected":
                    IsFrameSelected = true;
                    SelectedComponent = new SelectedComponentInfo(); // 清理普通元件属性面板

                    if (root.TryGetProperty("titleBlock", out var tb))
                    {
                        TbCompany = tb.TryGetProperty("company", out var c) ? c.GetString() ?? "" : "";
                        TbDesign = tb.TryGetProperty("design", out var d) ? d.GetString() ?? "" : "";
                        TbCheck = tb.TryGetProperty("check", out var ck) ? ck.GetString() ?? "" : "";
                        TbAudit = tb.TryGetProperty("audit", out var a) ? a.GetString() ?? "" : "";
                        TbMainTitle = tb.TryGetProperty("mainTitle", out var mt) ? mt.GetString() ?? "" : "";
                        TbSubTitle = tb.TryGetProperty("subTitle", out var st) ? st.GetString() ?? "" : "";
                        TbDocNo = tb.TryGetProperty("docNo", out var dn) ? dn.GetString() ?? "" : "";
                        TbProjNo = tb.TryGetProperty("projNo", out var pn) ? pn.GetString() ?? "" : "";
                        TbDate = tb.TryGetProperty("date", out var da) ? da.GetString() ?? "" : "";
                    }
                    break;

                case "zoomChanged":
                    if (root.TryGetProperty("zoom", out var zEl))
                    {
                        CurrentZoomPercent = zEl.GetInt32();
                        // ★ 静默同步下拉框（不重复触发事件）。
                        //   只有"能在 ItemsSource 里解析到"的百分比才能赋给 SelectedItem，
                        //   否则 SelectedItem 会变成 null（下拉框空白），双向绑定再把 null
                        //   写回属性 → 又走一次 HandleZoomOptionChangedAsync，形成缩放回环。
                        //   settled=true 表示这是"适配窗口 / 宿主指定"得到的稳定倍率，
                        //   把它插进列表就能正常显示；滚轮微调产生的中间值不插（列表会被刷爆）。
                        var settled = root.TryGetProperty("settled", out var sEl) && sEl.ValueKind == JsonValueKind.True;
                        var preset = $"{CurrentZoomPercent}%";
                        _syncingZoomFromWeb = true;
                        try
                        {
                            if (settled && !ZoomLevelOptions.Contains(preset)) InsertZoomOption(preset);
                            _selectedZoomOption = ZoomLevelOptions.Contains(preset) ? preset : null;
                            RaisePropertyChanged(nameof(SelectedZoomOption));
                        }
                        finally { _syncingZoomFromWeb = false; }
                    }
                    break;

                case "gridSizeChanged":
                    if (root.TryGetProperty("size", out var gEl))
                    {
                        // 前端回执真实步长 → 静默回写，让 5/10/20 按钮高亮永远与画布一致
                        _suppressGridPush = true;
                        try { CurrentGridSize = gEl.GetInt32(); }
                        finally { _suppressGridPush = false; }
                    }
                    break;

                case "openTerminalManager":
                    // 响应右键直接呼出端子排编辑器！
                    _ = ExecuteOpenTerminalEditorAsync();
                    break;
                case "openPlcManager":
                    // 右键菜单 → PLC 管理
                    _ = ExecuteOpenPlcManagerAsync();
                    break;
                case "openPlcComm":
                    // 右键菜单 → PLC 通讯面板（运行时：连接/映射/仿真/诊断）
                    OpenPlcCommDialog();
                    break;
                case "switchGates":
                    {
                        // ★ 2026-10-27：画布分闸/合闸即时上报门控（不必先保存图纸）。
                        //   存内存表，随每次 loadDiagram 下发，保证别页也失电。
                        var sgId = root.TryGetProperty("id", out var gidEl) ? (gidEl.GetString() ?? "") : "";
                        var sgClosed = root.TryGetProperty("closed", out var gclEl) && gclEl.ValueKind == JsonValueKind.True;
                        var gList = new List<string>();
                        if (root.TryGetProperty("gates", out var gArr) && gArr.ValueKind == JsonValueKind.Array)
                        {
                            foreach (var g in gArr.EnumerateArray())
                            {
                                var gs = g.GetString();
                                if (!string.IsNullOrWhiteSpace(gs)) gList.Add(gs.Trim().ToUpperInvariant());
                            }
                        }
                        if (sgId.Length > 0)
                        {
                            _uiSwitchStates[sgId] = sgClosed;      // ★ 画布实时状态优先于图纸 JSON
                            if (sgClosed) _uiSwitchGates.Remove(sgId);
                            else _uiSwitchGates[sgId] = gList;
                        }
                        DiagLog($"[PlcGate] 画布上报 {sgId} closed={sgClosed} gates=[{string.Join(",", gList)}] 累计 {_uiSwitchGates.Count} 个分闸开关");
                        _ = PushSupplyGroupsAsync();
                    }
                    break;

                case "plcSignalWrite":
                    // ★ 2026-10-25 报障③：画布上的按钮/断路器状态写回 PLC（点动语义）
                    //   闭环：写位 → PLC 程序重算运行位 → 轮询回推 → 画布重绘
                    _ = WriteSignalToPlcAsync(root);
                    break;
                case "openComponentPanel":
                    // 右键菜单 → 打开左侧元件库
                    if (!IsComponentOpen)
                        ComponentWidth = new GridLength(_lastComponentWidth);
                    break;
                case "openPropertyPanel":
                    // 右键菜单 → 打开右侧属性面板
                    if (!IsPropertyOpen)
                        PropertyWidth = new GridLength(_lastPropertyWidth);
                    break;
                // 双击打开属性对话框：
                case "openDevicePropertiesDialog":
                    // ★ 防崩溃铁律（同 HandleComponentPlacedAsync）：
                    //   本 case 身处 WebView2 的 WebMessageReceived 回调（消息泵内部），
                    //   在这里同步 ShowDialog() 会启动嵌套消息泵、与 WebView2 消息循环重入 → 程序崩溃。
                    //   正确做法：回调内只同步取出字符串数据（root 随回调返回即被释放），
                    //   随后 BeginInvoke 切到 UI 队列（Background 优先级）再开窗，回调立即返回。
                    var dcDevId = root.GetProperty("id").GetString() ?? "";
                    var dcDisplayTag = root.TryGetProperty("displayTag", out var dct) ? dct.GetString() ?? "-KM1" : "-KM1";
                    var dcFullTag = root.TryGetProperty("fullTag", out var dcf) ? dcf.GetString() ?? "=2+4-KM1" : "=2+4-KM1";
                    var dcFuncText = root.TryGetProperty("functionText", out var dcn) ? dcn.GetString() ?? "" : "";
                    var dcSymbolType = root.TryGetProperty("symbolType", out var dst) ? dst.GetString() ?? "" : "";
                    // ★★ 2026-10-28：结构三元组优先于 fullTag 文本反解（修「位置代号读到旧值」）
                    var dcHighLevel = root.TryGetProperty("higherLevel", out var dh) ? dh.GetString() ?? "" : "";
                    var dcLocation = root.TryGetProperty("location", out var dl) ? dl.GetString() ?? "" : "";
                    var dcDocType = root.TryGetProperty("docType", out var dd) ? dd.GetString() ?? "" : "";

                    var dcDispatcher = Application.Current?.Dispatcher;
                    if (dcDispatcher != null && !dcDispatcher.CheckAccess())
                    {
                        dcDispatcher.BeginInvoke(
                            new Action(() => _ = ShowDevicePropertiesDialogAsync(dcDevId, dcDisplayTag, dcFullTag, dcFuncText, dcSymbolType,
                                dcHighLevel, dcLocation, dcDocType)),
                            System.Windows.Threading.DispatcherPriority.Background);
                    }
                    else
                    {
                        // 已在 UI 线程：仍走派发路径，确保 WebView2 回调先返回再开窗
                        _ = ShowDevicePropertiesDialogAsync(dcDevId, dcDisplayTag, dcFullTag, dcFuncText, dcSymbolType,
                            dcHighLevel, dcLocation, dcDocType);
                    }
                    break;

                // ★ 关联参考点击跳转（前端 16.crossref.js __installCrossRefClickToJump 发射）。
                //   payload: { pageIndex, column, token, label, fromPageId }。
                //   ★ 同 openDevicePropertiesDialog：身处 WebView2 消息回调，只同步取数据，
                //     随后 BeginInvoke 切 UI 队列再执行切页+定位，回调立即返回（禁同步弹窗/导航）。
                case "navigateToCrossReference":
                    var jumpPageIndex = root.TryGetProperty("pageIndex", out var jpEl) && jpEl.TryGetInt32(out var jpVal) ? jpVal : -1;
                    var jumpColumn = root.TryGetProperty("column", out var jcEl) ? jcEl.GetString() ?? "" : "";
                    var jumpToken = root.TryGetProperty("token", out var jtEl) ? jtEl.GetString() ?? "" : "";
                    var jumpLabel = root.TryGetProperty("label", out var jlEl) ? jlEl.GetString() ?? "" : "";

                    var jumpDispatcher = Application.Current?.Dispatcher;
                    if (jumpDispatcher != null && !jumpDispatcher.CheckAccess())
                    {
                        jumpDispatcher.BeginInvoke(
                            new Action(() => _ = JumpToCrossReferenceAsync(jumpPageIndex, jumpColumn, jumpToken, jumpLabel)),
                            System.Windows.Threading.DispatcherPriority.Background);
                    }
                    else
                    {
                        _ = JumpToCrossReferenceAsync(jumpPageIndex, jumpColumn, jumpToken, jumpLabel);
                    }
                    break;

            }
        }
        catch (Exception ex)
        {
            LogService.Instance.AddLog("ElectricalDesignView", $"解析前端消息异常: {ex.Message}", "error");
        }
    }

    /// <summary>
    /// ★★ 统一入口（需求 1）：放置元件与双击元件**共用同一个窗口** DevicePropertiesDialog，
    ///    也共用同一套 DialogParameters 与同一套回写通道（ApplyDevicePropertiesFromDialogAsync）。
    ///    两者唯一差别只有 placementMode（决定是否显示「此后不再弹窗」）。
    /// ★ 防崩溃：只允许在 UI 线程、且已脱离 WebView2 WebMessageReceived 回调后调用；
    ///   绝不能用 ShowDialog()——嵌套消息循环会阻断 WebView2 通信，1~2 分钟后
    ///   EmbeddedBrowserWebView.dll 看门狗杀进程（0x80000003 崩溃，用户实锤）。
    /// </summary>
    private Task ShowDevicePropertiesCoreAsync(SelectedComponentInfo canvasInfo, string symbolName, bool placementMode)
    {
        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            // ★ 2026-10-27 用户要求「=高层 +位置 &文档类型 -位号 严格关联」：
            //   文档类型是**页级**结构（DiagramTabItem.DocType），元件继承所在页 ⇒ 开窗前补进实例。
            if (string.IsNullOrWhiteSpace(canvasInfo.DocType))
                canvasInfo.DocType = _currentTab?.DocType ?? "";
            // ★★ 2026-10-28 用户要求「图元结构应等于所在页」：
            //   新放置的图元 data.higherLevel/location 是空的（放置时不写），
            //   开窗若照实显示空值，用户会以为"这个元件没有结构"，
            //   保存时又原样写回空 —— 于是永远与页级脱钩。
            //   这里补齐与 DocType 同款兜底：空则继承当前页，非空（用户显式设过）则保留。
            if (string.IsNullOrWhiteSpace(canvasInfo.HigherLevelFunction))
                canvasInfo.HigherLevelFunction = _currentTab?.HigherLevel ?? "";
            if (string.IsNullOrWhiteSpace(canvasInfo.MountingLocation))
                canvasInfo.MountingLocation = _currentTab?.Location ?? "";

            var devModel = new DeviceFullPropertyModel
            {
                Id = canvasInfo.Id,
                DisplayTag = canvasInfo.Name.StartsWith("-") ? canvasInfo.Name : "-" + canvasInfo.Name,
                FullDeviceTag = canvasInfo.FullDeviceTag,
                FunctionText = canvasInfo.FunctionText,
                HigherLevel = canvasInfo.HigherLevelFunction,
                Location = canvasInfo.MountingLocation
            };

            // ★★ 「符号数据/功能数据」Tab 真实数据（用户实锤"除了变量其他全是假数据"）：
            //   旧实现这里只填 6 个标识字段，符号库/编号/描述/类别/连接点数全是模型假默认值，
            //   XAML 又是硬编码文本 → 假数据钉死在界面上。现一律按画布实况推导：
            //     · 符号库   = 符号种类（schematic/graphic/system → IEC_symbol / IEC_graphic / IEC_system）
            //     · 编号名称 = SymbolType Id + 元件清单可读名
            //     · 描述     = 功能文本（用户真实填写）→ 兜底 模板名（分类）
            //     · 类别     = 图纸类型: 模板分类（EPLAN「电气工程: 线圈」同款口径）
            //     · 连接点数 = 真实端口数；连接点代号 = 真实端口名（用户在属性表改过则以它为准）
            //     · 主功能   = 属性表显式设置过则按它，否则默认勾选
            var symType = canvasInfo.SymbolType ?? "";
            var symName = canvasInfo.SymbolName ?? "";
            var symCategory = canvasInfo.Category ?? "";
            var symKind = string.IsNullOrWhiteSpace(symType) ? "" : ElectricalCatalog.ResolveKindOfType(symType);
            devModel.SymbolLibrary = symKind switch
            {
                ElectricalCatalog.KindGraphic => "IEC_graphic",
                ElectricalCatalog.KindSystem => "IEC_system",
                ElectricalCatalog.KindSchematic => "IEC_symbol",
                _ => ""
            };
            devModel.SymbolNumber = string.IsNullOrWhiteSpace(symType)
                ? ""
                : (string.IsNullOrWhiteSpace(symName) ? symType : symType + " / " + symName);
            devModel.SymbolDesc = !string.IsNullOrWhiteSpace(canvasInfo.FunctionText)
                ? canvasInfo.FunctionText
                : (string.IsNullOrWhiteSpace(symName)
                    ? ""
                    : (string.IsNullOrWhiteSpace(symCategory) ? symName : symName + "（" + symCategory + "）"));
            devModel.FunctionCategory = string.IsNullOrWhiteSpace(symKind)
                ? symCategory
                : (string.IsNullOrWhiteSpace(symCategory)
                    ? ElectricalCatalog.KindDisplayName(symKind)
                    : ElectricalCatalog.KindDisplayName(symKind) + ": " + symCategory);
            devModel.ConnectionCount = canvasInfo.Ports.Count;
            // ★ 2026-10-27 用户定版：「端口旁边的才是连接点代号」——
            //   唯一真源是端口标签（canvasInfo.Ports[i].Name，前端已按「上组全列 → 下组全列」
            //   排序下发，三相器件即 1¶3¶5¶2¶4¶6）。不再读 attributes["连接点代号"]
            //   （那是旧的第二真源，只会把值带进"描述"文字里）。
            devModel.ConnectionPoints = canvasInfo.Ports.Count > 0
                ? string.Join("¶", canvasInfo.Ports.Select(p => p.Name).Where(n => !string.IsNullOrWhiteSpace(n)))
                : "";
            var mainFuncAttr = canvasInfo.Attributes
                .FirstOrDefault(a => string.Equals(a.Key, "主功能", StringComparison.OrdinalIgnoreCase))?.Value;
            if (mainFuncAttr != null && bool.TryParse(mainFuncAttr, out var mainFuncValue))
                devModel.IsMainFunction = mainFuncValue;

            // ★ 部件分配表（BOM）落盘：开窗即回显画布实况部件（TryFillDisplayInfoFromCanvasAsync
            //   已把 cell.data.parts 回填到 canvasInfo.Parts）。空 = 尚未分配部件，
            //   由用户在对话框「部件」Tab 显式「＋ 新增部件」。
            foreach (var p in canvasInfo.Parts)
                devModel.Parts.Add(new ComponentPartRow
                {
                    PartNumber = p.PartNumber,
                    OrderNumber = p.OrderNumber,
                    Count = p.Count,
                    PartVariable = p.PartVariable,
                    UnitQty = p.UnitQty,
                    Manufacturer = p.Manufacturer,
                    Supplier = p.Supplier
                });

            var parameters = new DialogParameters
            {
                { "Model", devModel },
                { "SelectedComponent", canvasInfo },
                { "SymbolName", symbolName ?? "" },
                { "Host", this }
            };
            if (placementMode) parameters.Add("PlacementMode", true);
            // 控制箱（系统符号）：显示「控制箱」Tab（箱型 + 格兰头）；「尺寸」在「显示」Tab
            // ★ 2026-10-24：再加一道 SymbolType 兜底 —— 任何来源的 canvasInfo 只要符号是 Sys_* 就显示该 Tab
            var isSysSymbol = canvasInfo.IsSystemSymbol
                || (!string.IsNullOrWhiteSpace(canvasInfo.SymbolType)
                    && canvasInfo.SymbolType.StartsWith("Sys_", StringComparison.OrdinalIgnoreCase));
            if (isSysSymbol) parameters.Add("CabinetMode", true);

            // ★★ 2026-10-28 修「修改 QF0 设备标识符无法保存」：
            //   原为 `_ = ApplyDevicePropertiesFromDialogAsync(...)`（fire-and-forget），
            //   紧接着 finally 就 tcs.TrySetResult(...) —— 调用方在**下发还没跑完**时
            //   就认为"已保存"，随后切页/关工程/退出，落盘仍是旧值。
            //   改 await：等 updateCellStructure/属性/部件全部下发 + SaveActiveTabStateAsync 完成。
            _dialogService.Show("DevicePropertiesDialog", parameters, async r =>
            {
                try
                {
                    if (r.Result == ButtonResult.OK)
                    {
                        if (placementMode && r.Parameters.GetValue<bool>("SuppressNext"))
                        {
                            _suppressPlacementDialog = true;
                            IsPlacementDialogEnabled = false;
                        }
                        await ApplyDevicePropertiesFromDialogAsync(canvasInfo);
                        StatusText = $"已保存元件属性: {canvasInfo.Name}";
                        // ★ 设备导航树跟随：改了位号/结构代号会让树上的归属变化。
                        //   只在「设备」页签激活时重建（惰性），避免无谓开销。
                        if (ActiveNavTab == 1) await RebuildDeviceTreeFromCanvasAsync();
                    }
                }
                catch (Exception ex)
                {
                    LogService.Instance.AddLog("ElectricalDesignView", $"元件属性弹窗回调异常: {ex.Message}", "error");
                }
                finally
                {
                    tcs.TrySetResult(r.Result == ButtonResult.OK);
                }
            });
        }
        catch (Exception ex)
        {
            LogService.Instance.AddLog("ElectricalDesignView", $"元件属性弹窗异常: {ex.Message}", "error");
            tcs.TrySetResult(false);
        }
        return tcs.Task;
    }

    /// <summary>
    /// 双击元件 → 弹出「属性(元件): 常规设备」对话框（与放置共用同一窗口，见 ShowDevicePropertiesCoreAsync）。
    /// ★ 画布实况通道：优先复用右侧属性面板的同一实例（SelectedComponent），
    ///   拿不到时按 id/位号/结构代号构造等价的临时实例。
    /// </summary>
    private async Task ShowDevicePropertiesDialogAsync(string id, string displayTag, string fullTag, string functionText, string symbolType = "",
        string higherLevel = "", string location = "", string docType = "")
    {
        // 画布实况通道：把右侧属性面板的同一实例交给对话框（合并面板功能，需求3）。
        //   DisplayTag/FullDeviceTag 以 SelectedComponent 实况为准回显。
        var canvasInfo = SelectedComponent;
        if (canvasInfo == null || canvasInfo.Id != id || !canvasInfo.HasSelection)
        {
            canvasInfo = new SelectedComponentInfo
            {
                Id = id,
                Name = displayTag.TrimStart('-'),
                IsNodeSelected = true,
                SymbolType = symbolType,
                SymbolName = string.IsNullOrWhiteSpace(symbolType)
                    ? ""
                    : (ComponentTemplates.FirstOrDefault(t => t.Id == symbolType)?.Name ?? symbolType),
                // ★ 模板分类（真实数据）：「符号数据」Tab「类别」字段推导源
                Category = string.IsNullOrWhiteSpace(symbolType)
                    ? ""
                    : (ComponentTemplates.FirstOrDefault(t => t.Id == symbolType)?.Category ?? ""),
                // ★★ 2026-10-28：结构三元组优先于 fullTag 文本反解。
                //   旧实现只从 fullTag 里 ExtractStructureCode('=')/('+')，
                //   而前端旧实现传的 fullTag 是历史残留 data.fullDeviceTag（不再随
                //   data.higherLevel/location 更新）⇒ 面板永远显示旧的 +CAB1（用户报障
                //   "属性对话框修改保存无效"的真因之一）。现在前端按 data 实时拼并原样上报三元组。
                HigherLevelFunction = !string.IsNullOrWhiteSpace(higherLevel) ? higherLevel.Trim() : ExtractStructureCode(fullTag, '='),
                MountingLocation = !string.IsNullOrWhiteSpace(location) ? location.Trim() : ExtractStructureCode(fullTag, '+'),
                DocType = !string.IsNullOrWhiteSpace(docType) ? docType.Trim() : (_currentTab?.DocType ?? ""),
                FunctionText = functionText ?? ""
            };
        }

        // ★★ 2026-10-28 用户报「UI 会变，但打开属性弹窗完整结构标识符还是原来的 =2+CAB1-QF0」：
        //   上面的 if 只在 SelectedComponent **不存在**时才新建 —— 一旦右侧属性面板已经
        //   选中过该元件，双击打开对话框会**直接复用那个旧实例**，其 HigherLevelFunction /
        //   MountingLocation / FullDeviceTag 都是历史快照，前端刚上报的 fullTag/三元组被完全忽略。
        //   修复：无论新建还是复用，都用前端本次上报的结构三元组**刷新**（画布才是真源）。
        try
        {
            if (!string.IsNullOrWhiteSpace(higherLevel))
                canvasInfo.HigherLevelFunction = higherLevel.Trim();
            if (!string.IsNullOrWhiteSpace(location))
                canvasInfo.MountingLocation = location.Trim();
            if (!string.IsNullOrWhiteSpace(docType))
                canvasInfo.DocType = docType.Trim();
            // 三元组都空 ⇒ 退回从 fullTag 文本反解（保持兼容旧调用点）
            if (string.IsNullOrWhiteSpace(higherLevel) && string.IsNullOrWhiteSpace(location) && !string.IsNullOrWhiteSpace(fullTag))
            {
                canvasInfo.HigherLevelFunction = ExtractStructureCode(fullTag, '=');
                canvasInfo.MountingLocation = ExtractStructureCode(fullTag, '+');
            }
        }
        catch { /* 刷新失败不阻断开窗 */ }

        // ★ 开窗前拉一次画布实况：保证「显示」Tab 的 X/Y/字号/颜色/角度、以及「符号数据」
        //   Tab 的符号变量下拉，回显的都是图元真实状态（临时实例的默认值会误导用户）。
        await TryFillDisplayInfoFromCanvasAsync(canvasInfo);

        await ShowDevicePropertiesCoreAsync(canvasInfo, canvasInfo.SymbolName ?? "", placementMode: false);
    }

        // ════════ PLC 实时通电（P1 仿真）════════

        /// <summary>
        /// ★ 2026-10-25：把**所有映射的当前值**整体推给画布。
        /// 轮询只在"值变化"时发 OnSignalStateChanged，初始就成立的位（如运行位一直为 1）
        /// 永远不会推 —— 用户看到"PLC 面板 km1=1，但画布不激活"就是这个断层。
        /// 触发点：连接/断开后、以及每次切页加载完图纸后。
        /// </summary>
        private async Task PushPlcSnapshotAsync()
        {
            if (!IsCanvasReady) return;
            try
            {
                var snap = _plcService.Snapshot();
                if (snap.Count == 0) return;
                var payload = JsonSerializer.Serialize(
                    snap.Select(m => new { id = m.NodeId, active = m.CurrentValue }), _jsonoptions);
                await RunScriptAsync($"window.applyPlcSignals({payload});");
                DiagLog($"[PlcPush] 全量下发 {snap.Count} 个信号（connected={_plcService.IsConnected} sim={_plcService.IsSimulation}）");
            }
            catch (Exception ex)
            {
                DiagLog($"[PlcPush] 全量下发失败: {ex.GetType().Name}: {ex.Message}");
            }
        }

        /// <summary>
        /// ★ 2026-10-25：把服务里的映射整表写回**当前工程**并落盘。
        /// （用户要求：PLC 通讯面板配置可以保存，不用每次重新配置）
        /// ★★ 2026-10-28 用户定版升级：**连接参数 + 信号映射写在一起**，
        ///   存到与 .elecproj 平级的 &lt;工程名&gt;.plc；每个项目独立一份。
        ///   同时仍把映射回写 .elecproj 的 PlcMappings（旧读取路径兼容，
        ///   .plc 丢失时可从这里找回）。
        /// </summary>
        private void PersistPlcMappingsToActiveProject()
        {
            if (ActiveProject == null) return;
            try
            {
                var maps = _plcService.Snapshot()
                    .Select(m => new PlcMappingEntry { NodeId = m.NodeId, PortId = m.PortId, PlcAddress = m.PlcAddress })
                    .ToList();

                // ① <工程名>.plc —— 连接参数 + 映射，一文件（新真源）
                var path = GetPlcConfigPath(ActiveProject);
                if (!string.IsNullOrEmpty(path))
                {
                    var cfg = new PlcConnectionConfig
                    {
                        Version = 1,
                        Protocol = _plcService.LastConnection.Protocol,
                        IpAddress = _plcService.LastConnection.IpAddress,
                        Port = _plcService.LastConnection.Port,
                        Rack = _plcService.LastConnection.Rack,
                        Slot = _plcService.LastConnection.Slot,
                        CpuFamily = _plcService.LastConnection.CpuFamily,
                        ModbusUnitId = _plcService.LastConnection.ModbusUnitId,
                        PollIntervalMs = _plcService.LastConnection.PollIntervalMs,
                        // ★ 2026-11-03 协议标准化：通用参数表才是真源（老字段只是向后兼容镜像）
                        Parameters = new Dictionary<string, string>(_plcService.LastConnection.Parameters),
                        Mappings = maps
                    };
                    var dir = Path.GetDirectoryName(path);
                    if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                    var json = JsonSerializer.Serialize(cfg, new JsonSerializerOptions { WriteIndented = true });
                    File.WriteAllText(path, json, System.Text.Encoding.UTF8);
                    DiagLog($"[PlcCfg] 写入 {Path.GetFileName(path)}：{cfg.Protocol} {cfg.IpAddress}:{cfg.Port} 映射 {maps.Count} 条");
                }

                // ② 同步 .elecproj 的 PlcMappings（旧真源，保留兼容）
                ActiveProject.PlcMappings = maps;
                SaveCurrentWorkspaceToDisk();
                DiagLog($"[PlcMap] 已保存 {maps.Count} 条映射到工程 [{ActiveProject.ProjectName}]");
            }
            catch (Exception ex)
            {
                DiagLog($"[PlcMap] 保存失败: {ex.GetType().Name}: {ex.Message}");
            }
        }

        /// <summary>&lt;工程名&gt;.plc 的完整路径（与 .elecproj 平级）；工程名为空返回 ""。</summary>
        private static string GetPlcConfigPath(ElectricalProjectModel? project)
        {
            var name = (project?.ProjectName ?? "").Trim();
            if (name.Length == 0) return "";
            var dir = Path.Combine(Core.Services.DataRoot.Resolve(),
                "ElectricalProjects", name);
            return Path.Combine(dir, name + ".plc");
        }

        /// <summary>★ 运行模式切换 ⇒ 切回 UI 线程下发画布。</summary>
        private void OnPlcRunModeChanged(bool on)
        {
            var app = System.Windows.Application.Current;
            if (app == null) return;
            app.Dispatcher.BeginInvoke(new Action(async () =>
            {
                await PushRunModeAsync();
                if (!on)
                {
                    // 回到编辑模式：清掉通电着色后，把 PLC 在线标志也归零
                    await PushPlcLiveFlagAsync();
                }
            }));
        }

        /// <summary>★ 把运行/编辑模式下发给画布（window.setRunMode）。</summary>
        private async Task PushRunModeAsync()
        {
            if (!IsCanvasReady) return;
            try
            {
                await RunScriptAsync(
                    $"window.setRunMode && window.setRunMode({(_plcService.RunMode ? "true" : "false")});");
                DiagLog($"[PlcMode] 画布模式 → {(_plcService.RunMode ? "运行" : "编辑")}");
            }
            catch (Exception ex)
            {
                DiagLog($"[PlcMode] 下发失败: {ex.GetType().Name}: {ex.Message}");
            }
        }

        /// <summary>★ 映射变化（任意线程）⇒ 切回 UI 线程落盘。</summary>
        private void OnPlcMappingsChanged()
        {
            var app = System.Windows.Application.Current;
            if (app == null) return;
            app.Dispatcher.BeginInvoke(new Action(() =>
            {
                if (_plcMappingsSaveTimer == null)
                {
                    _plcMappingsSaveTimer = new System.Windows.Threading.DispatcherTimer
                    {
                        Interval = TimeSpan.FromMilliseconds(600)
                    };
                    _plcMappingsSaveTimer.Tick += (_, _) =>
                    {
                        _plcMappingsSaveTimer!.Stop();
                        PersistPlcMappingsToActiveProject();
                    };
                }
                _plcMappingsSaveTimer.Stop();
                _plcMappingsSaveTimer.Start();   // 节流：连续导入只落一次盘
            }));
        }

        /// <summary>
        /// ★ 2026-10-25（用户第 2 条）：告诉画布"PLC 是否在线"。
        /// 在线 ⇒ 运行态完全由 PLC 计算值决定（前端不自己锁存）；
        /// 离线 ⇒ 画布退化为手动仿真，按钮/合闸仍能演示通断。
        /// </summary>
        private async Task PushPlcLiveFlagAsync()
        {
            if (!IsCanvasReady) return;
            var live = _plcService.IsConnected || _plcService.IsSimulation;
            try
            {
                await RunScriptAsync(
                    $"window.__plcLive = {(live ? "true" : "false")};");
            }
            catch (Exception ex)
            {
                DiagLog($"[PlcLive] 下发失败: {ex.GetType().Name}: {ex.Message}");
            }
        }

        /// <summary>
        /// ★ 2026-10-26（用户报障①「QF0 分闸后 24V 分配与电机控制仍高亮」）：
        ///   画布只加载**单页**，JS 无法自己跨页知道"24V 由 L1/N 经开关电源产生"。
        ///   这里扫描工程内**全部页面**，把每个供电装置（开关电源/变压器）直连的电位名
        ///   作为一组下发 —— 任一路电位失效（总闸分闸）⇒ 同组电位全部失效 ⇒ 全站失电。
        /// </summary>
        /// <summary>
        /// ★★ 2026-10-28 用户报障「QF0 合闸后不高亮，切页回来才亮」的真因：
        ///   门控是从**图纸 JSON** 的 `data.closed` 反推的，而画布上刚点的合闸还没 flush 回 JSON
        ///   ⇒ 宿主仍按"分闸"算门控 ⇒ 下发 __hostGatedPots 把 L1/L2/L3 掐死 ⇒ 当场不亮；
        ///   切页时画布被 flush 进 JSON，再回来看就正常了。
        ///   正解：以**画布实时上报**（switchGates 消息）为准，覆盖 JSON 里的旧值。
        /// </summary>
        private readonly Dictionary<string, bool> _uiSwitchStates = new(StringComparer.Ordinal);

        private async Task PushSupplyGroupsAsync()
        {
            if (!IsCanvasReady) return;
            var proj = ActiveProject;
            if (proj == null) return;
            try
            {
                var groups = new List<List<string>>();
                var seenKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                // ★ 2026-10-26：同时收集"已定义电位名"（电位定义点/母线）—— 前端判断路器进/出线要用
                var definedPots = new List<string>();
                var definedSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var gatedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);   // 未合闸断路器下游的电位名
                foreach (var pg in proj.Pages)
                {
                    var raw = pg?.JsonContent;
                    if (string.IsNullOrWhiteSpace(raw)) continue;
                    JsonDocument doc;
                    try { doc = JsonDocument.Parse(raw); } catch { continue; }
                    using (doc)
                    {
                        if (!doc.RootElement.TryGetProperty("cells", out var cells)
                            || cells.ValueKind != JsonValueKind.Array) continue;

                        var typeOf = new Dictionary<string, string>(StringComparer.Ordinal);
                        var labelOf = new Dictionary<string, string>(StringComparer.Ordinal);
                        var closedOf = new Dictionary<string, bool>(StringComparer.Ordinal);   // 断路器合闸状态
                        var pairs = new List<(string S, string T)>();
                        foreach (var c in cells.EnumerateArray())
                        {
                            if (c.ValueKind != JsonValueKind.Object) continue;
                            var cid = c.TryGetProperty("id", out var idEl) ? (idEl.GetString() ?? "") : "";
                            if (cid.Length == 0) continue;
                            var st = ""; var lb = "";
                            if (c.TryGetProperty("data", out var d) && d.ValueKind == JsonValueKind.Object)
                            {
                                if (d.TryGetProperty("symbolType", out var s2)) st = s2.GetString() ?? "";
                                if (d.TryGetProperty("label", out var l2)) lb = l2.GetString() ?? "";
                                if (d.TryGetProperty("closed", out var cl2)) closedOf[cid] = cl2.ValueKind == JsonValueKind.True;
                            }
                            typeOf[cid] = st; labelOf[cid] = lb;
                            if (Regex.IsMatch(st, "Potential_(Definition|Connection)_Point|Busbar", RegexOptions.IgnoreCase)
                                && !Regex.IsMatch(st, "Connection_Point", RegexOptions.IgnoreCase))
                            {
                                var plb = lb.Trim().ToUpperInvariant();
                                if (plb.Length > 0 && !Regex.IsMatch(plb, "PE|地|EARTH") && definedSet.Add(plb))
                                    definedPots.Add(plb);
                            }
                            if (c.TryGetProperty("source", out var srcEl) && srcEl.ValueKind == JsonValueKind.Object
                                && c.TryGetProperty("target", out var tgtEl) && tgtEl.ValueKind == JsonValueKind.Object)
                            {
                                var s3 = srcEl.TryGetProperty("cell", out var sc) ? (sc.GetString() ?? "") : "";
                                var t3 = tgtEl.TryGetProperty("cell", out var tc) ? (tc.GetString() ?? "") : "";
                                if (s3.Length > 0 && t3.Length > 0) pairs.Add((s3, t3));
                            }
                        }

                        // ★ 画布实时开关状态覆盖图纸 JSON（刚点合闸时 JSON 还是旧值）
                        foreach (var kvS in _uiSwitchStates) closedOf[kvS.Key] = kvS.Value;

                        // ★ 2026-10-27：未合闸断路器 3 跳内的电位名 —— 跨页门控（铁律 65 补强）。
                        //   前端只在"点击分闸那一刻"记得门控，重载/换页后丢失；宿主有全工程数据，
                        //   每次加载图纸都重算下发，保证第 8/9 页不会因看不到 QF0 而误判有电。
                        var adj = new Dictionary<string, List<string>>(StringComparer.Ordinal);
                        foreach (var (s3, t3) in pairs)
                        {
                            if (!adj.TryGetValue(s3, out var l3)) adj[s3] = l3 = new List<string>();
                            l3.Add(t3);
                            if (!adj.TryGetValue(t3, out var l4)) adj[t3] = l4 = new List<string>();
                            l4.Add(s3);
                        }
                        foreach (var kv in typeOf)
                        {
                            if (!Regex.IsMatch(kv.Value, "Breaker|QF_|QS_|Fuse", RegexOptions.IgnoreCase)) continue;
                            // ★ 没有 closed 字段 = 图纸默认画在合闸位置（与前端同口径），不再误判成分闸
                            if (!closedOf.TryGetValue(kv.Key, out var isClosed) || isClosed) continue;
                            var seen = new HashSet<string>(StringComparer.Ordinal) { kv.Key };
                            var frontier = new List<string> { kv.Key };
                            for (int hop = 0; hop < 3 && frontier.Count > 0; hop++)
                            {
                                var next = new List<string>();
                                foreach (var cur in frontier)
                                {
                                    if (!adj.TryGetValue(cur, out var nb)) continue;
                                    foreach (var o in nb)
                                    {
                                        if (!seen.Add(o)) continue;
                                        if (!typeOf.TryGetValue(o, out var ot)) continue;
                                        if (Regex.IsMatch(ot, "Potential_(Definition|Connection)_Point|Busbar|InterruptionPoint", RegexOptions.IgnoreCase))
                                        {
                                            var olb = (labelOf.TryGetValue(o, out var l5) ? l5 : "").Trim().ToUpperInvariant();
                                            if (olb.Length > 0 && !Regex.IsMatch(olb, "PE|地|EARTH")
                                                && gatedNames.Add(olb))
                                                DiagLog($"[PlcGate] {kv.Key}({(labelOf.TryGetValue(kv.Key, out var bq) ? bq : "?")}) 分闸 ⇒ 门控 {olb}");
                                        }
                                        next.Add(o);
                                    }
                                }
                                frontier = next;
                            }
                        }

                        foreach (var kv in typeOf)
                        {
                            if (!Regex.IsMatch(kv.Value, "PowerSupply|PSU|Transformer|SMPS|Power_Module",
                                    RegexOptions.IgnoreCase)) continue;
                            // ★★ 2026-10-28 用户报障「QF0 分闸后页8 开关电源两端导线仍亮 / 页9 的 24V
                            //   仍从中断点送过来」：分组只看了供电装置的**直接邻居（1 跳）**，
                            //   而现场画法是 `电源 → 导线 → 拐点/端子 → 中断点`（2~3 跳）
                            //   ⇒ pots 不足 2 个 ⇒ 不出组 ⇒ 电源链闭合失效 ⇒ +24V 永远当电源种子。
                            //   改成最多 3 跳的受限 BFS：只穿过"永远导体"，电位标记只收不走，
                            //   控制元件（开关/按钮/负载/热继/接触器）不穿。
                            var pots = new List<string>();
                            var seenS = new HashSet<string>(StringComparer.Ordinal) { kv.Key };
                            var frontierS = new List<string> { kv.Key };
                            for (int hopS = 0; hopS < 3 && frontierS.Count > 0; hopS++)
                            {
                                var nextS = new List<string>();
                                foreach (var curS in frontierS)
                                {
                                    if (!adj.TryGetValue(curS, out var nbS)) continue;
                                    foreach (var o in nbS)
                                    {
                                        if (!seenS.Add(o)) continue;
                                        if (!typeOf.TryGetValue(o, out var ot)) continue;
                                        if (Regex.IsMatch(ot, "Potential_(Definition|Connection)_Point|Busbar|InterruptionPoint",
                                                RegexOptions.IgnoreCase))
                                        {
                                            var olb = (labelOf.TryGetValue(o, out var lb3) ? lb3 : "").Trim().ToUpperInvariant();
                                            if (olb.Length > 0 && !Regex.IsMatch(olb, "PE|地|EARTH") && !pots.Contains(olb))
                                                pots.Add(olb);
                                            continue;                     // 电位标记：只收不走
                                        }
                                        if (Regex.IsMatch(ot, "Button_|Motor|Coil|Lamp|Light|HL_|FR_|ThermalRelay|KM_|KA_|Contactor|Relay|Breaker|QF_|QS_|Fuse",
                                                RegexOptions.IgnoreCase))
                                            continue;                     // 控制元件：不穿
                                        nextS.Add(o);
                                    }
                                }
                                frontierS = nextS;
                            }
                            if (pots.Count < 2) continue;
                            var key = string.Join("|", pots.OrderBy(x => x, StringComparer.OrdinalIgnoreCase));
                            if (!seenKeys.Add(key)) continue;
                            groups.Add(pots);
                        }
                    }
                }

                if (groups.Count == 0 && definedPots.Count == 0) return;
                var payload = JsonSerializer.Serialize(groups, _jsonoptions);
                var payloadPots = JsonSerializer.Serialize(definedPots, _jsonoptions);
                await RunScriptAsync(
                    $"window.__applySupplyGroups && window.__applySupplyGroups({payload}, {payloadPots});");
                foreach (var kv2 in _uiSwitchGates)
                    foreach (var g2 in kv2.Value) gatedNames.Add(g2);
                var payloadGated = JsonSerializer.Serialize(gatedNames.ToList(), _jsonoptions);
                await RunScriptAsync(
                    $"window.__applyGatedPots && window.__applyGatedPots({payloadGated});");
                DiagLog($"[PlcPower] 电源链分组 {groups.Count} 组 / 已定义电位 {definedPots.Count} 个 / 跨页门控 {gatedNames.Count} 项 [{string.Join(",", gatedNames)}]");
            }
            catch (Exception ex)
            {
                DiagLog($"[PlcPower] 电源链分组失败: {ex.GetType().Name}: {ex.Message}");
            }
        }

        /// <summary>
        /// ★ 从工程加载映射（切工程 / 打开工程时），整表替换。
        /// ★★ 2026-10-28：优先读 &lt;工程名&gt;.plc（连接参数 + 映射，新真源）；
        ///   没有 .plc 才回退到 .elecproj 的 PlcMappings（首次迁移路径）。
        ///   连接参数一并回填到 _plcService.LastConnection，供 PLC 面板预填。
        /// </summary>
        private void LoadPlcMappingsFromProject(ElectricalProjectModel? project)
        {
            try
            {
                PlcConnectionConfig? cfg = null;
                var path = GetPlcConfigPath(project);
                if (!string.IsNullOrEmpty(path) && File.Exists(path))
                {
                    try
                    {
                        cfg = JsonSerializer.Deserialize<PlcConnectionConfig>(File.ReadAllText(path));
                        DiagLog($"[PlcCfg] 读取 {Path.GetFileName(path)}");
                    }
                    catch (Exception ex)
                    {
                        DiagLog($"[PlcCfg] 解析失败 {Path.GetFileName(path)}: {ex.GetType().Name}: {ex.Message}");
                    }
                }

                // 连接参数回填（面板打开时直接预填，不用重填）；
                // 先回填再载映射，协议鉴别器才认得当前写法、能做地址体检。
                _plcService.ApplySavedConnection(cfg);

                // 映射：.plc 优先；否则用 .elecproj 里的（首次迁移）
                var source = cfg?.Mappings ?? (project?.PlcMappings ?? new List<PlcMappingEntry>());
                var items = source
                    .Where(m => !string.IsNullOrWhiteSpace(m.NodeId) && !string.IsNullOrWhiteSpace(m.PlcAddress))
                    .Select(m => (m.NodeId, m.PortId, m.PlcAddress))
                    .ToList();
                _plcService.ReplaceMappings(items);
                DiagLog($"[PlcMap] 已从工程 [{project?.ProjectName ?? "-"}] 载入 {items.Count} 条映射（来源 {(cfg != null ? ".plc" : ".elecproj")}）");
            }
            catch (Exception ex)
            {
                DiagLog($"[PlcMap] 载入失败: {ex.GetType().Name}: {ex.Message}");
            }
        }

        /// <summary>
        /// ★ 2026-10-25（用户第 1 条）：**PLC 输入必须反映开关的实际状态** ——
        /// 图纸加载完 / PLC 连上后，把画布上每个已映射的按钮/断路器当前状态写一遍，
        /// 让"默认松开"的按钮在 PLC 里就是 0（常开）/ 1（常闭），不必等用户点一次才对齐。
        /// </summary>
        private async Task SyncInputsFromCanvasAsync()
        {
            if (!IsCanvasReady) return;
            if (!_plcService.IsConnected && !_plcService.IsSimulation) return;
            try
            {
                var ids = _plcService.Snapshot().Select(m => m.NodeId).Where(s => !string.IsNullOrWhiteSpace(s)).ToList();
                if (ids.Count == 0) return;
                var raw = await RunScriptAsync(
                    $"JSON.stringify(window.__getSwitchStates ? window.__getSwitchStates({JsonSerializer.Serialize(ids)}) : {{}})");
                var json = JsonNode.Parse(string.IsNullOrWhiteSpace(raw) ? "{}" : JsonSerializer.Deserialize<string>(raw) ?? "{}");
                if (json == null) return;
                int pushed = 0;
                foreach (var kv in json.AsObject())
                {
                    if (kv.Value == null) continue;
                    var v = kv.Value.GetValueKind();
                    if (v != JsonValueKind.True && v != JsonValueKind.False) continue;   // 非开关类（线圈/电机）不下发
                    await _plcService.ForceWriteSignalAsync(kv.Key, v == JsonValueKind.True);
                    pushed++;
                }
                DiagLog($"[PlcInput] 已按画布开关状态同步 {pushed} 个输入位");
            }
            catch (Exception ex)
            {
                DiagLog($"[PlcInput] 输入同步失败: {ex.GetType().Name}: {ex.Message}");
            }
        }

        /// <summary>连接状态变化 ⇒ 切回 UI 线程做一次全量下发。</summary>
        private void OnPlcConnectionChanged()
        {
            var app = System.Windows.Application.Current;
            if (app == null) return;
            app.Dispatcher.BeginInvoke(new Action(async () =>
            {
                await PushPlcLiveFlagAsync();
                // ★ 2026-10-25（用户第 2 条）：**断开后必须取消高亮**
                if (!_plcService.IsConnected && !_plcService.IsSimulation)
                {
                    try
                    {
                        if (IsCanvasReady)
                            await RunScriptAsync("window.clearLiveStates && window.clearLiveStates();");
                    }
                    catch (Exception ex) { DiagLog($"[PlcLive] 清除高亮失败: {ex.Message}"); }
                    return;
                }
                // 先让 PLC 的输入反映画布实际开关状态，再按 PLC 真值铺一遍输出
                await SyncInputsFromCanvasAsync();
                await PushPlcSnapshotAsync();
            }));
        }

        /// <summary>
        /// ★ UI → PLC 写回（2026-10-25 报障③「按钮合分闸状态没同步到 PLC」）。
        /// 前端在按钮按下/松开、断路器合/分闸时发 {type:"plcSignalWrite", id, active}；
        /// 这里转成 ForceWriteSignalAsync（按映射表找地址写真机位）。
        /// 闭环：写位 → PLC 程序重算运行位 → 轮询回推 → applyPlcSignals 按真实值重绘。
        /// </summary>
        private async Task WriteSignalToPlcAsync(JsonElement root)
        {
            try
            {
                var id = root.TryGetProperty("id", out var idEl) ? idEl.GetString() : null;
                if (string.IsNullOrWhiteSpace(id)) return;
                var cellId = root.TryGetProperty("cellId", out var cEl) ? cEl.GetString() : null;
                var active = root.TryGetProperty("active", out var aEl) && aEl.ValueKind == JsonValueKind.True;

                // ★ 没有映射的元件（如未导入映射的 qf1）直接跳过：以前会调 ForceWriteSignalAsync
                //   把 LastError 写成"写位失败：没有 PLC 映射"，而该错误会一直挂在下一次心跳上
                //   （诊断日志里每 5s 一条，误导排查）。这里提前判断，只留一行 diag。
                // ★★★ 2026-10-28：**按通道容错解析**（前端已把 id 换成「设备标识符.连接点代号」，
                //   这里再兜一层剥前缀/后缀唯一匹配），旧实现直接 ContainsKey(元件id) ⇒
                //   日志 `[PlcWrite] SKIP no mapping: sb1=True`，画布点按钮 PLC 毫无反应。
                if (!_plcService.TryResolveMapping(id, out var resolved, out var mp) || mp == null)
                {
                    DiagLog($"[PlcWrite] SKIP no mapping: {id}={active} (cell={cellId ?? "-"})");
                    return;
                }
                id = resolved;

                if (!_plcService.IsConnected && !_plcService.IsSimulation)
                {
                    // 未连接/未仿真时明确留痕，避免"点了没反应"却查不到原因
                    LogService.Instance.AddLog("ElectricalDesignView",
                        $"PLC 写位跳过：未连接（{id} → {(active ? 1 : 0)}）", "warning");
                    DiagLog($"[PlcWrite] SKIP not connected: {id}={active}");
                    return;
                }

                // ★ 2026-10-25：写出**解析后的 PLC 地址**（用户问"是不是通讯延迟/写错位"）——
                //   日志里能直接看到"哪个元件写到了哪个位"，对照 PLC 程序即可排掉映射问题。
                var addr = mp.PlcAddress;
                await _plcService.ForceWriteSignalAsync(id, active);
                DiagLog($"[PlcWrite] {id} → {addr} = {(active ? 1 : 0)} (cell={cellId ?? "-"} conn={_plcService.IsConnected} sim={_plcService.IsSimulation} err={_plcService.LastError})");
            }
            catch (Exception ex)
            {
                LogService.Instance.AddLog("ElectricalDesignView", $"PLC 写位异常: {ex.Message}", "error");
                DiagLog($"[PlcWrite] EXCEPTION {ex.GetType().Name}: {ex.Message}");
            }
        }

        /// <summary>信号变化入批（后台线程触发，ConcurrentDictionary + 200ms 定时器节流）。</summary>
        private void OnPlcSignalStateChanged(string nodeId, bool active)
        {
            // 信号来自后台线程（仿真 Task.Run / 真实轮询），而 WebView2 是 UI 线程亲和的控件：
            // 必须整段切回 UI 线程再操作（否则 CoreWebView2 抛 InvalidOperationException）。
            _plcPending[nodeId] = active;
            var app = System.Windows.Application.Current;
            if (app == null) return;
            app.Dispatcher.BeginInvoke(new Action(() =>
            {
                lock (_plcGate)
                {
                    if (_plcFlushTimer == null)
                    {
                        // ★ DispatcherTimer 的 Tick 在 UI 线程触发 → FlushPlcSignalsAsync 里访问画布宿主安全
                        _plcFlushTimer = new System.Windows.Threading.DispatcherTimer
                        {
                            Interval = TimeSpan.FromMilliseconds(200)
                        };
                        _plcFlushTimer.Tick += async (s, e) =>
                        {
                            if (_plcFlushTimer != null) _plcFlushTimer.Stop();
                            await FlushPlcSignalsAsync();
                        };
                    }
                    if (!_plcFlushTimer.IsEnabled) _plcFlushTimer.Start();
                }
            }));
        }

        /// <summary>把积压的信号批量推给前端 window.applyPlcSignals（同元件只留最新值）。</summary>
        private async Task FlushPlcSignalsAsync()
        {
            if (_plcPending.IsEmpty) return;
            var batch = _plcPending.ToArray();
            _plcPending.Clear();

            // ★ 双保险：WebView2 属性只能在 UI 线程读；若当前非 UI 线程则切回
            var app = System.Windows.Application.Current;
            if (app != null && !app.Dispatcher.CheckAccess())
            {
                app.Dispatcher.BeginInvoke(new Action(async () =>
                {
                    try { await FlushPlcSignalsAsync(); } catch { /* 忽略重复调度异常 */ }
                }));
                return;
            }
            if (!IsCanvasReady) return;
            var payload = JsonSerializer.Serialize(batch.Select(b => new { id = b.Key, active = b.Value }), _jsonoptions);
            try
            {
                await RunScriptAsync($"window.applyPlcSignals({payload});");
            }
            catch (Exception ex)
            {
                LogService.Instance.AddLog("ElectricalDesignView", $"PLC 信号推送失败: {ex.Message}", "warning");
            }
        }

        /// <summary>是否电气类符号（建演示映射时过滤用）。</summary>
        private static bool IsElectricalSymbol(string symbolType)
        {
            if (string.IsNullOrEmpty(symbolType)) return false;
            return symbolType.StartsWith("QF_") || symbolType.StartsWith("KM_") || symbolType.StartsWith("FR_")
                || symbolType.StartsWith("KA_") || symbolType.StartsWith("KT_") || symbolType.StartsWith("HL_")
                || symbolType.StartsWith("Sys_") || symbolType.StartsWith("QS_") || symbolType.StartsWith("SA_");
        }

        /// <summary>
        /// 扫描当前画布的电气类元件，批量建立「元件 ↔ PLC 地址」映射。
        /// 地址写法由当前协议决定（西门子 DB1.DBX0.0 起顺排、Modbus COIL0 起顺排），
        /// 协议没声明顺排模板时不硬塞地址，让用户在表格里按现场填。
        /// 返回给面板显示的结果文本。
        /// </summary>
        public async Task<string> ImportPlcMappingsFromCanvasAsync()
        {
            if (!IsCanvasReady) return "画布未就绪";
            try
            {
                var first = _plcService.SuggestAddress(0);
                if (first.Length == 0)
                    return $"当前协议（{_plcService.Descriptor?.DisplayName ?? "未选择"}）没有顺排地址规则，请在下方手工添加映射";

                // ★ 带上元件真实端口（不再用 "DQ"+序号 占位）：getPorts → 前两个端口 id（如 13/14、A1/A2）
                var raw = await RunScriptAsync(
                    "JSON.stringify((graph.getNodes()||[]).filter(n=>n.isNode&&n.isNode()).slice(0,64)" +
                    ".map(n=>({id:n.id,t:((n.getData&&n.getData())||{}).symbolType||''," +
                    "p:((n.getPorts&&n.getPorts())||[]).map(x=>String((x&&x.id)||'')).filter(Boolean).slice(0,2).join('/')})))");
                var arr = JsonNode.Parse(raw ?? "[]").AsArray();
                int i = 0;
                foreach (var item in arr)
                {
                    var id = item?["id"]?.GetValue<string>() ?? "";
                    var t = item?["t"]?.GetValue<string>() ?? "";
                    var ports = item?["p"]?.GetValue<string>() ?? "";
                    if (string.IsNullOrEmpty(id) || !IsElectricalSymbol(t)) continue;
                    // 端口用元件真实端口；无端口则留空（让用户按现场填）
                    _plcService.Map(id, ports, _plcService.SuggestAddress(i));
                    i++;
                }
                return i > 0 ? $"已从画布导入 {i} 个元件映射（{first} 起顺排，可在表格里改成现场地址）"
                             : "画布上没有识别到电气类元件";
            }
            catch (Exception ex)
            {
                LogService.Instance.AddLog("ElectricalDesignView", $"拉取画布元件建 PLC 映射失败: {ex.Message}", "warning");
                return "导入失败：" + ex.Message;
            }
        }

        /// <summary>打开 PLC 通讯面板（运行时）：连接参数 / 映射表 / 仿真 / 点动写位。</summary>
        public void OpenPlcCommDialog()
        {
            // ★★ 2026-10-28 用户报障「一个输入/输出通道 UI 和 PLC 没对上」的根因之一：
            //   `<工程名>.plc` 已经改成 5 条通道映射，但轮询服务里仍是启动时载入的 3 条
            //   （「Poll heartbeat: mappings=3」）⇒ 新增的两个通道**根本没被轮询**，
            //   PLC 侧永远没有值 ⇒ UI 只能靠前端估算。开面板前强制按文件重载一次。
            try { LoadPlcMappingsFromProject(ActiveProject); } catch (Exception ex) { DiagLog($"[PlcMap] 打开面板前重载失败: {ex.Message}"); }
            var p = new DialogParameters
            {
                { "ImportFromCanvas", (Func<Task<string>>)ImportPlcMappingsFromCanvasAsync }
            };
            _dialogService.Show("PlcCommDialog", p, r =>
            {
                RefreshPlcCommState?.Invoke();
                // ★ 2026-10-28：面板关闭即保存 —— 连接参数（LastConnection）+
                //   信号映射一起落到 <工程名>.plc。映射改动在 OnPlcMappingsChanged 已节流保存过，
                //   这里兜底覆盖"只改了连接参数没动映射"的场景。
                PersistPlcMappingsToActiveProject();
            });
        }

        /// <summary>面板关闭后可刷新的钩子（当前仅占位，便于将来状态栏联动）。</summary>
        public Action? RefreshPlcCommState { get; set; }

        /// <summary>
        /// 电气审查（2026-10-31 新功能）：打开审查对话框。
        /// 上部 = 铁律 + 设计规范规则勾选区；下部 = 检查结果 + 整改建议。
        /// 检查执行见 ExecuteElectricalAuditAsync（逐页调画布规则引擎 17.rulecheck.js）。
        /// </summary>
        public void OpenElectricalAuditDialog()
        {
            if (ActiveProject == null)
            {
                LogService.Instance.AddLog("ElectricalDesign", "电气审查：没有打开的工程", "warning");
                return;
            }
            var p = new DialogParameters
            {
                { "RunCheck", (Func<string, Task<string>>)ExecuteElectricalAuditAsync }
            };
            _dialogService.Show("ElectricalAuditDialog", p, r => { });
        }

        /// <summary>
        /// 执行电气审查：把工程每页的 JsonContent 交给画布规则引擎
        /// （window.__electricalRuleCheckPage，纯数据、portBase 真源），汇总跨页规则
        /// （中断点成对 / 电位定义点唯一）后返回结果 JSON：
        /// { findings: [ {rule, ruleName, severity, page, target, message, fix} ], pages, errors, warnings }
        /// </summary>
        public async Task<string> ExecuteElectricalAuditAsync(string enabledIdsJson)
        {
            if (!IsCanvasReady) return """{"findings":[],"pages":0,"errors":0,"warnings":0,"error":"画布未就绪"}""";
            var findings = new List<JsonNode?>();
            int errors = 0, warnings = 0, pages = 0;

            var pageList = ActiveProject?.Pages?.ToList() ?? new List<DiagramTabItem>();
            foreach (var page in pageList)
            {
                if (string.IsNullOrWhiteSpace(page.JsonContent)) continue;
                pages++;
                var script = $"window.__electricalRuleCheckPage(" +
                             $"{JsonSerializer.Serialize(page.JsonContent)}, " +
                             $"{JsonSerializer.Serialize(string.IsNullOrWhiteSpace(page.SheetKind) ? "schematic" : page.SheetKind)}, " +
                             $"{(enabledIdsJson.Length > 0 ? enabledIdsJson : "[]")})";
                var pageTitle = string.IsNullOrWhiteSpace(page.Title) ? (page.PageName ?? "") : page.Title;
                try
                {
                    var raw = await RunScriptAsync(script);
                    // ExecuteScriptAsync 返回的是「结果值的 JSON 字面量」（字符串结果带引号转义），先剥一层
                    var inner = JsonNode.Parse(raw ?? "\"{}\"")?.GetValue<string>() ?? "{}";
                    var doc = JsonNode.Parse(inner);
                    if (doc == null) continue;

                    foreach (var f in doc["findings"]?.AsArray() ?? new JsonArray())
                    {
                        if (f == null) continue;
                        f["page"] = pageTitle;
                        var sev = f["severity"]?.GetValue<string>() ?? "错误";
                        if (sev == "警告") warnings++; else errors++;
                        findings.Add(f);
                    }
                }
                catch (Exception ex)
                {
                    DiagLog($"[Audit] 页面 {pageTitle} 检查失败: {ex.Message}");
                    findings.Add(JsonNode.Parse(JsonSerializer.Serialize(new Dictionary<string, object>
                    {
                        ["rule"] = "runtime", ["ruleName"] = "运行时", ["severity"] = "警告",
                        ["page"] = string.IsNullOrWhiteSpace(page.Title) ? (page.PageName ?? "") : page.Title,
                        ["target"] = "", ["message"] = "该页检查执行失败：" + ex.Message,
                        ["fix"] = "重开图纸后重试（载图水合会刷新 portBase 端口真源）。",
                    })));
                    warnings++;
                }
            }

            // ── 跨页规则聚合：中断点成对（同电位 IP 全工程 ≥2）/ 电位定义点唯一（PDP 全工程 =1）──
            var potAgg = new Dictionary<string, (List<string> IppPages, List<string> PdpPages)>();
            foreach (var page in pageList)
            {
                if (string.IsNullOrWhiteSpace(page.JsonContent)) continue;
                try
                {
                    var doc = JsonNode.Parse(page.JsonContent);
                    if (doc == null) continue;
                    var pageTitle = string.IsNullOrWhiteSpace(page.Title) ? (page.PageName ?? "") : page.Title;
                    foreach (var c in doc["cells"]?.AsArray() ?? new JsonArray())
                    {
                        if (c == null) continue;
                        var shape = c["shape"]?.GetValue<string>();
                        if (shape == "edge") continue;
                        var data = c["data"];
                        if (data == null) continue;
                        var st = data["symbolType"]?.GetValue<string>() ?? "";
                        string potName = "";
                        if (st == "Potential_Definition_Point")
                            potName = data["potentialName"]?.GetValue<string>()
                                      ?? data["attributes"]?["电位名称"]?.GetValue<string>() ?? "";
                        else if (st == "InterruptionPoint")
                            potName = data["label"]?.GetValue<string>() ?? "";
                        potName = potName.Trim();
                        if (string.IsNullOrEmpty(potName)) continue;
                        if (!potAgg.TryGetValue(potName, out var agg))
                            potAgg[potName] = agg = (new List<string>(), new List<string>());
                        if (st == "Potential_Definition_Point") { if (!agg.PdpPages.Contains(pageTitle)) agg.PdpPages.Add(pageTitle); }
                        else { if (!agg.IppPages.Contains(pageTitle)) agg.IppPages.Add(pageTitle); }
                    }
                }
                catch { /* 单页解析失败不阻断审查 */ }
            }

            var enabled = JsonNode.Parse(enabledIdsJson.Length > 0 ? enabledIdsJson : "[]")?.AsArray() ?? new JsonArray();
            bool onPdp = enabled.Any(x => x?.GetValue<string>() == "pdp");
            bool onIp = enabled.Any(x => x?.GetValue<string>() == "ippair");
            var potFindings = new List<JsonNode?>();
            foreach (var kv in potAgg)
            {
                if (onPdp && kv.Value.PdpPages.Count > 1)
                {
                    potFindings.Add(JsonNode.Parse(JsonSerializer.Serialize(new Dictionary<string, object>
                    {
                        ["rule"] = "pdp", ["ruleName"] = "电位定义点唯一（跨页）", ["severity"] = "错误",
                        ["page"] = string.Join(" / ", kv.Value.PdpPages), ["target"] = kv.Key,
                        ["message"] = $"电位 {kv.Key} 在多页都有电位定义点（PDP）——只应在产生页定义一次",
                        ["fix"] = "删除多余的电位定义点，只保留电位产生页（如电源进线页）的那一个。",
                    })));
                    errors++;
                }
                if (onIp && kv.Value.IppPages.Count == 1 && kv.Value.PdpPages.Count == 0)
                {
                    potFindings.Add(JsonNode.Parse(JsonSerializer.Serialize(new Dictionary<string, object>
                    {
                        ["rule"] = "ippair", ["ruleName"] = "中断点成对（跨页）", ["severity"] = "警告",
                        ["page"] = string.Join(" / ", kv.Value.IppPages), ["target"] = kv.Key,
                        ["message"] = $"电位 {kv.Key} 全工程只有 1 只中断点——指向不存在的页",
                        ["fix"] = "在对侧页补同电位中断点，或删除孤立中断点。",
                    })));
                    warnings++;
                }
            }
            findings.AddRange(potFindings);

            return JsonSerializer.Serialize(new Dictionary<string, object>
            {
                ["findings"] = findings,
                ["pages"] = pages,
                ["errors"] = errors,
                ["warnings"] = warnings,
            });
        }

        /// <summary>
        /// 启动 PLC 仿真（P1：无真实硬件）。首次启动且映射表为空时，
        /// 自动从当前画布拉取电气类元件建立「元件 ↔ 仿真变量」映射。
        /// </summary>
        public async Task StartPlcSimulationAsync(int intervalMs = 500)
        {
            if (_plcService.Mappings.IsEmpty)
            {
                await ImportPlcMappingsFromCanvasAsync();
            }
            _plcService.StartSimulation(intervalMs);
            StatusText = $"PLC 仿真已启动（{_plcService.Mappings.Count} 个信号，{intervalMs}ms 周期）——画布元件将随信号闪烁";
        }

        /// <summary>停止 PLC 仿真。</summary>
        public void StopPlcSimulation()
        {
            _plcService.StopSimulation();
            StatusText = "PLC 仿真已停止";
        }

        /// <summary>手动登记一条映射（PLC 管理面板/脚本用）。</summary>
        public void AddPlcMapping(string nodeId, string portId, string plcAddress)
            => _plcService.Map(nodeId, portId, plcAddress);

        /// <summary>当前映射快照（面板表格用）。</summary>
        public IReadOnlyList<PlcVariableMapping> PlcMappings => _plcService.Snapshot();
    #endregion

    #region UI

    // 线号
    private async Task ExecuteApplyWireLayoutAsync()
    {
        if (!IsCanvasReady || !SelectedComponent.IsEdgeSelected) return;

        var edgeId = JsonSerializer.Serialize(SelectedComponent.Id);
        var wireNum = JsonSerializer.Serialize(SelectedComponent.WireNumber);
        var mode = JsonSerializer.Serialize(SelectedComponent.WireLabelMode);
        var ratioStr = SelectedComponent.WireLabelPosRatio.ToString("0.0", CultureInfo.InvariantCulture);

        await RunScriptAsync(
            $"window.updateEdgeWireNumberLayout({edgeId}, {wireNum}, {mode}, {ratioStr});");

        StatusText = $"已更新线号 [{SelectedComponent.WireNumber}] 排版：{SelectedComponent.WireLabelMode}";
        LogService.Instance.AddLog("ElectricalDesignView", StatusText, "success");


    }

    // 放大/缩小 步进
    private async Task ExecuteStepScaleAsync(string? stepStr)
    {
        if (!IsCanvasReady || !SelectedComponent.IsNodeSelected) return;

        if (double.TryParse(stepStr, NumberStyles.Any, CultureInfo.InvariantCulture, out var delta))
        {
            var targetScale = Math.Clamp(Math.Round(SelectedComponent.Scale + delta, 2), 0.2, 5.0);
            SelectedComponent.Scale = targetScale;
            await ExecuteApplyScaleAsync();
        }
    }

    // 缩放
    public async Task ExecuteApplyScaleAsync()
    {
        if (!IsCanvasReady || !SelectedComponent.IsNodeSelected) return;

        var cellId = JsonSerializer.Serialize(SelectedComponent.Id);
        var scaleVal = SelectedComponent.Scale.ToString("0.00", CultureInfo.InvariantCulture);

        await RunScriptAsync(
            $"window.scaleComponentSize({cellId}, {scaleVal});");

        StatusText = $"已缩放元件 [{SelectedComponent.Name}] 至 {SelectedComponent.Scale:0.00}x";
        LogService.Instance.AddLog("ElectricalDesignView", StatusText, "success");

    }

    // =====================================================================
    // 元件层级（Z-Order）调整 —— Ribbon「层级」按钮组
    // =====================================================================
    private async Task ExecuteChangeZOrderAsync(string? action)
    {
        if (!IsCanvasReady) return;
        if (string.IsNullOrWhiteSpace(action)) return;

        var act = action.Trim().ToLowerInvariant();
        if (act != "top" && act != "bottom" && act != "up" && act != "down") return;

        var actJson = JsonSerializer.Serialize(act);
        await RunScriptAsync($"window.changeZOrder({actJson});");

        StatusText = act switch
        {
            "top" => "已将选中元件置于顶层",
            "bottom" => "已将选中元件置于底层",
            "up" => "已将选中元件上移一层",
            "down" => "已将选中元件下移一层",
            _ => StatusText
        };
    }

    // =====================================================================
    // 导线标签（线号）拖动开关
    // =====================================================================
    private bool _isWireLabelDraggable = true;

    /// <summary>导线标签是否允许拖动（与前端 Ctrl+L 状态保持同步）</summary>
    public bool IsWireLabelDraggable
    {
        get => _isWireLabelDraggable;
        set => SetProperty(ref _isWireLabelDraggable, value);
    }

    private async Task ExecuteToggleWireLabelDragAsync()
    {
        if (!IsCanvasReady) return;

        var raw = await RunScriptAsync("window.toggleWireLabelDraggable();");
        var next = ParseBoolResult(raw);
        IsWireLabelDraggable = next;

        StatusText = next
            ? "导线标签拖动已开启（可直接拖动线号，Ctrl+L 切换）"
            : "导线标签拖动已关闭（Ctrl+L 切换）";
        LogService.Instance.AddLog("ElectricalDesignView", StatusText, "info");
    }

    private static bool ParseBoolResult(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return false;
        var s = raw.Trim();
        // ExecuteScriptAsync 对布尔返回 "true"/"false"（带引号时需先解一层）
        if (s.Length >= 2 && s.StartsWith("\"") && s.EndsWith("\""))
        {
            s = s.Substring(1, s.Length - 2);
        }
        return string.Equals(s, "true", StringComparison.OrdinalIgnoreCase);
    }

    // =====================================================================
    // 元件尺寸直设（安装板 / 前面板 / 任意元件）
    //   属性面板里的宽×高从"只读展示"变成"可输入"，回车或点按钮生效。
    // =====================================================================
    private async Task ExecuteApplyComponentSizeAsync()
    {
        if (!IsCanvasReady || !SelectedComponent.IsNodeSelected)
        {
            StatusText = "请先选中一个元件再设置尺寸";
            return;
        }

        var w = SelectedComponent.Width;
        var h = SelectedComponent.Height;
        if (w < 4 || h < 4 || w > 20000 || h > 20000)
        {
            MessageBox.Show("宽度/高度需在 4 ~ 20000 之间。", "尺寸不合法",
                MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        var cellId = JsonSerializer.Serialize(SelectedComponent.Id);
        var wStr = w.ToString("0.##", CultureInfo.InvariantCulture);
        var hStr = h.ToString("0.##", CultureInfo.InvariantCulture);

        var raw = await RunScriptAsync(
            $"window.setComponentSize({cellId}, {wStr}, {hStr});");

        if (!ParseBoolResult(raw))
        {
            StatusText = "尺寸设置失败（图框尺寸由纸张决定，不可修改）";
            return;
        }

        await Task.Delay(40);
        await SaveActiveTabStateAsync();

        StatusText = $"元件尺寸已设置为 {w:0.#} × {h:0.#}";
        LogService.Instance.AddLog("ElectricalDesignView", StatusText, "success");
    }

    // =====================================================================
    // 端子电位类型（L1 / L2 / L3 / L / N / PE）与导线配色
    // =====================================================================
    private string _selectedTerminalPotential = "";

    /// <summary>由"选中端子"事件驱动的程序化同步：只更新界面，不回写前端</summary>
    private bool _suppressPotentialApply;

    /// <summary>选中端子的电位类型；用户在下拉框主动选择时会立即应用到图纸</summary>
    public string SelectedTerminalPotential
    {
        get => _selectedTerminalPotential;
        set
        {
            if (!SetProperty(ref _selectedTerminalPotential, value)) return;
            // 选中端子时的被动同步不回写；只有用户主动改选才触发
            if (_suppressPotentialApply) return;
            if (!SelectedComponent.IsTerminalSelected) return;
            _ = ExecuteSetTerminalPotentialAsync(PotentialKeyFromDisplay(value));
        }
    }

    /// <summary>把图纸上端子的真实电位同步到下拉框（不触发回写，避免选择时反复保存图纸）</summary>
    private void SyncSelectedTerminalPotential(string? key)
    {
        _suppressPotentialApply = true;
        try { SelectedTerminalPotential = DisplayFromPotentialKey(key); }
        finally { _suppressPotentialApply = false; }
    }

    /// <summary>电位下拉框的可选项（供 XAML 绑定）</summary>
    public IReadOnlyList<string> PotentialOptions { get; } = new[]
    {
        "未定义", "L1 相（红）", "L2 相（绿）", "L3 相（黄）", "L 火线（红）", "N 零线（黑）", "PE 接地（黄绿）"
    };

    /// <summary>把下拉框的显示文本还原成前端的电位键</summary>
    private static string? PotentialKeyFromDisplay(string? display)
    {
        if (string.IsNullOrWhiteSpace(display)) return null;
        var s = display.Trim();
        if (s.StartsWith("未定义")) return "NONE";
        // 取第一个空格前的部分，例如 "L1 相（红）" -> "L1"
        var token = s.Split(new[] { ' ', '　' }, StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? s;
        token = token.Split('（')[0].Trim();
        return token.ToUpperInvariant() switch
        {
            "L1" => "L1",
            "L2" => "L2",
            "L3" => "L3",
            "L" => "L",
            "N" => "N",
            "PE" => "PE",
            _ => "NONE"
        };
    }

    private static string DisplayFromPotentialKey(string? key)
    {
        return (key ?? "").Trim().ToUpperInvariant() switch
        {
            "L1" => "L1 相（红）",
            "L2" => "L2 相（绿）",
            "L3" => "L3 相（黄）",
            "L" => "L 火线（红）",
            "N" => "N 零线（黑）",
            "PE" => "PE 接地（黄绿）",
            _ => "未定义"
        };
    }

    private async Task ExecuteSetTerminalPotentialAsync(string? potentialKey)
    {
        if (!IsCanvasReady || !SelectedComponent.IsTerminalSelected) return;

        var key = potentialKey ?? PotentialKeyFromDisplay(SelectedTerminalPotential) ?? "NONE";
        var cellId = JsonSerializer.Serialize(SelectedComponent.Id);
        var keyJson = JsonSerializer.Serialize(key);

        await RunScriptAsync(
            $"window.setTerminalPotential({cellId}, {keyJson});");

        SyncSelectedTerminalPotential(key);   // 回填界面但不产生二次回写

        await Task.Delay(60);
        await SaveActiveTabStateAsync();

        StatusText = key == "NONE"
            ? "已清除该端子电位"
            : $"端子电位已设为 {key}，相连导线已按规格着色";
        LogService.Instance.AddLog("ElectricalDesignView", StatusText, "success");
    }

    /// <summary>
    /// 批量分配电位：按当前选中的多个端子，从上到下依次套用给定序列。
    /// 三相当量 → L1,L2,L3,PE；单相当量 → L,N,PE
    /// </summary>
    private async Task ExecuteAssignPotentialSequenceAsync(string? sequence)
    {
        if (!IsCanvasReady) return;

        var seq = (sequence ?? "").Trim().ToLowerInvariant() switch
        {
            "1" or "single" or "lnpe" => new[] { "L", "N", "PE" },
            _ => new[] { "L1", "L2", "L3", "PE" }
        };

        var idsRaw = await RunScriptAsync(
            "JSON.stringify(window.getSelectedTerminalIds ? window.getSelectedTerminalIds() : []);");

        var idsJson = DecodeScriptString(idsRaw);
        if (string.IsNullOrWhiteSpace(idsJson) || idsJson == "[]")
        {
            MessageBox.Show("请先在画布上选中一个或多个端子（可框选），再执行自动电位分配。",
                "未选中端子", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var idsJsonLiteral = JsonSerializer.Serialize(idsJson);
        var seqJsonLiteral = JsonSerializer.Serialize(JsonSerializer.Serialize(seq));

        await RunScriptAsync(
            $"window.assignPotentialSequence(JSON.parse({idsJsonLiteral}), JSON.parse({seqJsonLiteral}));");

        await Task.Delay(60);
        await SaveActiveTabStateAsync();

        StatusText = $"已按 {string.Join(" / ", seq)} 顺序分配端子电位，导线配色已更新";
        LogService.Instance.AddLog("ElectricalDesignView", StatusText, "success");
    }

    // =====================================================================
    // 端子排布方向切换（修复 XAML 里的死绑定）
    // =====================================================================
    private async Task ExecuteRotateTerminalAsync(string? direction)
    {
        if (!IsCanvasReady || !SelectedComponent.IsTerminalSelected) return;

        var want = string.Equals(direction, "horizontal", StringComparison.OrdinalIgnoreCase)
            ? "horizontal" : "vertical";
        var cur = SelectedComponent.TerminalDirection ?? "vertical";
        if (string.Equals(cur, want, StringComparison.OrdinalIgnoreCase))
        {
            StatusText = $"端子已是{(want == "vertical" ? "垂直" : "水平")}排布";
            return;
        }

        var cellId = JsonSerializer.Serialize(SelectedComponent.Id);
        await RunScriptAsync(
            $"window.setTerminalDirection({cellId}, {JsonSerializer.Serialize(want)});");

        SelectedComponent.TerminalDirection = want;
        await Task.Delay(40);
        await SaveActiveTabStateAsync();

        StatusText = $"端子已切换为{(want == "vertical" ? "垂直" : "水平")}排布";
    }

    // =====================================================================
    // 导线手动走向：正交 / 自由折线 切换；清除拐点恢复自动走线
    // =====================================================================
    private bool _isWireFreeRouting;

    /// <summary>当前是否为"自由折线"走线模式（false = 正交 90°）</summary>
    public bool IsWireFreeRouting
    {
        get => _isWireFreeRouting;
        set => SetProperty(ref _isWireFreeRouting, value);
    }

    private async Task ExecuteToggleWireRoutingModeAsync()
    {
        if (!IsCanvasReady) return;

        // ★ Round 12：走线模式已锁定为正交（用户需求：导线改变方向强制使用
        //   T 节点 / 拐点，不再有"导线自己弯"的自由折线）。这里仍统一下发一次，
        //   保证前端 connecting 路由与全局模式一致，并把状态归一。
        var raw = await RunScriptAsync(
            "window.setWireRoutingMode(\"manhattan\");");

        IsWireFreeRouting = string.Equals(DecodeScriptString(raw), "normal", StringComparison.OrdinalIgnoreCase);

        StatusText = "导线走线：正交 90°（已锁定）—— 改变方向请用 T 节点或拐点";
        LogService.Instance.AddLog("ElectricalDesignView", StatusText, "info");
    }

    private async Task ExecuteSetWireRoutingModeAsync(string? mode)
    {
        if (!IsCanvasReady) return;

        // ★ Round 12：无论入参是 normal 还是 manhattan，前端一律锁定正交。
        var raw = await RunScriptAsync(
            "window.setWireRoutingMode(\"manhattan\");");

        var applied = DecodeScriptString(raw);
        IsWireFreeRouting = string.Equals(applied, "normal", StringComparison.OrdinalIgnoreCase);

        StatusText = IsWireFreeRouting
            ? "导线走线：自由折线（拐点完全按手工位置）"
            : "导线走线：正交 90°（已锁定）—— 改变方向请用 T 节点或拐点";
        LogService.Instance.AddLog("ElectricalDesignView", StatusText, "info");
    }

    private async Task ExecuteClearWireVerticesAsync()
    {
        if (!IsCanvasReady || !SelectedComponent.IsEdgeSelected)
        {
            StatusText = "请先选中一根导线再清除拐点";
            return;
        }

        var edgeId = JsonSerializer.Serialize(SelectedComponent.Id);
        await RunScriptAsync(
            $"window.clearEdgeVertices({edgeId});");

        await Task.Delay(40);
        await SaveActiveTabStateAsync();

        StatusText = "已清除该导线的手工拐点，恢复自动走线";
        LogService.Instance.AddLog("ElectricalDesignView", StatusText, "success");
    }

    /// <summary>
    /// 在选中导线的最长段中点插入一个显式拐点（Round 12：导线改变方向强制使用
    /// T 节点 / 拐点，这里是 Ribbon 侧的拐点入口，与 Alt+单击导线等效）。
    /// </summary>
    private async Task ExecuteInsertWireVertexAsync()
    {
        if (!IsCanvasReady) return;

        if (!SelectedComponent.IsEdgeSelected)
        {
            StatusText = "请先选中一条导线，再插入拐点。";
            return;
        }

        var raw = await RunScriptAsync("window.insertWireVertexAtMidpoint();");
        var count = 0;
        if (int.TryParse(DecodeScriptString(raw), out var n)) count = n;

        if (count > 0)
        {
            await Task.Delay(40);
            await SaveActiveTabStateAsync();
            StatusText = $"已在 {count} 根导线的最长段中点插入拐点，拖动圆点可调整走向";
            LogService.Instance.AddLog("ElectricalDesignView", StatusText, "success");
        }
        else
        {
            StatusText = "插入拐点失败：所选导线过短或不是可走线导线。";
        }
    }

    // =====================================================================
    // 原理图 → 真正的 CAD DWG（打通 OpenCADStudio）
    // =====================================================================
    /// <summary>
    /// 把用户在选择对话框里挑中的图纸激活为当前 Tab。
    /// 若该页还没有打开，则自动挂回 OpenTabs / ActiveProject.Pages 并切换过去，
    /// 之后 CAD 导出的才是用户真正选择的那一页。
    /// </summary>
    /// <param name="silent">批量导出时传 true：失败只返回 false，不逐页弹窗打扰</param>
    private async Task<bool> ActivateDiagramTabForCadAsync(DiagramTabItem? tab, bool silent = false)
    {
        if (tab == null)
        {
            if (!silent)
                MessageBox.Show("没有选中任何图纸页。", "导出 DWG", MessageBoxButton.OK, MessageBoxImage.Warning);
            return false;
        }

        var ownerProject = WorkspaceProjects.FirstOrDefault(p => p.Pages.Contains(tab));
        if (ownerProject == null)
        {
            if (!silent)
                MessageBox.Show("选中的图纸不属于当前工作区项目，无法导出。", "导出 DWG",
                    MessageBoxButton.OK, MessageBoxImage.Warning);
            return false;
        }

        if (!ReferenceEquals(ActiveProject, ownerProject))
        {
            ActiveProject = ownerProject;
            CurrentProjectTitle = ownerProject.ProjectName;
        }

        if (!OpenTabs.Contains(tab))
        {
            RegisterTabToActiveProject(tab);
            RefreshProjectTree();
        }

        if (!ReferenceEquals(CurrentTab, tab))
        {
            await SwitchToTabSafelyAsync(tab);
        }

        if (!OpenTabs.Contains(tab) || !ReferenceEquals(CurrentTab, tab))
        {
            if (!silent)
                MessageBox.Show("图纸切换失败，无法导出该页 DWG。", "导出 DWG",
                    MessageBoxButton.OK, MessageBoxImage.Warning);
            return false;
        }

        return IsCanvasReady;
    }

    private async Task ExecuteExportCadDwgAsync()
    {
        // 0. 先弹出「项目 / 图纸页」选择，避免没有打开 Tab 时按钮没有反应。
        var selectableProjects = WorkspaceProjects.Where(p => !p.IsClosed).ToList();
        if (selectableProjects.Count == 0)
        {
            MessageBox.Show("当前工作区没有可导出的电气项目，请先新建或打开项目。",
                "导出 DWG", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        // ★ 非模态 Prism Show（禁 ShowDialog：模态嵌套消息循环会阻断 WebView2 通信，
        //   1~2 分钟后 EmbeddedBrowserWebView.dll 看门狗杀进程）
        var pickerParams = new DialogParameters
        {
            { "Projects", selectableProjects },
            { "PreferredPage", CurrentTab }
        };
        _dialogService.Show("SelectCadPageDialog", pickerParams, r =>
        {
            if (r.Result != ButtonResult.OK)
            {
                StatusText = "已取消 CAD DWG 导出。";
                return;
            }

            var pickedPage = r.Parameters.GetValue<DiagramTabItem?>("Page");
            var pickedProject = r.Parameters.GetValue<ElectricalProjectModel?>("Project");
            var batch = r.Parameters.GetValue<bool>("IsBatch");
            _ = ContinueExportCadDwgAsync(pickedPage, pickedProject, batch);
        });
    }

    /// <summary>
    /// CAD DWG 导出的后半程：选择器回调后按「批量导出项目 / 单页导出」分流。
    /// </summary>
    private async Task ContinueExportCadDwgAsync(DiagramTabItem? page, ElectricalProjectModel? project, bool batchExport)
    {
        if (batchExport)
        {
            await ExecuteExportProjectCadDwgAsync(project);
            return;
        }

        if (!await ActivateDiagramTabForCadAsync(page))
        {
            return;
        }

        if (!IsCanvasReady || CurrentTab == null) return;

        try
        {
            StatusText = "正在提取画布矢量几何…";
            LogService.Instance.AddLog("ElectricalDesignView", "开始导出 CAD DWG", "info");

            // 1. 取前端几何（ExecuteScriptAsync 返回值是 JSON 编码的字符串，需解一层）
            var raw = await RunScriptAsync("window.exportCadEntities();");
            var geometryJson = DecodeScriptString(raw);

            if (string.IsNullOrWhiteSpace(geometryJson) || geometryJson == "null")
            {
                StatusText = "画布上没有可导出的图元。";
                MessageBox.Show("当前图纸没有任何可导出的矢量图元，请先绘制元件与导线。",
                    "导出 DWG", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            // 2. 选择输出路径与目标版本
            var suggested = string.IsNullOrWhiteSpace(CurrentTab.FilePath)
                ? $"{CurrentTab.Title}.dwg"
                : Path.GetFileNameWithoutExtension(CurrentTab.FilePath) + ".dwg";

            var dialog = new SaveFileDialog
            {
                Title = "导出 CAD 图纸",
                Filter = "CAD 图纸 - AutoCAD 2013 (*.dwg)|*.dwg"
                       + "|CAD 图纸 - AutoCAD 2018 (*.dwg)|*.dwg"
                       + "|CAD 图纸 - 兼容旧版 AutoCAD 2000 (*.dwg)|*.dwg"
                       + "|DXF 图纸（无需 CAD 引擎）(*.dxf)|*.dxf",
                FilterIndex = 1,
                DefaultExt = ".dwg",
                FileName = suggested,
                AddExtension = true,
                OverwritePrompt = true
            };
            if (dialog.ShowDialog() != true) return;

            // 实测：DXF 的 $ACADVER 会决定产出的 DWG 版本
            var cadVersion = dialog.FilterIndex switch
            {
                2 => "AC1032",   // AutoCAD 2018
                3 => ElectricalDxfWriter.LegacyCadVersion,  // AutoCAD 2000，兼容面最广
                _ => ElectricalDxfWriter.DefaultCadVersion, // AutoCAD 2013
            };

            // 3. 交给导出服务（自动定位 OpenCADStudio，DXF → DWG 由 CAD 内核落盘）
            var service = new ElectricalCadExportService();
            var progressLog = new Progress<string>(msg =>
            {
                StatusText = msg;
                LogService.Instance.AddLog("ElectricalDesignView", msg, "info");
            });

            var result = await service.ExportAsync(
                geometryJson, dialog.FileName, cadVersion, m => ((IProgress<string>)progressLog).Report(m));

            StatusText = $"CAD 导出完成：{result.EntityCount} 个图元 / {result.LayerCount} 个图层 → {Path.GetFileName(result.OutputPath)}";
            LogService.Instance.AddLog("ElectricalDesignView", StatusText, "success");

            MessageBox.Show(
                $"已成功生成 CAD 图纸！\n\n" +
                $"输出文件：{result.OutputPath}\n" +
                $"图元总数：{result.EntityCount}（其中文字 {result.TextCount}）\n" +
                $"图层数量：{result.LayerCount}\n" +
                $"图层清单：{string.Join("、", result.Layers)}\n" +
                $"图纸版本：{result.CadVersion}\n" +
                $"生成方式：{result.Mode}",
                "导出成功", MessageBoxButton.OK, MessageBoxImage.Information);

            // 4. 直接调起 OpenCADStudio 图形界面打开成品，让"原理图 → CAD"闭环可见可验证
            if (ElectricalCadExportService.TryLaunchWithFile(result.OutputPath, out var launchMsg))
            {
                StatusText = launchMsg;
                LogService.Instance.AddLog("ElectricalDesignView", launchMsg, "success");
            }
            else
            {
                LogService.Instance.AddLog("ElectricalDesignView", launchMsg, "warning");
            }
        }
        catch (FileNotFoundException ex)
        {
            StatusText = "未找到 OpenCADStudio 可执行文件。";
            LogService.Instance.AddLog("ElectricalDesignView", ex.Message, "error");
            MessageBox.Show(ex.Message, "未找到 CAD 引擎", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        catch (Exception ex)
        {
            StatusText = $"导出 DWG 失败：{ex.Message}";
            LogService.Instance.AddLog("ElectricalDesignView", StatusText, "error");
            MessageBox.Show($"导出 CAD DWG 失败：\n\n{ex.Message}", "导出 DWG 失败",
                MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    /// <summary>
    /// 按项目批量导出：逐页激活 → 提取前端几何 → 网格合并 → 一次导出为整项目 DWG/DXF。
    /// 这是选择对话框里「整个项目所有图纸页（批量导出）」的落地实现。
    /// </summary>
    private async Task ExecuteExportProjectCadDwgAsync(ElectricalProjectModel? project)
    {
        if (project == null)
        {
            MessageBox.Show("没有选中任何项目。", "导出 DWG", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        var pages = project.Pages?.Where(p => p != null).ToList() ?? new List<DiagramTabItem>();
        if (pages.Count == 0)
        {
            MessageBox.Show($"项目「{project.ProjectName}」没有任何图纸页，无法批量导出。",
                "导出 DWG", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        // 记住用户原来在看哪一页、哪个项目，导完还原，避免"批量导出把当前图纸吹走了"
        var originalTab = CurrentTab;
        var originalProject = ActiveProject;

        var suggested = SanitizeFileName(project.ProjectName) + "_全部图纸.dwg";
        var dialog = new SaveFileDialog
        {
            Title = $"批量导出项目「{project.ProjectName}」的全部 {pages.Count} 页图纸",
            Filter = "CAD 图纸 - AutoCAD 2013 (*.dwg)|*.dwg"
                   + "|CAD 图纸 - AutoCAD 2018 (*.dwg)|*.dwg"
                   + "|CAD 图纸 - 兼容旧版 AutoCAD 2000 (*.dwg)|*.dwg"
                   + "|DXF 图纸（无需 CAD 引擎）(*.dxf)|*.dxf",
            FilterIndex = 1,
            DefaultExt = ".dwg",
            FileName = suggested,
            AddExtension = true,
            OverwritePrompt = true
        };
        if (dialog.ShowDialog() != true)
        {
            StatusText = "已取消 CAD DWG 批量导出。";
            return;
        }

        // 实测：DXF 的 $ACADVER 会决定产出的 DWG 版本
        var cadVersion = dialog.FilterIndex switch
        {
            2 => "AC1032",   // AutoCAD 2018
            3 => ElectricalDxfWriter.LegacyCadVersion,  // AutoCAD 2000，兼容面最广
            _ => ElectricalDxfWriter.DefaultCadVersion, // AutoCAD 2013
        };

        try
        {
            StatusText = "正在逐页提取画布矢量几何…";
            LogService.Instance.AddLog("ElectricalDesignView",
                $"开始按项目批量导出 CAD DWG：{project.ProjectName}（{pages.Count} 页）", "info");

            // ---- 1. 逐页激活并提取几何 ----
            var pageGeos = new List<ElectricalCadPageMerger.CadPage>();
            var failures = new List<string>();
            for (var i = 0; i < pages.Count; i++)
            {
                var page = pages[i];
                StatusText = $"正在提取第 {i + 1}/{pages.Count} 页几何：{page.Title}";

                // silent：单页失败不弹窗，累计到最后一并汇报
                if (!await ActivateDiagramTabForCadAsync(page, silent: true))
                {
                    failures.Add($"{i + 1}. {page.Title}（页面切换失败）");
                    continue;
                }

                // 等标注 / 端口 / 交点渲染稳定再抓几何（切换脚本返回时 DOM 刚写完）
                await Task.Delay(150);

                var raw = await RunScriptAsync("window.exportCadEntities();");
                var geo = DecodeScriptString(raw);
                if (string.IsNullOrWhiteSpace(geo) || geo == "null")
                {
                    failures.Add($"{i + 1}. {page.Title}（没有可导出图元）");
                    continue;
                }

                pageGeos.Add(new ElectricalCadPageMerger.CadPage(page.Title, i + 1, geo));
            }

            if (originalTab != null && !ReferenceEquals(CurrentTab, originalTab))
            {
                await SwitchToTabSafelyAsync(originalTab);   // 还原用户原先在看的图纸
            }
            if (originalProject != null && !ReferenceEquals(ActiveProject, originalProject))
            {
                ActiveProject = originalProject;             // 还原原先的活跃项目
                CurrentProjectTitle = originalProject.ProjectName;
            }

            if (pageGeos.Count == 0)
            {
                StatusText = "批量导出失败：没有任何页面提取到几何。";
                MessageBox.Show($"项目「{project.ProjectName}」没有任何页面提取到可导出的几何：\n\n" +
                                string.Join("\n", failures), "导出 DWG",
                    MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            // ---- 2. 网格合并所有页 ----
            StatusText = $"正在合并 {pageGeos.Count} 页几何…";
            var merged = ElectricalCadPageMerger.Merge(pageGeos);
            LogService.Instance.AddLog("ElectricalDesignView",
                $"合并完成：{merged.PageCount} 页 / {merged.EntityCount} 个图元（文字 {merged.TextCount}），" +
                $"版面 {merged.Width:F0}×{merged.Height:F0}", "info");

            // ---- 3. 交给导出服务（DXF → CAD 内核 → DWG）----
            var service = new ElectricalCadExportService();
            var progressLog = new Progress<string>(msg =>
            {
                StatusText = msg;
                LogService.Instance.AddLog("ElectricalDesignView", msg, "info");
            });

            var result = await service.ExportAsync(
                merged.GeometryJson, dialog.FileName, cadVersion, m => ((IProgress<string>)progressLog).Report(m));

            StatusText = $"CAD 批量导出完成：{merged.PageCount} 页 / {result.EntityCount} 个图元 → " +
                         Path.GetFileName(result.OutputPath);
            LogService.Instance.AddLog("ElectricalDesignView", StatusText, "success");

            var skipNote = merged.SkippedPages > 0 ? $"\n跳过页数：{merged.SkippedPages}" : string.Empty;
            var failNote = failures.Count > 0
                ? "\n\n以下页面未纳入导出：\n" + string.Join("\n", failures.Take(20)) +
                  (failures.Count > 20 ? $"\n……等共 {failures.Count} 页" : string.Empty)
                : string.Empty;

            MessageBox.Show(
                $"已成功生成整项目 CAD 图纸！\n\n" +
                $"项目：{project.ProjectName}\n" +
                $"输出文件：{result.OutputPath}\n" +
                $"合并页数：{merged.PageCount} / {pages.Count}{skipNote}\n" +
                $"图元总数：{result.EntityCount}（其中文字 {result.TextCount}）\n" +
                $"图层数量：{result.LayerCount}\n" +
                $"图纸版本：{result.CadVersion}\n" +
                $"生成方式：{result.Mode}" + failNote,
                "批量导出成功", MessageBoxButton.OK, MessageBoxImage.Information);

            if (ElectricalCadExportService.TryLaunchWithFile(result.OutputPath, out var launchMsg))
            {
                StatusText = launchMsg;
                LogService.Instance.AddLog("ElectricalDesignView", launchMsg, "success");
            }
            else
            {
                LogService.Instance.AddLog("ElectricalDesignView", launchMsg, "warning");
            }
        }
        catch (FileNotFoundException ex)
        {
            StatusText = "未找到 OpenCADStudio 可执行文件。";
            LogService.Instance.AddLog("ElectricalDesignView", ex.Message, "error");
            MessageBox.Show(ex.Message, "未找到 CAD 引擎", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        catch (Exception ex)
        {
            StatusText = $"批量导出 DWG 失败：{ex.Message}";
            LogService.Instance.AddLog("ElectricalDesignView", StatusText, "error");
            MessageBox.Show($"按项目批量导出 CAD DWG 失败：\n\n{ex.Message}", "导出 DWG 失败",
                MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    /// <summary>把项目名清理成合法文件名（去掉路径分隔符与首尾空白）</summary>
    private static string SanitizeFileName(string name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var sb = new StringBuilder((name ?? string.Empty).Trim());
        foreach (var ch in invalid) sb.Replace(ch, '_');
        var s = sb.ToString().Trim();
        return string.IsNullOrEmpty(s) ? "电气项目" : s;
    }

    /// <summary>
    /// ExecuteScriptAsync 的返回值本身是一段 JSON：函数返回字符串时会多一层引号与转义，
    /// 这里统一还原为原始文本（若返回的是对象则原样返回）。
    /// </summary>
    private static string DecodeScriptString(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return string.Empty;
        var s = raw.Trim();
        if (s.Length >= 2 && s.StartsWith("\""))
        {
            try { return JsonSerializer.Deserialize<string>(s) ?? string.Empty; }
            catch { return s; }
        }
        return s;
    }

    // 图框编辑
    private async Task ExecuteSaveTitleBlockAsync()
    {
        if (!IsCanvasReady) return;

        var fieldMap = new Dictionary<string, string>
    {
        { "tCompany", TbCompany },
        { "valDesign", TbDesign },
        { "valCheck", TbCheck },
        { "valAudit", TbAudit },
        { "valMainTitle", TbMainTitle },
        { "valSubTitle", TbSubTitle },
        { "valDocNo", TbDocNo },
        { "valProjNo", TbProjNo },
        { "valDate", TbDate }
    };

        var json = JsonSerializer.Serialize(fieldMap);
        var escaped = JsonSerializer.Serialize(json);

        await RunScriptAsync($"window.updateSheetTitleBlock(JSON.parse({escaped}));");

        // 同步更新到当前 Tab 的元数据中，保存工程文件时不丢失
        if (CurrentTab != null)
        {
            CurrentTab.Metadata.Title = TbMainTitle;
            CurrentTab.Metadata.Author = TbDesign;
            CurrentTab.Metadata.Company = TbCompany;
        }

        StatusText = "已同步保存图纸标题栏信息！";
    }

    //旋转
    private async Task ExecuteRotateAsync(string? angleStr)
    {
        if (!IsCanvasReady || !SelectedComponent.IsNodeSelected) return;

        var angle = int.TryParse(angleStr, out var val) ? val : 90;
        var cellId = JsonSerializer.Serialize(SelectedComponent.Id);

        await RunScriptAsync($"window.rotateSelectedComponent({cellId}, {angle});");
        StatusText = $"已旋转元件: {SelectedComponent.Name} ({angle}°)";
        LogService.Instance.AddLog("ElectricalDesignView", StatusText, "success");

    }

    //镜像 
    private async Task ExecuteFlipAsync(string orientation)
    {
        if (!IsCanvasReady || !SelectedComponent.IsNodeSelected) return;

        var cellId = JsonSerializer.Serialize(SelectedComponent.Id);
        if (orientation == "H")
        {
            await RunScriptAsync($"window.flipComponentHorizontal({cellId});");
            StatusText = $"已水平镜像: {SelectedComponent.Name}";
        }
        else
        {
            await RunScriptAsync($"window.flipComponentVertical({cellId});");
            StatusText = $"已垂直镜像: {SelectedComponent.Name}";
        }
    }

    // 纯文字视觉避让微调 (dx, dy)
    private async Task ExecuteUpdatePortLabelOffsetAsync(PortItemModel? port)
    {
        if (port == null || !IsCanvasReady || !SelectedComponent.IsNodeSelected) return;

        var cellId = JsonSerializer.Serialize(SelectedComponent.Id);
        var portId = JsonSerializer.Serialize(port.Id);

        // 仅调用纯视觉 dx/dy 接口
        await RunScriptAsync(
            $"window.updateCellPortLabelOffset({cellId}, {portId}, {port.OffsetX}, {port.OffsetY});");

        StatusText = $"已微调端口 [{port.Id}] 标签偏移至: (dx: {port.OffsetX}, dy: {port.OffsetY})";
        LogService.Instance.AddLog("ElectricalDesignView", StatusText, "success");

    }

    // 仅修改端子显示名称（如 13 -> 23）
    private async Task ExecuteUpdatePortLabelAsync(PortItemModel? port)
    {
        if (port == null || !IsCanvasReady || !SelectedComponent.IsNodeSelected) return;

        var cellId = JsonSerializer.Serialize(SelectedComponent.Id);
        var portId = JsonSerializer.Serialize(port.Id);
        var newText = JsonSerializer.Serialize(port.Name);

        // 仅调用改文本接口
        await RunScriptAsync(
            $"window.updateCellPortLabel({cellId}, {portId}, {newText});");

        StatusText = $"已修改端口 [{port.Id}] 标签为: {port.Name}";
        LogService.Instance.AddLog("ElectricalDesignView", StatusText, "success");

    }

    // 修改端口物理坐标 (X, Y)
    private async Task ExecuteUpdatePortPositionAsync(PortItemModel? port)
    {
        if (port == null || !IsCanvasReady || !SelectedComponent.IsNodeSelected) return;

        var cellId = JsonSerializer.Serialize(SelectedComponent.Id);
        var portId = JsonSerializer.Serialize(port.Id);

        // 仅调用改坐标接口
        await RunScriptAsync(
            $"window.updateCellPortPosition({cellId}, {portId}, {port.X}, {port.Y});");

        StatusText = $"已移动端口 [{port.Id}] 物理坐标至: ({port.X}, {port.Y})";
        LogService.Instance.AddLog("ElectricalDesignView", StatusText, "success");

    }

    // =====================================================================
    // 系统图「格兰头（电缆进线口）」端口管理 + 电缆标记快速放置
    // =====================================================================

    /// <summary>在选中的系统符号上添加一个格兰头端口（side: top/bottom/left/right）。</summary>
    private async Task ExecuteAddGlandPortAsync(string? side)
    {
        if (!IsCanvasReady) return;
        var s = string.IsNullOrWhiteSpace(side) ? "bottom" : side.Trim().ToLowerInvariant();
        if (s != "top" && s != "bottom" && s != "left" && s != "right") s = "bottom";

        if (!SelectedComponent.IsNodeSelected || string.IsNullOrEmpty(SelectedComponent.Id))
        {
            StatusText = "请先在画布上选中一个系统符号（如控制箱），再加格兰头";
            LogService.Instance.AddLog("ElectricalDesignView", StatusText, "notice");
            return;
        }

        var cellId = JsonSerializer.Serialize(SelectedComponent.Id);
        var sideJson = JsonSerializer.Serialize(s);
        var res = await RunScriptAsync(
            $"JSON.stringify(window.addGlandPortToCell({cellId}, {sideJson}))");

        var symName = string.IsNullOrEmpty(SelectedComponent.SymbolName)
            ? (SelectedComponent.SymbolType ?? "系统符号") : SelectedComponent.SymbolName;

        // 优先用前端返回的 message（含"该侧共 N 个，已均匀分布"），拿不到再回退
        string? frontMsg = null;
        try
        {
            var inner = JsonSerializer.Deserialize<string>(res ?? string.Empty);
            if (!string.IsNullOrWhiteSpace(inner))
            {
                using var doc = JsonDocument.Parse(inner);
                if (doc.RootElement.TryGetProperty("message", out var m)) frontMsg = m.GetString();
            }
        }
        catch { /* 非预期返回走回退文案 */ }

        StatusText = string.IsNullOrWhiteSpace(frontMsg)
            ? $"已在「{symName}」添加格兰头（{GlandSideLabel(s)}）"
            : $"「{symName}」{frontMsg}";
        LogService.Instance.AddLog("ElectricalDesignView", $"格兰头端口添加: {res}", "success");

        // 端口新增后刷新属性面板端口列表
        await RefreshSelectedPortsAsync();
    }

    private static string GlandSideLabel(string side) => side switch
    {
        "top" => "上",
        "left" => "左",
        "right" => "右",
        _ => "下",
    };

    /// <summary>删除一个格兰头端口。</summary>
    private async Task ExecuteRemoveGlandPortAsync(PortItemModel? port)
    {
        if (!IsCanvasReady || port == null) return;
        if (!SelectedComponent.IsNodeSelected || string.IsNullOrEmpty(SelectedComponent.Id)) return;

        var cellId = JsonSerializer.Serialize(SelectedComponent.Id);
        var portId = JsonSerializer.Serialize(port.Id);
        await RunScriptAsync(
            $"JSON.stringify(window.removeGlandPortFromCell({cellId}, {portId}))");

        StatusText = $"已删除格兰头端口 [{port.Id}]";
        LogService.Instance.AddLog("ElectricalDesignView", StatusText, "success");

        await RefreshSelectedPortsAsync();
    }

    /// <summary>进入「放置端口」交互模式：在系统符号上单击落一个格兰头（再点一次退出）。</summary>
    private async Task ExecuteToggleGlandPlacementAsync()
    {
        if (!IsCanvasReady) return;
        _isGlandPlacementMode = !_isGlandPlacementMode;
        var arg = _isGlandPlacementMode ? "\"auto\"" : "null";
        await RunScriptAsync($"window.setGlandPlacementMode({arg});");
        StatusText = _isGlandPlacementMode
            ? "放置端口模式：在系统符号（如控制箱）上单击即可添加格兰头（电缆进线口），Esc / 右键退出"
            : "已退出放置端口模式";
        LogService.Instance.AddLog("ElectricalDesignView", StatusText, "notice");
    }

    /// <summary>
    /// 双击系统符号 → 打开「控制箱属性」对话框（箱型 / 尺寸 / 格兰头数量），
    /// 确定后调用前端 window.applySystemSymbolProps 落画布（尺寸变了四侧自动重排）。
    /// </summary>
    /// <summary>
    /// 双击系统符号（控制箱）→ 打开**全局**「元件属性」对话框（DevicePropertiesDialog 的
    /// 「控制箱」Tab：顶部箱型下拉、底部格兰头数量）。2026-10-23 用户要求：移除独立的
    /// 「控制箱属性」弹窗，合并到全局元件属性弹窗。
    /// </summary>
    private async Task OpenSystemSymbolPropsDialogAsync(JsonElement root)
    {
        var cellId = root.TryGetProperty("cellId", out var c) ? (c.GetString() ?? "") : "";
        if (string.IsNullOrEmpty(cellId)) return;
        var label = root.TryGetProperty("label", out var lb) ? (lb.GetString() ?? "") : "";
        var symbolType = root.TryGetProperty("symbolType", out var st) ? (st.GetString() ?? "") : "";
        await ShowDevicePropertiesDialogAsync(cellId, label, "", "", symbolType);
    }

    /// <summary>
    /// 从画布重新拉取图元实况填充 SelectedComponentInfo（「重置」按钮用：
    /// 位号/规格/角度是 XAML TwoWay 直绑画布实例的，撤销未应用修改只能重拉覆盖）。
    /// </summary>
    public Task RefreshDisplayInfoFromCanvasAsync(SelectedComponentInfo info) =>
        TryFillDisplayInfoFromCanvasAsync(info);

    /// <summary>
    /// 全局元件属性对话框「显示」Tab 属性排列的保存通道：线宽 / 线颜色 / XY 坐标
    /// （前端单路径改 attrs / setPosition，不动其它属性）。
    /// </summary>
    public async Task ApplyComponentLineStyleFromDialogAsync(SelectedComponentInfo info, double? lineWidth,
        string? lineColor, double? posX, double? posY)
    {
        if (!IsCanvasReady || info == null) return;
        var idJson = JsonSerializer.Serialize(info.Id);
        var any = false;
        if (lineWidth.HasValue || !string.IsNullOrWhiteSpace(lineColor))
        {
            any = true;
            var wJson = lineWidth.HasValue ? lineWidth.Value.ToString(System.Globalization.CultureInfo.InvariantCulture) : "null";
            var cJson = JsonSerializer.Serialize(lineColor ?? "");
            await RunScriptAsync(
                $"JSON.stringify(window.setComponentLineStyle({idJson}, {wJson}, {cJson}))");
        }
        if (posX.HasValue || posY.HasValue)
        {
            any = true;
            var xJson = (posX ?? info.PositionX).ToString(System.Globalization.CultureInfo.InvariantCulture);
            var yJson = (posY ?? info.PositionY).ToString(System.Globalization.CultureInfo.InvariantCulture);
            await RunScriptAsync(
                $"JSON.stringify(window.setComponentPosition({idJson}, {xJson}, {yJson}))");
        }
        if (any)
        {
            StatusText = "元件显示属性已更新（线宽/线颜色/位置）";
            await RefreshSelectedPortsAsync();
        }
    }

    /// <summary>
    /// 全局元件属性对话框「控制箱」Tab 的保存通道：调用前端 window.applySystemSymbolProps
    /// 落画布（尺寸走直接几何 + 端口/格兰头按新尺寸重排）。
    /// </summary>
    public async Task ApplySystemSymbolPropsFromDialogAsync(SelectedComponentInfo info, double width, double height,
        string cabinetType, int glandTop, int glandBottom, int glandLeft, int glandRight)
    {
        if (!IsCanvasReady || info == null) return;
        var props = new
        {
            width,
            height,
            cabinetType,
            glands = new { top = glandTop, bottom = glandBottom, left = glandLeft, right = glandRight },
        };
        var json = JsonSerializer.Serialize(props, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });
        var res = await RunScriptAsync(
            $"JSON.stringify(window.applySystemSymbolProps({JsonSerializer.Serialize(info.Id)}, {json}))");
        // ★ 状态栏回显实际生效值 —— 用户可直接确认参数是否传到位（排查"改了没反应"）
        StatusText = $"控制箱属性已更新：{width:0}×{height:0}，格兰头 " +
                     $"上{glandTop}/下{glandBottom}/左{glandLeft}/右{glandRight}";
        LogService.Instance.AddLog("ElectricalDesignView", $"控制箱属性更新: {res}", "success");
        await RefreshSelectedPortsAsync();
    }

    /// <summary>
    /// 属性对话框「PLC 插头号」的保存通道（2026-11-14 用户需求）。
    /// ★ 只写 `pinText` / `pinText2` 丝印 —— **不碰端口标签/通道地址**：
    ///   插头号（`-X10:6`）与连接点代号（= 端口标签 = PLC 地址 `I0.0`）是两回事（铁律 134）。
    /// ★ 模拟量（AI / AQ）有两个端子 ⇒ 两个插头号不同；数字量只有一个，
    ///   此时 <paramref name="plugNumber2"/> 传 null（前端据此完全不碰 pinText2）。
    /// 前端会再校验该元件是否真有插头号，没有则返回 ok=false，这里只回显状态。
    /// </summary>
    public async Task SetPlcPlugNumberFromDialogAsync(SelectedComponentInfo info, string? plugNumber, string? plugNumber2 = null)
    {
        if (!IsCanvasReady || info == null || string.IsNullOrWhiteSpace(info.Id)) return;
        var idJson = JsonSerializer.Serialize(info.Id);
        var vJson = JsonSerializer.Serialize(plugNumber ?? "");
        var arg2 = plugNumber2 == null ? "undefined" : JsonSerializer.Serialize(plugNumber2);
        var res = await RunScriptAsync($"JSON.stringify(window.setPlcPlugNumber({idJson}, {vJson}, {arg2}))");
        info.PlugNumber = plugNumber ?? "";
        if (plugNumber2 != null) info.PlugNumber2 = plugNumber2;
        StatusText = string.IsNullOrWhiteSpace(plugNumber)
            ? "PLC 插头号已清空"
            : (plugNumber2 == null
                ? $"PLC 插头号已更新：{plugNumber}"
                : $"PLC 插头号已更新：{plugNumber} / {plugNumber2}");
        LogService.Instance.AddLog("ElectricalDesignView", $"PLC 插头号更新: {res}", "success");
        await RefreshSelectedPortsAsync();
    }

    private bool _isGlandPlacementMode;
    /// <summary>快速放置电缆标记文本（内置常用型号）。</summary>
    private async Task ExecutePlaceCableMarkerAsync(string? spec)
    {
        if (!IsCanvasReady) return;
        var sp = string.IsNullOrWhiteSpace(spec) ? "3x2.5mm²" : spec.Trim();
        var specJson = JsonSerializer.Serialize(sp);
        await RunScriptAsync(
            $"JSON.stringify(window.placeCableMarker({specJson}))");

        StatusText = $"已放置电缆标记：{sp}";
        LogService.Instance.AddLog("ElectricalDesignView", StatusText, "success");
    }

    /// <summary>向前端索取当前选中元件的端口列表并刷新属性面板。</summary>
    private async Task RefreshSelectedPortsAsync()
    {
        if (!IsCanvasReady || string.IsNullOrEmpty(SelectedComponent.Id)) return;
        var cellId = JsonSerializer.Serialize(SelectedComponent.Id);
        await RunScriptAsync(
            $"(window.notifyNodeSelected && window.notifyNodeSelected(window.graph && window.graph.getCellById({cellId})));");
    }


    private async Task ExecuteApplyTextLayoutAsync()
    {
        if (!IsCanvasReady || !SelectedComponent.IsNodeSelected) return;

        var cellId = JsonSerializer.Serialize(SelectedComponent.Id);

        // 1. 同步位号位置大小
        var labelPayload = JsonSerializer.Serialize(new
        {
            x = SelectedComponent.LabelX,
            y = SelectedComponent.LabelY,
            fontSize = SelectedComponent.LabelFontSize
        });
        await RunScriptAsync(
            $"window.updateElementTextLayout({cellId}, 'label', {labelPayload});");

        // 2. 同步规格文字位置大小
        var specPayload = JsonSerializer.Serialize(new
        {
            x = SelectedComponent.SpecX,
            y = SelectedComponent.SpecY,
            fontSize = SelectedComponent.SpecFontSize
        });
        await RunScriptAsync(
            $"window.updateElementTextLayout({cellId}, 'spec', {specPayload});");

        StatusText = "已更新图元文字排版";
        LogService.Instance.AddLog("ElectricalDesignView", StatusText, "success");

    }

    // 批量删除
    private async Task ExecuteDeleteSelectedAsync()
    {
        if (!IsCanvasReady) return;

        // 无论选了几个，直接调 JS 的批量删除
        await RunScriptAsync("window.deleteSelectedCells();");
        StatusText = "已删除选中图元";
        LogService.Instance.AddLog("ElectricalDesignView", StatusText, "success");

    }

    // 框选删除
    private async void ExecuteSelectComponentType(string typeId)
    {
        if (!IsCanvasReady || string.IsNullOrEmpty(typeId)) return;

        // ★ 强限定：图纸类型必须与符号种类一致，否则拒绝进入放置模式
        var sheetKind = CurrentTab != null ? ResolveSheetKind(CurrentTab) : _toolboxKind;
        if (!ElectricalCatalog.IsAllowedOnSheet(typeId, sheetKind))
        {
            var wanted = ElectricalCatalog.KindSymbolName(sheetKind);
            var actual = ElectricalCatalog.KindSymbolName(ElectricalCatalog.ResolveKindOfType(typeId));
            StatusText = $"放置被拒绝：当前是【{ElectricalCatalog.KindDisplayName(sheetKind)}】，只能放置{wanted}（“{typeId}”属于{actual}）";
            LogService.Instance.AddLog("ElectricalDesignView", StatusText, "alert");
            return;
        }

        _pendingComponentType = typeId;
        StatusText = $"已选中元件「{typeId}」，请点击画布放置（Esc 取消）";

        // 通知前端进入“待放置”模式：鼠标移到画布上时可以显示一个跟随的预览方框（可选）
        var escaped = JsonSerializer.Serialize(typeId);
        await RunScriptAsync($"window.setPendingComponent({escaped});");

        // ★ 把键盘焦点交还给 WebView：否则焦点仍停留在左侧元件列表上，
        //   Tab（旋转放置预览）/ Esc（取消放置）/ 方向键 都会被 WPF 列表消费掉。
        _canvas?.Focus();
    }

    // 单个删除
    private void ExecuteDeleteComponent(ComponentTemplate template)
    {
        if (template == null || template.IsBuiltIn) return;

        ElectricalCatalog.Delete(template.Id);

        // 重新加载到内存并推送到 Web 前端
        LoadComponentTemplates();
        _ = SendCustomLibraryToWebViewAsync();

        StatusText = $"已删除元件: {template.Name}";
        LogService.Instance.AddLog("ElectricalDesignView", StatusText, "success");
    }

    // 编辑
    private async Task ExecuteEditComponentAsync(ComponentTemplate template)
    {
        if (template == null || template.IsBuiltIn) return;

        var tcs = new TaskCompletionSource<ComponentTemplate?>();

        // 将要编辑的旧数据传给弹窗
        var parameters = new DialogParameters { { "EditTarget", template } };

        _dialogService.Show("ManualComponentDialog", parameters, r =>
        {
            if (r.Result == ButtonResult.OK)
                tcs.SetResult(r.Parameters.GetValue<ComponentTemplate>("Template"));
            else
                tcs.SetResult(null);
        });

        var updatedTemplate = await tcs.Task;
        if (updatedTemplate == null) return;

        // 保持原来的 Id 和 SVG，防止引用失效
        updatedTemplate.Id = template.Id;
        updatedTemplate.SvgMarkup = template.SvgMarkup;

        await AddCustomComponentAsync(updatedTemplate);
        StatusText = $"已更新元件: {updatedTemplate.Name}";
        LogService.Instance.AddLog("ElectricalDesignView", StatusText, "success");
    }

    // 将 OpenCADStudio 返回的图元数组解析并构造为标准电气元件模型
    public async Task PickPinsInCadAsync(string cadFilePath)
    {
        // 交互式选点需要原生 CAD 桌面窗口，这里 intentionally 以 GUI 模式带文件启动
        // （与 REST 无头单开规则不同，见 OpenCadStudioClient.StartAsync 注释）
        var cadExePath = ElectricalCadExportService.ResolveCadExePath();
        if (string.IsNullOrEmpty(cadExePath))
        {
            throw new FileNotFoundException("找不到 OpenCADStudio 可执行文件。请设置环境变量 OPENCADSTUDIO_EXE 指向引擎路径。");
        }

        // await using：Dispose 内部要同步等待 HTTP 丢弃文档，
        // 若在 UI 线程上用同步 using 会 sync-over-async 死锁（UI 卡死）
        await using var client = new OpenCadStudioClient(port: 8090);
        await client.StartAsync(cadExePath, cadFilePath);

        // 交互式标定 3 个引脚
        for (int i = 1; i <= 3; i++)
        {
            StatusText = $"请在 CAD 窗口中点击第 {i} 个引脚位置 (按 Esc 退出)...";
            var (cancelled, x, y) = await client.PickPointAsync($"点击第 {i} 个引脚端点");
            if (cancelled) break;

            // 直接拿到精准的工程坐标
            LogService.Instance.AddLog("ElectricalDesignView", $"成功标定引脚 {i}: ({x}, {y})", "success");
        }
    }

    private static string InferGroup(double x, double y, double w, double h)
    {
        // 简单按元件包围盒边缘距离判断引脚归属方向，用于连线路由分组
        double distTop = y, distBottom = h - y, distLeft = x, distRight = w - x;
        double min = Math.Min(Math.Min(distTop, distBottom), Math.Min(distLeft, distRight));
        if (min == distTop) return "top";
        if (min == distBottom) return "bottom";
        if (min == distLeft) return "left";
        return "right";
    }

    // 处理元件选中
    private void HandleNodeSelected(JsonElement root)
    {
        // 点击空白处 / 点击导线时 JS 会传 id:null，清空面板
        if (!root.TryGetProperty("id", out var idEl) || idEl.ValueKind == JsonValueKind.Null)
        {
            SelectedComponent = new SelectedComponentInfo();
            return;
        }

        var id = root.GetProperty("id").GetString() ?? "";
        var symbolType = root.TryGetProperty("symbolType", out var stEl) ? stEl.GetString() : null;

        var info = new SelectedComponentInfo
        {
            Id = id,
            IsNodeSelected = true,
            IsEdgeSelected = false,
            IsTerminalSelected = false,
            IsSystemSymbol = root.TryGetProperty("isSystemSymbol", out var sysEl) && sysEl.ValueKind == JsonValueKind.True,
            CabinetType = root.TryGetProperty("cabinetType", out var ctEl) ? (ctEl.GetString() ?? "") : "",
            GlandTop = root.TryGetProperty("glands", out var gEl) && gEl.ValueKind == JsonValueKind.Object && gEl.TryGetProperty("top", out var gtEl) && gtEl.ValueKind == JsonValueKind.Number ? gtEl.GetInt32() : 0,
            GlandBottom = root.TryGetProperty("glands", out var gEl2) && gEl2.ValueKind == JsonValueKind.Object && gEl2.TryGetProperty("bottom", out var gbEl) && gbEl.ValueKind == JsonValueKind.Number ? gbEl.GetInt32() : 0,
            GlandLeft = root.TryGetProperty("glands", out var gEl3) && gEl3.ValueKind == JsonValueKind.Object && gEl3.TryGetProperty("left", out var glEl) && glEl.ValueKind == JsonValueKind.Number ? glEl.GetInt32() : 0,
            GlandRight = root.TryGetProperty("glands", out var gEl4) && gEl4.ValueKind == JsonValueKind.Object && gEl4.TryGetProperty("right", out var grEl) && grEl.ValueKind == JsonValueKind.Number ? grEl.GetInt32() : 0,
            PositionX = root.TryGetProperty("posX", out var pxEl) && pxEl.ValueKind == JsonValueKind.Number ? pxEl.GetDouble() : 0,
            PositionY = root.TryGetProperty("posY", out var pyEl) && pyEl.ValueKind == JsonValueKind.Number ? pyEl.GetDouble() : 0,
            // ★ PLC 插头号（pinText 丝印）：只有声明了该图元的符号才有 → 弹窗据此显示/隐藏字段
            IsPlcIo = root.TryGetProperty("isPlcIo", out var plcIoEl) && plcIoEl.ValueKind == JsonValueKind.True,
            PlugNumber = root.TryGetProperty("plugNumber", out var plugEl) && plugEl.ValueKind == JsonValueKind.String
                ? (plugEl.GetString() ?? "") : "",
            // ★ 第二个插头号：只有模拟量（AI/AQ，双端口）才有，数字量恒为空串
            PlugNumber2 = root.TryGetProperty("plugNumber2", out var plug2El) && plug2El.ValueKind == JsonValueKind.String
                ? (plug2El.GetString() ?? "") : "",
            LineWidth = root.TryGetProperty("lineWidth", out var lwEl) && lwEl.ValueKind == JsonValueKind.Number ? lwEl.GetDouble() : 0,
            LineColor = root.TryGetProperty("lineColor", out var lcEl) ? (lcEl.GetString() ?? "") : "",
            Name = root.TryGetProperty("label", out var labelEl) ? labelEl.GetString() ?? "" : "",
            Width = root.TryGetProperty("width", out var wEl) ? wEl.GetDouble() : 0,
            Height = root.TryGetProperty("height", out var hEl) ? hEl.GetDouble() : 0,
            SymbolType = symbolType,
        };

        if (root.TryGetProperty("scale", out var scaleEl))
        {
            info.Scale = scaleEl.GetDouble();
        }
        else
        {
            info.Scale = 1.0;
        }

        // Category 这种分类信息前端不知道，反查 C# 已加载的元件清单（内置+自定义统一在 ComponentTemplates 里）

        if (!string.IsNullOrEmpty(symbolType))
        {
            var matched = ComponentTemplates.FirstOrDefault(t => t.Id == symbolType);
            if (matched != null)
            {
                info.Category = matched.Category;
                info.SymbolName = matched.Name;
                info.TextScale = matched.TextScale; // 新增：滑块初始值来自已保存的模板

            }
        }

        if (root.TryGetProperty("attributes", out var attrsEl))
        {
            foreach (var prop in attrsEl.EnumerateObject())
                info.Attributes.Add(new AttributeRow { Key = prop.Name, Value = prop.Value.GetString() ?? "" });
        }

        // 解析文字排版坐标
        if (root.TryGetProperty("textLayout", out var layoutEl))
        {
            info.LabelX = layoutEl.TryGetProperty("labelX", out var lx) ? lx.GetDouble() : 0;
            info.LabelY = layoutEl.TryGetProperty("labelY", out var ly) ? ly.GetDouble() : 0;
            info.LabelFontSize = layoutEl.TryGetProperty("labelFontSize", out var lfs) ? lfs.GetDouble() : 11;

            info.SpecX = layoutEl.TryGetProperty("specX", out var sx) ? sx.GetDouble() : 0;
            info.SpecY = layoutEl.TryGetProperty("specY", out var sy) ? sy.GetDouble() : 0;
            info.SpecFontSize = layoutEl.TryGetProperty("specFontSize", out var sfs) ? sfs.GetDouble() : 9;

            // ★ 「显示」Tab 真实图形属性（颜色 / 角度）
            if (layoutEl.TryGetProperty("labelColor", out var lc) && !string.IsNullOrWhiteSpace(lc.GetString()))
                info.LabelColorHex = lc.GetString()!;
            if (layoutEl.TryGetProperty("specColor", out var sc) && !string.IsNullOrWhiteSpace(sc.GetString()))
                info.SpecColorHex = sc.GetString()!;
            if (layoutEl.TryGetProperty("rotation", out var rot))
                info.RotationAngle = rot.GetDouble();
            info.HasDisplayInfo = true;   // 拿到了实况 → 允许回写显示排版
        }

        // 解析端口列表
        info.Ports.Clear();
        if (root.TryGetProperty("ports", out var portsEl) && portsEl.ValueKind == JsonValueKind.Array)
        {
            foreach (var p in portsEl.EnumerateArray())
            {
                info.Ports.Add(new PortItemModel
                {
                    Id = p.GetProperty("id").GetString() ?? "",
                    Name = p.TryGetProperty("name", out var n) ? n.GetString() ?? "" : "",
                    X = p.TryGetProperty("x", out var x) ? x.GetDouble() : 0,
                    Y = p.TryGetProperty("y", out var y) ? y.GetDouble() : 0,
                    OffsetX = p.TryGetProperty("offsetX", out var ox) ? ox.GetDouble() : 0,
                    OffsetY = p.TryGetProperty("offsetY", out var oy) ? oy.GetDouble() : 0,
                    Group = p.TryGetProperty("group", out var grp) ? grp.GetString() ?? "" : "",
                    IsGland = p.TryGetProperty("isGland", out var gld) && gld.ValueKind == JsonValueKind.True,
                });
            }
        }

        SelectedComponent = info; // 整体替换触发一次性通知，Attributes 集合也一起随对象刷新
    }

    // =====================================================================
    // 放置元件后弹出「元件属性」对话框（需求：放置元件时弹出对话框修改元件属性）
    // =====================================================================
    private bool _suppressPlacementDialog;

    private bool _isPlacementDialogEnabled = true;
    /// <summary>是否在放置元件后自动弹出属性对话框（Ribbon 可一键开关）。</summary>
    public bool IsPlacementDialogEnabled
    {
        get => _isPlacementDialogEnabled;
        set
        {
            if (SetProperty(ref _isPlacementDialogEnabled, value))
            {
                _suppressPlacementDialog = !value;
                RaisePropertyChanged(nameof(PlacementDialogButtonText));
            }
        }
    }

    public string PlacementDialogButtonText => _isPlacementDialogEnabled ? "放置弹窗：开" : "放置弹窗：关";

    // ★ 同一时刻只允许一个「放置属性」弹窗，避免连点时叠窗导致重入
    private bool _placementDialogOpen;

    private async Task HandleComponentPlacedAsync(JsonElement root, bool ignoreSuppress = false)
    {
        if (!ignoreSuppress && (_suppressPlacementDialog || !_isPlacementDialogEnabled)) return;
        try
        {
            // ── ① 先把 JSON 数据全部取出 ─────────────────────────────────
            //   外层 CoreWebView2_WebMessageReceived 里的 `using (JsonDocument)` 会在
            //   回调返回后立即释放文档；一旦我们 await 之后再碰 root，就会抛
            //   ObjectDisposedException（这正是"概率性崩溃"的来源之一）。
            var id = root.TryGetProperty("id", out var idEl) ? idEl.GetString() : null;
            if (string.IsNullOrEmpty(id)) return;
            var placedId = id!;

            var symbolType = root.TryGetProperty("symbolType", out var stEl) ? stEl.GetString() ?? "" : "";
            var label = root.TryGetProperty("label", out var lbEl) ? lbEl.GetString() ?? "" : "";

            var attrs = new Dictionary<string, string>();
            if (root.TryGetProperty("attributes", out var attrEl) && attrEl.ValueKind == JsonValueKind.Object)
            {
                foreach (var p in attrEl.EnumerateObject())
                    attrs[p.Name] = p.Value.ValueKind == JsonValueKind.String ? p.Value.GetString() ?? "" : p.Value.ToString();
            }

            // ── ② 绝不在这个回调里同步开窗 ───────────────────────────────
            //   本方法由 WebView2 的 WebMessageReceived 触发，此时仍身处 WebView2 的
            //   消息泵内部；在这里同步 Show() 一个新的 Topmost 窗口会与 WebView2 的
            //   消息循环重入，偶发直接崩溃。统一切回 UI 队列（Background 优先级）
            //   的下一次派发再开窗，回调立即返回。
            var dispatcher = Application.Current?.Dispatcher;
            if (dispatcher != null && !dispatcher.CheckAccess())
            {
                dispatcher.BeginInvoke(
                    new Action(() => _ = ShowPlacedComponentDialogAsync(placedId, symbolType, label, attrs, ignoreSuppress)),
                    System.Windows.Threading.DispatcherPriority.Background);
                return;
            }
            if (dispatcher != null)
            {
                // 已在 UI 线程：让出一帧，确保 WebView2 回调先返回
                await dispatcher.InvokeAsync(() => { }, System.Windows.Threading.DispatcherPriority.Background);
            }

            await ShowPlacedComponentDialogAsync(placedId, symbolType, label, attrs);
        }
        catch (Exception ex)
        {
            LogService.Instance.AddLog("ElectricalDesignView", $"放置属性弹窗异常: {ex.Message}", "error");
        }
    }

    /// <summary>真正创建并显示「元件属性」弹窗（只在 UI 线程、且已脱离 WebView2 回调后调用）。</summary>
    private async Task ShowPlacedComponentDialogAsync(string id, string symbolType, string label, Dictionary<string, string> attrs, bool ignoreSuppress = false)
    {
        if (!ignoreSuppress && (_suppressPlacementDialog || !_isPlacementDialogEnabled)) return;
        if (_placementDialogOpen) return;   // 重入守卫：连点放置时不叠窗

        _placementDialogOpen = true;
        try
        {
            var placedTemplate = ComponentTemplates.FirstOrDefault(t => t.Id == symbolType);
            var displayName = symbolType == "Cable_Definition_Line"
                ? "电缆"
                : (placedTemplate?.Name ?? symbolType);

            // ★ 放置场景：构造临时画布信息实例（与右侧属性面板同构），
            //   对话框的「元件(画布)」Tab 直接编辑它，确定后走统一回写通道落画布。
            var canvasInfo = new SelectedComponentInfo
            {
                Id = id,
                Name = label,
                SymbolType = symbolType,
                SymbolName = displayName,
                // ★ 2026-10-24 修「放置箱弹出的属性没有控制箱 tab，双击才有」：
                //   放置场景的 canvasInfo 是宿主临时构造的（双击走前端 JSON 才有 isSystemSymbol），
                //   不补这一位 ⇒ IsCabinetMode 恒 false ⇒ 「控制箱」Tab 不显示（箱型/格兰头没法在放置时设）。
                IsSystemSymbol = !string.IsNullOrWhiteSpace(symbolType)
                    && symbolType.StartsWith("Sys_", StringComparison.OrdinalIgnoreCase),
                // ★ 模板分类（真实数据）：「符号数据」Tab 的「类别」字段按 图纸类型: 分类 推导，
                //   没有它放置场景只能显示空/假值。
                Category = placedTemplate?.Category ?? "",
                IsNodeSelected = true
            };
            foreach (var kv in attrs)
                canvasInfo.Attributes.Add(new AttributeRow { Key = kv.Key, Value = kv.Value });
            if (canvasInfo.Attributes.Count == 0)
                canvasInfo.Attributes.Add(new AttributeRow { Key = "型号", Value = "" });

            // ★ 放置场景：先把刚落上图元的**真实**显示参数（文字坐标/字号/颜色/旋转角）
            //   拉回来填进这个临时实例 —— 否则「显示」Tab 只有默认值，改 X/Y/字号不生效，
            //   而且 RotationAngle 默认 0 会把用户刚转好方向的图元转回 0 度。
            await TryFillDisplayInfoFromCanvasAsync(canvasInfo);

            // ★ 需求1：与双击元件走**同一个窗口**（DevicePropertiesDialog）与同一套回写通道，
            //   唯一差别是 PlacementMode=true（多一个「此后不再弹窗」勾选）。
            await ShowDevicePropertiesCoreAsync(canvasInfo, displayName, placementMode: true);
        }
        catch (Exception ex)
        {
            LogService.Instance.AddLog("ElectricalDesignView", $"放置属性弹窗异常: {ex.Message}", "error");
        }
        finally
        {
            _placementDialogOpen = false;
        }
    }

    /// <summary>
    /// 放置场景专用：调用前端 <c>window.getCellDisplayInfo(id)</c> 把刚落上图元的真实图形参数
    /// （位号文字 / 规格文字的 X·Y·字号·颜色 + 旋转角）填进临时 SelectedComponentInfo，
    /// 让「显示」Tab 一开窗就是实况值，且确认后的回写是幂等的（绝对角 == 当前角 → delta 0）。
    /// 拉不到（画布未就绪 / 非节点）就保持 HasDisplayInfo=false，回写通道自动跳过排版，
    /// 不会把图元文字挪到原点。
    /// </summary>
    private async Task TryFillDisplayInfoFromCanvasAsync(SelectedComponentInfo info)
    {
        if (!IsCanvasReady || info == null || string.IsNullOrEmpty(info.Id)) return;
        try
        {
            var json = await RunScriptAsync(
                $"JSON.stringify(window.getCellDisplayInfo({JsonSerializer.Serialize(info.Id)}))");
            var raw = JsonSerializer.Deserialize<string>(json);   // ExecuteScriptAsync 返回 JS 值的 JSON 字面量
            if (string.IsNullOrWhiteSpace(raw) || raw == "null") return;

            using var doc = JsonDocument.Parse(raw);
            var r = doc.RootElement;
            if (r.ValueKind != JsonValueKind.Object) return;

            if (r.TryGetProperty("label", out var lb) && lb.ValueKind == JsonValueKind.String)
            {
                var labelText = lb.GetString();
                if (!string.IsNullOrWhiteSpace(labelText)) info.Name = labelText!;
            }

            info.LabelX = r.TryGetProperty("labelX", out var lx) ? lx.GetDouble() : 0;
            info.LabelY = r.TryGetProperty("labelY", out var ly) ? ly.GetDouble() : 0;
            info.LabelFontSize = r.TryGetProperty("labelFontSize", out var lfs) && lfs.GetDouble() > 0 ? lfs.GetDouble() : 11;
            info.SpecX = r.TryGetProperty("specX", out var sx) ? sx.GetDouble() : 0;
            info.SpecY = r.TryGetProperty("specY", out var sy) ? sy.GetDouble() : 0;
            info.SpecFontSize = r.TryGetProperty("specFontSize", out var sfs) && sfs.GetDouble() > 0 ? sfs.GetDouble() : 9;
            info.LabelColorHex = r.TryGetProperty("labelColor", out var lc) ? lc.GetString() ?? "" : "";
            info.SpecColorHex = r.TryGetProperty("specColor", out var sc) ? sc.GetString() ?? "" : "";
            info.RotationAngle = r.TryGetProperty("rotation", out var rot) ? rot.GetDouble() : 0;

            // ★ 符号变量（EPLAN Variant A~H）：开窗时回显当前值，避免下拉框永远停在「变量 A」
            if (r.TryGetProperty("variant", out var vr) && vr.ValueKind == JsonValueKind.String)
            {
                var v = vr.GetString();
                if (!string.IsNullOrWhiteSpace(v)) info.SymbolVariant = v!;
            }

            // ★ 部件分配表（BOM）落盘回填：cell.data.parts（前端 updateCellParts 写入）→
            //   SelectedComponentInfo.Parts，开窗即回显已存部件；字段缺失（旧图纸 / 未分配部件）
            //   → 保持空集合，对话框表格为空、不预置演示行。
            info.Parts.Clear();
            if (r.TryGetProperty("parts", out var pe) && pe.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in pe.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.Object) continue;
                    info.Parts.Add(new ComponentPartRow
                    {
                        PartNumber = item.TryGetProperty("partNumber", out var pn) && pn.ValueKind == JsonValueKind.String
                            ? pn.GetString() ?? "" : "",
                        OrderNumber = item.TryGetProperty("orderNumber", out var ono) && ono.ValueKind == JsonValueKind.String
                            ? ono.GetString() ?? "" : "",
                        Count = item.TryGetProperty("count", out var ct) && ct.ValueKind == JsonValueKind.Number && ct.TryGetInt32(out var cv) && cv > 0
                            ? cv : 1,
                        PartVariable = item.TryGetProperty("partVariable", out var pv) && pv.ValueKind == JsonValueKind.String
                            ? (pv.GetString() is { } s1 && !string.IsNullOrWhiteSpace(s1) ? s1 : "1") : "1",
                        UnitQty = item.TryGetProperty("unitQty", out var uq) && uq.ValueKind == JsonValueKind.Number && uq.TryGetInt32(out var uv) && uv > 0
                            ? uv : 1,
                        Manufacturer = item.TryGetProperty("manufacturer", out var mf) && mf.ValueKind == JsonValueKind.String
                            ? mf.GetString() ?? "" : "",
                        Supplier = item.TryGetProperty("supplier", out var sp) && sp.ValueKind == JsonValueKind.String
                            ? sp.GetString() ?? "" : ""
                    });
                }
            }

            // ★ 真实连接点（端口）回填：前端 getCellDisplayInfo 的 ports 字段 →
            //   SelectedComponentInfo.Ports。供「符号数据」Tab 的连接点图示 / 连接点数、
            //   以及「线圈」Tab 连接点代号（A1¶A2…）使用；放置场景此前拿不到端口，
            //   只能显示假默认值（用户实锤"全是假数据"）。
            info.Ports.Clear();
            if (r.TryGetProperty("ports", out var portsEl) && portsEl.ValueKind == JsonValueKind.Array)
            {
                foreach (var p in portsEl.EnumerateArray())
                {
                    if (p.ValueKind != JsonValueKind.Object) continue;
                    info.Ports.Add(new PortItemModel
                    {
                        Id = p.TryGetProperty("id", out var pid) && pid.ValueKind == JsonValueKind.String ? pid.GetString() ?? "" : "",
                        Name = p.TryGetProperty("name", out var pn) && pn.ValueKind == JsonValueKind.String ? pn.GetString() ?? "" : "",
                        X = p.TryGetProperty("x", out var px) && px.TryGetDouble(out var pxv) ? pxv : 0,
                        Y = p.TryGetProperty("y", out var py) && py.TryGetDouble(out var pyv) ? pyv : 0,
                        OffsetX = p.TryGetProperty("offsetX", out var pox) && pox.TryGetDouble(out var poxv) ? poxv : 0,
                        OffsetY = p.TryGetProperty("offsetY", out var poy) && poy.TryGetDouble(out var poyv) ? poyv : 0,
                        Group = p.TryGetProperty("group", out var pg) && pg.ValueKind == JsonValueKind.String ? pg.GetString() ?? "" : "",
                        IsGland = p.TryGetProperty("isGland", out var pgl) && pgl.ValueKind == JsonValueKind.True
                    });
                }
            }

            if (string.IsNullOrWhiteSpace(info.DocType)) info.DocType = _currentTab?.DocType ?? "";
            // ★ PLC 插头号（2026-11-14 用户需求）：放置场景靠这里回填 ——
            //   有插头号的符号（分布式 PLC IO）→ 弹窗才有「PLC 插头号」这一段；其他元件整段不显示。
            info.IsPlcIo = r.TryGetProperty("isPlcIo", out var plcIoEl) && plcIoEl.ValueKind == JsonValueKind.True;
            info.PlugNumber = r.TryGetProperty("plugNumber", out var plugEl) && plugEl.ValueKind == JsonValueKind.String
                ? (plugEl.GetString() ?? "") : "";
            info.PlugNumber2 = r.TryGetProperty("plugNumber2", out var plug2El) && plug2El.ValueKind == JsonValueKind.String
                ? (plug2El.GetString() ?? "") : "";
            info.HasDisplayInfo = true;   // 拿到实况 → 允许回写显示排版
        }
        catch (Exception ex)
        {
            LogService.Instance.AddLog("ElectricalDesignView", $"读取画布显示参数失败: {ex.Message}", "warn");
        }
    }

    /// <summary>
    /// 设备属性对话框（DevicePropertiesDialog）统一回写通道（需求2/3 核心）。
    ///
    /// ★ 2026-11-13 命令面收敛：原实现把位号 / 结构三元组 / 功能文本 / 端口标签 /
    ///   显示排版 / 旋转 / 符号变量 / 属性表 / 端子四段 / 部件表拆成 **10 条**独立
    ///   window.* 命令、串行 await 10 次 IPC 往返（每次各自重绘）。现在合成 **1 条**
    ///   <c>window.applyCellPatch</c>：前端按原顺序调用同一批 setter（逻辑未复制），
    ///   所以副作用顺序、失败面、数据口径与改造前逐条下发完全一致，只是往返次数 10 → 1。
    ///
    /// ★ 单一真源放主 VM（画布句柄在这），对话框 VM 经 Host 参数调用，
    ///   禁在对话框 VM 里直接碰画布宿主。
    /// </summary>
    internal async Task ApplyDevicePropertiesFromDialogAsync(SelectedComponentInfo info)
    {
        if (!IsCanvasReady || info == null) return;

        DiagLog($"[ApplyProps] id={info.Id} label='{info.Name}' full='{info.FullDeviceTag}' h='{info.HigherLevelFunction}' l='{info.MountingLocation}'");

        await ApplyCellPatchAsync(info.Id, BuildDevicePropertiesPatch(info));

        // 5) 暂存图纸到内存（与右侧面板保存同款节拍）
        await Task.Delay(50);
        await SaveActiveTabStateAsync();

        // ★★★ 2026-10-28 修「修改 QF0 设备标识符后保存无效、重开还是原来的」：
        //   SaveActiveTabStateAsync 只把画布 JSON 写回 _currentTab.JsonContent（**纯内存**），
        //   从来不落盘。实测证据：属性对话框 15:11 有 [ApplyProps] 记录，
        //   而 .elecproj 文件停在 14:49 再没被写过 —— 用户关掉重开自然读到旧值。
        //   这里补一次工作区落盘（SaveWorkspace 会逐工程 SaveProjectFolder，
        //   页级结构 / 图元 data / 设备库全部随 .elecproj 写入）。
        try
        {
            SaveCurrentWorkspaceToDisk();
            DiagLog($"[ApplyProps] 已落盘 id={info.Id} h='{info.HigherLevelFunction}' l='{info.MountingLocation}'");
        }
        catch (Exception ex)
        {
            DiagLog($"[ApplyProps] 落盘失败 id={info.Id}: {ex.Message}");
        }

        StatusText = $"已保存元件属性: {info.Name}";
    }

    /// <summary>
    /// 把属性对话框的当前编辑值装配成**一份** <c>applyCellPatch</c> 补丁。
    ///
    /// ★ 每个字段都保留原逐条下发的口径与去留条件（哪一项下发、哪一项跳过、空值怎么处理），
    ///   因为这些条件各自对应过线上事故：
    ///   · portNames 只在有端口时下发，且按 id→name 映射 —— 端口 id 是导线挂接点，绝不改，
    ///     顺序漂移也不会串位；真源是 port.attrs.text.text，绝不写 data.attributes["连接点代号"]。
    ///   · displayProps 只在 <see cref="SelectedComponentInfo.HasDisplayInfo"/> 时下发 ——
    ///     放置场景的默认 0 会把图元文字平移到原点。
    ///   · symbolVariant 空串跳过 —— 否则会拿"变量 A"的偏移把原厂默认排版平白挪位。
    ///   · parts / attributes 的匿名类型成员必须**小写开头**（camelCase）：
    ///     JS 端读的是 p.partNumber / p.orderNumber …，PascalCase 会被读成 undefined
    ///     → 被当空编号行过滤 → 写进 cell.data.parts 的是空数组（"应用无效 + 再打开丢失"，用户实锤）。
    /// </summary>
    private Dictionary<string, object?> BuildDevicePropertiesPatch(SelectedComponentInfo info)
    {
        var patch = new Dictionary<string, object?>
        {
            // 位号 / 标签
            ["label"] = info.Name ?? "",
            // 高层代号 / 位置代号 / 文档类型（结构化落 cell data，供报表与关联参考消费）
            // ★ 2026-10-27：完整标识符严格四段 =高层 +位置 &文档类型 -位号
            ["structure"] = new
            {
                higher = info.HigherLevelFunction ?? "",
                location = info.MountingLocation ?? "",
                docType = info.DocType ?? ""
            },
            // 功能文本（cell.data.functionText）
            ["functionText"] = info.FunctionText ?? "",
            // 图元旋转角（绝对角）——与排版解耦，delta 为 0 时前端直接返回
            ["rotation"] = info.RotationAngle,
            // 属性键值表（过滤占位空行，防重复 Key）
            ["attributes"] = BuildAttributeDict(info),
            // 部件分配表（BOM）：整体覆盖式写 cell.data.parts
            ["parts"] = info.Parts.Select(p => new
            {
                partNumber = p.PartNumber,
                orderNumber = p.OrderNumber,
                count = p.Count,
                partVariable = p.PartVariable,
                unitQty = p.UnitQty,
                manufacturer = p.Manufacturer,
                supplier = p.Supplier
            }).ToList(),
        };

        if (info.Ports.Count > 0)
            patch["portNames"] = info.Ports.Select(p => new { id = p.Id, name = p.Name }).ToList();

        if (info.HasDisplayInfo)
        {
            patch["displayProps"] = new
            {
                label = new
                {
                    x = info.LabelX,
                    y = info.LabelY,
                    fontSize = info.LabelFontSize,
                    color = info.LabelColorHex
                },
                spec = new
                {
                    x = info.SpecX,
                    y = info.SpecY,
                    fontSize = info.SpecFontSize,
                    color = info.SpecColorHex
                }
            };
        }

        if (!string.IsNullOrWhiteSpace(info.SymbolVariant))
            patch["symbolVariant"] = info.SymbolVariant;

        // 端子场景：排号/端子号/工艺功能/部件号 + 电位（变化后重算相连导线颜色）
        if (info.IsTerminalSelected)
        {
            patch["terminal"] = new
            {
                strip = info.TerminalStrip,
                number = info.TerminalNumber,
                func = info.TerminalFunc,
                part = info.PartNumber,
                potential = PotentialKeyFromDisplay(SelectedTerminalPotential) ?? "NONE"
            };
        }

        return patch;
    }

    /// <summary>属性表 → 字典（过滤占位空行，防重复 Key 导致 ToDictionary 崩溃）。</summary>
    private static Dictionary<string, string> BuildAttributeDict(SelectedComponentInfo info)
    {
        var dict = new Dictionary<string, string>();
        foreach (var attr in info.Attributes)
        {
            var k = attr.Key?.Trim();
            if (string.IsNullOrEmpty(k) || k == "NEW_ATTR" || k == "属性名") continue;
            dict[k] = attr.Value?.Trim() ?? "";
        }
        return dict;
    }

    /// <summary>
    /// ★ 符号变量「实时预览」（需求：下拉框一换，画布文字立即跟着变，不必等确定）——
    ///   只下发排版重排，**不落盘、不动方向、不刷 StatusText**，所以可以随选随调；
    ///   真正的持久化仍由「确定 / 应用」走 <see cref="ApplyDevicePropertiesFromDialogAsync"/>。
    ///   单一真源在主 VM（WebView 句柄在这），对话框 VM 经 Host 参数调用。
    /// </summary>
    internal async Task PreviewSymbolVariantAsync(string? cellId, string? variantName)
    {
        if (!IsCanvasReady || string.IsNullOrEmpty(cellId)) return;
        await RunScriptAsync(
            $"window.applySymbolVariant({JsonSerializer.Serialize(cellId)}, {JsonSerializer.Serialize(variantName ?? "变量 A")});");
    }

    /// <summary>
    /// 从完整设备标识符中提取结构代号：'=' → 高层代号，'+' → 位置代号。
    /// 例："=2+4-KM1" → ('=',"2") / ('+',"4")；无对应段返回空串。
    /// </summary>
    private static string ExtractStructureCode(string? fullTag, char marker)
    {
        if (string.IsNullOrWhiteSpace(fullTag)) return "";
        var start = fullTag.IndexOf(marker);
        if (start < 0) return "";
        var rest = fullTag.Substring(start + 1);
        var end = rest.IndexOfAny(new[] { '=', '+', '-', '&' });
        return (end < 0 ? rest : rest.Substring(0, end)).Trim();
    }


    // 修改同步到前端
    private async Task ExecuteUpdateLabelAsync()
    {
        if (!IsCanvasReady || !SelectedComponent.IsNodeSelected) return;

        var idJson = JsonSerializer.Serialize(SelectedComponent.Id);
        var labelJson = JsonSerializer.Serialize(SelectedComponent.Name);
        await RunScriptAsync($"window.updateCellLabel({idJson}, {labelJson});");
        StatusText = $"已修改元件位号为: {SelectedComponent.Name}";
    }

    //修改线号
    private async Task ExecuteUpdateWireNumberAsync()
    {
        if (!IsCanvasReady || !SelectedComponent.IsEdgeSelected) return;

        var idJson = JsonSerializer.Serialize(SelectedComponent.Id);
        var wnJson = JsonSerializer.Serialize(SelectedComponent.WireNumber);
        await RunScriptAsync($"window.updateEdgeWireNumber({idJson}, {wnJson});");
        StatusText = $"已修改线号为: {SelectedComponent.WireNumber}";
    }

    //增加属性
    private void ExecuteAddAttribute()
    {
        SelectedComponent.Attributes.Add(new AttributeRow { Key = "属性名", Value = "" });
    }

    //删除属性
    private async void ExecuteDeleteAttribute(AttributeRow row)
    {
        if (row != null)
        {
            SelectedComponent.Attributes.Remove(row);
            // 删除后自动同步保存一次
            await ExecuteSaveAttributesAsync();
        }
    }

    // 保存属性
    public async Task ExecuteSaveAttributesAsync()
    {
        if (!IsCanvasReady || !SelectedComponent.IsNodeSelected) return;

        // 过滤掉未编辑的空白属性或未修改的默认占位名
        var dict = new Dictionary<string, string>();
        foreach (var attr in SelectedComponent.Attributes)
        {
            var k = attr.Key?.Trim();
            var v = attr.Value?.Trim();

            // 忽略完全为空、或者用户根本没改过的临时占位项
            if (string.IsNullOrEmpty(k) || k == "NEW_ATTR" || k == "属性名")
                continue;

            // 防止重复 Key 导致 ToDictionary 崩溃
            dict[k] = v ?? "";
        }

        var idJson = JsonSerializer.Serialize(SelectedComponent.Id);
        var rawDictJson = JsonSerializer.Serialize(dict);
        var attrsJson = JsonSerializer.Serialize(rawDictJson); // 安全转义为 JS 字符串字面量

        await RunScriptAsync($"window.updateCellAttributes({idJson}, {attrsJson});");
        StatusText = $"已保存元件 [{SelectedComponent.Name}] 的规格属性（共 {dict.Count} 项）";
    }

    // 拖动过程中高频调用：只更新前端 CSS 变量做实时预览，不写文件、不刷新元件列表
    public async void PreviewTextScale(double newScale)
    {
        if (!IsCanvasReady || string.IsNullOrEmpty(SelectedComponent.SymbolType)) return;

        var escapedType = JsonSerializer.Serialize(SelectedComponent.SymbolType);
        await RunScriptAsync(
            $"window.updateTextScaleForType({escapedType}, {newScale.ToString(CultureInfo.InvariantCulture)});");
    }

    // 松手时调用一次：真正持久化到 library.json，并刷新 ComponentTemplates + 重新下发前端库
    public async void CommitTextScale()
    {
        var symbolType = SelectedComponent.SymbolType;
        if (string.IsNullOrEmpty(symbolType)) return;

        var template = ComponentTemplates.FirstOrDefault(t => t.Id == symbolType);
        if (template == null || template.IsBuiltIn) return; // 内置元件没有 TextScale 概念，跳过

        template.TextScale = SelectedComponent.TextScale;
        await AddCustomComponentAsync(template); // 复用已有的写库 + 刷新 UI + 下发前端逻辑

        StatusText = $"已保存「{template.Name}」的注释字号缩放: {template.TextScale:0.00}";
        LogService.Instance.AddLog("ElectricalDesignView", StatusText, "success");
    }

    // 对齐
    private async void ExecuteAlign(string alignType)
    {
        if (!IsCanvasReady) return;
        await RunScriptAsync($"window.alignComponents('{alignType}');");
    }

    //清空
    private async void ExecuteClear()
    {
        if (!IsCanvasReady) return;
        await RunScriptAsync("window.graph.clearCells();");
    }

    //自动布局
    private async Task ExecuteAutoLayoutAsync()
    {
        if (!IsCanvasReady) return;
        // 对当前画布重新走一遍 dagre 布局:先导出结构(不含坐标),再重新应用
        var json = await RequestExportJsonAsync();
        // 简化转换:实际项目中建议在前端补一个 exportForLayout() 单独输出精简结构
        await RunScriptAsync("/* 可在前端补充：对现有节点重新走 dagre 布局 */");
    }

    // 从模型输出中提取第一个合法的 { ... } JSON 对象，
    private static string? ExtractJsonObject(string raw)
    {
        int start = raw.IndexOf('{');
        int end = raw.LastIndexOf('}');
        if (start < 0 || end < 0 || end <= start) return null;

        var candidate = raw[start..(end + 1)];
        try
        {
            using var _ = JsonDocument.Parse(candidate); // 仅用于校验合法性
            return candidate;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// 判定图纸内容是“语义拓扑”（顶层含 nodes 数组，AI 生成 / 系统图）还是“X6 原生导出”（cells）。
    /// 前者走 applyAiGeneratedDiagram（Dagre 自动排版），后者走 loadDiagram。
    /// </summary>
    private static bool IsSemanticDiagram(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return false;
        try
        {
            using var doc = JsonDocument.Parse(json);
            return doc.RootElement.ValueKind == JsonValueKind.Object
                   && doc.RootElement.TryGetProperty("nodes", out var nodes)
                   && nodes.ValueKind == JsonValueKind.Array;
        }
        catch
        {
            return false;
        }
    }

    // 从 WebView2 提取包含属性和连线的完整数据结构
    private async Task<(List<SelectedComponentInfo> Nodes, List<WireListRow> Edges)> ExtractCurrentDiagramModelAsync()
    {
        var rawEdges = await RunScriptAsync("window.exportWireList();");
        var edgeJson = JsonSerializer.Deserialize<string>(rawEdges) ?? "[]";
        var edges = JsonSerializer.Deserialize<List<WireListRow>>(edgeJson) ?? new();

        var rawDiagram = await RequestExportJsonAsync();
        var nodes = new List<SelectedComponentInfo>();

        try
        {
            using var doc = JsonDocument.Parse(rawDiagram);
            if (doc.RootElement.TryGetProperty("cells", out var cells))
            {
                foreach (var cell in cells.EnumerateArray())
                {
                    if (cell.TryGetProperty("shape", out var s) && s.GetString() == "electrical-symbol")
                    {
                        string id = cell.GetProperty("id").GetString() ?? "";
                        string symbolType = cell.TryGetProperty("data", out var d) && d.TryGetProperty("symbolType", out var st) ? st.GetString() ?? "" : "";
                        // ★ 位号真源与前端 getNodeLabelText 一致：可见 label 文字 → data.label
                        //   （分散式 PLC 点只把位号写在 data.label，如 "-A1/11.1"）
                        string label = cell.TryGetProperty("attrs", out var a) && a.TryGetProperty("label", out var l) && l.TryGetProperty("text", out var t) ? t.GetString() ?? "" : "";
                        if (label.Length == 0 && cell.TryGetProperty("data", out var d2) && d2.TryGetProperty("label", out var dl))
                            label = dl.GetString() ?? "";

                        var info = new SelectedComponentInfo
                        {
                            Id = id,
                            SymbolType = symbolType,
                            Name = label,
                            Category = ComponentTemplates.FirstOrDefault(ct => ct.Id == symbolType)?.Category ?? "自定义"
                        };

                        if (cell.TryGetProperty("data", out var dataEl) && dataEl.TryGetProperty("attributes", out var attrsEl))
                        {
                            foreach (var prop in attrsEl.EnumerateObject())
                                info.Attributes.Add(new AttributeRow { Key = prop.Name, Value = prop.Value.GetString() ?? "" });
                        }

                        nodes.Add(info);
                    }
                }
            }
        }
        catch { }

        return (nodes, edges);
    }

    #endregion

    #region 组件

    // 合并内置（电气 + 图形 + 系统三库）+ 自定义，刷新到 ComponentTemplates
    // ★ 这里刻意合并三个库：ComponentTemplates 是「全量登记表」，供按 Id 反查分类/自定义判定；
    //   左侧面板实际展示的清单由 RefreshToolboxLibrary/FilterComponents 按当前图纸类型另行筛选。
    private void LoadComponentTemplates()
    {
        var merged = new ObservableCollection<ComponentTemplate>();

        // 1. 加载三类内置元件（电气符号 / 图形符号 / 系统符号）
        foreach (var t in ElectricalCatalog.GetSymbolCatalog())
            merged.Add(t);
        foreach (var t in ElectricalCatalog.GetGraphCatalog())
            merged.Add(t);
        foreach (var t in ElectricalCatalog.GetSystemCatalog())
            merged.Add(t);

        // 2. 加载自定义元件
        foreach (var t in ElectricalCatalog.Load())
        {
            merged.Add(t);
        }

        // 3. 保存完整元件列表
        ComponentTemplates = merged;

        // 4. 根据 Category 自动分组（按当前图纸类型筛选）
        BuildComponentGroups();
    }

    private void BuildComponentGroups()
    {
        FilterComponents(); // 统一走过滤引擎
    }

    // 只把“自定义元件”的渲染数据发给前端；内置元件前端本来就有，不用重复下发
    public async Task SendCustomLibraryToWebViewAsync()
    {
        if (!IsCanvasReady) return;

        var customOnly = ComponentTemplates.Where(t => !t.IsBuiltIn).ToList();
        var json = JsonSerializer.Serialize(customOnly, _jsonoptions);
        var escaped = JsonSerializer.Serialize(json);

        await RunScriptAsync($"window.loadSymbolLibrary({escaped});");
    }

    /// <summary>
    /// 把内置三类符号库（电气 / 图形 / 系统）的「Id + 名称 + 分类 + 所属种类」下发给前端，
    /// 让「元件符号库」插入对话框的名称/分类始终与 C# 元件库保持一致
    /// （新增系统图符号后无需再手工同步前端清单）。
    /// </summary>
    public async Task SendCatalogSymbolsToWebViewAsync()
    {
        if (!IsCanvasReady) return;

        var list = new List<object>();
        // ★ 走 GetCatalogByKind：内置三库 + 自定义元件（导入的元件也会带正确的 name/category/kind）
        foreach (var kind in new[] { ElectricalCatalog.KindSchematic, ElectricalCatalog.KindGraphic, ElectricalCatalog.KindSystem })
        {
            foreach (var t in ElectricalCatalog.GetCatalogByKind(kind))
                list.Add(new { id = t.Id, name = t.Name, category = t.Category, kind });
        }

        var json = JsonSerializer.Serialize(list, _jsonoptions);
        var escaped = JsonSerializer.Serialize(json);
        await RunScriptAsync($"window.syncCatalogSymbols({escaped});");
    }

    /// <summary>
    /// ★ 把「符号库清单」（library.manifest.json）整份下发给前端：
    ///   类型页签 / 分类排序 / 符号名称分类种类覆盖表 / 2D 布局物理映射 / 电缆规格候选。
    ///   前端 window.applySymbolManifest(...) 收到后立即重算符号库对话框与 2D 布局映射，
    ///   于是"导入 JSON → 元件库自动更新"整条链路闭合，无需改任何前端代码。
    /// </summary>
    public async Task SendSymbolManifestToWebViewAsync()
    {
        if (!IsCanvasReady) return;

        var manifest = ElectricalCatalog.LoadManifest();

        var panelMap = new Dictionary<string, object>();
        foreach (var (k, v) in ElectricalCatalog.GetPanelDeviceMap())
            panelMap[k] = new { def = v.Def, rail = v.Rail, device = v.Device, strip = v.Strip };

        var symbols = manifest.Symbols
            .Where(s => !string.IsNullOrWhiteSpace(s.Id))
            .Select(s => new { id = s.Id, name = s.Name ?? "", category = s.Category ?? "", kind = s.Kind ?? "" })
            .ToList();

        var payload = new
        {
            kindTabs = ElectricalCatalog.GetKindTabs().Select(t => new { kind = t.Kind, glyph = t.Glyph, title = t.Title }).ToList(),
            categoryOrder = ElectricalCatalog.GetCategoryOrder(),
            symbols,
            panelDeviceMap = panelMap,
            cablePresets = ElectricalCatalog.GetManifestCablePresets(),
        };

        var json = JsonSerializer.Serialize(payload, _jsonoptions);
        var escaped = JsonSerializer.Serialize(json);
        await RunScriptAsync($"window.applySymbolManifest({escaped});");
    }

    // CAD 导入 / JSON 导入 / 手动创建完成后调用：写入本地库 + 刷新工具箱 + 立即下发给前端
    public async Task AddCustomComponentAsync(ComponentTemplate template)
    {
        ElectricalCatalog.AddOrUpdate(template);

        // ★ 若该元件自己声明了「符号库种类」或「2D 布局物理映射」，一并并入符号库清单，
        //   否则前端 2D 布局生成器不会认识这个新元件（原先必须回来改前端硬编码）。
        UpsertManifestForTemplate(template);

        LoadComponentTemplates();               // 刷新 UI 绑定的清单
        await SendCustomLibraryToWebViewAsync(); // 让当前画布马上能用新元件
        await SendCatalogSymbolsToWebViewAsync();// 名称/分类/种类覆盖表
        await SendSymbolManifestToWebViewAsync();// 2D 映射 / 页签 / 分类排序
    }

    /// <summary>把元件模板里声明的 kind / panel* 字段并入符号库清单（library.manifest.json）。</summary>
    private static void UpsertManifestForTemplate(ComponentTemplate template)
    {
        var declaresKind = !string.IsNullOrWhiteSpace(template.Kind);
        var declaresPanel = !string.IsNullOrWhiteSpace(template.PanelDevice);
        if (!declaresKind && !declaresPanel) return;

        var manifest = ElectricalCatalog.LoadManifest();

        var idx = manifest.Symbols.FindIndex(x =>
            string.Equals(x.Id, template.Id, StringComparison.OrdinalIgnoreCase));
        var entry = idx >= 0 ? manifest.Symbols[idx] : new SymbolManifestEntry { Id = template.Id };

        if (string.IsNullOrWhiteSpace(entry.Name)) entry.Name = template.Name;
        if (string.IsNullOrWhiteSpace(entry.Category)) entry.Category = template.Category;
        if (declaresKind) entry.Kind = template.Kind;

        if (declaresPanel)
        {
            entry.Panel = new SymbolPanelMapping
            {
                Def = template.PanelDevice,
                Rail = template.PanelRail,
                Device = template.PanelIsDevice,
                Strip = template.PanelStrip,
            };
        }

        if (idx >= 0) manifest.Symbols[idx] = entry; else manifest.Symbols.Add(entry);

        if (entry.Panel != null && !string.IsNullOrWhiteSpace(entry.Panel.Def))
            manifest.PanelDeviceMap[template.Id] = entry.Panel;

        ElectricalCatalog.SaveManifest(manifest);
    }

    /// <summary>★ 导入符号库清单：把外部 JSON 合并进 library.manifest.json 并全量重推前端。</summary>
    private async Task ExecuteImportSymbolManifestAsync()
    {
        var dialog = new OpenFileDialog
        {
            Filter = "符号库清单 (*.json)|*.json",
            Title = "导入符号库清单（kindTabs / categoryOrder / symbols / panelDeviceMap / cablePresets）"
        };
        if (dialog.ShowDialog() != true) return;

        string raw;
        try
        {
            raw = await File.ReadAllTextAsync(dialog.FileName);
        }
        catch (Exception ex)
        {
            StatusText = $"读取清单失败: {ex.Message}";
            LogService.Instance.AddLog("ElectricalDesignView", StatusText, "error");
            return;
        }

        int n;
        try
        {
            n = ElectricalCatalog.MergeManifest(raw);
        }
        catch (Exception ex)
        {
            StatusText = $"清单格式不正确: {ex.Message}";
            LogService.Instance.AddLog("ElectricalDesignView", StatusText, "error");
            return;
        }

        LoadComponentTemplates();

        // 清单里的 cablePresets 可能变了 → 丢掉缓存让 CommonCablePresets 重新读取并通知 UI
        _commonCablePresets = null;
        RaisePropertyChanged(nameof(CommonCablePresets));

        await SendCatalogSymbolsToWebViewAsync();
        await SendSymbolManifestToWebViewAsync();
        await SendCustomLibraryToWebViewAsync();

        StatusText = $"已导入符号库清单（合并 {n} 个符号定义）";
        LogService.Instance.AddLog("ElectricalDesignView", StatusText, "success");
    }

    private async Task ExecuteImportComponentJsonAsync()
    {
        var dialog = new OpenFileDialog
        {
            Filter = "元件定义文件 (*.json)|*.json",
            Title = "导入元件定义（支持单条对象或数组批量；可声明 kind / panelDevice 等元数据）"
        };
        if (dialog.ShowDialog() != true) return;

        string raw;
        try
        {
            raw = await File.ReadAllTextAsync(dialog.FileName);
        }
        catch (Exception ex)
        {
            StatusText = $"读取文件失败: {ex.Message}";
            LogService.Instance.AddLog("ElectricalDesignView", StatusText, "error");

            return;
        }

        List<ComponentTemplate> templates;
        try
        {
            // ★ 单条对象 与 数组批量 都支持
            templates = ElectricalCatalog.ParseComponentJson(raw);
        }
        catch (Exception ex)
        {
            StatusText = $"导入失败：{ex.Message}";
            LogService.Instance.AddLog("ElectricalDesignView", StatusText, "error");

            return;
        }

        // 统一写库（AddCustomComponentAsync 内部会把 kind / panel* 并入符号库清单）
        foreach (var t in templates)
        {
            ElectricalCatalog.AddOrUpdate(t);
            UpsertManifestForTemplate(t);
        }

        LoadComponentTemplates();
        await SendCustomLibraryToWebViewAsync();
        await SendCatalogSymbolsToWebViewAsync();
        await SendSymbolManifestToWebViewAsync();

        var distinctKinds = templates.Select(t => t.Kind).Where(k => !string.IsNullOrWhiteSpace(k)).Distinct().ToList();
        var kindNote = distinctKinds.Count > 0 ? $"，符号库种类：{string.Join("/", distinctKinds)}" : "";
        StatusText = templates.Count == 1
            ? $"已导入元件: {templates[0].Name}（{templates[0].Ports.Count} 个端子）{kindNote}"
            : $"已批量导入 {templates.Count} 个元件{kindNote}";
        LogService.Instance.AddLog("ElectricalDesignView", StatusText, "success");
    }

    private async Task ExecuteImportCadAsync()
    {
        var dialog = new OpenFileDialog
        {
            Filter = "CAD 文件 (*.dxf;*.dwg)|*.dxf;*.dwg",
            Title = "选择要导入的电气元件 CAD 图纸"
        };
        if (dialog.ShowDialog() != true) return;

        var originalPath = dialog.FileName;
        var componentName = Path.GetFileNameWithoutExtension(originalPath);
        StatusText = $"正在通过 OpenCADStudio 解析图纸 [{componentName}]...";

        try
        {
            ComponentTemplate template;

            if (useODA)
            {
                // === 分支 1：保留的 ODA + netDxf 旧版兼容逻辑 ===
                var filePath = originalPath;
                if (Path.GetExtension(filePath).Equals(".dwg", StringComparison.OrdinalIgnoreCase))
                {
                    var tempDir = Path.Combine(Core.Services.DataRoot.Resolve(), "dwg2dxf");
                    Directory.CreateDirectory(tempDir);
                    ConvertDwgToDxf(filePath, tempDir);
                    filePath = Path.Combine(tempDir, componentName + ".dxf");
                    LogService.Instance.AddLog("ElectricalDesignView", $"DWG 已转换为临时 DXF: {filePath}");
                }

                // 解析 + SVG 生成是 CPU 密集型同步逻辑：放后台线程执行，
                // 避免导入大图期间 UI 线程假死（用户此时最小化/恢复窗口都得不到反馈，
                // 观感即"程序卡死、无法再打开"）。
                var converted = await Task.Run(() => DxfToSvgConverter.Convert(filePath));
                template = new ComponentTemplate
                {
                    Name = componentName,
                    Category = "自定义",
                    Width = converted.Width,
                    Height = converted.Height,
                    SvgMarkup = converted.SvgMarkup,
                    Ports = converted.Pins.Select(p => new PortDef
                    {
                        Id = p.Id,
                        Group = CadComponentConverter.InferGroup(p.X, p.Y, converted.Width, converted.Height),
                        X = p.X,
                        Y = p.Y
                    }).ToList(),
                    Attributes = converted.Attributes,
                    IsBuiltIn = false
                };
            }
            else
            {
                // === 分支 2：完全基于 OpenCADStudio 原生引擎提取并生成元件 ===
                // 引擎位置：环境变量 OPENCADSTUDIO_EXE 优先，否则按已知位置逐级探测
                // （仅认 BaseDirectory\Tools 会在引擎实际位于 ElectricalProjects\ 时启动失败）
                var cadExePath = ElectricalCadExportService.ResolveCadExePath();
                if (string.IsNullOrEmpty(cadExePath))
                {
                    throw new FileNotFoundException("找不到 OpenCADStudio 可执行文件。请设置环境变量 OPENCADSTUDIO_EXE 指向引擎路径。");
                }
                // await using：同步 Dispose 内部同步等待 HTTP 丢弃文档，
                // UI 线程上直接 using 会 sync-over-async 死锁（实测导入成功后 UI 卡死）
                await using var client = new OpenCadStudioClient(port: 8090);

                // 1. 启动或连接 CAD 引擎服务。
                //    必须无头启动（不传文件）：带文件启动是 GUI 模式，文档注册有延迟，
                //    且随后 POST /documents 再开同一文件会触发引擎文件锁冲突（os error 33），
                //    引擎写 recovery_logs 进 Recovery 模态，/query 只返回降级数据。
                await client.StartAsync(cadExePath);

                // 2. 服务若已在运行，StartAsync 不会重新打开传入的图纸——
                //    显式确保活动文档就是用户所选文件，避免导入错误的历史文档
                await client.EnsureDocumentOpenAsync(originalPath);
                LogService.Instance.AddLog("ElectricalDesignView", $"成功加载图纸，活跃文档 ID: {client.ActiveDocumentId}");

                // 3. 提取所有实体（full 模式包含完整坐标、几何尺寸与属性）
                var root = await client.GetAllEntitiesAsync(detail: "full");

                if (!root.TryGetProperty("entities", out var entities) || entities.GetArrayLength() == 0)
                {
                    // 安全诊断 1：打印当前打开了哪些文档，以及哪个文档是活跃的
                    var docs = await client.GetDocumentsAsync();
                    LogService.Instance.AddLog("ElectricalDesignView", $"当前打开的图纸列表: {docs}", "warn");

                    // 安全诊断 2：获取支持的 records 集合列表，避免 unknown_collection
                    var recordManifest = await client.GetRecordsAsync(null);
                    LogService.Instance.AddLog("ElectricalDesignView", $"数据库支持的记录清单: {recordManifest}", "warn");

                    throw new InvalidOperationException("图纸已打开，但当前活动文档中未提取到顶层图元。已在日志中记录文档清单以供排查。");
                }

                LogService.Instance.AddLog("ElectricalDesignView", $"OpenCADStudio 成功提取到 {entities.GetArrayLength()} 个图元，正在构造矢量元件...");

                // 4. 将 OpenCADStudio 导出的图元转换为 ComponentTemplate (尺寸、SVG、端子、属性)
                //    （转换逻辑在 Services/CadComponentConverter，与离线 cad-import-cli 共用）。
                //    CPU 密集型同步逻辑放后台线程：20109 图元级图纸在 UI 线程上会假死数秒，
                //    期间窗口最小化/恢复、托盘图标点击全部无响应。
                template = await Task.Run(() => CadComponentConverter.Convert(entities, componentName));
            }

            // 添加到元件库
            await AddCustomComponentAsync(template);

            var attrSummary = template.Attributes.Count > 0
                ? $"，识别到属性: {string.Join("; ", template.Attributes.Select(kv => $"{kv.Key}={kv.Value}"))}"
                : "";
            StatusText = $"已导入自定义元件: {template.Name}（{template.Ports.Count} 个端子）{attrSummary}";
            LogService.Instance.AddLog("ElectricalDesignView", StatusText, "success");
        }
        catch (OpenCadStudioException ex)
        {
            StatusText = "CAD 引擎处理失败";
            LogService.Instance.AddLog("ElectricalDesignView", $"OpenCADStudio 错误 [{ex.ErrorCode}]: {ex.Message}", "error");
            ShowImportError($"CAD 解析失败: {ex.Message}", "导入错误", System.Windows.MessageBoxImage.Warning);
        }
        catch (Exception ex)
        {
            StatusText = "导入元件失败";
            LogService.Instance.AddLog("ElectricalDesignView", $"导入 CAD 发生异常: {ex.Message}", "error");
            ShowImportError($"导入失败: {ex.Message}", "错误", System.Windows.MessageBoxImage.Error);
        }
        finally
        {
            // 导入是用户主动发起的前台操作：若执行期间主窗口被隐藏/最小化，
            // 结束后必须把窗口恢复出来——否则用户面对的是一个
            // "点击导入 CAD、最小化后无法再打开"的应用。
            RestoreMainWindowIfHidden();
        }
    }

    /// <summary>
    /// 主窗口被隐藏时恢复显示并激活（仅隐藏态；最小化到任务栏的情况不动，
    /// 用户可自行从任务栏恢复）。
    /// </summary>
    private static void RestoreMainWindowIfHidden()
    {
        var win = System.Windows.Application.Current?.MainWindow;
        if (win == null || win.IsVisible) return;
        win.Show();
        if (win.WindowState == System.Windows.WindowState.Minimized)
            win.WindowState = System.Windows.WindowState.Normal;
        win.Activate();
    }

    /// <summary>
    /// 导入错误提示。必须指定主窗口为所有者：无宿主的 MessageBox 可能被引擎窗口/
    /// WebView2 盖住或落到其它显示器，用户会以为程序卡死或"打不开"。
    /// </summary>
    private static void ShowImportError(string message, string caption, System.Windows.MessageBoxImage icon)
    {
        var owner = System.Windows.Application.Current?.MainWindow;
        if (owner is { IsVisible: true })
            System.Windows.MessageBox.Show(owner, message, caption, System.Windows.MessageBoxButton.OK, icon);
        else
            System.Windows.MessageBox.Show(message, caption, System.Windows.MessageBoxButton.OK, icon);
    }

    public static void ConvertDwgToDxf(string dwgPath, string outputDir)
    {
        var psi = new ProcessStartInfo
        {
            FileName = @"C:\ODAFileConverter\ODAFileConverter.exe",
            Arguments = $"\"{Path.GetDirectoryName(dwgPath)}\" \"{outputDir}\" ACAD2018 DXF 0 1 \"{Path.GetFileName(dwgPath)}\"",
            UseShellExecute = false
        };
        using var p = Process.Start(psi);
        p!.WaitForExit();
    }

    private async Task ExecuteManualCreateComponent()
    {
        var tcs = new TaskCompletionSource<ComponentTemplate?>();

        // 调用弹窗
        _dialogService.Show("ManualComponentDialog", null, r =>
        {
            if (r.Result == ButtonResult.OK)
            {
                // 从弹窗返回的结果中取出构建好的 Template
                var template = r.Parameters.GetValue<ComponentTemplate>("Template");
                tcs.SetResult(template);
            }
            else
            {
                tcs.SetResult(null);
            }
        });

        var template = await tcs.Task;
        if (template == null)
        {
            return; // 用户点击了取消或关闭
        }

        // 执行后续添加与写库操作
        await AddCustomComponentAsync(template);
        StatusText = $"已创建自定义元件: {template.Name}（{template.Ports.Count} 个端子）";
        LogService.Instance.AddLog("ElectricalDesignView", StatusText, "success");
    }

    #endregion

    #region 导出

    // BOM 导出 
    private async Task ExecuteExportStandardBomAsync()
    {
        if (!IsCanvasReady) return;

        var (nodes, _) = await ExtractCurrentDiagramModelAsync();
        if (nodes.Count == 0)
        {
            StatusText = "画布为空，无法生成 BOM 表";
            return;
        }

        var csvContent = ElectricalService.GenerateBomCsv(nodes);

        var dialog = new SaveFileDialog
        {
            Filter = "CSV 采购清单 (*.csv)|*.csv",
            FileName = $"电气采购BOM表_{DateTime.Now:yyyyMMdd_HHmmss}.csv"
        };

        if (dialog.ShowDialog() != true) return;

        await File.WriteAllTextAsync(dialog.FileName, csvContent, new UTF8Encoding(true));
        StatusText = $"标准 BOM 清单已导出: {dialog.FileName}";
        LogService.Instance.AddLog("ElectricalDesignView", StatusText, "success");
    }

    private async Task<string> RequestExportJsonAsync()
    {
        if (!IsCanvasReady)
        {
            StatusText = "画布尚未就绪，无法导出";
            LogService.Instance.AddLog("ElectricalDesignView", StatusText, "warning");

            return "{}";
        }

        _exportTcs = new TaskCompletionSource<string>();
        await RunScriptAsync("window.exportDiagram();");

        var completed = await Task.WhenAny(_exportTcs.Task, Task.Delay(5000));
        if (completed != _exportTcs.Task)
        {
            StatusText = "导出超时：未收到前端响应，请检查画布是否正常加载（F12 查看 Console）";
            LogService.Instance.AddLog("ElectricalDesignView", StatusText, "warning");

            return "{}";
        }
        return _exportTcs.Task.Result;
    }

    /// <summary>
    /// ★ 同步拉取画布导出：直接调用前端 window.exportDiagramSync() 的返回值，
    ///   不依赖 postToHost 回调。用于窗口关闭(Unloaded)等回调可能已失效的场景，
    ///   避免画布改动因「收不到 diagramExported 回调」而丢失。
    /// </summary>
    private async Task<string> RequestExportJsonSyncAsync()
    {
        if (!IsCanvasReady) return "{}";
        try
        {
            var raw = await RunScriptAsync("window.exportDiagramSync();");
            // ExecuteScriptAsync 返回的是 JSON 字符串字面量（带引号），需反序列化取出裸串
            if (string.IsNullOrWhiteSpace(raw)) return "{}";
            var result = JsonSerializer.Deserialize<string>(raw) ?? "{}";
            DiagLog($"[ExportSync] raw.len={raw.Length} raw.head={Trunc(raw, 80)} => result.len={result.Length} result.head={Trunc(result, 80)}");
            return result;
        }
        catch (Exception ex)
        {
            DiagLog($"[ExportSync] 异常: {ex.Message}");
            return "{}";
        }
    }

    private static string Trunc(string? s, int n)
        => string.IsNullOrEmpty(s) ? "(null)" : (s.Length <= n ? s : s.Substring(0, n) + "...");

    // ★ 临时诊断日志：统一写入 TestStudio\logs，便于复测后直接读文件定位「图元丢失」根因
    private static void DiagLog(string msg)
    {
        try
        {
            Core.Helpers.AppLogFiles.AppendLine("electrical_diag.log",
                $"[{DateTime.Now:HH:mm:ss.fff}] {msg}");
        }
        catch { }
    }

    private async Task ExecuteExportWireListAsync()
    {
        if (!IsCanvasReady) return;
        var raw = await RunScriptAsync("window.exportWireList();");
        var json = JsonSerializer.Deserialize<string>(raw) ?? "[]";
        var rows = JsonSerializer.Deserialize<List<WireListRow>>(json) ?? new();

        var dir = Path.Combine(Core.Services.DataRoot.Resolve(), "Diagrams");
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, $"wirelist_{DateTime.Now:yyyyMMdd_HHmmss}.csv");

        var sb = new StringBuilder();
        sb.AppendLine("起始位置,线号,终止位置");
        foreach (var r in rows)
            sb.AppendLine($"{r.From},{r.WireNumber},{r.To}");

        await File.WriteAllTextAsync(path, sb.ToString(), new UTF8Encoding(true));
        StatusText = $"接线表已导出: {path}";
        LogService.Instance.AddLog("ElectricalDesignView", StatusText, "success");

    }

    private async Task ExecuteExportPdfAsync()
    {
        if (!IsCanvasReady)
        {
            StatusText = "画布尚未就绪";
            return;
        }

        var dialog = new SaveFileDialog
        {
            Filter = "PDF 矢量图纸 (*.pdf)|*.pdf",
            FileName = $"电气原理图_{DateTime.Now:yyyyMMdd_HHmmss}.pdf"
        };

        if (dialog.ShowDialog() != true) return;

        StatusText = "正在生成横向矢量 PDF...";

        try
        {
            // 1. 动态注入强制横向打印样式 + 隐藏网格 + 居中图纸
            await RunScriptAsync(@"
            (function() {
                // 1. 注入 CSS 彻底锁死 A4 横向打印规则
                let style = document.getElementById('_pdf_print_style_');
                if (!style) {
                    style = document.createElement('style');
                    style.id = '_pdf_print_style_';
                    style.innerHTML = `
                        @page {
                            size: A4 landscape !important; /* 强制横向 A4 */
                            margin: 0 !important;
                        }
                        @media print {
                            html, body, #container {
                                width: 100% !important;
                                height: 100% !important;
                                background-color: #0A0E1A !important;
                                -webkit-print-color-adjust: exact !important;
                                print-color-adjust: exact !important;
                            }
                        }
                    `;
                    document.head.appendChild(style);
                }

                // 2. 清理选框与网格
                const selection = graph.getPlugin('selection');
                if (selection && selection.cleanSelection) selection.cleanSelection();
                graph.hideGrid();

                // 3. 按照横向比例 (大约 297:210 ≈ 1.414) 自适应居中
                graph.zoomToFit({ padding: 30, maxScale: 1.5 });
            })();
        ");

            // 短暂等待 DOM 样式应用与 X6 重绘
            await Task.Delay(250);

            // 2. 打印参数交给宿主归一化（VM 不再引用 CoreWebView2PrintSettings）
            // 关键点：横向模式下 PageWidth 必须大于 PageHeight，否则会被按纵向裁掉。
            // A4 尺寸：宽 11.69 英寸 (297mm)，高 8.27 英寸 (210mm)
            var printOptions = new CanvasPrintOptions
            {
                Landscape = true,
                PageWidthInches = 11.69,
                PageHeightInches = 8.27,
                MarginTop = 0,
                MarginBottom = 0,
                MarginLeft = 0,
                MarginRight = 0,
                PrintBackgrounds = true,      // 打印暗黑工程背景
                PrintHeaderAndFooter = false, // 不打印页眉页脚（网页标题、URL 等）
            };

            // 3. 执行输出
            bool isSuccess = _canvas != null && await _canvas.PrintToPdfAsync(dialog.FileName, printOptions);

            // 4. 清理打印样式并恢复网格
            await RunScriptAsync(@"
            (function() {
                const s = document.getElementById('_pdf_print_style_');
                if (s) s.remove();
                graph.showGrid();
            })();
        ");

            if (isSuccess)
            {
                StatusText = $"已导出横向 PDF: {dialog.FileName}";
                LogService.Instance.AddLog("ElectricalDesignView", StatusText, "success");

                try
                {
                    Process.Start(new ProcessStartInfo(dialog.FileName) { UseShellExecute = true });
                }
                catch { }
            }
            else
            {
                StatusText = "导出 PDF 失败，请检查文件是否被占用。";
                LogService.Instance.AddLog("ElectricalDesignView", StatusText, "error");
            }
        }
        catch (Exception ex)
        {
            await RunScriptAsync("graph.showGrid();");
            StatusText = $"导出 PDF 异常: {ex.Message}";
            LogService.Instance.AddLog("ElectricalDesignView", StatusText, "error");
        }
    }

    private async Task ExecuteExportPngAsync()
    {
        if (!IsCanvasReady) return;

        var dialog = new SaveFileDialog
        {
            Filter = "PNG 图片 (*.png)|*.png",
            FileName = $"电气原理图_{DateTime.Now:yyyyMMdd_HHmmss}.png"
        };

        if (dialog.ShowDialog() != true) return;

        _exportPngTcs = new TaskCompletionSource<string>();

        // 执行前端导出函数
        await RunScriptAsync("window.exportDiagramToPng();");

        // 等待 10 秒（大图可能需要 2~3 秒生成）
        var completed = await Task.WhenAny(_exportPngTcs.Task, Task.Delay(10000));
        if (completed != _exportPngTcs.Task)
        {
            StatusText = "导出 PNG 超时（请按 F12 在控制台查看是否报错）";
            LogService.Instance.AddLog("ElectricalDesignView", StatusText, "error");
            return;
        }

        var dataUri = _exportPngTcs.Task.Result;
        if (string.IsNullOrEmpty(dataUri) || !dataUri.Contains(","))
        {
            StatusText = "导出 PNG 失败：前端未返回有效图像数据";
            LogService.Instance.AddLog("ElectricalDesignView", StatusText, "error");
            return;
        }

        var base64Data = dataUri.Substring(dataUri.IndexOf(',') + 1);
        var bytes = System.Convert.FromBase64String(base64Data);

        await File.WriteAllBytesAsync(dialog.FileName, bytes);
        StatusText = $"已导出 PNG 图片: {dialog.FileName}";
        LogService.Instance.AddLog("ElectricalDesignView", StatusText, "success");
    }

    private async Task ExecuteExportSvgAsync()
    {
        if (!IsCanvasReady) return;

        var dialog = new SaveFileDialog
        {
            Filter = "SVG 矢量图 (*.svg)|*.svg",
            FileName = $"电气原理图_{DateTime.Now:yyyyMMdd_HHmmss}.svg"
        };

        if (dialog.ShowDialog() != true) return;

        _exportSvgTcs = new TaskCompletionSource<string>();
        await RunScriptAsync("window.exportDiagramToSvg();");

        var completed = await Task.WhenAny(_exportSvgTcs.Task, Task.Delay(5000));
        if (completed != _exportSvgTcs.Task)
        {
            StatusText = "导出 SVG 超时";
            return;
        }

        var svgContent = _exportSvgTcs.Task.Result;
        await File.WriteAllTextAsync(dialog.FileName, svgContent, Encoding.UTF8);
        StatusText = $"已导出 SVG 矢量图: {dialog.FileName}";
        LogService.Instance.AddLog("ElectricalDesignView", StatusText, "success");
    }


    #endregion

    #region AI

    private bool _isAuditing;

    private static string StandardNote(Dictionary<string, RuleDefinition> rules, string id)
    {
        if (!rules.TryGetValue(id, out var r) || r.Standard.Length == 0) return "";
        return r.Verified && r.Clause.Length > 0
            ? $"（依据：{r.Standard} {r.Clause}）"
            : $"（依据：{r.Standard}，条款号待核对）";
    }
    private async Task ExecuteAiAuditAsync()
    {
        if (!IsCanvasReady || _isAuditing) return;

        // 1. 审图配置对话框
        var auditCriteria = await ShowAuditConfigDialogAsync();
        if (string.IsNullOrWhiteSpace(auditCriteria))
        {
            StatusText = "已取消审图";
            return;
        }

        _isAuditing = true;
        try
        {
            LogService.Instance.AddLog("ElectricalDesignView", "审图任务启动...", "alert");

            // 2. 导出语义层 JSON（先于悬空检查，后面要用它的 id→type 表）
            StatusText = "正在导出图纸语义数据...";
            var semanticRaw = await RunScriptAsync("window.exportSemanticDiagram();");
            var semanticJson = UnwrapScriptString(semanticRaw);

            var typeById = ReadNodeTypes(semanticJson);
            if (typeById.Count == 0)
            {
                StatusText = "画布上没有可审查的元件";
                return;
            }

            var registry = await BuildComponentRegistryAsync();
            var localIssues = new List<AuditIssue>();

            // 3. 本地结构校验：端子是否合法、自连、重复 id、孤岛节点、线号缺失
            StatusText = "正在执行本地规则检查...";
            var structural = new DiagramValidator(registry).Validate(semanticJson);
            var isolatedIds = new HashSet<string>(
                structural.Issues.Where(i => i.Code == "NODE_ISOLATED" && i.NodeId != null).Select(i => i.NodeId!));

            string[] localCodes = { "PORT_INVALID", "EDGE_SELF_LOOP", "EDGE_NODE_MISSING", "NODE_ID_DUP", "NODE_ISOLATED", "WIRE_EMPTY" };
            localIssues.AddRange(structural.Issues
                .Where(i => localCodes.Contains(i.Code))
                .Select(i => new AuditIssue(i.NodeId ?? "",
                    i.Severity == IssueSeverity.Error ? "error" : "warning",
                    i.Message,
                    FromLocalRule: true)));

            // 4. 本地悬空端子检查：同一元件合并成一条；PLC 备用通道和已报孤岛的节点不再重复提示
            _danglingTcs = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            await RunScriptAsync("window.getDanglingPortsReport();");
            var completed = await Task.WhenAny(_danglingTcs.Task, Task.Delay(5000));
            string danglingJson;
            if (completed == _danglingTcs.Task)
            {
                danglingJson = _danglingTcs.Task.Result;
            }
            else
            {
                danglingJson = "[]";
                LogService.Instance.AddLog("ElectricalDesignView", "悬空端子检查超时，已跳过", "notice");
            }

            localIssues.AddRange(ElectricalService.ParseDanglingReport(danglingJson)
                .Where(d => !isolatedIds.Contains(d.NodeId) && !IsSpareAllowed(typeById.GetValueOrDefault(d.NodeId)))
                .GroupBy(d => d.NodeId)
                .Select(g => new AuditIssue(g.Key, "warning",
                    $"元件存在 {g.Count()} 个未接线的悬空端子: {string.Join(", ", g.Select(d => d.PortId))}",
                    FromLocalRule: true)));

            // 4c. 拓扑分析 + 规则引擎（程序判定）
            var catalog = RuleCatalog.LoadEmbedded();
            var ruleById = catalog.ToDictionary(r => r.Id, StringComparer.Ordinal);

            var analysis = CircuitAnalyzer.Analyze(CircuitModel.FromSemanticJson(semanticJson));
            var findings = new RuleEngine(catalog).Run(analysis);

            localIssues.AddRange(findings.Select(f => new AuditIssue(
                f.NodeIds.FirstOrDefault() ?? "",
                f.Severity,
                $"[{f.RuleId}] {f.Message}{(f.NeedsHumanCheck ? "（需人工确认）" : "")}{StandardNote(ruleById, f.RuleId)}",
                FromLocalRule: true)));

            // 5. AI 只在“事实 + 程序已判定的问题”之上做工程判断
            StatusText = "AI 深度电气逻辑分析中...";
            var facts = FactsBuilder.Build(analysis, findings);
            var aiIssues = new List<AuditIssue>();
            var aiOk = true;
            try
            {
                var instructions = await ElectricalService.BuildAuditPromptAsync(registry, catalog, auditCriteria);
                _auditAgent = _agentFactory.CreateGeneralAgent("ElectricalAuditor", instructions);
                var aiResult = await _auditAgent.SendAsync(facts);

                var parsed = AiAuditParser.Parse(aiResult, analysis.Model, catalog);
                if (!parsed.Ok)
                {
                    aiOk = false;
                    LogService.Instance.AddLog("ElectricalDesignView", $"AI 审查结果无法解析：\n{aiResult}", "error");
                }
                else
                {
                    aiIssues.AddRange(parsed.Issues);
                    if (parsed.Dropped > 0)
                        LogService.Instance.AddLog("ElectricalDesignView",
                            $"AI 返回的 {parsed.Dropped} 条意见引用了不存在的器件，已丢弃", "notice");
                }
            }
            catch (Exception ex)
            {
                aiOk = false;
                LogService.Instance.AddLog("ElectricalDesignView", $"AI 审查调用失败: {ex.Message}", "error");
            }

            // 6. 合并结果，画布高亮
            var allIssues = localIssues.Concat(aiIssues).ToList();
            var errorCellIds = allIssues
                .Where(i => !string.IsNullOrEmpty(i.TargetId))
                .Select(i => i.TargetId)
                .Distinct()
                .ToList();

            // 保持原有调用方式：JS 端 highlightIssues 接收“JSON 字符串”并自行 JSON.parse
            var idsJson = JsonSerializer.Serialize(errorCellIds);
            await RunScriptAsync($"window.highlightIssues({JsonSerializer.Serialize(idsJson)});");

            ErrorCount = allIssues.Count(i => i.Severity == "error");
            var warningCount = allIssues.Count(i => i.Severity == "warning");

            StatusText = !aiOk
                ? $"审图部分完成：AI 分析失败，仅本地规则发现 {ErrorCount} 处错误、{warningCount} 处警告（详情见日志）"
                : allIssues.Count == 0
                    ? "审图完成：本地规则与 AI 均未发现问题"
                    : $"审图完成：发现 {ErrorCount} 处错误，{warningCount} 处警告";

            LogService.Instance.AddLog("ElectricalDesignView", StatusText,
                !aiOk ? "notice" : allIssues.Count == 0 ? "success" : "notice");

            AuditIssues = new ObservableCollection<AuditIssue>(allIssues);
        }
        catch (Exception ex)
        {
            StatusText = $"审图异常: {ex.Message}";
            LogService.Instance.AddLog("ElectricalDesignView", StatusText, "error");
        }
        finally
        {
            _isAuditing = false;
        }
    }

    private Task<string?> ShowAuditConfigDialogAsync()
    {
        var tcs = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        _dialogService.Show("AiAuditConfigDialog", null, r =>
        {
            if (r.Result == ButtonResult.OK && r.Parameters.ContainsKey("AuditRules"))
                tcs.TrySetResult(r.Parameters.GetValue<string>("AuditRules"));
            else
                tcs.TrySetResult(null);
        });
        return tcs.Task;
    }

    /// <summary>ExecuteScriptAsync 的返回值是 JSON 编码：函数返回字符串时要解一层，返回对象时原样使用。</summary>
    private static string UnwrapScriptString(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw) || raw == "null") return "";
        using var doc = JsonDocument.Parse(raw);
        return doc.RootElement.ValueKind == JsonValueKind.String
            ? doc.RootElement.GetString() ?? ""
            : raw;
    }

    private static Dictionary<string, string> ReadNodeTypes(string semanticJson)
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        if (string.IsNullOrWhiteSpace(semanticJson)) return map;
        try
        {
            var graph = JsonNode.Parse(semanticJson, documentOptions: new JsonDocumentOptions { AllowTrailingCommas = true }) as JsonObject;
            if (graph?["nodes"] is JsonArray nodes)
            {
                foreach (var n in nodes.OfType<JsonObject>())
                {
                    var id = n["id"]?.ToString();
                    if (!string.IsNullOrEmpty(id)) map[id] = n["type"]?.ToString() ?? "";
                }
            }
        }
        catch (JsonException) { /* 返回空表，调用方会提示 */ }
        return map;
    }

    /// <summary>PLC 的备用通道本来就会空着，不应报悬空。</summary>
    private static bool IsSpareAllowed(string? symbolType)
        => symbolType != null && symbolType.StartsWith("PLC", StringComparison.OrdinalIgnoreCase);

    private static bool LooksLikeJsonArray(string? text)
    {
        var s = text?.Trim() ?? "";
        var a = s.IndexOf('[');
        var b = s.LastIndexOf(']');
        return a >= 0 && b > a;
    }

    // 创建元件
    private async Task ExecuteAiCreateComponentAsync()
    {
        try
        {
            var template = await ShowCreateComponentDialogAsync();
            if (template == null)
            {
                StatusText = "已取消创建元件";
                return;
            }

            // 已占用的 type：现有元件库 + 内置库 + 2D 封装库 + 提示词里的保留名/别名
            var existingIds = ComponentTemplates.Select(t => t.Id)
                .Concat(ElectricalCatalog.GetSymbolCatalog().Select(t => t.Id))
                .Concat(ElectricalCatalog.GetGraphCatalog().Select(t => t.Id))
                .Concat(ComponentRegistry.TypeAliases.Keys)
                .Concat(ComponentRegistry.AmbiguousTypes.Keys)
                .Append(ComponentRegistry.GenericCustomType)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

            // 1. 规范化（GUID → 可读 type、端子位置修正…），2. 校验
            foreach (var note in ComponentTemplateValidator.Normalize(template, existingIds))
                LogService.Instance.AddLog("ElectricalDesignView", note, "info");

            var (errors, warnings) = ComponentTemplateValidator.Validate(template);
            foreach (var w in warnings)
                LogService.Instance.AddLog("ElectricalDesignView", $"元件「{template.Name}」: {w}", "notice");

            if (errors.Count > 0)
            {
                StatusText = $"AI 创建元件失败：{errors[0]}";
                LogService.Instance.AddLog("ElectricalDesignView", $"元件校验未通过：\n- {string.Join("\n- ", errors)}", "error");
                return;
            }

            // 写入库并自动刷新到工具箱与画布前端
            await AddCustomComponentAsync(template);

            var model = ComponentTemplateValidator.GetAttr(template, "型号", "MODEL", "Model", "规格", "SPEC");
            StatusText = $"已通过 AI 创建元件: {template.Name} (type: {template.Id}" +
                         (model != null ? $", 型号: {model})" : ")");
            LogService.Instance.AddLog("ElectricalDesignView", StatusText, "success");
        }
        catch (Exception ex)
        {
            StatusText = $"创建元件异常: {ex.Message}";
            LogService.Instance.AddLog("ElectricalDesignView", StatusText, "error");
        }
    }

    private Task<ComponentTemplate?> ShowCreateComponentDialogAsync()
    {
        var tcs = new TaskCompletionSource<ComponentTemplate?>(TaskCreationOptions.RunContinuationsAsynchronously);
        _dialogService.Show("AiCreateComponentDialog", null, r =>
        {
            if (r.Result == ButtonResult.OK && r.Parameters.ContainsKey("Template"))
                tcs.TrySetResult(r.Parameters.GetValue<ComponentTemplate>("Template"));
            else
                tcs.TrySetResult(null);
        });
        return tcs.Task;
    }
    // 单页原理图
    private async Task ExecuteAiGenerateAsync()
    {
        if (!IsCanvasReady) return;

        // 1. 提取当前已加载的所有自定义元件，传给弹窗展示
        var customComponents = ComponentTemplates.Where(t => !t.IsBuiltIn).ToList();
        var dialogParams = new DialogParameters
    {
        { "CustomComponents", customComponents }
    };

        var tcs = new TaskCompletionSource<string?>();

        // 2. 呼出输入设计需求弹窗
        _dialogService.Show("AiGeneratePromptDialog", dialogParams, r =>
        {
            if (r.Result == ButtonResult.OK && r.Parameters.ContainsKey("UserPrompt"))
            {
                tcs.SetResult(r.Parameters.GetValue<string>("UserPrompt"));
            }
            else
            {
                tcs.SetResult(null); // 用户取消
            }
        });

        var userRequest = await tcs.Task;
        if (string.IsNullOrWhiteSpace(userRequest))
        {
            StatusText = "已取消 AI 生成";
            return;
        }

        await RunAiGenerateCoreAsync(userRequest);
    }

    /// <summary>
    /// AI 单页原理图生成核心：弹窗版（<see cref="ExecuteAiGenerateAsync"/>）与
    /// AI 助手本地 API 桥（POST /electrical/generate, mode=single）共用。
    /// userRequest 已由调用方取得（弹窗输入或 HTTP body）。
    /// </summary>
    private async Task RunAiGenerateCoreAsync(string userRequest)
    {
        if (!IsCanvasReady) return;

        // 用户确认需求，开始调用大模型
        StatusText = "AI 正在根据你的需求设计电气图...";
        LogService.Instance.AddLog("ElectricalDesignView", $"设计需求: {userRequest}", "alert");

        try
        {
            var registry = await BuildComponentRegistryAsync();
            var systemInstructions = await ElectricalService.BuildGenerationPromptAsync(registry);
            _generateAgent = _agentFactory.CreateGeneralAgent("ElectricalGenerator", systemInstructions);
            var validator = new DiagramValidator(registry);

            string? aiJson = null;
            string message = userRequest;
            for (int attempt = 1; attempt <= MaxAiAttempts; attempt++)
            {
                StatusText = attempt == 1 ? "AI 正在根据你的需求设计电气图..." : $"图纸校验未通过，AI 正在修正（第 {attempt} 次）...";

                var aiRaw = await _generateAgent.SendAsync(message);
                var candidate = ExtractJsonObject(aiRaw);
                if (string.IsNullOrEmpty(candidate))
                {
                    LogService.Instance.AddLog("ElectricalDesignView", aiRaw, "error");
                    message = $"{userRequest}\n\n你上一次的输出不是合法的 JSON 对象，请只输出 JSON。";
                    continue;
                }

                var result = validator.Validate(candidate);
                foreach (var i in result.Issues.Where(i => i.Severity != IssueSeverity.Error))
                    LogService.Instance.AddLog("ElectricalDesignView", i.Message, i.Severity == IssueSeverity.Warning ? "notice" : "info");

                if (!result.HasErrors) { aiJson = result.NormalizedJson; break; }

                LogService.Instance.AddLog("ElectricalDesignView", $"第 {attempt} 次校验未通过：\n{result.ToFeedback()}", "notice");
                message = DiagramValidator.BuildRetryMessage(userRequest, result);
            }

            if (aiJson == null)
            {
                StatusText = "AI 生成失败：多次修正后仍未通过元件/端子校验，详情见日志";
                return;
            }

            // 确保前端获取到了最新的自定义元件定义（包括 CAD 导入的原件）
            await SendCustomLibraryToWebViewAsync();

            // ★ 单页原理图生成前把图纸类型归一为 schematic（2026-10-18 修）：
            //   前端 applyAiGeneratedDiagram 的「端口对齐后处理 / 不对齐丢边」按
            //   window.CURRENT_SHEET_KIND 分流 —— 若当前停在系统图上，生成的原理图
            //   会绕过对齐铁律生出 L 形导线。生成内容就是原理图，类型随之归一。
            if (CurrentTab != null)
            {
                CurrentTab.SheetKind = ElectricalCatalog.KindSchematic;
                if (CurrentTab.Metadata != null) CurrentTab.Metadata.SheetKind = ElectricalCatalog.KindSchematic;
            }
            await RunScriptAsync("window.setSheetKind(\"schematic\");");

            // 将 JSON 数据交给前端渲染并自动排版
            var escaped = JsonSerializer.Serialize(aiJson);
            await RunScriptAsync($"window.applyAiGeneratedDiagram({escaped});");

            StatusText = "AI 原理图生成完毕！";


            // 2. ★ 核心联动：暂存原理图状态，并自动构建 2D 布局 Tab
            await SaveActiveTabStateAsync();
            var (nodes, _) = await ExtractCurrentDiagramModelAsync();

            if (nodes.Count > 0)
            {
                StatusText = "AI 正在同步规划 2D 机柜物理安装板布局...";

                // 获取 2D 物理元件库
                var footprints = ElectricalCatalog.GetGraphCatalog();
                // 自动算法生成 2D 柜体拓扑
                var panelJson = ElectricalService.Generate2DLayoutJson(nodes, footprints);

                // 检查或新建 2D 布局标签页
                var panelTabTitle = $"{CurrentTab.Title}_2D布局";
                var panelTab = OpenTabs.FirstOrDefault(t => t.Title == panelTabTitle);
                if (panelTab == null)
                {
                    panelTab = new DiagramTabItem
                    {
                        Title = panelTabTitle,
                        JsonContent = panelJson,
                        Metadata = new DiagramMetadata
                        {
                            Title = panelTabTitle,
                            Description = "由 AI 原理图同步派生的 2D 导轨装配图"
                        }
                    };
                    // ★ 同步挂进 ActiveProject.Pages（防孤儿图纸）
                    RegisterTabToActiveProject(panelTab);
                }
                else
                {
                    panelTab.JsonContent = panelJson;
                }

                StatusText = "原理图设计完成！已同步生成 2D 机柜物理装配图，可点击标签页查看！";

                LogService.Instance.AddLog("ElectricalDesignView", StatusText, "success");
            }
        }

        catch (Exception ex)
        {
            StatusText = $"生成出错: {ex.Message}";
            LogService.Instance.AddLog("ElectricalDesignView", StatusText, "error");
        }
    }

    // 系统电缆连接图（分析小屋等成套系统）：语义 {nodes,edges} → Dagre 排版 → 自动附加 A3 图框与标题栏
    private async Task ExecuteAiSystemDiagramAsync()
    {
        if (!IsCanvasReady) return;

        // 1. 呼出输入设计需求弹窗（与单页绘图共用）
        var tcs = new TaskCompletionSource<string?>();
        _dialogService.Show("AiGeneratePromptDialog", null, r =>
        {
            if (r.Result == ButtonResult.OK && r.Parameters.ContainsKey("UserPrompt"))
                tcs.SetResult(r.Parameters.GetValue<string>("UserPrompt"));
            else
                tcs.SetResult(null);
        });

        var userRequest = await tcs.Task;
        if (string.IsNullOrWhiteSpace(userRequest)) { StatusText = "已取消 AI 系统图生成"; return; }

        await RunAiSystemDiagramCoreAsync(userRequest);
    }

    /// <summary>
    /// AI 系统电缆连接图生成核心：弹窗版（<see cref="ExecuteAiSystemDiagramAsync"/>）与
    /// AI 助手本地 API 桥（POST /electrical/generate, mode=system）共用。
    /// </summary>
    private async Task RunAiSystemDiagramCoreAsync(string userRequest)
    {
        if (!IsCanvasReady) return;

        StatusText = "AI 正在规划系统电缆连接图...";
        LogService.Instance.AddLog("ElectricalDesignView", $"系统图设计需求: {userRequest}", "alert");

        try
        {
            var registry = await BuildComponentRegistryAsync();
            var systemInstructions = await ElectricalService.BuildSystemCablePromptAsync(registry);
            _generateAgent = _agentFactory.CreateGeneralAgent("ElectricalSystemDiagram", systemInstructions);
            var validator = new DiagramValidator(registry);

            string? aiJson = null;
            string message = userRequest;
            for (int attempt = 1; attempt <= MaxAiAttempts; attempt++)
            {
                StatusText = attempt == 1 ? "AI 正在规划系统电缆连接图..." : $"系统图校验未通过，AI 正在修正（第 {attempt} 次）...";

                var aiRaw = await _generateAgent.SendAsync(message);
                var candidate = ExtractJsonObject(aiRaw);
                if (string.IsNullOrEmpty(candidate))
                {
                    LogService.Instance.AddLog("ElectricalDesignView", aiRaw, "error");
                    message = $"{userRequest}\n\n你上一次的输出不是合法的 JSON 对象，请只输出 JSON。";
                    continue;
                }

                var result = validator.Validate(candidate);
                foreach (var i in result.Issues.Where(i => i.Severity != IssueSeverity.Error))
                    LogService.Instance.AddLog("ElectricalDesignView", i.Message, i.Severity == IssueSeverity.Warning ? "notice" : "info");

                if (!result.HasErrors) { aiJson = result.NormalizedJson; break; }

                LogService.Instance.AddLog("ElectricalDesignView", $"第 {attempt} 次校验未通过：\n{result.ToFeedback()}", "notice");
                message = DiagramValidator.BuildRetryMessage(userRequest, result);
            }

            if (aiJson == null)
            {
                StatusText = "AI 系统图生成失败：多次修正后仍未通过元件/端子校验，详情见日志";
                return;
            }

            // 确保前端拿到最新自定义元件定义，再交给前端 Dagre 排版渲染
            await SendCustomLibraryToWebViewAsync();

            // ★ AI 系统图生成在「系统图」上：标记图纸类型 → 左侧切系统符号库 + 前端放置守卫。
            //   ★★ 必须在下发图纸**之前**调用 setSheetKind("system")（2026-10-18 修）：
            //      applyAiGeneratedDiagram 的「端口对齐后处理 / 不对齐丢边 / 拐点固化」
            //      都按 window.CURRENT_SHEET_KIND 分流 —— 迟切类型时前端还停在 schematic，
            //      会把拓扑布局为对齐而平移扭曲、再把对不齐的电缆整条丢空。
            if (CurrentTab != null)
            {
                CurrentTab.SheetKind = ElectricalCatalog.KindSystem;
                if (CurrentTab.Metadata != null) CurrentTab.Metadata.SheetKind = ElectricalCatalog.KindSystem;
            }
            ToolboxKind = ElectricalCatalog.KindSystem;
            await RunScriptAsync("window.setSheetKind(\"system\");");

            var escaped = JsonSerializer.Serialize(aiJson);
            await RunScriptAsync($"window.applyAiGeneratedDiagram({escaped});");

            // 渲染完成后附加标准 A3 图框与标题栏（内容取自当前 Tab 元数据）
            await InsertA3BorderFromCurrentTabAsync();

            StatusText = "系统电缆连接图生成完毕！已自动附加 A3 图框与标题栏（本图仅可放置系统符号）。";
            LogService.Instance.AddLog("ElectricalDesignView", StatusText, "success");
        }
        catch (Exception ex)
        {
            StatusText = $"系统图生成出错: {ex.Message}";
            LogService.Instance.AddLog("ElectricalDesignView", StatusText, "error");
        }
    }

    // 多页原理图
    private async Task ExecuteAiMultisheetGenerateAsync()
    {
        if (!IsCanvasReady) return;

        // 1. 弹出需求对话框
        var tcs = new TaskCompletionSource<string?>();
        // 1. 提取当前已加载的所有自定义元件，传给弹窗展示
        var customComponents = ComponentTemplates.Where(t => !t.IsBuiltIn).ToList();
        _dialogService.Show("AiGeneratePromptDialog", null, r =>
        {
            if (r.Result == ButtonResult.OK && r.Parameters.ContainsKey("UserPrompt"))
                tcs.SetResult(r.Parameters.GetValue<string>("UserPrompt"));
            else
                tcs.SetResult(null);
        });

        var userRequest = await tcs.Task;
        if (string.IsNullOrWhiteSpace(userRequest)) return;

        await RunAiMultisheetCoreAsync(userRequest);
    }

    /// <summary>
    /// AI 成套多页工程生成核心：弹窗版（<see cref="ExecuteAiMultisheetGenerateAsync"/>）与
    /// AI 助手本地 API 桥（POST /electrical/generate, mode=multisheet）共用。
    /// </summary>
    private async Task RunAiMultisheetCoreAsync(string userRequest)
    {
        if (!IsCanvasReady) return;

        StatusText = "AI 正在按照 GB/T 标准规划 9 大分册电气原理图工程...";
        LogService.Instance.AddLog("ElectricalDesignView", $"启动成套电气图纸设计需求: {userRequest}", "alert");

        try
        {
            var registry = await BuildComponentRegistryAsync();
            var systemInstructions = await ElectricalService.BuildMultisheetGenerationPromptAsync(registry);
            _generateAgent = _agentFactory.CreateGeneralAgent("MultiSheetElectricalArchitect", systemInstructions);
            var validator = new DiagramValidator(registry);

            string? aiJson = null;
            string message = userRequest;
            for (int attempt = 1; attempt <= MaxAiAttempts; attempt++)
            {
                var aiRaw = await _generateAgent.SendAsync(message);
                var candidate = ExtractJsonObject(aiRaw);
                if (string.IsNullOrEmpty(candidate))
                {
                    message = $"{userRequest}\n\n你上一次的输出不是合法的 JSON 对象，请只输出 JSON。";
                    continue;
                }

                var result = validator.ValidateMultiSheet(candidate);
                if (!result.HasErrors) { aiJson = result.NormalizedJson; break; }

                LogService.Instance.AddLog("ElectricalDesignView", $"第 {attempt} 次校验未通过：\n{result.ToFeedback()}", "notice");
                message = DiagramValidator.BuildRetryMessage(userRequest, result);
            }

            if (aiJson == null) { StatusText = "AI 生成多页工程失败：校验未通过，详情见日志"; return; }

            // NormalizedJson 里 attributes / tableData 的数字已转成字符串，不会再触发 DTO 反序列化异常
            var projectDto = JsonSerializer.Deserialize<MultiSheetProjectDto>(aiJson,
                new JsonSerializerOptions { PropertyNameCaseInsensitive = true });

            // 3. 反序列化多页工程结构
            if (projectDto == null || projectDto.Sheets.Count == 0)
            {
                StatusText = "多页工程解析失败，图纸清单为空";
                return;
            }

            // 4. 清理当前旧标签页，批量填充 10 张成套工程图纸 Tab！
            //    ★ 成套生成 = 新工程：重建 ActiveProject 并把全部 tab 挂进 Pages（防孤儿图纸）
            OpenTabs.Clear();
            var footprints = ElectricalCatalog.GetGraphCatalog();
            var generatedTabs = ElectricalService.BuildTabsFromProjectDto(projectDto, footprints);

            var batchProj = new ElectricalProjectModel
            {
                ProjectName = projectDto.ProjectName ?? $"成套工程_{DateTime.Now:HHmmss}"
            };
            WorkspaceProjects.Add(batchProj);
            ActiveProject = batchProj;
            CurrentProjectTitle = batchProj.ProjectName;

            foreach (var tab in generatedTabs)
            {
                RegisterTabToActiveProject(tab);
            }
            RefreshProjectTree();

            // 5. 默认自动切换聚焦到第 3 页（主电源分配图）或第 5 页（主回路）
            var activeTab = OpenTabs.FirstOrDefault(t => t.Title.Contains("主电源")) ?? OpenTabs.FirstOrDefault();
            if (activeTab != null)
            {
                await SwitchToTabSafelyAsync(activeTab);
            }

            StatusText = $"成套电气图纸生成完毕！共计生成 {OpenTabs.Count} 页完整图纸（含 2D 物理机柜布局）！";
            LogService.Instance.AddLog("ElectricalDesignView", StatusText, "success");
        }
        catch (Exception ex)
        {
            StatusText = $"生成成套图纸异常: {ex.Message}";
            LogService.Instance.AddLog("ElectricalDesignView", StatusText, "error");
        }
    }

    // 生成 PLC 结构化文本 (ST) 程序
    private bool _isGeneratingPlc;

    private const int MaxSclAttempts = 3;


    private Task<IoList?> ShowIoListDialogAsync(IoList draft)
    {
        var tcs = new TaskCompletionSource<IoList?>(TaskCreationOptions.RunContinuationsAsynchronously);
        _dialogService.Show("IoListConfirmDialog", new DialogParameters { { "IoList", draft } }, r =>
        {
            if (r.Result == ButtonResult.OK && r.Parameters.ContainsKey("IoList"))
                tcs.TrySetResult(r.Parameters.GetValue<IoList>("IoList"));
            else
                tcs.TrySetResult(null);
        });
        return tcs.Task;
    }

    /// <summary>
    /// 扫描当前图纸的 PLC 通道（前端 scanAllPlcChannelsOnGraph）。
    /// portId / 类型 / 地址以 SYMBOL_DEFS.plcConfig 为真源，覆盖集中式与分散式两种画法。
    /// </summary>
    private async Task<List<PlcChannelModel>> ExtractPlcChannelsAsync()
    {
        try
        {
            var raw = await RunScriptAsync("window.scanAllPlcChannelsOnGraph();");
            if (string.IsNullOrWhiteSpace(raw) || raw == "null" || raw == "\"[]\"") return new();
            var json = JsonSerializer.Deserialize<string>(raw) ?? raw;
            return JsonSerializer.Deserialize<List<PlcChannelModel>>(json,
                new JsonSerializerOptions { PropertyNameCaseInsensitive = true }) ?? new();
        }
        catch (Exception ex)
        {
            LogService.Instance.AddLog("ElectricalDesignView", "PLC 通道扫描失败，回退导线拓扑提取: " + ex.Message, "notice");
            return new();
        }
    }


    private async Task ExecuteGeneratePlcCodeAsync()
    {
        if (!IsCanvasReady || _isGeneratingPlc) return;

        _isGeneratingPlc = true;
        try
        {
            // 1. 从图纸提取 IO，生成草稿清单
            StatusText = "正在分析原理图 PLC I/O 接线拓扑...";
            var (nodes, edges) = await ExtractCurrentDiagramModelAsync();

            // 通道扫描优先（覆盖集中式 DI0.0 与分散式 IN/OUT 两种画法）；
            // 老图纸没有 plcConfig 时回退到按导线拓扑提取。
            var channels = await ExtractPlcChannelsAsync();
            var plc = channels.Count > 0
                ? ElectricalService.ExtractPlcIoContextFromChannels(channels, nodes)
                : ElectricalService.ExtractPlcIoContext(nodes, edges);

            if (plc.Inputs.Count == 0 && plc.Outputs.Count == 0)
            {
                MessageBox.Show("当前图纸中未检测到连接至 PLC 的 I/O 导线，请先在原理图中将按钮、接触器与 PLC 模块连线！",
                    "提示", MessageBoxButton.OK, MessageBoxImage.Warning);
                StatusText = "未找到有效的 PLC I/O 拓扑";
                return;
            }
            foreach (var w in plc.Warnings)
                LogService.Instance.AddLog("ElectricalDesignView", $"PLC I/O 提示: {w}", "notice");

            var draft = IoListBuilder.FromContext(plc, CurrentTab?.Title ?? "PLC");

            // 2. 用户确认 IO 清单（地址、符号名、触点性质、控制要求，可选导入外部 IO 表核对）
            var io = await ShowIoListDialogAsync(draft);
            if (io == null)
            {
                StatusText = "已取消 PLC 程序生成";
                return;
            }

            // 3. 生成 → 静态校验 → 带着问题清单让 AI 修正
            var ioTable = IoListExporter.ToPromptTable(io);
            var agent = _agentFactory.CreateGeneralAgent("PlcProgrammer", ElectricalService.ReadPlcTiaPrompt());
            var options = new SclValidationOptions();               // 工程里已有的块/DB 名称可加到 ExtraKnownSymbols

            var message = SclPromptBuilder.BuildTiaUserPrompt(io, ioTable, plc);
            string? code = null;
            SclValidationResult? check = null;

            for (int attempt = 1; attempt <= MaxSclAttempts; attempt++)
            {
                StatusText = attempt == 1
                    ? "AI 正在根据确认后的 IO 清单编写 TIA SCL 程序..."
                    : $"静态检查未通过，AI 正在修正（第 {attempt} 次）...";

                var reply = await agent.SendAsync(message);
                var candidate = ExtractCode(reply);
                if (string.IsNullOrWhiteSpace(candidate))
                {
                    LogService.Instance.AddLog("ElectricalDesignView", $"AI 未返回代码块：\n{reply}", "error");
                    message = $"{message}\n\n你上一次没有输出 ```scl 代码块，请只输出一个完整的 ```scl 代码块。";
                    continue;
                }

                code = candidate;
                check = SclStaticValidator.Validate(code, io, options);

                foreach (var f in check.Findings.Where(f => f.Severity != IssueSeverity.Error))
                    LogService.Instance.AddLog("ElectricalDesignView", $"SCL 检查: {(f.Line > 0 ? $"第 {f.Line} 行 " : "")}{f.Message}",
                        f.Severity == IssueSeverity.Warning ? "notice" : "info");

                if (!check.HasErrors) break;

                LogService.Instance.AddLog("ElectricalDesignView", $"第 {attempt} 次静态检查未通过：\n{check.ToFeedback()}", "notice");
                message = SclStaticValidator.BuildRetryMessage(ioTable, code, check);
            }

            if (code == null || check == null)
            {
                StatusText = "AI 未能生成有效的 PLC 程序";
                return;
            }

            // 4. 仍有错误：不要静默保存，让用户决定
            var unresolved = check.HasErrors ? check.Findings.Where(f => f.Severity == IssueSeverity.Error).ToList() : new List<SclFinding>();
            if (unresolved.Count > 0)
            {
                var answer = MessageBox.Show(
                    $"多次修正后程序仍有 {unresolved.Count} 个静态检查错误：\n\n" +
                    string.Join("\n", unresolved.Take(6).Select(f => $"• {f.Message}")) +
                    "\n\n是否仍然保存，供你手工修改？",
                    "静态检查未通过", MessageBoxButton.YesNo, MessageBoxImage.Warning);
                if (answer != MessageBoxResult.Yes)
                {
                    StatusText = "已放弃保存：程序未通过静态检查";
                    return;
                }
            }

            var banner = "(* AI 生成，未经 TIA 编译、仿真和现场验证。下载到 PLC 前必须由工程师审查，尤其是急停、过载和联锁逻辑。 *)\n" +
                         (unresolved.Count > 0
                             ? $"(* 警告：本文件仍有 {unresolved.Count} 个静态检查错误，不能直接导入 *)\n"
                             : "");
            code = banner + code;

            // 5. 保存 SCL 源文件；同时导出确认后的变量表，方便在 TIA 里先导入变量表
            var dialog = new SaveFileDialog
            {
                Filter = "TIA SCL 源文件 (*.scl)|*.scl|所有文件 (*.*)|*.*",
                FileName = $"{CurrentTab?.Title ?? "PLC"}_Logic_{DateTime.Now:yyyyMMdd_HHmmss}.scl"
            };
            if (dialog.ShowDialog() != true)
            {
                StatusText = "已取消保存 PLC 程序";
                return;
            }

            await File.WriteAllTextAsync(dialog.FileName, code, new UTF8Encoding(true));
            var tagsPath = Path.ChangeExtension(dialog.FileName, null) + "_tags.csv";
            await File.WriteAllTextAsync(tagsPath, IoListExporter.ToTiaCsv(io), new UTF8Encoding(true));

            var name = Path.GetFileName(dialog.FileName);
            StatusText = unresolved.Count == 0
                ? $"PLC 程序已生成: {name}（已通过静态检查；仍须在 TIA 中编译、仿真并人工审查）"
                : $"PLC 程序已保存: {name}，但仍有 {unresolved.Count} 个静态检查错误";
            LogService.Instance.AddLog("ElectricalDesignView", $"{StatusText}；变量表: {tagsPath}",
                unresolved.Count == 0 ? "success" : "notice");

            OpenFileSafely(dialog.FileName);
        }
        catch (Exception ex)
        {
            StatusText = $"生成 PLC 程序异常: {ex.Message}";
            LogService.Instance.AddLog("ElectricalDesignView", StatusText, "error");
        }
        finally
        {
            _isGeneratingPlc = false;
        }
    }




    private static string BuildPlcUserPrompt(PlcIoContext plc)
    {
        string Line(PlcIoPinMapping p) =>
            $"- {p.Address} ({p.Pin}) | 设备: {p.ConnectedDevice} | 触点: {(p.Contact.Length == 0 ? "未知/不适用" : p.Contact)} | {p.FunctionDescription}";

        var sb = new StringBuilder();
        sb.AppendLine($"# 控制器: {plc.ControllerType}");
        sb.AppendLine("## 输入分配 (Inputs)");
        foreach (var i in plc.Inputs) sb.AppendLine(Line(i));
        sb.AppendLine("## 输出分配 (Outputs)");
        foreach (var o in plc.Outputs) sb.AppendLine(Line(o));

        if (plc.SafetyCircuits.Count > 0)
        {
            sb.AppendLine("## 安全相关输入");
            foreach (var s in plc.SafetyCircuits) sb.AppendLine($"- {s}");
        }
        if (plc.Warnings.Count > 0)
        {
            sb.AppendLine("## 图纸分析提示（请在注释里体现）");
            foreach (var w in plc.Warnings) sb.AppendLine($"- {w}");
        }
        sb.AppendLine("\n请根据以上接线生成完整的可执行控制程序。");
        return sb.ToString();
    }

    /// <summary>提取代码块；有多个代码块时取最长的，没有围栏时原样返回。</summary>
    private static string ExtractCode(string? text) => SclPromptBuilder.ExtractCodeBlock(text);

    private static void OpenFileSafely(string path)
    {
        try
        {
            Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
        }
        catch (Exception)
        {
            // .scl 常常没有关联程序：改为在资源管理器中定位，而不是把“已保存”误报成失败
            try { Process.Start("explorer.exe", $"/select,\"{path}\""); } catch { /* 忽略 */ }
        }
    }

    // 电气容量与线径校核
    private async Task ExecuteSizingCheckAsync()
    {
        if (!IsCanvasReady) return;

        try
        {
            StatusText = "正在校核图纸电气容量与选型...";
            var (nodes, edges) = await ExtractCurrentDiagramModelAsync();
            var results = ElectricalService.AnalyzeSizing(nodes, edges);

            if (results.Count == 0)
            {
                StatusText = "图纸中未找到三相电动机 (Motor)，无需进行动力匹配计算（单相电机、风机、加热器暂不支持）。";
                LogService.Instance.AddLog("ElectricalDesignView", StatusText, "notice");
                return;
            }

            var sb = new StringBuilder();
            sb.AppendLine("【电气容量与导线选型校核报告】（辅助计算，须经工程师复核）");
            foreach (var r in results)
            {
                sb.AppendLine($"\n▶ 电机设备: {r.MotorLabel}");
                if (r.RatedCurrentA > 0)
                {
                    if (r.PowerKw > 0) sb.AppendLine($"  - 功率: {r.PowerKw:0.##} kW");
                    sb.AppendLine($"  - 额定电流 Ie: {r.RatedCurrentA:0.#} A（{r.CurrentSource}）");
                    sb.AppendLine($"  - 推荐断路器: {r.RecommendedBreaker}");
                    sb.AppendLine($"  - 推荐交流接触器: {r.RecommendedContactor}");
                    sb.AppendLine($"  - 推荐热过载继电器: {r.RecommendedThermalRelay}");
                    sb.AppendLine($"  - 推荐动力电缆截面: 【{r.RecommendedWireCrossSection}】");
                }
                foreach (var e in r.Errors) sb.AppendLine($"  ✖ {e}");
                foreach (var w in r.Warnings) sb.AppendLine($"  ⚠ {w}");
            }

            var errorCount = results.Sum(r => r.Errors.Count);
            var warnCount = results.Sum(r => r.Warnings.Count);

            LogService.Instance.AddLog("ElectricalDesignView", sb.ToString(),
                errorCount > 0 ? "error" : warnCount > 0 ? "notice" : "success");
            StatusText = $"已完成 {results.Count} 台电机的容量核算：{errorCount} 处器件不匹配，{warnCount} 条提示，详情见下方日志面板！";
        }
        catch (Exception ex)
        {
            StatusText = $"容量校核异常: {ex.Message}";
            LogService.Instance.AddLog("ElectricalDesignView", StatusText, "error");
        }
    }




    #endregion

    #region 面板

    private const double DefaultWidth = 300;

    private double _lastComponentWidth = DefaultWidth;
    private double _lastPropertyWidth = DefaultWidth;

    private bool _isComponentOpen = true;
    public bool IsComponentOpen
    {
        get => _isComponentOpen;
        set => SetProperty(ref _isComponentOpen, value);
    }

    private bool _isPropertyOpen = true;
    public bool IsPropertyOpen
    {
        get => _isPropertyOpen;
        set => SetProperty(ref _isPropertyOpen, value);
    }

    private GridLength _componentWidth = new GridLength(300);
    public GridLength ComponentWidth
    {
        get => _componentWidth;
        set
        {
            if (SetProperty(ref _componentWidth, value))
            {
                // 只要宽度发生变化，自动维护状态
                if (value.Value > 0)
                {
                    _lastComponentWidth = value.Value;
                    IsComponentOpen = true;  // 宽度大于0，必然是打开
                }
                else
                {
                    IsComponentOpen = false; // 宽度等于0，必然是折叠
                }
            }
        }
    }
    private GridLength _propertyWidth = new GridLength(300);
    public GridLength PropertyWidth
    {
        get => _propertyWidth;
        set
        {
            if (SetProperty(ref _propertyWidth, value))
            {
                // 只要宽度发生变化，自动维护状态
                if (value.Value > 0)
                {
                    _lastPropertyWidth = value.Value;
                    IsPropertyOpen = true;  // 宽度大于0，必然是打开
                }
                else
                {
                    IsPropertyOpen = false; // 宽度等于0，必然是折叠
                }
            }
        }
    }


    private void OnToggleComponentPanel()
    {
        ComponentWidth = IsComponentOpen ? new GridLength(0) : new GridLength(_lastComponentWidth);
    }

    private void OnTogglePropertyPanel()
    {
        PropertyWidth = IsPropertyOpen ? new GridLength(0) : new GridLength(_lastPropertyWidth);
    }


    #endregion

    #region 菜单

    /// <summary>
    /// 点击 Tab 时自动展开 Ribbon
    ///
    /// 注意：
    /// 这里只负责“展开”
    /// Tab 的实际切换由 TabControl 自己完成。
    /// </summary>
    public DelegateCommand OpenRibbonCommand { get; }

    /// <summary>
    /// 手动展开 / 最小化 Ribbon
    /// </summary>
    public DelegateCommand ToggleRibbonCommand { get; }

    private bool _isRibbonExpanded = true;

    /// <summary>
    /// Ribbon 是否展开
    /// true  = 完整 Ribbon
    /// false = 只显示 Tab
    /// </summary>
    public bool IsRibbonExpanded
    {
        get => _isRibbonExpanded;
        set
        {
            if (SetProperty(ref _isRibbonExpanded, value))
            {
                RaisePropertyChanged(nameof(RibbonHeight));
                RaisePropertyChanged(nameof(RibbonToggleGlyph));
            }
        }
    }

    /// <summary>
    /// Ribbon 高度
    /// Excel 风格：
    /// 展开 = 150
    /// 最小化 = 34
    /// </summary>
    public double RibbonHeight => IsRibbonExpanded ? 150 : 34;

    /// <summary>
    /// Ribbon 右上角按钮图标
    /// </summary>
    public string RibbonToggleGlyph => IsRibbonExpanded ? "\ueab7" : "\ueab4";


    // 当前 Ribbon Tab
    private int _selectedRibbonTabIndex;

    /// <summary>
    /// 当前选中的 Ribbon Tab
    ///
    /// 0 = 主页
    /// 1 = 电气
    /// 2 = AI
    /// 3 = 视图
    /// </summary>
    public int SelectedRibbonTabIndex
    {
        get => _selectedRibbonTabIndex;
        set => SetProperty(ref _selectedRibbonTabIndex, value);
    }

    private void OpenRibbon()
    {
        if (!IsRibbonExpanded)
        {
            IsRibbonExpanded = true;
        }
    }

    private void ToggleRibbon()
    {
        IsRibbonExpanded = !IsRibbonExpanded;
    }


    #endregion

    #region 保存与切换

    private readonly SemaphoreSlim _tabSwitchLock = new(1, 1);

    /// <summary>
    /// ★ 修改指示器抑制窗口：程序化加载/还原图纸期间（clearCells / fromJSON / Dagre 排版 /
    ///   迁移 / 着色 / 适配）前端会上报 diagramChanged，这些不是用户改动，不能把刚打开的
    ///   图纸误标成「已修改」。在此时间点之前收到的 diagramChanged 一律忽略。
    /// </summary>
    private DateTime _dirtySuppressUntil = DateTime.MinValue;

    public ObservableCollection<DiagramTabItem> OpenTabs { get; } = new();

    private DiagramTabItem? _currentTab;
    public DiagramTabItem? CurrentTab
    {
        get => _currentTab;
        set
        {
            if (_currentTab == value) return;
        }
    }

    public DelegateCommand NewTabCommand { get; }
    public DelegateCommand<DiagramTabItem> CloseTabCommand { get; }
    public DelegateCommand<DiagramTabItem> SwitchTabCommand { get; } // 新增：供 XAML 绑定的切换命令

    // ★ 标签右键菜单：关闭所有 / 关闭左侧 / 关闭右侧
    public DelegateCommand CloseAllTabsCommand { get; }
    public DelegateCommand<DiagramTabItem> CloseLeftTabsCommand { get; }
    public DelegateCommand<DiagramTabItem> CloseRightTabsCommand { get; }

    // 安全切换 Tab，带有全局排队锁，防止旧数据被空白画布覆盖
    public async Task SwitchToTabSafelyAsync(DiagramTabItem? targetTab)
    {
        if (targetTab == null || !IsCanvasReady) return;

        // ★ 图纸类型强绑定：按目标 Tab 的图纸类型自动切换左侧符号库
        //   电气图 → 电气符号库 / 2D 布局图 → 电气图形库 / 系统图 → 系统符号库
        ToolboxKind = ResolveSheetKind(targetTab);

        // 如果点的是当前正在编辑的 Tab，直接确保选中态即可
        if (_currentTab == targetTab)
        {
            targetTab.IsSelected = true;
            return;
        }

        await _tabSwitchLock.WaitAsync();
        try
        {
            // 步骤 1：如果有正在编辑的旧 Tab，先从 WebView2 提取最新内容保存到旧 Tab 内部
            //   ★ 加两道防护：旧 tab 必须仍在 OpenTabs（活跃项目的页），且必须仍属于 ActiveProject。
            //     否则可能是「已关闭项目」残留的悬空 tab，导出空画布会覆盖掉已 flush 好的真实图元。
            var oldTabBelongsToActive = _currentTab != null
                && OpenTabs.Contains(_currentTab)
                && ActiveProject != null
                && ActiveProject.Pages.Contains(_currentTab);
            if (oldTabBelongsToActive)
            {
                var oldJson = await RequestExportJsonAsync();
                DiagLog($"[SwitchOut] 旧tab='{_currentTab!.Title}' len={oldJson?.Length ?? -1} valid={IsValidDiagramExport(oldJson)}");
                // 防止提取到空对象或异常内容（★ 含裸数组 "[]" 等坏数据，一律不写）
                if (IsValidDiagramExport(oldJson))
                {
                    _currentTab.JsonContent = oldJson;
                    _currentTab.Metadata.UpdateTime = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss");
                }
                _currentTab.IsSelected = false; // 取消旧 Tab 的选中高亮
            }

            // ★★ 2026-10-28 修「qf0 分闸后切页再切回自动合闸」：
            //   旧 Tab 离场前，先把画布上的开关运行态（分闸/按压/热继）写入持久化文件。
            //   真正丢失的原因是：切页回来时 loadDiagram 把 data.closed=false 一律复位成合闸。
            await PullRuntimeStateFromCanvasAsync();

            // 步骤 2：更新当前活跃 Tab 实例
            _currentTab = targetTab;
            RaisePropertyChanged(nameof(CurrentTab));

            // 同步 UI 高亮状态
            foreach (var t in OpenTabs)
            {
                t.IsSelected = (t == targetTab);
            }

            // 步骤 3：把目标 Tab 的数据下发到前端画布
            //   ★ 语义拓扑（{nodes,edges}，来自 AI 生成 / 系统图）→ Dagre 自动排版入口；
            //     X6 原生导出（{cells:[...]}）→ 直接加载入口。两者结构完全不同，必须分派。
            //   ★ 兼容历史坏数据（JsonContent="[]" 等）：无效内容一律按空画布加载，防止 fromJSON 抛错
            var jsonToLoad = IsValidDiagramExport(targetTab.JsonContent)
                || IsSemanticDiagram(targetTab.JsonContent)
                ? targetTab.JsonContent : "{\"cells\":[]}";
            var escaped = JsonSerializer.Serialize(jsonToLoad);
            var loadScript = IsSemanticDiagram(jsonToLoad)
                ? $"window.applyAiGeneratedDiagram({escaped});"
                : $"window.loadDiagram({escaped});";
            // ★ 加载期间抑制「已修改」标记：这段时间的 diagramChanged 是程序化写入，不是用户改动
            _dirtySuppressUntil = DateTime.Now.AddMilliseconds(1500);
            // ★★ 必须**先下发图纸类型、再加载图纸**（2026-10-18 修，与 AI 系统图生成同源）：
            //    语义拓扑（系统电缆连接图）走 applyAiGeneratedDiagram，其「端口对齐后处理 /
            //    不对齐丢边 / 拐点固化」按 window.CURRENT_SHEET_KIND 分流 —— 迟下发类型时
            //    前端还停留在上一张图纸的 kind，会把系统图的拓扑布局为对齐而平移扭曲、
            //    再把对不齐的电缆整条丢空（用户报障"系统电缆图里端口无法对齐、电缆必须弯折"）。
            var kindOfSheet = ResolveSheetKind(targetTab);
            targetTab.SheetKind = kindOfSheet;                 // 回填，保证后续读取一致
            if (targetTab.Metadata != null) targetTab.Metadata.SheetKind = kindOfSheet; // 随文件持久化
            await RunScriptAsync(
                $"window.setSheetKind({JsonSerializer.Serialize(kindOfSheet)});");
            // ★★ 2026-10-28：必须在 loadDiagram **之前**下发开关运行态，
            //   loadDiagram 内部会读 window.__RUNTIME_STATE 决定恢复分闸还是复位合闸。
            await PushRuntimeStateToCanvasAsync();
            await RunScriptAsync(loadScript);

            // ★ 2026-10-25：图纸刚重建 ⇒ ⓪恢复 PLC 在线标志 ①按画布开关状态对齐 PLC 输入 ②铺一遍 PLC 真值
            await PushRunModeAsync();          // 页面重载后 JS 状态清零 → 先恢复模式
            await PushSupplyGroupsAsync();     // ★ 电源链分组（跨页失电传播）
            await PushPlcLiveFlagAsync();
            await SyncInputsFromCanvasAsync();
            await PushPlcSnapshotAsync();

            StatusText = $"当前图纸: {targetTab.Title}" +
                $"（{ElectricalCatalog.KindDisplayName(kindOfSheet)}，仅可放置{ElectricalCatalog.KindSymbolName(kindOfSheet)}）" +
                (string.IsNullOrEmpty(targetTab.FilePath) ? " (未保存)" : "");

            // ★ Round 12：树高亮跟随真正切换到的图纸（修「双击图纸高亮乱跳」）
            SyncTreeNodeSelectionToActiveTab();
        }
        catch (Exception ex)
        {
            LogService.Instance.AddLog("ElectricalDesignView", $"切换图纸异常: {ex.Message}", "error");
        }
        finally
        {
            _tabSwitchLock.Release();
        }
    }

    // 新建
    private async void ExecuteNewTab()
    {
        var count = OpenTabs.Count + 1;
        var newTitle = $"电气图纸_{count}";

        var newTab = new DiagramTabItem
        {
            Title = newTitle,
            SheetKind = ElectricalCatalog.KindSchematic, // ★ 默认新建电气图
            FilePath = null, // 明确标记为尚未持久化到磁盘
            Metadata = new DiagramMetadata
            {
                Title = newTitle,
                Author = Environment.UserName,
                CreateTime = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss")
            },
            JsonContent = "{\"cells\":[]}" // 独立空白内容
        };

        // ★ 同步挂进 ActiveProject.Pages（防孤儿图纸）
        RegisterTabToActiveProject(newTab);
        RefreshProjectTree();

        //  自动切换至新 Tab 
        await SwitchToTabSafelyAsync(newTab);
    }

    /// <summary>
    /// Ribbon「系统图」：新建一张系统图 Tab（SheetKind=system），
    /// 切换到该 Tab 后左侧面板自动载入系统符号库，并挂载标准 A3 图框。
    /// </summary>
    private async Task ExecuteCreateSystemDiagramAsync()
    {
        if (!IsCanvasReady) return;

        // 1. 编号：系统图_1、系统图_2 ...
        var idx = 0;
        foreach (var t in OpenTabs)
        {
            if (ResolveSheetKind(t) == ElectricalCatalog.KindSystem) idx++;
        }
        var newTitle = $"系统图_{idx + 1}";

        var newTab = new DiagramTabItem
        {
            Title = newTitle,
            SheetKind = ElectricalCatalog.KindSystem, // ★ 系统图：仅可放置系统符号
            FilePath = null,
            Metadata = new DiagramMetadata
            {
                Title = newTitle,
                Author = Environment.UserName,
                Description = "系统电缆连接图（示意图符号，无电气端子）",
                CreateTime = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss")
            },
            JsonContent = "{\"cells\":[]}"
        };
        // ★ 同步挂进 ActiveProject.Pages（防孤儿图纸）
        RegisterTabToActiveProject(newTab);
        RefreshProjectTree();

        // 2. 切换过去（SwitchToTabSafelyAsync 会自动把左侧切为系统符号库 + 下发 setSheetKind）
        await SwitchToTabSafelyAsync(newTab);

        // 3. 系统图默认带 A3 图框与标题栏
        await InsertA3BorderFromCurrentTabAsync();

        StatusText = "已创建系统图：左侧已载入系统符号库，本图仅可放置系统符号（示意图，无端子）";
        LogService.Instance.AddLog("ElectricalDesignView", StatusText, "success");
    }

    // ══════════════ 资源管理器双击电气工程文件（参考 MindModule 的打开链路） ══════════════
    // 链路：资源管理器双击 → OpenElectricalFileEvent → ElectricalFileService（单例，防 GC 剪枝）
    //       → 校验文件 → ElectricalFileRequested → 这里建 Tab 并渲染（WebView 未就绪则挂起）
    private void OnElectricalFileRequested(object? sender, ElectricalFilePayload payload)
    {
        try
        {
            // 查重：同一文件已在某个 Tab 打开 → 直接聚焦
            var existing = OpenTabs.FirstOrDefault(t =>
                string.Equals(t.FilePath, payload.FilePath, StringComparison.OrdinalIgnoreCase));
            if (existing != null)
            {
                var focusTask = SwitchToTabSafelyAsync(existing);
                return;
            }

            var tab = new DiagramTabItem
            {
                FilePath = payload.FilePath,
                Title = payload.Title,
                Metadata = new DiagramMetadata { Title = payload.Title }
            };

            // 工程文档：恢复完整元数据（作者/创建时间等），标题以 metadata.title 为准；
            // ★ JsonContent 只放 graphData 子树 —— loadDiagram 吃的是裸 {cells:[...]}，
            //   喂整个工程文档（含 version/metadata 外壳）会渲染成空白画布
            try
            {
                using var doc = JsonDocument.Parse(payload.Json);
                if (doc.RootElement.TryGetProperty("graphData", out var graphEl))
                {
                    tab.JsonContent = graphEl.GetRawText();
                }
                else
                {
                    tab.JsonContent = payload.Json;     // 裸 cells 导出
                }
                if (doc.RootElement.TryGetProperty("metadata", out var mdEl))
                {
                    var md = JsonSerializer.Deserialize<DiagramMetadata>(mdEl.GetRawText(), _jsonoptions);
                    if (md != null)
                    {
                        tab.Metadata = md;
                        if (!string.IsNullOrWhiteSpace(md.Title)) tab.Title = md.Title;
                    }
                }
            }
            catch { /* 裸 cells 导出没有 metadata，保持文件名标题 */ }

            // ★ 修复「右键/双击打开图纸，未加入项目树」：
            //   把新打开的图纸挂进当前活跃工程（无工程则兜底建一个默认工程），
            //   再刷新项目树并落盘，否则这张图纸游离在 WorkspaceProjects 之外，树里永远看不到。
            RegisterTabToActiveProject(tab);
            RefreshProjectTree();
            SaveCurrentWorkspaceToDisk();

            if (IsCanvasReady)
            {
                var renderTask = SwitchToTabSafelyAsync(tab);
            }
            else
            {
                // 刚导航过来 WebView 还没起：先挂起，NavigationCompleted 后补渲染
                _pendingOpenTab = tab;
                LogService.Instance.AddLog("ElectricalDesign",
                    $"WebView 未就绪，挂起电气图纸待渲染: {payload.Title}", "info");
            }
            StatusText = $"已打开 {payload.Title}";
            LogService.Instance.AddLog("ElectricalDesign", $"已打开电气工程文件: {payload.FilePath}", "info");
        }
        catch (Exception ex)
        {
            StatusText = "打开失败：" + ex.Message;
            LogService.Instance.AddLog("ElectricalDesign", $"打开电气工程文件失败: {ex.Message}", "error");
        }
    }

    // 打开
    private async Task ExecuteLoadAsync()
    {
        if (!IsCanvasReady) return;

        var dialog = new OpenFileDialog
        {
            Filter = "电气工程文件 (*.json;*.elec)|*.json;*.elec",
            Multiselect = true
        };

        if (dialog.ShowDialog() != true) return;

        DiagramTabItem? targetTabToActivate = null;

        foreach (var file in dialog.FileNames)
        {
            // 查重：若已经打开该文件，直接聚焦该 Tab
            var existing = OpenTabs.FirstOrDefault(t => string.Equals(t.FilePath, file, StringComparison.OrdinalIgnoreCase));
            if (existing != null)
            {
                targetTabToActivate = existing;
                continue;
            }

            try
            {
                var raw = await File.ReadAllTextAsync(file);
                var tab = new DiagramTabItem
                {
                    FilePath = file,
                    Title = Path.GetFileNameWithoutExtension(file)
                };

                using var doc = JsonDocument.Parse(raw);
                if (doc.RootElement.TryGetProperty("graphData", out var graphEl))
                {
                    var projectDoc = JsonSerializer.Deserialize<ElectricalDiagramDocument>(raw);
                    tab.Metadata = projectDoc?.Metadata ?? new DiagramMetadata();
                    tab.Title = tab.Metadata.Title;
                    tab.JsonContent = graphEl.GetRawText();
                }
                else
                {
                    tab.JsonContent = raw;
                    tab.Metadata.Title = tab.Title;
                }

                // ★ 同步挂进 ActiveProject.Pages（防孤儿图纸）
                RegisterTabToActiveProject(tab);
                targetTabToActivate = tab;
            }
            catch (Exception ex)
            {
                LogService.Instance.AddLog("ElectricalDesignView", $"读取图纸失败 [{file}]: {ex.Message}", "error");
            }
        }

        // 全部加载完成后，自动切换到最后打开的那张图纸
        if (targetTabToActivate != null)
        {
            await SwitchToTabSafelyAsync(targetTabToActivate);
        }
    }

    // 关闭标签页
    private async Task ExecuteCloseTabAsync(DiagramTabItem tab)
    {
        if (tab == null) return;

        // ★ 关闭的是当前正在编辑的页时，先把画布最新图元刷回该 Tab 的 JsonContent：
        //   画布改动只有在「切 Tab / 手动保存 / flush」时才写回 tab.JsonContent；直接移除后，
        //   紧接着的 ClearCanvasAsync（全关）或 SwitchToTabSafelyAsync（切下一张）都会覆盖画布，
        //   这批尚未导出的改动会被整批丢掉。
        //   典型复现：「项目只有一张图纸 → 画完图关闭 Tab → 再打开，图形全没了」。
        if (ReferenceEquals(_currentTab, tab))
        {
            await FlushActiveCanvasToTabAsync();
        }

        int index = OpenTabs.IndexOf(tab);
        OpenTabs.Remove(tab);

        if (OpenTabs.Count == 0)
        {
            // ★ 关闭全部图纸 Tab 后，不再自动创建 Tab（旧逻辑 ExecuteNewTab() 会凭空多一张图纸）。
            //   只需清空画布并置空当前 Tab，让界面回到「无图纸」状态。
            _currentTab = null;
            RaisePropertyChanged(nameof(CurrentTab));
            await ClearCanvasAsync();
        }
        else if (_currentTab == tab)
        {
            var nextTab = OpenTabs[Math.Max(0, index - 1)];
            await SwitchToTabSafelyAsync(nextTab);
        }

        // ★ 关 Tab 即落盘：把（已 flush 的）工作区写回磁盘。
        //   全关场景下 _currentTab 已被置空，关窗口时的 SaveWorkspaceWithCanvasFlushAsync 再也刷不到
        //   这张画布 —— 只有在这里落盘，才能保证「关闭 Tab 后直接退出应用」图元不丢。
        //   页仍保留在 ActiveProject.Pages 里（关 Tab ≠ 删页），重开时按同一 Tab 实例还原。
        SaveCurrentWorkspaceToDisk();
    }

    /// <summary>取位于指定标签左侧的全部标签（不含自身）。</summary>
    private List<DiagramTabItem> GetTabsLeftOf(DiagramTabItem? tab)
    {
        if (tab == null) return new List<DiagramTabItem>();
        int idx = OpenTabs.IndexOf(tab);
        if (idx <= 0) return new List<DiagramTabItem>();
        return OpenTabs.Take(idx).ToList();
    }

    /// <summary>取位于指定标签右侧的全部标签（不含自身）。</summary>
    private List<DiagramTabItem> GetTabsRightOf(DiagramTabItem? tab)
    {
        if (tab == null) return new List<DiagramTabItem>();
        int idx = OpenTabs.IndexOf(tab);
        if (idx < 0 || idx >= OpenTabs.Count - 1) return new List<DiagramTabItem>();
        return OpenTabs.Skip(idx + 1).ToList();
    }

    /// <summary>
    /// ★ 标签右键菜单：批量关闭一组标签（关闭所有 / 关闭左侧 / 关闭右侧共用）。
    ///   关闭 ≠ 删页：被关闭的页仍保留在 ActiveProject.Pages，可从左侧工程树重新打开。
    ///   关闭正在编辑的页时，先把画布最新图元 flush 回该 Tab，防止未导出的改动被覆盖丢失。
    /// </summary>
    private async Task ExecuteCloseTabsAsync(IReadOnlyList<DiagramTabItem> tabsToClose)
    {
        var list = tabsToClose.Where(t => OpenTabs.Contains(t)).Distinct().ToList();
        if (list.Count == 0) return;

        // 1. 若当前正在编辑的页也在关闭之列，先把它画布上的最新改动刷回内存
        bool currentRemoved = _currentTab != null && list.Contains(_currentTab);
        if (currentRemoved)
        {
            await FlushActiveCanvasToTabAsync();
        }

        // 2. 逐个移出 Tab 栏（保留在项目页集合中，可重新打开）
        foreach (var t in list)
        {
            t.IsSelected = false;
            OpenTabs.Remove(t);
        }

        // 3. 关闭后收尾：全关 → 清空画布；关掉了当前页 → 切到剩下的第一张
        if (OpenTabs.Count == 0)
        {
            _currentTab = null;
            RaisePropertyChanged(nameof(CurrentTab));
            await ClearCanvasAsync();
        }
        else if (currentRemoved)
        {
            await SwitchToTabSafelyAsync(OpenTabs[0]);
        }

        // 4. 落盘（与单个关闭一致：关 Tab 即持久化工作区）
        SaveCurrentWorkspaceToDisk();
        StatusText = $"已关闭 {list.Count} 张图纸标签（仍可从左侧工程树重新打开）";
    }

    // 保存
    /// <summary>
    /// ★ 2026-10-27 修复「Ctrl+S 无法保存」：
    ///   旧实现无论图纸归属都走"单张图纸另存为 .json"（还会弹 SaveFileDialog）。
    ///   图纸已归属工程时，正确路径是把画布回写 Pages 再落盘 .elecproj ——
    ///   否则弹窗取消=什么都没发生（用户看到"保存不了"），写出去也是游离的 .json。
    ///   这里按归属分派；ExecuteSaveTabFileAsync 保留给"无工程的独立图纸"。
    /// </summary>
    private async Task ExecuteSaveAsync()
    {
        if (CurrentTab == null || !OpenTabs.Contains(CurrentTab) || !IsCanvasReady)
        {
            StatusText = "当前无有效图纸可供保存";
            return;
        }

        // 归属工程 ⇒ 工程落盘（回写 Pages → 同步映射 → 写 .elecproj）
        if (ActiveProject != null && ActiveProject.Pages.Contains(CurrentTab))
        {
            try
            {
                await SaveWorkspaceWithCanvasFlushAsync();
                CurrentTab.IsDirty = false;
                StatusText = $"已保存工程「{ActiveProject.ProjectName}」({ActiveProject.Pages.Count} 页)";
                LogService.Instance.AddLog("ElectricalDesignView", StatusText, "success");
                DiagLog($"[Save] 工程落盘 OK project={ActiveProject.ProjectName} pages={ActiveProject.Pages.Count}");
            }
            catch (Exception ex)
            {
                StatusText = $"保存工程失败：{ex.Message}";
                LogService.Instance.AddLog("ElectricalDesignView", StatusText, "error");
                DiagLog($"[Save] 工程落盘失败 {ex.GetType().Name}: {ex.Message}");
            }
            return;
        }

        await ExecuteSaveTabFileAsync();
    }

    /// <summary>独立图纸（不归属任何工程）另存为 .elec.json。</summary>
    private async Task ExecuteSaveTabFileAsync()
    {
        if (CurrentTab == null || !OpenTabs.Contains(CurrentTab) || !IsCanvasReady)
        {
            StatusText = "当前无有效图纸可供保存";
            return;
        }

        // 1. 获取当前画布最新内容（★ 非对象/裸数组等坏数据不写入，防脏存）
        var currentGraphJson = await RequestExportJsonAsync();
        if (!IsValidDiagramExport(currentGraphJson))
        {
            StatusText = "导出内容无效（空画布或格式异常），已取消保存以保护原数据";
            LogService.Instance.AddLog("ElectricalDesignView", StatusText, "warning");
            return;
        }
        CurrentTab.JsonContent = currentGraphJson;

        // 2. 如果未指定物理路径（新图纸）：参考 MindModule/MindFlow 的保存逻辑，
        //    直接落到工作区「电气设计」目录（FolderCategory.ElectricalDesign = 26）：
        //    Workspaces/<工作空间>/<产品>/<版本>/ElectricalDesign/{tabId}.elec.json
        //    文件名用 Tab 的稳定 Id —— 同一张图纸永远存同一个文件；标题存 metadata.title。
        if (string.IsNullOrEmpty(CurrentTab.FilePath))
        {
            string? folder = null;
            try
            {
                folder = _storage.GetFolder(
                    _studio.CurrentProductModel?.ProductName,
                    _studio.CurrentVersionModel?.VersionNumber,
                    Core.Enums.FolderCategory.ElectricalDesign);
                Directory.CreateDirectory(folder);      // 兜底：目录可能被手工删掉
            }
            catch (Exception ex)
            {
                // 未选中工作区/产品时 GetFolder 会抛 —— 回退到「另存为」，不阻断保存
                LogService.Instance.AddLog("ElectricalDesignView",
                    $"定位工作区电气设计目录失败（未选工作区？），回退另存为: {ex.Message}", "warning");
            }

            if (folder != null)
            {
                CurrentTab.FilePath = Path.Combine(folder, $"{CurrentTab.Id}.elec.json");
            }
            else
            {
                var dialog = new SaveFileDialog
                {
                    Filter = "电气工程文件 (*.json)|*.json",
                    FileName = $"{CurrentTab.Title}_{DateTime.Now:yyyyMMdd_HHmmss}.json"
                };
                if (dialog.ShowDialog() != true) return;
                CurrentTab.FilePath = dialog.FileName;
                CurrentTab.Title = Path.GetFileNameWithoutExtension(dialog.FileName);
            }
        }

        // 3. 组装独立的工程文件数据结构
        CurrentTab.Metadata.Title = CurrentTab.Title;
        CurrentTab.Metadata.UpdateTime = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss");

        using var graphDoc = JsonDocument.Parse(currentGraphJson);
        var projectDoc = new ElectricalDiagramDocument
        {
            Version = "1.0.0",
            Standard = "GB/T_4728",
            Metadata = CurrentTab.Metadata,
            GraphData = graphDoc.RootElement.Clone()
        };



        var fullJson = JsonSerializer.Serialize(projectDoc, _jsonoptions);

        // 写入对应的文件（每个 Tab 各写各的 FilePath）
        await File.WriteAllTextAsync(CurrentTab.FilePath, fullJson, Encoding.UTF8);

        CurrentTab.IsDirty = false;
        StatusText = $"已保存当前图纸: {CurrentTab.FilePath}";
        LogService.Instance.AddLog("ElectricalDesignView", StatusText, "success");
    }

    // 在切换、新建、保存或生成2D布局前，将当前画布上的最新图元完整回写暂存到 CurrentTab 内存中
    private async Task SaveActiveTabStateAsync()
    {
        if (_currentTab != null && IsCanvasReady)
        {
            try
            {
                // 从前端导出当前画布上最新的完整 JSON 拓扑数据
                var latestJson = await RequestExportJsonAsync();

                // 只有当导出的不是空对象/坏数据时才暂存，防止误把画布刷白
                if (IsValidDiagramExport(latestJson))
                {
                    _currentTab.JsonContent = latestJson;
                    _currentTab.Metadata.UpdateTime = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss");
                    _currentTab.IsDirty = true;
                }
            }
            catch (Exception ex)
            {
                LogService.Instance.AddLog("ElectricalDesignView", $"暂存当前图纸状态失败: {ex.Message}", "warning");
            }
        }
    }

    #endregion

    // ════════════════════════════════════════════════════════════════════
    // ★★ 2026-10-28 开关运行态持久化（用户：qf0 分闸后切页再切回自动合闸 + 需要持久化文件）
    //   文件：`<bin>/TestStudio/ElectricalProjects/<工程名>/runtime-state.json`
    //   内容：{ switches: { qf0: {closed:false} }, pressed: {...}, frTripped: {...} }
    //   只存"偏离默认"的项（默认=合闸/松开），文件小、diff 可读。
    //   采集/恢复的真源在前端 __collectRuntimeState / __applyRuntimeState（7.bridge.js）。
    // ════════════════════════════════════════════════════════════════════

    /// <summary>运行态文件路径（按工程分目录，与工程数据同级，备份/迁移一起带走）。</summary>
    private string GetRuntimeStatePath()
    {
        var projectName = (ActiveProject?.ProjectName ?? "").Trim();
        if (projectName.Length == 0) projectName = "_default";
        var dir = Path.Combine(Core.Services.DataRoot.Resolve(),
            "ElectricalProjects", projectName);
        return Path.Combine(dir, "runtime-state.json");
    }

    /// <summary>把持久化的开关运行态下发到画布（**必须在 window.loadDiagram 之前**调用）。</summary>
    private async Task PushRuntimeStateToCanvasAsync()
    {
        if (!IsCanvasReady) return;
        try
        {
            var path = GetRuntimeStatePath();
            // 文件不存在/损坏 → 下发 null，前端会走"一律复位合闸"兜底
            var json = "null";
            if (File.Exists(path))
            {
                var raw = await File.ReadAllTextAsync(path);
                if (!string.IsNullOrWhiteSpace(raw))
                {
                    try { using var _ = JsonDocument.Parse(raw); json = raw.Trim(); }
                    catch { /* 坏数据：留 null */ }
                }
            }
            await RunScriptAsync($"window.__RUNTIME_STATE = {json};");
            DiagLog($"[RuntimeState] 下发 {Path.GetFileName(GetRuntimeStatePath())} len={json.Length}");
        }
        catch (Exception ex)
        {
            DiagLog($"[RuntimeState] 下发失败: {ex.Message}");
        }
    }

    /// <summary>从画布采集当前开关运行态 → 写入持久化文件（切页前 / 保存后调用）。</summary>
    private async Task PullRuntimeStateFromCanvasAsync()
    {
        if (!IsCanvasReady) return;
        try
        {
            var raw = await RunScriptAsync(
                "JSON.stringify((typeof window.__collectRuntimeState === 'function') ? window.__collectRuntimeState() : null)");
            if (string.IsNullOrWhiteSpace(raw) || raw == "null" || raw == "\"null\"" || raw == "{}")
                return;

            // ExecuteScriptAsync 返回的是 JS 字面量（JSON 字符串还会再包一层引号）
            string text = raw;
            if (text.StartsWith('"'))
            {
                try { text = JsonSerializer.Deserialize<string>(raw) ?? ""; }
                catch { /* 保持原样 */ }
            }
            if (string.IsNullOrWhiteSpace(text) || text == "null") return;

            // ★★ 2026-10-28 用户报障「qf0 分闸后切页再切回来变成合闸」的真因：
            //   采集只覆盖**当前页**的开关，却把整个 runtime-state.json 整文件覆盖掉
            //   ⇒ 离开第 7 页时写 {qf0:分闸}，到第 8 页采集到"没有分闸"就写空文件，
            //   回来后 qf0 的纪录已经没了 ⇒ __applyRuntimeState 按默认合闸恢复。
            //   正解：**按页合并** —— 本页的开关 id 用新值覆盖/删除，其它页的条目原样保留。
            text = MergeRuntimeStateByPage(text, out var switchCount);

            // 只在内容真有变化时才写（避免切页频繁写盘）
            var path = GetRuntimeStatePath();
            if (File.Exists(path))
            {
                try
                {
                    var old = await File.ReadAllTextAsync(path);
                    if (string.Equals(NormalizeJsonText(old), NormalizeJsonText(text), StringComparison.Ordinal))
                        return;
                }
                catch { }
            }

            var dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            await File.WriteAllTextAsync(path, text, System.Text.Encoding.UTF8);
            DiagLog($"[RuntimeState] 已写入 {Path.GetFileName(path)} len={text.Length}");
        }
        catch (Exception ex)
        {
            DiagLog($"[RuntimeState] 采集写入失败: {ex.Message}");
        }
    }

    /// <summary>
    /// ★★ 2026-10-28：把"当前页采集到的开关运行态"合并进既有 runtime-state.json。
    ///   ★ 2026-11-13：合并算法已上移到 <see cref="ElectricalRuntimeStateStore"/>（纯逻辑，可单测），
    ///     本方法只负责读盘 + 落盘的重试/判重。
    /// </summary>
    private string MergeRuntimeStateByPage(string collectedJson, out int switchCount)
    {
        var existing = "";
        try
        {
            var path = GetRuntimeStatePath();
            if (File.Exists(path)) existing = File.ReadAllText(path);
        }
        catch { /* 读不到就当空状态，与旧实现一致 */ }

        return ElectricalRuntimeStateStore.Merge(collectedJson, existing, out switchCount);
    }

    /// <summary>比较用的 JSON 归一化（去空白，避免格式差异误判变化）。</summary>
    private static string NormalizeJsonText(string? s)
    {
        if (string.IsNullOrWhiteSpace(s)) return "";
        var t = s!.Trim();
        if (t.Length == 0) return "";
        try
        {
            using var doc = JsonDocument.Parse(t);
            using var ms = new MemoryStream();
            using (var w = new Utf8JsonWriter(ms)) { doc.WriteTo(w); }
            return Convert.ToBase64String(ms.ToArray());
        }
        catch { return t; }
    }

    #region 封面图框

    // 1. 声明命令
    public DelegateCommand InsertCoverSheetCommand { get; }
    public DelegateCommand InsertDirectorySheetCommand { get; }
    public DelegateCommand InsertA3BorderCommand { get; }

    /// <summary>
    /// 一键插入/生成【项目封面】(完全闭环防冲刷版)
    /// </summary>
    private async Task ExecuteInsertCoverSheetAsync()
    {
        if (!IsCanvasReady) return;

        // 1. 查找是否已经打开过封面页
        var coverTab = OpenTabs.FirstOrDefault(t => t.Title == "项目封面");
        if (coverTab == null)
        {
            coverTab = new DiagramTabItem
            {
                Title = "项目封面",
                Metadata = new DiagramMetadata
                {
                    Title = "工程封面扉页",
                    Author = Environment.UserName,
                    Description = "项目主封面与工程概况"
                }
            };
            // 插入到最前作为第 1 页（★ 同步挂进 ActiveProject.Pages，防孤儿图纸）
            RegisterTabToActiveProject(coverTab, insertIndex: 0);
        }

        // 2. 安全切换至该 Tab
        await SwitchToTabSafelyAsync(coverTab);

        // 3. 如果当前 Tab 的内容为空，则调用前端函数生成封面
        if (string.IsNullOrWhiteSpace(coverTab.JsonContent) || coverTab.JsonContent == "{\"cells\":[]}")
        {
            await RunScriptAsync("window.createProjectCoverSheet();");
            // ★ 核心保障：生成完毕后，立即暂存当前画布内容进 coverTab.JsonContent！
            await SaveActiveTabStateAsync();
        }

        StatusText = "已生成项目封面扉页！双击文字即可就地修改项目名与图名！";
        LogService.Instance.AddLog("ElectricalDesignView", StatusText, "success");

    }

    /// <summary>
    /// 一键插入/生成【图纸目录】(完全闭环防冲刷版)
    /// </summary>
    private async Task ExecuteInsertDirectorySheetAsync()
    {
        if (!IsCanvasReady) return;

        // 1. 查找是否已经打开过目录页
        var dirTab = OpenTabs.FirstOrDefault(t => t.Title == "图纸目录");
        if (dirTab == null)
        {
            dirTab = new DiagramTabItem
            {
                Title = "图纸目录",
                Metadata = new DiagramMetadata
                {
                    Title = "图纸目录与工程清单",
                    Author = Environment.UserName
                }
            };
            // 如果有封面插在封面后面，没有则插在第 1 个（★ 同步挂进 ActiveProject.Pages，防孤儿图纸）
            int insertIdx = OpenTabs.Any(t => t.Title == "项目封面") ? 1 : 0;
            RegisterTabToActiveProject(dirTab, insertIndex: insertIdx);
        }

        // 2. 安全切换至该 Tab
        await SwitchToTabSafelyAsync(dirTab);

        // 3. 如果当前 Tab 内容为空，则调用前端函数生成目录
        if (string.IsNullOrWhiteSpace(dirTab.JsonContent) || dirTab.JsonContent == "{\"cells\":[]}")
        {
            await RunScriptAsync("window.createProjectDirectorySheet();");
            // ★ 核心保障：生成完毕后，立即暂存当前画布内容进 dirTab.JsonContent！
            await SaveActiveTabStateAsync();
        }

        StatusText = "已生成图纸目录详细页！表格各行图名、版次、备注均支持直接双击修改！";
        LogService.Instance.AddLog("ElectricalDesignView", StatusText, "success");

    }
    // 用当前 Tab 的元数据插入标准 A3 图框（标题栏自动填充项目名 / 图名 / 设计者等）
    private async Task InsertA3BorderFromCurrentTabAsync()
    {
        if (!IsCanvasReady) return;
        var meta = CurrentTab?.Metadata ?? new DiagramMetadata();
        var metaJson = JsonSerializer.Serialize(meta);
        var escaped = JsonSerializer.Serialize(metaJson);
        await RunScriptAsync($"window.insertStandardA3Border(JSON.parse({escaped}));");
    }

    // 插入图框
    private async Task ExecuteInsertA3BorderAsync()
    {
        if (!IsCanvasReady) return;

        await InsertA3BorderFromCurrentTabAsync();
        StatusText = "已生成并挂载标准 A3 横向工程图框与标题栏！";
        LogService.Instance.AddLog("ElectricalDesignView", StatusText, "success");

    }


    private bool _isFrameSelected;
    public bool IsFrameSelected
    {
        get => _isFrameSelected;
        set => SetProperty(ref _isFrameSelected, value);
    }

    // 标题栏属性字段
    private string _tbCompany = "自动化工程设计";
    public string TbCompany { get => _tbCompany; set => SetProperty(ref _tbCompany, value); }

    private string _tbMainTitle = "三相异步电动机控制原理图";
    public string TbMainTitle { get => _tbMainTitle; set => SetProperty(ref _tbMainTitle, value); }

    private string _tbSubTitle = "机柜原理图";
    public string TbSubTitle { get => _tbSubTitle; set => SetProperty(ref _tbSubTitle, value); }

    private string _tbDesign = "工程师";
    public string TbDesign { get => _tbDesign; set => SetProperty(ref _tbDesign, value); }

    private string _tbCheck = "技术员";
    public string TbCheck { get => _tbCheck; set => SetProperty(ref _tbCheck, value); }

    private string _tbAudit = "主管";
    public string TbAudit { get => _tbAudit; set => SetProperty(ref _tbAudit, value); }

    private string _tbDocNo = "FD-YQXT-08";
    public string TbDocNo { get => _tbDocNo; set => SetProperty(ref _tbDocNo, value); }

    private string _tbProjNo = "PRJ-2026";
    public string TbProjNo { get => _tbProjNo; set => SetProperty(ref _tbProjNo, value); }

    private string _tbDate = DateTime.Now.ToString("yyyy-MM-dd");
    public string TbDate { get => _tbDate; set => SetProperty(ref _tbDate, value); }

    // 保存图框标题栏命令
    public DelegateCommand SaveTitleBlockCommand { get; }

    #endregion

    #region 线号


    // 全局配置方案管理器
    public ConnectionNumberingConfigManager ConnConfigManager { get; } = new();

    public DelegateCommand OpenDesignateConnectionsCommand { get; }

    // 1. 声明命令
    public DelegateCommand OpenPlaceConnectionPointDialogCommand { get; }



    /// <summary>
    /// 打开【放置连接定义点】对话框 (完全复刻截图)
    /// ★ Prism 非模态 Show——原 dlg.ShowDialog() 模态循环会阻断 WebView2 通信触发看门狗杀进程。
    /// </summary>
    private Task ExecuteOpenPlaceConnectionPointDialogAsync()
    {
        if (!IsCanvasReady) return Task.CompletedTask;

        var parameters = new DialogParameters
        {
            { "Manager", ConnConfigManager },
            { "DefaultSchemeName", "默认" }
        };

        _dialogService.Show("PlaceConnectionPointDialog", parameters, r =>
        {
            if (r.Result != ButtonResult.OK) return;
            var scheme = r.Parameters.GetValue<ConnectionNumberingScheme>("Scheme");
            _ = ApplyPlaceConnectionPointsAsync(scheme);
        });
        return Task.CompletedTask;
    }

    /// <summary>确定方案后：触发前端在全图所有导线上自动放置连接定义点。</summary>
    private async Task ApplyPlaceConnectionPointsAsync(ConnectionNumberingScheme scheme)
    {
        if (!IsCanvasReady) return;

        StatusText = $"正在按方案 [{scheme.Name}] 自动放置连接定义点...";

        // 触发前端在全图所有导线上自动放置连接定义点！
        var result = await RunScriptAsync("window.autoPlaceConnectionDefinitionPoints();");

        // 自动存盘防止丢失
        await SaveActiveTabStateAsync();

        StatusText = $"连接定义点放置完成！已自动在导线上生成 {result} 个红色斜线定义点！";
        LogService.Instance.AddLog("ElectricalDesignView", StatusText, "success");
    }

    /// <summary>
    /// 打开 EPLAN 连接说明主弹窗 (图1)
    /// </summary>
    private void ExecuteOpenDesignateConnectionsAsync()
    {
        if (!IsCanvasReady) return;

        // ★ 非模态 Prism Show（禁 ShowDialog：模态嵌套消息循环会阻断 WebView2 通信，
        //   1~2 分钟后 EmbeddedBrowserWebView.dll 看门狗杀进程）
        var designateParams = new DialogParameters { { "Manager", ConnConfigManager } };
        _dialogService.Show("DesignateConnectionsDialog", designateParams, r =>
        {
            if (r.Result != ButtonResult.OK) return;
            if (r.Parameters.GetValue<ConnectionNumberingScheme?>("Scheme") is not { } scheme) return;
            _ = ApplyDesignatedConnectionsAsync(scheme);
        });
    }

    /// <summary>连接说明弹窗确定后的下发动作（把方案规则同步给连线引擎并全图重排）。</summary>
    private async Task ApplyDesignatedConnectionsAsync(ConnectionNumberingScheme scheme)
    {
        if (!IsCanvasReady) return;

        var rule = scheme.Rules.FirstOrDefault() ?? new ConnectionGroupRuleRow();

        // 将选中的方案（默认 / 基于电位 / 基于连接 / 基于信号）以及起始号和步长，同步给连线引擎
        var wireRuleConfig = new
        {
            prefix = scheme.Name == "基于电位" ? "" : "W",
            startNumber = rule.StartValue,
            step = rule.Step,
            digits = 3
        };

        var json = JsonSerializer.Serialize(wireRuleConfig);
        var escaped = JsonSerializer.Serialize(json);

        // 下发并执行全图重排编号！
        await RunScriptAsync($"window.setWireNumberRule(JSON.parse({escaped}));");
        await RunScriptAsync("window.renumberAllWires();");

        StatusText = $"已应用 [{scheme.Name}] 方案，成功为全图导线重新生成编号！";
        LogService.Instance.AddLog("ElectricalDesignView", StatusText, "success");
    }

    // 1. 属性与命令声明
    public WireRuleConfig WireRule { get; set; } = new();

    public DelegateCommand ApplyWireRuleCommand { get; }
    public DelegateCommand RenumberAllWiresCommand { get; }

    // 线号规则"改完即生效"的去抖计时器（前缀是文本框，逐字符输入不能每敲一键发一次脚本）
    private System.Windows.Threading.DispatcherTimer? _wireRulePushTimer;

    /// <summary>
    /// 订阅线号规则各字段的变化：任意一项改动 → 去抖 200ms 后自动把规则下发到画布。
    /// 这样"前缀 / 起始 / 步长 / 位数"改完立即生效，不需要再点「应用配置」。
    /// 注意：这里只下发**规则**（决定后续新建导线 / 重排线号的编号方式），
    ///       不会去改动图纸上已有导线的线号 —— 全图重排仍然由「重排线号」按钮负责。
    /// </summary>
    private void InitializeWireRuleLiveUpdate()
    {
        WireRule.PropertyChanged += (_, _) =>
        {
            if (!IsCanvasReady) return;

            if (_wireRulePushTimer == null)
            {
                _wireRulePushTimer = new System.Windows.Threading.DispatcherTimer
                {
                    Interval = TimeSpan.FromMilliseconds(200)
                };
                _wireRulePushTimer.Tick += async (_, _) =>
                {
                    _wireRulePushTimer?.Stop();
                    try
                    {
                        await ExecuteApplyWireRuleAsync(silent: true);
                    }
                    catch (Exception ex)
                    {
                        LogService.Instance.AddLog("ElectricalDesignView", $"线号规则自动下发失败: {ex.Message}", "warn");
                    }
                };
            }

            _wireRulePushTimer.Stop();
            _wireRulePushTimer.Start();
        };
    }

    // 处理导线选中
    private void HandleEdgeSelected(JsonElement root)
    {
        var id = root.GetProperty("id").GetString() ?? "";
        var wireNum = root.TryGetProperty("wireNumber", out var wnEl) ? wnEl.GetString() ?? "" : "";

        SelectedComponent = new SelectedComponentInfo
        {
            Id = id,
            IsEdgeSelected = true,
            IsNodeSelected = false,
            WireNumber = wireNum,
            WireLabelMode = root.TryGetProperty("labelMode", out var lm) ? lm.GetString() ?? "center" : "center",
            WireLabelPosRatio = root.TryGetProperty("labelPosRatio", out var lp) ? lp.GetDouble() : 0.5
        };
    }

    /// <summary>
    /// 将 C# 界面配置的线号规则应用下发给前端画布
    /// </summary>
    /// <param name="silent">true = 由字段变化自动触发（不写日志，避免逐字符刷屏），状态栏仍会提示</param>
    public async Task ExecuteApplyWireRuleAsync(bool silent = false)
    {
        if (!IsCanvasReady) return;

        // 1. 手动序列化为标准 CamelCase (小写驼峰) JSON
        var options = new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
        var json = JsonSerializer.Serialize(WireRule, options);

        // 2. 将 JSON 字符串作为安全的字面量传给前端方法
        var escapedParam = JsonSerializer.Serialize(json); // 转义为 JS 安全字符串

        await RunScriptAsync($"window.setWireNumberRule(JSON.parse({escapedParam}));");

        StatusText = $"线号规则已生效：{WireRule.Prefix}{WireRule.StartNumber} (步长: {WireRule.Step})";
        if (!silent) LogService.Instance.AddLog("ElectricalDesignView", StatusText, "success");
    }

    /// <summary>
    /// 全图导线一键按空间几何顺序重新编号
    /// </summary>
    private async Task ExecuteRenumberAllWiresAsync()
    {
        if (!IsCanvasReady) return;

        // 先下发最新规则
        await ExecuteApplyWireRuleAsync();

        // 触发前端全量重命名
        var result = await RunScriptAsync("window.renumberAllWires();");
        StatusText = $"全图导线重排完毕，已重新刷新 {result} 根导线的编号！";
        LogService.Instance.AddLog("ElectricalDesignView", StatusText, "success");
    }
    #endregion

    #region 缩放

    // 1. 常用比例下拉数据源
    // ★ 必须是 ObservableCollection 而不是 List：
    //   "适应窗口"得到的 47% / 83% 这类非档位倍率也要能显示出来，
    //   否则 SelectedItem 在 ItemsSource 里解析不到 → 下拉框显示空白，
    //   用户看到的就是"启动时缩放倍率不正确 / 工具栏和画布对不上"。
    public ObservableCollection<string> ZoomLevelOptions { get; } = new()
{
    "适应窗口",
    "50%",
    "75%",
    "100%",
    "125%",
    "150%",
    "200%",
    "300%"
};

    /// <summary>
    /// 把"适应窗口"算出来的非档位倍率插进下拉列表（按数值升序，排在预置档位之后），
    /// 这样它才能被 SelectedItem 正确选中并显示。
    /// </summary>
    private void InsertZoomOption(string percentText)
    {
        var num = double.TryParse(percentText.Replace("%", ""), NumberStyles.Any, CultureInfo.InvariantCulture, out var v)
            ? v : 0;

        var idx = ZoomLevelOptions.Count;
        for (var i = 0; i < ZoomLevelOptions.Count; i++)
        {
            var t = ZoomLevelOptions[i];
            if (t == "适应窗口") continue;
            if (double.TryParse(t.Replace("%", ""), NumberStyles.Any, CultureInfo.InvariantCulture, out var tv) && tv > num)
            {
                idx = i;
                break;
            }
        }
        ZoomLevelOptions.Insert(idx, percentText);
    }

    // 选中的下拉项
    // ★ 必须可空：画布 zoomToFit 后真实倍率往往是 84%/117% 这类"非预置档位"值，
    //   此时把 "84%" 塞进 SelectedItem 是无法解析的（下拉框会变空白），只能置 null
    //   表示"自定义倍率"，真实数值由旁边的 CurrentZoomPercent 文本显示。
    private string? _selectedZoomOption = "100%";
    public string? SelectedZoomOption
    {
        get => _selectedZoomOption;
        set
        {
            // 防止"画布上报缩放 → 写属性 → 再回灌一次缩放命令"的回环
            if (_syncingZoomFromWeb) { SetProperty(ref _selectedZoomOption, value); return; }

            if (SetProperty(ref _selectedZoomOption, value))
            {
                _ = HandleZoomOptionChangedAsync(value);
            }
        }
    }

    // 画布 → 宿主 缩放同步中（期间不再回灌缩放命令）
    private bool _syncingZoomFromWeb;

    // 宿主 → 画布 网格步长下发中（期间收到回执不再二次下发）
    private bool _suppressGridPush;

    /// <summary>
    /// 当用户从下拉列表中选了某项时触发
    /// </summary>
    private async Task HandleZoomOptionChangedAsync(string? option)
    {
        if (string.IsNullOrWhiteSpace(option)) return;

        if (option == "适应窗口")
        {
            await ExecuteZoomToFitAsync();
        }
        else
        {
            // 提取纯数字，如 "150%" -> "150"
            var numStr = option.Replace("%", "").Trim();
            await ExecuteSetZoomAsync(numStr);
        }
    }

    // 1. 属性与命令声明
    private int _currentZoomPercent = 100;
    public int CurrentZoomPercent
    {
        get => _currentZoomPercent;
        set => SetProperty(ref _currentZoomPercent, value);
    }

    public DelegateCommand<string> SetZoomCommand { get; }
    public DelegateCommand ZoomToFitCommand { get; }
    public DelegateCommand<string> StepZoomCommand { get; }

    /// <summary>
    /// 按绝对比例缩放 (如 "100", "200", "50", "150")
    /// </summary>
    private async Task ExecuteSetZoomAsync(string? percentStr)
    {
        if (!IsCanvasReady || string.IsNullOrWhiteSpace(percentStr)) return;

        if (double.TryParse(percentStr, NumberStyles.Any, CultureInfo.InvariantCulture, out var percent))
        {
            var ratio = percent / 100.0;
            // 传递安全的无格式浮点数字符串 (例如 1.0, 2.0)
            var ratioStr = ratio.ToString("0.00", CultureInfo.InvariantCulture);

            await RunScriptAsync($"window.setGraphZoom({ratioStr});");
            StatusText = $"画布视图比例已调整为: {percent}%";
        }
    }

    /// <summary>
    /// 相对放大/缩小 (如 "0.15", "-0.15")
    /// </summary>
    private async Task ExecuteStepZoomAsync(string? deltaStr)
    {
        if (!IsCanvasReady || string.IsNullOrWhiteSpace(deltaStr)) return;

        // 格式化 delta
        if (double.TryParse(deltaStr, NumberStyles.Any, CultureInfo.InvariantCulture, out var delta))
        {
            var dStr = delta.ToString("0.00", CultureInfo.InvariantCulture);
            await RunScriptAsync($"window.stepGraphZoom({dStr});");
        }
    }


    /// <summary>
    /// 自适应窗口最佳显示 (Zoom to Fit)
    /// </summary>
    private async Task ExecuteZoomToFitAsync()
    {
        if (!IsCanvasReady) return;
        await RunScriptAsync("window.zoomToFitGraph();");
        StatusText = "已自适应窗口大小";
    }

    #endregion

    #region 网格

    // 1. 声明命令
    public DelegateCommand<string> SwitchThemeCommand { get; }
    public DelegateCommand ToggleGridCommand { get; }
    public DelegateCommand TogglePortsCommand { get; }
    /// <summary>端口线颜色（红/蓝/绿/橙/紫/黄，参数传 null 或空 = 恢复符号默认色）。</summary>
    public DelegateCommand<string> SetPortLineColorCommand { get; }
    public DelegateCommand<string> SwitchGridTypeCommand { get; }


    /// <summary>
    /// 切换画布背景风格 ("dark", "light", "pureBlack")
    /// </summary>
    private async Task ExecuteSwitchThemeAsync(string? theme)
    {
        if (!IsCanvasReady || string.IsNullOrWhiteSpace(theme)) return;

        var themeStr = JsonSerializer.Serialize(theme);
        await RunScriptAsync($"window.setCanvasTheme({themeStr});");

        var themeName = theme switch
        {
            "light" => "EPLAN 经典纸张浅色",
            "pureBlack" => "AutoCAD 纯黑",
            _ => "工业暗黑"
        };

        StatusText = $"当前画布主题：{themeName}";
        LogService.Instance.AddLog("ElectricalDesignView", StatusText, "notice");
    }

    /// <summary>
    /// 显示 / 隐藏参考网格
    /// </summary>
    private async Task ExecuteToggleGridAsync()
    {
        if (!IsCanvasReady) return;

        // 执行前端网格切换方法
        var result = await RunScriptAsync("window.toggleCanvasGrid();");

        // 如果返回 "true" 表示当前显示，"false" 表示隐藏
        bool isVisible = bool.TryParse(result, out var v) && v;
        StatusText = isVisible ? "已开启 10px/50px 参考网格" : "已隐藏参考网格 (纯净模式)";
        LogService.Instance.AddLog("ElectricalDesignView", StatusText, "notice");
    }


    /// <summary>
    /// 显示 / 隐藏元件端口（连接点圆 + 端子号）。
    /// ★ 纯视觉开关：前端只切一个 CSS 类，端口对象与端口坐标原封不动，
    ///   已有导线绝不会断开；隐藏期间端口仍保留命中面积，仍可继续拉线。
    /// </summary>
    private async Task ExecuteTogglePortsAsync()
    {
        if (!IsCanvasReady) return;

        var result = await RunScriptAsync("window.togglePortsVisibility();");

        bool isVisible = bool.TryParse(result, out var v) && v;
        StatusText = isVisible
            ? "已显示元件端口（连接点 + 端子号）"
            : "已隐藏元件端口（纯净出图模式，导线连接保持不变）";
        LogService.Instance.AddLog("ElectricalDesignView", StatusText, "notice");
    }

    /// <summary>
    /// 把【选中元件】的端口线改成指定颜色（红/蓝/绿/橙/紫/黄）；
    /// color 传 null 或空串 = 恢复符号自带的默认色。
    /// 颜色写进元件数据 portLineColor，随图纸一起保存。
    /// </summary>
    private async Task ExecuteSetPortLineColorAsync(string? color)
    {
        if (!IsCanvasReady) return;

        var arg = string.IsNullOrWhiteSpace(color) ? "null" : JsonSerializer.Serialize(color);
        var raw = await RunScriptAsync($"window.setPortLineColorToSelection({arg});");

        StatusText = ReadJsMessage(raw) ?? "端口线颜色已更新";
        LogService.Instance.AddLog("ElectricalDesignView", StatusText, "notice");
    }

    /// <summary>
    /// 读取前端返回对象里的 message 字段（拿不到就返回 null，调用方自己兜底文案）。
    /// </summary>
    private static string? ReadJsMessage(string? scriptResult)
    {
        if (string.IsNullOrWhiteSpace(scriptResult) || scriptResult == "null") return null;
        try
        {
            if (scriptResult.Length >= 2 && scriptResult[0] == '"')
            {
                // ExecuteScriptAsync 对"字符串结果"会再包一层 JSON 转义
                return JsonSerializer.Deserialize<string>(scriptResult);
            }

            using var doc = JsonDocument.Parse(scriptResult);
            if (doc.RootElement.ValueKind == JsonValueKind.Object &&
                doc.RootElement.TryGetProperty("message", out var msg) &&
                msg.ValueKind == JsonValueKind.String)
            {
                return msg.GetString();
            }
        }
        catch (Exception ex)
        {
            LogService.Instance.AddLog("ElectricalDesignView", "解析前端回执失败：" + ex.Message, "warn");
        }
        return null;
    }


    /// <summary>
    /// 切换网格类型 ("doubleMesh", "dot", "mesh", "none")
    /// </summary>
    private async Task ExecuteSwitchGridTypeAsync(string? gridType)
    {
        if (!IsCanvasReady || string.IsNullOrWhiteSpace(gridType)) return;

        var typeParam = JsonSerializer.Serialize(gridType);
        await RunScriptAsync($"window.setGridType({typeParam});");

        var typeName = gridType switch
        {
            "dot" => "点阵网格 (EDA)",
            "mesh" => "单线方格 (CAD)",
            "none" => "无网格",
            _ => "双重网格 (10/50px)"
        };

        StatusText = $"参考网格已切换为：{typeName}";
        LogService.Instance.AddLog("ElectricalDesignView", StatusText, "notice");
    }


    #endregion

    #region 颜色尺寸

    // 1. 属性声明
    // ★ 默认网格步长必须与前端 1.graph.js 的 grid.size 以及 window.DEFAULT_GRID_SIZE 一致（=5）。
    //   旧默认值 10 会让 Ribbon 高亮在"10"上、状态栏提示 10px，
    //   而画布实际按 5 吸附 —— 用户看到的就是"网格大小与移动距离不匹配"。
    private int _currentGridSize = 5;
    public int CurrentGridSize
    {
        get => _currentGridSize;
        set
        {
            if (SetProperty(ref _currentGridSize, value))
            {
                if (_suppressGridPush) return;   // 前端回执引起的回写，不再二次下发
                _ = ExecuteSetGridSizeAsync(value);
            }
        }
    }

    private string _customBgColor = "#0A0E1A";
    public string CustomBgColor
    {
        get => _customBgColor;
        set
        {
            if (SetProperty(ref _customBgColor, value))
            {
                _ = ExecuteSetCustomBgColorAsync(value);
            }
        }
    }

    public DelegateCommand<string> QuickGridSizeCommand { get; }



    /// <summary>
    /// 下发网格大小
    /// </summary>
    private async Task ExecuteSetGridSizeAsync(int size)
    {
        if (!IsCanvasReady) return;
        await RunScriptAsync($"window.setGridSize({size});");
        StatusText = $"网格步长已设置为: {size}px";
    }

    /// <summary>
    /// 静默下发网格大小（启动对齐用，不刷状态栏）
    /// </summary>
    private async Task PushGridSizeQuietAsync()
    {
        if (!IsCanvasReady) return;

        // 前端自己带纠偏：若它当前步长与宿主不同，以宿主为准（宿主是 UI 真源）
        var spec = JsonSerializer.Serialize(CommonCablePresets);
        await RunScriptAsync($@"
(function(){{
    try {{
        if (typeof window.setGridSize === 'function') window.setGridSize({_currentGridSize});
        if (typeof window.setCablePresets === 'function') window.setCablePresets({spec});
        if (typeof window.syncZoomToHost === 'function') window.syncZoomToHost();
    }} catch (e) {{ console.warn('启动参数下发失败:', e); }}
}})();");
    }

    /// <summary>
    /// 下发自定义背景色
    /// </summary>
    private async Task ExecuteSetCustomBgColorAsync(string hexColor)
    {
        if (!IsCanvasReady || string.IsNullOrWhiteSpace(hexColor)) return;
        var escaped = JsonSerializer.Serialize(hexColor);
        await RunScriptAsync($"window.setCustomCanvasBackground({escaped});");
        StatusText = $"画布背景颜色已更新: {hexColor}";
    }

    #endregion

    #region 安装板

    // 1. 声明命令
    public DelegateCommand Generate2DPanelCommand { get; }



    /// <summary>
    /// 一键从当前原理图生成 2D 机柜安装板布局
    /// </summary>
    private async Task ExecuteGenerate2DPanelAsync()
    {
        if (!IsCanvasReady || CurrentTab == null) return;

        StatusText = "正在从电气原理图提取元器件，生成 2D 机柜安装布局...";

        // 1. 暂存当前正在编辑的原理图内容
        await SaveActiveTabStateAsync();

        var schematicJson = CurrentTab.JsonContent;

        // 2. 检查或新建一个“2D 安装板布局”标签页
        var layoutTabTitle = $"{CurrentTab.Title}_2D布局";
        var existingLayoutTab = OpenTabs.FirstOrDefault(t => t.Title == layoutTabTitle);

        if (existingLayoutTab == null)
        {
            existingLayoutTab = new DiagramTabItem
            {
                Title = layoutTabTitle,
                SheetKind = ElectricalCatalog.KindGraphic, // ★ 2D 布局图：仅可放置图形符号
                Metadata = new DiagramMetadata
                {
                    Title = layoutTabTitle,
                    Author = Environment.UserName,
                    Description = "机柜内部 2D 导轨与元器件物理装配布局图"
                }
            };
            // ★ 同步挂进 ActiveProject.Pages（防孤儿图纸）
            RegisterTabToActiveProject(existingLayoutTab);
        }
        else
        {
            existingLayoutTab.SheetKind = ElectricalCatalog.KindGraphic; // 旧标签补齐类型
        }

        // 3. 切换至布局 Tab
        await SwitchToTabSafelyAsync(existingLayoutTab);

        // 4. 将原理图的完整拓扑 JSON 喂给前端的 2D 物理布局引擎
        var escapedParam = JsonSerializer.Serialize(schematicJson);
        await RunScriptAsync(
            $"window.generate2DPanelLayoutFromSchematic(JSON.parse({escapedParam}));");

        StatusText = $"2D 机柜安装底板生成完毕！已同步映射原理图元件至导轨！";
        LogService.Instance.AddLog("ElectricalDesignView", StatusText, "success");
    }

    #endregion

    #region 视图切换


    // 1. 状态属性：当前左侧展示哪个符号库（与当前图纸类型强绑定）
    //    schematic = 电气符号库 / graphic = 电气图形库 / system = 系统符号库
    private string _toolboxKind = ElectricalCatalog.KindSchematic;
    public string ToolboxKind
    {
        get => _toolboxKind;
        set
        {
            var v = ElectricalCatalog.NormalizeKind(value);
            if (SetProperty(ref _toolboxKind, v))
            {
                RaisePropertyChanged(nameof(CurrentToolboxTitle));
                RaisePropertyChanged(nameof(ToolboxModeGlyph));
                RaisePropertyChanged(nameof(IsShowing2DFootprints));
                RaisePropertyChanged(nameof(ToolboxRestrictionHint));
                UpdateLibraryKindFlags();
                // 重新刷新左侧工具箱数据源（保留当前搜索词）
                RefreshToolboxLibrary();
            }
        }
    }

    /// <summary>兼容旧调用点（判断当前是否 2D 布局图）。</summary>
    public bool IsShowing2DFootprints => _toolboxKind == ElectricalCatalog.KindGraphic;

    public string CurrentToolboxTitle => _toolboxKind switch
    {
        ElectricalCatalog.KindGraphic => "电气图形库",
        ElectricalCatalog.KindSystem => "系统符号库",
        _ => "电气符号库",
    };

    public string ToolboxModeGlyph => _toolboxKind switch
    {
        ElectricalCatalog.KindGraphic => "📦",
        ElectricalCatalog.KindSystem => "⛓",
        _ => "⚡",
    };

    /// <summary>★ 强限定提示：当前图纸类型 + 该图纸只允许放置的符号种类。</summary>
    public string ToolboxRestrictionHint =>
        $"当前图纸：{ElectricalCatalog.KindDisplayName(_toolboxKind)}　·　仅可放置{ElectricalCatalog.KindSymbolName(_toolboxKind)}";

    /// <summary>左侧三态分段按钮的数据源（电气 / 图形 / 系统）。</summary>
    public ObservableCollection<LibraryKindOption> LibraryKinds { get; } = new();

    private void InitLibraryKinds()
    {
        LibraryKinds.Clear();
        LibraryKinds.Add(new LibraryKindOption { Kind = ElectricalCatalog.KindSchematic, Glyph = "⚡", Title = "电气" });
        LibraryKinds.Add(new LibraryKindOption { Kind = ElectricalCatalog.KindGraphic, Glyph = "📦", Title = "图形" });
        LibraryKinds.Add(new LibraryKindOption { Kind = ElectricalCatalog.KindSystem, Glyph = "⛓", Title = "系统" });
        UpdateLibraryKindFlags();
    }

    private void UpdateLibraryKindFlags()
    {
        foreach (var k in LibraryKinds) k.IsActive = (k.Kind == _toolboxKind);
    }

    private static string NextKind(string kind) => ElectricalCatalog.NormalizeKind(kind) switch
    {
        ElectricalCatalog.KindSchematic => ElectricalCatalog.KindGraphic,
        ElectricalCatalog.KindGraphic => ElectricalCatalog.KindSystem,
        _ => ElectricalCatalog.KindSchematic,
    };

    private static bool IsValidKind(string? k) =>
        k == ElectricalCatalog.KindSchematic || k == ElectricalCatalog.KindGraphic || k == ElectricalCatalog.KindSystem;

    /// <summary>
    /// 从 Tab 解析图纸类型。优先级：
    ///   ① Tab.SheetKind ② 存盘元数据里的 sheetKind ③ 标题 "_2D布局" 后缀 ④ 语义拓扑 JSON ⑤ 电气图
    /// </summary>
    public static string ResolveSheetKind(DiagramTabItem? tab)
    {
        if (tab == null) return ElectricalCatalog.KindSchematic;
        if (IsValidKind(tab.SheetKind)) return tab.SheetKind;
        if (tab.Metadata != null && IsValidKind(tab.Metadata.SheetKind)) return tab.Metadata.SheetKind;
        if (!string.IsNullOrEmpty(tab.Title) && tab.Title.EndsWith("_2D布局")) return ElectricalCatalog.KindGraphic;
        if (IsSemanticDiagram(tab.JsonContent)) return ElectricalCatalog.KindSystem;
        return ElectricalCatalog.KindSchematic;
    }

    // 命令声明
    public DelegateCommand ToggleLibraryModeCommand { get; }
    public DelegateCommand<string> SwitchLibraryKindCommand { get; }
    public DelegateCommand SwitchTo2DLayoutViewCommand { get; }
    public DelegateCommand CreateSystemDiagramCommand { get; }

    /// <summary>
    /// 刷新工具箱绑定的分组数据源（按当前图纸类型取对应的符号库）。
    /// </summary>
    private void RefreshToolboxLibrary()
    {
        // ★ 不改动 ComponentTemplates（它是全量登记表，供 Id 反查）；只重建左侧分组。
        BuildComponentGroups();
    }

    /// <summary>
    /// 点击 Ribbon“2D布局”按钮：切换到 2D 布局 Tab 并自动将左侧切为 2D 物理图形库！
    /// </summary>
    private async Task ExecuteSwitchTo2DLayoutViewAsync()
    {
        if (CurrentTab == null || !IsCanvasReady) return;

        // 1. 检查或新建 2D 布局 Tab（左侧工具箱会在切换时按图纸类型自动切为图形库）
        var layoutTabTitle = $"{CurrentTab.Title.Replace("_2D布局", "")}_2D布局";
        var existingTab = OpenTabs.FirstOrDefault(t => t.Title == layoutTabTitle);

        if (existingTab != null)
        {
            existingTab.SheetKind = ElectricalCatalog.KindGraphic; // 旧标签补齐类型
        }

        if (existingTab == null)
        {
            // 如果是首次打开，暂存原理图并根据当前原理图一键生成底板和已上轨元件
            await SaveActiveTabStateAsync();
            var schematicJson = CurrentTab.JsonContent;

            existingTab = new DiagramTabItem
            {
                Title = layoutTabTitle,
                SheetKind = ElectricalCatalog.KindGraphic, // ★ 2D 布局图：仅可放置图形符号
                Metadata = new DiagramMetadata
                {
                    Title = layoutTabTitle,
                    Author = Environment.UserName,
                    Description = "2D 机柜安装板布局装配图"
                }
            };
            // ★ 同步挂进 ActiveProject.Pages（防孤儿图纸）
            RegisterTabToActiveProject(existingTab);
            await SwitchToTabSafelyAsync(existingTab);

            // 下发生成
            var escapedParam = JsonSerializer.Serialize(schematicJson);
            await RunScriptAsync(
                $"window.generate2DPanelLayoutFromSchematic(JSON.parse({escapedParam}));");
        }
        else
        {
            // 已有该 Tab，直接切换
            await SwitchToTabSafelyAsync(existingTab);
        }

        StatusText = "已进入 2D 机柜安装板视图，左侧已载入 2D 物理器件库，支持自由拖拽装配！";
    }

    #endregion

    #region 元件搜索

    // 1. 声明搜索关键词属性与备份数据源
    private string _searchKeyword = "";
    public string SearchKeyword
    {
        get => _searchKeyword;
        set
        {
            if (SetProperty(ref _searchKeyword, value))
            {
                // 输入字符变动，立即触发过滤筛选
                FilterComponents();
            }
        }
    }

    // 清空搜索框命令
    public DelegateCommand ClearSearchCommand { get; }


    /// <summary>
    /// 核心过滤算法：支持名称、Id、分类、型号规格等多维度模糊匹配
    /// </summary>
    private void FilterComponents()
    {
        // ★ 按当前图纸类型取对应符号库（电气 / 图形 / 系统），实现"图纸类型 ↔ 符号库"强绑定
        var rawList = ElectricalCatalog.GetCatalogByKind(_toolboxKind);

        var keyword = SearchKeyword?.Trim().ToLowerInvariant();

        IEnumerable<ComponentTemplate> filtered;
        if (string.IsNullOrWhiteSpace(keyword))
        {
            // 搜索框为空，展示全部
            filtered = rawList;
        }
        else
        {
            // 多维度模糊搜索 (匹配名称 Name、唯一标识 Id、分类 Category)
            filtered = rawList.Where(c =>
                (c.Name != null && c.Name.ToLowerInvariant().Contains(keyword)) ||
                (c.Id != null && c.Id.ToLowerInvariant().Contains(keyword)) ||
                (c.Category != null && c.Category.ToLowerInvariant().Contains(keyword)) ||
                (c.Attributes != null && c.Attributes.Any(a =>
                    a.Key.ToLowerInvariant().Contains(keyword) ||
                    a.Value.ToLowerInvariant().Contains(keyword)))
            );
        }

        // 重新按分类构建折叠树，并自动展开匹配的组
        RebuildComponentGroups(filtered, isSearching: !string.IsNullOrWhiteSpace(keyword));
    }

    /// <summary>
    /// 重新根据过滤结果装配 ComponentGroups
    /// </summary>
    private void RebuildComponentGroups(IEnumerable<ComponentTemplate> source, bool isSearching)
    {
        var groups = new ObservableCollection<ComponentGroup>();

        var distinctCategories = source
            .Select(x => string.IsNullOrWhiteSpace(x.Category) ? "未分类" : x.Category.Trim())
            .Distinct();

        foreach (var category in distinctCategories)
        {
            var items = source.Where(x =>
                string.Equals(
                    string.IsNullOrWhiteSpace(x.Category) ? "未分类" : x.Category.Trim(),
                    category,
                    StringComparison.OrdinalIgnoreCase)).ToList();

            if (items.Count == 0) continue;

            groups.Add(new ComponentGroup
            {
                Category = category,
                // ★ 搜索状态下强制自动全部展开匹配项，默认状态下保持展开
                IsExpanded = true,
                Components = new ObservableCollection<ComponentTemplate>(items)
            });
        }

        ComponentGroups = groups;
    }

    #endregion

    #region graph

    public DelegateCommand<string> DrawPrimitiveCommand { get; }

    public DelegateCommand DrawDimensionCommand { get; }

    /// <summary>
    /// EPLAN 级「端子排穿越线」：在若干根导线上横向拖一条线，
    /// 松开即在每个几何交点处**断开导线并串入**一个接线端子（XT:1 / XT:2 / XT:3 …）。
    /// </summary>
    public DelegateCommand CreateTerminalsByLineCommand { get; }

    /// <summary>
    /// EPLAN 级「电缆定义线」：与划线端子同一手势 —— 在若干根导线上横向拖一条线，
    /// 松开即生成一条**保留**的电缆定义线：交点自动打线色标（BK / BN / GNYE …），
    /// 左端自动给出电缆定义铭牌（-P003 / 3x1.5mm² / 300/500V / 用途）。
    /// </summary>
    public DelegateCommand CreateCableDefinitionLineCommand { get; }

    private async Task ExecuteCreateCableDefinitionLineAsync()
    {
        if (!IsCanvasReady) return;

        await RunScriptAsync("window.startCableDefinitionLine();");

        StatusText = "已激活【电缆定义线】：在若干根导线上横向拖一条线，松开即生成一条保留的电缆定义线（交点自动打线色标，左端自动标注电缆定义，双击铭牌可改）";
        LogService.Instance.AddLog("ElectricalDesignView", StatusText, "notice");
    }

    private async Task ExecuteCreateTerminalsByLineAsync()
    {
        if (!IsCanvasReady) return;

        await RunScriptAsync("window.startTerminalCrossingLine();");

        StatusText = "已激活【端子排穿越线】：在若干根导线上横向拖一条线，松开即在每个交点自动生成 XT:1 / XT:2 / XT:3 …（可连续划线，Esc 退出）";
        LogService.Instance.AddLog("ElectricalDesignView", StatusText, "notice");
    }

    private async Task ExecuteDrawDimensionAsync()
    {
        if (!IsCanvasReady) return;

        // 调用官网锚点机制的标注启动方法
        await RunScriptAsync("window.startDrawDimension();");

        StatusText = "已激活【尺寸标注】：在起点导线上点击并拖拽到目标导线，自动触发官网最近点磁吸！";
    }

    /// <summary>
    /// 激活几何绘制模式 ("line", "rect", "circle")
    /// </summary>
    private async Task ExecuteDrawPrimitiveAsync(string? toolType)
    {
        if (!IsCanvasReady || string.IsNullOrWhiteSpace(toolType)) return;

        var tool = toolType.ToLowerInvariant();
        var toolParam = JsonSerializer.Serialize(tool);
        await RunScriptAsync($"window.startDrawPrimitive({toolParam});");

        var toolName = tool switch
        {
            "line" => "自由直线",
            "rect" => "矩形框",
            "circle" => "正圆",
            "arrow" => "引线标注箭头",
            "ellipse" => "椭圆/腰形孔",
            "triangle" => "三角形/警示符",
            "rhombus" => "菱形/接口符",
            "cloud" => "工程修订云线",
            "blackbox" => "黑盒",
            _ => "几何图元"
        };

        StatusText = $"已进入【{toolName}】绘制模式：在画布空白处按住鼠标拖拽即可绘制 (按 Esc 退出)";
    }

    #endregion

    #region 校验

    private const int MaxAiAttempts = 3;

    private async Task<ComponentRegistry> BuildComponentRegistryAsync()
    {
        // 先把自定义元件同步给前端，保证 SYMBOL_DEFS 完整，再导出
        await SendCustomLibraryToWebViewAsync();
        var raw = await RunScriptAsync("window.exportComponentSpecs();");
        var json = JsonSerializer.Deserialize<string>(raw) ?? "[]";
        return ComponentRegistry.Build(ComponentRegistry.ParseFrontendSpecs(json), ComponentTemplates);
    }

    #endregion

    #region 撤销

    // 1. 声明撤销与重做命令
    public DelegateCommand UndoCommand { get; }
    public DelegateCommand RedoCommand { get; }



    /// <summary>
    /// 触发画布撤销操作 (Ctrl+Z)
    /// </summary>
    private async Task ExecuteUndoAsync()
    {
        if (!IsCanvasReady) return;
        await RunScriptAsync("window.canvasUndo();");
    }

    /// <summary>
    /// 触发画布重做操作 (Ctrl+Y)
    /// </summary>
    private async Task ExecuteRedoAsync()
    {
        if (!IsCanvasReady) return;
        await RunScriptAsync("window.canvasRedo();");
    }

    #endregion

    #region 端子

    public DelegateCommand OpenTerminalEditorCommand { get; }

    // 端子更新命令
    public DelegateCommand UpdateTerminalPropsCommand { get; }


    /// <summary>
    /// 抓取全图已放置端子并弹出端子排跳线对话框
    /// </summary>
    /// <summary>
    /// 抓取全图已放置端子并弹出端子排跳线对话框 (彻底告别扫描不到与超时)
    /// </summary>
    private async Task ExecuteOpenTerminalEditorAsync()
    {
        if (!IsCanvasReady) return;

        StatusText = "正在扫描图面所有已放置端子...";

        try
        {

            var rawResult = await RunScriptAsync("window.scanAllTerminalsOnGraph();");

            if (string.IsNullOrWhiteSpace(rawResult) || rawResult == "null" || rawResult == "\"[]\"")
            {
                MessageBox.Show("当前图纸中未检测到任何接线端子 (Terminal)！\n请先从左侧放置端子 (如: 端子 XT) 再进行跳线配置。",
                                "提示", MessageBoxButton.OK, MessageBoxImage.Information);
                StatusText = "扫描完成：未找到端子";
                return;
            }

            var terminalsJson = JsonSerializer.Deserialize<string>(rawResult) ?? rawResult;

            var terminalList = JsonSerializer.Deserialize<List<TerminalRowModel>>(terminalsJson,
                new JsonSerializerOptions { PropertyNameCaseInsensitive = true }) ?? new();

            if (terminalList.Count == 0)
            {
                MessageBox.Show("当前图纸中未检测到任何接线端子！", "提示", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            // 2. 顺利弹出端子排管理对话框
            // ★ 非模态 Prism Show：模态 ShowDialog 的嵌套消息循环会阻断
            //   WebView2 通信，1~2 分钟后 EmbeddedBrowserWebView.dll 看门狗杀进程。
            var terminalParams = new DialogParameters { { "Terminals", terminalList } };
            _dialogService.Show("TerminalStripDialog", terminalParams, r =>
            {
                if (r.Result != ButtonResult.OK) return;

                // 1. 序列化全量端子数据（VM 回传的同一实例，就地修改）
                var updated = r.Parameters.GetValue<List<TerminalRowModel>>("Terminals") ?? terminalList;
                var updatedJson = JsonSerializer.Serialize(updated, _jsonoptions);
                var escaped = JsonSerializer.Serialize(updatedJson);

                LogService.Instance.AddLog("Terminal", $"confirmed, json={updatedJson[..Math.Min(200, updatedJson.Length)]}", "info");

                // 2. 下发给前端执行批量回写与跳线绘制
                _ = RunScriptAsync(
                    $"window.applyTerminalStripConfig(JSON.parse({escaped}));");
                _ = SaveActiveTabStateAsync();

                StatusText = $"端子排已成功应用：已更新 {updated.Count} 个端子并生成金属跳线桥！";
                LogService.Instance.AddLog("ElectricalDesignView", StatusText, "success");
            });
        }
        catch (Exception ex)
        {
            LogService.Instance.AddLog("ElectricalDesignView", $"端子扫描异常: {ex.Message}", "error");
            MessageBox.Show($"扫描端子发生错误: {ex.Message}", "错误", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    /// <summary>
    /// 右侧属性面板：保存端子属性修改 (排号、端子号、工艺功能)
    /// </summary>
    private async Task ExecuteUpdateTerminalPropsAsync()
    {
        if (!IsCanvasReady || !SelectedComponent.IsTerminalSelected) return;

        var cellId = JsonSerializer.Serialize(SelectedComponent.Id);
        var strip = JsonSerializer.Serialize(SelectedComponent.TerminalStrip);
        var number = JsonSerializer.Serialize(SelectedComponent.TerminalNumber);
        var func = JsonSerializer.Serialize(SelectedComponent.TerminalFunc);
        var part = JsonSerializer.Serialize(SelectedComponent.PartNumber);
        var potentialKey = PotentialKeyFromDisplay(SelectedTerminalPotential) ?? "NONE";
        var potential = JsonSerializer.Serialize(potentialKey);

        // 调用前端专职更新方法（第 6 个参数为电位类型，变化后会重算相连导线颜色）
        await RunScriptAsync(
            $"window.updateSingleTerminalProps({cellId}, {strip}, {number}, {func},{part},{potential});");

        // 延迟 50ms 立即暂存图纸到内存
        await Task.Delay(50);
        await SaveActiveTabStateAsync();

        StatusText = $"已修改端子 [{SelectedComponent.TerminalStrip}:{SelectedComponent.TerminalNumber}] -> 功能: {SelectedComponent.TerminalFunc}"
            + (potentialKey == "NONE" ? "" : $"，电位 {potentialKey}");
    }


    // 2. 接收来自前端的独立端子消息
    private void HandleTerminalSelected(JsonElement root)
    {
        IsFrameSelected = false;

        var id = root.GetProperty("id").GetString() ?? "";
        var symbolType = root.TryGetProperty("symbolType", out var stEl) ? stEl.GetString() : "Terminal";

        var info = new SelectedComponentInfo
        {
            Id = id,
            SymbolType = symbolType,
            IsTerminalSelected = true,
            IsNodeSelected = false,
            IsEdgeSelected = false,

            Name = root.TryGetProperty("label", out var labelEl) ? labelEl.GetString() ?? "" : "",
            TerminalStrip = root.TryGetProperty("strip", out var sEl) ? sEl.GetString() ?? "XT1" : "XT1",
            TerminalNumber = root.TryGetProperty("number", out var nEl) ? nEl.GetString() ?? "1" : "1",
            TerminalFunc = root.TryGetProperty("functionText", out var fEl) ? fEl.GetString() ?? "" : "",
            PartNumber = root.TryGetProperty("partNumber", out var pEl) ? pEl.GetString() ?? "" : "",
            TerminalDirection = root.TryGetProperty("direction", out var dEl) ? dEl.GetString() ?? "vertical" : "vertical"
        };

        SelectedComponent = info;

        // 同步电位下拉框（前端存的是 L1/L2/L3/L/N/PE 键）；属于被动同步，不回写
        var potKey = root.TryGetProperty("potential", out var potEl) ? potEl.GetString() : "";
        SyncSelectedTerminalPotential(potKey);

        StatusText = $"已选中端子: {info.TerminalStrip}:{info.TerminalNumber}"
            + (string.IsNullOrWhiteSpace(potKey) ? "" : $"（电位 {potKey}）");
    }

    #endregion

    #region plc

    public DelegateCommand OpenPlcManagerCommand { get; }

    public DelegateCommand SavePlcModuleInfoCommand { get; }

    public DelegateCommand<PlcPortChannelModel> UpdateSinglePlcPortCommand { get; }

    // 在类顶部声明命令
    public DelegateCommand SaveAllPlcPortsCommand { get; }

    // 在构造函数中初始化

    // 新增批量保存逻辑：把当前选中 PLC 的整个 PlcChannels 列表扔给 JS 批量更新
    private async Task ExecuteSaveAllPlcPortsAsync()
    {
        if (!IsCanvasReady || !SelectedComponent.IsPlcModuleSelected) return;

        var cellId = JsonSerializer.Serialize(SelectedComponent.Id);

        // 提取右侧面板已经双向绑定修改过的所有通道数据
        var portsJson = JsonSerializer.Serialize(SelectedComponent.PlcChannels);
        var escapedPorts = JsonSerializer.Serialize(portsJson);

        // 触发 JS 的批量模块更新引擎
        await RunScriptAsync($"window.updateAllPlcPortsConfig({cellId}, {escapedPorts});");

        await Task.Delay(50);
        await SaveActiveTabStateAsync();

        StatusText = $"已成功保存 PLC 模块 {SelectedComponent.Name} 的所有通道配置！";
        LogService.Instance.AddLog("ElectricalDesignView", StatusText, "success");
    }



    private async Task ExecuteUpdateSinglePlcPortAsync(PlcPortChannelModel channel)
    {
        // 安全校验
        if (!IsCanvasReady || channel == null || !SelectedComponent.IsPlcModuleSelected) return;

        // 序列化参数为 JS 安全字符串
        var cellId = JsonSerializer.Serialize(SelectedComponent.Id);
        var portId = JsonSerializer.Serialize(channel.PortId);
        var address = JsonSerializer.Serialize(channel.Address);
        var symbolicName = JsonSerializer.Serialize(channel.SymbolicName);
        var funcText = JsonSerializer.Serialize(channel.FunctionText);

        // 调用前端专门为单端子准备的 JS 映射引擎
        await RunScriptAsync(
            $"window.updateSinglePlcPortConfig({cellId}, {portId}, {address}, {symbolicName}, {funcText});"
        );

        await Task.Delay(50);
        await SaveActiveTabStateAsync();

        StatusText = $"PLC 端子 [{channel.PortId}] 配置已独立保存！";
        LogService.Instance.AddLog("ElectricalDesignView", StatusText, "success");
    }


    private async Task ExecuteSavePlcModuleInfoAsync()
    {
        if (!IsCanvasReady || !SelectedComponent.IsPlcModuleSelected) return;

        var cellId = JsonSerializer.Serialize(SelectedComponent.Id);
        var name = JsonSerializer.Serialize(SelectedComponent.Name);
        var model = JsonSerializer.Serialize(SelectedComponent.PlcModel);

        // ★ 完全数据驱动：前端利用 SYMBOL_DEFS 中定义的路径更新，消除所有 If 逻辑！
        await RunScriptAsync($@"
            (function() {{
                const cell = graph.getCellById({cellId});
                if (cell) {{
                    cell.setData({{ label: {name}, model: {model} }});
                    const config = SYMBOL_DEFS[cell.getData().symbolType]?.plcConfig;
                    if (config) {{
                        if (config.titlePath) cell.setAttrByPath(config.titlePath, {name});
                        if (config.modelPath) cell.setAttrByPath(config.modelPath, {model});
                    }}
                }}
            }})();
        ");

        await Task.Delay(50);
        await SaveActiveTabStateAsync();

        StatusText = $"PLC 模块信息已独立保存: {SelectedComponent.Name} ({SelectedComponent.PlcModel})";
        LogService.Instance.AddLog("ElectricalDesignView", StatusText, "success");
    }
    // PLC 独立独占处理
    private void HandlePlcModuleSelected(JsonElement root)
    {
        var info = new SelectedComponentInfo
        {
            Id = root.GetProperty("id").GetString() ?? "",
            Name = root.TryGetProperty("moduleName", out var mn) ? mn.GetString() ?? "" : "",
            SymbolType = root.TryGetProperty("symbolType", out var st) ? st.GetString() ?? "" : "",
            // ★ 核心互斥：完全关闭普通元件面板，只独占展示 PLC 独立工作台！
            IsNodeSelected = false,
            IsPlcModuleSelected = true,
            IsEdgeSelected = false
        };

        // 提取 PLC 专有的型号与供电
        if (root.TryGetProperty("attributes", out var attrsEl))
        {
            info.PlcModel = attrsEl.TryGetProperty("型号", out var m) ? m.GetString() ?? "S7-200 SMART" : "S7-200 SMART";
            info.PlcPowerSupply = attrsEl.TryGetProperty("供电", out var p) ? p.GetString() ?? "24V DC" : "24V DC";
        }

        // 填充硬件端子通道列表
        info.PlcChannels.Clear();
        if (root.TryGetProperty("ports", out var portsEl) && portsEl.ValueKind == JsonValueKind.Array)
        {
            foreach (var p in portsEl.EnumerateArray())
            {
                info.PlcChannels.Add(new PlcPortChannelModel
                {
                    PortId = p.GetProperty("portId").GetString() ?? "",
                    Address = p.TryGetProperty("address", out var a) ? a.GetString() ?? "" : "",
                    SymbolicName = p.TryGetProperty("symbolicName", out var s) ? s.GetString() ?? "" : "",
                    FunctionText = p.TryGetProperty("functionText", out var f) ? f.GetString() ?? "" : "",
                    X = p.TryGetProperty("x", out var x) ? x.GetDouble() : 0,
                    Y = p.TryGetProperty("y", out var y) ? y.GetDouble() : 0
                });
            }
        }

        // 默认聚焦选中的第一个端子
        if (info.PlcChannels.Count > 0)
        {
            info.SelectedPlcChannel = info.PlcChannels[0];
        }

        SelectedComponent = info;
        StatusText = $"当前已聚焦 PLC 独立工作台: {info.Name} (共 {info.PlcChannels.Count} 个硬件端子)";
    }

    /// <summary>
    /// 打开 EPLAN 级 PLC 地址与 I/O 分配列表管理器
    /// </summary>
    private async Task ExecuteOpenPlcManagerAsync()
    {
        if (!IsCanvasReady) return;

        StatusText = "正在扫描图纸中的所有 PLC 模块并跟踪 I/O 回路目标...";

        // 1. 同步执行前端扫描
        var rawResult = await RunScriptAsync("window.scanAllPlcChannelsOnGraph();");

        if (string.IsNullOrWhiteSpace(rawResult) || rawResult == "null" || rawResult == "\"[]\"")
        {
            MessageBox.Show("当前图纸中未检测到任何 PLC 模块 (如: PLC_Input / PLC_Output)！\n请先放置 PLC 模块再进行编址与管理。",
                            "提示", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var channelsJson = JsonSerializer.Deserialize<string>(rawResult) ?? rawResult;
        var channelList = JsonSerializer.Deserialize<List<PlcChannelModel>>(channelsJson,
            new JsonSerializerOptions { PropertyNameCaseInsensitive = true }) ?? new();

        if (channelList.Count == 0)
        {
            MessageBox.Show("未找到有效的 PLC 通道！", "提示", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        // 2. 弹出分配列表对话框
        // ★ 非模态 Prism Show：模态 ShowDialog 的嵌套消息循环会阻断
        //   WebView2 通信，1~2 分钟后 EmbeddedBrowserWebView.dll 看门狗杀进程。
        var plcParams = new DialogParameters { { "Channels", channelList } };
        _dialogService.Show("PlcAssignmentDialog", plcParams, r =>
        {
            if (r.Result != ButtonResult.OK) return;

            // 3. 用户确认后下发更新并内存固化
            var updated = r.Parameters.GetValue<List<PlcChannelModel>>("Channels") ?? channelList;
            var updatedJson = JsonSerializer.Serialize(updated);
            var escaped = JsonSerializer.Serialize(updatedJson);

            _ = RunScriptAsync($"window.applyPlcAssignmentList(JSON.parse({escaped}));");
            _ = SaveActiveTabStateAsync();

            StatusText = $"PLC 分配列表已成功应用并固化到工程！共维护 {updated.Count} 个 I/O 通道！";
            LogService.Instance.AddLog("ElectricalDesignView", StatusText, "success");
        });
    }



    #endregion

    #region 放置

    // 1. 声明命令
    public DelegateCommand<string> PlaceInterruptionArrayCommand { get; }


    /// <summary>
    /// 一键激活三相 / 五线等间距阵列放置模式 (支持自动寻线)
    /// </summary>
    private async Task ExecutePlaceInterruptionArrayAsync(string? phasesStr)
    {
        if (!IsCanvasReady) return;

        int phases = int.TryParse(phasesStr, out var n) ? n : 3;

        // 在可视区域中心放置等间距中断点阵列（旧版页面没有 AtViewCenter 时回退到固定坐标）
        await RunScriptAsync(
            $"(typeof window.placeInterruptionPointArrayAtViewCenter === 'function' " +
            $"? window.placeInterruptionPointArrayAtViewCenter({phases}, 40) " +
            $": window.placeInterruptionPointArray(60, 40, {phases}, 40));");

        StatusText = $"已自动生成 {phases} 相等间距中断点 (间距 40px)，若下方有断路器或接触器已自动贯通连线！";
        LogService.Instance.AddLog("ElectricalDesignView", StatusText, "success");
    }

    #endregion

    #region 多段线

    // 1. 声明命令
    public DelegateCommand DrawPolylineCommand { get; }



    private async Task ExecuteDrawPolylineAsync()
    {
        if (!IsCanvasReady) return;

        // ★ 2026-11-13 修正：原先调用的 window.startDrawPolyline() **在画布侧从未定义**
        //   （接缝表面积盘点工具 report-seam-surface.js 扫出来的），点命令只弹状态提示、
        //   画布毫无反应。画布的折线本来就是 startDrawPrimitive('line') 的链式模式
        //   （14.sharps.js：DRAW_LINE_CHAIN_END 决定下一段起点），这里改走真实入口。
        await RunScriptAsync("window.startDrawPrimitive('line');");

        StatusText = "已激活【多段折线】：连续点击左键确定拐角点，双击左键或按回车键/右键完成 (按 Esc 取消)";
        LogService.Instance.AddLog("ElectricalDesignView", StatusText, "notice");
    }
    #endregion

    #region 电缆

    // 1. 常见工业电缆规格预设清单 (符合石化系统图规范)
    //   ★ JSON 优先：符号库清单 library.manifest.json 的 cablePresets 非空时以其为准，
    //     代码里的清单只作为"清单缺失/被清空"时的兜底（保持既有行为不变）。
    private List<string>? _commonCablePresets;

    public List<string> CommonCablePresets => _commonCablePresets ??= BuildCommonCablePresets();

    private static List<string> BuildCommonCablePresets()
    {
        var fromManifest = ElectricalCatalog.GetManifestCablePresets();
        if (fromManifest != null && fromManifest.Count > 0) return fromManifest;

        return new List<string>
        {
            "5*10mm² (AC380V主电源)",
            "5*4mm² (增压泵配电)",
            "5*2.5mm² (电机动力)",
            "3*4mm² (空调动力)",
            "3*2.5mm² (照明/加热)",
            "3*6mm² (仪表电源)",
            "6*1.0mm² (可燃气/毒气信号)",
            "2*2*1.5mm² (电磁阀/报警信号)",
            "2*1.5mm² (流量信号 4-20mA)",
            "6*2*1.5mm² (操作柱多芯线)"
        };
    }

    public DelegateCommand<string> ApplyQuickCableSpecCommand { get; }



    private async Task ExecuteApplyQuickCableSpecAsync(string? selectedPreset)
    {
        if (string.IsNullOrWhiteSpace(selectedPreset) || !SelectedComponent.IsEdgeSelected) return;

        // 解析如 "5*10mm² (AC380V主电源)"
        var parts = selectedPreset.Split('(');
        var spec = parts[0].Trim();
        var desc = parts.Length > 1 ? parts[1].Replace(")", "").Trim() : "";

        var edgeId = JsonSerializer.Serialize(SelectedComponent.Id);
        var code = JsonSerializer.Serialize(SelectedComponent.WireNumber); // 继承当前线号 (如 W1)
        var specJson = JsonSerializer.Serialize(spec);
        var descJson = JsonSerializer.Serialize(desc);

        await RunScriptAsync(
            $"window.setEdgeCableSpec({edgeId}, {code}, {specJson}, {descJson});");

        StatusText = $"已为电缆 [{SelectedComponent.WireNumber}] 标注规格: {selectedPreset}";
    }

    #endregion

    #region 项目树

    // 左侧面板工作区切换索引：0 = 项目页导航树 ,1 = 元件库 , 
    private int _activeSidebarTabIndex = 0;
    public int ActiveSidebarTabIndex
    {
        get => _activeSidebarTabIndex;
        set
        {
            if (SetProperty(ref _activeSidebarTabIndex, value))
            {
                // 如果切换到项目树，自动刷新一次树结构
                if (value == 0)
                {
                    RefreshProjectTree();
                }
            }
        }
    }

    private string _currentProjectTitle = "Demo_V1.0";
    public string CurrentProjectTitle
    {
        get => _currentProjectTitle;
        set => SetProperty(ref _currentProjectTitle, value);
    }


    // 1. 页面剪贴板变量
    // ★ 2026-10-25 重写为「深拷贝 + 源工程名」结构（原实现存活引用，且粘贴一律挂
    //   ActiveProject —— 跨工程粘贴名不副实）。剪贴板是进程内状态，不落盘。
    private PageClipboardItem? _pageClipboard = null;

    /// <summary>剪贴板里是否有可粘贴的图纸（右键菜单据此显示「粘贴」项）。</summary>
    public bool HasPageClipboard => _pageClipboard != null;

    /// <summary>剪贴板来源描述，如「📌 《PLC 控制电机启保停原理图》（来自 PLC控制电机启保停）」。</summary>
    public string PageClipboardHeader => _pageClipboard == null
        ? "粘贴图纸"
        : $"📌 粘贴《{_pageClipboard.Page.Title}》（来自 {_pageClipboard.SourceProjectName}）";

    /// <summary>剪贴板状态变化（复制/剪切/粘贴后调用），刷新右键菜单的显示与文案。</summary>
    private void NotifyPageClipboardChanged()
    {
        RaisePropertyChanged(nameof(HasPageClipboard));
        RaisePropertyChanged(nameof(PageClipboardHeader));
    }

    // 结构管理器与左侧树数据源
    // ★ 修复「结构管理改动不跨项目/不持久化」：结构管理器不再是 VM 单例，而是
    //   当前活跃工程自己的 StructureManager（随 ElectricalProjectModel 一起序列化落盘）。
    //   这样在结构管理对话框里增删高层/位置/文档类型，改动落到 ActiveProject，
    //   关项目再打开（LoadWorkspace 反序列化）即可还原。
    public ProjectStructureManager StructureManager =>
        ActiveProject?.StructureManager ?? _fallbackStructureManager;

    private readonly ProjectStructureManager _fallbackStructureManager = new();

    public ObservableCollection<ProjectTreeNode> ProjectTreeNodes { get; } = new();

    public ObservableCollection<ElectricalProjectModel> WorkspaceProjects { get; } = new();

    // 当前活跃选中的工程
    private ElectricalProjectModel? _activeProject;
    public ElectricalProjectModel? ActiveProject
    {
        get => _activeProject;
        set
        {
            if (SetProperty(ref _activeProject, value))
            {
                RaisePropertyChanged(nameof(DeviceDefinitions));
                // ★ 2026-10-25：PLC 映射随工程走 —— 切工程时整表替换，
                //   避免上一个工程的映射串到下一个工程（服务是全局单例）。
                LoadPlcMappingsFromProject(value);
                // ★ 2026-10-26：切工程后把「电源链分组」下发（跨页失电传播的前提）
                _ = PushSupplyGroupsAsync();
            }
        }
    }

    private readonly ObservableCollection<DeviceDefinitionModel> _emptyDeviceDefinitions = new();

    /// <summary>
    /// 工程设备库（功能定义 → 属性对话框建档产物：普通设备 / 端子排定义 / 母线定义）。
    /// 随 ActiveProject 自动换绑；无活跃工程时给空集合（禁null，禁XAML绑定炸）。
    /// </summary>
    public ObservableCollection<DeviceDefinitionModel> DeviceDefinitions =>
        ActiveProject?.DeviceDefinitions ?? _emptyDeviceDefinitions;

    // 控制左侧侧边栏模式：0 = 元件库, 1 = EPLAN项目页导航器
    private int _sidebarModeIndex = 0;
    public int SidebarModeIndex
    {
        get => _sidebarModeIndex;
        set => SetProperty(ref _sidebarModeIndex, value);
    }

    public DelegateCommand<ProjectTreeNode> OpenTreePageCommand { get; }
    // ★ 树节点「单击 / 双击」仲裁命令：单击切换已打开图纸、双击打开图纸
    //   （右键菜单的「打开 (O)」仍走 OpenTreePageCommand，语义不变）
    public DelegateCommand<ProjectTreeNode> TreePageClickCommand { get; }
    public DelegateCommand OpenStructureManagerCommand { get; }
    public DelegateCommand<ProjectTreeNode> SelectTreeNodeCommand { get; }
    public DelegateCommand OpenProjectPropertiesCommand { get; }      // 仅根节点调用：项目属性
    public DelegateCommand<ProjectTreeNode> OpenPagePropertiesCommand { get; } // 普通页调用：页属性
    public DelegateCommand<ProjectTreeNode> NewPageFromTreeCommand { get; }    // 新建页
    public DelegateCommand<ProjectTreeNode> DeletePageFromTreeCommand { get; } // 删除页
    public DelegateCommand<ProjectTreeNode> CopyPageCommand { get; }
    public DelegateCommand<ProjectTreeNode> CutPageCommand { get; }
    public DelegateCommand<ProjectTreeNode> PastePageCommand { get; }
    public DelegateCommand<ProjectTreeNode> RenamePageCommand { get; }
    public DelegateCommand<ProjectTreeNode> RenumberPagesCommand { get; }

    public DelegateCommand NewProjectCommand { get; }
    public DelegateCommand OpenProjectFileCommand { get; }
    public DelegateCommand<ElectricalProjectModel> CloseProjectCommand { get; }
    public DelegateCommand<ProjectTreeNode> ReopenProjectCommand { get; }


    // 1. 声明专职的“打开项目”命令
    public DelegateCommand OpenProjectCommand { get; }



    /// <summary>
    /// 专职命令：打开本地完整的电气工程项目包 (*.elecproj / *.project.json / *.json)
    /// </summary>
    public async Task ExecuteOpenProjectAsync()
    {
        if (!IsCanvasReady) return;

        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Filter = "电气工程项目 (*.elecproj;*.project.json;*.json)|*.elecproj;*.project.json;*.json|所有文件 (*.*)|*.*",
            Title = "选择要打开的电气工程项目"
        };

        if (dialog.ShowDialog() != true) return;

        var filePath = dialog.FileName;
        var defaultProjName = Path.GetFileNameWithoutExtension(filePath).Replace(".project", "");
        StatusText = $"正在加载工程项目 [{defaultProjName}]...";

        try
        {
            var rawJson = await File.ReadAllTextAsync(filePath);
            var result = await ImportProjectJsonAsync(rawJson, defaultProjName, filePath);
            if (!result.Ok)
            {
                MessageBox.Show(result.Message, "打开失败", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            StatusText = result.Message;
        }
        catch (Exception ex)
        {
            LogService.Instance.AddLog("ElectricalDesignView", $"打开项目异常: {ex.Message}", "error");
            MessageBox.Show($"打开项目失败: {ex.Message}", "错误", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    /// <summary>
    /// ★ 把 .elecproj / 工程 JSON 原文导入工作区 —— 「打开项目」的核心逻辑，
    ///   文件对话框版（<see cref="ExecuteOpenProjectAsync"/>）与 AI 助手本地 API 桥
    ///   （POST /electrical/import）共用。三种形态与「打开项目」完全一致：
    ///     ① 数组 = 工作区备份（workspace.json）：逐个入工作区，激活第一个未关闭工程；
    ///     ② 含 ProjectName/Pages = 完整工程文件；
    ///     ③ 其它 = 单图纸包裹成新工程（graphData 子树进首张图）。
    ///   replaceOnSameName：同名工程已存在时用新内容换血（AI 重新生成 / Web 查看器
    ///   再推送的场景），而非只激活旧内容 —— 文件对话框路径传 false 保持历史行为。
    ///   persistProjectFile：导入后把工程单独落盘成工作区目录 <工程名>.elecproj
    ///   （API 导入传 true：源文件常在临时目录，且用户要在文件夹里看得见工程）。
    ///   ★ 返回结果对象而非弹 MessageBox —— 铁律6：API 路径禁模态消息循环。
    /// </summary>
    public async Task<ElectricalImportResult> ImportProjectJsonAsync(string json, string name, string? sourcePath,
        bool replaceOnSameName = false, bool persistProjectFile = false)
    {
        var defaultProjName = string.IsNullOrWhiteSpace(name) ? "导入工程" : name;
        if (string.IsNullOrWhiteSpace(json))
            return new ElectricalImportResult(false, "导入内容为空", defaultProjName, 0);

        ElectricalProjectModel? loadedProject = null;

        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;

            if (root.ValueKind == JsonValueKind.Array)
            {
                // ★ 模式 C：文件是整个工作区（项目列表，如 workspace.json 备份）。
                var projects = JsonSerializer.Deserialize<List<ElectricalProjectModel>>(json, new JsonSerializerOptions
                {
                    PropertyNameCaseInsensitive = true,
                    IncludeFields = true
                }) ?? new List<ElectricalProjectModel>();

                var firstOpen = projects.FirstOrDefault(p => !p.IsClosed && p.Pages.Count > 0)
                                ?? projects.FirstOrDefault(p => !p.IsClosed);
                if (firstOpen != null)
                {
                    // 逐个导入尚未存在于工作区的项目
                    foreach (var p in projects)
                    {
                        // ★ 2026-10-25 工作区数组导入同样先去重（同 Id 页只留一条）
                        ProjectWorkspaceService.DeduplicatePages(p);
                        var dup = WorkspaceProjects.FirstOrDefault(x =>
                            x.ProjectName.Equals(p.ProjectName, StringComparison.OrdinalIgnoreCase));
                        if (dup == null)
                        {
                            WorkspaceProjects.Add(p);
                        }
                    }
                    loadedProject = firstOpen;
                }
            }
            // ★ 模式 A：文件本身就是一个完整的项目结构（PascalCase / camelCase 都认）
            else if (root.TryGetProperty("ProjectName", out _) || root.TryGetProperty("Pages", out _) ||
                     root.TryGetProperty("projectName", out _) || root.TryGetProperty("pages", out _))
            {
                loadedProject = JsonSerializer.Deserialize<ElectricalProjectModel>(json, new JsonSerializerOptions
                {
                    PropertyNameCaseInsensitive = true,
                    IncludeFields = true
                });
            }
            // 模式 B：文件是单张原理图工程包 (包含 graphData)，智能封装为一个新工程！
            else
            {
                loadedProject = new ElectricalProjectModel
                {
                    ProjectName = defaultProjName,
                    ProjectFilePath = sourcePath
                };

                var singleTab = new DiagramTabItem
                {
                    Title = defaultProjName,
                    FilePath = sourcePath,
                    JsonContent = root.TryGetProperty("graphData", out var gd) ? gd.GetRawText() : json,
                    HigherLevel = "GP",
                    Location = "GPDB",
                    DocType = "EFS1",
                    PageIndex = 1
                };
                loadedProject.Pages.Add(singleTab);
            }
        }
        catch (Exception ex)
        {
            // 兜底容错（与「打开项目」历史行为一致）：JSON 文本封装为项目首张图。
            // 连 JSON 都不是（HTML/纯文本/二进制）→ 明确失败，让 API 调用方拿到错误。
            var trimmed = json.TrimStart();
            if (!trimmed.StartsWith("{") && !trimmed.StartsWith("["))
                return new ElectricalImportResult(false, $"工程解析失败: {ex.Message}", defaultProjName, 0);

            LogService.Instance.AddLog("ElectricalDesignView",
                $"[Import] 规整解析失败，走单图兜底: {ex.Message}", "warning");
            loadedProject = new ElectricalProjectModel
            {
                ProjectName = defaultProjName,
                ProjectFilePath = sourcePath
            };
            loadedProject.Pages.Add(new DiagramTabItem
            {
                Title = defaultProjName,
                FilePath = sourcePath,
                JsonContent = json,
                HigherLevel = "GP",
                Location = "GPDB",
                DocType = "EFS1",
                PageIndex = 1
            });
        }

        if (loadedProject == null || loadedProject.Pages.Count == 0)
            return new ElectricalImportResult(false, "文件未包含合法的电气工程图纸数据", defaultProjName, 0);

        // ★★ 2026-10-25 导入即去重 + 同名唯一性校验（工程交叉污染防护）：
        //   同一工程内同 Id 页只留内容最长的一条；若工作区里已存在**多个**同名工程实例
        //   （历史污染的典型症状），记警告日志 —— 查重只认第一个，多出来的实例不会被
        //   自动删（避免误删用户数据），但日志会把它暴露出来。
        var droppedDup = ProjectWorkspaceService.DeduplicatePages(loadedProject);
        if (droppedDup > 0)
            LogService.Instance.AddLog("ElectricalDesignView",
                $"[导入去重] {loadedProject.ProjectName} 清掉 {droppedDup} 条重复页（同 Id 保留内容最长）", "warning");
        var sameNamed = WorkspaceProjects
            .Where(p => p.ProjectName.Equals(loadedProject.ProjectName, StringComparison.OrdinalIgnoreCase)).ToList();
        if (sameNamed.Count > 1)
            LogService.Instance.AddLog("ElectricalDesignView",
                $"[工程重名] 工作区存在 {sameNamed.Count} 个名为 '{loadedProject.ProjectName}' 的工程实例" +
                $"（Id: {string.Join(",", sameNamed.Select(p => p.Id))}），查重只会命中第一个，建议关闭多余实例", "warning");

        if (string.IsNullOrWhiteSpace(loadedProject.ProjectName))
            loadedProject.ProjectName = defaultProjName;
        if (string.IsNullOrEmpty(loadedProject.ProjectFilePath) && !string.IsNullOrEmpty(sourcePath))
            loadedProject.ProjectFilePath = sourcePath;

        // 查重：若工作区已有同名项目（或同路径），直接定位激活，防止重复添加
        var existing = WorkspaceProjects.FirstOrDefault(p =>
            p.ProjectName.Equals(loadedProject.ProjectName, StringComparison.OrdinalIgnoreCase) ||
            (!string.IsNullOrEmpty(p.ProjectFilePath) && !string.IsNullOrEmpty(sourcePath) &&
             p.ProjectFilePath.Equals(sourcePath, StringComparison.OrdinalIgnoreCase)));

        if (existing != null)
        {
            if (replaceOnSameName && !ReferenceEquals(existing, loadedProject))
            {
                // ★ 同名换血（API 导入语义）：保留工作区位置 / Id / 展开态，内容整体换新。
                //   否则「AI 重新生成同名工程 → 再导入」只会激活旧内容，用户看不到新图。
                existing.Pages = new ObservableCollection<DiagramTabItem>(loadedProject.Pages);
                existing.DeviceDefinitions = new ObservableCollection<DeviceDefinitionModel>(loadedProject.DeviceDefinitions);
                existing.StructureManager = loadedProject.StructureManager;
                existing.ProjectProperties.Clear();
                foreach (var row in loadedProject.ProjectProperties) existing.ProjectProperties.Add(row);
                existing.IsClosed = false;   // 换血即视为重新打开
                if (!string.IsNullOrEmpty(loadedProject.ProjectFilePath))
                    existing.ProjectFilePath = loadedProject.ProjectFilePath;
                loadedProject = existing;
            }
            ActiveProject = existing;
        }
        else
        {
            // 将新项目挂载进多项目工作区
            WorkspaceProjects.Add(loadedProject);
            ActiveProject = loadedProject;
        }

        CurrentProjectTitle = ActiveProject.ProjectName;

        // ★ 打开项目默认不打开图纸 —— Tab 栏留空，画布清空，
        //   图纸全部列在左侧工程树里，用户点选哪张才打开哪张。
        OpenTabs.Clear();
        _currentTab = null;
        RaisePropertyChanged(nameof(CurrentTab));
        if (IsCanvasReady)
            await ClearCanvasAsync();

        // 刷新左侧 EPLAN 项目页导航树 + 立即持久化工作区
        RefreshProjectTree();
        SaveCurrentWorkspaceToDisk();

        // ★ API 导入语义（persistProjectFile=true）：把工程单独落盘成工作区目录下的
        //   <工程名>.elecproj —— ① 用户在 ElectricalProjects 文件夹里看得见、找得到
        //   （2026-10-18 用户诉求："未找到项目文件 DemoProjectNew.elecproj"）；
        //   ② 把 ProjectFilePath 从助手侧的临时路径（.workbuddy/tmp，可能被清理）
        //   改指到工作区，避免"关闭项目/重新打开"时源文件已消失。
        if (persistProjectFile)
            ProjectWorkspaceService.SaveProjectFile(ActiveProject);

        var message = $"成功打开工程项目: {ActiveProject.ProjectName} (共 {ActiveProject.Pages.Count} 张图纸，请从左侧工程树选择图纸打开)";
        StatusText = message;
        LogService.Instance.AddLog("ElectricalDesignView", message, "success");
        return new ElectricalImportResult(true, message, ActiveProject.ProjectName, ActiveProject.Pages.Count);
    }


    /// <summary>
    /// 新建项目时，清理默认项目，并立刻持久化存盘！
    /// ★ Prism 非模态 Show——原 dlg.ShowDialog() 模态循环会阻断 WebView2 通信触发看门狗杀进程。
    /// </summary>
    private void ExecuteNewProject()
    {
        _dialogService.Show("CreateProjectDialog", new DialogParameters(), r =>
        {
            if (r.Result != ButtonResult.OK) return;
            var project = r.Parameters.GetValue<ElectricalProjectModel>("CreatedProject");
            if (project == null) return;

            // ★ 核心清理：如果列表中存在名为 Demo、默认电气项目、新建项目且只有它一个，立刻清除！
            var dummy = WorkspaceProjects.FirstOrDefault(p =>
                p.ProjectName.Equals("Demo", StringComparison.OrdinalIgnoreCase) ||
                p.ProjectName.Equals("默认电气项目", StringComparison.OrdinalIgnoreCase) ||
                p.ProjectName.Equals("新建工程项目", StringComparison.OrdinalIgnoreCase));

            if (dummy != null && WorkspaceProjects.Count == 1)
            {
                WorkspaceProjects.Remove(dummy);
            }

            // 1. 将新创建的工程加入多项目工作区
            WorkspaceProjects.Add(project);
            ActiveProject = project;

            // 2. 将新项目的页面载入当前编辑 Tab 栏
            OpenTabs.Clear();
            foreach (var p in project.Pages)
            {
                OpenTabs.Add(p);
            }

            // 3. 刷新左侧树结构
            RefreshProjectTree();

            // 4. 激活新项目的封面
            if (OpenTabs.Count > 0)
            {
                _ = SwitchToTabSafelyAsync(OpenTabs[0]);
            }

            // ★ 核心保存：立即写入本地磁盘 projects/workspace.json！
            SaveCurrentWorkspaceToDisk();

            StatusText = $"已成功新建项目并保存到工作区: {project.ProjectName}";
            LogService.Instance.AddLog("ElectricalDesignView", StatusText, "success");
        });
    }

    /// <summary>
    /// ★ 2026-10-25 把 OpenTabs 合并进 ActiveProject.Pages（保存前的标准动作，替代两处内联循环）。
    ///   ★ 归属守卫：已被工作区里**其它**工程持有的 tab 绝不并入 —— 那是跨工程污染的内存形态
    ///     （同一页对象进两个工程 ⇒ 打开同一份内容、删除互相影响）。这类 tab 保留在
    ///     OpenTabs 里供查看，但不改变归属；下次它自己工程保存时自然落回自己家。
    /// </summary>
    private void SyncOpenTabsIntoActiveProject()
    {
        if (ActiveProject == null) return;
        foreach (var tab in OpenTabs)
        {
            if (ActiveProject.Pages.Contains(tab)) continue;
            var owner = WorkspaceProjects.FirstOrDefault(p => !ReferenceEquals(p, ActiveProject) && p.Pages.Contains(tab));
            if (owner != null)
            {
                DiagLog($"[SaveSync] 跳过他工程页 '{tab.Title}'（归属 {owner.ProjectName}），不并入 {ActiveProject.ProjectName}");
                continue;
            }
            ActiveProject.Pages.Add(tab);
        }
    }

    /// <summary>
    /// 快捷存盘方法：把 OpenTabs（当前活跃项目）回写进 ActiveProject.Pages 后整份序列化落盘。
    /// ★ 注意：本方法只做「内存对象 → 磁盘」的持久化，不负责把 WebView 画布的最新图元
    ///   刷回 Tab（那是 FlushActiveCanvasToTabAsync 的职责）。调用方若需要保存画布上
    ///   尚未导出的改动，必须先 await FlushActiveCanvasToTabAsync() 再调本方法。
    /// </summary>
    public void SaveCurrentWorkspaceToDisk()
    {
        // 同步把当前正在编辑的 Tab 内容回写到 ActiveProject
        //   ★ 合并而非清空重填：若 OpenTabs 已被全部关闭（空），清空重填会把
        //     ActiveProject.Pages 抹成 0 页，导致后续保存出空项目。
        //   ★ 归属守卫见 SyncOpenTabsIntoActiveProject：他工程的页绝不并进来。
        SyncOpenTabsIntoActiveProject();
        ProjectWorkspaceService.SaveWorkspace(WorkspaceProjects);

        // ★ 2026-10-28：开关运行态（分闸/按压/热继）随工程一起持久化到
        //   <工程名>/runtime-state.json。这里 fire-and-forget 是因为它是纯异步 IO、
        //   失败不影响工作区保存；调用方不依赖它的完成。
        _ = PullRuntimeStateFromCanvasAsync();
    }

    /// <summary>
    /// ★ 把当前画布的最新图元通过 exportDiagram 刷回 CurrentTab.JsonContent。
    ///   修复「关闭项目 / 切换项目丢改动」的关键一步：画布改动只有主动导出才进内存。
    ///   安全：导出的 JSON 非法（空串 / "{}" / 裸数组等非对象）时不清空已有内容，防止误刷白。
    /// </summary>
    private async Task FlushActiveCanvasToTabAsync()
    {
        if (_currentTab == null) return;
        try
        {
            // ★ 优先用同步拉取（不依赖回调），回调可能在窗口关闭时失效
            var latest = await RequestExportJsonSyncAsync();
            DiagLog($"[Flush] tab='{_currentTab.Title}' len={latest?.Length ?? -1} valid={IsValidDiagramExport(latest)}");
            if (IsValidDiagramExport(latest))
            {
                _currentTab.JsonContent = latest;
                _currentTab.Metadata.UpdateTime = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss");
                _currentTab.IsDirty = false;
            }
        }
        catch (Exception ex)
        {
            DiagLog($"[Flush] 异常: {ex.Message}");
        }
    }

    /// <summary>
    /// ★ 关闭/退出前的完整落盘：先把当前画布最新图元导出回写 Tab.JsonContent，
    ///   再把 OpenTabs 同步进 ActiveProject.Pages，最后序列化整个工作区到磁盘。
    ///   这是「画图 → 直接关窗口 → 改动不丢」的关键兜底。
    /// </summary>
    public async Task SaveWorkspaceWithCanvasFlushAsync()
    {
        DiagLog($"[SaveWorkspace] 入口 currentTab='{_currentTab?.Title}' openTabs={OpenTabs.Count} activeProj='{ActiveProject?.ProjectName}' pages={ActiveProject?.Pages.Count}");
        // 1. 把当前画布内容刷回 _currentTab（若有正在编辑的页）
        await FlushActiveCanvasToTabAsync();

        // 2. 把 OpenTabs 合并进 ActiveProject.Pages（★ 合并，不清空重填 ——
        //    OpenTabs 为空时清空重填会把 Pages 抹成 0 页，保存出空项目；
        //    ★ 归属守卫：他工程的页不并进来，见 SyncOpenTabsIntoActiveProject）
        SyncOpenTabsIntoActiveProject();

        // 3. 整份序列化落盘
        ProjectWorkspaceService.SaveWorkspace(WorkspaceProjects);
    }

    /// <summary>
    /// ★ 清空画布：关闭项目 / 无任何 Tab 时调用，防止旧图元残留在 WebView 上
    ///   形成「没有 Tab 的孤儿图纸」。
    /// </summary>
    private async Task ClearCanvasAsync()
    {
        if (!IsCanvasReady) return;
        try
        {
            await RunScriptAsync("window.loadDiagram({\"cells\":[]});");
        }
        catch (Exception ex)
        {
            LogService.Instance.AddLog("ElectricalDesignView", $"清空画布失败: {ex.Message}", "warning");
        }
    }

    /// <summary>
    /// ★ 校验前端导出的图元 JSON 是否可用：必须是 JSON 对象（X6 graph.toJSON 产物，
    ///   正常形如 {"cells":[...]}）。裸数组（"[]"）、空串、"{}" 一律视为无效 —— 修复杂
    ///   数据（workspace.json 里曾出现 JsonContent="[]"）被当成有效内容持久化、
    ///   重开时画布加载不出来的问题。
    /// </summary>
    private static bool IsValidDiagramExport(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return false;
        var trimmed = json.Trim();
        if (trimmed == "{}" || trimmed == "[]") return false;
        try
        {
            using var doc = System.Text.Json.JsonDocument.Parse(trimmed);
            return doc.RootElement.ValueKind == System.Text.Json.JsonValueKind.Object;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// ★ 新 Tab 统一登记口：OpenTabs 与 ActiveProject.Pages 必须同时挂，
    ///   否则这张图纸就是「孤儿」—— 不进项目树、关闭/切换项目时不随项目落盘。
    ///   （右键新建页 / Ribbon 新建 / 系统图 / 封面 / 目录 / 粘贴 等所有入口都走这里）
    /// </summary>
    private void RegisterTabToActiveProject(DiagramTabItem tab, int? insertIndex = null)
    {
        if (!OpenTabs.Contains(tab))
        {
            if (insertIndex.HasValue && insertIndex.Value >= 0 && insertIndex.Value <= OpenTabs.Count)
                OpenTabs.Insert(insertIndex.Value, tab);
            else
                OpenTabs.Add(tab);
        }

        if (ActiveProject == null)
        {
            var defProj = new ElectricalProjectModel { ProjectName = CurrentProjectTitle ?? "新建项目" };
            WorkspaceProjects.Add(defProj);
            ActiveProject = defProj;
            CurrentProjectTitle = defProj.ProjectName;
        }

        // ★★ 2026-10-25 归属守卫（工程交叉污染根治）：
        //   同一 DiagramTabItem 实例若已被工作区里**另一个**工程持有，绝不挂进当前
        //   ActiveProject —— 那会让"同一页出现在两个工程下、打开是同一份内容、
        //   删除互相影响"（用户 10-25 实测）。正确做法是把活跃项目切到归属工程，
        //   与工程树双击路径（ExecuteOpenTreePageAsync）既有语义一致。
        //   仍归本工程 / 无归属（新建页）时行为不变。
        if (!ActiveProject.Pages.Contains(tab))
        {
            var owner = WorkspaceProjects.FirstOrDefault(p => p.Pages.Contains(tab));
            if (owner != null && !ReferenceEquals(owner, ActiveProject))
            {
                ActiveProject = owner;
                CurrentProjectTitle = owner.ProjectName;
                DiagLog($"[RegisterTab] 页 '{tab.Title}' 归属工程 '{owner.ProjectName}'，活跃项目随之切换（防跨工程污染）");
            }
        }
        if (!ActiveProject.Pages.Contains(tab))
        {
            ActiveProject.Pages.Add(tab);
        }
    }
    /// <summary>
    ///  核心实现：项目(J) ➔ 打开... (O)：打开本地已有的外部工程项目文件 
    /// </summary>
    private async Task ExecuteOpenProjectFileAsync()
    {
        if (!IsCanvasReady) return;

        var dialog = new OpenFileDialog
        {
            Filter = "电气工程项目包 (*.elecproj;*.json)|*.elecproj;*.json|所有文件 (*.*)|*.*",
            Title = "选择要打开的电气工程项目文件"
        };

        if (dialog.ShowDialog() != true) return;

            var filePath = dialog.FileName;
            var projName = Path.GetFileNameWithoutExtension(filePath);
            StatusText = $"正在加载工程项目 [{projName}]...";

            try
            {
                var rawJson = await File.ReadAllTextAsync(filePath);

                // ★ 2026-10-25 收敛到 ImportProjectJsonAsync 单一入口：
                //   原实现在此重复解析（且 TryGetProperty("pages") 大小写敏感 —— 真正的
                //   .elecproj 是 PascalCase "Pages"，会掉进"单图兜底"把整份工程 JSON 当成
                //   一张图的 JsonContent），并且 WorkspaceProjects.Add 前**不查重**，
                //   同一文件打开两次就是两个同名工程实例（树上同页两份、各存各的）。
                //   统一入口后：模式 A/B/C 分发 / 同名同路径查重 / 页 Id 去重 / 立即落盘
                //   全部继承（详见 ImportProjectJsonAsync）。
                var result = await ImportProjectJsonAsync(rawJson, projName, filePath);
                if (!result.Ok)
                {
                    StatusText = result.Message;
                    LogService.Instance.AddLog("ElectricalDesignView", $"打开工程失败: {result.Message}", "error");
                    MessageBox.Show(result.Message, "打开工程", MessageBoxButton.OK, MessageBoxImage.Error);
                }
            }
        catch (Exception ex)
        {
            LogService.Instance.AddLog("ElectricalDesignView", $"打开工程失败: {ex.Message}", "error");
            MessageBox.Show($"打开工程发生错误: {ex.Message}", "错误", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }
    /// <summary>
    /// 项目(J) ➔ 关闭 (C)
    /// ★ 关闭语义：从项目树移除 + 数据独立持久化保留（写成 *.elecproj 文件），
    ///   之后用「打开项目」重新加载该文件即可恢复。
    ///   绝不物理删除数据 —— 关闭前先刷画布 + 把项目单独落盘成项目文件，再移除。
    /// </summary>
    private async void ExecuteCloseProject(ElectricalProjectModel? project)
    {
        var projToClose = project ?? ActiveProject;
        if (projToClose == null) return;
        DiagLog($"[CloseProject] 入口 proj='{projToClose.ProjectName}' activeProj='{ActiveProject?.ProjectName}' isActive={ActiveProject == projToClose} currentTab='{_currentTab?.Title}'");

        // ★ 内置演示项目的关闭文案不同：它是归档，不是"导出成项目文件后移除"
        var closeConfirmText = projToClose.IsBuiltIn
            ? $"确定要关闭内置演示项目 [{projToClose.ProjectName}] 吗？\n\n" +
              "（内置项目「关闭」= 归档：数据完整保留在工作区，右键该节点选择「重新打开」即可恢复。\n" +
              "  内置演示项目不可删除 —— 它始终随工作区存在。）"
            : $"确定要关闭项目 [{projToClose.ProjectName}] 吗？\n\n（项目数据将保存为项目文件，之后可用「打开项目」重新加载）";

        if (MessageBox.Show(closeConfirmText, "提示",
                            MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
            return;

        // ★ 关键 1：若被关项目正是当前活跃项目，先把它画布上的最新图元刷回内存里的 Tab
        if (ActiveProject == projToClose)
        {
            await FlushActiveCanvasToTabAsync();
        }

        // ★ 关键 2：把 OpenTabs 合并进 projToClose.Pages（★ 合并，不是清空重填！）
        //   若用户先关闭了全部 Tab（OpenTabs 为空），清空重填会把 Pages 清成 0 页，
        //   保存出空项目 —— 打开时报「未包含合法的电气工程图纸数据」。
        //   ★ 归属守卫（2026-10-25）：走 SyncOpenTabsIntoActiveProject，他工程的页不并进来。
        if (ActiveProject == projToClose)
        {
            SyncOpenTabsIntoActiveProject();
        }

        // ★★ 内置演示项目：关闭 = 归档（IsClosed=true），**绝不从工作区移除**。
        //   普通分支会走 `SaveProjectFile + WorkspaceProjects.Remove` —— 那会把内置项目永久删掉，
        //   直接违背「内置项目无法删除」。归档后树上显示灰色 📦 节点，右键「重新打开」即恢复。
        if (projToClose.IsBuiltIn)
        {
            projToClose.IsClosed = true;

            // ★ 同时落一份独立快照（<exe>/ElectricalProjects/<项目名>.elecproj）。
            //   DemoProjectService.EnsureSeeded 的第 2 优先级就是从这份快照恢复。
            //   若这里不写，那条恢复路径永远是死的：工作区文件一旦被清空/损坏，
            //   演示工程会退回"随程序发布的原始模板"，把用户对它的全部修改悄悄丢掉。
            ProjectWorkspaceService.SaveProjectFile(projToClose);

            if (ActiveProject == projToClose)
            {
                // ★ 先把 _currentTab 置空（切断悬空引用），再切到其它未关闭项目 / 清空画布
                _currentTab = null;
                RaisePropertyChanged(nameof(CurrentTab));

                var nextOpen = WorkspaceProjects.FirstOrDefault(p => !p.IsClosed && p != projToClose);
                OpenTabs.Clear();
                if (nextOpen != null)
                {
                    ActiveProject = nextOpen;
                    CurrentProjectTitle = nextOpen.ProjectName;
                    foreach (var p in nextOpen.Pages) OpenTabs.Add(p);
                    if (OpenTabs.Count > 0) _ = SwitchToTabSafelyAsync(OpenTabs[0]);
                }
                else
                {
                    ActiveProject = null;
                    await ClearCanvasAsync();
                }
            }

            RefreshProjectTree();
            SaveCurrentWorkspaceToDisk();
            StatusText = "已关闭内置演示项目（内置项目不可删除；右键该节点「重新打开」即可恢复）";
            LogService.Instance.AddLog("ElectricalDesignView", StatusText, "notice");
            return;
        }

        // ★ 关键 3：把项目单独持久化成项目文件夹（数据完整保留），再从工作区移除。
        //   ★ 每项目独立文件夹模型：文件夹整体归档到 _closed\（扫描时不可见），
        //     数据不丢，「打开项目」选原文件即可找回。
        ProjectWorkspaceService.SaveProjectFile(projToClose);
        ProjectWorkspaceService.ArchiveProjectFolder(projToClose.ProjectName);
        WorkspaceProjects.Remove(projToClose);

        if (ActiveProject == projToClose)
        {
            // ★ 关键 3.5：先把 _currentTab 置空，杜绝「悬空引用」。
            //   否则后续 SwitchToTabSafelyAsync 会把已被清空的画布再导出，
            //   用 {"cells":[]} 覆盖掉刚才 flush 好的真实图元（日志实锤：Flush len=16433 后紧跟 SwitchOut len=12）。
            _currentTab = null;
            RaisePropertyChanged(nameof(CurrentTab));

            // 切换到下一个项目（若有），否则清空画布
            var next = WorkspaceProjects.FirstOrDefault();
            OpenTabs.Clear();
            if (next != null)
            {
                ActiveProject = next;
                CurrentProjectTitle = next.ProjectName;
                foreach (var p in next.Pages) OpenTabs.Add(p);
                if (OpenTabs.Count > 0) _ = SwitchToTabSafelyAsync(OpenTabs[0]);
            }
            else
            {
                ActiveProject = null;
                // ★ 所有工程都关了 → 显式清空画布，防止旧图元残留成「没有 Tab 的孤儿图纸」
                await ClearCanvasAsync();
            }
        }

        RefreshProjectTree();
        SaveCurrentWorkspaceToDisk();
        StatusText = $"已关闭工程项目: {projToClose.ProjectName}（数据已保存为项目文件，可重新打开）";
        LogService.Instance.AddLog("ElectricalDesignView", StatusText, "notice");
    }

    /// <summary>
    /// ★ 重新打开已关闭的项目：IsClosed=false → 铺 Tab → 激活 → 落盘。
    ///   配合树上的灰色「（已关闭）」节点使用。
    /// </summary>
    private async Task ExecuteReopenProjectAsync(ProjectTreeNode? node)
    {
        var proj = WorkspaceProjects.FirstOrDefault(p =>
            node != null && p.ProjectName == node.Name);
        if (proj == null || !proj.IsClosed) return;

        proj.IsClosed = false;
        ActiveProject = proj;
        CurrentProjectTitle = proj.ProjectName;

        // ★ 防护：切换项目前先置空 _currentTab，避免旧页悬空引用在 SwitchOut 里
        //   用空画布覆盖掉已保存的真实图元。
        _currentTab = null;
        RaisePropertyChanged(nameof(CurrentTab));

        OpenTabs.Clear();
        foreach (var p in proj.Pages) OpenTabs.Add(p);

        RefreshProjectTree();
        SaveCurrentWorkspaceToDisk();

        if (OpenTabs.Count > 0)
        {
            await SwitchToTabSafelyAsync(OpenTabs[0]);
        }
        StatusText = $"已重新打开项目: {proj.ProjectName} (共 {proj.Pages.Count} 页图纸)";
        LogService.Instance.AddLog("ElectricalDesignView", StatusText, "success");
    }

    /// <summary>
    /// 核心算法：EPLAN 标准批量重排页号 (支持结构相关独立计数)
    /// </summary>
    private void ExecuteRenumberPages(ProjectTreeNode? node)
    {
        // ★ 非模态 Prism Show（禁 ShowDialog：模态嵌套消息循环会阻断 WebView2 通信，
        //   1~2 分钟后 EmbeddedBrowserWebView.dll 看门狗杀进程）
        _dialogService.Show("RenumberPagesDialog", new DialogParameters(), r =>
        {
            if (r.Result != ButtonResult.OK) return;
            if (r.Parameters.GetValue<RenumberOptions?>("Options") is not { } opt) return;
            ApplyRenumberPages(node, opt);
        });
    }

    /// <summary>给页编号弹窗确定后的实际编号动作。</summary>
    private void ApplyRenumberPages(ProjectTreeNode? node, RenumberOptions opt)
    {
        var tabsToProcess = new List<DiagramTabItem>();

        // 1. 判断作用范围：整个项目 vs 当前选中的结构分支
        if (opt.ApplyToEntireProject || node == null || node.NodeType == "Project")
        {
            tabsToProcess = OpenTabs.ToList();
        }
        else
        {
            // 仅对当前节点及其子孙节点包含的页面生效
            tabsToProcess = CollectPagesUnderNode(node);
        }

        if (tabsToProcess.Count == 0) return;

        // 2.  核心编号算法
        if (opt.StructureRelated)
        {
            // 模式 A：结构相关编号 (每个高层 = 和位置 + 内部独立从起始号 1 开始！)
            var groups = tabsToProcess.GroupBy(t => $"{t.HigherLevel}+{t.Location}");
            foreach (var grp in groups)
            {
                int currentNumber = opt.StartNumber;
                foreach (var page in grp.OrderBy(p => p.PageIndex))
                {
                    page.PageIndex = currentNumber;
                    if (!opt.KeepText)
                    {
                        page.Title = $"页 {currentNumber}";
                    }
                    currentNumber += opt.Step;
                }
            }
        }
        else
        {
            // 模式 B：全局流水号从头排到底
            int currentNumber = opt.StartNumber;
            foreach (var page in tabsToProcess.OrderBy(p => p.PageIndex))
            {
                page.PageIndex = currentNumber;
                if (!opt.KeepText)
                {
                    page.Title = $"页 {currentNumber}";
                }
                currentNumber += opt.Step;
            }
        }

        // 3. 刷新左侧树结构和标题栏
        RefreshProjectTree();
        RaisePropertyChanged(nameof(CurrentTab));

        StatusText = $"给页编号完成！已自动为 {tabsToProcess.Count} 张图纸重新编排页号！";
        LogService.Instance.AddLog("ElectricalDesignView", StatusText, "success");
    }

    /// <summary>
    /// 递归收集某个节点下的所有图纸对象
    /// </summary>
    private List<DiagramTabItem> CollectPagesUnderNode(ProjectTreeNode node)
    {
        var list = new List<DiagramTabItem>();
        if (node.TargetPage != null) list.Add(node.TargetPage);

        foreach (var child in node.Children)
        {
            list.AddRange(CollectPagesUnderNode(child));
        }

        return list;
    }

    // ==================== 页面剪贴板操作 ====================

    /// <summary>
    /// 复制图纸进剪贴板（深拷贝 + 记住来源工程，支持随后粘到**任意**工程）。
    /// </summary>
    private void ExecuteCopyPage(ProjectTreeNode? node)
    {
        if (node?.TargetPage == null) return;
        var sourceProject = PageClipboardService.ResolveOwnerProject(node, WorkspaceProjects);
        _pageClipboard = new PageClipboardItem
        {
            Page = PageClipboardService.CloneForPaste(node.TargetPage),
            SourceProjectName = sourceProject?.ProjectName ?? ActiveProject?.ProjectName ?? "未知工程",
            SourcePageId = node.TargetPage.Id,
            IsCut = false,
            CopiedAt = DateTime.Now,
        };
        NotifyPageClipboardChanged();
        StatusText = $"已复制图纸《{node.TargetPage.Title}》（来自 {_pageClipboard.SourceProjectName}）—— 到目标工程节点右键「粘贴图纸」";
    }

    /// <summary>剪切图纸：复制进剪贴板并标记为剪切，粘贴成功后移除原页。</summary>
    private void ExecuteCutPage(ProjectTreeNode? node)
    {
        if (node?.TargetPage == null) return;
        var sourceProject = PageClipboardService.ResolveOwnerProject(node, WorkspaceProjects);
        _pageClipboard = new PageClipboardItem
        {
            Page = PageClipboardService.CloneForPaste(node.TargetPage),
            SourceProjectName = sourceProject?.ProjectName ?? ActiveProject?.ProjectName ?? "未知工程",
            SourcePageId = node.TargetPage.Id,
            IsCut = true,
            CopiedAt = DateTime.Now,
        };
        NotifyPageClipboardChanged();
        StatusText = $"已剪切图纸《{node.TargetPage.Title}》（粘贴后将移除原页）";
    }

    /// <summary>
    /// 粘贴图纸到**节点所属工程**（跨工程粘贴的核心：目标工程由树节点解析，
    /// 不再是"当前活跃工程"）。粘贴成功后活跃工程切换到目标工程并立即落盘。
    /// </summary>
    private async Task ExecutePastePageAsync(ProjectTreeNode? node)
    {
        if (_pageClipboard == null) return;

        await SaveActiveTabStateAsync();

        // 1. 目标工程：节点归属工程优先，解析不到才回落活跃工程
        var targetProject = PageClipboardService.ResolveOwnerProject(node, WorkspaceProjects) ?? ActiveProject;
        if (targetProject == null)
        {
            StatusText = "粘贴失败：找不到目标工程（请确认工程树节点归属）。";
            return;
        }

        // 2. 深拷贝 + 修一下瞬态字段
        var newPage = PageClipboardService.CloneForPaste(_pageClipboard.Page);

        // 3. 标题：目标工程已有同名页才加"_副本"（跨工程粘贴保持原标题才有意义）
        var title = newPage.Title;
        if (PageClipboardService.HasSameTitle(targetProject, title))
            title = $"{title}_副本";
        newPage.Title = title;
        if (newPage.Metadata != null) newPage.Metadata.Title = title;

        // 4. 结构标识符：粘到分组节点上就沿用该分组的代码；粘到工程根/页节点保留源页代码
        //    （用户页面的代码本就可以是 StructureManager 之外的自定义值，树能正常分组，
        //     这里不做"校正"—— 避免把合法数据改坏，与加载自愈的同一条哲学）
        if (node != null && node.NodeType is "HigherLevel" or "Location" or "DocType" && !string.IsNullOrWhiteSpace(node.Name))
        {
            switch (node.NodeType)
            {
                case "HigherLevel": newPage.HigherLevel = node.Name; break;
                case "Location": newPage.Location = node.Name; break;
                case "DocType": newPage.DocType = node.Name; break;
            }
        }

        // 5. 页码不冲突优先保留，否则目标工程最大页码 +1
        newPage.PageIndex = PageClipboardService.ResolvePageIndex(targetProject, newPage.PageIndex);

        // 6. 剪切语义：粘贴成功后移除原页（从它真实的归属工程里移除）
        if (_pageClipboard.IsCut)
        {
            var srcProj = WorkspaceProjects.FirstOrDefault(p =>
                p.Pages.Any(pg => pg.Id == _pageClipboard.SourcePageId));
            var srcPage = srcProj?.Pages.FirstOrDefault(pg => pg.Id == _pageClipboard.SourcePageId);
            if (srcProj != null && srcPage != null)
            {
                srcProj.Pages.Remove(srcPage);
                if (OpenTabs.Contains(srcPage)) OpenTabs.Remove(srcPage);
            }
            _pageClipboard = null;
            NotifyPageClipboardChanged();
        }

        // 7. 挂进**目标工程**并切活跃工程（保证树立即可见、后续保存写对文件夹）
        if (!ReferenceEquals(ActiveProject, targetProject))
        {
            ActiveProject = targetProject;
            CurrentProjectTitle = targetProject.ProjectName;
        }
        if (!targetProject.Pages.Contains(newPage))
            targetProject.Pages.Add(newPage);
        if (!OpenTabs.Contains(newPage))
            OpenTabs.Add(newPage);

        RefreshProjectTree();
        // ★ 必须落盘：原实现只刷树不保存，重启即丢（2026-10-25 修）
        SaveCurrentWorkspaceToDisk();
        await SwitchToTabSafelyAsync(newPage);

        StatusText = $"已粘贴《{newPage.Title}》到工程 [{targetProject.ProjectName}]（{newPage.FullPagePath}）";
    }

    private void ExecuteRenamePage(ProjectTreeNode? node)
    {
        if (node?.TargetPage == null) return;

        var parameters = new DialogParameters
        {
            { "OldName", node.TargetPage.Title },
            { "Title", "重命名页" }
        };

        // ★ Prism 非模态 Show——原 dlg.ShowDialog() 模态循环会阻断 WebView2 通信触发看门狗杀进程。
        _dialogService.Show("RenameProjectDialog", parameters, r =>
        {
            if (r.Result != ButtonResult.OK) return;
            var newName = r.Parameters.GetValue<string>("NewProjectName");

            node.TargetPage.Title = newName;
            RefreshProjectTree();
            StatusText = $"已重命名页为: {newName}";
        });
    }

    /// <summary>
    /// 打开项目属性对话框。
    /// ★ Prism 非模态 Show——原 dialog.ShowDialog() 模态循环会阻断 WebView2 通信触发看门狗杀进程。
    /// </summary>
    private void ExecuteOpenProjectProperties()
    {
        var projectPath = CurrentTab?.FilePath ?? @"C:\Users\Public\EPLAN\Data\项目\Company name\预处理小型化";
        var parameters = new DialogParameters
        {
            { "ProjectTitle", CurrentProjectTitle },
            { "ProjectPath", projectPath },
            { "Tabs", OpenTabs }
        };

        _dialogService.Show("ProjectPropertiesDialog", parameters, r =>
        {
            if (r.Result != ButtonResult.OK) return;
            var newName = r.Parameters.GetValue<string>("CurrentProjectName");

            // 同步更新项目名称
            if (!string.Equals(CurrentProjectTitle, newName, StringComparison.Ordinal))
            {
                DiagLog($"[RenameProject] 旧名='{CurrentProjectTitle}' 新名='{newName}' activeProj='{ActiveProject?.ProjectName}' workspaces={WorkspaceProjects.Count} openTabs={OpenTabs.Count}");
                CurrentProjectTitle = newName;

                // ★ 同步更新项目模型的真源：项目树根节点、落盘序列化都以 ProjectName 为准，
                //   只改 CurrentProjectTitle（界面标题文本）会导致重命名「看似失败」。
                if (ActiveProject != null)
                {
                    var oldName = ActiveProject.ProjectName;
                    ActiveProject.ProjectName = newName;

                    // ★ 每项目独立文件夹：旧文件夹整体迁移到新名（内部 .elecproj/.json 同步改名），
                    //   否则磁盘上会留下旧名文件夹，下次启动扫描出一个"幽灵项目"。
                    ProjectWorkspaceService.RenameProjectFolder(oldName, newName);
                }

                // 刷新左侧 EPLAN 项目页导航树根节点显示
                RefreshProjectTree();
                SaveCurrentWorkspaceToDisk();

                StatusText = $"项目已重命名为: {CurrentProjectTitle}";
                LogService.Instance.AddLog("ElectricalDesignView", StatusText, "success");
            }
        });
    }

    // ★ 项目树单击/双击仲裁状态：系统双击判定窗口内的「同一节点第二次点击」视为双击。
    //   之所以用时间戳而不是 WPF 的 e.ClickCount —— XAML 走 InvokeCommandAction，
    //   拿不到 MouseButtonEventArgs，无法把 ClickCount 传进 VM。
    private const int TreeDoubleClickWindowMs = 500;
    private ProjectTreeNode? _treeLastClickNode;
    private DateTime _treeLastClickAt = DateTime.MinValue;

    /// <summary>
    /// 左上「项目结构树」节点的单击 / 双击仲裁（XAML 只挂一个 MouseLeftButtonUp 触发器）：
    ///   双击 → 打开图纸（未打开则挂进 Tab 栏并载入；已打开则激活）
    ///   单击 → 仅当该图纸已经在 Tab 栏里时切换过去（不新开、不重载，避免误触开出一堆空白 Tab）
    /// </summary>
    private async Task ExecuteTreePageClickAsync(ProjectTreeNode? node)
    {
        if (node == null) return;

        // 已关闭的项目归档节点：只提示
        if (node.NodeType == "ClosedProject")
        {
            StatusText = $"项目 [{node.Name}] 已关闭，请右键该节点选择「重新打开」。";
            return;
        }

        var now = DateTime.Now;
        bool isDoubleClick = ReferenceEquals(_treeLastClickNode, node)
            && (now - _treeLastClickAt).TotalMilliseconds <= TreeDoubleClickWindowMs;

        _treeLastClickNode = node;
        _treeLastClickAt = now;

        // 双击 → 打开图纸
        if (isDoubleClick)
        {
            _treeLastClickNode = null;                 // 消费掉，防「三击」被误判成第二次双击
            _treeLastClickAt = DateTime.MinValue;
            await ExecuteOpenTreePageAsync(node);
            return;
        }

        // 单击 → 已打开的图纸才切换
        if (node.TargetPage != null && OpenTabs.Contains(node.TargetPage))
        {
            await SwitchToTabSafelyAsync(node.TargetPage);
            StatusText = $"当前已聚焦图纸: {node.TargetPage.FullPagePath} ({node.TargetPage.Title})";
        }
        else if (node.TargetPage != null)
        {
            StatusText = $"图纸 [{node.TargetPage.Title}] 尚未打开，双击该节点即可打开。";
        }
    }

    private async Task ExecuteOpenTreePageAsync(ProjectTreeNode? node)
    {
        // ★ 已关闭的项目节点（灰色归档）没有图纸，提示重新打开
        if (node?.NodeType == "ClosedProject")
        {
            StatusText = $"项目 [{node.Name}] 已关闭，请右键该节点选择「重新打开」。";
            return;
        }

        if (node?.TargetPage != null)
        {
            // ★ 若该图纸不在 Tab 栏（如 Tab 被全部关闭后重新打开），先挂回 OpenTabs，
            //   否则画布加载了内容但 Tab 栏是空的（图纸「隐形」）。
            if (!OpenTabs.Contains(node.TargetPage))
            {
                // 确保活跃项目就是该图纸所属项目（可能用户先切换/关闭了项目）
                var ownerProj = WorkspaceProjects.FirstOrDefault(p => p.Pages.Contains(node.TargetPage));
                // ★★ 2026-11-13 修「双击打开图纸，项目树跳动 + 滚动条自己滚」根因之二：
                //   树上的页节点是由 **proj.Pages** 生成的 ⇒ 只要 ownerProj 非空，
                //   这个页节点**早就在树上**，RegisterTabToActiveProject 只是把它挂回 Tab 栏
                //   （只动 OpenTabs，不动 Pages）。旧实现无条件 RefreshProjectTree()：
                //   整树 Clear + 重建 ⇒ 展开态回落 + ScrollViewer.Extent 先塌陷再重建（offset 被夹到 0）
                //   ⇒ 视觉跳动 + 滚动条乱跳。现在只有"真的新挂进工程 Pages"才需要重建。
                bool pageAlreadyOnTree = ownerProj != null;
                if (ownerProj != null && !ReferenceEquals(ActiveProject, ownerProj))
                {
                    ActiveProject = ownerProj;
                    CurrentProjectTitle = ownerProj.ProjectName;
                }
                RegisterTabToActiveProject(node.TargetPage);
                if (!pageAlreadyOnTree) RefreshProjectTree();
            }
            // 瞬间无缝切换到该图纸
            await SwitchToTabSafelyAsync(node.TargetPage);
            StatusText = $"当前已聚焦图纸: {node.TargetPage.FullPagePath} ({node.TargetPage.Title})";
        }
    }


    /// <summary>
    /// 打开页属性：支持单页，也支持对高层代号(=)、位置代号(+)、文档类型(&amp;)层级直接查看/编辑下属页属性！
    /// ★ Prism 非模态 Show——原 dlg.ShowDialog() 模态循环会阻断 WebView2 通信触发看门狗杀进程。
    /// </summary>
    private void ExecuteOpenPageProperties(ProjectTreeNode? node)
    {
        if (node == null || node.NodeType == "Project") return;

        // 1. 递归收集该节点下属的所有真实图纸页
        var pagesUnderNode = CollectPagesUnderNode(node);

        if (pagesUnderNode.Count == 0)
        {
            MessageBox.Show("该节点下尚未创建任何图纸页！", "提示", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        // 2. 传递整组页面集合，由聚合引擎全自动按 6 大规则算好展现！
        var parameters = new DialogParameters
        {
            { "Pages", pagesUnderNode },
            { "IsNewPage", false }
        };

        _dialogService.Show("PagePropertiesDialog", parameters, r =>
        {
            if (r.Result != ButtonResult.OK) return;

            // ★ 单页且正好是当前正在编辑的页时，若在「表格名称」里换了工程表单，立刻重落一次
            //   （非当前页绝不能动 —— insertTableForm 作用在"当前画布"上）
            if (pagesUnderNode.Count == 1 && ReferenceEquals(pagesUnderNode[0], CurrentTab))
            {
                _ = ApplyTableFormToActiveTabAsync(pagesUnderNode[0]);
            }
            RefreshProjectTree();
            RaisePropertyChanged(nameof(CurrentTab));
        });
    }

    /// <summary>
    /// 辅助算法：递归向下查找某节点下的第一个图纸页
    /// </summary>
    private DiagramTabItem? FindFirstPageUnderNode(ProjectTreeNode node)
    {
        if (node.TargetPage != null) return node.TargetPage;

        foreach (var child in node.Children)
        {
            var found = FindFirstPageUnderNode(child);
            if (found != null) return found;
        }

        return null;
    }


    /// <summary>
    /// 任意树节点 (项目/高层/位置/文档类型/页) 右键全部支持【新建页】并自动继承结构！
    /// </summary>
    private async Task ExecuteNewPageFromTreeAsync(ProjectTreeNode? node)
    {
        // ★ 已关闭的项目节点：不允许在其下新建页
        if (node?.NodeType == "ClosedProject")
        {
            StatusText = $"项目 [{node.Name}] 已关闭，请先右键「重新打开」再新建图纸。";
            return;
        }

        // 智能提取右键节点所处的上下文
        string hLevel = "";
        string loc = "";
        string docType = "";

        if (node != null)
        {
            switch (node.NodeType)
            {
                case "HigherLevel":
                    hLevel = node.Name;
                    break;
                case "Location":
                    loc = node.Name;
                    hLevel = node.Parent?.Name ?? "1";
                    break;
                case "DocType":
                    docType = node.Name;
                    loc = node.Parent?.Name ?? "";
                    hLevel = node.Parent?.Parent?.Name ?? "";
                    break;
                case "Page":
                    hLevel = node.TargetPage?.HigherLevel ?? "";
                    loc = node.TargetPage?.Location ?? "";
                    docType = node.TargetPage?.DocType ?? "EFS1";
                    break;
                case "Project":
                default:
                    hLevel = "1";
                    loc = "1";
                    docType = "EFS1";
                    break;
            }
        }

        int nextIdx = OpenTabs.Count + 1;
        var newTab = new DiagramTabItem
        {
            Title = $"{docType} 新图纸",
            HigherLevel = hLevel,
            Location = loc,
            DocType = docType,
            PageIndex = nextIdx
        };

        // 弹出完全按定义结构装配的新建页向导
        // ★ Prism 非模态 Show——原 dlg.ShowDialog() 模态循环会阻断 WebView2 通信触发看门狗杀进程。
        var parameters = new DialogParameters
        {
            { "Pages", new List<DiagramTabItem> { newTab } },
            { "IsNewPage", true }
        };

        _dialogService.Show("PagePropertiesDialog", parameters, r =>
        {
            if (r.Result != ButtonResult.OK) return;

            // ★ 工程表单（EPLAN *.f26）：把「表格名称」下拉的选定值带到新页
            newTab.TableFormName = r.Parameters.GetValue<string>("SelectedTableForm") ?? "";
            newTab.TableFormFile = r.Parameters.GetValue<string>("SelectedTableFormFile") ?? "";
            // ★ 图框：把「图框名称」下拉的选定值带到新页
            var frameName = r.Parameters.GetValue<string>("SelectedFrameName") ?? "";
            newTab.FrameName = string.IsNullOrWhiteSpace(frameName) ? "A3_Landscape" : frameName;

            _ = FinalizeNewPageAsync(newTab);
        });
    }

    /// <summary>新建页确定后的收尾链：挂树、切入、落表单/图框、落盘。</summary>
    private async Task FinalizeNewPageAsync(DiagramTabItem newTab)
    {
        await SaveActiveTabStateAsync();

        // ★ 修复「右键新建图纸不出现在项目树」：必须同时挂进 ActiveProject.Pages，
        //   否则 RefreshProjectTree（以 proj.Pages 为数据源）看不到它，关闭项目也不落盘。
        RegisterTabToActiveProject(newTab);

        // 重新按结构归类刷新项目树
        RefreshProjectTree();

        // 瞬间切入新建的图纸
        await SwitchToTabSafelyAsync(newTab);

        // ★ 选中了表单 → 立刻把表单落到新页画布并暂存（否则新页是纯白纸）
        await ApplyTableFormToActiveTabAsync(newTab);

        // ★ 图框：新页默认挂载标准 A3 图框（"无图框"则跳过）——修复新建页只落表单不落图框
        if (!string.Equals(newTab.FrameName, "无图框", StringComparison.OrdinalIgnoreCase))
        {
            await InsertA3BorderFromCurrentTabAsync();
        }

        // ★ 修复「新建图纸后未落盘」：新页确定后立即把画布内容导出并持久化，
        //   否则关闭项目/应用时该页要么丢失、要么 JsonContent 停留在初始空值。
        await SaveWorkspaceWithCanvasFlushAsync();
    }

    /// <summary>
    /// 把当前页选定的工程表单（*.f26）落到画布；未选表单时什么也不做。
    ///   前端入口 window.insertTableForm(SymbolType | F26_001 | F26_001.f26 | 中文名)。
    /// </summary>
    private async Task ApplyTableFormToActiveTabAsync(DiagramTabItem? tab)
    {
        if (tab == null || !IsCanvasReady) return;
        if (string.IsNullOrWhiteSpace(tab.TableFormName)) return;

        try
        {
            var keyJson = JsonSerializer.Serialize(tab.TableFormName);
            var nodeId = await RunScriptAsync($"window.insertTableForm({keyJson});");

            if (string.IsNullOrEmpty(nodeId) || nodeId == "null")
            {
                StatusText = $"表单 {tab.TableFormFile} 落图失败（前端未找到该表单符号）";
                LogService.Instance.AddLog("ElectricalDesignView", StatusText, "error");
                return;
            }

            // ★ 落图后立刻解析占位符宏（模板里的 $(PROJECT_NAME) / $(DATE_TODAY) …）——
            //   否则新建封面页会先显示一串 $(…) 占位符，观感像"没生成完"。
            //   之后仍可随时点 Ribbon「更新报表」按最新工程状态重刷。
            await RefreshTableFormsAsync();

            await SaveActiveTabStateAsync();
            StatusText = $"已套用工程表单 {tab.TableFormFile}（{ElectricalCatalog.FindTableForm(tab.TableFormName)?.Name ?? tab.TableFormName}）";
            LogService.Instance.AddLog("ElectricalDesignView", StatusText, "success");
        }
        catch (Exception ex)
        {
            LogService.Instance.AddLog("ElectricalDesignView", $"套用工程表单异常: {ex.Message}", "error");
        }
    }

    private void ExecuteDeletePageFromTree(ProjectTreeNode? node)
    {
        if (node == null) return;

        // ★ 收集该节点下所有图纸页（结构节点递归收集其子页；页节点就是它自己）
        var pages = CollectPagesUnder(node);
        if (pages.Count == 0) return;

        var ownerProj = WorkspaceProjects.FirstOrDefault(p => p.Pages.Any(pg => pages.Contains(pg)));
        if (ownerProj == null) return;

        // ★ 删除语义：从项目 Pages 和 Tab 栏双处移除，并落盘。
        //   旧实现只 ExecuteCloseTabAsync（仅移出 OpenTabs，页仍留在项目里），
        //   且 OpenTabs.Count > 1 时才有反应 —— 导致「删除无效 / 刷新后页又回来」。
        foreach (var page in pages)
        {
            ownerProj.Pages.Remove(page);
            OpenTabs.Remove(page);
        }

        // 若删的是当前正在编辑的页，切到剩余的第一页或清空画布
        if (pages.Contains(_currentTab))
        {
            _currentTab = null;
            RaisePropertyChanged(nameof(CurrentTab));
            if (OpenTabs.Count > 0)
            {
                _ = SwitchToTabSafelyAsync(OpenTabs[0]);
            }
            else
            {
                _ = ClearCanvasAsync();
            }
        }

        RefreshProjectTree();
        SaveCurrentWorkspaceToDisk();
        StatusText = $"已删除 {pages.Count} 张图纸";
        LogService.Instance.AddLog("ElectricalDesignView", StatusText, "notice");
    }

    /// <summary>
    /// ★ 递归收集某树节点下的所有图纸页（Page 节点返回自身，结构节点收集全部子孙页）。
    /// </summary>
    private static List<DiagramTabItem> CollectPagesUnder(ProjectTreeNode node)
    {
        var result = new List<DiagramTabItem>();
        if (node.TargetPage != null)
        {
            result.Add(node.TargetPage);
            return result;
        }
        foreach (var child in node.Children)
        {
            result.AddRange(CollectPagesUnder(child));
        }
        return result;
    }


    // ═══════════════════════════════════════════════════════════════════════════
    //  ★ R10：文档图表层级 —— 与「电缆物料清单」并列的全局文档类型集合。
    //     报表/文档类图纸不参与 = 高层代号 / + 位置代号 的物理结构分组，而是像
    //     封面、目录、物料清单、电缆一样直接挂在工程根节点下，按 & 文档类型成组。
    //     端子（端子排总览 / 端子图表）与结构（结构标识符总览）属于「文档图表」，
    //     描述的是全工程对象清单而非某台设备的现场接线，故与电缆物料清单同层。
    // ═══════════════════════════════════════════════════════════════════════════
    private static readonly HashSet<string> GlobalDocumentTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        "Cover", "Contents", "BOM", "Cables", "Terminals", "Structure"
    };

    /// <summary>
    /// ★ R12：文档类型图标视觉映射 —— 每种文档类型一个专属字形 + 专属颜色。
    ///   原实现所有 & 文档类型节点共用同一个 emoji「📑」，而彩色 emoji 字形会**吞掉**
    ///   TextBlock.Foreground，导致 IconColor 完全失效 —— 于是页树里所有文档类型节点
    ///   都渲染成同一枚红色书签，跟原理图节点无从区分。
    ///   这里统一改用**文本字形**（非 emoji），Foreground 才真正生效；原理图保持红，
    ///   其余文档类型各走各的色，一眼可辨。
    /// </summary>
    private static (string Glyph, string Color) DocumentTypeVisual(string? code)
    {
        switch ((code ?? "").Trim().ToUpperInvariant())
        {
            case "COVER": return ("▤", "#A78BFA");      // 封面     紫
            case "CONTENTS": return ("☰", "#60A5FA");   // 目录     蓝
            case "BOM": return ("▦", "#F472B6");        // 物料清单 粉
            case "CABLES": return ("≋", "#34D399");     // 电缆     绿
            case "TERMINALS": return ("⊙", "#FBBF24");  // 端子     琥珀
            case "STRUCTURE": return ("⌗", "#22D3EE");  // 结构     青
            case "PLATE": return ("▣", "#4ADE80");      // 布局     浅绿
            case "TOPOLOGY": return ("◈", "#818CF8");   // 拓扑     靛
            case "EFA1": return ("▩", "#FB923C");       // PLC总览  橙
            case "EFS1": return ("&", "#F87171");       // 原理图   红（保持不变）
            case "ETH": return ("⇄", "#2DD4BF");        // 网络     蓝绿
            default: return ("&", "#EC4899");           // 其它     玫红
        }
    }

    /// <summary>
    /// ★ R11：节点悬浮提示文案 —— 明确告知该节点在页树中的「层级类型」，
    ///   而不是让用户对着 ≡ ▣ & 这些符号猜含义。
    /// </summary>
    private static string BuildNodeToolTip(string nodeType, string code, string desc)
    {
        var label = string.IsNullOrWhiteSpace(desc) ? "" : $"（{desc}）";
        return nodeType switch
        {
            "Project" => "工程根节点 · 项目 (P)",
            "ClosedProject" => "已关闭的工程 · 右键可重新打开",
            "HigherLevel" => $"高层代号  = {code}{label}",
            "Location" => $"位置代号  + {code}{label}",
            "DocType" => $"文档类型  & {code}{label}",
            "Page" => "图纸页 (P)",
            _ => nodeType
        };
    }

    /// <summary>
    /// 核心算法：自动将 OpenTabs 中的所有图纸按照 [项目 -> 高层代号(=) -> 位置代号(+) -> 文档类型(&) -> 单页] 递归组装成树！
    /// </summary>
    // ★ 2026-10-25：项目树展开状态快照（修复"打开/切换图纸把已折叠项目全部展开"）
    private HashSet<string> _projTreeExpandedKeys = new();
    private bool _projTreeHasSnapshot;

    /// <summary>
    /// 快照时刻**存在**的全部节点 key。用来区分两种「不在 expanded 集合里」：
    ///   ① 存在于 known 但没进 expanded ⇒ 用户折叠过，必须保持折叠；
    ///   ② 根本不在 known 里 ⇒ 快照之后**新增**的节点（新建页/新结构），默认展开，
    ///      否则新建完的页藏在折叠节点里，用户以为"没建成功"。
    /// </summary>
    private HashSet<string> _projTreeKnownKeys = new();

    /// <summary>树选中高亮的「程序化同步」嵌套深度（&gt;0 ⇒ 正在由代码改 IsSelected）。</summary>
    private int _treeSelectionSyncDepth;

    /// <summary>
    /// 是否正由**程序**同步项目树选中态（重建树 / 切页跟随高亮）。
    ///
    /// ★★ 2026-11-13 修用户报障「双击打开图纸，左侧项目树跳动、滚动条自己滚」：
    ///   View 的滚动守卫（<c>ScrollTreeItemVerticallyOnly</c>）会在"选中项不在视口"时主动
    ///   <c>ScrollToVerticalOffset</c> 补滚 —— 这对键盘走位/用户点击是贴心功能，
    ///   但对**程序同步**就是纯噪声：用户明明点的是树里已经看得见的节点，代码打完高亮
    ///   却把视图滚一下。所以这里暴露一个只读标志，View 在程序同步期间一律不补滚。
    ///   用计数器而非 bool：嵌套调用（RefreshProjectTree → SyncTreeNodeSelectionToActiveTab）
    ///   不会被内层提前复位。普通字段（非 DP）⇒ View 在 UI 线程直接读，无跨线程问题。
    /// </summary>
    public bool IsSyncingTreeSelection => _treeSelectionSyncDepth > 0;

    private static void CollectExpandedKeys(System.Collections.IEnumerable nodes, HashSet<string> keys,
        string parentPath = "", HashSet<string>? knownKeys = null)
    {
        foreach (dynamic n in nodes)
        {
            bool isExp = n.IsExpanded;
            // ★ Name 可为 null（HigherLevel / Location / DocType 分组键在脏数据里是 null）：
            //   原实现直接 (string)n.Name，null 会让路径变成 "P/" 这种缺段 key，
            //   与恢复端拼出来的 key 对不上 ⇒ 折叠态静默丢失（表现为刷新后整树自己展开）。
            string name = (string?)n.Name ?? "";
            string path = string.IsNullOrEmpty(parentPath) ? name : parentPath + "/" + name;
            knownKeys?.Add(path);          // 快照时刻**存在**的节点（用于区分"折叠过"与"新增的"）
            if (isExp) keys.Add(path);
            var children = n.Children as System.Collections.IEnumerable;
            if (children != null) CollectExpandedKeys(children, keys, path, knownKeys);
        }
    }

    /// <summary>
    /// ★★ 用户 2026-10-27 报障「为何多一个图标？」——
    ///   项目树的图标由 `IconGlyph` 列单独渲染，`DisplayText` **不能再带前缀符号**
    ///   （旧实现是 `≡ MC ()` + 图标列的 `≡` ⇒ 每行两个 ≡；`+`/`&` 同理）。
    ///   同时：StructureManager 里没登记描述时代号会被当成描述兜底，导致 `& EFS1 (EFS1)`
    ///   这种自我重复 ⇒ 描述为空或与代号相同则不显示括号段。
    /// </summary>
    private static string StructLabel(string? code, string? desc)
    {
        var c = (code ?? "").Trim();
        if (c.Length == 0) c = "无结构标识符";
        var d = (desc ?? "").Trim();
        if (d.Length == 0 || string.Equals(d, c, StringComparison.OrdinalIgnoreCase)) return c;
        return $"{c} ({d})";
    }

    public void RefreshProjectTree()
    {
        // 重建前快照当前展开状态（空集 = 用户全折叠，也是有效状态）
        var expandedKeys = new HashSet<string>();
        if (ProjectTreeNodes.Count > 0)
        {
            var knownKeys = new HashSet<string>();
            CollectExpandedKeys(ProjectTreeNodes, expandedKeys, "", knownKeys);
            _projTreeExpandedKeys = expandedKeys;
            _projTreeKnownKeys = knownKeys;
            _projTreeHasSnapshot = true;
        }
        bool restore = _projTreeHasSnapshot;

        ProjectTreeNodes.Clear();
        DiagLog($"[RefreshTree] workspaces={WorkspaceProjects.Count} openTabs={OpenTabs.Count} activeProj='{ActiveProject?.ProjectName}' title='{CurrentProjectTitle}' projs=[{string.Join(",", WorkspaceProjects.Select(p => p.ProjectName))}]");

        // 容错：如果工作区还没有任何项目，把当前的 OpenTabs 包装为一个默认项目
        if (WorkspaceProjects.Count == 0 && OpenTabs.Count > 0)
        {
            var defProj = new ElectricalProjectModel
            {
                ProjectName = CurrentProjectTitle ?? "新建工程项目"
            };
            foreach (var t in OpenTabs) defProj.Pages.Add(t);
            WorkspaceProjects.Add(defProj);
            ActiveProject = defProj;
            DiagLog($"[RefreshTree] 触发容错分支，新建默认项目 '{defProj.ProjectName}'（workspaces=0 但 openTabs={OpenTabs.Count}）");
        }

        //  核心循环：遍历工作区中已打开的所有工程项目 (支持多项目并存展示！)
        foreach (var proj in WorkspaceProjects)
        {
            // ★ 已关闭的项目：显示为灰色归档节点，无子节点，右键可「重新打开」
            if (proj.IsClosed)
            {
                ProjectTreeNodes.Add(new ProjectTreeNode
                {
                    Name = proj.ProjectName,
                    DisplayText = proj.IsBuiltIn
                        ? $"{proj.ProjectName}（已关闭 · 内置不可删除 — 右键重新打开）"
                        : $"{proj.ProjectName}（已关闭 — 右键重新打开）",
                    NodeType = "ClosedProject",
                    IconGlyph = "📦",
                    IconColor = "#6B7280",
                    ToolTipText = BuildNodeToolTip("ClosedProject", proj.ProjectName, null),
                    IsExpanded = false
                });
                continue;
            }

            // ★★ 2026-11-13 修用户报障「双击打开图纸，左侧项目树跳动、滚动条自己滚」根因之一：
            //   展开态快照是**按 父/子 路径**收集的（CollectExpandedKeys 收全 4 层），
            //   但旧实现只在「项目节点」和「全局文档类型节点」上恢复了 IsExpanded ——
            //   = 高层 / + 位置 / 结构下的 & 文档类型 三层**根本没设**，一律回落默认 true。
            //   ⇒ 用户折叠过的层级每次刷新都被强行展开，树高度突变、ScrollViewer 的 Extent
            //     先塌陷再重建（offset 被夹到 0）⇒ 视觉跳动 + 滚动条乱跳。
            //   这里按同一套 key 规则把 4 层全部恢复，快照才算真正“还原现场”。
            var projPath = proj.ProjectName ?? "";
            bool IsExpandedAt(string path)
                // 快照里"展开过" → 展开；
                // 快照里"存在但折叠着" → 保持折叠（这是用户意图）；
                // 快照里"根本没这个节点" → 新增节点，默认展开（否则新建的页藏在折叠项里像没建成）。
                => !restore || _projTreeExpandedKeys.Contains(path) || !_projTreeKnownKeys.Contains(path);

            var projNode = new ProjectTreeNode
            {
                Name = proj.ProjectName,
                DisplayText = proj.ProjectName,
                NodeType = "Project",
                IconGlyph = "📁",
                IconColor = "#38BDF8", // 亮蓝项目图标
                ToolTipText = BuildNodeToolTip("Project", proj.ProjectName, null),
                // ★ 有快照就按快照（用户折叠过就保持折叠）；仅首次构建才默认展开
                IsExpanded = restore ? _projTreeExpandedKeys.Contains(proj.ProjectName) : true
            };
            // 1. 全局文档图表 (封面、目录、物料清单、电缆、端子、结构)
            //   ★ 层级修正：文档类型为第一级、具体文档为第二级（如 封面 → 项目封面），
            //     不再把「文档类型 + 具体文档」压平成项目下的一个叶子节点。
            //   ★ R10：端子（端子排总览 / 端子图表）与结构（结构标识符总览）属于「文档图表」，
            //     与电缆物料清单同层 —— 直接挂在工程根节点下，不再按 = / + 结构分组。
            var globalPages = proj.Pages.Where(t => GlobalDocumentTypes.Contains(t.DocType ?? "")).ToList();
            foreach (var docGrp in globalPages.GroupBy(t => t.DocType))
            {
                var docDesc = StructureManager.DocumentTypes.FirstOrDefault(d => d.Code == docGrp.Key)?.Description ?? docGrp.Key;
                var docVisual = DocumentTypeVisual(docGrp.Key);

                // 第一级：文档类型（封面 / 目录 / 物料清单 / 电缆 / 端子 / 结构）
                var docTypeNode = new ProjectTreeNode
                {
                    Name = docGrp.Key,
                    DisplayText = StructLabel(docGrp.Key, docDesc),
                    NodeType = "DocType",
                    IconGlyph = docVisual.Glyph,
                    IconColor = docVisual.Color,
                    ToolTipText = BuildNodeToolTip("DocType", docGrp.Key, docDesc),
                    IsExpanded = IsExpandedAt(projPath + "/" + (docGrp.Key ?? "")),
                    Parent = projNode
                };

                // 第二级：该文档类型下的具体文档（如「项目封面」）
                foreach (var page in docGrp.OrderBy(p => p.PageIndex))
                {
                    docTypeNode.Children.Add(new ProjectTreeNode
                    {
                        Name = page.Title,
                        DisplayText = $"页 {page.PageIndex} {page.Title}",
                        NodeType = "Page",
                        IconGlyph = "📄",
                        IconColor = "#FACC15",
                        ToolTipText = $"图纸页  {page.Title}（页 {page.PageIndex} · 文档类型 &{page.DocType}）",
                        TargetPage = page,
                        Parent = docTypeNode
                    });
                }

                projNode.Children.Add(docTypeNode);
            }

            // 2. 按照 = 高层代号分组
            var higherGroups = proj.Pages.Except(globalPages).GroupBy(t => t.HigherLevel);
            foreach (var hGrp in higherGroups)
            {
                var hDesc = StructureManager.HigherLevelFunctions.FirstOrDefault(h => h.Code == hGrp.Key)?.Description ?? hGrp.Key;
                var hNode = new ProjectTreeNode
                {
                    Name = hGrp.Key,
                    DisplayText = StructLabel(hGrp.Key, hDesc),
                    NodeType = "HigherLevel",
                    IconGlyph = "=",
                    IconColor = "#F59E0B",
                    ToolTipText = BuildNodeToolTip("HigherLevel", hGrp.Key, hDesc),
                    IsExpanded = IsExpandedAt(projPath + "/" + (hGrp.Key ?? "")),
                    Parent = projNode
                };

                // 3. 按照 + 位置代号分组
                var locGroups = hGrp.GroupBy(t => t.Location);
                foreach (var lGrp in locGroups)
                {
                    var lDesc = StructureManager.MountingLocations.FirstOrDefault(l => l.Code == lGrp.Key)?.Description ?? lGrp.Key;
                    var lNode = new ProjectTreeNode
                    {
                        Name = lGrp.Key,
                        DisplayText = StructLabel(lGrp.Key, lDesc),
                        NodeType = "Location",
                        IconGlyph = "+",
                        IconColor = "#38BDF8",
                        ToolTipText = BuildNodeToolTip("Location", lGrp.Key, lDesc),
                        IsExpanded = IsExpandedAt(projPath + "/" + (hGrp.Key ?? "") + "/" + (lGrp.Key ?? "")),
                        Parent = hNode
                    };

                    // 4. 按照 & 文档类型分组
                    var docGroups = lGrp.GroupBy(t => t.DocType);
                    foreach (var dGrp in docGroups)
                    {
                        var dDesc = StructureManager.DocumentTypes.FirstOrDefault(d => d.Code == dGrp.Key)?.Description ?? dGrp.Key;
                        var dVisual = DocumentTypeVisual(dGrp.Key);
                        var dNode = new ProjectTreeNode
                        {
                            Name = dGrp.Key,
                            DisplayText = StructLabel(dGrp.Key, dDesc),
                            NodeType = "DocType",
                            IconGlyph = dVisual.Glyph,
                            IconColor = dVisual.Color,
                            ToolTipText = BuildNodeToolTip("DocType", dGrp.Key, dDesc),
                            IsExpanded = IsExpandedAt(projPath + "/" + (hGrp.Key ?? "") + "/" + (lGrp.Key ?? "") + "/" + (dGrp.Key ?? "")),
                            Parent = lNode
                        };

                        // 5. 挂载具体单页
                        foreach (var page in dGrp.OrderBy(p => p.PageIndex))
                        {
                            dNode.Children.Add(new ProjectTreeNode
                            {
                                Name = page.Title,
                                DisplayText = $"页 {page.PageIndex} {page.Title}",
                                NodeType = "Page",
                                IconGlyph = "📄",
                                IconColor = "#10B981",
                                ToolTipText = $"图纸页  {page.Title}（页 {page.PageIndex} · 文档类型 &{page.DocType}）",
                                TargetPage = page,
                                Parent = dNode
                            });
                        }

                        lNode.Children.Add(dNode);
                    }

                    hNode.Children.Add(lNode);
                }

                projNode.Children.Add(hNode);
            }

            ProjectTreeNodes.Add(projNode);
        }

        // ★ Round 12：树重建后显式高亮"当前活跃页"节点。
        //   ProjectTreeNode.IsSelected 默认 false（旧版默认 true 会让所有节点
        //   都被 TreeViewItem 选中，写回竞争后高亮跳到最后一个节点 ——
        //   用户报障「双击项目图纸，高亮会跳到最后一张图纸」）。
        //   这里只给 CurrentTab 对应的页节点打 true，树高亮即跟随真正打开的图纸。
        SyncTreeNodeSelectionToActiveTab();

        // ★ 设备导航器与页导航器同源：项目树刷新即让设备树跟随重建。
        //   传 force=false —— 只有「设备」页签处于激活态时才真的重建（避免无谓开销）。
        RefreshDeviceTree();
    }

    /// <summary>
    /// 把项目树的选中高亮同步到当前活跃 Tab 对应的页节点。
    /// 在 RefreshProjectTree 末尾调用（节点全部重建后一次性打标）。
    /// </summary>
    private void SyncTreeNodeSelectionToActiveTab()
    {
        var active = _currentTab;
        if (active == null) return;

        // ★★ 2026-11-13：置位「程序化同步中」，View 的滚动守卫据此**不补滚**。
        //   旧行为：切页 → 给目标页节点打 IsSelected → TreeViewItem 选中 → BringIntoView
        //   → 守卫主动 ScrollToVerticalOffset ⇒ 用户看到"双击打开图纸，滚动条自己滚一下"。
        //   用计数器而不是 bool：RefreshProjectTree 末尾也会调本方法，嵌套时不会被内层提前复位。
        _treeSelectionSyncDepth++;
        try
        {
            void Walk(ProjectTreeNode node)
            {
                if (node.TargetPage != null)
                {
                    node.IsSelected = ReferenceEquals(node.TargetPage, active);
                }
                foreach (var child in node.Children) Walk(child);
            }

            foreach (var root in ProjectTreeNodes) Walk(root);
        }
        finally
        {
            _treeSelectionSyncDepth--;
        }
    }

    private void ExecuteOpenStructureManager()
    {
        // ★ 先确保有活跃工程（无则兜底建一个），避免编辑落到 _fallbackStructureManager 而丢
        if (ActiveProject == null)
        {
            var defProj = new ElectricalProjectModel { ProjectName = CurrentProjectTitle ?? "新建项目" };
            WorkspaceProjects.Add(defProj);
            ActiveProject = defProj;
        }

        // ★ 非模态 Prism Show：模态 ShowDialog 的嵌套消息循环会阻断 WebView2 通信，1~2 分钟后看门狗杀进程
        // ★ 先与图纸对齐（新工程为空清单，靠这里汇总出实际用到的 =/+）
        SyncStructureIdentifiersFromCanvas();
        // ★ 共享接收器：DialogParameters 里的对象是**同一个引用**，对话框在 OnOk 时直接写入，
        //   宿主关闭后本地就能读到（不依赖 Prism 的参数回传，实测有丢包路径）。
        var renameSink = new List<StructureRename>();
        var structureParams = new DialogParameters
        {
            { "Manager", StructureManager },
            { "RenameSink", renameSink }
        };
        _dialogService.Show("StructureIdentifierDialog", structureParams, async r =>
        {
            if (r.Result == ButtonResult.OK)
            {
                try
                {
                    var ops = renameSink.Count > 0 ? renameSink : null;
                    if (ops == null)
                    {
                        try { ops = r.Parameters?.GetValue<List<StructureRename>>("Renames"); } catch { }
                    }
                    DiagLog($"[Structure] 关闭对话框：sink={renameSink.Count} ops={ops?.Count ?? -1}");
                    if (ops != null && ops.Count > 0)
                        await ApplyStructureRenamesAsync(ops);
                }
                catch (Exception ex)
                {
                    DiagLog($"[Structure] 应用改名清单失败: {ex.Message}");
                }
            }
            // ★ 关闭后立即刷新项目树（描述反查会读到新结构）并落盘，保证跨会话/跨项目还原
            RefreshProjectTree();
            SaveCurrentWorkspaceToDisk();
        });
    }

    /// <summary>
    /// ★★ 结构标识符「改名 / 删除」级联（2026-10-27 用户报障「修改后保存无效」）。
    ///
    /// 结构库只是"代号 → 描述"的字典，图纸里**页和每个图元各存自己的 `=代号` / `+代号` / `&代号`**。
    /// 只改字典 = 图上没变 + 下次 `SyncStructureIdentifiersFromCanvas()` 把旧代号又加回库 ⇒ 用户看到"改了没用"。
    /// 因此这里把改名落到四处引用：
    ///   ① 页级结构（项目树分组 + 页路径 `=H+L&amp;Doc/页号`）；
    ///   ② 页 JsonContent 里每个图元的 `higherLevel/location/docType`（正则精确匹配，避免误伤）；
    ///   ③ 工程设备库 DeviceDefinitions；
    ///   ④ **当前画布活对象**（不刷就会在下次 flush 时把旧值写回）。
    /// 删除（NewCode 为空）只做校验：仍被引用则保留并提示，不悄悄剥离页归属。
    /// </summary>
    private async Task ApplyStructureRenamesAsync(List<StructureRename> ops)
    {
        var proj = ActiveProject;
        if (proj == null || ops == null || ops.Count == 0) return;

        int renamed = 0, cellHits = 0, keptDeleted = 0;
        var liveOps = new List<StructureRename>();

        foreach (var op in ops)
        {
            var kind = op.Kind ?? "HigherLevel";
            var oldCode = (op.OldCode ?? "").Trim();
            var newCode = (op.NewCode ?? "").Trim();
            if (oldCode.Length == 0) continue;

            var jsonProp = kind switch
            {
                "Location" => "location",
                "DocType" => "docType",
                _ => "higherLevel"
            };

            if (newCode.Length == 0)
            {
                // ── 删除：仍被图纸/设备库引用时保留（不悄悄清空用户的页归属）
                var stillUsed =
                    proj.Pages.Any(pg => (kind switch
                    {
                        "Location" => string.Equals((pg.Location ?? "").Trim(), oldCode, StringComparison.OrdinalIgnoreCase),
                        "DocType" => string.Equals((pg.DocType ?? "").Trim(), oldCode, StringComparison.OrdinalIgnoreCase),
                        _ => string.Equals((pg.HigherLevel ?? "").Trim(), oldCode, StringComparison.OrdinalIgnoreCase)
                    })
                        || (!string.IsNullOrEmpty(pg.JsonContent)
                            && Regex.IsMatch(pg.JsonContent!,
                                $"\"{jsonProp}\"\\s*:\\s*\"{Regex.Escape(oldCode)}\"", RegexOptions.IgnoreCase)));

                if (stillUsed)
                {
                    keptDeleted++;
                    // 库已被对话框删掉 ⇒ 补回来（图纸还在用，删了会在下次汇总时"复活"，反而更迷惑）
                    var target = kind switch
                    {
                        "Location" => proj.StructureManager.MountingLocations,
                        "DocType" => proj.StructureManager.DocumentTypes,
                        _ => proj.StructureManager.HigherLevelFunctions
                    };
                    if (!target.Any(x => string.Equals((x.Code ?? "").Trim(), oldCode, StringComparison.OrdinalIgnoreCase)))
                        target.Add(new StructureIdentifierItem { Code = oldCode, Description = "" });
                }
                continue;
            }

            // ── 改名：① 页级结构
            foreach (var pg in proj.Pages)
            {
                switch (kind)
                {
                    case "Location":
                        if (string.Equals((pg.Location ?? "").Trim(), oldCode, StringComparison.OrdinalIgnoreCase)) pg.Location = newCode;
                        break;
                    case "DocType":
                        if (string.Equals((pg.DocType ?? "").Trim(), oldCode, StringComparison.OrdinalIgnoreCase)) pg.DocType = newCode;
                        break;
                    default:
                        if (string.Equals((pg.HigherLevel ?? "").Trim(), oldCode, StringComparison.OrdinalIgnoreCase)) pg.HigherLevel = newCode;
                        break;
                }

                // ── 改名：② 页内图元的 data.xxx（字符串级精确替换，key 必须完全一致）
                if (!string.IsNullOrEmpty(pg.JsonContent))
                {
                    var rx = new Regex($"\"{jsonProp}\"\\s*:\\s*\"{Regex.Escape(oldCode)}\"", RegexOptions.IgnoreCase);
                    var hits = rx.Matches(pg.JsonContent!).Count;
                    if (hits > 0)
                    {
                        pg.JsonContent = rx.Replace(pg.JsonContent!, $"\"{jsonProp}\":\"{newCode.Replace("\"", "\\\"")}\"");
                        cellHits += hits;
                    }
                }
            }

            // ── 改名：③ 工程设备库
            foreach (var def in proj.DeviceDefinitions)
            {
                if (kind == "Location")
                {
                    if (string.Equals((def.Location ?? "").Trim(), oldCode, StringComparison.OrdinalIgnoreCase)) def.Location = newCode;
                }
                else if (kind == "HigherLevel")
                {
                    if (string.Equals((def.HigherLevel ?? "").Trim(), oldCode, StringComparison.OrdinalIgnoreCase)) def.HigherLevel = newCode;
                }
            }

            liveOps.Add(op);
            renamed++;
        }

        // ── 改名：④ 当前画布活对象（否则下次 flush 会把旧代号写回 JsonContent）
        if (liveOps.Count > 0 && _currentTab != null && IsCanvasReady)
        {
            foreach (var op in liveOps)
            {
                try
                {
                    await RunScriptAsync(
                        $"window.__renameStructureCode({JsonSerializer.Serialize(op.Kind)}, " +
                        $"{JsonSerializer.Serialize(op.OldCode)}, {JsonSerializer.Serialize(op.NewCode)});");
                }
                catch (Exception ex)
                {
                    DiagLog($"[Structure] 画布改名失败 {op.OldCode}→{op.NewCode}: {ex.Message}");
                }
            }
            try { await FlushActiveCanvasToTabAsync(); } catch { }
        }

        DiagLog($"[Structure] 改名 {renamed} 项（图元 {cellHits} 处）；仍被引用未删除 {keptDeleted} 项");
        StatusText = keptDeleted > 0
            ? $"结构标识符已更新：改名 {renamed} 项；{keptDeleted} 项仍被图纸引用，已保留（先改引用再删）"
            : $"结构标识符已更新：改名 {renamed} 项（图元 {cellHits} 处）";
    }

    private async Task ExecuteSelectTreeNodeAsync(ProjectTreeNode? node)
    {
        if (node == null) return;

        // ★ 已关闭的项目节点：只提示，不切换
        if (node.NodeType == "ClosedProject")
        {
            StatusText = $"项目 [{node.Name}] 已关闭，请右键该节点选择「重新打开」。";
            return;
        }

        // 1. 如果点击的是项目根节点：切换活跃工程！
        if (node.NodeType == "Project")
        {
            var matchedProj = WorkspaceProjects.FirstOrDefault(p => p.ProjectName == node.Name && !p.IsClosed);
            if (matchedProj != null && matchedProj != ActiveProject)
            {
                // ★ 保存上一个工程状态：先刷当前画布，再落盘，避免切项目丢改动
                await FlushActiveCanvasToTabAsync();
                SaveCurrentWorkspaceToDisk();

                ActiveProject = matchedProj;
                CurrentProjectTitle = matchedProj.ProjectName;

                // ★ 需求：切换项目默认不打开图纸 —— 清空 Tab 栏与画布，
                //   由用户从工程树点选要看的图纸。
                OpenTabs.Clear();
                _currentTab = null;
                RaisePropertyChanged(nameof(CurrentTab));
                await ClearCanvasAsync();

                StatusText = $"已切换到项目: {matchedProj.ProjectName}（请从工程树选择图纸打开）";
            }
            return;
        }

        // 2. 如果点击的是具体的图纸页：打开切换图纸
        if (node.TargetPage != null)
        {
            // ★ 无论该页是否已在 Tab 栏，都确保活跃项目 = 该页归属工程（2026-10-25 防交叉污染：
            //   页已在 Tab 栏但归 B 工程时，若活跃项目仍是 A，随后的保存合并会把 B 的页并进 A）。
            var ownerProj = WorkspaceProjects.FirstOrDefault(p => p.Pages.Contains(node.TargetPage));
            if (ownerProj != null && ActiveProject != ownerProj)
            {
                ActiveProject = ownerProj;
                CurrentProjectTitle = ownerProj.ProjectName;
            }
            // ★ 若该图纸不在 Tab 栏（如 Tab 被全部关闭后单击树节点），先挂回 OpenTabs，
            //   否则画布加载了内容但 Tab 栏是空的。
            if (!OpenTabs.Contains(node.TargetPage))
            {
                RegisterTabToActiveProject(node.TargetPage);
                RefreshProjectTree();
            }
            await SwitchToTabSafelyAsync(node.TargetPage);
        }
    }

    #endregion

    #region 报表

    public DelegateCommand GenerateReportCommand { get; }

    // ★ 更新报表：按当前工程最新状态刷新报表数据（放在文件 tab「报表」按钮之后）
    public DelegateCommand UpdateReportCommand { get; }

    /// <summary>
    /// 报表归属的工程名：优先取当前活跃工程名，无工程时退回默认占位名。
    /// 报表与模板数据以工程名为键缓存，保证「报表 / 更新报表」操作同一份数据。
    /// </summary>
    private string ResolveReportProjectName()
        => string.IsNullOrWhiteSpace(CurrentProjectTitle) ? "hzsh_fxxw" : CurrentProjectTitle;

    private void ExecuteGenerateReport()
    {
        // ★ 非模态 Prism Show：模态 ShowDialog 的嵌套消息循环会阻断 WebView2 通信，1~2 分钟后看门狗杀进程
        var p = new DialogParameters { { "ProjectName", ResolveReportProjectName() } };
        _dialogService.Show("GenerateReportDialog", p, _ => { });
    }

    /// <summary>
    /// ★ 收集当前工程 / 当前图纸的宏上下文，供工程表单模板里的占位符 $(NAME) 替换。
    /// ★ 2026-11-13：映射本体已上移 <see cref="TableMacroContextBuilder"/> ——
    ///   原来它直接读 <c>ActiveProject</c> / <c>_currentTab</c>，所以"只能"住在 VM 里；
    ///   把这两个字段变成参数后就是纯映射。这里只负责提供状态。
    /// </summary>
    private Dictionary<string, string> BuildTableMacroContext()
        => TableMacroContextBuilder.Build(ActiveProject, _currentTab, ResolveReportProjectName());

    /// <summary>
    /// ★ 把宏上下文推给前端，并按最新上下文重刷当前图纸上的工程表单（占位符 → 真实值）。
    ///   返回被改写的单元格数量；WebView 尚未就绪时返回 -1。
    /// </summary>
    private async Task<int> RefreshTableFormsAsync()
    {
        if (!IsCanvasReady) return -1;
        try
        {
            var ctx = BuildTableMacroContext();
            var json = JsonSerializer.Serialize(ctx, new JsonSerializerOptions
            {
                Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
            });

            await RunScriptAsync($"window.setTableMacroContext({json});");
            var raw = await RunScriptAsync(
                "JSON.stringify((window.updateTableForms && window.updateTableForms()) || {nodes:0,changed:0})");

            // ExecuteScriptAsync 返回的是"JSON 编码后的字符串"，需要先解一层
            var payload = raw;
            if (!string.IsNullOrEmpty(payload) && payload.Length >= 2 && payload[0] == '"')
            {
                try { payload = JsonSerializer.Deserialize<string>(payload) ?? payload; } catch { /* 保持原样 */ }
            }

            using var doc = JsonDocument.Parse(payload ?? "{}");
            if (doc.RootElement.TryGetProperty("changed", out var changed)) return changed.GetInt32();
            return 0;
        }
        catch (Exception ex)
        {
            LogService.Instance.AddLog("ElectricalDesignView", $"表单占位符刷新失败: {ex.Message}", "warning");
            return -1;
        }
    }

    /// <summary>
    /// ★ Ribbon「更新报表」：刷新报表窗口数据 + 按最新工程状态重刷图纸上的工程表单占位符。
    /// </summary>
    private async Task ExecuteUpdateReportAsync()
    {
        var projName = ResolveReportProjectName();

        // 1) 前端：占位符宏 → 真实值（$(PROJECT_NAME) / $(DATE_TODAY) …）
        var changed = await RefreshTableFormsAsync();

        // 1b) 前端：关联参考（中断点 / 继电器 / 接触器 / 热继电器）跨页重算
        var xref = await RefreshCrossReferencesAsync();

        // 2) 宿主：报表窗口数据同步到最新工程状态
        // ★ 非模态 Prism Show（RefreshOnOpen=true 让 VM 开窗后先 UpdateReports 再展示）；
        //   禁 ShowModalAsync(new GenerateReportDialog)——模态嵌套消息循环会阻断 WebView2 通信
        var reportParams = new DialogParameters
        {
            { "ProjectName", projName },
            { "RefreshOnOpen", true }
        };
        _dialogService.Show("GenerateReportDialog", reportParams, _ => { });

        var formPart = changed > 0
            ? $"；已刷新图纸表单占位符 {changed} 处"
            : (changed == 0 ? "；图纸表单占位符已是最新" : "");
        var xrefPart = xref > 0
            ? $"；已更新关联参考 {xref} 处"
            : (xref == 0 ? "；关联参考已是最新" : "");
        StatusText = $"报表已更新：已按工程「{projName}」的最新状态同步报表数据{formPart}{xrefPart}";
        LogService.Instance.AddLog("ElectricalDesignView", StatusText, "success");
    }

    /// <summary>
    /// ★ 关联参考刷新（用户需求：中断点、继电器必须有关联参考）。
    ///   把全工程的页索引推给前端 16.crossref.js，算出每个图元应显示的
    ///   "/页.列" 参考（中断点 → attrs.ref/text；继电器/接触器/热继电器 → attrs.xref/text），
    ///   再回写到每页 JsonContent（切页也可见），并同步当前活画布。
    ///   返回被改写的图元数；WebView 未就绪 / 无工程时返回 -1。
    /// </summary>
    private async Task<int> RefreshCrossReferencesAsync()
    {
        if (!IsCanvasReady) return -1;
        var proj = ActiveProject;
        if (proj?.Pages is not { Count: > 0 }) return -1;
        try
        {
            // 1) 组装全工程页索引：当前页用"活画布"最新 JSON，其它页用暂存 JsonContent
            var currentId = _currentTab?.Id;
            var liveJson = (string?)null;
            if (!string.IsNullOrEmpty(currentId))
            {
                var live = await RequestExportJsonSyncAsync();
                if (!string.IsNullOrWhiteSpace(live) && live != "{}") liveJson = live;
            }

            var pages = new List<Dictionary<string, object?>>();
            foreach (var p in proj.Pages)
            {
                var json = p.JsonContent;
                if (liveJson != null && !string.IsNullOrEmpty(currentId) && p.Id == currentId) json = liveJson;
                pages.Add(new Dictionary<string, object?>
                {
                    ["id"] = p.Id,
                    ["pageIndex"] = p.PageIndex,
                    ["json"] = string.IsNullOrWhiteSpace(json) ? "{\"cells\":[]}" : json,
                });
            }

            var payload = JsonSerializer.Serialize(pages, new JsonSerializerOptions
            {
                Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
            });

            // 2) 前端纯算法算索引（不碰画布）
            var arg = JsonSerializer.Serialize(payload);
            var raw = await RunScriptAsync($"window.computeProjectCrossRefs({arg})");
            var text = UnwrapScriptString(raw);
            if (string.IsNullOrWhiteSpace(text)) return -1;

            using var doc = JsonDocument.Parse(text);
            var root = doc.RootElement;
            if (!root.TryGetProperty("ok", out var okEl) || !okEl.GetBoolean()) return -1;
            if (!root.TryGetProperty("pages", out var pagesEl)) return -1;

            // 3) 逐页把参考写回 JsonContent
            var touched = 0;
            foreach (var p in proj.Pages)
            {
                if (!pagesEl.TryGetProperty(p.Id, out var refsEl)) continue;
                if (refsEl.ValueKind != JsonValueKind.Object || refsEl.EnumerateObject().Count() == 0) continue;
                var baseJson = (liveJson != null && p.Id == currentId) ? liveJson : p.JsonContent;
                var patched = ElectricalCrossRefService.ApplyRefsToPageJson(baseJson, refsEl);
                if (!ReferenceEquals(patched, baseJson) && patched != baseJson)
                {
                    p.JsonContent = patched;
                    touched++;
                }
            }

            // 4) 当前画布立即生效（不必等切页重载）
            var curRefs = (!string.IsNullOrEmpty(currentId) && pagesEl.TryGetProperty(currentId, out var curEl) && curEl.ValueKind == JsonValueKind.Object)
                ? curEl.GetRawText() : "{}";
            var curArg = JsonSerializer.Serialize(curRefs);
            var idArg = JsonSerializer.Serialize(currentId ?? "");
            await RunScriptAsync($"window.applyCrossRefIndex({curArg}, {idArg});");

            if (touched > 0 && _currentTab is { } ct) ct.IsDirty = true;
            return touched;
        }
        catch (Exception ex)
        {
            LogService.Instance.AddLog("ElectricalDesignView", $"关联参考刷新失败: {ex.Message}", "warning");
            return -1;
        }
    }



    #endregion

    #region 关联参考

    public DelegateCommand RefreshContactImageCommand { get; }



    /// <summary>
    /// 全项目交叉关联参考与触点映像重新编译计算
    /// </summary>
    private async Task ExecuteRefreshContactImageAsync()
    {
        if (!IsCanvasReady) return;

        await RunScriptAsync("window.updateAllContactImages();");
        StatusText = "全图接触器触点映像与跨页关联参考已全部重新计算完毕！";
        LogService.Instance.AddLog("ElectricalDesignView", StatusText, "success");
    }

    /// <summary>
    /// ★ 关联参考点击跳转（需求5）：按 pageIndex 找到目标图纸页 → 打开/切换 Tab →
    ///   切页后按位号（label）在前端定位选中并金色闪烁高亮。
    ///   切页是异步 loadDiagram，首帧可能还没渲染完 → 有界重试两次。
    /// </summary>
    private async Task JumpToCrossReferenceAsync(int pageIndex, string column, string token, string label)
    {
        if (!IsCanvasReady) return;
        var proj = ActiveProject;
        if (proj?.Pages is not { Count: > 0 })
        {
            StatusText = "当前没有打开的电气工程，无法跳转关联参考。";
            return;
        }

        var page = proj.Pages.FirstOrDefault(p => p.PageIndex == pageIndex);
        if (page == null)
        {
            StatusText = $"关联参考跳转失败：工程内没有页码 {pageIndex} 的图纸。";
            return;
        }

        // 目标页不在 Tab 栏 → 先挂回（与双击树节点同路径，防"图纸隐形"）
        if (!OpenTabs.Contains(page))
        {
            RegisterTabToActiveProject(page);
            RefreshProjectTree();
        }
        await SwitchToTabSafelyAsync(page);

        // 定位关键字：优先位号 label（同页唯一），token（/列号）仅用于状态展示
        var key = string.IsNullOrWhiteSpace(label) ? token : label;
        if (string.IsNullOrWhiteSpace(key)) return;

        for (var attempt = 0; attempt < 3; attempt++)
        {
            if (attempt > 0) await Task.Delay(400);
            else await Task.Delay(250); // 等 loadDiagram 首帧
            var raw = await RunScriptAsync(
                $"window.focusCellByLabel({JsonSerializer.Serialize(key)});");
            var text = UnwrapScriptString(raw);
            if (text.Contains("\"ok\":true") || text.Contains("\"ok\": true"))
            {
                StatusText = $"已跳转到 {page.FullPagePath} 的 {key}" + (string.IsNullOrEmpty(column) ? "" : $"（{column}）");
                return;
            }
        }
        StatusText = $"已跳到图纸 {page.FullPagePath}，但本页未找到参考目标 {key}。";
    }



    #endregion

    #region 功能定义

    // 1. 声明在设备树下新建设备的命令（打开功能定义对话框自由选择类别）
    //   ★ 参数 = 右键点中的**设备树节点**（DeviceTreeNode）：
    //     「新建」入口挂在设备树的每个节点上（项目根 / = 高层代号 / + 位置代号 / - 设备），
    //     不再挂在「设备」页签按钮上 —— 新设备自动继承该节点的结构标识符（= 高层 + 位置）。
    public DelegateCommand<DeviceTreeNode> CreateDeviceFromNavCommand { get; }



    /// <summary>
    /// ★★★ 核心工作流：设备树节点右键新建 -> 弹出功能定义 -> 属性对话框 -> 真正建档入设备库！★★★
    /// ★ 全部弹窗走 Prism 非模态 Show——模态 ShowDialog 的嵌套消息循环会阻断
    ///   WebView2 通信，1~2 分钟后 EmbeddedBrowserWebView.dll 看门狗杀进程（0x80000003）。
    /// ★ 端子排定义（X）/ 电缆定义（W）/ 母线定义（W）/ 其他元件定义 四类都落
    ///   ElectricalProjectModel.DeviceDefinitions，随 .elecproj 持久化；
    ///   左侧「设备」导航列表即时可见（需求5：全部打通）。
    /// </summary>
    private void ExecuteCreateDeviceFromNav(DeviceTreeNode? node) => ExecuteCreateDeviceFromNav(node, null);

    /// <param name="node">右键点中的设备树节点（可为 null：空白处右键 → 建无结构标识符设备）。</param>
    /// <param name="presetName">
    /// 预设功能定义节点名（TerminalStripDef / CableDef / BusbarDef）；
    /// 为 null 时由用户在功能定义对话框里自由选择。
    /// </param>
    private void ExecuteCreateDeviceFromNav(DeviceTreeNode? node, string? presetName)
    {
        // ★ 新设备继承右键节点的结构标识符（IEC 81346）：在 ≡ GP → + GPDB 下右键新建，
        //   设备代号就是 =GP+GPDB-F1，而不是写死的 =2+4。
        var hLevel = (node?.HLevel ?? "").Trim();
        var location = (node?.Location ?? "").Trim();
        if (hLevel == "无结构标识符") hLevel = "";
        if (location == "无结构标识符") location = "";

        // 步骤 1：弹出【功能定义】对话框 (图 1)
        var fnParams = new DialogParameters();
        if (!string.IsNullOrWhiteSpace(presetName)) fnParams.Add("PresetName", presetName);
        _dialogService.Show("FunctionDefinitionDialog", fnParams, r1 =>
        {
            if (r1.Result != ButtonResult.OK) return;
            var func = r1.Parameters.GetValue<FunctionDefinitionNode>("Definition");
            if (func == null) return;

            // 根据标识字母自动生成初始设备代号 (如 -W1, -K1, -X1)，同字母自动递增避免重号
            var letter = string.IsNullOrWhiteSpace(func.IdentifierLetter) ? "K" : func.IdentifierLetter.Trim();
            var nextTag = ElectricalTagPolicy.NextDeviceTag(letter, ActiveProject?.DeviceDefinitions);
            var isTerminalStrip = string.Equals(func.Name, "TerminalStripDef", StringComparison.OrdinalIgnoreCase);
            var isBusbar = string.Equals(func.Name, "BusbarDef", StringComparison.OrdinalIgnoreCase);
            var isCable = string.Equals(func.Name, "CableDef", StringComparison.OrdinalIgnoreCase);

            // 构建全量设备属性模型（完整标识符 = 结构标识符 + 位号，结构来自右键节点）
            var fullTag = BuildStructureTag(hLevel, location) + nextTag;
            var devModel = new DeviceFullPropertyModel
            {
                DisplayTag = nextTag,
                FullDeviceTag = fullTag,
                HigherLevel = hLevel,
                Location = location,
                FunctionText = func.Description,
                TechParam = "",
                IsMainFunction = func.IsMainFunction,
                FunctionCategory = func.DisplayText,
                // ★ 「符号数据/功能数据」Tab 真实数据（建档场景尚无符号图元，按功能定义推导）：
                //   描述 = 功能定义的描述（如"主回路接触器线圈,2个连接点"）；
                //   连接点数 = func.ConnectionPointCount；连接点代号按 EPLAN 线圈惯例 A1..An 生成
                //   （0 个连接点 → 空串，如电缆定义）。
                SymbolDesc = func.Description,
                ConnectionCount = func.ConnectionPointCount,
                ConnectionPoints = func.ConnectionPointCount > 0
                    ? string.Join("¶", Enumerable.Range(1, func.ConnectionPointCount).Select(i => "A" + i))
                    : ""
            };

            // 定义场景的临时编辑实例（位号/结构/功能文本可改；无画布图元，不回写画布）
            var editInfo = new SelectedComponentInfo
            {
                Name = nextTag.TrimStart('-'),
                IsNodeSelected = true,
                HigherLevelFunction = hLevel,
                MountingLocation = location,
                // ★ FullDeviceTag 是 SelectedComponentInfo 上的只读计算属性
                //   （= 高层 + 位置 - 位号），赋给 devModel 用，这里不再重复设置。
                FunctionText = func.Description
            };

            // 步骤 2：弹出【属性(元件): 常规设备】对话框（复用「元件(画布)」Tab 编辑）
            _dialogService.Show("DevicePropertiesDialog", new DialogParameters
            {
                { "Model", devModel },
                { "SelectedComponent", editInfo },
                { "DefinitionMode", true },
                { "Host", this }
            }, r2 =>
            {
                if (r2.Result != ButtonResult.OK) return;

                var proj = ActiveProject;
                if (proj == null)
                {
                    StatusText = "当前没有活跃工程，设备未建档。";
                    return;
                }

                // ★ 真正建档：设备库落一条（四类分明：端子排 / 电缆 / 母线 / 其他元件），随工程持久化
                var displayTag = editInfo.Name.StartsWith("-") ? editInfo.Name : "-" + editInfo.Name;
                var entry = new DeviceDefinitionModel
                {
                    DisplayTag = displayTag,
                    FullDeviceTag = editInfo.FullDeviceTag,
                    HigherLevel = editInfo.HigherLevelFunction,
                    Location = editInfo.MountingLocation,
                    FunctionCategory = func.DisplayText,
                    IdentifierLetter = letter,
                    FunctionText = editInfo.FunctionText,
                    TechParam = devModel.TechParam,
                    StripCode = isTerminalStrip ? editInfo.Name.TrimStart('-') : "",
                    IsTerminalStrip = isTerminalStrip,
                    IsBusbar = isBusbar,
                    IsCable = isCable
                };
                // ★ 部件分配表（BOM）随建档入设备库：对话框「部件」Tab 编辑的就是 devModel.Parts，
                //   拷行进 entry.Parts（DeviceDefinitionModel.Parts 带 setter，随 .elecproj 持久化）。
                foreach (var p in devModel.Parts)
                    entry.Parts.Add(new ComponentPartRow
                    {
                        PartNumber = p.PartNumber,
                        OrderNumber = p.OrderNumber,
                        Count = p.Count,
                        PartVariable = p.PartVariable,
                        UnitQty = p.UnitQty,
                        Manufacturer = p.Manufacturer,
                        Supplier = p.Supplier
                    });
                proj.DeviceDefinitions.Add(entry);
                SaveCurrentWorkspaceToDisk();
                RefreshProjectTree();
                RaisePropertyChanged(nameof(DeviceDefinitions));

                var kind = isTerminalStrip ? "端子排定义" : isBusbar ? "母线定义" : (isCable ? "电缆定义" : "常规元件");
                StatusText = $"已在设备库中成功创建{kind}: {entry.DisplayTag} ({entry.FunctionText})";
                LogService.Instance.AddLog("ElectricalDesignView", StatusText, "success");
            });
        });
    }

    /// <summary>
    /// 拼装结构标识符前缀（IEC 81346）：`= 高层代号` + `+ 位置代号`。
    /// 例：hLevel="GP" location="GPDB" → "=GP+GPDB"；只有位置 → "+GPDB"；都没有 → ""。
    /// </summary>
    private static string BuildStructureTag(string? hLevel, string? location)
    {
        var sb = new StringBuilder();
        if (!string.IsNullOrWhiteSpace(hLevel)) sb.Append('=').Append(hLevel.Trim());
        if (!string.IsNullOrWhiteSpace(location)) sb.Append('+').Append(location.Trim());
        return sb.ToString();
    }

    #endregion

    #region 设备导航器

    // ────────────────────────────────────────────────────────────────────────
    //  左侧项目树里的二级页签：0 = 页导航器（图纸页）/ 1 = 设备导航器（电气设备实体）
    //  ★ 必须有这个属性：XAML 的 IsChecked="{Binding ActiveNavTab,...}"（写入）与
    //    Visibility="{Binding ActiveNavTab,...}"（内容区翻转）都指向它。
    //    属性一旦缺失，IsChecked 绑定静默失败（ConvertBack 永远走不到）——
    //    点「设备」页签写不进 VM、内容区也不切换，表现就是用户看到的「切换不了」。
    // ────────────────────────────────────────────────────────────────────────
    private int _activeNavTab;
    public int ActiveNavTab
    {
        get => _activeNavTab;
        set
        {
            if (!SetProperty(ref _activeNavTab, value)) return;
            // 切到设备页签：先把画布最新图元刷回当前 Tab，再重建设备树（否则会漏掉刚放的元件）
            if (value == 1) _ = RebuildDeviceTreeFromCanvasAsync();
            else RefreshProjectTree();
        }
    }

    /// <summary>设备导航树数据源（项目 → = 高层代号 → + 位置代号 → - 设备）。</summary>
    public ObservableCollection<DeviceTreeNode> DeviceTreeNodes { get; } = new();

    /// <summary>设备树筛选：0 = 全部 / 1 = 仅已放置 / 2 = 仅未放置。</summary>
    private int _deviceFilterIndex;
    public int DeviceFilterIndex
    {
        get => _deviceFilterIndex;
        set
        {
            if (!SetProperty(ref _deviceFilterIndex, value)) return;
            RefreshDeviceTree(force: ActiveNavTab == 1);
        }
    }

    /// <summary>双击设备树上的设备节点 → 画布聚焦并高亮。</summary>
    public DelegateCommand<DeviceTreeNode> LocateDeviceCommand { get; }

    /// <summary>手动刷新设备导航树。</summary>
    public DelegateCommand RefreshDeviceTreeCommand { get; }

    /// <summary>
    /// ★ 设备树节点右键「删除设备」：把该设备从**图纸上同步删除**（含挂在它上面的导线），
    ///   并把「工程设备库」里同名的那条功能定义一并移除。
    /// </summary>
    public DelegateCommand<DeviceTreeNode> DeleteDeviceFromTreeCommand { get; }

    /// <summary>
    /// ★★★ 删除设备（需求2）：右键设备树上的 `-F1` 这类真实设备节点 →
    ///   ① 找出该位号在**所有图纸**上的表示（原理图符号 + 装 2D 布局 Graph_* 表示），
    ///      逐页切过去用前端 deleteCellById 删掉（顺带清掉挂在其上的导线，不留悬空断线）；
    ///   ② 顺手清掉「工程设备库」里同名的功能定义记录；
    ///   ③ 回到删除前所在的那张图，重建设备树 + 页树并落盘。
    /// </summary>
    private async Task ExecuteDeleteDeviceFromTreeAsync(DeviceTreeNode? node)
    {
        if (node == null) return;
        if (node.NodeType != "Device")
        {
            // 结构节点（项目 / = 高层 / + 位置）不提供删除：一次删掉整片设备太容易误操作
            StatusText = $"「{node.DisplayText}」是结构节点，请展开后对具体设备右键删除。";
            return;
        }

        var proj = ActiveProject;
        if (proj == null) return;

        var normTag = ElectricalDeviceTreeBuilder.NormalizeTag(node.Name);

        // ── 1. 收集该位号在全部图纸上的落点（多重表示也要一并清掉，否则删完又从另一张图冒出来）──
        var targets = new List<(DiagramTabItem Page, string CellId)>();
        foreach (var page in proj.Pages)
        {
            foreach (var e in ElectricalDeviceLedger.ExtractDevicesFromPage(page))
            {
                if (string.IsNullOrEmpty(e.CellId)) continue;
                if (ElectricalDeviceTreeBuilder.NormalizeTag(e.Tag) != normTag) continue;
                targets.Add((page, e.CellId));
            }
        }

        var tabBefore = _currentTab;
        var deleted = 0;

        if (targets.Count > 0 && !IsCanvasReady)
        {
            // 画布还没就绪（WebView2 未初始化）：不敢只删设备库而留下图纸上的图元 ——
            // 宁可什么都不做，也不做半截删除。
            StatusText = $"画布尚未就绪，无法从图纸上删除设备 {node.DisplayText}，请稍后重试。";
            return;
        }

        if (targets.Count > 0)
        {
            foreach (var grp in targets.GroupBy(t => t.Page))
            {
                var page = grp.Key;
                // 目标页不在 Tab 栏 → 先挂回（与双击定位 / 关联参考跳转同一条路径）
                if (!OpenTabs.Contains(page))
                {
                    await FlushActiveCanvasSoftAsync();
                    RegisterTabToActiveProject(page);
                    RefreshProjectTree();
                }
                await SwitchToTabSafelyAsync(page);

                foreach (var t in grp)
                {
                    if (await DeleteCellByIdAsync(t.CellId)) deleted++;
                }

                // 画布改动落回 Tab.JsonContent（含 IsDirty 置位），保证切页/关窗不复活
                await FlushActiveCanvasToTabAsync();
            }
        }

        // ── 2. 清掉设备库里同名的功能定义（已定义未放置 / 已放置都会有这条）──
        var removedDefs = 0;
        for (var i = proj.DeviceDefinitions.Count - 1; i >= 0; i--)
        {
            if (ElectricalDeviceTreeBuilder.NormalizeTag(proj.DeviceDefinitions[i].DisplayTag) != normTag) continue;
            proj.DeviceDefinitions.RemoveAt(i);
            removedDefs++;
        }

        // ── 3. 回到原图，重建两棵树并落盘 ────────────────────────────────
        if (tabBefore != null && !ReferenceEquals(tabBefore, _currentTab) && OpenTabs.Contains(tabBefore))
        {
            await SwitchToTabSafelyAsync(tabBefore);
        }

        SaveCurrentWorkspaceToDisk();
        RefreshProjectTree();
        RefreshDeviceTree(force: true);
        RaisePropertyChanged(nameof(DeviceDefinitions));

        StatusText = deleted > 0
            ? $"已从图纸删除设备 {node.DisplayText}（{deleted} 处图元），并清除设备库记录 {removedDefs} 条。"
            : $"设备 {node.DisplayText} 未在图纸上找到对应图元，已清除设备库记录 {removedDefs} 条。";
        LogService.Instance.AddLog("ElectricalDesignView", StatusText, "notice");
    }

    /// <summary>
    /// 按 cell id 删除单个画布图元（顺带清掉挂在它上面的导线）。
    /// 前端 window.deleteCellById 与 Delete 键 / Ribbon「删除」共用同一套删除语义。
    /// </summary>
    private async Task<bool> DeleteCellByIdAsync(string? cellId)
    {
        if (string.IsNullOrWhiteSpace(cellId) || !IsCanvasReady) return false;
        try
        {
            var raw = await RunScriptAsync(
                $"window.deleteCellById({JsonSerializer.Serialize(cellId)});");
            var text = UnwrapScriptString(raw);
            return text.Contains("\"ok\":true") || text.Contains("\"ok\": true");
        }
        catch (Exception ex)
        {
            DiagLog($"[DeleteDevice] 删除图元 {cellId} 失败: {ex.Message}");
            return false;
        }
    }

    /// <summary>
    /// 设备导航器的一次完整重建：先把当前画布上的图元刷回 Tab（设备树是读 Tab.JsonContent 的），
    /// 再重建。切页签 / 手动刷新 / 放置元件后都走这里，保证「刚放的元件立刻能在树里看到」。
    /// </summary>
    private async Task RebuildDeviceTreeFromCanvasAsync()
    {
        try
        {
            await FlushActiveCanvasSoftAsync();
        }
        catch (Exception ex)
        {
            DiagLog($"[DeviceTree] 画布刷回失败: {ex.Message}");
        }
        RefreshDeviceTree(force: true);
        var total = DeviceTreeNodes.Sum(n => n.DeviceCount);
        StatusText = total == 0
            ? "设备导航器：当前工程还没有定义任何电气设备。"
            : $"设备导航器已刷新，共 {total} 个设备。";
    }

    /// <summary>
    /// 轻量刷回：把画布最新导出的 JSON 写进当前 Tab.JsonContent。
    /// ★ 与 FlushActiveCanvasToTabAsync 的唯一差别是**不重置 IsDirty**——
    ///   设备树刷新只是"读一下"，不该把「已修改」角标抹掉。
    /// </summary>
    private async Task FlushActiveCanvasSoftAsync()
    {
        if (_currentTab == null) return;
        var latest = await RequestExportJsonSyncAsync();
        if (IsValidDiagramExport(latest))
        {
            _currentTab.JsonContent = latest;
        }
    }

    /// <summary>
    /// ★★★ 复合设备深度展开（EPLAN 原厂级）★★★
    /// 把 <see cref="DeviceEntry.SubItems"/> 里**从真实图纸抽出来的**端子 / 母线连接点 /
    /// 电缆芯线挂到设备节点下，每项都带自己的 (TargetPageId, TargetCellId) —— 双击即可定位。
    /// ★ 子项全部来自工程数据（端子按 attrs.stripTag 归并、母线按 bolt* 连接点、
    ///   电缆按 cableCoreCount / colorMark* 芯线），**不再造写死的 1..4 / 1..15**。
    /// </summary>
        /// <summary>
    /// ★★★ 核心算法：按 IEC 81346 组装 EPLAN 设备导航树 ★★★
    /// 层级：工程项目 → （无结构标识符区 / = 高层代号 ➔ + 位置代号）→ - 设备
    /// ★ force=false 时若「设备」页签未激活则直接跳过（RefreshProjectTree 会高频调用本方法，
    ///   没必要每次去解析所有图纸的 JSON）。
    /// </summary>
    /// <summary>
    /// ★★ 2026-10-27：把**当前工程**图纸/设备库里实际用到的结构代号（=高层 / +位置）
    ///   汇总进本工程自己的 StructureManager（缺则补、不覆盖已有描述）。
    ///   背景：结构标识符管理原先是硬编码样例（GP/UP/SYS、GPDB/…），与图上用的 "2"/"CAB1"
    ///   毫无关系 ⇒ 用户看到"项目树和结构标识符管理两套数据、全是假的"；
    ///   另外**新工程必须是空清单**，由用户自己创建（不再预置样例）。
    ///   ⚠ 只扫 ActiveProject，绝不写 _fallbackStructureManager（否则会串到别的工程）。
    /// </summary>
    private void SyncStructureIdentifiersFromCanvas()
    {
        var proj = ActiveProject;
        if (proj == null) return;
        try
        {
            var his = new List<string>();
            var locs = new List<string>();
            void Scan(string? json)
            {
                if (string.IsNullOrEmpty(json)) return;
                foreach (Match m in Regex.Matches(json!, "\"higherLevel\"\\s*:\\s*\"([^\"]*)\""))
                    his.Add(m.Groups[1].Value);
                foreach (Match m in Regex.Matches(json!, "\"location\"\\s*:\\s*\"([^\"]*)\""))
                    locs.Add(m.Groups[1].Value);
            }
            var docTypes = new List<string>();
            foreach (var pg in proj.Pages)
            {
                Scan(pg.JsonContent);
                // ★ 2026-10-27 用户要求「高层/位置/文档类型/设备标识符严格关联」：
                //   页级结构（=高层 +位置 &文档类型）也是结构标识符库的一部分，
                //   图元的完整标识符 = =高层+位置&文档类型-位号。
                if (!string.IsNullOrWhiteSpace(pg.HigherLevel)) his.Add(pg.HigherLevel);
                if (!string.IsNullOrWhiteSpace(pg.Location)) locs.Add(pg.Location);
                if (!string.IsNullOrWhiteSpace(pg.DocType)) docTypes.Add(pg.DocType);
            }
            foreach (var def in proj.DeviceDefinitions)
            {
                his.Add(def.HigherLevel ?? "");
                locs.Add(def.Location ?? "");
            }
            // ★ 清理历史遗留的内置样例（老工程 json 里被落盘过的 GP/UP/SYS、GPDB/…）：
            //   仅当 **图纸/设备库从未使用** 且 **描述与内置样例完全一致** 时移除，
            //   用户自建或已被使用的条目一律保留。
            var usedHis = new HashSet<string>(his.Select(x => (x ?? "").Trim().ToUpperInvariant()));
            var usedLoc = new HashSet<string>(locs.Select(x => (x ?? "").Trim().ToUpperInvariant()));
            (string Code, string Desc)[] legacy =
            {
                ("GP", "公用电源380V"), ("UP", "仪表电源220V"), ("SYS", "主控系统"),
                ("GPDB", "公用电源配电箱"), ("UPDB", "仪表电源配电箱"), ("ACB", "报警控制箱"),
                ("BCB", "增压泵控制箱"), ("ZYB", "正压防爆控制柜"), ("AP1", "现场操作柱"),
                ("FIELD", "现场检测区"),
            };
            int purged = 0;
            foreach (var (code, desc) in legacy)
            {
                if (!usedHis.Contains(code.ToUpperInvariant()))
                {
                    var hit = proj.StructureManager.HigherLevelFunctions
                        .FirstOrDefault(x => string.Equals((x.Code ?? "").Trim(), code, StringComparison.OrdinalIgnoreCase)
                                          && string.Equals((x.Description ?? "").Trim(), desc, StringComparison.Ordinal));
                    if (hit != null) { proj.StructureManager.HigherLevelFunctions.Remove(hit); purged++; }
                }
                if (!usedLoc.Contains(code.ToUpperInvariant()))
                {
                    var hit2 = proj.StructureManager.MountingLocations
                        .FirstOrDefault(x => string.Equals((x.Code ?? "").Trim(), code, StringComparison.OrdinalIgnoreCase)
                                          && string.Equals((x.Description ?? "").Trim(), desc, StringComparison.Ordinal));
                    if (hit2 != null) { proj.StructureManager.MountingLocations.Remove(hit2); purged++; }
                }
            }
            if (purged > 0) DiagLog($"[Structure] 清理历史内置样例 {purged} 条（与图纸无关，避免出现假清单）");

            var added = proj.StructureManager.MergeCodes(his, locs, docTypes);
            if (added > 0)
            {
                DiagLog($"[Structure] 从图纸汇总结构代号 +{added} 条（= {proj.StructureManager.HigherLevelFunctions.Count} 个 / + {proj.StructureManager.MountingLocations.Count} 个）");
            }
        }
        catch (Exception ex)
        {
            DiagLog($"[Structure] 汇总结构代号失败: {ex.Message}");
        }
    }

    /// <summary>
    /// 刷新设备导航树（IEC 81346 层级）。
    /// ★ 2026-11-13：构建逻辑已上移 <see cref="ElectricalDeviceTreeBuilder"/> ——
    ///   本方法只保留**它真正该管的三件事**：页签守卫、先同步结构库、把结果挂进集合。
    ///   （这正是"先拆状态再搬逻辑"的分界：UI 状态留在 VM，纯数据变换进 Services。）
    /// </summary>
    public void RefreshDeviceTree(bool force = false)
    {
        if (!force && ActiveNavTab != 1) return;

        DeviceTreeNodes.Clear();
        var proj = ActiveProject;
        if (proj == null) return;
        // ★ 结构标识符库与图纸同一真源（用户实锤"两套数据、全是假的"）
        SyncStructureIdentifiersFromCanvas();

        DeviceTreeNodes.Add(ElectricalDeviceTreeBuilder.BuildProjectTree(
            proj,
            DeviceFilterIndex,
            // 符号类型 → 可读名（Breaker_1P → 断路器）；找不到返回空串，节点退回功能文本
            type => ComponentTemplates.FirstOrDefault(t => t.Id == type)?.Name ?? ""));
    }

    /// <summary>
    /// ★★★ 双击设备树上的具体设备（-U21 / -F1）→ 秒级切到它所在图纸，并在画布上
    ///     居中 + 金色闪烁高亮该元件，同时把选中上报给宿主（右侧属性面板同步）。★★★
    /// </summary>
    private async Task ExecuteLocateDeviceAsync(DeviceTreeNode? node)
    {
        if (node == null) return;

        // ★ 可定位的不只是设备本体：端子排展开出来的端子、母线连接点、电缆芯线都带着
        //   自己那一格的 (TargetPageId, TargetCellId)，双击即跳到对应图元。
        //   结构节点（项目 / 高层 / 位置）没有落点，走下面的提示分支。
        if (!node.CanLocate)
        {
            StatusText = node.IsPlaced
                ? $"「{node.DisplayText}」是结构节点，本身不对应画布图元（请展开后双击具体设备）。"
                : $"设备 {node.DisplayText} 目前只在「工程设备库」里有定义，还没放置到图纸上。";
            return;
        }

        if (!IsCanvasReady) return;

        var proj = ActiveProject;
        var page = proj?.Pages.FirstOrDefault(p => p.Id == node.TargetPageId)
                   ?? OpenTabs.FirstOrDefault(t => t.Id == node.TargetPageId);
        if (page == null)
        {
            StatusText = $"定位失败：工程里已找不到设备 {node.DisplayText} 所在的图纸。";
            return;
        }

        // ★ 目标页不在 Tab 栏 → 先挂回（与双击工程树节点 / 关联参考跳转同一条路径），
        //   否则画布不会加载该页，后面必然扑空。
        if (!OpenTabs.Contains(page))
        {
            await FlushActiveCanvasSoftAsync();
            RegisterTabToActiveProject(page);
            RefreshProjectTree();
        }
        await SwitchToTabSafelyAsync(page);

        // ★ 有界重试：刚切页时画布可能还没渲染完首帧，定位会扑空（同关联参考跳转的节奏）
        var idJson = JsonSerializer.Serialize(node.TargetCellId ?? "");
        var labelJson = JsonSerializer.Serialize(node.DisplayText ?? node.Name ?? "");
        var delay = 250;
        for (var attempt = 0; attempt < 3; attempt++)
        {
            await Task.Delay(delay);
            delay = 400;
            var raw = await RunScriptAsync(
                $"window.focusCellByIdOrLabel({idJson}, {labelJson});");
            var text = UnwrapScriptString(raw);
            if (text.Contains("\"ok\":true") || text.Contains("\"ok\": true"))
            {
                StatusText = $"已定位设备 {node.DisplayText}（{page.FullPagePath}）";
                return;
            }
        }

        StatusText = $"已切到图纸 {page.FullPagePath}，但该页未找到设备 {node.DisplayText}。";
    }

        #endregion

    #region 符号变量


    // ★★★ 符号变量 (默认 "变量 A", 可选 变量 A ~ 变量 H) ★★★
    private string _variant = "变量 A";
    public string Variant
    {
        get => _variant;
        set => SetProperty(ref _variant, value);
    }

    // 8 个标准变量下拉列表 (100% 对应截图)
    public List<string> VariantOptions { get; } = new()
    {
        "变量 A",
        "变量 B",
        "变量 C",
        "变量 D",
        "变量 E",
        "变量 F",
        "变量 G",
        "变量 H"
    };


    #endregion
}
