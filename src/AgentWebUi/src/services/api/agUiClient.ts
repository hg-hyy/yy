import type { MessageStreamEvent } from './types.js'

/**
 * AG-UI 兼容通道的客户端适配器（2026-11-29）。
 *
 * <p>宿主同时提供两条流：</p>
 * - `POST /v1/chat` —— TestStudio 自定义 SSE（`chunk` / `approval_required` / `done` / `error`），
 *   现有 React UI 走这条，**一个字都没改**；
 * - `POST /v1/ag-ui` —— AG-UI 1.0 标准事件（`RUN_STARTED` / `TEXT_MESSAGE_*` / `TOOL_CALL_*` /
 *   `CUSTOM`），给 CopilotKit 之类标准客户端用。
 *
 * <p>两条通道共用同一个运行（审批 Broker、单流保护、会话隔离、配额），
 * 差别只在事件形态。所以这里只需要一层**事件翻译**，UI 内核（状态机/渲染）一行都不用动。</p>
 *
 * <p><b>为什么不把 AG-UI 事件全部翻成内部事件</b>：工具调用与审批在内部是**独立通道**
 * （工具走 `AgentToolCallTrace` 面板、审批走审批卡片），塞进 `MessageStreamEvent` 反而要在
 * 渲染层再拆出来。这里只翻"正文/结束"，其余的通过回调给调用方自己处理。</p>
 */

// ── 事件形状（只声明我们真的会发的）────────────────────────────────

/** 一次中断：后端要我们回答"批不批准"。`responseSchema` 说明 payload 长什么样。 */
export type AgUiInterrupt = {
  id: string
  reason: string
  message: string
  toolCallId?: string
  responseSchema?: unknown
  expiresAt?: string
}

/**
 * `RUN_FINISHED.outcome`（2026-12-01）。
 *
 * - `success`：正常跑完；`pendingToolCallIds` 非空表示**还有前端工具没被执行** ——
 *   调用方要执行它们、把结果作为 `role:"tool"` 消息放进下一轮 `messages[]`（这是 AG-UI
 *   前端工具闭环的后半段，缺了它前端工具永远是"已登记、无人执行"）。
 * - `interrupt`：挂起了。带 `resume` 再发一次同 thread 的 run 才继续。
 * - `cancelled`：被取消。
 */
export type AgUiRunOutcome =
  | { type: 'success'; pendingToolCallIds?: string[] }
  | { type: 'interrupt'; interrupts: AgUiInterrupt[] }
  | { type: 'cancelled' }

export type AgUiEvent =
  | { type: 'RUN_STARTED'; threadId: string; runId: string }
  | { type: 'RUN_FINISHED'; threadId: string; runId: string; outcome?: AgUiRunOutcome }
  | { type: 'RUN_ERROR'; message: string }
  | { type: 'TEXT_MESSAGE_START'; messageId: string; role?: string }
  | { type: 'TEXT_MESSAGE_CONTENT'; messageId: string; delta: string }
  | { type: 'TEXT_MESSAGE_END'; messageId: string }
  | { type: 'REASONING_START'; messageId?: string }
  | { type: 'REASONING_MESSAGE_START'; messageId: string; role?: string }
  | { type: 'REASONING_MESSAGE_CONTENT'; messageId: string; delta: string }
  | { type: 'REASONING_MESSAGE_END'; messageId: string }
  | { type: 'REASONING_END'; messageId?: string }
  | { type: 'STATE_SNAPSHOT'; snapshot: unknown }
  | { type: 'STATE_DELTA'; delta: unknown[] }
  | { type: 'TOOL_CALL_START'; toolCallId: string; toolCallName: string; parentMessageId?: string | null }
  | { type: 'TOOL_CALL_ARGS'; toolCallId: string; delta: string }
  | { type: 'TOOL_CALL_END'; toolCallId: string }
  // ★ 2026-12-01 起不再有 `extra.isError`：AG-UI 规范没有这个字段，后端迁官方 SDK 后
  //   塞不进规范外的键（工具错误信息本身在 content 里）。
  | { type: 'TOOL_CALL_RESULT'; messageId: string; toolCallId: string; content: string; role?: string }
  // 步骤（一次工具执行＝一步）与子 Agent。**只是进度信号**，不参与正文拼接。
  | { type: 'STEP_STARTED'; stepName: string }
  | { type: 'STEP_FINISHED'; stepName: string }
  | { type: 'SUBAGENT_STARTED'; subagentRunId: string; name: string; description?: string }
  | { type: 'SUBAGENT_FINISHED'; subagentRunId: string; result?: unknown }
  | { type: 'SUBAGENT_ERROR'; subagentRunId: string; message: string }
  | { type: 'CUSTOM'; name: string; value: unknown }

