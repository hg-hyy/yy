using Core.Events;
using Core.Interfaces;
using System.Collections.ObjectModel;
using System.IO;

namespace TestStudio.ViewModels;

public class JsonFileItem
{
    public string Name { get; set; }      // 文件名
    public string FullPath { get; set; }  // 完整路径
    public string Icon { get; set; } = "\ueb0f"; // 默认图标 (Codicon 的 json 图标代码)
    public string Color { get; set; } = "#FBC02D"; // JSON 常用的黄色
}
internal class SettingViewModel : BindableBase, INavigationAware, IDialogAware
{

    private IEventAggregator _ea;

    private IStorageService _storageService;
    public string Title => "配置";

    private ObservableCollection<JsonFileItem> _items;
    public ObservableCollection<JsonFileItem> Items
    {
        get => _items;
        set => SetProperty(ref _items, value);
    }
    public DelegateCommand<JsonFileItem> OpenFolderCommand { get; }
    public DelegateCommand CancelCommand { get; }

    public SettingViewModel(IEventAggregator eventAggregator, IStorageService storageService)
    {
        _ea = eventAggregator;


        Items = new ObservableCollection<JsonFileItem>();

        _storageService = storageService;

        CancelCommand = new DelegateCommand(OnCancel);

        OpenFolderCommand = new DelegateCommand<JsonFileItem>(OnExecuteOpen);

        LoadJsonFiles();

    }


    private void LoadJsonFiles()
    {
        // 假设你要读取程序运行目录下的 Configs 文件夹
        string targetPath = Core.Services.DataRoot.Resolve();

        if (!Directory.Exists(targetPath))
        {
            Directory.CreateDirectory(targetPath); // 如果不存在则创建
        }

        // 获取所有 .json 后缀的文件
        var files = Directory.GetFiles(targetPath, "*.json");

        Items.Clear();
        foreach (var file in files)
        {
            Items.Add(new JsonFileItem
            {
                Name = Path.GetFileName(file),
                FullPath = file,
                // 如果你想根据文件名给不同颜色，可以在这里逻辑判断
                Color = "#EBCB8B"
            });
        }
    }

    private void OnExecuteOpen(JsonFileItem selectedItem)
    {
        if (selectedItem == null) return;

        // 读取文件内容
        string content = File.ReadAllText(selectedItem.FullPath);

        // 发送事件通知 WebView2 (Monaco) 加载这个 JSON 内容
        _ea.GetEvent<SettingViewEvent>().Publish(content);

        // 也可以同时改变语言为 json 模式
        _ea.GetEvent<ToggleMonacoLangueEvent>().Publish("json");
    }

    private void LoadData()
    {
        var configPath = _storageService.AppConfig;

        if (!File.Exists(configPath)) return;

        var json = File.ReadAllText(configPath);

        _ea.GetEvent<ToggleMonacoLangueEvent>().Publish("json");

        _ea.GetEvent<SettingViewEvent>().Publish(json);

    }


    // 关闭请求事件
    public DialogCloseListener RequestClose { get; }

    // 是否允许关闭
    public bool CanCloseDialog() => true;

    // 弹窗打开时的逻辑
    public void OnDialogOpened(IDialogParameters parameters) {
        LoadData();
    }

    // 弹窗关闭后的逻辑
    public void OnDialogClosed() { }

    // 取消
    private void OnCancel()
    {
        RequestClose.Invoke(ButtonResult.Cancel);
    }


    public bool IsNavigationTarget(NavigationContext navigationContext) => true;
    public void OnNavigatedFrom(NavigationContext navigationContext) { }
    public void OnNavigatedTo(NavigationContext navigationContext)
    {
        LoadData();
    }

}