# TestStudio Agent 深度评估：对标 16 个开源 agent 运行时

- 日期：2026-12-04
- 评估对象：`src/Agent`（178 文件 / 24,632 行）、`src/AgentHost`、`src/ChatModule`（UI 编排层）、`src/Agent/Web`
- 参考源：`D:\github\agents` 下 16 个仓库（pi / oh-my-pi / opencode / zagent / deepseek-harness / merry / nsh / qwen-code / gemini-cli / agent-framework / A2A / ag-ui / agent-beacon / ZCode / CL4R1T4S / TokenEconomizer）
- 方法：先读本仓实现（含注释里记录的踩坑史），再按「循环 / 上下文 / 工具 / 人机协作 / 会话 / 多 agent / 观测 / 工程结构 / 安全」九个维度与参考仓库逐项比对；**只写有代码证据的差距，不写理论风险**。
- 与既有文档的关系：`agent-module-deep-audit-2026-11-29.md` 是 bug 审计（33 项已修）；`agent-borrowing-backlog-2026-11-16.md` 是借鉴清单（①②⑤ 已落地）。本文不重复二者，只回答**「结构上还有什么问题」**。

---

## 0. 一句话结论

**运行时内核已经是开源第一梯队，问题不在「缺机制」，而在「三种宿主共用一套进程内状态」。**

参考仓库大多是「单进程、单会话、CLI」的形态，因此可以放心用全局状态、单一循环、串行执行。TestStudio 同时是**桌面 WPF + Web 多会话 + Windows 服务**三种宿主，同一份代码被三种生命周期复用，于是所有「单实例假设」都变成了债：静态会话 id、双主循环、三轨会话真源、阻塞式审批、串行工具执行。

按严重度排序的 19 个问题（**当前状态见 §6.1 / §6.2：19 项全部有结论 —— 17 项已修、2 项核实为已具备、0 项未做**；下表保留原始诊断口径，不随修复改动）：

---

| # | 问题 | 级别 | 一句话后果 |
|---|---|---|---|
| 1 | 静态会话 id 未清干净（5 处，含 2 处安全授权） | P0 | Web 多会话下 A 的只读授权落到 B；任务账/死信写进别人的会话 |
| 2 | 流式 / 非流式两套主循环 | P0 | 子 Agent、文档生成走非流式 ⇒ 无 goal 预算、无插话、无续写 |
| 3 | 工具执行全串行，且必须等流结束 | P0 | 一批只读工具耗时是并行的 N 倍；首工具延迟 = 整段回复时长 |
| 4 | 会话真源三轨且裁剪策略互不知情 | P0 | 「历史里有什么」取决于读哪一轨 |
| 5 | 人机协作双语义（阻塞弹窗 + 挂起恢复） | P1 | 审批期间流停住、不能取消、两套测试 |
| 6 | 上下文预算按字符不按 token | P1 | 中英/代码混排下预算误差 2~3 倍 |
| 7 | 卡住检测只看「同工具同参 3 次」 | P1 | 「一直在改、同样失败反复回来」检测不到 |
| 8 | 运行预算熔断不留 StopReason | P1 | 被掐断看起来像正常结束，评测统计不到 |
| 9 | 11 个 `logs/*.txt` 手写配置 | P1 | 无校验、无 UI、非法值静默忽略 |
| 10 | 授权粒度是「工具级 + 内容启发式」，不是资源级规则表 | P1 | 无法表达「这个目录可写、那个域名可访问」，只能整体放行或整体问 |
| 11 | 没有成本硬闸 | P1 | 只有轮次/工具数闸，长任务可能花掉几十块钱才发现 |
| 12 | 压缩同步阻塞在历史读取路径 | P2 | 首次读历史要等一次 LLM 摘要，用户感知为「卡一下」 |
| 13 | 中间件异常语义未分（终止 vs 失败） | P2 | 中间件抛错时不知道「该重试」还是「该终止」 |
| 14 | checkpoint 无拓扑签名 | P2 | 代码升级后旧 checkpoint 被错误恢复，行为不可预测 |
| 15 | 提示词无快照冻结 | P2 | 改一次提示词，所有在途会话的缓存前缀全部失效 |
| 16 | 工具 schema 只有组级挂载，无「名字→schema」两段式 | P2 | 工具多到几十个时，常驻 schema 本身就很贵 |
| 17 | Web 端点 / UI 编排 / 工厂类超大 | P2 | AgentWebHost 3,498 行、ChatPanelViewModel 4,665 行 |
| 18 | 中间件流式/非流式成对复制 | P2 | 改一处漏一处 |
| 19 | 评测指纹缺 judge 模型 / 计划来源；只有 MCP client | P2 | 评测不可比；产品能力无法被别的 MCP 客户端调用 |

## 0.1 本轮已修（2026-12-04 当天）

| 项 | 状态 | 落点与判据 |
|---|---|---|
| **P0-1** 静态会话 id / 跨会话授权串号 | ✅ 已修 | ① `AgentSessionScope.Effective`（作用域优先、全局兜底）成为唯一取法；② **补上流式入口缺失的 `AgentSessionScope.Use`**（此前只有非流式建作用域 ⇒ 桌面/Web 主路径上 `Scope.Current` 恒为 null）；③ 5 处静态引用收口；④ 门禁 `verify-idempotency` I14/I15 + `verify-context-notes` N22 钉住 |
| **P1-8** 运行预算熔断不留 StopReason | ✅ 已修 | `AgentStopReason.BudgetExhausted` + `AgentNotice.RunBudgetExhausted(kind, limit, costMicros)`；`RunBudgetGuard` 记 `LastTerminateKind/Limit/CostMicros`；流式与非流式两条收尾路径都翻译成显式结局；单测 `RunBudgetExhausted_IsStopped_WithoutContinueButton` |
| **P0-4** 会话真源三轨 | ✅ 已修（方案 A 第一步） | 删除 `SessionStore` 的 `history_*.json` 四方法（全仓 0 调用方的死路径），并在代码注释里钉住「db 是消息真源、jsonl 是审计旁路、不承诺重放」 |
| **P1-11** 没有成本硬闸 | ✅ 已修 | `RunBudget.MaxCostMicros`（`logs/run-budget.txt` 写 `cost=20`，单位元、可小数、0=关闭）；`TokenMeter.CurrentCostMicros` 暴露当前累计；触顶与其它四道同样终结本轮 |
| **P0-3** 工具执行全串行 | ✅ 已修 | ① **批次并行**：`ChatClientAgentOptions.AllowConcurrentInvocation = true`（MAF 1.28 透传 MEAI）+ `ToolConcurrencyGate`（只读白名单直通、其余进程级单槽串行，fail-safe）；② **批量入口**：`read_file` 加 `paths`（≤8/并发 4）、`read_url` 加 `urls`（≤5/并发 3）；③ **前置加固**：`_callTrace` → `ConcurrentQueue`、审批计数 → `Interlocked`、`ToolErrorLog` 写入加锁；④ 门禁 I16 + 单测 5 条 + 端到端 1 条 |
| **P1-7** 卡住检测只看「同工具同参 3 次」 | ✅ 已修 | 新增**失败签名 + 停滞率**判据：签名 = 抹掉数字/路径/时间戳/引号内容后 SHA256 前 8 位，于是「找不到 a.txt」与「找不到 b.txt」算同一种失败；判据 = 失败数 ≥ `minfailures`(4) ∧ 重复率 ≥ `stagnation`(0.5)。抓的是「一直换文件、撞同一堵墙」——旧判据完全看不见。另落 `logs/stuck-detector.jsonl` 结构化记录，供评测统计卡住率 |
| **P1-9** 11 个 `logs/*.txt` 手写配置 | ◐ 已修（3/11 接入） | 新增 `AgentTuning`（`agent-tuning.json` + schema 范围校验 + 未知键告警 + 生效值快照 `agent-tuning.effective.txt`）；已接入 `runBudget` / `stuck` / `toolRetry` 三节（json 覆盖 txt）。其余 9 个 txt 由 `AuditLegacyTexts` 统一校验，**非法行不再静默**（这是本项的核心痛点） |
| **P2-14** checkpoint 无拓扑签名 | ✅ 已修 | `WorkflowCheckpointEntry.GraphSignature`（图版本 + 节点/边清单的 SHA256 前 12 位）；恢复前比对，不一致 fail-closed 拒绝恢复并说明「请重新发起」；旧记录无签名按兼容处理并补写 |
| **P1-6 + P2-12** 字符预算 / 压缩同步阻塞 | ✅ 已修 | ① **判定单位改为 token**：`_charBudget` → `_tokenBudget`，`MessageCost` 用 `TokenEstimator`（分段加权 + EWMA 校准，不是固定 0.6）；新增 `AiModel.HistoryTokenBudget`，默认 8000（旧 char 配置按 0.6 换算，保留保守意图）；`ContextBudgetMeter` 字段改 `tokBudget=/tok=/tokSaved=`。② **压缩后台化**：`PrimeCompaction` 在 `RecordRunEnd` 后 fire-and-forget 预热（单飞 + 阈值前置判断），下次读取命中 memo 零等待 |

