namespace AgentHost;

/// <summary>命令行参数（拒绝花哨：只认这几个，其余忽略；非法组合直接打帮助）。</summary>
internal sealed record HostOptions
{
    public string Urls { get; init; } = "http://127.0.0.1:5280";

    /// <summary>
    /// A2A gRPC 绑定地址（2026-12-01）。空 ＝ 不启用。
    /// <para>必须是**独立端口**：明文 HTTP/2（h2c）要求端点只允许 HTTP/2，
    /// 而浏览器页面走 HTTP/1.1，同一端口没法兼顾。</para>
    /// </summary>
    public string? GrpcUrl { get; init; }
    public string? Token { get; init; }
    public string? ConfigPath { get; init; }

    /// <summary>
    /// 数据根（2026-11-21）。默认 &lt;exe&gt;\TestStudio —— 埋在 bin 目录里，用户找不到。
    /// 指向 D:\TestStudioData 这类用户可见目录后，工作区与所有产物都在那下面。
    /// </summary>
    public string? DataRoot { get; init; }
    public string? Workspace { get; init; }
    public string? Model { get; init; }

    /// <summary>
    /// 当前产品 / 版本（2026-12-05）。没有 UI 的 CLI 不会自己 SetActiveProduct，
    /// 缺了它 PromptContextProvider 就把产品名拼成 Unknown、版本拼成 v1，
    /// 于是提示词里的项目根指向磁盘上不存在的 Workspaces\&lt;ws&gt;\Unknown\v1。
    /// 不传时按配置里当前工作区的 LastProductName / LastActiveVersion 自动选（桌面端开的那个）。
    /// </summary>
    public string? Product { get; init; }
    public string? Version { get; init; }
    public int InitTimeoutMinutes { get; init; } = 3;

    /// <summary>个人身份表 JSON（name/token/每日配额）。不配就走老的单共享 token 模式。</summary>
    public string? IdentityPath { get; init; }

    /// <summary>默认每人每天请求上限；0 不限。身份文件里的用户级值优先。</summary>
    public int QuotaRequests { get; init; }

    /// <summary>默认每人每天 token 上限；0 不限。身份文件里的用户级值优先。</summary>
    public long QuotaTokens { get; init; }

    /// <summary>告警规则 JSON（阈值/事件计数/会话数 + 可选 webhook）。不配就不评估。</summary>
    public string? AlertsPath { get; init; }

    /// <summary>会话实例上限（2026-11-22）：超了按 LRU 淘汰空闲实例。30 人级共用 64 够用。</summary>
    public int MaxSessions { get; init; } = 64;

    /// <summary>以 Windows 服务方式运行（无控制台，日志进文件）。由安装脚本写进 binPath。</summary>
    public bool RunAsService { get; init; }

    // ── --cli 批处理模式（2026-12-05）────────────────────────────────────
    // 给"外部程序驱动一次对话"用（DeskTodo 的 worker、CI 里的一次性任务）。
    // 与常驻宿主的区别只有最后一步：跑完一轮就退出，不起 HTTP。

    /// <summary>批处理：准备 → 跑一轮 → 退出。</summary>
    public bool Cli { get; init; }

    /// <summary>终端交互界面（2026-12-06）：准备 → REPL 循环，直到 /exit。</summary>
    public bool Tui { get; init; }

    /// <summary>
    /// TUI 队列模式（2026-12-11）：窗口空闲时自己去 DeskTodo 领任务，领到就当作
    /// "用户敲了一句话"注入执行 —— 动作全程在这个窗口里可见。
    /// <para>与 <c>--cli</c> 互斥（一个要窗口，一个无界面）；只在 <c>--tui</c> 下有效。</para>
    /// </summary>
    public bool Queue { get; init; }

    /// <summary>
    /// 企微智能机器人长连接模式（2026-12-10）：常驻、无界面，收到消息就交给 agent。
    /// <para>与 <c>--tui</c> / <c>--cli</c> 互斥（Parse 里拦）。配置读 <c>{DataRoot}/wecom.json</c>。</para>
    /// </summary>
    public bool WeCom { get; init; }

    /// <summary>提示词文件（UTF-8）。与 <see cref="Prompt"/> 二选一。</summary>
    public string? PromptFile { get; init; }

    /// <summary>提示词正文（命令行直接给，适合短句；长文本用 --prompt-file）。</summary>
    public string? Prompt { get; init; }

