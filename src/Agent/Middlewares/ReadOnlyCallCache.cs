// ─────────────────────────────────────────────────────────────────────────────
// ReadOnlyCallCache —— 只读工具的"同参短路"(2026-11-15)
//
// 解决的具体现象:模型把一条命令/一次目录列举原样重跑,拿到**被剪枝过的同样内容**,
// 于是再换目录重跑……一轮对话烧掉 20 多次请求(实测 318k 输入).
//
// 做法不是"拦住它"(RunBudgetGuard 第 4 次才拦,前三照样真跑真发),
// 而是"让重跑没有意义":同工具 + 同参 + 短窗口内再次调用,**不执行**,
// 直接告诉它"刚跑过,结果没变,上次内容在哪".
//
// ★★★ 三条边界(改前必读):
//   ① **只读白名单**.任何写/执行类工具(CreateFile/RunShellCommand/RunPythonSandbox…)
//      绝不缓存——它们的副作用不可重放;
//   ② **任何非缓存工具执行后整表清空**.模型刚写完文件再读,参数可能一模一样,
//      不清就等于喂它旧内容.宁可少省一点,也不能给错数据;
//   ③ **失败结果不入缓存**.超时/网络错误要允许重试,缓存住等于把偶发故障钉成永久.
//
// 可关:`logs/tool-cache.txt` 写 `off`;`ttl=秒` 调窗口.
// ─────────────────────────────────────────────────────────────────────────────

namespace Agent.Middlewares;

public static class ReadOnlyCallCache
{
    public const int DefaultTtlSeconds = 90;
    public const int MaxEntries = 256;

    /// <summary>
    /// 可短路的工具.**只放"读世界"的**:
    /// 结果只取决于磁盘/服务器内容,且短期内重跑必然得到同样的东西.
    /// ★ 刻意不含 GetExecutionStatus / GetCurrentView 这类"读活状态"的工具——
    ///   它们本来就是用来观察变化的,缓存等于让模型看不到变化.
    /// </summary>
    private static readonly HashSet<string> Cacheable = new(StringComparer.OrdinalIgnoreCase)
    {
        "ReadFile", "ListDirectory", "GlobalSearch", "DocSearchHandler", "SearchDocs",
        "ReadUrl", "WebSearch",
        "SosGetDatabases", "SosGetProjectTree", "SosGetFileList", "SosSearchFiles",
        "SosSearchContent", "SosGetFile", "SosGetFileInfo", "SosGetFileHistory",
        "SosGetProject", "SosGetProjectHistory",
    };

