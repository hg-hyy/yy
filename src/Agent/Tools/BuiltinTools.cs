using Core.Helpers;
using Agent.Interfaces;
using Agent.Providers;
using Agent.Services;
using Core.Enums;
using Core.Events;
using Core.Interfaces;
using Core.Models;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using Newtonsoft.Json;
using Core.Services;
using System.ComponentModel;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Tools.Services;

namespace Agent.Tools;


public static class BuiltinTools
{
    private static ITaskSchedulerService _scheduler;

    /// <summary>默认上下文（桌面/后台），由 <see cref="Init"/> 注入。</summary>
    private static IStudioInterface? _defaultAppContext;

    /// <summary>
    /// 当前会话的上下文（2026-11-21）：优先 AsyncLocal 作用域（Web 多会话），否则默认。
    ///
    /// <para>★ 故意做成**同名属性**而不是字段：26 处 <c>_appContext.Xxx</c> 读取一行都不用改，
    /// 而赋值只剩 <see cref="Init"/> 里那唯一一处（改成写 <c>_defaultAppContext</c>）。
    /// 这样"会话隔离"这件事只有一个入口，不会出现"某处还在往静态字段里写"。</para>
    /// </summary>
    private static IStudioInterface? _appContext
        => Core.Services.ScopedAppContext.Current ?? _defaultAppContext;
    private static IRegionManager _regionManager;
    private static IEventAggregator _ea;
    private static IStorageService _storage;
    private static TestBridgeProvider _bridge;
    private static IMcpService? _mcpService { get;  set; }

    // 增加一个委托,指向 TerminalViewModel 的 RunCommandForAgentAsync  app中初始化
    /// <summary>终端执行:command + 超时秒数(2026-11-17 起带超时,长命令不再被 60s 硬切).</summary>
    public static Func<string, int, Task<string>> TerminalRunner { get; set; }

    // MindModule 脑图模块注入:(title, markdown) => 结果说明   在 app 中初始化
    public static Func<string, string, Task<string>>? TestMindGenerator { get; set; }


    public static readonly string[] AllCategoryNames =
    Enum.GetValues<FolderCategory>()
        // ★ 2026-12-02：Tasks 不是资源分类，是**任务账**（落盘在数据根 logs/tasks，
        //   由 TaskTools 维护、资源树只读列示）。列进来会让模型往
        //   `<版本>/Tasks` 里写文件 —— 那个目录树里不列，写了也看不见。
        .Where(c => c != FolderCategory.Tasks)
        .Select(c => c.ToString())
        .OrderBy(s => s)
        .ToArray();

    public static void Init(
        IStudioInterface studioInterface,
        ITaskSchedulerService taskSchedulerService,
        TestBridgeProvider agentBridge,
        IStorageService storage,
        IMcpService mcpService,
        IEventAggregator ea,
        IRegionManager rm)
    {
        _defaultAppContext = studioInterface;
        _regionManager = rm;
        _ea = ea;
        _storage = storage;
        _bridge = agentBridge;
        _mcpService = mcpService;
        _scheduler = taskSchedulerService;

        // ★ 2026-10-20:截图查看器处理器——发布 ShowImageEvent,由 UI 层
        //   (App 订阅,打开 WebView2 图片查看弹窗)在应用内展示,不跳出外部程序.
        ScreenshotViewerHandler = path =>
        {
            Core.Helpers.AgentDebugLog.Write("ShotViewer", $"handler 被调用, path={path}, _ea={(_ea == null ? "null" : "有")}");
            if (_ea == null)
            {
                LogService.Instance.AddLog("BuiltinTools", "截图查看：_ea 未注入，事件发不出去", "error");
                return;
            }
            try
            {
                _ea.GetEvent<Core.Events.ShowImageEvent>().Publish(path);
                Core.Helpers.AgentDebugLog.Write("ShotViewer", "ShowImageEvent 已发布（无异常）");
            }
            catch (Exception ex)
            {
                Core.Helpers.AgentDebugLog.Write("ShotViewer", $"Publish 抛异常: {ex.GetType().Name}: {ex.Message}");
                throw;
            }
            LogService.Instance.AddLog("BuiltinTools", $"截图查看：ShowImageEvent 已发布 → {path}", "step");
        };
    }

    // ── 内联 Skill
    public static AgentInlineSkill BuildInlineSkill() =>
        new AgentInlineSkill(

            name: "unit-converter",
            description: "Convert between common units (miles/km, pounds/kg). " +
                         "Use when asked to convert units.", instructions: """
            Use this skill when the user asks to convert between units.

            1. Review the conversion-table resource to find the factor for the requested conversion.
            2. Check the conversion-policy resource for rounding and formatting rules.
            3. Use the convert script, passing the value and factor from the table.
            """)
        .AddResource("conversion-table", """
            # Conversion Tables
            Formula: **result = value × factor**
            | From       | To         | Factor   |
            |------------|------------|----------|
            | miles      | kilometers | 1.60934  |
            | kilometers | miles      | 0.621371 |
            | pounds     | kilograms  | 0.453592 |
            | kilograms  | pounds     | 2.20462  |
            """)
        .AddResource("conversion-policy", () =>
            $"Decimal places: 4 | Always show original and converted values | Generated: {DateTime.UtcNow:O}")
        .AddScript("convert", (double value, double factor) =>
        {
            double result = Math.Round(value * factor, 4);
            return JsonConvert.SerializeObject(new { value, factor, result });
        });


    [Description("获取可用的工具列表")]
    public static string GetActiveToolsList()
    {
        // 从上下文获取当前 Agent 实际加载的工具名单.
        // ★ _appContext 兜底:Init 未执行(工厂初始化失败被 finally 伪装成就绪的历史路径)
        //   时旧实现直接 NRE,把"工具清单"查询变成一次崩溃.null 上下文按"无扩展工具"处理.
        if (_appContext == null)
        {
            return "工具上下文尚未初始化，当前仅具备基础对话能力，未加载任何扩展工具。";
        }

        // ★★★ 2026-11-19：**优先回答"这一轮真的挂了什么"**。
        //
        //   旧实现只读"面板勾选清单"（EnabledTools），而真实挂载还受意图路由、任务级回收、
        //   LRU 上限、以及"白名单之外直接 Add"的那批（FindTools/RequestTools/DropTools、
        //   浏览器协同 9 个、扫描器 4 个）影响 —— 三者对不上时，模型照清单去调
        //   一个本轮没挂的工具，拿回的是"不存在"这种误导。
        //   作为工具被调用时拿得到 ambient 上下文，这里直接读它；作为 /tools 命令
        //   （没有 ambient）再退回勾选清单。
        var ambient = FunctionInvokingChatClient.CurrentContext?.Options?.Tools;
        if (ambient is { Count: > 0 })
        {
            var mounted = ambient.OfType<AIFunction>()
                .OrderBy(f => f.Name, StringComparer.OrdinalIgnoreCase)
                .ToList();

            var text = new StringBuilder();
            text.AppendLine($"本轮实际挂载 {mounted.Count} 个工具：");
            foreach (var f in mounted)
            {
                var desc = f.Description ?? "";
                int cut = desc.IndexOfAny(['。', '.']);
                if (cut > 10) desc = desc[..cut];
                if (desc.Length > 40) desc = desc[..40] + "…";
                text.AppendLine(desc.Length > 0 ? $"- `{f.Name}`：{desc}" : $"- `{f.Name}`");
            }
            // ★ 保留旧实现最有价值的那一段：**"存在但没启用" ≠ "不存在"**。
            //   模型答"没有这个功能"的多数事故，根因都是设了没勾（池里根本没构建）。
            // ★ 2026-11-21：基准要用**本轮实际挂载**的工具名，而不是面板勾选。
            //   会话作用域上下文（Web）没有勾选清单（EnabledTools 为空），拿它当基准会算出
            //   "106 个工具存在但没启用"——而它们其实都挂着。有 ambient 时它就是权威。
            var notMounted = DeclaredButNotEnabled(mounted.Select(f => f.Name).ToList(), max: int.MaxValue);
            if (notMounted.Count > 0)
            {
                var shown = notMounted.Take(12).ToList();
                text.AppendLine($"\n另有 {notMounted.Count} 个工具**存在但本轮没挂载**："
                              + string.Join("、", shown)
                              + (notMounted.Count > shown.Count ? " 等" : "")
                              + "。需要时用 `RequestTools` 加载（桌面端也可在右侧「工具」面板勾选）"
                              + "——不要说「没有这个功能」。");
            }

            text.AppendLine("\n要找**还能用什么**：`FindTools(关键词)`；加载：`RequestTools(名字)`；"
                          + "卸载：`DropTools(名字)`。");
            return text.ToString();
        }

        var activeNames = _appContext.EnabledTools;

        if (activeNames == null || !activeNames.Any())
        {
            return "当前仅具备基础对话能力，未加载任何扩展工具。";
        }

        var sb = new StringBuilder();
        sb.AppendLine("当前可用的工具清单");
        sb.AppendLine($"(共开启 {activeNames.Count} 个工具)\n");

        // 定义要扫描的类
        var types = new[] {
        typeof(BuiltinTools),
        typeof(ChatAgentOrchestrationTools),
        typeof(GenerationTools),
        typeof(PlaywrightTools),
        //typeof(AppContextSelectionTools),
        //typeof(SecurityScanAgentTools),
        //typeof(HostMaintenanceTools)
    };

        var disabled = new List<(string Name, string Desc)>();
        var seenDisabled = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var type in types)
        {
            var methods = type.GetMethods(BindingFlags.Public | BindingFlags.Static | BindingFlags.Instance);

            // 过滤出:1. 带有描述  2. 存在于当前 activeNames 名单中
            var all = methods
                .Select(m => new
                {
                    Name = m.Name,
                    Desc = m.GetCustomAttribute<DescriptionAttribute>()?.Description
                })
                .Where(x => x.Desc != null)
                .ToList();

            var toolsInType = all.Where(x => activeNames.Contains(x.Name)).ToList();

            // ★★★ 2026-11-17:**存在但没启用**的工具单独收集.
            //
            //   事故:用户让它"生成测试方案",而 GenerateTestPlan 因为面板没勾选根本没进池.
            //   模型先 RequestTools(拿到的是"没有匹配到类别"这种误导性回答),得出
            //   "没有这个功能",直接回复用户.实际上工具就在那里,只是没开.
            //   只有把"未启用"和"不存在"分开摆出来,模型才有机会说对话(请用户去勾选).
            foreach (var x in all)
                if (!activeNames.Contains(x.Name) && seenDisabled.Add(x.Name))
                    disabled.Add((x.Name, x.Desc!));

            if (toolsInType.Any())
            {
                // 简单翻译一下分类名
                string catName = type.Name switch
                {
                    "BuiltinAgentTools" => "系统内置",
                    "PlaywrightTools" => "网页自动化",
                    "GenerationTools" => "测试资源生成",
                    "SecurityScanAgentTools" => "安全工具",
                    "HostMaintenanceTools" => "主机运维",
                    "AppContextSelectionTools" => "资源选择",
                    "ChatAgentOrchestrationTools" => "桥接工具",
                    _ => type.Name
                };
                sb.AppendLine($"**【{catName}】**");
                foreach (var t in toolsInType) sb.AppendLine($"- `{t.Name}`: {t.Desc}");
                sb.AppendLine();
            }
        }

        if (disabled.Count > 0)
        {
            sb.AppendLine("**【存在但未启用】**（这些工具在本产品里，但当前没有勾选 ⇒ 本轮不可用）");
            sb.AppendLine("需要时**请让用户在右侧「工具」面板勾选**，不要在回答里说「没有这个功能」。");
            foreach (var (name, desc) in disabled.Take(40))
            {
                var brief = desc.Length <= 48 ? desc : desc[..48] + "…";
                sb.AppendLine($"- `{name}`: {brief}");
            }
            if (disabled.Count > 40) sb.AppendLine($"- …另有 {disabled.Count - 40} 个（同类，未逐条列出）");
            sb.AppendLine();
        }

