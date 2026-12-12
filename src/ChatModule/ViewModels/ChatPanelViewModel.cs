using Agent.Providers;
using Agent.Services;
using Agent.Tools;
using ChatModule.Helpers;
using Core.Enums;
using Core.Events;
using Core.Interfaces;
using Core.Models;
using Newtonsoft.Json;
using Shared.Services;
using Core.Services;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.IO;
using System.Reflection;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Tools.Services;

namespace ChatModule.ViewModels;

#region 辅助类
// 弹窗
public static class RenameDialog
{
    public static string Show(string title, string prompt, string defaultText = "")
    {
        var window = new Window
        {
            Title = title,
            Width = 350,
            Height = 180,
            WindowStartupLocation = WindowStartupLocation.CenterScreen,
            ResizeMode = ResizeMode.NoResize,
            Background = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#1E1E3F")),
            Foreground = Brushes.White,
            WindowStyle = WindowStyle.ToolWindow
        };

        var stackPanel = new StackPanel { Margin = new Thickness(20) };
        stackPanel.Children.Add(new TextBlock { Text = prompt, Margin = new Thickness(0, 0, 0, 10), Foreground = Brushes.LightGray });

        var textBox = new TextBox
        {
            Text = defaultText,
            Height = 28,
            VerticalContentAlignment = VerticalAlignment.Center,
            Background = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#0F0F1E")),
            Foreground = Brushes.White,
            BorderBrush = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#3D3D5C")),
            CaretBrush = Brushes.White
        };
        stackPanel.Children.Add(textBox);

        var btnPanel = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 15, 0, 0) };
        var okBtn = new Button { Content = "确定", Width = 60, Height = 25, IsDefault = true, Margin = new Thickness(0, 0, 10, 0) };
        var cancelBtn = new Button { Content = "取消", Width = 60, Height = 25, IsCancel = true };

        okBtn.Click += (s, e) => { window.DialogResult = true; window.Close(); };
        btnPanel.Children.Add(okBtn);
        btnPanel.Children.Add(cancelBtn);
        stackPanel.Children.Add(btnPanel);

        window.Content = stackPanel;
        textBox.Focus();
        textBox.SelectAll();

        return window.ShowDialog() == true ? textBox.Text : "";
    }
}


#endregion

public class ChatPanelViewModel : BindableBase
{
    #region 集合

    private bool _isInitializing = false;

    public bool IsModelMissing => !_storageService.ConfigModel.AiModels.Any();

    private string StudioRoot => Core.Services.DataRoot.Resolve();

    private string SessionsFolder => Path.Combine(Core.Services.DataRoot.Resolve(), "Sessions");

    private string SessionStatePath => Path.Combine(StudioRoot, "session_state.json");

    private string GetSessionStatePath(string sessionId) => Path.Combine(SessionsFolder, $"session_{sessionId}.json");

    private string PhrasesPath => Path.Combine(StudioRoot, "quick_phrases.json");

    private string _pendingSessionRestore;

    /// <summary>
    /// ★ 2026-11-15:模式切换提示的暂存位.
    /// 切模式会重建 Agent → RestoreSessionAsync 会 Clear/重填 Messages,
    /// 若提示在重建前直接 Add 会被历史重建冲掉,所以先存着,由 RebuildAgent 的
    /// finally 在恢复完成后统一发出.只有 SwitchChatMode 会写入,其它重建路径恒为 null.
    /// </summary>
    private string? _pendingModeSwitchNotice;

    // 原始完整列表
    private List<SessionHeader> _allSessions = new();

    // 过滤后的列表
    public ObservableCollection<SessionHeader> FilteredSessions { get; } = new();

    //分组
    public ObservableCollection<SessionGroup> SessionGroups { get; } = new();

    //最近5条
    public ObservableCollection<SessionHeader> RecentSessions { get; } = new();

    public ObservableCollection<ChatItem> Messages { get; } = new();

    /// <summary>
    /// ★ 2026-10-19:请求视图滚动到底部.
    /// 消息"新增"由视图订阅 <see cref="System.Collections.Specialized.INotifyCollectionChanged"/> 处理;
    /// 本事件覆盖流式期间"同一条气泡内容增长"的场景(CollectionChanged 不会触发).
    /// 视图侧按"用户是否停在底部"决定是否跟随,避免打断向上翻历史.
    /// </summary>
    public event Action? ScrollToBottomRequested;

    public ObservableCollection<string> ModelList { get; } = new();

    public ObservableCollection<SessionModel> Sessions { get; } = new()
    {
        new SessionModel
        {
            Name="本地",
        },
        new SessionModel
        {
            Name="CLI",
        },
        new SessionModel
        {
            Name="云",
        }
    };

    public ObservableCollection<ApprovalModel> Approvals { get; } = new()
    {
        new ApprovalModel
        {
            Name="默认审批",
            Description="使用Agent配置",
            ApprovalMode=ToolApprovalMode.Default

        },
        new ApprovalModel
        {
            Name="绕过审批",
            Description="所有工具均自动审批",
            ApprovalMode=ToolApprovalMode.Auto

        }
    };

    // ★ 2026-10-20:待发送消息队列——Agent 处理上一轮时,新输入排队等待,
    //   在聊天区顶部展示(可编辑/删除),本轮结束后按顺序自动发送.
    public ObservableCollection<QueuedMessage> MessageQueue { get; } = new();
    public bool HasQueuedMessages => MessageQueue.Count > 0;
    public string QueuedHeaderText => $"📋 待发送队列（{MessageQueue.Count}）";

    /// <summary>正在从磁盘恢复队列：这段时间的集合变化**不落盘**。</summary>
    private bool _restoringQueue;

    /// <summary>
    /// 把当前队列同步进本会话的落盘文件（空队列＝删文件）。
    ///
    /// <para>★ 2026-12-02：语义已从"整份覆盖"改成"按条目增量"（见
    /// <c>PendingQueueStore.Sync</c>）。两个进程共用同一个数据根时，整份覆盖会让
    /// 后写的那个把对方刚排的整条抹掉，而且一个字都不报。</para>
    /// </summary>
    private void PersistQueuedMessages()
    {
        if (_restoringQueue) return;

        Core.Services.PendingQueueStore.Sync(CurrentSessionId,
            MessageQueue.Select(q => new Core.Services.PendingMessage(
                q.Id, q.Text ?? "", q.IsNotice, DateTimeOffset.Now)));
    }

    /// <summary>
    /// 从落盘文件恢复本会话的队列。
    ///
    /// <para>顺序很重要：**先读再清**。反过来的话，<c>Clear()</c> 会触发
    /// <c>CollectionChanged</c> → <see cref="PersistQueuedMessages"/> 写到**当前**会话文件
    /// （已是新 key），把刚切进来的那份删掉，再读就是空。</para>
    ///
    /// <para>★ 2026-12-02：恢复期间整段挂起落盘。按条目增量之后，"清空再逐条加"虽然最终
    /// 结果一样，但会先删文件再重建（两次写 + 中间那个窗口里别的进程读到的是空队列）。</para>
    /// </summary>
    private void RestoreQueuedMessages()
    {
        var saved = Core.Services.PendingQueueStore.Load(CurrentSessionId);

        _restoringQueue = true;
        try
        {
            MessageQueue.Clear();
            foreach (var item in saved)
            {
                MessageQueue.Add(new QueuedMessage(item.Id)
                {
                    Text = item.Text,
                    IsNotice = item.IsNotice,
                });
            }
        }
        finally
        {
            _restoringQueue = false;
        }
    }

    private readonly SessionStore _sessionStore;

    // ★ 会话工作记忆(memory.md)落盘服务:每会话一个 memory.md.
    //   读侧:RebuildAgent 时经 AgentFactory 注入 WorkingMemoryContextProvider(回注上下文);
    //   写侧:每轮成功交换后自动 Append 一条,外加 Agent 通过 WorkingMemoryTools 主动维护.
    private readonly Core.Services.WorkingMemoryService _workingMemory = new();

    private CancellationTokenSource? _cts;

    /// <summary>
    /// 本轮代次（2026-11-29，P2-32）。Stop 后立刻重发会开新一轮，而旧 run 的 finally
    /// 可能**晚于**新一轮的 IsSending=true 才执行——旧实现无条件复位忙碌状态，
    /// 等于把新 run 的闸门也打开了（同会话两条并发流）。
    /// </summary>
    private int _sendGeneration;

    /// <summary>
    /// ★ 2026-10-19:"⏳ 等待审批"临时行.Agent 每次弹审批框前广播
    /// ToolApprovalPendingEvent,这里在对话里显示/更新同一行,让用户知道
    /// 回复是在等他审批,不是卡死(旧实现零提示 → 用户点停止/发新消息 →
    /// 旧流被静默取消 = "回复莫名中断,任务并没有完成").
    /// </summary>
    private ChatItem? _pendingApprovalItem;

    private void ShowApprovalPending(string info)
    {
        if (_pendingApprovalItem == null)
        {
            _pendingApprovalItem = new ChatItem { Role = "System", Content = $"⏳ 等待审批：{info}" };
            Messages.Add(_pendingApprovalItem);
        }
        else
        {
            if (!Messages.Contains(_pendingApprovalItem)) Messages.Add(_pendingApprovalItem);
            _pendingApprovalItem.Content = $"⏳ 等待审批：{info}";
        }
        ScrollToBottomRequested?.Invoke();
    }

    /// <summary>审批等待行是瞬时状态:本轮任务结束(完成/中断/异常)即移除.</summary>
    private void ClearApprovalPendingItem()
    {
        if (_pendingApprovalItem == null) return;
        if (Messages.Contains(_pendingApprovalItem)) Messages.Remove(_pendingApprovalItem);
        _pendingApprovalItem = null;
    }

    /// <summary>
    /// ★ 2026-11-04:"🤝 谁在干活"临时行.一次委派要跑几十秒到几分钟,这期间主 Agent
    /// 只是"某个工具还没返回"——不写明是哪个子 Agent 在做什么,用户观感就是回复卡死
    /// (与 2026-10-19 那条审批等待行是同一个教训).
    /// 用计数而不是布尔:嵌套委派(主 → 子 → 孙)时子层先结束,不能把主层那行一起清掉.
    /// </summary>
    private ChatItem? _subAgentActivityItem;
    private int _subAgentActiveCount;

    /// <summary>
    /// 活动行的基底文本("子 Agent"X"正在处理:任务预览").进度事件只在这句后面追加
    /// "4/20 步 · 当前工具",不覆盖它——否则用户会丢掉"在干什么",只剩一串数字.
    /// </summary>
    private string? _subAgentActivityBase;

    // ★ 2026-11-04:委派也要进"后台任务"面板.
    //   之前只有 TestModule 的生成面板会把长任务登记进 IBackgroundTaskService,聊天的委派
    //   只在对话里挂一行 🤝 —— 用户看到"正在处理",但在状态栏后台任务里找不到它,
    //   也就没有统一的进度/取消入口.这里把一次委派登记成观察型任务:任务体只等一个
    //   TaskCompletionSource,由委派自己的"结束"广播(或兜底清理)来放行.
    private readonly IBackgroundTaskService? _backgroundTasks;
    private TaskCompletionSource? _subAgentTaskDone;
    private string? _subAgentTaskTitle;

    private void StartSubAgentTask(string text)
    {
        if (_backgroundTasks == null) return;

        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _subAgentTaskDone = done;
        _subAgentTaskTitle = text;

        try
        {
            _backgroundTasks.Start("子 Agent 委派", "委派", async (task, ct) =>
            {
                task.Detail = text;
                // 取消面板上的任务 = 取消这一轮对话(子 Agent 的 token 由父一路链下去)
                using var reg = ct.Register(() =>
                {
                    try { StopCommand.Execute(); } catch { /* 已结束就忽略 */ }
                });

                await done.Task.WaitAsync(ct);
                task.Detail = "已完成";
            });
        }
        catch (Exception ex)
        {
            Core.Services.LogService.Instance.AddLog("ChatPanel",
                $"登记委派后台任务失败（不影响委派本身）：{ex.Message}", "warning");
        }
    }

    private void FinishSubAgentTask()
    {
        _subAgentTaskDone?.TrySetResult();
        _subAgentTaskDone = null;
        _subAgentTaskTitle = null;
    }

    /// <summary>
    /// 异步任务完成通知(2026-11-04):不用盯着界面,结果会自己出现在对话里.
    /// <para>★ 2026-11-17:**同步委派只插消息,异步委派要叫醒 agent**.判据是
    /// <c>NotifyOnFinish</c>——同步路径当场就把结论当工具返回值交回去了,再叫醒一次
    /// 等于同一件事汇报两遍;而异步委派跑完时发起它的那一轮往往已经结束,
    /// 不叫醒就只剩一块没人看的黑板(用户看到"✅ 已完成",却永远等不到一句汇报).</para>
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

        var head = $"{icon} 子 Agent「{e.AgentName}」任务 [{e.TaskId}] {stateText} · 用时 {e.ElapsedSeconds:F0}s";

        // 空会话 id = 老数据 / 无 UI 的装配,按当前会话处理(否则永远不叫醒)
        var isCurrentSession = string.IsNullOrEmpty(e.SessionId)
                               || string.Equals(e.SessionId, CurrentSessionId, StringComparison.Ordinal);

        // 叫醒的三个前提:是异步委派,成功,且结果真的存在(空结论叫醒一次只会换来一句"它没说话")
        var willWake = e.NotifyOnFinish && e.State == SubAgentTaskState.Succeeded
                       && isCurrentSession && !string.IsNullOrWhiteSpace(e.Result);

        // 要叫醒时不在这里贴结论:正文交给 agent 说,否则同一段话在界面上出现两遍
        var body = "";
        if (!willWake && !string.IsNullOrWhiteSpace(e.Result))
        {
            var text = e.Result!.Trim().Replace("\r", "");
            if (text.Length > 300) text = text[..300] + "…";
            body = "\n" + text;
        }

        var tail = willWake
            ? ""
            : e.State == SubAgentTaskState.Succeeded
                ? "\n（要看完整结果/产物路径，直接问它，或说「汇总这批结果」）"
                : "";

        // ★★★ 2026-11-29(P2-33)：**只有当前会话才往对话里插**。
        //   旧实现先无条件 AddSystemMessage，下一行注释才说"别的会话到此为止" ——
        //   于是 A 会话跑完的委派结论，会出现在用户正开着的 B 会话里（看起来像 B 的结果）。
        if (isCurrentSession)
        {
            AddSystemMessage(head + body + tail);
            ScrollToBottomRequested?.Invoke();
        }

        LogService.Instance.AddLog("ChatPanel",
            $"异步任务 [{e.TaskId}] {stateText}（{e.AgentName}，{e.ElapsedSeconds:F0}s）"
            + (isCurrentSession ? "" : $"（属于会话 {e.SessionId}，不在当前会话展示）"), "notice");