    /// <summary>
    /// 会改变"世界"的工具(写文件 / 跑命令 / 改配置 / 跑测试).
    /// 只有它们执行后才需要清缓存;TodoWrite / AppendWorkingMemory / GoalBegin 这类
    /// 不碰磁盘的调用**不能清**——否则模型每写一次待办,前面攒的读缓存就全废,
    /// 短路等于没做(实测这种交替调用很常见).
    ///
    /// <para>★★ 2026-11-15(T7):**本表只用于"要不要自动重试"(T4)**.
    /// 缓存清空已改用 <see cref="MayInvalidateCache"/>(只读白名单取反),
    /// 那里不需要登记新写盘工具——见下面那段注释.</para>
    /// </summary>
    private static readonly HashSet<string> Mutating = new(StringComparer.OrdinalIgnoreCase)
    {
        "CreateFile", "WriteJsonFile", "RunShellCommand", "RunPythonSandbox", "RunScript",
        // ★ 2026-12-08（A1）：定点替换也是写盘。不登记会被当成只读 ⇒ 超时后自动重试一次，
        //   同一个替换会被做两遍（第二遍还会因为"找不到 oldText"报错，看起来像工具坏了）。
        "EditFile",
        "RunInTerminal", "SendTerminalCommand", "ConnectHost", "ResetTerminalContext",
        "InstallSkill", "UninstallSkill", "CreateSkill", "SetSkillEnabled",
        "RegisterMcpServer", "ReloadMcpConfig", "ControlMcpServer", "SwitchView",
        "RunSelectedTestCases", "RunPerformanceTest", "StopTestExecution", "ResetExecutionState",
        // ★ 2026-12-06：安全扫描已合并为 7 个入口，写操作是 SecConnect（连接/断开）、
        //   SecScan（起扫/停止）、SecThirdParty（nmap/nuclei）、SecFalsePositive（改误报清单）。
        //   SecTargets / SecReport / SecAnalyze 是只读，**不进**这张"不缓存"名单。
        "SecConnect", "SecScan", "SecThirdParty",
        // 2026-11-19：改本地误报清单（加/删/整表替换）
        "SecFalsePositive",
        // 2026-11-20：写操作补登记 —— 未登记会被当成只读，超时自动重试一次
        //   （= 重复停扫/重复写报告/重复断连），而幂等账本也不知道做过。
        "StopSecurityScan", "GenerateSecurityReport", "DisconnectGvm", "TranslateSecurityReport",
        // 2026-11-19：AWVS / AppScan 的**写调度器**（connect/start/stop 都在里面；
        //   调度器是单个工具名，所以只能整包登记 —— 读的那两个不进这张表）
        "AwvsControl", "AppScanControl",
        "GenerateTestPlanMindMap", "CreateProductVersion", "OpenResource",
        // 2026-11-20：从 SFTP 拿包并部署（上传 + 执行 install.sh/业务脚本）——
        //   强副作用且不可逆，绝不能因为"超时"自动重试一次（= 重复装一遍）。
        "HostDeployFromFtp", "HostRollbackDeploy",

        // ★★★ 2026-11-17(审计 P0-1 补漏):全仓注册 106 个工具,本表原来只登记 43 个 ——
        //   下面这批都**明确有副作用**却没登记,后果是两条静默失效:
        //   ① T4"副作用不自动重试"对它们无效(超时后自动重跑一次);
        //   ② 幂等账本不覆盖它们(崩溃恢复时不知道做没做过).
        //   判据:会改远端/本地文件,改任务状态,发请求或操作浏览器的一律登记.

        // 远程主机(2026-11-17 新增,当时漏登记 —— 最危险的漏项)
        "RemoteHostExec", "RemoteHostCopy",
        // 2026-11-19：写主机清单/监控清单（改配置 + 落盘）
        "RemoteHostAdd", "MonitorAddTarget",
        // 文档库写操作
        "SosAddFile", "SosAddFolder", "SosAddLabel", "SosBuildTextIndex",
        "SosCheckInFile", "SosCheckInProject", "SosCheckOutFile", "SosCheckOutProject",
        "SosCreateProject", "SosDelete", "SosRename", "SosUndoCheckOut",
        // 2026-11-20：知识库（RAG 文档库）—— 落文档、写技能、重建索引都改了磁盘/索引库。
        //   Reindex 特别要登记：索引可能要几十秒，超时自动重跑会两份任务同时写清单。
        "AddToKnowledgeBase", "SosPullToKnowledgeBase", "CreateKnowledgeSkill", "ReindexKnowledgeBase",
        // 任务/定时
        "ScheduleTask", "CreateSchedule", "CancelScheduledTask",
        // 执行状态机(改的是"这一轮怎么跑",重试等于把状态推两格)
        "AbortTestCase", "ForceStepPass", "ProceedToNextStep", "SkipCurrentStep",
        "RedirectCurrentStep", "PauseTestExecution", "ResumeTestExecution", "StopAllTests",
        "SetExecutionMode", "EnableStepByStepMode", "DisableStepByStepMode",
        "SetPanelStatus", "InjectTestContext",
        // 浏览器操作(Eval 能改 DOM 并发请求;Screenshot 会落盘)
        "BrowserOpen", "BrowserClose", "BrowserClick", "BrowserType", "BrowserEval", "BrowserScreenshot",
        // ★ 2026-11-19 浏览器协同（人机共操作内置浏览器）：点击会真的改远端状态，
        //   不登记 ⇒ 超时会被自动重试一次（等于点两下），幂等账本也不知道做过。
        "BrowserClickText", "BrowserClickIndex", "BrowserSwitchFrame",
        // 安全扫描连接(持有会话状态)
        "ConnectGvm",
        // 报告/分析类可能落盘
        "AnalyzeConsolidatedReport", "AnalyzeSecurityReport",
    };

