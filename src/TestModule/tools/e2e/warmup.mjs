// 跑批预热：把浏览器推到 SUT 主界面（登录 + 菜单就绪）
// ★ 动机：新起的引擎停在 about:blank，run-sut-suite 的登录/菜单扫描只有 60s 窗口，
//   冷启动时常在"菜单列表为空"处错过 ⇒ 55 条全部"步骤工作流未产生输出"。
//   跑批前预热一次即可，与引擎无关（Chromium / moli 都要）。
import { attachToStudioPage, sleep } from "./cdp.mjs";

const SUT = "https://192.168.18.136/login";
const USER = process.env.SUT_USER || "administrator";
// ★ 口令只从环境变量取，不写进文件：仓库里已有历史口令（待轮换），不能再新增一条。
const PASS = process.env.SUT_PASS || "";

const { cdp } = await attachToStudioPage(9222);
await cdp.send("Page.enable");

const url = await cdp.ev("location.href");
console.log("start:", url);
if (!url.includes("192.168.18.136")) {
  await cdp.send("Page.navigate", { url: SUT });
  await sleep(3000);
}

// 等登录表单或已登录
for (let i = 0; i < 40; i++) {
  await sleep(500);
  const n = await cdp.ev(`document.querySelectorAll('input').length`);
  if (n > 0) break;
}

const atLogin = (await cdp.ev("location.href")).includes("/login");
if (atLogin) {
  const fill = async (sel, text) => {
    const box = await cdp.ev(`(function(){
      const el = document.querySelector(${JSON.stringify(sel)});
      if (!el) return null;
      const r = el.getBoundingClientRect();
      return { x: r.left + r.width/2, y: r.top + r.height/2 };
    })()`);
    if (!box) throw new Error("no input: " + sel);
    for (const type of ["mouseMoved", "mousePressed", "mouseReleased"])
      await cdp.send("Input.dispatchMouseEvent", { type, x: box.x, y: box.y, button: "left", clickCount: 1 });
    await sleep(150);
    await cdp.ev(`(function(){ const el = document.querySelector(${JSON.stringify(sel)});
      el.focus(); el.value=''; el.dispatchEvent(new Event('input',{bubbles:true})); })()`);
    await cdp.send("Input.insertText", { text });
  };
  await fill("input.el-input__inner[type='text']", USER);
  await fill("input[type='password']", PASS);
  const b = await cdp.ev(`(function(){
    const el = document.querySelector('button.login-button');
    if (!el) return null;
    const r = el.getBoundingClientRect();
    return { x: r.left + r.width/2, y: r.top + r.height/2 };
  })()`);
  for (const type of ["mouseMoved", "mousePressed", "mouseReleased"])
    await cdp.send("Input.dispatchMouseEvent", { type, x: b.x, y: b.y, button: "left", clickCount: 1 });
  console.log("login clicked");
  for (let i = 0; i < 40; i++) { await sleep(500); if (!(await cdp.ev("location.href")).includes("/login")) break; }
}

// 等主界面：菜单 + iframe
let ok = false;
for (let i = 0; i < 40; i++) {
  await sleep(500);
  const st = await cdp.ev(`JSON.stringify({
    u: location.href,
    menus: document.querySelectorAll('.el-menu-item').length,
    iframe: document.querySelectorAll('iframe[name^=radpFrame]').length,
    cache: (localStorage.getItem('SPACESAFE_LOCAL_MENU_LIST')||'').length
  })`);
  const j = JSON.parse(st);
  if (j.menus > 0 && j.iframe > 0 && j.cache > 0) { console.log("ready:", st); ok = true; break; }
}
if (!ok) console.log("NOT ready:", await cdp.ev("JSON.stringify({u:location.href,menus:document.querySelectorAll('.el-menu-item').length})"));

cdp.close();
