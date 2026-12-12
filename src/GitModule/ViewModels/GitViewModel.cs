using GitModule.Events;
using GitModule.Infrastructure;
using GitModule.Models;
using GitModule.Services;
using Prism.Commands;
using Prism.Events;
using Prism.Mvvm;
using Prism.Navigation.Regions;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Input;

namespace GitModule.ViewModels;

/// <summary>
/// 源代码管理面板。只依赖 IGitService：这里不出现 LibGit2Sharp，也没有任何 Git 业务规则，
/// 所有校验（空消息、空暂存区、冲突、作者身份）都由服务返回明确的失败结果，这里只负责展示。
/// </summary>
public sealed class GitViewModel : BindableBase, INavigationAware, IDisposable
{
    private readonly IGitService _git;
    private readonly IGitBranchService _branches;
    private readonly IGitRemoteService _remotes;
    private readonly IGitHistoryService _history;
    private readonly IUiDispatcher _ui;
    private readonly IGitDialogService _dialogs;
    private readonly IEventAggregator _events;
    private readonly SubscriptionToken _openRepositoryToken;
    private readonly SubscriptionToken _workspaceInitToken;

    // 所有会改变仓库或界面状态的操作排队串行执行：不丢弃请求（事件触发的打开仓库也不会被吞掉）。
    private readonly SemaphoreSlim _opGate = new(1, 1);
    private int _pending;

    private GitStatusSnapshot? _snapshot;
    private string? _repositoryError;
    private string? _operationError;
    private string _commitMessage = string.Empty;

    private GitFileItemViewModel? _selectedConflict;
    private GitFileItemViewModel? _selectedStaged;
    private GitFileItemViewModel? _selectedUnstaged;

    public GitViewModel(
        IGitService git,
        IGitBranchService branches,
        IGitRemoteService remotes,
        IGitHistoryService history,
        IUiDispatcher ui,
        IGitDialogService dialogs,
        IEventAggregator events)
    {
        _git = git;
        _branches = branches;
        _remotes = remotes;
        _history = history;
        _ui = ui;
        _dialogs = dialogs;
        _events = events;

        ConflictItems = new ObservableCollection<GitFileItemViewModel>();
        StagedItems = new ObservableCollection<GitFileItemViewModel>();
        UnstagedItems = new ObservableCollection<GitFileItemViewModel>();
        ConflictTree = new ObservableCollection<GitChangeNodeViewModel>();
        StagedTree = new ObservableCollection<GitChangeNodeViewModel>();
        UnstagedTree = new ObservableCollection<GitChangeNodeViewModel>();
        BranchNames = new ObservableCollection<string>();
        LocalBranches = new ObservableCollection<GitBranchEntryViewModel>();
        RemoteBranches = new ObservableCollection<GitBranchEntryViewModel>();

        OpenRepositoryCommand = new AsyncDelegateCommand(PickAndOpenAsync, () => CanOperate);
        CreateRepositoryCommand = new AsyncDelegateCommand(CreateRepositoryAsync, () => CanOperate);
        CloneRepositoryCommand = new AsyncDelegateCommand(CloneRepositoryAsync, () => CanOperate);
        RefreshCommand = new AsyncDelegateCommand(RefreshAsync, () => CanOperate && _git.CurrentSessionId is not null);
        StageAllCommand = new AsyncDelegateCommand(StageAllAsync, () => CanOperate && HasUnstagedItems);
        DiscardAllCommand = new AsyncDelegateCommand(DiscardAllAsync, () => CanOperate && HasUnstagedItems);
        UnstageAllCommand = new AsyncDelegateCommand(UnstageAllAsync, () => CanOperate && HasStagedItems);
        CommitCommand = new AsyncDelegateCommand(CommitAsync, () => CanCommit);
        DismissErrorCommand = new DelegateCommand(() => OperationError = null);
        // 提交历史在 ContentRegion 打开（VS Code 把历史作为编辑器页签）。
        OpenHistoryCommand = new DelegateCommand(
            () => _events.GetEvent<GitOpenHistoryRequestedEvent>().Publish(null),
            () => _git.CurrentSessionId is not null);
        // 分支管理同样在 ContentRegion 打开。
        OpenBranchesCommand = new DelegateCommand(
            () => _events.GetEvent<GitOpenBranchesRequestedEvent>().Publish(null),
            () => _git.CurrentSessionId is not null);

        // 远程同步（VS 2026 风格：拉取 / 推送 / 同步=拉取后推送）
        FetchCommand = new AsyncDelegateCommand(FetchAsync, () => CanSync);
        PullCommand = new AsyncDelegateCommand(PullAsync, () => CanSync);
        PushCommand = new AsyncDelegateCommand(PushAsync, () => CanSync);
        SyncCommand = new AsyncDelegateCommand(SyncAsync, () => CanSync);

        // 全部提交：先暂存全部未暂存更改再提交（VS 的「全部提交」语义）。
        // 下拉菜单只切换"提交模式"，真正的执行由主按钮完成（主按钮仍要求消息与改动）。
        CommitAllCommand = new AsyncDelegateCommand(CommitAllAsync, () => CanCommitAll);
        CommitAndPushCommand = new AsyncDelegateCommand(CommitAllAndPushAsync, () => CanCommitAll);
        CommitAndSyncCommand = new AsyncDelegateCommand(CommitAllAndSyncAsync, () => CanCommitAll);
        SelectCommitModeCommand = new DelegateCommand<string>(SelectCommitMode);
        CommitWithModeCommand = new AsyncDelegateCommand(CommitWithModeAsync, () => CanCommitAll);

        // 更改数标题：一键展开/收起所有目录分组
        ToggleAllGroupsCommand = new DelegateCommand(ToggleAllGroups, () => UnstagedItems.Count > 0);

        // 分支选择弹层：弹层的一次性界面状态（开合/筛选/页签/新建行）在每实例的
        // GitBranchPickerViewModel 上，这里只保留共享数据与操作，避免面板与状态栏两处弹层互相联动。
        SelectBranchCommand = new DelegateCommand<GitBranchEntryViewModel>(entry => _ = SelectBranchAsync(entry),
            entry => entry is not null && !IsBusy);

        _git.SnapshotChanged += OnSnapshotChanged;
        _openRepositoryToken = _events.GetEvent<GitOpenRepositoryRequestedEvent>()
            .Subscribe(path => _ui.Post(() => _ = OpenRepositoryAsync(path)));

        // 新建工作区/项目后自动初始化 Git 仓库（工作区根目录），并直接打开
        _workspaceInitToken = _events.GetEvent<Core.Events.WorkspaceGitInitRequestedEvent>()
            .Subscribe(path => _ui.Post(() => _ = InitializeWorkspaceRepositoryAsync(path)), ThreadOption.PublisherThread);

        // 服务可能在构造本 ViewModel 之前已经打开了仓库。
        ApplySnapshot(_git.CurrentSnapshot);
    }

