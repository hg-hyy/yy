// 假设验证：modal 开着时，工具栏 新建 按钮的可见性判定
import { attachToStudioPage, sleep } from "./cdp.mjs";
import { ensureLoggedIn, clickMenu, waitFrameReady, realClickByText, frameRoot } from "./sut.mjs";

const { cdp } = await attachToStudioPage();
try {
  await ensureLoggedIn(cdp);
  await clickMenu(cdp, "采集配置");
  await waitFrameReady(cdp, "button", 25000);
  await sleep(1500);
  await realClickByText(cdp, "新建", "新建按钮", frameRoot());  // 打开 modal 后不关
  await sleep(2000);
  console.log("modal 已打开（遗留）");
  const st = await cdp.ev(`JSON.stringify((function(){
    const d = ${frameRoot()};
    const vis = (e) => { const r = e.getBoundingClientRect(); const s = getComputedStyle(e);
      return r.width>0&&r.height>0&&s.visibility!=='hidden'&&s.display!=='none'; };
    const btn = [...d.querySelectorAll("button")].find(b => (b.innerText||"").trim() === "新建");
    return btn ? {
      vis: vis(btn), display: getComputedStyle(btn).display,
      rect: (() => { const r = btn.getBoundingClientRect(); return { w: Math.round(r.width), h: Math.round(r.height) }; })(),
      innerText: btn.innerText, offsetParent: !!btn.offsetParent
    } : "not found";
  })())`);
  console.log("modal 开着时 新建 按钮状态:", st);
} finally { cdp.close(); }
