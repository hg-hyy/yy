# A2A 服务端：tasks/resubscribe、pushNotificationConfig 与 gRPC 鉴权

> ⚠️ **已被取代（2026-12-01 下午）**：事件缓冲与推送投递改由官方 `A2AServer` 提供，本文的手写实现已删除；gRPC 鉴权拦截器保留。见 `docs/a2a-official-pipeline-2026-12-01.md`。

- 日期：2026-12-01
- 来源：上一轮留下的三项欠账（`docs/a2a-grpc-binding-2026-12-01.md` §6）
- 产物：`A2AServer`（事件缓冲 + 4 个 push 方法 + 推送投递）、`A2AGrpcService`（SubscribeToTask / pushConfig / ListTasks）、`A2AGrpcAuthInterceptor`、`verify-a2a` T10e/f、T11e/g、T12

## 1. tasks/resubscribe：要的是"补上漏掉的"，不是"从现在开始"

`Channel` 只能从现在开始读，而断线重连的客户端要的是断线之后漏掉的那段。所以任务里落一份**带序号的环形缓冲**：

```csharp
List<TaskEvent> _events;    // TaskEvent(Seq, Kind, Text, State)
long _firstSeq, _nextSeq;
bool _lost;                 // 早期事件被裁过
SemaphoreSlim _signal;      // 有新事件时 release，订阅方据此唤醒
```

- 追加：`Append()` 在锁内分配 seq；超过 `MaxEvents = 4096` 就丢最早的一半并置 `_lost`（长输出任务不能把内存吃穿）。
- 订阅：`ReadEventsAsync(fromSeq, ct)` 先补缓冲里已有的，再等 `_signal` 追新的；**任务到终态且无新事件时自然收口**。
- 缓冲被裁过（`fromSeq < _firstSeq`）时先给一条 `snapshot`（当前全文＋状态，`append=false`），
  否则订阅方会静默少掉前半段 —— 这比"少给一段"更糟，因为客户端会以为拿到的是完整历史。

事件来源统一：`RunTaskAsync` 在开始时写一条 `status(WORKING)`、每个 chunk 写一条 `artifact`、收尾写一条终态 `status`；`CancelTask` 立刻写 `status(CANCELED)`（不能等运行体自己收尾，用户点了停止要马上看到）。

两个绑定共用这条缓冲：JSON-RPC 的 `tasks/resubscribe` 推 SSE，gRPC 的 `SubscribeToTask` 推 `StreamResponse`，重放语义完全一致。

> 不做"从客户端上次收到的 seq 起"的协商：规范没定义这个字段，而缓冲里本来就有全部事件，
> 重放一遍既简单又不会漏。

## 2. pushNotificationConfig：存储 + 真的投递

四个方法（`set` / `get` / `list` / `delete`），配置挂在任务上（`TaskEntry.PushConfigs`，key = configId）。

**参数两种形状都收**：规范是 `{taskId, pushNotificationConfig:{id,url,token}}`，
而 a2a-dotnet SDK 的 proto 是扁平的 `{taskId, id, url, token}`。只认一种就会"curl 通、SDK 不通"。

一个容易踩的坑：**push 配置类方法里 `params.id` 是配置 id，任务 id 在 `taskId`**。
直接复用 `tasks/get` 的 `FindTask(prms)`（它读 `id`）会把配置 id 当任务 id 查，永远查不到。

还支持**内联配置**：`message/send` 的 `params.configuration.pushNotificationConfig` 直接带上回调地址。
这是真实客户端最常用的写法 —— 等任务建完再 `set`，终态通知已经错过了。

投递：任务收尾时把终态 POST 给所有登记的地址（`Authorization: Bearer <token>` 可选），
**尽力而为** —— 5 秒超时、失败只吞掉这一次通知，不 await 在收尾里（对端不响不能把"任务已完成"的状态回报也拖住）。

卡片能力位同步改成 `pushNotifications = true`（之前是 false，因为当时确实不支持）。

## 3. gRPC 鉴权：HTTP 中间件管不到它

gRPC 走的是另一条请求处理路径（HTTP/2 + `MapGrpcService`），`/v1/*` 与 `/a2a` 的中间件**不覆盖**它。
加了 gRPC 端口却不加校验，等于开了一个绕过令牌的旁路：知道端口就能建任务、跑 Agent、读别人的任务状态。

`A2AGrpcAuthInterceptor : Interceptor`，覆盖一元/服务端流/客户端流/双向流四个入口。口径与 HTTP 完全一致：

| 部署形态 | 行为 |
|---|---|
| 既没共享 token 也没身份表 | 放行（`Start` 已保证这种部署只监听回环） |
| 配了共享 token | 必须匹配（大小写敏感） |
| 配了个人身份表 | 必须能解析成某个用户；**共享口令不再生效**（与 HTTP 一致，否则等于留后门） |

令牌从 `authorization: Bearer <token>` 或 `x-api-key` 元数据取。
拒绝时抛 `Unauthenticated` 而不是 `PermissionDenied`：前者告诉客户端"补凭据就能过"，
后者意味着"凭据有效但没权限"，会把排查引到授权配置上去。

判定逻辑抽成纯函数 `IsAuthorized(authorization, apiKey)` —— 构造 `ServerCallContext` 成本太高，
不抽出来就没人会给它写测试。

## 4. 验证

### 单元测试（`A2AGrpcAuthTests`，4 例）

无 token/无身份放行；共享 token 精确匹配（`x-api-key` 等价、大小写敏感）；身份表按人解析；
**同时配两者时按个人身份**（共享口令失效）。

### 真机（`A2A_LIVE` + `A2A_GRPC` + `A2A_GRPC_TOKEN`）

| 项 | 断言 |
|---|---|
| T10e `tasks/resubscribe` | 重放出 `[状态]` 与 `[产物]` 两类事件，任务终态自然收口 |
| T10f pushConfig | set → get 回读 url 一致 → delete 成功 |
| T10i 内联配置 + 投递 | mock 真的收到 `POST /push/notify`（带 `Authorization`，body 含 taskId/status/artifacts）|
| T10g 删除后回读 | 报"不存在"（不是返回旧值） |
| T11e gRPC `SubscribeToTask` | 收到 artifact 与 status 两类帧 |
| T11g gRPC pushConfig | create → get → list → delete |
| T12a 无令牌 | `Unauthenticated` |
| T12b 带令牌 | 通过鉴权（`NotFound` 而非 `Unauthenticated`） |
| T12c 错误令牌 | `Unauthenticated` |

### 投递的硬证据

只验 `set/get` 是验不出"投递"的（配置存下来也算通过）。所以 T10i 直接让 mock 当回调地址：

```
+ T10i 内联推送配置真的投递到回调地址 — POST /push/notify [auth]
  body={"taskId":"task-eeda2c9eff8f","contextId":"ctx-f55e64f25b74",
        "status":{"state":"TASK_STATE_COMPLETED",…},"artifacts":[…]}
```

`[auth]` 是 mock 对 `Authorization` 头的标记 —— 证明 `token` 也真的带上了。

## 5. 还没做

| 项 | 说明 |
|---|---|
| 推送重试 | 现在投递一次，失败即丢；要可靠投递得加队列与退避 |
| 推送签名 | 只支持可选 Bearer token，没有 HMAC 签名（对端无法验证来源） |
| 事件缓冲持久化 | 仍在内存，重启即丢（任务表本身也没持久化） |
| `GetExtendedAgentCard` | 仍 `Unimplemented`：公开卡片走 `/.well-known/agent-card.json` 就够了 |
