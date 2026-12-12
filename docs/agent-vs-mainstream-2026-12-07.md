# TestStudio Agent 与主流 Agent 对比：差异、短板与优化方案

> 日期：2026-12-07　｜　基线：本仓工作树（含未提交改动）+ `docs/agent-implementation-deep-dive-2026-12-07.md`
> 对标对象：Claude Code、OpenAI Codex、Google Antigravity、Pi、OpenCode、ZCode
> 口径：只比"Agent 产品形态与运行时工程"，不比模型能力；竞品信息取自 2026-12 公开文档与官方页面，可能滞后，**以官方为准**。
> 方法：先用本仓代码与内部评估文档确认"我们实际有什么"，再逐项对照竞品的**机制**（不是功能名），最后按"影响面 × 改造成本"排序。

---

## 0. 结论摘要

1. **TestStudio 不是"通用编码 Agent"，而是"垂直测试 Agent 平台"。** 拿它和 Claude Code/Codex 比"写代码"，结论必然是全面落后；但比"驱动真实系统做验证、留下可审计证据"，它的工具深度（221 个工具候选、浏览器/测试执行/SOS/电气）和审批账本明显更强。**对比的目的不是补齐所有功能，而是识别哪 3 个短板会阻止它进入企业采购短名单。**
2. **最大的形态差异是"同步对话" vs "任务/异步"。** Antigravity 用 Manager 表面并行管理多个 Agent，Codex 有云端任务，ZCode 有目标模式 + 闲时任务，Claude Code 有后台 Agent/Agent Teams；TestStudio 仍以"一轮对话"为中心，长任务靠子 Agent 与后台作业零散承接，没有统一的任务面板与恢复语义（`AgentService` 的外循环只处理审批/插话/续写）。
3. **最大的安全差异是"审批兜底" vs "沙箱先行"。** Codex 用 read-only/workspace-write/danger-full-access 三档 + OS 级沙箱，Claude Code 提供 OS 级沙箱与权限模式；TestStudio 的沙箱只有 Windows Job Object 的进程收容，**没有文件系统与网络隔离**（`SandboxPolicy.AllowsWrite` 零调用），安全几乎全压在审批管线上，且审批执行点还有缺口（`RunInTerminal` 未包审批）。
4. **最大的成本差异是"工具 schema 常驻" vs "两段式工具检索"。** Claude Code 有 ToolSearch，ZCode 用"名字 + 一行描述常驻、按需取完整 schema"，Pi 用 toolsAdded/toolsRemoved 增量声明；TestStudio 只做到"组级挂载 + LRU 上限 28"，常驻核心仍发全量 schema（实测占每轮输入约 27%）。
5. **最大的生态差异是"封闭工具集" vs "可编程 harness"。** Claude Code 有 hooks/skills/plugins/MCP/Agent SDK，Codex 有 hooks/AGENTS.md/MCP/多端，ZCode 有 plugin/skill/MCP/hooks/bot channel，Pi 有 extensions/RPC/SDK；TestStudio 只有 MCP **客户端**、技能与子 Agent 定义；hooks 已有引擎但只接在控制台、且只观察不阻断；没有 MCP server 端、没有公开 SDK/RPC，外部很难"改造它"而不是"使用它"。
6. **可观测与评测是 TestStudio 的隐藏优势**：TokenMeter、TurnTrace(OTLP)、会话事件日志、死信、效果账本、10 指标评测（`Eval/AgentMetrics.cs:163`）。六家里只有 Claude Code/Codex 在"产品成本可见性"上接近，开源侧普遍更弱。**这条要守住并产品化，而不是继续埋在代码里。**
7. **优化的正确顺序不是"补功能"，而是"补边界"**：先把安全执行点收口、把沙箱做成真隔离、把任务变成一等公民，再谈 hooks/MCP server/插件市场。否则功能越多，审批疲劳与维护成本越先压垮产品。

---

## 1. 对比口径与六个对象

### 1.1 六个对象各自代表什么

| 产品 | 形态 | 核心机制（我们该学的） | 不该照搬的 |
|---|---|---|---|
| **Claude Code** | CLI + IDE + Web/云 + Agent SDK | 子 Agent（frontmatter 即工具/模型/权限/工作区隔离）+ Skills 渐进披露 + Hooks + 权限模式 + OS 沙箱 + ToolSearch + 检查点回退 + Agent Teams | 子 Agent 描述 15k token 告警线、强绑定 Anthropic 模型 |
| **Codex** | CLI + IDE + 桌面 App + Web 云任务 + SDK | 三档沙箱（read-only/workspace-write/danger-full-access）+ 审批策略 + AGENTS.md 分层 + 云任务 + hooks | 以"改代码"为中心的单人工作流 |
| **Antigravity** | Agent-first IDE + Manager 表面 | Artifacts（任务清单/实现计划/走查/截图/录屏）+ 多 Agent 并行管理 + 浏览器控制 + 知识库沉淀 + 对 Artifact 直接评论反馈 | 高自治、低审批的默认值；免费预览的额度策略 |
| **Pi** | 极简终端 harness（交互/print/JSON/RPC/SDK） | 极小核心 + 扩展即能力（子 Agent/计划模式/权限门/沙箱都是扩展）+ 会话树 + steer/follow-up + 多 Provider | "无审批、无沙箱"的极简默认；适合个人，不适合企业 |
| **OpenCode** | 终端 TUI + client/server HTTP API | Agent 定义（mode/permissions/model/steps）+ 子会话后台运行 + 权限规则（action/resource/effect，last-match-wins）+ 205 个 API 操作 + LSP/插件/技能 | 终端优先，UI 资产弱 |
| **ZCode** | 桌面 ADE（GUI） | 目标模式（每轮校验、未达成续跑）+ 子智能体 + 动态工作流 + 浏览器/电脑控制 + Memory + 闲时任务 + Plugin/Skill/MCP/Hooks + 多端 Remote/Bot | computer use 的安全面；以 GLM 系列为主 |

> 这六家可以分成三类：**通用编码 CLI**（Claude Code/Codex/Pi/OpenCode）、**Agent-first IDE**（Antigravity）、**垂直整合的桌面 ADE**（ZCode）。TestStudio 最像的是 ZCode 的形态 + Antigravity 的"多 Agent 管理"野心，但内核更偏"测试执行系统"。

