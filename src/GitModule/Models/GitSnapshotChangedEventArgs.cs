using System;

namespace GitModule.Models;

public sealed class GitSnapshotChangedEventArgs : EventArgs
{
    public GitSnapshotChangedEventArgs(GitStatusSnapshot? snapshot) => Snapshot = snapshot;

    /// <summary>新快照；仓库被关闭或正在切换时为 null，此时 UI 应清空。</summary>
    public GitStatusSnapshot? Snapshot { get; }
}
