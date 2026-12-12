using Newtonsoft.Json;
using Core.Enums;
using System.Collections.ObjectModel;

namespace Core.Models;

public class PromptRule
{
    public List<string> Keywords { get; set; } = new();
    public string TemplateKey { get; set; }
}

public class PromptModel
{
    public List<string> TopMenus { get; set; } = new();
    public List<string> SubMenus { get; set; } = new();
    public List<PromptRule> Rules { get; set; } = new();
    public Dictionary<string, string> Templates { get; set; } = new();

    // 辅助方法:安全获取模板
    public string GetTemplate(string key) => Templates.GetValueOrDefault(key, "未找到模板: " + key);
}

public class ActivityModel
{
    public string User { get; set; }
    public string Action { get; set; } // "执行了"
    public string Target { get; set; } // "登录测试"
    public string Status { get; set; } // "Success"

    public string WorkspaceName { get; set; }
    public string ProductName { get; set; } // 产品名称
    public string Version { get; set; } // 产品版本
    public DateTime Timestamp { get; set; }

    [JsonIgnore]
    public string DisplayMessage => $"{Timestamp:yyyy-MM-dd HH:mm:ss} {User} {Action} {Target}";

    /// <summary>活动所属作用域,用于全局活动流中区分工作空间 / 产品 / 版本.</summary>
    [JsonIgnore]
    public string ScopeText
    {
        get
        {
            var parts = new List<string>();
            if (!string.IsNullOrWhiteSpace(WorkspaceName)) parts.Add(WorkspaceName);
            if (!string.IsNullOrWhiteSpace(ProductName)) parts.Add(ProductName);
            if (!string.IsNullOrWhiteSpace(Version)) parts.Add(Version);
            return string.Join(" · ", parts);
        }
    }

    [JsonIgnore]
    public string StatusColor => Status switch
    {
        "Success" => "#6EE7B7", // 绿色
        "Error" => "#F87171",   // 红色
        "Warning" => "#FBBF24", // 橙色
        _ => "#60A5FA"          // 蓝色 (Info)
    };
}

public class TreeModel : BindableBase
{
    /// <summary>
    /// 按"工作空间|产品|版本"记住每个上下文里展开的文件夹节点.
    /// 存每个上下文自己的一份,切换版本后再切回来不会丢;空集合也是有效状态(全部折叠).
    /// </summary>
    public Dictionary<string, HashSet<string>> ExpandedFolderStates { get; set; }
        = new(StringComparer.OrdinalIgnoreCase);
}

public class ToolModel : BindableBase
{
    public List<string> LastEnabledTools { get; set; } = new List<string>();
    public bool IsSkillsEnabled { get; set; }
    public bool IsMcpEnabled { get; set; }

    /// <summary>
    /// ★ 2026-10-19:审批模式持久化.ChatPanel 是 RegisterForNavigation 瞬态视图——
    /// 切走再切回会重建 ChatPanelViewModel,内存里的选择会静默回退成"默认审批",
    /// 用户视角就是"切了绕过审批无效,还是弹窗".存进配置后跨重建/重启都保持.
    /// </summary>
    public ToolApprovalMode ApprovalMode { get; set; } = ToolApprovalMode.Default;

    /// <summary>
    /// ★ 2026-11-01:A2A(Agent2Agent)工具开关.与 IsMcpEnabled 同层级持久化——
    /// ChatPanel 是瞬态视图,存内存会随重建静默回退.
    /// </summary>
    public bool IsA2AEnabled { get; set; }

    /// <summary>
    /// ★ 2026-11-04 多 Agent 协同:委派开关(与 IsA2AEnabled 同层级持久化,理由一样——
    /// ChatPanel 瞬态重建不能把选择丢了).开着且发行库/overlay 里有定义时,
    /// 主 Agent 才会挂上 ListSubAgents / RunSubAgent 两个工具.
    /// </summary>
    public bool IsSubAgentEnabled { get; set; } = true;

