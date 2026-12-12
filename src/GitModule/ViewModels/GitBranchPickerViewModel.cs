using System;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Input;
using GitModule.Infrastructure;
using Prism.Commands;
using Prism.Mvvm;

namespace GitModule.ViewModels;

/// <summary>
/// 分支选择弹层（<see cref="Views.GitBranchPickerView"/>）的每实例界面状态。
/// 面板与状态栏复用同一个控件、同一个 <see cref="GitViewModel"/> 单例数据源，
/// 但"弹层是否展开、筛选关键字、本地/远程页签、新建分支输入行"是一次性界面状态：
/// 放在单例上会让两处弹层互相联动（状态栏一点开，左侧面板的弹层跟着展开；
/// 一边的筛选词、新建分支草稿也会串到另一边）。因此这些状态随本实例生灭，
/// 分支数据与切换/新建/分支管理操作仍旧转发给 <see cref="GitViewModel"/> 单例。
/// </summary>
public sealed class GitBranchPickerViewModel : BindableBase, IDisposable
{
    private readonly GitViewModel _git;
    private readonly ObservableCollection<GitBranchEntryViewModel> _filteredBranches = new();
    private bool _attached;

    public GitBranchPickerViewModel(GitViewModel git)
    {
        _git = git;

        TogglePopupCommand = new DelegateCommand(() => IsOpen = !IsOpen);
        ToggleCreateBranchCommand = new DelegateCommand(() => IsCreatingBranch = !IsCreatingBranch);
        ShowLocalBranchesCommand = new DelegateCommand(() => ShowRemoteBranchTab = false, () => ShowRemoteBranchTab);
        ShowRemoteBranchesCommand = new DelegateCommand(() => ShowRemoteBranchTab = true, () => !ShowRemoteBranchTab);
        // 新建分支由单例执行（含失败提示），成功后本实例收起输入行与弹层。
        CreateBranchInlineCommand = new AsyncDelegateCommand(CreateBranchInlineAsync,
            () => !_git.IsBusy && !string.IsNullOrWhiteSpace(NewBranchName));

        Attach();
        RefilterBranches();
    }

    // ───────────────────────── 透传：共享数据与命令 ─────────────────────────

    public ObservableCollection<GitBranchEntryViewModel> LocalBranches => _git.LocalBranches;

    public ObservableCollection<GitBranchEntryViewModel> RemoteBranches => _git.RemoteBranches;

    /// <summary>顶部按钮显示的分支名（跟随单例快照）。</summary>
    public string CurrentBranchDisplay => _git.CurrentBranchDisplay;

    /// <summary>分支管理（在 ContentRegion 打开），由单例执行。</summary>
    public ICommand OpenBranchesCommand => _git.OpenBranchesCommand;

    // ───────────────────────── 每实例：弹层开合 ─────────────────────────

    private bool _isOpen;

    /// <summary>本视图弹层是否展开（Popup.IsOpen TwoWay 绑定）。只影响自己这一处。</summary>
    public bool IsOpen
    {
        get => _isOpen;
        set => SetProperty(ref _isOpen, value);
    }

    public ICommand TogglePopupCommand { get; }

    // ───────────────────────── 每实例：筛选与页签 ─────────────────────────

    private string _branchFilter = string.Empty;

    /// <summary>分支筛选关键字（只过滤本实例的 <see cref="FilteredBranches"/>）。</summary>
    public string BranchFilter
    {
        get => _branchFilter;
        set
        {
            if (!SetProperty(ref _branchFilter, value ?? string.Empty)) return;
            RefilterBranches();
        }
    }

    private bool _showRemoteBranchTab;

    /// <summary>false=本地分支页签，true=远程分支页签。</summary>
    public bool ShowRemoteBranchTab
    {
        get => _showRemoteBranchTab;
        set
        {
            if (!SetProperty(ref _showRemoteBranchTab, value)) return;
            RaisePropertyChanged(nameof(IsLocalTabActive));
            RaisePropertyChanged(nameof(IsRemoteTabActive));
            RefilterBranches();
            ShowLocalBranchesCommand.RaiseCanExecute();
            ShowRemoteBranchesCommand.RaiseCanExecute();
        }
    }

    public bool IsLocalTabActive => !_showRemoteBranchTab;

    public bool IsRemoteTabActive => _showRemoteBranchTab;

