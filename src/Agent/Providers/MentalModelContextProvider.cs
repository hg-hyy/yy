using Core.Models;
using Core.Services;
using Microsoft.Agents.AI;

namespace Agent.Providers;

/// <summary>
/// 把「常驻答案」（mental model）注入上下文（2026-12-05，调研报告 ⑤）。
///
/// <para><b>与 <see cref="WorkingMemoryContextProvider"/> 的分工</b>：那个注入的是
/// 「这次会话里确认了什么」（随会话走）；这个注入的是「这个项目里一直成立的事实」（跨会话）。
/// 后者的问题本来会被反复检索——每轮都去 RAG 查一遍"这个项目怎么构建"，
/// 比问题本身还贵。常驻答案的全部价值就是**读的时候零检索**。</para>
///
/// <para><b>刷新策略</b>：不在每轮重算（要扫全部会话）。注入时看 <c>mental-models.json</c>
/// 是否过期（&gt; 1 小时），过期就在**后台**重算 —— 本次注入用旧值，下一轮自动变新。</para>
/// </summary>
public sealed class MentalModelContextProvider : OnDemandContextProvider
{
    private static readonly TimeSpan MaxAge = TimeSpan.FromHours(1);
    private static int _refreshing;

    private readonly WorkingMemoryService _memory;
    private readonly int _maxChars;

    public MentalModelContextProvider(WorkingMemoryService memory, int maxChars = 2000)
    {
        _memory = memory ?? new WorkingMemoryService();
        _maxChars = maxChars > 0 ? maxChars : 2000;
    }

    protected override string[][] TriggerGroups => [];
    protected override bool AlwaysInject => true;

    protected override ValueTask<AIContext> ProvideAIContextAsync(
        InvokingContext context, CancellationToken ct = default)
    {
        MaybeRefreshInBackground();

        var text = MentalModelService.Render(MentalModelService.Load());

        // ⚠️ 必须返回非 null 的 AIContext（框架会直接解引用 Instructions）
        if (string.IsNullOrWhiteSpace(text))
            return new ValueTask<AIContext>(new AIContext { Instructions = "" });

        if (text.Length > _maxChars)
            text = text[.._maxChars] + "\n…（常驻答案过多，已截断；要完整列表用 ReadMentalModels）";

        return new ValueTask<AIContext>(new AIContext { Instructions = text });
    }

    /// <summary>过期就后台重算，且同一时刻只允许一个在跑（多会话并发时不会重复扫盘）。</summary>
    private void MaybeRefreshInBackground()
    {
        try
        {
            var path = MentalModelService.PathOf();
            if (File.Exists(path) && DateTime.Now - File.GetLastWriteTime(path) < MaxAge) return;
            if (Interlocked.CompareExchange(ref _refreshing, 1, 0) != 0) return;

            _ = Task.Run(() =>
            {
                try { MentalModelService.Refresh(_memory); }
                catch { /* 提纯失败不影响对话 */ }
                finally { Interlocked.Exchange(ref _refreshing, 0); }
            });
        }
        catch
        {
            // 任何 IO 异常都不该影响注入
        }
    }
}
