#!/usr/bin/env node
/**
 * repair-workspace-contamination.mjs —— 电气工作区「工程交叉污染」一次性修复工具
 *
 * 背景（2026-10-25 用户实测）：工程树里「电机启保停」项目下混入「PLC 控制电机启保停原理图」
 * 且同一页两份；两个项目打开同一份内容、删除互相影响。磁盘实证：
 *   · PLC控制电机启保停.elecproj 有 2 页同 Id ybq-plc（内容不同：42 格旧文件版 / 51 格活画布版）
 *   · 电机启保停.elecproj 混入 2 页 ybq-plc + 本工程手动页
 *   · 演示项目（内置）.elecproj 混入手动页 ybq（模板只有 25 页）
 * 根因是内存态页对象被挂到错误工程（RegisterTabToActiveProject 无归属守卫），
 * 退出时 SaveWorkspaceWithCanvasFlushAsync 把脏状态写进了磁盘（15:48 时间戳为证）。
 *
 * 用法（默认 dry-run，只出报告不动文件）：
 *   node repair-workspace-contamination.mjs --root <ElectricalProjects 目录> \
 *        --remove '电机启保停:ybq-plc' \
 *        --prune-to-template '演示项目（内置）=<模板路径>' \
 *        --apply
 *
 * 行为：
 *   1. 页 Id 组内去重（通用规则）：保留"最佳实例"——格数多 > JsonContent 长 > 无 FilePath（活画布版）
 *      > updateTime 新。⚠ 不按 updateTime 优先：文件导入会把旧内容盖上新时间戳（本次实证 15:48:12 旧版）。
 *   2. --remove '工程:页Id'：从指定工程移除该 Id 的全部实例（可重复）。
 *   3. --prune-to-template '工程=模板'：内置工程去掉模板里没有的页 Id（恢复模板形态）。
 *   4. --apply 前先把整个 root 备份到同级 <root>_backup_<时间戳>/，失败可整体回滚。
 */
import fs from "node:fs";
import path from "node:path";

const args = process.argv.slice(2);
const opt = (name, dflt) => {
    const i = args.indexOf(name);
    return i >= 0 && args[i + 1] ? args[i + 1] : dflt;
};
const multi = (name) => {
    const out = [];
    for (let i = 0; i < args.length; i++) if (args[i] === name && args[i + 1]) out.push(args[i + 1]);
    return out;
};

const DEFAULT_ROOT = "C:/Users/Administrator/Desktop/TestStudio/src/TestStudio/bin/Debug/net10.0-windows10.0.19041.0/TestStudio/ElectricalProjects";
const root = opt("--root", DEFAULT_ROOT);
const apply = args.includes("--apply");
const removes = multi("--remove");          // '工程:页Id'
const prunes = multi("--prune-to-template"); // '工程=模板路径'

const cellCount = (json) => { try { return (JSON.parse(json).cells || []).length; } catch { return -1; } };

/** 页实例打分：越高越"活"。格数优先（活画布版通常格更多），其次内容长度，再次无 FilePath，最后时间戳。 */
function scorePage(p) {
    return {
        cells: cellCount(p.JsonContent || ""),
        len: (p.JsonContent || "").length,
        live: p.FilePath ? 0 : 1,
        upd: p.Metadata?.updateTime || "",
    };
}
function better(a, b) {
    const sa = scorePage(a), sb = scorePage(b);
    if (sa.cells !== sb.cells) return sa.cells > sb.cells;
    if (sa.len !== sb.len) return sa.len > sb.len;
    if (sa.live !== sb.live) return sa.live > sb.live;
    return sa.upd >= sb.upd;
}

const stamp = new Date().toISOString().replace(/[:T]/g, "-").slice(0, 19);
const projects = [];
for (const dir of fs.readdirSync(root, { withFileTypes: true })) {
    if (!dir.isDirectory() || dir.name.startsWith("_")) continue;
    const fname = dir.name + ".elecproj";
    const f = path.join(root, dir.name, fname);
    const actual = fs.existsSync(f) ? fname : fs.readdirSync(path.join(root, dir.name)).find((x) => x.endsWith(".elecproj"));
    if (!actual) continue;
    const full = path.join(root, dir.name, actual);
    if (process.env.DEBUG) console.log("  [dbg] full =", full, "exists =", fs.existsSync(full));
    try { projects.push({ name: dir.name, file: full, data: JSON.parse(fs.readFileSync(full, "utf8")) }); }
    catch (e) { console.log(`⚠ ${dir.name}: 解析失败（${e.message}），跳过`); }
}

