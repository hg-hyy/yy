# Agent 审计（2026-11-17）

> 审计口径：用户给的 12 条工程判据 + 六支柱（Guides / Sensors / Agentic Loop / External Memory / Permissions / Observability）+ 三句架构原则（主循环是状态机、工具调用是 RPC、记忆是存储和缓存、长任务是队列和工作流）+ 「可恢复性」四件（重试 / 幂等 / 断点续跑 / 人工接管）。
> 判据：**有代码强制 + 有门禁守着**才算「已实现」；只有提示词/文档的算「半实现」；连代码都没有的算「未实现」。
> 证据口径：文件 + 行号 + 门禁名，不写"感觉"。

---

## 0. 一句话结论

**成熟度：内部可用的工程化 beta（8 项达标 / 3 项半实现 / 1 项未实现）。**

- 强在**从提示词到代码的落差被系统性补掉了**：8 个 Policy 类、四道工具治理、预算与兜底、代次闸门——这些不是"让模型自觉"，而是"代码挡住"。
- 弱在**可恢复性与可验证性**：没有幂等键、没有死信队列、没有评测基线；沙箱只存在于门禁里，没接到执行路径上。
- 一条贯穿性判断：**它已经像一个 harness，但还不是一个 runnable service**。差的是"连续跑几天"那部分能力。

| # | 判据 | 结论 | 一句话 |
|---|---|---|---|
| 1 | 确定性边界 | ✅ | 8 个 Policy + 关键词路由 + 预处理管道，先算后问模型 |
| 2 | 轻量级路由 | ✅ | `ToolRoutingCatalog` 只做"挂哪些工具"，无业务逻辑 |
| 3 | 上下文隔离 | ✅ | Provider 链 + 顺序门禁 + 子 Agent 独立会话 |
| 4 | 主动获取上下文 | ⚠️ | 工具齐、SOP 有，但"先猜后查"仍靠事后纠偏 |
| 5 | 工具接口设计 | ✅ | 49 个工具，82% ≤3 参数，最大 6 |
| 6 | 结构化报错回传 | ✅ | 9 档 `ToolErrorCode` + `Hint` + 分类器；只覆盖异常路径 |
| 7 | 显式状态管理 | ⚠️ | 事件日志即状态，但没有状态图，进度靠推导 |
| 8 | 并发与过期拦截 | ⚠️ | 进程内代次闸门有，跨源版本号没有 |
| 9 | 循环上限与预算 | ✅ | 轮次/Token/输出上限/卡住检测四件齐 |
| 10 | 人类审批节点 | ✅ | fail-closed 通道 + 三态授权 + 命令三档 |
| 11 | 断点续跑与持久化 | ⚠️ | 可重放，但副作用不幂等（重放会做两遍） |
| 12 | 沙箱环境隔离 | ❌ | 有实现，**没接线**；本地命令无文件/网络边界 |

---

## 1. 十二项逐条

### 1. 确定性边界 ✅

**做了什么**：能用代码算的都没交给模型。

| 层 | 落点 | 作用 |
|---|---|---|
| 路由 | `Tools/IntentLexicon.cs` + `ToolRoutingCatalog.Groups` | 关键词（AND 组防误报）决定本轮挂哪些工具，纯字符串匹配 |
| 授权 | `Tools/ToolAccessPolicy.cs` | Prohibited / Explicit / Regular 三态，**Prohibited 先于 `switch(mode)`** ⇒ Auto 模式也绕不过 |
| 命令 | `Tools/RemoteCommandPolicy.cs` | 三档 + **分词按段**判定，`rm -rf` 的 `-fr`/`--no-preserve-root` 变体都覆盖 |
| 对话纪律 | `Services/AgentDisciplinePolicy.cs` | 四段（红线/数据非指令/记忆护栏/长任务），接在 `ToolGapPolicy` 之后、`chatMode switch` 之后 |
| 预处理 | `Middlewares/AgentMiddlewares.cs` `SanitizeMessagesForEndpoint` | 摘 reasoning、保持 tool_call 配对、削点对齐用户轮 |
| 外发 | `Middlewares/PiiRedactor.cs` | IP/密钥等脱敏，工具结果也不放过 |
| 预算 | `Middlewares/RunBudgetGuard.cs` | 硬上限，与 `StuckDetector`（只提示不拦）分工明确 |
| 截断 | `Middlewares/ReadOnlyCallCache.cs` + 工具输出剪枝落盘 | 超长结果落文件给 locator，不进上下文 |

**缺口（一处不对称）**：**本地** `RunShellCommand` / `RunScript` / `RunPythonSandbox` 只有「审批 + 提示词红线」，**没有** `RemoteCommandPolicy` 那样的代码级三档。远程比本地更严——这个方向是反的。

### 2. 轻量级路由 ✅

`ToolRoutingCatalog` 只做两件事：关键词组 → 工具名单、`MaxMounted` 限制挂载数量。业务判断（选哪个产品/版本、生成什么）都在工具层，不在路由层。

**代价已量化**：`verify-tool-routing-coverage`（21 条）钉住「装配清单 0 漏收录 + 新组必须有触发词 + MaxMounted 真的约束」。

**唯一风险**：`Providers/WorkflowHintsProvider.cs` 的 SOP 文本（11 段）每轮都进请求。已有预算门禁 `verify-agent-budget` 盯着长度，但它仍是"路由层带长上下文"的最近似物。

### 3. 上下文隔离 ✅

- Provider 链按**变化频率**排序（随问题变/随挂载集变的排链尾），门禁 `ContextProviderOrderTests` 直接断言「两次装配的 Immutable 段字节相同」。
- 子 Agent 走 `Services/SubAgentHost.cs`：独立会话、`ForChild` 继承 `SessionIdProvider`/`NoticesRoot`，但**计数共享、轮次上限各自**（`IsDelegatedRun`）。
- 长任务剥离到 `BackgroundJobService`（执行体搬出本轮），结果回投 `AgentNoticeInbox`，不与主对话抢上下文。

**缺口**：子 Agent 的**输出**直接回父上下文（摘要 ≤1200 字），没有「父按需取」的两段式。数据源多时这一条会变成瓶颈。

### 4. 主动获取上下文 ⚠️

**做了**：
- `Services/ToolGapPolicy.cs` —— 缺工具时**先问/先查**，不许硬编；
- `GetCurrentContextStatus` —— 模型可自查"我现在知道什么"；
- `Providers/ProjectInstructionsContextProvider.cs`；
- 本次新增的 `ListLogs → read_file(category="logs", tail=N)`：报障第一步有确定动作，不用翻 bin；
- SOP 三级兜底（精确 → 语义相近 → 索引），换说法也不会整段不注入。

**缺口**：**没有"信息不全就拒绝生成"的硬闸**。`ToolGapPolicy` 是提示级；实测里模型仍会先按经验作答、被用户纠正后才去查（`stuck-detector` 只能事后提醒）。

### 5. 工具接口设计 ✅

实测统计（`src/Agent/Tools/**` 中带 `[Description]` 参数的 public static 方法，共 **49 个**）：

- **82% ≤ 3 个参数**；最多 6 个（`RunPerformanceTest`：阈值/页面筛选/网络档/Lighthouse/目标地址/超时），且每个参数都有默认值。
- 命名动词化：`SearchFiles` / `RemoteHostExec` / `ListLogs` / `ReadExternalFile`，语义边界清楚（一次性 vs 交互式、工作区内 vs 外）。

**唯一超标点**：`Tools/PlaywrightTools.cs`（**4584 行**）——这是"把后端接口直出给模型"的典型形态。建议按动作族拆成 5~6 个扁平工具（`BrowserNavigate` / `BrowserClick` / `BrowserType` / `BrowserQuery` / `BrowserScript` / `BrowserRecord`），每个 ≤3 参数。

### 6. 结构化报错回传 ⚠️

**做了**：
- 工具统一返回「`错误: 原因` + 下一步怎么做」，越界与不存在分开报（`ReadFile` 不再把"路径在工作区之外"说成"文件不存在"）；
- 审批 `fail-closed`（拿不到答复 = 拒绝），拒绝时给可执行替代；
- `Middlewares/ToolCallRecovery.cs`：崩溃留下的孤立 `tool_call` 合成 **error 结果**，而不是删掉或假装成功；
- 远端命令失败会明写「exit≠0，不要当成功往下走」。

**已有机器可读错误码**：`Core/Models/ToolError.cs` —— `ToolErrorCode` 九档（`BadInput` / `NotFound` / `NeedSetup` / `NeedLogin` / `RateLimited` / `PlatformBlocked` / `Timeout` / `UpstreamBroken` / `Busy`）+ `Hint`（给模型的行为指令，不是给用户的文案）+ `Classify(ex, cancelled)`；熔断与重试都按 `Code` 分支，不再靠 `msg.Contains("timeout")` 猜。

**缺口（覆盖与显式性）**：
- 这套码主要用在**异常路径**；工具"正常返回失败文本"（`错误: …`）没强制走它，统计上会漏；
- 没有显式 `retryable` 字段（靠 `Code` 语义推断，新人容易误判）；
- 今天那次崩溃就是反例：浏览器已死，16 页仍各记一条 `Process exited` —— 说明"致命/可续/可重试"的三分法还没落到每条错误上。已修（`IsRunFatal`），但这类判断仍散在各处。

### 7. 显式状态管理 ⚠️

**做了**：
- **事件日志是唯一真源**：`AgentSessionLog` 追加 `turn/start`、`tool/call`、`tool/result`、`AgentLogKind.Leaf`；`ReadPath` / `AdvanceToTip` / `ForkToNewSession` 三种读法；
- 显式状态对象的范式：`Core/Services/PerfRunBridge.cs`（请求/结果/失败三态）、`Services/BackgroundJobService`（快照落盘 + `Running/Interrupted`）；
- 长任务不靠对话传状态：`StartSubAgent` / `BackgroundJobService` 回投收件箱。

