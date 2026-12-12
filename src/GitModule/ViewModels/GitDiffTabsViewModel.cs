using GitModule.Events;
using GitModule.Infrastructure;
using GitModule.Models;
using GitModule.Services;
using GitModule.Views;
using Prism.Commands;
using Prism.Events;
using Prism.Mvvm;
using Prism.Navigation.Regions;
using System;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace GitModule.ViewModels;

/// <summary>
/// 差异视图（多标签页）：每个文件一个标签，重复打开同一比较自动复用已有标签。
/// 只保留一个 Monaco 宿主（GitDiffView），切换标签时把该标签的内容推送过去——
/// 避免每个标签一个 WebView2 造成内存与初始化开销。
/// +/− 行数由 Monaco 计算后回传（GitDiffView.StatsReady），保证与实际渲染一致。
/// </summary>
public sealed class GitDiffTabsViewModel : BindableBase, INavigationAware, IDisposable
{
    private readonly IGitDiffService _diff;
    private readonly IGitService _git;
    private readonly IGitDialogService _dialogs;
    private readonly IUiDispatcher _ui;
    private readonly IRegionManager _regionManager;
    private readonly IEventAggregator _events;
    private readonly SubscriptionToken _openDiffToken;
    private readonly SubscriptionToken _snapshotToken;

    /// <summary>视图桥接的弱引用：视图卸载后不阻止 GC，也不会再向已销毁的 WebView2 推内容。</summary>
    private readonly WeakReference<IGitDiffView> _view = new(null!);

    private GitDiffTabViewModel? _selectedTab;
    private bool _isNavigating;

    public GitDiffTabsViewModel(
        IGitDiffService diff,
        IGitService git,
        IGitDialogService dialogs,
        IUiDispatcher ui,
        IRegionManager regionManager,
        IEventAggregator events)
    {
        _diff = diff;
        _git = git;
        _dialogs = dialogs;
        _ui = ui;
        _regionManager = regionManager;
        _events = events;

        Tabs = new ObservableCollection<GitDiffTabViewModel>();

        CloseTabCommand = new DelegateCommand<GitDiffTabViewModel>(CloseTab);
        CloseOthersCommand = new DelegateCommand<GitDiffTabViewModel>(CloseOthers);
        CloseAllCommand = new DelegateCommand(CloseAll, () => Tabs.Count > 0);

        // 差异导航与文件级操作（工具栏）
        PreviousChangeCommand = new DelegateCommand(() => NavigateChange(-1), () => HasSelection);
        NextChangeCommand = new DelegateCommand(() => NavigateChange(+1), () => HasSelection);
        StageFileCommand = new DelegateCommand(() => _ = StageSelectedAsync(), () => _selectedTab?.CanStage == true);
        DiscardFileCommand = new DelegateCommand(() => _ = DiscardSelectedAsync(), () => _selectedTab?.CanDiscard == true);

        _openDiffToken = events.GetEvent<GitOpenDiffRequestedEvent>()
            .Subscribe(OnOpenDiffRequested, ThreadOption.PublisherThread);

        // 仓库关闭/切换：关掉所有标签，不残留前一个仓库的 Diff。
        _snapshotToken = events.GetEvent<GitIndicatorChangedEvent>()
            .Subscribe(info =>
            {
                if (!info.HasRepository) _ui.Post(CloseAll);
                else _ui.Post(UpdateFileActions);
            }, ThreadOption.PublisherThread);
    }

    // ───────────────────────── 绑定状态 ─────────────────────────

    public ObservableCollection<GitDiffTabViewModel> Tabs { get; }

    public GitDiffTabViewModel? SelectedTab
    {
        get => _selectedTab;
        set
        {
            if (!SetProperty(ref _selectedTab, value)) return;

            foreach (var tab in Tabs) tab.IsActive = ReferenceEquals(tab, value);
            RaisePropertyChanged(nameof(HasSelection));
            RaisePropertyChanged(nameof(SelectedTitle));
            UpdateFileActions();
            PushSelected();
        }
    }

    public bool HasSelection => _selectedTab is not null;

