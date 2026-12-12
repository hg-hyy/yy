#!/usr/bin/env node
// ====
// 静态契约：前端几何结构 → OpenCADStudio REST 图元结构的字段换算
//
//   实测（见 verify-cad-http.mjs）：
//     前端 exportCadEntities() 产出 vertices:[{x,y}] / center:{x,y} / position:{x,y}
//     CAD 引擎 REST 接口只认      vertices:[[x,y]] / center:[x,y] / position:[x,y]
//   直接把前端结构转发过去会被整批拒绝：
//     400 {"code":"invalid_vertices","error":"polyline vertices must be finite [x,y]"}
//   而引擎的校验是**整批原子**的 —— 一条不合法，整批回滚，一张图都写不进去。
//
//   因此 ElectricalCadExportService.NormalizeForRest 的存在不是可选项。
//   本脚本守住这段换算不被删掉/改错。
// ====

import { readFileSync } from "node:fs";
import { dirname, resolve } from "node:path";
import { fileURLToPath } from "node:url";

const __dirname = dirname(fileURLToPath(import.meta.url));
const SRC = resolve(__dirname, "../Services/ElectricalCadExportService.cs");
const src = readFileSync(SRC, "utf8");

let pass = 0,
  fail = 0;
function check(name, cond, detail) {
  if (cond) {
    pass++;
    console.log("PASS  " + name + (detail ? "   [" + detail + "]" : ""));
  } else {
    fail++;
    console.log("FAIL  " + name + (detail ? "   -> " + detail : ""));
  }
}

// 只在托管代码区（排除注释）里找，避免注释里提到也算命中
const code = src.replace(/\/\/[^\n]*/g, "").replace(/\/\*[\s\S]*?\*\//g, "");

console.log("== 换算函数存在且被真正调用 ==");
check("定义了 ToPointArray", /private static JsonArray\? ToPointArray\(JsonNode\? node\)/.test(code));
check("定义了 NormalizeForRest", /private static JsonNode NormalizeForRest\(JsonNode entity\)/.test(code));
check("ExportViaRestAsync 确实调用了 NormalizeForRest", /NormalizeForRest\(e\)/.test(code));
check("退化图元以 __skip 标记并被过滤", /\["__skip"\] = true/.test(code) && /o\["__skip"\] is not null/.test(code));

console.log("\n== ToPointArray：{x,y} → [x,y] ==");
check("识别 JsonArray 形式（已是 [x,y]）", /if \(node is JsonArray arr\)/.test(code));
check("识别 JsonObject 形式的 x / y", /var x = Read\("x"\)/.test(code) && /var y = Read\("y"\)/.test(code));
check("产出 JsonArray(x, y)", /return new JsonArray\(x, y\)/.test(code));
check("非有限坐标返回 null（不把 NaN 送进引擎）", /if \(!double\.IsFinite\(x\) \|\| !double\.IsFinite\(y\)\) return null;/.test(code));

console.log("\n== 各图元类型映射 ==");
check("LwPolyline / Polyline → LwPolyline", /case "lwpolyline":[\s\S]{0,120}?dst\["type"\] = "LwPolyline"/.test(code));
check("vertices 逐点经 ToPointArray 转换", /foreach \(var v in varr\)[\s\S]{0,220}?toPointArray|foreach \(var v in varr\)[\s\S]{0,220}?ToPointArray\(v\)/.test(code));
check("顶点少于 2 个时跳过（引擎要求 ≥2）", /if \(verts\.Count < 2\)/.test(code));
check("Circle → center + radius 且 radius 必须有限非负", /dst\["type"\] = "Circle"/.test(code) && /radius < 0\) return new JsonObject/.test(code));
check("Text → value + position + height + rotation_deg", /dst\["type"\] = "Text"/.test(code) && /dst\["rotation_deg"\]/.test(code) && /dst\["height"\]/.test(code));
check("Text 空内容被跳过（引擎会 invalid_text）", /if \(string\.IsNullOrWhiteSpace\(value\)\) return new JsonObject/.test(code));
check("公共属性 layer / color 被保留", /dst\["layer"\] = layer\.DeepClone\(\)/.test(code) && /dst\["color"\] = color\.DeepClone\(\)/.test(code));

console.log("\n== 保存后的产物校验 ==");
check("Save 之后先释放 CAD 进程再校验文件（否则 EBUSY）", /client\.SaveAsync\(fullPath\);[\s\S]{0,600}?client\.Dispose\(\);[\s\S]{0,300}?VerifyDwg/.test(code));
check("产物不是合法 DWG 时抛错而不是静默成功", /REST 通道已保存但产物不是合法 DWG/.test(code));

console.log("\nRESULT  pass=" + pass + "  fail=" + fail);
process.exitCode = fail ? 1 : 0;
