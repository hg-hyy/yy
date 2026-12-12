using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using GitModule.Infrastructure;
using GitModule.Models;
using LibGit2Sharp;
using LibGit2Sharp.Handlers;

namespace GitModule.Services;

/// <summary>
/// 远程同步服务：Fetch / Pull / Push / 远程列表 / 上游配置。
/// 凭据只经 <see cref="IGitCredentialProvider"/> 在内存中传递，日志绝不记录密码或令牌
/// （只记录脱敏后的 URL）。未提供凭据时操作以明确的 AuthenticationFailed 失败，不挂住不重试。
/// </summary>
public interface IGitRemoteService
{
    Task<GitOperationResult<IReadOnlyList<GitRemoteInfo>>> GetRemotesAsync(CancellationToken cancellationToken = default);

    /// <summary>Fetch 指定远程（为空取 origin 或唯一远程）。</summary>
    Task<GitOperationResult<GitStatusSnapshot>> FetchAsync(string? remoteName = null, CancellationToken cancellationToken = default);

    /// <summary>
    /// Pull：Fetch + 合并进当前分支。产生冲突时返回成功的结果但 HasConflicts=true，
    /// 快照中含冲突文件——调用方据此引导用户解决或中止，而不是当成普通失败。
    /// </summary>
    Task<GitOperationResult<GitPullResult>> PullAsync(string? remoteName = null, CancellationToken cancellationToken = default);

    /// <summary>Push 本地分支到远程。setUpstream=true 时同时配置上游跟踪。</summary>
    Task<GitOperationResult<GitPushResult>> PushAsync(string branchName, string? remoteName = null, bool setUpstream = false, CancellationToken cancellationToken = default);

    /// <summary>推送当前分支到其上游（无上游时失败并提示）。</summary>
    Task<GitOperationResult<GitPushResult>> PushCurrentAsync(CancellationToken cancellationToken = default);
}

public sealed class GitRemoteService : IGitRemoteService
{
    private readonly GitRepositoryManager _manager;
    private readonly GitOperationCoordinator _coordinator;
    private readonly GitStatusService _status;
    private readonly IGitLog _log;
    private readonly IGitCredentialProvider _credentials;
    private readonly GitOperationRunner _runner;

    public GitRemoteService(
        GitRepositoryManager manager,
        GitOperationCoordinator coordinator,
        GitStatusService status,
        GitOperationRunner runner,
        IGitCredentialProvider credentials,
        IGitLog log)
    {
        _manager = manager;
        _coordinator = coordinator;
        _status = status;
        _runner = runner;
        _credentials = credentials;
        _log = log;
    }

    // ───────────────────────── 远程列表 ─────────────────────────

    public Task<GitOperationResult<IReadOnlyList<GitRemoteInfo>>> GetRemotesAsync(CancellationToken cancellationToken = default) =>
        _runner.RunAsync("读取远程", (repo, session, token) =>
        {
            token.ThrowIfCancellationRequested();
            var list = new List<GitRemoteInfo>();
            foreach (var remote in repo.Network.Remotes)
            {
                var fetchSpec = remote.FetchRefSpecs.FirstOrDefault()?.Specification ?? string.Empty;
                list.Add(new GitRemoteInfo(remote.Name, remote.Url, remote.PushUrl, fetchSpec));
            }
            return (IReadOnlyList<GitRemoteInfo>)list;
        }, cancellationToken);

    // ───────────────────────── Fetch ─────────────────────────

    public Task<GitOperationResult<GitStatusSnapshot>> FetchAsync(string? remoteName = null, CancellationToken cancellationToken = default) =>
        _runner.RunAsync("Fetch", (repo, session, token) =>
        {
            var remote = ResolveRemote(repo, remoteName);
            token.ThrowIfCancellationRequested();

            var options = new FetchOptions
            {
                CredentialsProvider = BuildCredentialsHandler(),
                Prune = false
            };

            try
            {
                // refspecs 传空：使用远程配置里的默认 fetch refspec（与 git fetch 一致）。
                Commands.Fetch(repo, remote.Name, Array.Empty<string>(), options, null);
            }
            catch (Exception ex) when (ex is LibGit2SharpException or OperationCanceledException)
            {
                throw TranslateNetworkError(ex, $"Fetch {remote.Name}");
            }

            _log.Info($"Fetch 完成：{remote.Name}（{GitRemoteInfo.Sanitize(remote.Url)}）");
            return _status.Capture(repo, session);
        }, cancellationToken);

