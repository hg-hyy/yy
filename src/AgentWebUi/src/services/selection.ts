import { create } from 'zustand'
import { ApiError } from './api/client.js'
import { getAgentOrigin, getAgentToken } from './settings.js'

/**
 * 产品 / 版本 / 文档选择（2026-11-22）。
 *
 * <p>为什么需要：生成方案、用例、报告都要求"当前产品 + 版本 + 已选的 PRD/DS"，
 * 桌面版靠界面上的资源树提供这些；网页上没有资源树，模型只能回"请先选择需求文档"。
 * 这一层把桌面的那几步搬到页面上。</p>
 *
 * <p><b>选择随每条消息带给宿主</b>（`/v1/chat` 的 `selection` 字段），而不是只在
 * `/v1/selection` 里设一次：前端第一次发言时**还没有会话 id**（id 是发消息那一刻生成的），
 * 要求用户"先选再聊"会多一道无意义的门槛。宿主按会话落地，只覆盖显式传了的字段。</p>
 *
 * <p>选中值按工作区记在 localStorage：换工作区不会串（A 工作区的产品名在 B 工作区通常不存在，
 * 串过去只会得到一条"产品不存在"）；换浏览器要重选，与工作区选择一致。</p>
 */

const STORAGE_KEY = 'chat-demo:selection'

export type CatalogDoc = { id: string; name: string }

export type CatalogVersion = {
  number: string
  active: boolean
  prd: CatalogDoc[]
  ds: CatalogDoc[]
  plans: { id: string; name: string; status: string }[]
}

export type CatalogProduct = { name: string; versions: CatalogVersion[] }

export type SelectionPayload = {
  product: string
  version: string
  prd: string[]
  ds: string[]
  /** 测试方案（名称）：生成用例/脑图/报告的硬前置；空串＝未选 */
  plan: string
}

type Saved = Record<string, SelectionPayload>

type SelectionState = {
  workspace: string
  products: CatalogProduct[]
  product: string
  version: string
  prd: string[]
  ds: string[]
  plan: string
  loading: boolean
  error: string | null
  load: (workspace: string) => Promise<void>
  setProduct: (name: string) => void
  setVersion: (version: string) => void
  toggleDoc: (kind: 'prd' | 'ds', name: string) => void
  clearDocs: () => void
  /** 选测试方案（单选；传空串＝不选） */
  setPlan: (name: string) => void
  /** 当前选择（产品或版本为空时返回 null：宿主不接受半个选择） */
  payload: () => SelectionPayload | null
}

const readAll = (): Saved => {
  try {
    const raw = localStorage.getItem(STORAGE_KEY)
    if (!raw) return {}
    const parsed = JSON.parse(raw) as Saved
    return parsed && typeof parsed === 'object' ? parsed : {}
  } catch {
    return {}
  }
}