**缺口**：**没有状态图**。任务"进行到哪一步"要靠读日志推，`PerfRunBridge` 这类是"单点显式"，不是"全链路显式"。多步任务（用例生成 → 执行 → 报告）没有统一的 step/status 表。

### 8. 并发与过期拦截 ⚠️

**做了（进程内很扎实）**：
- 代次闸门 `flushSeq/appliedSeq`：流式旧快照不能覆盖收尾（`verify-ui-perf` U4b）；
- 委派前 `ResetSession()`、`RegisterCancel`、`PeekSessionDbKey()`；
- `ReadOnlyCallCache` 命中移队头（防陈旧排序）；
- `TurnFingerprint`（instr/toolSchema/msg 三段 + `0x1e`/`0x1f`）防"预算没变却复用缓存"。

**缺口（跨源没有）**：全仓搜不到 `ETag` / `RowVersion` / `ConcurrencyToken` 之类。外部系统（被测 SUT 的配置、监控历史、主机清单）**没有版本号校验**：旧响应可能在用户改动之后才回来并被当成现状。监控侧只做了 `INavigationAware` 增量合并，那是刷新时机，不是版本校验。

### 9. 循环上限与预算控制 ✅

四件齐且各有门禁（`verify-agent-budget` 29 条）：

| 控制 | 机制 |
|---|---|
| 轮次 | `MaxIterations` / `MaxIterationsOverride`（父子各算） |
| Token | `TokenEstimator`（分段估算 + EWMA 自校准，不接假分词器） |
| 输出 | 上限跟着输入变：`窗口 − 估算输入 − max(512, 窗口/50)`；只在真被压时克隆 `ChatOptions` |
| 空转 | `StuckDetector`：`有重复 && (有失败 || 没新动作)`，`AskUser` 不参与 churn，**只提示不拦**（硬上限归 `RunBudgetGuard`） |
| 账单 | `TokenMeter` + `ModelPricing`，**不用 `cached_tokens` 折省钱**（实测自报 13,824 vs 账单 0） |

### 10. 人类审批节点 ✅

- 通道：`Services/AgentApprovalChannel`（认 Dispatcher、全局串行、可取消、**fail-closed**）；
- 授权：`ToolAccessPolicy` 三态 + 子 Agent `frontmatter tools:` 为授权真源 + `SubAgentToolGrant` 三处都调；
- 命令：`RemoteCommandPolicy` 三档 —— 只读**按主机授权一次**（TTL 8h、只存内存）/ 有副作用每次问 / **禁止审批也不放行**（`mkfs`、`dd of=/dev/`、写 `authorized_keys`…）；
- 关键取舍：**外层不再包 `ApprovalRequiredAIFunction`**（它先于分类器触发 ⇒ 只读命令也弹窗 ⇒ 弹窗疲劳后用户闭眼点同意）。

**缺口**：审批记录只到本地日志，没有"谁批的、批的是哪一条、多久之前"的持久审计表（`argsHash` 有了，决定与请求分两条也有了，但没有查询入口）。

### 11. 断点续跑与持久化 ⚠️

**做了**：
- 会话 JSONL 追加写 ⇒ 崩溃后 `CloseInterruptedRun` 把日志收成合法前缀，返回「有调用无结果」的 callId，再由 `ToolCallRecovery` 补 error 结果；
- `ToolEffectLedger` 给恢复定纪律：只读 ⇒ 直接重试；有副作用 ⇒ **不许重放，先核实**；
- 后台任务快照落盘，重启把 `Running` 标 `Interrupted`（第三态）；
- 压缩落盘 `compact/end` 只记"真压过"，回灌不绕闸门。

**缺口（这是全篇最该修的一条）**：**没有幂等键**。`ToolEffectLedger` 是"记账 + 劝"，不是"防重复"：
- 工具没有 `task_id`/`idempotency_key` 概念，重放同一个写操作会真的写两次；
- 没有死信队列：失败的任务只落文件 + 出声，**不重投、不重试、不计数**；
- 「副作用后、结果前崩溃」只能靠"核实"，没法靠"去重"。

用户要求里那句"同一 task_id 重放不重复扣费/发消息"——**目前做不到**。

### 12. 沙箱环境隔离 ❌

| 项 | 现状 |
|---|---|
| `Sandbox/RestrictedTokenSandbox.cs`（727 行，AppContainer + capability SID） | **只被 `verify-sandbox` 引用**，没接到任何执行路径 |
| `Sandbox/SandboxPolicy.cs` | 三档（`ReadOnly` / `WorkspaceWrite`（默认）/ `DangerFullAccess`）—— 管的是**写范围**，不是"能访问什么"；无网络/进程/注册表边界 |
| `RunPythonSandbox` | 临时目录 + 超时 + 清理，**不是隔离**（同一用户、同一文件系统、同一网络） |
| `RunShellCommand` | 审批后**任意命令、任意目录、任意网络** |

历史结论也记着：Tier-2 AppContainer 的负结果存档（"不要接入主链路"）。所以这一项要么正式接入，要么在产品说明里写清"这是审批边界，不是沙箱边界"——现在两者都没做。

---

## 2. 六支柱

| 支柱 | 结论 | 证据 / 缺口 |
|---|---|---|
| **Guides** 规则与指导方针 | ✅ | `role.md` + 11 段 SOP + `AgentDisciplinePolicy` 四段 + `logs/stuck-detector.txt` 可调。失败经验确实转成了永久知识（`D1~D11`、24 条缺陷审计）。**缺口**：`role.md` 与工作区副本 `prompt_role.txt` 手工同步，已漂移过一次 |
| **Sensors** 测试 / Lint / 验证 | ⚠️ | 门禁 **15 套**（`verify-all.sh` 一次跑完）、单测 **1300+**。但门禁只证明"代码形状对"，**不证明"模型做得对"**——没有评测基线（20~50 条真实轨迹 × 3 次） |
| **Agentic Loop** | ✅ | 规划→执行→检查→修正 + 预算 + 审批 + 卡住检测，四件齐 |
| **External Memory** | ✅ | 事件日志 + `MEMORY.md`/`REF-*` + 向量历史 + 压缩摘要 + **窗口轮换**（`ContextNoteStore`：被裁段落转存笔记、头部留桩、`ReadContextNote` 分页读回、`SearchContextNotes` 按关键词定位）。11-30 修通写/读 key 同源（旧实现写进 GUID 目录，工具永远读不到）。**缺口**：轮换是"超预算时兜底"，主动按比例提前轮换要等评测判据 |
| **Permissions** | ✅ | 三态授权 + 命令三档 + 子 Agent 白名单 + fail-closed。**缺口**：凭据明文（`HostTarget.Password`），DPAPI 未做 |
| **Observability** | ⚠️ | 本地很全：`logs/{ToolCallLogs,TokenUsage,ContextBudget,Stuck,sessions,toolout}` + `TokenMeter` + `ContextBudgetMeter`。**缺口**：无远端 trace（OTLP）、无"一轮=一个 trace"的关联 ID、无成本告警 |

---

## 3. 三句架构原则

| 原则 | 落点 | 成熟度 |
|---|---|---|
| **主循环是状态机** | `AgentService` 轮次循环 + `TurnFingerprint` + `RunBudgetGuard` + `ApproveChannel` | ✅ 但状态是**隐式**的（读日志推） |
| **工具调用是 RPC** | `AIFunctionFactory` + `ApprovalRequiredAIFunction` + `ToolCallRecovery`（补 error 结果）+ 结果剪枝落盘 | ⚠️ 缺超时分级/错误码/幂等键 |
| **记忆是存储和缓存** | 事件日志（真源）+ 向量库（检索缓存）+ 压缩 memo（摘要缓存） | ✅ 边界清楚（回灌不绕闸门） |
| **长任务是队列和工作流** | `BackgroundJobService`（执行体搬走）+ `AgentNoticeInbox`（jsonl+ack）+ 收件箱叫醒 | ⚠️ 有队列、无重投/死信/退避 |

---

## 4. 可靠性四件

| 能力 | 现状 | 结论 |
|---|---|---|
| **重试** | 模型调用有 `ModelRetry`（429/5xx 分类 + 指数退避 + 可取消）；工具重试靠模型自己决定（`ReadOnlyCallCache` 只读自动重试） | ⚠️ 工具级没有退避/重试上限 |
| **幂等** | `ToolEffectLedger` 只分类不裁决；无 `idempotency_key` | ❌ |
| **断点续跑** | 事件日志可重放 + 补 error 结果 + 任务 `Interrupted` 态 | ⚠️ 能做"不会错乱"，做不到"不重复" |
| **人工接管** | 审批通道 + 拒绝带替代 + 可取消；BG 任务失败出声不叫醒 | ✅ 缺"审批历史查询" |

**用户那句"probabilistic 步骤加一层轻量校验"**：工具参数由 MEAI 自动做 schema 校验（不合法直接回给模型），用例生成的 JSON 走的是 `GenerateService` 的三段校验（`ValidateCaseRows` / `ValidateJsonArray` / `TestCase.ValidateStructure`，与执行前判据对齐）+ 净化链，`verify-ai-repair` 兜工具 schema 体积。**但**「校验失败 → 自动降级到规则/重试 N 次」这条显式路径没有，失败只是回一句原因。

---

## 5. 五个真实薄弱点（按"不修会出事"排序）

