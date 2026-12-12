# Agent 运行时修复后验证方案（真机走查用）

> 对应审计：[`agent-runtime-audit-2026-11-15.md`](./agent-runtime-audit-2026-11-15.md)（34 条，已全部修完）
> 日期：2026-11-15　代码状态：`Agent.dll` / `Core.dll` / `Shared.dll` 三个程序集有改动
> 用途：**逐项勾选**的真机走查清单。每条都能落到「看哪个文件 / grep 什么关键词 / 期望什么数字」。

---

## 0. 怎么用这份文档

三档，按顺序走：

| 档 | 内容 | 需要什么 | 耗时 | 不通过怎么办 |
|---|---|---|---|---|
| **A 档** | 离线门禁（单测 + 11 套契约） | 只要编译能过 | 5 分钟 | **不上真机**，先把红的修掉 |
| **B 档** | 14 个真机场景，覆盖 34 条 + U1 + D2 | 一个能跑的工作区 + 可用模型端点 | 50~70 分钟 | 按下表「失败判据」取证 |
| **C 档** | 6 个故障注入（网关 5xx、砍进程、超长输出…） | 需要能改网关 / 有沙箱 | 30 分钟 | 可选，但 C7 / T4 只有这里能真验 |

每条用例给四样东西：**目标条目 → 步骤 → 期望观察 → 失败判据**。
勾选框 `- [ ]` 直接在上面打勾；失败的记下小节号，第 7 节的落点表能直接定位到文件。

> ★ 一条硬规矩：**B 档之前先跑 A 档**。这一批改动里有 12 条是「静默失效」型（不报错、只是行为变了），
> 单测就是它们的唯一低成本看门人。A 档不绿就上真机，等于拿 40 分钟换一个假结论。

---

## 1. 前置（一次性，10 分钟）

### 1.1 编译（严格按项目路径，禁止 `-p:OutputPath=C:/temp/...`）

```bash
# 只编 Agent（产物落项目 bin，约 15s）
dotnet build src/Agent/Agent.csproj -m:1 --no-restore

# 测试程序集（约 25~90s；不整包 build、不带 --no-dependencies 首次）
dotnet build Tests/StudioTest/Test.csproj -m:1 --no-restore
```

判据：`Agent` **0 警告 0 错误**；`Test` 0 错误（23 条 xUnit 分析器警告是既有的，不算红线）。
★ 磁盘只剩 26G，**不要**用临时 `OutputPath`（playwright 裁剪会一次吃掉 1.3G，`MSB3231`）。

### 1.2 部署

本轮改动落在**四个程序集**（不再只动 Agent）：

| 程序集 | 主要承载条目 |
|---|---|
| `Agent.dll` | L1~L8 / C1~C7 / H1~H4 / T1~T8 / K1~K5 / P1~P3 的绝大部分 |
| `Core.dll` | `AgentRunOutcome`（L2）、`AiModelLimits`（C4 / C6） |
| `Shared.dll` | `AgentSessionLog.PurgeArtifacts`（H4） |
| `ChatModule.dll` | **U1**（流式刷新的代次闸门，`ChatPanelViewModel.SendStreamingAsync`） |

部署方式：`cp` 这三个 DLL 到产品运行目录的 `bin`（**别整包 build**——产品进程锁着 `bin`，会连带 playwright 裁剪一起失败）。
★ 部署后确认产品 bin 里的 `Agent.dll` 时间戳是本轮的；历史上出现过「编译成功但忘了 cp，真机跑的还是旧逻辑」。
★ **C5 的表结构升级是本轮新增的**（`Services/ChatHistorySchema.cs`）：必须真的换掉 `Agent.dll`，
  只重启进程不会补列。升级成功的标志是首次启动日志里那条 `[AgentHistory] 历史表结构已就地升级：补列 Seq`。
★ 若产品正被 VS 占用导致 `cp` 失败：先关掉调试进程再复制；**不要**为此整包 build（会撞 `MSB3021` 重试循环）。
★ 只编测试程序集时用 `dotnet build Tests/StudioTest/Test.csproj -m:1 --no-restore --no-dependencies`
  （整包会去写 `src/TestStudio/bin`，那里被运行中的产品锁着）。

### 1.3 日志与状态文件位置（下面每条判据都要用到）

全部以 `<bin>` = 产品运行目录为根：

| 路径 | 内容 | 关键关键词 |
|---|---|---|
| `<bin>/TestStudio/logs/TokenUsage/<yyyyMMdd>.log` | 每次模型调用的明细 | `[Streaming][Chat]` / `[Compaction]` / `[构成]` / `[Token]` / `[缓存]` / `[缓存未命中]` |
| `<bin>/TestStudio/logs/ToolCallLogs/<yyyyMMdd>.log` | 每次工具调用（JSON 行） | `run-budget: skipped` / `[不重试]` |
| `<bin>/TestStudio/logs/toolout/` | 工具超长输出的落盘文件 | 文件名见 `read_file` locator |
| `<bin>/TestStudio/logs/run-budget.txt` | **可选手写**：预算覆盖 | `iterations=3` / `tools=20` / `identical=3` / `minutes=5` |
| `<bin>/TestStudio/logs/agents-md.txt` | **可选手写**：AGENTS.md 开关 | `off` / `budget=6000` / `depth=1` |
| `<bin>/TestStudio/logs/sessions/<sid>.messages.jsonl` | 每条消息正文（**判"UI 少显示"还是"真截断"的唯一真源**） | `role` / `text` / `at` |
| `<bin>/TestStudio/Sessions/sessions_index.json` | 会话索引（含 `SessionStateJson`） | 看单条 `SessionStateJson` 的字节数 |
| `<bin>/TestStudio/chat_history.db` | 对话历史（SQLite） | `ChatHistory` 表 |
| `<bin>/TestStudio/autotest-memory.json` | 测试偏好记忆 | `ExtractAttempts` |
| `<工作区>/Prompts/prompt_role.txt` | 角色 SOP（**可手改**） | B12 用 |
| 界面「日志」面板 | `LogService` 的结构化日志 | `[PromptService]` / `[工具重名]` / `[UnitTestMemory]` / `[CacheChurn]` |

### 1.4 A 档：离线门禁（必须全绿）

