using System.Collections.Generic;

namespace GitModule.Models;

/// <summary>
/// Pull 结果：合并是否产生冲突由调用方明确感知，不靠猜。
/// </summary>
public sealed record GitPullResult(
    GitStatusSnapshot Snapshot,
    bool HasConflicts,
    string Message)
{
    /// <summary>产生冲突的文件路径（来自合并后的真实状态）。</summary>
    public IReadOnlyList<string> ConflictedFiles { get; init; } = new List<string>();
}

/// <summary>
/// Push 结果：是否设置了上游、被拒绝时的原因摘要。
/// </summary>
public sealed record GitPushResult(
    bool Succeeded,
    string Message,
    bool UpstreamSet)
{
    /// <summary>远程拒绝的具体原因（非空表示 rejected）。</summary>
    public string? RejectionReason { get; init; }
}
