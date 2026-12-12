using Core.Services;
using Microsoft.Extensions.AI;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Agent.Middlewares;

/// <summary>
/// 把 <see cref="AgentHookEngine"/> 挂到**每一次工具调用**上（2026-12-07，G6）。
///
/// <para><b>要解决的</b>：hooks 引擎早就有了（5 事件 + 超时杀进程树 + fail-safe），
/// 但只有控制台 <c>AgentConsoleViewModel</c> 在调 —— 也就是说
/// <b>WPF 聊天、Web 宿主、定时任务、子 Agent 派出去的活，全都不受企业策略约束</b>。
/// 企业想"任何 shell 命令都先过一遍审计脚本"，在控制台之外完全落不了地。</para>
///
/// <para><b>为什么包在 <see cref="AIFunction"/> 这一层</b>：工具是在
/// <c>FunctionInvokingChatClient</c> 内部执行的，<c>IChatClient</c> 中间件只看得到
/// 消息流（模型想调什么 / 结果是什么），<b>看不到"执行前"</b>，因此无法阻断。
/// 包 <c>AIFunction</c> 是唯一能"在真正执行之前说不"的位置。</para>
///
/// <para><b>★ 顺序：审批在外、hook 在内。</b>
/// <c>FunctionInvokingChatClient</c> 靠**类型**（<see cref="ApprovalRequiredAIFunction"/>）
/// 识别"这次调用要不要问用户"。如果在外层再包一层，类型就被盖掉了 ——
/// G1 刚补上的审批会整体失效，而且没有任何报错。所以必须
/// <c>解包 → 包 hook → 重包审批</c>，见 <see cref="WrapPreservingApproval"/>。</para>
///
/// <para><b>代价</b>：hook 因此运行在"用户已经点了允许"之后。对**不需要审批**的工具
/// （只读、静默执行的那些）语义完全正确；对需要审批的工具，hook 是"批准后的最后一道企业策略"，
/// 而不是"决定要不要问用户"。这个差异写在 <c>docs/agent-gap-verification-2026-12-07.md</c> §8。</para>
///
/// <para><b>成本</b>：没配 hook 时只多一次带 mtime 缓存的配置读取 + 空表遍历
/// （<see cref="AgentHookEngine.Load"/> 命中缓存时只剩一次 stat）。配了才起进程。</para>
/// </summary>
internal sealed class HookAIFunction : DelegatingAIFunction
{
    /// <summary>
    /// 引擎是无状态的（配置从文件读、带 mtime 缓存），全进程一个就够。
    /// <para>★ 不要每个工具一个实例：那会让配置缓存命中率变成 1/N，等于没缓存。</para>
    /// </summary>
    private static readonly AgentHookEngine Engine = new();

    private readonly string _toolName;

    private HookAIFunction(AIFunction inner) : base(inner) => _toolName = inner.Name;

    /// <summary>包一层 hook。已经是 <see cref="HookAIFunction"/> 就原样返回（防止重复包）。</summary>
    public static AIFunction Wrap(AIFunction inner)
        => inner is HookAIFunction ? inner : new HookAIFunction(inner);

    /// <summary>
    /// 保留审批语义地包 hook：<c>解包 → 包 hook → 重包审批</c>。
    ///
    /// <para>为什么必须解包：<c>FunctionInvokingChatClient</c> 靠**类型**
    /// （<see cref="ApprovalRequiredAIFunction"/>）判断"这次调用要不要问用户"。
    /// 直接 <c>Wrap(approval)</c> 会把类型盖成 <see cref="DelegatingAIFunction"/>，
    /// G1 刚补上的审批**整体失效且零报错**。</para>
    ///
    /// <para>为什么用反射：<c>ApprovalRequiredAIFunction</c> 是 <c>sealed</c>（不能继承），
    /// 而 <c>DelegatingAIFunction.InnerFunction</c> 是 <c>protected</c>（跨实例读不到）。
    /// 只剩反射一条路。</para>
    ///
    /// <para><b>读不到就不包</b>：反射失效（MEAI 升级改名）时宁可 hook 不生效，也不能让审批失效——
    /// 前者是"企业策略没跑"，后者是"任何 shell 都能直接执行"。同时记一条 warning 让它可见，
    /// 并由 <c>StudioTest.HookChainTests</c> 钉住"反射必须读得到"。</para>
    /// </summary>
    public static AIFunction WrapPreservingApproval(AIFunction fn)
    {
        if (fn is not ApprovalRequiredAIFunction approval) return Wrap(fn);

        if (InnerFunctionProperty?.GetValue(approval) is not AIFunction inner)
        {
            WarnOnce("HookAIFunction 读不到 ApprovalRequiredAIFunction 的内层函数（MEAI 可能改了成员名）。"
                     + "为保证审批不被绕过，这些工具**没有**包 hook。");
            return fn;
        }

        return new ApprovalRequiredAIFunction(Wrap(inner));
    }

