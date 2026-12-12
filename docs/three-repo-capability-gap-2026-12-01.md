# 三仓对照：A2A / AG-UI / CopilotKit 未实现能力清单

- 日期：2026-12-01
- 参考源（本机克隆）：`C:\Users\Administrator\Desktop\A2A`（官方规范仓）、`...\ag-ui`（规范 + 多语言 SDK）、`...\CopilotKit`（消费方实现）
- 对照对象：`src/Agent/Web/AgentWebHost.cs`、`src/Agent/Web/AgUiEvents.cs`、`src/Agent/Services/A2A*`、`src/AgentWebUi`
- 目的：回答「我们对外宣称支持的两个协议，按规范还差哪些」，并区分**遗漏**与**刻意不做**

## 0. 一句话结论

| 面 | 我们的位置 | 最大缺口 |
|---|---|---|
| AG-UI | **服务端**（发事件） | ~~缺 `interrupt/resume`、`tools`/`context`、`REASONING_*`/`STEP_*`/`SUBAGENT_*`~~ → 2026-12-01 全部补齐，事件层已迁官方 SDK |
| A2A | **仅客户端**（调别人） | **完全没有服务端**：别人无法把 TestStudio 当 A2A Agent 编排；客户端也没用 task 生命周期 |
| CopilotKit | 参考实现（我们不直接用它） | 它代表集成方的期望：`useInterrupt` / `useCoAgent` / `useCopilotAction` 三件套对应的协议能力我们都没有 |

## 1. AG-UI：规范 37 种事件，我们发 11 种

规范事件全集（`ag-ui/spec/1.0/schema.json`）：

```
RUN_STARTED RUN_FINISHED RUN_ERROR
TEXT_MESSAGE_START TEXT_MESSAGE_CONTENT TEXT_MESSAGE_END TEXT_MESSAGE_CHUNK
TOOL_CALL_START TOOL_CALL_ARGS TOOL_CALL_END TOOL_CALL_RESULT TOOL_CALL_CHUNK
REASONING_START REASONING_MESSAGE_START REASONING_MESSAGE_CONTENT REASONING_MESSAGE_END
REASONING_END REASONING_ENCRYPTED_VALUE
THINKING_START THINKING_TEXT_MESSAGE_START THINKING_TEXT_MESSAGE_CONTENT
THINKING_TEXT_MESSAGE_END THINKING_END
STEP_STARTED STEP_FINISHED
STATE_SNAPSHOT STATE_DELTA
MESSAGES_SNAPSHOT
ACTIVITY_SNAPSHOT ACTIVITY_DELTA
SUBAGENT_STARTED SUBAGENT_FINISHED SUBAGENT_ERROR
CUSTOM FUTURE_EVENT UNAVAILABLE
```

我们已实现：`RUN_STARTED/FINISHED/ERROR`、`TEXT_MESSAGE_START/CONTENT/END`、`TOOL_CALL_START/ARGS/END/RESULT`、`CUSTOM`。

### 1.1 遗漏（按"集成方会不会被卡住"排序）

| 缺口 | 规范要求 | 现状 | 后果 |
|---|---|---|---|
| **interrupt / resume** | 请求体带 `resume: [{interruptId,status,payload}]`；`RUN_FINISHED` 的 outcome 可以是 `{type:"interrupt", interrupts:[…]}`；`Interrupt` 含 `id/reason/message/toolCallId/responseSchema/expiresAt` | 审批走自定义 `CUSTOM approval_required` + `POST /v1/approvals/{id}` | 标准客户端（CopilotKit 的 `useInterrupt`/`useHumanInTheLoop`）拿不到标准形状的中断，必须为 TestStudio 写适配层；反过来我们的「方案审核 / 工具审批」也进不了别人的通用 HITL 面板 |
| **tools（调用方提供工具）** | `RunAgentInput.tools[]` —— 客户端把函数交给 agent 调 | 只收 `text`/`messages`，`tools` 被忽略 | 前端无法把"打开某面板 / 刷新用例树"这类本地动作交给 agent，只能等 agent 调服务端工具 |
| **context（调用方上下文条目）** | `RunAgentInput.context[]` | 忽略 | 调用方无法在请求里附带"当前选中的用例 / 页面状态"，只能靠 `selection` 这一条私有通道 |
| **state（共享状态）** | `STATE_SNAPSHOT` / `STATE_DELTA` + 请求体 `state` | 刻意不发（`AgUiEvents` 注释已声明理由） | 目前**合理**：我们前后端没有"共享可变状态"概念，硬造等于假承诺。但一旦做"面板联动"就必须补 |
| **多模态输入** | `MultimodalInputCapabilities`：image/audio/video/pdf/file；`messages[].content` 支持 file/image part | ✅ 2026-12-01 已投喂模型：`data`→`DataContent`、`url`→`UriContent`、纯文本文档→`TextContent`；**音频本机转码**（webm/ogg 的 Opus 解成 16kHz 单声道 wav，纯托管 Concentus，无外部二进制），wav/mp3 原样透传，flac/aac 如实拒绝；视频与 provider 句柄不处理并逐条说明；带附件失败自动降级重试一次 | 网页端贴图/录音现在真能进模型（`AgUiMediaMapper` + `AudioTranscoder`）。跨轮"再看下那张图"靠服务端会话历史（`data:` URI 落库回放），超出历史窗口时会明说"没有"而不是编。仍缺：音频模型端到端（配置里四个端点都没有音频模型，活体门禁 `AgUiAudioLiveTests` 默认 skip） |
| **TEXT_MESSAGE_CHUNK / TOOL_CALL_CHUNK** | 便捷形态：一条事件同时含 start+delta+end | 未发 | 不影响兼容（它们与 START/CONTENT/END 等价），只是流量更大 |

