using System.Text;
using Agent.Interfaces;
using Core.Enums;
using Core.Services;
using Core.Interfaces;
using Core.Models;
using Microsoft.Extensions.DependencyInjection;
using Spectre.Console;

namespace AgentHost.Tui;

/// <summary>
/// 终端交互界面（2026-12-06）。
///
/// <para><b>为什么是 AgentHost 的一个模式而不是新项目</b>：AgentHost 已经是"无 UI 的 Agent 宿主"，
/// 服务图（<see cref="HostComposition"/>）已经装配完整。TUI 只是"换一种输入输出"，
/// 没有理由再复制一遍 DI。</para>
///
/// <para><b>为什么先做 Windows 版</b>：跨平台化（改 TFM、拆 WPF）是 1~2 周的搬运，
/// 但它不阻塞"交互形态"的验证。先让 TUI 在现有栈上跑通，跨平台之后再收。</para>
///
/// <para><b>2026-12-06 晚修复（见各方法注释）</b>：① 输入改成单一读者（审批与提问抢 stdin）；
/// ② <c>/new</c> 真的换会话（原来只重置内部会话，历史键没变 ⇒ 上下文还在）；
/// ③ Ctrl+C 第一次中止本轮、第二次退出（原来一按就把整个会话关掉）；
/// ④ 命令大小写不敏感；⑤ 会话 key 加序号（同秒启动两次会撞同一个 key）。</para>
/// </summary>
internal static class TuiRunner
{
    /// <summary>同进程内多次 <c>/new</c> 的序号，保证会话 key 唯一。</summary>
    private static int _sessionSeq;

