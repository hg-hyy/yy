// 深挖系统状态页：6 个 chart 容器里到底出几张图、图例是什么、需要什么条件
import { attachToStudioPage, sleep } from "./cdp.mjs";

const FRAME_SEL = 'iframe[name^="radpFrame"]';
const { cdp } = await attachToStudioPage(9222);

const PROBE = `(function(){
  const f = document.querySelector(${JSON.stringify(FRAME_SEL)});
  const d = f && f.contentDocument; if (!d) return JSON.stringify({err:'no-doc'});
  const txt = (d.body.innerText || '').replace(/\\s+/g,' ').trim();
  const clsOf = (e) => String((e.getAttribute && e.getAttribute('class')) || '');
  return JSON.stringify({
    url: d.location.href,
    textLen: txt.length,
    text: txt.slice(0, 800),
    svgCount: d.querySelectorAll('svg').length,
    svgBoxes: [...d.querySelectorAll('svg')].map(s => {
      const r = s.getBoundingClientRect();
      return { w: Math.round(r.width), h: Math.round(r.height),
               paths: s.querySelectorAll('path').length,
               texts: s.querySelectorAll('text').length,
               head: (s.textContent||'').replace(/\\s+/g,' ').slice(0,100) };
    }),
    charts: [...d.querySelectorAll('.chart-view')].map(e => {
      const box = e.querySelector('.chart-container') || e;
      return { cls: clsOf(e), svg: box.querySelectorAll('svg').length,
               cv: box.querySelectorAll('canvas').length,
               h: Math.round(box.getBoundingClientRect().height),
               t: (e.innerText||'').replace(/\\s+/g,' ').slice(0,90) };
    }),
    has: {
      cpu: txt.includes('CPU使用率'), mem: txt.includes('内存使用率'),
      disk: txt.includes('磁盘使用率'), diskWrite: txt.includes('磁盘写入总量'),
      upper: txt.includes('上位机'), lower: txt.includes('下位机')
    },
    selects: [...d.querySelectorAll('.el-select input')].map(i => ({ ph: i.placeholder, v: i.value })),
    btns: [...d.querySelectorAll('button')].map(b => (b.innerText||'').trim()).filter(Boolean)
  }, null, 1);
})()`;

const check = async (tag) => {
  const j = JSON.parse(await cdp.ev(PROBE));
  console.log(`\n----- ${tag} -----`);
  console.log(`url=${j.url} textLen=${j.textLen} svg=${j.svgCount} charts=${(j.charts || []).length}`);
  console.log("has:", JSON.stringify(j.has));
  console.log("text:", j.text.slice(0, 400));
  (j.charts || []).forEach((c, i) => console.log(`  chart[${i}] svg=${c.svg} cv=${c.cv} h=${c.h} "${c.t}"`));
  (j.svgBoxes || []).forEach((s, i) => console.log(`  svg[${i}] ${s.w}x${s.h} paths=${s.paths} texts=${s.texts} "${s.head}"`));
  return j;
};

const cur = await cdp.ev(`(function(){ const f=document.querySelector(${JSON.stringify(FRAME_SEL)});
  try { return f.contentDocument.location.href; } catch(e){ return null; } })()`);
if (!cur || !cur.includes("historyData")) {
  await cdp.ev(`(function(){ window.postMessage(JSON.stringify({ postName:"radp::jumpMenu",
    data:{ value:"scwg_sbgl_sys_state", params:{}, isReset:false } }), "*"); })()`);
  for (let i = 0; i < 30; i++) {
    await sleep(400);
    const u = await cdp.ev(`(function(){ const f=document.querySelector(${JSON.stringify(FRAME_SEL)});
      try { return f.contentDocument.location.href; } catch(e){ return null; } })()`);
    if (u && u.includes("historyData")) break;
  }
}

await check("进入后立刻");
await sleep(8000);
await check("等 8s");

const box = await cdp.ev(`(function(){
  const f = document.querySelector(${JSON.stringify(FRAME_SEL)});
  const d = f.contentDocument;
  const b = [...d.querySelectorAll('button')].find(x => (x.innerText||'').trim() === '查询');
  if (!b) return null;
  b.scrollIntoView({block:'center'}); const r = b.getBoundingClientRect();
  const fr = f.getBoundingClientRect();
  return { x: fr.left + r.left + r.width/2, y: fr.top + r.top + r.height/2 };
})()`);
if (box) {
  for (const type of ["mouseMoved", "mousePressed", "mouseReleased"])
    await cdp.send("Input.dispatchMouseEvent", { type, x: box.x, y: box.y, button: "left", clickCount: 1 });
  console.log("\n[click] 查询");
  await sleep(8000);
  await check("点查询后 8s");
} else console.log("\n未找到【查询】按钮");

cdp.close();