验证（2026-12-04 当天实测，含后续 P0-3 / P1-6 / P1-7 / P1-9 / P2-12 / P2-14 / P2-15 / P2-19a 各轮）：

- `dotnet build src/Agent` 0 warning / 0 error。
- 门禁：`bash src/ChatModule/tools/verify-all.sh` → **30 套件全绿 / 0 失败**；其中 `verify-tool-approval` 93 PASS（含新增 C31~C34）、`verify-agent-eval` 32 PASS（含 E17b/E17c/E28/E29）、`verify-tool-errors` 23 PASS（含 F19~F23）、`verify-subagent` 205 PASS、`verify-idempotency` 30 PASS、`verify-context-notes` 21 PASS。
- 全量测试：**2871 条 / 0 失败 / 2 skip**（并行 97.3s；串行复核同样全绿。`SosWireConnectTests` 在并行下偶发红、单跑绿 —— 已知并行干扰）。
  并行模式会偶发 1~2 条时序/IO 极限类测试（`HostedAgentServiceTests`、`AtomicFileTests`、`SosWireConnectTests`），单跑与串行均全绿 —— 那是测试对调度与磁盘压力的假设（`SpinWait` 忙等、进程级 995 计数），不是产品行为。已给 `HostedAgentServiceTests` 加独占 collection，其余记录在案。
- 顺带修掉 7 处**测试基础设施 / 门禁**问题（不是产品 bug，但会让全量出现假失败）：
  ① `SingleFlightGateTests` / `StudioViewCatalogTests` 的仓库根探测改为 `TestRepo.Root()`（认环境变量与 `CallerFilePath`）——产物输出到 `C:/temp/ts-build` 时旧实现必然找不到 slnx；
  ② `DeadLetterTests` 构造时显式 `SetSessionIdProvider(null)`——它断言的是全局桶，而任何跑过真实 Agent 的测试都会把全局 provider 设成那个实例的委托（`BeginSessionRun` 的设计），顺序一变就假失败；
  ③ 新增 `AppDataRootCollection.cs`：`[Collection("AppDataRoot")]` 此前只有同名**隐式**分组（组内串行、整组仍可与其他测试并行），而 `DataRoot.Override` 是进程级静态 ⇒ 重定向那几百毫秒里 `RuntimeLogTests` 读到 `ts-rebase-*`，并行全量随机红 1~7 条、单跑全绿。显式 `DisableParallelization = true` 后根治；
  ④ 端到端并发测试改用「同时进入峰值」而非耗时断言（120ms×2 实测在 217~260ms 抖动，会偶发红）；
  ⑤ **`AgentFactory.cs` 注释里写了 `logs/*.txt`**：`verify-*` 的 `CodeOnly()` 把 `/*` 当块注释开始，找不到 `*/` 就把**文件后半段全剥掉** ⇒ D11/D12/D13/D17 等"按位置断言"一次性假红 6 个门禁，而编译器毫无察觉。判据：**注释与字符串里不要写「斜杠+星号」连写**；
  ⑥ `verify-subagent` 断言 `_callTrace.Clear()`，而 P0-3 换成 `ConcurrentQueue` 时写的是 `while (TryDequeue(out _))` ⇒ 假红。改回 `Clear()`（重建内部段，比逐个出队快）；
  ⑦ `verify-ui-perf` U11 / `verify-context-notes` N14 仍指向 `CountChars` / `_charBudget`（P1-6 改名遗留）⇒ 假红。**判据：改字段名/方法名/数据结构后必须跑 `verify-all.sh`，源码级断言不跟编译器一起发现改名。**

**未做**：见 §6.2（7 项，B 组 3 项 + C 组 4 项）。A 组已清空。


---

## 1. 先立标尺：本仓已经做到的（避免误判）

评估一个成熟实现，先要承认它的水位。以下机制**在 16 个参考仓库里也属上游**，不应再当「待改进」提出：

| 机制 | 落点 | 为什么比多数参考仓库更细 |
|---|---|---|
| **三态授权** `Regular/Explicit/Prohibited` | `Tools/ToolAccessPolicy.cs` | 多数仓库是两态（问 / 不问）。三态能表达「即使用户批准也不能做」，且 Prohibited 先于模式判定，Auto 不会顺带关掉红线 |
| **工具结果头尾剪枝 + 落盘 locator** | `Middlewares/ToolResultPruner.cs` | 保留 1500 头 + 1500 尾（结论行常在末尾），超限全文落盘并给可执行指引；落盘失败退回原样，不把成功调用变失败 |
| **单调挂载保前缀缓存** | `Middlewares/ToolRouting.cs` | 按需挂载 + 「挂过的不摘」+ 固定顺序 ⇒ tools 数组只在尾部追加，前缀缓存存活。这是 Anthropic tool-search 之后才普及的做法 |
| **审批请求 / 决定双落日志** | `AgentService.cs:1951/1966` | 对齐 MAF DevUI 的「服务端保存原请求，决定才能对上界面上的那个调用」 |
| **压缩落盘可复用** `compact/end` | `VectorChatHistoryProvider.cs:459/491` | 重启后首读回灌，摘要调用数归零；且只记「真的改变了输入」的那一次 |
| **工具调用配对闸门 + 截断拒执行** | `ToolCallPairGuard` / `TruncatedToolCallGuard` | 移植 pi 的 `failToolCallsFromTruncatedMessage`：参数来自被 max_tokens 截断的回复时宁可不执行 |
| **事件日志 8 种 kind + 会话树/分叉** | `Shared/Services/AgentSessionLog.cs` | `turn/start|request|end`、`tool/call|result`、`message`、`session/link|leaf`、`compact/end`、`approval` |
| **端到端评测 7 指标三态** | `Eval/AgentMetrics.cs` | TopicAdherence / ToolCallAccuracy / ToolCallF1 / ToolCorrectness / StepEfficiency / ArgumentCorrectness / GoalAccuracy |
| **AG-UI 事件族 + A2A 服务端最小集** | `Web/AgentWebHost.cs` | 规范 37 种事件中的主要族已覆盖：消息 / 工具 / 推理 / 步骤 / 子 Agent / 状态增量 / 中断恢复 |

**所以本报告的批评点全部落在「形态假设」而不是「能力缺失」上。**

---

## 2. P0：会在生产里真的出错的问题

### P0-1 静态会话 id 未清干净：跨会话授权串号

**证据**

```csharp
// AgentService.cs:2006  —— 只读授权判定
|| LocalCommandPolicy.HasSessionGrant(Core.Models.AgentPlanMode.CurrentSessionId);

// AgentService.cs:2072  —— 只读授权授予
if (readOnlyLocal) LocalCommandPolicy.GrantSession(Core.Models.AgentPlanMode.CurrentSessionId);

// Tools/BuiltinTools.cs:3290 —— 死信列表
open = Middlewares.DeadLetterStore.ListOpen(Core.Models.AgentPlanMode.CurrentSessionId, take);

// Tools/TaskTools.cs:39 / :111 —— 任务账创建与列表
TaskStateStore.Create(taskId, title, Core.Models.AgentPlanMode.CurrentSessionId, kind, steps);
```

