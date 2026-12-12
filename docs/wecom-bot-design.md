# 企微智能机器人接入设计（WeCom Bot Gateway）

> 2026-12-10 · 状态：设计定稿，P0 开工
> 前置阅读：`docs/Claude智能体8模式-调研.md`（agent 侧）、`docs/handover-2026-12-10.md`（yy 现状）

## 0. 一句话

**写一个很薄的壳，把 agent 当可替换的内核。** 壳里只放：连接、幂等、会话映射、超时、权限、限流；智能全部下沉到已有的 `IAgentService`。

## 1. 为什么是现在、为什么是企微

- yy 的 agent 内核已经是**可被外部调用**的形态：`POST /v1/chat`（SSE 流式）+ `GET /v1/approvals` + 四档审批 + calltrace。
- 缺的只有"能被找到、能收消息、能回消息、能被限权"这层壳。
- 企微是当前环境（已有企微 Secret / 机器人），且**支持长连接**：不需要公网 IP、不需要备案、不需要处理加解密。

## 2. 事实基线（官方文档核实，2026-10 ~ 2026-11 版本）

| 项 | 事实 | 来源 |
|---|---|---|
| 连接地址 | `wss://openws.work.weixin.qq.com` | 官方 · 智能机器人长连接 |
| 凭证 | `BotID` + `Secret`（**长连接专用**，与 webhook 的 Token/EncodingAESKey 是两套） | 同上 |
| 连接数 | **每个机器人同时只能 1 条**；新连接订阅成功会踢掉旧连接 | 同上 |
| 心跳 | 定期 `ping`，官方建议 30 秒 | 同上 |
| 官方 SDK | Node.js `@wecom/aibot-node-sdk`、Python `aibot-python-sdk` —— **没有 C#** | 同上 |
| 收消息 | `aibot_msg_callback`，`body.msgid` **用于事件排重**（官方明确要求） | 同上 |
| 回消息 | `aibot_respond_msg`，`msgtype=stream`，`stream.{id,finish,content}` | 官方 · 回复消息 |
| 流式语义 | `content` 是**全量不是增量**；`finish=true` 后不可更新 | 同上 |
| 流式硬限 | 首次推送起 **10 分钟**内必须 `finish`；`content` ≤ **20480 字节**（UTF-8） | 同上 |
| req_id | 同一次回调的**所有**回复必须复用回调里的 `req_id` | 同上 |
| 主动推送 | `aibot_send_msg`，限 **30 条/分钟、1000 条/小时** | 社区实测（官方子页） |
| 卡片 | 模板卡片 + `aibot_respond_update_msg`；按钮点击走 `aibot_event_callback` | 官方 · 交互流程 |
| 欢迎语 | 进入单聊 → `aibot_event_callback` → `aibot_respond_welcome_msg` | 同上 |
| 模式互斥 | 长连接与"设置接收消息地址"二选一，切换会使另一模式失效 | 同上

> ⚠️ **没有 C# SDK** 是最大的工作量来源：WebSocket 客户端、帧模型、心跳、重连都要自己写。这也是本设计把协议层单独成库的原因（Node/Python 有官方 SDK 时这层几乎不用写）。

### 2.1 帧格式（原文）

**订阅**

```json
{ "cmd": "aibot_subscribe", "headers": { "req_id": "..." },
  "body": { "bot_id": "BOTID", "secret": "SECRET" } }
```

响应：`{ "headers": { "req_id": "..." }, "errcode": 0, "errmsg": "ok" }`

**收消息**

```json
{ "cmd": "aibot_msg_callback", "headers": { "req_id": "..." },
  "body": { "msgid": "...", "aibotid": "...", "chatid": "...", "chattype": "group|single",
            "from": { "userid": "..." }, "msgtype": "text",
            "text": { "content": "@RobotA hello" }, "compat_info": { "source": "ai_assistant|channel" } } }
```

**流式回复**

