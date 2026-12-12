import { useCallback, useEffect, useMemo, useState } from 'react'
import { ApiError } from '../../services/api/client.js'
import { getAgentOrigin, getAgentToken } from '../../services/settings.js'
import { useSelection } from '../../services/selection.js'
import { useWorkspace } from '../../services/workspace.js'
import { Button } from '../base/Button.js'
import { Modal } from '../base/Modal.js'
import styles from './CaseBrowser.module.css'

/**
 * 用例查看器（2026-11-22）。
 *
 * <p>为什么需要：生成完的用例是一个 65 KB 的 JSON，人和模型都只能"念文件"。
 * 团队抽检时要看的是"这条用例在第几步断言什么"，所以这里直接渲染结构化步骤，
 * 顺便把生成时那堆元数据（功能模块/优先级/用例编号）摊开。</p>
 *
 * <p>只读：查看与抽检。执行仍要回桌面产品（宿主里没有执行引擎，
 * 执行链在 <c>TestRunViewModel</c> 里且与 UI 渲染强耦合）。</p>
 */

type CaseSet = {
  id: string
  name: string
  count: number
  file: string
  modified: string | null
  /** 这条用例集实际所在的产品/版本（可能是"整个工作区"扫出来的，和选择条不一致） */
  product?: string
  version?: string
}

type CaseStep = { n: number; action: string; expected: string; tool: string; status: string }

type CaseItem = {
  index: number
  name: string
  displayName: string
  meta: Record<string, string>
  steps: CaseStep[]
}

type CaseDetail = {
  id: string
  name: string
  description: string
  count: number
  modified: string | null
  items: CaseItem[]
}

const authHeaders = (): Record<string, string> => {
  const token = getAgentToken()
  return token ? { Authorization: `Bearer ${token}` } : {}
}

const base = (): string => getAgentOrigin().replace(/\/$/, '')

const describe = (error: unknown): string =>
  error instanceof ApiError ? error.message : error instanceof Error ? error.message : String(error)

