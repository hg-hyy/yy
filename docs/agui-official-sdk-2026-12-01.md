# AG-UI：迁官方 SDK + 补 SUBAGENT_* / STEP_*（2026-12-01）

> 前置：`docs/three-repo-capability-gap-2026-12-01.md`（缺口清单）。
> 关联：`docs/agui-interrupt-resume-2026-12-01.md`、`docs/agui-reasoning-context-2026-12-01.md`、
> `docs/agui-frontend-tools-2026-12-01.md`、`docs/agui-state-and-generative-ui-2026-12-01.md`。

## 1. 做了什么

两件事，顺序不能反 —— **先补缺口，再迁 SDK**：SDK 只负责"事件 → JSON"的映射，事件里有没有
`STEP_*` 取决于我们自己有没有那个数据。

| 项 | 前 | 后 |
|---|---|---|
| 事件载体 | 手拼匿名对象 + `Dictionary`（为省略 optional 键） | 官方 `AGUI.Abstractions` 的 `BaseEvent` 派生类型 |
| 序列化 | `JsonSerializer.Serialize(data)` 默认选项 | `AgUi.Serialize`（`AGUIJsonUtilities.DefaultTypeInfoResolver` + 宽松转义） |
| `SUBAGENT_*` | 有数据没发 | `SUBAGENT_FINISHED/ERROR` 接 `SubAgentTaskCompletedEvent` |
| `STEP_*` | 没有 | `STEP_STARTED/FINISHED`，一次工具执行＝一步 |
| 入参 | 手写 `AgUiRequest` + `JsonElement[]` + `TryGetProperty` | 官方 `RunAgentInput`（messages 多态 / tools / context / resume / state） |
| 前端 | 不认识 `STEP_*` / `SUBAGENT_*` | `agUiClient.ts` 补事件 + `onStep/onSubAgent/onFinish` |

`AgUi` 的方法名与签名基本没动（`AgentWebHost` 42 处调用只改了 3 处），**自定义通道
`/v1/chat` 一个字节都没变**。

## 2. 为什么值得迁（不是"少写几行"）

手拼匿名对象时，真正反复出事的是**可选字段**：

- 规范里 `toolCallId?: string`、`expiresAt?: string` 都是 optional；
- 官方客户端 `@ag-ui/client` 用 zod 校验，收到 `"toolCallId": null` 判**类型错误**，
  直接 `ZodError` 把整条流读崩（不是渲染错，是客户端崩）。
- 手拼只能靠"非空才往 `Dictionary` 里放键"绕开 —— 每加一个字段都要重新想一遍。

### 坑：SDK 的默认序列化**不会**省略 null

实测（`AGUI.Abstractions` 1.0.0）：

```csharp
// ✗ 默认选项：把可选键写成 null
JsonSerializer.Serialize(evt, new JsonSerializerOptions(JsonSerializerDefaults.Web));
// {"type":"TEXT_MESSAGE_CONTENT","subagentRunId":null,"messageId":"m1","delta":"..."}

// ✓ 必须带 SDK 的 resolver（OmitPropertiesWithoutAValue 挂在这里）
new JsonSerializerOptions {
    TypeInfoResolver = AGUIJsonUtilities.DefaultTypeInfoResolver,
    Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
};
// {"type":"TEXT_MESSAGE_CONTENT","messageId":"m1","delta":"你好"}
```

所以 `AgUi.JsonOptions` 是**唯一允许**的序列化选项；`AgUi.Serialize` 对非 `BaseEvent`
（自定义通道的匿名对象）走默认序列化，保证老通道零变化。

## 3. 迁移的代价（必须知道）

类型化之后**不能塞规范外的键**。原来 `TOOL_CALL_RESULT` 上带了 `extra:{isError}`、
`SUBAGENT_ERROR` 上带了 `code`，规范里都没有对应字段：

| 原字段 | 处理 |
|---|---|
| `TOOL_CALL_RESULT.extra.isError` | **删**。错误信息本来就在结果正文里；私有数据只能走 `CUSTOM` |
| `SUBAGENT_ERROR.code` | **删**。状态（Failed/TimedOut/Cancelled）拼进 `message` |

这正是迁 SDK 想要的效果：**规范外的字段以前能发出去，现在编译期就发不出去**。

## 4. `SUBAGENT_*` 的数据源与取舍

- 用 `SubAgentTaskCompletedEvent`（**带 `SessionId`**），按会话精确过滤后翻成
  `SUBAGENT_FINISHED`（成功）/ `SUBAGENT_ERROR`（Failed、TimedOut、Cancelled）。
- **不发 `SUBAGENT_STARTED`**：`SubAgentProgressEvent` 没有会话标识，多会话并发时会把
  别人的进度插进眼前这段对话。宁可少发，不发错（等它带上 `SessionId` 再补）。