### 1.2 能力已有、只是没接到 AG-UI（低成本高收益）

| 能力 | 我们内部有没有 | 现在对外怎么样 |
|---|---|---|
| **推理过程**（reasoning） | 有。Agent 侧有 reasoning 输出（`EmptyReply` 判据里就是靠 `reasoning>0` 区分） | AG-UI 与 `/v1/chat` **都不发**；Web 前端也没有渲染位。等于"模型想过什么，网页上完全看不到" |
| **子 Agent**（subagent） | 有。`SubAgentHost` + `subagent-tasks.json` + WPF 面板 | 无 `SUBAGENT_STARTED/FINISHED/ERROR`，网页端只是"卡很久" |
| **多步工作流**（step） | 有 `GenerationWorkflow` + checkpoint | 无 `STEP_STARTED/FINISHED` |
| **工具参数原文** | 有（本地会话日志） | `TOOL_CALL_ARGS` 只发脱敏摘要（**刻意**，参数不上行是硬规则）；文档已写明 |

### 1.3 判定为"刻意不实现"（不要当 bug 修）

- `MESSAGES_SNAPSHOT`：历史走 `GET /v1/sessions/{key}/events`，重复一份快照会产生两套真源。
- `STATE_*`：没有共享状态模型（见上）。
- `ACTIVITY_*`：我们的"活动"就是工具调用，已用 `TOOL_CALL_*` 表达。
- `FUTURE_EVENT` / `UNAVAILABLE`：`UNAVAILABLE` 用于"客户端请求了服务端不支持的能力"，我们目前直接 400/忽略；要做严格合规才需要。

## 2. A2A：规范 11 个 RPC，我们 0 个服务端方法

规范 `specification/a2a.proto` 的 `service A2AService`：

```
SendMessage / SendStreamingMessage
GetTask / ListTasks / CancelTask / SubscribeToTask
CreateTaskPushNotificationConfig / GetTaskPushNotificationConfig
ListTaskPushNotificationConfigs / DeleteTaskPushNotificationConfig
GetExtendedAgentCard
```

### 2.1 最大的缺口：我们只有客户端

全仓搜索 `.well-known/agent-card.json` 只出现在 **客户端解析**（`A2AProtocol.CardUrl` / 错误提示）里；`AgentWebHost` 没有任何 A2A 端点。意味着：

- ✅ 我们能调别人的 A2A Agent（模型通过 `a2a_*` 工具转交子任务）
- ❌ 别人（Copilot / 其它编排器 / 客户自建 agent）**无法**把 TestStudio 当 Agent 调
- ❌ 也就没有 `AgentCard` 可发布（我们的能力：跑用例、部署、扫描、查知识库，恰恰是别人最想编排的）

最小可用服务端需要的集合（按价值）：
1. `GET /.well-known/agent-card.json` —— 能力声明（skills 映射到我们的工具组）
2. `message/send` + `message/stream` —— 一轮任务，复用现有 `/v1/chat` 的会话隔离/审批/配额
3. `tasks/get` + `tasks/cancel` —— 跑用例动辄几分钟，没有这两个就是"发出去就失联"
4. 鉴权：卡片 `securitySchemes` 声明 Bearer，复用现有 `--token` / `--identity`

### 2.2 客户端也没用全（我们已经在调的这条路）