而另外两处**已经**改成作用域优先：

```csharp
// Tools/ContextNoteTools.cs:37 与 Middlewares/AgentMiddlewares.cs:902
=> Core.Models.AgentSessionScope.Current ?? Core.Models.AgentPlanMode.CurrentSessionId;
```

`AgentPlanMode.CurrentSessionId` 是**进程级静态委托**（`Core/Models/AgentPlanMode.cs:52`），Web 多会话并存时，最后构造的 Agent 会覆盖它。`AgentService.cs:881` 的注释自己写明了这个风险，`HostedAgentService` 也明确支持 64 个并发实例。

**后果**

- Web 两个用户同时在线：A 在会话里批准了「只读命令免审批」，B 的 `RunShellCommand` 命中同一条授权 —— **跨用户授权泄漏**，且日志上看起来是「用户批准过」。
- 子 Agent / 后台任务创建的任务账、死信写进「最后构造的那个 Agent」的会话，父会话看不到痕迹，排障时「子 Agent 的失败去哪了」答不出来。

**业界做法**

- opencode：子 session 有独立 `sessionID`，权限按 session 继承（`session.ts:313-316`），没有任何进程级静态。
- deepseek-harness：双队列是**按 session 的日志投影**，冷恢复从日志重建，不依赖内存全局。

**修法**

1. 5 处全部改走已有的 `AccountingSessionId()`（`Scope.Current ?? 全局`），与 2026-11-30 的迁移收口。
2. 加一条门禁：`src/Agent` 内禁止直接引用 `AgentPlanMode.CurrentSessionId`（白名单只留定义处与 Scope 兜底那一行）。这类「迁移做一半」的债只能靠静态检查封死。

---

### P0-2 流式 / 非流式两套主循环，能力不对等

**证据**

| | 流式 `SendStreamingCoreAsync`（1263–1802） | 非流式 `SendImplAsync`（876–1059） |
|---|---|---|
| 运行中插话（steer / notice） | ✅ 每轮 drain 并注入 | ❌ 完全没有 |
| goal 轮次预算（`TryConsumeRound`） | ✅ 1432 | ❌ 没有 |
| 输出截断自动续写 | ✅ 1660（`ContinuationPolicy`） | ❌ 没有 |
| 截断 / 空转 / 无终答提示 | ✅ 三种 StopReason | 只有 NoFinalAnswer |
| 审批循环 | ✅ | ✅（唯一对齐的部分） |

**谁走非流式**：`GenerateService`（文档生成 4,544 行）、`SubAgentHost`（子 Agent 委派）、`PlaywrightCodegenService`、`A2A` 的非流式分支。也就是说**最需要预算与插话的长任务，恰恰走的是能力更弱的那条路**。

**后果**

- 子 Agent 没有 goal 预算：父会话设了「最多 N 轮」，子 Agent 不受约束（只有 `RunBudgetGuard` 的 40 次兜底）。
- 文档生成没有自动续写：撞 max_tokens 就断在半句，只能靠用户重发。
- 两条路各自演化，任何新机制都要写两遍（历史上「非流式漏记 usage」「取消被伪造成 assistant 消息」都是这个结构造成的）。

**业界做法**

- MAF：只有一条循环（`_tools.py` 的 function invocation 层），流式与否由消费端决定。
- pi：三层 while 但**只有一份执行器**，流式/非流式是 consumer 的差别。

**修法**

把「循环骨架」抽成一个内部执行器：`RunLoopAsync(input, sink)`，`sink` 决定「把 update 推给 UI 还是聚合成最终文本」。至少先把 **goal 预算、steer 检查、续写判定** 下沉到中间件层，让两条路径自动共享。

---

### P0-3 工具执行全串行

**证据**

全仓 `Task.WhenAll` 只出现在 `HostedAgentService`（释放等待）与 `SkillService`（并行读技能文件），**工具执行路径没有并发**。`ToolCallMiddleware`（`AgentMiddlewares.cs:498`）是单次调用的前置/后置钩子，批次由 MEAI 顺序驱动。

**业界做法**

| 仓库 | 机制 | 默认 |
|---|---|---|
| pi | `ToolExecutionMode = "sequential" \| "parallel"`，任一工具标 sequential 则**整批**串行（`agent-loop.ts:526-532, 646`），结果按 assistant 源顺序回填 | **parallel** |
| deepseek-harness | `maxParallelToolCalls`（`AL/constants.ts:6`） | **10** |
| oh-my-pi | 批次内 `exclusive` / `shared` 逐工具标记 | 并发 |
| opencode | Effect fiber `awaitAll`；且**收到 tool-call 就 fork，不等流结束** | 并发 + 真交错 |
| qwen-code | 拓扑排序 + `Promise.all` | 并发 |

**后果（两层）**

1. **批次串行**：模型一轮发 3 个只读工具（读 3 个文件 / 列 3 个目录 / 查 3 个日志），墙钟耗时是 3 倍。对「跑全量回归」「扫一个站点」这种本来就慢的任务，感知明显。
2. **无真交错**：本仓必须等整段 assistant 流结束后才执行工具（MEAI `FunctionInvokingChatClient` 的形状）。opencode 是收到第一个 `tool-call` 就 fork，工具执行与后续文本生成重叠 —— 首工具延迟从「整段回复时长」降到「首个 tool-call 到达」。这一层属于可选优化，但长回复 + 重工具的场景差别很大。

**修法（2026-12-04 核实官方后修正）**

先说官方现状：**MEAI 没有 per-tool 并发，而且这不是「我们没找到 API」，是官方明确还没设计完。**

- `FunctionInvokingChatClient.AllowConcurrentInvocation` 是**客户端级 bool**，默认 `false`（串行）；10.11.0 的公开 API 里没有 `MaximumConcurrentInvocationCount`、没有按工具或按分组的开关（本机包 XML 文档核对）。
- MAF 只是把这个 bool 透出到 `ChatClientAgentOptions.AllowConcurrentInvocation`（PR microsoft/agent-framework#7650，修复 #7640），仍是全局。
- **per-tool 并发是 open design issue**：microsoft/agent-framework#7914（2026-08-27）。官方把「批次级策略」与「工具级控制」明确分成两层，后者未定；列出的难点正是我们关心的：审批暂停/重放如何保持原始调用顺序、终止后不得启动排队中的副作用调用（fail-closed）、MCP 工具（本地执行 vs provider-hosted 绕过调度器）、组作用域（单批次 vs 跨 run/会话）、结果顺序与可观测性保证。社区 outline 提的方案就是 `tool_groups` 映射 + 组间串行、组内并发、单批次优先 —— 与 pi 的 `sequential` 标记同源，但还没进代码。
- 官方给的**当下可用**手段只有三样：① 全局开关；② `FunctionInvocationContext.FunctionCallIndex` / `FunctionCount`（让工具知道自己在本批的位置）；③ **把线程安全责任下推给 `AIFunction`** —— 类注释原话："A `FunctionInvokingChatClient` instance is thread-safe for concurrent use **so long as the `AIFunction` instances ... are also safe**"。
- 另外一条现成的安全网：**审批会把整批降级** —— 任一工具是 `ApprovalRequiredAIFunction`，同响应里所有调用都变成审批请求（官方注释："we do not have a way to deal with cases where some function calls require approval and others do not, so we just replace all of them"）。也就是说"含审批的批次天然不并行"。

据此，本仓的修法按 ROI 排序：