- 订阅是**请求级**的，`finally` 里 `Dispose` —— 不摘的话每个请求都会多一个订阅者。

## 5. `STEP_*` 的语义边界

`stepName` 用**工具名**，一次工具执行＝一步。理由：我们唯一真实的多步结构就是工具调用
序列（没有独立的流程引擎事件源）。**故意不另造"阶段"概念** —— 猜出来的 `stepName`
比没有更糟；只认 `TOOL_CALL_*` 的客户端完全不受影响。

`Call` 阶段发 `STEP_STARTED`，**非 `Call` 阶段**（Result/Cancelled）发 `STEP_FINISHED`，
保证成对。

## 6. 验证（三层，都能离线复现）

```bash
# ① 映射形状 + 双通道共存（24 PASS / 0 FAIL）
./src/ChatModule/tools/verify-ag-ui/bin/Debug/*/verify-ag-ui.exe

# ② 官方 zod schema 逐条校验（26 PASS / 0 FAIL）
#    这就是 CopilotKit 客户端用的同一份 schema ⇒ "字段名错/可选键写成 null" 无需起服务即可复现
./src/ChatModule/tools/verify-ag-ui/bin/Debug/*/verify-ag-ui.exe --dump /tmp/agui-events.jsonl
cd src/ChatModule/tools/verify-agui-copilotkit && node verify-schema.mjs /tmp/agui-events.jsonl

# ③ 单测（AgUiProtocolTests 15 + AgentTransportContractTests 3）
./Tests/StudioTest/bin/Debug/*/Test.exe -class "StudioTest.AgUiProtocolTests"
```

`verify-ag-ui` 的 E 段新增三条**不变式**（比"逐条比字段"更耐用）：

1. 任何一个事件的 JSON 里都不出现 `null` 值；
2. 所有事件都是 `AGUI.Abstractions.BaseEvent`（不许再手拼匿名对象）；
3. 中文不被转义。

## 7. 坑（工程层，和 AG-UI 无关但会卡住你）

**`AGUI.Abstractions` 不会传递到"没有 PackageReference 的工程"。**
`src/ChatModule/tools/verify-ag-ui` 只有一个 `ProjectReference` 指向 `Agent`，
拿不到传递清单（清单来自 `ResolvePackageAssets`）⇒ 一编译就是
`CS0012: 类型"BaseEvent"在未引用的程序集中定义`。必须显式加 `PackageReference`，
并且**单独 restore 这个工程**（它不在 `.slnx` 里，还原整个解决方案不会带上它）。

## 8. 还没做

| 项 | 状态 | 说明 |
|---|---|---|
| 多模态输入（image/pdf part） | ✅ 已喂进模型（见 §10） | 2026-12-01 补完：翻成 `DataContent`/`UriContent`/`TextContent` 交给 `AgentService` |
| `MESSAGES_SNAPSHOT` | 不发（刻意） | 历史只有"形状"（`GET /v1/sessions/{key}/events`），没有可回放快照 |

## 9. 入参迁 `RunAgentInput`（同日）

端点从「最小 API 自动绑定 `AgUiRequest`」改成「绑定 `JsonElement` → `AgUiRequest.Parse`」。四个坑：

1. **不能让最小 API 绑官方类型**：`AGUIMessage` 是抽象基类 + 自定义 converter，默认 options 会撞
   `无法实例化抽象类型`。必须自己用 `AgUi.JsonOptions` 反序列化。
2. **`content` 单对象要宽容**：规范只允许 `string` 或 `part[]`，但真实调用方（含我们自己的历史测试）
   会发单个 `{type:"text",text:"…"}`，SDK 的 converter 直接抛
   `Content must be a string or an array of parts`。所以在 `Parse` 里先把它包成单元素数组
   —— **宽容进、严格出**。
3. **类型名撞车**：`AGUI.Abstractions` 里也有 `AgentCapabilities`，和 `A2A` 的同名类型冲突（CS0104）。
   用 `using RunAgentInput = …` 之类**别名**只引需要的类型，别整包 using。
4. **非规范字段别塞进规范模型**：`text` / `selection` 是我们自己的便利字段，从原始 JSON 单独读，
   不进 `RunAgentInput`（否则会跟着规范模型一起演进，早晚出歧义）。

顺带补了**诚实边界**：本轮消息带图片/音频时，往上下文里写一条"附带 N 个非文本内容，已忽略"。
以前是静默丢弃 —— 调用方以为模型看见了图，回答牛头不对马嘴。

