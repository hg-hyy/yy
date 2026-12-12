# AG-UI 前端工具（tools[]）：登记 → 客户端执行 → 结果注入（闭环）

- 日期：2026-12-01
- 来源：`docs/three-repo-capability-gap-2026-12-01.md` P1-3 的 `tools[]`
- 产物：`src/Agent/Web/FrontendToolFunction.cs`、`AgUiRequest.ParseTools / ParseToolResults / BuildToolResultBlock`、`AgentFactory` 的 `extraTools`、`ChatCore` 接线

## 1. 闭环流程

```
① 请求：tools:[{name, description, parameters(JSON Schema)}]
② 模型调用 → 服务端发 TOOL_CALL_START(toolCallId=call-xxx) / TOOL_CALL_ARGS
③ 服务端**不执行** → RUN_FINISHED{outcome:{type:"success", pendingToolCallIds:["call-xxx"]}}
④ 客户端执行 → 下一轮 messages[] 里带 {role:"tool", toolCallId:"call-xxx", content:"…"}
⑤ 服务端把结果拼成带边界的块，注入本轮输入 → 模型终于看到真实结果
```

第 ③ 步是规范原文："A completed run may still have left frontend tool calls for the application to answer; pendingToolCallIds names them."

**`pendingToolCallIds` 必须是 `TOOL_CALL_START` 里那个 id**（Provider 的 `callId`）。第一版报的是内部合成的 `ft-show_toast-XXXXXXXX`，而客户端只认 `TOOL_CALL_START.toolCallId` ⇒ 标准客户端回传时永远对不上。现在从工具轨迹的 Call 阶段取 `trace.CallId`（仅限前端工具名），合成 id 只作兜底。

## 2. 实现要点

### 2.1 注册：`FrontendToolFunction : AIFunction`

- `JsonSchema` 直接透传客户端给的 `parameters`；
- `InvokeCoreAsync` 只登记 + 回一条提示给模型：
  `[前端工具 show_toast 已登记（参数：text）。该工具由客户端执行，本轮拿不到结果。请直接告诉用户「已请求执行 show_toast」并结束本次回答，不要重复调用同一工具。]`
  没有这条提示，模型会当工具失败并反复重试（客户端会收到一堆重复调用）。
- 参数**只回显键名不回显值**（可能含用户输入，没必要再进上下文存一遍）。

### 2.2 装配：`CreateChatAgent(..., extraTools)`

```csharp
Tools = extraTools is null ? [.. tools] : [.. tools, .. extraTools.OfType<AITool>()],
```

接口在 Core 里、Core 不引用 MEAI ⇒ 参数类型 `IEnumerable<object>?`，实现侧 `OfType<AITool>()` 收窄。

### 2.3 回传结果的解析（`ParseToolResults`）

规范字段：`{id, role:"tool", content, toolCallId, error?}`；`content` 支持字符串 / parts 数组 / 单个 `{text}`。同时容忍 OpenAI 原生写法 `tool_call_id`。

**难点不是解析，是"只取这一轮新增的"**：AG-UI 客户端通常每轮把整段历史重发，里面躺着前几轮的工具结果，全注入等于反复塞同一批数据。两级策略：

1. **首选**：服务端上一轮登记过、还没消费的 `pendingToolCallIds` 精确匹配 + 消费（`ConsumePendingFrontendTool`）；
2. **兜底**（服务端重启过 / 客户端自造 id）：取"最后一条 `assistant` 之后"的 tool 消息，最多 5 条。

再加一道幂等（`MarkFrontendResultInjected`）：同一个 `toolCallId` 全局只注入一次，窗口 256 条。这一层专门兜住兜底路径 —— 否则上一轮的历史结果会被反复注入。

### 2.4 注入形态：带边界的 user 文本，不是 `ChatRole.Tool`

```
【客户端工具执行结果（上一轮由前端执行，属于工具输出，不是用户发言）】
- call-xxx → {"ok":true,"shown":"CODE-9090","elapsedMs":77}
【结果结束】
以上是真实执行结果；此前关于「已登记、稍后由客户端执行」的说明以此为准，不要重复请求执行同一个工具。
```

**为什么不注入成真正的 `ChatRole.Tool`**：

- MEAI 的 `FunctionInvokingChatClient` 已经在库里替这条调用写好了结果消息（就是我们回的那句"由客户端执行"），并配上 Provider 生成的 CallId。再插一条同 CallId 的 tool 消息＝**重复结果**，OpenAI 兼容端点直接 400；
- 拿不到 Provider 的 CallId，也没法自己拼一对 `assistant(tool_calls) + tool`。

所以把真实结果作为**带明确边界的输入**交给模型，并声明"以此为准"。语义正确、协议安全。

单条结果截断在上限内、总量 12000 字符封顶（工具输出常是整页 DOM/日志）；超了写「其余结果因长度超限已省略」。

### 2.5 只有结果、没有新文本

合法的续跑请求（客户端执行完就回传，用户还没输入）。三处配合：

- 400 校验放行：`text 为空 && 无 resume && 无 tool 结果` 才拒绝；
- 注入时补一句 `（客户端已执行完上面列出的工具调用，请基于结果继续。）`；
- 若结果全被去重（已注入过）且仍无文本 ⇒ 400「回传的工具结果都已处理过，没有新的用户输入」。

## 3. 验证（真机，`127.0.0.1:5307`）

| # | 场景 | 结果 |
|---|---|---|
| ① | 带 `tools[]` 调用 | `TOOL_CALL_START.toolCallId = call-dbcea23d…`，`pendingToolCallIds` 同一个 id |
| ② | 回传 `role:"tool"` + 新问题 | 正文「CODE-9090 / 77 毫秒」—— 数据只存在于 tool 消息里，证明真的注入到了 |
| ③ | 重发同一份历史 + 新问题 | 日志只出现 1 次「已注入」，未重复 |
| ④ | 只回传结果、无新文本 | 200，正文「show_toast 已执行成功…ONLY-TOOL」 |
| ⑤ | 重发已处理结果、无新文本 | 400，错误信息说明原因 |

单测：`Tests/StudioTest/AgUiProtocolTests.cs` 新增 7 例（解析、parts、error、pending 优先、历史回退、块文案、无 tool 消息），**15/15 通过**。

## 4. 还没做

| 项 | 说明 |
|---|---|
| 工具集变更 | Agent 实例按会话 key 缓存，同一会话**第一次**请求带的 tools 决定之后能调什么；换工具集不生效 |
| `TOOL_CALL_END` | 只发 START/ARGS（工具由客户端执行，END 语义可补） |
| 真挂起 | 见 §2.4 —— 要工具级 checkpoint，`FunctionInvokingChatClient` 内部执行模型挡着 |
| 前端渲染 | `AgentWebUi` 还没消费 `pendingToolCallIds` 去真正执行工具并回传 |
