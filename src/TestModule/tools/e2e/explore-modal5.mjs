// 诊断（稳健版）：navigateMenuAndWait + 新增行行为
import { attachToStudioPage, sleep } from "./cdp.mjs";
import { ensureLoggedIn, navigateMenuAndWait, realClickByText, realFill, frameRoot } from "./sut.mjs";

const { cdp } = await attachToStudioPage();
try {
  await ensureLoggedIn(cdp);
  const ok = await navigateMenuAndWait(cdp, "采集配置", "button", 30000);
  console.log("导航就绪:", ok);
  await sleep(1000);
  await realClickByText(cdp, "新建", "新建按钮", frameRoot());
  await sleep(2500);

  const probe = async (label) => {
    const r = await cdp.ev(`JSON.stringify((function(){
      const d = ${frameRoot()};
      return { rows: d.querySelectorAll('.el-dialog .el-table__row').length,
        rowInputs: d.querySelectorAll('.el-dialog .el-table__row input').length,
        cells: [...d.querySelectorAll('.el-dialog .el-table__row td')].slice(0,12).map(td => (td.innerText||'').trim().slice(0,14)),
        msgs: [...d.querySelectorAll('.el-message__content')].map(m => (m.innerText||'').trim()) };
    })())`);
    console.log(label, r);
  };

  await probe("初始:");
  await realClickByText(cdp, "新增", "新增行", frameRoot());
  await sleep(1500);
  await probe("新增 x1 后:");

  await realFill(cdp, 'input[placeholder="支持数字、字母、下划线、横杠、#"]', "E2E-TEST", "客户端id", frameRoot());
  await realFill(cdp, 'input[placeholder="请输入配置名称"]', "e2e回归专用", "名称", frameRoot());
  await realClickByText(cdp, "新增", "新增行", frameRoot());
  await sleep(1500);
  await probe("填必填后新增:");

  await realClickByText(cdp, "新增", "新增行", frameRoot());
  await sleep(1500);
  await probe("再新增一次:");
} finally { cdp.close(); }
