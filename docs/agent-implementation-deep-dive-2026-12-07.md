# TestStudio Agent 实现深度调研（全栈）

> 调研日期：2026-12-07　｜　对象：`src/Agent` + `src/AgentHost` + `src/AgentWebUi` + 其对 `Core`/`Tools` 的依赖边界
> 口径：Agent 全栈（内核 + 宿主 + 协议 + 能力层），不含业务模块（TestModule/ElectricalModule 等）的内部实现。
> 版本基线：工作树（含未提交改动），`Microsoft.Agents.AI.*` 1.28 批次，.NET 10。

**目录**

- 0. 结论摘要
- 1. 调研范围、方法与可信度
- 2. 规模量化
- 3. 技术底座与依赖边界
- 4. 架构分层
- 5. 关键设计（Profile / 双循环 / 中间件 / 上下文 / 历史 / 工具 / 审批 / 沙箱 / 委派 / 宿主 / 评测）
- 6. 可维护性风险（R1–R11）
- 7. 建议阅读顺序
- 8. 附录（文件地图 / 术语 / 未确认问题 / 复现命令）

---

## 0. 结论摘要

1. **它不是"手写一个 Agent 循环"，而是给官方框架加了一层产品级运行壳。** 内层 tool-calling 循环由 `Microsoft.Agents.AI`（MAF）的 `ChatClientAgent` 负责（`AgentFactory.cs:1918-1953`）；项目自己写的是**外层循环**：审批回合、用户插话、撞限续写、预算收口、结局判定（`AgentService.cs:1323-1673`）。理解这一点，才能解释为什么 7 万行代码里几乎找不到"while + function call"的教科书实现。
2. **规模**：`src/Agent` 187 个 C# 文件、70,938 行 C#，占全仓 C#（296,528 行）的 **23.9%**；另有约 4.9 万行技能运行时 JS/MJS、8 千行 Markdown 资产；前端另有 1.7 万行 TS/TSX。**代码与资产约 1:0.9**，资产不是"文档"，而是随产品分发的技能运行时。
3. **集中度极高**：前 10 个文件占 Agent C# 的 **39.5%**（28,045/70,938），最大单文件 `PlaywrightTools.cs` 5,085 行，`GenerateService.cs` 4,542 行，`AgentWebHost.cs` 3,588 行。
4. **装配是唯一入口，但有五个 profile**：Chat / Test / General / SubAgent / EvalJudge，全部经 `AgentFactory` 装配，差异被压缩成"中间件 flag + 工具集 + 历史 Provider"三组参数（`AgentFactory.cs:349-426`、`:532-639`、`:659-860`、`:2021-2031`）。
5. **两条中间件链，顺序即语义**：chat-client 层 8 层（路由 → 预算 → 卡住 → 日志 → 播报 → 计量 → 净化 → 重试），agent 层 3 层（日志 → 工具闸门 → 审批）。唯一会短路的是 `ToolCallMiddleware`（`AgentMiddlewares.cs:499-894`）。
6. **上下文工程的第一原则是"前缀缓存"**：约 30 个 `AIContextProvider` 按"变化频率从低到高"排成四段（稳定块 / 配置级 / 会话级 / 每问级），SOP 的易变段落被特意拆到链尾（`AgentFactory.cs:1667-1737`）。这是全仓最有辨识度的设计之一。
7. **工具经济靠"路由"而不是"裁剪能力"**：22 个常驻元工具 + 20 个意图组 + 4 个条件常驻组 + 运行时 sticky + 6 轮 TTL + LRU 上限 28（`ToolRoutingCatalog.cs:33-114`、`ToolRouting.cs:76-96`）。目录不认识的工具一律常挂（fail-open），避免"路由不懂就把能力摘掉"。
8. **审批是一条 fail-closed 的策略管线**：红线（不可逆）→ 规则表（allow/ask/deny）→ 本地只读会话授权 → 两阶段 LLM 分类器（可关）→ Auto → 人工弹窗；任何异常都回落到"问人"（`AgentService.cs:1898-2058`、`AgentPermissionClassifier.cs:21-24`）。
9. **可靠性不是靠"提示词小心"，而是四本账**：运行预算（`RunBudgetGuard`）、卡住检测（`StuckDetector`）、死信（`DeadLetterStore`）、副作用幂等（`ToolEffectStore`），再加只读调用缓存（`ReadOnlyCallCache`）。这些是"给不确定模型套确定性护栏"的工程答案。
10. **风险不在功能覆盖，而在边界闭合与演化成本**：最大三处是 ①巨型类 + "注释即规格"；②工具名/配置键/事件名的**字符串契约**散落 6+ 处，而门禁靠扫源码字符串；③安全边界按"每个入口自己记得包审批/做校验"来维持，已存在可指出的缺口（`RunInTerminal` 未包审批、`SandboxPolicy.AllowsWrite` 零调用、`run_shell` 不在内容红线名单）。

---

## 1. 调研范围、方法与可信度

### 1.1 范围

| 范围内 | 说明 |
|---|---|
| `src/Agent/**` | 运行时内核、工具、Provider、中间件、技能、RAG、沙箱、工作流、评测、Web/A2A/gRPC 宿主 |
| `src/AgentHost/**` | CLI / TUI / Windows 服务 / 常驻 Web 宿主，是"无 WPF 也能跑"的证明 |
| `src/AgentWebUi/**` | React 前端（独立可部署），同时支持 `/v1/chat` 与 `/v1/ag-ui` |
| 依赖边界 | `Core`（配置/存储/日志/事件/会话）、`Tools`（Playwright/文档/安全工具实现） |
| 不作为主体 | TestModule、ElectricalModule、ChatModule 等业务模块内部；仅在其消费 Agent 的接缝处提及 |

### 1.2 统计口径（重要）

- 行数一律用 `(Get-Content <file>).Count`，**包含空行与注释**；这不等于有效代码量，只用于横向比较。
- 排除 `bin/`、`obj/`、`node_modules/`；`src/Agent/Templates/**` 单列，不混入代码行。
- 工具数有三种口径，后文会分别标注，**不要互相换算**：
  - **候选方法**：`src/Agent/Tools/*.cs` 中"`[Description]` 后 8 行内出现 public 方法声明"，实测 **221** 个（含明确不注册给模型的内部保留方法）。
  - **注册点**：`AIFunctionFactory.Create` 调用点 **184** 处（含条件注册、lambda 注册、MCP/动态技能）。
  - **路由目录**：`ToolRoutingCatalog` 中出现的工具名标识 **180** 个（含 4 个条件组键与别名，去重后约 176 个真实工具名）。
- 行号对应当前工作树；该工作树有未提交改动（`AgentFactory.cs`、`SkillLibrary.cs` 等），提交后行号会移位。

### 1.3 可信度声明

- 本文所有结构性判断都尽量给到 `文件:行号`；只读代码，**未运行测试、未启动宿主、未改产品代码**。
- 对无法从代码确认的行为（例如某配置在运行期是否真的被重读），文中标"未确认"，不写成结论。
- 与既有文档冲突时，以当前代码为准；已知冲突会在 §6.7 单列。

---

## 2. 规模量化

### 2.1 全仓位置

| 项目 | .cs 文件 | C# 行 | 与 Agent 的关系 |
|---|---:|---:|---|
| **Agent** | **187** | **70,938** | 调研主体 |
| Core | 219 | 40,384 | 被 Agent 依赖：配置、存储、日志、事件、会话、数据根 |
| ElectricalModule | 109 | 33,935 | 平级业务，Agent 的电气技能运行时与其同源 |
| Tools | 49 | 33,118 | 被 Agent 依赖：Playwright、文档、安全扫描等能力实现 |
| TestModule | 55 | 27,658 | 消费 Agent（执行链） |
| ChatModule | 59 | 22,909 | 消费 Agent（WPF 聊天面板） |
| SecurityModule | 19 | 11,251 | 平级业务 |
| Shared | 120 | 8,950 | 共享 UI/基础设施 |
| AgentHost | 14 | 2,403 | **Agent 的独立宿主**（CLI/TUI/服务/Web） |
| 其余 8 个项目 | 181 | 44,982 | Git/SoS/Editor/Mind/Log/Deploy/ProtocolKit/TestStudio |
| **全仓** | — | **296,528** | Agent 占 23.9% |

> `AgentWebUi` 不含 C#：它是 React 18 + Zustand + rspack 的独立前端（84 个 `.ts`、53 个 `.tsx`，合计 17,424 行；CSS 5,426 行）。

