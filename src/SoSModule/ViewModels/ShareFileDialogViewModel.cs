using Core.Enums;
using Core.Interfaces;
using Core.Models;
using Shared.Services;
using Core.Services;
using System.Collections;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Windows;
using System.Windows.Data;
using Tools.Services;

namespace SoSModule.ViewModels;

public class ShareFileDialogViewModel : BindableBase, IDialogAware
{
    public string Title => "共享文件(Share)";

    private readonly ISosCommandService _sosService;

    private ICollectionView _fileListView;

    private string _currentBrowsingPath = ""; // 当前左侧树选中的路径
    public string TargetProjectPath { get; set; } // 接收从主界面传来的目标路径

    public ObservableCollection<SosProjectNode> ProjectTree { get; } = new();
    public ObservableCollection<string> Types { get; } = new() { "所有文件", ".pptx", ".ppt", ".docx", ".doc", ".xlsx", ".xls", ".txt", ".pdf", ".vsd", ".md", ".jpg", ".png" };
    public ObservableCollection<SosFileItem> FileList { get; } = new();
    public ObservableCollection<SosFileItem> SelectedFilesToShare { get; } = new();
    public SosFileItem SelectedFileInList { get; set; }

    // 1. 过滤属性
    private string _filterText = "";
    public string FilterText { get => _filterText; set { if (SetProperty(ref _filterText, value)) _fileListView?.Refresh(); } }

    private string _selectedType = "所有文件";
    public string SelectedType { get => _selectedType; set { if (SetProperty(ref _selectedType, value)) _fileListView?.Refresh(); } }

    private bool _isBusy;
    public bool IsBusy { get => _isBusy; set => SetProperty(ref _isBusy, value); }

    // 当用户在弹窗的树中选择项目时，加载该项目下的文件
    private SosProjectNode _selectedProject;
    public SosProjectNode SelectedProject
    {
        get => _selectedProject;
        set
        {
            if (SetProperty(ref _selectedProject, value) && value != null)
            {
                _ = LoadFileListInDialogAsync(value.FullPath);
            }
        }
    }


    public DelegateCommand<IList> AddFileCommand { get; }
    public DelegateCommand<IList> RemoveFileCommand { get; }

    public DelegateCommand SaveCommand { get; }
    public DelegateCommand CancelCommand { get; }

    public ShareFileDialogViewModel(ISosCommandService sosService)
    {
        _sosService = sosService;


        _fileListView = CollectionViewSource.GetDefaultView(FileList);

        _fileListView.Filter = OnFileFilter;

        CancelCommand = new DelegateCommand(OnCancel);

        // 修改添加逻辑
        AddFileCommand = new DelegateCommand<IList>(items =>
        {
            if (items == null) return;
            var list = items.Cast<SosFileItem>().ToList();
            foreach (var item in list)
            {
                SelectedFilesToShare.Add(item);
                FileList.Remove(item); // 从左侧移除
            }
        });

        // 修改移除逻辑
        RemoveFileCommand = new DelegateCommand<IList>(items =>
        {
            if (items == null) return;
            var list = items.Cast<SosFileItem>().ToList();
            foreach (var item in list)
            {
                SelectedFilesToShare.Remove(item);
                // 【核心互斥】：只有当移除的文件属于当前正在浏览的目录时，才加回左侧
                if (item.ParentPath == _currentBrowsingPath)
                {
                    FileList.Add(item);
                }
            }
        });

        SaveCommand = new DelegateCommand(OnSave);

    }

    // 过滤逻辑：类型 + 文件名
    private bool OnFileFilter(object obj)
    {
        if (obj is SosFileItem file)
        {
            // 名字过滤
            bool nameMatch = string.IsNullOrEmpty(FilterText) || file.FileName.Contains(FilterText, StringComparison.OrdinalIgnoreCase);

            // 类型过滤
            bool typeMatch = SelectedType == "所有文件" || file.FileName.EndsWith(SelectedType, StringComparison.OrdinalIgnoreCase);

            return nameMatch && typeMatch;
        }
        return false;
    }

    // 修改加载文件逻辑：加入去重判断
    private async Task LoadFileListInDialogAsync(string projectPath)
    {
        _currentBrowsingPath = projectPath;
        FileList.Clear();
        IsBusy = true;

        var result = await _sosService.GetFileListAsync(projectPath);
        if (result.Success)
        {
            var allFiles = ParseFileList(result);
            foreach (var file in allFiles)
            {
                file.ParentPath = projectPath;

                // 【核心互斥】：如果该文件已经在右侧已选列表中，则不显示在左侧
                bool alreadySelected = SelectedFilesToShare.Any(f => f.FileName == file.FileName && f.ParentPath == file.ParentPath);
                if (!alreadySelected)
                {
                    FileList.Add(file);
                }
            }
        }
        IsBusy = false;
    }
    private void OnSave()
    {
        // 如果用户没选，可以给一个空列表而不是 null，或者直接不执行 Invoke
        if (SelectedFilesToShare == null)
        {
            RequestClose.Invoke(ButtonResult.Cancel);
            return;
        }

        var p = new DialogParameters();
        // 确保 Key 的名称 "Files" 与主 VM 读取时的名称完全一致
        p.Add("Files", SelectedFilesToShare.ToList());

        RequestClose.Invoke(p, ButtonResult.OK);
    }

