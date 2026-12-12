// CopilotKit 真机验证（协议层）：用 CopilotKit 底层同款客户端 @ag-ui/client 连我们的 /v1/ag-ui
//
// 验证三件事：
//   1. 普通对话能跑通（RUN_STARTED → TEXT_MESSAGE_* → RUN_FINISHED）
//   2. 需要审批的工具调用会挂起（RUN_FINISHED{outcome:{type:"interrupt"}}），且客户端能拿到 pendingInterrupts
//   3. 带 resume 的第二次 run 能接着跑完（工具真正执行、最终 RUN_FINISHED 无 interrupt）
//
// 用法：BASE=http://127.0.0.1:5342 TOKEN=xxx node verify.mjs

import { HttpAgent } from "@ag-ui/client";

const BASE = process.env.BASE ?? "http://127.0.0.1:5342";
const TOKEN = process.env.TOKEN ?? "";
const URL_ = `${BASE}/v1/ag-ui`;

let pass = 0, fail = 0;
const ok = (cond, name, detail = "") => {
  if (cond) { pass++; console.log(`  + ${name}${detail ? " — " + detail : ""}`); }
  else { fail++; console.log(`  ! ${name}${detail ? " — " + detail : ""}`); }
};

const makeAgent = () =>
  new HttpAgent({
    url: URL_,
    headers: TOKEN ? { Authorization: `Bearer ${TOKEN}` } : {},
  });

const collect = () => {
  const events = [];
  return { events, subscriber: { onEvent: ({ event }) => events.push(event) } };
};

const types = (events) => events.map((e) => e.type);
const texts = (events) =>
  events.filter((e) => e.type === "TEXT_MESSAGE_CONTENT").map((e) => e.delta ?? "").join("");

// ── 1. 普通对话 ─────────────────────────────────────────────
console.log("\n[1] 普通对话");
{
  const agent = makeAgent();
  const { events, subscriber } = collect();
  agent.messages.push({ id: "m1", role: "user", content: "只回答一个字：好" });

  await agent.runAgent({ runId: "ck-run-1" }, subscriber);

  const t = types(events);
  ok(t[0] === "RUN_STARTED", "首帧是 RUN_STARTED", t[0] ?? "(空)");
  ok(t.includes("TEXT_MESSAGE_START") && t.includes("TEXT_MESSAGE_END"), "文本消息有 START/END 配对");
  ok(t[t.length - 1] === "RUN_FINISHED", "末帧是 RUN_FINISHED", t[t.length - 1] ?? "(空)");
  ok(texts(events).length > 0, "收到正文", JSON.stringify(texts(events).slice(0, 20)));
  ok(agent.pendingInterrupts.length === 0, "普通对话不应产生 interrupt");
  console.log("    事件序列:", t.join(" → "));
}

// ── 2. 需要审批的工具调用 ────────────────────────────────────
console.log("\n[2] 工具审批（应挂起）");
let interrupt = null;
let approvalAgent = null;
{
  const agent = makeAgent();
  approvalAgent = agent;
  const { events, subscriber } = collect();
  agent.messages.push({ id: "m1", role: "user", content: "请调用 RunShellCommand 执行 whoami" });

  await agent.runAgent({ runId: "ck-run-2" }, subscriber);

  const t = types(events);
  const finished = events.filter((e) => e.type === "RUN_FINISHED").at(-1);
  const outcome = finished?.outcome;

  ok(outcome?.type === "interrupt", "RUN_FINISHED 的 outcome 是 interrupt", outcome?.type ?? "(无)");
  ok(agent.pendingInterrupts.length >= 1, "客户端拿到 pendingInterrupts", `${agent.pendingInterrupts.length} 个`);

  interrupt = agent.pendingInterrupts[0] ?? null;
  if (interrupt) {
    ok(typeof interrupt.id === "string" && interrupt.id.length > 0, "interrupt 带 id", interrupt.id);
    // 我们发 tool_approval，官方 SDK 发 tool_call —— 两边命名不同，这里只要求"有 reason"，
    // 具体值打出来做对照（形状差异本身是审计结论的一部分）。
    ok(typeof interrupt.reason === "string" && interrupt.reason.length > 0,
      "interrupt 带 reason", String(interrupt.reason));
    ok(!!interrupt.responseSchema, "interrupt 带 responseSchema", JSON.stringify(interrupt.responseSchema ?? null).slice(0, 80));
  }

  // 关键：挂起时内容块必须已闭合（我们修过的 bug）
  const idxEnd = t.lastIndexOf("TEXT_MESSAGE_END");
  const idxFin = t.lastIndexOf("RUN_FINISHED");
  ok(idxEnd >= 0 && idxEnd < idxFin, "TEXT_MESSAGE_END 在 RUN_FINISHED 之前",
    idxEnd < 0 ? "缺 TEXT_MESSAGE_END" : `end@${idxEnd} < finished@${idxFin}`);

  console.log("    事件序列:", t.join(" → "));
}

// ── 3. resume 续跑 ──────────────────────────────────────────
console.log("\n[3] resume 续跑");
if (!interrupt) {
  ok(false, "resume", "上一步没拿到 interrupt，跳过");
} else {
  // ★ resume 必须带**同一个 threadId**：服务端按 threadId 找那条挂起的 run。
  //   第一次用新实例试的时候 409 了 —— 新实例的 threadId 是新的，服务端当然找不到。
  //   真实客户端（CopilotKit）也是这样：同一个对话上下文里点"批准"，threadId 不变。
  const agent = approvalAgent;
  const { events, subscriber } = collect();

  let resumeError = "";
  try {
    await agent.runAgent(
      {
        runId: "ck-run-3",
        resume: [{ interruptId: interrupt.id, status: "resolved", payload: { approved: true } }],
      },
      subscriber,
    );
  } catch (e) {
    resumeError = e?.message ?? String(e);
  }

  const t = types(events);
  if (resumeError) {
    ok(false, "resume 未抛错", resumeError.slice(0, 120));
    console.log("    事件序列:", t.join(" → ") || "(空)");
    console.log(`\n${pass}/${fail} —— 存在失败项`);
    process.exit(1);
  }
  ok(t.includes("RUN_STARTED"), "resume 也发 RUN_STARTED");
  ok(t[t.length - 1] === "RUN_FINISHED", "resume 跑到 RUN_FINISHED", t[t.length - 1] ?? "(空)");
  ok(agent.pendingInterrupts.length === 0, "resume 后不再有 interrupt", `${agent.pendingInterrupts.length} 个`);
  ok(t.includes("TOOL_CALL_START"), "工具真的被执行（有 TOOL_CALL_START）");
  console.log("    事件序列:", t.join(" → "));
  console.log("    正文:", JSON.stringify(texts(events).slice(0, 60)));
}

console.log(`\n${pass}/${fail} —— ${fail === 0 ? "CopilotKit 协议层全绿" : "存在失败项"}`);
process.exit(fail === 0 ? 0 : 1);