    public static async Task<int> RunAsync(HostOptions options, CancellationToken shutdown)
    {
        // ★ 2026-12-09：**管道喂中文会乱码**。重定向输入时 .NET 用控制台默认编码
        //   （zh-CN 上是 GBK），而脚本/CI 发的是 UTF-8 ⇒ 模型收到一串乱码，
        //   实测它会回"夹带乱码，无法判断具体要求"。交互输入不受影响，所以只在重定向时改。
        if (Console.IsInputRedirected)
        {
            try { Console.InputEncoding = new System.Text.UTF8Encoding(false); }
            catch { /* 某些宿主不允许改编码，忽略 */ }
        }

        // ★ 信号处理要在"准备阶段"之前挂上：MCP/RAG 初始化可能几十秒，
        //   这段窗口里 Ctrl+C 也必须是"优雅退出"而不是直接掐进程。
        using var loop = CancellationTokenSource.CreateLinkedTokenSource(shutdown);
        CancellationTokenSource? turnCts = null;

        // ★ Ctrl+C 两级语义：有回合在跑 ⇒ 只中止本轮；空闲 ⇒ 退出。
        //   旧实现直接取消 shutdown 令牌，用户在长回合里想"停一下"会把整个会话关掉。
        // ★★★ 2026-12-10（死循环停不下来事故）：旧实现用 turnCts==null 判断"第二次"，
        //   但 agent 卡在工具死循环时 turn.Cancel() 无法让它及时结束 —— turnCts 一直是同一个
        //   对象，用户连按几十次只得到"再按一次退出"却永远退不掉。改成**时间窗口连按**判定
        //   （TuiCancel），窗口内第二次无条件 loop.Cancel()，与本轮是否已结束无关。
        DateTime? lastAbortUtc = null;
        var cancelGate = new object();   // Ctrl+C 事件可能并发到达，判定+记账必须串行
        ConsoleCancelEventHandler onCancel = (_, e) =>
        {
            e.Cancel = true;

            lock (cancelGate)
            {
                var now = DateTime.UtcNow;
                var turn = turnCts;
                var kind = TuiCancel.Decide(now, lastAbortUtc, turn is not null);

                if (kind == TuiCancelKind.ForceExit)
                {
                    AnsiConsole.MarkupLine("[grey]（强制退出）[/]");
                    try { turn?.Cancel(); } catch { /* 已释放 */ }
                    try { loop.Cancel(); } catch { }
                    return;
                }

                // AbortTurn：记下时刻，供窗口内的第二次判定；若 turn 已被释放就退化成强制退出
                lastAbortUtc = now;
                if (turn is null)
                {
                    // 极端竞态：Decide 看到 turn 在跑、取快照时却没了 —— 直接退出，别空转
                    AnsiConsole.MarkupLine("[grey]（强制退出）[/]");
                    try { loop.Cancel(); } catch { }
                    return;
                }
                AnsiConsole.MarkupLine("[grey]（正在中止本轮；3 秒内再按一次 Ctrl+C 强制退出）[/]");
                try { turn.Cancel(); } catch { /* 已释放 */ }
            }
        };

        Console.CancelKeyPress += onCancel;

        try
        {
        var prep = await HostPreparation.PrepareAsync(options, loop.Token);
        if (prep.ExitCode is int code) return code;

        await using var prepared = prep.Host!;
        var services = prepared.Composition!.Services;

        // IAgentService 是按会话创建的（不是单例）：与 CliRunner 同样走 hosted.GetOrCreate
        var storage = services.GetRequiredService<IStorageService>();
        var factory = services.GetRequiredService<IAgentFactory>();
        var hosted = services.GetRequiredService<IHostedAgentService>();
        var tool = storage.ToolModel;
        var sessionStore = services.GetService(typeof(Agent.Services.SessionStore)) as Agent.Services.SessionStore;
        var mcp = services.GetService(typeof(IMcpService)) as IMcpService;

        // 2026-12-06：把"实际用的开关"回写到 ToolModel。
        // 原先 AgentProfile.CreateChat 硬编码 mcpEnabled/skillsEnabled = true，
        // 而 /context 显示的是 ToolModel 里的持久化值（常常是 false）⇒ 显示与实际不一致，
        // 且 --mcp 参数解析出来（HostOptions.CliMcp）从未被读取，是个死参数。
        // --mcp 显式给出时强制开；否则沿用持久化配置（两者取或，不覆盖用户的选择）
        tool.IsMcpEnabled = options.CliMcp || tool.IsMcpEnabled;
        tool.IsSkillsEnabled = true;

        // ★ 输入只有一个读者：主循环与工具审批都从它取行（见 ConsoleInputPump 的说明）
        using var pump = new ConsoleInputPump();

        // ★ 2026-12-11：队列模式。空闲时自己去 DeskTodo 领任务，领到就 Inject 成一行输入，
        //   下游（渲染/审批/汇报）与手输完全一致 —— 这也是"动作能在 TUI 里看见"的前提。
        using var queueFeeder = options.Queue
            ? new TaskQueueFeeder(pump, "yy-tui", m =>
                AnsiConsole.MarkupLine("[grey]  ↳ " + Markup.Escape(m) + "[/]"))
            : null;

        // ★ 2026-12-10：生成期输入队列（对齐 Claude Code 的 Enter 排队 + Esc 中断）。
        //   route 只在回合期间挂上：编辑器读到的行进队列、不进 stdin 队列；
        //   审批/提问期间由 EnterExclusive 让路，那些 y/2/序号照旧给独占者。
        var queue = new TuiMessageQueue();

        // 多条排队消息的“下一条”栈（回合串里 next 只放一条，其余压这里）
        var requeue = new Stack<string>();
        var broker = new ConsoleApprovalBroker(pump);

        // ★ 2026-12-06 修复：AskUser 工具在宿主里**没有提问通道**，一直返回
        //   "未注入提问通道，按未回答处理"（128 日志实测）。桌面端在 App.xaml.cs 里
        //   `DefaultAskPrompt ??= MessageBoxEx.ShowAskUserAsync`；宿主这边从来没设过。
        //   这里补上终端实现：有超时、空回车＝不回答（与桌面"取消"同义）。
        InstallAskChannel(pump);

        // ★★★ 2026-12-10：**默认自动继续最近会话**（用户要求：启动就接着上次，多个才提示选择）。
        //   优先级：--session-key > --new（强制新会话）> -c（直接取最近，不提示）> 默认（自动/提示选择）。
        //   用户反馈"重启后 agent 不记得上一轮"——根因是每次 yy 都是新 key，历史按 key 隔离。
        var key = !string.IsNullOrWhiteSpace(options.SessionKey)
            ? options.SessionKey.Trim()      // ★ 尊重 --session-key：用户要续会话就得用同一个历史键
            : options.NewSession
                ? NewSessionKey()
                : options.Continue
                    ? (ResolveLastSessionKey(sessionStore) ?? NewSessionKey())
                    : ResolveSessionOnStart(sessionStore, pump, loop.Token);
        AgentRunOutcome? lastOutcome = null;
        // 本轮正文（流式累积）：队列模式要拿它当 review 的汇报
        var answerText = new StringBuilder();

        // 2026-12-10：子代理进度 + 后台通知。生命周期是整个会话 —— 后台作业在
        // 本轮结束之后才跑完，挂在每回合新建的 TuiStatus 上会永远收不到。
        using var notices = new TuiNoticeBridge(
            services.GetService(typeof(Prism.Events.IEventAggregator)) as Prism.Events.IEventAggregator,
            () => key);

        IAgentService CreateAgent() => hosted.GetOrCreate(key, () => AgentProfile.CreateChat(
            factory: factory,
            tool: tool,
            enabledTools: tool.LastEnabledTools,
            sessionIdProvider: () => key,
            name: "yy",
            instructions: null,
            approvalBroker: broker,
            stableHistoryDbKey: key,
            autoApproveAllTools: options.AutoApprove && !options.NoAutoApprove,
            mcpEnabled: tool.IsMcpEnabled,
            skillsEnabled: tool.IsSkillsEnabled));

        var agent = CreateAgent();

        // ★ 2026-12-09：最近几次工具输出的全文（最多 5 条）。终端里工具结果只有一行摘要，
        //   想看细节原来只能去翻日志 —— /last 把它补上。
        var recentOutputs = new List<(string Name, string Detail)>();

        // 待发图片（/img 或"把文件拖进终端"自动识别），下一轮发出去后清空
        var pendingImages = new List<string>();

        // ★ 2026-12-10：思考内容默认**折叠**（对齐 Claude Code 的"折叠存根"）。
        //   旧实现把 reasoning 全文平铺，一轮长思考就把屏幕刷满（用户实测抱怨）。
        //   /think 切换：折叠 ↔ 实时显示；折叠时回合结束提示"输入 /think 查看"，
        //   并把最近一轮的思考行留在 lastReasoning 里供回看。
        var showThinking = false;

        // ★ 2026-12-11：回复正文的外观（/indent、/color）。
        //   缩进只影响正文行，不碰代码围栏自带的 │ 前缀——两者叠加是"正文整体右移"。
        var replyIndent = 0;
        string? replyColor = null;
        var lastReasoning = new List<string>();

        // 首次渲染之前先把真实宽度交给 Spectre：它的 Profile 宽度是**首次使用时缓存**的，
        // 不在这里同步，横幅/表格会一直按 80 列（或它探测到的初值）排版。
        TuiTerminal.SyncSpectreWidth();

        // ★ 2026-12-10：banner 用 yy + 陶土橙 #D97757（对齐 Claude Code 的品牌色）。
        // ★ 2026-12-11：改成**单行**（用户选定方案 A）。
        //   Figlet 按 Profile.Width 排版，而"已打印的内容不会重排"：启动时窗口窄、
        //   之后最大化，那团 ASCII 会被折成碎片（实测截图）。单行与宽度无关，免疫这类错位。
        AnsiConsole.WriteLine();
        AnsiConsole.MarkupLine("[#D97757 bold]yy[/] [grey]· [/][bold]/enter[/][grey] 发送 · [/][bold]/rewind[/][grey] 回退文件 · [/][bold]/help[/][grey] 帮助 · [/][bold]/exit[/][grey] 退出[/]");
        AnsiConsole.WriteLine();
        if (queueFeeder is not null)
        {
            queueFeeder.Start();
            if (!queueFeeder.Available)
                AnsiConsole.MarkupLine("[yellow]队列模式不可用[/][grey]：设 DESKTODO_EXE 或把 DeskTodo.exe 放进 PATH[/]");
        }

        // ★ 2026-12-10：默认已经自动继续最近会话（见 ResolveSessionOnStart 的提示）；
        //   只有显式 --new 时才需要说明"怎么切回去"。
        if (options.NewSession)
            AnsiConsole.MarkupLine("[grey]新会话（[/][bold]/resume[/][grey] 可切回历史会话）[/]");

        // ★ 2026-12-09：Windows 上的显示要求说明白。
        //   状态行只用 \r + 空格覆写（不依赖 ANSI 清行），老 conhost 也不会花屏；
        //   但横幅、颜色、宽字符在这些终端里仍会错位。要求 Windows Terminal 是有意的，
        //   不满足时提示一次，不阻断（用户可能只是临时在 cmd 里看一眼）。
        if (OperatingSystem.IsWindows()
            && string.IsNullOrEmpty(Environment.GetEnvironmentVariable("WT_SESSION")))
        {
            AnsiConsole.MarkupLine("[yellow]提示[/] [grey]建议在 Windows Terminal 中运行：老 conhost 下颜色与宽字符会错位（功能不受影响）。[/]");
        }

        AnsiConsole.WriteLine();

        // ★ 2026-12-10：**会话级底栏**（真·常驻）。pinned 模式把滚动区域限制到倒数第二行，
        //   这一行固定在最底：空闲显示"模型 · 工作区 · 上下文"，回合中显示转圈。
        //   必须放在 while 外 —— 每回合 new 一个的话 Dispose 会恢复滚动区域，底栏就没了
        //   （这正是它以前"只在跑的时候存在"的原因）。
        //   provider 用闭包捕获 storage/key/agent 变量本身，所以 /model /ws /new 之后自动跟着变。
        using var bar = new TuiStatus();
        bar.SetIdleProvider(() => BuildIdleBar(storage, agent));

        while (!loop.IsCancellationRequested)
        {
            // ★ 2026-12-10：模式标记放进**提示符**。TUI 是打印流，没有 Claude Code 那种
            //   固定 footer 可放，而提示符每轮都会画 —— 它是唯一"永远看得见"的位置。
            //   把自动放行/计划模式藏进命令里，用户过两屏就忘了自己在什么模式。
            var prompt = BuildPrompt(broker, key);
            pump.Prompt = prompt;

            var text = ReadInput(pump, loop.Token, prompt);
            if (text is null) break;

            var trimmed = text.Trim();
            if (trimmed.Length == 0) continue;

            var command = trimmed.ToLowerInvariant();

            // ★ 2026-12-11：带参数的命令要按**第一个词**匹配（判据在 TuiCommand.FirstToken）。
            //   此前一律拿整行比较，于是 `/grill-me 加个登录` 匹配不上 `command is "/grill-me"`
            //   —— 静默落到模型，用户以为开了质询其实没开（无报错、无提示，最难发现的那种）。
            //   无参命令仍可用 command 比较，行为不变。
            var cmd = TuiCommand.FirstToken(command);

            if (command is "/exit" or "/quit" or "exit" or "quit") break;

            if (command is "/new" or "/reset")
            {
                // ★ 2026-12-06 修复：原来只调 agent.ResetSession()，而历史库键
                //   （stableHistoryDbKey）在构造时就固定了 ⇒ 新会话仍从同一个 key 回放旧消息，
                //   用户看到的是"说已开新会话，但它还记得前面"。这里换成新 key 并重建实例。
                try { hosted.Remove(key); } catch { /* 释放失败不影响重建 */ }

                key = NewSessionKey();
                agent = CreateAgent();
                lastOutcome = null;

                AnsiConsole.MarkupLine("[grey]已开启新会话（上下文与历史已清空）[/]");
                continue;
            }

            if (command is "/help" or "/?")
            {
                WriteHelp();
                continue;
            }

            // ★ 2026-12-08（FreeHand TUI 借鉴）：会话级回退。桌面 FileHistoryView 与 Web
            //   回退抽屉走的是同一个 FileHistory.RestoreSession；这里补上终端入口，
            //   否则命令行用户改坏文件只能切去桌面点。显式传 key —— 不靠 AgentSessionScope
            //   （命令在回合之外执行，作用域已随上一轮 using 释放）。
            if (command is "/rewind" or "/undo")
            {
                var changes = Core.Helpers.FileHistory.ListSession(key);
                if (changes.Count == 0)
                {
                    AnsiConsole.MarkupLine("[grey]这次会话没有可回退的文件改动。[/]");
                    continue;
                }

                AnsiConsole.WriteLine();
                AnsiConsole.MarkupLine($"[yellow]将把 {changes.Count} 个文件退回本次会话动手之前：[/]");
                foreach (var change in changes)
                {
                    var tag = change.Created ? "[red]新建（回退即删除）[/]" : "[grey]改回原样[/]";
                    AnsiConsole.MarkupLine($"  {tag} [grey]{Markup.Escape(change.Path)}[/]");
                }
                AnsiConsole.MarkupLine("[grey]回退前会留底；之后被别的会话改过的文件会先被跳过并列出，不静默覆盖。[/]");
                AnsiConsole.MarkupLine("[bold yellow]确认回退？[/] [grey]\\[y/N][/]");

                // 用同一个 stdin 泵取确认：审批/提问/回退只有一个读者，超时不消费那一行。
                if (!pump.TryReadLine(TimeSpan.FromSeconds(30), loop.Token, out var answer)
                    || answer?.Trim().ToLowerInvariant() is not ("y" or "yes" or "是" or "允许"))
                {
                    AnsiConsole.MarkupLine("[grey]已取消，文件没有改动。[/]");
                    continue;
                }

                var result = Core.Helpers.FileHistory.RestoreSession(key);
                AnsiConsole.MarkupLine($"[green]✓ 已回退 {result.Restored} 个文件[/]");
                foreach (var error in result.Errors)
                    AnsiConsole.MarkupLine($"[red]  ✗ {Markup.Escape(error)}[/]");

                // ★ 2026-12-09（G9）：冲突文件默认不动，要覆盖必须再确认一次
                if (result.Conflicts.Count > 0)
                {
                    AnsiConsole.WriteLine();
                    AnsiConsole.MarkupLine($"[yellow]⚠ {result.Conflicts.Count} 个文件在你要退到的版本之后被别的会话改过，已跳过：[/]");
                    foreach (var conflict in result.Conflicts)
                    {
                        AnsiConsole.MarkupLine($"  [grey]{Markup.Escape(conflict.Path)}[/]");
                        AnsiConsole.MarkupLine($"    [grey]{Markup.Escape(conflict.Conflict.Detail)}[/]");
                    }

                    AnsiConsole.MarkupLine("[bold yellow]要连这些改动一起覆盖吗？[/] [grey]\\[y/N][/]");
                    if (pump.TryReadLine(TimeSpan.FromSeconds(30), loop.Token, out var overwrite)
                        && overwrite?.Trim().ToLowerInvariant() is "y" or "yes" or "是" or "允许")
                    {
                        var forced = Core.Helpers.FileHistory.RestoreSession(key, force: true);
                        AnsiConsole.MarkupLine($"[green]✓ 已回退 {forced.Restored} 个文件（含覆盖冲突，覆盖前均已留底）[/]");
                        foreach (var error in forced.Errors)
                            AnsiConsole.MarkupLine($"[red]  ✗ {Markup.Escape(error)}[/]");
                    }
                    else
                    {
                        AnsiConsole.MarkupLine("[grey]已保留这些文件，没有覆盖。[/]");
                    }
                }
                continue;
            }

            // ★ 2026-12-10：/model [名] 列模型 / 当场切换；/ws [名] 列工作区 / 切换。
            //   都**不退出、不写 config.json**（只在本会话生效）。切换靠重建 agent：
            //   hosted.Remove + CreateAgent 会重新走 AiModelResolver / 工作区装配。
            if (command is "/model")
            {
                var currentModel = storage.ConfigModel.LastModelName;
                AnsiConsole.MarkupLine($"[grey]模型（当前 [/][green]{Markup.Escape(currentModel ?? "(未设置)")}[/][grey]）：[/]");
                foreach (var kv in storage.ConfigModel.AiModels)
                {
                    var mark = string.Equals(kv.Key, currentModel, StringComparison.OrdinalIgnoreCase) ? "[green]●[/]" : "[grey]○[/]";
                    AnsiConsole.MarkupLine($"  {mark} {Markup.Escape(kv.Key)} [grey]{Markup.Escape(kv.Value.Model ?? "")}[/]");
                }
                AnsiConsole.MarkupLine("[grey]输入 /model <名字> 切换（本会话生效）[/]");
                continue;
            }

            if (command.StartsWith("/model ", StringComparison.Ordinal))
            {
                var modelName = command["/model ".Length..].Trim();
                if (!storage.ConfigModel.AiModels.ContainsKey(modelName))
                {
                    AnsiConsole.MarkupLine($"[red]✘ 没有模型 {Markup.Escape(modelName)}[/]");
                    AnsiConsole.MarkupLine("[grey]可用：[/]" + Markup.Escape(string.Join("、", storage.ConfigModel.AiModels.Keys)));
                    continue;
                }
                Core.Models.AiModelResolver.Activate(storage.ConfigModel.AiModels, modelName, Core.Enums.AiTaskType.Chat);
                hosted.Remove(key);
                agent = CreateAgent();
                AnsiConsole.MarkupLine($"[green]✓ 已切到模型 {Markup.Escape(modelName)}[/][grey]（本会话生效，不改 config.json）[/]");
                continue;
            }

            if (command is "/ws" or "/workspace")
            {
                var currentWs = storage.ConfigModel.CurrentWorkspaceName;
                AnsiConsole.MarkupLine($"[grey]工作区（当前 [/][green]{Markup.Escape(currentWs ?? "(未设置)")}[/][grey]）：[/]");
                if (storage.ConfigModel.Workspaces.Count == 0)
                    AnsiConsole.MarkupLine("[grey]  (配置里还没有工作区)[/]");
                foreach (var kv in storage.ConfigModel.Workspaces)
                {
                    var mark = string.Equals(kv.Key, currentWs, StringComparison.OrdinalIgnoreCase) ? "[green]●[/]" : "[grey]○[/]";
                    var desc = string.IsNullOrWhiteSpace(kv.Value.Description) ? "" : $" [grey]{Markup.Escape(kv.Value.Description)}[/]";
                    AnsiConsole.MarkupLine($"  {mark} {Markup.Escape(kv.Key)}{desc}");
                }
                AnsiConsole.MarkupLine("[grey]输入 /ws <名字> 切换（本会话生效）[/]");
                continue;
            }

            if (command.StartsWith("/ws ", StringComparison.Ordinal) || command.StartsWith("/workspace ", StringComparison.Ordinal))
            {
                var wsName = command[(command.IndexOf(' ') + 1)..].Trim();
                if (!storage.ConfigModel.Workspaces.ContainsKey(wsName))
                {
                    AnsiConsole.MarkupLine($"[red]✘ 没有工作区 {Markup.Escape(wsName)}[/]");
                    AnsiConsole.MarkupLine("[grey]可用：[/]" + Markup.Escape(string.Join("、", storage.ConfigModel.Workspaces.Keys)));
                    continue;
                }
                storage.ConfigModel.CurrentWorkspaceName = wsName;
                hosted.Remove(key);
                agent = CreateAgent();
                AnsiConsole.MarkupLine($"[green]✓ 已切到工作区 {Markup.Escape(wsName)}[/][grey]（本会话生效，不改 config.json）[/]");
                continue;
            }

            if (command is "/cost")
            {
                WriteStatus(command, lastOutcome);
                continue;
            }

            // ★ 2026-12-10：/context 改成**真·上下文明细**（对齐 Claude Code 的 /context）。
            //   旧实现只报"模式/审批/技能开关/工具数"，一个 token 数都没有 —— 用户看不出
            //   上下文被谁吃了。估算器与 Web 端 /v1/context-usage/estimate 同一份
            //   （ContextUsageEstimator），只是 messages 这类在 TUI 里能拿到**真的**历史。
            if (command is "/context")
            {
                await WriteContextUsageAsync(agent, key, tool, mcp, storage);
                continue;
            }

            // ★ 2026-12-10：/doctor 一键环境自检（对齐 Claude Code 的 /doctor）。
            //   与 doctor skill 同源判据，但**不调模型**：输 /doctor 的场合往往是
            //   "起不来 / 没反应 / 报奇怪的错"，这时候再花一轮 LLM 去问，既慢又可能
            //   因为同一个问题失败。这里是纯本地只读检查，通常几十毫秒出结果。
            if (command is "/doctor")
            {
                WriteDoctor(storage, tool, mcp, broker);
                continue;
            }

            // ★ 2026-12-10：/yy-api —— 本地速查（对齐 Claude Code 的 /claude-api）。
            //   用户输 /yy-api 报"未知命令"是因为它本来是 **skill**（模型按需加载）；
            //   但"有哪些工具 / 配置在哪 / 权限几档"这类问题不该花一轮 token 去问模型。
            //   这里直接读内存里的实况打印，和 doctor 一样是只读、不调模型。
            if (command is "/yy-api" or "/api")
            {
                WriteApiReference(storage, tool, broker, mcp);
                continue;
            }

            if (command.StartsWith("/img", StringComparison.Ordinal))
            {
                HandleImageCommand(trimmed, pendingImages);
                continue;
            }

            // ★ 2026-12-10：/plan 切换计划模式（对齐 Claude Code 的 plan mode）。
            //   进入后模型只调研、出计划，不动手；提交计划（ExitPlanMode）走审批
            //   （AgentFactory 已用 ApprovalRequiredAIFunction 包装）。开关按会话隔离，
            //   与 todo / goal / 工作记忆共用同一个 sessionIdProvider。
            if (command is "/plan")
            {
                var active = Core.Models.AgentPlanMode.IsActiveFor(key);
                Core.Models.AgentPlanMode.SetFor(key, !active);
                AnsiConsole.MarkupLine(!active
                    ? "[green]✓ 已进入计划模式[/][grey]：先调研出计划，不动手；模型提交计划（ExitPlanMode）时会弹审批。再输 [/][bold]/plan[/][grey] 退出。[/]"
                    : "[grey]已退出计划模式（恢复直接执行）。[/]");
                continue;
            }

            // ★ 2026-12-11：/grill-me 苏格拉底式需求锁定（融合 grill-me + dev-expert 门控）。
            //   用法：/grill-me [主题] 启动；off 退出；status 看槽位进度；skip 退出协议(降级)。
            //   开关按会话隔离，与 plan/todo/goal/工作记忆共用同一个 session key。
            if (cmd is "/grill-me" or "/grill")
            {
                var parts = trimmed.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                var arg = parts.Length >= 2 ? parts[1].ToLowerInvariant() : "";
                var st = Core.Models.GrillMode.Get(key);

                if (arg is "off" or "exit" or "stop")
                {
                    Core.Models.GrillMode.Stop(key);
                    AnsiConsole.MarkupLine("[grey]已退出 Grill 模式。[/]");
                    continue;
                }
                if (arg is "status" or "s")
                {
                    // ★ 2026-12-11：内存里没有就试着从磁盘恢复——进程重启后锁定卡还在，
                    //   这是"跨会话恢复"的入口（不做自动恢复：三天前的卡自动复活会让模型
                    //   以为用户刚确认过）。
                    if (st is null)
                    {
                        var restored = Core.Models.GrillMode.Restore(key);
                        if (restored is null)
                        {
                            var disk = Core.Models.GrillMode.DiskCard(key);
                            AnsiConsole.MarkupLine(disk is null
                                ? "[grey]当前会话未开启 Grill 模式，磁盘上也没有锁定卡。[/]"
                                : "[grey]当前会话未开启 Grill 模式；磁盘最近卡片：[/][bold]"
                                  + Markup.Escape(disk.Path) + "[/][grey]（" + Markup.Escape(disk.State) + "）[/]");
                        }
                        else
                        {
                            AnsiConsole.MarkupLine("[green]✓ 已从磁盘恢复锁定卡状态[/][grey]："
                                + Markup.Escape(restored.CardPath) + "[/]");
                            AnsiConsole.MarkupLine("[grey]"
                                + Markup.Escape(Core.Models.GrillMode.RenderProgress(restored)) + "[/]");
                        }
                    }
                    else
                        AnsiConsole.MarkupLine("[grey]"
                            + Markup.Escape(Core.Models.GrillMode.RenderProgress(st)) + "[/]");
                    continue;
                }
                if (arg is "skip" or "direct")
                {
                    if (st is null)
                        AnsiConsole.MarkupLine("[grey]当前会话未开启 Grill 模式。[/]");
                    else if (st.Tier == Core.Models.GrillMode.Tier.Q0Info)
                        AnsiConsole.MarkupLine("[grey]Q0 信息查询不需要门控，也无需降级。[/]");
                    else
                    {
                        if (Core.Models.GrillMode.HasCriticalMarker(st.Topic))
                            AnsiConsole.MarkupLine("[red]阻塞：本任务命中 Q3 硬卡（不可逆/生产配置/数据库/权限/凭证/隐私），不允许跳过。请提供缺失信息。[/]");
                        else
                        {
                            st.State = Core.Models.GrillMode.LockState.Degraded;
                            // ★ 2026-12-11：降级必须落盘——硬闸只认磁盘卡片，
                            //   只在内存里改状态等于"跳过了但没有凭据"，门禁会把后续写入全拦下。
                            var cardPath = Core.Models.GrillMode.Persist(key);
                            AnsiConsole.MarkupLine("[yellow]已进入退出协议：停止追问，但模型必须输出「假设清单 + 风险声明」并降低自主度。[/]");
                            AnsiConsole.MarkupLine(cardPath is null
                                ? "[red]警告：降级卡未落盘（数据根不可写），硬闸不会放行。[/]"
                                : "[grey]降级卡已落盘：" + Markup.Escape(cardPath) + "[/]");
                        }
                    }
                    continue;
                }

                var topic = arg is "on" or "start" or "" ? string.Join(' ', parts.Skip(2)) : string.Join(' ', parts.Skip(1));
                var tier = Core.Models.GrillMode.DecideTier(topic);
                var limits = Core.Models.GrillMode.Limits(tier);
                var session = Core.Models.GrillMode.Start(key, topic);
                session.Tier = tier;
                session.MaxRounds = limits.MaxRounds;
                if (tier == Core.Models.GrillMode.Tier.Q0Info)
                    session.State = Core.Models.GrillMode.LockState.Locked;
                AnsiConsole.MarkupLine($"[green]✓ Grill 模式已开启[/][grey]（{tier} · 最多 {limits.MaxRounds} 轮 · 每轮≤{limits.QuestionsPerRound} 问）："
                    + "模型会一次一题拷问到需求锁定；/grill-me status 看进度，off 退出，skip 走退出协议。[/]");
                var existing = Core.Models.GrillMode.DiskCard(key);
                if (existing is { Accepted: true })
                    AnsiConsole.MarkupLine("[grey]（磁盘上已有锁定卡，硬闸会先认它："
                        + Markup.Escape(existing.Path) + "）[/]");
                continue;
            }

            // ★ 2026-12-11：/review 零上下文评审（EGM Goldfish）。
            //   为什么要有命令入口：靠意图词命中"评审/复核"来挂载工具，最需要它的那一轮
            //   往往正好没命中（用户说的是"你看这么改行不行"）。命令是确定的开关。
            //   用法：/review [目标] 起一轮；-r <key> 指定评审者；status / applied / list / off。
            if (cmd is "/review")
            {
                var rparts = trimmed.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                var rarg = rparts.Length >= 2 ? rparts[1].ToLowerInvariant() : "";
                var rst = Core.Models.ReviewProtocol.Get(key);

                if (rarg is "off" or "stop" or "exit")
                {
                    Core.Models.ReviewProtocol.Stop(key);
                    AnsiConsole.MarkupLine("[grey]已退出评审。[/]");
                    continue;
                }
                if (rarg is "status" or "s")
                {
                    AnsiConsole.MarkupLine(rst is null
                        ? "[grey]当前会话没有进行中的评审。[/][bold]/review <目标>[/][grey] 起一轮。[/]"
                        : "[grey]" + Markup.Escape(Core.Models.ReviewProtocol.RenderStatus(rst)) + "[/]");
                    continue;
                }
                if (rarg is "applied" or "fix")
                {
                    if (rst is null) AnsiConsole.MarkupLine("[grey]当前会话没有进行中的评审。[/]");
                    else
                    {
                        Core.Models.ReviewProtocol.NoteFix(rst);
                        AnsiConsole.MarkupLine("[yellow]已登记「改完了」：连续 clean 清零，需要重新评一轮。[/]");
                    }
                    continue;
                }
                if (rarg is "list" or "ls")
                {
                    var visible = tool.LastEnabledTools is { Count: > 0 } l ? l : null;
                    var registry = new Agent.Services.AgentRegistry(storage);
                    var usable = registry.Agents.Where(d =>
                        Core.Models.ReviewProtocol.ValidateReviewerTools(d.Tools) is null
                        && Core.Models.ReviewProtocol.ValidateReviewerReach(d.Tools, visible) is null).ToList();
                    if (usable.Count == 0)
                        AnsiConsole.MarkupLine("[grey]没有可用的评审者（需要只读工具，且工具面板里已勾选读取类）。[/]");
                    else
                        foreach (var d in usable)
                            AnsiConsole.MarkupLine($"  [bold]{Markup.Escape(d.Key)}[/] [grey]· {Markup.Escape(d.Name)}[/]");
                    continue;
                }

                // ── begin ────────────────────────────────────────────────
                var reviewerKey = "code-reviewer";
                var startAt = 1;
                if (rarg is "-r" or "--reviewer")
                {
                    if (rparts.Length < 4)
                    {
                        AnsiConsole.MarkupLine("[grey]用法：/review -r <评审者 key> <目标>；可用 key 见 /review list。[/]");
                        continue;
                    }
                    reviewerKey = rparts[2];
                    startAt = 3;
                }
                var rtarget = string.Join(' ', rparts.Skip(startAt)).Trim();
                if (rtarget.Length == 0)
                {
                    AnsiConsole.MarkupLine("[grey]用法：/review <评审目标>（改了什么、哪几个文件、要验证什么）。[/]");
                    continue;
                }

                var rdescriptor = new Agent.Services.AgentRegistry(storage).Find(reviewerKey);
                if (rdescriptor is null)
                {
                    AnsiConsole.MarkupLine($"[red]没有叫「{Markup.Escape(reviewerKey)}」的子 Agent。[/]"
                        + "[grey]/review list 看可用的评审者；评审必须派给独立上下文。[/]");
                    continue;
                }
                var rtoolsError = Core.Models.ReviewProtocol.ValidateReviewerTools(rdescriptor.Tools);
                var rreachError = rtoolsError is null
                    ? Core.Models.ReviewProtocol.ValidateReviewerReach(rdescriptor.Tools,
                        tool.LastEnabledTools is { Count: > 0 } v ? v : null)
                    : null;
                if (rtoolsError is not null || rreachError is not null)
                {
                    AnsiConsole.MarkupLine("[red]" + Markup.Escape(rtoolsError ?? rreachError!) + "[/]");
                    continue;
                }

                var rsession = Core.Models.ReviewProtocol.Begin(key, rtarget, rdescriptor.Key);
                AnsiConsole.MarkupLine($"[green]✓ 已开一轮评审[/][grey]（{Markup.Escape(rdescriptor.Name)} · "
                    + $"{Markup.Escape(rdescriptor.Key)}）：目标 {Markup.Escape(rtarget)}[/]");
                AnsiConsole.MarkupLine("[grey]下一句直接说「开始评审」即可（每轮会自动带推进指令）；"
                    + "或把下面这段贴给它：[/]");
                AnsiConsole.WriteLine();
                AnsiConsole.MarkupLine("[grey]" + Markup.Escape(Core.Models.ReviewProtocol.BuildBrief(rsession)) + "[/]");
                continue;
            }

            if (command is "/resume" or "/r")
            {
                if (sessionStore is null)
                {
                    AnsiConsole.MarkupLine("[grey]会话索引不可用（宿主未注册 SessionStore）。[/]");
                    continue;
                }

                var sessions = sessionStore.GetAllSessions();
                if (sessions.Count == 0)
                {
                    AnsiConsole.MarkupLine("[grey]还没有历史会话。[/]");
                    continue;
                }

                // 只列最近 10 条：终端里翻页比列表本身更麻烦
                var recent = sessions.Take(10).ToList();
                AnsiConsole.WriteLine();
                AnsiConsole.MarkupLine("[grey]最近的会话（回车取消）：[/]");
                for (var i = 0; i < recent.Count; i++)
                {
                    var name = string.IsNullOrWhiteSpace(recent[i].DisplayName) ? "(未命名)" : recent[i].DisplayName;
                    var mark = string.Equals(recent[i].SessionDbKey ?? recent[i].SessionId, key, StringComparison.Ordinal) ? "[green]●[/]" : "[grey]○[/]";
                    AnsiConsole.MarkupLine($"  {mark} [bold]{i + 1}[/]. {Markup.Escape(name)}"
                                         + $" [grey]{recent[i].LastUpdateTime:MM-dd HH:mm} · {Markup.Escape(recent[i].SessionId)}[/]");
                }

                AnsiConsole.MarkupLine("[grey]输入序号恢复（当前会话的历史仍在，恢复的是那个会话的上下文）：[/]");
                var pick = pump.ReadLine(loop.Token);
                if (string.IsNullOrWhiteSpace(pick)) continue;

                if (!int.TryParse(pick.Trim(), out var index) || index < 1 || index > recent.Count)
                {
                    AnsiConsole.MarkupLine("[grey]序号无效，已取消。[/]");
                    continue;
                }

                var target = recent[index - 1];
                var targetKey = string.IsNullOrWhiteSpace(target.SessionDbKey) ? target.SessionId : target.SessionDbKey;

                try { hosted.Remove(key); } catch { /* 释放失败不影响切换 */ }
                key = targetKey;
                agent = CreateAgent();
                lastOutcome = null;
                AnsiConsole.MarkupLine($"[green]✓ 已切到会话[/] {Markup.Escape(target.DisplayName ?? targetKey)}"
                                     + $"[grey]（后续消息会带这个会话的历史）[/]");
                continue;
            }

            if (command is "/compact")
            {
                // 复用回合结束后的压缩预热入口：fire-and-forget，下次请求命中缓存。
                // 阈值没到时管线不会真压，所以话不能说满。
                var started = agent.CompactNow();
                AnsiConsole.MarkupLine(started
                    ? "[green]✓ 压缩已在后台开始[/][grey]（下一次请求会复用结果；未到阈值则不会真压）[/]"
                    : "[yellow]当前会话还没有可压缩的历史[/]");
                continue;
            }

            if (command is "/mcp" || command.StartsWith("/mcp ", StringComparison.Ordinal))
            {
                await HandleMcpCommandAsync(trimmed, storage, mcp, loop.Token);
                continue;
            }

            if (command is "/auto")
            {
                // ★ 2026-12-10：审批模式切换。只作用于审批层 —— 策略层判为 Prohibited 的工具
                //   根本走不到 broker，所以打开它不会放行禁止项。
                broker.AutoApprove = !broker.AutoApprove;
                AnsiConsole.MarkupLine(broker.AutoApprove
                    ? "[yellow]审批已切到自动[/] [grey]（工具不再逐个询问；策略禁止项仍会被拦）[/]"
                    : "[grey]审批已切回逐个询问[/]");
                if (broker.SessionAllowedCount > 0)
                    AnsiConsole.MarkupLine($"[grey]（本会话已放行 {broker.SessionAllowedCount} 个工具）[/]");
                if (broker.ProjectAllowedCount > 0)
                {
                    AnsiConsole.MarkupLine($"[grey]（本项目已放行 {broker.ProjectAllowedCount} 条规则）[/]");
                    foreach (var rule in broker.ProjectRules)
                    {
                        var scope = string.IsNullOrWhiteSpace(rule.Prefix) ? "整个工具" : $"仅 {rule.Prefix} 开头的命令";
                        AnsiConsole.MarkupLine($"  [grey]·[/] {Markup.Escape(rule.Tool)} [grey]（{Markup.Escape(scope)}）[/]");
                    }
                    AnsiConsole.MarkupLine("[grey]  清空：[/][bold]/auto clear[/]");
                }
                continue;
            }

            if (command is "/auto clear" or "/auto reset")
            {
                var cleared = broker.ClearProjectApprovals();
                AnsiConsole.MarkupLine(cleared > 0
                    ? $"[green]✓ 已清空 {cleared} 条项目白名单[/][grey]（.teststudio/approvals.json 已更新）[/]"
                    : "[grey]项目白名单本来就是空的。[/]");
                continue;
            }

            // ★ 2026-12-11：回复外观。放在 /think 之前，和它同属"渲染开关"。
            if (command is "/indent" || command.StartsWith("/indent ", StringComparison.Ordinal))
            {
                var arg = command.Length > 7 ? command[7..].Trim() : "";
                if (arg.Length == 0)
                {
                    AnsiConsole.MarkupLine($"[grey]当前缩进 {replyIndent} 空格。用法：[/][bold]/indent 2[/][grey]（0-8）[/]");
                }
                else if (int.TryParse(arg, out var n) && n is >= 0 and <= 8)
                {
                    replyIndent = n;
                    AnsiConsole.MarkupLine($"[green]✓ 回复缩进 {n} 空格[/]");
                }
                else AnsiConsole.MarkupLine("[yellow]缩进要 0-8 之间的整数[/]");
                continue;
            }

            if (command is "/color" || command.StartsWith("/color ", StringComparison.Ordinal))
            {
                var arg = command.Length > 6 ? command[6..].Trim() : "";
                if (arg.Length == 0)
                {
                    AnsiConsole.MarkupLine($"[grey]当前颜色 {(replyColor is null ? "默认" : replyColor)}。用法：[/][bold]/color #8A8A8A[/][grey] 或 [/][bold]/color off[/]");
                }
                else if (arg is "off" or "default" or "默认")
                {
                    replyColor = null;
                    AnsiConsole.MarkupLine("[green]✓ 回复颜色已恢复默认[/]");
                }
                else if (arg.StartsWith('#') && (arg.Length == 4 || arg.Length == 7))
                {
                    replyColor = arg;
                    AnsiConsole.MarkupLine($"[green]✓ 回复颜色 {arg}[/][grey]（代码块/列表标记的颜色不受影响）[/]");
                }
                else AnsiConsole.MarkupLine("[yellow]颜色要 #RGB 或 #RRGGBB；恢复默认用 /color off[/]");
                continue;
            }

            if (command is "/think" or "/verbose")
            {
                // ★ 2026-12-10：思考折叠开关（对齐 Claude Code：默认折叠存根，按需展开）。
                showThinking = !showThinking;
                if (showThinking && lastReasoning.Count > 0)
                {
                    // 切到"显示"时把上一轮折叠掉的思考补出来，否则用户按了却看不到东西
                    AnsiConsole.MarkupLine("[grey]╭─ 上一轮思考[/]");
                    foreach (var line in lastReasoning)
                        AnsiConsole.MarkupLine($"[grey]│ {Markup.Escape(line)}[/]");
                    lastReasoning.Clear();
                }
                AnsiConsole.MarkupLine(showThinking
                    ? "[grey]思考：实时显示（再输 /think 折叠）[/]"
                    : "[grey]思考：折叠（输 /think 展开）[/]");
                continue;
            }

            if (command is "/last" or "/o" || command.StartsWith("/last ", StringComparison.Ordinal))
            {
                var arg = command.StartsWith("/last ", StringComparison.Ordinal) ? command[6..].Trim() : "";
                ShowLastToolOutput(recentOutputs, arg);
                continue;
            }

            // ★ 2026-12-10：`!` 前缀 = 直接在本机 shell 跑，不经过模型（对齐 Claude Code 的 bash 模式）。
            //   看个 git status / dir 走模型要烧一轮 token + 一次审批 + 几秒等待，这里几十毫秒。
            //   `!!` 是转义：真想发以 ! 开头的文本时用（与 `//` 转义同理）。
            if (trimmed.StartsWith("!!", StringComparison.Ordinal))
            {
                trimmed = trimmed[1..];
            }
            else if (trimmed.StartsWith('!'))
            {
                await RunBangCommandAsync(trimmed[1..].Trim());
                continue;
            }

            // ★ 2026-12-10：未识别的 / 命令不再当普通消息发给模型。
            //   输错命令（如 /cst 想打 /cost）会被模型当成"用户需求"认真回答 —— 白烧一轮
            //   token 还答非所问。`//` 开头是转义：`//foo` 原样发 `/foo`（真想发以 / 开头的文本时用）。
            if (trimmed.StartsWith("//", StringComparison.Ordinal))
            {
                trimmed = trimmed[1..];   // 去掉一个 /，剩下的是正文
            }
            else if (trimmed.StartsWith('/'))
            {
                AnsiConsole.MarkupLine($"[yellow]未知命令 {Markup.Escape(trimmed)}[/]");
                AnsiConsole.MarkupLine("[grey]  /help 看可用命令；要发以 / 开头的普通消息，用 // 转义。[/]");
                continue;
            }

            // ★ 2026-12-10：一条用户消息 + 它后面排队的消息，组成一串连续回合。
            //   Claude Code 语义：生成期 Enter 只是排队，不打断；Esc 才中断并立即送出。
            var next = trimmed;
            while (!loop.IsCancellationRequested && next is not null)
            {
                var current = next;
                next = null;

                using var turn = CancellationTokenSource.CreateLinkedTokenSource(loop.Token);
                turnCts = turn;

                // 生成期：编辑器读到的行进 queue；Esc = 中断并立即送出排队内容。
                pump.RouteTo(line =>
                {
                    if (line is null) return false;               // EOF 交回正常流程
                    // ★ 命令不能当消息排队（否则 /exit 会发给模型）。生成期命令暂不支持，
                    //   提示用户回合结束后再输——比静默发给模型产生错误推理强。
                    if (line.TrimStart().StartsWith('/'))
                    {
                        AnsiConsole.MarkupLine(
                            "[grey]  ↳ 命令要等本轮结束再输入（生成期只排队普通消息）[/]");
                        return true;
                    }
                    if (!queue.Enqueue(line)) return true;
                    AnsiConsole.MarkupLine(
                        $"[grey]  ↳ 已排队（{queue.Count}）；Esc 立即发送[/]");
                    return true;
                });
                pump.OnEscape = () =>
                {
                    var pending = queue.DrainForInterrupt();
                    if (pending.Count > 0) next = pending[0];
                    if (pending.Count > 1)
                        for (var k = pending.Count - 1; k >= 1; k--)
                            requeue.Push(pending[k]);           // 倒序压栈，下面再倒出来
                    AnsiConsole.MarkupLine("[grey]（已中断，正在发送排队内容）[/]");
                    try { turn.Cancel(); } catch { }
                };

                try
                {
                    // 拖进终端的图片路径 + /img 显式附加的，一起发；发完就清
                    var images = new List<string>(pendingImages);
                    pendingImages.Clear();
                    foreach (var path in TuiImageAttachment.Detect(current))
                        if (!images.Contains(path, StringComparer.OrdinalIgnoreCase)) images.Add(path);
                    if (images.Count > 0)
                        AnsiConsole.MarkupLine($"[grey]（附 {images.Count} 张图：{Markup.Escape(string.Join(", ", images.Select(Path.GetFileName)))}）[/]");

                    // 底栏的度量信息（模型/工作区）每轮重取：/model、/ws 可能刚切过
                    // @路径 在这里展开（去掉 @ + 告知是路径），图片检测已经在上面做完
                    answerText.Clear();
                    await RunTurnAsync(agent, ExpandAtMentions(current), turn.Token, bar, o => lastOutcome = o, (name, detail) =>
                    {
                        if (string.IsNullOrWhiteSpace(detail)) return;
                        recentOutputs.Add((name, detail!));
                        if (recentOutputs.Count > 5) recentOutputs.RemoveAt(0);
                    }, images, showThinking, lastReasoning, answerText, replyIndent, replyColor);
                }
                catch (OperationCanceledException)
                {
                    if (loop.IsCancellationRequested) break;   // 第二次 Ctrl+C：退出
                    AnsiConsole.MarkupLine("[grey]（本轮已中止）[/]");
                }
                catch (Exception ex)
                {
                    AnsiConsole.MarkupLine($"[red]✘ {Markup.Escape(ex.Message)}[/]");
                }
                finally
                {
                    // ★ 2026-12-10：登记到会话索引，否则 /resume 与"自动继续"看不到 TUI 会话。
                    TouchSession(sessionStore, key, current);
                    turnCts = null;
                    pump.OnEscape = null;
                    pump.RouteTo(null);
                    // 队列模式下这一轮是任务：交回 review（手输的回合 pendingNumber=0，不动队列）
                    queueFeeder?.OnTurnFinished(answerText.ToString());
                }

                // 回合结束：把排队的消息接成本串的下一回合（Claude Code 语义）。
                if (next is null)
                {
                    var queued = queue.Drain();
                    if (queued.Count > 0)
                    {
                        AnsiConsole.MarkupLine($"[grey]（发送 {queued.Count} 条排队消息）[/]");
                        next = queued[0];
                        for (var k = queued.Count - 1; k >= 1; k--)
                            requeue.Push(queued[k]);
                    }
                }
                if (next is null && requeue.Count > 0) next = requeue.Pop();
            }
            requeue.Clear();
        }

        // ★ 退出前先停底栏并清行：空闲底栏用 `\r` 覆写（不带换行），
        //   直接打"再见"会粘成 `yzs · test · 上下文 15,578› 再见。`（实测）。
        //   Pause 同时把 _paused 置上，定时器不会再补画回来。
        bar.Pause();

        AnsiConsole.MarkupLine("[grey]再见。[/]");
        return 0;
        }
        finally
        {
            Console.CancelKeyPress -= onCancel;
        }
    }

