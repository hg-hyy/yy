using System.Collections.ObjectModel;
using System.IO;
using System.Text;
using System.Windows;
using Core.Models;
using ElectricalModule.Views;
using Microsoft.Win32;

namespace ElectricalModule.ViewModels;

/// <summary>
/// 「属性(元件): 常规设备」对话框 VM —— 4 大 EPLAN Tab（线圈 / 显示 / 符号数据 / 部件）
/// + 第 5 Tab「元件(画布)」（右侧属性面板合并版，需求3）。
/// 标杆形态：View 零逻辑（UserControl + AutoWireViewModel），交互全在 VM。
/// ★ 非模态 Prism Show（禁 ShowDialog：嵌套消息循环阻断 WebView2 通信会触发
///   EmbeddedBrowserWebView.dll 看门狗杀进程，0x80000003，用户实锤）。
///
/// 三种使用场景（经 DialogParameters 区分）：
///   1) 放置元件后（PlacementMode=true）：编辑刚放上图元的位号/结构代号/属性，确定落画布；
///   2) 双击元件 / 属性按钮（SelectedComponent=右侧面板同一实例）：即时编辑即时回写；
///   3) 功能定义建档（DefinitionMode=true）：编辑后将数据交调用方入设备库，不碰画布。
/// </summary>
public class DevicePropertiesDialogViewModel : BindableBase, IDialogAware
{
    private readonly IDialogService _dialogService;
    private ElectricalDesignViewModel? _host;

    public DevicePropertiesDialogViewModel(IDialogService dialogService)
    {
        _dialogService = dialogService;

        // ★ 符号变量「实时预览」：Model.Variant 一改就立刻下发排版重排，
        //   不必等用户点「确定」（EPLAN 里换变量的体验就是所见即所得）。
        Model.PropertyChanged += OnModelPropertyChanged;
        OkCommand = new DelegateCommand(OnOk);
        CancelCommand = new DelegateCommand(() => RequestClose.Invoke(new DialogResult(ButtonResult.Cancel)));
        ApplyCommand = new DelegateCommand(OnApply);
        ApplyCabinetPresetCommand = new DelegateCommand(() =>
        {
            if (SelectedCabinetType == null || string.IsNullOrEmpty(SelectedCabinetType.Key)) return;
            GlandTop = SelectedCabinetType.Top;
            GlandBottom = SelectedCabinetType.Bottom;
            GlandLeft = SelectedCabinetType.Left;
            GlandRight = SelectedCabinetType.Right;
        });
        EditFullDeviceTagCommand = new DelegateCommand(OnEditFullDeviceTag);

        // ── 「元件(画布)」Tab 命令（合并右侧属性面板，需求3） ──
        SaveCanvasPropsCommand = new DelegateCommand(OnSaveCanvasProps);
        PickHigherLevelCommand = new DelegateCommand(OnPickHigherLevel);
        PickLocationCommand = new DelegateCommand(OnPickLocation);
        AddCanvasAttributeCommand = new DelegateCommand(() =>
            CanvasComponent?.Attributes.Add(new AttributeRow { Key = "属性名", Value = "" }));
        RemoveCanvasAttributeCommand = new DelegateCommand<AttributeRow>(row =>
        {
            if (row != null) CanvasComponent?.Attributes.Remove(row);
        });

        // ── 「显示」Tab 命令（真实图形参数，需求2） ──
        RotateLeftCommand = new DelegateCommand(() => OnRotate(-90));
        RotateRightCommand = new DelegateCommand(() => OnRotate(90));
        ResetDisplayCommand = new DelegateCommand(OnResetDisplay);

        // ── 「部件」Tab 命令（订货号 / 部件汇总表，需求3） ──
        AddPartCommand = new DelegateCommand(OnAddPart);
        RemovePartCommand = new DelegateCommand(OnRemovePart);
        GeneratePartsSummaryCommand = new DelegateCommand(OnGeneratePartsSummary);
    }

    private DeviceFullPropertyModel _model = new();
    public DeviceFullPropertyModel Model
    {
        get => _model;
        private set
        {
            if (value == null || ReferenceEquals(_model, value)) return;
            // 换实例时把「符号变量实时预览」的监听挪到新实例上，否则开窗后换模型会断订阅
            _model.PropertyChanged -= OnModelPropertyChanged;
            SetProperty(ref _model, value);
            _model.PropertyChanged += OnModelPropertyChanged;
            // ★ 转发集合必须随 Model 实例更换重新求值：
            //   Prism DialogService 先装配 DataContext + window.Content（绑定此刻求值，
            //   捕获的是默认 Model 的集合实例），之后才调 OnDialogOpened 替换 Model。
            //   不补通知的话，DataGrid 的 ItemsSource 永远指向旧集合 ——
            //   「新增部件」只写进新 Model.Parts，左侧 BOM 表格毫无反应（用户实锤"部件添加无效"）。
            RaisePropertyChanged(nameof(Parts));
            RaisePropertyChanged(nameof(ExtendedProperties));
        }
    }

