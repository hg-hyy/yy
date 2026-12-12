# Agent 模块深度审计：CLI / WPF / Web Host / AG-UI / A2A

- 日期：2026-11-30（第二轮：多端协议与宿主）
- 范围：`src/Agent/Web`（Web Host + AG-UI）、`src/Agent/Services/A2A*`（A2A 客户端）、`src/AgentHost`（CLI/服务宿主）、`src/ChatModule`（WPF 面板）的对接面
- 方法：协议契约逐字段对照规范 + 跨端（服务端/前端/CLI）一致性 + 构建图核对
- 与既有审计的关系：`docs/agent-runtime-audit-2026-11-15.md`、`agent-module-deep-audit-2026-11-29.md` 覆盖的是运行时/权限/轮换；本文只记**多端协议与宿主装配**，不重复。

## 1. 修复清单

| 编号 | 面 | 缺陷 | 用户可见后果 | 处置 |
|---|---|---|---|---|
| G1 | AG-UI | 入口只认自定义 `text` 字段，**不认 AG-UI 标准的 `messages` 数组** | 任何标准客户端（CopilotKit / 官方 SDK）都拿到 400「text 不能为空」，等于宣称支持 AG-UI 但一个都连不上 | 已修：`AgUiRequest.Messages` + 文本解析 |
| G2 | AG-UI | 失败分支只发 `RUN_ERROR`，**不发 `TEXT_MESSAGE_END`** | 按规范实现的客户端停在"正在输入"（START 永远等不到 END） | 已修：先闭合消息再报错 |
| G3 | AG-UI | 工具轨迹缺 `callId` 时用 `Math.Abs(ToolName.GetHashCode())` 兜底 | ① 同名工具一次运行内调用两次 → **完全相同**的 id，前端按 id 归并 ⇒ 两次调用合并、参数/结果互相覆盖；② `int.MinValue` 时 `Math.Abs` 直接抛 `OverflowException` | 已修：进程内递增序号 |
| A1 | A2A | `SendStreamingAsync` 把内部 10 分钟超时抛成 `OperationCanceledException`（`SendAsync` 却翻成 `TimeoutException`） | 调用方无法区分"用户取消"与"远端超时"，日志和 UI 都把超时事故说成"已取消" | 已修：统一翻译成 `TimeoutException` |
| C1 | 构建 / CLI | 上一轮"删冗余 `ProjectReference`"把 `AgentHost` 的 `Core`/`Shared`/`Tools` 也删了 | 宿主工程直接编译失败（成片 `CS0246 命名空间 Core 不存在`）—— 服务端根本无法出包 | 已修：加回三条显式引用 |
| C2 | CLI | `--help` 里 `--data-root` 仍写"默认 `<exe>\TestStudio`" | 按帮助去程序目录找数据，实际在 `%USERPROFILE%\TestStudio` | 已修 |
| C3 | 运行时装配 | `AgentHost` 的 `project.assets.json` / `deps.json` 仍停在 `Microsoft.Agents.AI.Tools.Shell/1.11.1`，而 `Agent.csproj` 早升到 `1.28.0-preview` | 进程能起、`/healthz` 正常，但**任何聊天请求都 500**：`Could not load file or assembly 'Microsoft.Agents.AI.Tools.Shell, Version=1.28.0.0'` | 已修：对宿主单独 `dotnet restore` + 重建 |

## 2. G1：AG-UI 标准请求体被拒（最严重）

AG-UI 规范（以及 CopilotKit、`@ag-ui/client`）的 run 请求是：

```json
{
  "threadId": "t1",
  "runId": "r1",
  "messages": [{ "id": "m1", "role": "user", "content": "帮我跑一遍回归" }],
  "state": {}, "tools": [], "context": []
}
```

而修复前的接收模型只有：

```csharp
public sealed record AgUiRequest(string? ThreadId, string? Text, SelectionPayload? Selection = null);
```

`messages` 被 System.Text.Json 忽略 ⇒ `Text` 为 null ⇒ `ChatCore` 第一步就 `400 {"error":"text 不能为空"}`。

也就是说：**这个通道只对"读我们源码自己拼 body"的客户端有效**。`AgUiEvents` 的注释还写着"AG-UI 1.0 事件类型名"、"对外标准接口"，而入口本身不是标准的 —— 属于"实现了但拿不到"的同类问题。

修复后的解析优先级（`AgUiRequest.ResolveText`）：

1. 自定义 `text` 非空 ⇒ 用它（不破既有前端）；
2. 否则从 `messages` 里取**最后一条 `role == "user"`**：
   - `content` 是字符串 ⇒ 直接用；
   - `content` 是 parts 数组 ⇒ 只拼 `text` 部分（非文本 part 不猜）；
   - `content` 是单个 `{type:"text",text:"…"}` ⇒ 取 `text`；
3. 都没有 ⇒ 空串，端点照旧 400，但错误信息仍然是"text 不能为空"。

`threadId` 继续当会话 key（自动加 `web-` 前缀），所以标准客户端的多轮上下文能接上。