    public ICommand ShowLocalBranchesCommand { get; }

    public ICommand ShowRemoteBranchesCommand { get; }

    /// <summary>按当前页签与关键字过滤出的可选项（每实例一份，互不干扰）。</summary>
    public ObservableCollection<GitBranchEntryViewModel> FilteredBranches => _filteredBranches;

    public bool HasFilteredBranches => _filteredBranches.Count > 0;

    // ───────────────────────── 每实例：新建分支输入行 ─────────────────────────

    private bool _isCreatingBranch;

    /// <summary>是否展开"新建分支"输入行。</summary>
    public bool IsCreatingBranch
    {
        get => _isCreatingBranch;
        set => SetProperty(ref _isCreatingBranch, value);
    }

    private string _newBranchName = string.Empty;

    /// <summary>新建分支名草稿。</summary>
    public string NewBranchName
    {
        get => _newBranchName;
        set
        {
            if (!SetProperty(ref _newBranchName, value ?? string.Empty)) return;
            CreateBranchInlineCommand.RaiseCanExecute();
        }
    }

    public ICommand ToggleCreateBranchCommand { get; }

    public ICommand CreateBranchInlineCommand { get; }

    // ───────────────────────── 内部 ─────────────────────────

    /// <summary>按当前页签与关键字重建可选项。源列表变化（开仓库/切分支/刷新）或本实例状态变化时调用。</summary>
    private void RefilterBranches()
    {
        var source = _showRemoteBranchTab ? _git.RemoteBranches : _git.LocalBranches;
        var keyword = _branchFilter.Trim();

        _filteredBranches.Clear();
        foreach (var entry in source)
        {
            if (keyword.Length > 0 && entry.Name.IndexOf(keyword, StringComparison.OrdinalIgnoreCase) < 0) continue;
            _filteredBranches.Add(entry);
        }

        RaisePropertyChanged(nameof(HasFilteredBranches));
    }

    /// <summary>弹层内直接新建分支（基于当前 HEAD），成功后立即切换过去；仅成功才收起本实例的输入行与弹层。</summary>
    private async Task CreateBranchInlineAsync()
    {
        var created = await _git.CreateBranchInlineAsync(NewBranchName).ConfigureAwait(true);
        if (!created) return;

        NewBranchName = string.Empty;
        IsCreatingBranch = false;
        IsOpen = false;
    }

    /// <summary>
    /// 单例上发生了分支操作（选中分支、新建分支）：无论动作来自哪一处弹层，
    /// 所有已展开的弹层都应收起。这里只收起自己这一处。
    /// </summary>
    private void OnBranchPopupCloseRequested(object? sender, EventArgs e) => IsOpen = false;

    private void OnSourceBranchesChanged(object? sender, NotifyCollectionChangedEventArgs e) => RefilterBranches();

    private void OnGitPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(GitViewModel.CurrentBranchDisplay))
        {
            RaisePropertyChanged(nameof(CurrentBranchDisplay));
        }
        else if (e.PropertyName == nameof(GitViewModel.IsBusy))
        {
            CreateBranchInlineCommand.RaiseCanExecute();
        }
    }

    /// <summary>订阅单例与共享集合（幂等）。构造时即附加，视图 Loaded 时再附加一次也无副作用。</summary>
    public void Attach()
    {
        if (_attached) return;
        _attached = true;

        _git.LocalBranches.CollectionChanged += OnSourceBranchesChanged;
        _git.RemoteBranches.CollectionChanged += OnSourceBranchesChanged;
        _git.BranchPopupCloseRequested += OnBranchPopupCloseRequested;
        _git.PropertyChanged += OnGitPropertyChanged;
    }

    /// <summary>
    /// 退订（幂等）。GitViewModel 是单例，C# 事件是强引用：
    /// 视图卸载时必须退订，否则本实例会一直挂在单例上无法回收（见仓库铁律 12）。
    /// </summary>
    public void Detach()
    {
        if (!_attached) return;
        _attached = false;

        _git.LocalBranches.CollectionChanged -= OnSourceBranchesChanged;
        _git.RemoteBranches.CollectionChanged -= OnSourceBranchesChanged;
        _git.BranchPopupCloseRequested -= OnBranchPopupCloseRequested;
        _git.PropertyChanged -= OnGitPropertyChanged;
    }

    public void Dispose() => Detach();
}
