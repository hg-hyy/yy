using System;
using System.Collections.Generic;
using System.Linq;

namespace GitModule.Models;

/// <summary>
/// 某一时刻的仓库状态快照（不可变）。UI、角标、状态栏都应只从快照取数据，
/// 并用 <see cref="SessionId"/> 丢弃属于旧仓库的快照，用 <see cref="Revision"/> 丢弃过期快照。
/// </summary>
public sealed class GitStatusSnapshot
{
    public GitStatusSnapshot(
        long sessionId,
        long revision,
        GitRepositoryInfo repository,
        string? branchName,
        string? headSha,
        bool isDetachedHead,
        bool isUnborn,
        bool isMergeInProgress,
        IReadOnlyList<GitFileChange> changes,
        DateTimeOffset capturedAt,
        string? upstreamBranchName = null,
        int aheadBy = 0,
        int behindBy = 0)
    {
        SessionId = sessionId;
        Revision = revision;
        Repository = repository;
        BranchName = branchName;
        HeadSha = headSha;
        IsDetachedHead = isDetachedHead;
        IsUnborn = isUnborn;
        IsMergeInProgress = isMergeInProgress;
        Changes = changes;
        CapturedAt = capturedAt;
        UpstreamBranchName = upstreamBranchName;
        AheadBy = aheadBy;
        BehindBy = behindBy;

        StagedChanges = changes.Where(c => c.HasStagedChange).ToList();
        UnstagedChanges = changes.Where(c => c.HasUnstagedChange).ToList();
        Conflicts = changes.Where(c => c.IsConflicted).ToList();
    }

    public long SessionId { get; }
    public long Revision { get; }
    public GitRepositoryInfo Repository { get; }

    /// <summary>当前分支名；游离 HEAD 时为 null。</summary>
    public string? BranchName { get; }

    /// <summary>HEAD 指向的提交；尚无任何提交时为 null。</summary>
    public string? HeadSha { get; }

    public bool IsDetachedHead { get; }

    /// <summary>仓库刚初始化、还没有任何提交。</summary>
    public bool IsUnborn { get; }

    public bool IsMergeInProgress { get; }

    /// <summary>所有变化文件（每个路径一项）。</summary>
    public IReadOnlyList<GitFileChange> Changes { get; }

    /// <summary>"暂存的更改"列表。</summary>
    public IReadOnlyList<GitFileChange> StagedChanges { get; }

    /// <summary>"更改"列表（含未跟踪文件）。</summary>
    public IReadOnlyList<GitFileChange> UnstagedChanges { get; }

    public IReadOnlyList<GitFileChange> Conflicts { get; }

    public bool HasConflicts => Conflicts.Count > 0;

    /// <summary>变化文件总数（同一文件只计一次），用于 ActivityBar 角标。</summary>
    public int TotalChangeCount => Changes.Count;

    public DateTimeOffset CapturedAt { get; }

    /// <summary>当前分支的上游分支（未配置或游离 HEAD 时为 null）。</summary>
    public string? UpstreamBranchName { get; }

    /// <summary>相对上游领先的提交数（未配置上游时为 0）。</summary>
    public int AheadBy { get; }

    /// <summary>相对上游落后的提交数（未配置上游时为 0）。</summary>
    public int BehindBy { get; }

    /// <summary>同步状态文字；没有上游时为空字符串——不显示误导性的同步状态。</summary>
    public string SyncText
    {
        get
        {
            if (string.IsNullOrEmpty(UpstreamBranchName)) return string.Empty;
            if (AheadBy == 0 && BehindBy == 0) return "已同步";
            if (BehindBy == 0) return $"领先 {AheadBy} 个提交";
            if (AheadBy == 0) return $"落后 {BehindBy} 个提交";
            return $"领先 {AheadBy} / 落后 {BehindBy}";
        }
    }
}
