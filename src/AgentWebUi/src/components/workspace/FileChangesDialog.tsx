import { useEffect, useMemo, useState } from 'react'
import {
  listFileChanges,
  restoreFileChanges,
  type FileChange,
  type RestoreConflict,
} from '../../services/fileHistory.js'
import { Button } from '../base/Button.js'
import { Modal } from '../base/Modal.js'
import { showToast } from '../base/toastState.js'
import styles from './FileChangesDialog.module.css'

/**
 * 会话文件变更 / 回退（2026-12-08；冲突预检 2026-12-09）。
 *
 * <p>为什么要它：Web 是远程入口，用户在上面让 Agent 改坏了文件，此前没有任何自救手段——
 * 回退能力（`FileHistory`）只在桌面 UI 里有入口。这里把同一份能力接出来，语义完全一致。</p>
 *
 * <p>两段式确认：先列出会影响哪些文件（含"会话开始时不存在 ⇒ 回退即删除"的标记），
 * 用户点"回退这些文件"后**再**确认一次才发 POST。回退是写操作，确认不可绕过；
 * 服务端另有会话归属校验（fail-closed）。</p>
 *
 * <p>★ 跨会话冲突（G9）：列表里就标出"之后被别的会话改过"的文件；点回退时服务端**跳过**它们
 * 并返回冲突，界面进第三段确认——用户明确选"仍然覆盖"才带 `force=true` 重发。
 * 不把"跳过"说成"已全部退回"，也不静默覆盖别人的改动。</p>
 */
export const FileChangesDialog = ({
  sessionId,
  onClose,
}: {
  sessionId: string
  onClose: () => void
}) => {
  const [changes, setChanges] = useState<FileChange[]>([])
  const [conflictPaths, setConflictPaths] = useState<Set<string>>(new Set())
  const [conflicts, setConflicts] = useState<RestoreConflict[]>([])
  const [stage, setStage] = useState<'list' | 'confirm' | 'conflict'>('list')
  const [loading, setLoading] = useState(true)
  const [error, setError] = useState<string | null>(null)
  const [pending, setPending] = useState(false)

  useEffect(() => {
    let alive = true
    setLoading(true)
    setError(null)
    listFileChanges(sessionId)
      .then((body) => {
        if (!alive) {
          return
        }
        setChanges(body.changes ?? [])
        setConflictPaths(new Set((body.conflicts ?? []).map((item) => item.path)))
      })
      .catch((cause: unknown) => {
        if (!alive) {
          return
        }
        setError(cause instanceof Error ? cause.message : String(cause))
      })
      .finally(() => {
        if (alive) {
          setLoading(false)
        }
      })
    return () => {
      alive = false
    }
  }, [sessionId])

  const conflictCount = useMemo(
    () => changes.filter((change) => conflictPaths.has(change.path)).length,
    [changes, conflictPaths],
  )

  const restore = async (force = false) => {
    setPending(true)
    try {
      const result = await restoreFileChanges(sessionId, force)

      // ★ 默认回退跳过了冲突文件：进第三段确认，绝不把"跳过"当"完成"
      if (!force && (result.conflicts?.length ?? 0) > 0) {
        setConflicts(result.conflicts ?? [])
        setStage('conflict')
        return
      }

      if (result.errors?.length) {
        showToast(`回退了 ${result.restored} 个文件，${result.errors.length} 个失败`)
      } else {
        showToast(`已回退 ${result.restored} 个文件`)
      }
      onClose()
    } catch (cause) {
      showToast(cause instanceof Error ? cause.message : String(cause))
    } finally {
      setPending(false)
    }
  }

  return (
    <Modal
      title="文件改动与回退"
      closable
      onClose={onClose}
      footer={
        <>
          <Button variant="outlined" disabled={pending} onClick={onClose}>
            关闭
          </Button>
          {stage === 'list' && changes.length > 0 ? (
            <Button variant="outlined" disabled={pending} onClick={() => setStage('confirm')}>
              回退这些文件
            </Button>
          ) : null}
          {stage === 'confirm' ? (
            <>
              <Button variant="outlined" disabled={pending} onClick={() => setStage('list')}>
                取消
              </Button>
              <Button disabled={pending} onClick={() => void restore()}>
                {pending ? '回退中…' : '确认回退'}
              </Button>
            </>
          ) : null}
          {stage === 'conflict' ? (
            <>
              <Button variant="outlined" disabled={pending} onClick={onClose}>
                保留它们的改动
              </Button>
              <Button disabled={pending} onClick={() => void restore(true)}>
                {pending ? '覆盖中…' : '仍然覆盖'}
              </Button>
            </>
          ) : null}
        </>
      }
    >
      <div className={styles.body}>
        {loading ? <div className={styles.empty}>正在读取本次会话的改动…</div> : null}
        {error ? <div className={styles.error}>{error}</div> : null}
        {!loading && !error && changes.length === 0 ? (
          <div className={styles.empty}>这次会话没有留下可回退的文件改动。</div>
        ) : null}

        {changes.length > 0 && stage !== 'conflict' ? (
          <>
            <div className={styles.hint}>
              回退会把下面文件恢复到本次会话动手之前。每个文件回退前都会再留一份底，
              所以整批回退本身也能再撤销。
            </div>
            <ul className={styles.list}>
              {changes.map((change) => (
                <li key={change.path} className={styles.item}>
                  <div className={styles.path} title={change.path}>
                    {change.path}
                  </div>
                  <div className={styles.meta}>
                    {change.created ? (
                      <span className={styles.created}>会话新建 · 回退即删除</span>
                    ) : (
                      <span>回退到改动前</span>
                    )}
                    <span>{change.versions} 个版本</span>
                    {conflictPaths.has(change.path) ? (
                      <span className={styles.created}>之后被别的会话改过</span>
                    ) : null}
                  </div>
                </li>
              ))}
            </ul>
            {conflictCount > 0 ? (
              <div className={styles.warning}>
                其中 {conflictCount} 个文件在你要退到的版本之后被别的会话改过。
                直接回退会**跳过**它们，确认后才覆盖。
              </div>
            ) : null}
            {stage === 'confirm' ? (
              <div className={styles.confirm}>
                确认把 {changes.length} 个文件退回本次会话开始之前？
              </div>
            ) : null}
          </>
        ) : null}

        {stage === 'conflict' ? (
          <>
            <div className={styles.warning}>
              {conflicts.length} 个文件被别的会话改过，已**跳过**（没有覆盖）。要继续覆盖它们吗？
            </div>
            <ul className={styles.list}>
              {conflicts.map((item) => (
                <li key={item.path} className={styles.item}>
                  <div className={styles.path} title={item.path}>
                    {item.path}
                  </div>
                  <div className={styles.meta}>
                    <span className={styles.created}>{item.detail}</span>
                  </div>
                </li>
              ))}
            </ul>
            <div className={styles.confirm}>
              覆盖前会再留一份底，覆盖后仍可从文件历史找回。
            </div>
          </>
        ) : null}
      </div>
    </Modal>
  )
}