### 1.2 能力矩阵 A：形态与自主性

图例：● 原生具备　◐ 部分/需扩展　○ 不具备

| 维度 | TestStudio | Claude Code | Codex | Antigravity | Pi | OpenCode | ZCode |
|---|---|---|---|---|---|---|---|
| 终端/CLI | ●（`--tui/--cli`） | ● | ● | ◐（CLI 单独产品） | ● | ● | ◐（桌面为主） |
| 桌面 GUI | ●（WPF） | ◐（桌面 App） | ●（App） | ● | ○ | ◐（桌面插件） | ● |
| IDE 集成 | ○ | ● | ● | ●（VS Code 派生） | ○ | ◐ | ○ |
| Web/远程 | ●（自托管 SSE/AG-UI） | ●（云会话） | ●（云任务） | ● | ○ | ●（server API） | ●（Remote） |
| 移动/IM 入口 | ○ | ◐（云/协作） | ◐（ChatGPT） | ○ | ○ | ○ | ●（微信/飞书 Bot） |
| 异步任务面板 | ○ | ●（后台 Agent/Teams） | ●（云任务） | ●（Manager/Inbox） | ◐（steer） | ●（child session 后台） | ●（目标模式/闲时任务） |
| 多 Agent 并行 | ◐（子 Agent，深度 2） | ●（Teams） | ◐（云任务并行） | ●（多工作区并行） | ○（扩展实现） | ●（子会话后台） | ●（子智能体） |
| 工作区隔离（worktree） | ○ | ●（`isolation: worktree`） | ◐（沙箱内写） | ◐ | ◐（扩展） | ●（worktree API） | ◐ |
| 可被外部编排（A2A/MCP/SDK） | ◐（A2A 服务端，无 MCP server/SDK） | ●（Agent SDK） | ●（SDK/云 API） | ●（SDK） | ●（RPC/SDK） | ●（HTTP API） | ◐（Remote/Bot） |

### 1.3 能力矩阵 B：运行时与工程能力

| 维度 | TestStudio | Claude Code | Codex | Antigravity | Pi | OpenCode | ZCode |
|---|---|---|---|---|---|---|---|
| 工具规模 | ●（221 候选/180 目录） | ◐（核心工具 + MCP） | ◐（核心工具 + MCP） | ◐ | ○（极小核心） | ◐ | ◐ |
| 工具按需加载 | ◐（组级 + LRU 28） | ●（ToolSearch） | ◐ | ◐ | ●（增量声明） | ◐ | ●（ToolSearch） |
| 技能渐进披露 | ●（SKILL.md + 三级） | ● | ◐ | ◐ | ● | ● | ● |
| Hooks | ○ | ● | ● | ◐ | ●（扩展事件） | ●（插件） | ● |
| MCP 客户端 | ● | ● | ● | ● | ●（+Codemode） | ● | ● |
| MCP 服务端 | ○ | ◐ | ◐ | ○ | ○ | ◐ | ○ |
| 生命周期/审批 | ●（六段策略管线） | ●（权限模式 + 规则） | ●（三档 + 审批策略） | ◐（确认） | ○（扩展） | ●（规则引擎） | ●（安全确认） |
| 真沙箱（FS/网络） | ○（仅进程收容） | ●（Seatbelt/bubblewrap） | ●（Seatbelt/Landlock/Windows） | ◐ | ○（扩展） | ◐ | ◐ |
| 上下文压缩 | ●（token 预算 + 四段压缩） | ●（auto-compact） | ● | ● | ●（可定制） | ●（compact API） | ●（1M 上下文 + 压缩） |
| Prompt 缓存工程 | ●（Provider 按频率排序） | ●（cache TTL 可配） | ◐ | ◐ | ◐ | ◐ | ●（static/dynamic/perTurn） |
| 会话树/分叉 | ● | ●（checkpoint/rewind） | ◐（resume） | ◐ | ●（tree） | ●（fork API） | ◐ |
| 代码/文件回退 | ○（会话可回退，文件不可） | ●（checkpoint） | ◐（patch 可回滚） | ◐ | ◐（git） | ●（worktree/fork） | ◐ |
| 长期记忆 | ●（工作记忆/常驻答案/RAG） | ●（memory scope） | ◐（AGENTS.md） | ●（知识库） | ◐（扩展） | ◐ | ●（Memory） |
| 评测/回归 | ●（10 指标 + 3 次重复） | ◐（内部 eval 能力） | ◐ | ◐ | ○ | ◐ | ◐ |
| 成本计量 | ●（token/费用/缓存） | ● | ● | ◐ | ◐ | ◐ | ●（用量统计） |
| 跨平台 | ○（Windows-only） | ● | ● | ● | ● | ● | ●（macOS 优先） |
| 开源/可改造 | ○（私有） | ○ | ◐（CLI 开源） | ○ | ● | ● | ○ |

> 矩阵读法：**TestStudio 的 ● 集中在"测试域工具、审批账本、上下文预算、评测"；○ 集中在"沙箱、hooks、SDK/MCP server、跨平台、任务形态"。** 这正是优化方案要打的点。

---

## 2. 差异与短板（按影响面排序）

### D1 形态：同步对话为中心，任务不是一等公民

**对比事实**：Antigravity 的 Manager 表面把"多 Agent、多工作区、收件箱"做成主界面；Codex 把长任务放云端并可并行；ZCode 的目标模式每轮自动校验、未达成续跑；Claude Code 有后台 Agent 与 Agent Teams；OpenCode 的子会话默认后台运行，父级收到报告。

**TestStudio 现状**：Web 端有 run 注册表与断线回放（`/v1/runs`、`/v1/runs/resumable`），桌面端仍是"聊天 + 审批弹窗"；子 Agent 有异步 `StartSubAgent`（`SubAgentTools.cs:115`），但任务快照是静态表 + 进程内缓存（`SubAgentHost.cs:135-158`），没有统一的"任务中心"；goal 只有轮次预算，没有"每轮校验未达成就续跑"的回路（`AgentService.cs:1368-1375`）。