```json
{ "cmd": "aibot_respond_msg", "headers": { "req_id": "回调里的 req_id" },
  "body": { "msgtype": "stream",
            "stream": { "id": "STREAMID", "finish": false, "content": "全量文本",
                        "feedback": { "id": "可选" } } } }
```

## 3. 架构：一层壳，三个宿主

```
┌──────────────────── 宿主（三选一，可并存）────────────────────┐
│ A. AgentHost --wecom      headless 常驻（服务器/内网机器）      │
│ B. WPF ImModule           桌面端内嵌（有配置页、消息流、审批）   │
│ C. 独立 Windows 服务       开机自启、无 UI（远期）               │
└───────────────────────────┬────────────────────────────────────┘
                            │ 都用同一个库
┌───────────────────────────▼────────────────────────────────────┐
│ src/WeComBot（net10.0，无 UI 依赖）                             │
│  ├─ Protocol   帧模型 / 序列化 / 解析（纯函数，可单测）          │
│  ├─ Transport  ClientWebSocket + 心跳 + 指数退避重连 + 单连接守卫 │
│  ├─ Dedup      msgid 幂等（SQLite，7 天过期）                   │
│  ├─ Sessions   (tenant,chat,thread) → agent key                │
│  ├─ Throttle   流式合并（200~500ms）+ 20480 字节截断            │
│  ├─ Guard      白名单 / @才响应 / 每群配额 / 人级权限            │
│  └─ Gateway    编排：收帧 → 去重 → 路由 → 调 agent → 流式回     │
└───────────────────────────┬────────────────────────────────────┘
                            │ 进程内直调（不绕 HTTP）
┌───────────────────────────▼────────────────────────────────────┐
│ 已有：IAgentService（loop / 工具 / 会话 / 四档审批 / calltrace） │
└────────────────────────────────────────────────────────────────┘
```

**为什么进程内直调而不是走 `/v1/chat`**：

| | 进程内 | HTTP `/v1/chat` |
|---|---|---|
| 审批 | 直接复用 `ConsoleApprovalBroker` / WPF 弹窗 | Web 宿主明确 `excludeApprovalRequiredTools: true`（审批会弹到桌面那台机器，归属错乱） |
| 延迟 | 无序列化 | 多一跳 + SSE 解析 |
| 部署 | 同进程，一起起停 | 两个进程要各自管生命周期

结论：**同一进程内直调**。HTTP 端点保留给"远程前端"用，IM 网关不用它。

## 4. 数据模型

```sql
-- 幂等：msgid 唯一，7 天过期（官方会重投，且同一事件可能来 2~3 次）
CREATE TABLE IF NOT EXISTS wecom_seen (
    msg_id      TEXT PRIMARY KEY,
    chat_id     TEXT,
    user_id     TEXT,
    received_at INTEGER NOT NULL      -- unix ms
);
CREATE INDEX IF NOT EXISTS ix_seen_at ON wecom_seen(received_at);

-- 会话映射：(tenant, chat, thread) → agent key。别用全局单例。
CREATE TABLE IF NOT EXISTS wecom_sessions (
    tenant      TEXT NOT NULL,
    chat_id     TEXT NOT NULL,
    thread_id   TEXT NOT NULL DEFAULT '',
    agent_key   TEXT NOT NULL,
    created_at  INTEGER NOT NULL,
    last_active INTEGER NOT NULL,
    PRIMARY KEY (tenant, chat_id, thread_id)
);

-- 配额：每群每日次数 / 每人每日次数（防"500 人大群烧掉一台服务器"）
CREATE TABLE IF NOT EXISTS wecom_quota (
    day_key  TEXT NOT NULL,     -- yyyyMMdd
    scope    TEXT NOT NULL,     -- group:CHATID / user:USERID
    used     INTEGER NOT NULL DEFAULT 0,
    PRIMARY KEY (day_key, scope)
);
```