### 2.2 `src/Agent` 内部构成

| 目录 | 文件（代码类） | 行数 | 角色 |
|---|---:|---:|---|
| `Templates/` | 66 | 53,824 | 默认技能 + 技能运行时前端 + 子 Agent 定义（资产） |
| `Services/` | 42 | 23,822 | 装配、会话编排、生成、A2A、MCP、技能、注册表 |
| `Tools/` | 38 | 18,154 | 工具实现（Playwright/Builtin/SOS/子 Agent/权限策略） |
| `Middlewares/` | 28 | 7,985 | 两条链的中间件 + 四本账 |
| `Web/` | 15 | 6,618 | Kestrel 宿主、SSE/AG-UI、配额、租约、告警 |
| `Providers/` | 30 | 5,784 | 上下文/历史/工具路由/技能库 Provider |
| `Eval/` | 9 | 2,043 | 评测执行器与 10 项指标 |
| `Sandbox/` | 5 | 1,788 | Job Object 沙箱 + 两个未接入的试验件 |
| `Rag/` | 5 | 1,272 | 索引、BM25、向量、OCR、翻译 |
| `Workflow/` | 3 | 1,209 | 步骤执行/自愈工作流、检查点 |
| `Media/` | 2 | 916 | Opus 解码、音频转码 |
| `Memory/` | 3 | 737 | 单元测试/全量测试/用户信息记忆 |
| `Grpc/` | 2 | 290 | A2A gRPC handler 与鉴权 |
| `Interfaces/` | 3 | 180 | MCP/A2A/工具提供者契约 |
| `Plugins/` | 1 | 88 | 示例插件（已从产品移除注册） |

### 2.3 集中度：10 个文件 = 40%

| 文件 | 行数 | 说明 |
|---|---:|---|
| `Tools/PlaywrightTools.cs` | 5,085 | 46 个浏览器工具 + 页面生命周期 + iframe 栈 |
| `Services/GenerateService.cs` | 4,542 | 方案/用例/脚本/报告 8 条生成流水线 |
| `Web/AgentWebHost.cs` | 3,588 | 33 个端点 + 两条流式协议 + 会话/租约/配额 |
| `Tools/BuiltinTools.cs` | 3,587 | 57 个内置工具（终端/文件/测试/技能/MCP） |
| `Services/AgentFactory.cs` | 2,627 | 装配器（5 个 profile、30 个 Provider） |
| `Services/AgentService.cs` | 2,366 | 会话编排 + 审批 + 结局 |
| `Services/PlaywrightCodegenService.cs` | 1,997 | 录制/代码生成 |
| `Middlewares/AgentMiddlewares.cs` | 1,766 | 8 层链中的 6 层 + 工具闸门 |
| `Providers/VectorChatHistoryProvider.cs` | 1,368 | 历史存取 + 裁剪 + 压缩 + 双写 |
| `Services/PerfTestService.cs` | 1,119 | 性能测试 |

**28,045 / 70,938 = 39.5%**。187 个文件里前 10 个（5.3%）占了近四成代码，这是后文"可维护性风险"的结构性根因。

### 2.4 资产规模（容易被误读的部分）

| 资产 | 规模 | 作用 |
|---|---:|---|
| `Templates/DefaultSkills/` | 16 个目录（15 个技能 + `_third-party` 许可证） | 每个含 `SKILL.md`，部分含 `scripts/`、`references/`、`runtime/` |
| 技能运行时前端 | 38 个 `.js`（43,520 行）+ 21 个 `.mjs`（5,409 行） | 电气出图、MindFlow 等技能自带的本地运行时 |
| `Templates/DefaultAgents/` | 8 个 md | 子 Agent 定义（frontmatter 即权限清单） |
| 提示词资源 | 8 个嵌入资源（`role/chat/control/execution/...`） | 各模式 SOP |
| WorkBuddy 记忆/交接 | `docs/` 70+ 份 | 工程决策与事故复盘 |

> 结论：**"11 万行"里有一半是随产品分发的技能资产**，读代码时不要把它算进运行时复杂度。

### 2.5 测试与门禁

| 指标 | 数值 | 说明 |
|---|---:|---|
| 测试文件 / 行数 | 305 / 52,353 | `Tests/StudioTest` 为主 |
| `[Fact]` / `[Theory]` | 2,483 / 108 | 共 2,591 个测试方法 |
| `[InlineData]` | 574 | 数据行；仓库记录的全量结果为 **3,041 条用例 / 0 失败**（2026-12-04） |
| `verify-*` harness | 53 个控制台工程 | 其中 **35 个**直接引用 `Agent.csproj`，覆盖审批、沙箱、A2A、AG-UI、上下文、技能 overlay 等 |
| `quick-check.py` | 283 行 | 不编译的秒级结构/判据检查，CI 前第一道网 |
| CI | `.github` + `ci.ps1` | 构建 + 门禁 + 全量测试 |

## 3. 技术底座与依赖边界

### 3.1 框架与关键包（`Agent.csproj`）

| 类别 | 包 | 版本 | 用途 |
|---|---|---|---|
| Agent 框架 | `Microsoft.Agents.AI.OpenAI` | 1.28.0 | `ChatClientAgent`、`AIAgentBuilder`、审批、Skills |
| 工作流 | `Microsoft.Agents.AI.Workflows` (+Generators) | 1.28.0 | 步骤执行/自愈工作流、检查点 |
| Shell | `Microsoft.Agents.AI.Tools.Shell` | 1.28.0-preview | 持久 shell（`run_shell`） |
| A2A | `Microsoft.Agents.AI.A2A` + `A2A.*` | 1.28.0-preview / 1.0.0-preview4 | JSON-RPC + gRPC 绑定 |
| AG-UI | `AGUI.Abstractions` | 1.0.0 | 官方事件形状与序列化 |
| MCP | `ModelContextProtocol` | 2.4.0 | 外部工具服务器 |
| 向量 | `CommunityToolkit.VectorData.SqliteVec` | 1.0.3-preview | 历史与 RAG 的向量表 |
| 浏览器 | `Microsoft.Playwright` | 1.65.0 | 46 个浏览器工具 |
| 脚本 | `Microsoft.CodeAnalysis.CSharp.Scripting` | 4.14.0 | 录制脚本/动态执行 |
| 文档 | `DocumentFormat.OpenXml` + `PdfPig` | 3.1.1 / 0.1.15 | RAG 文本抽取 |
| 音频 | `Concentus` | 2.2.2 | webm/ogg Opus → PCM → wav |

> 版本策略：所有 `Microsoft.Agents.AI.*` 锁在 1.28 批次，注释明确记录"旧组合编译通过但运行期 `MissingMethodException`"（`Agent.csproj:25-30`），并由 `verify-provider-lockstep` 门禁守住。这是**用门禁替代语义化版本信任**的典型取舍。

### 3.2 依赖方向

```
ChatModule(桌面聊天)  TestModule(执行链)  SoS/Editor/Mind   AgentHost(CLI/TUI/服务)
        │                   │                  │                    │
        └───────────────────┴──────────┬───────┴────────────────────┘
                                       ▼
                                   Agent (库)
                                   │        │
                                   ▼        ▼
                                 Core     Tools
                                   ▲
                                   │
                            AgentWebUi (独立进程/静态页，经 HTTP/SSE 接入)
```

- **Agent 是库，不是服务**：既可以被 WPF 进程内嵌（`ChatModule`），也可以被 `AgentHost` 托管成常驻 Web/A2A 服务（`AgentHost.csproj` 引用 Agent/Core/Tools）。
- **Core 不能反向引用 Agent**：`AgentProfile` 被放在 Core，就是为了让 LogModule/ChatModule 这类只引用 Core 的宿主复用同一套装配参数（`Core/Services/AgentProfile.cs:23-24`）。
- **AgentWebUi 与后端解耦**：它既能直连 DeepSeek 开放平台，也能指向自建宿主；两条通道在客户端都实现了（`AgentWebUi/src/services/api/agUiClient.ts:7-9`）。

### 3.3 一个 Agent 实例到底由什么组成

`CreateChatAgent` 的返回不是一个"裸 Agent"，而是：