前端（`src/AgentWebUi/src/services/api/agUiClient.ts`）：补 `STEP_*` / `SUBAGENT_*` 事件与
`onStep` / `onSubAgent` 回调，`RUN_FINISHED.outcome` 强类型化（`success.pendingToolCallIds` /
`interrupt.interrupts` / `cancelled`）并新增 `onFinish` —— 前端工具闭环和 resume 都要读它。
另按规范删掉 `TOOL_CALL_RESULT.extra.isError`（后端已经不发了，留着会永远 false）。

验证：`verify-ag-ui` 新增 G 段（6 条入参断言）→ 总计 **30 PASS / 0 FAIL**；
`npm run type` + `npm run build` 通过；单元测试 15 PASS。

## 10. 让 Agent 侧真的吃 `AIContent`（同日）

上一版对 AG-UI 的 `image/audio/document` part 只做了"如实告知"：往上下文里写一句"已忽略"。
调用方以为模型看见了图 —— 这和静默丢弃只差一句道歉。这一节把它变成真的输入。

### 10.1 链路

```
POST /v1/ag-ui  (messages[].content 里的非文本 part)
   │
   ├─ AgUiRequest.ExtractMedia(acceptsMedia)          ← 只看**最后一条 user** 消息
   │     └─ AgUiMediaMapper.Map(...)   source.type = data | url | file
   │           data → DataContent(bytes, mime)         （纯文本文档 → TextContent）
   │           url  → UriContent(uri, mime)            （仅 http/https）
   │           file → 不处理，写一条说明（规范：别人的句柄 MUST NOT fetch）
   │
   ├─ ChatCore：media.Contents 为空才算"text 不能为空"（纯图请求是合法的）
   │            media 的"没送进去的东西"逐条写进 BuildContextPrefix
   │
   └─ IAgentService.SendStreamingAsync(..., contents: req.Contents)
         └─ AgentService.BuildUserMessage(text, imagePaths, contents)
               → ChatMessage(User, [TextContent?, ...DataContent/UriContent])
```

### 10.2 契约变化（`Core.Interfaces.IAgentService`）

`SendAsync` / `SendStreamingAsync` 末尾各加一个 `IReadOnlyList<AIContent>? contents = null`。
**没有取代 `imagePaths`**：`imagePaths` 是"本地图片文件"的便捷形式（桌面拖图、控制台附件，
内部还要走 `ImageHelper` 读盘 + 统一转 JPEG），`contents` 是"内容已经在手上"的通用形式。
两者都拼进同一条 user 消息，顺序＝先 `imagePaths` 再 `contents`。

代价：`Core` 要引 `Microsoft.Extensions.AI.Abstractions`（只引 Abstractions，不引 Provider），
版本钉 **10.11.0** 与 `Microsoft.Agents.AI.OpenAI` 传递进来的一致 —— 钉错版本会 NU1605。

### 10.3 七个必须知道的点

1. **`AGUIContent` 是只读 union 结构体，不是 class**。写 `AGUIContent?` 拿不到 `IsText/Count`
   （`Nullable<T>` 不转发成员），而 `content is null` 会触发 union 的预览特性诊断 **CS8652**。
   "没有内容"用 `default`：此时 `IsText=false`、`Count=0`，`Map` 直接返回空结果。
2. **`DataContent` 不是"图片"**。桌面那条 `ImageHelper` 会把任何图片统一重编码成 JPEG
   （丢透明通道、二次有损）；AG-UI 走的是原始字节 + 原始 mime —— 这是两套语义，别合并。
3. **只看最后一条 user 消息**。AG-UI 客户端每轮把整段历史重发一遍，历史里的图片再转一次
   等于每轮重传同一批图（token 翻倍且都是废数据）。正文（`ResolveText`）和附件必须同源。
4. **模型能力闸门**：GLM coding 端点的 `messages[].content` 只接受 `type="text"`，
   多模态 list 直接 400（code 1210，与桌面 `IsActiveModelGlm` 同一条实测结论）。此时不送二进制，
   但**纯文本文档仍然内联**（那是文本）。解析不出模型时 **fail-open**：宁可让端点用 400 拒绝
   （调用方看得见、能换模型重试），也不要再静默丢图。
5. **`file` source 一律不处理**。provider 句柄（OpenAI file id / Gemini file URI）只有签发方能解，
   规范明写其他方 MUST NOT fetch。写一条说明，不猜、不取。
6. **URL 只放行 http/https**，且不代取文本内容。`file://` 等于让模型端点去读服务端本地文件；
   代取文本 URL 等于把"调用方给什么就请求什么"做成 SSRF 跳板。
7. **上限三道**：单条 10MB、单轮 8 个、合计 20MB；文本文档内联 6 万字（与桌面
   `AttachmentPromptBuilder.MaxInlineChars` 对齐）。超了写说明，不静默截。

