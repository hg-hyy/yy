using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using GitModule.Models;

namespace GitModule.Services;

/// <summary>
/// Git 应用服务入口。ViewModel 只依赖此接口，不接触 LibGit2Sharp。
/// 所有写操作成功后返回操作完成后重新读取的快照，而不是让 UI 自己改计数。
/// </summary>
public interface IGitService
{
    /// <summary>当前会话 Id，未打开仓库为 null。快照的 SessionId 与之不符时应丢弃。</summary>
    long? CurrentSessionId { get; }

    GitStatusSnapshot? CurrentSnapshot { get; }

    /// <summary>
    /// 快照更新或仓库关闭（Snapshot 为 null）时触发。可能在后台线程触发，订阅方需自行切回 UI 线程。
    /// </summary>
    event EventHandler<GitSnapshotChangedEventArgs>? SnapshotChanged;

    /// <summary>从目录向上查找并打开仓库，成功时返回首次状态快照。失败时保持原仓库不变。</summary>
    Task<GitOperationResult<GitStatusSnapshot>> OpenRepositoryAsync(string path, CancellationToken cancellationToken = default);

    /// <summary>在指定目录初始化一个本地仓库（目录不存在会自动创建），成功后直接打开。</summary>
    Task<GitOperationResult<GitStatusSnapshot>> InitRepositoryAsync(string path, CancellationToken cancellationToken = default);

    /// <summary>克隆远程仓库到目标目录（必须为空或不存在），成功后直接打开。</summary>
    Task<GitOperationResult<GitStatusSnapshot>> CloneRepositoryAsync(string url, string targetPath, CancellationToken cancellationToken = default);

    void CloseRepository();

    Task<GitOperationResult<GitStatusSnapshot>> RefreshAsync(CancellationToken cancellationToken = default);

    /// <summary>暂存给定路径（Git 风格相对路径）。含未跟踪、删除、重命名和冲突文件（暂存冲突文件即标记为已解决）。</summary>
    Task<GitOperationResult<GitStatusSnapshot>> StageAsync(IReadOnlyCollection<string> paths, CancellationToken cancellationToken = default);

    Task<GitOperationResult<GitStatusSnapshot>> UnstageAsync(IReadOnlyCollection<string> paths, CancellationToken cancellationToken = default);

    /// <summary>暂存全部未暂存更改。为避免误标冲突已解决，不包含冲突文件。</summary>
    Task<GitOperationResult<GitStatusSnapshot>> StageAllAsync(CancellationToken cancellationToken = default);

    Task<GitOperationResult<GitStatusSnapshot>> UnstageAllAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// 放弃工作区的未暂存更改（不可逆）：已跟踪文件从暂存区还原，未跟踪文件直接删除。
    /// 不影响暂存区；不处理冲突文件和未跟踪目录/嵌套仓库。调用方负责二次确认。
    /// </summary>
    Task<GitOperationResult<GitStatusSnapshot>> DiscardAsync(IReadOnlyCollection<string> paths, CancellationToken cancellationToken = default);

    /// <summary>
    /// 提交暂存区内容。作者身份优先取 Git 配置，仓库未配置时才使用 fallbackIdentity；两者都无效则失败。
    /// 不运行 Git hooks（LibGit2Sharp 不支持）。
    /// </summary>
    /// <param name="amend">true 表示修改上一次提交（要求已有提交，消息仍必填）。</param>
    Task<GitOperationResult<GitCommitResult>> CommitAsync(string message, GitIdentity? fallbackIdentity = null, bool amend = false, CancellationToken cancellationToken = default);
}
