using Core.Models;

namespace Core.Interfaces;

public interface IHostDeploy
{
    Task ExecuteDeployAsync(HostTarget host, IEnumerable<string> files, CancellationToken cancellationToken = default);

    Task<bool> ManualCleanupTaskAsync(HostTarget host, CancellationToken cancellationToken = default);

    /// <summary>列出安装目录旁的 ts-backup-*.tar.gz 快照（按时间倒序）。</summary>
    Task<List<RemoteBackupInfo>> ListBackupsAsync(HostTarget host, CancellationToken cancellationToken = default);

    /// <summary>
    /// 回滚到指定快照（为空 = 最新一个）。流程：停服务 → 回滚前再快照 → 解压覆盖 → 起服务 → 健康检查。
    /// 返回健康检查是否通过。
    /// </summary>
    Task<bool> RollbackAsync(HostTarget host, string? backupPath = null, CancellationToken cancellationToken = default);
}