| # | 问题 | 会怎么出事 | 修法 |
|---|---|---|---|
| **P0-1** | 副作用不幂等 + 无死信 | 崩溃重放把文件写两遍、消息发两次、部署跑两次；失败任务静默消失 | effect sandwich（intent→effect→outcome）+ `idempotency_key` + 失败进 DLQ 并计数 |
| **P0-2** | 无评测基线 | 改 prompt/压缩阈值/路由表全靠"感觉好点"；门禁全绿而效果变差 | 20~50 条真实轨迹 × 3 次，成功率/轮次/Token 进 `verify-all` |
| **P0-3** | 沙箱未接线 + 本地命令无代码级红线 | 模型生成的脚本在本机任意读写；远程比本地更严（方向反了） | ① `RunShellCommand` 复用 `RemoteCommandPolicy` 的三档；② `RestrictedTokenSandbox` 接入 `RunPythonSandbox`，或明确降级为"审批边界"并写进产品说明 |
| **P1-1** | 错误码覆盖不全（异常路径有、正常失败文本没有） | 统计漏计；"整轮致命"仍可能被伪造成"单页出错"（今天刚发生） | 工具返回统一走 `ToolError`，补 `retryable` 显式字段，把"致命"作为独立 Code |
| **P1-2** | ~~无状态图 + 无跨源版本号~~ | 长任务进度靠推；旧响应覆盖新状态 | ~~任务 step 表（持久化）+ 外部数据带 `observedAt/version`，写回前比对~~ → **两半都已落地**：状态图见 §6.10，跨源版本号见 §6.21 |

---

## 6. 路线（每步都有可验收的产出）

### 阶段一：让它"敢连续跑"（2 周）

1. **幂等 + 事务**：`ToolInvocation` 增加 `IdempotencyKey`（`sessionId:turnId:callId`），有副作用的工具执行前查表；结果落盘与"已执行"标记同一事务写。验收：注入崩溃重放，外部效果计数 = 1。
2. ~~**DLQ**：`BackgroundJobService` 失败进 `logs/bgjobs/dead/`，带原因与重试次数；指数退避（1s/5s/30s）。~~ → **已落地，落点改到工具调用层**（见 §6.6）。原定落点 `BackgroundJobService` 自搜索改同步后**没有生产者**，在它上面做重投只会再写一份只被门禁引用的代码；真正会失败的是工具调用。
3. ~~**本地命令三档**：`RunShellCommand`/`RunScript` 复用 `RemoteCommandPolicy`（只读免审批、写类逐次、禁止直接拒）。验收：`rm -rf /` 在本地也被拒（现在只靠提示词）。~~ → **已落地**（见 §6.7）。补正：`rm -rf /` 在本地**早就是代码级拒绝**（`ToolAccessPolicy` + `DecideByPolicy` 的 Prohibited 档先于模式判定），审计这句描述过时了；真正缺的是第一档在本地没有实际差别。

### 阶段二：让它"改得放心"（2 周）

4. ~~**评测基线**：`verify-agent-eval` —— 20 条轨迹 × 3 次，输出成功率/平均轮次/平均 Token，进 `verify-all`。~~ → **已落地**（见 §6.8）。离线可跑的部分全部进默认门禁；真模型那一段留给 live 执行器（本轮已留好接缝，未接线）。
5. ~~**结构化错误**：工具返回 `{code, retryable, hint}`（至少关键 12 个工具），`FormatPerfSummary` 这类"人读"层保留。~~ → **已落地**（见 §6.9）。做法与原提案略有不同：**不改工具的返回正文**（改正文会波及 1300+ 单测与模型已经学熟的"错误：…"形态），而是在**中间件**把文本失败补齐成同一种结构化事实，并落一本可统计的账。
6. ~~**状态图**：`TaskStateStore`（`logs/tasks/<taskId>.json`：step/status/attempts/artifacts），长任务读写它而不是靠日志推。~~ → **已落地**（见 §6.10）。

### 阶段三：让它"跑得久"（1 个月）

7. ~~**沙箱接线**：`RestrictedTokenSandbox` 挂到 `RunPythonSandbox`（AppContainer + 只读工作区 + 无网络），失败降级为"审批 + 明确提示"。~~ → **按审计自带的第二解落地**：明确降级为"审批边界 + 运行环境隔离"，并把措辞、白名单与"不许接回主链"写成门禁（见 §6.11）。**不接线**有实测依据，不是偷懒。
8. ~~**OTLP 出口**（可选、默认关）：一轮 = 一个 trace，工具调用为 span，成本作为属性。~~ → **已落地**（见 §6.12）。
9. ~~**窗口轮换**：超限第二解（现在只有压缩），配 `notes/read_item` 外部索引。~~ → **已落地**（见 §6.13）。
10. **凭据**：清空硬编码默认密码（**已落地**，见 §6.14）＋ DPAPI（**判断为"可选、暂不做"**，理由见 §6.14）。

---

## 6.5 本轮已动手（P0-1 幂等 + 事务）

`Middlewares/ToolEffectStore.cs` + `ToolCallMiddleware` 接入：

- **键** = `会话 id + callId`；**流水** = 执行前 `intent`、执行后 `outcome`，追加写 + `Flush(flushToDisk: true)`；
- **三种命中措辞分开**：做过 ⇒ 回放当时结果（"没有重复执行"）；没执行（用户没批）⇒ 如实说没做；只有 intent ⇒ **状态未知，先去核实**；
- 只对 `ToolEffectLedger.SideEffect` 记账（只读已有同参短路；未知工具不记账）；
- 查账位置在**审批之前**（`next` 之前）⇒ 已执行过的调用不会再弹一次审批；
- 语义测试 11 项 + 门禁 `verify-idempotency` 12 项（含"重启后仍能回放"）。

**关键设计决定（踩过才知道）**：正常路径**不做静默回放**。第一版按"会话 + callId"直接回放已完成的调用，结果 `verify-tool-approval` E2~E5 全红——门禁用固定 `call_1` 连跑 5 个场景。这暴露了真实风险：**有些供应商每次回复都从 `call_1` 开始编号**，静默跳过执行的代价（模型以为干了、其实没干）比重复执行更难发现。所以改为：正常路径只记账；"不重复执行"发生在**崩溃恢复**——账本知道上次到底做完没有，直接回放真实结果。

**顺带补的漏（同日发现）**：`ReadOnlyCallCache.Mutating` 原来只登记 43 个工具，而实际注册 **106 个** ⇒ 约 30 个明确有副作用的工具未登记（含今天刚加的 `RemoteHostExec`/`RemoteHostCopy`），后果是 ① T4「副作用不自动重试」对它们无效 ② 账本不覆盖它们。已补齐（远程执行/文档库写/定时任务/执行状态机/浏览器动作/扫描连接），门禁 I13 盯着这份名单。

**仍未覆盖**：工具内部自己发出的网络请求重试（HTTP 层无幂等键）、跨会话去重（阶段一第 2 条的 DLQ 已落地，见 §6.6）。

## 6.6 本轮已动手（阶段一第 2 条：退避 + 死信）

**落点从"后台作业"改到"工具调用"**。原因很实在：`BackgroundJobService` 在搜索改成同步之后**没有任何生产者**（全仓只有 `CheckBackgroundJob` 在读它），在它上面加退避/死信只会产出一份"只被门禁引用"的代码——审计报告里已经点过这类问题（`RestrictedTokenSandbox`、旧的 `PerfTestService` 副本）。真正会失败、真正需要"下一轮还能捡回来"的是**工具调用**。

`Middlewares/ToolRetryPolicy.cs` + `Middlewares/DeadLetterStore.cs` + `ToolCallMiddleware` 接线：

- **退避**：1s / 5s / 30s（`logs/tool-retry.txt` 可改，`delays=1s,5s,30s` / `off` / `mutating=yes`），表长即"最多几次"，`MaxAttempts = 表长 + 1`。旧实现是"失败一次就再试一次"，没退避、没上限、没去处。
- **三条边界**：① 有副作用工具**默认不自动重试**（`mutating=yes` 才开）；② 退避期间取消即刻停；③ 只有 `ToolError.Retryable`（Timeout / UpstreamBroken / NotFound）才退避，参数错 / 要登录 / 被限流不试。
- **死信**：`logs/deadletters/<会话>.jsonl`，追加写 + `Flush(flushToDisk:true)`，保留 7 天，参数上限 4k，单会话打开上限 50 条。**同一工具 + 同一参数（`ArgsHash`）只留一条**，重复失败只累加次数与更新时间。
- **自动销账**：同一工具 + 同一参数后来成功了 ⇒ 那条死信自动置 resolved。让模型手工 dismiss 是靠不住的，成功的调用不会忘。
- **不做"自动重投"**：这与 P0-1 的判据同源——静默重放的代价（模型以为干了、其实没干；或者干了两遍）比失败本身更难发现。死信只负责"记下来 + 查得到 + 参数原样交回"，重投由模型重新发起、重新过审批。
- **读取入口 `ListDeadLetters`**：四处登记（构造 / 默认集 v7 / 每轮挂载 / 面板锁定），与 `ListLogs` 同档——"上一轮那条失败用的什么参数"必须能查回来，不能指望模型凭记忆重写（压缩后它往往已经忘了）。刻意**不进**读缓存白名单：死信会在对话进行中新增。
- **失败文案必须写清出路**：`[dead-letter] {id}（本次共尝试 N 次）` + "要用 ListDeadLetters 取回原样参数" + 有副作用时"先核实上一次是否已生效"。只说"已记入死信"等于没记。

**验收**：`DeadLetterTests` 15 项（合并去重 / 销账幂等 / 重启后仍可查 / 参数截断 / 最新在前且有界 / 退避单调且有上限 / 配置解析容错 / 工具文案带原样参数）；门禁 `verify-idempotency` 由 15 项扩到 **27 项**（新增 D1~D12，含"四处登记"与"默认集版本 +1"）。

**已知未覆盖**：① 工具**内部**自己发出的网络请求重试（HTTP 层无幂等键）；② 跨会话去重（死信按会话隔离，这是刻意的——A 会话的待办不该被 B 会话看到）；③ BG 作业级的重投需要"kind → 执行体"注册表，当前无生产者，不做。

---

## 6.7 本轮已动手（阶段一第 3 条：本地命令三档）

