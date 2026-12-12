namespace TestStudio.ViewModels;

public class RenamePanelViewModel : BindableBase, IDialogAware
{
    private string _title = "重命名";
    public string Title
    {
        get => _title;
        set => SetProperty(ref _title, value);
    }

    private string _oldName;
    public string OldName
    {
        get => _oldName;
        set => SetProperty(ref _oldName, value);
    }

    private string _newName;
    public string NewName
    {
        get => _newName;
        set => SetProperty(ref _newName, value);
    }

    public DelegateCommand SaveCommand { get; }
    public DelegateCommand CancelCommand { get; }
    public RenamePanelViewModel()
    {
        SaveCommand = new DelegateCommand(OnSave);
        CancelCommand = new DelegateCommand(OnCancel);
    }

    // 3. 是否允许关闭
    public DialogCloseListener RequestClose { get; }

    public bool CanCloseDialog() => true;

    // 4. 弹窗打开时的逻辑
    public void OnDialogOpened(IDialogParameters parameters)
    {
        string oname;
        parameters.TryGetValue("oldName", out oname);
        NewName = oname;
    }

    // 5. 弹窗关闭后的逻辑
    public void OnDialogClosed() { }

    private void OnSave()
    {
        var p = new DialogParameters();
        p.Add("NewName", NewName);
        RequestClose.Invoke(p,ButtonResult.OK);
    }

    private void OnCancel()
    {
        RequestClose.Invoke(ButtonResult.Cancel);
    }
}
