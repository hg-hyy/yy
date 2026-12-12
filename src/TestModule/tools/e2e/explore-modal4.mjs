// 深挖 modal 4：弹窗内 el-table 结构 + 新增按钮对表格的影响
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

  const dumpTable = async (label) => {
    const r = await cdp.ev(`JSON.stringify((function(){
      const d = ${frameRoot()};
      const tb = d.querySelector('.el-dialog .el-table');
      if (!tb) return { err: 'no table in dialog' };
      const headers = [...tb.querySelectorAll('th')].map(th => (th.innerText||'').trim());
      const rows = [...tb.querySelectorAll('.el-table__row')].map(tr =>
        [...tr.querySelectorAll('td')].map(td => (td.innerText||'').trim().slice(0,20)));
      const rowInputs = tb.querySelectorAll('.el-table__row input').length;
      return { headers, rowCount: rows.length, rows: rows.slice(0,4), rowInputs };
    })())`);
    console.log(`-- ${label} --`, r);
  };

  await dumpTable("弹窗初始表格");
  await realClickByText(cdp, "新增", "新增行", frameRoot());
  await sleep(1500);
  await dumpTable("新增 x1 后");
  await realClickByText(cdp, "新增", "新增行", frameRoot());
  await sleep(1500);
  await dumpTable("新增 x2 后");
} finally { cdp.close(); }
