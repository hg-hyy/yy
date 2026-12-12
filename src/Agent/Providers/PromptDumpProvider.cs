using System.Text;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;

namespace Agent.Providers;

/// <summary>
/// 把**本轮实际要发给模型的内容**落成文件（2026-11-22，仅用于成本诊断）。
///
/// <para><b>为什么需要</b>：实测每轮输入约 13k token，可编辑的两份 md 只解释了 ~2.7k，
/// 剩下 10k 分散在十几个 <c>AIContextProvider</c> 的注入里。不把最终内容 dump 出来，
/// 优化就只能靠猜 —— 而"猜哪段占大头"在这个项目里已经被证明是错的（曾经以为是工具 schema）。</para>
///
/// <para><b>放在链尾</b>：这样 <c>ctx.AIContext</c> 已经并入了前面所有 Provider 的贡献，
/// 看到的就是"即将发出去的那一份"。</para>
///
/// <para><b>默认关闭</b>：<see cref="Directory"/> 为空时不注册；宿主用 <c>--dump-prompt</c> 打开。
/// dump 里含工作区内容与用户问题，别在共享环境开着跑。</para>
/// </summary>
public sealed class PromptDumpProvider : OnDemandContextProvider
{
    /// <summary>输出目录。为空 ＝ 本功能关闭（宿主不带 --dump-prompt 时的情况）。</summary>
    public static string? Directory { get; set; }

    private readonly string _dir;
    private readonly string _tag;
    private int _seq;

    public PromptDumpProvider(string dir, string tag)
    {
        _dir = dir;
        _tag = tag;
    }

    protected override string[][] TriggerGroups => [];

    protected override bool AlwaysInject => true;

    protected override ValueTask<AIContext> ProvideAIContextAsync(InvokingContext context, CancellationToken ct = default)
    {
        try { Dump(context); }
        catch { /* 诊断失败不能影响正常对话 */ }

        // 不注入任何内容：我们只是观察者
        return ValueTask.FromResult(new AIContext());
    }

    /// <summary>只保留最近 N 个 dump —— 每轮一个 35KB 的文件，长期开着会把盘写满。</summary>
    private const int KeepFiles = 50;

    private void Prune()
    {
        try
        {
            var stale = new DirectoryInfo(_dir).GetFiles("prompt-*.md")
                .OrderByDescending(f => f.LastWriteTimeUtc)
                .Skip(KeepFiles)
                .ToArray();

            foreach (var file in stale) file.Delete();
        }
        catch { /* 清理失败不影响 dump */ }
    }

    private void Dump(InvokingContext ctx)
    {
        System.IO.Directory.CreateDirectory(_dir);
        Prune();

        var n = Interlocked.Increment(ref _seq);
        var stamp = DateTime.Now.ToString("HHmmss");
        var file = Path.Combine(_dir, $"prompt-{_tag}-{stamp}-{n}.md");

        var ai = ctx.AIContext;
        var instructions = ai.Instructions ?? string.Empty;
        var messages = ai.Messages?.ToList() ?? [];
        var tools = ai.Tools?.ToList() ?? [];

        var sb = new StringBuilder();
        sb.AppendLine($"# 本轮实际发送内容 {DateTime.Now:yyyy-MM-dd HH:mm:ss}");
        sb.AppendLine($"tag = {_tag}");
        sb.AppendLine();
        sb.AppendLine("| 组成 | 字符数 |");
        sb.AppendLine("|---|---|");
        sb.AppendLine($"| Instructions | {instructions.Length} |");
        sb.AppendLine($"| Messages | {messages.Sum(m => (m.Text ?? "").Length)} |");
        sb.AppendLine($"| Tools（函数定义数） | {tools.Count} |");
        sb.AppendLine();
        sb.AppendLine($"## Instructions（{instructions.Length} 字符）");
        sb.AppendLine();
        sb.AppendLine(instructions);
        sb.AppendLine();

        sb.AppendLine($"## Messages（{messages.Count} 条）");
        sb.AppendLine();
        foreach (var message in messages)
        {
            var text = message.Text ?? string.Empty;
            sb.AppendLine($"### {message.Role} · {text.Length} 字符");
            sb.AppendLine();
            // 不截断：要看清全貌；文件只在本机 logs 下
            sb.AppendLine(text);
            sb.AppendLine();
        }

        sb.AppendLine($"## Tools（{tools.Count} 个）");
        sb.AppendLine();
        foreach (var tool in tools)
        {
            var name = tool is AIFunction fn ? fn.Name : tool.GetType().Name;
            sb.AppendLine($"- {name}");
        }

        File.WriteAllText(file, sb.ToString());
        Console.WriteLine($"[prompt-dump] {file}（Instructions {instructions.Length} 字符 / {messages.Count} 条消息 / {tools.Count} 个工具）");
    }
}
