# TestStudio × Pi / FreeHand 交叉验证（2026-12-09）

> 依据：`C:\Users\Administrator\.qwenwork\workspace\2026-12-08\mxdyo3pcw1sr9nle\outputs\Pi-vs-FreeHand-Agent核心交叉调研.md`
> 方法：只认仓库源码事实，给文件与行号；不采信报告里的厂商自报 benchmark。
> 标注：✅ 已实现 ｜ 🟡 部分 ｜ ❌ 缺失 ｜ ⚠️ 已实现但与报告口径不同

---

## 0. 一句话结论

**TestStudio 不是 Pi 或 FreeHand 的复制品，而是“第 3 条路”：**
在 Windows 上用 .NET + MAF 做**多工具结构化 Agent**，同时把 Pi/FreeHand 都缺的
**沙箱 / 审批 / 硬预算 / 三态权限**做在代码层；报告点名的四个短板里 **calltrace / 统一 meter / 空回复重试
已在 2026-12-09 补齐**，只剩 **Codemode**（单脚本内串联多工具）是**有意不做**。

报告 §12 建议“借 FreeHand 四件事、不借两件事”。逐条核对：**4 件里 3 件已补（2026-12-09）、
第 4 件“模型自管上下文”明确不借；2 件不建议借的全部没有踩坑。**

---

## 1. 交叉验证矩阵

| 报告判据 | Pi | FreeHand | TestStudio | 证据 |
|---|---|---|---|---|
| Windows 原生 | ✅ | ❌ 阻断 | ✅ | `net10.0-windows` / CLI |
| Agent 循环（多工具） | 双层 while | 单 bash | MAF 工具循环 + 四层中间件 | `AgentMiddlewares.cs` |
| **硬预算 turn** | ❌ 核心无 | ✅ 1000 | ✅ **40 轮/120 工具/3 同调/45 分** | `RunBudgetGuard.cs:22` |
| **硬预算 cost** | ❌ | ✅ 可选 | ✅ 可配 `cost=N` 元，默认关 | `RunBudgetGuard.cs:20,47` |
| 工具按需挂载 | ❌ 全量 | ✅ 1 个 | ✅ **MaxMounted=28 + LRU + 常驻/临时** | `ToolRouting.cs:78` |
| Codemode | ✅ | ❌ | ❌ | 全仓无 `codemode` |
| MCP | ✅ 原生 | 🟡 CLI 调 | ✅ 原生 `McpService` + `mcp add` | `src/Agent/Services/McpService.cs` |
| 会话树 fork/branch | ✅ JSONL 树 | ❌ 线性 | 🟡 `parentId` 树 + 游标，无 fork/clone UI | `AgentSessionLog.cs:36` |
| 自动压缩 | ✅ 16384/20000 | 🟡 默认关 | ✅ 四道策略 + 缓存 + 结构校验重试 | `AgentFactory.cs:1039` |
| 工具结果截断 | ✅ 2000 字符 | — | ✅ `TruncateDetail(..., 2000)` | `AgentService.cs:1474` |
| 模型自管 transcript | ❌ | ✅ | ❌ **（正确选择）** | 无编辑历史工具 |
| 图片/推理拒绝自愈 | 🟡 | ✅ | ✅ 且安全拒绝零重试 | `ModelRecovery.cs:17,33` |
| 溢出压缩重试 | ✅ | ✅ | ✅ | `OverflowCompaction` + `ModelRetry` |
| tool pair 修复 | 🟡 | ✅ | ✅ | `ToolCallPairGuard.cs:47` |
| 配额/计费终态 | — | ✅ stop | ✅ 零重试（含中文措辞） | `ModelRetry.cs:53,57` |
| **空回复重试 3 次** | — | ✅ | ✅ **已补**：非流式+流式有界缓冲 | `ModelRetry.cs` / `ModelRecovery.IsEmptyResponse` |
| 沙箱 | ❌ | ❌ | ✅ **JobObject + FailClosed=true** | `SandboxPolicy.cs:45` |
| 审批 | ❌ | ❌ | ✅ 三级 + 三态分类器 Deny | `AgentPermissionClassifier.cs:13` |
| 凭据过滤 | 🟡 trust | ✅ env filter | ✅ `SECRET_EXFIL` + ChildEnvironment 白名单 | `ChildEnvironment.cs` |
| Provider 数 | 43 | 4 | 4 协议（含国内端点） | `AiProtocol.cs` |
| 每轮 meter | 🟡 usage | ✅ turn/ctx/cost/elapsed | ✅ **已合并**：`/v1/meter` + 上下文面板 | `AgentWebHost.cs` `/v1/meter` |
| 字节级 calltrace | ❌ | ✅ | ✅ **已补**：内容寻址快照 + `trace/request` 索引 | `CallTraceStore.cs` / `CaptureCallTrace` |

