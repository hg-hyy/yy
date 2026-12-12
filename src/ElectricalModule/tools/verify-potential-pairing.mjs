#!/usr/bin/env node
/**
 * 电位名 / 中断点配对校验（铁律 59·60 的可执行闸门）
 *
 * 用法：
 *   node verify-potential-pairing.mjs                     # 校验 bin 下全部工程
 *   node verify-potential-pairing.mjs --project=<path>     # 只校验指定 .elecproj
 *   node verify-potential-pairing.mjs --quiet              # 只输出失败项
 *
 * 规则（见 docs/electrical-highlight-rules-v1.md §2.1）：
 *   1. PDP（电位定义点）与中断点的 label 必须是**电位名**，禁止器件位号（U7/U8…）
 *   2. 每个网络名在工程内出现次数 ≥ 2，且其中至少 1 处是"定义端"
 *      （定义端 = PDP / 母线；或该名作为 PDP 出现）
 *   3. 单处中断点 = 悬空引用 → 失败
 *   4. 单处 PDP = 允许（本页自足），仅提示
 *   5. PE 允许只定义不引用（永不参与电流）
 */
import { readFileSync, readdirSync, existsSync, statSync } from "node:fs";
import { resolve, join } from "node:path";

const BIN = resolve(process.cwd(), "../../TestStudio/bin/Debug/net10.0-windows10.0.19041.0/TestStudio/ElectricalProjects");

const args = process.argv.slice(2);
const quiet = args.includes("--quiet");
const projArg = args.find((a) => a.startsWith("--project="));

// 受管工程：新规则从这里开始执行；历史工程（演示/模板）只提示、不计失败。
//   --managed=A,B  指定；--all  全部工程都计入；环境变量 POTENTIAL_PAIRING_PROJECTS 可覆盖。
const MANAGED = (() => {
  if (args.includes("--all")) return null;                       // null = 全部计入
  const a = args.find((x) => x.startsWith("--managed="));
  if (a) return a.slice("--managed=".length).split(",").map((t) => t.trim()).filter(Boolean);
  const env = process.env.POTENTIAL_PAIRING_PROJECTS;
  if (env) return env.split(",").map((t) => t.trim()).filter(Boolean);
  return ["PLC控制电机起保停"];
})();

// 电位名：L / L1 / L2 / L3 / N / PE / +24V / 0V / -24V / 24V / 220V …（可带 1~2 位后缀，如 L1A）
const RE_POTENTIAL = /^(PE|N|L[123]?[A-Z]?|[+-]?\d+(\.\d+)?V|P24|M24|24V|0V)$/i;
// 器件位号（U7/U12/XT1…）——绝不允许当电位名
const RE_DEVICE_TAG = /^(U|XT|X|W|Q|K|F|S|B|H|M)\d+$/i;

let pass = 0;
let fail = 0;
let info = 0;
const lines = [];
let strictMode = true;   // 当前工程是否受管（false ⇒ 失败只算提示）

function ok(cond, msg, detail) {
  if (cond) { pass++; if (!quiet) lines.push(`  ${strictMode ? "✓" : "✓"} ${msg}`); }
  else if (strictMode) { fail++; lines.push(`  ✗ ${msg}${detail ? "  —— " + detail : ""}`); }
  else { info++; lines.push(`  · [未受管·仅提示] ${msg}${detail ? "  —— " + detail : ""}`); }
}

