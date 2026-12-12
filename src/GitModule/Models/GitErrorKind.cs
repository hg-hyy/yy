namespace GitModule.Models;

/// <summary>操作失败的分类，供 ViewModel 决定提示方式。</summary>
public enum GitErrorKind
{
    None = 0,
    InvalidArgument,
    NoRepository,
    PathNotFound,
    NotARepository,
    BareRepository,
    EmptyMessage,
    NothingStaged,
    HasConflicts,
    InvalidIdentity,
    NoMatchingChanges,
    LockedIndex,
    IoError,
    RepositoryError,
    Cancelled,
    StaleSession,
    Unexpected,

    // ── 阶段 4：分支与远程 ──
    /// <summary>分支已存在（创建重名）。</summary>
    BranchAlreadyExists,
    /// <summary>分支不存在。</summary>
    BranchNotFound,
    /// <summary>目标是当前分支（删除当前分支等）。</summary>
    BranchIsCurrent,
    /// <summary>存在会阻止切换的未提交更改。</summary>
    UncommittedChanges,
    /// <summary>切换时工作区文件与目标分支冲突。</summary>
    CheckoutConflict,
    /// <summary>远程仓库不存在。</summary>
    RemoteNotFound,
    /// <summary>分支没有配置上游。</summary>
    NoUpstream,
    /// <summary>远程认证失败。</summary>
    AuthenticationFailed,
    /// <summary>网络中断或远程不可达。</summary>
    NetworkError,
    /// <summary>远程拒绝（非快进等）。</summary>
    RemoteRejected,
    /// <summary>能力不在支持范围内（LFS、子模块、签名提交等）。</summary>
    NotSupported,
}