    public bool IsEmpty => Tabs.Count == 0;

    public DelegateCommand<GitDiffTabViewModel> CloseTabCommand { get; }
    public DelegateCommand<GitDiffTabViewModel> CloseOthersCommand { get; }
    public DelegateCommand CloseAllCommand { get; }
    public DelegateCommand PreviousChangeCommand { get; }
    public DelegateCommand NextChangeCommand { get; }
    public DelegateCommand StageFileCommand { get; }
    public DelegateCommand DiscardFileCommand { get; }

    /// <summary>当前标签标题（含文件名 / 侧别 / 状态字母），信息条使用。</summary>
    public string SelectedTitle => _selectedTab is null
        ? string.Empty
        : $"{_selectedTab.FileName}  ({_selectedTab.SideText})";

    // ───────────────────────── 视图桥接 ─────────────────────────

    internal void AttachView(IGitDiffView view)
    {
        _view.SetTarget(view);
        view.StatsReady -= OnStatsReady;
        view.StatsReady += OnStatsReady;

        _ui.Post(() => PushSelected());
    }

    /// <summary>Monaco 算完差异回传 +/−：记到当前显示的标签上。</summary>
    private void OnStatsReady(object? sender, GitDiffStatsEventArgs e)
    {
        var tab = _selectedTab;
        if (tab is null || tab.IsLoading) return;
        tab.SetStats(e.AddedLines, e.RemovedLines);
    }

    // ───────────────────────── 打开 ─────────────────────────

    private void OnOpenDiffRequested(GitOpenDiffArgs args)
    {
        if (_git.CurrentSessionId is null)
        {
            _ui.Post(() =>
            {
                _view.TryGetTarget(out var view);
                view?.ShowNotice("无法显示差异", "尚未打开 Git 仓库。");
            });
            return;
        }

        // 先导航到标签页视图（只导航一次），再创建/激活标签。
        if (_isNavigating)
        {
            _ = OpenOrActivateAsync(args);
            return;
        }

        _isNavigating = true;
        _regionManager.RequestNavigate("ContentRegion", GitViewNames.GitDiff, r =>
        {
            _isNavigating = false;
            if (r.Exception != null || r.Success != true) return;
            _ = OpenOrActivateAsync(args);
        });
    }

    private async Task OpenOrActivateAsync(GitOpenDiffArgs args)
    {
        var key = GitDiffTabViewModel.BuildKey(args);

        var existing = Tabs.FirstOrDefault(t => t.Key == key);
        if (existing is not null)
        {
            _ui.Post(() => SelectedTab = existing);
            return;
        }

        var request = BuildRequest(args);
        var tab = new GitDiffTabViewModel(this, args, request);

        _ui.Post(() =>
        {
            Tabs.Add(tab);
            RaisePropertyChanged(nameof(IsEmpty));
            CloseAllCommand.RaiseCanExecuteChanged();
            SelectedTab = tab;
        });

        await LoadTabAsync(tab, request).ConfigureAwait(true);
    }

    private async Task LoadTabAsync(GitDiffTabViewModel tab, GitDiffRequest request)
    {
        _ui.Post(() => tab.IsLoading = true);

        try
        {
            var result = await _diff.GetDiffAsync(request).ConfigureAwait(true);
            if (tab.IsClosed) return;   // 标签已关闭：读取不取消（避免服务层抛 OCE），结果丢弃

            _ui.Post(() =>
            {
                tab.IsLoading = false;

                if (!result.Succeeded)
                {
                    if (result.ErrorKind == GitErrorKind.StaleSession)
                    {
                        CloseTab(tab);
                        return;
                    }
                    tab.SetError(result.Message);
                    if (ReferenceEquals(SelectedTab, tab)) PushSelected();
                    return;
                }

                var diff = result.Value!;
                if (diff.HasError)
                {
                    tab.SetError(diff.ErrorMessage!);
                }
                else if (!diff.CanRenderTextDiff)
                {
                    tab.SetNotice(diff.Notice ?? "无法显示该文件的差异。");
                }
                else if (string.Equals(diff.Left.Content, diff.Right.Content, StringComparison.Ordinal))
                {
                    // 暂存/撤销后两侧可能已一致：明确提示，而不是显示一个空的编辑器。
                    tab.SetNotice("该文件当前没有差异。");
                }
                else
                {
                    tab.SetContent(new GitDiffContent(
                        diff.Request,
                        diff.Left.Content,
                        diff.Right.Content,
                        diff.Language,
                        diff.LeftLabel,
                        diff.RightLabel,
                        Inline: false));
                }

                UpdateFileActions();
                if (ReferenceEquals(SelectedTab, tab)) PushSelected();
            });
        }
        catch (OperationCanceledException)
        {
            // 标签已关闭或页面已销毁：静默结束，不显示错误
            _ui.Post(() => tab.IsLoading = false);
        }
        catch (Exception ex)
        {
            _ui.Post(() =>
            {
                tab.IsLoading = false;
                tab.SetError($"读取差异时发生未预期的错误：{ex.Message}");
                if (ReferenceEquals(SelectedTab, tab)) PushSelected();
            });
        }
    }

