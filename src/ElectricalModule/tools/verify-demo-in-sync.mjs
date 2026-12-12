#!/usr/bin/env node
// ============================================================
// 内置演示项目 git 同步守卫（"加入 git 管理、保持最新"的最后一块）
//
//   node tools/verify-demo-in-sync.mjs              # 只查 git：Resources 下的演示产物必须已提交
//   node tools/verify-demo-in-sync.mjs --workspace  # 附带检查运行目录工作区副本是否被旧模板遮蔽
//
// 退出码：0 = 同步；1 = 有未提交产物 / 工作区副本旧于模板（DryRun 信息不足也判 1）。
//
// 背景（2026-10-19 用户需求：内置演示项目加入 git 管理、保持最新）：
//   演示产物（Resources/DemoProject*.elecproj）是**随 dll 发布的嵌入资源**，
//   由 tools/build-demo-project*.mjs 用真实前端逐页生成。"保持最新"要求两件事同时成立：
//     1) 仓库里的产物 == 生成器最新输出 —— 重跑生成器后必须 git add + commit，
//        否则别人 pull 下去、或重新构建后，内嵌模板仍是旧演示；
//     2) 应用工作区（<exe>/ElectricalProjects）里的副本不被旧快照遮蔽 ——
//        DemoProjectService 的 EnsureSeeded 第一优先级就是"工作区已有同 Id 项目"，
//        旧副本会把新模板挡住（实测 10-18 修复后应用仍显示旧图就是这个原因）。
//        新代码用内容指纹自动刷新"用户没动过"的副本；无指纹的旧数据仍要靠
//        tools/reset-demo-workspace.sh 兜底 —— 本脚本 --workspace 负责把这种情况报出来。
// ============================================================

import { execFileSync } from "node:child_process";
import { existsSync, readFileSync, readdirSync, statSync } from "node:fs";
import { fileURLToPath } from "node:url";
import { dirname, resolve, relative } from "node:path";

const __dirname = dirname(fileURLToPath(import.meta.url));
const WITH_WORKSPACE = process.argv.includes("--workspace");

let pass = 0, fail = 0;
const out = [];
const ok = (name, cond, extra) => {
    if (cond) { pass++; out.push("PASS  " + name + (extra ? "   [" + extra + "]" : "")); }
    else { fail++; out.push("FAIL  " + name + (extra ? "   [" + extra + "]" : "")); }
};
const info = (t) => out.push("      " + t);

// ── 定位仓库根（向上找 .git） ────────────────────────────────────────────────
function findRepoRoot() {
    let dir = resolve(__dirname, "..");   // src/ElectricalModule/tools → 仓库内
    while (true) {
        if (existsSync(resolve(dir, ".git"))) return dir;
        const parent = dirname(dir);
        if (parent === dir) return null;
        dir = parent;
    }
}

const repoRoot = findRepoRoot();
ok("运行在 git 仓库内", repoRoot !== null, repoRoot ?? "未找到 .git");
if (repoRoot === null) {
    console.log(out.join("\n"));
    process.exit(1);
}

const RES_REL = "src/ElectricalModule/Resources";
const DEMO_GLOBS = ["DemoProject.elecproj", "DemoProjectNew.elecproj", "DemoProjectReversing.elecproj",
    "DemoProject.pages.json", "DemoProjectReversing.pages.json"];

// ── 1) git 侧：演示产物必须无未提交改动 ──────────────────────────────────────
let porcelain = "";
try {
    porcelain = execFileSync("git", ["status", "--porcelain", "--", RES_REL], {
        cwd: repoRoot, encoding: "utf8",
    });
} catch (e) {
    ok("git status 可执行", false, String(e.message).split("\n")[0]);
    console.log(out.join("\n"));
    process.exit(1);
}

const changed = porcelain.split("\n").filter((l) => l.trim().length > 0);
const demoChanged = changed.filter((l) => {
    const p = l.slice(3);
    return DEMO_GLOBS.some((g) => p.endsWith(g));
});
const otherChanged = changed.filter((l) => !demoChanged.includes(l));

ok("演示产物已全部提交（无未提交/未暂存改动）", demoChanged.length === 0,
    demoChanged.length === 0 ? "git status 干净" : demoChanged.map((l) => l.trim()).join(" ; "));
if (otherChanged.length > 0) {
    info("提示：Resources 下还有其他改动（提示词等），不属于演示产物阻断项：");
    for (const l of otherChanged) info("  " + l.trim());
}

