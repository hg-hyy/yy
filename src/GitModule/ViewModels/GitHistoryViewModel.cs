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
/// 提交历史视图。列表加载后，选中提交即读取相对首个父提交的变化文件；
/// 双击文件按"基准提交 → 选中提交"打开 Diff。基准提交可通过右键"选为比较基准"设置，
/// 从而实现任意两个提交之间的比较。所有内容来自 <see cref="IGitHistoryService"/>，不直接访问仓库。
/// </summary>
public sealed class GitHistoryViewModel : BindableBase, INavigationAware, IDisposable
{
    private readonly IGitHistoryService _history;
    private readonly IGitService _git;
    private readonly IUiDispatcher _ui;
    private readonly IRegionManager _regionManager;
    private readonly IEventAggregator _events;
    private readonly SubscriptionToken _openHistoryToken;

    // 加载代际：重复加载（连点"查看所有提交"、来回导航）时只接受最新一轮的结果，旧轮次跑完直接丢弃。
    // 不用 CancellationTokenSource 取消在途任务——取消会让服务层抛 OperationCanceledException
    // （VS 首次异常中断的噪音来源，与分支弹窗"..."按钮同源），而读取很快，跑完即可。
    private int _loadGeneration;
    private GitCommitItemViewModel? _selected;
    private GitCommitItemViewModel? _compareBase;
    private bool _isLoading;
    private bool _isLoadingDetail;
    private string? _errorMessage;

    public GitHistoryViewModel(
        IGitHistoryService history,
        IGitService git,
        IUiDispatcher ui,
        IRegionManager regionManager,
        IEventAggregator events)
    {
        _history = history;
        _git = git;
        _ui = ui;
        _regionManager = regionManager;
        _events = events;

        Commits = new ObservableCollection<GitCommitItemViewModel>();
        DetailChanges = new ObservableCollection<GitCommitItemFileViewModel>();

        RefreshCommand = new DelegateCommand(() => _ = LoadHistoryAsync(), () => !IsLoading);
        ClearCompareBaseCommand = new DelegateCommand(() => CompareBase = null, () => CompareBase is not null);

        _openHistoryToken = events.GetEvent<GitOpenHistoryRequestedEvent>()
            .Subscribe(ignored =>
            {
                _regionManager.RequestNavigate("ContentRegion", GitViewNames.GitHistory, r =>
                {
                    if (r.Success == true && r.Exception == null)
                        _ = LoadHistoryAsync();
                });
            }, ThreadOption.PublisherThread);
    }

    // ───────────────────────── 绑定状态 ─────────────────────────

    public ObservableCollection<GitCommitItemViewModel> Commits { get; }

    public ObservableCollection<GitCommitItemFileViewModel> DetailChanges { get; }

    public GitCommitItemViewModel? Selected
    {
        get => _selected;
        set
        {
            if (SetProperty(ref _selected, value))
                _ = LoadDetailAsync(value);
        }
    }

    /// <summary>比较基准提交。设置后，文件 Diff 按 基准 → 选中提交 进行比较。</summary>
    public GitCommitItemViewModel? CompareBase
    {
        get => _compareBase;
        set
        {
            if (SetProperty(ref _compareBase, value))
            {
                var old = Commits.FirstOrDefault(c => c.IsCompareBase);
                RaisePropertyChanged(nameof(HasCompareBase));
                RaisePropertyChanged(nameof(CompareBaseText));
                ((DelegateCommand)ClearCompareBaseCommand).RaiseCanExecuteChanged();
                old?.RaiseCompareBaseChanged();
                _compareBase?.RaiseCompareBaseChanged();
                RaisePropertyChanged(nameof(DetailCompareText));
                // 基准变化会改变每个文件的 Diff 语义，重新加载当前详情。
                _ = LoadDetailAsync(_selected);
            }
        }
    }

    public bool HasCompareBase => _compareBase is not null;

    public string CompareBaseText => _compareBase is null
        ? string.Empty
        : $"比较基准：{_compareBase.ShortSha} {_compareBase.Summary}";

    public bool IsLoading
    {
        get => _isLoading;
        private set
        {
            if (SetProperty(ref _isLoading, value))
            {
                RaisePropertyChanged(nameof(HasCommits));
                RaisePropertyChanged(nameof(IsEmpty));
                ((DelegateCommand)RefreshCommand).RaiseCanExecuteChanged();
            }
        }
    }

