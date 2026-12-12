using System.Collections.Concurrent;

namespace Core.Services;

/// <summary>
/// 定时任务**单次执行**的作用域（2026-12-08，替代原"git worktree 隔离"方案）。
///
/// <para><b>为什么不是 worktree</b>：核对发现定时任务的 TaskAgent 在装配期就剔除了全部需审批工具
/// （<c>excludeApprovalRequiredTools: true</c>），<b>没有 shell、没有写文件工具</b>，
/// 根本碰不到 git 工作树；数据根也不是仓库。worktree 做了不会改变任何踩踏。</para>
///
/// <para><b>真正的冲突面</b>：多个定时任务（或任务与用户）并发跑同一批用例时，
/// 都会往 <c>Workspaces/&lt;ws&gt;/&lt;product&gt;/&lt;version&gt;/TestReports</c> 里写
/// 同名报告 —— 后跑的覆盖先跑的，谁跑出什么无迹可查。</para>
///
/// <para><b>做法</b>：每次执行生成一个 runId，作用域内
/// <see cref="StorageService.GetFolder(string?, string?, string?, Core.Enums.FolderCategory)"/>
/// 把**报告类**目录解析到 <c>TestReports/&lt;runId&gt;</c>。这样：
/// ① 并发任务互不覆盖；② 产物天然按 run 归档，配合 <see cref="TaskStateStore"/> 可追溯
/// "这一次跑出了什么"；③ 用例/方案等**输入**目录不受影响（任务仍然读同一批用例）。</para>
///
/// <para>为什么用 AsyncLocal：与 <see cref="ScopedWorkspace"/> 同一套机制 —— 只影响本次任务流，
/// 同一进程里用户自己的对话/UI 操作不受影响。</para>
/// </summary>
public static class TaskRunScope
{
    private static readonly AsyncLocal<string?> Scoped = new();

    /// <summary>
    /// runId → 本次执行真正落过盘的目录。由 <see cref="StorageService"/> 在重定向时登记，
    /// 任务结束后据此把产物写进 <see cref="TaskStateStore"/>（"这次跑出了哪些文件"）。
    /// <para>用进程级字典而不是 AsyncLocal：值是在**子异步上下文**里写的，
    /// AsyncLocal 的写不会回流到调用方（copy-on-write），读回来永远是空。</para>
    /// </summary>
    private static readonly ConcurrentDictionary<string, ConcurrentBag<string>> Directories =
        new(StringComparer.OrdinalIgnoreCase);

    /// <summary>当前作用域的 runId；null ＝ 不在定时任务执行中。</summary>
    public static string? Current => Scoped.Value;

    /// <summary>在作用域内把 runId 固定下来；Dispose 恢复原值（可嵌套）。</summary>
    public static IDisposable Use(string? runId)
    {
        var previous = Scoped.Value;
        Scoped.Value = string.IsNullOrWhiteSpace(runId) ? null : runId.Trim();
        return new ScopeToken(previous);
    }

    /// <summary>
    /// 生成 runId：<c>yyyyMMdd-HHmmss-&lt;taskId&gt;</c>。
    /// <para>时间在前是为了**按名字排序就等于按时间排序**（目录列表、日志、归档都受益）；
    /// taskId 在后是为了同一秒内多个任务不会撞号。</para>
    /// </summary>
    public static string NewRunId(string? taskId, DateTime at)
        => $"{at:yyyyMMdd-HHmmss}-{Safe(taskId)}";

    /// <summary>登记"本次执行写到过这个目录"（由 <see cref="StorageService"/> 调用）。</summary>
    public static void RegisterDirectory(string runId, string directory)
    {
        if (string.IsNullOrWhiteSpace(runId) || string.IsNullOrWhiteSpace(directory)) return;

        var bag = Directories.GetOrAdd(runId, _ => new ConcurrentBag<string>());
        bag.Add(directory);   // 重复由 DirectoriesOf 去重（ConcurrentBag 没有带比较器的 Contains）
    }

    /// <summary>取本次执行写过的目录（去重后）。</summary>
    public static IReadOnlyList<string> DirectoriesOf(string? runId)
    {
        if (string.IsNullOrWhiteSpace(runId)) return Array.Empty<string>();
        return Directories.TryGetValue(runId, out var bag)
            ? bag.Distinct(StringComparer.OrdinalIgnoreCase).ToList()
            : Array.Empty<string>();
    }

    /// <summary>任务结束后清账（避免进程长期运行时字典无限增长）。</summary>
    public static void Forget(string? runId)
    {
        if (string.IsNullOrWhiteSpace(runId)) return;
        Directories.TryRemove(runId, out _);
    }

    /// <summary>只留字母数字与 <c>-</c> / <c>_</c>：runId 会变成目录名，绝不能带路径分隔符。</summary>
    internal static string Safe(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "run";

        var chars = raw.Where(c => char.IsLetterOrDigit(c) || c is '-' or '_').ToArray();
        return chars.Length == 0 ? "run" : new string(chars);
    }

    private sealed class ScopeToken(string? previous) : IDisposable
    {
        private bool _disposed;

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            Scoped.Value = previous;
        }
    }
}