    // ───────────────────────── 绑定属性 ─────────────────────────

    public ObservableCollection<GitFileItemViewModel> ConflictItems { get; }
    public ObservableCollection<GitFileItemViewModel> StagedItems { get; }
    public ObservableCollection<GitFileItemViewModel> UnstagedItems { get; }

    /// <summary>按目录组织的树（每段一个根节点 = 仓库根目录）。</summary>
    public ObservableCollection<GitChangeNodeViewModel> ConflictTree { get; }
    public ObservableCollection<GitChangeNodeViewModel> StagedTree { get; }
    public ObservableCollection<GitChangeNodeViewModel> UnstagedTree { get; }

    /// <summary>本地分支名（顶部下拉框数据源）。</summary>
    public ObservableCollection<string> BranchNames { get; }

    private string? _selectedBranch;
    private bool _syncingBranch;

    /// <summary>当前分支。用户切换会触发 checkout；程序同步时用 _syncingBranch 屏蔽。</summary>
    public string? SelectedBranch
    {
        get => _selectedBranch;
        set
        {
            if (!SetProperty(ref _selectedBranch, value)) return;
            if (_syncingBranch || string.IsNullOrWhiteSpace(value)) return;
            if (string.Equals(value, _snapshot?.BranchName, StringComparison.Ordinal)) return;
            _ = CheckoutAsync(value!);
        }
    }

    // ── 分支选择弹层（VS 风格：筛选 + 本地/远程 + 新建分支） ──
    // 弹层的一次性界面状态（开合/筛选/页签/新建行）在每实例的 GitBranchPickerViewModel 上，
    // 这里只保留共享数据与操作；面板与状态栏复用同一控件，状态放单例会让两处弹层互相联动。

    public ObservableCollection<GitBranchEntryViewModel> LocalBranches { get; }
    public ObservableCollection<GitBranchEntryViewModel> RemoteBranches { get; }

    /// <summary>
    /// 请求收起各处的分支选择弹层（选中分支、新建分支成功时广播）。
    /// 弹层开合状态是每实例的，单例只负责广播"该收了"，由 GitBranchPickerViewModel 各自收起。
    /// </summary>
    public event EventHandler? BranchPopupCloseRequested;

    /// <summary>顶部按钮显示的分支名。</summary>
    public string CurrentBranchDisplay => _snapshot?.BranchName ?? (HasRepository ? "游离 HEAD" : string.Empty);

    private bool _isAmend;

    /// <summary>修改上一次提交（amend）。勾选时若消息为空，自动带入上一次提交的注释。</summary>
    public bool IsAmend
    {
        get => _isAmend;
        set
        {
            if (!SetProperty(ref _isAmend, value)) return;
            RaiseCommitStateChanged();
            if (value) _ = PrefillAmendMessageAsync();
        }
    }

    /// <summary>领先/落后上游的显示文字（无上游时为 "0 / 0" 且不显示箭头）。</summary>
    public string AheadBehindText => _snapshot is { } s
        ? $"↑{s.AheadBy} ↓{s.BehindBy}"
        : "↑0 ↓0";

    /// <summary>更改总数（"更改数(N)" 标题）。</summary>
    public int TotalChangeCount => _snapshot?.TotalChangeCount ?? 0;

    public GitFileItemViewModel? SelectedConflict
    {
        get => _selectedConflict;
        set => SetProperty(ref _selectedConflict, value);
    }

    public GitFileItemViewModel? SelectedStaged
    {
        get => _selectedStaged;
        set => SetProperty(ref _selectedStaged, value);
    }

    public GitFileItemViewModel? SelectedUnstaged
    {
        get => _selectedUnstaged;
        set => SetProperty(ref _selectedUnstaged, value);
    }

    public bool HasConflictItems => ConflictItems.Count > 0;
    public bool HasStagedItems => StagedItems.Count > 0;
    public bool HasUnstagedItems => UnstagedItems.Count > 0;

    public GitPanelState PanelState
    {
        get
        {
            if (_repositoryError is not null) return GitPanelState.RepositoryError;
            if (_snapshot is null) return GitPanelState.NoRepository;
            if (_snapshot.TotalChangeCount == 0 && !_snapshot.IsMergeInProgress) return GitPanelState.Clean;
            return GitPanelState.HasChanges;
        }
    }

    public bool ShowWelcome => PanelState == GitPanelState.NoRepository;
    public bool ShowRepositoryError => PanelState == GitPanelState.RepositoryError;
    public bool ShowClean => PanelState == GitPanelState.Clean;
    public bool ShowChanges => PanelState == GitPanelState.HasChanges;
    public bool HasRepository => _snapshot is not null;

    public string RepositoryName => _snapshot?.Repository.DisplayName ?? string.Empty;
    public string RepositoryPath => _snapshot?.Repository.RootPath ?? string.Empty;
    public string BranchText => GitDisplay.BranchText(_snapshot);

    /// <summary>相对上游的同步状态文字；没有上游时为空（不显示误导性同步状态）。</summary>
    public string SyncText => _snapshot?.SyncText ?? string.Empty;
    public bool HasSyncText => !string.IsNullOrEmpty(SyncText);

    /// <summary>是否处于合并中（Pull 冲突后引导去分支面板处理）。</summary>
    public bool MergeInProgress => _snapshot?.IsMergeInProgress ?? false;

    public string? RepositoryError => _repositoryError;

    /// <summary>操作失败的提示横幅；不会影响文件列表的显示。</summary>
    public string? OperationError
    {
        get => _operationError;
        private set
        {
            if (SetProperty(ref _operationError, value))
                RaisePropertyChanged(nameof(HasOperationError));
        }
    }

    public bool HasOperationError => !string.IsNullOrEmpty(_operationError);

