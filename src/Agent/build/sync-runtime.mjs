#!/usr/bin/env node
/**
 * sync-runtime.mjs —— 把产品前端同步进"带 runtime 的技能"，消灭改一处忘另一处的漂移。
 *
 * 清单驱动（runtime-sync.json），新增技能只加一行，不必再写第 N 份脚本：
 *   { "skill": "<技能目录名>", "src": "<仓库相对源>", "dest": "<技能根下的相对目标>" }
 *
 * 用法：
 *   node src/Agent/tools/sync-runtime.mjs                 同步全部目标
 *   node src/Agent/tools/sync-runtime.mjs mindflow-diagram 只同步指定技能
 *   node src/Agent/tools/sync-runtime.mjs --check          只对比不写（有差异 exit 1）
 *
 * 规则：
 *   · 源目录是唯一事实；技能 runtime 下的同名文件一律被覆盖。
 *   · 跳过 `__` 开头的测试残留文件。
 *   · 目标里多出的文件只报告、不删（可能是技能自己的定制文件）。
 */
import fs from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';

const TOOLS_DIR = path.dirname(fileURLToPath(import.meta.url));
// src/Agent/tools → 仓库根上 3 级
const REPO = path.resolve(TOOLS_DIR, '..', '..', '..');
const SKILLS_ROOT = path.join(REPO, 'src', 'Agent', 'Templates', 'DefaultSkills');

const argv = process.argv.slice(2);
const CHECK_ONLY = argv.includes('--check');
const ONLY = argv.filter((a) => !a.startsWith('--'));

const manifestPath = path.join(TOOLS_DIR, 'runtime-sync.json');
if (!fs.existsSync(manifestPath)) {
    console.error(`[sync-runtime] 清单不存在: ${manifestPath}`);
    process.exit(2);
}
const targets = JSON.parse(fs.readFileSync(manifestPath, 'utf8')).targets || [];
const wanted = ONLY.length ? targets.filter((t) => ONLY.includes(t.skill)) : targets;
if (!wanted.length) {
    console.error(`[sync-runtime] 清单里没有目标${ONLY.length ? `匹配 ${ONLY.join(' ')}` : ''}`);
    process.exit(2);
}

let totalAdded = 0, totalUpdated = 0, totalExtra = 0;

for (const t of wanted) {
    const src = path.join(REPO, t.src);
    const dst = path.join(SKILLS_ROOT, t.skill, t.dest);
    console.log(`[sync-runtime] ${CHECK_ONLY ? 'CHECK' : 'SYNC'} ${t.skill}`);
    console.log(`  源: ${path.relative(REPO, src)}`);
    console.log(`  目标: ${path.relative(REPO, dst)}`);
    if (!fs.existsSync(src)) {
        console.error(`  x 源目录不存在，跳过`);
        process.exitCode = 2;
        continue;
    }

    let added = 0, updated = 0, same = 0, skipped = 0;
    const extra = [];

    const walk = (dir, base = '') => {
        for (const entry of fs.readdirSync(dir, { withFileTypes: true })) {
            const rel = base ? path.join(base, entry.name) : entry.name;
            const abs = path.join(dir, entry.name);
            if (entry.isDirectory()) { walk(abs, rel); continue; }
            if (entry.name.startsWith('__')) { skipped++; continue; }

            const target = path.join(dst, rel);
            const buf = fs.readFileSync(abs);
            if (!fs.existsSync(target)) {
                if (!CHECK_ONLY) {
                    fs.mkdirSync(path.dirname(target), { recursive: true });
                    fs.writeFileSync(target, buf);
                }
                added++;
                console.log(`  + ${rel}`);
                continue;
            }
            if (Buffer.compare(buf, fs.readFileSync(target)) === 0) { same++; continue; }
            if (!CHECK_ONLY) fs.writeFileSync(target, buf);
            updated++;
            console.log(`  ~ ${rel}`);
        }
    };

    // 目标多出的文件（只报告，不删）
    const scanExtra = (dir, base = '') => {
        if (!fs.existsSync(dir)) return;
        for (const entry of fs.readdirSync(dir, { withFileTypes: true })) {
            const rel = base ? path.join(base, entry.name) : entry.name;
            const abs = path.join(dir, entry.name);
            if (entry.isDirectory()) { scanExtra(abs, rel); continue; }
            if (!fs.existsSync(path.join(src, rel))) extra.push(rel);
        }
    };

    walk(src);
    scanExtra(dst);
    if (extra.length) {
        console.log(`  ! 目标多出 ${extra.length} 个文件（未删）:`);
        extra.forEach((f) => console.log(`    ? ${f}`));
    }
    console.log(`  完成：新增 ${added} / 更新 ${updated} / 一致 ${same} / 跳过 ${skipped}`);

    totalAdded += added; totalUpdated += updated; totalExtra += extra.length;
}

if (CHECK_ONLY && (totalAdded > 0 || totalUpdated > 0)) {
    console.error(`[sync-runtime] 存在差异：新增 ${totalAdded} / 更新 ${totalUpdated}`);
    process.exit(1);
}
