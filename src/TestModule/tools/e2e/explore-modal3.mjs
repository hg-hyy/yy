// 深挖 modal 3：点「新增」后全文档弹窗清单 + 链接配置区 DOM 概要
import { attachToStudioPage, sleep } from "./cdp.mjs";
import { ensureLoggedIn, clickMenu, waitFrameReady, realClickByText, frameRoot } from "./sut.mjs";

const { cdp } = await attachToStudioPage();
try {
  await ensureLoggedIn(cdp);
  await clickMenu(cdp, "采集配置");
  await waitFrameReady(cdp, "button", 25000);
  await sleep(1500);
  await realClickByText(cdp, "新建", "新建按钮", frameRoot());
  await sleep(2500);
  await realClickByText(cdp, "新增", "链接配置-新增", frameRoot());
  await sleep(2000);

  const full = await cdp.ev(`JSON.stringify((function(){
    const d = ${frameRoot()};
    const dialogs = [...d.querySelectorAll('.el-dialog, [role=dialog], .el-drawer')].map(dg => ({
      title: (dg.querySelector('.el-dialog__title')||{}).innerText || '(drawer/no-title)',
      vis: (() => { const r = dg.getBoundingClientRect(); return r.width>0&&r.height>0; })(),
      inputs: [...dg.querySelectorAll('input,textarea')].map(i => i.placeholder||i.name||'(no-ph)'),
      tables: dg.querySelectorAll('.el-table').length,
      buttons: [...dg.querySelectorAll('button')].map(b => (b.innerText||'').trim()).filter(Boolean)
    }));
    const labels = [...d.querySelectorAll('.el-form-item__label')];
    const linkLabel = labels.find(l => l.innerText.trim() === '链接配置');
    let near = '';
    if (linkLabel) {
      const p = linkLabel.closest('.el-form-item');
      near = p ? p.outerHTML.slice(0, 500).replace(/\\s+/g, ' ') : '(no form-item)';
    }
    return { dialogCount: dialogs.length, dialogs, near };
  })())`);
  console.log(full);
} finally { cdp.close(); }
