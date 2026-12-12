import { memo, useEffect, useState } from 'react'
import clsx from 'clsx'
import { useTranslate } from '../../i18n/index.js'
import { useApprovals, type ApprovalItem } from '../../services/chat/approvals.js'
import { Button } from '../base/Button.js'
import styles from './ApprovalCard.module.css'

/**
 * 工具审批卡片（2026-11-21）。
 *
 * <p>宿主把「模型要调一个需要审批的工具」推过来，用户在这里点允许/拒绝；
 * 回执一发出，宿主那边的工具调用才继续，正文接着往下流。</p>
 *
 * <p>三条界面纪律（对齐本仓审批铁律）：</p>
 * <list type="number">
 * <item>只有「明确允许」才放行，按钮点过就锁死，不给"再点一次试试"；</item>
 * <item>超时/失效/回执失败各有各的说法，**不许都写成"已拒绝"**；</item>
 * <item>命令行原文原样显示（等宽、可滚动），不折叠成一句摘要——用户批的是这条命令本身。</item>
 * </list>
 */
export const ApprovalCard = memo(function ApprovalCard({
  messageId,
  item,
}: {
  messageId: string
  item: ApprovalItem
}) {
  const t = useTranslate()
  const decide = useApprovals((state) => state.decide)
  const expire = useApprovals((state) => state.expire)
  const [now, setNow] = useState(() => Date.now())
  const [posting, setPosting] = useState(false)

  // 方案审核（2026-11-22）：同一张卡片，但语义是"这份方案要不要留下"。
  //   通过 ⇒ 方案按「已人工审核」落盘；打回 ⇒ 本轮不保存，模型带着意见重写。
  const isPlan = item.toolName === 'GenerateTestPlan'
  const [feedback, setFeedback] = useState('')
  const [confirmDeny, setConfirmDeny] = useState(false)

  const pending = item.status === 'pending'
  const remaining = Math.max(
    0,
    item.timeoutSeconds - Math.floor((now - item.receivedAt) / 1000)
  )

  // 只有待确认的卡片需要每秒刷新；结束后停掉，别让一堆卡片空转
  useEffect(() => {
    if (!pending) {
      return
    }
    const timer = window.setInterval(() => setNow(Date.now()), 1000)
    return () => window.clearInterval(timer)
  }, [pending])

  // 到点就本地判过期：宿主的超时更早，这里只是别让按钮一直可点
  useEffect(() => {
    if (pending && remaining === 0) {
      expire(messageId, item.id)
    }
  }, [pending, remaining, expire, messageId, item.id])

  const statusText =
    item.status === 'approved'
      ? t('approvalApproved')
      : item.status === 'denied'
        ? t('approvalDenied')
        : item.status === 'expired'
          ? t('approvalExpired')
          : item.status === 'error'
            ? t('approvalFailed')
            : t('approvalRemaining', { seconds: remaining })

  return (
    <figure className={clsx(styles.card, styles[item.status])}>
      <div className={styles.header}>
        <span className={styles.badge}>
          {isPlan ? t('approvalBadgePlan') : item.isCommand ? t('approvalBadgeCommand') : t('approvalBadgeTool')}
        </span>
        <span className={styles.tool}>{item.toolName}</span>
        <span className={styles.status}>{statusText}</span>
      </div>

      <figcaption className={styles.headline}>{item.headline}</figcaption>

      {item.content ? (
        isPlan ? (
          // 方案是给人读的正文：正常字体 + 限高滚动，不能套命令行的等宽样式
          <div className={styles.planContent}>{item.content}</div>
        ) : (
          <pre className={styles.content} data-lang={item.language}>
            {item.content}
          </pre>
        )
      ) : null}

      {item.warning ? <p className={styles.warning}>{item.warning}</p> : null}

      {isPlan && confirmDeny && pending ? (
        <textarea
          className={styles.feedback}
          rows={3}
          autoFocus
          value={feedback}
          placeholder={t('approvalPlanFeedback')}
          onChange={(event) => setFeedback(event.target.value)}
        />
      ) : null}

      {item.status === 'expired' ? (
        <p className={styles.hint}>
          {t(isPlan ? 'approvalExpiredHintPlan' : 'approvalExpiredHint')}
        </p>
      ) : null}
      {item.status === 'error' ? (
        <p className={styles.hint}>
          {t('approvalFailedHint')}
          {item.message ? `（${item.message}）` : null}
        </p>
      ) : null}
      {/* 回执失败会退回 pending（按钮仍可点），这里说清"上次没送到、可以直接重试" */}
      {item.status === 'pending' && item.message ? (
        <p className={styles.hint}>
          {t('approvalRetryHint', { message: item.message })}
        </p>
      ) : null}

      <div className={styles.actions}>
        <Button
          variant="primary"
          size="s"
          disabled={!pending || posting}
          onClick={async () => {
            setPosting(true)
            try {
              await decide(messageId, item.id, true)
            } finally {
              setPosting(false)
            }
          }}
        >
          {isPlan ? t('approvalPlanAllow') : t('approvalAllow')}
        </Button>
        <Button
          variant="dangerOutlined"
          size="s"
          disabled={!pending || posting}
          onClick={async () => {
            // 方案打回先展开意见框，第二次点击才真提交（打回没意见=让模型重掷骰子）
            if (isPlan && !confirmDeny) {
              setConfirmDeny(true)
              return
            }
            setPosting(true)
            try {
              await decide(messageId, item.id, false, isPlan ? feedback.trim() || undefined : undefined)
            } finally {
              setPosting(false)
            }
          }}
        >
          {isPlan ? (confirmDeny ? t('approvalPlanConfirmDeny') : t('approvalPlanDeny')) : t('approvalDeny')}
        </Button>
      </div>
    </figure>
  )
})
