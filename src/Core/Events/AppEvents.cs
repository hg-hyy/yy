
using Core.Enums;
using Core.Models;

namespace Core.Events;

public static class EventExtensions
{
    public static void Publish(this RefreshExplorerEvent evt)
    {
        evt.Publish(null);
    }
}

public class ActiveDocumentChangedEvent : PubSubEvent { }
public class AiEditCommandEvent : PubSubEvent<string> { } // "accept" or "reject"

/// <summary>编辑器视图是否可见:进入编辑器页发布 true,离开发布 false.</summary>
public class EditorContextEvent : PubSubEvent<bool> { }


// EditorTabModel 切换事件
public class EditorTabChangedEvent : PubSubEvent<EditorTabModel> { }

// Editor 侧接收 AI 提案并应用
public class EditorAiEditProposalEvent : PubSubEvent<AiEditProposal> { }

public class ActiveTabChangedEvent : PubSubEvent<ScenarioTabModel> { }
public class AiEditRequestWithContentEvent : PubSubEvent<AiEditRequest> { }

// 补充缺失的:Monaco diff 渲染完成后通知 ViewModel 显示工具条
public class AiEditProposalReadyEvent : PubSubEvent<AiEditProposalReady> { }

// 补充缺失的:ViewModel 通知 MonacoView 渲染 diff
public class SendAiEditToMonacoEvent : PubSubEvent<AiEditProposal> { }

/// 放弃当前 AI Diff 审阅(只清装饰,不改编辑器内容)
public class ClearAiEditDiffEvent : PubSubEvent { }

public class AiEditProposalReady
{
    public int AddedLines { get; set; }
    public int RemovedLines { get; set; }
}

/// AI 请求修改当前文档
public class AiEditRequestEvent : PubSubEvent<AiEditRequest> { }

/// AI 返回了修改后的文档(进入 Diff Review 状态)
public class AiEditProposalEvent : PubSubEvent<AiEditProposal> { }

/// 用户接受或拒绝了修改
public class AiEditDecisionEvent : PubSubEvent<AiEditDecision> { }

public class AiEditRequest
{
    public string Instruction { get; set; }  // 用户的指令,如"补充安全测试"
    public string CurrentContent { get; set; }
    public string Language { get; set; }
    public string FilePath { get; set; }
}

public class AiEditProposal
{
    public string OriginalContent { get; set; }
    public string ProposedContent { get; set; }
    public string Summary { get; set; }  // AI 对本次修改的说明
}

public class AiEditDecision
{
    public bool Accepted { get; set; }
    public string FinalContent { get; set; }
}
public class AiCompleteRequestEvent : PubSubEvent<AiCompleteRequest> { }
public class AiCompleteResultEvent : PubSubEvent<AiCompleteResult> { }

public class AiCompleteRequest
{
    public string TextUntilCursor { get; set; }
    public string FullText { get; set; }
    public string Language { get; set; }
    public int Line { get; set; }
    public int Col { get; set; }
}

public class AiCompleteResult
{
    public string Suggestion { get; set; }
    public bool IsStream { get; set; }  // true = 流式 token,false = 完整结果
    public bool IsDone { get; set; }  // 流式结束标志
}


public class WebViewNavParams<T>
{
    // T 代表具体的模型类型
    public T Model { get; set; }

    // 是否为预览模式
    public bool Mode { get; set; }

    // 构造函数(可选,方便初始化)
    public WebViewNavParams(T model)
    {
        Model = model;
    }

    public WebViewNavParams() { }
}

public class AskAiPayload
{
    public string Prompt { get; set; }

    public LogModel? SourceLog { get; set; }

    // 从 string 隐式转换,方便直接传字符串
    public static implicit operator AskAiPayload(string prompt)
        => new AskAiPayload { Prompt = prompt };

