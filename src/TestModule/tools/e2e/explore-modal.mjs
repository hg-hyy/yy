// 采集配置 modal 侦察：打开「新建」弹窗 → 对比弹窗内外 input（验证重复表单痛点）
// 只打开+填充+取消，不落任何数据
import { attachToStudioPage, sleep } from "./cdp.mjs";
import { ensureLoggedIn, clickMenu, realClick, waitFrameReady, frameRoot } from "./sut.mjs";

const { cdp, target } = await attachToStudioPage();
console.log("已附着:", target.url);
try {
  await ensureLoggedIn(cdp);
  // 到采集配置菜单
  await clickMenu(cdp, "采集配置");
  const ready = await waitFrameReady(cdp, "button", 25000);
  console.log("iframe 就绪:", ready);
  await sleep(1500);

  // 弹窗前：iframe 内 input 清单
  const before = await cdp.ev(`(function(){
    const d = ${frameRoot()};
    const vis = (el) => { const r = el.getBoundingClientRect(); const s = getComputedStyle(el);
      return r.width > 0 && r.height > 0 && s.visibility !== 'hidden' && s.display !== 'none'; };
    return JSON.stringify([...d.querySelectorAll('input')].filter(vis)
      .map(i => ({ ph: i.placeholder||'', cls: (i.className||'').toString().slice(0,40) })));
  })()`);
  console.log("弹窗外 input:", before);

  // 点「新建」（iframe 内，走带偏移修正的 realClick）
  await realClick(cdp, "button.el-button--primary", "新建按钮", frameRoot());
  console.log("已点击新建");
  await sleep(2500);

  // 弹窗后：弹窗内外 input 对比
  const after = await cdp.ev(`(function(){
    const d = ${frameRoot()};
    const vis = (el) => { const r = el.getBoundingClientRect(); const s = getComputedStyle(el);
      return r.width > 0 && r.height > 0 && s.visibility !== 'hidden' && s.display !== 'none'; };
    const inDialog = (el) => !!el.closest('.el-dialog, .el-message-box, [role=dialog]');
    const pick = (el) => ({ ph: el.placeholder||'', cls: (el.className||'').toString().slice(0,40),
      inDialog: inDialog(el), tag: el.tagName.toLowerCase() });
    const all = [...d.querySelectorAll('input,textarea')].filter(vis).map(pick);
    const dialogs = [...d.querySelectorAll('.el-dialog, [role=dialog]')].filter(vis).map(dg => ({
      title: (dg.querySelector('.el-dialog__title')||{}).innerText || '',
      cls: (dg.className||'').toString().slice(0,60),
      inputs: [...dg.querySelectorAll('input,textarea')].filter(vis).map(pick)
    }));
    const buttons = [...d.querySelectorAll('.el-dialog button, .el-message-box button')].filter(vis)
      .map(b => (b.innerText||'').trim());
    return JSON.stringify({ all, dialogs, buttons }, null, 1);
  })()`);
  console.log("\n===== 弹窗打开后结构 =====");
  console.log(after);
} finally { cdp.close(); }
