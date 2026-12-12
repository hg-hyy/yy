using System;
using System.Collections.Generic;
using System.Threading;
using LibGit2Sharp;
using GitModule.Models;

namespace GitModule.Services;

/// <summary>把 LibGit2Sharp 的状态转换为稳定的应用模型。只读，不修改仓库。</summary>
public sealed class GitStatusService
{
    // 快照 Revision 单一来源：GitService / GitBranchService / GitRemoteService 的所有写操作
    // 都经本类生成 Revision，保证 VM 的"旧快照闸门"跨服务单调有效。
    private long _revision;

    public IReadOnlyList<GitFileChange> ReadChanges(Repository repo)
    {
        var options = new StatusOptions
        {
            IncludeUntracked = true,
            RecurseUntrackedDirs = true,
            IncludeIgnored = false,
            IncludeUnaltered = false,
            DetectRenamesInIndex = true,
            DetectRenamesInWorkDir = true
        };

        var status = repo.RetrieveStatus(options);
        var list = new List<GitFileChange>();
        foreach (var entry in status)
        {
            var change = Map(entry);
            if (change is not null) list.Add(change);
        }

        list.Sort((a, b) => string.CompareOrdinal(a.Path, b.Path));
        return list;
    }

    public GitStatusSnapshot Capture(Repository repo, GitRepositorySession session)
    {
        var changes = ReadChanges(repo);

        var unborn = repo.Info.IsHeadUnborn;
        var detached = repo.Info.IsHeadDetached;
        var branch = detached ? null : repo.Head.FriendlyName;
        var sha = unborn ? null : repo.Head.Tip?.Sha;
        var merging = repo.Info.CurrentOperation == CurrentOperation.Merge;

        // 上游与领先/落后：仅在配置了上游时计算（未 Fetch 时基于本地已知的远程引用，与 git 行为一致）。
        string? upstream = null;
        var ahead = 0;
        var behind = 0;
        if (!unborn && !detached && repo.Head.TrackedBranch is not null)
        {
            upstream = repo.Head.TrackedBranch.FriendlyName;
            var details = repo.Head.TrackingDetails;
            if (details is not null)
            {
                ahead = details.AheadBy ?? 0;
                behind = details.BehindBy ?? 0;
            }
        }

        return new GitStatusSnapshot(
            session.Id, Interlocked.Increment(ref _revision), session.Info,
            branch, sha, detached, unborn, merging,
            changes, DateTimeOffset.Now,
            upstream, ahead, behind);
    }

    private static GitFileChange? Map(StatusEntry entry)
    {
        var s = entry.State;
        if (s == FileStatus.Unaltered || s == FileStatus.Ignored || s == FileStatus.Nonexistent)
            return null;

        if (s.HasFlag(FileStatus.Conflicted))
            return new GitFileChange(entry.FilePath, null, null, GitChangeKind.None, GitChangeKind.None, true);

        var staged = MapStaged(s);
        var unstaged = MapUnstaged(s);
        if (staged == GitChangeKind.None && unstaged == GitChangeKind.None)
            return null;

        var stagedOld = staged == GitChangeKind.Renamed ? entry.HeadToIndexRenameDetails?.OldFilePath : null;
        var unstagedOld = unstaged == GitChangeKind.Renamed ? entry.IndexToWorkDirRenameDetails?.OldFilePath : null;

        return new GitFileChange(entry.FilePath, stagedOld, unstagedOld, staged, unstaged, false);
    }

    private static GitChangeKind MapStaged(FileStatus s)
    {
        if (s.HasFlag(FileStatus.RenamedInIndex)) return GitChangeKind.Renamed;
        if (s.HasFlag(FileStatus.NewInIndex)) return GitChangeKind.Added;
        if (s.HasFlag(FileStatus.DeletedFromIndex)) return GitChangeKind.Deleted;
        if (s.HasFlag(FileStatus.TypeChangeInIndex)) return GitChangeKind.TypeChanged;
        if (s.HasFlag(FileStatus.ModifiedInIndex)) return GitChangeKind.Modified;
        return GitChangeKind.None;
    }

    private static GitChangeKind MapUnstaged(FileStatus s)
    {
        if (s.HasFlag(FileStatus.RenamedInWorkdir)) return GitChangeKind.Renamed;
        if (s.HasFlag(FileStatus.NewInWorkdir)) return GitChangeKind.Untracked;
        if (s.HasFlag(FileStatus.DeletedFromWorkdir)) return GitChangeKind.Deleted;
        if (s.HasFlag(FileStatus.TypeChangeInWorkdir)) return GitChangeKind.TypeChanged;
        if (s.HasFlag(FileStatus.ModifiedInWorkdir)) return GitChangeKind.Modified;
        if (s.HasFlag(FileStatus.Unreadable)) return GitChangeKind.Unreadable;
        return GitChangeKind.None;
    }
}
