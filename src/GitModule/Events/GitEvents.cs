using GitModule.Models;
using Prism.Events;

namespace GitModule.Events;

/// <summary>其他模块（项目管理、工作区切换等）发布仓库或项目目录路径，Git 面板会向上查找并打开仓库。</summary>
public sealed class GitOpenRepositoryRequestedEvent : PubSubEvent<string>
{
}

/// <summary>Git 面板请求打开某个文件的差异视图（由阶段 3 订阅）。</summary>
public sealed class GitOpenDiffRequestedEvent : PubSubEvent<GitOpenDiffArgs>
{
}

/// <summary>Git 面板请求打开提交历史视图。</summary>
public sealed class GitOpenHistoryRequestedEvent : PubSubEvent<string?>
{
}

/// <summary>Git 面板请求打开分支管理视图（阶段 4）。</summary>
public sealed class GitOpenBranchesRequestedEvent : PubSubEvent<string?>
{
}

/// <summary>
/// 状态栏"更改数"点击：请求打开 Git 更改面板（源代码管理）。
/// 由 GitStatusIndicatorViewModel 发布，主窗口订阅后导航 ExplorerRegion。
/// </summary>
public sealed class GitOpenChangesPanelEvent : PubSubEvent
{
}

/// <summary>
/// 仓库状态摘要（ActivityBar 角标 / 状态栏数据源）。由 GitStatusIndicatorViewModel 在快照应用后发布。
/// 一次性广播，订阅方须早于本模块初始化完成（主窗口 ViewModel 在构造时即订阅）。
/// </summary>
public sealed class GitIndicatorChangedEvent : PubSubEvent<GitIndicatorInfo>
{
}

/// <summary>仓库状态摘要。HasRepository=false 表示没有打开仓库，UI 应隐藏 Git 状态显示。</summary>
public sealed record GitIndicatorInfo(bool HasRepository, string BranchText, int ChangeCount, bool HasConflicts, string ToolTip)
{
    public static readonly GitIndicatorInfo Empty = new(false, string.Empty, 0, false, string.Empty);
}
