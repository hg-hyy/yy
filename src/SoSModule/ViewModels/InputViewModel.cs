using System.Windows;

namespace SoSModule.ViewModels;

public class InputViewModel : BindableBase, IDialogAware
{
    private string _title = "添加标签 (Label)";
    public string Title { get => _title; set => SetProperty(ref _title, value); }

    private string _labelText;
    public string LabelText
    {
        get => _labelText;
        set => SetProperty(ref _labelText, value);
    }

    private string _commentText;
    public string CommentText
    {
        get => _commentText;
        set => SetProperty(ref _commentText, value);
    }

    public DelegateCommand SaveCommand { get; }
    public DelegateCommand CancelCommand { get; }
    public DialogCloseListener RequestClose { get; }

    public InputViewModel()
    {
        SaveCommand = new DelegateCommand(OnSave);
        CancelCommand = new DelegateCommand(OnCancel);
    }

    public bool CanCloseDialog() => true;
    public void OnDialogClosed() { }

    public void OnDialogOpened(IDialogParameters parameters)
    {
        System.Windows.Application.Current.Dispatcher.BeginInvoke(() =>
        {
            var window = System.Windows.Application.Current.Windows
                .OfType<Window>()
                .LastOrDefault(w => w.IsActive);

            if (window == null)
                return;

            window.Width = 500;
            window.Height = 300;

            window.MinWidth = 500;
            window.MinHeight = 300;

            window.SizeToContent = SizeToContent.Manual;
            window.ResizeMode = ResizeMode.CanResize;
            window.WindowStartupLocation = WindowStartupLocation.CenterOwner;
        });
        if (parameters.ContainsKey("Title"))
            Title = parameters.GetValue<string>("Title");
    }

    private void OnSave()
    {
        // 将输入的数据封装进参数传回
        var p = new DialogParameters
        {
            { "Label", LabelText },
            { "Comment", CommentText }
        };
        RequestClose.Invoke(p,ButtonResult.OK);
    }

    private void OnCancel()
    {
        RequestClose.Invoke(ButtonResult.Cancel);
    }
}