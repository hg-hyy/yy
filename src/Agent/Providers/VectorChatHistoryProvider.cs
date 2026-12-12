using Core.Models;
using Core.Helpers;
using Microsoft.Agents.AI;
using Microsoft.Extensions.VectorData;
using Core.Services;
using System.Collections.Generic;
using System.Linq;
using System.Text.Encodings.Web;
using System.Text.Json;
using MEAI = Microsoft.Extensions.AI;

namespace Agent.Providers;

internal sealed class VectorChatHistoryProvider : ChatHistoryProvider
{

    // ★ 2026-11-15(P0):静态只读.历史回放每请求逐条序列化/反序列化,
    // 旧写法每次访问都 new options,等于每请求都让 JsonSerializer 重建元数据缓存.
    public static readonly JsonSerializerOptions _jsonoptions = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        WriteIndented = true,
        PropertyNameCaseInsensitive = true
    };

    private readonly ProviderSessionState<State> _sessionState;
    private IReadOnlyList<string>? _stateKeys;
    private readonly VectorStore _vectorStore;

    /// <summary>回放条数上限(来自模型配置,见 AiModelLimits.HistoryMessageLimit).</summary>
    private readonly int _messageLimit;

    /// <summary>回放字符预算(来自模型配置,见 AiModelLimits.HistoryCharBudget).</summary>
    private readonly int _tokenBudget;

    /// <summary>
    /// ★ 2026-12-02（C2）：提前轮换的触发比例（占 <see cref="_tokenBudget"/> 的百分比）。
    /// 100 = 关闭 ⇒ 行为与旧实现完全一致（只在撞上预算后才裁）。
    /// </summary>
    private readonly int _rotationTriggerPercent;

    /// <summary>★ 2026-12-02：写进预算日志的模型名（按模型自动调轮换比例的前提）。</summary>
    private readonly string? _modelName;

    /// <summary>压缩摘要阈值(★ 只用于 A/B 观测,不参与本类的裁剪决策).</summary>
    private readonly int _summarizeTokens;

    /// <summary>
    /// ★ 2026-11-15(P1):UI 会话 id.**只用于把消息正文写进会话日志**
    /// (<c>&lt;sid&gt;.messages.jsonl</c>),不参与任何回放决策.
    /// 为 null(程序化调用方 / 子 Agent)时静默不写——那边没有"会话"这个概念.
    /// </summary>
    private readonly Func<string?>? _uiSessionIdProvider;

    /// <summary>
    /// 落库前的输入消息过滤(**只作用于 RequestMessages**,ResponseMessages 是模型产出,不过滤).
    ///
    /// <para>★★★ 2026-11-15(P1):框架的 <c>ChatHistoryProvider</c> 默认存储过滤(<c>DefaultExcludeChatHistoryFilter</c>)
    /// 只排除 <c>AgentRequestMessageSourceType.ChatHistory</c>,**不排除 <c>AIContextProvider</c>**.
    /// 而本仓的 <c>TextSearchProvider</c>(RAG)走 <c>BeforeAIInvoke</c> 把检索到的文档段落作为 Messages 注入,
    /// 盖章正是 <c>AIContextProvider</c> ⇒ 这些文档段落被当成对话落库,之后每轮回放,
    /// 反复稀释 60 条 / 12000 字的预算,还会出现在 UI 历史里(问两次同一问题 = 文档存两份).</para>
    ///
    /// <para>官方在 <c>InMemoryChatHistoryProviderOptions</c> 的注释里专门警告过这一点;
    /// 我们是自定义 Provider,基类没有这个参数,所以自己补一个(默认值与官方默认对齐).</para>
    /// </summary>
    private readonly Func<IEnumerable<MEAI.ChatMessage>, IEnumerable<MEAI.ChatMessage>> _storageFilter;

    /// <summary>默认存储过滤:排除上下文注入与历史回放两类来源(与官方默认 + RAG 修复一致).</summary>
    internal static IEnumerable<MEAI.ChatMessage> DefaultStorageFilter(IEnumerable<MEAI.ChatMessage> messages)
        => messages.Where(m =>
            m.GetAgentRequestMessageSourceType() != AgentRequestMessageSourceType.AIContextProvider &&
            m.GetAgentRequestMessageSourceType() != AgentRequestMessageSourceType.ChatHistory);

    /// <summary>
    /// ★★★ C1(2026-11-15):历史压缩钩子.**搬到这里之前**压缩挂在 chatClient 层
    /// (<c>CompactionProvider</c>),每轮服务调用都靠它自己的 <c>State.MessageGroups</c> 做增量.
    ///
    /// <para><b>为什么必须搬</b>:我们的 <see cref="TrimToBudget"/> 是**从头部削**的,
    /// 而 <c>CompactionMessageIndex.Update</c> 的增量判据是"上次处理到的最后一条消息,在本次列表里的位置".
    /// 一旦字符预算生效,那个位置就永远找不到 ⇒ `Groups.Clear(); AppendFromMessages(all, 0)`,
    /// **每轮服务调用都全量重建索引**,上一次的所有压缩决策(含已生成的摘要)全部作废;
    /// 同时它还把整份消息原文写回 <c>session.StateBag</c>,让会话导出随轮次平方级膨胀(C3).</para>
    ///
    /// <para><b>现在的语义</b>:先按字符预算裁(硬上限),再把结果交给压缩管线做**语义折叠**
    /// (工具回执折叠 / 摘要 / 滑动窗口 / 硬截断).顺序与旧实现的净效果一致
    /// (旧实现也是"Agent 先裁,chatClient 层再压"),但输入是确定的,无跨轮状态,
    /// 因此不存在"索引重建把决策全丢掉"这种病理,也不再往会话里存消息副本.</para>
    ///
    /// <para>为 null = 不压缩(程序化调用方 / 关闭压缩时).</para>
    /// </summary>
    private readonly Func<IReadOnlyList<MEAI.ChatMessage>, CancellationToken, Task<IReadOnlyList<MEAI.ChatMessage>>>? _compactor;

    private readonly Core.Interfaces.ILogService? _logService;

    // ── H2:同会话历史镜像(2026-11-15)─────────────────────────────────────
    //
    // 为什么要它:`RequirePerServiceCallChatHistoryPersistence` 让框架在**每次服务调用前**
    // 调一次 `ProvideChatHistoryAsync` ⇒ 一轮 10 次工具调用 = 10 次 SQLite 查询 +
    // 10 次 `JsonSerializer.Deserialize`(每次 60 条,单条工具回执动辄上万字符).
    // 这是实打实的 UI 卡顿来源.
    //
    // 为什么不能只做"按版本号缓存":持久化本身是**逐次调用**发生的,每轮都会 bump 版本 ⇒
    // 缓存永远 miss,等于没做.所以这里改成**追加式镜像**:
    //   ① 第一次读某会话时从库里整份加载,建立镜像;
    //   ② 以后每次读直接取镜像尾巴(零 SQLite,零反序列化);
    //   ③ `StoreChatHistoryAsync` 成功后再把刚写的消息**追加**进镜像(我们就是唯一写入方);
    //   ④ 每 <see cref="MirrorResyncEvery"/> 次读强制回源一次,纠正任何潜在漂移(自愈).
    //
    // 安全边界:镜像只在**同一 sessionDbKey**内有效;删会话时清空;回源失败时镜像保持原样
    // (下次读继续尝试,绝不让"缓存坏了"变成"历史空了").
    private readonly object _mirrorGate = new();
    private string? _mirrorKey;
    private readonly List<MEAI.ChatMessage> _mirror = new();
    private int _mirrorReads;

    // ── C1 残留补刀(2026-11-16):压缩结果的同会话记忆 ────────────────────
    //  压缩是纯函数 ⇒ 越过摘要阈值后每次服务调用都会重跑一次摘要(一次完整 LLM 调用).
    //  记忆只认"完全相同 / 追加式增长"两种可证明安全的情形,见 CompactionMemoCache 的类注释.
    private readonly CompactionMemoCache _compactionMemo = new();

    /// <summary>
    /// ★ 2026-12-04（P2-12）：同一 dbKey 的**预热**只跑一个。
    /// <para>用户连发两条消息时，第一轮的预热还在跑摘要，第二轮不该再烧一次同样的调用。</para>
    /// </summary>
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, Task> _primeTasks
        = new(StringComparer.Ordinal);
    /// <summary>已打过"压缩复用"日志的会话(一个会话只打一条,避免每轮刷屏).</summary>
    private string? _memoLoggedKey;

    // ── 摘要落盘(2026-11-16,借鉴 pi"压缩是一条事件")─────────────────────
    //  记忆是进程内的 ⇒ 重启后第一次读到历史必然重跑一次摘要(一次完整 LLM 调用).
    //  这里在首读时从会话日志回灌,压缩**真的改变了输入**时再写回一条 compact/end.
    //  ★ 回灌不绕过任何安全闸门:仍由 CompactionMemoCache.TryReuse 判"会话相同 + 指纹前缀".
    private string? _memoSeededKey;

    // ── 压缩相位闸门(2026-11-16,借鉴 MAF after_run_once_per_turn)──────────
    //  压缩在读取侧,一轮工具循环 N 次请求就 N 次进管线(AppendOnly 分支也回锅).
    //  同一 run 内只跑一次;靠 TrimToBudget 兜住窗口(输入已裁到 _tokenBudget 以内),
    //  所以跳过语义压缩只影响"省多少",不影响"装不装得下".
    private string? _compactedRunId;

    /// <summary>每隔多少次读强制回源一次(自愈窗口;16 次 ≈ 省掉 15/16 的重复反序列化).</summary>
    internal const int MirrorResyncEvery = 16;

    /// <summary>镜像最多保留多少条(只留够读的:容量 = max(3×回放上限, 240)).</summary>
    private int MirrorCapacity => Math.Max(_messageLimit * 3, 240);

    public VectorChatHistoryProvider(
        VectorStore vectorStore,
        Func<AgentSession?, State>? stateInitializer = null,
        string? stateKey = null,
        int messageLimit = AiModelLimits.DefaultHistoryMessageLimit,
        int tokenBudget = AiModelLimits.DefaultHistoryTokenBudget,
        int summarizeTokens = AiModelLimits.DefaultCompactionSummarizeTokens,
        int rotationTriggerPercent = AiModelLimits.DefaultHistoryRotationTriggerPercent,
        Func<string?>? uiSessionIdProvider = null,
        Func<IEnumerable<MEAI.ChatMessage>, IEnumerable<MEAI.ChatMessage>>? storageInputRequestMessageFilter = null,
        Func<IReadOnlyList<MEAI.ChatMessage>, CancellationToken, Task<IReadOnlyList<MEAI.ChatMessage>>>? compactor = null,
        Core.Interfaces.ILogService? logService = null,
        string? modelName = null)
    {
        this._sessionState = new ProviderSessionState<State>(
            stateInitializer ?? (_ => new State(Guid.NewGuid().ToString("N"))),
            stateKey ?? this.GetType().Name);
        this._vectorStore = vectorStore ?? throw new ArgumentNullException(nameof(vectorStore));

        // ★ 2026-11-14:预算可配.<=0 视同未填(AI 配置里误输 0 不能让历史全空).
        this._messageLimit = messageLimit > 0 ? messageLimit : AiModelLimits.DefaultHistoryMessageLimit;
        this._tokenBudget = tokenBudget > 0 ? tokenBudget : AiModelLimits.DefaultHistoryTokenBudget;
        this._summarizeTokens = summarizeTokens > 0
            ? summarizeTokens
            : AiModelLimits.DefaultCompactionSummarizeTokens;

        // ★ 2026-12-02（C2）：提前轮换的触发比例。100 = 关闭（旧行为）；越界夹在 [50,100]。
        this._rotationTriggerPercent = AiModelLimits.ClampRotationTriggerPercent(rotationTriggerPercent);

        this._uiSessionIdProvider = uiSessionIdProvider;
        this._storageFilter = storageInputRequestMessageFilter ?? DefaultStorageFilter;
        this._compactor = compactor;
        this._logService = logService;
        this._modelName = modelName;
    }
    public override IReadOnlyList<string> StateKeys => this._stateKeys ??= [this._sessionState.StateKey];

    public string GetSessionDbKey(AgentSession session)
        => this._sessionState.GetOrInitializeState(session).SessionDbKey;

    /// <summary>
    /// 窗口轮换笔记的落点 key（2026-11-30 修复：旧实现用错了 key，功能实际不可达）。
    ///
    /// <para><b>旧实现为什么是坏的</b>：把 <c>state.SessionDbKey</c> 当笔记 key 传下去，而桌面端
    /// 的 DB key 是**每个 Agent 实例新生成的 GUID**（<c>stateInitializer</c> 为空时
    /// <c>new State(Guid.NewGuid())</c>）。于是：① 笔记写进一个按 GUID 命名的目录，
    /// 而 <c>ReadContextNote</c> 按 UI 会话 id 读 ⇒ 永远"本会话还没有笔记"，桩里那句
    /// "用 ReadContextNote 取回"成了死路；② 每次切模型/重建 Agent 都换一个 GUID，
    /// 旧目录再也没人引用（笔记白存 + 磁盘只增不减）。</para>
    ///
    /// <para><b>现在</b>：与工具读取侧**同源**——优先 UI 会话 id（桌面 = ChatPanel 的
    /// CurrentSessionId，Web = <c>web-*</c> 会话 key，两者都是工具的
    /// <c>AgentPlanMode.CurrentSessionId</c>）；没有会话概念的程序化调用方才回落 DB key
    /// （那边历史短，轮换本来就很少触发）。</para>
    /// </summary>
    private string? RotationKeyOf(State state)
        => _uiSessionIdProvider?.Invoke() is { Length: > 0 } sid ? sid : state.SessionDbKey;

    // ★ 2026-10-31 的历史:这里曾写死 10 条(只看得到最近 5 轮),长会话第 6 轮前的
    //   决策/约束/报错被静默丢掉,用户体感是"聊到后面它忘了前面".改成先多取再按字符裁剪.
    // ★ 2026-11-14:条数与字符预算都改由构造参数传入(来源 = AiModel 配置,
    //   默认 60 / 12000,见 AiModelLimits),用户可在"AI 配置"里调.

    // ── 读路径来源(2026-11-15,第二批次)────────────────────────────────────

    /// <summary>模型历史从哪读:向量库(默认,现状)或会话日志(日志为唯一真源时).</summary>
    internal enum HistorySource { Db, Log }

    private static HistorySource? _source;

    /// <summary>
    /// 来源开关.<c>logs/history-source.txt</c> 写 <c>source=log</c> 切到日志,默认 <c>db</c>.
    /// <para><b>默认关的理由</b>:日志回放要求**每条**记录都带 <c>serialized</c>(schema 3),
    /// 而存量会话全是老 schema——切换当天老会话会全部落回向量库,行为是对的但值得真机确认:
    /// 新会话跑几轮工具调用后重开,检查 UI 历史与模型记忆是否完整.</para>
    /// </summary>
    internal static HistorySource Source
    {
        get
        {
            if (_source.HasValue) return _source.Value;

            _source = HistorySource.Db;
            try
            {
                var path = Path.Combine(Core.Helpers.AppLogFiles.LogsDirectory, "history-source.txt");
                if (File.Exists(path) &&
                    File.ReadAllLines(path).Any(l => l.Trim()
                        .StartsWith("source=log", StringComparison.OrdinalIgnoreCase)))
                {
                    _source = HistorySource.Log;
                }
            }
            catch { /* 读不到就保持默认 */ }

            return _source.Value;
        }
    }

    internal static void SetSourceForTests(HistorySource source) => _source = source;

    /// <summary>
    /// 从会话日志回放历史.返回 null = 这份日志当不了回放源(调用方落回向量库),三种情况:
    /// 找不到会话(没有 link / 库孤儿键),**混有老 schema 记录**(缺 serialized,混读会造出
    /// 非法 transcript),解析失败.宁缺毋滥——回放侧最怕的是"看起来对但丢了工具配对".
    /// </summary>
    internal static List<MEAI.ChatMessage>? ReplayFromLogRecords(
        IReadOnlyList<Core.Services.AgentMessageRecord> records, int messageLimit)
    {
        var messageRecords = records
            .Where(r => r.Kind == Core.Services.AgentLogKind.Message)
            .ToList();

        if (messageRecords.Count == 0) return null;

        // ★ 一条缺就整体放弃:schema 3 之前的记录没有 serialized,只回放一部分
        //   会把"assistant 调了工具,结果却不在"这种非法序列发给端点.
        if (messageRecords.Any(r => string.IsNullOrWhiteSpace(r.Serialized))) return null;

        try
        {
            // 与向量库路径同口径:先限条数再反序列化(老会话按 Timestamp desc 取 N 条再反转)
            if (messageRecords.Count > messageLimit)
                messageRecords = messageRecords.Skip(messageRecords.Count - messageLimit).ToList();

            var messages = new List<MEAI.ChatMessage>(messageRecords.Count);
            foreach (var r in messageRecords)
            {
                var msg = JsonSerializer.Deserialize<MEAI.ChatMessage>(r.Serialized!, _jsonoptions);
                if (msg is null) return null;
                messages.Add(msg);
            }

            return messages;
        }
        catch
        {
            // 反序列化失败说明序列化形态与当前类型版本不兼容——落回向量库
            return null;
        }
    }

    /// <summary>按 dbKey 从日志读历史;日志当不了源时返回 null.</summary>
    private List<MEAI.ChatMessage>? TryLoadFromLog(string sessionDbKey)
    {
        try
        {
            var sessionId = Core.Services.AgentSessionLog.FindSessionIdByDbKey(sessionDbKey);
            if (sessionId is null) return null;

            // ★★★ 2026-11-16:**沿 ParentId 读路径**,不再按行序.
            //   线性会话里两者结果相同(所以以前看不出问题);一旦游标被切回旧消息继续写,
            //   行序会把两条分支拼成一段不存在的对话 —— 那正是分叉功能的地基.
            //   老会话(schema 1/2 没有 parentId)走 ReadPath 会得到空,回落行序,行为不变.
            var path = Core.Services.AgentSessionLog.ReadPath(sessionId);
            var records = path.Count > 0 ? path : Core.Services.AgentSessionLog.ReadMessages(sessionId);
            return ReplayFromLogRecords(records, _messageLimit);
        }
        catch { return null; }
    }

    protected override async ValueTask<IEnumerable<MEAI.ChatMessage>> ProvideChatHistoryAsync(InvokingContext context, CancellationToken cancellationToken = default)
    {
        var state = this._sessionState.GetOrInitializeState(context.Session);

        // ★ 2026-11-15:日志回放路径(source=log 时启用).日志当不了源(老会话 / 解析失败)
        //   一律落回向量库——两条路径共享同一份 TrimToBudget 与计量,切换不改变裁剪语义.
        if (Source == HistorySource.Log)
        {
            var fromLog = TryLoadFromLog(state.SessionDbKey);
            if (fromLog is not null)
            {
                var logKey = RotationKeyOf(state);
                var logChars = CountTokens(fromLog);
                // ★ 2026-12-02（C2）：先提前轮换（撞上 75% 就把最旧几轮转存），再兜底裁剪。
                //   轮换之后通常已回到目标比例以内 ⇒ TrimToBudget 变成空操作，
                //   不会出现"每轮从头削一点、每轮存一条碎片笔记"。
                var logRotated = RotateEarlyIfNeeded(fromLog, logKey);
                var logKept = TrimToBudget(logRotated, _tokenBudget, logKey);
                // ★ 2026-12-02：`trim=1` = 提前轮换之后**仍然**撞墙（TrimToBudget 真裁了东西）。
                //   自动调轮换比例看的就是这个比例（charsSaved 分不开轮换与硬裁）。
                var logTrimmed = CountTokens(logRotated) > CountTokens(logKept);
                Middlewares.ContextBudgetMeter.Record(_messageLimit, _tokenBudget, _summarizeTokens,
                    fromLog.Count, logKept.Count, logChars, CountTokens(logKept), _modelName, logTrimmed);
                // ★ 2026-12-11：历史快照护栏——若历史里有带【当时快照】的旧结论，前置硬声明
                //   "禁止当当前事实引用、时效结论必须查工具核实"（通用解法，不靠历史推理）。
                //   接在压缩返回之后，不进压缩 memo 指纹，原消息/历史库/对账都不动。
                return SnapshotGuard.Apply(
                    await CompactAsync(logKept, state.SessionDbKey, cancellationToken));
            }
        }

        // ★★ H2(2026-11-15):优先走同会话镜像——零 SQLite,零反序列化.
        //   每 MirrorResyncEvery 次读强制回源一次(自愈),镜像不可用时行为与旧实现完全一致.
        var messages = TryReadMirror(state.SessionDbKey);

        if (messages is null)
        {
            var collection = this._vectorStore.GetCollection<string, ChatHistoryItem>("ChatHistory");
            await collection.EnsureCollectionExistsAsync(cancellationToken);

            var records = await collection
                .GetAsync(
                    x => x.SessionId == state.SessionDbKey, _messageLimit,
                    new() { OrderBy = x => x.Descending(y => y.Timestamp) },
                    cancellationToken)
                .ToListAsync(cancellationToken);

            messages = records.ConvertAll(x => JsonSerializer.Deserialize<MEAI.ChatMessage>(x.SerializedMessage!)!);
            messages.Reverse();

            ResetMirror(state.SessionDbKey, messages);
        }

        // ★ 2026-11-15:A/B 观测——把"取回多少 / 裁剪留多少 / 省了多少字符"记到文件.
        //   默认值一个都没改;调 AI 配置里的 HistoryCharBudget / CompactionSummarizeTokens
        //   之后,对比同一份会话的两份日志即可判断收紧是否划算.
        var fetched = messages.Count;
        var charsBefore = CountTokens(messages);
        var key = RotationKeyOf(state);
        var rotated = RotateEarlyIfNeeded(messages, key);      // ★ C2：先提前轮换
        var kept = TrimToBudget(rotated, _tokenBudget, key);    // 再兜底裁剪（通常已是空操作）
        var trimmed = CountTokens(rotated) > CountTokens(kept);
        Middlewares.ContextBudgetMeter.Record(_messageLimit, _tokenBudget, _summarizeTokens,
            fetched, kept.Count, charsBefore, CountTokens(kept), _modelName, trimmed);

        // ★ 2026-12-11：同上——向量库路径也过护栏（两条注入路径一致）。
        return SnapshotGuard.Apply(
            await CompactAsync(kept, state.SessionDbKey, cancellationToken));
    }

    /// <summary>
    /// ★★★ C1:按字符预算裁完之后再做语义压缩(工具回执折叠 / 摘要 / 滑动窗口 / 硬截断).
    ///
    /// <para><b>失败语义沿用 C7</b>:压缩在请求路径上是同步环节,摘要还是一次完整的模型调用;
    /// 它挂在这里意味着**任何一次压缩失败都会直接打死整轮对话**.所以一律
    /// "记一条 warning + 本轮按未压缩历史继续"——宁可多发几千字,也不能让用户发不出消息.
    /// 顺带:因为压缩已经不在 <c>ModelRetry</c> 的内层,摘要失败不会再被叠成 4~16 次重试.</para>
    ///
    /// <para>★★★ 2026-11-16(C1 残留补刀):先问 <see cref="CompactionMemoCache"/> 能不能复用.
    /// 压缩现在是**纯函数**(无跨轮状态),代价是历史一旦越过摘要阈值,
    /// **每一次服务调用**(一轮工具循环就有 N 次)都会拿同一段旧历史重跑一次摘要 ——
    /// 而摘要是一次完整 LLM 调用.记忆只认两种可证明安全的形态(完全相同 / 追加式增长),
    /// 其余(被裁过,滑动窗口删了尾巴)一律照旧全量压.</para>
    /// </summary>
    /// <summary>
    /// ★★★ 2026-12-04（P2-12）：**turn 结束后后台预热压缩**。
    ///
    /// <para><b>解决什么</b>：压缩住在历史读取侧且是同步的 —— 一次真实的 LLM 摘要会卡在
    /// "用户按下发送"到"开始吐字"之间。长会话里这一段就是用户感知的"卡一下"。
    /// 而压缩的输入（本轮结束后的历史）在 turn 结束时就已经确定了，没有理由等下一次请求再算。</para>
    ///
    /// <para><b>做法</b>：fire-and-forget 跑一次「裁剪 → 压缩」，结果落进
    /// <see cref="CompactionMemoCache"/> 与 <c>compact/end</c>；下一次读取直接命中（零等待）。
    /// 预热失败一律吞掉：下次读取会照旧同步压，功能不受影响。</para>
    ///
    /// <para><b>为什么要先判阈值</b>：没越过摘要阈值时管线也不会真压，
    /// 提前返回能省掉一次无谓的 LLM 调用（预热不是"每轮都压"，是"该压时提前压"）。</para>
    /// </summary>
    internal void PrimeCompaction(string dbKey)
    {
        if (string.IsNullOrWhiteSpace(dbKey) || _compactor is null) return;

        _ = _primeTasks.GetOrAdd(dbKey, key => Task.Run(async () =>
        {
            try
            {
                // 镜像就是"本轮刚写进去的历史"，比回源 SQLite 便宜得多；没有镜像说明本进程没读过这个会话
                var messages = TryReadMirror(key);
                if (messages is null || messages.Count == 0) return;

                var kept = TrimToBudget([.. messages], _tokenBudget);
                if (CountTokens(kept) < _summarizeTokens) return;

                await CompactAsync(kept, key, CancellationToken.None).ConfigureAwait(false);
            }
            catch
            {
                // 预热失败 = 下次读取同步压，不影响对话
            }
            finally
            {
                _primeTasks.TryRemove(key, out _);
            }
        }));
    }

    private async Task<IReadOnlyList<MEAI.ChatMessage>> CompactAsync(
        List<MEAI.ChatMessage> kept, string sessionDbKey, CancellationToken cancellationToken)
    {
        if (_compactor is null || kept.Count == 0) return kept;

        // ★★★ 2026-11-16:进程重启后第一次读这个会话,先把上次的压缩结果从日志回灌.
        //   不回灌的话,"同一份历史再跑一次摘要"在每次启动后都要重付一次 LLM 调用.
        EnsureMemoSeeded(sessionDbKey);

        var prints = CompactionMemoCache.Fingerprint(kept);
        var reuse = _compactionMemo.TryReuse(sessionDbKey, kept, prints, out var effective);

        // ① 一模一样:连管线都不用跑(重试 / 同一次请求里二次读取都属于这种)
        if (reuse == CompactionMemoCache.Reuse.Identical && effective is not null)
            return effective;

        // ★★★ 2026-11-16(相位闸门):同一 run 内已经压过一次,这次只是"追加了工具回执"
        //   ⇒ 直接用上次结果 + 新尾巴,**不再回锅跑整个管线**.
        //   安全性:`kept` 已被 TrimToBudget 裁到字符预算以内,跳过语义压缩只影响"省多少",
        //   不影响"装不装得下"——这是这一步敢做的前提.
        var runId = Middlewares.AgentRequestLog.CurrentRunId;
        if (reuse == CompactionMemoCache.Reuse.AppendOnly && effective is not null
            && runId is not null && string.Equals(_compactedRunId, runId, StringComparison.Ordinal))
        {
            // ★★★ 2026-11-17:直返前必须复核预算.
            //   "kept 已被 TrimToBudget 裁到 _tokenBudget 以内"只约束**输入**,
            //   而这里返回的是 `上次的输出 + 新尾巴`——上次输出的条数与长度并不保证
            //   小于它对应那段输入(压缩器可能把一条拆成多条).一旦超了,
            //   这一份就直接发给端点,表现为上下文超限 / 400,且只在"历史刚越过阈值"时复现.
            //   多花一次 O(n) 字符统计,换掉这一类偶发报障.
            if (CountTokens(effective) <= _tokenBudget) return effective;
            _logService?.AddLog("Compaction",
                $"[压缩复用] 追加式结果超预算（{CountTokens(effective)} > {_tokenBudget}），按同一套规则再裁一次", "warning");
            return TrimToBudget([.. effective], _tokenBudget);   // 复核超预算:只裁不再转存(同一份内容别存两次)
        }

        // ② 追加式增长:把"上次压好的结果"当作本次的头部交给管线,避免重复摘要
        var input = effective is not null ? new List<MEAI.ChatMessage>(effective) : kept;

        // ★★★ 2026-12-07（G6）：PreCompact 的**真实触发点**（真正要跑摘要管线之前）。
        //   ★ 只通知、**不阻断**：压缩是上下文预算的兜底，拦住它会让会话直接爆窗口。
        //     所以这里不看 Blocked —— 企业想拦的是"别压我的历史"，那得改预算，不是拦 hook。
        try
        {
            await new Core.Services.AgentHookEngine().RunAsync(
                "PreCompact",
                $"{{\"messages\":{input.Count},\"budget\":{_tokenBudget}}}",
                null,
                cancellationToken);
        }
        catch { /* hook 是可选增强 */ }

        var result = await SafeCompactAsync(_compactor, input, cancellationToken, _logService);

        _compactionMemo.Store(sessionDbKey, prints, result);
        if (runId is not null) _compactedRunId = runId;

        PersistIfCompacted(sessionDbKey, prints, input, result);

        // 只在一个会话里第一次命中时打一条(每轮都打会变成噪音,而这条正是"省下了一次摘要"的证据)
        if (reuse == CompactionMemoCache.Reuse.AppendOnly
            && !string.Equals(_memoLoggedKey, sessionDbKey, StringComparison.Ordinal))
        {
            _memoLoggedKey = sessionDbKey;
            _logService?.AddLog("Compaction",
                $"[压缩复用] 历史仅追加（{kept.Count} 条），复用上次的折叠/摘要结果，跳过重复摘要", "info");
        }

        return result;
    }

    /// <summary>
    /// 首读时从会话日志回灌上一次的压缩结果(<c>compact/end</c>).
    ///
    /// <para><b>每个会话只试一次</b>:先在 <see cref="_memoSeededKey"/> 上占位再干活——
    /// 读日志是整文件读,失败了不该在每次模型请求上重试一遍.回灌失败等于"首次压缩",
    /// 行为与没有这个功能时完全一致.</para>
    ///
    /// <para>没有任何额外校验:能不能用仍由 <see cref="CompactionMemoCache.TryReuse"/> 决定
    /// (会话相同 + 输入指纹逐条前缀一致 + 尾部对齐).日志里的记录只是"上次的记忆",
    /// 不是"可以无条件相信的答案".</para>
    /// </summary>
    private void EnsureMemoSeeded(string dbKey)
    {
        if (string.Equals(_memoSeededKey, dbKey, StringComparison.Ordinal)) return;
        _memoSeededKey = dbKey;

        try
        {
            var sid = _uiSessionIdProvider?.Invoke();
            if (string.IsNullOrWhiteSpace(sid)) return;

            var last = AgentSessionLog.ReadLastCompaction(sid);
            if (last?.CompactedMessages is null || last.InputPrints is not { Count: > 0 }) return;

            var output = JsonSerializer.Deserialize<List<MEAI.ChatMessage>>(last.CompactedMessages, _jsonoptions);
            if (output is not { Count: > 0 }) return;

            if (_compactionMemo.Restore(dbKey, last.InputPrints, output))
            {
                _logService?.AddLog("Compaction",
                    $"[压缩回灌] 复用上次退出前留下的压缩结果（{last.MsgBefore}→{last.MsgAfter} 条），本次启动不再重跑摘要",
                    "info");
            }
        }
        catch { /* 回灌失败=按首次压缩处理,绝不影响读历史 */ }
    }

    /// <summary>
    /// 压缩**真的改变了输入**时,把结果落成一条 <c>compact/end</c>.
    ///
    /// <para>★★★ 判据是"变了没变"而不是"跑没跑":一轮工具循环有 N 次请求,
    /// 管线每次都跑,但只有越过阈值那一次会真的折叠/摘要/截断.不判就会把事件日志刷成垃圾.</para>
    /// </summary>
    private void PersistIfCompacted(string dbKey, IReadOnlyList<long> prints,
        IReadOnlyList<MEAI.ChatMessage> input, IReadOnlyList<MEAI.ChatMessage> result)
    {
        try
        {
            if (!DidChange(input, result)) return;

            var sid = _uiSessionIdProvider?.Invoke();
            if (string.IsNullOrWhiteSpace(sid)) return;

            AgentSessionLog.RecordCompaction(sid, new AgentTurnRecord
            {
                At = DateTimeOffset.Now,
                InputPrints = [.. prints],
                CompactedMessages = JsonSerializer.Serialize(result, _jsonoptions),
                MsgBefore = input.Count,
                MsgAfter = result.Count,
            });
        }
        catch { /* 旁路:落不下就下次重压,不能影响这一轮对话 */ }
    }

    /// <summary>管线是否真的动了这批消息(条数变了,或换了实例).</summary>
    private static bool DidChange(IReadOnlyList<MEAI.ChatMessage> input, IReadOnlyList<MEAI.ChatMessage> result)
    {
        if (result.Count != input.Count) return true;
        for (int i = 0; i < result.Count; i++)
            if (!ReferenceEquals(result[i], input[i])) return true;
        return false;
    }

    /// <summary>
    /// 压缩的**执行与降级**本体(抽成 static 是为了可测:不需要真的建一个 VectorStore).
    /// 契约三条:① 无钩子 ⇒ 原样返回同一份列表;② 钩子抛异常 ⇒ 记 warning 并返回未压缩列表
    /// (<b>绝不让压缩失败打死整轮对话</b>);③ 调用方取消 ⇒ 原样抛出(不要把"用户点了停止"伪装成"压缩失败").
    /// </summary>
    internal static async Task<IReadOnlyList<MEAI.ChatMessage>> SafeCompactAsync(
        Func<IReadOnlyList<MEAI.ChatMessage>, CancellationToken, Task<IReadOnlyList<MEAI.ChatMessage>>>? compactor,
        List<MEAI.ChatMessage> kept,
        CancellationToken cancellationToken,
        Core.Interfaces.ILogService? logService = null)
    {
        if (compactor is null || kept.Count == 0) return kept;

        try
        {
            var compacted = await compactor(kept, cancellationToken);
            return compacted as List<MEAI.ChatMessage> ?? [.. compacted];
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logService?.AddLog("Compaction",
                $"历史压缩失败，本轮按未压缩历史继续（{kept.Count} 条）：{ex.GetType().Name}: {ex.Message}",
                "warning");
            return kept;
        }
    }

    /// <summary>
    /// 从镜像取最近 <see cref="_messageLimit"/> 条;镜像不可用返回 null(调用方回源).
    /// 返回的是**新列表**(GetRange),所以调用方随便排序/切片都不会污染镜像.
    /// </summary>
    private List<MEAI.ChatMessage>? TryReadMirror(string dbKey)
    {
        lock (_mirrorGate)
        {
            if (_mirrorKey != dbKey || _mirror.Count == 0) return null;

            // 自愈窗口:定期回源,纠正"外部进程写过 / 某次写库失败却已追加"等潜在漂移
            if (_mirrorReads >= MirrorResyncEvery) return null;

            _mirrorReads++;
            var take = Math.Min(_messageLimit, _mirror.Count);
            return _mirror.GetRange(_mirror.Count - take, take);
        }
    }

    /// <summary>用一次整份回源的结果重建镜像(换会话 / 自愈回源时调).</summary>
    private void ResetMirror(string dbKey, List<MEAI.ChatMessage> seed)
    {
        lock (_mirrorGate)
        {
            _mirrorKey = dbKey;
            _mirrorReads = 0;
            _mirror.Clear();
            _mirror.AddRange(seed);

            var cap = MirrorCapacity;
            if (_mirror.Count > cap) _mirror.RemoveRange(0, _mirror.Count - cap);
        }
    }

    /// <summary>
    /// 落库成功后把刚写的消息追加进镜像.
    /// <para>★ 只在 <c>_mirrorKey</c> 已是本会话时追加 —— 没建立镜像的会话没必要为它维护内存副本
    /// (程序化调用方 / 子 Agent 根本不读历史).</para>
    /// </summary>
    private void AppendToMirror(string dbKey, IReadOnlyList<MEAI.ChatMessage> written)
    {
        if (written.Count == 0) return;

        lock (_mirrorGate)
        {
            if (_mirrorKey != dbKey) return;

            _mirror.AddRange(written);

            var cap = MirrorCapacity;
            if (_mirror.Count > cap) _mirror.RemoveRange(0, _mirror.Count - cap);
        }
    }

    /// <summary>作废镜像(删会话 / 会话被切走时调).</summary>
    private void ClearMirror(string? dbKey = null)
    {
        lock (_mirrorGate)
        {
            if (dbKey is not null && _mirrorKey != dbKey) return;
            _mirrorKey = null;
            _mirrorReads = 0;
            _mirror.Clear();
        }
    }

    /// <summary>
    /// 单条消息的真实字符成本(2026-11-15 P0):正文 Text + 工具回执 Result.
    /// ★ 旧口径只算 <c>m.Text</c>,而 tool 消息的正文在 FunctionResultContent.Result 里,
    ///   Text 是空的 ⇒ 一整轮 20 次工具回执被算成 0 字符,字符预算永不触发裁剪
    ///   (真机 `ContextBudget/20261115.log` 全程 dropped=0 就是这个原因).
    /// </summary>
    private static int MessageCost(MEAI.ChatMessage message, int overhead = 0)
    {
        // ★★★ 2026-12-04（P1-6）：按**估算 token** 记账，不再按字符。
        //   用 TokenEstimator（分段加权 + 按模型 EWMA 校准）而不是固定 0.6：
        //   同一段历史在"中文方案"和"日志片段"里的真实占用差 2~3 倍，
        //   按字符算出来的预算在两种内容下根本不是同一把尺子。
        var tokens = TokenEstimator.Estimate(message.Text);
        foreach (var content in message.Contents)
            if (content is MEAI.FunctionResultContent result)
                tokens += TokenEstimator.Estimate(ResultText(result.Result));
        return tokens + overhead;
    }

    /// <summary>
    /// 把一条消息渲染成**笔记文本**(轮换出去的那段).
    /// <para>刻意带角色前缀与截断:笔记是给人/模型读的原文摘录,不是可以无限膨胀的归档;
    /// 每条 4000 字上限足以保留"当时说了什么",又不至于让一份笔记塞满磁盘.</para>
    /// </summary>
    internal static string RenderForNote(MEAI.ChatMessage message, int maxChars = 4_000)
    {
        if (message is null) return "";

        var text = message.Text ?? "";
        if (string.IsNullOrWhiteSpace(text))
        {
            // 只有工具结果的 assistant/tool 消息:用工具名占位,别让这段完全丢意义
            var tool = message.Contents.OfType<MEAI.FunctionResultContent>().FirstOrDefault();
            if (tool is not null)
                text = "[工具结果 " + (tool.CallId ?? "") + "] " + (ResultText(tool.Result) ?? "");
        }

        if (string.IsNullOrWhiteSpace(text)) return "";

        var role = message.Role.ToString().ToLowerInvariant();
        var body = text.Length <= maxChars ? text : text[..maxChars] + "…（单条过长已截断）";
        return $"**{role}**：{body}";
    }

    /// <summary>与 TrimToBudget 同口径的字符数(不含元数据开销).</summary>
    private static int CountTokens(IEnumerable<MEAI.ChatMessage> messages)
    {
        return messages.Sum(m => MessageCost(m));
    }

    // ── ★★★ 2026-12-02（C2）：主动提前轮换 ─────────────────────────────────────

    /// <summary>
    /// 找"提前轮换"的切点（纯函数，便于单测钉住边界）。
    ///
    /// <para><b>规则</b>：总量达到 <paramref name="triggerPercent"/>% 预算时，从最旧开始
    /// **按整轮**（一条 user 起一轮）丢弃，直到剩余 ≤ 目标比例（触发比例 − 25% 滞回）。
    /// 返回切点下标；0 = 不轮换。</para>
    ///
    /// <para><b>四道保护</b>（缺一条都会变成"聊到一半忘了前面"的新形态）：</para>
    /// <list type="number">
    /// <item>至少留 2 轮：只留最后一轮等于把对话清空，模型会答非所问；</item>
    /// <item>丢掉的量不足 <see cref="Core.Context.WindowRotation.MinDroppedChars"/> 就不轮换
    ///   —— 桩本身也要占预算，几百字的旧消息留桩是负收益；</item>
    /// <item>切点只落在 user 消息上 ⇒ tool_call 与 tool 结果天然成对，
    ///   不必依赖 <see cref="TrimToBudget"/> 的配对补偿去救场；</item>
    /// <item>比例 100 = 关闭，行为退回旧实现。</item>
    /// </list>
    /// </summary>
    internal static int FindEarlyRotationCut(
        IReadOnlyList<MEAI.ChatMessage> messages, int tokenBudget, int triggerPercent,
        out int droppedChars, out int droppedTurns)
    {
        droppedChars = 0;
        droppedTurns = 0;

        if (messages is null || messages.Count == 0 || tokenBudget <= 0) return 0;
        if (triggerPercent >= AiModelLimits.HistoryRotationDisabled) return 0;

        const int perMessageOverhead = 4;

        // 前缀和：算"丢掉前 k 条是多少字符"要 O(1)，否则每试一个切点都全量重算
        var prefix = new long[messages.Count + 1];
        for (int i = 0; i < messages.Count; i++)
            prefix[i + 1] = prefix[i] + MessageCost(messages[i], perMessageOverhead);

        long total = prefix[messages.Count];
        if (total < (long)tokenBudget * triggerPercent / 100) return 0;

        var targetPercent = AiModelLimits.HistoryRotationTargetPercent(triggerPercent);
        long target = (long)tokenBudget * targetPercent / 100;

        var turns = new List<int>();
        for (int i = 0; i < messages.Count; i++)
            if (messages[i].Role == MEAI.ChatRole.User) turns.Add(i);

        const int MinKeepTurns = 2;
        if (turns.Count <= MinKeepTurns) return 0;

        int cut = 0;
        int droppedTurnCount = 0;

        // 候选切点 = 第 2..n-1 条 user 消息的下标（切在它前面 = 丢掉前面那些整轮）
        for (int t = 1; t <= turns.Count - MinKeepTurns; t++)
        {
            cut = turns[t];
            droppedTurnCount = t;
            if (total - prefix[cut] <= target) break;
        }

        if (cut <= 0) return 0;
        if (prefix[cut] < Core.Models.AiModelLimits.EstimateTokens(Core.Context.WindowRotation.MinDroppedChars)) return 0;

        droppedChars = (int)Math.Min(int.MaxValue, prefix[cut]);
        droppedTurns = droppedTurnCount;
        return cut;
    }

    /// <summary>一次提前轮换的结果（日志/测试用；<see cref="Cut"/> = 0 表示没轮换）。</summary>
    internal readonly record struct EarlyRotation(
        int Cut, int DroppedTurns, string? NoteId, int CharsBefore, int CharsAfter);

    /// <summary>
    /// 执行一次提前轮换：转存 + 头部留桩。**任何一步失败都原样返回**
    /// （轮换是优化，不能让"优化没做成"变成"这一轮没历史"）。
    ///
    /// <para>抽成静态是为了可测：不用造一个真的 <c>VectorStore</c> 就能钉住
    /// "切点、桩、笔记 id、字符变化"四件事。</para>
    /// </summary>
    internal static List<MEAI.ChatMessage> ApplyEarlyRotation(
        List<MEAI.ChatMessage> messages, int tokenBudget, int triggerPercent,
        string? sessionKey, out EarlyRotation report)
    {
        report = default;
        if (messages is null || messages.Count == 0) return messages ?? [];

        int cut = FindEarlyRotationCut(messages, tokenBudget, triggerPercent, out _, out var droppedTurns);
        if (cut <= 0) return messages;

        var droppedLines = new List<string>(cut);
        for (int i = 0; i < cut; i++)
        {
            var line = RenderForNote(messages[i]);
            if (line.Length > 0) droppedLines.Add(line);
        }

        var stub = Core.Context.WindowRotation.PersistIfWorthwhile(droppedLines, sessionKey, out var note);
        if (stub is null) return messages;

        var kept = messages.GetRange(cut, messages.Count - cut);
        var withStub = new List<MEAI.ChatMessage>(kept.Count + 1)
        {
            new(MEAI.ChatRole.User, stub),
        };
        withStub.AddRange(kept);

        report = new EarlyRotation(cut, droppedTurns, note?.Id, CountTokens(messages), CountTokens(withStub));
        return withStub;
    }

    /// <summary>命中阈值就提前轮换一次；否则原样返回。</summary>
    private List<MEAI.ChatMessage> RotateEarlyIfNeeded(List<MEAI.ChatMessage> messages, string? sessionKey)
    {
        try
        {
            var rotated = ApplyEarlyRotation(messages, _tokenBudget, _rotationTriggerPercent, sessionKey, out var report);
            if (report.Cut > 0)
            {
                Middlewares.ContextBudgetMeter.RecordRotation(
                    _rotationTriggerPercent,
                    AiModelLimits.HistoryRotationTargetPercent(_rotationTriggerPercent),
                    report.CharsBefore, report.CharsAfter, report.DroppedTurns, report.NoteId,
                    _modelName);
            }
            return rotated;
        }
        catch
        {
            return messages;
        }
    }

    /// <summary>
    /// 按字符预算裁剪历史:从**最新**往回累加,累到超预算就停,更旧的整段丢掉.
    /// 至少保留最后一条(否则模型连本轮上下文都没有).
    ///
    /// 抽成纯函数是为了可测:这条规则一旦写错,表现是"聊到一半忘了前面",
    /// 在 UI 上极难复现,只能靠单测钉住边界.
    /// </summary>
    internal static List<MEAI.ChatMessage> TrimToBudget(
        List<MEAI.ChatMessage> messages, int tokenBudget, string? sessionKey = null)
    {
        if (messages == null || messages.Count == 0) return messages ?? [];

        const int perMessageOverhead = 4;   // 角色/元数据的大致常量开销
        int budget = tokenBudget;
        int keepFrom = messages.Count;

        for (int i = messages.Count - 1; i >= 0; i--)
        {
            int cost = MessageCost(messages[i], perMessageOverhead);
            // 已经装了至少一条,且再装就超预算 → 停(更旧的全部不要)
            if (budget - cost < 0 && keepFrom < messages.Count) break;
            budget -= cost;
            keepFrom = i;
        }

        // ★★★ 2026-11-15(移植 pi 的 findCutPoint 铁律:切点绝不落在 toolResult 上):
        //   本方法只按字符数算账,它不知道 OpenAI 协议要求 tool_calls 与 tool 消息按 CallId 成对.
        //   保留窗口若正好从一条 tool 结果开始,那条结果的调用已被切走 ⇒ 端点 400
        //   (invalid tool_call_id),或模型把这个结果当成凭空出现的事实.
        //   修法:把切点往前挪到发起该调用的 assistant 消息,多留一条换配对完整.
        //   这是主语义(按字符预算裁剪)之上的补偿规则:没超预算时一行都不动.
        //
        // ★★★ 2026-11-16(二次深挖,真 bug):**这个前挪必须有上限**.
        //   旧写法 `while (keepFrom > 0 && messages[keepFrom].Role == Tool) keepFrom--;`
        //   一路走到第一条非 tool 消息 —— 而并行工具调用会产生
        //   `assistant(tool_calls) + tool × N`(N 可到 10+,每条回执上限 8000 字符).
        //   切点落在这串 tool 中间时,它把**整批回执**全拖回窗口:
        //   实测预算 2235 字,实际装了 5614 字,最坏可达 8 万字 —— 字符预算形同虚设,
        //   而且越需要省 token 的场景越先被撑爆(上下文超限 / 账单暴涨).
        //
        //   现在的语义:
        //     · 前挪代价 ≤ <c>max(tokenBudget, 8000)</c> ⇒ 照旧前挪,配对完整,零信息损失;
        //     · 超出 ⇒ **保留按字符算出的切点**,头部会是一串孤儿 tool 结果.
        //       这不是放手不管:`ToolCallPairGuard` 在每个请求前跑,它删的正是
        //       "结果找不到对应调用"的那一侧 ⇒ 发出去的 transcript 依然合法.
        //       拿掉几个装不下的回执,好过为一个批次把整个预算作废.
        //   ★ 额度取 max(budget, 8000) 而不是 budget/4:一个工具批次的量级就是万级,
        //     给太小会让常见的"6~8 个并行读文件"也退化成丢结果.
        int pairRetreatCap = Math.Max(tokenBudget, 8_000);
        {
            int fullRetreat = keepFrom;
            while (fullRetreat > 0 && messages[fullRetreat].Role == MEAI.ChatRole.Tool)
                fullRetreat--;

            if (fullRetreat != keepFrom)
            {
                int retreatExtra = 0;
                for (int i = keepFrom - 1; i >= fullRetreat; i--)
                    retreatExtra += MessageCost(messages[i], perMessageOverhead);

                if (retreatExtra <= pairRetreatCap) keepFrom = fullRetreat;
            }
        }

        // ★★★ 2026-11-15(P2,K5):再往前对齐到**本轮用户消息**,让窗口从"一轮的开头"开始.
        //
        //   <para>为什么值得多花这点预算:一次用户提问会触发 N 次服务调用(N 个工具轮),
        //   每次都重新裁剪同一份历史.若切点落在"某一轮的内部",那么**每多一轮工具调用,
        //   消息数组的起点就往前挪一条** ⇒ 前缀缓存从第 0 条就失效,与 K5 描述一致.
        //   对齐到用户消息后,同一次提问内的 N 次调用**切点完全相同**(那一段没有新用户消息进来,
        //   只有 assistant/tool 追加在尾部),前缀变稳定;跨提问时才移动一次.</para>
        //
        //   <para>代价有上限:往前找的过程中额外多装的字符最多到
        //   <c>max(tokenBudget/4, 200)</c>;超过就放弃对齐,保留按字符算出的切点 ——
        //   宁可中途切,也不能因为"对齐"把一整轮几十万字符的工具回执全塞回去.
        //   ★ 地板取 200(一条短消息的量)而不是更大:小预算场景(测试 / 调参)下
        //     放大对齐额度会让"预算 200 实际装 500"这种失真出现,预算就不可信了.</para>
        if (keepFrom > 0 && messages[keepFrom].Role != MEAI.ChatRole.User)
        {
            int alignExtraCap = Math.Max(tokenBudget / 4, 200);
            int extra = 0;
            int candidate = keepFrom;

            while (candidate > 0)
            {
                candidate--;
                extra += MessageCost(messages[candidate], perMessageOverhead);

                // ★ 先判代价再判命中:否则"这一轮的用户消息刚好在很前面"时,
                //   会把整段超预算的历史拖回来(实测一轮 2 万字的工具回执就能撑爆).
                if (extra > alignExtraCap) break;

                if (messages[candidate].Role == MEAI.ChatRole.User)
                {
                    keepFrom = candidate;   // 找到了这一轮的开头
                    break;
                }
            }
        }

        if (keepFrom <= 0) return messages;

        var kept = messages.GetRange(keepFrom, messages.Count - keepFrom);

        // ★★★ 2026-11-18(审计第 9 条):**窗口轮换** —— 被裁掉的旧段落不再凭空消失.
        //   这一步只改"丢掉的那段去哪",**不动保留集**:上面所有切点规则(配对补偿,
        //   本轮用户消息对齐)算出来什么就是什么,所以不会引入"忘了前面"的新形态.
        //   桩只有一句话,代价 ≤ 300 字;存不进 / 太小 / 没给会话键 ⇒ 原样返回,行为与旧实现一致.
        var droppedLines = new List<string>(keepFrom);
        for (int i = 0; i < keepFrom; i++)
        {
            var line = RenderForNote(messages[i]);
            if (line.Length > 0) droppedLines.Add(line);
        }

        var stub = Core.Context.WindowRotation.PersistIfWorthwhile(droppedLines, sessionKey);
        if (stub is null) return kept;

        var withStub = new List<MEAI.ChatMessage>(kept.Count + 1)
        {
            new(MEAI.ChatRole.User, stub),
        };
        withStub.AddRange(kept);
        return withStub;
    }

    protected override async ValueTask StoreChatHistoryAsync(InvokedContext context, CancellationToken cancellationToken = default)
    {
        var state = this._sessionState.GetOrInitializeState(context.Session);

        var collection = this._vectorStore.GetCollection<string, ChatHistoryItem>("ChatHistory");

        await collection.EnsureCollectionExistsAsync(cancellationToken);

        // ★★★ 2026-11-15(P1):落库前先过存储过滤——RAG/检索类 Provider 注入的文档段落
        //   不该被当成"用户说过的话"永久回放(详见 _storageFilter 的说明).
        //   ResponseMessages 不过滤:那是模型自己的产出,来源必然是 External.
        var requestMessages = _storageFilter(context.RequestMessages).ToList();
        var allNewMessages = requestMessages.Concat(context.ResponseMessages ?? []).ToList();

        // 全被过滤掉时不写空批(UpsertAsync 传空集合语义未定义,日志侧也没必要记一行 0 条)
        if (allNewMessages.Count == 0) return;

        // ★★★ 2026-12-11(P1 治本):给 assistant 的时效性结论加快照标注后再落库.
        //   源头问题:bot 反复把"最新版本=V2.38.261012"当裸事实写进历史,KB 更新后
        //   模型仍被旧结论锚定.禁用历史太粗暴;正确做法是写入时标明"这是一时快照".
        //   ★ 只标 assistant 消息,且投影成新对象 —— 不动原消息(本轮给用户的回复不受影响).
        //   ★ MessageText(对账/日志用)保持原文,只有 SerializedMessage 里给模型读的 Text 加注.
        var now = DateTimeOffset.Now;
        // ★ 标注逻辑抽在 SnapshotMarker（纯函数、可单测）；这里只管调用。
        //   MEAI 新版 ChatMessage 正文在 Contents 里的 TextContent —— 不是 x.Text。
        var toStore = allNewMessages.Select(x => SnapshotMarker.ApplyToMessage(x, now)).ToList();

        // ★★★ 2026-11-15(P1,C5):整批共用同一个基准序号,批内按下标递增.
        //   为什么需要它:下面每条记录各自 `DateTimeOffset.Now`,同批次同毫秒很常见,
        //   而读取侧只能按 Timestamp 排序 ⇒ 同毫秒内的相对次序不确定(见 ChatHistoryItem.Seq 的说明).
        //   ★★ 2026-11-16(二次深挖):基准改成**进程级自增**,不再是"本批 ms×1000".
        //     旧写法两批落在同一毫秒时会产出**重复 Seq**(各自从 base+0 开始),
        //     而重复值的 tiebreak 又退化成"由存储引擎决定"——正好是 C5 要消灭的那个不确定性.
        //     工具密集的一轮里两次落库相隔 <1ms 并不罕见.自增计数器单调,跨批唯一,
        //     种子取当前毫秒×1000 保证重启后仍然大于历史值(老数据按写入时间有更大的 Seq).
        await collection.UpsertAsync(allNewMessages.Select((original, i) =>
        {
            // 给模型读的是标注版(MessageText 与日志仍用原文,口径不变)
            var x = toStore[i];

            // 如果消息本身没有 CreatedAt,在此处补上,这样序列化的 JSON 里也会带上时间
            if (x.CreatedAt == null)
            {
                x.CreatedAt = DateTimeOffset.Now;
            }

            return new ChatHistoryItem()
            {
                Key = $"{Guid.NewGuid():N}",
                Timestamp = DateTimeOffset.Now, // 使用消息的时间戳
                Seq = NextSeq(),                // 进程内单调唯一(同毫秒内的唯一次序依据)
                SessionId = state.SessionDbKey,
                SerializedMessage = JsonSerializer.Serialize(x, _jsonoptions),
                MessageText = original.Text     // ★ 对账/日志用原文 —— 标注只进模型读的那份
            };
        }), cancellationToken);

        // ★★ H2:写库成功后把这一批追加进镜像(我们就是唯一写入方 ⇒ 镜像与库同步前进).
        //   放在 Upsert 之后:写失败会抛出去,镜像就不会被错误推进.
        AppendToMirror(state.SessionDbKey, allNewMessages);

        // ★★★ 2026-11-15(P1):消息正文也写一份到会话日志.
        //   **旁路**:放在 Upsert 之后,整段 try 包住——日志写失败绝不能影响历史落库.
        //   只传"本轮新增的消息"(RequestMessages + ResponseMessages),与向量库同语义,
        //   所以两边条数应当一致;这也是 P1 之后对账可以逐条比正文的前提.
        RecordMessagesToSessionLog(state.SessionDbKey, allNewMessages);
    }

    /// <summary>
    /// ★★ 2026-11-16(二次深挖):进程内单调唯一的 Seq 发号器.
    ///
    /// <para>为什么不用"本批 UnixMs × 1000 + 批内下标":两批落在同一毫秒时会各自从 base+0 开始,
    /// 产出**重复 Seq**,而重复值的 tiebreak 又退化成"由存储引擎决定" —— 正是 C5 要消灭的不确定性.
    /// 工具密集的一轮里两次落库相隔不到 1ms 并不罕见.</para>
    ///
    /// <para>种子取进程启动时的 <c>UnixMs × 1000</c>:重启后发号仍大于历史行
    /// (老行按写入时间有更大的 Seq),新老混排不会倒挂.</para>
    /// </summary>
    private static long _seqSeed = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() * 1000;
    private static long NextSeq() => Interlocked.Increment(ref _seqSeed);

    private void RecordMessagesToSessionLog(string dbKey, IReadOnlyList<MEAI.ChatMessage> messages)
    {
        if (_uiSessionIdProvider is null || messages.Count == 0) return;

        try
        {
            var sessionId = _uiSessionIdProvider();
            if (string.IsNullOrWhiteSpace(sessionId)) return;

            AgentSessionLog.RecordMessages(sessionId, dbKey, ToSnapshots(messages));
        }
        catch { /* 旁路日志失败不影响主流程 */ }
    }

    /// <summary>
    /// ★★★ 2026-11-15(补修):把消息转成日志快照.**不能只取 <c>m.Text</c>**——
    /// tool 消息的正文在 <see cref="MEAI.FunctionResultContent.Result"/> 里,<c>Text</c> 是空的.
    /// 实测代价:一整轮 20 次工具调用的回执全部丢失,日志只剩 9KB(真实内容近百 KB),
    /// 用户界面上看到的"已写入工作记忆:…"在日志里查不到.
    /// </summary>
    internal static List<MessageSnapshot> ToSnapshots(IReadOnlyList<MEAI.ChatMessage> messages)
    {
        var snapshots = new List<MessageSnapshot>(messages.Count);

        foreach (var m in messages)
        {
            var callIds = new List<string>();
            var resultParts = new List<string>();

            foreach (var content in m.Contents)
            {
                switch (content)
                {
                    case MEAI.FunctionCallContent call when !string.IsNullOrWhiteSpace(call.CallId):
                        callIds.Add(call.CallId);
                        break;

                    case MEAI.FunctionResultContent result:
                        var text = ResultText(result.Result);
                        if (!string.IsNullOrWhiteSpace(text)) resultParts.Add(text);
                        // 结果消息也记下它回答的是哪个调用:迁移/回放时靠它配对,不必再猜
                        if (!string.IsNullOrWhiteSpace(result.CallId) && !callIds.Contains(result.CallId))
                            callIds.Add(result.CallId);
                        break;
                }
            }

            var body = !string.IsNullOrWhiteSpace(m.Text)
                ? m.Text
                : resultParts.Count > 0 ? string.Join("\n", resultParts) : null;

            // ★ schema 3(2026-11-15):完整消息原文随快照落盘——日志从此具备**回放资格**.
            //   用与向量库同一套 _jsonoptions,两边字节级一致:哪天切"日志为唯一真源",
            //   反序列化出来的对象与今天从库里读到的完全等价.
            //   注意这里必须在 CreatedAt 已补齐之后调(StoreChatHistoryAsync 先 Upsert 再记录,
            //   Upsert 时已给 x.CreatedAt 赋值).
            snapshots.Add(new MessageSnapshot(m.Role.Value, body, callIds,
                JsonSerializer.Serialize(m, _jsonoptions)));
        }

        return snapshots;
    }

    private static string? ResultText(object? result) => result switch
    {
        null => null,
        string s => s,
        System.Text.Json.JsonElement je => je.ValueKind == System.Text.Json.JsonValueKind.String
            ? je.GetString()
            : je.GetRawText(),
        _ => JsonSerializer.Serialize(result),
    };

    /// <summary>
    /// 删除一个会话在向量库里的全部历史,返回删除行数.
    ///
    /// <para>★★ 2026-11-15:原来 <c>top: 500</c> 一把梭——超过 500 行的长会话**删不干净**,
    /// 剩下的就是"库孤儿键"(UI 上会话没了,数据还躺在库里).改成循环分页:
    /// 删一批,再查一批,直到查不出为止.上限 200 页(10 万行)是防御:
    /// 真有那么多说明删除没生效,宁可停也别死循环.</para>
    /// </summary>
    /// <summary>
    /// 截断：删掉本会话在 <paramref name="boundary"/> **之后**落库的消息（2026-11-29，时间旅行/回退）。
    ///
    /// <para><b>为什么必须有这一步</b>：会话树（`session/leaf`）只决定"日志侧的当前分支"，
    /// 而模型每轮读的是**向量库**（<c>RequirePerServiceCallChatHistoryPersistence=true</c> 时
    /// 每次服务调用前都读一次）。只切游标不删库 = 界面回退了、模型还记得被回退掉的内容，
    /// 用户会看到"它怎么还在说刚才那段"。</para>
    ///
    /// <para>时间比较放在**客户端**做：不同连接器对 <c>DateTimeOffset</c> 的过滤支持不一致
    /// （有的直接抛"不支持该表达式"），交给本地判断最稳，代价是一次全量读（单会话行数有限）。</para>
    /// </summary>
    /// <returns>删掉的行数。</returns>
    public async Task<int> TruncateAfterAsync(string sessionDbKey, DateTimeOffset boundary,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(sessionDbKey)) return 0;

        var collection = _vectorStore.GetCollection<string, ChatHistoryItem>("ChatHistory");
        await collection.EnsureCollectionExistsAsync(cancellationToken);

        var keys = new List<string>();
        await foreach (var item in collection
            .GetAsync(x => x.SessionId == sessionDbKey, ScanLimit, cancellationToken: cancellationToken)
            .WithCancellation(cancellationToken))
        {
            if (item.Key is null) continue;
            if (item.Timestamp is { } ts && ts > boundary) keys.Add(item.Key);
        }

        if (keys.Count > 0)
            await collection.DeleteAsync(keys, cancellationToken);

        // 镜像与压缩记忆都跨请求缓存：不一起清，"回退"在下一轮就会被它们复活
        ClearMirror(sessionDbKey);
        _compactionMemo.Clear();
        _memoLoggedKey = null;

        return keys.Count;
    }

    /// <summary>
    /// 克隆：把本会话现有消息复制到另一个 dbKey（2026-11-29，Esc Esc 分叉）。
    ///
    /// <para>为什么不能只复制日志：模型读的是库（见 <see cref="TruncateAfterAsync"/>）。
    /// 新会话换了 <c>SessionDbKey</c> 却库里空空，模型会"忘了刚才聊了什么" ——
    /// 分叉出来的会话必须自带那份前缀。</para>
    /// </summary>
    /// <returns>复制过去的行数。</returns>
    public async Task<int> CloneToAsync(string sessionDbKey, string targetDbKey,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(sessionDbKey) || string.IsNullOrWhiteSpace(targetDbKey)) return 0;
        if (string.Equals(sessionDbKey, targetDbKey, StringComparison.Ordinal)) return 0;

        var collection = _vectorStore.GetCollection<string, ChatHistoryItem>("ChatHistory");
        await collection.EnsureCollectionExistsAsync(cancellationToken);

        var copies = new List<ChatHistoryItem>();
        await foreach (var item in collection
            .GetAsync(x => x.SessionId == sessionDbKey, ScanLimit, cancellationToken: cancellationToken)
            .WithCancellation(cancellationToken))
        {
            if (string.IsNullOrWhiteSpace(item.SerializedMessage)) continue;

            copies.Add(new ChatHistoryItem
            {
                // 主键必须重新分配：两边之后各自追加，共用主键会互相覆盖
                Key = $"{Guid.NewGuid():N}",
                SessionId = targetDbKey,
                Timestamp = item.Timestamp,
                Seq = NextSeq(),
                SerializedMessage = item.SerializedMessage,
                MessageText = item.MessageText,
            });
        }

        foreach (var batch in copies.Chunk(200))
            await collection.UpsertAsync(batch, cancellationToken);

        // 新键的镜像/记忆都还没有内容；显式清一次，避免读到上个进程留下的同名字符串
        ClearMirror(targetDbKey);
        return copies.Count;
    }

    /// <summary>全量扫描上限（单会话行数远低于此；回退/克隆都是一次性操作，不做分页）。</summary>
    private const int ScanLimit = 4000;

    public async Task<int> DeleteSessionHistoryAsync(string sessionDbKey, CancellationToken cancellationToken = default)
    {
        var collection = _vectorStore.GetCollection<string, ChatHistoryItem>("ChatHistory");

        const int pageSize = 500;
        const int maxPages = 200;
        var deleted = 0;

        for (var page = 0; page < maxPages; page++)
        {
            var keys = new List<string>(pageSize);
            var records = collection.GetAsync(
                filter: x => x.SessionId == sessionDbKey,
                top: pageSize,
                cancellationToken: cancellationToken);

            await foreach (var record in records.WithCancellation(cancellationToken))
            {
                if (record.Key != null) keys.Add(record.Key);
            }

            if (keys.Count == 0) break;
            await collection.DeleteAsync(keys, cancellationToken);
            deleted += keys.Count;
        }

        // ★★ H2:这个键的数据已经清了,镜像留着就是"幽灵历史"(模型会看见已删的对话).
        ClearMirror(sessionDbKey);

        // ★ 同理:压缩记忆若留着,下一次读会把"已删会话的摘要"当成头部拼进新历史.
        _compactionMemo.Clear();
        _memoLoggedKey = null;

        // ★★★ 2026-11-15(H4):库行删干净了,但旁路产物还在盘上——
        //   `<sid>.jsonl`(事件)/ `<sid>.messages.jsonl`(消息正文,长会话数 MB)/
        //   `logs/goals/<sid>.json`(轮次预算).旧实现只删库 ⇒ 用户视角"会话删了磁盘还在涨",
        //   而且旧 sid 一旦被复用,新会话会读到别人的目标预算.
        //   清理是旁路(内部全包异常),失败绝不影响"删除会话"这个主操作的结果.
        try
        {
            var uiSessionId = Core.Services.AgentSessionLog.FindSessionIdByDbKey(sessionDbKey);
            if (!string.IsNullOrWhiteSpace(uiSessionId))
            {
                var files = Core.Services.AgentSessionLog.PurgeArtifacts(uiSessionId);
                _logService?.AddLog("AgentHistory",
                    $"已清理会话旁路产物 {files} 个（sid={uiSessionId}）", "notice");
            }
        }
        catch { /* 旁路清理失败不影响删除结果 */ }

        return deleted;
    }

    /// <summary>UI 历史重建.★ H3:默认条数与模型回放**同一口径**(<paramref name="limit"/> &lt;= 0 即用 Provider 的).</summary>
    public async Task<List<MEAI.ChatMessage>> GetChatHistoryAsync(string sessionDbKey, int limit = 0)
    {
        // ★★ 2026-11-15(P3,H3):旧默认值是写死的 50,而模型回放是 `_messageLimit`(默认 60)
        //   ⇒ UI 比模型少 10 条,用户"我明明看到它说过"的争议就从这 10 条来.
        //   现在默认跟随 Provider 的配置:一个来源,一个口径.
        if (limit <= 0) limit = _messageLimit;

        // ★ 2026-11-15:UI 历史重建与模型回放走**同一个来源开关**——
        //   否则 source=log 时模型记得的事和 UI 显示的事可能来自两本账.
        if (Source == HistorySource.Log)
        {
            var fromLog = TryLoadFromLog(sessionDbKey);
            if (fromLog is not null)
                return fromLog.Count > limit
                    ? fromLog.Skip(fromLog.Count - limit).ToList()
                    : fromLog;
        }

        var collection = this._vectorStore.GetCollection<string, ChatHistoryItem>("ChatHistory");

        // 从 SQLite 中查询(先取最近的 N 条,再在内存里恢复成时间升序)
        var records = await collection
            .GetAsync(
                x => x.SessionId == sessionDbKey,
                limit,
                new() { OrderBy = x => x.Descending(y => y.Timestamp) })
            .ToListAsync();

        // ★★★ 2026-11-15(P1,C5):同毫秒内按 Seq 定序,再恢复时间顺序.
        //   旧写法是 `messages.Reverse()`:它假设"Descending(Timestamp) 取回的 N 条"内部次序
        //   与时间严格相反.但同批次的多条记录 Timestamp 常常**完全相同**(逐条 Now 的精度不够),
        //   此时 Reverse 出来的次序由存储引擎决定 ⇒ 偶发的"tool 结果排到调用前面"(端点 400).
        //   现在先按 (Timestamp, Seq) 升序重排:Seq 为 0 的老数据(且 Timestamp 相同)行为不变,
        //   新数据精确到条.★ 排序键在 ChatHistoryItem 上,所以必须**先排再反序列化**.
        var ordered = records
            .OrderBy(x => x.Timestamp)
            .ThenBy(x => x.Seq)
            .ToList();

        var messages = new List<MEAI.ChatMessage>(ordered.Count);
        foreach (var record in ordered)
        {
            var msg = JsonSerializer.Deserialize<MEAI.ChatMessage>(record.SerializedMessage!)!;

            // ✨ 如果消息对象里的 CreatedAt 是 null,用数据库记录的 Timestamp 补上
            if (msg.CreatedAt == null && record.Timestamp != null)
                msg.CreatedAt = record.Timestamp;

            messages.Add(msg);
        }

        return messages;
    }


    /// <summary>
    /// Represents the per-session state stored in the <see cref="AgentSession.StateBag"/>.
    /// </summary>
    public sealed class State
    {
        public State(string sessionDbKey)
        {
            this.SessionDbKey = sessionDbKey ?? throw new ArgumentNullException(nameof(sessionDbKey));
        }
        public string SessionDbKey { get; }
    }

    /// <summary>
    /// The data structure used to store chat history items in the vector store.
    /// </summary>
    private sealed class ChatHistoryItem
    {
        [VectorStoreKey]
        public string? Key { get; set; }

        [VectorStoreData]
        public string? SessionId { get; set; }

        [VectorStoreData]
        public DateTimeOffset? Timestamp { get; set; }

        /// <summary>
        /// 会话内单调递增的序号 —— **同毫秒内的唯一排序依据**.
        ///
        /// <para>★★★ 2026-11-15(P1,C5):只靠 <see cref="Timestamp"/> 排序是不够的.
        /// 一次 <c>StoreChatHistoryAsync</c> 会把整批消息逐条 <c>DateTimeOffset.Now</c> 打戳,
        /// 而这个 API 的精度在同一批次里经常给出**相同毫秒**;再叠加
        /// <c>Descending(Timestamp)</c> + <c>Reverse()</c>,同毫秒内的相对次序就取决于
        /// 存储引擎的返回顺序 —— 表现为"tool 结果排到发起它的 assistant 消息之前",
        /// 端点报 invalid tool_call_id(400),或者模型把结果当成凭空出现的事实.</para>
        ///
        /// <para><b>取值</b>:<c>Unix 毫秒 × 1000 + 批内下标</c>.这样它自身就带时间序,
        /// 老数据(该列为 0)与新记录混排时仍按 Timestamp 为主键,Seq 只做同毫秒的补充,
        /// 所以**值不需要迁移**:老会话继续走 Timestamp,新会话精确到条.</para>
        ///
        /// <para>★★★ <b>但表结构要迁移</b>(2026-11-15 真机崩过一次,别说"无需迁移"):
        /// <c>EnsureCollectionExistsAsync</c> 只建不改,老库的 ChatHistory 表没有这一列 ⇒
        /// 每次读历史都报 <c>no such column: "Seq"</c>,表现为**每条消息都崩**.
        /// 迁移在 <c>AgentFactory</c> 建库前由 <c>ChatHistorySchema.Migrate</c> 做
        /// (ALTER TABLE ADD COLUMN,绝不删库——那是用户的聊天记录).</para>
        /// </summary>
        [VectorStoreData]
        public long Seq { get; set; }

        [VectorStoreData]
        public string? SerializedMessage { get; set; }

        [VectorStoreData]
        public string? MessageText { get; set; }
    }
}

