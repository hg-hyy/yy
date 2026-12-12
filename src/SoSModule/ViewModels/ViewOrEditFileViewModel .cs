using System.Windows;

namespace SoSModule.ViewModels;

public class ViewOrEditFileViewModel: BindableBase, IDialogAware
{
    public string Title => "查看或编辑文件";

    private bool _isViewMode = true;
    public bool IsViewMode { get => _isViewMode; set => SetProperty(ref _isViewMode, value); }

    private bool _isEditMode;
    public bool IsEditMode { get => _isEditMode; set => SetProperty(ref _isEditMode, value); }

    private bool _useDefaultApp = true;
    public bool UseDefaultApp { get => _useDefaultApp; set => SetProperty(ref _useDefaultApp, value); }

    private bool _useCustomApp;
    public bool UseCustomApp { get => _useCustomApp; set => SetProperty(ref _useCustomApp, value); }

    private string _externalEditorPath;
    public string ExternalEditorPath { get => _externalEditorPath; set => SetProperty(ref _externalEditorPath, value); }

    private bool _onlyShowOnShift;
    public bool OnlyShowOnShift { get => _onlyShowOnShift; set => SetProperty(ref _onlyShowOnShift, value); }

    public DelegateCommand BrowseCommand { get; }
    public DelegateCommand SaveCommand { get; }
    public DelegateCommand CancelCommand { get; }

    public ViewOrEditFileViewModel()
    {
        BrowseCommand = new DelegateCommand(() => {
            var dialog = new Microsoft.Win32.OpenFileDialog { Filter = "可执行文件|*.exe" };
            if (dialog.ShowDialog() == true) ExternalEditorPath = dialog.FileName;
        });

        SaveCommand = new DelegateCommand(() => {
            var p = new DialogParameters {
                { "Mode", IsEditMode ? "Edit" : "View" },
                { "EditorPath", UseCustomApp ? ExternalEditorPath : null },
                { "OnlyShowOnShift", OnlyShowOnShift }
            };
            RequestClose.Invoke(p,ButtonResult.OK);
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

            window.Width = 600;
            window.Height = 400;

            window.MinWidth = 600;
            window.MinHeight = 350;

            window.SizeToContent = SizeToContent.Manual;
            window.ResizeMode = ResizeMode.CanResize;
            window.WindowStartupLocation = WindowStartupLocation.CenterOwner;
        });

    }

    private void OnCancel() => RequestClose.Invoke(ButtonResult.Cancel);
}