| 缺口 | 现状 | 影响 |
|---|---|---|
| `GetTask` / `ListTasks` | 只 `SendMessage`/`SendStreamingMessage`，拿最终结果 | 远端长时间任务无法查询进度；超时（10 分钟）后只能整轮重来 |
| `CancelTask` | 无 | 用户在 UI 上点"停止"，远端 agent 还在跑（我们本地取消只断流） |
| `SubscribeToTask` | 有 `SendStreamingAsync` 但没有"断线后重新订阅同一个 task" | 断流 = 丢结果 |
| Push notification config | `ToCardInfo` 只把 `pushNotifications` 当**能力展示**给模型看 | 长任务无法异步通知（对"跑一夜回归"场景是硬伤） |
| `gRPC` 绑定 | `BuildClientOptions` 只认 `http+json` / `jsonrpc` | 只支持 gRPC 的远端连不上（少数） |
| `GetExtendedAgentCard` | 无 | 需要鉴权才可见的扩展能力拿不到 |

## 3. CopilotKit：它代表"集成方期望"，不是我们要实现的协议

`packages/` 里与我们直接相关的 hooks（按调用次数）：

| CopilotKit 能力 | 依赖的协议能力 | 我们的现状 |
|---|---|---|
| `useCopilotAction` / `useCopilotReadable`（215/46 次） | AG-UI `tools` + `context` | 都不支持 ⇒ 前端无法把本地动作/状态交给 agent |
| `useHumanInTheLoop` / `useInterrupt`（113/97 次） | AG-UI `interrupt` + `resume` | 无 ⇒ 通用 HITL 面板接不上我们的审批 |
| `useCoAgent` / `useCoAgentStateRender`（31/23 次） | AG-UI `STATE_SNAPSHOT/DELTA` | 无（且我们暂无共享状态模型） |
| `useSuggestions`（59 次） | 无协议依赖，靠 agent 额外产出 | 无"跟进建议"能力 |
| `mcp-apps-renderer` / `a2ui-renderer` | MCP Apps / A2UI（生成式 UI） | 我们有自己的一套卡片/画布，不是这两个协议 |
| `channels-slack` / `teams` / `discord` / `whatsapp` | 与 A2A/AG-UI 无关的多渠道接入 | 无 |

结论：**如果目标是"让 CopilotKit 类前端直接接我们的服务端"**，最小闭环是 AG-UI 的 `tools` + `context` + `interrupt/resume` 三件事；`STATE_*` 可以后置。

## 4. 建议优先级（按"集成方能不能用"而不是按工作量）

| 优先 | 项 | 理由 |
|---|---|---|
| P0 | **A2A 服务端最小集**（agent-card + message/send + message/stream + tasks/get + tasks/cancel） | 从"只能调别人"变成"能被编排"，这是产品对外集成唯一缺的一环；实现可大量复用 `/v1/chat` 的会话/审批/配额 |
| P0 | AG-UI `interrupt` + `resume` | 标准 HITL。不做则任何标准前端都要为审批写适配层；且我们的审批/方案审核在别人面板里不可见 |
| P1 | AG-UI `tools` + `context` | 前端能力注入；`context` 还能替掉现在的私有 `selection` 通道 |
| P1 | `REASONING_*` + `SUBAGENT_*` + `STEP_*`（我们已有数据） | 纯收益：网页端"干等"变成"看得见在干什么"，与 2026-11-29 工具轨迹旁路同一思路 |
| P2 | A2A 客户端 task 生命周期（GetTask/Cancel/Subscribe/PushConfig） | 长任务体验；对"跑全量回归"是实质需求 |
| ~~P2~~ | ~~多模态输入（image/pdf part）~~ | ✅ 2026-12-01 完成（`docs/agui-official-sdk-2026-12-01.md` §10） |
| P3 | `STATE_*` + `MESSAGES_SNAPSHOT` | 需要先有"共享状态"与"单一真源"的产品决定 |
| P3 | gRPC 绑定 / 生成式 UI（A2UI/MCP Apps） | 场景少；生成式 UI 与我们卡片体系是替换关系，不是叠加 |

## 5. 核对方法（可复现）

```bash
# AG-UI 事件全集
cd <ag-ui>/spec/1.0 && python -c "import json;s=json.load(open('schema.json'));print(len(s['\$defs']))"
grep -rhoE '"[A-Z][A-Z_]{5,}"' . | sort -u          # 37 个

# 我们发了哪些
grep -oE 'public const string [A-Za-z]+ = "[A-Z_]+"' src/Agent/Web/AgUiEvents.cs
grep -c 'AgUiEventType\.' src/Agent/Web/AgentWebHost.cs

# A2A 服务端方法
cd <A2A> && grep -n '^  rpc ' specification/a2a.proto      # 11 个
grep -rn 'well-known/agent-card' --include=*.cs src/        # 只有客户端解析
```

