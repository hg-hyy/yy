using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using static System.Net.Mime.MediaTypeNames;

namespace Core.Models;

public class PlcIoContext
{
    public string ControllerType { get; set; } = "Siemens S7-1200 / S7-1500";
    public List<PlcIoPinMapping> Inputs { get; set; } = new();
    public List<PlcIoPinMapping> Outputs { get; set; } = new();
    public List<string> Actuators { get; set; } = new();
    public List<string> SafetyCircuits { get; set; } = new();
    public List<string> Warnings { get; set; } = new();
}

public class PlcIoPinMapping
{
    public string Module { get; set; } = "";              // PLC 模块位号
    public string Pin { get; set; } = "";                 // 如 "DI0"
    public int Index { get; set; }
    public string Address { get; set; } = "";             // 如 "%I0.0"
    public string ConnectedDevice { get; set; } = "";     // 如 "SB1"
    public string DeviceType { get; set; } = "";          // 元件 SymbolType
    public string Role { get; set; } = "";                // Start/Stop/EStop/Overload/Feedback/Coil/Indicator/...
    public string Contact { get; set; } = "";             // "NC" / "NO" / ""（不适用或未知）
    public string FunctionDescription { get; set; } = "";
    /// <summary>通道数据类型（数字量 Bool / 模拟量 Word…），来自符号 plcConfig 或硬件组态</summary>
    public string DataType { get; set; } = "";
}

public class ElectricalSizingResult
{
    public string MotorId { get; set; } = "";
    public string MotorLabel { get; set; } = "";
    public double PowerKw { get; set; }
    public double RatedCurrentA { get; set; }
    public string RecommendedBreaker { get; set; } = "";
    public string RecommendedContactor { get; set; } = "";
    public string RecommendedThermalRelay { get; set; } = "";
    public string RecommendedWireCrossSection { get; set; } = "";
    public List<string> Warnings { get; set; } = new();
}

public class BomItem
{
    public string Category { get; set; } = "";
    public string Designators { get; set; } = ""; // 如 QF1, QF2
    public int Quantity { get; set; }
    public string Name { get; set; } = "";
    public string Model { get; set; } = "";
    public string Spec { get; set; } = "";
    public string SuggestedWire { get; set; } = "";
}

public class PinInputRow : BindableBase
{
    private string _id = "";
    public string Id { get => _id; set => SetProperty(ref _id, value); }

    private string _group = "top"; // top/bottom/left/right
    public string Group { get => _group; set => SetProperty(ref _group, value); }
}

public class ComponentTemplate
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Name { get; set; } = "";
    public string Category { get; set; } = "自定义";

    // 以下字段仅自定义元件需要填充；内置元件留空即可，
    // 因为内置元件的渲染逻辑已经硬编码在前端 SYMBOL_DEFS 里
    public double Width { get; set; }
    public double Height { get; set; }
    public double TextScale { get; set; } = 1.0; // 该元件注释文字的额外缩放倍数，默认 1（不额外调整）

    public string Color { get; set; } = "#3B82F6";
    public string TextColor { get; set; } = "#94A3B8";
    public string SvgMarkup { get; set; } = "";
    public List<PortDef> Ports { get; set; } = new();

    public bool IsBuiltIn { get; set; } = false;

    // 从 CAD 块属性提取的型号/规格等元数据，key 是属性标签(如 "MODEL"/"SPEC")
    public Dictionary<string, string> Attributes { get; set; } = new();

    // ══════════════════════════════════════════════════════════════════
    //  ★ JSON 驱动的符号库元数据（原先散落硬编码在前端）
    //   1) Kind  —— 所属符号库种类：schematic 电气 / graphic 图形 / system 系统。
    //               留空时由 ElectricalCatalog.ResolveKindOfType() 按 Id 前缀推断。
    //   2) Panel* —— 该符号在「2D 机柜布局图」里映射到的物理器件（Graph_*）与摆放轨道。
    //               原先这份映射硬编码在前端 PANEL_DEVICE_MAP 里，现在改由元件库 JSON 描述。
    // ══════════════════════════════════════════════════════════════════

    /// <summary>所属符号库种类：schematic / graphic / system（空 = 按 Id 前缀推断）。</summary>
    public string Kind { get; set; } = "";

    /// <summary>2D 布局图里映射到的物理器件 Id（如 Graph_Breaker_1P）；空 = 不进 2D 布局图。</summary>
    public string PanelDevice { get; set; } = "";

    /// <summary>2D 布局摆放轨道：1=上导轨(电源/保护) 2=中导轨(控制) 3=下导轨(端子/接地)，0=不按导轨。</summary>
    public int PanelRail { get; set; }

    /// <summary>面板操作器件（按钮/指示灯/选择开关）：在布局图里单独排一行。</summary>
    public bool PanelIsDevice { get; set; }

    /// <summary>端子类：在布局图里合并成一根端子排，而不是逐个摆放。</summary>
    public bool PanelStrip { get; set; }
}

public class PortDef
{
    public string Id { get; set; } = "";
    public string Group { get; set; } = "top";
    public double X { get; set; }
    public double Y { get; set; }
}

public class PortItemModel : BindableBase
{
    public string Id { get; set; } = ""; // 端口原始底层标识

    private string _name = "";
    public string Name { get => _name; set => SetProperty(ref _name, value); } // 端口显示的端子号 (如 13, A1)

    private double _x;
    public double X { get => _x; set => SetProperty(ref _x, value); } // 物理坐标 X

    private double _y;
    public double Y { get => _y; set => SetProperty(ref _y, value); } // 物理坐标 Y

    private double _offsetX;
    public double OffsetX { get => _offsetX; set => SetProperty(ref _offsetX, value); } // 文字偏移 X

    private double _offsetY;
    public double OffsetY { get => _offsetY; set => SetProperty(ref _offsetY, value); } // 文字偏移 Y

    /// <summary>端口组名（如 sys_gland / aux_port / mod_left）。</summary>
    public string Group { get; set; } = "";

    /// <summary>是否是系统图「格兰头（电缆进线口）」端口。</summary>
    private bool _isGland;
    public bool IsGland { get => _isGland; set => SetProperty(ref _isGland, value); }
}

public class AttributeRow : BindableBase
{
    private string _key = "";
    public string Key { get => _key; set => SetProperty(ref _key, value); }

    private string _value = "";
    public string Value { get => _value; set => SetProperty(ref _value, value); }
}


/// <summary>
/// 集中式 PLC 模块内部单个硬件端子信道模型
/// </summary>
public class PlcPortChannelModel : BindableBase
{
    public string PortId { get; set; } = ""; // 硬件引脚名 (如 DI0, DQ1)

    // 物理绝对地址 (如 I0.0, Q0.1)
    private string _address = "";
    public string Address { get => _address; set => SetProperty(ref _address, value); }

    // 符号变量名 (如 Motor_Start)
    private string _symbolicName = "";
    public string SymbolicName { get => _symbolicName; set => SetProperty(ref _symbolicName, value); }

    // 工艺功能注释说明 (如 1号水泵启动)
    private string _functionText = "";
    public string FunctionText { get => _functionText; set => SetProperty(ref _functionText, value); }

    public double X { get; set; }
    public double Y { get; set; }
}

public class SelectedComponentInfo : BindableBase
{
    private string _id = "";
    public string Id { get => _id; set => SetProperty(ref _id, value); } // 当前节点/连线的 ID

    private string _name = "";
    public string Name { get => _name; set => SetProperty(ref _name, value); } // 即位号/标签 (如 FR1, QF1)

    private string _functionText = "";
    /// <summary>功能文本（cell.data.functionText，报表/关联参考/端子工艺功能消费）。</summary>
    public string FunctionText { get => _functionText; set => SetProperty(ref _functionText, value); }

    private string _category = "";
    public string Category { get => _category; set => SetProperty(ref _category, value); }

    private double _width;
    public double Width { get => _width; set => SetProperty(ref _width, value); }

    private double _height;
    public double Height { get => _height; set => SetProperty(ref _height, value); }

    public ObservableCollection<AttributeRow> Attributes { get; } = new();

    private string? _symbolType;
    public string? SymbolType { get => _symbolType; set => SetProperty(ref _symbolType, value); }

    // 符号名称（中文可读名，如「QF 三极断路器 (3P)」；由 SymbolType 反查元件清单得到）
    private string _symbolName = "";
    public string SymbolName { get => _symbolName; set => SetProperty(ref _symbolName, value); }

    private double _textScale = 1.0;
    public double TextScale { get => _textScale; set => SetProperty(ref _textScale, value); }

    // 区分当前选中的是元件、导线、还是空
    private bool _isNodeSelected;
    public bool IsNodeSelected { get => _isNodeSelected; set => SetProperty(ref _isNodeSelected, value); }

    /// <summary>当前选中的是不是「系统符号」（Sys_*）—— 决定属性面板是否显示格兰头工具区。</summary>
    private bool _isSystemSymbol;
    public bool IsSystemSymbol { get => _isSystemSymbol; set => SetProperty(ref _isSystemSymbol, value); }

    /// <summary>控制箱类型键（APJB-01 / UPDB / PZ / …，空 = 未设箱型）—— 全局「控制箱」Tab 回显用。</summary>
    private string _cabinetType = "";
    public string CabinetType { get => _cabinetType; set => SetProperty(ref _cabinetType, value); }

    private int _glandTop;
    public int GlandTop { get => _glandTop; set => SetProperty(ref _glandTop, value); }

    private int _glandBottom;
    public int GlandBottom { get => _glandBottom; set => SetProperty(ref _glandBottom, value); }

    private int _glandLeft;
    public int GlandLeft { get => _glandLeft; set => SetProperty(ref _glandLeft, value); }

    private int _glandRight;
    public int GlandRight { get => _glandRight; set => SetProperty(ref _glandRight, value); }

    private double _positionX;
    public double PositionX { get => _positionX; set => SetProperty(ref _positionX, value); }

    private double _positionY;
    public double PositionY { get => _positionY; set => SetProperty(ref _positionY, value); }

    private double _lineWidth;
    public double LineWidth { get => _lineWidth; set => SetProperty(ref _lineWidth, value); }

    private string _lineColor = "";
    public string LineColor { get => _lineColor; set => SetProperty(ref _lineColor, value); }

    /// <summary>
    /// 是否是「有 PLC 插头号」的元件（分布式 PLC IO 等，符号定义里声明了 pinText 图元）。
    /// ★ 只有它为真时，属性对话框才显示「PLC 插头号」编辑项（2026-11-14 用户需求：
    ///   双击/放置 PLC IO 才显示，其他元件不显示）。
    /// </summary>
    private bool _isPlcIo;
    public bool IsPlcIo { get => _isPlcIo; set => SetProperty(ref _isPlcIo, value); }

    /// <summary>
    /// PLC 插头号（画布 `pinText` 丝印，如 `-X10:6`）。
    /// ★ 注意与「连接点代号」区分：连接点代号 = 端口标签 = PLC 地址（`I0.0` / `Q0.0`），
    ///   通讯用「设备标识符.连接点代号」（`A1.I0.0`）；插头号只在画布上有意义（铁律 134）。
    /// </summary>
    private string _plugNumber = "";
    public string PlugNumber { get => _plugNumber; set => SetProperty(ref _plugNumber, value); }

    /// <summary>
    /// 第二个 PLC 插头号（画布 `pinText2` 丝印）。
    /// ★ 只有**模拟量**分布式 IO（AI / AQ）才有：同一通道两个端子，连接点代号相同
    ///   （`AIW16` / `AIW16`）、插头号不同（`-X10:4` / `-X10:5`）。
    ///   数字量（DI / DQ）只有一个端口 ⇒ 这里是空串，属性弹窗据此不显示第二个输入框。
    /// </summary>
    private string _plugNumber2 = "";
    public string PlugNumber2 { get => _plugNumber2; set => SetProperty(ref _plugNumber2, value); }

    /// <summary>是否带第二个插头号（模拟量双端口）。</summary>
    public bool HasPlugNumber2 => !string.IsNullOrWhiteSpace(_plugNumber2);

    private bool _isEdgeSelected;
    public bool IsEdgeSelected { get => _isEdgeSelected; set => SetProperty(ref _isEdgeSelected, value); }

    private string _wireNumber = "";
    public string WireNumber { get => _wireNumber; set => SetProperty(ref _wireNumber, value); }

    public bool HasSelection => IsNodeSelected || IsEdgeSelected || IsTerminalSelected || IsPlcModuleSelected;


