using System.Collections.ObjectModel;
using System.IO;
using System.Runtime.CompilerServices;
using System.Text;
using System.Windows.Threading;
using Core.Enums;
using Core.Events;
using Core.Interfaces;
using Core.Models;
using LogModule.Services;
using Prism.Commands;
using Prism.Events;
using Prism.Mvvm;
using Shared.Services;
using Core.Services;

namespace LogModule.ViewModels;

/// <summary>
/// 独立「Agent 控制台」页签的 ViewModel（2026-11-29）。
///
/// <para><b>为什么另起一个页签，而不是在 shell 终端里拦截 /ask</b>：
/// 在 ConPTY 终端里做字符串拦截本质是 hack —— 输入流归 shell 所有，
/// <c>↑</c> 调历史时字符根本不经过 <c>onData</c>（只是 <c>\x1b[A</c> 控制序列），
/// 粘贴/输入法/行编辑也各有坑，永远有漏网场景。真正的终端 agent（Claude Code / Codex）
/// 是<b>自己就是前台 TUI</b>：输入直接进它的界面、它自己渲染回答，压根不经过 shell。
/// 本页签就是这个形态：一个输入框 + 一段会话流，零 shell 依赖。</para>
///
/// <para>会话连续性靠独立 key <see cref="ConsoleAgentKey"/> 复用同一 Agent 实例；
/// 工具/技能/MCP/审批/工作模式全部读配置真源，与聊天面板同口径。</para>
/// </summary>
public class AgentConsoleViewModel : BindableBase
{
    /// <summary>本控制台专用 Agent 实例 key（不与聊天面板 wpf-panel、旧 terminal-ask 混用）。
    /// ★ 这是 **HostedAgentService 的实例 key**，不是会话 id —— 多会话共用同一个实例，
    ///   靠 sessionIdProvider 延迟取当前会话 id + Export/Import 切换（切会话不重建 Agent）。</summary>
    private const string ConsoleAgentKey = "log-agent-console";

    /// <summary>当前会话 id（多会话时切换；Goal / 记忆 / dbKey 都按它隔离）。</summary>
    private string _currentSessionId = "default";
    private string CurrentSessionId => _currentSessionId;

    /// <summary>会话索引文件。★ 独立文件，不用 SessionStore 的 sessions_index.json ——
    /// 那是聊天面板的列表，混进去会让聊天面板出现一堆"Agent 控制台"的会话。</summary>
    private static string SessionIndexPath =>
        Path.Combine(Core.Services.DataRoot.Resolve(), "agent-console-sessions.json");

    /// <summary>会话列表（复用 SessionHeader 数据结构，但独立存储）。</summary>
    public ObservableCollection<SessionHeader> Sessions { get; } = new();

    /// <summary>当前会话标题（状态行显示）。</summary>
    public string CurrentSessionTitle
    {
        get
        {
            var header = Sessions.FirstOrDefault(s => s.SessionId == _currentSessionId);
            return header?.DisplayName ?? _currentSessionId;
        }
    }

    /// <summary>
    /// 「这个 Agent 实例的会话是否已从磁盘恢复过」。
    ///
    /// <para>★ 必须挂在**实例**上（ConditionalWeakTable），不能是 VM 字段：切页签会让 VM
    /// 重建，而 <c>HostedAgentService</c> 里的 Agent 实例是复用的。若按 VM 记标记，
    /// 每次切页签都会再 Import 一次，把记忆**回退到上次落盘状态**，丢掉本轮新内容。</para>
    /// </summary>
    private static readonly ConditionalWeakTable<IAgentService, object> SessionRestored = new();

    /// <summary>
    /// 恢复/导入的串行闸（2026-11-29，P2-31）。
    /// <para>旧实现先把实例记进 <see cref="SessionRestored"/> 再 await Import —— 并发的第二个调用
    /// 看到"已恢复"就直接往下走，于是**在 Import 还没完成时发了请求**：模型只看到这一条
    /// 用户消息（上下文全丢），而且这一轮的历史与旧档错位。现在：串行 + **成功才标记**。</para>
    /// </summary>
    private readonly SemaphoreSlim _restoreGate = new(1, 1);

    /// <summary>当前会话的 state 文件（按会话隔离；旧固定文件名保留为 default 会话以兼容已有记忆）。</summary>
    private string SessionStatePath => _currentSessionId == "default"
        ? Path.Combine(Core.Services.DataRoot.Resolve(), "agent-console-session.json")
        : Path.Combine(Core.Services.DataRoot.Resolve(), $"agent-console-session-{_currentSessionId}.json");

    private readonly IAgentFactory _agentFactory;
    private readonly IHostedAgentService _hostedAgents;
    private readonly IStorageService _storageService;
    private readonly IStudioInterface _appContext;
    private readonly IEventAggregator _ea;

    /// <summary>★ 2026-12-02：<c>/eval</c> 的执行者（实现在 Agent 层，见 <see cref="IEvalService"/>）。</summary>
    private readonly IEvalService _evalService;

    /// <summary>★ 2026-12-11：<c>/replay</c> 的执行者（实现在 Agent 层，见 <see cref="IReplayService"/>）。</summary>
    private readonly IReplayService _replayService;

    /// <summary>流式期间把 chunk 从后台线程搬到 UI 线程的节流器。</summary>
    private readonly Dispatcher _dispatcher = Dispatcher.CurrentDispatcher;
    private DateTime _lastFlush = DateTime.MinValue;

    public AgentConsoleViewModel(
        IStorageService storageService,
        IStudioInterface studioInterface,
        IAgentFactory agentFactory,
        IHostedAgentService hostedAgents,
        IEventAggregator eventAggregator,
        IEvalService evalService,
        IReplayService replayService)
    {
        _storageService = storageService;
        _appContext = studioInterface;
        _agentFactory = agentFactory;
        _hostedAgents = hostedAgents;
        _ea = eventAggregator;
        _evalService = evalService;
        _replayService = replayService;

        // 忙时也可提交（走插话 Steer），所以只要求非空
        SendCommand = new DelegateCommand(async () => await SendAsync(), () => !string.IsNullOrWhiteSpace(InputText))
            .ObservesProperty(() => InputText);

        ClearCommand = new DelegateCommand(ClearConversation);

        // 继续生成：与聊天面板同语义（发一句"继续"），但只在"截断且没跑过工具"时可点
        ContinueCommand = new DelegateCommand(async () =>
        {
            if (!CanContinue || IsBusy) return;
            CanContinue = false;
            InputText = "继续";
            await SendAsync();
        }, () => CanContinue && !IsBusy).ObservesProperty(() => IsBusy);

        // 复制最近一条 AI 回答（剪贴板不可用时写系统消息说明）
        CopyLastCommand = new DelegateCommand(CopyLastAnswer, () => Messages.Any(m => m.IsAi));

        StopCommand = new DelegateCommand(Stop, () => IsBusy).ObservesProperty(() => IsBusy);
        ApproveCommand = new DelegateCommand<ChatItem>(c => ResolveApproval(c, true));
        RejectCommand = new DelegateCommand<ChatItem>(c => ResolveApproval(c, false));

        // 附件：OpenFileDialog 多选 → AddFiles（与聊天面板同源的去重/过滤逻辑）
        UploadFileCommand = new DelegateCommand(() =>
        {
            var dialog = new Microsoft.Win32.OpenFileDialog
            {
                Title = "选择要发送给 Agent 的文件",
                Filter = "支持的文件|*.txt;*.md;*.json;*.py;*.cs;*.pdf;*.docx;*.xlsx;*.pptx;*.png;*.jpg;*.jpeg;*.gif;*.webp|所有文件|*.*",
                Multiselect = true,
            };
            if (dialog.ShowDialog() != true) return;
            var added = AddFiles(dialog.FileNames);
            Sys(added > 0
                ? $"📎 已添加 {added} 个附件，将随下一条消息发送。"
                : "没有可添加的附件（文件夹/重复项/不存在的文件会被忽略）。");
        });
        RemoveFileCommand = new DelegateCommand<UploadedFileModel>(f =>
        {
            if (f == null) return;
            UploadedFiles.Remove(f);
            RaisePropertyChanged(nameof(HasUploadedFiles));
        });

        // ★ B 组：子代理活动流（复用现成事件，不重造 SubAgent 内核）。
        //   一次委派几十秒~几分钟，主 Agent 这段时间只有一个"工具没返回"的事实——
        //   不署名"谁在干哪件事"，用户观感就是卡死。
        _ea.GetEvent<SubAgentActivityEvent>().Subscribe(OnSubAgentActivity,
            ThreadOption.UIThread, keepSubscriberReferenceAlive: false);
        _ea.GetEvent<SubAgentProgressEvent>().Subscribe(OnSubAgentProgress,
            ThreadOption.UIThread, keepSubscriberReferenceAlive: false);
        _ea.GetEvent<SubAgentTaskCompletedEvent>().Subscribe(OnSubAgentTaskCompleted,
            ThreadOption.UIThread, keepSubscriberReferenceAlive: false);

        // 多会话：加载独立会话索引（不与聊天面板共用）
        LoadSessionIndex();

        // 内联审批：卡片就地在会话流里，不弹模态框
        _approvalBroker = new InlineApprovalBroker(
            _dispatcher,
            publish: (card, decide) =>
            {
                card.OnApprovalDecision = decide;
                Messages.Add(card);
                RequestScroll();
            });
    }

    /// <summary>当前一轮的取消源；停止按钮 / Esc 用它中断在途请求。</summary>
    private CancellationTokenSource? _cts;

    /// <summary>
    /// 轮次代次（2026-11-29，P1-16）：每次 SendAsync 进入时自增并捕获本地快照。
    /// 只有 finally 里的代次 == 当前代次时才清 IsBusy/_cts——否则"旧 run 的 finally"
    /// 会清掉新 run 的忙碌状态（附件准备期连按 Enter 重入时尤其明显）。
    /// </summary>
    private int _runSeq;

    /// <summary>当前正在跑的 Agent 实例（忙时插话 Steer 要用）。</summary>
    private IAgentService? _currentAgent;

    /// <summary>最近一轮的 token 用量（给 /cost 用）。</summary>
    private long _lastPromptTokens, _lastCompletionTokens;

    /// <summary>会话累计 token（粗略，重置会话时清零）。</summary>
    private long _sessionPromptTokens, _sessionCompletionTokens;

    /// <summary>工具调用 Call→Result 配对：CallId → 已插入的那一行（Result 时原地更新）。</summary>
    private readonly Dictionary<string, ChatItem> _pendingTools = new();

    /// <summary>
    /// 批次 checkpoint 去抖器：工具结果连续回来时合并成一次 Export/落盘。
    ///
    /// <para>为什么不是"每条 Result 存一次"：ExportSessionAsync 是整份 session 快照，
    /// 一批 5 个工具就写 5 遍全量 JSON（O(n²) 写放大）。为什么不是"每轮结束才存"：
    /// 崩溃 / Esc 时那一批已经执行的工具结果全丢，恢复后只剩悬空 tool_call。
    /// 150ms 去抖 ≈ "这批工具回完了"的语义，两者兼顾。</para>
    /// </summary>
    private CancellationTokenSource? _checkpointDebounce;

