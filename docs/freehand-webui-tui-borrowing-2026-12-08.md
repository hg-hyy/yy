# FreeHand Web UI / TUI 借鉴评估（2026-12-08）

> 承接 `freehand-verification-and-landing-2026-12-08.md`。上一轮结论是「搬恢复，不搬哲学」，
> 本轮只回答一个问题：**它的 Web UI 和 TUI 有没有值得搬的东西？**
>
> 核对对象：`D:\github\FreeHand` HEAD `bbf24cc`；对照对象：TestStudio 当前工作树。
> 所有行号均为核对时的实际位置，不是报告里的转述。

---

## 0. 一句话结论

**有，但不在「界面长得怎么样」，而在三个具体缺口：**

1. TestStudio 已经有文件/会话回退（`FileHistory`），**Web 和 TUI 都没有入口** —— 这是接线，不是新功能；
2. TestStudio 的 SSE 会发 `id`、前端解析器也读 `lastEventId`，**但生产链路上没有任何一端真正用 `Last-Event-ID` 续传** —— 断线只能整轮重来；
3. FreeHand 的「下一问建议只填输入框、绝不自动发送」是一条被注释钉死的边界，值得原样借鉴。

TUI 的 prompt_toolkit 全屏界面、Web 的 5,842 行原生 JS 都**不建议照搬**：前者与现有 Spectre.Console / 跨平台栈冲突，后者与 React + TS 栈倒退。
值得学的是它们背后的**设计判据**（就地模态、渐进降级、分帧渲染、turn 键防竞态），不是代码形态。

---

## 1. 核对基线（两边实际形态）

### 1.1 FreeHand

| 部分 | 文件 | 规模 | 形态 |
|---|---|---|---|
| Web 前端 | `web/app.js` | 5,842 行 | 原生 JS，无框架，EventSource 长连 |
| | `web/workbench.js` | 2,412 行 | 工作台/多面板 |
| | `web/app.css` | 1,729 行 | 原生 CSS |
| | `web/terminal.js` | 369 行 | 自研 xterm 子集，屏幕模型无 DOM、可单测 |
| | `web/timeline.js` | 211 行 | 会话时间线导航轨 |
| | `web/suggestions.js` | 91 行 | 下一问建议 |
| TUI | `tui.py` | 1,737 行 | prompt_toolkit 全屏 + 就地模态 |
| | `ui.py` | 3,109 行 | 宿主侧交互逻辑 |
| Web 服务端 | `server.py:970-1016` | — | `Last-Event-ID` + 序列回放 + ping |
| 桌面壳 | `desktop/main.js` | — | Electron 包同一套前端 |

### 1.2 TestStudio

| 部分 | 文件 | 形态 |
|---|---|---|
| Web 后端 | `src/Agent/Web/AgentWebHost.cs`（3,595 行） | ASP.NET Core，AG-UI 一轮一请求 |
| Web 前端 | `src/AgentWebUi/src/`（React 18 + TS，~100 文件） | 组件化，含审批卡/语音/Mermaid/导入导出 |
| SSE 解析 | `src/AgentWebUi/src/services/api/sse.ts` | 手写 WHATWG 解码器 |
| TUI | `src/AgentHost/Tui/`（548 行） | Spectre.Console，行式，`ConsoleInputPump` 单读者 |
| 桌面 | `src/TestStudio/Views/FileHistoryView.xaml` | **唯一**的回退 UI 入口 |

两边规模不对等（FreeHand 前端是单文件堆出来的，TestStudio 是组件化的），所以「行数多」不是借鉴理由。

---

## 2. P0：可直接落地（能力已存在，只差入口/接线）

### 2.1 Web 端补文件变更与回退面板 ★最高

