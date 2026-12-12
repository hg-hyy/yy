# FreeHand 调研报告核对 + 可落地性分析

- 报告原件：`C:/Users/Administrator/.qwenwork/workspace/2026-12-08/mxdyo3pcw1sr9nle/outputs/FreeHand-仓库调研报告.md`
- 仓库：`D:/github/FreeHand`，HEAD `bbf24cc`（2026-12-03），只读核对，未修改任何文件
- 核对日期：2026-12-08
- 目的：① 判断报告是否可信；② 区分「值得搬」「已有」「不该搬」三档，给出 TestStudio 落点

---

## 0. 结论先行

**报告可信，可以作为设计输入；但不能照搬。**

1. **事实层面**：抽查的量化数据、文件存在性、行号定位、架构断言、否定性断言全部能在 HEAD 上复现。唯一对不上的量化项是 desktop 的文件数/行数（报告 15 文件 1,543 行，可复现口径是 16 文件 1,636 总行 / 1,524 非空行）。几处措辞不精确（重试次数、run_turn 行数、信任范围），都不影响核心结论。
2. **口径问题**：报告混用了 `wc -l`（总行）与 `grep -c .`（非空行），且不声明。同一份报告里 `agent.py` 写 1,720 行（非空行，总行 1,872），而 `runtime/ 5,012 行` 是总行。数字都真实，但不可横向比较。
3. **落地层面**：FreeHand 的**产品哲学与 TestStudio 相反**（单工具、无审批、无沙箱、无 plan mode、默认不压缩），这部分已由 `docs/agent-vs-mainstream-2026-12-07.md` §4.5 裁决不抄。真正值得搬的是它**用极重工程换故障韧性**的那几层：
   - 图片/推理块被 API 拒绝时自愈（**当前 0 实现，优先级最高**）
   - 上下文溢出 → 强制压缩一次再重试（**分类器有、消费点没有**）
   - 无损 calltrace（当前只有三段指纹，无法重建请求字节）
   - 空回复重试、工具结果配对修复、模型可见面治理、人类终端输出隔离

---

## 1. 报告核对结果

### 1.1 完全准确（抽查项）

| 报告断言 | 核对结果 |
|---|---|
| 79 提交，2026-11-17 → 12-03，64 个来自 Zezi Zeng | ✅ 完全一致（其余：Yifan Yang 8、bot 6、Ashiq 1） |
| 285 跟踪文件，169 `.py` / 35 `.js` / 27 `.md` | ✅ 一致 |
| 版本 0.1.1 三处一致 | ✅ `__init__.py` / `agent.py:73` / `pyproject.toml` 一致 |
| MIT、Alpha、macOS+POSIX Linux、arXiv 2612.02442 | ✅ `pyproject.toml` 与 README 一致 |
| Windows 在 `cli.py:1058` 拦截 | ✅ `main()` 中 `sys.platform == "win32"` 拦截，提示 WSL2 |
| `AGENTS.md:17-25` 工程约束、`:33-35` 禁止项 | ✅ 逐字对应 |
| `prompt.md` 7 行约 200 词 | ✅ 7 行 / 202 词 |
| 唯一工具 `bash`，`description` 必填 | ✅ `tool_specs():272`，`TOOLS = tool_specs("root"):320` |
| 全部行号锚点 | ✅ `agent.py` 194/272/795/961/973/1005/1240/1486/1586/1604/1665/1676；`providers.py` 206/780/1128/1483；`session.py:898`；`control.py:196` 全对 |
| 压缩默认关 | ✅ `compaction.py:13` `{"enabled": False, ...}` |
| 故障恢复矩阵 | ✅ 九条分支在 `run_turn` 1710–1800 均可定位 |
| `session.lock` 用 `fcntl.flock` | ✅ `agent.py:1569-1583` |
| `cancel()` 杀进程组 + shutdown socket | ✅ `agent.py:795` `os.killpg` + `sock.shutdown` |
| calltrace `blobs.jsonl` / `requests.jsonl` / sha256 | ✅ `runtime/calltrace.py` 头部注释与实现一致 |
| 会话目录布局 | ✅ `agent.py:10-17` 文件头注释逐项对应 |
| `DEFAULT_CONFIG` 每个键带 `_doc` | ✅ `_doc` 字典在 `agent.py:228`，覆盖各键 |
| 四 Provider / WebSocket steering / `response.steer` | ✅ `providers.py:320-435`；`prompt_cache_key` 用 `session_id` |
| ChatGPT 登录 `dynamic_agent_client` / 1455 / 0600 / 提前 300s | ✅ `runtime/auth.py:35/40/8/42` |
| 快照私有 git + `objects/info/alternates` + 跳过 .gitignore / >1MB / node_modules | ✅ `snapshots.py:7/9/28/140` |
| Web 安全三件套 + 64MB / 4MB / 20000 文件 / SSE 500 环形 + 15s ping | ✅ `server.py:7-12/65/66/64/67`，`control.py:226` |
| hooks 四事件、`pre_bash` 非零拒绝 | ✅ `hooks.py:11/23` |
| MCP 不作为模型工具，走 `freehand mcp` CLI | ✅ `AGENTS.md:23-24`、`mcp.py:1` |
| 测试 134 文件 / 28,034 行 / 1,078 `test_` / 122 个 Python 测试文件 | ✅ 全部精确 |
| `isolated_home` autouse + 清 API key 环境变量 | ✅ `tests/conftest.py:81-89` |
| CI 8 job（含 `runtime-python39`）、SHA-256 分片、无自动重试 | ✅ `ci.yml:20/33/60/89/137/151/161/182`，`conftest.py:37` |
| 50 余个模型内置价目表 | ✅ `PRICING` 57 个条目 |
| 无沙箱、无审批、信任只管 AGENTS.md/skills | ✅ `docs/security.md` 明确 |