**后果**：长任务（整套回归、批量生成、跨环境验证）在桌面端表现为"对话停在那里"；用户不敢离开，也无法同时推进多件事。这是企业用户从"试用"走向"日常"的最大摩擦。

**优先级**：P1（体验），但它是 P0 级商业问题——它决定产品能不能从"助手"变成"同事"。

### D2 安全：审批兜底，而不是沙箱先行

**对比事实**：Codex 的三档沙箱把"能写哪、能不能联网"变成执行前约束；Claude Code 提供 OS 级沙箱与多种权限模式；OpenCode 把权限规则做成 `{action, resource, effect}` 的 last-match-wins 引擎；ZCode 对关键命令/文件修改/高权限操作统一确认。

**TestStudio 现状**：有同类甚至更细的审批管线（红线 → 规则表 → 本地只读授权 → 两阶段分类器 → Auto → 人工），但**执行前隔离几乎为零**：Job Object 只收容进程树，`SandboxPolicy.AllowsWrite` 零调用，`run_shell` 不挂 Job、不套环境白名单；并且 `RunInTerminal` 没包审批，内容红线不会执行（`AgentFactoryTools.cs:178-182`）。

**后果**：安全能力全押在"模型会不会申请、用户会不会看清"上；一旦 Auto 或无人值守，风险直接落到真实桌面/服务器。这也是 TestStudio 不敢做"全自治长任务"的根本原因。

**优先级**：P0。

### D3 工具经济：组级挂载，缺"名字层"

**对比事实**：Claude Code 的 ToolSearch 让常驻只发工具名/摘要，需要时取 schema；ZCode 同样两段式；Pi 用增量声明，不每轮重发全量。TestStudio 做到 22 个常驻 + 20 个意图组 + 4 个条件组 + LRU 28，但**常驻核心仍发全量 schema**，`toolSchemaDelta=false` 自陈"每轮仍发全量"（`AgentWebHost.cs:487-489`）。

**后果**：工具越多，固定前缀越贵；为了省 token 只能"少挂工具"，又造成"能力消失"（仓库里 `RequestTools/FindTools` 常驻就是补丁）。这是"工具丰富"与"成本可控"的结构性矛盾。

**优先级**：P1（成本/能力双杀），但改动集中、收益可测（schema 占比 27% → <10%）。

### D4 扩展性：只能"用"，很难"改造"

**对比事实**：Claude Code 的 hooks 可在工具前后注入策略/审计/通知，plugins 可分发 Agent/Skill/Hook/MCP；Codex 有 hooks；ZCode 有 plugin/skill/hooks；Pi 把子 Agent/计划模式/权限门/沙箱都做成扩展；OpenCode 有插件与 205 个 HTTP 操作。

**TestStudio 现状**：能力以 C# 编译进产品：工具是静态方法 + 反射，技能/子 Agent 是 md，MCP 只有客户端。
hooks 有 `Core/Services/AgentHookEngine.cs`（5 事件、`agent-hooks.json`、shell 命令、fail-safe），但**只接在控制台**且**只观察不阻断**；
没有插件包格式、没有公开 SDK/RPC（外部只能走 A2A 或 CLI）。

**后果**：客户想加"我们公司的发布流程/合规检查/私有系统工具"，只能改源码或写技能脚本；生态无法外溢，产品团队永远是最小瓶颈。

**优先级**：P1（生态），先做 hooks 的 ROI 最高。

### D5 多 Agent：有"委派"，缺"协作"

**对比事实**：Claude Code 有 Agent Teams + 跨会话消息 + 后台 Agent；OpenCode 子会话独立后台、父级收报告；Antigravity 多工作区并行 + Inbox；ZCode 子智能体 + 动态工作流。

**TestStudio 现状**：子 Agent 定义即权限（md frontmatter 的 `tools` 必填）、父池 ∩ 定义、深度 2、`MaxTurns` 硬闸、每 Agent 一把串行闸（`SubAgentHost.cs:160-172`）、任务快照持久化到 `subagent-tasks.json`。这些约束很稳，但**没有并行编排、没有 Agent 间消息、没有团队级共享任务板**；共享工作区是黑板，不是协作协议。

**后果**：复杂任务只能"主 Agent 串行派活"，无法"研究/实现/验证三路并行"；长任务的总时延被最慢的子任务串行放大。

**优先级**：P1（能力），依赖 D1 的任务模型。

### D6 上下文与记忆：预算很强，"可编辑/可学习"较弱

**对比事实**：Antigravity 把 Agent 的行动与反馈沉淀成知识库；Claude Code 有 memory scope 与 CLAUDE.md 分层；Pi 把上下文管理（压缩、动态注入）开放给扩展；ZCode 有 Memory + 1M 上下文。

**TestStudio 现状**：token 预算、四段压缩、轮换笔记、常驻答案（mental model）、RAG、AGENTS.md/SOP 分层都很扎实，**但上下文是"只读注入"**：模型不能主动修剪/重写历史（只能靠压缩），也不能把"这次怎么修好的"沉淀成可复用的知识条目（只有 working memory 与 mental model 的窄口径）。

**后果**：同类问题第二次出现时，仍然从零推理；"经验"留在日志里，不在下一次的上下文里。

**优先级**：P2（长期价值），可与评测/知识库一起做。

### D7 分发与跨平台：Windows-only 的重资产

**对比事实**：六家全部跨平台；Codex/Pi/OpenCode 是单二进制或 npm，Claude Code/Antigravity 有 IDE 扩展与云入口，ZCode 桌面 + 多端。

**TestStudio 现状**：WPF + .NET 10 + Windows Job Object P/Invoke + WPF 审批通道；TUI 已能跑（`AgentHost --tui`），但依赖链仍绑 Windows；仓库自己的评估是"拆 Windows 依赖 4~7 周"（`docs/tui-assessment-2026-12-06.md`）。

**后果**：Linux CI/容器、macOS 研发机、客户私有云都进不来；Web 宿主是唯一跨平台出口，但安装仍重（.NET + 数万行技能资产）。

**优先级**：P2（市场），但有明确的低成本路径：先容器化 Web 宿主，再拆内核平台抽象。

### D8 可观测与评测：优势项，但要防"只在内网可用"