    // ───────────────────────── 差异导航与文件级操作 ─────────────────────────

    /// <summary>跳到上一处 / 下一处差异（由 Monaco 执行滚动与选中）。</summary>
    private void NavigateChange(int direction)
    {
        if (_selectedTab is null) return;
        if (!_view.TryGetTarget(out var view)) return;
        view.NavigateChange(direction);
    }

    /// <summary>全部暂存：把当前标签对应的文件整体暂存，然后重读该标签的差异。</summary>
    private async Task StageSelectedAsync()
    {
        var tab = _selectedTab;
        if (tab is null || !tab.CanStage) return;

        try
        {
            var result = await _git.StageAsync(new[] { tab.FullPath }).ConfigureAwait(true);
            if (!result.Succeeded && result.ErrorKind != GitErrorKind.StaleSession)
            {
                tab.SetError(result.Message);
                if (ReferenceEquals(SelectedTab, tab)) PushSelected();
                return;
            }

            await ReloadTabAsync(tab).ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            tab.SetError($"暂存失败：{ex.Message}");
            if (ReferenceEquals(SelectedTab, tab)) PushSelected();
        }
    }

    /// <summary>全部撤销：丢弃该文件的未暂存更改（不可逆，先确认），然后重读差异。</summary>
    private async Task DiscardSelectedAsync()
    {
        var tab = _selectedTab;
        if (tab is null || !tab.CanDiscard) return;

        var message = $"将丢弃“{tab.FileName}”的全部未暂存更改，恢复到暂存区版本。\n新增的未跟踪文件会被删除。此操作无法撤销。";
        if (!_dialogs.Confirm(message, "撤销全部更改")) return;

        try
        {
            var result = await _git.DiscardAsync(new[] { tab.FullPath }).ConfigureAwait(true);
            if (!result.Succeeded && result.ErrorKind != GitErrorKind.StaleSession)
            {
                tab.SetError(result.Message);
                if (ReferenceEquals(SelectedTab, tab)) PushSelected();
                return;
            }

            await ReloadTabAsync(tab).ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            tab.SetError($"撤销失败：{ex.Message}");
            if (ReferenceEquals(SelectedTab, tab)) PushSelected();
        }
    }

    /// <summary>重读单个标签的差异（暂存/撤销后内容已变）。</summary>
    private async Task ReloadTabAsync(GitDiffTabViewModel tab)
    {
        tab.ClearStats();
        await LoadTabAsync(tab, tab.Request).ConfigureAwait(true);
        if (ReferenceEquals(SelectedTab, tab)) PushSelected();
    }