**FreeHand 怎么做**（`web/app.js`）：
- `4384` `showChanges()` —— 抽屉列出本轮改过的文件；
- `4420` `revertFiles(paths)` —— 按路径选择性回退，先确认（"the model is told with your next message"）；
- `4559` `undo()` —— 一键退回上一条消息之前；
- `4568` `rewind-preview` / `4729` `rewind` / `4772` `branch` —— 回退前预览将影响哪些文件，还能从某轮开分支。
- `3951` 把 `/undo` 注册进命令面板。

**TestStudio 现状**：
- `FileHistory.Restore` / `RestoreSession` / `ListSessionChanges` 全部已实现且有测试；
- 桌面 `FileHistoryView` 已接好（2026-12-08，侧栏 Tag 12）；
- **Web 端 grep `undo|rewind|restore.*session|rollback` 在 `AgentWebHost.cs` 与 `AgentWebUi/src` 零命中**。

**为什么值得做**：不是新增回退语义，而是把已有能力通过一个 REST 端点 + 一个抽屉暴露给 Web 用户。
Web 是远程/无桌面场景的主要入口，用户在 Web 上改坏了文件没有任何自救手段。

**落点**：
- 后端：`AgentWebHost.cs` 加 `GET /api/sessions/{key}/file-changes`、`POST .../restore-session`（复用 `FileHistory.ListSessionChanges` / `RestoreSession`）；
- 前端：侧栏加 "变更" 抽屉；回退前必须展示将影响的文件列表，确认走现有 `ApprovalCard` 风格的对话框；
- 复用 `FileHistory` 的四条铁律（含 `existed=false` 回退=删除、回退前先 Capture），**不要另写一套回退实现**。

**判据**：
- 未知 session id 返回空列表，不报错；
- 回退前留底，且回退本身先 Capture；
- 确认被拒时一个字节都不写；
- Web 与桌面回退的结果一致（同一份 meta.json）。

---

### 2.2 TUI 补 `rewind` 命令（与桌面回退同一语义）

**FreeHand 怎么做**：`tui.py:65` `REWIND = "\x00rewind"`，空输入框连按两次 Esc → `tui.py:1072-1080` 返回 REWIND → `ui.py:2052` `rewind()` 实际回退。

**TestStudio 现状**：`TuiRunner.cs` 命令只有 `/exit /new /help /model /cost /context`。
`/new` 是**清会话**（换 key 重建 agent），不是回退文件。用户想退回会话开始只能退出 TUI 去桌面点。

**落点**：加 `/rewind`（可先回退到会话最早快照，与 `FileHistory.RestoreSession` 同语义），
确认提示走 `ConsoleApprovalBroker` 的通道（已有 `ConsoleInputPump` 单读者，不会吞输入）。

**判据**：与桌面批量回退共用 `FileHistory.RestoreSession`；未知 session 返回空且提示；回退失败不吞错误。

> ⚠ 不要照抄「Esc Esc」快捷键：TestStudio 的 Esc 在 Spectre.Console 里没有全屏输入语义，
> 且 TUI 当前两级 Ctrl+C 已经是「停本轮 / 退出」，再加双 Esc 容易冲突。用显式命令更稳。

---

### 2.3 SSE 断线续传（真缺口，但要重新设计语义）

**FreeHand 怎么做**（教科书式）：
- `control.py:246-276` `emit()`：每条事件打 `seq`，进 ring buffer；
- `control.py:278-287` `replay_after(last_seq)`：缺口太老返回 `None`（让前端拿全量 state 重建）；
- `server.py:970-1016` `events()`：先发 `hello`（含 state 与 `resumed`），再发补漏事件，再转 live；每 `PING_S` 发 `: ping`；
- `web/app.js:3331` `new EventSource(...)`，`:3348` 读 `ev.resumed`，`:3360` `onerror` + `:3375` `watchServer` 探活。