    // 从 LogModel 构建
    public static AskAiPayload FromLog(LogModel log)
        => new AskAiPayload
        {
            Prompt = $"分析这条自动化测试日志，并给出建议或解释错误原因：\n\n" +
                     $"[{log.Timestamp}] [{log.StepName}]\n{log.Message}"
        };
}
public class SplitterDragCompletedPayload
{
    public string Target { get; set; } // "Tree" / "Ai" / "Log" /"Md"
    public double Size { get; set; }
}
public class MonacoPreviewPayload
{
    /// 是否显示预览区域
    public bool IsVisible { get; set; }

    /// 已经由 Markdig 转换好的 HTML 字符串
    public string Html { get; set; }
}

public class StatusBarInfo
{
    public string Cursor { get; set; }
    public string Encoding { get; set; }

    public string Selection { get; set; }
    public string Language { get; set; }
    public bool IsDirty { get; set; }

    /// <summary>编辑器里是否真的有已打开的文档;没有文档时状态栏不能显示"已保存".</summary>
    public bool HasDocument { get; set; }
}

public class StoryNavParams
{
    public ZenDaoStory Story { get; set; }
    public bool IsOffline { get; set; } // 是否为离线模式
}

public sealed class StepPendingPayload
{
    public int StepIndex { get; init; }
    public string StepName { get; init; } = "";
}

public sealed class StepFailedPayload
{
    public int StepIndex { get; init; }
    public string StepName { get; init; } = "";
    public string Error { get; init; } = "";
}

public class PerfProgressEventArgs : EventArgs
{
    /// <summary>目标菜单</summary>
    public MenuItem Menu { get; init; } = null!;

    /// <summary>当前阶段</summary>
    public PerfProgressStage Stage { get; init; }

    /// <summary>测试结果(Stage == Completed 时有值)</summary>
    public PerformanceRecord? Record { get; init; }

}

public class FileCountChangedEvent : PubSubEvent<int> { } // 传入当前的增量或总数


/// <summary>安全扫描进度事件,供 Agent 工具推送进度到 UI</summary>
public class GvmScanProgressEvent
    : PubSubEvent<(string TaskId, int Progress, string Status)>
{ }


/// <summary>
/// NucleiService 每产生一行输出就发布一次.
/// payload = 原始行文本(可含 ANSI 转义序列).
/// </summary>
public class NucleiLogEvent : PubSubEvent<string> { }

/// <summary>GVM 扫描完成后携带完整报告发布</summary>
public class GvmScanCompletedEvent : PubSubEvent<GvmScanReport> { }

/// <summary>快速扫描当前 URL 所在主机(由 TestRunViewModel 发布)</summary>
public class GvmQuickScanRequestEvent : PubSubEvent<string> { } // payload = host IP

public class TaskStatusChangedEvent : PubSubEvent<ScheduledTask> { }

public class LogModeChangedEvent : PubSubEvent<LogPanelMode> { }
public class ProductChangedEvent : PubSubEvent<string> { }
public class ProductEvent : PubSubEvent { }
public class SwitchPanel : PubSubEvent<string> { }

public class StepPendingApprovalEvent : PubSubEvent<StepPendingPayload> { }
public class StepFailedEvent : PubSubEvent<StepFailedPayload> { }
public class TestCaseCompletedEvent : PubSubEvent<string> { }

public class SaveAllConfigEvent : PubSubEvent { }

public class AiModelChangedEvent : PubSubEvent { }


/// <summary>
/// 连接状态变更事件
/// </summary>
public class ConnectionStatusChangedEvent : PubSubEvent<bool> { }

// 当用户在列表中选中一个文件时发布
public class FileSelectedEvent : PubSubEvent<SosFileItem> { }

// 用于请求执行某个具体操作(可选,用于跨 VM 调用命令)
public class FileOperationRequestEvent : PubSubEvent<FileOperationArgs> { }

public record FileOperationArgs(string Operation, SosFileItem File);

public class CommandExecutedEvent : PubSubEvent<SosCommandResult> { }

public class SosConfigChangedEvent : PubSubEvent { }


// 1. 定义三种连接状态
public enum SosStatus
{
    Disconnected, // 离线 (红)
    Connected,    // 在线 (绿/蓝)
    Syncing       // 同步中 (橙黄)
}

