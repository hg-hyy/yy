import { create } from 'zustand'
import { useSettings } from '../../services/settings.js'

/** 设置弹窗的分组：通用设置 / 数据管理 */
export type SettingsSection = 'general' | 'data'

/** 设置弹窗：侧边栏底部、没有 API Key 时的操作与 401 提示都可以打开；section 为打开时选中的分组 */
export const useSettingsDialog = create(() => ({
  open: false,
  section: 'general' as SettingsSection,
}))

export const openSettings = (section: SettingsSection) =>
  useSettingsDialog.setState({ open: true, section })

export const closeSettings = () => useSettingsDialog.setState({ open: false })

/** 没有 API Key 时打开设置并选中 API Key 所在的「数据管理」，返回是否已有 Key */
export const ensureApiKey = () => {
  // ★ 2026-11-22：已接自建 Agent 宿主 ⇒ 凭据在服务端，页面完全不需要 API Key。
  //   旧实现只认 apiKey，于是团队共用形态下点「发送」必弹「输入 API Key 开始使用」——
  //   用户会以为必须填一个平台 Key 才能用，而实际上他已经在跟宿主对话了。
  if (useSettings.getState().agentOrigin.trim()) {
    return true
  }
  if (useSettings.getState().apiKey) {
    return true
  }
  openSettings('data')
  return false
}