    /// <summary>提交消息。只有提交成功后才会清空；提交失败时保持不变。</summary>
    public string CommitMessage
    {
        get => _commitMessage;
        set
        {
            if (SetProperty(ref _commitMessage, value ?? string.Empty))
                RaiseCommitStateChanged();
        }
    }

    /// <summary>应用设置里配置的作者身份，仅在仓库自身没有配置 user.name / user.email 时使用。</summary>
    public GitIdentity? FallbackIdentity { get; set; }

    public bool IsBusy => Volatile.Read(ref _pending) > 0;
    public bool CanOperate => !IsBusy;

    public bool CanCommit =>
        !IsBusy
        && _repositoryError is null
        && _snapshot is { } s
        && !s.HasConflicts
        && (s.StagedChanges.Count > 0 || s.IsMergeInProgress || _isAmend)
        && !string.IsNullOrWhiteSpace(_commitMessage);

    /// <summary>全部提交：把未暂存更改一并提交（合并冲突时禁止）。</summary>
    public bool CanCommitAll =>
        !IsBusy
        && _repositoryError is null
        && _snapshot is { } s
        && !s.HasConflicts
        && (s.TotalChangeCount > 0 || _isAmend)
        && !string.IsNullOrWhiteSpace(_commitMessage);

    /// <summary>下拉菜单里的提交模式是否可选：只要有仓库且不忙即可（消息缺失在执行时提示）。</summary>
    public bool CanStartCommit => !IsBusy && _repositoryError is null && _snapshot is not null;

    /// <summary>远程同步类操作是否可用（需要打开仓库；具体有没有远程由服务给出明确提示）。</summary>
    public bool CanSync => !IsBusy && _snapshot is not null && _repositoryError is null;

    /// <summary>解释为什么现在不能提交；可以提交或正忙时为空。</summary>
    public string CommitHint
    {
        get
        {
            if (IsBusy || _repositoryError is not null || _snapshot is not { } s) return string.Empty;
            if (s.HasConflicts) return "存在未解决的冲突，请解决并暂存后再提交。";
            if (!_isAmend && s.StagedChanges.Count == 0 && !s.IsMergeInProgress) return "暂存区为空，请先暂存更改后再提交。";
            if (string.IsNullOrWhiteSpace(_commitMessage)) return "请输入提交消息。";
            return string.Empty;
        }
    }

    public ICommand OpenRepositoryCommand { get; }

    /// <summary>起始页：初始化一个本地仓库。</summary>
    public ICommand CreateRepositoryCommand { get; }

    /// <summary>起始页：克隆远程仓库。</summary>
    public ICommand CloneRepositoryCommand { get; }
    public ICommand RefreshCommand { get; }
    public ICommand StageAllCommand { get; }
    public ICommand DiscardAllCommand { get; }
    public ICommand UnstageAllCommand { get; }
    public ICommand CommitCommand { get; }
    public ICommand DismissErrorCommand { get; }
    public ICommand OpenHistoryCommand { get; }
    public ICommand OpenBranchesCommand { get; }
    public ICommand FetchCommand { get; }
    public ICommand PullCommand { get; }
    public ICommand PushCommand { get; }
    public ICommand SyncCommand { get; }
    public ICommand CommitAllCommand { get; }
    public ICommand CommitAndPushCommand { get; }
    public ICommand CommitAndSyncCommand { get; }
    public ICommand SelectCommitModeCommand { get; }
    public ICommand CommitWithModeCommand { get; }

    private GitCommitMode _commitMode = GitCommitMode.All;

    /// <summary>主按钮当前要执行的提交模式（由下拉菜单选择，不立即执行）。</summary>
    public GitCommitMode CommitMode
    {
        get => _commitMode;
        private set
        {
            if (!SetProperty(ref _commitMode, value)) return;
            RaisePropertyChanged(nameof(PrimaryCommitLabel));
        }
    }

    /// <summary>主按钮文字随模式变化。</summary>
    public string PrimaryCommitLabel => _commitMode switch
    {
        GitCommitMode.AllAndPush => "全部提交并推送(I)",
        GitCommitMode.AllAndSync => "全部提交并同步(I)",
        _ => "全部提交(I)"
    };
    public ICommand SelectBranchCommand { get; }
    public ICommand ToggleAllGroupsCommand { get; }

    // ───────────────────────── 对外操作（命令与测试共用） ─────────────────────────

    /// <summary>打开仓库。失败时保留原仓库并显示错误。</summary>
    public Task OpenRepositoryAsync(string path) => RunAsync(async () =>
    {
        var result = await _git.OpenRepositoryAsync(path).ConfigureAwait(true);
        if (result.Succeeded)
        {
            ClearErrors();
            ApplySnapshot(result.Value);
        }
        else if (result.ErrorKind != GitErrorKind.StaleSession)
        {
            ShowOperationError(result.Message);
        }
    });

    public Task RefreshAsync() => RunAsync(() => RefreshCoreAsync());

    public Task StageAsync(GitFileItemViewModel item) =>
        RunAsync(() => ExecuteSnapshotOperationAsync(() => _git.StageAsync(new[] { item.Path })));

    public Task UnstageAsync(GitFileItemViewModel item) =>
        RunAsync(() => ExecuteSnapshotOperationAsync(() => _git.UnstageAsync(new[] { item.Path })));

    public Task StageAllAsync() =>
        RunAsync(() => ExecuteSnapshotOperationAsync(() => _git.StageAllAsync()));

    public Task UnstageAllAsync() =>
        RunAsync(() => ExecuteSnapshotOperationAsync(() => _git.UnstageAllAsync()));

    /// <summary>放弃所有未暂存更改（不可逆，先确认）。未跟踪的新文件会被删除。</summary>
    public async Task DiscardAllAsync()
    {
        var paths = _git.CurrentSnapshot?.UnstagedChanges.Select(c => c.Path).ToList();
        if (paths is null || paths.Count == 0) return;

        var message = $"将放弃 {paths.Count} 个文件的未暂存更改，恢复到暂存区版本。\n新增的未跟踪文件会被删除。此操作无法撤销。";
        if (!_dialogs.Confirm(message, "放弃所有更改")) return;

        await RunAsync(() => ExecuteSnapshotOperationAsync(() => _git.DiscardAsync(paths))).ConfigureAwait(true);
    }

