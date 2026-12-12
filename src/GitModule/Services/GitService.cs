using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using GitModule.Models;
using LibGit2Sharp;

namespace GitModule.Services;

public sealed class GitService : IGitService, IDisposable
{
    // 关闭 pathspec 通配匹配：文件名里的 [ ] * ? 按字面处理；路径不存在时不抛异常（由我们自己判断是否有可操作项）。
    private static readonly ExplicitPathsOptions LiteralPaths = new() { ShouldFailOnUnmatchedPath = false };

    private readonly GitRepositoryManager _manager;
    private readonly GitStatusService _status;
    private readonly GitOperationRunner _runner;
    private readonly GitModule.Infrastructure.IGitCredentialProvider _credentials;

    private readonly SemaphoreSlim _openGate = new(1, 1);
    private readonly object _snapshotGate = new();
    private GitStatusSnapshot? _snapshot;

    public GitService(
        GitRepositoryManager manager,
        GitStatusService status,
        GitOperationRunner runner,
        GitModule.Infrastructure.IGitCredentialProvider? credentials = null)
    {
        _manager = manager;
        _status = status;
        _runner = runner;
        _credentials = credentials ?? new GitModule.Infrastructure.NullGitCredentialProvider();
    }

    public event EventHandler<GitSnapshotChangedEventArgs>? SnapshotChanged;

    public long? CurrentSessionId => _manager.Current?.Id;

    public GitStatusSnapshot? CurrentSnapshot
    {
        get { lock (_snapshotGate) return _snapshot; }
    }

    // ───────────────────────── 仓库生命周期 ─────────────────────────

    /// <inheritdoc />
    public async Task<GitOperationResult<GitStatusSnapshot>> InitRepositoryAsync(string path, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(path))
            return GitOperationResult<GitStatusSnapshot>.Fail(GitErrorKind.InvalidArgument, "未指定要初始化的目录。");

        try
        {
            Directory.CreateDirectory(path);
            Repository.Init(path);
            TryWriteDefaultGitIgnore(path);
        }
        catch (Exception ex) when (ex is LibGit2SharpException or IOException or UnauthorizedAccessException)
        {
            return GitOperationResult<GitStatusSnapshot>.Fail(GitErrorKind.RepositoryError,
                $"无法在该目录初始化仓库：{ex.Message}");
        }

