using Core.Interfaces;
using Core.Models;
using System.Collections.ObjectModel;

namespace SoSModule.ViewModels;

/// <summary>
/// 「已删除文件」独立窗口（126 列表 / 127 恢复 / 128 销毁）。
///
/// 为什么单独开一个窗口：回收站是**项目级**的东西。原来它挂在「文件属性」对话框里，
/// 而且那个 TabItem 写着 Visibility="Collapsed"，所以谁都没见过它 ——
/// 用户删错文件后只能去找管理员。
///
/// 两条服务器脾气（与 pbc-tool 的 soswire 注释同源，别在这里重新踩）：
///   1. 127 恢复对**不存在**的文件也回 300。所以列表只来自 126，
///      页面上能点的名字一定是服务器刚列出来的，不给"假成功"留口子。
///   2. 128 销毁只认**已在回收站**里的文件（对在线文件回 421），
///      所以销毁入口只在这个窗口里。
///
/// 铁律 6：对话框内不许 MessageBox.Show（会阻断 WebView2），
/// 所以确认用「再点一次」的两步式，反馈一律走 StatusMessage。
/// </summary>
public class DeletedFilesViewModel : BindableBase, IDialogAware
{
    private string _title = "已删除文件";
    public string Title
    {
        get => _title;
        set => SetProperty(ref _title, value);
    }

    private string _project = "";
    public string Project
    {
        get => _project;
        set => SetProperty(ref _project, value);
    }

    public ObservableCollection<SosDeletedItem> Items { get; } = new();

    private SosDeletedItem? _selected;
    public SosDeletedItem? Selected
    {
        get => _selected;
        set
        {
            if (SetProperty(ref _selected, value))
            {
                // 换了一条选中项，之前的"待确认销毁"就作废 ——
                // 否则会出现「点了 A 的销毁、又点了 B 的销毁」把 A 删掉的情况。
                if (_pendingPurge != null && !ReferenceEquals(_pendingPurge, value))
                    _pendingPurge = null;
                RaisePropertyChanged(nameof(HasItems));
                RaisePropertyChanged(nameof(EmptyHint));
            }
        }
    }

    public bool HasItems => Items.Count > 0;

    public string EmptyHint => Items.Count == 0
        ? "这个项目没有已删除的文件（服务器 126 回的是空清单）"
        : "";

    private string _statusMessage = "";
    public string StatusMessage
    {
        get => _statusMessage;
        set => SetProperty(ref _statusMessage, value);
    }

    private bool _isBusy;
    public bool IsBusy
    {
        get => _isBusy;
        set => SetProperty(ref _isBusy, value);
    }

    /// <summary>等待第二次点击确认销毁的那一条</summary>
    private SosDeletedItem? _pendingPurge;

    public DelegateCommand RefreshCommand { get; }
    public DelegateCommand RecoverCommand { get; }
    public DelegateCommand PurgeCommand { get; }
    public DelegateCommand CloseCommand { get; }

    public DialogCloseListener RequestClose { get; }

    private readonly ISosCommandService _sosService;

    public DeletedFilesViewModel(ISosCommandService sosService)
    {
        _sosService = sosService;

        RefreshCommand = new DelegateCommand(async () => await LoadAsync());

        RecoverCommand = new DelegateCommand(async () =>
        {
            var item = Selected;
            if (item == null) { StatusMessage = "先选一个要恢复的文件"; return; }

            IsBusy = true;
            StatusMessage = $"正在恢复 {item.Name} …";
            try
            {
                var res = await _sosService.RecoverAsync(Project, item.Name);
                if (res.Success)
                {
                    StatusMessage = $"已恢复 {item.Name}，它重新出现在项目里了";
                    await LoadAsync();
                }
                else
                {
                    StatusMessage = $"恢复 {item.Name} 失败：{res.Error}";
                }
            }
            finally { IsBusy = false; }
        });

        PurgeCommand = new DelegateCommand(async () =>
        {
            var item = Selected;
            if (item == null) { StatusMessage = "先选一个要销毁的文件"; return; }

            // 第一步：只提示，不动手
            if (!ReferenceEquals(_pendingPurge, item))
            {
                _pendingPurge = item;
                StatusMessage = $"再点一次「彻底销毁」确认：{item.Name} —— 这一步不可恢复，"
                                + "服务器上的内容、版本历史和标签会一起销毁。";
                return;
            }

            // 第二步：真删
            _pendingPurge = null;
            IsBusy = true;
            StatusMessage = $"正在销毁 {item.Name} …";
            try
            {
                var res = await _sosService.PurgeAsync(Project, item.Name);
                if (res.Success)
                {
                    StatusMessage = $"已销毁 {item.Name}（不可恢复）";
                    await LoadAsync();
                }
                else
                {
                    StatusMessage = $"销毁 {item.Name} 失败：{res.Error}";
                }
            }
            finally { IsBusy = false; }
        },
        () => Selected != null).ObservesProperty(() => Selected);

        CloseCommand = new DelegateCommand(() => RequestClose.Invoke(ButtonResult.OK));
    }

    public bool CanCloseDialog() => true;
    public void OnDialogClosed() { }

    public void OnDialogOpened(IDialogParameters parameters)
    {
        if (parameters.ContainsKey("Project"))
        {
            Project = parameters.GetValue<string>("Project");
            Title = $"已删除文件 · {Project}";
        }

        // 和 FileHistoryDialog 一样：尺寸在窗口起来之后设，
        // 不写 prism:Dialog.WindowStyle（铁律 8：尺寸只写一处，150% DPI 下压扁按钮条）
        System.Windows.Application.Current.Dispatcher.BeginInvoke(() =>
        {
            var window = System.Windows.Application.Current.Windows
                .OfType<System.Windows.Window>()
                .LastOrDefault(w => w.IsActive);
            if (window == null) return;

            window.Width = 720;
            window.Height = 520;
            window.MinWidth = 520;
            window.MinHeight = 360;
            window.SizeToContent = System.Windows.SizeToContent.Manual;
            window.ResizeMode = System.Windows.ResizeMode.CanResize;
            window.WindowStartupLocation = System.Windows.WindowStartupLocation.CenterOwner;
        });

        _ = LoadAsync();
    }

    private async Task LoadAsync()
    {
        if (string.IsNullOrWhiteSpace(Project)) return;

        IsBusy = true;
        StatusMessage = "正在向服务器要已删清单…";
        try
        {
            var res = await _sosService.GetDeletedItemsAsync(Project);
            Items.Clear();

            if (res.Success)
            {
                foreach (var name in ParseDeletedList(res))
                    Items.Add(new SosDeletedItem { Name = name, DeletedBy = "", Date = "" });

                StatusMessage = Items.Count == 0
                    ? "服务器回的是空清单：这个项目没有已删除的文件"
                    : $"共 {Items.Count} 个已删除文件（来自服务器 126）";
                Selected = null;
                _pendingPurge = null;
            }
            else
            {
                StatusMessage = $"读取已删清单失败：{res.Error}";
            }

            RaisePropertyChanged(nameof(HasItems));
            RaisePropertyChanged(nameof(EmptyHint));
        }
        finally { IsBusy = false; }
    }

    /// <summary>
    /// 126 只回裸文件名（没有删除人和删除时间），协议层已把名字列表放进 Data。
    /// </summary>
    private static List<string> ParseDeletedList(SosCommandResult res)
        => res?.DataAs<List<string>>() ?? new List<string>();
}