### 1.2 口径偏差（数字真实，但需注明统计方式）

| 报告数字 | 复现方式 | 另一口径 |
|---|---|---|
| `agent.py` 1,720 行 | 非空行 `grep -c .` | 总行 1,872 |
| `providers.py` 1,570 | 非空行 | 总行 1,763 |
| `cli.py` 1,128 | 非空行 | 总行 1,217 |
| `ui.py` 2,842 / `tui.py` 1,511 | 非空行 | 总行 3,109 / 1,737 |
| `app.js` 5,633 / `workbench.js` 2,409 | 非空行 | 总行 5,842 / 2,412 |
| `docs/` 1,253 行、11 篇 | 非空行 / `.md` 文件数 | 总行 1,524；另有 16 个 assets |
| Web 前端 18 文件约 14,500 行（JS/CSS/HTML/SVG） | 18 = JS 13 + CSS 4 + HTML 1，14,499 非空行 | SVG 另 5 个，文件总数 24（含 LICENSE） |
| `runtime/` 11 文件 5,012 行 | 10 个 `.py` + `run.sh`，总行 | Python 5,006 行，shell 6 行 |
| `desktop/` 15 文件 1,543 行 | **唯一对不上** | 排除 lock/build 后 16 文件、1,636 总行 / 1,524 非空行 |

> 判断：不影响任何结论，但引用时应说明「非空行」。

### 1.3 措辞不精确（小错）

| 位置 | 报告说法 | 实际 |
|---|---|---|
| §4.4 | 空回复「最多重试 3 次」 | `empty_replies >= 3` 停止，日志写 `(n/2)`、`max_retries=2` ⇒ **3 次尝试 / 2 次重试** |
| §4.1 / §10.2 | `run_turn` 约 170 行 | 1676 起至文件尾前，约 190 行 |
| §6.3 | 信任「只决定一件事」 | 还决定项目级自定义命令 `<repo>/.freehand/commands/*.md` 是否加载（`usercommands.py:6-7,33-37`）；仅用户级始终加载 |
| §8 | 自定义命令表只列 `~/.freehand/commands/*.md` | 遗漏上述项目级目录 |
| §9.1 | 「122 个 Python 测试文件」 | ✅ 对；但 `test_*.py` 只有 115 个，其余是 helper |

**没有发现会影响「FreeHand 是什么 / 怎么工作」这一层结论的硬错误。**

---

## 2. 落地判据

不是「报告里写了什么就搬什么」。用三条判据过滤：

1. **不冲突**：不与已有单一真源、审批/沙箱护城河、已裁决的技术选型冲突。
2. **有症状**：当前代码里能指出具体缺口（grep 无实现 / 有分类无消费点 / 只能靠猜），不是理论风险。
3. **旁路优先**：失败退化为今天的行为，不引入新的主链故障。

已有的去重基线见 `docs/agent-borrowing-backlog-2026-11-16.md` §1 与 `docs/agent-vs-mainstream-2026-12-07.md` §4.5。

---

## 3. 已经落地 / 明确不搬

