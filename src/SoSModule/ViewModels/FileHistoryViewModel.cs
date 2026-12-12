using Core.Interfaces;
using Core.Models;
using SoSModule.Services;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
namespace SoSModule.ViewModels;

public class FileHistoryViewModel : BindableBase, IDialogAware
{
    private string _title = "文件历史(Historty)";
    public string Title { get => _title; set => SetProperty(ref _title, value); }

    private ObservableCollection<SosHistoryItem> _historyItems = new();
    public ObservableCollection<SosHistoryItem> HistoryItems
    {
        get => _historyItems;
        set => SetProperty(ref _historyItems, value);
    }

    // 【核心修复1】：增加对父文件（当前正在看历史的文件）的引用
    private SosFileItem _parentFile;

    // 【核心修复2】：增加选中项属性，供右侧按钮使用
    private SosHistoryItem _selectedHistoryItem;
    public SosHistoryItem SelectedHistoryItem
    {
        get => _selectedHistoryItem;
        set => SetProperty(ref _selectedHistoryItem, value);
    }

    public DelegateCommand<SosHistoryItem> DetailsCommand { get; }
    public DelegateCommand<SosHistoryItem> GetVersionCommand { get; }
    public DelegateCommand<SosHistoryItem> DiffCommand { get; } // 修改为接收历史项
    public DelegateCommand<SosHistoryItem> ReportCommand { get; }

    public DelegateCommand CancelCommand { get; }
    public DialogCloseListener RequestClose { get; }

    /// <summary>
    /// 内联提示条。这个 VM 是对话框，铁律 6：对话框内不许 MessageBox.Show
    /// （会阻断 WebView2 的消息泵）。原来「详情」按钮就是弹 MessageBox，一并改到这里。
    /// </summary>
    private string _statusMessage = "";
    public string StatusMessage
    {
        get => _statusMessage;
        set => SetProperty(ref _statusMessage, value);
    }

    private bool _isBusyDiff;
    public bool IsBusyDiff
    {
        get => _isBusyDiff;
        set => SetProperty(ref _isBusyDiff, value);
    }

    /// <summary>详情面板要展示的那一条（原来靠 MessageBox 显示）</summary>
    private SosHistoryItem? _detailItem;
    public SosHistoryItem? DetailItem
    {
        get => _detailItem;
        set
        {
            if (SetProperty(ref _detailItem, value))
                RaisePropertyChanged(nameof(HasDetail));
        }
    }

    public bool HasDetail => _detailItem != null;

    private readonly IDialogService _dialogService;
    private readonly ISosCommandService _sosService;

    /// <summary>能做行级 diff 的纯文本后缀。其余格式（.docx/.xlsx/.pdf…）不走行比较。</summary>
    private static readonly HashSet<string> TextExts = new(StringComparer.OrdinalIgnoreCase)
    {
        "", ".txt", ".md", ".markdown", ".csv", ".log", ".json", ".xml", ".ini", ".cfg",
        ".yaml", ".yml", ".cs", ".py", ".js", ".ts", ".sql", ".html", ".htm",
        ".bat", ".cmd", ".ps1", ".sh", ".java", ".cpp", ".c", ".h", ".xaml", ".config",
    };

    public FileHistoryViewModel(IDialogService dialogService, ISosCommandService sosCommandService)
    {
        _dialogService = dialogService;

        _sosService = sosCommandService;

        CancelCommand = new DelegateCommand(OnCancel);

        DetailsCommand = new DelegateCommand<SosHistoryItem>(item =>
        {
            if (item == null) return;
            DetailItem = item;
            StatusMessage = "";
        });

        // 构造函数
        GetVersionCommand = new DelegateCommand<SosHistoryItem>(item =>
        {
            if (item == null || string.IsNullOrEmpty(item.Version)) return;

            var p = new DialogParameters { { "Action", "Get" }, { "Version", item.Version } };
            RequestClose.Invoke(p, ButtonResult.OK); // 关闭弹窗并传回指令
        });

        // 【核心修复3】：修复方法组转换错误
        DiffCommand = new DelegateCommand<SosHistoryItem>(async item => await ExecuteDiffAsync(item));
    }


