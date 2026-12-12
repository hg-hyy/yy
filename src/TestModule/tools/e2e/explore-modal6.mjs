// 行内输入框属性特征 + 弹窗包裹层结构（为产品机制设计取证）
import { attachToStudioPage, sleep } from "./cdp.mjs";
import { ensureLoggedIn, navigateMenuAndWait, realClickByText, realFill, frameRoot } from "./sut.mjs";

const { cdp } = await attachToStudioPage();
try {
  await ensureLoggedIn(cdp);
  await navigateMenuAndWait(cdp, "采集配置", "button", 30000);
  await sleep(800);
  await realClickByText(cdp, "新建", "新建按钮", frameRoot());
  await sleep(2200);
  await realClickByText(cdp, "新增", "新增行", frameRoot());
  await sleep(1200);
  await realClickByText(cdp, "新增", "新增行", frameRoot());
  await sleep(1200);

  const r = await cdp.ev(`JSON.stringify((function(){
    const d = ${frameRoot()};
    const rows = [...d.querySelectorAll('.el-dialog .el-table__row')];
    const inputs = [...d.querySelectorAll('.el-dialog .el-table__row input')].slice(0, 12).map(i => ({
      ph: i.placeholder || '', name: i.name || '', id: i.id || '',
      cls: (i.className||'').toString().slice(0,40),
      rowIdx: (() => { const tr = i.closest('.el-table__row'); return rows.indexOf(tr); })(),
      cellIdx: (() => { const td = i.closest('td'); return [...td.parentElement.children].indexOf(td); })()
    }));
    const wrap = d.querySelector('.el-dialog__wrapper');
    const dlg = d.querySelector('.el-dialog');
    return {
      rowCount: rows.length,
      inputs,
      dialogWrapper: wrap ? { style: (wrap.getAttribute('style')||'').slice(0,60),
        display: getComputedStyle(wrap).display } : null,
      dialogCls: dlg ? (dlg.className||'').toString() : null,
      // 模拟 Playwright 默认 strict 行为：同 placeholder 的匹配数
      dupPh: (() => { const m = {}; inputs.forEach(i => { m[i.ph] = (m[i.ph]||0)+1; }); return m; })()
    };
  })())`);
  console.log(r);
} finally { cdp.close(); }
