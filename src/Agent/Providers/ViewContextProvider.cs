using Core.Interfaces;
using Core.Models;
using Microsoft.Agents.AI;

namespace Agent.Providers;

/// <summary>
/// 注入「用户当前在哪一页」。
///
/// ★ 2026-10-31 两次修正：
///
/// ① **取消指纹去重**（上一轮已改）：Instructions 不进对话历史，去重 = 第 2 轮起失忆。
///
/// ② **取消触发词门控**（本轮）：它原来继承 <see cref="OnDemandContextProvider"/>，
///    靠 <c>打开/切换/视图/文件/资源/explorerpanel</c> 这些词命中才注入。
///    结果就是用户说的那句最典型的话恰好不触发 ——
///    「**这个页面**的用例为什么失败」「把**当前**这一页导出」里没有任何触发词，
///    模型拿不到当前页面，只能反问"你在哪个页面"。而这条内容只有二十来个 token，
///    每轮都带上远比自己猜便宜。用户的抱怨"通过对话能切页面，但 agent 记不住当前页面"
///    说的就是这个：切换那一下它能看见（因为说了"切换"），之后就一直不知道了。
///
/// 页面名的翻译交给 <see cref="StudioViewCatalog.DescribeCurrentView"/>：
/// <c>CurrentView</c> 里躺的是内部名（TestRunView / ExplorerPanel …），
/// 直接丢给模型等于给个它读不懂的标识符。
/// </summary>
public sealed class ViewContextProvider : OnDemandContextProvider
{
    private readonly IStudioInterface _defaultAppContext;

    /// <summary>会话级上下文（2026-11-22）：[当前页面] 是"谁在看哪个页面"，
    /// 多人共用一个宿主时不能拿进程级的视图名冒充别人的界面。</summary>
    private IStudioInterface _appContext => Core.Services.ScopedAppContext.Current ?? _defaultAppContext;

    public ViewContextProvider(IStudioInterface appContext) => _defaultAppContext = appContext;

    protected override string[][] TriggerGroups => [];

    /// <summary>不看触发词，每轮必给。</summary>
    protected override bool AlwaysInject => true;

    protected override ValueTask<AIContext> ProvideAIContextAsync(
        InvokingContext context, CancellationToken ct = default)
    {
        var view = StudioViewCatalog.DescribeCurrentView(_appContext.CurrentView);
        return ValueTask.FromResult(new AIContext
        {
            Instructions = $"[当前页面] {view}"
        });
    }

    protected override ValueTask StoreAIContextAsync(
        InvokedContext context, CancellationToken ct = default)
        => ValueTask.CompletedTask;
}