**TestStudio 现状**：
- `AgentWebHost.cs:2977` `WriteEventAsync` 会发 `id` / `retry` —— 注释说「断线续传的唯一依据」；
- `sse.ts:81` 解析器确实读 `lastEventId`；
- **但全仓没有任何服务端代码读 `Last-Event-ID` 请求头**，也没有 `replay_after` 等价物；前端也没把 `lastEventId` 带回重连。
- 实际行为：流一断，整轮重来。

**这里不能直接抄**：TestStudio 是 **AG-UI 一轮一请求**（一次 POST 返回一条流），
FreeHand 是**每会话一条长连事件流**。直接改成 EventSource 会推翻 `interrupt/resume` 与抢单租约。

**可行的借鉴形态**（保留现有协议）：
1. 在 `SessionRun` 旁边加一个有限 ring buffer，把写进 SSE 的每条 `AgentStreamFrame` 连同 `seq` 存一份；
2. 后端加 `GET /api/sessions/{key}/events?after=<seq>`（只读回放，不触发模型）；
3. 前端 fetch 流断开后，用最后的 `lastEventId` 调这个端点补事件，再决定是否重挂原 run；
4. **`hello` 带完整 state**：缺口太老时返回 `resumed:false` + 全量快照，前端整屏重建，不要尝试拼；
5. 绝对不能在重连时重发 run —— 会重复扣费、重复执行工具。后台 run 与 SSE 消费者已经通过 `Channel` 解耦（`AgentWebHost.cs:1686+`），回放只换消费者，天然安全。

**判据**：回放 0 次模型调用；断线前后消息 ID 连续；缺口超限时前端走全量重建；长连有 ping。

---

## 3. P1：值得借鉴的设计判据（不改栈，可局部采纳）

### 3.1 「下一问建议」只填输入框，绝不发送 ★

`web/suggestions.js:1` 的注释把边界钉死了：
> Suggestions are not drafts. Only accepting one writes to the editor; nothing here ever sends a message.

更细的两点：
- `current()` / `matches()` 用 `turn` 键绑定建议，换轮、有附件、有弹层时立即隐藏；
- `cancel()` 即使请求还没到也发一次 `cancel: true`，注释说明「turn 键也覆盖取消早于响应到达的情况」。

**为什么值得搬**：TestStudio 的 Web 端没有这个功能。若以后要做「智能追问」，这条边界能防住
最危险的一类 UX 事故——用户以为只是填了个建议，结果消息已经发出去、工具已经跑起来。
**落点**：`ChatInput.tsx` + `services/chat/store.ts`，建议以 `turnId` 为键，接受只写 draft。

### 3.2 会话时间线导航轨（长会话）

`web/timeline.js:1` 把 rail 放在 transcript **外侧**，注释解释原因：
> folding work and streaming output must not move its hit targets.

即：工具块折叠、流式文本增长都不能让导航点漂移。悬停预览、点击跳转，且 `prefers-reduced-motion` 时用 `instant` 滚动。

TestStudio 只有 turn 内的思考/工具折叠（`ReplyArea.tsx:52`），没有跨 turn 导航轨。
长会话（几十轮）里找「刚才那次改文件」只能一路滚。**落点**：`MessageList.tsx` 旁挂独立 rail，
锚点用 message id 而不是 DOM 偏移。

### 3.3 TUI 就地模态：审批不抢输入通道

`tui.py:1471` `_modal()` 用嵌套 `Application` 在日志下方就地弹问题；
`tui.py:83` `redraw_questions()` 让模型在弹层打开时输出仍刷新；
`tui.py:1584` `confirm` / `1589` `secret`（无历史、关掉即销毁）/ `1647` `wait`（后台线程跑，不阻塞 UI）。

TestStudio 的 `ConsoleInputPump` 已经解决「两个读者吞输入」这个更致命的问题，
但审批是行内 `[y/N]`，审批期间没有输出刷新、没有选择列表。

**不建议移植 prompt_toolkit**，可借鉴的是判据：
- 审批/提问有**独立输入作用域**，不与主输入队列共用消费语义（TestStudio 已用单读者 + 超时不消费做到）；
- 等待用户输入时，agent 的输出仍应可见（TestStudio 目前会静默卡住）；
- 密钥输入不进历史、关闭即丢。

