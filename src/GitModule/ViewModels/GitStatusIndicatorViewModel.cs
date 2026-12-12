using System;
using System.Windows.Input;
using GitModule.Events;
using GitModule.Infrastructure;
using GitModule.Models;
using GitModule.Services;
using Prism.Commands;
using Prism.Events;
using Prism.Mvvm;

namespace GitModule.ViewModels;

/// <summary>
/// 状态栏分支/更改数，以及 ActivityBar 角标的数据源。
/// 与 Git 面板共用同一个服务快照，所以三处显示始终一致。没有远程同步信息时不显示任何同步状态。
/// 每次应用快照后发布 <see cref="GitIndicatorChangedEvent"/>（一次性广播）：
/// 主窗口 ViewModel 在模块初始化前就已订阅，角标与状态栏因此无需直接引用本模块的服务。
/// </summary>
public sealed class GitStatusIndicatorViewModel : BindableBase, IDisposable
{
    private readonly IGitService _git;
    private readonly IUiDispatcher _ui;
    private readonly IEventAggregator _events;
    private GitStatusSnapshot? _snapshot;

    public GitStatusIndicatorViewModel(IGitService git, IUiDispatcher ui, IEventAggregator events)
    {
        _git = git;
        _ui = ui;
        _events = events;
        _git.SnapshotChanged += OnSnapshotChanged;

        // 状态栏"更改数"点击 → 请求主窗口打开更改面板（源代码管理）。
        // 导航属于 Shell 职责，这里只发事件，不直接引用区域管理器。
        OpenChangesPanelCommand = new DelegateCommand(() =>
            _events.GetEvent<GitOpenChangesPanelEvent>().Publish());

        Apply(_git.CurrentSnapshot);
    }

    /// <summary>状态栏"更改数"点击命令（无仓库时按钮整体隐藏，命令始终可执行）。</summary>
    public ICommand OpenChangesPanelCommand { get; }

    public bool HasRepository => _snapshot is not null;

    public string BranchText => GitDisplay.BranchText(_snapshot);

    /// <summary>变化文件数（同一文件只计一次）。</summary>
    public int ChangeCount => _snapshot?.TotalChangeCount ?? 0;

    /// <summary>角标是否显示：有仓库且有更改。</summary>
    public bool HasBadge => ChangeCount > 0;

    /// <summary>角标文字，超过 99 显示 "99+"。</summary>
    public string BadgeText => ChangeCount > 99 ? "99+" : ChangeCount.ToString();

    public string ChangeCountText => _snapshot is null ? string.Empty : ChangeCount == 0 ? "无更改" : $"{ChangeCount} 个更改";

    /// <summary>是否有更改（控制状态栏更改数数字显隐：0 时只留图标作点击入口）。</summary>
    public bool HasChanges => ChangeCount > 0;

    /// <summary>状态栏更改数按钮的 ToolTip。</summary>
    public string ChangeCountToolTip
    {
        get
        {
            if (_snapshot is null) return string.Empty;
            var tip = $"{ChangeCountText}，点击打开更改面板";
            if (HasConflicts) tip += "（有未解决的冲突）";
            return tip;
        }
    }

    /// <summary>是否存在未解决的合并冲突。</summary>
    public bool HasConflicts => _snapshot?.HasConflicts ?? false;

    public string ToolTip => _snapshot is null
        ? string.Empty
        : $"{_snapshot.Repository.RootPath}\n{BranchText}，{ChangeCountText}";

    public void Dispose() => _git.SnapshotChanged -= OnSnapshotChanged;

    private void OnSnapshotChanged(object? sender, GitSnapshotChangedEventArgs e) =>
        _ui.Post(() => Apply(e.Snapshot));

    private void Apply(GitStatusSnapshot? snapshot)
    {
        if (snapshot is not null)
        {
            if (snapshot.SessionId != _git.CurrentSessionId) return;
            if (_snapshot is not null && _snapshot.SessionId == snapshot.SessionId && snapshot.Revision <= _snapshot.Revision) return;
        }

        _snapshot = snapshot;
        RaisePropertyChanged(nameof(HasRepository));
        RaisePropertyChanged(nameof(BranchText));
        RaisePropertyChanged(nameof(ChangeCount));
        RaisePropertyChanged(nameof(HasBadge));
        RaisePropertyChanged(nameof(BadgeText));
        RaisePropertyChanged(nameof(ChangeCountText));
        RaisePropertyChanged(nameof(HasChanges));
        RaisePropertyChanged(nameof(ChangeCountToolTip));
        RaisePropertyChanged(nameof(HasConflicts));
        RaisePropertyChanged(nameof(ToolTip));

        PublishIndicator();
    }

    /// <summary>向主窗口角标/状态栏广播当前摘要。UI 线程发布，保证订阅方直接更新绑定。</summary>
    private void PublishIndicator()
    {
        var info = _snapshot is null
            ? GitIndicatorInfo.Empty
            : new GitIndicatorInfo(true, BranchText, ChangeCount, _snapshot.HasConflicts, ToolTip);
        _events.GetEvent<GitIndicatorChangedEvent>().Publish(info);
    }
}
