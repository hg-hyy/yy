# Agent 四个宿主面缺陷审计（WPF 聊天面板 / Web AG-UI / A2A / 日志面板 CLI）

- 日期：2026-12-05
- 范围：`src/ChatModule`（WPF 聊天面板）、`src/Agent/Web`（AG-UI 与 Web 端点）、`src/Agent/Grpc` + `src/Agent/Services/SqliteA2ATaskStore.cs`（A2A）、`src/LogModule`（日志面板 CLI 与内联审批）
- 方法：只报**有代码证据**的缺陷（文件:行 + 触发条件 + 后果），不写理论风险。运行时内核（双主循环、工具并行、token 预算等）已由 `agent-gap-assessment-2026-12-04.md` 覆盖，本文不重复。
- 与既有文档的关系：`agent-module-deep-audit-2026-11-29.md` 的 33 项、`agent-gap-assessment-2026-12-04.md` 的 19 项均视为已修；本文只报**修复之后仍然存在**或**新引入**的问题。

---

## 0. 结论

四个宿主面里，**协议层（AG-UI 事件映射、A2A 方法别名、gRPC 鉴权）实现质量明显高于状态管理层**。问题集中在三处：

1. **"活跃/归属"这类进程级状态被多路径盲写**：非流式聊天用 `SetActive` 覆盖流式的 CAS 保护；会话淘汰只清 2 张表、删除清 7 张表；A2A 启动收口按 `owner <> me` 判死，把另一个存活实例正在跑的任务标失败。
2. **"异步接口 + 同步阻塞实现"**：`InlineApprovalBroker.AskAsync` 是 `Task.FromResult(同步阻塞)`，而 `AgentApprovalChannel` 的 broker 分支没有做线程隔离 —— 日志面板 CLI 的审批卡片是否显示，取决于上游 continuation 恰好落在哪个线程。
3. **归属校验口径不统一**：审批与删除是 fail-closed，事件回放与选择读写是 fail-open，服务重启后（归属表是内存态）表现相反。

按严重度：**P1 六项、P2 七项、P3 三项**。无 P0（没有"任意请求即可远程代码执行/数据全毁"级别的缺陷）。

---

## 1. P1：会在真实使用中出错

### P1-1 A2A 启动收口会杀掉另一个存活实例正在跑的任务

**证据**

```csharp
// Agent/Services/SqliteA2ATaskStore.cs:267-272
SELECT task_id, payload FROM a2a_tasks
WHERE state IN ('Working', 'Submitted', 'TASK_STATE_WORKING', 'TASK_STATE_SUBMITTED')
  AND owner <> $me
```

`AgentWebHost.Start` 每次启动都 fire-and-forget 跑一次 `RecoverOrphanedAsync`（`AgentWebHost.cs:2366-2376`），把命中的任务一律改成 `TASK_STATE_FAILED`，并写入"宿主重启，任务被中断"。

**触发条件**：同一数据根跑两个宿主（服务 + 控制台、双开调试、两个 Web UI 实例）—— 这正是 `CrossProcessLease` 与 `TryAcquireLockAsync` 专门要支持的部署形态。后启动的实例 B 启动时，实例 A 的 `Working` 任务 `owner` 是 A 的 `InstanceId`，必然 `<> $me` ⇒ **A 正在跑的任务被 B 标成失败**。A 侧继续往 `a2a_events` 写 chunk，但任务状态已是 FAILED，客户端 `tasks/get` 拿到失败。

**为什么这是真 bug 而不是设计取舍**：`owner` 里含 `ProcessId`（`:44`），B 完全有能力判断"A 的进程是否还活着"，却没有判断。`agent-gap-assessment` 里 `TaskStateStore` 的同族问题（"见 Running 就判中断 ⇒ 第二个宿主会把人家在跑的任务判 Interrupted"）已经记录过，A2A 这条是同一错误的复发。