放在 `{DataRoot}/wecom/gateway.db`，与 `chat_history.db` 分开（生命周期不同：这个可以随时删，删了只是丢幂等/映射）。

## 5. 关键流程

### 5.1 收到一条消息（P2 目标态）

```
WS 收到 aibot_msg_callback
  → Protocol.Parse → MsgCallback{ msgid, reqId, chatId, chatType, userId, text }
  → Dedup.TryInsert(msgid)  ── false ──→ 直接 return（重投，不处理）
  → Guard.Allow(userId, chatId) ── false ─→ 回一句"无权限"（或不回）
  → Sessions.ResolveKey(tenant, chatId, thread) → "wecom:CHATID:THREAD"
  → agent.SendStreamingAsync(text, onChunk)
        onChunk → Throttle.Push(全量文本)  ← 200ms 合并一次
                → Transport.Send(RespondStream(reqId, streamId, content, finish:false))
  → 结束 → Transport.Send(RespondStream(..., finish:true))
  → 记录耗时/token/工具调用（复用 TokenMeter + calltrace）
```

**为什么"先 ack"在这里不是问题**：长连接模式下没有"必须 3 秒内返回 HTTP 200"这回事——连接是常驻的，消息是推送帧。**但**"先给用户一个反馈"仍然是体验刚需：进模型前先推一帧 `正在处理…`（`finish:false`），否则用户以为没收到。

### 5.2 流式节流（必须）

- `content` 是**全量**：每次推送整段文本，不是增量。
- 企微没有明说刷新频率限制，但主动推送限 30 条/分钟；流式刷新按 **200~500ms 合并**（取 250ms）实测安全。
- `content` 超 **20480 字节**要截断（按 UTF-8 字节，不能劈开多字节字符），并提示"内容过长，已截断"。
- 从首次推送到 `finish` 必须 < **10 分钟**；超时前主动 `finish` 并提示"超时中断"。

### 5.3 审批（人在环）

写文件 / 跑命令 / 部署这类动作必须走卡片确认：

```
agent 触发 ApprovalRequiredAIFunction
  → Gateway 收到审批请求（进程内事件）
  → 推一张模板卡片（"允许执行 run_shell？[允许] [拒绝]"）+ 同时把流式消息 finish 成"等待确认"
  → 用户点按钮 → aibot_event_callback（带 action 值）
  → 回填审批结果 → agent 继续
```

**降级**：卡片发不出去（模板未申请）时，退化成"回一句 `回复 y 允许 / n 拒绝`"，用 `wecom_sessions` 里记的 pending 状态匹配下一条消息。

### 5.4 会话隔离（防越权 + 防串话）

- key = `wecom:{chatId}:{threadId}`（单聊时 thread 为空串）。
- **权限按"人"判，不按"群"判**：A 群的人 @bot 查 B 项目日志 → 必须按 `userId` 查他能访问什么。
- 群里**只有 @ 机器人才响应**（`text.content` 里去掉 `@RobotName` 前缀后再判断是否为空）。

## 6. 六个坑 → 本设计怎么接

| 坑 | 设计对应 |
|---|---|
| 3 秒定律 / 超时重投 | 长连接无此问题；但仍先推 `正在处理…`。**webhook 模式（若以后加）必须入队即返回** |
| 重复投递 | `wecom_seen.msg_id` 主键，插入成功才处理；7 天过期 |
| 乱序（用户连发三条） | 按 `chatId` **串行**：同会话一个 `SemaphoreSlim(1)`，不同会话并行 |
| 群里回错地方 | 回复帧必须带回调的 `req_id`（官方要求），天然回原会话 |
| 权限穿透 | `Guard` 按 `userId` 判，不按群；工具级再用 agent 自己的四档审批 |
| 成本失控 | `wecom_quota` 每群/每人每日配额 + 白名单 + @才响应 + 群里默认只读工具

## 7. 三个宿主怎么落地

### A. `AgentHost --wecom`（先做这个）

