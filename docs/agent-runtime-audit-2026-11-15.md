# Agent 运行时审计（循环 / 上下文 / 历史 / 工具 / token / 提示词）

> 审计对象：`src/Agent`（Microsoft.Agents.AI 上层封装，105 个 .cs / 约 2.4 万行）
> 参考实现：`C:\Users\Administrator\Desktop\agents\{agent-framework, pi, deepseek-harness}`
> 日期：2026-11-15　状态：**审计完成（34 条）；已修 34 条（17 个修复项：T2 拆两条、K2+L5 合一项、H3+H4 合一项）+ 309 项单测 / 11 套契约全绿；真机走查见 [`agent-runtime-postfix-testplan-2026-11-15.md`](./agent-runtime-postfix-testplan-2026-11-15.md)**
>
> 本版变更（相对初稿）：补齐 C7 的正文与两条 dsh 对照 → 核对 `read_file` 的 category 解析后把 **T3 由 P2 提到 P1**（两个断点而非一个）→ 补 K5 进摘要表 → §9 重排为 14 项三批，并把 C7 与 C1 的先后关系写明。

## 0. 结论摘要

共 **34 条：P0 1 条、P1 12 条、P2 16 条、P3 5 条**。**其中 T1 会直接产生产品级故障（模型不干活），H1/K4/T4 会静默污染数据，C1/K1/T3 是持续付费的隐性成本，其余是设计与口径问题。**

> 计数口径：每条一个编号（L/C/H/T/K/P 六组）。置信「确证」= 已在源码逐行核对或与框架源码对齐；「高置信」= 逻辑链完整但需一次运行日志坐实（§10 给了判据）。

| # | 轴 | 问题 | 置信 | 级别 |
|---|---|---|---|---|
| L1 | 循环 | 子 Agent 的 `maxTurns` 从不生效，只写在提示词里 | 确证 | P1 |
| L2 | 循环 | 「没有终答」不检测：tools 全被预算拦住时返回空文本 + `Completed` | 确证 | P1 |
| L3 | 循环 | 取消语义双标：非流式伪造「已取消。」并**写入历史**；流式抛异常 | 确证 | P1 |
| L4 | 循环 | `toolCallCount` 整轮累计却按「本轮」判续写 | 确证 | P2 |
| L5 | 循环 | `RunBudgetGuard` 的「父子共享预算」与实现相反 | 确证 | P2 ✅ 已修（第三批） |
| L6 | 循环 | 流式路径不重置 `_callTrace` / `_reportedSteps` | 确证 | P2 |
| L7 | 循环 | 审批弹窗同步阻塞 UI 线程，与 30s stall 提示互相误伤 | 高置信 | P3 |
| L8 | 循环 | `RunBudgetGuard` 的「轮次」判据与框架默认 40 轮重合 ⇒ 永不触发 | 确证 | P2 |
| C1 | 上下文 | 自定义历史裁剪与 `CompactionProvider` 索引不兼容 ⇒ **每轮全量重建 + 重复摘要** | 高置信 | P1 ✅ 已修（第三批） |
| C2 | 上下文 | 20 多个 Provider 看不到历史（`RequirePerServiceCallChatHistoryPersistence` 的副作用） | 确证 | P2 |
| C3 | 上下文 | 压缩索引全量进 StateBag ⇒ 每次 `ExportSessionAsync` 把整段会话写进会话头（O(n²)） | 高置信 | P2 ✅ 已修（第三批） |
| C4 | 上下文 | 历史预算用「字符」而非 token，且不覆盖 instructions / tools | 确证 | P2 |
| C5 | 上下文 | 历史次序只靠 `Timestamp`（同批次同毫秒）+ `Reverse()` | 高置信 | P1 |
| C6 | 上下文 | 压缩阈值是「UTF-8 字节/4 的估算值」，不是 token，不能按 token 直觉调参 | 确证 | P2 |
| C7 | 上下文 | 摘要失败**双重 ModelRetry 叠加**：瞬时类最多 16 次全量摘要调用，永久类直接把整轮打死 | 确证 | P1 |
| H1 | 历史 | RAG 检索结果被当成对话消息**落库并永久回放** | 确证 | P1 |
| H2 | 历史 | 每个工具轮都整份重读历史 + 反序列化 | 确证 | P2 |
| H3 | 历史 | UI 取 50 条、模型取 60 条，两个口径 | 确证 | P3 |
| T1 | 工具 | GLM 兼容层把所有多 content 消息压成纯文本 ⇒ `tool_calls` 结构丢失 | 确证 | **P0** |
| T2 | 工具 | 配对闸门排在压缩**之前**，且会把审批轮的 `tool_calls` 当悬空删掉 | 高置信 | P1 |
| T3 | 工具 | 剪枝给的 locator（`toolout/x.txt`）**两个断点都读不到**：被当 category，且目录与 `Logs` 分类不同根 | 确证 | P1 |
| T4 | 工具 | 工具级重试不看幂等性，副作用工具可能跑两遍 | 确证 | P1 |
| T5 | 工具 | 白名单 `Contains` 大小写敏感 ⇒ 工具静默消失 | 确证 | P2 |
| T6 | 工具 | 子 Agent 实例缓存键不含 instructions 正文 | 确证 | P2 |
| T7 | 工具 | `ReadOnlyCallCache.Mutating` 是手写枚举，新写工具不清缓存 | 高置信 | P3 |
| T8 | 工具 | 不同实例的**同名工具**会在运行时抛 `InvalidOperationException`，装配后没有去重断言 | 确证 | P2 |
| K1 | token | 第一个「稳定块」其实每问都变 ⇒ 前缀缓存从第一段就失效 | 确证 | P1 |
| K2 | token | 子 Agent 用量不计入父 run 的汇总 | 确证 | P2 ✅ 已修（第三批） |
| K3 | token | `ExtractAttempts` 全局持久化，2 次后永久放弃偏好提取 | 确证 | P2 |
| K4 | token | PII 占位符序号每条消息重置 ⇒ 跨消息串号，还原成别人的 IP | 确证 | P1 |
| K5 | token | 工具侧做了单调挂载，但消息侧每轮从头部削 ⇒ 消息段前缀同样每轮漂移 | 确证 | P2 |
| P1 | 提示词 | SOP「按行删除」会删出语义断裂；`criticalTools` 硬编码两份 | 高置信 | P2 |
| P2 | 提示词 | `CleanupInstructions` 是死代码（只被注释引用） | 确证 | P3 |
| P3 | 提示词 | 提示词文件改动不生效（只有文件缺失才重读） | 确证 | P3 |

---

## 1. 先钉住框架语义（否则会误判）

审计前核对了 5 条框架事实，后面所有结论都建立在这上面：

1. **Instructions 是拼接，不是替换**：`AIContextProvider.InvokingCoreAsync` 里 `(string a, string b) => a + "\n" + b`，按 Provider 注册顺序拼。所以 `AgentFactory.cs:1139-1176` 的排序 = 提示词顺序，注释是对的。
2. **`AIContext.Messages` 会替换请求消息**：`AIContextProviderChatClient.InvokeProvidersAsync` 取 `enrichedMessages = aiContext.Messages`，所以 `CompactionProvider` 能真的把消息裁掉。
3. **开了 `RequirePerServiceCallChatHistoryPersistence` ⇒ Agent 层不加载历史**（`ChatClientAgent.cs:806-813`），历史由 `PerServiceCallChatHistoryPersistingChatClient` 在**每次服务调用**内加载（`PerServiceCallChatHistoryPersistingChatClient.cs:113-118`）。由此推出两条重要结论：
   - Agent 级 `AIContextProviders` 只在 `RunAsync` 开头跑一次，**看到的消息里没有历史**；
   - 挂在 `chatClient` builder 上的 `CompactionProvider` 反而能看到历史（它在更内层）。
4. **`ChatHistoryProvider` 的存储过滤默认只排除 `ChatHistory` 源**（`ChatHistoryProvider.cs:66-78`），**不排除 `AIContextProvider` 源**。谁注入了 Messages，谁就会被落库——见 H1。
5. **M.E.AI 的 builder 先 `Use` 者在外层，而 `GlmWrap` 套在叶子客户端上**（`GlmWrap(base).AsBuilder().Use(...)`，`AgentFactory.cs:746-749`）⇒ 实际顺序是：
   `ToolRouting → ToolLogging → Usage → ChatClientMiddleware（含配对闸门） → ModelRetry → CompactionProvider → GlmCompatibility → 真实端点`。
   两个推论：**压缩在闸门之后**，压缩产生的孤儿/悬空没有第二道闸（T2）；**GLM 清洗在所有逻辑之后**，它改坏的形态没有任何一层能补救（T1）。

---

## 2. 循环（Loop）

### L1 ★ `maxTurns` 是个摆设 —— P1 确证　✅ 已修（第二批）

- 写法：`AgentFactory.cs:601` 把它写进子 Agent 的 instructions（「本次任务最多 N 步」）；`SubAgentTools.cs:95/112` 传给快照只用于进度显示。
- **判定点不存在**：全仓搜不到任何 `descriptor.MaxTurns` 的判定分支。真正的硬闸只有 `RunBudgetGuard`（默认 40 轮 / 120 次 / 45 分钟，`RunBudgetGuard.cs:12`）和 `TimeoutMins`。
- 后果：`maxTurns: 20` 的子 Agent 实际能跑到 40 轮；「接近上限时优先收尾」这句提示因此永远不触发，长任务照样一口气烧到底。
- 修法：`AgentService` 加一个 `Func<int>? maxIterations` 注入（子 Agent 传 `descriptor.MaxTurns`），在 `SendStreamingCoreAsync` 的循环头 `if (roundNo > max) { outcome=Stopped(TurnLimit); break; }`。**不要只靠提示词**——`RunBudgetGuard` 的头注释自己就写了「提示词约束是请求模型配合」。

### L2 ★ 没有「终答」检测 —— P1 确证　✅ 已修（第二批）

- `SendStreamingCoreAsync` 退出方式只有 `break`（预算/审批上限/全拒/取消）。这些路径下 `response.Text` 可能为空 —— 最后一轮整轮只有工具调用且全被 `RunBudgetGuard` / `TruncatedToolCallGuard` / `ReadOnlyCallCache` 拦掉时，模型没有产出正文。
- 后果：气泡空白 + `AgentRunStatus.Completed`，UI 与结局都说「完成了」。
- 对照：pi 的 `loop.test.ts` 专门有一条「Agent 没产出终答」的错误路径（`Agent ended without producing a terminal message`），我们缺这条。
- 修法：循环退出后判 `string.IsNullOrWhiteSpace(finalText) && toolCallCount > 0` ⇒ `Stopped(NoFinalAnswer)` + 一条 notice（「本轮全部工具调用被拦截，没有得到最终答复，请重试或调整指令」）。

### L3 ★ 取消语义双标 —— P1 确证　✅ 已修（第一批）

- 非流式：`AgentMiddlewares.cs:67-82` 捕获 `OperationCanceledException` 后 **`return new ChatResponse([Assistant("已取消。")])`**。
- 这条伪造的 assistant 消息会被 `StoreChatHistoryAsync` **写进历史**（它是 response message），下一轮模型会看到「助手说过：已取消。」。
- 流式：`AgentService.cs:843` 的 `await foreach` 没有 catch，取消直接抛出去。于是 `AgentService.cs:1022-1027`（`Cancelled` 结局 + notice）在真取消时**基本不可达**，只有「审批等待期间取消」这种窄路径会走到。注释里「所有退出路径在这里统一产出结局」不成立。
- 修法：非流式也改成抛（与流式一致），把「已取消」的呈现交给调用方；结局统一在 `catch (OperationCanceledException) when (ct.IsCancellationRequested)` 里产出，别伪造 response。

### L4 `toolCallCount` 口径混用 —— P2 确证　✅ 已修（第四批）

- `AgentService.cs:758` 声明在 while 外，只增不清；`913` 用它决定「截断后给不给继续按钮」（语义是**整轮**，正确）；`944` 用它决定「能不能自动续写」（注释写「本轮跑过工具」，语义是**本轮**，错）。
- 后果：跑到第 5 轮才截断、且第 5 轮没调工具时，续写被历史工具调用永久禁掉。
- 修法：加 `roundToolCalls`，每轮循环头清零。

### L5 「父子共享预算」与实现相反 —— P2 确证　✅ 已修（第三批）

> 落地：`RunBudgetGuard` 拆成「共享计数盒 + 各自预算」两层，`Begin(..., reuseIfPresent)` 由 `AgentService.IsDelegatedRun`（仅 `CreateSubAgent` 置 true）驱动。

