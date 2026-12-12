# 协议实现审计：A2A / AG-UI / CopilotKit（2026-12-01）

- 目的：回答三件事 —— 还差什么、是不是都走官方 SDK、有没有 bug
- 对照源：MAF 官方文档（`learn.microsoft.com/agent-framework`）、NuGet、本机代码

## 0. 一句话结论

| 面 | 实现方式 | 官方 SDK | 判断 |
|---|---|---|---|
| **A2A 服务端** | `AddA2AAgent<T>` + `MapA2A` + `MapGrpcA2A` | `A2A.AspNetCore` / `A2A.Grpc.AspNetCore` 1.0.0-preview4 | ✅ **全量官方** |
| **A2A 客户端** | `A2AClientFactory` + `A2AGrpcClient` | `A2A` / `A2A.Grpc` | ✅ 官方 |
| **A2A 任务存储** | 实现官方 `ITaskStore` | 官方接口 + 自研 SQLite 实现 | ✅ 接口合规 |
| **AG-UI** | `AgUiEvents.cs` 手写 317 行映射 + 手写 SSE 状态机 | **有** `AGUI.Server`、`Microsoft.Agents.AI.Hosting.AGUI.AspNetCore`（`AddAGUIServer()` / `MapAGUIServer()`） | ❌ **未用官方 SDK** |
| **CopilotKit** | 只做协议兼容 | —（前端库） | ⚠️ 未真机集成 |

**最需要知道的一条**：AG-UI 官方 .NET SDK 是**存在**的（微软与 CopilotKit 共建，放进 ag-ui 主仓，
MIT，NuGet 上 `AGUI.*` 五个包；MAF 的 `MapAGUIServer` 就是包在它上面的薄壳）。
我们没用它 —— 这不是"官方没有"，是"当初没查到"。和 A2A gRPC 那次是同一类错误。

## 1. 未完成清单

### 1.1 AG-UI

| 项 | 现状 | 影响 |
|---|---|---|
| **未用官方 SDK** | 手写事件映射 + 手写 SSE 状态机 | 协议正确性靠人肉保证 —— 本轮就抓到 2 个事件顺序 bug（见 §2）。官方 `AsAGUIEventStreamAsync` 自带"切换内容块前先闭合"的逻辑 |
| `STEP_STARTED/FINISHED` | 未发 | 工作流多步在客户端看来是"一坨"，没有阶段感 |
| `SUBAGENT_STARTED/FINISHED/ERROR` | 未发 | 子 Agent 期间网页只是"卡很久" |
| `ACTIVITY_*` / `THINKING_*` / `REASONING_ENCRYPTED_VALUE` | 未发 | 规范里的旧版/可选族；`REASONING_*` 已实现，够用 |
| `TEXT_MESSAGE_CHUNK` / `TOOL_CALL_CHUNK` | 未发 | 只是等价便捷形态，不影响兼容 |
| **多模态输入** | 只取文本 part，image/file 被**静默丢弃** | 网页能贴图，AG-UI 通道进不来 |
| `MESSAGES_SNAPSHOT` | 刻意不发 | 历史走 `GET /v1/sessions/{key}/events`，避免两套真源 |

### 1.2 A2A

| 项 | 现状 |
|---|---|
| 客户端 `ListTasks` / `ListPushConfigs` | 未接（`ListTasksAsync` 在 SDK 侧有，我们只用了 Get/Cancel/Push 的增删查） |
| 多模态输入 | 只用 `context.UserText`，file/image part 丢弃（与 AG-UI 同） |
| 事件回放端点 | 只有拉取（`?since=`），没有长轮询/推送 |

### 1.3 CopilotKit

没有真机集成。当前只是"协议上兼容"（interrupt/resume、tools、state 的形状对了），
但没跑过 CopilotKit 的 `useInterrupt` / `useCoAgent` / `useCopilotAction`。
**这是最容易被"看起来支持"掩盖的缺口** —— 形状对不等于能跑。

## 2. Bug（本轮找到并修复 3 个）

### 2.1 挂起时 `TEXT_MESSAGE_START` 不闭合（协议违规）