| 组成 | 数量/规模 | 证据 |
|---|---|---|
| `ChatClientAgent` | 1 | `AgentFactory.cs:1918` |
| chat-client 中间件 | 8 层 | `AgentFactory.cs:393-423` |
| agent 层中间件 | 3 层（Log / ToolCall / ToolApproval） | `AgentFactory.cs:1921-1952` |
| `AIContextProvider` | 约 30 个（含条件注册） | `AgentFactory.cs:1683-1799` |
| `ChatHistoryProvider` | 1（`VectorChatHistoryProvider`） | `AgentFactory.cs:1876-1906` |
| `AIFunction` | 由白名单/路由决定，单轮上限 28 个挂载 | `ToolRouting.cs:76-78` |
| 会话状态 | MAF `AgentSession` + Provider `State` + `AgentSessionScope`(AsyncLocal) | `AgentService.cs:327-390`、`VectorChatHistoryProvider.cs:1327-1366` |

**这解释了"为什么一个对话要跨 6 个文件"**：模型只看见 `Instructions + Tools + Messages`，而这三样分别由 Provider 链、路由中间件、历史 Provider 在每轮动态拼出来。

---

## 4. 架构分层

### 4.1 六层视图

```
┌ L5 宿主与协议 ────────────────────────────────────────────────────────────┐
│ WPF ChatModule │ AgentHost(TUI/CLI/Service) │ Kestrel Web(SSE + AG-UI) │ A2A(JSON-RPC/gRPC) │ React UI │
└──────────────────────────────────────────────────────────────────────────┘
                    ↓ 统一契约：IAgentService / IHostedAgentService / IToolApprovalBroker
┌ L4 会话编排 ──────────────────────────────────────────────────────────────┐
│ AgentService：run gate / 外循环 / 插话(steer) / 审批回合 / 续写 / 结局分类 / 会话日志 │
│ HostedAgentService：会话 LRU(64) + 空闲 30min 回收 + 跨进程租约 + 配额        │
└──────────────────────────────────────────────────────────────────────────┘
┌ L3 装配 ─────────────────────────────────────────────────────────────────┐
│ AgentFactory：profile → 模型客户端 → 工具表 → 30 个 Provider → 历史 Provider → 两条中间件链 │
│ AgentProfile(Core)：把"配置真源"翻译成装配参数，供 4 个宿主复用              │
└──────────────────────────────────────────────────────────────────────────┘
┌ L2 运行时内核 ────────────────────────────────────────────────────────────┐
│ MAF ChatClientAgent（内循环：模型↔工具）+ MEAI 8 层链 + Agent 3 层 + Skills/Workflow │
└──────────────────────────────────────────────────────────────────────────┘
┌ L1 能力层 ────────────────────────────────────────────────────────────────┐
│ 221 个工具候选 │ 16 个技能 │ 8 个子 Agent 定义 │ RAG │ Sandbox │ MCP │ Workflow │ Eval │
└──────────────────────────────────────────────────────────────────────────┘
┌ L0 基础设施 ──────────────────────────────────────────────────────────────┐
│ Core：配置/存储/日志/事件/数据根/会话；Tools：Playwright/文档/安全扫描实现      │
└──────────────────────────────────────────────────────────────────────────┘
```

### 4.2 每层的职责与"变化频率"

| 层 | 代表文件 | 职责 | 对外契约 | 变化频率 |
|---|---|---|---|---|
| L5 宿主 | `AgentHost/Program.cs`、`Web/AgentWebHost.cs` | 传输、鉴权、会话键、审批出口 | HTTP/SSE/AG-UI/A2A、stdin/stdout | 低（协议升级才变） |
| L4 编排 | `Services/AgentService.cs`、`HostedAgentService.cs` | 一轮对话的生命周期、并发单流、配额 | `IAgentService.SendAsync/SendStreamingAsync` | 中 |
| L3 装配 | `Services/AgentFactory.cs`、`Core/Services/AgentProfile.cs` | 把配置/能力/中间件拼成一个 Agent | `IAgentFactory.Create*` | 中高（每加能力都动） |
| L2 内核 | MAF `ChatClientAgent` + `Middlewares/*` | 模型调用、工具执行、上下文注入 | `IChatClient` / `AIFunction` | 低（框架） |
| L1 能力 | `Tools/*`、`Templates/DefaultSkills`、`Providers/*` | 具体动作与知识 | `AIFunction`、`AIContextProvider` | 高（产品迭代主战场） |
| L0 基础 | `Core/*`、`Tools/Services/*` | 配置、存储、日志、浏览器、文档 | 接口 + 模型 | 低 |

**层间不变量**：

- 只有 L4 知道"一轮"的概念；L2/L3 都是无状态装配，可以按会话重建（`AgentWebHost.cs:1568-1586` 用稳定 history key 保证重建后不失忆）。
- L1 的任何能力都必须以 `AIFunction` 或 `AIContextProvider` 的形式暴露；没有"旁路调用模型"的能力（A2A 客户端除外，它本身就是一个工具）。
- L5 不允许直接调 L2；所有宿主都经 `AgentProfile.CreateChat` 或 `IHostedAgentService.GetOrCreate` 进入（`AgentHost/Tui/TuiRunner.cs:95-106`）。

### 4.3 一轮对话的九个步骤

| # | 步骤 | 发生地 | 关键动作 |
|---|---|---|---|
| 1 | 接入与配额 | `AgentWebHost.cs:1502-1516` | 身份→会话键→单流 CAS→跨进程租约→配额预留 |
| 2 | 建立运行作用域 | `AgentService.cs:1061-1090` | run gate、`AgentSessionScope`、`TokenMeter`、`TurnTrace`、per-run 状态复位 |
| 3 | 进入外循环 | `AgentService.cs:1323-1375` | 消费插话/通知、扣 goal 轮次预算 |
| 4 | 模型请求 | `AgentFactory.cs:393-423` | 路由→预算→卡住→日志→播报→计量→净化→重试 |
| 5 | 流式消费 | `AgentService.cs:1414-1546` | 文本/思考分流、工具轨迹、审批请求收集 |
| 6 | 工具执行 | `AgentMiddlewares.cs:499-894` | 截断/预算/熔断/缓存/并发闸/重试/账本 |
| 7 | 审批回合 | `AgentService.cs:1636-1669` | 策略判定→弹窗/自动→把决定作为工具结果回给模型 |
| 8 | 收口 | `AgentService.cs:1675-1726` | 结局分类（取消/预算/空转/无终答/完成）、写会话日志 |
| 9 | 持久化 | `VectorChatHistoryProvider.cs:967-1020` | 逐次写向量库 + 镜像 + 会话日志双写 |

> 注意第 4 步与第 6 步之间没有"项目自己的 tool loop"：模型返回的 `FunctionCallContent` 由 MAF 直接执行，项目只在工具执行前后插入闸门。**外循环只处理"审批/插话/续写"三类需要再次请求模型的情况**。

---

## 5. 关键设计

### 5.1 五个 Agent Profile：同一装配器，不同能力面

| Profile | 模型槽 | chat-client 链 | 工具 | 历史 | 审批 | 典型调用方 |
|---|---|---|---|---|---|---|
| **Chat** | `AiTaskType.Chat` | 8 层全开 | 白名单 + 路由（≤28 挂载） | `VectorChatHistoryProvider` | `UseToolApproval` + 策略管线 | 桌面聊天、Web、TUI、CLI |
| **Test** | `AiTaskType.Test` | 预算/计量/净化/重试 | `ToolSetPolicy`（32 核心 + 条件） + 黑板 | `InMemory` | 无（工具由执行引擎直接跑） | TestModule 自愈/步骤执行 |
| **General** | 可指定（默认 General） | 预算/计量/净化/重试 | 无工具 | `InMemory` | 无 | `GenerateService` 的 8 条生成链 |
| **SubAgent** | 定义 `taskType` 或 inherit | 预算/工具日志/计量/净化/重试 | 父池 ∩ 定义 `tools` + 可选 shell/黑板/再委派 | `InMemory` | 有（Auto 时全放行） | `RunSubAgent` 委派 |
| **EvalJudge** | 判定模型 | 仅计量/重试 | 无 | 无 | 无 | `EvalRunner` 语义指标 |

证据：Chat `AgentFactory.cs:1070-1077`、`:1918-1952`；Test `:543-596`；General `:611-636`；SubAgent `:677-682`、`:694-745`、`:824-839`；EvalJudge `:2021-2031`。

**设计取舍**：用"一个工厂 + flags"而不是"五个类"，好处是公共链只有一份、漏层是可见的 flag 缺失（`:369-384` 的注释明确记录了这个教训）；代价是 `CreateChatAgent` 一个方法签名 12 个参数，调用方靠 `AgentProfile` 收敛。