```bash
# ① 34 条 + 二次~四次深挖 D1~D11 的单测（422 项）
Tests/StudioTest/bin/Debug/net10.0-windows10.0.19041.0/Test.exe \
  -class "StudioTest.AgentDeepAuditTests" -class "StudioTest.CompactionMemoTests" \
  -class "StudioTest.SubAgentHostRegistryTests" -class "StudioTest.SubAgentRoutePolicyTests" \
  -class "StudioTest.ChatHistorySchemaTests" -class "StudioTest.ChatHistorySchemaSqliteVecTests" \
  -class "StudioTest.UiPerfTests" -class "StudioTest.WorkflowHintsRoutingTests" \
  -class "StudioTest.ToolRoutingTests" -class "StudioTest.ToolRoutingMonotonicTests" \
  -class "StudioTest.IntentLexiconTests" \
  -class "StudioTest.AgentRuntimeAuditBatch2Tests" -class "StudioTest.AgentRuntimeAuditBatch3Tests" \
  -class "StudioTest.AgentRuntimeAuditBatch4Tests" -class "StudioTest.AgentRuntimeAuditBatch5Tests" \
  -class "StudioTest.AgentRuntimeAuditBatch6Tests" -class "StudioTest.AgentRuntimeAuditBatch7Tests" \
  -class "StudioTest.AgentRuntimeAuditRegressionTests" -class "StudioTest.HistoryTrimPairingTests" \
  -class "StudioTest.ContextProviderOrderTests" -class "StudioTest.ToolGapPolicyTests" \
  -class "StudioTest.ReadOnlyCallCacheTests" -class "StudioTest.RunBudgetGuardTests" \
  -class "StudioTest.AgentContextBudgetTests" -class "StudioTest.TokenUsageSummaryTests" \
  -class "StudioTest.ProjectInstructionsTests" -class "StudioTest.AgentRunOutcomeTests" \
  -class "StudioTest.ContinuationPolicyTests" -class "StudioTest.ChatModeCatalogTests" \
  -class "StudioTest.AgentApprovalChannelTests" -class "StudioTest.ToolCallPairGuardTests" \
  -class "StudioTest.ContextBudgetMeterTests" -class "StudioTest.ContextStatusTests" \
  -class "StudioTest.SubAgentToolGrantTests" -class "StudioTest.SubAgentRoutePolicyTests" \
  -class "StudioTest.UnobservedTaskPolicyTests" -class "StudioTest.ToolErrorTests" \
  -class "StudioTest.ToolResultPrunerTests" -class "StudioTest.AgentSessionLogTests" \
  -class "StudioTest.AgentMessageLogTests" -class "StudioTest.SteerLoopTests"

# ② 11 套契约（Agent / ChatModule 侧总入口）
bash src/ChatModule/tools/verify-all.sh
```

**期望输出（本轮实测值，作为基线）**：

```
Test  Total: 422, Errors: 0, Failed: 0, Skipped: 0, Not Run: 0
套件：通过 11 / 失败 0 / 跳过 0
```

各套件基线：`verify-a2a 20/0`｜`verify-tool-approval 72/0`｜`verify-ui-perf **14/0**`｜`verify-chat-image 38/0`｜
`verify-paste-image 7/0`｜`verify-mode-switch 15/0`｜`verify-tool-gap 18/0`｜`verify-context-status 28/0`｜
`verify-tool-routing-coverage 21/0`｜`verify-subagent` / `verify-working-memory` 退出码 0。

> ★ 契约套件不在总入口里 = 没写。改任何一条断言前先看它在不在 `verify-all.sh` 的 `CORE` 数组里。

---

## 2. B 档：真机场景

### 场景 B1　启动与装配（T8 / T5 / C2 / K1）

**目标**

- **T8**：装配期同名工具不再等到第一次对话才炸，且会打 `[工具重名]` 日志。
- **T5**：UI 白名单大小写不敏感，工具不会静默消失。
- **C2**：`OnDemandContextProvider` 顶部已写死「AIContextProvider 看不到历史」这条前提。
- **K1**：第一个「稳定块」里的 SOP 段落已挪到链尾，`[缓存未命中]` 频次应下降。

**前置**：新会话、模型端点可用、日志面板可看。

**步骤**

1. 启动 WorkBuddy，等新会话就绪。
2. 看界面日志，grep `[工具重名]`。
3. 发一句「你好，简单介绍下你能做什么」，记下 `TokenUsage` 里这条的 `[构成] tools=N个/M字`。
4. 打开工具设置，把某个工具名在白名单里改成**另一种大小写**（如 `run_shell` → `Run_Shell`），保存，重开一个会话再发同一句话。
5. 对比两次的 `tools=N个`。

**期望观察**

- [ ] 日志里**没有** `[工具重名]`（当前工具集恰好不重名；出现即说明有两个来源撞名，日志会点名保留谁）。T8
- [ ] 改大小写前后 `tools=N个` **相同**。T5
- [ ] 两次请求的 `[缓存]` 行里，第二次应显示命中（或 `[缓存未命中]` 告警频次明显低于修复前）。K1

**失败判据**：`tools=` 数字变小 ⇒ 白名单 `Contains` 又变回大小写敏感（T5 回退）；出现 `[工具重名]` ⇒ 真有同名工具，把日志里点出的两个来源记下来（T8 生效但需要改名）。

---

### 场景 B2　普通问答（反面验证 L2 / C4 / H3）

**目标**：没跑工具的空回复**不该**报「没有输出结论」；`[构成]` 行要带 token 估算；UI 与模型历史口径一致（都 60 条）。

**步骤**

1. 新会话发「你好」。
2. 看 `TokenUsage` 里这条的 `[构成]` 行。
3. 打开一个历史很长的会话（>60 条），滚到最早能看到的一条，问模型「我们最早聊的第一句是什么」。

**期望观察**

- [ ] 回复正常，**没有**「本轮执行了工具，但没有输出结论」提示条（L2 只对「跑过工具 + 正文为空」触发）。L2 反面
- [ ] `[构成]` 行形如 `instr=8字(≈5tok) | tools=0个/0字 | msgs=N条/...`，**带 `≈Ntok`**。C4
- [ ] 长会话里模型能引用的最早内容，与 UI 显示的最早内容在同一位置（都是 60 条口径，不再是 UI 50 / 模型 60）。H3

**失败判据**：`[构成]` 没有 `≈Ntok` ⇒ C4 的估算没生效；UI 比模型少一截 ⇒ H3 的两个口径又分叉了。

