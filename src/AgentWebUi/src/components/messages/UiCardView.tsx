import { memo } from 'react'
import type { UiCardItem } from '../../services/chat/uiCards.js'
import styles from './UiCardView.module.css'

/**
 * 生成式 UI 卡片渲染（2026-12-01）。
 *
 * <p>宿主只发**声明式**数据（kind + JSON），不发代码/HTML —— 这里按 kind 选渲染器，
 * 数据解析失败就显示一行"数据无法解析"，绝不 `dangerouslySetInnerHTML`。
 * 这是"生成式 UI 能安全落地"的边界：模型能决定**展示什么**，决定不了**执行什么**。</p>
 */

type TableData = { columns?: unknown; rows?: unknown }
type ChecklistData = { items?: unknown }
type MetricsData = { items?: unknown }
type TimelineData = { items?: unknown }
type MarkdownData = { text?: unknown }

const asArray = (value: unknown): unknown[] => (Array.isArray(value) ? value : [])
const asText = (value: unknown): string => (typeof value === 'string' ? value : value == null ? '' : String(value))

function parse<T>(json: string): T | null {
  try {
    return JSON.parse(json) as T
  } catch {
    return null
  }
}

function TableBody({ data }: { data: string }) {
  const parsed = parse<TableData>(data)
  const columns = asArray(parsed?.columns).map(asText)
  const rows = asArray(parsed?.rows)
  if (!parsed || (columns.length === 0 && rows.length === 0)) {
    return <div className={styles.empty}>数据无法解析</div>
  }
  return (
    <table className={styles.table}>
      {columns.length > 0 ? (
        <thead>
          <tr>
            {columns.map((column, index) => (
              <th key={index}>{column}</th>
            ))}
          </tr>
        </thead>
      ) : null}
      <tbody>
        {rows.map((row, rowIndex) => (
          <tr key={rowIndex}>
            {asArray(row).map((cell, cellIndex) => (
              <td key={cellIndex}>{asText(cell)}</td>
            ))}
          </tr>
        ))}
      </tbody>
    </table>
  )
}

function ChecklistBody({ data }: { data: string }) {
  const parsed = parse<ChecklistData>(data)
  const items = asArray(parsed?.items)
  if (!parsed || items.length === 0) {
    return <div className={styles.empty}>数据无法解析</div>
  }
  return (
    <ul className={styles.checklist}>
      {items.map((item, index) => {
        const entry = item as { text?: unknown; done?: unknown }
        const done = entry?.done === true
        return (
          <li key={index}>
            <span>{done ? '☑' : '☐'}</span>
            <span className={done ? styles.done : undefined}>{asText(entry?.text)}</span>
          </li>
        )
      })}
    </ul>
  )
}

function MetricsBody({ data }: { data: string }) {
  const parsed = parse<MetricsData>(data)
  const items = asArray(parsed?.items)
  if (!parsed || items.length === 0) {
    return <div className={styles.empty}>数据无法解析</div>
  }
  return (
    <div className={styles.metrics}>
      {items.map((item, index) => {
        const entry = item as { label?: unknown; value?: unknown }
        return (
          <div key={index} className={styles.metric}>
            <div className={styles.metricLabel}>{asText(entry?.label)}</div>
            <div className={styles.metricValue}>{asText(entry?.value)}</div>
          </div>
        )
      })}
    </div>
  )
}

function TimelineBody({ data }: { data: string }) {
  const parsed = parse<TimelineData>(data)
  const items = asArray(parsed?.items)
  if (!parsed || items.length === 0) {
    return <div className={styles.empty}>数据无法解析</div>
  }
  return (
    <ul className={styles.timeline}>
      {items.map((item, index) => {
        const entry = item as { time?: unknown; text?: unknown }
        return (
          <li key={index}>
            <span className={styles.time}>{asText(entry?.time)}</span>
            <span>{asText(entry?.text)}</span>
          </li>
        )
      })}
    </ul>
  )
}

function MarkdownBody({ data }: { data: string }) {
  const parsed = parse<MarkdownData>(data)
  // markdown 形态：宿主给的是纯文本，按等宽块展示（真正的 Markdown 渲染由外层负责，
  // 这里不引入第二套渲染器，避免两处排版规则打架）。
  return <div className={styles.empty}>{asText(parsed?.text) || '数据无法解析'}</div>
}

export const UiCardView = memo(function UiCardView({ card }: { card: UiCardItem }) {
  return (
    <div className={styles.card}>
      <div className={styles.header}>
        <span className={styles.title}>{card.title || '结果'}</span>
      </div>
      {card.kind === 'table' ? <TableBody data={card.data} /> : null}
      {card.kind === 'checklist' ? <ChecklistBody data={card.data} /> : null}
      {card.kind === 'metrics' ? <MetricsBody data={card.data} /> : null}
      {card.kind === 'timeline' ? <TimelineBody data={card.data} /> : null}
      {card.kind === 'markdown' ? <MarkdownBody data={card.data} /> : null}
    </div>
  )
})