    /// <summary>
    /// ★ 2026-11-04:被用户取消勾选的子 Agent key(默认为空 = 全部可派).
    /// 与 <see cref="IsSubAgentEnabled"/> 分层:那个是委派能力的总闸,这个是"哪几个 Agent 不许派"——
    /// 装了自己的 Agent 但不想让主 Agent 用它们时,不用去删定义文件.
    /// </summary>
    public List<string> SubAgentsDisabled { get; set; } = new List<string>();

    /// <summary>
    /// ★★★ 2026-11-15 P2(授权模型):**工具级全局否决名单**,主 Agent 与所有子 Agent
    /// 一律拿不到(默认空).P2 把 UI 勾选从"全产品授权真源"降为"父 Agent 可见范围"后,
    /// 用户仍需要一个"这个工具谁都不许用"的硬闸门 —— 否则取消勾选只影响主 Agent,
    /// 子 Agent 会按定义把它拿回来.判据是 fail-closed:名单里的名字在构造,装配,
    /// 子 Agent 实例三处各拦一次.
    /// </summary>
    public List<string> DisabledTools { get; set; } = new List<string>();

    /// <summary>
    /// ★★★ 2026-11-15 P2:兼容开关(默认 <c>false</c> = 新语义).
    /// 置 <c>true</c> 时回到 v1 旧语义"子 Agent 能力 ⊆ 父 UI 白名单".
    /// <para>留它的原因:授权语义是安全边界,必须给用户一条不改配置文件就能回退的路;
    /// 老用户若依赖"取消勾选 = 全产品禁用",打开这一项即恢复原行为.</para>
    /// </summary>
    public bool SubAgentStrictWhitelist { get; set; }

    /// <summary>
    /// ★ 2026-10-23:对话工作模式持久化(同 ApprovalMode 理由:瞬态视图重建不回退).
    /// Test = 测试 SOP + 测试工具集;Control = 自控 SOP + 电气 skill + run_shell;
    /// Chat = 通用对话 SOP + 基础工具.
    /// </summary>
    public ChatMode ChatMode { get; set; } = ChatMode.Chat;

    /// <summary>
    /// ★ 2026-11-14:默认工作模式从"测试"改为"聊天"的一次性迁移标记.
    /// 老配置里 ChatMode 存的是 Test(那是旧默认值写的,不是用户选的),启动时要纠正一次;
    /// 纠正后置 true,此后用户手动切到测试模式不再被覆盖.
    /// </summary>
    public bool ChatModeDefaultedToChat { get; set; }

    /// <summary>
    /// ★ 2026-11-01:按工作模式分别保存工具勾选(key = ChatMode 名).
    /// 切模式时各自加载自己的清单,互不覆盖——旧实现只有一份全局清单,
    /// 切到自控模式时还会在 RebuildAgent 里被硬编码名单顶掉,界面与实际不符.
    /// </summary>
    public Dictionary<string, List<string>> EnabledToolsByMode { get; set; }
        = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// ★ 2026-11-15:每个模式"已应用过的默认工具集版本".
    /// <para>问题:<see cref="EnabledToolsByMode"/> 一旦保存过,<c>DefaultTools(mode)</c> 后来
    /// 新增的工具(生成链 <c>GenerateTestCases</c> 等)永远进不了勾选 —— 用户切到测试模式
    /// 却拿不到生成工具.但不能每次都无脑补默认集,否则用户主动取消的勾选会被偷偷恢复.</para>
    /// <para>解法:默认集版本升一次就补一次(老配置没有该键 = 版本 0),补完记录版本号;
    /// 之后完全尊重用户勾选.<c>ChatModeCatalog.DefaultToolsVersion</c> 加工具时必须 +1.</para>
    /// </summary>
    public Dictionary<string, int> ModeDefaultToolVersions { get; set; }
        = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// ★★★ 2026-11-17:每个模式"上次补默认集时,默认集长什么样"的指纹
    /// (<c>ChatModeCatalog.DefaultToolsSignature</c>).
    /// <para>为什么还要指纹:<see cref="ModeDefaultToolVersions"/> 依赖"加工具时记得 +1",
    /// 实测漏过一次 —— 结果测试模式永远没有 <c>GenerateTestPlan</c>,模型只能说"没有这个功能".
    /// 指纹让默认集内容变化**自己触发**一次补齐,不再靠人记.</para>
    /// </summary>
    public Dictionary<string, string> ModeDefaultToolSignatures { get; set; }
        = new(StringComparer.OrdinalIgnoreCase);
}


