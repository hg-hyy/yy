namespace Core.Models;

using System.Collections.ObjectModel;
using System.ComponentModel;

public class ChatItem : BindableBase
{
    public ChatItem()
    {
        // 附件集合变化时要刷新 HasAttachments（气泡里的附件条靠它显隐）
        _attachments.CollectionChanged += (_, _) => RaisePropertyChanged(nameof(HasAttachments));
    }

    private string _role = string.Empty;
    public string Role
    {
        get => _role;
        set
        {
            if (SetProperty(ref _role, value))
            {
                RaisePropertyChanged(nameof(IsUser));
            }
        }
    }

    private string _sessionId = string.Empty;
    public string SessionId
    {
        get => _sessionId;
        set => SetProperty(ref _sessionId, value);
    }

    /// <summary>
    /// ★ 2026-10-21：本消息附带的文件/截图。
    /// **不要**把它们拼进 <see cref="Content"/> —— 会被 markdig 当链接引用定义吞掉（见 <see cref="ChatAttachment"/>）。
    /// UI 用独立的附件条渲染；发送侧则从本集合取路径。<see cref="SessionStore"/> 直接 JSON 序列化本集合。
    /// </summary>
    private readonly ObservableCollection<ChatAttachment> _attachments = new();
    public ObservableCollection<ChatAttachment> Attachments
    {
        get => _attachments;
        set
        {
            // 保持集合实例不变（XAML 绑定与 CollectionChanged 订阅都挂在它上面），
            // 只替换内容；JSON 反序列化走这条路径也能正确回填。
            _attachments.Clear();
            if (value == null) return;
            foreach (var a in value) _attachments.Add(a);
        }
    }

    public bool HasAttachments => _attachments.Count > 0;

    private string _content = string.Empty;
    /// <summary>
    /// 消息正文的**数据真源**（复制 / 导出 / 落库 / 历史回放都读它）。
    /// ★ 2026-11-15 P0：流式期间它照常更新，但排版真源 <see cref="RenderedMarkdown"/>
    /// 不跟着变 —— 否则 MarkdownViewer 每 150ms 全量重建 FlowDocument（成本随长度平方增长）。
    /// </summary>
    public string Content
    {
        get => _content;
        set
        {
            if (!SetProperty(ref _content, value)) return;
            // 非流式消息（历史 / 系统 / 用户）排版必须立刻跟上；AI 流式气泡等结束态再切。
            if (!_isStreaming || !string.Equals(_role, "AI", StringComparison.Ordinal))
                RenderedMarkdown = value;
        }
    }

    /// <summary>
    /// 流式期间的轻量纯文本预览：已剥掉 Markdown 标记（不是原始 `**星号**` 源码），
    /// 用 TextBlock 渲染，避免 FlowDocument 重解析。结束时整体让位给 MarkdownViewer。
    /// </summary>
    private string _streamingText = string.Empty;
    public string StreamingText
    {
        get => _streamingText;
        set => SetProperty(ref _streamingText, value);
    }

    /// <summary>
    /// **排版真源**：只有非流式态才等于 <see cref="Content"/>。
    /// MarkdownViewer 只绑它 —— 一轮流式回复里它只变一次（结束时）。
    /// ★ 2026-11-16：终态首次落值时按长度自动收起（见 <see cref="AutoCollapseChars"/>）。
    /// 判据用「原值是否为空」而不是「是否已展开」——"继续生成"把同一气泡改长时不该把
    /// 用户已经展开的回复又折回去。
    /// </summary>
    private string _renderedMarkdown = string.Empty;
    public string RenderedMarkdown
    {
        get => _renderedMarkdown;
        set
        {
            var wasEmpty = string.IsNullOrEmpty(_renderedMarkdown);
            if (!SetProperty(ref _renderedMarkdown, value)) return;
            RaisePropertyChanged(nameof(ExpandedMarkdown));
            RaisePropertyChanged(nameof(CanExpand));
            if (wasEmpty && !_isStreaming && value is { Length: > AutoCollapseChars })
                IsContentExpanded = false;
        }
    }

    /// <summary>
    /// 交给 <c>MarkdownViewer.Markdown</c> 的文本：**折叠态返回空串**。
    ///
    /// <para>为什么不是直接绑 <see cref="RenderedMarkdown"/>：MarkdownViewer 的 Markdown 是 DP，
    /// set 时<b>同步</b>跑 <c>Markdown.ToFlowDocument</c>，而且 <c>Visibility=Collapsed</c>
    /// 并不能阻止绑定求值。滚动回看历史时，虚拟化每个容器复用一次就会重建一次 FlowDocument
    /// （几 KB 的回复带表格/代码块要几十~几百 ms），多条超长消息连着滚就是肉眼可见的卡顿。</para>
    ///
    /// <para>折叠态不构建 FlowDocument，只渲染 <see cref="MarkdownPlainText"/> 的纯文本预览
    /// （TextBlock，成本低一个数量级）；点"展开全文"才真正排版。代价是折叠态没有表格/代码块样式，
    /// 与流式预览一致——用户看到的就是摘要。</para>
    /// </summary>
    public string ExpandedMarkdown => _isContentExpanded ? _renderedMarkdown : string.Empty;