---

### 场景 B3　长工具任务（本轮改动的主战场：C1 / C3 / H2 / K5 / T3 / L8 / T1 / T7 / K4）

**前置**：先做一次 `logs/run-budget.txt`（可留空先不建），本场景要跑 **≥10 轮工具调用**的任务。
建议指令：「把工作区里 X 目录下的所有文件列一遍，逐个读第一行，最后汇总成一张表」。

**步骤**

1. 起一个**新会话**，跑上面这条长任务，让它跑完（或至少 10 轮工具轮）。
2. 任务中/后，`grep "\[Compaction\]" logs/TokenUsage/<date>.log | wc -l`。
3. 看这一次任务里 `[Streaming][Chat]` 行的 `[Token] In:` 是否逐次接近（压缩重复的迹象）。
4. 任务结束后看 `Sessions/sessions_index.json`，把该会话的 `SessionStateJson` 长度量出来。
5. 任务中拖动窗口 / 连续追问，感受 UI 是否卡顿。
6. 让某个工具输出 >8000 字符（如让模型 `run_shell` 打印一个 1 万行的日志），然后按回执里的 `read_file(category="Logs", path="...")` 让模型读回来。
7. 让模型写一个文件（`write_file`），紧接着让它读同一文件。
8. `grep "\[Token\]" logs/TokenUsage/<date>.log` 看 In 数值是否对得上账单。

**期望观察**

- [ ] `[Compaction]` **不是「每轮一条」**：正常 0 条（没越过阈值）或 1 条/任务。C1
- [ ] 越过阈值的长任务里，日志出现 `[压缩复用] 历史仅追加（N 条）…跳过重复摘要`（一个会话一条）。D6
- [ ] `SessionStateJson` 长度**不再约等于整段会话正文量**（剥离了 `messagegroups`），长会话后 `sessions_index.json` 增长变缓。C3
- [ ] 长会话里连续追问**不卡**（每轮不再整份反序列化 10 次）；`MirrorResyncEvery=16` 意味着最多每 16 次读自愈一次回源。H2
- [ ] 历史削点落在**用户轮开头**（模型的回答看上去仍在"回答某个问题"，不是从半截工具回执开始）。K5
- [ ] 模型能真的按 locator 读回超长输出（回执里是 `read_file(category="Logs", path="...")` 形式，且**能读到内容**）。T3
- [ ] 写完文件立刻读，读到的是**新内容**（T7 的 `MayInvalidateCache` 默认清缓存）。T7
- [ ] GLM 端点下任务能正常调工具（不是"只会说话不干活"）。T1

**失败判据**

- `[Compaction]` 出现「每轮一条」且 In 相近 ⇒ C1 又回到「索引全量重建」。
- `read_file` 回「无法解析目录分类 [toolout]」⇒ T3 的 locator 反向回退了。
- 写完读旧内容 ⇒ 缓存失效名单漏了该工具（T7）。
- 模型只输出文本、不调工具 ⇒ T1 的 GLM 清洗又把 `FunctionCallContent` 压平了。

---

### 场景 B4　新会话偏好提取（K3）

**目标**：`autotest-memory.json` 里的 `ExtractAttempts` 是**全局**计数，不该再把「新会话」也锁死。

**前置**：`<bin>/TestStudio/autotest-memory.json` 存在，且 `ExtractAttempts ≥ 2`（如果不足，先随便聊两轮让它涨到 2）。

**步骤**

1. 记录当前 `autotest-memory.json` 的 `ExtractAttempts` 值与文件里**没有** `SessionExtractAttempts` 字段。
2. **新开一个会话**，说一句明确带偏好的话：「这个项目用 pytest + Python，断言用原生 assert」。
3. 看日志面板有没有 `[UnitTestMemory]` 的「本次会话不再追加提取调用」。
4. 再检查 `autotest-memory.json`。

**期望观察**

- [ ] 新会话**会发生一次提取**（日志里不再出现本会话已试满的提示；或偏好真的被填进记忆）。K3
- [ ] `autotest-memory.json` 里**始终没有** `SessionExtractAttempts` 字段（会话级计数不落盘）。K3
- [ ] `ExtractAttempts` 仍然会涨（全局防呆上限 50 还在）。K3

**失败判据**：新会话第一句话就提示「已尝试 2 次」⇒ 会话级判据又读成了全局字段；`autotest-memory.json` 里出现 `SessionExtractAttempts` ⇒ JSON 特性丢了，K3 原地复现。

---

### 场景 B5　老会话继续聊（C5 / H1）

**目标**：修 C5 之前写进库的老记录（`Seq=0`）+ 新记录（`Seq` 大值）混读时，工具配对不能断。

**步骤**

1. 挑一个**今天之前**创建、且跑过多轮工具调用的会话，继续问一句需要工具的话（如「再看看刚才那个目录」）。
2. 观察：本轮请求是否 400 / 模型是否抱怨「工具调用对不上」。
3. 看 `ToolCallLogs` 本次有没有 `ToolCallPairGuard` 的删除动作。

**期望观察**

- [ ] 老会话继续聊**请求正常、无 400**（`invalid tool_call_id` 不再出现）。C5
- [ ] **没有** `Call to vector store failed.` / `no such column: "Seq"`（老库缺列已被就地补上）。C5
- [ ] 启动日志里能看到 `[AgentHistory] 历史表结构已就地升级：补列 Seq（老数据保留，Seq=0 表示只按时间排序）`
      —— 只在**第一次**升级时出现，之后不再出现。C5
- [ ] 模型不会凭空少一段事实（比如「我调用过这个工具吗」）。C5
- [ ] 若开了 RAG：问同一个问题两次，`chat_history.db` 里**不应**出现两段相同的文档片段。H1

**失败判据**：仍报 `no such column: "Seq"` ⇒ `Agent.dll` 没换成新的（这次多了一个 `ChatHistorySchema.cs`，
必须重新复制 DLL，光重启进程不够），或迁移被别处锁库挡住（日志会有 `[AgentHistory] 历史表结构自检失败`）；
400 / 配对闸门删掉一对 ⇒ 排序又退回只按 `Timestamp`；`chat_history.db` 里出现文档段落 ⇒ 存储过滤（H1）失效。

---

