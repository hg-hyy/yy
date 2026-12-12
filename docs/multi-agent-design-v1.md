# 多 Agent 协同落地方案 v1（工具委派路线）

> 状态：v1 已落地；**P1b（2026-11-15）扩到六个子 Agent 且接入确定性派发**；
> **P2（同日）改完授权模型与审批通道**，契约全绿（详见 §9）。
> 目标：让 TestStudio 从单 Agent 变成「主 Agent + 若干专职子 Agent」——
> 聊天 Agent 是主 Agent，把任务派给 `test-executor` / `artifact-builder` / `electrical-drafting`
> / `security-scanner` / `ops-runner` / `control-engineer`。
> 约束：**不改会话归属、不改委派深度上限、不改铁律 4（子 Agent 不反问用户）**。
> 授权真源与审批线程模型已在 P2 改写，v1 头部那两条旧约束（审批模型、ToolPool 语义）已作废。

---

## 0. 为什么选工具委派，不选框架 Handoff

`Microsoft.Agents.AI.Workflows` 1.15.0 已经在依赖里，官方确实提供了三条多 Agent 编排路：

| 官方 API | 语义 | 为什么 v1 不用 |
|---|---|---|
| `AgentWorkflowBuilder.CreateHandoffBuilderWith` | A 把**控制权**交给 B，B 接着跟用户说话 | 交接后「当前对话者是哪个 Agent」要重写会话归属、审批弹窗署名、历史导出，改动面大于收益 |
| `CreateGroupChatBuilderWith` | 多 Agent 群聊，由 orchestrator 决定谁发言 | 发言权不确定，token 成本不可控，UI 没有时间线概念 |
| `CreateMagenticBuilderWith` | 计划驱动的动态协调 | 同上，且需要一套 plan/ledger 持久化 |

**工具委派**：主 Agent 调一个普通工具 `RunSubAgent(agentKey, task, context?)`，工具内部
`CreateSubAgent(...)` → `SendAsync(...)` → 把结果字符串当工具返回值交回主 Agent。

- 控制权始终在主 Agent，用户看到的仍是一条对话；
- 会话持久化、取消传播复用现有通道（`ChatItem`、`CancellationToken`）；审批在 P2 起走
  `AgentApprovalChannel`（`UseToolApproval` 中间件不变，但弹窗改成任意线程可发起、
  全局串行、可取消 —— 见 §9）；
- 子 Agent 的中间过程想让用户看到，走 `SharedWorkspace` 黑板 + 时间线署名，不需要框架支持。

官方 A2A 那条路（`A2AService.GetTools()` 把远端 Agent 包成 `AIFunction`）已经是**同构的先例**：
一个 Agent 变成一个工具。子 Agent 只是本地版的它。

---

## 1. 资产形态：Agent 定义 = md + YAML frontmatter

抄 Qoder 的子 Agent 规范，也抄本仓库已有的技能双根结构（`SkillPaths.cs`）。

### 1.1 两棵根

```
{BaseDirectory}/TestStudio/DefaultAgents   ← 发行库（随构建产物发布，只读）
<工作区>/Templates/AgentTemplates          ← overlay（用户自建 / 本地改过）
```

同名时 overlay 压住发行库，与 `SkillPaths.ReleaseRoot` / `Templates/SkillTemplates` 完全同构。
基线戳文件沿用 `.agent-baseline.json`，未改动的旧整包副本挪 `_legacy`。

新增 `FolderCategory.AgentTemplates = 27`（`TestEnums.cs` 当前枚举止于 `ElectricalDesign = 26`）。
`StorageService.IsTemplateCategory` 用 `ToString().Contains("Templates")` 判定，新枚举天然归模板侧，
只需在 `GetFolder` 的 sub 映射里补一行 `AgentTemplates => "AgentTemplates"`。

### 1.2 字段

```markdown
---
name: test-executor
description: 执行测试用例并回报事实。当需要跑用例、复现失败、采集日志时派给它的任务。
tools: [RunTestStep, ReadFile, WriteFile, shared_workspace_read]   # 必填，见第 2 节铁律
model: inherit            # inherit | 具体模型名
maxTurns: 20
timeoutMins: 15
shell: none               # none | persistent | ephemeral
skills: []
---

正文 = 该子 Agent 的 system instructions（职责、纪律、交付格式）。
```

`description` 是**委派触发依据**——它进主 Agent 的工具目录，写得含糊就派不准。

---

## 2. 铁律

1. **工具集必须显式声明，不给默认。**
   `tools` 缺失或为空 ⇒ `AgentRegistry` 拒绝加载该 Agent 并在日志里报错，
   **绝不回退「最小可用集」**。静默给一套工具等于静默授权，出问题时无法追溯是谁给的权限。