### 5.2 双循环：内循环交给框架，外循环留给产品

| | 内循环（MAF） | 外循环（AgentService） |
|---|---|---|
| 谁写 | `Microsoft.Agents.AI` | 本项目 |
| 职责 | 模型请求→工具调用→结果回填→再请求，直到无工具调用 | 审批请求的解析与回填、用户插话、撞限续写、轮次预算、结局判定、看门狗 |
| 终止条件 | 模型不再产生 `FunctionCallContent` / 审批请求 | 无审批请求且无插话，或命中熔断（审批 60 轮、连续全拒 3 轮、goal 预算） |
| 关键数字 | — | `MaxApprovalRounds=60`、`MaxDeniedStreak=3`（`AgentService.cs:853-859`）；30s 无 chunk 提示（`:1230-1255`） |
| 证据 | `AgentService.cs:1378-1380` 调 `RunStreamingAsync` | `AgentService.cs:1565-1673` |

**为什么这么分**：审批是"人"的异步事件，框架的 tool loop 不认识"等用户点按钮"；而插话/续写是产品语义（"我插一句"、"被截断了接着说"），也不该污染框架。**代价**是两条循环的取消/收口语义必须人工对齐——`SendStreamingImplAsync` 的注释记录了多次"流式有、非流式没有"的事故（`:1063-1071`、`:1105-1109`、`:1678-1681`）。

### 5.3 中间件：顺序即语义

**chat-client 链（8 层，外→内）**：

| 序 | 中间件 | 解决什么 | 是否短路 | 证据 |
|---:|---|---|---|---|
| 1 | `ToolRouting` | 每轮把工具表收敛到"常驻 + 命中 + 历史" | 否（异常退回全量） | `ToolRouting.cs:472-477` |
| 2 | `TokenBudget` | 输入接近窗口时压 `MaxOutputTokens`，避免端点 400 | 否 | `AgentMiddlewares.cs:1074-1096` |
| 3 | `StuckNudge` | 检测重复/停滞，追加一条"换条路"提示 | 否 | `StuckDetector.cs:318-335` |
| 4 | `ToolLogging` | 工具调用日志 | 否 | `AgentMiddlewares.cs:379-403` |
| 5 | `MeterStatus` | 每轮把累计用量播报给模型（自我节流） | 否 | `:950-984` |
| 6 | `Usage` | token/费用累计 | 否 | `:986-1010` |
| 7 | `ChatClient` | 端点净化（reasoning 剥离、审批降级、配对修复）+ PII 脱敏 | 否 | `:104-248` |
| 8 | `ModelRetry` | 分类重试（配额/鉴权/溢出/400 快速失败） | 否 | `ModelRetry.cs:99-130` |

顺序的三条硬理由（`AgentFactory.cs:381-383`）：`ToolRouting` 必须在最外，否则计量看到的是路由前的工具数；`TokenBudget/StuckNudge` 在 `Usage/ChatClient` 之外，避免影响计量与脱敏口径；`ModelRetry` 在最内，只重试模型请求，不重放已成功的工具。

**agent 层（3 层）**：

| 序 | 中间件 | 职责 |
|---:|---|---|
| 1 | `LogMiddleware` | 运行日志 |
| 2 | `ToolCallMiddleware` | **唯一的多点短路层**：截断拒执行、运行预算、修复预算、失败熔断、只读缓存、并发闸、工具级重试、效果账/死信/结果剪枝/失败截图 |
| 3 | `UseToolApproval` | 只对 `ApprovalRequiredAIFunction` 产生审批请求；Auto 时用规则放行（`AgentFactory.cs:1923-1952`） |

**`ToolCallMiddleware` 的闸门顺序值得单独记**（`AgentMiddlewares.cs:499-894`）：

```
截断(525) → 运行预算(537) → 修复预算(548) → 熔断(565) → 只读缓存(584)
        → 并发闸(517 包裹全程) → 执行 → 工具重试(803) → 失败兜底(872)
        → 效果账(628) → 错误账(651) → turn trace(655) → 死信(671/849) → 结果剪枝(697) → 失败截图(869)
```

这个顺序不是随意的：**先做"不该执行"的判定，再做"能复用"的判定，最后才是执行**；副作用账在成功/失败两条路径都要记，否则崩溃恢复时会重复执行。

### 5.4 上下文工程：按"变化频率"排序，为前缀缓存让路

框架把 `AIContextProviders` 的输出**按注册顺序拼进 system 段**。服务端 prompt cache 按**逐字前缀**命中，因此"第 1 段变了，后面全废；第 3 段变了，前两段仍可命中"。项目的 Provider 链就是按这条成本规律排的（`AgentFactory.cs:1667-1677`）：

| 段 | 变化频率 | Provider（节选） | 设计意图 |
|---|---|---|---|
| ① 稳定块 | 产品版本级 | `PromptContextProvider`（角色 + 工具挂载声明）、`PlanModeContextProvider`、`SkillLibraryContextProvider` | 最长、最稳定的前缀 |
| ② 配置级 | 改设置才变 | 生成偏好、自动化偏好、用户上下文、Shell 环境、`SubAgentCatalogProvider` | 从身份提示里搬出来，避免配置变化作废身份段（`:1649-1656`） |
| ③ 会话级 | 开一次会话变一次 | 视图/应用上下文、单元测试记忆、全量测试记忆、工作记忆、常驻答案 | 与具体问题无关 |
| ④ 每问/每步 | 每轮都变 | 知识技能、引擎状态、`TestBridgeProvider`、日志游标、选中日志、按问题筛的 SOP、工作流提示、RAG、Skills、AppSOP、`AGENTS.md`、路由提示 | 只牺牲自己这一段 |

两个容易被忽略的细节：

- **禁用工具不删行，改成占位符**：`ScrubDisabledToolInstructions` 把被禁工具名替换成占位符而不是删掉整行（`PromptContextProvider.cs:124-137`），目的是保持段落形状稳定，减少前缀抖动。
- **`AGENTS.md` 放链尾**：它"一改就整段失效"，放最后只作废自己（`AgentFactory.cs:1760-1764`）。

> 代价：链尾 Provider 每轮都跑（读文件、匹配 SOP 段落、查 RAG），但这些是本地毫秒级操作，远小于一次未命中缓存的 token 成本。这是一笔算得过来的账。

### 5.5 历史与压缩：先裁后压，裁切点要"对齐语义"

**存储**：`ChatHistory` 向量表，一行 = 一条消息 JSON（`SessionId/Timestamp/Seq/SerializedMessage/MessageText`），`Seq` 是同毫秒定序的单调序号（`VectorChatHistoryProvider.cs:1327-1366`、`:1023-1033`）。

**读取路径**（`:310-372`）：会话日志回放（断线/重建）→ 内存镜像 → 向量库按时间倒查 → **提前轮换** → **按 token 预算裁剪** → **压缩** → 记录预算观测。

**裁剪不是"从头砍"**（`:848-965`）：

1. 从最新往回累加 token，超预算即停；
2. 切点不能落在工具结果上，要前移到发起调用的位置；前移代价超过 `max(tokenBudget, 8000)` 就放弃；
3. 再对齐到本轮 user 消息，额外代价上限 `max(tokenBudget/4, 200)`；
4. 被裁掉的段落转成"笔记桩"（`WindowRotation.PersistIfWorthwhile`），模型之后可以按需读回（`:945-964`）。

**压缩是四道越来越粗暴的闸**（`AgentFactory.cs:968-981`，阈值来自模型配置）：

| 序 | 策略 | 触发 | 默认阈值 |
|---:|---|---|---|
| 1 | 工具结果折叠 | 消息条数 | 7 条 |
| 2 | LLM 摘要 | token 数 | 16,384 |
| 3 | 滑动窗口 | 轮数 | 10 轮 |
| 4 | 硬截断 | token 数 | 32,768 |

**为什么放在历史读取侧而不是 chatClient 上**：历史本身每轮被头部裁剪，挂在 client 上的压缩索引会每轮"找不到上次的尾巴"并全量重建，摘要全部作废，还会把索引写回会话状态导致导出膨胀（`:983-989`）。现在压缩是纯函数：输入"已裁好的历史"，输出"压缩后的历史"，无跨轮状态；同 run 只跑一次，并用 `CompactionMemoCache` 复用"完全相同/仅追加"的结果（`VectorChatHistoryProvider.cs:430-486`）。

### 5.6 工具供给：路由是"token 经济"，不是"能力开关"

