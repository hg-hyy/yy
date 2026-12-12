using System.Windows;
using Core.Models;
using ElectricalModule.Views;

namespace ElectricalModule.ViewModels;

/// <summary>
/// 「完整页名」对话框 VM（IEC 81346 页名拼接：=高层 +位置 &amp;文档 /页名）。
/// 标杆形态：View 零逻辑；★ 非模态 Prism Show（禁 ShowDialog：会阻断 WebView2 通信触发看门狗杀进程）。
/// </summary>
public class FullPageNameDialogViewModel : BindableBase, IDialogAware
{
    private readonly IDialogService _dialogService;
    private readonly ProjectStructureManager _manager = new();

    public FullPageNameDialogViewModel(IDialogService dialogService)
    {
        _dialogService = dialogService;
        OkCommand = new DelegateCommand(OnOk);
        CancelCommand = new DelegateCommand(() => RequestClose.Invoke(new DialogResult(ButtonResult.Cancel)));
        PickHigherLevelCommand = new DelegateCommand(() => PickAsync(IdentifierPickerType.HigherLevel, HigherLevel, v => HigherLevel = v));
        PickLocationCommand = new DelegateCommand(() => PickAsync(IdentifierPickerType.Location, Location, v => Location = v));
        PickDocTypeCommand = new DelegateCommand(() => PickAsync(IdentifierPickerType.DocType, DocType, v => DocType = v));
    }

    private string _higherLevel = "";
    public string HigherLevel
    {
        get => _higherLevel;
        set => SetProperty(ref _higherLevel, value);
    }

    private string _location = "";
    public string Location
    {
        get => _location;
        set => SetProperty(ref _location, value);
    }

    private string _docType = "";
    public string DocType
    {
        get => _docType;
        set => SetProperty(ref _docType, value);
    }

    private string _pageName = "1.a";
    public string PageName
    {
        get => _pageName;
        set => SetProperty(ref _pageName, value);
    }

    public DelegateCommand OkCommand { get; }
    public DelegateCommand CancelCommand { get; }
    public DelegateCommand PickHigherLevelCommand { get; }
    public DelegateCommand PickLocationCommand { get; }
    public DelegateCommand PickDocTypeCommand { get; }

    /// <summary>弹出结构标识符选择器（Prism 非模态嵌套）。</summary>
    private void PickAsync(IdentifierPickerType pickerType, string current, Action<string> apply)
    {
        var p = new DialogParameters
        {
            { "PickerType", pickerType },
            { "Manager", _manager },
            { "Current", current?.Trim() ?? "" }
        };
        _dialogService.Show("SelectStructureIdentifierDialog", p, r =>
        {
            if (r.Result == ButtonResult.OK && r.Parameters.ContainsKey("Code"))
                apply(r.Parameters.GetValue<string>("Code"));
        });
    }

    private void OnOk()
    {
        // ★ 核心拼接：如果字段为空则省略前缀符号，生成标准 EPLAN 完整页名 (例如 &Cover/1.a 或 =1+2&EFS1/1)
        var hPart = string.IsNullOrEmpty(HigherLevel) ? "" : $"={HigherLevel.Trim()}";
        var lPart = string.IsNullOrEmpty(Location) ? "" : $"+{Location.Trim()}";
        var dPart = string.IsNullOrEmpty(DocType) ? "" : $"&{DocType.Trim()}";
        var pPart = string.IsNullOrEmpty(PageName) ? "" : $"/{PageName.Trim()}";

        var assembled = $"{hPart}{lPart}{dPart}{pPart}".TrimStart();

        RequestClose.Invoke(new DialogParameters
        {
            { "HigherLevel", HigherLevel.Trim() },
            { "Location", Location.Trim() },
            { "DocType", DocType.Trim() },
            { "PageName", PageName.Trim() },
            { "FullPageName", assembled }
        }, ButtonResult.OK);
    }

    // ── IDialogAware ────────────────────────────────────────────────────────
    public string Title => "完整页名";

    public DialogCloseListener RequestClose { get; } = new();

    public bool CanCloseDialog() => true;

    public void OnDialogClosed() { }

    public void OnDialogOpened(IDialogParameters parameters)
    {
        if (parameters == null) return;

        if (parameters.ContainsKey("HigherLevel"))
            HigherLevel = parameters.GetValue<string>("HigherLevel") ?? "";
        if (parameters.ContainsKey("Location"))
            Location = parameters.GetValue<string>("Location") ?? "";
        if (parameters.ContainsKey("DocType"))
            DocType = parameters.GetValue<string>("DocType") ?? "";
        if (parameters.ContainsKey("PageName"))
        {
            var pageName = parameters.GetValue<string>("PageName") ?? "";
            PageName = string.IsNullOrEmpty(pageName) ? "1.a" : pageName;
        }
    }
}