export const CaseBrowser = ({ onClose }: { onClose: () => void }) => {
  const workspace = useWorkspace((state) => state.active)
  const product = useSelection((state) => state.product)
  const version = useSelection((state) => state.version)

  const [sets, setSets] = useState<CaseSet[]>([])
  const [selected, setSelected] = useState('')
  const [detail, setDetail] = useState<CaseDetail | null>(null)
  const [expanded, setExpanded] = useState<Record<number, boolean>>({})
  const [loading, setLoading] = useState(false)
  const [error, setError] = useState<string | null>(null)
  /** 当前列表是不是"整个工作区"扫出来的（选择条那组产品/版本下没有用例时） */
  const [wholeWorkspace, setWholeWorkspace] = useState(false)

  /** 选择条那组产品/版本 */
  const query = useMemo(() => {
    const p = new URLSearchParams()
    if (workspace) p.set('workspace', workspace)
    if (product) p.set('product', product)
    if (version) p.set('version', version)
    return p.toString()
  }, [workspace, product, version])

  /** 整个工作区（诊断"是不是选错产品/版本了"，以及兜底展示） */
  const allQuery = useMemo(() => {
    const p = new URLSearchParams()
    if (workspace) p.set('workspace', workspace)
    p.set('all', '1')
    return p.toString()
  }, [workspace])

  const selectedSet = useMemo(() => sets.find((item) => item.id === selected), [sets, selected])

  const loadSets = useCallback(async () => {
    const origin = base()
    if (!origin || !workspace) return
    setLoading(true)
    setError(null)
    try {
      const read = async (qs: string) => {
        const response = await fetch(`${origin}/v1/cases?${qs}`, { headers: authHeaders() })
        if (!response.ok) throw new ApiError('http', `读取用例集失败（${response.status}）`, response.status)
        const body = (await response.json()) as { items?: CaseSet[] }
        return body.items ?? []
      }

      // ★ 2026-11-22：先按用户选的产品/版本查；查不到就退到"整个工作区"再查一遍。
      //   只查前者的话，一旦选择条没对齐（产品/版本残留、目录被改名），
      //   磁盘上明明有用例却显示"还没有用例" —— 用户看到的结论是"根本没生成"。
      let items = await read(query)
      let whole = false
      if (items.length === 0 && (product || version)) {
        items = await read(allQuery)
        whole = items.length > 0
      }

      setWholeWorkspace(whole)
      setSets(items)
      // 保留当前选择；没有就选第一个（最近修改的排前面由后端顺序决定）
      setSelected((prev) => (items.some((x) => x.id === prev) ? prev : (items[0]?.id ?? '')))
    } catch (e) {
      setError(describe(e))
    } finally {
      setLoading(false)
    }
  }, [query, allQuery, workspace, product, version])

  useEffect(() => {
    void loadSets()
  }, [loadSets])

  // 详情按**这条用例集自己的**产品/版本去取（否则"全工作区"里点开别人家的集就 404）
  const detailQuery = useMemo(() => {
    const p = new URLSearchParams()
    if (workspace) p.set('workspace', workspace)
    if (selectedSet?.product) p.set('product', selectedSet.product)
    if (selectedSet?.version) p.set('version', selectedSet.version)
    return p.toString()
  }, [workspace, selectedSet])

  useEffect(() => {
    if (!selected) {
      setDetail(null)
      return
    }
    let cancelled = false
    const run = async () => {
      const origin = base()
      if (!origin) return
      setLoading(true)
      setError(null)
      try {
        const response = await fetch(`${origin}/v1/cases/${encodeURIComponent(selected)}?${detailQuery}`, {
          headers: authHeaders(),
        })
        if (!response.ok) throw new ApiError('http', `读取用例详情失败（${response.status}）`, response.status)
        const body = (await response.json()) as CaseDetail
        if (!cancelled) {
          setDetail(body)
          setExpanded({})
        }
      } catch (e) {
        if (!cancelled) setError(describe(e))
      } finally {
        if (!cancelled) setLoading(false)
      }
    }
    void run()
    return () => {
      cancelled = true
    }
  }, [selected, detailQuery])

  return (
    <Modal
      title="测试用例"
      className={styles.modal}
      onClose={onClose}
      footer={
        <>
          <Button variant="outlined" onClick={() => void loadSets()} disabled={loading}>
            刷新
          </Button>
          <Button onClick={onClose}>关闭</Button>
        </>
      }
    >
      <div className={styles.wrap}>
        {!workspace ? <div className={styles.hint}>先在左侧选一个工作区。</div> : null}

        {sets.length > 0 ? (
          <div className={styles.row}>
            <span className={styles.label}>用例集</span>
            <select
              className={styles.select}
              value={selected}
              onChange={(event) => setSelected(event.target.value)}
            >
              {sets.map((item) => (
                <option key={item.id} value={item.id}>
                  {item.name}（{item.count} 条）
                  {wholeWorkspace && item.product ? ` · ${item.product}/${item.version}` : ''}
                </option>
              ))}
            </select>
            {detail?.modified ? <span className={styles.meta}>{detail.modified}</span> : null}
          </div>
        ) : null}

        {wholeWorkspace ? (
          <div className={styles.hint}>
            当前选择（{product || '未选产品'} / {version || '未选版本'}）下没有用例；
            下面列出的是整个工作区里的 {sets.length} 个用例集，点开可看步骤。
            要跑这批，先把左侧的产品/版本切到「{selectedSet?.product ?? '—'} / {selectedSet?.version ?? '—'}」。
          </div>
        ) : null}

        {error ? <div className={styles.error}>{error}</div> : null}
        {loading ? <div className={styles.hint}>读取中…</div> : null}

        {!loading && !error && workspace && sets.length === 0 ? (
          <div className={styles.hint}>
            这个工作区里还没有任何用例。
            {product && version ? `查的位置是「${product} / ${version}」，也扫过工作区其它产品/版本。` : ''}
            先在对话里让它生成一批，生成完点「刷新」。
          </div>
        ) : null}

        {detail ? (
          <div className={styles.list}>
            {detail.items.map((item) => {
              const open = expanded[item.index] ?? false
              const metaEntries = Object.entries(item.meta).filter(([, value]) => value && value !== '[]')
              return (
                <div key={item.index} className={styles.case}>
                  <button
                    type="button"
                    className={styles.caseHead}
                    onClick={() => setExpanded((prev) => ({ ...prev, [item.index]: !open }))}
                  >
                    <span className={styles.no}>{item.index}</span>
                    <span className={styles.caseName}>{item.displayName || item.name}</span>
                    <span className={styles.count}>{item.steps.length} 步</span>
                    <span className={styles.chevron}>{open ? '▾' : '▸'}</span>
                  </button>

                  {open ? (
                    <div className={styles.caseBody}>
                      {metaEntries.length > 0 ? (
                        <div className={styles.metaGrid}>
                          {metaEntries.map(([key, value]) => (
                            <div key={key} className={styles.metaCell}>
                              <span className={styles.metaKey}>{key}</span>
                              <span className={styles.metaValue}>{value}</span>
                            </div>
                          ))}
                        </div>
                      ) : null}

                      <table className={styles.steps}>
                        <thead>
                          <tr>
                            <th style={{ width: 36 }}>#</th>
                            <th>动作</th>
                            <th>预期</th>
                            <th style={{ width: 130 }}>工具</th>
                          </tr>
                        </thead>
                        <tbody>
                          {item.steps.map((step) => (
                            <tr key={step.n}>
                              <td>{step.n}</td>
                              <td className={styles.action}>{step.action}</td>
                              <td className={styles.expected}>{step.expected}</td>
                              <td className={styles.tool}>{step.tool}</td>
                            </tr>
                          ))}
                        </tbody>
                      </table>
                    </div>
                  ) : null}
                </div>
              )
            })}
          </div>
        ) : null}
      </div>
    </Modal>
  )
}
