import { createRoot } from 'react-dom/client'
import { App } from './app/App.js'
import { setupTheme } from './app/theme.js'
import { ensureKatex } from './services/markdown/katex.js'
import './app/theme.css'
import './app/global.css'

ensureKatex()
setupTheme()

const root = createRoot(document.getElementById('root') as HTMLElement)

// 开发期的组件预览（审批卡片）：`/?approval-demo=1`。
// 生产构建里 process.env.NODE_ENV === 'production'，这一段会被静态消除。
if (process.env.NODE_ENV !== 'production' && window.location.search.includes('approval-demo')) {
  void import('./dev/ApprovalPreview.js').then(({ ApprovalPreview }) =>
    root.render(<ApprovalPreview />)
  )
} else {
  root.render(<App />)
}
