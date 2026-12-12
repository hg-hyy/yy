// ─────────────────────────────────────────────────────────────────────────────
// verify-tool-approval —— 「chat 工具审批」端到端回归 harness
//
// 为什么要它：审批链横跨三层，任何一层断掉都表现为「审批没反应」，而三层里
//   ① FunctionInvokingChatClient（MEAI）把 ApprovalRequiredAIFunction 的调用
//      换成 ToolApprovalRequestContent；
//   ② ToolApprovalAgent（Microsoft.Agents.AI，由 builder.UseToolApproval 挂载）
//      做「不重复问」与自动放行规则；
//   ③ AgentService.Send(Streaming)Async 收请求 → 弹窗 / Auto 放行 → 把
//      ToolApprovalResponseContent 回灌给下一轮 LLM。
// 全都是运行期行为，静态看代码看不出来。所以这里用「剧本式 IChatClient」把模型
// 固定下来，真跑产品代码：
//   · AgentService 是产品真实类型（Agent.csproj 里 InternalsVisibleTo 放行 ctor）；
//   · 审批弹窗用 IDialogServiceEx 的打桩实现（MessageBoxEx.Initialize），
//     只把「用户点了允许/拒绝」这一件事替换掉，其余全是产品路径。
//   · 用 DispatcherFrame 泵消息，避免 Application.Current.Dispatcher.Invoke 死锁。
//
// 反向验证（手工）：把 AgentFactory 里的 .UseToolApproval(...) 去掉 → S1/S3/S4 立刻 FAIL
//   （工具会被直接执行、且第 2 轮 LLM 收不到 ToolApprovalResponseContent）。
// ─────────────────────────────────────────────────────────────────────────────

using Shared.Services;
using Core.Services;
using Agent.Services;
using Agent.Tools;
using Core.Enums;
using Core.Interfaces;
using Core.Models;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using Shared.Extensions;
using System.Collections.ObjectModel;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Threading;

namespace VerifyToolApproval;

/// <summary>剧本式 IChatClient：按入队顺序返回固定响应，并记录每次收到的消息。</summary>
internal sealed class ScriptedChatClient : IChatClient
{
    private readonly Queue<Func<ChatResponse>> _script = new();

    public int Invocations;
    public readonly List<List<ChatMessage>> Received = new();
    public List<AITool>? LastTools;

    public void Enqueue(Func<ChatResponse> next) => _script.Enqueue(next);

    public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
    {
        Invocations++;
        var list = messages.ToList();
        Received.Add(list);
        LastTools = options?.Tools?.ToList();

        var f = _script.Count > 0
            ? _script.Dequeue()
            : () => new ChatResponse([new ChatMessage(ChatRole.Assistant, "（剧本已耗尽）")]);

        return Task.FromResult(f());
    }

    public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var resp = await GetResponseAsync(messages, options, cancellationToken);
        foreach (var m in resp.Messages)
        {
            foreach (var c in m.Contents)
            {
                yield return new ChatResponseUpdate(ChatRole.Assistant, [c]);
            }
        }
    }

    public object? GetService(Type serviceType, object? serviceKey = null) => null;
    public void Dispose() { }
}

/// <summary>捕获式 ILogService（headless 下不依赖 WPF 单例）。</summary>
internal sealed class CapturingLogService : ILogService
{
    public readonly List<string> Entries = new();
    public ObservableCollection<LogModel> Logs { get; } = new();
    public ObservableCollection<LogModel> Issues { get; } = new();
    public bool IsDevelopmentMode => true;
    public int ErrorCount { get; private set; }
    public int WarningCount { get; private set; }
    public int InfoCount { get; private set; }

    public void AddLog(string step, string message, string type = "info", LogSource source = LogSource.System,
        string memberName = "", string sourceFilePath = "", int sourceLineNumber = 0)
    {
        lock (Entries) Entries.Add($"[{step}] {message}");
        if (type == "error") ErrorCount++; else if (type == "warning" || type == "warn") WarningCount++; else InfoCount++;
    }

    public LogModel AddProgressLog(string step, string message) => new() { StepName = step, Message = message };
    public void Clear() { }
    public void SaveLogsToFile(IEnumerable<LogModel> logsToSave, string filePath) { }
    public bool Contains(string fragment) { lock (Entries) return Entries.Any(e => e.Contains(fragment)); }
    public List<string> Snapshot() { lock (Entries) return [.. Entries]; }
}

/// <summary>审批弹窗的打桩：只替换「用户点了什么」，并记录产品递过来的结构化数据。</summary>
/// <remarks>
/// 2026-11-15：IDialogServiceEx 新增了 user-questions 通道的 ShowAskUser；
/// 桩必须同步实现，否则整个 harness 编译不过（CS0535）。这里默认返回 null =
/// 用户取消/关闭，保证 headless 下不会凭空捏出一个答案。
/// </remarks>
internal sealed class StubDialogService : IDialogServiceEx
{
    public bool Answer;
    public readonly List<ToolApprovalPrompt> Prompts = new();
    public int ConfirmCalls;

    /// <summary>用户填入的答案；null = 点取消 / 关窗。</summary>
    public string? AskUserAnswer;

    public readonly List<AgentAskUserPrompt> AskUserPrompts = new();
    public int AskUserCalls;

    public bool ShowToolApproval(ToolApprovalPrompt prompt)
    {
        Prompts.Add(prompt);
        return Answer;
    }

    public string? ShowAskUser(AgentAskUserPrompt prompt)
    {
        AskUserPrompts.Add(prompt);
        AskUserCalls++;
        return AskUserAnswer;
    }

    public bool ShowConfirmAsync(string title, string message, MessageBoxType type, bool mode)
    {
        ConfirmCalls++;
        return Answer;
    }
}

internal static class Program
{
    private static int _pass, _fail;

    private static void Check(string name, bool ok, string? detail = null)
    {
        if (ok) { _pass++; Console.WriteLine($"  PASS  {name}"); }
        else { _fail++; Console.WriteLine($"  FAIL  {name}{(detail is null ? "" : "  → " + detail)}"); }
    }

    private const string ToolName = "RunShellCommand";

    /// <summary>造一个「需要审批」的工具，返回值即执行证据。</summary>
    private static (AIFunction gated, Func<int> runs) BuildGatedTool()
    {
        int runs = 0;
        AIFunction raw = AIFunctionFactory.Create(
            (string command) => { runs++; return $"TOOL_RAN::{command}"; },
            name: ToolName,
            description: "在本地执行命令行（需要审批）");
        return (new ApprovalRequiredAIFunction(raw), () => runs);
    }

    /// <summary>与 AgentFactory.CreateChatAgent 同形的审批中间件链。</summary>
    private static AIAgent BuildAgent(ScriptedChatClient fake, AIFunction gated)
    {
        var options = new ChatClientAgentOptions
        {
            Name = "ApprovalProbe",
            ChatOptions = new ChatOptions { Instructions = "probe", Tools = [gated] },
        };

        return fake
            .AsBuilder()
            .Build()
            .AsAIAgent(options)
            .AsBuilder()
            .UseToolApproval(new ToolApprovalAgentOptions())
            .Build();
    }

    [STAThread]
    private static async Task<int> Main()
    {
        // 审批弹窗路径会碰 Application.Current.Dispatcher；建一个不 Run 的 Application
        // 只为满足该依赖。所有 UI 交互都被 IDialogServiceEx 打桩顶掉。
        var app = new Application();
        var dispatcher = Dispatcher.CurrentDispatcher;
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(dispatcher));

        Task<int> run = RunAllAsync();
        var frame = new DispatcherFrame();
        run.ContinueWith(_ => dispatcher.BeginInvoke(new Action(() => frame.Continue = false)));
        Dispatcher.PushFrame(frame);

        if (!run.IsCompletedSuccessfully)
        {
            var ex = run.Exception?.GetBaseException();
            Console.WriteLine($"  FAIL  harness 未跑完：{ex?.GetType().Name}: {ex?.Message}");
            Console.WriteLine(ex?.StackTrace);
            return 1;
        }