### 场景 B6　子 Agent 委派（L1 / L5 / K2 / L6 / T6）

**目标**：`maxTurns` 真拦人、父子共享预算与用量、二次委派进度回调、改 md 正文即生效。

**前置**：有一个带 frontmatter `maxTurns` 的子 Agent 定义（3~12 步），且主 Agent 挂得上委派。

**步骤**

1. 让主 Agent 派一个**明显需要超步数**的任务（例如「逐个检查 20 个文件」），子 Agent 定义里 `maxTurns: 3`。
2. 看日志是否有 `[run-budget]`（轮次上限）与 `[预算拦截]`。
3. 看本次 run 结束时的用量汇总（UI 的那一条 `[Token] 入/出`）。
4. **同一个子 Agent 连续派两次**，第二次看任务快照里的进度是否**逐步前进**（而不是停在 0）。
5. 打开该子 Agent 的 `.md`，**只改正文**（职责/纪律/交付格式，不动 frontmatter 的 key），保存，再派一次同样的活。

**期望观察**

- [ ] `maxTurns: 3` 的子 Agent 在**第 3 轮**被拦，日志出现 `[run-budget] 本轮工具循环已达 3 轮上限`。L1 / L8
- [ ] `[预算拦截]` 的计数记到**父这一次请求**的账上（父侧计数会涨，不再是各算各的）。L5
- [ ] 父的用量汇总**包含**子 Agent 消耗（子不再是隐性成本）。K2
- [ ] 第二次委派时进度回调**有更新**（`_reportedSteps` 已随 run 重置）。L6
- [ ] 改正文后**不用重启**，新行为生效（缓存键含 instructions 正文哈希）。T6

**失败判据**：子 Agent 跑过 3 轮还没停 ⇒ L1 的硬闸没接上（只写了提示词）；进度条停住不动 ⇒ L6 的实例态没清；改正文无效 ⇒ T6 的 `BodyHash` 没进 `CacheKey`。

---

### 场景 B7　审批往返（L7 / T2a）

**目标**：等用户点审批时**不再**误报「模型 N 秒没有输出」；审批轮的工具调用**不被**当成悬空删掉。

**前置**：开启工具审批，选一个会弹窗的工具。

**步骤**

1. 让模型调那个需要审批的工具，**弹窗出现后故意等 40 秒**再点「允许」。
2. 观察这 40 秒内有没有 stall 提示。
3. 点允许后看模型是否知道「批准了哪个工具」并正确继续。
4. 再测一次：弹窗出现后点「拒绝」。

**期望观察**

- [ ] 等待期间**没有**「模型已 N 秒没有输出，可能是服务端较慢」。L7
- [ ] 允许后模型直接执行**那一个**工具（不是问「你批准了哪个」）。T2a
- [ ] 拒绝后模型知道被拒、给出替代方案（不是重新调一次同一个工具）。

**失败判据**：等待 30 秒后出 stall 提示 ⇒ `_approvalPending` 标记没生效；模型"忘记"批准的是谁 ⇒ 审批轮又被配对闸门删了（T2a）。

---

### 场景 B8　取消（L3）

**目标**：点停止后**不再**往历史里写一条伪造的「已取消。」

**步骤**

1. 发一个会长回答的问题，2 秒后点「停止」。
2. 看气泡里出现了什么。
3. 重开该会话（或切走再切回），看历史里有没有一条内容恰好是「已取消。」的 assistant 消息。
4. 接着问一句，看模型是否把「已取消。」当成自己说过的话。

**期望观察**

- [ ] 气泡里只有**提示条 / 结束态**，没有正文「已取消。」。L3
- [ ] `chat_history.db` 里**没有** assistant 内容为「已取消。」的记录。L3
- [ ] 下一轮模型不会提「我刚才说已取消」。

**失败判据**：历史里出现「已取消。」⇒ `ChatClientMiddleware` 的伪造 response 又回来了（L3 回退）。

---

### 场景 B9　缺工具 / 禁用工具（P1 / P2）

**目标**：SOP 里被禁用的工具**变成占位文本**，不是整行消失；`AgentFactory` 里的死代码已删。

**前置**：在工具设置里**关掉**一个 SOP 会点名的核心工具（如 `GenerateTestPlan`）。

**步骤**

1. 切到会用到它的模式（如测试模式的生成链）。
2. 让模型做那件事（例如「帮我生成一份测试计划」）。
3. 看模型的回答：它应该明确说「这一步现在做不了 / 该功能已关闭」，而不是自己编一个替代流程。
4. 事后把该模式的 SOP 全文导出来（或将 `PromptContextProvider` 的 `Instructions` 打到日志），看被禁用的那一步。

**期望观察**

- [ ] SOP 里那一步变成 `（已禁用，此步跳过）`，**行还在、步骤序号连续**。P1
- [ ] 模型不会"自己编第 2 步"（不会假装调用一个不存在的工具）。P1
- [ ] `AgentFactory.cs` 里搜不到 `CleanupInstructions` / `ContainsDisabledCoreTool`（只剩一段"这里曾经有什么"的注释）。P2

**失败判据**：SOP 变成 `1 → 3 → 4` 断号 ⇒ P1 又退回删行；模型硬凑流程 ⇒ 占位文本没写进提示词。

---

### 场景 B10　删除会话（H4）

**目标**：删掉会话后，磁盘上那几份残留文件要一起消失。

**步骤**

1. 选一个跑过工具、带 goal / 工作记忆的会话，记下它的 `sessionDbKey` / `sessionId`（`sessions_index.json` 里）。
2. 在 UI 里删除该会话。
3. 到 `<bin>/TestStudio/` 下按 id 找这几个文件。

**期望观察**

- [ ] `<sid>.jsonl`、`<sid>.messages.jsonl` 已删除。H4
- [ ] `goals/<sid>.json` 已删除。H4
- [ ] `memory/<sid>.md` 已删除。H4
- [ ] 日志里有一条「已清理会话残留」类记录（便于确认走的是新逻辑）。H4
- [ ] **不相关会话的文件一个都没少**（`PurgeArtifacts` 只按 id 精确删）。

**失败判据**：文件还在 ⇒ `PurgeArtifacts` 没被调到（`FindSessionIdByDbKey` 解析失败也会这样，日志里会有 warn）。

---

### 场景 B11　开 RAG 问答（H1）

