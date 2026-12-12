using Core.Interfaces;
using Core.Models;
using Shared.Services;
using Core.Services;
using System.Collections;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Data;

namespace SoSModule.ViewModels;

public class UploadFileViewModel : BindableBase, IDialogAware
{
    public string Title => "添加文件";

    private readonly ISosCommandService _sosService;

    private string _selectedDrive;

    private LocalFolderNode _selectedFolder;

    private ICollectionView _fileListView;

    private string _currentBrowsingPath = ""; // 当前左侧树选中的路径

    public string TargetProjectPath { get; set; } // 目标 SOS 路径
    public ObservableCollection<string> Drives { get; } = new(); // 驱动器列表
    public ObservableCollection<LocalFolderNode> LocalTree { get; } = new(); // 本地树
    public ObservableCollection<FileInfo> AvailableFiles { get; } = new(); // 当前目录下的文件
    public ObservableCollection<FileInfo> SelectedFiles { get; } = new(); // 待上传列表

    public ObservableCollection<string> Types { get; } = new() { "所有文件", ".pptx", ".ppt", ".docx", ".doc", ".xlsx", ".xls", ".txt", ".pdf", ".vsd", ".md", ".jpg", ".png" };

    // 1. 过滤属性
    private string _filterText = "";
    public string FilterText { get => _filterText; set { if (SetProperty(ref _filterText, value)) _fileListView?.Refresh(); } }

    private string _selectedType = "所有文件";
    public string SelectedType { get => _selectedType; set { if (SetProperty(ref _selectedType, value)) _fileListView?.Refresh(); } }



    private bool _isBusy;
    public bool IsBusy { get => _isBusy; set => SetProperty(ref _isBusy, value); }

    public string SelectedDrive
    {
        get => _selectedDrive;
        set { if (SetProperty(ref _selectedDrive, value)) LoadDriveRoot(value); }
    }

    // 1. 【核心修复】：删除 SelectedProject，只保留 SelectedFolder
    public LocalFolderNode SelectedFolder
    {
        get => _selectedFolder;
        set
        {
            if (SetProperty(ref _selectedFolder, value) && value != null)
            {
                _currentBrowsingPath = value.FullPath; // 记录当前路径用于互斥逻辑
                LoadLocalFiles(value.FullPath);
            }
        }
    }

    public DelegateCommand<IList> AddFileCommand { get; }
    public DelegateCommand<IList> RemoveFileCommand { get; }

    public DelegateCommand SaveCommand { get; }

    public DelegateCommand CancelCommand { get; }

    public UploadFileViewModel(ISosCommandService sosService)
    {
        _sosService = sosService;

        _fileListView = CollectionViewSource.GetDefaultView(AvailableFiles);
        _fileListView.Filter = OnFileFilter;

        // 获取所有本地驱动器
        var allDrives = DriveInfo.GetDrives().Where(d => d.IsReady).Select(d => d.Name);
        foreach (var d in allDrives) Drives.Add(d);

        SelectedDrive = Drives.FirstOrDefault(d => d.Contains("D")) ?? Drives.FirstOrDefault();

        CancelCommand = new DelegateCommand(OnCancel);

        // 修改添加逻辑
        AddFileCommand = new DelegateCommand<IList>(items =>
        {
            if (items == null) return;
            var list = items.Cast<FileInfo>().ToList();
            foreach (var item in list)
            {
                SelectedFiles.Add(item);
                AvailableFiles.Remove(item); // 从左侧移除
            }
        });

        // 修改移除逻辑
        RemoveFileCommand = new DelegateCommand<IList>(items =>
        {
            if (items == null) return;
            var list = items.Cast<FileInfo>().ToList();
            foreach (var item in list)
            {
                SelectedFiles.Remove(item);
                // 【核心互斥】：只有当移除的文件属于当前正在浏览的目录时，才加回左侧
                if (item.DirectoryName == _currentBrowsingPath)
                {
                    AvailableFiles.Add(item);
                }
            }
        });

        SaveCommand = new DelegateCommand(OnSave);
    }

    private void LoadDriveRoot(string drivePath)
    {
        LocalTree.Clear();
        var root = new LocalFolderNode { Name = drivePath, FullPath = drivePath };
        root.OnExpanded = n => LoadSubFolders(n);
        root.AddPlaceholder();
        LocalTree.Add(root);
        root.IsExpanded = true;
    }

    private void LoadSubFolders(LocalFolderNode parent)
    {
        if (parent.Children.Count == 1 && parent.Children[0].Name == "加载中...")
        {
            parent.Children.Clear();
            try
            {
                var dirs = Directory.GetDirectories(parent.FullPath);
                foreach (var dir in dirs)
                {
                    var name = Path.GetFileName(dir);
                    if (string.IsNullOrEmpty(name)) continue;

                    var node = new LocalFolderNode { Name = name, FullPath = dir };
                    node.OnExpanded = n => LoadSubFolders(n);
                    node.AddPlaceholder();
                    parent.Children.Add(node);
                }
            }
            catch { /* 处理权限拒绝 */ }
        }
    }

    private void LoadLocalFiles(string path)
    {
        AvailableFiles.Clear();
        try
        {
            var files = new DirectoryInfo(path).GetFiles();
            foreach (var f in files)
            {
                // 如果文件不在右侧，则显示在左侧
                if (!SelectedFiles.Any(s => s.FullName == f.FullName))
                    AvailableFiles.Add(f);
            }
        }
        catch { }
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

        // 默认加载驱动器
        LoadDriveRoot(SelectedDrive);
    }


    private async void OnSave()
    {
        if (SelectedFiles.Count == 0) return;

        // 弹出注释输入框 (复用之前的逻辑或直接在此弹窗加个 TextBox)
        string comment = Microsoft.VisualBasic.Interaction.InputBox("请输入批量上传的签入注释:", "签入注释", "Initial upload");

        IsBusy = true;
        int successCount = 0;

        foreach (var file in SelectedFiles)
        {
            // 调用服务执行 AddFile
            var res = await _sosService.AddFileAsync(TargetProjectPath, file.FullName, log: comment);
            if (res.Success) successCount++;

            LogService.Instance.AddLog("Upload", $"文件 [{file.Name}] 正在上传...", "info");
        }

        IsBusy = false;

        // 任务结束，返回 OK
        RequestClose.Invoke(ButtonResult.OK);
    }

    // 过滤逻辑：类型 + 文件名
    // 2. 【核心修复】：修正过滤逻辑，改为检查 FileInfo
    private bool OnFileFilter(object obj)
    {
        if (obj is FileInfo file)
        {
            // 名字过滤
            bool nameMatch = string.IsNullOrEmpty(FilterText) ||
                             file.Name.Contains(FilterText, StringComparison.OrdinalIgnoreCase);

            // 类型过滤
            bool typeMatch = SelectedType == "所有文件" ||
                             file.Extension.Equals(SelectedType, StringComparison.OrdinalIgnoreCase);

            return nameMatch && typeMatch;
        }
        return false;
    }


    public DialogCloseListener RequestClose { get; }
    public bool CanCloseDialog() => true;
    public void OnDialogClosed() { }
    private void OnCancel() => RequestClose.Invoke(ButtonResult.Cancel);
}