    /// <summary>
    /// TUI/交互模式下自动批准所有工具（2026-12-06）。
    ///
    /// <para><b>为什么需要它</b>：TUI 的对话输入与审批读的都是 <c>Console.ReadLine()</c>，
    /// 管道/CI 里两者抢同一个 stdin —— 审批读不到输入就被判超时拒绝，
    /// 表现为"所有需审批工具都被拒"。这个开关让自动化场景显式跳过审批。</para>
    ///
    /// <para>默认 <c>false</c>：人工交互时仍逐个确认（危险工具不该静默执行）。</para>
    /// </summary>
    public bool AutoApprove { get; init; }

    /// <summary>会话 key：同一 key 多轮共享历史；不给则按时间生成一次性 key。</summary>
    public string? SessionKey { get; init; }

    /// <summary>
    /// ★ 2026-12-10：启动时继续**最近一次**会话（对齐 Claude Code 的 <c>--continue</c>）。
    /// <para>与 <see cref="SessionKey"/> 互斥：显式给了 key 就用 key，否则看本开关。
    /// 默认（两者都不给）会自动继续最近会话，只有一个近期会话时直接进、多个才提示选择。</para>
    /// </summary>
    public bool Continue { get; init; }

    /// <summary>
    /// ★ 2026-12-10：**强制新会话**，跳过"自动继续最近会话"。
    /// <para>默认启动会继续最近会话；想从零开始（或脚本化）时用它。等价于进 TUI 后立刻 /new。</para>
    /// </summary>
    public bool NewSession { get; init; }

    /// <summary>批处理默认关 MCP（握手慢）；显式 --mcp 才开。</summary>
    public bool CliMcp { get; init; }

    /// <summary>关掉自动批准。默认**开**：批处理没有 UI 能点审批，
    /// 走审批工具会被 fail-closed 全拒，表现为"agent 只会说不会做"。</summary>
    public bool NoAutoApprove { get; init; }

    /// <summary>
    /// QA 周期无人值守（2026-12-08）：审批改成"只允许写 QaWorkspace"的白名单 broker。
    /// <para>与 <see cref="AutoApprove"/> 互斥语义上：开了它就不再全量放行 —— 全量放行
    /// 连 <c>git push --force</c> 都不问，而周期只需要写 md。</para>
    /// </summary>
    public bool QaUnattended { get; init; }

    /// <summary>这一轮的最长等待，默认 30 分钟。</summary>
    public int CliTimeoutMinutes { get; init; } = 30;

    /// <summary>输出单行 JSON（含 token 用量）而不是纯文本。</summary>
    public bool CliJson { get; init; }

    /// <summary>
    /// 允许用请求头 <c>X-Toolset</c> 临时缩减工具集（2026-11-22，**仅用于成本测量**）。
    /// 默认关闭：生产上没人能用它绕过工具白名单。
    /// </summary>
    public bool ToolsetProbe { get; init; }

    /// <summary>
    /// 把每轮实际发送的内容 dump 到 <c>&lt;数据根&gt;\logs\prompt-dump\</c>（2026-11-22，成本诊断）。
    /// 默认关闭：dump 里有工作区内容和用户问题，别在共享环境开着跑。
    /// </summary>
    public bool DumpPrompt { get; init; }

    /// <summary>
    /// 生成脱敏诊断包后退出（2026-11-29）。
    ///
    /// <para>值可以是 <c>""</c>（用默认路径 <c>&lt;数据根&gt;/diagnostics/</c>）或具体 zip 路径。
    /// 做成命令行而不是 Web 端点：诊断包是**离线**排障物，不需要为了取一个包把服务跑起来；
    /// 而且端点意味着"任何能访问 /v1 的人都能导出日志"，即使脱敏也不该给这个面。</para>
    /// </summary>
    public string? DiagnosticsPath { get; init; }

    public bool ShowHelp { get; init; }

    /// <summary>
    /// 参数错误清单（空 = 没问题）。非空时 <see cref="ShowHelp"/> 也为 true，
    /// 由 Program 打帮助并以**退出码 2** 结束——部署脚本能一眼看出"起不来是因为参数"。
    /// </summary>
    public IReadOnlyList<string> Errors { get; init; } = Array.Empty<string>();

