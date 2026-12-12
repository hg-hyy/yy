using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using GitModule.Models;
using LibGit2Sharp;

namespace GitModule.Services;

/// <summary>分支列表：本地分支与远程跟踪分支分组。</summary>
public sealed record GitBranchList(
    IReadOnlyList<GitBranchInfo> Local,
    IReadOnlyList<GitBranchInfo> RemoteTracking,
    string? CurrentName,
    bool HasRemotes);

/// <summary>
/// 分支管理服务。规则（与设计方案阶段 4 对应）：
/// - 创建重名分支 → BranchAlreadyExists；切换/删除不存在的分支 → BranchNotFound；
/// - 不允许删除当前分支 → BranchIsCurrent；
/// - 切换分支按 git 语义：不冲突的未提交更改可随身携带，冲突则整体拒绝（CheckoutConflict），
///   不静默覆盖用户工作区；
/// - 上游与领先/落后按本地已知的远程引用计算（未 Fetch 时与 git 行为一致）。
/// </summary>
public interface IGitBranchService
{
    Task<GitOperationResult<GitBranchList>> GetBranchesAsync(CancellationToken cancellationToken = default);

    /// <summary>创建分支。startPoint 为空基于当前 HEAD；unborn HEAD 必须提供 startPoint。</summary>
    Task<GitOperationResult<GitStatusSnapshot>> CreateBranchAsync(string name, string? startPoint = null, CancellationToken cancellationToken = default);

    /// <summary>切换分支（本地或远程跟踪分支；远程分支会自动创建本地跟踪分支）。</summary>
    Task<GitOperationResult<GitStatusSnapshot>> CheckoutAsync(string name, CancellationToken cancellationToken = default);

    Task<GitOperationResult<GitStatusSnapshot>> DeleteBranchAsync(string name, bool force = false, CancellationToken cancellationToken = default);

    /// <summary>为本地分支设置上游（upstream 形如 "origin/main"）。</summary>
    Task<GitOperationResult<GitStatusSnapshot>> SetUpstreamAsync(string branch, string upstream, CancellationToken cancellationToken = default);

    /// <summary>中止进行中的合并：Reset --hard 到 ORIG_HEAD。调用方负责二次确认（不可逆）。</summary>
    Task<GitOperationResult<GitStatusSnapshot>> AbortMergeAsync(CancellationToken cancellationToken = default);
}

public sealed class GitBranchService : IGitBranchService
{
    private readonly GitOperationRunner _runner;
    private readonly GitStatusService _status;

    public GitBranchService(GitOperationRunner runner, GitStatusService status)
    {
        _runner = runner;
        _status = status;
    }

    public Task<GitOperationResult<GitBranchList>> GetBranchesAsync(CancellationToken cancellationToken = default) =>
        _runner.RunAsync("读取分支", (repo, session, token) =>
        {
            token.ThrowIfCancellationRequested();
            return BuildBranchList(repo);
        }, cancellationToken);

    public Task<GitOperationResult<GitStatusSnapshot>> CreateBranchAsync(string name, string? startPoint = null, CancellationToken cancellationToken = default)
    {
        var normalized = NormalizeBranchName(name);
        if (normalized is null)
            return Task.FromResult(GitOperationResult<GitStatusSnapshot>.Fail(GitErrorKind.InvalidArgument, "分支名不能为空。"));

        return _runner.RunAsync<GitStatusSnapshot>("创建分支", (repo, session, token) =>
        {
            if (repo.Branches[normalized] is not null)
                throw new GitOperationException(GitErrorKind.BranchAlreadyExists, $"分支已存在：{normalized}");

            var commit = ResolveStartPoint(repo, startPoint);
            if (commit is null)
                throw new GitOperationException(GitErrorKind.InvalidArgument,
                    "仓库还没有任何提交，请先创建初始提交，或指定一个起始提交。");

            token.ThrowIfCancellationRequested();
            var branch = repo.CreateBranch(normalized, commit);
            var snapshot = _status.Capture(repo, session);
            return snapshot;
        }, cancellationToken);
    }

