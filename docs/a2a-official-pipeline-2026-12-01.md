# A2A 服务端改用官方 A2AServer 管线（重构）

- 日期：2026-12-01
- 取代：`docs/a2a-server-2026-12-01.md`（手写 JSON-RPC）、`docs/a2a-resubscribe-and-push-2026-12-01.md`（手写事件缓冲/推送）、`docs/a2a-grpc-binding-2026-12-01.md` §2（自编译 proto）
- 新增：`src/Agent/Grpc/TestStudioA2AHandler.cs`；删除 `Web/A2AServer.cs`(524) + `Grpc/A2AGrpcService.cs`(248) + `Grpc/a2a.proto`(733)

## 1. 为什么重构

之前为了把 TestStudio 暴露成 A2A Agent，手写了三份东西：JSON-RPC 分发、gRPC 服务、proto 副本；
外加自己实现的任务表、事件缓冲（resubscribe）、推送配置与投递。合计约 1500 行，全都要跟着规范演进。

官方 `A2A.AspNetCore` 的 `A2AServer` 已经把 **11 个 RPC 全实现**（含 `tasks/resubscribe`、
pushNotificationConfig 四个方法），gRPC 绑定也有 `A2A.Grpc.AspNetCore`（`MapGrpcA2A()`）。
我们要写的只剩一件事：**把一个 TestStudio Agent 跑成一条任务** —— 一个 `IAgentHandler`。

## 2. 现在的结构

```csharp
// 注册（builder 阶段）
builder.Services.AddSingleton(hosted);                                  // handler 的依赖必须进容器
builder.Services.AddSingleton<Func<string, IAgentService>>(_ => key => a2aAgentFactory!(key));
builder.Services.AddA2AAgent<TestStudioA2AHandler>(BuildA2ACard(url, grpcUrl));
builder.Services.AddA2AGrpc();                                          // gRPC 绑定

// 路由（app 阶段）
app.MapA2A(A2AEndpoints.RpcPath);            // POST /a2a（JSON-RPC）
app.MapWellKnownAgentCard(a2aCard);          // GET /.well-known/agent-card.json
app.MapGrpcA2A();                            // gRPC（独立 h2c 端口）
```

`TestStudioA2AHandler : IAgentHandler` 只做四件事：抢占单流 → `SubmitAsync` → `StartWorkAsync` →
把 `SendStreamingAsync` 的 chunk 按序写成 artifact → `CompleteAsync` / `FailAsync` / `CancelAsync`。

chunk 回调是**同步 Action**，而 `AddArtifactAsync` 是异步的 —— 仍然走一条 channel 由单独的泵按序写出，
不能在回调里 fire-and-forget（会乱序，这个坑在手写实现里踩过）。

## 3. 行为差异（换管线后真实变化，客户端要知道）

| 项 | 手写实现 | 官方管线 |
|---|---|---|
| JSON-RPC 方法名 | `message/send` 与 `SendMessage` **都认** | **只认 proto 名**（`SendMessage` / `GetTask` / `CancelTask`…）；规范文本名返回 `-32601 Method not found` |
| 终态任务 `tasks/resubscribe` | 允许重放 | 拒绝：`Task is in a terminal state and cannot be subscribed to` |
| 终态任务 `tasks/cancel` | 返回原状态 | 拒绝：`FailedPrecondition` / `Task is already in a terminal state` |
| 推送地址校验 | 只校验 http/https | 默认**强制 HTTPS**；本机回环用 `PushNotificationUrlOptions.AllowLoopback` 放开 |
| 内联推送配置字段 | `configuration.pushNotificationConfig` | `configuration.taskPushNotificationConfig`（proto: `task_push_notification_config`）|
| push config 的 id | 服务端生成可回查 | 服务端会生成并回显，但 **get/delete 查不到**；必须由调用方显式给 id |

最后一条是实测出来的官方怪癖：`CreateTaskPushNotificationConfig` 不传 id 时服务端自己造一个，
`list` 里能看到，`get` 却报 `Push configuration not found`（存储 key 与回显 id 不一致）。
所以客户端 `CreatePushConfigAsync` 改成**自己生成 `cfg-xxxxxxxx` 再传上去**。

## 4. 踩坑