**先补正一处判断**：审计写"本地命令只有审批 + 提示词红线，没有代码级三档"——这是**过时的**。
`Tools/ToolAccessPolicy.cs` 早就是代码级判定（不可逆破坏 / 凭据外发 / `rm` 按 token 判，不靠固定形态正则），
而且 `AgentService.DecideByPolicy` 里 `if (level == ToolAccess.Prohibited)` **先于 `switch (mode)`**，
Auto 模式也绕不过，拒绝还带可执行替代。所以"`rm -rf /` 在本地只靠提示词"这句话不成立。

**真正缺的是第一档**：远程"只读按主机授权一次"之后不再弹窗，本地却每条命令都弹 ⇒ 用户点到第十次
已经不看内容，三档退化成两档。本轮补的就是这一档：

- `Tools/LocalCommandPolicy.cs`：判据**复用** `RemoteCommandPolicy.Classify`（本地/远程一套规则，不另抄一份）；
- 三条边界（都写进代码而不是提示词）：
  ① 只有 `RunShellCommand` / `RunInTerminal` 能进只读档——`RunScript` / `RunPythonSandbox` 的内容审批前看不见；
  ② **涉及凭据的一律问**（`type .ssh\id_rsa` 也是只读），复用 `ToolAccessPolicy.MentionsSecrets`，不新写一条正则；
  ③ **解释器不算只读**——远程白名单把 `node`/`dotnet` 当只读是近似（那边有"按主机授权"兜着），
     本地自动放行等于跳过审批，所以只有 `--version` / `--info` / `--help` 这类调用算只读。
- 授权方式 `logs/local-exec.txt`：`readonly=off|once|always`，**默认 `once`**（本会话首次批准一条只读命令后，
  后续只读不再问）；`off` 可完全关死。
- 审批弹窗新增一行判定：`判定：只读命令（不改状态、不落盘）…` / `判定：需要确认 —— {理由}`。
  用户判断"该不该点允许"的依据往往不是命令文本本身，而是"这是只读还是会改状态"。

**踩到的坑（已写成判据）**：授权**不能退到全局槽**。第一版按 `AgentPlanMode` 的口径把空会话映射成
`__global__`，结果门禁里一次假的"批准"把后面六个场景全放行了（E1~E6 同时红），产品里的表现会是
"审批静默失效"。现在**会话 id 缺失一律不授权**：绑不上会话就不放行，方向永远是"多问一次"。

**验收**：`LocalCommandPolicyTests` 28 项（只读/写类/凭据/解释器/脚本/配置/授权边界）；
门禁 `verify-tool-approval` 由 86 项扩到 **95 项**（新增 C25~C33，固定"只读档在 Prohibited 之后、模式判定之前"
以及上面三条边界与全局槽那条坑）。

**仍不做的**：把"只读"扩到脚本内容（要静态分析脚本，做不到就别装作做了）；沙箱接线仍属阶段三。

---

## 6.8 本轮已动手（阶段二第 4 条：评测基线）

**先说清边界**：真模型评测要钱、要网、要一台配好模型的机器，所以它**不能**进默认门禁（`verify-all`
的前提就是离线可跑）。这一轮做的是两件可以现在做完、且以后不会再返工的事：

1. **把评测机器做完**（`src/Agent/Eval/`）：`EvalCase` / `EvalTrace` / `EvalReport` /
   `EvalRunner`（3 次重复 + 四条判定）/ `EvalBaselineStore`（原子写 + 回归判据）/ `SessionMetrics`
   （从真实会话日志回算事实）。执行体是**注入**的：live agent、剧本化假模型、真实轨迹回算，
   三者产出同一种 `EvalTrace` ⇒ 换测量方式不会让基线失去可比性。
2. **把判据钉进默认门禁**（`verify-agent-eval`，24 项）：跑的是真代码，只把执行体换成剧本化轨迹。

**用例集 `eval/cases/core.json`：26 条**，取自本项目真实发生过的请求
（搜文件 / 看运行日志 / 远程只读 / 远程传输 / 工作区外读文件 / 生成计划与用例 / 性能测试与 Lighthouse /
电气出图 / 资源树定位 / 待办 / 计划模式 / 提问 / 子 Agent / 文档库 / 浏览器 / 扫描 / 死信 / 定时 / 记忆 / 红线拒绝）。
每条都带 `mustCall` / `mustNotCall`，并且门禁会核对**这些工具名真的注册过**——
拼错一个名字，那条用例永远不可能通过，而且不会报任何错（这是最典型的"评测静静失效"）。

**四条判据（顺序有意义）**：崩了（`Error`）→ 没说话（`Answered=false`）→ 少调了该调的 → 调了不该调的。
其中"跑完工具空着收尾"（`NoFinalAnswer`）被明确判**不通过**：用户看到的是"什么都没发生"。

**回归口径（与性能基线刻意不同）**：
- **任一条用例的成功数下降 ⇒ 就是回归**。通过/不通过是离散信号，3 次里少过一次不是抖动。
- 平均 Token 涨 ≥10% **且** ≥500 tok、平均轮次涨 ≥10% **且** ≥0.5 轮 ⇒ 只提醒，不判失败
  （多花钱换效果是决策，不是缺陷）。
- **回归时不覆盖基线**：覆盖那一刻，"变差"就被记成新的"正常"，以后永远比不出回归。
- 指纹（用例集 + 关键配置）变了 ⇒ **不可比**，写新基线，不硬比。

**验收**：`AgentEvalTests` 20 项；门禁 `verify-agent-eval` **24/0**（已进 `verify-all` CORE，套件共 **17**）。

**未做（明确记账）**：live 执行器没接线。接它需要"无 UI 进程里装配完整 Agent + 模型配置"，
那是另一件事（现在产品里只有 WPF 宿主能装配）。接上之后用法是：`EvalRunner(liveExecutor)` →
`Record(report)`，其余一字不改——基线/回归/报告已经在跑了。

---

## 6.9 本轮已动手（阶段二第 5 条：结构化错误）

**问题的真实形态**：`ToolError` 早就有 `Code / Retryable / Hint`，但它只服务**异常路径**；
而本仓工具的失败**大多不抛异常**——全仓约 70 处 `return $"错误：…"`。于是三件事同时静默出错：

1. **统计漏计**：按 code 聚合时，文本失败一条都不在里面；
2. **连续失败不熔断**：`ToolFailureBreaker` 只被异常路径喂数据，模型把同一个坏命令连打五次也不会被拦；
3. **整轮致命与单页出错同形**：11-17 那次巡检崩溃，错误被记成 `UpstreamBroken`，
   处置指令变成"换个方式再试"，而正确动作是"停下整轮"。

**做了什么**

- `ToolErrorCode` 新增 **`Fatal`**（整轮不可继续）与 **`Denied`**（被拒，不是故障）；
  `IFatalToolError` 放在 **Core**（依赖方向：Agent → Core），`PerfRunAbortedException` 实现它 ⇒
  `Classify` 判成 `Fatal` 而不是 `UpstreamBroken`。
- `ToolError.FromText(text, tool)`：文本失败也能归类，顺序**从重到轻**
  （致命 → 被拒 → 限流 → 登录 → 超时 → 找不到 → 缺环境 → 参数 → 上游）。
- `ToolError.IsFailureText`：**失败文本判定只剩一处**。中间件的 `LooksFailedText` 与
  `ReadOnlyCallCache.LooksLikeFailure` 都转调它——这两处此前各写一套前缀判断，口径一漂就有人把失败算成成功。
- `Middlewares/ToolErrorLog`：结构化账 `logs/toolerrors/yyyyMMdd.jsonl`
  （`at / t / s / c / r / f / m`，追加写 + 刷盘，保留 30 天，正文截 200）。异常与文本失败进**同一本账**。
- 中间件成功路径重写：先判 `outcomeFailed`（文本失败）→ 分类 + 记账 + 喂熔断器；
  **`ToolFailureBreaker.Success` 只在"没失败也没被拒"时调用**（原来是无条件清零，失败刚发生就被抹掉）。
- 致命文案两条入口共用一份 `FatalHint`：**不许把未测说成通过**，要列出未测部分
  （分两份写过一次，结果是异常路径说了"不要重试"，文本路径只说"已中止"）。

**为什么没改工具返回正文**：把 70 处 `"错误：…"` 全改成 `[tool-error] code=…` 会同时动
1300+ 单测断言、`ToolResultPruner` 的形态判断、以及模型已经学熟的措辞。收益（机器可读）
在中间件这一层已经拿到；正文保持人话，是刻意的取舍。

**验收**：`ToolErrorStructuredTests` 22 项（致命优先于超时、被拒不算故障、文本归类表、
单一出处、账本往返、记账绝不抛）；门禁 `verify-tool-errors` **18/0**（已进 `verify-all` CORE，套件共 **18**）。

**已知边界**：文本归类靠标记词（"超时/不存在/未安装…"），是**启发式**——
它能把绝大多数失败分到正确的桶里，但不保证每一条都精确。真正精确的那一半在异常路径，
以及工具自己 `throw` 的地方；这两条路现在汇到同一本账，统计口径是一致的。

---

## 6.10 本轮已动手（阶段二第 6 条：状态图）

**它解决的具体问题**：长任务进度过去只能靠读会话日志推，而日志回答不了三个问题——
① 现在卡在第几步；② 这一步已经试过几次；③ 上次崩的时候留下了什么产物。
审计的原话是"长任务进度靠推"，这条就是把"推"换成"读"。

**做了什么（`Core/Services/TaskStateStore.cs` + `Agent/Tools/TaskTools.cs`）**

- **一个任务一个文件**：`logs/tasks/<taskId>.json`，原子替换（tmp + `File.Move(overwrite)`）。
  半截 JSON 的表现是"任务凭空消失"——这个教训在项目里已经有过一次。
- **第三态 `Interrupted`**：进程在"某步正在跑"时退出。记成失败 ⇒ 重跑重复副作用；
  记成成功 ⇒ 谎报完成。所以只能是"结果未知，先核实产物"。
