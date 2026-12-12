# A2A gRPC 绑定

- 日期：2026-12-01
- 来源：`docs/three-repo-capability-gap-2026-12-01.md` P3（gRPC 传输）
- 产物：`src/Agent/Grpc/a2a.proto`（去注解副本）、`src/Agent/Grpc/A2AGrpcService.cs`、`AgentWebHost`（独立 h2c 端口）、`HostOptions --grpc-url`、`verify-a2a` T11

## 1. ★★★ 更正（2026-12-01 11:40）：官方**有** gRPC 包，本节原结论是错的

原结论写的是"实测 A2A SDK 不带 gRPC 传输，只能自己编译 proto"。**这是错的**，错在把「核心包不含」
推广成了「SDK 不带」，而且只翻了本地 NuGet 缓存里已装的两个包，没查同版本号下的其他包。

事实（2026-12-01 核实）：

| 包 | 版本 | 内容 |
|---|---|---|
| `A2A.Grpc` | 1.0.0-preview4（2026-11-02 发布） | `A2AGrpcClient : IA2AClient`（gRPC 客户端）+ `A2AGrpcClientRegistration.Register()` |
| `A2A.Grpc.AspNetCore` | 1.0.0-preview4 | `AddA2AGrpc()` / `MapGrpcA2A()`（gRPC 服务端，挂在 `IA2ARequestHandler` 上） |

MAF 官方文档原话：「gRPC 該 A2A 套件不包含 gRPC 支援。新增 A2A SDK 的選用 gRPC 套件：
`dotnet add package A2A.Grpc --prerelease`」——即**核心包不含、卫星包含**，与 .NET 一贯的拆包方式一致。

**为什么服务端当时仍保留自编译 proto**（已于同日下午废弃，改为官方 `A2A.Grpc.AspNetCore` 的 `MapGrpcA2A()`，见 `docs/a2a-official-pipeline-2026-12-01.md`）：
`MapGrpcA2A()` 要求把服务挂在 SDK 的 `IA2ARequestHandler`（即 `A2AServer` + `IAgentHandler`）上，
而我们的服务端是**手写 JSON-RPC 任务引擎**（`A2AServer.cs`，为了与 AG-UI 共用会话/审批/配额），
不是 `IA2ARequestHandler` 实现。要换成官方包，得把整个服务端重构成 SDK 的 `A2AServer` ——
那是另一件事，不是"加个包"。

**客户端则确实白写了**：`A2AService` 本来就是 `A2AClientFactory.Create`，只要加 `A2A.Grpc` 包 +
注册 + 一个 binding 分支就能连 gRPC 端点。已在同轮补上（见 §7）。

### 1.1 当时的（错误）推理过程，留作反面教材

```
A2A 包依赖: Microsoft.Extensions.AI.Abstractions / Logging.Abstractions / System.Linq.AsyncEnumerable
            / System.Net.ServerSentEvents / System.Text.Json
A2A.dll 里搜 Grpc.Core / ServerCallContext / BindService → 全部为空
```

这段**本身没错**，但它只证明「`A2A` 这个包不含 gRPC」。正确结论应是"去看看有没有卫星包"，
而不是"官方没有"。教训：**判断某个库有没有某能力，要查同版本的包清单，不能只看已装的**。

## 2. 怎么做的

### 2.1 proto：去注解副本

官方 `a2a.proto` 引了 `google/api/{annotations,client,field_behavior}.proto`（80 处），要带一整套 googleapis
依赖。我们只需要**服务与消息**，不需要 HTTP 映射注解，所以生成一份去注解副本 `src/Agent/Grpc/a2a.proto`：

- 删 `import "google/api/*"`（3 行）；
- 删 `option (google.api.http) = { … };` 多行块（含 `additional_bindings`）；
- 删 `option (google.api.method_signature) = "…";`；
- 删字段级 `[(google.api.field_behavior) = REQUIRED]`。

保留 `google/protobuf/{empty,struct,timestamp}.proto`（WellKnownTypes，Grpc.Tools 自带）。

