namespace Agent.Middlewares;

/// <summary>
/// 工具执行的**并发闸**（2026-12-04）。
///
/// <para><b>它解决什么</b>：MEAI 的 <c>FunctionInvokingChatClient.AllowConcurrentInvocation</c>
/// 是客户端级开关 —— 打开后同一批工具调用全部并行，关着则全部串行，没有 per-tool 粒度
/// （官方的 per-tool 并发仍是 open design，microsoft/agent-framework#7914）。
/// 我们的工具里有共享可变状态的一大批（Playwright 的同一个 <c>IPage</c>、测试引擎单例、
/// 共享工作区文件），全部并行会直接炸；全部串行又白丢了只读工具的收益。</para>
///
/// <para><b>做法</b>：照官方"责任下推"的思路 —— 框架层开全局并行，**工具自己决定让不让路**。
/// 这里用一张**白名单**：只有确认"只读 + 无共享可变状态"的工具直接跑，其余一律过全局写闸
/// （<see cref="SemaphoreSlim"/> 单槽）。</para>
///
/// <para><b>为什么是白名单而不是黑名单</b>：新加的工具默认走串行 —— 漏登记的代价是"慢一点"，
/// 而黑名单漏登记的代价是"数据竞争"。方向必须是 fail-safe。</para>
///
/// <para><b>为什么是进程级单槽而不是按资源分锁</b>：写工具本来就少（一轮里通常 0~1 个），
/// 全局单槽的排队成本可以忽略；按路径/主机分锁要处理"两个不同工具改同一份资源"的映射，
/// 收益远小于复杂度。</para>
/// </summary>
internal static class ToolConcurrencyGate
{
    /// <summary>全局写闸：非白名单工具一次只跑一个。</summary>
    private static readonly SemaphoreSlim Serial = new(1, 1);

    /// <summary>
    /// 并行安全白名单。准入条件（三条全满足）：
    /// ① 只读（不改磁盘/不点页面/不发消息）；
    /// ② 不依赖共享可变状态（浏览器 page、测试引擎、共享工作区写句柄）；
    /// ③ 内部实现可重入（`_storage.GetFolder` 这类纯路径计算可以，带缓存的写不行）。
    ///
    /// <para>新增工具时想进这张表，必须在注释里写清"为什么并发安全"。</para>
    /// </summary>
    private static readonly HashSet<string> ParallelSafe = new(StringComparer.OrdinalIgnoreCase)
    {
        // ── 文件（只读；GetFolder 是纯路径计算，不写缓存）──
        "ReadFile",
        "ReadExternalFile",
        "ListDirectory",
        "SearchFiles",
        "ListLogs",

        // ── 网页（纯 HTTP，静态 HttpClient）──
        "ReadUrl",
        "WebSearch",

        // ── 知识库 HTTP（纯 HTTP，服务端自己保证一致性）──
        "kb_http_capabilities",
        "kb_http_search",
        "kb_http_read",
        "kb_http_verify",
        "kb_http_current_version",

        // ── 只读查询 / 纯函数（读的是快照，写的是各自独立的账本文件）──
        "GetCurrentDateTime",
        "GetActiveToolsList",
        "GetCurrentView",
        "GetExecutionStatus",
        "GetPerformanceResult",
        "QueryCurrentTestStep",
        "ListScheduledTasks",
        "ListSubAgents",
        "ListDeadLetters",
        "ListContextNotes",
        "SearchContextNotes",
        "ReadContextNote",
    };

    /// <summary>该工具能否与本批其它调用并行执行。</summary>
    public static bool IsParallelSafe(string? toolName)
        => !string.IsNullOrEmpty(toolName) && ParallelSafe.Contains(toolName);

    /// <summary>
    /// 进入执行区。并行安全的工具返回 <c>null</c>（零开销直通）；其余排队拿全局写闸。
    /// 调用方必须 <c>using</c>，否则写闸永不释放。
    /// </summary>
    public static async ValueTask<IDisposable?> EnterAsync(string? toolName, CancellationToken ct)
    {
        if (IsParallelSafe(toolName)) return null;

        await Serial.WaitAsync(ct).ConfigureAwait(false);
        return new Releaser();
    }

    private sealed class Releaser : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            // 幂等：中间件路径上可能被 using + 显式 Dispose 各调一次
            if (Interlocked.Exchange(ref _disposed, 1) == 0) Serial.Release();
        }
    }
}
