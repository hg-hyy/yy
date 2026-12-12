import { create } from 'zustand'

/**
 * 生成式 UI 卡片状态（2026-12-01）。
 *
 * <p>与审批同一套思路：卡片**不是正文**，不拼进 markdown、不随历史持久化
 * （刷新即清）。宿主在 `RenderUiCard` 工具被调用时推 `ui_card` 事件，
 * 这里按"回答的消息 id"分组，消息组件按组渲染。</p>
 *
 * <p><b>只接受五种形态</b>（table / checklist / metrics / timeline / markdown）：
 * 后端已经校验过，前端遇到不认识的 kind 直接跳过 —— 协议会演进，
 * 旧页面不该因为新卡片类型整条流崩掉。</p>
 */

export type UiCardKind = 'table' | 'checklist' | 'metrics' | 'timeline' | 'markdown'

export type UiCardItem = {
  /** 同一消息内自增，用作 key（宿主不保证给 id） */
  id: string
  kind: UiCardKind
  title: string
  /** 该形态的数据（宿主给的是 JSON 文本，这里保持字符串，渲染时再解析） */
  data: string
  receivedAt: number
}

type UiCardState = {
  byMessage: Record<string, UiCardItem[]>
  add: (messageId: string, kind: string, title: string, data: string) => void
  clear: (messageId: string) => void
}

const KNOWN: ReadonlySet<string> = new Set(['table', 'checklist', 'metrics', 'timeline', 'markdown'])

let seq = 0

export const useUiCards = create<UiCardState>((set) => ({
  byMessage: {},

  add: (messageId, kind, title, data) =>
    set((state) => {
      const shape = (kind ?? '').toLowerCase()
      if (!KNOWN.has(shape)) {
        return state // 不认识的形态：忽略，别白屏
      }
      const list = state.byMessage[messageId] ?? []
      return {
        byMessage: {
          ...state.byMessage,
          [messageId]: [
            ...list,
            {
              id: `card-${++seq}`,
              kind: shape as UiCardKind,
              title: title ?? '',
              data: data ?? '',
              receivedAt: Date.now(),
            },
          ],
        },
      }
    }),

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
export const addUiCard = (messageId: string, kind: string, title: string, data: string) =>
  useUiCards.getState().add(messageId, kind, title, data)