    public bool IsLoadingDetail
    {
        get => _isLoadingDetail;
        private set => SetProperty(ref _isLoadingDetail, value);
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

    public bool HasCommits => Commits.Count > 0;

    /// <summary>仓库已打开、没有提交（ unborn HEAD ）。</summary>
    public bool IsEmpty => !IsLoading && !HasError && _git.CurrentSessionId is not null && Commits.Count == 0;

    public string? DetailSummary => _selected?.Summary ?? string.Empty;

    public string? DetailMeta => _selected is null
        ? string.Empty
        : $"{_selected.Sha}  ·  {_selected.AuthorName}  ·  {_selected.WhenText}";

    /// <summary>当前文件列表的比较基准说明（详情标题用）。</summary>
    public string DetailCompareText
    {
        get
        {
            if (_selected is null) return string.Empty;
            var from = _compareBase?.ShortSha ?? _selected.FirstParentShortSha ?? "空树";
            return $"{from} → {_selected.ShortSha}";
        }
    }

    public DelegateCommand RefreshCommand { get; }
    public DelegateCommand ClearCompareBaseCommand { get; }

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
        _ = LoadHistoryAsync();
    }

    // ───────────────────────── 加载 ─────────────────────────

    public async Task LoadHistoryAsync()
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
            Commits.Clear();
            DetailChanges.Clear();
            _selected = null;
            RaisePropertyChanged(nameof(Selected));
            RaisePropertyChanged(nameof(DetailSummary));
            RaisePropertyChanged(nameof(DetailMeta));
            RaisePropertyChanged(nameof(DetailCompareText));
        });

        try
        {
            var result = await _history.GetHistoryAsync(200).ConfigureAwait(true);
            if (generation != _loadGeneration) return;   // 已被更新的加载取代，丢弃本轮结果

            if (!result.Succeeded)
            {
                _ui.Post(() =>
                {
                    IsLoading = false;
                    if (result.ErrorKind != GitErrorKind.StaleSession)
                        ErrorMessage = result.Message;
                });
                return;
            }

            var items = result.Value!.Select(c => new GitCommitItemViewModel(this, c)).ToList();
            _ui.Post(() =>
            {
                foreach (var item in items) Commits.Add(item);

                // 顺序重要：先填集合再收 IsLoading，否则 IsEmpty 会在 Count==0 的瞬间被求值并
                // 一直停留在 true（空状态盖住列表——实测"提交历史显示还没有提交"）。
                IsLoading = false;
                RaisePropertyChanged(nameof(HasCommits));
                RaisePropertyChanged(nameof(IsEmpty));

                if (Commits.Count > 0) Selected = Commits[0];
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
                ErrorMessage = $"读取提交历史时发生未预期的错误：{ex.Message}";
            });
        }
    }

    private async Task LoadDetailAsync(GitCommitItemViewModel? commit)
    {
        RaisePropertyChanged(nameof(DetailSummary));
        RaisePropertyChanged(nameof(DetailMeta));
        RaisePropertyChanged(nameof(DetailCompareText));
        DetailChanges.Clear();

        if (commit is null) return;

        IsLoadingDetail = true;
        try
        {
            var result = await _history.GetCommitDetailAsync(commit.Sha).ConfigureAwait(true);

            _ui.Post(() =>
            {
                IsLoadingDetail = false;
                if (!result.Succeeded)
                {
                    if (result.ErrorKind != GitErrorKind.StaleSession)
                        ErrorMessage = result.Message;
                    return;
                }

                ErrorMessage = null;
                foreach (var change in result.Value!.Changes)
                    DetailChanges.Add(new GitCommitItemFileViewModel(this, change, commit));
            });
        }
        catch (Exception ex)
        {
            _ui.Post(() =>
            {
                IsLoadingDetail = false;
                ErrorMessage = $"读取提交详情时发生未预期的错误：{ex.Message}";
            });
        }
    }

    internal void OpenFileDiff(GitCommitItemFileViewModel item)
    {
        if (item is null) return;

        var fromSha = _compareBase?.Sha ?? item.Commit.FirstParentSha;
        var toSha = item.Commit.Sha;

        var args = new GitOpenDiffArgs(item.Path, item.OldPath, GitFileSide.Unstaged, fromSha, toSha, item.Kind);
        _events.GetEvent<GitOpenDiffRequestedEvent>().Publish(args);
    }

    public void Dispose()
    {
        _events.GetEvent<GitOpenHistoryRequestedEvent>().Unsubscribe(_openHistoryToken);
        // 视图销毁：抬升代际让在途加载的结果被丢弃（不取消任务，避免服务层抛 OCE）
        _loadGeneration++;
    }
}