    /// <summary>放弃工作区更改。先二次确认，取消后文件保持不变。</summary>
    public Task DiscardAsync(GitFileItemViewModel item)
    {
        if (!item.CanDiscard) return Task.CompletedTask;

        var message = item.Kind == GitChangeKind.Untracked
            ? $"将永久删除未跟踪的文件“{item.FileName}”。\n此操作无法撤销。"
            : $"将放弃“{item.FileName}”在工作区的所有未暂存修改。\n此操作无法撤销。";

        if (!_dialogs.Confirm(message, "放弃更改")) return Task.CompletedTask;

        return RunAsync(() => ExecuteSnapshotOperationAsync(() => _git.DiscardAsync(new[] { item.Path })));
    }

    public Task CommitAsync() => RunAsync(async () =>
    {
        var result = await _git.CommitAsync(_commitMessage, FallbackIdentity, _isAmend).ConfigureAwait(true);
        if (result.Succeeded)
        {
            ClearErrors();
            CommitMessage = string.Empty; // 仅成功后清空
            ApplySnapshot(result.Value!.Snapshot);
            return;
        }

        if (result.ErrorKind == GitErrorKind.StaleSession) return;

        // 提交失败：消息原样保留，显示原因，并按真实仓库状态刷新列表。
        ShowOperationError(result.Message);
        await RefreshCoreAsync().ConfigureAwait(true);
    });

    // ───────────────────────── 更改列表：展开 / 收起全部 ─────────────────────────

    private bool _allGroupsExpanded = true;

    /// <summary>更改分组的整体展开状态（点标题切换）。</summary>
    public bool AllGroupsExpanded
    {
        get => _allGroupsExpanded;
        private set
        {
            if (!SetProperty(ref _allGroupsExpanded, value)) return;
            RaisePropertyChanged(nameof(AllGroupsChevron));
        }
    }

    /// <summary>标题前的箭头：全部展开时朝下，收起时朝右。</summary>
    public string AllGroupsChevron => _allGroupsExpanded ? "\uEAB4" : "\uEAB6";

    private void ToggleAllGroups()
    {
        AllGroupsExpanded = !AllGroupsExpanded;

        var folders = AllFolders(UnstagedTree)
            .Concat(AllFolders(StagedTree))
            .Concat(AllFolders(ConflictTree))
            .ToList();

        foreach (var folder in folders) folder.IsExpanded = AllGroupsExpanded;
        // 根节点与标题保持同步（根收起 = 整棵树隐藏）
        foreach (var tree in new[] { UnstagedTree, StagedTree, ConflictTree })
        {
            if (tree.Count > 0) tree[0].IsExpanded = AllGroupsExpanded;
        }

        // 记住整体状态：后续刷新新建的节点按它初始化
        if (AllGroupsExpanded) _collapsedDirectories.Clear();
        else foreach (var folder in folders) _collapsedDirectories.Add(folder.Path);
    }

    // ───────────────────────── 分支选择弹层 ─────────────────────────

    /// <summary>点选分支：本地直接切换；远程跟踪分支由服务创建/切换到对应本地分支。</summary>
    private async Task SelectBranchAsync(GitBranchEntryViewModel? entry)
    {
        if (entry is null) return;

        // 无论动作来自面板还是状态栏的弹层，各处弹层都该收起（各自监听本事件自行收起）
        BranchPopupCloseRequested?.Invoke(this, EventArgs.Empty);
        if (entry.IsCurrent) return;

        await CheckoutAsync(entry.Name).ConfigureAwait(true);
    }

    /// <summary>
    /// 弹层内直接新建分支（基于当前 HEAD），成功后立即切换过去。
    /// 返回是否创建成功：调用方（每实例的 GitBranchPickerViewModel）据此收起输入行与弹层。
    /// </summary>
    public async Task<bool> CreateBranchInlineAsync(string name)
    {
        var trimmed = (name ?? string.Empty).Trim();
        if (trimmed.Length == 0) return false;

        var created = false;
        await RunAsync(async () =>
        {
            var result = await _branches.CreateBranchAsync(trimmed).ConfigureAwait(true);
            if (!result.Succeeded)
            {
                if (result.ErrorKind != GitErrorKind.StaleSession) ShowOperationError(result.Message);
                return;
            }

            ApplySnapshot(result.Value);
            created = true;
            BranchPopupCloseRequested?.Invoke(this, EventArgs.Empty);
            await RefreshBranchesAsync().ConfigureAwait(true);
            await CheckoutAsync(trimmed).ConfigureAwait(true);
        }).ConfigureAwait(true);

        return created;
    }

    // ───────────────────────── 分支 / 远程 / 全部提交（VS 2026 布局） ─────────────────────────

    /// <summary>切换分支。未提交更改与目标分支冲突时服务会拒绝，这里只展示原因。</summary>
    public Task CheckoutAsync(string branch) =>
        RunAsync(() => ExecuteSnapshotOperationAsync(() => _branches.CheckoutAsync(branch)));

    public Task FetchAsync() =>
        RunAsync(() => ExecuteSnapshotOperationAsync(() => _remotes.FetchAsync()));

    /// <summary>拉取。冲突是可预期结果：展示冲突提示，列表会显示冲突文件。</summary>
    public Task PullAsync() => RunAsync(async () =>
    {
        var result = await _remotes.PullAsync().ConfigureAwait(true);
        if (!result.Succeeded)
        {
            if (result.ErrorKind == GitErrorKind.StaleSession) return;
            ShowOperationError(result.Message);
            await RefreshCoreAsync().ConfigureAwait(true);
            return;
        }

        var pull = result.Value!;
        ClearErrors();
        ApplySnapshot(pull.Snapshot);
        if (pull.HasConflicts) ShowOperationError(pull.Message);
    });

    public Task PushAsync() => RunAsync(async () =>
    {
        var result = await _remotes.PushCurrentAsync().ConfigureAwait(true);
        if (!result.Succeeded)
        {
            if (result.ErrorKind == GitErrorKind.StaleSession) return;
            ShowOperationError(result.Message);
            return;
        }

        ClearErrors();
        await RefreshCoreAsync().ConfigureAwait(true);
    });