    //  位号文字排版属性 
    private double _labelX;
    public double LabelX { get => _labelX; set => SetProperty(ref _labelX, value); }

    private double _labelY;
    public double LabelY { get => _labelY; set => SetProperty(ref _labelY, value); }

    private double _labelFontSize = 11;
    public double LabelFontSize { get => _labelFontSize; set => SetProperty(ref _labelFontSize, value); }

    //  规格型号文字排版属性 
    private double _specX;
    public double SpecX { get => _specX; set => SetProperty(ref _specX, value); }

    private double _specY;
    public double SpecY { get => _specY; set => SetProperty(ref _specY, value); }

    private double _specFontSize = 9;
    public double SpecFontSize { get => _specFontSize; set => SetProperty(ref _specFontSize, value); }

    //  ★ 「显示」Tab 真实图形属性（与右侧属性面板同源）：
    //    位号/规格文字颜色 + 图元旋转角度。仅这几个字段需要回写画布。
    private string _labelColorHex = "#38BDF8";
    public string LabelColorHex { get => _labelColorHex; set => SetProperty(ref _labelColorHex, value); }

    private string _specColorHex = "#F59E0B";
    public string SpecColorHex { get => _specColorHex; set => SetProperty(ref _specColorHex, value); }

    private double _rotationAngle;
    public double RotationAngle { get => _rotationAngle; set => SetProperty(ref _rotationAngle, value); }

    /// <summary>
    /// 是否已从画布取到真实图形信息（textLayout）。
    /// ★ 仅在为真时才允许把显示排版/角度回写画布——否则放置场景的
    ///   临时实例（X/Y/角度全为默认 0）会把图元文字平移到 (0,0)。
    /// </summary>
    private bool _hasDisplayInfo;
    public bool HasDisplayInfo { get => _hasDisplayInfo; set => SetProperty(ref _hasDisplayInfo, value); }

    /// <summary>
    /// 符号变量（EPLAN Variant A ~ H，如「变量 A」/「变量 E」）。
    /// ★ 只改「设备标识符 / 关联参考」的排版位置与镜像，**不改变图元方向**：
    ///   8 种变量让同一支符号在密集图区里避让导线与邻件（见前端 window.SYMBOL_VARIANTS_MAP）。
    /// ★ 空串 = 从未设置过（原厂默认排版），此时回写通道会跳过，避免把默认排版平白挪位。
    /// </summary>
    private string _symbolVariant = "";
    public string SymbolVariant { get => _symbolVariant; set => SetProperty(ref _symbolVariant, value); }

    /// <summary>
    /// 「部件」Tab 部件分配表（BOM）画布实况：与 cell.data.parts 一一对应
    /// （前端 window.updateCellParts 落盘 / getCellDisplayInfo 回读）。
    /// ★ 开窗时由 TryFillDisplayInfoFromCanvasAsync 回填；对话框里编辑的是
    ///   DeviceFullPropertyModel.Parts，「确定 / 应用」后由宿主整体覆盖式回写画布，
    ///   随 graph.toJSON() 序列化进图纸 JSON（存盘 / 重开图纸 / 重开对话框全程保留）。
    /// ★ 仅内存态（该实例本身不做 JSON 序列化），故用 get-only 集合即可。
    /// </summary>
    public ObservableCollection<ComponentPartRow> Parts { get; } = new();

    // 当前元件的全部端口集合
    public ObservableCollection<PortItemModel> Ports { get; } = new();

    // 当前元件的几何尺寸缩放倍率 (默认 1.0)
    private double _scale = 1.0;
    public double Scale
    {
        get => _scale;
        set => SetProperty(ref _scale, value);
    }

    // 线号排版模式："center" (压线居中) 或 "offset" (偏置避让：水平在上方，垂直在右侧)
    private string _wireLabelMode = "center";
    public string WireLabelMode
    {
        get => _wireLabelMode;
        set => SetProperty(ref _wireLabelMode, value);
    }

    // 沿线相对位置：0.2 (靠近起点), 0.5 (正中), 0.8 (靠近终点)
    private double _wireLabelPosRatio = 0.5;
    public double WireLabelPosRatio
    {
        get => _wireLabelPosRatio;
        set => SetProperty(ref _wireLabelPosRatio, value);
    }


    // 2. 高层代号 (= 如 "2")
    private string _higherLevelFunction = "2";
    public string HigherLevelFunction
    {
        get => _higherLevelFunction;
        set
        {
            if (SetProperty(ref _higherLevelFunction, value))
                RaisePropertyChanged(nameof(FullDeviceTag));
        }
    }

    // 3. 位置代号 (+ 如 "CAB1" 或 "4")
    private string _mountingLocation = "CAB1";
    public string MountingLocation
    {
        get => _mountingLocation;
        set
        {
            if (SetProperty(ref _mountingLocation, value))
                RaisePropertyChanged(nameof(FullDeviceTag));
        }
    }

    // 3b. 文档类型 (&，页级；由宿主按"元件所在页"回填)
    private string _docType = "";
    public string DocType
    {
        get => _docType;
        set
        {
            if (SetProperty(ref _docType, value))
                RaisePropertyChanged(nameof(FullDeviceTag));
        }
    }

    // 4. 完整设备标识符 —— ★★ 用户 2026-10-27 定版（铁律 83）：**=高层代号 +位置代号 -设备标识符**
    //      例：=2+CAB1-QF0。**不含 & 文档类型段**（& 是"页/文档"级的第三层结构，
    //      只在左侧项目树里作为 +位置 的子层出现，不属于设备标识符）。
    //      ⚠ 上一版按 IEC 四段硬塞了 &，用户判定"完整设备标识符错误"⇒ 已回退。
    public string FullDeviceTag
    {
        get
        {
            var h = string.IsNullOrWhiteSpace(HigherLevelFunction) ? "" : $"={HigherLevelFunction}";
            var l = string.IsNullOrWhiteSpace(MountingLocation) ? "" : $"+{MountingLocation}";
            var d = string.IsNullOrWhiteSpace(Name) ? "" : $"-{Name}";
            return $"{h}{l}{d}";
        }
    }



    //  端子专属编辑属性 
    private bool _isTerminalSelected;
    public bool IsTerminalSelected { get => _isTerminalSelected; set => SetProperty(ref _isTerminalSelected, value); }

    private string _terminalStrip = "XT";
    public string TerminalStrip { get => _terminalStrip; set => SetProperty(ref _terminalStrip, value); } // 端子排代号

    private string _terminalNumber = "1";
    public string TerminalNumber { get => _terminalNumber; set => SetProperty(ref _terminalNumber, value); } // 端子号

    private string _terminalFunc = "";
    public string TerminalFunc { get => _terminalFunc; set => SetProperty(ref _terminalFunc, value); } // 工艺功能 (压力/温度)

    private string _partNumber = "Phoenix UK2.5B";
    public string PartNumber { get => _partNumber; set => SetProperty(ref _partNumber, value); }

    private string _terminalDirection = "vertical";
    public string TerminalDirection { get => _terminalDirection; set => SetProperty(ref _terminalDirection, value); }


    // 分散式 PLC I/O 点专属编辑属性

    private bool _isPlcModuleSelected;
    public bool IsPlcModuleSelected { get => _isPlcModuleSelected; set => SetProperty(ref _isPlcModuleSelected, value); }



    // PLC 模块专有的型号与供电规格
    private string _plcModel = "CPU 1214C DC/DC/DC";
    public string PlcModel { get => _plcModel; set => SetProperty(ref _plcModel, value); }

    private string _plcPowerSupply = "24V DC";
    public string PlcPowerSupply { get => _plcPowerSupply; set => SetProperty(ref _plcPowerSupply, value); }

    // PLC 模块身上的全部硬件通道列表
    public ObservableCollection<PlcPortChannelModel> PlcChannels { get; } = new();

    // ★ 当前正在单独修改的这一个 PLC 端口通道
    private PlcPortChannelModel? _selectedPlcChannel;
    public PlcPortChannelModel? SelectedPlcChannel
    {
        get => _selectedPlcChannel;
        set => SetProperty(ref _selectedPlcChannel, value);
    }
    private bool _isPlcPoint;
    public bool IsPlcPoint { get => _isPlcPoint; set => SetProperty(ref _isPlcPoint, value); }

    // 物理地址 (如 I0.4, Q0.0, AIW16)
    private string _plcAddress = "I0.0";
    public string PlcAddress { get => _plcAddress; set => SetProperty(ref _plcAddress, value); }

    // 符号地址 (博途变量名 Tag Name，如 Motor_Start)
    private string _plcSymbolicName = "";
    public string PlcSymbolicName { get => _plcSymbolicName; set => SetProperty(ref _plcSymbolicName, value); }

    // 工艺功能文本 (中文描述注释，如 排风扇合控制)
    private string _plcFunctionText = "";
    public string PlcFunctionText { get => _plcFunctionText; set => SetProperty(ref _plcFunctionText, value); }

    // 所属总机架设备标识符 (BMK, 如 -A1)
    private string _plcBmk = "-A1";
    public string PlcBmk { get => _plcBmk; set => SetProperty(ref _plcBmk, value); }

    // 交叉引用位置 (如 /11.1)
    private string _plcCrossRef = "/1.0";
    public string PlcCrossRef { get => _plcCrossRef; set => SetProperty(ref _plcCrossRef, value); }

    // 插头代号 (如 -X10, -X12)
    private string _plcPlug = "-X10";
    public string PlcPlug { get => _plcPlug; set => SetProperty(ref _plcPlug, value); }

    // 端子引脚号 (如 6)
    private string _plcPin = "1";
    public string PlcPin { get => _plcPin; set => SetProperty(ref _plcPin, value); }


}

public class ComponentGroup : BindableBase
{

    public string Category { get; set; } = "";

    public ObservableCollection<ComponentTemplate> Components { get; set; } = new();

    private bool _isExpanded = true;
    public bool IsExpanded
    {
        get => _isExpanded;
        set => SetProperty(ref _isExpanded, value);
    }
}

/// <summary>
/// 左侧面板「符号库种类」三态分段按钮的选项（电气 / 图形 / 系统）。
/// </summary>
public class LibraryKindOption : BindableBase
{
    /// <summary>schematic / graphic / system</summary>
    public string Kind { get; set; } = "schematic";

    public string Glyph { get; set; } = "";

    public string Title { get; set; } = "";

    private bool _isActive;
    public bool IsActive
    {
        get => _isActive;
        set => SetProperty(ref _isActive, value);
    }
}

public class DiagramMetadata
{
    [JsonPropertyName("title")]
    public string Title { get; set; } = "未命名图纸";

    [JsonPropertyName("author")]
    public string Author { get; set; } = Environment.UserName;

    [JsonPropertyName("company")]
    public string Company { get; set; } = "测试部-自控组";

    [JsonPropertyName("createTime")]
    public string CreateTime { get; set; } = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss");

    [JsonPropertyName("updateTime")]
    public string UpdateTime { get; set; } = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss");

    [JsonPropertyName("description")]
    public string Description { get; set; } = "";

    /// <summary>
    /// 图纸类型（schematic / graphic / system），随文件一起持久化，
    /// 保证重新打开时左侧符号库与强限定规则一致。空 = 旧文件，按内容推断。
    /// </summary>
    [JsonPropertyName("sheetKind")]
    public string SheetKind { get; set; } = "";
}

/// 规范化电气图纸工程文件标准结构 (*.json)
public class ElectricalDiagramDocument
{
    [JsonPropertyName("version")]
    public string Version { get; set; } = "1.0.0";

    [JsonPropertyName("standard")]
    public string Standard { get; set; } = "GB/T_4728";

    [JsonPropertyName("metadata")]
    public DiagramMetadata Metadata { get; set; } = new();

    /// <summary>
    /// X6 画布的原生节点与连线数据
    /// </summary>
    [JsonPropertyName("graphData")]
    public JsonElement GraphData { get; set; }
}

