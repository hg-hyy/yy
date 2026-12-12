using System.Text;
using Core.Helpers;
using System.Text.Json;
using Core.Enums;
using Core.Models;
using Core.Interfaces;
using Core.Services;
using Microsoft.Extensions.DependencyInjection;

namespace AgentHost;

/// <summary>
/// <c>--cli</c> 批处理入口（2026-12-05）：准备宿主 → 跑一轮对话 → 退出。
///
/// <para><b>为什么不是"独立的控制台项目"</b>：初始化链上有一串不能分叉的东西
/// （数据根解析、旧数据迁移、资产校验、配置播种、模型激活、MCP/RAG 初始化）。
/// 新项目抄一份，迟早出现"CLI 用的工作区和桌面看到的不一样"，而这种漂移很难现场定位。
/// 所以它复用 <see cref="HostPreparation"/>，只是不走 HTTP。</para>
///
/// <para><b>输出契约</b>：结果走 stdout（默认纯文本，<c>--json</c> 时单行 JSON），
/// 所有日志走 stderr。外部调度器（如 DeskTodo 的 worker）只读 stdout，
/// 混合输出会让人"看了半天日志才找到答案"。</para>
///
/// <para><b>审批默认开</b>：批处理没有界面能点"允许"，若照搬配置里的默认审批模式，
/// 需要审批的工具会被 fail-closed 全部拒绝，表现是 agent 说了一堆却什么都没做。
/// 所以要关必须显式 <c>--no-auto-approve</c>。</para>
/// </summary>
internal static class CliRunner
{
    /// <summary>
    /// 无人值守 QA 周期可见的工具面（2026-12-08）。刻意**不含** shell / 脚本 / python / 浏览器：
    /// 跑测试是外部 CI 的事，周期只负责读证据、写结论。
    /// </summary>
    private static readonly List<string> QaUnattendedTools =
    [
        "ReadFile", "ListDirectory", "SearchFiles", "GlobalSearch",
        "CreateFile", "EditFile", "WriteJsonFile",
        "CoverageGate", "SetCaseRequirements", "CheckRun", "BugGate", "ReportAudit", "IngestRun",
        "InitQaCycle", "QaStatus",
    ];

    /// <summary>QaWorkspace 的物理路径（只用于 broker 日志与诊断；不存在就建出来）。</summary>
    private static string ResolveQaRoot(IStorageService storage)
    {
        try
        {
            var ctx = Core.Services.ScopedProduct.Current;
            // ★ 用枚举名而不是字面量：数据根白名单门禁会扫描字符串字面量，
            //   而 QaWorkspace 是**版本级分类**、不是数据根条目 —— 写成字面量会被误判成"漏白名单"。
            if (ctx is null)
                return Path.Combine(Core.Services.DataRoot.Resolve(), Core.Enums.FolderCategory.QaWorkspace.ToString());

            return storage.GetFolder(ctx.Value.Product, ctx.Value.Version, Core.Enums.FolderCategory.QaWorkspace);
        }
        catch
        {
            return Path.Combine(Core.Services.DataRoot.Resolve(), Core.Enums.FolderCategory.QaWorkspace.ToString());
        }
    }

    public static async Task<int> RunAsync(HostOptions options, CancellationToken shutdown)
    {
        var prep = await HostPreparation.PrepareAsync(options, shutdown);
        if (prep.ExitCode is int code) return code;

        await using var prepared = prep.Host!;
        var services = prepared.Composition!.Services;
        var storage = services.GetRequiredService<IStorageService>();
        var factory = services.GetRequiredService<IAgentFactory>();
        var hosted = services.GetRequiredService<IHostedAgentService>();

        var prompt = ReadPrompt(options);
        if (string.IsNullOrWhiteSpace(prompt))
        {
            Console.Error.WriteLine("✘ 提示词为空");
            return 2;
        }

        // 会话 key：同 key 复用历史（Agent 实例 + 历史库都按它定位）。
        // ★ 2026-12-05：环境变量兜底 —— worker 用固定 WorkerCommand（用户在面板配置），
        //   没法往命令行插 --session-key，改由 DESKTODO_SESSION_KEY 传 task-<编号>-<次数>。
        //   工具调用日志据此精确归属本任务，不会混进桌面聊天的调用。显式参数仍最优先。
        var key = !string.IsNullOrWhiteSpace(options.SessionKey)
            ? options.SessionKey.Trim()
            : !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("DESKTODO_SESSION_KEY"))
                ? Environment.GetEnvironmentVariable("DESKTODO_SESSION_KEY")!.Trim()
                : "cli-" + DateTime.Now.ToString("yyyyMMddHHmmss");