        return sb.ToString();
    }

    /// <summary>
    /// 文档检索委托(2026-11-05).RAG 就绪后由 AgentFactory 注入;null = 未启用文档库.
    /// 用委托而不是把检索逻辑塞进工具:向量库,rerank,阈值都在 AgentFactory 手里,
    /// 工具层只负责"把问题转发过去,把结果排版回来".
    /// </summary>
    public static Func<string, int, CancellationToken, Task<string>>? DocSearchHandler { get; set; }

    [Description("检索本地文档库（Docs 目录下的测试方案/报告/规范等）。自动注入的上下文只覆盖最相关的几段，" +
                 "当你需要换关键词再查、或想确认某份文档里到底怎么写的，用这个工具主动检索一次。")]
    public static async Task<string> SearchDocs(
        [Description("检索词。用名词短语比整句效果好，例如「稳定性测试时长」「安全漏洞阈值」")] string query,
        [Description("返回条数，1-8，默认 5")] int topK = 5)
    {
        var handler = DocSearchHandler;
        if (handler == null) return "文档库未启用（RAG 未初始化或未配置 embedding 服务）。";
        if (string.IsNullOrWhiteSpace(query)) return "检索词为空，未检索。";

        return await handler(query, Math.Clamp(topK, 1, 8), CancellationToken.None);
    }

    [Description("获取当前系统的准确时间，用于计算定时任务的触发点。")]
    public static string GetCurrentDateTime() => DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss");

    /// <summary>
    /// 生成式 UI：把结构化结果渲染成一张卡片（2026-12-01）。
    ///
    /// <para><b>为什么要这个工具</b>：用例结果、覆盖矩阵、执行统计这类内容，模型只能输出
    /// 大段文本或 Markdown 表格，前端没法做折叠/高亮/跳转。给一个**受限的声明式卡片**
    /// 出口，比让模型生成 HTML 安全得多（可校验、可拒绝、渲染位可缺省）。</para>
    ///
    /// <para><b>没有渲染位时</b>（桌面/控制台/非流式请求）：不假装成功，退回 Markdown 文本，
    /// 用户照样能看到内容。</para>
    /// </summary>
    [Description("把结构化结果渲染成一张卡片展示给用户（表格/清单/指标/时间线）。"
                 + "适合用例结果、覆盖矩阵、执行统计这类适合可视化而不是大段文字的内容。"
                 + "kind 取 table / checklist / metrics / timeline / markdown；dataJson 是该形态的数据。")]
    public static string RenderUiCard(
        [Description("卡片形态：table（表格）、checklist（勾选清单）、metrics（指标）、timeline（时间线）、markdown（富文本）")] string kind,
        [Description("卡片标题，例如「登录模块用例执行结果」")] string title,
        [Description("数据 JSON。table:{\"columns\":[\"名称\",\"状态\"],\"rows\":[[\"登录\",\"通过\"]]}；"
                     + "checklist:{\"items\":[{\"text\":\"…\",\"done\":true}]}；"
                     + "metrics:{\"items\":[{\"label\":\"通过率\",\"value\":\"92%\"}]}；"
                     + "timeline:{\"items\":[{\"time\":\"10:20\",\"text\":\"…\"}]}；"
                     + "markdown:{\"text\":\"## 标题\\n正文\"}")] string dataJson)
    {
        string shape = (kind ?? "").Trim().ToLowerInvariant();
        string[] allowed = ["table", "checklist", "metrics", "timeline", "markdown"];
        if (!allowed.Contains(shape))
            return $"错误：kind 只能是 {string.Join(" / ", allowed)}，当前是 [{kind}]。";

        string payload = (dataJson ?? "").Trim();
        if (payload.Length == 0)
            return "错误：dataJson 不能为空。";

        // 必须能解析：前端按形态取字段，坏 JSON 会让整张卡片白屏。
        try { using var _ = JsonDocument.Parse(payload); }
        catch (Exception ex) { return $"错误：dataJson 不是合法 JSON（{ex.Message}）。"; }

        var card = new UiCard(shape, (title ?? "").Trim(), payload);
        if (ScopedUiCard.HasSink)
        {
            ScopedUiCard.Emit(card);
            return $"已渲染卡片「{card.Title}」（{shape}）。不要再把同样的内容用文字重复一遍。";
        }

        // 没有渲染位：退回文本，别让内容凭空消失。
        return $"当前界面不支持卡片，已改为文本展示：\n\n**{card.Title}**\n\n```json\n{payload}\n```";
    }


    [Description("预约一个未来的自动化任务。适用于定时运行测试、定时生成报告等。" +
                 "传 intervalMinutes 即为**重复任务**（如每 1440 分钟 = 每天同一时刻），执行完自动排下一次。")]
    public static string ScheduleTask(
        [Description("任务名称，例如：每日回归测试")] string name,
        [Description("首次执行时间，格式为 yyyy-MM-dd HH:mm:ss")] string timeStr,
        [Description("执行的具体工具名，如：RunSelectedTestCases, RunPerformanceTest, GenerateReport")] string toolName,
        [Description("工具所需的参数（JSON字符串），例如：{\"caseNames\":\"登录测试\"}")] string argsJson,
        [Description("重复间隔（分钟）。0=单次（默认）；1440=每天；60=每小时。执行完按「上次计划时间+间隔」排下一次，关机错过的点会跳过不补跑")] int intervalMinutes = 0)
    {
        if (!DateTime.TryParse(timeStr, out var time))
            return "错误：时间格式不正确。";

        if (time <= DateTime.Now)
            return "错误：任务时间必须是未来时间。";

        if (intervalMinutes < 0)
            return "错误：重复间隔不能为负（0 表示单次）。";

        object args = string.IsNullOrEmpty(argsJson) ? new() : JsonConvert.DeserializeObject(argsJson);
        string id = _scheduler.AddTask(name, time, toolName, args, intervalMinutes);

        return intervalMinutes > 0
            ? $"成功：重复任务 [{name}] 已预约。ID: {id}, 首跑: {timeStr}, 之后每 {intervalMinutes} 分钟。届时系统将自动调用 {toolName}。"
            : $"成功：任务 [{name}] 已预约。ID: {id}, 时间: {timeStr}。届时系统将自动调用 {toolName}。";
    }

    [Description("查看所有待执行或已完成的定时任务列表。")]
    public static string ListScheduledTasks()
    {
        var tasks = _scheduler.GetTasks();
        if (!tasks.Any()) return "当前没有任何定时任务。";

        var sb = new StringBuilder("### 定时任务列表\n");
        foreach (var t in tasks)
        {
            string repeat = t.IsRepeating ? $"（每 {t.IntervalMinutes} 分钟重复）" : "";
            string last = t.LastStatus.HasValue ? $"，上次 {t.LastStatus}" : "";
            // ★ 2026-12-08（A2'）：报告类产物落在 TestReports/<runId>，这里给出锚点
            string run = string.IsNullOrWhiteSpace(t.LastRunId) ? "" : $"，上次产物: TestReports/{t.LastRunId}";
            sb.AppendLine($"- **{t.Name}**{repeat} | 下次: {t.ScheduledTime:G} | 状态: {t.Status}{last}{run} | 工具: {t.ToolName}");
        }
        return sb.ToString();
    }

    [Description("取消尚未执行的定时任务。")]
    public static string CancelScheduledTask([Description("任务ID")] string taskId)
    {
        bool success = _scheduler.CancelTask(taskId);
        return success ? "任务已成功取消。" : "未找到该任务或任务已在执行中。";
    }


    [Description("查询当前所在页面（返回中文页面名与内部导航名）。")]
    public static string GetCurrentView()
    {
        if (_appContext == null) return "当前页面: 未知（工具上下文未初始化）";
        return $"当前页面: {StudioViewCatalog.DescribeCurrentView(_appContext.CurrentView)}";
    }


    [Description("切换左侧导航到指定页面。页面名支持中文/英文/简称，也接受内部导航名。返回结果会告诉你是否真的切过去了。")]
    public static string SwitchView(
        [Description("目标页面。可用：资源管理器 / 功能测试 / 代码生成 / 安全测试 / 稳定性测试 / 性能测试 / 主机运维 / SOS文档 / 电气设计 / 思维导图 / 源代码管理（也接受 Explorer、TestRunView、GitControlView 这类内部名）")] string viewName)
    {
        // ★ 2026-10-31:改用 StudioViewCatalog 统一解析 + 校验.
        //
        // 旧实现是本地 switch 映射 7 个别名,剩下 4 个页面(SOS/电气设计/思维导图/源代码管理)
        // 原样透传 —— 而 OnAiNavigateCommand 里根本没有这几个分支,全部落到 else 回首页.
        // 更糟的是 "stability" 被映射到 NodeExporterView,这个视图**在整个产品里不存在**
        // (只有 MonitorView),于是 RequestNavigate 静默失败,CurrentView 却被写成
        // "NodeExporterView" 这个幽灵值 —— agent 之后一直以为自己站在稳定性页.
        //
        // 现在:解析不出来就明确告诉模型可用清单(而不是假装切成功),
        //       并且不再自己写 CurrentView —— 由导航处理器在**真正落地后**写,避免"写早了/写错了".
        if (!StudioViewCatalog.TryResolve(viewName, out var view))
        {
            return $"切换失败：无法识别页面 [{viewName}]。可用页面：\n{StudioViewCatalog.BuildMenuText()}";
        }

        _ea.GetEvent<AiNavigationEvent>().Publish(view.Key);
        return $"已请求切换到 {view.Describe()}。";
    }


    [Description("立即停止自动化测试任务")]
    public static async Task<string> StopTestExecution(
        [Description("停止测试的具体原因")] string reason,
        CancellationToken ct = default)
    {
        // ★★★ 2026-11-29(P1-9)：无本地桥（独立宿主/服务）时，**通过远程通道停**，而不是直接
        //   报"通信桥梁未初始化"就放弃——那时任务其实已转交给桌面产品在跑，放弃＝停不掉、
        //   资源长期占用、用户以为"已停止但仍在执行"。
        if (_bridge == null)
        {
            if (Core.Interfaces.RemoteExec.Current is { } remote)
            {
                try
                {
                    var stopReq = new Core.Models.RemoteExecRequest(
                        Guid.NewGuid().ToString("N")[..10], "stop", null, true, 0);
                    var resp = await remote.SendAsync(stopReq, ct).ConfigureAwait(false);
                    return resp.Ok
                        ? $"已通过「{remote.Name}」发送停止指令。原因：{reason}。{resp.Message}"
                        : $"停止未能送达「{remote.Name}」：{resp.Message}";
                }
                catch (Exception ex)
                {
                    return $"停止失败（远程通道异常）：{ex.Message}";
                }
            }
            return "错误：通信桥梁未初始化（本进程既无本地执行桥，也无远程执行后端）。";
        }

        // 1. 检查状态
        if (!_bridge.IsExecutionRunning)
        {
            return "当前并没有正在运行的测试任务，无需停止。";
        }

        try
        {
            // 2. 发送全局中止指令给 AgentBridge (这会影响正在执行的 foreach 循环)
            await _bridge.SendCommandAsync(new BridgeCommand
            {
                Type = BridgeCommandType.AbortAll,
                Payload = reason
            });

            // 3. 发布全局停止事件 (触发 TestRunViewModel 中的 OnStop 逻辑)
            // 这会触发 _cts.Cancel() 从而停止 Playwright 的底层操作
            _ea.GetEvent<StopEvent>().Publish();

            // 4. 强制同步状态
            _bridge.IsExecutionRunning = false;

            // 5. 反馈给 UI
            _bridge.ReportStatus($"🛑 AI 已发出全局中止指令: {reason}");

            return $"成功：已发送停止指令。原因：{reason}。系统正在尝试安全退出...";
        }
        catch (Exception ex)
        {
            return $"中止失败：{ex.Message}";
        }
    }


    [Description("查询测试执行状态（进度问答就用它）：运行中精确到**当前用例 / 第几步 / 在做什么 / 已完成几条**，"
                 + "以及是否停在等人放行；跑完给出通过/失败统计与失败用例明细。")]
    public static string GetExecutionStatus()
    {
        // ★ 2026-11-22：没有本地执行器 ⇒ 进度在桌面产品那边
        if ((_bridge is null || !_bridge.HasExecutor) && Core.Interfaces.RemoteExec.Current is { } remoteStatus)
        {
            try
            {
                var req = new Core.Models.RemoteExecRequest(Guid.NewGuid().ToString("N")[..10], "status", null, true, 10);
                var resp = remoteStatus.SendAsync(req, CancellationToken.None).GetAwaiter().GetResult();
                return resp.Ok ? resp.Message : $"查询状态失败：{resp.Message}";
            }
            catch (Exception ex)
            {
                return $"查询状态失败：{ex.Message}";
            }
        }

        if (_bridge == null) return "测试引擎未连接，无法查询状态。";

        if (_bridge.IsExecutionRunning)
        {
            var runningFor = _bridge.RunningFor;
            var progress = _bridge.RunningProgress;
            var snap = _bridge.CurrentStepSnapshot;

            // ★★ 2026-11-19：**进度要答到"第几步、在做什么"**。
            //   用户问"进度如何"，只回"已跑 45 秒 / 3 of 14"等于什么都没说 ——
            //   他要的是"执行到 OV-01 的第三步：切换页签"，和我们自己看日志时的读法一致。
            var sb = new System.Text.StringBuilder("运行中：");

            string item = _bridge.CurrentItem ?? "";
            if (item.Length > 0) sb.Append($"用例「{item}」");

            if (snap is not null)
            {
                string expected = Core.Models.TestCase.HasMeaningfulExpectation(snap.ExpectedResult)
                    ? snap.ExpectedResult
                    : "（未声明）";
                sb.Append($"第 {snap.StepNumber} 步 {snap.StepAction}（预期：{expected}）");
            }
            else if (item.Length == 0)
            {
                sb.Append("正在准备（登录/扫描菜单）");
            }

            if (progress is { } p && p.Total > 0)
                sb.Append($"，已完成 {p.Completed}/{p.Total} 条");

            if (runningFor is { } t)
                sb.Append($"，已跑 {t.TotalSeconds:F0} 秒");

            // 阻塞与否是"进度正常吗"的唯一可信判据（还没跑完就没有通过/失败可报）
            sb.Append(_bridge.IsWaitingForHuman
                ? "。**当前停在等人处理**（放行/重试/跳过/中止），不是卡死。"
                : "。目前没有停在等待点，进度正常；跑完才有通过/失败结论，等它结束再查即可。");

            sb.Append("**不要重复发起同一批**。");
            return sb.ToString();
        }

        // ★ 2026-11-15:以前这里只回"空闲",模型问"结果如何"永远没有答案.
        //   ★ 加"最近一次"前缀:快照会跨产品/版本存活,不加限定模型会把它当成刚刚的结果.
        return _bridge.LastRun is { } last
            ? "最近一次——" + last.Describe()
            : "空闲（本次会话还没有执行过测试）。";
    }


    [Description("获取当前项目中所有可用的测试用例列表")]
    public static string GetAvailableTestCases()
    {
        // 获取当前加载到内存或磁盘的用例
        var cases = _storage.GetTestCases();
        if (!cases.Any())
        {
            // ★ 2026-11-22：空列表必须说清"查的是哪个位置" —— 过去只回"当前没有可用的测试用例"，
            //   而最常见的原因是**当前产品/版本指错了**（Web 会话跨工作区残留），
            //   磁盘上明明有文件却查成空，且不抛异常，看起来像"没生成"。
            var ws = _storage.CurrentWorkspace?.Name;
            var product = _storage.CurrentActiveProductName;
            var version = Core.Services.ScopedProduct.Current?.Version;
            return $"当前没有可用的测试用例。\n"
                   + $"查找位置：工作区[{ws ?? "未选"}] / 产品[{product ?? "未选"}] / 版本[{version ?? "未选"}]\n"
                   + "可能原因：① 还没生成过用例；② 上面这组产品/版本选错了（用例按「产品/版本」目录存放）。"
                   + "先确认这组值是不是你要的，再决定是生成还是切换。";
        }

        var list = cases.Select(c => $"- {c.Name} (包含 {c.TestCaseItemList.Count} 条数据)");
        return "可用测试用例列表：\n" + string.Join("\n", list);
    }


    [Description("按名称选中并执行测试用例。**会等本次执行结束（默认最多 90 秒，可调）**，返回通过/失败统计与失败用例名（含失败步骤/期望/实际）；" +
                 "若超时则返回「仍在运行」，稍后用 GetExecutionStatus 再查。不要重复启动同一批用例。")]
    public static async Task<string> RunSelectedTestCases(
        [Description("用例名称：可写多个，用逗号分隔（会合并成一个队列连续跑完）；留空或写 * 表示全部用例集")] string caseNames,
        [Description("是否无人值守：失败直接判红并继续，不弹人工面板。默认 true；人就在旁边边调边看时设 false")] bool unattended = true,
        [Description("等待本次执行结束的秒数，默认 90（可调 10~1800）。长套件可调大；超时不算失败，之后用 GetExecutionStatus 查")] int waitSeconds = 90,
        CancellationToken ct = default)
    {
        // ★★★ 2026-11-29(P1-9)：贯穿取消令牌。SSE 断开 / 用户停止时，等待必须能被打断；
        //   远程协同也一样（本方法把 ct 传到 RunOnRemoteAsync，后者再传给 SendAsync）。

        // ★ 2026-11-22（协同执行）：本进程没有执行器（独立宿主/服务）⇒ 转给开着的桌面产品。
        //   判据是桥接有没有订阅者：产品里 TestRunViewModel 构造时订阅，宿主里没有。
        //   不转的话命令发出去没人接 —— 表现是"已下发但状态不动，90 秒后超时"，看不出是架构问题。
        if ((_bridge is null || !_bridge.HasExecutor) && Core.Interfaces.RemoteExec.Current is { } remote)
            return await RunOnRemoteAsync(remote, caseNames, unattended, waitSeconds, ct).ConfigureAwait(false);

        if (_bridge != null && _bridge.IsExecutionRunning)
        {
            // ★ 2026-11-21：把"谁在跑"说出来。多人用时"引擎正在运行中"完全没法排查 ——
            //   模型会以为是自己的上一次调用没结束，于是反复重试。
            var holder = Core.Services.ResourceArbiter.Default.WhoHolds("test-exec");
            return holder is null
                ? "引擎正在运行中，请等它结束或用 StopTestExecution 停止；不要重复启动。"
                : $"{holder.Describe()}。请等它结束（或让对方 StopTestExecution）后再试；不要重复启动。";
        }

        // 确保 names 是以逗号分隔的字符串,而不是 List 对象的 ToString()
        string formattedNames = string.IsNullOrWhiteSpace(caseNames) ? "" : caseNames.Trim();

        // ★ 2026-11-19：一个产品通常拆成多个用例文件。过去这里只能点名一个（界面侧也
        //   只 FirstOrDefault），于是"5 个文件跑一遍"必须人工点 5 次。
        //   现在：留空 / * / 全部 / all ⇒ 连续运行全部用例集；多个名字 ⇒ 合并成一个队列。
        bool runAll = formattedNames.Length == 0
                      || formattedNames is "*" or "all" or "ALL"
                      || formattedNames.Contains("全部", StringComparison.Ordinal);

        // 格式化为:TestExecution|AutoRun=Pick&CaseName=登录测试[&Unattended=1]
        // ★ 2026-11-18(L2 第 3 项):单条执行过去一律进交互模式(失败先等 ChatAgent 再等人工面板),
        //   于是"夜里只回归一条"这种最常见的任务反而会停住.这里显式声明,交给 TestExecPolicy 判定.
        var payload = runAll
            ? "TestRunView|AutoRun=Suite"
            : $"TestRunView|AutoRun=Pick&CaseName={formattedNames}";
        if (unattended) payload += "&Unattended=1";
        _ea.GetEvent<AiNavigationEvent>().Publish(payload);

        if (_bridge == null)
            return $"已指令系统切换并准备执行用例: {(runAll ? "全部用例集" : formattedNames)}（无法获取执行结果：测试桥接未连接）";

        // ① 先等引擎真的起来(最多 10 秒).不等这一下的话,用例没匹配上会让我们干等 90 秒.
        var startDeadline = DateTime.UtcNow.AddSeconds(10);
        while (!_bridge.IsExecutionRunning && DateTime.UtcNow < startDeadline)
            await Task.Delay(200).ConfigureAwait(false);

        if (!_bridge.IsExecutionRunning)
            return $"已下发执行指令，但 10 秒内没检测到引擎启动「{(runAll ? "全部用例集" : formattedNames)}」："
                   + "可能没有匹配到用例，或界面被阻塞。请核对用例名与当前产品/版本；"
                   + "确认后再试，不要盲目重复发指令。";

        // ② 等这一轮结束(默认 90 秒,可调).超时返回"仍在运行 + 进度"的快照,不抛异常.
        //   ★ 这不是"死等":等待本身是事件驱动的(完成即唤醒),waitSeconds 只是"这一轮对话愿意等多久".
        //     超时的语义是"还没跑完",不是"失败了"——所以文案必须让模型去查状态而不是重发.
        var wait = TimeSpan.FromSeconds(Math.Clamp(waitSeconds, 10, 1800));
        var summary = await _bridge.WaitForRunAsync(wait, ct).ConfigureAwait(false);
        return summary.Describe();
    }

    /// <summary>
    /// 协同执行（2026-11-22）：本进程没有执行器时，把这一轮转给桌面产品跑。
    ///
    /// <para>返回里必须写清三件事：**谁执行的**、**结果**、**没跑完该怎么办**
    /// （查状态而不是重发）。过去这条链没人接时的表现是"已下发，90 秒后超时"，
    /// 模型只会以为是自己重试得不够。</para>
    /// </summary>
    private static async Task<string> RunOnRemoteAsync(
        Core.Interfaces.IRemoteExecBackend remote, string caseNames, bool unattended, int waitSeconds,
        CancellationToken ct = default)
    {
        var names = string.IsNullOrWhiteSpace(caseNames)
            ? Array.Empty<string>()
            : caseNames.Split([',', ';', '，', '、'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        var request = new Core.Models.RemoteExecRequest(
            Guid.NewGuid().ToString("N")[..10], "run", names, unattended, Math.Clamp(waitSeconds, 10, 1800));

        var sw = System.Diagnostics.Stopwatch.StartNew();
        // ★ 2026-11-29(P1-9)：原来传 CancellationToken.None，SSE 断开后远程仍在跑、宿主也停不掉。
        //   改为贯穿调用方的 ct；远程后端自身仍需支持取消（见 StopTestExecution 的远端分支）。
        var response = await remote.SendAsync(request, ct).ConfigureAwait(false);
        sw.Stop();

        // 失败文案（桌面没开 / 等超时 / 通信失败）在响应里已经写清，不再另加一层前缀
        if (!response.Ok) return response.Message;

        var target = names.Length == 0 ? "全部用例集" : string.Join("、", names);
        var sb = new StringBuilder();
        sb.AppendLine($"已通过「{remote.Name}」执行「{target}」（本机耗时 {sw.Elapsed.TotalSeconds:F0}s）");
        sb.AppendLine(response.Message);

        if (response.Total > 0)
        {
            sb.AppendLine($"总数 {response.Total}｜通过 {response.Passed}｜失败 {response.Failed}｜跳过 {response.Skipped}"
                          + (response.Running ? $"｜已完成 {response.Completed}" : ""));
        }

        if (response.Running)
            sb.AppendLine("仍在运行：稍后用 GetExecutionStatus 查进度，不要重复启动同一批用例。");

        return sb.ToString().TrimEnd();
    }

    [Description("重置引擎的运行状态。")]
    public static string ResetExecutionState()
    {
        if (_bridge != null)
            _bridge.IsExecutionRunning = false;
        return "已重置引擎状态，可以启动测试。";
    }


    [Description("启动 Web 页面性能测试并**等待结果**：返回页面数 / 通过 / 超阈值 / P50 / P95 与最慢的几页。"
        + "阈值与筛选只对本次生效，不改界面配置。跑一次可能要几分钟，期间不要重复发起。")]
    public static async Task<string> RunPerformanceTest(
        [Description("超阈值判定（毫秒），0 = 沿用界面配置")] int thresholdMs = 0,
        [Description("只测包含这些关键字的页面（逗号分隔的菜单名片段，如 \"报表,登录\"），留空 = 全部")] string urls = "",
        [Description("网络档：off（默认，不限速）/ 4g / 3g / slow3g。限速会改变测得的时长，只在明确要测弱网时用")] string networkProfile = "",
        [Description("是否追加一次 Lighthouse 评分（对外交付用，约 30~60 秒，需要本机有 Lighthouse）")] bool lighthouse = false,
        [Description("Lighthouse 评分目标地址（http/https 完整地址）。留空 = 自动取本次最慢的非出错页，通常就该留空")] string lighthouseUrl = "",
        [Description("等待结果的超时秒数，默认 1800")] int timeoutSec = 1800)
    {
        if (!string.IsNullOrWhiteSpace(networkProfile)
            && PerfNetworkThrottle.Resolve(networkProfile) is null
            && !string.Equals(networkProfile.Trim(), "off", StringComparison.OrdinalIgnoreCase))
        {
            return $"错误: 不认识的网络档「{networkProfile}」。可用：{PerfNetworkThrottle.DescribeAll()}";
        }

        if (_ea is null) return "错误：工具未初始化。";
        if (_bridge != null && _bridge.IsExecutionRunning)
            return "引擎正在运行中（有测试在跑），先停止当前任务再发起性能测试。";

        // 评分目标:占位符与非法地址在这里直接点明,不要让 Lighthouse 跑 30 秒才失败
        string lhTarget = (lighthouseUrl ?? "").Trim();
        if (LighthouseExporter.LooksLikeRedactedUrl(lhTarget))
        {
            return $"错误: [{lhTarget}] 是外发脱敏后的占位符，不是真实地址。\n"
                 + "评分目标请留空（自动取本次最慢页），或填被测系统的真实 http(s) 地址。";
        }

        if (lhTarget.Length > 0
            && !(lhTarget.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
                 || lhTarget.StartsWith("https://", StringComparison.OrdinalIgnoreCase)))
        {
            return $"错误: lighthouseUrl 必须是 http:// 或 https:// 开头的完整地址，当前是「{lhTarget}」。\n"
                 + "不想指定就留空——会自动测本次最慢的那一页。";
        }

        var filters = (urls ?? string.Empty)
            .Split(new[] { ',', '，', ';', '；' }, StringSplitOptions.RemoveEmptyEntries)
            .Select(x => x.Trim())
            .Where(x => x.Length > 0)
            .ToList();

        var request = new Core.Services.PerfRunRequest
        {
            ThresholdMs = Math.Max(0, thresholdMs),
            Filters = filters,
            NetworkProfile = networkProfile ?? "",
            EnableLighthouse = lighthouse ? true : null,
            LighthouseUrl = lhTarget,
        };

        Task<Core.Services.PerfRunSummary> waiting;
        try
        {
            waiting = Core.Services.PerfRunBridge.RequestAsync(request, timeoutSec);
        }
        catch (InvalidOperationException ex)
        {
            return $"错误：{ex.Message}";
        }

        // 切到性能视图并自动跑;视图在 OnNavigatedTo 里读 PendingRequest 拿参数
        _ea.GetEvent<AiNavigationEvent>().Publish("PerformanceView|AutoRun=Perf");

        try
        {
            var summary = await waiting;
            return FormatPerfSummary(summary);
        }
        catch (TimeoutException ex)
        {
            return $"超时：{ex.Message}";
        }
        catch (Exception ex)
        {
            return $"错误：性能测试失败：{ex.Message}";
        }
    }

    [Description("查看最近一次页面性能测试的结果摘要（页面数 / 通过 / 超阈值 / P50 / P95 / 最慢几页）。没跑过会如实说明。")]
    public static string GetPerformanceResult()
    {
        var last = Core.Services.PerfRunBridge.Last;
        return last is null
            ? "还没有跑过性能测试。用 run_performance_test 发起一次（可带 thresholdMs / urls 缩小范围）。"
            : FormatPerfSummary(last);
    }

    /// <summary>结果摘要的人读格式(internal:单测直接验格式与百分位口径).</summary>
    internal static string FormatPerfSummary(Core.Services.PerfRunSummary s)
    {
        if (s is null) return "错误：没有结果。";

        if (!s.Completed)
            return $"[性能测试] 未完成：{s.Error ?? "未知原因"}";

        var sb = new StringBuilder();
        string duration = s.Duration.TotalMinutes >= 1
            ? $"{(int)s.Duration.TotalMinutes} 分 {s.Duration.Seconds} 秒"
            : $"{s.Duration.TotalSeconds:F1} 秒";

        string profileText = string.IsNullOrWhiteSpace(s.NetworkProfile) || s.NetworkProfile == "off"
            ? "不限速"
            : $"网络档 {s.NetworkProfile}";

        if (s.Aborted)
        {
            sb.AppendLine($"[性能测试] **中途停止**  {s.AbortReason}");
            sb.AppendLine("下面是已测到的部分（未测的页没有记录，不要当成通过）。");
        }
        else
        {
            sb.AppendLine($"[性能测试] 完成  用时 {duration}  判定线 {s.ThresholdMs}ms  {profileText}");
        }

        sb.AppendLine($"页面 {s.Total} 个：通过 {s.Passed} / 超阈值 {s.Slow} / 出错 {s.Errors}");
        sb.AppendLine($"P50 {s.P50Ms:F0}ms   P95 {s.P95Ms:F0}ms   最慢 {s.MaxMs:F0}ms");

        var slowest = s.Slowest(5);
        if (slowest.Count > 0)
        {
            sb.AppendLine("最慢 5 页：");
            foreach (var item in slowest)
            {
                string vitals = item.LcpMs > 0
                    ? $"  LCP {item.LcpMs:F0}ms  CLS {item.Cls:F3}  TBT {item.TbtMs:F0}ms"
                    : "";
                sb.AppendLine($"- {item.Name}  {item.LoadMs}ms  [{item.Status}]" + vitals
                            + (string.IsNullOrWhiteSpace(item.Remark) ? "" : $"  {item.Remark}"));
            }
        }

        if (s.Regressions.Count > 0)
        {
            sb.AppendLine($"比上次基线变慢（>{Core.Services.PerfBaselineStore.RegressionRatio:P0}）：");
            foreach (var r in s.Regressions.Take(8)) sb.AppendLine($"- {r.Text()}");
            if (s.Regressions.Count > 8) sb.AppendLine($"- …另有 {s.Regressions.Count - 8} 项");
            sb.AppendLine("回归项优先怀疑这三类：新增同步请求、组件体积变化、后端接口变慢（可用 RemoteHostExec 看服务端）。");
        }
        else if (s.NetworkProfile is "off" or "")
        {
            sb.AppendLine("与上次基线相比无回归（首次跑则已建立基线）。");
        }

        if (s.Errors > 0)
            sb.AppendLine("有页面出错（判定里已单列，不要把出错当成'慢'）。");

        if (s.Lighthouse is { } lh)
        {
            if (!lh.Ok)
            {
                sb.AppendLine($"Lighthouse 未产出评分：{lh.Error}");
            }
            else
            {
                sb.AppendLine($"Lighthouse 性能分 {lh.Score100}/100（{lh.Url}）");
                sb.AppendLine($"FCP {lh.FcpMs:F0}ms / LCP {lh.LcpMs:F0}ms / TBT {lh.TbtMs:F0}ms / CLS {lh.Cls:F3} / SI {lh.SpeedIndexMs:F0}ms");
                if (lh.Opportunities.Count == 0)
                {
                    // 实测:干净页面上所有 opportunity 的可省毫秒都是 0,这里空着会让人以为"没检测"
                    sb.AppendLine("- 没有可省 >50ms 的优化项（页面本身比较干净）");
                }
                else
                {
                    foreach (var op in lh.Opportunities)
                        sb.AppendLine($"- 可优化：{op.Title}（约省 {op.SavingsMs:F0}ms）");
                }
            }
        }

        return sb.ToString().TrimEnd();
    }

    /// <summary>
    /// UI 操作类工具统一的结果口径（2026-12-05）：只发了进程内事件、API 层无法确认 UI 最终状态的，
    /// 一律不回报「已展开 / 已成功」这种完成断言。
    ///
    /// <para>背景：#17 的 OpenResource 回报「成功: 正在尝试打开」，agent 信以为真、
    /// 任务被误判完成，编辑器却毫无反应。根因是 CLI 独立宿主没有 WPF UI、事件没有订阅者。
    /// 从那以后立契约：**能确认结果的才说完成，不能确认的说"已请求 + 请目视确认"**。</para>
    /// </summary>
    /// <param name="action">已经发出的动作，如「展开 资源树 面板」。</param>
    /// <param name="published">事件是否已发布（桌面进程 true；独立宿主应走远程分支，不该到这里）。</param>
    internal static string UiEventResult(string action, bool published = true)
        => published
            ? $"已请求{action}（UI 异步执行，API 层无法确认最终状态，请目视确认）。"
            : $"无法{action}：当前运行在无界面宿主，请求发不出去。请在桌面 TestStudio 里手动操作。";

    [Description("打开或关闭侧边栏面板（资源树、AI聊天框、日志面板）。")]
    public static string SetPanelStatus(
        [Description("面板名称：Explorer (资源树), AiChat (AI面板), Log (底部日志)")] string panelName,
        [Description("是否展开显示")] bool isOpen)
    {
        string target = panelName.ToLower() switch
        {
            "explorer" or "tree" => "Tree",
            "aichat" or "ai" => "Ai",
            "log" or "debug" => "Log",
            _ => null
        };

        if (target == null) return $"错误：未知的面板名称 {panelName}";

        // 独立宿主没有 UI 订阅者：事件发了也没人接，别谎报"已展开"。
        if (Core.Interfaces.RemoteExec.Current is not null)
            return UiEventResult($"{(isOpen ? "展开" : "折叠")} {panelName} 面板", published: false);

        _ea.GetEvent<AiSidebarControlEvent>().Publish((target, isOpen));
        return UiEventResult($"{(isOpen ? "展开" : "折叠")} {panelName} 面板");
    }


    [Description("打开指定的文件（任意视图都可直接调用：会自动切到资源管理器并把文件打开到编辑器，不需要先手动切视图）。")]
    public static string OpenResource(
        [Description("文件名（带后缀），如: 登录测试用例.json")] string fileName,
        [Description("所属分类目录，如: TestPlans, TestCases, Scenarios")] string category)
    {
        if (!Enum.TryParse<FolderCategory>(category, true, out var cat))
            return $"错误: 无法识别的分类 [{category}]。";

        string prod = _appContext.CurrentProductModel?.ProductName ?? "";
        string ver = _appContext.CurrentVersionModel?.VersionNumber ?? "";
        string folder = _storage.GetFolder(prod, ver, cat);
        string filePath = Path.Combine(folder, fileName);

        if (!File.Exists(filePath))
            return $"错误: 找不到文件 {filePath}{SuggestFiles(folder, fileName)}";

        // ★ 2026-12-05（打开文件协同）：独立宿主（CLI）里没有 WPF 界面，
        //   下面发布的 RequestOpenFileEvent 没有 UI 订阅者 —— 过去照样回「成功: 正在尝试打开」，
        //   是假成功：agent 信以为真、任务被误判完成，编辑器却毫无反应。
        //   RemoteExec.Current 非 null 即表示本进程是宿主（桌面产品里为 null），
        //   此时把 open 请求走命名管道转给开着的桌面产品，由它在 UI 线程真正打开。
        if (Core.Interfaces.RemoteExec.Current is { } remote)
        {
            var req = new Core.Models.RemoteExecRequest(
                Guid.NewGuid().ToString("N")[..10], "open", null, true, 30, filePath);
            var resp = remote.SendAsync(req).GetAwaiter().GetResult();
            // 桌面端回 Ok 只代表「请求已递给资源面板」，UI 最终是否渲染出标签页
            // API 层仍无法确认（订阅者是 async 的）。措辞如实说"已递给"，不再说"已打开"。
            return resp.Ok
                ? $"已递给桌面产品内置编辑器打开 {fileName}：{resp.Message}（如未出现标签页，请目视确认资源面板）"
                : $"错误: 无法通过内置编辑器打开 {fileName}：{resp.Message}";
        }

        if (_appContext.CurrentView != "ExplorerPanel")
        {
            // 2. 状态不对,将路径存入“待处理清单”
            _appContext.PendingOpenFile = filePath;

            // 3. 强制触发导航
            _ea.GetEvent<AiNavigationEvent>().Publish("Explorer");

            // 措辞不承诺"成功"：切视图+打开是异步的，API 层无法确认最终结果。
            return $"已请求切换到资源管理器并打开 {fileName}，请稍后目视确认标签页。";
        }


        // ✅ 核心:发布事件,通知 UI 订阅者去执行打开动作
        _ea.GetEvent<RequestOpenFileEvent>().Publish(filePath);

        // 同上：事件已发布 ≠ UI 已渲染，统一走"已请求 + 请目视确认"口径。
        return UiEventResult($"打开 {fileName}（编辑器标签页是否出现请目视确认）");
    }

    /// <summary>
    /// 文件不存在时把同目录的相近文件名一并返回.
    /// 模型猜错文件名时(实测会把"项目_详细设计"写成"项目-详细设计"),
    /// 若只回一句"找不到",它必须再花一整轮 ListDirectory 才拿到正确名字 ——
    /// 而每一轮都要重新发送完整系统提示 + 22 个工具定义(约 4.5k input token).
    /// </summary>
    private static string SuggestFiles(string folder, string requested)
    {
        try
        {
            if (!Directory.Exists(folder)) return "";

            var candidates = Directory.EnumerateFiles(folder)
                .Select(f => Path.GetFileName(f))
                .Where(n => !string.IsNullOrEmpty(n))
                .Select(n => (Name: n, Score: SharedChars(requested, n)))
                .OrderByDescending(x => x.Score)
                .ThenBy(x => x.Name)
                .Take(10)
                .Select(x => x.Name)
                .ToList();

            if (candidates.Count == 0) return "\n该分类目录下没有任何文件。";

            return $"\n该分类目录下的文件（按相近度排序，请直接从中选一个）: {string.Join(", ", candidates)}";
        }
        catch
        {
            return "";
        }
    }

    private static int SharedChars(string a, string b)
    {
        if (string.IsNullOrEmpty(a) || string.IsNullOrEmpty(b)) return 0;
        var set = new HashSet<char>(b);
        int score = 0;
        foreach (var ch in a.Distinct())
            if (set.Contains(ch)) score++;
        return score;
    }


    [Description("在工作区全局搜索文件名或文件内容。支持关键字或正则表达式。")]
    public static async Task<string> GlobalSearch(
        [Description("搜索关键字或正则表达式")] string query,
        [Description("是否搜索文件内容（如果是 false 则只搜索文件名）")] bool searchContent = false,
        [Description("指定搜索的分类目录（如 TestScripts, TestPlans），不填则搜索全工作区")] string category = "All",
        [Description("文件后缀过滤，如 .py;.json (可选)")] string extensionFilter = ".txt;.md;.json;.py;.cs;.js;.ps1")
    {
        try
        {
            var results = new List<object>();
            var allowedExtensions = extensionFilter.Split(';', StringSplitOptions.RemoveEmptyEntries);

            // 1. 确定搜索范围
            var searchPaths = new List<(string Path, string Category)>();
            if (category == "All" || string.IsNullOrWhiteSpace(category))
            {
                foreach (var catName in AllCategoryNames)
                {
                    if (Enum.TryParse<FolderCategory>(catName, true, out var catEnum))
                    {
                        string path = _storage.GetFolder(_appContext.CurrentProductModel?.ProductName,
                                                        _appContext.CurrentVersionModel?.VersionNumber,
                                                        catEnum);
                        if (Directory.Exists(path)) searchPaths.Add((path, catName));
                    }
                }
            }
            else if (Enum.TryParse<FolderCategory>(category, true, out var catEnum))
            {
                string path = _storage.GetFolder(_appContext.CurrentProductModel?.ProductName,
                                                _appContext.CurrentVersionModel?.VersionNumber,
                                                catEnum);
                if (Directory.Exists(path)) searchPaths.Add((path, category));
            }

            // 2. 执行搜索
            foreach (var (dirPath, catName) in searchPaths)
            {
                var files = Directory.EnumerateFiles(dirPath, "*.*", SearchOption.AllDirectories);

                foreach (var file in files)
                {
                    string fileName = Path.GetFileName(file);
                    string ext = Path.GetExtension(file).ToLower();

                    // 匹配文件名
                    bool fileNameMatch = fileName.Contains(query, StringComparison.OrdinalIgnoreCase);

                    if (!searchContent)
                    {
                        if (fileNameMatch)
                        {
                            results.Add(new { File = fileName, Category = catName, RelativePath = Path.GetRelativePath(dirPath, file) });
                        }
                        continue;
                    }

                    // 匹配内容 (仅限允许的后缀)
                    if (allowedExtensions.Contains(ext))
                    {
                        try
                        {
                            // 逐行读取以节省内存,并能返回行号
                            int lineNumber = 0;
                            bool foundInContent = false;
                            foreach (var line in await File.ReadAllLinesAsync(file))
                            {
                                lineNumber++;
                                if (line.Contains(query, StringComparison.OrdinalIgnoreCase))
                                {
                                    results.Add(new
                                    {
                                        File = fileName,
                                        Category = catName,
                                        Line = lineNumber,
                                        Snippet = line.Trim(),
                                        RelativePath = Path.GetRelativePath(dirPath, file)
                                    });
                                    foundInContent = true;
                                    // 每个文件最多返回 3 个匹配项,防止结果过大
                                    if (results.Count(r => (r as dynamic).File == fileName) >= 3) break;
                                }
                            }
                        }
                        catch { /* 忽略无法读取的文件 */ }
                    }
                }
            }

            if (!results.Any()) return $"未找到与 '{query}' 相关的结果。";

            // 3. 格式化输出
            var sb = new StringBuilder();
            sb.AppendLine($"### 搜索结果 (关键字: {query}, 模式: {(searchContent ? "内容" : "文件名")})");
            foreach (var res in results.Take(20)) // 最多显示前20条
            {
                dynamic r = res;
                if (searchContent && r.Line != null)
                    sb.AppendLine($"- [{r.Category}] `{r.File}` (第{r.Line}行): {r.Snippet}");
                else
                    sb.AppendLine($"- [{r.Category}] `{r.File}` (路径: {r.RelativePath})");
            }

            if (results.Count > 20) sb.AppendLine($"\n*注：找到更多结果，仅显示前 20 条。*");

            return sb.ToString();
        }
        catch (Exception ex)
        {
            return $"搜索过程中出错: {ex.Message}";
        }
    }

    [Description("对已生成的 JSON 资源文件进行深度巡检。")]
    public class TestResourceInspectorTools
    {
        private readonly IStorageService _storage;

        public TestResourceInspectorTools(IStorageService storage) => _storage = storage;

        [Description("读取并分析一个 测试用例 JSON 文件的内部细节。")]
        public string InspectTestCase(string caseName)
        {
            var testCase = _storage.GetTestCases().FirstOrDefault(x => x.Name == caseName);
            if (testCase == null) return "错误：找不到该名称的用例文件。";

            var sb = new StringBuilder();
            sb.AppendLine($"# 用例集详情: {testCase.Name}");
            sb.AppendLine($"- 包含测试项数量: {testCase.TestCaseItemList.Count}");
            sb.AppendLine($"- 创建时间: {testCase.ImportOrCreatedDate}");

            // 抽查第一条数据的步骤
            if (testCase.TestCaseItemList.Any())
            {
                var firstItem = testCase.TestCaseItemList.First();
                sb.AppendLine("\n## 抽样检查（第一条记录）:");
                sb.AppendLine($"- 标题: {firstItem.Name}");
                // 检查 SyncStepsToTestCaseList 是否生效(看 RawData 里的步骤描述)
                if (firstItem.RawData.ContainsKey("步骤描述"))
                    sb.AppendLine($"- 步骤预览: \n{firstItem.RawData["步骤描述"]}");
            }

            return sb.ToString();
        }

        [Description("检查测试方案是否生成成功。")]
        public string InspectTestPlan([Description("测试方案名称，例如 '国产数采网关_V3.0_测试方案'")] string planName)
        {
            var testPlan = _storage.GetTestPlans().FirstOrDefault(x => x.Name == planName);

            if (testPlan == null) return "错误：找不到该方案文件。";

            return $"测试方案名称: {testPlan.Name}\n状态: {testPlan.Status}\n";
        }

        [Description("检查测试报告是否生成成功")]
        public string InspectTestReport([Description("测试报告名称，例如 '国产数采网关_V3.0_测试报告'")] string reportName)
        {
            var testReport = _storage.GetTestReports().FirstOrDefault(x => x.Name == reportName);
            if (testReport == null) return "错误：找不到该报告文件。";

            return $"测试报告名称: {testReport.Name}\n状态: {testReport.Status}\n";
        }
    }


    [Description("[本地执行]在可视化终端执行命令，适用于 git, node, npm, python 等命令。")]
    public static async Task<string> RunInTerminal(
        [Description("完整的命令行字符串，例如 'git status'")] object command)
    {
        string cmdText = string.Empty;
        if (command is JsonElement element)
        {
            cmdText = element.ValueKind == JsonValueKind.String
                ? element.GetString()
                : element.GetRawText();
        }
        else
        {
            cmdText = command?.ToString() ?? "";
        }

        if (string.IsNullOrWhiteSpace(cmdText))
            return "错误：命令不能为空。";

        if (TerminalRunner == null)
            return "错误：终端服务未连接到 UI。";

        // ★ 2026-11-17:本地执行的返回标注 `[本地]`——与 `[远端 ip]` 区分开,
        //   否则模型会把"在本机 shell 跑的命令"当成在远端主机上.
        var output = await TerminalRunner(cmdText, 60);
        return string.IsNullOrWhiteSpace(output) ? $"[本地] {cmdText}\n（命令已执行，但没有输出）" : $"[本地] {cmdText}\n{output}";
    }

    [Description("生成并打开【测试方案思维导图】。把测试方案可视化为脑图：传入导图标题与 Markdown 结构。Markdown 用 # 表示根节点、## 表示一级分支、### 表示二级要点、- 列表表示更深层节点；请覆盖正常功能、异常/健壮性、边界值、性能、UI 交互等多维度。")]
    public static async Task<string> GenerateTestPlanMindMap(
        [Description("思维导图标题，例如 产品A_V1.0_测试方案")] string title,
        [Description("思维导图的 Markdown 结构文本，使用 # / ## / ### / - 表达层级")] string markdown)
    {
        if (TestMindGenerator == null)
            return "错误：MindModule 脑图模块尚未初始化。";

        if (string.IsNullOrWhiteSpace(markdown))
            return "错误：Markdown 内容不能为空。";

        try
        {
            return await TestMindGenerator(title ?? "", markdown);
        }
        catch (Exception ex)
        {
            return $"生成思维导图失败：{ex.Message}";
        }
    }

    [Description("获取所有动态技能列表")]
    public static string GetFormattedSkillsList()
        => FormatSkillsList(_storage?.GetSkills(), hasWorkspace: _storage?.TemplatesPath != null);

    /// <summary>
    /// `/skills` 的正文（2026-11-19 重写）。
    ///
    /// <para><b>旧实现只说了"启用/禁用"</b>，而"启用"不等于"这件事真的会发生"：
    /// 知识型技能只注入提示、不产出工具；MCP 型根本不在这个清单里；
    /// 没有工作区时技能不会加载。三者不写清，用户会拿"已启用"去追一个不存在的工具。</para>
    ///
    /// <para>抽成纯函数是为了可测：这里全是"陈述与事实是否一致"的问题，不该靠肉眼保证。</para>
    /// </summary>
    internal static string FormatSkillsList(IEnumerable<SkillModel>? allSkills, bool hasWorkspace)
    {
        var skills = (allSkills ?? []).Where(s => s.ImplementationType?.ToUpper() != "MCP").ToList();
        if (skills.Count == 0) return "当前未配置任何动态技能。";

        var sb = new StringBuilder();
        sb.AppendLine($"### 动态技能 (Skills) — 共 {skills.Count} 个；MCP 服务器请用 `/mcp` 查看");

        if (!hasWorkspace)
            sb.AppendLine("⚠ 当前**没有选中工作区**：技能只是配置里的条目，不参与本轮加载。");

        foreach (var s in skills)
        {
            // 三态而不是两态：知识型 / 可执行 / 已禁用
            string state = !s.IsEnabled
                ? "已禁用"
                : s.IsKnowledgeSkill
                    ? "已启用·知识型（只注入提示，不产出工具）"
                    : $"已启用·可执行（工具：{s.ToolName}）";

            sb.AppendLine($"- **{s.Name}** `[{s.ImplementationType}]` — {state}");
            if (!string.IsNullOrWhiteSpace(s.Description)) sb.AppendLine($"  *{s.Description}*");
        }

        // 模式在 IStudioInterface 上拿不到（UI 状态，不进上下文），所以不猜"本轮适不适用"，
        // 只给一条稳定的事实提醒 —— 比写死一个可能错的前提好。
        sb.AppendLine("\n注：技能是否真的进本轮工具集，还取决于当前模式（自控模式只放行电气/自控类）。");

        return sb.ToString();
    }

    [Description("获取所有 MCP 服务器状态")]
    public static string GetFormattedMcpList()
        => FormatMcpList(
            _storage?.GetSkills(),
            serviceReady: _mcpService != null,
            isRunning: id => _mcpService?.IsServerRunning(id) ?? false,
            toolCount: id => _mcpService?.GetToolsForServer(id).Count() ?? 0);

    /// <summary>
    /// `/mcp` 的正文（2026-11-19 重写）。
    ///
    /// <para><b>旧实现有两个误导</b>：① <c>_mcpService</c> 为 null（功能没启用/初始化失败）时
    /// 一律渲染成"○ 已停止"，看起来像"服务器没启动"；② 停着的服务器显示"包含 0 个工具"，
    /// 看起来像"这服务器没工具"。两种都把"未知"说成了"没有"。</para>
    /// </summary>
    internal static string FormatMcpList(
        IEnumerable<SkillModel>? allSkills,
        bool serviceReady,
        Func<string, bool>? isRunning,
        Func<string, int>? toolCount)
    {
        var servers = (allSkills ?? []).Where(s => s.ImplementationType?.ToUpper() == "MCP").ToList();
        if (servers.Count == 0) return "当前未配置任何 MCP 服务器。";

        var sb = new StringBuilder();
        sb.AppendLine($"### MCP 服务器 — 共 {servers.Count} 个");

        if (!serviceReady)
        {
            sb.AppendLine("⚠ **MCP 服务未就绪**（该功能未启用或初始化失败）：下面是配置清单，"
                        + "运行状态与工具数都未知 —— 不是\"已停止\"。");
        }

        foreach (var s in servers)
        {
            string state;
            string tools;

            if (!s.IsEnabled)
            {
                state = "未启用";
                tools = "（未启用，工具数未知）";
            }
            else if (!serviceReady)
            {
                state = "状态未知";
                tools = "";
            }
            else if (isRunning?.Invoke(s.Id) == true)
            {
                state = "● 运行中";
                int n = toolCount?.Invoke(s.Id) ?? 0;
                tools = $"（{n} 个工具）";
            }
            else
            {
                state = "○ 已停止";
                tools = "（未启动，工具数未知）";
            }

            sb.AppendLine($"- **{s.Name}**: {state} {tools}".TrimEnd());

            // 传输方式决定"它连的是什么"：stdio 是本地进程，sse 是远端地址
            var cfg = s.McpServer;
            if (cfg is null) continue;

            string endpoint = string.Equals(cfg.Transport, "sse", StringComparison.OrdinalIgnoreCase)
                ? cfg.Url
                : $"{cfg.Command} {string.Join(" ", cfg.Args ?? [])}".Trim();

            sb.AppendLine($"  `{cfg.Transport}` {endpoint}");
        }

        return sb.ToString();
    }

    /// <summary>
    /// 产品里**声明了**、但当前没勾选的工具名（最多 12 个）。
    ///
    /// <para>只用于回答里的一句提醒："存在但没启用 ≠ 不存在"。素材来自这几个类的
    /// <c>[Description]</c> 方法；扫描范围要跟 <c>GetBuiltinTools</c> 的注册面保持大致一致，
    /// 漏扫只会少提醒一句，不会误报。</para>
    /// </summary>
    private static List<string> DeclaredButNotEnabled(IEnumerable<string>? enabledNames, int max = 12)
    {
        if (enabledNames is null) return [];

        var active = new HashSet<string>(enabledNames, StringComparer.OrdinalIgnoreCase);
        var result = new List<string>();

        Type[] types = [typeof(BuiltinTools), typeof(ChatAgentOrchestrationTools),
                        typeof(GenerationTools), typeof(PlaywrightTools)];

        foreach (var type in types)
            foreach (var m in type.GetMethods(BindingFlags.Public | BindingFlags.Static | BindingFlags.Instance))
            {
                if (m.GetCustomAttribute<DescriptionAttribute>() is null) continue;
                if (active.Contains(m.Name) || result.Contains(m.Name)) continue;
                result.Add(m.Name);
                if (result.Count >= max) return result;
            }

        return result;
    }

    [Description("【汇总】统计目录里的文件数与占用大小，**只回统计、不回明细**。" +
                 "问「有多少文件 / 多大 / 各目录怎么分布」就用它，一次调用即可；" +
                 "不要逐目录 ListDirectory，更不要用 RunPythonSandbox 遍历后再自己数。")]
    public static string SummarizeTree(
        [Description("相对工作区的目录（不要传绝对路径），留空 = 工作区根。例如 \"应用开发平台/V3.0\"")] string path = "",
        [Description("统计深度，默认 3（1~6）。只要总量就把 depth 设 1")] int depth = 3,
        [Description("最多列出多少个目录，默认 20（上限 50）")] int top = 20)
    {
        string workspace;
        try { workspace = Path.GetFullPath(WorkspaceRoot); }
        catch { return "错误：当前没有可用的工作区。"; }

        string full;
        try
        {
            full = string.IsNullOrWhiteSpace(path)
                ? workspace
                : Path.GetFullPath(Path.IsPathRooted(path) ? path : Path.Combine(workspace, path));
        }
        catch (Exception ex) { return $"错误：路径无法解析（{ex.Message}）"; }

        // ★ 只统计工作区内:越界读盘不是这个工具的职责.
        //   前缀比较带分隔符,避免 C:/ws2 被 C:/ws 误判为"在工作区内".
        var prefix = workspace.TrimEnd('\\', '/') + Path.DirectorySeparatorChar;
        if (!full.Equals(workspace, StringComparison.OrdinalIgnoreCase)
            && !full.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            return $"错误：只能统计工作区内的目录。工作区根：{workspace}";

        return TreeSummary.Summarize(full, depth, top, workspace);
    }

    private static string _currentTerminalHostIp = null; // 记录当前终端连接的主机 IP

    [Description("[本地执行]建立 SSH 远程连接（在内置终端里开一个会话）。" +
                 "参数可以填**主机名称**或 IP；★ 外发内容里的 IP 会被脱敏成 [IP_1]，" +
                 "所以优先用 RemoteHostList 里的「名称」。")]
    public static string ConnectHost(
        [Description("主机名称或 IP（清单里的「名称」最稳）")] string ip)
    {
        if (RemoteHostTools.LooksLikeRedactedPlaceholder(ip))
            return RemoteHostTools.PlaceholderHint(ip);

        var _hosts = _storage.ConfigModel.HostTargets.ToList();
        string key = ip?.Trim() ?? "";

        var host = _hosts.FirstOrDefault(h => string.Equals(h.Ip?.Trim(), key, StringComparison.OrdinalIgnoreCase))
                ?? _hosts.FirstOrDefault(h => string.Equals(h.DeviceName?.Trim(), key, StringComparison.OrdinalIgnoreCase));

        if (host == null)
            return $"错误：找不到主机 [{key}]。先用 RemoteHostList 看可用主机（按「名称」调用最稳）。";

        // 记录当前连接的目标(SendTerminalCommand 靠它做会话边界校验)
        _currentTerminalHostIp = host.Ip;

        // 构造 SSH 登录命令
        // -o StrictHostKeyChecking=no 避免确认提示
        string sshCommand = $"ssh -o StrictHostKeyChecking=no {host.User}@{host.Ip}";

        _ea.GetEvent<OpenLogPanelEvent>().Publish();
        _ea.GetEvent<SwitchLogTabEvent>().Publish(2);

        // 发送登录指令
        _ea.GetEvent<RunTerminalCommandEvent>().Publish(sshCommand);

        return $"正在尝试连接到 {host.DeviceName ?? host.Ip}（{host.Ip}）";
    }

    /// <summary>
    /// ★★★ 2026-11-17:远程终端执行的三处收紧.
    ///
    /// <para><b>① 会话边界</b>:原来 <c>_currentTerminalHostIp</c> 只写不读 —— ssh 一退出,
    /// 后续命令就落在**本地 shell** 里,而模型以为还在远端(rm -rf 会打在自己机器上).
    /// 现在不在会话内直接拒绝,并指路到 RunInTerminal(本地)/ RemoteHostExec(一次性远程).</para>
    ///
    /// <para><b>② 策略分级</b>:复用 <see cref="RemoteCommandPolicy"/> 与 <see cref="RemoteHostGrantStore"/>,
    /// 与 SSH.NET 通道同一套判定:只读按主机授权一次 / 有副作用每次确认 / 禁止类直接拒.</para>
    ///
    /// <para><b>③ 超时可调</b>:原来 60 秒硬编码,apt install 必超时且命令仍在远端跑.</para>
    /// </summary>
    [Description("[远程执行]在**已建立的 SSH 会话**里执行命令并返回输出。" +
                 "★ 必须先 ConnectHost 建会话；本地命令请用 RunInTerminal / RunShellCommand；" +
                 "一次性远程命令优先用 RemoteHostExec（有 exit code、不需要终端会话）。" +
                 "只读命令会话内免重复审批，有副作用的命令每次确认，禁止类直接拒绝。" +
                 "输出过长会被剪枝并落盘，按返回的 locator 读全文，不要原样重跑。")]
    public static async Task<string> SendTerminalCommand(
        [Description("要执行的命令字符串")] string command,
        [Description("超时秒数，默认 60，范围 5~3600（长任务调大，或改用 RemoteHostExec）")] int timeoutSec = 60)
    {
        if (string.IsNullOrWhiteSpace(command)) return "错误：命令不能为空。";
        if (TerminalRunner == null) return "错误：终端服务未连接到 UI。";

        // ── ① 会话边界
        string? ip = _currentTerminalHostIp;
        if (string.IsNullOrWhiteSpace(ip))
        {
            return "错误: 当前不在远端 SSH 会话中。SendTerminalCommand 只用于远程会话。\n"
                 + "① 远程交互式会话：先 ConnectHost(ip) 建立连接；\n"
                 + "② 本地命令：用 RunInTerminal 或 RunShellCommand（不要在终端里假装远程）；\n"
                 + "③ 一次性远程命令：直接用 RemoteHostExec（拿得到 exit code，也不需要终端会话）。";
        }

        var host = _storage?.ConfigModel?.HostTargets?.FirstOrDefault(h => h.Ip == ip);
        string user = host?.User ?? "";
        int port = host?.Port is > 0 ? host.Port : 22;

        // ── ② 与 RemoteHostExec 同一套策略
        var (kind, reason) = RemoteCommandPolicy.Classify(command);

        if (kind == RemoteCommandClass.Prohibited)
        {
            return $"⛔ 拒绝执行（策略禁止，审批也不放行）：{reason}\n"
                 + $"主机: {user}@{ip}:{port}\n命令: {command}\n"
                 + "这类命令请由用户手动执行；需要排查就换成只读方式（systemctl status / journalctl / df -h）。";
        }

        string grantKey = RemoteHostGrantStore.Key(user, ip, port);
        if (kind == RemoteCommandClass.Write || !RemoteHostGrantStore.IsGranted(grantKey))
        {
            bool approved = RemoteHostTools.RequestApproval(new Core.Models.ToolApprovalPrompt
            {
                ToolName = "SendTerminalCommand",
                Headline = kind == RemoteCommandClass.ReadOnly
                    ? $"允许在终端会话中对 {ip} 执行只读命令（本会话后续只读不再询问）"
                    : $"允许在终端会话中执行命令 @ {ip}",
                Content = $"# {user}@{ip}:{port}\n{command}",
                IsCommand = true,
                Language = "bash",
                Warning = reason,
            });

            if (!approved)
            {
                return $"已取消：用户没有批准这次远程执行。\n主机: {ip}\n命令: {command}\n"
                     + "不要换个写法反复重试；要继续请先向用户说明意图。";
            }

            if (kind == RemoteCommandClass.ReadOnly) RemoteHostGrantStore.Grant(grantKey);
        }

        int timeout = Math.Clamp(timeoutSec, 5, 3600);
        var output = await TerminalRunner(command, timeout);

        string header = $"[远端 {ip}] {command}";
        return string.IsNullOrWhiteSpace(output)
            ? $"{header}\n（命令已执行，但没有输出）"
            : $"{header}\n{output}";
    }

    /// <summary>
    /// 当前终端是否处于远端会话(2026-11-17).ConnectHost 写入,ResetTerminalContext 清空;
    /// SendTerminalCommand 靠它做边界校验.
    /// </summary>
    internal static string? CurrentTerminalHostIp => _currentTerminalHostIp;

    [Description("重置终端状态记录。当你退出 SSH 或关闭终端后调用。")]
    public static string ResetTerminalContext()
    {
        _currentTerminalHostIp = null;
        return "已重置终端上下文记录。";
    }


    // ══════════════════════════════════════════════════════════════════════════
    // 本地执行(chat → 本地 python / node)
    //
    // ★ 这里以下的所有帮助方法必须是 internal:工具面板用
    //   ReflectTools(BindingFlags.Public) + [Description] 反射 BuiltinTools 的公开方法,
    //   任何新增 public 带 [Description] 的方法都会直接上屏成"系统内置"工具条目.
    // ══════════════════════════════════════════════════════════════════════════

    /// <summary>单次执行回传给模型的输出上限(字符),防止超长输出撑爆上下文.</summary>
    internal const int MaxExecutionOutputChars = 8000;

    /// <summary>默认超时秒数.</summary>
    internal const int DefaultExecutionTimeoutSeconds = 120;

    /// <summary>TestStudio 工作区根目录(与 CreateFile 落盘位置,LocalShellExecutor 的工作目录一致).</summary>
    /// <para>★ 2026-11-22：跟随数据根（<c>--data-root</c>）。原来写死 &lt;exe&gt;\TestStudio，
    /// 导致"产物都在数据根下"只对配置/工作区成立，CreateFile 与 shell 工作目录仍落在 bin 里。</para>
    internal static string WorkspaceRoot => Core.Services.DataRoot.Resolve();

    /// <summary>扩展名 → 候选解释器(按顺序探测,取第一个在 PATH 上的).</summary>
    internal static readonly Dictionary<string, string[]> InterpreterMap = new(StringComparer.OrdinalIgnoreCase)
    {
        [".py"] = new[] { "python", "python3", "py" },
        [".pyw"] = new[] { "pythonw", "python", "python3" },
        [".js"] = new[] { "node", "nodejs" },
        [".mjs"] = new[] { "node", "nodejs" },
        [".cjs"] = new[] { "node", "nodejs" },
        [".ts"] = new[] { "tsx", "ts-node", "node" },
        [".ps1"] = new[] { "pwsh", "powershell" },
        [".sh"] = new[] { "bash", "sh" },
        [".bat"] = new[] { "cmd" },
        [".cmd"] = new[] { "cmd" },
    };

    /// <summary>在 PATH 上按常见可执行后缀探测文件;找不到返回 null.</summary>
    internal static string? ResolveExecutable(string name)
    {
        if (string.IsNullOrWhiteSpace(name)) return null;

        var exts = RuntimeInformation.IsOSPlatform(OSPlatform.Windows)
            ? new[] { ".exe", ".cmd", ".bat", ".com", "" }
            : new[] { "" };

        var pathVar = Environment.GetEnvironmentVariable("PATH") ?? "";
        foreach (var raw in pathVar.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            var dir = raw.Trim().Trim('"');
            if (dir.Length == 0) continue;
            foreach (var ext in exts)
            {
                try
                {
                    var full = Path.Combine(dir, name + ext);
                    if (File.Exists(full)) return full;
                }
                catch { /* 非法路径片段忽略 */ }
            }
        }
        return null;
    }

    /// <summary>
    /// 解析工作目录:空 → 工作区根;相对 → 相对工作区根;绝对 → 原样.目录不存在则创建.
    ///
    /// ★ 旧实现把入参直接当 WorkingDirectory(默认值还是相对路径 "TestScripts"),
    ///   目录不存在时 Process.Start 抛 Win32Exception,且异常直接冒泡给框架 →
    ///   表现为工具"时好时坏".这里统一落到工作区绝对路径并确保目录存在.
    /// </summary>
    internal static string ResolveWorkingDirectory(string? dir)
    {
        var full = string.IsNullOrWhiteSpace(dir)
            ? WorkspaceRoot
            : Path.GetFullPath(Path.IsPathRooted(dir) ? dir : Path.Combine(WorkspaceRoot, dir));

        Directory.CreateDirectory(full);
        return full;
    }

    /// <summary>按扩展名给脚本挑解释器;返回(可执行文件,固定前置参数);不支持的类型返回 null.</summary>
    internal static (string Exe, List<string> Prefix)? ResolveInterpreter(string scriptPath)
    {
        var ext = Path.GetExtension(scriptPath);
        if (string.IsNullOrEmpty(ext) || !InterpreterMap.TryGetValue(ext, out var candidates))
            return null;

        foreach (var cand in candidates)
        {
            var exe = ResolveExecutable(cand);
            if (exe is null) continue;

            var prefix = new List<string>();
            if (cand.Equals("cmd", StringComparison.OrdinalIgnoreCase))
                prefix.Add("/c");                       // cmd 必须 /c 才会执行 bat/cmd
            else if (cand.StartsWith("pwsh", StringComparison.OrdinalIgnoreCase) ||
                     cand.StartsWith("powershell", StringComparison.OrdinalIgnoreCase))
                prefix.Add("-File");                    // 显式指定脚本文件,避免 -Command 解析歧义

            return (exe, prefix);
        }
        return null;
    }

    /// <summary>把参数串切成列表(支持双引号包裹含空格的参数).</summary>
    internal static List<string> SplitArguments(string? raw)
    {
        var result = new List<string>();
        if (string.IsNullOrWhiteSpace(raw)) return result;

        var sb = new StringBuilder();
        bool inQuotes = false;
        foreach (var ch in raw)
        {
            if (ch == '"') { inQuotes = !inQuotes; continue; }
            if (!inQuotes && char.IsWhiteSpace(ch))
            {
                if (sb.Length > 0) { result.Add(sb.ToString()); sb.Clear(); }
                continue;
            }
            sb.Append(ch);
        }
        if (sb.Length > 0) result.Add(sb.ToString());
        return result;
    }

    /// <summary>
    /// 执行进程:捕获 stdout/stderr,超时杀整棵进程树,异常兜底,输出截断.
    /// <paramref name="forceUtf8"/>:同时把 stdio 解码与 Python 输出编码锁到 UTF-8
    /// (Windows 下 Python 重定向时默认按 locale 编码输出,中文会乱码).
    /// <paramref name="rawArguments"/>:非 null 时直接作为原始命令行(不做 ArgumentList 转义).
    /// ★ cmd.exe 的 /c 后接字符串若被额外加引号会被 cmd 自身的引号剥离规则破坏,
    ///   所以 RunShellCommand 在 Windows 上必须走 rawArguments.
    /// </summary>
    internal static async Task<string> ExecuteProcessAsync(
        string exe, IEnumerable<string>? args, string workingDirectory, int timeoutSeconds,
        bool forceUtf8 = false, string? rawArguments = null)
    {
        var psi = new ProcessStartInfo { FileName = exe };

        // ★ 2026-12-12：三条契约收口到 ProcessContract —— stdin 重定向（WinExe 宿主下
        //   不重定向就是 exit 5 + 零输出）、cwd 显式校验、编码按内容探测。
        //   这三条是 2026-12-11 一晚上踩出来的三个同类 bug。
        ProcessContract.Apply(psi, workingDirectory);

        if (forceUtf8)
        {
            psi.StandardOutputEncoding = Encoding.UTF8;
            psi.StandardErrorEncoding = Encoding.UTF8;
            psi.Environment["PYTHONIOENCODING"] = "utf-8";
            psi.Environment["PYTHONUTF8"] = "1";
        }

        if (rawArguments is not null) psi.Arguments = rawArguments;
        else if (args is not null) foreach (var a in args) psi.ArgumentList.Add(a);

        int timeout = timeoutSeconds > 0 ? timeoutSeconds : DefaultExecutionTimeoutSeconds;
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(timeout));

        Process? proc = null;
        Sandbox.JobObjectSandbox? sandbox = null;
        try
        {
            proc = Process.Start(psi);
            if (proc is null) return $"错误：无法启动进程 {exe}";
            ProcessContract.CloseStdin(proc);   // 契约①：WinExe 宿主下不关 stdin 就是 exit 5

            // ★★★ 2026-11-15(沙箱 Tier-1,借鉴 deepseek-harness 的 sandbox 分层):
            //   作业对象把本次调用及其**所有孙进程**收进同一个容器——超时,用户停止,父进程崩溃时
            //   整棵树一起收,不再留下 chromium / python 子进程占内存,占端口,锁文件.
            //   ★ 只做进程收容与资源上限,**不做文件系统隔离**(见 Sandbox/JobObjectSandbox.cs).
            //   ★ fail-closed:挂不上就拒绝执行,绝不在"以为有约束"的状态下跑(dsh 的 SANDBOX_UNAVAILABLE 同口径).
            sandbox = TryAttachSandbox(proc, exe, out var sandboxError);
            if (sandboxError is not null) return sandboxError;

            // 两个流必须同时开始读,否则长输出会把管道写满导致死锁
            // ★ 2026-12-11：**读原始字节再自行解码**。
            //   原因：CreateNoWindow 下没有控制台，chcp 65001 是个空操作 ——
            //   解释器自己的报错（如"'$d' 不是内部或外部命令"）仍按 OEM 代码页输出，
            //   用 UTF-8 去解就是一片乱码。按流各自探测编码才稳。
            var stdoutTask = ReadAllBytesAsync(proc.StandardOutput.BaseStream);
            var stderrTask = ReadAllBytesAsync(proc.StandardError.BaseStream);

            try
            {
                await proc.WaitForExitAsync(cts.Token);
            }
            catch (OperationCanceledException)
            {
                try { proc.Kill(entireProcessTree: true); } catch { }
                return $"错误：执行超时（超过 {timeout} 秒），已终止进程。可以调大 timeoutSeconds，" +
                       $"或检查该命令是否在等待输入。";
            }

            string stdout = DecodeSmart(await stdoutTask);
            string stderr = DecodeSmart(await stderrTask);

            var sb = new StringBuilder();
            sb.Append($"[exit {proc.ExitCode}]");
            if (!string.IsNullOrWhiteSpace(stdout)) sb.Append('\n').Append(stdout.TrimEnd());
            if (!string.IsNullOrWhiteSpace(stderr)) sb.Append("\n[stderr] ").Append(stderr.TrimEnd());
            return TruncateOutput(sb.ToString());
        }
        catch (System.ComponentModel.Win32Exception ex)
        {
            return $"错误：无法启动 {exe} - {ex.Message}。请确认解释器已安装并在 PATH 上。";
        }
        catch (Exception ex)
        {
            return $"错误：执行失败 - {ex.GetType().Name}: {ex.Message}";
        }
        finally
        {
            // 先关作业句柄(连带收掉残留孙进程),再释放 Process 句柄
            sandbox?.Dispose();
            proc?.Dispose();
        }
    }

    /// <summary>
    /// 给本次进程挂沙箱执行器.<para>返回 null 表示"策略未启用"或"已降级继续"(会记日志);
    /// 返回非空错误串表示**必须拒绝执行**(fail-closed).</para>
    /// <para>抽成一处是为了让 shell / 脚本 / python 三条启动路径共用同一份失败语义——
    /// 任何一条静默跳过,都会让"以为有沙箱"变成最危险的状态.</para>
    /// </summary>
    private static Sandbox.JobObjectSandbox? TryAttachSandbox(Process proc, string label, out string? error)
    {
        error = null;
        try
        {
            var box = Sandbox.JobObjectSandbox.Attach(proc, Sandbox.SandboxPolicy.Current, out var note);
            if (note is not null)
                LogService.Instance.AddLog("Sandbox", $"[{label}] {note}", "warning");
            return box;
        }
        catch (Sandbox.SandboxUnavailableException ex)
        {
            try { proc.Kill(entireProcessTree: true); } catch { }
            LogService.Instance.AddLog("Sandbox", $"[{label}] 沙箱不可用，已拒绝执行：{ex.Message}", "error");
            error = $"错误：沙箱不可用，已拒绝在无约束状态下执行。{ex.Message}";
            return null;
        }
    }

    private static async Task<byte[]> ReadAllBytesAsync(Stream stream)
    {
        using var buffer = new MemoryStream();
        await stream.CopyToAsync(buffer).ConfigureAwait(false);
        return buffer.ToArray();
    }

    /// <summary>
    /// 按内容猜编码：先按 UTF-8 **严格**解（有非法字节就抛），失败再按系统 OEM 代码页解。
    ///
    /// <para>为什么要猜：同一次调用里，脚本输出的中文多半是 UTF-8（我们给子进程设了
    /// PYTHONUTF8 / chcp），而解释器自己的报错是 OEM（中文 Windows 上是 936）。
    /// 固定用一种编码必然有一半是乱码 —— 实测 RunShellCommand 的 stderr 就是这样花的。</para>
    /// </summary>
    internal static string DecodeSmart(byte[] bytes)
    {
        if (bytes.Length == 0) return string.Empty;
        try
        {
            return new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true)
                .GetString(bytes);
        }
        catch (DecoderFallbackException)
        {
            // 不是合法 UTF-8：按控制台 OEM 代码页解（中文 Windows = 936）
        }
        try
        {
            return Encoding.GetEncoding(System.Globalization.CultureInfo.CurrentCulture.TextInfo.OEMCodePage)
                .GetString(bytes);
        }
        catch
        {
            return Encoding.Latin1.GetString(bytes);
        }
    }

    /// <summary>截断超长输出(保留头尾,中间标注省略量).</summary>
    internal static string TruncateOutput(string text)
    {
        if (text.Length <= MaxExecutionOutputChars) return text;

        // ★ 2026-10-24:超 8000 字符的输出**落盘 Logs 目录**并给可执行指引.
        //   背景:电气 build/probe 的结论行("异常 0 页,铁律违规 0 条")在输出**末尾**,
        //   而工具结果中间件曾把一切 >800 字符的结果砍到 800(只留头部)⇒ AI 永远看不到
        //   结论 ⇒ 反复重跑/误判失败.现在:≤8000 走头尾保留(与中间件 8000 阈值联动,
        //   尾部结论可见);>8000 落盘 + read_file(category="Logs") 指引(offset 可续读).
        try
        {
            var prod = _appContext?.CurrentProductModel?.ProductName ?? "";
            var ver = _appContext?.CurrentVersionModel?.VersionNumber ?? "";
            var logsDir = _storage?.GetFolder(prod, ver, FolderCategory.Logs);
            if (!string.IsNullOrWhiteSpace(logsDir))
            {
                Directory.CreateDirectory(logsDir);
                var fileName = $"toolout-{DateTime.Now:yyyyMMdd-HHmmss-fff}.txt";
                File.WriteAllText(Path.Combine(logsDir, fileName), text, Encoding.UTF8);
                int head = 1500, tail = 1500;
                return text[..head] +
                       $"\n…[输出过长（{text.Length} 字符），完整内容已存至 Logs/{fileName}]…\n" +
                       text[^tail..] +
                       $"\n\n[读取完整输出：read_file(category=\"Logs\", path=\"{fileName}\")；超 8000 字符传 offset 续读]";
            }
        }
        catch { /* 落盘失败退化为纯截断,不丢输出主体 */ }

        int head2 = MaxExecutionOutputChars * 2 / 3;
        int tail2 = MaxExecutionOutputChars - head2;
        return text[..head2] +
               $"\n…[输出过长，已省略 {text.Length - MaxExecutionOutputChars} 字符]…\n" +
               text[^tail2..];
    }

    [Description("[本地执行]运行一个本地脚本文件并回传结果（退出码 + stdout/stderr）。支持 .py(python) / .js|.mjs|.cjs(node) / .ps1(pwsh) / .bat|.cmd(cmd) / .sh(bash)，按扩展名自动选择解释器。适合运行对话中生成的脚本或工作区里已有的脚本。执行前会请求人工审批。")]
    public static async Task<string> RunScript(
        [Description("脚本文件路径。相对路径按 TestStudio 工作区解析，例如 'TestScripts/demo.py'")] string scriptPath,
        [Description("传给脚本的命令行参数（可选），例如 '--input a.csv --verbose'；含空格的参数用双引号包裹")] string arguments = "",
        [Description("超时秒数，默认 120")] int timeoutSeconds = 120)
    {
        if (string.IsNullOrWhiteSpace(scriptPath))
            return "错误：脚本路径不能为空。";

        string full;
        try
        {
            full = Path.GetFullPath(Path.IsPathRooted(scriptPath)
                ? scriptPath
                : Path.Combine(WorkspaceRoot, scriptPath));
        }
        catch (Exception ex)
        {
            return $"错误：脚本路径无效 - {ex.Message}";
        }

        if (!File.Exists(full))
            return $"错误：脚本不存在 - {full}";

        var interpreter = ResolveInterpreter(full);
        if (interpreter is null)
        {
            return $"错误：不支持的脚本类型 [{Path.GetExtension(full)}]。当前支持：" +
                   string.Join(", ", InterpreterMap.Keys.OrderBy(k => k, StringComparer.OrdinalIgnoreCase));
        }

        var (exe, prefix) = interpreter.Value;
        var args = new List<string>(prefix) { full };
        args.AddRange(SplitArguments(arguments));

        string workDir = Path.GetDirectoryName(full) ?? WorkspaceRoot;

        LogService.Instance.AddLog("BuiltinTools", $"[RunScript] {Path.GetFileName(full)} ← {exe}", "step");

        // forceUtf8:脚本解释器(python / node / pwsh7)输出都是 UTF-8,
        // 统一按 UTF-8 解码;PYTHONIOENCODING 对非 python 进程无副作用.
        return await ExecuteProcessAsync(exe, args, workDir, timeoutSeconds, forceUtf8: true);
    }

    [Description("[本地执行]在本地工作区执行一条命令行（如 'python xx.py'、'node xx.js'、'pip install -r requirements.txt'、'git status'），返回退出码 + stdout/stderr。与 RunScript 的区别：这里直接给完整命令行，由你自己写解释器名。工作目录默认 TestStudio 工作区。执行前会请求人工审批。")]
    public static async Task<string> RunShellCommand(
        [Description("要执行的完整命令行，例如 'python 数据清洗.py --input a.csv' 或 'node scripts/build.js'")] string command,
        [Description("工作目录。留空则使用 TestStudio 工作区；相对路径按工作区解析")] string workingDirectory = "",
        [Description("超时秒数，默认 120")] int timeoutSeconds = 120)
    {
        if (string.IsNullOrWhiteSpace(command))
            return "错误：命令不能为空。";

        string workDir;
        try { workDir = ResolveWorkingDirectory(workingDirectory); }
        catch (Exception ex) { return $"错误：工作目录无效 - {ex.Message}"; }

        bool isWindows = RuntimeInformation.IsOSPlatform(OSPlatform.Windows);
        var shell = ResolveExecutable(isWindows ? "cmd" : "bash") ?? (isWindows ? "cmd.exe" : "/bin/bash");

        // Windows:先把 cmd 代码页切到 UTF-8(chcp 65001),再执行命令.
        // 这样 cmd 内建命令与 python/node 的输出编码一致,stdout 统一按 UTF-8 解码不乱码.
        // ★ 必须走 rawArguments:cmd 的 /c + 二次加引号会被 cmd 的引号剥离规则破坏.
        LogService.Instance.AddLog("BuiltinTools", $"[RunShellCommand] {command}", "step");

        return isWindows
            ? await ExecuteProcessAsync(shell, null, workDir, timeoutSeconds,
                                        forceUtf8: true, rawArguments: $"/c chcp 65001>nul & {command}")
            : await ExecuteProcessAsync(shell, new[] { "-c", command }, workDir, timeoutSeconds,
                                        forceUtf8: true);
    }


    [Description("Write a JSON snippet to a file.")]
    public static Task<string> WriteJsonFile(
        [Description("SkillTemplates 目录")] string filePath,
        [Description("The JSON string to write")] string jsonContent)
    {
        var full = Path.IsPathRooted(filePath)
            ? filePath
            : Path.Combine(AppDomain.CurrentDomain.BaseDirectory, filePath);

        // ★ 2026-12-07（G2）：同 create_file —— 绝对路径也必须落在可写根内
        if (Sandbox.SandboxGuard.CheckWrite(full, "WriteJsonFile") is { } denied)
            return Task.FromResult(denied);

        Directory.CreateDirectory(Path.GetDirectoryName(full)!);

        // ★ 2026-12-08（G9）：同 create_file —— 覆盖写前留底，否则改坏了无法回退
        Core.Helpers.FileHistory.Capture(full, null, "WriteJsonFile 覆盖写");

        File.WriteAllText(full, jsonContent, Encoding.UTF8);
        return Task.FromResult($"Written to: {full}");
    }

    // --- MCP 管理工具 ---

    [Description("注册或更新一个 MCP 服务器配置。")]
    public static async Task<string> RegisterMcpServer(
        [Description("服务器名称，例如: chrome-devtools")] string name,
        [Description("启动命令，例如: node")] string command,
        [Description("参数数组，例如: [\"scripts/chrome-devtools-mcp.mjs\", \"--port\", \"9222\"]")] string[] args,
        [Description("环境变量 JSON (可选)")] string envJson = "{}",
        [Description("描述信息")] string description = "由 Agent 自动安装的 MCP 服务器")
    {
        try
        {
            // 1. 查找是否已存在同名 MCP,不存在则创建
            var existing = _storage.GetSkills()
                .FirstOrDefault(s => s.Name == name && s.ImplementationType?.ToUpper() == "MCP");

            var skill = existing ?? new SkillModel
            {
                Id = "skill_mcp_" + Guid.NewGuid().ToString("N")[..8],
                ImplementationType = "MCP",
                IsEnabled = true
            };

            skill.Name = name;
            skill.Description = description;
            skill.McpServer = new McpServerConfig
            {
                Command = command,
                Args = args,
                Transport = "stdio",
                Env = string.IsNullOrWhiteSpace(envJson) ? new() :
                      JsonConvert.DeserializeObject<Dictionary<string, string>>(envJson)
            };

            // 2. 持久化到存储(XML/JSON/DB)
            _storage.SaveSkill(skill);

            // 3. 核心:触发 MCP 服务重载,使新工具立即生效
            if (_mcpService != null)
            {
                await _mcpService.InitializeAsync();
            }

            // ✅ 关键:发布工具变更事件,通知 ChatPanel 重新创建 Agent
            _ea.GetEvent<AgentToolsChangedEvent>().Publish();

            return $"成功：MCP 服务器 [{name}] 已注册并启动。你的工具池已更新，你可以直接调用新工具了。";
        }
        catch (Exception ex)
        {
            return $"错误：注册 MCP 失败 - {ex.Message}";
        }
    }

    [Description("配置变化时，重新初始化 MCP 服务")]
    public static async Task<string> ReloadMcpConfig()
    {
        if (_mcpService is null) return "MCP service not initialized.";
        await _mcpService.InitializeAsync();
        return "MCP  initialized.";
    }


    [Description("列出当前所有 MCP 服务器的状态（名称、ID、是否正在运行）。")]
    public static string ListMcpServers()
    {
        var skills = _storage.GetSkills().Where(s => s.ImplementationType?.ToUpper() == "MCP");
        var statusList = skills.Select(s => new
        {
            s.Id,
            s.Name,
            IsRunning = _mcpService?.IsServerRunning(s.Id) ?? false,
            s.Description
        });
        return JsonConvert.SerializeObject(statusList, Formatting.Indented);
    }

    [Description("操作 MCP 服务器：启动(start)、停止(stop) 或 重启(restart)。")]
    public static async Task<string> ControlMcpServer(
        [Description("服务器的名称或ID")] string nameOrId,
        [Description("操作类型：'start', 'stop', 'restart'")] string action)
    {
        var skill = _storage.GetSkills().FirstOrDefault(s =>
            s.Id == nameOrId || s.Name.Equals(nameOrId, StringComparison.OrdinalIgnoreCase));

        if (skill == null || skill.ImplementationType?.ToUpper() != "MCP")
            return $"错误：找不到名为 [{nameOrId}] 的 MCP 服务器。";

        try
        {
            switch (action.ToLower())
            {
                case "start":
                    await _mcpService!.StartServerAsync(skill);
                    break;
                case "stop":
                    await _mcpService!.StopServerAsync(skill.Id);
                    break;
                case "restart":
                    await _mcpService!.StopServerAsync(skill.Id);
                    await Task.Delay(500);
                    await _mcpService!.StartServerAsync(skill);
                    break;
                default:
                    return "错误：无效的操作。仅支持 start, stop, restart。";
            }

            // 发送事件通知 UI 刷新
            _ea.GetEvent<McpInitializedEvent>().Publish();
            return $"成功：已执行 {action} 操作于 MCP [{skill.Name}]。";
        }
        catch (Exception ex)
        {
            return $"执行失败：{ex.Message}";
        }
    }

    // ══════════════════════════════════════════════════════════════════════════
    // 无头浏览器(2026-10-20):截图 / 操作网页 / 取页面信息
    //
    // 用 Playwright 起一个无头 Chromium(找不到内置内核时回退系统 Edge / Chrome),
    // 全局单例复用同一个 page.所有操作串行(_browserGate),避免并发抢同一个 page.
    // 截图落在 <工作区>/Screenshots 下,返回绝对路径.
    // ══════════════════════════════════════════════════════════════════════════

    /// <summary>
    /// ★ 2026-10-20:截图后的"看图"处理器,由 UI 层在 AgentFactory 初始化时注入
    /// (发布 ShowImageEvent → 应用内 WebView2 查看器).为空(无 UI / 测试环境)时
    /// 退化为系统默认看图程序打开.
    /// </summary>
    internal static Action<string>? ScreenshotViewerHandler;

    private static readonly SemaphoreSlim _browserGate = new(1, 1);
    private static Microsoft.Playwright.IPlaywright? _playwright;
    private static Microsoft.Playwright.IBrowser? _browser;
    private static Microsoft.Playwright.IPage? _page;

    /// <summary>
    /// 当前 page 是不是**我们自己开的**标签页。
    /// <para>复用 9222 时 <see cref="_page"/> 可能是用户正在看的那一页 ——
    /// <c>BrowserClose</c> 关掉它就等于替用户关标签页。</para>
    /// </summary>
    private static bool _ownsPage;

    private static async Task<Microsoft.Playwright.IPage> EnsureBrowserPageAsync()
    {
        if (_page is { IsClosed: false }) return _page;

        _playwright ??= await Microsoft.Playwright.Playwright.CreateAsync();

        // ★★★ 2026-12-06：**优先复用 9222 上的浏览器，而不是再起一个**。
        //
        //   旧实现无条件 LaunchAsync ⇒ 聊天里会出现"三个页面主人"：
        //     · `Navigate`（PlaywrightTools）作用在协同页上
        //     · `BrowserGetText`（本类）作用在自己新起的无头浏览器上
        //     · `BrowserReadText`（BrowserCoDriveTools）作用在协同页上
        //   于是"打开 example.com 再读文本"读到的是另一个浏览器的空白页；
        //   Linux/TUI 上更直接 —— 没有 headless shell，`BrowserGetText` 必然失败
        //   （128 实测：Navigate 成功 HTTP 200，紧接着 BrowserGetText 报"未找到可用的浏览器内核"）。
        //
        //   现在：先 ConnectOverCDP(9222)；连不上才回退到自起（行为与旧实现一致）。
        if (_browser is not { IsConnected: true })
            _browser = await ConnectOrLaunchAsync(_playwright);

        // 复用已有页面，而不是新开一个空白标签 —— 新开标签等于把刚导航的页丢在一边
        var existing = PickExistingPage(_browser);
        if (existing is not null)
        {
            _page = existing;
            _ownsPage = false;
            return _page;
        }

        _page = await _browser.NewPageAsync(new Microsoft.Playwright.BrowserNewPageOptions
        {
            ViewportSize = new() { Width = 1440, Height = 900 },
        });
        _ownsPage = true;
        return _page;
    }

    /// <summary>连 9222（执行链/协同用的那个浏览器），连不上再自起。</summary>
    private static async Task<Microsoft.Playwright.IBrowser> ConnectOrLaunchAsync(
        Microsoft.Playwright.IPlaywright pw)
    {
        try
        {
            return await pw.Chromium.ConnectOverCDPAsync(
                Core.Services.BrowserEngineManager.Endpoint,
                new Microsoft.Playwright.BrowserTypeConnectOverCDPOptions { Timeout = 3_000 });
        }
        catch { /* 9222 上没有浏览器（桌面未开调试端口 / TUI 冷启动）：回退到自起 */ }

        return await LaunchBrowserWithFallbackAsync(pw);
    }

    /// <summary>挑一个已有页面：优先非内部页（devtools/扩展/空白），否则退第一个还活着的。</summary>
    private static Microsoft.Playwright.IPage? PickExistingPage(Microsoft.Playwright.IBrowser browser)
    {
        var pages = browser.Contexts.SelectMany(c => c.Pages).ToList();
        if (pages.Count == 0) return null;

        return pages.FirstOrDefault(p => !IsInternalPageUrl(p.Url))
               ?? pages.FirstOrDefault(p => !p.IsClosed);

        static bool IsInternalPageUrl(string? url)
        {
            if (string.IsNullOrWhiteSpace(url)) return true;
            return url.StartsWith("devtools://", StringComparison.OrdinalIgnoreCase)
                || url.StartsWith("chrome-extension://", StringComparison.OrdinalIgnoreCase)
                || url.StartsWith("extension://", StringComparison.OrdinalIgnoreCase)
                || url == "about:blank";
        }
    }

    /// <summary>启动无头浏览器:内置 Chromium → 系统 Edge → 系统 Chrome.</summary>
    private static async Task<Microsoft.Playwright.IBrowser> LaunchBrowserWithFallbackAsync(
        Microsoft.Playwright.IPlaywright pw)
    {
        var errors = new List<string>();
        foreach (var channel in new[] { null, "msedge", "chrome" })
        {
            try
            {
                return await pw.Chromium.LaunchAsync(new Microsoft.Playwright.BrowserTypeLaunchOptions
                {
                    Headless = true,
                    Channel = channel,
                    Args = ["--disable-blink-features=AutomationControlled"],
                });
            }
            catch (Exception ex)
            {
                errors.Add($"{(channel ?? "bundled")}: {ex.Message.Split('\n')[0]}");
            }
        }

        throw new InvalidOperationException(
            "未找到可用的浏览器内核（内置 Chromium / Edge / Chrome 均启动失败）。" +
            "可在命令行执行 `npx playwright install chromium` 安装内置内核。详情：" +
            string.Join(" | ", errors));
    }

    [Description("打开网页（优先复用已在运行的浏览器，没有才自起）。返回页面标题、最终 URL、HTTP 状态与正文摘要。后续 BrowserScreenshot / BrowserClick / BrowserGetText 都作用于这个页面。")]
    public static async Task<string> BrowserOpen(
        [Description("网址，例如 https://example.com 或 www.example.com")] string url)
    {
        if (string.IsNullOrWhiteSpace(url)) return "错误：url 不能为空。";
        if (!url.StartsWith("http", StringComparison.OrdinalIgnoreCase))
            url = "https://" + url.TrimStart('/');

        await _browserGate.WaitAsync();
        try
        {
            var page = await EnsureBrowserPageAsync();
            var resp = await page.GotoAsync(url, new Microsoft.Playwright.PageGotoOptions
            {
                WaitUntil = Microsoft.Playwright.WaitUntilState.DOMContentLoaded,
                Timeout = 30000,
            });
            await page.WaitForTimeoutAsync(400);   // 给首屏脚本一点渲染时间

            var title = await page.TitleAsync();
            var body = "";
            try
            {
                body = (await page.InnerTextAsync("body",
                    new Microsoft.Playwright.PageInnerTextOptions { Timeout = 5000 })).Trim();
            }
            catch { /* body 取不到不影响打开 */ }
            if (body.Length > 800) body = body[..800] + "…";

            return $"已打开：{title}\nURL: {page.Url}\nHTTP: {resp?.Status.ToString() ?? "?"}\n" +
                   $"--- 正文摘要 ---\n{(body.Length == 0 ? "(空)" : body)}";
        }
        catch (Exception ex)
        {
            return "错误：打开失败 - " + ex.Message;
        }
        finally { _browserGate.Release(); }
    }

    [Description("对当前页面截图并保存为 PNG（默认整页，含滚动区域）。保存后在应用内图片查看器（WebView2，可缩放）中打开，并返回可直接嵌进回复的 Markdown 图片语法（file:/// 形式，聊天里能渲染）。")]
    public static async Task<string> BrowserScreenshot(
        [Description("文件名（可选），留空自动按时间生成；相对路径保存到工作区 Screenshots 目录")] string fileName = "",
        [Description("是否整页截图（含滚动区域），默认 true")] bool fullPage = true,
        [Description("保存后是否自动打开图片查看，默认 true；连续截多张时可传 false 避免反复弹窗")] bool openInViewer = true)
    {
        await _browserGate.WaitAsync();
        try
        {
            var page = await EnsureBrowserPageAsync();
            var dir = Path.Combine(WorkspaceRoot, "Screenshots");
            Directory.CreateDirectory(dir);

            var name = string.IsNullOrWhiteSpace(fileName)
                ? $"shot_{DateTime.Now:yyyyMMdd_HHmmss_fff}.png"
                : fileName.Trim();
            if (!name.EndsWith(".png", StringComparison.OrdinalIgnoreCase)) name += ".png";
            var full = Path.IsPathRooted(name) ? name : Path.Combine(dir, name);
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);

            await page.ScreenshotAsync(new Microsoft.Playwright.PageScreenshotOptions
            {
                Path = full,
                FullPage = fullPage,
            });
            var kb = new FileInfo(full).Length / 1024;

            bool opened = false;
            if (openInViewer)
            {
                // 优先应用内 WebView2 查看器(不跳出);无 UI 注入时退化为系统默认看图
                Core.Helpers.AgentDebugLog.Write("ShotViewer",
                    $"准备看图：handler={(ScreenshotViewerHandler != null ? "已注入" : "未注入→退化为系统看图")}, file={full}");
                LogService.Instance.AddLog("BuiltinTools",
                    $"截图查看：handler={(ScreenshotViewerHandler != null ? "已注入" : "未注入（将退化为系统看图）")}", "step");
                if (ScreenshotViewerHandler != null)
                {
                    try { ScreenshotViewerHandler(full); opened = true; }
                    catch (Exception ex)
                    {
                        Core.Helpers.AgentDebugLog.Write("ShotViewer", $"handler 抛异常: {ex.GetType().Name}: {ex.Message}");
                        LogService.Instance.AddLog("BuiltinTools", $"截图查看 handler 抛异常: {ex.Message}", "error");
                    }
                }
                if (!opened)
                {
                    Core.Helpers.AgentDebugLog.Write("ShotViewer", "走系统默认看图 fallback");
                    try { Process.Start(new ProcessStartInfo(full) { UseShellExecute = true }); opened = true; }
                    catch { /* 看图程序打开失败不影响截图本身 */ }
                }
            }

            // ★ file:/// 形式的绝对 URI 才能在聊天的 MarkdownViewer 里渲染成图片
            //   (裸盘符路径 Image.Source=null,实测);模型回复中嵌这段即可显示截图.
            var mdUri = "file:///" + full.Replace('\\', '/');
            return $"截图已保存：{full}（{kb} KB，{(fullPage ? "整页" : "视口")}）\n" +
                   $"{(opened ? "已在默认看图程序中打开。" : "（未自动打开）")}\n" +
                   $"MarkdownImage=![网页截图]({mdUri})";
        }
        catch (Exception ex)
        {
            return "错误：截图失败 - " + ex.Message;
        }
        finally { _browserGate.Release(); }
    }

    [Description("在当前页面点击元素（CSS 选择器，如 '#login'、'button[type=submit]'）。")]
    public static async Task<string> BrowserClick(
        [Description("CSS 选择器或 Playwright 选择器")] string selector)
    {
        if (string.IsNullOrWhiteSpace(selector)) return "错误：selector 不能为空。";
        await _browserGate.WaitAsync();
        try
        {
            var page = await EnsureBrowserPageAsync();
            await page.ClickAsync(selector, new Microsoft.Playwright.PageClickOptions { Timeout = 10000 });
            await page.WaitForTimeoutAsync(300);
            return $"已点击 {selector}（当前 URL: {page.Url}）";
        }
        catch (Exception ex) { return $"错误：点击失败 - {ex.Message}"; }
        finally { _browserGate.Release(); }
    }

    [Description("在当前页面向输入框填值，可选回车提交。")]
    public static async Task<string> BrowserType(
        [Description("输入框的 CSS 选择器")] string selector,
        [Description("要填入的文本")] string text,
        [Description("填完是否按回车（搜索框常用），默认 false")] bool pressEnter = false)
    {
        if (string.IsNullOrWhiteSpace(selector)) return "错误：selector 不能为空。";
        await _browserGate.WaitAsync();
        try
        {
            var page = await EnsureBrowserPageAsync();
            await page.FillAsync(selector, text ?? "", new Microsoft.Playwright.PageFillOptions { Timeout = 10000 });
            if (pressEnter)
            {
                await page.PressAsync(selector, "Enter");
                await page.WaitForTimeoutAsync(600);
            }
            return $"已填入 {selector}{(pressEnter ? " 并回车" : "")}（当前 URL: {page.Url}）";
        }
        catch (Exception ex) { return $"错误：输入失败 - {ex.Message}"; }
        finally { _browserGate.Release(); }
    }

    [Description("获取当前页面（或指定元素）的可见文本。用于读取网页内容。")]
    public static async Task<string> BrowserGetText(
        [Description("CSS 选择器，默认 body 全文")] string selector = "body",
        [Description("最多返回多少字符，默认 4000")] int maxChars = 4000)
    {
        await _browserGate.WaitAsync();
        try
        {
            var page = await EnsureBrowserPageAsync();
            var text = (await page.InnerTextAsync(
                string.IsNullOrWhiteSpace(selector) ? "body" : selector,
                new Microsoft.Playwright.PageInnerTextOptions { Timeout = 10000 })).Trim();
            if (maxChars <= 0) maxChars = 4000;
            if (text.Length > maxChars) text = text[..maxChars] + $"…（已截断，共 {text.Length} 字符）";
            return string.IsNullOrEmpty(text) ? "(该元素没有可见文本)" : text;
        }
        catch (Exception ex) { return $"错误：取文本失败 - {ex.Message}"; }
        finally { _browserGate.Release(); }
    }

    [Description("在当前页面执行 JavaScript 并返回结果（需要审批）。适合抓结构化数据、读属性、滚动页面。")]
    public static async Task<string> BrowserEval(
        [Description("JavaScript 表达式或语句，例如 document.title 或 JSON.stringify([...document.querySelectorAll('a')].map(a=>a.href))")] string script)
    {
        if (string.IsNullOrWhiteSpace(script)) return "错误：script 不能为空。";
        await _browserGate.WaitAsync();
        try
        {
            var page = await EnsureBrowserPageAsync();
            var result = await page.EvaluateAsync<object?>(script);
            var json = result is null ? "null" : JsonConvert.SerializeObject(result);
            if (json.Length > 8000) json = json[..8000] + "…";
            return json;
        }
        catch (Exception ex) { return $"错误：执行 JS 失败 - {ex.Message}"; }
        finally { _browserGate.Release(); }
    }

    [Description("关闭无头浏览器并释放资源。任务结束时建议调用。")]
    public static async Task<string> BrowserClose()
    {
        await _browserGate.WaitAsync();
        try
        {
            // 只关自己开的标签：复用 9222 时 _page 可能是用户正在看的那一页
            if (_page != null)
            {
                if (_ownsPage) { try { await _page.CloseAsync(); } catch { } }
                _page = null;
                _ownsPage = false;
            }
            if (_browser != null) { try { await _browser.CloseAsync(); } catch { } _browser = null; }
            if (_playwright != null) { try { _playwright.Dispose(); } catch { } _playwright = null; }
            return "浏览器已关闭。";
        }
        finally { _browserGate.Release(); }
    }

    // ══════════════════════════════════════════════════════════════════════════
    // Python 运行环境隔离(2026-10-20;2026-11-18 按审计第 7 条把边界写实)
    //
    // 它**能**做的:一次性临时目录 + 环境变量白名单(不带凭据) + HOME/TEMP 指向沙箱
    //   + 不加载用户 site-packages + 超时杀进程树 + 作业对象收容 + 输出截断.
    //
    // 它**做不到**(别再暗示它做到了):文件系统隔离与网络隔离.同用户,同文件系统,同网络,
    //   代码能读写工作区外的文件,能发请求.真需要隔离只有两条路:远程主机执行
    //   (RemoteHostExec) 或容器/虚拟机;本仓不做 AppContainer 级别的接线
    //   (探针在本机 7 分钟无输出,不可作为可依赖的执行器 —— 见审计文档 §6.11).
    // ══════════════════════════════════════════════════════════════════════════

    [Description("在一次性临时目录里运行 Python 代码（环境变量白名单、不加载用户包、超时杀进程树、输出截断），不污染工作区。"
        + "★ 这是**运行环境隔离，不是操作系统沙箱**：代码仍能读写工作区外的文件、仍能联网。"
        + "要真隔离请用远程主机执行（RemoteHostExec）或容器。返回退出码、stdout/stderr、目录与产物文件。")]
    public static async Task<string> RunPythonSandbox(
        [Description("完整的 Python 脚本内容（可直接读写当前目录的文件）")] string code,
        [Description("超时秒数，默认 60，范围 5~300")] int timeoutSeconds = 60)
    {
        if (string.IsNullOrWhiteSpace(code)) return "错误：code 不能为空。";

        var python = ResolveExecutable("python") ?? ResolveExecutable("python3") ?? ResolveExecutable("py");
        if (python is null)
            return "错误：未找到 python 解释器（PATH 上没有 python/python3/py）。请先安装 Python 或配置 PATH。";

        timeoutSeconds = Math.Clamp(timeoutSeconds, 5, 300);

        // ★ 2026-11-15(沙箱策略):本工具的本质是"往临时目录写脚本再执行",
        //   在 read-only 档下必然违反策略 —— 明确拒绝,而不是偷偷绕开策略.
        var sandboxPolicy = Sandbox.SandboxPolicy.Current;
        if (sandboxPolicy.Mode == Sandbox.SandboxMode.ReadOnly)
            return "错误：当前沙箱策略为 read-only（logs/sandbox.txt），而 RunPythonSandbox 需要写入临时目录，已拒绝执行。"
                   + "需要跑脚本请让用户把 mode 改为 workspace-write。";

        var dir = Sandbox.AgentSandboxTemp.CreateScope();
        var scriptPath = Path.Combine(dir, "main.py");
        await File.WriteAllTextAsync(scriptPath, code, new UTF8Encoding(false));

        var psi = new ProcessStartInfo(python);
        ProcessContract.Apply(psi, dir);
        // ★ 2026-11-29：只给子进程 `-X utf8` 不够 —— 读取端也要钉 UTF-8，否则「回归」变「鍥炲綊」。
        //   这里能钉死是因为子进程是**我们自己拉起的 python**，输出确定是 UTF-8；
        //   走外部解释器（cmd 等）的路径必须用 ProcessContract.Decode 按内容探测。
        psi.StandardOutputEncoding = Encoding.UTF8;
        psi.StandardErrorEncoding = Encoding.UTF8;
        // -E 忽略 PYTHON* 环境变量;-s 不加载用户 site-packages;-X utf8 统一编码
        psi.ArgumentList.Add("-E");
        psi.ArgumentList.Add("-s");
        psi.ArgumentList.Add("-X");
        psi.ArgumentList.Add("utf8");
        psi.ArgumentList.Add("main.py");

        // 环境白名单:只给运行必需变量,凭据一个都不传(见 Sandbox/ChildEnvironment)
        psi.Environment.Clear();
        foreach (var pair in Sandbox.ChildEnvironment.Build(dir))
        {
            if (pair.Value is not null) psi.Environment[pair.Key] = pair.Value;
        }

        var sw = Stopwatch.StartNew();
        using var proc = Process.Start(psi)!;
        ProcessContract.CloseStdin(proc);   // 契约①：子进程看到 EOF，而不是一个坏句柄
        // ★ 2026-11-15:同一套收容语义.Python 最典型的漏网进程是 multiprocessing / subprocess 起的子解释器.
        using var sandbox = TryAttachSandbox(proc, "RunPythonSandbox", out var pythonSandboxError);
        if (pythonSandboxError is not null) return pythonSandboxError;
        var outTask = proc.StandardOutput.ReadToEndAsync();
        var errTask = proc.StandardError.ReadToEndAsync();

        bool timedOut = false;
        using (var cts = new CancellationTokenSource(TimeSpan.FromSeconds(timeoutSeconds)))
        {
            try { await proc.WaitForExitAsync(cts.Token); }
            catch (OperationCanceledException)
            {
                timedOut = true;
                try { proc.Kill(entireProcessTree: true); } catch { }
            }
        }
        sw.Stop();

        var stdout = await outTask;
        var stderr = await errTask;
        if (stdout.Length > 8000) stdout = stdout[..8000] + "…（输出已截断）";
        if (stderr.Length > 8000) stderr = stderr[..8000] + "…（输出已截断）";

        var produced = Directory.GetFiles(dir, "*", SearchOption.AllDirectories)
            .Where(f => !f.EndsWith("main.py", StringComparison.OrdinalIgnoreCase))
            .Select(f => $"{Path.GetRelativePath(dir, f)}（{new FileInfo(f).Length / 1024.0:F1} KB）")
            .ToList();

        var sb = new StringBuilder();
        sb.AppendLine(timedOut
            ? $"超时：超过 {timeoutSeconds} 秒已终止进程树（耗时 {sw.Elapsed.TotalSeconds:F1}s）"
            : $"退出码：{proc.ExitCode}（耗时 {sw.Elapsed.TotalSeconds:F1}s）");
        sb.AppendLine($"沙箱目录:{dir}");
        // ★ 2026-11-18:每次运行都把边界写明一次.只写在工具描述里没用 ——
        //   模型(和读日志的人)看到的往往是**返回文本**,而不是描述.
        sb.AppendLine("边界:环境变量白名单 + 临时目录 + 进程树收容;**无文件系统/网络隔离**");
        sb.AppendLine("--- stdout ---");
        sb.AppendLine(string.IsNullOrWhiteSpace(stdout) ? "(空)" : stdout.TrimEnd());
        if (!string.IsNullOrWhiteSpace(stderr))
        {
            sb.AppendLine("--- stderr ---");
            sb.AppendLine(stderr.TrimEnd());
        }
        if (produced.Count > 0)
        {
            sb.AppendLine("--- 产物文件 ---");
            sb.AppendLine(string.Join("\n", produced));
        }
        return sb.ToString();
    }

    // --- Skill 管理工具 ---

    [Description("列出工作区中所有的自定义技能（Python/JS/PowerShell等）及其启用状态。")]
    public static string ListSkills()
    {
        var all = _storage.GetSkills().Where(s => s.ImplementationType?.ToUpper() != "MCP");
        // ★ 2026-10-23 工具面审计:① 只列启用技能(禁用技能对 AI 是噪音,原实现全列);
        //   ② 标注含 scripts/ 可执行脚本(SkillModel 无此字段,从 SkillLibrary 扫描结果补)——
        //   AI 需要知道电气 skill 有 scaffold/build 等脚本可跑,否则会以为只能读文档.
        var scriptSkills = SkillLibrary.ScanInstalled(_storage)
            .Where(i => i.HasScripts)
            .Select(i => i.Name)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var disabledCount = all.Count(s => !s.IsEnabled);
        var list = all.Where(s => s.IsEnabled).Select(s => new
        {
            s.Id,
            s.Name,
            s.IsEnabled,
            Type = s.ImplementationType,
            Source = s.IsBuiltin ? "内置（只读引用）" : "本地",
            Version = s.Version,
            s.Description,
            HasExecutableScripts = scriptSkills.Contains(s.Name),
        });
        var json = JsonConvert.SerializeObject(list, Formatting.Indented);
        return disabledCount > 0 ? json + $"\n（另有 {disabledCount} 个已禁用技能未列出；需要时用 set_skill_enabled 启用）" : json;
    }

    [Description("启用或禁用指定的技能。禁用后的技能将不再被 Agent 加载。")]
    public static string SetSkillEnabled(
        [Description("技能的名称或ID")] string nameOrId,
        [Description("是否启用")] bool enabled)
    {
        var skill = _storage.GetSkills().FirstOrDefault(s =>
            s.Id == nameOrId || s.Name.Equals(nameOrId, StringComparison.OrdinalIgnoreCase));

        if (skill == null) return $"错误：找不到技能 [{nameOrId}]。";

        skill.IsEnabled = enabled;
        _storage.SaveSkill(skill);

        // 触发工具变更事件,这样 Agent 下一次对话会重新构建工具集
        _ea.GetEvent<AgentToolsChangedEvent>().Publish();

        return $"成功：技能 [{skill.Name}] 已{(enabled ? "启用" : "禁用")}。注意：这可能需要刷新 Agent 会话才能生效。";
    }

    // ── 技能库安装(2026-10-19)─────────────────────────────────────────────
    // 供自然语言安装:"把这个技能装上" → 用户给目录/给 SKILL.md 内容都能装.
    // 装完发 SkillsChangedEvent → ChatPanel 重建 Agent → 新技能即刻生效.

    [Description("把本地一个技能目录安装进技能库。目录内必须含 SKILL.md，frontmatter 需有 name/description 且 name 与目录名一致。同名技能已存在时默认拒绝，传 overwrite=true 才替换。")]
    public static string InstallSkill(
        [Description("技能源目录的绝对路径（含 SKILL.md）")] string sourcePath,
        [Description("是否覆盖已存在的同名技能")] bool overwrite = false)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(sourcePath) || !Directory.Exists(sourcePath))
                return $"错误：源目录不存在 [{sourcePath}]。";

            var mdPath = Path.Combine(sourcePath, "SKILL.md");
            if (!File.Exists(mdPath))
                return $"错误：[{sourcePath}] 下没有 SKILL.md，不是有效的技能目录。";

            if (!SkillLibrary.TryParseFrontmatter(File.ReadAllText(mdPath), out var name, out var desc, out var srcVersion))
                return "错误：SKILL.md frontmatter 缺少 name 或 description（两者都是必填）。";

            var nameErr = SkillLibrary.ValidateName(name);
            if (nameErr != null) return "错误：" + nameErr;

            if (!name.Equals(Path.GetFileName(sourcePath.TrimEnd('/', '\\')), StringComparison.OrdinalIgnoreCase))
                return $"错误：frontmatter name [{name}] 与目录名 [{Path.GetFileName(sourcePath)}] 不一致（框架按目录名装载）。";

            var root = SkillLibrary.ResolveRoot(_storage);
            Directory.CreateDirectory(root);
            var dest = Path.Combine(root, name);

            if (Directory.Exists(dest))
            {
                if (!overwrite)
                    return $"错误：技能库已存在同名技能 [{name}]（{dest}）。确认要替换请传 overwrite=true。";
                Directory.Delete(dest, true);
            }

            var shadowsBuiltin = SkillLibrary.HasBuiltinCounterpart(name);
            CopyDirectory(sourcePath, dest);
            SkillLibrary.WriteBaseline(dest, new SkillLibrary.SkillBaseline
            {
                Name = name,
                Version = srcVersion,
                Origin = "installed",
                WrittenAt = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"),
                Files = SkillLibrary.FingerprintDir(dest),
            });

            _ea.GetEvent<SkillsChangedEvent>().Publish();
            LogService.Instance.AddLog("SkillInstall", $"技能已安装到技能库: {name} -> {dest}", "success");
            return $"成功：技能 [{name}] 已安装到技能库\n路径: {dest}\n描述: {desc}\n已触发 Agent 重建，新技能即刻生效。"+ (shadowsBuiltin ? "\n提示：发行库里有同名内置技能，这份本地副本会压住它生效；卸载本副本即回落内置版本。" : "");
        }
        catch (Exception ex)
        {
            return $"错误：安装失败 — {ex.Message}";
        }
    }

    [Description("按用户提供的 SKILL.md 内容在技能库创建新技能（自然语言安装入口：用户贴一段技能文档就能装）。内容可不含 frontmatter，工具会用 name/description 自动补头；已含则校验 name 一致。同名已存在时默认拒绝。")]
    public static string CreateSkill(
        [Description("技能名（kebab-case，如 my-skill）")] string name,
        [Description("技能用途描述（写进 frontmatter description，说明何时触发）")] string description,
        [Description("SKILL.md 正文（不含 frontmatter 亦可）")] string skillMarkdown,
        [Description("是否覆盖已存在的同名技能")] bool overwrite = false)
    {
        try
        {
            var nameErr = SkillLibrary.ValidateName(name);
            if (nameErr != null) return "错误：" + nameErr;
            if (string.IsNullOrWhiteSpace(description))
                return "错误：description 不能为空（它决定技能何时被触发）。";
            if (string.IsNullOrWhiteSpace(skillMarkdown))
                return "错误：skillMarkdown（SKILL.md 正文）不能为空。";

            var root = SkillLibrary.ResolveRoot(_storage);
            Directory.CreateDirectory(root);
            var dest = Path.Combine(root, name.Trim());
            var mdPath = Path.Combine(dest, "SKILL.md");

            if (Directory.Exists(dest))
            {
                if (!overwrite)
                    return $"错误：技能库已存在同名技能 [{name}]（{dest}）。确认要替换请传 overwrite=true。";
                Directory.Delete(dest, true);
            }
            Directory.CreateDirectory(dest);

            // 内容自带 frontmatter → 校验 name 一致后用原样;否则自动补头
            var finalMd = skillMarkdown;
            if (SkillLibrary.TryParseFrontmatter(skillMarkdown, out var fmName, out _))
            {
                if (!fmName.Equals(name.Trim(), StringComparison.OrdinalIgnoreCase))
                    return $"错误：正文 frontmatter 的 name [{fmName}] 与参数 name [{name}] 不一致。";
            }
            else
            {
                finalMd = $"---\nname: {name.Trim()}\ndescription: {description.Trim()}\n---\n\n" +
                          skillMarkdown.TrimStart('\uFEFF', '\r', '\n');
            }

            File.WriteAllText(mdPath, finalMd, new UTF8Encoding(false));
            // 基线 Origin="installed":这份是用户主动写的同名技能,启动迁移必须让它一直压住内置版本
            SkillLibrary.WriteBaseline(dest, new SkillLibrary.SkillBaseline
            {
                Name = name.Trim(),
                Version = "",
                Origin = "installed",
                WrittenAt = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"),
                Files = SkillLibrary.FingerprintDir(dest),
            });

            _ea.GetEvent<SkillsChangedEvent>().Publish();
            LogService.Instance.AddLog("SkillInstall", $"技能已创建: {name} -> {mdPath}", "success");
            return $"成功：技能 [{name}] 已创建\n路径: {mdPath}\n已触发 Agent 重建，新技能即刻生效。" +
                   (SkillLibrary.HasBuiltinCounterpart(name.Trim())
                       ? "\n提示：发行库里有同名内置技能，这份本地版本压住它生效；删掉本副本即回落内置版本。"
                       : "") +
                   (skillMarkdown.Contains("scripts/") ? "\n提示：正文引用了 scripts/，记得用 CreateSkill 之外的方式把脚本文件一并放进去（或改用 InstallSkill 装整个目录）。" : "");
        }
        catch (Exception ex)
        {
            return $"错误：创建失败 — {ex.Message}";
        }
    }

    [Description("从技能库卸载（删除）工作区里的文件型技能副本。内置技能不复制进工作区，删掉本地副本只会回落到发行库里的内置版本、不会消失；内置版本要停用请用 SetSkillEnabled。")]
    public static string UninstallSkill(
        [Description("要卸载的技能名")] string name)
    {
        try
        {
            var nameErr = SkillLibrary.ValidateName(name);
            if (nameErr != null) return "错误：" + nameErr;

            var root = SkillLibrary.ResolveRoot(_storage);
            var dest = Path.Combine(root, name.Trim());
            if (!Directory.Exists(dest))
            {
                // 内置技能不复制进工作区,本地没有副本可删 —— 只能禁用
                if (SkillLibrary.HasBuiltinCounterpart(name.Trim()))
                    return $"内置技能 [{name}] 是只读引用（不占工作区空间），没有本地副本可删。" +
                           "要停用请用 SetSkillEnabled(name, false)；要改它请用 CreateSkill/InstallSkill 装一份同名本地副本压住内置版本。";

                var jsonSkill = _storage.GetSkills().FirstOrDefault(s =>
                    s.Name.Equals(name.Trim(), StringComparison.OrdinalIgnoreCase));
                return jsonSkill != null
                    ? $"错误：[{name}] 不是文件型技能，而是 JSON 动态技能——请用 SetSkillEnabled 禁用，或到「AI工具管理」删除。"
                    : $"错误：技能库中找不到技能 [{name}]（{dest}）。";
            }

            Directory.Delete(dest, true);
            _ea.GetEvent<SkillsChangedEvent>().Publish();
            LogService.Instance.AddLog("SkillInstall", $"技能已卸载: {name}", "alert");
            return $"成功：技能 [{name}] 已从技能库卸载（{dest}）。已触发 Agent 重建。" +
                   (SkillLibrary.HasBuiltinCounterpart(name.Trim())
                       ? "\n本地副本已删除，该技能自动回落到内置版本（要彻底停用请 SetSkillEnabled）。"
                       : "");
        }
        catch (Exception ex)
        {
            return $"错误：卸载失败 — {ex.Message}";
        }
    }

    private static void CopyDirectory(string src, string dst)
    {
        Directory.CreateDirectory(dst);
        foreach (var file in Directory.GetFiles(src))
            File.Copy(file, Path.Combine(dst, Path.GetFileName(file)), true);
        foreach (var dir in Directory.GetDirectories(src))
            CopyDirectory(dir, Path.Combine(dst, Path.GetFileName(dir)));
    }


    //内置工具:文件操作

    // ── create_file
    [Description("在分类目录下创建文件（测试用例、测试计划、Markdown 报告等）")]
    public static async Task<string> CreateFile(
        [Description("文件名（带后缀），如: 登录测试.md")] string path,
        [Description("所属分类文件夹")] string category,
        [Description("文件完整内容")] string content,
        [Description("true=追加到文件末尾（分块写大文件用）；false/留空=覆盖写。追加模式不弹编辑器")] string append = "")
    {
        return await ExecuteFileToolAsync("create_file",
            new() { ["path"] = path, ["category"] = category, ["content"] = content, ["append"] = append });
    }

    // ── edit_file
    //
    // ★★★ 2026-12-08（A1）：**精确替换工具**。
    //
    // <para><b>为什么必须有</b>：在此之前，改一个已存在文件只有三条路 ——
    // ① <c>CreateFile</c> 整文件覆盖（模型被迫把整篇重写一遍：输出预算被吃满、
    //   一次没写全就截断成半截文件、而且改坏的可能是它没打算动的那段）；
    // ② 写脚本去 sed/替换（多一次 shell 审批 + 多一次模型往返）；
    // ③ 追加模式（只能往后加，改不了中间）。编辑现有文件是编码类任务里最高频的动作，
    // 这是 Claude Code 13 项工具覆盖核对里唯一的体验缺口（Edit）。</para>
    //
    // <para><b>三条硬约束</b>：① <c>oldText</c> 必须**唯一匹配**，多处命中默认拒绝
    // （报行号，让模型补上下文），避免"本意改第 3 处、结果改了第 1 处"；
    // ② 审批/留底复用既有链路（<c>ApprovalRequiredAIFunction</c> + <c>FileHistory.Capture</c>），
    // 不另起一套；③ 分类目录边界不动 —— 仍然只能改"分类目录内的文本文件"。</para>
    [Description("修改已有文件里的一段文本（改文件优先用它，不要用 CreateFile 整文件覆盖）。"
        + "oldText 必须与文件中现有内容**逐字一致**（缩进/空行也要一致，直接从 read_file 的结果里复制最稳）；"
        + "默认要求唯一匹配：命中多处会拒绝并报出行号，确认要全部替换时再传 replaceAll=true。"
        + "newText 传空字符串表示删除这段。改前自动留底，可用 ListFileHistory/RestoreFileVersion 回退。")]
    public static async Task<string> EditFile(
        [Description("所属分类文件夹")] string category,
        [Description("文件名（带后缀），如: 登录测试.md；也支持 \"分类/文件名\" 写法")] string path,
        [Description("要被替换的原文（必须逐字一致）")] string oldText,
        [Description("替换成的新文本；空字符串表示删除这段")] string newText,
        [Description("true=替换全部匹配；默认 false（多处匹配直接拒绝）")] bool replaceAll = false)
    {
        return await ExecuteEditFileAsync(category, path, oldText, newText, replaceAll);
    }

    /// <summary>
    /// 精确替换的**纯逻辑**（无 IO、无 DI）：输入输出一律按 LF 比对，
    /// 便于单测与负向验证（"歧义匹配必须红"）。
    /// </summary>
    /// <returns>
    /// <c>Updated</c>=替换后的全文（失败为 null）；<c>Error</c>=给模型看的错误说明；
    /// <c>Count</c>=命中次数；<c>Line</c>=首次命中的 1 基行号。
    /// </returns>
    internal static (string? Updated, string Error, int Count, int Line) ApplyTextEdit(
        string content, string oldText, string newText, bool replaceAll)
    {
        if (string.IsNullOrEmpty(oldText))
            return (null, "错误: oldText 为空。新建文件用 CreateFile；整文件重写也用 CreateFile。", 0, 0);

        // read_file 读出来的就是 LF 规范化的文本，模型复制过来的 oldText 也是 LF；
        // 这里两边都过一遍规范化，避免"看着一样、字节不同"（CRLF / 全角空格 / 不可见控制字符）。
        var body = TextNormalizer.Normalize(content);
        var find = TextNormalizer.Normalize(oldText);
        var repl = TextNormalizer.Normalize(newText);

        if (find.Length == 0)
            return (null, "错误: oldText 规范化后为空（只有控制字符？），无法定位要改的位置。", 0, 0);

        if (string.Equals(find, repl, StringComparison.Ordinal))
            return (null, "错误: oldText 与 newText 相同，没有任何改动。", 0, 0);

        var hits = new List<int>();
        for (var i = body.IndexOf(find, StringComparison.Ordinal); i >= 0;
             i = body.IndexOf(find, i + find.Length, StringComparison.Ordinal))
        {
            hits.Add(i);
            if (hits.Count > 64) break;   // 只为报数/报行号，不必穷举
        }

        if (hits.Count == 0)
        {
            var head = FirstLineOf(find);
            return (null, "错误: 文件里找不到与 oldText 完全一致的文本"
                + $"（文件共 {body.Length} 字符）。常见原因：缩进/空行/标点与原文不一致，"
                + "或文件在读到之后又被改过。\n"
                + "请先用 read_file 重新读一遍，把要改的那段**原样**复制到 oldText。\n"
                + $"oldText 首行: {head}", 0, 0);
        }

        if (hits.Count > 1 && !replaceAll)
        {
            var lines = hits.Take(5).Select(i => LineOf(body, i)).ToList();
            return (null, $"错误: oldText 命中 {hits.Count} 处（第 {string.Join("/", lines)} 行），"
                + "默认拒绝替换以免改错位置。请把 oldText 扩到足以唯一（多带一行上下文），"
                + "或确认全部都要改时传 replaceAll=true。", hits.Count, lines[0]);
        }

        var updated = replaceAll
            ? body.Replace(find, repl, StringComparison.Ordinal)
            : body.Remove(hits[0], find.Length).Insert(hits[0], repl);

        return (updated, "", hits.Count, LineOf(body, hits[0]));
    }

    private static int LineOf(string text, int index)
    {
        var line = 1;
        for (var i = 0; i < index && i < text.Length; i++)
            if (text[i] == '\n') line++;
        return line;
    }

    private static string FirstLineOf(string text)
    {
        var nl = text.IndexOf('\n');
        var s = nl < 0 ? text : text[..nl];
        return s.Length > 120 ? s[..120] + "…" : s;
    }

    /// <summary>原文用 CRLF 还是 LF（按多数判定；混合行尾的文件保持多数派）。</summary>
    private static string DetectNewline(string text)
    {
        int crlf = 0, lfOnly = 0;
        for (var i = 0; i < text.Length; i++)
        {
            if (text[i] != '\n') continue;
            if (i > 0 && text[i - 1] == '\r') crlf++;
            else lfOnly++;
        }
        return crlf > 0 && crlf >= lfOnly ? "\r\n" : "\n";
    }

    private static async Task<string> ExecuteEditFileAsync(
        string category, string path, string oldText, string newText, bool replaceAll)
    {
        string catStr = category ?? "";
        string fileName = path ?? "";

        if (string.IsNullOrWhiteSpace(fileName))
            return "错误: 文件名为空。";

        // 与 create_file 同一套拆解口径（见 SplitCategoryPath）
        (catStr, fileName) = SplitCategoryPath(catStr, fileName);

        if (!Enum.TryParse<FolderCategory>(catStr, true, out var cat))
            return $"错误: 无法解析目录分类 [{catStr}]。支持的值: [{string.Join(", ", AllCategoryNames)}]";

        string prod = _appContext?.CurrentProductModel?.ProductName ?? "";
        string ver = _appContext?.CurrentVersionModel?.VersionNumber ?? "";
        string folder = _storage.GetFolder(prod, ver, cat);
        string filePath = Path.Combine(folder, fileName);

        // 与 create_file 同一条沙箱判据（路径穿越在这里同样成立：path 支持 "分类/文件名"）
        if (Sandbox.SandboxGuard.CheckWrite(filePath, "EditFile") is { } denied) return denied;

        if (!File.Exists(filePath))
            return $"错误: 文件不存在 [{fileName}]。改已有文件才用 edit_file；"
                 + "新建请用 CreateFile；名字不确定先 ListDirectory 确认。";

        const long MaxBytes = 8 * 1024 * 1024;
        var info = new FileInfo(filePath);
        if (info.Length > MaxBytes)
            return $"错误: 文件太大（{info.Length / 1024} KB > 8192 KB）。edit_file 只做定点替换，"
                 + "大文件请分段处理或用脚本。";

        byte[] bytes = await File.ReadAllBytesAsync(filePath);

        bool hadUtf8Bom = bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF;
        string raw;
        Encoding writeEncoding;
        try
        {
            raw = new UTF8Encoding(false, throwOnInvalidBytes: true)
                .GetString(hadUtf8Bom ? bytes[3..] : bytes);
            writeEncoding = new UTF8Encoding(hadUtf8Bom);
        }
        catch (DecoderFallbackException)
        {
            // 非 UTF-8（老文件常见 GBK）：按 GB18030 读、按 GB18030 写回。
            // 若强行按 UTF-8 解码，替换虽然"成功"，但整篇中文会变成 U+FFFD —— 那是不可逆的破坏。
            Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
            writeEncoding = Encoding.GetEncoding("GB18030");
            raw = writeEncoding.GetString(bytes);
        }

        var (updated, error, count, line) = ApplyTextEdit(raw, oldText, newText, replaceAll);
        if (updated is null) return error;

        // 行尾风格按原文恢复：read_file 侧统一成 LF，写回时若不做这一步，
        // 一个 CRLF 的 .cs 文件会被整篇改成 LF（git diff 会显示"全文件改动"）。
        var newline = DetectNewline(raw);
        var output = newline == "\n" ? updated : updated.Replace("\n", newline);

        // ★ 与 create_file 覆盖写同一条留底：改坏了能退回去
        Core.Helpers.FileHistory.Capture(filePath, null, "edit_file 精确替换");

        await File.WriteAllTextAsync(filePath, output, writeEncoding);

        await UiThread.RunAsync(() =>
        {
            _ea?.GetEvent<RefreshExplorerEvent>().Publish();

            // 改完让用户看见：登记待打开 + 切到编辑器 + 广播快路径（与 create_file 一致）
            _appContext?.PendingEditorOpen.Request(filePath);
            _regionManager?.RequestNavigate("ExplorerRegion", "ExplorerPanel");
            _regionManager?.RequestNavigate("ContentRegion", "ScenarioView");
            if (_appContext != null) _appContext.CurrentView = "ScenarioView";
            _ea?.GetEvent<OpenRawFileEvent>().Publish(filePath);
        });

        var summary = replaceAll
            ? $"成功: 已替换 {count} 处（首次在第 {line} 行）"
            : $"成功: 已替换 1 处（第 {line} 行）";

        return $"{summary} - {fileName}（{raw.Length} → {output.Length} 字符）\n"
             + "原内容已留底，改坏了可用 ListFileHistory + RestoreFileVersion 回退。";
    }

    // ── read_file

    /// <summary>批量读的条数上限。8 ≈ 一次"把这几个文件都看一遍"的常见规模，再大多半该用 SearchFiles 定位。</summary>
    private const int MaxBatchReadFiles = 8;

    /// <summary>批量读的并发上限。本地文件 IO 是 SSD 上的并行，4 条足够跑满带宽；再高只是抢线程。</summary>
    private const int MaxBatchReadConcurrency = 4;

    [Description("读取分类目录下 .json/.jsonl/.txt/.md/.py/.js/.ps1/.log/.bat 文件的内容。"
        + "★ 一次读同一分类下的多个文件：给 paths=[\"a.json\",\"b.md\"]（最多 8 个，内部并行、按给定顺序返回；单个失败不影响其它）。"
        + "★ 读取技能文档：category=\"SkillTemplates\"，path=\"<技能名>/SKILL.md\"（技能在 SkillTemplates 下的子目录里，path 支持子目录）。"
        + "★ 读运行日志：category=\"logs\"，path 取 list_logs 返回的相对路径（如 \"TestStudio.log\"、\"ToolCallLogs/20261117.log\"、\"sessions/<id>.messages.jsonl\"），日志一律配 tail=N 只看末尾 N 行。")]
    public static async Task<string> ReadFile(
        [Description("文件名（带后缀）；技能文档写成 \"<技能名>/SKILL.md\"。用 paths 批量读时本参数被忽略")] string path,
        [Description("所属分类文件夹；读技能文档填 SkillTemplates")] string category,
        [Description("文件编码，默认 utf-8")] string encoding = "utf-8",
        [Description("起始字符偏移（默认 0）。上次读取被截断时，用返回信息里的 offset 值续读后续内容")] int offset = 0,
        [Description("只读末尾 N 行（日志专用，0=全文）。日志要看最新，用 tail=120 比从头读有用得多")] int tail = 0,
        [Description("批量读：同一分类下的多个文件名（JSON 数组，最多 8 个）。给了它就忽略 path 与 offset；"
            + "结果按给定顺序返回，总输出超 24000 字符时后面的条目只列名字")] string[]? paths = null)
    {
        var batch = (paths ?? Array.Empty<string>())
            .Where(p => !string.IsNullOrWhiteSpace(p))
            .Select(p => p.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(MaxBatchReadFiles)
            .ToList();

        if (batch.Count <= 1)
        {
            return await ExecuteReadFileAsync(
                new()
                {
                    ["path"] = batch.Count == 1 ? batch[0] : path,
                    ["category"] = category,
                    ["encoding"] = encoding,
                    ["offset"] = offset.ToString(),
                    ["tail"] = tail.ToString(),
                });
        }

        // ★★★ 2026-12-04：批量读在**工具内部**并行，而不是等框架的批次并行。
        //   原因：MEAI 的 `AllowConcurrentInvocation` 是客户端级全局开关（per-tool 并发仍是
        //   open design，microsoft/agent-framework#7914），做不到"只读并行、写串行"；
        //   而"一次读 N 个文件"本来就是同一个意图，在这里并行既安全、又省掉 N-1 次模型往返
        //   （往返比本地 IO 贵一个数量级）。
        //   顺序：Task.WhenAll 的返回数组与输入同序，BatchOutput 再按序拼。
        //   隔离：单条失败只变成该条的内容，不影响其余 —— 模型能看见"哪个没读到、为什么"。
        using var gate = new System.Threading.SemaphoreSlim(MaxBatchReadConcurrency);
        var jobs = batch.Select(async name =>
        {
            await gate.WaitAsync().ConfigureAwait(false);
            try
            {
                var text = await ExecuteReadFileAsync(
                    new()
                    {
                        ["path"] = name,
                        ["category"] = category,
                        ["encoding"] = encoding,
                        // 批量下 offset 无意义（每个文件的"上次位置"各不相同），统一从 0 开始
                        ["offset"] = "0",
                        ["tail"] = tail.ToString(),
                    }).ConfigureAwait(false);
                return (Label: name, Text: text);
            }
            catch (Exception ex)
            {
                return (Label: name, Text: $"错误: 读取失败：{ex.Message}");
            }
            finally
            {
                gate.Release();
            }
        });

        var items = await Task.WhenAll(jobs).ConfigureAwait(false);
        return BatchOutput.Combine(items);
    }

    /// <summary>
    /// ★★★ 2026-11-17:读**工作区之外**的文本文件(绝对路径),**每次调用走审批**.
    ///
    /// <para><b>为什么必须有这条路</b>:<see cref="ReadFile"/> 只能读工作区的分类目录
    /// (<c>Path.Combine(分类目录, 文件名)</c>,不支持绝对路径).实测(10:37:23)用户说
    /// "看看桌面上那个方案",模型拿 <c>..\..\Desktop\x.md</c> 来读,拿回的是"文件不存在,请先
    /// list_directory"——它以为文件名猜错了,连续换路径无果,最后自己写 PowerShell 去读.
    /// 越界是**能力边界**,不是猜错名字;给一条显式的,需要批准的路,它才不会绕过工具.</para>
    ///
    /// <para><b>边界</b>:必须绝对路径;后缀仍限文本类;单文件 ≤ 2MB;每读一次批一次
    /// (读的是工作区之外的东西,与 <c>run_shell</c> 同档,不能静默读用户磁盘).</para>
    /// </summary>
    [Description("读取工作区之外的文本文件（必须给绝对路径，如 C:\\Users\\me\\Desktop\\方案.md）。每次调用都需要用户批准；"
        + "工作区内的文件请直接用 ReadFile（不需要批准、也更快）。")]
    public static async Task<string> ReadExternalFile(
        [Description("文件绝对路径")] string absolutePath,
        [Description("文件编码，默认 utf-8")] string encoding = "utf-8",
        [Description("起始字符偏移（默认 0）。上次被截断时用返回里的 offset 续读")] int offset = 0)
    {
        if (string.IsNullOrWhiteSpace(absolutePath))
            return "错误: 绝对路径为空。";

        if (!Path.IsPathRooted(absolutePath))
            return $"错误: 这不是绝对路径 [{absolutePath}]。工作区外的文件必须给绝对路径；"
                 + "工作区内的文件请用 read_file(category, path)。";

        string full;
        try { full = Path.GetFullPath(absolutePath); }
        catch (Exception ex) { return $"错误: 路径非法 [{absolutePath}]：{ex.Message}"; }

        if (!File.Exists(full))
            return $"错误: 文件不存在 [{full}]。如果名字不确定，先用 SearchFiles(pattern, path=\"<所在目录>\") 搜一下。";

        var ext = Path.GetExtension(full).ToLowerInvariant();
        if (ext is not (".json" or ".txt" or ".md" or ".log" or ".py" or ".js" or ".ps1" or ".bat" or ".cs" or ".xml" or ".yml" or ".yaml" or ".csv"))
            return $"错误: 只支持文本类文件（.md/.txt/.json/.log/.py/.js/.ps1/.bat/.cs/.xml/.yml/.csv），当前 [{ext}]。";

        const long MaxBytes = 2 * 1024 * 1024;
        var size = new FileInfo(full).Length;
        if (size > MaxBytes)
            return $"错误: 文件太大（{size / 1024} KB > 2048 KB）。请用 SearchFiles 按关键词取需要的片段。";

        Encoding enc;
        try
        {
            Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
            enc = Encoding.GetEncoding(string.IsNullOrWhiteSpace(encoding) ? "utf-8" : encoding);
        }
        catch { enc = Encoding.UTF8; }

        string content;
        try { content = await File.ReadAllTextAsync(full, enc); }
        catch (Exception ex) { return $"错误: 读取失败 [{full}]：{ex.Message}"; }

        // 同 ReadFile:工作区外的文本更可能是 Word/PDF 导出物
        content = Core.Helpers.TextNormalizer.Normalize(content);

        var startOffset = 0;
        if (offset > 0)
        {
            if (offset >= content.Length)
                return $"错误: offset={offset} 已超出文件长度（{content.Length} 字符），无需续读。";
            startOffset = offset;
            content = content[startOffset..];
        }

        const int MaxChars = 8000;
        var truncated = content.Length > MaxChars;
        if (truncated) content = content[..MaxChars];

        var name = Path.GetFileName(full);
        var header = $"[{name} · 工作区外（已获批准）]（{full}）"
                   + (startOffset > 0 ? $"（从第 {startOffset} 字符续读）" : "");

        if (truncated)
        {
            var next = startOffset + content.Length;
            return $"{header}（本次显示 {content.Length} 字符，原文更长）:\n\n{content}\n\n"
                 + $"⚠️ 本次为部分内容。继续读请调用 read_external_file(absolutePath:\"{full}\", offset={next})。";
        }

        return $"{header}:\n\n{content}";
    }

    // ── list_directory
    [Description("列出指定分类目录下的文件清单。SkillTemplates 会列出每个技能子目录及其文件（两级）。")]
    public static Task<string> ListDirectory(
        [Description("要列出文件的目录分类")] string category,
        [Description("后缀过滤，如 .md，不填则列出所有")] string extension = "")
    {
        return ExecuteListDirectoryAsync(
            new() { ["category"] = category, ["extension"] = extension });
    }

    // ── 工具内部实现
    /// <summary>
    /// 按需求文档里识别出的"产品名 + 版本号"创建项目(当前工作区下建产品/版本目录并切过去).
    ///
    /// <para><b>为什么要工具化</b>:用户拿到一份 PRD,第一件事就是"按这个需求建好项目再生成方案".
    /// 旧流程要在 UI 里手点新建项目 → 填产品名/版本号,名字还得和文档一字不差,
    /// 一旦有空格/大小写差异,后续所有资源的目录分类都会分叉.</para>
    ///
    /// <para><b>边界</b>:只建当前工作区下的产品/版本,**不建新工作区**(工作区是环境边界,
    /// 涉及 Git 初始化与配置切换,交给人做).已存在则直接回报,不重复建.</para>
    ///
    /// <para>带审批:会落盘目录并切换当前环境,属于有副作用的操作.</para>
    /// </summary>
    [Description("在当前工作区创建「产品 + 版本」项目并切换到它。产品名与版本号必须取自需求文档原文（如 国产数采网关 / V3.0.261130），不要自己编。已存在时不会重复创建。")]
    public static async Task<string> CreateProductVersion(
        [Description("产品名称，取自需求文档，例如：国产数采网关")] string productName,
        [Description("版本号，取自需求文档，例如：V3.0.261130（自动转大写）")] string versionNumber,
        [Description("可选：产品描述")] string? description = null)
    {
        if (string.IsNullOrWhiteSpace(productName)) return "错误：产品名称为空，无法创建项目。";
        if (string.IsNullOrWhiteSpace(versionNumber)) return "错误：版本号为空，无法创建项目（空版本号会生成幽灵目录）。";

        var ws = _storage.CurrentWorkspace;
        if (ws == null) return "错误：当前没有选中的工作区。请先在启动页/设置里选择或创建工作区（本工具不自动建工作区）。";

        var name = productName.Trim();
        // 与配置页同口径:统一大写,避免 v1.0 / V1.0 被当成两个版本
        var version = versionNumber.Trim().ToUpperInvariant();

        if (ws.ProductModels.TryGetValue(name, out var existing)
            && existing.ProductVersions.Any(v => string.Equals(v.VersionNumber, version, StringComparison.OrdinalIgnoreCase)))
        {
            return $"未创建：「{name} / {version}」已存在（工作区 {ws.Name}）。可以直接用它继续。";
        }

        string root;
        try
        {
            _storage.InitializeProductStructure(ws.Name, name, version);
            root = _storage.GetVersionRoot(ws.Name, name, version);
        }
        catch (Exception ex)
        {
            LogService.Instance.AddLog("BuiltinTools", $"创建项目失败：{ex}", "error");
            return $"创建目录失败：{ex.Message}";
        }

        if (!ws.ProductModels.TryGetValue(name, out var product))
        {
            product = new ProductModel { ProductName = name, ProductDescription = description ?? "" };
            ws.ProductModels[name] = product;
        }

        var versionModel = product.ProductVersions
            .FirstOrDefault(v => string.Equals(v.VersionNumber, version, StringComparison.OrdinalIgnoreCase));

        if (versionModel == null)
        {
            versionModel = new VersionModel { VersionNumber = version, CreatedDate = DateTime.Now };
            product.ProductVersions.Add(versionModel);
        }

        product.ActiveVersionModel = versionModel;
        ws.LastProductName = name;
        _storage.SaveAppConfig("Agent 创建项目");

        // 真正的环境切换必须由 UI 层做(SyncConfigEnvironment + 资源树 + 上下文重建).
        //
        // ★★★ 2026-11-29(P2-33)：**先确认有 UI，再碰 Dispatcher**。
        //   无界面宿主（src/AgentHost）里 `Application.Current` 是 null，旧代码直接
        //   `Application.Current.Dispatcher` ⇒ NullReferenceException —— 而调用之前
        //   已经建了目录、改了 ProductModels、落了盘：对用户是"失败提示 + 配置真的变了"。
        //   现在没有界面就明确回"已创建，未自动切换"，不再抛，也不再假装切换成功。
        if (UiThread.Context is null)
        {
            LogService.Instance.AddLog("BuiltinTools",
                $"已创建项目 {name} / {version}（当前宿主无界面，跳过自动切换）", "success");
            return $"已创建项目：{name} / {version}\n目录：{root}\n" +
                   "当前宿主没有界面，未执行自动切换；请在客户端切到该项目后再继续（产物路径已按该项目建好）。";
        }

        await UiThread.RunAsync(() =>
        {
            _ea.GetEvent<Core.Events.SwitchProductRequestedEvent>().Publish(new RecentProductModel
            {
                Name = name,
                Version = version,
                WorkspaceName = ws.Name,
                Path = root,
                Description = description ?? "",
                LastOpened = DateTime.Now,
                CreateDate = DateTime.Now,
            });
        });

        LogService.Instance.AddLog("BuiltinTools", $"已创建项目并请求切换：{name} / {version}", "success");
        return $"已创建项目：{name} / {version}\n目录：{root}\n已请求切换到该项目（若界面未跳转，请在项目列表里手动切换）。";
    }

    // ── QA：周期骨架（Phase 3）──
    [Description("建一个空的测试周期骨架：cycles/<CYCLE-ID>/01..07 各带 CONTEXT.md（四段契约）与 check.md（初始 todo），"
        + "并补齐 _shared/quality-gates.md、severity.md、_meta/waivers.md。已存在的文件不会被覆盖。")]
    public static Task<string> InitQaCycle(
        [Description("周期号，如 CYCLE-002")] string cycle)
    {
        try
        {
            var (qaRoot, error) = ResolveQaRoot();
            if (error is not null) return Task.FromResult(error);

            var id = cycle?.Trim() ?? "";
            if (!id.StartsWith("CYCLE-", StringComparison.OrdinalIgnoreCase) || id.Length <= 6)
                return Task.FromResult("错误：周期号必须形如 CYCLE-001（前缀 CYCLE- + 编号）。");

            var created = QaCycleScaffold.Create(qaRoot!, id);
            if (created.Count == 0)
                return Task.FromResult($"已存在：{id} 的骨架是完整的，没有新建任何文件（不会覆盖已有内容）。");

            var rel = created.Select(p => Path.GetRelativePath(qaRoot!, p)).ToList();
            return Task.FromResult($"成功：{id} 新建 {rel.Count} 个文件\n" + string.Join("\n", rel.Select(x => "  - " + x))
                + "\n注意：check.md 初始是 todo —— 真的检查过再改成 pass。");
        }
        catch (Exception ex) { return Task.FromResult($"错误：建周期失败 - {ex.Message}"); }
    }

    // ── QA：状态汇总（Phase 3）──
    [Description("生成 QaWorkspace/status.md：各周期阶段完成度（check.md 首行）、运行记录合计、未关闭缺陷、需求覆盖率。"
        + "数字全部由磁盘复算，不读缓存、不接受手填。")]
    public static Task<string> QaStatus(
        [Description("只汇总某个周期（如 CYCLE-001）；留空=全部")] string cycle = "")
    {
        try
        {
            var (qaRoot, error) = ResolveQaRoot();
            if (error is not null) return Task.FromResult(error);

            var cyclesDir = Path.Combine(qaRoot!, "cycles");
            var snapshots = new List<QaCycleSnapshot>();
            if (Directory.Exists(cyclesDir))
            {
                foreach (var dir in Directory.EnumerateDirectories(cyclesDir).OrderBy(d => d, StringComparer.OrdinalIgnoreCase))
                {
                    var id = Path.GetFileName(dir);
                    if (id.StartsWith("_", StringComparison.Ordinal)) continue;
                    if (!string.IsNullOrWhiteSpace(cycle) && !id.Equals(cycle.Trim(), StringComparison.OrdinalIgnoreCase)) continue;

                    var stages = QaCycleScaffold.Stages
                        .Select(stage =>
                        {
                            var check = Path.Combine(dir, stage, "check.md");
                            var status = File.Exists(check)
                                ? QaWorkspaceStatus.ReadCheckStatus(File.ReadAllText(check))
                                : "missing";
                            return (stage, status);
                        })
                        .ToList();

                    snapshots.Add(new QaCycleSnapshot(id, stages));
                }
            }

            var runs = new Dictionary<string, QaRunDeclared>(StringComparer.OrdinalIgnoreCase);
            var runsDir = Path.Combine(qaRoot!, "records", "runs");
            if (Directory.Exists(runsDir))
            {
                foreach (var dir in Directory.EnumerateDirectories(runsDir))
                {
                    var md = Path.Combine(dir, "run.md");
                    runs[Path.GetFileName(dir)] = File.Exists(md)
                        ? QaRunReconcile.ParseDeclared(File.ReadAllText(md))
                        : new QaRunDeclared(null, null, null, null);
                }
            }

            var bugs = new List<QaBugSnapshot>();
            var bugsDir = Path.Combine(qaRoot!, "records", "bugs");
            if (Directory.Exists(bugsDir))
            {
                foreach (var file in Directory.EnumerateFiles(bugsDir, "*.md"))
                {
                    var card = QaBugGate.ParseBugCard(File.ReadAllText(file));
                    if (!string.IsNullOrWhiteSpace(card.Id))
                        bugs.Add(new QaBugSnapshot(card.Id, card.Severity, card.Status));
                }
            }

            // 覆盖：需求来自 PRDocuments，用例来自 TestCases（事实源）
            string prod = _appContext?.CurrentProductModel?.ProductName ?? "";
            string ver = _appContext?.CurrentVersionModel?.VersionNumber ?? "";
            var requirementIds = QaCoverage.CollectRequirementIds(_storage.GetFolder(prod, ver, FolderCategory.PRDocuments));
            var cases = _storage.GetTestCases()
                .Select(c => (Name: string.IsNullOrWhiteSpace(c.Name) ? c.Id : c.Name,
                              Reqs: (IEnumerable<string>)(c.RequirementIds ?? new List<string>())))
                .ToList();
            var coverage = QaCoverage.Compute(requirementIds, cases);

            var text = QaWorkspaceStatus.Build(
                string.IsNullOrWhiteSpace(cycle) ? "全部" : cycle.Trim(), snapshots, runs, bugs, coverage);

            var statusPath = Path.Combine(qaRoot!, "status.md");
            File.WriteAllText(statusPath, text + Environment.NewLine);

            return Task.FromResult(text);
        }
        catch (Exception ex) { return Task.FromResult($"错误：状态汇总失败 - {ex.Message}"); }
    }

    // ── QA 门禁：失败分诊（Phase 2）──
    [Description("失败分诊门禁：读 records/runs/<RUN-ID>/evidence 里的 JUnit 失败项，"
        + "逐条检查是否有 BUG-* 或 _meta/waivers.md 的批准豁免；同时校验缺陷卡字段与追溯。"
        + "写执行汇总/报告之前必须先过它。")]
    public static Task<string> BugGate(
        [Description("运行记录 Id（如 RUN-20261208-01）")] string runId)
    {
        try
        {
            var (qaRoot, error) = ResolveQaRoot();
            if (error is not null) return Task.FromResult(error);

            var dir = Path.Combine(qaRoot!, "records", "runs", runId?.Trim() ?? "");
            var evidenceDir = Path.Combine(dir, "evidence");
            if (!Directory.Exists(evidenceDir))
                return Task.FromResult($"错误：{runId} 没有 evidence/ 目录。先 IngestRun 或手工落 JUnit。");

            var xmlFile = Directory.EnumerateFiles(evidenceDir, "*.xml").FirstOrDefault();
            if (xmlFile is null) return Task.FromResult($"错误：{runId} 的 evidence/ 里没有 *.xml。");

            var summary = QaRunReconcile.ParseJUnit(File.ReadAllText(xmlFile));

            var bugs = Directory.Exists(Path.Combine(qaRoot!, "records", "bugs"))
                ? Directory.EnumerateFiles(Path.Combine(qaRoot!, "records", "bugs"), "*.md")
                    .Select(f => QaBugGate.ParseBugCard(File.ReadAllText(f))).ToList()
                : new List<QaBugCard>();

            var waiverFile = Path.Combine(qaRoot!, "_meta", "waivers.md");
            var waivers = File.Exists(waiverFile)
                ? QaBugGate.ParseWaivers(File.ReadAllText(waiverFile))
                : Array.Empty<(string Run, string Case, string Line)>();

            var knownRuns = new HashSet<string>(
                Directory.Exists(Path.Combine(qaRoot!, "records", "runs"))
                    ? Directory.EnumerateDirectories(Path.Combine(qaRoot!, "records", "runs")).Select(Path.GetFileName).Where(n => n is not null)!
                    : [],
                StringComparer.OrdinalIgnoreCase);

            // 复跑验证需要读"那次运行"的证据（判断用例是否真的通过）
            IReadOnlyList<QaRunCase>? Outcomes(string rid)
            {
                try
                {
                    var dir = Path.Combine(qaRoot!, "records", "runs", rid, "evidence");
                    if (!Directory.Exists(dir)) return null;
                    var xml = Directory.EnumerateFiles(dir, "*.xml").FirstOrDefault();
                    return xml is null ? null : QaRunReconcile.ParseJUnitCases(File.ReadAllText(xml));
                }
                catch { return null; }
            }

            var (passed, problems) = QaBugGate.Evaluate(
                summary.Failures, runId!.Trim(), bugs, waivers, knownRuns, Outcomes);
            var text = QaBugGate.Format(runId!.Trim(), summary.Failures.Count, bugs.Count, waivers.Count, problems);

            // 失败用例在 JUnit 里没标 requirement：追溯链断在第一环，单独提示（不改结论）
            var noReq = summary.Failures.Count(f => string.IsNullOrWhiteSpace(f.Requirement));
            if (noReq > 0) text += $"\n提示：{noReq} 条失败用例缺 requirement 属性（追溯断了）。";

            return Task.FromResult(text);
        }
        catch (Exception ex) { return Task.FromResult($"错误：失败分诊门禁执行失败 - {ex.Message}"); }
    }

    // ── QA 门禁：报告审计（Phase 2）──
    [Description("报告审计门禁：校验 cycles/<CYCLE>/07_report/test-report.md 的引用与数字——"
        + "source_runs/source_bugs 是否存在、正文引用的 RUN-*/BUG-* 是否存在、"
        + "报告声明的 total/passed/failed 是否等于 source_runs 合计、是否写了无证据的「全部通过」。")]
    public static Task<string> ReportAudit(
        [Description("周期号（如 CYCLE-001）")] string cycle)
    {
        try
        {
            var (qaRoot, error) = ResolveQaRoot();
            if (error is not null) return Task.FromResult(error);

            var reportPath = Path.Combine(qaRoot!, "cycles", cycle?.Trim() ?? "", "07_report", "test-report.md");
            if (!File.Exists(reportPath))
                return Task.FromResult($"错误：找不到报告 {reportPath}。先写 07_report 再审计。");

            // 已知运行：records/runs/*/run.md 的声明值
            var knownRuns = new Dictionary<string, QaRunDeclared>(StringComparer.OrdinalIgnoreCase);
            var runCycles = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
            var runsDir = Path.Combine(qaRoot!, "records", "runs");
            if (Directory.Exists(runsDir))
            {
                foreach (var d in Directory.EnumerateDirectories(runsDir))
                {
                    var md = Path.Combine(d, "run.md");
                    var id = Path.GetFileName(d);
                    if (File.Exists(md))
                    {
                        var runMd = File.ReadAllText(md);
                        knownRuns[id] = QaRunReconcile.ParseDeclared(runMd);
                        runCycles[id] = QaRunReconcile.ParseFrontmatter(runMd).GetValueOrDefault("cycle");
                    }
                    else
                    {
                        knownRuns[id] = new QaRunDeclared(null, null, null, null);
                        runCycles[id] = null;
                    }
                }
            }

            var knownBugs = Directory.Exists(Path.Combine(qaRoot!, "records", "bugs"))
                ? Directory.EnumerateFiles(Path.Combine(qaRoot!, "records", "bugs"), "*.md")
                    .Select(f => QaBugGate.ParseBugCard(File.ReadAllText(f)).Id)
                    .Where(id => !string.IsNullOrWhiteSpace(id)).ToList()
                : new List<string>();

            var text = File.ReadAllText(reportPath);
            var (passed, problems) = QaReportAudit.Audit(text, knownRuns, knownBugs, runCycles);
            var fm = QaRunReconcile.ParseFrontmatter(text);

            return Task.FromResult(QaReportAudit.Format(
                cycle!.Trim(),
                QaReportAudit.SplitIds(fm.GetValueOrDefault("source_runs")),
                QaReportAudit.SplitIds(fm.GetValueOrDefault("source_bugs")),
                problems));
        }
        catch (Exception ex) { return Task.FromResult($"错误：报告审计失败 - {ex.Message}"); }
    }

    // ── QA：CI 产物 → 运行记录（Phase 2）──
    [Description("把 CI 产出的 JUnit 落成一条运行记录：分配 RUN-YYYYMMDD-NN，复制 JUnit 到 evidence/，"
        + "按 JUnit 实际计数写 run.md（声明值来自证据本身，避免手抄）。之后用 CheckRun 对账、BugGate 分诊。")]
    public static Task<string> IngestRun(
        [Description("junit.xml 的绝对路径")] string junitPath,
        [Description("Git commit（可空）")] string commit = "",
        [Description("环境，如 staging / V3.0")] string environment = "",
        [Description("ci 或 manual")] string mode = "ci",
        [Description("周期号（如 CYCLE-001，可空）")] string cycle = "")
    {
        try
        {
            if (string.IsNullOrWhiteSpace(junitPath) || !File.Exists(junitPath))
                return Task.FromResult($"错误：找不到 JUnit 文件 [{junitPath}]。");

            var (qaRoot, error) = ResolveQaRoot();
            if (error is not null) return Task.FromResult(error);

            var summary = QaRunReconcile.ParseJUnit(File.ReadAllText(junitPath));
            if (summary.Total == 0)
                return Task.FromResult("错误：JUnit 里没有任何 testcase，拒绝建一条空记录（那只会让报告看起来有证据）。");

            var runsRoot = Path.Combine(qaRoot!, "records", "runs");
            Directory.CreateDirectory(runsRoot);

            var today = DateTime.Now.ToString("yyyyMMdd");
            var prefix = $"RUN-{today}-";
            var next = Directory.EnumerateDirectories(runsRoot)
                .Select(Path.GetFileName)
                .Where(n => n is not null && n.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                .Select(n => int.TryParse(n![prefix.Length..], out var k) ? k : 0)
                .DefaultIfEmpty(0).Max() + 1;
            var runId = prefix + next.ToString("00");

            var dir = Path.Combine(runsRoot, runId);
            var evidenceDir = Path.Combine(dir, "evidence");
            Directory.CreateDirectory(evidenceDir);
            File.Copy(junitPath, Path.Combine(evidenceDir, "junit.xml"), overwrite: true);

            var md = new StringBuilder();
            md.AppendLine("---");
            md.AppendLine($"id: {runId}");
            if (!string.IsNullOrWhiteSpace(cycle)) md.AppendLine($"cycle: {cycle.Trim()}");
            md.AppendLine($"commit: {commit?.Trim()}");
            md.AppendLine($"environment: {environment?.Trim()}");
            md.AppendLine($"mode: {(string.IsNullOrWhiteSpace(mode) ? "ci" : mode.Trim())}");
            md.AppendLine($"total: {summary.Total}");
            md.AppendLine($"passed: {summary.Passed}");
            md.AppendLine($"failed: {summary.Failed}");
            md.AppendLine($"skipped: {summary.Skipped}");
            md.AppendLine($"started: {DateTime.Now:yyyy-MM-ddTHH:mm:ss}");
            md.AppendLine("evidence: evidence/junit.xml");
            md.AppendLine("---");
            md.AppendLine();
            md.AppendLine($"# {runId}");
            md.AppendLine();
            md.AppendLine("由 IngestRun 从 CI 产物生成：声明值取自 JUnit 实际计数（避免手抄），");
            md.AppendLine("后续若有人改动声明值，`CheckRun` 会立刻对不上。");
            File.WriteAllText(Path.Combine(dir, "run.md"), md.ToString());

            return Task.FromResult(
                $"成功：{runId} ｜ total {summary.Total} / passed {summary.Passed} / failed {summary.Failed} / skipped {summary.Skipped}\n"
                + $"位置：{dir}\n下一步：CheckRun(\"{runId}\") 对账 → 失败则 BugGate(\"{runId}\") 分诊。");
        }
        catch (Exception ex) { return Task.FromResult($"错误：落运行记录失败 - {ex.Message}"); }
    }

    /// <summary>解析 QaWorkspace 物理目录（多个 QA 工具共用）。</summary>
    private static (string? Root, string? Error) ResolveQaRoot()
    {
        string prod = _appContext?.CurrentProductModel?.ProductName ?? "";
        string ver = _appContext?.CurrentVersionModel?.VersionNumber ?? "";
        try
        {
            var root = _storage.GetFolder(prod, ver, FolderCategory.QaWorkspace);
            return (root, null);
        }
        catch (Exception ex)
        {
            return (null, $"错误：定位 QaWorkspace 失败（先选工作区/产品/版本）- {ex.Message}");
        }
    }

    // ── QA 门禁：执行对账（2026-12-08，Phase 2）──
    [Description("执行对账：读 QaWorkspace/records/runs/<RUN-ID>/run.md 里声明的 total/passed/failed/skipped，"
        + "与 evidence/ 下的 junit.xml 逐项比对；不一致就判未通过，并列出失败用例（含需求/Bug 标注）。"
        + "写执行汇总前必须先跑它 —— 先对账，再写结论。")]
    public static Task<string> CheckRun(
        [Description("运行记录 Id（如 RUN-20261208-01）；也可直接传 junit.xml 的绝对路径")] string runId)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(runId))
                return Task.FromResult("错误：需要运行记录 Id（如 RUN-20261208-01），或直接给 junit.xml 路径。");

            string prod = _appContext?.CurrentProductModel?.ProductName ?? "";
            string ver = _appContext?.CurrentVersionModel?.VersionNumber ?? "";
            var qaRoot = _storage.GetFolder(prod, ver, FolderCategory.QaWorkspace);

            string? junitPath;
            string? runMdPath;
            string scope;

            if (runId.EndsWith(".xml", StringComparison.OrdinalIgnoreCase) && File.Exists(runId))
            {
                // 直接给证据文件：没有声明值，只能报实际值（对账必然"未通过：未声明"）
                junitPath = runId;
                runMdPath = null;
                scope = Path.GetFileName(runId);
            }
            else
            {
                var dir = Path.Combine(qaRoot, "records", "runs", runId.Trim());
                if (!Directory.Exists(dir))
                    return Task.FromResult($"错误：找不到运行记录目录 {dir}。先建 run.md 与 evidence/junit.xml。");

                runMdPath = Path.Combine(dir, "run.md");
                var evidenceDir = Path.Combine(dir, "evidence");
                junitPath = Directory.Exists(evidenceDir)
                    ? Directory.EnumerateFiles(evidenceDir, "*.xml", SearchOption.TopDirectoryOnly).FirstOrDefault()
                    : null;
                scope = runId.Trim();
            }

            if (junitPath is null || !File.Exists(junitPath))
                return Task.FromResult($"错误：{scope} 缺证据（evidence/*.xml）。CI 要先把 JUnit 落进 evidence/。");

            var xml = File.ReadAllText(junitPath);
            var actual = QaRunReconcile.ParseJUnit(xml);

            var declared = runMdPath is not null && File.Exists(runMdPath)
                ? QaRunReconcile.ParseDeclared(File.ReadAllText(runMdPath))
                : new QaRunDeclared(null, null, null, null);

            var (passed, problems) = QaRunReconcile.Compare(declared, actual);
            var text = QaRunReconcile.Format(scope, declared, actual, problems);

            // 失败用例若连"需求"都没标，追溯链在第一步就断了 —— 单独提一句（不改变结论）
            var noReq = actual.Failures.Count(f => string.IsNullOrWhiteSpace(f.Requirement));
            if (noReq > 0)
                text += $"\n提示：{noReq} 条失败用例的 JUnit 里没有 requirement 属性（追溯断了）。";

            return Task.FromResult(text);
        }
        catch (Exception ex)
        {
            return Task.FromResult($"错误：执行对账失败 - {ex.Message}");
        }
    }

    // ── QA 追溯：给用例挂需求（2026-12-08）──
    [Description("给测试用例设置关联需求（requirementIds），这是覆盖率门禁的唯一入口。"
        + "不传 caseId 时列出当前产品的用例（Id/名称/已关联需求），先查再改。"
        + "requirementIds 用逗号分隔（如 REQ-001,REQ-002），传空字符串表示清空。"
        + "★ 只改这一个字段，不会动用例的步骤与其它内容；改前自动留底。")]
    public static Task<string> SetCaseRequirements(
        [Description("用例 Id（不传则列出用例清单）")] string caseId = "",
        [Description("需求 Id，逗号分隔；空字符串=清空")] string requirementIds = "")
    {
        try
        {
            var all = _storage.GetTestCases();
            foreach (var c in all) c.Normalize();

            // 列表模式：不传 caseId 就把候选列出来（模型没有别的入口能拿到用例 Id）
            if (string.IsNullOrWhiteSpace(caseId))
            {
                if (all.Count == 0) return Task.FromResult("当前产品下没有任何测试用例。");

                var lines = all.Take(30).Select(c =>
                    $"- {c.Id}｜{c.Name}｜已关联：{(c.RequirementIds.Count == 0 ? "（无）" : string.Join(",", c.RequirementIds))}");
                return Task.FromResult($"共 {all.Count} 条用例（最多列 30 条）：\n" + string.Join("\n", lines));
            }

            var target = all.FirstOrDefault(c => string.Equals(c.Id, caseId.Trim(), StringComparison.OrdinalIgnoreCase))
                      ?? all.FirstOrDefault(c => string.Equals(c.Name, caseId.Trim(), StringComparison.Ordinal));

            if (target is null)
                return Task.FromResult($"错误：找不到用例 [{caseId}]。先不传 caseId 列一遍，用返回的 Id。");

            var (valid, invalid) = QaCoverage.ParseRequirementIdList(requirementIds);
            if (invalid.Count > 0)
                return Task.FromResult("错误：这些不是合法的需求 Id（必须是 REQ-### 三位数字）："
                    + string.Join("、", invalid) + "。未做任何修改。");

            var before = target.RequirementIds.Count == 0 ? "（无）" : string.Join(",", target.RequirementIds);

            // 改前留底：与 EditFile 同一条链路（文件可能被 agent 改坏，用户要能回退）
            string prod = _appContext?.CurrentProductModel?.ProductName ?? "";
            string ver = _appContext?.CurrentVersionModel?.VersionNumber ?? "";
            try
            {
                var caseFile = Path.Combine(_storage.GetFolder(prod, ver, FolderCategory.TestCases), target.Id + ".json");
                Core.Helpers.FileHistory.Capture(caseFile, null, "SetCaseRequirements");
            }
            catch { /* 留底失败不该让写入失败（与 FileHistory 的约定一致） */ }

            target.RequirementIds = valid.ToList();
            _storage.SaveTestCase(target);

            // 回读校验：写进去但读不回来，比没写更糟（模型会以为成功）
            var readBack = _storage.GetTestCases()
                .FirstOrDefault(c => string.Equals(c.Id, target.Id, StringComparison.OrdinalIgnoreCase));
            var after = readBack is null
                ? "（回读失败）"
                : readBack.RequirementIds.Count == 0 ? "（无）" : string.Join(",", readBack.RequirementIds);

            var text = $"成功：用例 [{target.Name}]（{target.Id}）关联需求 {before} → {after}";

            // 悬空提示：关联了 PRDocuments 里不存在的需求，覆盖率不会涨，还会判"悬空引用"
            var known = QaCoverage.CollectRequirementIds(_storage.GetFolder(prod, ver, FolderCategory.PRDocuments));
            var unknown = valid.Where(id => !known.Contains(id, StringComparer.OrdinalIgnoreCase)).ToList();
            if (unknown.Count > 0)
                text += $"\n⚠ 这些需求在「需求文档」里找不到：{string.Join("、", unknown)}"
                      + "（覆盖率不会涨，且会被判为悬空引用）。要么补需求文档，要么改正 Id。";

            return Task.FromResult(text);
        }
        catch (Exception ex)
        {
            return Task.FromResult($"错误：设置用例需求失败 - {ex.Message}");
        }
    }

    // ── QA 门禁：需求覆盖率（2026-12-08，QA-ICM 第一个门禁）──
    [Description("需求覆盖率门禁：扫「需求文档(PRDocuments)」里的 REQ-###，与用例的 requirementIds 对比，"
        + "输出覆盖率、未覆盖需求、悬空引用。做完需求分析/加完用例后用它自查，结论可直接抄进 check.md。")]
    public static Task<string> CoverageGate(
        [Description("周期号（如 CYCLE-001），只用于报告标题；留空=当前版本全量")] string cycle = "")
    {
        try
        {
            string prod = _appContext?.CurrentProductModel?.ProductName ?? "";
            string ver = _appContext?.CurrentVersionModel?.VersionNumber ?? "";
            var reqDir = _storage.GetFolder(prod, ver, FolderCategory.PRDocuments);

            var ids = QaCoverage.CollectRequirementIds(reqDir);

            // ★ 用例是**事实源**（TestCases/*.json），这里只读它，不另建卡片。
            var cases = _storage.GetTestCases()
                .Select(c => (
                    Name: string.IsNullOrWhiteSpace(c.Name) ? c.Id : c.Name,
                    Reqs: (IEnumerable<string>)(c.RequirementIds ?? new List<string>())))
                .ToList();

            var report = QaCoverage.Compute(ids, cases);
            var scope = string.IsNullOrWhiteSpace(cycle) ? "当前版本全量" : cycle.Trim();
            return Task.FromResult(QaCoverage.Format(report, scope));
        }
        catch (Exception ex)
        {
            return Task.FromResult($"错误：覆盖门禁执行失败 - {ex.Message}");
        }
    }

    /// <summary>
    /// 写文件前确保父目录存在（2026-12-08）。
    ///
    /// <para><b>为什么单独抽出来</b>：`path` 支持 `分类/子目录/文件`，ICM 工作区是
    /// `cycles/CYCLE-001/01_requirements/requirements/REQ-014.md` 这种多级树；
    /// 父目录不存在时 `File.WriteAllText` 直接抛 `DirectoryNotFoundException`，
    /// 模型只能改用 shell 去 mkdir（多一次审批 + 多一次往返）。
    /// 抽成纯函数是为了能单测——文件工具本体依赖 `_appContext`/`_storage`，很难直接测。</para>
    /// </summary>
    internal static void EnsureParentDirectory(string filePath)
    {
        var parent = Path.GetDirectoryName(filePath);
        if (!string.IsNullOrEmpty(parent)) Directory.CreateDirectory(parent);
    }

    /// <summary>
    /// 解析 `path` 里的"分类/文件名"写法（2026-12-08）。
    ///
    /// <para><b>为什么要有这条规则</b>：`path` 支持 `TestCases/登录.json` 这种"分类/文件名"。
    /// 旧实现**无条件**把第一段当分类，于是 <c>category=QaWorkspace, path="cycles/CYCLE-001/x.md"</c>
    /// 被解析成 <c>category="cycles"</c> ⇒ 报"无法解析目录分类 [cycles]" ⇒
    /// **分类目录下的子目录永远写不进去**（ICM 的 cycles/01..07 全是这种形态）。
    /// 实测：无人值守跑周期时模型先撞这条，再改用 shell 绕过。</para>
    ///
    /// <para>新规则：只有第一段**是合法分类名**时才当分类，否则整段都是文件名。</para>
    /// </summary>
    internal static (string Category, string FileName) SplitCategoryPath(string? category, string? path)
    {
        var cat = category ?? "";
        var file = path ?? "";
        if (!file.Contains('/')) return (cat, file);

        var parts = file.Split('/', 2);
        return AllCategoryNames.Contains(parts[0], StringComparer.OrdinalIgnoreCase)
            ? (parts[0], parts[1])
            : (cat, file);
    }

    private static async Task<string> ExecuteFileToolAsync(
        string toolName, Dictionary<string, string> args)
    {
        string rawPath = args.GetValueOrDefault("path",
                         args.GetValueOrDefault("fileName", ""));
        string catStr = args.GetValueOrDefault("category", "");
        string content = args.GetValueOrDefault("content", "");
        string fileName = rawPath;

        // 支持 "category/filename"（只在第一段是合法分类名时才拆，见 SplitCategoryPath）
        (catStr, fileName) = SplitCategoryPath(catStr, rawPath);

        if (!Enum.TryParse<FolderCategory>(catStr, true, out var cat))
            return $"错误: 无法解析目录分类 [{catStr}]。" +
                   $"支持的值: [{string.Join(", ", AllCategoryNames)}]";

        string prod = _appContext.CurrentProductModel?.ProductName ?? "";
        string ver = _appContext.CurrentVersionModel?.VersionNumber ?? "";
        string folder = _storage.GetFolder(prod, ver, cat);
        string filePath = Path.Combine(folder, fileName);

        if (toolName == "create_file")
        {
            // ★★★ 2026-12-07（G2）：**写盘前过沙箱**。
            //   风险不是"模型主动写 C://Windows"，而是路径穿越：`path` 支持 `分类/文件名`，
            //   一个 `..\..\..\..\Windows\System32\x.dll` 就能把文件写到数据根外面，
            //   而这里只做 Path.Combine，此前没有任何越界检查。
            if (Sandbox.SandboxGuard.CheckWrite(filePath, "CreateFile") is { } denied) return denied;

            // ★★★ 2026-12-08（QA-ICM 落地）：**建父目录**。
            //   此前只 `Path.Combine` 后直接 WriteAllText —— `path` 允许 `分类/子目录/文件`
            //   （ICM 工作区是 cycles/CYCLE-001/01_requirements/… 这种多级树），
            //   父目录不存在时直接 DirectoryNotFoundException，模型只能改用 shell 去 mkdir（多一次审批）。
            //   与 WriteJsonFile 对齐（那边一直有建目录）。越界仍由上面的 SandboxGuard 拦住。
            EnsureParentDirectory(filePath);

            // ★ 2026-10-24:append 模式(分块写大文件).电气蓝本 ~700 行 ≈ 10-20K token,
            //   GLM-5.3 的 reasoning 还要挤占输出预算(实测 thinking 关不掉),单次写整文件
            //   会被 MaxOutputTokens 截断成半截 JS ⇒ node 语法错 ⇒ AI 反复重试.
            //   分块写 + 追加是绕开单次输出上限的正规路径.
            bool appendMode = args.TryGetValue("append", out var ap) && ap.Equals("true", StringComparison.OrdinalIgnoreCase);

            // ★★★ 2026-11-17:写盘前先规范化.
            //   实测:Agent 把 Word 另存为文本的内容原样写进 txt,里面全是 CR 换行与 BEL(表格单元格分隔符)
            //   ⇒ 用户打开看到一整行 + 方块乱码.写入侧清一次,新文件就不会带这些脏东西.
            //   同时改成**不带 BOM** 的 UTF-8:Encoding.UTF8 会写 BOM,部分编辑器把它显示成一个隐形字符.
            if (Core.Helpers.TextNormalizer.NeedsNormalize(content))
            {
                var before = content.Length;
                content = Core.Helpers.TextNormalizer.Normalize(content);
                _ = before;   // 仅为可读性保留上下文,不参与判断
            }

            var utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);

            if (appendMode)
            {
                await File.AppendAllTextAsync(filePath, content, utf8NoBom);
                // 追加模式**不弹编辑器**(分块写会弹 N 次,严重打断用户);也不发刷新事件,
                // 由最后一次覆盖写或用户手动刷新兜底.
                return $"成功: 已追加 {content.Length} 字符到 - {fileName}（当前共 {new FileInfo(filePath).Length} 字节）";
            }

            // ★★★ 2026-12-08（G9）：**覆盖写前留底**。
            //   这一行之前是裸的 `File.WriteAllText` —— AI 改坏一个已存在的文件，
            //   原内容永久丢失，用户只能靠记忆或 git 手工恢复（而很多产品目录不是 git 仓库）。
            //   ★ 追加模式不备份：追加不丢内容，备份它只会白占磁盘。
            //   ★ Capture 绝不抛：备份失败最多让"这次改不可回退"，不该让用户的写入失败。
            Core.Helpers.FileHistory.Capture(filePath, null, "create_file 覆盖写");

            await File.WriteAllTextAsync(filePath, content, utf8NoBom);
        }

        // ★ 2026-11-04:测试资源类的 .json 是产品内部数据载体,不是给人读的交付物.
        //   旧行为是"CreateFile 写完无条件打开"→ 用户生成一份方案,编辑器里弹出来的
        //   是 json 源码(现场反馈"不应该打开 json,应该是 md").
        //   规则:方案/用例/报告三类资源下的 .json 不自动打开;同目录若有同名 .md(人读版),
        //   优先打开 md.其它扩展名/分类照旧(代码,脚本,场景定义仍然值得看见).
        string? openPath = filePath;
        if (Path.GetExtension(filePath).Equals(".json", StringComparison.OrdinalIgnoreCase)
            && cat is FolderCategory.TestPlans or FolderCategory.TestCases or FolderCategory.TestReports)
        {
            var mdSibling = Path.ChangeExtension(filePath, ".md");
            openPath = File.Exists(mdSibling) ? mdSibling : null;

            if (openPath == null)
                return $"成功: 文件已{(toolName == "create_file" ? "创建" : "打开")} - {fileName}"
                     + "（测试资源的 json 是内部数据，未自动在编辑器中打开；交付请用 markdown）";
        }

        var autoOpen = openPath;

        // ★★★ 2026-12-08（QA-ICM 实测两次踩到）：**写盘结果不能被 UI 副作用污染**。
        //   文件已经写成功了，后面只是"刷新资源树 / 打开编辑器"这种锦上添花的事；
        //   在 CLI / 定时任务里 `_ea`、`_regionManager`、`PendingEditorOpen` 都可能是 null，
        //   旧实现直接 `_ea.GetEvent` / `_regionManager.RequestNavigate` ⇒ NRE ⇒ 工具回"失败"
        //   ⇒ 模型以为没写进去，改用 shell 重写一遍（实测：文件在盘上，模型还在重试）。
        //   所以这里整段 try/catch：UI 出错只记日志，绝不改变工具回执。
        try
        {
        if (_ea is not null) await UiThread.RunAsync(() =>
        {
            _ea.GetEvent<RefreshExplorerEvent>().Publish();

            if (autoOpen == null) return;

            // ★ 对话创建文件 → 用编辑器(Monaco)打开:
            //   ① 先登记"待编辑器打开"(有状态)——即便编辑器此刻还没构造(用户从未打开过
            //      编辑器时首次创建文件),请求也不会像一次性事件那样被丢弃;
            //   ② 显式切到编辑器视图:ContentRegion = ScenarioView(其内含 MonacoRegion →
            //      MonacoView),并同步 CurrentView,保证用户一定能看到编辑器;
            //   ③ 再广播快路径事件:编辑器已就绪时立即打开(并由消费者销账).
            _appContext?.PendingEditorOpen?.Request(autoOpen);

            _regionManager?.RequestNavigate("ExplorerRegion", "ExplorerPanel");
            _regionManager?.RequestNavigate("ContentRegion", "ScenarioView");
            _appContext?.CurrentView = "ScenarioView";

            _ea.GetEvent<OpenRawFileEvent>().Publish(autoOpen);
        });
        }
        catch (Exception ex)
        {
            // UI 副作用失败只记日志：文件已经在盘上，回执必须是"成功"。
            LogService.Instance.AddLog("BuiltinTools",
                $"[{toolName}] 写盘后刷新 UI 失败（不影响文件）：{ex.Message}", "warning");
        }

        return $"成功: 文件已{(toolName == "create_file" ? "创建" : "打开")} - {fileName}"
             + (autoOpen != filePath ? $"（已打开可读版 {Path.GetFileName(autoOpen)}）" : "");
    }

    private static async Task<string> ExecuteReadFileAsync(Dictionary<string, string> args)
    {
        string rawPath = args.GetValueOrDefault("path",
                          args.GetValueOrDefault("fileName", ""));
        string catStr = args.GetValueOrDefault("category", "");
        string encName = args.GetValueOrDefault("encoding", "utf-8");
        string fileName = rawPath;

        // 支持 "category/filename"（★ 2026-12-08：与 create_file 同一口径，
        // 否则"分类下的子目录"读不回来）
        (catStr, fileName) = SplitCategoryPath(catStr, rawPath);

        // ★★★ 2026-11-17:带 ".." 一律按"越界"回答.
        //   否则 `../x.log` 会被拆成 category=".." ⇒ 落进"无法解析目录分类 [..]",
        //   模型以为分类名写错,于是换着写法重试(与 10:37 那次"文件不存在"同一个坑).
        //   越界是能力边界,不是猜错名字 —— 说清边界并指路,它才不会绕道自己写脚本.
        if (catStr.Contains("..", StringComparison.Ordinal) || fileName.Contains("..", StringComparison.Ordinal))
        {
            return $"错误: 路径在工作区之外 [{rawPath}]，read_file 不能用 .. 跳目录。\n"
                 + "读运行日志：先 list_logs 看有哪些文件，再 read_file(category=\"logs\", path=\"<子目录>/<文件名>\", tail=120)。\n"
                 + "读工作区外的文件：用 read_external_file(absolutePath=\"<绝对路径>\")（会请用户批准一次）。";
        }

        // 校验 category
        // ★ 容错(2026-10-23):AI 常把技能名当成 category(如 category="electrical-schematic-gen").
        //   若 SkillTemplates 下确实存在同名技能目录,自动纠正为 category=SkillTemplates + 子路径.
        //
        // ★★★ 容错(2026-11-15,P1):**日志目录**.
        //   ToolResultPruner 把超长工具输出落盘到 <AppLogFiles.LogsDirectory>/toolout/,
        //   返回的 locator 形如 "toolout/x.txt".它没有对应的 FolderCategory
        //   (FolderCategory.Logs 指的是"工作空间→产品→版本"下的 Logs,与 TestStudio/logs 不同根),
        //   所以旧实现必然返回"无法解析目录分类"⇒ 模型拿不到全文,只能原样重跑同一调用,
        //   正是剪枝本来要消灭的死循环.这里加一条兜底:catStr 是日志目录下真实存在的子目录时读那里.
        FolderCategory cat = default;
        string? logsPath = null;

        // ★★★ 2026-11-17(P1):logs 别名 = **运行日志根目录**(<BaseDirectory>/TestStudio/logs).
        //
        //   它和 FolderCategory.Logs 不是一个根:后者是"工作空间 → 产品 → 版本 → Logs".
        //   此前两个最该能读的文件都读不到:
        //     ① 根级主日志 logs/TestStudio.log(locator 不带 "/" ⇒ catStr 为空 ⇒ 旧兜底直接 null)
        //     ② 会话日志 logs/sessions/<id>.messages.jsonl(扩展名白名单里没有 .jsonl)
        //   给一个显式别名后:
        //     read_file(category="logs", path="TestStudio.log", tail=120)
        //     read_file(category="logs", path="sessions/<id>.messages.jsonl", tail=60)
        if (IsLogsAlias(catStr))
        {
            logsPath = TryResolveLogsFile(fileName);
            if (logsPath is null)
                return $"错误: 日志目录里没有 [{fileName}]。先用 list_logs 看看有哪些文件"
                     + $"（根目录: {Core.Helpers.AppLogFiles.LogsDirectory}）。";
        }
        else if (!Enum.TryParse<FolderCategory>(catStr, true, out cat))
        {
            // ① 裸文件名恰好是 logs 根下的日志(模型常直接写 path="TestStudio.log");
            // ② toolout/ 这类剪枝 locator(子目录在 logs 下真实存在).
            logsPath = TryResolveLogsFile(fileName) ?? TryResolveLogsPath(catStr, fileName);

            if (logsPath is null)
            {
                try
                {
                    var skillRoot = _storage.GetFolder("", "", FolderCategory.SkillTemplates);
                    var guessDir = Path.Combine(skillRoot, catStr);
                    if (!string.IsNullOrWhiteSpace(catStr) && Directory.Exists(guessDir))
                    {
                        fileName = string.IsNullOrWhiteSpace(fileName) ? catStr : Path.Combine(catStr, fileName);
                        cat = FolderCategory.SkillTemplates;
                    }
                    else
                    {
                        return $"错误: 无法解析目录分类 [{catStr}]。" +
                               $"支持的值: [{string.Join(", ", AllCategoryNames)}]。" +
                               (Directory.Exists(skillRoot)
                                   ? $" 若想读技能文档，请用 category=\"SkillTemplates\" + path=\"<技能名>/{Path.GetFileName(fileName)}\"" +
                                     $"（现有技能: {string.Join(", ", Directory.GetDirectories(skillRoot).Select(Path.GetFileName))}）。"
                                   : "");
                    }
                }
                catch
                {
                    return $"错误: 无法解析目录分类 [{catStr}]。" +
                           $"支持的值: [{string.Join(", ", AllCategoryNames)}]";
                }
            }
        }

        // 校验扩展名(只允许文本类文件)
        // ★ 2026-11-17:加 .jsonl —— 会话日志与收件箱都是 jsonl(一行一条),
        //   不放行等于"最该能读的诊断文件读不了".
        string ext = Path.GetExtension(fileName).ToLowerInvariant();
        if (ext is not (".json" or ".jsonl" or ".txt" or ".md" or ".log" or ".py" or ".js" or ".ps1" or ".bat"))
            return $"错误: read_file 仅支持 .json / .jsonl / .txt / .md /.log /.py /.js /.ps1 /.bat 文件，当前文件类型为 [{ext}]。" +
                   "如需读取其他类型，请使用对应工具。";

        // 解析编码(兼容旧式 GBK 文件)
        Encoding encoding;
        try
        {
            Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
            encoding = Encoding.GetEncoding(encName);
        }
        catch
        {
            encoding = Encoding.UTF8;
        }

        string filePath;
        if (logsPath is not null)
        {
            // 日志目录兜底命中(toolout/ 等):路径已在 TryResolveLogsPath 里做过根目录校验
            filePath = logsPath;
        }
        else
        {
            string prod = _appContext.CurrentProductModel?.ProductName ?? "";
            string ver = _appContext.CurrentVersionModel?.VersionNumber ?? "";
            string folder = _storage.GetFolder(prod, ver, cat);
            filePath = Path.Combine(folder, fileName);
        }

        // ★★★ 2026-11-17:**"越界"与"不存在"必须分开报**.
        //
        //   实测(10:37:23):模型拿 `..\..\..\Desktop\AI 翻译工作台方案划.md` 来读,这里回
        //   "文件不存在 […],请先用 list_directory 确认文件名"——文件明明存在.
        //   模型于是以为路径拼错:先 list_directory,再换相对层级,最后放弃工具改用 run_shell
        //   自己写 PowerShell 去读.用户看到的就是"它不用工具,自己写脚本".
        //   越界是**能力边界**,不是它猜错了名字;说清楚边界才不会诱发换着花样重试.
        if (!File.Exists(filePath))
        {
            var escapes = Path.IsPathRooted(fileName)
                          || fileName.Contains("..", StringComparison.Ordinal);
            if (escapes)
            {
                return $"错误: 路径在工作区之外 [{fileName}]。read_file 只能读工作区分类目录里的文件"
                     + $"（当前解析到 {filePath}）。\n"
                     + "工作区外的文件请这样做：① 名字不确定就先用 SearchFiles(pattern, path=\"<绝对目录>\") 搜到确切路径；"
                     + "② 读内容用 read_external_file(absolutePath=\"<绝对路径>\")（会请用户批准一次）；"
                     + "③ 用户不批准就如实告知，不要自己写脚本绕过。";
            }

            return $"错误: 文件不存在 [{fileName}]，请先用 list_directory 确认文件名。";
        }

        string content = await File.ReadAllTextAsync(filePath, encoding);

        // ★★★ 2026-11-17:读侧也要规范化.
        //   Word 导出的文本带 CR 换行与 BEL 分隔符:直接回给模型会白付 token
        //   (不可见字符照样计入输入),而且下一步写出去又把脏东西带回去.
        //   先规范化再按 offset 切片 ⇒ 续读游标与返回文本始终同一块.
        content = Core.Helpers.TextNormalizer.Normalize(content);

        // ★★★ 2026-11-17:日志要看**末尾**(最新),不是开头.
        //   主日志几 MB,会话 jsonl 上千行 —— 给前 8000 字符等于什么都没说,
        //   模型于是反复"再读一次"或干脆改用 shell.tail>0 只回最后 N 行;
        //   仍超上限时保留**最新**的那段(截前面,不截后面).
        const int MaxChars = 8000;

        if (int.TryParse(args.GetValueOrDefault("tail", "0"), out var tailLines) && tailLines > 0)
        {
            var lines = content.Split('\n');
            int end = lines.Length;
            while (end > 0 && string.IsNullOrWhiteSpace(lines[end - 1])) end--;   // 去尾部空行

            int from = Math.Max(0, end - tailLines);
            string slice = string.Join('\n', lines[from..end]);

            bool clipped = slice.Length > MaxChars;
            if (clipped) slice = slice[^MaxChars..];

            var note = from > 0 ? $"（末尾 {end - from} 行 / 共 {end} 行）" : $"（共 {end} 行）";
            return $"[{fileName}]{note}:\n\n"
                 + (clipped ? "…（内容过长，已保留最新的一段）\n" : "")
                 + slice;
        }

        // ★ offset 续读(2026-10-23):AI 读长文档时,工具结果中间件会截断显示,
        //   旧实现没有续读入口 → AI 反复重试同一调用形成死循环.现在支持从 offset 字符处续读.
        int startOffset = 0;
        if (int.TryParse(args.GetValueOrDefault("offset", "0"), out var reqOffset) && reqOffset > 0)
        {
            if (reqOffset >= content.Length)
                return $"错误: offset={reqOffset} 已超出文件长度（{content.Length} 字符），无需续读。";
            startOffset = reqOffset;
            content = content[startOffset..];
        }

        // 超长内容截断,避免撑爆上下文窗口(保留前 8000 字符;MaxChars 已在上方声明)
        bool truncated = content.Length > MaxChars;
        if (truncated)
            content = content[..MaxChars];

        var header = startOffset > 0 ? $"（从第 {startOffset} 字符续读）" : "";
        if (truncated)
        {
            int nextOffset = startOffset + content.Length;
            return $"[{fileName}]{header}（本次显示 {content.Length} 字符，原文更长）:\n\n{content}\n\n" +
                   $"⚠️ 本次为部分内容。继续读请调用 read_file 并传 offset={nextOffset}（可重复直至读完）。" +
                   "读技能文档建议先读同目录 QUICKSTART.md（速览），或按需只读 references/ 下的指定章节，不要把整篇大文档读多遍。";
        }
        return $"[{fileName}]{header}:\n\n{content}";
    }

    /// <summary>
    /// 把"日志目录 locator"(如 <c>toolout/x.txt</c>)解析成真实路径;不命中返回 null.
    ///
    /// <para>★★★ 2026-11-15(P1):存在的唯一理由是 <see cref="Middlewares.ToolResultPruner"/>
    /// 的 spill 落点与 <c>FolderCategory.Logs</c> **不同根**:前者是
    /// <c>AppLogFiles.LogsDirectory</c>(<c>&lt;BaseDirectory&gt;/TestStudio/logs</c>),
    /// 后者是"工作空间→产品→版本→Logs".所以剪枝文案给的 locator 必须有一条能读通的路.</para>
    ///
    /// <para><b>安全</b>:只允许读日志根目录之内的文件(防 <c>..</c> 穿越);目录必须真实存在.</para>
    /// </summary>
    internal static string? TryResolveLogsPath(string? subDir, string fileName)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(subDir) || string.IsNullOrWhiteSpace(fileName)) return null;
            if (subDir.Contains("..") || fileName.Contains("..")) return null;

            var root = Path.GetFullPath(Core.Helpers.AppLogFiles.LogsDirectory);
            var dir = Path.Combine(root, subDir);
            if (!Directory.Exists(dir)) return null;

            var full = Path.GetFullPath(Path.Combine(dir, fileName));
            if (!full.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                return null;

            return full;
        }
        catch
        {
            return null;   // 路径非法一律当成"不是日志 locator",让调用方继续走原有错误分支
        }
    }

    /// <summary>
    /// 是否用了"日志"这个名字当分类.读的是**运行日志根目录**
    /// (<see cref="Core.Helpers.AppLogFiles.LogsDirectory"/>),不是工作区的 Logs 分类.
    /// </summary>
    private static bool IsLogsAlias(string? catStr)
        => !string.IsNullOrWhiteSpace(catStr)
           && (catStr.Trim().Equals("logs", StringComparison.OrdinalIgnoreCase)
               || catStr.Trim().Equals("log", StringComparison.OrdinalIgnoreCase)
               || catStr.Trim().Equals("日志", StringComparison.Ordinal)
               || catStr.Trim().Equals("运行日志", StringComparison.Ordinal));

    /// <summary>
    /// 把 logs 根下的相对路径解析成真实路径;越界 / 不存在一律 null.
    /// <para>★★★ 2026-11-17:与 <see cref="TryResolveLogsPath"/> 的分工——那个要求"子目录已存在"
    /// (用于 <c>toolout/x.txt</c> 这种剪枝 locator),这个只看**文件是否存在**,
    /// 因此能读根级 <c>TestStudio.log</c> 与 <c>sessions/*.jsonl</c>.</para>
    /// </summary>
    internal static string? TryResolveLogsFile(string fileName)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(fileName) || fileName.Contains("..")) return null;

            var root = Path.GetFullPath(Core.Helpers.AppLogFiles.LogsDirectory);
            var full = Path.GetFullPath(Path.Combine(root, fileName));
            if (!full.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                return null;

            return File.Exists(full) ? full : null;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// 列出运行日志目录(子目录 + 最近文件),给"先看看有什么"用.
    /// <para>没有入口时模型只能猜文件名和日期——实测:报障后它只能回"我看不到日志",
    /// 或者干脆去 <c>run_shell</c> 里翻.</para>
    /// </summary>
    [Description("列出运行日志（产品 logs 目录）里的子目录与最近的日志文件：名称、大小、修改时间。"
        + "排查\"为什么没成功 / 为什么慢\"时先用它，再用 read_file(category=\"logs\", path=\"ToolCallLogs/20261117.log\", tail=120) 读尾部。")]
    public static string ListLogs(
        [Description("只看某个子目录（ToolCallLogs / sessions / Stuck / ContextBudget / TokenUsage / toolout / archive），留空列全部")] string subdir = "",
        [Description("每个目录列最近几个文件（默认 5，范围 1~20）")] int take = 5)
    {
        string root = Core.Helpers.AppLogFiles.LogsDirectory;
        if (!Directory.Exists(root))
            return $"日志目录还不存在（应用可能刚启动）：{root}";

        take = Math.Clamp(take, 1, 20);

        var sb = new StringBuilder();
        sb.AppendLine($"运行日志根目录: {root}");
        sb.AppendLine("读法: read_file(category=\"logs\", path=\"<子目录>/<文件名>\", tail=120)");
        sb.AppendLine();

        // 根级文件:TestStudio.log / *-crash.log / teststudio-gen-timing.log …
        try
        {
            var rootFiles = new DirectoryInfo(root).GetFiles()
                .OrderByDescending(f => f.LastWriteTimeUtc).ToList();
            if (rootFiles.Count > 0)
            {
                sb.AppendLine($"【根目录】{rootFiles.Count} 个文件");
                foreach (var f in rootFiles.Take(take))
                    sb.AppendLine($"- {f.Name}  {HumanSize(f.Length)}  {f.LastWriteTime:MM-dd HH:mm:ss}");
                if (rootFiles.Count > take) sb.AppendLine($"  …另有 {rootFiles.Count - take} 个更早的");
                sb.AppendLine();
            }
        }
        catch (Exception ex)
        {
            sb.AppendLine($"[根目录读取失败] {ex.Message}");
        }

        IEnumerable<DirectoryInfo> dirs;
        try
        {
            dirs = new DirectoryInfo(root).GetDirectories();
            if (!string.IsNullOrWhiteSpace(subdir))
                dirs = dirs.Where(d => d.Name.Equals(subdir.Trim(), StringComparison.OrdinalIgnoreCase));
        }
        catch (Exception ex)
        {
            return sb.Append($"[子目录枚举失败] {ex.Message}").ToString();
        }

        int shown = 0;
        foreach (var dir in dirs.OrderBy(d => d.Name, StringComparer.OrdinalIgnoreCase))
        {
            try
            {
                var files = dir.GetFiles().OrderByDescending(f => f.LastWriteTimeUtc).ToList();
                sb.AppendLine($"【{dir.Name}/】{files.Count} 个文件");
                foreach (var f in files.Take(take))
                    sb.AppendLine($"- {dir.Name}/{f.Name}  {HumanSize(f.Length)}  {f.LastWriteTime:MM-dd HH:mm:ss}");
                if (files.Count > take) sb.AppendLine($"  …另有 {files.Count - take} 个更早的");
                sb.AppendLine();
                shown++;
            }
            catch (Exception ex)
            {
                sb.AppendLine($"[{dir.Name}/ 读取失败] {ex.Message}");
            }
        }

        if (shown == 0 && !string.IsNullOrWhiteSpace(subdir))
            sb.AppendLine($"没有名为 [{subdir}] 的日志子目录。可用的见上方列表。");

        return sb.ToString().TrimEnd();
    }

    /// <summary>
    /// 死信队列的读取入口(2026-11-17,审计 P0-1 第二阶段).
    ///
    /// <para><b>为什么必须是工具</b>:死信的价值全在"下一轮还能捡回来".写在磁盘上但没人读,
    /// 它只是一份没人看的档案——模型照样会说"我不记得刚才那条参数了",然后凭记忆重写一遍,
    /// 于是失败的是<b>另一件</b>事.这里把原样参数交回给它,重投才有依据.</para>
    ///
    /// <para><b>不提供"自动重投"</b>:有副作用的调用必须重新过一次审批(可能上次已经生效),
    /// 这是本项目一贯的边界——宁可多一次确认,也不要静默地把事做两遍.</para>
    /// </summary>
    [Description("列出「失败后进了死信」的工具调用（同一工具 + 同一参数会合并成一条）：工具名、原样参数、尝试次数、错误、时间。"
        + "要重投某一条时：先核实上一次是否已生效（有副作用的尤其要看），再带**原样参数**重新调用那个工具。")]
    public static string ListDeadLetters(
        [Description("只看某个工具的（如 RemoteHostExec），留空列全部")] string tool = "",
        [Description("最多列几条（默认 10，范围 1~30）")] int take = 10)
    {
        take = Math.Clamp(take, 1, 30);

        IReadOnlyList<Middlewares.DeadLetterEntry> open;
        try
        {
            open = Middlewares.DeadLetterStore.ListOpen(Core.Models.AgentSessionScope.Effective, take);
        }
        catch (Exception ex)
        {
            return $"读取死信失败（不影响继续干活）：{ex.Message}";
        }

        if (!string.IsNullOrWhiteSpace(tool))
            open = open.Where(e => e.Tool.Equals(tool.Trim(), StringComparison.OrdinalIgnoreCase)).ToList();

        if (open.Count == 0)
        {
            return string.IsNullOrWhiteSpace(tool)
                ? "没有未处理的死信（失败但没有留下待办）。"
                : $"没有 `{tool.Trim()}` 的死信。";
        }

        var sb = new StringBuilder();
        sb.AppendLine($"未处理的死信 {open.Count} 条（新的在前；死信目录 {Middlewares.DeadLetterStore.Root}）：");
        sb.AppendLine("重投纪律：① 先核实上一次是否已生效（读文件 / 查列表 / 看进程）；② 用下面的原样参数重新调用，不要凭记忆重写。");
        sb.AppendLine();

        foreach (var e in open)
        {
            sb.AppendLine($"[{e.Id}] {e.Tool} · 尝试 {e.Attempts} 次 · {e.Code} · {e.LastAt:MM-dd HH:mm:ss}");
            sb.AppendLine($"  错误: {Trim(e.Error, 300)}");
            sb.AppendLine($"  参数: {Trim(e.Args, 600)}");
            sb.AppendLine();
        }

        sb.AppendLine("（同一工具 + 同一参数后来成功了，这一条会自动销账，不用手工清理。）");
        return sb.ToString().TrimEnd();
    }

    private static string Trim(string? text, int max)
    {
        var value = (text ?? "").Trim();
        return value.Length <= max ? value : value[..max] + "…";
    }

    private static string HumanSize(long bytes)
        => bytes >= 1024 * 1024 ? $"{bytes / 1024.0 / 1024.0:F1} MB"
         : bytes >= 1024 ? $"{bytes / 1024.0:F0} KB"
         : $"{bytes} B";

    private static async Task<string> ExecuteListDirectoryAsync(Dictionary<string, string> args)
    {
        string catStr = args.GetValueOrDefault("category", "");
        string ext = args.GetValueOrDefault("extension", "");

        if (!Enum.TryParse<FolderCategory>(catStr, true, out var cat))
            return $"错误: 无法解析目录分类 [{catStr}]。";

        string prod = _appContext.CurrentProductModel?.ProductName ?? "";
        string ver = _appContext.CurrentVersionModel?.VersionNumber ?? "";
        string folder = _storage.GetFolder(prod, ver, cat);

        if (!Directory.Exists(folder))
            return $"目录不存在: {folder}";

        // ★ 技能库是"分类根 / 技能名 / 文件"两级结构,必须两层级列出;
        //   否则根下只有子目录,GetFiles 拿不到文件 → 误报"目录为空"(2026-10-23 AI 卡死现场).
        if (cat == FolderCategory.SkillTemplates)
        {
            var subDirs = Directory.GetDirectories(folder);
            if (subDirs.Length == 0) return $"[{catStr}] 目录为空（未安装任何技能）";
            var sb = new System.Text.StringBuilder();
            sb.AppendLine($"[{catStr}] 共 {subDirs.Length} 个技能（读取：category=\"SkillTemplates\" + path=\"<技能名>/SKILL.md\"）：");
            foreach (var dir in subDirs)
            {
                string skillName = Path.GetFileName(dir);
                var inner = Directory.GetFiles(dir, string.IsNullOrEmpty(ext) ? "*.*" : $"*{ext}");
                var subs = Directory.GetDirectories(dir).Select(d => Path.GetFileName(d) + "/");
                var names = inner.Select(Path.GetFileName).Take(12).ToList();
                sb.AppendLine($"- {skillName}/  [{(names.Count == 0 ? "（无同级文件）" : string.Join(", ", names))}]");
                if (subs.Any()) sb.AppendLine($"    子目录: {string.Join(", ", subs)}");
            }
            return sb.ToString().TrimEnd();
        }

        var files = Directory.GetFiles(folder, string.IsNullOrEmpty(ext) ? "*.*" : $"*{ext}");

        if (!files.Any())
        {
            var dirs = Directory.GetDirectories(folder).Select(Path.GetFileName).ToList();
            return dirs.Count > 0
                ? $"[{catStr}] 根目录没有文件，但有 {dirs.Count} 个子目录: {string.Join(", ", dirs)}（如需读取请把子目录名并入 path）"
                : $"[{catStr}] 目录为空";
        }

        var resultList = new List<string>();

        foreach (var filePath in files)
        {
            string fileName = Path.GetFileName(filePath);
            string displayName = fileName;

            // 如果是 JSON 文件,尝试读取其内部的逻辑名称
            if (Path.GetExtension(filePath).ToLower() == ".json")
            {
                try
                {
                    // 为了性能,不使用完整反序列化,只解析必要的属性
                    string content = await File.ReadAllTextAsync(filePath);
                    var jsonDoc = JsonDocument.Parse(content);

                    // 尝试匹配你 JSON 里的 "name" 字段
                    if (jsonDoc.RootElement.TryGetProperty("name", out var nameProp))
                    {
                        displayName = $"{nameProp.GetString()} ({fileName})";
                    }
                    else if (jsonDoc.RootElement.TryGetProperty("title", out var titleProp))
                    {
                        displayName = $"{titleProp.GetString()} ({fileName})";
                    }
                }
                catch
                {
                    // 解析失败则保持原样
                }
            }
            resultList.Add($"- {displayName}");
        }

        return $"[{catStr}] 目录下的资源列表（格式：逻辑名称 (物理文件名)）:\n" + string.Join("\n", resultList);
    }

}