**对比事实**：多数开源 harness 只有日志与 token 计数；Claude Code/Codex 有 usage/cost 视图；Antigravity 用 Artifacts 让"验证过程"可见。

**TestStudio 现状**：TokenMeter/TurnTrace/会话日志/死信/效果账本/10 指标评测 + 3,110 条测试用例 + 96 个 `verify-*` 夹具——这套东西比六家中的大多数都完整。但它是"开发者可见"的：没有面向客户的质量看板，也没有"每次发版自动跑 golden set"的闭环。

**后果**：优势没有被产品化，销售讲不出来；同时评测口径变化时无人察觉（`EvalEnv` 只覆盖 5 项指纹）。

**优先级**：P2（商业化），但投入小、差异化强。

---

## 3. 问题清单（P0/P1/P2）

> 只列"有代码或文档证据、且对照竞品确实构成短板"的项；已在 `docs/agent-gap-assessment-2026-12-04.md` 修复的 17 项不重复。

| ID | 问题 | 证据 | 影响 | 对标做法 | 建议 | 级别 |
|---|---|---|---|---|---|---|
| G1 | 执行类工具审批不一致：**`RunInTerminal` 注册时没包 `ApprovalRequiredAIFunction`**（其余三个命令工具都包了；红线名单里也都有它们，所以问题不在名单） | `src/Agent/Tools/AgentFactoryTools.cs:179`（裸 `AIFunctionFactory.Create`）vs `:148/160/164`（已包）；`ToolAccessPolicy.cs:62/64`（名单已含） | `RunInTerminal` 的命令完全绕过红线与审批 | Codex 沙箱先行；Claude 权限模式 | 注册点包审批 + 只弹危险命令（2026-12-07 已落地） | P0 |
| G2 | 沙箱无文件系统/网络隔离，`AllowsWrite` 零调用 | `SandboxPolicy.cs:77`；`JobObjectSandbox.cs:181-198` | 不敢无人值守 | Codex 三档沙箱；Claude Seatbelt/bubblewrap | 接入 AppContainer/受限令牌或 WSL 后端；写白名单 + 网络 allowlist | P0 |
| G3 | Auto 语义不一致：子 Agent 全量放行；且**不可逆名单里的工具名大多已不存在**（SOS 22→8 合并），主 Agent 也漏 | `AgentFactory.cs:823-831`（子，`AllToolsAutoApprovalRule`）vs `:1928-1934`（主，`IrreversibleAwareAutoApproval`）；`ToolAccessPolicy.cs` 名单 vs `AgentFactoryTools.GetSosTools()` 现名 | 子 Agent 可执行不可逆操作；主 Agent 的 `SosModify(delete)` 也被 Auto 放行 | Claude 子 Agent 继承权限规则 | 子 Agent 复用 `IrreversibleAwareAutoApproval` + 名单对齐现名/动作级（2026-12-07 已落地） | P0 |
| G4 | 只读缓存键不含会话 | `ReadOnlyCallCache.cs:287-288` | 多租户下跨会话读取 | OpenCode 子会话隔离 | 键加 session/tenant（2026-12-07 已落地：`AgentSessionScope.Effective` 前缀）；容量按会话配额**未做** | P1 |
| G5 | 无任务中心/统一恢复语义 | Web 有 `/v1/runs` + `BackgroundJobService`（持久、并发 4）；桌面有 `BackgroundTask`+`BackgroundTaskButton`（**只有界面任务**），持久作业在桌面**不可见**；子 Agent 快照进程内 | 长任务不可离开；"派出去的活跑完了"桌面看不到 | Antigravity Manager；Codex 云任务 | `TasksView` 任务中心（**2026-12-07 已落地**，两套任务合并）；断点恢复、子 Agent 内部进度、跨进程取消**未做** | P1 |
| G6 | hooks **覆盖不足**（不是"没有"）：引擎已有但只接控制台、只回显不阻断、硬编码 shell | `Core/Services/AgentHookEngine.cs`；调用方仅 `AgentConsoleViewModel.cs`；`RunAsync` 无 deny 语义 | 企业策略/审计只能在控制台生效；Linux 上 hook 全失败 | Claude/Codex/ZCode hooks | 接主链 + `exit 2` deny + 事件补到 8 个 + 跨平台（**2026-12-07 已落地**）；hook 仍在审批**之后** | P1 |
| G7 | ~~无两段式 ToolSearch，常驻全量 schema~~ → **部分成立**：两段式已有（`ToolRoutingState`），错的是对外声明 | `ToolRoutingCatalog.AlwaysOn`（22 个常驻）+ `MatchGroups`/`IntentLexicon` + `FindTools`/`RequestTools`/`DropTools`；**实测 176 个工具每轮只发 22~39 个**；`AgentWebHost.BuildMeta().notes` 却写"每轮仍发全量" | 声明与实际不符 ⇒ 客户端按 176 份估成本（高估 4~8 倍）；让人以为没有工具治理 | Claude ToolSearch；ZCode 名字层 | 修声明 + 加 `tool_schema_chars_avg`（**2026-12-07 已落地**）；跨请求复用做不到（端点无状态） | P1 |
| G8 | 无 MCP server / 公开 SDK/RPC | `McpCli.cs` 仅**客户端**（装别人的 server）；A2A 已有但只开放 2 个只读 skill | MCP 客户端（Cursor/Claude Desktop/Cline）接不进来 | A2A 已有；Claude/Codex SDK | **只读 MCP server 已落地**（`mcp-serve`，stdio，5 个零副作用工具，**2026-12-07**）；写工具与 HTTP 传输未做 | P1 |
| G9 | 无 worktree/文件级回退（**最终判定：不做 worktree**——默认从远端分支切、AI 看到的不是用户当前内容；LibGit2Sharp 只能识别不能创建；本产品无并行抢工作区场景） | `create_file`/`WriteJsonFile` 是裸 `File.WriteAllText`，零备份 | 改坏了只能手工恢复 | Claude checkpoint；OpenCode worktree | 覆盖写前自动留底 + `ListFileHistory`/`RestoreFileVersion`（**2026-12-08 已落地**）；按会话回退、UI 入口、`Prune` 接入未做 | P1 |
| G10 | goal 只有预算，无"每轮校验续跑"（**原设计刻意不续跑**，理由是无人值守会失控） | `AgentGoalStore` 类注释明写取舍；`AgentService` 只有轮次预算 | 长任务停在半路，用户每段都要手动点继续 | ZCode `/goal` | 验收条件 + 五道闸的自动续跑（**2026-12-07 已落地**）；目标 TTL、机检型验收未做 | P1 |
| G11 | 无 IDE 集成/内联 diff | 仅 WPF/Web | 研发不愿切换 | Claude/Codex/Antigravity | VS Code 扩展走 Web API/AG-UI | P2 |
| G12 | 无插件包格式与市场 | 技能/子 Agent 只有本地目录 | 生态无法分发 | Claude plugins；Pi packages | 定义 `.tspkg`（manifest + 权限 + 签名） | P2 |
| G13 | 跨平台依赖 Windows | 13 个工程仍 `net10.0-windows`（WPF 各模块 + Shared）；**5 个已是 `net10.0`**（Core/Tools/Agent/AgentHost/ProtocolKit） | UI 与平台服务绑 Windows | 六家全跨平台 | 先 Docker 化 Web 宿主，再抽 `IPlatformSandbox` | P2 |
| G14 | 评测未产品化（**机制齐了，出口没有**） | 10 指标 + 三态 + 环境指纹 + `EvalBaselineStore.Record`（含"回归不覆盖基线"）都在，但 `RunAsync` 不落盘、`Record` **只被门禁调用**、`/eval` 只能跑不能看 | 优势讲不出来；升级前后只能靠日志碰运气 | Antigravity Artifacts | 报告存档 + 基线接线 + `/eval history|status|baseline`（**2026-12-08 已落地**）；Web 端点与页面未做 | P2 |
| G15 | 配置面 `logs/*.txt` 未进统一校验；**且已校验的 9 个里 7 个键是错的** | `AgentTuning.cs` 旧表：`continuation` 写 `limit`（实为 `auto`）、`tool-retry` 写 `attempts`（实为 `delays`/`mutating`）、`sandbox` 写 `on/off`（实为 `enforce/roots/memory`…）、`plan-policy` 是自由文本被当 key=value、`model-prices` 键是模型前缀 | 调参不生效；**假告警训练用户忽略全部 warning** | 竞品单配置文件 | 按 parser 重建 22 个文件的表 + 双向门禁（**2026-12-07 已落地**）；迁 json 未做 | P2 |