    /// <summary>MEAI 的 protected 成员；读一次缓存。</summary>
    private static readonly System.Reflection.PropertyInfo? InnerFunctionProperty =
        typeof(DelegatingAIFunction).GetProperty(
            "InnerFunction",
            System.Reflection.BindingFlags.Instance
            | System.Reflection.BindingFlags.NonPublic
            | System.Reflection.BindingFlags.Public);

    /// <summary>仅供测试：反射是否真的能读到内层函数（读不到说明 MEAI 改了结构）。</summary>
    internal static bool CanReadInnerFunction => InnerFunctionProperty is not null;

    private static int _warned;

    private static void WarnOnce(string message)
    {
        if (Interlocked.Exchange(ref _warned, 1) == 1) return;
        try { LogService.Instance.AddLog("Hooks", message, "warning"); } catch { }
    }

    protected override async ValueTask<object?> InvokeCoreAsync(
        AIFunctionArguments arguments, CancellationToken cancellationToken)
    {
        var argsJson = SerializeArguments(arguments);

        // ── ① PreToolUse：可以拒绝 ────────────────────────────────────────
        var pre = await SafeRunAsync("PreToolUse", argsJson, cancellationToken);
        if (pre.FirstOrDefault(r => r.Blocked) is { } denied)
        {
            // 返回**字符串结果**而不是抛异常：模型看得到理由，可以改方案；
            // 抛异常会被框架包成"工具执行失败"，模型只会重试同一个调用。
            return $"[已拒绝] hook「{denied.HookName}」不允许本次调用：{denied.DenyReason}";
        }

        // ── ② 真正执行 ───────────────────────────────────────────────────
        object? result;
        try
        {
            result = await base.InvokeCoreAsync(arguments, cancellationToken);
        }
        catch (Exception ex)
        {
            // 失败也要让 PostToolUse 看到（审计要记"这次调用炸了"，不是只记成功的）
            await SafeRunAsync("PostToolUse", argsJson + $"\n[error] {ex.GetType().Name}: {ex.Message}",
                cancellationToken);
            throw;
        }

        // ── ③ PostToolUse：工具已经执行，只能标记，不能撤销 ──────────────
        var post = await SafeRunAsync("PostToolUse", argsJson, cancellationToken);
        if (post.FirstOrDefault(r => r.Blocked) is { } flagged)
        {
            // ★ 不替换结果，只在后面追加一句 —— 替换会让模型以为"工具返回的就是这个"。
            return $"{result}\n\n[hook「{flagged.HookName}」已标记本次调用：{flagged.DenyReason}]";
        }

        return result;
    }

    /// <summary>
    /// 引擎本身 fail-safe（每个 hook 独立 try、超时杀进程树），这里再兜一层：
    /// hook 是可选增强，<b>任何异常都不能让工具调用失败</b>。
    /// </summary>
    private async Task<List<AgentHookResult>> SafeRunAsync(
        string eventName, string context, CancellationToken ct)
    {
        try
        {
            return await Engine.RunAsync(eventName, context, _toolName, ct);
        }
        catch
        {
            return [];
        }
    }

    /// <summary>
    /// 把参数序列化成 JSON 交给 hook（<c>HOOK_CONTEXT</c>）。
    /// <para>取不到就返回 <c>{}</c>：hook 拿不到参数最多判不准，不该因此让调用失败。</para>
    /// </summary>
    private static string SerializeArguments(AIFunctionArguments arguments)
    {
        try
        {
            var map = new Dictionary<string, object?>(StringComparer.Ordinal);
            foreach (var pair in arguments) map[pair.Key] = pair.Value;

            return JsonSerializer.Serialize(map, HookJsonOptions);
        }
        catch
        {
            return "{}";
        }
    }

    private static readonly JsonSerializerOptions HookJsonOptions = new()
    {
        // 中文参数不要被转成 \uXXXX：hook 脚本里直接读，转义后肉眼没法看
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        WriteIndented = false,
    };
}
