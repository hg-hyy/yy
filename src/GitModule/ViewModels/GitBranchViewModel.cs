using GitModule.Events;
using GitModule.Infrastructure;
using GitModule.Models;
using GitModule.Services;
using Prism.Commands;
using Prism.Events;
using Prism.Mvvm;
using Prism.Navigation.Regions;
using System;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace GitModule.ViewModels;

/// <summary>
/// 分支管理视图（阶段 4）：本地/远程分支、远程仓库、Fetch/Pull/Push、中止合并、兼容性提示。
/// 所有操作走服务层；写操作成功后统一刷新分支列表并触发 GitService.RefreshAsync，
/// 让源代码面板、状态栏、角标共享同一份新快照（避免各处各读各的）。
/// </summary>
public sealed class GitBranchViewModel : BindableBase, INavigationAware, IDisposable
{
    private readonly IGitBranchService _branches;
    private readonly IGitRemoteService _remotes;
    private readonly IGitCapabilityService _capabilityService;
    private readonly IGitService _git;
    private readonly IUiDispatcher _ui;
    private readonly IGitDialogService _dialogs;
    private readonly IRegionManager _regionManager;
    private readonly IEventAggregator _events;
    private readonly SubscriptionToken _openBranchesToken;
    private readonly SubscriptionToken _snapshotToken;

    // 加载代际：重复加载（连点"..."、刷新）时只接受最新一轮的结果，旧轮次跑完直接丢弃。
    // 不用 CancellationTokenSource 取消在途任务——取消会让服务层抛
    // OperationCanceledException（调试器首次异常中断的噪音来源），而这三个读取都很快。
    private int _loadGeneration;
    private GitBranchItemViewModel? _selectedLocal;
    private GitBranchItemViewModel? _selectedRemote;
    private GitRemoteItemViewModel? _selectedRemoteRepo;
    private bool _isLoading;
    private string? _errorMessage;
    private string _newBranchName = string.Empty;
    private GitCapabilities _capabilities = GitCapabilities.Empty;
    private bool _mergeInProgress;

    public GitBranchViewModel(
        IGitBranchService branches,
        IGitRemoteService remotes,
        IGitCapabilityService capabilities,
        IGitService git,
        IUiDispatcher ui,
        IGitDialogService dialogs,
        IRegionManager regionManager,
        IEventAggregator events)
    {
        _branches = branches;
        _remotes = remotes;
        _capabilityService = capabilities;
        _git = git;
        _ui = ui;
        _dialogs = dialogs;
        _regionManager = regionManager;
        _events = events;

        LocalBranches = new ObservableCollection<GitBranchItemViewModel>();
        RemoteBranches = new ObservableCollection<GitBranchItemViewModel>();
        Remotes = new ObservableCollection<GitRemoteItemViewModel>();

        RefreshCommand = new DelegateCommand(() => _ = LoadAsync(), () => !IsLoading);
        CreateBranchCommand = new DelegateCommand(() => _ = CreateBranchAsync(), () => !IsLoading && !string.IsNullOrWhiteSpace(NewBranchName));
        CheckoutCommand = new DelegateCommand<GitBranchItemViewModel>(item => _ = CheckoutAsync(item), item => item is not null && !IsLoading);
        DeleteCommand = new DelegateCommand<GitBranchItemViewModel>(item => _ = DeleteAsync(item), item => item is not null && !IsLoading && !item.IsCurrent && !item.IsRemote);
        SetUpstreamCommand = new DelegateCommand<GitBranchItemViewModel>(item => _ = SetUpstreamAsync(item), item => item is not null && !IsLoading && !item.IsRemote);
        FetchCommand = new DelegateCommand(() => _ = FetchAsync(null), () => !IsLoading);
        PullCommand = new DelegateCommand(() => _ = PullAsync(null), () => !IsLoading);
        PushCommand = new DelegateCommand(() => _ = PushAsync(_selectedLocal), () => !IsLoading && _selectedLocal is { IsRemote: false });
        PushCurrentCommand = new DelegateCommand(() => _ = PushAsync(null), () => !IsLoading);
        AbortMergeCommand = new DelegateCommand(() => _ = AbortMergeAsync(), () => !IsLoading && MergeInProgress);

        _openBranchesToken = events.GetEvent<GitOpenBranchesRequestedEvent>()
            .Subscribe(ignored =>
            {
                _regionManager.RequestNavigate("ContentRegion", GitViewNames.GitBranches, r =>
                {
                    if (r.Success == true && r.Exception == null)
                        _ = LoadAsync();
                });
            }, ThreadOption.PublisherThread);

        // 合并状态来自快照：Pull 产生冲突后这里立即可见"中止合并"入口。
        _snapshotToken = events.GetEvent<GitIndicatorChangedEvent>()
            .Subscribe(info => _ui.Post(() => MergeInProgress = _git.CurrentSnapshot?.IsMergeInProgress ?? false),
                ThreadOption.PublisherThread);
    }