**修法**：回收前先查 `a2a_locks` —— 若该 `contextId` 的锁仍由**未过期**的 owner 持有，跳过；或按"pid + 进程启动时间"判活（与 `TaskStateStore` 同口径）。

---

### P1-2 非流式聊天盲写 `SetActive`，破坏流式 run 的并发保护

**证据**

```csharp
// AgentWebHost.cs:1561-1582（非流式分支）
// 注释自己承认：这条路径**没有** TryBeginActive（靠 AgentService 的 single-flight 兜底）
hosted.SetActive(key, true);
...
// :1623 finally
hosted.SetActive(key, false);
```

对比流式分支（`:1682`）用 `TryBeginActive`（内部 `Interlocked.CompareExchange`，`HostedAgentService.cs:58-59`），非流式用的是 `MarkActive`（`Volatile.Write`，`:55`）—— **无条件覆盖**。

**后果链**（同一 key 上流式 run 正在跑，`Active=true`）：

1. 非流式请求不返回 409，直接进来，并 `SetActive(true)` 掩盖状态；
2. 非流式结束 `SetActive(false)`，把**还在跑的流式 run** 标记成空闲 ⇒
   - `DELETE /v1/sessions/{key}` 的 `hosted.IsActive` 检查（`:1003`）失效 ⇒ 可以删掉运行中的会话（正是 P1-14 要防的）；
   - 第三个流式请求 `TryBeginActive` 成功 ⇒ 两条流并发，后者的 `AttachSink` 覆盖前者审批出口（正是 P1-8 要防的）；
   - `Trim` 不再跳过该实例（`HostedAgentService.cs:255`）⇒ 可能被 LRU 淘汰，在途请求持有已脱离登记表的实例。

**修法**：非流式同样走 `TryBeginActive`，抢不到直接 409；抢到则**不要**再调 `SetActive(true)`，结束时 `SetActive(false)`（或提供 `ReleaseActive` 语义）。

---

### P1-3 会话被 LRU 淘汰时只清 2 张表，残留 Broker 让新会话的审批永久失效

**证据**

```csharp
// AgentWebHost.cs:190-195
hostedConcrete.OnEvicted = key =>
{
    SessionUsageTracker.Forget(key);
    sessionUsers.TryRemove(key, out _);
};
```

对比删除会话（`:1034-1046`）清了 `lastStates` / `pendingFrontendTools` / `injectedFrontendResults` / `brokers`（还 `CancelAll` 收尾），并在注释里写明理由：

> 残留的 Broker 会让**新会话**的审批挂到旧对象上（旧 sink 早指向一条死 channel），表现是"审批弹窗不出来、直接超时拒绝"。

**淘汰路径漏了完全相同的清理**。触发条件：会话数超过 `MaxSessions`（默认 64）后 `Trim`（`HostedAgentService.cs:243-277`）。淘汰后同一 key 再次使用（key 可复用）：

- `contexts` 残留 ⇒ 新会话继承旧会话的产品/版本/PRD 选择（用户看到"它读的还是上个工作区的资料"）；
- `brokers` 残留 ⇒ `BrokerOf(key)` 返回旧 broker，`_sink` 指向已 `TryComplete` 的 channel ⇒ `TryWrite` 返回 false 且**静默**，审批请求既推不出去也不会立刻 `NoChannel`（sink 非 null）⇒ 一直等到超时按拒绝处理。

**修法**：把删除路径的清理抽成一个 `ForgetSession(key)` 局部函数，`OnEvicted` 与 `DELETE` 共用，避免两份清单漂移。

---

### P1-4 事件回放的归属校验是 fail-open（重启后任意令牌可读任意会话事件）

**证据**

```csharp
// AgentWebHost.cs:804-807
if (identity.HasUsers
    && sessionUsers.TryGetValue(sid, out var owner)
    && !string.Equals(owner, me, StringComparison.OrdinalIgnoreCase))
    return Results.NotFound(new { error = "会话不存在" });
```