| FreeHand 设计 | 处置 | 理由与 TestStudio 落点 |
|---|---|---|
| 只给一个 `bash` 工具 | **不搬** | ToolRoutingCatalog 组级挂载 + 审批 + 沙箱是测试域护城河；mainstream §4.5 已裁决 |
| 工具 `description` 必填且给人看 | **已落地** | 措辞风格（5–10 词、举例、难解析命令补充说明）与现有工具描述规范几乎同构，无需再搬 |
| 模型直接编辑 `transcript.json` | **不搬** | `SessionStore.cs` 明确「消息唯一真源 = chat_history.db；`logs/sessions/*.jsonl` 不承诺重放」，三轨真源已移除。更安全的等价物（窗口轮换 + `ContextNoteTools` 读回/检索）已落地 |
| 自动压缩默认关 | **不搬** | 四策略管线 + `CompactionMemoCache` + 每轮相位闸门已做（backlog ①⑤） |
| hooks（用户级、`pre_bash` 可拒） | **已落地且更强** | `AgentHookEngine` 5 事件 + `HookAIFunction.WrapPreservingApproval`（G6，审批在外 hook 在内）；`AgentFactory` 全入口挂接 |
| 环境变量过滤 | **已落地且更强** | `ChildEnvironment` 白名单透传 + TEMP/HOME 重定向进沙箱 |
| 跨会话互斥 | **已落地且更强** | `CrossProcessLease`：TTL + 心跳 + fail-open；FreeHand 的 `flock` 无 TTL，持有者崩溃需人工介入 |
| 内置价目表、未知模型不显示成本 | **已落地** | `ModelPricing` |
| 私有 git 快照库 / worktree 撤销 | **不搬** | G9 §15 已钉死文件级检查点（`Core/Helpers/FileHistory.cs`），git 快照的 `.gitignore`/1MB/依赖目录盲区正是当时不采纳的理由 |
| 三套前端零构建全局脚本 | **不搬** | WPF/Prism + Web 宿主已成型，反向退化无收益 |
| 不支持 Windows | **不搬** | 服务端 net10.0 已可 Linux；TUI 跨平台是既定路线 |
| 「最强/最便宜」benchmark 声明 | **不采信** | 作者自报，仓库只有 Harbor 适配器，无任务集与复现脚本 |

---

## 4. 值得落地（按优先级）

### P0-1：图片 / 推理块被 API 拒绝时自愈 ★最高（已落地，见 §6）

**报告依据**：§4.4，1710–1800 行。图片 400/422/200+错误体 → 剥离全部 `input_image`，留文本说明继续；推理签名失效（换模型后）→ 剥离 reasoning items 继续。

**当前症状**：全仓 grep `invalid_image|image.*reject|reasoning.*signature|thinking.*signature` **0 命中**。TestStudio 是四协议（Responses / Chat / Anthropic / Gemini）+ 多模态（`AgUiMediaMapper.IsDeliverableInline`）+ 支持 `/model` 切换，这三个场景必然出现；现在一次 400 就打断整轮。

**落点**：新增 `Middlewares/RecoveryMiddleware.cs`（或在 `ModelRetry` 的异常分支挂钩），统一跨协议入口。

**硬判据**：
- 只在**错误体命中图片/推理关键词**时剥；不得无条件删 part。
- 剥离后往 transcript 留一条 note（不是静默丢），并写审计日志；用户能在 UI 看到「API 拒了图，已从上下文移除」。
- reasoning 剥离仅在 400 + `signature|encrypted|thinking|reasoning` 命中时；换模型后的加密 reasoning 是关键场景。
- 剥完必须重试一次；仍失败按原错误返回，不能吞。
- **绝不重试安全拒绝**（FreeHand `handle_refusal` 的语义）：拒绝类响应整条丢弃、不换模型重试。

**验收**：fake provider 分别返回图片 400、200+错误体、reasoning 签名 400 → 下一请求无对应 part、有 note、会话未中断；安全拒绝 → 零重试。

### P0-2：上下文溢出 → 强制压缩一次再重试（已落地，见 §6）

**报告依据**：§4.4 1717–1723：overflow + 开压缩 → 强制压一次后重试。

**当前症状**：`ModelRetry` 有 `ModelFailureKind.ContextOverflow`（`ModelRetry.cs:27/125`），但全仓**除测试外无消费点**——分类为不可重试后就直接抛出。压缩住在历史读取侧，本轮不会再来读一次，于是溢出直接结束 turn。