// 2. 定义事件传递此状态
public class SosStatusChangedEvent : PubSubEvent<SosStatus> { }

public class TestWorkflowEvent : PubSubEvent<string> { }

// AI 请求执行测试:参数为需要执行的用例名称列表
public class AiRunTestRequestEvent : PubSubEvent<List<string>> { }

// AI 请求执行性能测试
public class AiRunPerformanceTestEvent : PubSubEvent { }


// 导航指令:如 "Explorer", "TestExecution", "Codegen"
public class AiNavigationEvent : PubSubEvent<string> { }

// 侧边栏控制:Target (Tree/Ai/Log), IsOpen (true/false)
public class AiSidebarControlEvent : PubSubEvent<(string Target, bool IsOpen)> { }
public class RequestOpenFileEvent : PubSubEvent<string> { } // 传递参数为文件的完整物理路径

/// <summary>
/// ★ 2026-11-17:请求把资源树里的某个节点**滚动到可见区并高亮**.
/// <para>为什么不能只设 <c>IsSelected</c>:WPF 的 TreeView 不会因为程序设置选中就滚动,
/// 而节点又在没展开的父分类里 ⇒ 用户只看到"左侧什么都没变".
/// 事件交给 View(只有它能拿到容器)去 <c>BringIntoView</c>.</para>
/// </summary>
public class RevealTreeItemEvent : PubSubEvent<Core.Models.ExplorerItemModel> { }
public class AgentFactoryReadyEvent : PubSubEvent { }
public class AgentToolsChangedEvent : PubSubEvent { }
public class SkillsChangedEvent : PubSubEvent { }

/// <summary>
/// ★ 2026-10-19:Agent 弹出工具审批框前广播(payload = "工具名 — 命令/参数预览").
/// 旧实现审批中聊天界面无任何提示——用户以为回复卡死,于是点停止/发新消息,
/// 旧流被静默取消 →"回复莫名中断,任务并没有完成".
/// ChatPanel 订阅后在对话里显示一行"⏳ 等待审批:…",审批结束移除.
/// </summary>
public class ToolApprovalPendingEvent : PubSubEvent<string> { }

/// <summary>
/// ★ 2026-10-19:审批已出结果时广播(payload = 是否允许).
/// 等待行必须在审批结束时立刻变化——否则工具开始执行后界面还挂着
/// "⏳ 等待审批",长命令期间用户会以为卡在审批(线上事故的直接观感).
/// 允许 → 改成"已授权,工具执行中";拒绝 → 移除.
/// </summary>
public class ToolApprovalResolvedEvent : PubSubEvent<bool> { }

/// <summary>
/// ★ 2026-11-04 多 Agent 协同:子 Agent 开始/结束干活时广播(payload = 展示文本;空串 = 撤掉这行).
/// 一次委派要跑几十秒到几分钟,而主 Agent 这段时间只有"工具在执行"这一个事实——
/// 界面不写出**是谁在干哪件事**,用户观感就是回复卡死,与 2026-10-19 审批等待行同一个教训.
/// ChatPanel 订阅后在对话里显示一行"🤝 子 Agent"测试执行员"正在处理:…",委派结束移除.
/// </summary>
public class SubAgentActivityEvent : PubSubEvent<string> { }

/// <summary>
/// ★ 2026-10-20:请求打开图片(payload = 图片文件绝对路径).
/// 无头浏览器截图等 Agent 产物通过它在应用内 WebView2 查看器中显示
/// (订阅方在 App 层,Agent 只负责发事件).
/// </summary>
public class ShowImageEvent : PubSubEvent<string> { }
public class McpInitializedEvent : PubSubEvent { }

public class MessageEvent : PubSubEvent<string> { }

// 专门用于双击资源管理器中 DataObject 为空的物理文件
public class OpenRawFileEvent : PubSubEvent<string> { }

public class NavigateTabEvent : PubSubEvent<string> { }

// 用于向 Monaco 发送文本,负责 WPF -> JS 的数据传输
public class MonacoTransferTextEvent : PubSubEvent<string> { }
// 用于接收 Monaco 回传的文本JS -> WPF
public class MonacoTextChangedEvent : PubSubEvent<string> { }