`sessionUsers` 是**进程内** `ConcurrentDictionary`，服务重启即空。重启后 `TryGetValue` 返回 false ⇒ 整个条件为 false ⇒ **放行**。而 `GET /v1/sessions/{key}/events` 返回的是工具参数、审批内容、结局 —— 等于把任意会话的执行轨迹开放给任何持令牌的人（key 可从 `/v1/runs` 之外的渠道获得，且历史 key 可枚举猜测）。

同文件里另外两处是正确口径，可直接对照：

- `/v1/approvals/{id}`（`:1065-1071`）：**查不到归属就 continue**，注释写"查不到归属 = 不属于你"；
- `/v1/contexts`（`:1107-1109`）：`!identity.HasUsers || (TryGetValue && equal)`。

**修法**：改成与审批同口径 —— `if (identity.HasUsers && (!TryGetValue(...) || owner != me)) return NotFound;`。更彻底的做法是把归属持久化（写进会话 header），否则重启后合法用户反而读不到自己的事件。

---

### P1-5 选择读写端点完全没有归属校验

**证据**：`POST /v1/selection`（`:685`）与 `GET /v1/selection`（`:741`）只做 `NormalizeKey`，不查 `sessionUsers`。`GET` 返回产品名、版本号、PRD/DS 文档名、当前方案名。

**后果**：个人身份模式下，A 可以对 B 的 key 改写选择（让 B 的下一轮按错误的产品/版本生成），也可以读到 B 正在用的资料清单。与 P1-4 同族，但更直接（可写）。

**修法**：与删除/审批一致 —— 校验 `sessionUsers[key] == me`；未绑定（首轮）时允许"抢占绑定"（`GetOrAdd` 原子占用，与 `:1455` 同手法）。

---

### P1-6 文档改写流程缺 `IsSending` 保护，会取消正在跑的对话

**证据**

```csharp
// ChatPanelViewModel.cs:4224（补全路径有保护）
if (IsSending) { /* 丢弃补全 */ return; }

// :4317（改写路径没有）
private async void OnEditRequest(AiEditRequest req)
{
    ...
    _cts?.Cancel();              // :4328 —— 取消正在进行的对话
    _cts = new CancellationTokenSource();
    ...
    await _chatAgent.SendStreamingAsync(...);   // :4359 与对话共享同一个 Agent 实例
```

注释 `:4220-4223` 把危害写得很清楚（"正在流式聊天时按补全会取消本轮、并与聊天共享 single-flight/session ⇒ 异常退出、回复错乱、错误持久化"），但**只修了补全，没修改写**。

**触发条件**：对话流式输出中，用户在聊天框说"帮我修改第三章"且当前有打开文档（`IsEditIntent` 命中）⇒ 本轮被取消，改写请求接管同一 `_chatAgent`，历史被写进同一 session。

**修法**：`OnEditRequest` 开头加与 `OnCompleteRequest` 相同的 `IsSending` 拦截（给用户一条"回答中不能改写文档"的提示）；并把 `_cts.Token`（`:4367`）改为局部捕获 `var ct = _cts.Token;`，避免字段被替换后读到别人的 token。

---

### P1-7 日志面板 CLI 的审批是"同步阻塞伪装成异步"，卡片可能永不显示

**证据**

```csharp
// LogModule/Services/InlineApprovalBroker.cs:53-54
public Task<bool> AskAsync(ToolApprovalPrompt prompt, int timeoutSeconds, CancellationToken ct = default)
    => Task.FromResult(AskCore(prompt, timeoutSeconds, ct));   // AskCore 在调用线程同步阻塞
```

```csharp
// Agent/Services/AgentApprovalChannel.cs:69-76（broker 分支）
: this(
      show: prompt => broker.Ask(prompt, ToolApprovalPolicy.TimeoutSeconds),
      marshal: run => run(),
      showAsync: (prompt, _, ct) => broker.AskAsync(prompt, ToolApprovalPolicy.TimeoutSeconds, ct))
```