public class ConfigModel : BindableBase
{
    public int NextStoryId { get; set; } = 1; // 记录下一个可用的 ID

    // ── 聊天面板 Markdown 字号(2026-11-29):唯一入口＝直接改 Config.json ──
    /// <summary>
    /// Markdown 字号缩放系数。1.0=设计基准(标题 17/15/14/13、正文约 13.5、引用 12、
    /// 折叠预览 13)，全部元素按「设计字号 × 本系数」重算。不同的字号通过本系数统一调整。
    /// 存 Config.json(键名 chatFontSizeScale),重启程序生效;范围 0.5~2.0(超出按边界夹取)。
    /// 工具栏不提供调节按钮——改配置后重启是唯一入口。
    /// </summary>
    public double ChatFontSizeScale { get; set; } = 1.0;

    // ── 上下文容量（2026-12-08）─────────────────────────────────────────
    /// <summary>
    /// UI 显示的上下文容量（token），也是用量面板的**分母**。默认 960k（截图那档"超长"）。
    ///
    /// <para><b>它只是"展示口径"，不是模型的真实窗口</b>：模型能装多少由
    /// <see cref="AiModel.ContextWindowTokens"/> / <see cref="AiModelLimits.DefaultContextWindowTokens"/>
    /// 决定，输出预算联动也走那边。这个字段解决的是"面板上 377K/960K 那个分母从哪来、能不能调"，
    /// 以及"能不能给不同机器一个统一的观察口径"。调它**不会**改变实际发给模型的请求。</para>
    ///
    /// <para>范围 32k~2m，超界由写入端夹取。存 Config.json，宿主全局、所有会话共享。</para>
    /// </summary>
    public int ContextCapacityTokens { get; set; } = 960_000;

    // ── 隐私脱敏(2026-11-05):外发请求前替换手机号/身份证/邮箱/银行卡 ──
    /// <summary>
    /// 是否在请求发出前脱敏.默认开:测试人员经常把真实手机号,身份证粘进对话复现缺陷,
    /// 这些内容不该原样上传到云端模型.只脱高置信度格式,不脱人名(会破坏语义).
    /// </summary>
    public bool PiiRedactionEnabled { get; set; } = true;

    // ── 字节级请求快照（2026-12-09，P0 calltrace）────────────────────────
    /// <summary>
    /// 是否在每次模型请求发出前，把 messages + tools + instructions 序列化成
    /// **内容寻址快照**落盘（<c>logs/sessions/calltrace/&lt;sid&gt;/</c>）。
    ///
    /// <para><b>默认开</b>：现有 <c>&lt;sid&gt;.messages.jsonl</c> 本来就存消息正文，
    /// 快照多出来的只有 instructions 与工具 schema；而不开就等于「模型到底看到了什么」
    /// 永远只能靠 16 位指纹猜。</para>
    ///
    /// <para><b>代价</b>：单会话上限 64MB（超限淘汰最旧）、单条上限 8MB（超限只记 hash 不落正文）。
    /// 关掉它不影响请求本身，只是没有可复原的证据。</para>
    /// </summary>
    public bool CallTraceEnabled { get; set; } = true;

    // ── 两阶段权限分类器(2026-11-29,借鉴 qwen-code Auto Mode)────────────
    /// <summary>
    /// 分类器**作用范围**（2026-12-08，默认 <see cref="PermissionClassifierScope.Off"/>）。
    ///
    /// <para>推荐 <see cref="PermissionClassifierScope.HighRisk"/>：只对写盘/执行/外发/不可逆启用。
    /// 判 <c>Allow</c> 的效果是跳过人工审批，全量打开时一次误判＝写盘被静默放行；
    /// 只在高危动作上开，最坏代价只是多弹一次窗。</para>
    /// </summary>
    public PermissionClassifierScope PermissionClassifierScope { get; set; } = PermissionClassifierScope.Off;

