using System;
using System.Collections.Generic;

namespace GitModule.Models;

/// <summary>
/// 提交列表中的一条记录。父提交 SHA 用于"与上一个提交比较"和提交图。
/// </summary>
public sealed record GitCommitInfo(
    string Sha,
    string ShortSha,
    string Message,
    string Summary,
    string AuthorName,
    string AuthorEmail,
    DateTimeOffset AuthorWhen,
    IReadOnlyList<string> ParentShas)
{
    public bool IsMerge => ParentShas.Count > 1;

    /// <summary>首个父提交（不存在时为 null，即根提交）。</summary>
    public string? FirstParentSha => ParentShas.Count > 0 ? ParentShas[0] : null;
}

/// <summary>提交详情中的单个文件变化（相对于首个父提交）。</summary>
public sealed record GitCommitChange(string Path, string? OldPath, GitChangeKind Kind)
{
    public string FileName
    {
        get
        {
            var i = Path.LastIndexOf('/');
            return i < 0 ? Path : Path.Substring(i + 1);
        }
    }

    public string DirectoryPath
    {
        get
        {
            var i = Path.LastIndexOf('/');
            return i < 0 ? string.Empty : Path.Substring(0, i);
        }
    }
}

/// <summary>单个提交的详情：提交信息 + 相对首个父提交的变化文件列表。</summary>
public sealed record GitCommitDetail(GitCommitInfo Commit, IReadOnlyList<GitCommitChange> Changes);