2. **子 Agent 不得新建 persistent shell。**
   `SubAgentHost` 把主 Agent 已有的 `persistentShell` 实例**注入**子 Agent；
   只有 frontmatter 写了 `shell: persistent` 的 Agent 才拿到它。
   harness 断言：`CreateSubAgent` 这条路径上不出现 `new LocalShellExecutor`。
   （现状：`AgentFactory.cs:645-665` 每次 `CreateChatAgent` 都 new 一个，子 Agent 若照抄会一次起 N 个 shell。）

3. **委派深度上限 2**（主 → 子 → 孙）。第 3 层起 `RunSubAgent` 工具不挂载。

4. **子 Agent 不给 `RequestApproval` 之外的交互能力**——不能反问用户，只能返回「需要澄清」。
   一个会同时反问三个人的系统没法审批。
   ★ P2 把「需要澄清」定成结构化契约：`需要澄清：<缺什么>；<为什么必须知道>；<可选方案>`，
   子 Agent 不必等回答、直接收尾；主 Agent 把多个子 Agent 的澄清项**合并成一次 `AskUser`**
   （`ToolGapPolicy` 的「多路澄清合并」段）。铁律本身没放松：子 Agent 仍不挂 `InteractionTools`。

5. **委派失败不自动重试，但连败必须闭嘴。**
   失败/超时一律作为工具返回值如实交回主 Agent（带过程块与用时），**框架不做任何自动重试**——
   委派是有副作用的（写过文件、跑过命令），原样重跑等于二次破坏，要不要重来由主 Agent 判断。
   但模型拿到一条失败结果的默认动作就是再派一次，而一次动辄几分钟超时，所以同一 key 在本次装配内
   **连续失败 ≥2 次**时，返回值里明确要求它停止重派、把原因转述给用户。
   这是**软闸**（只改提示文案），不做硬拒绝：硬拒绝会把用户锁死——偶发一次失败就再也派不动这个 Agent，
   而这轮装配不会重建。成功即清零；用户点停止不计入（那是用户意图，不是任务失败）；
   派错 key / 空任务 / 被停用 / 深度到顶属于**拒绝**，也不算失败。

---

## 3. 首批三个 Agent 与其执行通道

本仓库有 4 条现成执行通道（+1 条技能脚本通道），先说清它们是谁的：

| 通道 | 实现 | 状态 | 给谁 |
|---|---|---|---|
| `run_shell` | `LocalShellExecutor` 持久进程，300s 超时，需审批 | 有状态，共享 | `electrical-drafting` |
| `RunShellCommand` | `cmd /c` + `chcp 65001` | 一次性 | 主 Agent 保留，子 Agent 不默认给 |
| `RunScript` | `InterpreterMap`（.py/.pyw/.js/.mjs/.cjs/.ts/.ps1/.sh/.bat/.cmd） | 一次性 | `artifact-builder` |
| `RunPythonSandbox` | `python -E -s -X utf8` | 一次性；**不是 OS 级沙箱**，别当安全边界 | 暂不给子 Agent |
| `SubprocessScriptRunner` | 技能脚本专用，解释器表更窄（无 .ts/.pyw） | 一次性 | 技能内部 |

本机实测可用：node v24.16.0 / python 3.13.11 / pwsh 7.6.9 / powershell 5.1。

分工：

- **`test-executor`**：**不给任何 shell**。它只做「执行测试步骤 → 读结果 → 写黑板」。
  理由：测试执行已由 `ITestAgentContext` + Playwright 工具链覆盖，给 shell 只会让它绕过编排自己跑命令。
- **`electrical-drafting`**：`shell: persistent`，共享父的 `persistentShell`。
  理由：出图脚本是一条有 cwd 依赖的链（生成 → 校验 → 重跑），换进程就丢工作目录。
- **`artifact-builder`**：`RunScript` + 文件读写，不给 `run_shell`。
  理由：一次性进程无状态残留，将来要并行也不用先解决 shell 归属。

### P1b 扩到六个（2026-11-15）

用户提出「聊天是主 Agent，按问题派给测试 / 生成 / 自控 / 安全 / 运维」。评估结论：
**token 问题用按需挂载（P0）解，职责覆盖才用子 Agent 解**，两者不能互相替代。新增三份定义：

| key | 领域 | 工具 | shell |
|---|---|---|---|
| `security-scanner` | GVM/Nmap/Nuclei 扫描编排、报告与缺陷归集 | 10 个扫描工具 + 黑板 | none |
| `ops-runner` | SSH / 终端 / 一次性命令 / MCP 服务 | ConnectHost 等 10 个 + 黑板 | none |
| `control-engineer` | PLC 程序 / 梯形图 / IO 表 / 位号 / 联锁 | 控制模式那批 8 个 + 黑板 | none |

`control-engineer` 与既有 `electrical-drafting` 明确分工：前者产出**逻辑与配置**，后者才持有
共享持久 shell 和出图技能、产出 `.elecproj` 与图。二者 `skills:` 都不重复声明。

