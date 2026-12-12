using System.Collections.ObjectModel;
using System.Linq;
using System.Windows;
using Core.Models;

namespace ElectricalModule.ViewModels;

/// <summary>
/// 「报表」主对话框 VM（报表 / 模板双 Tab + 两套树 + 右侧属性网格 + 右键菜单）。
/// 标杆形态：View 零逻辑；★ 非模态 Prism Show（禁 ShowDialog：嵌套消息循环阻断
/// WebView2 通信会触发看门狗杀进程，0x80000003，用户实锤）。
/// </summary>
public class GenerateReportDialogViewModel : BindableBase, IDialogAware
{
    private readonly IDialogService _dialogService;

    public GenerateReportDialogViewModel(IDialogService dialogService)
    {
        _dialogService = dialogService;

        // 报表 Tab 工具栏
        RefreshCommand = new DelegateCommand(OnRefresh);
        AddReportBlockCommand = new DelegateCommand(OnAddReportBlock);
        DeleteReportBlockCommand = new DelegateCommand(OnDeleteReportBlock);

        // 模板 Tab 工具栏
        ExecuteTemplatesCommand = new DelegateCommand(OnExecuteTemplates);
        AddTemplateRuleCommand = new DelegateCommand(OnAddTemplateRule);
        DeleteTemplateRuleCommand = new DelegateCommand(OnDeleteTemplateRule);
        ImportTemplatesCommand = new DelegateCommand(() =>
            MessageBox.Show("从外部导入报表模板定义 (*.xml / *.etc)...", "导入模板", MessageBoxButton.OK, MessageBoxImage.Information));
        ExportTemplatesCommand = new DelegateCommand(() =>
            MessageBox.Show("已将当前项目的报表模板规范导出保存。", "导出模板", MessageBoxButton.OK, MessageBoxImage.Information));

        // 属性网格 "..." 选择器（行内按钮，参数为当前行）
        PropertyPickerCommand = new DelegateCommand<ReportPropertyRowItem>(OnPropertyPicker);

        // 报表树右键菜单
        MenuAddCommand = new DelegateCommand(OnAddReportBlock);
        MenuUpdateCommand = new DelegateCommand(OnMenuUpdate);
        MenuDeleteCommand = new DelegateCommand(OnDeleteReportBlock);
        MenuOpenPageCommand = new DelegateCommand(OnMenuOpenPage);

        // 模板树右键菜单
        MenuTemplateAddCommand = new DelegateCommand(OnAddTemplateRule);
        MenuTemplateDeleteCommand = new DelegateCommand(OnDeleteTemplateRule);
        MenuTemplateGenerateCommand = new DelegateCommand(OnMenuTemplateGenerate);

        // 底部
        CloseCommand = new DelegateCommand(() => RequestClose.Invoke(new DialogResult(ButtonResult.Cancel)));
    }

    // ── 数据源 ──────────────────────────────────────────────────────────────

    /// <summary>【报表】Tab 的树数据源。</summary>
    public ObservableCollection<ReportTreeNode> TreeRootNodes { get; } = new();

    /// <summary>【报表】Tab 右侧属性网格数据源。</summary>
    public ObservableCollection<ReportPropertyRowItem> CurrentProperties { get; } = new();

    /// <summary>【模板】Tab 的树数据源。</summary>
    public ObservableCollection<ReportTreeNode> TemplateTreeRootNodes { get; } = new();

    /// <summary>【模板】Tab 右侧属性网格数据源。</summary>
    public ObservableCollection<ReportPropertyRowItem> CurrentTemplateProperties { get; } = new();

    private string _projectName = "hzsh_fxxw";

    // ★ 关键：显式记录当前右侧正在编辑的节点指针，绝不依赖脆弱的焦点判定 ★
    private ReportTreeNode? _activeEditingTemplateNode;

    // ── 树选中（TreeViewSelection 附加属性桥接 TreeView.SelectedItem 只读 DP）──