    /// <summary>
    /// 终端里的"提问"通道（<c>AskUser</c> 工具）。未注入时该工具永远返回"未回答"，
    /// 模型只能瞎猜或把问题写进正文——两种都比"直接问一句"差。
    /// </summary>
    private static void InstallAskChannel(ConsoleInputPump pump)
    {
        Agent.Services.AgentFactory.DefaultAskPrompt ??= (prompt, timeoutSeconds, ct) =>
            Task.Run(() => AskInConsole(pump, prompt, timeoutSeconds, ct), CancellationToken.None);
    }

    private static AskUserReply? AskInConsole(
        ConsoleInputPump pump, AgentAskUserPrompt prompt, int timeoutSeconds, CancellationToken ct)
    {
        // 生成期插话路由会让编辑器把行进排队区；提问必须独占 stdin。
        pump.EnterExclusive();

        // 同审批：先让状态行停手，否则问题会被 120ms 一次的重绘擦掉
        TuiStatus.Active?.Pause();
        AnsiConsole.WriteLine();
        AnsiConsole.MarkupLine($"[yellow]? 需要你决定[/] {Markup.Escape(prompt.Question)}");

        if (prompt.Choices is { Count: > 0 })
        {
            for (var i = 0; i < prompt.Choices.Count; i++)
                AnsiConsole.MarkupLine($"  [grey]{i + 1}.[/] {Markup.Escape(prompt.Choices[i])}");
        }

        AnsiConsole.MarkupLine("[bold yellow]回答[/] [grey]（回车＝跳过）[/]");

        if (!pump.TryReadLine(TimeSpan.FromSeconds(Math.Max(1, timeoutSeconds)), ct, out var line)
            || line is null)
        {
            TuiStatus.Active?.Resume();
            pump.ExitExclusive();
            return AskUserReply.TimedOutReply;
        }

        TuiStatus.Active?.Resume();
        pump.ExitExclusive();

        var answer = line.Trim();
        // 空回车＝不回答（与桌面端点"取消"同义）：模型会按"基于现有信息继续"处理
        return answer.Length == 0 ? AskUserReply.TimedOutReply : new AskUserReply(answer, false);
    }

