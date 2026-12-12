# 四种接口协议的原生适配（2026-12-07）

> 目标：OpenAI Chat Completions / OpenAI **Responses** / Gemini / Anthropic 的**原生接口**都能直接用，
> 而不是靠各家的"OpenAI 兼容层"凑合。
> 代码落点：`src/Core/Enums/AiProtocol.cs`、`src/Agent/Providers/Protocols/`。
> 测试：`Tests/StudioTest/AiProtocolTests.cs`（32 条，含本地假端点）。

## 1. 为什么必须做原生适配

改之前全仓只有一种协议：`OpenAIClient`（`OpenAI` 2.14.0）+ 自定义 `Endpoint`，
请求固定打 `<Endpoint>/chat/completions`。`AiModel.ProviderName` 是**死字段**
（只有默认值和测试夹具写过它，没有任何分发逻辑，界面也没有供应商下拉框）。

于是 Gemini / Anthropic 只能配各自的 OpenAI 兼容层，代价是：

| 兼容层的坑 | 落到产品上的表现 |
|---|---|
| Anthropic 兼容层忽略 `response_format`（官方标注"仅供测试对比"） | 权限分类器 fail-closed ⇒ **每个工具都要点一次同意**；记忆抽取静默失效 |
| 不支持 prompt cache | 成本统计恒 0，看不出"上下文有没有吃缓存" |
| 不回 thinking | 深度思考模型的推理过程全部丢失 |
| Gemini 兼容层是 beta，且 embedding 路径拼不上 | RAG 直接 404（`…/v1beta/openai/v1/embeddings`） |

## 2. 怎么配

AI 配置界面新增「**协议**」下拉（在"模型"下面），三个值：

| 协议 | 端点填什么 | 说明 |
|---|---|---|
| `OpenAI`（默认） | `https://api.openai.com/v1`、`https://api.deepseek.com/v1`、one-api/LiteLLM 的 `/v1` | 一切 OpenAI Chat Completions 兼容端点，行为与改前完全一致 |
| `OpenAIResponses` | 与 OpenAI 同一个基址（`…/v1`，自动拼 `/responses`） | 走 `/v1/responses`。**只有确认端点实现了 Responses 才选**——多数网关只做了 `/chat/completions` |
| `Gemini` | `https://generativelanguage.googleapis.com/v1beta`（填 `…/v1beta`、`…/v1beta/models`、或只填域名都能归一） | 走原生 `generateContent` / `streamGenerateContent` |
| `Anthropic` | `https://api.anthropic.com`（填 `…/v1` 或 `…/v1/messages` 也认） | 走原生 `POST /v1/messages` |

`config.json` 里长这样（老配置没有这一项 ⇒ 反序列化成 `OpenAI`，**升级不改变行为**）：

```json
"claude": {
  "Protocol": "Anthropic",
  "ApiKey": "sk-ant-...",
  "Model": "claude-sonnet-4-6",
  "Endpoint": "https://api.anthropic.com",
  "TaskType": 2
}
```

> 协议**只认显式配置**，不按端点猜：`https://api.anthropic.com/v1` 既是原生 messages 的基址，
> 也是它 OpenAI 兼容层的基址，同一个字符串两种含义，猜错只会得到 404。
> 端点看起来像原生接口但协议写着 OpenAI 时，日志里会有一条 warning 提示改协议。

## 3. 各协议做了什么

### 3.1 路径与鉴权

| | 请求 | 鉴权头 |
|---|---|---|
| OpenAI | `<endpoint>/chat/completions` | `Authorization: Bearer <key>` |
| OpenAI Responses | `<endpoint>/responses` | `Authorization: Bearer <key>` |
| Gemini | `<base>/models/{model}:generateContent`（流式 `:streamGenerateContent?alt=sse`） | `x-goog-api-key: <key>`（不把 key 放 URL，避免进日志） |
| Anthropic | `<base>/v1/messages` | `x-api-key: <key>` + `anthropic-version: 2023-06-01` |

### 3.2 消息映射的三个硬约束

写这两个适配器时踩不到这三条就是 400，而且报错在服务端、本地完全看不出原因：

1. **角色必须交替**：连续同角色消息要自己合并成一条消息的多个 block/part（两家都是）。
2. **`tool_result` 只能挂在 user 消息下**（Anthropic）；**`functionResponse` 必须带函数名**
   （Gemini 不认 callId，只认 name，所以适配器先扫历史建立 `callId → name` 映射）。
3. **`max_tokens` 必填**（Anthropic）；**`parameters` 只吃 OpenAPI 子集**（Gemini）——
   `AIFunction.JsonSchema` 里的 `$schema`、`additionalProperties`、`$defs` 会让它整轮 400。
   适配器里 `GeminiSchema.Sanitize` 按白名单重建，顺带把 `type: ["string","null"]`
   压成 `type: string` + `nullable: true`。

