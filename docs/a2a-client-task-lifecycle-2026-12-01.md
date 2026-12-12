# A2A 客户端任务生命周期（P2-4）

- 日期：2026-12-01
- 来源：`docs/three-repo-capability-gap-2026-12-01.md` P2-4（客户端只有 `message/send` + `message/stream`）
- 产物：`src/Agent/Interfaces/IA2AService.cs`（新 DTO + 7 个方法）、`src/Agent/Services/A2AService.cs`、`src/Agent/Services/A2AProtocol.cs`

## 1. 为什么必须补

补齐前：发一条消息 → 拿到最终文本。远端跑十分钟的活一旦超时，**只能整轮重来**；用户点"停止"只停本地，远端还在烧算力；断线后再接上要从头发一遍。

补齐后：

| 能力 | 方法（JSON-RPC） | 用途 |
|---|---|---|
| 发消息并拿 taskId | `message/send` | 之后才追得动、停得下来 |
| 查任务 | `tasks/get` | 超时后确认到底跑完没有、产物是什么 |
| 停任务 | `tasks/cancel` | 用户点停止 → 告诉远端停（协作式，返回的是远端**自述**状态） |
| 断线续收 | `tasks/resubscribe` | 接着上次收增量，不重发消息 |
| 推送配置 | `tasks/pushNotificationConfig/{set,get,delete}` | 长任务异步通知回调 |

## 2. 实现

### 2.1 走原始客户端，不走 AIAgent

`card.AsAIAgent()` 只给"最终答复"，**不给 task id** —— 没有 id 就无所谓生命周期。所以新方法统一用：

```csharp
var client = A2AClientFactory.Create(card, http, A2AProtocol.BuildClientOptions(cfg.PreferredBinding));
```

（与 `AsAIAgent` 内部同一条路，只是暴露更底层的方法。）

`RunWithClientAsync` 收口"发现卡片 → 建客户端 → 跑一步 → 翻译异常 → Dispose"。
请求体由 `A2AProtocol.BuildSendRequest` 构造，`messageId` **每次新生成**（复用会被远端当重放）。

### 2.2 SDK 类型不外泄

`AgentTask` / `TaskStatus` / `StreamResponse` 全部在 `A2AProtocol` 转成 `A2ATaskSnapshot` / 文本：

```csharp
public sealed record A2ATaskSnapshot(
    string TaskId, string ContextId, string State, bool IsTerminal,
    string StatusMessage, string Text, int HistoryCount = 0);
```

`State` 用规范串（`TASK_STATE_WORKING` 等），UI 与模型都不必懂枚举。
顺带修掉一个老坑：`task.Status.Message.ToString()` 会给出**类型名**，现在走 `TextOfMessage` 拆 `Parts`。

### 2.3 最近任务 id

`LastTaskId(endpoint)` 记住每个端点最近一次任务 id（`SendWithTaskAsync` / `GetTaskAsync` / `CancelTaskAsync` 都更新）。工具层因此可以"省略 taskId → 操作刚才那个任务"。

### 2.4 工具层

每个启用端点由 1 条工具变 **2 条**：

1. 主工具（发消息）—— 改用 `SendWithTaskAsync`，答复末尾附 `[远端任务 id: …]`；若远端不实现 `message/send`（个别只做 streaming），自动退回原 `SendAsync` 链路，不因"想拿 id"而丢能力。
2. `<agent>_task`（`action` = `get` / `cancel` / `resubscribe` + 可选 `taskId`）。

为什么不合并成一条：主工具是"发新消息"，生命周期是"操作已有任务"，语义和入参完全不同，合并会让模型分不清"继续那个任务"和"再问一句"。

## 3. 验证

### 3.1 mock 契约（`src/ChatModule/tools/verify-a2a`）

`dotnet run --project src/ChatModule/tools/verify-a2a` → **20/0**（T1–T9；T3c/T7a/T7b 的工具计数断言已按"每端点 2 条"更新）。

### 3.2 真机（`A2A_LIVE=<我们自己的 A2A 服务端>`）

```
dotnet run --project src/ChatModule/tools/verify-a2a          # 先起宿主，A2A 服务端在 /a2a
A2A_LIVE=http://127.0.0.1:5309 dotnet run --no-build
```

| 项 | 断言 |
|---|---|
| T10a | `message/send` 带回 `TaskId` |
| T10b | `LastTaskId` 与之一致 |
| T10c | `tasks/get` 返回 `TASK_STATE_*` 与产物 |
| T10d | `tasks/cancel` 有明确结果（已完成任务被拒也算正确） |
| T10e | `tasks/resubscribe` 未实现时给可读提示（不是原始 HTTP 异常） |
| T10f | `pushNotificationConfig/set` 同上 |
| T10g | 不存在的任务 id 报错而不是空快照 |

**这一段逼出了服务端两个互通性缺陷**（详见 `docs/a2a-server-2026-12-01.md` §5.1）：

1. 卡片 `supportedInterfaces` 缺 `protocolVersion` ⇒ 官方 SDK 解析卡片直接失败；
2. 官方 SDK 的 JSON-RPC 方法名是 proto 风格 `SendMessage` / `GetTask` / `CancelTask`，而服务端只认规范名 `message/send` / `tasks/get` ⇒ 一律 `-32601 未实现的方法`。

两条都只在"换成真 SDK 客户端"时暴露 —— 之前用手写 curl 按规范名测，全绿。

## 4. 还没做

| 项 | 说明 |
|---|---|
| 服务端 `tasks/resubscribe` | 需要把 chunk 落一份可回放缓冲；现在客户端能调，远端（我们自己）返回未实现 |
| 服务端 push config | 同上，4 个方法都未实现 |
| 任务表持久化 | 客户端侧无状态，服务端任务表仍在内存 |
| 远程任务与本地会话的关联 | 现在只记"端点 → 最近任务"，多任务并行时需按 contextId 分组 |
