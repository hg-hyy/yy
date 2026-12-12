using Core.Interfaces;
using Core.Models;
using System.Collections.ObjectModel;
using System.Windows;

namespace SoSModule.ViewModels;

public class FileInfoViewModel : BindableBase, IDialogAware
{
    private string _title = "文件属性(Property)";
    public string Title { get => _title; set => SetProperty(ref _title, value); }

    private SosFileInfo _info;
    public SosFileInfo Info
    {
        get => _info;
        set => SetProperty(ref _info, value);
    }

    private string _currentProject;
    public ObservableCollection<SosDeletedItem> DeletedItems { get; } = new();

    public DelegateCommand<SosDeletedItem> RecoverCommand { get; }
    public DelegateCommand<SosDeletedItem> PurgeCommand { get; }

    public DelegateCommand CancelCommand { get; }
    public DialogCloseListener RequestClose { get; }


    private ISosCommandService _sosService;
    public FileInfoViewModel(ISosCommandService sosService)
    {

        _sosService = sosService;

        CancelCommand = new DelegateCommand(OnCancel);

        RecoverCommand = new DelegateCommand<SosDeletedItem>(async item =>
        {
            if (item == null) return;
            var res = await _sosService.RecoverAsync(_currentProject, item.Name);
            if (res.Success) DeletedItems.Remove(item);
        });

        PurgeCommand = new DelegateCommand<SosDeletedItem>(async item =>
        {
            if (item == null) return;
            var confirm = MessageBox.Show($"确定要永久销毁 {item.Name} 吗？", "Purge", MessageBoxButton.YesNo);
            if (confirm == MessageBoxResult.Yes)
            {
                var res = await _sosService.PurgeAsync(_currentProject, item.Name);
                if (res.Success) DeletedItems.Remove(item);
            }
        });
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

            window.Width = 850;
            window.Height = 500;

            window.MinWidth = 500;
            window.MinHeight = 400;

            window.SizeToContent = SizeToContent.Manual;
            window.ResizeMode = ResizeMode.CanResize;
            window.WindowStartupLocation = WindowStartupLocation.CenterOwner;
        });

        if (parameters.ContainsKey("Project"))
        {


            _currentProject = parameters.GetValue<string>("Project");
            LoadDeletedItems();

        }

        if (parameters.ContainsKey("Info"))
        {
            Info = parameters.GetValue<SosFileInfo>("Info");
            Title = $"{Info.Name} 属性";
        }
    }

    private void OnCancel() => RequestClose.Invoke(ButtonResult.OK);


    private async void LoadDeletedItems()
    {
        var res = await _sosService.GetDeletedItemsAsync(_currentProject);
        if (res.Success)
        {
            var list = ParseDeletedList(res);
            DeletedItems.Clear();
            foreach (var item in list) DeletedItems.Add(item);
        }
    }

    /// <summary>
    /// 已删列表：服务器 126 只回裸文件名（没有删除人/删除时间），协议层已把名字放进 Data。
    /// </summary>
    private List<SosDeletedItem> ParseDeletedList(SosCommandResult res)
        => (res?.DataAs<List<string>>() ?? new List<string>())
            .Select(n => new SosDeletedItem { Name = n, DeletedBy = "", Date = "" })
            .ToList();


}