- `RunBudgetGuard.cs:84-87` 注释：「子 Agent 由父上下文派生时会共享同一份预算」。
- 实现：`AgentService.BeginSessionRun` 第一行就是 `RunBudgetGuard.Begin(SessionId)`（`AgentService.cs:70`），子 Agent 的 `SendAsync` 也会走这里 ⇒ **每个 AgentService 一份新预算**。AsyncLocal 的写入不会回流到父上下文，所以「共享」只在「子没调 Begin」时才成立——而它每次都调。
- 后果：主 40 轮 + 每个子 40 轮 + 每个孙 40 轮。单次用户请求的真实上限被放大到 120 轮以上，`MaxMinutes=45` 也只对各自那份计时。
- 修法：给 `Begin` 加 `bool reuseIfPresent = false`，子 Agent 传 true（有现成就复用）。

### L6 流式路径不清实例态 —— P2 确证　✅ 已修（第四批）

- `SendAsync` 在 `496-501` 清了 `_callTrace/_callApprovals/_callDenials/_reportedSteps/LastPromptTokens`；`SendStreamingAsync`（`626-628`）只清 `_steerAppliedCount`。
- 后果：① `_callTrace` 跨 run 累积（列表只增），`BuildCallTrace()` 把历史步骤一起报给父 Agent；② `_reportedSteps` 不清零 ⇒ 复用实例的 `StepObserver` 第二次委派**一次都不回调**（`_callTrace.Count > _reportedSteps` 不成立）。
- 目前 `SubAgentHost` 走的是 `SendAsync`，所以没爆；但这是「换个路径就中招」的定时炸弹。

### L7 审批阻塞与 stall 提示互相误伤 —— P3 高置信　✅ 已修（第四批）

- `ResolveApproval` → `_approvalChannel.Request()` 是同步阻塞调用，且发生在 `await foreach` 的消费线程上（WPF 下就是 UI 线程）。用户不点，流式枚举就停在那里，`onChunk` 不再被调用 ⇒ `AgentService.cs:689-704` 的 30 秒 watchdog 会喊「模型已 N 秒没有输出，可能是服务端较慢」。
- 用户视角：明明在等我点允许，却被提示服务端卡了。
- 修法：进审批前给 watchdog 打一个「已知停顿」标记（`Interlocked.Exchange(ref lastActivityTicks, now)` 且置 `approvalPending`，stall 回调里跳过）。

### L8 「轮次」判据是死条款 —— P2 确证　✅ 已修（第二批，随 L1）

- `RunBudgetGuard.TryBlock` 的 ①：`if (iteration > budget.MaxIterations)`（默认 40）⇒ 只有第 **41** 轮才拦。
- 但框架 `FunctionInvokingChatClient.MAXIMUM_ITERATIONS_PER_REQUEST = 40` 是**常量且不可配**（`ChatClientAgentOptions` 上没有这个字段，要改只能在 `AsAIAgent` 之前 `UseFunctionInvocation(configure:)`）。FICC 到 40 轮就自己停，永远走不到 41。
- 后果：四道判据里最直观的那一道（「想不完」）实际从未生效，真正兜住的是「工具调用总数 120」和「墙钟 45 分钟」。两个数字的语义差一个数量级，调参时会误判。
- 修法：把 `run-budget.txt` 的 `iterations` 默认值降到 30（留出余量），或干脆去掉这一条并注释「由 FICC 的 40 轮兜底」——**别留一个永远为假的判据**。


---

## 3. 上下文（Context）

### C1 ★★ 压缩索引每轮被全量重建 —— P1 高置信（可用日志证实）　✅ 已修（第三批）

> 落地：压缩搬进 `VectorChatHistoryProvider.CompactAsync`（先 `TrimToBudget` 再压），`CompactionProvider` 不再挂链、不再写 `session.StateBag`。
> ★ 残留（**2026-11-16 已缓解，见 §13 D6**）：压缩现在无状态，历史真越过摘要阈值时每轮仍各做一次摘要。
> `CompactionMemoCache` 补了「同会话记忆」：完全相同 / 追加式增长两种形态直接复用上次结果，
> 只有「每次都被字符预算裁掉头部」的超长会话仍会全量重压（要彻底消掉得按内容寻址缓存摘要段）。

链路：

1. `AgentFactory.cs:720-733` 装了四道压缩闸，`CompactionProvider` 挂在 **chatClient** 上（`:765`）⇒ 每次**服务调用**（每个工具轮）都跑一次。
2. `CompactionProvider.cs:142-166` 依赖 `State.MessageGroups` 做增量；`CompactionMessageIndex.Update`（`CompactionMessageIndex.cs:151-176`）的判据是「上次处理的最后一条消息，在本次列表里的位置」：
   ```csharp
   if (foundIndex + 1 < this.RawMessageCount) { Groups.Clear(); AppendFromMessages(all, 0); }  // 全量重建
   ```
3. 我们的 `VectorChatHistoryProvider.TrimToBudget`（`VectorChatHistoryProvider.cs:242-268`）**从头部削历史**。一旦字符预算开始生效，`foundIndex+1 < RawMessageCount` 恒成立 ⇒ **每次服务调用都全量重建索引，上一次的所有压缩决策（含已生成的摘要）全部丢失**。
4. 结果：`SummarizationCompactionStrategy` 的摘要调用在长会话里**每轮重跑一次**（还带一次独立的 LLM 请求，`AgentFactory.cs:685-693` 的 summarizer client）。一个 10 轮工具任务 = 10 次摘要 = 一次任务白烧一份上下文。

验证方法（不用改代码）：`logs/TokenUsage/<date>.log` 里数 `[Compaction]` 标签的记录数。若单次任务内出现多次 `[Compaction]` 且 In 逐次接近，本条成立。

修法方向（任选一）：
- 把压缩挪到**历史读取侧**：`ProvideChatHistoryAsync` 里就先压好再返回，`CompactionProvider` 不用（推荐，语义最清楚）；
- 或者让 `TrimToBudget` 的削点「整块对齐」压缩索引（削到 User 轮边界且不早于上次索引的尾巴），保住增量语义。

### C2 二十多个 Provider 看不到历史 —— P2 确证　✅ 已修（第六批，前提写死）

- `ChatClientAgent.cs:806-813`：`RequiresPerServiceCallChatHistoryPersistence` 为真时，Agent 层不加载历史。
- `ChatClientAgent.cs:816-853`：Agent 级 `AIContextProviders` 在这之后跑，`AIContext.Messages` = **仅本轮输入**。
- 现状没出事，是因为这些 Provider 只需要「最后一条用户消息」（`OnDemandContextProvider.ExtractUserText`），而它恰好是本轮输入。
- 风险：任何想「读最近几轮」的新 Provider（例如做跨轮去重、做指代消解的）会静默失明；`TextSearchProvider` 内部还有一段「最近的 user/assistant 文本」缓存（`TextSearchProvider.cs:220-245`），它拿到的也是残缺窗口。
- 建议：在 `OnDemandContextProvider` 顶部写死这条前提（注释 + 单测），并要求「需要历史」的 Provider 显式注入 `AgentSession` 读库，别指望 `context.AIContext.Messages`。

### C3 会话状态膨胀 —— P2 高置信　✅ 已修（第三批）

> 落地：`SessionStateTrimmer` 在 `ExportSessionAsync` 落盘前剥离 `messagegroups`，摘空的 `stateBag` 条目整条删除；裁剪失败返回原文。

- `CompactionProvider.cs:184-186` 把 `messageIndex.Groups`（**包含全部消息原文**）写回 `AgentSession.StateBag`。
- `ChatPanelViewModel.cs:3094/3570` 每次成功交换后 `ExportSessionAsync()` → `SerializeSessionAsync(session)` → 整段会话 JSON 存进会话头。
- 后果：会话表里存了一份和 `chat_history.db` 等价的副本，每轮全量重写 ⇒ 总写入量 O(n²)；长会话（几十次工具调用、每次输出上万字符）之后，`ExportSessionAsync` 本身就能卡住 UI。
- 修法：`ExportSessionAsync` 前剥离 `MessageGroups`（它可以从历史重建），或给 `CompactionProvider` 传一个不参与序列化的 stateKey。

### C4 预算单位是字符，且只算历史 —— P2 确证　✅ 已修（第六批）

- `VectorChatHistoryProvider.cs:246` 的 `perMessageOverhead = 32`、预算 12000 **字符**（默认）。中文场景 1 字符 ≈ 0.6~1 token，等于给历史留了 8k~12k token，而**没给 instructions / tools schema / 本轮输出**留位置。
- 实际单次请求常见构成（可用 `DescribeRequestShape` 的 `[构成]` 行核对）：instr 几千字 + tools 几十个 schema 上万字 + 历史 12000 字。
- 建议：把预算改成 token 估算（`chars/2.5` 对中英混合已够用），并在 `AiModelLimits` 里按模型窗口分配（instr / tools / history / output 四份）。

### C5 历史次序只靠时间戳 —— P1 确证　✅ 已修（第二批）

- 写入：`VectorChatHistoryProvider.cs:281-297` 每条 `Timestamp = DateTimeOffset.Now`。**同一个批次（一轮 N 条消息）在同一个循环里取 Now，Windows 计时器粒度 ~15ms ⇒ 必然出现一批同值**。
- 读取：`192-200` `OrderBy Descending(Timestamp)` 取 N 条，再 `messages.Reverse()`。同值时的次序由 SQLite 决定（通常 rowid 升序），`Reverse()` 一翻就变**降序**——`tool` 消息跑到 `assistant(tool_calls)` 前面。
- 直接后果：端点 400（`invalid tool_call_id`）或 `ToolCallPairGuard` 把这一对**全部删掉**（见 T2），模型凭空少一段事实。
- 修法：给 `ChatHistoryItem` 加一列自增 `Seq`（或直接用 SQLite `rowid`），`OrderBy(Seq)` 代替 `Timestamp`。`Timestamp` 只用于 UI 展示。
- **★★★ 真机事故与补刀（2026-11-15 晚，已修）**：C5 只加了字段、**没做表结构迁移**，而
  `VectorStoreCollection.EnsureCollectionExistsAsync` **只建不改** ⇒ 老机器上已有的 `ChatHistory` 表没有 `Seq` 列，
  每次读历史都撞 `SqliteException: no such column: "Seq"`，被 VectorData 包成
  `Call to vector store failed.` ⇒ **每条消息都崩**，栈里只有 Provider，看不出是结构问题。
  - 当时 C5 的注释写的是「**不需要迁移**」—— 这只对**值**成立（老行 Seq=0 就等价于只按时间排），
    对**表结构**完全不成立。已把这段注释改掉。
  - 修法：新增 `Services/ChatHistorySchema.cs`，建库前 `ALTER TABLE ... ADD COLUMN "Seq" INTEGER NOT NULL DEFAULT 0`。
  - ★ **这里绝不能照抄 `RagSchema` 的「删库重建」**：`rag.db` 是可再生的索引，`chat_history.db` 是**用户的聊天记录**。
  - 回归：`ChatHistorySchemaTests`（8 条，手写老表 DDL）+ `ChatHistorySchemaSqliteVecTests`（2 条，
    **用真 toolkit 复现**：旧实体建表 → 新实体读必抛 `VectorStoreException` → 补列后必能读、老行 `Seq=0`）。

### C6 压缩阈值的单位不是 token —— P2 确证　✅ 已修（第六批，注释口径钉死）

- 框架的 `TokensExceed` / `CompactionMessageGroup.TokenCount` 在**没有传入 tokenizer 时用 `UTF-8 字节 / 4` 估算**（`CompactionMessageIndex.Create(messages, tokenizer: null)`）。
- 我们没传 tokenizer（`AgentFactory.cs:720-733`），所以 `16384 / 32768` 这些「token 数」实际是**估算值**：中文 1 字 = 3 字节 ≈ 0.75 估算 token，而真实 tokenizer 约 0.6~1 token/字；代码/JSON/日志则偏差方向相反。
- 后果：这两个阈值**不能按 token 直觉调**（用户按「窗口 128k，那就设 100k」来配，实际行为会差得很远）；`AiModelLimits.CompactionTruncateWasAdjusted` 的校验（截断必须 > 摘要）也只在这个估算口径内自洽。
- 修法：要么在 `AiModelLimits` 的注释里明确写「单位 = UTF-8 字节/4」，要么给 `CompactionMessageIndex` 传 `Microsoft.ML.Tokenizers` 的真实分词器（框架已带依赖，`CompactionMessageIndex` 构造就吃 `Tokenizer`）。

### C7 ★★ 摘要失败的两个坏结局：重试放大 4~16 倍，或整轮直接死 —— P1 确证　✅ 已修（第二批，第三批换落点）

