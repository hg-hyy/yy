using Core.Interfaces;
using Microsoft.Agents.AI;

namespace Agent.Providers;

/// <summary>
/// 注入"当前产品 / 版本"这一业务选择器。
///
/// ★ 2026-10-31：**取消指纹去重**。
///   以前这里按 "产品|版本" 做 <c>IsSameAsLast</c>，内容不变就不注入，
///   注释写的是"只在切换时更新"。但 <see cref="AIContext.Instructions"/>
///   只对本次请求生效、**不会写进对话历史**（见 AgentFactory / 框架注释），
///   所以"下一轮不再注入"等于"下一轮模型不知道当前是哪个产品"——
///   它只能靠上一轮自己的回复去猜，猜不到就开始瞎编版本号。
///   这段内容只有十几个 token，每轮给一次才是正确取舍。
///
/// ★ 同时删掉原来的 <c>[工具] a,b,c…</c> 一行：
///   它的数据源是 <c>AgentFactory</c> 里的 <c>effectiveFilter ?? allToolNames</c>，
///   也就是**已经在 ChatOptions.Tools 里挂上的那批函数本身**。
///   函数定义自带 name/description，这段纯文本属于重复付费；
///   全量模式下（filter 为 null）还会把上百个工具名拼成上千字符每轮发一遍。
/// </summary>
public class AppContextProvider : AIContextProvider
{
    private readonly IStudioInterface _defaultAppContext;

    /// <summary>会话级上下文（2026-11-22）：[产品] 这行必须反映"这个会话选的产品"，
    /// 否则 Web 上两个会话会看到同一份（进程级的）产品名。</summary>
    private IStudioInterface _appContext => Core.Services.ScopedAppContext.Current ?? _defaultAppContext;

    public AppContextProvider(IStudioInterface studioInterface) => _defaultAppContext = studioInterface;

    protected override ValueTask<AIContext> ProvideAIContextAsync(
        InvokingContext context, CancellationToken ct = default)
    {
        if (_appContext.CurrentProductModel is null)
            return ValueTask.FromResult(new AIContext());

        var product = _appContext.CurrentProductModel.ProductName;

        // 版本：实例上的活动版本 → 会话作用域（远程会话没有 UI 去设 ActiveVersionModel）
        var version = _appContext.CurrentProductModel.ActiveVersionModel?.VersionNumber;
        if (string.IsNullOrWhiteSpace(version))
            version = Core.Services.ScopedProduct.Current?.Version;

        // 旧实现是把两个字符串直接相接（"TestStudio1.0.3"），版本号读起来像产品名的一部分。
        var text = string.IsNullOrWhiteSpace(version)
            ? $"[产品] {product}"
            : $"[产品] {product} {version}";

        return ValueTask.FromResult(new AIContext { Instructions = text });
    }

    protected override ValueTask StoreAIContextAsync(
        InvokedContext context, CancellationToken ct = default)
        => ValueTask.CompletedTask;
}
