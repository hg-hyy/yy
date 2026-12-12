import { useState } from 'react'
import { useTranslate } from '../../i18n/index.js'
import { setAgentHost, useSettings } from '../../services/settings.js'
import styles from './Settings.module.css'

/**
 * Agent 宿主地址（2026-11-21）。
 *
 * <p>为什么不放在构建期常量里：换个地址就要重新构建（几分钟），演示和交付都不合适。
 * 构建期的 `AGENT_ORIGIN` 仍作为**默认值**，这里保存后以本地设置为准。</p>
 *
 * <p>保存即探活 `/healthz`：地址填错、宿主的 token 没配对、端口没监听，
 * 都会在点下按钮的这一刻说清楚，而不是等第一次提问失败。</p>
 */
export const AgentHostField = () => {
  const t = useTranslate()
  const savedOrigin = useSettings((state) => state.agentOrigin)
  const savedToken = useSettings((state) => state.agentToken)

  const [origin, setOrigin] = useState(savedOrigin)
  const [token, setToken] = useState(savedToken)
  const [busy, setBusy] = useState(false)
  const [status, setStatus] = useState<{ ok: boolean; text: string } | null>(null)
  // 宿主启用个人身份表、或对非本机请求不下发共享令牌时，都不再自动填 token：
  // 不提示的话同事会以为"不用填也能用"，然后一路 401。
  const identityRequired =
    typeof window !== 'undefined' && window.__AGENT_RUNTIME__?.identity === true
  const tokenRequired =
    typeof window !== 'undefined' && window.__AGENT_RUNTIME__?.requiresToken === true
  const showTokenHint = identityRequired || tokenRequired

  const save = async () => {
    const clean = origin.trim().replace(/\/+$/, '')
    setBusy(true)
    setStatus(null)
    try {
      setAgentHost(clean, token.trim())

      if (!clean) {
        setStatus({ ok: true, text: t('agentHostCleared') })
        return
      }

      const response = await fetch(`${clean}/healthz`, { signal: AbortSignal.timeout(5000) })
      if (!response.ok) {
        throw new Error(`HTTP ${response.status}`)
      }
      const body = (await response.json()) as { ok?: boolean; sessions?: string[] }
      setStatus({
        ok: true,
        text: t('agentHostProbeOk', { sessions: body.sessions?.length ?? 0 }),
      })
    } catch (error) {
      const message = error instanceof Error ? error.message : String(error)
      setStatus({ ok: false, text: t('agentHostProbeFail', { message }) })
    } finally {
      setBusy(false)
    }
  }

  return (
    <div className={styles.cell}>
      <div className={styles.label}>{t('settingsAgentHost')}</div>
      <div className={styles.description}>{t('settingsAgentHostDescription')}</div>
      {showTokenHint ? (
        <div className={styles.description}>
          {identityRequired
            ? '宿主已启用个人令牌：请在下方填入管理员发给你的令牌，配额按令牌对应的人记录。'
            : '宿主未向本机以外的页面下发共享令牌：请在下方填入宿主启动时设置的 --token。'}
        </div>
      ) : null}
      <div className={styles.agentHostRow}>
        <div className={styles.apiKeyInput}>
          <input
            type="text"
            spellCheck={false}
            autoComplete="off"
            placeholder={t('agentHostOriginPlaceholder')}
            value={origin}
            onChange={(event) => setOrigin(event.target.value)}
            onKeyDown={(event) => {
              if (event.key === 'Enter' && !event.nativeEvent.isComposing) {
                void save()
              }
            }}
          />
        </div>
        <div className={styles.apiKeyInput}>
          <input
            type="password"
            autoComplete="off"
            spellCheck={false}
            placeholder={t('agentHostTokenPlaceholder')}
            value={token}
            onChange={(event) => setToken(event.target.value)}
          />
        </div>
        <button type="button" className={styles.confirm} disabled={busy} onClick={() => void save()}>
          {busy ? t('agentHostTesting') : t('agentHostSave')}
        </button>
      </div>
      {status ? (
        <div className={status.ok ? styles.description : styles.error}>{status.text}</div>
      ) : null}
    </div>
  )
}