    /// <summary>
    /// 超过这个字符数就在终态自动收起。700 字 ≈ 18 行 ≈ 380px，
    /// 正好跨过原先 `MaxHeight=360` 硬裁的位置（实测长回复 454px 被裁 21%）。
    /// </summary>
    public const int AutoCollapseChars = 700;

    /// <summary>
    /// 正文是否展开（长回复默认收起到 ~260px）。与 UI 绑定而非让控件自持状态——
    /// 虚拟化 Recycling 会复用容器，控件状态在滚出视口后丢失（同 <see cref="IsReasoningExpanded"/>）。
    /// </summary>
    private bool _isContentExpanded = true;
    public bool IsContentExpanded
    {
        get => _isContentExpanded;
        set
        {
            if (!SetProperty(ref _isContentExpanded, value)) return;
            RaisePropertyChanged(nameof(ExpandedMarkdown));
            RaisePropertyChanged(nameof(CanExpand));
        }
    }

    /// <summary>
    /// 是否显示"展开/收起"按钮。判据是<b>规则</b>而不是渲染高度：
    /// 折叠态内容换成了纯文本预览，"有没有溢出"不再等于"原文够不够长"，
    /// 若只看渲染高度，一条被自动折叠但预览恰好不足 260px 的消息会既看不到全文也没有按钮。
    /// </summary>
    public bool CanExpand => !_isContentExpanded || _renderedMarkdown.Length > AutoCollapseChars;

    // ★ 2026-10-19：思考过程（reasoning）与正式回复分开存放。
    //   AgentService 把 TextReasoningContent / 内联思考块分流到这里，
    //   UI 以可折叠面板展示，不再混进 Content 正文。
    private string _reasoning = string.Empty;
    public string Reasoning
    {
        get => _reasoning;
        set
        {
            if (SetProperty(ref _reasoning, value))
            {
                RaisePropertyChanged(nameof(HasReasoning));
            }
        }
    }

    /// <summary>是否存在思考内容（驱动折叠面板显隐）。</summary>
    public bool HasReasoning => !string.IsNullOrWhiteSpace(_reasoning);

    /// <summary>
    /// 思考面板是否展开。与 UI 绑定而非让 Expander 自持状态——消息列表虚拟化
    /// （VirtualizingStackPanel Recycling）会复用容器，UI 状态会在滚出视口后丢失。
    /// </summary>
    private bool _isReasoningExpanded;
    public bool IsReasoningExpanded
    {
        get => _isReasoningExpanded;
        set => SetProperty(ref _isReasoningExpanded, value);
    }

    private bool _isStreaming;
    public bool IsStreaming
    {
        get => _isStreaming;
        set
        {
            // 结束流式时把已累积的完整正文交给 MarkdownViewer，只解析这一次。
            // VM 在 finally 里也会显式赋一次 RenderedMarkdown（双保险：Content 可能没变化，
            // SetProperty 去重会让「靠 Content 变一次」这条路失效）。
            if (SetProperty(ref _isStreaming, value) && !value
                && string.Equals(_role, "AI", StringComparison.Ordinal))
                RenderedMarkdown = _content;
        }
    }
    
    // ★ 2026-11-14：运行中插话（steer）的用户气泡标记。UI 据此显示「插入」角标，
    //   区别于普通排队消息——用户需要知道自己这句话是在「这一轮的中途」生效的。
    private bool _isSteer;
    public bool IsSteer
    {
        get => _isSteer;
        set
        {
            if (SetProperty(ref _isSteer, value))
                RaisePropertyChanged(nameof(SteerBadgeText));
        }
    }

    /// <summary>
    /// ★ 2026-11-14：插话是否**已被并入模型请求**（AgentSteerAppliedEvent 驱动）。
    /// 纯 UI 瞬态，不进会话快照；与 IsJumpHighlighted 同理。
    /// </summary>
    private bool _steerApplied;
    [Newtonsoft.Json.JsonIgnore]
    public bool SteerApplied
    {
        get => _steerApplied;
        set
        {
            if (SetProperty(ref _steerApplied, value))
                RaisePropertyChanged(nameof(SteerBadgeText));
        }
    }