    // 1. 初始化加载根目录
    private async Task LoadRootAsync()
    {
        IsBusy = true;
        ProjectTree.Clear();

        var rootNode = new SosProjectNode
        {
            Name = "$/",
            FullPath = "$/",
            Level = 0
        };
        // 绑定展开事件
        rootNode.OnExpanded = async (n) => await ExpandNodeInDialogAsync(n);
        rootNode.Children.Add(new SosProjectNode { Name = "加载中..." });

        ProjectTree.Add(rootNode);
        rootNode.IsExpanded = true; // 自动展开根目录
        IsBusy = false;
    }

    // 2. 节点展开逻辑 (懒加载)
    private async Task ExpandNodeInDialogAsync(SosProjectNode node)
    {
        if (node.Children.Count == 1 && node.Children[0].Name == "加载中...")
        {
            node.IsLoading = true;
            try
            {
                var result = await _sosService.GetProjectTreeAsync(node.FullPath);

                // 只有成功了才清空并添加，否则保留“加载中”允许重试
                if (result.Success)
                {
                    node.Children.Clear();

                    var children = ParseProjectTree(result, node.FullPath, node.Level);

                    if (children.Count > 0)
                    {
                        foreach (var child in children)
                            node.Children.Add(child);
                    }
                    else
                    {
                        // 如果没解析到子文件夹，说明是叶子节点，清空即可
                        LogService.Instance.AddLog("SosViewView", $"路径 [ {node.FullPath} ] 下没有文件夹", "notice");

                    }

                    // 移除占位符并标记已加载
                    node.MarkChildrenLoaded();
                }
                else
                {
                    // 如果服务器返回 401 或其他错误
                    LogService.Instance.AddLog("SosViewView", $"加载失败: {result.Error}", "warning");

                }
            }
            catch (Exception ex)
            {
                LogService.Instance.AddLog("SosViewView", $"展开节点异常: {ex.Message}", "error");

            }
            finally
            {
                node.IsLoading = false;
            }
        }
    }

    // 3. 加载选定目录的文件列表
    /// <summary>
    /// 目录树：直接取协议层解析好的行（Parent 已是完整路径），不再看缩进文本。
    /// </summary>
    private List<SosProjectNode> ParseProjectTree(SosCommandResult res, string parentPath, int parentLevel)
    {
        var children = new List<SosProjectNode>();
        var rows = res?.DataAs<List<SosTreeNode>>();
        if (rows == null) return children;

        string parentKey = parentPath.TrimEnd('/');
        string prefix = parentPath.EndsWith("/") ? parentPath : parentPath + "/";

        foreach (var row in rows)
        {
            if (string.IsNullOrEmpty(row.Name)) continue;
            if (!string.Equals(row.Parent.TrimEnd('/'), parentKey, StringComparison.OrdinalIgnoreCase))
                continue;

            var newNode = new SosProjectNode
            {
                Name = row.Name,
                FullPath = prefix + row.Name,
                Level = parentLevel + 1
            };
            newNode.OnExpanded = async (n) => await ExpandNodeInDialogAsync(n);
            newNode.Children.Add(new SosProjectNode { Name = "加载中..." });
            children.Add(newNode);
        }
        return children.OrderBy(n => n.Name).ToList();
    }

    /// <summary>
    /// 文件清单：直接取协议层解析好的行，不再靠「下一行是不是数字」猜边界。
    /// </summary>
    private List<SosFileItem> ParseFileList(SosCommandResult res)
    {
        var files = new List<SosFileItem>();
        var rows = res?.DataAs<List<SosFileRow>>();
        if (rows == null) return files;

        string currentLoginUser = _sosService.Config.Name;

        foreach (var row in rows)
        {
            var file = new SosFileItem
            {
                FileName = row.Name,
                Version = row.Version,
                CheckInDate = DateTime.TryParse(row.Date, out DateTime dt)
                    ? dt.ToString("yyyy/MM/dd HH:mm:ss")
                    : row.Date
            };

            if (!string.IsNullOrEmpty(row.LockedBy))
            {
                file.LockedBy = row.LockedBy;
                file.Status = string.Equals(row.LockedBy, currentLoginUser, StringComparison.OrdinalIgnoreCase)
                    ? SosFileStatus.CheckedOut
                    : SosFileStatus.CheckByOther;
            }
            else
            {
                file.LockedBy = "";
                file.Status = SosFileStatus.Normal;
            }

            files.Add(file);
        }
        return files;
    }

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
            window.Height = 600;

            window.MinWidth = 700;
            window.MinHeight = 600;

            window.SizeToContent = SizeToContent.Manual;
            window.ResizeMode = ResizeMode.CanResize;
            window.WindowStartupLocation = WindowStartupLocation.CenterOwner;
        });

        if (parameters.ContainsKey("TargetProject"))
            TargetProjectPath = parameters.GetValue<string>("TargetProject");

        // 弹窗打开后立即加载树
        _ = LoadRootAsync();
    }

    public DialogCloseListener RequestClose { get; }
    public bool CanCloseDialog() => true;
    public void OnDialogClosed() { }
    private void OnCancel() => RequestClose.Invoke(ButtonResult.Cancel);


}