> ★ 第三批的 C1 把压缩搬到历史读取侧后，`SafeCompactionProvider` 整类删除；
> `try/catch + warn + 本轮原样放行` 的语义原封不动搬进 `VectorChatHistoryProvider.SafeCompactAsync`，
> 且压缩从此天然在 `ModelRetry` 外层 ⇒ 「放大」这条不再需要靠包装类去挡。

先把事实钉住：压缩是**请求路径上的同步环节**，摘要本身是一次完整模型调用（带整段历史当输入）。而 `ModelRetry` 被套了**两层**：

```
主链：… → ChatClientMiddleware → ModelRetry(外层) → AIContextProviderChatClient(Compaction) → GlmWrap → 端点
摘要客户端：GlmWrap → Usage("Compaction") → ModelRetry(内层) → 端点        AgentFactory.cs:685-693
```

`ModelRetry.Middleware`（`ModelRetry.cs:239-258`）catch **所有非取消异常**，`Classify` 后 `Retryable` 就重试。于是摘要抛出的异常在**两层各被重试一次**：

- **瞬时类失败**（网关 5xx / 超时 ⇒ `Classify` 为 `Transient`，`Retryable=true`）：
  外层 4 次 × 内层 4 次 = **最多 16 次端点调用，每次都以整段历史为摘要输入**。而压缩恰好发生在**历史最长、请求最贵**的那一轮 ⇒ 这是全仓最贵的失败路径。
- **永久类失败**（400 / 内容审核 / 参数错 ⇒ `Retryable=false`）：两层都直接 `throw`，异常沿 Provider 链上冒 ⇒ **整轮 `AgentResponse` 失败**。压缩策略里没有 try/catch（全模块 `grep Compaction.*catch` = 0 条），框架的 `CompactionProvider` 也不兜。

两个结局都违背「压缩是优化手段」的定位：压缩没做成，最差也该退化成「不压缩、照常请求」。

- 对照：dsh 的压缩失败是**记一条 warn 然后继续 turn**。
- 修法：
  1. 在 `CompactionProvider` 外层包一层 `try/catch`：失败时记 warn（异常类型 + 当时消息条数/估算 token）→ 原样把 `messages` 传下游 → 置「本轮不再尝试压缩」标记（避免同一请求内反复重试）。
  2. 断开嵌套：让 `CompactionProvider` 的异常**穿过外层 `ModelRetry` 而不触发重试**——最小改法是给这类异常打个标记（`ex.Data["NoModelRetry"]=true`），`ModelRetry` 见到标记直接 `throw`。否则 §1 修法 1 的 try/catch 只是把 16 次压成 1 次，不解决「重试不该发生在压缩层」。
- ⚠️ 验证：见 §10「C7 摘要失败打死整轮」一行；放大倍数可直接数 `logs/TokenUsage/*.log` 里 `[Compaction]` 标签的条数。

---

## 4. 历史（History）

### H1 ★★ RAG 结果被当成对话落库 —— P1 确证　✅ 已修（第一批）

- `ChatHistoryProvider` 基类默认的存储过滤只排除 `ChatHistory` 源（`ChatHistoryProvider.cs:66-78`），**`AIContextProvider` 源不排除**。
- `BuildSearchProvider()`（`AgentFactory.cs:1709-1733`）产出的 `TextSearchProvider` 默认 `BeforeAIInvoke`，把检索到的文档段落作为 **Messages** 注入（`TextSearchProvider.cs:127`），并被盖章 `AIContextProvider`。
- 我们的 `StoreChatHistoryAsync`（`VectorChatHistoryProvider.cs:279`）直接 `RequestMessages.Concat(ResponseMessages)` 全存 ⇒ 这些文档段落**进了聊天历史**，之后每轮回放、计入 60 条 / 12000 字符预算，还会出现在 `LoadHistoryAsync` 的 UI 历史里。
- 后果：开 RAG 的用户，历史被同一批文档段落反复稀释；问两次同一个问题，文档就被存两份。
- 修法：构造 `VectorChatHistoryProvider` 时传 `storeInputRequestMessageFilter`，排除 `AIContextProvider`（框架给的是 base 构造参数，加一个转发即可）。**这一条几乎零成本，建议先修。**

### H2 每个工具轮整份重读历史 —— P2 确证　✅ 已修（第六批）

- `PerServiceCallChatHistoryPersistingChatClient.cs:113-118`：每次服务调用前 `LoadChatHistoryAsync` ⇒ 一轮 10 次工具调用 = 10 次 SQLite 查询 + 10 次 `JsonSerializer.Deserialize`（每次 60 条）+ 10 次 `TrimToBudget`。
- 这是框架的设计（为了「崩溃可恢复」），但我们的历史是**反序列化过的完整 `ChatMessage`**，单条工具回执动辄上万字符，10 次反序列化是实打实的 UI 卡顿来源。
- 可做：`VectorChatHistoryProvider` 加一层「同 session 短缓存 + 版本号」（`StoreChatHistoryAsync` 时递增），命中就复用上次结果，避免重复反序列化。

### H3 / H4 口径与残留　✅ 已修（第六批）

- `GetChatHistoryAsync(limit: 50)`（`:416`）与模型侧 `_messageLimit`（默认 60）不同源 ⇒ UI 比模型少 10 条，用户「我明明看到它说过」的争议就从这里来。
- `DeleteSessionHistoryAsync`（`:387-414`）只删向量库；`<sid>.jsonl`、`<sid>.messages.jsonl`、`goals/<sid>.json`、`memory/<sid>.md` 全留着。会话删了，这些东西还在盘上。

---

## 5. 工具（Tools）

### T1 ★★★ GLM 兼容层吃掉 `tool_calls` —— P0 确证　✅ 已修（第一批）

`GlmCompatibilityMiddleware.cs:71-87`：

```csharp
if (m.Contents.Count <= 1 && !m.Contents.Any(c => c is DataContent)) continue;  // 只跳过"单 content"
...
default: sb.Append(c.ToString()); break;   // ← FunctionCallContent / FunctionResultContent 落到这里
```

- 命中条件：**任何 content 数 > 1 的消息**。而这正是两种最常见的形态：
  1. `assistant(text + tool_call)` —— 模型说「我先看看」再调工具；
  2. 审批往返的 user 消息（`SanitizeMessagesForEndpoint` 已经把它降级成 `Text + FunctionCall/Approval` 的多 content 形态，`AgentMiddlewares.cs:153-158`）。
- 后果：`FunctionCallContent.ToString()` 只可能是类型名或调试串，**不可能带 `tool_calls` / `call_id` 结构**。发给 GLM 的请求里，工具调用凭空消失、只剩一句「Microsoft.Extensions.AI.FunctionCallContent」；`FunctionResultContent` 同样变成一个无主的字符串。
- 这是「GLM 端点 400 消失、但模型开始不干活」的最可能根因——把结构性内容抹平确实不会再 400，代价是工具协议整段丢失。
- 修法：`case FunctionCallContent / FunctionResultContent:` 与 `AgentMiddlewares.SanitizeMessagesForEndpoint` 一样**保留结构**，只把 `TextContent` / `DataContent` 合并；真正需要压平的是多模态图片（`DataContent`），不是工具协议。
- ⚠️ 位置上它是**最内层**（贴着端点，`GlmWrap(base).AsBuilder()`），所以这条没有兜底：`ChatClientMiddleware` 的配对闸门、`ToolCallRecovery`、压缩全在它之前跑完，它抹掉的东西发出去就是抹掉了。

### T2 配对闸门位置错 + 误删审批轮 —— P1 高置信　✅ 已修（第二批）

两个独立问题：

1. **顺序错**（见 §1 第 5 条）：`ToolCallPairGuard` 在 `ChatClientMiddleware` 内（`AgentMiddlewares.cs:181`），而 `CompactionProvider` 在它**内层**。所以闸门看到的是「压缩前」的消息，压缩产生的孤儿/悬空**一律漏检**。注释「无论压缩在哪一层发生，最终形态都要过这里」与链路顺序相反。
   - 修法（注意「先 Use = 先执行」）：把 `UseAIContextProviders(CompactionProvider)` 挪到 `ChatClientMiddleware` **之前**注册（它变成外层、先压完再交给闸门），或把配对闸门**再挂一次在压缩的内层**（贴着端点）。两种写法等价，别反过来挪——挪到外层的是闸门，就还是看不见压缩结果。
2. **误删审批轮**（`ToolCallPairGuard.cs:90-94`）：豁免只给了「最后一条消息里的调用」。审批往返时消息是 `[assistant(tool_calls), user(approval-results)]`——调用不在最后一条里、也确实还没有 `FunctionResultContent` ⇒ 被判悬空**删掉**。模型这一轮看到的是「一句 approved=True，但不知道批准的是哪个工具」。
   - 修法：豁免规则加一条——`ToolApprovalRequestContent/ResponseContent` 涉及的 CallId 一律不算悬空。

### T3 ★ 剪枝的 locator 双重不可读 —— P1 确证　✅ 已修（第一批）

这条比原判更糟，两个独立断点都会让 locator 失效：

1. **被当成 category**：`ToolResultPruner.cs:84` 返回 `"toolout/" + fileName`。模型唯一的文件工具是 `read_file(path, category)`（`BuiltinTools.cs:2021-2035`），而 `rawPath` **含 `/` 时 `parts[0]` 会被当作 category**（`BuiltinTools.cs:2222-2227`）⇒ `catStr="toolout"`、`fileName="xxx.txt"`。`Enum.TryParse<FolderCategory>("toolout")` 必然失败，随后落到「技能名当 category」的纠正分支（`:2232-2251`），`SkillTemplates/toolout` 不存在 ⇒ 直接返回「无法解析目录分类 [toolout]」。
2. **目录本身就不是同一个**：即使 category 侥幸解析成 `Logs`，`_storage.GetFolder(prod, ver, Logs)` 走的是「工作空间 → 产品 → 版本 → Logs」（`StorageService.cs:987-1024`），而 `PersistToLogs` 写的是 `AppLogFiles.LogsDirectory` = `<BaseDirectory>/TestStudio/logs/toolout/`（`AppLogFiles.cs:39-40`）。**两条路径分属不同根，永远重叠不了。**

- 后果：剪枝一旦触发，全文对模型**永久不可达**，只能原样重跑——正是 `ToolResultPruner` 类注释里声明要消灭的死循环。而它又是 `BuiltinTools.MaxExecutionOutputChars=8000` 之上的第二道闸，所以「工具内部已落盘可读、中间件又剪成不可读」会叠加。
- **仓库内已有正确范式，照抄即可**：`BuiltinTools.TruncateOutput`（`:1176-1195`）落盘到 `GetFolder(prod, ver, Logs)` 并返回可执行指引 `read_file(category="Logs", path="<fileName>")`，这条链路是通的。
- 修法（择一）：
  - **A（推荐，改动最小）**：删掉 `ToolResultPruner.PersistToLogs` 的自建目录，复用 `BuiltinTools` 的落盘位置，locator 直接返回 `("Logs", fileName)` 二元组，文案渲染成 `read_file(category="Logs", path="xxx.txt")`。
  - **B**：`read_file` 增加 `logs:` 前缀分支，命中则走 `AppLogFiles.LogsDirectory`（需同时放行子目录 `toolout/`，注意别把路径穿越放进来）。
- ⚠️ 判据：`read_file(category="toolout", path="x.txt")` 今天必然返回「无法解析目录分类」，一条命令就能证实。

### T4 工具级重试不看幂等 —— P1 确证　✅ 已修（第二批）

`AgentMiddlewares.cs:570-581`：`ToolError.Classify` 判为 `Timeout / UpstreamBroken / NotFound` 就 `await next(context, ct)` 重跑一次，**不看工具是否有副作用**。

- 「超时」恰恰是「命令其实已经执行、只是没等到回执」的典型形态（`run_shell` 300s 超时会被 kill 进程树，但写文件类工具可能已经写完）。
- 修法：`next` 重跑前查 `ReadOnlyCallCache.IsMutating(functionName)`（或给 `AIFunction` 打个 `Idempotent` 标记），非幂等一律不重试，直接把 `TOOL_OUTCOME_UNKNOWN` 交回模型——`ToolCallRecovery.InterruptedResultText` 已经写好了这套措辞，复用它。

### T5 白名单大小写 —— P2 确证　✅ 已修（第五批）

`AgentFactory.cs:914`：`effectiveFilter.Contains(t.Name)`，`List<string>.Contains` 是**大小写敏感**的。UI 白名单里写成 `run_shell` / `RunShell` 而 `AIFunction.Name` 是另一种大小写时，工具静默消失，且日志里只有「call N tools」看不出少了谁。仓库铁律 23 已经记过同一个坑（tools/Tools），这里是它的第二现场。