---

## 2. 报告 §12 建议的逐条核对

### 建议借的四件

1. **每轮 meter：turn / context / tokens / cost / elapsed，给 Agent 和人可见**
   → ✅ **已补（2026-12-09）**。新增 `/v1/meter` 合并 turn/context/tokens/cost/elapsed，
   前端上下文面板同步展示。
   <para>设计纪律：**只归并、不另建计量** —— turn 取 `RunBudgetGuard.Snapshot()`，
   tokens/cost 取 `TokenMeter.CurrentSnapshot()`（复用与日志同一份 `BuildSummary`），
   容量取 config.json。后端拿不到浏览器历史，所以 context 只给容量 + note，
   已用由前端 `POST /v1/context-usage/estimate` 补 —— 绝不报一个假的 used。
   `tokens.active=false` 时面板显示"未启用计量"，不把读不到伪装成 0 元。
   <para>实测（临时宿主）：`turn 0/40, tools 0/120, cap 960000, tokens.active=false` —— 口径正确。

2. **`max_turns` / `max_cost_usd` 硬上限**
   → ✅ **已实现，且比 Pi 强**。默认 40 轮 / 120 工具 / 3 次相同调用 / 45 分钟；
   `run-budget.txt` 写 `cost=20` 即触顶终结本轮（`RunBudgetGuard.cs:20,47`）。
   默认关成本的理由写得很清楚：“默认替人设上限不合适” —— 与 FreeHand 默认 1000 轮的思路不同。

3. **calltrace 级别的请求/上下文可观测**
   → ✅ **已补（2026-12-09）**。`CallTraceStore` + `CaptureCallTrace`：发送前把
   messages/tools/instructions 序列化成内容寻址快照，日志只留 hash + 索引（详见 §3 P0）。
   ★ 仍然要记住这条区分：项目里原有的 `BuildCallTrace()` 是**子 Agent 委派过程块**
   （最多 12 步，给模型看，`DelegationTrace.cs:22`），名字像但语义完全不同 —— 它不能当请求重建用。

4. **模型自管上下文的“可选模式”，保留审计和证据落盘**
   → ❌ 没有。但报告自己也说“不要作为唯一记忆”，TestStudio 有 `FileHistory` 检查点 +
   `QaWorkspace` 证据落盘，**不借是对的**。

### 建议不借的两件

5. **单 bash 取代结构化工具**
   → ✅ 没踩坑。TestStudio 有 28+ 按需挂载的结构化工具、MCP、权限分级。

6. **模型直接编辑 transcript 作为唯一记忆**
   → ✅ 没踩坑。无编辑历史的工具，回退走 `FileHistory` 检查点（有留底、有匹配校验）。

---

## 3. 三个真正的差距（按收益排序）

### ~~P0：字节级 calltrace~~ ✅ 已完成（2026-12-09）

报告的强观点：“如果 QA 需要‘为什么模型当时看到这些字节’，FreeHand 的 calltrace 更强。”
TestStudio 此前只能从日志/向量库事后拼，无法逐请求重建**发送时的完整 items**。

**落点**：`src/Core/Services/CallTraceStore.cs`（存储 + 确定性序列化）+ `AgentMiddlewares.CaptureCallTrace`
（捕获点，在 `SanitizeMessagesForEndpoint` + `PiiRedactor` **之后**、`innerChatClient` **之前**）。

- 快照内容：`schema / tag / streaming / redacted / instructions / tools(name+description+schema) /
  options(modelId,temperature,topP,maxOutputTokens,seed,allowMultipleToolCalls,stopSequences) /
  messages(role+author+id+contents)`；`contents` 按类型分流：
  `text` / `tool_call(callId,name,args)` / `tool_result(callId,result)` / `data(mediaType,bytes,sha256)` /
  `uri` / `error` / `reasoning(只记长度)`。
- 内容寻址：`logs/sessions/calltrace/<sid>/<hash 前 2 位>/<hash>.json`，SHA256 全 64 位。
  **同内容只落一份**（重试天然去重），且 hash 自证——读回来的字节再哈希必须等于文件名。