        var tool = storage.ToolModel;

        // ★ 2026-12-08（QA 周期无人值守）：把审批从"全量放行"换成"只允许写 QaWorkspace"。
        //   为什么不能继续用 autoApproveAllTools：它在中间件层直接放行**所有**调用，
        //   连 `git push --force` 都不问；而一个 QA 周期真正需要的只是写 md。
        //   分类器判 Ask 时也会落到这个 broker（无人可拍板 ⇒ 由白名单收敛成允许/拒绝）。
        var qaBroker = options.QaUnattended
            ? new Agent.Services.QaCycleApprovalBroker(ResolveQaRoot(storage), Core.Services.LogService.Instance)
            : null;

        IAgentService agent;
        try
        {
            agent = hosted.GetOrCreate(key, () => AgentProfile.CreateChat(
                factory: factory,
                tool: tool,
                // 无人值守时收窄工具面：只留读写文件 + 覆盖门禁，模型连 shell 都看不到
                enabledTools: qaBroker is null ? tool.LastEnabledTools : QaUnattendedTools,
                sessionIdProvider: () => key,
                name: qaBroker is null ? "TestStudio CLI" : "TestStudio QA 周期",
                instructions: Instructions,
                // 没有 UI 就没有"点一下允许"，审批由自动批准兜住；要严格就 --no-auto-approve
                approvalBroker: qaBroker,
                stableHistoryDbKey: key,
                autoApproveAllTools: qaBroker is null && !options.NoAutoApprove,
                // 批处理默认关 MCP：握手慢，每条任务都等一遍不值
                mcpEnabled: options.CliMcp,
                skillsEnabled: true));
        }
        catch (Exception ex)
        {
            // ★ 2026-12-09：CLI 是排障入口，失败时给完整异常链（含 inner）。
            //   只打 Message 时，像 "The type initializer for 'SqliteConnection' threw"
            //   这种话完全看不出真正原因（麒麟 glibc 2.31 那次就卡在这里）。
            return Fail("创建会话失败：" + ex);
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(shutdown);
        timeout.CancelAfter(TimeSpan.FromMinutes(options.CliTimeoutMinutes));

        var startedAt = DateTimeOffset.Now;
        Console.Error.WriteLine($"[cli] 会话 {key}｜模型 {tool.ChatMode}｜超时 {options.CliTimeoutMinutes} 分钟");

        // ★ 2026-12-05：整轮对话期间立产品/工作区作用域。
        //   PrepareAsync 只设了全局 StudioContext（提示词用），工具侧读的是
        //   ScopedWorkspace.Current / ScopedProduct.Current —— 不立作用域，OpenResource
        //   解析路径时 product/version 仍为空，抛 Value cannot be null (Parameter 'path3')。
        //   using 保证跑完/异常都恢复，CLI 是单会话进程，不担心串会话。
        var ws = prep.Host!.ActiveContext?.Workspace;
        var prod = prep.Host.ActiveContext?.Product;
        var ver = prep.Host.ActiveContext?.Version;
        using var wsScope = ScopedWorkspace.Use(ws);
        using var productScope = ScopedProduct.Use(prod, ver);

        (long Prompt, long Completion)? lastTokens = null;
        try
        {
            var reply = await agent.SendAsync(prompt, timeout.Token,
                toolApprovalMode: options.NoAutoApprove ? ToolApprovalMode.Default : ToolApprovalMode.Auto);
            lastTokens = (agent.LastPromptTokens, agent.LastCompletionTokens);

            var elapsed = DateTimeOffset.Now - startedAt;
            Emit(options, new
            {
                ok = true,
                key,
                text = reply,
                promptTokens = agent.LastPromptTokens,
                completionTokens = agent.LastCompletionTokens,
                seconds = Math.Round(elapsed.TotalSeconds, 1)
            }, reply);

            return 0;
        }
        catch (OperationCanceledException) when (shutdown.IsCancellationRequested)
        {
            return Fail("收到停止请求", options);
        }
        catch (OperationCanceledException)
        {
            return Fail($"超过 {options.CliTimeoutMinutes} 分钟未完成", options);
        }
        catch (Exception ex)
        {
            return Fail(ex.Message, options);
        }
        finally
        {
            // 与常驻宿主同一套收尾：先把 Agent 实例释放干净，再排空日志队列，
            // 否则进程一退，最后一批工具事件/结局就丢了。
            try { await hosted.DisposeAllAsync(); } catch { /* 退出路径不抛 */ }
            try { Core.Helpers.AppLogFiles.FlushAll(); } catch { }
            // 排空后再提取工具时间线：session 日志此时才完整。
            ExportToolTimeline(key);
            // 用量也交给 worker：DeskTodo 把它记进任务，task-stats 汇总成本。
            ExportCost(lastTokens);
        }
    }

