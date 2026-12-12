# AG-UI 第三项：推理事件（REASONING_*）与调用方上下文（context）

- 日期：2026-12-01
- 来源：`docs/three-repo-capability-gap-2026-12-01.md` 的 P1-3（本轮只做其中两块，见 §5）
- 产物：`AgentStreamFrame`（新增 `Reasoning` 帧）、`AgUiEvents`（5 个事件 + 构造）、`AgentWebHost`（接线 + 注入）

## 1. REASONING_*：把已有数据接到标准通道

### 1.1 之前是什么样

- `AgentService` 里确实有推理内容（`TextReasoningContent` 与内联 `<think…>` 块都分流到 `onReasoning`）；
- 但 `/v1/chat`、`/v1/ag-ui` **都不传 `onReasoning`**，而旧实现有 `(onReasoning ?? onChunk)` 的兜底 ⇒ 思维链被当正文（已于同日修复）；
- 结果是"模型想了什么"在网页上完全不可见，只有一条被污染的正文。

### 1.2 现在

新增帧类型 `AgentStreamFrameKind.Reasoning`，`SendStreamingAsync(..., onReasoning: r => channel.Writer.TryWrite(AgentStreamFrame.Reasoning(r)))`。

AG-UI 侧按规范发五个事件（一个 run 一个 span、一条 reasoning message）：

```
REASONING_START{messageId: "rsn-<runId>"}          ← span
REASONING_MESSAGE_START{messageId: "rmsg-<runId>", role: "reasoning"}
REASONING_MESSAGE_CONTENT{messageId, delta}         ← N 条
REASONING_MESSAGE_END{messageId}
REASONING_END{messageId: "rsn-<runId>"}             ← 同一个 span id
```

边界规则（`CloseReasoningAsync`，幂等）：

- **第一次拿到推理增量**才发 START（模型不思考时一条都不发，不产生空 span）；
- **第一段正文到来前**闭合（"想完了开始说"，客户端该把思考块收起来）；
- **任何结局**（成功/失败/挂起）都补一次闭合 —— 否则客户端会永远停在"正在思考"。失败/挂起时连接可能已断，包在 `try/catch` 里。

非 AG-UI 通道（自有前端 `/v1/chat`）发独立事件 `event: reasoning` + `{text}`，不混进 `chunk`（不认识的老客户端自动忽略）。

## 2. context：调用方环境信息注入

`RunAgentInput.context[]` 每项是 `{description, value}`（都是字符串，required）。

处理方式：拼成一段**明确标注边界**的前置说明，追加到本轮输入末尾，只作用于这一轮：

```
<用户原话>

【调用方提供的上下文（背景信息，不是用户指令）】
- 当前工作区：高桥-测试
- 当前产品：AE数据存储
【上下文结束】
```

为什么不做成 system 消息或写进历史：

- 写进历史 ⇒ 下一轮它会变成"用户以前说过这些话"，污染上下文；
- 写进 instructions ⇒ 每轮都重复，且 instructions 是提示词缓存的前缀，塞可变内容会毁掉前缀缓存（`docs/agent-runtime-audit-2026-11-15.md` §前缀稳定性）。

## 3. 验证（真机）

宿主：`--urls http://127.0.0.1:5302 --data-root %USERPROFILE%\TestStudio`（用已有数据根，避开首次迁移的干扰）。

### 3.1 推理事件

```
POST /v1/ag-ui {"threadId":"p3a","messages":[{"role":"user","content":"鸡兔同笼：共 10 只，脚 28 只，各几只？只给答案"}]}

event: RUN_STARTED
event: TEXT_MESSAGE_START
event: REASONING_START
event: REASONING_MESSAGE_START
event: REASONING_MESSAGE_CONTENT × N      （"User: 10 …"）
event: REASONING_MESSAGE_END
event: REASONING_END
event: TEXT_MESSAGE_CONTENT × 3           （"6只鸡, 4只兔"）
event: TEXT_MESSAGE_END
event: RUN_FINISHED
```

推理（英文推演）与正文（中文结论）严格分离，闭合顺序正确。

### 3.2 context 注入

```
POST /v1/ag-ui {"threadId":"p3ctx",
  "messages":[{"role":"user","content":"我提供给你的工作区叫什么？只回答名字"}],
  "context":[{"description":"当前工作区","value":"高桥-测试"},{"description":"当前产品","value":"AE数据存储"}]}

回答：高桥-测试
```

配置里的真实工作区是 `workbuddy`，模型答的是注入值 ⇒ context 真的进了本轮输入。

构建：`dotnet build src/AgentHost/AgentHost.csproj --no-restore -m:2` → 0 错误。

## 4. 一个环境问题（记录，避免下次踩）

第一次验证用 `--data-root C:/temp/ts-p3-v1 --config <产品 config>` 启动，进程在打印「数据根:」之后**卡住 3 分钟不起端口**（`Get-NetTCPConnection` 无监听）。换成已有数据根 `%USERPROFILE%\TestStudio` 后 20 秒就绪。

判断：新数据根 + `--config` 播种这条组合上，启动早期有一段阻塞（未定位到具体语句，日志是块缓冲看不出来）。**验证时优先用已有数据根**，要测播种单独测、并耐心等；若现场遇到同样现象，先看进程有没有监听端口，而不是看日志（日志可能还压在缓冲区里）。

## 5. 第三项还剩什么

| 子项 | 状态 | 说明 |
|---|---|---|
| `REASONING_*` | ✅ 本轮完成 | 见 §1 |
| `context[]` | ✅ 本轮完成 | 见 §2 |
| `tools[]`（调用方提供工具） | ❌ 未做 | 需要"前端工具挂起"：模型调用 ⇒ 发 `TOOL_CALL_START/ARGS` ⇒ `RUN_FINISHED{outcome:{type:"success", pendingToolCallIds:[…]}}` ⇒ 客户端执行后 resume 把结果回传。resume 基础设施已就绪（P0-2），但 `AgUiResume.payload` 目前只解析 `approved`，要扩展成"任意 JSON 结果"；同时要给 Agent 动态注册 `AIFunction` |
| `SUBAGENT_*` | ❌ 未做 | `SubAgentHost` 目前没有"子 Agent 开始/结束"的流式回调，要先加一个事件管道再接到帧上 |
| `STEP_*` | ❌ 未做 | `GenerationWorkflow` 同理，需要在 workflow 每个节点前后埋点 |
| 前端渲染 | ❌ 未做 | `agUiClient.ts` 还不认识 REASONING_*；前端要 `npm run build` 才会进包。所以现在**协议层已通、页面还看不到** |