console.log(`工作区根：${root}`);
console.log(`工程数：${projects.length}（${projects.map((p) => p.name).join(" / ")}）\n`);

let changed = 0;
const report = [];

for (const proj of projects) {
    const before = proj.data.Pages || [];
    const notes = [];
    let pages = [...before];

    // 规则 2：显式移除（先做，免得去重又留住）
    for (const rule of removes) {
        const [pname, pid] = rule.split(":");
        if (pname !== proj.name) continue;
        const hit = pages.filter((p) => p.Id === pid);
        if (hit.length) {
            pages = pages.filter((p) => p.Id !== pid);
            notes.push(`移除 ${pid} ×${hit.length}（显式规则，格数 ${hit.map((h) => cellCount(h.JsonContent)).join("/")}）`);
        }
    }

    // 规则 3：内置工程按模板裁剪
    for (const rule of prunes) {
        const eq = rule.indexOf("=");
        const pname = rule.slice(0, eq), tplPath = rule.slice(eq + 1);
        if (pname !== proj.name) continue;
        const tpl = JSON.parse(fs.readFileSync(tplPath, "utf8"));
        const tplIds = new Set((tpl.Pages || []).map((p) => p.Id));
        const extra = pages.filter((p) => !tplIds.has(p.Id));
        if (extra.length) {
            pages = pages.filter((p) => tplIds.has(p.Id));
            notes.push(`按模板裁剪掉 ${extra.map((p) => `${p.Id}(${p.Title})`).join(", ")}（模板 ${tplIds.size} 页）`);
        }
    }

    // 规则 1：同 Id 去重（保留最佳实例）
    const byId = new Map();
    for (const p of pages) {
        if (!byId.has(p.Id)) byId.set(p.Id, []);
        byId.get(p.Id).push(p);
    }
    const deduped = [];
    for (const [id, group] of byId) {
        if (group.length === 1) { deduped.push(group[0]); continue; }
        let best = group[0];
        for (const g of group.slice(1)) if (better(g, best)) best = g;
        deduped.push(best);
        notes.push(`页 Id ${id} 去重：${group.length} → 1（保留格数 ${cellCount(best.JsonContent)} 的实例）`);
    }

    const after = deduped;
    const removed = before.filter((b) => !after.includes(b));
    if (removed.length > 0) {
        changed += removed.length;
        report.push({ proj: proj.name, removed, notes, afterCount: after.length });
        proj.data.Pages = after;
    } else if (notes.length) {
        report.push({ proj: proj.name, removed: [], notes, afterCount: after.length });
    }
}

if (changed === 0 && report.length === 0) {
    console.log("✅ 未发现需要修复的工程（页 Id 均唯一、无显式移除/裁剪命中）。");
} else {
    for (const r of report) {
        console.log(`【${r.proj}】修复后 ${r.afterCount} 页`);
        for (const n of r.notes) console.log(`   · ${n}`);
        for (const p of r.removed) console.log(`   ✂ 删除页 ${p.Id}《${p.Title}》（格数 ${cellCount(p.JsonContent)}，FilePath=${p.FilePath ? "有" : "无"}）`);
    }
    console.log(`\n合计将删除 ${changed} 页。`);
}

if (!apply) {
    console.log("\n（dry-run：未写任何文件。确认无误后加 --apply 执行，执行前会自动备份整个工作区）");
    process.exit(0);
}

// 备份 → 写回
const backup = `${root}_backup_${stamp}`;
fs.cpSync(root, backup, { recursive: true });
console.log(`\n已备份整个工作区 → ${backup}`);

for (const proj of projects) {
    if (!(proj.data.Pages || []).length && proj.data.Pages !== undefined) continue;
    const json = JSON.stringify(proj.data, null, 2);
    fs.writeFileSync(proj.file, json, "utf8");
    console.log(`已写回 ${proj.file}`);
}
console.log("\n✅ 修复完成。重启产品后工程树应恢复干净；如有异常，用备份目录整体回滚。");
