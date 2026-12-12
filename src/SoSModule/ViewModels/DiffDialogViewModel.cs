using SoSModule.Services;
using System.Collections.ObjectModel;
using System.Windows;

namespace SoSModule.ViewModels;

/// <summary>
/// 行级 diff 窗口。
///
/// 此前这个窗口只是把「本地版本」和「历史版本」两个只读 TextBox 并排放，
/// 差异全靠用户用眼睛对 —— 所以看上去像"diff 没实现"。
/// 现在真正的比对放在 <see cref="LineDiff"/> 里算，这里只负责把结果摊到界面上：
/// 左侧行号 / 右侧行号 / +− 标记 / 行文本，红绿底由 DiffLine 自带。
///
/// 两个输入仍然通过 LocalContent / RemoteContent 传进来，
/// 这样 FileHistoryViewModel 那边的调用一行都不用改。
/// </summary>
public class DiffDialogViewModel : BindableBase, IDialogAware
{
    private string _title = "文件差异";
    public string Title { get => _title; set => SetProperty(ref _title, value); }

    private string _localContent = "";
    public string LocalContent
    {
        get => _localContent;
        set => SetProperty(ref _localContent, value);
    }

    private string _remoteContent = "";
    public string RemoteContent
    {
        get => _remoteContent;
        set => SetProperty(ref _remoteContent, value);
    }

    private string _leftTitle = "本地版本";
    public string LeftTitle
    {
        get => _leftTitle;
        set => SetProperty(ref _leftTitle, value);
    }

    private string _rightTitle = "历史版本";
    public string RightTitle
    {
        get => _rightTitle;
        set => SetProperty(ref _rightTitle, value);
    }

    private ObservableCollection<DiffLine> _diffLines = new();
    public ObservableCollection<DiffLine> DiffLines
    {
        get => _diffLines;
        set => SetProperty(ref _diffLines, value);
    }

    /// <summary>「+12 行 / −3 行 · 共 480 行」这样的一句话，喂给顶部状态条</summary>
    private string _summary = "";
    public string Summary
    {
        get => _summary;
        set => SetProperty(ref _summary, value);
    }

    /// <summary>两边内容一模一样时界面要直说，不要把一片无色当成"没算出来"</summary>
    private bool _hasDiff;
    public bool HasDiff
    {
        get => _hasDiff;
        set => SetProperty(ref _hasDiff, value);
    }

    public DelegateCommand CancelCommand { get; }
    public DialogCloseListener RequestClose { get; }

    public DiffDialogViewModel()
    {
        CancelCommand = new DelegateCommand(OnCancel);
    }

    public bool CanCloseDialog() => true;
    public void OnDialogClosed() { }

    public void OnDialogOpened(IDialogParameters parameters)
    {
        Application.Current.Dispatcher.BeginInvoke(() =>
        {
            var window = Application.Current.Windows
                .OfType<Window>()
                .LastOrDefault(w => w.IsActive);

            if (window == null)
                return;

            window.Width = 1100;
            window.Height = 680;

            window.MinWidth = 700;
            window.MinHeight = 350;

            window.SizeToContent = SizeToContent.Manual;
            window.ResizeMode = ResizeMode.CanResize;
            window.WindowStartupLocation = WindowStartupLocation.CenterOwner;
        });

        if (parameters.ContainsKey("LocalContent"))
            LocalContent = parameters.GetValue<string>("LocalContent");

        if (parameters.ContainsKey("RemoteContent"))
            RemoteContent = parameters.GetValue<string>("RemoteContent");

        if (parameters.ContainsKey("LeftTitle"))
            LeftTitle = parameters.GetValue<string>("LeftTitle");

        if (parameters.ContainsKey("RightTitle"))
            RightTitle = parameters.GetValue<string>("RightTitle");

        Rebuild();
    }

    private void Rebuild()
    {
        var rows = LineDiff.Compute(LocalContent, RemoteContent);
        DiffLines = new ObservableCollection<DiffLine>(rows);

        int added = rows.Count(x => x.Kind == DiffKind.Added);
        int removed = rows.Count(x => x.Kind == DiffKind.Removed);
        HasDiff = added > 0 || removed > 0;

        Summary = HasDiff
            ? $"+{added} 行 / −{removed} 行 · 共 {rows.Count} 行"
            : $"两边内容完全一致（共 {rows.Count} 行）";
    }

    private void OnCancel() => RequestClose.Invoke(ButtonResult.OK);
}
