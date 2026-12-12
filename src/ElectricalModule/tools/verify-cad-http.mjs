#!/usr/bin/env node
// ====
// 验证「电气原理图 → DWG」的 REST（--http）通道在本机真实 OpenCADStudio 上可用。
//
//   传统主通道是 `exe --export in.dxf out.dwg`；新版本源码树多出 `--http`（REST
//   图元接口），ElectricalCadExportService 会把它作为回退通道使用。两种通道
//   最终都应由 CAD 内核自己写 DWG。
//
//   本脚本用真实 HTTP 打一遍完整流程：
//     GET  /api/v1/ready                                  就绪探测
//     POST /api/v1/documents            {}                新建空白图纸
//     POST /api/v1/entities             {entities:[...]}  批量写入图元
//     GET  /api/v1/entities?detail=full                   回读校验
//     POST /api/v1/save                 {path:"x.dwg"}    保存为真 DWG
//   并核对产物魔术字节 AC10xx。
//
//   用法：
//     node verify-cad-http.mjs [OpenCADStudio.exe 路径]
// ====

import { spawn } from "node:child_process";
import { existsSync, mkdtempSync, readFileSync, rmSync, statSync } from "node:fs";
import { tmpdir } from "node:os";
import { join } from "node:path";
import net from "node:net";

const sleep = (ms) => new Promise((r) => setTimeout(r, ms));

function findExe() {
  const arg = process.argv.find((a, i) => i >= 2 && !a.startsWith("-"));
  const cands = [
    arg,
    process.env.OPENCADSTUDIO_EXE,
    join(process.env.USERPROFILE || "", "Desktop/OpenCADStudio/target/release/OpenCADStudio.exe"),
    join(process.env.USERPROFILE || "", "Desktop/OpenCADStudio/target/debug/OpenCADStudio.exe"),
    join(process.env.USERPROFILE || "", "Downloads/OpenCADStudio.exe"),
  ].filter(Boolean);
  const hit = cands.find((p) => existsSync(p));
  if (!hit) {
    console.error("找不到 OpenCADStudio.exe；请传路径或设置 OPENCADSTUDIO_EXE");
    process.exit(2);
  }
  return hit;
}

function freePort() {
  return new Promise((res, rej) => {
    const srv = net.createServer();
    srv.unref();
    srv.on("error", rej);
    srv.listen(0, "127.0.0.1", () => {
      const p = srv.address().port;
      srv.close(() => res(p));
    });
  });
}

let pass = 0,
  fail = 0;
function ok(name, cond, extra) {
  if (cond) {
    pass++;
    console.log("PASS  " + name + (extra ? "   [" + extra + "]" : ""));
  } else {
    fail++;
    console.log("FAIL  " + name + (extra ? "   [" + extra + "]" : ""));
  }
}