    /// <summary>
    /// 旧开关（兼容 2026-11-29 起的 config.json）：true 等价于
    /// <see cref="PermissionClassifierScope.All"/>，false 等价于 Off。
    ///
    /// <para>★ 两者同时存在时 <see cref="PermissionClassifierScope"/> 优先
    /// （见 <see cref="EffectivePermissionClassifierScope"/>）：新配置写 Scope，
    /// 老配置只有这个布尔，不能被当成"没配置"。</para>
    /// </summary>
    public bool PermissionClassifierEnabled { get; set; } = false;

    /// <summary>
    /// 实际生效的范围：Scope 显式设过就以它为准；否则按旧布尔回退（true→All / false→Off）。
    /// <para>不参与序列化：它是由上面两个字段算出来的结论，写进 config.json 只会制造第二个真源。</para>
    /// </summary>
    [Newtonsoft.Json.JsonIgnore]
    public PermissionClassifierScope EffectivePermissionClassifierScope
        => PermissionClassifierScope != PermissionClassifierScope.Off
            ? PermissionClassifierScope
            : PermissionClassifierEnabled ? PermissionClassifierScope.All : PermissionClassifierScope.Off;

    /// <summary>
    /// 生成工作流是否落 checkpoint（<b>默认开</b>，2026-11-29）。
    ///
    /// <para>开的收益：生成是分钟级长任务，还可能挂在人工审批上——进程被杀/重启后能用
    /// <c>ResumeAsync</c> 接着跑，而不是整轮白做。开的成本：每步一个小 JSON 文件
    /// （落在 <c>&lt;数据根&gt;/workflow-checkpoints</c>）。</para>
    ///
    /// <para>关掉＝回到"进程挂了就白跑"的旧行为。真实需要在磁盘极紧张的环境里才关。</para>
    /// </summary>
    public bool WorkflowCheckpointEnabled { get; set; } = true;

    // ── RAG(2026-11-04):embedding 独立配置 ────────────────────────────
    // 旧实现借用 General 对话模型的端点 + 写死模型名,而对话端点通常没有 /embeddings,
    // 于是"配了 RAG 也不生效".这里允许单独指定(llama.cpp: http://127.0.0.1:8080/v1).
    /// <summary>是否启用 RAG(关掉时启动不做索引,不挂检索 provider).</summary>
    public bool RagEnabled { get; set; } = false;

    /// <summary>embedding 端点(OpenAI 兼容,含 /v1).留空则回退到 General 对话模型的端点.</summary>
    public string EmbeddingEndpoint { get; set; } = "";

    /// <summary>embedding 端点密钥(llama.cpp 可留空).</summary>
    public string EmbeddingApiKey { get; set; } = "";

    /// <summary>embedding 模型名(llama.cpp 填加载的 embedding 模型名,如 bge-m3).</summary>
    public string EmbeddingModel = "bge-m3";

    /// <summary>期望维度:必须与模型输出,DocumentationChunk 的 VectorStoreVector 一致.</summary>
    public int EmbeddingDimensions { get; set; } = 1024;

    // ── Rerank(2026-11-04):向量召回后重排,明显提升检索精度 ──
    /// <summary>是否启用重排(配了 RerankEndpoint 才真正生效).</summary>
    public bool RerankEnabled { get; set; } = true;

    /// <summary>重排端点(形如 http://host:8092/v1/rerank).留空 = 不重排.</summary>
    public string RerankEndpoint { get; set; } = "";

    /// <summary>重排端点密钥(可空).</summary>
    public string RerankApiKey { get; set; } = "";

    /// <summary>重排模型名(如 bge-reranker).</summary>
    public string RerankModel { get; set; } = "bge-reranker";