const writeOne = (workspace: string, value: SelectionPayload) => {
  if (!workspace) return
  try {
    const all = readAll()
    all[workspace] = value
    localStorage.setItem(STORAGE_KEY, JSON.stringify(all))
  } catch {
    // 隐私模式写不了：本次会话仍可用，只是刷新后要重选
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

/** 从目录里取某个产品的版本列表 */
const versionsOf = (products: CatalogProduct[], productName: string): CatalogVersion[] =>
  products.find((item) => item.name === productName)?.versions ?? []

/**
 * 目录请求的代次与取消（2026-11-29，P2-30）。
 * <p>快速切工作区时两个请求会并行返回，先发的那个可能后到 —— 旧实现直接 set，
 * 于是"界面显示 A 的产品、实际上下文是 B"。代次守卫：只有最新一次的结果才允许落地。</p>
 */
let loadSeq = 0
let loadAbort: AbortController | null = null

export const useSelection = create<SelectionState>((set, get) => ({
  workspace: '',
  products: [],
  product: '',
  version: '',
  prd: [],
  ds: [],
  plan: '',
  loading: false,
  error: null,

  load: async (workspace: string) => {
    const origin = base()
    if (!origin || !workspace) {
      set({ workspace, products: [], product: '', version: '', prd: [], ds: [], plan: '' })
      return
    }

    // 同一个工作区不重复拉（组件会因任何状态变化重渲染）
    if (get().workspace === workspace && get().products.length > 0) return

    // 新请求作废上一次：旧响应晚到也不许覆盖新选择
    const seq = ++loadSeq
    loadAbort?.abort()
    const controller = new AbortController()
    loadAbort = controller

    set({ workspace, loading: true, error: null })
    try {
      const response = await fetch(`${origin}/v1/catalog?workspace=${encodeURIComponent(workspace)}`, {
        headers: authHeaders(),
        signal: controller.signal,
      })
      if (seq !== loadSeq) return
      if (!response.ok) throw new ApiError('http', `读取产品目录失败（${response.status}）`, response.status)
      const body = (await response.json()) as { products?: CatalogProduct[] }
      if (seq !== loadSeq) return
      const products = body.products ?? []

      // 恢复该工作区上次的选择；找不到就退回第一个产品 + 它标记为 active（或第一个）的版本
      const saved = readAll()[workspace]
      const product = products.find((p) => p.name === saved?.product)?.name ?? products[0]?.name ?? ''
      const versions = versionsOf(products, product)
      const version =
        versions.find((v) => v.number === saved?.version)?.number ??
        versions.find((v) => v.active)?.number ??
        versions[0]?.number ??
        ''

      const docs = versions.find((v) => v.number === version)
      // 只保留仍然存在的文档（产品换版本、文档被删时不该带着幽灵选择去生成）
      const keep = (wanted: string[] | undefined, available: CatalogDoc[]) =>
        (wanted ?? []).filter((name) => available.some((doc) => doc.name === name))

      const prd = keep(saved?.prd, docs?.prd ?? [])
      const ds = keep(saved?.ds, docs?.ds ?? [])
      // 方案同理：已被删掉/换版本的方案不能留着，否则生成用例会拿到一个找不到的方案名
      const plan = (docs?.plans ?? []).some((item) => item.name === saved?.plan) ? (saved?.plan ?? '') : ''

      if (seq !== loadSeq) return
      set({ products, product, version, prd, ds, plan, loading: false })
    } catch (error) {
      // 被新请求取消 / 已过期：保持现状，不把"取消"显示成错误
      if (seq !== loadSeq || controller.signal.aborted) return
      set({
        loading: false, error: describe(error), products: [], product: '', version: '', prd: [], ds: [], plan: '',
      })
    }
  },

  setProduct: (name: string) => {
    const versions = versionsOf(get().products, name)
    const version = versions.find((v) => v.active)?.number ?? versions[0]?.number ?? ''
    // 换产品 = 换文档集合，旧选择一律清空（不清就会拿 A 产品的文档去生成 B 产品）
    set({ product: name, version, prd: [], ds: [], plan: '', error: null })
    writeOne(get().workspace, { product: name, version, prd: [], ds: [], plan: '' })
  },

  setVersion: (version: string) => {
    // 换版本同理：方案属于具体版本，跨版本拿着生成用例会用错基线
    set({ version, prd: [], ds: [], plan: '', error: null })
    const state = get()
    writeOne(state.workspace, { product: state.product, version, prd: [], ds: [], plan: '' })
  },

  toggleDoc: (kind, name) => {
    const current = kind === 'prd' ? get().prd : get().ds
    const next = current.includes(name) ? current.filter((item) => item !== name) : [...current, name]
    set(kind === 'prd' ? { prd: next } : { ds: next })

    const state = get()
    writeOne(state.workspace, {
      product: state.product,
      version: state.version,
      prd: state.prd,
      ds: state.ds,
      plan: state.plan,
    })
  },

  clearDocs: () => {
    set({ prd: [], ds: [] })
    const state = get()
    writeOne(state.workspace, {
      product: state.product, version: state.version, prd: [], ds: [], plan: state.plan,
    })
  },

  setPlan: (name: string) => {
    set({ plan: name })
    const state = get()
    writeOne(state.workspace, {
      product: state.product, version: state.version, prd: state.prd, ds: state.ds, plan: name,
    })
  },

  payload: () => {
    const { product, version, prd, ds, plan } = get()
    if (!product || !version) return null
    return { product, version, prd, ds, plan }
  },
}))

/** 取当前版本下的文档与方案清单（UI 渲染用） */
export const docsOf = (state: SelectionState): { prd: CatalogDoc[]; ds: CatalogDoc[]; plans: CatalogVersion['plans'] } => {
  const versions = versionsOf(state.products, state.product)
  const version = versions.find((v) => v.number === state.version)
  return { prd: version?.prd ?? [], ds: version?.ds ?? [], plans: version?.plans ?? [] }
}
