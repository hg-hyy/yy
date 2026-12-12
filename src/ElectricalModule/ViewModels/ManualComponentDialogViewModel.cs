using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using Core.Models;

namespace ElectricalModule.ViewModels;

public class ManualComponentDialogViewModel : BindableBase, IDialogAware
{
    private string _name = "";
    public string Name
    {
        get => _name;
        set => SetProperty(ref _name, value);
    }

    private string _category = "控制类";
    public string Category
    {
        get => _category;
        set => SetProperty(ref _category, value);
    }

    private double _width = 120;
    public double Width
    {
        get => _width;
        set => SetProperty(ref _width, value);
    }

    private double _height = 80;
    public double Height
    {
        get => _height;
        set => SetProperty(ref _height, value);
    }

    private string _color = "#3B82F6";
    public string Color
    {
        get => _color;
        set => SetProperty(ref _color, value);
    }

    private string _errorMessage = "";
    public string ErrorMessage
    {
        get => _errorMessage;
        set
        {
            SetProperty(ref _errorMessage, value);
            RaisePropertyChanged(nameof(HasError));
        }
    }
    public bool HasError => !string.IsNullOrEmpty(ErrorMessage);

    // 下拉框数据源定义
    public List<string> AvailableCategories { get; } = new()
    {
        "控制类", "保护类", "电源类", "驱动与执行", "传感器类", "连接类", "自定义"
    };

    public List<string> AvailableGroups { get; } = new()
    {
        "top", "bottom", "left", "right"
    };

    // 集合属性
    public ObservableCollection<PinInputRow> Pins { get; } = new();
    public ObservableCollection<AttributeRow> Attributes { get; } = new();

    // 命令
    public DelegateCommand AddPinCommand { get; }
    public DelegateCommand<PinInputRow> RemovePinCommand { get; }
    public DelegateCommand AddAttributeCommand { get; }
    public DelegateCommand<AttributeRow> RemoveAttributeCommand { get; }
    public DelegateCommand<string> SelectColorCommand { get; }
    public DelegateCommand SaveConfigCommand { get; }
    public DelegateCommand CancelCommand { get; }

    public ManualComponentDialogViewModel()
    {
        AddPinCommand = new DelegateCommand(ExecuteAddPin);
        RemovePinCommand = new DelegateCommand<PinInputRow>(p => { if (p != null) Pins.Remove(p); });

        AddAttributeCommand = new DelegateCommand(() => Attributes.Add(new AttributeRow { Key = "规格", Value = "" }));
        RemoveAttributeCommand = new DelegateCommand<AttributeRow>(a => { if (a != null) Attributes.Remove(a); });

        SelectColorCommand = new DelegateCommand<string>(hex => { if (!string.IsNullOrEmpty(hex)) Color = hex; });

        SaveConfigCommand = new DelegateCommand(OnSave);
        CancelCommand = new DelegateCommand(() => RequestClose.Invoke(ButtonResult.Cancel));

        // 默认初始引导项
        InitDefaults();
    }

    private void InitDefaults()
    {
        // 默认给一个“型号”属性，引导用户填写
        Attributes.Add(new AttributeRow { Key = "型号", Value = "" });

        // 默认给两个进出端子
        Pins.Add(new PinInputRow { Id = "L1", Group = "top" });
        Pins.Add(new PinInputRow { Id = "T1", Group = "bottom" });
    }

    private void ExecuteAddPin()
    {
        // 自动按递增端子号添加
        Pins.Add(new PinInputRow { Id = $"P{Pins.Count + 1}", Group = "bottom" });
        ErrorMessage = "";
    }

    private void OnSave()
    {
        // 1. 基础校验
        if (string.IsNullOrWhiteSpace(Name))
        {
            ErrorMessage = "请输入元器件名称！";
            return;
        }

        var validPins = Pins.Where(p => !string.IsNullOrWhiteSpace(p.Id)).ToList();
        if (validPins.Count == 0)
        {
            ErrorMessage = "请至少定义一个有效引脚端子！";
            return;
        }

        // 2. 检查引脚重名
        var dupPin = validPins.GroupBy(p => p.Id).FirstOrDefault(g => g.Count() > 1);
        if (dupPin != null)
        {
            ErrorMessage = $"引脚端子标号「{dupPin.Key}」存在重复，请修改！";
            return;
        }

        // 3. 收集属性字典
        var attrDict = new Dictionary<string, string>();
        foreach (var attr in Attributes.Where(a => !string.IsNullOrWhiteSpace(a.Key)))
        {
            attrDict[attr.Key.Trim()] = attr.Value?.Trim() ?? "";
        }

        var template = new ComponentTemplate
        {
            Name = Name.Trim(),
            Category = Category,
            Width = Width > 40 ? Width : 120,
            Height = Height > 40 ? Height : 80,
            Color = Color,
            SvgMarkup = "", // 通用矩形动态渲染
            Ports = validPins.Select(p => new PortDef { Id = p.Id.Trim(), Group = p.Group }).ToList(),
            Attributes = attrDict,
            IsBuiltIn = false
        };

        var parameters = new DialogParameters { { "Template", template } };
        RequestClose.Invoke(parameters, ButtonResult.OK);
    }

    // IDialogAware
    public string Title => "元器件属性配置";
    public DialogCloseListener RequestClose { get; }
    public bool CanCloseDialog() => true;

    public void OnDialogOpened(IDialogParameters parameters)
    {
        // 如果是点击已有元件的“编辑”，回显数据
        if (parameters.ContainsKey("EditTarget"))
        {
            var target = parameters.GetValue<ComponentTemplate>("EditTarget");
            if (target == null) return;

            Name = target.Name;
            Category = target.Category;
            Width = target.Width;
            Height = target.Height;
            Color = target.Color;

            Pins.Clear();
            foreach (var p in target.Ports)
            {
                Pins.Add(new PinInputRow { Id = p.Id, Group = p.Group });
            }

            Attributes.Clear();
            if (target.Attributes != null && target.Attributes.Count > 0)
            {
                foreach (var kv in target.Attributes)
                {
                    Attributes.Add(new AttributeRow { Key = kv.Key, Value = kv.Value });
                }
            }
            else
            {
                Attributes.Add(new AttributeRow { Key = "型号", Value = "" });
            }
        }
    }

    public void OnDialogClosed() { }
}