    /// <summary>
    /// 明确"不碰磁盘,也不改变世界"的工具:即便不在 <see cref="Cacheable"/> 里,也**不必**清缓存.
    /// 只放纯内存/纯读状态的工具;拿不准的一律不加(宁可多清一次表,不可喂旧数据).
    /// </summary>
    private static readonly HashSet<string> Harmless = new(StringComparer.OrdinalIgnoreCase)
    {
        "TodoWrite", "TodoUpdate", "AppendWorkingMemory", "GoalBegin", "GoalUpdate",
        // ★ 2026-11-17:死信读取只读不写,清表没有意义.
        //   ★ 刻意**不进** Cacheable:死信会在对话进行中新增,缓存住等于告诉模型"没有新死信".
        "ListDeadLetters",
        // ★ 2026-11-19：工具发现只读内存里的工具池，不碰世界。
        //   放进 Cacheable 是错的（池会随 RequestTools 变化），放进 Mutating 更错（会清掉读缓存）。
        "FindTools", "RequestTools", "DropTools", "GetActiveToolsList",
        // ★ 2026-11-28：服务端 KB 四个 HTTP 只读调用。远端查询不改本地世界，
        //   但**不进 Cacheable**：文档会更新、429 也计费，缓存住等于给旧依据。
        "kb_http_capabilities", "kb_http_search", "kb_http_read", "kb_http_verify",
        "kb_http_current_version",
    };

    private sealed record Entry(DateTime AtUtc, int Chars, string? Locator, string Tool, string Args);

    private static readonly object Gate = new();
    private static readonly Dictionary<string, Entry> Map = new(StringComparer.Ordinal);

    /// <summary>
    /// ★★★ 2026-11-16(三次深挖):LRU 队列换成链表 + 节点索引.
    ///
    /// <para>旧写法是 `Queue&lt;string&gt;` 且 <c>Remember</c> 无条件入队:
    /// 同一个 key 被重复记 N 次就往队列里堆 N 份,而 <c>Map</c> 只有一条 ⇒
    /// ① 队列无界增长(回收条件看的是 <c>Map.Count &gt; MaxEntries</c>,永远不触发);
    /// ② 淘汰时用**过期的重复 key** 去 <c>Map.Remove</c>,删掉的却是刚写进去的新鲜条目
    ///    (等于白记,下一次又 miss).</para>
    /// <para>链表版本三个操作都是 O(1):命中/写入移到头,淘汰从尾取,TTL 过期按节点摘.
    /// 队头 = 最近使用,队尾 = 最久不用 —— 这才是真正的 LRU,而不是"插入序".</para>
    /// </summary>
    private static readonly LinkedList<string> Order = new();
    private static readonly Dictionary<string, LinkedListNode<string>> Nodes = new(StringComparer.Ordinal);

    private static bool _loaded;
    private static bool _enabled = true;
    private static int _ttlSeconds = DefaultTtlSeconds;

    public static bool IsCacheable(string? toolName)
        => !string.IsNullOrWhiteSpace(toolName) && Cacheable.Contains(toolName);

    /// <summary>该工具执行后是否可能让已缓存的结果过期.</summary>
    public static bool IsMutating(string? toolName)
        => !string.IsNullOrWhiteSpace(toolName) && Mutating.Contains(toolName);

    /// <summary>
    /// ★★★ 2026-11-15(P2,T7):执行完这个工具后要不要**清空读缓存**.
    ///
    /// <para><b>为什么不能沿用 <see cref="IsMutating"/></b>:那张表是手写枚举,新写一个写盘工具
    /// 忘了登记 ⇒ 写完不清缓存 ⇒ 模型拿到旧内容,而且**没有任何日志能看出来**.
    /// 这与 T4(不重试副作用工具)是两条不同的策略,别合并:</para>
    /// <list type="bullet">
    /// <item>T4 判"要不要自动重跑"——必须**只**看已知副作用(宽判会把 GetExecutionStatus
    /// 这类"读活状态"工具的重试也禁掉,属于新回归);</item>
    /// <item>T7 判"要不要清缓存"——**安全侧默认成立**:只有显式列入只读白名单的才不用清,
    /// 其余(含未来新工具)一律视为"可能改变世界",清表.</item>
    /// </list>
    /// <para>代价是 GetExecutionStatus 这类工具会顺带清表(少省一点),换来的是
    /// "新工具忘了登记就读到旧数据"这个静默故障不再可能发生.</para>
    /// </summary>
    public static bool MayInvalidateCache(string? toolName)
    {
        if (string.IsNullOrWhiteSpace(toolName)) return true;   // 不知道是谁 ⇒ 保守清表
        if (Cacheable.Contains(toolName)) return false;         // 只读白名单:结果不受自己影响
        if (Harmless.Contains(toolName)) return false;          // 明确不碰磁盘
        return true;
    }

