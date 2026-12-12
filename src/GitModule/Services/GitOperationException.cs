using System;
using GitModule.Models;

namespace GitModule.Services;

/// <summary>服务内部使用：表示"预期内的业务失败"，由 GitService 统一转换为 GitOperationResult。</summary>
internal sealed class GitOperationException : Exception
{
    public GitOperationException(GitErrorKind kind, string message) : base(message) => Kind = kind;

    public GitErrorKind Kind { get; }
}