**落点**：`ModelRetry` 的 `ContextOverflow` 分支接 `CompactionProvider.CompactAsync` + 单次重试闸门（复用 `AgentRequestLog.CurrentRunId`，一轮只压一次）。

**硬判据**：
- 只压一次；压缩失败 / 结果不缩小 / 被取消 → 保持原错误，不循环。
- 不改 `ContextOverflow` 的 `Retryable=false` 语义（避免变成无限重试）。
- 复用 backlog ⑤ 的 run 级相位闸门，别让一轮 N 次请求各压一次。
- 旁路失败吞掉，绝不影响主流程。

### P1：无损请求追踪（calltrace）

**报告依据**：§4.6。`blobs.jsonl` 每个值按 sha256 存一次；`requests.jsonl` 只存「非 items 帧 + 前 keep 条 + 新增哈希」；放在模型看不到的 `trace/`。

**当前症状**：`AgentRequestLog` 只记 `InstrHash / ToolSchemaHash / MsgHash` 三段指纹。能判断「前缀变了」，但**无法回答「当时到底发了什么字节」**——缓存没命中、压缩改错、网关改 body 这类问题只能猜。

**落点**：`<logs>/trace/<session>/blobs.jsonl` + `requests.jsonl`，与 `AgentSessionLog` 物理分离。

**硬判据**：
- 不写进 `chat_history.db`、不进会话事件流、不进模型上下文（复刻「模型不可见」）。
- 复用 `PiiRedactor` 与现有 16-hex hash；凭据字段一律不落原文。
- 必须有容量上限与采样开关；默认不影响性能（热路径只算 hash，异步落盘）。
- 提供离线 `rebuild()` 校验：重建的请求 sha256 必须与当时一致。

### P1：空回复重试

**报告依据**：§4.4 1785–1800，最多 3 次尝试，不制造空 assistant 轮。

**当前症状**：全仓 grep「空回复 / empty reply」0 命中。模型返回空文本且无工具调用时，本轮直接结束或留下空轮。

**落点**：`AgentService` 模型返回出口。

**硬判据**：3 次尝试上限；trace 记每次尝试；**不往历史写空 assistant**；到上限返回明确错误而不是空结果。

### P2：工具调用/结果配对修复（崩溃续跑）

**报告依据**：§4.4 `repair_tool_pairs()`，崩溃/中断后给未完成 tool call 补结果，保证 transcript 结构合法。

**当前症状**：`ToolEffectStore` 解决的是**幂等/副作用**（intent→outcome→回放），不是**结构合法性**。两者判据必须分开。

**落点**：`VectorChatHistoryProvider` 读历史时做结构修复。

**硬判据**：
- 只补**占位结果**（如「已中断，状态未知」），绝不重跑副作用工具。
- 修复后写一条审计事件；不得静默改写真源。
- 与 `ToolEffectStore` 的三种命中语义（有结果回放 / 被拦如实说 / 只有 intent 先核实）保持一致，不能互相覆盖。

### P2：模型可见面治理

**报告依据**：§10.3 + `AGENTS.md:31-32`：prompt、工具描述、状态行、首消息 context block 视为公共 API，改动必须先问。

**当前症状**：`StabilityOrderTests` 只钉稳定块顺序，没有覆盖四处的整体指纹。

**落点**：docs 写条款 + 测试对四处内容取 hash 黄金文件；变更需显式更新黄金文件并在 PR 说明。

### P2：人类终端输出默认不进模型上下文

**报告依据**：§7.4 Workbench Terminal：独立 PTY，输出**不会**自动进模型上下文。

**当前症状**：`RunShellCommand` 的工具结果会进模型；人类侧终端与之共用通道时容易把整屏日志喂进上下文。

**落点**：Explorer / 终端面板加「选中输出 → 加入对话」显式动作，默认隔离。

### P3：SSE seq + Last-Event-ID 回放

**报告依据**：§7.2，事件带 `seq`，断线从 500 条环形缓冲回放，15s ping 保活。

**当前症状**：`AgentWebHost` 用 `Channel<AgentStreamFrame>` 直推，断线即丢；AG-UI 中断恢复靠 409 + 显式 resume，没有通用重放。

**落点**：500 条环形缓冲 + `Last-Event-ID`。

**硬判据**：审批请求事件不得回放（否则陈旧 approval id 重放会误放行）；回放事件必须带 `seq` 且与 interrupt/resume 的 409 语义兼容。

### P3：配置即文档