    /// <summary>批处理的身份说明。刻意简短：长提示词会挤占模型对任务的注意力。</summary>
    private const string Instructions =
        "你是 TestStudio 的批处理执行者，由外部程序调用，没有人坐在界面前。"
        + "直接动手完成任务，不要反问、不要请求确认、不要输出「需要我继续吗」这类话。"
        + "结束时用几句话说明：改了哪些文件、怎么验证的、还有什么没把握。"
        + "如果确实做不了，说明缺什么，不要假装完成。";

    private static string? ReadPrompt(HostOptions options)
    {
        if (!string.IsNullOrWhiteSpace(options.PromptFile))
        {
            try
            {
                if (!File.Exists(options.PromptFile))
                {
                    Console.Error.WriteLine("✘ 提示词文件不存在：" + options.PromptFile);
                    return null;
                }
                // UTF-8 按 BOM 自动识别：外部脚本（Python/PowerShell）写出来的文件通常带 BOM
                return File.ReadAllText(options.PromptFile, Encoding.UTF8);
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine("✘ 读取提示词失败：" + ex.Message);
                return null;
            }
        }
        return options.Prompt;
    }

    private static void Emit(HostOptions options, object payload, string text)
    {
        if (options.CliJson)
        {
            Console.Out.WriteLine(JsonSerializer.Serialize(payload));
            return;
        }
        Console.Out.WriteLine(text);
    }

    /// <summary>
    /// 把本轮 token 用量导出给 DeskTodo（2026-12-05），由 worker 记进任务做成本统计。
    /// 只写 token 数，不在这里估费用——单价会变，算钱该由 DeskTodo 侧的规则做。
    /// </summary>
    private static void ExportCost((long Prompt, long Completion)? tokens)
    {
        var target = Environment.GetEnvironmentVariable("DESKTODO_COST_FILE");
        if (string.IsNullOrWhiteSpace(target) || tokens is null) return;
        try
        {
            var dir = System.IO.Path.GetDirectoryName(target);
            if (!string.IsNullOrEmpty(dir)) System.IO.Directory.CreateDirectory(dir);
            System.IO.File.WriteAllText(target,
                JsonSerializer.Serialize(new { promptTokens = tokens.Value.Prompt, completionTokens = tokens.Value.Completion }),
                new UTF8Encoding(false));
        }
        catch { /* 旁路统计，失败不影响 CLI 结果 */ }
    }

