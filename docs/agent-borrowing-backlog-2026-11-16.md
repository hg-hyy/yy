# Agent 借鉴清单：八仓调研 → TestStudio 落点

> 输入：`C:/Users/Administrator/Desktop/agents/` 下 13 份调研报告（pi / oh-my-pi / opencode / ZCode / deepseek-harness / MAF / TokenEconomizer / CL4R1T4S / DevUI 对照 / 融合设计 / 分叉回退 / 事件溯源 / 七仓合并）。
> 本文只回答一件事：**这些报告里还有哪些东西值得搬进 TestStudio，按什么顺序搬。**
> 不做的事：重复论证已经落地的部分，也不复述报告原文（原文见各报告，落点见下表）。

---

## 0. 一句话

**还值得借鉴的是「记账与观测」层，不是「循环」层。**
循环骨架、压缩位置、Provider 顺序、只读缓存、代次闸门、副作用记账前几轮都搬完了；
剩下的缺口几乎都在「事后能不能算出账、能不能复盘」，而且都是小改动。

---

## 1. 已落地（去重清单，不必再看）

判断依据是代码现状，不是计划。列在这里是为了避免下一轮又把它们当"待办"重做一遍。

| 能力 | 落点 | 看门人 |
|---|---|---|
| 会话事件日志（只追加）+ 崩溃闭环 | `Shared.Services.AgentSessionLog` | `verify-session-truth` |
| 消息带 `msgId/parentId` + 游标 `session/leaf` + `ReadPath`/`AdvanceToTip`/`ForkToNewSession` | 同上 | `SessionTreeTests`(7) / `verify-ui-perf` U25 |
| `turn/request` 三段指纹（instr / toolSchema / msg） | `Middlewares.AgentRequestLog` | `AgentRequestLogTests`(7) / U22·U23 |
| 授权三态 `Regular/Explicit/Prohibited`，Prohibited 先于模式判定 | `Tools.ToolAccessPolicy` | `ToolAccessPolicyTests`(20) / `verify-tool-approval`(82) |
| 副作用账本（只读可重试 / 有副作用先核实） | `Middlewares.ToolEffectLedger` + `CloseInterruptedRun` | `ToolEffectLedgerTests`(13) / U24 |
| 压缩住在历史读取侧（不挂 chatClient） | `VectorChatHistoryProvider.CompactAsync` | `AgentRuntimeAuditBatch3Tests` |
| 摘要缓存两种安全形态（完全相同 / 追加式增长） | `Providers.CompactionMemoCache` | `CompactionMemoTests`(10) |
| 只读调用结果缓存 | `Middlewares.ReadOnlyCallCache` | `ReadOnlyCallCacheTests`(33) |
| 流式刷新代次闸门 `flushSeq/appliedSeq` | `ChatPanelViewModel` | `verify-ui-perf` U4b |
| 父子预算：计数共享、上限独立 | `Middlewares.RunBudgetGuard` | `AgentDeepAuditTests`(20) |
| 会话导出剥派生状态 | `SessionStateTrimmer` | `verify-session-truth` |
| 425/429 分流（额度耗尽 vs 瞬时） | `Middlewares.ModelRetry` | `AgentRuntimeAuditBatch5Tests` |
| 对话纪律四段进提示词 | `Services.AgentDisciplinePolicy` | `verify-agent-discipline`(20) |
| 稳定块内容确定性（顺序即成本） | — | `StabilityOrderTests`(4) |

---

## 2. 值得借鉴（按 ROI 排序）

「症状」一列写的是**现在真的会发生什么**，不是理论风险。没有症状的项一律不进表。