    private ReportTreeNode? _selectedReportNode;
    public ReportTreeNode? SelectedReportNode
    {
        get => _selectedReportNode;
        set
        {
            if (!SetProperty(ref _selectedReportNode, value)) return;
            // 反选（null）时不清空——与原 TvReports_SelectedItemChanged 一致
            if (value == null) return;
            _activeEditingTemplateNode = value;
            if (value.Properties != null) DisplayProperties(value.Properties);
            else DisplayEmptySkeletonStandardProperties();
        }
    }

    private ReportTreeNode? _selectedTemplateNode;
    public ReportTreeNode? SelectedTemplateNode
    {
        get => _selectedTemplateNode;
        set
        {
            if (!SetProperty(ref _selectedTemplateNode, value)) return;
            if (value == null) return;
            _activeEditingTemplateNode = value;
            if (value.Properties != null) DisplayTemplateProperties(value.Properties);
            else DisplayEmptySkeletonProperties();
        }
    }

    // ── 命令 ────────────────────────────────────────────────────────────────

    public DelegateCommand RefreshCommand { get; }
    public DelegateCommand AddReportBlockCommand { get; }
    public DelegateCommand DeleteReportBlockCommand { get; }
    public DelegateCommand ExecuteTemplatesCommand { get; }
    public DelegateCommand AddTemplateRuleCommand { get; }
    public DelegateCommand DeleteTemplateRuleCommand { get; }
    public DelegateCommand ImportTemplatesCommand { get; }
    public DelegateCommand ExportTemplatesCommand { get; }
    public DelegateCommand<ReportPropertyRowItem> PropertyPickerCommand { get; }
    public DelegateCommand MenuAddCommand { get; }
    public DelegateCommand MenuUpdateCommand { get; }
    public DelegateCommand MenuDeleteCommand { get; }
    public DelegateCommand MenuOpenPageCommand { get; }
    public DelegateCommand MenuTemplateAddCommand { get; }
    public DelegateCommand MenuTemplateDeleteCommand { get; }
    public DelegateCommand MenuTemplateGenerateCommand { get; }
    public DelegateCommand CloseCommand { get; }

    // ── 初始化 ──────────────────────────────────────────────────────────────

    public void OnDialogOpened(IDialogParameters parameters)
    {
        if (parameters != null && parameters.ContainsKey("ProjectName"))
            _projectName = parameters.GetValue<string>("ProjectName") ?? _projectName;
        if (string.IsNullOrWhiteSpace(_projectName)) _projectName = "hzsh_fxxw";

        // ★ 核心：如果缓存中已有该项目的数据，直接读取历史修改，不再重新覆盖！★
        if (ReportProjectDataManager.HasProjectData(_projectName))
        {
            var data = ReportProjectDataManager.GetProjectData(_projectName);
            foreach (var n in data.Reports) TreeRootNodes.Add(n);
            foreach (var n in data.Templates) TemplateTreeRootNodes.Add(n);
        }
        else
        {
            // 首次打开该项目，初始化骨架
            InitDefaultTreeStructure();
            InitDefaultTemplateTreeStructure();
            // 存入持久缓存
            ReportProjectDataManager.SaveProjectData(_projectName, TreeRootNodes, TemplateTreeRootNodes);
        }

        // 「更新报表」入口：Ribbon 先刷新前端占位符/关联参考，再带 RefreshOnOpen 打开本窗
        if (parameters != null && parameters.ContainsKey("RefreshOnOpen") && parameters.GetValue<bool>("RefreshOnOpen"))
            UpdateReports();
    }

    public void OnDialogClosed() { }

    public bool CanCloseDialog()
    {
        // 任何关闭路径（关闭按钮 / 标题栏 X / Esc）都确保保存回缓存
        ReportProjectDataManager.SaveProjectData(_projectName, TreeRootNodes, TemplateTreeRootNodes);
        return true;
    }

    // ── 树骨架构建 ──────────────────────────────────────────────────────────