工具进入模型有三条路径：静态 `[Description]` 方法（`AIFunctionFactory.Create`）、lambda + 显式 name（`RequestTools`/`FindTools`/`DropTools`）、MCP/动态技能透传 schema（`DynamicToolProvider.cs:184-213`）。

**单轮挂载的决策顺序**（`ToolRouting.cs:230-314`）：

```
命中意图组 ∪ RequestTools 显式激活 ∪ 单调历史(≤28, TTL 6 轮) ∪ Sticky(运行时必需) ∪ 条件常驻
```

| 集合 | 规模 | 例子 | 证据 |
|---|---:|---|---|
| 常驻元工具 | 22 | `RequestTools`、`FindTools`、`DropTools`、`TodoRead/Write`、`AskUser`、`ListLogs`、`ListDeadLetters`、`kb_http_capabilities` | `ToolRoutingCatalog.cs:33-92` |
| 意图组 | 20 | 文件读/写、命令、浏览器、测试执行、SOS、安全扫描…… | `:135-294` |
| 条件常驻 | 4 组 / 10 个 | `goal`/`task`/`notes`/`kb`，按"有没有目标/任务/笔记/知识库目录"挂 | `:107-114` |
| 临时组 | 1 组 | 商业扫描器（AWVS/AppScan，用完即弃，不进单调历史） | `:296-311` |

**四条"不让能力消失"的兜底**：

- 目录不认识的工具**一律常挂**（`:20-22`、`ToolRouting.cs:298-305`）；
- `RequestTools` 永远保留，模型可以主动点名加载；
- `StickyTools` 把"引擎正在等放行"这类运行时事实接进路由，避免用户说"继续"却命中不了步骤编排组（`AgentFactory.cs:1007-1012`）；
- 路由异常退回全量工具表（`ToolRouting.cs:472-477`）。

**代价**：路由是**关键词/意图词库 + 客观状态**，没有 embedding、没有模型判断。好处是零额外调用、可解释、可测试；坏处是"换个说法"就可能漏挂——这正是 `RequestTools`/`FindTools` 必须常驻的原因。

**Test Agent 走另一套**：`ToolSetPolicy` 固定 32 个核心工具 + 按录制工具名/动作文本条件追加，安全阀保证当前步骤录制的工具一定在手（`ToolSetPolicy.cs:30-175`）。实测 46 个浏览器工具的 schema 曾占固定前缀 78%（约 5,250/6,700 token），这是这套策略的直接动因。

### 5.7 审批与权限：一条 fail-closed 的策略管线

判定顺序（`AgentService.cs:1898-2058`，顺序本身有语义）：

| 序 | 判定 | 结果 | 关键约束 |
|---:|---|---|---|
| 1 | `ToolAccessPolicy` 红线 | Deny + 可执行替代方案 | **先于 Auto**；不可逆工具 Auto 也弹（`:1905-1912`） |
| 2 | `agent-permissions.json` 规则表 | allow / ask / deny | last-match-wins；无命中=ask；**allow 对不可逆无效**（`ToolPermissionRules.cs:142-157`） |
| 3 | 本地只读会话授权 | Allow | 按会话授权，空会话 id 一律不授权（`LocalCommandPolicy.cs:224-228`） |
| 4 | 两阶段 LLM 分类器 | 明确 `shouldBlock=false` 才跳过 | 3s/5s 超时；异常/非法 JSON 一律拦截（`AgentPermissionClassifier.cs:21-24`） |
| 5 | Auto 模式 | Allow | 仅非不可逆；`IrreversibleAwareAutoApproval`（`AgentFactory.cs:1939-1944`） |
| 6 | 人工 | 弹窗/SSE 卡片/终端 `[y/N]` | 默认 120s、上限 3600s（`ToolApprovalPolicy.cs:27-29`） |

**fail-closed 体现在每一层**：无 UI 通道→拒绝（`AgentApprovalChannel.cs:113-117`）、规则文件坏了→全 ask（`ToolPermissionRules.cs:302-315`）、分类器超时→拦截、审批超时→Deny 并把"有效期至 HH:mm:ss"回给模型（`AgentService.cs:1879-1887`）。

**不可逆名单**：SOS 删除/改名/签入、用例/计划/产品/版本删除等（`ToolAccessPolicy.cs:108-115`）；`rm` 不靠单条正则，而是按 token 判"递归 + 强制 + 目标不可界定"（`:216-282`）。

**审批的等待模型**：进程级 `SemaphoreSlim(1,1)` 串行化所有审批弹窗（`AgentApprovalChannel.cs:32-36`），主/子 Agent 共用；Web 侧换成"SSE 推卡片 + POST 回执 + TCS 等待"，并支持 AG-UI 的 `interrupt` 语义（`WebApprovalBroker.cs:171-245`、`AgentWebHost.cs:2057-2100`）。

### 5.8 沙箱：进程收容，不是文件系统隔离

| 能力 | 实现 | 边界 |
|---|---|---|
| 进程树收容 | Windows Job Object，`KILL_ON_JOB_CLOSE` | 只有 `BuiltinTools` 发起的进程入 Job（`JobObjectSandbox.cs:181-198`） |
| 资源上限 | 2 GiB 内存 / 64 进程 | 配置 `logs/sandbox.txt`（`SandboxPolicy.cs:48-54`） |
| 环境隔离 | `ChildEnvironment` 白名单，TEMP/HOME 指进沙箱目录 | 仅 `RunPythonSandbox` 使用（`BuiltinTools.cs:2413-2418`） |
| 文件系统隔离 | **没有** | `AllowsWrite` 有实现但**全仓零调用**（`SandboxPolicy.cs:77`） |
| 非 Windows | `FailClosed=true` 时抛 `SandboxUnavailableException` | `JobObjectSandbox.cs:49-55` |

两个试验件（AppContainer、受限令牌）代码完整但**明确标注"不要接入主链路"**，实测 `cmd.exe` 一律失败（`AppContainerSandbox.cs:7-33`、`RestrictedTokenSandbox.cs:16-40`）。这是诚实的负结果记录，但也意味着"沙箱"目前只是"进程收容 + 资源上限"。

### 5.9 多 Agent 委派：定义即权限清单

- **定义格式**：`DefaultAgents/<key>.md`，frontmatter 的 `tools` 是**必填**；缺失或为空 → 整个定义不加载（`AgentRegistry.cs:19-20`）。理由写在类注释里："静默授权出事查不到是谁给的"。
- **权限收窄**：子 Agent 工具 = 父工具池 ∩ 定义 `tools`，交集为空也不回退；拼错名字写 warning 并注入"你缺这些工具，直接拒绝"（`AgentFactory.cs:684-718`、`:759-768`）。
- **深度**：主 0 → 子 1 → 孙 2，孙不再挂委派工具（`SubAgentHost.cs:31`、`AgentFactory.cs:736-745`）。
- **隔离**：子 Agent 用 `InMemoryChatHistoryProvider`，看不到主对话；身份提示明确"不能反问用户，按固定格式回报澄清需求"（`AgentFactory.cs:751-791`）。
- **预算**：`MaxIterationsOverride = descriptor.MaxTurns` 把"最多 N 步"从提示词变成代码硬闸；`IsDelegatedRun=true` 让子 Agent 的预算/token 计量复用父的共享状态，避免"主 40 + 每子 40"放大（`AgentFactory.cs:847-856`）。
- **并发**：每个 agentKey 一把 `SemaphoreSlim` 串行化同一子 Agent 的多次委派（`SubAgentHost.cs:160-172`）。
- **可观测**：任务快照静态持久化到 `subagent-tasks.json`，完成时写黑板 + 投收件箱 + 广播事件（`SubAgentHost.cs:135-158`、`:239-330`）。

### 5.10 宿主与协议：一个内核，五种外壳

| 宿主 | 入口 | 特点 |
|---|---|---|
| WPF（ChatModule） | 进程内 | 模态审批弹窗、日志面板、选区上下文 |
| TUI（`--tui`） | `TuiRunner.cs:60-250` | 单读者 stdin、`/new` 换 key、Ctrl+C 两级语义、控制台审批 |
| CLI（`--cli`） | `CliRunner.cs:63-76` | 无人值守默认自动批准，导出工具时间线与成本 |
| Windows 服务（`--service`） | `AgentHostService.cs:42-70` | 25s 启动等待、20s 停止等待 |
| Web（默认常驻） | `AgentWebHost.cs` | 33 个端点、SSE + AG-UI 双通道、A2A JSON-RPC/gRPC |