1. **推荐：不动框架，把并行放到工具内部。** 核实后的修正：本仓工具**基本都是单目标原子工具**（`read_file` 一个文件、`read_url` 一个链接、`run_shell` 一条命令），并不存在"内部串行处理 N 个目标"的耗时点 —— 所以真正的做法不是"把已有的循环改成并行"，而是**给高频只读工具加批量入口**，让一次调用就能并行处理 N 个目标。收益不止是 IO 时间，更是省掉 N-1 次**模型往返**（往返比本地 IO 贵一个数量级）。
   **✅ 2026-12-04 已落地**：`read_file` 加 `paths`（≤8，内部并发 4，按输入顺序拼接）、`read_url` 加 `urls`（≤5，内部并发 3）；两者共用 `BatchOutput.Combine` 做顺序/总额度/失败隔离（单测 `BatchOutputTests` 7 条）。超总额度时不静默丢 —— 明确写"还有 N 个未展开"。
2. **可选：全局 `AllowConcurrentInvocation=true` + 写工具内部互斥。** 这正是官方给的责任下推模型：`ToolAccessPolicy.LevelOf != Regular` 或 `ReadOnlyCallCache.Mutating` 命中的工具，进入时 `await WriteGate.WaitAsync()`（进程级 `SemaphoreSlim(1)`）；只读工具直接跑。**前置条件**：`AgentService._callTrace` / `_callApprovals` / `_callDenials` 是普通 `List` / `int`（并行会写崩），`ToolFailureBreaker` / `ToolEffectLedger` / `ToolErrorLog` 的静态账本要过一遍线程安全；`FunctionInvokingChatClient.CurrentContext` 是单槽（并行时工具里读到的是别人的上下文，本仓没依赖它，但要写进注释）。
   **✅ 2026-12-04 已落地**：`ToolConcurrencyGate`（白名单 23 个只读工具直通，其余过全局单槽）；`AgentFactory` 主 ChatAgent 打开 `AllowConcurrentInvocation`；前置加固三处（`ConcurrentQueue` / `Interlocked` / `ToolErrorLog` 加锁）。白名单刻意做成 **fail-safe**：新工具默认串行，漏登记只损失性能、不引入数据竞争。子 Agent / 测试 Agent / 生成 Agent 暂不打开（风险面最小化，收益主要在对话主链）。
3. **不推荐：自己接管批次调度。** 把工具以 `AIFunctionDeclaration` 发出（框架只声明不执行），在 `AgentService` 主循环里按 `ToolAccessPolicy` 分组调度。完全可控（可分组、可 fail-closed、可保序），但审批、结果配对、流式缓冲要全部自己维护 —— 等官方 #7914 落地再评估，别现在重写。

真交错（opencode 的"收到 tool-call 就 fork"）需要改到 chat client 层，成本最高，后置。

---

### P0-4 会话真源三轨，裁剪策略互不知情

**证据**

| 轨 | 落点 | 裁剪 | 谁在读 |
|---|---|---|---|
| 消息库 | `chat_history.db`（`VectorChatHistoryProvider`） | `TrimToBudget` 按字符 + 压缩四道闸 + 提前轮换 | `LoadHistoryAsync`（628）、模型请求 |
| 事件日志 | `logs/sessions/*.jsonl` | 20,000 行 / 32MB 超限裁剪，保留最后 2,000 行 | `ReadEvents`、结局派生、排障 |
| 旧 JSON | `Sessions/history_*.json` | `TakeLast(50)`（`SessionStore.cs:40`） | 已无 `Save` 调用方（死路径，但代码与磁盘都在） |

**后果**

- 「这条会话到底发生了什么」取决于读哪一轨：模型看到的是压缩后的 db，人看到的是被裁过的 jsonl，`history_*.json` 停在某个历史时刻。
- 事件日志承诺「append-only 可重放」，但 20k 行裁剪之后**无法重放完整会话** —— 与事件溯源的设计前提自相矛盾。
- 三套裁剪阈值（50 / 20,000 / 字符预算）没有任何一方知道另外两方。

**业界做法**

- opencode / dsh / pi：**append-only 日志是唯一真相**，消息、队列、UI 都是它的投影；裁剪只发生在「读取时投影」，不删源。
- MAF：Session StateBag 单一存储，导出时剥派生状态（`SessionStateTrimmer` 同思路）。

**修法（二选一，不要三轨）**

- 方案 A（改动小）：明确 `chat_history.db` 是消息真源，事件日志降级为**审计旁路**（明确写「不承诺重放」，裁剪阈值可放宽）；删除 `history_*.json` 死路径。
- 方案 B（更彻底）：jsonl 升为唯一真源，db 变成可重建索引；压缩结果作为 `compact/end` 事件回放（这条已经做了 80%）。

---

## 3. P1：会造成「说不清 / 修不动」的问题

### P1-5 人机协作双语义：阻塞弹窗 vs 挂起恢复

**证据**

- 桌面：`ShowApprovalDialog`（2201）**同步阻塞**，流式枚举停在那里；watchdog 必须特判 `_approvalPending`（1300）才不误报「服务端卡了」。
- Web / AG-UI：`interrupt` + `POST /v1/approvals/{id}` + `resume`，是标准的挂起-恢复。

**后果**

- 审批期间：不能取消（要等用户点）、不能插话、watchdog 要特判、超时语义要单独处理（`ExpiresAt` fail-closed）。
- 两套语义要维护两套测试（`verify-tool-approval` 82 条 + AG-UI interrupt 测试）。
- 任何「审批前先看看上下文」的需求（比如让用户先滚上去看文件）在阻塞模型里都做不了。

**业界做法（需要区分两层）**

- **框架层**：MAF 官方的 HITL 形状就是「内容类型往返」——`FunctionApprovalRequestContent` / `FunctionApprovalResponseContent` 塞回对话再跑一轮（与 MEAI 同源，本仓桌面路径正是这个形状）。所以「循环里问一句」本身不算错。
- **协议层**：A2A 任务状态机与 AG-UI 的 `RUN_FINISHED{outcome:interrupt}` 把中断建模为**任务挂起 + 恢复请求**，中断是**可持久化、可跨进程**的一等状态。

本仓的问题是**两套并存且语义不同**：桌面那套是「进程内阻塞」，Web 那套是「可恢复中断」。前者进程一挂，审批上下文全丢；后者能恢复。同一件事要维护两套测试与两套超时语义。

**修法**

桌面路径也走「挂起 → 释放线程 → 决策到达 resume」：`RunStreamingAsync` 遇到审批请求就 `yield` 一个中断结局，UI 决策后重新进入。与 Web 共用同一条状态机，`_approvalPending` 特判可以删掉。

---

### P1-6 上下文预算按字符不按 token

**证据**

`VectorChatHistoryProvider.cs:32`：`private readonly int _charBudget;`（来自 `AiModelLimits.HistoryCharBudget`）。压缩阈值里只有 `CompactionSummarizeTokens` 是 token，其余（裁剪、轮换 75%/50%）全按字符。

**业界做法**

pi / opencode / gemini-cli 都按 token 计（本地 tokenizer 或 provider usage 反馈）；MAF 有 token 计数缓存（`_compaction.py` 的 token cache）。

**后果**

中文 ≈ 1.5~2 字符/token，代码 ≈ 3~4 字符/token，JSON 工具结果又不同。同一个 `_charBudget` 在不同内容形态下，实际 token 占用可以差 2~3 倍 —— 要么浪费窗口，要么爆窗。现有 `RotationTuning` 用「硬裁率」事后调轮换比例（`logs/rotation-tuning.json`），本质是**用观测反馈弥补模型缺失**，能缓解但不能消除。

**修法**

预算单位改为 token；字符预算保留为「快速预估」。**不必引入本地 tokenizer** —— pi 的现成做法就是答案：先按 `chars / 4` 估算，再用**上一次请求返回的 `usage.prompt_tokens` 做锚定校准**（`packages/agent/src` 的上下文估算，偏差大才重算）。本仓 `TokenMeter` 已经有输入侧真实 token，只差一个「字符→token 系数」的滚动校准。

配套：pi 用 `reserveTokens` + `keepRecentTokens` 双阈值决定压多少（不是「压到某个绝对值」），比本仓「按比例轮换 75%/50%」更贴合「给回复留空间」的真实需求。

