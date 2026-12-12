// 菜单页探索：点击指定菜单 → 等 iframe 加载 → 输出 iframe 内部结构
// 用法：node explore.mjs <菜单名>
import { attachToStudioPage, sleep } from "./cdp.mjs";

const MENU = process.argv[2];
if (!MENU) { console.error("用法: node explore.mjs <菜单名>"); process.exit(2); }

const { cdp, target } = await attachToStudioPage();
console.log("已附着:", target.url);
try {
  // 确保在主界面（不在登录页）
  if ((await cdp.ev("location.href")).includes("/login")) {
    await cdp.send("Page.navigate", { url: "https://192.168.18.149/index/" });
    await sleep(3000);
  }

  // 点击菜单（真实鼠标事件 + elementFromPoint 命中校验）
  const box = await cdp.ev(`(function(){
    const items = [...document.querySelectorAll('.el-menu-item')];
    const el = items.find(i => i.innerText.trim() === ${JSON.stringify(MENU)});
    if (!el) return null;
    el.scrollIntoView({block:'center'});
    const r = el.getBoundingClientRect();
    return { x: r.left + r.width/2, y: r.top + r.height/2 };
  })()`);
  if (!box) throw new Error("未找到菜单: " + MENU);
  const hit = await cdp.ev(`(function(){
    const el = document.elementFromPoint(${box.x}, ${box.y});
    return el && el.closest('.el-menu-item') && el.closest('.el-menu-item').innerText.trim() === ${JSON.stringify(MENU)} ? 'hit' : 'miss';
  })()`);
  if (hit !== "hit") throw new Error("菜单命中失败: " + hit);
  for (const type of ["mouseMoved", "mousePressed", "mouseReleased"])
    await cdp.send("Input.dispatchMouseEvent", { type, x: box.x, y: box.y, button: "left", clickCount: 1 });
  console.log(`已点击菜单「${MENU}」`);

  // 等 iframe 内容变化（src 改变且加载完成）
  let frameInfo = null;
  for (let i = 0; i < 40; i++) {
    await sleep(500);
    frameInfo = await cdp.ev(`(function(){
      const f = document.querySelector('iframe');
      if (!f) return null;
      let inner = null;
      try {
        const d = f.contentDocument;
        if (d && d.readyState === 'complete') {
          const vis = (el) => { const r = el.getBoundingClientRect(); const s = getComputedStyle(el);
            return r.width > 0 && r.height > 0 && s.visibility !== 'hidden' && s.display !== 'none'; };
          inner = {
            url: d.location.href, title: d.title,
            inputs: [...d.querySelectorAll('input,textarea,select')].filter(vis).map(el => ({
              ph: el.placeholder||'', type: el.type||'', cls: (el.className||'').toString().slice(0,50) })).slice(0,12),
            buttons: [...d.querySelectorAll('button')].filter(vis).map(b => (b.innerText||'').trim()).filter(Boolean).slice(0,20),
            tables: d.querySelectorAll('.el-table, table').length,
            checkboxes: d.querySelectorAll('.el-checkbox, input[type=checkbox]').length,
            selects: d.querySelectorAll('.el-select').length
          };
        }
      } catch (e) { inner = { error: String(e).slice(0,80) }; }
      return { src: f.src, id: f.id, inner };
    })()`);
    if (frameInfo && frameInfo.inner && frameInfo.inner.url) break;
  }
  console.log("\n===== iframe 结构 =====");
  console.log(JSON.stringify(frameInfo, null, 1));
} finally { cdp.close(); }