**Web 侧的三层并发控制**（容易混）：

1. 进程内单流：`Interlocked.CompareExchange`，同会话并发请求直接 409（`HostedAgentService.cs:57-59`）；
2. 跨进程租约：SQLite `a2a_locks`，TTL 3 分钟 + 60s 心跳（`CrossProcessLease.cs:32-35`）；
3. 配额：按人按日预留 14k token，再按真实用量结算（`UserQuotaTracker.cs:125-156`）。

**协议映射**：自定义 SSE 有 11 类事件（`chunk/tool/reasoning/approval_required/approval_resolved/state_delta/subagent/ui_card/notice/error/done`，`AgentWebHost.cs:2014-2328`）；AG-UI 走官方 SDK 事件，工具调用拆成 `START/ARGS/END/RESULT`，审批用 `RUN_FINISHED(outcome=interrupt)` + `resume`（`AgUiEvents.cs:11-45`、`:406-433`）。

**A2A 的能力差异要说清**：A2A 无审批通道，装配时直接剔除需要审批的工具（`AgentWebHost.cs:2372-2389`），所以 A2A 暴露的是"只读/无需审批"的能力面，不是桌面 Agent 的全集。

### 5.11 可观测与评测：把"感觉好点"变成可复算的数

| 机制 | 产物 | 用途 |
|---|---|---|
| `TokenMeter` | 每次 run 一条汇总（输入/输出/缓存/费用） | 成本归因 |
| `TurnTrace` | OTLP span（status/stopReason/toolCalls/tokens） | 分布式追踪 |
| `AgentSessionLog` | turn/tool/approval 事件 + messages | 断线恢复、结局派生 |
| `PromptCacheMeter` | 每会话前缀稳定性日志（变了多少、从哪变） | 解释"账单为什么变贵" |
| `ToolEffectStore` / `DeadLetterStore` | 副作用账本 / 死信 | 崩溃恢复、失败可查 |
| `EvalRunner` | 3 次重复 × 10 指标 + 基线对比 | 改 prompt/路由/阈值后的回归判据 |

评测的 10 项指标（`AgentMetrics.cs:163`）：任务完成度、Agent 目标准确率、计划遵循、计划质量、步骤效率、主题贴合、工具调用准确率、工具调用 F1、工具正确性、参数正确性。执行体可注入——真模型、剧本化假模型、或从真实会话日志回算，三者产出同一种 `EvalTrace`，所以基线不会因为换测量方式而失去可比性（`EvalRunner.cs:13-19`）。

---

## 6. 可维护性风险

> 分级口径：**S1** 安全/正确性，可能跨会话或越权；**S2** 稳定性/成本，影响全进程；**S3** 演化成本，影响每次改动。

### 6.1 风险总表

| ID | 风险 | 关键证据 | 影响 | 触发条件 | 级别 |
|---|---|---|---|---|---|
| R1 | 巨型类与超长方法 | 前 10 文件占 39.5%；`AgentWebHost.Start` 97-2465；`ChatCore` 1321-2368；`ToolCallMiddleware` 499-894 | 评审盲区、合并冲突、只能测片段 | 任何功能迭代 | S3 |
| R2 | 工具名/配置键/事件名的字符串契约 | 工具名至少 6 处独立字面量；`tool-retry.txt` 审计键 vs 解析键不一致 | 改名静默失效；门禁假红 | 重构/改名/调参 | S2 |
| R3 | 进程级静态可变状态 | 121 处静态集合 + 23 处 `AsyncLocal`；`ReadOnlyCallCache` 键不含会话 | 跨会话串数据；审批串行瓶颈 | Web 多用户并发 | S1-S2 |
| R4 | 安全边界依赖"每个入口自律" | `RunInTerminal` 未包审批；`run_shell` 不在内容红线名单；`AllowsWrite` 零调用；子 Agent Auto 走全量放行 | 内容级红线可绕过 | 模型调用这些工具 | S1 |
| R5 | 同一语义多份实现 | 两套端点净化、两套配额账、两套心跳、5 份"最后用户文本"、4 份 FNV、两份 JSONL 账本 | 修一处漏一处 | 修改任一路径 | S2 |
| R6 | 配置面过大且键漂移 | `AgentTuning.cs:194-195` 与 `ModelRetry.cs:193-198`、`ToolRetryPolicy.cs:92-107` 不一致 | 用户改了不生效，且无报错 | 运维调参 | S2 |
| R7 | 并发与生命周期状态机 | `StudioContext` 无锁写；租约释放 fire-and-forget；`DisposeAsync` 不取消在跑的 run | 状态错乱/资源泄漏 | 并发选型 + 对话 | S2 |
| R8 | 异常吞噬面广 | 962 处 `catch`，其中 137 处空块 | 故障静默，排障只剩日志 | 任何边界异常 | S2 |
| R9 | 测试结构偏"源码字符串断言" | `ToolRoutingTests.cs:340-390`；`verify-tool-routing-coverage/Program.cs:48,114`；`AgentFactory.cs:441-443` 自述扫描器会误剥源码 | 重构假红；覆盖率错觉 | 重构 | S3 |
| R10 | 资产同步依赖构建期 node | `Agent.csproj:162-181`：失败只 warning、不写 stamp | 技能运行时长期用旧版 | CI 无 node | S3 |
| R11 | preview 依赖 | A2A/Shell 为 preview，靠 lockstep 门禁 | 升级冲突 | 升级批次 | S3 |

### 6.2 深挖：R4 安全边界（最该先处理）

这不是"代码写得不对"，而是**策略的执行点不统一**：

1. **`RunInTerminal` 没有包 `ApprovalRequiredAIFunction`**（`AgentFactoryTools.cs:178-182`），而 `RunShellCommand/RunScript/RunPythonSandbox` 都包了（`:147-168`）。没有审批请求 ⇒ `ResolveApprovalAsync` 根本不会被调用 ⇒ 红线判定、规则表、本地只读档全部不执行。它同时又在路由目录的"命令"组里（`ToolRoutingCatalog.cs:145-147`），模型可以正常挂载并调用。
2. **`run_shell` 不在 `ToolAccessPolicy.CommandTools`**（`ToolAccessPolicy.cs:60-66`），也不在 `LocalCommandPolicy` 的只读白名单（`:120-123`）。它靠 `requireApproval: true` 仍会弹窗（`AgentFactory.cs:1313`），但拿到的是"普通审批"，不是"红线拒绝并给替代方案"；并且它不挂 Job Object、不套 `ChildEnvironment`。
3. **文件系统沙箱是空的**：`SandboxPolicy.AllowsWrite` 有实现、有注释说"写文件类工具执行前自检"，但全仓零调用（`rg` 仅命中定义与注释）。`workspace-write` 档实际不生效。
4. **子 Agent 的 Auto 规则更宽**：Chat 在 Auto 时用 `IrreversibleAwareAutoApproval`（不可逆仍弹），子 Agent 在 `host.AutoApproveAllTools` 时用 `AllToolsAutoApprovalRule`（全量放行，`AgentFactory.cs:832-837` 对比 `:1939-1944`）。子 Agent 若声明了删除类工具，在 Auto 下会绕过"不可逆"保护。

**判断**：第 1 条是明确的执行缺口；第 2、3 条是"能力声明与实现不一致"；第 4 条是策略不一致。四者都不需要重写架构，但需要**把"是否需要内容级检查/是否需要审批"从工具注册点收敛成一张声明表**，否则每加一个执行类工具就要靠人记得。

### 6.3 深挖：R3 进程级共享状态

多租户 Web 宿主把"桌面单用户"的假设放大了：

- **只读缓存的键不含会话**：`KeyOf(tool, args)`（`ReadOnlyCallCache.cs:287-288`），TTL 90s、最多 256 条（`:25-26`）。A 用户读的文件内容，B 用户同参数调用会直接拿到缓存结果。对"读工作区文件"这类工具，这是跨租户信息泄露面。
- **审批通道是进程级单闸**：`SemaphoreSlim(1,1)`（`AgentApprovalChannel.cs:32-36`），一个会话的弹窗没点，其他会话的审批全部排队。
- **全局开关**：`PiiRedactor.Enabled/RedactedCount` 是静态（`PiiRedactor.cs:28-31`），由 `AgentFactory` 全局设置；多身份场景下"某用户关掉脱敏"会影响全进程。
- **`BuiltinTools` 的单例浏览器/终端/调度器**（`BuiltinTools.cs:26-51`）：并发工具调用（`AllowConcurrentInvocation=true`，`AgentFactory.cs:1845`）下共享同一 `IPage`，只有 `ToolConcurrencyGate` 的白名单在兜底；`BrowserCoDriveTools` 则自己加了 `SemaphoreSlim`（`:30`），两种风格并存。

