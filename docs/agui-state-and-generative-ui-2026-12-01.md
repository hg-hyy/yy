# AG-UI 共享状态（STATE_*）与生成式 UI（ui.card）

- 日期：2026-12-01
- 来源：`docs/three-repo-capability-gap-2026-12-01.md` P3（`STATE_*` / 生成式 UI）
- 产物：`AgentStreamFrame`（`StateDelta` / `UiCard` 帧）、`AgUiEvents`（`StateSnapshot`/`StateDelta`/`UiCardEvent`）、`AgentWebHost`（状态快照/增量、卡片作用域）、`Core/Models/UiCard.cs`、`BuiltinTools.RenderUiCard`、前端 `uiCards.ts` + `UiCardView.tsx`

## 1. 共享状态：发的是**真实存在**的那份

早先的判断是"我们没有前后端共享状态，硬造等于给集成方假承诺"。这个判断只对了一半：
**会话选择**（工作区 / 产品 / 版本 / PRD / DS / 方案）本来就是前后端共享的 —— 前端侧栏显示它，
模型每轮读它。所以现在把它按规范发出去：

```jsonc
// 每轮开始，紧跟 RUN_STARTED
event: STATE_SNAPSHOT
data: {"type":"STATE_SNAPSHOT","snapshot":{
  "workspace":"workbuddy","product":"回归","version":"V2.0",
  "prd":[],"ds":[],"plan":null}}
```

运行中用户改了选择（`POST /v1/selection`），给正在跑的那条流推增量：

```jsonc
event: STATE_DELTA
data: {"type":"STATE_DELTA","delta":[{"op":"replace","path":"/version","value":"V2.1"}]}
```

三条实现约束：

1. **STATE 事件不带 threadId/runId**。规范里它们只继承 `BaseEvent` + `Attributable`，后者只有可选的
   `subagentRunId`，且 `unevaluatedProperties: false` —— 多塞字段，严格校验的客户端会整条丢弃。
2. **只做顶层键的 RFC 6902**。状态就是六个标量/小数组，顶层 `replace` 已能精确表达"换了产品/版本/文档"；
   下探到数组元素级别会强迫前端实现完整 patch 语义才能对齐。
3. **每轮都发整量快照**，增量只是运行中的补充 —— 客户端断线重连后不必依赖增量链完整。

> 旧行为是"改了也白改"：本轮模型已拿着旧选择在跑，前端侧栏也不变，用户以为切换生效了。
> 现在至少**界面与流是对齐的**（模型侧仍要等下一轮，这是 LLM 请求的固有语义）。

## 2. 生成式 UI：只给声明式数据，不给代码

模型能"生成 UI"是很自然的诉求（用例结果、覆盖矩阵、执行统计，用大段文字很难读）。
但让模型输出 HTML/JS 是**不可接受**的：不可校验、不可拒绝、等于把渲染层交给模型。
所以定义五种固定形态，数据是纯 JSON：

| kind | 数据形状 |
|---|---|
| `table` | `{"columns":["名称","状态"],"rows":[["登录","通过"]]}` |
| `checklist` | `{"items":[{"text":"…","done":true}]}` |
| `metrics` | `{"items":[{"label":"通过率","value":"92%"}]}` |
| `timeline` | `{"items":[{"time":"10:20","text":"…"}]}` |
| `markdown` | `{"text":"## 标题\n正文"}` |

工具 `RenderUiCard(kind, title, dataJson)`：

- `kind` 白名单校验、`dataJson` 必须能 `JsonDocument.Parse`（坏 JSON 会让整张卡片白屏）；
- 有渲染位（`ScopedUiCard.HasSink`）→ 写进作用域，Web 翻成 `CUSTOM{name:"ui.card"}`；
- **没有渲染位**（桌面 / 控制台 / 非流式请求）→ 不假装成功，退回 Markdown 文本，用户照样看得到内容。

```jsonc
event: CUSTOM
data: {"type":"CUSTOM","name":"ui.card","value":{
  "kind":"metrics","title":"登录模块用例统计",
  "data":"{\"items\":[{\"label\":\"通过\",\"value\":\"92%\"}]}"}}
```

`ScopedUiCard` 与 `ScopedPlanApproval` 同构（AsyncLocal）：不设作用域时行为完全不变。

## 3. 前端

- `src/services/chat/uiCards.ts` —— zustand store，按消息 id 分组，**不持久化**（刷新即清，与审批一致）；
  不认识的 `kind` 直接忽略（协议会演进，旧页面不该白屏）。
- `src/components/messages/UiCardView.tsx` —— 按 kind 选渲染器，`JSON.parse` 失败显示"数据无法解析"，
  全程无 `dangerouslySetInnerHTML`。
- `agentClient.ts` 接 `/v1/chat` 的 `ui_card` 事件；`agUiClient.ts` 补 `STATE_*` / `REASONING_*` / `ui.card`。
- `AssistantMessage.tsx` 在审批卡片上方渲染卡片列表。

## 4. 验证

真机（`--urls http://127.0.0.1:5312`）：

```
POST /v1/ag-ui {"threadId":"st1","messages":[{"role":"user","content":"请调用 RenderUiCard …"}]}

→ event: RUN_STARTED
→ event: STATE_SNAPSHOT   {"snapshot":{"workspace":"workbuddy","product":"回归","version":"V2.0",…}}
→ event: TEXT_MESSAGE_START
→ event: REASONING_START … REASONING_MESSAGE_CONTENT ×N
→ event: TOOL_CALL_START / TOOL_CALL_ARGS
→ event: CUSTOM {"name":"ui.card","value":{"kind":"metrics","title":"登录模块用例统计","data":"…"}}
```

单测 `AgUiStateTests`（5 例）：无变化不发、标量变 replace、新键 add、缺键 remove、无基线全 add、
`BuildAgentState` 只带六个键且空会话不崩。

前端：`npm run type` 通过、`npm run build` 产出新包（宿主 `TestStudio/web` 已同步）。

## 5. 边界

| 项 | 说明 |
|---|---|
| `MESSAGES_SNAPSHOT` | 仍不发：历史是单一真源（`GET /v1/sessions/{key}/events`），再发一份只会两处打架 |
| 状态是否影响本轮模型 | **不影响**。选择在请求开始时快照进上下文；运行中改选择只更新界面，下一轮才生效 |
| 卡片样式 | 用项目现有 CSS 变量（`--dsw-alias-*`），未做暗色适配以外的主题 |
