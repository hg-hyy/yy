// 复现 explore-modal5 失败序列：clickMenu(采集配置) → waitFrameReady → 找新建
import { attachToStudioPage, sleep } from "./cdp.mjs";
import { ensureLoggedIn, clickMenu, waitFrameReady, frameRoot } from "./sut.mjs";

const { cdp } = await attachToStudioPage();
try {
  await ensureLoggedIn(cdp);
  console.log("登录后 url:", await cdp.ev("location.href"));
  await clickMenu(cdp, "采集配置");
  const ready = await waitFrameReady(cdp, "button", 25000);
  console.log("waitFrameReady:", ready);
  await sleep(1500);
  const dbg = await cdp.ev(`JSON.stringify((function(){
    const f = document.querySelector("iframe");
    if (!f) return { err: "no iframe element" };
    const d = f.contentDocument;
    const vis = (e) => { const r = e.getBoundingClientRect(); const s = getComputedStyle(e);
      return r.width>0&&r.height>0&&s.visibility!=='hidden'&&s.display!=='none'; };
    return {
      iframeId: f.id, src: f.src.slice(0,80),
      readyState: d.readyState, url: d.location.href,
      btnTotal: d.querySelectorAll("button").length,
      newBtnExact: [...d.querySelectorAll("button")].filter(b => (b.innerText||"").trim() === "新建").length,
      newBtnContains: [...d.querySelectorAll("button")].filter(b => (b.innerText||"").includes("新建")).length,
      visibleBtns: [...d.querySelectorAll("button")].filter(vis).map(b => (b.innerText||"").trim()).filter(Boolean).slice(0,10),
      iframeCount: document.querySelectorAll("iframe").length
    };
  })())`);
  console.log("dbg:", dbg);
} finally { cdp.close(); }