**目标**：检索到的文档段落**不进**聊天历史。

**步骤**

1. 开启 RAG（知识库里有文档），问一个**必须靠文档回答**的问题。
2. 看回答是否正确（说明检索正常工作）。
3. 再问一次**同一个问题**。
4. 打开该会话的 UI 历史，并查 `chat_history.db` 的 `ChatHistory` 表。

**期望观察**

- [ ] 回答正常引用文档（检索链路没被误伤）。H1
- [ ] UI 历史里**看不到**文档段落被当成"用户说过的话"。H1
- [ ] `chat_history.db` 里没有重复的文档片段（问两次不等于存两份）。H1

**失败判据**：历史里出现大段文档 ⇒ 存储过滤（只排 `AIContextProvider` 源）失效。

---

### 场景 B12　提示词热改（P3）

**目标**：直接改 `prompt_role.txt`（不经 UI）保存后，**不重启**即生效。

**步骤**

1. 找到 `<工作区>/Prompts/prompt_role.txt`（或该工作区实际路径，见 1.3）。
2. 在文件**末尾**加一行：`〔热改标记 BB12〕`，保存。
3. **不重启**，在**同一个会话**里发一句：「把我当前的系统提示词里最后一行原样复述给我」。
4. 再看日志面板。

**期望观察**

- [ ] 模型能复述出 `〔热改标记 BB12〕`（说明重读了文件）。P3
- [ ] 日志出现 `[PromptService] [role] 提示词文件已被外部修改，已重新加载`（`alert` 级）。P3
- [ ] 从「提示词」界面里改（`UpdatePrompt`）仍然生效，且**不会**多打一条"外部修改"日志（自己写的版本会更新指纹）。P3

**失败判据**：模型复述不出、且没有那条日志 ⇒ `GetPrompt` 又只在「文件不存在」时重读。

---

### 场景 B13　长回复的尾部完整性（U1，2026-11-15 晚真机）

**目标**：**气泡里显示的正文 = 库里存的正文**。这条专门验「回复停在半句、其实模型说完了」——
真机出现过一次：气泡停在「…或者，如果没有现成文档，你想要」，而 `messages.jsonl` 里那条
`assistant` 是完整的 349 字、结尾是个「？」。

**前置**：无。这个 bug 与模型/端点无关，只与「流式刷新和收尾谁先落地」有关。

**步骤**

1. 发一个**会输出 300 字以上、且结尾是问句**的指令，例如：
   「用 5 条要点说明你会怎么给一个 PLC 控制柜做验收，最后再问我一个问题」。
2. 等流式结束（气泡不再变化、`IsTyping` 三点动画消失），**不要**滚动或切会话。
3. 看气泡最后一句是否完整（应该是一个完整的问句，以「？」结尾）。
4. 对照真源：打开 `logs/sessions/<sid>.messages.jsonl`，看最后一条 `role=assistant` 的 `text`
   末尾**是否与气泡末尾逐字一致**（把两边最后 30 字对齐比）。
5. 直接复制气泡全文，粘到记事本里看尾部有没有丢。

**期望观察**

- [ ] 气泡末尾 == 库里 `text` 末尾（**逐字一致**，包括最后那个「？」）。U1
- [ ] 不需要切会话 / 滚动 / 再发一条消息「把它补全」就正常。U1
- [ ] 连发 3~5 次同类指令都稳定（旧 bug 的触发条件是「收尾时队列里还有未执行的 Background 刷新」，
      所以是**概率性**的，单次通过不算数）。U1

**失败判据**：气泡比库里的 `text` 短一截（尤其短 20~100 字、正好停在某句中间）
⇒ 代次闸门被绕过（`verify-ui-perf` U4b 会先红）；若**库里的 `text` 本身就短**，
那就不是 U1，而是真的被 `max_tokens` 截断（看 `TokenUsage` 的 `Out` 是否贴着配置上限，
并按 L2 的提示条判读）。

**取证**：出现时把 `<sid>.messages.jsonl` 那条记录的 `len` 与气泡实际字数一起记下来——
两者不相等就是 U1，相等就是模型真截断。

---

### 场景 B14　同一个子 Agent 连派两次（D2，二次深挖）

**目标**：第二件活**不能**带着第一件的记忆。实例是缓存复用的（省重建成本），所以这条只能真机验。

**前置**：有一个子 Agent 定义（如 `test-writer`），主 Agent 能派活。

**步骤**

1. 派第一件活：让它做一件**会被记住**的事，例如「读一下 TestPlans 目录下最新的方案，记住文件名」。
2. 等它结束（`CheckSubAgent` 显示 Succeeded）。
3. **立刻派第二件完全无关的活**：例如「统计 TestCases 目录有多少个文件」。
4. 看第二件的输出里有没有出现第一件的事实（文件名 / 目录内容 / 上一轮的任务描述）。
5. 看两次委派的 token 汇总（入 token 是否相近，而不是第二次明显更大）。

**期望观察**

- [ ] 第二件活的回答里**没有**第一件的痕迹（不提那个文件名、不提上一轮任务）。D2
- [ ] 两次委派的 `入 token` 量级相近（第二件不会因为背着 60 条历史而明显更贵）。D2
- [ ] 日志里能看到每次委派前清掉旧会话的痕迹（`已删除会话历史 <dbKey>（N 行）`）。D2/D10
- [ ] 让子 Agent 再往下派一件活（孙层），然后**在父侧** `CheckSubAgent` 能查到它、
      `CancelSubAgent` 能取消它 —— 登记表是进程级的，不再按 host 分裂。D9
- [ ] **同步委派**（RunSubAgent）进行中也能被 `CancelSubAgent` 停掉，不再是
      「没有可用的取消句柄」。D11
- [ ] 派出后立刻点停止/取消：任务快照**不会**永远停在"运行中"（会正常标成已取消）。D11

**失败判据**：第二件活主动提到上一件的内容 ⇒ 会话没重置（回到 D2 之前的行为）；
第二件的入 token 明显更大且历史长度递增 ⇒ 同上；
孙层任务在父侧查不到 / 同步委派取消不掉 ⇒ 登记表又退回按实例分裂。

---

## 3. C 档：故障注入（可选，但 C7 / T4 只有这里能真验）

### C1　网关返 502（C7 放大倍数）

**目标**：摘要失败**不再**放大成 4~16 次全量摘要调用。

