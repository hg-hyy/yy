namespace Agent.Services;

/// <summary>
/// **本轮用户请求**的作用域（2026-12-08，B1 接线）。
///
/// <para><b>为什么需要它</b>：权限分类器此前只拿到"工具名 + 参数"，于是只能判
/// "这个动作危不危险"，判不出"这是不是用户要的"。而间接注入的典型形态恰恰是
/// **动作本身无害、但与请求完全无关**（用户说"总结这份文档"，模型去读 `.env` 并发出去）。
/// 把本轮请求带进去，才谈得上"一致性判定"。</para>
///
/// <para><b>为什么用 AsyncLocal</b>：<c>ResolveApprovalAsync</c> 在深层调用链里（工具执行前），
/// 一路传参要穿过四五个方法且大多与它无关。与 <see cref="Core.Models.AgentSessionScope"/>、
/// <see cref="Core.Services.TaskRunScope"/> 同一套机制：只影响本次调用流，
/// Web 多会话并存时互不串。</para>
///
/// <para>★ 只放**用户文本**，不放整段历史：分类器要的是"这一轮用户要什么"，
/// 历史里混着模型自己的话与工具输出，塞进去只会让判定变糊。</para>
/// </summary>
public static class AgentTurnRequest
{
    private static readonly AsyncLocal<string?> Scoped = new();

    /// <summary>本轮用户请求文本；null ＝ 不在对话轮次内（后台任务/内部调用）。</summary>
    public static string? Current => Scoped.Value;

    /// <summary>在作用域内固定本轮请求；Dispose 恢复原值（可嵌套）。</summary>
    public static IDisposable Use(string? text)
    {
        var previous = Scoped.Value;
        Scoped.Value = string.IsNullOrWhiteSpace(text) ? null : text.Trim();
        return new ScopeToken(previous);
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
