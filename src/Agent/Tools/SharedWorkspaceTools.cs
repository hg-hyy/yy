using Core.Services;
using Microsoft.Extensions.AI;
using System.ComponentModel;

namespace Agent.Tools;

/// <summary>
/// 共享工作区（黑板）工具集 —— 多 Agent 协作的读写通道。
///
/// <para>与 <see cref="TestBridgeProvider"/> 命令桥的分工：</para>
/// <list type="bullet">
///   <item><description><b>桥</b>：穿"现在做什么"（继续/跳过/中止），是控制面；</description></item>
///   <item><description><b>黑板</b>：放"已经发生了什么"（跑了哪几步、哪条挂了、错误栈），是事实面。</description></item>
/// </list>
///
/// <para>刻意做成实例类：工具要绑定「本会话 + 本 Agent 的名字」，多个 Agent 共用一个
/// <see cref="SharedWorkspace"/> 实例，但各自带自己的 author 署名，读回来时能分清谁写的。</para>
/// </summary>
public sealed class SharedWorkspaceTools
{
    private readonly SharedWorkspace _workspace;
    private readonly Func<string?> _conversationIdProvider;
    private readonly string _author;

    public SharedWorkspaceTools(
        SharedWorkspace workspace,
        Func<string?> conversationIdProvider,
        string author = "agent")
    {
        _workspace = workspace ?? new SharedWorkspace();
        _conversationIdProvider = conversationIdProvider ?? (static () => null);
        _author = string.IsNullOrWhiteSpace(author) ? "agent" : author;
    }

    private string? ConversationId => _conversationIdProvider();

    /// <summary>导出为可注册到 Agent 的函数集合。</summary>
    public IEnumerable<AIFunction> AsFunctions()
    {
        yield return AIFunctionFactory.Create(ReadWorkspace);
        yield return AIFunctionFactory.Create(PostWorkspace);
    }

    [Description("读取共享工作区：其它 Agent（如自动化执行 Agent）写下的最新事实。写报告/做结论前先读，不要凭对话记忆猜执行结果。")]
    public string ReadWorkspace(
        [Description("只读某个槽位（如 execution/summary）；留空读取全部")] string? key = null)
    {
        if (!string.IsNullOrWhiteSpace(key))
        {
            var one = _workspace.Read(ConversationId, key);
            return one ?? $"工作区里没有 [{key}] 这个槽位。";
        }

        var all = _workspace.Snapshot(ConversationId);
        return string.IsNullOrWhiteSpace(all) ? "共享工作区目前是空的。" : all;
    }

    [Description("往共享工作区写一条事实（覆盖同名槽位），供其它 Agent 读取。例如执行结果、失败清单、报告草稿、关键结论。")]
    public string PostWorkspace(
        [Description("槽位名，建议用 分区/名称 形式，如 execution/summary、execution/failures、report/draft")] string key,
        [Description("要写入的事实内容，尽量结构化、精简，不要粘整篇日志")] string content)
    {
        if (string.IsNullOrWhiteSpace(key)) return "槽位名为空，未写入。";
        if (string.IsNullOrWhiteSpace(content)) return "内容为空，未写入。";

        _workspace.Post(ConversationId, key, content, _author);
        return $"已写入工作区 [{key.Trim()}]（{content.Length} 字）。";
    }
}