    /// <summary>插话气泡角标文案：等待 → 已生效，用户能直接看出插话有没有被采纳。</summary>
    [Newtonsoft.Json.JsonIgnore]
    public string SteerBadgeText => !_isSteer ? ""
        : _steerApplied
            ? "↪ 已生效（模型已按这条指令调整）"
            : "↪ 已插入（将在下一个工具边界生效）";

    private bool _isTyping;
    public bool IsTyping
    {
        get => _isTyping;
        set => SetProperty(ref _isTyping, value);
    }

    /// <summary>
    /// ★ 2026-11-14：提问导航条跳转后的**短暂**高亮（用户气泡变色 + 描边）。
    /// 由 ChatPanel 的 DispatcherTimer 在约 1.5 秒后复位；视图卸载时也会清。
    /// ★ 纯 UI 瞬态，[JsonIgnore] 不进会话快照——否则「高亮那一瞬间恰好保存了历史」
    ///   会让下次加载后气泡永久亮着（那时没有任何 timer 去复位它）。
    /// ★ 状态挂在数据项而非容器上：消息列表是 Recycling 虚拟化，容器会被复用，
    ///   挂在容器上滚两屏就会亮错气泡（与 IsReasoningExpanded 同理）。
    /// </summary>
    private bool _isJumpHighlighted;
    [Newtonsoft.Json.JsonIgnore]
    public bool IsJumpHighlighted
    {
        get => _isJumpHighlighted;
        set => SetProperty(ref _isJumpHighlighted, value);
    }

    /// <summary>
    /// ★ 2026-11-16：提问导航条的「指针同步高亮」——悬浮刻度条或悬浮列表任一侧，
    /// 另一侧的同一条提问跟着亮（刻度条亮紫，列表行沿用既有 #2d2d44 悬停色）。
    /// ★ 与 <see cref="IsJumpHighlighted"/> 的关键区别：这里**不复制 ChatItem**，
    ///   <c>UserQuestionItems</c> 与 <c>Messages</c> 引用同一批实例，所以一个标志位
    ///   天然驱动两棵树；两侧各存一份状态反而会出现「一边亮一边灭」。
    /// ★ 同样是纯 UI 瞬态，[JsonIgnore] 不进快照——否则下次加载第一条就永久亮着。
    /// </summary>
    private bool _isNavigatorHighlighted;
    [Newtonsoft.Json.JsonIgnore]
    public bool IsNavigatorHighlighted
    {
        get => _isNavigatorHighlighted;
        set => SetProperty(ref _isNavigatorHighlighted, value);
    }

    /// <summary>
    /// ★ 2026-11-14（P0-2）：本轮的结构化结局提示（被截断 / 审批熔断 / 连续全拒 / 已停止 / 失败）。
    /// 旧实现把这几种情况拼成一句中文写进 <see cref="Content"/>：既污染正文（复制、判空、导出都要特判），
    /// 又没法驱动按钮。现在正文只放模型输出，提示单独一条、单独配色、可带「继续」按钮。
    /// </summary>
    private AgentNotice? _notice;
    public AgentNotice? Notice
    {
        get => _notice;
        set
        {
            if (SetProperty(ref _notice, value))
            {
                RaisePropertyChanged(nameof(HasNotice));
            }
        }
    }

    /// <summary>是否有结局提示（驱动提示条显隐）。</summary>
    public bool HasNotice => _notice != null;

    /// <summary>
    /// ★ 2026-11-14：结束原因，与 <see cref="Notice"/> 同源（AgentRunOutcome）。
    /// 单独留一份是为了将来做「消息树 / 版本分支」时能按 CanContinue 决定是否给续写入口；
    /// 现在 UI 不直接读它，读的是 Notice.Action。
    /// </summary>
    private AgentStopReason _stopReason;
    public AgentStopReason StopReason
    {
        get => _stopReason;
        set => SetProperty(ref _stopReason, value);
    }

    public DateTime Time { get; init; } = DateTime.Now;

    public bool IsUser => Role == "User";
    public bool IsAi => Role == "AI";
    public bool IsSystem => Role == "System";
    public bool IsTool => Role == "Tool";

    // ── 工具执行输出详情（2026-11-29）─────────────────────────────────────
    // ★ 全部 [JsonIgnore]：完整 stdout 动辄几 KB，写进会话快照会让 messages 文件
    //   指数膨胀；历史回看时详情从会话日志取即可，界面只要有状态行就够用。
    /// <summary>
    /// 工具结果的完整输出（保留换行），供折叠面板展示。
    /// 只在 Role="Tool" 且执行类工具时有值。
    /// </summary>
    private string? _toolDetail;
    [Newtonsoft.Json.JsonIgnore]
    public string? ToolDetail
    {
        get => _toolDetail;
        set
        {
            if (SetProperty(ref _toolDetail, value)) RaisePropertyChanged(nameof(HasToolDetail));
        }
    }