    /// <summary>
    /// 初始化【模板】树 (修复 1, 2, 3 名称错乱问题)
    /// </summary>
    private void InitDefaultTemplateTreeStructure()
    {
        TemplateTreeRootNodes.Clear();

        var rootProject = new ReportTreeNode { Name = _projectName, Icon = "📁", IsExpanded = true };

        var plcNode = new ReportTreeNode { Name = "PLC 图表", Icon = "🗂" };
        rootProject.Children.Add(plcNode);

        // 标题页/封面 (★ 修复：显式将 "1", "2", "3" 传给属性字典，杜绝全部显示 1 ★)
        var titleCoverNode = new ReportTreeNode { Name = "标题页/封面", Icon = "🗂", IsExpanded = true };
        titleCoverNode.Children.Add(new ReportTreeNode { Name = "1", Icon = "📄", Properties = CreateTemplatePropertyBlock("F01_001", "1") });
        titleCoverNode.Children.Add(new ReportTreeNode { Name = "2", Icon = "📄", Properties = CreateTemplatePropertyBlock("F01_002", "2") });
        titleCoverNode.Children.Add(new ReportTreeNode { Name = "3", Icon = "📄", Properties = CreateTemplatePropertyBlock("F01_003", "3") });
        rootProject.Children.Add(titleCoverNode);

        // 部件汇总表
        var partsSummaryNode = new ReportTreeNode { Name = "部件汇总表", Icon = "🗂", IsExpanded = true };
        partsSummaryNode.Children.Add(new ReportTreeNode { Name = "1", Icon = "📄", Properties = CreateTemplatePropertyBlock("F36_001", "1") });
        rootProject.Children.Add(partsSummaryNode);

        string[] otherCats = { "部件列表", "电缆图表", "电缆总览", "端子排总览", "端子图表", "结构标识符总览", "目录", "拓扑: 已布线的电缆/连接" };
        foreach (var cat in otherCats)
        {
            rootProject.Children.Add(new ReportTreeNode { Name = cat, Icon = "🗂" });
        }

        TemplateTreeRootNodes.Add(rootProject);
    }

    /// <summary>
    /// 构建模板属性包
    /// </summary>
    private ObservableCollection<ReportPropertyRowItem> CreateTemplatePropertyBlock(string formTemplate, string nodeName)
    {
        var list = new ObservableCollection<ReportPropertyRowItem>();

        void AddRow(ReportPropertyRowItem item)
        {
            item.ValueChangedCallback = OnPropertyValueChanged;
            item.BoolValueChangedCallback = OnPropertyBoolValueChanged;
            list.Add(item);
        }

        // 1. 名称：正确关联传入的 nodeName
        AddRow(new() { PropertyName = "名称", Value = nodeName, EditorType = "Text" });

        // 2. 报表块的起始页
        AddRow(new() { PropertyName = "报表块的起始页", Value = "= +&Cover/" + nodeName, EditorType = "Picker" });

        AddRow(new() { PropertyName = "增补说明:页码", Value = "1" });
        AddRow(new() { PropertyName = "源项目", Value = "" });
        AddRow(new() { PropertyName = "筛选器设置", Value = "" });
        AddRow(new() { PropertyName = "排序设置", Value = "" });
        AddRow(new() { PropertyName = "属性变化时使用新页", Value = "" });
        AddRow(new() { PropertyName = "功能:筛选器设置", Value = "" });
        AddRow(new() { PropertyName = "功能:排序设置", Value = "" });
        AddRow(new() { PropertyName = "功能:属性变化时使用新页", Value = "" });

        // 行业
        AddRow(new()
        {
            PropertyName = "行业",
            Value = "常规",
            EditorType = "ComboBox",
            SelectionList = new() { "常规", "电气工程", "机械", "工艺工程", "流体常规", "液压", "气动", "冷却", "润滑", "冷却润滑剂", "天然气工程" }
        });

        AddRow(new() { PropertyName = "手动页描述", Value = "封面", IsEnabled = true });
        AddRow(new() { PropertyName = "自动页描述", EditorType = "CheckBox", BoolValue = false });

        // 页分类
        AddRow(new() { PropertyName = "页分类", Value = "来自设置", EditorType = "Picker" });

        // 表格
        AddRow(new()
        {
            PropertyName = "表格",
            Value = string.IsNullOrWhiteSpace(formTemplate) ? "F26_001_FD" : formTemplate,
            EditorType = "ComboBox",
            SelectionList = new() { "F01_001", "F01_002", "F26_001_FD", "F36_001" }
        });

        string[] others = { "部分输出", "分解组件", "分解模块", "无部件编号的设备", "端子排部件", "端子部件", "电缆部件", "电缆连接部件", "电缆项目部件", "连接部件", "插头部件", "插针部件", "母线部件", "母线连接点部件", "电缆束部件组部件", "电缆束部件-部件", "预规划部件", "项目筛选器", "操作" };
        foreach (var o in others) AddRow(new() { PropertyName = o, Value = "" });

        AddRow(new() { PropertyName = "当前模板", EditorType = "CheckBox", BoolValue = false });

        return list;
    }