---

## 4. 优化方案

### 4.1 先定三个战略赌注

不要按"六家有什么就补什么"排期。TestStudio 的护城河是**"在真实系统上做可验证的测试"**，所以只押三件事：

1. **测试域自治闭环**：沙箱 + 可验证证据（截图/录屏/DOM 快照/断言结果）+ 失败自愈 + 可回退。目标：让"跑一整套回归"从"人盯着"变成"提交任务后回来看报告"。
2. **可编排性**：A2A（已有）+ MCP server（缺）+ SDK/RPC（缺）。目标：让别的 Agent/CI/平台能把 TestStudio 当成一个"测试能力节点"调用，而不是一个只能人用的桌面应用。
3. **工程可信度**：评测、成本、审计、权限。目标：把已有的 10 指标/账本/审批做成客户可见的"可信 AI 测试"卖点。

### 4.2 H0（0–2 周）：安全与配置收口（不改架构）

| # | 动作 | 具体改法 | 验收 |
|---|---|---|---|
| 1 | 执行能力统一声明 | 新增 `ToolCapability`（`NeedsApproval` / `ContentChecked` / `Sandboxed` / `Irreversible`），注册工具时声明；`RunInTerminal`、`run_shell` 纳入 | `verify-tool-approval` 新增 6 条：红线命令经每个入口都被拒 |
| 2 | 子 Agent Auto 对齐 | `CreateSubAgent` 改用 `IrreversibleAwareAutoApproval` | 子 Agent 声明 `SosDelete` 时 Auto 仍弹窗 |
| 3 | 沙箱缺口显式化 | 写工具执行前调用 `AllowsWrite`；`run_shell` 挂 Job Object + `ChildEnvironment` | 写工作区外路径被拒；`run_shell` 进程在 Job 内（可用 `IsProcessInJob` 断言） |
| 4 | 只读缓存加会话维度 | `KeyOf` 加 `AgentSessionScope.Effective`；跨会话不命中 | 两会话同参数读文件不共享缓存 |
| 5 | 配置收敛第一刀 | 4 个新 txt（browser-codrive/test-exec/local-exec/browser-engine）纳入 `AgentTuning` 审计 | 写非法键启动即告警 |
| 6 | 默认成本闸 | `MaxCostMicros` 默认按模型单价给一个保守值，UI 可改 | 超预算触发 `BudgetExhausted`（成本类）并提示 |

> 这一批全部是"收口"，不改产品形态，风险低，但能消掉三个 P0。

### 4.3 H1（1–2 月）：任务化 + 工具经济 + hooks

| # | 动作 | 设计要点 | 验收 |
|---|---|---|---|
| 7 | **任务模型** | 把"一次 run"升级为 `Task{id, goal, status, artifacts, approvals, cost}`；复用 `AgentSessionLog`（事件）、`WorkflowCheckpointJournal`（断点）、`BackgroundJobService`（后台） | 桌面/Web 都能看到任务列表；关掉客户端后任务继续，回来能续看 |
| 8 | **任务面板** | 桌面加"任务"页签；Web 加 `/v1/tasks`；展示状态/耗时/成本/待审批/产物 | 两个以上任务并行时互不阻塞；审批从任务卡片直接处理 |
| 9 | **ToolSearch 两段式** | 常驻只发 `name + 一行描述`；新增 `GetToolSchema(names)`；`FindTools` 升级为语义/关键词检索 | 工具 schema token 占比从 27% 降到 <10%；工具调用准确率不降（用 Eval 对比） |
| 10 | **Hooks** | 4 个事件 + 脚本/内置两种 handler + 超时/失败策略（fail-open/closed 可配）；先用于审计与通知 | 企业可在不改源码的情况下记录每次工具调用/阻断危险命令 |
| 11 | **goal 验收器** | 目标定义里加 `acceptance`（命令/断言/评测用例）；每轮结束跑一次，不通过且未超预算则续跑 | 给出"目标未达成"的具体原因，而不是笼统继续 |
| 12 | **worktree 快照** | 任务开始 `git worktree add`，结束按策略保留/删除；与 `ToolEffectStore` 联动 | 任务失败可一键回到开始前；不污染主工作区 |
| 13 | **子 Agent 后台化** | `StartSubAgent` 已有；补"并行度上限 + 收件箱 + 完成通知"；共享黑板升级为带类型的任务板 | 主 Agent 可同时派 3 个子 Agent，任一完成即通知 |