### 10.4 验证

| 门禁 | 结果 |
|---|---|
| `AgUiProtocolTests` 新增 12 条（base64/data URI/URL/file 句柄/坏 base64/文本文档/视频/音频/纯图请求/历史图不重发/GLM 闸门/ContextPrefix 说明） | 27 PASS |
| `verify-ag-ui` G4 / G4b / G4c | 32 PASS / 0 FAIL |
| 整解决方案 `dotnet build TestStudio.slnx` | 0 错误 |

顺带修好 `verify-subagent` 的桩：它缺 `TruncateHistoryAfterAsync` / `CloneHistoryToAsync`
（2026-11-29 接口新增后一直没补），本来就编不过。

### 10.5 还没做

三项均已在同日补齐，见 §11：

- ~~音频的端到端验证~~ → §11.1（**结论和预期相反**：SDK 会静默丢掉非 wav/mp3 的音频）；
- ~~历史图片（跨轮"再看下那张图"）~~ → §11.2（**上一版结论有误**，历史库本来就保留媒体）；
- ~~图片失败重试~~ → §11.3（网页侧比桌面多一条"零输出"硬约束）。


## 11. 音频端到端 / 跨轮附件 / 带附件降级（同日补完 §10.5）

### 11.1 音频：真正的问题不是"组包"，是 **SDK 会静默丢掉它**

没有音频模型也能验证到"听得见"的**前一层**：把真实 `OpenAIClient` 指向假 transport，
抓它写出去的请求体（`Tests/StudioTest/AgUiMediaEndToEndTests.cs`）。实测结果：

| AG-UI 送来的 mime | 请求体里的 `messages[0].content` |
|---|---|
| `audio/wav` | `{"type":"input_audio","input_audio":{"data":"…","format":"wav"}}` ✅ |
| `audio/mpeg` | `{"type":"input_audio","input_audio":{"data":"…","format":"mp3"}}` ✅ |
| `audio/mp3` | **整项消失**（消息退化成纯文本） |
| `audio/webm` / `ogg` / `flac` | **整项消失** |

`Microsoft.Extensions.AI.OpenAI` 只映射 wav / mp3 两种；其余音频 mime 在序列化时被
**静默删除** —— 不抛异常、不打日志。而浏览器的 `MediaRecorder` 默认产出正是
`audio/webm;codecs=opus`。也就是说，上一版"透传 `audio/*`"的写法会让模型只收到
一句「这段录音说了什么」，然后开始编内容。

当时的修法（`AgUiMediaMapper`）只是"拦下并说明"：
- **别名归一**：`audio/mp3|x-mp3|mpeg3` → `audio/mpeg`；`audio/x-wav|wave` → `audio/wav`；
- **白名单之外一律拦下**（"会被静默丢弃，请转成 wav/mp3"）；
- **魔数识别**补齐 mp3（`ID3` / `0xFFEx`）、ogg（`OggS`）、webm（EBML）。

**这只是把静默丢弃换成了一句道歉** —— 网页端录的音仍然进不了模型。真正的补法见 **§12**。

### 11.2 跨轮"再看下那张图"：**上一版的判断是错的**

§10 说"历史图片不重发 ⇒ 隔一轮模型就没图了"。实际验证（抽样真实 `chat_history.db` +
单测 `HistoryStore_PreservesMediaContents`）：

- `DataContent` 落库时序列化成 `data:image/png;base64,…`，回放时反序列化**还原成
  `DataContent`**（MEAI 的 `AIContent` 带多态标注）；
- `MessageCost` 只算 `Text` + 工具回执，**不把 base64 计入字符预算** ⇒ 图片不会被
  `TrimToBudget` 裁掉；
- 所以同一会话（`stableHistoryDbKey` 固定）第二轮，模型在历史里**仍然看得到那张图**。
  这正是桌面端能"再看下那张图"的机制 —— Web 走的是同一套历史库，本来就通了。

那"只取最后一条 user 的 part"依然是对的（否则每轮重传同一批图）。缺的只是**留痕**：
文本轮次里没有新附件时，补一句口径（`BuildContextPrefix`）：

> 客户端重发的历史消息里还有 N 个附件（图片/音视频/文档），本轮没有重复投喂。
> 请只依据对话历史里真实存在的附件回答；如果历史里也看不到它们，就直说没看到，不要凭印象描述。

只在"用户这句话确实在指代附件"时加（`LooksLikeMediaReference`：`这/那/上/刚才/之前…` +
`图/截图/录音/视频/附件/文档`），"画个流程图"这类不触发 —— 每轮塞一句"没有附件"
是在稀释真正的输入。

