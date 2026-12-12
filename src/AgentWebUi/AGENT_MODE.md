# chat-demo 的 TestStudio Agent 模式（2026-11-21）

前端原本直连 DeepSeek（Anthropic 兼容协议）。现在可以**额外**接 TestStudio 的 Agent 宿主：
宿主返回的不是 Anthropic 事件，而是一套最小 SSE，前端在 `services/api/agentClient.ts` 里翻译成
内部已有的 `MessageStreamEvent`，**渲染与状态机一行没改**。

## 开关（两种，运行时优先）

**运行时（推荐）**：设置 → 数据 → 「Agent 宿主」填地址，点「保存并测试」。
保存即探活 `/healthz`，连不上当场说清楚；存 `localStorage`，换地址不用重新构建。
留空＝走 DeepSeek 通道。

**构建期（做默认值）**：`AGENT_ORIGIN=http://127.0.0.1:5280 pnpm dev`。
它只作为**默认值**，本地设置优先。来源：`rspack.config.ts` 的
`createConfig({ agentOrigin, agentToken })` → `__AGENT_ORIGIN__` / `__AGENT_TOKEN__`
（`src/env.d.ts` 有声明）。

## 协议（宿主侧实现见 `src/Agent/Web/AgentWebHost.cs`）

| 方向 | 端点 | 说明 |
|---|---|---|
| 前端 → 宿主 | `POST /v1/chat` | `{key, text, stream:true}`；`key`＝会话隔离键（前端用 `sessionId`） |
| 宿主 → 前端 | `event: chunk` | `{"text":"…"}`，正文增量 |
| 宿主 → 前端 | `event: approval_required` | 需要人确认的工具调用（见下） |
| 宿主 → 前端 | `event: done` / `event: error` | 结束 / 错误 |
| 前端 → 宿主 | `POST /v1/approvals/{id}` | `{"approved":true|false}`；404＝这条审批已失效 |

`approval_required` 的字段是 PascalCase（宿主 `System.Text.Json` 默认），前端归一化时
兼容 camelCase：`Id / ToolName / Headline / Content / IsCommand / Language / Warning / TimeoutSeconds`。

## 审批卡片

- 组件：`src/components/approval/ApprovalCard.tsx`（挂在 `AssistantMessage` 里，按消息 id 分组）
- 状态：`src/services/chat/approvals.ts`（内存态，**不持久化**——过期的审批不该在刷新后还显示"待确认"）
- 四种结局分开显示：待确认（带倒计时）/ 已允许 / 已拒绝 / 已超时 / 回执失败。
  超时与回执失败**不写成"已拒绝"**：那不是用户的决定。

## 本地预览（仅开发构建）

```
http://localhost:8090/?approval-demo=1
```

四种结局并排渲染，改样式时不用真跑一遍 Agent。生产构建里这段被 `process.env.NODE_ENV`
静态消除（`src/main.tsx` 的动态 import 也一起被摇掉）。

## 边界

1. 宿主自己维护会话历史，前端**只送本轮提问**（`lastUserText`），不重发整段 transcript。
2. 宿主不产出标题事件，前端用本轮提问本地起标题（30 字）。
3. 附件/图片、标题生成、联网搜索这些 DeepSeek 专有能力在 Agent 模式下不可用。
