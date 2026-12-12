namespace WeComBot.Gateway;

/// <summary>
/// 网关需要的"agent 能力"——**只有一件事：流式回答**。
///
/// <para><b>为什么不直接依赖 <c>IAgentService</c></b>：那个接口有几十个成员
/// （历史导入导出、会话重置、子代理、评测…），网关一个都用不上。用薄接口有两个好处：
/// ① 单测里写个假实现只要一个方法；② 以后换内核（换模型/换 harness）时网关完全不动 ——
/// 这正是"薄壳厚核"的落地方式。</para>
///
/// <para><b>宿主侧的适配</b>：`AgentHost` 用一行 lambda 把 <c>IAgentService.SendStreamingAsync</c>
/// 包进来即可（见 `WeComHostedService`）。</para>
/// </summary>
public interface IChatAgent
{
    /// <summary>
    /// 跑一轮。每个增量片段通过 <paramref name="onChunk"/> 吐出来
    /// （企微那边需要**全量**，拼接由 <c>StreamAggregator</c> 负责）。
    /// </summary>
    Task SendStreamingAsync(string text, Action<string> onChunk, CancellationToken ct);
}

/// <summary>
/// 往长连接发一帧。
///
/// <para><b>为什么单独抽出来</b>：<c>AibotConnection</c> 会自己重连、换 transport，
/// 直接依赖它就没法在单测里断言"到底发出了什么帧"。这里只留一个发送方法，
/// 假实现把 JSON 收进列表，断言就能精确到字段。</para>
/// </summary>
public interface IFrameSender
{
    /// <summary>发送；返回 false 表示当前没连上（调用方自行决定丢弃还是重试）。</summary>
    Task<bool> SendAsync(string frame, CancellationToken ct);
}
