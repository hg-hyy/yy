namespace Core.Enums;

public enum BridgeCommandType
{
    None,
    Pause,
    Resume,
    ForcePass,
    SkipStep,
    RedirectStep,
    ModifyPlan,
    AbortCase,    // 中止当前用例
    AbortAll,     // 新增：中止所有后续任务
    InjectContext,
}


public enum MessageBoxType
{
    Info,
    Success,
    Warning,
    Error
}


public enum LogPanelMode
{
    Full,           // 1. 占满底部
    MiddleOnly,     // 2. 只占中间（左边树，右边聊天）
    LeftAndMiddle,  // 3. 占满左边（右边聊天）
    RightAndMiddle  // 4. 占满右边（左边树）
}

public enum ScheduledTaskStatus { Waiting, Running, Completed, Failed, Cancelled }


public enum MenuTestStatus
{
    Pending, // 未开始
    Running, // 运行中
    Passed, // 通过
    Failed, // 失败
    Skipped // 已跳过（无路径/被过滤）
}

public enum MenuGroupStatus
{
    Pending,
    Running,
    Passed,
    Failed
}

public enum PerfProgressStage
{
    Started, // 开始测试该菜单
    Completed // 完成（含失败）
}



public enum PackageSourceType { RemoteSftp, LocalFolder }
public enum DeployMode { AutoExecute, UploadOnly, ExecuteOnly }
public enum UpdateMode { ALL, SCWG, WLW }

public enum ThreatSeverity
{
    Info,
    Low,
    Medium,
    High,
    Critical
}

public enum ThreatType
{
    Virus,
    Trojan,
    Worm,
    Ransomware,
    Adware,
    Rootkit,
    Backdoor,
    Suspicious,
    Malware,
    PUP // Potentially Unwanted Program
}


public enum BugTrackerType
{
    None,
    Jira,
    GitLab,
    GitHub,
    AzureDevOps,
    Redmine,
    Custom
}

public enum NodeType
{
    Trigger, Start, End,
    HttpRequest, Login,
    BrowserOpen, Navigate, FindElement, Click, Input, Form,
    Select, UploadFile, WaitElement, Scroll, GetText, GetAttribute,
    Screenshot, CloseBrowser,
    SetVariable, Extractor, Database, JsonProcess,
    Condition, Switch, Loop, Parallel, ParallelJoin,
    Assertion, Delay, Log, Script, AiStep, SubFlow,
    Mqtt, WebSocket,
    FileData, Process, TcpUdp, Kafka,
    /// <summary>通用工业协议节点：协议、操作与参数都由 ProtocolKit 的描述子给出（Modbus TCP、西门子 S7…）。</summary>
    Protocol
}

public enum NodeStatus { Idle, Running, Success, Failed, Skipped, Waiting }
public enum ConnectorType { Output, TrueOutput, FalseOutput, ParallelOutput }
public enum TestFlowGraph { Generate, Import }
public enum TestFlowStatus { Passed, Failed, NotRun, Running }

public enum EngineStatus { Idle, Running, Paused }

public enum McpServerStatus { Stopped, Starting, Running, Error }

// ai类型
public enum AiTaskType
{
    General = 0,
    OCR = 1,
    Chat = 2,
    Test = 3,
    Generate = 4,

    /// <summary>
    /// 旁路轻量判定（2026-11-29）：权限分类器 Stage 1、意图/是否拦截这类"只要一个 bool"
    /// 的调用走这里。配一个小而快的模型，比拿主对话模型判 yes/no 便宜一个数量级。
    /// 没配时按 <see cref="AiModelResolver"/> 逐级回退到主对话模型，行为与旧版一致。
    /// </summary>
    Fast = 5,

    /// <summary>
    /// 需要一点推理的旁路判定（2026-11-29）：权限分类器 Stage 2 复核走这里。
    /// 与 <see cref="Fast"/> 分开的原因：Stage 1 只要"像不像危险"，Stage 2 要
    /// "表面危险但可逆的能不能放行"——后者用思考模型能把误报压下来，
    /// 而用 Stage 1 那个小模型复核等于自己复查自己（永远是同一个答案，白花一次调用）。
    /// </summary>
    Thinking = 6
}

/// <summary>
/// ★ 2026-10-23：对话面板工作模式。测试模式（默认）= 测试 SOP 提示词 + 测试工具集；
/// 自控模式 = 自动化控制 SOP 提示词 + 只放行电气 skill 与 run_shell 类工具；
/// ★ 2026-11-01：新增聊天模式 = 通用对话 SOP + 基础工具（不含测试/自控专用工具）。
/// 切换时重建 Agent 并重置会话——提示词/工具 schema/技能清单三者都按模式收窄，
/// 既避免跨模式上下文污染，又压减每轮请求的固定 token 开销。
/// </summary>
public enum ChatMode
{
    /// <summary>测试模式（测试 SOP + 测试工具白名单）</summary>
    Test = 0,
    /// <summary>自控模式（自动化控制 SOP + 电气 skill + run_shell）</summary>
    Control = 1,
    /// <summary>聊天模式（通用对话 SOP + 基础文件/浏览器/本地执行工具）</summary>
    Chat = 2
}