| 现象 | 根因 | 修法 |
|---|---|---|
| 启动即 `Unable to resolve service for type 'IHostedAgentService' while attempting to activate 'TestStudioA2AHandler'` | `AddA2AAgent<T>` 是**按构造函数激活** T 的，不是用我们注册的工厂 | 把 handler 的依赖（`IHostedAgentService`、`Func<string,IAgentService>`）也注册进容器 |
| 每个任务 `REJECTED`、零日志 | `TryBeginActive` 内部是 `TryGetValue` + CAS，**先抢后建**恒为 false | 先 `_createAgent(key)`（GetOrCreate 建实例）再 `TryBeginActive`（这条在手写实现里也踩过） |
| `Agent handler did not produce any response events` | 漏了 `SubmitAsync()`：任务没建出来，后续 StartWork/Artifact 全被丢 | 进 `ExecuteAsync` 第一件事就 `SubmitAsync` |
| `AddArtifactAsync` 命名参数 `mediaType` 编译不过 | SDK 第三个 string 参数不是 mediaType | 用位置参数 |
| 卡片构造 `AgentCard.Url` / `PreferredTransport` 不存在 | 1.0 把地址移到 `supportedInterfaces` | 只填 `SupportedInterfaces`（每项必须带 `protocolVersion`） |

## 5. 验证

真机（`--urls :5324 --grpc-url :5331 --token tk-live-991`）：

```
43/0 —— A2A 客户端契约全绿
```

覆盖：T1–T9 mock 契约、T10a–i（JSON-RPC 收发/任务查询/终态拒绝/推送增删查/**内联配置真的投递**）、
T11a–h（gRPC 收发/状态/产物/终态语义/推送配置/NotFound）、T12a–c（gRPC 令牌鉴权三态）、
T13a–c（**官方 A2AGrpcClient 连我们**）、T14（`A2AService` + `PreferredBinding=grpc`）。

单测：`A2AGrpcAuthTests` 4/0、`A2AProtocolTests` 28/0、`AgUiProtocolTests` 15/0、`AgUiStateTests` 5/0。

## 6. 取舍

| 项 | 说明 |
|---|---|
| 规范方法名兼容 | ✅ **已补回**（`A2AMethodAliases` 中间件，见 §7）。原本换管线后只认 proto 名，照规范手写会撞 `-32601` |
| 终态任务重放 | **丢了**。终态任务用 `tasks/get` 取结果即可，订阅本来就没有后续事件 |
| 任务表 / 事件缓冲 | 交给 `InMemoryTaskStore` + `ChannelEventNotifier`，仍是**进程内、重启即丢** |
| 自编译 proto | 只保留在 harness（`src/ChatModule/tools/verify-a2a/a2a.proto`）做独立存根，产品侧不再需要 |

## 7. 方法名兼容层（补回）

换成官方管线后只认 proto 名（`SendMessage` / `GetTask` / `CreateTaskPushNotificationConfig`…），
而规范文本写的是 `message/send` / `tasks/get` / `tasks/pushNotificationConfig/set`。
照规范手写的客户端会拿到 `-32601 Method not found` —— 这个错误看起来像"服务没实现"，很难往命名上想。

`A2AMethodAliases`（`app.UseA2AMethodAliases()`，在 `MapA2A` 之前进管道）读一遍请求体，
把 `method` 改写成 proto 名，其余字段原样保留：

```
message/send                      → SendMessage
message/stream                    → SendStreamingMessage
tasks/get | cancel | list | resubscribe
tasks/pushNotificationConfig/set|get|list|delete
agent/getExtendedCard             → GetExtendedAgentCard
agent/getAuthenticatedExtendedCard（旧名）
```

三条边界，都是"不能弄坏正常请求"：

1. **不该改的一个字都不动**：proto 名、未知方法、坏 JSON 一律原样放行（坏 JSON 交给下游按 `-32700` 报错）；
2. **只处理 `POST /a2a` 且 ≤1MB**，不做协议转换 —— 两种命名的参数形状本来就一致；
3. **保留中文**：`JsonNode.ToJsonString()` 默认把非 ASCII 转成 `\uXXXX`，语义等价但体积涨 6 倍、日志没法看，
   所以显式用 `UnsafeRelaxedJsonEscaping`。

验证：`A2AMethodAliasTests` 12/0（7 个映射 + proto 名不动 + 未知方法 + 坏 JSON + 批量数组 + 参数不动），
真机 T15（用 `message/send` 发消息拿到 task），全套 **44/0**。