    /// <summary>
    /// 数据根的绝对路径（与 <see cref="Core.Services.DataRoot.Resolve"/> 同口径）。
    ///
    /// <para>★★★ 2026-11-30：默认不再是 <c>&lt;exe&gt;\TestStudio</c>，而是
    /// <c>%USERPROFILE%\TestStudio</c>（便携模式 <c>portable.txt</c> 除外）。宿主必须和产品
    /// 用同一个真源，否则同一个用户在桌面端和 Web 端会看到两套配置、两份聊天历史。</para>
    /// </summary>
    public string ResolvedDataRoot => !string.IsNullOrWhiteSpace(DataRoot)
        ? Path.GetFullPath(DataRoot!)
        : Core.Services.DataRoot.Resolve();

    /// <summary>
    /// 解析命令行。**严格**：未知参数、缺取值、非法数字、多余的位置参数一律报错并打帮助。
    ///
    /// <para>★★★ 2026-11-29(P2-21)：旧实现是"不认识的忽略、数字解析失败走 default 分支"
    /// —— <c>--quota-requests abc</c> 会被静默当成 0（不限），<c>--tokn xxx</c> 拼错则
    /// 退回"仅本机、无令牌"。这类拼写错误在部署脚本里**看起来一切正常**，实际把安全闸门
    /// 或配额限制关掉了。现在错一个字符就拒绝启动并说明是哪个参数。</para>
    /// </summary>
    public static HostOptions Parse(string[] args)
    {
        var options = new HostOptions();
        var errors = new List<string>();

        // 取下一个参数值；缺失或下一项又是 --xxx 都算错（值本身允许以 "-" 开头的情况没有）
        string? TakeValue(string key, ref int index)
        {
            if (index + 1 >= args.Length || args[index + 1].StartsWith("--", StringComparison.Ordinal))
            {
                errors.Add($"{key} 缺少取值");
                return null;
            }

            index++;
            return args[index];
        }

        for (var i = 0; i < args.Length; i++)
        {
            var key = args[i];

            switch (key)
            {
                case "-h":
                case "--help":
                    options = options with { ShowHelp = true };
                    break;
                case "--service":
                    options = options with { RunAsService = true };
                    break;
                case "--cli":
                    options = options with { Cli = true };
                    break;
                case "--tui":
                    options = options with { Tui = true };
                    break;
                case "--queue":
                    options = options with { Queue = true };
                    break;
                case "--wecom":
                    options = options with { WeCom = true };
                    break;
                case "--mcp":
                    options = options with { CliMcp = true };
                    break;
                case "--no-auto-approve":
                    options = options with { NoAutoApprove = true };
                    break;
                case "--auto-approve":
                    options = options with { AutoApprove = true };
                    break;
                case "--qa-unattended":
                    options = options with { QaUnattended = true };
                    break;
                case "--json":
                    options = options with { CliJson = true };
                    break;
                case "--prompt-file":
                    options = options with { PromptFile = TakeValue(key, ref i) };
                    break;
                case "--prompt":
                    options = options with { Prompt = TakeValue(key, ref i) };
                    break;
                case "--session-key":
                    options = options with { SessionKey = TakeValue(key, ref i) };
                    break;
                case "--continue" or "-c":
                    options = options with { Continue = true };
                    break;
                case "--new" or "-n":
                    options = options with { NewSession = true };
                    break;
                case "--cli-timeout":
                {
                    var value = TakeValue(key, ref i);
                    if (value is null) break;
                    if (!int.TryParse(value, out var minutes) || minutes < 1)
                        errors.Add($"{key} 需要正整数（分钟），收到 [{value}]");
                    else
                        options = options with { CliTimeoutMinutes = Math.Clamp(minutes, 1, 480) };
                    break;
                }
                case "--toolset-probe":
                    options = options with { ToolsetProbe = true };
                    break;
                case "--dump-prompt":
                    options = options with { DumpPrompt = true };
                    break;
                case "--diagnostics":
                {
                    // 值可选：紧跟下一项且不是 --xxx 才当成路径
                    var value = i + 1 < args.Length && !args[i + 1].StartsWith("--", StringComparison.Ordinal)
                        ? args[++i]
                        : "";
                    options = options with { DiagnosticsPath = value };
                    break;
                }
                case "--urls":
                    options = options with { Urls = TakeValue(key, ref i) ?? options.Urls };
                    break;
                case "--grpc-url":
                    options = options with { GrpcUrl = TakeValue(key, ref i) };
                    break;
                case "--token":
                    options = options with { Token = TakeValue(key, ref i) };
                    break;
                case "--config":
                    options = options with { ConfigPath = TakeValue(key, ref i) };
                    break;
                case "--data-root":
                    options = options with { DataRoot = TakeValue(key, ref i) };
                    break;
                case "--identity":
                    options = options with { IdentityPath = TakeValue(key, ref i) };
                    break;
                case "--alerts":
                    options = options with { AlertsPath = TakeValue(key, ref i) };
                    break;
                case "--workspace":
                    options = options with { Workspace = TakeValue(key, ref i) };
                    break;
                case "--product":
                    options = options with { Product = TakeValue(key, ref i) };
                    break;
                case "--version":
                    options = options with { Version = TakeValue(key, ref i) };
                    break;
                case "--model":
                    options = options with { Model = TakeValue(key, ref i) };
                    break;
                case "--quota-requests":
                {
                    var value = TakeValue(key, ref i);
                    if (value is null) break;
                    if (!int.TryParse(value, out var quotaRequests) || quotaRequests < 0)
                        errors.Add($"{key} 需要非负整数，收到 [{value}]");
                    else
                        options = options with { QuotaRequests = quotaRequests };
                    break;
                }
                case "--quota-tokens":
                {
                    var value = TakeValue(key, ref i);
                    if (value is null) break;
                    if (!long.TryParse(value, out var quotaTokens) || quotaTokens < 0)
                        errors.Add($"{key} 需要非负整数，收到 [{value}]");
                    else
                        options = options with { QuotaTokens = quotaTokens };
                    break;
                }
                case "--init-timeout":
                {
                    var value = TakeValue(key, ref i);
                    if (value is null) break;
                    if (!int.TryParse(value, out var minutes))
                        errors.Add($"{key} 需要整数（分钟），收到 [{value}]");
                    else
                        options = options with { InitTimeoutMinutes = Math.Clamp(minutes, 1, 60) };
                    break;
                }
                case "--max-sessions":
                {
                    var value = TakeValue(key, ref i);
                    if (value is null) break;
                    if (!int.TryParse(value, out var maxSessions))
                        errors.Add($"{key} 需要整数，收到 [{value}]");
                    else
                        options = options with { MaxSessions = Math.Clamp(maxSessions, 1, 512) };
                    break;
                }
                default:
                    errors.Add(key.StartsWith("-", StringComparison.Ordinal)
                        ? $"未知参数 {key}"
                        : $"多余的位置参数 [{key}]（值必须紧跟参数名，不能单独出现）");
                    break;
            }
        }

        // 对外监听必须配 token 或个人身份表：两者都没有的 0.0.0.0 等于把本机工具全暴露。
        // ★ 2026-11-29(P0)：回环判定改用严格解析（LoopbackUrls）——旧的字串 Contains
        //   会被 "0.0.0.0;127.0.0.1" 混合监听、localhost.evil.com 骗过而跳过强制鉴权。
        if (!Core.Helpers.LoopbackUrls.AreAllLoopback(options.Urls)
            && string.IsNullOrWhiteSpace(options.Token) && string.IsNullOrWhiteSpace(options.IdentityPath))
        {
            errors.Add("监听非本机地址时必须给 --token 或 --identity <个人身份表>（否则同网段任何人都能驱动 Agent 与工具）");
        }

        // --cli 的互斥与必填：缺提示词等于空跑一轮，宁可直接报错
        if (options.Cli)
        {
            if (string.IsNullOrWhiteSpace(options.Prompt) && string.IsNullOrWhiteSpace(options.PromptFile))
                errors.Add("--cli 需要 --prompt 或 --prompt-file");
            if (options.RunAsService)
                errors.Add("--cli 与 --service 不能同时用（一个是跑一轮就退，一个是常驻）");
        }

        // --queue：只在 TUI 下有界面可看，配 --cli 等于让它无界面跑（那不如用 --cli）
        if (options.Queue && !options.Tui)
            errors.Add("--queue 只能配 --tui 用（它靠窗口渲染动作；无人值守请直接用 --cli）");

        // --wecom：三个模式都要独占 —— 同一个进程不能既等键盘又等企微消息，
        // 而且 --cli 是一次性批处理，收到 IM 消息也没有合理的"什么时候退出"。
        if (options.WeCom)
        {
            if (options.Cli) errors.Add("--wecom 与 --cli 不能同时用（一个常驻、一个跑一轮就退）");
            if (options.Tui) errors.Add("--wecom 与 --tui 不能同时用（两个都在抢输入/输出）");
            if (options.RunAsService) errors.Add("--wecom 与 --service 不能同时用（先用前台跑通，再考虑服务化）");
        }

        if (errors.Count == 0) return options;

        foreach (var error in errors) Console.WriteLine("✘ " + error);
        Console.WriteLine("（参数写错不会「尽量猜」：请按下面的说明修正后重启）");

        return options with { ShowHelp = true, Errors = errors };
    }