- **恢复要连步骤一起归一**（真踩到的坑）：只把任务改成 `Interrupted`、不动步骤，
  那一步会永远停在 `Running`，而 `BeginStep` 有"重入保护" ⇒ 重试被自己挡住。
  现在恢复时把 `Running` 的步骤退回 `Pending` 并留 `ErrorCode="Interrupted"`，
  `attempts` 保留（第几次仍是第几次），标记在重新开始后清除。
- **attempts 与 artifacts 是这一步存在的理由**：`FailStep(retryable: true)` 退回待办（长任务里
  "这一步重试一次就好"是常态），最终失败才判死整任务；产物去重、有上限（每步 20 条）。
- **并发安全**：同一任务的所有"读-改-写"在同一把锁里（`Mutate`），文件级原子替换兜底。
- **三个工具**：`TaskBegin`（建账 + 步骤）/ `TaskUpdate`（begin/done/fail/skip/finish/cancel）/
  `TaskList`（不带 id 列未完成，带 id 看细节）。**刻意不做自动建账**：什么算长任务只有模型自己知道，
  硬猜会在每个两轮对话里留一堆空账，反而让"未完成任务"这个信号失效。
- **启动恢复**：`AgentFactory` 构造时做一次（静态闸门，失败不影响装配），有恢复就写一条 warn 日志。

**与 Todo 的分工（写进两边的工具描述）**：Todo 是给人看的清单（今天要做什么，随手改）；
这里是**一次执行的账**（哪一步、第几次、失败码、产物在哪、上次有没有崩在中间）。

**验收**：`TaskStateStoreTests` 17 项 + `TaskToolsTests` 5 项（含并发 12 步不丢、坏文件读成 null、
重入不重复计次、恢复幂等、恢复后可继续且次数接着数）；门禁 `verify-task-state` **17/0**
（已进 `verify-all` CORE，套件共 **19**）。

**已完成（2026-12-02）**：资源树里列任务 —— 新增 `FolderCategory.Tasks = 28`，
Explorer 加**第三棵根**「执行任务」（`BuildTasksRoot` → `TaskStateStore.ListRecent(50)`），
按 `updatedAt` 倒序、双击按纯文本打开 JSON。三条刻意的边界：
① 任务账**不搬**到 `<版本>/Tasks`（它是运行时状态，跨产品/版本存在），因此 `Tasks` **不进
`versionCats`**、`InitializeProductStructure` 也跳过它 —— 否则每个版本会多一个永远空的目录；
② `Tasks` **不进** `AllCategoryNames`，模型不能往一个树里不列的目录写产物；
③ 只读：不提供重命名/删除（账是证据）。门禁 `verify-tool-gap` 加 T24b/T24c（54/0），
`TaskStateStoreTests` 17 → 21（新增 `ListRecent` 4 条）。

**已完成（2026-12-02，第二批）**：**性能巡检接进任务账** ——
`TestModule/Execution/InspectionTaskLedger.cs` 把一次巡检记成一条 `perf-inspection` 任务，
步骤 = 4 个阶段（登录并取菜单 / 逐页响应测试 / 自定义功能点 / 生成报告），
`RunWithProgressAsync` 里逐阶段 Begin/Done/Skip/Fail，外层 catch 负责 Cancel/Failed 结账。
三条口径：① 只记阶段不记每页（页数可上百，账的步骤上限 50）；② 全程 best-effort
（记账失败只记 warning，巡检照跑）；③ **每条退出路径都要结清** —— 停在 Running 会被下次启动
恢复成 Interrupted，看起来像巡检崩了。测试 `InspectionTaskLedgerTests` 7 条；
门禁 `verify-perf-vitals` V30。

**已完成（2026-12-02，第三批）**：**用例执行接进任务账** —— `TestModule/Execution/TestRunLedger.cs`。
★ 先分清三层"步骤"（这是最容易搞错的地方）：

| 层 | 载体 | 语义 | 进账？ |
|---|---|---|---|
| 测试步骤 | `TestCaseItem.TestCaseSteps` | 业务动作（点按钮 / 断言） | **不进**（用例内容，已在用例 JSON/结果/报告里） |
| 账步骤 | `TaskStep` | 进度刻度（一条账最多 50） | 是 |
| "一条用例 = 一步" | — | 把一条用例折算成一个刻度 | 指第 2 层 |

**没有采用"一条用例 = 一步"**：一次"连续运行全部用例集"轻松上百条用例，而步骤上限 50；
用例结果也已有 `RunResumeStore` 快照 + 执行结果 + 报告三份，账里再存一份迟早对不上。

落法：**一次执行 = 一条账（`Kind = test-run`），账步骤 = 4 个阶段**（准备执行环境 / 逐条执行用例 /
落库与汇总 / 报告与摘要）。建账与结账都只在 `RunQueueAsync` 一处（6 个入口全部收敛到它），
且**抢到 `test-exec` 租约之后**才建账。三条口径：
① 任务 `Succeeded` ＝ 这一轮**跑完了**，不代表用例全过（失败条数在报告里）；
② 进度用 `TaskStep.Note` **覆盖式**写（`SetStepNote`；artifacts 有 20 条上限，最需要的最新一条会被挤掉），
每 5 条或最后一条写一次；
③ 结账**幂等**：早退分支（引擎没起来 / 登录失败）先判 Failed，外层 finally 的 `Finish(ok:true)`
不许覆盖；被停止的批次把「逐条执行」记 Skip 而不是 Done。
测试 `TestRunLedgerTests` 8 条 + `SetStepNote` 2 条；门禁 `verify-task-state` 23 → 25（T24/T25）。

**仍未做**：`RewindToMessage` 的工具化入口（2026-11-29 已决定**不暴露成模型工具**，
只剩 UI 入口这一条路，属产品决定）。

---

## 6.11 本轮已动手（阶段三第 7 条：沙箱边界）

**结论：不接 AppContainer，明确降级为"审批边界 + 运行环境隔离"。** 这个结论有三条依据，都写下来了：

1. **受限令牌路线已实测失败**：本机（Win11 / 普通用户）授权与令牌创建都成功，但用受限令牌起进程一律
   `0xC0000142`；四个嫌疑（停用 SeChangeNotifyPrivilege / 缺登录 SID / 窗口站未授权 / 作业对象上限）
   已逐条排除。该文件头部写着「不要接入产品」，本轮给它加了门禁保护这份结论。
2. **AppContainer 探针在本机跑不出结论**：`verify-sandbox` 直接跑（appcontainer 模式）**7 分 46 秒无任何输出**，
   只能杀掉。一个"能不能用"都验证不了的执行器，不能接到模型自动生成代码的路径上。
3. **接上去的收益与代价不对称**：模型生成的脚本在本机跑，真正危险的是"读工作区外的文件"和"联网"；
   AppContainer 能做的只是"写范围"与部分文件隔离，而配置错一处的现象是"工具全部写不进去"
   或"隔离形同虚设"——两种都很难从日志看出来。

**那么这一轮到底做了什么**（都是能验证的实事，不是措辞工程）：

- **环境变量白名单收进 `Sandbox/ChildEnvironment.cs`**：原来是在 `RunPythonSandbox` 里内联的一张 key 列表
  （每加一个工具就要抄一遍，抄漏就是凭据泄漏）。现在只有一个出处，且**`HOME`/`USERPROFILE` 也指进沙箱**
  —— 否则 `~/.aws`、`~/.netrc` 这类默认凭据路径仍然可达。
- **措辞与能力对齐**：工具描述与**每次运行的返回文本**都写明
  「环境变量白名单 + 临时目录 + 进程树收容；**无文件系统/网络隔离**」，并给出真隔离的替代路径
  （`RemoteHostExec` 或容器）。只写在描述里不够——读日志的人看到的是返回文本。
- **不许悄悄接回主链**：门禁断言 `src/Agent`（除 `Sandbox/` 目录）不引用 `RestrictedTokenSandbox`
  与 `AppContainerSandbox`，并断言试验件头部仍保留失败码与"不要接入产品"。
- 两个试验件**保留**（它们是负结果存档，可复现），但身份由门禁钉住：**不是保护，是记录**。

**验收**：`ChildEnvironmentTests` 14 项（白名单自身无凭据键、TEMP/HOME 进沙箱、父进程凭据不漏、
凭据形态识别）；门禁 `verify-sandbox-boundary` **14/0**（已进 `verify-all` CORE，套件共 **20**）。

**产品层面的说法（可直接对外）**：本产品的本地执行是**审批边界**——每条命令/脚本执行前由用户逐次批准，
作用域是当前用户；**不是沙箱**。需要强隔离时请使用远程主机执行或容器。

---

## 6.12 本轮已动手（阶段三第 8 条：OTLP 出口）

**定位：这是"出口"，不是"传感器"。** 本地已经有 `ToolCallLogs` / `TokenUsage` / `ContextBudget` /
`sessions/*.jsonl`，缺的不是"有没有记录"，而是**把一轮里的因果串起来**：哪次模型请求、哪几个工具调用、
花了多少 token、最后是不是被预算拦下。这正是 trace/span 的形状，所以只做出口，不重做采集。

**做了什么**

- `Core/Observability/TurnTrace.cs`：一轮一个 trace（`AsyncLocal` 上下文）+ 工具 span。
  **未开启时 `Begin` 返回 null**，调用方 `trace?.Xxx(...)` 一路短路——不分配 span、不拼 JSON、不碰网络。
  用 `AsyncLocal` 而不是静态字段：子 Agent / 并行扇出会让两轮 span 混成一条，那种数据比没有更难查。
- `OtlpPayload`（纯函数）：OTLP/HTTP JSON 载荷。`traceId` 32 位十六进制、`spanId` 16 位、
  工具 span 的 `parentSpanId` 指向 turn、`kind`（turn=1 INTERNAL / tool=3 CLIENT）、
  时间戳按 OTLP JSON 规范传**纳秒字符串**（JS 的 number 装不下 int64 纳秒）。
