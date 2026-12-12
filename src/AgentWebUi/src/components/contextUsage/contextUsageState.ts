import { create } from 'zustand'

/** 上下文用量面板：侧栏底部按钮打开；宿主模式才有真实数据 */
export const useContextUsageDialog = create(() => ({ open: false }))

export const openContextUsage = () => useContextUsageDialog.setState({ open: true })
export const closeContextUsage = () => useContextUsageDialog.setState({ open: false })