真机抓到的序列（修前）：

```
RUN_STARTED → STATE_SNAPSHOT → TEXT_MESSAGE_START → REASONING_START → … → CUSTOM
→ RUN_FINISHED{interrupt} → REASONING_MESSAGE_END → REASONING_END
```

两个问题：

1. **`TEXT_MESSAGE_START` 没有对应的 `TEXT_MESSAGE_END`** —— 按规范实现的客户端会一直显示
   "正在输入"（官方 SDK 明确会在切换/终止前闭合所有已开的内容块）；
2. **`REASONING_*_END` 排在 `RUN_FINISHED` 之后** —— 终止事件之后还在"结束思考"，顺序违规。

根因：闭合动作放在**循环外**的兜底里，而 `RUN_FINISHED` 在**循环内**（挂起分支）就发了。

修法：挂起分支里先 `CloseReasoningAsync()` + `TEXT_MESSAGE_END`，再发 `CUSTOM` + `RUN_FINISHED`。
`CloseReasoningAsync` 本身幂等（`reasoningOpen` 标志），循环外的兜底保留。

修后：

```
RUN_STARTED → STATE_SNAPSHOT → TEXT_MESSAGE_START → REASONING_START → …
→ REASONING_MESSAGE_END → REASONING_END → TEXT_MESSAGE_END → CUSTOM → RUN_FINISHED
```

### 2.2 错误路径同样漏了闭合推理块

`RUN_ERROR` 之前只闭合了文本消息，推理块会拖到循环外才关（同样是顺序违规）。一并修了。

### 2.3 A2A 事件落盘：每个 chunk 一次带排序的 DELETE（性能）

```sql
INSERT INTO a2a_events …;
DELETE FROM a2a_events WHERE task_id=$id AND id NOT IN (
    SELECT id FROM a2a_events WHERE task_id=$id ORDER BY id DESC LIMIT $keep);
```

长回答（几百 chunk）＝ 几百次 O(n log n) 排序，直接拖慢流式输出。
改成**每 16 次写做一次裁剪**（软上限，最多溢出 15 条）。

对应测试断言也跟着改：不能绑死"最终 3 条"，要钉"裁剪确实发生 + 留下的是最近的"。

## 3. 已知但未修

| 项 | 原因 |
|---|---|
| `Seq` 跨进程可能重复 | 排序靠 `(Timestamp, Seq)` 兜住；改它要动每条消息的写入路径，收益不抵风险 |
| AG-UI 未用官方 SDK | 重构级：我们与 `/v1/chat` 共用 run（审批 Broker、单流保护、跨进程租约、SessionRun 表），换成 `MapAGUIServer` 要把这些挂到官方扩展点上。收益是"协议正确性交给 SDK"，代价是重做 interrupt/tools/state 三条链路 |
| 多模态输入（AG-UI + A2A） | 需要先定义"图片怎么进 agent"（多模态消息 vs 先落盘再引用） |
| CopilotKit 真机集成 | 需要一个 React 工程 + 跑 Dojo 用例，属于集成测试而非协议实现 |

## 4. 建议的下一步顺序

1. **CopilotKit 真机跑一遍**（成本最低、信息量最大）—— 形状对不对，跑一次就知道；
2. **AG-UI 迁官方 SDK**（成本高、收益长期）—— 如果上面那步暴露出多处不兼容，就该迁了；
3. 多模态输入（取决于产品是否要"贴图提问"）；
4. `STEP_*` / `SUBAGENT_*`（纯增量，有数据没发）。

## 5. CopilotKit 真机验证（2026-12-01 18:30）

环境：Node 22 + `@ag-ui/client` **1.0.5**（CopilotKit 底层同款客户端），脚本
`src/ChatModule/tools/verify-agui-copilotkit/verify.mjs`，打的是真宿主 `:5348/v1/ag-ui`。

### 5.1 结果