    /// <summary>
    /// 命中则给出给模型看的短路文案,并返回 true(调用方**不要**执行工具).
    /// </summary>
    public static bool TryHit(string toolName, string? argsJson, out string stub)
    {
        stub = "";
        EnsureLoaded();
        if (!_enabled || !IsCacheable(toolName)) return false;

        var key = KeyOf(toolName, argsJson);
        var now = DateTime.UtcNow;

        lock (Gate)
        {
            if (!Map.TryGetValue(key, out var e)) return false;

            var age = now - e.AtUtc;
            if (age > TimeSpan.FromSeconds(_ttlSeconds))
            {
                // ★ TTL 过期也要三个容器一起摘,否则 Nodes/Order 会留下孤儿 key
                Map.Remove(key);
                if (Nodes.Remove(key, out var stale)) Order.Remove(stale);
                return false;
            }

            // ★ 命中 = 最近使用 ⇒ 移到队头(真 LRU 的"使用即续期")
            if (Nodes.TryGetValue(key, out var node))
            {
                Order.Remove(node);
                Order.AddFirst(node);
            }

            var locator = string.IsNullOrWhiteSpace(e.Locator)
                ? "上次结果已在对话历史里（若已被裁剪，请换参数重新取，不要原样重试）。"
                : $"上次结果全文在 {e.Locator}，需要细节直接按它读，不要原样重跑。";

            stub = $"[重复调用已短路] 「{toolName}」用完全相同的参数在 {age.TotalSeconds:F0} 秒前刚执行过，"
                   + $"结果没有变化（{e.Chars} 字符），本次**未重新执行**。\n{locator}";
            Hits++;
            return true;
        }
    }

    /// <summary>记一条成功结果.失败结果不要调这个(见类注释③).</summary>
    public static void Remember(string toolName, string? argsJson, int chars, string? locator)
    {
        EnsureLoaded();
        if (!_enabled || !IsCacheable(toolName) || chars <= 0) return;

        var key = KeyOf(toolName, argsJson);
        lock (Gate)
        {
            // ★★★ 2026-11-16(三次深挖):同 key 只保留一个节点;再次写入 = 移到队头(真 LRU).
            //   旧写法无条件 `Order.Enqueue(key)`:同一工具同参数重复执行 N 次(TTL 过期后重跑,
            //   或同一轮里被反复调用)就往队列里堆 N 份,而 `Map` 只有一条 ⇒
            //   ① 队列无界增长(回收条件看的是 `Map.Count > MaxEntries`,永远不触发);
            //   ② 更糟的是淘汰会拿**过期的重复 key** 去 `Map.Remove`,
            //     把刚写进去的**新鲜条目**删掉(等于白记,下一次又 miss).
            //   链表 + 节点索引让三个容器严格同长,且命中/写入都是 O(1) 的"移到队头".
            if (Nodes.TryGetValue(key, out var existing))
            {
                Order.Remove(existing);
                Order.AddFirst(existing);
            }
            else
            {
                Nodes[key] = Order.AddFirst(key);
            }

            Map[key] = new Entry(DateTime.UtcNow, chars, locator, toolName, argsJson ?? "");

            // 淘汰最久不用的:Map / Order / Nodes 必须始终同长
            while (Map.Count > MaxEntries && Order.Last is { } tail)
            {
                Order.RemoveLast();
                Nodes.Remove(tail.Value);
                Map.Remove(tail.Value);
            }
        }
    }

    /// <summary>当前缓存条目数(测试与排障用).</summary>
    internal static int EntryCount { get { lock (Gate) return Map.Count; } }

    /// <summary>LRU 链表长度.**必须与 <see cref="EntryCount"/> 相等**,否则就是记账漏了.</summary>
    internal static int OrderCount { get { lock (Gate) return Order.Count; } }

