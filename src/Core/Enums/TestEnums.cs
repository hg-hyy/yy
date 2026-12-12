using System.ComponentModel;

namespace Core.Enums;

#region api

/// <summary>
/// 接口测试的请求类型。前三个是各自写死的实现；<see cref="ProtocolKit"/> 是**一类**而非一个协议：
/// 具体走哪个协议由 ApiRequestModel.ProtocolKey 在 ProtocolKit 注册表里查，
/// 所以以后加 Modbus/S7/OPC UA 之外的协议不必再动这个枚举。
/// </summary>
public enum ApiProtocol { HTTP, WebSocket, MQTT, ProtocolKit }

public enum ConnectionState { Disconnected, Connecting, Connected }

public enum AuthType { None, Basic, BearerToken }

public enum MessageType
{
    Text,
    Json,
    Binary,
    System
}

public enum MessageDirection { Inbound, Outbound, System }

public enum MqttQoS { AtMostOnce = 0, AtLeastOnce = 1, ExactlyOnce = 2 }
public enum ApiTestStatus { Idle, Running, Success, Failed }

public enum ApiStatus
{
    Develop,   // 运行中
    Release,     // 通过
}

#endregion

// 统一来源
public enum DocOrigin { Generate, Import, Zentao, Manual }

public enum GenerationMode
{
    [Description("测试方案")]
    TestPlan,

    [Description("测试思维导图")]
    TestMindmap,

    [Description("测试用例")]
    TestCase,

    [Description("测试报告")]
    TestReport,

    [Description("接口测试")]
    TestApi,

    [Description("冒烟测试")]
    TestSmock,

    [Description("业务场景")]
    TestScenario,

    [Description("测试流")]
    TestFlow,

    [Description("自动化脚本")]
    TestScript
}

// 统一测试类型
public enum TestType { Functional, Performance, Stability, Safety, Scenario, UI, Smoke, API }

// 统一文档状态
public enum DocStatus { Draft, Review, Approved, Active, Completed, Archived }

public enum StepStatus
{
    Pending,    // 等待执行
    Running,    // 执行中
    Passed,     // 成功（codegen 或 AI）
    Failed,     // 失败
    Skipped,    // 人工跳过
    Repaired,   // AI 自愈成功（新增）
    Blocked     // AI 也无法修复，需人工介入（新增）
}


public enum BugSeverity
{
    Low = 0,
    Medium = 1,
    High = 2,
    Critical = 3,
    Blocker = 4
}

public enum BugStatus
{
    Active,
    Resolved,
    Closed,
}
public enum BugType
{
    Codeerror,
    Config,
    Install,
    Security,
    Performance,
    Standard,
    Automation,
    Designdefect,
    Others
}

public enum BugPriority { Info, Low, Medium, High, Critical }
public enum BugSyncStatus { Pending, Synced, Failed }

public enum ScriptLanguage
{
    Python,
    JavaScript
}


public enum TestCasePriority
{
    Low = 1,
    Medium = 2,
    High = 3,
    Critical = 4
}

public enum TestCaseStatus
{
    Passed,     // 通过
    Failed,     // 失败
    NotRun,     // 未运行
    Running,    // 运行中
    Skipped     // 含被跳过步骤（既不算通过也不算失败，需人工复核）
}
public enum TestStepStatus
{
    Running,   // 运行中
    Finish,     // 通过
    Blocked,    // 阻塞
    NotRun,    // 未运行
    Skipped,   // 被跳过（人工/状态机/幂等预检）——★ 独立状态，不能记成通过（假绿）
}

/// <summary>
/// 步骤失败原因的结构化分类（报告可按此聚合；不再只能靠自由文本）。
/// </summary>
public enum TestFailureCode
{
    None = 0,
    AssertionFailed,     // 断言不成立
    ElementNotFound,     // 元素定位不到
    NavigationFailed,    // 导航/跳转失败
    Timeout,             // 超时
    ToolError,           // 工具执行异常
    ManualSkipped,       // 人工跳过
    CircuitBroken,       // 熔断（人工介入达上限）
    EnvironmentError,    // 环境问题（浏览器/登录/工作空间等）
    MissingExpectation   // ★ 断言步骤没有预期内容（用例缺陷，不是产品问题）
}

public enum StepExecutionMode
{
    Auto,
    CodegenOnly,
    AiOnly,
}

public enum StepSource
{
    Unknown,
    Codegen,
    AiGenerate,
    Manual
}

public enum FolderCategory
{
    PRDocuments = 1,           // 需求文档
    DSDocuments = 2,           // 设计文档
    TestPlans = 3,             // 测试方案
    TestCases = 4,             // 测试用例
    RunnedTestCases = 5,       // 执行历史
    Bugs = 6,                  // bug
    TestReports = 7,           // 测试报告
    Api = 8,                   // API - 根目录
    Http = 9,                  // API - Http
    Mqtt = 10,                 // API - Mqtt
    Websocket = 11,            // API - Websocket
    Scenarios = 12,            // 业务场景
    Templates = 13,            // 全局模板根
    PromptTemplates = 14,      // 提示词模板
    TestPlanTemplates = 15,    // 测试方案模板
    TestCaseTemplates = 16,    // 测试用例模板
    TestReportTemplates = 17,  // 测试报告模板
    WordTemplates = 18,        // Word 模板
    FlowGraph = 19,            //流程
    Screenshots = 20,          //截图
    Logs = 21,                 //日志
    TestScripts = 22,          //自动化脚本
    SkillTemplates = 23,       //技能
    Temp = 24,                  //临时文件
    MindMaps = 25,                  //思维导图
    ElectricalDesign = 26,          //电气设计
    AgentTemplates = 27,            //子 Agent 定义（overlay 根，压住发行库 DefaultAgents）
    Tasks = 28,                     //执行任务（任务账只读列示；落盘在数据根 logs/tasks，不在版本目录下）

    /// <summary>
    /// QA 周期工作区（2026-12-08，ICM 落地）：承载"过程与门禁"——
    /// <c>cycles/&lt;id&gt;/01..07/check.md</c>、<c>_shared/</c>、<c>_templates/</c>、<c>_tools/</c>、<c>_meta/</c>。
    ///
    /// <para><b>为什么产物不也放这里</b>：需求/方案/用例/报告的本体仍在
    /// <see cref="PRDocuments"/> / <see cref="TestPlans"/> / <see cref="TestCases"/> / <see cref="TestReports"/>，
    /// 这里只放"本轮纳入范围 + 检查结论 + 链接"。否则会出现两套产物（一个事实两个家），
    /// 用户改了一份另一份不动。</para>
    /// </summary>
    QaWorkspace = 29
}