### 3.4 分帧渲染与滚动跟随

- `web/app.js:643` `scheduleRender()`（rAF 合并）、`:661` `paced()` / `:685` `paceFrame()`：
  流式文本「落后越多追得越快」，约一帧几个字符，避免大段文本一次砸进 DOM。
- `:590-607` `fromBottom()` / `nearBottom()` / `toBottom()`：用户在看历史时不强行拽到底，给「回到最新」按钮。
- `tui.py:1330` `_footer()`：终端宽度不足时按 **bar → cost → hint → box** 顺序降级，flash 消息永不丢弃。

TestStudio 已有 `useThrottleMarkdownRender.ts` 和 `MessageList.tsx:129` 的 `nearBottom` 阈值 —— 前两项**已具备更强实现**。
只有 footer 渐进降级是 TUI 侧可借鉴的小改进（Spectre.Console 默认会硬截断）。

---

## 4. P2：知道就好，暂不建议做

| FreeHand 能力 | 位置 | 为什么不急 |
|---|---|---|
| 自研零依赖终端（颜色/光标/滚动区/alternate screen/CJK 宽字符） | `web/terminal.js` | TestStudio 终端在后端 `ConPtyTerminal`（有 ConPTY），Web 端目前没接终端 UI。真要做 Web shell 时再参考它的屏幕模型（无 DOM、可单测）这一点即可。 |
| 折叠粘贴/图片为单个可编辑单元（含 vi、kill ring） | `tui.py:576` `InputBuffer` | 依赖 prompt_toolkit 的 Buffer 体系，无法迁到 Spectre.Console；TUI 目前也不收图片。 |
| `!` / `!!` shell 模式（前者模型可见输出，后者私有） | `tui.py:539,881,1323` | 与审批/沙箱语义交织，TestStudio 已有独立的 shell 工具与审批，不加第二套。 |
| 命令轮廓 `web/file-icons.js`、`md.js` 自研 Markdown | — | React 栈已有 `highlight.js` / `katex` / `mermaid`，重复。 |
| Electron 桌面壳 | `desktop/main.js` | TestStudio 是 WPF，场景不同。 |

---

## 5. 不建议照搬（与既定裁决冲突）

1. **模型直改 transcript / 私有 git 快照当 undo** —— 与 `SessionStore` 单一真源、G9「不做 worktree，强化 FileHistory」直接冲突。回退一律走 `FileHistory`。
2. **无框架原生 JS 单文件堆砌** —— TestStudio 已组件化，重写是倒退。
3. **prompt_toolkit 全屏 TUI** —— 跨平台栈 + 现有 Spectre.Console，重写风险远大于收益；且它的多级 Esc/Ctrl 语义会和现有两级 Ctrl+C 打架。
4. **「界面无审批、无沙箱」的自由观** —— 上一轮已裁决：搬恢复，不搬哲学。

---

## 6. 落地顺序建议

| 顺序 | 项 | 状态 | 说明 |
|---|---|---|---|
| 1 | Web 变更/回退抽屉（§2.1） | ✅ 2026-12-08 已落地 | 见 §8 |
| 2 | TUI `/rewind`（§2.2） | ✅ 2026-12-08 已落地 | 见 §8 |
| 3 | 「建议只填不发」边界（§3.1） | 待做 | 做智能追问时一并处理 |
| 4 | SSE 回放（§2.3） | 待做 | 需设计 run-level seq 与 ring buffer |
| 5 | 会话导航轨（§3.2） | 待做 | 长会话成为痛点时 |

> 评估轮未改产品代码；§8 记录的是随后「动手做」轮的落地结果。

---

## 8. 落地记录（2026-12-08 当日完成）

### 8.1 Web：文件改动与回退抽屉