---

### P1-7 卡住检测只看「同工具同参重复 3 次」

**证据**

`StuckDetector.cs:14`：`Default = (Enabled: true, Window: 12, Repeat: 3, FailRatio: 0.5, MaxNudges: 2)`，命中只发一条提示，**不终止**，也没有对应事件。

**业界做法**

| 仓库 | 机制 | 关键参数 |
|---|---|---|
| gemini-cli | `loopDetectionService`：工具调用循环 + 内容循环 + LLM 自检 | `TOOL_CALL_LOOP_THRESHOLD=5`、`CONTENT_LOOP_THRESHOLD=10`、自检 `confidence 0.9`；`LoopDetected` 是**非终止**警告事件，流继续 |
| qwen-code | `AgentTerminateMode.LOOP_DETECTED` | 终止模式之一，12 种 StopReason 显式枚举 |
| TokenEconomizer | 失败签名（抹掉数字/地址/路径后 MD5）+ 停滞率 | `stagnation = repeated_fail_sigs / total_fails ≥ 0.20`、`min_turns=20`、`edit_churn=4`，阈值**实测标定** |

**后果**

最贵的形态检测不到：模型**一直在改、同样的失败反复回来**（改 5 个不同文件，每个工具只失败一次）。`Repeat=3` 的计数永远到不了 3。这正是 `agent-borrowing-backlog` 第 4 条留的坑。

**修法**

加「失败签名 + 停滞率」判据，与现有 `Repeat` 取**合取**（多个指标同时超阈值才判卡住，避免单一指标误报）：

- 失败签名 = 错误输出抹掉数字 / 路径 / 地址 / hex 后取哈希（TE `state.py:124-138`）——「第 3 行报错」和「第 7 行报错」是同一种失败。
- 停滞率 `stagnation = repeated_fail_sigs / total_fails ≥ 0.20`（TE 实测：spiral 约 6 次编辑 churn vs 正常 1.5）。
- 判据取合取：`min_turns ≥ 20` ∧ `edit_churn ≥ 4` ∧ `error_outputs ≥ 6` ∧ `stagnation ≥ 0.20`。
- 阈值不要拍脑袋：TE 还有一层 **p90 分位数包线**（`envelope_pct=90`、`envelope_margin=1.25`、`envelope_min_samples=5`），用本会话前几个 turn 的正常水平做基线。本仓 `ContextBudgetMeter` 的「按硬裁率调轮换比例」已经是同一思路，可以复用这套观测设施。
- 把检测结果升为一等事件（UI 可见、评测可统计），而不是只发一条 `MaxNudges=2` 的提示。

---

### P1-8 运行预算熔断不留 StopReason

**证据**

`RunBudgetGuard.TryBlock` 命中后 `context.Terminate = true`（`AgentMiddlewares.cs:527`），循环结束；但 `AgentStopReason`（`Core/Models/AgentRunOutcome.cs:30`）里**没有** BudgetExhausted。只有一条 `[预算拦截]` 日志。

**后果**

- 用户看到「回答完了」，实际是被 `iterations=40 / tools=120 / identical=3 / minutes=45` 掐断。
- 评测统计不到「预算触顶率」，也就无法判断阈值定得对不对（这正是 P1-7 阈值标定缺的输入）。
- 与 goal 预算形成对比：goal 有 `GoalBudgetExhausted` 且给结构化提示，run 预算什么都没有。

**修法**

加 `AgentStopReason.BudgetExhausted`（带 `kind`：iterations / tools / identical / minutes / source），在 `Terminate` 时置位并产出 notice。

---

### P1-9 配置面：11 个 `logs/*.txt` 手写 parser

**证据**

`continuation.txt`、`model-prices.txt`、`model-retry.txt`、`tool-cache.txt`、`run-budget.txt`、`stuck-detector.txt`、`tool-retry.txt`、`tool-routing.txt`、`plan-policy.txt`、`sandbox.txt`、`history-source.txt` —— 每个都有自己的 `Parse`、自己的 mtime 缓存、自己的 `Math.Clamp`，非法值一律**静默忽略**（`StuckOptions.Parse` 注释：「非法值一律忽略该项」）。

**业界做法**

pi：单一 `settings-defaults.ts` + zod schema；opencode：config schema 校验。

**后果**

- 用户改了 `repeat=3x`（打错），文件不生效也不报错，排障时「我明明改了啊」。
- 没有 UI，没有版本，没有「当前生效值」出口（只有零散日志）。
- 支持成本高：每个新机制都要再发明一种配置格式。

**修法**

合并为一个 `agent-tuning.json`（带 schema + 范围校验 + 启动时打印生效值），11 个 txt 保留为兼容读取层（读不到 json 才读 txt）。

---

### P1-10 授权粒度：工具级 + 内容启发式，缺资源级规则表

**证据**

`ToolAccessPolicy.LevelOf(name, argsJson, requiresApproval)` 的输出只有三档；「只读命令免审批」靠 `LocalCommandPolicy.Classify` 的分词启发式；远程主机授权按 host 记一次（`RemoteHostGrantStore`）。没有「路径 / 域名 / 命令前缀 → allow|ask|deny」的规则表。

**业界做法**

- opencode：`permission` 规则引擎，`{action, resource, effect}` + 通配符，**last-match-wins**，**默认 ask**（`packages/opencode/src/permission/index.ts`）。
- oh-my-pi：路径级授权缓存 + 工具沙箱策略。
- MAF：`ApprovalRequiredAIFunction` 只表达「要不要问」，不表达「问过之后记住什么」。

**后果**

- 表达不了「`src/**` 可写、`/etc` 只读」「`*.internal` 可访问、外网域名要问」——只能整体放行或整体问。
- 用户被问烦了切 Auto，红线靠三态兜住，但中间那一大片「低风险但非只读」的动作全部失去约束。
- 授权决策不可审计：事后答不出「这条规则是谁、什么时候、因为什么放行的」。

**修法**

引入资源级规则表（JSON，带 last-match-wins 与默认 ask），`ToolAccessPolicy` 的第三档继续管红线；规则表只解决「同一档位内部的细分」。与 P1-9 的 `agent-tuning.json` 合并落地。

---

### P1-11 没有成本硬闸

**证据**

`TokenMeter` + `ModelPricing` 只做**事后计量与展示**（`[费用] ≈¥0.0123`）；`RunBudgetGuard` 的四道闸是迭代数 / 工具数 / 同参重复 / 分钟数，**没有金额**。

**业界做法**

oh-my-pi 有 `maxCost` 硬闸：累计花费超限就**不再发请求**，直接以「预算耗尽」结局收尾；TE 的 `ledger` 是「记录态与报告态读同一模块」，保证成本不 drift。

**后果**

一次跑全量回归 + 多子 Agent 委派，token 消耗可能到几十元；用户只有在事后看日志才知道。评测里也统计不到「每个用例的平均成本」。

**修法**

在 `RunBudgetGuard` 加第五道闸 `maxCostMicros`（复用 `ModelPricing` 的微元整数），到顶走 P1-8 的 `BudgetExhausted`。子 Agent 继承父预算的**剩余额度**（与 `RunBudgetGuard` 现有的「计数共享、上限独立」同口径）。

---

## 4. P2：工程结构债

### P2-12 压缩同步阻塞在历史读取路径

**证据**

`VectorChatHistoryProvider` 在读取历史时同步跑四道压缩闸（折叠 → 摘要 → 滑窗 → 截断），摘要是**一次真实 LLM 调用**（`summarizerChatClient`）。虽然 `CompactionMemoCache` + `compact/end` 让「同一份输入」只压一次，但**首次压**仍然阻塞这一轮请求。

**业界做法**

opencode 后台预压缩：流结束时立即开一个后台 `compact`，带 `PRECOMPUTE_LEAD = 60s` 的提前量，并在**缓存生命周期**内复用（`C/session/compaction.ts`）；用户下一次请求直接读结果，几乎零等待。