| 项 | 结果 |
|---|---|
| 普通对话 | ✅ 5/5（RUN_STARTED → TEXT_MESSAGE_START/CONTENT/END → RUN_FINISHED，正文"好"） |
| 工具审批挂起 | ✅ 6/6（`outcome.type=interrupt`、`pendingInterrupts` 1 个、`reason=tool_approval`、带 `responseSchema`、`TEXT_MESSAGE_END` 在 `RUN_FINISHED` 之前） |
| **resume 续跑** | ❌ **失败** —— 客户端只收到 3 个事件（RUN_STARTED / STATE_SNAPSHOT / TEXT_MESSAGE_START）后连接被服务端关闭 |

### 5.2 抓到的第 4 个 bug：optional 字段序列化成 null

```
ZodError: outcome.interrupts[0].toolCallId — expected string, received null
```

官方 JS 客户端用 zod 校验事件：`Interrupt.toolCallId` 声明为 `z.string()`（optional），
收到 `"toolCallId": null` 直接抛 **ZodError，整条流读不下去**（不是渲染错，是崩）。

规范里 `toolCallId` / `expiresAt` / `parentMessageId` 都是 **optional** —— 正确做法是**省略键**，
不是写 null。已把 `AgUi.InterruptItem` 与 `AgUi.ToolStart` 改成按需输出字段。

> 这条是"手写协议映射"的典型代价：C# 的 `string?` 序列化出来就是 `null`，
> 而 JS 侧的 optional 语义是"键不存在"。官方 SDK 由 schema 生成，不会犯这个错。

### 5.3 resume 为什么不通（已排除项）

真机日志（加临时打点后）：

```
18:49:06 [AGUI] 消费循环结束：key=web-manual-3 failed=False suspended=True   ← 第一次请求挂起
18:49:23 [AGUI] resume 结算 0b993b0be4 approved=True → True（run.InterruptId=0b993b0be4）
18:49:23 [AGUI] resume 命中 run：key=web-manual-3，开始续读 channel
18:49:23 [审批/Approved] 用户批准（工具 RunShellCommand）
```

已排除：

- **不是 409**：`runs[key]` 找得到，`AwaitingResume` 为 true；
- **不是 id 不匹配**：`broker.Resolve` 返回 **True**，`run.InterruptId` 与请求里的 id 完全一致；
- **不是超时**：从挂起到 resume 只隔 17 秒（审批超时 120 秒）；
- **不是 channel 被关**：挂起时没有 `TryComplete`，resume 的消费循环也**没有**打印"消费循环结束"（说明它仍在等）。

现象：**审批结算成功、run 却不再产出任何帧**，90 秒等待期（curl `-m 240`）内 channel 始终为空。
下一步需要往 run 的 lambda 里打点（工具执行前后、`SendStreamingAsync` 返回处），
定位它是卡在工具执行、还是卡在模型续写。这一轮没做完 —— **resume 闭环仍是未完成项**。

### 5.4 对"是否支持 CopilotKit"的结论

**能连、能拿到标准 interrupt、能渲染审批卡片**（`pendingInterrupts` + `responseSchema` 都是标准形状）。
但**批准之后接不回去**，所以现在只能说"半程可用"。

## 6. 对照实验：官方 SDK 能 resume，我们不能

### 6.1 对照服务

`src/ChatModule/tools/agui-reference-server/`（`Microsoft.Agents.AI.Hosting.AGUI.AspNetCore` **1.28.0-preview.261106.1**，
底层 `AGUI.Server/1.0.0`）：

```csharp
builder.Services.AddAGUIServer();
AIAgent inner = new StubChatClient().AsAIAgent(name: "ReferenceAgent", tools:
    [ new ApprovalRequiredAIFunction(AIFunctionFactory.Create(..., "RunShellCommand")) ]);
app.MapAGUIServer("/v1/ag-ui", new ToolApprovalAgent(inner));
```

模型用 stub（含 `whoami` 就发起工具调用，否则回"好"）—— 对照实验要的是**确定性**，不是智能。
两个必须点：**工具要包 `ApprovalRequiredAIFunction`**（只加 `ToolApprovalAgent` 不产生审批），
**`AddAGUIServer()` + `MapAGUIServer(path, agent)`**。

### 6.2 同一脚本、两个服务