**派发不再靠模型自己从目录里挑**：`SubAgentRoutePolicy` 复用现成的
`ToolRoutingCatalog.MatchGroups` + `IntentLexicon` 的两个委派路由词，零额外 LLM 调用给出
「本轮建议派给谁」，由 `SubAgentRoutingHintProvider` 按轮注入一行短提示（放 provider 链尾，
只在命中领域时注入，普通问答零成本）。提示是**建议**，不是拦截：主 Agent 仍可自己干，
也不改 `ChatOptions.Tools`。三道过滤在注入前完成 —— 停用名单、定义未加载、**子 Agent 授权池**里
一个可用**领域**工具都没有（后者与 `CatalogForPrompt` 的「本次不可用」共用
`AgentRegistry.SpecialTools`，但方向相反：目录排除黑板是为了不误报，路由排除黑板是因为
「只会写黑板」不算能力）。

### P1c 文档侧两个子 Agent（2026-11-16）

用户提出「需要分析需求的子 Agent、阅读系统架构与设计方案的子 Agent」。按 P1b 同一套模式落地：

| key | 领域 | 工具 | shell |
|---|---|---|---|
| `requirements-analyst` | 需求清单（FR 编号 / 验收标准 / 边界异常流）/ 测试点 / 疑问清单 | 文档读写 11 个 + 黑板 | none |
| `architecture-reader` | 模块地图 / 接口与数据流清单 / 可测点与非功能约束 / 风险 | 文档读写 11 个 + 黑板 | none |

- 两个词集刻意不重叠：前者回答「**要做什么**、验收是什么」，后者回答「**系统是什么样**、动了哪里牵连什么」。
- 引用必须带锚点（`文件 §小节：「原文短句」`）；架构图读不了就要求文本形态，不许照文件名编模块。
- 委派路由接进 `SubAgentRoutePolicy`（`IntentLexicon` 新增 `DispatchRequirements / DispatchArchitecture`，
  全部 AND 组合防单词误报——「这个需求怎么实现」不触发）；看门人同步到 8 份定义。
- 均无 shell、不生成用例；产物默认进黑板（`requirements/*`、`architecture/*` 槽位），
  任务明确要求时才落盘文件。

✅ **P2 已改 `ToolPool` 授权语义**（§9）：子 Agent 按 frontmatter 的 `tools` 独立授权，
UI 勾选退为「父 Agent 可见范围」；`DisabledTools` 全局否决、停用 key、strict 逃生开关三道闸
由 `SubAgentToolGrant` 统一判定。聊天模式没勾扫描工具，路由照常推荐 `security-scanner`，
且它真能拿到 10 个扫描工具 —— 这正是 P1b 时做不到的那一件事。

---

## 4. 上下文怎么传：黑板，不靠参数复读

`SharedWorkspace`（`src/Core/Services/SharedWorkspace.cs`）已经具备需要的性质：
按会话分区、单条 ≤4000 字符、快照 ≤6000 字符、作者署名 + 时间戳、同 key 后写覆盖。

约定：

```
execution/summary     test-executor 写：跑到第几步、几条失败
execution/failures    test-executor 写：失败清单 + 错误栈摘要
drafting/pages        electrical-drafting 写：出了哪几页、校验四项数字
artifacts/index       artifact-builder 写：生成了哪些文件、绝对路径
```

主 Agent 派活时把**要读哪几个 key** 写进 `task` 文本；子 Agent 通过
`ReadWorkspace` / `PostWorkspace` 工具读写（真实 `AIFunction.Name`，注册在
`SharedWorkspaceTools.AsFunctions`，不是设计期随手写的蛇形名）。
黑板**不进** `AIContext.Instructions`（拉取式，按轮计费的东西不能白送）。
子 Agent 的黑板作者署名用 `descriptor.Key`（不是 `ChatAgent`），这样读到的每条事实知道是谁写的。

---

## 5. 代码改动清单

### 新增