**残余限制**：超出历史窗口（默认 60 条）、被压缩折叠、或调用方每轮换一个 `threadId`
⇒ 图是真的没了。这时模型拿到的也是"没有附件，直说没看到"，而不是编一个。

### 11.3 带附件失败 → 去掉附件重试一次（与桌面同款，多一条硬约束）

桌面 `ChatPanelViewModel` 早就有这条退路，Web 一直缺。补上时加了一条桌面不需要的约束：

| 通道 | 行为 |
|---|---|
| 非流式 `/v1/chat` | 带附件失败 → 去掉附件重发一次，响应里带 `degraded: true` |
| 流式（两条通道） | **只在"零输出"时重试**：正文/思考/工具任一帧已经发出去了就不重试 |

原因是 SSE 撤不回：桌面在同一个气泡里续写，重复了用户看得见；网页重试等于把同一段
话说两遍。实现：`AgUiMediaMapper.ShouldRetryWithoutMedia(ex, mediaCount, emittedAnyOutput, cancelled)`
（取消不重试 —— 那会把"停止"变成"再跑一轮"）。

重试前先发一条提示，别让调用方以为附件被看到过：
- AG-UI：`CUSTOM{name:"notice", value:{text}}`（标准客户端忽略未知 name，不会崩）；
- 自有通道：`event: notice`；
- 前端 `agUiClient.ts` 新增 `onNotice` 回调。

降级重试的 prompt 里会附一句系统说明（"附件未发送成功，如需分析请换多模态模型重发"）——
模型上一轮什么都没收到，用户却在问"图里是什么"，不说清楚它就会开始编。

### 11.4 门禁

| 门禁 | 结果 |
|---|---|
| `AgUiProtocolTests`（+9：mp3 归一 / webm 拒绝 / 无 mime 嗅探 / 历史计数 / 指代说明 / 误判防护 / 降级判定 ×2） | 35 PASS |
| `AgUiMediaEndToEndTests`（新：wav → `input_audio`、mpeg → `format:mp3`、webm 被 SDK 静默丢弃的反向证据、历史库保留媒体） | 4 PASS |
| `verify-ag-ui`（新增 G4d / G4d2 / G4e / G4f / G4g） | 37 PASS / 0 FAIL |
| 前端 `npm run type` + `npm run build` | 通过 |
| 整解决方案 `dotnet build TestStudio.slnx` | 0 错误 |

## 12. 音频转码：把 webm/ogg 解成模型吃得下的 wav（同日补 §11.1 的尾巴）

§11.1 只做到"拦下并说明"。这一节把它做完：**浏览器录的音现在真能进模型**。

### 12.1 为什么自己做解码，而不是调 ffmpeg

转码发生在**每条请求的热路径**上。起进程解一个 200KB 的录音，代价比整个请求的其余部分还大；
而且服务端执行外部程序要额外考虑路径注入与权限。真正要救的容器只有两种
（Ogg/Opus、WebM/Opus），都是浏览器与 WebRTC 的产物 —— 一个纯托管 Opus 解码器就够。

选 `Concentus`（纯 C#，MIT，无原生依赖，2.2.2）。**没有引入任何原生二进制**，
所以发布包里不会多出 dll/so，`dotnet build` 也不会因为 RID 配错而炸。

### 12.2 覆盖范围（以及刻意不覆盖的）

| 容器 | 处理 | 说明 |
|---|---|---|
| `audio/wav`、`audio/mpeg` | 原样透传 | SDK 自己就能映射成 `input_audio`，重编码只会掉音质 |
| `audio/webm`（Opus） | **解成 16kHz 单声道 wav** | Chromium `MediaRecorder` 的默认产物 |
| `audio/ogg`（Opus） | 同上 | Firefox 与部分移动端录音 |
| `audio/flac`、`audio/mp4`、`audio/amr` | **不转**，如实说明 | 没有解码器就不假装有；说明里写清"请转 wav/mp3" |
| 远端 URL 音频 | 只接受 wav/mp3 | 不代取远端文件转码（那等于把服务做成下载代理） |

### 12.3 六个必须踩对的点

1. **一个包可能装多帧**。浏览器的 Opus 包常是 60ms（3×20ms），而 `opus_decode` 的
   `frame_size` 是**每声道上限**。给 20ms 会静默截掉后两帧 —— 表现是"录音少了三分之一"，
   且不报错。这里固定给 5760（120ms 上限），返回值即真实样本数。
2. **立体声要下混**。Chromium 的 `MediaRecorder` 默认录双声道（`OpusHead` 里 channelCount=2）。
   原样送模型＝多一倍数据换不到任何信息，所以一律 `(L+R)/2` 成单声道。
