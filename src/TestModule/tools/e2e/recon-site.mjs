// 整站结构侦察：菜单树 + 各页 iframe 内控件清单（输入框/按钮/表格）
import { attachToStudioPage, sleep } from "./cdp.mjs";
import { ensureLoggedIn, navigateMenuAndWait, FRAME_SEL, frameRoot, ensureFrameDoc } from "./sut.mjs";

const { cdp } = await attachToStudioPage(9222);
await cdp.send("Page.enable");
await cdp.send("Runtime.enable");

console.log("当前 URL:", await cdp.ev("location.href"));
await ensureLoggedIn(cdp);
await sleep(1500);

// ── 1. 菜单树结构（Element UI：一级可能是 el-menu-item 或 el-submenu）──
const menuRaw = await cdp.ev(`(function(){
  const out = [];
  document.querySelectorAll('.el-menu > li, .el-menu--horizontal > li, .el-menu-item, .el-submenu').forEach(li => {
    const isSub = li.classList.contains('el-submenu');
    const txt = (li.querySelector('.el-submenu__title') || li).innerText.trim().split('\\n')[0];
    if (!txt) return;
    if (!out.some(o => o.text === txt)) out.push({ text: txt, isSub });
  });
  return JSON.stringify(out);
})()`);
console.log("\n=== 菜单项（去重）===");
const menus = JSON.parse(menuRaw);
menus.forEach((m, i) => console.log(`  ${i}. ${m.text}${m.isSub ? "  [有子菜单]" : ""}`));

// ── 2. 页面主体框架：iframe 清单 + 顶层控件 ──
const frames = await cdp.ev(`(function(){
  return JSON.stringify([...document.querySelectorAll('iframe')].map(f => {
    let ok = false; try { ok = !!f.contentDocument && f.contentDocument.readyState === 'complete'; } catch {}
    const r = f.getBoundingClientRect();
    return { name: f.name, id: f.id, src: (f.src||'').slice(0, 110), reachable: ok,
             size: Math.round(r.width)+'x'+Math.round(r.height) };
  }));
})()`);
console.log("\n=== iframe 清单 ===");
JSON.parse(frames).forEach(f => console.log(`  name="${f.name}" id="${f.id}" ${f.size} reachable=${f.reachable}\n     src=${f.src}`));

const topCtl = await cdp.ev(`(function(){
  const vis = (e) => { const r = e.getBoundingClientRect(); return r.width>0 && r.height>0; };
  const btns = [...document.querySelectorAll('button')].filter(vis)
    .map(b => (b.innerText||'').trim()).filter(t => t && t.length < 12);
  const inputs = [...document.querySelectorAll('input')].filter(vis)
    .map(i => i.placeholder || i.name || i.className.split(' ')[0]);
  return JSON.stringify({ buttons: [...new Set(btns)], inputs: [...new Set(inputs)] });
})()`);
const tc = JSON.parse(topCtl);
console.log("\n=== 顶层(主页面)控件 ===");
console.log("  按钮:", tc.buttons.join(" | ") || "(无)");
console.log("  输入:", tc.inputs.join(" | ") || "(无)");

cdp.close();