### 6.4 深挖：R2 字符串契约与"源码即测试"

工具名至少在这 6 处独立出现：路由目录（`ToolRoutingCatalog.cs:33-294`）、红线工具集（`ToolAccessPolicy.cs:60-66`）、本地只读白名单（`LocalCommandPolicy.cs:120-123`）、不可逆名单（`ToolAccessPolicy.cs:108-115`）、审批黑名单（`AgentFactory.cs:873-875`）、核心工具表（`AgentRegistry.cs:35`）。改一个工具名，编译器不会报错，只会"这个能力悄悄消失"——仓库注释里记录了多次同类事故（如 `run_shell` vs `RunShellCommand`，`AgentFactory.cs:1266-1272`）。

更棘手的是**门禁本身在扫源码字符串**：

- `ToolRoutingTests` 断言 `AgentFactory.cs` 里 `ToolRouting.NonStreaming` 出现在 `ToolLoggingMiddleware` 之前（`:356-368`），断言 `RequestTools` 的回调写法（`:386-389`）；
- `verify-tool-routing-coverage` 用 `CodeOnly()` 剥注释后做 `Contains`（`:48,114`）；
- 仓库自己记录了这种做法的反噬：注释里出现"斜杠+星号"会被扫描器当成块注释起点，把文件后半段全剥掉，导致门禁假红而编译器无感（`AgentFactory.cs:441-443`）。

**结论**：这些测试抓的是"实现形状"，不是"行为"。它们在防止回归上有效，但把重构成本抬得很高；一旦实现搬家（如 2026-11-19 把四条链收敛到 `BuildClientChain`），旧断言会恒为 -1（`ToolRoutingTests.cs:352-355` 自述）。

### 6.5 深挖：R1 巨型类为什么难拆

以 `AgentWebHost` 为例：`Start` 一个方法 2,369 行，内部局部函数 `ChatCore` 约 1,048 行。类注释自述"把 ChatCore 搬到 partial 后立刻暴露 8 个闭包依赖，其中 5 个是局部函数"（`AgentWebHost.cs:60-66`）。也就是说，**它不是"没时间拆"，而是"拆了要先把闭包状态显式化"**，而那会改变并发/生命周期语义。

`ToolCallMiddleware` 同理：一个方法里同时管截断、预算、熔断、缓存、并发、重试、账本、剪枝、截图，任何一段抽出去都要传 6-8 个上下文对象。可行的拆法是"按闸门拆成 `IToolGate` 链"，但前提是先把 `RunBudgetGuard`/`TruncatedToolCallGuard` 的 `AsyncLocal`/静态表语义固定下来。

### 6.6 深挖：R5 双实现清单

| 语义 | 实现 A | 实现 B | 漂移后果 |
|---|---|---|---|
| 发请求前净化 | `AgentMiddlewares.SanitizeMessagesForEndpoint`（`:104-248`） | `GlmCompatibilityMiddleware.Sanitize`（`:67-155`） | reasoning 剥离/内容压平规则不同步 |
| 配额账 | `SessionUsageTracker`（进程内） | `quota_daily/quota_leases`（SQLite） | `/v1/usage` 与 `/v1/diagnostics` 两套数 |
| 租约心跳 | `SessionRun.Heartbeat` 10min（`AgentWebHost.cs:289-291`） | `CrossProcessLease` 60s（`:32-35`） | 长任务续租窗口不一致 |
| "最后一条用户文本" | `OnDemandContextProvider`、`WorkflowHintsProvider`、`SubAgentRoutingHintProvider`、`ToolRouting`、`KnowledgeSkillContextProvider` 各一份 | — | 五处判据，改一处不同步 |
| 哈希 | `ToolEffectStore`、`DeadLetterStore`、`PromptCacheMeter`、`CompactionMemoCache` 各一份 FNV | — | 同一参数在不同账本里 id 不同 |
| JSONL 账本 | `ToolEffectStore`（`:186-337`） | `DeadLetterStore`（`:157-321`） | 追加/裁剪/清理逻辑近乎逐段复制 |

### 6.7 与既有文档的已知冲突