    /// <summary>
    /// 先向量召回多少条交给重排(默认 6).
    /// ★ 实测这台 rerank 服务是**串行**的(8 条并发也要 23s):20 条 × 400 字需 55s,
    /// 必然超时.6 条是"精度够用 + 等待可接受"的折中.
    /// </summary>
    public int RerankCandidates { get; set; } = 5;

    /// <summary>送重排时每条文档截断到多少字(默认 160).打分只需开头,正文仍用完整块.</summary>
    public int RerankMaxChars { get; set; } = 160;

    /// <summary>重排超时(秒,默认 8).超时即降级为向量顺序,不让用户干等.</summary>
    public int RerankTimeoutSeconds { get; set; } = 10;

    /// <summary>重排后取前几条进上下文(默认 5).</summary>
    public int RerankTopK { get; set; } = 5;

    /// <summary>
    /// RAG 注入的 token 预算（2026-12-04）。0 = 用默认 3000。
    ///
    /// <para><b>为什么需要它</b>：原来只按 <see cref="RerankTopK"/> 条数取，而"条数"不等于"预算" ——
    /// 命中 5 条可能是 200 token，也可能是 20000（长条款）。注入量不可控，
    /// <c>ContextBudgetMeter</c> 里 RAG 那一项就没法预算。</para>
    /// </summary>
    public int RagTokenBudget { get; set; } = 3000;

    /// <summary>
    /// 重排分数下限(默认 0.15):低于它的段落不注入上下文.
    /// ★ 实测语料里没有的问题,重排最高分只有 0.0x;塞进去只会诱导模型拿噪声硬编.
    ///   宁可不给上下文,让它老实说"文档里没有".
    /// </summary>
    public double RerankMinScore { get; set; } = 0.15;

    // ── OCR(2026-11-05):把文档里截图上的文字也抽进 RAG ──
    // 现场方案里大量内容是截图(11MB 的方案正文只有 2 千字),只抽 w:t 等于丢掉大半语料.
    /// <summary>是否在索引时对 docx 里的图片做 OCR.</summary>
    public bool OcrEnabled { get; set; } = false;

    /// <summary>视觉模型的 chat/completions 完整地址(可留空,留空则用 OCR 类型激活模型的端点).</summary>
    public string OcrEndpoint { get; set; } = "";

    public string OcrApiKey { get; set; } = "";

    /// <summary>视觉模型名(留空则用 OCR 类型激活模型的 Model).</summary>
    public string OcrModel { get; set; } = "";

    /// <summary>单份文档最多识别多少张图(默认 30,防止一份 200 页方案把索引拖成半小时).</summary>
    public int OcrMaxImagesPerDoc { get; set; } = 30;

    /// <summary>单张图的 OCR 超时(秒,默认 90).</summary>
    public int OcrTimeoutSeconds { get; set; } = 90;

    // ── 入库前翻译(2026-11-05):中英混排语料统一到中文再嵌入 ──
    // 向量检索"同语言更相近":中文问题检索英文段落天然吃亏,译中后命中率明显不同.
    public bool TranslateBeforeIndex { get; set; } = false;

    /// <summary>翻译模型的 chat/completions 完整地址(留空 = 不翻译).</summary>
    public string TranslateEndpoint { get; set; } = "";

    public string TranslateApiKey { get; set; } = "";

    /// <summary>翻译模型名(如 hy-mt2).</summary>
    public string TranslateModel { get; set; } = "hy-mt2";

    /// <summary>英文字母占比阈值(默认 0.3),超过才判定为"英文块".</summary>
    public double TranslateMinEnglishRatio { get; set; } = 0.3;

    public int TranslateTimeoutSeconds { get; set; } = 60;