/// 用于 UI 多标签页绑定的 Tab 项
public class DiagramTabItem : BindableBase
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");

    private string _title = "新建图纸";
    public string Title { get => _title; set => SetProperty(ref _title, value); }
    public string? FilePath { get; set; }

    private string _pageName = "新建图纸";
    public string PageName { get => _pageName; set => SetProperty(ref _pageName, value); }

    /// <summary>
    /// 图纸类型：schematic=电气图 / graphic=2D 布局图 / system=系统图。
    /// ★ 决定左侧面板显示哪个符号库，并强限定该图纸只能放置同类型符号。
    /// 空串 = 未显式指定，由 ElectricalDesignViewModel.ResolveSheetKind() 推断
    /// （标题 "_2D布局" 后缀 → 布局图；内容为语义拓扑 {nodes,edges} → 系统图；否则电气图）。
    /// </summary>
    private string _sheetKind = "";
    public string SheetKind { get => _sheetKind; set => SetProperty(ref _sheetKind, value); }


    /// <summary>
    /// 暂存当前图纸的完整 JSON（切换 Tab 时保存与还原）
    /// </summary>
    public string JsonContent { get; set; } = "{\"cells\":[]}";

    public DiagramMetadata Metadata { get; set; } = new();

    private bool _isDirty;
    public bool IsDirty { get => _isDirty; set => SetProperty(ref _isDirty, value); }

    //  用于 UI 真实双向联动的属性 
    private bool _isSelected;
    public bool IsSelected
    {
        get => _isSelected;
        set => SetProperty(ref _isSelected, value);
    }

    //  EPLAN 结构三维定位属性 
    private string _higherLevel = "GP";
    public string HigherLevel { get => _higherLevel; set => SetProperty(ref _higherLevel, value); } // =

    private string _location = "GPDB";
    public string Location { get => _location; set => SetProperty(ref _location, value); } // +

    private string _docType = "EFS1";
    public string DocType { get => _docType; set => SetProperty(ref _docType, value); } // &

    private int _pageIndex = 1;
    public int PageIndex { get => _pageIndex; set => SetProperty(ref _pageIndex, value); } // 页号

    // 自动合成完整 IEC 61355 页路径：例如 "=GP+GPDB&EFS1/1"
    public string FullPagePath => $"={HigherLevel}+{Location}&{DocType}/{PageIndex}";

    // 1. 页类型 (Page Type: 对应图3下拉项)
    private string _pageType = "多线原理图 (交互式)";
    public string PageType { get => _pageType; set => SetProperty(ref _pageType, value); }

    // 2. 页描述 (Page Description: 如 封面, 220V电源)
    private string _pageDescription = "原理图";
    public string PageDescription { get => _pageDescription; set => SetProperty(ref _pageDescription, value); }

    // 3. 图框名称 (如 A3_Landscape)
    private string _frameName = "A3_Landscape";
    public string FrameName { get => _frameName; set => SetProperty(ref _frameName, value); }

    // 4. 比例 (如 1:1)
    private string _scale = "1:1";
    public string Scale { get => _scale; set => SetProperty(ref _scale, value); }

    // 5. 栅格模数 (如 4.00 mm)
    private string _gridSize = "4.00 mm";
    public string GridSize { get => _gridSize; set => SetProperty(ref _gridSize, value); }

    // 6. 行业 (如 电气工程)
    private string _industry = "电气工程";
    public string Industry { get => _industry; set => SetProperty(ref _industry, value); }

    // 7. 工程表格表单 (EPLAN *.f26) —— 「新建页 → 表格名称」下拉选中的表单 SymbolType
    //    （如 Table_Cover）。空 = 本页不使用表单。真源见 ElectricalCatalog.TableForms。
    private string _tableFormName = "";
    public string TableFormName { get => _tableFormName; set => SetProperty(ref _tableFormName, value); }

    // 8. 对应的表单文件名（如 F26_001.f26），仅用于展示 / 导出。
    private string _tableFormFile = "";
    public string TableFormFile { get => _tableFormFile; set => SetProperty(ref _tableFormFile, value); }

}

public class WireRuleConfig : BindableBase
{
    private string _prefix = "A";
    public string Prefix { get => _prefix; set => SetProperty(ref _prefix, value); } // 前缀，如 "A", "W", "L"

    private int _startNumber = 101;
    public int StartNumber { get => _startNumber; set => SetProperty(ref _startNumber, value); } // 起始数字

    private int _digits = 3;
    public int Digits { get => _digits; set => SetProperty(ref _digits, value); } // 补零最小位数

    private int _step = 1;
    public int Step { get => _step; set => SetProperty(ref _step, value); } // 递增步长
}

/// AI 输出的完整多页电气工程图纸包
public class MultiSheetProjectDto
{
    [JsonPropertyName("projectName")]
    public string ProjectName { get; set; } = "自动化控制系统电气原理图";

    [JsonPropertyName("projectNo")]
    public string ProjectNo { get; set; } = "PRJ-2026-001";

    [JsonPropertyName("company")]
    public string Company { get; set; } = "自动化工程事业部";

    [JsonPropertyName("designer")]
    public string Designer { get; set; } = "AI电气架构师";

    [JsonPropertyName("sheets")]
    public List<SheetDefinitionDto> Sheets { get; set; } = new();
}

public class SheetDefinitionDto
{
    [JsonPropertyName("pageIndex")]
    public int PageIndex { get; set; } // 1 ~ 9

    [JsonPropertyName("sheetType")]
    public string SheetType { get; set; } = ""; // COVER, INDEX, PWR_MAIN, PWR_24V, MAIN_DRV, CTRL_SEC, PLC_DI, PLC_DQ, TERM_DEF

    [JsonPropertyName("title")]
    public string Title { get; set; } = "";

    [JsonPropertyName("docNo")]
    public string DocNo { get; set; } = "";

    [JsonPropertyName("nodes")]
    public List<SheetNodeDto> Nodes { get; set; } = new();

    [JsonPropertyName("edges")]
    public List<SheetEdgeDto> Edges { get; set; } = new();

    // 目录或端子排的专用表格数据
    [JsonPropertyName("tableData")]
    public List<Dictionary<string, string>>? TableData { get; set; }
}

public class SheetNodeDto
{
    [JsonPropertyName("id")] public string Id { get; set; } = "";
    [JsonPropertyName("type")] public string Type { get; set; } = "";
    [JsonPropertyName("label")] public string Label { get; set; } = "";
    [JsonPropertyName("attributes")] public Dictionary<string, string> Attributes { get; set; } = new();
}

public class SheetEdgeDto
{
    [JsonPropertyName("source")] public string Source { get; set; } = "";
    [JsonPropertyName("sourcePort")] public string SourcePort { get; set; } = "";
    [JsonPropertyName("target")] public string Target { get; set; } = "";
    [JsonPropertyName("targetPort")] public string TargetPort { get; set; } = "";
    [JsonPropertyName("wireNumber")] public string WireNumber { get; set; } = "";
}

public class ConvertedPin
{
    public string Id { get; set; } = "";
    public double X { get; set; }
    public double Y { get; set; }
}

public class ConvertedSymbol
{
    public string SvgMarkup { get; set; } = "";
    public double Width { get; set; }
    public double Height { get; set; }
    public List<ConvertedPin> Pins { get; set; } = new();
    public Dictionary<string, string> Attributes { get; set; } = new();

    // 便于调试/展示：这次转换实际使用的缩放比例（自动计算得出）
    public double AppliedScale { get; set; }
}


// 与外部 AI 约定的最小字段集合，用 record 单独定义，避免直接反序列化到
// ComponentTemplate（字段名/大小写不一定对得上，且不希望外部文件带 Id/IsBuiltIn 这类内部字段）
//
// ★ 支持「单条元件」与「批量数组」两种形态（见 ElectricalCatalog.ParseComponentJson）。
// ★ 新增 kind / panel* 字段：让导入的 JSON 能自己声明所属符号库种类与 2D 布局物理映射，
//    不再需要回来改前端硬编码。
public record ImportedComponentDto(
    string Name,
    string? Category,
    double? Width,
    double? Height,
    string? Color,
    List<ImportedPortDto> Ports,
    Dictionary<string, string>? Attributes, //型号、规格等电气属性字典
    string? Id = null,
    string? Kind = null,
    string? SvgMarkup = null,
    string? PanelDevice = null,
    int? PanelRail = null,
    bool? PanelIsDevice = null,
    bool? PanelStrip = null);

public record ImportedPortDto(string Id, string Group, double? X = null, double? Y = null);

// ══════════════════════════════════════════════════════════════════════════
//  ★ 符号库清单（manifest）—— 「元件库自动更新」的元数据载体
//
//  用途：把原先分散在 WPF 与前端 JS 里的硬编码清单，集中成一份可导入的 JSON：
//    · symbols        —— 任意符号的名称 / 分类 / 所属种类 / 2D 物理映射覆盖表
//    · panelDeviceMap —— 原理图符号 → 2D 物理器件(Graph_*) 的映射
//    · kindTabs       —— 符号库对话框的三个类型页签
//    · categoryOrder  —— 左栏分类排序
//    · cablePresets   —— 电缆规格候选
//
//  文件位置：<exe>/Components/library.manifest.json（首次运行自动生成默认清单）
// ══════════════════════════════════════════════════════════════════════════
public class SymbolLibraryManifest
{
    /// <summary>清单版本号，便于将来迁移。</summary>
    public int Version { get; set; } = 1;

    /// <summary>符号库类型页签：[{ kind, glyph, title }]。</summary>
    public List<SymbolKindTab> KindTabs { get; set; } = new();

    /// <summary>左栏分类排序（未列出的分类追加在末尾）。</summary>
    public List<string> CategoryOrder { get; set; } = new();

    /// <summary>任意符号（内置或自定义）的名称/分类/种类/2D 映射覆盖表。</summary>
    public List<SymbolManifestEntry> Symbols { get; set; } = new();

    /// <summary>原理图符号 Id → 2D 物理器件映射（等价于前端 PANEL_DEVICE_MAP）。</summary>
    public Dictionary<string, SymbolPanelMapping> PanelDeviceMap { get; set; } = new();

    /// <summary>电缆规格候选（下发给前端 setCablePresets）。</summary>
    public List<string> CablePresets { get; set; } = new();
}

public class SymbolKindTab
{
    public string Kind { get; set; } = "schematic";
    public string Glyph { get; set; } = "⚡";
    public string Title { get; set; } = "电气符号";
}

public class SymbolManifestEntry
{
    public string Id { get; set; } = "";
    public string? Name { get; set; }
    public string? Category { get; set; }

    /// <summary>schematic / graphic / system（空 = 按 Id 前缀推断）。</summary>
    public string? Kind { get; set; }

    /// <summary>2D 布局映射（等价于 panelDeviceMap 的单条目写法）。</summary>
    public SymbolPanelMapping? Panel { get; set; }
}

public class SymbolPanelMapping
{
    /// <summary>物理器件 Id（Graph_* / Panel_* / Physical_*）。</summary>
    public string Def { get; set; } = "";

    /// <summary>轨道：1=上(电源/保护) 2=中(控制) 3=下(端子/接地)，0=非导轨。</summary>
    public int Rail { get; set; }

    /// <summary>面板操作器件（按钮/指示灯/选择开关）单独一行。</summary>
    public bool Device { get; set; }

    /// <summary>端子类：合并成一根端子排。</summary>
    public bool Strip { get; set; }
}

public record WireListRow(
    [property: JsonPropertyName("from")] string From,
    [property: JsonPropertyName("wireNumber")] string WireNumber,
    [property: JsonPropertyName("to")] string To);

public record DanglingPortIssue(string NodeId, string PortId, string? SymbolType);

public record AuditIssue(string TargetId, string Severity, string Message, bool FromLocalRule = false);

// 2D 仿射变换（平移+旋转+缩放），用于展开嵌套的块参照(INSERT)坐标
public struct Affine2D
{
    public double A, B, C, D, E, F;

    public static Affine2D Identity => new Affine2D { A = 1, D = 1 };

    public static Affine2D Translate(double dx, double dy) => new Affine2D { A = 1, D = 1, E = dx, F = dy };

    public static Affine2D Rotate(double degrees)
    {
        double r = degrees * Math.PI / 180.0;
        double cos = Math.Cos(r), sin = Math.Sin(r);
        return new Affine2D { A = cos, B = sin, C = -sin, D = cos };
    }

    public static Affine2D Scale(double sx, double sy) => new Affine2D { A = sx, D = sy };

    // combined = this ∘ other，即 combined.Apply(p) == this.Apply(other.Apply(p))
    public Affine2D Multiply(Affine2D other) => new Affine2D
    {
        A = A * other.A + C * other.B,
        B = B * other.A + D * other.B,
        C = A * other.C + C * other.D,
        D = B * other.C + D * other.D,
        E = A * other.E + C * other.F + E,
        F = B * other.E + D * other.F + F
    };

    public (double X, double Y) Apply(double x, double y) => (A * x + C * y + E, B * x + D * y + F);