而同一构造函数 `:144-146` 的注释声明的是：

> 展示本身仍是同步模态；用 `Task.Run` 把它挪出调用线程，由 marshal 内部的 `Dispatcher.Invoke` 负责切回 UI 线程。

**Task.Run 在 broker 分支不存在**。`RequestAsync`（`:133`）的 `await Gate.WaitAsync(ct).ConfigureAwait(false)` 在 Gate 无竞争时**同步完成**（await 已完成任务不切换线程），于是 `AskCore` 在调用 `RequestAsync` 的线程上跑。

`AskCore` 的等待方式是 `ManualResetEventSlim.Wait(200)` 轮询（`:116`），**不泵消息**；卡片靠 `_dispatcher.BeginInvoke` 投递（`:89`）。若调用线程恰是 UI 线程（WPF 里 `SendAsync` 从 UI 线程起步、AgentService 只有 10 处 `ConfigureAwait(false)`，continuation 大概率回 UI 上下文），则：UI 线程阻塞 → BeginInvoke 永不执行 → 卡片不显示 → 等到 `ToolApprovalPolicy.TimeoutSeconds` → 按拒绝处理。

**为什么难被发现**：门禁测试里 `publish` 是直接调用的纯委托（不经 Dispatcher），永远"立刻显示"，测不出线程问题。

**修法（二选一，建议都做）**：
1. `InlineApprovalBroker.AskAsync` 改成真异步：`TaskCompletionSource<bool>` + `Task.Delay(timeout, ct)` + `await Task.WhenAny`，卡片投递用 `BeginInvoke`；
2. `AgentApprovalChannel` 的 broker 分支补 `Task.Run`，与注释口径一致：`showAsync: (p, _, ct) => Task.Run(() => broker.Ask(p, ..., ct), ct)`。

**可复现判据**：在 `AskCore` 首行记 `Environment.CurrentManagedThreadId` 与 `_dispatcher.Thread.ManagedThreadId`，相等即命中。

---

### P1-8 心跳续租的异常与失败结果全部被丢弃

**证据**

```csharp
// TestStudioA2AHandler.cs:89-91
using var heartbeat = new Timer(
    _ => { try { _ = _store.RenewLockAsync(context.ContextId); } catch { } },
    null, TimeSpan.FromSeconds(60), TimeSpan.FromSeconds(60));

// CrossProcessLease.cs:31-33 同款写法
```

两个问题：

1. `_ = ...` 丢弃 Task ⇒ `RenewLockAsync` 内部的异步异常（SQLite busy/IO）**不会被外层 `catch` 捕获**（`catch` 只能捕获同步异常），成为未观察异常；
2. `RenewLockAsync` 返回 `bool`（false = 锁已被别人接管，`SqliteA2ATaskStore.cs:441-452`），**返回值被忽略** —— 这是"你已经不是持有者了"的唯一信号，却无人处理。

**后果**：续租静默失败 → 3 分钟 TTL 到期 → 另一实例抢到锁 → 两个实例同时往同一 contextId/会话写 ⇒ 历史交错（正是 `CrossProcessLease` 要防的），且日志里没有任何痕迹。

**修法**：Timer 回调改 `async void` 并 `await`，失败或返回 false 时记日志并取消本轮（`sessionRun.Cts.Cancel()` / `updater.CancelAsync`）。

---

## 2. P2：会造成"说不清 / 修不好"

### P2-1 AG-UI resume 每次生成新 `runId` 与 `seq=0`，"断线续传"是假承诺