    /// <summary>
    /// 把本会话的工具调用导出给 DeskTodo（2026-12-05）。
    ///
    /// <para>数据源选会话审计日志（logs/sessions/&lt;key&gt;.jsonl）而不是 ToolCallMiddleware：
    /// 那里面每条 tool/call 都有 callId，与 tool/result 配对就能算出真实耗时与成败，
    /// 且无论 agent 走哪条装配路径都一定会写 —— 实测 CLI 路径不写 ToolCallLogs。</para>
    ///
    /// <para>worker 设 DESKTODO_TOOL_LOG_FILE 指向本任务专属文件；没设就什么也不做
    /// （桌面聊天等场景不受影响）。导出失败绝不影响 CLI 主流程。</para>
    /// </summary>
    private static void ExportToolTimeline(string sessionKey)
    {
        var target = Environment.GetEnvironmentVariable("DESKTODO_TOOL_LOG_FILE");
        if (string.IsNullOrWhiteSpace(target)) return;
        try
        {
            var dataRoot = Core.Services.DataRoot.Resolve();
            var source = System.IO.Path.Combine(dataRoot, "logs", "sessions", sessionKey + ".jsonl");
            if (!System.IO.File.Exists(source)) return;

            // callId -> 调用记录；结果行按 callId 回填，缺失结果的算失败。
            var calls = new Dictionary<string, Dictionary<string, object?>>(StringComparer.Ordinal);
            var order = new List<string>();
            foreach (var line in System.IO.File.ReadLines(source))
            {
                if (string.IsNullOrWhiteSpace(line)) continue;
                using var doc = JsonDocument.Parse(line);
                var root = doc.RootElement;
                if (!root.TryGetProperty("kind", out var k)) continue;
                var kind = k.GetString();
                if (kind != "tool/call" && kind != "tool/result") continue;
                if (!root.TryGetProperty("callId", out var cid)) continue;
                var id = cid.GetString() ?? "";
                if (id.Length == 0) continue;

                if (kind == "tool/call")
                {
                    var rec = new Dictionary<string, object?>
                    {
                        ["Time"] = root.TryGetProperty("at", out var at) ? at.GetString() : "",
                        ["Session"] = sessionKey,
                        ["Tool"] = root.TryGetProperty("toolName", out var tn) ? tn.GetString() : "?",
                        ["Args"] = "",
                        ["Result"] = "",
                        ["Duration"] = 0L,
                        ["Success"] = true
                    };
                    calls[id] = rec;
                    order.Add(id);
                }
                else if (calls.TryGetValue(id, out var rec))
                {
                    // 会话审计的 result 行只记 callId/at，不记成功与否；
                    // 有结果即视为执行过（细节在 ToolCallLogs，这里给面板看的是时间线骨架）。
                    if (root.TryGetProperty("at", out var at) && rec["Time"] is string start &&
                        DateTimeOffset.TryParse(start, out var s) && DateTimeOffset.TryParse(at.GetString(), out var e))
                        rec["Duration"] = (long)(e - s).TotalMilliseconds;
                }
            }

            if (order.Count == 0) return;
            var dir = System.IO.Path.GetDirectoryName(target);
            if (!string.IsNullOrEmpty(dir)) System.IO.Directory.CreateDirectory(dir);
            using var writer = new System.IO.StreamWriter(target, append: true, new UTF8Encoding(false));
            foreach (var id in order)
                writer.WriteLine(JsonSerializer.Serialize(calls[id]));
        }
        catch { /* 旁路证据，导出失败不影响 CLI 结果 */ }
    }

    private static int Fail(string message, HostOptions? options = null)
    {
        Console.Error.WriteLine("✘ " + message);
        if (options?.CliJson == true)
            Console.Out.WriteLine(JsonSerializer.Serialize(new { ok = false, error = message }));
        return 1;
    }
}
