import { useCallback, useEffect, useMemo, useState } from 'react'
import { useTranslate } from '../../i18n/index.js'
import { useChatStore } from '../../services/chat/store.js'
import type { Message } from '../../services/chat/types.js'
import { useSettings } from '../../services/settings.js'
import {
  estimateContextUsage,
  getContextCapacity,
  getMeter,
  setContextCapacity,
  type ContextUsageSnapshot,
  type UnifiedMeter,
} from '../../services/api/contextUsage.js'
import { Modal } from '../base/Modal.js'
import { Button } from '../base/Button.js'
import { closeContextUsage, useContextUsageDialog } from './contextUsageState.js'
import styles from './ContextUsage.module.css'

const DEFAULT_CAPACITY = { capacity: 960_000, min: 32_000, max: 2_000_000, estimated: true }

/** 把当前会话的消息拼成一段文本，供后端按字符数折算 token */
const messagesToText = (messages: Message[]): string => {
  const parts: string[] = []
  for (const m of messages) {
    if (m.role === 'user') {
      parts.push(m.content)
      continue
    }
    for (const block of m.blocks ?? []) {
      if (block.type === 'text') {
        parts.push(block.text)
      } else if (block.type === 'thinking') {
        parts.push(block.thinking ?? '')
      }
    }
  }
  return parts.join('\n')
}

/** 面板里那五个色块，顺序与后端固定一致 */
const COLORS: Record<string, string> = {
  system: '#4f7cff',
  tools: '#f2a93b',
  messages: '#22c55e',
  mcp: '#a855f7',
  skills: '#ec4899',
}

const fmtK = (tokens: number) => `${(tokens / 1000).toFixed(1)}K`

export const ContextUsageDialog = () => {
  const open = useContextUsageDialog((s) => s.open)
  return open ? <ContextUsageContent /> : null
}

const ContextUsageContent = () => {
  const t = useTranslate()
  const activeId = useChatStore((s) => s.activeId)
  const sessionCache = useChatStore((s) => s.sessionCache)
  const agentOrigin = useSettings((s) => s.agentOrigin)
  const [capacity, setCapacity] = useState(DEFAULT_CAPACITY)
  const [snapshot, setSnapshot] = useState<ContextUsageSnapshot | null>(null)
  const [meter, setMeter] = useState<UnifiedMeter | null>(null)
  const [busy, setBusy] = useState(false)
  const [error, setError] = useState<string | null>(null)

  const messagesText = useMemo(() => {
    const session = activeId ? sessionCache[activeId] : undefined
    return messagesToText(session?.messages ?? [])
  }, [sessionCache, activeId])

  const refresh = useCallback(async () => {
    if (!agentOrigin.trim()) {
      setError(t('contextUsageNeedHost'))
      return
    }
    setBusy(true)
    setError(null)
    try {
      const [cap, usage, liveMeter] = await Promise.all([
        getContextCapacity(),
        estimateContextUsage(messagesText),
        getMeter(),
      ])
      setCapacity(cap)
      setSnapshot(usage)
      setMeter(liveMeter)
    } catch (err) {
      setError(err instanceof Error ? err.message : String(err))
    } finally {
      setBusy(false)
    }
  }, [messagesText, agentOrigin, t])

  useEffect(() => {
    void refresh()
    // 会话切换 / 打开时重算；messagesText 变化即触发
  }, [refresh])

  const onCapacityChange = async (next: number) => {
    setCapacity((prev) => ({ ...prev, capacity: next }))
    try {
      await setContextCapacity(next)
      const usage = await estimateContextUsage(messagesText)
      setSnapshot(usage)
    } catch (err) {
      setError(err instanceof Error ? err.message : String(err))
      void refresh()
    }
  }

  const used = snapshot?.usedTokens ?? 0
  const percent = snapshot ? Math.min(100, Math.round(snapshot.ratio * 1000) / 10) : 0
  const cap = capacity.capacity

  return (
    <Modal title={t('contextUsageTitle')} closable onClose={closeContextUsage} className={styles.dialog}>
      <div className={styles.content}>
        <div className={styles.headline}>
          <strong>{percent.toFixed(1)}%</strong>
          <span>{t('contextUsageUsed', { used: fmtK(used), capacity: fmtK(cap) })}</span>
        </div>

        <div className={styles.bar} role="img" aria-label={`${percent}%`}>
          {snapshot?.items.map((item) => (
            <span
              key={item.key}
              className={styles.barSegment}
              style={{ width: `${Math.min(100, item.ratio * 100)}%`, background: COLORS[item.key] ?? '#888' }}
              title={`${item.label} ${(item.ratio * 100).toFixed(1)}%`}
            />
          ))}
        </div>

        <ul className={styles.legend}>
          {snapshot?.items.map((item) => (
            <li key={item.key} className={styles.legendItem}>
              <span className={styles.dot} style={{ background: COLORS[item.key] ?? '#888' }} />
              <span className={styles.legendLabel}>{item.label}</span>
              <span className={styles.legendValue}>{(item.ratio * 100).toFixed(1)}%</span>
            </li>
          ))}
        </ul>

        {meter && (
          <div className={styles.meter}>
            <div className={styles.meterTitle}>{t('meterTitle')}</div>
            <div className={styles.meterGrid}>
              <span>{t('meterTurn')}</span>
              <strong>
                {meter.turn.iterationsSeen}/{meter.turn.maxIterations}
                <span className={styles.meterSub}> · {meter.turn.toolCalls}/{meter.turn.maxToolCalls} tools</span>
              </strong>
              <span>{t('meterTokens')}</span>
              <strong>
                {fmtK(meter.tokens.input)}
                <span className={styles.meterSub}> in / {fmtK(meter.tokens.output)} out</span>
              </strong>
              <span>{t('meterCost')}</span>
              <strong>
                ¥{(meter.cost.micros / 1_000_000).toFixed(4)}
                {meter.cost.capEnabled && (
                  <span className={styles.meterSub}> / ¥{(meter.cost.budgetMicros / 1_000_000).toFixed(2)}</span>
                )}
              </strong>
              <span>{t('meterElapsed')}</span>
              <strong>{(meter.elapsedMs / 1000).toFixed(1)}s</strong>
            </div>
            <div className={styles.meterFoot}>
              {meter.tokens.records} calls · {meter.turn.limitBlocks} blocks · {meter.turn.identicalBlocks} dup
              {!meter.tokens.active && <span> · {t('meterInactive')}</span>}
            </div>
          </div>
        )}

        {snapshot && <p className={styles.note}>{snapshot.note}</p>}
        {error && <p className={styles.error}>{error}</p>}

        <div className={styles.setting}>
          <label className={styles.settingLabel} htmlFor="context-capacity">
            {t('contextCapacityLabel')}
          </label>
          <input
            id="context-capacity"
            type="range"
            min={capacity.min}
            max={capacity.max}
            step={32_000}
            value={cap}
            disabled={busy}
            onChange={(e) => void onCapacityChange(Number(e.target.value))}
            className={styles.slider}
          />
          <div className={styles.settingValue}>
            {fmtK(cap)} · {cap >= 1_000_000 ? t('contextCapacityVeryLong') : t('contextCapacityLong')}
          </div>
        </div>

        <div className={styles.footer}>
          <Button variant="outlined" size="s" onClick={() => void refresh()} disabled={busy}>
            {busy ? t('contextUsageRefreshing') : t('contextUsageRefresh')}
          </Button>
        </div>
      </div>
    </Modal>
  )
}
