import { create } from 'zustand'
import { resolveAgentApproval, type AgentApprovalRequest } from '../api/agentClient.js'
import { useSettings } from '../settings.js'

/**
 * 审批面板状态（2026-11-21）。
 *
 * <p>审批**不是正文**：它既不该拼进 markdown，也不该随会话历史持久化——一条审批过期了
 * 就是过期了，下次打开页面还显示"待确认"只会让人点了个必然失败的回执。所以：
 * 只在内存里，按回答的消息 id 分组，刷新即清空。</p>
 *
 * <p>四种结局分开（`pending/approved/denied/expired/error`）：`expired` 是"没人回答超时"，
 * `error` 是"回执没送到"，**都不是用户拒绝**——界面上必须分开说，否则用户会以为是自己点错了。</p>
 */

export type ApprovalStatus = 'pending' | 'approved' | 'denied' | 'expired' | 'error'

export type ApprovalItem = AgentApprovalRequest & {
  status: ApprovalStatus
  /** 收到的时间（毫秒）；卡片用它算倒计时 */
  receivedAt: number
  /** 用户操作/超时的时间 */
  settledAt?: number
  /** 回执失败或过期时的说明 */
  message?: string
}

type ApprovalState = {
  byMessage: Record<string, ApprovalItem[]>
  add: (messageId: string, request: AgentApprovalRequest) => void
  /** 用户点「允许/拒绝」：先本地置态，再回执；回执失败改成 error 好让用户重试 */
  decide: (messageId: string, id: string, approved: boolean, feedback?: string) => Promise<void>
  /** 倒计时到点：本地置 expired（宿主的超时会更早，这里只是别让按钮一直可点） */
  expire: (messageId: string, id: string) => void
  /** 宿主报告错误（流中断）时把还在等待的审批标掉 */
  failMessage: (messageId: string, message: string) => void
  clear: (messageId: string) => void
}

const patch = (
  list: ApprovalItem[] | undefined,
  id: string,
  update: (item: ApprovalItem) => ApprovalItem
): ApprovalItem[] | undefined =>
  list?.map((item) => (item.id === id ? update(item) : item))

export const useApprovals = create<ApprovalState>((set, get) => ({
  byMessage: {},

  add: (messageId, request) =>
    set((state) => {
      const list = state.byMessage[messageId] ?? []
      // 同一 id 重复推送（重连/重放）不重复插入
      if (list.some((item) => item.id === request.id)) {
        return state
      }
      return {
        byMessage: {
          ...state.byMessage,
          [messageId]: [...list, { ...request, status: 'pending', receivedAt: Date.now() }],
        },
      }
    }),

  decide: async (messageId, id, approved, feedback) => {
    const current = get().byMessage[messageId]?.find((item) => item.id === id)
    // 已结束的审批不再回执：按钮此时应是禁用态，这里再兜一层
    if (!current || current.status !== 'pending') {
      return
    }

    set((state) => ({
      byMessage: {
        ...state.byMessage,
        [messageId]:
          patch(state.byMessage[messageId], id, (item) => ({
            ...item,
            status: approved ? 'approved' : 'denied',
            settledAt: Date.now(),
            message: undefined,
          })) ?? [],
      },
    }))

    const { agentOrigin, agentToken } = useSettings.getState()
    const origin = agentOrigin.trim()
    if (!origin) {
      return
    }

    try {
      const ok = await resolveAgentApproval(origin, agentToken.trim() || undefined, id, approved, feedback)
      if (!ok) {
        set((state) => ({
          byMessage: {
            ...state.byMessage,
            [messageId]:
              patch(state.byMessage[messageId], id, (item) => ({
                ...item,
                status: 'expired',
                message: 'stale',
              })) ?? [],
          },
        }))
      }
    } catch (error) {
      // ★★★ 2026-11-29(P2-33)：回执没送到 ⇒ **退回 pending 让用户重试**。
      //   旧实现直接标成终态 error：网络抖一下这条审批就再也点不动了，而宿主那边
      //   还在等（或已超时），用户只能重启页面。pending + message 既保留"没成功"的事实，
      //   又允许再点一次（按钮文案仍是允许/拒绝，不撒谎成"已提交"）。
      set((state) => ({
        byMessage: {
          ...state.byMessage,
          [messageId]:
            patch(state.byMessage[messageId], id, (item) => ({
              ...item,
              status: 'pending',
              settledAt: undefined,
              message: error instanceof Error ? error.message : String(error),
            })) ?? [],
        },
      }))
    }
  },

  expire: (messageId, id) =>
    set((state) => ({
      byMessage: {
        ...state.byMessage,
        [messageId]:
          patch(state.byMessage[messageId], id, (item) =>
            item.status === 'pending' ? { ...item, status: 'expired', settledAt: Date.now() } : item
          ) ?? [],
      },
    })),

  failMessage: (messageId, message) =>
    set((state) => ({
      byMessage: {
        ...state.byMessage,
        [messageId]: (state.byMessage[messageId] ?? []).map((item) =>
          item.status === 'pending'
            ? { ...item, status: 'error', settledAt: Date.now(), message }
            : item
        ),
      },
    })),

  clear: (messageId) =>
    set((state) => {
      if (!(messageId in state.byMessage)) {
        return state
      }
      const next = { ...state.byMessage }
      delete next[messageId]
      return { byMessage: next }
    }),
}))

/** 供非 React 代码（流式适配层）调用 */
export const addApproval = (messageId: string, request: AgentApprovalRequest) =>
  useApprovals.getState().add(messageId, request)

export const failApproval = (messageId: string, message: string) =>
  useApprovals.getState().failMessage(messageId, message)
