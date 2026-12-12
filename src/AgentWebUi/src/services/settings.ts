import { create } from 'zustand'
import type { TtsVoice } from './api/speech.js'
import { normalizeLocation, type UserLocation } from './location.js'

export type Locale = 'zh-CN' | 'en-US'

/** 主题偏好；默认跟随系统 */
export type ThemePreference = 'light' | 'dark' | 'system'

/** 本机设置，存 localStorage：API Key、语言、主题、位置、朗读音色、深度思考与智能搜索开关、侧边栏收起状态、Agent 宿主地址 */
type Settings = {
  apiKey: string | null
  /** TestStudio Agent 宿主地址（如 http://127.0.0.1:5280）；空＝走 DeepSeek 开放平台 */
  agentOrigin: string
  /** Agent 宿主令牌；宿主只监听本机时通常为空 */
  agentToken: string
  locale: Locale
  themePreference: ThemePreference
  location: UserLocation | null
  ttsVoice: TtsVoice
  thinking: boolean
  search: boolean
  siderCollapsed: boolean
}

// 存储键前缀仍沿用 `chat-demo:`（项目已更名 TestWithMe 但**故意不改**）：
// 改前缀等于让每个人浏览器里已保存的宿主地址/令牌/偏好全部失效。要改就得连迁移一起做，
// 单独改名只会让人以为"设置丢了"。见 AGENT_MODE.md。
const KEYS = {
  apiKey: 'chat-demo:api-key',
  agentOrigin: 'chat-demo:agent-origin',
  agentToken: 'chat-demo:agent-token',
  locale: 'chat-demo:locale',
  location: 'chat-demo:location',
  themePreference: 'chat-demo:theme-preference',
  ttsVoice: 'chat-demo:tts-voice',
  thinking: 'chat-demo:thinking',
  search: 'chat-demo:search',
  siderCollapsed: 'chat-demo:sider-collapsed',
} as const

const read = (key: string) => {
  try {
    return localStorage.getItem(key)
  } catch {
    return null
  }
}

const write = (key: string, value: string | null) => {
  try {
    if (value === null) {
      localStorage.removeItem(key)
    } else {
      localStorage.setItem(key, value)
    }
  } catch {
    // 存储不可用时只在内存中生效
  }
}

/** 位置选择模式跟随浏览器语言，与应用内选择的界面语言无关。 */
export const isChineseBrowser = (): boolean =>
  (typeof navigator === 'undefined' ? 'zh' : navigator.language).toLowerCase().startsWith('zh')

const initialLocale = (): Locale => {
  const saved = read(KEYS.locale)
  if (saved === 'zh-CN' || saved === 'en-US') {
    return saved
  }
  return isChineseBrowser() ? 'zh-CN' : 'en-US'
}

const initialLocation = (): UserLocation | null => {
  try {
    const location = normalizeLocation(JSON.parse(read(KEYS.location) ?? 'null'))
    if (!location) {
      return null
    }
    return isChineseBrowser()
      ? location.region === 'CN' && location.province
        ? location
        : null
      : { region: location.region }
  } catch {
    return null
  }
}

/** 未保存过时跟随系统 */
const initialThemePreference = (): ThemePreference => {
  const saved = read(KEYS.themePreference)
  return saved === 'light' || saved === 'dark' ? saved : 'system'
}

/** 未保存过时使用服务端默认音色 stella（海星） */
const initialTtsVoice = (): TtsVoice => (read(KEYS.ttsVoice) === 'tide' ? 'tide' : 'stella')

/** 宿主默认端口；推导地址时用（与 AgentHost 默认端口一致） */
const AGENT_HOST_PORT = 5290

/**
 * 按当前页面来源推导宿主地址：同协议 + 同主机 + 5290。
 *
 * 团队共用必须走这条：同事是拿 `http://192.168.1.3:8090` 打开页面的，
 * 构建期注入的 `127.0.0.1` 在他机器上指向**他自己**，连过去必然失败（还报跨域/网络错，
 * 看起来像"页面坏了"）。跟着 `location.hostname` 走，换成哪个网段打开都对得上。
 */