### 3.3 用量口径（成本统计能不能对上账）

- **Anthropic**：`input_tokens` **不含**缓存命中/写入。本仓 `TokenMeter` 的约定是
  "Input 已含缓存、缓存只另标其中命中多少"，所以适配器把
  `input_tokens + cache_read + cache_creation` 记成 Input，命中量单列
  `CachedInputTokenCount`。不补这一笔，Claude 的成本会系统性算少。
- **Gemini**：`promptTokenCount` 已含缓存，`candidatesTokenCount + thoughtsTokenCount`
  记成 Output，`cachedContentTokenCount` 单列。
- 流式用量统一用 `UsageContent` 承载（MEAI 10.x 的 `ChatResponseUpdate` 没有 `Usage` 属性，
  塞 `AdditionalProperties["Usage"]` 是查不到的）。

### 3.4 Responses 与 Chat Completions 的差异

同一家、两套线上协议，**照抄 chat 的 body 会 400**：

| | Chat Completions | Responses |
|---|---|---|
| 输入 | `messages` | `input`（消息项 + 工具项混排的数组） |
| 系统提示 | 一条 `role:"system"` 消息 | 顶层 `instructions` |
| 工具调用 | assistant 消息里的 `tool_calls` | 独立项 `{"type":"function_call","call_id","name","arguments"}` |
| 工具结果 | 一条 `role:"tool"` 消息 | 独立项 `{"type":"function_call_output","call_id","output"}` |
| 输出上限 | `max_tokens` | `max_output_tokens` |
| 工具声明 | `{"type":"function","function":{…}}` | **扁平**：`{"type":"function","name","parameters"}` |

> 为什么不直接用官方适配器（`GetResponsesClient().AsIChatClient()`）：实测它把
> `response.completed` 帧整个丢掉 ⇒ **流式拿不到 usage 和 finish_reason**（`TokenMeter` 会记 0），
> 而且这套 API 在 SDK 里标着 `OPENAI001`「仅供评估、可能被删除」，严格门禁下是编译错误。
> 自己实现能把这两件事补上，口径与另两家一致。

`store: false` 是刻意写死的：本产品是本地工具，没有"按 response_id 续聊"的需求，
存着只会把对话内容留在别人机器上。

### 3.5 流式工具调用

Anthropic 的工具参数是**逐片 JSON 文本**（`input_json_delta`），必须按 block index 累积，
等 `content_block_stop` 才发一次完整的 `FunctionCallContent` —— 半截 JSON 交给上层解析必炸。
Gemini 的 `functionCall` 本身就是完整的，逐块直发即可。

这条链路有端到端测试：`Anthropic_ToolCall_IsExecutedByFunctionInvokingClient`
（用真的 `FunctionInvokingChatClient` 驱动，断言工具被调用、第二轮请求里带
`tool_result` 且 `tool_use_id` 对得上）。

## 4. 已知差异 / 限制

| 项 | 现状 |
|---|---|
| 图片输入 | 支持：`DataContent`（base64 inline）与 `UriContent`（url / fileData）都映射了；Anthropic 的 PDF 走 `document` block |
| 思考内容回传 | **不回传**。Anthropic 的 thinking 块需要 `signature` 才能回传，我们没存签名，硬塞会 400；Gemini 只认自己的 `thoughtSignature`；Responses 的 `reasoning` 项要 `encrypted_content`。显示仍然正常（映射成 `TextReasoningContent`） |
| `temperature` | Anthropic 上限 1，超了适配器**夹住**而不是让它 400 |
| 结构化输出 | Anthropic 无 `response_format` ⇒ 仍靠提示词 + 宽松解析（本仓的分类器/记忆抽取都做了容错，`fail-closed` 只影响审批体验） |
| **embedding** | Gemini 走原生 `:batchEmbedContents`（自动请求 1024 维，个别模型不认 `outputDimensionality` 会自动去掉重试一次）；**Anthropic 没有 embedding 接口** ⇒ 必须在 AI 配置里单独填「向量端点 / 向量模型 / 向量 Key」，否则 RAG 会明确报错并禁用（不再发一个必然 404 的请求） |
| 未配置 `MaxOutputTokens` | Anthropic 兜底 4096、Gemini 兜底 8192（都是必填项）。正常路径由 `AiModelLimits` 给出真实上限 |
| 上下文窗口 | `ContextWindowTokens` 留空时按 **128k** 算（刻意不按模型名放大，判大会变成"偶发 400"）。Gemini（1M）/ Claude（200k）建议在配置里填真实窗口，否则压缩会偏早触发——只是保守，不是错误 |
| 多用户个人凭据 | 宿主模式的 `ModelCredential` 只有 `ApiKey/Endpoint/Model` 三项，**不带协议**；个人凭据指向另一家协议时会沿用共享配置的协议。需要混用时给每个用户单独建配置项 |