| 文件 | 内容 |
|---|---|
| `src/Core/Models/AgentDescriptor.cs` | frontmatter 解析后的模型：`Key/Aliases/Name/Description/Tools/Model/MaxTurns/TimeoutMins/Shell/Skills/Instructions/SourceDir/IsFromReleaseRoot` |
| `src/Agent/Services/AgentRegistry.cs` | 扫描两棵根 → 解析 → overlay 压制发行库 → `Find(keyOrAlias)` / `CatalogForPrompt()`；`tools` 缺失即拒绝 |
| `src/Agent/Services/SubAgentHost.cs` | 持有父 `persistentShell`、当前会话 id、委派深度计数；`CreateSubAgent(d)` 的实现落点 |
| `src/Agent/Tools/SubAgentTools.cs` | `ListSubAgents()`、`RunSubAgent(agentKey, task, context?)` |
| `src/Agent/Services/DelegationTrace.cs` | 委派留痕的格式（P5）：过程块拼装 + 历史恢复渲染，两处认同一个标记串 |
| `src/ChatModule/tools/verify-subagent/` | harness，断言见第 7 节 |
| `src/ChatModule/ViewModels/SubAgentOption.cs` | 工具面板里的一行子 Agent：名字/职责/工具集/shell 归属/来源 + 停用开关，全部由 `AgentDescriptor` 映射（界面不自己编描述） |
| `Templates/AgentTemplates/*.md` × 3 + `TestStudio/DefaultAgents` 发行副本 | 首批三个 Agent |
| `src/Agent/Tools/SubAgentRoutePolicy.cs` | 确定性派发判据（组/词 → key），纯函数 |
| `src/Agent/Providers/SubAgentRoutingHintProvider.cs` | 按轮注入一行派发建议，三道过滤后给 Instructions |
| `Templates/DefaultAgents/{security-scanner,ops-runner,control-engineer}.md` | P1b 三份新定义（csproj 通配分发，无需改构建文件） |
| `src/Agent/Tools/SubAgentToolGrant.cs` | **P2**：独立授权的单一真源（纯函数），构造期 / 装配期 / 实例期共用 |
| `src/Agent/Services/AgentApprovalChannel.cs` | **P2**：审批统一通道（全局串行、任意线程可发起、可取消、fail-closed） |

### 修改（P1–P3 + P5 完成后按实况回写；电气那行已随 P6 作废移除）

| 位置 | 改动 |
|---|---|
| `src/Agent/Services/AgentFactory.cs` | `CreateSubAgent(AgentDescriptor, SubAgentHost)`；在 `CreateChatAgent` 工具装配末尾按 `ToolModel.IsSubAgentEnabled` + 「真扫到定义」两道闸挂载 `ListSubAgents` / `RunSubAgent`，并把目录追加进 identity 提示词 |
| `src/Core/Enums/TestEnums.cs:213` | `FolderCategory.AgentTemplates = 27`（枚举原尾是 `ElectricalDesign = 26`）。`StorageService.IsTemplateCategory` 靠 `Contains("Templates")` 判定，新类别天然被认成模板根，不用改判断 |
| `src/Tools/Services/StorageService.cs` | `GetFolder` 的模板子目录映射加 `AgentTemplates`；启动播种目录 |
| `src/Core/Models/ConfigModel.cs:97` | `ToolModel.IsSubAgentEnabled`（默认 `true`，与 `IsA2AEnabled` 同层级持久化）+ `ToolModel.SubAgentsDisabled`（记**停用**名单，新定义默认就能派） |
| `src/Agent/Agent.csproj` | `Templates\DefaultAgents\*.md` → `%(TargetPath)=TestStudio\DefaultAgents\...`（沿用 DefaultSkills 的路径铁律：拷贝目标由 TargetPath 决定，不是 Link） |
| `src/TestStudio/App.xaml.cs` | `RegisterSingleton<AgentRegistry>()` |
| `src/Core/Events/AppEvents.cs` | `SubAgentActivityEvent : PubSubEvent<string>`（放 Core：Agent 侧广播、ChatModule 侧订阅，不能反向依赖） |
| `src/Agent/Services/SubAgentHost.cs` | 增 `Emitter`（广播通道）与 `DeniedKeys`/`IsDenied`，两者都随 `ForChild` 向下透传 |
| `src/Agent/Tools/SubAgentTools.cs` | `ListSubAgents` 按 `DeniedKeys` 过滤目录；`RunSubAgent` 在**建实例与广播之前**拒绝停用项；开始/结束各发一次活动事件 |
| `src/Agent/Services/AgentService.cs` | 构造增 `approvalOwner`：审批弹窗写「子 Agent「测试执行员」请求…」，日志与「等待审批」行带 `[名字]` 前缀；时间线把 `RunSubAgent` 显示成 `RunSubAgent → {key}`；P5 再增本次调用的过程轨迹（工具顺序 + 审批次数），历史恢复改走 `DelegationTrace.RenderForHistory` |
| ChatPanel VM/View（P3 已完） | 委派总闸开关 + 子 Agent 勾选清单（`SubAgentOption`，与目录同源）+ 即时落盘 + 勾选变化计入「Agent 与已装配工具不同步」+ 订阅活动事件显示「🤝 谁在干什么」（按配对计数，嵌套委派不会被子层清掉外层） |

### 与计划的三处偏差（实现时发现，已按更优解落地）

