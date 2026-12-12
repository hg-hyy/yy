using Agent.Middlewares;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;

namespace Agent.Providers;

/// <summary>
/// 链尾的 system 前缀稳定性观察者（2026-12-04，P2-15）。
///
/// <para><b>位置</b>：注册在**最后**（<c>SubAgentRoutingHintProvider</c> 之后）。只有链尾的
/// <c>ctx.AIContext.Instructions</c> 才是"前面所有 Provider 贡献合并后的结果"，
/// 这也正是即将发给模型的那一份。</para>
///
/// <para><b>不注入任何内容</b>：只读观察者，返回空 <see cref="AIContext"/>，
/// 对提示词逐字无影响 —— 这是它可以默认开启的前提。</para>
///
/// <para><b>为什么要把 identity 单独传进来</b>：<c>ChatOptions.Instructions</c>（身份 + 纪律策略）
/// 与 <c>AIContext.Instructions</c>（Provider 贡献）是两条路径，框架在发送时才合并。
/// 只读 <c>ctx.AIContext.Instructions</c> 会漏掉前者 —— 而前者恰恰是最大的一段。</para>
/// </summary>
public sealed class PromptStabilityProvider : OnDemandContextProvider
{
    private readonly string _identity;
    private readonly string[] _toolNames;
    private readonly string? _model;
    private readonly Func<string?>? _sessionKey;

    public PromptStabilityProvider(
        string? identity,
        IEnumerable<string>? toolNames,
        string? model,
        Func<string?>? sessionKeyProvider = null)
    {
        _identity = identity ?? "";
        _toolNames = toolNames?.ToArray() ?? [];
        _model = model;
        _sessionKey = sessionKeyProvider;
    }

    protected override string[][] TriggerGroups => [];

    protected override bool AlwaysInject => true;

    protected override ValueTask<AIContext> ProvideAIContextAsync(InvokingContext context, CancellationToken ct = default)
    {
        try
        {
            var providerText = context.AIContext?.Instructions;

            // 框架可能把 Provider 贡献的 tools 也并进 AIContext；只取名字，不碰实例。
            // 顺序＝挂载顺序，与"单调挂载保前缀缓存"的判据同源。
            var merged = _toolNames;
            var extra = context.AIContext?.Tools?
                .OfType<AIFunction>()
                .Select(f => f.Name)
                .Where(n => !string.IsNullOrWhiteSpace(n))
                .ToArray() ?? [];

            if (extra.Length > 0)
            {
                var known = new HashSet<string>(_toolNames, StringComparer.Ordinal);
                merged = [.. _toolNames, .. extra.Where(known.Add)];
            }

            string? key = null;
            try { key = _sessionKey?.Invoke(); } catch { /* 取会话键失败按 default 记 */ }

            PromptCacheMeter.Observe(key, _model, _identity, providerText, merged);
        }
        catch
        {
            // 观察者失败不能影响对话（与 PromptDumpProvider 同一纪律）
        }

        return ValueTask.FromResult(new AIContext());
    }
}