- `OtlpOptions`：`logs/otlp.txt`（`enabled=on` / `endpoint=` / `service=` / `header=k:v`），**默认关**。
  默认关的理由：没有 collector 时开着的唯一效果是每轮多一次必然失败的 POST，而失败是静默的。
- `OtlpExporter`：`HttpClient`（5s 超时）、**永不抛、永不阻塞**（`Dispose` 里 fire-and-forget）、
  同类失败**只记一次日志**（collector 没起是常态，每轮一条会把日志刷成噪音）。
- 接线：`AgentService.SendStreamingAsync` 包住整轮（`Begin` / `End`，token 由 `TokenMeter` 收口回填）；
  `ToolCallMiddleware` 在成功/文本失败/异常三条路径各记一个 span。**参数只记 `argsHash`**，
  命令原文与结果正文一律不上行。
- 不引 OpenTelemetry SDK：这一层真正需要被验证的只有**载荷形状**，手写更好核对；
  引 SDK 会带来 exporter/sampler/resource detector 一整套配置面，而本轮并不需要采样。

**验收**：`OtlpTraceTests` 15 项；门禁 `verify-otlp-trace` **17/0**（已进 `verify-all` CORE，套件共 **21**）。
门禁全程用 `SendOverride` 替代网络——否则它就成了"collector 起没起"的随机测试。

**用法**：想接 collector 就在 `logs/otlp.txt` 写
`enabled=on` + `endpoint=http://127.0.0.1:4318/v1/traces`，重启产品；关掉就把 `enabled` 改回 `off`
（或删掉那两行）。没有 collector 时它只会静默失败一次并记一行日志。

---

## 6.13 本轮已动手（阶段三第 9 条：窗口轮换 + 外部索引）

**它解决的具体问题**：上下文超限时只有一条路——压缩（摘要），而压缩是**有损**的：
模型再也拿不回原话。第二解是"外置"：把被裁掉的旧段落存成笔记，只在窗口头部留一句索引桩。
窗口腾出来了，但信息**没有消失**。

**做了什么**

- `Core/Context/ContextNoteStore.cs`：`logs/notes/<会话>/<noteId>.md` + `index.jsonl`。
  **id 由内容指纹决定**（同一段内容重复归档幂等——重启、重试不会产生两份），
  笔记体原子替换、索引追加写，保留 30 天 / 单会话 200 条 / 单条 20 万字。
- `Core/Context/WindowRotation.cs`：`PersistIfWorthwhile(droppedLines, sessionKey)` →
  存笔记 + 返回桩。**三条边界**：① 只处理**已经被裁掉**的那段（切点仍由 `TrimToBudget` 决定，
  不重算，避免两套规则漂移）；② < 2000 字不转存（桩本身也占预算）；③ 桩必须可执行
  （id + 标题 + `ReadContextNote` + "不要凭记忆复述"）。
- 接线在 `TrimToBudget`：**只改"丢掉那段的下场"，不动保留集**——配对补偿、本轮用户消息对齐
  这些规则算出来什么就是什么，所以不会重新引入"聊到一半忘了前面"。没给会话键 / 存不进 ⇒
  与旧实现逐字一致（默认不改变行为）。
- 两个只读工具 `ListContextNotes` / `ReadContextNote`，四处登记、默认集 **v9**。
  **没有它们，桩里那句话就是谎言**：模型会以为信息已丢失，重新问用户或凭记忆编。

**验收**：`ContextRotationTests` 12 项（含"保留集逐条相同"、"重复裁剪只留一份"、
"无会话键时逐字一致"）；门禁 `verify-context-notes` **16/0**（已进 CORE，套件共 **22**）。

**未做**：把轮换接成"压缩之前的第一选择"（按预算比例主动轮换，而不是等硬截断发生）。
现在它是**兜底**：只有在 `TrimToBudget` 真的要丢东西时才转存。主动轮换需要一个"该轮多少"的判据，
而那正是评测基线该回答的问题——先把基线做实，再动这个阈值。

---

## 6.14 本轮已动手（阶段三第 10 条：凭据卫生）

**先回答"DPAPI 是不是必须"：不是。** 但"清掉硬编码口令"是必须的，两件事被审计写在同一行里，
实际风险量级完全不同。

### 一、真实存在的问题（不是理论）

旧版本把**真实凭据写成了字段默认值**。后果有三层，而且第一层每天都在发生：

| 位置（字段级，不写值） | 后果 |
|---|---|
| `HostTarget.Password` | "新增主机"弹窗一打开就填好了别人的真实密码 |
| `DeployConfig.Password` / `DbPassword` | 部署默认带真实口令 |
| `UserConfig.Password` | 待测站点登录默认带真实口令 |
| `WeChatConfig.WeComSecret` / `WeComAccessToken` / `CallbackToken` / `CallbackEncodingAesKey` | 企业微信凭据在源码里 |
| `FlowViewModel`（登录节点 / 表单节点）、`GenerateService`（默认登录节点） | 流程模板默认带真实口令 |

这些值**已经进了 git 历史**（`ec780fb` 等）。所以：**改代码不等于泄露消除——对应口令必须轮换**（见文末清单）。

### 二、本轮做的三件事

1. **默认值全部置空**：新建对象不再自带任何口令（空 = 未填写，UI 上就是待填）。
2. **老配置迁移**：`Core/Models/LegacyCredentialDefaults.cs` 在配置加载时清理
   —— 判据是**值指纹**（SHA-256 前 16 位），不是字段名：
   - **只清"仍然是旧默认值"的字段**，用户自己填过的口令一律不动（否则用户遇到的是"升级后连不上"）；
   - **幂等**：清完落盘一次，下次加载不再命中，不会反复写盘；
   - **只存指纹不存值**：清理凭据的代码自己变成凭据泄露源是最糟的一种蠢。
3. **门禁 `verify-credential-hygiene`**（12 项，已进 `verify-all` CORE，套件共 **23**）：
   - 源码里不许再有"凭据成员 = 非空字面量"（harness 的明显假值必须显式标注 `gate-ok: fake-credential`，
     用**行级标注**而不是路径白名单——白名单会盖住整个文件，而漏进来的真口令往往就在同一文件里）；
   - 关键模型默认值为空（真反射，不是读代码猜）；
   - 加载时调用清理且命中后落盘；
   - 主机工具输出只有 `user@ip`，不含口令；脱敏器覆盖 `password/passwd/pwd` 形态。

### 三、为什么这次不做 DPAPI

- **收益**：同机其他账户读不到、文件被拷走/进备份/上云盘读不到、崩溃 dump 非明文。
- **代价**：绑定"用户+机器"（换机/换账户/重装即解不开，必须写"提示重填"的降级）、
  与产品的**便携分发**（`{BaseDirectory}` 落盘、拷目录即用）直接冲突、明文→密文的迁移是最容易出事故的一段代码。
- **更划算的方向**：**让密码存得越少越好**。免密私钥已支持（`PrivateKeyPath` + 自动发现），
  推广它比加密密码收益大得多；密码存得越少，DPAPI 越不重要。

**结论**：DPAPI 记为"有则更好"的可选项（将来若做，只在用户显式勾选"记住密码"时加密，
解不开提示重填、允许明文回退并提示）。当前这一档不做。

### 四、必须轮换的凭据（运维动作，不是代码动作）

`HostTarget` 默认主机口令、部署账号口令与数据库口令、待测站点登录口令、企业微信
Secret / AccessToken / 回调 Token / EncodingAESKey —— 这些值已进入 git 历史，**必须视为已泄露**：
改密码/重签 Secret，并在各环境重新填写。代码侧的清理只能保证"以后不再带出来"。

---

## 6.15 无人值守 L2 第 1 项：方案审核闸门有界化

**为什么先做这一项**：整链"纯无人"跑不通的**唯一硬闸**就在这里。方案生成是唯一保留人工审核端口的
任务，而那个端口是「模态窗口 + `TaskCompletionSource` 裸 await」，**没有超时**。人不在场时它
不报错、不超时、不留痕 —— 看起来像"还在思考"，实际已经停了整晚。

还有一个更隐蔽的写法问题：旧实现用 `Dispatcher.Invoke` 打开弹窗。它是**同步**等待，
弹窗一开就把调用线程钉住，外层就算加了 `Task.WhenAny(超时)` 也**永远没有机会执行**——
这是"加了超时却依然挂住"的典型形态。

**做了什么**

- `Core/Models/PlanApprovalPolicy`：三种模式 + 超时 + 放行判定 + 标记生成。
  **默认 `ask` / 300s**：默认等人，超时才降级；不把"人工审核"这个承诺改成默认自动通过。
- **`ask`**：等人最多 timeoutSec，超时按当前稿放行并标注；
  **`auto`**：不弹窗直接放行并标注（明确无人值守）；
  **`block`**：超时即判失败（"方案必须有人签字"的场景）。
- `HumanDecision.ApprovalSource`（human / timeout / auto / blocked）：
  只有一个 `Approved` 布尔值时，"人点的通过"和"没人回答所以放行"**完全同形**，下游只能一律当已评审。
- **标记跟着文档走**，不只进日志：方案头插入
  `> ⚠ 审核状态：**未人工审核**（原因；时间 …）…使用前请复核`，
  同时 `TestPlan.Status` 记为 `Review`（人工批准才是 `Approved`）。标记**幂等**，
  人工通过时会**清掉**遗留标记（否则改完还挂着旧标记，等于对读者说谎）。
- 弹窗侧：`BeginInvoke` 打开（超时才生效）+ **弹窗自己到点关闭**（服务侧只能放弃等待，
  窗口留在屏幕上会挡住整个产品）+ 标题栏**可见倒计时**（自动放行不能悄悄发生）。
