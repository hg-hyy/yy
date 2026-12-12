// 扫描 SUT 菜单结构 → 更新 systemarch.md 的 <!-- MENUS:BEGIN --> 块
//
// 用法：
//   node scan.mjs                     # 只扫描，打印结果与差异，不写文件
//   node scan.mjs --update            # 扫描并写回 systemarch.md
//   node scan.mjs --json out.json     # 额外输出结构化结果
//
// 凭据（不要写进命令行历史）：
//   SUT_URL  SUT_USER  SUT_PASS
//
// 为什么只更新"标记块"：菜单是**可取证**的（能扫出来），模块语义说明不可自动生成。
// 块外的人工内容一律不动 —— 幂等、可反复跑、不会覆盖人写的东西。

import { chromium } from 'playwright';
import { readFileSync, writeFileSync, existsSync } from 'node:fs';
import { resolve, dirname } from 'node:path';
import { fileURLToPath } from 'node:url';

const __dirname = dirname(fileURLToPath(import.meta.url));
const REPO_ROOT = resolve(__dirname, '../..');
const ARCH_PATH = resolve(REPO_ROOT, 'src/Agent/Resources/Prompts/systemarch.md');

const BEGIN = '<!-- MENUS:BEGIN 由 tools/sut-menu-scan 自动生成，勿手改 -->';
const END = '<!-- MENUS:END -->';

const args = process.argv.slice(2);
const UPDATE = args.includes('--update');
const jsonIdx = args.indexOf('--json');
const JSON_OUT = jsonIdx >= 0 ? args[jsonIdx + 1] : null;

const URL = process.env.SUT_URL || 'https://192.168.18.149/login';
const USER = process.env.SUT_USER || '';
const PASS = process.env.SUT_PASS || '';

if (!USER || !PASS) {
  console.error('缺少凭据：请设置 SUT_USER / SUT_PASS（以及可选的 SUT_URL）');
  process.exit(2);
}

const readMenus = (frame) => frame.evaluate(() => {
  const vis = e => e.getClientRects().length > 0;
  return Array.from(document.querySelectorAll('.el-menu-item')).filter(vis)
    .map(e => (e.innerText || '').trim().replace(/\s+/g, ' ')).filter(Boolean);
});

/** 渲染成 markdown（只含菜单部分，由标记块包裹） */
function render(menus, today) {
  const tops = menus.map(m => m.name);
  const lines = [];

  lines.push(`### 1.1 一级菜单（顶部导航，${tops.length} 项 · 自动扫描 ${today}）`);
  lines.push('');
  lines.push('```');
  lines.push(tops.join(' | '));
  lines.push('```');
  lines.push('');
  lines.push('### 1.2 二级菜单（左侧导航，按一级分组 · 自动扫描）');
  lines.push('');
  lines.push('| 一级 | 二级 |');
  lines.push('|---|---|');
  for (const m of menus) {
    const subs = m.subs.length ? m.subs.join(' / ') : '（无）';
    lines.push(`| ${m.name} | ${subs} |`);
  }
  return lines.join('\n');
}

/** 解析现有 systemarch.md 里的菜单块（用于 diff） */
function parseExisting(text) {
  const b = text.indexOf(BEGIN);
  const e = text.indexOf(END);
  if (b < 0 || e < 0) return null;
  return text.slice(b + BEGIN.length, e);
}

function diff(existing, next) {
  if (!existing) return ['（原文件没有标记块，将新建）'];
  const norm = s => s.split('\n').map(x => x.trim()).filter(Boolean).join('\n');
  if (norm(existing) === norm(next)) return [];
  const oldTops = (existing.match(/^```\n(.+)\n```/m) || [])[1] || '';
  const newTops = (next.match(/^```\n(.+)\n```/m) || [])[1] || '';
  const o = oldTops.split('|').map(s => s.trim()).filter(Boolean);
  const n = newTops.split('|').map(s => s.trim()).filter(Boolean);
  const out = [];
  for (const x of n) if (!o.includes(x)) out.push(`+ 一级菜单「${x}」`);
  for (const x of o) if (!n.includes(x)) out.push(`- 一级菜单「${x}」`);
  if (!out.length) out.push('~ 二级菜单或数量有变化（见文件）');
  return out;
}

(async () => {
  const browser = await chromium.launch({
    headless: true,
    // 复用系统 Chrome：本机没有下载 playwright 的 chromium，系统 Chrome 足够
    executablePath: process.env.CHROME_PATH || 'C:/Program Files/Google/Chrome/Application/chrome.exe',
  });
  const ctx = await browser.newContext({ ignoreHTTPSErrors: true, viewport: { width: 1600, height: 900 } });
  const page = await ctx.newPage();

  await page.goto(URL, { waitUntil: 'domcontentloaded', timeout: 45000 });
  await page.waitForTimeout(2500);
  await page.locator('input[type=text]').first().fill(USER);
  await page.locator('input[type=password]').first().fill(PASS);
  await page.locator('button:has-text("登录")').first().click();
  await page.waitForTimeout(9000);

  const tops = await readMenus(page.mainFrame());
  if (!tops.length) {
    console.error('没读到一级菜单（登录失败或页面结构变了）');
    await browser.close();
    process.exit(3);
  }

  const menus = [];
  for (const name of tops) {
    try {
      const loc = page.getByText(name, { exact: true }).first();
      if (!await loc.count()) { menus.push({ name, subs: [] }); continue; }
      await loc.click({ timeout: 6000 });
      await page.waitForTimeout(4500);
      const after = await readMenus(page.mainFrame());
      menus.push({ name, subs: after.filter(x => !tops.includes(x)) });
    } catch {
      menus.push({ name, subs: [] });
    }
  }
  await browser.close();

  const today = new Date().toISOString().slice(0, 10);
  const body = render(menus, today);

  console.log(`扫描完成：${menus.length} 个一级菜单`);
  for (const m of menus) console.log(`  ${m.name} → ${m.subs.length ? m.subs.join(' / ') : '（无）'}`);

  if (JSON_OUT) {
    writeFileSync(resolve(process.cwd(), JSON_OUT), JSON.stringify({ scannedAt: today, url: URL, menus }, null, 2));
    console.log(`JSON 已写入 ${JSON_OUT}`);
  }

  if (!existsSync(ARCH_PATH)) {
    console.error(`找不到 ${ARCH_PATH}`);
    process.exit(4);
  }

  const text = readFileSync(ARCH_PATH, 'utf8');
  const existing = parseExisting(text);
  const changes = diff(existing, body);
  console.log(changes.length ? `\n差异：\n  ${changes.join('\n  ')}` : '\n与现有文档一致，无需更新');

  if (!UPDATE) {
    console.log('\n（未加 --update，不写文件）');
    return;
  }

  const next = existing === null
    ? text.trimEnd() + `\n\n${BEGIN}\n${body}\n${END}\n`
    : text.slice(0, text.indexOf(BEGIN) + BEGIN.length) + `\n${body}\n` + text.slice(text.indexOf(END));

  writeFileSync(ARCH_PATH, next, 'utf8');
  console.log(`\n已更新 ${ARCH_PATH}`);
})();
