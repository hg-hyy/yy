using Microsoft.Extensions.AI;
using Core.Services;
using System.ComponentModel;
using System.Text;

namespace Agent.Tools;

/// <summary>
/// 待办工具（<c>TodoWrite</c> / <c>TodoRead</c>）。
///
/// <para>借鉴 DeepSeek Harness 的 <c>todo</c> 子系统：解决的失败模式是
/// **多步任务做到一半忘了进度**——重复劳动、漏做步骤，用户也看不出它在干什么。
/// 它的关键取舍是「整表覆盖 + 无 id + 三态」，本类照此实现。</para>
///
/// <para>刻意做成<b>实例</b>类（与 <see cref="WorkingMemoryTools"/> 一致）：待办按会话隔离，
/// 会话 id 用委托延迟取，切换会话不必重建 Agent。</para>
/// </summary>
public sealed class TodoTools
{
    private readonly AgentTodoStore _store;
    private readonly Func<string?> _sessionIdProvider;
    private readonly Action<string?>? _onChanged;

    /// <param name="onChanged">
    /// 写入后通知（payload = 会话 id）。界面只读待办面板靠它刷新——
    /// TodoWrite 是模型工具，调用时机不可预测，轮询文件既慢又会漏。
    /// </param>
    public TodoTools(AgentTodoStore? store = null, Func<string?>? sessionIdProvider = null,
        Action<string?>? onChanged = null)
    {
        _store = store ?? new AgentTodoStore();
        _sessionIdProvider = sessionIdProvider ?? (static () => null);
        _onChanged = onChanged;
    }

    private void NotifyChanged(string? sessionId)
    {
        try { _onChanged?.Invoke(sessionId); }
        catch { /* UI 通知是旁路，绝不能把一次成功的 TodoWrite 变成失败 */ }
    }

    /// <summary>导出为可注册到 Agent 的函数集合。</summary>
    public IEnumerable<AIFunction> AsFunctions()
    {
        yield return AIFunctionFactory.Create(TodoRead);
        yield return AIFunctionFactory.Create(TodoWrite);
    }

    [Description(
        "读取当前会话的待办清单。开始一轮工作前先读一次，避免重复已完成步骤或漏做。\n" +
        "返回渲染后的清单（[ ] 待办 / [~] 进行中 / [x] 完成）。")]
    public string TodoRead()
    {
        var items = _store.Load(_sessionIdProvider());
        return AgentTodoStore.Render(items);
    }

    [Description(
        "用给定 JSON 数组**整表覆盖**当前会话的待办清单（不是增量追加）。\n" +
        "用于多步任务：开工前把步骤列全，每完成一步把该条状态改成 completed 并重新提交整表。\n" +
        "格式：[{\"content\":\"生成登录用例\",\"status\":\"pending\"}]；status 只能是 pending / in_progress / completed。\n" +
        "传 [] 表示清空。单表最多 50 条；content 必须是祈使句，一句话说清做什么，不要写过程。\n" +
        "注意：提交后**整表替换**，所以每次都要把未完成的条目一起带上，否则它们会丢。")]
    public string TodoWrite(
        [Description("完整的待办 JSON 数组，例如 [{\"content\":\"跑冒烟用例\",\"status\":\"in_progress\"}]；传 [] 清空")] string todosJson)
    {
        var sessionId = _sessionIdProvider();

        if (!AgentTodoStore.TryParse(todosJson, out var items, out var error))
            return "✗ 未写入：\n" + error;

        var invalid = items
            .Select((item, index) => (item, index))
            .Where(x => !TodoStatus.IsValid(x.item.Status))
            .Select(x => $"第 {x.index + 1} 条 status=\"{x.item.Status}\"")
            .ToList();

        if (invalid.Count > 0)
        {
            return "✗ 未写入：存在非法 status。\n" +
                   string.Join("\n", invalid) +
                   "\n允许值只有 pending / in_progress / completed；请改正后整表重新提交。";
        }

        if (items.All(i => string.IsNullOrWhiteSpace(i.Content)))
        {
            _store.Clear(sessionId);
            NotifyChanged(sessionId);
            return "✓ 待办已清空（空表）。";
        }

        _store.Save(sessionId, items);
        NotifyChanged(sessionId);

        var saved = _store.Load(sessionId);
        var sb = new StringBuilder();
        sb.AppendLine("✓ 待办已更新（整表覆盖）");
        sb.AppendLine(AgentTodoStore.Render(saved));
        return sb.ToString().TrimEnd();
    }
}