    /// <summary>标记本轮有工具结果落库，触发一次去抖 checkpoint。</summary>
    private void ScheduleCheckpoint(IAgentService? agent)
    {
        if (agent == null) return;
        try
        {
            _checkpointDebounce?.Cancel();
            _checkpointDebounce?.Dispose();
        }
        catch { }
        _checkpointDebounce = new CancellationTokenSource();
        var token = _checkpointDebounce.Token;

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(150, token);
                if (token.IsCancellationRequested) return;
                await PersistSessionAsync(agent);
            }
            catch (OperationCanceledException) { /* 被下一批Result取消：正常 */ }
            catch { /* checkpoint 失败不能影响对话 */ }
        });
    }

    // ── 子代理活动流（B 组，2026-11-29）──────────────────────────────────
    // 一次异步委派几十秒~几分钟，主 Agent 这段时间只有"工具没返回"这一个事实。
    // 项目里 SubAgentHost 早就在发三个事件（Activity / Progress / TaskCompleted），
    // 控制台只订阅并就地渲染，不重造 SubAgent 内核。

    /// <summary>正在跑的子代理活动行（同一时刻只有一个，步进时原地改文案）。</summary>
    private ChatItem? _subAgentActivityItem;
    private string? _subAgentActivityBase;
    private int _subAgentActiveCount;

    // ── 附件 / 图片（B 组，2026-11-29）────────────────────────────────────
    // LogModule 不引用 ChatModule（会循环），所以用 Core+Tools 现成类自己拼 prompt：
    //   UploadedFileModel / ChatAttachment.IsImageFile / SosTextExtractor / AiModelResolver
    // 与 ChatPanelViewModel.PrepareMultimodalPrompt 同一份判据。

    /// <summary>本轮附件（发送后清空）。类型用 Core 的 UploadedFileModel，与聊天面板一致。</summary>
    public ObservableCollection<UploadedFileModel> UploadedFiles { get; } = new();
    public bool HasUploadedFiles => UploadedFiles.Count > 0;
    public DelegateCommand UploadFileCommand { get; }
    public DelegateCommand<UploadedFileModel> RemoveFileCommand { get; }

    /// <summary>最近子代理任务（含已结束，供 /subagents 与面板查看）。新的在前，上限 30。</summary>
    public ObservableCollection<SubAgentTaskItem> SubAgentTasks { get; } = new();
    private const int MaxSubAgentTasks = 30;
    public bool HasSubAgentTasks => SubAgentTasks.Count > 0;

    /// <summary>轻量 Hook 引擎（B 组）：配置驱动的 shell 命令，在 5 个生命周期挂点触发。</summary>
    private readonly Core.Services.AgentHookEngine _hookEngine = new();

    /// <summary>内联审批出口（注入 CreateChatAgent，替代模态弹窗）。</summary>
    private readonly InlineApprovalBroker _approvalBroker;

    /// <summary>「允许」按钮命令（参数＝审批卡片那条 ChatItem）。</summary>
    public DelegateCommand<ChatItem> ApproveCommand { get; }

    /// <summary>「拒绝」按钮命令。</summary>
    public DelegateCommand<ChatItem> RejectCommand { get; }

    /// <summary>用户点了允许/拒绝：解除后台线程阻塞，并把卡片置灰。</summary>
    private void ResolveApproval(ChatItem? card, bool allow)
    {
        if (card is null) return;
        if (card.ApprovalResolved) return;
        card.ApprovalResolved = true;
        card.Content = allow ? "✓ 已允许" : "✗ 已拒绝";
        try { card.OnApprovalDecision?.Invoke(allow); } catch { }
        card.OnApprovalDecision = null;
        RequestScroll();
    }

    /// <summary>会话流（用户提问 + AI 回答 + 系统提示），按时间顺序渲染。</summary>
    public ObservableCollection<ChatItem> Messages { get; } = new();

    private string _inputText = "";
    /// <summary>输入框文本；Enter 发送、Shift+Enter 换行（见 View 的 KeyDown）。</summary>
    public string InputText
    {
        get => _inputText;
        set
        {
            if (SetProperty(ref _inputText, value))
            {
                RefreshFileSuggestions();
                RefreshCommandSuggestions();
            }
        }
    }

    // ── @ 文件引用（2026-11-29）──────────────────────────────────────────
    // Claude Code / Codex 里最高频的交互：输入 @ 弹出工作区文件、选中把相对路径插进提问。
    // ★ 索引是**懒加载 + 有上限**的：工作区里可能有几万个日志/资产文件，全量建索引
    //   会卡住输入框（首次按键就卡 1~2 秒）。这里后台建一次、进程内复用。

    /// <summary>工作区文件索引（相对路径，已过滤 obj/bin/.git 等噪音目录）。</summary>
    private static List<FileRefItem>? _fileIndex;

    /// <summary>当前索引对应的根目录。根变了（切产品/版本）必须重建，否则 @ 出来的还是旧产品的文件。</summary>
    private static string _fileIndexRoot = "";

    private static readonly object FileIndexLock = new();
    private static bool _fileIndexBuilding;

    /// <summary>索引上限：再多对"模糊搜"没有意义，反而拖慢每次按键的过滤。</summary>
    private const int MaxIndexedFiles = 3000;

    /// <summary>候选列表最多显示条数（产品版本目录下资产多，20 条常常不够翻）。</summary>
    private const int MaxFileSuggestions = 40;

    /// <summary>@ 候选列表（绑定到输入框上方的 ListBox）。</summary>
    public ObservableCollection<FileRefItem> FileSuggestions { get; } = new();

    private bool _isFilePickerOpen;
    /// <summary>候选列表是否展开。</summary>
    public bool IsFilePickerOpen
    {
        get => _isFilePickerOpen;
        private set => SetProperty(ref _isFilePickerOpen, value);
    }

    // ── Ctrl+R 输入历史搜索（2026-11-29）──────────────────────────────────

    /// <summary>
    /// 输入历史文件（独立、按会话隔离；JSONL 一行一条）。
    /// ★ 与 InputBox 的当前文本无关：**提交时**才记，Esc/停止不记（避免半截输入污染历史）。
    /// </summary>
    private string InputHistoryPath =>
        Path.Combine(Core.Services.DataRoot.Resolve(), $"agent-console-history-{_currentSessionId}.jsonl");

    /// <summary>内存中的历史（最新在前，最多 200 条，进程内复用）。</summary>
    private static readonly List<string> InputHistory = new();
    private static string _inputHistoryLoadedFor = "";
    private const int MaxInputHistory = 200;

    /// <summary>历史搜索候选（Ctrl+R 弹出）。</summary>
    public ObservableCollection<string> HistorySuggestions { get; } = new();

    private bool _isHistoryPickerOpen;
    public bool IsHistoryPickerOpen
    {
        get => _isHistoryPickerOpen;
        private set => SetProperty(ref _isHistoryPickerOpen, value);
    }

    private int _selectedHistoryIndex = -1;
    public int SelectedHistoryIndex
    {
        get => _selectedHistoryIndex;
        set => SetProperty(ref _selectedHistoryIndex, value);
    }

    private string _historyQuery = "";
    public string HistoryQuery
    {
        get => _historyQuery;
        set
        {
            if (SetProperty(ref _historyQuery, value)) RefreshHistorySuggestions();
        }
    }

    /// <summary>确保历史已从当前会话的文件加载（切会话会重载）。</summary>
    private void EnsureInputHistoryLoaded()
    {
        if (_inputHistoryLoadedFor == _currentSessionId) return;
        _inputHistoryLoadedFor = _currentSessionId;
        InputHistory.Clear();
        try
        {
            if (File.Exists(InputHistoryPath))
                foreach (var line in File.ReadLines(InputHistoryPath, Encoding.UTF8))
                {
                    var text = line.Trim();
                    if (text.Length > 0) InputHistory.Add(text);
                    if (InputHistory.Count >= MaxInputHistory) break;
                }
        }
        catch { /* 历史坏掉不影响使用 */ }
    }

    /// <summary>提交一条输入时记入历史（JSONL 追加，不写整份）。</summary>
    private void RecordInputHistory(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return;
        EnsureInputHistoryLoaded();
        if (InputHistory.FirstOrDefault() == text) return;   // 与上一条相同不入栈
        InputHistory.Insert(0, text);
        if (InputHistory.Count > MaxInputHistory) InputHistory.RemoveAt(InputHistory.Count - 1);

        try
        {
            var dir = Path.GetDirectoryName(InputHistoryPath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            // 追加一行（JSONL）；超长则折成一行存（读取时按行还原）
            var oneLine = text.Replace("\r\n", "\n").Replace('\n', '↵').Replace('\r', '↵');
            File.AppendAllText(InputHistoryPath, oneLine + "\n", new UTF8Encoding(false));
        }
        catch { /* 记历史失败不能挡住提问 */ }
    }

    private void RefreshHistorySuggestions()
    {
        EnsureInputHistoryLoaded();
        var q = (_historyQuery ?? "").Trim();
        var matches = q.Length == 0
            ? InputHistory.Take(20)
            : InputHistory.Where(h => h.Contains(q, StringComparison.OrdinalIgnoreCase)).Take(20);

        HistorySuggestions.Clear();
        foreach (var h in matches) HistorySuggestions.Add(h);
        SelectedHistoryIndex = HistorySuggestions.Count > 0 ? 0 : -1;
    }

    /// <summary>Ctrl+R：打开历史搜索（query 为空则列最近 20 条）。</summary>
    public void OpenHistorySearch()
    {
        HistoryQuery = "";
        RefreshHistorySuggestions();
        IsHistoryPickerOpen = true;
    }

    /// <summary>把选中的历史填回输入框（不发送，用户可先改）。</summary>
    public void ApplySelectedHistory()
    {
        if (SelectedHistoryIndex < 0 || SelectedHistoryIndex >= HistorySuggestions.Count) return;
        InputText = HistorySuggestions[SelectedHistoryIndex].Replace('↵', '\n');
        CloseHistorySearch();
    }

    public void MoveHistorySelection(int delta)
    {
        if (!IsHistoryPickerOpen || HistorySuggestions.Count == 0) return;
        var next = SelectedHistoryIndex + delta;
        SelectedHistoryIndex = Math.Max(0, Math.Min(HistorySuggestions.Count - 1, next));
    }

    public void CloseHistorySearch()
    {
        IsHistoryPickerOpen = false;
        HistorySuggestions.Clear();
        SelectedHistoryIndex = -1;
    }

    // ── 斜杠命令自动补全（2026-11-29）────────────────────────────────────

    /// <summary>所有可用命令（与 HandleSlashCommand 的 case 一一对应）。</summary>
    private static readonly CommandRefItem[] AllCommands =
    [
        new("/clear", "清空当前会话（保留 Goal）"),
        new("/new", "新建会话，可带名称"),
        new("/sessions", "列出所有会话"),
        new("/resume", "切换会话：/resume <id>"),
        new("/copy", "复制最近一条 AI 回答"),
        new("/help", "查看全部命令"),
        new("/cost", "查看 token 用量"),
        new("/context", "查看上下文与配置"),
        new("/model", "查看当前模型"),
        new("/skills", "技能开关：on | off"),
        new("/mcp", "MCP 开关：on | off"),
        new("/plan", "设定目标：/plan 描述 [预算]"),
        new("/grill-me", "苏格拉底需求锁定：/grill-me [主题] 拷问到六槽位锁定；status 进度 / off 退出 / skip 退出协议"),
        new("/goal", "查看/清除目标：/goal clear"),
        new("/compact", "压缩上下文"),
        new("/subagents", "查看最近的子代理任务"),
        new("/hooks", "查看/管理生命周期 Hook，/hooks selftest 自测规则是否生效"),
        new("/replay", "回放台账失败：/replay gen 生成题，/replay 重跑"),
    ];

    /// <summary>命令候选列表（绑定到输入框上方的 ListBox）。</summary>
    public ObservableCollection<CommandRefItem> CommandSuggestions { get; } = new();

    private bool _isCommandPickerOpen;
    public bool IsCommandPickerOpen
    {
        get => _isCommandPickerOpen;
        private set => SetProperty(ref _isCommandPickerOpen, value);
    }

    private int _selectedCommandIndex = -1;
    public int SelectedCommandIndex
    {
        get => _selectedCommandIndex;
        set => SetProperty(ref _selectedCommandIndex, value);
    }

    /// <summary>
    /// 按当前输入刷新命令候选。条件：文本以 / 开头且尚无空格（命令名阶段）。
    /// ★ 与 @ 候选互斥：@ 出现在 / 之前时交给 @ 处理（路径里可能含 /）。
    /// </summary>
    private void RefreshCommandSuggestions()
    {
        var text = (_inputText ?? "").TrimStart();
        var at = (_inputText ?? "").LastIndexOf('@');
        var slash = (_inputText ?? "").LastIndexOf('/');
        if (!text.StartsWith('/') || text.Contains(' ') || (at >= 0 && at > slash))
        {
            CloseCommandPicker();
            return;
        }

        var query = text.ToLowerInvariant();
        var matches = AllCommands.Where(c => c.Name.StartsWith(query, StringComparison.OrdinalIgnoreCase))
                                 .Take(10);

        CommandSuggestions.Clear();
        foreach (var c in matches) CommandSuggestions.Add(c);

        if (CommandSuggestions.Count == 0) { CloseCommandPicker(); return; }
        IsCommandPickerOpen = true;
        SelectedCommandIndex = 0;
    }

    /// <summary>把选中的命令补进输入框（不执行，用户可继续加参数）。</summary>
    public void ApplySelectedCommand()
    {
        if (SelectedCommandIndex < 0 || SelectedCommandIndex >= CommandSuggestions.Count) return;
        var name = CommandSuggestions[SelectedCommandIndex].Name;
        InputText = name + " ";
        CloseCommandPicker();
    }

    public void MoveCommandSelection(int delta)
    {
        if (!IsCommandPickerOpen || CommandSuggestions.Count == 0) return;
        var next = SelectedCommandIndex + delta;
        SelectedCommandIndex = Math.Max(0, Math.Min(CommandSuggestions.Count - 1, next));
    }

    public void CloseCommandPicker()
    {
        if (CommandSuggestions.Count > 0) CommandSuggestions.Clear();
        IsCommandPickerOpen = false;
        SelectedCommandIndex = -1;
    }

    /// <summary>候选框顶部的操作/状态提示（索引中、无匹配都给明确反馈，不再静默）。</summary>
    private const string DefaultFilePickerHint = "↑↓ 选择 · Enter 插入路径 · 双击用编辑器打开 · Esc 关闭";

    private string _filePickerHint = DefaultFilePickerHint;
    public string FilePickerHint
    {
        get => _filePickerHint;
        private set => SetProperty(ref _filePickerHint, value);
    }

    private int _selectedFileIndex = -1;
    /// <summary>候选里键盘选中的下标（ListBox.SelectedIndex 双向绑定）。</summary>
    public int SelectedFileIndex
    {
        get => _selectedFileIndex;
        set => SetProperty(ref _selectedFileIndex, value);
    }

    /// <summary>
    /// 按当前输入刷新 @ 候选。只在「光标前那段 token 以 @ 开头」时展开 ——
    /// 邮箱、代码里的 @ 注解都不会误触发（要求 @ 在行首或空白之后）。
    /// </summary>
    private void RefreshFileSuggestions()
    {
        var text = _inputText ?? "";
        var at = text.LastIndexOf('@');
        if (at < 0) { CloseFilePicker(); return; }

        // ★ 与命令候选互斥：文本以 / 开头且 / 在 @ 之后 ⇒ 这是命令，不是文件引用
        var slash = text.LastIndexOf('/');
        if (text.TrimStart().StartsWith('/') && slash > at) { CloseFilePicker(); return; }

        // @ 紧跟在非空白字符后（如 a@b.com）不当作文件引用
        if (at > 0 && !char.IsWhiteSpace(text[at - 1])) { CloseFilePicker(); return; }

        var query = text[(at + 1)..];
        // token 到空白/换行为止；已经打完（后面有空格）说明引用已结束
        if (query.Any(char.IsWhiteSpace)) { CloseFilePicker(); return; }

        var root = ResolveIndexRoot();
        EnsureFileIndexStarted(root);

        // ★ 索引还没建好（首次敲 @ 就是这种情况）或根刚变过 ⇒ 本轮不显示候选，
        //   但索引建完后会回调本方法再刷一次，所以"第一次敲 @ 没反应"不会发生了。
        var index = _fileIndex;
        if (index == null || !string.Equals(_fileIndexRoot, root, StringComparison.OrdinalIgnoreCase))
        {
            // 索引后台建中（首次 @ 必走这里）：显示状态而不是静默关闭 ——
            // 索引建完会 BeginInvoke 回调本方法再刷一次（见 EnsureFileIndexStarted）。
            FileSuggestions.Clear();
            FilePickerHint = "⏳ 正在建立文件索引…（稍候即可筛选）";
            IsFilePickerOpen = true;
            SelectedFileIndex = -1;
            return;
        }

        // 模糊匹配只针对**显示用路径**（相对产品版本根，短且贴近用户心智）
        IEnumerable<FileRefItem> matches;
        if (query.Length == 0)
        {
            // ★★★ 无关键词时**按一级目录分组、每组最多 3 条**。
            //   旧写法直接 `index.Take(40)`：索引按目录遍历顺序生成，产品版本下
            //   `Bugs`/`ElectricalDesign` 两个目录的 png 就把 40 条占满 —— 用户看到
            //   "只有 BUG- 和 PLC电梯的图"，以为索引不全（其实后面的分类一个没显示）。
            matches = index
                .GroupBy(p => p.TopFolder, StringComparer.OrdinalIgnoreCase)
                .OrderBy(g => g.Key, StringComparer.OrdinalIgnoreCase)
                .SelectMany(g => g.OrderBy(p => p.Display, StringComparer.OrdinalIgnoreCase).Take(3))
                .Take(MaxFileSuggestions);
        }
        else
        {
            // ★ gemini-cli 用 fzf 做 @ 补全：子串匹配对"缩写/跳字"无效
            //   （输 "tstlog" 找不到 TestCases/登录日志.json）。这里实现轻量版
            //   子序列 + 打分：词首/连续匹配加权，短路径优先。
            matches = index
                .Select(p => (Item: p, Score: FuzzyScore(p.Display, query)))
                .Where(x => x.Score.HasValue)
                .OrderByDescending(x => x.Score!.Value)
                .ThenBy(x => x.Item.Display.Length)
                .Select(x => x.Item)
                .Take(MaxFileSuggestions);
        }

        FileSuggestions.Clear();
        foreach (var p in matches) FileSuggestions.Add(p);

        if (FileSuggestions.Count == 0)
        {
            // 保留候选框、给出明确原因，而不是静默关闭（用户以为 @ 坏了）
            FilePickerHint = $"无匹配（已索引 {index.Count} 个文件，试试更短的关键词）";
            IsFilePickerOpen = true;
            SelectedFileIndex = -1;
            return;
        }

        FilePickerHint = DefaultFilePickerHint;
        IsFilePickerOpen = true;
        SelectedFileIndex = 0;
    }

    /// <summary>把选中的候选替换掉输入框里的 @片段。</summary>
    public void ApplySelectedFileSuggestion()
    {
        if (SelectedFileIndex < 0 || SelectedFileIndex >= FileSuggestions.Count) return;

        var text = _inputText ?? "";
        var at = text.LastIndexOf('@');
        if (at < 0) { CloseFilePicker(); return; }

        InputText = text[..at] + "@" + FileSuggestions[SelectedFileIndex].RelativePath + " ";
        CloseFilePicker();
    }

    /// <summary>
    /// 用内置编辑器打开该文件（双击候选触发）。
    ///
    /// <para>复用项目既有的「待打开文件」通道：<c>PendingOpenFile</c> + <c>AiNavigationEvent</c>。
    /// 与产品资源树双击、对话里"打开某文档"走同一条路 —— 不自己 new 窗口、不启外部程序，
    /// 所以编辑器里的行为（定位、语法高亮、未保存提示）全都一致。</para>
    /// </summary>
    public void OpenFileInEditor(FileRefItem? item)
    {
        if (item == null) return;

        void Sys(string s)
        {
            Messages.Add(new ChatItem { Role = "System", Content = s });
            RequestScroll();
        }

        string full;
        try
        {
            full = Path.Combine(Core.Services.DataRoot.Resolve(),
                item.RelativePath.Replace('/', Path.DirectorySeparatorChar));
        }
        catch (Exception ex)
        {
            Sys($"路径无效：{ex.Message}");
            return;
        }

        if (!File.Exists(full))
        {
            Sys($"文件不存在：{item.Display}");
            return;
        }

        CloseFilePicker();
        _appContext.PendingOpenFile = full;
        _ea.GetEvent<AiNavigationEvent>().Publish("Explorer");
    }

    /// <summary>在候选里上下移动（View 的 ↑/↓ 调用）。</summary>
    public void MoveFileSelection(int delta)
    {
        if (!IsFilePickerOpen || FileSuggestions.Count == 0) return;
        var next = SelectedFileIndex + delta;
        SelectedFileIndex = Math.Max(0, Math.Min(FileSuggestions.Count - 1, next));
    }

    public void CloseFilePicker()
    {
        if (FileSuggestions.Count > 0) FileSuggestions.Clear();
        IsFilePickerOpen = false;
        SelectedFileIndex = -1;
    }

    /// <summary>
    /// 索引根：**当前产品版本目录**。
    ///
    /// <para>用户 @ 的是自己的资产（测试用例/需求/日志），不是应用数据根
    /// （`&lt;exe&gt;\TestStudio` 下面全是 Templates/McpServer/Workspaces 这类程序自己的东西）。
    /// 退化顺序：产品版本 → 当前工作区 → 应用数据根。</para>
    /// </summary>
    private string ResolveIndexRoot()
    {
        try
        {
            var product = _appContext.CurrentProductModel;
            if (!string.IsNullOrWhiteSpace(product?.ProductPath) && Directory.Exists(product.ProductPath))
                return Path.GetFullPath(product.ProductPath!);
        }
        catch { }

        try
        {
            var ws = _storageService.WorkspaceRoot;
            if (!string.IsNullOrWhiteSpace(ws) && Directory.Exists(ws))
                return Path.GetFullPath(ws!);
        }
        catch { }

        return Core.Services.DataRoot.Resolve();
    }

    /// <summary>
    /// 后台建一次索引（按根缓存）。★ 建完必须回调刷新候选 —— 否则"第一次敲 @ 没反应"：
    /// 首次按键时索引还在建，`_fileIndex == null` 直接返回，用户再敲一次才有。
    /// </summary>
    private void EnsureFileIndexStarted(string root)
    {
        lock (FileIndexLock)
        {
            if (string.Equals(_fileIndexRoot, root, StringComparison.OrdinalIgnoreCase)
                && (_fileIndex != null || _fileIndexBuilding))
                return;

            _fileIndexBuilding = true;
            _fileIndexRoot = root;
            _fileIndex = null;   // 根变了：旧索引立即失效，别拿别的产品的文件充数
        }

        Task.Run(() =>
        {
            var list = new List<FileRefItem>();
            try
            {
                Walk(root, root, list, depth: 0);
            }
            catch { /* 权限/占用目录直接跳过，索引不完整也比没有强 */ }
            finally
            {
                lock (FileIndexLock)
                {
                    // 期间又切了根：本次结果丢弃（新根的任务会自己填）
                    if (string.Equals(_fileIndexRoot, root, StringComparison.OrdinalIgnoreCase))
                    {
                        _fileIndex = list;
                        _fileIndexBuilding = false;
                    }
                }

                try
                {
                    _dispatcher.BeginInvoke(new Action(() =>
                    {
                        if ((_inputText ?? "").Contains('@')) RefreshFileSuggestions();
                    }));
                }
                catch { /* 视图已销毁 */ }
            }
        });
    }

    /// <summary>
    /// 噪音目录。★ 只跳**构建产物/依赖**类：产品版本目录下的 `Logs`、`Temp` 是用户资产
    /// （实测「回归/V2.0」下 Logs 有 84 个文件），跳过它们就是"数量不对"的直接原因。
    /// </summary>
    private static readonly HashSet<string> SkipDirs = new(StringComparer.OrdinalIgnoreCase)
    {
        "obj", "bin", ".git", ".vs", "node_modules", "WebView2_Default_Data",
    };

    private const int MaxIndexDepth = 6;

    private static void Walk(string root, string dir, List<FileRefItem> sink, int depth)
    {
        if (depth > MaxIndexDepth || sink.Count >= MaxIndexedFiles) return;

        var dataRoot = Core.Services.DataRoot.Resolve();

        IEnumerable<string> files;
        try { files = Directory.EnumerateFiles(dir); }
        catch { return; }

        foreach (var f in files)
        {
            if (sink.Count >= MaxIndexedFiles) return;
            try
            {
                var full = Path.GetFullPath(f);
                // ★ 插入用路径必须相对 **DataRoot**：模型侧 ReadFile/ListDirectory 的工作区根
                //   就是 DataRoot（`<exe>\TestStudio`）。只给相对产品版本根的短路径，
                //   模型会去 DataRoot 下同名位置找 —— 读不到，就是"文件不正确"。
                var relToData = Path.GetRelativePath(dataRoot, full).Replace('\\', '/');
                var relToRoot = Path.GetRelativePath(root, full).Replace('\\', '/');
                sink.Add(new FileRefItem(relToData, relToRoot));
            }
            catch { }
        }

        IEnumerable<string> subs;
        try { subs = Directory.EnumerateDirectories(dir); }
        catch { return; }

        foreach (var d in subs)
        {
            if (sink.Count >= MaxIndexedFiles) return;
            var name = Path.GetFileName(d);
            if (name.StartsWith('.') || SkipDirs.Contains(name)) continue;
            Walk(root, d, sink, depth + 1);
        }
    }

    /// <summary>
    /// fzf 风格的轻量子序列打分：query 的字符按顺序出现在 path 中即命中（不要求连续），
    /// 词首/连续匹配加权，短路径优先。返回 null = 不匹配。
    /// 大小写不敏感；中文按字符自然匹配（无需分词）。
    /// </summary>
    private static int? FuzzyScore(string path, string query)
    {
        if (string.IsNullOrEmpty(query)) return 0;

        var score = 0;
        var pos = 0;
        var lastMatch = -2;

        foreach (var raw in query)
        {
            var ch = char.ToLowerInvariant(raw);
            var found = -1;
            for (var i = pos; i < path.Length; i++)
            {
                if (char.ToLowerInvariant(path[i]) == ch) { found = i; break; }
            }
            if (found < 0) return null;   // 有一个字符按序找不到 ⇒ 整体不匹配

            if (found == 0) score += 20;                       // 路径开头
            else
            {
                var prev = path[found - 1];
                if (prev is '/' or '\\' or '.' or '_' or '-') score += 12;  // 词首
                if (found == lastMatch + 1) score += 8;                    // 连续匹配
            }
            score += 1;
            lastMatch = found;
            pos = found + 1;
        }

        return score - path.Length / 20;   // 同等匹配下短路径更相关
    }

    private bool _isBusy;
    /// <summary>一轮进行中：禁止重复发送，View 据此禁用输入/显示状态。</summary>
    public bool IsBusy
    {
        get => _isBusy;
        set
        {
            if (SetProperty(ref _isBusy, value))
            {
                RaisePropertyChanged(nameof(StatusText));
                RaisePropertyChanged(nameof(IsInputEnabled));
                SendCommand.RaiseCanExecuteChanged();
            }
        }
    }

    /// <summary>状态栏文案（空闲 / 思考中）。</summary>
    public string StatusText => IsBusy
        ? "Agent 正在回答…（Enter 插话 · Esc 停止）"
        : "就绪 · Enter 发送，Shift+Enter 换行，/help 命令";

    /// <summary>
    /// 当前目标摘要（复用项目已有的 AgentGoalStore，不另造 Goal 内核）。
    /// 会话 key 与 Agent 实例的 sessionIdProvider 一致 = ConsoleAgentKey，
    /// 所以模型侧 GoalBegin 写的目标，这里能读出来、预算熔断也能生效。
    /// </summary>
    public string GoalSummary
    {
        get
        {
            try
            {
                var goal = Core.Services.AgentGoalStore.Load(CurrentSessionId);
                if (goal == null) return "○ 未设定目标（/plan 设定，带轮次预算）";
                var remaining = Math.Max(0, goal.MaxRounds - goal.RoundsStarted);
                var phase = goal.Phase switch
                {
                    Core.Services.GoalPhase.Active => "进行中",
                    Core.Services.GoalPhase.Paused => "已暂停",
                    Core.Services.GoalPhase.Blocked => "受阻",
                    Core.Services.GoalPhase.Complete => "已完成",
                    _ => goal.Phase,
                };
                var text = goal.Objective.Length > 26 ? goal.Objective[..26] + "…" : goal.Objective;
                return $"◆ {text}｜{phase}｜剩 {remaining}/{goal.MaxRounds} 轮";
            }
            catch { return "○ 未设定目标"; }
        }
    }

    /// <summary>目标变更后调一次，刷新状态行绑定。</summary>
    private void RefreshGoalSummary() => RaisePropertyChanged(nameof(GoalSummary));

    /// <summary>
    /// 输入框始终可用（忙时要能插话 Steer）。
    /// 保留属性是为了 XAML 绑定稳定；恒 true。
    /// </summary>
    public bool IsInputEnabled => true;

    public DelegateCommand SendCommand { get; }
    public DelegateCommand ClearCommand { get; }

    /// <summary>
    /// 本轮是否可「继续生成」（AgentRunOutcome.CanContinue 语义：输出被截断且没跑过工具）。
    /// 跑过工具的轮次不给继续按钮 —— 再续一句大概率把同一个动作再做一遍。
    /// </summary>
    private bool _canContinue;
    public bool CanContinue
    {
        get => _canContinue;
        private set
        {
            if (SetProperty(ref _canContinue, value))
                ContinueCommand.RaiseCanExecuteChanged();
        }
    }

    public DelegateCommand ContinueCommand { get; }
    public DelegateCommand CopyLastCommand { get; }

    /// <summary>
    /// 待发送队列（回答中按 Tab 排入，本轮结束后自动依次发送）。
    /// 复用 Core.Models.QueuedMessage（与聊天面板同结构，但独立实例、不共享）。
    /// </summary>
    public ObservableCollection<QueuedMessage> MessageQueue { get; } = new();
    public bool HasQueuedMessages => MessageQueue.Count > 0;
    public string QueuedHeaderText => $"📋 待发送队列（{MessageQueue.Count}）";

    /// <summary>回答中按 Tab：把当前输入排进队列（不清空已输入的草稿时也可排队）。</summary>
    public void QueueCurrentInput()
    {
        var text = (InputText ?? "").Trim();
        if (text.Length == 0) return;
        if (text.StartsWith('/'))
        {
            Sys("命令不能排队，请直接执行。");
            return;
        }
        MessageQueue.Add(new QueuedMessage { Text = text });
        InputText = "";
        RequestScroll();
    }

    /// <summary>中断当前回答（按钮/Esc 共用）。</summary>
    public DelegateCommand StopCommand { get; }

    /// <summary>请求停止当前一轮：取消在途请求，SendAsync 的 catch 会写"已停止"。</summary>
    public void Stop()
    {
        try { _cts?.Cancel(); } catch { }
        // ★ 用户主动停止 ⇒ 排队的下一轮也一起清掉（否则"停了又自动开始下一轮"）
        if (MessageQueue.Count > 0)
        {
            MessageQueue.Clear();
            Sys("🛑 已停止，排队的下一轮也已清除。");
        }
    }

    /// <summary>滚到底部请求（View 订阅后把 ScrollViewer 滚到末尾）。</summary>
    public event Action? ScrollToEndRequested;

    private void RequestScroll() => ScrollToEndRequested?.Invoke();

    private void ClearConversation()
    {
        Messages.Clear();
        _sessionPromptTokens = _sessionCompletionTokens = 0;

        // ★ 2026-11-29：/clear 必须**真正清空记忆**。旧实现只清 Messages，模型侧历史
        //   一条没少 —— 用户视角就是"清了也还记得"，比不提供清空更困惑。
        try { _currentAgent?.ResetSession(); } catch { }
        try { if (File.Exists(SessionStatePath)) File.Delete(SessionStatePath); } catch { }

        // ★ /clear 清会话但**保留 Goal**（qwen-code 语义）：目标是跨会话的工作锚点，
        //   清聊天记录不等于放弃任务。要清目标请显式 /goal clear。
        RefreshGoalSummary();
        RequestScroll();
    }

    /// <summary>
    /// 首次拿到该 Agent 实例时从磁盘恢复会话 —— 这是「重启后还有记忆」的唯一来源。
    ///
    /// <para><b>为什么之前没记忆</b>：<c>AgentService</c> 的 <c>_session</c> 是**进程内**的
    /// <c>AgentSession</c>，<c>RequirePerServiceCallChatHistoryPersistence</c> 只是把历史写进
    /// chat_history.db，进程退出后没人把 session 取回来。日志实证：重启后第一轮
    /// <c>msgCount: 1</c>（只有本条用户消息），重启前是 <c>msgCount: 7</c>。</para>
    ///
    /// <para>顺带回填 UI 历史：切页签会让 View/VM 重建，会话流空空如也同样是"没记忆"的观感。</para>
    /// </summary>
    private async Task EnsureSessionRestoredAsync(IAgentService agent)
    {
        // ★ 串行：并发调用（开页 + 用户立刻发消息）不能一边 Import 一边发请求
        //   不加 ConfigureAwait(false)：下面要访问 Messages（UI 集合），必须留在 UI 上下文
        await _restoreGate.WaitAsync();
        try
        {
            if (!SessionRestored.TryGetValue(agent, out _))
            {
                var restored = false;
                try
                {
                    if (File.Exists(SessionStatePath))
                    {
                        var json = await File.ReadAllTextAsync(SessionStatePath, Encoding.UTF8);
                        if (!string.IsNullOrWhiteSpace(json))
                            await agent.ImportSessionAsync(json);
                    }
                    restored = true;
                }
                catch (Exception ex)
                {
                    Core.Services.Log.Error($"Agent 控制台会话恢复失败: {ex.Message}", "AgentConsole");
                }

                // ★ 成功才标记：失败还标记的话，后面每一轮都在"没恢复"的会话上跑，永远不再重试
                if (restored) SessionRestored.Add(agent, new object());
            }

            // UI 历史回填（只在会话流为空时；视图重建后回来不该是白板）
            if (Messages.Count > 0) return;
            try
            {
                var key = agent.CurrentSessionDbKey;
                if (string.IsNullOrWhiteSpace(key)) return;

                var items = await agent.LoadHistoryAsync(key!);
                if (items.Count == 0) return;

                _dispatcher.BeginInvoke(new Action(() =>
                {
                    if (Messages.Count > 0) return;   // 期间用户已经发消息，别插到前面
                    foreach (var it in items.Skip(Math.Max(0, items.Count - 60)))
                        Messages.Add(it);
                    RequestScroll();
                }));
            }
            catch { /* 历史回填失败不影响对话 */ }
        }
        finally
        {
            _restoreGate.Release();
        }
    }

    /// <summary>
    /// 每轮结束把会话状态落盘（原子写：tmp + Move 覆盖）。
    ///
    /// <para>用 <c>tmp + File.Move(overwrite)</c> 而不是直接 WriteAllText：写到一半崩溃
    /// 会留下半截 JSON，下次启动 Import 必然抛异常 ⇒ 记忆全丢。原子替换保证要么旧要么新。</para>
    /// </summary>
    private async Task PersistSessionAsync(IAgentService agent)
    {
        try
        {
            var json = await agent.ExportSessionAsync();
            if (string.IsNullOrWhiteSpace(json)) return;

            var dir = Path.GetDirectoryName(SessionStatePath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

            var tmp = SessionStatePath + ".tmp";
            await File.WriteAllTextAsync(tmp, json, new UTF8Encoding(false));
            File.Move(tmp, SessionStatePath, overwrite: true);

            // 同步写进会话索引头：切会话 / 重启后能从索引直接 Import 该会话的 state
            _dispatcher.BeginInvoke(new Action(() => UpdateCurrentSessionHeader(agent, json)));
        }
        catch (Exception ex)
        {
            Core.Services.Log.Error($"Agent 控制台会话保存失败: {ex.Message}", "AgentConsole");
        }
    }

    /// <summary>
    /// 按 zagent 规则渲染工具调用行：
    /// ① 第一个参数裸写（它就是"这次调用关于什么"）；
    /// ② 其余参数带名字 <c>key=value</c>；
    /// ③ 显式空值/未传不显示（默认值不是调用方想要的）；
    /// ④ 块参数（多行或超长，典型是 diff / 脚本）不挤在一行 —— 主行只留摘要，
    ///    原文交给折叠区（见 <see cref="JoinToolDetail"/>）。
    /// </summary>
    private static (string Line, string? BlockDetail) FormatToolCall(AgentToolCallTrace t)
    {
        var head = $"▶ {t.ToolName}";
        var args = t.Args;
        if (args == null || args.Count == 0)
            return (string.IsNullOrEmpty(t.ArgsSummary) ? head : $"{head}({t.ArgsSummary})", null);

        var shown = new List<string>();
        var blocks = new List<string>();
        foreach (var a in args)
        {
            var v = a.Value ?? "";
            if (string.IsNullOrWhiteSpace(v)) continue;   // ③ 未传/空值不显示
            if (IsBlockArg(v))
            {
                var lines = v.Split('\n').Length;
                shown.Add($"{a.Key}=<{lines} 行，{v.Length} 字符>");
                blocks.Add($"── {a.Key} ──\n{v}");
            }
            else if (shown.Count == 0)
            {
                shown.Add(TruncateArg(v, 90));            // ① 第一个裸写
            }
            else
            {
                shown.Add($"{a.Key}={TruncateArg(v, 60)}"); // ② 其余带名
            }
        }

        var line = shown.Count == 0 ? head : $"{head}({string.Join(", ", shown)})";
        return (line, blocks.Count == 0 ? null : string.Join("\n\n", blocks));
    }

    /// <summary>多行或超长文本视为块参数（diff / 脚本 / 大 JSON），不挤进调用行。</summary>
    private static bool IsBlockArg(string value)
        => value.Contains('\n') || value.Length > 200;

    private static string TruncateArg(string value, int max)
        => value.Length <= max ? value : value[..max] + "…";

    /// <summary>把块参数与结果详情拼进同一个折叠区（两处都可能有值，不能互相覆盖）。</summary>
    private static string? JoinToolDetail(string? existing, string? incoming)
    {
        // ★ diff 预览：块参数里若含 unified diff（apply_patch / edit），转成可读的
        //   ├ 行号 │ +/− 文本 格式，限 60 行（merry 的做法）—— 原始 diff 挤在纯文本里
        //   没法扫，但新建一个完整的 diff 控件成本过高，这里用等宽文本 + 符号前缀。
        if (!string.IsNullOrWhiteSpace(existing) && LooksLikeUnifiedDiff(existing))
            existing = RenderDiffPreview(existing);

        if (string.IsNullOrWhiteSpace(existing)) return string.IsNullOrWhiteSpace(incoming) ? null : incoming;
        if (string.IsNullOrWhiteSpace(incoming)) return existing;
        return existing + "\n\n── 结果 ──\n" + incoming;
    }

    /// <summary>是否像 git unified diff（有 --- a/、+++ b/ 与 @@ hunk 头）。</summary>
    private static bool LooksLikeUnifiedDiff(string text)
        => text.Contains("--- a/", StringComparison.Ordinal)
           && text.Contains("+++ b/", StringComparison.Ordinal)
           && text.Contains("@@", StringComparison.Ordinal);

    /// <summary>
    /// 把 unified diff 渲染成紧凑可读文本：文件头保留、hunk 头保留、
    /// 变更行加行号与 +/− 标记，最多 60 行，超出给 "+N more lines"。
    /// </summary>
    private static string RenderDiffPreview(string diff)
    {
        const int MaxLines = 60;
        var lines = diff.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
        var outLines = new List<string>();
        var newLineNo = 0;
        var oldLineNo = 0;
        var inHunk = false;

        foreach (var raw in lines)
        {
            var line = raw.Length > 240 ? raw[..240] + "…" : raw;

            if (line.StartsWith("--- ") || line.StartsWith("+++ "))
            {
                outLines.Add("  " + line);
                continue;
            }
            if (line.StartsWith("@@"))
            {
                // @@ -12,3 +12,4 @@ → 取新侧起始行号
                var plus = line.IndexOf('+');
                if (plus >= 0)
                {
                    var tail = line[(plus + 1)..];
                    var comma = tail.IndexOf(',');
                    var num = comma > 0 ? tail[..comma] : tail.Split(' ')[0];
                    if (int.TryParse(num, out var n)) newLineNo = n;
                }
                inHunk = true;
                outLines.Add("  " + line);
                continue;
            }
            if (!inHunk) continue;

            if (line.StartsWith('+'))
            {
                outLines.Add($"│{newLineNo,4} + {line[1..]}");
                newLineNo++;
            }
            else if (line.StartsWith('-'))
            {
                outLines.Add($"│{oldLineNo,4} - {line[1..]}");
                oldLineNo++;
            }
            else if (line.StartsWith(' '))
            {
                outLines.Add($"│{newLineNo,4}   {line[1..]}");
                newLineNo++;
                oldLineNo++;
            }

            if (outLines.Count >= MaxLines) break;
        }

        if (outLines.Count == 0) return diff;   // 解析不出来就原样返回，别把内容吞掉
        var total = lines.Length;
        if (total > MaxLines) outLines.Add($"… (+{total - MaxLines} more lines)");
        return string.Join("\n", outLines);
    }

    /// <summary>
    /// 复制最后一条 AI 回答到剪贴板。
    /// ★ 必须在 UI 线程调用 Clipboard（STA 要求）；用 try 包住——远程桌面/无交互会话
    ///   下剪贴板可能不可用，失败要给明确提示而不是静默。
    /// </summary>
    private void CopyLastAnswer()
    {
        try
        {
            var last = Messages.LastOrDefault(m => m.IsAi);
            var content = last?.Content ?? "";
            if (string.IsNullOrWhiteSpace(content))
            {
                Sys("最近一条回答是空的，没有可复制的内容。");
                return;
            }

            System.Windows.Clipboard.SetText(content);
            Sys($"✓ 已复制最近一条回答（{content.Length:N0} 字符）。");
        }
        catch (Exception ex)
        {
            Sys($"复制失败（剪贴板可能不可用）：{ex.Message}");
        }
    }

    /// <summary>往会话流加一条系统提示（类级版本，供会话管理等方法用）。</summary>
    private void Sys(string text)
    {
        Messages.Add(new ChatItem { Role = "System", Content = text });
        RequestScroll();
    }

    // ── 子代理事件处理（B 组）─────────────────────────────────────────────

    /// <summary>
    /// 子代理开始/结束干活。payload 非空＝开始，空串＝该次委派结束。
    /// 与聊天面板同一套语义：忙时在会话流里挂一条"🤝 子 Agent 正在处理…"，
    /// 委托结束移除；并发多个委派时按计数进退，只有最后一个结束才撤行。
    /// </summary>
    private void OnSubAgentActivity(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            _subAgentActiveCount = Math.Max(0, _subAgentActiveCount - 1);
            if (_subAgentActiveCount > 0) return;
            if (_subAgentActivityItem != null && Messages.Contains(_subAgentActivityItem))
                Messages.Remove(_subAgentActivityItem);
            _subAgentActivityItem = null;
            _subAgentActivityBase = null;
            return;
        }

        _subAgentActiveCount++;
        _subAgentActivityBase = text;
        if (_subAgentActivityItem == null)
        {
            _subAgentActivityItem = new ChatItem { Role = "System", Content = $"🤝 {text}" };
            Messages.Add(_subAgentActivityItem);
        }
        else
        {
            if (!Messages.Contains(_subAgentActivityItem)) Messages.Add(_subAgentActivityItem);
            _subAgentActivityItem.Content = $"🤝 {text}";
        }
        RequestScroll();
    }

    /// <summary>步进进度：把"正在处理"升级成"… · 4/20 步 · 当前 GenerateTestPlan"。</summary>
    private void OnSubAgentProgress((string AgentKey, string TaskId, int Steps, int MaxTurns, string? Tool) e)
    {
        if (_subAgentActivityItem == null) return;
        var step = e.MaxTurns > 0 ? $"{e.Steps}/{e.MaxTurns} 步" : $"{e.Steps} 步";
        var tool = string.IsNullOrWhiteSpace(e.Tool) ? "" : $" · 当前 {e.Tool}";
        var baseText = _subAgentActivityBase ?? "子 Agent 正在处理";
        _subAgentActivityItem.Content = $"🤝 {baseText} · {step}{tool}";
        RequestScroll();
    }

    /// <summary>
    /// 异步委派结束：写一条带状态/耗时/结论摘要的系统消息，并登记到任务列表。
    /// ★ 按会话 id 过滤——别的会话派出的任务不插进眼前这段对话。
    /// ★ 异步成功且 NotifyOnFinish 时**不在这里贴结论**（正文交给 agent 汇报，避免两遍）。
    /// </summary>
    private void OnSubAgentTaskCompleted(
        (string TaskId, string? SessionId, string AgentKey, string AgentName,
         SubAgentTaskState State, string? Result, double ElapsedSeconds, bool NotifyOnFinish) e)
    {
        var icon = e.State switch
        {
            SubAgentTaskState.Succeeded => "✅",
            SubAgentTaskState.Cancelled => "⏹",
            SubAgentTaskState.TimedOut => "⏰",
            _ => "⚠️",
        };
        var stateText = e.State switch
        {
            SubAgentTaskState.Succeeded => "已完成",
            SubAgentTaskState.Cancelled => "已取消",
            SubAgentTaskState.TimedOut => "超时中止",
            SubAgentTaskState.Failed => "失败",
            _ => "结束",
        };

        // 登记任务（列表是全局的，跨会话也能 /subagents 查看；但系统消息只进当前会话）
        var item = new SubAgentTaskItem
        {
            TaskId = e.TaskId,
            AgentName = e.AgentName,
            AgentKey = e.AgentKey,
            State = stateText,
            Icon = icon,
            ElapsedSeconds = e.ElapsedSeconds,
            Result = e.Result,
            SessionId = e.SessionId,
            FinishedAt = DateTime.Now,
        };
        _dispatcher.BeginInvoke(new Action(() =>
        {
            SubAgentTasks.Insert(0, item);
            while (SubAgentTasks.Count > MaxSubAgentTasks)
                SubAgentTasks.RemoveAt(SubAgentTasks.Count - 1);
            RaisePropertyChanged(nameof(HasSubAgentTasks));
        }));

        var isCurrentSession = string.IsNullOrEmpty(e.SessionId)
                               || string.Equals(e.SessionId, CurrentSessionId, StringComparison.Ordinal);
        if (!isCurrentSession) return;   // 别的会话的任务：只登记，不插消息

        var willWake = e.NotifyOnFinish && e.State == SubAgentTaskState.Succeeded
                       && !string.IsNullOrWhiteSpace(e.Result);
        if (willWake) return;            // 结论交给 agent 在下一轮汇报

        var head = $"{icon} 子 Agent「{e.AgentName}」任务 [{e.TaskId}] {stateText} · 用时 {e.ElapsedSeconds:F0}s";
        var body = "";
        if (!string.IsNullOrWhiteSpace(e.Result))
        {
            var text = e.Result!.Trim().Replace("\r", "");
            if (text.Length > 300) text = text[..300] + "…";
            body = "\n" + text;
        }
        var tail = e.State == SubAgentTaskState.Succeeded
            ? "\n（要看完整结果/产物路径，直接问它，或说「汇总这批结果」）"
            : "";
        Messages.Add(new ChatItem { Role = "System", Content = head + body + tail });
        RequestScroll();
    }

    // ── Hooks（B 组）───────────────────────────────────────────────────────

    /// <summary>
    /// 触发某生命周期 hook（后台执行，不阻塞对话）。有输出才回写会话流——
    /// 静默 hook（如日志脚本）不该在对话里刷屏；失败只显示一行⚠，不抛异常。
    /// </summary>
    private void FireHook(string ev, string context, string? toolName = null)
    {
        _ = Task.Run(async () =>
        {
            try
            {
                var results = await _hookEngine.RunAsync(ev, context, toolName);
                if (results.Count == 0) return;
                _dispatcher.BeginInvoke(new Action(() =>
                {
                    foreach (var r in results)
                    {
                        var mark = r.Ok ? "🪝" : "⚠️";
                        var body = string.IsNullOrWhiteSpace(r.Output)
                            ? (r.Ok ? "执行成功" : "执行失败")
                            : r.Output;
                        if (body.Length > 320) body = body[..320] + "…";
                        Messages.Add(new ChatItem
                        {
                            Role = "System",
                            Content = $"{mark} Hook「{r.HookName}」({r.Event})：{body}",
                        });
                    }
                    RequestScroll();
                }));
            }
            catch { /* hook 是可选增强，任何异常都不能影响对话 */ }
        });
    }

    /// <summary>/hooks：查看 / 生成示例配置 / 开关 / selftest 自测。</summary>
    private async Task ShowHooksAsync(string[] parts)
    {
        var hooks = _hookEngine.Load();
        var sub = parts.Length >= 2 ? parts[1].ToLowerInvariant() : "";

        // selftest（2026-12-11）：逐条跑配了 SelftestContext 的规则，把"写了却没生效"揪出来。
        if (sub == "selftest")
        {
            var cases = hooks.Count(h => h.Enabled && !string.IsNullOrWhiteSpace(h.SelftestContext));
            if (cases == 0)
            {
                Sys("没有可自测的 Hook：规则需同时 enabled=true 且配置 selftestContext（样例文本）。\n"
                    + "可选 selftestExpect=pass 表示样例应当放行（默认 block＝应被拦住）。");
                return;
            }
            Sys($"正在自测 {cases} 条 Hook 规则（样例喂给 HOOK_CONTEXT，不执行样例内容）…");
            List<Core.Services.HookSelftestResult> results;
            try { results = await _hookEngine.SelftestAsync(); }
            catch (Exception ex) { Sys($"自测失败：{ex.Message}"); return; }

            var failed = results.Count(r => !r.Passed);
            var selftestLines = results.Select(r =>
                $"  {(r.Passed ? "✓" : "✗")} {r.HookName}　期望{(r.ExpectedBlock ? "拦住" : "放行")}"
                + $" / 实际{(r.ActualBlock ? "拦住" : "放行")}"
                + (r.Failure is null ? "" : $"　—— {r.Failure}"));
            Sys($"Hook 自测：{results.Count - failed}/{results.Count} 通过。\n" + string.Join("\n", selftestLines)
                + "\n注：自测命中带 HOOK_SELFTEST=1 标记，不计入真实命中统计。");
            return;
        }

        if (sub == "init")
        {
            if (hooks.Count > 0)
            {
                Sys("已有 Hook 配置，未覆盖。用 /hooks 查看，或编辑 " + Core.Services.AgentHookEngine.HooksPath);
                return;
            }
            var sample = new List<Core.Services.AgentHook>
            {
                new()
                {
                    Name = "会话开始记日志", Event = "SessionStart",
                    Command = "Write-Output ('[hook] session started ' + (Get-Date -Format o))",
                    Enabled = false,
                    // 自测：期望这条规则输出日志、不拦住（pass）；样例文本随便给，脚本不看它
                    SelftestContext = "selftest sample", SelftestExpect = "pass",
                },
                new()
                {
                    Name = "命令后提示", Event = "PostToolUse", MatchTool = "RunScript",
                    Command = "Write-Output '[hook] 一条命令刚执行完'", Enabled = false,
                    SelftestContext = "selftest sample", SelftestExpect = "pass",
                },
            };
            _hookEngine.Save(sample);
            Sys($"✓ 已生成示例配置（默认全部禁用，需手动开启）：{Core.Services.AgentHookEngine.HooksPath}\n"
                + "编辑 enabled=true 后重启生效；或 /hooks on <名称> 开启。");
            return;
        }

        if (sub is "on" or "off" && parts.Length >= 3)
        {
            var enable = sub == "on";
            var name = string.Join(' ', parts.Skip(2));
            var hit = hooks.FirstOrDefault(h => string.Equals(h.Name, name, StringComparison.OrdinalIgnoreCase));
            if (hit == null) { Sys($"找不到 Hook「{name}」。用 /hooks 查看列表。"); return; }
            hit.Enabled = enable;
            _hookEngine.Save(hooks);
            Sys($"✓ Hook「{hit.Name}」已{(enable ? "开启" : "关闭")}。");
            return;
        }

        if (hooks.Count == 0)
        {
            Sys("暂无 Hook 配置。事件：UserPromptSubmit / PreToolUse / PostToolUse / Stop / SessionStart。\n"
                + "用法：/hooks init 生成示例 → 编辑 " + Core.Services.AgentHookEngine.HooksPath);
            return;
        }
        var lines = hooks.Select(h =>
            $"  {(h.Enabled ? "●" : "○")} {h.Name}　[{h.Event}]"
            + (string.IsNullOrWhiteSpace(h.MatchTool) ? "" : $" 工具={h.MatchTool}")
            + $"　{(h.Enabled ? "启用" : "禁用")}");
        Sys($"Hooks（配置：{Core.Services.AgentHookEngine.HooksPath}）：\n" + string.Join("\n", lines)
            + "\n用法：/hooks on|off <名称>；/hooks init 生成示例；/hooks selftest 自测规则是否真的生效。");
    }

    // ── 附件构建（B 组）────────────────────────────────────────────────────

    /// <summary>添加附件：过滤目录/不存在路径、按路径去重（忽略大小写）。返回新增数量。</summary>
    public int AddFiles(IEnumerable<string> paths)
    {
        var added = 0;
        foreach (var path in paths ?? Array.Empty<string>())
        {
            if (string.IsNullOrWhiteSpace(path) || Directory.Exists(path) || !File.Exists(path)) continue;
            if (UploadedFiles.Any(f => string.Equals(f.FilePath, path, StringComparison.OrdinalIgnoreCase))) continue;
            UploadedFiles.Add(new UploadedFileModel { FilePath = path, FileName = Path.GetFileName(path) });
            added++;
        }
        if (added > 0) RaisePropertyChanged(nameof(HasUploadedFiles));
        return added;
    }

    /// <summary>
    /// 把附件拼进 prompt：纯文本直读、文档走 SosTextExtractor、图片单独走 imagePaths。
    /// ★ GLM 端点不接受多模态 content（400/1210），此时图片降级成文字说明。
    /// 三条分支都必须交代清楚，任何一条"什么都不拼"＝静默丢附件。
    /// </summary>
    private async Task<(string Prompt, List<string> Images)> PrepareAttachmentPromptAsync(string originalText)
    {
        var files = UploadedFiles.ToList();
        if (files.Count == 0) return (originalText, new List<string>());

        var glm = IsActiveModelGlm();
        var images = new List<string>();
        var text = new StringBuilder(originalText);
        var inline = new StringBuilder();

        foreach (var file in files)
        {
            var ext = Path.GetExtension(file.FilePath);
            if (ChatAttachment.IsImageFile(file.FilePath))
            {
                if (glm) inline.AppendLine($"\n[图片: {file.FileName}] 当前模型不支持图片输入，未发送；请切换视觉模型或文字描述。");
                else images.Add(file.FilePath);
                continue;
            }

            var isText = new[] { ".txt", ".md", ".json", ".py", ".cs", ".js" }
                .Contains(ext, StringComparer.OrdinalIgnoreCase);
            string body = "";
            string failure = "";
            if (isText)
            {
                try { body = await File.ReadAllTextAsync(file.FilePath); }
                catch (Exception ex) { failure = ex.Message; }
            }
            else
            {
                try
                {
                    var data = await File.ReadAllBytesAsync(file.FilePath);
                    var (_, extracted, _, error) = Tools.Services.SosTextExtractor.Extract(file.FileName, data);
                    body = extracted;
                    failure = error;
                }
                catch (Exception ex) { failure = $"{ex.GetType().Name}: {ex.Message}"; }
            }

            if (string.IsNullOrEmpty(failure) && body.Length == 0)
                failure = "文档里没有可抽取的文字（可能是扫描件或纯图片）";

            if (!string.IsNullOrEmpty(failure))
                inline.AppendLine($"\n[文件: {file.FileName}] 未能读出正文：{failure}\n本地路径：{file.FilePath}\n"
                    + "（正文没有送到你手上，请如实说明读不出来及原因，不要假装看过。）");
            else
            {
                const int max = 60000;
                inline.AppendLine($"\n[文件: {file.FileName}]\n"
                    + (body.Length <= max ? body : body[..max] + $"\n…（正文共 {body.Length} 字，此处只送到 {max} 字）"));
            }
        }

        if (inline.Length > 0) text.AppendLine("\n\n--- 附件上下文 ---").Append(inline);
        if (images.Count > 0) text.AppendLine($"\n\n（随消息附带 {images.Count} 张图片：{string.Join("、", images.Select(Path.GetFileName))}）");
        return (text.ToString(), images);
    }

    /// <summary>当前 Chat 模型是否为 GLM（多模态会被端点 400 拒绝）。</summary>
    private bool IsActiveModelGlm()
    {
        try
        {
            var cfg = _storageService.ConfigModel;
            var active = AiModelResolver.Resolve(cfg.AiModels, AiTaskType.Chat, cfg.LastModelName);
            if (active == null) return false;
            var ep = active.Endpoint ?? "";
            var mdl = active.Model ?? "";
            return ep.Contains("bigmodel.cn", StringComparison.OrdinalIgnoreCase)
                || ep.Contains("z.ai", StringComparison.OrdinalIgnoreCase)
                || mdl.StartsWith("GLM", StringComparison.OrdinalIgnoreCase)
                || mdl.StartsWith("glm-", StringComparison.OrdinalIgnoreCase);
        }
        catch { return false; }
    }

    /// <summary>/subagents：列出最近的子代理任务（含运行中的提示）。</summary>
    private void ShowSubAgentTasks()
    {
        if (SubAgentTasks.Count == 0)
        {
            Sys("暂无子代理任务记录。委派通过 Agent 工具 RunSubAgent / StartSubAgent 发起。");
            return;
        }
        var lines = SubAgentTasks.Take(15).Select(t =>
            $"  {t.Icon} [{t.TaskId}] {t.AgentName}　{t.State} · {t.ElapsedSeconds:F0}s"
            + (string.IsNullOrEmpty(t.SessionId) ? "" : $" · 会话 {t.SessionId}"));
        Sys($"最近子代理任务（共 {SubAgentTasks.Count} 条）：\n" + string.Join("\n", lines));
    }

    // ── 多会话（2026-11-29，复用 SessionHeader 数据结构，独立索引文件）──────────────

    /// <summary>加载控制台会话索引。坏文件/空文件一律当空列表，不让 UI 起不来。</summary>
    private void LoadSessionIndex()
    {
        Sessions.Clear();
        try
        {
            if (!File.Exists(SessionIndexPath)) return;
            var json = File.ReadAllText(SessionIndexPath, Encoding.UTF8);
            var list = Newtonsoft.Json.JsonConvert.DeserializeObject<List<SessionHeader>>(json) ?? new();
            foreach (var h in list.OrderByDescending(s => s.LastUpdateTime)) Sessions.Add(h);
        }
        catch { /* 坏索引不杀 UI */ }

        // 首次运行没有索引：把当前 default 会话登记进去
        if (!Sessions.Any(s => s.SessionId == _currentSessionId))
        {
            Sessions.Add(new SessionHeader
            {
                SessionId = _currentSessionId,
                DisplayName = "默认会话",
                LastUpdateTime = DateTime.Now,
            });
            SaveSessionIndex();
        }
    }

    private void SaveSessionIndex()
    {
        try
        {
            var dir = Path.GetDirectoryName(SessionIndexPath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            var tmp = SessionIndexPath + ".tmp";
            File.WriteAllText(tmp,
                Newtonsoft.Json.JsonConvert.SerializeObject(Sessions, Newtonsoft.Json.Formatting.Indented),
                new UTF8Encoding(false));
            File.Move(tmp, SessionIndexPath, overwrite: true);
        }
        catch (Exception ex)
        {
            Core.Services.Log.Error($"Agent 控制台会话索引保存失败: {ex.Message}", "AgentConsole");
        }
    }

    /// <summary>把当前会话的 state / dbKey / 标题写进索引（切换或每轮结束时调）。</summary>
    private void UpdateCurrentSessionHeader(IAgentService? agent, string? stateJson = null)
    {
        var header = Sessions.FirstOrDefault(s => s.SessionId == _currentSessionId);
        if (header == null)
        {
            header = new SessionHeader { SessionId = _currentSessionId, DisplayName = _currentSessionId };
            Sessions.Add(header);
        }
        header.LastUpdateTime = DateTime.Now;
        if (!string.IsNullOrWhiteSpace(stateJson)) header.SessionStateJson = stateJson;
        if (agent != null && !string.IsNullOrWhiteSpace(agent.CurrentSessionDbKey))
            header.SessionDbKey = agent.CurrentSessionDbKey!;
        SaveSessionIndex();
        RaisePropertyChanged(nameof(CurrentSessionTitle));
    }

    /// <summary>
    /// 切换会话：先 Export 当前 → 写索引 → Import 目标 state → 重建 UI 会话流。
    /// ★ 共用同一个 Agent 实例（sessionIdProvider 延迟取当前 id），不 Replace ——
    ///   重建会把审批 broker / 工具池一起换掉，得不偿失。
    /// </summary>
    private async Task SwitchSessionAsync(string targetId)
    {
        if (string.IsNullOrWhiteSpace(targetId) || targetId == _currentSessionId)
        {
            Sys("已经是当前会话。");
            return;
        }
        var target = Sessions.FirstOrDefault(s => s.SessionId == targetId);
        if (target == null)
        {
            Sys($"找不到会话 {targetId}。用 /sessions 查看列表。");
            return;
        }
        if (IsBusy)
        {
            Sys("回答中不能切换会话，请等本轮结束或按 Esc 停止。");
            return;
        }

        // 1) 保存当前会话的 state（不丢本轮内容）
        var agent = _currentAgent;
        string? currentState = null;
        try { if (agent != null) currentState = await agent.ExportSessionAsync(); } catch { }
        UpdateCurrentSessionHeader(agent, currentState);

        // 2) 切 id（Goal / dbKey / state 文件都跟着走）
        _currentSessionId = target.SessionId;
        RefreshGoalSummary();
        RaisePropertyChanged(nameof(CurrentSessionTitle));

        // 3) Import 目标 state；没有 state 就从该会话的历史 DB 读
        Messages.Clear();
        _pendingTools.Clear();
        try
        {
            if (agent != null)
            {
                if (!string.IsNullOrWhiteSpace(target.SessionStateJson))
                    await agent.ImportSessionAsync(target.SessionStateJson!);
                else
                    await agent.ImportSessionAsync("");   // 新 session

                var key = agent.CurrentSessionDbKey;
                if (!string.IsNullOrWhiteSpace(key))
                {
                    var items = await agent.LoadHistoryAsync(key!);
                    foreach (var it in items.TakeLast(60)) Messages.Add(it);
                }
            }
        }
        catch (Exception ex)
        {
            Sys($"切换会话后恢复历史失败：{ex.Message}");
        }

        // 标记该实例已恢复（否则首次发送时 EnsureSessionRestored 会再 Import 一次旧档）
        if (agent != null)
        {
            SessionRestored.Remove(agent);
            SessionRestored.Add(agent, new object());
        }
        RequestScroll();
        Sys($"✓ 已切换到会话「{target.DisplayName}」");
    }

    /// <summary>
    /// 压缩上下文：不塞提示词给模型（那是假压缩）。
    ///
    /// <para>项目里的压缩本来就在**历史读取侧**跑（<c>VectorChatHistoryProvider.CompactAsync</c>
    /// = TrimToBudget 字符裁剪 + 工具回执折叠 + 摘要 + 滑动窗口，U29 相位闸门钉住
    /// "同一 run 只跑一次"）。所以这里做真实动作：Export 当前 state → 重新 Import
    /// （强制重建 in-memory session）→ 重新 LoadHistory（这一步就会跑现成的压缩管线）
    /// → 用压缩后的结果重建 UI 会话流。</para>
    /// </summary>
    private async Task CompactCurrentSessionAsync()
    {
        var agent = _currentAgent;
        if (agent == null)
        {
            Sys("Agent 尚未就绪，无法压缩。");
            return;
        }
        if (IsBusy)
        {
            Sys("回答中不能压缩，请等本轮结束或按 Esc 停止。");
            return;
        }

        try
        {
            var beforeCount = Messages.Count;
            var beforeChars = Messages.Sum(m => m.Content?.Length ?? 0);

            // 1) 导出 → 重新导入：强制丢掉 in-memory session，下一次读历史必然走压缩管线
            var state = await agent.ExportSessionAsync();
            if (!string.IsNullOrWhiteSpace(state))
                await agent.ImportSessionAsync(state!);

            // 2) 重新读历史（内部 TrimToBudget + CompactAsync 自动执行）
            var key = agent.CurrentSessionDbKey;
            var items = new List<ChatItem>();
            if (!string.IsNullOrWhiteSpace(key))
                items = await agent.LoadHistoryAsync(key!);

            // 3) 用压缩后的结果重建 UI 会话流
            _dispatcher.BeginInvoke(new Action(() =>
            {
                Messages.Clear();
                _pendingTools.Clear();
                foreach (var it in items.TakeLast(60)) Messages.Add(it);
                RequestScroll();
            }));

            var afterChars = items.Sum(m => m.Content?.Length ?? 0);
            Sys($"✓ 上下文已压缩：会话流 {beforeCount} → {items.Count} 条，"
                + $"文本 {beforeChars:N0} → {afterChars:N0} 字符。"
                + "模型侧历史也已按预算裁剪并生成摘要。");
        }
        catch (Exception ex)
        {
            Sys($"压缩失败：{ex.Message}");
        }
    }

    /// <summary>
    /// 回退到某条提问之前（2026-11-29）。<paramref name="arg"/> 可以是锚点序号（/rewind 列出来的 1..N）
    /// 或消息 id 前缀。
    ///
    /// <para>动的是**两套账**：历史库（模型这一轮看到什么）+ 会话树游标（界面看哪条分支），
    /// 顺序与失败语义见 <see cref="Shared.Services.SessionRewind"/>。</para>
    /// </summary>
    private async Task RewindToMessageAsync(string? arg)
    {
        if (IsBusy)
        {
            Sys("回答中不能回退，请等本轮结束或按 Esc 停止。");
            return;
        }

        var agent = _currentAgent ?? _hostedAgents.GetOrCreate(ConsoleAgentKey, BuildAgent);
        _currentAgent = agent;

        var anchors = Shared.Services.SessionRewind.ListAnchors(_currentSessionId);
        if (anchors.Count == 0)
        {
            Sys("这个会话还没有可回退的提问（或者会话日志还没落盘）。");
            return;
        }

        if (string.IsNullOrWhiteSpace(arg))
        {
            var lines = anchors.Select((a, i) =>
                $"  {i + 1}. [{a.At:HH:mm}] {a.Preview}  ({a.MsgId})");
            Sys("回退到哪一条提问**之前**？（该提问及其之后的内容会被移除，方便改了重发）\n"
                + string.Join("\n", lines)
                + "\n用法：/rewind <序号> 或 /rewind <消息 id 前缀>");
            return;
        }

        string? targetId = null;
        if (int.TryParse(arg, out var index) && index >= 1 && index <= anchors.Count)
            targetId = anchors[index - 1].MsgId;
        else
            targetId = anchors.FirstOrDefault(a =>
                a.MsgId.StartsWith(arg, StringComparison.OrdinalIgnoreCase)).MsgId;

        if (string.IsNullOrWhiteSpace(targetId))
        {
            Sys($"找不到锚点「{arg}」。先输入 /rewind 看列表。");
            return;
        }

        var preview = anchors.FirstOrDefault(a => a.MsgId == targetId).Preview;
        var result = await Shared.Services.SessionRewind.ToMessageAsync(agent, _currentSessionId, targetId);

        if (!result.Ok)
        {
            Sys($"回退失败：{result.Error}");
            return;
        }

        // ★ 会话状态文件是"上一版记忆"的快照：不删的话，下次恢复会把回退掉的内容又装回来
        try { if (File.Exists(SessionStatePath)) File.Delete(SessionStatePath); } catch { }

        // UI 按库（已截断）重建；库为空就只清空
        try
        {
            var dbKey = agent.CurrentSessionDbKey;
            var items = string.IsNullOrWhiteSpace(dbKey)
                ? new List<ChatItem>()
                : await agent.LoadHistoryAsync(dbKey!);

            await _dispatcher.InvokeAsync(() =>
            {
                Messages.Clear();
                _pendingTools.Clear();
                foreach (var it in items.TakeLast(60)) Messages.Add(it);
                RequestScroll();
            });
        }
        catch (Exception ex)
        {
            Sys($"回退已生效，但重建界面失败：{ex.Message}（重开页签即可）");
        }

        Sys($"✓ 已回退到「{preview}」之前：会话日志 −{result.RemovedMessages} 条，"
            + $"历史库 −{result.DeletedRows} 行。可以修改提问后重发。");
    }

    /// <summary>
    /// 跑一轮评测（2026-12-02，<c>/eval</c>）。
    ///
    /// <para><b>为什么现在才接</b>：<see cref="Agent.Eval.EvalRunner"/> 的执行体一直是注入的 ——
    /// 门禁能跑（从会话日志回算），但"在产品里主动跑一轮并记录轨迹"这条链没有入口，
    /// 于是"升级前后对比"只能靠历史日志碰运气。控制台本来就有 Agent 实例，
    /// 把 <see cref="Agent.Eval.LiveEvalExecutor"/> 接上即可，装配与线上完全一致。</para>
    ///
    /// <para><b>两个入口</b>：<c>/eval</c> 跑全部用例；<c>/eval &lt;用例id&gt;</c>（前缀）只跑匹配的。
    /// 每条只跑 1 次（控制台是交互场景，重复次数交给门禁/离线跑）。</para>
    ///
    /// <para><b>不配判定器</b>：需要语义判断的四项会如实标"未评分"，而不是记 0 分 ——
    /// 把"没做体检"记成"身体不合格"是最容易骗过自己的那种数。</para>
    /// </summary>
    private async Task RunEvalAsync(string? arg)
    {
        if (_evalService is null)
        {
            Sys("评测服务未装配（IEvalService 没有注册）。");
            return;
        }

        // ★★★ 2026-12-08（G14-A/B）：子命令。
        //   ★ 这三个分支**不受 IsBusy 限制**：它们只读/写一个 json（列表、基线），
        //     而"模型正在回答"不该成为"看一眼基线"的障碍。只有真跑评测要等本轮结束。
        var a = (arg ?? "").Trim();

        if (a.Equals("history", StringComparison.OrdinalIgnoreCase))
        {
            Sys(_evalService.ListReports());
            return;
        }

        if (a.Equals("status", StringComparison.OrdinalIgnoreCase))
        {
            Sys(_evalService.DescribeBaseline());
            return;
        }

        if (a.Equals("baseline", StringComparison.OrdinalIgnoreCase))
        {
            Sys(_evalService.SetBaselineFromLatest());
            return;
        }

        if (IsBusy)
        {
            Sys("回答中不能跑评测，请等本轮结束或按 Esc 停止。");
            return;
        }

        var agent = _currentAgent ?? _hostedAgents.GetOrCreate(ConsoleAgentKey, BuildAgent);
        _currentAgent = agent;

        var label = string.IsNullOrWhiteSpace(arg) ? "全部用例" : $"用例「{arg.Trim()}」";
        Sys($"开始评测：{label}（每条 1 次）…");

        // 评测可能跑几分钟：走服务层，UI 线程只等结果（内部 ConfigureAwait(false)）
        var text = await _evalService.RunAsync(() => agent, arg).ConfigureAwait(true);
        Sys(text);
    }

    /// <summary>
    /// <summary>
    /// /replay：把派发台账里的真实失败变成回放题并重跑（2026-12-11，第 5 项）。
    /// <para>gen=从失败记录生成题；list=列题；空=重跑全部；题号=只跑一道。</para>
    /// </summary>
    private async Task RunReplayAsync(string arg)
    {
        if (_replayService is null)
        {
            Sys("回放服务未装配（IReplayService 没有注册）。");
            return;
        }
        var a = (arg ?? "").Trim();

        if (a.Equals("gen", StringComparison.OrdinalIgnoreCase))
        {
            Sys(_replayService.Generate());
            return;
        }
        if (a.Equals("list", StringComparison.OrdinalIgnoreCase))
        {
            Sys(_replayService.List());
            return;
        }

        if (IsBusy)
        {
            Sys("回答中不能跑回放，请等本轮结束或按 Esc 停止。");
            return;
        }

        var agent = _currentAgent ?? _hostedAgents.GetOrCreate(ConsoleAgentKey, BuildAgent);
        _currentAgent = agent;

        Sys($"开始回放{(string.IsNullOrEmpty(a) ? "全部题" : $"题「{a}」")}（重跑原任务，看现在能不能做成）…");
        var text = await _replayService.RunAsync(() => agent, a).ConfigureAwait(true);
        Sys(text);
    }


    /// <summary>
    /// 把当前对话分叉成一个新会话（2026-11-29，Esc Esc / <c>/fork</c>）。
    ///
    /// <para>分叉 = **复制**：日志树复制到 `<新id>.messages.jsonl`（msgId 重新分配，两边此后独立），
    /// 历史库复制到新 <c>SessionDbKey</c>（模型才不会"忘了刚才"），会话状态复制进新会话头。
    /// 原会话一个字节都不动，随时 <c>/resume</c> 切回。</para>
    /// </summary>
    public async Task ForkConversationAsync()
    {
        if (IsBusy)
        {
            Messages.Add(new ChatItem { Role = "System", Content = "回答中不能分叉，请等本轮结束或按 Esc 停止。" });
            RequestScroll();
            return;
        }

        if (string.IsNullOrEmpty(_currentSessionId) || _currentSessionId == "default")
        {
            Messages.Add(new ChatItem { Role = "System", Content = "先聊几句再分叉（当前会话还没有内容）。" });
            RequestScroll();
            return;
        }

        var agent = _currentAgent ?? _hostedAgents.GetOrCreate(ConsoleAgentKey, BuildAgent);
        _currentAgent = agent;

        string? state = null;
        try { state = await agent.ExportSessionAsync(); } catch { }
        UpdateCurrentSessionHeader(agent, state);

        var oldDbKey = agent.CurrentSessionDbKey;
        var leaf = Core.Services.AgentSessionLog.ReadLeaf(_currentSessionId);
        var newId = "s" + DateTime.Now.ToString("yyyyMMdd-HHmmss") + "-f" + Guid.NewGuid().ToString("N")[..4];
        var newDbKey = Guid.NewGuid().ToString("N");

        var copiedLog = Core.Services.AgentSessionLog.ForkToNewSession(_currentSessionId, leaf, newId, newDbKey);
        if (copiedLog == 0)
        {
            Messages.Add(new ChatItem { Role = "System", Content = "分叉失败：这个会话还没有可复制的消息。" });
            RequestScroll();
            return;
        }

        var copiedRows = 0;
        try { copiedRows = await agent.CloneHistoryToAsync(newDbKey); }
        catch (Exception ex)
        {
            Sys($"⚠ 分叉时复制历史库失败：{ex.Message}（新会话可能缺少部分上下文）");
        }

        // ★ 状态里的库键必须换成新的：否则 Import 之后模型又写回原会话的库（"分叉了但没分开"）
        var newState = string.IsNullOrWhiteSpace(oldDbKey)
            ? state
            : state?.Replace(oldDbKey!, newDbKey, StringComparison.Ordinal);

        var title = string.IsNullOrWhiteSpace(CurrentSessionTitle) ? _currentSessionId : CurrentSessionTitle;
        _currentSessionId = newId;
        Sessions.Add(new SessionHeader
        {
            SessionId = newId,
            DisplayName = $"{title} · 分叉",
            LastUpdateTime = DateTime.Now,
            SessionDbKey = newDbKey,
            SessionStateJson = newState,
        });
        SaveSessionIndex();
        RaisePropertyChanged(nameof(CurrentSessionTitle));

        try
        {
            if (!string.IsNullOrWhiteSpace(newState)) await agent.ImportSessionAsync(newState!);
        }
        catch (Exception ex) { Sys($"⚠ 已建好新会话，但恢复上下文失败：{ex.Message}"); }

        SessionRestored.Remove(agent);
        SessionRestored.Add(agent, new object());

        // 界面内容保持不变：分叉点是当前末端，历史一模一样；接下来的对话才分道扬镳
        Sys($"✓ 已分叉为「{title} · 分叉」：日志 {copiedLog} 条 / 历史 {copiedRows} 行。"
            + "原会话保留，用 /sessions 或 /resume 切回。");
        RequestScroll();
    }

    /// <summary>新建会话：Export 当前 → 生成 id → 空 state → 切过去。</summary>
    private async Task NewSessionAsync(string? name = null)
    {
        if (IsBusy)
        {
            Sys("回答中不能新建会话，请等本轮结束或按 Esc 停止。");
            return;
        }

        var agent = _currentAgent;
        string? currentState = null;
        try { if (agent != null) currentState = await agent.ExportSessionAsync(); } catch { }
        UpdateCurrentSessionHeader(agent, currentState);

        var id = "s" + DateTime.Now.ToString("yyyyMMdd-HHmmss");
        _currentSessionId = id;
        Sessions.Add(new SessionHeader
        {
            SessionId = id,
            DisplayName = string.IsNullOrWhiteSpace(name) ? "新会话" : name!,
            LastUpdateTime = DateTime.Now,
        });
        SaveSessionIndex();
        RefreshGoalSummary();
        RaisePropertyChanged(nameof(CurrentSessionTitle));

        Messages.Clear();
        _pendingTools.Clear();
        try
        {
            if (agent != null) await agent.ImportSessionAsync("");
            if (agent != null)
            {
                SessionRestored.Remove(agent);
                SessionRestored.Add(agent, new object());
            }
        }
        catch { }

        RequestScroll();
        Sys($"✓ 已新建会话「{Sessions.Last().DisplayName}」");
    }

    /// <summary>构建控制台专用 Agent（工具/技能/MCP/审批/模式全部读配置真源，与聊天面板同口径）。</summary>
    private IAgentService BuildAgent()
    {
        // 装配搬到 Core.Services.AgentProfile：宿主 / 未来的批处理 CLI 用的是同一段逻辑。
        // 控制台只提供"身份（名字、提示词）+ 内联审批"，其余参数由配置真源决定。
        var tool = _storageService.ToolModel;
        return Core.Services.AgentProfile.CreateChat(
            factory: _agentFactory,
            tool: tool,
            enabledTools: _appContext.EnabledTools,
            sessionIdProvider: () => CurrentSessionId,
            name: "LogAgentConsole",
            instructions: "你是 TestStudio 的终端助手，在日志面板的 Agent 控制台里回答用户。"
                          + "回答简洁直接；涉及命令/文件操作时先说明再执行。"
                          // ★ @ 文件引用：模型必须知道那不是普通文本，而是工作区文件路径
                          + "用户消息里的 @路径 是对工作区文件的引用，需要内容时用 ReadFile 读取。",
            // ★ 内联审批：卡片进会话流，不弹模态框（Auto 模式下不会被调用）
            approvalBroker: _approvalBroker);
    }

    /// <summary>
    /// 视图加载时恢复会话 —— 只是打开页签、还没发消息时也要能看到上次的对话。
    /// 不发消息就恢复不了的话，用户切个页签回来看到白板，同样会觉得"没记忆"。
    /// </summary>
    public async Task RestoreOnLoadAsync()
    {
        try
        {
            if (!_agentFactory.IsInitialized) return;
            var agent = _hostedAgents.GetOrCreate(ConsoleAgentKey, BuildAgent);
            _currentAgent = agent;
            await EnsureSessionRestoredAsync(agent);

            // ★ B 组 Hook：SessionStart（打开页签、会话恢复后触发一次）
            FireHook("SessionStart", $"session={CurrentSessionId}");
        }
        catch { /* 恢复失败不影响正常使用 */ }
    }

    /// <summary>
    /// 本地斜杠命令（不进模型）。返回 true 表示已处理。
    /// 覆盖 Claude Code / Codex 里最常用的一批：/clear /help /cost /context /model /plan /compact /new。
    /// </summary>
    private async Task<bool> HandleSlashCommandAsync(string text)
    {
        if (!text.StartsWith('/')) return false;

        // ★ 2026-11-29：命令名只取**首段**。整行 `/skills on` 若直接 switch，
        //   永远匹配不到 case "/skills" —— 用户实测就是「未知命令」。
        var parts = text.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0) return false;
        var cmd = parts[0].ToLowerInvariant();

        void Sys(string s)
        {
            Messages.Add(new ChatItem { Role = "System", Content = s });
            RequestScroll();
        }

        switch (cmd)
        {
            case "/clear" or "/reset":
                ClearConversation();
                return true;

            case "/copy":
                CopyLastAnswer();
                return true;

            case "/sessions":
            {
                var list = Sessions.OrderByDescending(s => s.LastUpdateTime)
                    .Select(s => $"  • {s.SessionId}　{s.DisplayName}"
                                + (s.SessionId == _currentSessionId ? "  ← 当前" : "")
                                + $"（{s.LastUpdateTime:MM-dd HH:mm}）");
                Sys($"会话（{Sessions.Count} 个）：\n" + string.Join("\n", list)
                    + "\n用法：/resume <id> 切换；/new [名称] 新建。");
                return true;
            }

            case "/new":
            {
                var name = string.Join(' ', parts.Skip(1));
                await NewSessionAsync(string.IsNullOrWhiteSpace(name) ? null : name);
                return true;
            }

            case "/resume":
            {
                if (parts.Length < 2)
                {
                    Sys("用法：/resume <会话 id>（/sessions 查看列表）");
                    return true;
                }
                await SwitchSessionAsync(parts[1]);
                return true;
            }

            case "/help":
                Sys("可用命令：\n"
                    + "/clear   清空当前会话（保留 Goal）\n"
                    + "/copy    复制最近一条 AI 回答\n"
                    + "/sessions 列出会话　/resume <id> 切换　/new [名] 新建\n"
                    + "/cost    查看本会话 token 用量\n"
                    + "/context 查看上下文占用与配置\n"
                    + "/model   查看当前模型\n"
                    + "/skills  查看技能开关；/skills on|off 切换\n"
                    + "/mcp     查看 MCP 开关；/mcp on|off 切换\n"
                    + "/plan    设定目标与轮次预算（/plan 目标 8）；/plan 查看\n"
                    + "/goal    查看目标；/goal clear 清除（/clear 不清目标）\n"
                    + "/compact 压缩上下文（提示模型总结后继续）\n"
                    + "/subagents 查看最近的子代理任务（谁在干、耗时、结果）\n"
                    + "/hooks    查看 Hook；/hooks init 生成示例；/hooks on|off <名称>\n"
                    + "/rewind   回退到某条提问之前（/rewind 列出锚点；Esc Esc 分叉当前对话）\n"
                    + "/eval     跑一轮评测（/eval 全部；/eval <用例id> 单条；需模型可用）\n"
                    + "          /eval history 历史报告；/eval status 当前基线\n"
                    + "          /eval baseline 接受最近一次为新基准（退化被认可时用）\n"
                    + "\n@ 引用工作区文件（当前产品版本目录）；回答中按 Enter 为插话（Steer）。");
                return true;

            case "/skills":
                await HandleToggleCommandAsync(isSkills: true, text);
                return true;

            case "/mcp":
                await HandleToggleCommandAsync(isSkills: false, text);
                return true;

            case "/cost":
                Sys($"本会话用量：输入 {_sessionPromptTokens:N0} / 输出 {_sessionCompletionTokens:N0} tokens\n"
                    + $"最近一轮：输入 {_lastPromptTokens:N0} / 输出 {_lastCompletionTokens:N0}");
                return true;

            case "/context":
            {
                var tool = _storageService.ToolModel;
                Sys($"当前配置：模式={tool.ChatMode}，审批={tool.ApprovalMode}，"
                    + $"技能={(tool.IsSkillsEnabled ? "开" : "关")}，MCP={(tool.IsMcpEnabled ? "开" : "关")}，"
                    + $"可用工具 {_appContext.EnabledTools?.Count ?? 0} 个\n"
                    + $"最近一轮 token：输入 {_lastPromptTokens:N0} / 输出 {_lastCompletionTokens:N0}");
                return true;
            }

            case "/model":
            {
                var cfg = _storageService.ConfigModel;
                Sys($"当前模型：{cfg.LastModelName ?? "（未设置）"}");
                return true;
            }

            case "/grill-me":
            case "/grill":
            {
                // ★ 2026-12-11：苏格拉底式需求锁定（融合 grill-me + dev-expert 门控）。
                //   /grill-me [主题] 启动；status 进度；off 退出；skip 退出协议(降级)。
                var arg = parts.Length >= 2 ? parts[1].ToLowerInvariant() : "";
                var key = CurrentSessionId;
                var st = Core.Models.GrillMode.Get(key);

                if (arg is "off" or "exit" or "stop")
                {
                    Core.Models.GrillMode.Stop(key);
                    Sys("已退出 Grill 模式。");
                    return true;
                }
                if (arg is "status" or "s")
                {
                    // ★ 2026-12-11：内存没有就试磁盘恢复（跨会话恢复入口）。
                    if (st is not null)
                    {
                        Sys(Core.Models.GrillMode.RenderProgress(st));
                        return true;
                    }
                    var restored = Core.Models.GrillMode.Restore(key);
                    if (restored is not null)
                    {
                        Sys($"✓ 已从磁盘恢复锁定卡状态：{restored.CardPath}\n"
                            + Core.Models.GrillMode.RenderProgress(restored));
                        return true;
                    }
                    var disk = Core.Models.GrillMode.DiskCard(key);
                    Sys(disk is null
                        ? "当前会话未开启 Grill 模式，磁盘上也没有锁定卡。"
                        : $"当前会话未开启 Grill 模式；磁盘最近卡片：{disk.Path}（{disk.State}）");
                    return true;
                }
                if (arg is "skip" or "direct")
                {
                    if (st is null) Sys("当前会话未开启 Grill 模式。");
                    else if (st.Tier == Core.Models.GrillMode.Tier.Q0Info)
                        Sys("Q0 信息查询不需要门控，也无需降级。");
                    else if (Core.Models.GrillMode.HasCriticalMarker(st.Topic))
                        Sys("阻塞：本任务命中 Q3 硬卡（不可逆/生产配置/数据库/权限/凭证/隐私），不允许跳过。请提供缺失信息。");
                    else
                    {
                        st.State = Core.Models.GrillMode.LockState.Degraded;
                        // ★ 2026-12-11：降级必须落盘——硬闸只认磁盘卡片。
                        var cardPath = Core.Models.GrillMode.Persist(key);
                        Sys("已进入退出协议：停止追问，但模型必须输出「假设清单 + 风险声明」并降低自主度。\n"
                            + (cardPath is null
                                ? "⚠ 降级卡未落盘（数据根不可写），硬闸不会放行。"
                                : $"降级卡已落盘：{cardPath}"));
                    }
                    return true;
                }

                var topic = arg is "on" or "start" or ""
                    ? string.Join(' ', parts.Skip(2))
                    : string.Join(' ', parts.Skip(1));
                var tier = Core.Models.GrillMode.DecideTier(topic);
                var limits = Core.Models.GrillMode.Limits(tier);
                var session = Core.Models.GrillMode.Start(key, topic);
                session.Tier = tier;
                session.MaxRounds = limits.MaxRounds;
                if (tier == Core.Models.GrillMode.Tier.Q0Info)
                    session.State = Core.Models.GrillMode.LockState.Locked;
                Sys($"✓ Grill 模式已开启（{tier} · 最多 {limits.MaxRounds} 轮 · 每轮≤{limits.QuestionsPerRound} 问）："
                    + "模型会一次一题拷问到需求锁定；/grill-me status 看进度，off 退出，skip 退出协议。");
                var existingCard = Core.Models.GrillMode.DiskCard(key);
                if (existingCard is { Accepted: true })
                    Sys($"（磁盘上已有锁定卡，硬闸会先认它：{existingCard.Path}）");
                return true;
            }

            case "/plan":
            {
                // ★ 2026-11-29：从"塞提示词"升级为真正设定 Goal —— 复用项目已有的
                //   AgentGoalStore（乐观锁 + 轮次预算 + 熔断），会话 key 与模型侧一致。
                //   /plan [目标] [预算]；不带参数 = 查看当前目标。
                var objective = parts.Length >= 2
                    ? string.Join(' ', parts.Skip(1))
                    : "";
                if (objective.Length == 0)
                {
                    Sys(Core.Services.AgentGoalStore.Render(
                            Core.Services.AgentGoalStore.Load(CurrentSessionId))
                        + "\n用法：/plan 目标描述 [轮次预算，默认 5]；预算耗尽会自动停并提示。");
                    return true;
                }

                // 末尾若是纯数字则当预算（"/plan 重构登录 8"）
                var maxRounds = 5;
                var lastSpace = objective.LastIndexOf(' ');
                if (lastSpace > 0 && int.TryParse(objective[(lastSpace + 1)..], out var budget)
                    && budget >= Core.Services.AgentGoalStore.MinRounds)
                {
                    maxRounds = Math.Min(budget, Core.Services.AgentGoalStore.MaxRoundsCap);
                    objective = objective[..lastSpace];
                }

                var goal = new Core.Services.AgentGoal
                {
                    Objective = objective,
                    MaxRounds = maxRounds,
                    Phase = Core.Services.GoalPhase.Active,
                };
                Core.Services.AgentGoalStore.Save(CurrentSessionId, goal);
                RefreshGoalSummary();
                Sys("✓ 目标已设定（每轮对话消耗 1 次预算，耗尽自动停止）：\n"
                    + Core.Services.AgentGoalStore.Render(goal));
                return true;
            }

            case "/goal":
            {
                var sub = parts.Length >= 2 ? parts[1].ToLowerInvariant() : "";
                if (sub is "clear" or "off" or "reset")
                {
                    Core.Services.AgentGoalStore.Save(CurrentSessionId, null);
                    RefreshGoalSummary();
                    Sys("✓ 目标已清除。");
                }
                else
                {
                    Sys(Core.Services.AgentGoalStore.Render(
                            Core.Services.AgentGoalStore.Load(CurrentSessionId))
                        + "\n用法：/goal 查看；/goal clear 清除目标。");
                }
                return true;
            }

            case "/compact":
                await CompactCurrentSessionAsync();
                return true;

            case "/subagents":
                ShowSubAgentTasks();
                return true;

            case "/hooks":
                await ShowHooksAsync(parts);
                return true;

            case "/rewind" or "/undo":
                await RewindToMessageAsync(parts.Skip(1).FirstOrDefault());
                return true;

            case "/fork":
                await ForkConversationAsync();
                return true;

            case "/replay":
                await RunReplayAsync(string.Join(" ", parts.Skip(1)).Trim());
                return true;

            case "/eval":
                // ★ 2026-12-02：把 live 评测执行器接上（此前只有门禁在跑离线回算）
                // ★ 2026-12-08（G14-A/B）：参数要**全部拼起来**，不能只取第一个 ——
                //   `/eval baseline v3.2 发版` 的备注是「v3.2 发版」，只取 parts[1] 会丢掉"发版"。
                //   单条用例 `/eval case-007` 拼起来仍是原样，不受影响。
                await RunEvalAsync(string.Join(" ", parts.Skip(1)).Trim());
                return true;

            default:
                Sys($"未知命令：{text}。输入 /help 查看可用命令。");
                return true;
        }
    }

    /// <summary>
    /// 列出可用技能：工作区 <c>Templates/SkillTemplates</c>（用户自建，同名优先）
    /// + 发行库 <c>&lt;exe&gt;\TestStudio\DefaultSkills</c>（只读内置）。
    /// 两棵根与 <c>AgentFactory.BuildSkillsProvider</c> 完全一致 —— 列出来的就是真能用的。
    ///
    /// <para>★★★ 2026-11-30：内置技能的根是 <see cref="Core.Services.SkillPaths.ReleaseRoot"/>
    /// （发行资产，跟 exe 走），**不是** <c>DataRoot.Resolve()</c>。数据根默认搬到
    /// <c>%USERPROFILE%\TestStudio</c> 之后，原来那句 <c>Path.Combine(Resolve(), "DefaultSkills")</c>
    /// 指向一个不存在的目录 —— 控制台 <c>/skills</c> 一个内置技能都列不出来，
    /// 而 Agent 侧照常能加载（两套路径各算一次），用户会以为"技能丢了"。</para>
    /// </summary>
    private List<string> EnumerateSkills()
    {
        var result = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void Scan(string? dir, string tag)
        {
            if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir)) return;
            try
            {
                foreach (var d in Directory.EnumerateDirectories(dir))
                {
                    var name = Path.GetFileName(d);
                    if (string.IsNullOrEmpty(name) || name.StartsWith('_') || name.StartsWith('.')) continue;
                    if (!seen.Add(name)) continue;   // 同名时工作区优先（先扫）
                    result.Add(tag.Length == 0 ? name : $"{name}（{tag}）");
                }
            }
            catch { /* 权限/占用目录跳过 */ }
        }

        // 工作区 overlay：WorkspaceRoot 为空时**不要**退回 ""——那样 Path.Combine 会产出
        // 相对路径 "Templates\SkillTemplates"，扫描结果取决于进程当前目录。
        var wsRoot = _storageService.WorkspaceRoot;
        if (!string.IsNullOrWhiteSpace(wsRoot))
        {
            try
            {
                Scan(Path.Combine(wsRoot, "Templates", "SkillTemplates"), "工作区");
            }
            catch { }
        }

        // ★ 2026-12-07：用户级根（跨工作区生效，与 Agent 侧 SkillLibrary.ResolveRoots 同口径）。
        //   漏掉这一棵的症状：Agent 明明能用个人技能，控制台 /skills 却一个都不列。
        try
        {
            Scan(Core.Services.SkillPaths.UserRoot, "个人");
        }
        catch { }

        try
        {
            Scan(Core.Services.SkillPaths.ReleaseRoot, "");
        }
        catch { }

        result.Sort(StringComparer.OrdinalIgnoreCase);
        return result;
    }

    /// <summary>
    /// <c>/skills</c>、<c>/mcp</c> 的查看与开关。
    ///
    /// <para>切换必须**重建 Agent**（技能/MCP 是装配期定型的东西，改配置对已建实例无效），
    /// 而重建会换实例 ⇒ 必须先把会话状态导出来再导进新实例，否则"切个开关上下文全丢"，
    /// 这是比开关不生效更伤人的体验。</para>
    /// </summary>
    private async Task HandleToggleCommandAsync(bool isSkills, string rawCommand)
    {
        var label = isSkills ? "技能" : "MCP";
        var cmd = isSkills ? "/skills" : "/mcp";
        var tool = _storageService.ToolModel;
        var current = isSkills ? tool.IsSkillsEnabled : tool.IsMcpEnabled;

        void Sys(string s)
        {
            Messages.Add(new ChatItem { Role = "System", Content = s });
            RequestScroll();
        }

        var parts = rawCommand.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 2)
        {
            // ★ 2026-11-29：只报"已开启/用法"等于没回答 —— 用户要的是**有哪些技能**。
            if (isSkills)
            {
                var skills = EnumerateSkills();
                var list = skills.Count == 0
                    ? "  （未找到技能目录：工作区 Templates/SkillTemplates 与内置 DefaultSkills 都是空的）"
                    : string.Join("\n", skills.Select(s => "  • " + s));
                Sys($"技能：{(current ? "已开启" : "已关闭")}　共 {skills.Count} 个\n{list}\n"
                    + $"用法：{cmd} on | off");
            }
            else
            {
                Sys($"{label}：{(current ? "已开启" : "已关闭")}\n"
                    + $"用法：{cmd} on | off（切换会重建 Agent，会话上下文会保留）");
            }
            return;
        }

        var arg = parts[1].ToLowerInvariant();
        if (arg is not ("on" or "off" or "true" or "false" or "1" or "0"))
        {
            Sys($"参数无效：{parts[1]}。可用 on / off。");
            return;
        }

        // ★★★ 2026-11-29(P1-17)：**运行中拒绝切换**。切换会 Replace 底层 Agent 并 Import
        //   会话状态；正在流式输出时替换实例，会让本轮后续工具调用落到不同实例、旧实例释放时
        //   影响在途任务，还可能串写会话。查看（无参数）是安全的，只有 on/off 拦。
        if (IsBusy)
        {
            Sys($"{label}正在运行中，无法切换（会重建 Agent 并打断本轮）。请等本轮结束后再执行 {cmd} {(arg is "on" or "true" or "1" ? "on" : "off")}。");
            return;
        }

        var enable = arg is "on" or "true" or "1";
        if (enable == current)
        {
            Sys($"{label}已经是{(enable ? "开启" : "关闭")}状态，无需切换。");
            return;
        }

        // 1) 先把会话状态导出（切开关不能丢上下文）
        string? state = null;
        try
        {
            if (_currentAgent != null) state = await _currentAgent.ExportSessionAsync();
        }
        catch { }

        // 2) 改配置并落盘
        if (isSkills) tool.IsSkillsEnabled = enable;
        else tool.IsMcpEnabled = enable;
        try { _storageService.SaveToolConfig(); } catch { }

        // 3) 重建实例。★ 必须用 Replace：GetOrCreate 会把旧实例还回来（"切了没生效"）
        try
        {
            var fresh = _hostedAgents.Replace(ConsoleAgentKey, BuildAgent, releaseOld: !IsBusy);
            _currentAgent = fresh;

            // 4) 把会话搬过去，并标记"已恢复"——否则下次 EnsureSessionRestored 会再 Import
            //    磁盘上的旧档，把刚搬过来的上下文覆盖回去
            if (!string.IsNullOrWhiteSpace(state))
            {
                try { await fresh.ImportSessionAsync(state!); } catch { }
            }
            SessionRestored.Remove(fresh);
            SessionRestored.Add(fresh, new object());

            Sys($"{label}已{(enable ? "开启" : "关闭")}：Agent 已重建，会话上下文已保留。"
                + (isSkills ? "" : (enable ? "\n（若 MCP 服务未启动，工具仍不可用；请在 AI 管理面板确认服务状态）" : "")));
        }
        catch (Exception ex)
        {
            Sys($"{label}切换失败：{ex.Message}");
        }
    }

    /// <summary>发送一条用户输入到 Agent 一轮（流式）。忙时走插话 Steer。</summary>
    public async Task SendAsync()
    {
        var text = (InputText ?? "").Trim();
        if (text.Length == 0) return;

        // ★ 忙时插话（Steer）：不新起一轮，在下一个工具边界并入当前轮
        if (IsBusy)
        {
            // ★ 2026-11-29：忙时斜杠命令**不能静默丢弃**（旧写直接 return，
            //   用户体感就是"命令无法查询"）。只读命令照常执行，切换类明确拒绝。
            if (text.StartsWith("/"))
            {
                InputText = "";
                var head = text.Split(' ', StringSplitOptions.RemoveEmptyEntries)[0].ToLowerInvariant();
                if (head is "/skills" or "/mcp" or "/cost" or "/context" or "/model" or "/help")
                {
                    try { await HandleSlashCommandAsync(text); }
                    catch (Exception ex)
                    {
                        Messages.Add(new ChatItem { Role = "System", Content = $"命令执行失败：{ex.Message}" });
                    }
                }
                else
                {
                    Messages.Add(new ChatItem
                    {
                        Role = "System",
                        Content = "回答中只能查询（/skills /mcp /cost /context /model /help）；切换类命令请等本轮结束。"
                    });
                }
                RequestScroll();
                return;
            }

            InputText = "";
            var steered = false;
            try { steered = _currentAgent?.Steer(text) ?? false; } catch { }
            Messages.Add(new ChatItem
            {
                Role = "System",
                Content = steered
                    ? $"↪ 已插话（将在下一个工具边界生效）：{text}"
                    : "↪ 当前轮已结束，插话未生效"
            });
            RequestScroll();
            return;
        }

        // ★ 提交即记入历史（Esc/停止时不记，避免半截输入污染）
        if (!text.StartsWith('/')) RecordInputHistory(text);

        // 斜杠命令在本地处理，不进模型。
        // ★ 2026-11-29：必须 await —— 旧写法 `_ = HandleToggleCommandAsync(...)` 会把异常
        //   整个吞掉，命令内部一出错界面就"什么都没发生"（用户体感＝"无法查询"）。
        if (text.StartsWith('/'))
        {
            InputText = "";
            try
            {
                await HandleSlashCommandAsync(text);
            }
            catch (Exception ex)
            {
                Messages.Add(new ChatItem { Role = "System", Content = $"命令执行失败：{ex.Message}" });
                RequestScroll();
            }
            return;
        }

        InputText = "";

        // ★★★ 2026-11-29(P1-16)：**进入发送即置忙**，且捕获本轮代次与取消源。
        //   旧实现 IsBusy=true 放在附件准备(POST 到读文件)之后——附件多/大时准备要几百毫秒，
        //   期间连按 Enter 会反复进入本方法，共享 _cts 被释放/替换、旧 run 的 finally 清掉
        //   新 run 的忙碌状态。现在忙标记前置，并用 _runSeq 保证只有"本轮自己"的 finally
        //   能清状态（见下方 finally）。
        var mySeq = ++_runSeq;
        IsBusy = true;
        CanContinue = false;   // 新一轮开始：上轮的"继续"入口失效
        _cts?.Dispose();
        _cts = new CancellationTokenSource();
        var ct = _cts.Token;

        // ★ B 组 Hook：UserPromptSubmit —— 在发给模型之前触发（如记录问题、注入上下文）
        FireHook("UserPromptSubmit", text);

        // ★ B 组：附件先拼进 prompt（图片走 imagePaths），然后本轮附件清空。
        //   注意 text 变量在 Steer/命令判定之前已取好，这里重绑定为带附件上下文的版本。
        var (promptText, imagePaths) = await PrepareAttachmentPromptAsync(text);
        if (UploadedFiles.Count > 0)
        {
            UploadedFiles.Clear();
            RaisePropertyChanged(nameof(HasUploadedFiles));
        }

        var userBubble = new ChatItem { Role = "User", Content = text };
        if (imagePaths.Count > 0)
            foreach (var img in imagePaths)
                userBubble.Attachments.Add(ChatAttachment.From(img));
        Messages.Add(userBubble);
        var ai = new ChatItem { Role = "AI", IsStreaming = true };
        Messages.Add(ai);
        RequestScroll();

        if (!_agentFactory.IsInitialized)
        {
            ai.IsStreaming = false;
            ai.Content = "Agent 尚未初始化，请稍后再试（模型配置可能还没加载）。";
            // ★ 代次守卫：只清自己这轮置的忙（这里尚未进入长 try，需显式清）
            if (mySeq == _runSeq) { _cts?.Dispose(); _cts = null; IsBusy = false; }
            return;
        }

        var sb = new System.Text.StringBuilder();
        var reasonBuf = new System.Text.StringBuilder();
        var lastReasonFlush = DateTime.MinValue;
        // 提到 try 外：finally 里要拿它把会话落盘
        IAgentService? agent = null;
        try
        {
            var tool = _storageService.ToolModel;

            agent = _hostedAgents.GetOrCreate(ConsoleAgentKey, BuildAgent);
            _currentAgent = agent;

            // ★ 首次拿到该实例：从磁盘恢复会话（跨重启记忆）+ 回填 UI 历史
            await EnsureSessionRestoredAsync(agent);

            await agent.SendStreamingAsync(
                promptText,                // ★ B 组：带附件上下文的 prompt（原问题 text 已用于用户气泡）
                chunk =>
                {
                    if (string.IsNullOrEmpty(chunk)) return;
                    sb.Append(chunk);
                    // 节流：~60ms 刷一次 UI，避免逐 token 打爆 Dispatcher
                    if ((DateTime.UtcNow - _lastFlush).TotalMilliseconds < 60) return;
                    _lastFlush = DateTime.UtcNow;
                    var snapshot = sb.ToString();
                    _dispatcher.BeginInvoke(new Action(() =>
                    {
                        ai.IsStreaming = true;
                        ai.Content = snapshot;
                        RequestScroll();
                    }));
                },
                toolApprovalMode: tool.ApprovalMode,
                ct: ct,                  // ★ 停止按钮 / Esc 通过它中断
                imagePaths: imagePaths.Count > 0 ? imagePaths : null,  // ★ B 组：多模态图片随消息发送
                // ★ 思考过程：累计到气泡的 Reasoning，UI 折叠展示（默认收起，点开看）
                onReasoning: r =>
                {
                    if (string.IsNullOrEmpty(r)) return;
                    reasonBuf.Append(r);
                    if ((DateTime.UtcNow - lastReasonFlush).TotalMilliseconds < 120) return;
                    lastReasonFlush = DateTime.UtcNow;
                    var snap = reasonBuf.ToString();
                    _dispatcher.BeginInvoke(new Action(() =>
                    {
                        ai.Reasoning = snap;
                        RequestScroll();
                    }));
                },
                // ★ 工具调用实时流：Call 时插一行"▶ 工具名(参数)"，Result 时把同一行改成"✓/✗ 结果"
                onToolCall: t =>
                {
                    _dispatcher.BeginInvoke(new Action(() =>
                    {
                        if (t.Phase == AgentToolCallPhase.Call)
                        {
                            // ★ B 组 Hook：PreToolUse（工具执行前，MatchTool 可过滤）
                            FireHook("PreToolUse", $"{t.ToolName} {t.ArgsSummary}", t.ToolName);

                            // ★ zagent 的参数呈现规则：第一个参数裸写、其余带名、
                            //   显式空值不显示、块参数另起一行（不挤成 160 字一团）。
                            var (line, blockDetail) = FormatToolCall(t);
                            var item = new ChatItem
                            {
                                Role = "Tool",
                                Content = line,
                                ToolDetail = string.IsNullOrEmpty(blockDetail) ? null : blockDetail,
                            };
                            Messages.Add(item);
                            if (!string.IsNullOrEmpty(t.CallId)) _pendingTools[t.CallId!] = item;
                        }
                        else
                        {
                            // ★ B 组 Hook：PostToolUse（工具执行后）
                            FireHook("PostToolUse", $"{t.ToolName} → {t.ResultSummary}", t.ToolName);

                            var mark = t.IsError ? "✗" : "✓";

                            ChatItem? pending = null;
                            if (!string.IsNullOrEmpty(t.CallId))
                                _pendingTools.TryGetValue(t.CallId!, out pending);

                            if (t.ExitCode is int code)
                            {
                                // ★ 执行类工具：退出码单独成行（0 绿 / 非 0 红），完整 stdout
                                //   折叠在下面。不再把 160 字额度浪费在「退出码/沙箱目录/边界」
                                //   这三行样板文本上 —— 那样用户既看不到退出码也看不到输出。
                                var status = $"{mark} 退出码 {code}";
                                if (pending != null)
                                {
                                    pending.ToolStatus = status;
                                    pending.ToolIsError = t.IsError;
                                    // 块参数（多行 diff/脚本）与结果详情合并进同一个折叠区，
                                    // 直接覆盖会把 Call 阶段存的块参数丢掉。
                                    pending.ToolDetail = JoinToolDetail(pending.ToolDetail, t.ResultDetail);
                                    _pendingTools.Remove(t.CallId!);
                                }
                                else
                                {
                                    Messages.Add(new ChatItem
                                    {
                                        Role = "Tool",
                                        Content = status,
                                        ToolIsError = t.IsError,
                                        ToolDetail = t.ResultDetail,
                                    });
                                }
                            }
                            else
                            {
                                var summary = string.IsNullOrEmpty(t.ResultSummary) ? "" : $" → {t.ResultSummary}";
                                var text = $"{mark}{summary}";
                                if (pending != null)
                                {
                                    pending.Content = text;
                                    pending.ToolIsError = t.IsError;
                                    // 块参数（多行 diff/脚本）与结果详情合并进同一个折叠区，
                                    // 直接覆盖会把 Call 阶段存的块参数丢掉。
                                    pending.ToolDetail = JoinToolDetail(pending.ToolDetail, t.ResultDetail);
                                    _pendingTools.Remove(t.CallId!);
                                }
                                else
                                {
                                    Messages.Add(new ChatItem
                                    {
                                        Role = "Tool",
                                        Content = text,
                                        ToolIsError = t.IsError,
                                        ToolDetail = t.ResultDetail,
                                    });
                                }
                            }

                            // ★ 批次 checkpoint：每个工具结果回完后触发去抖落盘。
                            //   崩溃/Esc 时这批结果已经落库，恢复就不会只剩悬空 tool_call。
                            ScheduleCheckpoint(agent);
                        }
                        RequestScroll();
                    }));
                },
                onCompleted: o =>
                {
                    // ★ B 组 Hook：Stop（一轮回答收口时触发，如播放提示音/记账）
                    FireHook("Stop", $"{o.StopReason} · in {_lastPromptTokens}/out {_lastCompletionTokens}");

                    // token 用量在收口时回填（端点不上报则为 0）
                    try
                    {
                        _lastPromptTokens = agent.LastPromptTokens;
                        _lastCompletionTokens = agent.LastCompletionTokens;
                        _sessionPromptTokens += _lastPromptTokens;
                        _sessionCompletionTokens += _lastCompletionTokens;
                    }
                    catch { }

                    _dispatcher.BeginInvoke(new Action(() =>
                    {
                        ai.IsStreaming = false;
                        ai.Content = sb.ToString();

                        // ★ 继续生成：只在"输出被截断且没跑过工具"时给按钮。
                        //   AgentRunOutcome.CanContinue 已编码这条规则（跑过工具的轮次
                        //   再续一句大概率把同一个动作重做一遍），这里直接复用。
                        CanContinue = o.CanContinue && o.ToolCallCount == 0;
                        CopyLastCommand.RaiseCanExecuteChanged();

                        // ★ Goal 轮次预算每轮都被 AgentService 消耗一次 ⇒ 这里刷新状态行的
                        //   "剩 N/M 轮"；预算耗尽时 AgentService 会带 GoalBudgetExhausted 结局。
                        RefreshGoalSummary();
                        if (o.StopReason == AgentStopReason.GoalBudgetExhausted)
                            Messages.Add(new ChatItem
                            {
                                Role = "System",
                                Content = "目标轮次预算已用完。用 /goal 查看状态、/plan 重新设定后继续。",
                            });

                        if (o.StopReason == AgentStopReason.EmptyReply || o.StopReason == AgentStopReason.NoFinalAnswer)
                        {
                            if (string.IsNullOrWhiteSpace(ai.Content))
                                ai.Content = "（本轮没有给出结论，换个问法再试）";
                        }
                        // 每轮结束补一行用量（暗色小字，便于随时看花费）
                        if (_lastPromptTokens + _lastCompletionTokens > 0)
                        {
                            Messages.Add(new ChatItem
                            {
                                Role = "Tool",
                                Content = $"· 本轮 {_lastPromptTokens:N0} in / {_lastCompletionTokens:N0} out tokens"
                            });
                        }
                        RaisePropertyChanged(nameof(StatusText));
                        RequestScroll();
                    }));
                });

            // 兜底：若 onCompleted 没跑到（异常路径），这里补终态
            _dispatcher.BeginInvoke(new Action(() =>
            {
                if (ai.IsStreaming)
                {
                    ai.IsStreaming = false;
                    if (string.IsNullOrEmpty(ai.Content)) ai.Content = sb.ToString();
                }
                RequestScroll();
            }));
        }
        catch (OperationCanceledException)
        {
            // 用户主动停止：不是错误，保留已输出的部分内容并标注
            ai.IsStreaming = false;
            if (string.IsNullOrEmpty(sb.ToString()))
                ai.Content = "（已停止）";
            else
                ai.Content = sb.ToString() + "\n\n（已停止）";
        }
        catch (Exception ex)
        {
            ai.IsStreaming = false;
            ai.Content = $"Agent 调用失败：{ex.Message}";
            Core.Services.Log.Error($"Agent 控制台调用失败: {ex.Message}", "AgentConsole");
        }
        finally
        {
            // ★★★ 2026-11-29(P1-16)：只有"本轮自己"的 finally 才能清忙碌与取消源。
            //   若期间已被新一轮接管（_runSeq 变了），清掉会把新 run 的 IsBusy 误置 false、
            //   关掉新 run 的 _cts——表现为取消失灵、忙碌状态错乱。
            if (mySeq == _runSeq)
            {
                _cts?.Dispose();
                _cts = null;
                IsBusy = false;
            }

            // ★ 每轮落盘会话状态。下一轮若因实例重建（工具/模型变更）或进程重启换了
            //   Agent 实例，才能靠这份 JSON 把记忆取回来。
            if (agent != null) await PersistSessionAsync(agent);

            // ★ 排空队列：本轮结束后把 Tab 排的下一轮依次发出。
            //   ★ 不能在 IsBusy=true 时直接 await SendAsync（会重入同一个 cts），
            //     用 BeginInvoke 排到 UI 队列，等当前方法返回后再跑。
            if (MessageQueue.Count > 0)
            {
                var next = MessageQueue.First();
                MessageQueue.RemoveAt(0);
                _dispatcher.BeginInvoke(new Action(async () =>
                {
                    InputText = next.Text;
                    await SendAsync();
                }));
            }
        }
    }
}

