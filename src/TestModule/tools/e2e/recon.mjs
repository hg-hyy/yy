// 阶段 0：附着 TestStudio WebView2 → 导航到 SUT 登录页 → 输出页面结构侦察报告
// 用法：node recon.mjs [url]
import { attachToStudioPage, sleep } from "./cdp.mjs";

const URL_ARG = process.argv[2] || "https://192.168.18.149/login";

const { cdp, target } = await attachToStudioPage();
console.log("已附着 target:", target.url, "(", target.title, ")");

// 导航到 SUT（等价产品链 OnCodeGen 里的 page.GotoAsync(Url)）
await cdp.send("Page.navigate", { url: URL_ARG });
const deadline = Date.now() + 20000;
while (Date.now() < deadline) {
  await sleep(400);
  const st = await cdp.ev("document.readyState");
  if (st === "complete") break;
}
// SPA 渲染等待：直到出现可见输入控件或超时（大包 Vue 应用首屏可能 >3s）
const renderDeadline = Date.now() + 15000;
while (Date.now() < renderDeadline) {
  const n = await cdp.ev(`document.querySelectorAll('input,textarea,select').length`);
  if (n > 0) break;
  await sleep(500);
}
await sleep(800); // 等布局稳定
console.log("当前 URL:", await cdp.ev("location.href"));
console.log("标题:", await cdp.ev("document.title"));

// 结构侦察：表单控件 / 按钮 / iframe / 框架痕迹
const recon = await cdp.ev(`JSON.stringify((function(){
  const vis = (el) => { const r = el.getBoundingClientRect(); const s = getComputedStyle(el);
    return r.width > 0 && r.height > 0 && s.visibility !== 'hidden' && s.display !== 'none'; };
  const inputs = [...document.querySelectorAll('input,textarea,select')].filter(vis).map(el => ({
    tag: el.tagName.toLowerCase(), type: el.type || '', id: el.id || '',
    name: el.name || '', cls: (el.className||'').toString().slice(0,60),
    ph: el.placeholder || '', label: (el.labels && el.labels[0]) ? el.labels[0].textContent.trim().slice(0,30) : ''
  }));
  const buttons = [...document.querySelectorAll('button,a[href],div[role=button],input[type=submit]')].filter(vis)
    .map(el => ({ tag: el.tagName.toLowerCase(), text: (el.innerText||el.value||'').trim().slice(0,30), cls: (el.className||'').toString().slice(0,50) }))
    .filter(b => b.text).slice(0, 25);
  const iframes = [...document.querySelectorAll('iframe')].map(f => ({ id: f.id||'', name: f.name||'', src: (f.src||'').slice(0,80), cls: (f.className||'').toString().slice(0,40) }));
  return {
    url: location.href, title: document.title,
    inputs, buttons, iframes,
    hasVue: !!window.Vue, hasReact: !!window.React,
    bodyClass: document.body.className.slice(0,80)
  };
})())`);
const r = JSON.parse(recon);
console.log("\n===== 侦察报告 =====");
console.log("框架痕迹: Vue=" + r.hasVue + " React=" + r.hasReact + " bodyClass=" + r.bodyClass);
console.log("\n-- 输入控件 (" + r.inputs.length + ") --");
r.inputs.forEach((i) => console.log(`  ${i.tag}[type=${i.type}] id=${i.id} name=${i.name} ph=${i.ph} label=${i.label} cls=${i.cls}`));
console.log("\n-- 可点击元素 (" + r.buttons.length + ") --");
r.buttons.forEach((b) => console.log(`  ${b.tag} "${b.text}" cls=${b.cls}`));
console.log("\n-- iframe (" + r.iframes.length + ") --");
r.iframes.forEach((f) => console.log(`  id=${f.id} name=${f.name} src=${f.src} cls=${f.cls}`));

cdp.close();