- `agRunId` / `agMsgId` 在每个 HTTP 请求内生成（`:1897-1898`），resume 请求是新请求 ⇒ 新 `RUN_STARTED` 带新 `runId`，与挂起时 `RUN_FINISHED{outcome:interrupt}` 的 `runId` 不同。严格按规范实现的客户端会把 resume 当成"另起一轮"，从而丢掉 interrupt 与 run 的关联。
- `seq` 每请求从 0 起（`:1896`），`WriteEventAsync` 把它写成 SSE `id:`（`:2915`），但**服务端从不读 `Last-Event-ID`**（`WriteEventAsync` 注释 `:2911` 声称"客户端带 Last-Event-ID 重连时服务端才知道从哪继续"）。客户端按 id 重连续传时，服务端会从头开始，并且因 `TryBeginActive` 返回 409。

**修法**：runId 随 `SessionRun` 保存、resume 复用；要么真的实现 `Last-Event-ID` 续传（按事件日志重放），要么把 `id:` 去掉，避免误导。

### P2-2 内联审批卡片在取消/失败路径不置灰

`InlineApprovalBroker.cs:106` 取消时直接 `return Deny(Cancelled)`，**没有调用 `MarkResolved`**；超时路径有（`:112`）。卡片留在会话流里，按钮看起来仍可点，点了 `Decide` 会 `wait.Set()` 到已 Dispose 的句柄（被 `catch` 吞），用户得到"点了没反应"。

**修法**：所有 `Deny(...)` 出口统一调 `MarkResolved(card, 原因)`。

### P2-3 A2A 方法别名层在 chunked 请求下无 body 上限

`A2AMethodAliases.cs:52`：`ctx.Request.ContentLength is > MaxBodyBytes` —— `ContentLength` 为 null（chunked）时条件不成立，整个 body 被 `ReadToEndAsync` 读进内存。上限形同虚设。

**修法**：`EnableBuffering(MaxBodyBytes)` 或读取时用有界流（`StreamReader` + 计数）。

### P2-4 AG-UI 工具结果注入的预算扣减口径

`AgentWebHost.cs:3204-3207`：截断后 `text` 已追加"…（以下已截断）"后缀，`budget -= Math.Min(text.Length, budget)` 按**含后缀**长度扣，最后一条可能多扣几十字符；且 `text.Length > budget` 时 `text[..budget]` 在 `budget=0` 上会产生一个只有后缀的条目。影响很小，但会让"总额度"与声明值不一致。

### P2-5 聊天面板 `IsSending` 有 try 之外的可抛段

`ChatPanelViewModel.cs:3760-3782`（`PrepareMultimodalPrompt` / `AppendPendingNotices` / `_cts?.Cancel()`）在 `try`（`:3783`）之外。虽然三处当前都有内部兜底，但**结构上**任何一处新增抛点都会让 `IsSending` 永为 true（界面卡在"发送中"，`finally` 里的代次复位不执行）。同文件 `LogModule` 的 `SendAsync` 把 `IsBusy=true` 前置且整段包在 try 内，是更好的写法。

**修法**：把 `try` 上移到 `IsSending = true` 之后。

### P2-6 `SessionRun` 的 `InterruptId` / `Updated` 非 volatile

`AgentWebHost.cs:3421/3443`：run 线程写、请求线程读写（`:1666-1668`、`:2040-2042`）。`AwaitingResume` 已标 `volatile`，这两个没有。低概率读到陈旧值（例如 resume 判断 `AwaitingResume` 为 false 但 `InterruptId` 已被置空）。

### P2-7 resume 请求在结算后失败会杀掉已批准的 run

`resume` 分支先 `broker.Resolve(...)`（`:1663`，审批已消费），再进入读流。若此后 `WriteEventAsync` 抛（连接在结算后立刻断开），`finally`（`:2288-2294`）看到 `AwaitingResume == false` ⇒ `broker.CancelAll()` + `sessionRun.Cts.Cancel()` ⇒ 已批准的 run 被杀，用户看到"批准了但什么都没发生"。

**修法**：resume 分支用独立标志（`resolvedThisRequest`）决定是否取消，或在结算后先把 `AwaitingResume` 保持 true 直到确认流已建立。

---

## 3. P3：小问题