    public static void PrintHelp()
    {
        Console.WriteLine("""
            用法: TestStudio.AgentHost.exe [选项]

              --urls <url>        监听地址，默认 http://127.0.0.1:5280
              --token <token>     访问令牌（Authorization: Bearer / X-Api-Key）
              --config <path>     用产品的 config.json 播种宿主配置（只补缺，不覆盖）
              --data-root <dir>   数据根（工作区/配置/日志/产物）；默认 %USERPROFILE%\TestStudio，
                                  exe 旁放 portable.txt 则改跟随程序目录（2026-11-30 起不再默认 <exe>\TestStudio）
              --identity <path>   个人身份表 JSON（name/token/每日配额）；配了就不再注入共享令牌
              --quota-requests <n> 默认每人每天请求上限，0 不限；身份文件里的用户级值优先
              --quota-tokens <n>  默认每人每天 token 上限，0 不限
              --alerts <path>    告警规则 JSON（配额阈值/事件计数/会话数，可选 webhook）
              --workspace <name>  指定工作区（技能/提示词/用例都从这里读）
              --product <name>    指定当前产品（不传则取配置里当前工作区的 LastProductName）
              --version <number>  指定当前版本（不传则取产品的 LastActiveVersion）
              --model <name>      指定对话模型（配置里的键名，如 deepSeek-V4）
              --init-timeout <分> 初始化超时，默认 3 分钟，超时后先起服务、聊天返回 503
              --max-sessions <n>  会话实例上限，默认 64；超出按 LRU 淘汰空闲实例（执行中的不动）
              --service           以 Windows 服务方式运行（无控制台，日志写 TestStudio\logs）

            批处理（--cli，跑一轮就退出；给外部程序驱动用）：
              --cli               启用批处理模式
              --prompt <文本>      提示词正文；或用 --prompt-file <路径> 读 UTF-8 文件
              --session-key <key> 会话 key（同 key 多轮共享历史）；默认按时间生成一次性 key
              --json              输出单行 JSON（含 token 用量）而不是纯文本
              --mcp               批处理里也加载 MCP（默认关：握手慢）
              --auto-approve      自动批准所有工具（TUI 在管道/CI 里必须加，
                                  否则审批读不到 stdin 会被判拒绝）
              --no-auto-approve   关掉自动批准（默认开：批处理没有 UI 可点审批）
              --cli-timeout <分>   单轮最长等待，默认 30
              --toolset-probe     允许 X-Toolset 头临时缩减工具集（仅成本测量用，默认关）
              --dump-prompt       把每轮实际发送的内容 dump 到 <数据根>\logs\prompt-dump\（成本诊断）
              --diagnostics [zip] 生成脱敏诊断包后退出（默认写到 <数据根>\diagnostics\）；
                                  只含日志尾部/环境/配置摘要（凭据已打码），不含数据库与对话正文
              -h, --help          显示本帮助

            常驻部署：
              用同目录的 install-host.ps1 注册服务（管理员权限运行），它会写好恢复策略与防火墙；
              手工注册、查看日志、卸载的步骤见 README.md。

            MCP 安装（子命令，对齐 `claude mcp add`）：
              TestStudio.AgentHost.exe mcp add <name> -- <command> [args...]
              TestStudio.AgentHost.exe mcp add <name> --transport sse --url <url>
              TestStudio.AgentHost.exe mcp list|get|remove <name>
              （--scope user|project，默认 user = <数据根>\skills，跨工作区生效；
                产品 exe 同样支持 TestStudio.exe mcp add ...）

            QA 周期无人值守（只允许写 QaWorkspace，其余一律拒绝）：
              TestStudio.AgentHost.exe --cli --qa-unattended --prompt "..." --session-key qa-CYCLE-001

            权限分类器误判率评测（不改配置，只测量）：
              TestStudio.AgentHost.exe permission-eval [--data-root <dir>]
              （用产品自己的模型跑"请求 vs 动作"样本集；退出码 0=达门槛，1=未达门槛）

            示例:
              TestStudio.AgentHost.exe --urls http://127.0.0.1:5280 --model deepSeek-V4
              TestStudio.AgentHost.exe --diagnostics D:\diag.zip   （离线取诊断包，无需起服务）
              TestStudio.AgentHost.exe mcp add pixelwise -- npx -y pixelwise mcp
            """);
    }
}