    /// <summary>会话 key：秒级时间戳 + 进程内序号（同秒两次启动不会撞车）。</summary>
    private static string NewSessionKey()
        => $"tui-{DateTime.Now:yyyyMMddHHmmss}-{Interlocked.Increment(ref _sessionSeq)}";

    /// <summary>
    /// 最近一次会话的历史键（<c>--continue</c> / 启动提示用）。没有会话或索引不可用时返回 null。
    /// <para>取法与 <c>/resume</c> 一致：优先 <c>SessionDbKey</c>，回落 <c>SessionId</c>。</para>
    /// </summary>
    private static string? ResolveLastSessionKey(Agent.Services.SessionStore? store)
    {
        try
        {
            var last = store?.GetAllSessions()?.FirstOrDefault();
            if (last is null) return null;
            return KeyOf(last);
        }
        catch { return null; }
    }

    /// <summary>
    /// 启动时会话选择（2026-12-10）：默认**自动继续最近会话**，多个近期会话才提示选择。
    /// <para>规则：24 小时内 0 个 → 新会话；1 个 → 自动继续；多个 → 列出来让用户选（回车 = 新会话）。
    /// 只列最近 5 个：终端里翻页比列表本身更麻烦。</para>
    /// </summary>
    private static string ResolveSessionOnStart(
        Agent.Services.SessionStore? store, ConsoleInputPump pump, CancellationToken ct)
    {
        var candidates = RecentSessions(store, TimeSpan.FromHours(24));
        if (candidates.Count == 0) return NewSessionKey();
        if (candidates.Count == 1)
        {
            var only = KeyOf(candidates[0]);
            AnsiConsole.MarkupLine($"[grey]继续上次会话 {Markup.Escape(only)}（[/][bold]/new[/][grey] 开新会话）[/]");
            return only;
        }

        AnsiConsole.WriteLine();
        AnsiConsole.MarkupLine("[grey]最近的会话（回车 = 开新会话）：[/]");
        for (var i = 0; i < candidates.Count; i++)
        {
            var s = candidates[i];
            var name = string.IsNullOrWhiteSpace(s.DisplayName) ? "(未命名)" : s.DisplayName;
            AnsiConsole.MarkupLine($"  [bold]{i + 1}[/]. {Markup.Escape(name)}"
                                 + $" [grey]{s.LastUpdateTime:MM-dd HH:mm} · {Markup.Escape(KeyOf(s))}[/]");
        }
        AnsiConsole.Markup("[grey]序号 > [/]");
        var pick = pump.ReadLine(ct);
        if (int.TryParse(pick?.Trim(), out var idx) && idx >= 1 && idx <= candidates.Count)
            return KeyOf(candidates[idx - 1]);
        return NewSessionKey();
    }

    /// <summary>最近 <paramref name="window"/> 内更新过的会话（最多 5 个，已按时间倒序）。</summary>
    private static List<Core.Models.SessionHeader> RecentSessions(
        Agent.Services.SessionStore? store, TimeSpan window)
    {
        try
        {
            var cutoff = DateTime.Now - window;
            return store?.GetAllSessions()?
                .Where(s => s.LastUpdateTime >= cutoff)
                .Take(5)
                .ToList() ?? [];
        }
        catch { return []; }
    }

    /// <summary>会话的历史键：优先 SessionDbKey，回落 SessionId（与 /resume 一致）。</summary>
    private static string KeyOf(Core.Models.SessionHeader s)
        => string.IsNullOrWhiteSpace(s.SessionDbKey) ? s.SessionId : s.SessionDbKey;