    // 用于圆/圆弧半径的近似缩放（非等比缩放时取几何平均值近似）
    public double EstimateUniformScale()
    {
        double det = A * D - B * C;
        return Math.Sqrt(Math.Abs(det));
    }

    // 用于圆弧角度的近似旋转修正（假设变换里没有明显的剪切/非等比失真）
    public double ExtractRotationDegrees() => Math.Atan2(B, A) * 180.0 / Math.PI;
}



public class PortSpec
{
    public string Id { get; set; } = "";
    public string Group { get; set; } = "";   // top / bottom / left / right
    public string Role { get; set; } = "";    // 可选：端子电气含义，如 "线圈+"
}

public class ComponentSpec
{
    public string Type { get; set; } = "";
    public string Name { get; set; } = "";
    public string Category { get; set; } = "";
    public bool IsBuiltIn { get; set; } = true;
    public bool IsFreeform { get; set; }      // GenericCustom：端子由节点自带 ports 声明
    public List<PortSpec> Ports { get; set; } = new();
    public Dictionary<string, string> Attributes { get; set; } = new();

    public bool HasPort(string id) => Ports.Any(p => p.Id == id);
}


public enum IssueSeverity { Error, Warning, Info }
public enum ResolveKind { Exact, Aliased, Ambiguous, Unknown }

public readonly record struct ResolveResult(ResolveKind Kind, ComponentSpec? Spec, string[] Candidates);

public sealed record ValidationIssue(IssueSeverity Severity, string Code, string Message, string? NodeId = null);



/// <summary>
/// EPLAN 级别端子实体模型 (符合 EPLAN 属性规范)
/// </summary>
public class TerminalRowModel : BindableBase
{
    public string Id { get; set; } = ""; // 画布节点 UUID

    // 1. 端子排定义标识符 (ID 20030: 例如 "=CAB1+DOOR-XT1")
    private string _strip = "XT1";
    public string Strip { get => _strip; set => SetProperty(ref _strip, value); }

    // 2. 端子代号 (ID 20031: 例如 "1", "2", "L1", "PE")
    private string _number = "1";
    public string Number { get => _number; set => SetProperty(ref _number, value); }

    // 3. EPLAN 核心：多层端子级别/层数 (Level: 0=单层, 1=顶层, 2=中层, 3=底层PE)
    private int _level = 0;
    public int Level { get => _level; set => SetProperty(ref _level, value); }

    // 4. EPLAN 核心：主端子标记 (IsMainTerminal: 勾选表示代表该物理部件，负责计入采购BOM)
    private bool _isMainTerminal = true;
    public bool IsMainTerminal { get => _isMainTerminal; set => SetProperty(ref _isMainTerminal, value); }

    // 5. 端子功能类别 (Category: 贯通端子 / 隔离端子 / 熔断器端子 / 保护接地端子)
    private string _category = "贯通端子";
    public string Category { get => _category; set => SetProperty(ref _category, value); }

    // 6. 工艺功能文本 (ID 20032: 如 "温度变送器信号", "主轴电机进线")
    private string _functionText = "";
    public string FunctionText { get => _functionText; set => SetProperty(ref _functionText, value); }

    // 7. 电位类型 (Potential Type: "24V", "0V", "L1", "N", "PE", "Signal")
    private string _potential = "";
    public string Potential { get => _potential; set => SetProperty(ref _potential, value); }

    // 8. 鞍形跳线组标识 (Saddle Jumper Group: 同排连续端子打上如 "S1", "S2" 自动生成金属梳状跳线)
    private string _saddleJumper = "";
    public string SaddleJumper { get => _saddleJumper; set => SetProperty(ref _saddleJumper, value); }

    // 9. 接线式跳线组 (Wire Jumper: 跨端子排或不相邻的导线跨接)
    private string _wireJumper = "";
    public string WireJumper { get => _wireJumper; set => SetProperty(ref _wireJumper, value); }

    // 10. 部件订货号 (Part Number: 如 "Phoenix 3001048 UK2.5B")
    private string _partNumber = "Phoenix UK2.5B";
    public string PartNumber { get => _partNumber; set => SetProperty(ref _partNumber, value); }

    // 画布坐标
    public int X { get; set; }
    public int Y { get; set; }
}



/// <summary>
/// EPLAN 级 PLC I/O 通道与连接点实体模型
/// </summary>
public class PlcChannelModel : BindableBase
{
    public string CellId { get; set; } = "";     // 画布 PLC 节点 UUID
    public string PortId { get; set; } = "";     // 端口物理编号 (如 "DI0", "DQ1")
    public string ModuleName { get; set; } = ""; // 模块位号 (如 "PLC1_DI", "PLC1_DQ")

    // 1. 信号方向/通道类型 (DI / DQ / AI / AQ)
    private string _type = "DI";
    public string Type { get => _type; set => SetProperty(ref _type, value); }

    // 2. PLC 物理地址 (ID 20038: 如 "I0.0", "Q0.0")
    private string _address = "I0.0";
    public string Address { get => _address; set => SetProperty(ref _address, value); }

    // 3. 符号地址 / 变量名 (ID 20039: 如 "SB1_ESD", "KM1_Forward")
    private string _symbolicAddress = "";
    public string SymbolicAddress { get => _symbolicAddress; set => SetProperty(ref _symbolicAddress, value); }

    // 4. 功能文本 / 工艺描述 (ID 20040: 如 "急停按钮输入信号", "电机正转驱动输出")
    private string _functionText = "";
    public string FunctionText { get => _functionText; set => SetProperty(ref _functionText, value); }

    // 5. 数据类型 (DataType: "BOOL", "BYTE", "WORD", "INT", "REAL")
    private string _dataType = "BOOL";
    public string DataType { get => _dataType; set => SetProperty(ref _dataType, value); }

    // 6. 关联的外部传感器/执行器目标 (Target Device: 自动反查连线的元件位号)
    private string _connectedTarget = "";
    public string ConnectedTarget { get => _connectedTarget; set => SetProperty(ref _connectedTarget, value); }

    // 6b. 现场设备的画布 UUID / 符号类型（前端扫描穿透拐角、T 节点、中断点后给出，
    //     C# 侧按 cellId 精确定位器件——位号标签会重名，不能当主键）
    public string ConnectedCellId { get; set; } = "";
    public string ConnectedSymbolType { get; set; } = "";

    // 6c. 同一通道穿透后找到的其他负载数（>0 说明一带多，需人工确认）
    public int ExtraTargets { get; set; }

    // 7. 所属插头/端子标识 (如 "X1", "X2")
    public string PlugName { get; set; } = "X1";
}



/// <summary>
/// 结构标识符条目 (支持 =, +, & 三种标识符)
/// </summary>
public class StructureIdentifierItem : BindableBase
{
    private string _code = "";
    public string Code { get => _code; set => SetProperty(ref _code, value); } // 标识符代码 (如 GP, GPDB, EFS1)

    private string _description = "";
    public string Description
    {
        get => _description;
        set
        {
            if (SetProperty(ref _description, value))
                RaisePropertyChanged(nameof(DescriptionDisplay));
        }
    } // 结构描述 (如 公用电源380V)

    /// <summary>
    /// 列表展示用的描述段（带全角括号）。
    /// ★ 2026-10-27 用户报障「选择弹窗为何后面有个（）」：XAML 原用
    ///   `StringFormat='({0})'` 硬套括号，描述为空时渲染出一个空的 `()`（小字号下像 `0`）。
    ///   改为空描述返回空串，调用方不再需要 StringFormat。
    /// </summary>
    [JsonIgnore]
    public string DescriptionDisplay =>
        string.IsNullOrWhiteSpace(_description) ? "" : $"({_description!.Trim()})";

    private bool _isValid = true;
    public bool IsValid { get => _isValid; set => SetProperty(ref _isValid, value); }
}

/// <summary>
/// 工程级结构标识符体系 (IEC 81346 / IEC 61355)。
///
/// ★★ 2026-10-27 用户实锤「项目树的高层/位置代号和结构标识符管理不一致，全是假的」：
///   · 旧实现三个集合是 **get-only + 硬编码样例**（GP/UP/SYS、GPDB/…/FIELD）——
///     和图上的 `data.higherLevel` / `data.location`（本工程是 "2" / "CAB1"）**毫无关系**，
///     用户点 `...` 打开结构标识符管理，看到的是一套与图纸无关的假清单；
///   · 更致命：get-only 集合 **STJ 反序列化不会填充**（与 Pages / DeviceDefinitions 同款教训）
///     ⇒ 用户在对话框里增删的条目，保存后重开工程全部丢失、又退回样例。
///   ⇒ 现在：集合一律带 setter（可落盘），默认**空**（不再造假数据），
///     由宿主 `SyncStructureIdentifiersFromCanvas()` 从画布实际使用的 =/+ 汇总补齐。
/// </summary>
public class ProjectStructureManager : BindableBase
{
    private ObservableCollection<StructureIdentifierItem> _higherLevelFunctions = new();

    // 1. 高层代号 (= 功能/系统)
    public ObservableCollection<StructureIdentifierItem> HigherLevelFunctions
    {
        get => _higherLevelFunctions;
        set => SetProperty(ref _higherLevelFunctions, value ?? new());
    }

    private ObservableCollection<StructureIdentifierItem> _mountingLocations = new();

    // 2. 位置代号 (+ 物理安装地点/柜体)
    public ObservableCollection<StructureIdentifierItem> MountingLocations
    {
        get => _mountingLocations;
        set => SetProperty(ref _mountingLocations, value ?? new());
    }

    private ObservableCollection<StructureIdentifierItem> _documentTypes = new()
    {
        new StructureIdentifierItem { Code = "Cover", Description = "封面" },
        new StructureIdentifierItem { Code = "Contents", Description = "目录" },
        new StructureIdentifierItem { Code = "Topology", Description = "拓扑" },
        new StructureIdentifierItem { Code = "Plate", Description = "布局" },
        new StructureIdentifierItem { Code = "Structure", Description = "结构" },
        new StructureIdentifierItem { Code = "BOM", Description = "物料清单" },
        new StructureIdentifierItem { Code = "Terminals", Description = "端子" },
        new StructureIdentifierItem { Code = "Cables", Description = "电缆" },
        new StructureIdentifierItem { Code = "EFA1", Description = "PLC总览" },
        new StructureIdentifierItem { Code = "EFS1", Description = "原理图" },
        new StructureIdentifierItem { Code = "ETH", Description = "网络" }
    };

    // 3. 文档类型 (& 图样技术种类，标准 12 大分类 —— 与图元无关，保留默认值)
    public ObservableCollection<StructureIdentifierItem> DocumentTypes
    {
        get => _documentTypes;
        set => SetProperty(ref _documentTypes, value ?? new());
    }

    /// <summary>
    /// 把画布 / 设备库实际使用到的结构代号并入清单（缺则补、不覆盖已有描述）。
    /// 返回新增条数。空代号忽略；比较忽略大小写。
    /// </summary>
    public int MergeCodes(IEnumerable<string>? higherLevels, IEnumerable<string>? locations,
                          IEnumerable<string>? documentTypes = null)
    {
        var added = 0;
        void Merge(ObservableCollection<StructureIdentifierItem> target, IEnumerable<string>? codes)
        {
            if (codes == null) return;
            var exist = new HashSet<string>(target.Select(x => (x.Code ?? "").Trim().ToUpperInvariant()));
            foreach (var raw in codes)
            {
                var code = (raw ?? "").Trim();
                if (code.Length == 0) continue;
                if (!exist.Add(code.ToUpperInvariant())) continue;
                target.Add(new StructureIdentifierItem { Code = code, Description = "" });
                added++;
            }
        }
        Merge(HigherLevelFunctions, higherLevels);
        Merge(MountingLocations, locations);
        // ★ 2026-10-27：文档类型(&) 同属结构标识符体系，一并汇总（页级 DocType 来源）
        Merge(DocumentTypes, documentTypes);
        return added;
    }
}

/// <summary>
/// 结构标识符「改名」指令（★ 2026-10-27 用户报障「修改后保存无效」的正解）。
///
/// 背景：结构标识符库只是"代号 → 描述"的字典，图纸里页/图元各存自己的 `=代号`。
/// 在「结构标识符管理」里把代号从 `2` 改成 `MC2` 时，若不级联改引用，
/// 图上仍写着 `2`、下次 `SyncStructureIdentifiersFromCanvas()` 又把 `2` 加回库 ⇒ 用户看到"改了没用"。
/// 因此对话框只负责产出**改名清单**，由宿主落库到所有引用点（页级 + 图元 + 设备库 + 当前画布）。
/// </summary>
public sealed class StructureRename
{
    /// <summary>结构种类：HigherLevel(=) / Location(+) / DocType(&amp;)。</summary>
    public string Kind { get; set; } = "HigherLevel";
    public string OldCode { get; set; } = "";
    public string NewCode { get; set; } = "";
}