| # | 借鉴项 | 出处 | 现在的症状 | 落点 | 代价 |
|---|---|---|---|---|---|
| 1 | 摘要落盘成事件 `compact/end` | pi / 事件溯源 | `CompactionMemoCache` 纯内存：**重启后第一次读到历史必然重跑一次摘要**（一次完整 LLM 调用），且崩溃重放不确定 | `AgentSessionLog` 加一种 kind；provider 首读时回灌 | 小 |
| 2 | 审批「请求」与「决定」都落日志 | MAF DevUI | 只有 `turn/request`；**用户当时看到的是哪个调用**无法复盘。DevUI 那句「决定方不许自带被决定的参数」靠进程内对象规避了伪造风险，但审计缺口仍在 | `AgentLogKind.Approval` + `AgentService` 两处审批循环 | 小 |
| 3 | 按账单计价 `effective_tokens` | TokenEconomizer | `TokenMeter` 只有三个 **token 数量**；缓存命中省了多少**钱**看不出来，`turn/request` 的 `cached/input/output` 字段记了但没折算层 | `Middlewares.TokenMeter` + 单价表 | 小~中 |
| 4 | 卡住检测：失败签名 + 停滞率 | TokenEconomizer `loopguard` | `ToolFailureBreaker` 只数「同一工具连续 3 次失败」。最贵的形态是**一直在改、同样的失败反复回来**——每个工具都只失败一次，计数永远到不了 3 | 新中间件（判据取合取） | 中 |
| 5 | 压缩换入时机「每用户轮一次」 | MAF `after_run_once_per_turn` / opencode | 压缩在读取侧，`AppendOnly` 分支**仍然把合并结果回锅跑整个管线**；一轮工具循环 N 次请求就 N 次 | `VectorChatHistoryProvider` 加相位闸门 | 小 |
| 6 | 队列是日志投影（durable inbox） | deepseek-harness | 待发送队列是内存 `List`，重启即丢。与「可重建状态不做唯一真源」自相矛盾 | `ChatPanelViewModel.MessageQueue` | 中 |
| 7 | 能力协商 `/meta` + trace 旁路 | MAF DevUI | 调试面板遇到不支持的能力只能让人对着空白猜；调试数据不该混进作为真源的事件流 | 调试面板 | 小 |
| 8 | effect sandwich（intent→effect→outcome） | pi durable | 现在只有「记账 + 别重放」，缺**安全重放**：外部效果可能已经发生，读回核实再决定 | `ToolEffectLedger` 扩展 | 中 |
| 9 | 工具定义只发增量 | dsh / pi | 每轮全量发 schema。`toolSchemaHash` 已能证明「没变」，只用来记账没用来省 | `Middlewares.ToolRouting` + 端点 | 中（依赖端点） |
| 10 | 窗口轮换 + 外部索引 | CL4R1T4S（GPT-6） | 摘要不可逆；长任务只有压缩一条路 | 大 | 大 |
| 11 | 审批前置轻量分类器 | CL4R1T4S ★7 | 每次高风险都弹窗打断 | 大 | 中 |

### 顺序为什么是 1→2→5→3

- **1、2、5 都是「确定性 / 可复盘」**，改动都在旁路或读取侧，失败只会退化成今天的行为，不可能引入新故障。
- **3 依赖 1 的产出面**：`compact/end` 落地后才有「压一次省了多少钱」的分子；先做 3 只能算清总量，说不清哪一步值得。
- **4 要新中间件**，且需要先有线上的「卡住」样本才能标定阈值——没有样本就调阈值＝把猜测写进代码。
- **6~11 的代价都在「改主链」或「依赖端点能力」**，不排在本轮。

---

## 3. 不该抄（报告已裁决，此处只留结论与理由）

| 不抄 | 理由 |
|---|---|
| 给只读工具做重试去重 | 读没有副作用，去重只增加状态和延迟 |
| 把 UI 刷新改成同步 | 拿响应性换正确性，而代次闸门已解决 |
| 给所有 provider 套统一抽象 | MAF 的路（36 个项目），抽象泄漏大于收益 |
| `/v1/conversations` CRUD + `store`/`previous_response_id` | 把状态搬出进程＝把 `AgentSessionLog` 降级成缓存 |
| 为每一层做插件化 | TE 的 sidecall 走到 985 行，维护成本超过它省下的钱 |
| 阈值自学习（learned envelope） | 冷启动需 ≥5 个"圆满结束"的 turn，我们样本不够；先手调再谈学习 |

---

## 4. 实施计划

四步，每步独立可上线、独立可回滚。共同纪律：**旁路失败一律吞掉，绝不影响主流程**（与 `RecordTool` / `RecordRequest` 同口径）。

### ① `compact/end`：摘要落盘

**改什么**

- `AgentLogKind.Compacted = "compact/end"`；`AgentTurnRecord` 加 `InputPrints` / `OutputSerialized` / `MsgBefore` / `MsgAfter`（全可空 ⇒ 既有行形态零变化）。
- `AgentSessionLog.RecordCompaction` / `ReadLastCompaction`。
- `CompactionMemoCache.Restore(sessionKey, prints, output)`。
- `VectorChatHistoryProvider`：每个 dbKey 首次读时回灌；管线**真正改变了输入**才落盘。

**判据**

- ★★★ **只记「跑过管线且结果与输入不同」的那一次**：实现里是 `DidChange(input, result)`——条数变了、或换了消息实例才算压过。一轮工具循环有 N 次请求，管线每次都跑，只有越过阈值那次真折叠；不判就会把事件日志刷成垃圾。
- ★★★ **回灌必须走与 `TryReuse` 完全相同的安全闸门**（同一份 `_prints`、同一份 `sessionKey`、尾部对齐），否则等于给"复用"开了一条绕过校验的后门。
- ★★ 事件里存**压缩结果的完整序列化**而不是"摘要文本 + 边界 id"：管线的四个策略（折叠/摘要/滑窗/截断）叠加后不是"替换一段前缀"能重放的，存结果才逐字节确定。

**验收**

- 同一会话：压一次 → 结束进程 → 重新读到同一份历史，摘要调用数 = 0。
- 换会话：不读别人的记录（`sessionKey` 不匹配即放弃）。
- 输入被头部削过：不复用，照旧全量压。

### ② 审批落日志

**改什么**

- `AgentLogKind.Approval = "approval"`；`AgentSessionLog.RecordApproval` / `ReadApprovals`。
- `AgentService.ResolveApproval` 前后各一条：`request`（级别 + 参数摘要 + callId）与 `allow|deny|prohibited`（理由 + 耗时）。