### T6 子 Agent 缓存键漏 instructions —— P2 确证　✅ 已修（第五批）

`SubAgentHost.cs:311-316` 的 `CacheKey` = `key|shell|maxTurns|tools`，**不含定义正文**。注释写「用户改了 md（哪怕 key 没变）也不会命中旧实例」，实现只覆盖了 frontmatter 的四个字段。改正文（职责、纪律、交付格式）必须重启才生效。

### T7 缓存失效名单靠手写 —— P3 高置信　✅ 已修（第五批）

`ReadOnlyCallCache.cs:49-58` 的 `Mutating` 是硬编码枚举。新增任何写盘工具忘了加进来 ⇒ 写完之后读缓存不清 ⇒ 模型拿到旧内容，且**没有任何日志能看出来**。建议反转为「只读白名单」（只有显式列入 `Cacheable` 的才缓存，其余一律视为 mutating 清表）——安全侧默认成立。

### T8 同名工具会在运行时炸 —— P2 确证　✅ 已修（第五批）

- 框架的 `ApprovalNotRequiredFunctionBypassingChatClient` 会按**工具名（`StringComparer.Ordinal`）去重**，遇到两个**不同实例的同名工具**直接抛 `InvalidOperationException`。
- 我们的工具来自 6 个来源（`AgentFactoryTools.GetBuiltinTools` / `GetExtraTools` / 动态技能 / SOS / 企业微信 / MCP / A2A / `shellTool` / 计划 / 记忆 / todo / goal / 交互 / 黑板 / 子 Agent），全部 `tools.Add` 后**没有做重名断言**。
- 目前没炸说明当前集合恰好不重名，但这是「加一个工具就炸启动」的隐患，而且报错现场离根因很远。
- 修法：`toolRouting.SetAllTools(tools)`（`AgentFactory.cs:1065`）那一行后面加一次 `GroupBy(Name).Where(g=>g.Count()>1)` 断言 + 明确日志（指出两个来源），比让框架在第一次对话时抛更可查。


---

## 6. token 优化

### K1 ★★ 第一个「稳定块」每问都变 —— P1 确证　✅ 已修（第二批）

- `AgentFactory.cs:1132-1147` 的排序思路是对的（变化频率从低到高），第一条注释明确写「顺序即成本」。
- 但第一段 `PromptContextProvider` 内部是**按用户问题筛 SOP 段落**的（`PromptContextProvider.cs:56-72`：`IsSectionRelevant(userText, section)`）。
- 结论：只要用户换一个问题，system prompt 的第一段内容就变 ⇒ **前缀缓存从第 1 个 token 起全部失效**，后面精心排的「配置级 / 会话级 / 每问级」全部白排。
- 修法（二选一）：
  - a) 稳定优先：把 SOP **全量**放前面（它是常量），把「本轮命中哪节」做成尾部的一行提示（「本轮相关：第 3、7 节」）；
  - b) 缓存优先：把动态段落从 Instructions 挪到最后一段（新加一个 `SopSelectorContextProvider` 挂在链尾，PromptContextProvider 只出全量）。
- 顺带：`unitTestMemory` / `totalTestMemory` 的「新增用例」也在第 ③ 段，生成过用例之后每轮都变，同样要往链尾挪。

### K2 子 Agent 用量不进父汇总 —— P2 确证　✅ 已修（第三批）

> 落地：`TokenMeter.Begin(onEnd, reuseIfPresent)` 复用父盒子 + 基线差分——父汇总含子消耗，子回调只报自己的增量。

`TokenMeter.Begin` 会**覆盖** `AsyncLocal` 的 box（`TokenMeter.cs:98-104`），子 Agent 的 `SendAsync` 又 `Begin` 一次（`AgentService.cs:505`）⇒ 父的 summary 完全不含子 Agent 消耗。而 `SubAgentTools` 把子 Agent 的 `LastPromptTokens` 塞进任务快照（`SubAgentTools.cs:286-290`），说明作者知道这笔账要算，只是没汇总。

建议：`Begin` 增加「若已有 box 则共用」的模式（与 L5 的 `RunBudgetGuard` 同一种改法），父 run 结束时就能报出含委派的真实总量。

### K3 偏好提取的计数器是全局的 —— P2 确证　✅ 已修（第七批）

`UnitTestMemory.cs:42` 的 `ExtractAttempts` 存在 `autotest-memory.json`（全局），`119-132` 达到 2 次后**永久停止**提取。语义上它是「这个会话试过了」，实现是「这个产品试过了」——新会话里用户明确说「用 pytest」，也不会再提取。建议按 `sessionDbKey` 分桶，或改成「本会话最多 2 次 + 全局上限 50 次」。

### K4 ★ PII 占位符串号 —— P1 确证　✅ 已修（第一批）

- `RedactCore`（`PiiRedactor.cs:127-157`）的 `seq` 是**函数内局部变量，从 0 开始**；`RedactMessagesCore`（`178-225`）**每条消息调一次** `RedactCore`，共用一个 `map`。
- 于是：消息 1 的 `1.2.3.4` → `[IP_1]`，消息 2 的 `9.9.9.9` → **也是 `[IP_1]`**，`map["[IP_1]"]` 被后者覆盖。
- `Restore`（`228-238`）按 map 还原文，生成类任务的方案里所有 `[IP_1]` 都会被还原成**同一个（最后一个）IP**——数据串台，而且看起来完全正常。
- 修法：`seq` 提到 `RedactMessagesCore` 的作用域（每批一个计数器），或占位符带内容哈希。

### K5 工具集与消息集的前缀漂移　✅ 已修（第六批）

- 工具侧已经用 `monotonic` 单调挂载缓解（`ToolRouting.cs:59-66`，注释把「这是笔交易」写得很清楚，赞）。
- 消息侧没有对应处理：`TrimToBudget` 每轮从**头部**削，消息数组的起点每轮都在动 ⇒ 消息段前缀同样失效。上面 C5 的「加自增 Seq」与这里可以一起做：削历史时**整 User 轮对齐**，不要削到一半。

---

## 7. 提示词优化

### P1 SOP 清洗会删出语义断裂 —— P2 高置信　✅ 已修（第七批）

`PromptContextProvider.cs:124-159`：只要一行里出现「调用/使用/执行」且含某个被禁工具名，**整行删掉**。多步 SOP 是有序列表，删掉第 2 步会留下「1 → 3 → 4」，模型会自己编一个第 2 步。另外 `criticalTools` 只硬编码 5 个（`145-150`），与 `AgentFactory.cs:330-340` 的另外 5 个是**两份独立真源**，改一处必漂移。

建议：改成「把该行的工具名替换成 `（已禁用，此步跳过）`」而不是删行；两份 `criticalTools` 合并到 `ToolGapPolicy`（已经有这个类，`AgentFactory.cs:1114` 在用）。

### P2 死代码：`CleanupInstructions` 有第二份实现 —— P3 确证　✅ 已修（第七批，已删除）

`AgentFactory.CleanupInstructions`（`295-340`）全仓只有注释在引用 ⇒ 死代码，且与 P1 是同一件事的两份实现，**改错地方的代价是「改了没生效」**。建议直接删，把 `criticalTools` 的唯一真源留在 `ToolGapPolicy`。

### P3 提示词文件改动不生效 —— P3 确证　✅ 已修（第七批）

`PromptService.GetPrompt`（`53-70`）**只有文件不存在时才重读盘**。用户在「提示词」界面之外直接改 `prompt_role.txt`，必须重启才生效；`UpdatePrompt` 走的是缓存写入，所以 UI 改是生效的——这两条路径行为不一致，容易误判「提示词改了没用」。

建议：`GetPrompt` 加 `File.GetLastWriteTimeUtc` 比对（`ProjectInstructionsContextProvider.CurrentOptions` 已经这么做了，抄过来即可，`79-97`）。

---

## 8. 与 pi / deepseek-harness 的对照

| 主题 | pi / dsh 的做法 | 本仓状态 |
|---|---|---|
| 循环终止 | pi：`terminate` 显式决策 + 「无终答」单独报错 | `Terminate` 已移植（RunBudgetGuard）；「无终答」缺（L2） |
| 工具结果溢出 | dsh `spill`：落盘 + 不透明 locator | 已移植（ToolResultPruner），但 locator 两头都断（T3） |
| 截断的工具调用 | pi `failToolCallsFromTruncatedMessage` | 已移植且做得更细（流式累积 CallId），赞 |
| 崩溃恢复 | dsh `openTurnClosers` | 已移植（ToolCallRecovery），顺序也对（在闸门之前） |
| 历史切点 | pi `findCutPoint`：切点绝不落在 toolResult 上 | 已移植（TrimToBudget 尾部 while）✅ |
| 上下文压缩 | pi：阈值 + 摘要 + 保留最近 N 轮，**压缩结果落盘** | 有，但索引每轮重建、结果不落盘（C1） |
| 前缀缓存 | pi：稳定内容在前、易变在后，且有 cache 抖动告警 | 有排序 + `CacheChurnDetector`，但第一段自己就是易变的（K1） |
| 预算 | pi `finishTurn` 在代码层收口 | 已移植，但父子不共享、「共享」注释与实现相反（L5） |
| 会话隔离 | pi 同 session 并发请求直接拒绝 | 本仓靠 UI 串行 + `GateFor`，`GetSessionAsync` 无锁（低风险） |
| **注入通道** | dsh 把摘要、运行时快照、技能目录、AGENTS.md、子 Agent 身份**全塞进 `user/message`** ⇒ 用户原话与系统注入同角色，靠内容前缀区分 | 本仓全部走 `Instructions`（`PromptContextProvider` / `WorkflowHintsProvider` / `ProjectInstructionsContextProvider`），对话语义干净 |
| **输出阈值** | dsh 有多套独立阈值，超限时相互覆盖 | `ToolResultPruner.InlineLimit` 与 `BuiltinTools.MaxExecutionOutputChars` **已对齐 8000**（2026-11-14 统一），不叠加 ✅；但两道闸的 locator 一致性问题仍在（T3） |

**关于「注入通道」这一行，值得单独说明**：本仓选择 Instructions 而不是 user 消息，在**对话语义**上是正确的一步——dsh 那边必须靠前缀约定去猜「这条 user 消息到底是用户说的还是系统塞的」，而 `AgentRequestMessageSourceType` 这类元数据在持久化后就丢了。代价是三条，且都已在上面立了案：

- Instructions **不进 `messages`**，所以压缩、裁剪、配对闸门全都看不见它 ⇒ 预算不含它（C4）、压缩救不了它；
- Instructions 按 Provider **注册顺序拼接**（`AIContext.InvokingCoreAsync` 的 `a + "\n" + b`），所以「哪一段在前」直接决定前缀缓存能否命中 ⇒ **K1 就是这么来的**：第一个 Provider 的内容按用户问题变化，等于每问都从第一个 token 开始失效；
- 它无法被 `ChatHistoryProvider` 的存储过滤区分（H1 的另一面：我们过滤的是 `Messages`，Instructions 本来就不在存储口径里，反而是安全的）。

换句话说：**dsh 的坑我们没踩（✅），但换来了「Instructions 在预算与压缩视野之外」这个新约束**——这也是为什么 §9 把 K1 单列一条、把 C4 归到 P2 而不是 P1。

---

## 9. 建议修复顺序

**第一批（改一处、收益立现，风险低）—— ✅ 2026-11-15 已全部落地，见本节末的落地记录**

1. H1：历史存储过滤掉 `AIContextProvider` 源（1 行构造参数）。
2. T1：GLM 兼容层保留 `FunctionCall/FunctionResult` 结构（改 switch 两个 case）。
3. K4：`seq` 提到批次作用域（1 处作用域调整）。
4. L3：非流式取消改成抛 + 统一结局（删掉伪造 response）。
5. T3：`ToolResultPruner.PersistToLogs` 改用 `GetFolder(prod, ver, Logs)`，locator 渲染成 `read_file(category="Logs", path=...)`（照抄 `BuiltinTools.TruncateOutput` 已在跑的范式，落盘位置对齐即可）。

> 第一批评级依据：5 条全是**局部、可单测、不碰数据模型**的改动；除 T3 外都只影响单次请求的行为。T3 涉及落盘路径，改完必须手动跑一次 `read_file(category="Logs", path="toolout-xxx.txt")` 确认能读到，别只看单测。

### 第一批落地记录（2026-11-15）