public class ProjectTreeNode : BindableBase
{
    public string Name { get; set; } = "";
    public string DisplayText { get; set; } = "";
    public string NodeType { get; set; } = ""; // "Project", "HigherLevel", "Location", "DocType", "Page"
    public string IconGlyph { get; set; } = "";
    public string IconColor { get; set; } = "#38BDF8";

    // ★ R11：鼠标悬浮在节点图标上时，用气泡提示该节点在页树中的「层级类型」
    //   （高层代号 = / 位置代号 + / 文档类型 & / 页 …），避免只看 ≡ ▣ & 符号猜含义。
    public string ToolTipText { get; set; } = "";

    // 关联的真实图纸对象 (仅当 NodeType == "Page" 时有值)
    public DiagramTabItem? TargetPage { get; set; }

    public ProjectTreeNode? Parent { get; set; }
    public ObservableCollection<ProjectTreeNode> Children { get; set; } = new();

    private bool _isExpanded = true;
    public bool IsExpanded { get => _isExpanded; set => SetProperty(ref _isExpanded, value); }

    // ★ Round 12：默认 false。旧默认 true 会让 TreeViewItem 的 IsSelected 双向绑定
    //   在每次 RefreshProjectTree 重建节点后全部置 true —— WPF TreeView 单选，
    //   各容器把选中态写回模型的竞争中最后一个胜出，高亮落在最后一个节点上
    //   （用户报障："双击项目图纸，高亮会跳到最后一张图纸"）。
    //   现在只有 RefreshProjectTree 主动为当前活跃页打 true，其余一律 false。
    private bool _isSelected = false;
    public bool IsSelected { get => _isSelected; set => SetProperty(ref _isSelected, value); }
}

/// <summary>
/// 单个项目属性键值对 (对应图1中的属性名与数值表格)
/// </summary>
public class ProjectPropertyRow : BindableBase
{
    private string _name = "";
    public string Name { get => _name; set => SetProperty(ref _name, value); } // 属性名 (如 "项目描述")

    private string _value = "";
    public string Value { get => _value; set => SetProperty(ref _value, value); } // 数值 (如 "预处理小型化电气图")


    //  核心扩展：是否为下拉选择项，以及下拉选项列表 
    public bool IsComboBox => Options != null && Options.Count > 0;

    public List<string> Options { get; set; } = new();
    public bool IsReadOnly { get; set; } = false;

    // ★ 新增属性：指定编辑器类型(Text, ComboBox, TemplatePicker)
    public string EditorType { get; set; } = "Text";

    // ★ 新增属性：供下拉框绑定的数据源
    public ObservableCollection<string> SelectionList { get; set; }


}

/// <summary>
/// 「符号数据」Tab 连接点图示的一行（按端口组归类：上 / 下 / 左 / 右 / 其它）。
/// 数据源 = SelectedComponentInfo.Ports（前端 getCellDisplayInfo 真实回读），
/// 用来替换旧版硬编码的「线圈 + 1/2 引脚」假图例（用户实锤"除了变量其他全是假数据"）。
/// </summary>
public class SymbolPortGroupRow : BindableBase
{
    private string _groupLabel = "";
    /// <summary>端口组中文名（上 / 下 / 左 / 右 / 其它）。</summary>
    public string GroupLabel { get => _groupLabel; set => SetProperty(ref _groupLabel, value); }

    private string _portNames = "";
    /// <summary>该组全部连接点名（如 "A1  A2" / "L1  L2  L3"）。</summary>
    public string PortNames { get => _portNames; set => SetProperty(ref _portNames, value); }
}

/// <summary>
/// 单项图纸类型统计指标 (对应图2中的统计明细)
/// </summary>
public class PageTypeStatisticRow : BindableBase
{
    public string PageType { get; set; } = "";     // 页类型 (如 "多线原理图", "安装板布局")
    public int Count { get; set; } = 0;             // 数量 (页数)
    public string LastModified { get; set; } = "-"; // 最后更改时间
    public int FrozenCount { get; set; } = 0;       // 冻结页数
}



/// <summary>
/// EPLAN 对象层级的结构规则项（对应“结构”页，定义每类设备如何继承结构标识符）
/// </summary>
public class StructureRuleItem : BindableBase
{
    public string ObjectType { get; set; } = "";    // 对象类型，如 "页: (P)", "常规设备: (G)", "端子排: (T)"

    private string _rule = "高层代号和位置代号";
    public string Rule { get => _rule; set => SetProperty(ref _rule, value); } // 当前选中的结构规则

    public List<string> AvailableRules { get; set; } = new()
    {
        "高层代号和位置代号",
        "仅高层代号",
        "仅位置代号",
        "高层代号数",
        "顺序编号",
        "用户自定义"
    };
}

/// <summary>
/// EPLAN 项目检查状态项（对应“状态”页中的各项检查结果指标）
/// </summary>
public class ProjectCheckStatusItem : BindableBase
{
    public int Id { get; set; }                     // ID (如 1, 2, 3)
    public string CheckTarget { get; set; } = "";   // 检查对象，如 "端子", "PLC/总线", "设备", "中断点"
    public string CheckDate { get; set; } = "";     // 检查日期
    public string Version { get; set; } = "2026.0"; // 版本
    public string BuildNo { get; set; } = "17561";  // 构件编号
    public string ConfigName { get; set; } = "默认"; // 检查配置

    private int _errors;
    public int Errors { get => _errors; set => SetProperty(ref _errors, value); } // 错误数

    private int _warnings;
    public int Warnings { get => _warnings; set => SetProperty(ref _warnings, value); } // 警告数
}



/// <summary>
/// 计算聚合结果的数据传输对象
/// </summary>
public class AggregatedPageProperties
{
    public string FullPageNameDisplay { get; set; } = "<<...>>";
    public string PageTypeDisplay { get; set; } = "<<...>>";
    public string PageDescDisplay { get; set; } = "<<...>>";

    // 穿透子窗口的各分量确定性
    public string HigherLevelDisplay { get; set; } = "<<...>>";
    public string LocationDisplay { get; set; } = "<<...>>";
    public string DocTypeDisplay { get; set; } = "<<...>>";
    public string PageNameDisplay { get; set; } = "<<...>>";

    // 属性明细表聚合
    public string ScaleDisplay { get; set; } = "1:1";
    public string GridSizeDisplay { get; set; } = "4.00 mm";
    public string FrameNameDisplay { get; set; } = "A3_Landscape";

    /// <summary>工程表格表单聚合（唯一时给出表单标识，多页分歧给 &lt;&lt;...&gt;&gt;）。</summary>
    public string TableFormNameDisplay { get; set; } = "";

    public bool IsSinglePage { get; set; } = false;
    public List<DiagramTabItem> SourcePages { get; set; } = new();
}

public static class PagePropertyAggregationEngine
{
    /// <summary>
    /// 核心算法：根据传入的目标图纸集合，计算出 100% 吻合 6 大规则的聚合结果
    /// </summary>
    public static AggregatedPageProperties Calculate(List<DiagramTabItem> pages)
    {
        var result = new AggregatedPageProperties
        {
            SourcePages = pages
        };

        if (pages == null || pages.Count == 0)
        {
            return result;
        }


        // 规则 1 & 规则 3：只有 1 张图纸 (绝对 1 对 1)，所有属性全部清晰确定！

        if (pages.Count == 1)
        {
            var p = pages[0];
            result.IsSinglePage = true;
            result.FullPageNameDisplay = p.FullPagePath;
            result.PageTypeDisplay = p.PageType;
            result.PageDescDisplay = p.Title;

            result.HigherLevelDisplay = p.HigherLevel;
            result.LocationDisplay = p.Location;
            result.DocTypeDisplay = p.DocType;
            result.PageNameDisplay = p.PageIndex.ToString();

            result.ScaleDisplay = p.Scale;
            result.GridSizeDisplay = p.GridSize;
            result.FrameNameDisplay = p.FrameName;
            result.TableFormNameDisplay = p.TableFormName ?? "";
            return result;
        }


        // 规则 2 & 4 & 6：多张图纸 (1 对多)，完整页名和页描述必定无法确定

        result.IsSinglePage = false;
        result.FullPageNameDisplay = "<<...>>";
        result.PageDescDisplay = "<<...>>";
        result.PageNameDisplay = "<<...>>";


        // 规则 5：页类型推导 —— 只有全部子页类型完全一致时才确定显示，否则 <<...>>

        var distinctPageTypes = pages.Select(p => p.PageType).Distinct().ToList();
        if (distinctPageTypes.Count == 1)
        {
            // 所有子页类型完全相同 (例如截图 1: 全是 "多线原理图 (交互式)")
            result.PageTypeDisplay = distinctPageTypes[0];
        }
        else
        {
            // 存在分歧 (例如截图 3: 既有安装板布局又有原理图)
            result.PageTypeDisplay = "<<...>>";
        }


        // 子窗口结构分量 (=, +, &) 的单值性投影推导 (供弹窗 ... 穿透使用)

        var distinctH = pages.Select(p => p.HigherLevel).Distinct().ToList();
        result.HigherLevelDisplay = distinctH.Count == 1 ? distinctH[0] : "<<...>>";

        var distinctL = pages.Select(p => p.Location).Distinct().ToList();
        result.LocationDisplay = distinctL.Count == 1 ? distinctL[0] : "<<...>>";

        var distinctD = pages.Select(p => p.DocType).Distinct().ToList();
        result.DocTypeDisplay = distinctD.Count == 1 ? distinctD[0] : "<<...>>";

        // 属性明细推导
        var distinctScale = pages.Select(p => p.Scale).Distinct().ToList();
        result.ScaleDisplay = distinctScale.Count == 1 ? distinctScale[0] : "<<...>>";

        var distinctGrid = pages.Select(p => p.GridSize).Distinct().ToList();
        result.GridSizeDisplay = distinctGrid.Count == 1 ? distinctGrid[0] : "<<...>>";

        var distinctFrame = pages.Select(p => p.FrameName).Distinct().ToList();
        result.FrameNameDisplay = distinctFrame.Count == 1 ? distinctFrame[0] : "<<...>>";

        var distinctTable = pages.Select(p => p.TableFormName ?? "").Distinct().ToList();
        result.TableFormNameDisplay = distinctTable.Count == 1 ? distinctTable[0] : "<<...>>";

        return result;
    }
}


/// <summary>
/// 电气工程项目对象
/// </summary>
/// <summary>
/// 工程设备库条目（功能定义 → 属性对话框建档产物）。
/// 覆盖三类：普通设备 / 端子排定义（IsTerminalStrip）/ 母线定义（IsBusbar）。
/// </summary>
public class DeviceDefinitionModel : BindableBase
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");

    private string _displayTag = "-K1";
    /// <summary>显示设备标识符（位号，如 -XT1 / -W1 / -K1）。</summary>
    public string DisplayTag { get => _displayTag; set => SetProperty(ref _displayTag, value); }

    private string _fullDeviceTag = "";
    /// <summary>完整设备标识符（=高层+位置-位号）。</summary>
    public string FullDeviceTag { get => _fullDeviceTag; set => SetProperty(ref _fullDeviceTag, value); }

    private string _higherLevel = "";
    public string HigherLevel { get => _higherLevel; set => SetProperty(ref _higherLevel, value); }

    private string _location = "";
    public string Location { get => _location; set => SetProperty(ref _location, value); }

    /// <summary>功能定义目录名（如 "端子排定义" / "母线" / "线圈,触点和保护电路"）。</summary>
    public string FunctionCategory { get; set; } = "";

    /// <summary>工业标识字母（X=端子排 / W=母线 / K=线圈…）。</summary>
    public string IdentifierLetter { get; set; } = "K";

    private string _functionText = "";
    public string FunctionText { get => _functionText; set => SetProperty(ref _functionText, value); }

    private string _techParam = "";
    public string TechParam { get => _techParam; set => SetProperty(ref _techParam, value); }

    private List<ComponentPartRow> _parts = new();
    /// <summary>
    /// 部件分配表（BOM）：设备树右键「新建」建档时，由属性对话框「部件」Tab 带入，随 .elecproj 持久化。
    /// ★ 必须提供 setter：System.Text.Json 不反序列化只读集合（实测 get-only 属性加载后 Count=0）。
    /// </summary>
    public List<ComponentPartRow> Parts { get => _parts; set => SetProperty(ref _parts, value ?? new List<ComponentPartRow>()); }

    /// <summary>端子排定义专用：排代号（如 XT1）。</summary>
    public string StripCode { get; set; } = "";

    /// <summary>是否端子排定义（功能定义 = 端子排定义）。</summary>
    public bool IsTerminalStrip { get; set; }

    /// <summary>是否母线定义（功能定义 = 母线）。</summary>
    public bool IsBusbar { get; set; }

    /// <summary>是否电缆定义（功能定义 = 电缆定义）。</summary>
    public bool IsCable { get; set; }

    /// <summary>创建时间（yyyy-MM-dd HH:mm:ss）。</summary>
    public string CreatedTime { get; set; } = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss");

    /// <summary>列表显示用的类型徽标。</summary>
    public string KindBadge => IsTerminalStrip ? "端子排" : (IsBusbar ? "母线" : (IsCable ? "电缆" : "设备"));
}