## 3. G2：失败时消息不闭合

修复前：

```csharp
case AgentStreamFrameKind.Error:
    if (agUi) await WriteEventAsync(..., AgUiEventType.RunError, ...);
    failed = true;
```

`TEXT_MESSAGE_START` 在流开头就发了，出错时只补 `RUN_ERROR`。AG-UI 的 run 语义里 `RUN_ERROR` 会终止 run，但**消息流本身没有闭合** —— 严格实现的客户端（按 `TEXT_MESSAGE_START/END` 配对渲染气泡）会一直显示"正在输入"。

修复：`Error` 帧在 AG-UI 分支先发 `TEXT_MESSAGE_END`（同一个 `messageId`），再发 `RUN_ERROR`。顺序有讲究：先闭合再报错，客户端不会把错误挂到"仍在流式"的气泡上。

## 4. G3：兜底 callId 会撞车，还会抛异常

```csharp
var callId = string.IsNullOrWhiteSpace(trace.CallId)
    ? $"{trace.ToolName}-{Math.Abs(trace.ToolName.GetHashCode()):x8}"   // 修前
    : trace.CallId!;
```

两个问题：

- **同一次运行里同名工具被调用两次**（很常见：连续 `ReadFile` 两个文件，只是 `CallId` 没回填）⇒ 两次得到完全一样的 `callId` ⇒ 前端 `toolCallId → 气泡` 的映射互相覆盖，第二次的 args/result 会盖掉第一次。
- `string.GetHashCode()` 可以是 `int.MinValue`，`Math.Abs(int.MinValue)` 抛 `OverflowException`（概率极低，但它是纯函数，一次抛就把整条工具轨迹映射打断）。

修复：`Interlocked.Increment(ref _fallbackCallSeq)`，同一 run 内必然唯一。`CallId` 有值时仍然原样用（真实配对键优先）。

## 5. A1：A2A 流式超时被说成"取消"

`SendAsync` 有：

```csharp
catch (OperationCanceledException) when (!ct.IsCancellationRequested)
    => throw new TimeoutException(...);
```

`SendStreamingAsync` 没有 —— 而且它不能简单照抄：C# 不允许在 `try/catch` 里 `yield`。所以改成两层：

```csharp
public IAsyncEnumerable<string> SendStreamingAsync(...)          // 门面
    => GuardTimeoutAsync(StreamCoreAsync(...), ct);              // 包装层做异常翻译

private static async IAsyncEnumerable<string> GuardTimeoutAsync(...)  // try/finally + yield 合法
{
    await using var enumerator = source.GetAsyncEnumerator(ct);
    while (true)
    {
        try { if (!await enumerator.MoveNextAsync()) break; }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            => throw new TimeoutException(...);
        yield return current;
    }
}
```

`yield` 在 `try-finally`（无 catch）里合法，异常转换放在内层 `try-catch`（无 yield）里，两层各自满足编译器约束。

## 6. C1：为什么"冗余引用"不是冗余（重要判据）

上一轮 P1 按"`AgentHost` → `Agent` → `Core/Shared/Tools`，所以后三条是可传递的冗余"删掉了直接引用，当时整解决方案构建 **0 错误**。这次单独构建宿主却全线 `CS0246`。

根因：**传递项目引用是 `IncludeTransitiveProjectReferences` 目标把 `@(_TransitiveProjectReferences)` 补进 `ProjectReference` 实现的，而这份清单来自 `ResolvePackageAssets` 任务的输出** —— 该目标在**没有 `PackageReference`** 的项目上会被跳过。`AgentHost` 恰好只有 `ProjectReference` + `FrameworkReference`，于是"传递"从未发生。

当时能编过的原因是旧 `project.assets.json` 里这三条还是**直接依赖**（删 csproj 后没 restore）；后来一次 restore 按新 csproj 重算，问题才浮出来。

**判据（写进记忆）**：删 `ProjectReference` 前看两件事 —— ① 本工程是否 `PackageReference` 非空；② 源码是否直接 `using` 该命名空间。二者任一为"否"就不许删。验证方式必须是**单项目构建**，不是整解决方案（整解决方案会被别人的传递引用掩盖）。

## 7. C3：宿主 deps 陈旧 —— 进程能起、聊不了

C1 修完、编译通过、`/healthz` 也返回 `{"ok":true}`，但一发聊天就 500：

```
{"error":"创建会话失败：Could not load file or assembly
  'Microsoft.Agents.AI.Tools.Shell, Version=1.28.0.0, ...' 系统找不到指定的文件。"}
```

排查（三步就够）：

| 检查 | 结果 |
|---|---|
| `src/Agent/Agent.csproj` 的包版本 | `Microsoft.Agents.AI.Tools.Shell 1.28.0-preview.261106.1` |
| 宿主 bin 里有没有这个 dll | **有**（`Microsoft.Agents.AI.Tools.Shell.dll`） |
| 宿主 `deps.json` 登记的版本 | **`1.11.1`** ← 元凶 |