| # | 落点 | 关键实现 | 回归保护 |
|---|---|---|---|
| H1 | `VectorChatHistoryProvider` 新增 `_storageFilter` + 构造参数 `storageInputRequestMessageFilter` | 默认 `DefaultStorageFilter` 排除 `AIContextProvider` / `ChatHistory`；`StoreChatHistoryAsync` 只过滤 **RequestMessages**（ResponseMessages 是模型产出）；空批不写 | `AgentRuntimeAuditRegressionTests.StorageFilter_DropsContextProviderMessages` |
| T1 | `GlmCompatibilityMiddleware.Sanitize` 按「有没有工具协议」分两路 | 含 `FunctionCall/Result/Approval` ⇒ 结构原样保留（**这是 P0 修复点**）；不含 ⇒ 维持旧的「合并成一条字符串」（1210 规避不能丢）。新增门面 `GlmCompatibilityMiddleware.Sanitize` 供测试引用 | `GlmSanitize_KeepsFunctionCallStructure` / `…KeepsFunctionResultStructure` / `…StillFlattensPlainMultiContent` |
| K4 | `PiiRedactor` 新增 `RedactCounter`（引用类型，避开 `Regex` lambda 不能捕获 `ref` 的 CS1628） | 计数器建在**批次**作用域；`RedactedCount` 改用累计命中数（旧实现用 `map.Count`，同 key 覆盖时会漏计） | `PiiPlaceholders_DoNotCollideAcrossMessages` |
| L3 | 删 `ChatClientMiddleware` 的两个取消 catch；`AgentService.SendAsync` 加 `catch (OperationCanceledException) when (ct…)` | 取消统一成「先 `ReportOutcome(Cancelled())` 再 throw」，与流式同契约。GenerateService 里那段 `catch (OperationCanceledException)` 从此不再是死代码 | `verify-tool-approval` **72/0** |
| T3 | `ToolResultPruner` 文案改成可执行调用；`BuiltinTools` 新增 `TryResolveLogsPath` 日志目录兜底 | locator `"toolout/x.txt"` → `read_file(category="toolout", path="x.txt")`；读侧按「枚举 → 日志子目录 → 技能名」顺序解析，并做根目录前缀校验防穿越 | `LogsLocator_ResolvesToRealFile_AndRejectsTraversal` + 两条既有断言改指向 |

**验证结果**：`AgentRuntimeAuditRegressionTests` 6/6、`ToolResultPrunerTests` 7/7、`ToolCallPairGuardTests` 10/10、
`HistoryTrimPairingTests` 3/3、`AgentMessageLogTests` 11/11、`AgentContextBudgetTests` 7/7、
`AgentRunOutcomeTests` 9/9、`AgentApprovalChannelTests` 6/6、`verify-tool-approval` 72/0。
编译：`Agent` 0 警告 0 错误、`Test` 0 错误（23 个既有 xUnit 分析器警告）。

**两条既有断言改指向**（规则仍有效、只是形式变了，按铁律改指向不删断）：
`ToolResultPrunerTests.WithPersist_IncludesLocator` 与 `ToolCallPairGuardTests.PrunedLongResult_StillHasHeadAndTail_AndLocatorHint`
原来断言 `Contain("toolout/x.txt")`，现在断言 `Contain("read_file(category=\"toolout\", path=\"x.txt\")")`。

**未覆盖 / 留给真机**：
- H1 的实际效果（`chat_history.db` 里不再出现文档段落）要跑一次开 RAG 的会话才能确认。
- L3 的取消在 UI 侧的表现（点停止后气泡只出提示条、不再出现一句「已取消。」）需真机走查。
- T3 已用单测钉住路径解析，但「模型真的照着文案去调 `read_file`」属模型行为，需一次长输出任务观察。

**第二批（要真机验证）—— ✅ 2026-11-15 已全部落地，落地记录见本批末尾**

6. C5：`ChatHistoryItem` 加 `Seq` 列，按序号排序（涉及老库兼容，可参考 `RagSchema.MissingColumns` 的删库重建套路）。
7. T2：压缩移到 `ChatClientMiddleware` 之前（或双挂闸门）；审批 CallId 豁免悬空判定。
8. L1 + L2：`maxTurns` 硬闸 + 「无终答」结局。
9. T4：非幂等工具不重试。
10. K1：SOP 段落选择挪到链尾（改完用 `[缓存未命中]` 日志验证命中率变化）。
11. C7：压缩失败降级（try/catch 原样放行）+ 给压缩层异常打 `NoModelRetry` 标记断开嵌套重试。

### 第二批落地记录（2026-11-15）

| # | 落点 | 关键实现 | 回归保护 |
|---|---|---|---|
| C5 | `ChatHistoryItem` 加 `Seq`；`StoreChatHistoryAsync` 批内递增；读取按 `(Timestamp, Seq)` 升序重排 | `Seq = Unix毫秒 × 1000 + 批内下标`（自身带时间序 ⇒ **老数据 Seq=0 无需迁移**，仍以 Timestamp 为主键）。顺带把 `Reverse()` 换成显式排序：旧写法假设"Descending 取回的 N 条内部次序与时间严格相反"，同毫秒时不成立 | 无法单测（需真实 VectorStore）→ 真机 |
| T2a | `SanitizeMessagesForEndpoint` 新增 `hasApprovalRound` | 审批往返**整轮跳过配对修复**：降级后 `ToolApprovalRequestContent.ToolCall` 结构已丢、`ToolApprovalResponseContent` 不带 CallId ⇒ 任何配对判断都是盲删，宁可不修 | `verify-tool-approval` 72/0 |
| T2b | `AgentFactory` 把 `.UseAIContextProviders(CompactionProvider)` 挪到 `ChatClientMiddleware` **之前** | 「先 Use = 外层」⇒ 压缩先跑、闸门看到压缩产物；同时压缩落在 `ModelRetry` 外层 ⇒ 重试不再重复压缩。**不能反过来挪闸门**（否则闸门前面的审批降级 / 崩溃恢复就看不到了） | `ToolCallPairGuardTests` 10/10 |
| C7 | 新增 `Providers/SafeCompactionProvider`（包 `CompactionProvider`） | `Invoking` 失败 ⇒ 记 warn + 返回**空 AIContext**（本轮不压缩、原样放行），其余生命周期原样转发。异常被就地吃掉 ⇒ 主链 `ModelRetry` 看不到 ⇒ 摘要放大从 4×4=16 次降到 1×4=4 次。`OperationCanceledException` 不吞 | 真机（注入网关 502） |
| T4 | `ToolCallMiddleware` 重试判定加 `safeToRetry = !ReadOnlyCallCache.IsMutating(name)` | Timeout 是「已执行但没回执」的典型形态，副作用工具重跑会重复写入。未命中 `Mutating` 的工具行为不变（不引入新回归）；不重试时打一行 `[不重试]` 日志，否则排障看不出差别 | 真机（沙箱里砍进程） |
| L1 | `RunBudgetGuard.Begin(sessionId, maxIterations)`；`AgentService.MaxIterationsOverride`；`CreateSubAgent` 灌 `descriptor.MaxTurns` | `maxTurns` 从「只写在提示词里」变成真会拦人的判据。子 Agent 定义 3~12 步从此生效，不再由 FICC 的常量 40 兜底 | `RunBudget_MaxIterationsOverride_BlocksAtConfiguredTurn` |
| L8 | `RunBudgetGuard.TryBlock` 的轮次判据 `>` → `>=`（且 `iteration > 0`） | 修死条款：FICC 上限 40 与默认 `MaxIterations=40` 重合时 `> 40` 永不触发 | 同上（第 3 轮触发 maxTurns=3） |
| L2 | `AgentStopReason.NoFinalAnswer` + `AgentNotice.NoFinalAnswer()` + `AgentRunOutcome.NoFinalAnswer()`；流式累计 `answerChars`（只算正文不含思考）、非流式用 `_callTrace.Count` | 判据「跑过工具 + 正文为空」⇒ 产出 `Stopped` + 提示条，不再静默 `Completed`。没跑工具的空回复不报（那是正常拒绝） | 3 条（Stopped / 可续 / 与 Cancelled 区分） |
| K1 | `PromptContextProvider` 拆两半：它自己只输出稳定段；新增 `Providers/SopSectionContextProvider` 输出按问题筛的段落 | `IsSectionRelevant` 改成 `internal static` 做**唯一真源**（不复制第二份）。`SopSectionContextProvider` 与 `WorkflowHintsProvider`（同样按问题+挂载集过滤）都挪到 ④ 尾部 | `ContextProviderOrderTests` 4/4（原 3 + 新增 `VolatileSopSections_AreInTheTail`） |

**验证结果**：单测 **108 项全绿** —— `AgentRuntimeAuditBatch2Tests` 5、`AgentRuntimeAuditRegressionTests` 6、
`ContextProviderOrderTests` 4、`AgentRunOutcomeTests` 9、`AgentContextBudgetTests` 7、
`HistoryTrimPairingTests` 3、`AgentMessageLogTests` 11、`ToolCallPairGuardTests` 10、`ToolResultPrunerTests` 7、
`IntentLexiconTests` 14、`WorkflowHintsRoutingTests` 7、`ToolRoutingTests` 19、`AgentApprovalChannelTests` 6。
契约：`verify-tool-approval` **72/0**、`verify-subagent` **199/0**、`verify-context-status` **28/0**、
`verify-tool-routing-coverage` **21/0**。编译：`Agent` 0 警告 0 错误、`Test` 0 错误。

**一条既有契约改指向 + 加强**：`ContextProviderOrderTests.StablePromptComesBeforeEveryVolatileProvider`
原来断言装配块里出现 `new PromptContextProvider`，拆分后该字面量变成变量 `promptProvider,` ⇒ 改指向；
同时**新增** `VolatileSopSections_AreInTheTail`（易变 SOP 段必须在 ④ 之后），
否则「修好又被挪回去」只表现为账单变贵、没有任何红。

**未覆盖 / 留给真机**：
- C5：新老会话混读的次序（老记录 Seq=0 + 新记录大值）要跑一次"老会话继续聊"确认工具配对不断。
- C7：注入网关 502 观察「本轮不压缩但请求成功」，并数 `[Compaction]` 日志条数应从最坏 16 降到 ≤4。
- T4：沙箱里砍掉 `RunShellCommand` 的进程树，确认不会自动重跑。
- L1：子 Agent 的 `maxTurns` 真拦人（日志里应出现 `[run-budget] ... N 轮上限`）。
- L2：工具全被拦时气泡应出现「没有输出结论」提示条，而不是空白。
- K1：`logs/TokenUsage/*.log` 的 `[缓存未命中]` 频次应明显下降（工具集签名未变时）。

**第三批（结构性）—— ✅ 2026-11-15 已全部落地**

12. C1：压缩搬到历史读取侧（`ProvideChatHistoryAsync`），去掉 `CompactionProvider`。
13. C3：会话导出剥离压缩索引。
14. K2 / L5：`TokenMeter` 与 `RunBudgetGuard` 都改成「可复用父级 box」。

### 第三批落地记录（2026-11-15）

| # | 落点 | 关键实现 | 回归保护 |
|---|---|---|---|
| C3 | 新增 `Services/SessionStateTrimmer.cs`（**纯 JSON 变换**，不碰 Session 对象） | `ExportSessionAsync` 落盘前递归摘掉所有 `messagegroups` 属性；某个 `stateBag` 条目被摘空 ⇒ 整条删除，让 Provider 下次走全新初始化。剥掉是**安全**的：索引是派生状态，`state.MessageGroups.Count == 0` 时 `CompactionProvider` 会 `CompactionMessageIndex.Create(messageList)` 从真实历史重建。**裁剪失败一律返回原文**（宁可文件大，绝不能因裁剪把会话弄丢） | `AgentRuntimeAuditBatch3Tests` 8 条（摘除/保留兄弟字段/递归/无命中不重写/不误伤正文/坏 JSON 兜底/JsonElement 重载/空值） |
| K2 | `TokenMeter.Begin(onEnd, reuseIfPresent)` + `SharedScope` | 委派时**不换 `Current.Value`**，只记一份 `Baseline`：用量累加进父盒子（父汇总含委派消耗），回调报**本次增量**（子 Agent 的 `LastPromptTokens` 不被父累计值污染）。模型/来源集合要复制后才能差分；差分空则退回全集，别写 `unknown` | 3 条（父含子 / 默认仍隔离 / 无父时自建） |
| L5 | `RunBudgetGuard` 拆两层：`SharedCounters`（调用数/同参重复/墙钟/拦截数，父子一份）+ `RunState`（各自预算与轮次水位） | `Begin(..., reuseIfPresent)`；`AgentService.IsDelegatedRun`（仅 `CreateSubAgent` 置 true）。★ **轮次上限必须是各自的**：若连预算也共享，子 Agent 的 `maxTurns` 会被父的 40 覆盖，第二批刚修好的 L1 立刻失效 | 4 条（计数合并 / 轮次仍按自己的 / 重开不能洗掉同参计数 / 无父时新建） |
| C1 | 压缩从 chatClient 层搬到 `VectorChatHistoryProvider.CompactAsync`；`AgentFactory` 只传一个 `compactor` 委托（`CompactionProvider.CompactAsync` 的 ad-hoc 入口） | 顺序 = **先 `TrimToBudget` 再压缩**（与旧实现「Agent 先裁、chatClient 层再压」的净效果一致）。输入确定 ⇒ 不存在「`Update` 找不到上次尾巴 → 全量重建 → 决策全丢」；不再写 `session.StateBag`（C3 的根源）；天然在 `ModelRetry` 外层。失败降级搬成 `SafeCompactAsync`（静态、可测），**`SafeCompactionProvider` 因此删除** | 6 条（无钩子同一份 / 应用结果 / 钩子看到的是裁好的列表 / 失败降级 / 用户取消不吞 / 静态钉住落点） |