### 4.4 H2（3–6 月）：沙箱 v2 + 可编排 + 跨平台

| # | 动作 | 设计要点 | 验收 |
|---|---|---|---|
| 14 | **沙箱 v2** | 三档策略（read-only/workspace-write/danger-full-access）；Windows 用 AppContainer/受限令牌（已有试验件），Linux 用 bubblewrap/landlock；网络默认关，按域名 allowlist；**沙箱失败 fail-closed** | 在 workspace-write 下无法写工作区外、无法联网；越权尝试有审计记录 |
| 15 | **MCP server 端** | 暴露只读子集：`list_cases`、`run_case`、`get_report`、`query_kb`；鉴权复用现有 token/identity | Claude Code/Codex 可直接把 TestStudio 当 MCP 工具调用 |
| 16 | **SDK/RPC** | 先把 `AgentHost --cli --json` 稳定成 JSON 事件流；再出 C#/Python SDK（薄封装 HTTP/SSE） | 外部程序 20 行代码提交任务并拿结果 |
| 17 | **跨平台内核** | 抽 `IPlatformSandbox`/`ITerminal`/`IPathPolicy`；WPF 仅作为 UI 壳；TUI/Web 可跑 Linux | Linux 容器内跑 TUI + Web，测试通过率与 Windows 一致 |
| 18 | **插件包** | `.tspkg` = manifest（name/version/permissions/tools/skills）+ 签名 + 安装校验；复用 `AgentRegistry` 的 md 协议 | 第三方可发布"公司合规检查"插件，安装即用 |
| 19 | **质量看板** | 把 Eval 10 指标 + 成本/时延 + 失败 TopN 做成页面；发版自动跑 golden set | 每次发版有可对比的质量报告；回归超阈值阻断发布 |

### 4.5 不建议照搬的五件事

| 不做 | 原因 |
|---|---|
| Antigravity 式"高自治、少审批"默认 | 测试 Agent 会动真实环境，必须可审计；审批不是负担，是卖点 |
| Pi 式"无权限弹窗、无沙箱" | 只适合个人可信环境；企业客户第一天就会问隔离 |
| Claude Code 式"子 Agent 描述 15k token 告警线" | 我们的子 Agent 目录每轮注入，描述膨胀会直接吃前缀；应保持 200 字符上限 + 目录分级 |
| ZCode 的 computer use（桌面控制） | 安全面太大，且与"测试执行"主航道弱相关；先用浏览器 + 终端覆盖 90% 场景 |
| 为了对齐而做"通用编码 Agent" | 会稀释测试域护城河，且正面打不过六家 |

### 4.6 验收指标（建议直接进 `/metrics` 与发版门禁）

| 指标 | 现状 | 目标（H1 后） | 目标（H2 后） |
|---|---|---|---|
| 工具 schema 占输入 token | ~27% | <15% | <10% |
| 长任务"离开客户端后继续" | 仅 Web | 桌面 + Web | 全宿主 |
| 越权执行（红线命令）成功次数 | 存在入口缺口 | 0（全入口覆盖） | 0（沙箱兜底） |
| 审批疲劳率（每任务弹窗数） | 未测 | 降 30% | 降 50%（分类器 + 规则） |
| 任务恢复成功率 | 未测 | >95% | >99% |
| 评测回归 | 手动 | 发版自动 | 持续 + 阻断 |
| 跨平台 | Windows | Windows + Docker Web | Windows/Linux/macOS |

---

## 5. 结论：护城河与最大风险

**护城河**：测试域工具深度（浏览器/执行/SOS/电气）、审批与账本、上下文预算、评测体系、A2A/AG-UI 多宿主。这些是六家通用 Agent 不会为"测试"单独做的。

**最大风险**：不是"功能少"，而是**形态与安全模型落后一个代际**——别人已经把 Agent 当"可并行、可离开、可被编排的任务执行者"，我们仍把它当"需要人盯着的对话助手"；别人用沙箱换自治，我们用审批换安全，于是自治上不去、审批疲劳下不来。

**一句话建议**：未来两个季度只做三件事——**把执行关进沙箱、把任务做成一等公民、把能力暴露成 MCP/SDK**。其余功能（hooks、插件、跨平台、看板）都应挂在这三件事后面，而不是并行铺开。

---

## 附录 A：对比来源与不确定项

- Claude Code：官方文档（subagents / skills / permission modes / sandboxing / hooks / Agent SDK），2026-12 抓取。
- Codex：官方 README 与 security/config 文档入口；沙箱三档与审批策略为公开稳定模型，具体默认值以官方为准。
- Antigravity：官方发布博客（2025-11-18）与产品页（Editor/Manager、Artifacts、知识库、模型可选）。
- Pi：pi.dev 官方站点（极简 harness、四模式、扩展、skills、树会话、MCP+Codemode、Pi Durable）。
- OpenCode：官方 Agents 文档与 Server API（205 operations、子会话后台、权限规则、fork/compact）。
- ZCode：官方中文文档（GLM-5.4、目标模式、子智能体、动态工作流、浏览器/电脑控制、Memory、闲时任务、Plugin/Skill/MCP/Hooks）。

**不确定项**：Codex 2026 年新增的 hooks/云任务细节、Antigravity 的沙箱实现、ZCode 的权限规则是否支持资源级通配——这三项未在公开页面确认到字段级，文中按"◐/待确认"处理。

## 附录 B：与既有文档的关系

