// 深挖 modal：点「新增」N 次 → 验证同构输入行痛点（N 组完全相同的 input）
// 只读探索，最后点取消，不落数据
import { attachToStudioPage, sleep } from "./cdp.mjs";
import { ensureLoggedIn, clickMenu, waitFrameReady, realClick, realClickByText, frameRoot } from "./sut.mjs";

const { cdp } = await attachToStudioPage();
try {
  await ensureLoggedIn(cdp);
  await clickMenu(cdp, "采集配置");
  await waitFrameReady(cdp, "button", 25000);
  await sleep(1500);
  await realClick(cdp, "button.el-button--primary", "新建按钮", frameRoot());
  await sleep(2500);

  const dumpInputs = async (label) => {
    const r = await cdp.ev(`JSON.stringify((function(){
      const d = ${frameRoot()};
      const dlg = d.querySelector('.el-dialog, [role=dialog]');
      if (!dlg) return { err: 'no dialog' };
      const vis = (el) => { const r = el.getBoundingClientRect(); const s = getComputedStyle(el);
        return r.width>0&&r.height>0&&s.visibility!=='hidden'&&s.display!=='none'; };
      const inputs = [...dlg.querySelectorAll('input,textarea')].filter(vis).map((i, idx) => ({
        idx, ph: i.placeholder||'', name: i.name||'', id: i.id||'',
        row: (() => { let p = i.closest('.el-form-item, .el-row, tr, .form-row');
          return p ? (p.className||'').toString().slice(0,50) : '(none)'; })()
      }));
      const labels = [...dlg.querySelectorAll('.el-form-item__label')].map(l => (l.innerText||'').trim());
      return { dialogTitle: (dlg.querySelector('.el-dialog__title')||{}).innerText,
        inputCount: inputs.length, inputs, labels,
        selects: dlg.querySelectorAll('.el-select').length,
        checkboxes: dlg.querySelectorAll('.el-checkbox').length,
        radios: dlg.querySelectorAll('.el-radio').length };
    })())`);
    console.log(`\n-- ${label} --`);
    console.log(r);
  };

  await dumpInputs("弹窗初始");
  // 点两次「新增」（按文本精确定位，避免误点关闭 X）
  for (let n = 1; n <= 2; n++) {
    await realClickByText(cdp, "新增", `弹窗内新增 x${n}`, frameRoot());
    await sleep(1200);
    await dumpInputs(`点击新增 x${n} 后`);
  }
} finally { cdp.close(); }