    /// <summary>
    /// 初始化截图中的树形体系
    /// </summary>
    private void InitDefaultTreeStructure()
    {
        TreeRootNodes.Clear();

        // 1. 工程根节点
        var rootProject = new ReportTreeNode { Name = _projectName, Icon = "📁", IsExpanded = true };

        // 2. "页" 大分类
        var pageSection = new ReportTreeNode { Name = "页", Icon = "📄", IsExpanded = true };

        // 预设一批标准报表分类（如截图所示）
        string[] categories = {
            "PLC 图表", "标题页/封面", "部件汇总表", "部件列表",
            "电缆图表", "电缆总览", "端子排总览", "端子图表",
            "结构标识符总览", "目录"
        };

        foreach (var cat in categories)
        {
            pageSection.Children.Add(new ReportTreeNode { Name = cat, Icon = "🗂", IsExpanded = false });
        }

        // 3. 构建截图中的 "拓扑: 已布线的电缆/连接" 及其子项
        var topoNode = new ReportTreeNode { Name = "拓扑: 已布线的电缆/连接", Icon = "🗂", IsExpanded = true };

        var mockReportItem = new ReportTreeNode
        {
            Name = "+ACB-W10 ...",
            Icon = "📑",
            Properties = CreateStandardPropertyBlock("&Topology/3", "+ACB-W10 ...", "F36_001")
        };
        topoNode.Children.Add(mockReportItem);
        pageSection.Children.Add(topoNode);

        // 4. "嵌入式报表"
        var embedSection = new ReportTreeNode { Name = "嵌入式报表", Icon = "📊", IsExpanded = false };

        rootProject.Children.Add(pageSection);
        rootProject.Children.Add(embedSection);
        TreeRootNodes.Add(rootProject);

        // 默认选中 +ACB-W10 ...（经 SelectedReportNode 桥接真正选中并显示属性）
        SelectedReportNode = mockReportItem;
    }