// ★ 不要在这里加 `{ type: string; [key: string]: unknown }` 兜底：
//   带 index signature 的成员会让 switch 里所有字段退化成 unknown（TS 的过窄合并），
//   一个"宽容的兜底"换来满屏类型错误。未知事件在 dispatch 的 default 里忽略即可。

/** 工具事件（调用方用来驱动工具执行面板）。 */
export type AgUiToolEvent =
  | { kind: 'start'; toolCallId: string; toolName: string }
  | { kind: 'args'; toolCallId: string; delta: string }
  | { kind: 'end'; toolCallId: string }
  | { kind: 'result'; toolCallId: string; content: string; isError: boolean }

/** 审批（CUSTOM 里的 `approval_required` / `approval_resolved`）。 */
export type AgUiApproval =
  | {
      kind: 'required'
      id: string
      toolName: string
      headline: string
      content: string
      isCommand: boolean
      language: string
      warning: string
      timeoutSeconds: number
    }
  | { kind: 'resolved'; id: string; approved: boolean }

export type AgUiHandlers = {
  /** 正文 → 内部渲染事件（直接喂给现有消息状态机）。 */
  onText?: (events: MessageStreamEvent[]) => void
  onTool?: (event: AgUiToolEvent) => void
  onApproval?: (approval: AgUiApproval) => void
  onError?: (message: string) => void
  /** 推理增量（思维链）：界面上折叠显示，**不能拼进正文**。 */
  onReasoning?: (delta: string) => void
  /** 共享状态：快照或 RFC 6902 增量（前端据此更新侧栏，不参与消息渲染）。 */
  onState?: (state: { kind: 'snapshot'; snapshot: unknown } | { kind: 'delta'; delta: unknown[] }) => void
  /** 生成式 UI 卡片（`CUSTOM{name:"ui.card"}`）。 */
  onUiCard?: (card: { kind: string; title: string; data: string }) => void
  /** 步骤进度（一次工具执行＝一步）。只用于进度条/活动列表，**别拿去拼正文**。 */
  onStep?: (step: { kind: 'start' | 'finish'; stepName: string }) => void
  /** 子 Agent 活动（开始/结束/失败）。多会话并发时后端只发带会话标识的结束/失败。 */
  onSubAgent?: (
    ev:
      | { kind: 'start'; subagentRunId: string; name: string }
      | { kind: 'finish'; subagentRunId: string; result?: unknown }
      | { kind: 'error'; subagentRunId: string; message: string },
  ) => void
  /** 结局（含 `pendingToolCallIds` / `interrupts`）—— 前端工具闭环与 resume 都要读它。 */
  onFinish?: (outcome: AgUiRunOutcome | undefined) => void
  /**
   * 系统提示（`CUSTOM{name:"notice"}`）。目前唯一来源是"带附件失败 → 去掉附件重试"——
   * **必须让用户看见**，否则他以为模型看过图了，实际只有文字到了。不要拼进正文气泡。
   */
  onNotice?: (text: string) => void
}

/**
 * 把一条 AG-UI 事件分发到对应回调。
 *
 * <p>⚠️ `TOOL_CALL_ARGS` 的 `delta` 是**已脱敏且已截断**的参数摘要，不是原文。
 * 后端在构造 span/事件时就做了脱敏（参数原文不上行是硬规则），别把它当完整参数回显给模型。</p>
 */