/// <summary>斜杠命令候选（输入 / 时弹出，含一句话说明）。</summary>
public sealed class CommandRefItem
{
    public CommandRefItem(string name, string description)
    {
        Name = name;
        Description = description;
    }
    public string Name { get; }
    public string Description { get; }
}

/// <summary>
/// @ 文件引用候选（2026-11-29）。
///
/// <para><b>为什么要两个路径</b>：界面想显示短的（相对当前产品版本目录，如
/// <c>TestCases/登录.json</c>），但插进提问里的必须是模型认得的（相对工具工作区根
/// <c>DataRoot</c>，如 <c>Workspaces/回归/V2.0/TestCases/登录.json</c>）。
/// 只给短路径 ⇒ 模型按 DataRoot 解析 ⇒ 文件不存在，就是"添加的文件不正确"。</para>
/// </summary>
/// <summary>子代理任务条目（B 组，供 /subagents 与状态面板查看）。</summary>
public sealed class SubAgentTaskItem
{
    public string TaskId { get; set; } = "";
    public string AgentName { get; set; } = "";
    public string AgentKey { get; set; } = "";
    public string State { get; set; } = "";
    public string Icon { get; set; } = "";
    public double ElapsedSeconds { get; set; }
    public string? Result { get; set; }
    public string? SessionId { get; set; }
    public DateTime FinishedAt { get; set; }
}

public sealed class FileRefItem
{
    public FileRefItem(string relativePath, string display)
    {
        RelativePath = relativePath;
        Display = display;
    }

    /// <summary>插入到提问里的路径：**相对工具工作区根（DataRoot）**。</summary>
    public string RelativePath { get; }

    /// <summary>列表显示用的路径：相对当前索引根（产品版本目录），短且贴近直觉。</summary>
    public string Display { get; }

    /// <summary>列表主文本：文件名。</summary>
    public string FileName
    {
        get
        {
            var i = Display.LastIndexOf('/');
            return i < 0 ? Display : Display[(i + 1)..];
        }
    }

    /// <summary>
    /// 一级目录（如 <c>Bugs</c>、<c>TestCases</c>）。
    /// 无关键词的初始列表按它分组限额，否则单目录文件多就会把候选全占满。
    /// </summary>
    public string TopFolder
    {
        get
        {
            var i = Display.IndexOf('/');
            return i <= 0 ? "(根目录)" : Display[..i];
        }
    }

    /// <summary>列表副文本：上级目录（没有则为空）。</summary>
    public string Folder
    {
        get
        {
            var i = Display.LastIndexOf('/');
            return i <= 0 ? "" : Display[..i];
        }
    }
}