3. **pre-skip 不能忘**。`OpusHead` 里的 pre-skip 是编码器预热样本，不去掉整段会前移 6~80ms
   （听起来像"吞了半个字"）。Opus 解码器永远出 48kHz，重采样的 3:1 比例是固定的。
4. **流式录制的 Segment/Cluster 长度未知**（EBML size 全 1）。当"到父级结尾"处理，
   于是"Cluster 里套 Cluster"也能走通 —— 否则只能解出第一个包。
5. **输出口径固定 16kHz / 单声道 / 16-bit**。Opus 32kbps 解成 48k 立体声会膨胀 24 倍
   （`input_audio` 走 base64，膨胀还要再乘 4/3）。16k 单声道既够语音识别，又落在单条 10MB 内。
6. **音轨要按 CodecID 认，不能按 TrackEntry 出现的先后**。屏幕录制是「音轨 1（Opus）+ 视频轨 2」，
   两个 TrackEntry 各带一个 TrackNumber，谁最后出现就记谁 ⇒ 整条音轨被跳过，表现为"录音是空的"，
   而且不报错。判据：`AudioTranscoderTests.AudioTrackIsPickedInsideAVideoContainer`
   （夹具 `screen-audio-plus-video.webm`，Chromium 录的 440Hz + VP8）。

上限：单条解到 **180 秒**（截断时写一条说明，不静默截）；转码后再查一次单条/合计字节上限。

### 12.4 怎么证明"模型真的听得见"

没有音频模型也能把这句话往前推一大步：**把请求体里的音频当模型解回来**。

`AgUiMediaEndToEndTests` 现在做的事：

```
真实 webm 录音（Chromium MediaRecorder 实录的 440Hz 正弦）
  → AG-UI 请求 → AgUiMediaMapper 转码 → AIContent
  → 真实 OpenAIClient（假 transport）→ 抓到请求体 JSON
  → 取出 input_audio.data → base64 解码 → 按标准 WAV 解析
  → 断言：16kHz / 单声道 / 时长≈1.2s / RMS>0.05 / **基频≈440Hz**
```

最后那条频率断言是关键：它同时钉住了"解对了包""没解串音轨""采样率没标错"。
只断言"请求体里有 input_audio"是能被一个空文件头骗过去的。

**仍然做不到的**：模型自己有没有听觉。2026-12-01 查过配置里的四个端点
（edgefn / scnet / unisound）的 `/v1/models`，**没有任何音频模型**，所以本地不做
"模型答对了什么"的断言 —— 用假响应换绿灯是自欺。

留了一道活体门禁 `AgUiAudioLiveTests`：设 `TESTSTUDIO_AUDIO_E2E=1`（或用
`TESTSTUDIO_AUDIO_E2E_ENDPOINT/_MODEL/_KEY` 临时指一个音频端点），它就会把上面那条链路
接到**真端点**上跑一次，断言"拿到了非空回答"（纯文本模型会直接 400 拒绝 `input_audio`，
所以这就是"接受了音频"的硬证据）。默认 skip，不联网、不花额度。

### 12.5 门禁

| 门禁 | 结果 |
|---|---|
| `AudioTranscoderTests`（新：webm/ogg 各解一遍、音视频混流的音轨选择、魔数优先于声明 mime、坏 EBML、非 Opus 的 Ogg、空输入、未知容器、能力声明） | 9 PASS |
| `AgUiMediaEndToEndTests`（新：webm→wav 且**基频仍是 440Hz**、ogg 同、FLAC 如实拒绝、不转码的 webm 被 SDK 丢弃的反向证据） | 6 PASS |
| `AgUiAudioLiveTests` | SKIP（无音频模型；默认不联网） |
| `AgUiProtocolTests`（webm 从"拒绝"改成"转码成 wav"） | 36 PASS |
| `verify-ag-ui`（G4d 改口径 + 新增 G4d3） | 38 PASS / 0 FAIL |
| 整解决方案 `dotnet build TestStudio.slnx` | 0 错误 |

### 12.6 还没做

- **转码失败没有降级重试**：解不出来就是解不出来，说明会进上下文（"这个附件模型没收到"）。
- **音频内容不认识**：只做格式搬运，不做降噪/静音切除/说话人分离 —— 那些属于模型侧。
- **长时间录音**：>180s 截断。若要完整转写，应该走"先转写再喂文本"的另一条链路。

## 13. 深度审计：四个真 bug + 一条实测白名单（同日）

对 agent 侧（重点是上一节新写的媒体链路）做了一轮逐行审计，跑了 `*Agent*` / `*AgUi*` /
`*Tool*` / `*SubAgent*` 共 700+ 条用例。**修的都是"静默"类问题** —— 它们不报错，
只是让模型少看见东西，所以最容易被当成"模型不行"。

### 13.1 ★★★ SDK 的类型白名单（实测，不是猜的）

