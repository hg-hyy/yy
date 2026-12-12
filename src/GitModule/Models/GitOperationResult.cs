namespace GitModule.Models;

/// <summary>所有 Git 服务操作的统一返回值。异常详情只写日志，这里只给可展示的消息和分类。</summary>
public sealed class GitOperationResult<T>
{
    private GitOperationResult(bool succeeded, T? value, GitErrorKind kind, string message)
    {
        Succeeded = succeeded;
        Value = value;
        ErrorKind = kind;
        Message = message;
    }

    public bool Succeeded { get; }
    public T? Value { get; }
    public GitErrorKind ErrorKind { get; }

    /// <summary>失败时为可直接展示给用户的消息；成功时为空字符串。</summary>
    public string Message { get; }

    public static GitOperationResult<T> Ok(T value) => new(true, value, GitErrorKind.None, string.Empty);

    public static GitOperationResult<T> Fail(GitErrorKind kind, string message) => new(false, default, kind, message);
}