public class MonacoFontsizeChangedEvent : PubSubEvent<int> { }

public class ToggleMonacoLangueEvent : PubSubEvent<string> { }

public class ToggleMonacoPreviewEvent : PubSubEvent<MonacoPreviewPayload> { }

/// <summary>
/// Monaco(WebView2)JS 就绪(收到 READY)后发布.
/// 用于让"当前 Tab 内容"在编辑器**晚于内容推送**创建时也能补上——
/// 例如"对话首次创建文件"时 MonacoView 尚不存在,一次性 MonacoTransferTextEvent
/// 会丢;ScenarioViewModel 订阅本事件,在 Monaco 就绪时把当前 Tab 内容回推一次.
/// </summary>
public class MonacoReadyEvent : PubSubEvent { }

public class NotificationEvent : PubSubEvent<string> { }

public class WebViewSizeEvent : PubSubEvent<int> { }
public class WebViewPdfEvent : PubSubEvent<string> { }
public class WebViewHtmlPdfEvent : PubSubEvent<string> { }
public class SelectedStoyEvent : PubSubEvent<StoryNavParams> { }

/// <summary>
/// 导入 Word 需求分析文档事件
/// </summary>
public class ImportWordStoriesEvent : PubSubEvent<List<ParsedStoryRequirement>>{}
public class WebViewMarkdownEvent : PubSubEvent<string> { }

public class TestPlanUIEvent : PubSubEvent<WebViewNavParams<object>> { }
public class TestReportUIEvent : PubSubEvent<WebViewNavParams<object>> { }
public class LoadData : PubSubEvent { }

public class ClearSelectEvent : PubSubEvent { }

public class SelectTestPlanEvent : PubSubEvent<TestPlan> { }

public class SelectScenarioEvent : PubSubEvent<ScenarioModel> { }
public class SelectTestScriptEvent : PubSubEvent<TestScript> { }
public class SelectMindMapEvent : PubSubEvent<MindMap> { }
public class SelectSkillModelEvent : PubSubEvent<SkillModel> { }

/// <summary>资源管理器双击 MindFlow 文档(.mindflow.json / .md 大纲):在 MindFlow 工作台打开.</summary>
public class OpenMindFlowFileEvent : PubSubEvent<string> { }

/// <summary>资源管理器双击电气工程文件(.elec.json / .json / .elec):在电气设计工作台打开.</summary>
public class OpenElectricalFileEvent : PubSubEvent<string> { }

public class GeneratedTestPlanEvent : PubSubEvent { }

//测试用例
public class RequestRebuildColumnsEvent : PubSubEvent<List<string>> { }

public class GeneratedTestCaseEvent : PubSubEvent { }

public class SelectTestCaseTemplateEvent : PubSubEvent<TestCaseTemplate> { }

public class SelectTestCaseEvent : PubSubEvent<TestCase> { }

/// <summary>用例已保存(携带用例 Id)——供多个编辑入口(用例表格/执行视图/结果视图)互相刷新,避免各改一半</summary>
public class TestCaseSavedEvent : PubSubEvent<string> { }

public class LoadingOverlayEvent : PubSubEvent<bool> { }
public class TestExecutionFinishedEvent : PubSubEvent { }
public class TestItemStatusChangedEvent : PubSubEvent<TestCaseItem> { }

public class SelectBugEvent : PubSubEvent<TestBug> { }

public class RunAllEvent : PubSubEvent { }
public class RunPickEvent : PubSubEvent { }
public class StopEvent : PubSubEvent { }
public class IsRunningEvent : PubSubEvent<bool> { }

//测试报告
public class SelectRunnedTaseCaseEvent : PubSubEvent<TestCase> { }
public class GeneratedTestReportEvent : PubSubEvent { }

//AI助手
public class CopyLogItem_ClickedEvent : PubSubEvent<string> { }

public class ToggleAiChatPanelEvent : PubSubEvent { }
public class OpenAiChatPanelEvent : PubSubEvent { }

public class ToggleLogPanelEvent : PubSubEvent { }