    /// <summary>按当前快照刷新"全部暂存/全部撤销"的可用性。</summary>
    private void UpdateFileActions()
    {
        var snapshot = _git.CurrentSnapshot;
        foreach (var tab in Tabs)
        {
            tab.IsHistorical = tab.Request.Mode == GitDiffMode.CommitToCommit;

            var change = snapshot?.Changes.FirstOrDefault(c =>
                string.Equals(c.Path, tab.FullPath, StringComparison.OrdinalIgnoreCase));
            tab.CanStage = !tab.IsHistorical && change?.HasUnstagedChange == true;
            tab.CanDiscard = !tab.IsHistorical && change?.HasUnstagedChange == true;
        }

        StageFileCommand.RaiseCanExecute();
        DiscardFileCommand.RaiseCanExecute();
        PreviousChangeCommand.RaiseCanExecute();
        NextChangeCommand.RaiseCanExecute();
    }

    // ───────────────────────── 关闭 ─────────────────────────

    internal void CloseTab(GitDiffTabViewModel? tab)
    {
        if (tab is null) return;

        var index = Tabs.IndexOf(tab);
        if (index < 0) return;

        var wasSelected = ReferenceEquals(tab, _selectedTab);
        tab.MarkClosed();   // 标记关闭：在途读取稍后跑完，结果直接丢弃
        Tabs.Remove(tab);

        if (wasSelected)
        {
            // 选中相邻标签（优先右侧，其次左侧），全关则清空视图。
            SelectedTab = Tabs.Count == 0 ? null : Tabs[Math.Min(index, Tabs.Count - 1)];
        }

        RaisePropertyChanged(nameof(IsEmpty));
        CloseAllCommand.RaiseCanExecuteChanged();
        if (Tabs.Count == 0) PushSelected();
    }

    internal void CloseOthers(GitDiffTabViewModel? tab)
    {
        var keep = tab ?? _selectedTab;
        if (keep is null) return;

        foreach (var other in Tabs.Where(t => !ReferenceEquals(t, keep)).ToList())
        {
            other.MarkClosed();
            Tabs.Remove(other);
        }

        SelectedTab = keep;
        RaisePropertyChanged(nameof(IsEmpty));
        CloseAllCommand.RaiseCanExecuteChanged();
    }

    internal void CloseAll()
    {
        if (Tabs.Count == 0) return;

        foreach (var tab in Tabs) tab.MarkClosed();
        Tabs.Clear();
        SelectedTab = null;
        RaisePropertyChanged(nameof(IsEmpty));
        CloseAllCommand.RaiseCanExecuteChanged();
        PushSelected();
    }

    // ───────────────────────── 推送 ─────────────────────────

    /// <summary>把当前选中标签的内容推给 Monaco 宿主。</summary>
    private void PushSelected()
    {
        if (!_view.TryGetTarget(out var view)) return;

        var tab = _selectedTab;
        if (tab is null)
        {
            view.ShowDiff(null);
            return;
        }

        if (tab.IsLoading)
        {
            view.ShowDiff(null);
            return;
        }

        if (tab.ErrorMessage is not null)
        {
            view.ShowNotice("无法读取差异", tab.ErrorMessage);
            return;
        }

        if (tab.Notice is not null)
        {
            view.ShowNotice("无法显示差异", tab.Notice);
            return;
        }

        if (tab.Content is null)
        {
            view.ShowDiff(null);
            return;
        }

        view.ShowDiff(tab.Content);
    }

    // ───────────────────────── 导航 ─────────────────────────

    public bool IsNavigationTarget(NavigationContext navigationContext) => true;

    public void OnNavigatedFrom(NavigationContext navigationContext)
    {
    }

    public void OnNavigatedTo(NavigationContext navigationContext)
    {
        // 标签状态由本 VM 持有；重新导航回来时补推一次，保证 WebView2 重建后仍有内容。
        PushSelected();
    }

    // ───────────────────────── 纯函数 ─────────────────────────

    private static GitDiffRequest BuildRequest(GitOpenDiffArgs args)
    {
        if (!string.IsNullOrEmpty(args.FromSha) || !string.IsNullOrEmpty(args.ToSha))
        {
            if (string.IsNullOrEmpty(args.ToSha))
                throw new GitOperationException(GitErrorKind.InvalidArgument, "历史比较缺少目标提交。");
            return GitDiffRequest.BetweenCommits(args.Path, args.FromSha, args.ToSha, args.OldPath);
        }

        return args.Side switch
        {
            GitFileSide.Staged => GitDiffRequest.Staged(args.Path, args.OldPath),
            GitFileSide.Unstaged => GitDiffRequest.Unstaged(args.Path, args.OldPath),
            // 冲突文件：HEAD 对工作区（工作区里含冲突标记），不冒充普通双版本 Diff。
            _ => GitDiffRequest.HeadToWorktree(args.Path, args.OldPath)
        };
    }