| 层 | 改动 |
|---|---|
| 后端 | `AgentWebHost.cs:891` 新增 `GET /v1/sessions/{key}/file-changes`（列表）、`:904` `POST …/restore`（批量回退） |
| 前端 | `services/fileHistory.ts`（宿主适配）、`components/workspace/FileChangesDialog.tsx(.module.css)`、`Sider.tsx` 侧栏入口 |
| 语义 | 复用 `FileHistory.ListSession/RestoreSession`，不另写扫描/回退；用 `NormalizeKey(key)` **显式**传会话 id |

三条不可破的判据（都有源码护栏）：
1. **归属 fail-closed**：两个端点各自校验 `sessionUsers` + `identity.HasUsers`，查不到 owner 一律 404（连"别人有这个会话"都不泄露）。单人模式不受影响。
2. **显式 key**：绝不传 `null` —— HTTP 请求栈没有 `AgentSessionScope`，null 会退回进程级"最后构造者"的值，A 会话能看到 B 会话的改动。
3. **两段式确认**：先列出影响文件（含"会话新建·回退即删除"标记与跨会话覆盖风险），用户点两次才发 POST。服务端不重复做 UI 确认，但归属校验挡住跨用户调用。

前端只在宿主模式（`agentOrigin` 非空）且有活动会话时显示入口；纯 API 部署（无 dist / 无宿主）行为不变。

### 8.2 TUI：`/rewind`（别名 `/undo`）

`TuiRunner.cs:151`：列出本次会话改过的文件 → 走**同一个** `ConsoleInputPump` 取确认（不新开 stdin 读者）→ `FileHistory.RestoreSession(key)` → 逐条报告成功/失败。`key` 是 `tui-<时间>-<序号>`，与 `sessionIdProvider` 一致，所以 Capture 记下的改动能被查到。显式传 key：命令在回合外执行，作用域已随上一轮 `using` 释放。`/help` 与启动横幅都已更新。

### 8.3 验证

- 新增 `WebFileHistoryTests` 5 条、`TuiRewindTests` 5 条，共 10/10。
- **负向验证三次**：拆掉 Web 列表端点的归属校验 → 1 红；Web 列表传 `null` → 1 红；TUI 确认改回 `Console.ReadLine()` → 1 红。均还原。
  - 第一次负向曾**假绿**：护栏把两个端点合在一段里断言，拆掉一个另一条还在。已改成分别切端点闭包断言。
- 前端 `npm run type` + `npm run build` 均通过；新产物 `main.398438c3.js` 已随主工程构建拷入 `AgentHost/.../TestStudio/web/static/js/`。
- 全量 **3,389 / 0 failed**（8 skipped；首轮一次 `AgentApprovalChannelTests` 线程池饥饿，单跑绿、复跑绿）；`build.bat -strict -nopause` **0 warning / 0 error**。

### 8.4 没做的

SSE `Last-Event-ID` 回放、智能追问建议、会话导航轨、就地模态 —— 保持 §5 的裁决不变。本次只补「已有能力缺入口」的两个 P0。

---

## 7. 核对方式

```bash
# FreeHand（大环境变量会撑爆 xargs）
cd D:/github/FreeHand && unset CODEBUDDY_MCP_CONFIG
git rev-parse --short HEAD                      # bbf24cc
sed -n '970,1016p' src/freehand/server.py
sed -n '246,288p' src/freehand/control.py
sed -n '1471,1490p' src/freehand/tui.py
sed -n '1,3p' src/freehand/web/suggestions.js

# TestStudio
cd C:/Users/Administrator/Desktop/TestStudio && unset CODEBUDDY_MCP_CONFIG
grep -rni "undo\|rewind\|restore.*session\|rollback" src/Agent/Web/AgentWebHost.cs src/AgentWebUi/src
grep -rni "last-event-id\|lastEventId" src/Agent src/AgentWebUi/src
```