**步骤**

1. 让历史越过摘要阈值（跑长任务到 `[Compaction]` 出现为止）。
2. 在**压缩触发的那一轮**，让网关对**摘要请求**返 502（或用代理把 `/chat/completions` 间歇性 502）。
3. 数这一次任务里的 `[Compaction]` 条数。
4. 观察本轮对话是否**正常完成**（只是没摘要）。

**期望观察**

- [ ] `[Compaction]` 条数 **≤ 4**（最坏 16 的旧行为已消除）。C7
- [ ] 本轮**没有**因为摘要失败而整轮报错（降级为「本轮不压缩、原样放行」）。C7
- [ ] 日志有一条 warn（异常类型 + 当时消息条数），不是静默吞掉。C7

### C2　网关返 400 / 内容审核（C7 整轮死）

**步骤**：压缩那一轮让摘要请求返 **400（`Retryable=false`）**。

**期望观察**

- [ ] 本轮**照样完成**（旧行为是 `AgentResponse` 直接失败、整轮死）。C7
- [ ] 用户能看到主回答，只是这一轮没摘要。

### C3　沙箱里砍掉工具进程（T4）

**目标**：非幂等工具超时**不自动重跑**。

**步骤**

1. 让模型执行一个**写文件**的工具调用（或 `run_shell` 里写文件）。
2. 在它执行期间，从任务管理器 / 沙箱里**砍掉该进程树**。
3. 看 `ToolCallLogs` 与磁盘文件。

**期望观察**

- [ ] 同一 `CallId` **只执行一次**（不重跑）。T4
- [ ] 日志里有一行 `[不重试]`（否则排障看不出差别）。T4
- [ ] 模型收到 `TOOL_OUTCOME_UNKNOWN` 类措辞，知道"结果未知"，而不是重跑一遍。T4

### C4　预算调小（L8 / L1 / L2 合流）

**步骤**

1. 写 `logs/run-budget.txt`：`iterations=3`、`tools=5`。
2. 新会话，让它做一个需要 5 轮以上工具的任务。

**期望观察**

- [ ] 第 3 轮出现 `[run-budget] 本轮工具循环已达 3 轮上限`（不再"永不触发"）。L8
- [ ] 工具调用被拦后，气泡出现 **「本轮执行了工具，但没有输出结论」+「继续生成」** 按钮，而不是空白气泡 + 已完成。L2
- [ ] 点「继续生成」能接着跑（结局可续）。L2

### C5　超长工具输出（T3 真机）

**步骤**：让模型 `run_shell` 打印一个 >8000 字符的输出 → 触发剪枝 → 按回执里的 locator 让它读回来。

**期望观察**

- [ ] 回执里给的是 `read_file(category="Logs", path="...")` 形态。T3
- [ ] 模型**能读到**内容（不再是"无法解析目录分类"）。T3
- [ ] 尝试 `path="../../x"` 这类穿越路径会被拒绝（有根目录前缀校验）。

### C6　压缩后配对（T2b）

**步骤**：让历史既触发压缩、又有工具调用轮，检查发往端点的消息。

**期望观察**

- [ ] 不出现 400 `invalid tool_call_id`（压缩产物也过了配对闸门）。T2b
- [ ] 审批轮的工具调用在压缩后仍在（不被当悬空删）。

---

## 4. 34 条 → 验证位置（不漏项对照）

| # | 条目 | 一级（A 档） | 二级（真机） |
|---|---|---|---|
| L1 | `maxTurns` 硬闸 | `RunBudgetGuardTests` + Batch4 | B6 / C4 |
| L2 | 「没有终答」结局 | `AgentRunOutcomeTests` + Batch2 | B2（反面）/ C4 |
| L3 | 取消语义统一 | `verify-tool-approval 72/0` | B8 |
| L4 | `roundToolCalls` 口径 | Batch4 | B3（第 5 轮截断后仍能续写） |
| L5 | 父子共享预算 | Batch3 + `RunBudgetGuardTests` | B6 |
| L6 | 流式路径清实例态 | Batch4 | B6（二次委派进度） |
| L7 | 审批与 stall 不互伤 | Batch4（静态） | B7 |
| L8 | 轮次判据可达 | `RunBudgetGuardTests` | C4 |
| C1 | 压缩索引不再重建 | Batch3（6 条） | B3 / C1 |
| C2 | Provider 看不到历史 | Batch6（注释钉死） | —（框架语义，无需真机） |
| C3 | 会话头剥离索引 | Batch3（8 条） | B3 / B10 |
| C4 | 预算按 token 估算 | Batch6 + `ContextBudgetMeterTests` | B3（`[构成]` 带 `≈Ntok`） |
| C5 | 历史按 `Seq` 排序 + 表结构就地升级 | `ChatHistorySchemaTests` 8 + `ChatHistorySchemaSqliteVecTests` 2（真 toolkit 复现崩溃→迁移后可读） | B5 |
| C6 | 压缩阈值单位警告 | Batch6 | —（读注释即可） |
| C7 | 摘要失败降级 | Batch3（`SafeCompactAsync`） | C1 / C2 |
| H1 | RAG 不落库 | `AgentRuntimeAuditRegressionTests` | B5 / B11 |
| H2 | 历史镜像 | Batch6（3 条） | B3（长会话不卡） |
| H3 | UI/模型同 60 条 | Batch6 | B2 |
| H4 | 删会话清残留 | Batch6 + `AgentSessionLogTests` | B10 |
| T1 | GLM 保住 `tool_calls` | `AgentRuntimeAuditRegressionTests` | B3（GLM 端点干活） |
| T2a | 审批轮不误删 | `ToolCallPairGuardTests` + `verify-tool-approval` | B7 |
| T2b | 压缩在闸门外层 | `ToolCallPairGuardTests` | C6 |
| T3 | locator 可读 | `ToolResultPrunerTests` | B3 / C5 |
| T4 | 非幂等不重试 | Batch2 | C3 |
| T5 | 白名单大小写 | Batch5 | B1 |
| T6 | 子 Agent 缓存键含正文 | Batch5 | B6 |
| T7 | 缓存失效 fail-closed | Batch5 + `ReadOnlyCallCacheTests` | B3（写完读新内容） |
| T8 | 同名工具断言 | Batch5 | B1 |
| K1 | 易变段挪链尾 | `ContextProviderOrderTests` | B1 / B3（`[缓存未命中]`） |
| K2 | 子用量进父汇总 | Batch3 | B6 |
| K3 | 提取计数按会话 | Batch7（5 条） | B4 |
| K4 | PII 占位符不串号 | `AgentRuntimeAuditRegressionTests` | （生成类任务多 IP 场景可选） |
| K5 | 历史整轮对齐 | Batch6 + `HistoryTrimPairingTests` | B3 |
| P1 | SOP 占位不删行 | Batch7（7 条） | B9 |
| P2 | 死代码删除 | Batch7（2 条） | B9（顺带看） |
| P3 | 提示词热改 | Batch7（4 条） | B12 |
| U1 | 气泡尾部完整（显示层丢字） | `verify-ui-perf` **U4b**（代次闸门） | B13 |
| D1 | 工具配对前挪有代价上限 | `AgentDeepAuditTests`（随机 200 组 + 并行批次专测） | —（纯函数，真机不可见） |
| D2 | 子 Agent 每次委派换干净会话 | `AgentDeepAuditTests`（2 条静态：顺序 + 闸门后重置） | B14 |
| D3 | 截断与无终答互斥 | `AgentDeepAuditTests`（2 条） | C4（预算调小） |
| D4 | PromptService 写路径进锁 | `AgentDeepAuditTests`（1 写 6 读并发） | — |
| D5 | `Seq` 进程内单调唯一 | `AgentDeepAuditTests` 间接 + B5 | B5 |
| D6 | 压缩结果同会话复用 | `CompactionMemoTests` 10 条（放行 2 / 拒绝 3 / 指纹 3） | B3（看 `[压缩复用]`） |
| D7 | 读缓存 LRU 重复入队 | `ReadOnlyCallCacheTests` +5 条（淘汰误删新鲜条目那条旧实现必红） | —（纯内存，真机不可见） |
| D8 | 子 Agent 登记表加载竞态 | `SubAgentHostRegistryTests`（EnsureLoaded 全程持锁的结构断言） | — |
| D9 | 登记表/取消表进程级 | `SubAgentHostRegistryTests`（第二个 host 能查到第一个的任务） | B14 |
| D10 | 委派清理从活会话取键 | `AgentDeepAuditTests`（D2 两条）+ B14（token 不再递增） | B14 |
| D11 | 同步委派可取消 / Task.Run 不带令牌 | `SubAgentHostRegistryTests`（2 条结构断言） | B14 |