    public void Dispose()
    {
        _events.GetEvent<GitOpenDiffRequestedEvent>().Unsubscribe(_openDiffToken);
        _events.GetEvent<GitIndicatorChangedEvent>().Unsubscribe(_snapshotToken);

        // 页面关闭：标记所有标签已关闭，在途读取跑完后结果直接丢弃
        // （不取消任务——取消会让服务层抛 OperationCanceledException，纯噪音）
        foreach (var tab in Tabs) tab.MarkClosed();
    }
}

/// <summary>一个差异标签页。</summary>
public sealed class GitDiffTabViewModel : BindableBase
{
    private readonly GitDiffTabsViewModel _owner;
    private GitDiffContent? _content;
    private string? _errorMessage;
    private string? _notice;
    private bool _isLoading;
    private bool _isActive;
    private int _addedLines;
    private int _removedLines;

    public GitDiffTabViewModel(GitDiffTabsViewModel owner, GitOpenDiffArgs args, GitDiffRequest request)
    {
        _owner = owner;
        Request = request;
        Key = BuildKey(args);
        FullPath = args.Path;
        FileName = Path.GetFileName(args.Path.Replace('/', Path.DirectorySeparatorChar));
        if (string.IsNullOrEmpty(FileName)) FileName = args.Path;
        Title = FileName;
        SideText = DescribeSide(request, args);
        ModeText = DescribeMode(request.Mode);
        (StatusLetter, StatusColor) = DescribeStatus(args.Kind);
        ToolTip = $"{args.Path}\n{ModeText}";

        ActivateCommand = new DelegateCommand(() => owner.SelectedTab = this);
        // Prism 的 DelegateCommand<T> 只暴露无参 Execute()，标签命令直接调宿主方法。
        CloseCommand = new DelegateCommand(() => owner.CloseTab(this));
        CloseOthersCommand = new DelegateCommand(() => owner.CloseOthers(this));
        CloseAllCommand = new DelegateCommand(owner.CloseAll);
    }

    private bool _closed;

    /// <summary>标签是否已关闭。关闭后差异读取的结果直接丢弃——不取消任务，取消会让服务层抛 OCE。</summary>
    internal bool IsClosed => _closed;

    /// <summary>标记标签已关闭：在途的差异读取跑完后结果被丢弃（幂等）。</summary>
    internal void MarkClosed() => _closed = true;

    public GitDiffRequest Request { get; }
    public string Key { get; }
    public string FullPath { get; }
    public string FileName { get; }
    public string Title { get; }
    public string ModeText { get; }
    public string ToolTip { get; }

    /// <summary>差异右侧对应的侧别文字：工作树 / 暂存区 / 提交。</summary>
    public string SideText { get; }

    /// <summary>状态字母 M/A/D/R（来自打开时的文件状态；历史比较为 None 时不显示）。</summary>
    public string StatusLetter { get; }
    public string StatusColor { get; }
    public bool HasStatusLetter => !string.IsNullOrEmpty(StatusLetter);

    /// <summary>历史比较标签：只读，不提供暂存/撤销。</summary>
    public bool IsHistorical { get; set; }

    private bool _canStage;
    public bool CanStage
    {
        get => _canStage;
        set => SetProperty(ref _canStage, value);
    }

    private bool _canDiscard;
    public bool CanDiscard
    {
        get => _canDiscard;
        set => SetProperty(ref _canDiscard, value);
    }

    public GitDiffContent? Content
    {
        get => _content;
        private set => SetProperty(ref _content, value);
    }

    public string? ErrorMessage
    {
        get => _errorMessage;
        private set
        {
            if (SetProperty(ref _errorMessage, value))
                RaisePropertyChanged(nameof(HasError));
        }
    }

