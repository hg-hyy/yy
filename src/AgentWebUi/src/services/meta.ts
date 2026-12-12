import { create } from 'zustand'
import { getAgentOrigin, getAgentToken, useSettings } from './settings.js'

/**
 * 宿主能力协商（2026-11-29）。
 *
 * <p>为什么要有：前端原来只能**猜**宿主支持什么。猜错的表现全是静默的——
 * 选择条点开一片空白、审批卡片永远等不到回执、工具执行期间页面像卡死。
 * 现在先问 `GET /meta`，按返回的 <c>capabilities</c> 决定渲染哪些入口，
 * 不支持的干脆不出现。</p>
 *
 * <p>约定：**拿不到 meta 时按"全支持"处理**。理由——老宿主没有 /meta，
 * 按"全否"会让现有部署整个瘫掉；而按"全支持"最多是回到改动前的行为。</p>
 */

export type AgentAuthMode = 'none' | 'shared' | 'identity'

export type AgentMeta = {
  name?: string
  protocol?: string
  protocolVersion?: number
  serverVersion?: string
  auth?: { mode?: AgentAuthMode; requiresToken?: boolean; loopbackOnly?: boolean }
  capabilities?: Record<string, boolean | string>
  limits?: { maxSessions?: number; approvalTimeoutSeconds?: number }
  features?: Record<string, boolean>
  endpoints?: string[]
}

type MetaState = {
  /** null = 还没问过（或问失败） */
  meta: AgentMeta | null
  loading: boolean
  /** 最后一次探测失败的原因（只在调试面板展示，不弹窗） */
  error: string | null
  refresh: () => Promise<void>
}

const authHeaders = (): Record<string, string> => {
  const token = getAgentToken()
  return token ? { Authorization: `Bearer ${token}` } : {}
}

/** 同一地址的并发探测合并成一次（App 挂载 + 设置变更可能同时触发）。 */
let inflight: { origin: string; task: Promise<AgentMeta | null> } | null = null

const probe = (origin: string): Promise<AgentMeta | null> => {
  if (inflight && inflight.origin === origin) return inflight.task

  // 用容器承接自身句柄：async IIFE 内部要比对"我是否仍是 inflight 的那一个"
  const holder: { task?: Promise<AgentMeta | null> } = {}
  const task = (async () => {
    try {
      const response = await fetch(`${origin.replace(/\/$/, '')}/meta`, {
        headers: authHeaders(),
        signal: AbortSignal.timeout(5_000),
      })
      if (!response.ok) return null
      return (await response.json()) as AgentMeta
    } catch {
      return null
    } finally {
      // 只清掉自己这一次（别把后来者的 pending 记录清掉）
      if (inflight?.task === holder.task) inflight = null
    }
  })()

  holder.task = task
  inflight = { origin, task }
  return task
}

export const useAgentMeta = create<MetaState>((set) => ({
  meta: null,
  loading: false,
  error: null,

  refresh: async () => {
    const origin = getAgentOrigin()
    if (!origin) {
      set({ meta: null, loading: false, error: null })
      return
    }

    set({ loading: true, error: null })
    const meta = await probe(origin)
    set({
      meta,
      loading: false,
      error: meta ? null : '宿主没有返回 /meta（可能是旧版本，按全支持处理）',
    })
  },
}))

/**
 * 某个能力是否可用。**未知一律 true**（见文件头：老宿主没有 /meta）。
 */
export const supports = (capability: string): boolean => {
  const value = useAgentMeta.getState().meta?.capabilities?.[capability]
  return value === undefined ? true : value === true || value === 'text-inline'
}

/** 宿主是否要求带令牌（未知 = 按"要"处理，宁可让用户去填）。 */
export const metaRequiresToken = (): boolean =>
  useAgentMeta.getState().meta?.auth?.requiresToken ?? Boolean(getAgentToken())

/** 设置里的宿主地址一变就重新探测。 */
export const refreshAgentMeta = () => useAgentMeta.getState().refresh()

// 地址/令牌变化 → 能力可能整组变化（换了一台宿主）
useSettings.subscribe((state, previous) => {
  if (state.agentOrigin !== previous.agentOrigin || state.agentToken !== previous.agentToken) {
    void refreshAgentMeta()
  }
})
