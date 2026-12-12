using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using GitModule.Models;
using LibGit2Sharp;

namespace GitModule.Services;

/// <summary>
/// 兼容性边界检测：把"不在支持范围内"的能力显式暴露出来，让界面给出明确提示，
/// 而不是等用户操作到一半才静默失败。检测均为只读。
/// </summary>
public interface IGitCapabilityService
{
    Task<GitOperationResult<GitCapabilities>> GetCapabilitiesAsync(CancellationToken cancellationToken = default);
}

public sealed class GitCapabilityService : IGitCapabilityService
{
    private readonly GitRepositoryManager _manager;
    private readonly GitOperationCoordinator _coordinator;
    private readonly IGitLog _log;

    public GitCapabilityService(GitRepositoryManager manager, GitOperationCoordinator coordinator, IGitLog log)
    {
        _manager = manager;
        _coordinator = coordinator;
        _log = log;
    }

    public async Task<GitOperationResult<GitCapabilities>> GetCapabilitiesAsync(CancellationToken cancellationToken = default)
    {
        var session = _manager.Current;
        if (session is null)
            return GitOperationResult<GitCapabilities>.Fail(GitErrorKind.NoRepository, "尚未打开仓库。");

        try
        {
            var capabilities = await _coordinator.RunAsync(session, token =>
            {
                token.ThrowIfCancellationRequested();

                using var repo = _manager.OpenRepository(session);
                var root = repo.Info.WorkingDirectory;

                var hasRemotes = repo.Network.Remotes.Any();
                var hasSubmodules = File.Exists(Path.Combine(root, ".gitmodules"));
                var usesLfs = UsesLfs(root);

                // Config.Get<T> 不支持可空类型（实测抛 "Generic Argument of type Nullable<bool> is not supported"），
                // 按字符串读取并兼容 git 的布尔写法（true/yes/on/1）。
                var signValue = repo.Config.Get<string>("commit.gpgsign")?.Value?.Trim();
                var signCommits = signValue is not null
                    && (signValue.Equals("true", StringComparison.OrdinalIgnoreCase)
                        || signValue.Equals("yes", StringComparison.OrdinalIgnoreCase)
                        || signValue.Equals("on", StringComparison.OrdinalIgnoreCase)
                        || signValue == "1");

                return new GitCapabilities(hasRemotes, hasSubmodules, usesLfs, signCommits);
            }, cancellationToken).ConfigureAwait(false);

            return GitOperationResult<GitCapabilities>.Ok(capabilities);
        }
        catch (OperationCanceledException)
        {
            return GitOperationResult<GitCapabilities>.Fail(GitErrorKind.Cancelled, "已取消能力检测。");
        }
        catch (Exception ex) when (ex is LibGit2Sharp.LibGit2SharpException or IOException or UnauthorizedAccessException)
        {
            _log.Error("能力检测失败", ex);
            return GitOperationResult<GitCapabilities>.Fail(GitErrorKind.RepositoryError, $"能力检测失败：{ex.Message}");
        }
        catch (Exception ex)
        {
            _log.Error("能力检测发生未预期的错误", ex);
            return GitOperationResult<GitCapabilities>.Fail(GitErrorKind.Unexpected, $"能力检测发生未预期的错误：{ex.Message}");
        }
    }

    private static bool UsesLfs(string root)
    {
        try
        {
            var attributes = Path.Combine(root, ".gitattributes");
            if (!File.Exists(attributes)) return false;

            // LFS 安装会在 .gitattributes 写入 "* filter=lfs ..." 行。
            foreach (var line in File.ReadLines(attributes))
            {
                if (line.Contains("filter=lfs", StringComparison.OrdinalIgnoreCase))
                    return true;
            }
            return false;
        }
        catch (Exception)
        {
            // 读不到属性文件按"未使用 LFS"处理，不因此阻断能力检测。
            return false;
        }
    }
}
