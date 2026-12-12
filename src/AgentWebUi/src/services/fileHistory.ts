import { ApiError } from './api/client.js'
import { getAgentOrigin, getAgentToken } from './settings.js'

/**
 * 文件历史 / 回退的宿主适配（2026-12-08）。
 *
 * <p>Web 用户在远程改坏了文件需要自救手段。这里只做两件事：列出当前会话改过的文件、
 * 一键退回会话动手之前。端点是 `GET/POST /v1/sessions/{key}/file-changes[…/restore]`，
 * 服务端按会话 key 显式过滤并校验归属 —— 前端**不**自己扫目录，也不传 sessionId。</p>
 *
 * <p>回退是写操作：真正的确认在 UI（`FileChangesDialog`），点下去才调这里的 restore。</p>
 */

export type FileChange = {
  /** 被备份文件的绝对路径 */
  path: string
  /** 会话动手之前的那个快照；回退就是退到它 */
  firstSnapshotId: string
  firstAt: string
  /** 会话开始时文件不存在 ⇒ 回退等于删除 */
  created: boolean
  versions: number
}

/** 一次回退的跨会话冲突（2026-12-09，G9）：目标版本之后被别的会话改过。 */
export type FileConflict = {
  kind: string
  detail: string
  latestSnapshotId?: string | null
  latestSession?: string | null
  latestAt?: string | null
}

export type FileChangeConflict = {
  path: string
  conflict: FileConflict
}

export type FileChangesResponse = {
  session: string
  count: number
  changes: FileChange[]
  /** 只含"之后被别的会话改过"的文件；点回退之前就要让用户看到 */
  conflicts?: FileChangeConflict[]
}

export type RestoreConflict = {
  path: string
  detail: string
  latestSession?: string | null
  latestAt?: string | null
  latestSnapshotId?: string | null
}

export type RestoreResult = {
  session: string
  restored: number
  errors: string[]
  /** 默认回退时被**跳过**的冲突文件；force=true 重发后为空 */
  conflicts?: RestoreConflict[]
}

const base = (): string => getAgentOrigin().replace(/\/$/, '')

const authHeaders = (): Record<string, string> => {
  const token = getAgentToken()
  return token ? { Authorization: `Bearer ${token}` } : {}
}

/**
 * @param key 宿主会话 key；前端的 session id 就是它（store 里以 `key: sessionId` 发送）。
 */
export const listFileChanges = async (key: string): Promise<FileChangesResponse> => {
  const response = await fetch(`${base()}/v1/sessions/${encodeURIComponent(key)}/file-changes`, {
    headers: authHeaders(),
  })
  if (!response.ok) {
    throw new ApiError('http', `读取文件改动失败（${response.status}）`, response.status)
  }
  return (await response.json()) as FileChangesResponse
}

/**
 * @param key 宿主会话 key；前端的 session id 就是它（store 里以 `key: sessionId` 发送）。
 * @param force 是否覆盖"之后被别的会话改过"的文件。默认 false —— 服务端会跳过它们并把
 *              冲突列回来，用户在弹窗里二次确认后才带 true 重发（2026-12-09，G9）。
 */
export const restoreFileChanges = async (key: string, force = false): Promise<RestoreResult> => {
  const suffix = force ? '?force=true' : ''
  const response = await fetch(
    `${base()}/v1/sessions/${encodeURIComponent(key)}/file-changes/restore${suffix}`,
    {
      method: 'POST',
      headers: authHeaders(),
    },
  )
  if (!response.ok) {
    throw new ApiError('http', `回退失败（${response.status}）`, response.status)
  }
  return (await response.json()) as RestoreResult
}
