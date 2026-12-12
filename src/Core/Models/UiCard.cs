namespace Core.Models;

/// <summary>
/// 一张**声明式 UI 卡片**（2026-12-01，生成式 UI）。
///
/// <para><b>为什么不直接生成 HTML/组件</b>：模型产出的东西必须可校验、可渲染、可拒绝。
/// 所以只允许五种固定形态，每种的数据都是纯 JSON：</para>
/// <list type="bullet">
/// <item><c>table</c> —— <c>{"columns":["名称","状态"],"rows":[["登录","通过"]]}</c></item>
/// <item><c>checklist</c> —— <c>{"items":[{"text":"…","done":true}]}</c></item>
/// <item><c>metrics</c> —— <c>{"items":[{"label":"通过率","value":"92%"}]}</c></item>
/// <item><c>timeline</c> —— <c>{"items":[{"time":"10:20","text":"…"}]}</c></item>
/// <item><c>markdown</c> —— 数据就是一段 Markdown 文本（<c>{"text":"…"}</c>）</item>
/// </list>
///
/// <para>前端拿到的是这个形状，不是任意代码 —— 这才是"生成式 UI"能安全落地的边界。</para>
/// </summary>
/// <param name="Kind">形态：table / checklist / metrics / timeline / markdown。</param>
/// <param name="Title">卡片标题（可空）。</param>
/// <param name="Json">该形态的数据（JSON 文本，已校验可解析）。</param>
public sealed record UiCard(string Kind, string Title, string Json);

/// <summary>
/// 卡片出口（AsyncLocal，2026-12-01）。
///
/// <para>与 <see cref="Core.Services.ScopedPlanApproval"/> 同构：<b>不设作用域时行为完全不变</b> ——
/// 桌面/控制台没有渲染位，工具就退回 Markdown 文本，用户照样看得到内容。
/// Web 每轮对话立一个作用域，把卡片翻成 SSE 的 <c>CUSTOM ui.card</c>。</para>
/// </summary>
public static class ScopedUiCard
{
    private static readonly AsyncLocal<Action<UiCard>?> Sink = new();

    /// <summary>当前是否有渲染位。false 时工具应退回文本形态，而不是假装渲染成功。</summary>
    public static bool HasSink => Sink.Value is not null;

    public static void Emit(UiCard card) => Sink.Value?.Invoke(card);

    public static IDisposable Use(Action<UiCard>? sink)
    {
        var previous = Sink.Value;
        Sink.Value = sink;
        return new ScopeToken(previous);
    }

    private sealed class ScopeToken(Action<UiCard>? previous) : IDisposable
    {
        public void Dispose() => Sink.Value = previous;
    }
}