**判据**

- ★★★ **请求与决定分成两条**，不合成一条：DevUI 的原话是「store preserves the server-recorded request so the decision can be matched to the exact function call shown」——合成一条时，"决定"总是后写的，一旦决定记录本身出错，请求也一起丢了。
- ★★ **参数只存摘要（16 hex），不存原文**：审批参数常含路径、命令、有时是凭据；日志是给人反馈时整目录打包的，不装原文。
- ★★ 拒绝理由（`reason`）必须落：它是回给模型的唯一形态，事后复盘"模型当时为什么改道"只能靠它。

**验收**

- 一次批准 → `request` 一条 + `allow` 一条，`callId` 相同，`durationMs ≥ 0`。
- Prohibited 被拒 → `request(level=prohibited)` + `deny`，且**没有** `allow`。
- 用户 ESC 取消审批 → 仍有一条决定记录（`deny` + 理由「用户取消」），否则"这次调用消失了"。

### ⑤ 压缩相位闸门：每用户轮一次

**改什么**

- `AgentRequestLog` 暴露 `CurrentRunId`（它已经是 run 级 `AsyncLocal`，零 I/O）。
- `VectorChatHistoryProvider` 记 `_compactRunId`：**同一 run 内管线只跑一次**；后续 `Identical`/`AppendOnly` 直接把结果（含合并尾部）交出去。

**判据**

- ★★★ **不会撑爆窗口**：`TrimToBudget` 已经把输入裁到 `_charBudget` 以内，跳过语义压缩只影响"省多少"，不影响"装不装得下"。这是这一步敢做的前提。
- ★★ **闸门只认 runId，不认轮次计数**：`ModelRetry` 内部重试、同一次请求里二次读取都属于同一 run，天然复用。
- ★★ 新 run 第一次读必须允许全量压：否则上一轮攒下的工具回执永远拿不到摘要。

**验收**

- 一轮里 5 次模型请求：管线执行次数 = 1（现状 = 5）。
- 第二轮开始：管线执行次数回到 1，且摘要覆盖到上一轮新增的尾部。

### ③ 账单计价

**改什么**

- `Middlewares.ModelPricing`：按模型前缀匹配单价（¥/百万 token），未知模型回落默认表并标 `*`。
- `TokenUsageSummary.EstimatedCost` + `Format()` 追加 `[费用] ≈¥0.0123`；`AgentTurnRecord` 加 `costMicros`（微元，可空）让逐请求可对账。

**判据**

- ★★★ **不用 `cached_tokens` 折省钱**：2026-11-15 实测端点自报 `cached_tokens=13,824` 而官方账单缓存全 0、按全价计。照着自报字段算"省了多少"会得到一个与账单打架的数——比不算更糟。缓存仍如实记录，只是不参与计价。
- ★★ **钱用「微元」整数存**：`double` 累加 40 次请求会出现末位漂移，对账时说不清是计价错还是浮点错。
- ★★ 价格表是**会过期的数据**，不是逻辑：写在一处、带日期注释，未知模型宁可标 `*` 也不猜。

**验收**

- `deepseek-chat` 一次 10k 入 / 1k 出，`≈¥0.00xx` 与手算一致（容差 1 微元）。
- 未知模型：`Format()` 带 `*` 且不抛。
- 与 `TokenUsage/yyyyMMdd.log` 的 token 数交叉一致；不一致说明有一条路漏记。

---

## 5. 与报告的对应关系

| 报告 | 本文用到的部分 |
|---|---|
| `agent-event-sourcing-four-pillars` | §6 现状修正与最小补法（①的原始依据）、§7 验收清单 |
| `maf-devui-contract-vs-agentlog` | §7 该抄的三件事（②的原始依据）、§9 验收断言 |
| `agent-framework-agent-research` | §3.3 相位控制（⑤的原始依据） |
| `tokeneconomizer-agent-research` | §2.3 loop guard（④）、§5 token 经济学（③）、§8 |
| `agent-fusion-design` | §2 可继承清单、§3 三分类（哪些解、哪些必付代价、哪些不该解） |
| `agent-branch-rollback` | §5 最小实现、§6 现状（回退工具化的前置条件） |
| `CL4R1T4S-research` | §10 可落地借鉴（10~11 与「不该抄」依据） |
| `deepseek-harness-concurrency-inbox` | §9 借鉴点（⑥） |
| `pi-agent-research` / `oh-my-pi` / `opencode` / `ZCode` | 各仓「最值得借鉴的两点」 |

---

## 6. 待办（不在本轮）

- **回退工具化**（`RewindToMessage`）：树已就绪（`ReadPath`/`AdvanceToTip`/`ForkToNewSession`），但必须与 L2 内容自洽一起做——切在工具调用中间会留下永不返回的 `tool_call`，下轮必被 API 拒。单独做工具层＝制造新事故。
- **4 卡住检测**：等线上「卡住」样本再标定阈值。
- **6 队列投影**：要先决定"待发送消息是不是也算事件"（算，则与 `turn/*` 同一日志；不算，则另立投影文件）。
