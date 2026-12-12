import { useEffect } from 'react'
import { ApprovalCard } from '../components/approval/ApprovalCard.js'
import { AgentHostField } from '../components/settings/AgentHostField.js'
import { useApprovals, type ApprovalItem } from '../services/chat/approvals.js'

/**
 * 审批卡片的本地预览页（**仅开发构建**，`/?approval-demo=1` 打开）。
 *
 * <p>为什么要它：审批卡片有四种结局（待确认/已允许/已拒绝/已超时），
 * 靠真跑一遍 Agent 很难同时看到四种，改样式时来回点更费劲。
 * 这里用固定数据把四种并排铺开，改完一眼能看出有没有退化。</p>
 *
 * <p>生产构建里这个路由不存在（`main.tsx` 用动态 import + 环境判断挡住）。</p>
 */
const MESSAGE_ID = 'approval-preview'

const base: Omit<ApprovalItem, 'status'> = {
  id: 'preview-0',
  toolName: 'RunShellCommand',
  headline: 'Agent 申请执行命令',
  content: 'cd /home/install && tar -xzf richisland_up-v3.52.tar.gz && ./install.sh --mode upgrade',
  isCommand: true,
  language: 'bash',
  warning: '会覆盖安装目录下的同名文件，不可撤销。',
  timeoutSeconds: 120,
  receivedAt: Date.now(),
}

const FIXTURES: ApprovalItem[] = [
  { ...base, id: 'preview-1', status: 'pending' },
  { ...base, id: 'preview-2', status: 'approved', settledAt: Date.now() },
  { ...base, id: 'preview-3', status: 'denied', settledAt: Date.now() },
  {
    ...base,
    id: 'preview-4',
    status: 'expired',
    settledAt: Date.now(),
    toolName: 'CreateFile',
    headline: 'Agent 申请写入文件',
    content: '{"path":"C:\\\\TestStudio\\\\config.json","content":"{ \\"WebUiEnabled\\": true }"}',
    isCommand: false,
    language: 'json',
    warning: '',
  },
]

export const ApprovalPreview = () => {
  useEffect(() => {
    useApprovals.setState({ byMessage: { [MESSAGE_ID]: FIXTURES } })
  }, [])

  const items = useApprovals((state) => state.byMessage[MESSAGE_ID]) ?? []

  return (
    <div style={{ maxWidth: 760, margin: '40px auto', padding: '0 20px' }}>
      <h2 style={{ marginBottom: 4, fontSize: 18 }}>审批卡片预览</h2>
      <p style={{ marginBottom: 20, fontSize: 13, opacity: 0.7 }}>
        四种结局并排：待确认 / 已允许 / 已拒绝 / 已超时。仅开发构建可见。
      </p>
      {items.map((item) => (
        <ApprovalCard key={item.id} messageId={MESSAGE_ID} item={item} />
      ))}

      <h2 style={{ marginTop: 36, marginBottom: 4, fontSize: 18 }}>Agent 宿主连接（设置页字段）</h2>
      <p style={{ marginBottom: 12, fontSize: 13, opacity: 0.7 }}>
        留空＝走 DeepSeek；填地址点「保存并测试」会探活 /healthz。
      </p>
      <AgentHostField />
    </div>
  )
}