**验证结果**：单测 **168 项全绿**（第二批 108 + 第三批 `AgentRuntimeAuditBatch3Tests` 21 + `RunBudgetGuardTests`/`TokenUsageSummaryTests`/`AiModelLimitsTests` 等既有项）。
契约：`verify-tool-approval` **72/0**、`verify-subagent` **199/0**、`verify-context-status` **28/0**、
`verify-tool-routing-coverage` **21/0**。编译：`Agent` 0 警告 0 错误、`Test` 0 错误。

**C7 的兜底没有随重构丢掉，但落点变了**：`SafeCompactionProvider` 整类删除（它包的 `CompactionProvider` 已不在链上），
`try/catch + warn + 原样放行` 的语义搬进 `VectorChatHistoryProvider.SafeCompactAsync`。
于是原计划「11 号与 12 号是同一处代码的两种修法」的注记兑现：**先做 C7 再做 C1** 的顺序让兜底逻辑有了明确的搬入点。

**未覆盖 / 留给真机**：
- C3：真机存一次长会话，看会话头 `SessionStateJson` 字节数应**不再随轮数平方增长**；老会话文件里的 `messagegroups` 打开后仍能正常恢复（导入侧不裁剪，靠框架自己重建）。
- C1：`[Compaction]` 标签的条数应从「每轮一条」变成「按需」；★ **残留成本要如实记**：压缩现在是**无状态**的，
  当历史真的越过摘要阈值时，每轮服务调用仍会各做一次摘要——想消掉它需要「按会话缓存摘要段」，属下一批。
  另外进度/画布类工具输出折叠后**回执文本会变**（旧实现每轮重建，行为等价），真机需确认模型不再"看不懂上一步结果"。
- K2 / L5：委派一次，检查 `[Token] 入/出` 汇总是否含子 Agent 消耗；日志里 `[run-budget]` 应成组出现而不再各算各的。

---

### 第四~七批落地记录（2026-11-15，余下 17 条）

> 这三批按「循环实例态 → 工具装配 → 上下文与历史 → token/提示词」分组，改完每批立刻补单测。
> 真机判据已按条目搬进 [`agent-runtime-postfix-testplan-2026-11-15.md`](./agent-runtime-postfix-testplan-2026-11-15.md)。

| # | 批次 | 关键实现 | 回归保护 |
|---|---|---|---|
| L4 | 四 | `roundToolCalls` 声明在 while 外、**每轮头清零**；两处 `toolCallCount++` 旁同步 `roundToolCalls++`；续写判据改用它 | Batch4 |
| L6 | 四 | 新增 `ResetPerRunState()`，`SendAsync` 与 `SendStreamingAsync` **都调**（后者原先只清 `_steerAppliedCount`） | Batch4（数调用点） |
| L7 | 四 | `_approvalPending` 标记 + watchdog 开头 `if (Interlocked.Read(...) != 0) return;`；`ResolveApproval` 前后 `try/finally` 置位/复位 | Batch4 |
| T5 | 五 | 白名单先转 `HashSet(OrdinalIgnoreCase)` 再 `Contains`（`List.Contains` 大小写敏感是铁律 23 的第二现场） | Batch5 |
| T6 | 五 | `CacheKey` 追加 `\|BodyHash(instructions)`（FNV-1a 64，先归一 `\r\n`） | Batch5 |
| T7 | 五 | `ReadOnlyCallCache` 新增 `Harmless`（todo/记忆/goal）+ `MayInvalidateCache`（空⇒true、Cacheable⇒false、Harmless⇒false、其余⇒true）；**`Mutating` 只留给 T4** | Batch5 |
| T8 | 五 | `SetAllTools` 后 `GroupBy(Name)` 去重 + `[工具重名]` error 日志 + 保留首次出现者，整段 try/catch 不抛 | Batch5 |
| C2 | 六 | `OnDemandContextProvider` 类级 XML 注释写死「`RequirePerServiceCallChatHistoryPersistence` ⇒ `AIContext.Messages` = 本轮输入」，需要历史的子类必须自己读库 | Batch6 |
| C4 | 六 | `AiModelLimits` 加 `TokensPerChar=0.6` / `EstimateTokens` / `HistoryTokenBudget`；`DescribeRequestShape` 追加 `(≈Ntok)`、`ContextBudgetMeter.Format` 追加 `estTok=a->b`（**保留原前缀**，既有断言全部改指向不删） | Batch6 |
| C6 | 六 | 压缩阈值块加单位警告：`UTF-8 字节/4` 的估算 token，不是真分词器；「不要按窗口 128k 设 100k」 | Batch6 |
| K5 | 六 | `TrimToBudget` 在 toolResult 回退**之后**再对齐用户轮；`alignExtraCap = max(charBudget/4, 200)`，且**先判代价再判命中** | Batch6 + `HistoryTrimPairingTests` |
| H2 | 六 | 追加式**镜像** `_mirror`（不是版本号缓存——持久化逐次 bump 会永远 miss）+ `MirrorResyncEvery=16` 定期回源自愈 | Batch6 |
| H3 | 六 | `GetChatHistoryAsync(limit: 0)` 默认取 `_messageLimit`，UI 与模型同 60 条 | Batch6 |
| H4 | 六 | `DeleteSessionHistoryAsync` 末尾 `ClearMirror` + `AgentSessionLog.PurgeArtifacts`（删 `<sid>.jsonl` / `.messages.jsonl` / `goals/<sid>.json` / `memory/<sid>.md`，逐文件 try/catch、非法字符经 `Sanitize`、全程不抛） | Batch6 + `AgentSessionLogTests` |
| K3 | 七 | `UnitTestContext.SessionExtractAttempts`（`[JsonIgnore]`，不落盘）与会话级上限 2；全局 `ExtractAttempts` 只做 50 次防呆；判据**先会话后全局** | Batch7（5 条） |
| P1 | 七 | `ToolGapPolicy.CriticalTools` 收敛成**唯一真源**（7 个 = 两份旧名单并集）；`ScrubDisabledToolInstructions` 改「替换成占位」、判据从「行里有动作词」改成「行里出现核心工具名」、**标题行跳过** | Batch7（7 条） |
| P2 | 七 | 删除 `AgentFactory.CleanupInstructions` + `ContainsDisabledCoreTool` 及注释里的历史引用，原地留一段「这里曾经有什么、别加回来」 | Batch7（2 条） |
| P3 | 七 | `PromptService` 记 `(mtime, length)` 指纹；`GetPrompt` 合并判据「文件被删 **或** 被外部改过」；四条读写路径都 `RecordFileStamp`；检测到外部改动打 alert 日志 | Batch7（4 条） |

**验证结果**：单测 **325 项全绿**（Batch2 5 / Batch3 21 / Batch4 3 / Batch5 16 / Batch6 13 / Batch7 18 +
`AgentRuntimeAuditRegressionTests` 6 + `ChatHistorySchemaTests` 8 + `ChatHistorySchemaSqliteVecTests` 2 +
既有相邻模块回归）；契约 **11 套全绿**（`verify-tool-approval 72/0`、`verify-ui-perf 13/0`、
`verify-tool-gap 18/0`、`verify-context-status 28/0`、`verify-tool-routing-coverage 21/0`、
`verify-a2a 20/0`、`verify-chat-image 38/0`、`verify-paste-image 7/0`、`verify-mode-switch 15/0`、
`verify-subagent` / `verify-working-memory` 退出码 0）。编译：`Agent` 0 警告 0 错误、`Test` 0 错误。

**C5 的真机补刀（同日深夜，见 §3 C5 小节）**：C5 只加字段没做表结构迁移，老库缺 `Seq` 列 ⇒
每条消息读历史都崩。已新增 `Services/ChatHistorySchema.cs`（`ALTER TABLE ADD COLUMN`，**不删库**），
在 `AgentFactory` 建库前调用，并补 10 条回归（含**用真 SqliteVec 复现崩溃 → 迁移后可读**的端到端用例）。
★ 部署注意：这次多了一个新文件，`Agent.dll` 必须重新复制到产品 bin，只重启进程不够。

**两条既有断言改指向（规则仍有效、只是形状变了）**：
- `AgentContextBudgetTests.TrimToBudget_ShouldDropOldestFirst_WhenOverBudget`：K5 对齐后 3 条夹具会被拖回上一条 User，
  改成 4 条夹具且切点落在 User 上 —— 该用例继续只负责「超预算先丢最旧」，对齐的代价上限由 `K5_AlignmentIsBounded` 负责。
- `P1_NonActionLinesAreUntouched` 拆成 `P1_HeadingLinesAreUntouched` + `P1_LineWithoutActionWordIsStillScrubbed`
  —— 补刀把「必须含动作词」的旧判据换成「出现核心工具名」，被禁用的工具不再从「用 ConnectHost 连主机」这类行漏过。

**未覆盖 / 留给真机**（逐条见测试方案文档）：
C5 新老混读、C7 502/400 两种失败、T4 砍进程、L1 `maxTurns` 真拦人、L2 空白气泡改提示条、
K1 缓存命中率、K3 新会话可再提取、K5 前缀稳定性、H2 长会话 UI 卡顿、H3 60 条一致、
H4 删会话后磁盘清空、P1 占位不消失、P3 改文件即生效、T6 改正文即生效、T8 重名日志。

---

## 10. 怎么证实/证伪（不改代码）

| 结论 | 判据 |
|---|---|
| C1 压缩每轮重建 | `logs/TokenUsage/<date>.log` 里单次任务的 `[Compaction]` 条数 > 1，且 In 值相近 |
| K1 前缀缓存失效 | 同文件 `[缓存未命中]` 连续告警，`工具集签名` 未变（说明变的是 messages / instructions） |
| L5 预算不共享 | 委派场景下 `[预算拦截]` 只出现在子 Agent 侧、父侧计数不涨 |
| T1 GLM 丢工具 | GLM 端点下抓一次请求体：assistant 消息里 `tool_calls` 缺失而 `content` 是纯文本 |
| T3 locator 不可读 | 让任一工具输出 >8000 字符触发剪枝，然后按 locator 原样调用 `read_file(category="toolout", path="<file>")` ⇒ 必回「无法解析目录分类」 |
| T4 重试副作用工具 | 让一个写文件工具返回 `Timeout`（可在沙箱里砍掉进程），看同一 CallId 是否被执行两次（比对文件 mtime 或工具日志条数） |
| C7 摘要失败的两个结局 | 压缩触发的那一轮让网关返 502：① 数 `[Compaction]` 标签条数（正常 1，最坏 16）；② 让网关返 400（`Retryable=false`）⇒ 整轮 `AgentResponse` 直接失败，而不是「继续但无摘要」 |
| H1 RAG 落库 | 问两次同一问题后 `LoadHistoryAsync` 出现两段相同文档；`chat_history.db` 里 MessageText 含文档片段 |
| C3 会话膨胀 | 会话头 `SessionStateJson` 的字节数随轮数线性增长，且等于整段会话正文量级 |

---

## 11. 附录：来自 agent-framework 内核精读的补强证据

这几条是审计完模块之后回头核对框架源码补上的，直接决定上面若干条的定级：