    // ───────────────────────── Pull ─────────────────────────

    public Task<GitOperationResult<GitPullResult>> PullAsync(string? remoteName = null, CancellationToken cancellationToken = default) =>
        _runner.RunAsync("Pull", (repo, session, token) =>
        {
            var remote = ResolveRemote(repo, remoteName);
            if (repo.Info.IsHeadUnborn)
                throw new GitOperationException(GitErrorKind.InvalidArgument, "当前分支还没有任何提交，无法 Pull。");

            token.ThrowIfCancellationRequested();

            var signature = ResolveSignature(repo);
            var options = new PullOptions
            {
                FetchOptions = new FetchOptions
                {
                    CredentialsProvider = BuildCredentialsHandler(),
                    Prune = false
                },
                MergeOptions = new MergeOptions
                {
                    // 默认快进优先；本地有未提交更改时按 git 语义合并/拒绝。
                    FastForwardStrategy = FastForwardStrategy.Default
                }
            };

            MergeResult? mergeResult = null;
            try
            {
                // 注意：LibGit2Sharp 的 Pull 用返回值 MergeResult.Status 报告冲突，不抛异常。
                mergeResult = Commands.Pull(repo, signature, options);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                // 兼容某些失败路径确实抛异常：判据以仓库真实状态为准（合并中 / 有冲突条目）。
                if (repo.Info.CurrentOperation == CurrentOperation.Merge || repo.Index.Conflicts.Any())
                {
                    return BuildConflictResult(repo, session, $"Pull 产生冲突：{ex.Message}");
                }

                throw TranslateNetworkError(ex, $"Pull {remote.Name}");
            }

            if (mergeResult?.Status == MergeStatus.Conflicts
                || repo.Info.CurrentOperation == CurrentOperation.Merge
                || repo.Index.Conflicts.Any())
            {
                return BuildConflictResult(repo, session, "Pull 完成但合并产生冲突。");
            }

            var after = _status.Capture(repo, session);
            return new GitPullResult(after, false, "Pull 完成。");
        }, cancellationToken);

    // ───────────────────────── Push ─────────────────────────

    public Task<GitOperationResult<GitPushResult>> PushAsync(string branchName, string? remoteName = null, bool setUpstream = false, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(branchName))
            return Task.FromResult(GitOperationResult<GitPushResult>.Fail(GitErrorKind.InvalidArgument, "未指定要推送的分支。"));

