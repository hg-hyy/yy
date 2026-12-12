using System.Collections.ObjectModel;
using Core.Models;

namespace ElectricalModule.ViewModels;

/// <summary>
/// 放置元件后弹出的「元件属性」快速编辑对话框。
/// 只做一件事：改位号 / 标签 + 编辑型号规格等键值属性，确定后回写画布。
/// </summary>
public class ComponentPropertiesDialogViewModel : BindableBase, IDialogAware
{
    public ComponentPropertiesDialogViewModel()
    {
        AddAttributeCommand = new DelegateCommand(() => Attributes.Add(new AttributeRow { Key = "规格", Value = "" }));
        RemoveAttributeCommand = new DelegateCommand<AttributeRow>(a => { if (a != null) Attributes.Remove(a); });
        OkCommand = new DelegateCommand(OnOk);
        CancelCommand = new DelegateCommand(() => RequestClose.Invoke(ButtonResult.Cancel));
    }

    private string _name = "";
    public string Name
    {
        get => _name;
        set => SetProperty(ref _name, value);
    }

    private string _symbolName = "";
    public string SymbolName
    {
        get => _symbolName;
        set => SetProperty(ref _symbolName, value);
    }

    private string _symbolType = "";
    public string SymbolType
    {
        get => _symbolType;
        set => SetProperty(ref _symbolType, value);
    }

    private bool _suppressNext;
    /// <summary>勾选后：本次放置之后不再自动弹窗。</summary>
    public bool SuppressNext
    {
        get => _suppressNext;
        set => SetProperty(ref _suppressNext, value);
    }

    public ObservableCollection<AttributeRow> Attributes { get; } = new();

    public DelegateCommand AddAttributeCommand { get; }
    public DelegateCommand<AttributeRow> RemoveAttributeCommand { get; }
    public DelegateCommand OkCommand { get; }
    public DelegateCommand CancelCommand { get; }

    private void OnOk()
    {
        var dict = new Dictionary<string, string>();
        foreach (var a in Attributes)
        {
            if (string.IsNullOrWhiteSpace(a.Key)) continue;
            dict[a.Key.Trim()] = a.Value?.Trim() ?? "";
        }
        var parameters = new DialogParameters
        {
            { "Name", Name?.Trim() ?? "" },
            { "Attributes", dict },
            { "SuppressNext", SuppressNext },
        };
        RequestClose.Invoke(parameters, ButtonResult.OK);
    }

    // IDialogAware
    public string Title => "元件属性";

    public DialogCloseListener RequestClose { get; }

    public bool CanCloseDialog() => true;

    public void OnDialogOpened(IDialogParameters parameters)
    {
        if (parameters == null) return;

        if (parameters.ContainsKey("Name"))
            Name = parameters.GetValue<string>("Name") ?? "";

        if (parameters.ContainsKey("SymbolName"))
            SymbolName = parameters.GetValue<string>("SymbolName") ?? "";

        if (parameters.ContainsKey("SymbolType"))
            SymbolType = parameters.GetValue<string>("SymbolType") ?? "";

        Attributes.Clear();
        if (parameters.ContainsKey("Attributes"))
        {
            var dict = parameters.GetValue<Dictionary<string, string>>("Attributes");
            if (dict != null)
            {
                foreach (var kv in dict)
                    Attributes.Add(new AttributeRow { Key = kv.Key, Value = kv.Value });
            }
        }
        if (Attributes.Count == 0)
            Attributes.Add(new AttributeRow { Key = "型号", Value = "" });
    }

    public void OnDialogClosed() { }
}