把真实 `OpenAIClient` 指向假 transport，逐条看写出去的请求体：

| 投喂内容 | 请求体里的结果 |
|---|---|
| `DataContent(image/png)` | `{"type":"image_url","image_url":{"url":"data:image/png;base64,…"}}` |
| `DataContent(audio/wav \| audio/mpeg)` | `{"type":"input_audio",…}` |
| `DataContent(application/pdf)` | `{"type":"file","file":{"filename":"<guid>.pdf","file_data":"data:application/pdf;base64,…"}}` |
| `DataContent(docx / xlsx / text/csv / text/plain / application/octet-stream)` | **整项消失**（`content` 退化成纯字符串，不抛异常） |
| `UriContent(image/png)` | `{"type":"image_url","image_url":{"url":"https://…"}}` |
| `UriContent(audio/wav)` | **整项消失** |
| `UriContent(application/pdf)` | **整项消失** |

结论：`AgUiMediaMapper` 的"不静默丢弃"不变量原来只对**我们自己的分支**成立，
对 SDK 不成立。修法是加两道闸门：`IsDeliverableInline`（内联字节白名单）
与"URL 只放行 `image/*`"。这五个用例现在钉在 `AgUiMediaEndToEndTests`（含正向与反向）。

### 13.2 webm 未知长度 Cluster 被深度上限截断

`MediaRecorder` 分片录制 / WebRTC 落地时 `Segment`/`Cluster` 的长度是"未知"（size 全 1）。
旧实现按"到父级结尾"递归 —— 于是 Cluster(n+1) 变成 Cluster(n) 的**子节点**，深度随
Cluster 数线性增长，第 9 个之后直接 `return`：**60 秒录音只解出前 7 秒，还返回 true**。
改成未知长度容器**在同一层继续遍历**（`pos = payloadStart; continue;`）：不加深递归、
不会因为上千个 Cluster 压爆调用栈。

回归用例 `WebmStreamingContainerTests`（用真实夹具重组成 20 个未知长度 Cluster）：
修复前 3.6 秒的音频只解出 **1.26 秒**，修复后 3.6 秒。

### 13.3 合计字节上限对"转码后"失效

20MB 的合计上限原来在**转码前**检查、转码后只补差额不复查。4 段 170 秒录音上传只有
2.9MB（"很轻"），转成 16k PCM 后 21.8MB —— 全部放行。现在预算只在**最终字节**上占
（`TryReserve`），且没进消息的那一份不记账。回归用例
`Budget_CountsTranscodedBytesNotTheUploadedOnes`（修复前 4 份全过，修复后第 4 份被拒）。

### 13.4 删会话只清了半张表

`DELETE /v1/sessions/{key}` 清了 `contexts` / `sessionUsers` / 用量 / 笔记，但漏了
`brokers`（带 sink 与待审批 TCS 的审批 Broker）、`lastStates`、`pendingFrontendTools`、
`injectedFrontendResults`。会话 key 可复用 —— 残留 Broker 会把**新会话**的审批挂到旧对象上
（旧 sink 指向一条死 channel），表现是"审批弹窗不出来、直接超时拒绝"。

### 13.5 一条随机失败的用例（不是产品 bug，但同样是 bug）

`AgentApprovalChannelTests.RequestAsync_QueuedRequest_IsReleasedAsDeniedOnCancellation`
用 `Task.Delay(20)` 抢闸门 + `CancellationTokenSource(70)` 超时驱动，整批并发跑时随机
失败：定时器回调可能晚于闸门释放，于是排队方**合法地**拿到闸门。改成三个显式信号
（first 自报"已持有闸门" / 同步 `Cancel()` / 测试放行 first），连跑三轮 301 条全绿。

### 13.6 门禁

| 门禁 | 结果 |
|---|---|
| `*Agent*`（301 条，含审批通道 / 上下文预算 / 运行结局 / 深层审计 7 批） | 3 轮全 PASS |
| `*AgUi*` + `*SubAgent*` + `*Tool*`（424 条） | PASS（1 SKIP：音频活体） |
| `verify-ag-ui`（新增 G4h / G4h2 / G4i / G4i2 / G4j） | 43 PASS / 0 FAIL |
| `dotnet build src/Agent` | 0 错误 0 警告（顺手修掉 CS8764：`FrontendToolFunction.Description` 可空标注） |

## 14. 音频三条口径收口：解不出来写说明 / 不处理内容级 / 180 秒截断（2026-12-02）

上一轮把"webm/ogg 解成 wav"打通了，但音频这条链还有三处口径没落地：失败时只有一句
"已忽略"（模型照样会编）、上限只挂在解码器上（原生 wav/mp3 完全不裁）、内容级处理没有
明确边界（容易被下一个人顺手加上）。这一节把三条都钉死。

