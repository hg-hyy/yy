using Core.Enums;
using System.Collections.ObjectModel;

namespace Core.Models;

public enum ExplorerItemType { Folder, File, VirtualFolder }

public interface ITestBase
{
    string Name { get; set; }      // 添加 set
    string FilePath { get; set; }  // 添加 set
}


public class ExplorerItemModel : BindableBase, ITestBase
{
    public string _name;
    public string Name
    {
        get => _name;
        set => SetProperty(ref _name, value);
    }

    public string FilePath { get; set; }

    private string _version = string.Empty;

    public string Version
    {
        get => _version;
        set => SetProperty(ref _version, value);
    }
    private string _icon;
    public string Icon
    {
        get => _icon;
        set => SetProperty(ref _icon, value);
    }

    private string _iconColor;
    public string IconColor
    {
        get => _iconColor;
        set => SetProperty(ref _iconColor, value);
    }
    public ExplorerItemType ItemType { get; set; }

    public object DataObject { get; set; }  // 存储原始对象 (TestCase/TestReport等)
    public int StepNumber { get; set; }     // 对应 1-19 步

    private bool _isExpanded = true;
    public bool IsExpanded
    {
        get => _isExpanded;

        set => SetProperty(ref _isExpanded, value);
    }

    private bool _isSelected;
    public bool IsSelected
    {
        get => _isSelected;
        set => SetProperty(ref _isSelected, value);
    }

    private bool _isFixed;
    public bool IsFixed
    {
        get => _isFixed;
        set => SetProperty(ref _isFixed, value);
    }

    private bool _isMultiSelected;
    public bool IsMultiSelected
    {
        get => _isMultiSelected;
        set => SetProperty(ref _isMultiSelected, value);
    }

    public ObservableCollection<ExplorerItemModel> Children { get; set; } = new();

    private DocOrigin _origin;
    public DocOrigin Origin { get => _origin; set => SetProperty(ref _origin, value); }

    // 方便 UI 显示 [导入] 或 [生成] 标识（可选）
    public string OriginTag => Origin == DocOrigin.Import ? "[导入]" : "[生成]";

    // 区分虚拟分组节点和真实物理文件夹
    public bool IsVirtual { get; set; } = false;

    // 虚拟文件夹专用：记录分组的 TestType
    public TestType? GroupType { get; set; } = null;
}