.NET 宿主按 `deps.json` 决定探测哪些程序集及其版本；被请求的是 1.28 而清单里只有 1.11.1，于是按"找不到"处理。dll 明明躺在同目录也没用 —— 这类故障最容易被误判成"部署漏拷文件"。

根因：`Agent.csproj` 升级包版本后，**只有 Agent 自己被 restore 过**；`AgentHost` 的 `obj/project.assets.json` 一直是旧的，`deps.json` 就按旧资产生成。

**判据（写进记忆）**：升级/新增 `PackageReference` 后，要对**所有引用方**逐一 `dotnet restore`，不能只 restore 改动的那个工程；`deps.json` 是 per-project 生成的，不会从上游继承。验证方式是看 `obj/project.assets.json` 里目标包的版本，而不是看 bin 里有没有同名 dll。

修完的端到端结果（本节与 §7 的验证数据同源）：

```
POST /v1/ag-ui  {"threadId":"t-audit","messages":[{"role":"user","content":"你好"}]}
→ HTTP 200  id: 0 / retry: 3000 / event: RUN_STARTED
            data: {"type":"RUN_STARTED","threadId":"web-t-audit","runId":"run-43a0…"}
            event: TEXT_MESSAGE_START …

POST /v1/ag-ui  {"threadId":"t-audit2","text":"你好"}          → 同样 200（老格式不破）
GET  /healthz                                                  → {"ok":true,"sessions":[…],"sessionCount":2}
```

## 8. 查过但本轮不改的观察项

| 项 | 现状 | 为什么不改 |
|---|---|---|
| SSE `id:` 已发、但服务端不读 `Last-Event-ID` | `WriteEventAsync` 的注释写"客户端带 Last-Event-ID 重连时服务端才知道从哪继续"，实际没有任何续传实现；前端 `sse.ts` 用 fetch+stream，不会自动重连，只记录 `lastEventId` | 当前不构成功能缺陷（客户端不重连）。但注释是**错的**，下次做续传时别被它误导 |
| `/v1/usage`、`/v1/diagnostics`、`/metrics`、`/v1/logs` 不带 `HttpContext` | 多用户部署时任何人都能看到全量运维视图（含他人会话计数） | 已在 2026-11-29 记录为已知；改它要动配额/日志的归属模型，超出本次范围 |
| `A2AService.CreateHttpClient` 每次调用 new `HttpClient` | 高频 A2A 调用会有 TIME_WAIT 压力 | 用量低；带 per-endpoint Header 的共享客户端需要引入 `IHttpClientFactory`，收益不抵改动 |
| `A2AProtocol.AppendTask` 用 `task.Status.Message.ToString()` | 若 SDK 没重写 `ToString`，会得到类型名而不是文本 | 需要确证 SDK 行为；当前 Artifact/Part 路径已覆盖多数内容 |
| `ChatPanelViewModel` 有 5 处 `async void`（`RebuildAgent` / `OnCompleteRequest` 等） | 事件处理器语义上正确，抽查 `RebuildAgent` 内部有 try/catch | 未逐个通读，留作后续抽查项 |

## 9. 验证

- **构建**：`dotnet build src/AgentHost/AgentHost.csproj --no-restore -m:2` → 0 错误（修复 C1/C3 后）；
  `dotnet build Tests/StudioTest/Test.csproj --no-restore -m:2` → 0 错误。
- **单测** `Tests/StudioTest/AgUiProtocolTests.cs`：8 通过 / 0 失败；`DataRootMigrationTests` 12 通过（回归未破）。
- **端到端**（真实起宿主，`--urls http://127.0.0.1:5289 --data-root C:/temp/ts-host-audit --init-timeout 1`）：
  - 标准 `messages` body → `200` + `RUN_STARTED` / `TEXT_MESSAGE_START`，`threadId` 已是 `web-t-audit`（前缀正确）；
  - 老 `text` body → `200`，既有前端不破；
  - `/healthz` → `{"ok":true,"sessions":[…],"sessionCount":2}`（回环请求才带 key 列表，符合设计）；
  - 修复前同一请求是 `400 text 不能为空`（G1），修 C1 后是 `500 Could not load … Tools.Shell`（C3）。

## 10. 回退

| 改动 | 回退 |
|---|---|
| `AgUiRequest` 加 `Messages` 解析 | 删掉 `Messages` 参数与 `ResolveText`，恢复 `Text ?? ""`（标准客户端再次不可用） |
| `Error` 分支补 `TEXT_MESSAGE_END` | 删掉那一行 `WriteEventAsync(..., TextMessageEnd, ...)` |
| `FromToolTrace` 兜底序号 | 恢复 `Math.Abs(GetHashCode())` 表达式 |
| `A2AService` 流式超时包装 | 把 `SendStreamingAsync` 改回单一迭代器（超时再次被当成取消） |
| `AgentHost.csproj` 三条引用 | 删掉后**必须能单项目构建**才可再删（当前不满足） |
| `--help` 文案 | 改回原文案（不建议） |
