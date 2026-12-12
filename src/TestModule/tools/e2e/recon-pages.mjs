// 逐页侦察：菜单树 + 每页 iframe 内控件清单（供整站录制蓝图）
import { attachToStudioPage, sleep } from "./cdp.mjs";
import { ensureLoggedIn, clickMenu, FRAME_SEL, ensureFrameDoc } from "./sut.mjs";

const { cdp } = await attachToStudioPage(9222);
await cdp.send("Page.enable");
await cdp.send("Runtime.enable");
await ensureLoggedIn(cdp);
await sleep(1200);

// ── 1. 菜单树（区分一级/二级）──
const treeRaw = await cdp.ev(`(function(){
  const out = [];
  document.querySelectorAll('.el-menu > li').forEach(li => {
    if (li.classList.contains('el-submenu')) {
      const t = (li.querySelector('.el-submenu__title') || {}).innerText || '';
      out.push({ level: 1, text: t.trim().split('\\n')[0], children: [] });
      const idx = out.length - 1;
      li.querySelectorAll('.el-menu-item').forEach(c =>
        out[idx].children.push(c.innerText.trim().split('\\n')[0]));
    } else if (li.classList.contains('el-menu-item')) {
      out.push({ level: 1, text: li.innerText.trim().split('\\n')[0], children: [] });
    }
  });
  return JSON.stringify(out);
})()`);
const tree = JSON.parse(treeRaw).filter(t => t.text);
console.log("=== 菜单树 ===");
tree.forEach((t, i) => {
  console.log(`  ${i}. ${t.text}`);
  t.children.forEach(c => console.log(`       └ ${c}`));
});

// 拍平出所有叶子（一级无子菜单 → 自身；有子 → 各子项）
const leaves = [];
tree.forEach(t => t.children.length ? t.children.forEach(c => leaves.push({ top: t.text, leaf: c }))
                                    : leaves.push({ top: null, leaf: t.text }));
console.log(`\n共 ${leaves.length} 个叶子菜单，开始逐页侦察（约 1-3 分钟）...\n`);

// ── 2. 逐页导航 + 控件清单 ──
const report = [];
for (const L of leaves) {
  const label = L.top ? `${L.top} > ${L.leaf}` : L.leaf;
  try {
    // 有二级：先点一级展开
    if (L.top) { try { await clickMenu(cdp, L.top); await sleep(600); } catch { /* 一级可能不可点 */ } }
    await clickMenu(cdp, L.leaf);
    await sleep(700);
    // 等新帧就绪
    let ready = false;
    for (let i = 0; i < 40; i++) {
      await sleep(400);
      const st = await cdp.ev(`(function(){
        const fs = document.querySelectorAll(${JSON.stringify(FRAME_SEL)});
        if (fs.length !== 1) return null;
        try { const d = fs[0].contentDocument;
          if (!d || d.readyState !== 'complete') return null;
          return (d.querySelector('.el-table') || d.querySelector('button') || d.querySelector('input')) ? fs[0].src : null;
        } catch { return null; }
      })()`);
      if (st) { ready = true; break; }
    }
    if (!ready) { report.push({ label, err: "帧未就绪" }); console.log(`  [${label}] ✗ 帧未就绪`); continue; }

    const inv = await cdp.ev(`(function(){
      const f = document.querySelector(${JSON.stringify(FRAME_SEL)});
      const d = f && f.contentDocument;
      if (!d) return null;
      const vis = (e) => { const r = e.getBoundingClientRect(); const s = getComputedStyle(e);
        return r.width>0 && r.height>0 && s.display!=='none' && s.visibility!=='hidden'; };
      const inputs = [...d.querySelectorAll('input')].filter(vis).map(i => ({
        ph: i.placeholder || '', id: i.id || '',
        cls: (i.className||'').split(' ').slice(0,2).join('.'),
        ro: i.readOnly }));
      const btns = [...new Set([...d.querySelectorAll('button')].filter(vis)
        .map(b => (b.innerText||'').trim()).filter(t => t && t.length <= 10))];
      const selects = [...d.querySelectorAll('.el-select')].filter(vis).length;
      return JSON.stringify({
        href: location.href.split('?')[0],
        frameUrl: (f.src||'').split('?')[0],
        title: (d.querySelector('.page-title,.el-card__header,.header-title,h2,h3') || {}).innerText || '',
        inputs: inputs.slice(0, 12), inputCount: inputs.length,
        btns: btns.slice(0, 16),
        tables: d.querySelectorAll('.el-table').length,
        rows: d.querySelectorAll('.el-table__row').length,
        selects
      });
    })()`);
    const I = inv ? JSON.parse(inv) : null;
    if (!I) { report.push({ label, err: "清单读取失败" }); continue; }
    report.push({ label, ...I });
    console.log(`  [${label}]`);
    console.log(`      frame=${I.frameUrl}`);
    console.log(`      输入 ${I.inputCount}: ` + I.inputs.map(i => (i.ph || i.id || i.cls) + (i.ro ? "(只读)" : "")).join(" | "));
    console.log(`      按钮: ` + (I.btns.join(" | ") || "(无)"));
    console.log(`      表格 ${I.tables} 个 / ${I.rows} 行, 下拉 ${I.selects} 个`);
  } catch (e) {
    report.push({ label, err: e.message });
    console.log(`  [${label}] ✗ ${e.message}`);
  }
}

console.log("\n=== 汇总 ===");
console.log(JSON.stringify(report.map(r => ({ label: r.label, err: r.err || null })), null, 1));
cdp.close();
