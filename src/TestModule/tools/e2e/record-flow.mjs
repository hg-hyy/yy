// 阶段 1（正式）：真实浏览器脚本化录制 —— 富岛安全隔离网关「数采查询」全流程
// 覆盖：登录(主页面) → 菜单(主页面) → iframe 输入 → iframe 查询 → iframe 表格行 →
//       iframe 断言 → 菜单切换(主页面) → 新 iframe 查询 → iframe 可见性断言
// 每个动作用 CDP Input 域派发真实鼠标事件（elementFromPoint 命中校验），
// 同步产出 playwright codegen 风格 C# 代码 → recorded.cs
import { attachToStudioPage, sleep } from "./cdp.mjs";
import { writeFileSync } from "node:fs";

const SUT = "https://192.168.18.149/login";
const USER = "administrator";
const PASS = "ra@210619dp1";
const OUT = new URL("./recorded.cs", import.meta.url);

const emitted = [];
const emit = (line) => { emitted.push(line); console.log("  [recorded] " + line); };

// ── 真实事件原语 ──
async function realClick(cdp, selector, desc, root = "document") {
  const box = await cdp.ev(`(function(){
    const el = ${root}.querySelector(${JSON.stringify(selector)});
    if (!el) return null;
    el.scrollIntoView({block:'center'});
    const r = el.getBoundingClientRect();
    return { x: r.left + r.width/2, y: r.top + r.height/2 };
  })()`);
  if (!box) throw new Error("未找到元素: " + selector);
  const hit = await cdp.ev(`(function(){
    const el = document.elementFromPoint(${box.x}, ${box.y});
    return el ? (el.closest(${JSON.stringify(selector)}) ? 'hit' : 'miss:' + el.tagName) : 'null';
  })()`);
  if (hit !== "hit") throw new Error(`命中校验失败(${hit}): ${selector}`);
  for (const type of ["mouseMoved", "mousePressed", "mouseReleased"])
    await cdp.send("Input.dispatchMouseEvent", { type, x: box.x, y: box.y, button: "left", clickCount: 1 });
  console.log(`  [click] ${desc}`);
}

async function realFill(cdp, selector, text, desc, root = "document") {
  await realClick(cdp, selector, desc, root);
  await cdp.ev(`(function(){ const el = ${root}.querySelector(${JSON.stringify(selector)});
    el.focus(); el.value=''; el.dispatchEvent(new Event('input',{bubbles:true})); })()`);
  await cdp.send("Input.insertText", { text });
  const actual = await cdp.ev(`${root === 'document' ? 'document' : 'document.querySelector("iframe").contentDocument'}.querySelector(${JSON.stringify(selector)}).value`);
  if (actual !== text) throw new Error(`输入校验失败: 期望 "${text}" 实际 "${actual}"`);
  console.log(`  [fill] ${desc} = "${text}"`);
}

/** 主页面菜单点击（elementFromPoint 校验 + 真实事件） */
async function clickMenu(cdp, name) {
  const box = await cdp.ev(`(function(){
    const el = [...document.querySelectorAll('.el-menu-item')].find(i => i.innerText.trim() === ${JSON.stringify(name)});
    if (!el) return null;
    el.scrollIntoView({block:'center'});
    const r = el.getBoundingClientRect();
    return { x: r.left + r.width/2, y: r.top + r.height/2 };
  })()`);
  if (!box) throw new Error("未找到菜单: " + name);
  const hit = await cdp.ev(`(function(){
    const el = document.elementFromPoint(${box.x}, ${box.y});
    const mi = el && el.closest('.el-menu-item');
    return mi && mi.innerText.trim() === ${JSON.stringify(name)} ? 'hit' : 'miss';
  })()`);
  if (hit !== "hit") throw new Error(`菜单命中失败: ${name}`);
  for (const type of ["mouseMoved", "mousePressed", "mouseReleased"])
    await cdp.send("Input.dispatchMouseEvent", { type, x: box.x, y: box.y, button: "left", clickCount: 1 });
  console.log(`  [menu] ${name}`);
}

/** 等 iframe 内容就绪（contentDocument complete 且出现目标选择器） */
async function waitFrameReady(cdp, selector = ".el-table", timeoutMs = 20000) {
  const dl = Date.now() + timeoutMs;
  while (Date.now() < dl) {
    await sleep(500);
    const ok = await cdp.ev(`(function(){
      const f = document.querySelector('iframe');
      if (!f) return false;
      try { const d = f.contentDocument;
        return d && d.readyState === 'complete' && d.querySelector(${JSON.stringify(selector)}); } catch { return false; }
    })()`);
    if (ok) return true;
  }
  return false;
}