/// <summary>
/// ★ 2026-10-25：PLC 变量映射条目（随工程一起落盘，避免每次重开都要重新配）。
///   NodeId   = 画布图元 Id（如 sb1 / km1）
///   PortId   = 该图元的具体端口（DQ0 / 13 / A1 …；一个元件可有多路，目前主要供人读）
///   PlcAddress = 规范化后的 S7 地址（DB1.DBX0.0 / M10.0 …）
/// </summary>
public class PlcMappingEntry
{
    public string NodeId { get; set; } = "";
    public string PortId { get; set; } = "";
    public string PlcAddress { get; set; } = "";
}

/// <summary>
/// ★ 2026-10-28 PLC 通讯配置（用户定版：连接参数 + 信号映射**写在一起**、每个项目独立、
///   存在与 <c>&lt;工程名&gt;.elecproj</c> 平级的 <c>&lt;工程名&gt;.plc</c>）。
///   以前映射藏在 .elecproj 的 PlcMappings，连接参数（IP/port/rack/slot/型号）完全不持久化，
///   每次开面板都要重填。现在统一到 .plc：连接参数 + 映射一文件搞定。
/// </summary>
public sealed class PlcConnectionConfig
{
    public int Version { get; set; } = 1;
    public string Protocol { get; set; } = "SiemensS7";
    public string IpAddress { get; set; } = "";
    public int Port { get; set; } = 102;
    public int Rack { get; set; } = 0;
    public int Slot { get; set; } = 1;
    /// <summary>PLC 型号文本（S7-200 SMART / S7-1200 / S7-1500 / S7-300 / S7-400）。</summary>
    public string CpuFamily { get; set; } = "S7-1200";
    /// <summary>Modbus TCP 从站地址（unitId，1~247）；Protocol=ModbusTcp 时才用。</summary>
    public int ModbusUnitId { get; set; } = 1;
    /// <summary>
    /// ★ 通用连接参数：键 = 协议描述子里声明的参数 Key（host/port/unitId/cpuType…），值 = 用户填的文本。
    ///   面板的连接表单按描述子动态生成，所以新增协议不用改这个模型，也不用改面板 XAML。
    ///   上面那几个标量字段是旧版 .plc 的读入通道，只在没有对应参数键时兜底。
    /// </summary>
    public Dictionary<string, string> Parameters { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public int PollIntervalMs { get; set; } = 500;
    /// <summary>信号映射（与 .elecproj 里的 PlcMappings 同构；.plc 是新真源）。</summary>
    public List<PlcMappingEntry> Mappings { get; set; } = new();
}

public class ElectricalProjectModel : BindableBase
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");

    // 项目名称
    private string _projectName = "新建电气项目";
    public string ProjectName
    {
        get => _projectName;
        set => SetProperty(ref _projectName, value);
    }

    // 工程物理文件路径 (*.elecproj / *.json)
    public string? ProjectFilePath { get; set; }

    // 必须提供 get 和 set，否则反序列化时图纸列表直接被吞掉
    private ObservableCollection<DiagramTabItem> _pages = new();
    public ObservableCollection<DiagramTabItem> Pages
    {
        get => _pages;
        set => SetProperty(ref _pages, value);
    }

    /// <summary>
    /// ★ 2026-10-25：PLC 变量映射（元件 ↔ PLC 地址），随 .elecproj 落盘。
    ///   以前映射只活在 PlcCommunicationService 单例里 ⇒ 每次重开都要「从画布导入」重配，
    ///   且切工程时上一个工程的映射会串到下一个工程（全局单例）。
    /// </summary>
    public List<PlcMappingEntry> PlcMappings { get; set; } = new();

    /// <summary>
    /// 工程设备库：经「功能定义 → 属性(元件)」流程创建的未放置/已建档设备
    /// （普通设备 / 端子排定义 / 母线定义）。与画布图元互补——这里是「设计数据」，
    /// 画布是「布置数据」；持久化随 .elecproj 一起落盘。
    /// ★ 必须提供 set：STJ 实测（.NET 10 + IncludeFields）不反序列化只读集合属性
    ///   （get-only round-trip 后 Count=0）→ 重启/重开工程后整个设备库会被吞空。
    ///   与 Pages 同款教训，2026-10-17 补（连带 DeviceDefinitionModel.Parts 落盘才真正成立）。
    /// </summary>
    private ObservableCollection<DeviceDefinitionModel> _deviceDefinitions = new();
    public ObservableCollection<DeviceDefinitionModel> DeviceDefinitions
    {
        get => _deviceDefinitions;
        set => SetProperty(ref _deviceDefinitions, value);
    }


    // 该工程独立的结构标识符体系 (=, +, &)
    public ProjectStructureManager StructureManager { get; set; } = new();

    // 该工程的项目全局元数据 (创建人、公司、日期等)
    public ObservableCollection<ProjectPropertyRow> ProjectProperties { get; } = new();

    private bool _isExpanded = true;
    public bool IsExpanded { get => _isExpanded; set => SetProperty(ref _isExpanded, value); }

    // ★ 已关闭标记：关闭项目 = 归档（数据完整保留在工作区），树上显示灰色节点、可右键重新打开。
    //   绝不物理删除 —— 否则「关闭项目 → 再打开」就是永久丢数据。
    public bool IsClosed { get; set; }

    // ★★ 内置项目标记（随工作区持久化）。
    //   「内置演示项目」由 DemoProjectService 在启动时保证存在：
    //     · 关闭 = 归档（IsClosed=true），**绝不从工作区移除** → 内置项目无法被删除；
    //     · 内容可任意修改（改动照常落盘）；
    //     · 万一工作区被清空/损坏，启动时会用随程序内置的模板重新播种。
    public bool IsBuiltIn { get; set; }

    /// <summary>
    /// ★ 内置演示项目的「模板指纹」：播种时内置模板内容的 SHA-256（由 DemoProjectService 维护，
    ///   随 .elecproj 持久化）。用途 = 「保活升级」：下次启动若发现内置模板已更新（指纹不同），
    ///   且本副本的当前内容指纹仍与播种时一致（= 用户没动过），就自动刷新成最新模板——
    ///   修复「工作区副本遮蔽新模板，重跑生成器后应用仍显示旧演示」的坑（2026-10-19）。
    ///   null = 旧数据/未指纹化：保守不动，仅提示运行 tools/reset-demo-workspace.sh。
    /// </summary>
    public string? BuiltInTemplateHash { get; set; }
}


// 树节点类型枚举
public enum ReportTreeNodeType
{
    Project,    // 根节点：工程名 (hzsh_fxxw)
    Section,    // 大分类：“页” 或 “嵌入式报表”
    Category,   // 报表类型：“目录”、“端子图表”等
    ReportItem  // 具体的报表块：“+ACB-W10 ...”
}


public class ReportPropertyRow
{
    public string PropertyName { get; set; } = string.Empty;
    public string Value { get; set; } = string.Empty;
    public bool IsReadOnly { get; set; } = false;
    public bool IsCheckBox { get; set; } = false;
}

// 单个报表块持有的完整属性集（对应图 1 右侧列表）
public class ReportBlockProperties
{
    public ObservableCollection<ReportPropertyRow> Rows { get; set; } = new();
}


public class ReportTreeNode : BindableBase
{
    private ReportTreeNodeType _nodeType;
    private string _name = string.Empty;
    private string _icon = "📁";
    private ObservableCollection<ReportTreeNode> _children = new();
    private ObservableCollection<ReportPropertyRowItem>? _properties;
    private bool _isSelected;
    private bool _isExpanded;

    public ReportTreeNodeType NodeType
    {
        get => _nodeType;
        set => SetProperty(ref _nodeType, value);
    }

    public string Name
    {
        get => _name;
        set => SetProperty(ref _name, value);
    }

    public string Icon
    {
        get => _icon;
        set => SetProperty(ref _icon, value);
    }

    public ObservableCollection<ReportTreeNode> Children
    {
        get => _children;
        set => SetProperty(ref _children, value);
    }

    public ObservableCollection<ReportPropertyRowItem>? Properties
    {
        get => _properties;
        set => SetProperty(ref _properties, value);
    }

    public bool IsSelected
    {
        get => _isSelected;
        set => SetProperty(ref _isSelected, value);
    }

    public bool IsExpanded
    {
        get => _isExpanded;
        set => SetProperty(ref _isExpanded, value);
    }
}

public class ReportPropertyRowItem : BindableBase
{
    private string _propertyName = string.Empty;
    private ObservableCollection<string>? _selectionList;

    private string _value = string.Empty;
    private bool _boolValue;
    private bool _isEnabled = true;
    private string _editorType = "Text";

    public string PropertyName
    {
        get => _propertyName;
        set => SetProperty(ref _propertyName, value);
    }

    public ObservableCollection<string>? SelectionList
    {
        get => _selectionList;
        set => SetProperty(ref _selectionList, value);
    }

    public string EditorType
    {
        get => _editorType;
        set
        {
            if (SetProperty(ref _editorType, value))
            {
                RaisePropertyChanged(nameof(IsCheckBox));
                RaisePropertyChanged(nameof(IsComboBox));
                RaisePropertyChanged(nameof(IsPicker));
                RaisePropertyChanged(nameof(IsText));
            }
        }
    }

    public bool IsCheckBox
    {
        get => EditorType == "CheckBox";
        set
        {
            if (value)
                EditorType = "CheckBox";
            else if (IsCheckBox)
                EditorType = "Text";
        }
    }

    public bool IsComboBox
    {
        get => EditorType == "ComboBox";
        set
        {
            if (value)
                EditorType = "ComboBox";
            else if (IsComboBox)
                EditorType = "Text";
        }
    }

    public bool IsPicker
    {
        get => EditorType == "Picker";
        set
        {
            if (value)
                EditorType = "Picker";
            else if (IsPicker)
                EditorType = "Text";
        }
    }

    public bool IsText
    {
        get => EditorType == "Text";
        set
        {
            if (value)
                EditorType = "Text";
        }
    }

    public bool IsEnabled
    {
        get => _isEnabled;
        set => SetProperty(ref _isEnabled, value);
    }

    public string Value
    {
        get => _value;
        set
        {
            if (SetProperty(ref _value, value))
            {
                ValueChangedCallback?.Invoke(PropertyName, _value);
            }
        }
    }

    public bool BoolValue
    {
        get => _boolValue;
        set
        {
            if (SetProperty(ref _boolValue, value))
            {
                BoolValueChangedCallback?.Invoke(PropertyName, _boolValue);
            }
        }
    }

    public Action<string, string>? ValueChangedCallback { get; set; }

    public Action<string, bool>? BoolValueChangedCallback { get; set; }
}


/// <summary>
/// 全局工程报表数据持久化中心（避免关闭窗口数据丢失）
/// </summary>
public static class ReportProjectDataManager
{
    // 每个项目名称对应一套独立的报表与模板树数据
    private static readonly Dictionary<string, (ObservableCollection<ReportTreeNode> Reports, ObservableCollection<ReportTreeNode> Templates)> _projectCaches = new();

    public static bool HasProjectData(string projectName) => _projectCaches.ContainsKey(projectName);

    public static (ObservableCollection<ReportTreeNode> Reports, ObservableCollection<ReportTreeNode> Templates) GetProjectData(string projectName)
    {
        return _projectCaches[projectName];
    }

    public static void SaveProjectData(string projectName, ObservableCollection<ReportTreeNode> reports, ObservableCollection<ReportTreeNode> templates)
    {
        _projectCaches[projectName] = (reports, templates);
    }
}


