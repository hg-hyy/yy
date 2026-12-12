declare module '*.module.css' {
  const classes: Record<string, string>
  export default classes
}

declare module '*.css' {}

/** 公开 API 的地址，见 rspack.config.ts 的 createConfig */
declare const __API_ORIGIN__: string

/**
 * TestStudio Agent 宿主地址（如 http://127.0.0.1:5280）。为空＝走原 DeepSeek 通道。
 * 见 rspack.config.ts 的 createConfig。
 */
declare const __AGENT_ORIGIN__: string

/** Agent 宿主的 Bearer token；宿主只监听本机时留空 */
declare const __AGENT_TOKEN__: string

/**
 * 宿主托管的页面由宿主在**运行时**注入（见 AgentWebHost 重写 index.html）：
 * 换令牌只需重启宿主，前端不必重编。构建期常量只是兜底默认值。
 */
interface Window {
  __AGENT_RUNTIME__?: { token?: string; origin?: string; identity?: boolean; requiresToken?: boolean }
}

/** Prism 语言包通过副作用注册到全局 Prism */
declare module 'prismjs/components/*' {}

/** KaTeX 化学公式扩展通过副作用注册到 KaTeX */
declare module 'katex/contrib/mhchem' {}
