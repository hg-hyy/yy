import { useEffect, useState } from 'react'
import { useWorkspace } from '../../services/workspace.js'
import { Button } from '../base/Button.js'
import { Modal } from '../base/Modal.js'
import styles from './WorkspaceBar.module.css'

/**
 * 工作区选择条（2026-11-21）。
 *
 * <p>放在侧栏「新对话」下面：选哪个，产物就落哪个目录
 * （`&lt;数据根&gt;\Workspaces\&lt;工作区&gt;\…`），目录在资源管理器里能直接打开。</p>
 *
 * <p>选择**只影响本浏览器**（存 localStorage + 随请求带 `X-Workspace` 头），
 * 所以同事之间互不干扰；工作区目录本身是全组共享的。</p>
 */
export const WorkspaceBar = () => {
  const items = useWorkspace((state) => state.items)
  const active = useWorkspace((state) => state.active)
  const root = useWorkspace((state) => state.root)
  const error = useWorkspace((state) => state.error)
  const loading = useWorkspace((state) => state.loading)
  const refresh = useWorkspace((state) => state.refresh)
  const select = useWorkspace((state) => state.select)
  const create = useWorkspace((state) => state.create)

  const [creating, setCreating] = useState(false)
  const [draft, setDraft] = useState('')
  const [pending, setPending] = useState(false)
  const [createError, setCreateError] = useState<string | null>(null)

  useEffect(() => {
    void refresh()
  }, [refresh])

  const submit = async () => {
    setPending(true)
    setCreateError(null)
    try {
      const result = await create(draft)
      if (result.ok) {
        setCreating(false)
        setDraft('')
      } else {
        setCreateError(result.message ?? '新建失败')
      }
    } finally {
      setPending(false)
    }
  }

  return (
    <div className={styles.wrap}>
      <div className={styles.row}>
        <span className={styles.label}>工作区</span>
        <select
          className={styles.select}
          value={active}
          disabled={loading && items.length === 0}
          onChange={(event) => select(event.target.value)}
          title={items.find((item) => item.name === active)?.path ?? root ?? ''}
        >
          {items.length === 0 ? <option value="">（暂无工作区）</option> : null}
          {items.map((item) => (
            <option key={item.name} value={item.name}>
              {item.name}
            </option>
          ))}
        </select>
        <button
          type="button"
          className={styles.add}
          title="新建工作区"
          onClick={() => {
            setCreateError(null)
            setCreating(true)
          }}
        >
          +
        </button>
      </div>
      {active ? <div className={styles.path}>{items.find((item) => item.name === active)?.path ?? ''}</div> : null}
      {error ? <div className={styles.error}>{error}</div> : null}

      {creating ? (
        <Modal
          title="新建工作区"
          onClose={() => {
            if (!pending) setCreating(false)
          }}
          footer={
            <>
              <Button variant="outlined" disabled={pending} onClick={() => setCreating(false)}>
                取消
              </Button>
              <Button disabled={pending} onClick={() => void submit()}>
                {pending ? '创建中…' : '创建'}
              </Button>
            </>
          }
        >
          <div className={styles.form}>
            <input
              autoFocus
              className={styles.input}
              value={draft}
              placeholder="例如：高桥 / 现场-A 柜"
              onChange={(event) => setDraft(event.target.value)}
              onKeyDown={(event) => {
                if (event.key === 'Enter' && !pending) void submit()
              }}
            />
            <div className={styles.hint}>
              目录建在 <code>{root ? `${root}\\${draft.trim() || '<名称>'}` : '<数据根>\\Workspaces\\<名称>'}</code>
              ，全组可见；你选中的是哪一个，产物就落哪一个。
            </div>
            {createError ? <div className={styles.error}>{createError}</div> : null}
          </div>
        </Modal>
      ) : null}
    </div>
  )
}