- 与 `--tui` 并列的一个模式，`HostPreparation` 已经复用（MCP/RAG/技能初始化）。
- 无 TUI 界面，日志走 `HostLog` + 控制台。
- 配置：`{DataRoot}/wecom.json`（`botId` / `secret` / `allowedUsers` / `quota` / `enabled`）。
- 好处：**服务器上直接跑**，不需要 WPF。

### B. WPF `ImModule`（Prism，第二优先）

- 三处注册：`TestStudio.slnx`、`TestStudio.csproj` 的 ProjectReference、`App.xaml.cs ConfigureModuleCatalog`。
- 页面：`WeComView`（配置 + 连接状态 + 最近消息流 + 今日配额）。
- 与 ChatModule 的关系：**不复用 ChatPanel**（那是给人聊天的），只复用 `IAgentService` 与审批弹窗通道。
- 关键：桌面端关闭时 bot 会掉线——需要明确提示"关窗口 = 机器人离线"，或提供"最小化到托盘继续服务"。

### C. 独立 Windows 服务（远期）

- 只有 A 稳定后才考虑；服务化主要是权限（LocalSystem 下 DataRoot 不同）和自启。

## 8. 分期

| 期 | 内容 | 可验证 |
|---|---|---|
| **P0** | 协议层纯逻辑：帧模型/解析/构造、幂等、会话映射、节流、配额、守卫 | 全单测，不联网 |
| **P1** | Transport：WebSocket 连接、订阅、心跳、重连、单连接守卫 | 用假 WS 服务器测；真机联调 echo |
| **P2** | 接 agent：`--wecom` 模式 + 流式回帖 + 串行队列 | 群里 @ 它能答，带工具 |
| **P3** | 审批卡片 + 降级 y/n | 让它写文件会先问 |
| **P4** | 观测 + 配额上线 + WPF ImModule | 面板能看到消息流与配额

**P0 现在就能做完并全部单测**（不需要 BotID/Secret），这是本设计的第一个交付。

## 9. 验收标准

- **P0**：`dotnet build` 0 警告；单测覆盖帧往返、幂等重投、会话 key、节流合并、20480 截断、配额。
- **P2**：群里 @ 它 → 250ms 内出现"正在处理…" → 逐步更新 → 结束；同一 msgid 重投两次只回一次。
- **P3**：让它"删除 xxx 文件" → 必须出卡片，点"拒绝"后文件还在。
- **P4**：`/v1/meter` 之外，WPF 面板能看到今日各群用量。

## 10. 不做的事（明确划掉）

- **不做 webhook 模式**（长连接已满足；webhook 要加解密 + 公网 IP，收益低）。
- **不做多机器人负载均衡**（官方一个机器人只允许一条连接，多连会互踢）。
- **不让群成员直接用写工具**（群里默认只读，写操作要私聊或白名单）。
- **不做图片/文件/语音消息**（P0~P4 只处理 text；`image`/`file` 的 AES 解密留到以后）。

## 11. 风险

| 风险 | 应对 |
|---|---|
| 无 C# SDK，协议变更会破 | 帧模型集中在一个文件，变更只改一处；解析容错（未知字段忽略） |
| 一个机器人一条连接 → 桌面端和服务器不能同时跑 | 配置里明确"主/备"，或加启动前探测（连上后若被踢，日志明确写"被另一实例踢掉"） |
| 群聊上下文爆炸 | 会话 key 含 thread；单群历史超阈值时**自动开新 thread 段**（复用现有压缩） |
| Secret 泄露 | 存 `wecom.json` 但不入 git；启动日志脱敏

---

# 附录 A · 真机联调清单

> 2026-12-10 · A 只能人做（后台配置），B/C 代码侧已就绪，D 是联调顺序。

## A. 企微管理后台（约 10 分钟）