        return _runner.RunAsync("Push", (repo, session, token) =>
        {
            var branch = repo.Branches[branchName]
                ?? throw new GitOperationException(GitErrorKind.BranchNotFound, $"本地分支不存在：{branchName}");

            var remote = ResolveRemote(repo, remoteName);
            token.ThrowIfCancellationRequested();

            var rejections = new List<string>();
            var options = new PushOptions
            {
                CredentialsProvider = BuildCredentialsHandler(),
                OnPushStatusError = error =>
                {
                    // 收集拒绝原因（非快进、远端有新提交等），供上层给出明确提示。
                    rejections.Add($"{error.Reference}: {error.Message}");
                }
            };

            var localRef = branch.CanonicalName;
            var remoteRef = "refs/heads/" + branchName;

            try
            {
                repo.Network.Push(remote, localRef, remoteRef, options);
            }
            catch (LibGit2SharpException ex)
            {
                var detail = rejections.Count > 0 ? string.Join("；", rejections) : ex.Message;
                _log.Warn($"Push 被拒绝（{remote.Name}/{branchName}）：{detail}");
                throw new GitOperationException(GitErrorKind.RemoteRejected,
                    $"远程拒绝推送（{remote.Name}/{branchName}）：{detail}。请先 Pull 合并远程更改后重试。");
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex) when (ex is not GitOperationException)
            {
                throw TranslateNetworkError(ex, $"Push {remote.Name}/{branchName}");
            }

            if (setUpstream)
            {
                var trackingName = $"{remote.Name}/{branchName}";
                var tracking = repo.Branches["refs/remotes/" + trackingName];
                if (tracking is not null)
                    repo.Branches.Update(branch, b => b.TrackedBranch = tracking.CanonicalName);
            }

            var snapshot = _status.Capture(repo, session);
            return new GitPushResult(true, setUpstream ? $"已推送并设置上游 {remote.Name}/{branchName}。" : $"已推送到 {remote.Name}/{branchName}。", setUpstream);
        }, cancellationToken);
    }

    public Task<GitOperationResult<GitPushResult>> PushCurrentAsync(CancellationToken cancellationToken = default) =>
        _runner.RunAsync("Push", (repo, session, token) =>
        {
            if (repo.Info.IsHeadUnborn)
                throw new GitOperationException(GitErrorKind.InvalidArgument, "当前分支还没有任何提交，无法 Push。");

            if (repo.Info.IsHeadDetached)
                throw new GitOperationException(GitErrorKind.InvalidArgument, "HEAD 处于游离状态，请先切换到分支再推送。");

            var branch = repo.Head;
            var tracked = branch.TrackedBranch
                ?? throw new GitOperationException(GitErrorKind.NoUpstream,
                    $"分支 {branch.FriendlyName} 没有配置上游。请先 Pull/Fetch 或手动设置上游后再推送。");

            var remoteName = tracked.FriendlyName.Split('/')[0];
            var remote = repo.Network.Remotes[remoteName]
                ?? throw new GitOperationException(GitErrorKind.RemoteNotFound, $"找不到远程仓库：{remoteName}");

            token.ThrowIfCancellationRequested();

            var rejections = new List<string>();
            var options = new PushOptions
            {
                CredentialsProvider = BuildCredentialsHandler(),
                OnPushStatusError = error => rejections.Add($"{error.Reference}: {error.Message}")
            };

            try
            {
                repo.Network.Push(branch, options);
            }
            catch (LibGit2SharpException ex)
            {
                var detail = rejections.Count > 0 ? string.Join("；", rejections) : ex.Message;
                _log.Warn($"Push 被拒绝（{tracked.FriendlyName}）：{detail}");
                throw new GitOperationException(GitErrorKind.RemoteRejected,
                    $"远程拒绝推送（{tracked.FriendlyName}）：{detail}。请先 Pull 合并远程更改后重试。");
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex) when (ex is not GitOperationException)
            {
                throw TranslateNetworkError(ex, $"Push {tracked.FriendlyName}");
            }

            var snapshot = _status.Capture(repo, session);
            return new GitPushResult(true, $"已推送到 {tracked.FriendlyName}。", false);
        }, cancellationToken);

    // ───────────────────────── 内部 ─────────────────────────

    /// <summary>构造"Pull 有冲突"的结果：冲突文件来自真实仓库状态，并提示解决/中止两条恢复路径。</summary>
    private GitPullResult BuildConflictResult(Repository repo, GitRepositorySession session, string prefix)
    {
        _log.Warn(prefix);
        var snapshot = _status.Capture(repo, session);
        var conflicted = snapshot.Conflicts.Select(c => c.Path).ToList();
        var message = conflicted.Count > 0
            ? $"{prefix} 冲突文件 {conflicted.Count} 个：{string.Join("、", conflicted.Take(8))}。请解决冲突后提交，或中止合并。"
            : $"{prefix} 请查看冲突文件并解决后提交，或中止合并。";
        return new GitPullResult(snapshot, true, message) { ConflictedFiles = conflicted };
    }

    private CredentialsHandler BuildCredentialsHandler()
    {
        return (url, usernameFromUrl, types) =>
        {
            var credential = _credentials.GetCredential(url, usernameFromUrl);
            if (credential is null)
            {
                // 未提供凭据：记录脱敏 URL，不记录任何密码信息。
                _log.Warn($"远程操作未获得凭据：{GitRemoteInfo.Sanitize(url)}");
                return null;
            }

            // 只记录"拿到凭据"这件事与脱敏 URL；用户名与密码都不进日志（凭据整体不外泄）。
            _log.Info($"远程操作已获得凭据：{GitRemoteInfo.Sanitize(url)}");
            return new SecureUsernamePasswordCredentials
            {
                Username = credential.Username,
                Password = credential.Password
            };
        };
    }

    private static Signature ResolveSignature(Repository repo)
    {
        var name = repo.Config.Get<string>("user.name")?.Value?.Trim();
        var email = repo.Config.Get<string>("user.email")?.Value?.Trim();
        return new Signature(
            string.IsNullOrEmpty(name) ? "TestStudio" : name!,
            string.IsNullOrEmpty(email) ? "teststudio@local" : email!,
            DateTimeOffset.Now);
    }

    private static Remote ResolveRemote(Repository repo, string? remoteName)
    {
        if (!string.IsNullOrWhiteSpace(remoteName))
        {
            return repo.Network.Remotes[remoteName]
                ?? throw new GitOperationException(GitErrorKind.RemoteNotFound, $"找不到远程仓库：{remoteName}");
        }

        // 未指定：优先当前分支的上游远程，否则唯一远程，否则 origin。
        var tracked = repo.Info.IsHeadDetached ? null : repo.Head.TrackedBranch;
        if (tracked is not null)
        {
            var name = tracked.FriendlyName.Split('/')[0];
            if (repo.Network.Remotes[name] is not null)
                return repo.Network.Remotes[name]!;
        }

        var remotes = repo.Network.Remotes.ToList();
        if (remotes.Count == 1) return remotes[0];

        var origin = repo.Network.Remotes["origin"];
        if (origin is not null) return origin;

        if (remotes.Count == 0)
            throw new GitOperationException(GitErrorKind.RemoteNotFound, "仓库没有配置任何远程仓库。");

        throw new GitOperationException(GitErrorKind.InvalidArgument, "仓库有多个远程，请指定要使用的远程名称。");
    }

    /// <summary>把 libgit2 网络异常翻译成用户可理解的分类。</summary>
    private static GitOperationException TranslateNetworkError(Exception ex, string operation)
    {
        var message = ex.Message ?? string.Empty;
        var lower = message.ToLowerInvariant();

        if (lower.Contains("authentication") || lower.Contains("401") || lower.Contains("403")
            || lower.Contains("credential") || lower.Contains("permission denied") || lower.Contains("unauthorized"))
        {
            return new GitOperationException(GitErrorKind.AuthenticationFailed,
                $"{operation}失败：远程认证失败。请检查用户名/密码或访问令牌，以及对该仓库的权限。");
        }

        if (lower.Contains("unable to access") || lower.Contains("could not resolve") || lower.Contains("connect")
            || lower.Contains("timed out") || lower.Contains("network") || lower.Contains("ssl") || lower.Contains("tls"))
        {
            return new GitOperationException(GitErrorKind.NetworkError,
                $"{operation}失败：网络不可达或远程地址无效（{GitRemoteInfo.Sanitize(ExtractUrl(message))}）。请检查网络连接和远程地址。");
        }

        return new GitOperationException(GitErrorKind.RepositoryError, $"{operation}失败：{message}");
    }

    private static string? ExtractUrl(string message)
    {
        // 从 "failed to ... 'https://...'" 形式的消息里抠出 URL 做脱敏展示；抠不到返回 null。
        var start = message.IndexOf("http", StringComparison.OrdinalIgnoreCase);
        if (start < 0) return null;
        var end = message.IndexOfAny(new[] { '\'', '"', ' ' }, start);
        return end < 0 ? message.Substring(start) : message.Substring(start, end - start);
    }
}
