namespace GitModule.Models;

/// <summary>
/// 应用层的文件变化类型。由服务层从 LibGit2Sharp 的 FileStatus 转换而来，UI 不应直接依赖 FileStatus。
/// 冲突不是一种变化类型，而是 <see cref="GitFileChange.IsConflicted"/> 标记。
/// </summary>
public enum GitChangeKind
{
    None = 0,
    Added,
    Modified,
    Deleted,
    Renamed,
    TypeChanged,
    Untracked,
    Unreadable
}