1. **FICC 的迭代上限是常量 40、不可配**（`FunctionInvokingChatClient.MAXIMUM_ITERATIONS_PER_REQUEST`），要改必须自己在 `AsAIAgent` 之前 `UseFunctionInvocation(configure:)` 包一层。⇒ 新增 L8；同时意味着「40 轮」这个天花板今天**由框架而不是我们**决定。
2. **`AgentResponse` 层完全不检查「残留的 `FunctionCallContent`」**：迭代耗尽 / 提前终止时，最后一条 assistant 消息可能带着一批永不执行的 `tool_call` 原样返回，框架不管。⇒ 加强 L2（我们也没查），而且这批悬空调用会在**下一轮**被 `ToolCallPairGuard` 当成悬空删掉（T2），表现为「模型说过要调工具，然后就没有然后了」。
3. **`ChatHistoryProvider` 默认的存储过滤只排除 `ChatHistory` 源**，官方在 `InMemoryChatHistoryProviderOptions.StorageInputRequestMessageFilter` 的注释里专门警告「provider 注入的消息默认会被落库」。⇒ 确认 H1 是真 bug 而不是误解。
4. **`PersistPartialMessagesOnCancellation` 默认 `false`**：取消时 `InvokedCoreAsync` 收到 `InvokeException` 直接返回，**不落库**。⇒ 流式取消后「用户那句话」和「已流出的半段回答」都不会进历史；下次对话模型不知道用户问过。这与 L3 是同一族问题的两面，建议一起定策（要保留半段回答就显式打开开关，并只存用户消息 + 已产出正文）。
5. **审批是「全有或全无」**：一个响应里只要含一个 `ApprovalRequiredAIFunction`，同响应里所有 `FunctionCallContent` 都变成 `ToolApprovalRequestContent`。⇒ `AgentService` 逐条弹窗是对的；但要注意「用户拒绝其中一个 = 整批都不执行」，我们的 `deniedStreak` 语义（有任一获批即清零）在这个前提下仍然成立。
6. **未答复的审批会在下一轮被自动 reject**。⇒ 崩溃/取消后遗留的审批请求不会挂死，这条不必自己做。
7. **`StateKeys` 在建 Agent 时做唯一性校验**，重复直接抛。⇒ 新增 Provider 时别用 `nameof` 之外的短名，避免与既有 key（`UnitTestMemory` / `knowledge_skills` / `PipelineCompactionStrategy`）撞。
8. **Provider 链的 `chatOptions` 是每次 run 的 clone**（`ChatOptions.Clone()`），不是共享实例。⇒ 我们在 `ToolRouting.Route` 里**原地修改 `options.Tools`**（`ToolRouting.cs:262`）是安全的（不会跨 run 泄漏），但 `RequestTools` 依赖「原对象」这一设计仍然脆弱，改动前请先读 `ToolRouting.cs:21-24` 的那段说明。


---

## 12. 补记：审计之外的 UI 层故障（U1，2026-11-15 晚真机）

> 编号用 `U` 组，与上面 34 条并列但**不在原审计范围内**（原审计只看 `src/Agent` 运行时）。
> 记在这里是为了「同一类现象只有一份结论」，不是为了凑数。

### U1 ★★ 气泡里的回复停在半句，而库里是完整的 —— P1 确证　✅ 已修

- **症状**：模型回答显示到「…或者，如果没有现成文档，你想要」就没了，气泡不再变化，用户以为回复被截断。
- **证据**（当天会话 `261110104628652`）：`logs/sessions/<sid>.messages.jsonl` 里那条 `assistant` 记录
  `len=349`，结尾是完整的一句「…来反向生成一份正式的功能测试方案？」——
  **内容一个字都没丢，丢的是"显示"**。`TokenUsage` 同一时刻 `Out: 691`，也远没到 `max_tokens`。
- **机理**（WPF 调度器优先级）：
  1. 流式刷新用 `Dispatcher.BeginInvoke(DispatcherPriority.Background, ...)` 排队，快照是**当时**的累积文本；
  2. `finally` 收尾用 `Dispatcher.InvokeAsync(...)`（默认 **Normal**）写入完整正文；
  3. Dispatcher **按优先级取任务、同优先级才 FIFO** ⇒ 收尾先跑，队列里更早入队但优先级更低的旧快照后跑；
  4. `ChatItem.Content` 的 setter 会**联动** `RenderedMarkdown`（排版真源，见 P0 流式改造）⇒
     旧快照不是"没更新"，而是**把气泡重绘成截断版**，并且此后没有任何东西会再修它。
  5. 节流间隔 150ms ⇒ 丢掉的正好是最后 0~150ms 的尾部（实测截断点与 150ms 边界吻合）。
- **为什么之前没暴露**：P0 把 `MarkdownViewer` 的绑定从 `Content` 换成 `RenderedMarkdown` 时，
  为省一次解析又加了「Content 变化只同步数据」的联动；这本身是对的，但它把
  「旧内容晚到」从『无害』升级成『覆盖重绘』。两处单独看都没问题，叠起来才是这个 bug。
- **修法**（`ChatPanelViewModel.SendStreamingAsync`）：**代次闸门**。
  - 每次排队领一个自增 `flushSeq`，落地前判 `if (seq <= appliedSeq) return;`；
  - 收尾时先领两个更大的代次（正文/思考**各一套**，共用会让思考刷新把待执行的正文刷新顶掉），
    在 `InvokeAsync` 里**先把 `appliedSeq` 顶上去**，再写完整正文 ⇒ 此后任何迟到的旧快照都被拒。
  - ★ **不能**改成「收尾也用 Background 靠 FIFO」：队列里可能混着 Normal 优先级的 UI 操作，
    顺序不归我们掌控；代次是唯一不依赖调度优先级的判据。
- **回归**：`verify-ui-perf` **U4b**（14/0）。这条 bug 靠单测守不住（单测里没有真实 Dispatcher），
  只能在 UI 契约里钉「代次闸门存在」，死代码式回退会立刻变红。
- **同类风险点（已确认无）**：`grep DispatcherPriority.Background` 全仓只有这两处流式刷新
  + 若干 Timer；非流式路径一次性赋值，不存在覆盖竞争。

---

## 13. 二次深挖（2026-11-16）：修完之后又找到 5 条

> 这一遍不是重读 34 条，而是反过来查**改过的代码**（改完最容易带出新的边界问题）
> 和**一直没人读的角落**（委派实例复用、并发写提示词）。
> 方法：先按"不变量"写随机化测试（`AgentDeepAuditTests`），让反例自己浮出来 ——
> 下面 D1 就是这么发现的（预算 2235 字实际装了 5614 字）。
> 编号用 `D` 组，与前面的 34 条并列、互不覆盖。

| # | 级别 | 问题 | 后果 | 状态 |
|---|---|---|---|---|
| D1 | **P1** | `TrimToBudget` 的「工具配对前挪」**没有代价上限** | 并行工具批次把字符预算撑爆（实测预算 2235 → 装 5614，最坏 8 万字） | ✅ 已修 |
| D2 | P2 | 子 Agent 实例按定义缓存复用，但 `AgentSession` **从不重置** | 同一子 Agent 的第二件活接着第一件的 60 条历史：上下文污染 + token 翻倍 + 旧约束仍生效 | ✅ 已修 |
| D3 | P2 | 截断与「无终答」**可同时成立** | 两条提示条并存，且 `OutputLength` 被 `NoFinalAnswer` 覆盖 ⇒ 用户失去"这是长度问题"的线索 | ✅ 已修 |
| D4 | P2 | `PromptService` 的**写路径不进锁** | UI 改提示词与后台读并发 ⇒ 字典撕裂 / 刚写的内容被旧值覆盖 | ✅ 已修 |
| D5 | P3 | `Seq` 基准是"本批 UnixMs×1000"，同毫秒两批会产生**重复 Seq** | tiebreak 退化成"由存储引擎决定"，正是 C5 要消灭的那个不确定性 | ✅ 已修 |
| D6 | P2 | C1 残留：压缩是纯函数 ⇒ 越过摘要阈值后**每次服务调用重跑一次摘要** | 一轮 10 次工具调用 = 10 次完整 LLM 摘要调用（最贵的那条重复支出） | ✅ 已缓解 |
| D7 | P3 | `ReadOnlyCallCache` 的 LRU **重复入队**：`Remember` 无条件 Enqueue 同一个 key | 队列无界增长（回收条件永远不触发）+ 淘汰拿过期重复 key 误删**新鲜条目** | ✅ 已修 |
| D8 | P2 | 子 Agent 任务登记表的 `EnsureLoaded` **双检锁是坏的**（翻标记出锁后才读文件、再进锁 Clear） | 并行扇出首次登记时，后到线程的快照被先到线程的加载 `Clear()` 整条抹掉 | ✅ 已修 |
| D9 | P2 | 任务/取消登记表是**实例**字段，落盘文件却是**进程级唯一** | 父与孙两把持久化锁并发写同一 json；孙层任务父侧查不到、取消不掉；整表覆盖丢记录 | ✅ 已修 |
| D10 | P2 | 委派清理取键用 `CurrentSessionDbKey`，而它**对子 Agent 恒为 null** | D2 的"清上一轮库行"永远清不到 ⇒ `chat_history.db` 仍被孤儿 key 撑大 | ✅ 已修 |
| D11 | P3 | 同步 `RunSubAgent` 不登记取消句柄；`StartSubAgent` 的 `Task.Run` 带了 cts.Token | 同步委派无法被 CancelSubAgent/停止按钮取消；"派出后立刻取消"的快照永远停在运行中 | ✅ 已修 |

### D1 ★ 工具配对前挪没有代价上限（`VectorChatHistoryProvider.TrimToBudget`）

- 原实现：`while (keepFrom > 0 && messages[keepFrom].Role == Tool) keepFrom--;`
  —— 一路退到第一条非 tool 消息。
- 为什么致命：并行工具调用会产生 `assistant(tool_calls) + tool × N`（N 可到 10+，
  单条回执上限 8000 字符）。切点落在这串 tool 中间时，**整批回执被拖回窗口**：
  实测 `budget=2235` 装进 5614 字符，`6×3000` 的批次最坏 8 万字。字符预算形同虚设，
  而且越要省 token 的场景越先被撑爆（上下文超限 / 账单暴涨）。
- 现在的策略：前挪代价 ≤ `max(charBudget, 8000)` 才前挪（保住配对、零信息损失）；
  超出就**保留按字符算出的切点** —— 头部会是一串孤儿 tool 结果，
  由 `ToolCallPairGuard` 在发请求前剥掉（它删的正是"结果找不到对应调用"的那一侧）。
- ★ 额度选 `max(budget, 8000)` 而不是 `budget/4`：一个工具批次的量级就是万级，
  给太小会让常见的「6~8 个并行读文件」也退化成丢结果。
- 回归：`AgentDeepAuditTests.TrimToBudget_ParallelToolBatch_DoesNotBlowTheBudget` +
  `TrimToBudget_OvershootIsBounded_ByAlignmentCap`（随机 200 组）+ 既有的
  `HistoryTrimPairingTests` / `K5_*` 全部保持绿。

### D2 ★ 子 Agent 复用了实例，却没换会话（`SubAgentTools`）

- `SubAgentHost.Resolve` 按「定义内容哈希」缓存 `IAgentService`（省掉重建 LLM client / 工具表），
  但 `AgentService._session` 也跟着实例活下来，而委派路径**从不重置**它。
- 后果：同一个子 Agent 的第二件活会接着第一件的 60 条历史 ——
  上一轮的任务描述 / 被否掉的方案 / 别人的数据全在，每轮还多付 5k~15k 输入 token；
  更糟的是上一轮的约束仍然生效，与本次任务矛盾时模型会挑错那条。
- 修法：拿到串行闸门（`GateFor(key)` 保证同 key 不并发）之后、发请求之前，
  先按旧 `SessionDbKey` 清掉上一轮的库行（子 Agent 会话是临时的，不清就是永远读不到的孤儿 key），
  再 `ResetSession()`。
- ★ 顺序有讲究：**必须在闸门之后重置**，抢在闸门前会把正在跑的那件活的会话掀掉。
- 回归：`AgentDeepAuditTests.SubAgent_ResetsSessionBeforeEveryDelegation` +
  `SubAgent_SessionResetHappensAfterTheSerialGate`；`verify-subagent` 契约照旧全绿。

### D3 截断与「无终答」互斥（`AgentService`）

- 两条判据的触发条件会重叠：「最后一轮 `finish_reason=length` + 跑过工具 + 正文为空」
  （大参数工具调用吃满 `max_tokens` 的典型形态）同时命中截断分支与 L2 的无终答分支。
- 后果：`outcomeNotices` 里挂两条提示（一条说长度、一条说没结论），
  且后写的 `NoFinalAnswer` 把 `OutputLength` 覆盖掉 —— 用户看到的是"它没回答"，
  而不是"它撞上限了，可以继续生成"。
- 修法：L2 分支补 `outcomeStopReason == AgentStopReason.None`，先命中者优先。
- 回归：`AgentDeepAuditTests.L2_NoFinalAnswer_OnlyFiresWhenNoOtherStopReason`。

### D4 `PromptService` 写路径无锁（`PromptService`）

- P3 给 `GetPrompt` 加了 `lock (_gate)` 之后，**写路径（`UpdatePrompt` / `ResetToDefault` /
  `ReloadPrompt`）仍然在锁外改同一个 `Dictionary`** —— 等于只锁了一半。
