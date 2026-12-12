// 一次性探针：验证「C# 生成的 Markdown 大纲」能否被前端 aiBuildMindMap 正确展开。
//
// 用法: node probe-md-to-mind.mjs
// 做法: 把 wwwroot/MindFlow 整目录复制到系统临时目录（★ 绝不在 wwwroot 里留临时文件 ——
//       wwwroot 是 TestStudio 项目的 Content glob，构建期间多一个文件会让 MSBuild 报 MSB3030），
//       注入探针脚本后 chrome --headless --dump-dom，读 <title> 里的结果。
import { readFileSync, writeFileSync, mkdtempSync, cpSync, rmSync, existsSync } from "node:fs";
import { execFileSync } from "node:child_process";
import { dirname, resolve, join } from "node:path";
import { fileURLToPath } from "node:url";
import { tmpdir } from "node:os";

const __dirname = dirname(fileURLToPath(import.meta.url));
const SRC_DIR = resolve(__dirname, "../../TestStudio/wwwroot/MindFlow");

const CANDIDATES = [
  process.env.CHROME_PATH,
  "C:/Program Files/Google/Chrome/Application/chrome.exe",
  "C:/Program Files (x86)/Google/Chrome/Application/chrome.exe",
  "C:/Program Files (x86)/Microsoft/Edge/Application/msedge.exe",
  "C:/Program Files/Microsoft/Edge/Application/msedge.exe",
].filter(Boolean);

const browser = CANDIDATES.find((p) => existsSync(p));
if (!browser) { console.error("找不到 Chrome/Edge"); process.exit(2); }

// ★ 与 MindMarkdownIO.SerializeOutline 完全一致的产物：根 + 2 个一级子 + 1 个二级孙
const MARKDOWN = [
  "- 测试方案",
  "    - 功能测试",
  "        - 登录",
  "    - 异常测试",
].join("\n");

const probeScript = `
<script>
(function () {
  function report(text) {
    document.title = "PROBE:" + text;
    var el = document.getElementById("__probe_out");
    if (el) el.textContent = text;
  }
  window.addEventListener("load", function () {
    setTimeout(function () {
      try {
        var r = window.aiBuildMindMap(${JSON.stringify(MARKDOWN)}, "测试方案脑图");
        var nodes = window.MF_ALL_MIND_NODES ? window.MF_ALL_MIND_NODES().length : -1;
        report(JSON.stringify({ ok: r && r.ok, built: r && r.nodes, canvas: nodes }));
      } catch (e) {
        report("ERR:" + (e && e.message));
      }
    }, 1200);
  });
})();
</script>
<div id="__probe_out" style="display:none"></div>
`;

const work = mkdtempSync(join(tmpdir(), "mindflow-probe-"));
try {
  cpSync(SRC_DIR, work, { recursive: true });

  const index = join(work, "index.html");
  writeFileSync(
    join(work, "__md_probe.tmp.html"),
    readFileSync(index, "utf8").replace("</body>", probeScript + "</body>"),
    "utf8"
  );

  const probeUrl = "file:///" + join(work, "__md_probe.tmp.html").replace(/\\/g, "/");

  const dom = execFileSync(browser, [
    "--headless=new", "--disable-gpu", "--no-sandbox",
    "--virtual-time-budget=15000",
    "--dump-dom", probeUrl,
  ], { encoding: "utf8", timeout: 120000, maxBuffer: 64 * 1024 * 1024 });

  const m = dom.match(/<title>([^<]*)<\/title>/);
  const out = m ? m[1] : "(no title)";
  console.log("结果:", out);

  if (!out.startsWith("PROBE:")) process.exit(3);
  const r = JSON.parse(out.slice(6));
  // 期望：根 + 2 子 + 1 孙 = 4 个主题；ok=true
  const pass = r.ok === true && r.built === 4;
  console.log(pass ? "[PASS] Markdown 大纲 → 4 个主题（含二级孙节点）"
                   : "[FAIL] 期望 built=4, ok=true，实际 " + out);
  process.exit(pass ? 0 : 1);
} finally {
  try { rmSync(work, { recursive: true, force: true }); } catch (e) { /* ignore */ }
}
