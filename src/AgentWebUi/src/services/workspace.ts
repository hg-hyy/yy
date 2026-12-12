import { create } from 'zustand'
import { ApiError } from './api/client.js'
import { getAgentOrigin, getAgentToken } from './settings.js'

/**
 * 工作区选择（2026-11-21）。
 *
 * <p>「产物落哪」由用户自己选：服务端所有生成物都写在
 * `&lt;数据根&gt;\Workspaces\&lt;工作区&gt;\…` 下，选了哪个就落哪个。
 * 选择随每次 `/v1/chat` 以 `X-Workspace` 头带给宿主，**不写服务端全局状态** ——
 * 团队共用一个宿主时，A 切工作区不会把 B 的产物也带走。</p>
 *
 * <p>选中值存 localStorage：刷新页面不用重选；换了浏览器就要重选一次（各人各自的）。</p>
 */

const STORAGE_KEY = 'chat-demo:workspace'

export type WorkspaceProduct = { name: string; versions: string[] }

export type WorkspaceSummary = {
  name: string
  path: string
  exists: boolean
  products: WorkspaceProduct[]
}

type WorkspaceState = {
  items: WorkspaceSummary[]
  root: string | null
  active: string
  loading: boolean
  error: string | null
  refresh: () => Promise<void>
  select: (name: string) => void
  create: (name: string) => Promise<{ ok: boolean; message?: string }>
}

const readSaved = (): string => {
  try {
    return localStorage.getItem(STORAGE_KEY) ?? ''
  } catch {
    return ''
  }
}

const save = (name: string) => {
  try {
    if (name) localStorage.setItem(STORAGE_KEY, name)
    else localStorage.removeItem(STORAGE_KEY)
  } catch {
    // 隐私模式写不了，忽略：本次会话仍可用
  }
}

const authHeaders = (): Record<string, string> => {
  const token = getAgentToken()
  return token ? { Authorization: `Bearer ${token}` } : {}
}

const base = (): string => getAgentOrigin().replace(/\/$/, '')

const describe = (error: unknown): string => {
  if (error instanceof ApiError) return error.message
  return error instanceof Error ? error.message : String(error)
}

/** 工作区列表请求的代次与取消：快速刷新/切工作区时旧响应不许覆盖新结果（P2-30）。 */
let refreshSeq = 0
let refreshAbort: AbortController | null = null

export const useWorkspace = create<WorkspaceState>((set, get) => ({
  items: [],
  root: null,
  active: readSaved(),
  loading: false,
  error: null,

  refresh: async () => {
    const origin = base()
    if (!origin) {
      set({ items: [], root: null })
      return
    }
    const seq = ++refreshSeq
    refreshAbort?.abort()
    const controller = new AbortController()
    refreshAbort = controller

    set({ loading: true, error: null })
    try {
      const response = await fetch(`${origin}/v1/workspaces`, {
        headers: authHeaders(),
        signal: controller.signal,
      })
      if (seq !== refreshSeq) return
      if (!response.ok) throw new ApiError('http', `读取工作区失败（${response.status}）`, response.status)
      const body = (await response.json()) as { root?: string | null; current?: string | null; items?: WorkspaceSummary[] }
      if (seq !== refreshSeq) return
      const items = body.items ?? []
      const active = get().active
      // 优先级：本浏览器上次选的 > 服务端当前工作区 > 列表第一个。
      // 首次打开不该随机落到字母序第一个（那是"我明明选的是高桥"的经典来源）。
      const known = (name: string | null | undefined) => !!name && items.some((item) => item.name === name)
      const resolved = known(active) ? active : known(body.current) ? body.current! : (items[0]?.name ?? '')
      if (resolved !== active) save(resolved)
      if (seq !== refreshSeq) return
      set({ items, root: body.root ?? null, active: resolved, loading: false })
    } catch (error) {
      if (seq !== refreshSeq || controller.signal.aborted) return
      set({ loading: false, error: describe(error) })
    }
  },

  select: (name: string) => {
    save(name)
    set({ active: name })
  },

  create: async (name: string) => {
    const origin = base()
    if (!origin) return { ok: false, message: '还没配置 Agent 宿主地址' }
    const trimmed = name.trim()
    if (!trimmed) return { ok: false, message: '工作区名称不能为空' }

    try {
      const response = await fetch(`${origin}/v1/workspaces`, {
        method: 'POST',
        headers: { ...authHeaders(), 'Content-Type': 'application/json' },
        body: JSON.stringify({ name: trimmed }),
      })
      if (!response.ok) {
        const raw = await response.text().catch(() => '')
        let message = raw || `新建失败（${response.status}）`
        try {
          const parsed = JSON.parse(raw) as { error?: string }
          if (parsed.error) message = parsed.error
        } catch {
          // 非 JSON 保持原文
        }
        return { ok: false, message }
      }
      await get().refresh()
      get().select(trimmed)
      return { ok: true }
    } catch (error) {
      return { ok: false, message: describe(error) }
    }
  },
}))

/** 请求头用：当前选中的工作区（空字符串＝不带头，回落服务端全局配置） */
export const getActiveWorkspace = (): string => useWorkspace.getState().active