public static class TemplateAssetCatalog
{
    // 1. 图框模板清单 (*.f26 / Plot Frames)
    public static readonly List<string> PlotFrameTemplates = new()
    {
        "A3_Landscape (标准A3横向通栏)",
        "FN1_013_FD (施耐德/富岛标准图框)",
        "GB_Standard_A3 (国家标准A3)",
        "GB_Standard_A4 (国家标准A4竖向)",
        "IEC_Standard_A3 (国际电工标准)",
        "无图框"
    };

    // 2. 表格模板清单 (*.fn1 / Forms 报表结构模板)
    public static readonly List<string> FormTemplates = new()
    {
        "F26_001_FD (标准封面扉页)",
        "F01_001_FD (图纸目录与工程清单)",
        "F13_001_FD (端子连接图表)",
        "F10_001_FD (电缆总览表)",
        "F02_001_FD (物料订货BOM采购清单)",
        "F04_001_FD (PLC通道分配表)"
    };

    // 3. 栅格标准模数 (EPLAN 5大金标准)
    public static readonly List<string> GridSizes = new()
    {
        "1.00 mm (微调/面板)",
        "2.00 mm (辅助紧凑)",
        "4.00 mm (原理图标准)",
        "8.00 mm (动力大间距)",
        "16.00 mm (大框架)"
    };

    // 4. 行业标准分类
    public static readonly List<string> Industries = new()
    {
        "电气工程",
        "流体工程 (气动/液压)",
        "工艺工程 (P&ID流程)",
        "机械自动化",
        "建筑电气"
    };
}


/// <summary>
/// 连接编号单组增量规则行 (对应图1的表格)
/// </summary>
public class ConnectionGroupRuleRow : BindableBase
{
    private string _groupName = "常规连接";
    public string GroupName { get => _groupName; set => SetProperty(ref _groupName, value); } // 连接组

    private string _scope = "单个连接";
    public string Scope { get => _scope; set => SetProperty(ref _scope, value); } // 范围

    private int _startValue = 1;
    public int StartValue { get => _startValue; set => SetProperty(ref _startValue, value); } // 起始值

    private int _step = 1;
    public int Step { get => _step; set => SetProperty(ref _step, value); } // 增量

    private bool _isGrouped = true;
    public bool IsGrouped { get => _isGrouped; set => SetProperty(ref _isGrouped, value); } // 组勾选
}

/// <summary>
/// 连接编号配置方案实体 (对应图2/图3，可新建、保存、删除方案)
/// </summary>
public class ConnectionNumberingScheme : BindableBase
{
    private string _name = "默认";
    public string Name { get => _name; set => SetProperty(ref _name, value); } // 方案名 (默认/基于电位/基于连接/基于信号)

    private string _description = "默认配置";
    public string Description { get => _description; set => SetProperty(ref _description, value); }

    // Tab 1: 筛选器 (行业与功能定义)
    public bool TradeElectrical { get; set; } = true; // 电气工程
    public bool TradePneumatic { get; set; } = true;  // 气动
    public bool TradeHydraulic { get; set; } = true;  // 液压

    public bool FuncGeneral { get; set; } = true;     // 一般连接
    public bool FuncWire { get; set; } = true;        // 导线
    public bool FuncCable { get; set; } = false;      // 电缆
    public bool FuncSaddleJumper { get; set; } = false;// 鞍形跳线

    // Tab 2: 放置设置 (图3)
    public string SymbolLibrary { get; set; } = "SPECIAL";
    public string SymbolName { get; set; } = "308 / CDP";
    public string Variant { get; set; } = "变量 A";

    // 放置数策略: 0=每个独立部分, 1=每个连接一次, 2=每页一次, 3=开端和末尾
    public int PlacementMode { get; set; } = 0;
    public bool AlignPlacement { get; set; } = true; // 使放置相互对齐

    // 默认增量规则行
    public ObservableCollection<ConnectionGroupRuleRow> Rules { get; } = new()
    {
        new ConnectionGroupRuleRow { GroupName = "常规连接", Scope = "单个连接", StartValue = 1, Step = 1, IsGrouped = true }
    };
}

/// <summary>
/// 全局连接编号配置方案管理器
/// </summary>
public class ConnectionNumberingConfigManager : BindableBase
{
    public ObservableCollection<ConnectionNumberingScheme> Schemes { get; } = new()
    {
        new ConnectionNumberingScheme { Name = "默认", Description = "系统默认线号编号配置" },
        new ConnectionNumberingScheme { Name = "基于电位", Description = "相同电位导线赋予统一编号" },
        new ConnectionNumberingScheme { Name = "基于连接", Description = "按从上到下、从左到右每个独立连接唯一编号" },
        new ConnectionNumberingScheme { Name = "基于信号", Description = "按PLC信号流与回路源头编号" }
    };
}


/// <summary>
/// EPLAN 部件参考数据行 (对应 Tab 4 部件分配表格)
/// </summary>
public class ComponentPartRow : BindableBase
{
    private string _partNumber = "";
    public string PartNumber { get => _partNumber; set => SetProperty(ref _partNumber, value); } // 部件编号 (如 LC1N2501M5N)

    private int _count = 1;
    public int Count { get => _count; set => SetProperty(ref _count, value); } // 件数/数量

    private string _orderNumber = "";
    /// <summary>订货号（如 LC1N2501M5N / 供应商订货编号）——部件汇总表核心列。</summary>
    public string OrderNumber { get => _orderNumber; set => SetProperty(ref _orderNumber, value); }

    private string _partVariable = "1";
    /// <summary>部件变量（EPLAN 部件变量，如 1 / 2 / 3）。</summary>
    public string PartVariable { get => _partVariable; set => SetProperty(ref _partVariable, value); }

    private int _unitQty = 1;
    /// <summary>项目单位数量。</summary>
    public int UnitQty { get => _unitQty; set => SetProperty(ref _unitQty, value); }

    private string _manufacturer = "施耐德";
    public string Manufacturer { get => _manufacturer; set => SetProperty(ref _manufacturer, value); } // 制造商

    private string _supplier = "施耐德";
    public string Supplier { get => _supplier; set => SetProperty(ref _supplier, value); }     // 供应商
}

/// <summary>
/// 元件综合属性全量数据容器 (打通 4 大 Tab 数据)
/// </summary>
public class DeviceFullPropertyModel : BindableBase
{
    // ============ Tab 1: 核心设备标识 ============
    public string Id { get; set; } = "";
    public string DisplayTag { get; set; } = "-KM1";       // 显示标识符
    public string FullDeviceTag { get; set; } = "=2+4-KM1";// 完整标识符
    /// <summary>高层代号（=，如 "2"）——结构化字段，供报表/关联参考消费。</summary>
    public string HigherLevel { get; set; } = "";
    /// <summary>位置代号（+，如 "CAB1"）——结构化字段。</summary>
    public string Location { get; set; } = "";
    public string ConnectionPoints { get; set; } = "";    // 连接点代号（宿主开窗按真实端口名回填）
    public string TechParam { get; set; } = "";            // 技术参数
    public string FunctionText { get; set; } = "总电源";    // 功能文本
    public bool IsMainFunction { get; set; } = true;       // 主功能 (M)

    // ============ Tab 2: 显示格式 ============
    public double FontSizeMm { get; set; } = 1.8;
    public string TextColorHex { get; set; } = "#22C55E";  // 绿色高亮
    public double TextAngle { get; set; } = 0.0;
    public double TextOffsetX { get; set; } = -6.0;
    public double TextOffsetY { get; set; } = -3.84;

    // ============ Tab 3: 符号与图形数据 ============
    // ★ 这些字段原先带假默认值（"IEC_symbol" / "20 / K" / "机电驱动装置,常规继电器线圈" /
    //   "电气工程: 线圈" / 2），而旧 XAML 全是硬编码文本 → 用户看到的就是这批假数据
    //   （"符号与数据 tab，除了变量，其他全是假数据"实锤）。现一律清空，
    //   由宿主 ShowDevicePropertiesCoreAsync / 建档路径按**真实数据**填充后随参下发；
    //   绑定求值瞬间（Prism 先装配 Content 后才 OnDialogOpened）显示空而非假。
    public string SymbolLibrary { get; set; } = "";
    public string SymbolNumber { get; set; } = "";
    public string SymbolDesc { get; set; } = "";
    public string FunctionCategory { get; set; } = "";
    public int ConnectionCount { get; set; }
    public string RepresentationType { get; set; } = "多线";

    /// <summary>
    /// 符号变量（EPLAN Variant A ~ H）。核心作用：**不改变图元方向**的前提下，
    /// 改变「设备标识符（DT）」与「关联参考（Cross-Ref）」的排版位置与镜像，
    /// 用于密集图区避让导线 / 邻件。下拉切换即时预览，确定后落画布。
    /// </summary>
    private string _variant = "变量 A";
    public string Variant
    {
        get => _variant;
        set => SetProperty(ref _variant, value);
    }

    /// <summary>8 种标准符号变量（EPLAN 原厂 Variant A ~ H）。</summary>
    public IReadOnlyList<string> VariantOptions { get; } = new[]
    {
        "变量 A", "变量 B", "变量 C", "变量 D",
        "变量 E", "变量 F", "变量 G", "变量 H"
    };

    // ============ Tab 4: 部件清单 ============
    public ObservableCollection<ComponentPartRow> Parts { get; } = new();

    // 属性明细列表
    public ObservableCollection<ProjectPropertyRow> ExtendedProperties { get; } = new();
}




/// <summary>
/// EPLAN 标准功能定义树节点模型 (对应图 1 树形节点)
/// </summary>
public class FunctionDefinitionNode : BindableBase
{
    public string Name { get; set; } = "";
    public string DisplayText { get; set; } = "";

    // 是否为末端可选的具体功能叶子节点 (点击可确定)
    public bool IsLeaf { get; set; } = false;

    // 工业标识字母 (ID 20038: 如 母线="W", 接触器="K", 断路器="Q", 电机="M")
    public string IdentifierLetter { get; set; } = "K";

    // 功能描述 (如 "母线定义(无连接点)", "主回路接触器线圈,2个连接点")
    public string Description { get; set; } = "";

    // 默认连接点数量
    public int ConnectionPointCount { get; set; } = 2;

    public bool IsMainFunction { get; set; } = true;

    public ObservableCollection<FunctionDefinitionNode> Children { get; set; } = new();

    private bool _isExpanded = true;
    public bool IsExpanded { get => _isExpanded; set => SetProperty(ref _isExpanded, value); }
}