    /// <summary>
    /// 单份文档最多翻译多少字(默认 2000).
    /// ★ 实测这台 250 的翻译模型约 0.15s/字(1165 字 182s):整份翻一份长文档要十几分钟.
    ///   只译开头足以让"中文问题命中英文文档",正文保留英文 —— 模型自己读得懂英文原文.
    /// </summary>
    public int TranslateMaxCharsPerDoc { get; set; } = 2000;
    public Dictionary<string, AiModel> AiModels { get; set; } = new();
    public string? LastModelName { get; set; } = "";
    public Dictionary<string, WorkspaceModel> Workspaces { get; } = new(StringComparer.OrdinalIgnoreCase);

    // 当前选中的工作空间名称
    private string? _currentWorkspaceName;
    public string CurrentWorkspaceName
    {
        get => _currentWorkspaceName;
        set => SetProperty(ref _currentWorkspaceName, value);
    }

    public SosConfig SosConfig { get; set; } = new();
    public UserConfig UserConfig { get; set; } = new();
    public WeChatConfig WeComConfig { get; set; } = new();

    public GvmConfig GvmConfig { get; set; } = new();
    public AwvsConfig AwvsConfig { get; set; } = new();
    public AppScanConfig AppScanConfig { get; set; } = new();
    public DeployConfig DeployConfig { get; set; } = new();

    public ObservableCollection<HostTarget> HostTargets { get; set; } = new();

    // ── Agent Web 入口（2026-11-21）────────────────────────────
    /// <summary>
    /// 在**产品进程内**起 Agent 的 HTTP/SSE 宿主（默认关）。
    ///
    /// <para><b>仅用于本机调试</b>：想看浏览器能不能跑通、验证 SSE 契约时开它。
    /// 真正常驻请用独立宿主 <c>src/AgentHost</c>（能注册成服务、崩了不影响产品、
    /// 也不要求先选工作区）—— 两处同时开会各起一个端口，别混用。</para>
    /// </summary>
    public bool WebUiEnabled { get; set; } = false;

    /// <summary>监听端口（只监听 127.0.0.1；要对外开放请配 token 并自行反代）。</summary>
    public int WebUiPort { get; set; } = 5280;

    /// <summary>
    /// Web 入口的 Bearer token。留空 = 仅本机免鉴权；
    /// 监听非 loopback 时**必须**填，否则 <c>AgentWebHost</c> 拒绝启动。
    /// </summary>
    public string WebUiToken { get; set; } = string.Empty;

    public List<HostConfig> HostConfig { get; set; } = new();

    public ZenTaoConfig ZenTaoConfig { get; set; } = new();

    /// <summary>远端 A2A Agent 列表(Agent 协议互联)</summary>
    public A2AConfig A2AConfig { get; set; } = new();

    /// <summary>
    /// ★ 2026-11-28：服务端知识库 HTTP 直连（不需要 MCP / Python 脚本）。
    /// 凭据只走 header：优先 dgt_ 委托（可撤可审计），其次 agt_ 程序密钥（全客户范围，慎用）。
    /// 留空时可用环境变量 KB_HTTP_BASE / KB_HTTP_DELEGATION / KB_HTTP_API_KEY 覆盖，便于无 UI 宿主。
    /// </summary>
    public KbHttpConfig KbHttp { get; set; } = new();

    public PerformanceTestConfig PerformanceTestConfig { get; set; } = new();

    public Dictionary<string, string> GlobalVariables { get; set; } = new();


    [JsonProperty(ObjectCreationHandling = ObjectCreationHandling.Replace)]
    public List<string> Models { get; set; } = new()
    {
        "DeepSeek-V3.2", "gpt-4o", "qwen-max", "GLM-4", "glm-5.1"
    };

    // 产品名 -> ID映射
    public Dictionary<string, int> ProductIdMap { get; set; } = new()
    {
        { "安全数采网关", 1 },
        { "应用开发平台", 2 },
        { "物联网平台", 3 }
    };

    /// <summary>单元测试生成偏好</summary>
    public TestPreferencesModel TestPreferences { get; set; } = new();

    /// <summary>UI 自动化测试偏好</summary>
    public AutomationPreferencesModel AutomationPreferences { get; set; } = new();

}