---

## 5. 日志速查（排障时按这张表 grep）

| 关键词 | 文件 | 含义 | 关联条目 |
|---|---|---|---|
| `[Compaction]` | `logs/TokenUsage/<date>.log` | 一次摘要调用（`Tag: Compaction`） | C1 / C7 |
| `[压缩复用] 历史仅追加` | 界面日志（info） | 复用上次的折叠/摘要结果，**跳过了一次重复摘要** | D6 |
| `[构成]` | 同上 | `instr / tools / msgs` 的字符与 token 估算 | C4 |
| `[缓存]` / `[缓存未命中]` | 同上 | 前缀缓存命中情况 + 工具集签名 | K1 / T5 |
| `[Token]` | 同上 | 单次 In/Out | K2 |
| `[run-budget]` | `logs/ToolCallLogs/<date>.log` + 模型可见文案 | 预算拦截（轮次/调用数/同参/墙钟） | L1 / L5 / L8 |
| `[不重试]` | `logs/ToolCallLogs/<date>.log` | 非幂等工具超时后**不**重跑 | T4 |
| `run-budget: skipped` | 同上 | 该调用被预算拦下、未执行 | L8 / L2 |
| `[工具重名]` | 界面日志 | 装配期发现同名工具，已保留首次出现者 | T8 |
| `[PromptService] ... 已被外部修改` | 界面日志（alert） | 手改提示词文件后重读 | P3 |
| `[UnitTestMemory] 本会话已尝试` / `累计提取已达` | 界面日志（notice） | 偏好提取的会话级 / 全局级停止 | K3 |
| `[AgentHistory] 历史表结构已就地升级` | 界面日志（notice） | 老库补列完成（**只出现一次**；出现即说明老库被人打开用过） | C5 |
| `[CacheChurn]` | 界面日志（warning） | 连续 N 轮缓存 0 命中 | K1 |
| `[toolout]` / `read_file(category="Logs"` | 工具回执 | 超长输出落盘 + 可读 locator | T3 |

---

## 6. 落点与回退（哪条改动在哪个文件）

> 回退方式：`git checkout -- <文件>`。★ **注意一个文件常承载多条改动**，单文件回退会一起退掉，见下表。