        // 别的会话派出的任务:到此为止.往眼前这段对话里插一句会让人莫名其妙.
        if (willWake) WakeForSubAgent(e);
    }

    /// <summary>
    /// 把"异步委派已完成"这件事交给 agent(2026-11-17).与后台作业的三路分流完全同构:
    /// 正在跑就 <c>Notify</c> 在下一个工具边界并入,空闲就排一条 <c>IsNotice</c> 起一轮.
    /// <para>★★ 先投递后 ack:反序会在"ack 写了,这一轮崩了"时永久丢.</para>
    /// </summary>
    private void WakeForSubAgent(
        (string TaskId, string? SessionId, string AgentKey, string AgentName,
         SubAgentTaskState State, string? Result, double ElapsedSeconds, bool NotifyOnFinish) e)
    {
        Shared.Services.NotificationCenter.TaskCompleted();

        var prompt = BuildSubAgentWakePrompt(e);

        if (IsSending && _chatAgent?.Notify(prompt) == true)
        {
            AckDeliveredNotice(e.TaskId);
            AddSystemMessage($"🔔 子 Agent「{e.AgentName}」的结论已并入当前这轮（下个工具边界生效）");
            return;
        }

        AddSystemMessage("🔔 正在整理它的结论…");
        MessageQueue.Add(new QueuedMessage { Text = prompt, IsNotice = true });
        // ★★ 2026-11-19：销账必须**在入队之后**。
        //   本方法上方注释写的是"先投递后 ack"，但代码原来是先 ack —— 一旦在 ack 与入队之间
        //   出问题（进程退出、异常中断），收件箱那条已被标记读过，而 agent 从没收到
        //   ⇒ 通知永久丢失，用户只看到"正在整理它的结论…"然后没有下文。
        //   反序最多重复一条摘要（AppendPendingNotices 会再投一次）—— 宁重复，不丢。
        AckDeliveredNotice(e.TaskId);
        _ = DrainQueueAsync();
    }

    /// <summary>
    /// 叫醒 agent 的那一句话.**必须写明"不是用户新说的话"**——模型只看到一段文本,
    /// 不点明就会把"方案里建议先改配置"当成"用户让我去改配置".
    /// </summary>
    private static string BuildSubAgentWakePrompt(
        (string TaskId, string? SessionId, string AgentKey, string AgentName,
         SubAgentTaskState State, string? Result, double ElapsedSeconds, bool NotifyOnFinish) e)
    {
        var sb = new StringBuilder();
        sb.AppendLine("【子 Agent 任务完成｜这是系统告知的事实，不是用户新说的话】");
        sb.AppendLine($"任务号：{e.TaskId}；子 Agent：{e.AgentName}（{e.AgentKey}）");
        sb.AppendLine($"状态：已完成 · 用时 {e.ElapsedSeconds:F0}s");
        sb.AppendLine("它交回的结论：");
        var text = (e.Result ?? "").Replace("\r", "").Trim();
        sb.AppendLine(text.Length > 1200 ? text[..1200] + "\n…（已截断，细节用 CheckSubAgent 取全文）" : text);
        sb.AppendLine();
        sb.AppendLine("请用一两句话把结论汇报给用户。只有用户之前明确要求过后续动作时才继续做；"
                    + "否则汇报完就停下，不要自作主张扩大范围。");
        return sb.ToString().TrimEnd();
    }

    /// <summary>
    /// 后台作业结束(2026-11-16):**先让人知道,再让 agent 知道**.
    ///
    /// <para>顺序不能反:音效与气泡是即时的,不花 token;叫醒 agent 要花一次模型调用.
    /// 反过来做的话,模型慢/失败时用户什么都感觉不到,还以为任务没跑完.</para>
    ///
    /// <para>三个分流:① 别的会话 → 只出声,不在这里插话(用户眼前是另一个对话);
    /// ② 本会话且正在跑 → 走 <c>Notify</c> 在下一个工具边界并入,**绝不走 Steer**——
    /// 插话语义是"停下原任务",用它通知会把用户正在做的事打断;
    /// ③ 本会话且空闲 → 起一轮,让 agent 主动汇报.</para>
    /// </summary>
    private void OnBackgroundJobCompleted(
        (string JobId, string? SessionId, string Kind, string Title, string State,
         string Summary, string? ResultPath, double ElapsedSeconds) e)
    {
        var succeeded = string.Equals(e.State, "Succeeded", StringComparison.OrdinalIgnoreCase);

        // ① 出声 + 气泡(窗口在后台也看得到)
        Shared.Services.NotificationCenter.TaskCompleted();
        try
        {
            _ea.GetEvent<NotificationEvent>().Publish(
                succeeded
                    ? $"🔔 {e.Title} 已完成（{e.ElapsedSeconds:F0}s）"
                    : $"⚠️ {e.Title} 结束：{e.State}");
        }
        catch { /* 气泡失败不影响后续 */ }

        LogService.Instance.AddLog("ChatPanel",
            $"后台任务 [{e.JobId}] {e.State}（{e.Title}，{e.ElapsedSeconds:F0}s）", "notice");

        // ② 不是当前会话:到此为止.用户眼前是另一个对话,往这里插一句会让人莫名其妙.
        if (!string.Equals(e.SessionId, CurrentSessionId, StringComparison.Ordinal)) return;

        if (!succeeded)
        {
            // 失败/取消只让人知道,不花一次模型调用去"汇报失败"
            AddSystemMessage($"⚠️ 后台任务「{e.Title}」{e.State}：{Trim(e.Summary, 200)}");
            return;
        }

        var prompt = BuildBackgroundWakePrompt(e);

        // ③ 正在跑:并入本轮(工具边界),不打断
        if (IsSending && _chatAgent?.Notify(prompt) == true)
        {
            AckDeliveredNotice(e.JobId);
            AddSystemMessage($"🔔 后台任务「{e.Title}」完成，已并入当前这轮（下个工具边界生效）");
            return;
        }

        // ④ 空闲:起一轮.IsNotice=true ⇒ 不画用户气泡(这句话不是用户说的)
        AddSystemMessage($"🔔 后台任务「{e.Title}」完成，正在整理结果…");
        MessageQueue.Add(new QueuedMessage { Text = prompt, IsNotice = true });
        // ★★ 2026-11-19：与子 Agent 那条同因同修 —— 先入队再销账，
        //   否则 ack 之后崩一下就永久丢一条"后台任务完成"。
        AckDeliveredNotice(e.JobId);
        _ = DrainQueueAsync();
    }

    /// <summary>
    /// 通知已经亲手交给 agent 了,就把收件箱里那条标掉.
    /// 不做这一步,下一轮开头 <see cref="AppendPendingNotices"/> 会再投一遍同一件事,
    /// 用户会看到两次"后台任务完成"的汇报.
    /// </summary>
    private void AckDeliveredNotice(string jobId)
    {
        try { Core.Services.AgentNoticeInbox.MarkRead(CurrentSessionId, [jobId]); }
        catch { /* ack 失败最多重复一条摘要,不该影响叫醒 */ }
    }

    /// <summary>
    /// 叫醒 agent 的那一句话.★★★ 必须写明"不是用户新说的话":
    /// 模型只看到一段文本,不点明就会把"搜到 12 处"当成"去处理这 12 处".
    /// </summary>
    private static string BuildBackgroundWakePrompt(
        (string JobId, string? SessionId, string Kind, string Title, string State,
         string Summary, string? ResultPath, double ElapsedSeconds) e)
    {
        var sb = new StringBuilder();
        sb.AppendLine("【后台任务完成｜这是系统告知的事实，不是用户新说的话】");
        sb.AppendLine($"任务：{e.Title}（{e.JobId}，用时 {e.ElapsedSeconds:F0}s）");
        if (!string.IsNullOrWhiteSpace(e.Summary)) sb.AppendLine(e.Summary.Trim());
        if (!string.IsNullOrWhiteSpace(e.ResultPath))
            sb.AppendLine($"完整结果：{e.ResultPath}（要细节就去读它，不要凭印象补全）");
        sb.AppendLine();
        sb.AppendLine("请用一两句话把结果汇报给用户。只有用户之前明确要求过后续动作时才继续做；"
                    + "否则汇报完就停下，不要自作主张扩大范围。");
        return sb.ToString().TrimEnd();
    }

    private static string Trim(string? text, int max)
    {
        var t = (text ?? "").Replace("\r", "").Replace("\n", " ").Trim();
        return t.Length > max ? t[..max] + "…" : t;
    }

    /// <summary>
    /// 步进进度(2026-11-04):把"🤝 正在处理"升级成"… · 4/20 步 · 当前 GenerateTestPlan".
    /// 只改文案,不新增行——委派期间对话里始终只有一条活动提示.
    /// </summary>
    private void OnSubAgentProgress((string AgentKey, string TaskId, int Steps, int MaxTurns, string? Tool) e)    {
        if (_subAgentActivityItem == null) return;

        var step = e.MaxTurns > 0 ? $"{e.Steps}/{e.MaxTurns} 步" : $"{e.Steps} 步";
        var tool = string.IsNullOrWhiteSpace(e.Tool) ? "" : $" · 当前 {e.Tool}";
        var baseText = _subAgentActivityBase ?? "子 Agent 正在处理";
        _subAgentActivityItem.Content = $"🤝 {baseText} · {step}{tool}";
    }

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
            FinishSubAgentTask();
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

        // 只在"第一次进入委派"时登记后台任务,避免嵌套委派刷出多条
        if (_subAgentActiveCount == 1) StartSubAgentTask(text);

        ScrollToBottomRequested?.Invoke();
    }

    /// <summary>
    /// 本轮彻底结束时兜底清行.正常路径由委派自己的"结束"广播配对清掉,
    /// 这里只防一种情况:整条流被取消后框架没走完那个 finally,界面留下一行永久的"正在处理".
    /// </summary>
    private void ResetSubAgentActivity()
    {
        _subAgentActiveCount = 0;
        if (_subAgentActivityItem != null && Messages.Contains(_subAgentActivityItem))
            Messages.Remove(_subAgentActivityItem);
        _subAgentActivityItem = null;
        // 后台任务条目也要一起收尾:委派被取消时 RunSubAgent 的 finally 不一定跑得到,
        // 留着会变成一条永远"运行中"的任务.
        FinishSubAgentTask();
    }

    /// <summary>
    /// 审批出结果:允许 → 等待行改为"已授权,工具执行中"(长命令期间用户能看到在干活);
    /// 拒绝 → 直接移除.
    /// </summary>
    private void OnApprovalResolved(bool approved)
    {
        if (_pendingApprovalItem == null) return;
        if (approved)
        {
            _pendingApprovalItem.Content = "⏳ 已授权，工具执行中…";
            ScrollToBottomRequested?.Invoke();
        }
        else
        {
            ClearApprovalPendingItem();
        }
    }

    // 用于 UI 绑定的分组视图
    public ICollectionView GroupedTools { get; private set; }

    public ObservableCollection<ToolOption> ToolOptions { get; } = new();

    public ObservableCollection<ToolCategoryModel> ToolCategories { get; } = new();

    public int TotalToolsCount => ToolCategories.Sum(c => c.Tools.Count);

    public int SelectedToolsCount => ToolCategories.Sum(c => c.Tools.Count(t => t.IsEnabled));

    #endregion

    #region 属性

    // --- 1. 控制侧边栏显隐 ---
    private bool _isHistoryListVisible = true;
    public bool IsHistoryListVisible
    {
        get => _isHistoryListVisible;
        set => SetProperty(ref _isHistoryListVisible, value);
    }

    // --- 2. 搜索文本 ---
    private string _sessionSearchText;
    public string SessionSearchText
    {
        get => _sessionSearchText;
        set
        {
            if (SetProperty(ref _sessionSearchText, value))
            {
                ApplySessionFilter();
            }
        }
    }

    private string _currentSessionId;
    public string CurrentSessionId
    {
        get => _currentSessionId;
        set
        {
            // 切会话时待办面板必须跟着换:待办是按会话落盘的,
            // 留在上一个会话的表会让用户以为这些步骤属于当前任务.
            if (SetProperty(ref _currentSessionId, value))
            {
                RefreshTodoPanel();

                // ★ 2026-11-29（durable inbox）：排队队列同样按会话隔离。
                //   不恢复的话，切走再切回，用户排的消息就"人间蒸发"了。
                RestoreQueuedMessages();
            }
        }
    }

    private SessionHeader _selectedSessionHeader;
    public SessionHeader SelectedSessionHeader
    {
        get => _selectedSessionHeader;
        set
        {
            if (SetProperty(ref _selectedSessionHeader, value) && value != null)
            {
                IsHistoryListVisible = false;
            }
        }
    }

    private string _chatText = "";
    public string ChatText
    {
        get => _chatText;
        set => SetProperty(ref _chatText, value);

    }

    private bool _isSending;
    public bool IsSending
    {
        get => _isSending;
        set
        {
            if (!SetProperty(ref _isSending, value)) return;

            if (!value)
            {
                // ★ 2026-11-04:本轮结束(→false)时委派必然已经退出(委派是本轮里 await 的工具),
                //   在这里兜底清掉"🤝 正在处理"那行:正常路径靠配对广播清,取消/异常路径可能漏发,
                //   漏了就等于界面永远挂着一行假的状态.
                ResetSubAgentActivity();

                // ★★★ 2026-11-29(P1-11)：运行中收到的重建请求在此刻补做。
                //   忙碌时 RebuildAgent 只登记 pending、不替换实例（见 RebuildAgent 开头），
                //   否则旧 run 结束会读新的 _chatAgent 做 Export/落盘 ⇒ 存空状态或串写会话。
                if (_rebuildPendingOnIdle)
                {
                    _rebuildPendingOnIdle = false;
                    Application.Current?.Dispatcher.BeginInvoke(new Action(() => RebuildAgent("空闲补重建（运行中有变更）")));
                }
            }
        }
    }

    /// <summary>运行中收到重建请求时的暂存标记，run 结束补做（2026-11-29，P1-11）。</summary>
    private bool _rebuildPendingOnIdle;

    private string _selectedModel;
    public string SelectedModel
    {
        get => _selectedModel;
        set
        {
            if (value == null) return;

            // ★ 2026-10-24:任务进行中禁止切模型(与审批/模式切换同一守卫)——守卫必须
            //   **前置**:旧实现放在 SetProperty 之后拒绝,_selectedModel 已被改成新值,
            //   UI 显示新模型而实际激活仍是旧模型("下拉选的模型"与"实际用的模型"
            //   恒等性原则被破坏).现在拒绝时不动状态,并 RaisePropertyChanged 让
            //   ComboBox 回弹到原值.
            if (IsSending)
            {
                AddSystemMessage("任务进行中，请先停止或等待完成后再切换模型（避免丢失本轮回复与会话状态）。");
                RaisePropertyChanged(nameof(SelectedModel));
                return;
            }

            if (SetProperty(ref _selectedModel, value))
            {
                _storageService.ConfigModel.AiModels.TryGetValue(value, out AiModel aiModel);

                if (aiModel != null)
                {
                    // ★ 多模型(按 AiTaskType):在对话面板选择模型 = 激活它为 Chat 类型
                    //   的唯一模型(同类型互斥);AgentFactory.CreateChatAgent 按 Chat
                    //   类型解析,保证"下拉选的模型"与"实际用的模型"恒等.
                    AiModelResolver.Activate(_storageService.ConfigModel.AiModels, value, AiTaskType.Chat);

                    _storageService.ConfigModel.LastModelName = value;

                    _storageService.SaveAppConfig("Ai模型");

                    _ea.GetEvent<AiModelChangedEvent>().Publish();

                    // ★ 同一个会话内切模型:RebuildAgent → RestoreSessionAsync 会用
                    //   header 里最新的 SessionStateJson/SessionDbKey(每轮成功后更新)恢复
                    //   session 记忆 + 向量库历史;工作记忆 memory.md 按 sessionId 落盘,
                    //   不随 agent 重建丢失.三者的完整性由 RestoreSessionAsync 的保护逻辑保证.
                    RebuildAgent("模型切换");

                    LogService.Instance.AddLog("ChatPanel", $"当前模型: {value}", "info");

                }
            }
        }
    }

    private bool _isBusy;
    public bool IsBusy
    {
        get => _isBusy;
        set
        {
            SetProperty(ref _isBusy, value);
            RaisePropertyChanged(nameof(IsIdle));
        }
    }
    public bool IsIdle => !_isBusy;

    private bool _useStreaming = true;
    public bool UseStreaming
    {
        get => _useStreaming;
        set => SetProperty(ref _useStreaming, value);
    }

    private bool _isSkillsEnabled = true;
    public bool IsSkillsEnabled
    {
        get => _isSkillsEnabled;
        set => SetProperty(ref _isSkillsEnabled, value);
        // 注意:这里不直接触发重建,依然等待 Popup 关闭时统一处理
    }

    private bool _isMcpEnabled = true;
    public bool IsMcpEnabled
    {
        get => _isMcpEnabled;
        set => SetProperty(ref _isMcpEnabled, value);
    }

    private bool _isA2AEnabled;
    public bool IsA2AEnabled
    {
        get => _isA2AEnabled;
        set => SetProperty(ref _isA2AEnabled, value);
    }

    /// <summary>
    /// ★ 2026-11-04 多 Agent 协同:委派总闸(关了就完全不挂 ListSubAgents / RunSubAgent).
    /// 与 <see cref="SubAgentOptions"/> 分层:这里管"有没有委派能力",勾选列表管"哪几个 Agent 可以派".
    /// </summary>
    private bool _isSubAgentEnabled = true;
    public bool IsSubAgentEnabled
    {
        get => _isSubAgentEnabled;
        set
        {
            // 即时落盘(与 Agent 勾选同一口径):只等面板关闭再存的话,
            // 中途切走视图/重启就会看到选择被吞.
            if (SetProperty(ref _isSubAgentEnabled, value)) SaveSubAgentSelection();
        }
    }

    /// <summary>可委派子 Agent 的勾选清单(发行库 + 工作区定义,界面只读展示 + 停用开关).</summary>
    public ObservableCollection<SubAgentOption> SubAgentOptions { get; } = new();

    private string _toolSearchText;
    public string ToolSearchText
    {
        get => _toolSearchText;
        set
        {
            if (SetProperty(ref _toolSearchText, value))
            {
                // ✅ 触发过滤
                foreach (var category in ToolCategories)
                {
                    category.ApplyFilter(value);
                }
            }
        }
    }

    // 2. 全局全选状态
    private bool? _isAllToolsSelected = false;
    public bool? IsAllToolsSelected
    {
        get => _isAllToolsSelected;
        set
        {
            if (SetProperty(ref _isAllToolsSelected, value) && value.HasValue)
            {
                // 执行全局全选/全不选
                foreach (var category in ToolCategories)
                {
                    category.IsAllSelected = value.Value;
                }
                UpdateStatistics();
            }
        }
    }

    private bool _isToolsPopupOpen;
    public bool IsToolsPopupOpen
    {
        get => _isToolsPopupOpen;
        set
        {
            if (SetProperty(ref _isToolsPopupOpen, value))
            {
                // ✅ 关键逻辑:当面板从 Open(true) 变为 Closed(false) 时,若工具勾选
                //   有变化且当前空闲 → 立即重建 Agent,让勾选即时生效.
                //   ★ 2026-10-20 事故教训:旧实现此处被注释掉,只保留"重建"按钮.
                //   用户勾了截图工具但没点按钮 → agent 仍是旧工具箱,仍用 run_shell
                //   截图 + 画图打开,产品工具一次都没被调用.现在弹窗关闭即重建,
                //   发送前还有 AgentToolsOutOfSync 兜底,双保险.
                if (!value)
                {
                    // ★ 2026-11-29:MCP/A2A/Skills 三个总闸不在 ToolCategories 里,
                    //   切换它们不会触发子项 PropertyChanged → SaveToolConfiguration 不跑,
                    //   不显式落盘就出现"本次会话生效、重启又变回旧值".关面板=用户确认勾选,
                    //   统一保存一次(函数内有 _isInitializing 保护,启动期不会误写).
                    SaveToolConfiguration();
                    TryRebuildForToolChange("工具面板关闭");
                }
                else
                {
                    // ★ 2026-11-04:打开面板时重扫一次子 Agent 定义——用户刚往
                    //   Templates/AgentTemplates 丢了个 md,不该要重启才能看到.
                    RefreshSubAgentOptions();
                }
            }
        }
    }

    private bool _isSearchOpen;
    public bool IsSearchOpen
    {
        get => _isSearchOpen;
        set
        {
            if (SetProperty(ref _isSearchOpen, value))
            {
                if (!value)
                {
                    //RebuildAgent();
                }
            }
        }
    }

    private bool _isSessionPanelOpen;
    public bool IsSessionPanelOpen
    {
        get => _isSessionPanelOpen;
        set
        {
            SetProperty(ref _isSessionPanelOpen, value);
        }
    }

    private bool _isApprovalPanelOpen;
    public bool IsApprovalPanelOpen
    {
        get => _isApprovalPanelOpen;
        set
        {
            SetProperty(ref _isApprovalPanelOpen, value);
        }
    }

    // ── 聊天面板 Markdown 字号(2026-11-29) ──────────────────────────────
    /// <summary>
    /// 字号缩放系数，1.0=设计基准。唯一入口＝Config.json 的 chatFontSizeScale，
    /// 启动时读取一次（见构造函数）；运行期只读，改配置后重启生效。
    /// </summary>
    private readonly double _chatFontSizeScale;
    public double ChatFontSizeScale => _chatFontSizeScale;

    /// <summary>折叠/流式预览 TextBlock 的字号(基准 13),随配置缩放同步.</summary>
    public double ChatPreviewFontSize => MarkdownFontScale.PreviewFontSize(_chatFontSizeScale);

    private string _sessionName = "";
    public string SessionName { get => _sessionName; set => SetProperty(ref _sessionName, value); }

    private string _approvalName = "";
    public string ApprovalName { get => _approvalName; set => SetProperty(ref _approvalName, value); }

    private SessionModel? _selectedSession;
    public SessionModel? SelectedSession
    {
        get => _selectedSession;
        set
        {
            if (SetProperty(ref _selectedSession, value) && value != null)
            {
                SessionName = value.Name;
                LogService.Instance.AddLog("ChatPanel", $"会话模式：{SessionName}", "step");

            }
        }
    }

    private ApprovalModel? _selectedApproval;
    public ApprovalModel? SelectedApproval
    {
        get => _selectedApproval;
        set
        {
            if (SetProperty(ref _selectedApproval, value) && value != null)
            {
                ApprovalName = value.Name;
                LogService.Instance.AddLog("ChatPanel", $"审批模式：{ApprovalName}", "step");
            }
        }
    }

    // ★ 2026-10-23 / 2026-11-15:对话工作模式(聊天 / 测试 / 自控).
    //   切模式 = 重建 Agent(SOP 提示词,工具白名单,技能过滤三者随模式收窄),
    //   **不新建会话**:旧实现"重置会话避免上下文污染"造成聊天记录凭空消失,已判为 bug.
    private ChatMode _chatMode = ChatMode.Chat;
    public ChatMode ChatMode
    {
        get => _chatMode;
        private set
        {
            if (!SetProperty(ref _chatMode, value)) return;
            RaisePropertyChanged(nameof(ChatModeName));
            RaisePropertyChanged(nameof(IsControlMode));

            // 下拉选中项与真实模式必须一致:否则会出现"下拉显示 A,实际跑 B"
            SyncSelectedChatModeOption();
        }
    }

    /// <summary>
    /// ★ 2026-11-14:把下拉选中项对齐到当前 <see cref="ChatMode"/>.
    ///
    /// <para><b>为什么单独抽出来</b>:启动时 `ChatMode = 配置里的模式`——若配置值与字段默认值相同
    /// (改默认模式后几乎必然相同),<c>SetProperty</c> 返回 false,setter 里的同步逻辑整段被跳过,
    /// 结果就是"下拉框空白,必须手动选一次".这是既有缺陷,只是被"默认值恰好等于配置值"掩盖了.
    /// 所以初始化赋值后必须显式调一次.</para>
    /// </summary>
    private void SyncSelectedChatModeOption()
    {
        var option = ChatModeOptions.FirstOrDefault(o => o.Mode == _chatMode);
        if (ReferenceEquals(option, _selectedChatModeOption)) return;
        _selectedChatModeOption = option;
        RaisePropertyChanged(nameof(SelectedChatModeOption));
    }

    /// <summary>模式下拉项(聊天 / 测试 / 自控);名称与默认工具集见 ChatModeCatalog.</summary>
    public IReadOnlyList<ChatModeOption> ChatModeOptions { get; }
        = ChatModeCatalog.All.Select(ChatModeOption.From).ToList();

    private ChatModeOption? _selectedChatModeOption;

    /// <summary>
    /// 下拉当前选中项(与 ChatModeSwitch 双向绑定).
    /// 切换在这里落地:保存旧模式勾选 → 载入新模式工具集 → 重建 Agent(当前会话与历史保留).
    /// </summary>
    public ChatModeOption? SelectedChatModeOption
    {
        get => _selectedChatModeOption;
        set
        {
            if (value == null || value.Mode == ChatMode)
            {
                SetProperty(ref _selectedChatModeOption, value);
                return;
            }

            // 任务进行中不允许切:回滚下拉选中项,并说明原因
            if (IsSending)
            {
                AddSystemMessage($"任务进行中，请先停止或等待完成后再切换到「{value.Name}」。");
                RaisePropertyChanged(nameof(SelectedChatModeOption));
                return;
            }

            if (!SetProperty(ref _selectedChatModeOption, value)) return;
            SwitchChatMode(value.Mode);
        }
    }

    /// <summary>UI 显示名("聊天模式" / "测试模式" / "自控模式").</summary>
    public string ChatModeName => ChatModeCatalog.Name(ChatMode);

    /// <summary>是否自控模式(XAML 触发器用).</summary>
    public bool IsControlMode => ChatMode == ChatMode.Control;

    #endregion

    #region 命令

    public DelegateCommand RebuildAgentCommand { get; }
    public DelegateCommand ToggleHistoryCommand { get; }
    public DelegateCommand ClearAllSessionsCommand { get; }
    public DelegateCommand DeleteMultipleSessionsCommand { get; }
    public DelegateCommand RefreshSessionCommand { get; }
    public DelegateCommand SearchSessionCommand { get; }
    public DelegateCommand CloseSearchCommand { get; }
    public DelegateCommand ToggleSessionCommand { get; }
    public DelegateCommand ToggleApprovalCommand { get; }
    public DelegateCommand<QueuedMessage> EditQueuedMessageCommand { get; }
    public DelegateCommand<QueuedMessage> RemoveQueuedMessageCommand { get; }
    public DelegateCommand<ApprovalModel> SelectApprovalCommand { get; }
    public DelegateCommand<SessionHeader> DeleteSessionCommand { get; }
    public DelegateCommand<SessionHeader> RenameSessionCommand { get; }
    public DelegateCommand<SessionHeader> OpenRawSessionFileCommand { get; }
    public DelegateCommand ClearSearchCommand => new DelegateCommand(() => ToolSearchText = "");
    public DelegateCommand ToggleToolsPopupCommand { get; }
    public DelegateCommand OpenSessionPanelCommand { get; }
    public DelegateCommand SendChatCommand { get; }
    public DelegateCommand StopCommand { get; }
    public DelegateCommand CancelCommand { get; }
    public DelegateCommand ClearCommand { get; }
    public DelegateCommand NewSessionCommand { get; }
    public DelegateCommand ClearChatCommand { get; }

    /// <summary>
    /// ★ 2026-11-14(P0-2):结局提示条上的"继续"按钮.
    /// 旧实现把"回复『继续』即可…"写进正文,用户得自己复制粘贴;现在提示里直接带按钮.
    /// </summary>
    public DelegateCommand ContinueGenerationCommand { get; }
    public DelegateCommand<string> CopyMessageCommand { get; }
    public DelegateCommand<string> ResendMessageCommand { get; }

    /// <summary>
    /// ★ 2026-12-02（`RewindToMessage` 的桌面入口）：把这条提问**及其之后**的内容从模型历史里去掉，
    /// 内容放回输入框方便改了重发。参数是那条 <see cref="ChatItem"/>（要它的时间当切点）。
    /// </summary>
    public DelegateCommand<ChatItem> RewindToMessageCommand { get; }
    public DelegateCommand ClearActiveDocCommand { get; }
    public DelegateCommand LoadHistoryCommand { get; }
    public DelegateCommand<SessionHeader> SwitchSessionCommand { get; }

    #endregion

    #region ctor

    private IEventAggregator _ea;

    private IStorageService _storageService;

    private readonly IAgentFactory _agentFactory;

    /// <summary>
    /// Agent 实例登记表（2026-11-21）。为 null 时退回"面板私有持有"的旧行为
    /// （没注册宿主的宿主环境 / 单测里最小构造都不会因此崩）。
    /// </summary>
    private readonly Core.Interfaces.IHostedAgentService? _hostedAgents;

    /// <summary>
    /// 桌面面板在登记表里的 key。
    /// <para>★ 用**固定 key** 而不是"每个会话一个实例"：面板的会话切换靠
    /// <c>RestoreSessionAsync</c>（导入 session 状态 + 按 <c>SessionDbKey</c> 读历史）完成，
    /// 一个实例就够；每个会话一个实例会让"工具白名单快照/模式提示"这些按实例维护的状态
    /// 跟着会话分叉，反而更难对齐。</para>
    /// <para>Web 侧用 <c>web-*</c> key，两边互不可见（不串流式状态与插话队列）。</para>
    /// </summary>
    public const string PanelAgentKey = "wpf-panel";

    private IAgentService? _chatAgent;

    // ★★★ 2026-11-14:用户提问导航条(借鉴 dsh 的"会话内可回溯"体验).
    //   只引用 Messages 里的同一批 ChatItem 实例(不复制内容)——
    //   跳转时 View 按引用在 Messages 里找索引,直接按条目滚动(CanContentScroll=True
    //   时 VerticalOffset 的单位就是条目索引,本仓已实证 extent=条目数).
    //   steer 插话(Role=User)同样算锚点——它也是一次有效输入.
    public System.Collections.ObjectModel.ObservableCollection<ChatItem> UserQuestionItems { get; }
        = new();

    // ★★★ 2026-11-14(P0-1 缺口):只读待办面板.
    //   数据真源是 TodoWrite 落的那份 JSON,UI **只读不写**;模型每次整表覆盖后发事件通知刷新.
    //   单独用 TodoPanelItem 而不是直接绑 Shared 的 TodoItem:状态→记号/颜色是展示判定,
    //   放在 Core 的展示模型里,XAML 只做绑定(避免在视图里写一堆触发器逻辑).
    public ObservableCollection<TodoPanelItem> TodoItems { get; } = new();
    public bool HasTodoItems => TodoItems.Count > 0;

    private readonly AgentTodoStore _todoStore = new();

    /// <summary>按当前会话重读待办表.可在任意线程调用(集合更新会切回 UI 线程).</summary>
    private void RefreshTodoPanel()
    {
        // 面板是旁路展示:读盘/调度失败都只是"暂时没进度",绝不能影响发消息.
        try
        {
            var snapshot = _todoStore.Load(CurrentSessionId);

            void Apply()
            {
                TodoItems.Clear();
                foreach (var item in snapshot)
                    TodoItems.Add(new TodoPanelItem { Content = item.Content, Status = item.Status });
                RaisePropertyChanged(nameof(HasTodoItems));
            }

            var dispatcher = Application.Current?.Dispatcher;
            if (dispatcher is null || dispatcher.CheckAccess()) Apply();
            else dispatcher.Invoke(Apply);
        }
        catch { }
    }

    private void SyncUserQuestionItems(NotifyCollectionChangedEventArgs e)
    {
        static bool IsUser(ChatItem m) =>
            string.Equals(m.Role, "User", StringComparison.OrdinalIgnoreCase);

        try
        {
            switch (e.Action)
            {
                case NotifyCollectionChangedAction.Add:
                    if (e.NewItems != null)
                        foreach (ChatItem item in e.NewItems)
                            if (IsUser(item)) UserQuestionItems.Add(item);
                    break;

                case NotifyCollectionChangedAction.Remove:
                    if (e.OldItems != null)
                        foreach (ChatItem item in e.OldItems)
                            if (IsUser(item))
                            {
                                var at = UserQuestionItems.IndexOf(item);
                                if (at >= 0) UserQuestionItems.RemoveAt(at);
                            }
                    break;

                default:
                    // Replace / Move / Reset(历史重建,清空):全量重建最稳
                    UserQuestionItems.Clear();
                    foreach (var m in Messages)
                        if (IsUser(m)) UserQuestionItems.Add(m);
                    break;
            }
        }
        catch { /* 导航条是辅助 UI,同步失败不影响对话 */ }
    }

    /// <summary>"补全请求因 Agent 未就绪被丢弃"只告警一次,避免每次按键刷日志.</summary>
    private bool _completeNoAgentWarned;

    private IPromptService _promptService;

    private IStudioInterface _appContext;

    private TestBridgeProvider? _bridge;

    private IDocumentService _docService;

    private IRegionManager _regionManager;

    /// <summary>★ 2026-11-04:子 Agent 定义目录(工具面板展示 + 持久化勾选都从它取,别自己扫盘).</summary>
    private readonly AgentRegistry _subAgentRegistry;

    public ChatPanelViewModel(
        IStudioInterface studioInterface,
        IAgentFactory agentFactory,
        SessionStore sessionStore,
        IEventAggregator eventAggregator,
        IDocumentService docService,
        IRegionManager regionManager,
        IStorageService storageService,
        IPromptService promptService,
        ISkillService skillService,
        TestBridgeProvider testBridgeProvider,
        AgentRegistry subAgentRegistry,
        IBackgroundTaskService backgroundTasks,
        Core.Interfaces.IHostedAgentService? hostedAgents = null)
    {
        _hostedAgents = hostedAgents;

        _backgroundTasks = backgroundTasks;

        _docService = docService;

        _storageService = storageService;

        // 聊天字号:唯一入口＝Config.json 的 chatFontSizeScale，启动时读一次（运行期只读）
        _chatFontSizeScale = System.Math.Max(0.5, System.Math.Min(2.0, _storageService.ConfigModel.ChatFontSizeScale));
        if (_chatFontSizeScale <= 0) _chatFontSizeScale = 1.0;

        _ea = eventAggregator;

        _agentFactory = agentFactory;

        _promptService = promptService;

        _sessionStore = sessionStore;

        _appContext = studioInterface;

        _bridge = testBridgeProvider;

        _regionManager = regionManager;

        _subAgentRegistry = subAgentRegistry;

        // ★ 导航条数据源:Messages 增删时同步用户提问锚点(低频事件,直接重建/增删即可)
        Messages.CollectionChanged += (_, e) => SyncUserQuestionItems(e);
        TodoItems.CollectionChanged += (_, _) => RaisePropertyChanged(nameof(HasTodoItems));

        SendChatCommand = new DelegateCommand(
                async () => await SendChatMessageAsync(),
                // ★ 2026-10-20:忙时也允许点击——此时消息进队列而不是被丢弃
                // ★ 2026-10-21:**只有附件(没打字)也必须能发**.旧判断只认 ChatText,
                //   于是"只贴一张截图"时发送按钮恒为禁用 = 用户报障"只有图片无法发送".
                () => !string.IsNullOrWhiteSpace(SelectedModel)
                      && (!string.IsNullOrWhiteSpace(ChatText) || UploadedFiles.Count > 0))
            .ObservesProperty(() => IsSending)
             .ObservesProperty(() => ChatText)
             .ObservesProperty(() => HasUploadedFiles);

        // ★ 2026-11-14(P0-2):"继续生成"= 直接发一句"继续",语义与用户手打一致
        //   (Agent 是按自然语言续跑的,没有 prefill 通道——见 P0-3 待办).
        //   只在空闲时可点,避免上一轮还在跑时把"继续"排进队列.
        ContinueGenerationCommand = new DelegateCommand(
                () => AskAiAssistant("继续"),
                // 只看"是否正在跑"——不要在这里判 _chatAgent != null:
                // Agent 是异步重建的,加了它按钮会停在禁用态(CanExecute 只在 IsSending 变化时重算).
                () => !IsSending)
            .ObservesProperty(() => IsSending);

        StopCommand = new DelegateCommand(() =>
        {
            _cts?.Cancel(); // 触发取消

            // ★ 2026-11-05:异步子任务挂在独立 CTS 上,不跟着主对话取消;不显式停会继续烧 token
            var bg = Agent.Services.SubAgentCancellationHub.CancelAll();
            if (bg > 0)
                AddSystemMessage($"⏹ 已同时停止 {bg} 个后台子任务");

            // ★★★ 2026-11-29(P2-32)：**不在这里清 IsSending**。
            //   取消 != 本轮已结束。立刻清掉会允许"同一会话再发一条"，而旧 run 还在跑
            //   （撞 AgentService 的 single-flight，或两条流抢同一个 Agent 的 session）。
            //   真正的复位交给 SendAsync 的 finally（按代次判定），Stop 只负责"请求停止"。
            AddSystemMessage("⏹ 正在停止本轮…");
        });

        // ★ 2026-10-20:队列项编辑 = 移出队列 + 回填输入框(按需求需用户重新发送)
        EditQueuedMessageCommand = new DelegateCommand<QueuedMessage>(q =>
        {
            if (q == null) return;
            MessageQueue.Remove(q);
            ChatText = q.Text;
            LogService.Instance.AddLog("ChatPanel", "队列消息已取回输入框，修改后请重新发送", "step");
        });

        RemoveQueuedMessageCommand = new DelegateCommand<QueuedMessage>(q =>
        {
            if (q == null) return;
            MessageQueue.Remove(q);
        });

        // 队列数量变化 → 顶部面板显隐与标题同步
        MessageQueue.CollectionChanged += (_, _) =>
        {
            RaisePropertyChanged(nameof(HasQueuedMessages));
            RaisePropertyChanged(nameof(QueuedHeaderText));

            // ★ 2026-11-29（durable inbox）：队列一变就落盘。
            //   排队消息原先只活在内存里，关一次程序就全丢，而且没有任何提示——
            //   用户只会以为自己没排上。按会话存，切会话换一份。
            PersistQueuedMessages();
        };

        // ★ 启动时恢复一次（此时集合为空，Restore 里的 Clear 不会触发持久化）。
        //   之后 CurrentSessionId 被设成真实会话时会再恢复一份。
        RestoreQueuedMessages();

        RebuildAgentCommand = new DelegateCommand(() => {

            // 与 SaveToolConfiguration 共用同一个同步入口,保证
            // "界面勾选 / 持久化 / Agent filterTools"三处永远一致.
            SyncEnabledToolsToContext();

            _storageService.ToolModel.LastEnabledTools = _appContext.EnabledTools;
            SaveModeTools(ChatMode, _appContext.EnabledTools ?? new List<string>());
            _storageService.ToolModel.IsSkillsEnabled = IsSkillsEnabled;
            _storageService.ToolModel.IsMcpEnabled = IsMcpEnabled;
            _storageService.ToolModel.IsA2AEnabled = IsA2AEnabled;
            ApplySubAgentSelection();

            _storageService.SaveToolConfig();

            RebuildAgent("工具切换");
            IsToolsPopupOpen = false;
        });

        ToggleHistoryCommand = new DelegateCommand(() => IsHistoryListVisible = !IsHistoryListVisible);

        CancelCommand = new DelegateCommand(CancelSend, () => IsBusy)
                               .ObservesProperty(() => IsBusy);

        // ★ 2026-11-19：清空聊天 = 真的把这段对话删掉（索引 + 向量库 + 旁路文件）再起新会话。
        //   旧实现只清内存，重启切回来内容还在。
        ClearCommand = new DelegateCommand(async () => await OnClearCurrentSessionAsync());

        // 确保文件夹存在
        if (!Directory.Exists(SessionsFolder)) Directory.CreateDirectory(SessionsFolder);

        NewSessionCommand = new DelegateCommand(NewSession);

        // ★ 2026-11-19：清空所有历史也要等库清理做完（旧实现只清索引，数据全留在 db 里）
        ClearAllSessionsCommand = new DelegateCommand(async () => await OnClearAllSessionsAsync());
        // ★ 2026-11-19：删除会话要等历史清理真的做完（见 OnDeleteMultipleSessionsAsync）
        DeleteMultipleSessionsCommand = new DelegateCommand(async () => await OnDeleteMultipleSessionsAsync());

        CopyMessageCommand = new DelegateCommand<string>(content =>
        {
            // ★ 2026-10-20:Clipboard.SetText 在剪贴板被其他进程占用时抛
            //   ExternalException(0x800401D0 CLIPBRD_E_CANT_OPEN)——远程桌面 /
            //   安全软件等场景常见,旧实现直接把异常抛到 UI(用户点"复制"看到错误框).
            //   现在统一走 TryCopyToClipboard:短重试 + 失败只提示不崩.
            if (!string.IsNullOrEmpty(content))
                TryCopyToClipboard(content);
        });

        ResendMessageCommand = new DelegateCommand<string>(content =>
        {
            if (!string.IsNullOrEmpty(content))
            {
                ChatText = content;
                SendChatCommand.Execute();
            }
        });

        // ★ 2026-12-02（RewindToMessage 桌面入口）：回退到这条提问之前。
        //   与"重新发送"的区别：重新发送是**追加**一轮（模型还记着原来那条），
        //   回退是把原来那条及其之后从历史里删掉再让你改 —— 后者才治"它一直按错的上下文答"。
        RewindToMessageCommand = new DelegateCommand<ChatItem>(async item => await RewindToMessageAsync(item));

        // 耗时操作改为异步或延迟触发
        Application.Current.Dispatcher.InvokeAsync(async () =>
        {
            await LoadSessionsList();

            // 修改后:确保从磁盘找到最后修改的文件
            var latestHeader = _allSessions.FirstOrDefault(); // GetAllSessions 已按时间倒序

            if (latestHeader != null)
                SwitchSessionCommand.Execute(latestHeader);
            else
                NewSession();

        }, DispatcherPriority.Background);

        LoadModels();// 加载模型

        // ★ 2026-11-01:工作模式必须在 InitializeTools 之前恢复——三种模式各有自己的
        //   默认工具集,晚于初始化会把界面勾选覆盖成错误的模式清单.
        // ★ 2026-11-14:产品默认工作模式由"测试"改为"聊天".
        //   一次性迁移:只在从未迁移过的配置上生效;之后用户手动切回测试模式,
        //   不会再被启动逻辑改回去(靠 ChatModeDefaultedToChat 这个闸).
        if (!_storageService.ToolModel.ChatModeDefaultedToChat)
        {
            _storageService.ToolModel.ChatMode = ChatMode.Chat;
            _storageService.ToolModel.ChatModeDefaultedToChat = true;
            _storageService.SaveAppConfig("默认工作模式改为聊天模式");
            LogService.Instance.AddLog("ChatPanel",
                "默认工作模式已改为「聊天模式」（一次性迁移；之后按你上次的选择恢复）", "notice");
        }
        ChatMode = _storageService.ToolModel.ChatMode;
        // ★ 2026-11-14:配置值与字段默认值相同时 SetProperty 不触发,setter 里的下拉同步会被跳过
        //   ⇒ 启动后下拉空白,必须手动选一次.这里显式对齐一次(幂等).
        SyncSelectedChatModeOption();
        LogService.Instance.AddLog("ChatPanel", $"工作模式：{ChatModeName}", "step");

        // ★ 2026-10-20(启动竞态修复):InitializeTools 必须早于下面"工厂就绪 →
        //   RebuildAgent(初始化完成)"执行.旧实现把它放在构造函数末尾(L930),
        //   而 RebuildAgent 在 L685 就跑完了——此时 ToolCategories 还是空的,
        //   SyncEnabledToolsToContext 的空集合守卫直接返回,agent 以**空 filterTools**
        //   创建(_alltools 零匹配,只剩 run_shell 等常挂工具).InitializeTools
        //   在首个 await 前同步完成,放这里即可保证白名单先就绪.
        _ = InitializeTools();

        SwitchSessionCommand = new DelegateCommand<SessionHeader>(async (session) =>
        {
            if (session == null || session.SessionId == CurrentSessionId) return;

            // ★★★ 2026-11-29(P1-4)：运行中**禁止切会话**。旧实现无守卫：A 流式输出时切到 B，
            //   会把共享 _session 换成 B 并对同一运行中的 Agent 执行 Import/Reset ⇒ A 后续的
            //   工具调用/审批/工作记忆/最终回复可能归入 B，或 A 状态丢失。前置拒绝，不动状态。
            if (IsSending)
            {
                AddSystemMessage("任务进行中，请先停止或等待完成后再切换会话（避免本轮回复与历史串写）。");
                return;
            }

            CurrentSessionId = session.SessionId;
            SelectedSessionHeader = session;
            IsHistoryListVisible = false;

            SetActiveSession(session.SessionId);
            _pendingSessionRestore = session.SessionId;

            await LoadSessionAsync(session);
        });

        // 加载完整历史
        LoadHistoryCommand = new DelegateCommand(async () => await LoadFullHistoryAsync());


        if (_agentFactory.IsInitialized)
        {
            RebuildAgent("初始化完成");
        }
        else
        {
            // 情况 B: 如果还在初始化过程中,监听“工厂就绪”事件
            _ea.GetEvent<AgentFactoryReadyEvent>().Subscribe(() =>
            {
                Application.Current.Dispatcher.Invoke(() => RebuildAgent("Agent 工厂就绪"));
            }, ThreadOption.UIThread, keepSubscriberReferenceAlive: false);
        }

        // ★ 2026-10-19:恢复上次选择的审批模式(配置持久化).
        //   ChatPanel 是瞬态导航视图,切走再切回会重建 VM——旧实现每次回退成
        //   "默认审批",用户切了"绕过审批"仍弹窗,看起来就是"切换无效".
        var savedApproval = _storageService.ToolModel.ApprovalMode;
        SelectedApproval = Approvals.FirstOrDefault(a => a.ApprovalMode == savedApproval)
                           ?? Approvals.FirstOrDefault()!;
        foreach (var a in Approvals) a.IsSelectedApproval = ReferenceEquals(a, SelectedApproval);

        SelectedSession = Sessions.FirstOrDefault()!;

        // 订阅工具集变化事件
        _ea.GetEvent<AgentToolsChangedEvent>().Subscribe(() =>
        {
            // 使用 Dispatcher 确保在 UI 线程上执行
            Application.Current.Dispatcher.Invoke(() =>
            {
                // ★ 2026-10-16 修复"启动期无限重建 Agent 刷屏":工厂未就绪时,
                //   工具变更只可能来自 MCP 启动过程(每启动/失败一个服务器一条事件).
                //   此时 RebuildAgent 必然 no-op,但旧代码先打日志——用户看到
                //   "检测到工具集变化,正在重建 Agent..."无限刷屏,实则一次都没重建.
                //   就绪前静默跳过;已加载的工具会在首次就绪构建时全部进入工具集.
                if (!_agentFactory.IsInitialized) return;

                // ★ 2026-11-29：McpService 启动成功时会把 ToolModel.IsMcpEnabled 打开。
                //   面板 VM 是瞬态的，内存里可能还留着旧 false；这里先同步真源再重建，
                //   否则用户随后关一次工具面板，旧值会被 SaveToolOptions 写回去（又变"启动有工具、Agent 没有"）。
                IsMcpEnabled = _storageService.ToolModel.IsMcpEnabled;
                LogService.Instance.AddLog("ChatPanel", "检测到工具集变化，正在重建 Agent...", "alert");
                RebuildAgent("Agent 工具变更");
            });
        }, ThreadOption.UIThread, keepSubscriberReferenceAlive: false);

        // ★ 2026-10-19:审批等待提示(Agent 弹审批框前广播).
        //   没有它,多步任务里用户看到的是"回复突然停住"——点停止或发新消息,
        //   旧流被 _cts.Cancel() 静默取消,任务半途而废且无任何说明.
        _ea.GetEvent<ToolApprovalPendingEvent>().Subscribe(ShowApprovalPending,
            ThreadOption.UIThread, keepSubscriberReferenceAlive: false);

        // ★ 2026-10-19:审批一有结果就更新等待行——工具开始执行后(可能几分钟)
        //   界面不能还挂着"⏳ 等待审批",否则用户以为卡在审批(线上事故观感).
        //   允许 → 改成"已授权,工具执行中";拒绝 → 移除.
        _ea.GetEvent<ToolApprovalResolvedEvent>().Subscribe(OnApprovalResolved,
            ThreadOption.UIThread, keepSubscriberReferenceAlive: false);

        // ★ 2026-11-04:子 Agent 干活状态(payload 非空 = 开始,空串 = 该次委派结束).
        //   委派期间主 Agent 只是"某个工具没返回",不署名就会被当成卡死.
        _ea.GetEvent<SubAgentActivityEvent>().Subscribe(OnSubAgentActivity,
            ThreadOption.UIThread, keepSubscriberReferenceAlive: false);

        // ★ 2026-11-05 流式 watchdog:模型长时间无输出时给一句提示(只提示一次)
        _ea.GetEvent<Core.Events.AgentStallEvent>().Subscribe(msg =>
        {
            AddSystemMessage("⏳ " + msg);
            ScrollToBottomRequested?.Invoke();
        }, ThreadOption.UIThread, keepSubscriberReferenceAlive: false);

        // ★ 2026-11-14:插话被**真正并入模型请求**时才把角标从"等待"切成"已生效".
        //   旧实现只有"将在下一个工具边界生效"这一句,用户无从判断插话是否被采纳,
        //   加上模型当时仍在跑原任务,观感就是"插话无效".
        _ea.GetEvent<Core.Events.AgentSteerAppliedEvent>().Subscribe(OnSteerApplied,
            ThreadOption.UIThread, keepSubscriberReferenceAlive: false);

        // ★ 2026-11-14:TodoWrite 整表覆盖/清空后刷新只读待办面板.
        //   payload 为空 = 未知会话(工具没拿到 sid),一律刷新,宁可多刷不可漏刷.
        _ea.GetEvent<AgentTodoChangedEvent>().Subscribe(sid =>
        {
            if (string.IsNullOrEmpty(sid) || sid == CurrentSessionId)
                RefreshTodoPanel();
        }, ThreadOption.UIThread, keepSubscriberReferenceAlive: false);

        // ★ 2026-11-04 异步委派:步进进度(第 N/M 步 · 当前工具)更新同一条活动行
        _ea.GetEvent<Core.Events.SubAgentProgressEvent>().Subscribe(OnSubAgentProgress,
            ThreadOption.UIThread, keepSubscriberReferenceAlive: false);

        // 异步任务结束 → 对话里出一条系统消息(不自动触发 LLM)
        _ea.GetEvent<Core.Events.SubAgentTaskCompletedEvent>().Subscribe(OnSubAgentTaskCompleted,
            ThreadOption.UIThread, keepSubscriberReferenceAlive: false);

        // ★ 2026-11-16 后台作业结束:放音 + 气泡 + **叫醒 agent**.
        //   与上面那条的差别就在于"谁在等":委派是本轮发起的(agent 还能自己轮询),
        //   后台作业是**本轮结束之后**才跑完的——没有人等它,不叫醒就只剩一块没人看的黑板.
        _ea.GetEvent<Core.Events.BackgroundJobCompletedEvent>().Subscribe(OnBackgroundJobCompleted,
            ThreadOption.UIThread, keepSubscriberReferenceAlive: false);

        // 配置变化时重新初始化
        _ea.GetEvent<SaveAiConfigEvent>().Subscribe(async (reason) =>
        {
            LoadModels();
            RebuildAgent(reason);
        });

        // ★ 2026-10-19:技能库变化(Agent 用 InstallSkill/CreateSkill/UninstallSkill 装了技能,
        //   或"AI工具管理"保存/删除 JSON 技能)→ 重建 Agent 让新技能即刻生效.
        //   旧实现 SkillsChangedEvent 没有任何订阅方——JSON 技能保存后 UI 提示
        //   "可能需要刷新会话才能生效",文件型技能安装后更是完全不生效.
        _ea.GetEvent<SkillsChangedEvent>().Subscribe(() =>
        {
            Application.Current.Dispatcher.Invoke(() =>
            {
                if (!_agentFactory.IsInitialized) return;
                LogService.Instance.AddLog("ChatPanel", "检测到技能库变化，正在重建 Agent...", "alert");
                RebuildAgent("技能库变更");
            });
        }, ThreadOption.UIThread, keepSubscriberReferenceAlive: false);

        _ea.GetEvent<WorkspaceChangedEvent>().Subscribe(async () =>
        {

            if (!IsModelMissing)
            {
                RebuildAgent("重载配置");
            }
        });


        LoadPhrases();

        AddPhraseCommand = new DelegateCommand(() => IsAddingPhrase = true);

        ConfirmAddPhraseCommand = new DelegateCommand(() =>
        {
            if (!string.IsNullOrWhiteSpace(NewPhraseText))
            {
                QuickPhrases.Add(new QuickPhrase { Text = NewPhraseText.Trim() });
                SavePhrases();
            }
            NewPhraseText = "";
            IsAddingPhrase = false;
        });

        CancelAddPhraseCommand = new DelegateCommand(() =>
        {
            NewPhraseText = "";
            IsAddingPhrase = false;
        });

        DeletePhraseCommand = new DelegateCommand<QuickPhrase>(p =>
        {
            if (p != null)
            {
                QuickPhrases.Remove(p); SavePhrases();
            }
        });

        InsertPhraseCommand = new DelegateCommand<string>(text =>
        {
            if (!string.IsNullOrEmpty(text))
                ChatText = (ChatText ?? "") + text;
        });

        UploadFileCommand = new DelegateCommand(() =>
        {
            var dialog = new Microsoft.Win32.OpenFileDialog
            {
                Title = "选择文件",
                Filter = "支持的文件|*.txt;*.md;*.json;*.pdf;*.docx;*.xlsx;*.pptx;*.png;*.jpg;*.jpeg|所有文件|*.*",
                Multiselect = true
            };
            if (dialog.ShowDialog() != true) return;
            AddFiles(dialog.FileNames);
        });

        RemoveFileCommand = new DelegateCommand<UploadedFileModel>(f =>
        {
            if (f != null) { UploadedFiles.Remove(f); HasUploadedFiles = UploadedFiles.Any(); }
        });


        _bridge.OnStatusUpdate += status =>
        {
            Application.Current.Dispatcher.BeginInvoke(() =>
            {
                // 如果是步进模式的提示,可以用特殊颜色或加粗显示
                if (status.Contains("[步进确认]"))
                {
                    Messages.Add(new ChatItem
                    {
                        Role = "System",
                        Content = $"🕒 {status}",
                        Time = DateTime.Now
                    });
                }
                else
                {
                    Messages.Add(new ChatItem { Role = "System", Content = status, Time = DateTime.Now });
                }
            });
        };


        // ── 功能测试阻塞 → 唤醒 Agent 判断（2026-11-19）─────────────────────
        //
        // ★ 过去阻塞只做两件事：推一条状态消息 + 等人工面板。**模型根本没被叫醒**，
        //   所以"这是定位类还是断言类"无人判断 —— 用户看到的就是"卡住了，AI 一句话都没有"。
        //   现在把阻塞当成一次唤醒请求：起一轮，让 agent 自己看上下文决定接管还是交给人。
        _bridge.OnAgentWakeRequested += prompt =>
        {
            Application.Current.Dispatcher.BeginInvoke(new Action(async () =>
            {
                AddSystemMessage("🔔 功能测试阻塞，已唤醒 AI 判断如何处理；"
                                 + "你也可以直接在「功能测试」页点「重试 / 跳过 / 中止」。");

                try
                {
                    if (IsSending)
                    {
                        // 正在跑别的一轮：排队，别把它打断（打断会丢当前这轮的中间结论）
                        MessageQueue.Add(new QueuedMessage { Text = prompt });
                        LogService.Instance.AddLog("ChatPanel", "阻塞唤醒已排队（当前有对话在进行）", "step");
                        return;
                    }

                    ChatText = prompt;
                    await SendChatMessageAsync();
                }
                catch (Exception ex)
                {
                    // 唤醒失败不能影响测试本身：测试那边仍会等人（按钮可用）
                    AddSystemMessage($"唤醒处理失败：{ex.Message}（可在「功能测试」页直接点按钮）");
                    LogService.Instance.AddLog("ChatPanel", $"阻塞唤醒失败: {ex.Message}", "warning");
                }
            }));
        };

        // ── 「询问 AI」事件（2026-11-19 补订阅）────────────────────────────
        //
        // ★ 这次审计发现的哑弹：日志面板 / 编辑器右键 / 扫描页都在 Publish `AskAiEvent`，
        //   **全仓没有一个订阅者** ⇒ 点了什么都不发生。功能看起来存在，实际是空的。
        //   这里把它接到发送链上：内容进 ChatText 后走正常的发送流程（含排队/流式/工具）。
        _ea.GetEvent<AskAiEvent>().Subscribe(payload =>
        {
            Application.Current.Dispatcher.BeginInvoke(new Action(async () =>
            {
                var text = payload?.Prompt ?? "";
                if (string.IsNullOrWhiteSpace(text)) return;

                // 面板没打开时先拉起来，否则用户看不到回答
                try { _ea.GetEvent<OpenAiChatPanelEvent>().Publish(); } catch { }

                if (IsSending)
                {
                    MessageQueue.Add(new QueuedMessage { Text = text });
                    LogService.Instance.AddLog("ChatPanel", "「询问 AI」已排队（当前有对话在进行）", "step");
                    return;
                }

                ChatText = text;
                await SendChatMessageAsync();
            }));
        });

        _ea.GetEvent<TaskStatusChangedEvent>().Subscribe(task =>
        {
            if (task.Status == ScheduledTaskStatus.Completed)
            {
                AddSystemMessage($"✅ 定时任务 [{task.Name}] 已在后台执行完毕。结果：{task.LastResult}");
            }
            else if (task.Status == ScheduledTaskStatus.Failed)
            {
                // ★ 2026-11-18：失败也必须说。
                //   定时任务无人盯着，静默失败的结果是"用户每天都以为跑过了"——
                //   比不做定时更糟，因为报告里从此没有任何数据，而没人会去看任务列表。
                AddSystemMessage($"❌ 定时任务 [{task.Name}] 执行失败：{task.LastResult}");
            }
            else if (task.Status == ScheduledTaskStatus.Waiting && task.IsRepeating)
            {
                // 重复任务自续期后回到 Waiting：让用户确认"确实排上了下一轮"
                AddSystemMessage($"🔁 定时任务 [{task.Name}] 下一轮：{task.ScheduledTime:yyyy-MM-dd HH:mm}"
                                 + $"（每 {task.IntervalMinutes} 分钟）");
            }
        }, ThreadOption.UIThread);


        _ea.GetEvent<AiCompleteRequestEvent>().Subscribe(OnCompleteRequest);

        _ea.GetEvent<AiEditRequestWithContentEvent>().Subscribe(OnEditRequest);


        ClearActiveDocCommand = new DelegateCommand(() =>
        {
            _docService.ClearActiveDocument();
            RaisePropertyChanged(nameof(HasActiveDocument));
            RaisePropertyChanged(nameof(ActiveDocumentName));
        });

        _ea.GetEvent<ActiveDocumentChangedEvent>().Subscribe(() =>
        {
            RaisePropertyChanged(nameof(HasActiveDocument));
            RaisePropertyChanged(nameof(ActiveDocumentName));
        }, ThreadOption.UIThread);

        ToggleToolsPopupCommand = new DelegateCommand(() => IsToolsPopupOpen = !IsToolsPopupOpen);

        OpenSessionPanelCommand = new DelegateCommand(OnToggleSessionChatPanel);


        RefreshSessionCommand = new DelegateCommand(async () => await LoadSessionsList());

        SearchSessionCommand = new DelegateCommand(() =>
        {
            IsSearchOpen = true;
        });
        CloseSearchCommand = new DelegateCommand(() =>
        {
            IsSearchOpen = false;
        });

        ToggleSessionCommand = new DelegateCommand(() =>
        {
            IsSessionPanelOpen = !IsSessionPanelOpen;
        });

        ToggleApprovalCommand = new DelegateCommand(() =>
        {
            IsApprovalPanelOpen = !IsApprovalPanelOpen;
        });

        // ★ 2026-11-29:聊天面板 Markdown 字号缩放.步长 0.05,范围 0.75~1.30.

        // ★ 2026-11-01:模式切换改由下拉(SelectedChatModeOption)驱动,
        //   落地逻辑见 SwitchChatMode:保存旧模式勾选 → 载入新模式工具集 → 重建 Agent.

        // ★ 2026-10-19:审批模式选择走显式命令(不再依赖 ListBox 选中态).
        //   用户反馈"切换绕过审批无效"——ListBox 选中依赖命中测试/容器焦点,
        //   小点击区域时容易只关面板不改值;Button 点击必然触发命令.
        SelectApprovalCommand = new DelegateCommand<ApprovalModel>(model =>
        {
            if (model == null) return;

            // ★★★ 2026-11-29(P1)：运行中**前置拒绝**审批模式切换（与切模型同款守卫）。
            //   旧实现"先写配置+切 UI，再判断 IsSending 决定是否重建"——忙碌时不重建，
            //   于是配置/界面已显示 Default，本轮剩余工具和后续 run 仍按旧 Auto 规则免批，
            //   这是"界面说 Default、实际按 Auto 跑"的安全语义错位。现在拒绝时不动任何状态，
            //   并让下拉回弹到原选中项；run 结束后用户可再切（那时会真正重建 Agent 生效）。
            if (IsSending)
            {
                AddSystemMessage("任务进行中，请先停止或等待完成后再切换审批模式（避免本轮审批规则与界面不一致）。");
                // 回弹：把持久化的真实模式重新对齐到选中项
                var saved = Approvals.FirstOrDefault(a => a.ApprovalMode == _storageService.ToolModel.ApprovalMode);
                if (saved != null)
                {
                    SelectedApproval = saved;
                    foreach (var a in Approvals) a.IsSelectedApproval = ReferenceEquals(a, saved);
                }
                RaisePropertyChanged(nameof(SelectedApproval));
                IsApprovalPanelOpen = false;
                return;
            }

            SelectedApproval = model;
            foreach (var a in Approvals) a.IsSelectedApproval = ReferenceEquals(a, model);
            IsApprovalPanelOpen = false;

            // 持久化:切走视图/重启后不再回退成"默认审批"
            _storageService.ToolModel.ApprovalMode = model.ApprovalMode;
            _storageService.SaveToolConfig();

            // ★ 2026-10-20:审批模式是中间件层配置(AutoApprovalRules),
            //   切换后必须重建 Agent 才生效(此处已确保空闲).
            if (_agentFactory.IsInitialized)
                RebuildAgent($"审批模式切换为「{model.Name}」");
        });
        foreach (var a in Approvals) a.IsSelectedApproval = ReferenceEquals(a, SelectedApproval);

        RenameSessionCommand = new DelegateCommand<SessionHeader>(OnRenameSession);

        OpenRawSessionFileCommand = new DelegateCommand<SessionHeader>(OpenRawSessionFile);
    }

    #endregion

    #region 命令实现 

    private void LoadModels()
    {
        var aiModelsDict = _storageService.ConfigModel.AiModels;

        // ★ 多模型(按 AiTaskType):对话面板属于 Chat 任务类型——已配置 Chat 类型
        //   模型时只列这些;老配置没有任何 Chat 类型模型时退化全量列表
        //   (AgentFactory 解析同样回退全局默认模型,两端行为一致).
        var chatTyped = aiModelsDict
            .Where(kv => kv.Value.TaskType == AiTaskType.Chat)
            .Select(kv => kv.Key)
            .ToList();
        var models = chatTyped.Count > 0 ? chatTyped : aiModelsDict.Keys.ToList();

        if (!models.Any())
        {
            //AddSystemMessage("当前未配置模型");
            LogService.Instance.AddLog("ChatPanel", "当前未配置模型", "notice");
            return;
        }

        ModelList.Clear();
        foreach (var m in models) ModelList.Add(m);

        // 默认选中优先级:Chat 类型激活模型 > Chat 类型首个 > LastModelName(在列表内)> 第一个
        // ★ 2026-11-14:加了"Chat 类型首个"这一级——只要有 Chat 类型模型就默认选它.
        //   旧逻辑在没有激活 Chat 模型时会落到 LastModelName,而那个很可能是 General/Test
        //   类型的配置(历史单模型),用户看到的就是"对话默认选了个别的类型的模型".
        string selected = chatTyped.FirstOrDefault(k => aiModelsDict[k].IsActive)
            ?? chatTyped.FirstOrDefault()
            ?? models.FirstOrDefault(m => m == _storageService.ConfigModel.LastModelName)
            ?? models.First();

        // 纠偏逻辑:LastModelName 失效时同步为默认选中并落盘
        if (string.IsNullOrEmpty(_storageService.ConfigModel.LastModelName) ||
            !aiModelsDict.ContainsKey(_storageService.ConfigModel.LastModelName))
        {
            _storageService.ConfigModel.LastModelName = selected;
            _storageService.SaveAppConfig("同步默认模型");
        }

        _selectedModel = selected;
        RaisePropertyChanged(nameof(SelectedModel));

        RaisePropertyChanged(nameof(IsModelMissing));
    }

    private async void OpenRawSessionFile(SessionHeader sessionHeader)
    {
        if (sessionHeader == null || string.IsNullOrEmpty(sessionHeader.SessionDbKey))
        {
            LogService.Instance.AddLog("Chat", "该会话尚无 SessionDbKey，无法查看", "warn");
            return;
        }

        if (_chatAgent == null)
        {
            LogService.Instance.AddLog("Chat", "AI 尚未就绪，暂时无法查看会话记录", "warn");
            return;
        }

        var msgs = await _chatAgent.LoadHistoryAsync(sessionHeader.SessionDbKey);
        string tempPath = Path.Combine(Path.GetTempPath(), $"session_{sessionHeader.SessionId}_dump.json");
        await File.WriteAllTextAsync(tempPath, JsonConvert.SerializeObject(msgs, Formatting.Indented));

        var p = new NavigationParameters();
        p.Add("Mode", "Scenario");
        p.Add("FilePath", tempPath);
        _regionManager.RequestNavigate("ContentRegion", "ScenarioView", p);

        _ea.GetEvent<OpenRawFileEvent>().Publish(tempPath);

        LogService.Instance.AddLog("ChatPanel", $"正在查看会话记录 (SessionDbKey: {sessionHeader.SessionDbKey})", "step");
    }

    private void SetActiveSession(string sessionId)
    {
        foreach (var s in _allSessions)
        {
            s.IsActive = (s.SessionId == sessionId);
        }
    }

    /// <summary>
    /// ★ 2026-10-20:统一的附件添加入口——"选择文件"按钮 / 拖拽 / 粘贴图片共用
    /// (View 的 Drop/Pasting 处理器调用它,与 UI 勾选同源原则一致:View 不直接动集合).
    /// 过滤目录(拖拽可能带入文件夹)与不存在的路径,按 FilePath 去重(忽略大小写),
    /// 同步 HasUploadedFiles.返回实际新增数量(0 = 全部被去重/过滤).
    /// </summary>
    public int AddFiles(IEnumerable<string> paths)
    {
        if (paths == null) return 0;
        var added = 0;
        foreach (var path in paths)
        {
            if (string.IsNullOrWhiteSpace(path)) continue;
            if (Directory.Exists(path)) continue;               // 拖拽可能带入文件夹
            if (!File.Exists(path)) continue;
            if (UploadedFiles.Any(f => string.Equals(f.FilePath, path, StringComparison.OrdinalIgnoreCase)))
                continue;
            UploadedFiles.Add(new UploadedFileModel
            {
                FilePath = path,
                FileName = Path.GetFileName(path)
            });
            added++;
        }
        if (added > 0)
        {
            HasUploadedFiles = UploadedFiles.Any();
            LogService.Instance.AddLog("ChatPanel",
                $"已添加 {added} 个附件（选择/拖拽/粘贴）", "step");
        }
        else if (paths.Any(p => !string.IsNullOrWhiteSpace(p)))
        {
            // 一个都没进来通常是拖了文件夹(或全被去重):不写这条日志,用户只会觉得"没反应"
            LogService.Instance.AddLog("ChatPanel",
                "拖入的项没有可添加的文件（文件夹不会被当作附件，重复项已忽略；请拖具体文件）", "warning");
        }

        return added;
    }

    /// <summary>
    /// ★ 2026-10-20:安全的剪贴板写入.WPF <see cref="System.Windows.Clipboard.SetText(string)"/>
    /// 在剪贴板被其他进程锁定时抛 ExternalException(0x800401D0 CLIPBRD_E_CANT_OPEN).
    /// 经典解法是短重试(Win32 OpenClipboard 忙等),这里用 async 重试不卡 UI 线程;
    /// 仍失败则给用户一句可读提示,而不是把 COM 异常裸抛到界面.
    /// </summary>
    private async void TryCopyToClipboard(string text)
    {
        for (int attempt = 0; attempt < 5; attempt++)
        {
            try
            {
                Clipboard.SetText(text);
                LogService.Instance.AddLog("ChatPanel",
                    $"已复制到剪贴板（{text.Length} 字符）", "step");
                return;
            }
            catch (Exception ex)
            {
                if (attempt == 4)
                {
                    LogService.Instance.AddLog("ChatPanel", $"复制失败：{ex.Message}", "error");
                    AddSystemMessage("复制失败：剪贴板暂时被其他程序占用，请稍后再试。");
                    return;
                }
                LogService.Instance.AddLog("ChatPanel",
                    $"剪贴板被占用，第 {attempt + 1} 次重试：{ex.Message}", "warning");
                await Task.Delay(50 * (attempt + 1));
            }
        }
    }

    private void NewSession()
    {
        // ★★★ 2026-11-29(P1-4)：运行中禁止新建会话（与切会话同源问题：会换 _session 并
        //   对运行中的 Agent Import/Reset，串写本轮回复）。
        if (IsSending)
        {
            AddSystemMessage("任务进行中，请先停止或等待完成后再新建会话。");
            return;
        }

        // ★ 2026-11-15:清掉 SwitchSession 遗留的挂起恢复值.它只有 RebuildAgent 会清,
        //   而 LoadSessionAsync 不清 —— 不清的话,本会话之后任意一次 Agent 重建
        //   (切模式 / 切模型 / 工具变更)都会优先恢复那个旧 sessionId,等于跳回旧会话.
        _pendingSessionRestore = null;

        string newSessionId = DateTime.Now.ToString("yyMMddHHmmssfff");

        string initialName = "新会话 " + newSessionId;

        var newHeader = new SessionHeader
        {
            SessionId = newSessionId,
            DisplayName = initialName,
            LastUpdateTime = DateTime.Now,
            SessionDbKey = "" // 发第一条消息后才会生成
        };

        _allSessions.Insert(0, newHeader);

        _sessionStore.UpsertSession(newHeader);

        Messages.Clear();

        _chatAgent?.ResetSession();

        CurrentSessionId = newSessionId;

        SelectedSessionHeader = newHeader;

        IsHistoryListVisible = false;

        RefreshSessionList();

        SetActiveSession(newSessionId);

        LogService.Instance.AddLog("ChatPanel", "已开启新会话", "notice");
    }

    private async void OnRenameSession(SessionHeader sessionHeader)
    {
        if (sessionHeader == null) return;

        string suggestedName = sessionHeader.DisplayName;

        if (!string.IsNullOrEmpty(sessionHeader.SessionDbKey) && _chatAgent != null)
        {
            var msgs = await _chatAgent.LoadHistoryAsync(sessionHeader.SessionDbKey);
            var firstUserMsg = msgs.FirstOrDefault(m => m.Role == "user");
            if (firstUserMsg != null && !string.IsNullOrWhiteSpace(firstUserMsg.Content))
            {
                suggestedName = firstUserMsg.Content.Trim().Replace("\r", "").Replace("\n", " ");
                if (suggestedName.Length > 10) suggestedName = suggestedName.Substring(0, 10);
            }
        }

        string newName = RenameDialog.Show("重命名会话", "请输入新的会话名称：", suggestedName);

        if (!string.IsNullOrWhiteSpace(newName))
        {
            sessionHeader.DisplayName = newName.Trim();
            _sessionStore.UpsertSession(sessionHeader);
            RefreshSessionList();
            LogService.Instance.AddLog("ChatPanel", $"会话已更名为: {sessionHeader.DisplayName}", "info");
        }
    }

    private void RenameSession(SessionHeader sessionHeader)
    {
        if (sessionHeader == null) return;

        var firstUserMsg = Messages.FirstOrDefault(m => m.Role == "User" || m.Role == "user");

        string suggestedName = sessionHeader.DisplayName;
        if (firstUserMsg != null && !string.IsNullOrWhiteSpace(firstUserMsg.Content))
        {
            suggestedName = firstUserMsg.Content.Trim().Replace("\r", "").Replace("\n", " ");
            if (suggestedName.Length > 10) suggestedName = suggestedName.Substring(0, 10);
        }

        if (!string.IsNullOrWhiteSpace(suggestedName))
        {
            sessionHeader.DisplayName = suggestedName.Trim();
            _sessionStore.UpsertSession(sessionHeader);
            RefreshSessionList();
            LogService.Instance.AddLog("ChatPanel", $"会话已更名为: {sessionHeader.DisplayName}", "info");
        }
    }

    private async Task OnClearAllSessionsAsync()
    {
        // ★ 2026-11-29(P1-4)：运行中禁止清空会话（会把当前会话连同在途 Agent 一起清掉）。
        if (IsSending)
        {
            AddSystemMessage("任务进行中，请先停止或等待完成后再清空会话。");
            return;
        }

        var result = MessageBox.Show("确定要清空所有历史会话吗", "危险操作",
            MessageBoxButton.YesNo, MessageBoxImage.Warning);
        if (result != MessageBoxResult.Yes) return;

        try
        {
            // ★★★ 2026-11-19：**先清库，再清索引**。
            //   旧实现只 `_sessionStore.ClearAll()`（仅清索引文件）⇒ 会话列表空了，
            //   而 chat_history.db 里的消息与向量一条没删：库照样涨，且用户以为"清空了"。
            //   顺序很关键：索引一旦先没了，SessionDbKey 就再也拿不到，库里的行成了永久孤儿。
            foreach (var s in _allSessions)
            {
                _workingMemory.Delete(s.SessionId);
                if (!string.IsNullOrWhiteSpace(s.SessionDbKey) && _chatAgent != null)
                {
                    try { await _chatAgent.DeleteHistoryAsync(s.SessionDbKey); }
                    catch (Exception ex)
                    {
                        LogService.Instance.AddLog("Chat",
                            $"清空所有会话：清理 {s.SessionId} 的历史失败（继续清理其余）：{ex.Message}", "warning");
                    }
                }
                AgentSessionLog.Purge(s.SessionId);
            }

            _sessionStore.ClearAll();
            _allSessions.Clear();
            Messages.Clear();
            CurrentSessionId = DateTime.Now.ToString("yyMMdd_HHmmss_fff");
            IsHistoryListVisible = true;

            RefreshSessionList();
            _chatAgent?.ResetSession();

            LogService.Instance.AddLog("Chat", "所有历史会话已清空", "notice");
        }
        catch (Exception ex)
        {
            LogService.Instance.AddLog("Chat", $"清空失败: {ex.Message}", "error");
        }
    }

    private async Task OnDeleteMultipleSessionsAsync()
    {
        // ★ 2026-11-29(P1-4)：运行中禁止删除会话（删到当前会话会释放在途 Agent/历史）。
        if (IsSending)
        {
            AddSystemMessage("任务进行中，请先停止或等待完成后再删除会话。");
            return;
        }

        var toDelete = _allSessions.Where(s => s.IsSelected).ToList();
        if (!toDelete.Any())
        {
            LogService.Instance.AddLog("Chat", "未选中任何项", "warn");
            return;
        }

        var result = MessageBox.Show($"确定要删除选中的 {toDelete.Count} 个会话吗？",
            "删除确认", MessageBoxButton.YesNo, MessageBoxImage.Warning);
        if (result != MessageBoxResult.Yes) return;

        bool removedCurrent = toDelete.Any(s => s.SessionId == CurrentSessionId);

        _sessionStore.DeleteSessions(toDelete.Select(s => s.SessionId));

        foreach (var session in toDelete)
        {
            _allSessions.Remove(session);
            // ★ 必须 await：旧实现 fire-and-forget，日志已经写「已成功删除」而库里还在删；
            //   空 dbKey（还没发过消息的会话）直接跳过，否则会白跑一轮分页查询。
            if (!string.IsNullOrWhiteSpace(session.SessionDbKey) && _chatAgent != null)
                await _chatAgent.DeleteHistoryAsync(session.SessionDbKey);
            // 记忆随会话一并删除,避免 memory.md 成为无主残留
            _workingMemory.Delete(session.SessionId);
            // ★★★ 2026-11-15(P1):日志里也有**完整对话正文**了,只删向量库等于"删除是假的".
            //   与上面的记忆清理同source:会话消失了,它留在磁盘上的副本也不该留.
            AgentSessionLog.Purge(session.SessionId);
            // ★ 2026-11-30:窗口轮换的外部笔记也归这个会话。不清的话,
            //   会话"删干净了"而笔记还在磁盘上(而且仍能被 ReadContextNote 读到)。
            Core.Context.ContextNoteStore.Purge(session.SessionId);
        }

        RefreshSessionList();

        if (removedCurrent)
        {
            Messages.Clear();
            CurrentSessionId = "";
            SelectedSessionHeader = null;
            IsHistoryListVisible = true;
        }

        LogService.Instance.AddLog("Chat", $"已成功删除 {toDelete.Count} 个会话", "notice");
    }

    private async Task LoadSessionsList()
    {
        _allSessions = _sessionStore.GetAllSessions();

        RefreshSessionList();

        if (!string.IsNullOrEmpty(CurrentSessionId))
            SetActiveSession(CurrentSessionId);

        var current = _allSessions.FirstOrDefault(s => s.SessionId == CurrentSessionId);
        if (current != null)
            SelectedSessionHeader = current;
    }

    private void RefreshSessionList()
    {
        // ── RecentSessions:取最近 5 条,保持引用同一对象
        RecentSessions.Clear();
        foreach (var s in _allSessions.OrderByDescending(x => x.LastUpdateTime).Take(5))
            RecentSessions.Add(s);

        // ── SessionGroups:分组过滤
        ApplySessionFilter();
    }

    // 执行筛选逻辑
    private void ApplySessionFilter()
    {
        SessionGroups.Clear();

        var filtered = string.IsNullOrWhiteSpace(SessionSearchText)
            ? _allSessions
            : _allSessions.Where(s =>
                s.DisplayName.Contains(SessionSearchText, StringComparison.OrdinalIgnoreCase));

        var today = DateTime.Now.Date;

        // ★ 2026-12-03：两分区「今天 / 更早以前」——和资源树一样用 SectionSplitPanel，
        //   两个都展开时平分空间；折叠的分区只留 25px 标题条、不占内容空间。
        //   昨天并入「更早以前」（原三组改两组）。
        var groupOrder = new[] { "今天", "更早以前" };

        var grouped = filtered
            .GroupBy(s => s.LastUpdateTime.Date == today ? "今天" : "更早以前")
            .ToDictionary(g => g.Key);

        foreach (var groupName in groupOrder)
        {
            if (!grouped.TryGetValue(groupName, out var items)) continue;

            var groupVm = new SessionGroup { GroupName = groupName, IsExpanded = true };
            foreach (var item in items.OrderByDescending(s => s.LastUpdateTime))
                groupVm.Sessions.Add(item); // 仍是 _allSessions 中的同一引用

            SessionGroups.Add(groupVm);
        }
    }

    private async Task LoadSessionAsync(SessionHeader session)
    {
        if (session == null) return;

        IsBusy = true;
        try
        {
            await RestoreSessionAsync(session.SessionId, "切换会话");
        }
        finally { IsBusy = false; }
    }

    /// <summary>
    /// 统一的会话恢复入口(SwitchSession / RebuildAgent 共用).
    ///
    /// 修复点(2026-10-16):
    ///  ① 旧实现只有 RebuildAgent 分支在 <c>SessionStateJson</c> 非空时才恢复——
    ///     若某会话 header 缺失 SessionStateJson(历史遗留 / 上次导出中断)但
    ///     VectorStore 里仍有历史,则 Messages 永远为空.现改为"有状态就 Import,
    ///     有 dbKey 就必加载历史"——AI 记忆恢复与历史加载相互独立,任一可用即可显示.
    ///  ② Import + LoadHistory + UI 刷新合并为一次,避免 Clear/Add 与并发重建交错.
    ///  ③ _chatAgent 未就绪(工厂尚未初始化)时安全退出,由后续 RebuildAgent 兜底恢复.
    /// </summary>
    private async Task RestoreSessionAsync(string sessionId, string reason)
    {        if (_chatAgent == null || string.IsNullOrEmpty(sessionId)) return;

        var header = _allSessions.FirstOrDefault(s => s.SessionId == sessionId);
        if (header == null) return;

        try
        {
            // ① AI 记忆绑定恢复(不能省略);失败由 AgentService 内部兜底为新会话
            if (!string.IsNullOrEmpty(header.SessionStateJson))
                await _chatAgent.ImportSessionAsync(header.SessionStateJson);
            else
                _chatAgent.ResetSession();

            // ② 历史加载独立于记忆:header 的 dbKey 优先,缺失时回退 agent 现有 dbKey
            var dbKey = !string.IsNullOrEmpty(header.SessionDbKey)
                ? header.SessionDbKey
                : _chatAgent.CurrentSessionDbKey;

            var historyItems = !string.IsNullOrEmpty(dbKey)
                ? await _chatAgent.LoadHistoryAsync(dbKey)
                : new List<ChatItem>();

            // ★ 2026-10-24:Messages 重建保护(模型切换/工具变更重建的共性路径).
            //   旧实现无脑 Messages.Clear() 后重填——两个真实丢失窗口:
            //   ① 首条消息发送**中途**切模型:该轮尚未落库 ⇒ header.SessionDbKey 为空,
            //      agent 现有 dbKey 也为空 ⇒ historyItems 空 ⇒ UI 历史被清空(用户视角
            //     "切换模型后聊天记录没了");
            //   ② LoadHistoryAsync 读取异常/返回空但 dbKey 非空:数据仍在向量库,清 UI 即人为丢失.
            //   保护:仅当"读到历史"或"本就是个没落过库的新会话"才重建;
            //   dbKey 非空却读到 0 条时保留现有 UI 并告警(保命不清).
            if (historyItems.Count > 0 || string.IsNullOrEmpty(dbKey))
            {
                // ★★★ 2026-11-17:**同一个会话已经显示过,就别整个重画一遍**.
                //
                //   症状(用户 2026-11-17 09:56 报障):勾选工具 → 面板关闭触发 RebuildAgent
                //   → 这里 Clear + 重填 60 条历史 → 屏幕上突然出现一大片"🔧 调用了工具"气泡.
                //   而历史里的工具调用在实时流式时是**内联在助手气泡里**的,只有恢复历史时
                //   才会变成独立气泡(见 AgentService.LoadHistoryAsync 的压缩分支)——
                //   于是同一段对话在"重建"前后长得完全不一样,用户以为凭空多出一堆东西.
                //   重建只需换 Agent(工具集),历史一个字都没变 ⇒ 跳过 UI 重画.
                var alreadyRendered = string.Equals(_renderedSessionId, sessionId, StringComparison.Ordinal)
                                      && Messages.Count > 0;

                if (!alreadyRendered)
                {
                    await Application.Current.Dispatcher.InvokeAsync(() =>
                    {
                        Messages.Clear();
                        foreach (var item in historyItems) Messages.Add(item);
                        RestoreOutcomeNotices();
                    });
                }
                else
                {
                    LogService.Instance.AddLog("ChatPanel",
                        $"{reason} 同一会话已显示（{historyItems.Count} 条历史），跳过界面重画，只重绑 Agent", "debug");
                }

                _renderedSessionId = sessionId;
            }
            else
            {
                // ★★★ 2026-11-29(P2-33)：读到 0 条但 dbKey 非空 —— 必须分清两种情况：
                //   ① 同一个会话（重建 Agent / 首条消息还没落库）⇒ 保留现有气泡，什么都别动；
                //   ② **切到了另一个会话** ⇒ 旧实现原样保留 A 的消息，还把它记成"已渲染 B"，
                //      用户看到的是"B 会话里全是 A 的内容"，而且再也不会重新加载。
                //      B 的历史要么真空、要么读失败；两种都不该拿 A 冒充，清空并说明。
                var sameSession = string.Equals(_renderedSessionId, sessionId, StringComparison.Ordinal);

                if (!sameSession)
                {
                    await Application.Current.Dispatcher.InvokeAsync(() =>
                    {
                        Messages.Clear();
                        RestoreOutcomeNotices();
                    });
                    AddSystemMessage("这个会话暂时没有可显示的历史（可能尚未落库，或历史库读取失败）。");
                }

                LogService.Instance.AddLog("ChatPanel",
                    $"{reason} 历史读取为空但 dbKey 非空（{dbKey}）"
                    + (sameSession ? "，保留当前消息列表不清空" : "，已清空上个会话的气泡"), "warning");
                _renderedSessionId = sessionId;
            }

            LogService.Instance.AddLog("ChatPanel",
                $"{reason} 加载会话成功: {header.DisplayName}（{historyItems.Count} 条历史）", "alert");
        }
        catch (Exception ex)
        {
            LogService.Instance.AddLog("ChatPanel", $"{reason} 加载会话失败: {ex.Message}", "error");
        }
    }

    public void AskAiAssistant(string prompt)
    {
        ChatText = prompt;
        LogService.Instance.AddLog("ChatPanel", "已接收提问", "info");
        SendChatCommand.Execute();
        ChatText = "";

    }

    /// <summary>
    /// 取该模式已保存的工具勾选.<c>hasSaved=false</c> 表示这个模式从没配置过
    /// (老版本只有一份全局清单),调用方应改用该模式的默认清单打底.
    /// </summary>
    private (List<string> Tools, bool HasSaved) ResolveSavedTools(ChatMode mode)
    {
        var byMode = _storageService.ToolModel.EnabledToolsByMode;
        if (byMode.TryGetValue(mode.ToString(), out var saved) && saved != null)
            return (new List<string>(saved), true);

        // 老配置迁移:历史只有一份全局清单,它是用户当时在"测试模式"下的勾选.
        if (mode == ChatMode.Test && _storageService.ToolModel.LastEnabledTools.Count > 0)
            return (new List<string>(_storageService.ToolModel.LastEnabledTools), true);

        return (new List<string>(), false);
    }

    /// <summary>
    /// ★ 2026-11-15:一次性把该模式默认工具集补进已保存清单(启动 + 切模式共用).
    ///
    /// <para><b>为什么需要</b>:<c>EnabledToolsByMode</c> 一旦存过,<c>DefaultTools(mode)</c>
    /// 后来新增的工具永远进不了勾选.实测:测试模式槽位是 19 个基础工具的老清单,
    /// <c>GenerateTestCases</c> 等生成链工具一个都没有 ⇒ 切到测试模式"没有生成工具",
    /// Agent 只能手写一份产品打不开的用例 JSON.</para>
    /// <para><b>为什么用版本号</b>:无脑每次补默认集会把用户主动取消的勾选偷偷恢复.
    /// 只在"默认集版本升过,该模式还没应用"时补一次,补完落盘版本号,
    /// 此后完全尊重用户勾选.<c>ChatModeCatalog.DefaultToolsVersion</c> 加工具时必须 +1.</para>
    /// </summary>
    private void ApplyModeDefaultsOnce(ChatMode mode, List<string> saved)
    {
        var key = mode.ToString();
        var versions = _storageService.ToolModel.ModeDefaultToolVersions;
        if (versions is null)
        {
            versions = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            _storageService.ToolModel.ModeDefaultToolVersions = versions;
        }

        if (versions.TryGetValue(key, out var applied) && applied >= ChatModeCatalog.DefaultToolsVersion)
        {
            // ★★★ 2026-11-17:版本号靠人手 +1,实测漏过(v1 之后默认集又加过人,常量没改)
            //   ⇒ 测试模式槽位里一直没有 GenerateTestPlan,模型的结论是"没有这个功能".
            //   指纹不一致 = 默认集内容真的变了 ⇒ 再补一次;补完记下指纹,之后仍尊重用户勾选.
            var signature = ChatModeCatalog.DefaultToolsSignature(mode);
            var signatures = _storageService.ToolModel.ModeDefaultToolSignatures;
            if (signatures is null)
            {
                signatures = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                _storageService.ToolModel.ModeDefaultToolSignatures = signatures;
            }

            if (signatures.TryGetValue(key, out var appliedSignature)
                && string.Equals(appliedSignature, signature, StringComparison.Ordinal))
                return;

            int repaired = ChatModeCatalog.MergeDefaults(saved, ChatModeCatalog.DefaultTools(mode));
            signatures[key] = signature;
            SaveModeTools(mode, saved);
            _storageService.ToolModel.LastEnabledTools = saved.ToList();
            _storageService.SaveToolConfig();
            LogService.Instance.AddLog("ChatPanel",
                $"「{ChatModeCatalog.Name(mode)}」默认工具集指纹变化（版本仍 v{ChatModeCatalog.DefaultToolsVersion}）："
                + $"补入 {repaired} 个（现共 {saved.Count} 个）。版本号忘了 +1 时这条兜底生效。",
                "notice");
            return;
        }

        int added = ChatModeCatalog.MergeDefaults(saved, ChatModeCatalog.DefaultTools(mode));
        versions[key] = ChatModeCatalog.DefaultToolsVersion;

        // 版本与指纹一起记:只记版本会在下次启动时被"指纹不一致"的兜底再走一遍(无害但会多一条日志)
        if (_storageService.ToolModel.ModeDefaultToolSignatures is null)
            _storageService.ToolModel.ModeDefaultToolSignatures =
                new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        _storageService.ToolModel.ModeDefaultToolSignatures[key] = ChatModeCatalog.DefaultToolsSignature(mode);

        SaveModeTools(mode, saved);
        _storageService.ToolModel.LastEnabledTools = saved.ToList();
        _storageService.SaveToolConfig();
        LogService.Instance.AddLog("ChatPanel",
            $"「{ChatModeCatalog.Name(mode)}」默认工具集升级到 v{ChatModeCatalog.DefaultToolsVersion}：补入 {added} 个（现共 {saved.Count} 个）",
            "notice");
    }

    /// <summary>把工具清单写进指定模式的槽位(持久化时统一走这里).</summary>
    private void SaveModeTools(ChatMode mode, IEnumerable<string> tools)
    {
        _storageService.ToolModel.EnabledToolsByMode[mode.ToString()] = tools.ToList();
    }

    /// <summary>当前界面勾选存进当前模式的槽位(切模式前调用,避免覆盖).</summary>
    private void SaveCurrentModeTools()
    {
        if (ToolCategories.Count == 0) return;

        var enabled = ToolCategories
            .SelectMany(c => c.Tools)
            .Where(t => t.IsEnabled)
            .Select(t => t.Name)
            .ToList();

        SaveModeTools(ChatMode, enabled);
        _storageService.ToolModel.LastEnabledTools = enabled;
    }

    /// <summary>把指定模式的工具清单加载到界面,并同步给 Agent 白名单.</summary>
    private void LoadModeTools(ChatMode mode)
    {
        if (ToolCategories.Count == 0) return;

        var (saved, _) = ResolveSavedTools(mode);
        // ★ 首次使用该模式 / 默认集升级后的老配置:补齐一次,之后尊重用户勾选.
        ApplyModeDefaultsOnce(mode, saved);

        // 批量改勾选期间抑制逐项落盘(末尾统一保存一次)
        var prevInitializing = _isInitializing;
        _isInitializing = true;
        try
        {
            foreach (var tool in ToolCategories.SelectMany(c => c.Tools))
                tool.IsEnabled = tool.IsLocked || saved.Contains(tool.Name);

            foreach (var cat in ToolCategories) cat.UpdateStatus();
        }
        finally
        {
            _isInitializing = prevInitializing;
        }

        UpdateStatistics();
        SyncEnabledToolsToContext();
        SaveToolConfiguration();
    }

    /// <summary>
    /// 切换工作模式:持久化 → 载入该模式工具集 → 重建 Agent(SOP / 白名单 / 技能过滤).
    ///
    /// <para>★ 2026-11-15:**切模式不新建会话**.旧实现末尾 <c>NewSession()</c> 会往会话列表
    /// 插一条"新会话 …"并清空当前对话,用户视角就是"换个模式聊天记录凭空没了".
    /// <c>RebuildAgent</c> 本来就会以 <c>CurrentSessionId</c> 走
    /// <c>RestoreSessionAsync</c>(Import 记忆 + LoadHistory 历史)把当前会话恢复到新 Agent,
    /// 所以这里既不需要也不应该重置.切掉的只是 Instructions:SOP 每轮随请求下发,不落历史,
    /// 重建后整体替换,旧 SOP 不会残留在上下文里.</para>
    /// </summary>
    private void SwitchChatMode(ChatMode next)
    {
        if (next == ChatMode) return;

        // 旧模式的勾选先存进旧槽位,否则会被新模式的保存覆盖
        SaveCurrentModeTools();

        ChatMode = next;
        _storageService.ToolModel.ChatMode = next;
        _storageService.SaveToolConfig();

        var name = ChatModeCatalog.Name(next);
        LogService.Instance.AddLog("ChatPanel",
            $"工作模式切换为「{name}」（保留当前会话 {CurrentSessionId}）", "step");

        LoadModeTools(next);

        // ★ SwitchSession 写入的 _pendingSessionRestore 只有 RebuildAgent 会清;
        //   若它残留着上一次切换过的 sessionId,重建会优先恢复那个旧会话而不是当前会话.
        //   切模式的语义是"留在当前会话",所以先清掉挂起值.
        _pendingSessionRestore = null;

        // 提示等会话恢复完成后再发:RestoreSessionAsync 会 Clear/重填 Messages,
        // 直接 Add 会被历史重建冲掉.工厂未就绪时不会触发重建,就地显示.
        _pendingModeSwitchNotice = ModeSwitchMessage(next);
        if (_agentFactory.IsInitialized)
            RebuildAgent($"模式切换为「{name}」");
        else
        {
            AddSystemMessage(_pendingModeSwitchNotice!);
            _pendingModeSwitchNotice = null;
        }
    }

    private static string ModeSwitchMessage(ChatMode mode) => mode switch
    {
        ChatMode.Chat => "已切换到【聊天模式】：通用对话 SOP 已生效，已加载基础工具（文件 / 浏览器 / 本地脚本）；当前会话与历史保留，可继续接着聊。",
        ChatMode.Control => "已切换到【自控模式】：自动化控制 SOP 已生效，仅放行电气/自控类技能与 shell/文件工具；当前会话与历史保留，可继续接着聊。",
        _ => "已切换到【测试模式】：测试 SOP 与测试工具集（执行编排 / 资源选择 / 资产生成）已生效；当前会话与历史保留，可继续接着聊。"
    };

    private async Task InitializeTools()
    {
        _isInitializing = true; // 开启保护

        try
        {
            IsSkillsEnabled = _storageService.ToolModel.IsSkillsEnabled;

            IsMcpEnabled = _storageService.ToolModel.IsMcpEnabled;

            IsA2AEnabled = _storageService.ToolModel.IsA2AEnabled;

            // ★ 2026-11-04:委派开关 + 可派 Agent 清单(每次打开面板都重扫定义,
            //   用户刚往 Templates/AgentTemplates 丢了个 md 也应该立刻看到,不用重启).
            IsSubAgentEnabled = _storageService.ToolModel.IsSubAgentEnabled;
            RefreshSubAgentOptions();

            var rawTools = new List<(string Cat, ToolOption Tool)>();

            // 1. 内置工具
            // ★ 2026-10-20:只列 ChatAgent 真正注册进 _alltools 的内置工具
            //   (真源 = AgentFactoryTools.GetBuiltinTools,与 AgentFactory.CreateChatAgent
            //   用的是同一个方法).防止"UI 有勾选框,Agent 永远不注册"的假工具 ——
            //   用户勾了不生效,反过来怀疑产品坏了(线上复现:勾了截图工具没反应).
            var registeredBuiltin = AgentFactoryTools.GetBuiltinTools()
                .Select(t => t.Name)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            rawTools.AddRange(ReflectTools(typeof(BuiltinTools), "系统内置")
                .Where(x => registeredBuiltin.Contains(x.Tool.Name)));

            // 1.1 ★ 2026-11-14:联网搜索 / 读网页.
            //   面板是按**类型**反射 [Description] 方法枚举的,而这两个工具住在独立的
            //   WebTools 类里(不塞进 BuiltinTools:联网属于独立能力域).
            //   只加进 GetBuiltinTools() 而不加这一行 ⇒ Agent 有工具,面板没有勾选框,
            //   用户视角就是"说好的联网搜索在哪".
            rawTools.AddRange(ReflectTools(typeof(WebTools), "联网")
                .Where(x => registeredBuiltin.Contains(x.Tool.Name)));

            // 1.2 ★ 2026-11-14:GitHub 榜单(star 总量 / 新晋热门).同样是独立类,
            //   面板按类型反射——不列这一行就是"注册了但没有勾选框".
            rawTools.AddRange(ReflectTools(typeof(GitHubTools), "GitHub")
                .Where(x => registeredBuiltin.Contains(x.Tool.Name)));

            // 1.3 ★ 2026-11-28：服务端知识库 HTTP 直连四件。独立类 + 蛇形方法名，
            //   不加这行＝工具已注册但面板没有勾选框，用户以为"直连没做"。
            rawTools.AddRange(ReflectTools(typeof(KbHttpTools), "HTTP知识库")
                .Where(x => registeredBuiltin.Contains(x.Tool.Name)));

            // 桥接工具:按"AgentFactory 真正注册的名单"过滤(真源 =
            // AgentFactoryTools.GetOrchestrationTools),防止面板列出永不生效的工具.
            if (_bridge != null)
            {
                var registeredOrchTools = AgentFactoryTools
                    .GetOrchestrationTools(new ChatAgentOrchestrationTools(_bridge))
                    .Select(t => t.Name)
                    .ToHashSet(StringComparer.OrdinalIgnoreCase);
                rawTools.AddRange(ReflectTools(typeof(ChatAgentOrchestrationTools), "桥接工具")
                    .Where(x => registeredOrchTools.Contains(x.Tool.Name)));
            }

            // 1.5 安全扫描(2026-11-05):SecurityModule 绑定实例后才列出,
            //   且只列真正注册进 _alltools 的那 8 个 —— 否则又是"勾了不生效".
            if (Tools.Services.SecurityToolsRegistry.Logic != null)
            {
                rawTools.AddRange(ReflectTools(typeof(Tools.Services.SecurityScanTools), "安全扫描")
                    .Where(x => registeredBuiltin.Contains(x.Tool.Name)));
            }

            // 2. 生成工具
            rawTools.AddRange(ReflectTools(typeof(TestDocSelectTools), "资源选择"));

            rawTools.AddRange(ReflectTools(typeof(GenerationTools), "生成工具"));

            // 3. 主机运维：**面板里不再列 HostDevTools**（2026-11-19）。
            //   它的三个方法里两个是假实现（DeployToHost/CleanupHost 只回一句"已启动"），
            //   另一个 GetHostList 与真实的 RemoteHostList 重复；三者都不在默认集/路由组，
            //   勾了也永远拿不到。真能力在 RemoteHostTools（RemoteHostList/Exec/Copy/Add）。

            // ★ 2026-10-20 移除:PlaywrightTools / SecurityScanTools 两类不得出现在面板里 ——
            //   ChatAgent 的 _alltools 从不含它们(Playwright 依赖"当前打开的页面",
            //   chat 场景没有 page 实例;SecurityScanTools 整组注册被注释).UI 列出
            //   等于诱导用户勾永不生效的工具(线上复现:用户勾"页面截图"SmartScreenshot,
            //   agent 仍然没有截图能力).聊天场景的浏览器能力请用"系统内置"分类里的
            //   Browser* 系列(无头浏览器,默认已启用).

            // 4. sos工具
            rawTools.AddRange(ReflectTools(typeof(SosTools), "SOS工具"));

            // 5. 企业微信工具
            rawTools.AddRange(ReflectTools(typeof(WeComTools), "企业微信"));

            // 8. 会话工作记忆工具(memory.md)
            rawTools.AddRange(ReflectTools(typeof(WorkingMemoryTools), "工作记忆"));

            // 9. 待办工具(多步任务进度锚点:整表覆盖 + 三态)
            rawTools.AddRange(ReflectTools(typeof(TodoTools), "待办"));

            // 10. 计划模式工具(先出方案再动手;ExitPlanMode 走审批)
            rawTools.AddRange(ReflectTools(typeof(PlanTools), "计划"));

            // 11. 目标工具(轮次预算:防无界自循环)
            rawTools.AddRange(ReflectTools(typeof(GoalTools), "目标"));

            // 12. 向用户提问(user-questions 通道:缺关键信息就问,不瞎猜)
            rawTools.AddRange(ReflectTools(typeof(InteractionTools), "用户提问"));


            // 定义核心白名单:这些工具关系到 Agent 的自省能力和基础文件操作,禁止关闭
            var coreTools = new[] {
                nameof(BuiltinTools.GetActiveToolsList),
                nameof(BuiltinTools.ReadFile),
                nameof(BuiltinTools.CreateFile),
                // ★ 2026-12-08（A1）：改已有文件的定点替换。与 CreateFile 同为核心文件操作 ——
                //   没有它时模型只能整文件覆盖（输出预算被吃满、容易截断、还会改坏不相关段落）。
                nameof(BuiltinTools.EditFile),
                nameof(BuiltinTools.ListDirectory),
                // ★ 2026-11-15:只回统计的盘点工具.锁进核心不是因为它"基础",
                //   而是因为**没有它模型就会退回逐目录扫 + 写 python 遍历**(实测 24 次请求 / 31.8 万 token).
                //   一个 schema 换掉一类退化路径,划算.
                nameof(BuiltinTools.SummarizeTree),
                // ★★★ 2026-11-17:ripgrep 搜索锁进核心 —— "不用勾选".
                //   它此前只在默认集里(users 的历史勾选清单没它 ⇒ 面板见不到 ⇒ 模型搜文件只能
                //   run_shell 全盘递归).核心锁定 = 任何模式,任何配置下都开箱可用.
                //   注意:它住在 Agent.Tools.SearchTools(不是 BuiltinTools),所以写名字面量.
                "SearchFiles",
                // ★★★ 2026-11-17:运行日志的发现入口也锁进核心 —— 与 SearchFiles 同一个理由:
                //   "自省能力"不该依赖用户的勾选状态.出事那一轮它不在,模型只能回
                //   "我看不到日志",或者去 run_shell 里翻(bin 在工作区外,还得审批).
                nameof(BuiltinTools.ListLogs),
                // ★★★ 2026-11-17:死信读取入口也锁进核心 —— 与 ListLogs 同源的自省能力:
                //   "上一轮那条失败到底用的什么参数"必须能查回来,不能指望模型凭记忆重写.
                nameof(BuiltinTools.ListDeadLetters),
                // ★ 2026-11-18:长任务状态账锁进核心 —— "做到第几步"不该取决于用户勾选状态.
                "TaskBegin", "TaskUpdate", "TaskList",
                // ★ 2026-11-18:窗口轮换的读取入口.与 ListLogs 同源的自省能力.
                "ListContextNotes", "ReadContextNote", "SearchContextNotes",
                // 本地执行(python / node / 命令行):chat 跑脚本的基础能力,开箱即用.
                // 安全边界仍在"每次执行前的人工审批"(ApprovalRequiredAIFunction).
                nameof(BuiltinTools.RunScript),
                nameof(BuiltinTools.RunShellCommand),
                // 工作记忆工具随会话常驻,锁定为始终启用
                nameof(WorkingMemoryTools.ReadWorkingMemory),
                nameof(WorkingMemoryTools.AppendWorkingMemory),
                nameof(WorkingMemoryTools.UpdateWorkingMemory)
            };

            // ★ 2026-11-01 / 2026-11-15:默认清单按工作模式取(ChatModeCatalog)——
            //   聊天=基础工具,测试=基础+桥接+资源选择+生成,自控=shell/文件/技能.
            //   启动期与切模式共用同一个"一次性默认集迁移",避免两处口径漂移
            //   (只在切模式修 = 直接以测试模式冷启动仍然拿不到生成工具).
            var (savedTools, _) = ResolveSavedTools(ChatMode);
            ApplyModeDefaultsOnce(ChatMode, savedTools);

            // 转换为分类结构
            var grouped = rawTools.GroupBy(x => x.Cat);
            foreach (var group in grouped)
            {
                var catVm = new ToolCategoryModel { CategoryName = group.Key };
                foreach (var item in group)
                {

                    // 核心工具(不可取消勾选)→ 强制启用;其余按该模式的清单恢复勾选.
                    // 清单只包含当前模式该有的工具(见 ChatModeCatalog),换模式不会串味.
                    if (coreTools.Contains(item.Tool.Name))
                    {
                        item.Tool.IsEnabled = true;
                        item.Tool.IsLocked = true;
                    }
                    else
                    {
                        item.Tool.IsEnabled = savedTools.Contains(item.Tool.Name);
                    }
                    // 订阅子项变化以更新分类的“全选/半选”状态
                    item.Tool.PropertyChanged += (s, e) =>
                    {
                        if (e.PropertyName == nameof(ToolOption.IsEnabled))
                        {
                            catVm.UpdateStatus();

                            UpdateStatistics();   // 更新全局状态和计数
                            SaveToolConfiguration(); // <--- 必须增加持久化调用
                        }
                    };
                    catVm.Tools.Add(item.Tool);
                }
                catVm.UpdateStatus(); // 初始化分类 CheckBox 状态
                ToolCategories.Add(catVm);
            }
            UpdateStatistics(); // 初始统计

            // ★ 工具列表加载完就立刻把白名单同步给 Agent 侧(含被锁定的核心工具).
            //   否则冷启动时 _appContext.EnabledTools 为空 → 带审批的本地执行工具
            //   (CreateFile / RunShellCommand / RunScript)根本不会出现在模型工具箱里.
            SyncEnabledToolsToContext();
        }
        finally
        {
            _isInitializing = false; // 初始化结束,之后的变更将视为手动操作
        }
    }

    private void SaveToolConfiguration()
    {
        // 初始化 / 模式切换的批量勾选更新期间不逐个落盘(调用方末尾会统一保存一次)
        if (_isInitializing) return;

        // 1. 收集所有当前选中的工具名称
        var enabledToolNames = ToolCategories
            .SelectMany(c => c.Tools)
            .Where(t => t.IsEnabled)
            .Select(t => t.Name)
            .ToList();

        // 2. 更新到 Storage 模型
        _storageService.ToolModel.LastEnabledTools = enabledToolNames;
        // ★ 2026-11-01:同时写进当前模式的槽位——每个模式各记各的勾选,互不覆盖
        SaveModeTools(ChatMode, enabledToolNames);
        _storageService.ToolModel.IsSkillsEnabled = IsSkillsEnabled;
        _storageService.ToolModel.IsMcpEnabled = IsMcpEnabled;
        _storageService.ToolModel.IsA2AEnabled = IsA2AEnabled;
        // ★ 2026-11-04:委派总闸 + 停用的子 Agent key 一起存(瞬态视图重建不能把选择丢了)
        ApplySubAgentSelection();

        // 2b. ★ 同步到运行期上下文(Agent 的 filterTools 真源)——
        //     否则"界面上勾了,Agent 却拿不到".
        _appContext.EnabledTools = enabledToolNames;

        // 3. ToolModel 是独立文件(toolconfig.json),配置模型里没有它;
        //    这里必须走 SaveToolConfig,否则勾选工具时把开关状态一起丢了.
        _storageService.SaveToolConfig();
    }

    /// <summary>
    /// 把 UI 上"当前勾选 / 核心锁定"的工具名同步进 <see cref="IStudioInterface.EnabledTools"/>,
    /// 它就是 <c>CreateChatAgent(filterTools:)</c> 的唯一真源.
    ///
    /// 修复的缺陷:旧实现只在"重建"按钮的点击回调里写这个字段,所以
    /// ① 冷启动时它是空列表 → 连 CreateFile / RunShellCommand / RunScript(都带审批)
    ///    都进不了 Agent 工具箱;② 界面上已锁定的核心工具与 Agent 实际能用的工具长期不一致.
    /// 注意:ToolCategories 为空(尚未加载完)时不要写,避免把白名单清空.
    /// </summary>
    private void SyncEnabledToolsToContext()
    {
        if (ToolCategories.Count == 0) return;

        var enabled = ToolCategories
            .SelectMany(c => c.Tools)
            .Where(t => t.IsEnabled)
            .Select(t => t.Name)
            .ToList();

        if (enabled.Count == 0) return;

        _appContext.EnabledTools = enabled;
    }

    /// <summary>
    /// ★ 2026-11-04:重扫子 Agent 定义并刷新工具面板里的勾选清单.
    /// 定义是磁盘上的 md,用户随时可能新增/改,所以每次打开面板都重建一次清单;
    /// <c>AgentRegistry</c> 内部按内容指纹缓存,重复调用不会重复解析文件.
    /// 勾选状态的真源是配置里那份 <c>SubAgentsDisabled</c>(不是内存),因此面板重建不会丢选择.
    /// </summary>
    private void RefreshSubAgentOptions()
    {
        var disabled = _storageService.ToolModel.SubAgentsDisabled ?? new List<string>();
        SubAgentOptions.Clear();
        foreach (var d in _subAgentRegistry.Agents)
        {
            var opt = SubAgentOption.From(d, disabled);
            opt.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName == nameof(SubAgentOption.IsEnabled)) SaveSubAgentSelection();
            };
            SubAgentOptions.Add(opt);
        }
    }

    /// <summary>
    /// 勾选/总闸一变就立刻落盘 —— 与工具勾选同一条路.
    /// 只等面板关闭再存的话,中途重开面板会看到选择被吞掉(瞬态视图重建同理).
    /// </summary>
    private void SaveSubAgentSelection()
    {
        if (_isInitializing) return;
        ApplySubAgentSelection();
        _storageService.SaveToolConfig();
    }

    /// <summary>
    /// 把界面上的委派选择写进 <c>ToolModel</c>(调用方负责 <c>SaveToolConfig</c>).
    /// 记的是"停用名单"而不是"启用名单":新增一个 Agent 定义默认就能派,
    /// 用户不需要为一个新角色再回来勾一次.
    /// </summary>
    private void ApplySubAgentSelection()
    {
        _storageService.ToolModel.IsSubAgentEnabled = IsSubAgentEnabled;
        _storageService.ToolModel.SubAgentsDisabled = SubAgentOptions
            .Where(o => !o.IsEnabled)
            .Select(o => o.Key)
            .ToList();
    }

    /// <summary>委派选择的当前签名(总闸 + 被停用的 key).与建 Agent 时那份不一致就说明需要重建.</summary>
    private string SubAgentSelectionSignature()
        => $"{IsSubAgentEnabled}|{string.Join(",", SubAgentOptions.Where(o => !o.IsEnabled).Select(o => o.Key).OrderBy(k => k, StringComparer.Ordinal))}";

    /// <summary>
    /// ★ 2026-10-20:当前 agent 的工具白名单是否与 UI 勾选(<see cref="IStudioInterface.EnabledTools"/>)脱节.
    /// 合法白名单至少含 core 锁定工具(UI 上不可取消勾选)→ 永不为空;
    /// 空列表 / null 只可能是"UI 尚未同步",同样判定为脱节并按需重建.
    /// </summary>
    private bool AgentToolsOutOfSync()
    {
        if (_chatAgent == null) return true;
        var current = _appContext.EnabledTools;
        if (_agentBuiltWithFilter == null) return true;
        if (current == null || current.Count == 0) return true;
        // ★ 2026-11-04:委派开关/勾选不改工具白名单(ListSubAgents 与 RunSubAgent 由全局开关挂),
        //   只比工具名会漏掉"用户刚把委派关掉"这种变化,所以这里一并比对.
        if (_agentBuiltWithSubAgent != SubAgentSelectionSignature()) return true;
        // ★ 2026-11-29:MCP 总闸变化不改工具白名单(IsMcpEnabled 不在 filterTools 里),
        //   不比对就出现"勾了 MCP → 关面板/发消息都不重建 → Agent 仍拿不到 MCP 工具".
        if (_agentBuiltWithMcp != IsMcpEnabled) return true;
        return !_agentBuiltWithFilter.OrderBy(x => x, StringComparer.Ordinal)
            .SequenceEqual(current.OrderBy(x => x, StringComparer.Ordinal), StringComparer.Ordinal);
    }

    /// <summary>
    /// ★ 2026-10-20:工具勾选变化后的条件重建.仅"空闲 + 白名单确有变化"时重建 ——
    /// 每次 RebuildAgent 都会 RestoreSessionAsync 重载会话历史,无谓重建会打断用户.
    /// 发送中不重建(避免与在跑的任务互相干扰),由发送前的 AgentToolsOutOfSync 兜底.
    /// </summary>
    private void TryRebuildForToolChange(string reason)
    {
        if (IsSending) return;                 // 不打断在跑的任务(发送前兜底自愈)
        if (!_agentFactory.IsInitialized) return;
        if (!AgentToolsOutOfSync()) return;    // 没变化不重建
        LogService.Instance.AddLog("ChatPanel", $"{reason}：检测到工具勾选变化，重建 Agent...", "alert");
        RebuildAgent(reason);
    }

    // 通过反射从指定类型中提取标记了 [Description] 的工具
    private IEnumerable<(string Cat, ToolOption Tool)> ReflectTools(Type type, string category)
    {
        // 1. 获取该类型中所有的公共方法(包括静态和实例方法)
        var methods = type.GetMethods(BindingFlags.Public | BindingFlags.Static | BindingFlags.Instance);

        foreach (var method in methods)
        {
            // 2. 检查方法是否带有 [Description] 特性
            var descAttr = method.GetCustomAttribute<DescriptionAttribute>();

            // 3. 如果没有 Description,说明不是提供给 AI 的工具,跳过
            if (descAttr == null) continue;

            // 4. 过滤掉一些系统自动生成的属性访问器方法 (getter/setter)
            if (method.Name.StartsWith("get_") || method.Name.StartsWith("set_")) continue;

            // 5. 构造 ToolOption 对象
            var tool = new ToolOption
            {
                Name = method.Name,        // 供 Agent 内部调用的函数名
                DisplayName = method.Name, // UI 显示的名称(也可以正则处理成更易读的格式)
                Description = descAttr.Description, // AI 工具描述
                IsEnabled = false           // 默认开启
            };

            // 6. 返回元组
            yield return (category, tool);
        }
    }

    // ── 构建/重建 Agent
    // ★ 2026-10-16:重建进行中标记 + 合并标记.会话恢复(ImportSessionAsync/
    //   LoadHistoryAsync)是异步的,MCP 批量启动会连发多条工具变更事件;
    //   两个 RebuildAgent 交叉执行会竞争 Messages 集合(Clear 与 Add 交错).
    private bool _rebuildingAgent;
    private bool _rebuildPending;

    // ★ 2026-10-20:"当前 agent 是用哪份工具白名单构建的"快照.
    //   UI 勾选(_appContext.EnabledTools)与 agent 实际工具集脱节有三条路径:
    //   ① 启动竞态(首次 RebuildAgent 早于 InitializeTools —— 已修,这里兜底);
    //   ② 用户勾选/取消工具后没点"重建"按钮(弹窗关闭重建 + 发送前重建双保险);
    //   ③ 外部直接改 Toolconfig.json.
    //   脱节的后果(线上复现):agent 工具箱里没有 BrowserScreenshot,模型只能拿
    //   run_shell 自己调 Edge 无头 + mspaint,产品工具一次都没被调用.
    private List<string>? _agentBuiltWithFilter;

    /// <summary>★ 2026-11-04:建这个 Agent 时的委派选择签名(总闸 + 停用名单),与白名单快照同一用途.</summary>
    private string? _agentBuiltWithSubAgent;

    /// <summary>★ 2026-11-29:建这个 Agent 时的 MCP 总闸快照。</summary>
    private bool _agentBuiltWithMcp;

    /// <summary>
    /// ★★★ 2026-11-17:界面上当前**显示的是哪个会话**的历史.
    /// <para>用途:<see cref="RebuildAgent"/>(工具勾选 / 切模型)会走 <see cref="RestoreSessionAsync"/>,
    /// 旧实现无条件 Clear + 重填历史 ⇒ 同一段对话被重画一遍,实时内联的工具调用会变成
    /// 一排独立"🔧 调用了工具"气泡,用户以为凭空多出东西.同一会话就没必要重画.</para>
    /// <para>判据用"已渲染的会话 id"而不是"是不是重建":切会话,清空,删会话都会让
    /// <c>Messages</c> 变空或换 id,这两种情况下这里的值自然对不上,照旧重画.</para>
    /// </summary>
    private string? _renderedSessionId;

    private async void RebuildAgent(string reason = "")
    {
        // ★★★ 2026-11-29(P1-11)：运行中**不替换实例**，只登记 pending，等本轮结束补做。
        //   旧实现运行中重建会直接换 _chatAgent 字段（只推迟释放旧实例，不推迟替换），
        //   旧 run 结束时读的是新的 _chatAgent 做 Export/落盘 ⇒ 保存空状态或新实例状态，
        //   旧会话历史丢失/串写。这里前置拦下；IsSending 转 false 时补重建。
        if (IsSending)
        {
            _rebuildPendingOnIdle = true;
            LogService.Instance.AddLog("ChatPanel",
                $"运行中收到重建请求（{reason}），已排队等本轮结束补做。", "step");
            return;
        }

        // ★ 2026-10-19:工厂未就绪时先尝试自愈初始化.InitializeAsync 失败后
        //   IsInitialized 保持 false(旧实现 finally 伪装就绪 → BuiltinTools.Init
        //   未执行 → GetActiveToolsList NRE),每次触发重建(切模型 / 工具集变化 /
        //   保存配置 / 启动就绪事件)都是一次重试机会.
        if (!_agentFactory.IsInitialized)
        {
            try
            {
                await _agentFactory.InitializeAsync();
            }
            catch (Exception ex)
            {
                LogService.Instance.AddLog("ChatPanel", $"Agent 初始化失败: {ex.Message}", "error");
                return;
            }

            if (!_agentFactory.IsInitialized) return;
        }

        // 已有重建在进行:合并为一次后续重建,不并发
        if (_rebuildingAgent)
        {
            _rebuildPending = true;
            return;
        }
        _rebuildingAgent = true;

        try
        {
            // ★ 2026-10-23:SOP 提示词按模式取——自控 control.md / 测试 role.md / 聊天 chat.md.
            //   Instructions 每轮随请求发送,不落历史,切模式重建即整体替换,旧 SOP 不会残留上下文.
            var rolePrompt = _promptService.GetPrompt(ChatMode.PromptKey());

            // ★ 工具白名单对齐(2026-10-17):CreateChatAgent 的 filterTools 直接取自
            //   _appContext.EnabledTools.旧实现只在用户点"重建"按钮时才写这个字段,
            //   于是"首次启动 / 重启后"它是空列表 → AgentFactory 里
            //   `_alltools.Where(t => filterTools.Contains(t.Name))` 一条都匹配不上,
            //   带审批的本地执行工具(RunShellCommand / RunScript / CreateFile / WriteJsonFile)
            //   根本没进模型工具箱 —— 从用户视角就是"让它跑脚本它不跑 / 审批从来没弹过".
            //   这里在每次重建前兜底同步一次,保证 UI 勾选状态与 Agent 实际工具集一致.
            SyncEnabledToolsToContext();

            // ★ 2026-10-23 / 2026-11-01:工具白名单完全来自"该模式保存的勾选"
            //   (InitializeTools / LoadModeTools 已按模式加载并同步到 _appContext).
            //   这里不再硬编码自控模式名单——旧实现会在重建时把界面勾选顶掉,
            //   造成"面板显示一套,Agent 实际另一套".
            // ★ 自控模式强制开启技能(2026-10-23 工具面审计):ToolModel.IsSkillsEnabled 默认 false,
            //   首次启动/未勾选时 load_skill 三件套不在工具集里——而自控模式的主用途就是驱动
            //   electrical-schematic-gen 等技能,没有技能工具 AI 只能裸 ReadFile + shell,
            //   正是"反复读文档"死循环的土壤.自控 = 技能必开.
            var skillsEnabled = ChatMode == ChatMode.Control ? true : IsSkillsEnabled;

            // ★ 工作记忆(memory.md):把"当前会话 id"的读取以委托形式交给 Agent,
            //   使 Agent 内部的 WorkingMemoryTools / WorkingMemoryContextProvider 始终
            //   能读到最新会话(切会话不需要重建 Agent 也能对上).
            // ★ 2026-11-21：实例改由 IHostedAgentService 统一持有（登记表）。
            //   旧实现 `_chatAgent = _agentFactory.CreateChatAgent(...)` 直接覆盖字段 ——
            //   被顶掉的那个 AgentService 既不在任何清单里、也没人 DisposeAsync，
            //   切一次模型就漏一个（AgentService 是 IAsyncDisposable，GC 收不到它内部持有的客户端）。
            //   现在走 Replace：先摘出并释放旧的，再建新的；流式输出中只摘出、延后释放。
            _chatAgent = CreatePanelAgent(rolePrompt, skillsEnabled);

            // Agent 换新后允许再告警一次(上一次的"未就绪"已经过期)
            _completeNoAgentWarned = false;

            // 记录本次构建所用的白名单快照,供发送前比对(AgentToolsOutOfSync)
            _agentBuiltWithFilter = _appContext.EnabledTools?.ToList();
            // 委派选择同样要入快照:只改"子 Agent"开关/勾选时白名单一个字没变,
            // 不比对就永远不重建 → 用户视角是"关了开关主 Agent 还在派活".
            _agentBuiltWithSubAgent = SubAgentSelectionSignature();
            // ★ 2026-11-29:MCP 总闸同样入快照,勾选后关面板/发送前都能检测到变化.
            _agentBuiltWithMcp = IsMcpEnabled;

            // ── 关键:优先恢复"挂起的会话",其次回退到 CurrentSessionId
            // _pendingSessionRestore 由 SwitchSession 写入
            var sessionToRestore = _pendingSessionRestore ?? CurrentSessionId;
            _pendingSessionRestore = null;

            if (!string.IsNullOrEmpty(sessionToRestore))
            {
                if (_allSessions.Any(s => s.SessionId == sessionToRestore))
                    await RestoreSessionAsync(sessionToRestore, reason);
                else
                    LogService.Instance.AddLog("ChatPanel", $"{reason} 加载会话成功（新会话）", "notice");
            }

            LogService.Instance.AddLog("ChatPanel", $"{reason}，创建 Agent 成功", "notice");

        }
        catch (Exception ex)
        {
            LogService.Instance.AddLog("ChatPanel", $"{reason} 创建 Agent 失败: {ex.Message}", "error");
        }
        finally
        {
            _rebuildingAgent = false;

            // ★ 2026-11-15:模式切换提示在会话恢复完成后才发.
            //   RestoreSessionAsync 会 Clear/重填 Messages,重建前 Add 的提示会被冲掉;
            //   放在 finally 里也保证恢复失败时用户仍能看到"已切到哪个模式".
            if (_pendingModeSwitchNotice is { } modeNotice)
            {
                _pendingModeSwitchNotice = null;
                try { AddSystemMessage(modeNotice); }
                catch (Exception ex)
                {
                    LogService.Instance.AddLog("ChatPanel", $"模式切换提示显示失败: {ex.Message}", "warning");
                }
            }

            if (_rebuildPending)
            {
                _rebuildPending = false;
                RebuildAgent($"{reason}（合并重建）");
            }
        }
    }

    /// <summary>
    /// 创建（或替换）面板持有的 Agent 实例（2026-11-21）。
    ///
    /// <para>参数口径与旧实现逐字一致 —— 这里只是把"谁持有/谁释放"从字段搬到登记表，
    /// 不改提示词、不改工具过滤、不改审批透传。</para>
    ///
    /// <para><b>为什么 rebuild 要用 Replace 而不是 GetOrCreate</b>：切模型/切工具/切模式的
    /// 语义是"换一个"，GetOrCreate 会把旧实例原样还回来，用户看到"切了没生效"。</para>
    /// </summary>
    private IAgentService CreatePanelAgent(string rolePrompt, bool skillsEnabled)
    {
        IAgentService Build() => _agentFactory.CreateChatAgent(
            "ChatAgent", rolePrompt, skillsEnabled, IsMcpEnabled,
            _appContext.EnabledTools, () => CurrentSessionId,
            // ★ 2026-10-20:"绕过审批"时在中间件层全量自动批准(不产生审批请求)
            autoApproveAllTools: SelectedApproval?.ApprovalMode == ToolApprovalMode.Auto,
            // ★ 2026-10-23:工作模式透传——AgentFactory 据此过滤文件型/动态技能,
            //   切 SOP 提示词类型与身份提示词(见 CreateChatAgent 内三处过滤)
            chatMode: ChatMode);

        if (_hostedAgents == null) return Build();   // 未注册宿主：退回旧行为

        // 流式输出中不立刻释放旧实例（在途请求还引用着它），交给登记表稍后补释放
        return _hostedAgents.Replace(PanelAgentKey, Build, releaseOld: !IsSending);
    }

    /// <summary>
    /// 回退到这条提问**之前**（2026-12-02，<c>RewindToMessage</c> 的桌面入口）。
    ///
    /// <para><b>桌面端与控制的区别</b>：控制台走 <c>SessionRewind</c>（会话树 + 历史库两套账）；
    /// 桌面聊天不写会话树（<c>AgentSessionLog</c> 只写正文），所以这里只有一套账 ——
    /// 模型历史库。<c>TruncateAfterAsync</c> 会连镜像与压缩记忆一起清
    /// （不清的话"回退"在下一轮就被它们复活）。</para>
    ///
    /// <para><b>为什么切点是这条消息的时间</b>：用户气泡的时间就是那一轮 user 消息落库的时间，
    /// 按它截断 ⇒ 保留的是"这条之前"的完整前缀，不会切在 tool_call 与结果之间。</para>
    ///
    /// <para><b>为什么删不掉就什么都不做</b>：刚发出还没落库的消息没有历史行，
    /// 此时清 UI 只会让界面与模型历史错位（用户以为删了，模型还记着）。</para>
    /// </summary>
    private async Task RewindToMessageAsync(ChatItem? item)
    {
        if (item is null || item.Role != "User") return;

        if (IsSending)
        {
            AddSystemMessage("回答中不能回退，请等本轮结束或点停止。");
            return;
        }

        var agent = _chatAgent;
        if (agent is null)
        {
            AddSystemMessage("Agent 还没就绪，稍等一会儿再试。");
            return;
        }

        int index = Messages.IndexOf(item);
        if (index < 0) return;

        var content = item.Content ?? "";
        int removed = 0;

        try
        {
            // 这条提问及其之后的全部行都会被删（ts > boundary）
            removed = await agent.TruncateHistoryAfterAsync(new DateTimeOffset(item.Time));
        }
        catch (Exception ex)
        {
            AddSystemMessage($"回退失败：{DescribeServiceError(ex)}（会话未改动）");
            return;
        }

        if (removed <= 0)
        {
            AddSystemMessage("这条提问还没有落进模型历史（可能刚发出），无法回退；"
                             + "要重发请用右键「重新发送」。");
            return;
        }

        for (int i = Messages.Count - 1; i >= index; i--)
            Messages.RemoveAt(i);

        ChatText = content;

        AddSystemMessage($"已回退到这条提问之前（移除 {removed} 条历史）。"
                         + "内容已放回输入框，改完直接发送即可。");
    }

    /// <summary>
    /// ★ 2026-11-14:AgentService 已把插话并入下一次模型请求.
    /// 把最后一条"等待生效"的插话气泡标成已生效(角标文案由 SteerBadgeText 切换),
    /// 并滚到底部让用户看到模型按新指令给出的回应.
    /// </summary>
    private void OnSteerApplied(string text)
    {
        var pending = Messages.LastOrDefault(m => m.IsSteer && !m.SteerApplied);
        if (pending != null) pending.SteerApplied = true;

        LogService.Instance.AddLog("ChatPanel",
            $"插话已生效（模型已收到）：{(text.Length > 40 ? text[..40] + "…" : text)}", "step");
        ScrollToBottomRequested?.Invoke();
    }

    public void AddSystemMessage(string message)
    {
        Application.Current.Dispatcher.Invoke(() =>
        {
            Messages.Add(new ChatItem
            {
                Role = "System",
                Content = message,
                IsStreaming = true,
                Time = DateTime.Now
            });
        });
    }

    /// <summary>
    /// 流式 UI 刷新间隔(2026-11-15 P0):短回复 150ms 保持跟手,长回复降到 600ms.
    /// 预览文本长度本身已被 MarkdownPlainText 限窗口,两者一起把刷新成本从
    /// O(总长度²) 压成"每次刷新有界,次数有界".
    /// </summary>
    private static int StreamingFlushInterval(int chars)
        => chars <= 4_000 ? 150 : chars <= 12_000 ? 300 : 600;

    private async Task<bool> SendStreamingAsync(string text, IReadOnlyList<string> imagePaths, CancellationToken ct)
    {
        _lastSendException = null;
        var aiItem = new ChatItem { Role = "AI", Content = "", IsStreaming = true, IsTyping = true };
        Messages.Add(aiItem);

        var accumulator = new StringBuilder();
        // ★ 2026-10-19:思考过程独立缓冲,与正式回复分开落 ChatItem.Reasoning,
        //   UI 以可折叠面板展示.旧实现把 reasoning 混进 Content,用户无法分开阅读.
        var reasoningAccumulator = new StringBuilder();
        // ★ 2026-11-15(P0):流式期不再让 MarkdownViewer 跟着 Content 变.
        //   · Content 照常更新(数据真源:复制 / 导出 / 落库 / 历史回放);
        //   · StreamingText 是去标记的纯文本预览,用 TextBlock 渲染,长度有上限;
        //   · RenderedMarkdown 只在 finally 里变一次 ⇒ 一轮回复只解析一次 FlowDocument.
        //   刷新间隔按已累积长度自适应:短回复 150ms 保持跟手,长回复降到 600ms,
        //   避免 TextBlock 整段换行测量退化成 O(n²).正文/思考各自独立节流.
        var lastFlush = DateTime.MinValue;
        var lastReasoningFlush = DateTime.MinValue;

        // ★★★ 2026-11-15(真机"回复尾部消失"的根因):流式刷新的**代次闸门**.
        //
        // 症状:模型回答其实完整(库里存着 349 字,结尾是个"?"),气泡却停在半句
        //   (例:"…或者,如果没有现成文档,你想要"就没了),而且**不会自己补回来**.
        //
        // 机理:流式刷新用 `DispatcherPriority.Background` 排队,而 finally 里的收尾用
        //   `Dispatcher.InvokeAsync`(默认 Normal).WPF 调度器是**按优先级**取任务,同优先级才 FIFO ⇒
        //   finally 的"写入完整正文"先执行,随后那些**更早入队,快照更短**的 Background 回调才轮到,
        //   它们把 `Content` 覆盖回旧快照 —— 而 `ChatItem.Content` 的 setter 会联动
        //   `RenderedMarkdown`(排版真源),于是气泡真的被重绘成截断版.
        //   节流间隔 150ms ⇒ 丢掉的正好是最后 0~150ms 的尾部,长度对得上实测现象.
        //
        // 修法:每次排队领一个自增代次,落地时**只允许更大的代次**覆盖;收尾那一笔在写入前
        //   把 `appliedSeq` 顶到最后,此后任何迟到的旧快照都会被拒之门外.
        //   ★ 不能改成"收尾也用 Background 靠 FIFO"——队列里可能还混着 Normal 优先级的 UI 操作,
        //     顺序不归我们掌控;代次是唯一不依赖调度优先级的判据.
        int flushSeq = 0;      // 后台线程自增
        int appliedSeq = 0;    // 仅 UI 线程读写
        int reasonSeq = 0;     // 思考面板独立代次(见下)
        int appliedReasonSeq = 0;
        // ★ 2026-11-14(P0-2):本轮的结构化结局.
        //   AgentService 在正常结束 / 截断 / 审批熔断 / 连续全拒 / 取消时通过 onCompleted 回传;
        //   旧实现把这几种情况拼成中文塞进 accumulator(正文),既污染气泡又没法给按钮.
        AgentRunOutcome? outcome = null;
        AgentNotice? failureNotice = null;
        try
        {
            await _chatAgent.SendStreamingAsync(text, chunk =>
            {
                accumulator.Append(chunk);

                if (DateTime.Now - lastFlush < TimeSpan.FromMilliseconds(StreamingFlushInterval(accumulator.Length))) return;
                lastFlush = DateTime.Now;

                var snapshot = accumulator.ToString();
                var seq = Interlocked.Increment(ref flushSeq);

                Application.Current.Dispatcher.BeginInvoke(DispatcherPriority.Background, () =>
                {
                    // ★ 代次闸门:收尾已经写过更完整的正文,就别用这份旧快照盖回去
                    if (seq <= appliedSeq) return;
                    appliedSeq = seq;

                    // 只要有了内容,就关闭“思考中...”的动画(三个点),显示内容
                    if (aiItem.IsTyping && !string.IsNullOrWhiteSpace(snapshot))
                        aiItem.IsTyping = false;
                    aiItem.Content = snapshot;                                  // 数据真源
                    aiItem.StreamingText = ChatModule.Helpers.MarkdownPlainText.ToReadable(snapshot);  // 轻量预览
                    ScrollToBottomRequested?.Invoke();
                });
            }, SelectedApproval.ApprovalMode, ct, reasonChunk =>
            {
                reasoningAccumulator.Append(reasonChunk);

                if (DateTime.Now - lastReasoningFlush < TimeSpan.FromMilliseconds(150)) return;
                lastReasoningFlush = DateTime.Now;

                var snapshot = reasoningAccumulator.ToString();
                // ★ 思考面板用**独立**代次:与正文共用一个计数会让"思考刷新"把待执行的正文刷新顶掉
                var seq = Interlocked.Increment(ref reasonSeq);

                Application.Current.Dispatcher.BeginInvoke(DispatcherPriority.Background, () =>
                {
                    if (seq <= appliedReasonSeq) return;
                    appliedReasonSeq = seq;

                    aiItem.Reasoning = snapshot;
                    ScrollToBottomRequested?.Invoke();
                });
            }, imagePaths: imagePaths, onCompleted: o => outcome = o);
        }
        catch (Exception ex)
        {
            // ★ 2026-10-19:取消(用户停止/发新请求)不是错误——finally 会打中断标记,
            //   这里别再追加"❌ 服务异常: A task was canceled"造成双重噪音.
            if (ct.IsCancellationRequested)
            {
                LogService.Instance.AddLog("ChatPanel", "流式任务已取消", "notice");
            }
            else
            {
                _lastSendException = ex;
                // ★ 2026-11-14(P0-2):错误不再拼进 accumulator(正文),改走结构化提示条.
                //   正文里混进"❌ 服务异常"会污染复制/导出,也让"这轮到底有没有回答"要靠字符串判断.
                // ★ 2026-10-21:文案仍带上服务端原文——旧实现只写 ex.Message,
                //   对 HTTP 400 只剩 "Service request failed. Status: 400",看不出服务端为什么拒.
                var detail = DescribeServiceError(ex);
                failureNotice = AgentNotice.Error($"本轮请求失败：{detail}", "failure");
                LogService.Instance.AddLog("ChatPanel", $"发生异常：{detail}", "error");
            }
        }
        finally
        {
            // 无论如何都写入完整累积文本(兜底节流窗口内未刷新的尾部),并切回 Markdown 渲染
            var finalText = accumulator.ToString();
            var finalReasoning = reasoningAccumulator.ToString();

            // ★ 2026-10-19:被取消(用户点停止 / 发起新请求)时给气泡打标记.
            // ★ 2026-11-14(P0-2):标记不再进正文——改用 Info 级提示条(带"继续生成"按钮).
            //   优先级:AgentService 回传的结局 > 本轮异常 > 取消.
            var notice = outcome?.Notice
                         ?? failureNotice
                         ?? (ct.IsCancellationRequested ? AgentNotice.Cancelled() : null);
            var stopReason = outcome?.StopReason
                             ?? (notice?.Code == "failure" ? AgentStopReason.Failure
                                 : notice?.Code == "cancelled" ? AgentStopReason.Cancelled
                                 : AgentStopReason.None);

            // ★ 收尾前先领两个**更大**的代次:下面这次落地之后,
            //   任何还在队列里的旧快照(Background 优先级可能排在我们后面)都会被闸门拒掉.
            var finalSeq = Interlocked.Increment(ref flushSeq);
            var finalReasonSeq = Interlocked.Increment(ref reasonSeq);

            // InvokeAsync = 同步等待完成
            await Application.Current.Dispatcher.InvokeAsync(() =>
            {
                appliedSeq = finalSeq;                 // ← 必须在赋 Content 之前顶上去
                appliedReasonSeq = finalReasonSeq;

                ClearApprovalPendingItem();
                aiItem.IsTyping = false;
                aiItem.IsStreaming = false;
                // ★ 2026-10-19:模型只吐思考不给正文时(reasoning 模型偶发),
                //   明确告知,别甩一句"未收到回复"让人以为链路断了.
                // ★ 2026-11-14:有提示条时留空正文——否则"未收到回复"和"已达输出上限"两套说法打架.
                aiItem.Content = !string.IsNullOrEmpty(finalText) ? finalText
                    : notice != null ? ""
                    : !string.IsNullOrEmpty(finalReasoning)
                        ? "（模型仅返回了思考过程，未生成正式回复；思考内容见上方折叠面板）"
                        : "### 未收到回复";
                aiItem.Reasoning = finalReasoning;
                // ★ 2026-11-15(P0):排版真源最后再落一次完整正文.
                //   Content 可能因 SetProperty 去重没变,但节流窗口内的尾部 chunk
                //   还没刷过 —— 显式赋一次,MarkdownViewer 一轮只解析这一次.
                aiItem.RenderedMarkdown = aiItem.Content;
                aiItem.Notice = notice;
                aiItem.StopReason = stopReason;
                ScrollToBottomRequested?.Invoke();
            });

            // ★ 2026-11-14:把本轮结局落到会话日志(旁路事实).
            //   不落的话,会话重开时历史从向量库重建,结论(截断/审批熔断/取消)就没了——
            //   用户看到的是"回复莫名中断,没有任何说明".
            // ★ 2026-11-29(P2-31)：turn/end 已由 AgentService 统一收口，这里不再写第二条。
        }

        // ★ 2026-10-21:返回"这一轮是否真的成功"——上层据此做图片降级重试.
        return _lastSendException == null;
    }

    private async Task<bool> SendNormalAsync(string text, IReadOnlyList<string> imagePaths, CancellationToken ct)
    {
        _lastSendException = null;
        // ★ 2026-11-14(P0-2):非流式路径也走结构化结局;传了 onCompleted ⇒ AgentService 不再把提示拼进正文.
        AgentRunOutcome? outcome = null;
        try
        {
            var reply = await _chatAgent.SendAsync(text, ct, SelectedApproval.ApprovalMode, imagePaths,
                onCompleted: o => outcome = o);
            Messages.Add(new ChatItem
            {
                Role = "AI",
                Content = reply,
                IsTyping = false,
                Notice = outcome?.Notice,
                StopReason = outcome?.StopReason ?? AgentStopReason.None,
            });
            // ★ 2026-11-29(P2-31)：同上，AgentService 统一收口。
            return true;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            _lastSendException = ex;
            var detail = DescribeServiceError(ex);
            Messages.Add(new ChatItem
            {
                Role = "AI",
                Content = "",
                IsTyping = false,
                Notice = AgentNotice.Error($"本轮请求失败：{detail}", "failure"),
                StopReason = AgentStopReason.Failure,
            });
            LogService.Instance.AddLog("ChatPanel", $"发生异常：{detail}", "error");
            return false;
        }
        finally
        {
            ClearApprovalPendingItem();
        }
    }

    /// <summary>
    /// 会话重开时,把日志里记录的结局挂回对应气泡.
    ///
    /// ★ 按**内容前缀**匹配,不按消息序号:<c>LoadHistoryAsync</c> 会丢弃空 AI 消息,
    /// 序号不稳定(本仓已踩过).前缀取 60 字符并做空白归一,两侧同一个 NormalizeHead.
    /// </summary>
    private void RestoreOutcomeNotices()
    {
        try
        {
            if (Messages.Count == 0) return;

            var records = AgentSessionLog.ReadRecent(CurrentSessionId, 8);
            if (records.Count == 0) return;

            int restored = 0;
            foreach (var record in records)
            {
                var head = record.TextHead;
                if (string.IsNullOrWhiteSpace(head)) continue;

                var target = Messages.LastOrDefault(m =>
                    m.Role == "AI" && m.Notice is null && AgentSessionLog.Matches(record, m.Content));
                if (target is null) continue;

                if (!string.IsNullOrWhiteSpace(record.NoticeText) &&
                    Enum.TryParse(record.NoticeLevel, out AgentNoticeLevel level))
                {
                    target.Notice = new AgentNotice
                    {
                        Level = level,
                        Code = record.NoticeCode ?? "restored",
                        Text = record.NoticeText,
                        Action = Enum.TryParse(record.NoticeAction, out AgentNoticeAction action)
                            ? action
                            : AgentNoticeAction.None,
                        ActionLabel = record.NoticeActionLabel,
                    };
                }

                if (Enum.TryParse(record.StopReason, out AgentStopReason stop) && stop != AgentStopReason.None)
                    target.StopReason = stop;

                restored++;
            }

            if (restored > 0)
                LogService.Instance.AddLog("ChatPanel", $"已从会话日志恢复 {restored} 条结局提示", "notice");
        }
        catch (Exception ex)
        {
            LogService.Instance.AddLog("ChatPanel", $"恢复结局提示失败（不影响使用）：{ex.Message}", "warn");
        }
    }

    /// <summary>最近一次发送失败(未取消);上层图片降级重试与错误展示都读它.</summary>
    private Exception? _lastSendException;

    /// <summary>
    /// ★ 2026-10-21:把异常翻译成"能看出原因"的文案.
    /// 背景:用户报障里只有一句 <c>Service request failed. Status: 400 (Bad Request)</c>,
    ///   这是 System.ClientModel 的默认消息,**不带服务端返回的 body**;而 400 的真正原因
    ///   (模型不支持图片 / 图片超过尺寸限制 / 参数非法)全在 body 里.
    /// ClientResultException 暴露 Status 与 GetRawResponse(),这里尽量把原始响应体抠出来.
    /// 整个过程全部兜 try/catch:取诊断信息本身绝不能把程序搞崩.
    /// </summary>
    private static string DescribeServiceError(Exception ex)
    {
        if (ex is System.ClientModel.ClientResultException cre)
        {
            var sb = new StringBuilder();
            sb.Append($"HTTP {cre.Status}");
            string body = "";
            try
            {
                body = TryReadRawResponse(cre) ?? "";
                if (!string.IsNullOrWhiteSpace(body))
                {
                    body = body.Replace("\r", " ").Replace("\n", " ").Trim();
                    sb.Append(body.Length > 400 ? $" — {body[..400]}…" : $" — {body}");
                }
            }
            catch
            {
                // 取不到原文就退回默认消息
            }
            if (sb.Length > 0) return sb.ToString() + HintForModelError(cre.Status, body);
        }
        return ex.Message;
    }

    /// <summary>
    /// 把模型侧的额度/鉴权错误翻译成"用户下一步该做什么".
    /// 旧行为只把服务端原文(如 {"code":1113,"message":"余额不足…"})贴进气泡和日志,
    /// 用户看到的是报错但不知道去哪处理 —— 这正是"对话/补全/改写全都不能用"最常见的根因.
    /// </summary>
    private static string HintForModelError(int status, string body)
    {
        body ??= "";
        if (status == 429 || body.Contains("余额不足") || body.Contains("quota", StringComparison.OrdinalIgnoreCase)
            || body.Contains("rate limit", StringComparison.OrdinalIgnoreCase))
            return "\n\n→ 模型额度不足或被限流：请到「AI配置」更换可用模型（或给当前模型充值）。";

        if (status == 401 || status == 403
            || body.Contains("InvalidToken", StringComparison.OrdinalIgnoreCase)
            || body.Contains("invalid_api_key", StringComparison.OrdinalIgnoreCase)
            || body.Contains("无效的Token"))
            return "\n\n→ 模型鉴权失败：当前模型的 API Key 无效或已过期，请到「AI配置」更换可用模型。";

        return "";
    }

    private static string? TryReadRawResponse(System.ClientModel.ClientResultException rawOwner)
    {
        try
        {
            var raw = rawOwner.GetRawResponse();
            // 流式响应的正文可能已被消费,先试 ContentStream,再退回 Content 的字符串形式
            if (raw.ContentStream != null)
            {
                using var ms = new MemoryStream();
                raw.ContentStream.CopyTo(ms);
                return ms.Length == 0 ? null : Encoding.UTF8.GetString(ms.ToArray());
            }
            var text = raw.Content.ToString();
            return string.IsNullOrWhiteSpace(text) ? null : text.Trim('"');
        }
        catch
        {
            return null;
        }
    }

    private async Task SendChatMessageAsync(bool asNotice = false)
    {
        var text = ChatText?.Trim() ?? "";
        // 如果没有文字且没有文件,则不发送
        if (string.IsNullOrEmpty(text) && !UploadedFiles.Any()) return;

        // ★ 2026-10-20:Agent 正在处理上一轮 → 新消息进队列(顶部展示,按顺序发送).
        //   旧实现直接 return,用户输入被静默丢弃.
        if (IsSending)
        {
            if (UploadedFiles.Any())
            {
                AddSystemMessage("当前任务进行中，带附件的消息暂不支持排队，请等本轮结束后再发。");
                return;
            }
            if (!string.IsNullOrWhiteSpace(text))
            {
                // ★ 非流式路径(UseStreaming=false)走 SendAsync:一次性 RunAsync,
                //   没有"下一个工具边界"可供并入,那一侧 Steer 恒为 false.
                //   明确说清楚,别让用户以为插话又一次"无声失效".
                if (!UseStreaming)
                    AddSystemMessage("当前是「非流式回复」模式，运行中插话暂不生效；消息已排队，本轮结束后会自动发送。");

                // ★★★ 2026-11-14:运行中发消息 = **插话(steer)**,不再是排队等下一轮.
                //   旧行为:模型先把(可能已经错了的)计划跑完,你的话才生效;
                //   现行为:插话在下一个工具边界(下一次模型请求前)并入本轮——
                //   模型立刻看到,当场调整方向.省掉"停止-重发-前功尽弃".
                //   Agent 不在运行态(极小竞态)时退回旧的排队语义.
                if (_chatAgent is not null && _chatAgent.Steer(text))
                {
                    Messages.Add(new ChatItem { Role = "User", Content = text, IsSteer = true });
                    ChatText = "";
                    ScrollToBottomRequested?.Invoke();
                    LogService.Instance.AddLog("ChatPanel",
                        $"已插话（将在下一个工具边界生效）：{(text.Length > 40 ? text[..40] + "…" : text)}", "step");
                    return;
                }

                MessageQueue.Add(new QueuedMessage { Text = text });
                ChatText = "";
                LogService.Instance.AddLog("ChatPanel", $"消息已加入队列（共 {MessageQueue.Count} 条）", "step");
            }
            return;
        }

        // ★ 会话恢复健壮性:工厂未就绪(模型刚配置 / MCP 初始化中)时 _chatAgent 可能为 null,
        //   旧实现会直接 NRE 并弹出"❌ 错误".这里先同步尝试重建(RebuildAgent 内部
        //   首句即同步创建 Agent),仍失败则给出可读提示而不抛异常.
        // ★ 2026-10-20:除 null 外,"工具白名单与 UI 勾选脱节"也在此自愈重建 ——
        //   勾选后没点"重建"/ 新建会话不重建 / 启动竞态导致的残废工具箱,
        //   都在发送前对齐,用户无需知道"重建"按钮的存在.
        if (_chatAgent == null || AgentToolsOutOfSync())
        {
            RebuildAgent(_chatAgent == null ? "发送前确保 Agent 就绪" : "发送前同步工具白名单");
            if (_chatAgent == null)
            {
                AddSystemMessage("AI 尚未就绪（模型可能正在初始化），请稍候重试。");
                return;
            }
        }

        // ★ 2026-10-21:附件不再拼进正文.旧写法是
        //   displayContent += "\n\n[附件]: paste_xxx.png"
        //   而 ChatItem.ContainsMarkdown 因串中含 "[" 判定为 Markdown → 用户气泡
        //   切到 MarkdownViewer → markdig 把 "[附件]: xxx" 当成**链接引用定义**
        //   整行吞掉 → 气泡里看不到任何附件痕迹(纯图片消息时整条气泡为空).
        //   现在附件走 ChatItem.Attachments 独立通道,由 UserMessageTemplate 的附件条渲染.
        var userAttachments = new ObservableCollection<ChatAttachment>(
            UploadedFiles.Select(f => ChatAttachment.From(f.FilePath)));

        // 1. 检查是否有活动的文档
        var activeDoc = _docService.GetActiveDocument();
        string contextInjectedPrompt = text;
        // --- 1. 先处理修改意图 ---
        if (activeDoc != null && !string.IsNullOrEmpty(activeDoc.Content) && IsEditIntent(text))
        {
            // ✅ A. 先加用户消息
            Messages.Add(new ChatItem
            {
                Role = "User",
                Content = text,
                Attachments = userAttachments
            });

            // ✅ B. 紧接着加系统消息(使用 DisplayName)
            string docName = activeDoc.DisplayName ?? Path.GetFileName(activeDoc.FilePath);
            AddSystemMessage($"正在处理文档: {docName}...");

            // ✅ C. 最后发布事件(OnEditRequest 内部会添加 AI 气泡)
            _ea.GetEvent<AiEditRequestEvent>().Publish(new AiEditRequest
            {
                Instruction = text,
                CurrentContent = activeDoc.Content,
                FilePath = activeDoc.FilePath,
                Language = activeDoc.Language
            });

            ChatText = "";
            // ★ 2026-10-21:这条分支原本不清附件 —— 附件会滞留在附件区,被**下一条**消息
            //   误带出去(用户视角:上次发的图突然跟着别的问题一起发了).
            if (UploadedFiles.Count > 0)
            {
                UploadedFiles.Clear();
                HasUploadedFiles = false;
            }
            return;
        }

        // ── B. ✅ 新增:解释意图,自动注入文档上下文 ──
        if (activeDoc != null && !string.IsNullOrEmpty(activeDoc.Content) && IsExplainIntent(text))
        {
            string docName = activeDoc.DisplayName ?? Path.GetFileName(activeDoc.FilePath);
            string lang = string.IsNullOrEmpty(activeDoc.Language) ? "plaintext" : activeDoc.Language;

            // 构造带文档上下文的 prompt,但用户气泡只显示原始问题
            contextInjectedPrompt = $"""
            用户正在查看文档「{docName}」，内容如下：

            {lang}
            {activeDoc.Content}


            用户的问题：{text}
            """;

            // 系统消息提示用户 AI 已感知到文档
            AddSystemMessage($"已加载文档上下文: {docName}");
        }

        // 1. 拦截指令 (/mcp, /skills, /tools)
        if (contextInjectedPrompt.StartsWith("/"))
        {
            if (HandleSystemCommands(text))
            {
                ChatText = "";
                return;
            }
        }

        // 2. 准备发送内容 (处理文字 + 附件)
        // ★★★ 2026-11-29(P2-32)：记本轮代次。Stop 之后立刻重发时，旧 run 的 finally
        //   会把**新 run** 的 IsSending 清成 false，于是并发窗口又打开了。
        //   所有"收尾清理"只允许当前代次执行（与 LogModule 的 _runSeq 同一手法）。
        var myGen = Interlocked.Increment(ref _sendGeneration);
        IsSending = true;

        // ★ 2026-11-16:系统替 agent 排的消息(后台完成通知)**不画用户气泡**.
        //   内容仍以用户消息形态喂给模型,只是不在界面上冒充用户说了一句他从未说过的话.
        if (!asNotice)
        {
            Messages.Add(new ChatItem
            {
                Role = "User",
                Content = text,
                IsTyping = false,
                Attachments = userAttachments
            });
        }

        // 3. 处理附件数据 (读取文件内容或准备图片)
        var (processedPrompt, imagePaths) = await PrepareMultimodalPrompt(contextInjectedPrompt, UploadedFiles.ToList());

        // ★ 2026-11-16:本轮开头补投"没赶上的"后台通知(run 期间完成的那批).
        //   投递成功之后才 ack —— 先 ack 再投的话,进程一崩就永久丢了.
        processedPrompt = AppendPendingNotices(processedPrompt);

        ChatText = "";
        UploadedFiles.Clear();
        HasUploadedFiles = false;

        // ★★★ 2026-11-19：本次请求必须用**局部 cts**，判定也只看它。
        //   旧实现两处都用共享字段 _cts，而下一轮发送会把 _cts 换掉 ——
        //   于是「A 被 B 取消」时，A 的 catch 读到的是 B 的（未取消）字段，
        //   判成「请求失败」并给用户弹一条红条，实际是用户自己点了停止或发了新消息。
        _cts?.Cancel();
        var cts = new CancellationTokenSource();
        _cts = cts;

        // ★ 2026-10-19:发送时记录实际生效的审批模式——排查"切了绕过审批仍弹窗"时,
        //   日志里能直接看出这次用的是哪个模式(默认/绕过).
        LogService.Instance.AddLog("ChatPanel",
            $"发送消息（审批模式={SelectedApproval?.Name ?? "未选择"}）", "step");

        try
        {
            var ok = UseStreaming
                ? await SendStreamingAsync(processedPrompt, imagePaths, cts.Token)
                : await SendNormalAsync(processedPrompt, imagePaths, cts.Token);

            // ★ 2026-10-21:图片请求失败 → 自动降级为纯文字重试一次.
            //   用户报障"ai 已经识别图片,但是服务异常 400":第一轮模型确实读到了图,
            //   但同一轮里后续请求(工具回合/历史回灌)被端点拒绝,整轮回复就死了.
            //   400 大多意味着"这个模型/端点不接受这种图片输入",重试同一张图没意义,
            //   这里去掉图片再发一次,至少把对话救回来,并明确告诉用户发生了什么.
            if (!ok && imagePaths.Count > 0 && !cts.IsCancellationRequested)
            {
                string reason = DescribeServiceError(_lastSendException ?? new Exception("未知原因"));
                LogService.Instance.AddLog("ChatPanel",
                    $"带图发送失败（{reason}）→ 降级为纯文字重试一次", "warning");
                AddSystemMessage(
                    $"⚠️ 图片发送失败（{reason}）。可能是当前模型/端点不支持图片输入，" +
                    "已自动改为不含图片重试一次；如需让 AI 看图，请切换到支持视觉的模型。");

                string fallbackPrompt = processedPrompt +
                    "\n\n（系统提示：本次附带的图片未能发送成功，可能是当前模型/端点不支持图片输入。" +
                    "如需分析图片，请改用支持视觉的模型重新发送。）";

                ok = UseStreaming
                    ? await SendStreamingAsync(fallbackPrompt, Array.Empty<string>(), cts.Token)
                    : await SendNormalAsync(fallbackPrompt, Array.Empty<string>(), cts.Token);
            }

            if (ok)
            {
                // ★★★ 2026-11-19：**会话落盘是次要操作，失败不能让本轮记成"请求失败"**。
                //   旧实现把 ExportSessionAsync / UpsertSession / 工作记忆追加直接摊在 if(ok) 里，
                //   任一抛异常（磁盘满、chat_history.db 被占用、序列化失败）都会跳到外层 catch
                //   ⇒ 用户明明已经看到完整回复，下面却跟一条"本轮请求失败：…"，而真正的原因
                //   （落盘失败）一个字都不提。体感是"回复被吞了"，实际只是没存上。
                try
                {
                    string stateJson = await _chatAgent.ExportSessionAsync();

                    string dbKey = _chatAgent.CurrentSessionDbKey;

                    var header = _allSessions.FirstOrDefault(s => s.SessionId == CurrentSessionId);
                    if (header != null)
                    {
                        header.SessionStateJson = stateJson;
                        header.SessionDbKey = dbKey;
                        header.LastUpdateTime = DateTime.Now;
                        _sessionStore.UpsertSession(header);
                    }

                    if (Messages.Count(m => m.Role == "User") == 1 && header != null)
                    {
                        RenameSession(header);
                    }

                    // ★ 会话工作记忆落盘:每轮成功交换后,向该会话的 memory.md 追加快照式条目
                    //   (用户诉求 + AI 结论摘要).保证"即使模型不主动调用工具,工作记忆也在沉淀";
                    //   模型另可通过 WorkingMemoryTools 写入更精炼/更完整的内容.
                    var lastAi = Messages.LastOrDefault(m => m.Role == "AI" && !string.IsNullOrEmpty(m.Content));
                    _workingMemory.AppendTurn(CurrentSessionId, text, lastAi?.Content);
                }
                catch (Exception persistEx)
                {
                    LogService.Instance.AddLog("ChatPanel",
                        $"本轮回复正常，但会话未能保存：{persistEx.Message}", "error");
                    AddSystemMessage(
                        $"⚠️ 本轮回复正常，但会话没能保存（{DescribeServiceError(persistEx)}）。"
                        + "重启后这段对话可能不在历史里；可以先复制重要结论。");
                }
            }
        }
        catch (Exception ex)
        {
            // ★ 2026-10-19:取消不是错误——SendStreamingAsync 的 finally 已经给气泡挂上
            //   "已停止"提示(2026-11-14 起走 ChatItem.Notice),这里再刷一条 ❌ 只会造成"莫名报错"的错觉.
            if (cts.IsCancellationRequested)
            {
                LogService.Instance.AddLog("ChatPanel", "任务已取消（用户停止或发起新请求）", "notice");
            }
            else
            {
                // ★ 2026-11-14(P0-2):错误走提示条,不再写进正文(正文只放模型输出).
                var failure = AgentNotice.Error($"本轮请求失败：{DescribeServiceError(ex)}", "failure");

                // 检查最后一条消息是否是正在思考的 AI 消息
                var lastMsg = Messages.LastOrDefault();
                if (lastMsg != null && lastMsg.Role == "AI" && (lastMsg.IsTyping || string.IsNullOrEmpty(lastMsg.Content)))
                {
                    lastMsg.IsTyping = false;
                    lastMsg.IsStreaming = false;
                    lastMsg.Notice = failure;
                    lastMsg.StopReason = AgentStopReason.Failure;
                }
                else
                {
                    // 如果不是,则正常添加错误消息
                    Messages.Add(new ChatItem
                    {
                        Role = "AI",
                        Content = "",
                        IsTyping = false,
                        Notice = failure,
                        StopReason = AgentStopReason.Failure,
                    });
                }
            }
        }
        finally
        {
            // ★ 2026-11-29(P2-32)：只在**自己这一代**收尾。
            //   旧实现无条件清 IsSending：Stop 后立刻重发时，旧 run 的 finally 会把新 run
            //   的忙碌状态清掉，界面允许再发一条 ⇒ 同一会话两条并发流（撞 single-flight）。
            if (myGen == Volatile.Read(ref _sendGeneration))
            {
                ClearApprovalPendingItem();
                IsSending = false;

                // ★ 2026-10-20:本轮结束 → 自动发送下一条排队消息(顺序处理).
                _ = DrainQueueAsync();
            }
        }
    }

    private bool _drainingQueue;

    /// <summary>
    /// 把收件箱里未读的后台通知并进本轮输入.**投递之后才 ack**:
    /// 反过来的顺序会在"ack 写了,这一轮崩了"时永久丢掉通知——重复一句摘要远好过丢结果.
    /// </summary>
    private string AppendPendingNotices(string prompt)
    {
        try
        {
            var pending = Core.Services.AgentNoticeInbox.ReadPending(CurrentSessionId);
            if (pending.Count == 0) return prompt;

            var block = Core.Services.AgentNoticeInbox.RenderForModel(pending);
            Core.Services.AgentNoticeInbox.MarkRead(CurrentSessionId, pending.Select(n => n.Id));

            LogService.Instance.AddLog("ChatPanel", $"补投 {pending.Count} 条后台通知（本轮开头）", "notice");
            return prompt + "\n\n" + block;
        }
        catch (Exception ex)
        {
            // 收件箱读失败绝不能挡住用户这条消息
            LogService.Instance.AddLog("ChatPanel", $"读后台通知失败（已忽略）：{ex.Message}", "warning");
            return prompt;
        }
    }

    /// <summary>
    /// 顺序消费消息队列:每轮结束后取队首发送,直到队列空.
    /// 用户按过"停止"则不自动续跑(避免"我停了它却继续发下一条"的意外).
    /// 重入由 _drainingQueue 保证——SendChatMessageAsync 的 finally 也会再调一次.
    /// </summary>
    private async Task DrainQueueAsync()
    {
        if (_drainingQueue) return;
        _drainingQueue = true;
        try
        {
            while (!IsSending && MessageQueue.Count > 0 && _cts?.IsCancellationRequested != true)
            {
                var next = MessageQueue[0];
                MessageQueue.RemoveAt(0);
                ChatText = next.Text;
                await SendChatMessageAsync(next.IsNotice);
            }
        }
        catch (Exception ex)
        {
            LogService.Instance.AddLog("ChatPanel", $"队列发送失败: {ex.Message}", "error");
        }
        finally
        {
            _drainingQueue = false;
        }
    }

    /// <summary>
    /// 清空当前对话（工具栏那个「清空聊天」）。
    ///
    /// <para><b>旧实现只清了三样内存</b>：<c>Messages</c>、<c>ResetSession()</c>、工作记忆。
    /// 会话索引、<c>chat_history.db</c> 里的消息与向量、旁路 <c>.jsonl</c> 一个都没动 ⇒
    /// 用户点完清空、重启切回这个会话，内容原样回来（"清了但没清"）。</para>
    ///
    /// <para><b>为什么还要换 SessionId</b>：不换的话，之后的新消息会继续写回刚删掉的那个会话，
    /// 历史马上又长回来；而且索引里已无此条，会出现"有数据、没入口"的孤儿。</para>
    /// </summary>
    private async Task OnClearCurrentSessionAsync()
    {
        var result = MessageBox.Show(
            "清空当前对话？\n\n这段对话的历史记录（含会话存档与向量库）会被删除，不可恢复。\n"
            + "想保留记录请改用「新建会话」。",
            "清空聊天", MessageBoxButton.YesNo, MessageBoxImage.Warning);
        if (result != MessageBoxResult.Yes) return;

        var sid = CurrentSessionId;
        var header = _allSessions.FirstOrDefault(s => s.SessionId == sid);

        try
        {
            // 与「删除会话」走同一条清理路径：向量库 + 压缩记忆 + 旁路产物
            if (!string.IsNullOrWhiteSpace(header?.SessionDbKey) && _chatAgent != null)
                await _chatAgent.DeleteHistoryAsync(header!.SessionDbKey!);

            if (!string.IsNullOrEmpty(sid))
            {
                _sessionStore.DeleteSession(sid);
                _workingMemory.Delete(sid);
                AgentSessionLog.Purge(sid);
                Core.Context.ContextNoteStore.Purge(sid);
            }

            if (header != null) _allSessions.Remove(header);
        }
        catch (Exception ex)
        {
            // 清理失败也要往下走：用户点的是"清空聊天"，不能因为删库失败就把界面卡在原样
            LogService.Instance.AddLog("Chat", $"清空当前对话时清理历史失败：{ex.Message}", "warning");
        }

        // 起一段新的（会 Clear 消息、ResetSession、换 id、刷新列表）
        NewSession();

        LogService.Instance.AddLog("Chat", "已清空当前对话（含历史记录），并开启新会话", "notice");
    }

    /// <summary>
    /// 把一轮问答压缩成一行工作记忆条目:去换行 / 收敛空白 / 限长.
    /// 目的:memory.md 保持"可读的 TL;DR",不复制整段对话.
    /// </summary>
    private async Task LoadFullHistoryAsync()
    {
        if (string.IsNullOrEmpty(CurrentSessionId)) return;

        var header = _allSessions.FirstOrDefault(s => s.SessionId == CurrentSessionId);
        if (header == null || string.IsNullOrEmpty(header.SessionDbKey)) return;

        IsBusy = true;
        try
        {
            var allMsgs = await _chatAgent.LoadHistoryAsync(header.SessionDbKey);

            Messages.Clear();
            foreach (var msg in allMsgs) Messages.Add(msg);
            RestoreOutcomeNotices();

            LogService.Instance.AddLog("ChatPanel", "加载完整历史记录成功", "success");
        }
        catch (Exception ex)
        {
            LogService.Instance.AddLog("ChatPanel", $"加载历史记录失败: {ex.Message}", "error");
        }
        finally { IsBusy = false; }
    }

    // 拦截指令处理
    private bool HandleSystemCommands(string cmd)
    {
        var key = cmd.ToLower().Trim();

        string response = key switch
        {
            "/skills" => BuiltinTools.GetFormattedSkillsList(),
            "/mcp" => BuiltinTools.GetFormattedMcpList(),
            "/tools" => BuiltinTools.GetActiveToolsList(),
            "/help" or "/?" => "可用命令：\n- `/skills` 技能清单（标注知识型/可执行/工具名）\n"
                             + "- `/mcp` MCP 服务器状态（未就绪与已停止是两回事）\n"
                             + "- `/tools` 工具清单（面板勾选的；本轮挂载什么由意图路由决定）",
            _ => null
        };

        // ★ 2026-11-19：**未知斜杠命令不再静默落到模型**。
        //   旧行为：`/foo` 返回 false ⇒ 被当成普通消息发给模型，模型要么胡编"没有这个命令"，
        //   要么把它当路径去搜。命令是本地约定，本地就有答案。
        if (response is null && key.StartsWith('/'))
        {
            response = $"未知命令：{cmd}\n"
                     + "可用命令：`/skills`（技能） `/mcp`（MCP 服务器） `/tools`（工具清单） `/help`。\n"
                     + "以 / 开头的内容不会作为问题发给模型 —— 想提问请去掉开头的斜杠。";
        }

        if (response != null)
        {
            Messages.Add(new ChatItem { Role = "User", Content = cmd });
            Messages.Add(new ChatItem { Role = "AI", Content = response });
            return true;
        }
        return false;
    }

    /// <summary>
    /// 附件的分派表在 <see cref="AttachmentPromptBuilder"/>(唯一真源,可脱离 WPF 单测).
    /// 这里只补两件本地事:GLM 跳图的日志,以及"附件没能给出正文"的告警——
    /// 后者是线上报障"拖了 docx,AI 回我只见其名不见其文"的可见性兜底.
    /// </summary>
    private async Task<(string Prompt, List<string> Images)> PrepareMultimodalPrompt(
        string originalText, List<UploadedFileModel> files)
    {
        bool glmActive = IsActiveModelGlm();
        var (prompt, images, unread, skippedImages) =
            await AttachmentPromptBuilder.BuildAsync(originalText, files, glmActive);

        if (glmActive && skippedImages > 0)
            LogService.Instance.AddLog("ChatPanel",
                $"已跳过 {skippedImages} 张图片（GLM 不支持图片输入，会报 400/1210）", "warning");
        if (unread.Count > 0)
            LogService.Instance.AddLog("ChatPanel",
                $"附件未取到正文，已把原因与路径一并交给模型：{string.Join("、", unread)}", "warning");

        return (prompt, images);
    }

    /// <summary>
    /// ★ 2026-10-23:当前 Chat 类型激活模型是否为 GLM(智谱).
    /// GLM coding 端点不接受多模态 list content(400 code 1210),也不接受
    /// 无 user 角色的 messages(400 code 1214)——均经 curl 对该端点实证.
    /// </summary>
    private bool IsActiveModelGlm()
    {
        try
        {
            var active = AiModelResolver.Resolve(
                _storageService.ConfigModel.AiModels, AiTaskType.Chat,
                _storageService.ConfigModel.LastModelName);
            if (active == null) return false;
            var ep = active.Endpoint ?? "";
            var mdl = active.Model ?? "";
            return ep.Contains("bigmodel.cn", StringComparison.OrdinalIgnoreCase)
                || ep.Contains("z.ai", StringComparison.OrdinalIgnoreCase)
                || mdl.StartsWith("GLM", StringComparison.OrdinalIgnoreCase)
                || mdl.StartsWith("glm-", StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }


    private void CancelSend()
    {
        _cts?.Cancel();
    }

    private static readonly string[] EditVerbs =
    {
        "修改", "改成", "改为", "更新", "优化", "重写", "补充", "完善", "添加", "删除"
    };

    /// <summary>
    /// 判断是否为"修改当前文档"意图.
    /// 旧实现只认"帮我修改"等 8 个固定短语,用户说"把第三步改成…""修改一下用例标题"
    /// 时完全不进 Diff 分支,只是一段普通聊天 —— 表现就是"让 AI 改文档没反应".
    /// 现在按动词判断,但排除明显的咨询句式,避免"如何修改配置"也被当成改写请求.
    /// </summary>
    private bool IsEditIntent(string userMessage)
    {
        if (string.IsNullOrWhiteSpace(userMessage)) return false;

        bool hasVerb = EditVerbs.Any(userMessage.Contains);
        if (!hasVerb) return false;

        // "帮我…"几乎总是要我动手改
        if (userMessage.Contains("帮我")) return true;

        // 询问/教学句式只是咨询,不触发文档改写
        if (userMessage.Contains("如何") || userMessage.Contains("怎么") || userMessage.Contains("怎样")
            || userMessage.Contains("为什么") || userMessage.Contains("什么是")
            || userMessage.Contains("能不能") || userMessage.Contains("可不可以"))
            return false;

        return true;
    }

    // 解释意图识别
    private bool IsExplainIntent(string userMessage)
    {
        var explainKeywords = new[] {
        "帮我解释", "帮我说明", "帮我分析", "帮我总结", "帮我翻译",
        "这是什么", "什么意思", "帮我看看", "看看这个",
        "有什么问题", "有没有问题", "帮我检查"
    };
        return explainKeywords.Any(k => userMessage.Contains(k));
    }

    public bool HasActiveDocument => _docService.GetActiveDocument() != null
                                      && !string.IsNullOrEmpty(_docService.GetActiveDocument()?.Content);

    public string ActiveDocumentName => _docService.GetActiveDocument()?.DisplayName
                                         ?? Path.GetFileName(_docService.GetActiveDocument()?.FilePath ?? "");

    // 统计信息
    public void UpdateStatistics()
    {
        RaisePropertyChanged(nameof(SelectedToolsCount));
        RaisePropertyChanged(nameof(TotalToolsCount));

        // ✅ 全局全选框也只判断“未锁定”的工具
        var allOperableTools = ToolCategories
            .SelectMany(c => c.Tools)
            .Where(t => !t.IsLocked)
            .ToList();

        if (!allOperableTools.Any())
        {
            _isAllToolsSelected = true;
        }
        else
        {
            if (allOperableTools.All(t => t.IsEnabled))
                _isAllToolsSelected = true;
            else if (allOperableTools.All(t => !t.IsEnabled))
                _isAllToolsSelected = false;
            else
                _isAllToolsSelected = null;
        }

        RaisePropertyChanged(nameof(IsAllToolsSelected));
    }

    private async void OnCompleteRequest(AiCompleteRequest req)
    {
        // 旧实现静默 return:Agent 没建起来时用户只看到"补全没反应",日志里一个字都没有.
        if (_chatAgent == null)
        {
            if (!_completeNoAgentWarned)
            {
                _completeNoAgentWarned = true;
                LogService.Instance.AddLog("AiCompletion",
                    "Agent 未就绪，内联补全请求被丢弃（通常是模型配置不可用或初始化失败，请到「AI配置」检查）", "warning");
            }
            return;
        }

        // ★★★ 2026-11-29(P1-6)：**运行中不做内联补全**。旧实现直接 `_cts?.Cancel()` 再复用
        //   同一个 _chatAgent 发请求——正在流式聊天时按补全会取消本轮、并与聊天共享
        //   single-flight/session ⇒ 异常退出、回复错乱、错误持久化。补全是打字辅助，
        //   聊天正在跑时没有意义，直接丢弃（不提示、不打断）。
        if (IsSending)
        {
            _ea.GetEvent<AiCompleteResultEvent>().Publish(new AiCompleteResult
            {
                Suggestion = "", IsStream = false, IsDone = true,
            });
            return;
        }

        _cts?.Cancel();
        _cts = new CancellationTokenSource();
        var ct = _cts.Token;

        try
        {
            string prompt = BuildPrompt(req);

            // ✅ 修复:用流式回调而不是 await foreach
            var sb = new StringBuilder();

            await _chatAgent.SendStreamingAsync(prompt, chunk =>
            {
                if (ct.IsCancellationRequested) return;
                sb.Append(chunk);

                _ea.GetEvent<AiCompleteResultEvent>().Publish(new AiCompleteResult
                {
                    Suggestion = chunk,
                    IsStream = true,
                    IsDone = false
                });
            },
            // ★ 2026-10-19:跟随用户选择的审批模式(旧实现硬编码 Default → 绕过审批无效)
            SelectedApproval?.ApprovalMode ?? ToolApprovalMode.Default, ct);

            if (!ct.IsCancellationRequested)
            {
                _ea.GetEvent<AiCompleteResultEvent>().Publish(new AiCompleteResult
                {
                    Suggestion = "",
                    IsStream = true,
                    IsDone = true
                });
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            LogService.Instance.AddLog("AiCompletion", $"补全失败: {DescribeServiceError(ex)}", "error");
            _ea.GetEvent<AiCompleteResultEvent>().Publish(new AiCompleteResult
            {
                Suggestion = "",
                IsStream = false,
                IsDone = true
            });
        }
        finally
        {
            ClearApprovalPendingItem();
        }
    }

    private string BuildPrompt(AiCompleteRequest req)
    {
        // 根据语言类型构建不同的 prompt
        string langHint = req.Language switch
        {
            "gherkin" => "这是一个 Gherkin BDD 测试场景文件（.feature），",
            "markdown" => "这是一个 Markdown 格式的测试报告，",
            "python" => "这是一个 Python 测试脚本，",
            "json" => "这是一个 JSON 格式的测试配置文件，",
            _ => "这是一个测试相关文件，"
        };

        return $"""
            你是一个专业的测试工程师助手，专门帮助补全测试方案和测试报告。
            {langHint}请根据已有内容，续写光标后面的内容。
            
            要求：
            - 只输出补全内容本身，不要解释，不要加额外说明
            - 保持与已有内容一致的风格、缩进和格式
            - 补全内容应该自然衔接，不要重复光标前已有的内容
            - 长度适中（1~10行），不要过度补全
            
            已有内容（光标在末尾）：
            ```
            {req.TextUntilCursor}
            ```
            
            请直接输出补全内容：
            """;
    }

    private async void OnEditRequest(AiEditRequest req)
    {
        if (string.IsNullOrEmpty(req.CurrentContent)) return;
        if (_chatAgent == null)
        {
            // 静默 return 会让用户只看到"正在处理文档…"然后什么也没发生
            AddSystemMessage("❌ 修改失败：AI 尚未就绪（模型配置不可用或初始化失败），请到「AI配置」检查后重试。");
            LogService.Instance.AddLog("ChatPanel", "AI 改写请求被丢弃：Agent 未就绪", "warning");
            return;
        }

        // ★★★ 2026-12-05（P1）：与 OnCompleteRequest 同一条保护 —— **运行中不改写文档**。
        //   改写与聊天共用同一个 _chatAgent（single-flight / session）。旧实现直接
        //   `_cts.Cancel()` 再复用实例：对话流式输出中说"帮我修改第三章"，本轮会被取消，
        //   改写请求接管同一会话，历史串写、回复错乱。补全路径早就有这道拦截，改写漏了。
        if (IsSending)
        {
            AddSystemMessage("⏳ 正在回答中，无法同时改写文档。请等本轮结束后再试（或先点停止）。");
            LogService.Instance.AddLog("ChatPanel", "改写请求被丢弃：本轮回答进行中", "notice");
            return;
        }

        _cts?.Cancel();
        // ★ 捕获局部引用：_cts 是字段，下面若有人并发发起新请求会把它换掉，
        //   直接用 `_cts.Token` 会拿到**别人**的 token（取消错对象）。
        var cts = new CancellationTokenSource();
        _cts = cts;
        var ct = cts.Token;

        ChatItem aiReply = null;

        //Application.Current.Dispatcher.BeginInvoke(() =>
        //{
        //    aiReply = new ChatItem { Role = "AI", Content = "", IsTyping = true };
        //    Messages.Add(aiReply);
        //});

        // 注意:确保所在的方法标记了 async
        await Application.Current.Dispatcher.InvokeAsync(() =>
        {
            aiReply = new ChatItem { Role = "AI", Content = "", IsTyping = true };
            Messages.Add(aiReply);
        });



        // ✅ 等待 BeginInvoke 真正执行完,再开始流式请求
        // 否则 aiReply 还是 null,后面会 NullReferenceException
        await Application.Current.Dispatcher.InvokeAsync(() => { });

        try
        {
            string prompt = BuildEditPrompt(req);

            var sb = new StringBuilder();

            // 开始流式生成修改建议
            await _chatAgent.SendStreamingAsync(prompt, chunk =>
            {
                sb.Append(chunk);
                // 这里不实时更新 aiReply.Content,因为内容是给 Diff 用的,
                // 实时更新会导致聊天框出现奇怪的 XML/Markdown 结构
            },
            // ★ 2026-10-19:跟随用户选择的审批模式(旧实现硬编码 Default —— 聊天里带
            //   "帮我修改/补充/更新"等词且有打开文档时会路由到本流程,绕过审批因此失效)
            SelectedApproval?.ApprovalMode ?? ToolApprovalMode.Default, ct,
            // ★ 2026-10-19:思考内容与 SendAsync 的 StripThinkingBlock 语义一致——直接丢弃,
            //   只保留 SUMMARY/CONTENT 正文供 Diff 解析,不进 sb.
            _ => { });

            string raw = sb.ToString();
            var (newContent, summary) = ParseAiResponse(raw, req.CurrentContent);

            // 推送给编辑器显示 Diff
            _ea.GetEvent<AiEditProposalEvent>().Publish(new AiEditProposal
            {
                OriginalContent = req.CurrentContent,
                ProposedContent = newContent,
                Summary = summary
            });

            // ✅ 修改完成后,更新聊天气泡
            Application.Current.Dispatcher.Invoke(() =>
            {
                aiReply.IsTyping = false;
                aiReply.Content = $"✨ 我已经根据你的要求修改了文档：\n\n> {summary}\n\n请在编辑器中查看并决定是否接受。";
            });

            string stateJson = await _chatAgent.ExportSessionAsync();
            string dbKey = _chatAgent.CurrentSessionDbKey;

            var header = _allSessions.FirstOrDefault(s => s.SessionId == CurrentSessionId);
            if (header != null)
            {
                header.SessionStateJson = stateJson;
                header.SessionDbKey = dbKey;
                header.LastUpdateTime = DateTime.Now;
                _sessionStore.UpsertSession(header);
            }

            if (Messages.Count(m => m.Role == "User") == 1 && header != null)
            {
                RenameSession(header);
            }

        }
        catch (Exception ex)
        {
            string detail = DescribeServiceError(ex);
            Application.Current.Dispatcher.Invoke(() =>
            {
                if (aiReply != null)
                {
                    aiReply.IsTyping = false;
                    aiReply.Content = $"❌ 修改失败：{detail}";
                }
                else
                {
                    AddSystemMessage($"❌ 修改失败：{detail}");
                }
            });
            LogService.Instance.AddLog("ChatPanel", $"AI 改写失败: {detail}", "error");
        }
        finally
        {
            ClearApprovalPendingItem();
        }
    }

    private string BuildEditPrompt(AiEditRequest req)
    {
        string langHint = req.Language switch
        {
            "feature" => "Gherkin BDD 测试场景",
            "py" => "Python 测试脚本",
            "js" => "Json 测试文件",
            "md" => "Markdown 测试方案",
            _ => "测试文档"
        };

        return $"""
            你是一个专业测试工程师。请修改以下 {langHint}。

            【用户指令】
            {req.Instruction}

            【当前文档内容】
            ```
            {req.CurrentContent}
            ```

            请按以下格式返回，不要有其他内容：

            SUMMARY:
            （用一句话说明你做了哪些修改）

            CONTENT:
            （完整的修改后文档内容，保持原有格式）
            """;
    }

    private (string content, string summary) ParseAiResponse(string raw, string fallback)
    {
        try
        {
            int summaryIdx = raw.IndexOf("SUMMARY:", StringComparison.OrdinalIgnoreCase);
            int contentIdx = raw.IndexOf("CONTENT:", StringComparison.OrdinalIgnoreCase);

            if (summaryIdx < 0 || contentIdx < 0) return (raw.Trim(), "AI 已完成修改");

            string summary = raw.Substring(summaryIdx + 8, contentIdx - summaryIdx - 8).Trim();
            string content = raw.Substring(contentIdx + 8).Trim();

            // ✅ 如果内容被 ``` 包裹,剥掉外层代码围栏
            if (content.StartsWith("```"))
            {
                // 找第一行结尾(跳过 ```lang 这行)
                int firstNewline = content.IndexOf('\n');
                if (firstNewline >= 0)
                {
                    // 找最后一个 ``` 作为结束围栏
                    int lastFence = content.LastIndexOf("```");
                    if (lastFence > firstNewline)
                    {
                        // 提取两个围栏之间的内容
                        content = content.Substring(firstNewline + 1, lastFence - firstNewline - 1).Trim();
                    }
                    else
                    {
                        // 没有结束围栏,只去掉开头这行
                        content = content.Substring(firstNewline + 1).Trim();
                    }
                }
            }

            return (content, summary);
        }
        catch
        {
            return (fallback, "解析失败");
        }
    }

    #endregion

    #region 文件短语

    // 快捷短语
    public ObservableCollection<QuickPhrase> QuickPhrases { get; } = new();

    private bool _isAddingPhrase;
    public bool IsAddingPhrase
    {
        get => _isAddingPhrase;
        set => SetProperty(ref _isAddingPhrase, value);
    }

    private string _newPhraseText;
    public string NewPhraseText
    {
        get => _newPhraseText;
        set => SetProperty(ref _newPhraseText, value);
    }

    // 上传文件
    public ObservableCollection<UploadedFileModel> UploadedFiles { get; } = new();

    private bool _hasUploadedFiles;

    public bool HasUploadedFiles
    {
        get => _hasUploadedFiles;
        set => SetProperty(ref _hasUploadedFiles, value);
    }
    public DelegateCommand UploadFileCommand { get; }
    public DelegateCommand<UploadedFileModel> RemoveFileCommand { get; }

    public DelegateCommand AddPhraseCommand { get; }
    public DelegateCommand ConfirmAddPhraseCommand { get; }
    public DelegateCommand CancelAddPhraseCommand { get; }
    public DelegateCommand<QuickPhrase> DeletePhraseCommand { get; }
    public DelegateCommand<string> InsertPhraseCommand { get; }


    private void LoadPhrases()
    {
        if (!File.Exists(PhrasesPath)) return;
        try
        {
            var json = File.ReadAllText(PhrasesPath);
            var list = JsonConvert.DeserializeObject<List<QuickPhrase>>(json);
            if (list == null) return;
            foreach (var p in list) QuickPhrases.Add(p);
        }
        catch { }
    }

    private void SavePhrases()
    {
        try
        {
            var json = JsonConvert.SerializeObject(QuickPhrases.ToList());
            File.WriteAllText(PhrasesPath, json);
        }
        catch { }
    }

    #endregion

    #region 边栏

    private const double DefaultWidth = 100;

    private double _lastSessionWidth = DefaultWidth;

    private bool _isSessionOpen = false;
    public bool IsSessionOpen
    {
        get => _isSessionOpen;
        set => SetProperty(ref _isSessionOpen, value);
    }

    private GridLength _sessionPanelWidth = new GridLength(0);
    public GridLength SessionPanelWidth
    {
        get => _sessionPanelWidth;
        set
        {
            SetProperty(ref _sessionPanelWidth, value);
            if (value.Value > 0) _lastSessionWidth = value.Value;
        }
    }

    private void OnToggleSessionChatPanel()
    {
        SessionPanelWidth = IsSessionOpen ? new GridLength(0) : new GridLength(_lastSessionWidth);
        IsSessionOpen = !IsSessionOpen;
    }

    public void OnOpenSessionChatPanel()
    {
        SessionPanelWidth = IsSessionOpen ? new GridLength(_lastSessionWidth) : new GridLength(DefaultWidth);
        IsSessionOpen = !IsSessionOpen;
    }

    /// <summary>
    /// 面板变窄时自动折叠右侧会话历史（只关不切，保留上次宽度供手动重开）。
    /// 由 ChatPanel.xaml 的 SizeChanged 在宽度 &lt; 300 时调用。
    /// </summary>
    public void AutoCloseSessionPanelIfNarrow()
    {
        if (!IsSessionOpen) return;
        SessionPanelWidth = new GridLength(0);
        IsSessionOpen = false;
    }

    #endregion

    #region 图片



    /// <summary>剪贴板图片 → 落盘为 PNG → 走统一的 AddFiles 入口</summary>
    public bool AddClipboardImage(BitmapSource image)
    {
        try
        {
            var dir = Path.Combine(StudioRoot, "PastedImages");
            Directory.CreateDirectory(dir);
            var path = Path.Combine(dir, $"paste_{DateTime.Now:yyyyMMdd_HHmmss_fff}.png");

            using (var fs = File.Create(path))
            {
                var enc = new PngBitmapEncoder();
                enc.Frames.Add(BitmapFrame.Create(image));
                enc.Save(fs);
            }
            return AddFiles(new[] { path }) > 0;
        }
        catch (Exception ex)
        {
            LogService.Instance.AddLog("ChatPanel", $"粘贴图片失败：{ex.Message}", "error");
            return false;
        }
    }


    #endregion

}