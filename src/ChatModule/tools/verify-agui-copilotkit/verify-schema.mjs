// AG-UI 事件 schema 校验（离线）。用 @ag-ui/core 的 zod schema —— 就是 CopilotKit 客户端
// 校验事件用的同一份，所以"字段名写错 / optional 键写成 null / 多塞私有键"这类问题
// 不用起服务、不用模型就能复现。
//
// 用法：node verify-schema.mjs <events.jsonl>
//   事件由 `verify-ag-ui --dump <path>` 产出（覆盖我们能发的每一种事件）。

import { readFileSync } from "node:fs";
import { EventSchemas } from "@ag-ui/core/schemas";

const file = process.argv[2];
if (!file) {
  console.error("用法: node verify-schema.mjs <events.jsonl>");
  process.exit(2);
}

const lines = readFileSync(file, "utf8").split("\n").filter((l) => l.trim().length > 0);

let pass = 0;
const failures = [];

for (const [i, line] of lines.entries()) {
  let evt;
  try {
    evt = JSON.parse(line);
  } catch (e) {
    failures.push(`#${i + 1} JSON 解析失败: ${e.message}`);
    continue;
  }

  // EventSchemas 是一个 z.discriminatedUnion("type", [...])，不是按名字索引的表 ——
  // 直接 safeParse 整条事件，未知 type 会以 "Invalid discriminator value" 报出来。
  const r = EventSchemas.safeParse(evt);
  if (r.success) {
    pass++;
  } else {
    const detail = r.error.issues
      .map((x) => `${x.path.join(".") || "(root)"}: ${x.message}`)
      .join("; ");
    failures.push(`#${i + 1} ${evt.type} → ${detail}\n      ${line}`);
  }
}

console.log(`========== AG-UI schema: ${pass} PASS / ${failures.length} FAIL (共 ${lines.length} 条) ==========`);
for (const f of failures) console.log("  ! " + f);
process.exit(failures.length === 0 ? 0 : 1);