export function dispatchAgUiEvent(event: AgUiEvent, handlers: AgUiHandlers): void {
  switch (event.type) {
    case 'RUN_STARTED':
      handlers.onText?.([{ type: 'message_start', message: { id: event.runId, model: '' } }])
      break

    case 'TEXT_MESSAGE_START':
      handlers.onText?.([
        { type: 'content_block_start', index: 0, content_block: { type: 'text', text: '' } },
      ])
      break

    case 'TEXT_MESSAGE_CONTENT':
      handlers.onText?.([
        { type: 'content_block_delta', index: 0, delta: { type: 'text_delta', text: event.delta } },
      ])
      break

    case 'TEXT_MESSAGE_END':
      handlers.onText?.([{ type: 'content_block_stop', index: 0 }])
      break

    case 'RUN_FINISHED':
      // 先把结局交给调用方（前端工具闭环要读 pendingToolCallIds，挂起要读 interrupts），
      // 再收尾消息状态机 —— 顺序反了调用方可能已经清掉本轮上下文。
      handlers.onFinish?.(event.outcome)
      // 内部 stop_reason 用 end_turn：AG-UI 没有"为什么结束"的枚举，别硬编一个
      handlers.onText?.([
        { type: 'message_delta', delta: { stop_reason: 'end_turn', stop_sequence: null } },
        { type: 'message_stop' },
      ])
      break

    case 'RUN_ERROR':
      handlers.onError?.(event.message)
      break

    case 'TOOL_CALL_START':
      handlers.onTool?.({ kind: 'start', toolCallId: event.toolCallId, toolName: event.toolCallName })
      break

    case 'TOOL_CALL_ARGS':
      handlers.onTool?.({ kind: 'args', toolCallId: event.toolCallId, delta: event.delta })
      break

    case 'TOOL_CALL_END':
      handlers.onTool?.({ kind: 'end', toolCallId: event.toolCallId })
      break

    case 'TOOL_CALL_RESULT':
      handlers.onTool?.({
        kind: 'result',
        toolCallId: event.toolCallId,
        content: event.content,
        // 规范没有 isError：失败信息就在 content 里，这里不能凭空标红
        isError: false,
      })
      break

    case 'STEP_STARTED':
      handlers.onStep?.({ kind: 'start', stepName: event.stepName })
      break

    case 'STEP_FINISHED':
      handlers.onStep?.({ kind: 'finish', stepName: event.stepName })
      break

    case 'SUBAGENT_STARTED':
      handlers.onSubAgent?.({ kind: 'start', subagentRunId: event.subagentRunId, name: event.name })
      break

    case 'SUBAGENT_FINISHED':
      handlers.onSubAgent?.({ kind: 'finish', subagentRunId: event.subagentRunId, result: event.result })
      break

    case 'SUBAGENT_ERROR':
      handlers.onSubAgent?.({ kind: 'error', subagentRunId: event.subagentRunId, message: event.message })
      break

    case 'CUSTOM':
      if (event.name === 'approval_required') {
        handlers.onApproval?.({ kind: 'required', ...(event.value as Omit<Extract<AgUiApproval, { kind: 'required' }>, 'kind'>) })
      } else if (event.name === 'approval_resolved') {
        const v = event.value as { id: string; approved: boolean }
        handlers.onApproval?.({ kind: 'resolved', id: v.id, approved: v.approved })
      } else if (event.name === 'ui.card') {
        const v = event.value as { kind?: unknown; title?: unknown; data?: unknown }
        handlers.onUiCard?.({
          kind: typeof v?.kind === 'string' ? v.kind : '',
          title: typeof v?.title === 'string' ? v.title : '',
          data: typeof v?.data === 'string' ? v.data : '',
        })
      } else if (event.name === 'notice') {
        const v = event.value as { text?: unknown }
        if (typeof v?.text === 'string' && v.text.length > 0) handlers.onNotice?.(v.text)
      }
      break

    case 'REASONING_MESSAGE_CONTENT':
      // 推理是**旁路**：只给折叠面板，绝不混进正文（后端已把两者分流）
      handlers.onReasoning?.(event.delta)
      break

    case 'STATE_SNAPSHOT':
      handlers.onState?.({ kind: 'snapshot', snapshot: event.snapshot })
      break

    case 'STATE_DELTA':
      handlers.onState?.({ kind: 'delta', delta: event.delta })
      break

    case 'REASONING_START':
    case 'REASONING_MESSAGE_START':
    case 'REASONING_MESSAGE_END':
    case 'REASONING_END':
      // 边界事件：调用方如需"开始/结束思考块"可用 onReasoning('') 之外的钩子，这里不额外造状态
      break

    default:
      // 未知事件：忽略而不是抛。协议会演进，旧客户端不该因为多了一个事件就整条流崩掉。
      break
  }
}
