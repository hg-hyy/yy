// 阶段 3（正式）：「日常开发」全流程脚本化录制（scene #54 日常开发）
// 覆盖四类交互：导航(菜单×3) / 表单填写(×3) / 按钮点击(×4) / 下拉(×3)
// 每个动作用 CDP Input 域派发真实鼠标/键盘事件（elementFromPoint 命中校验 +
// 输入回读校验 + 选值回读校验），同步产出 playwright codegen 风格 C# 代码 → recorded.cs
//
// 与 record.mjs / record-flow.mjs 的关系：本录制器是「日常开发」场景的完整版
// （登录 → 数据查询填/选/查 → 日志管理填/选/查/重置 → 报警管理填/查），
// 回放链消费形态与 verify-rowindex T12 对齐。
import { attachToStudioPage, sleep } from "./cdp.mjs";
import {
  SUT, USER, PASS, FRAME_SEL,
  navigateMenuAndWait, realFill, realClickByText,
  readFrame, pickSelectOption,
} from "./sut.mjs";
import { writeFileSync } from "node:fs";

const OUT = new URL("./recorded.cs", import.meta.url);
const SCENE = "日常开发";
const emitted = [];
const emit = (line) => { emitted.push(line); console.log("  [recorded] " + line); };

const frameRoot = `document.querySelector(${JSON.stringify(FRAME_SEL)}).contentDocument`;

/** 读取首个可见 el-select 的定位信息（placeholder 或序号） */
async function firstSelectLocator() {
  const r = JSON.parse(await readFrame(cdp, `
    const vis = (e) => { const b = e.getBoundingClientRect(); const s = getComputedStyle(e);
      return b.width>0 && b.height>0 && s.visibility!=='hidden' && s.display!=='none'; };
    const sels = [...d.querySelectorAll('.el-select')].filter(vis);
    if (!sels.length) return JSON.stringify({ err: 'no-visible-select' });
    const inp = sels[0].querySelector('input');
    return JSON.stringify({ ph: inp ? (inp.placeholder||'') : '', nth: [...d.querySelectorAll('.el-select')].indexOf(sels[0]) });`));
  if (r.err) throw new Error("页面上没有可见下拉");
  return r;
}

/**
 * 目标下拉描述：所属 form-item 的 label + 占位符在【可见】输入中的重复数。
 * nth 为 firstSelectLocator 给出的 .el-select 全量序号（可选）。
 */
async function describeSelect(ph, nth) {
  const r = JSON.parse(await readFrame(cdp, `
    const vis = (e) => { const b=e.getBoundingClientRect(); const s=getComputedStyle(e);
      return b.width>0&&b.height>0&&s.visibility!=='hidden'&&s.display!=='none'; };
    const ph = ${JSON.stringify(ph)};
    const nth = ${JSON.stringify(nth ?? null)};
    const sels = [...d.querySelectorAll('.el-select')];
    let target = (nth !== null && sels[nth]) ? sels[nth]
      : sels.find(s => { const i=s.querySelector('input'); return i && i.placeholder===ph; });
    if (!target) return JSON.stringify({ err: 'no-select' });
    const item = target.closest('.el-form-item');
    const lab = item ? ((item.querySelector('.el-form-item__label')||{}).innerText||'').trim() : '';
    const samePh = [...d.querySelectorAll('input')].filter(i => i.placeholder===ph && vis(i)).length;
    return JSON.stringify({ label: lab, samePhCount: samePh });`));
  if (r.err) throw new Error(`找不到目标下拉: ${ph}`);
  return r;
}

/** 选项文本在 DOM 全域（含未展开下拉滞留的隐藏选项）的出现次数 */
async function optionDomCount(optionText) {
  const n = await readFrame(cdp, `
    return [...d.querySelectorAll('.el-select-dropdown__item')]
      .filter(it => (it.innerText||'').trim() === ${JSON.stringify(optionText)}).length;`);
  return Number(n) || 0;
}