// ── 录制场景 ──
const { cdp, target } = await attachToStudioPage();
console.log("已附着:", target.url);
console.log("\n========== 开始脚本化录制 ==========");
try {
  // 0. 导航到登录页（强制全新会话）
  await cdp.send("Network.enable");
  await cdp.send("Network.clearBrowserCookies");
  await cdp.ev("localStorage.clear(); sessionStorage.clear();");
  emit(`await page.GotoAsync("${SUT}");`);
  await cdp.send("Page.navigate", { url: SUT });
  for (let i = 0; i < 40; i++) { await sleep(500);
    if (await cdp.ev(`document.querySelectorAll('input').length`) > 0) break; }
  await sleep(800);

  // 1. 登录（主页面）
  console.log("\n-- 步骤 1：登录（主页面）--");
  emit(`await page.GetByPlaceholder("请输入登录名").FillAsync("${USER}");`);
  emit(`await page.GetByPlaceholder("请输入密码").FillAsync("${PASS}");`);
  emit(`await page.GetByRole(AriaRole.Button, new() { Name = "登录" }).ClickAsync();`);
  await realFill(cdp, 'input[placeholder="请输入登录名"]', USER, "登录名");
  await realFill(cdp, 'input[placeholder="请输入密码"]', PASS, "密码");
  await realClick(cdp, "button.login-button", "登录按钮");
  for (let i = 0; i < 40; i++) { await sleep(500);
    if (!(await cdp.ev("location.href")).includes("/login")) break; }
  await sleep(2500);
  console.log("  登录后:", await cdp.ev("location.href"));

  // 2. 主页面点击菜单「数据查询」（Locator + Filter(HasText) 形态）
  console.log("\n-- 步骤 2：菜单「数据查询」（主页面）--");
  emit(`await page.Locator("li.el-menu-item").Filter(new() { HasText = "数据查询" }).ClickAsync();`);
  await clickMenu(cdp, "数据查询");
  await waitFrameReady(cdp, ".el-table");
  await sleep(1500);

  // 3. iframe 内输入标签点（内联 FrameLocator）
  console.log("\n-- 步骤 3：iframe 输入标签点 --");
  emit(`await page.FrameLocator("iframe").GetByPlaceholder("请输入标签点").FillAsync("C.D.TAG1");`);
  await realFill(cdp, 'input[placeholder="请输入标签点"]', "C.D.TAG1", "标签点",
    'document.querySelector("iframe").contentDocument');

  // 4. iframe 内点击查询
  console.log("\n-- 步骤 4：iframe 点击查询 --");
  emit(`await page.FrameLocator("iframe").GetByRole(AriaRole.Button, new() { Name = "查询" }).ClickAsync();`);
  await realClick(cdp, "button:not(.el-button--text)", "查询按钮",
    'document.querySelector("iframe").contentDocument');
  await sleep(3000);

  // 5. iframe 内点击表格第一行
  console.log("\n-- 步骤 5：iframe 点击表格首行 --");
  emit(`await page.FrameLocator("iframe").Locator(".el-table__row").First.ClickAsync();`);
  await realClick(cdp, ".el-table__row", "表格首行",
    'document.querySelector("iframe").contentDocument');
  await sleep(800);

  // 6. iframe 内文本断言
  console.log("\n-- 步骤 6：iframe 文本断言 --");
  emit(`await Expect(page.FrameLocator("iframe").Locator(".el-table__body")).ToContainTextAsync("ns=2;s=C.D.TAG1");`);
  const rowText = await cdp.ev(`(document.querySelector("iframe").contentDocument.querySelector(".el-table__body")||{}).innerText || ""`);
  console.log("  表格实际文本(前80字):", rowText.slice(0, 80).replace(/\n/g, " "));

  // 7. 主页面切换到「采集配置」（page. 直调 → 回主页面，iframe 整体替换）
  console.log("\n-- 步骤 7：菜单「采集配置」（主页面，iframe 将替换）--");
  emit(`await page.Locator("li.el-menu-item").Filter(new() { HasText = "采集配置" }).ClickAsync();`);
  await clickMenu(cdp, "采集配置");
  await waitFrameReady(cdp, ".el-table");
  await sleep(1500);

  // 8. 新 iframe 内点击查询
  console.log("\n-- 步骤 8：新 iframe 点击查询 --");
  emit(`await page.FrameLocator("iframe").GetByRole(AriaRole.Button, new() { Name = "查询" }).ClickAsync();`);
  await realClick(cdp, "button:not(.el-button--text)", "查询按钮",
    'document.querySelector("iframe").contentDocument');
  await sleep(3000);

  // 9. 新 iframe 可见性断言
  console.log("\n-- 步骤 9：iframe 可见性断言 --");
  emit(`await Expect(page.FrameLocator("iframe").Locator(".el-table__row").First).ToBeVisibleAsync();`);
  const rowVisible = await cdp.ev(`(function(){ const r = document.querySelector("iframe").contentDocument.querySelector(".el-table__row");
    if (!r) return 'none'; const b = r.getBoundingClientRect(); return b.width > 0 && b.height > 0; })()`);
  console.log("  表格首行可见:", rowVisible);

  console.log("\n========== 录制完成 ==========");
} finally {
  writeFileSync(OUT, emitted.join("\n") + "\n", "utf8");
  console.log("已写出 " + emitted.length + " 行 →", OUT.pathname);
  cdp.close();
}