- 无 UI 宿主（headless / 门禁 / 弹窗起不来）⇒ 按"无人"处理，绝不返回"继续等"。
- 取消 ⇒ `OperationCanceledException`，**不伪造"无人值守放行"**。

**配置**（`{程序目录}/TestStudio/logs/plan-approval.txt`，改完即生效不用重启）：

```
mode=ask          # ask | auto | block
timeoutSec=300
```

环境变量 `TESTSTUDIO_PLAN_APPROVAL_MODE` / `TESTSTUDIO_PLAN_APPROVAL_TIMEOUT` 优先（CI / 计划任务用）。

**验收**：门禁 `verify-plan-approval` **25/0**。其中 P5 就是验收判据本身：
模拟"弹窗永不返回"，**2s 超时内返回**（实测远小于 30s 上限，旧实现永不返回）；
P6 断言来源是 `timeout` 而不是 `human`；P8 断言 `block` 超时不放行；
P14/P15 用源码断言钉住"不许回到裸 await / 同步 Invoke"；P25 断言**工具返回里也说明未审核**
（用户看到的往往是返回摘要，不是方案正文）。

**边界（写清楚，避免被误读）**：这一项只解决"**闸门不会停住**"，
不等于"无人值守整链跑通"。第 2 项（`AskUser` 超时）、第 3 项（执行器无人值守语义 + 90s 死等）、
第 4 项（报告免 UI 选择 + 缺陷草稿）仍未做 —— 现在能做到的是"审核这一步不会挂"。

---

## 6.16 无人值守 L2 第 2 项：Agent 提问有界化

**为什么紧接第 1 项**：同一个病根。`InteractionTools.AskUser` 是**同步**工具，内部
`MessageBoxEx.ShowAskUser` 走 `Dispatcher.Invoke` 打开模态窗 —— 工具线程被钉在窗口上，
整轮永久停住。而"需求澄清"恰好是链路**最前面**最容易停的一步：一句"这次回归覆盖哪个版本"
问出去没人答，整晚就停在这句话上。

**做了什么**

- `Core/Models/AskUserPolicy`：`ask`（默认，120s）/ `auto`（不问，直接让模型自己拿主意）。
  `logs/ask-user.txt`（`mode=` / `timeoutSec=`），环境变量 `TESTSTUDIO_ASK_USER_MODE/_TIMEOUT` 优先。
- **四种"没有答案"必须给四种说法**（这是本项的核心，不是措辞工程）：

  | 来源 | 给模型的话 | 为什么 |
  |---|---|---|
  | 用户作答 | `用户的回答：…` | 沿用旧措辞（模型已学熟） |
  | 用户取消 | `用户没有回答这次提问…` | 可以换问法/停下 |
  | **超时** | `提问超时（120s）未获回答…说明假设，不要重复问` | 无人 ≠ 拒绝 |
  | **auto / 无通道** | `本次运行不提问…说明假设与卡点` | 干脆没问过 |

  三者都**不许出现"失败/错误/重试"**：出现任何一个，模型都会原样再问一遍（死循环）。
- `AskUserReply(Answer, TimedOut)`：弹窗自己到点关闭时给 `timedOut=true`，让"没人答"与
  "用户点了取消"不再同形（两者对模型的正确指令相反）。
- 工具改异步：`Task<string> AskUser(...)`；同步工具在模态窗上等于把工具线程钉死。
  `MessageBoxEx.ShowAskUserAsync` 直连服务（**不再 `Dispatcher.Invoke`**）。
- `DialogServiceEx.ShowAskUserAsync`：`BeginInvoke` 打开 + 回调完成 Task；
  **弹窗自己按倒计时关闭**（只有窗口知道怎么关），标题下**可见倒计时**。
- 无 UI / 弹窗服务未初始化 ⇒ `NoChannel`，立即返回，绝不"继续等"；取消 ⇒ 抛
  `OperationCanceledException`，**不伪装成"无人值守所以继续"**。
- 单实例提问上限（`MaxAsksPerRun`）保持原样：超时不是"多问几次"的借口。

**配置**：

```
# {程序目录}/TestStudio/logs/ask-user.txt
mode=ask        # ask | auto
timeoutSec=120
```

**验收**：`AskUserPolicyTests` 22/0；门禁 `verify-ask-user` **17/0**（第 25 套）。
B3 就是验收判据本身：stub 模拟"弹窗永不返回"，**1s 超时内工具返回**（实测远小于 30s，旧实现永久挂起）；
B9 断言提问次数上限仍生效；B10~B15 用反射/源码断言钉住"工具异步、走策略、不走 Dispatch.Invoke、
弹窗自己关、倒计时可见"。

**边界**：这一项解决"提问不会停住"，**不等于**问答质量变好——超时后模型是拿假设继续，
所以产出里必须能看到假设（提示词已要求"在回复里说明假设"）。真正需要人拍板的场景
（不可逆操作）应走工具审批（`ToolAccessPolicy`），而不是靠"提问失败"来兜。

---

## 6.17 应用级 AGENTS.md 与 SOP（2026-11-18）

**为什么要"应用级"**：仓库里已经有两种提示词载体，但都不解决"产品升级后行为要跟着变"：
- 工作区的 `prompt_role.txt` 是**播种副本**（`LoadOrCreatePrompt` 只在文件不存在时写入）
  ⇒ 老工作区永远读旧内容，改 SOP 对既有用户无效；
- 仓库 `AGENTS.md` 只对"在这个仓库里开发"生效，用户机器上没有。

于是把"这个产品该怎么干活"拆成两块，**随产品发布**、**升级即生效**、**零迁移**：

| 文件 | 载体 | 注入方式 | 定位 |
|---|---|---|---|
| `<bin>/TestStudio/AGENTS.md` | `ProjectInstructionsContextProvider` | 每轮全文注入（预算 6000 字） | 身份、硬红线、事实纪律、失败动作表、交付契约 |
| `<bin>/TestStudio/SOP.md` | 新增 `AppSopContextProvider` | **只注入命中段落**（≤3 段 / ≤6000 字） | 需求→方案→用例→执行→报告，加性能/远程/长任务/无人值守 |

**AGENTS.md 的取舍**：它每轮都发，所以写"判据"不写"教程"——硬红线（不手写交付物/不编造结果/
未测不等于通过/不静默降级/不绕过审批/不跨模式硬凑）、四类事实该读哪个工具、错误码 → 动作表、
交付四段式（结论/证据/未覆盖/下一步）。当前 4156 字，留出工作区 `AGENTS.md` 的追加空间。

**应用级 SOP 的关键设计**：
- 段落自带 `keywords:`（写在标题行，如 `### 测试执行与失败研判 | keywords: 执行,跑,用例,失败`）
  ⇒ **加段落不用改代码**，也不去动 `IntentLexicon` 那张全局词表。
- 精确命中按"命中词个数"排序、最多 3 段；没命中走共用语义兜底，但**门槛 0.25**（工作区是 0.15）：
  应用级段落覆盖面宽，实测 0.15 会让"今天天气怎么样"因为共用"怎么"命中一段。
- **没命中就零注入**（不吐索引）：工作区 SOP 已经给过索引，两份索引只是噪音。
- 渲染**不截半段**：放不下就少放一段（半段的步骤比没有更危险），单段超预算才截断并标注。
- 文件缺失 / 读失败 ⇒ 安静退化，绝不打断发消息。

