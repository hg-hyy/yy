using System.Collections.ObjectModel;

namespace Core.Models;

public class InputFieldModel : BindableBase
{
    private string _label;
    /// <summary>
    /// 输入项的标签名称
    /// </summary>
    public string Label
    {
        get => _label;
        set => SetProperty(ref _label, value);
    }

    private ObservableCollection<object> _options;
    /// <summary>
    /// 核心修改：改为 object 集合，存储真正的 Model 实体
    /// </summary>
    public ObservableCollection<object> Options
    {
        get => _options;
        set => SetProperty(ref _options, value);
    }

    private object _selectedValue;
    /// <summary>
    /// 核心修改：选中项也是 object 类型
    /// </summary>
    public object SelectedValue
    {
        get => _selectedValue;
        set => SetProperty(ref _selectedValue, value);
    }

    // 构造函数：接受 object 类型的集合
    public InputFieldModel(string label, IEnumerable<object> options)
    {
        Label = label;
        Options = new ObservableCollection<object>(options);

        // 默认选中第一项
        SelectedValue = Options.FirstOrDefault();
    }
}