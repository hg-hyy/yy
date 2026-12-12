// ============================================================
// deliver-to-studio.mjs —— 把 .elecproj 交付进 TestStudio 产品
//
// 用法（skill「electrical-schematic-gen」第 6 步「交付进产品」）：
//   node deliver-to-studio.mjs <产物.elecproj> [--api http://127.0.0.1:5567] [--name 名字] [--verbose]
//   node deliver-to-studio.mjs --generate "三相电机正反转控制，带自锁互锁和指示" [--mode single|multisheet|system] [--timeout 300]
//
// 行为：
//   1) GET  /electrical/status     探活（产品没开会话明确报错，退出码 2）
//   2) POST /electrical/import     导入工程（同名自动换血，AI 重新生成也能更新）
//      或 POST /electrical/generate 驱动产品内 AI 生成（免弹窗），随后轮询 status 看进度
//   3) 打印 Web 查看器地址（http://127.0.0.1:5567/ 可手动导入/查看）
//
// 退出码：0 成功 / 1 导入或生成失败 / 2 产品未运行或 API 不可达 / 3 生成超时
// ============================================================

import { readFileSync, existsSync } from "node:fs";
import { resolve, basename } from "node:path";

const args = process.argv.slice(2);
const flag = (name, dflt) => {
    const i = args.indexOf(name);
    return i >= 0 && args[i + 1] && !args[i + 1].startsWith("--") ? args[i + 1] : dflt;
};
const hasFlag = (name) => args.includes(name);

const API = (flag("--api", process.env.STUDIO_API || "http://127.0.0.1:5567")).replace(/\/$/, "");
const VERBOSE = hasFlag("--verbose");
const log = (...a) => console.log(...a);

async function getJson(path) {
    const res = await fetch(API + path, { cache: "no-store" });
    const text = await res.text();
    let json = null;
    try { json = JSON.parse(text); } catch { /* 非 JSON */ }
    return { status: res.status, json, text };
}

async function postJson(path, body) {
    const res = await fetch(API + path, {
        method: "POST",
        headers: { "Content-Type": "application/json" },
        body: JSON.stringify(body),
    });
    const text = await res.text();
    let json = null;
    try { json = JSON.parse(text); } catch { /* 非 JSON */ }
    return { status: res.status, json, text };
}

const sleep = (ms) => new Promise((r) => setTimeout(r, ms));

// ---------- 探活 ----------
async function probe() {
    try {
        const { status, json } = await getJson("/electrical/status");
        if (status !== 200 || !json || json.module !== "Electrical") return null;
        return json;
    } catch {
        return null;
    }
}

// ---------- 导入 ----------
async function deliverFile(filePath, nameOverride) {
    const abs = resolve(filePath);
    if (!existsSync(abs)) {
        log(`✗ 文件不存在: ${abs}`);
        return 2;
    }
    // ★ 2026-10-24 铁律 9（交付物唯一性）：只接受电气工程文件。
    //   旧行为对 .md 也会尝试导入 ⇒ 图文档被当成图纸（用户实测：ElectricalDesign 里只有 .md 没有 .elecproj）。
    if (!/\.(elecproj|json)$/i.test(abs)) {
        log(`✗ 不是电气工程文件：${basename(abs)}`);
        log(`  铁律 9：交付物只能是 .elecproj（或工程 JSON）。.md/.txt/.docx 设计说明不能当图纸导入。`);
        log(`  正确做法：先跑 build 脚本生成 .elecproj，再交付它。`);
        return 1;
    }
    const name = nameOverride || basename(abs).replace(/\.(elecproj|json)$/i, "");
    log(`→ 导入工程「${name}」→ ${API}/electrical/import`);
    if (VERBOSE) log(`  文件: ${abs}（${(readFileSync(abs).length / 1024).toFixed(0)} KB）`);

    const { status, json } = await postJson("/electrical/import", { path: abs, name });
    if (status === 200 && json && json.ok) {
        log(`✓ 已导入产品工作区：${json.project}（${json.pages} 页）`);
        log(`  在产品左侧「工程页导航器」树里点开图纸即可继续编辑。`);
        log(`  也可在 Web 查看器查看: ${API}/`);
        return 0;
    }
    log(`✗ 导入失败（HTTP ${status}）: ${json?.error || "未知错误"}`);
    return 1;
}

// ---------- 驱动产品内 AI 生成 ----------
async function driveGenerate(prompt, mode, timeoutSec) {
    log(`→ 请求产品内 AI 生成（mode=${mode}）: ${prompt}`);
    const { status, json } = await postJson("/electrical/generate", { prompt, mode });
    if (status !== 200 || !json || !json.ok) {
        log(`✗ 生成请求被拒（HTTP ${status}）: ${json?.error || "未知错误"}`);
        return 1;
    }
    log(`✓ ${json.message}`);

    // 轮询状态：StatusText 含「正在 / 规划」视为进行中；出现「完毕 / 失败 / 出错」视为终态
    const deadline = Date.now() + timeoutSec * 1000;
    let last = "";
    while (Date.now() < deadline) {
        await sleep(2000);
        const st = await probe();
        if (!st) { log("✗ 轮询途中失去与产品的连接"); return 2; }
        const text = st.statusText || "";
        if (text !== last) {
            log(`  … ${text}`);
            last = text;
        }
        if (/完毕|完成|失败|出错|未通过/.test(text)) {
            const ok = /完毕|完成/.test(text);
            log(ok ? `✓ 生成完成: ${text}` : `✗ 生成未完成: ${text}`);
            return ok ? 0 : 1;
        }
    }
    log(`✗ 生成超时（${timeoutSec}s）—— 仍在产品内继续跑，可自行查看或再轮询 /electrical/status`);
    return 3;
}

// ---------- main ----------
const generateMode = flag("--mode", "single");
const timeoutSec = Number(flag("--timeout", "300"));

const st = await probe();
if (!st) {
    log(`✗ 连不上 TestStudio 电气模块 API（${API}）`);
    log(`  请先启动 TestStudio 产品（电气模块随启动自动监听 5567），或换 --api 指定地址。`);
    log(`  若产品在跑却连不上：可能是权限问题，需以管理员执行`);
    log(`    netsh http add urlacl url=${API}/ user=Everyone`);
    process.exit(2);
}
log(`✓ 产品在线：${st.product} · 当前工程「${st.currentProject ?? "无"}」· 打开中 ${st.openTabs} 个 Tab · 画布${st.canvasReady ? "就绪" : "未就绪"}`);

if (hasFlag("--generate")) {
    const prompt = flag("--generate", null) ?? args[args.indexOf("--generate") + 1];
    if (!prompt) { log("✗ --generate 需要自然语言需求参数"); process.exit(1); }
    process.exit(await driveGenerate(prompt, generateMode, timeoutSec));
}

const file = args.find((a) => !a.startsWith("--") && a !== flag("--api") && a !== flag("--name") && a !== flag("--mode") && a !== flag("--timeout"));
if (!file) {
    log("用法：");
    log("  node deliver-to-studio.mjs <产物.elecproj> [--api URL] [--name 名字] [--verbose]");
    log("  node deliver-to-studio.mjs --generate \"三相电机正反转控制，带自锁互锁和指示\" [--mode single|multisheet|system]");
    process.exit(1);
}
process.exit(await deliverFile(file, flag("--name", null)));