| 文档 | 关系 |
|---|---|
| `docs/agent-implementation-deep-dive-2026-12-07.md` | 本仓实现的量化与分层基线；本文的所有"现状"引用以其为准 |
| `docs/agent-gap-assessment-2026-12-04.md` | 19 项内部问题的诊断与修复状态；本文只列仍未闭合且对竞品构成短板的项 |
| `docs/agent-borrowing-backlog-2026-11-16.md` | 借鉴清单；本文的 H1/H2 与其未落地项（⑧⑨⑩⑪）对齐 |
| `docs/tui-assessment-2026-12-06.md` | 跨平台成本评估（4~7 周拆 Windows 依赖） |
| `docs/mcp-cli-2026-12-07.md` | MCP 客户端配置器；本文的 MCP server 是另一个方向 |
| `docs/agent-gap-verification-2026-12-07.md` | **本文 §3 的逐条复核**：15 条里 11 成立 / 3 部分 / 1 推翻（G6），并含沙箱实现参考与 MAF 官方能力边界 |

---

## 附录 C：MAF 框架风险评估（star / 版本节奏 / 包碎片化 / 升级税）

> 评估对象：`microsoft/agent-framework`（Microsoft Agent Framework，下文 MAF）。
> 数据时点：**2026-12-07**；来源为 GitHub API/仓库页、NuGet registration API、PyPI stats。
> 口径：star/fork 是“社区信号”，下载量是“依赖解析次数”，都不等于生产用户数。

### C.1 结论先行

1. **star 低主要是“发行方式”问题，不是质量判决。** 该仓库外部**不能直接建 issue/PR**（GitHub 页面明示 Only collaborators can create issues/PRs），支持走 Discord/office hours/Learn 文档；它更像“产品镜像 + 官方支持入口”，不是社区协作仓。
2. **它确实是“第三代框架”，承受迁移疲劳。** Semantic Kernel（28,844 stars）→ AutoGen（61,973 stars，**已归档 archived=true**）→ MAF（189 stars）。开发者刚迁完又被要求再迁一次，普遍“先观望”。
3. **真实风险是升级税与生态稀薄，不是“框架会死”。** 1.0 GA 后 7 个月发了 28 个 minor（约 8 天一个），A2A/Shell 仍是 preview；本仓 `Agent.csproj:25-30` 就记录过一次“编译通过、运行期 `MissingMethodException`”的跨版本事故，最后靠锁 1.28 批次 + `verify-provider-lockstep` 门禁兜住。

### C.2 数据快照（2026-12-07）

| 指标 | MAF | 对照：Semantic Kernel | 对照：AutoGen |
|---|---:|---:|---:|
| Stars | **189** | 28,844 | 61,973 |
| Forks | 887 | 4,911 | 9,445 |
| Watchers | 4 | 296 | 534 |
| Open issues / PRs | 672 / 220 | 443 / — | 1,178 / — |
| Commits | 4,121 | — | — |
| 最近推送 | 2026-12-06 | 2026-12-04 | 2026-11-12（**已归档**） |
| 建仓时间 | 2025-04-28 | 2023-02-27 | 2023-08-18 |
| 许可 | MIT | MIT | CC-BY-4.0 |

包下载（反映“被依赖”，不等于用户数）：

| 渠道 | 数据 |
|---|---|
| NuGet `Microsoft.Agents.AI` 累计 | **14,838,795** |
| NuGet `Microsoft.Agents.AI` 1.28.0 | 532,454 |
| NuGet `Microsoft.Agents.AI.Abstractions` 累计 | 17,092,203 |
| PyPI `agent-framework` | 15.6 万/月（3.58 万/周，2,065/天） |

> **读数**：189 stars / 887 forks / 4 watchers 的比例是反常的（正常仓库 star 远多于 fork）。这通常说明“它不是社区主入口”，也可能发生过 star 历史重置；公开 API 无法确认后者，故只作为“社区信号弱”的证据，不作为质量结论。

### C.3 为什么 star 少（按解释力排序）

| # | 原因 | 证据 | 说明 |
|---:|---|---|---|
| 1 | **不是社区协作仓** | 仓库页：Only collaborators can create issues / PRs；支持走 Discord + 每周 office hours | 外部开发者无法“提 issue→被回复→star 收藏”的正循环；star 自然不涨 |
| 2 | **第三代框架的迁移疲劳** | SK 28.8k → AutoGen 62k（**archived**）→ MAF 189 | 刚迁完又被要求再迁，开发者倾向“等稳定再说” |
| 3 | **版本节奏过快，显得“未稳定”** | 1.0.0 GA 2026-04-02；1.28.0 2026-11-06；**28 个 minor / 218 天 ≈ 8 天一个** | 企业用户看到这个节奏会推迟采用 |
| 4 | **.NET/企业用户不以 star 表达采用** | NuGet 1,483 万下载 vs 189 stars | 消费方式是 NuGet/模板/VS，不是 GitHub 社交 |
| 5 | **名字通用、心智被分流** | “agent framework” 撞 OpenAI Agents SDK / LangGraph / Google ADK | 微软也未把它当独立 OSS 社区运营 |
| 6 | **单仓多语言，star 被摊薄** | README：.NET + Python + Go（Go 在独立仓） | 用户可能 star SK、产品仓或 Go 仓，而非 monorepo |

### C.4 版本节奏与升级税

| 事实 | 数据/证据 | 风险 |
|---|---|---|
| GA 后 7 个月 28 个 minor | 1.0.0（2026-04-02）→ 1.28.0（2026-11-06） | 平均 **7.8 天/版本**；按月升级 = 每年 12 次兼容验证 |
| 卫星包各自版本线 | 本仓引用：`Microsoft.Agents.AI.OpenAI 1.28.0`、`.Workflows 1.28.0`、`.Tools.Shell 1.28.0-preview`、`.A2A 1.28.0-preview`、`A2A.* 1.0.0-preview4`、`AGUI.Abstractions 1.0.0` | stable 与 preview 混用，升级矩阵复杂 |
| 跨版本“编译通过、运行期炸” | `Agent.csproj:25-30`：旧组合 OpenAI 1.28 + Workflows 1.15 + Shell 1.11-preview 靠“碰巧没调到差异方法”才没炸；最终锁 1.28 批次 | 升级不是改版本号，必须跑真回归 |
| 已有门禁兜底 | `verify-provider-lockstep` 检查批次一致性 | 门禁能防“漏改”，但防不了上游行为变化 |
| 生产级能力外置 | Durable/持久化在 `agent-framework-durable-extension` 独立仓；A2A gRPC、Shell 仍 preview | “生产级”需要额外集成与自测 |