    /// <summary>
    /// 清空.**只在 <see cref="IsMutating"/> 的工具执行后调**:写文件/跑脚本可能让所有旧结果过期,
    /// 而我们没有能力按文件粒度追踪依赖,只能整表清.
    /// </summary>
    public static void Clear()
    {
        lock (Gate)
        {
            Map.Clear();
            Nodes.Clear();
            Order.Clear();
        }
    }

    /// <summary>命中次数(测试与排障用).</summary>
    public static int Hits { get; private set; }

    /// <summary>
    /// 缓存键 = **会话 + 工具 + 归一化参数**（2026-12-07，G4）。
    ///
    /// <para><b>为什么必须带会话</b>：旧键只有"工具+参数"，而缓存是**进程级静态**的。
    /// Web 宿主是多会话并存（每个 key 一个 <c>AgentService</c>），于是
    /// 会话 A 读过的文件内容，会话 B 用同样的参数调同一个工具会**直接拿到 A 的那份**——
    /// 跨用户的数据泄漏，而且日志里只显示"短路命中"，看不出串了会话。</para>
    ///
    /// <para>会话 id 取 <see cref="Core.Models.AgentSessionScope.Effective"/>（作用域优先、全局兜底），
    /// 与只读授权、死信、任务账同一把尺子；取不到时用 <c>-</c>（桌面单会话/单测）。</para>
    /// </summary>
    private static string KeyOf(string toolName, string? argsJson)
        => (Core.Models.AgentSessionScope.Effective ?? "-") + "\u001f"
           + toolName.ToLowerInvariant() + "\u001f" + Normalize(argsJson);

    /// <summary>参数归一:抹掉全部空白再比,否则模型换个缩进就能绕开判定.</summary>
    internal static string Normalize(string? argsJson)
    {
        var value = (argsJson ?? "").Trim();
        return string.Concat(value.Where(ch => !char.IsWhiteSpace(ch)));
    }

    /// <summary>失败结果不入缓存:超时/网络错误必须允许重试.</summary>
    public static bool LooksLikeFailure(string? result)
    {
        if (string.IsNullOrWhiteSpace(result)) return false;

        // ★ 2026-11-18:前缀判据收敛到 ToolError.IsFailureText(与中间件同一口径),
        //   这里只保留缓存侧特有的两条:"文本里提到超时" 与 "崩溃恢复的未知态".
        return Core.Models.ToolError.IsFailureText(result)
               || result.Contains("超时", StringComparison.Ordinal)
               || result.Contains("[TOOL_OUTCOME_UNKNOWN]", StringComparison.Ordinal);
    }

    private static void EnsureLoaded()
    {
        if (_loaded) return;
        _loaded = true;

        try
        {
            var path = Path.Combine(Core.Helpers.AppLogFiles.LogsDirectory, "tool-cache.txt");
            if (!File.Exists(path)) return;

            foreach (var raw in File.ReadAllLines(path))
            {
                var line = raw.Trim();
                if (line.Length == 0 || line.StartsWith('#')) continue;

                if (line.Equals("off", StringComparison.OrdinalIgnoreCase)) { _enabled = false; continue; }
                if (line.Equals("on", StringComparison.OrdinalIgnoreCase)) { _enabled = true; continue; }

                var eq = line.IndexOf('=');
                if (eq <= 0) continue;
                if (line[..eq].Trim().Equals("ttl", StringComparison.OrdinalIgnoreCase)
                    && int.TryParse(line[(eq + 1)..].Trim(), out var ttl))
                    _ttlSeconds = ttl is > 0 and <= 3600 ? ttl : DefaultTtlSeconds;
            }
        }
        catch { /* 配置读不到就用默认 */ }
    }

    /// <summary>测试用:直接改窗口(不想真等 90 秒).</summary>
    internal static void SetTtlForTests(int seconds)
    {
        _loaded = true;
        _enabled = true;
        _ttlSeconds = seconds;
    }

    /// <summary>测试用:重置内存状态(含配置缓存).</summary>
    internal static void ResetForTests()
    {
        lock (Gate)
        {
            Map.Clear();
            Nodes.Clear();
            Order.Clear();
        }
        Hits = 0;
        _loaded = false;
        _enabled = true;
        _ttlSeconds = DefaultTtlSeconds;
    }
}