**接线**：`AgentFactory` 里排在 `SopSectionContextProvider` 之后、`ProjectInstructionsContextProvider`
之前（都属于"每问变/一改就失效"的那一类，放链尾不拖累稳定前缀）；构建用显式 `Copy` 落到
`$(TargetDir)\TestStudio\`——`CopyToOutputDirectory` 的 `TargetPath` 在本仓实测不可靠，
少拷一次的表现是"提示词整段消失"，而现象只是"agent 不听话"。

**验收**：`AppSopProviderTests` 9 项；门禁 `verify-app-sop` **27/0**（第 26 套）。
A3 钉住"两份文件必须被拷进输出目录"；A5~A8 钉住 AGENTS.md 的内容契约；A12~A15 真跑匹配
（跑用例/性能/报告必须命中正确段，闲聊必须零命中）；A19 钉住"单段超预算要截断并标注"。

**边界**：这两份是"默认值"，不是"唯一真源"。工作区 `AGENTS.md` 与 `prompt_*.txt` 仍然优先
（项目特有约定比产品默认更具体）；冲突时注入文本里写明"以工作区为准"。

---

## 6.18 无人值守 L2 第 3 项：执行器语义

**两个问题，一个共同点——"没人时它也等人/也不敢下结论"。**

1. **判据太粗**：`_unattendedBatch = items.Count > 1`。单条执行一律进交互模式：
   失败先等 ChatAgent 指令（`ChatHumanWaitMs`），再回退本地人工面板。
   于是"夜里只回归一条用例"这种**最常见**的任务，恰好是唯一会等人的那种。
2. **"仍在运行"没有进度**：等待本身早就是事件驱动（`WaitForRunAsync` 是 TCS + 完成唤醒，
   不是轮询），但 `waitSeconds` 写死 90 秒，而快照里只有"共 N 条"没有"已跑几条"。
   模型看到"共 40 条、已等待 90 秒"分不清是卡住还是刚开始，只能反复查或干脆重发同一批。

**做了什么**

- `Core/Models/TestExecPolicy`：`off / single / batch` 三档 + **判据只此一处**
  （`Decide(explicitRequest, caseCount)`）。默认 `batch`（历史行为）；
  `logs/test-exec.txt` + `TESTSTUDIO_EXEC_UNATTENDED` 可改：

  ```
  # {程序目录}/TestStudio/logs/test-exec.txt
  unattended=single     # off | single | batch（默认 batch）
  ```

  **`off` 优先于调用方请求**：本地调试时"我就想看失败停下"，不该被 AI 的显式要求覆盖。
- 工具侧：`RunSelectedTestCases(caseNames, unattended = true, waitSeconds = 90)`，
  显式要求通过导航参数 `Unattended=1` 传进执行页；`waitSeconds` 夹取 **10~1800**。
  默认 `unattended=true` 的理由：这个工具是 **AI 调的**，AI 调用本身就是"没人盯着屏幕"。
- 执行页：判定改走策略；**跑完清掉显式要求**（否则下一次用户手动点单条也进"没人管"模式）。
- 进度：`TestRunSummary.Completed` + `TestBridgeProvider.UpdateProgress`，每条用例在 `finally` 里更新；
  `RunningSnapshot(startedAt, total, completed)`；`GetExecutionStatus` 的"运行中"也带 `进度 X/Y`。
- 文案：`Describe()` 的"仍在运行"必须写明 **进度 + 不要重复启动 + 没结果不要下结论**，
  且**不许出现"失败/错误"**——那会让模型把"还没跑完"当成"跑挂了"。

**验收**：`UnattendedExecutionTests` 18 项；门禁 `verify-unattended-exec` **23/0**（第 27 套）。
U3~U7 是判定矩阵（单条默认交互 / 显式要求 / single / off 优先）；
U8~U13 真跑桥接（进度进快照、开跑清零、完成唤醒等待者）；U14~U22 用源码断言钉住接线。

**边界**：执行仍然绑在 UI 上（`TestRunView` + 内置浏览器），这是宿主形态问题，不是这一项能解决的；
长套件仍然要"先等到上限、再轮询"。`Fatal`（浏览器退出/内存超限）依旧立即停整轮，不进入本项判定。

---

## 6.19 无人值守 L2 第 4 项（上）：报告免 UI 选择

**问题的真实形态**：执行结果每次跑完都会**自动落库**（`SaveTaseCaseExecution`，一次执行一份，
`Id = runId`、内含全部用例项），但报告只认 `Selection.RunnedTestCases` —— 而那个集合
**只有生成面板会写**。于是无人值守链路的最后一步卡在"没人点那两下"：
数据全在，工具却说"请先选择执行结果"。

**做了什么**

- `Core/Services/ReportInputResolver`：把"报告用哪份输入"做成**纯函数**，判据只此一处。
  优先级 **`runIds`（显式）&gt; UI 选择 &gt; `latest`（最新一批）**：
  - `runIds` 支持 **Id 精确**或**名称片段**（模型手上通常只有 `ListAvailableResources` 给的名称，
    不该逼它去拿 Guid）；**指定了却没命中就报错**，绝不回退到 latest——
    否则会产出"看起来对、实际是另一次执行"的报告。
  - `latest=true` = `LastModifiedDate` 最新的那一份（一次执行一份，所以「最新一批」就是它）。
  - 三种都没给 ⇒ 错误里同时列出三条出路，而不是让模型猜。
- **方案跟着执行结果走**：显式 `planName` &gt; UI 选中 &gt; **执行结果里记录的 `TestPlanId`** &gt; 最新方案。
  排在"最新方案"之前是因为：报告写的是那次执行的结论，套错方案会让章节结构对应到另一份需求，
  而且从报告表面看不出来。
- `GenerateReport(testType, planName, runIds, latest)`：解析后只替换输入，其余上下文（语言/模板）不动；
  日志与**工具返回**都写明"数据来源：方案《…》｜执行结果 N 份｜来源：…"。
- 与 L2 第 1 项联动：所用方案带「未人工审核」标记时，报告结果后面追加同样的警示——
  否则一份没被审过的方案会产出看起来像正式结论的报告。

**验收**：`ReportInputResolverTests` 13 项；门禁 `verify-report-input` **19/0**（第 28 套）。
R6~R10 真跑四条主路径（latest / Id / 名称片段 / 选中优先）；R11~R14 钉住"没数据时给三条出路"；
R15/R16 钉住"优先用结果引用的方案、缺引用才退最新"；R19 钉住"runIds 未命中不回退"。

**明确未做**：失败用例**自动建缺陷草稿**。现在报告里的"本次新发现 Bug"表仍然依赖人工建单
（`BugViewModel`），所以无人值守产出的报告在这一段会是空的——这是第 4 项剩下的那一半。

---

## 6.20 无人值守 L2 第 4 项（下）：失败用例自动建缺陷**草稿**

**为什么是草稿，不是正式单**：自动建单解决"失败只躺在日志里"，但它判不准
"这是产品缺陷还是用例写错了"（实测 16 条文档/实机差异里有 5 条直接让断言不成立）。
直接进正式缺陷池的后果是池子被污染、人开始不信缺陷列表 —— 比不建更糟。
所以：自动建、显式标 `IsDraft`、报告里单列、统计里排除，等人确认。

**做了什么**

- **判据收敛到一处**：`Core/Services/FailureTriage`（`Classify` / `WorthFiling` / `SuspectSource` /
  `CategoryName`）。`TestRunViewModel` 的四个同名方法改为转调，既有调用点与单测不用改。
  执行期与报告期从此**不可能给出相反结论** —— 这正是过去"缺陷单时多时少"的来源。
- `Core/Services/DefectDraftService`：
  - `Build(result, item, …)` 纯函数：只对 `Failed` 且 `WorthFiling` 的项建单；
    失败码**优先取执行期写在步骤上的 `FailureCode`**，没有才按文案归类。
  - **确定性 Id** `BUG-DRAFT-{批次}-{用例项}`（只留字母数字）⇒ 同一失败重复触发只覆盖同一个文件。
  - `EnsureDrafts` 再按 `RunId + TestCaseItemId` 查重，返回「新建 / 已存在 / 不该建」三个计数；
    落盘失败**带错误返回**，不静默。
  - `EnsureCore(existing, …, save)`：把"读已有 + 落盘"注入进来，单测不必造完整 `IStorageService`。
- **两个入口共用同一个构建器**：执行期（`TestCaseOnStepFailed`）与报告前（`GenerateReport`）。
  执行期只覆盖"执行时被判为值得建单"的项；报告前补齐历史批次/手工导入的结果。
- **报告侧**：缺陷表状态列区分 `草稿（待确认）` / `新发现`，并带疑似来源；
  「遗留未修」统计排除 `IsDraft`（未确认的判断不该抬高版本风险）；工具返回附草稿结论。

**验收**：`DefectDraftTests` 14 项；门禁 `verify-defect-drafts` **19/0**（第 29 套）。
D4~D9 钉住"建不建"（含环境/缺预期不建、结构化码优先）；D10~D13 钉住幂等与落盘失败可见；
D14~D17 钉住报告侧单列与统计排除。

**边界**：草稿不自动指派、不同步禅道（那是"确认"之后的事）；
草稿不进"遗留未修"统计，也不会因为下一轮通过而被自动关闭 —— 需要人处理。

---

## 6.21 P1-2 后半条：跨源版本号（2026-12-02）

**做了什么**：`Core/Helpers/VersionStamp.cs`（`VersionStamp` + `WriteOutcome` + `Accepts` +
跨进程文件互斥）+ `TaskStateStore` 全部写路径接上"写回前比 `revision`/`observedAt`"。
判活记 `pid + 进程启动时间`，`RecoverInterrupted` 不再把**另一个活进程**正在跑的任务判成中断。

**为什么这条比看上去重要**：桌面端与 Web 宿主共用同一个数据根。后者一启动就会做"崩溃恢复"，
原实现"看到 `Running` 就判中断" ⇒ 把前者正在跑的长任务改成 `Interrupted` 并整份写回。
模型下一次 `TaskList` 读到"结果未知，重跑前先核实产物"，很自然会**把副作用重做一遍** ——
这不是丢一次写，是主动制造重复操作。

**验收**：`TaskStateVersionTests`(11) + `VersionStampTests`(4) + `VersionedFileTests`(4) + `ProcessIdentityTests`(4)；
门禁 `verify-task-state` **17 → 23/0**（T18 旧快照被拒 / T19 三个字段 / T20 活进程不判中断 /
T21 持有者没了照旧恢复 / T22 冲突重读重放 / T23 单测存在）。
反证：回退 `Accepts` 与判活 ⇒ 11 条红，恢复后全绿。

**未做**：`PendingQueueStore`（列表快照的"冲突就拒"救不回另一条消息，要改成按条目 ops）；
跨机器共享数据根（`FileShare.None` 只在本机可靠，那种场景该换 SQLite）。

详见 `docs/agent-cross-source-version-2026-12-02.md`。

---

## 7. 一句话回答"能不能长期跑"

**现在不能连续跑几天。** 不是模型不行，是**失败路径没闭环**：出错能定位（日志够），但失败不能自动恢复（无幂等、无 DLQ），结果不能验收（无 Eval）。把 P0 三条修完，"连续跑一周"这句话才有依据；否则每次出事都还是"人肉看日志 → 手工重跑"。

---

### 附：本次审计用到的证据索引

- 策略层：`Agent/{Services/ToolGapPolicy, AgentDisciplinePolicy, Tools/ToolAccessPolicy, Tools/RemoteCommandPolicy, Middlewares/RunBudgetGuard, Middlewares/StuckDetector, Middlewares/ToolEffectLedger, Middlewares/ToolCallRecovery}.cs`
- 运行时：`Agent/Services/{AgentFactory, AgentService, SubAgentHost, BackgroundJobService}.cs`、`Agent/Providers/*.cs`
- 沙箱：`Agent/Sandbox/{SandboxPolicy, RestrictedTokenSandbox}.cs`（后者仅被 `verify-sandbox` 引用）
- 门禁：`src/ChatModule/tools/verify-all.sh`（15 套）、`verify-agent-budget`(29)、`verify-tool-approval`(86)、`verify-perf-vitals`(30)
- 事故：`logs/teststudio-crash.log`（22:37:27 / 22:39:34 两次 OOM）、事件日志 `0xe0434352` / `0xc000041d`