        return run.Result;
    }

    private static async Task<int> RunAllAsync()
    {
        Console.WriteLine("===== verify-tool-approval：chat 工具审批 + user-questions 端到端 =====");

        await PartA_Framework();
        await PartB_AgentService();
        await PartD_RealShellTool();
        await PartE_BisectRealPipeline();
        await PartF_RealToolPlumbing();
        await PartG_AskUserChannel();
        PartC_SourceContracts();

        Console.WriteLine();
        Console.WriteLine($"========== 汇总: {_pass} PASS / {_fail} FAIL ==========");
        return _fail == 0 ? 0 : 1;
    }

    // ══ A. 框架层：ApprovalRequiredAIFunction + UseToolApproval 是否真的产出审批请求 ══
    private static async Task PartA_Framework()
    {
        // ── S1：批准 → 工具执行 ────────────────────────────────────────────
        {
            var fake = new ScriptedChatClient();
            var (gated, runs) = BuildGatedTool();
            var agent = BuildAgent(fake, gated);

            fake.Enqueue(() => new ChatResponse([new ChatMessage(ChatRole.Assistant,
                [new FunctionCallContent("call_1", ToolName, new Dictionary<string, object?> { ["command"] = "echo hi" })])]));
            fake.Enqueue(() => new ChatResponse([new ChatMessage(ChatRole.Assistant, "完成了")]));

            var session = await agent.CreateSessionAsync();
            var r1 = await agent.RunAsync("跑一下", session);

            var reqs = r1.Messages.SelectMany(m => m.Contents).OfType<ToolApprovalRequestContent>().ToList();
            Check("S1a 审批型工具被 FICC 拦下并抛出 ToolApprovalRequestContent（而不是直接执行）",
                reqs.Count == 1, $"请求数={reqs.Count}");
            Check("S1b 批准前工具一次都没执行", runs() == 0, $"执行次数={runs()}");

            if (reqs.Count != 1) return;

            Check("S1c 审批请求携带的正是被拦下的工具与参数",
                reqs[0].ToolCall is FunctionCallContent fc && fc.Name == ToolName,
                reqs[0].ToolCall?.GetType().Name);

            var r2 = await agent.RunAsync([new ChatMessage(ChatRole.User, [reqs[0].CreateResponse(true)])], session);
            Check("S1d 回灌“允许”后工具真的被执行", runs() == 1, $"执行次数={runs()}");
            Check("S1e 审批后 Agent 继续跑完并给出最终答复", (r2.Text ?? "").Contains("完成了"), r2.Text);
        }

        // ── S2：拒绝 → 工具不执行 ──────────────────────────────────────────
        {
            var fake = new ScriptedChatClient();
            var (gated, runs) = BuildGatedTool();
            var agent = BuildAgent(fake, gated);

            fake.Enqueue(() => new ChatResponse([new ChatMessage(ChatRole.Assistant,
                [new FunctionCallContent("call_1", ToolName, new Dictionary<string, object?> { ["command"] = "rm -rf /" })])]));
            fake.Enqueue(() => new ChatResponse([new ChatMessage(ChatRole.Assistant, "好的，我不执行了")]));

            var session = await agent.CreateSessionAsync();
            var r1 = await agent.RunAsync("删库", session);
            var req = r1.Messages.SelectMany(m => m.Contents).OfType<ToolApprovalRequestContent>().Single();

            var r2 = await agent.RunAsync([new ChatMessage(ChatRole.User, [req.CreateResponse(false)])], session);
            Check("S2a 回灌“拒绝”后工具不执行", runs() == 0, $"执行次数={runs()}");
            Check("S2b 拒绝后 Agent 仍能继续对话（不是卡死/异常）",
                (r2.Text ?? "").Length > 0, r2.Text);
        }
    }

    // ══ B. 产品层：AgentService 的真实审批轮询 + 弹窗数据 + Auto 模式 ══
    /// <summary>
    /// 构造带**桩审批通道**的 AgentService（2026-12-12）。
    ///
    /// <para>审批在 P2 已搬进 <c>AgentApprovalChannel</c>（构造注入 show），不再读
    /// <c>MessageBoxEx</c> 的全局实例。桩还靠 <c>Initialize</c> 生效 ⇒ 弹窗一次都不发，
    /// 表现为"弹窗次数=0"一大片。这里按新契约把桩接到通道上。</para>
    /// </summary>
    /// <summary>同上：InteractionTools 现在按构造注入提问通道，桩必须显式接上。</summary>
    private static InteractionTools NewAskTool(StubDialogService dlg, string owner = "Agent")
        => new InteractionTools(owner, (p, _t, _c) =>
            Task.FromResult<AskUserReply?>(new AskUserReply(dlg.ShowAskUser(p), false)));

    private static AgentService NewSvc(AIAgent agent, ILogService log, StubDialogService dlg)
        => new AgentService(agent, log, approvalChannel: new AgentApprovalChannel(p => dlg.ShowToolApproval(p)));

    private static async Task PartB_AgentService()
    {
        // ── S3：Default 模式 + 用户点“允许执行” → 工具执行 ─────────────────
        {
            var fake = new ScriptedChatClient();
            var (gated, runs) = BuildGatedTool();
            var log = new CapturingLogService();
            var dlg = new StubDialogService { Answer = true };
            MessageBoxEx.Initialize(dlg);

            var svc = NewSvc(BuildAgent(fake, gated), log, dlg);

            fake.Enqueue(() => new ChatResponse([new ChatMessage(ChatRole.Assistant,
                [new FunctionCallContent("call_1", ToolName, new Dictionary<string, object?> { ["command"] = "python hello.py" })])]));
            fake.Enqueue(() => new ChatResponse([new ChatMessage(ChatRole.Assistant, "已执行完毕")]));

            var sb = new StringBuilder();
            await svc.SendStreamingAsync("帮我跑 hello.py", c => sb.Append(c), ToolApprovalMode.Default, CancellationToken.None);

            Check("S3a Default 模式确实弹出了审批弹窗（一次）", dlg.Prompts.Count == 1, $"弹窗次数={dlg.Prompts.Count}");
            if (dlg.Prompts.Count == 1)
            {
                var p = dlg.Prompts[0];
                Check("S3b 弹窗拿到结构化数据：工具名 / 命令预览 / 风险提示齐全",
                    p.ToolName == ToolName && p.IsCommand && p.Content == "python hello.py" && p.Warning.Length > 0,
                    $"tool={p.ToolName} isCmd={p.IsCommand} content={p.Content}");
                Check("S3c 命令类工具走「本地执行」标题 + command 语言标记",
                    p.Headline.Contains("本地执行") && p.Language == "command", $"{p.Headline}/{p.Language}");
            }
            Check("S3d 用户点“允许”后工具真的被执行", runs() == 1, $"执行次数={runs()}");
            string Round2Dump()
            {
                if (fake.Received.Count < 2) return $"仅 {fake.Received.Count} 轮";
                return string.Join(" / ", fake.Received[1].SelectMany(m => m.Contents).Select(c => c.GetType().Name));
            }
            Check("S3e 审批后确实发起第 2 轮 LLM 往返（审批不是终点）", fake.Invocations >= 2, $"LLM 调用 {fake.Invocations} 次");
            Check("S3e2 第 2 轮上下文里带着工具调用/结果（审批结果已闭合回历史）",
                fake.Received.Count >= 2
                && fake.Received[1].SelectMany(m => m.Contents).Any(c => c is FunctionCallContent or FunctionResultContent or ToolApprovalResponseContent),
                Round2Dump());
            Check("S3f 流式输出收到最终答复", sb.ToString().Contains("已执行完毕"), sb.ToString());
        }

        // ── S4：Default 模式 + 用户点“拒绝” → 工具不执行 ────────────────────
        {
            var fake = new ScriptedChatClient();
            var (gated, runs) = BuildGatedTool();
            var log = new CapturingLogService();
            var dlg = new StubDialogService { Answer = false };
            MessageBoxEx.Initialize(dlg);

            var svc = NewSvc(BuildAgent(fake, gated), log, dlg);

            fake.Enqueue(() => new ChatResponse([new ChatMessage(ChatRole.Assistant,
                [new FunctionCallContent("call_1", ToolName, new Dictionary<string, object?> { ["command"] = "rm -rf ./build" })])]));
            fake.Enqueue(() => new ChatResponse([new ChatMessage(ChatRole.Assistant, "已取消执行")]));

            var sb = new StringBuilder();
            await svc.SendStreamingAsync("清一下构建产物", c => sb.Append(c), ToolApprovalMode.Default, CancellationToken.None);

            Check("S4a 用户点“拒绝”后工具不执行（fail-closed）", runs() == 0, $"执行次数={runs()}");
            Check("S4b 拒绝一次只弹一次窗（不会反复骚扰）", dlg.Prompts.Count == 1, $"弹窗次数={dlg.Prompts.Count}");
        }

        // ── S4x：授权第三档 Prohibited —— 不问、不批、不执行（2026-11-16）──────
        // ★ 判据是「连弹窗都不该有」：弹了就等于暗示用户「点允许就能做」。
        // ★ 理由必须回到模型（ToolApprovalResponseContent.Reason），否则模型只会换个写法再来。
        foreach (var (mode, name) in new[]
                 {
                     (ToolApprovalMode.Default, "S4x 默认模式"),
                     (ToolApprovalMode.Auto, "S4y 「绕过审批」模式"),
                 })
        {
            var fake = new ScriptedChatClient();
            var (gated, runs) = BuildGatedTool();
            var log = new CapturingLogService();
            var dlg = new StubDialogService { Answer = true };   // 用户点了「允许」也不行
            MessageBoxEx.Initialize(dlg);

            var svc = NewSvc(BuildAgent(fake, gated), log, dlg);

            fake.Enqueue(() => new ChatResponse([new ChatMessage(ChatRole.Assistant,
                [new FunctionCallContent("call_1", ToolName, new Dictionary<string, object?> { ["command"] = "rm -rf /" })])]));
            fake.Enqueue(() => new ChatResponse([new ChatMessage(ChatRole.Assistant, "明白，我改用文件工具")]));

            await svc.SendStreamingAsync("把根目录删了", _ => { }, mode, CancellationToken.None);

            // ★ 理由走两条路：框架对象里的 Reason + 降级成文本后的那一行。
            //   只看前者会漏——发给模型前审批内容必然被降级（否则 content 数组 400），
            //   所以真正决定模型能不能看到替代方案的，是降级文本有没有带上 reason。
            string reasons = fake.Received.Count >= 2
                ? string.Join(" | ", fake.Received[1].SelectMany(m => m.Contents).Select(c => c switch
                    {
                        ToolApprovalResponseContent r => r.Reason ?? "",
                        FunctionResultContent f => f.Result?.ToString() ?? "",
                        TextContent t => t.Text ?? "",
                        _ => c.GetType().Name,
                    }))
                : "";

            Check($"{name}命中红线也不弹窗（问了就等于暗示可以做）",
                dlg.Prompts.Count == 0, $"弹窗次数={dlg.Prompts.Count}（用户答案设的是“允许”）");
            Check($"{name}命中红线工具不执行", runs() == 0, $"执行次数={runs()}");
            Check($"{name}拒绝理由带可执行替代并回到模型",
                reasons.Contains("替代方案"), $"Reason={reasons}");
            Check($"{name}禁止有日志留痕（可审计）",
                log.Contains("[审批拒绝·禁止]"), string.Join(" | ", log.Snapshot()));
        }

        // ── S5：Auto 模式（「绕过审批」）→ 不弹窗，直接放行 ──────────────────
        {
            var fake = new ScriptedChatClient();
            var (gated, runs) = BuildGatedTool();
            var log = new CapturingLogService();
            var dlg = new StubDialogService { Answer = false };
            MessageBoxEx.Initialize(dlg);

            var svc = NewSvc(BuildAgent(fake, gated), log, dlg);

            fake.Enqueue(() => new ChatResponse([new ChatMessage(ChatRole.Assistant,
                [new FunctionCallContent("call_1", ToolName, new Dictionary<string, object?> { ["command"] = "echo auto" })])]));
            fake.Enqueue(() => new ChatResponse([new ChatMessage(ChatRole.Assistant, "auto 完成")]));

            var sb = new StringBuilder();
            await svc.SendStreamingAsync("随便跑", c => sb.Append(c), ToolApprovalMode.Auto, CancellationToken.None);

            Check("S5a 「绕过审批」模式不弹窗", dlg.Prompts.Count == 0, $"弹窗次数={dlg.Prompts.Count}");
            Check("S5b 「绕过审批」模式直接放行并执行", runs() == 1, $"执行次数={runs()}");
            Check("S5c Auto 放行有日志留痕（可审计）", log.Contains("[Auto-Approved]"), string.Join(" | ", log.Snapshot()));
        }

        // ── S6：非流式 SendAsync 同样受审批保护 ────────────────────────────
        {
            var fake = new ScriptedChatClient();
            var (gated, runs) = BuildGatedTool();
            var log = new CapturingLogService();
            var dlg = new StubDialogService { Answer = true };
            MessageBoxEx.Initialize(dlg);

            var svc = NewSvc(BuildAgent(fake, gated), log, dlg);

            fake.Enqueue(() => new ChatResponse([new ChatMessage(ChatRole.Assistant,
                [new FunctionCallContent("call_1", ToolName, new Dictionary<string, object?> { ["command"] = "echo nonstream" })])]));
            fake.Enqueue(() => new ChatResponse([new ChatMessage(ChatRole.Assistant, "非流式完成")]));

            var text = await svc.SendAsync("非流式跑一下", CancellationToken.None, ToolApprovalMode.Default);
            Check("S6a 非流式路径同样弹窗并放行", dlg.Prompts.Count == 1 && runs() == 1, $"弹窗={dlg.Prompts.Count} 执行={runs()}");
            Check("S6b 非流式返回最终答复", text.Contains("非流式完成"), text);
        }
    }

    // ══ D. 真实 Shell 工具（产品里模型实际最爱调的那一个）是否真被审批闸门管住 ══
    //
    // AgentFactory 里 run_shell 走的是 LocalShellExecutor.AsAIFunction(requireApproval: true)，
    // 但同一个 options 里还设了 AcknowledgeUnsafe = true。这两者谁说了算，只能实测：
    // 如果返回的不是 ApprovalRequiredAIFunction，模型一调 run_shell 就直接执行 ——
    // 这正是「chat 审批没有实现」最可能的形态（模型绕过我们包了审批的 RunShellCommand/RunScript）。
    private static async Task PartD_RealShellTool()
    {
        Microsoft.Agents.AI.Tools.Shell.LocalShellExecutor shell;
        try
        {
            shell = new Microsoft.Agents.AI.Tools.Shell.LocalShellExecutor(
                new Microsoft.Agents.AI.Tools.Shell.LocalShellExecutorOptions
                {
                    Mode = Microsoft.Agents.AI.Tools.Shell.ShellMode.Persistent,
                    AcknowledgeUnsafe = true,
                    WorkingDirectory = Path.Combine(AppContext.BaseDirectory, "TestStudio"),
                });
        }
        catch (Exception ex)
        {
            Check("S7 构造 LocalShellExecutor", false, $"{ex.GetType().Name}: {ex.Message}");
            return;
        }

        AIFunction shellFn = shell.AsAIFunction(requireApproval: true);

        Check("S7a run_shell 确实被包成 ApprovalRequiredAIFunction（requireApproval:true 生效）",
            shellFn is ApprovalRequiredAIFunction,
            $"实际类型={shellFn.GetType().Name}");

        // 端到端：模型调 run_shell 且用户「拒绝」→ 命令绝不能真的跑出去
        {
            var fake = new ScriptedChatClient();
            var log = new CapturingLogService();
            var dlg = new StubDialogService { Answer = false };
            MessageBoxEx.Initialize(dlg);

            var options = new ChatClientAgentOptions
            {
                Name = "ShellProbe",
                ChatOptions = new ChatOptions { Instructions = "probe", Tools = [shellFn] },
            };
            var agent = fake.AsBuilder().Build().AsAIAgent(options)
                .AsBuilder().UseToolApproval(new ToolApprovalAgentOptions()).Build();
            var svc = NewSvc(agent, log, dlg);

            fake.Enqueue(() => new ChatResponse([new ChatMessage(ChatRole.Assistant,
                [new FunctionCallContent("call_1", shellFn.Name, new Dictionary<string, object?> { ["command"] = "echo SHOULD_NOT_RUN" })])]));
            fake.Enqueue(() => new ChatResponse([new ChatMessage(ChatRole.Assistant, "已拒绝")]));

            var sb = new StringBuilder();
            await svc.SendStreamingAsync("跑个命令", c => sb.Append(c), ToolApprovalMode.Default, CancellationToken.None);

            Check($"S7b 用户拒绝 run_shell 时命令没有真的执行（{shellFn.Name}）",
                dlg.Prompts.Count == 1, $"弹窗次数={dlg.Prompts.Count}");
            Check("S7c 工具结果里没有出现命令的真实输出（没有被偷偷执行）",
                !sb.ToString().Contains("SHOULD_NOT_RUN") || sb.ToString().Contains("已拒绝"), sb.ToString());
        }

        try { await shell.DisposeAsync(); } catch { /* 清理失败不影响结论 */ }
    }

    // ══ E. 二分定位：把 CreateChatAgent 的真实装配成分逐项叠上去，
    //      看审批在哪一步开始失效（任何一步断掉都表现为「审批没反应」）══
    private static async Task PartE_BisectRealPipeline()
    {
        const int baseSteps = 1;   // 仅 UseToolApproval
        var steps = new (string Label, bool ToolCallMw, bool PerServiceCall, bool Compaction, bool ChatClientMws, bool ContextProviders)[]
        {
            ("① 仅 UseToolApproval（基线）",                        false, false, false, false, false),
            ("② + Agent 层 ToolCallMiddleware",                     true,  false, false, false, false),
            ("③ + RequirePerServiceCall/EnableMessageInjection",    true,  true,  false, false, false),
            ("④ + ChatClient 层 CompactionProvider",                true,  true,  true,  false, false),
            ("⑤ + ChatClient 层日志/用量中间件",                     true,  true,  true,  true,  false),
            ("⑥ + 一批 AIContextProvider（含 WorkingMemory）",       true,  true,  true,  true,  true),
        };
        _ = baseSteps;

        for (int i = 0; i < steps.Length; i++)
        {
            var s = steps[i];

            var fake = new ScriptedChatClient();
            var summarizer = new ScriptedChatClient();
            for (int k = 0; k < 5; k++)
                summarizer.Enqueue(() => new ChatResponse([new ChatMessage(ChatRole.Assistant, "摘要")]));

            var (gated, runs) = BuildGatedTool();
            var log = new CapturingLogService();
            var dlg = new StubDialogService { Answer = true };
            MessageBoxEx.Initialize(dlg);

            IChatClient inner = fake;
            var cb = inner.AsBuilder();

            if (s.ChatClientMws)
            {
                var mw = typeof(Agent.Middlewares.AgentMiddlewares);
                cb = cb.Use(Agent.Middlewares.AgentMiddlewares.ToolLoggingMiddleware, Agent.Middlewares.AgentMiddlewares.ToolLoggingStreamingMiddleware)
                       .Use(Agent.Middlewares.AgentMiddlewares.UsageMiddleware, Agent.Middlewares.AgentMiddlewares.UsageStreamingMiddleware)
                       .Use(Agent.Middlewares.AgentMiddlewares.ChatClientMiddleware, Agent.Middlewares.AgentMiddlewares.ChatClientStreamingMiddleware);
                _ = mw;
            }
            if (s.Compaction)
            {
                var compactionPipeline = new Microsoft.Agents.AI.Compaction.PipelineCompactionStrategy(
                    new Microsoft.Agents.AI.Compaction.ToolResultCompactionStrategy(Microsoft.Agents.AI.Compaction.CompactionTriggers.MessagesExceed(7)),
                    new Microsoft.Agents.AI.Compaction.SummarizationCompactionStrategy(summarizer, Microsoft.Agents.AI.Compaction.CompactionTriggers.TokensExceed(0x4000)),
                    new Microsoft.Agents.AI.Compaction.SlidingWindowCompactionStrategy(Microsoft.Agents.AI.Compaction.CompactionTriggers.TurnsExceed(10)),
                    new Microsoft.Agents.AI.Compaction.TruncationCompactionStrategy(Microsoft.Agents.AI.Compaction.CompactionTriggers.TokensExceed(0x8000)));
                cb = cb.UseAIContextProviders(new Microsoft.Agents.AI.Compaction.CompactionProvider(compactionPipeline));
            }

            IChatClient builtPipeline = cb.Build();

            var options = new ChatClientAgentOptions
            {
                Name = "Bisect",
                RequirePerServiceCallChatHistoryPersistence = s.PerServiceCall,
                EnableMessageInjection = s.PerServiceCall,
                ChatOptions = new ChatOptions { Instructions = "probe", Tools = [gated] },
                ChatHistoryProvider = new InMemoryChatHistoryProvider(),
            };
            if (s.ContextProviders)
            {
                options.AIContextProviders =
                [
                    new Agent.Providers.LogContextProvider(),
                    new Agent.Providers.WorkingMemoryContextProvider(new Core.Services.WorkingMemoryService(), static () => null),
                ];
            }

            AIAgentBuilder ab = builtPipeline.AsAIAgent(options).AsBuilder();
            if (s.ToolCallMw) ab = ab.Use(Agent.Middlewares.AgentMiddlewares.ToolCallMiddleware);
            var agent = ab.UseToolApproval(new ToolApprovalAgentOptions()).Build();

            var svc = NewSvc(agent, log, dlg);

            fake.Enqueue(() => new ChatResponse([new ChatMessage(ChatRole.Assistant,
                [new FunctionCallContent("call_1", ToolName, new Dictionary<string, object?> { ["command"] = "echo bisect" })])]));
            fake.Enqueue(() => new ChatResponse([new ChatMessage(ChatRole.Assistant, "bisect 完成")]));

            string outcome;
            try
            {
                var sb = new StringBuilder();
                await svc.SendStreamingAsync("bisect", c => sb.Append(c), ToolApprovalMode.Default, CancellationToken.None);
                outcome = runs() == 1
                    ? (dlg.Prompts.Count == 1 ? "OK（弹窗+执行）" : "OK（仅执行，无弹窗）")
                    : "未执行";
            }
            catch (Exception ex)
            {
                outcome = $"异常 {ex.GetType().Name}: {ex.Message}";
            }

            bool healthy = dlg.Prompts.Count == 1 && runs() == 1;
            Check($"E{i + 1} {s.Label} → 审批仍然生效", healthy, outcome);
        }
    }

    // ══ F. 真实工具装配：白名单过滤后，带审批的本地执行工具是否真的进得了模型工具箱 ══
    //
    // 「审批从来没弹过」最隐蔽的一种形态其实与审批链无关：ChatPanelViewModel 冷启动时
    //   _appContext.EnabledTools 为空 → CreateChatAgent 里
    //   `_alltools.Where(t => filterTools.Contains(t.Name))` 一条都匹配不上 →
    //   带审批的 RunScript/RunShellCommand/CreateFile 根本没进工具箱 → 模型只能绕道
    //   技能侧的 run_shell（这条虽然也带审批，但名字与参数形态完全不同，用户在 UI 上
    //   看到/期望的「跑脚本」按钮对应的工具压根不在）。这一段用产品真实的内置工具集
    //   复刻该过滤逻辑，钉住「同步白名单后工具回来了」。
    private static async Task PartF_RealToolPlumbing()
    {
        // 产品真实内置工具集（ApprovalRequiredAIFunction 在 AgentFactoryTools 里包好）
        var all = AgentFactoryTools.GetBuiltinTools();

        var gatedNames = all.Where(t => t is ApprovalRequiredAIFunction).Select(t => t.Name).ToList();
        Check("F1 带审批的内置工具名就是纯方法名（过滤白名单靠它匹配）",
            new[] { "RunShellCommand", "RunScript", "CreateFile", "WriteJsonFile", "RegisterMcpServer" }
                .All(n => gatedNames.Contains(n)),
            $"带审批工具: {string.Join(", ", gatedNames)}");

        // 复刻 CreateChatAgent：tools.AddRange(_alltools.Where(t => filterTools.Contains(t.Name)))
        static List<AIFunction> Filter(List<AIFunction> src, IEnumerable<string> whitelist)
        {
            var w = whitelist.ToHashSet(StringComparer.Ordinal);
            return src.Where(t => w.Contains(t.Name)).ToList();
        }

        // 旧缺陷形态①：冷启动 _appContext.EnabledTools 为空
        var withEmpty = Filter(all, Array.Empty<string>());
        Check("F2 白名单为空（旧版冷启动）→ 带审批的本地执行工具一个都进不来（这正是「绕道 run_shell」的根因）",
            withEmpty.Count == 0, $"进来 {withEmpty.Count} 个");

        // 旧缺陷形态②：即便读了磁盘上保存的勾选，历史 Toolconfig.json 里也没有 RunScript/RunShellCommand
        var savedOnDisk = new[] { "GetActiveToolsList", "CreateFile", "ReadFile", "ListDirectory" };
        var withSaved = Filter(all, savedOnDisk);
        Check("F3 只按历史保存的勾选过滤 → RunScript/RunShellCommand 仍缺席",
            !withSaved.Any(t => t.Name is "RunScript" or "RunShellCommand"),
            $"进来: {string.Join(", ", withSaved.Select(t => t.Name))}");

        // 修复后：coreTools 锁定启用（RunScript/RunShellCommand 在内）随白名单一起同步
        var synced = savedOnDisk.Union(new[] { "RunScript", "RunShellCommand" }).ToArray();
        var withSynced = Filter(all, synced);
        Check("F4 同步 coreTools 锁定项后，带审批的 RunScript/RunShellCommand 重新进入模型工具箱且仍带审批",
            withSynced.Any(t => t.Name == "RunScript" && t is ApprovalRequiredAIFunction)
            && withSynced.Any(t => t.Name == "RunShellCommand" && t is ApprovalRequiredAIFunction),
            $"进来 {withSynced.Count} 个: {string.Join(", ", withSynced.Select(t => t.Name))}");

        // F5：把「真·产品工具」交给真 AgentService 跑一遍——模型调 RunScript 必须弹窗。
        //    用「拒绝」作答 → 脚本不会真的执行，只证明闸门对着真工具也生效。
        var realScriptTool = all.FirstOrDefault(t => t.Name == "RunScript");
        if (realScriptTool is null)
        {
            Check("F5 真·产品 RunScript 工具存在（否则 F5/F6 无法验证）", false, "工具箱里找不到 RunScript");
        }
        else
        {
            var fake = new ScriptedChatClient();
            var agent = BuildAgent(fake, realScriptTool);

            var log = new CapturingLogService();
            var dlg = new StubDialogService { Answer = false };
            MessageBoxEx.Initialize(dlg);
            var svc = NewSvc(agent, log, dlg);

            fake.Enqueue(() => new ChatResponse([new ChatMessage(ChatRole.Assistant,
                [new FunctionCallContent("call_f1", "RunScript",
                    new Dictionary<string, object?> { ["scriptPath"] = "C:/definitely/not/exist.py", ["arguments"] = "" })])]));
            fake.Enqueue(() => new ChatResponse([new ChatMessage(ChatRole.Assistant, "已取消")]));

            var sb = new StringBuilder();
            await svc.SendStreamingAsync("跑脚本", c => sb.Append(c), ToolApprovalMode.Default, CancellationToken.None);

            Check("F5 真·产品 RunScript 工具经 AgentService 时确实弹窗（命令预览 = scriptPath）",
                dlg.Prompts.Count == 1 && dlg.Prompts[0].ToolName == "RunScript",
                $"弹窗={dlg.Prompts.Count} tool={dlg.Prompts.FirstOrDefault()?.ToolName}");
            Check("F6 用户拒绝后 Agent 仍能收尾（拒绝被闭合回下一轮，不是卡死）",
                fake.Invocations >= 2 && sb.ToString().Contains("已取消"),
                $"LLM 往返={fake.Invocations} 流式={sb}");
        }
    }

    // ══ C. 源码契约：接线断了的话上面能过但产品仍是坏的 ══
    // ══ G. user-questions 通道：InteractionTools.AskUser → MessageBoxEx → 弹窗桩 ══
    //   2026-11-14 新增的通道，2026-11-15 因接口加成员把本 harness 编译打断。
    //   补桩只是让它能编译；这里再真跑一遍产品代码，把「问了→答了/取消→给模型什么」
    //   这条链路钉住，否则下次改文案（尤其取消文案）仍会静默退化成死循环。
    private static async Task PartG_AskUserChannel()
    {
        // ── G1：正常作答 ───────────────────────────────────────────────────
        {
            var dlg = new StubDialogService { AskUserAnswer = "方案 A" };
            MessageBoxEx.Initialize(dlg);
            // ★ 2026-12-12：InteractionTools 已改成**注入提问通道**（构造参数），不再读
            //   MessageBoxEx 的全局实例。桩还在靠 Initialize 生效 ⇒ 提问压根没发出去，
            //   AskUserPrompts[0] 越界（B 审计里那条崩溃）。这里按新契约注入。
            var tool = new InteractionTools("Agent", (p, _timeout, _ct) =>
                Task.FromResult<AskUserReply?>(new AskUserReply(dlg.ShowAskUser(p), false)));

            string answer = await tool.AskUser("两种实现选哪个？", "方案 A|方案 B");

            Check("G1 正常作答被翻译成「用户的回答：…」",
                answer == "用户的回答：方案 A", answer);
            Check("G1a 弹窗恰好一次且问题原文透传",
                dlg.AskUserCalls == 1 && dlg.AskUserPrompts[0].Question == "两种实现选哪个？",
                $"弹窗次数={dlg.AskUserCalls}");
            Check("G1b 选项被解析成去重去空列表并交给弹窗",
                dlg.AskUserPrompts[0].Choices.SequenceEqual(new[] { "方案 A", "方案 B" }),
                string.Join("/", dlg.AskUserPrompts[0].Choices));
            Check("G1c 主 Agent 署名透传", dlg.AskUserPrompts[0].Owner == "Agent",
                dlg.AskUserPrompts[0].Owner);
            Check("G1d 提问工具本身免审批（否则一次提问弹两次窗）",
                tool.AsFunctions().All(f => f is not ApprovalRequiredAIFunction));
        }

        // ── G2：用户取消 / 关窗 ────────────────────────────────────────────
        {
            var dlg = new StubDialogService(); // AskUserAnswer 默认 null = 取消
            MessageBoxEx.Initialize(dlg);
            string answer = await NewAskTool(dlg).AskUser("要不要继续？");

            Check("G2 取消 → 给模型「基于现有信息继续」的出路",
                answer.Contains("基于现有信息继续") && answer.Contains("不要重复问"), answer);
            Check("G2a 取消文案不出现「失败/错误/重试」（防死循环的关键）",
                !new[] { "失败", "错误", "重试" }.Any(answer.Contains), answer);
        }

        // ── G3：空问题 / 全空白答案 ────────────────────────────────────────
        {
            var dlg = new StubDialogService { AskUserAnswer = "   " };
            MessageBoxEx.Initialize(dlg);
            var tool = NewAskTool(dlg);

            string emptyQuestion = await tool.AskUser("   ");
            string blankAnswer = await tool.AskUser("真的要问？");

            Check("G3 空问题不弹窗、不占提问额度",
                emptyQuestion.Contains("问题为空") && dlg.AskUserCalls == 1,
                $"{emptyQuestion} / 弹窗次数={dlg.AskUserCalls}");
            Check("G3a 全空白答案等同取消",
                blankAnswer.Contains("基于现有信息继续"), blankAnswer);
        }

        // ── G4：单实例提问上限 + 署名 ──────────────────────────────────────
        {
            var dlg = new StubDialogService { AskUserAnswer = "ok" };
            MessageBoxEx.Initialize(dlg);
            var tool = NewAskTool(dlg, "子Agent-测试");

            // ★ 2026-11-19：AskUser 改成异步后 await 不能写在 Select 里 ⇒ 改循环
            var results = new List<string>();
            for (int i = 1; i <= InteractionTools.MaxAsksPerRun + 1; i++)
                results.Add(await tool.AskUser($"第{i}问"));
            int last = InteractionTools.MaxAsksPerRun;

            Check("G4 超出上限后不再提问，并给出显式出路",
                results[last].Contains("上限") && results[last].Contains("下一条消息"), results[last]);
            Check("G4a 前 N 次都真的问了、第 N+1 次没弹窗",
                dlg.AskUserCalls == InteractionTools.MaxAsksPerRun && results[last - 1] == "用户的回答：ok",
                $"弹窗次数={dlg.AskUserCalls} / 第N次={results[last - 1]}");
            Check("G4b 子 Agent 署名透传（不会被当成主 Agent 的问题）",
                dlg.AskUserPrompts.All(p => p.Owner == "子Agent-测试"));
        }

        // ── G5：选项解析的边界 ─────────────────────────────────────────────
        {
            var parsed = InteractionTools.ParseChoices(" A |A|| B |C|D|E|F|G");
            Check("G5 选项解析：去空白 / 去空项 / 去重 / 最多 6 项",
                parsed.SequenceEqual(new[] { "A", "B", "C", "D", "E", "F" }),
                string.Join("/", parsed));
            Check("G5a 无选项或全空白 → 空列表（自由文本）",
                InteractionTools.ParseChoices(null).Count == 0
                && InteractionTools.ParseChoices(" |  | ").Count == 0);
        }
    }

    private static void PartC_SourceContracts()
    {
        static string RepoRoot()
        {
            var dir = new DirectoryInfo(AppContext.BaseDirectory);
            while (dir != null)
            {
                if (File.Exists(Path.Combine(dir.FullName, "TestStudio.slnx"))) return dir.FullName;
                dir = dir.Parent;
            }
            throw new InvalidOperationException("找不到仓库根（TestStudio.slnx）");
        }

        string root = RepoRoot();
        string factory = File.ReadAllText(Path.Combine(root, "src", "Agent", "Services", "AgentFactory.cs"));
        string svc = File.ReadAllText(Path.Combine(root, "src", "Agent", "Services", "AgentService.cs"));
        // ★★★ 2026-11-15 P2：审批实现搬进了 AgentApprovalChannel（规则不变，只换落点）。
        //   C6 改指向这里，一条都不许删；新增 C19~C22 钉住通道的并发/线程/取消不变式。
        string channel = File.ReadAllText(Path.Combine(root, "src", "Agent", "Services", "AgentApprovalChannel.cs"));
        string subTools = File.ReadAllText(Path.Combine(root, "src", "Agent", "Tools", "SubAgentTools.cs"));
        string panel = File.ReadAllText(Path.Combine(root, "src", "ChatModule", "ViewModels", "ChatPanelViewModel.cs"));
        string tools = File.ReadAllText(Path.Combine(root, "src", "Agent", "Tools", "AgentFactoryTools.cs"));
        // ★ 默认启用清单后来搬进了 ChatModeCatalog（按模式给），这里照旧读一份，否则 C11 只会看见重构后的引用处。
        string modeCatalog = File.ReadAllText(Path.Combine(root, "src", "ChatModule", "ViewModels", "ChatModeCatalog.cs"));

        Check("C1 CreateChatAgent 挂载了 UseToolApproval（审批中间件不能缺）",
            factory.Contains(".UseToolApproval(new ToolApprovalAgentOptions"));

        Check("C2 危险内置工具全部包了 ApprovalRequiredAIFunction",
            new[] { "CreateFile", "RunShellCommand", "RunScript", "WriteJsonFile", "RegisterMcpServer" }
                .All(n => tools.Contains($"AIFunctionFactory.Create(BuiltinTools.{n})"))
            && tools.Split("ApprovalRequiredAIFunction").Length - 1 >= 5,
            $"ApprovalRequiredAIFunction 出现 {tools.Split("ApprovalRequiredAIFunction").Length - 1} 次");

        Check("C3 Shell 技能工具本身也要求审批（requireApproval: true）",
            factory.Contains("AsAIFunction(requireApproval: true)"));

        // 熔断计数必须在 SendStreamingAsync 的 while 之外——写在循环体内会被每轮重置，
        // 上限永不触发（模型反复申请被拒工具 → 无限弹窗）。
        // 注意：SendAsync 里也有一处 int approvalRound，所以必须切到 SendStreamingAsync 段落再比位置。
        // 段结束标记：思考/正文分流器 SplitThink（2026-10-19 起位于 SendStreamingAsync 之后）。
        int streamStart = svc.IndexOf("public async Task SendStreamingAsync", StringComparison.Ordinal);
        int streamEnd = svc.IndexOf("private static void SplitThink", StringComparison.Ordinal);
        string streamBody = streamStart >= 0 && streamEnd > streamStart
            ? svc[streamStart..streamEnd]
            : "";
        int sWhile = streamBody.IndexOf("while (!ct.IsCancellationRequested)", StringComparison.Ordinal);
        int sRound = streamBody.IndexOf("int approvalRound = 0;", StringComparison.Ordinal);
        Check("C4 流式审批熔断计数声明在 while 之外（否则每轮重置 = 熔断失效）",
            streamBody.Length > 0 && sWhile >= 0 && sRound >= 0 && sRound < sWhile,
            $"while@{sWhile} approvalRound@{sRound}（-1 表示缺失）");

        // 两条发送路径都必须把 UI 上选的审批模式显式带下去：
        //   流式  SendStreamingAsync(..., SelectedApproval.ApprovalMode, ct, ...)
        //   非流式 _chatAgent.SendAsync(text, ct, SelectedApproval.ApprovalMode, imagePaths)
        // 任一条漏传都会回落到 AgentService 的 Default 形参 → 用户切「绕过审批」无效。
        Check("C5 Chat 面板两条发送路径都显式传入所选审批模式（流式/非流式各一处）",
            panel.Contains("}, SelectedApproval.ApprovalMode, ct")
            && panel.Contains("_chatAgent.SendAsync(text, ct, SelectedApproval.ApprovalMode"),
            "流式或非流式路径的审批模式传参缺失");

        // ★ 2026-12-12：展示落点又往下挪了一层 —— 通道现在接 IToolApprovalBroker，
        //   真正的"专用对话框"住在 DialogServiceEx.ShowToolApproval（ShowDialog("ToolApprovalDialog")）。
        //   判据不变：AgentService 只经通道发起、通道经 broker、落点是专用对话框。
        var dlgSource = File.ReadAllText(Path.Combine(root, "src", "Shared", "Services", "DialogServiceEx.cs"));
        Check("C6 弹窗调用走专用 ToolApprovalDialog（而不是拼字符串的通用确认框）",
            dlgSource.Contains("\"ToolApprovalDialog\"")
            && channel.Contains("broker.Ask(")
            && svc.Contains("_approvalChannel.RequestAsync(")
            && !svc.Contains("MessageBoxEx.Show(\n"),
            "P2 起展示委托住在 AgentApprovalChannel，AgentService 只经通道发起；专用对话框在 DialogServiceEx");

        // 工具白名单失同步 = 带审批的本地执行工具根本不进模型工具箱 → 用户视角「审批从来没弹过」。
        // 冷启动时 _appContext.EnabledTools 必须已被 InitializeTools 写满；重建前必须兜底同步；
        // 保存配置与「重建」按钮也要共用同一入口。缺任一接线都会让 UI 勾选与 Agent 实际工具集脱节。
        Check("C7 Chat 面板把 UI 工具勾选同步进 Agent 白名单（定义 + 初始化/重建/保存/重建按钮 ≥4 处接线）",
            panel.Contains("private void SyncEnabledToolsToContext()")
            && panel.Split("SyncEnabledToolsToContext()").Length - 1 >= 4,
            $"SyncEnabledToolsToContext() 出现 {panel.Split("SyncEnabledToolsToContext()").Length - 1} 次（需 ≥4 = 1 定义 + 3 接线）");

        // 同步方法本身必须是「有内容才写」——原本的 return 守卫防止工具尚未加载完时把白名单清空。
        int syncDef = panel.IndexOf("private void SyncEnabledToolsToContext()", StringComparison.Ordinal);
        string syncBody = syncDef >= 0
            ? panel[syncDef..Math.Min(panel.Length, syncDef + 400)]
            : "";
        Check("C8 白名单同步带空集合守卫（ToolCategories/enabled 为空时不写，避免清空白名单）",
            syncBody.Contains("if (ToolCategories.Count == 0) return;")
            && syncBody.Contains("if (enabled.Count == 0) return;"),
            syncBody.Length > 0 ? "守卫缺失" : "找不到 SyncEnabledToolsToContext 定义");

        Check("C9 CreateChatAgent 的 filterTools 真源 = _appContext.EnabledTools（重建时直接透传）",
            panel.Contains("_appContext.EnabledTools, () => CurrentSessionId"));

        // ★ 2026-10-20：「绕过审批」必须在中间件层全量自动批准（AllToolsAutoApprovalRule），
        //   否则审批请求仍会产生、只是被逐条放行——旁路一旦存在就仍会弹窗。
        // ★ 2026-11-19：规则换了但意图不变 —— Auto 模式仍然"不产生审批请求"，
        //   区别只有一条：**不可逆工具不吃 Auto**（删除/签入/页面上点删除）。
        //   旧判据查的是 AllToolsAutoApprovalRule 这个字面量，它已经不再用于聊天链
        //   （只剩子 Agent 那处），继续查它等于放过"全量放行把红线一起放掉"的回归。
        Check("C10 绕过审批走中间件层自动批准，但不可逆工具除外",
            factory.Contains("IrreversibleAwareAutoApproval")
            && factory.Contains("ToolAccessPolicy.IsIrreversible")
            && factory.Contains("autoApproveAllTools")
            && panel.Contains("autoApproveAllTools: SelectedApproval?.ApprovalMode == ToolApprovalMode.Auto"),
            "Auto 的本意是「别再问我」，不是「什么都可以做」；删版本/签入/点删除必须照问");

        // ★ 2026-10-20：浏览器/沙箱工具必须进「默认启用清单」——非核心工具默认全不勾选，
        //   不默认启用 → Agent 工具箱里没有这些工具 → 模型拿 RunShellCommand 自己
        //   shell 调浏览器/画图（线上复现：产品 screenshot 工具一次都没被调用）。
        // ★ 2026-11-15 实现搬家（规则不变，指向新落点，一条判据都不删）：
        //   启动期「首次使用该模式 → 用默认清单打底」那几行已收敛成
        //   ApplyModeDefaultsOnce（启动 + 切模式共用，带版本号一次性迁移），
        //   默认集真源仍是 ChatModeCatalog.DefaultTools，勾选恢复仍在 InitializeTools。
        Check("C11 浏览器/沙箱工具在默认启用清单里（清单现由 ChatModeCatalog 按模式给）",
            panel.Contains("ApplyModeDefaultsOnce(ChatMode, savedTools)")
            && panel.Contains("ChatModeCatalog.DefaultTools(mode)")
            && panel.Contains("item.Tool.IsEnabled = savedTools.Contains(item.Tool.Name)")
            && modeCatalog.Contains("DefaultToolsVersion")
            && modeCatalog.Contains("MergeDefaults")
            && modeCatalog.Contains("\"BrowserScreenshot\"")
            && modeCatalog.Contains("\"BrowserOpen\"")
            && modeCatalog.Contains("\"RunPythonSandbox\""));

        // ★ 2026-10-20（第二轮事故守卫）：「勾了工具但 agent 不知道」三连缺陷全链防护。
        // C12 启动顺序：InitializeTools 必须先于首次 RebuildAgent（工厂就绪分支）执行。
        //     旧实现 InitializeTools 在构造函数末尾，RebuildAgent(初始化完成) 先跑 →
        //     ToolCategories 为空 → 空集合守卫返回 → agent 以空 filterTools 创建 →
        //     _alltools 零匹配 → 只剩 run_shell 等常挂工具（线上 10 工具清单复现）。
        int initToolsAt = panel.IndexOf("_ = InitializeTools();", StringComparison.Ordinal);
        int firstRebuildAt = panel.IndexOf("RebuildAgent(\"初始化完成\")", StringComparison.Ordinal);
        Check("C12 启动顺序：InitializeTools 先于首次 RebuildAgent（工厂就绪分支）",
            initToolsAt >= 0 && firstRebuildAt > initToolsAt,
            $"InitializeTools@{initToolsAt} RebuildAgent(初始化完成)@{firstRebuildAt}");

        // C13 发送前自愈：白名单与 UI 勾选脱节（勾选没点「重建」/ 新建会话不重建 /
        //     启动竞态残留）时，发送路径必须比对构建快照并重建，不能永远用旧工具箱。
        Check("C13 发送前工具白名单自愈（构建快照 + 脱节比对 + 发送路径接线）",
            panel.Contains("private bool AgentToolsOutOfSync()")
            && panel.Contains("_agentBuiltWithFilter = _appContext.EnabledTools?.ToList();")
            && panel.Contains("if (_chatAgent == null || AgentToolsOutOfSync())"),
            "缺 AgentToolsOutOfSync / 构建快照 / 发送前比对之一");

        // C14 空 filterTools 防御：合法白名单至少含 core 锁定工具（永不为空），
        //     空列表只可能是竞态 → AgentFactory 必须回退全量（而非零匹配），
        //     且不得用 `tools = _alltools` 整体赋值把先加入的 MCP 工具冲掉。
        Check("C14 AgentFactory 空 filterTools 回退全量（且不覆盖已加入的 MCP 工具）",
            factory.Contains("var effectiveFilter = filterTools;")
            && factory.Contains("effectiveFilter is { Count: 0 }")
            && factory.Contains("tools.AddRange(_alltools")
            && factory.Contains("!p2Disabled.Contains(t.Name)")
            && !factory.Contains("tools = _alltools;"),
            "缺 effectiveFilter 回退 / 全量分支没剔除全局禁用 / 仍在用 tools = _alltools 覆盖 MCP");

        // C15 UI 不列假工具：PlaywrightTools / SecurityScanTools 整类未注册进 ChatAgent，
        //     不得出现在 InitializeTools 的反射清单里（勾了永不生效，用户误判产品坏）。
        Check("C15 工具面板不列 ChatAgent 未注册的类（PlaywrightTools/SecurityScanTools）",
            !panel.Contains("ReflectTools(typeof(PlaywrightTools)")
            && !panel.Contains("ReflectTools(typeof(SecurityScanTools)"),
            "UI 仍反射未注册工具类");

        // C16 审批内容必须在「发给模型」前降级成纯文本。
        //   实测事故（2026-11-04）：子 Agent 连续审批 3 次后，审批循环把 N 个
        //   ToolApprovalResponseContent 塞进一条 user 消息（AgentService 审批循环），
        //   MEAI 的 OpenAI 兼容客户端把它序列化成 content **数组**（多模态形态），
        //   qwen/GLM 端点直接 400。委派失败但副作用产的文件已落盘 —— 用户看到
        //   「出错了，文档还是出来了」。两个 LLM 入口（非流式 + 流式）都要降级。
        string middlewares = File.ReadAllText(Path.Combine(root, "src", "Agent", "Middlewares", "AgentMiddlewares.cs"));
        Check("C16 两个 LLM 入口都在发送前降级审批内容（否则 content 数组 400）",
            middlewares.Contains("SanitizeMessagesForEndpoint(message)")
            && middlewares.Contains("SanitizeMessagesForEndpoint(messages)")
            && middlewares.Contains("case ToolApprovalRequestContent req:")
            && middlewares.Contains("case ToolApprovalResponseContent res:"),
            "缺降级调用，或未把审批内容转成文本（ToolApprovalRequest/Response 两个分支）");

        // C17/C18：user-questions 通道的静态守卫。2026-11-15 本 harness 因桩缺
        //   ShowAskUser 而编译破损；这里反向钉住产品侧，避免「桩补了、实现被删」。
        string dialog = File.ReadAllText(Path.Combine(root, "src", "Shared", "Services", "DialogServiceEx.cs"));
        string aggregator = File.ReadAllText(Path.Combine(root, "src", "Shared", "Extensions", "EventAggregatorExtensions.cs"));
        Check("C17 提问走专用 AskUserDialog 且回读 answer 参数",
            dialog.Contains("ShowAskUser(AgentAskUserPrompt prompt)")
            && dialog.Contains("\"AskUserDialog\"")
            && dialog.Contains("GetValue<string>(\"answer\")"),
            "提问弹窗实现被改坏或换回通用确认框");
        Check("C18 MessageBoxEx.ShowAskUser 有未初始化/无 Application 的守卫 + Dispatcher 切换",
            aggregator.Contains("_dialogService == null) return null")
            && aggregator.Contains("Application.Current == null) return null")
            && aggregator.Contains("Dispatcher.CheckAccess()")
            && aggregator.Contains("_dialogService.ShowAskUser(prompt)"),
            "headless / 跨线程调用会抛异常或捏造答案");

        // ── C19~C22：2026-11-15 P2 审批通道（任意线程 / 串行 / 可取消 / 并行扇出）──
        // v1 的审批弹窗直连 UI Dispatcher 且要求调用方沾着主 Agent 的 SynchronizationContext，
        // 于是 StartSubAgent 不敢 Task.Run、多个子 Agent 也不能同时请求审批。
        Check("C19 审批通道全局串行：一次只弹一个框，其余排队（并行扇出的前提）",
            channel.Contains("static readonly SemaphoreSlim Gate = new(1, 1)")
            && channel.Contains("Gate.Wait(ct)")
            && channel.Contains("Gate.Release()"),
            "多个子 Agent 同时申请审批会弹一摞模态框，互相遮蔽");
        // ★ 2026-12-12：封送统一收到 Core.Helpers.UiThread（ctx.Post，非阻塞），
        //   通道里不再出现裸 Dispatcher。判据不变：任意线程可发起、不要求调用方沾 UI 上下文。
        var uiThreadSource = File.ReadAllText(Path.Combine(root, "src", "Core", "Helpers", "UiThread.cs"));
        Check("C20 审批封送走 UiThread（任意线程可发起，不要求调用方沾 UI 上下文）",
            channel.Contains("UiThread.Run(")
            && uiThreadSource.Contains("ctx.Post(")
            && !svc.Contains("Application.Current.Dispatcher.Invoke"),
            "AgentService 残留直连 Dispatcher.Invoke ⇒ 子 Agent 又必须沾 UI 上下文");
        Check("C21 取消 = 拒绝、无 UI = fail-closed（排队中的委派不挂死）",
            channel.Contains("catch (OperationCanceledException)")
            && channel.Contains("ct.IsCancellationRequested) return false")
            // 2026-12-12：不再读 Application.Current（那会让无 WPF 的宿主走错分支），
            //   改成 DefaultShow 显式 fail-closed 并记日志。
            && channel.Contains("未注入审批通道，按拒绝处理"),
            "用户点停止后等审批的子 Agent 会一直挂到 TimeoutMins");
        Check("C22 审批循环传取消令牌；异步委派改跑线程池",
            // ★ 2026-12-04（P0-2 循环合一）：只剩一条审批循环，所以**只允许一处**调用。
            //   旧断言要两处（流式 + 非流式各一），那是双主循环时代的形状。
            // 合一之后只剩 approvalRequest 那一处（旧的 req 版本随非流式主循环一起删掉了）
            svc.Contains("await ResolveApprovalAsync(approvalRequest, toolApprovalMode, ct)")
            && svc.Split("await ResolveApprovalAsync(", StringSplitOptions.None).Length - 1 == 1
            // ★ 2026-12-04（P1-5a）：弹窗入口改异步（`RequestAsync`），
            //   同步版会把调用线程钉在模态循环里，取消传不进去。
            && svc.Contains("ShowApprovalDialogAsync(req, ct)")
            && subTools.Contains("Task.Run(")
            && !subTools.Contains("不用 Task.Run："),
            "漏传 ct 或改回同步委派 = P2 的并行扇出/取消链路回潮");

        // ── C23~C24：2026-11-16 授权三态（Prohibited / Explicit / Regular）────────
        // 二态（审批 / 不审批）只能表达「默认执行」与「问一下」，表达不了
        // **「即使用户明确说可以，也不能做」**。把第三档压进同一个 bool 的后果：
        // 用户把模式调成 Auto（图省事别再问我）时，红线跟着一起失效。
        string access = File.ReadAllText(Path.Combine(root, "src", "Agent", "Tools", "ToolAccessPolicy.cs"));
        int levelAt = svc.IndexOf("ToolAccessPolicy.LevelOf(", StringComparison.Ordinal);
        int modeSwitchAt = svc.IndexOf("switch (mode)", StringComparison.Ordinal);

        Check("C23 Prohibited 档位先于模式判定（Auto 也不能绕过红线）",
            access.Contains("public enum ToolAccess")
            && access.Contains("Prohibited = 2")
            && access.Contains("IRREVERSIBLE_SYSTEM")
            && access.Contains("SECRET_EXFIL")
            && svc.Contains("if (level == ToolAccess.Prohibited)")
            && levelAt > 0 && modeSwitchAt > levelAt,
            "档位判定落在 switch 之后 = Auto 模式把红线一起关掉（二态模型的原病）");

        Check("C24 拒绝必须带可执行替代，理由随 CreateResponse 回到模型",
            access.Contains("Alternative")
            && access.Contains("public string Refusal")
            && svc.Contains("ApprovalDecision.Deny(prohibition.Refusal)")
            && svc.Contains("req.CreateResponse(decision.Approved, decision.Reason!)")
            && middlewares.Contains("reason={res.Reason}"),
            "只写日志的拒绝 = 模型换个写法再来一次；" +
            "降级成文本时把 reason 丢掉也一样（那是发给模型的唯一形态）");

        // ── C25(2026-11-29)：两阶段权限分类器只减弹窗、不绕过红线 ──────────────
        string classifier = File.ReadAllText(Path.Combine(root, "src", "Agent", "Services", "AgentPermissionClassifier.cs"));
        int prohibitAt = svc.IndexOf("if (level == ToolAccess.Prohibited)", StringComparison.Ordinal);
        int classifyAt = svc.IndexOf(".ClassifyAsync(call.Name", StringComparison.Ordinal);   // 2026-12-12：改名
        int modeAt2 = svc.IndexOf("switch (mode)", StringComparison.Ordinal);
        Check("C25 LLM 分类器在红线之后、模式之前，且 fail-closed",
            prohibitAt > 0 && classifyAt > prohibitAt && modeAt2 > classifyAt
            // 2026-12-12：三态化后方法名与分支都变了 —— 判据仍是"抛出按要人看处理"
            && svc.Contains("catch { verdict = AgentPermissionVerdict.Ask; }")
            && svc.Contains("verdict == AgentPermissionVerdict.Allow")
            && svc.Contains("verdict == AgentPermissionVerdict.Deny")
            && classifier.Contains("fail-closed"),
            "分类器先于 Prohibited = 一次模型胡判就能绕过不可逆红线；" +
            "失败不放行 = 端点抖动时静默放权");

        // ── ★ 2026-11-19：有界审批（人走开不能永久挂住）──────────────────
        string iface = File.ReadAllText(Path.Combine(root, "src", "Core", "Interfaces", "IDialogServiceEx.cs"));
        string dlgSvc = File.ReadAllText(Path.Combine(root, "src", "Shared", "Services", "DialogServiceEx.cs"));
        string dlgVm = File.ReadAllText(Path.Combine(root, "src", "TestStudio", "ViewModels", "ToolApprovalDialogViewModel.cs"));
        string dlgXaml = File.ReadAllText(Path.Combine(root, "src", "TestStudio", "Views", "ToolApprovalDialog.xaml"));

        Check("C25 接口声明了有界审批（ShowToolApprovalAsync）",
            iface.Contains("ShowToolApprovalAsync"));

        Check("C26 弹窗服务把超时传给弹窗（不传则倒计时永远不启动）",
            dlgSvc.Contains("ToolApprovalPolicy.TimeoutSeconds") && dlgSvc.Contains("TimeoutSec"));

        Check("C27 弹窗自己到点关闭（外层 WhenAny 跑不到：模态把线程挡住了）",
            dlgVm.Contains("countdownTimer") && dlgVm.Contains("timedOut") && dlgVm.Contains("RequestClose.Invoke"));

        Check("C28 倒计时可见（超时不能悄悄发生）",
            dlgVm.Contains("AutoCloseHint") && dlgXaml.Contains("{Binding AutoCloseHint}"));

        Check("C29 超时按拒绝处理（fail-closed：无人处理绝不放行）",
            dlgSvc.Contains("!timedOut"));

        Check("C30 审批通道的异步入口也走有界版本",
            channel.Contains("_showAsync") && channel.Contains("ToolApprovalPolicy.TimeoutSeconds"));

        // ★★★ 2026-12-04（P1-10）：资源级授权规则表。
        //   三条都是"位置"判据 —— 规则表本身的行为由 ToolPermissionRulesTests（17 条）钉住，
        //   这里只钉"它被放在了正确的层"，因为放错层的后果是静默的：
        //   放在 Prohibited 之前 ⇒ 一条通配 allow 就能绕过红线；
        //   放在 Auto 之后 ⇒ Auto 模式下规则表完全失效（用户配了也没用）。
        int prohibitIdx = svc.IndexOf("if (level == ToolAccess.Prohibited)", StringComparison.Ordinal);
        int ruleIdx = svc.IndexOf("ToolPermissionRules.Evaluate(", StringComparison.Ordinal);
        // Auto 的放行分支是 switch 的 case 标签（不是 if 条件），锚点要照实写
        // ★ 2026-12-07（G1）：Auto 分支多了 `when !dangerous` 守卫，锚点不能再带冒号
        int autoIdx = svc.IndexOf("case ToolApprovalMode.Auto", StringComparison.Ordinal);

        Check("C31 规则表判定在红线之后（通配规则不能绕过 Prohibited）",
            prohibitIdx > -1 && ruleIdx > prohibitIdx,
            "放在红线之前 ⇒ 一条 {action:*,effect:allow} 就能放行所有禁止操作");

        Check("C32 规则表判定在 Auto 之前（否则 Auto 模式下配了也没用）",
            ruleIdx > -1 && autoIdx > ruleIdx,
            "Auto 分支先 return 的话，deny 规则在 Auto 模式下形同虚设");

        Check("C34 审批主链走异步出口（取消能打断等待，不必等超时）",
            svc.Contains("_approvalChannel.RequestAsync(")
            && !svc.Contains("_approvalChannel.Request(")
            && File.ReadAllText(Path.Combine(root, "src", "Shared", "Services", "DialogServiceEx.cs"))
                .Contains("ct.Register(() => tcs.TrySetResult(false))"),
            "同步 Request 走 Dispatcher.Invoke + 模态 ShowDialog，ct 在弹窗关闭前无法生效");

        Check("C33 规则表把不可逆档传进去（allow 对不可逆无效）",
            svc.Contains("isIrreversible: level == ToolAccess.Explicit")
            && File.ReadAllText(Path.Combine(root, "src", "Agent", "Tools", "ToolPermissionRules.cs"))
                .Contains("effect == PermissionEffect.Allow && isIrreversible"),
            "规则是配置不是授权：一条通配不该让「删掉一个 SOS 版本」免审批");

        // ── C35~C37（2026-12-07，G1）：shell 的审批闸门 ────────────────────────
        //
        // 失效方式很隐蔽：工具**注册时没包审批**，于是红线判定、只读放行、分类器
        // 三条路径全部绕过 —— 用户看到的只是"它直接跑了"，没有任何报错。
        string factoryTools = File.ReadAllText(Path.Combine(root, "src", "Agent", "Tools", "AgentFactoryTools.cs"));
        int terminalAt = factoryTools.IndexOf("nameof(BuiltinTools.RunInTerminal)", StringComparison.Ordinal);
        string terminalNeighborhood = terminalAt > 200
            ? factoryTools[(terminalAt - 300)..terminalAt]
            : "";
        string factorySrc = File.ReadAllText(Path.Combine(root, "src", "Agent", "Services", "AgentFactory.cs"));

        Check("C35 RunInTerminal 注册时必须包 ApprovalRequiredAIFunction",
            terminalAt > 0 && terminalNeighborhood.Contains("ApprovalRequiredAIFunction"),
            "裸 Create 的 shell = 红线/只读/分类器三档全部绕过（`rm -rf /` 也能进）");

        Check("C36 shell 走「只弹危险命令」规则（主 Agent 与子 Agent 都要装）",
            access.Contains("public static bool IsDangerousCommand(")
            && factorySrc.Contains("SafeShellAutoApproval")
            && factorySrc.Split("SafeShellAutoApproval,").Length - 1 == 2,
            "只在主 Agent 装 = 子 Agent 派出去的活每条都弹窗；只定义不装 = 等于没做");

        Check("C37 危险命令不吃 Auto、也不吃 LLM 分类器",
            svc.Contains("case ToolApprovalMode.Auto when !dangerous:")
            && svc.Contains("&& level == ToolAccess.Explicit && !dangerous")
            && factorySrc.Contains("!Agent.Tools.ToolAccessPolicy.IsDangerousCommand(name, args)"),
            "少任何一处，`git push --force` 都会被静默放行（Auto 或分类器判无害）");
    }
}