    /// <summary>
    /// 完整产生图 1 右侧属性列表的所有行
    /// </summary>
    private ObservableCollection<ReportPropertyRowItem> CreateStandardPropertyBlock(string startPage, string deviceName, string form)
    {
        var list = new ObservableCollection<ReportPropertyRowItem>
        {
            new() { PropertyName = "报表块的起始页", Value = startPage },
            new() { PropertyName = "增补说明:页码", Value = "1" },
            new() { PropertyName = "源项目", Value = "" },
            new() { PropertyName = "筛选器设置", Value = "" },
            new() { PropertyName = "排序设置", Value = "" },
            new() { PropertyName = "属性变化时使用新页", Value = "" },
            new() { PropertyName = "功能:筛选器设置", Value = "" },
            new() { PropertyName = "功能:排序设置", Value = "" },
            new() { PropertyName = "功能:属性变化时使用新页", Value = "" },
            new() { PropertyName = "创建者", Value = "ADMINISTRATOR" },
            new() { PropertyName = "创建日期", Value = DateTime.Now.ToString("yyyy/M/d HH:mm:ss") },
            new() { PropertyName = "行业", Value = "常规" },
            new() { PropertyName = "手动页描述", Value = "" },
            new() { PropertyName = "自动页描述", IsCheckBox = true, BoolValue = true },
            new() { PropertyName = "设备", Value = deviceName },
            new() { PropertyName = "页分类", Value = "总计" },
            new() { PropertyName = "表格", Value = string.IsNullOrWhiteSpace(form) ? "F36_001" : form },
            new() { PropertyName = "用该表格更新", IsCheckBox = true, BoolValue = true },
            new() { PropertyName = "增补说明", Value = "" },
            new() { PropertyName = "分解组件", Value = "" },
            new() { PropertyName = "分解模块", Value = "" },
            new() { PropertyName = "无部件编号的设备", Value = "" },
            new() { PropertyName = "端子排部件", Value = "" },
            new() { PropertyName = "端子部件", Value = "" },
            new() { PropertyName = "电缆部件", Value = "" },
            new() { PropertyName = "电缆连接部件", Value = "" },
            new() { PropertyName = "电缆项目部件", Value = "" },
            new() { PropertyName = "连接部件", Value = "" },
            new() { PropertyName = "插头部件", Value = "" },
            new() { PropertyName = "插针部件", Value = "" },
            new() { PropertyName = "母线部件", Value = "" },
            new() { PropertyName = "母线连接点部件", Value = "" },
            new() { PropertyName = "电缆束部件组部件", Value = "" },
            new() { PropertyName = "电缆束部件-部件", Value = "" },
            new() { PropertyName = "预规划部件", Value = "" },
            new() { PropertyName = "模板", Value = "1" },
            new() { PropertyName = "操作", Value = "" }
        };
        return list;
    }

    // ── 属性网格显示 ────────────────────────────────────────────────────────

    private void DisplayProperties(ObservableCollection<ReportPropertyRowItem>? props)
    {
        CurrentProperties.Clear();
        if (props == null) return;
        foreach (var p in props)
        {
            CurrentProperties.Add(p);
        }
    }

    // 显示骨架
    private void DisplayEmptySkeletonStandardProperties()
    {
        CurrentProperties.Clear();
        var emptySkeleton = CreateStandardPropertyBlock("", "", "");
        foreach (var item in emptySkeleton)
        {
            item.Value = "";
            item.BoolValue = false;
            CurrentProperties.Add(item);
        }
    }

    // 显示骨架
    private void DisplayEmptySkeletonProperties()
    {
        CurrentTemplateProperties.Clear();
        var emptySkeleton = CreateTemplatePropertyBlock(formTemplate: "", nodeName: "");
        foreach (var item in emptySkeleton)
        {
            item.Value = "";
            item.BoolValue = false;
            CurrentTemplateProperties.Add(item);
        }
    }

    // 显示真值
    private void DisplayTemplateProperties(ObservableCollection<ReportPropertyRowItem>? props)
    {
        CurrentTemplateProperties.Clear();
        if (props == null) return;
        foreach (var p in props) CurrentTemplateProperties.Add(p);
    }

    // ── 属性编辑联动（原 ValueChangedCallback / BoolValueChangedCallback）────

    /// <summary>
    /// ★ 核心修复：名称修改实时且精准地同步到当前节点 ★
    /// </summary>
    private void OnPropertyValueChanged(string propName, string newValue)
    {
        if (propName == "名称")
        {
            // 直接修改锁定的活跃节点，100% 稳固同步
            if (_activeEditingTemplateNode != null && _activeEditingTemplateNode.Properties != null)
            {
                _activeEditingTemplateNode.Name = newValue;
            }
        }
    }

    /// <summary>
    /// 规则 5：手动页描述联动：没勾选自动页描述时可以修改，否则禁用并自动计算
    /// </summary>
    private void OnPropertyBoolValueChanged(string propName, bool isChecked)
    {
        if (propName == "自动页描述")
        {
            var manualDescItem = CurrentTemplateProperties.FirstOrDefault(p => p.PropertyName == "手动页描述");
            if (manualDescItem != null)
            {
                manualDescItem.IsEnabled = !isChecked; // 勾选时禁用手动修改
                if (isChecked)
                {
                    var parentCat = FindParentCategory(_activeEditingTemplateNode);
                    manualDescItem.Value = parentCat?.Name ?? "报表页"; // 自动根据类型生成描述
                }
            }
        }
    }

