namespace GitModule.Models;

/// <summary>
/// 用户在源代码管理面板双击文件时发布的请求。阶段 3 的 Diff 视图订阅它：
/// Staged → HEAD 对 Index；Unstaged → Index 对 Worktree；Conflict → 冲突处理（不是普通 Diff）。
/// FromSha/ToSha 非空表示历史提交比较（CommitToCommit）。
/// </summary>
public sealed record GitOpenDiffArgs(string Path, string? OldPath, GitFileSide Side, string? FromSha = null, string? ToSha = null, GitChangeKind Kind = GitChangeKind.None);