    /// <summary>是否有可展开的输出详情（没有的话不显示「展开」入口）。</summary>
    [Newtonsoft.Json.JsonIgnore]
    public bool HasToolDetail => !string.IsNullOrWhiteSpace(_toolDetail);

    /// <summary>输出详情是否展开（默认收起；滚出视口会丢状态，同 IsReasoningExpanded）。</summary>
    private bool _isToolDetailExpanded;
    [Newtonsoft.Json.JsonIgnore]
    public bool IsToolDetailExpanded
    {
        get => _isToolDetailExpanded;
        set => SetProperty(ref _isToolDetailExpanded, value);
    }

    /// <summary>工具结果状态行，例如「✓ 退出码 0（耗时 0.1s）」；无退出码时为空。</summary>
    private string? _toolStatus;
    [Newtonsoft.Json.JsonIgnore]
    public string? ToolStatus
    {
        get => _toolStatus;
        set
        {
            if (SetProperty(ref _toolStatus, value)) RaisePropertyChanged(nameof(HasToolStatus));
        }
    }

    [Newtonsoft.Json.JsonIgnore]
    public bool HasToolStatus => !string.IsNullOrWhiteSpace(_toolStatus);

    /// <summary>工具结果是否失败（驱动状态行用红色）。</summary>
    private bool _toolIsError;
    [Newtonsoft.Json.JsonIgnore]
    public bool ToolIsError
    {
        get => _toolIsError;
        set => SetProperty(ref _toolIsError, value);
    }

    // ── 内联审批（2026-11-29）───────────────────────────────────────────
    // ★ 全部 [JsonIgnore]：审批卡片是**瞬态 UI**，不进会话快照——否则下次加载历史
    //   会看到一堆早已失效的"允许/拒绝"按钮，点了也没有等待方。
    /// <summary>这是否是一条审批卡片（驱动模板显隐与按钮）。</summary>
    private bool _isApproval;
    [Newtonsoft.Json.JsonIgnore]
    public bool IsApproval
    {
        get => _isApproval;
        set => SetProperty(ref _isApproval, value);
    }

    /// <summary>审批卡片是否已有结论（已点过允许/拒绝/超时）。有结论后按钮禁用。</summary>
    private bool _approvalResolved;
    [Newtonsoft.Json.JsonIgnore]
    public bool ApprovalResolved
    {
        get => _approvalResolved;
        set => SetProperty(ref _approvalResolved, value);
    }

    /// <summary>被申请执行的工具名（卡片标题）。</summary>
    private string _approvalToolName = "";
    [Newtonsoft.Json.JsonIgnore]
    public string ApprovalToolName
    {
        get => _approvalToolName;
        set => SetProperty(ref _approvalToolName, value);
    }

    /// <summary>命令行原文或参数 JSON（卡片正文）。</summary>
    private string _approvalContent = "";
    [Newtonsoft.Json.JsonIgnore]
    public string ApprovalContent
    {
        get => _approvalContent;
        set => SetProperty(ref _approvalContent, value);
    }

    /// <summary>风险提示语（可能为空）。</summary>
    private string _approvalWarning = "";
    [Newtonsoft.Json.JsonIgnore]
    public string ApprovalWarning
    {
        get => _approvalWarning;
        set
        {
            if (SetProperty(ref _approvalWarning, value))
                RaisePropertyChanged(nameof(HasApprovalWarning));
        }
    }

    [Newtonsoft.Json.JsonIgnore]
    public bool HasApprovalWarning => !string.IsNullOrWhiteSpace(_approvalWarning);

    /// <summary>
    /// 决策回调：true=允许，false=拒绝。由等待中的 broker 挂上，
    /// 用户点按钮时调用它解除后台线程的阻塞。★ 只调一次（置 ApprovalResolved 后清空）。
    /// </summary>
    [Newtonsoft.Json.JsonIgnore]
    public Action<bool>? OnApprovalDecision { get; set; }


    // ✅ 新增：检测是否包含 Markdown 语法
    public bool HasMarkdown => ContainsMarkdown(Content);

    private static bool ContainsMarkdown(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return false;
        return text.Contains("```")          // 代码块
            || text.Contains("**")           // 粗体
            || text.Contains("# ")           // 标题
            || text.Contains("- ")           // 列表
            || text.Contains("* ")           // 列表
            || text.Contains("> ")           // 引用
            || text.Contains("[")            // 链接
            || text.Contains("|");           // 表格
    }

}