    public Task<GitOperationResult<GitStatusSnapshot>> CheckoutAsync(string name, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(name))
            return Task.FromResult(GitOperationResult<GitStatusSnapshot>.Fail(GitErrorKind.InvalidArgument, "未指定要切换的分支。"));

        return _runner.RunAsync<GitStatusSnapshot>("切换分支", (repo, session, token) =>
        {
            var branch = FindBranch(repo, name)
                ?? throw new GitOperationException(GitErrorKind.BranchNotFound, $"分支不存在：{name}");

            token.ThrowIfCancellationRequested();

            try
            {
                // 默认（非 Force）策略与 git 一致：不冲突的未提交更改随身携带，冲突则拒绝。
                var options = new CheckoutOptions();
                Commands.Checkout(repo, branch, options);
            }
            catch (CheckoutConflictException ex)
            {
                throw new GitOperationException(GitErrorKind.CheckoutConflict,
                    $"切换被拒绝：工作区存在未提交更改，与目标分支冲突（{ex.Message}）。请先提交、暂存或放弃这些更改。");
            }
            catch (LibGit2SharpException ex)
            {
                throw new GitOperationException(GitErrorKind.RepositoryError, $"切换分支失败：{ex.Message}");
            }

            var snapshot = _status.Capture(repo, session);
            return snapshot;
        }, cancellationToken);
    }

    public Task<GitOperationResult<GitStatusSnapshot>> DeleteBranchAsync(string name, bool force = false, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(name))
            return Task.FromResult(GitOperationResult<GitStatusSnapshot>.Fail(GitErrorKind.InvalidArgument, "未指定要删除的分支。"));

        return _runner.RunAsync<GitStatusSnapshot>("删除分支", (repo, session, token) =>
        {
            var branch = repo.Branches[name];
            if (branch is null)
                throw new GitOperationException(GitErrorKind.BranchNotFound, $"分支不存在：{name}");

            if (branch.IsCurrentRepositoryHead)
                throw new GitOperationException(GitErrorKind.BranchIsCurrent, "不能删除当前分支，请先切换到其他分支。");

            token.ThrowIfCancellationRequested();

            try
            {
                repo.Branches.Remove(branch);
            }
            catch (LibGit2SharpException ex) when (!force)
            {
                // 未合并分支：明确告知需要用强制删除，不静默失败。
                throw new GitOperationException(GitErrorKind.UncommittedChanges,
                    $"分支未合并到当前分支（{ex.Message}）。如确认丢弃，请使用强制删除。");
            }

            var snapshot = _status.Capture(repo, session);
            return snapshot;
        }, cancellationToken);
    }

    public Task<GitOperationResult<GitStatusSnapshot>> SetUpstreamAsync(string branch, string upstream, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(branch) || string.IsNullOrWhiteSpace(upstream))
            return Task.FromResult(GitOperationResult<GitStatusSnapshot>.Fail(GitErrorKind.InvalidArgument, "未指定分支或上游。"));

        return _runner.RunAsync<GitStatusSnapshot>("设置上游", (repo, session, token) =>
        {
            var local = repo.Branches[branch]
                ?? throw new GitOperationException(GitErrorKind.BranchNotFound, $"本地分支不存在：{branch}");

            // 接受 "origin/main" 或 "refs/remotes/origin/main" 两种写法。
            var canonical = upstream.StartsWith("refs/", StringComparison.Ordinal)
                ? upstream
                : "refs/remotes/" + upstream;
            var tracking = repo.Branches[canonical]
                ?? throw new GitOperationException(GitErrorKind.BranchNotFound,
                    $"找不到远程跟踪分支：{upstream}（请先 Fetch 让远程分支可见）。");

            token.ThrowIfCancellationRequested();
            // BranchUpdater.TrackedBranch 接收规范名（refs/remotes/...）。
            repo.Branches.Update(local, b => b.TrackedBranch = tracking.CanonicalName);

            var snapshot = _status.Capture(repo, session);
            return snapshot;
        }, cancellationToken);
    }

    public Task<GitOperationResult<GitStatusSnapshot>> AbortMergeAsync(CancellationToken cancellationToken = default) =>
        _runner.RunAsync<GitStatusSnapshot>("中止合并", (repo, session, token) =>
        {
            if (repo.Info.CurrentOperation != CurrentOperation.Merge)
                throw new GitOperationException(GitErrorKind.InvalidArgument, "当前没有进行中的合并。");

            var origHead = repo.Refs["ORIG_HEAD"];
            var target = origHead?.ResolveToDirectReference()?.Target as Commit
                ?? throw new GitOperationException(GitErrorKind.RepositoryError, "找不到 ORIG_HEAD，无法安全中止合并。");

            token.ThrowIfCancellationRequested();
            repo.Reset(ResetMode.Hard, target);

            var snapshot = _status.Capture(repo, session);
            return snapshot;
        }, cancellationToken);

    // ───────────────────────── 内部 ─────────────────────────

    private static string? NormalizeBranchName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return null;
        var trimmed = name.Trim();
        // 去掉用户可能粘贴的 refs/heads/ 前缀。
        const string prefix = "refs/heads/";
        if (trimmed.StartsWith(prefix, StringComparison.Ordinal)) trimmed = trimmed.Substring(prefix.Length);
        return trimmed.Length == 0 ? null : trimmed;
    }

    private static Commit? ResolveStartPoint(Repository repo, string? startPoint)
    {
        if (string.IsNullOrWhiteSpace(startPoint))
            return repo.Info.IsHeadUnborn ? null : repo.Head.Tip;

        // 依次尝试：分支名 → 完整/短 SHA → 引用。
        var branch = repo.Branches[startPoint];
        if (branch?.Tip is not null) return branch.Tip;

        return repo.Lookup<Commit>(startPoint);
    }

    private static Branch? FindBranch(Repository repo, string name)
    {
        // 本地优先；其次是远程跟踪分支（Checkout 会自动创建本地跟踪分支）。
        return repo.Branches[name]
            ?? repo.Branches["refs/remotes/" + name];
    }

    private static GitBranchList BuildBranchList(Repository repo)
    {
        var current = repo.Info.IsHeadDetached ? null : repo.Head.FriendlyName;

        var local = new List<GitBranchInfo>();
        foreach (var branch in repo.Branches.Where(b => !b.IsRemote))
        {
            var isCurrent = !repo.Info.IsHeadDetached && branch.IsCurrentRepositoryHead;
            local.Add(Describe(branch, isRemote: false, isCurrent));
        }

        var remoteTracking = new List<GitBranchInfo>();
        foreach (var branch in repo.Branches.Where(b => b.IsRemote))
        {
            remoteTracking.Add(Describe(branch, isRemote: true, isCurrent: false));
        }

        local.Sort((a, b) =>
        {
            if (a.IsCurrent != b.IsCurrent) return a.IsCurrent ? -1 : 1;
            return string.CompareOrdinal(a.Name, b.Name);
        });
        remoteTracking.Sort((a, b) => string.CompareOrdinal(a.DisplayName, b.DisplayName));

        return new GitBranchList(local, remoteTracking, current, repo.Network.Remotes.Any());
    }

    private static GitBranchInfo Describe(Branch branch, bool isRemote, bool isCurrent)
    {
        string? upstreamName = null;
        string? upstreamTip = null;
        var ahead = 0;
        var behind = 0;

        var tracked = branch.TrackedBranch;
        if (tracked is not null)
        {
            upstreamName = tracked.FriendlyName;
            upstreamTip = tracked.Tip?.Sha;
            var details = branch.TrackingDetails;
            if (details is not null)
            {
                ahead = details.AheadBy ?? 0;
                behind = details.BehindBy ?? 0;
            }
        }

        return new GitBranchInfo(
            branch.FriendlyName,
            branch.CanonicalName,
            branch.Tip?.Sha,
            isRemote,
            isCurrent,
            upstreamName,
            upstreamTip,
            ahead,
            behind);
    }
}