---

## 进度（2026-12-01 当天回填）

| 项 | 状态 | 文档 |
|---|---|---|
| P0-1 A2A 服务端最小集（card + send + stream + get + cancel） | ✅ 已落地并验证；额外修了方法名与卡片字段两处互通缺陷 | `docs/a2a-server-2026-12-01.md` |
| P0-2 AG-UI interrupt / resume（真挂起 + resume 续跑） | ✅ 已落地并验证 | `docs/agui-interrupt-resume-2026-12-01.md` |
| P1-3 AG-UI `context[]` + `REASONING_*` | ✅ 已落地 | `docs/agui-reasoning-context-2026-12-01.md` |
| P1-3 AG-UI `tools[]`（前端工具闭环） | ✅ 登记 → 客户端执行 → 结果注入本轮输入 | `docs/agui-frontend-tools-2026-12-01.md` |
| P2-4 A2A 客户端 task 生命周期 | ✅ get / cancel / resubscribe / push config + taskId 追踪 | `docs/a2a-client-task-lifecycle-2026-12-01.md` |
| P1 `SUBAGENT_*` / `STEP_*` | ✅ 已落地（`SUBAGENT_FINISHED/ERROR` 接 `SubAgentTaskCompletedEvent`；`STEP_*` 一次性工具执行＝一步） | `docs/agui-official-sdk-2026-12-01.md` |
| P1 AG-UI 迁官方 SDK | ✅ 类型化事件（`AGUI.Abstractions`）+ SDK 序列化；官方 zod schema 26/26 通过 | 同上 |
| P3 `STATE_*` | ✅ 共享状态＝会话选择；快照 + RFC 6902 增量 | `docs/agui-state-and-generative-ui-2026-12-01.md` |
| P3 生成式 UI | ✅ 声明式卡片（5 种形态）+ 前端渲染，无渲染位退回文本 | 同上 |
| P3 gRPC 传输 | ✅ 自编译去注解 proto + Grpc.AspNetCore，`--grpc-url` 独立端口 | `docs/a2a-grpc-binding-2026-12-01.md` |
| 服务端 `tasks/resubscribe` | ✅ 事件缓冲（4096，裁过先给整量快照），两个绑定共用 | `docs/a2a-resubscribe-and-push-2026-12-01.md` |
| 服务端 pushNotificationConfig | ✅ 四个方法 + 内联配置 + 真的投递（尽力而为） | 同上 |
| gRPC 令牌鉴权 | ✅ 拦截器，口径与 HTTP 一致（个人身份表优先于共享口令） | 同上 |
| 前端消费新事件 | ✅ `agUiClient.ts` 补 `STEP_*`/`SUBAGENT_*` + `onFinish(pendingToolCallIds)`，type/build 通过 | 同上 §9 |
| AG-UI 入参迁 `RunAgentInput` | ✅ 端点 `JsonElement` + `AgUiRequest.Parse` | `docs/agui-official-sdk-2026-12-01.md` §9 |
| AG-UI 多模态 part 投喂 | ✅ `IAgentService` 加 `contents: AIContent[]`；`data/url/文本文档` 进模型，`视频/provider 句柄/模型不吃非文本` 逐条说明 | 同上 §10 |
| 音频格式归一 | ✅ 只放行 wav/mp3（`audio/mp3`→`audio/mpeg`）；少数别名归一到这两族 | 同上 §11.1 |
| 音频转码（webm/ogg → wav） | ✅ `AudioTranscoder` + `OpusContainers`：纯托管 Opus 解码，16kHz 单声道，180s 截断上限；端到端验到「请求体里的音频解回来还是 440Hz」 | 同上 §12 |
| 音频活体门禁 | ✅ `AgUiAudioLiveTests`：`TESTSTUDIO_AUDIO_E2E=1` 时真调音频端点，否则 skip 并说明原因 | 同上 §12.4 |
| 跨轮「再看下那张图」 | ✅ 历史库保留媒体（`data:` URI 往返，单测钉死）；文本轮次指代附件时补口径「历史里有就依据历史，没有就直说，别凭印象」 | 同上 §11.2 |
| 带附件失败降级 | ✅ 非流式 `degraded:true`；流式**仅零输出**时重试（SSE 撤不回），发 `notice` 事件告知 | 同上 §11.3 |
