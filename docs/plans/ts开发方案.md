# TestStudio MAF 深度调研与开发方案

> 调研日期：2026-11-29  
> 对比项目：OpenDeepWiki、Microsoft Agent-Framework-Samples、scribe  
> 当前基线：TestStudio 工作树当前代码，而非仅 HEAD

## 0. 调研范围与仓库版本

三个参考仓库已拉取到 [maf-repo](file:///C:/Users/Administrator/Desktop/maf-repo)：

| 项目 | HEAD | 定位 |
|---|---|---|
| OpenDeepWiki | `7aa53b8427994da27d0bc44e35553f47fec83a33` | 仓库知识库/Wiki 生成应用 |
| Agent-Framework-Samples | `5b854b7e1c3838f17f41bcf2412ef79d7662db37` | MAF 官方模式与样例库 |
| scribe | `433df07d81eb2c7a9801b4532f3dc05b73653212` | 本地优先的 WPF 听写与 AI 清理应用 |

本轮为只读源码调研，没有修改 TestStudio 产品代码、启动对外服务、调用外部凭据或下载模型。

当前工作树已有未提交的 Agent 审计修复，因此以下以**当前工作树**为准：

- HostedAgentService 构造期实例不再被 LRU 淘汰，见 [HostedAgentService.cs:180](file:///C:/Users/Administrator/Desktop/TestStudio/src/Agent/Services/HostedAgentService.cs#L180)。
- Web 删除运行中会话会返回 409，见 [AgentWebHost.cs:573](file:///C:/Users/Administrator/Desktop/TestStudio/src/Agent/Web/AgentWebHost.cs#L573)。

这两项不再列为当前待开发缺口，但仍需提交和回归。

---

## 1. 总体判断

**TestStudio 不缺 MAF 接入，真正值得借鉴的是三个参考项目的“运行治理、失效恢复和隐私边界”，而不是它们的应用骨架。**

- TestStudio 已经在 MAF ChatClientAgent、Workflows、MCP、A2A、工具审批、动态工具路由、预算、会话历史和 Web 多用户方面走得比三个参考项目更完整。
- OpenDeepWiki 最值得学习的是**源码探索预算、统一 AI 执行上下文、数据库心跳租约和集群槽位**。
- Agent-Framework-Samples 最值得学习的是**审批与同一 Session 续跑、Workflow checkpoint/Resume、AG-UI 和 OpenTelemetry 接入方式**，但样例本身不是生产实现。
- scribe 最值得学习的是**准入快照与发送前复核、有界生命周期和降级、模型完整性校验、隐私日志和真实管道测试**。

建议优先落地：

1. 审批执行前复核。
2. Durable Run 注册表与事件重放。
3. Workflow checkpoint 与审批恢复。
4. 配额/长任务心跳租约。
5. 源码探索子预算。

---

## 2. 架构定位对比

| 项目 | 应用形态 | Agent/Workflow 编排 | 状态与记忆 | 主要优势 | 主要风险 |
|---|---|---|---|---|---|
| **OpenDeepWiki** | ASP.NET Core 模块化单体，EF Core + SQLite/PostgreSQL + HostedService；解决方案拆为应用、实体、EFCore、缓存和测试，见 [OpenDeepWiki.sln:18](file:///C:/Users/Administrator/Desktop/maf-repo/OpenDeepWiki/OpenDeepWiki.sln#L18) | 普通 C# 服务流水线、并行循环和数据库状态机；使用 `ChatClientAgent`，未使用 MAF Workflow/Handoff | 渠道历史进入 EF；Web 聊天每次随机 Session，历史主要由前端回传 | Wiki 长任务心跳、实例绑定、槽位领取较成熟 | 匿名聊天工具边界、仓库 ACL、Web 会话持久化不足 |
| **Agent-Framework-Samples** | 模式库：Console、Web、Workflow、AG-UI、DevUI、OTel 等多个独立样例 | 覆盖 Chat、Workflow、Fan-out/Fan-in、人工输入、MCP 审批 | InMemory、AgentSession/Thread、JSONL、文件 checkpoint | 官方 API 用法和实验模式最全 | 多数样例无认证、租户和 owner 隔离，不能直接当生产骨架 |
| **scribe** | WPF 托盘应用 + Core 类库 + 独立 WinUI3 录音覆盖层 + 本地语音模型，见 [Scribe.slnx:2](file:///C:/Users/Administrator/Desktop/maf-repo/scribe/Scribe.slnx#L2) | 各 provider 统一为 `AIAgent`；清理任务是无状态短调用，不是交互式会话 | 音频、设置、历史持久化；AI 清理本身不保留 Session | 本地优先、超时降级、隐私控制、模型校验、恢复和发布流程扎实 | 核心服务过大，provider/锁/超时高度耦合；Copilot 第三方 session 清理是 best-effort |
| **TestStudio** | WPF Prism 多模块工业桌面产品 + 共享 Agent 运行时 + AgentHost CLI/HTTP/SSE + React Web | ChatClientAgent + MAF Workflows + A2A + MCP + 动态工具路由 + 子 Agent | JSONL/SQLite/向量历史、会话导出导入、压缩、Goal 状态 | 工业工具、设备仲裁、审批、配额、监控、成本核算最完整 | 跨进程 durable run、审批恢复、Workflow checkpoint、租约心跳仍是缺口 |

### 2.1 OpenDeepWiki 架构要点

- MAF 1.7.0，偏“单 Agent + 工具”，见 [Directory.Packages.props:36](file:///C:/Users/Administrator/Desktop/maf-repo/OpenDeepWiki/Directory.Packages.props#L36)。
- 聊天入口动态挂 Git、文档、MCP、Skills，然后执行 `CreateSessionAsync` 和 `RunStreamingAsync`，见 [ChatAssistantService.cs:539](file:///C:/Users/Administrator/Desktop/maf-repo/OpenDeepWiki/src/OpenDeepWiki/Services/Chat/ChatAssistantService.cs#L539)。
- Wiki 长任务有 repository lock、cluster slot、heartbeat 和 stale recovery，见 [WikiGenerationConcurrencyService.cs:119](file:///C:/Users/Administrator/Desktop/maf-repo/OpenDeepWiki/src/OpenDeepWiki/Services/Repositories/WikiGenerationConcurrencyService.cs#L119)。
- `/api/v1/chat/stream` 未要求授权，见 [ChatAssistantEndpoints.cs:40](file:///C:/Users/Administrator/Desktop/maf-repo/OpenDeepWiki/src/OpenDeepWiki/Endpoints/ChatAssistantEndpoints.cs#L40)，但请求可携带仓库/分支并获得源码工具。这是安全反例，不能照搬。

### 2.2 Agent-Framework-Samples 架构要点

- 仓库是模式库，不是生产骨架。
- 覆盖 Workflow、RequestPort、checkpoint、AG-UI、DevUI、OTel，但版本和成熟度混杂。
- MCP 审批样例通过同一个 AgentSession 接收 `ToolApprovalRequestContent` 并继续运行，见 [AgentMCP.Console/Program.cs:51](file:///C:/Users/Administrator/Desktop/maf-repo/Agent-Framework-Samples/05.Providers/code_samples/dotNET/01-dotnet-agent-framework-aifoundry-mcp/AgentMCP.Console/Program.cs#L51)。
- Workflow 样例展示 JSON checkpoint 和 `ResumeStreamAsync`，见 [WorkflowRunner.cs:66](file:///C:/Users/Administrator/Desktop/maf-repo/Agent-Framework-Samples/09.Cases/MicrosoftFoundryWithAITKAndMAF/CreateWorkflowWithYAML/WorkflowRunner.cs#L66)、[WorkflowRunner.cs:101](file:///C:/Users/Administrator/Desktop/maf-repo/Agent-Framework-Samples/09.Cases/MicrosoftFoundryWithAITKAndMAF/CreateWorkflowWithYAML/WorkflowRunner.cs#L101)。
- AG-UI 最小接入是 `AddAGUI` + `MapAGUI`，见 [AGUI.Server/Program.cs:33](file:///C:/Users/Administrator/Desktop/maf-repo/Agent-Framework-Samples/09.Cases/GHModel.AI/GHModel.dotNET.AI/GHModel.dotNET.AI.Workflow.AGUI/GHModel.dotNET.AI.Workflow.AGUI.Server/Program.cs#L33)。
- 样例普遍缺少认证、租户和 owner 隔离；部分审批直接自动通过，不能用于真实工业执行。

### 2.3 scribe 架构要点

- 应用是托盘程序，Velopack 生命周期先于 WPF 初始化，见 [Program.cs:14](file:///C:/Users/Administrator/Desktop/maf-repo/scribe/src/Scribe.App/Program.cs#L14)。
- Core 负责音频、识别、持久化、后处理和 AI provider；WPF 主要负责引导和设置；WinUI3 覆盖层是独立进程。
- 所有 AI provider 统一为 `AIAgent`，清理调用本身无持久会话，见 [TextCleanupService.cs:26](file:///C:/Users/Administrator/Desktop/maf-repo/scribe/src/Scribe.Core/Cleanup/TextCleanupService.cs#L26)。
- Copilot 清理每次创建 session、发送后 detach 并 best-effort 删除，见 [GitHubCopilotCleanupAgent.cs:86](file:///C:/Users/Administrator/Desktop/maf-repo/scribe/src/Scribe.Core/Cleanup/GitHubCopilotCleanupAgent.cs#L86)。
- 本地语音使用 sherpa-onnx CPU 推理，模型加载有线程数限制和 warm-up，见 [TranscriptionService.cs:95](file:///C:/Users/Administrator/Desktop/maf-repo/scribe/src/Scribe.Core/Transcription/TranscriptionService.cs#L95)。
- 设置使用 SQLite 写事务和 revision，损坏文档保留恢复副本，见 [SettingsRepository.cs:132](file:///C:/Users/Administrator/Desktop/maf-repo/scribe/src/Scribe.Core/Persistence/SettingsRepository.cs#L132)、[SettingsRepository.cs:202](file:///C:/Users/Administrator/Desktop/maf-repo/scribe/src/Scribe.Core/Persistence/SettingsRepository.cs#L202)。
- Azure Key 使用 CurrentUser DPAPI 加密，见 [DpapiProtectedStringConverter.cs:8](file:///C:/Users/Administrator/Desktop/maf-repo/scribe/src/Scribe.Core/Security/DpapiProtectedStringConverter.cs#L8)。

### 2.4 MAF 使用深度

| 项目 | MAF 使用方式 | 评价 |
|---|---|---|
| OpenDeepWiki | `ChatClientAgent` + 工具 + 流式输出 | 足够简单，但 Workflow、审批恢复和跨进程 Session 不是重点 |
| Agent-Framework-Samples | Chat、Workflow、人工输入、AG-UI、OTel | API 覆盖广，但生产约束不足 |
| scribe | 多 provider 统一 `AIAgent`，无状态清理 | provider 边界清晰，但不适合直接替代交互式会话 |
| TestStudio | ChatClientAgent、Workflows、A2A、MCP、动态路由、审批、子 Agent | 综合使用最深，不能为了照搬样例而拆散现有链路 |

TestStudio 当前依赖：

- `Microsoft.Agents.AI.Tools.Shell` 1.11.1 preview
- `Microsoft.Agents.AI.Workflows` 1.15.0
- `Microsoft.Agents.AI.OpenAI` 1.28.0
- `Microsoft.Agents.AI.A2A` 1.15.0 preview
- `ModelContextProtocol` 2.4.0

见 [Agent.csproj:25](file:///C:/Users/Administrator/Desktop/TestStudio/src/Agent/Agent.csproj#L25)。

scribe 当前 MAF 为 1.27.0，并明确说明 OpenAI、MEAI、MAF adapter 需要成套升级，否则可能出现编译通过但运行时缺少成员，见 [Directory.Packages.props:93](file:///C:/Users/Administrator/Desktop/maf-repo/scribe/Directory.Packages.props#L93)、[Directory.Packages.props:125](file:///C:/Users/Administrator/Desktop/maf-repo/scribe/Directory.Packages.props#L125)。

---

## 3. TestStudio 已经领先或等价的能力

以下能力不建议重复建设。

### 3.1 统一客户端中间件链

`BuildClientChain` 统一装配 ToolRouting、TokenBudget、StuckNudge、ToolLogging、Usage、ChatClient、ModelRetry，且 ModelRetry 只重试模型请求，不重放已成功工具，见 [AgentFactory.cs:346](file:///C:/Users/Administrator/Desktop/TestStudio/src/Agent/Services/AgentFactory.cs#L346)。

### 3.2 预算与成本治理

`RunBudgetGuard` 已限制迭代、总工具数、相同参数重复和墙钟，见 [RunBudgetGuard.cs:95](file:///C:/Users/Administrator/Desktop/TestStudio/src/Agent/Middlewares/RunBudgetGuard.cs#L95)。

`TokenMeter` 已记录输入输出、缓存、费用和父子增量，见 [TokenMeter.cs:118](file:///C:/Users/Administrator/Desktop/TestStudio/src/Agent/Middlewares/TokenMeter.cs#L118)。

### 3.3 请求形状审计

`AgentRequestLog` 已记录 SessionId、RunId、模型、instructions/tool/message hash、token、cache、cost，见 [AgentRequestLog.cs:37](file:///C:/Users/Administrator/Desktop/TestStudio/src/Agent/Middlewares/AgentRequestLog.cs#L37)。

### 3.4 持久历史与压缩

`VectorChatHistoryProvider` 已做回放上限、字符预算、RAG 注入过滤和压缩，见 [VectorChatHistoryProvider.cs:13](file:///C:/Users/Administrator/Desktop/TestStudio/src/Agent/Providers/VectorChatHistoryProvider.cs#L13)。

### 3.5 MAF Workflow 与人工审核

`GenerationWorkflowRunner` 已消费 `RequestInfoEvent`、错误事件和输出事件，见 [GenerationWorkflow.cs:283](file:///C:/Users/Administrator/Desktop/TestStudio/src/Agent/Workflow/GenerationWorkflow.cs#L283)。缺的是持久化 checkpoint，不是 Workflow 本身。

### 3.6 Web 多用户与资源治理

React 前端已有工作区、审批、流式回答和 IndexedDB，见 [AgentWebUi/package.json:1](file:///C:/Users/Administrator/Desktop/TestStudio/src/AgentWebUi/package.json#L1)。

后端已有 `/metrics`、用户配额和资源仲裁；配额使用 SQLite 事务，见 [QuotaStore.cs:117](file:///C:/Users/Administrator/Desktop/TestStudio/src/Agent/Web/QuotaStore.cs#L117)。

### 3.7 OTLP 和 Prometheus

TestStudio 已有自定义 turn/tool span 和 OTLP JSON 输出，见 [TurnTrace.cs:37](file:///C:/Users/Administrator/Desktop/TestStudio/src/Core/Observability/TurnTrace.cs#L37)、[TurnTrace.cs:153](file:///C:/Users/Administrator/Desktop/TestStudio/src/Core/Observability/TurnTrace.cs#L153)。

后续应是“补齐标准 OTel 自动插桩”，不是从零引入可观测性。

### 3.8 工业领域能力

电气原理图、协议采集、部署、SSH、设备执行、测试执行和安全扫描是 TestStudio 的独有优势，三个参考项目没有等价能力。

---

## 4. 可直接借鉴的设计

这里的“直接”指设计模式可以直接落地，不代表复制代码。

### 4.1 准入快照 + 执行前复核

scribe 在真正发送前重新检查服务状态和接收方，防止“创建后、发送前配置被切换”的竞态，见 [TextCleanupService.cs:2860](file:///C:/Users/Administrator/Desktop/maf-repo/scribe/src/Scribe.Core/Cleanup/TextCleanupService.cs#L2860)。

Copilot 路径对 CreateSession 和 Send 分别做准入，见 [GitHubCopilotCleanupAgent.cs:133](file:///C:/Users/Administrator/Desktop/maf-repo/scribe/src/Scribe.Core/Cleanup/GitHubCopilotCleanupAgent.cs#L133)、[GitHubCopilotCleanupAgent.cs:149](file:///C:/Users/Administrator/Desktop/maf-repo/scribe/src/Scribe.Core/Cleanup/GitHubCopilotCleanupAgent.cs#L149)。

**TestStudio 落点：**

- 审批时冻结 `tenant/user/session/run/tool/参数哈希/资源目标/配置版本`。
- 工具真正产生副作用前再次检查：
  - 审批仍有效。
  - 用户仍有权。
  - 资源租约仍属于当前 run。
  - 配置版本未变化。
- 撤销、超时、切换用户、切换设备目标后，旧审批必须失效。

这比单纯增加一个审批弹窗更重要，能直接堵住审批与执行之间的 TOCTOU 窗口。

### 4.2 有界生命周期与降级

scribe 的本地清理超时 12 秒、云清理 45 秒、Copilot 120 秒，失败回退原文，核心听写不被可选 AI 拖死，见 [TextCleanupService.cs:52](file:///C:/Users/Administrator/Desktop/maf-repo/scribe/src/Scribe.Core/Cleanup/TextCleanupService.cs#L52)。

**TestStudio 落点：**

- 本地模型加载、嵌入、语音、浏览器启动、诊断导出、历史压缩都应有独立超时和取消。
- 可选 AI 能力失败时降级，不能阻塞测试执行、日志记录或设备控制。
- “停止”必须传到实际子进程、HTTP 请求和工具执行层，而不是只取消上层枚举。

### 4.3 模型/产物完整性校验

scribe 的模型安装先下载到 staging，再校验大小和 SHA-256，确认必需文件完整后才移动到正式目录，见 [TranscriptionModelInstaller.cs:38](file:///C:/Users/Administrator/Desktop/maf-repo/scribe/src/Scribe.Core/Transcription/TranscriptionModelInstaller.cs#L38)、[TranscriptionModelInstaller.cs:63](file:///C:/Users/Administrator/Desktop/maf-repo/scribe/src/Scribe.Core/Transcription/TranscriptionModelInstaller.cs#L63)。

**TestStudio 落点：**

- 本地嵌入/语音模型、外部工具包、浏览器驱动、插件包采用“staging → 校验 → 原子启用”。
- 校验内容包括 SHA-256、必需文件、架构和版本兼容性。
- 失败时保留旧可用版本，不能先删旧文件再安装新文件。scribe 当前先删 destination 再 move，这一点不应照搬。

### 4.4 脱敏诊断包与有界日志

scribe 的诊断包明确不包含数据库，并对历史日志做格式级脱敏，见 [DiagnosticsBundle.cs:24](file:///C:/Users/Administrator/Desktop/maf-repo/scribe/src/Scribe.Core/Diagnostics/DiagnosticsBundle.cs#L24)。

日志按 7 天、每日 16 MB、总计 64 MB 软预算治理，见 [LogRetentionPolicy.cs:37](file:///C:/Users/Administrator/Desktop/maf-repo/scribe/src/Scribe.Core/Diagnostics/LogRetentionPolicy.cs#L37)。

**TestStudio 落点：**

- 提供统一“诊断包”出口，只包含日志、环境报告和必要配置摘要，排除数据库、凭据、完整会话正文。
- 多用户 Web 日志按 tenant/user 脱敏，而不是只依赖通用 PII 正则。
- 对 LogModule、AgentHost、会话 JSONL、工具日志采用统一保留和容量策略。

### 4.5 真实管道离线 Evals

scribe 的 CI 在真实 x64/ARM64 Windows 上下载并校验模型，再跑单测、真实语音 fixture、生产 Core 场景和发布包架构检查，见 [ci.yml:29](file:///C:/Users/Administrator/Desktop/maf-repo/scribe/.github/workflows/ci.yml#L29)、[ci.yml:88](file:///C:/Users/Administrator/Desktop/maf-repo/scribe/.github/workflows/ci.yml#L88)、[ci.yml:117](file:///C:/Users/Administrator/Desktop/maf-repo/scribe/.github/workflows/ci.yml#L117)。

**TestStudio 落点：**

- 增加确定性离线场景：
  - 审批撤销。
  - 工具超时。
  - 进程被杀。
  - 数据库损坏。
  - 设置并发。
  - 配额超时。
  - 同会话双客户端。
  - 长任务超过 30 分钟。
- 不依赖 judge model 或外网，直接验证状态迁移、副作用次数和最终结果。

---

## 5. 需要适配后借鉴

### 5.1 Durable Run 注册表与事件重放

官方样例的审批必须回到同一个 `AgentSession` 继续运行，见 [AgentMCP.Console/Program.cs:51](file:///C:/Users/Administrator/Desktop/maf-repo/Agent-Framework-Samples/05.Providers/code_samples/dotNET/01-dotnet-agent-framework-aifoundry-mcp/AgentMCP.Console/Program.cs#L51)、[AgentMCP.Console/Program.cs:66](file:///C:/Users/Administrator/Desktop/maf-repo/Agent-Framework-Samples/05.Providers/code_samples/dotNET/01-dotnet-agent-framework-aifoundry-mcp/AgentMCP.Console/Program.cs#L66)。

TestStudio 当前 `HostedAgentService` 是进程内实例表，见 [HostedAgentService.cs:74](file:///C:/Users/Administrator/Desktop/TestStudio/src/Agent/Services/HostedAgentService.cs#L74)，还不是跨进程 durable run。

建议模型：

```text
(tenant, user, session, run)
  ├─ generation/version
  ├─ per-run CancellationTokenSource
  ├─ status: queued/running/waiting_approval/completed/failed/cancelled
  ├─ event_seq + last_event_id
  ├─ approval_id + args_hash + expires_at + owner
  └─ checkpoint_ref
```

验收标准：

- 两个客户端打开同一 session，不能互相取消或收到对方审批。
- 断线重连按 `event_seq` 补发，不重复执行工具。
- 进程重启后可识别孤儿 run，并明确“结果未知，不自动重放副作用工具”。

### 5.2 Workflow checkpoint 与人工输入恢复

官方样例用 `CheckpointManager.CreateJson` 和 `ResumeStreamAsync` 恢复人工输入，见 [WorkflowRunner.cs:66](file:///C:/Users/Administrator/Desktop/maf-repo/Agent-Framework-Samples/09.Cases/MicrosoftFoundryWithAITKAndMAF/CreateWorkflowWithYAML/WorkflowRunner.cs#L66)、[WorkflowRunner.cs:101](file:///C:/Users/Administrator/Desktop/maf-repo/Agent-Framework-Samples/09.Cases/MicrosoftFoundryWithAITKAndMAF/CreateWorkflowWithYAML/WorkflowRunner.cs#L101)。

TestStudio 已有 Workflow 和人工端口，但没有 checkpoint，见 [GenerationWorkflow.cs:283](file:///C:/Users/Administrator/Desktop/TestStudio/src/Agent/Workflow/GenerationWorkflow.cs#L283)。

建议：

- checkpoint 存数据库，不直接采用样例的目录 JSON。
- 保存 workflow version、run id、已完成 executor、待审批请求、输入/输出 hash。
- Resume 前校验版本和权限；旧版本 workflow 只能只读查看，不能继续执行。
- 无人工通道时维持 fail-closed，不能沿用样例中的自动批准。

### 5.3 配额与长任务心跳租约

OpenDeepWiki 的槽位领取使用条件更新，只有影响一行才算领取成功，并支持心跳与过期恢复，见 [WikiGenerationConcurrencyService.cs:119](file:///C:/Users/Administrator/Desktop/maf-repo/OpenDeepWiki/src/OpenDeepWiki/Services/Repositories/WikiGenerationConcurrencyService.cs#L119)、[WikiGenerationConcurrencyService.cs:178](file:///C:/Users/Administrator/Desktop/maf-repo/OpenDeepWiki/src/OpenDeepWiki/Services/Repositories/WikiGenerationConcurrencyService.cs#L178)、[WikiGenerationConcurrencyService.cs:280](file:///C:/Users/Administrator/Desktop/maf-repo/OpenDeepWiki/src/OpenDeepWiki/Services/Repositories/WikiGenerationConcurrencyService.cs#L280)。

TestStudio 的 SQLite 配额租约固定 30 分钟无心跳回收，见 [QuotaStore.cs:120](file:///C:/Users/Administrator/Desktop/TestStudio/src/Agent/Web/QuotaStore.cs#L120)、[QuotaStore.cs:287](file:///C:/Users/Administrator/Desktop/TestStudio/src/Agent/Web/QuotaStore.cs#L287)。真实工业长任务超过 30 分钟会被误判为死亡。

建议：

- `quota_leases` 增加 `heartbeat_at`、`owner_instance`、`lease_version`。
- 长任务每 30–60 秒续租；续租使用条件更新，避免旧实例覆盖新实例。
- 启动时恢复过期 slot；领取、续租、结算全部幂等。
- `ResourceArbiter` 已有 `Renew`，见 [ResourceArbiter.cs:87](file:///C:/Users/Administrator/Desktop/TestStudio/src/Core/Services/ResourceArbiter.cs#L87)，可复用其语义，但跨进程部分仍需数据库。

### 5.4 源码探索预算

OpenDeepWiki 对 List/Grep/Read 统一计数，耗尽后直接告诉模型停止探索并开始产出，见 [DocumentSourceToolBudget.cs:9](file:///C:/Users/Administrator/Desktop/maf-repo/OpenDeepWiki/src/OpenDeepWiki/Agents/Tools/DocumentSourceToolBudget.cs#L9)、[DocumentSourceToolBudget.cs:130](file:///C:/Users/Administrator/Desktop/maf-repo/OpenDeepWiki/src/OpenDeepWiki/Agents/Tools/DocumentSourceToolBudget.cs#L130)。

TestStudio 已有 `RunBudgetGuard`、`SearchFiles` 命中上限和 `ReadFile` 8000 字符截断，见 [SearchTools.cs:91](file:///C:/Users/Administrator/Desktop/TestStudio/src/Agent/Tools/SearchTools.cs#L91)、[BuiltinTools.cs:2980](file:///C:/Users/Administrator/Desktop/TestStudio/src/Agent/Tools/BuiltinTools.cs#L2980)，但缺少“每类读取预算 + 总探索次数 + 超预算早停指令”的统一门面。

建议：

- 在现有 `RunBudgetGuard` 下增加 source exploration 子预算，不另建平行系统。
- 每 run 限制 List/Grep/Read 次数和累计结果字符。
- 超预算返回结构化停止原因，引导模型基于已有证据回答，避免反复换关键词。

### 5.5 统一 AI 执行上下文

OpenDeepWiki 用 `AsyncLocal<AiExecutionContext>` 同时推 logger scope 和 Serilog 属性，见 [AiExecutionScope.cs:92](file:///C:/Users/Administrator/Desktop/maf-repo/OpenDeepWiki/src/OpenDeepWiki/Agents/AiExecutionScope.cs#L92)。

TestStudio 已有 `TokenMeter`、`AgentRequestLog`、`TurnTrace`、`ResourceOwner` 等 AsyncLocal。**不建议再建一套平行上下文**，而应扩展现有执行上下文，统一携带：

- tenant/user/app/session/run/message
- repository/workspace/branch
- model/provider
- workflow/executor/tool call id
- approval id 和 resource owner

### 5.6 标准 OpenTelemetry 自动插桩

官方样例订阅 `*Microsoft.Agents.AI` 的 ActivitySource 和 Meter，见 [Workflow.OpenTelemetry/Program.cs:46](file:///C:/Users/Administrator/Desktop/maf-repo/Agent-Framework-Samples/09.Cases/GHModel.AI/GHModel.dotNET.AI/GHModel.dotNET.AI.Workflow.OpenTelemetry/Program.cs#L46)。

TestStudio 已有手写 OTLP span，可以进一步补：

- MAF/HTTP 自动 span、W3C traceparent 传播。
- 标准 resource attributes 和 sampling。
- 高基数标签治理，避免把用户输入、完整工具参数写入 span。

官方样例的 `EnableSensitiveData = true`，见 [Workflow.OpenTelemetry/Program.cs:136](file:///C:/Users/Administrator/Desktop/maf-repo/Agent-Framework-Samples/09.Cases/GHModel.AI/GHModel.dotNET.AI/GHModel.dotNET.AI.Workflow.OpenTelemetry/Program.cs#L136)，不能照搬。

### 5.7 provider 边界与依赖锁步

scribe 明确记录了 OpenAI、MEAI、MAF adapter 必须成套升级，否则可能编译通过但运行时 `MissingMethodException`，见 [Directory.Packages.props:93](file:///C:/Users/Administrator/Desktop/maf-repo/scribe/Directory.Packages.props#L93)、[Directory.Packages.props:125](file:///C:/Users/Administrator/Desktop/maf-repo/scribe/Directory.Packages.props#L125)。

TestStudio 已使用多种 preview/stable MAF 包，建议：

- 建立 provider 兼容矩阵和真实 ChatClientAgent smoke test。
- 升级必须覆盖 Chat Completions、Responses、工具调用、流式、审批和 session 序列化。
- 保持 `AgentFactory` 作为唯一 provider/客户端装配边界，不按 scribe 的无状态清理模型改造交互式会话。

### 5.8 AG-UI 与 DevUI

- AG-UI 最小接入是 `AddAGUI` + `MapAGUI`，见 [AGUI.Server/Program.cs:33](file:///C:/Users/Administrator/Desktop/maf-repo/Agent-Framework-Samples/09.Cases/GHModel.AI/GHModel.dotNET.AI/GHModel.dotNET.AI.Workflow.AGUI/GHModel.dotNET.AI.Workflow.AGUI.Server/Program.cs#L33)、[AGUI.Server/Program.cs:88](file:///C:/Users/Administrator/Desktop/maf-repo/Agent-Framework-Samples/09.Cases/GHModel.AI/GHModel.dotNET.AI/GHModel.dotNET.AI.Workflow.AGUI/GHModel.dotNET.AI.Workflow.AGUI.Server/Program.cs#L88)。
- DevUI 样例通过 `AddAIAgent`、`AddWorkflow(...).AddAsAIAgent()` 注册，并仅在 Development 环境映射，见 [DevUI/Program.cs:102](file:///C:/Users/Administrator/Desktop/maf-repo/Agent-Framework-Samples/08.EvaluationAndTracing/dotNET/GHModel.dotNET.AI.Workflow.DevUI/Program.cs#L102)、[DevUI/Program.cs:121](file:///C:/Users/Administrator/Desktop/maf-repo/Agent-Framework-Samples/08.EvaluationAndTracing/dotNET/GHModel.dotNET.AI.Workflow.DevUI/Program.cs#L121)。

建议：

- AG-UI 只作为可选兼容端点，不替换 TestStudio 当前工业 SSE 和审批事件。
- DevUI 仅用于内网开发诊断，不暴露给终端用户。
- 两者都必须经过现有鉴权、owner 校验和审计层。

---

## 6. 明确不建议照搬

### 6.1 OpenDeepWiki 的匿名聊天工具入口

`/api/v1/chat/stream` 未要求授权，见 [ChatAssistantEndpoints.cs:40](file:///C:/Users/Administrator/Desktop/maf-repo/OpenDeepWiki/src/OpenDeepWiki/Endpoints/ChatAssistantEndpoints.cs#L40)，但请求可携带仓库/分支并获得源码工具。

TestStudio 面向工业设备和多用户，必须保持鉴权、owner 校验和工具授权。

### 6.2 OpenDeepWiki 的纯前端聊天历史模型

刷新后主要依赖前端回传 messages，服务端没有持久 MAF thread。TestStudio 已有 SQLite/向量/JSONL 历史，不能退化。

### 6.3 官方样例的自动批准

样例中的 `ApproveFunction`/`ApproveMCP` 直接批准，不能用于真实设备、SSH、部署或脚本执行。

### 6.4 官方样例的全量 HTTP body 日志

AG-UI 样例记录完整 request/response body 且 limit 为 `int.MaxValue`，见 [AGUI.Server/Program.cs:24](file:///C:/Users/Administrator/Desktop/maf-repo/Agent-Framework-Samples/09.Cases/GHModel.AI/GHModel.dotNET.AI/GHModel.dotNET.AI.Workflow.AGUI/GHModel.dotNET.AI.Workflow.AGUI.Server/Program.cs#L24)，不能用于工业生产日志。

### 6.5 文件目录 checkpoint 作为生产恢复方案

文件 checkpoint 适合 demo 和测试，不适合多实例、并发和权限隔离。TestStudio 应使用数据库 checkpoint + 版本化恢复。

### 6.6 scribe 每次清理新建/删除 Copilot session

该方式适合一次性无状态短文本，见 [GitHubCopilotCleanupAgent.cs:181](file:///C:/Users/Administrator/Desktop/maf-repo/scribe/src/Scribe.Core/Cleanup/GitHubCopilotCleanupAgent.cs#L181)。

TestStudio 是交互式 Agent，复制它会增加延迟、第三方存储和删除失败面。

### 6.7 拆散 TestStudio 的现有中间件链、审批链和资源仲裁

三个参考项目都没有 TestStudio 当前完整的多用户工业执行治理。为了“更像官方样例”而替换这些能力是净倒退。

---

## 7. 实施优先级与验收标准

| 优先级 | 建议 | 验收重点 |
|---|---|---|
| **P0** | 审批绑定 owner/tenant/run + nonce + 参数 hash + 过期时间；执行前复核 | 撤销后不能执行；错误用户 403；重复提交幂等；参数变化必须重新审批 |
| **P0** | Durable Run 注册表、每 run CTS、generation、事件序号重放 | 同 session 双客户端隔离；断线不丢审批；停止只影响当前 run；重启不重放副作用 |
| **P1** | Workflow 数据库 checkpoint + pending approval 持久化 | 进程重启后可恢复；版本不匹配拒绝续跑；无人工通道 fail-closed |
| **P1** | 配额/长任务心跳租约和原子槽位领取 | 超过 30 分钟的真实任务不被回收；旧实例不能续租或释放新实例锁 |
| **P1** | 在现有预算系统上增加源码探索子预算 | 超预算立即停止探索；累计字符、次数可观测；不重复现有工具上限 |
| **P1** | provider 依赖锁步与真实 API smoke test | 升级后 Chat/Responses/工具/流式/审批/session 全部通过 |
| **P1** | 脱敏诊断包、统一日志容量策略、离线场景 Evals | 诊断包不含数据库/凭据；损坏恢复、撤销、超时、进程被杀均有回归 |
| **P2** | 标准 OTel/MAF 自动插桩 | 默认不记录敏感数据；trace 能串联 run/tool/审批；采样和导出失败不影响主流程 |
| **P2** | 内部 DevUI、可选 AG-UI 兼容端点 | DevUI 仅内网；AG-UI 不替代现有工业 SSE 和审批事件 |
| **P2** | 如引入本地语音/嵌入模型，再采用 scribe 的模型生命周期模式 | staging、SHA-256、架构校验、空闲卸载、超时降级 |

---

## 8. 推荐落地顺序

### 第一阶段：安全与运行正确性

1. 审批执行前复核。
2. Durable Run 注册表。
3. 每 run 独立取消和事件序号。
4. 提交并回归当前 HostedAgentService/AgentWebHost 未提交修复。

### 第二阶段：恢复与长任务治理

1. Workflow checkpoint。
2. pending approval 持久化。
3. 配额和长任务心跳租约。
4. 数据库原子槽位领取。

### 第三阶段：效率与工程质量

1. 源码探索子预算。
2. provider 依赖锁步和 smoke test。
3. 脱敏诊断包与统一日志策略。
4. 确定性离线 Evals。

### 第四阶段：可观测性与生态兼容

1. 标准 OTel/MAF 自动插桩。
2. 内部 DevUI。
3. 可选 AG-UI 兼容端点。
4. 条件性引入本地模型生命周期治理。

---

## 9. 最终结论

优先落地“**审批执行前复核 + durable run + checkpoint + 心跳租约**”，这四项直接解决 TestStudio 当前最危险的生产运行问题；源码探索预算、统一执行上下文和诊断包可作为第二批增强。

不要采用三个参考项目的匿名工具入口、自动批准、全量敏感日志或无状态会话模型。TestStudio 应继续保留自己的工业领域能力、统一客户端链、工具审批、资源仲裁和多用户 Web 治理，只吸收参考项目在失效恢复和生命周期方面的成熟设计。