- 索引：新事件 `trace/request`，只有 `runId/seq/traceHash/traceBytes/traceStored/toolCount/traceTag/traceRedacted`；
  `turn/request` 同时带上 `traceHash/traceBytes/traceStored`，一条记录就能跳到快照。
  ★ 索引独立于响应：请求抛异常时 `turn/request` 不会写，而那正是最需要证据的时刻。
- 脱敏复用：消息走 `PiiRedactor`（幂等二次过，占位符不会被再命中）；`instructions` 此前**没有任何脱敏入口**，
  快照是唯一会把它落盘的地方，因此在启用脱敏时对它单独脱，并在索引里标 `traceRedacted=true`
  （此时 hash 未必等于线缆字节——隐私优先于保真，这是刻意的）。
- 体积闸：单条 8MB 超限只记 hash 不落正文（`traceStored=false`）；单会话 64MB 超限按写入时间淘汰最旧到 48MB；
  `PurgeArtifacts`（删会话）连带删快照目录，避免“会话删了磁盘还在涨”重演。
- 边界：只写本地 `logs/sessions/` 下（与既有会话日志同目录同权限），**不新增任何网络入口**；
  只覆盖 Chat 链路（Compaction/Memory 客户端不过脱敏中间件，捕获它们等于把未脱敏内容写盘）。
- 测试 `CallTraceTests` 12/12（负向：注释掉 `ChatClientMiddleware` 里的捕获 → 链上用例 1 红）；
  全量 **3,654 / 0 failed**。

### ~~P1：统一 meter~~ ✅ 已完成（2026-12-09）

已合并为 `/v1/meter` + 前端面板一个视图，见 §2 第 1 条。
测试 `UnifiedMeterTests` 4/4（负向：删 tokens 维度 → 1 红）。

### ~~P2：空回复重试~~ ✅ 已完成（2026-12-09）

- `ModelRecovery.IsEmptyResponse()`：**只认"什么都没有"** —— 有工具调用/图片/任意非空白内容都不算空，
  否则会把合法的"只调工具不说话"轮次反复重试。
- 非流式：成功返回但空 ⇒ 重试，最多 `MaxRetries=3` 次，到顶原样返回。
- 流式：**有界缓冲** —— 拿到第一个非空白字符前不 yield；流结束仍全空白就重试；
  一旦有实质内容立即 flush 缓冲进入正常逐字模式（空白 update 不吐给用户）。
  `probing/probe/probeChars` **每轮重试都重置**（放循环外会让第二次直接跳过判据）。
- 测试 `EmptyReplyRetryTests` 11/11（负向：禁用非流式判空 → 2 红）。

---

## 4. 不该做的事（避免为了对齐报告而倒退）

- **不要引入单 bash 工具**：QA 需要可审计的结构化工具，且报告自己承认“不是所有模型都擅长 shell”。
- **不要让模型编辑 transcript**：证据链会被删，TestStudio 的 `FileHistory` + `QaWorkspace` 才是正确方向。
- **不要默认开启 cost 硬闸**：`RunBudgetGuard` 默认关是深思熟虑的；给个人用却替人设钱上限会炸。
- **不要用 FreeHand 自报 benchmark 推导选型**：报告 §9 明确标注为厂商自报、未复现。

---

## 5. 与之前工作的呼应

- 本轮刚做的**结构化摘要提示词 + 结构校验重试**正好补上报告 §4 的痛点：
  “自动压缩可能丢细节”。真跑证明：默认摘要丢了 `ReadCheckStatus` 符号名，
  结构化摘要 + 重试后连续 5 次字面判据 6/6。
- `RunBudgetGuard` 与报告 §5 的“FreeHand 硬预算阶梯”同构，但用了 .NET AsyncLocal 作用域实现，
  并支持子 Agent 自己的 `maxTurns` 覆盖（父亲 40 不会盖掉子 Agent）。
- 安全层是 TestStudio **相对两个参照物的唯一显著领先**：
  两者都“无内置沙箱、无审批”，TestStudio 已把沙箱 FailClosed + 三级审批写进代码。

---

## 6. 结论

报告的最终判断“Pi 做底座、借 FreeHand 四件事”对 TestStudio 依然成立，但要修正一句：
**TestStudio 已经不是“要选哪个底座”——它自己就是一条路。** P0 字节级 calltrace、P1 统一 meter、
P2 空回复重试三件均已补（2026-12-09），报告点名的四件里只剩“模型自管上下文”是**明确不借**
（FreeHand 让模型直接改 transcript，TestStudio 用 `FileHistory` + 压缩管线，证据链不该交给模型）。
下一步的价值不在继续对齐参照物，而在把已补的三件在真实 SUT 上跑出证据。