1. **`CreateSubAgent` 不上 `IAgentFactory`**。`SubAgentHost` 持有 `LocalShellExecutor`（在 Agent 程序集），
   Core 不能反向引用 Agent —— 接口化会变成循环引用。改成 `SubAgentHost.Factory`
   （`Func<AgentDescriptor, SubAgentHost, IAgentService>`，装配时指向 `AgentFactory.CreateSubAgent`）。
   只有 `SubAgentTools` 调它，没有第二个消费者，不为它预留抽象。
2. ~~**子 Agent 的工具池 = 父在 UI 白名单过滤后的那一份**~~ —— **P2 已推翻**。
   v1 这么做是为了「用户取消勾选的能力整个产品都不该用」，但它顺带把「主 Agent 只挂通用工具、
   领域工具归子 Agent」锁死了。P2 改成：定义即授权，UI 勾选只管父可见范围；
   全局否决改用 `ToolModel.DisabledTools`（工具级、主子一视同仁），并留 `SubAgentStrictWhitelist`
   逃生开关回到旧语义。注册表侧「声明了但池里没有」的日志保留，原因文案改成
   拼错 / 全局否决 / strict 未启用 / 非内置。详见 §9。
3. **技能只加载 `skills:` 点名的那几个**。`AgentSkillsProvider` 会附带三个工具 + 技能目录注入，
   全量放行等于让每个子 Agent 白背整本技能清单，还会诱导它去干定义外的事。

### P6 作废：电气 5 个硬编码角色不收敛（结论，不是待办）

摸底（2026-11-04）后与铁律 1 正面相撞，用户决定**不收敛**，理由记在这里防止重新提。

涉及站点：`ElectricalDesignViewModel.cs` 的 `ElectricalAuditor` / `ElectricalGenerator` /
`ElectricalSystemDiagram` / `MultiSheetElectricalArchitect` / `PlcProgrammer`，外加
`AiCreateComponentDialogViewModel.cs` 的 `ComponentGenerator`。六个全部走
`IAgentFactory.CreateGeneralAgent(name, instructions)`：无工具、无技能、无 shell、不套
`UseToolApproval`，单次 `SendAsync` 出文本，由 UI 按钮直接触发。

为什么不能收进 `AgentDescriptor`：

1. **铁律 1 要求显式声明工具，而它们真的没有工具**（prompt-only 生成器）。要收敛只有两条路：
   给它们声明用不到的工具（假声明，注册表与目录会展示不存在的能力），或者给铁律开一个
   「prompt-only 种类允许 `tools:` 空」的豁免分支（把「不给默认」变成「有一种情况不给也合法」）。
   两条都是在削弱这条用户锁死的铁律，而收益只是少写几行 C#。
2. **它们的 instructions 是运行时拼出来的**，不是文件里的静态正文：`ElectricalService.BuildAuditPromptAsync`
   / `BuildGenerationPromptAsync` 把活的符号注册表 `{{COMPONENT_TABLE}}` 注入提示词。
   定义文件的定位是「可编辑的静态人设 + 能力边界」，把每次执行都不同的数据塞进去会让定义文件失去意义，
   而把正文拆成「文件里的壳 + 运行时的肉」又会让 UI 编辑的定义与实际执行的提示词脱节。
3. **它们不参与委派**。主 Agent 不会（也不该）把「画一张原理图」派给 `ElectricalGenerator`——
   那条路径的入口是电气面板的按钮，产物直接回写画布，不经过 `RunSubAgent`、不产生委派留痕、
   没有父子会话关系。收进注册表只会让委派目录多出一批**点了会失败**的假可派项。
4. 收敛还要求 key 过 kebab-case 正则（`ElectricalGenerator` 直接不合法），等于同时改角色名——
   而 `run-sut-suite` 的 fake 与既有日志检索都按这些名字写死。

**因此 v1 的边界写清**：`AgentDescriptor` 体系只覆盖「可被主 Agent 委派的 Agent」，
UI 触发的 prompt-only 生成器不在内。将来若真要让电气生成走工具（例如让 AI 自己查符号表、
自己校验坐标），那时它自然有工具可声明，再按正常路径建定义，而不是现在为它预留豁免。

---

## 6. 四个坑（先记下来，实施时逐个验）

1. **persistent shell 重复创建** —— 见铁律 2；`AgentFactory.cs:645-665` 是现状根因。
2. **工具 schema 重复计费** —— 子 Agent 每次 `CreateSubAgent` 都要把整套工具定义再送一遍。
   已缓解：`SubAgentHost` 按 `CacheKey = key|shell|maxTurns|工具集（排序后）` 缓存实例，同一定义只建一个；
   定义改了（多一个工具、shell 归属变了）键就变，会重建而不是拿旧实例凑合。
   没放进会话 id：本轮会话内父只装配一次，加了反而在同会话重建时白建。
