using System;
using System.Diagnostics;

namespace GitModule.Services;

/// <summary>
/// Git 模块的日志出口。异常详情写这里，界面只展示 <see cref="Models.GitOperationResult{T}.Message"/>。
/// 需要接入项目的 LogModule 时，实现此接口并在 DI 中替换即可。
/// 注意：不要把凭据、令牌写入日志（阶段 4 的远程操作要遵守）。
/// </summary>
public interface IGitLog
{
    void Info(string message);
    void Warn(string message);
    void Error(string message, Exception? exception = null);
}

/// <summary>默认实现：写入 System.Diagnostics.Trace。</summary>
public sealed class TraceGitLog : IGitLog
{
    public void Info(string message) => Trace.WriteLine($"[Git][INFO] {message}");
    public void Warn(string message) => Trace.WriteLine($"[Git][WARN] {message}");
    public void Error(string message, Exception? exception = null) =>
        Trace.WriteLine($"[Git][ERROR] {message}{(exception is null ? string.Empty : Environment.NewLine + exception)}");
}