const derivedAgentOrigin = (): string => {
  if (typeof window === 'undefined') return ''
  const { protocol, hostname, port, origin } = window.location
  if (!hostname) return ''
  // 页面本身就是宿主托管的（同源单端口部署）⇒ 直接用 origin，连地址都不用推
  if (port === String(AGENT_HOST_PORT)) return origin
  return `${protocol === 'https:' ? 'https:' : 'http:'}//${hostname}:${AGENT_HOST_PORT}`
}

/** 宿主在 index.html 里运行时注入的值（宿主托管页面时才有；本机 dev server 下为 undefined） */
const runtime = (): Window['__AGENT_RUNTIME__'] =>
  typeof window === 'undefined' ? undefined : window.__AGENT_RUNTIME__

/**
 * 宿主地址的默认值优先级：运行时保存 > 宿主运行时注入 > 构建期注入（`AGENT_ORIGIN=… pnpm dev`）> 按页面来源推导。
 * 运行时设置优先，演示/交付时换个地址不必重新构建（一次构建要几分钟）。
 */
const initialAgentOrigin = (): string =>
  read(KEYS.agentOrigin) || runtime()?.origin || __AGENT_ORIGIN__ || derivedAgentOrigin()
const initialAgentToken = (): string => read(KEYS.agentToken) || runtime()?.token || __AGENT_TOKEN__

export const useSettings = create<Settings>(() => ({
  apiKey: read(KEYS.apiKey),
  agentOrigin: initialAgentOrigin(),
  agentToken: initialAgentToken(),
  locale: initialLocale(),
  location: initialLocation(),
  themePreference: initialThemePreference(),
  ttsVoice: initialTtsVoice(),
  thinking: read(KEYS.thinking) === 'true',
  search: read(KEYS.search) === 'true',
  siderCollapsed: read(KEYS.siderCollapsed) === 'true',
}))

export const setLocale = (locale: Locale) => {
  write(KEYS.locale, locale)
  useSettings.setState({ locale })
}

export const setLocation = (value: UserLocation | null) => {
  const location = normalizeLocation(value)
  write(KEYS.location, location ? JSON.stringify(location) : null)
  useSettings.setState({ location })
}

export const setThemePreference = (themePreference: ThemePreference) => {
  write(KEYS.themePreference, themePreference)
  useSettings.setState({ themePreference })
}

export const setTtsVoice = (ttsVoice: TtsVoice) => {
  write(KEYS.ttsVoice, ttsVoice)
  useSettings.setState({ ttsVoice })
}

export const setAgentHost = (agentOrigin: string, agentToken: string) => {
  write(KEYS.agentOrigin, agentOrigin)
  write(KEYS.agentToken, agentToken)
  useSettings.setState({ agentOrigin, agentToken })
}

/** 是否已切到自建宿主（空地址＝原来的 DeepSeek 通道） */
export const getAgentOrigin = (): string => useSettings.getState().agentOrigin.trim()

/** 宿主令牌：只能从设置读，别直接引构建期常量——否则面板里改了不生效 */
export const getAgentToken = (): string | undefined => useSettings.getState().agentToken.trim() || undefined

export const setApiKey = (apiKey: string | null) => {
  write(KEYS.apiKey, apiKey)
  useSettings.setState({ apiKey })
}

export const setThinking = (thinking: boolean) => {
  write(KEYS.thinking, String(thinking))
  useSettings.setState({ thinking })
}

export const setSearch = (search: boolean) => {
  write(KEYS.search, String(search))
  useSettings.setState({ search })
}

export const setSiderCollapsed = (siderCollapsed: boolean) => {
  write(KEYS.siderCollapsed, String(siderCollapsed))
  useSettings.setState({ siderCollapsed })
}
