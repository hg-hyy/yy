import { useEffect, useMemo, useState } from 'react'
import { docsOf, useSelection } from '../../services/selection.js'
import { useWorkspace } from '../../services/workspace.js'
import { useAgentMeta } from '../../services/meta.js'
import { Button } from '../base/Button.js'
import { Modal } from '../base/Modal.js'
import styles from './SelectionBar.module.css'

/**
 * 产品 / 版本 / 文档选择条（2026-11-22）。
 *
 * <p>放在工作区条下面：先选工作区（产物落哪），再选产品/版本/文档（拿什么材料生成）。
 * 这三样齐了，网页上的「生成测试方案」才跑得通 —— 桌面版一直是靠资源树提供它们的。</p>
 *
 * <p>选择随每条消息带给宿主（`/v1/chat` 的 `selection`），按会话落地；
 * 页面刷新后从 localStorage 恢复，不会每句话都要重选。</p>
 */
export const SelectionBar = () => {
  const workspace = useWorkspace((state) => state.active)
  const load = useSelection((state) => state.load)
  const products = useSelection((state) => state.products)
  const product = useSelection((state) => state.product)
  const version = useSelection((state) => state.version)
  const prd = useSelection((state) => state.prd)
  const ds = useSelection((state) => state.ds)
  const plan = useSelection((state) => state.plan)
  const loading = useSelection((state) => state.loading)
  const error = useSelection((state) => state.error)
  const setProduct = useSelection((state) => state.setProduct)
  const setVersion = useSelection((state) => state.setVersion)
  const toggleDoc = useSelection((state) => state.toggleDoc)
  const clearDocs = useSelection((state) => state.clearDocs)
  const setPlan = useSelection((state) => state.setPlan)

  const [picking, setPicking] = useState(false)

  // ★ 2026-11-29（能力协商）：宿主没装配存储（或明确声明不支持选择）时整条不渲染。
  //   以前是"点开一片空白"，用户以为页面坏了；现在入口干脆不出现。
  const selectionSupported = useAgentMeta((state) => {
    const value = state.meta?.capabilities?.selection
    return value === undefined ? true : value === true
  })

  useEffect(() => {
    void load(workspace)
  }, [load, workspace])

  const versions = useMemo(
    () => products.find((item) => item.name === product)?.versions ?? [],
    [products, product]
  )

  // docsOf 读的是 store 快照，这里直接按当前产品/版本算，避免把整个 state 传出去
  const { prd: prdDocs, ds: dsDocs, plans } = useSelection((state) => docsOf(state))

  const chosen = prd.length + ds.length

  if (!selectionSupported) return null

  return (
    <div className={styles.wrap}>
      <div className={styles.row}>
        <span className={styles.label}>产品</span>
        <select
          className={styles.select}
          value={product}
          disabled={loading || products.length === 0}
          onChange={(event) => setProduct(event.target.value)}
          title={product || ''}
        >
          {products.length === 0 ? <option value="">（无产品）</option> : null}
          {products.map((item) => (
            <option key={item.name} value={item.name}>
              {item.name}
            </option>
          ))}
        </select>
      </div>

      <div className={styles.row}>
        <span className={styles.label}>版本</span>
        <select
          className={styles.select}
          value={version}
          disabled={loading || versions.length === 0}
          onChange={(event) => setVersion(event.target.value)}
          title={version || ''}
        >
          {versions.length === 0 ? <option value="">（无版本）</option> : null}
          {versions.map((item) => (
            <option key={item.number} value={item.number}>
              {item.number}
              {item.active ? '（当前）' : ''}
            </option>
          ))}
        </select>
        <button
          type="button"
          className={styles.docsButton}
          title="选择需求文档 / 设计文档 / 测试方案"
          disabled={!product || !version}
          onClick={() => setPicking(true)}
        >
          文档{chosen > 0 ? ` ${chosen}` : ''}
        </button>
      </div>

      <div className={styles.row}>
        <span className={styles.label}>方案</span>
        <button
          type="button"
          className={styles.planButton}
          title={plan || '未选择测试方案（生成用例/脑图/报告必须先选一份）'}
          disabled={!product || !version}
          onClick={() => setPicking(true)}
        >
          {plan || '未选方案'}
        </button>
      </div>

      {error ? <div className={styles.error}>{error}</div> : null}
      {!error && products.length === 0 && !loading && workspace ? (
        <div className={styles.hint}>该工作区还没有产品（先在桌面版建产品与版本）。</div>
      ) : null}


      {picking ? (
        <Modal
          title="选择文档与方案"
          onClose={() => setPicking(false)}
          footer={
            <>
              <Button variant="outlined" onClick={() => clearDocs()}>
                清空文档
              </Button>
              <Button onClick={() => setPicking(false)}>完成</Button>
            </>
          }
        >
          <div className={styles.docs}>
            <DocGroup
              title="需求文档（PRD）"
              docs={prdDocs}
              selected={prd}
              empty="这个版本下没有需求文档"
              onToggle={(name) => toggleDoc('prd', name)}
            />
            <DocGroup
              title="设计文档（DS）"
              docs={dsDocs}
              selected={ds}
              empty="这个版本下没有设计文档"
              onToggle={(name) => toggleDoc('ds', name)}
            />

            <div className={styles.group}>
              <div className={styles.groupTitle}>
                测试方案
                <span className={styles.count}>{plan ? '1/1' : '0/1'}</span>
              </div>
              {plans.length === 0 ? (
                <div className={styles.hint}>这个版本下还没有方案 —— 先在对话里让它生成一份。</div>
              ) : (
                <div className={styles.list}>
                  <label className={styles.item} title="不指定方案（生成用例/脑图/报告会提示先选）">
                    <input type="radio" name="plan" checked={!plan} onChange={() => setPlan('')} />
                    <span className={styles.itemName}>（不选）</span>
                  </label>
                  {plans.map((item) => (
                    <label key={item.name} className={styles.item} title={`${item.name} · ${item.status}`}>
                      <input
                        type="radio"
                        name="plan"
                        checked={plan === item.name}
                        onChange={() => setPlan(item.name)}
                      />
                      <span className={styles.itemName}>{item.name}</span>
                      <span className={styles.badge}>{item.status}</span>
                    </label>
                  ))}
                </div>
              )}
            </div>

            <div className={styles.hint}>
              生成方案需要 PRD + DS（各至少一份）；生成用例/脑图/报告还需要一份**测试方案**。
              缺哪样，工具会直接返回「请先选择」，不会凭空编。
            </div>
          </div>
        </Modal>
      ) : null}
    </div>
  )
}

type DocGroupProps = {
  title: string
  docs: { id: string; name: string }[]
  selected: string[]
  empty: string
  onToggle: (name: string) => void
}

const DocGroup = ({ title, docs, selected, empty, onToggle }: DocGroupProps) => (
  <div className={styles.group}>
    <div className={styles.groupTitle}>
      {title}
      <span className={styles.count}>
        {selected.length}/{docs.length}
      </span>
    </div>
    {docs.length === 0 ? (
      <div className={styles.hint}>{empty}</div>
    ) : (
      <div className={styles.list}>
        {docs.map((doc) => (
          <label key={doc.name} className={styles.item} title={doc.name}>
            <input
              type="checkbox"
              checked={selected.includes(doc.name)}
              onChange={() => onToggle(doc.name)}
            />
            <span className={styles.itemName}>{doc.name}</span>
          </label>
        ))}
      </div>
    )}
  </div>
)
