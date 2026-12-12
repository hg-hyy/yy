namespace GitModule.Models;

/// <param name="RootPath">工作目录根路径（已规范化，无末尾分隔符）。</param>
/// <param name="GitDirectory">实际 git 目录（普通仓库为 .git，worktree 为 .git/worktrees/xxx）。</param>
/// <param name="DisplayName">用于界面显示的仓库名。</param>
public sealed record GitRepositoryInfo(string RootPath, string GitDirectory, string DisplayName);