    /// <summary>
    /// 把当前 TUI 会话登记到 <c>sessions_index.json</c>（2026-12-10）。
    ///
    /// <para><b>为什么必须做</b>：<c>/resume</c> 与启动时的"自动继续"都读这个索引，而索引原先
    /// 只由桌面端（ChatPanel）维护 —— TUI 会话只写进 <c>chat_history.db</c>，索引里查不到，
    /// 于是"继续上次会话"永远退回新会话。这里每轮结束登记一次。</para>
    ///
    /// <para><b>不破坏已有条目</b>：标题只在首次设置；历史键优先保留原值（桌面端会话是哈希，
    /// 不能被 <c>tui-xxx</c> 覆盖）；<c>SessionStateJson</c> 原样带回（清空会让 /resume 恢复的会话丢状态）。</para>
    /// </summary>
    private static void TouchSession(Agent.Services.SessionStore? store, string key, string userText)
    {
        if (store is null) return;
        try
        {
            var existing = store.GetAllSessions().FirstOrDefault(s => s.SessionId == key);
            store.UpsertSession(new Core.Models.SessionHeader
            {
                SessionId = key,
                SessionDbKey = string.IsNullOrWhiteSpace(existing?.SessionDbKey) ? key : existing!.SessionDbKey,
                DisplayName = existing?.DisplayName is { Length: > 0 } d ? d : TitleOf(userText),
                SessionStateJson = existing?.SessionStateJson,
                LastUpdateTime = DateTime.Now,
            });
        }
        catch { /* 索引写失败不影响对话 */ }
    }

    /// <summary>会话标题：取首条用户消息的一行，最长 30 字。</summary>
    private static string TitleOf(string text)
    {
        var line = (text ?? "").Replace('\r', ' ').Replace('\n', ' ').Trim();
        if (line.Length == 0) return "(未命名)";
        return line.Length <= 30 ? line : line[..30] + "…";
    }

    /// <summary>
    /// 空闲底栏文本：<c>yzs · test · 上下文 15,578</c>。
    ///
    /// <para><b>为什么不带模式标记</b>：提示符已经带了（`⏵⏵`/`⏸`），它紧挨输入框、更直观；
    /// 回合中状态行也有"· 计划"。三处都写反而啰嗦。</para>
    ///
    /// <para><b>为什么上下文只给绝对值</b>：见 <c>RunTurnAsync</c> 里的说明 ——
    /// LastPromptTokens 含 system+tools，与只算历史的压缩触发点不同口径，相除是假警报。</para>
    /// </summary>
    private static string BuildIdleBar(IStorageService storage, IAgentService agent)
    {
        var parts = new List<string>();

        var model = storage.ConfigModel.LastModelName;
        if (!string.IsNullOrWhiteSpace(model)) parts.Add(model!);

        var ws = storage.ConfigModel.CurrentWorkspaceName;
        if (!string.IsNullOrWhiteSpace(ws)) parts.Add(ws!);

        long tokens;
        try { tokens = agent.LastPromptTokens; }
        catch { tokens = 0; }
        if (tokens > 0) parts.Add($"上下文 {tokens:N0}");

        return parts.Count == 0 ? "yy" : string.Join(" · ", parts);
    }

    /// <summary>跑一轮：流式渲染正文、灰字渲染推理、单行渲染工具调用。</summary>
    private static async Task RunTurnAsync(IAgentService agent, string text, CancellationToken ct, TuiStatus bar,
        Action<AgentRunOutcome?> onDone, Action<string, string?>? onToolOutput = null,
        IReadOnlyList<string>? images = null, bool showThinking = false, List<string>? reasoningSink = null,
        StringBuilder? answerSink = null, int replyIndent = 0, string? replyColor = null)
    {
        reasoningSink?.Clear();   // 每轮重新缓冲思考（供 /think 回看上一轮）
        var reasoningShown = false;
        var turnStartedAt = DateTime.UtcNow;

        // 会话级底栏：切到"转圈"形态（重置计时与工具计数，否则第二轮显示累计秒数）
        bar.BeginTurn();

        // ★ 2026-12-09（P3）：模型回的是 Markdown，直接 Console.Write 出去用户看到的是源码
        //   （`**粗体**`、`- 列表`、``` 围栏）。这里按行缓冲再渲染，代码块画左边框。
        var markdown = new TuiMarkdownStream(line =>
        {
            var text = replyIndent > 0 ? new string(' ', replyIndent) + line : line;
            bar.EmitMarkup(replyColor is null ? text : $"[{replyColor}]{text}[/]");
        });

        // ★ 2026-12-10：推理内容原来只用来切"思考中"阶段，文本全丢了。
        //   流式推理按行攒，凑够一行就吐（和正文同一条输出通道，顺序不会乱）。
        var reasoningBuf = new StringBuilder();
        var reasoningHeaderShown = false;

        void EmitReasoning(string text)
        {
            foreach (var raw in text.Replace("\r", "").Split('\n'))
            {
                var line = raw.Length > 200 ? raw[..200] + "…" : raw;
                if (line.Length == 0) continue;

                // ★ 2026-12-10：先缓冲（供 /think 回看），折叠时**不打印**——
                //   否则一轮长思考会把屏幕刷满。状态行的"思考中"仍然转，用户知道在跑。
                reasoningSink?.Add(line);
                if (!showThinking) continue;

                if (!reasoningHeaderShown)
                {
                    reasoningHeaderShown = true;
                    bar.EmitMarkup("[grey]╭─ 思考[/]");
                }
                bar.EmitMarkup($"[grey]│ {Markup.Escape(line)}[/]");
            }
        }

        AnsiConsole.WriteLine();

        try
        {
            await agent.SendStreamingAsync(
                text,
                onChunk: chunk =>
                {
                    bar.SetPhase("生成中");
                    // ★ 2026-12-11：流式路径的正文不进 AgentRunOutcome.Text（那里恒为 null），
                    //   要拿"这一轮说了什么"只能在这里攒。队列模式靠它填 review 的汇报。
                    answerSink?.Append(chunk);
                    markdown.Write(chunk);
                },
                toolApprovalMode: ToolApprovalMode.Default,
                ct: ct,
                imagePaths: images is { Count: > 0 } ? images : null,
                onReasoning: r =>
                {
                    if (!reasoningShown)
                    {
                        reasoningShown = true;
                        bar.SetPhase("思考中");
                    }
                    if (string.IsNullOrEmpty(r)) return;

                    reasoningBuf.Append(r);
                    var all = reasoningBuf.ToString();
                    var lastNl = all.LastIndexOf('\n');
                    if (lastNl < 0) return;                       // 半行留着等下一块

                    EmitReasoning(all[..lastNl]);
                    reasoningBuf.Clear();
                    reasoningBuf.Append(all[(lastNl + 1)..]);
                },
                onCompleted: o => onDone(o),
                onToolCall: trace =>
                {
                    // ★ 2026-12-09（P1）：**按阶段分两行**，不再每个回调各打一行。
                    //   旧实现忽略 trace.Phase ⇒ 每次工具调用打两行：Call 阶段带参数、
                    //   Result 阶段 ArgsSummary 为 null ⇒ 一行"→ 工具名"后面什么都没有，
                    //   看起来像"调了两次同一个工具"。
                    if (trace.Phase == AgentToolCallPhase.Call)
                    {
                        bar.ToolStarted(trace.CallId, trace.ToolName ?? "tool");
                        var args = Summarize(trace);
                        bar.EmitLine($"  ⏺ {trace.ToolName}{(args.Length > 0 ? $"({args})" : "")}");
                    }
                    else
                    {
                        var seconds = bar.ToolFinished(trace.CallId);
                        // 结果全文留一份，供 /last 回看（终端里工具输出只有一行摘要，看不到细节）
                        if (!string.IsNullOrWhiteSpace(trace.ResultDetail))
                            onToolOutput?.Invoke(trace.ToolName ?? "tool", trace.ResultDetail);
                        var mark = trace.IsError ? "✗" : "⎿";
                        var head = ResultHead(trace);
                        var cost = seconds is { } d ? $" · {d:0.0}s" : "";
                        // 多行结果给个"可展开"提示：否则用户不知道这行摘要后面还有东西
                        var fold = TuiToolOutput.FoldHint(trace.ResultDetail);
                        bar.EmitLine($"    {mark} {head}{cost}{fold}");
                    }
                });
        }
        finally
        {
            // ★ 收尾放在 finally：本轮被中止时也要把状态行清掉、把光标留在行首，
            //   否则下一轮提示符会粘在状态行后面。
            // 先把缓冲里剩的半行 / 未闭合围栏吐出去，再收状态行 —— 顺序反了会把最后一段吞掉
            if (reasoningBuf.Length > 0)
            {
                EmitReasoning(reasoningBuf.ToString());
                reasoningBuf.Clear();
            }
            markdown.Flush();
            bar.EndTurn();

            // ★ 2026-12-10：折叠模式下提示一句"思考可展开"——否则用户根本不知道
            //   刚才有思考内容（状态行会随回合结束被擦掉，提示是唯一线索）。
            if (!showThinking && reasoningSink is { Count: > 0 })
                AnsiConsole.MarkupLine($"[grey]（思考 {reasoningSink.Count} 行已折叠，输入 /think 查看）[/]");

            // ★ 2026-12-10（P4）：回合结束打一行小结当"footer"。
            //   原来只在重定向时打工具数，交互终端里看完就没了 —— 现在两边都有。
            //   ★ 同日再改：模型/工作区/上下文已经挪到**常驻底栏**（BuildIdleBar），
            //   这里只留"这一次跑了多久、调了几次工具"——那是历史，底栏是当前状态，不重复。
            var elapsed = DateTime.UtcNow - turnStartedAt;
            var parts = new List<string> { $"{elapsed.TotalSeconds:0.0}s" };
            if (bar.ToolCount > 0) parts.Add($"{bar.ToolCount} 次工具");

            AnsiConsole.MarkupLine($"[grey]· {string.Join(" · ", parts)}[/]");

            Console.WriteLine();
        }
    }

    /// <summary>结果那一行显示什么：退出码优先（执行类工具），否则取结果首行。</summary>
    private static string ResultHead(AgentToolCallTrace trace)
    {
        if (trace.ExitCode is { } code) return $"exit {code}";

        var summary = trace.ResultSummary;
        if (string.IsNullOrWhiteSpace(summary)) return trace.IsError ? "失败（无输出）" : "完成";

        var line = summary.Replace('\r', ' ').Split('\n')[0].Trim();
        if (line.Length == 0) return trace.IsError ? "失败（无输出）" : "完成";
        return line.Length <= 80 ? line : line[..80] + "…";
    }

    private static string Summarize(AgentToolCallTrace trace)
    {
        var args = trace.ArgsSummary;
        if (string.IsNullOrWhiteSpace(args)) return "";
        var oneLine = args.Replace('\r', ' ').Replace('\n', ' ').Trim();
        return oneLine.Length <= 100 ? oneLine : oneLine[..100] + "…";
    }

    /// <summary>读一行；EOF 或取消返回 null（交给外层退出）。多行用 <c>\</c> 结尾续行。</summary>
    private static string? ReadInput(ConsoleInputPump pump, CancellationToken ct, string prompt = "› ")
    {
        var sb = new StringBuilder();
        while (true)
        {
            // ★ 提示符由行编辑器绘制（它持有光标，能在同一行做编辑/历史/搜索）。
            //   这里再打一次就会出现两个 "›"。管道/CI 下没有编辑器，仍由这里补一个。
            if (Console.IsInputRedirected)
                AnsiConsole.Markup(sb.Length == 0 ? prompt : "[grey]…[/] ");

            var line = pump.ReadLine(ct);
            if (line is null) return sb.Length == 0 ? null : sb.ToString();

            if (line.EndsWith('\\'))
            {
                sb.AppendLine(line[..^1]);
                continue;
            }

            sb.Append(line);
            return sb.ToString();
        }
    }

    /// <summary>
    /// <c>/context</c>：按类别拆开的上下文占用（估算）+ **两个分母**的对照。
    ///
    /// <para><b>为什么是两个分母</b>：这是 Claude Code 文档点名的坑，也是 yy 现在的实际隐患。
    /// <c>contextCapacityTokens</c>（config，默认 960k）是"模型窗口"口径、**只用于展示**；
    /// 而压缩真正按 <c>HistoryTokenBudget × rotationTriggerPercent</c>（默认 8000 × 75% = 6000）
    /// 触发。两者能差上百倍 —— 只看前者会得到"才用了 2%，怎么突然被压缩了"。
    /// 所以这里两行都给，并明确"看进度请以距压缩那行为准"。</para>
    ///
    /// <para><b>与 Web 端同源</b>：都用 <see cref="Core.Services.ContextUsageEstimator"/>；
    /// 差别是 Web 拿不到浏览器历史（由前端 POST 文本上来），而 TUI 在宿主进程内，
    /// <c>LoadHistoryAsync</c> 能取到真的消息 —— 所以 messages 这类在这里更准。</para>
    /// </summary>
    private static async Task WriteContextUsageAsync(
        IAgentService agent, string sessionKey, ToolModel tool, IMcpService? mcp, IStorageService storage)
    {
        // ① 五类文本。拿不到的给空串（估算器会显示 0，而不是假装有值）。
        string systemText;
        try
        {
            // 与 ProjectInstructionsContextProvider 同一份发现+渲染逻辑（外层在前、内层在后），
            // 这样"系统提示词"这一类与模型真正收到的指令同源，不是另编一套。
            var appRoot = Path.Combine(AppContext.BaseDirectory, "TestStudio");
            var files = Agent.Services.ProjectInstructions.Discover(appRoot, storage.WorkspaceRoot);
            systemText = Agent.Services.ProjectInstructions.Render(files, 6000);
        }
        catch { systemText = ""; }

        var toolsText = string.Join("\n", tool.LastEnabledTools ?? new List<string>());

        var mcpText = "";
        try { mcpText = mcp is null ? "" : string.Join("\n", mcp.GetMcpTools().Select(t => t.Name)); }
        catch { /* MCP 没起来就当 0 */ }

        var skillsText = "";
        try { skillsText = string.Join("\n", storage.GetSkills().Select(s => $"{s.Name}\n{s.Description}")); }
        catch { }

        var messagesText = "";
        try
        {
            var history = await agent.LoadHistoryAsync(sessionKey);
            messagesText = string.Join("\n", history.Select(h => h.Content));
        }
        catch { /* 历史读不到就按 0（下面的"距压缩"会显示 0，用户能看出没接上） */ }

        // ② 分母一：展示容量（与 Web 端同一条夹取规则，避免两处口径不同）。
        //   注意 ContextCapacityTokens 是**非 nullable int**（Web 端写 `storage?.… ?? 960_000`
        //   是因为 storage 可空、`?.` 返回 int?），这里不能照抄那个 ??。
        var cap = storage.ConfigModel.ContextCapacityTokens;
        if (cap < 32_000 || cap > 2_000_000) cap = 960_000;

        var parts = new (string Key, string? Text)[]
        {
            ("system", systemText),
            ("tools", toolsText),
            ("messages", messagesText),
            ("mcp", mcpText),
            ("skills", skillsText),
        };
        var labels = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["system"] = "系统提示词",
            ["tools"] = "工具及子代理",
            ["messages"] = "对话消息",
            ["mcp"] = "连接器及 MCP",
            ["skills"] = "技能",
        };