        // 初始化完成后直接打开，界面上立刻可用
        return await OpenRepositoryAsync(path, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>初始化仓库时写入的默认 .gitignore（.NET/WPF 工程常用项）。已存在则不覆盖。</summary>
    private const string DefaultGitIgnore =
        """
        # 构建输出
        [Bb]in/
        [Oo]bj/
        [Dd]ebug/
        [Rr]elease/
        [Aa]rtifacts/

        # IDE / 本地配置
        .vs/
        .idea/
        *.user
        *.suo

        # NuGet
        *.nupkg
        *.snupkg
        packages/

        # 日志 / 临时文件
        *.log
        *.tmp
        """;

    /// <summary>
    /// 初始化仓库后写一份默认 .gitignore（没有则不创建）：构建输出、IDE 配置、NuGet 包等
    /// 是每个新仓库都要忽略的。已有 .gitignore 时不覆盖；写失败不影响初始化本身。
    /// </summary>
    private static void TryWriteDefaultGitIgnore(string repositoryRoot)
    {
        try
        {
            var file = Path.Combine(repositoryRoot, ".gitignore");
            if (File.Exists(file)) return;
            File.WriteAllText(file, DefaultGitIgnore);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // .gitignore 只是便利性文件：写失败（只读目录、权限不足）不应让仓库初始化失败
        }
    }

    /// <inheritdoc />
    public async Task<GitOperationResult<GitStatusSnapshot>> CloneRepositoryAsync(string url, string targetPath, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(url))
            return GitOperationResult<GitStatusSnapshot>.Fail(GitErrorKind.InvalidArgument, "未指定仓库 URL。");

        if (string.IsNullOrWhiteSpace(targetPath))
            return GitOperationResult<GitStatusSnapshot>.Fail(GitErrorKind.InvalidArgument, "未指定克隆到的目标文件夹。");

        // 目标目录必须为空（或不存在）：避免覆盖用户已有文件
        try
        {
            if (Directory.Exists(targetPath) && Directory.EnumerateFileSystemEntries(targetPath).Any())
            {
                return GitOperationResult<GitStatusSnapshot>.Fail(GitErrorKind.InvalidArgument,
                    "目标文件夹不是空文件夹，请选择一个空文件夹或新建文件夹。");
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return GitOperationResult<GitStatusSnapshot>.Fail(GitErrorKind.IoError, $"无法访问目标文件夹：{ex.Message}");
        }

        try
        {
            // CloneOptions.FetchOptions 是只读属性（内部已实例化），只能改它的成员
            var options = new CloneOptions();
            options.FetchOptions.CredentialsProvider = (remoteUrl, usernameFromUrl, types) =>
            {
                var credential = _credentials.GetCredential(remoteUrl, usernameFromUrl);
                if (credential is null) return null;

                return new SecureUsernamePasswordCredentials
                {
                    Username = credential.Username,
                    Password = credential.Password
                };
            };

            Repository.Clone(url, targetPath, options);
        }
        catch (Exception ex) when (ex is LibGit2SharpException or IOException or UnauthorizedAccessException)
        {
            var (kind, message) = ClassifyCloneFailure(url, ex);
            return GitOperationResult<GitStatusSnapshot>.Fail(kind, message);
        }

        return await OpenRepositoryAsync(targetPath, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>把克隆失败翻译成用户可理解的原因（认证 / 网络 / 其他）。</summary>
    private static (GitErrorKind Kind, string Message) ClassifyCloneFailure(string url, Exception ex)
    {
        var lower = (ex.Message ?? string.Empty).ToLowerInvariant();
        var displayUrl = GitModule.Models.GitRemoteInfo.Sanitize(url);

        if (lower.Contains("authentication") || lower.Contains("401") || lower.Contains("403")
            || lower.Contains("credential") || lower.Contains("unauthorized") || lower.Contains("permission denied"))
        {
            return (GitErrorKind.AuthenticationFailed,
                $"克隆失败：远程认证失败（{displayUrl}）。请检查用户名/密码或访问令牌，以及仓库访问权限。");
        }

        if (lower.Contains("could not resolve") || lower.Contains("unable to access") || lower.Contains("connect")
            || lower.Contains("timed out") || lower.Contains("network") || lower.Contains("ssl") || lower.Contains("tls"))
        {
            return (GitErrorKind.NetworkError,
                $"克隆失败：无法连接到 {displayUrl}。请检查网络、代理与仓库地址。");
        }

        return (GitErrorKind.RepositoryError, $"克隆失败：{ex.Message}");
    }


    public async Task<GitOperationResult<GitStatusSnapshot>> OpenRepositoryAsync(string path, CancellationToken cancellationToken = default)
    {
        try
        {
            await _openGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return GitOperationResult<GitStatusSnapshot>.Fail(GitErrorKind.Cancelled, "已取消打开仓库。");
        }

        try
        {
            var opened = await Task.Run(() => _manager.Open(path), CancellationToken.None).ConfigureAwait(false);
            if (!opened.Succeeded)
                return GitOperationResult<GitStatusSnapshot>.Fail(opened.ErrorKind, opened.Message);

            var session = opened.Value!;

            // 旧会话此时已被取消。先清空旧快照，保证界面不会继续显示前一个仓库的数据。
            ResetSnapshot();

            var refreshed = await RefreshAsync(cancellationToken).ConfigureAwait(false);
            if (!refreshed.Succeeded)
            {
                // 不保留"打开了但读不出状态"的半成品会话。
                _manager.Close(session);
                ResetSnapshot();
            }
            return refreshed;
        }
        finally
        {
            _openGate.Release();
        }
    }

    public void CloseRepository()
    {
        _manager.Close();
        ResetSnapshot();
    }

    public void Dispose()
    {
        CloseRepository();
        _openGate.Dispose();
    }

    // ───────────────────────── 状态与暂存 ─────────────────────────

    public Task<GitOperationResult<GitStatusSnapshot>> RefreshAsync(CancellationToken cancellationToken = default) =>
        ExecuteAsync<GitStatusSnapshot>("刷新状态", (repo, session, _) =>
        {
            var snapshot = Capture(repo, session);
            return (snapshot, snapshot);
        }, cancellationToken);

    public Task<GitOperationResult<GitStatusSnapshot>> StageAsync(IReadOnlyCollection<string> paths, CancellationToken cancellationToken = default)
    {
        var requested = NormalizePaths(paths);
        if (requested.Count == 0)
            return Task.FromResult(GitOperationResult<GitStatusSnapshot>.Fail(GitErrorKind.InvalidArgument, "未指定要暂存的文件。"));

        return ExecuteAsync<GitStatusSnapshot>("暂存", (repo, session, token) =>
        {
            var changes = _status.ReadChanges(repo);
            var targets = ResolveTargets(changes, requested, c => c.HasUnstagedChange || c.IsConflicted, c => c.UnstagedOldPath);
            if (targets.Count == 0)
                throw new GitOperationException(GitErrorKind.NoMatchingChanges, "所选文件没有可暂存的更改（可能已被外部修改，请刷新）。");

            token.ThrowIfCancellationRequested();
            Commands.Stage(repo, targets, new StageOptions { ExplicitPathsOptions = LiteralPaths });

            var snapshot = Capture(repo, session);
            return (snapshot, snapshot);
        }, cancellationToken);
    }

    public Task<GitOperationResult<GitStatusSnapshot>> UnstageAsync(IReadOnlyCollection<string> paths, CancellationToken cancellationToken = default)
    {
        var requested = NormalizePaths(paths);
        if (requested.Count == 0)
            return Task.FromResult(GitOperationResult<GitStatusSnapshot>.Fail(GitErrorKind.InvalidArgument, "未指定要撤销暂存的文件。"));

        return ExecuteAsync<GitStatusSnapshot>("撤销暂存", (repo, session, token) =>
        {
            var changes = _status.ReadChanges(repo);
            var targets = ResolveTargets(changes, requested, c => c.HasStagedChange, c => c.StagedOldPath);
            if (targets.Count == 0)
                throw new GitOperationException(GitErrorKind.NoMatchingChanges, "所选文件没有已暂存的更改（可能已被外部修改，请刷新）。");

            token.ThrowIfCancellationRequested();
            Commands.Unstage(repo, targets, LiteralPaths);

            var snapshot = Capture(repo, session);
            return (snapshot, snapshot);
        }, cancellationToken);
    }

    public Task<GitOperationResult<GitStatusSnapshot>> StageAllAsync(CancellationToken cancellationToken = default) =>
        ExecuteAsync<GitStatusSnapshot>("全部暂存", (repo, session, token) =>
        {
            var changes = _status.ReadChanges(repo);
            var all = changes.Where(c => !c.IsConflicted && c.HasUnstagedChange).Select(c => c.Path).ToHashSet(StringComparer.Ordinal);
            var targets = ResolveTargets(changes, all, c => c.HasUnstagedChange && !c.IsConflicted, c => c.UnstagedOldPath);
            if (targets.Count == 0)
                throw new GitOperationException(GitErrorKind.NoMatchingChanges, "没有可暂存的更改。");

            token.ThrowIfCancellationRequested();
            Commands.Stage(repo, targets, new StageOptions { ExplicitPathsOptions = LiteralPaths });

            var snapshot = Capture(repo, session);
            return (snapshot, snapshot);
        }, cancellationToken);

    public Task<GitOperationResult<GitStatusSnapshot>> UnstageAllAsync(CancellationToken cancellationToken = default) =>
        ExecuteAsync<GitStatusSnapshot>("全部撤销暂存", (repo, session, token) =>
        {
            var changes = _status.ReadChanges(repo);
            var all = changes.Where(c => c.HasStagedChange).Select(c => c.Path).ToHashSet(StringComparer.Ordinal);
            var targets = ResolveTargets(changes, all, c => c.HasStagedChange, c => c.StagedOldPath);
            if (targets.Count == 0)
                throw new GitOperationException(GitErrorKind.NoMatchingChanges, "暂存区没有内容。");

            token.ThrowIfCancellationRequested();
            Commands.Unstage(repo, targets, LiteralPaths);

            var snapshot = Capture(repo, session);
            return (snapshot, snapshot);
        }, cancellationToken);

    public Task<GitOperationResult<GitStatusSnapshot>> DiscardAsync(IReadOnlyCollection<string> paths, CancellationToken cancellationToken = default)
    {
        var requested = NormalizePaths(paths);
        if (requested.Count == 0)
            return Task.FromResult(GitOperationResult<GitStatusSnapshot>.Fail(GitErrorKind.InvalidArgument, "未指定要放弃更改的文件。"));

        return ExecuteAsync<GitStatusSnapshot>("放弃更改", (repo, session, token) =>
        {
            var changes = _status.ReadChanges(repo);
            var targets = changes
                .Where(c => requested.Contains(c.Path) && c.HasUnstagedChange && !c.IsConflicted)
                .ToList();
            if (targets.Count == 0)
                throw new GitOperationException(GitErrorKind.NoMatchingChanges, "所选文件没有可放弃的未暂存更改（可能已被外部修改，请刷新）。");

            token.ThrowIfCancellationRequested();

            var root = repo.Info.WorkingDirectory;
            foreach (var change in targets)
                DiscardOne(repo, root, change);

            var snapshot = Capture(repo, session);
            return (snapshot, snapshot);
        }, cancellationToken);
    }

    private static void DiscardOne(Repository repo, string root, GitFileChange change)
    {
        switch (change.UnstagedKind)
        {
            case GitChangeKind.Untracked:
                DeleteWorkFile(root, change.Path);
                break;

            case GitChangeKind.Renamed:
                // 工作区重命名 = 旧路径被删除 + 新路径未跟踪：删除新路径，从暂存区还原旧路径。
                DeleteWorkFile(root, change.Path);
                if (change.UnstagedOldPath is not null)
                    RestoreFromIndex(repo, root, change.UnstagedOldPath);
                break;

            default:
                RestoreFromIndex(repo, root, change.Path);
                break;
        }
    }

    private static string ResolveWorkPath(string root, string relative)
    {
        var rootFull = Path.GetFullPath(root);
        var full = Path.GetFullPath(Path.Combine(rootFull, relative.Replace('/', Path.DirectorySeparatorChar)));
        var prefix = Path.TrimEndingDirectorySeparator(rootFull) + Path.DirectorySeparatorChar;
        if (!full.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            throw new GitOperationException(GitErrorKind.InvalidArgument, $"路径超出仓库范围：{relative}");
        return full;
    }

    private static void DeleteWorkFile(string root, string relative)
    {
        var full = ResolveWorkPath(root, relative);
        if (Directory.Exists(full))
            throw new GitOperationException(GitErrorKind.InvalidArgument, $"暂不支持放弃未跟踪的目录或嵌套仓库：{relative}");
        File.Delete(full); // 文件已不存在时 File.Delete 不抛异常，结果同样是"文件不在了"
    }

    private static void RestoreFromIndex(Repository repo, string root, string relative)
    {
        var entry = repo.Index[relative]
            ?? throw new GitOperationException(GitErrorKind.NoMatchingChanges, $"暂存区中不存在该文件，无法还原：{relative}");

        if (entry.Mode == Mode.GitLink || entry.Mode == Mode.SymbolicLink)
            throw new GitOperationException(GitErrorKind.InvalidArgument, $"暂不支持还原子模块或符号链接：{relative}");

        var blob = repo.Lookup<Blob>(entry.Id)
            ?? throw new GitOperationException(GitErrorKind.RepositoryError, $"仓库对象缺失，无法还原：{relative}");

        var full = ResolveWorkPath(root, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);

        // 写 blob 存储原文（不过滤）。实测：autocrlf=true 的机器上 git checkout 写回的
        // 就是存储原文；若改用 GetContentStream(FilteringOptions) 做 smudge 转换，
        // 写出的 CRLF 反而与 LF 存储的暂存区不一致，还原后 status 仍显示 Modified。
        using var input = blob.GetContentStream();
        using var output = new FileStream(full, FileMode.Create, FileAccess.Write, FileShare.None);
        input.CopyTo(output);
    }

    // ───────────────────────── 提交 ─────────────────────────

    public Task<GitOperationResult<GitCommitResult>> CommitAsync(string message, GitIdentity? fallbackIdentity = null, bool amend = false, CancellationToken cancellationToken = default)
    {
        string normalized;
        try
        {
            normalized = NormalizeMessage(message);
        }
        catch (GitOperationException ex)
        {
            return Task.FromResult(GitOperationResult<GitCommitResult>.Fail(ex.Kind, ex.Message));
        }

        return ExecuteAsync<GitCommitResult>("提交", (repo, session, token) =>
        {
            var changes = _status.ReadChanges(repo);

            if (changes.Any(c => c.IsConflicted))
                throw new GitOperationException(GitErrorKind.HasConflicts, "存在未解决的冲突，请先解决冲突并暂存后再提交。");

            // 合并进行中：即使解决冲突后暂存区与 HEAD 相同，也需要提交来完成合并。
            var merging = repo.Info.CurrentOperation == CurrentOperation.Merge;

            if (amend)
            {
                if (repo.Info.IsHeadUnborn)
                    throw new GitOperationException(GitErrorKind.InvalidArgument, "还没有任何提交，无法修改上一次提交。");
                if (merging)
                    throw new GitOperationException(GitErrorKind.InvalidArgument, "合并进行中不能修改上一次提交。");
            }
            else if (!merging && !changes.Any(c => c.HasStagedChange))
            {
                throw new GitOperationException(GitErrorKind.NothingStaged, "暂存区为空，请先暂存要提交的更改。");
            }

            var identity = ResolveIdentity(repo, fallbackIdentity);
            var signature = new Signature(identity.Name, identity.Email, DateTimeOffset.Now);

            token.ThrowIfCancellationRequested();

            Commit commit;
            try
            {
                // PrettifyMessage=false：不让 libgit2 把以 # 开头的行当作注释删掉，消息按用户输入保存。
                commit = repo.Commit(normalized, signature, signature,
                    new CommitOptions
                    {
                        // 修改提交允许"内容不变只改消息"，因此 AllowEmptyCommit 与 amend 联动。
                        AllowEmptyCommit = merging || amend,
                        AmendPreviousCommit = amend,
                        PrettifyMessage = false
                    });
            }
            catch (EmptyCommitException)
            {
                throw new GitOperationException(GitErrorKind.NothingStaged, "暂存区与上一次提交相同，没有可提交的内容。");
            }

            var snapshot = Capture(repo, session);
            var summary = normalized.Split('\n')[0].Trim();
            var result = new GitCommitResult(commit.Sha, commit.Sha.Substring(0, 7), summary, snapshot);
            return (result, snapshot);
        }, cancellationToken);
    }

    // ───────────────────────── 内部：统一执行管线 ─────────────────────────

    /// <summary>
    /// 在当前会话上串行执行一个操作：取会话 → 排队 → 打开 Repository → 执行 → 发布快照。
    /// 业务失败用 GitOperationException 表达，其余异常由 <see cref="GitOperationRunner"/> 转换成分类后的失败结果并写日志。
    /// </summary>
    private async Task<GitOperationResult<T>> ExecuteAsync<T>(
        string operation,
        Func<Repository, GitRepositorySession, CancellationToken, (T Value, GitStatusSnapshot Snapshot)> work,
        CancellationToken cancellationToken)
    {
        var result = await _runner.RunAsync(operation, (repo, session, token) =>
        {
            var (value, snapshot) = work(repo, session, token);
            return (value, snapshot, session);
        }, cancellationToken).ConfigureAwait(false);

        if (!result.Succeeded)
            return GitOperationResult<T>.Fail(result.ErrorKind, result.Message);

        var payload = result.Value!;
        Publish(payload.session, payload.snapshot);
        return GitOperationResult<T>.Ok(payload.value);
    }

    private GitStatusSnapshot Capture(Repository repo, GitRepositorySession session) =>
        _status.Capture(repo, session);

    /// <summary>发布快照：会话已被替换或快照比当前更旧时直接丢弃。</summary>
    private void Publish(GitRepositorySession session, GitStatusSnapshot snapshot)
    {
        lock (_snapshotGate)
        {
            if (!ReferenceEquals(_manager.Current, session)) return;
            if (_snapshot is not null && _snapshot.SessionId == snapshot.SessionId && snapshot.Revision <= _snapshot.Revision) return;
            _snapshot = snapshot;
        }
        SnapshotChanged?.Invoke(this, new GitSnapshotChangedEventArgs(snapshot));
    }

    private void ResetSnapshot()
    {
        bool had;
        lock (_snapshotGate)
        {
            had = _snapshot is not null;
            _snapshot = null;
        }
        if (had) SnapshotChanged?.Invoke(this, new GitSnapshotChangedEventArgs(null));
    }

    // ───────────────────────── 内部：纯函数 ─────────────────────────

    private static HashSet<string> NormalizePaths(IEnumerable<string>? paths)
    {
        var set = new HashSet<string>(StringComparer.Ordinal);
        if (paths is null) return set;
        foreach (var p in paths)
        {
            if (string.IsNullOrWhiteSpace(p)) continue;
            var n = p.Trim().Replace('\\', '/');
            while (n.StartsWith("./", StringComparison.Ordinal)) n = n.Substring(2);
            if (n.Length > 0) set.Add(n);
        }
        return set;
    }

    /// <summary>从当前状态中找出可操作的文件，并带上重命名的旧路径（两个路径必须一起暂存/撤销，重命名才不会拆开）。</summary>
    private static List<string> ResolveTargets(
        IReadOnlyList<GitFileChange> changes,
        ISet<string> requested,
        Func<GitFileChange, bool> eligible,
        Func<GitFileChange, string?> oldPath)
    {
        var result = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var c in changes)
        {
            if (!requested.Contains(c.Path) || !eligible(c)) continue;
            if (seen.Add(c.Path)) result.Add(c.Path);
            var old = oldPath(c);
            if (old is not null && seen.Add(old)) result.Add(old);
        }
        return result;
    }

    private static string NormalizeMessage(string? message)
    {
        if (string.IsNullOrWhiteSpace(message))
            throw new GitOperationException(GitErrorKind.EmptyMessage, "提交消息不能为空。");
        if (message.Contains('\0'))
            throw new GitOperationException(GitErrorKind.InvalidArgument, "提交消息包含无效字符。");

        return message.Replace("\r\n", "\n").Replace('\r', '\n').TrimEnd() + "\n";
    }

    private static GitIdentity ResolveIdentity(Repository repo, GitIdentity? fallback)
    {
        var name = repo.Config.Get<string>("user.name")?.Value?.Trim();
        var email = repo.Config.Get<string>("user.email")?.Value?.Trim();
        if (GitIdentity.IsValidName(name) && GitIdentity.IsValidEmail(email))
            return new GitIdentity(name!, email!);

        if (fallback is not null && fallback.IsValid)
            return new GitIdentity(fallback.Name.Trim(), fallback.Email.Trim());

        throw new GitOperationException(GitErrorKind.InvalidIdentity,
            "未配置有效的作者信息。请设置 git config user.name / user.email（邮箱需包含 @），或在应用设置中填写作者姓名和邮箱。");
    }
}