- 后果：UI 线程改提示词的同时后台 Agent 线程在读，`Dictionary` 可能读到撕裂的桶链
  （极端情况死循环），或刚写进去的内容被下一次 `GetPrompt` 的旧缓存覆盖。
- 修法：三条写路径全部进同一把锁（`Monitor` 可重入，`GetPrompt` 里再调不会自锁）；
  日志回调留在锁外（不该在锁里调外部代码）。
- 回归：`AgentDeepAuditTests.PromptService_ConcurrentReadAndWrite_...`（1 写 6 读 3 秒）。

### D5 `Seq` 同毫秒重复（`VectorChatHistoryProvider`）

- 原实现 `seqBase = UnixMs * 1000`，批内 `+i`。两批落在同一毫秒时各自从 base+0 开始 ⇒ 重复值。
  工具密集的一轮里两次落库相隔 <1ms 并不罕见。重复值的 tiebreak 又变成"由存储引擎决定"。
- 修法：改成**进程级自增发号器**（`Interlocked.Increment`），种子取启动时 `UnixMs × 1000`，
  保证重启后仍大于历史行。

### D6 C1 残留：压缩无状态 ⇒ 重复摘要（`CompactionMemoCache`，2026-11-16 补）

- C1 把压缩搬到历史读取侧、换成纯函数之后，「索引全量重建 / 决策全丢」的病理消失了，
  但**记忆也没了**：历史一旦越过摘要阈值，每一次服务调用（一轮工具循环就有 N 次）
  都会拿同一段旧历史重跑一遍摘要，而摘要是一次**完整的 LLM 调用**（输入 = 那段历史）。
  这是全仓最贵的重复支出，只是一直被"没超阈值就不会发生"掩盖着。
- 修法：新增 `Providers/CompactionMemoCache.cs`，**只记能证明安全的两种形态**：
  1. 输入与上次**完全相同** ⇒ 直接返回上次结果（连管线都不跑）；
  2. **追加式增长**（上次输入 = 本次输入的前缀 **且** 上次输出保留了原输入的最后一条）
     ⇒ 把「上次的输出」当成本次的头部交给管线。头部已经是折叠/摘要形态，
     再压一遍不会产生新的摘要调用；新增的尾部（工具回执）仍被正常处理。
  这正是旧 `CompactionMessageIndex` 增量语义想达到的效果，判据从"索引里的位置"
  换成"输入前缀 + 尾部对齐"——不需要把消息副本写回 `session.StateBag`（C3 的根）。
- **拒绝复用的三种情形**（比放行更重要，误判的代价是"压错"）：
  换会话 / 输入被 `TrimToBudget` 从头部削过（上次摘要里含有已删内容）/ 上次输出把尾巴也删了
  （滑动窗口或硬截断生效，拼接会丢消息）。
- 指纹：64 位 FNV-1a，混入角色 + 每个 content 的类型名与关键内容。
  ★ 工具回执的正文在 `FunctionResultContent.Result` 里（`Text` 是空的），必须混进去，
  否则两条不同的工具结果会被判成"输入没变"。
- 可观测：一个会话第一次命中"追加式复用"时打一条
  `[压缩复用] 历史仅追加（N 条），复用上次的折叠/摘要结果，跳过重复摘要`（info），
  之后不再刷屏。
- 删会话时连记忆一起清（否则旧摘要会被拼进新历史，等价于"删了还能看见"）。
- 回归：`CompactionMemoTests` **10 条**（2 条放行 / 3 条拒绝 / 3 条指纹 / 1 条接线 / 1 条连环命中）。
- ⚠️ 剩余边界（如实记）：如果**每次都被字符预算裁掉头部**（超长会话 + 小预算），
  前缀条件不成立 ⇒ 仍然每次全量压。要彻底消掉得把"摘要段"按会话落盘并按内容寻址，
  属独立一批（且需要处理摘要失效 / 编辑历史后的重算）。

### D7 读缓存的 LRU 重复入队（`ReadOnlyCallCache`，2026-11-16 三次深挖）

- 原实现：`Remember` 无条件 `Order.Enqueue(key)`，而淘汰条件是 `Map.Count > MaxEntries`。
  同一个 key 被重复记 N 次（TTL 过期后重跑、或同一轮里同参反复调用——真实工具循环里很常见）
  就往队列里堆 N 份，`Map` 却只有一条 ⇒ **队列无界增长**（回收永不触发）。
- 更糟的一刀：淘汰时 `Map.Remove(Order.Dequeue())` 拿的是**过期的重复 key**，
  删掉的却是刚写进去的**新鲜条目** —— 等于白记，下一次同参调用又 miss、又真跑一次。
- 修法：`Queue<string>` 换成 **`LinkedList` + 节点索引**，三个容器（Map / Order / Nodes）
  严格同长、三个操作全 O(1)：
  - `Remember` 已有 key ⇒ 更新内容并移到队头（这才是真 LRU，而不是"插入序"）；
  - `TryHit` 命中 ⇒ 同样移到队头（"使用即续期"），TTL 过期时三个容器一起摘；
  - 淘汰从队尾取，`Map` / `Order` / `Nodes` 同步删。
- 回归：`ReadOnlyCallCacheTests` 新增 5 条（重复 key 不堆积 / 超上限有界 /
  **淘汰的是最久不用而不是刚刷新的** / 命中续期 / 最新内容生效），
  其中"淘汰误删新鲜条目"这条旧实现必红。

### D8~D11 子 Agent 功能专项（2026-11-16 四次深挖）

> 这一遍只看委派链路：`SubAgentHost` / `SubAgentTools` / 取消登记表。四个问题里有三个
> 属于"同一类根因"——**委派的账本（任务登记表）被当成了 host 的私有物，而它其实是进程级事实**。

| # | 问题 | 后果 | 修法 |
|---|---|---|---|
| D8 | `EnsureLoaded` 翻完 `_loaded` 就出锁，读文件后再进锁 `Clear()+AddRange` | 并行扇出首次登记：后到线程的快照被先到线程的加载**整条抹掉**（登记表没了、Persist 也写不回去） | 加载全程持 `_taskLock` |
| D9 | `_tasks` / `_taskLock` / `_loaded` / `_cancels` / `_hubIds` / `_persistLock` 全是实例字段，落盘文件 `subagent-tasks.json` 却是进程级唯一 | ① 父与孙两把持久化锁并发写同一 json（谁后写谁赢）；② 孙层委派的任务在父侧 `CheckSubAgent / CancelSubAgent` **查不到、取消不掉**；③ 父在孙加载后又结束一件活 ⇒ 孙 Persist 整表覆盖，父那条丢失 | 登记表/取消表/持久化锁全部改 **static**（进程级）；`_agentGates` 保持实例级（父与孙本来就是不同实例，不存在共享实例） |
| D10 | D2 的委派清理用 `CurrentSessionDbKey` 取旧键 | 它只在 `Export/Import` 里赋值，子 Agent 从不走 ⇒ **恒为 null** ⇒ 清理永远清不到，`chat_history.db` 照样被孤儿 key 撑大（D2 只修了一半） | `AgentService` 新增 `internal PeekSessionDbKey()`：直接问历史 Provider 要**活会话**的键；★ 主聊天链路换会话绝不能用它删历史（那是用户的聊天记录） |
| D11a | 同步 `RunSubAgent` 从不登记取消句柄 | `CancelSubAgent(taskId)` 对同步委派永远是「没有可用的取消句柄」；停止按钮的全局取消也覆盖不到 | 挂 linked CTS + `RegisterCancel`，`finally` 里 `ForgetCancel` 兜底摘除 |
| D11b | `StartSubAgent` 的 `Task.Run(..., cts.Token)` 带了取消令牌 | 「派出后立刻取消」⇒ 任务在出生前被取消 ⇒ 执行体一次都不跑、`FinishTask` 永远不调 ⇒ **快照永远停在"运行中"**（重启才被标成中断） | `Task.Run` 不带令牌：执行体总能跑起来，按取消态自己收尾 |

- 回归：`SubAgentHostRegistryTests` **8 条** —— 进程级可见性 / 落盘往返 / 重启标中断 /
  `ForgetCancel` 摘句柄不动状态，外加 4 条结构断言（EnsureLoaded 全程持锁、登记表必须 static、
  同步委派必须登记取消句柄、`Task.Run` 不许带取消令牌）。
- ★ 测试用 `SubAgentHost.ResetRegistryForTests(临时路径)`：登记表改进程级之后，
  单测**绝不能**再写用户真实的 `subagent-tasks.json`。

---

### 这一遍**没有**改的观察点（已知、有解释、暂不动）

| # | 观察 | 为什么不动 |
|---|---|---|
| O1 | `AgentApprovalChannel.Request` 在 UI 线程 `Gate.Wait(ct)` 可能阻塞 | 同 key 任务已串行；跨 key 并发审批时确实会排队，但那正是"全局只允许一个弹窗"的设计。改异步要动 MAF 的审批中间件签名 |
| O2 | 单条消息本身超预算时仍会被发出（"至少保留最后一条"） | 上游 `ToolResultPruner` 的 8000 字符上限兜底；宁可超也不能让模型没有本轮上下文 |
| O3 | 历史镜像最多落后 16 次读（`MirrorResyncEvery`） | 有意的自愈窗口，省掉 15/16 的重复反序列化 |
| O4 | `ReadOnlyCallCache.Map` 是进程级、跨会话共享 | TTL 90 秒 + 任何写工具调用即清表；键含工具名与原文参数，跨产品同名路径撞车概率极低 |
| O5 | AI 自愈的 `_capturedCalls` 是静态单例 | 自愈本身串行（`BeginRepairCapture` / `EndRepairCapture` 成对），并发修复不在设计内 |
| O6 | 压缩仍无状态：历史越过摘要阈值时每轮各做一次摘要（C1 残留） | 已在 §3 C1 记过；彻底解决要"按会话缓存摘要段"，属独立一批 |

---

## 14. 二次~四次深挖的验证结果

- 单测：**421 项全绿**（原 332 + `AgentDeepAuditTests` 20 + `CompactionMemoTests` 10 +
  `ReadOnlyCallCacheTests` 5（LRU）+ `SubAgentHostRegistryTests` 8（委派账本）+ 路由/意图既有套件）。
- 契约：`verify-all.sh` → **11 套通过 / 0 失败**（`verify-ui-perf 14/0`、`verify-subagent` 退出码 0）。
- 编译：`Agent` 0 警告 0 错误、`Test` 0 错误。
- 新增/扩展文件：`Tests/StudioTest/AgentDeepAuditTests.cs`（随机化 + 幂等 + 并发 + 结局互斥 + 委派会话）、
  `Tests/StudioTest/CompactionMemoTests.cs`（压缩记忆的放行/拒绝边界）、
  `Tests/StudioTest/ReadOnlyCallCacheTests.cs`（+5 条 LRU 记账）、
  `Tests/StudioTest/SubAgentHostRegistryTests.cs`（+8 条委派账本）。

### 三/四次深挖的检查面 —— 确认无问题的部分

| 检查点 | 结论 |
|---|---|
| `ModelRetry` 流式重试 | ✅ 只在 `yielded == 0` 时才重试 ⇒ 不会出现"重试后正文重复" |
| `ToolCallRecovery.Pending` / `TruncatedToolCallGuard.Pending` | ✅ 都有 `MaxPending=256` 上限 + TTL，静态表不会无界增长 |
| `ToolSetPolicy.ResolveToolName` 的 `p[0]` | ✅ `RemoveEmptyEntries` 保证非空 |
| `WorkflowHintsProvider` 的 `hits[0]` | ✅ `hits.Count == 0` 已提前返回 |
| K1 拆分是否改变"工具轮没有 SOP"的行为 | ✅ 旧实现空 userText 时同样不注入段落（行为等价），无回归 |
| `ToolGapPolicy.Text` 缺工具纪律 | ✅ 仍在身份提示里注入（`AgentFactory:1141`），P2 删死代码没把它删掉 |
| Agent 热路径的 `async void` / `.Result` / `.Wait()` | ✅ 无（仅 UI 层事件处理器与 SutEvidenceCollector 一处既有） |
| `ToolRoutingState._mounted` 跨会话 | ⚠️ 实例级、上限 28 且每轮自校正（未选中的被 LRU 摘掉），不修 |
| `SubAgentCancellationHub.CancelAll` 不清残留条目 | ⚠️ 有意：每件活结束时 `Unregister`；残留只是占一个引用，再次 Cancel 幂等 |
| 孙层委派复用同一定义 ⇒ 同 key 两个实例（父级一份、孙级一份） | ⚠️ 各自有独立会话与门，行为正确；代价是多建一次实例，委派频率低不值得优化 |
