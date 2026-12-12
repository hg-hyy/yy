import { useSettings } from '../settings.js'

/** 上下文用量面板的估算项（服务端返回） */
export type ContextUsageItem = {
  key: string
  label: string
  tokens: number
  ratio: number
}

export type ContextUsageSnapshot = {
  capacityTokens: number
  usedTokens: number
  ratio: number
  note: string
  items: ContextUsageItem[]
}

export type ContextCapacity = {
  capacity: number
  min: number
  max: number
  estimated: boolean
}

const headers = (token?: string): Record<string, string> => {
  const h: Record<string, string> = { 'Content-Type': 'application/json' }
  if (token) {
    h.Authorization = `Bearer ${token}`
  }
  return h
}

const withOrigin = (path: string): string => {
  const origin = useSettings.getState().agentOrigin.trim()
  if (!origin) {
    throw new Error('未配置 Agent 宿主地址')
  }
  return `${origin.replace(/\/$/, '')}${path}`
}

/** 读全局容量。只有宿主模式可用；纯 API 模式调用方要兜底成默认值。 */
export const getContextCapacity = async (): Promise<ContextCapacity> => {
  const response = await fetch(withOrigin('/v1/context-capacity'), {
    headers: headers(useSettings.getState().agentToken || undefined),
    signal: AbortSignal.timeout(10_000),
  })
  if (!response.ok) {
    throw new Error(`读取容量失败（${response.status}）`)
  }
  return (await response.json()) as ContextCapacity
}

/** 写全局容量（存宿主 config.json，所有会话共享）。 */
export const setContextCapacity = async (capacity: number): Promise<{ capacity: number; note: string }> => {
  const response = await fetch(withOrigin('/v1/context-capacity'), {
    method: 'POST',
    headers: headers(useSettings.getState().agentToken || undefined),
    body: JSON.stringify({ capacity }),
    signal: AbortSignal.timeout(10_000),
  })
  if (!response.ok) {
    throw new Error(`保存容量失败（${response.status}）`)
  }
  return (await response.json()) as { capacity: number; note: string }
}

/**
 * 估算当前用量。只有"对话消息"由前端传全文（后端拿不到浏览器里的历史），
 * 其余四类不传 ⇒ 服务端用宿主的真实文本兜底。
 */
export const estimateContextUsage = async (messagesText: string): Promise<ContextUsageSnapshot> => {
  const response = await fetch(withOrigin('/v1/context-usage/estimate'), {
    method: 'POST',
    headers: headers(useSettings.getState().agentToken || undefined),
    body: JSON.stringify({ messages: messagesText }),
    signal: AbortSignal.timeout(10_000),
  })
  if (!response.ok) {
    throw new Error(`估算用量失败（${response.status}）`)
  }
  return (await response.json()) as ContextUsageSnapshot
}

/** 统一 meter：turn / context / tokens / cost / elapsed 一处看全（2026-12-09）。 */
export type UnifiedMeter = {
  at: string
  turn: {
    iterationsSeen: number
    maxIterations: number
    toolCalls: number
    maxToolCalls: number
    identicalBlocks: number
    limitBlocks: number
    sourceOps: number
    sourceChars: number
  }
  elapsedMs: number
  tokens: {
    input: number
    output: number
    total: number
    records: number
    cachedInput: number
    cacheReported: boolean
    models: string
    tags: string
    /** false = 程序化调用未开计量盒，不要把这时的 0 当成"没花钱" */
    active: boolean
  }
  cost: {
    micros: number
    budgetMicros: number
    capEnabled: boolean
    cacheDiscountMicros: number
    unpricedRecords: number
  }
  context: {
    capacityTokens: number
    estimated: boolean
    note: string
  }
}

/** 读统一 meter。与 /v1/usage 不同：这里是**当前 run** 的口径，不是进程累计。 */
export const getMeter = async (): Promise<UnifiedMeter> => {
  const response = await fetch(withOrigin('/v1/meter'), {
    headers: headers(useSettings.getState().agentToken || undefined),
    signal: AbortSignal.timeout(10_000),
  })
  if (!response.ok) {
    throw new Error(`读取 meter 失败（${response.status}）`)
  }
  return (await response.json()) as UnifiedMeter
}