async function main() {
  const exe = findExe();
  console.log("CAD 引擎: " + exe);

  const help = spawn(exe, ["--help"], { stdio: ["ignore", "pipe", "pipe"] });
  let helpText = "";
  help.stdout.on("data", (d) => (helpText += d));
  help.stderr.on("data", (d) => (helpText += d));
  await new Promise((r) => help.on("exit", r));
  ok("该版本支持 --http", /\s--http\s/.test(helpText) || helpText.includes("--http"));
  ok("该版本支持 --export", /\s--export\s/.test(helpText) || helpText.includes("--export"));
  if (!helpText.includes("--http")) {
    console.log("\n该可执行文件没有 --http，REST 通道不适用。");
    process.exit(fail ? 1 : 0);
  }

  const port = await freePort();
  const base = `http://127.0.0.1:${port}/api/v1`;
  const work = mkdtempSync(join(tmpdir(), "ocs-http-"));
  const winDir = work.replace(/\\/g, "/");

  console.log("HTTP 端口: " + port);
  let savedDwg = null;
  const srv = spawn(exe, ["--http", String(port)], { stdio: ["ignore", "ignore", "ignore"] });

  const api = async (method, path, body) => {
    const r = await fetch(base + path, {
      method,
      headers: body ? { "content-type": "application/json" } : undefined,
      body: body ? JSON.stringify(body) : undefined,
    });
    const text = await r.text();
    let json = null;
    try {
      json = JSON.parse(text);
    } catch {
      /* 非 JSON */
    }
    return { status: r.status, json, text };
  };

  try {
    // ---- 1. 就绪 ----
    let ready = false;
    const deadline = Date.now() + 30000;
    while (Date.now() < deadline) {
      try {
        const r = await fetch(base + "/ready");
        if (r.ok) {
          ready = true;
          break;
        }
      } catch {
        /* 还没起来 */
      }
      await sleep(400);
    }
    ok("HTTP 服务就绪 (/api/v1/ready)", ready);
    if (!ready) throw new Error("服务未在 30s 内就绪");

    // ---- 2. 新建图纸 ----
    const doc = await api("POST", "/documents", {});
    ok("POST /documents 新建图纸", doc.status === 200 || doc.status === 201, "status=" + doc.status + " " + doc.text.slice(0, 120));

    // ---- 3. 反证：前端 exportCadEntities 的原始结构会被引擎整批拒绝 ----
    //        （说明 ElectricalCadExportService.NormalizeForRest 的换算不是可选项）
    const frontendRaw = [
      { type: "LwPolyline", layer: "OCS_WIRES", color: 4, closed: false, vertices: [{ x: 40, y: 100 }, { x: 160, y: 100 }, { x: 160, y: 40 }] },
      { type: "Circle", layer: "OCS_SYMBOLS", color: 1, center: { x: 160, y: 40 }, radius: 6 },
      { type: "Text", layer: "OCS_TEXT", color: 7, value: "接触器 KM1 主触点", position: { x: 205, y: 95 }, height: 8, rotation_deg: 0 },
    ];
    const rawResp = await api("POST", "/entities", { entities: frontendRaw });
    ok("前端原始 {x,y} 结构确实被引擎拒绝（需要换算）", rawResp.status === 400,
      "status=" + rawResp.status + " " + (rawResp.json?.code || ""));

    // ---- 4. 写入图元：C# NormalizeForRest 的输出结构（[x,y] 顶点/坐标） ----
    const normalized = [
      { type: "LwPolyline", layer: "OCS_WIRES", color: 4, closed: false, vertices: [[40, 100], [160, 100], [160, 40]] },
      { type: "Circle", layer: "OCS_SYMBOLS", color: 1, center: [160, 40], radius: 6 },
      { type: "Text", layer: "OCS_TEXT", color: 7, value: "接触器 KM1 主触点", position: [205, 95], height: 8, rotation_deg: 0 },
      { type: "Line", layer: "OCS_SYMBOLS", start: [0, 0], end: [50, 50] },
    ];
    const r2 = await api("POST", "/entities", { entities: normalized });
    ok("POST /entities 接受换算后的 [x,y] 结构", r2.status === 201 && r2.json?.result?.handles?.length === 4,
      "status=" + r2.status + " handles=" + (r2.json?.result?.handles || []).length + " " + r2.text.slice(0, 160));

    // ---- 5. 回读 ----
    const q = await api("GET", "/entities?detail=full&limit=1000");
    const count = q.json?.count ?? q.json?.entities?.length ?? 0;
    ok("GET /entities 回读图元数量正确", count === 4, "count=" + count + " 期望 4");
    const textEnt = (q.json?.entities || []).find((e) => e.type === "Text");
    ok("中文文字无损写入 CAD", !!textEnt && String(textEnt.value).includes("接触器"), textEnt ? textEnt.value : "未找到");

    // ---- 6. 保存为真 DWG ----
    savedDwg = winDir + "/out.dwg";
    const save = await api("POST", "/save", { path: savedDwg });
    ok("POST /save 保存 DWG", save.status === 200, "status=" + save.status + " " + save.text.slice(0, 140));
  } catch (e) {
    fail++;
    console.log("EXCEPTION  " + (e?.stack || e));
  } finally {
    // 服务端还持着图纸句柄，必须先退出再读文件，否则 EBUSY
    try {
      srv.kill();
    } catch {}
    await sleep(1200);

    if (savedDwg) {
      const localDwg = join(work, "out.dwg");
      if (!existsSync(localDwg)) {
        fail++;
        console.log("FAIL  DWG 文件已落盘   [未找到 " + localDwg + "]");
      } else {
        const size = statSync(localDwg).size;
        const magic = readFileSync(localDwg).subarray(0, 6).toString("latin1");
        ok("DWG 文件已落盘", size > 128, size + " 字节");
        ok("产物是合法 DWG（魔术字节 AC10xx）", /^AC10/.test(magic), "magic=" + magic);
      }
    }

    try {
      rmSync(work, { recursive: true, force: true });
    } catch {}
  }

  console.log("\nRESULT  pass=" + pass + "  fail=" + fail);
  process.exitCode = fail ? 1 : 0;
}

main().catch((e) => {
  console.error("运行失败: " + (e?.stack || e));
  process.exit(2);
});