    /// <summary>同步 = 先拉取再推送（拉取产生冲突时停止，不盲目推送）。</summary>
    public Task SyncAsync() => RunAsync(async () =>
    {
        var pull = await _remotes.PullAsync().ConfigureAwait(true);
        if (!pull.Succeeded)
        {
            if (pull.ErrorKind != GitErrorKind.StaleSession) ShowOperationError(pull.Message);
            return;
        }

        ApplySnapshot(pull.Value!.Snapshot);
        if (pull.Value!.HasConflicts)
        {
            ShowOperationError("同步已停止：拉取产生冲突，请解决冲突后再次同步。" + pull.Value!.Message);
            return;
        }

        var push = await _remotes.PushCurrentAsync().ConfigureAwait(true);
        if (!push.Succeeded)
        {
            if (push.ErrorKind != GitErrorKind.StaleSession) ShowOperationError(push.Message);
            return;
        }

        ClearErrors();
        await RefreshCoreAsync().ConfigureAwait(true);
    });

    /// <summary>全部提交：暂存所有未暂存更改后提交。</summary>
    public Task CommitAllAsync() => RunAsync(async () =>
    {
        if (!EnsureCommitMessage()) return;
        if (!await StageAllBeforeCommitAsync().ConfigureAwait(true)) return;
        await CommitCoreAsync().ConfigureAwait(true);
    });

    /// <summary>下拉菜单只切换提交模式（不执行、不校验），主按钮再按该模式执行。</summary>
    private void SelectCommitMode(string? mode)
    {
        CommitMode = mode switch
        {
            "push" => GitCommitMode.AllAndPush,
            "sync" => GitCommitMode.AllAndSync,
            _ => GitCommitMode.All
        };
    }

    /// <summary>主按钮：按当前选择的模式执行提交。</summary>
    public Task CommitWithModeAsync() => _commitMode switch
    {
        GitCommitMode.AllAndPush => CommitAllAndPushAsync(),
        GitCommitMode.AllAndSync => CommitAllAndSyncAsync(),
        _ => CommitAllAsync()
    };

    /// <summary>提交前校验消息：缺失时给明确提示（下拉菜单本身允许先选模式）。</summary>
    private bool EnsureCommitMessage()
    {
        if (!string.IsNullOrWhiteSpace(_commitMessage)) return true;

        ShowOperationError("请输入提交消息后再提交。");
        return false;
    }

    /// <summary>全部提交并推送。</summary>
    public Task CommitAllAndPushAsync() => RunAsync(async () =>
    {
        if (!EnsureCommitMessage()) return;
        if (!await StageAllBeforeCommitAsync().ConfigureAwait(true)) return;
        if (!await CommitCoreAsync().ConfigureAwait(true)) return;

        var push = await _remotes.PushCurrentAsync().ConfigureAwait(true);
        if (!push.Succeeded)
        {
            if (push.ErrorKind != GitErrorKind.StaleSession) ShowOperationError(push.Message);
            return;
        }
        ClearErrors();
        await RefreshCoreAsync().ConfigureAwait(true);
    });

    /// <summary>全部提交并同步（提交 → 拉取 → 推送）。</summary>
    public Task CommitAllAndSyncAsync() => RunAsync(async () =>
    {
        if (!EnsureCommitMessage()) return;
        if (!await StageAllBeforeCommitAsync().ConfigureAwait(true)) return;
        if (!await CommitCoreAsync().ConfigureAwait(true)) return;

        var pull = await _remotes.PullAsync().ConfigureAwait(true);
        if (!pull.Succeeded)
        {
            if (pull.ErrorKind != GitErrorKind.StaleSession) ShowOperationError(pull.Message);
            return;
        }

        ApplySnapshot(pull.Value!.Snapshot);
        if (pull.Value!.HasConflicts)
        {
            ShowOperationError("同步已停止：拉取产生冲突，请解决冲突后再次同步。");
            return;
        }

        var push = await _remotes.PushCurrentAsync().ConfigureAwait(true);
        if (!push.Succeeded)
        {
            if (push.ErrorKind != GitErrorKind.StaleSession) ShowOperationError(push.Message);
            return;
        }
        ClearErrors();
        await RefreshCoreAsync().ConfigureAwait(true);
    });

    private async Task<bool> StageAllBeforeCommitAsync()
    {
        if (!HasUnstagedItems) return true;

        var staged = await _git.StageAllAsync().ConfigureAwait(true);
        if (staged.Succeeded)
        {
            ApplySnapshot(staged.Value);
            return true;
        }

        if (staged.ErrorKind != GitErrorKind.StaleSession) ShowOperationError(staged.Message);
        return false;
    }

    /// <summary>提交核心（被「提交暂存」与「全部提交」共用）。返回是否成功。</summary>
    private async Task<bool> CommitCoreAsync()
    {
        var result = await _git.CommitAsync(_commitMessage, FallbackIdentity, _isAmend).ConfigureAwait(true);
        if (result.Succeeded)
        {
            ClearErrors();
            CommitMessage = string.Empty; // 仅成功后清空
            IsAmend = false;
            ApplySnapshot(result.Value!.Snapshot);
            return true;
        }

        if (result.ErrorKind == GitErrorKind.StaleSession) return false;

        ShowOperationError(result.Message);
        await RefreshCoreAsync().ConfigureAwait(true);
        return false;
    }

    /// <summary>勾选"修改"时把上一次提交的注释带进输入框（空消息才带，不覆盖用户输入）。</summary>
    private async Task PrefillAmendMessageAsync()
    {
        if (!string.IsNullOrWhiteSpace(_commitMessage)) return;
        if (_git.CurrentSessionId is null) return;

        var history = await _history.GetHistoryAsync().ConfigureAwait(true);
        if (!history.Succeeded || history.Value is not { Count: > 0 } commits) return;

        var message = commits[0].Message?.Trim();
        if (string.IsNullOrEmpty(message)) return;

        _ui.Post(() =>
        {
            if (string.IsNullOrWhiteSpace(_commitMessage)) CommitMessage = message;
        });
    }

    /// <summary>重新读取本地分支列表，并把下拉框同步到当前分支（不触发 checkout）。</summary>
    private async Task RefreshBranchesAsync()
    {
        if (_git.CurrentSessionId is null) return;

        var result = await _branches.GetBranchesAsync().ConfigureAwait(true);
        if (!result.Succeeded || result.Value is not { } list) return;

        _ui.Post(() =>
        {
            _syncingBranch = true;
            try
            {
                BranchNames.Clear();
                LocalBranches.Clear();
                RemoteBranches.Clear();

                foreach (var branch in list.Local)
                {
                    BranchNames.Add(branch.Name);
                    LocalBranches.Add(new GitBranchEntryViewModel(branch.Name, branch.Name, isRemote: false, branch.IsCurrent, this));
                }

                foreach (var branch in list.RemoteTracking)
                {
                    RemoteBranches.Add(new GitBranchEntryViewModel(branch.DisplayName, branch.DisplayName, isRemote: true, isCurrent: false, this));
                }

                SelectedBranch = list.CurrentName;
                RaisePropertyChanged(nameof(CurrentBranchDisplay));
            }
            finally
            {
                _syncingBranch = false;
            }
        });
    }

