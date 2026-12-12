using System.Windows;
namespace SoSModule.ViewModels;

public enum ConflictResolution { Overwrite, Skip, Merge }

public class GetLatestFileViewModel : BindableBase, IDialogAware
{
    public string Title { get; private set; }

    private bool _makeWritable;
    public bool MakeWritable { get => _makeWritable; set => SetProperty(ref _makeWritable, value); }

    private bool _forceTransfer;
    public bool ForceTransfer { get => _forceTransfer; set => SetProperty(ref _forceTransfer, value); }

    private ConflictResolution _conflictAction = ConflictResolution.Overwrite;
    public ConflictResolution ConflictAction { get => _conflictAction; set => SetProperty(ref _conflictAction, value); }

    private bool _promptForEach = true;
    public bool PromptForEach { get => _promptForEach; set => SetProperty(ref _promptForEach, value); }

    private bool _onlyShowOnShift;
    public bool OnlyShowOnShift { get => _onlyShowOnShift; set => SetProperty(ref _onlyShowOnShift, value); }

    public DelegateCommand SaveCommand { get; }
    public DelegateCommand CancelCommand { get; }


    public GetLatestFileViewModel()
    {
        SaveCommand = new DelegateCommand(() =>
        {
            var p = new DialogParameters {
                { "MakeWritable", MakeWritable },
                { "ForceTransfer", ForceTransfer },
                { "ConflictAction", ConflictAction },
                { "OnlyShowOnShift", OnlyShowOnShift }
            };
            RequestClose.Invoke(p, ButtonResult.OK);
        });
        CancelCommand = new DelegateCommand(OnCancel);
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
        Title = $"获取 {fileName}";
        // 恢复配置
        //OnlyShowOnShift = !ServiceLocator.Config.AlwaysShowGetDialog;

    }

    private void OnCancel() => RequestClose.Invoke(ButtonResult.Cancel);
}