| 项 | 位置 | 说明 |
|---|---|---|
| `_cts` 从不 Dispose | `ChatPanelViewModel.cs:230` | 每轮换新 CTS，旧的只 `Cancel` 不 `Dispose`；无句柄泄漏（未注册 timer），但违反约定 |
| `Messages.Count(m => m.Role == "User") == 1` | `ChatPanelViewModel.cs:3834` | 每轮 O(n) 扫描用于"是否首轮"，长会话下可改为计数器 |
| 审批内容未截断 | `InlineApprovalBroker.cs:73` | Web 侧有 `TruncateForApproval`，内联卡片直接把 `prompt.Content` 塞进 `ChatItem`，大文件会撑爆 UI |

---

## 4. 已核实**不是** bug（避免误判）

| 疑点 | 结论 |
|---|---|
| `AgUi.Serialize` 对非 `BaseEvent` 用默认序列化 | 有意为之：`/v1/chat` 通道字节不变；AG-UI 通道全部走 `BaseEvent` |
| `WebApprovalBroker.Ask` 用 `.GetAwaiter().GetResult()` | ASP.NET Core 无同步上下文，不会死锁；且仅非流式路径（本应 fail-closed）使用 |
| `InlineApprovalBroker` 并发显示多张卡片 | `AgentApprovalChannel.Gate` 是进程级 `SemaphoreSlim(1,1)`（`AgentApprovalChannel.cs:31`），外层已串行 |
| `A2AMethodAliases` 读 body 后 `Position = 0` | `EnableBuffering()` 已把请求体换成可 seek 的缓冲流 |
| `TestStudioA2AHandler` 先 `_createAgent` 后 `TryBeginActive` | `GetOrCreate` 是 `GetOrAdd` + `Lazy`，不会覆盖已有实例；失败只留下一个空闲实例，无害 |
| gRPC 鉴权与 HTTP 口径 | 三条分支（无令牌放行 / 共享令牌 / 个人身份）与文档一致；`Unauthenticated` 的选择有注释论证 |
| `AgUi.Field` 用反射取 `toolCallId` | 仅用于维护 `openToolCalls` 集合，类型化事件属性名固定，反射失败只会少关一次 END（有兜底） |

---

## 5. 建议修复顺序

1. **P1-1 / P1-3 / P1-2**（状态管理，三条改动都在 `AgentWebHost` 与 `HostedAgentService` 的同一片区域，可一次评审）；
2. **P1-4 / P1-5**（归属校验，抽一个 `OwnsSession(key, me)` 帮助函数，三处统一）；
3. **P1-7 / P1-8**（异步语义与心跳，改动小但需要真机验证：`AskCore` 打印线程 id 对照）；
4. **P1-6**（加 4 行保护，最低成本）；
5. P2 逐条，其中 P2-1（resume runId）需要与前端联调后再定方案。

## 6. 验证建议（可复现）

```bash
# P1-1：两个宿主同数据根，A 跑长任务时启动 B，观察 A 的任务状态被改 FAILED
# P1-2：同一 key 先发流式（停在审批），再发 stream=false，观察 DELETE /v1/sessions 是否被放行
# P1-3：造 65 个会话触发 Trim，再用被淘汰的 key 发一条需审批的工具
# P1-4：重启宿主后，用任意 token 调 GET /v1/sessions/<别人的key>/events
# P1-7：在 InlineApprovalBroker.AskCore 首行打印 CurrentManagedThreadId 与 Dispatcher 线程 id
# P1-8：把 a2a_locks 表设为只读（模拟续租失败），跑一条超过 3 分钟的 A2A 任务，观察是否有日志
```

---

## 7. 修复记录（2026-12-05 同日完成）

### 7.1 已修