| 场景 | 我们的服务 | 官方 SDK 服务 |
|---|---|---|
| 普通对话 | ✅ 5/5 | ✅ 5/5 |
| 审批挂起 | ✅（`reason=tool_approval`） | ✅（**`reason=tool_call`**） |
| **resume** | ❌ 3 个事件后连接关闭 | ✅ **`RUN_STARTED → TEXT_MESSAGE_START → CONTENT → END → RUN_FINISHED`** |

**结论：resume 卡住是我们服务端独有的 bug，不是 AG-UI 协议或官方 SDK 的行为。**

### 6.3 顺带发现的形状差异

| 字段 | 我们 | 官方 .NET SDK |
|---|---|---|
| `interrupt.reason` | `tool_approval` | **`tool_call`** |
| `responseSchema` | `{approved: boolean}` | `{approved: boolean}`（一致；Python 版文档写的是 `accepted`） |
| `interrupt.id` | `{approvalId}` | `{prefix}_call-xxxx` |
| 挂起时是否开文本消息 | **先发 `TEXT_MESSAGE_START`** | 不发（工具调用前不开文本） |

`reason` 不一致意味着：**CopilotKit 的通用 HITL 组件按 `tool_call` 识别**，我们发 `tool_approval` 它不会自动接。
这条要修（改成官方命名），否则"支持 CopilotKit"永远要用户写适配层。

### 6.4 resume 的根因（已定位并修复）

打点后的日志直接推翻了三个猜想（`[1]` 的 finally 正确跳过了 Cancel、run 从未结束、`Cts` 从未取消）：

```
19:38:26 [AGUI/run] 开始
19:38:26 [AGUI/loop] 进入消费循环 ctCancelled=False
19:38:35 [AGUI/loop] 循环结束 failed=False suspended=True        ← 第一次请求正常挂起
19:38:56 [AGUI/req] resume 命中 run cancelled=False
19:38:56 [AGUI/loop] 进入消费循环 ctCancelled=False
19:38:56 [AGUI/loop] 循环异常 type=NullReferenceException          ← 真凶
```

**根因：`AgentWebHost.cs:1839` 用反射取事件类型**

```csharp
var type = (string)agFrame.GetType().GetProperty("type")!.GetValue(agFrame)!;
```

为了修 §5.2 的 `toolCallId: null`，`AgUi.ToolStart` 改成返回
`Dictionary<string, object?>`（按需省略 optional 键）—— **字典没有 `type` 属性**，
`GetProperty("type")` 返回 null，`!` 抑制后就是 NRE。

第一次 run 为什么没事：那时工具还在等审批，没走到发 `TOOL_CALL_*` 的代码；
resume 后工具真正执行 → 发 TOOL_CALL 事件 → NRE → 消费循环异常退出 → 客户端只收到 3 个事件。

修法：加 `AgUi.Field(evt, name)`（兼容匿名对象与字典），`EventType` 复用它。

### 6.5 修完 NRE 后暴露的第二个问题：未闭合的 tool call

resume 能续跑了，但客户端拒绝收尾：

```
Cannot send 'RUN_FINISHED' while tool calls are still active: call-d30c4795-…
```

序列里只有 `TOOL_CALL_START/ARGS`，没有 `TOOL_CALL_END` —— 审批场景下工具在 resume 后才执行，
Result 阶段的 trace 不一定回得到发事件的地方。

修法：维护 `openToolCalls`（START 加入、END 移除），在三处终止事件（RUN_FINISHED / RUN_ERROR /
挂起）之前统一 `CloseOpenToolCallsAsync()` 补齐 END。官方客户端的状态机就是这个要求。

### 6.6 最终结果

```
[1] 普通对话   5/5
[2] 审批挂起   6/6   （reason 已改成官方的 tool_call）
[3] resume     4/4   （含真实 whoami 执行结果）
15/0 —— CopilotKit 协议层全绿
```

resume 的完整序列：

```
RUN_STARTED → STATE_SNAPSHOT → TEXT_MESSAGE_START → TOOL_CALL_START → TOOL_CALL_ARGS
→ TEXT_MESSAGE_CONTENT ×N → TOOL_CALL_END → TEXT_MESSAGE_END → RUN_FINISHED
```
