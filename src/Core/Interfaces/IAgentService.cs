using Core.Enums;
using Core.Models;
using Microsoft.Extensions.AI;

namespace Core.Interfaces;

public interface IAgentService
{
    /// <summary>
    /// 上一轮（<c>SendAsync</c> / <c>SendStreamingAsync</c>）的提示 token 用量（2026-11-22）。
    ///
    /// <para>由 <c>TokenMeter</c> 在收口时回填；端点不上报 usage、或请求被取消时为 0。
    /// Web 端按会话累加它做用量统计（<c>GET /v1/usage</c>）—— 多人共用一份 Key 时，
    /// 没有这个数就算不清"谁在烧钱、要不要扩容"。</para>
    /// </summary>
    long LastPromptTokens { get; }

    /// <summary>上一轮的补全 token 用量。</summary>
    long LastCompletionTokens { get; }
    // ★ 2026-10-17：toolApprovalMode 放 ct 之后，避免破坏既有按位置传 ct 的调用方；
    //   Chat 面板需显式传 SelectedApproval.ApprovalMode（否则 Auto 模式仍会弹窗）。
    //
    // ★ 2026-11-14（P0-2）：新增 onCompleted 回调带出结构化结局（状态 / 结束原因 / 提示）。
    //   为什么用回调而不是改返回值：SendStreamingAsync 有 6 个校验工具 + 8 个调用点，
    //   把 Task 改成 Task<AgentRunOutcome> 会连锁改动它们，而它们根本不关心结局。
    //   可选参数 = 想用的人用，不想用的人零改动。返回值语义保持不变（见下方注释）。
    Task<string> SendAsync(string text, CancellationToken ct = default,
        ToolApprovalMode toolApprovalMode = ToolApprovalMode.Default,
        IReadOnlyList<string>? imagePaths = null,
        Action<AgentRunOutcome>? onCompleted = null,
        // ★ 2026-12-01：调用方已构造好的多模态内容（<c>DataContent</c>/<c>UriContent</c>/…）。
        //   与 imagePaths 并存而不是取代它：imagePaths 是"本地图片文件"的便捷形式（桌面拖图、
        //   控制台附件），contents 是"内容已经在我手上"的通用形式（AG-UI 的 image/audio/document
        //   part 走这条）。两者都拼进同一条 user 消息，顺序＝先 imagePaths 再 contents。
        IReadOnlyList<AIContent>? contents = null);

    Task SendStreamingAsync(string text, Action<string> onChunk,
        ToolApprovalMode toolApprovalMode = ToolApprovalMode.Default,
        CancellationToken ct = default, Action<string>? onReasoning = null,
        IReadOnlyList<string>? imagePaths = null,
        Action<AgentRunOutcome>? onCompleted = null,
        // ★ 2026-11-29：工具调用实时流（TUI 里显示"正在调 X 工具"，避免长时间静默）。
        //   可选参数放最后，既有调用点零改动。
        Action<AgentToolCallTrace>? onToolCall = null,
        // ★ 2026-12-01：多模态内容，语义同 <see cref="SendAsync"/>。
        IReadOnlyList<AIContent>? contents = null);

    /// <summary>
    /// ★ 2026-11-14：运行中插话（steer）。仅在流式任务运行期间接受；
    /// 插话会在下一个工具边界并入本轮输入。空闲返回 false（调用方走普通发送/排队）。
    /// </summary>
    bool Steer(string text);

    /// <summary>
    /// ★ 2026-11-16：后台状态通知（后台作业跑完之类）。与 <see cref="Steer"/> 分开是**语义要求**：
    /// 插话＝「用户改主意，停下原任务」；通知＝「有个活跑完了，继续干你的」。
    /// 合成一条就等于让「搜索完成」把当前任务打断。
    /// 本轮不在跑时返回 false（调用方改走收件箱 + 叫醒）。
    /// 默认实现返回 false：只实现最小集的桩/假对象不受影响。
    /// </summary>
    bool Notify(string text) => false;

    /// <summary>
    /// 手动触发一次后台压缩预热（2026-12-10，TUI 的 <c>/compact</c>）。
    ///
    /// <para>复用回合结束时那条路径：fire-and-forget 跑「裁剪 → 压缩」，结果进 memo，
    /// 下一次请求直接命中。未达到摘要阈值时管线不会真压，所以调用成功不等于一定省了 token。
    /// 默认实现返回 false，保持只实现最小集的桩对象不受影响。</para>
    /// </summary>
    bool CompactNow() => false;