```xml
<PackageReference Include="Grpc.AspNetCore" Version="2.71.0" />
<PackageReference Include="Grpc.Tools" Version="2.71.0" PrivateAssets="All" />
<Protobuf Include="Grpc\a2a.proto" GrpcServices="Server" />
```

### 2.2 两个绑定共用同一张任务表

`A2AServer` 里原本内联的任务表与"跑一遍"的逻辑抽成 `internal` 成员：
`CreateTask` / `FindTaskById` / `CancelTask` / `RunTaskAsync`（`TaskEntry` 增加 `Run` 与 `Chunks` 字段）。

于是：

- 通过 JSON-RPC `message/send` 建的任务，gRPC `GetTask` 查得到；反之亦然；
- 单流保护、`excludeApprovalRequiredTools`（A2A 无审批通道 ⇒ 只读）两个绑定完全一致；
- JSON-RPC 的 SSE 分支仍然自己建 channel（它的帧格式与 gRPC 流不同）。

### 2.3 端口：h2c 必须独占

明文 HTTP/2（h2c）在 Kestrel 上要求端点**只允许 HTTP/2**，而浏览器页面走 HTTP/1.1 —— 同一端口无法兼顾
（除非上 TLS + ALPN）。所以新增 `--grpc-url`，**独立端口**：

```
--urls http://127.0.0.1:5312 --grpc-url http://127.0.0.1:5321
```

启用时 `Start` 不再 `UseUrls`，而是把两个端点都显式 `Listen`（主端口 `HttpProtocols.Http1`，
gRPC 端口 `HttpProtocols.Http2`）。地址只接受 IP / `localhost`（DNS 名在这里无法解析成端点，直接报错而不是静默不监听）。

卡片同步声明第二条路：

```json
"supportedInterfaces":[
  {"url":"http://127.0.0.1:5312/a2a","protocolBinding":"JSONRPC","protocolVersion":"1.0"},
  {"url":"http://127.0.0.1:5321","protocolBinding":"GRPC","protocolVersion":"1.0"}]
```

## 3. 实现范围

| RPC | 状态 |
|---|---|
| `SendMessage` | ✅ 非流式，返回整条 `Task`（含 artifact） |
| `SendStreamingMessage` | ✅ `statusUpdate(WORKING)` → N×`artifactUpdate(append)` → `statusUpdate(final)` |
| `GetTask` / `CancelTask` | ✅ 与 JSON-RPC 共用任务表；不存在 → `NotFound` |
| `SubscribeToTask` | ⛔ `Unimplemented`（任务增量没有可回放缓冲） |
| pushNotificationConfig ×4 / `ListTasks` / `GetExtendedAgentCard` | ⛔ `Unimplemented` |

**未实现的方法必须报 `Unimplemented` 而不是 `Unknown`/`Internal`** —— 客户端据此判断"远端不支持这个能力"
还是"远端坏了"，这两种要走的降级路径完全不同。

## 4. 验证（真机）

```bash
# 1) 起宿主
TestStudio.AgentHost.exe --urls http://127.0.0.1:5312 --grpc-url http://127.0.0.1:5321 --data-root <数据根>

# 2) 用**客户端存根**连上去（verify-a2a 里 GrpcServices="Client" 编译同一份 proto）
A2A_LIVE=http://127.0.0.1:5312 A2A_GRPC=http://127.0.0.1:5321 \
  dotnet run --project src/ChatModule/tools/verify-a2a
```

| 项 | 结果 |
|---|---|
| T11a `SendMessage` 返回 Task | `task-9ebaa06beebd` |
| T11b `GetTask` 状态 | `Completed` |
| T11c 产物非空 | 1 个 artifact |
| T11d `CancelTask`（对已完成任务） | 返回原状态 `Completed`（终态不可取消，正确） |
| T11e `SubscribeToTask` | `Unimplemented` |
| T11f 不存在的任务 | `NotFound` |
| 全套 | **33/0**（mock 20 + JSON-RPC 真机 7 + gRPC 6） |

## 5. 踩坑