    /// <summary>
    /// 符号变量（Variant A~H）实时预览：下拉一换立刻重排画布文字，无需点「确定」。
    /// ★ 只发排版，不落盘；且只改「设备标识符 / 关联参考」的位置与镜像，不动图元方向。
    /// </summary>
    private void OnModelPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(DeviceFullPropertyModel.Variant)) return;
        if (_suppressVariantPreview) return;   // 开窗回显阶段不触发预览（否则闪一下 + 刷状态栏）
        if (IsDefinitionMode || CanvasComponent == null) return;

        CanvasComponent.SymbolVariant = Model.Variant;
        if (_host != null) _ = _host.PreviewSymbolVariantAsync(CanvasComponent.Id, Model.Variant);
        StatusMessage = $"符号变量 {Model.Variant} 已实时预览（点「确定」落画布）";
    }

    /// <summary>开窗回显符号变量时抑制一次实时预览（值本来就来自画布，重发无意义）。</summary>
    private bool _suppressVariantPreview;

    public ObservableCollection<ProjectPropertyRow> ExtendedProperties => Model.ExtendedProperties;

    public ObservableCollection<ComponentPartRow> Parts => Model.Parts;

    private string _displayTag = "";
    public string DisplayTag
    {
        get => _displayTag;
        set => SetProperty(ref _displayTag, value);
    }

    private string _fullDeviceTag = "";
    public string FullDeviceTag
    {
        get => _fullDeviceTag;
        set => SetProperty(ref _fullDeviceTag, value);
    }

    private string _connectionPoints = "";
    public string ConnectionPoints
    {
        get => _connectionPoints;
        set => SetProperty(ref _connectionPoints, value);
    }

    private string _techParam = "";
    public string TechParam
    {
        get => _techParam;
        set => SetProperty(ref _techParam, value);
    }

    private string _functionText = "";
    public string FunctionText
    {
        get => _functionText;
        set => SetProperty(ref _functionText, value);
    }

    private bool _isMainFunction;
    public bool IsMainFunction
    {
        get => _isMainFunction;
        set => SetProperty(ref _isMainFunction, value);
    }

    // ────────────────────────────────────────────────────────────────────────
    // 「元件(画布)」Tab：右侧属性面板合并（需求3）
    // ────────────────────────────────────────────────────────────────────────

    /// <summary>画布元件实况（放置/双击场景=调用方同一实例；建档场景=临时实例）。</summary>
    private SelectedComponentInfo? _canvasComponent;
    public SelectedComponentInfo? CanvasComponent
    {
        get => _canvasComponent;
        private set
        {
            if (SetProperty(ref _canvasComponent, value))
            {
                RaisePropertyChanged(nameof(IsCanvasMode));
                RaisePropertyChanged(nameof(IsTerminalCanvas));
                RaisePropertyChanged(nameof(IsDisplayEditable));
                // ★ 插头号段是否出现取决于这个 —— 画布实况一变就要重算
                RaisePropertyChanged(nameof(IsPlcIo));
                RaisePropertyChanged(nameof(IsPlcIoAnalog));
            }
        }
    }

    /// <summary>放置元件场景（显示「不再显示此对话框」）。</summary>
    private bool _isPlacementMode;
    public bool IsPlacementMode
    {
        get => _isPlacementMode;
        private set => SetProperty(ref _isPlacementMode, value);
    }

    /// <summary>功能定义建档场景（不回写画布，数据交调用方入设备库）。</summary>
    private bool _isDefinitionMode;
    public bool IsDefinitionMode
    {
        get => _isDefinitionMode;
        private set => SetProperty(ref _isDefinitionMode, value);
    }

    private bool _suppressNext;
    /// <summary>勾选后：本次放置之后不再自动弹窗（放置场景专用）。</summary>
    public bool SuppressNext
    {
        get => _suppressNext;
        set => SetProperty(ref _suppressNext, value);
    }

    /// <summary>画布编辑模式可见性（有 CanvasComponent 即显示第 5 Tab）。</summary>
    public bool IsCanvasMode => CanvasComponent != null;

    /// <summary>端子专属编辑区可见性。</summary>
    public bool IsTerminalCanvas => CanvasComponent?.IsTerminalSelected == true;

    /// <summary>放置元件时图元的可读名（如「QF 三极断路器 (3P)」/「中断点」/「T 节点」）。</summary>
    private string _symbolName = "";
    public string SymbolName
    {
        get => _symbolName;
        private set
        {
            if (SetProperty(ref _symbolName, value))
                RaisePropertyChanged(nameof(ComponentTabHeader));
        }
    }

    /// <summary>
    /// ★ 第一个 Tab 的标题 = **元件名称**（用户要求：放什么元件，第一个 Tab 就叫什么）。
    ///   取值优先级：SymbolName（调用方解析好的可读名）→ 画布实例的 SymbolName → 符号类型 Id → "元件"。
    /// </summary>
    public string ComponentTabHeader
    {
        get
        {
            if (!string.IsNullOrWhiteSpace(SymbolName)) return SymbolName;
            if (!string.IsNullOrWhiteSpace(CanvasComponent?.SymbolName)) return CanvasComponent!.SymbolName;
            if (!string.IsNullOrWhiteSpace(CanvasComponent?.SymbolType)) return CanvasComponent!.SymbolType!;
            return "元件";
        }
    }

    private bool _isCanvasTabSelected;
    /// <summary>「元件(画布)」Tab 默认选中（放置/建档场景开窗即聚焦到它）。</summary>
    public bool IsCanvasTabSelected
    {
        get => _isCanvasTabSelected;
        set => SetProperty(ref _isCanvasTabSelected, value);
    }

    // ────────────────────────────────────────────────────────────────────────
    // 「显示」Tab：真实图形参数（需求2）
    //   左侧「属性排列 (P)」列表 = 分段导航（EPLAN 式）：点哪段右侧就编辑哪段，
    //   不再是无反应的花瓶（用户实锤"点击无效"）。
    //   分段集合随场景过滤：建档场景（DefinitionMode）没有画布图元，
    //   位号/规格排版、方向角度三段没有真实数据可编辑 → 不进列表。
    // ────────────────────────────────────────────────────────────────────────

    public const string SectionIdentifier = "设备标识符 (显示)";
    public const string SectionLabel = "位号排版 (Label)";
    public const string SectionSpec = "规格排版 (Spec)";
    public const string SectionRotation = "方向 / 角度";
    public const string SectionTechText = "技术参数 / 功能文本";
    public const string SectionLocation = "装配地点 / 位置代号";
    // ★ 2026-10-23 用户要求：属性排列新增 尺寸 / 线宽 / 线颜色 / XY 坐标
    public const string SectionSize = "尺寸";
    public const string SectionLineWidth = "线宽";
    public const string SectionLineColor = "线颜色";
    public const string SectionPosition = "XY 坐标";
    /// <summary>★ 只有带插头号的元件（分布式 PLC IO）才出现在属性排列里。</summary>
    public const string SectionPlugNumber = "PLC 插头号";

    /// <summary>左侧属性排列列表项（随场景过滤；建档场景剔除画布图形三段）。</summary>
    public ObservableCollection<string> DisplaySectionItems { get; } = new();

    private string _activeDisplaySection = SectionLabel;

    /// <summary>当前编辑的分段（ListBox.SelectedItem 双向绑定；空值忽略——绑定求值期列表还是空的）。</summary>
    public string ActiveDisplaySection
    {
        get => _activeDisplaySection;
        set
        {
            if (string.IsNullOrEmpty(value)) return;
            if (SetProperty(ref _activeDisplaySection, value))
            {
                RaisePropertyChanged(nameof(IsSectionIdentifier));
                RaisePropertyChanged(nameof(IsSectionLabel));
                RaisePropertyChanged(nameof(IsSectionSpec));
                RaisePropertyChanged(nameof(IsSectionRotation));
                RaisePropertyChanged(nameof(IsSectionTechText));
                RaisePropertyChanged(nameof(IsSectionLocation));
                RaisePropertyChanged(nameof(IsSectionSize));
                RaisePropertyChanged(nameof(IsSectionLineWidth));
                RaisePropertyChanged(nameof(IsSectionLineColor));
                RaisePropertyChanged(nameof(IsSectionPosition));
                RaisePropertyChanged(nameof(IsSectionPlugNumber));
            }
        }
    }

    public bool IsSectionIdentifier => ActiveDisplaySection == SectionIdentifier;
    public bool IsSectionLabel => ActiveDisplaySection == SectionLabel;
    public bool IsSectionSpec => ActiveDisplaySection == SectionSpec;
    public bool IsSectionRotation => ActiveDisplaySection == SectionRotation;
    public bool IsSectionTechText => ActiveDisplaySection == SectionTechText;
    public bool IsSectionLocation => ActiveDisplaySection == SectionLocation;
    public bool IsSectionSize => ActiveDisplaySection == SectionSize;
    public bool IsSectionLineWidth => ActiveDisplaySection == SectionLineWidth;
    public bool IsSectionLineColor => ActiveDisplaySection == SectionLineColor;
    public bool IsSectionPosition => ActiveDisplaySection == SectionPosition;
    public bool IsSectionPlugNumber => ActiveDisplaySection == SectionPlugNumber;

    // ────────────────────────────────────────────────────────────────────────
    // ★★ 2026-11-14 用户需求：属性弹窗增加「PLC 插头号」编辑项 ——
    //    **只有双击 / 放置 PLC IO 时才显示**（即选中载荷 `isPlcIo=true`），其他元件不显示。
    //    插头号 = 画布 `pinText` 丝印（`-X10:6`），与「连接点代号 = 端口标签 = PLC 地址」是两回事。
    //    段列表在 RebuildDisplaySections 里按 IsPlcIo 过滤；保存走 ApplyCanvasSideEffects
    //    （未改过就不下发，同坐标的处理，避免把空值写回去）。
    // ────────────────────────────────────────────────────────────────────────

    /// <summary>该元件是否带 PLC 插头号（决定「PLC 插头号」段是否出现）。</summary>
    public bool IsPlcIo => CanvasComponent?.IsPlcIo == true;

    private string _plugNumber = "";
    public string PlugNumber
    {
        get => _plugNumber;
        set
        {
            if (_initialPlugNumber == null) _initialPlugNumber = value;
            SetProperty(ref _plugNumber, value);
        }
    }

    /// <summary>开窗时的插头号（null = 还没从画布实况赋过值）。</summary>
    private string? _initialPlugNumber;

    /// <summary>插头号是否被用户改过（没改就绝不下发，防"空值覆盖"）。</summary>
    private bool IsPlugNumberEdited => _initialPlugNumber != null
        && !string.Equals((PlugNumber ?? "").Trim(), (_initialPlugNumber ?? "").Trim(), StringComparison.Ordinal);

    // ────────────────────────────────────────────────────────────────────────
    // ★★ 第二个插头号：**只有模拟量（AI / AQ）才有**。
    //   同一通道两个端子，连接点代号相同（AIW16 / AIW16）、插头号不同（-X10:4 / -X10:5）。
    //   数字量只有一个端口，IsPlcIoAnalog=false ⇒ 第二个输入框整块不渲染。
    // ────────────────────────────────────────────────────────────────────────

    /// <summary>该元件是否模拟量双端口 IO（决定第二个插头号输入框是否出现）。</summary>
    public bool IsPlcIoAnalog => IsPlcIo && CanvasComponent?.HasPlugNumber2 == true;

    private string _plugNumber2 = "";
    public string PlugNumber2
    {
        get => _plugNumber2;
        set
        {
            if (_initialPlugNumber2 == null) _initialPlugNumber2 = value;
            SetProperty(ref _plugNumber2, value);
        }
    }

    private string? _initialPlugNumber2;

    private bool IsPlugNumber2Edited => _initialPlugNumber2 != null
        && !string.Equals((PlugNumber2 ?? "").Trim(), (_initialPlugNumber2 ?? "").Trim(), StringComparison.Ordinal);

    private double _lineWidth = 0.5;
    public double LineWidth { get => _lineWidth; set => SetProperty(ref _lineWidth, value); }

    private string _lineColor = "#38BDF8";
    public string LineColor { get => _lineColor; set => SetProperty(ref _lineColor, value); }

    // ★★ 开窗坐标快照（首次赋值即画布实况）：
    //   历史 bug（2026-11-14 用户报障）—— 前端 `notifyWpfNodeUpdated` 的 nodeSelected 载荷
    //   漏了 posX/posY，宿主 `HandleNodeSelected` 读不到就当 0 存进 SelectedComponentInfo，
    //   弹窗显示 0,0，点「确定」无条件 setComponentPosition ⇒ 元件被搬到原点。
    //   前端已修（canvasGeomOf 单一口径）；这里再加一道兜底：**用户没改坐标就不下发位置**，
    //   即使将来某条上报路径又漏字段，也不会把图元挪走。
    private double _initialPosX = double.NaN;
    private double _initialPosY = double.NaN;

    private double _positionX;
    public double PositionX
    {
        get => _positionX;
        set
        {
            if (double.IsNaN(_initialPosX)) _initialPosX = value;
            SetProperty(ref _positionX, value);
        }
    }

    private double _positionY;
    public double PositionY
    {
        get => _positionY;
        set
        {
            if (double.IsNaN(_initialPosY)) _initialPosY = value;
            SetProperty(ref _positionY, value);
        }
    }

    /// <summary>坐标是否被用户改过（没改就绝不下发 setComponentPosition）。</summary>
    private bool IsPositionEdited =>
        !double.IsNaN(_initialPosX) && !double.IsNaN(_initialPosY) &&
        (Math.Abs(PositionX - _initialPosX) > 1e-6 || Math.Abs(PositionY - _initialPosY) > 1e-6);

    /// <summary>按场景重建左侧分段列表；当前分段不在列表里时回落第一项。</summary>
    private void RebuildDisplaySections()
    {
        DisplaySectionItems.Clear();
        DisplaySectionItems.Add(SectionIdentifier);
        if (!IsDefinitionMode)
        {
            DisplaySectionItems.Add(SectionLabel);
            DisplaySectionItems.Add(SectionSpec);
            DisplaySectionItems.Add(SectionRotation);
        }
        DisplaySectionItems.Add(SectionTechText);
        DisplaySectionItems.Add(SectionLocation);

        // ★ PLC 插头号：**只有带插头号的元件**（分布式 PLC IO）才有这一段 ——
        //   双击 / 放置 PLC IO 时出现，其他元件整段不显示（用户 2026-11-14 需求）。
        if (!IsDefinitionMode && IsPlcIo) DisplaySectionItems.Add(SectionPlugNumber);

        // ★ 尺寸 / 线宽 / 线颜色 / XY 坐标：仅画布编辑场景（非建档）；尺寸仅控制箱/矩形元件
        if (!IsDefinitionMode)
        {
            if (IsSizeEditable) DisplaySectionItems.Add(SectionSize);
            DisplaySectionItems.Add(SectionLineWidth);
            DisplaySectionItems.Add(SectionLineColor);
            DisplaySectionItems.Add(SectionPosition);
        }

        if (!DisplaySectionItems.Contains(ActiveDisplaySection))
            ActiveDisplaySection = DisplaySectionItems[0];
        else
            // 值没变也推一次：让 ListBox 的选中态与右侧分段保持同步
            // （Prism 先装配 Content 时列表还是空的，选中态要等 items 就位后补）
            RaisePropertyChanged(nameof(ActiveDisplaySection));
    }

    /// <summary>装配地点 / 位置代号（+，画布实况；「显示」Tab 可编辑，SaveModel 回写画布实例）。</summary>
    private string _mountingLocation = "";
    public string MountingLocation
    {
        get => _mountingLocation;
        set => SetProperty(ref _mountingLocation, value);
    }

    // ────────────────────────────────────────────────────────────────────────
    // 「符号数据/功能数据」Tab：真实连接点图示
    //   替换旧版硬编码的「线圈方框 + 1/2 引脚」假图例（任何元件都画线圈 = 假数据实锤）。
    //   数据源 = SelectedComponentInfo.Ports（前端 getCellDisplayInfo 的 ports 真实回读），
    //   按端口组（top/bottom/left/right…）分行显示真实连接点名。
    // ────────────────────────────────────────────────────────────────────────

    /// <summary>真实连接点分组（端口组 → 连接点名列表）。</summary>
    public ObservableCollection<SymbolPortGroupRow> SymbolPortGroups { get; } = new();

    /// <summary>是否有连接点图示数据（控制占位提示显隐）。</summary>
    public bool HasSymbolPorts => SymbolPortGroups.Count > 0;

    private string _symbolPortHint = "";

    /// <summary>无连接点数据时的占位说明（分场景说真话，不画假图例）。</summary>
    public string SymbolPortHint
    {
        get => _symbolPortHint;
        private set => SetProperty(ref _symbolPortHint, value);
    }

    /// <summary>按真实端口重建连接点图示（group 分组；无组名/非常规组名归「其它」，不丢数据）。</summary>
    private void RebuildSymbolPorts()
    {
        SymbolPortGroups.Clear();
        var ports = CanvasComponent?.Ports;
        if (ports != null && ports.Count > 0)
        {
            foreach (var grp in new[] { "top", "bottom", "left", "right" })
            {
                var names = ports
                    .Where(p => string.Equals(p.Group, grp, StringComparison.OrdinalIgnoreCase))
                    .Select(p => p.Name)
                    .Where(n => !string.IsNullOrWhiteSpace(n))
                    .ToArray();
                if (names.Length == 0) continue;
                SymbolPortGroups.Add(new SymbolPortGroupRow
                {
                    GroupLabel = grp switch
                    {
                        "top" => "上",
                        "bottom" => "下",
                        "left" => "左",
                        "right" => "右",
                        _ => grp
                    },
                    PortNames = string.Join("  ", names)
                });
            }

            // 无组名 / 非常规组名的端口也列出来（如 sys_gland / aux_port）
            var known = new[] { "top", "bottom", "left", "right" };
            var others = ports
                .Where(p => !known.Contains(p.Group ?? "", StringComparer.OrdinalIgnoreCase))
                .Select(p => string.IsNullOrWhiteSpace(p.Group) ? p.Name : p.Group + ":" + p.Name)
                .Where(n => !string.IsNullOrWhiteSpace(n))
                .ToArray();
            if (others.Length > 0)
                SymbolPortGroups.Add(new SymbolPortGroupRow { GroupLabel = "其它", PortNames = string.Join("  ", others) });
        }

        SymbolPortHint = SymbolPortGroups.Count > 0
            ? ""
            : (IsDefinitionMode ? "（建档场景未选符号，无连接点图示）" : "（该符号无连接点数据）");
        RaisePropertyChanged(nameof(HasSymbolPorts));
    }

    /// <summary>是否有画布实况（决定「显示」Tab 是否可编辑 / 是否能应用到画布）。</summary>
    public bool IsDisplayEditable => CanvasComponent != null;

    /// <summary>显示 Tab 内联状态提示（替代阻塞式 MessageBox，避免模态消息循环阻断 WebView2）。</summary>
    private string _statusMessage = "";
    public string StatusMessage
    {
        get => _statusMessage;
        private set => SetProperty(ref _statusMessage, value);
    }

    // ────────────────────────────────────────────────────────────────────────
    // 「部件」Tab：部件分配 / 订货号 / 部件汇总表（需求3）
    // ────────────────────────────────────────────────────────────────────────

    private ComponentPartRow? _selectedPart;
    /// <summary>当前选中的部件行（右侧「部件参考数据」随其联动）。</summary>
    public ComponentPartRow? SelectedPart
    {
        get => _selectedPart;
        set => SetProperty(ref _selectedPart, value);
    }

    // ══════════ 「控制箱」Tab（2026-10-23 合并自独立控制箱属性弹窗） ══════════
    //   仅当放置/双击的是系统符号（控制箱）时显示：顶部箱型下拉，底部各侧格兰头数量。
    //   尺寸在「显示」Tab（IsSizeEditable）。

    /// <summary>控制箱类型下拉项（键 + 显示名 + 该箱型默认各侧格兰头数）。</summary>
    public sealed class CabinetTypeOption
    {
        public string Key { get; init; } = "";
        public string Display { get; init; } = "";
        public int Top { get; init; }
        public int Bottom { get; init; }
        public int Left { get; init; }
        public int Right { get; init; }
    }

    private static readonly CabinetTypeOption CustomOption = new() { Key = "", Display = "（自定义）" };

    public List<CabinetTypeOption> CabinetTypeOptions { get; } = new()
    {
        CustomOption,
        new() { Key = "APJB-01", Display = "仪表电源接线箱 APJB-01（上1/下8）", Top = 1, Bottom = 8 },
        new() { Key = "UPDB", Display = "仪表电源配电箱 UPDB（上2/下6）", Top = 2, Bottom = 6 },
        new() { Key = "PZ", Display = "正压柜 PZ（上2/下2）", Top = 2, Bottom = 2 },
        new() { Key = "JB", Display = "接线盒 JB（下2）", Bottom = 2 },
        new() { Key = "EJB-01", Display = "通信信号接线箱 EJB-01（上1/下6）", Top = 1, Bottom = 6 },
        new() { Key = "AP1", Display = "操作柱 AP1（下1）", Bottom = 1 },
        new() { Key = "GDS-01", Display = "GDS信号接线箱 GDS-01（上1/下8）", Top = 1, Bottom = 8 },
        new() { Key = "DJB-01", Display = "数字信号接线箱 DJB-01（上1/下12）", Top = 1, Bottom = 12 },
        new() { Key = "UPJB-01", Display = "公用电源接线箱 UPJB-01（上1/下8）", Top = 1, Bottom = 8 },
        new() { Key = "GPDB", Display = "公用电源配电箱 GPDB（上2/下10）", Top = 2, Bottom = 10 },
        new() { Key = "ACB", Display = "报警控制箱 ACB（上2/下4）", Top = 2, Bottom = 4 },
        new() { Key = "BCB", Display = "增压泵控制箱 BCB（上1/下3）", Top = 1, Bottom = 3 },
        new() { Key = "MCB", Display = "电机控制柜 MCB（上1/下3）", Top = 1, Bottom = 3 },
    };

    private bool _isCabinetMode;
    /// <summary>控制箱 Tab 可见性（放置/双击控制箱时为 true）。</summary>
    public bool IsCabinetMode
    {
        get => _isCabinetMode;
        set => SetProperty(ref _isCabinetMode, value);
    }

    private bool _isCabinetTabSelected;
    /// <summary>双击控制箱时打开对话框即选中「控制箱」Tab。</summary>
    public bool IsCabinetTabSelected
    {
        get => _isCabinetTabSelected;
        set => SetProperty(ref _isCabinetTabSelected, value);
    }

    private bool _isSizeEditable;
    /// <summary>「显示」Tab 的尺寸区可见性（控制箱/矩形元件）。</summary>
    public bool IsSizeEditable
    {
        get => _isSizeEditable;
        set => SetProperty(ref _isSizeEditable, value);
    }

    private CabinetTypeOption _selectedCabinetType = CustomOption;
    public CabinetTypeOption SelectedCabinetType
    {
        get => _selectedCabinetType;
        set
        {
            if (SetProperty(ref _selectedCabinetType, value) && value != null && !string.IsNullOrEmpty(value.Key))
            {
                // 选箱型：带出该箱型默认格兰头数量（用户仍可再改）
                GlandTop = value.Top;
                GlandBottom = value.Bottom;
                GlandLeft = value.Left;
                GlandRight = value.Right;
            }
        }
    }

    private string _cabinetTypeKey = "";
    public string CabinetTypeKey { get => _cabinetTypeKey; set => SetProperty(ref _cabinetTypeKey, value); }

    private double _cabinetWidth = 220;
    public double CabinetWidth { get => _cabinetWidth; set => SetProperty(ref _cabinetWidth, value); }

    private double _cabinetHeight = 76;
    public double CabinetHeight { get => _cabinetHeight; set => SetProperty(ref _cabinetHeight, value); }

    private int _glandTop;
    public int GlandTop
    {
        get => _glandTop;
        set { if (SetProperty(ref _glandTop, value)) RaisePropertyChanged(nameof(GlandTotalText)); }
    }

    private int _glandBottom;
    public int GlandBottom
    {
        get => _glandBottom;
        set { if (SetProperty(ref _glandBottom, value)) RaisePropertyChanged(nameof(GlandTotalText)); }
    }

    private int _glandLeft;
    public int GlandLeft
    {
        get => _glandLeft;
        set { if (SetProperty(ref _glandLeft, value)) RaisePropertyChanged(nameof(GlandTotalText)); }
    }

    private int _glandRight;
    public int GlandRight
    {
        get => _glandRight;
        set { if (SetProperty(ref _glandRight, value)) RaisePropertyChanged(nameof(GlandTotalText)); }
    }

    public string GlandTotalText =>
        $"格兰头总数：{GlandTop + GlandBottom + GlandLeft + GlandRight} 个" +
        $"（上 {GlandTop} / 下 {GlandBottom} / 左 {GlandLeft} / 右 {GlandRight}）";

    public DelegateCommand OkCommand { get; }
    public DelegateCommand CancelCommand { get; }
    public DelegateCommand ApplyCommand { get; }
    public DelegateCommand ApplyCabinetPresetCommand { get; }
    public DelegateCommand EditFullDeviceTagCommand { get; }
    public DelegateCommand SaveCanvasPropsCommand { get; }
    public DelegateCommand PickHigherLevelCommand { get; }
    public DelegateCommand PickLocationCommand { get; }
    public DelegateCommand AddCanvasAttributeCommand { get; }
    public DelegateCommand<AttributeRow> RemoveCanvasAttributeCommand { get; }

    // 「显示」Tab（需求2）
    public DelegateCommand RotateLeftCommand { get; }
    public DelegateCommand RotateRightCommand { get; }
    public DelegateCommand ResetDisplayCommand { get; }

    // 「部件」Tab（需求3）
    public DelegateCommand AddPartCommand { get; }
    public DelegateCommand RemovePartCommand { get; }
    public DelegateCommand GeneratePartsSummaryCommand { get; }

    /// <summary>
    /// ★ 2026-10-28：从完整设备标识符解析结构代号（与 ElectricalDesignViewModel.ExtractStructureCode
    ///   / 前端 __rebuildFullTagText 同口径）。'=高层+位置-位号' 的三段，找不到对应标记返回空串。
    /// </summary>
    private static string ExtractStructCode(string? fullTag, char marker)
    {
        if (string.IsNullOrWhiteSpace(fullTag)) return "";
        var start = fullTag!.IndexOf(marker);
        if (start < 0) return "";
        var rest = fullTag.Substring(start + 1);
        var end = rest.IndexOfAny(new[] { '=', '+', '-', '&' });
        return (end < 0 ? rest : rest.Substring(0, end)).Trim();
    }

    private void SaveModel()
    {
        Model.DisplayTag = DisplayTag?.Trim() ?? "";
        Model.ConnectionPoints = ConnectionPoints?.Trim() ?? "";
        Model.TechParam = TechParam?.Trim() ?? "";
        Model.FunctionText = FunctionText?.Trim() ?? "";
        Model.IsMainFunction = IsMainFunction;

        // 画布实例的结构代号/功能文本同步进 Model（报表与关联参考消费同一份）
        if (CanvasComponent != null)
        {
            // ★ 「线圈」Tab 的位号 / 连接点代号 / 技术参数同样落到画布实例，
            //   保证每个 Tab 都真正可用（不是只读摆设）。
            if (!string.IsNullOrWhiteSpace(DisplayTag))
                CanvasComponent.Name = DisplayTag.TrimStart('-');

            CanvasComponent.FunctionText = FunctionText?.Trim() ?? "";
            // 「显示」Tab「装配地点 / 位置代号」编辑回写（+ 位置代号，随 updateCellStructure 落 cell data）
            // ★★ 2026-10-27 用户实锤「改了不生效」：结构代号里的「位置代号 (+)」与"装配地点(描述性)"是两个字段，
            //   旧实现用 VM 的开窗快照反写 CanvasComponent.MountingLocation，会把结构对话框刚设的值覆盖回旧值。
            //   现在：结构代号只由 FullDeviceTagDialog / 选择器维护；"装配地点(描述性)"落属性表，互不污染。
            UpsertCanvasAttribute("装配地点", MountingLocation);

            // ★★ 2026-10-28 用户报「QF0 属性弹窗修改结构标识符无效」：
            //   上面 2026-10-27 的规则把"结构代号只由 ... 弹窗维护"写死了 ⇒ SaveModel 完全忽略
            //   文本框里用户手改的 FullDeviceTag，直接编辑必然无效（用户实锤）。
            //   现在按用户定版改为：**文本框也是合法编辑入口**，与 ... 弹窗同权重。
            //   判据：VM 的 FullDeviceTag 与画布实例当前值不同 ⇒ 视为手改 ⇒ 解析回写 h/l/位号。
            try
            {
                var vmTag = (FullDeviceTag ?? "").Trim();
                var curTag = (CanvasComponent.FullDeviceTag ?? "").Trim();
                if (vmTag.Length > 0 && !string.Equals(vmTag, curTag, StringComparison.OrdinalIgnoreCase))
                {
                    var h = ExtractStructCode(vmTag, '=');
                    var l = ExtractStructCode(vmTag, '+');
                    var dash = vmTag.IndexOf('-');
                    var nm = dash >= 0 ? vmTag.Substring(dash + 1).Trim() : "";
                    if (nm.Length == 0) nm = (CanvasComponent.Name ?? "").Trim();
                    CanvasComponent.HigherLevelFunction = h;
                    CanvasComponent.MountingLocation = l;
                    CanvasComponent.Name = nm.StartsWith("-") ? nm.Substring(1) : nm;
                }
            }
            catch { /* 解析失败不阻断保存 */ }

            Model.HigherLevel = CanvasComponent.HigherLevelFunction;
            Model.Location = CanvasComponent.MountingLocation;
            Model.FullDeviceTag = CanvasComponent.FullDeviceTag;
            Model.DisplayTag = CanvasComponent.Name.StartsWith("-") ? CanvasComponent.Name : "-" + CanvasComponent.Name;

            // ★ 2026-10-27 用户定版：「端口旁边的才是连接点代号」——
            //   它是**端口标签**（port.attrs.text.text），不是属性表条目。
            //   旧实现 UpsertCanvasAttribute("连接点代号") ⇒ 值被 formatSpecSummary 拼进
            //   元件下方的"描述"文字，端口旁边却一个字都没变（用户实锤）。
            ApplyConnectionPointNames(ConnectionPoints);
            UpsertCanvasAttribute("技术参数", TechParam);

            // ★ 部件分配表（BOM）落盘：对话框编辑的是 Model.Parts，「应用」与「确定」
            //   都经 SaveModel 同步进画布实例 → 宿主回写通道 updateCellParts 覆盖式落盘。
            //   不在这里同步的话，「应用」只会写回开窗时的旧部件（编辑丢失）。
            CanvasComponent.Parts.Clear();
            foreach (var p in Model.Parts)
                CanvasComponent.Parts.Add(new ComponentPartRow
                {
                    PartNumber = p.PartNumber,
                    OrderNumber = p.OrderNumber,
                    Count = p.Count,
                    PartVariable = p.PartVariable,
                    UnitQty = p.UnitQty,
                    Manufacturer = p.Manufacturer,
                    Supplier = p.Supplier
                });
        }
    }

    /// <summary>把「属性名 / 值」写入画布实例的属性键值表（存在即更新，否则追加）。</summary>
    private void UpsertCanvasAttribute(string key, string? value)
    {
        if (CanvasComponent == null) return;
        if (string.IsNullOrWhiteSpace(value)) return;
        var row = CanvasComponent.Attributes.FirstOrDefault(a => string.Equals(a.Key, key, StringComparison.OrdinalIgnoreCase));
        if (row == null) CanvasComponent.Attributes.Add(new AttributeRow { Key = key, Value = value!.Trim() });
        else row.Value = value!.Trim();
    }

    /// <summary>
    /// ★ 2026-10-27 用户定版：「端口旁边的才是连接点代号」。
    ///   连接点代号 = **端口标签**（画布 port.attrs.text.text），不是属性表条目，
    ///   因此这里只改 CanvasComponent.Ports[i].Name，由宿主 ApplyDevicePropertiesFromDialogAsync
    ///   经 window.updateCellPortNames 落到端口上（端口 id 是导线挂接点，绝不改）。
    ///   顺序与前端 __sortPortsForDisplay 一致：上组全列 → 下组全列（三相即 1¶3¶5¶2¶4¶6）。
    /// </summary>
    private void ApplyConnectionPointNames(string? text)
    {
        if (CanvasComponent == null) return;
        var names = (text ?? "")
            .Split(new[] { '¶', ',', ';', '，', '；', ' ', '\t', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)
            .Select(s => s.Trim())
            .Where(s => s.Length > 0)
            .ToList();
        if (names.Count == 0) return;
        var ports = CanvasComponent.Ports;
        for (int i = 0; i < ports.Count && i < names.Count; i++)
            ports[i].Name = names[i];
    }

    private void OnOk()
    {
        SaveModel();
        // 「显示/控制箱」Tab 新增属性（与「应用」同一条下发通道）
        ApplyCanvasSideEffects();
        var p = new DialogParameters { { "Model", Model } };
        if (IsPlacementMode) p.Add("SuppressNext", SuppressNext);
        RequestClose.Invoke(p, ButtonResult.OK);
    }

    private void OnApply()
    {
        SaveModel();
        OnSaveCanvasProps();
        // ★ 2026-10-23 用户报障：「应用」不生效、只有「确定」才生效 —— 根因是
        //   线宽/线颜色/XY/尺寸/格兰头只在 OnOk 下发。统一收口到 ApplyCanvasSideEffects，
        //   「应用」与「确定」走同一条路。
        ApplyCanvasSideEffects();
        // ★ 用窗口内联状态代替 MessageBox：模态消息循环会阻断 WebView2 通信，
        //   若用户不点掉会造成 1~2 分钟后看门狗杀进程（0x80000003）。
        StatusMessage = "元件属性已成功应用！";
    }

    /// <summary>
    /// 「显示/控制箱」Tab 新增属性的画布下发（OnApply 与 OnOk 共用）：
    ///   线宽 / 线颜色 / XY 坐标 + 尺寸 / 箱型 / 各侧格兰头数量。
    /// </summary>
    private void ApplyCanvasSideEffects()
    {
        if (CanvasComponent == null || _host == null) return;
        if (!IsDefinitionMode)
        {
            // ★★ 坐标只在**用户真的改过**时才下发。无条件下发会把"读不到 = 0"直接写进画布，
            //   表现为"点确定元件跳到 0,0"（2026-11-14 用户报障）。线宽/线色有默认兜底，照旧下发。
            var edited = IsPositionEdited;
            _ = _host.ApplyComponentLineStyleFromDialogAsync(CanvasComponent, LineWidth, LineColor,
                edited ? PositionX : null, edited ? PositionY : null);
        }
        // ★ PLC 插头号：**只有用户改过才下发**（空值不能随手写回去，否则一开一关就把插头号清了）。
        //   只有带插头号的元件才有这一段，其他元件 IsPlcIo=false，整段跳过。
        //   ★ 模拟量双端口：改哪端传哪端；没改的那端传画布实况（等价 no-op），
        //     第二个参数只有模拟量改过时才给值，数字量恒传 null（前端据此不碰 pinText2）。
        if (IsPlcIo && (IsPlugNumberEdited || IsPlugNumber2Edited))
        {
            _ = _host.SetPlcPlugNumberFromDialogAsync(CanvasComponent,
                IsPlugNumberEdited ? PlugNumber : (CanvasComponent.PlugNumber ?? ""),
                IsPlcIoAnalog && IsPlugNumber2Edited ? PlugNumber2 : null);
        }
        if (IsCabinetMode)
        {
            int Clamp(int v) => v < 0 ? 0 : (v > 40 ? 40 : v);
            _ = _host.ApplySystemSymbolPropsFromDialogAsync(CanvasComponent,
                CabinetWidth < 40 ? 40 : CabinetWidth, CabinetHeight < 30 ? 30 : CabinetHeight,
                SelectedCabinetType?.Key ?? CabinetTypeKey ?? "",
                Clamp(GlandTop), Clamp(GlandBottom), Clamp(GlandLeft), Clamp(GlandRight));
        }
    }

    /// <summary>
    /// 「元件(画布)」Tab 的即时保存：经 Host 统一回写通道落画布
    /// （位号 + 高层/位置代号 + 功能文本 + 属性 + 端子属性）。
    /// 建档场景无画布图元，跳过（数据由调用方入设备库）。
    /// </summary>
    private async void OnSaveCanvasProps()
    {
        if (CanvasComponent == null || IsDefinitionMode) return;
        if (_host == null)
        {
            StatusMessage = "当前没有关联的图纸编辑器，无法保存到画布。";
            return;
        }
        // ★ 2026-10-28：原来 `_ = ...` 不等待，用户点完"应用"立刻关闭对话框时
        //   下发被截断（部分字段没写到画布）。改为 await 并给出明确反馈。
        try
        {
            await _host.ApplyDevicePropertiesFromDialogAsync(CanvasComponent);
            StatusMessage = "已应用到画布并暂存。";
        }
        catch (Exception ex)
        {
            StatusMessage = $"应用到画布失败: {ex.Message}";
        }
    }

    // ────────────────────────────────────────────────────────────────────────
    // 「显示」Tab：真实图形参数（需求2）
    //   数据源 = 与右侧属性面板同一个 SelectedComponentInfo 实例
    //   （位号 / 规格 的 X·Y·字号·颜色 + 旋转角度），「应用到画布」经宿主统一回写。
    // ────────────────────────────────────────────────────────────────────────



    private void OnRotate(double delta)
    {
        if (CanvasComponent == null) return;
        var a = ((CanvasComponent.RotationAngle + delta) % 360 + 360) % 360;
        CanvasComponent.RotationAngle = a;
        if (!IsDefinitionMode) OnSaveCanvasProps();   // 立即预览
        StatusMessage = $"图元已旋转至 {a:0.#}°";
    }

    /// <summary>
    /// 「重置」= 撤销本弹窗内**尚未应用**的编辑：把所有分段输入框恢复成画布实况。
    /// ★ 不落画布、不改画布（2026-10-23 用户反馈原实现叫"重置"实则改画布默认色，语义混乱）。
    /// </summary>
    private void OnResetDisplay()
    {
        if (CanvasComponent == null) return;
        var c = CanvasComponent;
        // ① VM 自有属性（尺寸/线/位置/格兰头/箱型）：从画布实况重载
        MountingLocation = c.MountingLocation ?? "";
        CabinetWidth = c.Width > 0 ? c.Width : 220;
        CabinetHeight = c.Height > 0 ? c.Height : 76;
        PositionX = c.PositionX; PositionY = c.PositionY;
        // ★ PLC 插头号也回到画布实况（重置 = 撤销本弹窗内未应用的编辑）
        _initialPlugNumber = null;
        PlugNumber = c.PlugNumber ?? "";
        _initialPlugNumber2 = null;
        PlugNumber2 = c.PlugNumber2 ?? "";
        RaisePropertyChanged(nameof(IsPlcIoAnalog));
        LineWidth = c.LineWidth > 0 ? c.LineWidth : 0.5;
        LineColor = string.IsNullOrWhiteSpace(c.LineColor) ? "#38BDF8" : c.LineColor;
        CabinetTypeKey = c.CabinetType ?? "";
        var hitType = CabinetTypeOptions.FirstOrDefault(o => o.Key == CabinetTypeKey);
        _selectedCabinetType = hitType ?? CustomOption;
        RaisePropertyChanged(nameof(SelectedCabinetType));
        GlandTop = c.GlandTop; GlandBottom = c.GlandBottom;
        GlandLeft = c.GlandLeft; GlandRight = c.GlandRight;
        RaisePropertyChanged(nameof(GlandTotalText));

        // ② 位号/规格/角度：XAML 直接 TwoWay 绑 CanvasComponent（VM 无这些属性）——
        //    重新从画布拉一次实况覆盖内存值（SelectedComponentInfo 是 BindableBase，UI 自动刷新）
        if (_host != null)
        {
            _ = _host.RefreshDisplayInfoFromCanvasAsync(c);
        }
        else
        {
            c.RotationAngle = 0;
            c.LabelColorHex = "#38BDF8";
            c.SpecColorHex = "#F59E0B";
        }
        RebuildDisplaySections();
        StatusMessage = "已重置为画布实况（未应用的修改已撤销）";
    }

    // ────────────────────────────────────────────────────────────────────────
    // 「部件」Tab：部件分配 / 订货号 / 生成部件汇总表（需求3）
    // ────────────────────────────────────────────────────────────────────────

    private void OnAddPart()
    {
        var row = new ComponentPartRow { PartNumber = "新部件", OrderNumber = "", Count = 1 };
        Parts.Add(row);
        SelectedPart = row;
        StatusMessage = "已新增部件行，请填写部件编号与订货号。";
    }

    private void OnRemovePart()
    {
        if (SelectedPart == null) { StatusMessage = "请先选中要删除的部件行。"; return; }
        Parts.Remove(SelectedPart);
        SelectedPart = null;
        StatusMessage = "已删除选中部件行。";
    }

    /// <summary>
    /// 生成「部件汇总表」：直接把本对话框「部件分配」表格（部件编号/订货号/数量/制造商/供应商）
    /// 导出为 CSV（UTF-8 BOM，Excel 直接打开不乱码）。
    /// </summary>
    private void OnGeneratePartsSummary()
    {
        if (Parts.Count == 0) { StatusMessage = "部件列表为空，无法生成汇总表。"; return; }

        var sb = new StringBuilder();
        sb.AppendLine("序号,部件编号,订货号,数量,部件变量,制造商,供应商,项目单位数量");
        int i = 1;
        foreach (var p in Parts)
            sb.AppendLine($"{i++},{p.PartNumber},{p.OrderNumber},{p.Count},{p.PartVariable},{p.Manufacturer},{p.Supplier},{p.UnitQty}");

        var dlg = new SaveFileDialog
        {
            Filter = "CSV 部件汇总表 (*.csv)|*.csv",
            FileName = $"部件汇总表_{DateTime.Now:yyyyMMdd_HHmmss}.csv"
        };
        if (dlg.ShowDialog() != true) return;

        try
        {
            File.WriteAllText(dlg.FileName, sb.ToString(), new UTF8Encoding(true));
            StatusMessage = $"部件汇总表已导出：{dlg.FileName}";
        }
        catch (Exception ex)
        {
            StatusMessage = $"导出失败：{ex.Message}";
        }
    }

    /// <summary>
    /// 点击完整设备标识符右侧 "..."：弹出标识符构建窗口（Prism 非模态嵌套，禁模态 ShowDialog）。
    /// </summary>
    private void OnEditFullDeviceTag()
    {
        var p = new DialogParameters
        {
            { "DisplayTag", DisplayTag },
            { "FullTag", FullDeviceTag },
            { "Manager", ResolveStructureManager() }
        };
        _dialogService.Show("FullDeviceTagDialog", p, r =>
        {
            if (r.Result == ButtonResult.OK)
            {
                DisplayTag = r.Parameters.GetValue<string>("DisplayTag");
                FullDeviceTag = r.Parameters.GetValue<string>("FullTag");
                // 结构代号回填画布实例（完整标识符对话框已解析出 =/+ 段）
                if (CanvasComponent != null)
                {
                    CanvasComponent.HigherLevelFunction = r.Parameters.GetValue<string>("HigherLevel") ?? CanvasComponent.HigherLevelFunction;
                    CanvasComponent.MountingLocation = r.Parameters.GetValue<string>("Location") ?? CanvasComponent.MountingLocation;
                    CanvasComponent.Name = (DisplayTag ?? "").TrimStart('-');
                    FullDeviceTag = CanvasComponent.FullDeviceTag;
                    MountingLocation = CanvasComponent.MountingLocation;
                }
            }
        });
    }

    /// <summary>高层代号选择器（Prism 非模态嵌套 SelectStructureIdentifierDialog）。</summary>
    private void OnPickHigherLevel()
    {
        if (CanvasComponent == null) return;
        var current = CanvasComponent.HigherLevelFunction;
        var p = new DialogParameters
        {
            { "PickerType", IdentifierPickerType.HigherLevel },
            { "Manager", ResolveStructureManager() },
            { "Current", current }
        };
        _dialogService.Show("SelectStructureIdentifierDialog", p, r =>
        {
            if (r.Result == ButtonResult.OK && r.Parameters.ContainsKey("Code"))
            {
                CanvasComponent.HigherLevelFunction = r.Parameters.GetValue<string>("Code") ?? "";
                FullDeviceTag = CanvasComponent.FullDeviceTag;
                MountingLocation = CanvasComponent.MountingLocation;
            }
        });
    }

    /// <summary>位置代号选择器（Prism 非模态嵌套 SelectStructureIdentifierDialog）。</summary>
    private void OnPickLocation()
    {
        if (CanvasComponent == null) return;
        var current = CanvasComponent.MountingLocation;
        var p = new DialogParameters
        {
            { "PickerType", IdentifierPickerType.Location },
            { "Manager", ResolveStructureManager() },
            { "Current", current }
        };
        _dialogService.Show("SelectStructureIdentifierDialog", p, r =>
        {
            if (r.Result == ButtonResult.OK && r.Parameters.ContainsKey("Code"))
            {
                CanvasComponent.MountingLocation = r.Parameters.GetValue<string>("Code") ?? "";
                FullDeviceTag = CanvasComponent.FullDeviceTag;
            }
        });
    }

    /// <summary>结构标识符管理器：优先取宿主工程的（保持与项目结构一致），兜底新建。</summary>
    private ProjectStructureManager ResolveStructureManager()
    {
        try { return _host?.StructureManager ?? new ProjectStructureManager(); }
        catch { return new ProjectStructureManager(); }
    }

    // ── IDialogAware ──────────────────────────────────────────────────────────
    public string Title => "属性(元件): 常规设备";

    public DialogCloseListener RequestClose { get; } = new();

    public bool CanCloseDialog() => true;

    public void OnDialogClosed() { }

    public void OnDialogOpened(IDialogParameters parameters)
    {
        if (parameters != null)
        {
            if (parameters.ContainsKey("Model"))
                Model = parameters.GetValue<DeviceFullPropertyModel>("Model") ?? new DeviceFullPropertyModel();

            if (parameters.ContainsKey("SelectedComponent"))
                CanvasComponent = parameters.GetValue<SelectedComponentInfo>("SelectedComponent");

            if (parameters.ContainsKey("Host"))
                _host = parameters.GetValue<ElectricalDesignViewModel>("Host");

            if (parameters.ContainsKey("PlacementMode"))
                IsPlacementMode = parameters.GetValue<bool>("PlacementMode");

            if (parameters.ContainsKey("CabinetMode"))
                IsCabinetMode = parameters.GetValue<bool>("CabinetMode");
            // 双击控制箱：开窗即聚焦「控制箱」Tab（放置场景仍聚焦「元件(画布)」）
            IsCabinetTabSelected = IsCabinetMode && !IsPlacementMode && !IsDefinitionMode;

            if (parameters.ContainsKey("DefinitionMode"))
                IsDefinitionMode = parameters.GetValue<bool>("DefinitionMode");

            if (parameters.ContainsKey("SymbolName"))
                SymbolName = parameters.GetValue<string>("SymbolName") ?? "";
        }

        // 放置 / 建档场景：开窗即聚焦「元件(画布)」Tab
        IsCanvasTabSelected = IsPlacementMode || IsDefinitionMode;

        // 回显数据 (图 1)
        DisplayTag = Model.DisplayTag;
        FullDeviceTag = Model.FullDeviceTag;
        ConnectionPoints = Model.ConnectionPoints;
        TechParam = Model.TechParam;
        FunctionText = Model.FunctionText;
        IsMainFunction = Model.IsMainFunction;

        // ★ 「控制箱」Tab / 「显示」Tab 尺寸区回显（画布实例实况）
        if (CanvasComponent != null)
        {
            if (CanvasComponent.IsSystemSymbol) IsCabinetMode = true;
            IsSizeEditable = IsCabinetMode;
            CabinetWidth = CanvasComponent.Width > 0 ? CanvasComponent.Width : 220;
            CabinetHeight = CanvasComponent.Height > 0 ? CanvasComponent.Height : 76;
            CabinetTypeKey = CanvasComponent.CabinetType ?? "";
            GlandTop = CanvasComponent.GlandTop;
            GlandBottom = CanvasComponent.GlandBottom;
            GlandLeft = CanvasComponent.GlandLeft;
            GlandRight = CanvasComponent.GlandRight;
            var hitType = CabinetTypeOptions.FirstOrDefault(o => o.Key == CabinetTypeKey);
            _selectedCabinetType = hitType ?? CustomOption;
            RaisePropertyChanged(nameof(SelectedCabinetType));
            RaisePropertyChanged(nameof(GlandTotalText));
            PositionX = CanvasComponent.PositionX;
            PositionY = CanvasComponent.PositionY;
            // ★ PLC 插头号：回显画布实况；重置快照，让下一次赋值重新成为"开窗值"
            _initialPlugNumber = null;
            PlugNumber = CanvasComponent.PlugNumber ?? "";
            _initialPlugNumber2 = null;
            PlugNumber2 = CanvasComponent.PlugNumber2 ?? "";
            RaisePropertyChanged(nameof(IsPlcIoAnalog));
            LineWidth = CanvasComponent.LineWidth > 0 ? CanvasComponent.LineWidth : 0.5;
            LineColor = string.IsNullOrWhiteSpace(CanvasComponent.LineColor) ? "#38BDF8" : CanvasComponent.LineColor;
        }

        // 画布实例优先：位号/功能文本以实况覆盖静态 Model 默认值
        if (CanvasComponent != null)
        {
            DisplayTag = CanvasComponent.Name.StartsWith("-") ? CanvasComponent.Name : "-" + CanvasComponent.Name;
            FullDeviceTag = CanvasComponent.FullDeviceTag;
            if (!string.IsNullOrEmpty(CanvasComponent.FunctionText))
                FunctionText = CanvasComponent.FunctionText;
        }

        // ★ 「显示」Tab 分段导航：按场景重建列表（建档场景无画布图元，剔除图形排版三段），
        //   并回填装配地点实况。
        RebuildDisplaySections();
        MountingLocation = CanvasComponent?.MountingLocation ?? Model.Location ?? "";

        // ★ 「符号数据」Tab 真实连接点图示（CanvasComponent.Ports 已由宿主
        //   TryFillDisplayInfoFromCanvasAsync / HandleNodeSelected 填好真实端口）。
        RebuildSymbolPorts();

        // 加载属性表格明细（空则给默认行）
        if (Model.ExtendedProperties.Count == 0)
        {
            Model.ExtendedProperties.Add(new ProjectPropertyRow { Name = "功能定义", Value = "线圈,主回路分断" });
            Model.ExtendedProperties.Add(new ProjectPropertyRow { Name = "导入设备标识符: 查找方向", Value = "与图框方向相符" });
            Model.ExtendedProperties.Add(new ProjectPropertyRow { Name = "关联参考显示: 显示", Value = "源自项目设置" });
        }

        // 加载部件列表 (图 4)：部件编号 + 订货号（需求3）。
        // ★ 落盘后不再预置演示行（LC1N2501M5N）：空表 = 该元件尚未分配部件（EPLAN 语义），
        //   用户点「＋ 新增部件」显式添加；否则假数据会随 updateCellParts 落进 cell.data.parts。
        SelectedPart ??= Model.Parts.FirstOrDefault();

        // ★ 符号变量回显：画布实况优先（TryFillDisplayInfoFromCanvasAsync 已把
        //   getCellDisplayInfo 的 variant 字段回填到 CanvasComponent.SymbolVariant）。
        //   回显阶段抑制一次预览下发——值本来就从画布来，重发只会闪一下并刷状态栏。
        _suppressVariantPreview = true;
        try
        {
            if (CanvasComponent != null && !string.IsNullOrWhiteSpace(CanvasComponent.SymbolVariant))
                Model.Variant = CanvasComponent.SymbolVariant;
            else if (string.IsNullOrWhiteSpace(Model.Variant))
                Model.Variant = "变量 A";
        }
        finally
        {
            _suppressVariantPreview = false;
        }

        // 第一个 Tab 的标题依赖 CanvasComponent/SymbolName，两者都是开窗后才赋值 → 末尾补一次通知
        RaisePropertyChanged(nameof(ComponentTabHeader));
    }
}