    internal void OpenDiff(GitFileItemViewModel item) =>
        _events.GetEvent<GitOpenDiffRequestedEvent>().Publish(new GitOpenDiffArgs(item.Path, item.OldPath, item.Side, Kind: item.Kind));

    // ───────────────────────── 导航 ─────────────────────────

    public bool IsNavigationTarget(NavigationContext navigationContext) => true;

    public void OnNavigatedFrom(NavigationContext navigationContext)
    {
    }

    /// <summary>
    /// 切换到 Git 页面时重新读取真实状态。导航参数 "path" 可指定要打开的仓库/项目目录：
    /// regionManager.RequestNavigate("ExplorerRegion", GitViewNames.GitControl, new NavigationParameters { { "path", dir } });
    /// </summary>
    public void OnNavigatedTo(NavigationContext navigationContext)
    {
        // 补发一次当前仓库路径：终端等订阅方可能晚于首次广播初始化
        _events.GetEvent<Core.Events.GitRepositoryPathChangedEvent>()
            .Publish(_git.CurrentSnapshot?.Repository.RootPath);

        if (navigationContext.Parameters.ContainsKey("path")
            && navigationContext.Parameters["path"] is string path
            && !string.IsNullOrWhiteSpace(path))
        {
            _ = OpenRepositoryAsync(path);
        }
        else if (_git.CurrentSessionId is not null)
        {
            _ = RefreshAsync();
        }
    }

    public void Dispose()
    {
        _git.SnapshotChanged -= OnSnapshotChanged;
        _events.GetEvent<GitOpenRepositoryRequestedEvent>().Unsubscribe(_openRepositoryToken);
        _events.GetEvent<Core.Events.WorkspaceGitInitRequestedEvent>().Unsubscribe(_workspaceInitToken);
        _opGate.Dispose();
    }

    // ───────────────────────── 内部 ─────────────────────────

    private Task PickAndOpenAsync()
    {
        var path = _dialogs.PickFolder("选择 Git 仓库所在目录");
        return path is null ? Task.CompletedTask : OpenRepositoryAsync(path); // 用户取消不是错误
    }

    /// <summary>
    /// 新建工作区后自动初始化仓库（工作区根目录）。已经存在 .git 时是幂等的，
    /// 失败只提示、不打断工作区创建流程。
    /// </summary>
    public Task InitializeWorkspaceRepositoryAsync(string workspaceRoot)
    {
        if (string.IsNullOrWhiteSpace(workspaceRoot)) return Task.CompletedTask;

        return RunAsync(async () =>
        {
            var result = await _git.InitRepositoryAsync(workspaceRoot).ConfigureAwait(true);
            if (result.Succeeded)
            {
                ClearErrors();
                ApplySnapshot(result.Value);
                await RefreshBranchesAsync().ConfigureAwait(true);
                return;
            }

            if (result.ErrorKind != GitErrorKind.StaleSession)
                ShowOperationError($"工作区已创建，但 Git 仓库初始化失败：{result.Message}");
        });
    }

    /// <summary>在用户选择的目录初始化仓库（目录可以是新建的空目录）。</summary>
    public Task CreateRepositoryAsync()
    {
        var folder = _dialogs.PickFolder("选择要初始化的文件夹（将在此创建 Git 仓库）");
        if (folder is null) return Task.CompletedTask; // 取消不是错误

        return RunAsync(async () =>
        {
            var result = await _git.InitRepositoryAsync(folder).ConfigureAwait(true);
            if (result.Succeeded)
            {
                ClearErrors();
                ApplySnapshot(result.Value);
                await RefreshBranchesAsync().ConfigureAwait(true);
                return;
            }

            if (result.ErrorKind != GitErrorKind.StaleSession) ShowOperationError(result.Message);
        });
    }

    /// <summary>克隆远程仓库到用户指定的空文件夹，成功后直接打开。</summary>
    public Task CloneRepositoryAsync()
    {
        var input = _dialogs.RequestClone(null);
        if (input is null) return Task.CompletedTask; // 取消不是错误

        return RunAsync(async () =>
        {
            var result = await _git.CloneRepositoryAsync(input.Value.Url, input.Value.TargetPath).ConfigureAwait(true);
            if (result.Succeeded)
            {
                ClearErrors();
                ApplySnapshot(result.Value);
                await RefreshBranchesAsync().ConfigureAwait(true);
                return;
            }

            if (result.ErrorKind != GitErrorKind.StaleSession) ShowOperationError(result.Message);
        });
    }

    private async Task RunAsync(Func<Task> action)
    {
        Interlocked.Increment(ref _pending);
        SetPending();
        try
        {
            await _opGate.WaitAsync().ConfigureAwait(true);
            try
            {
                await action().ConfigureAwait(true);
            }
            catch (Exception ex)
            {
                // 服务层已把异常转换成结果，正常不会到这里。这里只保证 async void 命令不会让应用崩溃，
                // 并且把问题明确显示出来，而不是吞掉。
                ShowOperationError($"操作发生未预期的错误：{ex.Message}");
            }
            finally
            {
                _opGate.Release();
            }
        }
        finally
        {
            Interlocked.Decrement(ref _pending);
            SetPending();
        }
    }

    private async Task ExecuteSnapshotOperationAsync(Func<Task<GitOperationResult<GitStatusSnapshot>>> operation)
    {
        var result = await operation().ConfigureAwait(true);
        if (result.Succeeded)
        {
            ClearErrors();
            ApplySnapshot(result.Value);
            return;
        }

        if (result.ErrorKind == GitErrorKind.StaleSession) return;

        // 失败后以真实仓库状态为准，避免界面停留在过期状态。
        ShowOperationError(result.Message);
        await RefreshCoreAsync().ConfigureAwait(true);
    }