| 编号 | 文件 | 做法 |
|---|---|---|
| P1-1 | `SqliteA2ATaskStore.cs` | `RecoverOrphanedAsync` 增加 `NOT EXISTS` 子查询：该 `contextId` 的锁仍由**别人**持有且未过期 ⇒ 视为存活实例，跳过回收 |
| P1-2 | `AgentWebHost.cs` | 非流式分支改走 `TryBeginActive`（CAS），抢不到 409；租约失败时显式 `SetActive(false)`；删掉盲写的 `SetActive(true)` |
| P1-3 | `AgentWebHost.cs` | 抽出 `ForgetSession(key)`（7 张表 + Broker 收尾），`OnEvicted` 与 `DELETE /v1/sessions` 共用 |
| P1-4 | `AgentWebHost.cs` | 事件回放改 fail-closed：`(!TryGetValue \|\| owner != me)` ⇒ 404 |
| P1-5 | `AgentWebHost.cs` | `POST /v1/selection` 用 `GetOrAdd` 原子绑定/校验；`GET` 已绑定且非本人 ⇒ 404 |
| P1-6 | `ChatPanelViewModel.cs` | `OnEditRequest` 加 `IsSending` 拦截；`_cts.Token` 改局部捕获 |
| P1-7 | `InlineApprovalBroker.cs`、`AgentApprovalChannel.cs` | `AskAsync` 改 `TaskCompletionSource` + `Task.Delay` 真异步；broker 分支补 `Task.Run` 隔离 |
| P1-8 | `TestStudioA2AHandler.cs`、`CrossProcessLease.cs` | 心跳改 `await RenewLockAsync`，检查返回值并记日志；`CrossProcessLease` 增加 `log` 注入 |
| P2-2 | `InlineApprovalBroker.cs` | 取消/超时路径先 `TrySetResult(false)` 占位再 `MarkResolved`，卡片统一置灰 |
| P2-3 | `A2AMethodAliases.cs` | `EnableBuffering(MaxBodyBytes)`；超限 `IOException` 转 413 |
| P2-6 | `AgentWebHost.cs` | `SessionRun.InterruptId` 加 `volatile` |
| P2-7 | `AgentWebHost.cs` | 新增 `resumeResolved`：resume 已结算审批后，finally 不再 `CancelAll` / 取消 run |

### 7.2 有意未改

- **P2-1（resume 的 runId / Last-Event-ID）**：改 `runId` 复用与 SSE 续传语义需要与前端（`AgentWebUi`）联调，单独排期。
- **P2-4（工具结果预算扣减）**：影响仅为"额度少几十字符"，改动会动到注入文本长度，收益不足以承担回归风险。
- **P2-5（`IsSending` 的 try 范围）**：三处前置调用当前都有内部兜底，实际无可抛点；整段重排 try 的收益低于改动风险。
- **P3 三项**：均为无功能影响的整洁性问题。

### 7.3 验证

| 项 | 结果 |
|---|---|
| `build.bat -strict`（`-t:Rebuild`，分析器全开） | **0 warning / 0 error**（1:36.95） |
| 测试项目构建 | 0 warning / 0 error |
| 相关单测（A2A 存储/运行时/协议/gRPC、租约、审批、AG-UI、Web 安全/端点、ScopedAppContext、DeadLetter） | 全绿 |
| 新增回归用例 | `WorkingTaskOfLivePeer_IsNotRecovered`、`P0_SessionEvents_RequireOwnership`、`P1_Selection_RequiresOwnership`（3 条）+ `ScopedAppContext` 断言改为钉 `ForgetSession` |
| 协议门禁 | `verify-ag-ui` **45 PASS / 0 FAIL**；`verify-a2a` **20/0**；`verify-tool-approval` **93 PASS / 0 FAIL** |
| 全量单测 | 3011 条 / 37 失败 —— **均为并行执行时的 UI/端口/DataRoot 冲突**（涉及未改动的 `MainWindowViewModelTests`、`QuestionNavigatorContractTests`、`SosWireConnectTests` 等；逐类单跑全绿） |

> 全量失败不是本次改动引入：失败类逐个单跑均为 0 失败，且失败原因集中在 Prism 视图定位、socket 995、外部服务缺失。