    // ───────────────────────── 绑定状态 ─────────────────────────

    public ObservableCollection<GitBranchItemViewModel> LocalBranches { get; }
    public ObservableCollection<GitBranchItemViewModel> RemoteBranches { get; }
    public ObservableCollection<GitRemoteItemViewModel> Remotes { get; }

    public GitBranchItemViewModel? SelectedLocal
    {
        get => _selectedLocal;
        set => SetProperty(ref _selectedLocal, value);
    }

    public GitBranchItemViewModel? SelectedRemote
    {
        get => _selectedRemote;
        set => SetProperty(ref _selectedRemote, value);
    }

    public GitRemoteItemViewModel? SelectedRemoteRepo
    {
        get => _selectedRemoteRepo;
        set => SetProperty(ref _selectedRemoteRepo, value);
    }

    public string NewBranchName
    {
        get => _newBranchName;
        set
        {
            if (SetProperty(ref _newBranchName, value ?? string.Empty))
                ((DelegateCommand)CreateBranchCommand).RaiseCanExecuteChanged();
        }
    }

    public bool IsLoading
    {
        get => _isLoading;
        private set
        {
            if (SetProperty(ref _isLoading, value))
            {
                RaisePropertyChanged(nameof(HasBranches));
                RaisePropertyChanged(nameof(IsEmpty));
                RaisePropertyChanged(nameof(HasRemotes));
                RaisePropertyChanged(nameof(HasNoRemotes));
                UpdateCommandStates();
            }
        }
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

    /// <summary>最近一次操作的成功反馈（如下一步操作后仍在，表示没有新消息）。</summary>
    public string? StatusMessage
    {
        get => _statusMessage;
        private set
        {
            if (SetProperty(ref _statusMessage, value))
                RaisePropertyChanged(nameof(HasStatusMessage));
        }
    }

    public bool HasStatusMessage => !string.IsNullOrEmpty(_statusMessage);

    private string? _statusMessage;

    public GitCapabilities Capabilities
    {
        get => _capabilities;
        private set
        {
            _capabilities = value;
            RaisePropertyChanged(nameof(Capabilities));
            RaisePropertyChanged(nameof(Limitations));
            RaisePropertyChanged(nameof(HasLimitations));
        }
    }

    public System.Collections.Generic.IReadOnlyList<string> Limitations => _capabilities.Limitations;
    public bool HasLimitations => _capabilities.Limitations.Count > 0;

    public bool MergeInProgress
    {
        get => _mergeInProgress;
        private set
        {
            if (SetProperty(ref _mergeInProgress, value))
                ((DelegateCommand)AbortMergeCommand).RaiseCanExecuteChanged();
        }
    }

    public bool HasBranches => LocalBranches.Count > 0 || RemoteBranches.Count > 0;
    public bool IsEmpty => !IsLoading && !HasError && _git.CurrentSessionId is not null && !HasBranches;
    public bool HasRemotes => Remotes.Count > 0;
    public bool HasNoRemotes => _git.CurrentSessionId is not null && Remotes.Count == 0 && !IsLoading;

    public string CurrentBranchText => _git.CurrentSnapshot is { } s ? (GitDisplay.BranchText(s) ?? string.Empty) : string.Empty;

    public string SyncText => _git.CurrentSnapshot?.SyncText ?? string.Empty;
    public bool HasSyncText => !string.IsNullOrEmpty(SyncText);

    public DelegateCommand RefreshCommand { get; }
    public DelegateCommand CreateBranchCommand { get; }
    public DelegateCommand<GitBranchItemViewModel> CheckoutCommand { get; }
    public DelegateCommand<GitBranchItemViewModel> DeleteCommand { get; }
    public DelegateCommand<GitBranchItemViewModel> SetUpstreamCommand { get; }
    public DelegateCommand FetchCommand { get; }
    public DelegateCommand PullCommand { get; }
    public DelegateCommand PushCommand { get; }
    public DelegateCommand PushCurrentCommand { get; }
    public DelegateCommand AbortMergeCommand { get; }

    // ───────────────────────── 导航 ─────────────────────────

    public bool IsNavigationTarget(NavigationContext navigationContext) => true;

    public void OnNavigatedFrom(NavigationContext navigationContext)
    {
    }

    public void OnNavigatedTo(NavigationContext navigationContext)
    {
        if (_git.CurrentSessionId is null)
        {
            ErrorMessage = "尚未打开仓库。";
            return;
        }
        _ = LoadAsync();
    }

    // ───────────────────────── 加载 ─────────────────────────

    public async Task LoadAsync()
    {
        if (_git.CurrentSessionId is null)
        {
            ErrorMessage = "尚未打开仓库。";
            return;
        }

        var generation = ++_loadGeneration;

        _ui.Post(() =>
        {
            IsLoading = true;
            ErrorMessage = null;
        });

        try
        {
            var branchesTask = _branches.GetBranchesAsync();
            var remotesTask = _remotes.GetRemotesAsync();
            var capabilitiesTask = _capabilityService.GetCapabilitiesAsync();
            await Task.WhenAll(branchesTask, remotesTask, capabilitiesTask).ConfigureAwait(true);

            if (generation != _loadGeneration) return;   // 已被更新的加载取代，丢弃本轮结果

            var branches = branchesTask.Result;
            var remotes = remotesTask.Result;
            var capabilities = capabilitiesTask.Result;

            _ui.Post(() =>
            {
                IsLoading = false;
                MergeInProgress = _git.CurrentSnapshot?.IsMergeInProgress ?? false;

                LocalBranches.Clear();
                RemoteBranches.Clear();
                Remotes.Clear();

                if (branches.Succeeded && branches.Value is { } list)
                {
                    foreach (var b in list.Local) LocalBranches.Add(new GitBranchItemViewModel(this, b));
                    foreach (var b in list.RemoteTracking) RemoteBranches.Add(new GitBranchItemViewModel(this, b));
                }
                else if (branches.ErrorKind != GitErrorKind.StaleSession)
                {
                    ErrorMessage = branches.Message;
                }

                if (remotes.Succeeded)
                {
                    foreach (var r in remotes.Value!) Remotes.Add(new GitRemoteItemViewModel(r));
                }
                else if (remotes.ErrorKind != GitErrorKind.StaleSession && ErrorMessage is null)
                {
                    ErrorMessage = remotes.Message;
                }

                if (capabilities.Succeeded)
                    Capabilities = capabilities.Value!;
                else if (capabilities.ErrorKind != GitErrorKind.StaleSession && ErrorMessage is null)
                    ErrorMessage = capabilities.Message;
            });
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            _ui.Post(() =>
            {
                IsLoading = false;
                ErrorMessage = $"读取分支信息时发生未预期的错误：{ex.Message}";
            });
        }
    }

    // ───────────────────────── 操作 ─────────────────────────

    private async Task CreateBranchAsync()
    {
        var name = NewBranchName.Trim();
        if (name.Length == 0) return;

        await RunWriteAsync(async () =>
        {
            var result = await _branches.CreateBranchAsync(name).ConfigureAwait(true);
            if (result.Succeeded)
            {
                NewBranchName = string.Empty;
                return $"已创建分支 {name}。";
            }
            throw ToOperationException(result);
        });
    }

    private async Task CheckoutAsync(GitBranchItemViewModel? item)
    {
        if (item is null) return;

        if (item.IsCurrent)
        {
            ErrorMessage = $"当前已经在分支 {item.Name} 上。";
            return;
        }

        await RunWriteAsync(async () =>
        {
            var result = await _branches.CheckoutAsync(item.Name).ConfigureAwait(true);
            if (result.Succeeded)
                return $"已切换到分支 {item.Name}。";
            throw ToOperationException(result);
        });
    }

    private async Task DeleteAsync(GitBranchItemViewModel? item)
    {
        if (item is null || item.IsCurrent) return;

        var message = item.HasUpstream
            ? $"将删除本地分支“{item.Name}”（上游：{item.UpstreamText}）。\n远程仓库不受影响。此操作无法撤销。"
            : $"将删除本地分支“{item.Name}”。\n此操作无法撤销。";
        if (!_dialogs.Confirm(message, "删除分支")) return;

        await RunWriteAsync(async () =>
        {
            var result = await _branches.DeleteBranchAsync(item.Name).ConfigureAwait(true);
            if (result.Succeeded)
                return $"已删除分支 {item.Name}。";
            throw ToOperationException(result);
        });
    }

    private async Task SetUpstreamAsync(GitBranchItemViewModel? item)
    {
        if (item is null || item.IsRemote) return;

        // 默认选同名远程分支；没有则让用户从远程列表里选一个。
        var candidate = _selectedRemote ?? RemoteBranches.FirstOrDefault(r => r.Name.EndsWith("/" + item.Name, StringComparison.Ordinal));
        if (candidate is null)
        {
            ErrorMessage = "没有可用的远程跟踪分支。请先 Fetch，或手动指定上游。";
            return;
        }

        await RunWriteAsync(async () =>
        {
            var result = await _branches.SetUpstreamAsync(item.Name, candidate.Name).ConfigureAwait(true);
            if (result.Succeeded)
                return $"已将 {item.Name} 的上游设置为 {candidate.Name}。";
            throw ToOperationException(result);
        });
    }

    private async Task FetchAsync(string? remoteName)
    {
        await RunWriteAsync(async () =>
        {
            var result = await _remotes.FetchAsync(remoteName).ConfigureAwait(true);
            if (result.Succeeded)
                return remoteName is null ? "Fetch 完成。" : $"Fetch {remoteName} 完成。";
            throw ToOperationException(result);
        });
    }

    private async Task PullAsync(string? remoteName)
    {
        await RunWriteAsync(async () =>
        {
            var result = await _remotes.PullAsync(remoteName).ConfigureAwait(true);
            if (result.Succeeded)
            {
                var pull = result.Value!;
                if (pull.HasConflicts)
                {
                    // 冲突不是失败：把冲突文件与恢复路径明确告知。
                    ErrorMessage = pull.Message + " 你也可以在源代码面板查看冲突文件，或使用“中止合并”恢复到 Pull 之前。";
                    return null;
                }
                return pull.Message;
            }
            throw ToOperationException(result);
        });
    }

    private async Task PushAsync(GitBranchItemViewModel? item)
    {
        if (item is not null && item.IsRemote)
        {
            ErrorMessage = "远程跟踪分支不能直接推送，请选择对应的本地分支。";
            return;
        }

        await RunWriteAsync(async () =>
        {
            if (item is null)
            {
                var result = await _remotes.PushCurrentAsync().ConfigureAwait(true);
                if (result.Succeeded) return result.Value!.Message;
                throw ToOperationException(result);
            }

            var remote = _selectedRemoteRepo?.Name;
            var push = await _remotes.PushAsync(item.Name, remote).ConfigureAwait(true);
            if (push.Succeeded) return push.Value!.Message;
            throw ToOperationException(push);
        });
    }

    private async Task AbortMergeAsync()
    {
        var message = "将放弃合并，把仓库重置到合并之前的状态（ORIG_HEAD）。\n工作区中未提交的更改也会被丢弃。此操作无法撤销。";
        if (!_dialogs.Confirm(message, "中止合并")) return;

        await RunWriteAsync(async () =>
        {
            var result = await _branches.AbortMergeAsync().ConfigureAwait(true);
            if (result.Succeeded)
                return "已中止合并，仓库已恢复到合并之前。";
            throw ToOperationException(result);
        });
    }

    // ───────────────────────── 内部 ─────────────────────────

    /// <summary>统一写操作包装：串行执行 → 成功后刷新分支列表并触发全模块快照刷新 → 失败显示原因。</summary>
    private async Task RunWriteAsync(Func<Task<string?>> action)
    {
        _ui.Post(() =>
        {
            IsLoading = true;
            ErrorMessage = null;
        });
        try
        {
            var message = await action().ConfigureAwait(true);
            _ui.Post(() =>
            {
                IsLoading = false;
                StatusMessage = message;
            });

            // 刷新分支列表 + 让 GitService 重读快照（面板/状态栏/角标/Diff 全部随之更新）。
            await LoadAsync().ConfigureAwait(true);
            if (_git.CurrentSessionId is not null)
                await _git.RefreshAsync().ConfigureAwait(true);
        }
        catch (GitOperationException ex)
        {
            _ui.Post(() =>
            {
                IsLoading = false;
                ErrorMessage = ex.Message;
            });
        }
        catch (Exception ex)
        {
            _ui.Post(() =>
            {
                IsLoading = false;
                ErrorMessage = $"操作发生未预期的错误：{ex.Message}";
            });
        }
    }

    private static GitOperationException ToOperationException<T>(GitOperationResult<T> result) =>
        new(result.ErrorKind, result.Message);

    private void UpdateCommandStates()
    {
        RefreshCommand.RaiseCanExecute();
        CreateBranchCommand.RaiseCanExecute();
        CheckoutCommand.RaiseCanExecute();
        DeleteCommand.RaiseCanExecute();
        SetUpstreamCommand.RaiseCanExecute();
        FetchCommand.RaiseCanExecute();
        PullCommand.RaiseCanExecute();
        PushCommand.RaiseCanExecute();
        PushCurrentCommand.RaiseCanExecute();
        AbortMergeCommand.RaiseCanExecute();
    }

    public void Dispose()
    {
        _events.GetEvent<GitOpenBranchesRequestedEvent>().Unsubscribe(_openBranchesToken);
        _events.GetEvent<GitIndicatorChangedEvent>().Unsubscribe(_snapshotToken);
        // 视图销毁：抬升代际让在途加载的结果被丢弃（不取消任务，避免服务层抛 OCE）
        _loadGeneration++;
    }
}

/// <summary>分支列表中的一行。</summary>
public sealed class GitBranchItemViewModel : BindableBase
{
    public GitBranchItemViewModel(GitBranchViewModel owner, GitBranchInfo info)
    {
        Owner = owner;
        Name = info.Name;
        DisplayName = info.DisplayName;
        IsRemote = info.IsRemote;
        IsCurrent = info.IsCurrent;
        ShortSha = string.IsNullOrEmpty(info.TipSha) ? string.Empty : info.TipSha!.Substring(0, Math.Min(7, info.TipSha.Length));
        HasUpstream = info.HasUpstream;
        UpstreamText = info.UpstreamName ?? string.Empty;
        SyncText = info.SyncText;
        HasSyncText = !string.IsNullOrEmpty(SyncText);

        CheckoutCommand = new DelegateCommand(() => owner.CheckoutCommand.Execute(this), () => !owner.IsLoading && !IsCurrent);
        DeleteCommand = new DelegateCommand(() => owner.DeleteCommand.Execute(this), () => !owner.IsLoading && !IsCurrent && !IsRemote);
        SetUpstreamCommand = new DelegateCommand(() => owner.SetUpstreamCommand.Execute(this), () => !owner.IsLoading && !IsRemote);
    }

    private GitBranchViewModel Owner { get; }

    public string Name { get; }
    public string DisplayName { get; }
    public bool IsRemote { get; }
    public bool IsCurrent { get; }
    public string ShortSha { get; }
    public bool HasUpstream { get; }
    public string UpstreamText { get; }
    public string SyncText { get; }
    public bool HasSyncText { get; }

    public DelegateCommand CheckoutCommand { get; }
    public DelegateCommand DeleteCommand { get; }
    public DelegateCommand SetUpstreamCommand { get; }
}

/// <summary>远程仓库列表中的一行。</summary>
public sealed class GitRemoteItemViewModel : BindableBase
{
    public GitRemoteItemViewModel(GitRemoteInfo info)
    {
        Name = info.Name;
        Url = info.Url;
        DisplayUrl = info.DisplayUrl;
    }

    public string Name { get; }
    public string Url { get; }
    public string DisplayUrl { get; }
}
