

using Core.Enums;

namespace TestStudio.ViewModels;



public class CustomDialogViewModel : BindableBase, IDialogAware
{

    public DialogCloseListener RequestClose { get; }

    private string _title;
    public string Title
    {
        get => _title;
        set => SetProperty(ref _title, value);
    }

    private bool _mode;
    public bool Mode
    {
        get => _mode;
        set => SetProperty(ref _mode, value);
    }

    private string _message;
    public string Message
    {
        get => _message;
        set => SetProperty(ref _message, value);
    }

    private MessageBoxType _messageType;
    public MessageBoxType MessageType
    {
        get => _messageType;
        set => SetProperty(ref _messageType, value);
    }

    public DelegateCommand YesCommand { get; }
    public DelegateCommand NoCommand { get; }
    public DelegateCommand CancelCommand { get; }



    public CustomDialogViewModel()
    {
        YesCommand = new DelegateCommand(() =>
            RequestClose.Invoke(new DialogResult(ButtonResult.Yes)));

        NoCommand = new DelegateCommand(() =>
            RequestClose.Invoke(new DialogResult(ButtonResult.No)));

        CancelCommand = new DelegateCommand(() =>
            RequestClose.Invoke(new DialogResult(ButtonResult.No)));
    }

    public void OnDialogOpened(IDialogParameters parameters)
    {
        Message = parameters.GetValue<string>("message");
        MessageType = parameters.GetValue<MessageBoxType>("type");
        Title = parameters.GetValue<string>("title");
        Mode = parameters.GetValue<bool>("mode");
    }

    public bool CanCloseDialog() => true;
    public void OnDialogClosed() { }
}