    // ── 属性行 "..." 选择器 ─────────────────────────────────────────────────

    /// <summary>
    /// 处理表格行中所有 "..." 按钮的点击分流。
    /// ★ 嵌套弹窗一律走 Prism 非模态 Show（DialogBridges / _dialogService）——
    ///   模态 ShowDialog 循环会阻断 WebView2 通信触发看门狗杀进程（0x80000003）。
    /// </summary>
    private async void OnPropertyPicker(ReportPropertyRowItem row)
    {
        if (row == null) return;
        string reportType = FindParentCategory(SelectedTemplateNode)?.Name ?? "报表";

        // 1. 报表块的起始页 ➔ 打开图1
        if (row.PropertyName == "报表块的起始页")
        {
            // 调起弹窗（此时会自动初始化树导航，并注入已有数据）
            var startPage = await Infrastructure.DialogBridges.PickReportBlockStartPageAsync(row.Value, reportType);
            if (startPage != null)
            {
                row.Value = startPage;
            }
        }
        // 2. 页分类 ➔ 打开图3、图4
        else if (row.PropertyName == "页分类")
        {
            var picked = await PickClassificationAsync(row.Value, reportType);
            if (picked != null)
            {
                row.Value = picked;
            }
        }
    }

    /// <summary>弹「页分类」选择器（Prism 非模态 Show + TCS，禁模态 ShowDialog）。</summary>
    private Task<string?> PickClassificationAsync(string current, string reportType)
    {
        var tcs = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var p = new DialogParameters
        {
            { "CurrentClassification", current ?? "" },
            { "ReportType", reportType ?? "" }
        };
        _dialogService.Show("PageClassificationDialog", p, r =>
        {
            tcs.TrySetResult(r.Result == ButtonResult.OK && r.Parameters.ContainsKey("SelectedClassification")
                ? r.Parameters.GetValue<string>("SelectedClassification")
                : null);
        });
        return tcs.Task;
    }

    // ── 报表 Tab 命令 ───────────────────────────────────────────────────────

    /// <summary>
    /// ★ 点击 ▷ (执行/生成) 按钮：遍历模板规则，批量生成图纸并同步到【报表】Tab ★
    /// </summary>
    private void OnExecuteTemplates()
    {
        int generatedCount = 0;
        var root = TemplateTreeRootNodes.FirstOrDefault();
        if (root != null)
        {
            foreach (var cat in root.Children)
            {
                foreach (var rule in cat.Children)
                {
                    // 获取模板表格
                    var form = rule.Properties?.FirstOrDefault(p => p.PropertyName == "表格")?.Value ?? "F36_001";
                    AddNewReportBlockToTree(cat.Name, form);
                    generatedCount++;
                }
            }
        }

        MessageBox.Show($"批量生成完成！共依据模板生成了 {generatedCount} 个报表块图纸，已同步至【报表】选项卡。",
                        "报表生成成功", MessageBoxButton.OK, MessageBoxImage.Information);
    }

    /// <summary>
    /// ★ 点击 ＋ 号：弹出“确定报表” ➔ “设置 - [类型]” ➔ 动态挂载新报表块 ★
    /// （两步嵌套弹窗全部走 Prism 非模态 Show + TCS）
    /// </summary>
    private async void OnAddReportBlock()
    {
        // 1. 弹出图 2 窗口
        var pickedType = await PickReportTypeAsync();
        if (pickedType == null) return;

        // 2. 弹出图 3 窗口
        var pickedForm = await PickReportFormAsync(pickedType);
        if (pickedForm == null) return;

        // 3. 挂载到左侧树并选中刷新
        AddNewReportBlockToTree(pickedType, pickedForm);
    }

    private Task<string?> PickReportTypeAsync()
    {
        var tcs = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        _dialogService.Show("SelectReportTypeDialog", new DialogParameters(), r =>
        {
            tcs.TrySetResult(r.Result == ButtonResult.OK && r.Parameters.ContainsKey("SelectedReportType")
                ? r.Parameters.GetValue<string>("SelectedReportType")
                : null);
        });
        return tcs.Task;
    }