    private async Task RefreshCoreAsync()
    {
        if (_git.CurrentSessionId is null) return; // 没有打开的仓库，没有可刷新的内容

        var result = await _git.RefreshAsync().ConfigureAwait(true);
        if (result.Succeeded)
        {
            _repositoryError = null;
            ApplySnapshot(result.Value);
            return;
        }

        switch (result.ErrorKind)
        {
            case GitErrorKind.StaleSession:
                return;

            case GitErrorKind.RepositoryError:
            case GitErrorKind.IoError:
            case GitErrorKind.Unexpected:
                // 仓库已打开却读不出状态：不再显示可能已过期的列表，给出明确的错误状态和重试入口。
                _repositoryError = result.Message;
                RaiseSnapshotDerived();
                break;

            default:
                ShowOperationError(result.Message);
                break;
        }
    }

    private void OnSnapshotChanged(object? sender, GitSnapshotChangedEventArgs e) =>
        _ui.Post(() => ApplySnapshot(e.Snapshot));

    /// <summary>应用快照。属于旧仓库或比当前更旧的快照直接丢弃。</summary>
    private void ApplySnapshot(GitStatusSnapshot? snapshot)
    {
        if (snapshot is not null)
        {
            if (snapshot.SessionId != _git.CurrentSessionId) return;
            if (_snapshot is not null
                && _snapshot.SessionId == snapshot.SessionId
                && snapshot.Revision <= _snapshot.Revision) return;
        }
        else
        {
            _repositoryError = null; // 仓库已关闭或正在切换，旧的错误不再适用
        }

        var previousRoot = _snapshot?.Repository.RootPath;
        var previousBranch = _snapshot?.BranchName;

        _snapshot = snapshot;

        Rebuild(ConflictItems, snapshot?.Conflicts, GitFileSide.Conflict, SelectedConflict, v => SelectedConflict = v);
        Rebuild(StagedItems, snapshot?.StagedChanges, GitFileSide.Staged, SelectedStaged, v => SelectedStaged = v);
        Rebuild(UnstagedItems, snapshot?.UnstagedChanges, GitFileSide.Unstaged, SelectedUnstaged, v => SelectedUnstaged = v);

        // 目录分组（面板按文件夹折叠显示）
        var rootPath = snapshot?.Repository.RootPath ?? string.Empty;
        RebuildTree(ConflictTree, ConflictItems, rootPath);
        RebuildTree(StagedTree, StagedItems, rootPath);
        RebuildTree(UnstagedTree, UnstagedItems, rootPath);

        RaiseSnapshotDerived();
        ToggleAllGroupsCommand.RaiseCanExecute();

        // 仓库或分支变化时刷新下拉框（切分支、外部 checkout 都会走到这里）
        if (snapshot is null || !string.Equals(previousRoot, snapshot.Repository.RootPath, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(previousBranch, snapshot.BranchName, StringComparison.Ordinal))
        {
            _ = RefreshBranchesAsync();
        }

        // 仓库根目录变化（打开/切换/关闭）：通知其它模块（终端据此切换工作目录）
        var newRoot = snapshot?.Repository.RootPath;
        if (!string.Equals(previousRoot, newRoot, StringComparison.OrdinalIgnoreCase))
        {
            _events.GetEvent<Core.Events.GitRepositoryPathChangedEvent>().Publish(newRoot);
        }
    }

    private void Rebuild(
        ObservableCollection<GitFileItemViewModel> target,
        System.Collections.Generic.IEnumerable<GitFileChange>? source,
        GitFileSide side,
        GitFileItemViewModel? selected,
        Action<GitFileItemViewModel?> setSelected)
    {
        var selectedPath = selected?.Path;
        target.Clear();

        GitFileItemViewModel? reselect = null;
        if (source is not null)
        {
            foreach (var change in source)
            {
                var item = new GitFileItemViewModel(change, side, this);
                target.Add(item);
                if (selectedPath is not null && item.Path == selectedPath) reselect = item;
            }
        }

        setSelected(reselect);
    }

    /// <summary>把平铺的文件项按目录分组（根目录在最前，其余按路径排序）。</summary>
    /// <summary>已折叠的目录（键=相对目录）。刷新后保持折叠状态。</summary>
    private readonly HashSet<string> _collapsedDirectories = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// 把平铺的文件项组织成目录树：根节点 = 仓库根目录（显示完整路径），
    /// 逐级文件夹节点，叶子为文件节点。单子文件夹链会压缩成一段（如 src\SoSModule\ViewModels）。
    /// </summary>
    private void RebuildTree(
        ObservableCollection<GitChangeNodeViewModel> target,
        IEnumerable<GitFileItemViewModel> files,
        string rootPath)
    {
        target.Clear();

        var list = files.ToList();
        if (list.Count == 0) return;

        var root = new GitChangeNodeViewModel(
            string.IsNullOrEmpty(rootPath) ? "仓库根目录" : rootPath,
            string.Empty,
            isRoot: true)
        {
            IsExpanded = !_collapsedDirectories.Contains(string.Empty)
        };
        TrackExpansion(root);

        foreach (var file in list)
        {
            var node = root;
            var accumulated = string.Empty;

            foreach (var segment in (file.DirectoryPath ?? string.Empty).Split('/', StringSplitOptions.RemoveEmptyEntries))
            {
                accumulated = accumulated.Length == 0 ? segment : accumulated + "/" + segment;

                var child = node.Children.FirstOrDefault(c => c.IsFolder && string.Equals(c.Path, accumulated, StringComparison.OrdinalIgnoreCase));
                if (child is null)
                {
                    child = new GitChangeNodeViewModel(segment, accumulated)
                    {
                        IsExpanded = !_collapsedDirectories.Contains(accumulated)
                    };
                    TrackExpansion(child);
                    node.Children.Add(child);
                }

                node = child;
            }

            node.Children.Add(new GitChangeNodeViewModel(file.FileName, file.Path, file));
        }

        CompressSingleChildChains(root);
        root.RecomputeFileCount();
        AssignRootPath(root, rootPath);
        target.Add(root);

        // 方案 B（2026-10-22 用户决策）：根节点折叠状态不驱动标题箭头 AllGroupsExpanded，
        // 收起根节点只收起子树。此处与 TrackExpansion 内两处同步点均保持注释，
        // 口径见 GitViewModelTests.CollapsingRootNode_HidesSubtree_ButLeavesHeaderArrowUnchanged。
        //if (ReferenceEquals(target, UnstagedTree)) AllGroupsExpanded = root.IsExpanded;
    }

    /// <summary>给整棵树统一登记仓库根路径（ToolTip 拼绝对路径用；压缩合并不改变相对路径语义）。</summary>
    private static void AssignRootPath(GitChangeNodeViewModel node, string rootPath)
    {
        node.RootPath = rootPath;
        foreach (var child in node.Children) AssignRootPath(child, rootPath);
    }

    /// <summary>记录用户对某个目录的展开/折叠，刷新后沿用。</summary>
    private void TrackExpansion(GitChangeNodeViewModel node)
    {
        node.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName != nameof(GitChangeNodeViewModel.IsExpanded)) return;

            if (node.IsExpanded) _collapsedDirectories.Remove(node.Path);
            else _collapsedDirectories.Add(node.Path);

            // 根节点就是「更改数」这一层。方案 B（2026-10-22）：不与标题箭头联动，
            // 收起根节点只收起它的子树（同步点保持注释，见 RebuildTree 末尾）。
            //if (node.IsRoot) AllGroupsExpanded = node.IsExpanded;
        };
    }

    /// <summary>只有唯一子文件夹（没有文件）的目录与子目录合并显示，避免一层一个节点。</summary>
    private static void CompressSingleChildChains(GitChangeNodeViewModel node)
    {
        foreach (var child in node.Children.Where(c => c.IsFolder).ToList())
        {
            while (child.Children.Count == 1 && child.Children[0].IsFolder)
                child.MergeChildChain(child.Children[0]);

            CompressSingleChildChains(child);
        }
    }

    /// <summary>递归收集所有文件夹节点（展开/收起全部用）。</summary>
    private static IEnumerable<GitChangeNodeViewModel> AllFolders(IEnumerable<GitChangeNodeViewModel> roots)
    {
        foreach (var node in roots)
        {
            if (!node.IsFolder) continue;
            yield return node;
            foreach (var child in AllFolders(node.Children)) yield return child;
        }
    }

    private void ShowOperationError(string message) => OperationError = message;

    private void ClearErrors()
    {
        OperationError = null;
        _repositoryError = null;
    }

    private void SetPending()
    {
        RaisePropertyChanged(nameof(IsBusy));
        RaisePropertyChanged(nameof(CanOperate));
        RaiseCommitStateChanged();
        UpdateCommandStates();
    }

    private void RaiseCommitStateChanged()
    {
        RaisePropertyChanged(nameof(CanCommit));
        RaisePropertyChanged(nameof(CanCommitAll));
        RaisePropertyChanged(nameof(CanStartCommit));
        RaisePropertyChanged(nameof(CommitHint));
        CommitCommand.RaiseCanExecute();
        CommitAllCommand.RaiseCanExecute();
        CommitAndPushCommand.RaiseCanExecute();
        CommitAndSyncCommand.RaiseCanExecute();
        CommitWithModeCommand.RaiseCanExecute();
    }

    private void RaiseSnapshotDerived()
    {
        RaisePropertyChanged(nameof(PanelState));
        RaisePropertyChanged(nameof(ShowWelcome));
        RaisePropertyChanged(nameof(ShowRepositoryError));
        RaisePropertyChanged(nameof(ShowClean));
        RaisePropertyChanged(nameof(ShowChanges));
        RaisePropertyChanged(nameof(HasRepository));
        RaisePropertyChanged(nameof(RepositoryName));
        RaisePropertyChanged(nameof(RepositoryPath));
        RaisePropertyChanged(nameof(BranchText));
        RaisePropertyChanged(nameof(SyncText));
        RaisePropertyChanged(nameof(HasSyncText));
        RaisePropertyChanged(nameof(AheadBehindText));
        RaisePropertyChanged(nameof(TotalChangeCount));
        RaisePropertyChanged(nameof(MergeInProgress));
        RaisePropertyChanged(nameof(RepositoryError));
        RaisePropertyChanged(nameof(HasConflictItems));
        RaisePropertyChanged(nameof(HasStagedItems));
        RaisePropertyChanged(nameof(HasUnstagedItems));
        RaiseCommitStateChanged();
        UpdateCommandStates();
    }

    private void UpdateCommandStates()
    {
        OpenRepositoryCommand.RaiseCanExecute();
        RefreshCommand.RaiseCanExecute();
        StageAllCommand.RaiseCanExecute();
        DiscardAllCommand.RaiseCanExecute();
        FetchCommand.RaiseCanExecute();
        PullCommand.RaiseCanExecute();
        PushCommand.RaiseCanExecute();
        SyncCommand.RaiseCanExecute();
        CommitAllCommand.RaiseCanExecute();
        CommitAndPushCommand.RaiseCanExecute();
        CommitAndSyncCommand.RaiseCanExecute();
        CommitWithModeCommand.RaiseCanExecute();
        UnstageAllCommand.RaiseCanExecute();
        OpenHistoryCommand.RaiseCanExecute();
        OpenBranchesCommand.RaiseCanExecute();

        foreach (var item in ConflictItems) item.RaiseCanExecuteChanged();
        foreach (var item in StagedItems) item.RaiseCanExecuteChanged();
        foreach (var item in UnstagedItems) item.RaiseCanExecuteChanged();
    }
}

/// <summary>分支选择弹层中的一行。</summary>
public sealed class GitBranchEntryViewModel : BindableBase
{
    public GitBranchEntryViewModel(string name, string displayName, bool isRemote, bool isCurrent, GitViewModel owner)
    {
        Name = name;
        DisplayName = displayName;
        IsRemote = isRemote;
        IsCurrent = isCurrent;
        SelectCommand = new DelegateCommand(() => owner.SelectBranchCommand.Execute(this));
    }

    /// <summary>用于 checkout 的分支名（本地名，或远程跟踪分支的 origin/xxx）。</summary>
    public string Name { get; }
    public string DisplayName { get; }
    public bool IsRemote { get; }
    public bool IsCurrent { get; }
    public DelegateCommand SelectCommand { get; }
}

/// <summary>「全部提交」主按钮可执行的模式（由下拉菜单选择）。</summary>
public enum GitCommitMode
{
    /// <summary>暂存全部更改并提交。</summary>
    All,
    /// <summary>暂存全部更改、提交并推送。</summary>
    AllAndPush,
    /// <summary>暂存全部更改、提交、拉取后推送。</summary>
    AllAndSync
}
