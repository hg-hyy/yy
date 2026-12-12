namespace Core.Interfaces;

/// <summary>
/// Agent 实例的宿主登记表（2026-11-21）。
///
/// <para><b>为什么需要</b>：Agent 实例原先由 <c>ChatPanelViewModel</c> 私有持有，
/// 只服务 WPF 面板。要把同一套能力同时给「桌面面板 / DevUI / Web」用，就必须先有一个
/// **按 key 管理实例**的地方 —— key 是会话（或用户）标识，一个 key 一个实例，互不串上下文。</para>
///
/// <para><b>刻意不做的事</b>：不在这里拼系统提示、不注册工具、不管历史落盘。
/// 那些留在 <c>AgentFactory</c> / <c>AgentService</c> 里，这里只负责"谁拥有哪个实例"。
/// </para>
/// </summary>
public interface IHostedAgentService
{
    /// <summary>
    /// 取该 key 的实例；没有就用 <paramref name="factory"/> 建一个（并发下只建一次）。
    /// </summary>
    IAgentService GetOrCreate(string key, Func<IAgentService> factory);

    bool TryGet(string key, out IAgentService? agent);

    IReadOnlyCollection<string> Keys { get; }

    /// <summary>
    /// 换实例（2026-11-21）：先摘掉旧实例再建新的。
    ///
    /// <para><b>为什么不能只用 GetOrCreate</b>：切模型 / 切工具 / 切模式都会重建 Agent，
    /// 重建的语义是"换一个"而不是"取回原来那个"。用 GetOrCreate 会拿回旧实例，
    /// 用户看到的就是"切了模型没生效"。</para>
    ///
    /// <para><paramref name="releaseOld"/> = false 时只摘出、不立刻释放 —— 重建可能发生在
    /// 一轮对话仍在流式输出的时候，此时释放会打断在途请求。被推迟的实例会在后续
    /// 任一次 <see cref="Replace"/> / <see cref="Remove"/> / <see cref="DisposeAll"/> 时补释放。</para>
    /// </summary>
    IAgentService Replace(string key, Func<IAgentService> factory, bool releaseOld = true);

    /// <summary>移除并释放（会话关闭 / Web 连接断开后清理）。</summary>
    bool Remove(string key);

    /// <summary>
    /// 标记该会话正在执行一轮（2026-11-22）。
    ///
    /// <para><b>为什么需要</b>：实例会按"空闲超时 + 总量上限"淘汰，但一轮对话
    /// （跑用例、部署、长推理）可能持续几十分钟不返回 —— 只按"最后访问时间"判断，
    /// 会把**正在干活**的实例释放掉，表现为"回答到一半突然断"。</para>
    ///
    /// <para>调用方在进入一轮时置 true，结束后置 false（finally）。未知 key 静默忽略。</para>
    /// </summary>
    void SetActive(string key, bool active);

    /// <summary>
    /// 该 key 当前是否在跑一轮（2026-11-29，P1-14）。删除会话前必须查它——
    /// 运行中删会释放在途实例，工具继续执行但已失联，资源仲裁也会被提前释放。
    /// 未知 key 返回 false。
    /// </summary>
    bool IsActive(string key);

    /// <summary>
    /// 原子抢占"正在跑一轮"（2026-11-29，P1-8）：只有从空闲 → 运行的那一次返回 true，
    /// 并发第二次返回 false。用于同 key 并发流的 single-flight——第二个流应在 AttachSink
    /// 之前就被拒掉，而不是挂上 sink 再覆盖第一个、结束时 CancelAll 掉第一个的待审批。
    /// 未知 key 返回 false。
    /// </summary>
    bool TryBeginActive(string key);

    /// <summary>当前登记表里的实例数（诊断 / 上限判断）。</summary>
    int Count { get; }

    /// <summary>全部释放（应用退出）。</summary>
    void DisposeAll();

    /// <summary>
    /// 等所有实例**真正**释放完成（2026-11-29，P2-19）。
    ///
    /// <para><c>AgentService</c> 只实现 <c>IAsyncDisposable</c>，同步 <see cref="DisposeAll"/>
    /// 只能"启动 + 限时等"。停机链路必须用这个：否则 SCM 停服务时进程被掐断，
    /// 最后一批 Dispose（MCP 连接 / HttpClient / 临时目录）静默丢失。</para>
    /// </summary>
    Task DisposeAllAsync();

    /// <summary>
    /// 上一次 <see cref="DisposeAll"/> / <see cref="DisposeAllAsync"/> 是否因超时提前返回。
    /// 停机日志靠它报告"还有实例没释放完"，而不是假装干净退出。
    /// </summary>
    bool LastReleaseTimedOut { get; }
}