    private Task<string?> PickReportFormAsync(string reportType)
    {
        var tcs = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var p = new DialogParameters { { "ReportType", reportType } };
        _dialogService.Show("ReportSettingsDialog", p, r =>
        {
            tcs.TrySetResult(r.Result == ButtonResult.OK && r.Parameters.ContainsKey("SelectedForm")
                ? r.Parameters.GetValue<string>("SelectedForm")
                : null);
        });
        return tcs.Task;
    }

    /// <summary>
    /// 将新建的报表块节点追加进树中
    /// </summary>
    private void AddNewReportBlockToTree(string reportType, string formTemplate)
    {
        var root = TreeRootNodes.FirstOrDefault();
        var pageSection = root?.Children.FirstOrDefault(c => c.Name == "页");
        if (pageSection == null) return;

        // 查找或创建该类型的类别节点
        var categoryNode = pageSection.Children.FirstOrDefault(c => c.Name == reportType);
        if (categoryNode == null)
        {
            categoryNode = new ReportTreeNode { Name = reportType, Icon = "🗂", IsExpanded = true };
            pageSection.Children.Add(categoryNode);
        }
        else
        {
            categoryNode.IsExpanded = true;
        }

        // 计算新名称与起始页
        int index = categoryNode.Children.Count + 1;
        string blockName = $"+DOC-R{index:D2} ...";
        string startPage = $"&Report/{index + 1}";

        // 构建属性字典
        var propBlock = CreateStandardPropertyBlock(startPage, blockName, formTemplate);

        var newItem = new ReportTreeNode
        {
            Name = blockName,
            Icon = "📑",
            Properties = propBlock
        };

        categoryNode.Children.Add(newItem);
        // 经 SelectedReportNode 桥接真正选中并显示属性（同时锁定编辑指针，
        // 修复旧版只打模型 IsSelected 标记、编辑指针仍停在旧节点的隐患）
        SelectedReportNode = newItem;
    }

