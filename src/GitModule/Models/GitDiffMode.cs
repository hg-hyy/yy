namespace GitModule.Models;

/// <summary>
/// 差异比较模式。所有 Diff 请求必须显式指定比较基准，不允许"只给路径就默认 HEAD 对磁盘"。
/// </summary>
public enum GitDiffMode
{
    /// <summary>HEAD → Index：暂存区差异，查看下一次提交将包含什么。</summary>
    HeadToIndex,

    /// <summary>Index → Worktree：未暂存差异，查看当前还未暂存的修改。</summary>
    IndexToWorktree,

    /// <summary>HEAD → Worktree：综合差异，查看工作区相对于最近提交的整体变化。</summary>
    HeadToWorktree,

    /// <summary>Commit A → Commit B：历史版本差异（A 为 null 时表示与空树比较，即整份新增）。</summary>
    CommitToCommit
}