    public bool HasError => !string.IsNullOrEmpty(_errorMessage);

    public string? Notice
    {
        get => _notice;
        private set
        {
            if (SetProperty(ref _notice, value))
                RaisePropertyChanged(nameof(HasNotice));
        }
    }

    public bool HasNotice => !string.IsNullOrEmpty(_notice);

    public bool IsLoading
    {
        get => _isLoading;
        set => SetProperty(ref _isLoading, value);
    }

    public bool IsActive
    {
        get => _isActive;
        set => SetProperty(ref _isActive, value);
    }

    /// <summary>Monaco 计算出的新增行数。</summary>
    public int AddedLines
    {
        get => _addedLines;
        private set
        {
            if (SetProperty(ref _addedLines, value))
                RaisePropertyChanged(nameof(HasStats));
        }
    }

    /// <summary>Monaco 计算出的删除行数。</summary>
    public int RemovedLines
    {
        get => _removedLines;
        private set
        {
            if (SetProperty(ref _removedLines, value))
                RaisePropertyChanged(nameof(HasStats));
        }
    }

    public bool HasStats => _addedLines > 0 || _removedLines > 0;

    public string AddedText => _addedLines > 0 ? $"+{_addedLines}" : string.Empty;
    public string RemovedText => _removedLines > 0 ? $"−{_removedLines}" : string.Empty;

    public DelegateCommand ActivateCommand { get; }
    public DelegateCommand CloseCommand { get; }
    public DelegateCommand CloseOthersCommand { get; }
    public DelegateCommand CloseAllCommand { get; }

    internal void SetContent(GitDiffContent content)
    {
        Content = content;
        ErrorMessage = null;
        Notice = null;
    }

    internal void SetError(string message)
    {
        Content = null;
        Notice = null;
        ErrorMessage = message;
    }

    internal void SetNotice(string message)
    {
        Content = null;
        ErrorMessage = null;
        Notice = message;
    }

    internal void ClearStats()
    {
        AddedLines = 0;
        RemovedLines = 0;
        RaisePropertyChanged(nameof(AddedText));
        RaisePropertyChanged(nameof(RemovedText));
    }

    internal void SetStats(int added, int removed)
    {
        AddedLines = added;
        RemovedLines = removed;
        RaisePropertyChanged(nameof(AddedText));
        RaisePropertyChanged(nameof(RemovedText));
    }

    /// <summary>同一文件 + 同一比较基准 → 同一个标签（重复打开不新增标签）。</summary>
    internal static string BuildKey(GitOpenDiffArgs args) =>
        string.Join("|", args.Path, args.Side, args.FromSha ?? "-", args.ToSha ?? "-");

    private static string DescribeSide(GitDiffRequest request, GitOpenDiffArgs args)
    {
        if (request.Mode == GitDiffMode.CommitToCommit) return "历史提交";
        return args.Side switch
        {
            GitFileSide.Staged => "暂存区",
            GitFileSide.Unstaged => "工作树",
            _ => "工作树"
        };
    }

    private static (string Letter, string Color) DescribeStatus(GitChangeKind kind) => kind switch
    {
        GitChangeKind.Added => ("A", "#73C991"),
        GitChangeKind.Modified => ("M", "#E2C08D"),
        GitChangeKind.Deleted => ("D", "#C74E39"),
        GitChangeKind.Renamed => ("R", "#73C991"),
        GitChangeKind.TypeChanged => ("T", "#E2C08D"),
        GitChangeKind.Untracked => ("U", "#73C991"),
        _ => (string.Empty, "#CCCCCC")
    };

    private static string DescribeMode(GitDiffMode mode) => mode switch
    {
        GitDiffMode.HeadToIndex => "HEAD → 暂存区（已暂存的更改）",
        GitDiffMode.IndexToWorktree => "暂存区 → 工作区（未暂存的更改）",
        GitDiffMode.HeadToWorktree => "HEAD → 工作区（全部更改）",
        GitDiffMode.CommitToCommit => "提交 → 提交（历史比较）",
        _ => string.Empty
    };
}
