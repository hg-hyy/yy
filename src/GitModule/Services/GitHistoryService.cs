using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using GitModule.Models;
using LibGit2Sharp;

namespace GitModule.Services;

/// <summary>
/// 提交历史服务：提交列表、提交详情（相对首个父提交的变化文件）。只读，不修改仓库。
/// 列表按 HEAD 开始沿首父提交线性遍历（合并提交也会列出，其详情相对首个父提交）。
/// </summary>
public interface IGitHistoryService
{
    /// <summary>从 HEAD 向上取提交列表。仓库无提交时返回空列表。</summary>
    Task<GitOperationResult<IReadOnlyList<GitCommitInfo>>> GetHistoryAsync(int maxCount = 200, CancellationToken cancellationToken = default);

    /// <summary>单个提交详情：提交信息 + 相对首个父提交的变化文件。sha 无效时失败。</summary>
    Task<GitOperationResult<GitCommitDetail>> GetCommitDetailAsync(string sha, CancellationToken cancellationToken = default);
}

public sealed class GitHistoryService : IGitHistoryService
{
    private readonly GitOperationRunner _runner;

    public GitHistoryService(GitOperationRunner runner) => _runner = runner;

    public Task<GitOperationResult<IReadOnlyList<GitCommitInfo>>> GetHistoryAsync(int maxCount = 200, CancellationToken cancellationToken = default)
    {
        var take = maxCount <= 0 ? 200 : Math.Min(maxCount, 5000);

        return _runner.RunAsync<IReadOnlyList<GitCommitInfo>>("读取提交历史", (repo, session, token) =>
        {
            token.ThrowIfCancellationRequested();

            if (repo.Info.IsHeadUnborn)
                return Array.Empty<GitCommitInfo>();

            var result = new List<GitCommitInfo>();
            var filter = new CommitFilter
            {
                IncludeReachableFrom = repo.Head.Tip,
                SortBy = CommitSortStrategies.Topological | CommitSortStrategies.Time
            };
            foreach (var commit in repo.Commits.QueryBy(filter))
            {
                result.Add(Describe(commit));
                if (result.Count >= take) break;
            }
            return result;
        }, cancellationToken);
    }

    public Task<GitOperationResult<GitCommitDetail>> GetCommitDetailAsync(string sha, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(sha))
            return Task.FromResult(GitOperationResult<GitCommitDetail>.Fail(GitErrorKind.InvalidArgument, "未指定提交。"));

        return _runner.RunAsync("读取提交详情", (repo, session, token) =>
        {
            token.ThrowIfCancellationRequested();

            var commit = repo.Lookup<Commit>(sha)
                ?? throw new GitOperationException(GitErrorKind.InvalidArgument, $"找不到提交：{sha}");

            var changes = new List<GitCommitChange>();
            // 相对首个父提交比较；根提交与空树比较（整份新增）。
            // 注意：libgit2 的 Patch 比较默认不做重命名检测，重命名会呈现为 删除+新增。
            var patch = repo.Diff.Compare<Patch>(commit.Parents.FirstOrDefault()?.Tree, commit.Tree);
            foreach (var entry in patch)
            {
                changes.Add(new GitCommitChange(entry.Path, entry.OldPath, Map(entry.Status)));
            }
            changes.Sort((a, b) => string.CompareOrdinal(a.Path, b.Path));

            return new GitCommitDetail(Describe(commit), changes);
        }, cancellationToken);
    }

    private static GitCommitInfo Describe(Commit commit) => new(
        commit.Sha,
        commit.Sha.Length > 7 ? commit.Sha.Substring(0, 7) : commit.Sha,
        commit.Message,
        FirstLine(commit.Message),
        commit.Author.Name,
        commit.Author.Email,
        commit.Author.When,
        commit.Parents.Select(p => p.Sha).ToList());

    private static string FirstLine(string message)
    {
        if (string.IsNullOrEmpty(message)) return string.Empty;
        var i = message.IndexOf('\n');
        var line = i < 0 ? message : message.Substring(0, i);
        return line.Trim();
    }

    private static GitChangeKind Map(ChangeKind kind) => kind switch
    {
        ChangeKind.Added => GitChangeKind.Added,
        ChangeKind.Deleted => GitChangeKind.Deleted,
        ChangeKind.Modified => GitChangeKind.Modified,
        ChangeKind.Renamed => GitChangeKind.Renamed,
        ChangeKind.TypeChanged => GitChangeKind.TypeChanged,
        ChangeKind.Copied => GitChangeKind.Added,
        ChangeKind.Conflicted => GitChangeKind.Modified,
        _ => GitChangeKind.Modified
    };
}