| 文档说法 | 当前代码 | 说明 |
|---|---|---|
| 工具 132→149（`agent-architecture-20261119.html` §G） | 目录 180 个标识 / 221 个候选方法 / 184 个注册点 | 口径不同，且 12-05/12-06 又做过收敛 |
| 工具常驻 25/28 个 | `AlwaysOn` 22 个 + 4 条件组 | 12-05 把 goal/task/notes/kb 改成条件常驻 |
| resume 超时"默认 300 秒"（`AgentWebHost.cs:1706`） | 工具审批默认 120s（`ToolApprovalPolicy.cs:27`） | 错误文案未跟上 |
| `README.md` 数据根 `<exe>\TestStudio\` | 默认 `%USERPROFILE%\TestStudio`（`HostOptions.cs:125-134`） | README 未更新 |
| 类注释称 Web 剔除需审批工具（`AgentWebHost.cs:43`） | `/v1/chat` 实际已改为 `false` + SSE 审批（`:1580-1584`）；仅 A2A 仍为 `true`（`:2388`） | 注释停留在 11-21 之前 |
| `agent-tuning` 审计键 | 与解析器不一致（见 R6） | 审计放行但实际不生效 |

> 这些不是"文档没写好"，而是**同一事实有多个真源**的必然结果。文档里的数字应当被视为某一时刻的快照，报告与评审以代码为准。

---

## 7. 建议阅读顺序

### 7.1 一小时：先建立"一个 Agent 是怎么被拼出来的"心智模型

按顺序读，每份只读指定区段：

| 序 | 文件 | 读哪 | 要回答的问题 |
|---:|---|---|---|
| 1 | `AgentHost/Program.cs`（236 行） | 全文 | 一个进程如何从 `--tui/--cli/--service/默认` 进入同一个内核？ |
| 2 | `AgentHost/HostPrepare.cs`（298 行） | `PrepareAsync` 53-212 | 初始化顺序里哪些是"必须先于建容器"的硬约束？ |
| 3 | `Core/Services/AgentProfile.cs`（92 行） | 全文 | 四个宿主如何共用一套装配参数？ |
| 4 | `Services/AgentFactory.cs` | 905-1100、1600-1960 | 一个 Chat Agent 由哪些东西组成？Provider 为什么按这个顺序排？ |
| 5 | `Services/AgentService.cs` | 1050-1200、1323-1730 | 外循环在做什么？什么时候会再次请求模型？ |
| 6 | `Middlewares/AgentMiddlewares.cs` | 42-120、499-600 | 请求离开进程前被改了什么？工具执行前有哪些闸门？ |

读完应能回答：**为什么"加一个工具"通常要改 3 个地方（实现、注册、路由目录），而"加一个上下文"只要加一个 Provider。**

### 7.2 半天：把六个机制读透

| 主题 | 文件与区段 | 关键问题 |
|---|---|---|
| 中间件顺序 | `AgentFactory.cs:340-426`；`Middlewares/*` 各文件头部注释 | 哪一层短路？顺序换了会怎样？ |
| 工具路由 | `Tools/ToolRoutingCatalog.cs:33-294`；`Middlewares/ToolRouting.cs:230-410` | 为什么"不认识的工具一律常挂"？28/6 这两个数从哪来？ |
| 历史与压缩 | `Providers/VectorChatHistoryProvider.cs:310-372`、`:430-486`、`:848-965` | 裁切点为什么要对齐工具调用/用户轮次？ |
| 审批 | `AgentService.cs:1852-2058`；`Tools/ToolPermissionRules.cs`；`Services/AgentPermissionClassifier.cs` | 哪一步是 fail-closed？Auto 为什么不能放行不可逆？ |
| 委派 | `Services/AgentRegistry.cs:10-150`；`AgentFactory.cs:659-857`；`Services/SubAgentHost.cs:28-180` | "定义即权限"具体约束了哪些字段？ |
| 宿主 | `Web/AgentWebHost.cs:97-350`、`:1294-1700`；`AgentHost/Tui/TuiRunner.cs:60-250` | 单流、租约、配额三层如何配合？ |

### 7.3 两天：读边界与失败路径

| 主题 | 文件 | 为什么值得读 |
|---|---|---|
| Web 端点与协议 | `AgentWebHost.cs` 路由表 + `AgUiEvents.cs` + `WebApprovalBroker.cs` | 33 个端点、11 类 SSE 事件、AG-UI interrupt/resume |
| A2A/gRPC | `Grpc/TestStudioA2AHandler.cs`、`Services/SqliteA2ATaskStore.cs` | 任务状态机、跨进程锁、为什么 A2A 只能只读 |
| 沙箱 | `Sandbox/JobObjectSandbox.cs`、`SandboxPolicy.cs`、`BuiltinTools.cs:1717-1783` | 能力边界与"未接入"的试验件 |
| 评测 | `Eval/EvalRunner.cs`、`Eval/AgentMetrics.cs` | 3 次重复、10 指标、离线回算 |
| 门禁 | `Tests/StudioTest/ToolRoutingTests.cs:338-391`、`src/*/tools/verify-*` | 理解"源码字符串断言"的收益与代价 |
| 事故复盘 | `docs/agent-runtime-audit-2026-11-15.md`、`docs/agent-module-deep-audit-2026-11-29.md`、`docs/tool-convergence-2026-12-06.md` | 每个设计背后通常有一次线上事故 |

### 7.4 不建议从头读的文件

| 文件 | 原因 | 替代读法 |
|---|---|---|
| `Tools/PlaywrightTools.cs`（5,085 行） | 46 个工具平铺，重复度高 | 先看 `ToolRoutingCatalog` 的浏览器组，再按需搜方法名 |
| `Tools/BuiltinTools.cs`（3,587 行） | 57 个工具跨 7 个领域 | 用 `GetActiveToolsList` 的输出当索引 |
| `Services/GenerateService.cs`（4,542 行） | 8 条生成流水线高度相似 | 读 `GenerateTestPlan` 一条，其余看差异 |
| `Templates/DefaultSkills/**` | 资产，不是运行时逻辑 | 只读 `SKILL.md` 的 frontmatter 与"渐进披露"章节 |
| `Services/PlaywrightCodegenService.cs` | 录制/代码生成独立子系统 | 需要时再看 |

### 7.5 一张"不变量"速查表

| 不变量 | 如果破坏了会怎样 | 证据 |
|---|---|---|
| `ToolRouting` 必须在链最外 | 计量/日志看到的工具数失真 | `AgentFactory.cs:381-383` |
| 易变 Provider 必须在链尾 | 每问都从第一个 token 起缓存失效 | `AgentFactory.cs:1667-1677` |
| 工具结果不能作为裁切点 | 模型看到"有调用没结果" | `VectorChatHistoryProvider.cs:866-903` |
| 不可逆工具不吃 Auto | "删库"和"读文件"同等待遇 | `AgentFactory.cs:1933-1938` |
| 红线先于规则表/Auto | 规则表 allow 可放行破坏性命令 | `AgentService.cs:1905-1912` |
| 子 Agent 工具 = 父池 ∩ 定义 | 静默越权，且查不到是谁给的 | `AgentFactory.cs:684-695` |
| `run_shell` 只认父的持久 shell | 多起 pwsh，cwd 分叉，产物找不到 | `AgentFactory.cs:652-656` |
| 审批通道异常 = 拒绝 | 无人值守时静默放行 | `AgentApprovalChannel.cs:113-117` |

---

## 8. 附录

### 8.1 关键文件地图

| 关注点 | 文件 |
|---|---|
| 装配总入口 | `Services/AgentFactory.cs` |
| 会话编排 | `Services/AgentService.cs` |
| 会话池/并发 | `Services/HostedAgentService.cs`、`Web/CrossProcessLease.cs` |
| 中间件 | `Middlewares/AgentMiddlewares.cs` + 其余 27 个文件（中间件、账本、工具闸门） |
| 工具路由 | `Tools/ToolRoutingCatalog.cs`、`Middlewares/ToolRouting.cs`、`Providers/ToolSetPolicy.cs` |
| 审批 | `Services/AgentService.cs`（判定）、`Services/AgentApprovalChannel.cs`、`Web/WebApprovalBroker.cs`、`Tools/ToolPermissionRules.cs`、`Tools/ToolAccessPolicy.cs` |
| 沙箱 | `Sandbox/JobObjectSandbox.cs`、`Sandbox/SandboxPolicy.cs` |
| 历史/压缩 | `Providers/VectorChatHistoryProvider.cs`、`Middlewares/CompactionMemoCache.cs`、`Services/RotationTuning.cs` |
| 技能 | `Providers/SkillLibrary.cs`、`Providers/SkillLibraryContextProvider.cs`、`Services/SkillService.cs` |
| 子 Agent | `Services/AgentRegistry.cs`、`Services/SubAgentHost.cs`、`Tools/SubAgentTools.cs` |
| Web/协议 | `Web/AgentWebHost.cs`、`Web/AgUiEvents.cs`、`Grpc/TestStudioA2AHandler.cs` |
| 评测 | `Eval/EvalRunner.cs`、`Eval/AgentMetrics.cs` |
| 宿主 | `AgentHost/Program.cs`、`AgentHost/HostPrepare.cs`、`AgentHost/Tui/TuiRunner.cs` |

### 8.2 术语

| 术语 | 含义 |
|---|---|
| 内循环 / 外循环 | 框架的"模型↔工具"循环 / 项目的"审批、插话、续写"循环 |
| 常驻 / 条件常驻 / 单调挂载 | 每轮都挂 / 满足客观状态才挂 / 一旦挂上在 TTL 内保持 |
| 四本账 | 运行预算、卡住检测、死信、副作用幂等 |
| 结局分类 | 取消 / 预算耗尽 / 空转 / 无终答 / 完成（`AgentOutcomeClassifier`） |
| Profile | 一类 Agent 的装配参数组合（Chat/Test/General/SubAgent/EvalJudge） |
| 渐进披露 | 技能只注入元数据，正文/引用/脚本按需读（`load_skill` 等） |

### 8.3 未确认问题（建议后续核实）

1. `RunInTerminal` 未包审批是**有意**（终端由用户可视化监督）还是遗漏？代码与 `RunShellCommand` 的对比更像遗漏（`AgentFactoryTools.cs:178-182` vs `:159-160`）。
2. Web 多租户是否共用同一数据根与同一 `ReadOnlyCallCache`？若是，缓存键不含会话就是实际泄露面（`ReadOnlyCallCache.cs:287-288`）。
3. `SandboxPolicy.AllowsWrite` 是否计划接入写文件工具？目前注释与实现不一致（`SandboxPolicy.cs:72-77`）。
4. `logs/*.txt` 的"改文件即生效"承诺对 `ReadOnlyCallCache` 不成立（`_loaded` 一次置真后不再重读，`:309-335`）；其他中间件是否同样，需要逐项验证。
5. 子 Agent 在 `host.AutoApproveAllTools` 下使用全量放行规则，是否符合"不可逆不吃 Auto"的产品口径（`AgentFactory.cs:832-837`）。

### 8.4 复现本文数字

```powershell
# C# 行数（含空行/注释，排除 bin/obj）
Get-ChildItem src/Agent -Recurse -File -Include *.cs |
  Where-Object { $_.FullName -notmatch '\\(bin|obj)\\' } |
  ForEach-Object { (Get-Content $_.FullName).Count } | Measure-Object -Sum

# 注册点
(rg -o "AIFunctionFactory\.Create" src/Agent --glob '!**/bin/**' | Measure-Object).Count

# 空 catch
(rg -U -o "catch\s*(\([^)]*\))?\s*\{\s*\}" src/Agent --glob '*.cs' | Measure-Object).Count

# 测试用例标注
(Select-String -Path (Get-ChildItem Tests -Recurse -Filter *.cs).FullName -Pattern '\[Fact').Count
```

---

### 结语

这套实现的真正价值，不在于"支持了多少工具"，而在于它把 **LLM 的不确定性**拆成了可管理的四类问题：**上下文（Provider 顺序 + 历史预算）、能力（工具路由 + 技能）、权限（审批管线 + 沙箱）、失败（预算/卡住/死信/幂等/评测）**。每一类都有代码级抓手，而不是只靠提示词。

它的问题也同样清晰：**抓手太多，且分散在巨型类、字符串契约与进程级静态状态里**。下一步的工程质量，取决于能否把"工具声明、权限声明、门禁断言"收敛成单一真源——这比再堆 50 个工具更能决定这套 Agent 能不能长期维护。