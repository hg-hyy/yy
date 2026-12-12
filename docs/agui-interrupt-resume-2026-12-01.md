# AG-UI interrupt / resume：真挂起后续跑（P0-2）

- 日期：2026-12-01
- 来源：`docs/three-repo-capability-gap-2026-12-01.md` 的 P0-2
- 产物：`AgentWebHost`（`SessionRun` 表 + 消费循环改造）、`AgUiEvents`（outcome/interrupt 构造）、`AgUiRequest.Resume` 解析

## 1. 语义：真挂起，不是"同流等待"

| | 旧行为（`/v1/chat` 与旧的 `/v1/ag-ui`） | 新行为（`/v1/ag-ui` + resume） |
|---|---|---|
| 遇到工具审批 | 服务端在 SSE 里推一条 `CUSTOM approval_required`，**连接保持、run 阻塞在 broker 上等** | 发 `CUSTOM` + `RUN_FINISHED{outcome:{type:"interrupt"}}`，**连接立即结束** |
| 客户端怎么答 | `POST /v1/approvals/{id}`（私有端点），原连接继续流 | `POST /v1/ag-ui` 带 `resume[]`，**新连接**接着读 |
| run 的命运 | 一直挂着，连接断了就 `CancelAll` 全部作废 | run 继续在后台等 TCS；resume 结算后**从断点继续**（工具此后才真正执行） |
| 标准合规 | 私有协议，集成方要写适配层 | 符合 AG-UI 1.0（`RunFinishedInterruptOutcome` + `ResumeEntry`） |

`/v1/chat` 保持旧行为不变 —— 它是 TestStudio 自有前端的通道，没有理由跟着改。

## 2. 协议形状

```jsonc
// 挂起时最后两帧
{"type":"CUSTOM","name":"approval_required","value":{"id":"f5ae0cf245","toolName":"RunShellCommand", ...}}
{"type":"RUN_FINISHED","threadId":"web-ir10","runId":"run-…",
 "outcome":{"type":"interrupt","interrupts":[{
   "id":"f5ae0cf245",
   "reason":"tool_approval",
   "message":"Agent 申请在本地执行命令\n…",
   "toolCallId":null,
   "responseSchema":{"type":"object","properties":{"approved":{"type":"boolean"}},"required":["approved"]},
   "expiresAt":"2026-12-01T00:05:12.345+08:00"}]}}
```

```jsonc
// 客户端 resume（同 threadId，text 可省略）
{"threadId":"ir10",
 "resume":[{"interruptId":"f5ae0cf245","status":"resolved","payload":{"approved":true}}]}
```

`status` 只有 `resolved` / `cancelled` 两个值（规范）；`payload` 形状由 `responseSchema` 声明，我们兼容三种写法：`payload` 直接是 bool、`{approved:bool}`、字符串 `approve/deny`。`status=cancelled` **一律按拒绝**处理（fail-closed，绝不默认放行）。

## 3. 实现要点

### 3.1 `SessionRun`：channel 比连接活得久

```csharp
internal sealed class SessionRun
{
    public Channel<AgentStreamFrame> Channel { get; }   // SingleReader，跨连接存活
    public string? InterruptId;                         // 挂起中等待回答的那条
    public volatile bool AwaitingResume;                // 连接结束但 run 还在等
    public IDisposable? Heartbeat;                      // 配额续租
    public readonly CancellationTokenSource Cts = new(); // run 自己的取消源（见 3.3）
    public Task? Run;
}
```

`_runs`（key → SessionRun）在 `BuildAsync` 里创建，与 `brokers` / `contexts` 同粒度。

### 3.2 两条入口共用同一个消费循环

- **普通请求**：`TryBeginActive` 抢单流 → 新建 `SessionRun` → `Task.Run` 起 run → 消费 channel 写 SSE。
- **resume 请求**：**不抢单流**（run 还活着、active 也没复位）→ 校验 `_runs[key].AwaitingResume` → 逐条 `broker.Resolve(...)` → 重新 `AttachSink` → 从**同一条 channel** 继续读。

审批帧的处理在 `agUi` 分支里变成：发 `CUSTOM` → 发 `RUN_FINISHED(interrupt)` → 置 `AwaitingResume=true` → `break`（后接 `suspended` 标志跳过普通 `RUN_FINISHED`）。

收尾三处必须按"是否挂起"分叉：