**报告依据**：§6.2 / §10.3，`DEFAULT_CONFIG._doc` + `docs/config.md` 展开。

**当前症状**：TestStudio 设置模型无等价自解释字段，配置语义散落在文档与代码注释。

**落点**：给 `AiModelLimits` / 设置模型补 `_doc` 元数据，生成配置参考页。小改动、低风险。

### P3：MCP 元工具模式（仅作可选）

**报告依据**：§8，不为 MCP 增加工具，模型用 `freehand mcp tools/call` 命令。

**处置**：TestStudio 已有组级工具挂载 + 只读 MCP server/client，**不改默认**。仅当工具 schema 占比（mainstream §4.6 目标 <15%）仍超标时，考虑把 MCP 发现/调用收成一个元工具。

---

## 5. 实施顺序建议

```
① P0-1 图片/推理自愈   ← 独立中间件，失败可退化为今天行为
② P0-2 溢出压缩重试   ← 只加消费点，不动分类器语义
③ P1   calltrace      ← 纯旁路，为后续所有优化提供证据
④ P1   空回复重试
⑤ P2   配对修复 / 可见面治理 / 终端隔离
⑥ P3   SSE 回放 / 配置即文档
```

**共同纪律**：每一条都要负向验证（故意破坏判据 → 测试红）+ 全量测试 + `build.bat -strict -nopause` 零警告；旁路失败一律吞掉，绝不影响主流程。

---

## 6. 落地记录（2026-12-08 当日完成）

两个 P0 缺口已补齐，改动如下：

| 缺口 | 实现 | 落点 |
|---|---|---|
| 图片/推理块被拒自愈 | `ModelRecovery`（纯判据 + 剥内容 + 留 note）接入 `ModelRetry` 的非流式与流式两条路径 | `src/Agent/Middlewares/ModelRecovery.cs`、`ModelRetry.cs` |
| 溢出 → 强制压缩一次再重试 | `OverflowCompaction` 接 `AgentFactory` 里同一条四策略压缩管线；递归闸门 + 不缩小不重试 | `ModelRecovery.cs`、`AgentFactory.cs:1056` |

关键判据：
- **安全拒绝零重试**：`IsSafetyRefusal` 先于图片/推理判据，`content filter` 含空格形态也已覆盖；命中即整条丢弃、不改上下文、不换模型。
- **剥内容必留 note**：模型可见的 `[端点已拒绝图片]` / `[端点已拒绝推理块]`，避免静默丢失；`MessageId`/`AuthorName` 原样保留（工具配对与审计要关联）。
- **不缩小不重试**：比较消息数与文本字符数；摘要服务抛错/取消/未注册一律吞掉，原始溢出错误原样冒出。
- **递归闸门**：摘要用的 chatClient 自己也挂了重试中间件，`AsyncLocal bool` 挡住二次进入，否则无限递归。
- **流式吐过字就不恢复**：与非流式「已吐 chunk 不重试」同口径，避免用户看到重复半句话。

测试与门禁：
- 新增 `Tests/StudioTest/ModelRecoveryTests.cs` 26 条（判据、剥内容保身份、非流式/流式恢复、安全拒绝、压不动/压失败/递归、生产接线契约）。
- 顺带补了一个既有分类缺口：`OverflowPattern` 原来不认 `context length exceeded`，这类错误被 `400` 抢先判成 `BadRequest`；现已补入。
- 负向验证四次：移除安全判据 → 2 红；移除图片判据 → 6 红；移除溢出恢复 → 2 红；移除生产注册 → 接线护栏 1 红。全部还原重编。
- 相关类 71/71；**全量 3,379 / 0 failed**（8 skipped）；`build.bat -strict -nopause` **0 warning / 0 error**。

## 7. 一句话收尾

FreeHand 最值得学的不是「只给一把 bash」，而是**把「坏了以后怎么继续」做到极致**——TestStudio 已经有审批、沙箱、plan mode、四协议这些它刻意不做的能力，缺的正是这层韧性。搬恢复，不搬哲学。

---

> **后续（2026-12-08）**：Web UI / TUI 的专项借鉴评估见 `freehand-webui-tui-borrowing-2026-12-08.md`。
> 该文核对了 Web 前端（SSE 回放、时间线、建议、分帧渲染、零依赖终端）与 TUI（就地模态、单读者、footer 降级），
> 结论是三个 P0 缺口：Web/TUI 缺少已实现的 `FileHistory` 回退入口、`Last-Event-ID` 生产链路没接线。
