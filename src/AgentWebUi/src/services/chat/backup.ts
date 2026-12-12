import { formatDate } from '../../utils/format.js'
import { deleteAgentSession } from '../api/agentClient.js'
import { getAgentOrigin, getAgentToken } from '../settings.js'
import * as db from './db.js'
import { replaceHistory, useChatStore } from './store.js'
import type { Session } from './types.js'

export { BackupError } from './history/errors.js'

// 导入、导出与全部删除串行处理，避免读取归档时数据被清空或两个替换事务交错。
let backupQueue: Promise<unknown> = Promise.resolve()

const enqueueBackup = <T>(run: () => Promise<T>): Promise<T> => {
  const task = backupQueue.then(run)
  backupQueue = task.catch(() => {})
  return task
}

const backupFileName = (date: Date) => `deepseek_data-${formatDate(date)}.zip`

/** 导出为历史会话导出格式的 ZIP，可再次导入。 */
export const exportHistory = (): Promise<{ name: string; blob: Blob }> =>
  enqueueBackup(async () => {
    // 列表和已加载内容保留导出开始时的快照；未打开的会话逐条读取，不填满详情缓存。
    const { sessions, sessionCache } = useChatStore.getState()
    async function* readSessions(): AsyncGenerator<Session> {
      for (const summary of sessions) {
        const session = Object.hasOwn(sessionCache, summary.id)
          ? sessionCache[summary.id]
          : await db.loadSession(summary.id)
        if (!session) {
          throw new Error(`History session disappeared during export: ${summary.id}`)
        }
        // 详情读取期间可能重命名，归档标题与开始时的列表保持一致。
        yield { ...session, ...summary }
      }
    }
    const { exportArchive } = await import('./history/exportArchive.js')
    const now = new Date()
    const blob = await exportArchive(readSessions())
    return { name: backupFileName(now), blob }
  })

/**
 * 确认覆盖后调用：先检查 ZIP 格式与版本，校验失败时保留正在生成的回答；
 * 通过后从 ZIP 流式写入暂存，成功才替换原有会话与图片原件。返回导入的会话数。
 */
export const importHistory = (file: File): Promise<number> =>
  enqueueBackup(async () => {
    const { checkArchiveFormat, importArchive } = await import('./history/importArchive.js')
    await checkArchiveFormat(file)
    const count = await replaceHistory(() => importArchive(file))
    // ★ 2026-11-29(P2-28)：导入的会话复用了归档里的 id，而宿主可能还留着这些 key 的
    //   旧对话（本地历史换了一份，宿主的记忆没换 ⇒ 模型带着"上一世"的上下文回答）。
    //   导入后把这些 key 在宿主侧清掉：宁可丢宿主侧上下文，也不能让两套历史对不上。
    await forgetHostSessions(useChatStore.getState().sessions.map((session) => session.id))
    return count
  })

/** 确认删除后调用：以空历史原子替换全部本地会话与附件，保留 API Key 和其他设置。 */
export const clearHistory = (): Promise<void> =>
  enqueueBackup(async () => {
    // 清空前先记下 id：宿主侧的历史也要一并清，否则"清空历史"之后模型还记得一切
    const ids = useChatStore.getState().sessions.map((session) => session.id)
    await replaceHistory(async () => {})
    await forgetHostSessions(ids)
  })

/** 尽力清掉宿主侧这些会话（不可达/409 只写日志，不打断本地操作）。 */
const forgetHostSessions = async (ids: string[]): Promise<void> => {
  const origin = getAgentOrigin()
  if (!origin || ids.length === 0) return

  const token = getAgentToken()
  await Promise.all(
    ids.map((id) =>
      deleteAgentSession(origin, token, id).catch((error) => {
        console.warn(`[chat] 宿主会话清理失败 ${id}`, error)
        return false
      })
    )
  )
}
