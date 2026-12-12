// 阶段 1：脚本化录制（等价真人点击的驱动器）
// 用 CDP Input 域派发真实鼠标/键盘事件（与 Playwright 同路径，走真实命中测试），
// 每个动作同步产出 playwright codegen 风格的 C# 代码行，供产品真实解析器消费。
//
// 用法：node record.mjs [login|menus|all]
import { attachToStudioPage, sleep } from "./cdp.mjs";
import { writeFileSync } from "node:fs";

const SUT = "https://192.168.18.149/login";
const USER = "administrator";
const PASS = "ra@210619dp1";
const OUT = new URL("./recorded.cs", import.meta.url);

const emitted = [];
/** 记录一行 codegen 风格 C# 代码（同时打印） */
function emit(line) {
  emitted.push(line);
  console.log("  [recorded] " + line);
}

/** 真实点击：elementFromPoint 命中校验 + CDP Input 鼠标事件 */
async function realClick(cdp, selector, desc) {
  const box = await cdp.ev(`(function(){
    const el = document.querySelector(${JSON.stringify(selector)});
    if (!el) return null;
    el.scrollIntoView({block:'center'});
    const r = el.getBoundingClientRect();
    return { x: r.left + r.width/2, y: r.top + r.height/2, w: r.width, h: r.height };
  })()`);
  if (!box) throw new Error("realClick 未找到元素: " + selector);
  // 命中测试（仓库纪律：用 elementFromPoint 验证，不打偏）
  const hit = await cdp.ev(`(function(){
    const el = document.elementFromPoint(${box.x}, ${box.y});
    return el ? (el.closest(${JSON.stringify(selector)}) ? 'hit' : 'miss:' + el.tagName + '.' + (el.className||'').toString().slice(0,40)) : 'null';
  })()`);
  if (hit !== "hit") throw new Error(`realClick 命中失败 (${hit}): ${selector}`);
  for (const type of ["mouseMoved", "mousePressed", "mouseReleased"]) {
    await cdp.send("Input.dispatchMouseEvent", {
      type, x: box.x, y: box.y, button: "left", clickCount: 1,
    });
  }
  console.log(`  [click] ${desc} @(${Math.round(box.x)},${Math.round(box.y)})`);
}

/** 输入：点击聚焦 + Input.insertText（等价 Fill 语义） */
async function realFill(cdp, selector, text, desc) {
  await realClick(cdp, selector, desc);
  await cdp.ev(`(function(){ const el = document.querySelector(${JSON.stringify(selector)});
    el.focus(); if (el.value !== undefined) { el.value = ''; } })()`);
  await cdp.send("Input.insertText", { text });
  const actual = await cdp.ev(`document.querySelector(${JSON.stringify(selector)}).value`);
  console.log(`  [fill] ${desc} = "${text}" (实际: "${actual}")`);
  if (actual !== text) throw new Error(`输入校验失败: 期望 "${text}" 实际 "${actual}"`);
}

async function login(cdp) {
  console.log("\n== 录制：登录 ==");
  emit(`await page.GetByPlaceholder("请输入登录名").FillAsync("${USER}");`);
  emit(`await page.GetByPlaceholder("请输入密码").FillAsync("${PASS}");`);
  emit(`await page.GetByRole(AriaRole.Button, new() { Name = "登录" }).ClickAsync();`);
  await realFill(cdp, 'input[placeholder="请输入登录名"]', USER, "登录名");
  await realFill(cdp, 'input[placeholder="请输入密码"]', PASS, "密码");
  await realClick(cdp, "button.login-button", "登录按钮");
  // 等登录后主界面（URL 变化或菜单出现）
  for (let i = 0; i < 40; i++) {
    await sleep(500);
    const url = await cdp.ev("location.href");
    if (!url.includes("/login")) { console.log("  登录后 URL:", url); break; }
  }
  await sleep(2500);
}

async function dumpMenus(cdp) {
  console.log("\n== 登录后结构侦察 ==");
  const info = await cdp.ev(`JSON.stringify((function(){
    const vis = (el) => { const r = el.getBoundingClientRect(); const s = getComputedStyle(el);
      return r.width > 0 && r.height > 0 && s.visibility !== 'hidden' && s.display !== 'none'; };
    const menus = [...document.querySelectorAll('[class*=menu] a, [class*=menu] li, [class*=menu] span, .el-menu-item, .el-submenu__title')]
      .filter(vis).map(el => ({ tag: el.tagName.toLowerCase(), text: (el.innerText||'').trim().slice(0,24), cls: (el.className||'').toString().slice(0,60) }))
      .filter(m => m.text);
    const iframes = [...document.querySelectorAll('iframe')].map(f => ({ id: f.id||'', name: f.name||'', src: (f.src||'').slice(0,90) }));
    const btns = [...document.querySelectorAll('button')].filter(vis).map(b => (b.innerText||'').trim()).filter(Boolean).slice(0,20);
    return { url: location.href, title: document.title, menus: menus.slice(0,40), iframes, btns };
  })())`);
  const r = JSON.parse(info);
  console.log("URL:", r.url, "| 标题:", r.title);
  console.log("-- 菜单项 (" + r.menus.length + ") --");
  r.menus.forEach((m) => console.log(`  ${m.tag} "${m.text}" cls=${m.cls}`));
  console.log("-- iframe (" + r.iframes.length + ") --");
  r.iframes.forEach((f) => console.log(`  id=${f.id} name=${f.name} src=${f.src}`));
  console.log("-- 按钮 --", JSON.stringify(r.btns));
}

const { cdp, target } = await attachToStudioPage();
console.log("已附着:", target.url);
try {
  const mode = process.argv[2] || "all";
  await cdp.send("Page.navigate", { url: SUT });
  for (let i = 0; i < 40; i++) { await sleep(500);
    if (await cdp.ev(`document.querySelectorAll('input').length`) > 0) break; }
  await sleep(800);
  if (mode === "login" || mode === "all") await login(cdp);
  if (mode === "menus" || mode === "all") await dumpMenus(cdp);
} finally {
  writeFileSync(OUT, emitted.join("\n") + "\n", "utf8");
  console.log("\n已写出 " + emitted.length + " 行录制代码 →", OUT.pathname);
  cdp.close();
}