    /// <summary>
    /// 删除选中的报表块
    /// </summary>
    private void OnDeleteReportBlock()
    {
        var selectedNode = SelectedReportNode;
        if (selectedNode == null || selectedNode.Properties == null)
        {
            MessageBox.Show("请选择具体要删除的报表块！", "提示", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        if (MessageBox.Show($"确定要删除报表块 [{selectedNode.Name}] 吗？", "确认删除", MessageBoxButton.YesNo, MessageBoxImage.Question) == MessageBoxResult.Yes)
        {
            RemoveNodeRecursive(TreeRootNodes, selectedNode);
            CurrentProperties.Clear();
        }
    }

    private void OnRefresh()
    {
        UpdateReports();
        MessageBox.Show("报表数据已同步至最新工程状态。", "提示", MessageBoxButton.OK, MessageBoxImage.Information);
    }

    // 右键菜单：更新 (U)
    private void OnMenuUpdate()
    {
        var selectedNode = SelectedReportNode;
        if (selectedNode != null && selectedNode.Properties != null)
        {
            MessageBox.Show($"正在重新生成报表块: {selectedNode.Name} ...", "更新报表", MessageBoxButton.OK, MessageBoxImage.Information);
        }
    }

    // 右键菜单：打开页 (O)
    private void OnMenuOpenPage()
    {
        var selectedNode = SelectedReportNode;
        if (selectedNode?.Properties != null)
        {
            var startPage = selectedNode.Properties.FirstOrDefault(p => p.PropertyName == "报表块的起始页")?.Value;
            MessageBox.Show($"跳转到图纸页: {startPage}", "打开页", MessageBoxButton.OK, MessageBoxImage.Information);
        }
    }

    // ── 模板 Tab 命令 ───────────────────────────────────────────────────────

    // 新建模版规则 (在选中的分类下追加变体 2, 3...)
    private void OnAddTemplateRule()
    {
        var selectedNode = SelectedTemplateNode;
        if (selectedNode == null) return;

        // 如果选中的是具体规则，则取其父类；若选中的是分类，则直接追加
        var targetCat = selectedNode.Children.Count > 0 ? selectedNode : FindParentCategory(selectedNode);
        if (targetCat == null) return;

        int nextIdx = targetCat.Children.Count + 1;
        var newRule = new ReportTreeNode
        {
            Name = nextIdx.ToString(),
            Icon = "📄",
            Properties = CreateTemplatePropertyBlock("", "")
        };
        targetCat.Children.Add(newRule);
        // 经 SelectedTemplateNode 桥接真正选中并显示属性（同步锁定编辑指针）
        SelectedTemplateNode = newRule;
    }

    private void OnDeleteTemplateRule()
    {
        var selectedNode = SelectedTemplateNode;
        if (selectedNode != null && selectedNode.Properties != null)
        {
            RemoveNodeRecursive(TemplateTreeRootNodes, selectedNode);
            CurrentTemplateProperties.Clear();
        }
    }

    // 右键菜单：生成报表 (G) ➔ 针对当前选中的单一模板规则生成报表
    private void OnMenuTemplateGenerate()
    {
        var selectedNode = SelectedTemplateNode;
        if (selectedNode == null) return;

        // 判断选中的是具体的规则项（如 "1"）还是大分类（如 "部件汇总表"）
        if (selectedNode.Properties != null)
        {
            var parentCat = FindParentCategory(selectedNode);
            string catName = parentCat?.Name ?? "报表";
            string form = selectedNode.Properties.FirstOrDefault(p => p.PropertyName == "表格")?.Value ?? "F36_001";

            // 执行生成并挂载到第一个 Tab
            AddNewReportBlockToTree(catName, form);
            MessageBox.Show($"已依据模板 [{catName} - {selectedNode.Name}] 生成图纸，可切换至【报表】选项卡查看！",
                            "生成报表", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        else
        {
            // 如果选中的是大类节点，批量执行该分类下的所有规则
            int count = 0;
            foreach (var rule in selectedNode.Children)
            {
                string form = rule.Properties?.FirstOrDefault(p => p.PropertyName == "表格")?.Value ?? "F36_001";
                AddNewReportBlockToTree(selectedNode.Name, form);
                count++;
            }

            if (count > 0)
            {
                MessageBox.Show($"已生成分类 [{selectedNode.Name}] 下的所有 {count} 个模板图纸！",
                                "生成报表", MessageBoxButton.OK, MessageBoxImage.Information);
            }
            else
            {
                MessageBox.Show("该分类下暂无已配置的模板规则，请先新建！", "提示", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }
    }

    private ReportTreeNode? FindParentCategory(ReportTreeNode child)
    {
        if (child == null) return null;
        var root = TemplateTreeRootNodes.FirstOrDefault();
        return root?.Children.FirstOrDefault(cat => cat.Children.Contains(child));
    }

    private bool RemoveNodeRecursive(IList<ReportTreeNode> nodes, ReportTreeNode target)
    {
        if (nodes.Remove(target)) return true;
        foreach (var n in nodes)
        {
            if (RemoveNodeRecursive(n.Children, target)) return true;
        }
        return false;
    }

    // ── 刷新 ────────────────────────────────────────────────────────────────

    /// <summary>
    /// ★ 按当前工程最新状态刷新报表数据（供 Ribbon「更新报表」与工具栏「刷新报表」共用）。
    ///   1. 让报表根节点名与当前工程名保持一致（工程可能被改名）；
    ///   2. 回写全局缓存，保证关闭窗口后数据不丢。
    /// </summary>
    public void UpdateReports()
    {
        // 1. 报表根节点名同步为当前工程名
        var root = TreeRootNodes.FirstOrDefault();
        if (root != null && !string.Equals(root.Name, _projectName, StringComparison.Ordinal))
        {
            root.Name = _projectName;
        }

        // 2. 回写缓存
        ReportProjectDataManager.SaveProjectData(_projectName, TreeRootNodes, TemplateTreeRootNodes);
    }

    // ── IDialogAware ────────────────────────────────────────────────────────

    public string Title => $"报表 - {_projectName}";

    public DialogCloseListener RequestClose { get; } = new();
}
