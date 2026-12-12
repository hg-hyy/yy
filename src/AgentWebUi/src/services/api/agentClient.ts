import { addApproval, failApproval } from '../chat/approvals.js'
import { addUiCard } from '../chat/uiCards.js'
import { ApiError } from './client.js'
import { readServerSentEvents } from './sse.js'
import type { MessageParam, MessageStreamEvent } from './types.js'

/**
 * TestStudio Agent 宿主的协议适配（2026-11-21）。
 *
 * <p>宿主（`Agent.Web.AgentWebHost`）给的是最小 SSE 契约，不是 Anthropic Messages：
 *
 * ```
 * event: chunk              data: {"text":"…"}
 * event: approval_required  data: {"Id","ToolName","Headline","Content","IsCommand","Language","Warning","TimeoutSeconds"}
 * event: done               data: {"key","sessions"}
 * event: error              data: {"message"}
 * ```
 *
 * <p>这里把它翻译成产品内部已在用的 `MessageStreamEvent`，所以渲染/状态机一行都不用改：
 * `chunk → content_block_delta`、`done → message_stop`；**审批不翻译**——它不是正文，
 * 直接进审批面板（`services/chat/approvals.ts`），由用户点「允许/拒绝」再 POST 回去。
 */

/** 宿主推来的一条审批请求（字段是 PascalCase，容错读 camelCase） */
export type AgentApprovalRequest = {
  id: string
  toolName: string
  headline: string
  content: string
  isCommand: boolean
  language: string
  warning: string
  timeoutSeconds: number
}

type RawApproval = Record<string, unknown>

const pick = (raw: RawApproval, ...keys: string[]): unknown => {
  for (const key of keys) {
    if (raw[key] !== undefined && raw[key] !== null) {
      return raw[key]
    }
  }
  return undefined
}

const asString = (value: unknown, fallback = ''): string =>
  typeof value === 'string' ? value : fallback

/** 归一化：字段名的大小写不参与判断，缺字段一律给安全默认值 */
export const toApprovalRequest = (raw: unknown): AgentApprovalRequest | null => {
  if (typeof raw !== 'object' || raw === null) {
    return null
  }
  const record = raw as RawApproval
  const id = asString(pick(record, 'Id', 'id'))
  if (!id) {
    return null
  }
  const timeout = Number(pick(record, 'TimeoutSeconds', 'timeoutSeconds') ?? 120)
  return {
    id,
    toolName: asString(pick(record, 'ToolName', 'toolName'), 'unknown'),
    headline: asString(pick(record, 'Headline', 'headline'), 'Agent 申请调用工具'),
    content: asString(pick(record, 'Content', 'content')),
    isCommand: pick(record, 'IsCommand', 'isCommand') === true,
    language: asString(pick(record, 'Language', 'language'), 'text'),
    warning: asString(pick(record, 'Warning', 'warning')),
    timeoutSeconds: Number.isFinite(timeout) && timeout > 0 ? timeout : 120,
  }
}

export type AgentStreamOptions = {
  origin: string
  token?: string
  /** 会话键：宿主按它隔离 Agent 实例（同一键的第二轮会带上下文） */
  key: string
  /** 用于把审批挂到这条回答上 */
  messageId: string
  text: string
  /** 当前选中的工作区：决定产物落哪个目录（宿主按会话隔离，不写全局） */
  workspace?: string
  /**
   * 产品 / 版本 / 文档选择（2026-11-22）。
   *
   * <p>随每条消息带给宿主，而不是只在 `/v1/selection` 设一次：前端第一次发言时还没有会话 id
   * （id 是发消息那一刻生成的），要求"先选再聊"会多一道无意义的门槛。</p>
   */
  selection?: { product: string; version: string; prd: string[]; ds: string[]; plan?: string }
  signal: AbortSignal
}

/**
 * 工作区名进请求头**必须百分号编码**（2026-11-23）。
 *
 * <p>HTTP 头只允许 ISO-8859-1；把中文工作区名（如「高桥」）直接塞进 `X-Workspace`，
 * 浏览器的 fetch 会在**发出请求之前**就抛出
 * <c>Failed to read the 'headers' property from 'RequestInit': String contains non ISO-8859-1 code point</c>
 * —— 页面上看到的是"发不出去"，很容易被当成服务端挂了。</p>
 *
 * <p>宿主侧按 `Uri.UnescapeDataString` 解回来；纯 ASCII 名字编码后不变，所以选英文工作区照旧。</p>
 */
const workspaceHeader = (workspace: string | undefined): Record<string, string> =>
  workspace ? { 'X-Workspace': encodeURIComponent(workspace) } : {}

const authHeaders = (token?: string): Record<string, string> =>
  token ? { Authorization: `Bearer ${token}` } : {}

/**
 * 把宿主的 SSE 翻译成内部事件流。审批请求作为副作用进审批面板，不混进正文。
 * 宿主返回错误（未初始化/鉴权失败）时抛 `ApiError`，与 Anthropic 通道的错误语义一致。
 */