        var snap = Core.Services.ContextUsageEstimator.Build(cap, parts, labels);

        var table = new Table().Border(TableBorder.Rounded).BorderColor(Color.Grey);
        table.AddColumn("类别");
        table.AddColumn(new TableColumn("[grey]tokens[/]").RightAligned());
        table.AddColumn(new TableColumn("[grey]占展示容量[/]").RightAligned());
        foreach (var item in snap.Items)
            table.AddRow(Markup.Escape(item.Label), $"{item.Tokens:N0}", $"{item.Ratio:P1}");
        table.AddRow("[bold]合计[/]", $"[bold]{snap.UsedTokens:N0}[/]", $"[bold]{snap.Ratio:P1}[/]");
        AnsiConsole.Write(table);

        // ③ 分母二：压缩真正看的那条线（与 VectorChatHistoryProvider 同一份解析）
        var (triggerTokens, historyBudget, triggerPercent) = ContextTriggerTokens(storage);
        var messageTokens = snap.Items.FirstOrDefault(i => i.Key == "messages")?.Tokens ?? 0;

        AnsiConsole.MarkupLine($"[grey]展示容量 [/]{cap:N0}[grey]（config 的 contextCapacityTokens，只用于显示）[/]");

        if (triggerTokens <= 0)
        {
            AnsiConsole.MarkupLine($"[grey]压缩：已关闭提前轮换，撞上历史预算 [/]{historyBudget:N0}"
                                 + "[grey] 才硬裁（旧行为）[/]");
        }
        else
        {
            var ratio = Math.Min(100.0, messageTokens * 100.0 / triggerTokens);
            var color = ratio >= 90 ? "red" : ratio >= 75 ? "yellow" : "green";
            AnsiConsole.MarkupLine($"[grey]距压缩 [/][{color} bold]{messageTokens:N0} / {triggerTokens:N0}"
                                 + $"（{ratio:0}%）[/][grey] —— 历史预算 {historyBudget:N0} × {triggerPercent}%[/]");
        }

        // ④ 两个分母差得多时说破：否则用户会以为"才 2% 怎么就压了"
        if (cap > triggerTokens * 10)
        {
            AnsiConsole.MarkupLine("[yellow]⚠ 两个分母差得很大[/][grey]："
                                 + $"{cap:N0} 是\"模型窗口\"口径（只用于显示），压缩按 {triggerTokens:N0} 触发。"
                                 + "看进度请以\"距压缩\"那行为准。[/]");
        }

        // ⑤ 解释"没聊几句就上万"：端点报的 input tokens 含系统提示词与工具 schema，
        //   这些**不进历史预算**，所以它们大不代表快压缩了。
        var lastPrompt = agent.LastPromptTokens;
        if (lastPrompt > 0)
            AnsiConsole.MarkupLine($"[grey]端点自报上次请求 [/]{lastPrompt:N0}[grey] tokens"
                                 + "（含系统提示词与工具 schema，这两项不进历史预算 —— "
                                 + "\"没聊几句就上万\"通常是它们，不是历史）[/]");

