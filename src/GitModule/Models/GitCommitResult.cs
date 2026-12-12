namespace GitModule.Models;

/// <param name="Snapshot">提交完成后重新读取的仓库状态。</param>
public sealed record GitCommitResult(string Sha, string ShortSha, string Summary, GitStatusSnapshot Snapshot);
