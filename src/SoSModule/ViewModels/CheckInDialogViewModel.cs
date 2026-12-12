using System.Windows;
namespace SoSModule.ViewModels;

public class CheckInDialogViewModel : BindableBase, IDialogAware
{
    public string Title { get; private set; }

    private bool _keepCheckedOut;
    public bool KeepCheckedOut { get => _keepCheckedOut; set => SetProperty(ref _keepCheckedOut, value); }

    private bool _removeLocalCopy;
    public bool RemoveLocalCopy { get => _removeLocalCopy; set => SetProperty(ref _removeLocalCopy, value); }


    private bool _isAddComment = true; // 默认勾选，方便用户直接输入
    public bool IsAddComment
    {
        get => _isAddComment;
        set => SetProperty(ref _isAddComment, value);
    }

    private bool _isResolve;
    public bool IsResolve { get => _isResolve; set => SetProperty(ref _isResolve, value); }



    private string _comment;
    public string Comment { get => _comment; set => SetProperty(ref _comment, value); }

    public DelegateCommand SaveCommand { get; }
    public DelegateCommand CancelCommand { get; }
    public DelegateCommand DiffCommand { get; }


    public CheckInDialogViewModel()
    {
        SaveCommand = new DelegateCommand(() =>
        {
            var p = new DialogParameters {
                { "KeepCheckedOut", KeepCheckedOut },
                { "RemoveLocalCopy", RemoveLocalCopy },
                { "Comment", IsAddComment ? Comment : string.Empty },
                { "IsResolve", IsResolve }
            };
            RequestClose.Invoke(p, ButtonResult.OK);
        });
        CancelCommand = new DelegateCommand(OnCancel);
        DiffCommand = new DelegateCommand(() =>
        {
            // 这里可以发布一个事件让主界面执行 Diff 操作
        });
    }


    public DialogCloseListener RequestClose { get; }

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

            window.Width = 500;
            window.Height = 400;

            window.MinWidth = 500;
            window.MinHeight = 400;

            window.SizeToContent = SizeToContent.Manual;
            window.ResizeMode = ResizeMode.CanResize;
            window.WindowStartupLocation = WindowStartupLocation.CenterOwner;
        });

        var fileName = parameters.GetValue<string>("FileName");
        Title = $"签入 {fileName}";

    }

    private void OnCancel() => RequestClose.Invoke(ButtonResult.Cancel);
}