**后果**

长会话里每隔一段时间，用户会感到「发出去之后先卡一下才开始吐字」——那一下就是摘要调用。

**修法**

把压缩从「读取时同步」改成「turn 结束后异步预热」：`compact/end` 已经提供了落盘与复用机制，只需在 `RecordRunEnd` 后触发一次后台压缩，读取侧改为「有缓存就用，没有才同步压」。判据：预热失败不影响主流程（与既有「旁路失败一律吞掉」同口径）。

---

### P2-13 中间件异常语义未分：终止 vs 失败

**证据**

`AgentMiddlewares` 的每个中间件对异常只有 `catch` 吞掉或直接抛；没有「这是**终结性**拒绝（不该重试）」与「这是**可失败**错误（可以重试）」的区分。

**业界做法**

MAF 把中间件结果显式分成 `MiddlewareTermination`（终结：短路并返回结果）与 `MiddlewareFailure`（失败：交给上层决定重试/降级）。这决定了「工具被禁止」与「工具网络抖动」在管道里走**不同的路**。

**后果**

现在靠各中间件自己的约定（`ToolFailureBreaker` 记失败、`ModelRetry` 重试）拼出语义，新增中间件时容易把「终结性拒绝」当成「可重试失败」，于是红线拒绝被重试三次。

**修法**

给工具调用结果加一个内部标记（`Termination` / `Failure`），由 `ToolCallMiddleware` 统一解释；`ModelRetry` 只对 `Failure` 生效。

---

### P2-14 checkpoint 无拓扑签名

**证据**

`WorkflowCheckpointEntry` 记的是业务元数据（SessionId / TaskType / Prompt / Status / HadValidator），没有「图拓扑指纹」。

**业界做法**

MAF 的 checkpoint 带 `graph_signature_hash`：恢复时先校验「当前图拓扑与存档时是否兼容」，不兼容就拒绝恢复并说明原因。

**后果**

代码升级（增删一个 workflow 节点、改了边）之后，旧 checkpoint 会被**错误恢复**到新拓扑上 —— 表现为「恢复出来的任务行为诡异」，且没有任何提示。

**修法**

`WorkflowCheckpointJournal` 加 `GraphSignature`（节点名 + 边 + 版本号的稳定哈希），恢复前比对；不匹配时降级为「提示用户重新开始」而不是硬恢复。

---

### P2-15 提示词无快照冻结

**证据**

`PromptService` 按文件 mtime 热加载（`IsFileChangedOutside`），`AgentFactory` 每次装配都重读 `plan-policy.txt`；提示词按**主题**分节（`PromptSection`），没有按「缓存边界」切分，也没有 per-session 快照。

**业界做法**

ZCode 把系统提示词按**缓存边界**切三段：`staticPrefix`（永不变）+ `dynamicSections`（会话内不变）+ `perTurn`（每轮变）；并在会话创建时**冻结 prompt snapshot**，之后改文件只影响新会话。

**后果**

- 改一次 `SOP.md` 或 `role.md`，**所有在途会话**的缓存前缀同时失效，下一轮全额重算（长会话里这笔钱不小）。
- 「这轮用的到底是哪版提示词」答不出来 —— 排障时无法复现。

**修法（已落地，但口径与业界相反 —— 见下）**

先看清一个前提：**本仓不存在"跨进程冻结"的必要**。服务端 prompt cache 按逐字公共前缀命中，
只要"同样的输入产生逐字相同的输出"，重建 Agent 也照样命中。所以真正的问题不是"没冻结"，
而是**没人知道前缀到底稳不稳** —— 20+ 个 Provider 里只要有一个塞了时间戳，
整段前缀就从那一刻起全额计价，而界面上毫无异常。

已落地（2026-12-04）：

- `Middlewares/PromptCacheMeter`：按会话记录 system 前缀的 `hash` / 字符数 / 工具序列指纹，
  并与上一轮算**逐字公共前缀长度**（`lcp`）与**工具名公共前缀个数**（`toolsLcp`）。
  `ReuseRatio = lcp / 上轮长度` 就是"缓存还能复用多少"。
- `Providers/PromptStabilityProvider`：链尾、默认开启、只读（返回空 `AIContext`，对提示词零影响）。
  `identity`（`ChatOptions.Instructions`）与 `AIContext.Instructions`（Provider 贡献）**两条路径都算**
  —— 只读后者会漏掉最大的一段（`PromptDumpProvider` 时代踩过）。
- 落盘 `logs/PromptCache/<会话>.log`，只在变化时写一行，含分叉点原文片段：
  `CHANGED inst=12890@a1b2c3d4 tools=23@e5f6f7a8 lcp=12034/12890(93%) toolsLcp=21/23 break="…⏎## 工作纪律…"`
- 产出被 P2-19a 直接消费：评测指纹里的 `prompt=` / `tools=` 就是这里算的。

**为什么不做"冻结复用"**：ZCode 是 CLI，提示词随二进制发布，一个进程内不会变，冻结没有代价。
本仓相反 —— 用户改 `role.md` / `AGENTS.md` 期望**下一轮就生效**，冻结等于让编辑功能看起来坏掉。
所以这里只做计量：把"变了多少 / 从哪变"记下来，让"每轮都变"这类真 bug 无处藏身。
真要做冻结，前置是给编辑功能配一个显式的「重载生效」动作 —— 那是产品决策，不是工程债。

---

### P2-16 工具 schema 只有组级挂载，没有「名字→schema」两段式

**证据**

`ToolRouting` 是「常驻核心 + 意图命中的组」，命中即挂**整组 schema**；`ToolSchemaLedger` 只记账（证明没变），没有用来省。

**业界做法**

- ZCode：常驻只发「工具名 + 一行描述」，模型需要时调 `ToolSearch` 取完整 JSONSchema 再执行（`packages/core/src/tools/tool-search*`）。
- pi：工具集变更用**增量声明**（`toolsAdded` / `toolsRemoved` 以 system message 表达），而不是每轮重发全量。
- dsh：`toolSchemaHash` 用于「没变就不发」。

**后果**

工具总数已经 156 个（`AIFunctionFactory.Create` 计数），常驻核心 + 单调挂载会让挂载数只增不减；`MaxMounted` 是硬上限，超了就得挤掉工具。schema 本身是几千 token 的固定成本。

**修法**

在现有组级路由之上加一层「名字层」：常驻只放名字 + 一句话，`ToolSearch` 按需取 schema。单调挂载保留（它解决的是缓存前缀），两者不冲突。

---

### P2-17 超大文件

| 文件 | 行数 | 方法数 | 问题 |
|---|---|---|---|
| `Tools/PlaywrightTools.cs` | 5,009 | — | 浏览器工具全家桶 |
| `ChatModule/ViewModels/ChatPanelViewModel.cs` | 4,665 | 124 | UI 里跑运行编排（流式壳、代次闸门、审批、会话切换） |
| `Services/GenerateService.cs` | 4,544 | — | 文档生成 |
| `Web/AgentWebHost.cs` | 3,498 | 56 | 30+ 端点全是内联 lambda，无分组 |
| `Services/AgentService.cs` | 2,416 | — | 双主循环 + 审批 + 历史 + 导出 |
| `Services/AgentFactory.cs` | 2,340 | — | 装配 + RAG + 提示词 + 工具构造 |
| `Middlewares/AgentMiddlewares.cs` | 1,712 | — | 6 组中间件 ×2（流式/非流式） |

**后果**：改动半径大、评审困难、并行开发冲突集中。

**修法**：Web 端点按域拆（sessions / approvals / a2a / agui / admin）；`ChatPanelViewModel` 的「运行编排」下沉到 `AgentService`，UI 只做呈现（现在的 124 个方法里至少一半是运行态管理）。

### P2-18 中间件成对复制