        AnsiConsole.MarkupLine("[grey]估算按字符折算（ASCII 4 字≈1 token，中文 1 字≈1 token），不是真实分词；"
                             + "工具类按名字估，实际 schema 更大。[/]");
        AnsiConsole.WriteLine();
    }

    private static void WriteStatus(string command, AgentRunOutcome? last)
    {
        var table = new Table().Border(TableBorder.Rounded).BorderColor(Color.Grey).HideHeaders();
        table.AddColumn(new TableColumn("[grey]项[/]"));
        table.AddColumn(new TableColumn("[grey]值[/]"));

        switch (command)
        {
            // /model 与 /context 已在命令分发里各自处理（/model 要能切、/context 要出
            // token 明细），这里的 /model 分支早已不可达，删掉避免"改了一处、另一处还是旧的"。
            case "/cost":
                table.AddRow("本轮工具调用", (last?.ToolCallCount ?? 0).ToString());
                table.AddRow("本轮状态", last is null ? "(尚未运行)" : Markup.Escape(last.Status.ToString()));
                table.AddRow("停止原因", last is null ? "-" : Markup.Escape(last.StopReason.ToString()));
                break;
        }

        AnsiConsole.Write(table);
        AnsiConsole.WriteLine();
    }

    /// <summary>
    /// <c>/img</c>：把图片附加到**下一条消息**。
    ///
    /// <para>两种用法：<c>/img 路径</c> 显式附加；<c>/img</c> 看当前待发清单。
    /// 另外把图片文件拖进终端（Windows Terminal 会把路径当文本贴进来）也会被自动识别，
    /// 所以多数时候不需要这个命令。</para>
    /// </summary>
    private static void HandleImageCommand(string input, List<string> pending)
    {
        var arg = input.Length > 4 ? input[4..].Trim().Trim('"', '\'') : "";

        if (arg.Length == 0)
        {
            if (pending.Count == 0)
                AnsiConsole.MarkupLine("[grey]还没有待发图片。用法：[/][bold]/img <图片路径>[/]"
                                     + "[grey]，或直接把图片文件拖进终端。[/]");
            else
                foreach (var path in pending)
                    AnsiConsole.MarkupLine($"[grey]待发：[/]{Markup.Escape(path)}");
            return;
        }

        if (!File.Exists(arg))
        {
            AnsiConsole.MarkupLine($"[red]✗ 找不到文件：[/]{Markup.Escape(arg)}");
            return;
        }

        if (!TuiImageAttachment.IsImagePath(arg))
        {
            AnsiConsole.MarkupLine($"[red]✗ 不是图片：[/]{Markup.Escape(arg)}"
                                 + "[grey]（支持 png/jpg/jpeg/gif/webp/bmp）[/]");
            return;
        }

        pending.Add(arg);
        AnsiConsole.MarkupLine($"[green]✓ 已附加[/] {Markup.Escape(Path.GetFileName(arg))}"
                             + $"[grey]（共 {pending.Count} 张，随下一条消息发出）[/]");
    }

    /// <summary>
    /// 打印最近一次（或第 n 近一次）工具输出的全文。
    ///
    /// <para><b>为什么需要</b>：回合里工具结果只有一行摘要（`⎿ 已加载：…`），
    /// 想看完整 stdout / 错误堆栈，原来只能去翻 <c>TestStudio\logs</c>。
    /// Claude Code 能展开工具输出，终端这边至少得有个回看入口。</para>
    /// </summary>
    /// <summary>
    /// <c>/mcp</c>：列状态，或启动/停止/重启某个 MCP 服务器。
    ///
    /// <para>只读操作不用二次确认；停止会断开连接（下次启动要重新握手），所以命令名写清楚。
    /// 冷启动可能几十秒（npx 首次拉包），先把这句话打出来，免得用户以为卡死。</para>
    /// </summary>
    private static async Task HandleMcpCommandAsync(
        string input, IStorageService storage, IMcpService? mcp, CancellationToken ct)
    {
        if (mcp is null)
        {
            AnsiConsole.MarkupLine("[grey]MCP 服务未注册，无法查看。[/]");
            return;
        }

        var arg = input.Length > 4 ? input[4..].Trim() : "";
        if (!TuiMcpCommand.TryParse(arg, out var cmd))
        {
            AnsiConsole.MarkupLine("[red]✗ 用法：[/][bold]/mcp[/][grey]（列表）·[/]"
                                 + "[bold]/mcp start|stop|restart <id 或名称>[/]");
            return;
        }

        var skills = storage.GetSkills()
            .Where(s => string.Equals(s.ImplementationType, "MCP", StringComparison.OrdinalIgnoreCase))
            .ToList();

        if (cmd.Action == "list")
        {
            AnsiConsole.MarkupLine($"[grey]MCP 服务器（总工具 {mcp.GetMcpTools().Count} 个，"
                                 + $"初始化：{(mcp.IsInitialized ? "完成" : "未完成")}）：[/]");
            if (skills.Count == 0)
                AnsiConsole.MarkupLine("  [grey]（未配置 MCP 技能）[/]");

            foreach (var s in skills)
            {
                var running = mcp.IsServerRunning(s.Id);
                var tools = mcp.GetToolsForServer(s.Id).Count;
                var mark = running ? "[green]●[/]" : "[grey]○[/]";
                AnsiConsole.MarkupLine($"  {mark} [bold]{Markup.Escape(s.Name)}[/] "
                                     + $"[grey]{Markup.Escape(s.Id)} · {tools} 个工具 · "
                                     + $"{(running ? "已连接" : "未连接")}[/]");
            }
            AnsiConsole.MarkupLine("[grey]操作：/mcp start|stop|restart <id 或名称>[/]");
            return;
        }

        var skill = skills.FirstOrDefault(s =>
            string.Equals(s.Id, cmd.Target, StringComparison.OrdinalIgnoreCase)
            || string.Equals(s.Name, cmd.Target, StringComparison.OrdinalIgnoreCase));
        if (skill is null)
        {
            AnsiConsole.MarkupLine($"[red]✗ 找不到 MCP 技能：[/]{Markup.Escape(cmd.Target)}");
            return;
        }

        try
        {
            if (cmd.Action is "stop" or "restart")
            {
                await mcp.StopServerAsync(skill.Id);
                AnsiConsole.MarkupLine($"[grey]已停止[/] {Markup.Escape(skill.Name)}");
            }
            if (cmd.Action is "start" or "restart")
            {
                AnsiConsole.MarkupLine($"[grey]正在连接[/] {Markup.Escape(skill.Name)}"
                                     + "[grey]（首次冷启动可能要几十秒）…[/]");
                await mcp.StartServerAsync(skill, ct);
                AnsiConsole.MarkupLine($"[green]✓ 已连接[/] {Markup.Escape(skill.Name)}"
                                     + $"[grey]（{mcp.GetToolsForServer(skill.Id).Count} 个工具）[/]");
            }
        }
        catch (OperationCanceledException) { AnsiConsole.MarkupLine("[grey]已取消。[/]"); }
        catch (Exception ex) { AnsiConsole.MarkupLine($"[red]✗ {Markup.Escape(ex.Message)}[/]"); }
    }

    /// <summary>
    /// 打印工具输出全文。<c>/last</c> 默认最近一次，<c>/last 2</c> 倒数第二次，
    /// <c>/last all</c> 全部（每份少显示一些行，避免刷屏）。
    /// </summary>
    private static void ShowLastToolOutput(List<(string Name, string Detail)> outputs, string arg = "")
    {
        if (!TuiToolOutput.TryParseSelection(arg, outputs.Count, out var index, out var all))
        {
            AnsiConsole.MarkupLine($"[red]✗ 序号无效[/][grey]（共 {outputs.Count} 次输出，用法：[/][bold]/last (n|all)[/][grey]）[/]");
            return;
        }

        if (outputs.Count == 0)
        {
            AnsiConsole.MarkupLine("[grey]本会话还没有工具输出。[/]");
            return;
        }

        var indices = all ? Enumerable.Range(0, outputs.Count).ToList()
                          : new List<int> { outputs.Count - 1 - index };
        var limit = all ? 40 : 80;

        foreach (var idx in indices)
        {
            var (name, detail) = outputs[idx];
            var lines = detail.Replace("\r", "").TrimEnd('\n').Split('\n');
            var ordinal = outputs.Count - idx;
            var label = ordinal == 1 ? "最近一次" : $"倒数第 {ordinal} 次";

            if (all) AnsiConsole.WriteLine();
            AnsiConsole.MarkupLine($"[grey]{label}工具输出：[/][bold]{Markup.Escape(name)}[/][grey]（共 {lines.Length} 行" +
                                   (lines.Length > limit ? $"，只显示前 {limit} 行" : "") + "）[/]");
            foreach (var line in lines.Take(limit))
                AnsiConsole.MarkupLine($"[grey]│[/] {Markup.Escape(line)}");

            if (lines.Length > limit)
                AnsiConsole.MarkupLine($"[grey]│ …（还有 {lines.Length - limit} 行，完整内容见 TestStudio\\logs）[/]");
        }
    }

    /// <summary>
    /// <c>/yy-api</c>：本机速查（对齐 Claude Code 的 <c>/claude-api</c>）。
    ///
    /// <para><b>与 yy-api skill 的分工</b>：skill 是给**模型**看的（按需加载、能解释细节）；
    /// 这个命令是给**人**看的，直接读内存实况打印，零 token、零等待。
    /// 两者内容同源但要各自维护 —— 改了模型/工具/权限的形态，两边都要跟。</para>
    /// </summary>
    private static void WriteApiReference(
        IStorageService storage, ToolModel tool, ConsoleApprovalBroker broker, IMcpService? mcp)
    {
        var dataRoot = Core.Services.DataRoot.Resolve();

        var table = new Table().Border(TableBorder.None).HideHeaders();
        table.AddColumn(new TableColumn("[grey]项[/]").NoWrap());
        table.AddColumn("值");

        var models = storage.ConfigModel.AiModels;
        var model = storage.ConfigModel.LastModelName;
        table.AddRow("模型", models.Count == 0
            ? "[red]没有可用模型[/]"
            : $"{Markup.Escape(model ?? "(未设置)")}"
              + $" [grey]（共 {models.Count} 个：{Markup.Escape(string.Join("、", models.Keys))}）[/]");

        // ★ 不报 workspaces 总数：本机 config 里有 1332 个（磁盘扫描残留的 WS_xxx），
        //   报出来既没意义又像 bug。要列表用 /ws。
        var ws = storage.ConfigModel.CurrentWorkspaceName;
        table.AddRow("工作区", $"{Markup.Escape(ws ?? "(未设置)")}"
            + " [grey]（/ws 查看与切换）[/]");

        var mcpTools = 0;
        try { mcpTools = mcp?.GetMcpTools().Count ?? 0; } catch { /* 没起来就是 0 */ }
        table.AddRow("工具", $"{tool.LastEnabledTools.Count} 个已挂载"
            + $" [grey]· MCP {mcpTools} 个工具 · 开关：MCP {(tool.IsMcpEnabled ? "开" : "关")}"
            + $" / 技能 {(tool.IsSkillsEnabled ? "开" : "关")}[/]");

        // 两个数口径不同，都报：GetSkills() 是内存里的注册表（含 MCP 服务器条目），
        // CountSkillDirs 数的是磁盘上的 SKILL.md。只报一个会和 /doctor 对不上。
        var skills = storage.GetSkills();
        var skillDirs = CountSkillDirs(Path.Combine(dataRoot, "skills"))
                      + CountSkillDirs(Path.Combine(Core.Services.DataRoot.InstallRoot, "DefaultSkills"));
        if (skills.Count == 0 && skillDirs == 0)
        {
            table.AddRow("技能", "[grey]（无）[/]");
        }
        else
        {
            var names = skills.Take(5).Select(s => s.Name).ToArray();
            var more = skills.Count > 5 ? "…" : "";
            table.AddRow("技能", $"{skills.Count} 个已注册 [grey]（含 MCP 条目；SKILL.md {skillDirs} 个）[/]"
                + (names.Length > 0
                    ? $"\n[grey]{Markup.Escape(string.Join("、", names))}{more}[/]"
                    : ""));
        }

        table.AddRow("命令", "[grey]25 个 · [/][bold]/help[/][grey] 全部 · [/][bold]/doctor[/]"
            + "[grey] 自检 · [/][bold]/context[/][grey] 上下文明细[/]");

        table.AddRow("配置", Markup.Escape(storage.AppConfig)
            + "\n[grey]aiModels · lastModelName · currentWorkspaceName · contextCapacityTokens[/]");

        table.AddRow("数据根", Markup.Escape(dataRoot)
            + "\n[grey]config.json · logs/ · Sessions/ · .teststudio/approvals.json[/]");

        var perm = broker.AutoApprove ? "[yellow]自动放行[/]" : "逐个询问";
        table.AddRow("权限", $"{perm} [grey]· 项目白名单 {broker.ProjectAllowedCount} 条[/]"
            + "\n[grey]审批四档：1 一次 / 2 本会话 / 3 本项目 / 4 拒绝 / 5 本项目仅某前缀[/]");

        AnsiConsole.Write(table);
        AnsiConsole.MarkupLine("[grey]本机速查（不调模型）。要解释细节可以让我加载 yy-api 技能。[/]");
        AnsiConsole.WriteLine();
    }

    /// <summary>
    /// <c>/doctor</c> 一键环境自检（2026-12-10，对齐 Claude Code 的 <c>/doctor</c>）。
    ///
    /// <para><b>为什么不直接让模型加载 doctor skill</b>：模型要先走一轮 LLM 才回答，而输
    /// <c>/doctor</c> 的场合往往是"起不来 / 没反应 / 报了奇怪的错"——这时候再花一轮 token
    /// 去问，既慢、又可能因为同一个问题失败（比如模型配置本身坏了）。这里做的是
    /// <b>纯本地只读检查</b>，不联网、不调模型，几十毫秒出结果。</para>
    ///
    /// <para><b>只读铁律</b>：不改配置、不删文件、不重启服务。发现问题只给"下一步怎么办"。</para>
    ///
    /// <para><b>与 skill 的关系</b>：判据同源（见 DefaultSkills/doctor/SKILL.md），但这里是
    /// 命令、走本地代码，能查 skill 查不到的东西（内存里的实际开关、已加载工具数、
    /// 审批白名单）；skill 适合"要模型解释/深挖"的场合。两者不互相替代。</para>
    /// </summary>
    private static void WriteDoctor(
        IStorageService storage, ToolModel tool, IMcpService? mcp, ConsoleApprovalBroker broker)
    {
        var dataRoot = Core.Services.DataRoot.Resolve();
        AnsiConsole.WriteLine();
        AnsiConsole.MarkupLine($"[grey]数据根 [/]{Markup.Escape(dataRoot)}");
        AnsiConsole.MarkupLine($"[grey]仓库根 [/]{Markup.Escape(Environment.CurrentDirectory)}");

        var table = new Table().Border(TableBorder.None).HideHeaders();
        table.AddColumn(new TableColumn("项").NoWrap());
        table.AddColumn(new TableColumn("状态").NoWrap());
        table.AddColumn(new TableColumn("说明"));

        var bad = 0;    // 硬问题（配置坏了，工具根本跑不起来）
        var warn = 0;   // 软问题（能跑，但可能不是你想要的状态）

        void Row(string name, int level, string detail)
        {
            // level: 0 正常 / 1 提醒 / 2 问题
            if (level == 2) bad++;
            else if (level == 1) warn++;
            var mark = level switch
            {
                2 => "[red]✗[/]",
                1 => "[yellow]⚠[/]",
                _ => "[green]✓[/]",
            };
            table.AddRow($"[bold]{Markup.Escape(name)}[/]", mark, Markup.Escape(detail));
        }

        // ① 模型：aiModels 非空，且 lastModelName 真能对上（对不上时工具会静默回落到第一个，
        //    表现为"我配的是 A，实际跑的是 B"）
        var models = storage.ConfigModel.AiModels;
        var currentModel = storage.ConfigModel.LastModelName;
        if (models.Count == 0)
        {
            Row("模型", 2, "aiModels 为空 —— 没有任何可用模型");
        }
        else if (string.IsNullOrWhiteSpace(currentModel) || !models.ContainsKey(currentModel))
        {
            Row("模型", 2,
                $"lastModelName={currentModel ?? "(空)"} 不在 aiModels 里"
                + $"（现有：{string.Join("、", models.Keys)}）");
        }
        else
        {
            Row("模型", 0, $"{currentModel} · 共 {models.Count} 个可选");
        }

        // ② 工作区：名字对不上时工具会退到数据根，用户的用例/文档"看不见"
        var ws = storage.ConfigModel.CurrentWorkspaceName;
        if (string.IsNullOrWhiteSpace(ws) || !storage.ConfigModel.Workspaces.ContainsKey(ws))
        {
            Row("工作区", 1,
                $"currentWorkspaceName={ws ?? "(空)"} 不在 workspaces 里 —— 工具会退到数据根");
        }
        else
        {
            var wsRoot = storage.WorkspaceRoot;
            Row("工作区", 0, Directory.Exists(wsRoot)
                ? $"{ws} · {wsRoot}"
                : $"{ws} · 目录还不存在（{wsRoot}）");
        }

        // ③ 工具：0 个工具 = 模型只能空谈（最常见的"说了一堆但什么都没做"）
        Row("工具", tool.LastEnabledTools.Count == 0 ? 2 : 0,
            tool.LastEnabledTools.Count == 0
                ? "一个工具都没挂载 —— 模型只能空谈，不会动手"
                : $"已挂载 {tool.LastEnabledTools.Count} 个 · MCP {(tool.IsMcpEnabled ? "开" : "关")}"
                  + $" · 技能 {(tool.IsSkillsEnabled ? "开" : "关")}");

        // ④ MCP：要分清"全部禁用"和"启用但没连上"——这两种的下一步完全不同。
        //   前者是用户主动关的（/mcp start 即可），后者才是语法错/超时/端点挂起。
        if (mcp is null)
        {
            Row("MCP", 1, "MCP 服务未注册（本次启动没装配）");
        }
        else
        {
            var mcpSkills = storage.GetSkills()
                .Where(s => string.Equals(s.ImplementationType, "MCP", StringComparison.OrdinalIgnoreCase))
                .ToList();
            var state = LoadMcpState(storage.AppDataRoot);
            // 与 McpService.InitializeAsync 同判据：状态文件为空 ⇒ 默认全启用；
            // 非空时未列出的 id 视为禁用（GetValueOrDefault 默认 false）。
            bool IsEnabled(string id) => state.Count == 0 || state.GetValueOrDefault(id, false);

            var enabled = mcpSkills.Count(s => IsEnabled(s.Id));
            var running = mcpSkills.Count(s => mcp.IsServerRunning(s.Id));
            var tools = mcp.GetMcpTools().Count;

            if (mcpSkills.Count == 0)
            {
                Row("MCP", 0, "没有配置 MCP 服务器");
            }
            else if (enabled == 0)
            {
                Row("MCP", 1, $"{mcpSkills.Count} 个服务器全部禁用（mcp_state.json）—— 用到时 /mcp start <id>");
            }
            else if (running == 0)
            {
                Row("MCP", 1,
                    $"启用 {enabled}/{mcpSkills.Count} 个，但一个都没连上 · {tools} 个工具"
                    + " —— 查 mcp.json 语法，或在日志里搜 McpService 看是否启动超时");
            }
            else
            {
                Row("MCP", 0,
                    $"{(mcp.IsInitialized ? "已初始化" : "未初始化")} · {running}/{mcpSkills.Count} 个已连接"
                    + $"（启用 {enabled}）· {tools} 个工具");
            }
        }

        // ⑤ 技能：用户级与内置同名时用户级覆盖，数量对不上先怀疑这里
        var userSkills = CountSkillDirs(Path.Combine(dataRoot, "skills"));
        var builtinSkills = CountSkillDirs(Path.Combine(Core.Services.DataRoot.InstallRoot, "DefaultSkills"));
        Row("技能", 0, $"用户级 {userSkills} 个 · 内置 {builtinSkills} 个"
                       + (userSkills > 0 ? "（同名时用户级覆盖内置）" : ""));

        // ⑥ 审批：自动放行是安全敏感项，单独提醒（策略层禁止项仍会被拦）
        var permDetail = broker.AutoApprove
            ? $"自动放行（不弹审批）· 项目白名单 {broker.ProjectAllowedCount} 条"
            : $"逐个询问 · 本会话放行 {broker.SessionAllowedCount} 个 · 项目白名单 {broker.ProjectAllowedCount} 条";
        if (broker.AutoApprove) permDetail += " —— 改回逐个询问输 /auto";
        else if (broker.ProjectAllowedCount > 0) permDetail += " —— 查看/清空输 /auto";
        Row("审批", broker.AutoApprove ? 1 : 0, permDetail);

        // ⑦ 回收站：编译产物被 safe-delete 钩子塞进来，过万后资源管理器清不动
        var (recycle, capped) = CountRecycleEntries();
        if (recycle < 0)
        {
            Row("回收站", 1, "读不到（非 Windows 或无权限），跳过");
        }
        else
        {
            var level = recycle >= 10000 ? 1 : 0;
            Row("回收站", level,
                capped ? "已超过 2 万条 —— 编译产物积压，建议跑 tools/clean-recyclebin/clean_recycle_bin.py"
                       : $"{recycle} 条" + (level == 1 ? " —— 建议清理（只删本仓库 bin/obj，不碰你的文件）" : ""));
        }

        // ⑧ 最近报错：只报最近 3 条，够定位就行（整份日志让人放弃）
        var errors = ReadRecentErrors(dataRoot, 3);
        if (errors.Count == 0)
        {
            Row("最近报错", 0, "今天的日志里没有 error / Exception");
        }
        else
        {
            Row("最近报错", 1, $"{errors.Count} 条（最近一条：{errors[0]}）");
            for (var i = 1; i < errors.Count; i++)
                table.AddRow("", "", $"[grey]{Markup.Escape(errors[i])}[/]");
        }

        AnsiConsole.Write(table);

        // 结论行：先给"要不要紧张"，细节在上面表格里
        if (bad > 0)
            AnsiConsole.MarkupLine($"[red]结论：有 {bad} 个问题会导致跑不起来[/]"
                                 + (warn > 0 ? $"[grey]，另有 {warn} 项提醒[/]" : ""));
        else if (warn > 0)
            AnsiConsole.MarkupLine($"[yellow]结论：能跑，有 {warn} 项建议看一眼[/]");
        else
            AnsiConsole.MarkupLine("[green]结论：一切正常[/]");

        AnsiConsole.MarkupLine("[grey]（只读检查，没有改动任何配置；要深挖可以让我加载 doctor 技能）[/]");
        AnsiConsole.WriteLine();
    }

    /// <summary>
    /// 读 <c>mcp_state.json</c>（服务器 id → 是否启用）。
    /// <para>读不到或解析失败返回空字典——空字典在 McpService 里等于"从未配置过，全启用"，
    /// 这里沿用同一语义，避免诊断结果与实际启动行为不一致。</para>
    /// </summary>
    private static Dictionary<string, bool> LoadMcpState(string appDataRoot)
    {
        var result = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        try
        {
            var path = Path.Combine(appDataRoot, "mcp_state.json");
            if (!File.Exists(path)) return result;

            using var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(path));
            foreach (var prop in doc.RootElement.EnumerateObject())
            {
                if (prop.Value.ValueKind == System.Text.Json.JsonValueKind.True) result[prop.Name] = true;
                else if (prop.Value.ValueKind == System.Text.Json.JsonValueKind.False) result[prop.Name] = false;
            }
        }
        catch { /* 坏文件按"未配置"处理，诊断本身不该抛 */ }
        return result;
    }

    /// <summary>数一个技能根下有多少个 SKILL.md（一层子目录一个技能）。目录不存在算 0。</summary>
    private static int CountSkillDirs(string root)
    {
        try
        {
            if (!Directory.Exists(root)) return 0;
            return Directory.EnumerateDirectories(root)
                .Count(d => File.Exists(Path.Combine(d, "SKILL.md")));
        }
        catch { return 0; }
    }

    /// <summary>
    /// 数回收站条目（<c>$I*</c> 元数据文件），**惰性枚举 + 上限**：
    /// 15 万条时全量枚举要好几秒，而诊断只需要"多不多"，到 2 万就够判断了。
    /// 返回 -1 表示读不到（非 Windows / 无权限），调用方按"跳过"处理。
    /// </summary>
    private static (int Count, bool Capped) CountRecycleEntries(int cap = 20000)
    {
        try
        {
            const string root = @"C:\$Recycle.Bin";
            if (!Directory.Exists(root)) return (-1, false);

            var n = 0;
            foreach (var dir in Directory.EnumerateDirectories(root))
            {
                try
                {
                    foreach (var _ in Directory.EnumerateFiles(dir, "$I*"))
                    {
                        if (++n >= cap) return (n, true);
                    }
                }
                catch { /* 单个 SID 目录无权限：跳过，不影响其它 */ }
            }
            return (n, false);
        }
        catch { return (-1, false); }
    }

    /// <summary>
    /// 读今天日志末尾的报错行（最多 <paramref name="take"/> 条，最新的在前）。
    /// 只读尾部 64KB：日志能到几十 MB，整份读进来既慢又没必要。
    /// </summary>
    private static List<string> ReadRecentErrors(string dataRoot, int take)
    {
        var result = new List<string>();
        try
        {
            var dir = Path.Combine(dataRoot, "logs");
            if (!Directory.Exists(dir)) return result;

            var file = Directory.GetFiles(dir, "agent-host-*.log")
                .OrderByDescending(f => f, StringComparer.OrdinalIgnoreCase)
                .FirstOrDefault();
            if (file is null) return result;

            var lines = TailLines(file, 400);
            for (var i = lines.Count - 1; i >= 0 && result.Count < take; i--)
            {
                var line = lines[i];
                if (line.Length == 0) continue;
                if (line.Contains("error", StringComparison.OrdinalIgnoreCase)
                    || line.Contains("Exception", StringComparison.Ordinal)
                    || line.Contains("失败", StringComparison.Ordinal))
                {
                    result.Add(line.Trim());
                }
            }
        }
        catch { /* 日志读不到不该让诊断失败 */ }
        return result;
    }

    /// <summary>读文件最后 <paramref name="maxLines"/> 行（只读尾部 64KB）。</summary>
    private static List<string> TailLines(string path, int maxLines)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        var take = (int)Math.Min(fs.Length, 64 * 1024);
        if (take <= 0) return new List<string>();

        fs.Seek(-take, SeekOrigin.End);
        var buf = new byte[take];
        var read = fs.Read(buf, 0, take);
        var text = Encoding.UTF8.GetString(buf, 0, read);

        var lines = text.Split('\n').Select(l => l.TrimEnd('\r')).Where(l => l.Length > 0).ToList();
        // 从尾部切 64KB 时第一行多半是被截断的半行，丢掉
        if (take < fs.Length && lines.Count > 0) lines.RemoveAt(0);
        return lines.Count > maxLines ? lines.Skip(lines.Count - maxLines).ToList() : lines;
    }

    /// <summary>
    /// 把消息里的 <c>@路径</c> 展开：去掉 @，并在末尾补一行"这些是文件路径"。
    ///
    /// <para><b>为什么只去掉 @ 而不塞文件内容</b>：塞内容会把大文件整段打进 prompt（几千行
    /// 的 cs 文件一次就是几万 token），而模型本来就能用 <c>ReadFile</c> 按需读、还能只读
    /// 需要的片段。所以这里只做"让路径可识别"，不做"替它读"。</para>
    ///
    /// <para><b>只处理真实存在的路径</b>：<c>@某人</c>、邮箱、代码里的 attribute 都不该被改写。
    /// 判断标准是 <see cref="File.Exists(string)"/> 或目录存在。</para>
    /// </summary>
    internal static string ExpandAtMentions(string text)
    {
        if (!text.Contains('@')) return text;

        var paths = new List<string>();
        var sb = new StringBuilder();
        for (var i = 0; i < text.Length; i++)
        {
            // 只认"行首或空白后的 @"，与补全的判据一致（否则邮箱会被拆开）
            if (text[i] != '@' || (i > 0 && !char.IsWhiteSpace(text[i - 1])))
            {
                sb.Append(text[i]);
                continue;
            }

            var end = i + 1;
            while (end < text.Length && !char.IsWhiteSpace(text[end])) end++;
            var candidate = text[(i + 1)..end];

            if (candidate.Length > 0 && (File.Exists(candidate) || Directory.Exists(candidate)))
            {
                paths.Add(candidate);
                sb.Append(candidate);
            }
            else
            {
                sb.Append('@');   // 不是真路径：原样保留
            }
            i = end - 1;
        }

        if (paths.Count == 0) return text;

        return sb + "\n\n（上面提到的是文件/目录路径：" + string.Join("、", paths)
             + "。需要内容时用 ReadFile 读，不要凭路径猜。）";
    }

    /// <summary>
    /// 提示符：<c>⏵⏵</c> = 审批自动放行，<c>⏸</c> = 计划模式（可同时出现）。
    ///
    /// <para><b>为什么放提示符</b>：Claude Code 有常驻 footer badge，TUI 是打印流没有固定栏；
    /// 而提示符**每轮都画**，是唯一"永远看得见"的位置。这两个模式都会改变工具的行为
    /// （自动放行 = 不再问你；计划模式 = 不许动手），藏起来等于让用户在不知情下放权。</para>
    /// </summary>
    private static string BuildPrompt(ConsoleApprovalBroker broker, string sessionKey)
    {
        var marks = "";
        if (broker.AutoApprove) marks += "⏵⏵ ";
        if (Core.Models.AgentPlanMode.IsActiveFor(sessionKey)) marks += "⏸ ";
        return marks.Length == 0 ? "› " : $"{marks}› ";
    }

    /// <summary>
    /// 当前模型的**压缩触发点**（token）。0 表示关闭了提前轮换（撞上历史预算才硬裁）。
    ///
    /// <para>与 <c>VectorChatHistoryProvider</c> 同一份解析（<see cref="AiModelLimits"/>），
    /// 所以"底栏/`/context` 显示的进度"和"真正什么时候压缩"是同一根线。</para>
    /// </summary>
    private static (long Trigger, int Budget, int Percent) ContextTriggerTokens(IStorageService storage)
    {
        var model = AiModelResolver.Resolve(
            storage.ConfigModel.AiModels, AiTaskType.Chat, storage.ConfigModel.LastModelName);
        var budget = AiModelLimits.HistoryTokenBudget(model);
        var percent = AiModelLimits.HistoryRotationTriggerPercent(model);
        if (percent >= AiModelLimits.HistoryRotationDisabled) return (0, budget, percent);
        return (Math.Max(1L, (long)(budget * (percent / 100.0))), budget, percent);
    }

    /// <summary>
    /// <c>!</c> 前缀：直接在本机 shell 执行，**不经过模型**（对齐 Claude Code 的 bash 模式）。
    ///
    /// <para><b>为什么值得单独做</b>：想看 <c>git status</c> / <c>dir</c> 这类一句话命令时，
    /// 走模型要烧一轮 token + 一次工具审批 + 几秒等待；这里直接跑，几十毫秒出结果。</para>
    ///
    /// <para><b>为什么不进对话历史</b>：要进历史就得再让模型读一遍（多一次调用），
    /// 等于把省下的 token 又花回去。想让它知道结果，把输出贴给它、或干脆让它自己跑。</para>
    ///
    /// <para><b>安全</b>：这是用户**主动敲的命令**，等同于在终端里直接输入，所以不弹审批；
    /// 但会先把实际命令行打出来（透明），避免"我以为是 A、其实跑了 B"。</para>
    ///
    /// <para><b>局限</b>：<c>RunShellCommand</c> 没有 CancellationToken 形参，Esc 中断不了
    /// 正在跑的 <c>!</c> 命令（只有 300s 超时兜底）。要支持中断得改工具签名，先不做。</para>
    /// </summary>
    private static async Task RunBangCommandAsync(string command)
    {
        if (command.Length == 0)
        {
            AnsiConsole.MarkupLine("[grey]用法：[/][bold]!<命令>[/][grey] 直接在本机 shell 执行（不经过模型）[/]");
            AnsiConsole.MarkupLine("[grey]例：[/][bold]!git status[/][grey] · [/][bold]!dir[/][grey] · [/]"
                                 + "[bold]!python --version[/]");
            return;
        }

        // 先打命令行：既透明，也方便回看"刚才那条为什么这么慢"
        AnsiConsole.MarkupLine($"[grey]$ {Markup.Escape(command)}[/]");

        var sw = System.Diagnostics.Stopwatch.StartNew();
        string output;
        try
        {
            // ★ 工作目录用**当前目录**：用户敲 `!ls` 期望看这里。
            //   不传的话 RunShellCommand 会退到 TestStudio 工作区（那是模型的默认地盘，不是用户的）。
            output = await Agent.Tools.BuiltinTools.RunShellCommand(
                command, Environment.CurrentDirectory, 300);
        }
        catch (Exception ex)
        {
            AnsiConsole.MarkupLine($"[red]✗ {Markup.Escape(ex.Message)}[/]");
            return;
        }
        sw.Stop();

        WriteShellOutput(output);

        AnsiConsole.MarkupLine($"[grey]· {sw.Elapsed.TotalSeconds:0.0}s · 未加入对话（不消耗 token）[/]");
        AnsiConsole.WriteLine();
    }

    /// <summary>
    /// 打印 shell 输出，超过 <paramref name="maxLines"/> 行就截断并说明还剩多少。
    /// <para>不截断的话一条 <c>!git log</c> 能把整屏对话顶掉，比看不到更烦。</para>
    /// </summary>
    private static void WriteShellOutput(string? output, int maxLines = 60)
    {
        if (string.IsNullOrWhiteSpace(output))
        {
            AnsiConsole.MarkupLine("[grey]（无输出）[/]");
            return;
        }

        var lines = output.Replace("\r\n", "\n").Split('\n');
        var shown = Math.Min(lines.Length, maxLines);
        for (var i = 0; i < shown; i++)
            AnsiConsole.WriteLine(lines[i]);

        if (lines.Length > maxLines)
            AnsiConsole.MarkupLine($"[grey]…（还有 {lines.Length - maxLines} 行未显示；"
                                 + "要看全的把输出重定向到文件，或让我用 run_shell 跑）[/]");
    }

    private static void WriteHelp()
    {
        var table = new Table().Border(TableBorder.None).HideHeaders();
        table.AddColumn("");
        table.AddColumn("");
        table.AddRow("[bold]/new[/]", "开新会话（清空上下文与历史）");
        table.AddRow("[bold]/model[/]", "列出模型；/model <名字> 当场切换（不退出、不改配置）");
        table.AddRow("[bold]/ws[/]", "列出工作区；/ws <名字> 当场切换（不退出、不改配置）");
        table.AddRow("[bold]/context[/]", "上下文占用按类别拆开（系统/工具/消息/MCP/技能）+ 距压缩进度");
        table.AddRow("[bold]/cost[/]", "本轮工具调用与结局");
        table.AddRow("[bold]/last[/]", "工具输出全文：/last (n|all)（终端里默认折叠成一行）");
        table.AddRow("[bold]/auto[/]", "切换审批模式；审批时 1 一次 / 2 本会话 / 3 本项目 / 4 拒绝 / 5 本项目仅某前缀；/auto clear 清空项目白名单");
        table.AddRow("[bold]/plan[/]", "切换计划模式（先出计划不动手；ExitPlanMode 走审批）");
        table.AddRow("[bold]/grill-me[/]", "苏格拉底需求锁定：/grill-me [主题] 拷问到六槽位锁定；status 进度 / off 退出 / skip 退出协议");
        table.AddRow("[bold]/review[/]", "零上下文评审：/review [目标] 起一轮（-r 指定评审者）；status 进度 / applied 改完了 / list 可用评审者 / off 退出");
        table.AddRow("[bold]/think[/]", "显示/折叠思考内容（默认折叠，回合结束提示行数）");
        table.AddRow("[bold]/img[/]", "附加图片到下一条消息（也可直接把图片拖进终端）");
        table.AddRow("[bold]/resume[/]", "列出最近 10 个会话并恢复其中一个");
        table.AddRow("[bold]/doctor[/]", "一键环境自检（模型/工作区/工具/MCP/技能/审批/回收站/报错，只读）");
        table.AddRow("[bold]/yy-api[/]", "本机速查：模型/工作区/工具/技能/配置路径/权限档位（只读、不调模型）");
        table.AddRow("[bold]/mcp[/]", "MCP 服务器状态：/mcp start|stop|restart <id|名称>");
        table.AddRow("[bold]/compact[/]", "后台压缩当前会话（未到阈值不会真压）");
        table.AddRow("[bold]/rewind[/]", "把本次会话改过的文件退回动手之前（需确认）");
        table.AddRow("[bold]/help[/]", "显示本帮助");
        table.AddRow("[bold]/exit[/]", "退出");
        table.AddRow("[bold]!<命令>[/]", "直接在本机 shell 跑，不经过模型（不花 token、不弹审批）");
        table.AddRow("[grey]!! 或 //[/]", "[grey]转义：发以 ! 或 / 开头的普通文本[/]");
        table.AddRow("[grey]Ctrl+C[/]", "[grey]中止本轮；3 秒内再按一次强制退出[/]");
        table.AddRow("[grey]生成时 Enter[/]", "[grey]排队消息（不打断）；轮次结束自动发送[/]");
        table.AddRow("[grey]生成时 Esc[/]", "[grey]中断本轮并立即发送排队消息[/]");
        table.AddRow("[grey]行尾 \\[/]", "[grey]续行（多行输入）[/]");
        table.AddRow("[grey]Ctrl+J[/]", "[grey]在输入中间换行（Enter 是提交）[/]");
        table.AddRow("[grey]Tab[/]", "[grey]补全 / 命令；@ 后补全文件路径[/]");
        table.AddRow("[grey]Ctrl+R[/]", "[grey]搜索历史输入[/]");
        table.AddRow("[grey]↑ ↓ ← →[/]", "[grey]历史 / 光标移动[/]");
        AnsiConsole.Write(table);
        AnsiConsole.WriteLine();
    }
}