| # | 事项 | 说明 |
|---|---|---|
| A1 | 建/确认一个**智能机器人** | 管理后台 → 应用管理 → 智能机器人 |
| A2 | 开启「**API 模式**」→ 选「**长连接**」 | ⚠️ 与「设置接收消息地址」**互斥**，切换会让另一模式失效 |
| A3 | 记下 **BotID** 和 **Secret** | Secret 是**长连接专用**，与 webhook 的 Token/EncodingAESKey 是两套 |
| A4 | 配**可见范围** | 范围外的用户 @ 它不会有回调 |
| A5 | 建一个**测试群**并拉机器人进去 | 群聊要 @ 才响应；别在交付群试 |
| A6 | 确认**创建者是不是超管** | 是 → `userid` 明文；不是 → `userid` 是**加密串**（见"最容易卡住"第 2 条） |
| A7 | 需要卡片审批则申请**模板卡片**权限 | 没申请时降级成"回复 y/n"

> Secret 只在这一步能看到。**别贴进聊天记录、别提交 git**。

## B. 运行环境

| # | 事项 |
|---|---|
| B1 | 机器能**出站**访问 `wss://openws.work.weixin.qq.com:443`（企业代理要放行 WSS） |
| B2 | **不需要**公网 IP、备案、证书 |
| B3 | `{数据根}/wecom/` 可写（幂等 / 配额落盘） |
| B4 | **同一机器人只能一处连**：联调期间把其它连接停掉

## C. 代码侧配置

`{数据根}/wecom.json`：

```json
{
  "botId": "<在企微后台取>",
  "secret": "<长连接专用 Secret>",
  "tenant": "test",
  "allowedUsers": [],
  "groupDailyLimit": 200,
  "directDailyLimit": 500,
  "groupToolsProfile": "readonly"
}
```

只需填 `botId` 与 `secret`，其余有默认值。

> ⚠️ **`wecom.json` 里有 Secret，不要写进任何 git 跟踪的文件**（包括本设计文档）。
> 它在数据根（仓库之外），不会被提交；备份/迁移时也要按机密处理。

## D. 联调顺序（每步只看一件事）

| 步 | 做什么 | 通过标准 |
|---|---|---|
| D1 | 只启动、不发消息 | 日志出现 `长连接已就绪（订阅成功）`，30 秒内有 ping |
| D2 | **单聊**发 `hi` | 收到 echo（先不接 agent，排除 agent 变量） |
| D3 | **群里 @** 它 | 同上；不 @ 时**不应**有反应 |
| D4 | 接上 agent，问一句简单问题 | 250ms 内出现"正在处理…"，随后逐步更新 |
| D5 | 同一句话**连发两次** | 只回一次（`msgid` 幂等） |
| D6 | 长回答（超 20480 字节） | 末尾"内容过长，已截断"，不报错 |
| D7 | 另一处也连同一机器人 | 先连的被踢，日志明确写"可能被另一实例踢掉" |
| D8 | 用**不在白名单**的账号 @ 它 | 回"无权限"或静默，**不执行任何工具** |
| D9 | 让它"删除某文件" | 弹审批卡片（或降级 y/n），拒绝后文件还在 |
| D10 | 灌 200 条以上（或调小配额） | 超限回"今日额度已用完"，不再调模型

## 最容易卡住的 5 个点

1. **订阅被拒（errcode≠0）** → 凭证错，或机器人还停在 webhook 模式（A2 没切）。
2. **`userid` 是加密串**（A6 非超管）→ 白名单填明文永远匹配不上。要么填加密值，要么走"自建应用与智能机器人对接"转明文。
3. **连上了但收不到消息** → 机器人没进群 / 用户不在可见范围 / 群里没 @。
4. **收到但不回** → 回复帧没复用**回调里的 `req_id`**（官方硬要求，自己新生成的一律不认）。
5. **回复重复** → 幂等没生效（`msgid` 未落盘 / 落盘目录不可写）。

## 最小可行路径（10 分钟版）

`A1 → A2 → A3 → A5 → D1 → D2`。这六步通 = "能连、能收、能回"成立，其余都是业务层。
