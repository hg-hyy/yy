// TestStudio 自动化链路「真实浏览器端到端回归」CDP 客户端（零依赖，Node 22+ 全局 WebSocket）
//
// 与 ElectricalModule/tools/*.mjs 的区别：那些探针自己拉一个 headless Chrome；
// 本客户端附着到 **TestStudio 自己的 WebView2**（--remote-debugging-port=9222），
// 对被试点即产品链真实面对的同一个页面做导航 / 点击 / 输入 / 帧枚举。
// 说明：WebSocket 用 Node 22+ 全局内置，无需 import。

export class Cdp {
  constructor(ws) {
    this.ws = ws;
    this.id = 0;
    this.pending = new Map();
    this.sessionId = null;
    ws.addEventListener("message", (ev) => {
      let msg;
      try { msg = JSON.parse(ev.data); } catch { return; }
      if (msg.id && this.pending.has(msg.id)) {
        const { res, rej } = this.pending.get(msg.id);
        this.pending.delete(msg.id);
        msg.error ? rej(new Error(msg.error.message + " (" + msg.error.code + ")")) : res(msg.result);
      }
    });
  }

  static async connectBrowser(browserWsUrl) {
    const ws = new WebSocket(browserWsUrl);
    await new Promise((res, rej) => {
      ws.addEventListener("open", res, { once: true });
      ws.addEventListener("error", () => rej(new Error("浏览器 WebSocket 连接失败: " + browserWsUrl)), { once: true });
    });
    return new Cdp(ws);
  }

  /** 附着到页面 target，返回带 sessionId 的 Cdp（flatten 模式） */
  async attachToPage(targetId) {
    const { sessionId } = await this.send("Target.attachToTarget", { targetId, flatten: true });
    this.sessionId = sessionId;
    return this;
  }

  send(method, params = {}, sessionId = this.sessionId) {
    const id = ++this.id;
    const payload = { id, method, params };
    if (sessionId) payload.sessionId = sessionId;
    return new Promise((res, rej) => {
      this.pending.set(id, { res, rej });
      this.ws.send(JSON.stringify(payload));
    }).catch((e) => { throw new Error(`CDP ${method} 失败: ${e.message}`); });
  }

  /** 订阅 CDP 事件（Network.responseReceived 等） */
  on(event, handler) {
    this.ws.addEventListener("message", (ev) => {
      let msg;
      try { msg = JSON.parse(ev.data); } catch { return; }
      if (msg.method === event) handler(msg.params);
    });
  }

  /** Runtime.evaluate 快捷方式，返回 JS 值 */
  async ev(expression, sessionId = this.sessionId) {
    const r = await this.send("Runtime.evaluate",
      { expression, returnByValue: true, awaitPromise: true }, sessionId);
    if (r.exceptionDetails) {
      throw new Error("JS 异常: " + (r.exceptionDetails.exception?.description || r.exceptionDetails.text));
    }
    return r.result?.value;
  }

  close() { try { this.ws.close(); } catch { } }
}

export const sleep = (ms) => new Promise((r) => setTimeout(r, ms));

export async function httpJson(url, timeoutMs = 3000) {
  const ctrl = new AbortController();
  const t = setTimeout(() => ctrl.abort(), timeoutMs);
  try {
    const res = await fetch(url, { signal: ctrl.signal });
    return await res.json();
  } finally { clearTimeout(t); }
}

/**
 * 附着到 9222 上第一个页面 target（TestStudio WebView2）。
 * 注意：WebView2 的浏览器级端点不支持 Target.attachToTarget（-32602），
 * 必须直连页面级 webSocketDebuggerUrl（等价 Playwright 的默认会话）。
 */
export async function attachToStudioPage(port = 9222) {
  const list = await httpJson(`http://127.0.0.1:${port}/json/list`);
  const page = list.find((t) => t.type === "page" && t.webSocketDebuggerUrl);
  if (!page) throw new Error("9222 上未找到页面 target（Webview 页是否已打开？）");
  const cdp = await Cdp.connectBrowser(page.webSocketDebuggerUrl);
  await cdp.send("Page.enable");
  await cdp.send("Runtime.enable");
  return { cdp, target: page };
}