3. **会话导出只覆盖主 Agent** —— 子 Agent 挂的是内存历史（一次委派 = 一段独立上下文），它内部走了哪几步本来无处可查。
   P5 的解法：把过程块拼在 `RunSubAgent` 的返回值末尾（最多 12 步 + 审批次数），这条工具结果消息会随父会话进向量库，
   重开会话还在；恢复侧因此不能再用「一律截 150 字」，改由 `DelegationTrace.RenderForHistory` 保住过程块、只省正文。
   P3 又把时间线补成 `RunSubAgent → {key}`，恢复历史后先看得出派给了谁。
4. **取消不传播** —— `RunSubAgent` 必须把**父的 `CancellationToken`** 一路传到子 Agent 的 `SendAsync`，
   否则用户点停止后子 Agent 还在跑，`verify-stop-cancel` 那条链会退化。

---

## 7. harness 断言（`verify-subagent`，P1/P1b/P2/P2b/P3/P5 + 失败处置已绿：见 §8 排期）

命令：`dotnet run --project src/ChatModule/tools/verify-subagent`（**不要**加 `--no-build`）。

| 组 | 覆盖 |
|---|---|
| T1 | 两棵根的顺序：工作区 overlay 优先、发行库只读引用 |
| T2 | 铁律「工具集必须显式声明」——缺 `tools`、`tools: []`、`tools:` 空值都被拒且**不静默回退**，拒绝信息点名文件与字段 |
| T3 | 必填项与非法 key（缺 description / 无 frontmatter / 大写 key） |
| T4 | overlay 压制同名发行库 + `ShadowsRelease` + `IsInReleaseRoot` + `_` 前缀跳过 |
| T5 | 列表解析：行内 `[a, b]`、块序列 `- x`、中文分号、去重、无方括号逗号串 |
| T6 | 标量与钳制：`maxTurns`/`timeoutMins` 越界回退默认；未知 `shell` 按 none（宁可少给权限）并警告 |
| T7 | `Find`（key 大小写不敏感 / 别名 / 空输入不炸）与不可委派时的可读提示 |
| T8 | 委派目录带工具集、shell、步数；超长 description 截断入目录、只警告不拒载 |
| T9 | 改定义自动生效（内容指纹），非 `.md` 文件改动不触发重扫 |
| T10 | `UnknownTools` 对得上真实工具名，拼错被点名而非静默丢 |
| T11 | 正文完整作为 instructions；空正文照常加载但进警告 |
| T12 | 空态：无根无定义 → 空目录 + 「定义可以放在哪」的提示；发行库归位后按内容重建缓存 |
| T13 | 构建期分发：`TestStudio/DefaultAgents` 里真有产品自带定义（csproj 路径铁律） |
| T14 | shell 铁律静态扫描：全工厂只 `new` 一次持久 shell；`CreateSubAgent` 体内无 `new LocalShellExecutor`、只从 `host.PersistentShell` 取、只有声明 `persistent` 才给、不接管 disposables |
| T15 | 实例复用与缓存键敏感性（工具集、shell 归属） |
| T16 | 委派闸口：返回值署名+用时、回复原样交回、提示词自包含、要求写黑板、走审批链、派错 key 不顶包、空任务不派、**深度到顶拒绝且零调用**、取消一路传到子 Agent 并原样抛出、`ListSubAgents` 报深度现状与工具集 |
| T17 | 首批三个定义本身合法：加载、shell 归属、点名技能、`test-executor` 无任何 shell 通道、三者都接黑板、description ≤200 字 |
| T18 | 停用名单（`ToolModel.SubAgentsDisabled`）四处都生效：`RunSubAgent` 拒绝且**零调用**、拒绝理由点名 key、大小写不敏感、`ForChild` 向下透传、目录过滤、`ListSubAgents` 用同一份名单 |
| T18b | 委派广播（真 `EventAggregator`）：一次委派正好两条（开始带「谁在干什么」、结束空串收行），被停用的一律不广播——拦在 `PublishActivity` 之前 |
| T19 | 委派 UI 契约静态扫描：面板读回/写回总闸与停用名单、每次打开重扫定义、勾选变化算「与已装配 Agent 不同步」、广播有订阅且发送结束兜底清行、XAML 两处绑定齐、装配处两道闸、`approvalOwner` 与 `OwnerTag`/时间线 `→ {key}` 署名、`SubAgentActivityEvent` 定义在 Core |
| T20 | 委派留痕（P5）：过程块逐步列工具且嵌套委派写成 `RunSubAgent → {key}`、无动静不塞块、最多 12 步、恢复后过程块整块留住而正文照省、普通工具结果仍走原截断、短结果不多打省略号；再加三条接线扫描（每次调用清零轨迹、恢复走同一份渲染、成功/空回复/超时/失败四条出口都带块） |
| T21 | 失败处置（铁律 5）：失败原样回主 Agent、第一次还留重派判断、连败 2 次要求转述用户、成功清零、用户取消不计入连败、拒绝类（派错 key/空任务）不进计数 |
| T22 | P1b：六份定义都加载/都接黑板/description ≤200、新增三份 `shell=none` 且工具名真实、只有绘图员持持久 shell；确定性派发的覆盖（每个 key 至少一条命中路径）、领域映射、普通问答零推荐、逐字稳定、Hint 形状、授权池能力过滤、策略零 LLM 调用、provider 三道过滤与链尾注册、SpecialTools 单一真源 |
| T23 | **P2 授权模型**：定义声明并集 / 停用 key / 全局否决 / strict 逃生开关的运行时判据；构造期「父可见 ∪ 子声明」；`ToolPool = subPool` 且旧白名单交集那行不许回来；目录与路由同源；父与 `RequestTools` 池都剔除禁用；实例层第二道否决 + 缺工具提示按实际装配算；`ForChild` 透传；两项配置落盘；主 Agent 纪律同步；铁律 4 的结构化澄清 |
| C19–C22 | `verify-tool-approval` 里 P2 的审批通道：全局串行闸门、认 Dispatcher 不认 SynchronizationContext、取消=拒绝 / 无 UI=fail-closed、两条审批循环传 `ct`、`StartSubAgent` 改跑线程池 |