## 5. 验证

### 5.1 离线（假端点，默认跑）

```bat
Tests\StudioTest\bin\Debug\net10.0-windows10.0.19041.0\Test.exe -class "StudioTest.AiProtocolTests"
```

42 条，覆盖：协议解析别名、三种端点归一化表、工厂分发、Anthropic 请求形状/响应解析/
tool_result 归属/同角色合并/流式参数累积、Gemini 请求形状/`functionResponse` 名字/
流式分片/schema 净化、Responses 请求形状（`input`/`instructions`/扁平工具）/
工具项与结果项分离/流式 usage 与工具调用、`FunctionInvokingChatClient` 工具闭环、
配置往返（含老配置兜底）。

假端点用 `HttpListener` 起在随机端口，逐帧断言请求与响应，不发真实网络请求。

### 5.2 活体（真端点，默认跳过）

```bat
set TESTSTUDIO_LIVE_GEMINI_KEY=...
set TESTSTUDIO_LIVE_GEMINI_MODEL=gemini-3.1-flash-lite   （可选，默认 gemini-flash-latest）
set TESTSTUDIO_LIVE_OPENAI_KEY=...
set TESTSTUDIO_LIVE_OPENAI_ENDPOINT=https://api.openai.com/v1 （可选，网关就填网关）
set TESTSTUDIO_LIVE_OPENAI_MODEL=gpt-4o-mini             （可选）
Tests\StudioTest\bin\Debug\net10.0-windows10.0.19041.0\Test.exe -class "StudioTest.LiveAiProtocolTests"
```

2026-12-07 实测结论（Gemini `gemini-3.1-flash-lite` / Responses `u2-flash`）：

| 路径 | 结果 |
|---|---|
| Gemini 非流式 | ✅ `in=17 out=12` |
| Gemini 流式 | ✅ 文本完整 + **usage 非空**（`UsageContent` 能拿到） |
| Gemini 工具调用 | ✅ `Echo(text=hi)`，`functionCall` 正确映射成 `FunctionCallContent` |
| Gemini embedding | ✅ **1024 维**（`outputDimensionality` 生效，向量表可直接用） |
| Responses 非流式 | ✅ `1+1等于2。` `in=74 out=39` |
| Responses 流式 + 工具 | ✅ `call=Echo in=348 out=62`（正是官方适配器丢掉的那两样） |

**活体测出来一个真 bug（已修）**：真实服务端会把可选字段显式写成 `null`
（`"incomplete_details": null`、`"usage": null`、`"input_tokens_details": null`），
而 Newtonsoft 的 `token?["x"]` 在 token 是 **JValue** 时会抛
`Cannot access child value on JValue`。假端点里这些字段都是完整对象，所以离线测试发现不了。
现在统一走 `WireFormat.At/Str/Int`（非对象一律返回 null），并补了三条 `*_ToleratesExplicitNulls` 回归。

## 6. 排障

| 现象 | 先看什么 |
|---|---|
| 401 + `x-api-key` 相关 | 协议选对了但 Key 是另一家的；或端点填了兼容层地址 |
| 404 `Not Found` | 端点与协议错配（日志里有那条 warning）；Anthropic 端点写成 `…/v1/messages/messages` 之类 |
| 400 `max_tokens: required` | 协议写成 Anthropic 但配置没给输出上限（正常路径有兜底，出现说明走了别的入口） |
| 400 `Unknown name "additionalProperties"` | 自定义工具的 schema 没过 `GeminiSchema.Sanitize`（只有自造 `AITool` 才可能） |
| 404 + 协议是 `OpenAIResponses` | 端点没实现 Responses（多数网关只有 `/chat/completions`），改回 `OpenAI` |
| Responses 报 `input`/`messages` 相关 400 | 协议与端点错配：`/v1/responses` 只吃 `input` |
| 对话正常但 RAG 报"维度不符" | Gemini embedding 默认 3072 维，本仓向量表固定 1024；适配器已请求 1024，报错说明模型不认 `outputDimensionality` |
| Gemini 404 `no longer available to new users` | 具体版本号会下线（实测 `gemini-2.5-flash` 已对新用户 404）。用别名 `gemini-flash-latest` 或 `gemini-3.x-*` |
| Gemini 503 `high demand` | 模型侧临时过载，换 lite/别名或稍后重试（`ModelRetry` 会判为可重试） |
| 审批弹窗变多 | 用的是 Anthropic 的**兼容层**（协议仍是 OpenAI），`response_format` 被忽略 ⇒ 分类器 fail-closed |