/// <summary>提交列表中的一行。</summary>
public sealed class GitCommitItemViewModel : BindableBase
{
    public GitCommitItemViewModel(GitHistoryViewModel owner, GitCommitInfo info)
    {
        Owner = owner;
        Sha = info.Sha;
        ShortSha = info.ShortSha;
        Summary = info.Summary;
        FullMessage = info.Message;
        AuthorName = info.AuthorName;
        WhenText = FormatWhen(info.AuthorWhen);
        FirstParentSha = info.FirstParentSha;
        FirstParentShortSha = FirstParentSha is null ? null : Short(FirstParentSha);
        IsMerge = info.IsMerge;

        SetCompareBaseCommand = new DelegateCommand(
            () => owner.CompareBase = owner.CompareBase == this ? null : this);
    }

    private GitHistoryViewModel Owner { get; }

    public string Sha { get; }
    public string ShortSha { get; }
    public string Summary { get; }

    /// <summary>完整提交注释（含正文），列表悬浮时以 ToolTip 显示。</summary>
    public string FullMessage { get; }
    public string AuthorName { get; }
    public string WhenText { get; }
    public string? FirstParentSha { get; }
    public string? FirstParentShortSha { get; }
    public bool IsMerge { get; }

    public bool IsCompareBase => Owner.CompareBase == this;

    public DelegateCommand SetCompareBaseCommand { get; }

    internal void RaiseCompareBaseChanged() => RaisePropertyChanged(nameof(IsCompareBase));

    private static string Short(string sha) => sha.Length > 7 ? sha.Substring(0, 7) : sha;

    private static string FormatWhen(DateTimeOffset when)
    {
        var local = when.ToLocalTime();
        var days = (DateTime.Now - local).TotalDays;
        if (days < 1) return local.ToString("今天 HH:mm");
        if (days < 2) return local.ToString("昨天 HH:mm");
        return local.ToString("yyyy-MM-dd HH:mm");
    }
}

/// <summary>提交详情中的一行文件变化。</summary>
public sealed class GitCommitItemFileViewModel : BindableBase
{
    private readonly DelegateCommand _openDiff;

    public GitCommitItemFileViewModel(GitHistoryViewModel owner, GitCommitChange change, GitCommitItemViewModel commit)
    {
        Owner = owner;
        Path = change.Path;
        OldPath = change.OldPath;
        Kind = change.Kind;
        Commit = commit;
        FileName = change.FileName;
        DirectoryPath = change.DirectoryPath;
        (StatusLetter, StatusColor) = Describe(change.Kind);
        _openDiff = new DelegateCommand(() => owner.OpenFileDiff(this));
    }

    private GitHistoryViewModel Owner { get; }

    public string Path { get; }
    public string? OldPath { get; }
    public GitChangeKind Kind { get; }
    public GitCommitItemViewModel Commit { get; }
    public string FileName { get; }
    public string DirectoryPath { get; }
    public string StatusLetter { get; }
    public string StatusColor { get; }

    public System.Windows.Input.ICommand OpenDiffCommand => _openDiff;

    private static (string Letter, string Color) Describe(GitChangeKind kind) => kind switch
    {
        GitChangeKind.Added => ("A", "#73C991"),
        GitChangeKind.Modified => ("M", "#E2C08D"),
        GitChangeKind.Deleted => ("D", "#C74E39"),
        GitChangeKind.Renamed => ("R", "#73C991"),
        GitChangeKind.TypeChanged => ("T", "#E2C08D"),
        GitChangeKind.Untracked => ("U", "#73C991"),
        _ => ("", "#CCCCCC")
    };
}