T18 的 `ListSubAgents` 那条一度把「同名压制提示」（`- test-executor.md：已由 Overlay 版本生效`）当成目录项，
所以断言只匹配目录区：先按 `定义加载提示` 截断再逐行比 `- {key}`。这是 harness 的坑，不是产品的。

设计期列的 8 条里，第 2 条「基线未改动的整包副本挪 `_legacy`」属于技能库那套版本戳机制，Agent 定义当前
没有下发基线（`AgentPaths.BaselineFileName` 已预留），改由 T4 的 `_` 前缀跳过 + T9 内容指纹覆盖；
第 7 条「跑完必然写 `execution/summary`」是行为约定，靠定义正文约束，不做静态断言。

---

## 8. 排期

| 阶段 | 交付 | 验收 | 状态 |
|---|---|---|---|
| **P1** | `AgentDescriptor`、`AgentRegistry`、`FolderCategory.AgentTemplates` | Registry 单测 + harness 断言 1、2、8 | ✅ T1–T13 |
| **P2** | `SubAgentHost`、`CreateSubAgent`、`SubAgentTools`，主 Agent 挂载 | 断言 3、4、5、6 | ✅ T14–T17，91/0 |
| **P3** | UI 开关 + 勾选 + 时间线/审批署名 + 配置持久化 | 手工走查：派一次活，看得懂谁在干活 | ✅ T18/T18b/T19，119/0；**界面走查未做**（这里起不了 WPF），开关生效与 🤝 那行仍需人工确认 |
| **P4** | 首批三个 Agent md（发行库 + overlay 双份） | 断言 7；一句话派活能跑通 | ✅ 定义已进发行库并随构建分发 |
| **P5** | 会话导出含子 Agent 时间线 | 导出的 json 重开可复现协作过程 | ✅ T20，129/0（做法：过程块随 `RunSubAgent` 的工具结果进向量库，恢复侧保住块、省正文） |
| **P6** | 电气模块 5 个硬编码角色收敛 | `verify-electrical-ui-contract` 零回归 | ❌ 作废（见 §5 末：它们是 UI 触发的 prompt-only 生成器，不参与委派，收敛只能靠给铁律 1 开豁免换）；电气代码零改动，harness 305/0 复跑确认 |
| **P1b** | 补安全/运维/自控三份定义 + 确定性派发 | `verify-subagent` T22 + `SubAgentRoutePolicyTests`、`verify-all.sh` 11/0 | ✅ 174/0；单测 57/0 |
| **P2b** | **改授权模型（定义即授权 + 三道否决闸）+ 改审批通道（串行 / 任意线程 / 可取消）+ 解除 `Task.Run` 禁令** | `verify-subagent` T23、`verify-tool-approval` C19–C22、`verify-all.sh` 11/0、新增单测 | ✅ 见 §9；**未部署产品 bin**，真机需整包编译 |

**v1 明确不做**：GroupChat / Magentic、worktree 隔离、子 Agent 之间直接对话、
把 UI 触发的 prompt-only 生成器收进 `AgentDescriptor`（见 §5 末 P6）。
**并行扇出**：P2 只打通了**通道**（审批串行 + 线程池执行 + 取消传播 + 澄清合并），
并没有改 `SubAgentTools.GateFor` 的「同 key 串行锁」和委派深度上限，也没做扇出编排 UI；
要不要让不同 key 真正并发跑，属下一期。

---

## 9. P2（2026-11-15）：授权模型 + 审批通道

### 9.1 为什么两件事必须一起做