public class OpenLogPanelEvent : PubSubEvent { }

public class SettingViewEvent : PubSubEvent<string> { }
public class SettingEvent : PubSubEvent { }

public class UserProfileEvent : PubSubEvent { }

public class SaveAiConfigEvent : PubSubEvent<string> { }

public class WorkspaceChangedEvent : PubSubEvent { }

public class SplitterDragCompletedEvent : PubSubEvent<SplitterDragCompletedPayload> { }
//api
public class SelectApiEvent : PubSubEvent<ApiRequestModel> { }

public class AskAiEvent : PubSubEvent<AskAiPayload> { }

/// <summary>
/// 日志面板的选中项变化（2026-11-19）。由 <c>LogPanelViewModel.SetSelectedLogs</c> 发布，
/// <c>AgentFactory</c> 转给 <c>SelectedLogContextProvider</c> —— 这样"我选中这条日志再问"
/// 才真的是**带着这条日志**问，而不是靠用户自己把文本粘进输入框。
/// </summary>
public class LogSelectionChangedEvent : PubSubEvent<System.Collections.Generic.IReadOnlyList<LogModel>> { }

public class ShowNotificationEvent : PubSubEvent<NotificationModel> { }
public class SwitchLogTabEvent : PubSubEvent<int> { }
public class StatusBarClickEvent : PubSubEvent<int> { }

public class OpenFileInEditorEvent : PubSubEvent<object> { }

/// <summary>编辑器与 Markdown 预览的滚动同步载荷.</summary>
public sealed class PreviewScrollPayload
{
    /// <summary>来源:editor(编辑区滚动)或 preview(预览区滚动).</summary>
    public string Source { get; set; } = "editor";

    /// <summary>垂直滚动比例 0..1(编辑器无法提供行号映射时使用).</summary>
    public double Ratio { get; set; }

    /// <summary>编辑区当前顶部可见行号;&lt;= 0 表示不参与按行映射.</summary>
    public int TopLine { get; set; }

    /// <summary>预览区当前顶部元素对应的编辑器行号;&lt;= 0 表示不参与按行映射.</summary>
    public int TargetLine { get; set; }
}

public class SyncPreviewScrollEvent : PubSubEvent<PreviewScrollPayload> { }

public class StatusBarEvent : PubSubEvent<StatusBarInfo> { }

public class ShowGenerationPanelEvent : PubSubEvent<GenerationMode> { }

public class ClosePaletteEvent : PubSubEvent { }

public class NewApiEvent : PubSubEvent<ExplorerItemModel> { }

public class RefreshExplorerEvent : PubSubEvent<string?> { }

public class FileDeletedEvent : PubSubEvent<string> { }

public class UserConfigChangedEvent : PubSubEvent { }

public class SelectFlowGraphEvent : PubSubEvent<FlowModel> { }

public class ImportCodegenStepsEvent : PubSubEvent<List<ToolCallStep>> { }

// 用于向终端发送要执行的原始字符串命令
public class RunTerminalCommandEvent : PubSubEvent<string> { }

/// <summary>
/// ★ 2026-11-17：往内置终端面板**追加一段只读文本**（不执行、不经过 shell）。
///
/// <para>给"SSH.NET 直连执行"用：命令与输出镜像到终端，用户仍然看得见（审计可见性不变），
/// 但返回给模型的是结构化的 exit code / stdout / stderr —— 终端那条路的"刮回显"问题
/// （无 exit code、输出含命令原文的行被剔掉、60s 硬超时）在镜像里不会传染。</para>
/// </summary>
public class AppendTerminalTextEvent : PubSubEvent<string> { }


public class RunFileCommandEvent : PubSubEvent { }

/// <summary>
/// 新建工作区/项目后,请求在该目录初始化 Git 仓库(由 GitModule 订阅处理).
/// 参数为工作区根目录的绝对路径.
/// </summary>
public class WorkspaceGitInitRequestedEvent : PubSubEvent<string> { }