function checkProject(path, name) {
  strictMode = MANAGED === null || MANAGED.some((m) => name.includes(m));
  let proj;
  try { proj = JSON.parse(readFileSync(path, "utf8")); }
  catch (e) { lines.push(`\n【${name}】读取失败：${e.message}`); fail++; return; }

  const pdp = [];      // { page, title, label }
  const ips = [];      // { page, title, label }
  const busDefs = [];  // 母线定义（Busbar_WE / Busbar 等，不含 Connection_Point）
  const busConns = []; // 母线连接点（后续页引用）
  (proj.Pages || []).forEach((pg, i) => {
    let d; try { d = JSON.parse(pg.JsonContent || "{}"); } catch { return; }
    (d.cells || []).forEach((c) => {
      if (c.source) return;
      const t = String((c.data || {}).symbolType || "");
      const lb = String((c.data || {}).label || "").trim();
      // ★ 2026-10-27：电位源有两种图元 —— 定义点（6×6 斜划，贴线）与连接点（旧几何，端点接线）
      if (/^Potential_(Definition|Connection)_Point$/i.test(t)) pdp.push({ page: i, title: pg.Title, label: lb, id: c.id });
      else if (/InterruptionPoint/i.test(t)) ips.push({ page: i, title: pg.Title, label: lb });
      else if (/Busbar/i.test(t) && /Connection_Point/i.test(t)) busConns.push({ page: i, title: pg.Title, label: lb });
      else if (/Busbar/i.test(t)) busDefs.push({ page: i, title: pg.Title, label: lb });
    });
  });

  if (!pdp.length && !ips.length) return;   // 无电位图页，跳过

  // ★★ 2026-10-27 用户定版：PDP 换成 EPLAN 6×6 微型斜划后是**贴在导线上**的标注
  //   ——「直接放置在导线上即可」。「接线」有两种合法形态：
  //     ① 导线端点接在 PDP 端口上（老形态，打断导线串进去的形态）；
  //     ② PDP 中心落在导线路径上（新形态，浮在线上标注，导线不必断）。
  //   两者都不满足 = 悬空的 PDP = 没定义。
  {
    const wired = new Set();
    const nodesById = new Map();
    const edgesByPage = [];
    (proj.Pages || []).forEach((pg, pi) => {
      let d2; try { d2 = JSON.parse(pg.JsonContent || "{}"); } catch { return; }
      const edges = [];
      (d2.cells || []).forEach((c2) => {
        if (!c2.source) { nodesById.set(String(c2.id), c2); return; }
        edges.push(c2);
        if (c2.source && c2.source.cell) wired.add(String(c2.source.cell));
        if (c2.target && c2.target.cell) wired.add(String(c2.target.cell));
      });
      edgesByPage.push({ page: pi, edges });
    });

    // 端口世界坐标（端口 args 优先，退 portBase，再退框中心）
    const portPoint = (cell, portId) => {
      if (!cell) return null;
      const items = ((cell.ports || {}).items) || [];
      const it = items.find((p) => String(p.id) === String(portId)) || items[0];
      const pb = ((cell.data || {}).portBase) || {};
      const a = (it && it.args) || pb[portId] || null;
      const pos = cell.position || { x: 0, y: 0 };
      if (a && a.x !== undefined) return { x: pos.x + Number(a.x), y: pos.y + Number(a.y) };
      const sz = cell.size || {};
      return { x: pos.x + (sz.width || 0) / 2, y: pos.y + (sz.height || 0) / 2 };
    };
    const segDist = (p, a, b) => {
      const dx = b.x - a.x, dy = b.y - a.y;
      const len2 = dx * dx + dy * dy;
      if (!len2) return Math.hypot(p.x - a.x, p.y - a.y);
      let t = ((p.x - a.x) * dx + (p.y - a.y) * dy) / len2;
      t = Math.max(0, Math.min(1, t));
      return Math.hypot(p.x - (a.x + t * dx), p.y - (a.y + t * dy));
    };
    const pdpCenter = (c) => portPoint(c, (((c.ports || {}).items || [])[0] || {}).id);
    // 贴线判定：PDP 中心到本页任一导线折线 ≤ 4px
    const onWire = (c, pi) => {
      const pt = pdpCenter(c);
      if (!pt) return false;
      const pageEdges = (edgesByPage.find((x) => x.page === pi) || {}).edges || [];
      for (const e of pageEdges) {
        const a = portPoint(nodesById.get(String((e.source || {}).cell)), (e.source || {}).port);
        const b = portPoint(nodesById.get(String((e.target || {}).cell)), (e.target || {}).port);
        if (!a || !b) continue;
        const verts = (e.vertices || []).map((v) => ({ x: Number(v.x), y: Number(v.y) }));
        const chain = [a, ...verts, b];
        for (let i = 0; i + 1 < chain.length; i += 1) {
          if (segDist(pt, chain[i], chain[i + 1]) <= 4) return true;
        }
      }
      return false;
    };

    const dangling = pdp.filter((x) => {
      if (!x.id) return true;
      if (wired.has(String(x.id))) return false;
      const c = nodesById.get(String(x.id));
      return !(c && onWire(c, x.page));
    });
    ok(dangling.length === 0, "电位定义点都已接线或贴在导线上（悬空的 PDP = 没定义）",
      dangling.map((x) => `第${x.page + 1}页《${x.title}》"${x.label || "?"}"`).join(", "));
  }

  lines.push(`\n【${name}】  定义点 ${pdp.length} / 中断点 ${ips.length}（页号从 1 起，按标题核对）`);

  // ── 规则 1：必须是电位名 ──
  const badPdp = pdp.filter((x) => x.label && !RE_POTENTIAL.test(x.label));
  const badIp = ips.filter((x) => !x.label || !RE_POTENTIAL.test(x.label));
  ok(badPdp.length === 0, "PDP 全部使用电位名",
    badPdp.map((x) => `第${x.page + 1}页《${x.title}》${x.label}`).join(","));
  ok(badIp.length === 0, "中断点全部使用电位名（禁止器件位号）",
    badIp.map((x) => `第${x.page + 1}页《${x.title}》"${x.label}"`).join(", "));

  // 器件位号单独点名，便于一眼定位
  const deviceTagged = ips.concat(pdp).filter((x) => RE_DEVICE_TAG.test(x.label));
  if (deviceTagged.length) {
    lines.push(`     ⚠ 器件位号当电位名：${deviceTagged.map((x) => `第${x.page + 1}页《${x.title}》${x.label}`).join(" | ")}`);
  }

  // ── 规则 2/3：成对（**只认 IP ↔ IP**，PDP 不参与跨页配对）──
  //   原因：p8 的 L2 若配到 p6 的 PDP L2（电网侧），就绕过了 QF0 ⇒ 分闸后仍判带电。
  //   PDP 只定义"本页网络"并决定颜色；跨页交接必须两端都是中断点。
  const where = new Map();
  const add = (lb, pos, kind) => {
    const k = (lb || "").toUpperCase();
    if (!where.has(k)) where.set(k, { pdp: [], ip: [] });
    where.get(k)[kind].push(pos);
  };
  pdp.forEach((x) => add(x.label, `P${x.page + 1}`, "pdp"));
  ips.forEach((x) => add(x.label, `P${x.page + 1}`, "ip"));

  const orphans = [];
  const selfContained = [];
  const pairs = [];
  for (const [k, v] of where) {
    if (!k) continue;
    if (v.ip.length >= 2) pairs.push(`${k}(IP ${v.ip.join("/")})`);
    else if (v.ip.length === 1) {
      // PE 允许只定义不引用
      if (k === "PE") { selfContained.push(`${k}@P${v.ip[0].slice(1)}(PE 豁免)`); continue; }
      const hint = v.pdp.length
        ? `（同名 PDP 在 ${v.pdp.join("/")}，只作本页定义，不能当跨页配对）`
        : "（无同名定义端）";
      orphans.push(`${k}@P${v.ip[0].slice(1)}${hint}`);
    } else if (v.pdp.length >= 1) {
      selfContained.push(`${k}@P${v.pdp[0].slice(1)}(仅定义)`);
    }
  }

  ok(orphans.length === 0, "所有中断点都有同名中断点配对（IP↔IP）", orphans.join(", "));
  if (!quiet && pairs.length) lines.push(`     配对：${pairs.join("  ")}`);
  if (selfContained.length) lines.push(`     · 仅本页定义（允许）：${selfContained.join(", ")}`);

  // ── 提示：同页 PDP 与 IP 同名（合法，但必须是两个命名空间）──
  const samePage = [];
  for (const [k, v] of where) {
    if (!k || !v.pdp.length || !v.ip.length) continue;
    const shared = v.pdp.filter((p) => v.ip.includes(p));
    if (shared.length) samePage.push(`${k}@P${shared[0].slice(1)}`);
  }
  if (samePage.length) {
    lines.push(`     · 同页 PDP+IP 同名（合法，需按两个命名空间解释）：${samePage.join(", ")}`);
  }

  // ── 铁律 69：母线定义只在总电源页；后续页一律用母线连接点 ──
  if (busDefs.length || busConns.length) {
    // 一次侧相名 PDP 所在页 = "总电源页"
    const primaryPages = new Set(pdp.filter((x) => /^(PE|N|L[123]?)$/i.test(x.label)).map((x) => x.page));
    // 定义端 label 必须是电位名
    const badDef = busDefs.filter((x) => !x.label || !RE_POTENTIAL.test(x.label));
    ok(badDef.length === 0, "母线定义使用电位名（如 PE / N，禁止 U15 这类器件位号）",
      badDef.map((x) => `第${x.page + 1}页《${x.title}》"${x.label}"`).join(", "));
    // 定义只能在总电源页
    const wrongPage = busDefs.filter((x) => !primaryPages.has(x.page));
    ok(wrongPage.length === 0, "母线定义只出现在总电源分配页（后续页必须用母线连接点）",
      wrongPage.map((x) => `第${x.page + 1}页《${x.title}》"${x.label}"`).join(", "));
    // 连接点：名称合法 + 有同名定义
    const defNames = new Set(busDefs.map((x) => x.label.toUpperCase()).concat(pdp.map((x) => x.label.toUpperCase())));
    const badConn = busConns.filter((x) => !x.label || !RE_POTENTIAL.test(x.label));
    ok(badConn.length === 0, "母线连接点使用电位名（禁止 U17/U18 这类器件位号）",
      badConn.map((x) => `第${x.page + 1}页《${x.title}》"${x.label}"`).join(", "));
    const orphanConn = busConns.filter((x) => x.label && !defNames.has(x.label.toUpperCase()));
    ok(orphanConn.length === 0, "每个母线连接点都有同名母线定义",
      orphanConn.map((x) => `第${x.page + 1}页《${x.title}》"${x.label}"`).join(", "));
    // ── 铁律 59 补充：每个网络名必须有**定义端**（PDP 或母线定义），中断点只是"引用" ──
    {
      const defs = new Set(pdp.map((x) => x.label.toUpperCase()).concat(busDefs.map((x) => x.label.toUpperCase())));
      const noDef = [];
      const seenIp = new Set();
      ips.forEach((x) => {
        const k = (x.label || "").toUpperCase();
        if (!k || k === "PE" || seenIp.has(k)) return;
        seenIp.add(k);
        if (!defs.has(k)) noDef.push(`${k}（引用页 ${x.page + 1}）`);
      });
      ok(noDef.length === 0, "每个网络名都有定义端（PDP / 母线定义）——中断点只作引用", noDef.join(", "));
      if (noDef.length) lines.push(`     缺少定义端：${noDef.join("，")} ⇒ 需在该网络的**产生页**补电位定义点（PDP）`);
    }

    if (busDefs.length) lines.push(`     母线定义：${busDefs.map((x) => `第${x.page + 1}页:${x.label || "?"}`).join(" ")}`);
    if (busConns.length) lines.push(`     母线连接点：${busConns.map((x) => `第${x.page + 1}页:${x.label || "?"}`).join(" ")}`);
  }
}

// ── 主流程 ──
if (projArg) {
  const p = resolve(projArg.slice("--project=".length));
  if (!existsSync(p)) { console.error("工程不存在：" + p); process.exit(2); }
  checkProject(p, p.split(/[\\/]/).slice(-1)[0]);
} else {
  if (!existsSync(BIN)) { console.error("工程根目录不存在：" + BIN); process.exit(2); }
  for (const d of readdirSync(BIN)) {
    const full = join(BIN, d);
    if (!statSync(full).isDirectory()) continue;
    for (const f of readdirSync(full)) {
      if (f.endsWith(".elecproj")) checkProject(join(full, f), `${d}/${f}`);
    }
  }
}

console.log(lines.join("\n"));
console.log(`\n合计：${pass} PASS / ${fail} FAIL` + (info ? `  （另有 ${info} 项未受管工程提示）` : ""));
process.exit(fail === 0 ? 0 : 1);