P1b 收尾时的结论：只改 `ToolPool` 让子 Agent 独立授权，聊天模式就能派安全扫描员；
但审批弹窗是 `Application.Current.Dispatcher.Invoke` 的同步调用，`StartSubAgent` 为保住
`SynchronizationContext` 刻意不用 `Task.Run`，于是领域工具虽然授权了，多个子 Agent 仍不能
同时干活 —— 一次申请审批就会弹一摞模态框。授权与执行线程是同一条链的两端。

### 9.2 授权模型（定义即授权）

| 层 | v1 | P2 |
|---|---|---|
| `ToolModel.EnabledToolsByMode` | 全产品授权真源 | **只决定父 Agent 这一轮可见哪些 schema** |
| frontmatter `tools:` | 在父白名单之内再收窄 | **子 Agent 的独立授权真源**（注册表铁律：必填、不给默认） |
| `ToolModel.DisabledTools`（新） | — | 工具级全局否决，主/子/`RequestTools` 一律拿不到 |
| `ToolModel.SubAgentsDisabled` | key 级停用 | 不变，且仍随 `ForChild` 向下透传 |
| `ToolModel.SubAgentStrictWhitelist`（新，默认 false） | — | `true` = 回到 v1「能力 ⊆ 父白名单」的逃生开关 |

`SubAgentToolGrant` 是唯一判据源，三处都调它：

1. **构造期** —— `MaySend` / `needSos` / `needWeCom` 改用「父可见 ∪ 子声明」。
   少了这一步，子 Agent 声明的 SOS / 技能管理类工具会在反射生成 schema 之前就被父白名单裁掉，
   「定义即授权」只是纸面文章。
2. **装配期** —— `ToolPool = _alltools.Where(IsPoolAllowed(...))`；`CatalogForPrompt` 与
   `SubAgentRoutingHintProvider` 拿同一份 `availableNames`（子池），所以「本次不可用」
   与「推不推荐派」口径一致。父 `tools` 与 `RequestTools` 的池也剔除 `DisabledTools`，
   堵住按需加载这条后门。
3. **实例期** —— `CreateSubAgent` 再挡一次 `host.IsToolDisabled`；`unknown` 改按
   **实际装配上的** `tools` 算，缺工具提示不会把「被全局否决却仍在旧池对象里」的名字漏报。

### 9.3 审批通道（`AgentApprovalChannel`）

- 进程级 `SemaphoreSlim(1,1)`：同一时刻只弹一个框，其余排队；`PublishApprovalPending`
  带上「前面还有 N 个审批」，用户不会把排队当成卡死。
- `MarshalToUi` **认 `Application.Current.Dispatcher`，不认调用方的 `SynchronizationContext`**：
  UI 线程直接执行，线程池线程由 `Dispatcher.Invoke` 封送。无 `Application` 一律 fail-closed。
- 两条审批循环（非流式 / 流式）都把 `CancellationToken` 传进通道：用户点停止时，
  还在排队等审批的委派按**拒绝**退出，不再挂到 `TimeoutMins`。
- 展示委托与封送委托都可注入 → 单测与离线 harness 不必起 WPF Dispatcher。
- `StartSubAgent` 因此改用 `Task.Run`，委派真正跑在线程池；`Task.Run` 的旧禁令注释已删。

### 9.4 没动的东西

`UseToolApproval` 中间件、`ApprovalRequiredAIFunction` 包装、审批弹窗署名（`approvalOwner`）、
铁律 4（子 Agent 仍不挂 `InteractionTools` / `AskUser`）、铁律 5 连败软闸、委派深度上限 2、
同 key 串行锁、会话归属、黑板线程模型 —— 全部原样。
变化的只有「谁能拿到哪些工具」和「审批从哪个线程发起、怎么排队、怎么取消」。

### 9.5 安全边界的自我检查

最大的风险是「用户取消勾选的工具被子 Agent 偷偷拿回来」。P2 的回答是：
取消勾选**仍然**让主 Agent 看不见它，但不再自动等于「全产品禁用」；
要表达后者，用 `DisabledTools`（工具级）或 `SubAgentsDisabled`（key 级），
或直接 `SubAgentStrictWhitelist = true` 一键回到旧语义。
这三个入口都在 `ToolModel` 落盘（`Toolconfig.json`），跨面板重建/重启不丢：

```json
"DisabledTools": ["RunShellCommand", "StartSecurityScan"],
"SubAgentsDisabled": ["ops-runner"],
"SubAgentStrictWhitelist": false
```

⚠️ **本期没做这两项的 UI 控件**：`ChatPanel` 的 AI 工具面板仍只展示原有的勾选与子 Agent
停用清单。新配置先走 `Toolconfig.json`（改完重建 Agent 生效）。补 UI 需要动
`ChatPanel.xaml` 布局与 `ToolModel` 双向绑定，且必须真机走查 WPF —— 单列一期，别和
授权/审批的架构改动混在一次交付里验。
