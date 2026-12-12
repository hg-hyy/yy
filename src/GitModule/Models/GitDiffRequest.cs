namespace GitModule.Models;

/// <summary>
/// 一次差异请求。比较基准是显式的：<see cref="Mode"/> + 文件路径（重命名时附旧路径）+ 历史比较的两个提交 SHA。
/// </summary>
public sealed record GitDiffRequest(
    string Path,
    string? OldPath,
    GitDiffMode Mode,
    string? FromSha = null,
    string? ToSha = null)
{
    /// <summary>暂存区差异：HEAD 对 Index。</summary>
    public static GitDiffRequest Staged(string path, string? oldPath = null) =>
        new(path, oldPath, GitDiffMode.HeadToIndex);

    /// <summary>未暂存差异：Index 对 Worktree。</summary>
    public static GitDiffRequest Unstaged(string path, string? oldPath = null) =>
        new(path, oldPath, GitDiffMode.IndexToWorktree);

    /// <summary>综合差异：HEAD 对 Worktree（冲突文件也走此模式，并附带冲突提示）。</summary>
    public static GitDiffRequest HeadToWorktree(string path, string? oldPath = null) =>
        new(path, oldPath, GitDiffMode.HeadToWorktree);

    /// <summary>历史差异：两个提交之间。fromSha 为空表示与空树比较（首次提交）。</summary>
    public static GitDiffRequest BetweenCommits(string path, string? fromSha, string toSha, string? oldPath = null) =>
        new(path, oldPath, GitDiffMode.CommitToCommit, fromSha, toSha);
}