    void ResetSession();
    Task<string> ExportSessionAsync();
    Task ImportSessionAsync(string json);
    Task<List<ChatItem>> LoadHistoryAsync(string sessionDbKey);
    public string? CurrentSessionDbKey { get; }
    Task DeleteHistoryAsync(string sessionDbKey, CancellationToken ct = default);

    /// <summary>
    /// 截断本会话历史库里 <paramref name="boundary"/> **之后**的消息（2026-11-29，时间旅行/回退）。
    /// <para>回退必须同时动"会话树"和"历史库"：树只决定日志侧分支，模型每轮读的是库。</para>
    /// </summary>
    /// <returns>删除的行数；没有会话键时返回 0。</returns>
    Task<int> TruncateHistoryAfterAsync(DateTimeOffset boundary, CancellationToken ct = default);

    /// <summary>
    /// 把本会话现有历史复制到另一个库键（2026-11-29，Esc Esc 分叉）。
    /// <para>分叉出来的会话换了 <c>SessionDbKey</c>，库里必须自带那份前缀，否则模型"忘了刚才"。 </para>
    /// </summary>
    /// <returns>复制过去的行数。</returns>
    Task<int> CloneHistoryToAsync(string targetDbKey, CancellationToken ct = default);

}

public interface IAgentFactory
{
    Task InitializeAsync(); // 初始化共享资源（MCP, RAG, 数据库）
    bool IsInitialized { get; }

    // ★ 2026-10-16：sessionIdProvider 供「会话工作记忆（memory.md）」使用——
    //   Agent 内部的工作记忆工具 / 上下文 Provider 经此委托读取「当前会话 id」，
    //   切换会话无需重建 Agent 即可对上正确的 memory.md。
    /// <param name="autoApproveAllTools">
    /// ★ 2026-10-20：true 时在中间件层配置 <c>AllToolsAutoApprovalRule</c>——
    /// 工具调用**根本不会产生审批请求**（「绕过审批」模式的彻底实现）。
    /// 逐条在 ResolveApproval 里返回 true 只能覆盖经过我们循环的请求，
    /// 中间件层直接放行才能保证任何路径都不弹窗。
    /// </param>
    /// <param name="excludeApprovalRequiredTools">装配期剔除需审批工具（无人值守场景）。
    /// 定时任务在定时器线程执行，没人点审批弹窗 ⇒ 请求会静默挂住；
    /// 剔除后模型看不到这些工具，也就不会尝试或绕道。</param>
    // ★ 2026-11-29(P1-12)：stableHistoryDbKey 让 Web 用固定的会话 key 派生历史 DB key，
    //   LRU 淘汰后重建 Agent 仍读回同一份历史；桌面不传（null）保持随机 Guid 旧行为。
    IAgentService CreateChatAgent(string name, string instructions, bool IsSkillsEnabled, bool IsMcpEnabled, List<string> filterTools = null, Func<string?>? sessionIdProvider = null, bool autoApproveAllTools = false, ChatMode chatMode = ChatMode.Test, bool excludeApprovalRequiredTools = false, IToolApprovalBroker? approvalBroker = null, string? stableHistoryDbKey = null,
        // 调用方临时提供的工具（AG-UI 的 tools[]，即前端工具）：不参与内置工具白名单
        IEnumerable<object>? extraTools = null);
    
    IAgentService CreateTestAgent(string name, string instructions, IPlaywrightTools playwrightTools, ITestAgentContext? testContext = null);

    IAgentService CreateGeneralAgent(string name, string instructions, AiTaskType taskType = AiTaskType.General);

    // ★ 2026-11-04 多 Agent 协同：CreateSubAgent / SubAgentHost 不在本接口上——
    //   SubAgentHost 活在 Agent 程序集（要持 LocalShellExecutor 与 AIFunction 池），
    //   而 Core 不能反向引用 Agent。调用方只有 Agent 内的 SubAgentTools，
    //   所以按「工厂委托」注入：AgentFactory.CreateSubAgent(descriptor, host) 是公开方法，
    //   host.Factory 指它。改天要跨程序集建子 Agent 时再抽接口，别提前一个只有实现的抽象。
}