    /// <summary>
    /// 取指定版本并与本地比。105 带 Version 头就能取历史版（Revision/Label 会被服务器忽略，
    /// 抓包实测），所以"拉取历史版本"本来就通，缺的是**算差异**这一步。
    ///
    /// 文本格式走 DiffDialog 做行级比对；二进制格式（.docx/.xlsx/.pdf…）不做假 diff ——
    /// 明确告诉用户为什么，再把两个版本各自用系统默认程序打开让他自己看。
    /// 旧实现对所有非 .txt/.md 都是"直接开两个窗口"，连句解释都没有。
    /// </summary>
    private async Task ExecuteDiffAsync(SosHistoryItem historyItem)
    {
        if (historyItem == null || _parentFile == null) return;

        string version = historyItem.Version;
        if (string.IsNullOrWhiteSpace(version))
        {
            StatusMessage = "这一条没有版本号（可能是标签记录），选一个具体版本再比";
            return;
        }

        string tempDir = Path.Combine(Path.GetTempPath(), "SosDiff");
        Directory.CreateDirectory(tempDir);

        IsBusyDiff = true;
        StatusMessage = $"正在取版本 {version} …";
        try
        {
            var res = await _sosService.GetFileAsync(
                _parentFile.ParentPath, _parentFile.FileName, tempDir, version);

            if (!res.Success)
            {
                StatusMessage = $"取版本 {version} 失败：{res.Error}";
                return;
            }

            string remotePath = Path.Combine(tempDir, _parentFile.FileName);
            string localPath = Path.Combine(_sosService.Config.SosWorkDir, _parentFile.FileName);
            string ext = Path.GetExtension(_parentFile.FileName);

            if (TextExts.Contains(ext))
            {
                string left = File.Exists(localPath) ? TextFileReader.Read(localPath) : "";
                var p = new DialogParameters
                {
                    { "LocalContent", left },
                    { "RemoteContent", TextFileReader.Read(remotePath) },
                    { "LeftTitle", File.Exists(localPath) ? $"本地：{_parentFile.FileName}" : "本地：没有这一份" },
                    { "RightTitle", $"服务器：版本 {version}" },
                };
                StatusMessage = "";
                _dialogService.ShowDialog("DiffDialog", p);
            }
            else
            {
                if (File.Exists(localPath))
                    Process.Start(new ProcessStartInfo(localPath) { UseShellExecute = true });
                Process.Start(new ProcessStartInfo(remotePath) { UseShellExecute = true });
                StatusMessage = $"{ext} 是二进制格式，没有可比较的文本行；已分别用系统默认程序打开" +
                                $"本地版和服务器版本 {version}。";
            }
        }
        catch (Exception ex)
        {
            StatusMessage = $"比对失败：{ex.Message}";
        }
        finally
        {
            IsBusyDiff = false;
        }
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

            window.Width = 850;
            window.Height = 500;

            window.MinWidth = 700;
            window.MinHeight = 350;

            window.SizeToContent = SizeToContent.Manual;
            window.ResizeMode = ResizeMode.CanResize;
            window.WindowStartupLocation = WindowStartupLocation.CenterOwner;
        });


        // 【重要】：从参数中获取父文件对象和历史列表
        if (parameters.ContainsKey("ParentFile"))
            _parentFile = parameters.GetValue<SosFileItem>("ParentFile");

        if (parameters.ContainsKey("FileName"))
            Title = $"History of {parameters.GetValue<string>("FileName")}";

        if (parameters.ContainsKey("History"))
        {
            var list = parameters.GetValue<List<SosHistoryItem>>("History");
            HistoryItems = new ObservableCollection<SosHistoryItem>(list);
        }
    }

    private void OnCancel() => RequestClose.Invoke(ButtonResult.OK);
}