// 已提交 ≠ 最新：再核对「工作区文件 == HEAD 里的 blob」。
// ★ 用 blob 哈希比对，不比对文本——core.autocrlf=true 下 git show 会把 LF 转成 CRLF，
//   文本比较必然误报（字节数都对不上）；hash-object 走 clean 过滤器，与入库哈希同域。
for (const g of DEMO_GLOBS) {
    const rel = RES_REL + "/" + g;
    const abs = resolve(repoRoot, RES_REL, g);
    if (!existsSync(abs)) continue;
    let diskHash = "", headHash = "";
    try {
        diskHash = execFileSync("git", ["hash-object", "--", rel], { cwd: repoRoot, encoding: "utf8" }).trim();
    } catch (e) {
        ok(`可计算 ${g} 的入库哈希`, false, String(e.message).split("\n")[0]);
        continue;
    }
    try {
        headHash = execFileSync("git", ["rev-parse", "HEAD:" + rel], { cwd: repoRoot, encoding: "utf8" }).trim();
    } catch {
        ok(`HEAD 中存在 ${g}`, false, "尚未提交过");
        continue;
    }
    ok(`${g} 与 HEAD 一致（已提交 = 最新）`, diskHash === headHash,
        diskHash === headHash ? "" : "磁盘内容与已提交版本不同 → git add + commit");
}

// ── 2) 工作区侧：应用运行目录的副本不能旧于内嵌模板 ──────────────────────────
if (WITH_WORKSPACE) {
    info("");
    info("── 工作区副本体检（<exe>/ElectricalProjects） ─────────────────────");
    const ws = findRuntimeWorkspace(repoRoot);
    if (!ws) {
        ok("找到运行目录工作区", false, "src/TestStudio/bin/**/ElectricalProjects 不存在（先跑一次应用或 dotnet build）");
    } else {
        info("工作区：" + ws);
        for (const g of ["DemoProject.elecproj", "DemoProjectReversing.elecproj"]) {
            const tplPath = resolve(repoRoot, RES_REL, g);
            if (!existsSync(tplPath)) continue;
            const tpl = JSON.parse(readFileSync(tplPath, "utf8"));
            const name = tpl.ProjectName;
            const copyPath = resolve(ws, name, name + ".elecproj");
            if (!existsSync(copyPath)) {
                // 未播种 ≠ 不同步：下次启动会从最新内嵌模板播种（新代码会自动带上指纹）
                ok(`「${name}」工作区副本与内嵌模板同代`, true, "尚未播种，下次启动自动播种最新模板");
                continue;
            }
            const copy = JSON.parse(readFileSync(copyPath, "utf8"));
            const tmplPages = tpl.Pages ?? [];
            const copyPages = copy.Pages ?? [];
            const cellCount = (p) => {
                try { return (JSON.parse(p.JsonContent)?.cells ?? []).length; } catch { return -1; }
            };
            const samePages = tmplPages.length === copyPages.length;
            const perPage = tmplPages.map((tp, i) => {
                const cp = copyPages[i];
                if (!cp) return "缺页:" + tp.Title;
                const a = cellCount(tp), b = cellCount(cp);
                return a === b ? null : `${tp.Title} 模板${a}图元/副本${b}图元`;
            }).filter(Boolean);
            ok(`「${name}」工作区副本与内嵌模板同代（${copyPages.length} 页）`, samePages && perPage.length === 0,
                samePages && perPage.length === 0 ? "一致"
                    : "副本可能被旧模板遮蔽 → 启动应用自动刷新；旧数据（无指纹）跑 tools/reset-demo-workspace.sh 后重启");
            for (const d of perPage) info("  · " + d);
            if (copy.BuiltInTemplateHash === undefined || copy.BuiltInTemplateHash === null) {
                info("  · 副本无 BuiltInTemplateHash（旧版本播种）：新代码不会自动覆盖它，需要时用 reset 脚本");
            }
        }
    }
}

// ── 报告 ────────────────────────────────────────────────────────────────────
console.log(out.join("\n"));
console.log("");
if (fail === 0) {
    console.log(`演示项目 git 同步 ✔  (${pass} 项)`);
    process.exit(0);
} else {
    console.log(`${fail} 项未同步 ✘  (pass=${pass})`);
    console.log("处置：重跑生成器后 git add src/ElectricalModule/Resources && git commit，" +
        "或对无指纹的旧工作区副本执行 tools/reset-demo-workspace.sh 后重启应用。");
    process.exit(1);
}

// ── 在 src/TestStudio/bin 下找运行目录工作区（深度受限，避免翻 obj/node_modules） ──
function findRuntimeWorkspace(root) {
    const binRoot = resolve(root, "src/TestStudio/bin");
    if (!existsSync(binRoot)) return null;
    const stack = [[binRoot, 0]];
    while (stack.length > 0) {
        const [dir, depth] = stack.pop();
        let entries = [];
        try { entries = readdirSync(dir, { withFileTypes: true }); } catch { continue; }
        for (const e of entries) {
            if (!e.isDirectory()) continue;
            const full = resolve(dir, e.name);
            if (e.name === "ElectricalProjects") return full;
            if (depth < 4) stack.push([full, depth + 1]);
        }
    }
    return null;
}