export async function* streamAgentEvents(
  options: AgentStreamOptions
): AsyncGenerator<MessageStreamEvent> {
  const { origin, token, key, messageId, text, workspace, selection, signal } = options
  const response = await fetch(`${origin.replace(/\/$/, '')}/v1/chat`, {
    method: 'POST',
    headers: {
      ...authHeaders(token),
      ...workspaceHeader(workspace),
      'Content-Type': 'application/json',
      Accept: 'text/event-stream',
    },
    // selection 只在选了产品/版本时带；没选就不带（宿主保持会话里原有的选择）
    body: JSON.stringify({ key, text, stream: true, ...(selection ? { selection } : {}) }),
    signal,
  })

  if (!response.ok) {
    const raw = await response.text().catch(() => '')
    let message = raw || response.statusText
    try {
      const body: unknown = JSON.parse(raw)
      const error = (body as { error?: unknown })?.error
      if (typeof error === 'string') {
        message = error
      }
    } catch {
      // 非 JSON 保持原文
    }
    throw new ApiError('http', message, response.status)
  }

  const contentType = response.headers.get('Content-Type') ?? ''
  if (!response.body || !contentType.includes('text/event-stream')) {
    throw new ApiError('protocol', '宿主没有返回 text/event-stream')
  }

  let started = false
  const index = 0

  for await (const { event, data } of readServerSentEvents(response.body, signal)) {
    let payload: unknown
    try {
      payload = JSON.parse(data)
    } catch {
      continue
    }

    if (event === 'chunk') {
      const chunk = asString((payload as { text?: unknown })?.text)
      if (!started) {
        started = true
        yield {
          type: 'content_block_start',
          index,
          content_block: { type: 'text', text: '' },
        }
      }
      if (chunk) {
        yield { type: 'content_block_delta', index, delta: { type: 'text_delta', text: chunk } }
      }
      continue
    }

    if (event === 'approval_required') {
      const request = toApprovalRequest(payload)
      if (request) {
        addApproval(messageId, request)
      }
      continue
    }

    if (event === 'error') {
      const message = asString((payload as { message?: unknown })?.message, '宿主返回了错误')
      failApproval(messageId, message)
      throw new ApiError('stream', message)
    }

    if (event === 'ui_card') {
      // 生成式 UI 卡片（2026-12-01）：宿主在 RenderUiCard 工具被调用时推一条。
      // 与审批一样是**旁路**：不进正文、不影响 message_stop。
      const card = payload as { kind?: unknown; title?: unknown; data?: unknown }
      addUiCard(messageId, asString(card?.kind), asString(card?.title), asString(card?.data))
      continue
    }

    if (event === 'done') {
      if (started) {
        yield { type: 'content_block_stop', index }
      }
      yield { type: 'message_stop' }
      return
    }
  }

  // 流在没有 done 的情况下结束：按中断处理（与 Anthropic 通道一致）
  throw new ApiError('interrupted', '')
}

/** 审批回执。返回 false ＝ 这条审批已失效（超时/已答复/连接已断），前端要照实提示。 */
export const resolveAgentApproval = async (
  origin: string,
  token: string | undefined,
  id: string,
  approved: boolean,
  /** 打回意见（方案审核用）：会进 HumanDecision.Feedback，模型据此重写 */
  feedback?: string
): Promise<boolean> => {
  const response = await fetch(
    `${origin.replace(/\/$/, '')}/v1/approvals/${encodeURIComponent(id)}`,
    {
      method: 'POST',
      headers: { ...authHeaders(token), 'Content-Type': 'application/json' },
      body: JSON.stringify(feedback ? { approved, feedback } : { approved }),
      // ★ 2026-11-29(P2-33)：**必须有超时**。旧实现没有，宿主半开连接时 fetch 会一直挂着，
      //   卡片停在 posting 状态、按钮永久禁用（用户以为"点了没反应"）。15s 足够本机/内网一次回执。
      signal: AbortSignal.timeout(15_000),
    }
  )
  return response.ok
}

/**
 * 删除宿主的会话（同时释放它在宿主侧的历史与资源）。
 * <p>本地 IndexedDB 与宿主是两套历史：只删本地会让宿主继续保留上下文，
 * 下次用同一个 key 就直接"继承"旧对话（2026-11-29，P2-28）。</p>
 * <p>返回 false ＝ 宿主拒绝（例如这一轮还在跑，409）或不可达——调用方只需记日志，不阻塞本地删除。</p>
 */
export const deleteAgentSession = async (
  origin: string,
  token: string | undefined,
  key: string
): Promise<boolean> => {
  const response = await fetch(
    `${origin.replace(/\/$/, '')}/v1/sessions/${encodeURIComponent(key)}`,
    { method: 'DELETE', headers: authHeaders(token), signal: AbortSignal.timeout(10_000) }
  )
  return response.ok
}

/** 把请求参数压成一句话：宿主自己维护历史，只送本轮提问 */
export const lastUserText = (messages: MessageParam[]): string => {
  for (let i = messages.length - 1; i >= 0; i--) {
    const message = messages[i]
    if (message.role !== 'user') {
      continue
    }
    if (typeof message.content === 'string') {
      return message.content
    }
    return message.content
      .filter((block): block is { type: 'text'; text: string } => block.type === 'text')
      .map((block) => block.text)
      .join('\n')
  }
  return ''
}