/// <summary>
/// 全局功能定义工业字典库 (预置 100% 对应图 1 的分类)
/// </summary>
public static class FunctionDefinitionCatalog
{
    public static ObservableCollection<FunctionDefinitionNode> GetFullTree()
    {
        var rootList = new ObservableCollection<FunctionDefinitionNode>();

        // 1. 工艺工程
        rootList.Add(new FunctionDefinitionNode { Name = "Process", DisplayText = "工艺工程", IsLeaf = false });
        // 2. 常规
        rootList.Add(new FunctionDefinitionNode { Name = "General", DisplayText = "常规", IsLeaf = false });
        // 3. 流体
        rootList.Add(new FunctionDefinitionNode { Name = "Fluid", DisplayText = "流体", IsLeaf = false });

        // 4. ★★★ 电气工程 (核心展开) ★★★
        var elecNode = new FunctionDefinitionNode { Name = "Electrical", DisplayText = "电气工程", IsLeaf = false, IsExpanded = true };

        elecNode.Children.Add(new FunctionDefinitionNode { Name = "PLC", DisplayText = "PLC/总线", IdentifierLetter = "A", Description = "PLC 模块与总线卡件", IsLeaf = true });
        elecNode.Children.Add(new FunctionDefinitionNode { Name = "Sensors", DisplayText = "传感器,开关和按钮", IdentifierLetter = "S", Description = "开关、按钮及传感器", IsLeaf = true });
        elecNode.Children.Add(new FunctionDefinitionNode { Name = "Signals", DisplayText = "信号设备,发光和发声", IdentifierLetter = "H", Description = "指示灯、警报器", IsLeaf = true });
        elecNode.Children.Add(new FunctionDefinitionNode { Name = "Converters", DisplayText = "变频器,变压器和整流器", IdentifierLetter = "T", Description = "变频器与电源转换", IsLeaf = true });
        elecNode.Children.Add(new FunctionDefinitionNode { Name = "Safety", DisplayText = "安全设备", IdentifierLetter = "F", Description = "急停与安全继电器", IsLeaf = true });
        elecNode.Children.Add(new FunctionDefinitionNode { Name = "PowerSources", DisplayText = "电压源和发电机", IdentifierLetter = "G", Description = "发电机与供电电源", IsLeaf = true });


        // 1. ★★★ 电缆定义 (Cable Definition: 标识字母 W) ★★★
        var cableGroup = new FunctionDefinitionNode { Name = "CableGroup", DisplayText = "电缆 / 天线", IsLeaf = false, IsExpanded = true };
        cableGroup.Children.Add(new FunctionDefinitionNode
        {
            Name = "CableDef",
            DisplayText = "电缆定义",
            IsLeaf = true,
            IdentifierLetter = "W", // 工业标识字母 W
            Description = "多芯电缆定义(无连接点)",
            ConnectionPointCount = 0,
            IsMainFunction = true
        });
        elecNode.Children.Add(cableGroup);

        // 2. ★★★ 端子排定义 (Terminal Strip Definition: 标识字母 X) ★★★
        var terminalGroup = new FunctionDefinitionNode { Name = "TerminalGroup", DisplayText = "端子和插头", IsLeaf = false, IsExpanded = true };
        terminalGroup.Children.Add(new FunctionDefinitionNode
        {
            Name = "TerminalStripDef",
            DisplayText = "端子排定义",
            IsLeaf = true,
            IdentifierLetter = "X", // 工业标识字母 X
            Description = "端子排定义(包含排部件与报表配置)",
            ConnectionPointCount = 0,
            IsMainFunction = true
        });
        terminalGroup.Children.Add(new FunctionDefinitionNode
        {
            Name = "TerminalSingle",
            DisplayText = "端子, 2 个连接点",
            IsLeaf = true,
            IdentifierLetter = "X",
            Description = "常规接线端子",
            ConnectionPointCount = 2,
            IsMainFunction = false
        });
        elecNode.Children.Add(terminalGroup);


        // 特殊功能 / 母线定义
        var specialNode = new FunctionDefinitionNode { Name = "Special", DisplayText = "电气工程的特殊功能", IsLeaf = false, IsExpanded = true };
        var busbarGroup = new FunctionDefinitionNode { Name = "BusbarGroup", DisplayText = "母线定义", IsLeaf = false, IsExpanded = true };

        busbarGroup.Children.Add(new FunctionDefinitionNode
        {
            Name = "BusbarDef",
            DisplayText = "母线",
            IsLeaf = true,
            IdentifierLetter = "W", // 截图标记字母 W
            Description = "母线定义(无连接点)", // 截图描述
            ConnectionPointCount = 0,
            IsMainFunction = true
        });

        // 母线连接点定义 (母线分支)
        if (busbarGroup != null)
        {
            busbarGroup.Children.Add(new FunctionDefinitionNode
            {
                Name = "BusbarConnPoint",
                DisplayText = "母线连接点",
                IsLeaf = true,
                IdentifierLetter = "W",
                Description = "母线上的分支连接点, 1个连接点",
                ConnectionPointCount = 1,
                IsMainFunction = false
            });
        }
        specialNode.Children.Add(busbarGroup);
        specialNode.Children.Add(new FunctionDefinitionNode { Name = "DCP", DisplayText = "设备连接点", IdentifierLetter = "X", Description = "外部设备引出端", IsLeaf = true });
        specialNode.Children.Add(new FunctionDefinitionNode { Name = "BlackBox", DisplayText = "黑盒", IdentifierLetter = "U", Description = "自定义黑盒设备", IsLeaf = true });
        elecNode.Children.Add(specialNode);

        elecNode.Children.Add(new FunctionDefinitionNode { Name = "Cables", DisplayText = "电缆 / 天线", IdentifierLetter = "W", Description = "多芯电缆定义", IsLeaf = true });
        elecNode.Children.Add(new FunctionDefinitionNode { Name = "Terminals", DisplayText = "端子和插头", IdentifierLetter = "X", Description = "导轨端子与插座", IsLeaf = true });
        elecNode.Children.Add(new FunctionDefinitionNode { Name = "Coils", DisplayText = "线圈,触点和保护电路", IdentifierLetter = "K", Description = "接触器线圈、继电器触点", IsLeaf = true });
        elecNode.Children.Add(new FunctionDefinitionNode { Name = "Loads", DisplayText = "耗电设备(电机,加热器,灯)", IdentifierLetter = "M", Description = "电动机与加热元件", IsLeaf = true });
        elecNode.Children.Add(new FunctionDefinitionNode { Name = "Splitters", DisplayText = "连接分线器/线路连接器", IdentifierLetter = "X", Description = "T型与十字分线器", IsLeaf = true });
        elecNode.Children.Add(new FunctionDefinitionNode { Name = "Valves", DisplayText = "阀,闸和耦合器", IdentifierLetter = "Y", Description = "电磁阀与流体阀", IsLeaf = true });

        rootList.Add(elecNode);
        return rootList;
    }
}


/// <summary>
/// 单条筛选规则行 (对应表格中的 激活/取反/规则/运算符/数值/语言)
/// </summary>
public class FilterCriterionRow : BindableBase
{
    private bool _isActive = true;
    public bool IsActive { get => _isActive; set => SetProperty(ref _isActive, value); } // 激活

    private bool _isNegated = false;
    public bool IsNegated { get => _isNegated; set => SetProperty(ref _isNegated, value); } // 取反

    private string _rule = "使用次数";
    public string Rule { get => _rule; set => SetProperty(ref _rule, value); } // 规则字段

    private string _operator = "=";
    public string Operator { get => _operator; set => SetProperty(ref _operator, value); } // 运算符 (=, !=, >, <, 包含)

    private string _value = "0";
    public string Value { get => _value; set => SetProperty(ref _value, value); } // 比较数值

    private string _language = "";
    public string Language { get => _language; set => SetProperty(ref _language, value); } // 语言
}

/// <summary>
/// 筛选器方案配置实体 (支持新建、保存、删除方案)
/// </summary>
public class FilterSchemeModel : BindableBase
{
    private string _name = "按照应用进行筛选";
    public string Name { get => _name; set => SetProperty(ref _name, value); }

    private string _description = "按照应用进行筛选";
    public string Description { get => _description; set => SetProperty(ref _description, value); }

    // 规则行集合
    public ObservableCollection<FilterCriterionRow> Criteria { get; } = new();
}

/// <summary>
/// 全局筛选器方案管理中心
/// </summary>
public class FilterSchemeManager : BindableBase
{
    public ObservableCollection<FilterSchemeModel> Schemes { get; } = new();

    public FilterSchemeManager()
    {
        // 预制默认方案 (完全对应截图)
        var defaultScheme = new FilterSchemeModel
        {
            Name = "按照应用进行筛选",
            Description = "按照应用进行筛选"
        };
        defaultScheme.Criteria.Add(new FilterCriterionRow
        {
            IsActive = true,
            IsNegated = false,
            Rule = "使用次数",
            Operator = "=",
            Value = "0"
        });
        Schemes.Add(defaultScheme);

        // 预制“仅显示使用过的项”方案
        var usedScheme = new FilterSchemeModel
        {
            Name = "仅显示已使用的标识符",
            Description = "过滤掉项目中从未被任何图纸或设备引用的空条目"
        };
        usedScheme.Criteria.Add(new FilterCriterionRow
        {
            IsActive = true,
            IsNegated = false,
            Rule = "使用次数",
            Operator = ">",
            Value = "0"
        });
        Schemes.Add(usedScheme);
    }
}



/// <summary>
/// EPLAN 设备导航器专用树节点 (支持 项目 -> 高层代号 -> 位置代号 -> 真实设备)
/// 对应 IEC 81346 的结构聚合层级：`= 高层代号` / `+ 位置代号` / `- 位号`。
/// </summary>
public class DeviceTreeNode : BindableBase
{
    public string Name { get; set; } = "";
    public string DisplayText { get; set; } = "";

    /// <summary>次级说明（设备功能文本 / 类型徽标，如「电磁阀」「断路器」「端子排」）。</summary>
    public string SubText { get; set; } = "";

    // 节点类型: "Project", "HigherLevel", "Location", "Device"
    public string NodeType { get; set; } = "Device";

    // 工业设备小图标 (如 ≡, +, 或 截图同款带方块的设备符号 [-])
    public string IconGlyph { get; set; } = "[-] ";
    public string IconColor { get; set; } = "#38BDF8";

    // 关联的真实图纸信息 (用于双击瞬间在画布上高亮该元件)
    public string TargetPageId { get; set; } = "";
    public string TargetCellId { get; set; } = "";

    /// <summary>
    /// 该节点所处的高层代号（IEC 81346 的 `= 代号`）。
    /// ★ 右键「新建...」时作为新建设备的缺省结构 —— 在 `≡ GP` 节点下右键新建，
    ///   新设备就自动继承 `=GP`，不必再去功能定义/属性对话框里手敲一遍。
    /// </summary>
    public string HLevel { get; set; } = "";

    /// <summary>该节点所处的位置代号（IEC 81346 的 `+ 代号`），语义同上。</summary>
    public string Location { get; set; } = "";

    /// <summary>该节点能否执行「删除设备」（只有真实设备节点可以；结构节点不提供，避免误删整片）。</summary>
    public bool CanDelete => NodeType == "Device";

    /// <summary>
    /// 该节点能否双击定位到画布：真实设备与它的复合子项（端子 / 母线连接点 / 电缆芯线）都能，
    /// ★ 前提是确实挂在某张图纸的某个图元上（TargetPageId + TargetCellId 齐全）。
    /// </summary>
    public bool CanLocate => !string.IsNullOrWhiteSpace(TargetPageId) && !string.IsNullOrWhiteSpace(TargetCellId);

    /// <summary>该节点已落到真实图纸上（用于双击定位的前置判定，含复合子项）。</summary>
    public bool IsLocatable => IsPlaced && CanLocate;

    /// <summary>
    /// 是否已真正放置到图纸上。
    /// false = 仅在「工程设备库」里定义了功能定义（右键 → 新建...），还没落到画布，
    /// 此时 TargetPageId/TargetCellId 为空，双击只提示不跳转。
    /// </summary>
    public bool IsPlaced { get; set; } = true;

    public ObservableCollection<DeviceTreeNode> Children { get; set; } = new();

    private bool _isExpanded = true;
    public bool IsExpanded { get => _isExpanded; set => SetProperty(ref _isExpanded, value); }

    /// <summary>该子树下的真实设备数量（结构节点显示计数用）。</summary>
    public int DeviceCount => NodeType == "Device" ? 1 : Children.Sum(c => c.DeviceCount);


    // ★★★ EPLAN 原厂级视觉徽章属性 ★★★
    public string DeviceCategory { get; set; } = "General"; // "TerminalStrip", "Busbar", "Cable", "General"

    // 购物车采购标记 (图中的 🛒，表示该条目已分配部件号/订货号)
    // ★ 默认 false：只有明确分配了部件的条目才显示，否则整棵树挂满购物车（观感噪声）。
    public bool HasPartAssigned { get; set; }

    // 前置特殊图标 (如 端子排定义三色条 ■|||、立方体 ⚃、电缆定义 ||| 等)
    // ★ 默认空串：项目根 / 高层 / 位置 / 普通设备都不显示状态图标，
    //   只有复合设备的「定义项 / 端子 / 连接点 / 芯线」这类需要区分的条目才带。
    public string StatusIconGlyph { get; set; } = "";
    public string StatusIconColor { get; set; } = "#38BDF8";

    // 完整的工程参考路径 (如 "=PTT+ACB&EFS1/5.7") —— 显示在条目右侧的跨页引用列
    public string CrossRefPath { get; set; } = "";

    /// <summary>是否显示跨页引用列（XAML 用它控制该列的显隐，避免空串占位）。</summary>
    public bool HasCrossRef => !string.IsNullOrWhiteSpace(CrossRefPath);

    /// <summary>是否显示前置状态图标（同上，空串不占位）。</summary>
    public bool HasStatusIcon => !string.IsNullOrWhiteSpace(StatusIconGlyph);

    /// <summary>是否显示购物车徽标。</summary>
    public bool ShowCart => HasPartAssigned;

    // ★★★ 核心修复：补齐 Parent 属性引用，彻底消除编译错误！★★★
    public DeviceTreeNode? Parent { get; set; }

    // 辅助方法：便捷添加子节点并自动绑定父级引用
    public void AddChild(DeviceTreeNode child)
    {
        child.Parent = this;
        Children.Add(child);
    }

}