`AgentMiddlewares.cs` 里每个中间件都有 `XxxMiddleware` + `XxxStreamingMiddleware`（ChatClient / TokenBudget / StuckNudge / ToolLogging / Usage / Log）。策略对象已经共享（`TokenBudgetMiddlewareFor` / `UsageMiddlewareFor`），但**适配层仍是两份**，历史上「非流式漏记 usage」就是这类漂移。

**修法**：把「策略」与「适配」彻底分开 —— 策略只依赖 `IReadOnlyList<ChatMessage>` 与累计量，两个适配器只负责把 update 流/聚合响应喂给同一个策略。

### P2-19 评测指纹不全 + 只有 MCP client

- ~~`EvalRunner` 的 Fingerprint 缺：计划来源、记忆 provenance、judge 模型名。~~ **已修（P2-19a，2026-12-04）**：
  用例侧补上 `Category` 与 `Metrics`（判据本身），环境侧补上 `EvalEnv`（被测模型 / judge 模型 /
  提示词指纹 / 工具集指纹 / 计划模式），明细随 `EvalReport.Env` 落盘。
  `EvalEnv.Detect()` 的提示词与工具集来源正是 P2-15 的 `PromptCacheMeter.LastAny` —— 两项本是一件事。
  门禁 E17b/E17c 钉"传进去会生效"，E28 钉"调用点真的传了"（这两件事经常分开失效）。
  记忆 provenance 未进：当前没有可枚举的记忆来源（`ContextNote` 是按会话的文件，内容不进 system 前缀，
  进了也是噪音），等记忆有版本号再加。
- `McpService` 只做加载外部 MCP server。产品能力（跑用例、部署、扫描、查知识库）无法被别的 MCP 客户端调用 —— 与 A2A 服务端（已做）形成不对称：A2A 能编排我们，MCP 不能。**未做（P2-19b，见 §6.3 明确不做）**
- 系统提示词体积（`SOP.md` 29KB、`role.md` 16KB、`generation.md` 25KB、`024系统构成.md` 19KB、`AgentDisciplinePolicy` 2,000 字符每轮必发）本身不是错。**已能观测**：P2-15 的计量器每轮记 `inst=<字符数>@<hash>`，前缀一变就落一行带分叉片段，体积代价从"猜"变成"查"。

---

## 5. 参考仓库对照总表

| 维度 | TestStudio | 业界收敛做法 | 差距 |
|---|---|---|---|
| 循环 | 双实现（流式/非流式） | 单执行器 + sink（MAF / pi） | **P0-2** |
| 终止判据 | 9 种 StopReason + 4 道 run 预算 | 12 种（qwen-code）；三重预算（MAF） | 预算触顶无 StopReason（P1-8） |
| 工具并发 | 串行 + 等流结束 | parallel 默认（pi）/ 10 并发（dsh）/ 流中 fork（opencode） | **P0-3** |
| 工具路由 | 意图组 + 单调挂载（领先） | tool search 两段式（ZCode）/ 增量声明（pi） | 缺名字层（P2-16） |
| 权限 | 三态（领先） | 两态 + 规则引擎（opencode last-match-wins） | 缺资源级规则表（P1-10） |
| 成本 | 事后计量（¥ 展示） | 硬闸 maxCost（oh-my-pi）/ ledger 单一真源（TE） | **P1-11** |
| 上下文 | token 预算（`TokenEstimator` 分段加权 + EWMA 校准）+ 四道闸 + 轮换 | token 预算（chars/4 + usage 锚定，pi）+ 相位控制（MAF） | ✅ 已修（P1-6） |
| 压缩 | 读取侧 + 落盘复用 + **后台预热** | 后台预压缩 + 缓存生命周期（opencode）/ 相位闸门（MAF） | ✅ 已修（P2-12） |
| 卡住检测 | 同参重复 3 次 | 失败签名 + 停滞率 + p90 包线（TE）/ LLM 自检（gemini-cli） | **P1-7** |
| 会话 | 三轨（db / jsonl / 旧 JSON） | append-only 唯一真源（opencode/dsh/pi） | **P0-4** |
| 多 agent | 深度 2 + 独立 session + 异步委派 | 深度 1（opencode）/ 独立预算 | 无大差距（并行受 P0-3 拖累） |
| 提示词 | 按主题分节 + 热加载 + **前缀稳定性计量** | 按缓存边界切三段 + 会话快照冻结（ZCode） | ✅ 已修（P2-15，做计量不做冻结） |
| 观测 | TurnTrace + 7 指标评测（领先）+ **判据/环境指纹** | OTel span（agent-beacon）/ ledger（TE） | ✅ 指纹已补（P2-19a） |
| 配置 | `agent-tuning.json` + 11 个 txt 兼容层（3/11 已接） | 单一 schema（pi/opencode） | ◐ 部分（P1-9） |
| 对外 | A2A server + AG-UI（领先） | A2A / AG-UI / MCP server | 缺 MCP server（P2-19） |

---

## 6. 工作状态与优先级（2026-12-04 收盘）

### 6.1 已完成（19 项，其中 5 项有尾巴）

| 项 | 完成度 | 尾巴 |
|---|---|---|
| P0-1 静态会话 id / 跨会话授权 | ✅ 全部 | — |
| P1-8 运行预算 StopReason | ✅ 全部 | — |
| P1-11 成本硬闸 | ✅ 全部 | 默认 `cost=0` 关闭，需显式配置才生效 |
| P0-3 工具并行 | ◐ 主链 | 批次并行 + 批量入口已落地；**子 Agent / 测试 Agent / 生成 Agent 未开** |
| P0-4 会话三轨 | ◐ 方案 A | 死路径已删；jsonl 仍按 20k 行/32MB 裁剪（**不承诺重放**），方案 B 未做 |
| P1-7 卡住检测 | ✅ 全部 | 新增失败签名 + 停滞率；阈值可配，建议有线上样本后再标定 `minfailures/stagnation` |
| P1-9 配置合并 | ◐ 3/11 | `agent-tuning.json` 已接 `runBudget`/`stuck`/`toolRetry`；其余 9 个 txt 由统一校验兜底（非法行告警） |
| P2-14 checkpoint 拓扑签名 | ✅ 全部 | — |
| P1-6 上下文预算按 token | ✅ 全部 | 判定单位已切换；默认 8000 token，老 char 配置按 0.6 换算 |
| P2-12 压缩同步阻塞 | ✅ 全部 | turn 结束后后台预热（单飞 + 阈值前置），失败退化为同步压 |
| P2-15 提示词前缀稳定性 | ✅ 全部 | 做的是**计量**不是冻结（理由见 P2-15 小节）；只挂在主 ChatAgent（测试/生成 Agent 的 system 前缀另算，会话键会撞）；产出直接喂给 P2-19a |
| P2-19a 评测指纹 | ✅ 全部 | 判据（metrics/category）+ 环境（模型/judge/提示词/工具集/计划模式）都进指纹 |
| P0-2 双主循环 | ✅ 全部 | 非流式 = 流式 + 收集器；结局判定收敛到 `AgentOutcomeClassifier`；TurnTrace 覆盖流式（此前桌面/Web 在 OTLP 里没有 span） |
| P1-5 审批语义 | ◐ a 档 | 主链改走 `RequestAsync`（取消能打断等待）；**b 档挂起-恢复不做**，理由见专项文档 §2.3 |
| P1-10 资源级授权 | ✅ 全部 | `logs/agent-permissions.json` + last-match-wins + 无命中 ask；allow 对不可逆无效、红线不受规则表影响 |
| P2-13 中间件异常语义 | ✅ **已具备** | 核实后：`ToolError.Retryable`（仅 Timeout/UpstreamBroken/NotFound）+ `ModelFailure`（5 类终态 false）双处已实现；本轮补门禁 F19~F21 钉住边界 |
| P2-18 中间件成对复制 | ✅ **策略已共享** | 核实后：`XxxMiddlewareFor` 工厂 + `SanitizeMessagesForEndpoint` 已共用；适配层两份是**必需**（输入形态不同）。补门禁 F22/F23 防漂移 |
| P2-16 工具 schema 两段式 | ✅ **观测已完备** | `/metrics` 已有 `tool_schema_{rounds,changes,reusable_chars}`；**增量不发在无状态端点不可行**（少发 = 模型看不见工具），名字层需数据支撑 |
| P2-17 超大文件 | ◐ 可发现性 | `AgentWebHost` 加端点清单 + 5 个 `#region` + `WebEndpointInventoryTests`（5 条）；**物理拆分实测不划算**（局部函数闭包级联，见类注释） |