/// <summary>
/// 当前 Git 仓库根目录变化(打开/切换/关闭仓库时发布).参数为仓库根目录,关闭时为 null.
/// 终端等模块据此把工作目录切到仓库,直接执行 git 命令.
/// </summary>
public class GitRepositoryPathChangedEvent : PubSubEvent<string?> { }

/// <summary>
/// 请求切换到某个"产品 / 版本"(Agent 建完项目后发布,由 MainWindow 执行真正的环境切换).
/// 走事件而不是直接改 <c>IStudioInterface.CurrentProductModel</c>:那个属性是只读的,
/// 切换涉及 SyncConfigEnvironment + 资源树刷新 + 会话级上下文重建,必须由 UI 层统一做.
/// </summary>
public class SwitchProductRequestedEvent : PubSubEvent<RecentProductModel> { }

/// <summary>
/// 子 Agent 的步进进度(2026-11-04,配合异步委派).
/// 参数:agentKey,taskId,已完成的工具调用数,步数软上限,当前工具名.
/// 界面据此把"🤝 正在处理"那行升级成"4/20 步 · GenerateTestPlan".
/// </summary>
public class SubAgentProgressEvent : PubSubEvent<(string AgentKey, string TaskId, int Steps, int MaxTurns, string? Tool)> { }

/// <summary>
/// 异步委派任务结束通知(2026-11-04):完成/失败/超时/取消都会发.
/// 用途:① 聊天面板插一条系统消息,用户不用盯着也能知道结果;
/// ② <c>SubAgentHost</c> 顺手写进共享工作区,主 Agent 下一轮能读到.
/// <para>★ 2026-11-17:参数补 <c>SessionId</c>——界面要判断这条通知属于**哪个对话**,
/// 用户在另一个会话里时不该把这条结果插进眼前这段对话;补 <c>NotifyOnFinish</c>——
/// 只有异步委派才该叫醒 agent(同步的当场把结论当工具返回值交回去了).</para>
/// </summary>
public class SubAgentTaskCompletedEvent
    : PubSubEvent<(string TaskId, string? SessionId, string AgentKey, string AgentName, Core.Models.SubAgentTaskState State, string? Result, double ElapsedSeconds, bool NotifyOnFinish)>
{ }

/// <summary>
/// 后台作业结束(2026-11-16).与 <see cref="SubAgentTaskCompletedEvent"/> 的区别是**谁在等**:
/// 委派是本轮发起的,主 Agent 还能用 CheckSubAgent 轮询;后台作业是在**本轮已经结束**之后跑完的,
/// 没有任何活着的调用方在等它 —— 所以必须由这里把它叫醒,否则结果只剩一块没人看的黑板.
/// 参数:作业号,会话 id,分类,标题,终态,摘要,结果文件,耗时.
/// </summary>
public class BackgroundJobCompletedEvent
    : PubSubEvent<(string JobId, string? SessionId, string Kind, string Title, string State, string Summary, string? ResultPath, double ElapsedSeconds)>
{ }

/// <summary>
/// 模型长时间无输出(2026-11-05,流式 watchdog).
/// 服务端挂住时用户只看到"思考中",没有任何反馈;30 秒无 chunk 就提示一次,让用户知道可以停.
/// </summary>
public class AgentStallEvent : PubSubEvent<string> { }

/// <summary>
/// ★ 2026-11-14:运行中插话**已被并入模型请求**(payload = 插话原文).
/// 由 AgentService 在消费队列时发布,ChatPanel 据此把插话气泡的角标
/// 从"等待下一个工具边界"切成"已生效"——否则用户只能靠猜判断插话有没有被采纳.
/// </summary>
public class AgentSteerAppliedEvent : PubSubEvent<string> { }

/// <summary>
/// ★ 2026-11-14:待办清单发生变化(payload = 会话 id;空串表示未知会话,UI 一律刷新).
/// TodoWrite 整表覆盖 / 清空后发布,ChatPanel 的只读待办面板据此刷新.
/// 走事件而不是让 UI 轮询文件:写入是模型工具触发的,时机不可预测.
/// </summary>
public class AgentTodoChangedEvent : PubSubEvent<string> { }