const esc = (s) => String(s).replace(/"/g, '\\"');

/** 下拉选值并产出两行录制代码（展开行 + 选项行）；选项文本需全文唯一（回放 click_by_text 安全） */
async function recordSelect(phOrLoc, prefer, label) {
  const ph = phOrLoc.ph;
  const nth = phOrLoc.nth;
  if (!ph) throw new Error(`「${label}」首个可见下拉无 placeholder，无法产出唯一定位行（nth=${nth}）`);

  // ① 目标下拉描述（label + 占位符重复数）——消歧依据
  const desc = await describeSelect(ph, nth);

  // ② 真实选值（展开→点选项→回读校验）
  const picked = await pickSelectOption(cdp, ph, prefer);

  // ③ 展开行：占位符在可见输入中不唯一（如日志管理 4 个「请选择」）→ label 作用域消歧
  const scope = (desc.samePhCount > 1 && desc.label)
    ? `Locator(".el-form-item").Filter(new() { HasText = "${esc(desc.label)}" }).`
    : "";
  emit(`await page.FrameLocator("iframe").${scope}GetByPlaceholder("${esc(ph)}").ClickAsync();`);

  // ④ 选项行：选项文本在 DOM 全域不唯一（如 4 个下拉各有一份「全部」，
  //   且展开态 popper 被 Element UI 移到 body、不在 .el-select 内）→
  //   用 :visible 伪类锁定展开态唯一可见项（回放时上一行刚展开，语义精确）。
  const domCount = await optionDomCount(picked.option);
  const optSel = domCount > 1
    ? `Locator(".el-select-dropdown__item:visible").Filter(new() { HasText = "${esc(picked.option)}" })`
    : `Locator(".el-select-dropdown__item").Filter(new() { HasText = "${esc(picked.option)}" })`;
  emit(`await page.FrameLocator("iframe").${optSel}.ClickAsync();`);

  console.log(`  [${label}] 下拉[${ph}${desc.label ? `@${desc.label}` : ""}] → "${picked.option}"` +
    `（同名输入×${desc.samePhCount}，同名选项DOM×${domCount}${scope ? "，展开行已加 label 作用域" : ""}${domCount > 1 ? "，选项行用 :visible" : ""}）`);
  return picked;
}

/** 查询类按钮：真实点击 + 产出 codegen 行 */
async function recordButton(name, label) {
  await realClickByText(cdp, name, label, frameRoot);
  emit(`await page.FrameLocator("iframe").GetByRole(AriaRole.Button, new() { Name = "${name}" }).ClickAsync();`);
}

/** 断言：读真实表格文本，只产出成立的那条（如实录制） */
async function recordAssertTable(expectText) {
  const bodyText = await readFrame(cdp, `return (d.querySelector('.el-table__body')||{}).innerText || '';`);
  const rowCount = await readFrame(cdp, `return d.querySelectorAll('.el-table__row').length;`);
  // ★ 2026-10-16 修复：旧实现无条件发射「.el-table__row 首行可见」断言——
  //   未验证行数，0 行时回放必败（wincc177 查询实测 0 行）。且 .el-table__body
  //   在 0 行时高度为 0 不可见（空态块绝对定位脱离文档流）→ 结构性信号改用
  //   .el-pagination__total（"共 N 条"查询后必然渲染且可见，0 行也渲染）。
  if (expectText && bodyText.includes(expectText)) {
    emit(`await Expect(page.FrameLocator("iframe").Locator(".el-table__body")).ToContainTextAsync("${expectText}");`);
    console.log(`  [断言] 表格包含 "${expectText}"（${rowCount} 行）→ ToContainText`);
  } else {
    emit(`await Expect(page.FrameLocator("iframe").Locator(".el-pagination__total")).ToBeVisibleAsync();`);
    console.log(`  [断言] 结果计数已渲染（${rowCount} 行${expectText ? `，不含"${expectText}"` : ""}）→ ToBeVisible(.el-pagination__total)`);
  }
}

const { cdp, target } = await attachToStudioPage(9222);
console.log(`已附着: ${target.url}`);
console.log(`\n========== 开始录制「${SCENE}」 ==========`);
try {
  // 0. 全新会话登录（与上一轮录制断点衔接：recorded.cs 此前只有 4 行登录代码）
  await cdp.send("Network.enable");
  emit(`await page.GotoAsync("${SUT}");`);
  await cdp.send("Page.navigate", { url: SUT });
  for (let i = 0; i < 40; i++) { await sleep(500);
    if (await cdp.ev(`document.querySelectorAll('input').length`) > 0) break; }
  await sleep(800);
  // ★ 2026-10-16：冷启动健壮性——清 storage/cookie 必须在 SUT 源下执行，
  //   about:blank（附着页未开 SUT）上 localStorage.clear() 抛 SecurityError。
  //   先落到 SUT 登录页 → 清 cookie+storage → 重导航，保证登录会话干净。
  await cdp.send("Network.clearBrowserCookies");
  await cdp.ev("localStorage.clear(); sessionStorage.clear();");
  await cdp.send("Page.navigate", { url: SUT });
  for (let i = 0; i < 40; i++) { await sleep(500);
    if (await cdp.ev(`document.querySelectorAll('input').length`) > 0) break; }
  await sleep(800);
  emit(`await page.GetByPlaceholder("请输入登录名").FillAsync("${USER}");`);
  emit(`await page.GetByPlaceholder("请输入密码").FillAsync("${PASS}");`);
  emit(`await page.GetByRole(AriaRole.Button, new() { Name = "登录" }).ClickAsync();`);
  await realFill(cdp, 'input[placeholder="请输入登录名"]', USER, "登录名");
  await realFill(cdp, 'input[placeholder="请输入密码"]', PASS, "密码");
  await realClickByText(cdp, "登录", "登录按钮");
  for (let i = 0; i < 40; i++) { await sleep(500);
    if (!(await cdp.ev("location.href")).includes("/login")) break; }
  await sleep(2500);
  console.log("  登录后:", await cdp.ev("location.href"));

  // ── 1. 导航：数据查询 ──
  console.log("\n-- 步骤 1：导航「数据查询」--");
  await navigateMenuAndWait(cdp, "数据查询", ".el-select");
  emit(`await page.Locator("li.el-menu-item").Filter(new() { HasText = "数据查询" }).ClickAsync();`);

  // ── 2. 表单填写：标签点 ──
  console.log("\n-- 步骤 2：填写标签点 --");
  await realFill(cdp, 'input[placeholder="请输入标签点"]', "C.D.TAG1", "标签点", frameRoot);
  emit(`await page.FrameLocator("iframe").GetByPlaceholder("请输入标签点").FillAsync("C.D.TAG1");`);

  // ── 3. 下拉：质量（首选项，不改变数据） ──
  console.log("\n-- 步骤 3：下拉「质量」--");
  await recordSelect({ ph: "请选择质量" }, "first", "质量");

  // ── 4. 按钮：查询 ──
  console.log("\n-- 步骤 4：点击「查询」--");
  await recordButton("查询", "查询按钮");
  await sleep(3000);

  // ── 5. 断言：表格包含标签点 ──
  console.log("\n-- 步骤 5：断言查询结果 --");
  await recordAssertTable("C.D.TAG1");

  // ── 6. 下拉：采集源（切换到另一选项） ──
  console.log("\n-- 步骤 6：下拉「采集源」切换 --");
  await recordSelect({ ph: "请选择采集源" }, "other", "采集源");

  // ── 7. 按钮：查询（新过滤条件） ──
  console.log("\n-- 步骤 7：再次点击「查询」--");
  await recordButton("查询", "查询按钮(切换采集源后)");
  await sleep(3000);

  // ── 8. 断言：表格可见 ──
  console.log("\n-- 步骤 8：断言表格状态 --");
  await recordAssertTable(null);

  // ── 9. 导航：日志管理 ──
  console.log("\n-- 步骤 9：导航「日志管理」--");
  await navigateMenuAndWait(cdp, "日志管理", ".el-table");
  emit(`await page.Locator("li.el-menu-item").Filter(new() { HasText = "日志管理" }).ClickAsync();`);

  // ── 10. 表单填写：消息内容 ──
  console.log("\n-- 步骤 10：填写消息内容 --");
  await realFill(cdp, 'input[placeholder="请输入消息内容"]', "login", "消息内容", frameRoot);
  emit(`await page.FrameLocator("iframe").GetByPlaceholder("请输入消息内容").FillAsync("login");`);

  // ── 11. 下拉：首个可见下拉（动态发现） ──
  console.log("\n-- 步骤 11：下拉（首个可见）--");
  const sel11 = await firstSelectLocator();
  await recordSelect(sel11, "first", "日志管理下拉");

  // ── 12. 按钮：查询 + 重置 ──
  console.log("\n-- 步骤 12：点击「查询」「重置」--");
  await recordButton("查询", "查询按钮(日志管理)");
  await sleep(2500);
  await recordButton("重置", "重置按钮(日志管理)");
  await sleep(1200);

  // ── 13. 导航：报警管理 ──
  console.log("\n-- 步骤 13：导航「报警管理」--");
  await navigateMenuAndWait(cdp, "报警管理", ".el-table");
  emit(`await page.Locator("li.el-menu-item").Filter(new() { HasText = "报警管理" }).ClickAsync();`);

  // ── 14. 表单填写：描述 ──
  console.log("\n-- 步骤 14：填写描述 --");
  await realFill(cdp, 'input[placeholder="请输入描述"]', SCENE, "描述", frameRoot);
  emit(`await page.FrameLocator("iframe").GetByPlaceholder("请输入描述").FillAsync("${SCENE}");`);

  // ── 15. 按钮：查询 ──
  console.log("\n-- 步骤 15：点击「查询」(报警管理) --");
  await recordButton("查询", "查询按钮(报警管理)");
  await sleep(3000);

  // ── 16. 断言：表格可见 ──
  console.log("\n-- 步骤 16：断言表格状态 --");
  await recordAssertTable(null);

  console.log(`\n========== 「${SCENE}」录制完成 ==========`);
} finally {
  writeFileSync(OUT, emitted.join("\n") + "\n", "utf8");
  console.log(`已写出 ${emitted.length} 行录制代码 →`, OUT.pathname);
  cdp.close();
}