**升级税的量级**（按本仓现状估算）：

- 每次升级要跑：构建 + `verify-*`（53 个 harness）+ 3,110 条测试 + 冒烟对话；
- 一年 4 次（季度升级）≈ 4 个“升级窗口”，每次至少 1–2 人日；若跟月度节奏，成本 ×3；
- 真正的隐形成本不是跑测试，而是**行为漂移**（压缩策略、工具调用顺序、审批语义）需要重新标定阈值。

### C.5 包碎片化：一张图看清“要引多少东西”

| 层 | 包 | 版本线 | 作用 |
|---|---|---|---|
| 核心 | `Microsoft.Agents.AI` | 1.28.0 | `AIAgent`、`ChatClientAgent`、Builder、审批 |
| 抽象 | `Microsoft.Agents.AI.Abstractions` | 1.28.0 | 接口与 DTO（传递依赖） |
| 工作流 | `Microsoft.Agents.AI.Workflows` (+Generators) | 1.28.0 | 图编排、checkpoint、HITL |
| Provider | `Microsoft.Agents.AI.OpenAI` | 1.28.0 | OpenAI 兼容端点 |
| 托管 | `Microsoft.Agents.AI.Foundry` | 1.5.0 | Foundry Hosted Agents（本仓未用） |
| 协议 | `Microsoft.Agents.AI.A2A` + `A2A.*` | 1.28.0-preview / 1.0.0-preview4 | A2A JSON-RPC + gRPC |
| Shell | `Microsoft.Agents.AI.Tools.Shell` | 1.28.0-preview | 持久 shell（`run_shell`） |
| UI 协议 | `AGUI.Abstractions` | 1.0.0 | AG-UI 事件形状 |
| 生态 | `ModelContextProtocol` | 2.4.0 | MCP 客户端 |

**风险**：同一次升级里，`1.28.0`、`1.28.0-preview`、`1.0.0-preview4`、`1.0.0` 四种版本语义并存；任何一处漏升都可能出现“方法存在但签名变了”的运行期错误。本仓用“**锁批次 + 门禁**”应对是正确做法，但需要把这条规则写进升级 SOP，而不是留在注释里。

### C.6 框架真实短板（与 star 无关）

| 短板 | 具体表现 | 对本仓的影响 |
|---|---|---|
| 社区薄 | 189 stars、4 watchers、issue 仅协作者可提 | 冷门问题搜不到第三方答案，只能读源码/ADR/Discord |
| 文档多源漂移 | Learn 文档、samples、`docs/decisions` 三处更新节奏不同 | 照文档写可能撞上已改 API；以源码 + release notes 为准 |
| 抽象层叠 | MEAI（ChatOptions/AIContent/AIFunction）+ MAF（AIAgent/AgentSession/ContextProvider/HistoryProvider/Middleware）+ Workflows | 新人容易在错误层解决问题；需靠适配层收口 |
| Preview 依赖 | A2A/gRPC、Shell 仍是 preview | 协议/执行链路升级风险高于核心 |
| 生产级外置 | Durable 在独立扩展仓 | 长任务恢复需自建（本仓已有 `WorkflowCheckpointJournal`） |
| Star 信号弱 | 无法用社区热度判断“是否会突然停更” | 只能看 commit/release/issue 响应；目前日更，短期无停更迹象 |

### C.7 对 TestStudio 的处置建议

| 优先级 | 动作 | 验收 |
|---|---|---|
| P0 | **继续锁批次**：所有 `Microsoft.Agents.AI.*` 同升同降，preview 包单独列白名单 | `verify-provider-lockstep` 覆盖新增包；升级 PR 必须贴批次表 |
| P0 | **业务代码不直接 using MAF 类型**：只暴露 `IAgentService` / 自研 `AITool` / `AgentRunOutcome` | `rg "Microsoft.Agents.AI" src --glob '!src/Agent/**'` 为 0（AgentHost/UI 不直接依赖） |
| H1 | **季度升级窗口**：不跟 8 天节奏；每次升级固定跑“构建 + 96 个 verify 夹具 + 3,110 测试 + 20 条冒烟对话” | 升级窗口有 checklist 与回滚点；升级后一周观察空转率/预算触顶率 |
| H1 | **升级影响面清单**：压缩阈值、工具调用顺序、审批语义、流式事件形状四类“行为契约”逐项对照 release notes | 每次升级产出 1 页 diff 说明，进 `docs/` |
| H2 | **保留退出路径**：把 `ChatClientAgent` 依赖收敛到 1–2 个文件，评估“只用 MEAI + 自研循环”的最小可行替代 | 做一次 spike：去掉 MAF 后 tool loop/审批/历史是否可在 2 周内等价实现 |
| H2 | **上游参与**：通过 Discord/office hours 反馈问题；若需 issue，走微软支持渠道 | 至少每季度一条可追踪反馈，避免“只用不反馈” |

### C.8 不确定项

1. **star 是否发生过重置**：189 stars / 887 forks 比例反常，但公开 API 无法确认；不排除“仓库曾私有/迁移”导致历史未继承。
2. **NuGet 下载量的真实用户数**：1,483 万包含 CI/restore/缓存，不能当用户数；PyPI 15.6 万/月更接近“活跃依赖”，但仍含自动化。
3. **AutoGen 归档后的支持承诺**：归档事实明确（`archived=true`），但微软对旧用户的迁移支持周期未在仓库页给出明确截止日。
4. **1.29+ 的节奏**：截至 2026-12-07 NuGet 最新稳定为 1.28.0；后续是否降速无法从历史推断。

> **一句话**：MAF 不是“因为差所以 star 少”，而是“因为它是企业产品型开源、社区入口被收窄、且处在第三代迁移期”。对 TestStudio 来说，**框架可用，但要按“供应商依赖”管理**：锁批次、留适配层、按季度交升级税、保留退出 spike。