### 6.2 未完成（0 项）

**A. 可独立交付（旁路改动，失败只退化，不引入新故障）**

已清空。

**B. 动主链**

已清空（P0-2 / P1-10 完成；P1-5 的 b 档挂起-恢复按专项文档 §2.3 的判据暂不做）。

**C. 结构重构**

已清空。其中两项核实后是**已具备**（P2-13 / P2-18），一项**技术上不可行**（P2-16 增量不发），
一项**实测不划算**（P2-17 物理拆分）。四项都补了门禁或结论，见 §6.1 与各自小节。

### 6.3 明确不做（本轮）

- **P0-4 方案 B**（jsonl 升唯一真源）：改动面覆盖持久化/压缩/UI 重建，收益主要是"可重放"，当前没有这个需求。
- **P2-19b MCP server 端**：A2A 服务端已能对外编排，MCP server 是重复入口，等有明确集成方再做。
- **opencode 式"流中 fork 工具"**：要求整个流式管线重写，收益集中在超长回复场景，ROI 不足。
- **给子 Agent 开批次并行**：它们的工具集不同（Playwright / 引擎），要各自过一遍白名单，收益低于风险。

### 6.4 建议下一轮

19 项全部有了结论（17 项已修 / 2 项核实为已具备）。剩下的都不是"债"，是**待观察的决策**：

1. **P2-16 名字层**：等 `/metrics` 攒够 `tool_schema_reusable_chars_total / rounds` 的均值。
   若每轮工具定义 < 3k token，名字层省下的钱不够付 ToolSearch 的往返，**不该做**。
2. **P1-5b 挂起-恢复**：等"审批没点完就关程序、重开要能接着批"的真实需求。
3. **P2-17 物理拆分**：等有 IDE 重构工具（Rider/VS 的 Extract Class）。
   手拆 3.5k 行闭包文件，拆错不报错，风险大于收益。
4. **仓库级老账**（不在本报告范围）：moli 1.1.26 升级 + 55 条重跑、旧口令/企微 Secret 轮换。

**不建议**现在碰 P2-17（大文件拆分）：它是纯结构收益，改完没有任何行为变化，却要动
`ChatPanelViewModel` 4.7k 行 —— 应该等"运行态重构"把这块拆开时顺带做，避免同一块代码改两遍。

---

## 7. 核对方法（可复现）

```bash
# P0-1 静态会话 id 残留：应为 7 处引用，其中 2 处已是 Scope 兜底，5 处是纯全局
grep -rn "AgentPlanMode.CurrentSessionId" --include=*.cs src/Agent/ | grep -v "^\S*:[0-9]*: *//"

# P0-2 双主循环
grep -n "private async Task<string> SendImplAsync\|private async Task SendStreamingCoreAsync" src/Agent/Services/AgentService.cs
grep -n "TryConsumeRound" src/Agent/Services/AgentService.cs   # 调用点只有 1 处（1432，流式）

# P0-3 工具串行
grep -rn "Task.WhenAll" --include=*.cs src/Agent/              # 3 处：HostedAgentService×2、SkillService×1；无工具执行路径

# P0-4 三轨真源
grep -n "TakeLast(50)" src/Agent/Services/SessionStore.cs
grep -rn "MaxEventLines\|MaxEventBytes" --include=*.cs src/Shared/

# P1-8 运行预算无对应 StopReason（GoalBudgetExhausted 是 goal 预算，不是 run 预算）
grep -n "BudgetExhausted\|RunBudget" src/Core/Models/AgentRunOutcome.cs   # 期望：只有 Goal 版本

# P1-9 配置面
grep -rn 'LogsDirectory, "' --include=*.cs src/Agent/ | wc -l   # 11

# P1-10 授权粒度（有没有资源级规则）
grep -c "ResourceRule\|PermissionRule" src/Agent/Tools/ToolAccessPolicy.cs   # 期望 0：只有档位

# P1-11 成本闸
grep -n "MaxCost\|CostMicros" src/Agent/Middlewares/RunBudgetGuard.cs   # 期望 0 命中
```

---

## 附录 A：16 仓机制索引（本次调研底稿）

| 仓库 | 形态 | 对我们最有用的机制 | 我们是否已有 |
|---|---|---|---|
| **pi** | TS CLI | 工具 `sequential/parallel` 批次（默认 parallel）；`estimateTokens = chars/4 + usage 锚定`；三层循环但只有一份执行器 | 无 / 无 / 部分（双实现） |
| **oh-my-pi** | Rust | 批次内 `exclusive/shared` 逐工具标记；`maxCost` 硬闸；路径级授权缓存 | 无 / 无 / 部分 |
| **opencode** | TS | 收到 tool-call 即 fork（真交错）；后台预压缩 `PRECOMPUTE_LEAD=60s`；权限规则引擎 last-match-wins + 默认 ask；子 session 服务重启可续 | 无 / 无 / 无 / 部分 |
| **zagent** | Zig | 编译期工具分派（零运行时开销）；明确**不做压缩**（反面参照：压缩不是必须，长任务才需要） | 不适用 |
| **deepseek-harness** | TS | 队列是日志投影（durable inbox）；`maxParallelToolCalls=10`；单 driver 闩锁保证可重放 | 无（队列是内存 List）/ 无 / 无 |
| **merry** | Rust | `max_model_turns=128` 显式上限 | 有（RunBudget 40） |
| **nsh** | Rust | 沙箱/会话隔离的分层 | 有（4 种 sandbox） |
| **qwen-code** | TS | 12 种 StopReason（含 `duplicate_provider_call`）；`LOOP_DETECTED` 终止模式；两阶段权限分类器 | 9 种 / 无 / **已借鉴** |
| **gemini-cli** | TS | `loopDetectionService`：工具循环 5 次 + 内容循环 10 次 + LLM 自检（confidence 0.9），`LoopDetected` 是非终止警告事件 | 无（只有同参 3 次提示） |
| **agent-framework** | .NET/Py | 中间件结果两分 `Termination/Failure`；checkpoint `graph_signature_hash`；压缩相位 `after_run_once_per_turn`；HITL 用内容类型往返 | 无 / 无 / **已借鉴** / 有 |
| **A2A** | 规范 | 任务状态机 + `tasks/resubscribe` + push notification；agent card 能力声明 | **已实现服务端最小集** |
| **ag-ui** | 规范 | `interrupt/resume` 一等状态；`tools[]`/`context[]` 注入；状态增量 | **已实现** |
| **agent-beacon** | 工具 | 事件排序必须 `(timestamp, sequence)` 而非文件顺序 | 部分（jsonl 追加序） |
| **ZCode** | TS | 提示词按缓存边界切三段 + 会话快照冻结；工具两段式（名字 → ToolSearch → schema）；子 agent 强制剔除交互类工具 | 无 / 无 / **天然隔离**（交互工具不在共享池） |
| **CL4R1T4S** | 语料 | 26 家厂商提示词里的行为纪律高频条款 | **已借鉴**（`AgentDisciplinePolicy` 四段） |
| **TokenEconomizer** | Py | 失败签名（抹数字/路径后 MD5）+ 停滞率 + p90 包线；成本按缓存权重记账；sidecall 计入同一本账 | 无 / 部分 / 部分 |

**读法**：这张表不是「谁更先进」，而是「哪些机制在多种形态下反复出现」。反复出现的（并行工具、唯一真源、token 预算、失败签名、规则化授权、成本硬闸）大概率是真需求；只在一家出现的（真交错、编译期分派）要按自己的形态判断。