### 14.1 解不出来：写进上下文，不重试

`AudioTranscoder` 的失败从不抛异常，只返回 `error`。`AgUiMediaMapper` 把它写进
`Result.Notes`，再由 `BuildContextPrefix` 拼到本轮输入里（前缀是
"本轮消息附带的部分内容没有送进模型（如实告知，不要假装看过）"）。

说明现在带**模型该怎么做**：

> 音频（audio/webm）没能交给模型：WebM 里没有 Opus 音轨（只有视频或别的编码）。
> 请如实告诉用户这段音频听不到（不要按时长、文件名或上下文猜内容），
> 并建议改用 wav / mp3，或直接把内容写成文字发过来

**不重试**是刻意的：同一段字节重发一次，解码结果不会变，只是多花一次模型调用。
重试判据 `ShouldRetryWithoutMedia` 看的是 `Contents.Count`（**真的送出去了几个**），
不是 `PartCount`（客户端发了几个）—— 音频在 mapper 里被丢掉时这个数是 0，自然不触发。

### 14.2 内容级处理：不做，且写明为什么不

降噪 / 静音切除 / 说话人分离**一律不做**，因为它们是识别模型的前端能力：
VAD 与降噪就在 ASR 那一侧，而且用的是我们拿不到的上下文（整段声学环境、模型自己的
置信度）。在 16k 单声道上再套一道能量门限或盒式滤波，等于用最差的一版覆盖模型的现成
实现，还会把气声、停顿、轻声说话切掉 —— 那是降低可识别性。

这条写进了 `AudioTranscoder` 的类注释（"★ 刻意不做的事"）与 `AgUiMediaMapper` 的类注释，
避免下一个人把它当"漏做的需求"补上。

### 14.3 180 秒：从"解码器的属性"变成"管线的属性"

上一轮的上限只在 `TryToWav`（Opus 解码）里，原生 wav/mp3 是**原样透传**：

| 输入 | 旧行为 | 新行为 |
|---|---|---|
| 20 分钟 mp3（1.9MB） | 整条进模型 | 按帧边界裁到 180 秒（1.4MB）+ 说明 |
| 6 分钟 16k wav（11MB） | 先撞 10MB 单条上限，**整条丢掉** | 裁到 180 秒（5.76MB）后正常投喂 |
| 正好 180 秒的 webm | 被标成"超过 3 分钟"（假截断） | 不标 |

三个改动：

1. `AudioTranscoder.TryLimitDuration(bytes, mime, out limited, out totalSeconds)`：
   wav 按 `byteRate × 180` 切在采样边界（重写 RIFF/data 长度）；mp3 逐帧累加时长、
   切在**帧边界**（切在帧中间解码器会吐噪音）。裁不了（ID3 之后不是认得的 Layer III 帧、
   RF64、坏头）就**原样放行** —— 这一层的职责是"能裁就裁"，不是"裁不了就拒绝"。
2. `MapInline` 的检查顺序：单条上限对非音频照旧前置；音频改成"裁剪/转码之后再判最终字节"。
   否则 11MB 的 wav 根本走不到裁剪那一步。
3. `MonoOpusSink`：**"解满了"不等于"被截断了"**。只在"还有包没解"时才置 `Truncated`，
   否则正好 180 秒的录音会被说成"超过 3 分钟、后面没送"。

说明里同时给总时长（扫得完时）："音频超过 3 分钟（共约 6.7 分钟），只把前 3 分钟送进了
模型，后面的内容没有送进去"。

### 14.4 顺带：`kind=audio` 的 `video/webm` 不再被判成视频

屏幕录制（`MediaRecorder` 同时录屏与麦克风）产物是 video/webm，客户端可能把它当
`audio` part 发过来。旧实现按 mime 判族 ⇒ "当前链路不支持视频输入，已忽略"，
明明有声音却说听不了。现在 `kind=audio` 优先走音频解码（音轨能单独解出来，视频帧本来
就被跳过）。

### 14.5 门禁

| 门禁 | 结果 |
|---|---|
| `AudioTranscoderTests`（9 → 16 条：wav/mp3 裁剪、帧边界、正好 180 秒、坏文件） | PASS |
| `AgUiMediaEndToEndTests`（14 → 19 条：失败说明/不重试、长 wav 裁剪、超限救援、长 mp3、录屏音轨） | PASS |
| `WebmStreamingContainerTests` | PASS |
| `verify-ag-ui`（新增 G4k / G4l） | 45 PASS / 0 FAIL |
| 反证 | 临时回退三处（上限前置、不裁原生、video 判族）⇒ 8 条新用例全红；恢复后全绿 |