```csharp
// 连接侧的 finally
broker.AttachSink(null);
broker.AttachNoticeSink(null);
if (!sessionRun.AwaitingResume) { broker.CancelAll(); sessionRun.Cts.Cancel(); }

// 等 run
if (run is not null && !sessionRun.AwaitingResume) { await run; hosted.SetActive(key, false); }

// run 自己的 finally（挂起时它阻塞在 broker，走不到这里）
sessionRun.AwaitingResume = false; hosted.SetActive(key, false);
channel.Writer.TryComplete(); runs.TryRemove(key, out _);
```

## 4. 三个坑（每个都单独验证过）

### 4.1 run 不能绑请求的 `ct`

第一版 `Task.Run(..., ct)` + `SendStreamingAsync(..., ct: ct)`，用的是 `HttpContext.RequestAborted`。挂起时连接一结束，ASP.NET 就取消这个 token ⇒ **run 当场被杀**。

实测表现最有欺骗性：resume 返回 200、`[审批/Approved]` 日志也有，但连接里**一条正文都没有**（只剩 `RUN_STARTED → TEXT_MESSAGE_START → TEXT_MESSAGE_END → RUN_FINISHED`），看起来像"续跑没输出"，其实是 run 早死了。

修：`SessionRun.Cts` 作为 run 的唯一取消源；连接侧 finally 里**只有非挂起**才 `Cts.Cancel()`（保持"关页面就停任务"的旧语义）。

### 4.2 resume 不能起新 run

`Task.Run` 原来写在 if/else 外面 ⇒ resume 也会起一条新 run ⇒ 被 `AgentService` 的 single-flight 拒掉：

```
RUN_ERROR: 该会话上一次请求仍在进行中：同一实例同时只允许一个 run…
```

修：`Task? run = null; if (!resuming) { run = Task.Run(...); }`。

### 4.3 `ChatCore` 是 `BuildAsync` 里的本地函数（静态上下文）

写 `_runs[...]` 直接 CS0120（对象引用对非静态字段必需）。用 `BuildAsync` 里的局部变量 `runs`，实例字段 `_runs` 只留给 `DisposeAsync` 清理。

## 5. 验证（真机端到端）

宿主：`--urls http://127.0.0.1:5299 --data-root C:/temp/ts-ir-v3 --config <产品 config>`

```
# ① 挂起
POST /v1/ag-ui {"threadId":"ir10","messages":[{"role":"user","content":"请调用 RunShellCommand 执行 whoami"}]}
→ RUN_STARTED → TEXT_MESSAGE_START → 正文 → CUSTOM(approval_required, id=f5ae0cf245)
→ RUN_FINISHED{"outcome":{"type":"interrupt","interrupts":[{id:"f5ae0cf245",reason:"tool_approval",…}]}}
（连接立即结束，没有等 120 秒）

# ② resume
POST /v1/ag-ui {"threadId":"ir10","resume":[{"interruptId":"f5ae0cf245","status":"resolved","payload":{"approved":true}}]}
→ RUN_STARTED → TEXT_MESSAGE_START
→ TOOL_CALL_START / TOOL_CALL_ARGS        ← 工具在 resume 之后才执行
→ 正文："结论：命令已执行成功 / 输出：…"
→ TEXT_MESSAGE_END → RUN_FINISHED
```

构建：`dotnet build src/AgentHost/AgentHost.csproj --no-restore -m:2` → 0 错误。

## 6. 边界与未做

| 项 | 现状 |
|---|---|
| `/v1/chat`（自有前端） | 保持旧行为：同流等待 + `POST /v1/approvals/{id}`。两套并存，互不影响 |
| interrupt 超时 | 用 broker 的审批超时（本次实测 120s，默认 300s）。超时后 run 走拒绝路径自然结束、channel 完成、`_runs` 移除 ⇒ 迟到的 resume 返回 **409「没有可恢复的运行」** |
| 多个并发 interrupt | 一次只挂一条（审批是串行的）。`interrupts` 数组目前恒为 1 项 |
| 配额 | resume 请求会再走一次 `quotaTracker.TryBegin`，同一轮可能计两次预留（保守，不会少记） |
| `pendingToolCallIds` | `RunFinishedSuccessOutcome` 里还有这个字段（前端工具调用待回答），我们没用到 —— `tools` 通道本身还没实现（P1-3） |
| 页面刷新 | `GET /v1/approvals` 仍能列出 pending；但 resume 需要的 `interruptId` 要靠 `RUN_FINISHED` 那一帧，刷新后丢失。要么前端持久化这一帧，要么后续加 `GET /v1/runs/{key}/interrupts` |
