/**
 * 探针共用：电气工程路径解析
 *
 * ★ 2026-10-26：工程目录会被改名/重建（「PLC控制电机启保停」→「…起保停」，并出现带后缀的副本），
 *   探针里硬编码路径会让整份探针 ENOENT 假红。统一按"内容特征"选工程：
 *   ① 环境变量 PROJ_PATH（显式指定，最高优先级）
 *   ② 候选目录名（按常见命名）
 *   ③ 扫描全部 *.elecproj，按 pred 选（默认：含 KM 线圈 + 启保停按钮，页数最多者）
 */
import { existsSync, readFileSync, readdirSync } from "node:fs";
import { fileURLToPath } from "node:url";
import { dirname, resolve } from "node:path";

const __dirname = dirname(fileURLToPath(import.meta.url));

export const PROJ_ROOT = resolve(
    __dirname,
    "../../TestStudio/bin/Debug/net10.0-windows10.0.19041.0/TestStudio/ElectricalProjects",
);

const PREFER_DIRS = [
    "PLC控制电机起保停",
    "PLC控制电机启保停",
    "PLC控制电机起保停2",
    "电机启保停",
];

/** 列出全部可解析的工程：[{ path, proj }] */
export function listProjects() {
    const out = [];
    try {
        for (const dir of readdirSync(PROJ_ROOT, { withFileTypes: true })) {
            if (!dir.isDirectory()) continue;
            const full = resolve(PROJ_ROOT, dir.name);
            let files = [];
            try { files = readdirSync(full); } catch { continue; }
            for (const f of files) {
                if (!f.endsWith(".elecproj")) continue;
                const p = resolve(full, f);
                try { out.push({ path: p, proj: JSON.parse(readFileSync(p, "utf8")) }); } catch { }
            }
        }
    } catch { }
    return out;
}

/**
 * 解析工程路径。
 * @param {(proj:any)=>boolean} [pred] 额外筛选条件（在候选名都找不到时才用）
 */
export function resolveProj(pred) {
    if (process.env.PROJ_PATH) return resolve(process.env.PROJ_PATH);

    for (const d of PREFER_DIRS) {
        const p = resolve(PROJ_ROOT, d, d + ".elecproj");
        if (existsSync(p)) return p;
    }

    const all = listProjects();
    const check = pred || ((proj) => {
        const text = (proj.Pages || []).map((pg) => pg.JsonContent || "").join("");
        return /"symbolType":"KM_Contactor_Coil"/.test(text) && /"symbolType":"Button_(NO|NC)"/.test(text);
    });
    const hits = all.filter((x) => { try { return check(x.proj); } catch { return false; } });
    if (hits.length) {
        hits.sort((a, b) => (b.proj.Pages || []).length - (a.proj.Pages || []).length);
        return hits[0].path;
    }
    return all.length ? all[0].path : resolve(PROJ_ROOT, "PLC控制电机起保停/PLC控制电机起保停.elecproj");
}