| 现象 | 根因 | 修法 |
|---|---|---|
| 宿主启动即 `Could not load file or assembly 'Grpc.Core.Api'` | 加了包只 restore 了 Agent，**宿主 deps 还是旧的** | `dotnet restore src/AgentHost/AgentHost.csproj` 再构建（老规矩：升包要 restore 所有引用方） |
| 编译成片 `CS0104: "Task" 在 Lf.A2a.V1.Task 与 System.Threading.Tasks.Task 之间不明确` | proto 里的 `Task`/`TaskStatus` 与 BCL 同名 | 文件级别名 `using ProtoTask = Lf.A2a.V1.Task;` |
| 流式方法 `CS0115 没有找到适合的方法来重写` | 生成的是 `IServerStreamWriter<T>`（不是 `IAsyncStreamWriter<T>`），且返回类型要与基类一致 | 按生成签名改 |
| `TaskStatusUpdateEvent` 没有 `Final` 字段 | 1.0 proto 里没有它（JSON 才有），最终态靠"最后一条 statusUpdate" 表达 | 去掉赋值 |

## 6. 还没做

| 项 | 说明 |
|---|---|
| `SubscribeToTask`（两个绑定都缺） | 需要把 chunk 落一份可回放缓冲 |
| pushNotificationConfig | 4 个 RPC，长任务异步通知 |
| gRPC 的 token 鉴权 | 现在只靠端口/网络隔离；JSON-RPC 那套 bearer 中间件是 ASP.NET 管道，不覆盖 gRPC 端点 |
| TLS + ALPN 单端口方案 | 若必须同端口，需要证书；当前设计是"多一个端口" |

## 7. 客户端改用官方 A2A.Grpc（2026-12-01 追加）

§1 的更正落地：既然官方有 `A2A.Grpc`，客户端就不该自己编译 proto 了。

```xml
<PackageReference Include="A2A.Grpc" Version="1.0.0-preview4" />
```

两处改动：

1. `A2AService` 静态构造里 `A2AGrpcClientRegistration.Register()` ——
   不注册的话 `A2AClientFactory` 只认识 JSONRPC / HTTP+JSON，卡片声明了 GRPC 也解析不出客户端，
   会静默退回默认绑定。重复注册官方实现会抛，所以吞掉异常（幂等语义）。
2. `A2AProtocol.BuildClientOptions` 增加 `grpc` / `a2a-grpc` / `http2` 分支 →
   `PreferredBindings = [ProtocolBindingNames.Grpc]`。

配置里给端点填 `PreferredBinding: "grpc"` 即可走 gRPC。

### 命名空间不冲突（关键）

官方包把 proto 生成类型放在 **`A2A.Grpc.Protos`**，我们自编译副本在 **`Lf.A2a.V1`** ——
两边可以同时存在于同一个进程。这也是 T13 能成立的前提。

### 验证：官方客户端连我们**手写**的服务端

| 项 | 结果 |
|---|---|
| T13a 官方 `A2AGrpcClient.SendMessage` | `task-bd71ef3433e3` |
| T13b 官方 `GetTask` | `Completed` |
| T13c 官方 `SubscribeToTask` | 重放 3 帧 |
| T14 `A2AService` + `PreferredBinding=grpc` | `task-c41c7d7da382` |

全套 **43/0**。T13 的意义超出能用：它证明**自编译 proto 的线格式与官方一致**
（否则官方客户端解析不了我们的响应），也就是手写服务端不是自娱自乐。

### 又一个版本坑

```
error NU1605: 检测到包降级: Google.Protobuf 从 3.36.2 降级到 3.31.1
error NU1605: 检测到包降级: Grpc.Net.Client 从 2.84.0 降级到 2.71.0
```

`A2A.Grpc` 要求 `Google.Protobuf >= 3.36.2`、`Grpc.Net.Client >= 2.84.0`，
而 harness 当时钉的是 3.31.1 / 2.71.0。**显式钉低版本会变成硬错误**（NU1605 默认当错误），
统一升到 2.84.0 / 3.36.2 才通。

同一条老规矩再次生效：**加包只 restore 了 Agent，宿主 bin 里就没有 `A2A.Grpc.dll`**，
表现为启动即 `Could not load file or assembly`。升/加包必须 restore 所有引用方。