| 文件 | 承载条目 |
|---|---|
| `src/Agent/Providers/VectorChatHistoryProvider.cs` | H1 / C1（`CompactAsync` + `SafeCompactAsync`）/ C5（Seq 读写）/ H2（镜像）/ H3 / H4 / K5（对齐）/ C4 |
| `src/Agent/Middlewares/AgentMiddlewares.cs` | L3（删伪造取消）/ T2b（闸门顺序）/ T4（`[不重试]`）/ T7（`MayInvalidateCache`）/ C4（`[构成] ≈Ntok`） |
| `src/Agent/Services/AgentService.cs` | L1 / L2 / L3 / L4 / L6 / L7 / K2+L5（`IsDelegatedRun`） |
| `src/Agent/Services/AgentFactory.cs` | T5 / T8 / K1（Provider 排序）/ C1（compactor 委托）/ P2（删死代码）/ L1（灌 `MaxTurns`）/ C7 落点 |
| `src/Agent/Providers/PromptContextProvider.cs` | P1（占位替换 + 标题行跳过）/ K1（只出稳定段） |
| `src/Agent/Providers/SopSectionContextProvider.cs`（新） | K1 |
| `src/Agent/Services/PromptService.cs` | P3（mtime + 长度指纹） |
| `src/Agent/Services/ToolGapPolicy.cs` | P1（`CriticalTools` 唯一真源 + 占位常量） |
| `src/Agent/Memory/UnitTestMemory.cs` | K3（双计数） |
| `src/Agent/Middlewares/ReadOnlyCallCache.cs` | T7（`Harmless` + `MayInvalidateCache`；`Mutating` 只留给 T4） |
| `src/Agent/Services/SubAgentHost.cs` | T6（`BodyHash` 进 `CacheKey`） |
| `src/Agent/Tools/SubAgentTools.cs` | **D2**（每次委派前清旧会话 + `ResetSession()`，必须在串行闸门之后） |
| `src/Agent/Middlewares/RunBudgetGuard.cs` | L1 / L5 / L8 |
| `src/Agent/Middlewares/TokenMeter.cs` | K2 |
| `src/Agent/Middlewares/GlmCompatibilityMiddleware.cs` | T1 |
| `src/Agent/Middlewares/PiiRedactor.cs` | K4 |
| `src/Agent/Middlewares/ToolResultPruner.cs` + `src/Agent/Tools/BuiltinTools.cs` | T3 |
| `src/Agent/Middlewares/ContextBudgetMeter.cs` | C4 |
| `src/Agent/Providers/OnDemandContextProvider.cs` | C2（前提写进类注释） |
| `src/Agent/Services/SessionStateTrimmer.cs`（新） | C3 |
| `src/Agent/Services/ChatHistorySchema.cs`（新） | C5 表结构就地升级（`ALTER ADD COLUMN`，**绝不删库**——那是用户的聊天记录） |
| `src/Agent/Providers/CompactionMemoCache.cs`（新） | D6 压缩结果同会话复用（完全相同 / 追加式增长；其余一律全量压） |
| `src/Agent/Middlewares/CompactionProvider` → 不再挂链 | C1 / T2b（`SafeCompactionProvider` 已删除） |
| `src/Core/Models/AgentRunOutcome.cs` | L2 |
| `src/Core/Models/AiModelLimits.cs` | C4 / C6 |
| `src/Shared/Services/AgentSessionLog.cs` | H4（`PurgeArtifacts`） |

---

## 7. 已知残留（**不要当 bug 报**）

审计文档里如实记了这几条代价，验收时请按"预期"看待：

1. **C1 残留（已缓解，见 D6）**：压缩是纯函数。`CompactionMemoCache` 让「完全相同 / 追加式增长」两种形态
   直接复用上次结果（一个会话首次命中时会打一条 `[压缩复用]`），**不再每轮重跑摘要**；
   只有「每次都被字符预算裁掉头部」的超长会话仍会全量重压。
   ⇒ `[Compaction]` 在**超阈值的长会话**里仍可能出现多次，但应显著少于"每轮一条"；关键是**不再有索引重建**。
2. **C2**：「Agent 级 AIContextProvider 看不到历史」是**框架语义**（`RequirePerServiceCallChatHistoryPersistence`），
   不是 bug；已在 `OnDemandContextProvider` 顶部写死前提 + 单测。需要历史的 Provider 必须自己注入 `AgentSession`。
3. **K3 代价**：进程重启后，同一会话可以**再试 2 次**提取（会话级计数不落盘是有意的）。
4. **P3 代价**：指纹用 `mtime + 长度`两件（不做内容哈希，`GetPrompt` 是热路径）。
   极端情况下「同一 tick 内改成长度也相同的内容」可能漏判一次。
5. **L8 / 框架**：`FunctionInvokingChatClient` 的 40 轮是**常量、不可配**。我们的 `iterations` 默认也是 40，
   现在判据是 `>=` 所以能触发；但想看到更早的拦截，请把 `logs/run-budget.txt` 写成 `iterations=30`。
6. **H2 代价**：镜像最多落后 `MirrorResyncEvery=16` 次读（之后强制回源自愈）；跨进程改库（另一个实例写）不会实时可见。
7. **T7**：`Mutating` 名单**只用于 T4 的"要不要自动重跑"**，清缓存判据已换成 `MayInvalidateCache`（只读白名单取反、fail-closed）。

---

## 8. 走查记录（填这张表就够了）

| 档 | 项 | 结果 | 备注 / 证据（日志片段、文件名） |
|---|---|---|---|
| A | 单测 325 项 | [ ] 全绿 / [ ] 失败 __ 条 | |
| A | 契约 11 套 | [ ] 11/0 / [ ] 失败：______ | |
| B1 | 启动与装配 | [ ] 通过 / [ ] 失败 | |
| B2 | 普通问答 | [ ] 通过 / [ ] 失败 | |
| B3 | 长工具任务 | [ ] 通过 / [ ] 失败 | `[Compaction]` 条数：____ |
| B4 | 新会话偏好提取 | [ ] 通过 / [ ] 失败 | |
| B5 | 老会话继续聊 | [ ] 通过 / [ ] 失败 | |
| B6 | 子 Agent 委派 | [ ] 通过 / [ ] 失败 | `maxTurns` 实际停在第 __ 轮 |
| B7 | 审批往返 | [ ] 通过 / [ ] 失败 | |
| B8 | 取消 | [ ] 通过 / [ ] 失败 | |
| B9 | 缺工具 / 禁用工具 | [ ] 通过 / [ ] 失败 | |
| B10 | 删除会话 | [ ] 通过 / [ ] 失败 | |
| B11 | 开 RAG 问答 | [ ] 通过 / [ ] 失败 | |
| B12 | 提示词热改 | [ ] 通过 / [ ] 失败 | |
| B13 | 长回复尾部完整性 | [ ] 通过 / [ ] 失败 | 气泡末 30 字 vs 库末 30 字 |
| B14 | 子 Agent 连派两次 | [ ] 通过 / [ ] 失败 | 第二件是否提到第一件的事实 |
| C1 | 网关 502 | [ ] 通过 / [ ] 失败 / [ ] 跳过 | `[Compaction]` 条数：____ |
| C2 | 网关 400 | [ ] 通过 / [ ] 失败 / [ ] 跳过 | |
| C3 | 沙箱砍进程 | [ ] 通过 / [ ] 失败 / [ ] 跳过 | |
| C4 | 预算调小 | [ ] 通过 / [ ] 失败 / [ ] 跳过 | |
| C5 | 超长输出 | [ ] 通过 / [ ] 失败 / [ ] 跳过 | |
| C6 | 压缩后配对 | [ ] 通过 / [ ] 失败 / [ ] 跳过 | |

失败项的处理顺序：先按第 5 节 grep 关键词取证 → 到第 6 节定位文件 → 对照审计文档该条「修法」看是哪一步丢了
→ 若属第 7 节的已知残留，按预期处理、不必改代码。
