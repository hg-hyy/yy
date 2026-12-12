using Prism.Mvvm;
using System.Collections.ObjectModel;

namespace GitModule.ViewModels;

/// <summary>
/// 更改列表的树节点：文件夹节点带子节点，文件节点包裹一个 <see cref="GitFileItemViewModel"/>。
/// 树形渲染（HierarchicalDataTemplate）与折叠状态都在这里，视图只负责显示。
/// </summary>
public sealed class GitChangeNodeViewModel : BindableBase
{
    private bool _isExpanded = true;
    private string _name;
    private string _path;
    private int _fileCount;

    public GitChangeNodeViewModel(string name, string path, GitFileItemViewModel? file = null, bool isRoot = false)
    {
        _name = name;
        _path = path;
        File = file;
        IsRoot = isRoot;
        Children = new ObservableCollection<GitChangeNodeViewModel>();
    }

    /// <summary>文件节点对应的文件项；文件夹节点为 null。</summary>
    public GitFileItemViewModel? File { get; }

    public ObservableCollection<GitChangeNodeViewModel> Children { get; }

    public bool IsFolder => File is null;

    /// <summary>树根（仓库根目录）节点。</summary>
    public bool IsRoot { get; }

    /// <summary>显示名：文件夹为（可能压缩后的）相对路径，文件为文件名。</summary>
    public string Name
    {
        get => _name;
        private set => SetProperty(ref _name, value);
    }

    /// <summary>标识路径：文件夹为相对目录，文件为相对文件路径。</summary>
    public string Path
    {
        get => _path;
        private set => SetProperty(ref _path, value);
    }

    private string _rootPath = string.Empty;

    /// <summary>仓库根路径（由 <see cref="GitViewModel.RebuildTree"/> 统一赋值），用于把相对路径拼成绝对路径。</summary>
    public string RootPath
    {
        get => _rootPath;
        internal set => SetProperty(ref _rootPath, value ?? string.Empty);
    }

    /// <summary>
    /// 行悬浮提示：绝对路径。根节点名称即完整仓库路径；其余节点拼上仓库根
    /// （单子目录链压缩不改变相对路径语义）。行内名称窄时会被省略号截断，提示给全文。
    /// </summary>
    public string ToolTip
    {
        get
        {
            if (IsRoot) return _name;
            if (string.IsNullOrEmpty(_rootPath)) return _path;
            // 类内有同名 Path 属性，必须全限定（成员查找优先于类型名）
            return System.IO.Path.Combine(_rootPath, _path.Replace('/', System.IO.Path.DirectorySeparatorChar));
        }
    }

    /// <summary>该文件夹下的文件总数（递归）。</summary>
    public int FileCount
    {
        get => _fileCount;
        internal set
        {
            if (!SetProperty(ref _fileCount, value)) return;
            RaisePropertyChanged(nameof(CountText));
        }
    }

    /// <summary>文件夹计数文字（根节点不显示）。</summary>
    public string CountText => IsFolder && !IsRoot && _fileCount > 0 ? $"({_fileCount})" : string.Empty;

    /// <summary>展开/折叠状态（点击文件夹行切换）。</summary>
    public bool IsExpanded
    {
        get => _isExpanded;
        set
        {
            if (!SetProperty(ref _isExpanded, value)) return;
            RaisePropertyChanged(nameof(ChevronGlyph));
            RaisePropertyChanged(nameof(FolderGlyph));
        }
    }

    /// <summary>折叠箭头：chevron-down / chevron-right。</summary>
    public string ChevronGlyph => _isExpanded ? "\uEAB4" : "\uEAB6";

    /// <summary>文件夹图标：展开时打开态，折叠时闭合态。</summary>
    public string FolderGlyph
    {
        get
        {
            if (IsRoot)
            {
                // 仓库/存储库图标（仓库）
                return "\uEA98"; 
            }

            // 普通目录图标（文件夹）
            return "\uEA83";
        }
    }

    public bool HasChildren => Children.Count > 0;

    /// <summary>把单子节点文件夹链压缩成一个节点（VS / VS Code 的紧凑目录显示）。</summary>
    internal void MergeChildChain(GitChangeNodeViewModel child)
    {
        Name = _name + "\\" + child._name;
        Path = child._path;
        Children.Clear();
        foreach (var grandChild in child.Children) Children.Add(grandChild);
        RaisePropertyChanged(nameof(HasChildren));
    }

    /// <summary>递归统计文件数。</summary>
    internal int RecomputeFileCount()
    {
        if (!IsFolder) return 1;

        var total = 0;
        foreach (var child in Children) total += child.RecomputeFileCount();
        FileCount = total;
        return total;
    }
}
