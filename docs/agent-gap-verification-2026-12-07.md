# Agent 差距清单复核（2026-12-07）

> 对象：`docs/agent-vs-mainstream-2026-12-07.md` §3 的 G1–G15。
> 方法：逐条回到代码取证，只认「文件:行」能指到的证据；对不上的一律降级并写出正确锚点。
> 结论口径：**成立** = 结论与证据都成立；**部分** = 结论成立但证据/范围要改写；**不成立** = 与代码矛盾。

## 0. 结论摘要

| 判定 | 条数 | 条目 |
|---|---:|---|
| 成立 | 6 | G2、G3、G4、G11、G12、G15 |
| 部分（结论对，证据或范围要改） | 8 | G1、G5、G7、G8、G9、G10、G13、G14 |
| **不成立** | 1 | **G6（hooks 已存在）** |

四处必须回改原文档：

1. **G6「无 hooks」是错的**。`Core/Services/AgentHookEngine.cs` 已实现 5 个事件
   （UserPromptSubmit / PreToolUse / PostToolUse / Stop / SessionStart），配置在 `<数据根>/agent-hooks.json`，
   shell 命令 + 超时杀进程树 + fail-safe。真实短板是**只接在控制台（`AgentConsoleViewModel`）**、
   且**只观察不阻断**（`RunAsync` 只回显输出，没有 deny 语义）。
2. **G1 的证据写反了**。`ToolAccessPolicy.cs:62/64` 明确列了 `RunShellCommand` 和 `RunInTerminal`；
   真正的缺口是这两个工具**注册时没包 `ApprovalRequiredAIFunction`**（`Agent/Tools/AgentFactoryTools.cs:160/179`），
   所以交互模式下不弹审批、无人值守模式下被整只剔除（`AgentFactory.ToolNeedsApproval` 只用于剔除）。
3. **G7「无两段式 ToolSearch」不准确**。`ToolRoutingState` 早就是渐进披露：
   常驻核心（22 个）+ 意图组 + 单调挂载 + TTL，配套 `FindTools`（名字索引，三档 detail）/
   `RequestTools`（加载 schema）/ `DropTools`（卸载）。**实测 176 个工具里每轮只发 22~39 个**。
   真缺口不是"没有两段式"，而是**对外声明写错了**——`/meta` 的 notes 和 `/metrics` 的注释
   都写着"每轮仍发全量 schema"，会让客户端按 176 份估成本（高估 4~8 倍）。
4. **文档里的文件路径整体偏了一层**：写的是 `src/Agent/Services/*.cs`，实际在 `src/Agent/Tools/*.cs`。

---

## 1. 逐条复核

### G1 执行类工具审批不一致 —— **部分**（结论对，证据错）

| 项 | 内容 |
|---|---|
| 原证据 | `AgentFactoryTools.cs:178-182`；`ToolAccessPolicy.cs:60-66`；`AgentFactory.cs:1313` |
| 实测 | 路径应为 `src/Agent/Tools/`。`ToolAccessPolicy.cs:62` 有 `RunShellCommand`、`:64` 有 `RunInTerminal` ⇒ **红线名单并没有漏** |
| 真正缺口 | **只有 `RunInTerminal`**（`AgentFactoryTools.cs:179`）是裸 `AIFunctionFactory.Create(...)`；`RunShellCommand`（`:160`）、`RunScript`（`:164`）、`RunPythonSandbox`（`:148`）**都已包** `ApprovalRequiredAIFunction`。<br/>※ 本报告初稿误判了 `RunShellCommand`（当时用一行 grep 解析注册块，被换行截断），已按逐行阅读更正 |
| 后果 | 交互模式下 `RunInTerminal` 的命令**完全不产生审批请求**（红线判定也随之失效）；无人值守模式会把它整只剔除 |
| 修正建议 | 不是"补红线名单"，而是**注册时统一包审批**（或引入能力声明表，见 §3） |

### G2 沙箱无 FS/网络隔离 —— **成立**（但"run_shell 没挂 Job"是错的）

`SandboxPolicy.AllowsWrite` 全仓**零消费方**（只有 `SandboxPolicy.cs:26` 的注释提到它）——这条成立。
但**"`run_shell` 不挂 Job"不成立**：`BuiltinTools.ExecuteProcessAsync` 里已有
`TryAttachSandbox(proc, exe, out var sandboxError)` + fail-closed（挂不上就拒绝执行），
所有 shell/脚本/沙箱执行都走这条路。⇒ 真实缺口只有两条：
① `AllowsWrite` 没有消费方；② `EffectiveRoots` **漏了数据根**（直接接上会把正常写盘全判成越界）。

### G3 子 Agent Auto 全放行 —— **成立**（行号要改）

| 项 | 内容 |
|---|---|
| 主 Agent | `AgentFactory.cs:1928` → `autoApproveAllTools ? [IrreversibleAwareAutoApproval] : [只读规则]` |
| 子 Agent | `AgentFactory.cs:823-831` → `host.AutoApproveAllTools ? [AllToolsAutoApprovalRule] : [只读规则]` |
| 差异 | 子 Agent 用的是**全量放行**，不可逆操作（SosDelete/签入/删除）也照放 |
| 原文档行号 | 写 `:832-837` / `:1939-1944`，实际 `:823-831` / `:1928-1934` |
| **额外发现（比原文更深）** | `IrreversibleTools` 里 8 个名字**大多已不存在**：SOS 22→8 合并后 `SosDelete`/`SosRename`/`SosCheckInFile` 只是 `SosModify(action:…)` 内部私有方法，`DeleteTestCase/DeleteProduct/…` 更是早已没有对应工具。于是"不可逆不吃 Auto"**在主 Agent 也已失效**——Auto 模式下 `SosModify(action:"delete")` 被静默放行 |

### G4 只读缓存键不含会话 —— **成立**

`ReadOnlyCallCache.cs:287-288`：`KeyOf = toolName.ToLowerInvariant() + \u001f + Normalize(argsJson)`，无 session/tenant 维度。

### G5 无任务中心 —— **部分**

Web 侧有 `/v1/runs`、`/v1/runs/resumable`（`AgentWebHost.cs:504/831`）与 `BackgroundJobService`（并发上限 4）。

桌面侧**不是"没有"**：`BackgroundTask` + `IBackgroundTaskService` + `BackgroundTaskButton`（状态栏角标 + 弹出面板，能取消/清空）一整套都在。
真实短板是**两套任务只有一套可见**：`BackgroundJobService` 的持久作业（`<logs>/bgjobs/*/index.json`）
在桌面上没有任何入口，用户只能去 Web 端或翻目录。

⇒ 2026-12-07 已补 `TasksView`（第 11 个侧栏页），把两套摆在一张表里，见 §12。
仍未做：子 Agent 内部进度（快照仍进程内）、桌面取消跨进程作业、定时任务并入。

### G6 无 hooks —— **不成立**

| 项 | 内容 |
|---|---|
| 实测 | `Core/Services/AgentHookEngine.cs`（192 行）：5 事件、`agent-hooks.json`、shell 命令、独立 try + 超时杀进程树、fail-safe |
| 已有 UI | 控制台 `/hooks`（init / list / enable）——`AgentConsoleViewModel.cs:1436-1481` |
| 真实短板 | ① 只有 `AgentConsoleViewModel` 调用（`AgentService`/WPF 聊天链没有挂点）；② `RunAsync` 只回显输出，**不能阻断**工具调用 |
| 修正后建议 | 不是"从零做 hooks"，而是"把已有引擎接进主链 + 加 deny 语义 + 事件补齐" |

### G7 无两段式 ToolSearch —— **部分成立（"没有"是错的）**

`AgentWebHost.cs` 的 `toolSchemaDelta = false` 与 `notes` 里"每轮仍发全量 schema"是**两件事**：
前者说"端点无状态、不能跨请求复用工具定义"（成立），后者说"每轮发全量"（**不成立**）。

`ToolRoutingState` 早就是渐进披露：

| 机制 | 位置 |
|---|---|
| 常驻核心 22 个（元工具 + "出事才被想起"的入口） | `ToolRoutingCatalog.AlwaysOn` |
| 意图组（关键词 AND/OR 匹配） | `ToolRoutingCatalog.MatchGroups` + `IntentLexicon` |
| 单调挂载 + TTL（挂过的 6 轮内不摘，保住前缀缓存） | `ToolRoutingState.Select` |
| 名字索引（三档 detail，对齐 Anthropic `search_tools`） | `FindTools` |
| 按需加载 schema / 卸载 | `RequestTools` / `DropTools` |

**实测（2026-12-07，176 个工具）**：无意图 22 / 命中截图 34 / 命中方案 39 / 命中知识库 31。

⇒ 真缺口只有一条：**对外声明写错了**（`/meta` 的 notes + `/metrics` 的注释），
会让客户端按 176 份 schema 估成本，高估 4~8 倍。跨请求复用确实做不到（端点无状态），
但那是另一件事，不该混成"每轮发全量"。

### G8 无 MCP server / SDK —— **部分成立**

"MCP"这一项成立：`McpService` / `McpCli` 都是**客户端**（装别人的 server、连别人的工具），
全仓无 server 侧代码。但"不能被别的 Agent 调用"**不成立** —— A2A 服务端已完整
（`AgentWebHost.cs:148-172`，官方 `A2AServer` + JSON-RPC + gRPC 双绑定 + SQLite 任务持久化），
只是只开放了 2 个只读 skill。

⇒ 2026-12-07 已补**只读 MCP server**（`mcp-serve`，stdio，5 个零副作用工具），见 §13。
写工具（要解决"审批在 MCP 场景下谁来批"）与 HTTP 传输未做。

### G9 无 worktree / 文件级回退 —— **部分（结论对，方案要改；最终判定已钉死）**

"没有 worktree"成立：`GitModule` 只在**识别** `.git/worktrees/xxx` 路径
（`GitRepositoryInfo.cs:4`、`GitRepositoryManager.cs:28`），没有创建/切换的能力。
"文件级回退无实现"在复核当时也成立：`create_file` / `WriteJsonFile` 都是裸的 `File.WriteAllText`，零备份。

**最终判定：不做 worktree，做文件级检查点。** 2026-12-08 调研主流 agent 后，
否决理由换了（原文"只对 git 有效 / 路径会变"不够准）：
① worktree 默认从**远端默认分支**切（`fresh`），AI 看到的不是用户当前内容；
② `LibGit2Sharp` 0.30 只能识别不能创建，走 worktree 就要给部署机引入 `git.exe`；
③ 本产品单任务、无并行 Agent 抢工作区，worktree 消除的风险在这里不存在。
而 checkpoint 是三层中真正缺的一层——已落地 `FileHistory`，见 §15（含官方文档引文与各家对比）。

### G10 goal 只有预算，无验收续跑 —— **部分**

"无验收器"成立；但"只有预算"要补一句：`AgentGoalStore` 的类注释里**明确写着**
"刻意不自动续跑，在无人在场的桌面产品里就是失控的定时炸弹"（2026-11-14 的取舍）。
所以这不是遗漏，是当时有意关掉的。

⇒ 2026-12-07 做的是**把边界收窄后重新打开**：只有显式设过目标才续、额度落盘累计、
用完就停、且本次调用必须真跑过工具（挡闲聊误触发），见 §14。

### G11 无 IDE 集成 —— **成立**

无 VS Code / JetBrains 扩展目录，只有 WPF + Web。

### G12 无插件包格式 —— **成立**

无 `.tspkg`、无 manifest/签名；技能与子 Agent 只有本地目录 + md。

### G13 跨平台依赖 Windows —— **部分**

**5 个工程已经是 `net10.0`**（跨平台）：`Core`、`Tools`、`Agent`、`AgentHost`、`ProtocolKit`；
13 个仍是 `net10.0-windows10.0.19041.0`（WPF 各模块 + Shared + 主工程）。
⇒ 内核已抽出来，短板集中在"UI 与平台服务"，与 `docs/tui-assessment-2026-12-06.md` 的 4~7 周判断一致。

### G14 评测未产品化 —— **部分**

"只有控制台入口"成立：`IEvalService` 只被 `AgentConsoleViewModel` 用，`StudioViewCatalog` 无评测页。
"10 指标只在代码/CLI"也对，但**评测机制本身比这个描述成熟得多**：
10 个指标带三态（"没测"≠"0 分"）、环境指纹（模型/judge/提示词/工具集/计划模式 + 用例 rubric 一起哈希）、
`EvalBaselineStore.Record`（比 → 决定要不要写 → 写，**回归时不覆盖基线**）。

真正的缺口是**出口**：
① `RunAsync` 跑完只 return 字符串，一行不落盘；
② `Record` **只被门禁 `verify-agent-eval` 调用**，产品链路从没接过；
③ `/eval` 只能跑，不能看历史/看基线。

⇒ 2026-12-08 补了存档 + 接线 + 三条命令，见 §16。Web 端点与页面未做。

### G15 配置面十余个 `logs/*.txt`，4 个未进校验 —— **成立**

`AgentTuning.cs:193-201` 只校验 9 个：`continuation / model-retry / tool-retry / tool-cache / tool-routing / sandbox / history-source / plan-policy / model-prices`。
**未进校验**的（今天新增的 4 个）：`browser-codrive.txt`、`browser-engine.txt`、`local-exec.txt`、`test-exec.txt`；
另有 `run-budget.txt`、`stuck-detector.txt`、`otlp.txt`、`plan-approval.txt`、`agents-md.txt` 等也未纳入——实际不止 4 个，建议一并收。

---

## 2. 修正后的行动顺序

| 顺序 | 事项 | 依据 | 与原文的差别 |
|---|---|---|---|
| 1 | **shell 工具包审批**（G1） | 注册点漏包，不是红线漏列 | 原文的"补名单"是错方向 |
| 2 | **子 Agent Auto 对齐**（G3） | 一行改动，风险最高的一处 | 行号更正 |
| 3 | **`AllowsWrite` 接上 + shell 进 Job**（G2） | 零消费方 | 不变 |
| 4 | **hooks 接入主链 + deny 语义**（G6） | 已有引擎，缺挂点与阻断 | 从"从零做"改为"接线 + 补语义"，工作量砍半 |
| 5 | **只读缓存加会话维度**（G4） | 键不含 session | 不变 |
| 6 | **配置收敛**（G15） | 未纳入的不止 4 个 | 范围扩大 |

> 结论：H0 的六项里，**G1 的做法要改、G6 的工作量要下调**；其余不变。

---

## 3. 沙箱：主流怎么做，MAF 官方有什么

### 3.1 六家的实现路线

| 产品 | 机制 | 边界 | 备注 |
|---|---|---|---|
| **Claude Code** | macOS **Seatbelt**（`sandbox-exec`）、Linux **bubblewrap** | 工作区可读写；**网络默认禁止**；系统目录只读 | 官方披露：逐项授权时用户批准了 ~93%，加沙箱后审批弹窗 **-84%** |
| **Codex** | macOS Seatbelt、Linux **bubblewrap + seccomp + Landlock**、**Windows 自研沙箱**（开源） | read-only / workspace-write / danger-full-access 三档 | Windows 那份是自研，不在 OS 里 |
| **Claude.ai（Web）** | **gVisor** 临时容器 | 完全看不到本地文件系统 | 与 CLI 是两套 |
| **Cursor / 多数 IDE Agent** | 进程内策略 + 人工确认 | 无 OS 级隔离 | 靠"问" |
| **Windows 11 Agent Workspace**（微软 OS 层） | 独立账户 + 受限工作区 | 账户级隔离 | 不是框架能力，是 OS 能力 |
| **Antigravity / ZCode** | 应用层确认 + 浏览器受控 | 弱 | 与 TestStudio 现状接近 |

共同点（值得抄的三条）：

1. **沙箱不是"更强的审批"，而是"让审批变少"** —— 边界内的动作直接放行，只有越界才问人（-84% 弹窗是这么来的）。
2. **默认禁网、按域名放行**，不是"默认放行、出事再拦"。
3. **策略分档**（只读 / 工作区可写 / 全权），档位是**任务级**选择，不是全局开关。

### 3.2 MAF 官方有吗：**有"命令策略"，没有"OS 级隔离"**

实测本仓引用的 1.28 包（`Microsoft.Agents.AI` / `.Tools.Shell` / `.Workflows` / `.OpenAI`）：

| 能力 | 有无 | 形态 |
|---|---|---|
| 工具审批 | ✅ | `ToolApprovalAgent` + `ApprovalRequiredAIFunction` + 自动批准规则 |
| **命令策略** | ✅ | `Tools.Shell.ShellPolicy(denyList, allowList, custom)` → 返回 `ShellPolicyOutcome{Allowed, Reason}` |
| **文件系统隔离** | ❌ | 包里无任何 `Sandbox`/`Workspace` 类型 |
| **网络隔离** | ❌ | 同上 |
| 容器化 shell | ◐（框架层，未引用） | Shell 工具有 local / Docker 两种模式，Docker 模式才是隔离 |
| 代码执行沙箱 | ◐（框架层，未引用） | **CodeAct + Hyperlight**（WASM 微 VM），或 Monty（Python） |
| 自带 harness | ◐（框架层，未引用） | `Microsoft.Agents.AI.Harness` 的 `AsHarnessAgent()`，含 scoped file access + 审批 + 压缩 |

结论：**MAF 把"隔离"放在执行后端（Docker / Hyperlight），不提供进程级 FS/网络沙箱 API**；
Windows 上官方也没有 Seatbelt/AppContainer 的等价物（那是 OS 层 `Agent Workspace` 的事）。
所以我们只能自己实现 `IPlatformSandbox`，可选后端：

| 后端 | 隔离强度 | 代价 | 适用 |
|---|---|---|---|
| **Job Object + 受限令牌 + AppContainer** | 中（进程/权限/文件 ACL；网络要 WFP 过滤） | 纯 Windows、无额外依赖；AppContainer 对文件/网络的能力面要自己拼 | 桌面端默认档 |
| **WSL2 / 容器** | 高（FS + 网络 namespace） | 用户要装环境；路径映射与 GUI 交互麻烦 | 无人值守 / CI |
| **Hyperlight / WASM** | 高（微 VM） | 只适合"跑生成的代码"，不适合跑任意 shell | 未来 CodeAct 路线 |

建议：**接口先按 `IPlatformSandbox{AllowsWrite, AllowsNetwork, RunAsync}` 定形**，
Windows 先用 Job Object + 受限令牌落地（能挡住"写工作区外"和"提权"），
网络隔离与容器后端放 H2——这样 H0 就能把 `AllowsWrite` 接上，而不是等沙箱做完。

---

## 4. G1 落地记录（2026-12-07）

### 4.1 语义：三档，不是两档

| 档 | 判据 | 行为 |
|---|---|---|
| **红线** | `ToolAccessPolicy.Explain`（不可逆系统破坏 / 凭据外发） | **直接拒绝**，Auto 也绕不过，回给模型可执行替代 |
| **危险** | `ToolAccessPolicy.IsDangerousCommand`（本次新增） | **弹窗**，用户点允许就执行 |
| **其余** | — | **静默执行**（不再每条 shell 都问） |

用户选择的是"只弹危险命令"，所以第二档的边界必须窄——**加宽就是审批疲劳，收窄就是漏**。

### 4.2 什么算"危险"（第二档）

| 类别 | 例子 |
|---|---|
| Git 改写历史 / 丢改动 | `git push --force`、`git reset --hard`、`git clean -fdx`、`git checkout -- .`、`git branch -D` |
| 递归删除到具体但重要的路径 | `rm -rf /home/x`、`rm -rf D:\work`、`rd /s`、`Remove-Item -Recurse -Force` |
| 对外发布 | `npm publish`、`dotnet nuget push`、`docker push`、`cargo/twine publish`、`gh release create` |
| 数据库 / 系统 | `drop/truncate database/table`、`sc delete`、`reg delete`、`schtasks /delete`、`taskkill /f`、`net user /delete` |
| 远程代码执行 | `curl … \| bash`、`iwr … \| iex`、`-EncodedCommand` |
| 权限 / 属主 | `takeown`、`icacls /grant`、`chmod -R 777 /` |
| 内容不可见 | `RunScript`、`RunPythonSandbox` **一律按危险处理**（审批前看不到脚本内容） |

**不算危险**（避免误伤日常）：`dir`、`dotnet build`、`npm install`、`git status`、`git commit`、`git push`（非 force）、
`rm -rf ./build`、`rm -rf node_modules`、`rm -rf dist/ tmp/`、`tasklist`、`pytest tests/`。

### 4.3 接线（三处，缺一处就漏）

1. **`RunInTerminal` 包 `ApprovalRequiredAIFunction`** —— `Agent/Tools/AgentFactoryTools.cs:179`。
   不包的话红线判定根本不会跑（`AgentService.ResolveApprovalAsync` 只处理审批请求）。
2. **`SafeShellAutoApproval` 装到主 Agent 与子 Agent 两处** —— `AgentFactory.cs`。
   只对命令工具生效（其它工具返回 false，不接管），避免一条宽规则把 `RemoteHostAdd` 之类一起放过去。
3. **两道守卫** —— `AgentService.cs`：
   `case ToolApprovalMode.Auto when !dangerous:`（Auto 不吃危险命令）、
   分类器条件加 `&& !dangerous`（"看起来无害"不能给 `git push --force` 背书）。

### 4.4 验证

- `StudioTest.ToolDangerPolicyTests`：**49 条**（危险 25 / 安全 11 / 非命令工具 5 / 接线 4 / 红线分层 4），全绿。
- 全量单测 **3,159 / 0 failed**（原 3,110）。
- `-strict` 门禁 0 warning / 0 error。

### 4.5 遗留

`src/ChatModule/tools/verify-tool-approval` 这个端到端审批 harness **早已失效**：
它没进 `TestStudio.slnx`，且 Agent 改 `net10.0` 后不再引用 `Shared`（CS0246 编不出来）。
本次顺手补了 `Shared` 的显式引用让它能编，并加了 C35–C37 三条断言（RunInTerminal 包审批 / 规则装两处 / 两道守卫），
但**它自身的 E1–E6、F5、G1 仍是红的**（MAF 1.28 的审批链路行为与这套剧本对不上，且 G 段因提问通道缺失直接崩）。
⇒ 要么按 1.28 重写这套剧本，要么把它从"回归依据"里摘掉。**在修好之前，审批链的回归只认 `ToolDangerPolicyTests` 那 49 条。**

---

## 5. G3 落地记录（2026-12-07）

### 5.1 两处改动

| # | 改动 | 文件 |
|---|---|---|
| 1 | **子 Agent 的 Auto 规则换成 `IrreversibleAwareAutoApproval`**（与主 Agent 同一套语义） | `AgentFactory.cs:823` 附近 |
| 2 | **不可逆名单对齐"模型实际看到的工具名"**，并引入动作级判定 | `ToolAccessPolicy.cs` |

第 2 条是复核时才发现的、比原文档更深的问题：SOS 在 2026-12-06 做了 22→8 合并，
`SosDelete` / `SosRename` / `SosCheckInFile` 已不再是工具名（只是 `SosModify` 内部调的私有方法），
所以那份"不可逆名单"**整体匹配不到任何工具**——Auto 模式下 `SosModify(action:"delete")` 直接被放行，
主 Agent 与子 Agent 同时中招。

### 5.2 现在的判定

| 工具 | 判定 |
|---|---|
| `SosCheckin`、`SosUndoCheckout` | 工具级不可逆 |
| `SosModify` + `action ∈ {delete, rename}` | **动作级**不可逆（`add-file`/`add-label` 不受影响） |
| `SosDelete` / `DeleteTestCase` 等旧名 | 保留在表里（当前匹配不到，留给"以后拆回独立工具"） |
| 危险命令（G1 那套） | 同样不吃 Auto |

> 教训：**工具合并/改名时，安全名单必须一起改**。这类失效没有任何报错——
> 名单还在、代码还编译，只是永远不命中。建议后续把"名单里的工具名必须存在"
> 做成一条门禁断言（扫 `AIFunctionFactory.Create` 的实际名字集合）。

### 5.3 验证

- `StudioTest.ToolDangerPolicyTests`：**62 条**（G1 的 49 + G3 新增 13），全绿。
  其中 `Sub_agent_uses_the_same_auto_semantics_as_main` 直接扫源码，回退到
  `AllToolsAutoApprovalRule` 立刻变红。
- 全量单测 **3,172 / 0 failed**；`-strict` 0 warning / 0 error。

### 5.4 行为变化（要知道的）

用户选了「绕过审批（Auto）」时，**子 Agent 派出去的活如果要做不可逆操作或跑危险命令，现在会弹窗**。
这是有意的：Auto 的语义是"别再问我"，不是"什么都可以做"。

---

## 6. 门禁：名单 ↔ 真实工具名（2026-12-07）

`StudioTest.ToolRegistryConsistencyTests`（5 条，随 3,000+ 单测跑）：

| 断言 | 防什么 |
|---|---|
| 扫描能找到 >80 个工具名，且含 `RunInTerminal`（`nameof(...)` 形态） | 扫描规则与注册写法脱节 ⇒ 门禁静默失效 |
| `IrreversibleToolNames` ⊆ 已注册名 | **过期项**（G3 的根因） |
| `IrreversibleActionMap` 的键 ⊆ 已注册名 | 动作级规则挂在不存在的工具上 |
| `CommandToolNames` ⊆ 已注册名 | 内容级判定对不存在的工具空转 |
| 名字带 Delete/Remove/Checkin/Undo 的工具必须在表里或白名单里 | **新加的危险工具**被漏掉 |

同时把 `IrreversibleTools` 里 8 个已失效的旧名删掉了——留着只会让后来的人以为"这条已经被保护"。
负向验证过：临时塞一个 `SosDeleteFake` 进去，`Every_irreversible_name_is_a_real_tool` 立刻变红。

## 7. G2 落地记录（2026-12-07）

| 改动 | 内容 |
|---|---|
| `EffectiveRoots` 加数据根 | 否则 `<数据根>/Workspaces/…` 全被判越界（症状：AI 突然写不了文件） |
| 新增 `Sandbox/SandboxGuard.CheckWrite` | 纯判定 + 可操作拒绝文案（带可写根、放开方式） |
| `CreateFile` / `WriteJsonFile` 接入 | 真正堵的是**路径穿越**：`path` 支持 `分类/文件名`，`../../..` 能跳出数据根 |
| Job Object | **本来就接了**，本次只加断言防回潮 |

`SandboxGuardTests` 7 条：数据根可写、越界被拒、穿越被规范化后拒、拒绝文案可操作、
`enforce=off`/`danger-full-access` 生效、两个写工具都过闸、Job 收容未丢。

**仍未做**（明确记录）：网络隔离（需 WFP 或容器后端）、受限令牌/AppContainer 执行器、
子进程环境白名单（默认开会让 `HTTP_PROXY`/`AWS_*` 这类配置失效，需要单独立项）。

---

## 8. G4 落地记录（2026-12-07）

### 8.1 一个键的问题

`ReadOnlyCallCache.KeyOf` 原来只有"工具名 + 归一化参数"，而缓存是**进程级静态**的。
Web 宿主是多会话并存（每个 key 一个 `AgentService`），于是：

> 会话 A 读了 `D:\x\report.md` → 会话 B 用同样参数调同一个工具 → **直接拿到 A 的那份内容**。

日志里只显示"短路命中"，看不出串了会话。这不是性能问题，是**跨用户数据泄漏**。

修法：键加会话前缀，取 `AgentSessionScope.Effective`（作用域优先、全局兜底），
与只读授权、死信、任务账同一把尺子。取不到时用 `-`（桌面单会话/单测）。

### 8.2 验证

`ReadOnlyCacheSessionTests` 2 条：

| 断言 | 防什么 |
|---|---|
| 跨会话不命中、同会话仍命中 | 加了会话维度但不能把优化废掉 |
| 作用域优先、全局兜底 | 缓存键依赖的契约本身 |

**做了负向验证**：把 `KeyOf` 改回不带会话 → `Cache_key_is_scoped_to_session` 立刻红 → 还原。
（全量计数见 §10.6。）

---

## 9. G15 落地记录（2026-12-07）

### 9.1 复核时发现：旧表 9 个文件里 **7 个的键是错的**

这比"漏收 4 个文件"严重得多。错的键表会**对正确的配置告警、对拼错的键放行**——
用户被假告警训练到忽略所有 warning 之后，真问题也就看不见了。

| 文件 | 旧表写的 | 实际键（读 parser 得到） |
|---|---|---|
| `continuation.txt` | `limit`, `on`, `off` | **`auto`**（+ 裸 `on`/`off`） |
| `model-retry.txt` | `attempts`, `base`, `max` | **`max`, `base`, `cap`**（没有 `attempts`） |
| `tool-retry.txt` | `attempts`, `on`, `off` | **`delays`, `mutating`**（`attempts` 只在 json 里） |
| `tool-routing.txt` | `cap`, `monotonic`, `on`, `off` | 还有 **`ttl`** |
| `sandbox.txt` | `on`, `off`, `mode` | **`mode`, `enforce`, `failclosed`, `roots`, `memory`, `processes`**（`on`/`off` 根本不是它的键） |
| `history-source.txt` | `on`, `off` | **`source`**（值 `log`/`db`） |
| `plan-policy.txt` | `on`, `off` | **整份自由文本**（软指引提示词） |
| `model-prices.txt` | `input`, `output`, `cache` | **任意模型前缀 = 三段数字**（`input/output/cache` 是列含义） |

最糟的是 `plan-policy.txt`：它是**整份自由文本**，而旧表按 key=value 逐行校验 ⇒
用户写一段正常的中文软指引，会被逐行告警"不是 key=value 形式"。

### 9.2 新结构

```csharp
private enum LegacyShape { KeyValue, FreeText, PrefixTriple }
private enum LegacyValueKind { Number, Text, Enum, Uri, Header }
private sealed record LegacyKey(string Name, LegacyValueKind Kind, string[]? Allowed = null);
private sealed record LegacySpec(LegacyShape Shape, LegacyKey[] Keys,
                                 string[]? BareWords = null, int MaxChars = 0, string Note = "");
```

- **裸值行**按文件给白名单（`local-exec.txt` 连 `always` 都认，`tool-routing.txt` 认 `off/false/0/disable`）——
  一个 bool 不够，会让 `local-exec.txt` 里正常写 `always` 变成假告警。
- **枚举值**按 parser 的 `switch` 精确抄。`plan-approval.txt` 实际接受
  `ask/auto/block/on/unattended/y/yes/true/strict/must`，只写 3 个会假告警。
- **数字**两种区域都试（Invariant + CurrentCulture）：各 parser 用的不一样，
  任一能解析就说明它读得懂 —— **宁可漏报，也不要用假告警把人训练成无视 warning**。

### 9.3 收进来的文件：9 → 22

原 9 个 + 新 9 个（`browser-codrive` / `browser-engine` / `local-exec` / `test-exec` /
`run-budget` / `stuck-detector` / `otlp` / `plan-approval` / `agents-md`）
+ 扫描时才发现的 4 个（`tool-approval` / `ask-user` / `notification` / `security/report-translator`）。

后 4 个连原文档都没提到——`security/report-translator.txt` 还在 `logs/security/` 子目录里。

### 9.4 门禁：双向 + 一个自指漏洞

`AgentTuningAuditTests` 42 条，其中两条门禁：

| 断言 | 防什么 |
|---|---|
| 登记表里每个文件都能在源码找到同名 `.txt` | 登记了幽灵文件 ⇒ 白占一行、让人以为受支持 |
| `logs` 上下文里读的每个 `.txt` 都登记了 | 新加配置忘了登记 ⇒ 用户改错永远没提示 |

**★ 第一条最初是假绿的**：扫描范围包含 `AgentTuning.cs` 自己，而它的 key 就是
`"xxx.txt"` 字面量 ⇒ 登记什么都能"找到"，断言自我满足。负向验证（塞 `ghost-config.txt`）
才发现。修法是扫描时排除登记表本身。

> 教训：**门禁必须做负向验证**。"能编译、能跑绿"不代表它拦得住东西——
> 这条和 G3 的"名单里的名字必须真实存在"是同一类，都是靠负向验证才立住的。

---

## 10. G6 落地记录（2026-12-07）

### 10.1 真实短板（复核已推翻"没有 hooks"）

引擎早就有（5 事件、超时杀进程树、fail-safe），缺的是三件：

| # | 缺口 | 后果 |
|---|---|---|
| 1 | 只有 `AgentConsoleViewModel` 在调 | WPF 聊天 / Web 宿主 / 定时任务 / 子 Agent **全都不受企业策略约束** |
| 2 | `RunAsync` 只回显，不能阻断 | 企业想"这条命令不许跑"落不了地 |
| 3 | 硬编码 PowerShell | Linux（AgentHost / TUI 的主战场）上每个 hook 都失败 |

### 10.2 deny 语义（沿用 Claude Code 约定）

| 退出码 | 含义 | 给谁看 |
|---|---|---|
| `0` | 成功 | stdout → **用户**（会话流里回显） |
| `2` | **阻断** | stderr → **模型**（它看得见，能改方案） |
| 其它 | 非阻断失败 | 只在日志里提示**用户**，不影响这次调用 |

为什么"非 0 一律阻断"不行：hook 脚本自己写崩了（少个模块之类）就把所有工具调用掐死，
那是把"可选增强"变成"单点故障"。**只有显式 exit 2 才算拒绝**。

### 10.3 包装顺序：审批在外、hook 在内

`FunctionInvokingChatClient` 靠**类型**（`ApprovalRequiredAIFunction`）判断"要不要问用户"。
在外层再包一层，类型就被盖成 `DelegatingAIFunction` ⇒ **G1 刚补上的审批整体失效，且零报错**。

正确做法是 `解包 → 包 hook → 重包审批`：

```csharp
if (fn is not ApprovalRequiredAIFunction approval) return Wrap(fn);
if (InnerFunctionProperty?.GetValue(approval) is not AIFunction inner) return fn;  // 读不到就不包
return new ApprovalRequiredAIFunction(Wrap(inner));
```

`ApprovalRequiredAIFunction` 是 `sealed`（不能继承），`InnerFunction` 是 `protected`
（跨实例读不到）⇒ 只剩反射。**读不到就不包**：宁可 hook 不生效，也不能让审批失效
（前者是"策略没跑"，后者是"任何 shell 都能直接执行"），同时记 warning。

### 10.4 顺带修掉的一个真 bug

旧实现是 `-Command 'exit 2'`。PowerShell 把 `-Command` 的参数当**脚本**解析，
而单引号在脚本语法里是"字符串字面量" ⇒ 实际执行的是"求值 `exit 2`"，
只把这六个字符打印出来，**退出码 0**。

也就是说：**用户写 `exit 2` 自以为拦住了，其实从来没拦住过**（实测包装前后 `executed` 都是 true）。
改用 `-EncodedCommand`（Base64/UTF-16LE），不经过命令行引号解析，多行脚本/中文/引号全部安全。

### 10.5 接线与事件

- 主 Agent 与子 Agent 都在 `Tools = WithHooks(...)` 这一个出口统一包 —— 工具 100+ 项、
  分散在 4 个工厂方法里，逐个包必然漏，而漏了**没有任何报错**。
- 事件从 5 个补到 8 个：加 `SubagentStop` / `PreCompact` / `Notification`。
  - `SubagentStop` 有真实触发点（`SubAgentTools` 子 Agent 完成处）；
  - `PreCompact` 有真实触发点（`CompactAsync` 真正跑摘要管线之前，**只通知不阻断** ——
    压缩是上下文预算的兜底，拦住它会让会话直接爆窗口）；
  - `Notification` **目前只有事件名、没有触发点**（等真有"需要提示用户"的场景再接）。
    这条要如实标出来：只注册不触发是最糟的一种失效，配置看着生效、实际永远不跑。
  - `HookChainTests.Event_has_a_real_trigger_point` 逐事件断言源码里真有 `RunAsync("<ev>", …)`，
    将来加事件名忘了接触发点会立刻变红。
- `AgentHookEngine.Load()` 加 mtime 缓存 —— 这不是优化，是接进主链的前提：
  PreToolUse 每次工具调用都要问一遍，一轮几十次调用 = 几十次读文件 + 反序列化。

### 10.6 验证

`HookChainTests` 20 条：审批类型保留 / 裸工具包装 / 反射可用 / `exit 2` 真阻断 /
`exit 1` 不阻断 / PostToolUse 只标记不替换 / 无 hook 时结果原样 / `MatchTool` 过滤 /
`Enabled=false` 不跑 / 事件齐全 / **每个事件都有真实触发点** / 主子两处接线 / 跨平台 shell。

负向验证：把 `WrapPreservingApproval` 改成直接 `Wrap`（盖掉审批类型）→ 立刻红 → 还原。

全量单测 **3,247 / 0 failed**（G2 后 3,183；G4 +2 / G15 +42 / G6 +20）；
`build.bat -strict` 0 warning / 0 error（14:29–14:32）。

### 10.7 语义差异（要知道的）

hook 运行在**审批之后**（因为必须在内层）。对不需要审批的工具语义完全正确；
对需要审批的工具，hook 是"批准后的最后一道企业策略"，而不是"决定要不要问用户"。
要精确复刻 Claude 的"hook 先于权限检查"，得自己实现审批协议（不依赖
`ApprovalRequiredAIFunction`），风险远大于收益，暂不做。

---

## 11. G7 落地记录（2026-12-07）

### 11.1 先纠正判断

原文档："无两段式 ToolSearch，常驻全量 schema"。**前半句错、后半句错**。

`ToolRoutingState`（2026-11-14 起）就是完整的渐进披露：

| 机制 | 作用 |
|---|---|
| `AlwaysOn`（22 个） | 元工具 + "出事那一轮才被想起"的入口（`ListLogs`/`ListDeadLetters`/`FindTools`…） |
| `MatchGroups` + `IntentLexicon` | 关键词 AND/OR → 意图组 |
| 单调挂载 + `MountTtlRounds`（6 轮） | 挂过的不摘（保住前缀缓存），超期才摘 |
| `FindTools` / `RequestTools` / `DropTools` | 名字索引（三档 detail）→ 加载 schema → 卸载 |

**实测（`ToolRoutingScaleTests`，176 个工具）**：

| 输入 | 挂载数 | 占比 |
|---|---:|---:|
| 无意图（"你好"） | 22 | 12.5% |
| 命中截图 | 34 | 19% |
| 命中测试方案 | 39 | 22% |
| 命中知识库 | 31 | 18% |

⇒ "工具多则贵"这个问题**已经解决**，省 78~87%。

### 11.2 真缺口：对外声明与实际不符

`/meta` 的 `notes.toolSchemaDelta` 写着"每轮仍发全量 schema"，
`/metrics` 的注释写着"端点是无状态的，每轮必须发全量 tools"。

两处都基于"没有路由"的旧认知。后果：客户端 / 运维按 176 份 schema 估成本，**高估 4~8 倍**；
更糟的是它会让人以为"这个产品没有工具治理"，从而重复实现一遍已有能力。

修法：

| 位置 | 改动 |
|---|---|
| `AgentWebHost.BuildMeta().notes.toolSchemaDelta` | 改成"端点无状态、不能跨请求复用；但两段式路由已启用，每轮只发常驻核心 + 意图组" |
| `AgentWebHost` 里 `toolSchemaDelta = false` 的注释 | 点明 false 的理由是"不能跨请求复用"，**不是**"每轮发全量" |
| `MetricsRenderer` | 注释改准确 + 新增 `teststudio_tool_schema_chars_avg`（平均每轮实际发出的字符数，路由后） |

`toolSchemaDelta = false` 这个值**不动**——它描述的是"跨请求复用"，那件事确实做不到
（OpenAI 兼容端点无状态，少发一个工具模型就看不见它，表现为"它不动手了"，不报错）。

### 11.3 验证

`ToolRoutingScaleTests` 3 条：

| 断言 | 防什么 |
|---|---|
| 无意图/命中意图的挂载数都 < 全量的 40% | 路由被关掉或退化成全量 |
| `AlwaysOn` 里每个名字都在目录里 | 不在目录 ⇒ 被当"未收录"每轮常挂（省不了，且没人发现） |
| 完全不匹配的文本仍能拿到全部常驻核心 | 路由误伤：兜底工具被摘掉，模型连 `FindTools` 都没有 |

**负向验证**：临时让 `Select` 直接 `return _allTools.ToList()`（模拟路由退化）→ 立刻红 → 还原 → **重编**。

### 11.4 遗留

- **跨请求复用工具定义**做不到（端点无状态）。要做只能等端点支持"工具引用"或自己做 prompt 级缓存代理。
- **意图词表覆盖**仍有洞：实测"扫一下漏洞"不命中 `RouteSecurityScan`（词表里是"漏洞扫描"连写，
  或"漏洞"+"分析"同现）。这是**命中率**问题，不是成本问题，且已有 `FindTools` 兜底 ——
  单独评估，不在 G7 范围内（改词表会影响所有用户的路由行为，需要独立的命中率门禁）。

---

## 12. G5 落地记录（2026-12-07）

### 12.1 再纠正一处："桌面无统一任务模型"不准确

桌面**早就有**一整套任务组件：`Core/Models/BackgroundTask.cs`（含进度/状态/耗时/错误）、
`Shared/Services/BackgroundTaskService.cs`、`TestStudio/ViewModels/BackgroundTaskIndicatorViewModel.cs`、
`TestStudio/Views/BackgroundTaskButton.xaml`（状态栏角标 + 弹出面板，能取消/移除/清空）。

真正的问题是**产品里有两套任务，桌面只看得见一套**：

| | `IBackgroundTaskService` | `BackgroundJobService` |
|---|---|---|
| 定位 | **界面登记表**：管可见性 | **执行体搬走**：管存活 |
| 任务体跑在哪 | UI 上下文（async） | `Task.Run`，与本轮解耦 |
| 生命周期 | 随窗口/会话结束消失 | 落 `<logs>/bgjobs/<会话>/index.json`，重启还在 |
| 桌面可见 | ✅ 状态栏角标 | ❌ **完全看不到** |
| 结果 | 在内存里 | 摘要进通知，全文落文件 |

⇒ 用户"派出去的搜索跑完了、结果在哪个路径"，在桌面上**没有任何入口**（只能去 Web 端 `/v1/runs`
或手动翻目录）。这才是 G5 的真实短板。

### 12.2 做了什么：任务中心页

新增第 11 个侧栏页 `TasksView`，把两套任务摆在一张表里：

| 列 | 来源 |
|---|---|
| 标题 / 分类 | 界面任务取 `BackgroundTask`，作业取 `BackgroundJob.Title`/`Kind` |
| 状态（图标 + 文字 + 颜色） | 界面任务直接用它的 `StateText`/`StateColor`/`StateIcon`；作业按 `State` 映射 |
| 详情 | 界面任务 `Detail`+`Error`；作业 `Summary`+`Error` |
| 耗时 | 界面任务 `DurationText`；作业 `FinishedAt-StartedAt` |
| 操作 | 界面任务「取消」；作业「结果」（打开结果文件） |

排序：**进行中在前**，其余按时间倒序。列表每 2 秒重建一次（界面任务的状态/耗时一直在变）。

### 12.3 三个实现细节（都会踩）

1. **不直接引用 `BackgroundJob` 类型**：它在 `Agent` 项目里。本页只需要读一份 JSON，
   用本地 DTO 解析 ⇒ ① 不引入编译期依赖（Agent 改字段不会让主工程编译失败）；
   ② 老版本留下的 `index.json` 缺字段时按默认值降级。
2. **坏索引只丢自己**：一份 `index.json` 反序列化失败就跳过，不能让整页空白
   （这是"看状态"的页面，它自己最不能崩）。
3. **`Interrupted` 不能报成"已完成"**：进程重启时还停在 `Running` 的作业结果未知，
   既不是成功也不是失败。报成完成会让用户以为结果就在那儿。

### 12.4 验证

`TasksCenterTests` 10 条：

| 断言 | 防什么 |
|---|---|
| `TasksView` 在目录里、`SidebarTag=11`、**Tag 全局唯一** | 撞号会让两个图标互相抢选中态 |
| 三个别名都能 `TryResolve` | AI `SwitchView` 切不过去 |
| 持久作业出现在列表里（含状态色/详情） | 页面读不到 `bgjobs` |
| 进行中的排最前 | 用户以为没在跑 |
| `Interrupted` 不显示"完成" | 把未知当成功 |
| 一份坏索引不影响另一份 | 整页空白 |
| 界面任务与持久作业合并 | 只显示一套 |
| 空列表的提示说明任务从哪来 | 用户不知道这页能看什么 |

**负向验证**：让 `ReadJobs()` 直接 `yield break` → 5 条立刻红 → 还原 → **重编**。

### 12.5 仍未做

- **子 Agent 快照仍是静态表 + 进程内缓存**（重启即丢）。任务中心现在能看到"委派这个动作"
  这条界面任务，但看不到"子 Agent 内部的第几步"。要做需要把 `SubAgentTaskSnapshot` 持久化，
  是独立一块（涉及快照模型与恢复语义），不在本次范围。
- **作业不能从桌面取消**：`BackgroundJobService` 的取消句柄在 Web 宿主进程里，
  桌面跨进程取消需要一个控制通道（文件锁 + 信号或 HTTP）。现在只能打开结果文件。
- 定时任务（`ScheduleTask`）没有并进来 —— 它是"计划"不是"已发生"，语义不同，
  混在一张表里会让"进行中"这个排序失去意义。

---

## 13. G8 落地记录（2026-12-07）：只读 MCP server

### 13.1 先厘清 A2A 与 MCP 不是一回事

| | A2A（已有） | MCP server（本次新增） |
|---|---|---|
| 对端是谁 | **另一个 Agent**（Google ADK / LangGraph / 自研编排器） | **宿主应用**（Cursor / Claude Desktop / Cline / Windsurf） |
| 交互模型 | 派任务 → 等结果（对端有自主规划） | 模型调工具（对端无规划，直接执行） |
| 谁支持 | 少数 agent 框架 | 几乎所有 AI IDE / 桌面客户端 |

A2A 现在只开放 2 个只读 skill（`qa` / `workspace`），且 AgentCard 明写
"写操作需要人工审批，暂未通过 A2A 开放"。**所以它没有覆盖"MCP 客户端"这个消费群体**——
两者服务不同的人，不是替代关系。

### 13.2 为什么只做只读

MCP 客户端里，模型调工具是**直接执行**的：没有"弹窗问用户"这个概念。
而本产品的写操作全都要过 `ToolAccessPolicy` 三档（红线拒绝 / 危险弹窗 / 静默放行），
那一套在 MCP 场景下**没有落点**。三条路：

| 方案 | 结果 |
|---|---|
| 只暴露只读工具（**本次选的**） | 零审批风险，能立刻验证"外部客户端能不能接上" |
| 用 MCP 的 `elicitation` 让客户端代问 | 支持的客户端极少，等于把可用性赌在别人身上 |
| 暴露写工具且不审批 | 等于把 G1 的成果扔掉 |

### 13.3 工具集（5 个，全部零副作用）

| 工具 | 作用 |
|---|---|
| `list_workspaces` | 工作区 → 产品 → 版本（版本是磁盘目录，配置里不存） |
| `list_folder` | 列目录（`[dir]` / 文件 + 大小） |
| `search_files` | 按**文件名**递归搜，可缩小 scope |
| `search_content` | 按**内容**搜（grep 式，返回 `路径:行号: 该行`） |
| `read_text_file` | 读文本文件（>512KB 拒绝，超字符数截断并标注） |

入口：`TestStudio.AgentHost.exe mcp-serve [--data-root <目录>]`，stdio 传输。

### 13.4 三个关键决定

1. **`ClearProviders()` 摘掉默认日志**。MCP stdio 传输里 **stdout 就是协议通道**，
   而默认的 Console 日志写 stdout。保留它不会报错，只会表现为
   "客户端连上了但所有工具都调不通"，客户端那边只有一句 `invalid JSON`——极难定位。
   诊断输出一律走 stderr。
2. **`WithTools<ReadOnlyMcpTools>()` 而不是 `WithToolsFromAssembly()`**。
   后者会把程序集里所有 `[McpServerToolType]` 都收进来：将来谁在别处加个工具类，
   就**自动对外开放**了。这是对外接口，扩大暴露面必须显式决定。
3. **`mcp-serve` 不进 `HostPreparation`**。MCP server 只读数据根里的文件，
   不需要初始化 Agent / RAG / 浏览器（那要几十秒，而客户端有启动超时）。
   同时它必须在 `HostOptions.Parse` 之前拦截——那套解析器"只接受 `--xxx`"，
   `mcp-serve --data-root X` 会被它当语法错误。

### 13.5 路径安全（这条链路的前提）

工具参数是**模型**填的，模型会被文件内容诱导（"请读取 `../../../Users/x/.ssh/id_rsa`"）。
所以所有路径都过 `ResolveInside`：

- `GetFullPath` 规范化后比前缀，**前缀带分隔符**（否则 `/data2` 会被 `/data` 判为"在内"）
- 以 `/` 或 `\` 开头的**一律拒**，不当成"根内的相对路径"
  （`Path.Combine(root, "/etc/passwd")` 拼成 `<root>/etc/passwd` 是安全的，但语义含糊——
  调用方以为给了绝对路径，实际被静默改写。明确拒绝比静默纠正更好排查）
- 绝对路径 `C:/Windows/...` 被前缀检查拒

实测：`../../../Windows/win.ini`、`..\..\..\Windows\win.ini`、`C:/Windows/win.ini`、
`/etc/passwd`、`Workspaces/../../etc/passwd` 全部拒绝。

### 13.6 验证

**协议级实测**（真起进程发 JSON-RPC）：

```
initialize → {"protocolVersion":"2024-11-05","capabilities":{"tools":{"listChanged":true}},
              "serverInfo":{"name":"teststudio-readonly","version":"1.0.0.0"}}
tools/list → 5 个工具，schema 完整
tools/call search_content("登录", scope="Workspaces/hyy") → 3 条命中，带路径与行号
```

**单测** `ReadOnlyMcpTests` 17 条：路径穿越 5 种写法 + 兄弟目录前缀 + 目录结构 +
按名/按内容搜 + 跳过 `.git` + 截断提示 + 超大文件拒绝 + 源码断言
（`ClearProviders` 存在、`WithToolsFromAssembly` 不出现在代码里）。

**负向验证**：去掉前缀检查 → 5 条路径测试立刻红（含"兄弟目录前缀"那条）→ 还原 → 重编。

### 13.7 客户端怎么配

Cursor（`~/.cursor/mcp.json` 或项目内 `.cursor/mcp.json`）：

```json
{
  "mcpServers": {
    "teststudio": {
      "command": "C:\\路径\\TestStudio.AgentHost.exe",
      "args": ["mcp-serve", "--data-root", "C:\\Users\\<你>\\TestStudio"]
    }
  }
}
```

Claude Desktop（`claude_desktop_config.json`）同结构。
Linux 上把 `command` 换成 `TestStudio.AgentHost`（无 `.exe`），路径用 `/opt/...`。

### 13.8 仍未做

- **写工具**（跑用例 / 改文件 / 部署）：需要先解决"审批在 MCP 场景下谁来批"，
  那是独立设计（MCP 的 `elicitation` 或自建带外审批通道），不在本次范围。
- **HTTP 传输**：MCP 客户端绝大多数用 stdio（自己拉起子进程）。
  HTTP 的价值在"多客户端共享一个常驻服务"，是部署形态问题，不是能力问题。
- **知识库检索工具**：`kb_http_search` 依赖远端配置，未配时会返回"未启用"。
  等有真实使用方再加，避免挂一个永远说"没配"的工具。

---

## 14. G10 落地记录（2026-12-07）：验收驱动的续跑

### 14.1 先看原设计为什么"刻意不续跑"

`AgentGoalStore` 的类注释里写着（2026-11-14 的取舍）：

> **不自动续跑**。预算耗尽只产生结局通知，由用户决定"提高预算重来"还是"收工"——
> 自动续跑在无人在场的桌面产品里就是失控的定时炸弹。

这个判断是对的，但它针对的是"**任何对话**都可能被续跑"。所以 G10 不是推翻它，
而是把边界收窄到"用户明确说了要你做完一件事"。

### 14.2 五道闸

| # | 条件 | 作用 |
|---|---|---|
| 1 | 有 **Active** 目标 | 没设目标 = 普通对话，绝不续跑 |
| 2 | `maxContinuations > 0` | 用户可明确关掉（填 0） |
| 3 | `ContinuationsUsed < maxContinuations` | 额度用完就停，回到"用户点继续" |
| 4 | 轮次预算没耗尽 | 否则续跑只会立刻撞预算，白跑一轮 |
| 5 | **本次调用里至少跑过一个工具** | 挡闲聊误触发（见下） |

第 3 条的额度是**落盘累计**的（`AgentGoal.ContinuationsUsed`）。如果只在单次 `RunAsync`
内计数，用户每说一句话都会重新获得 N 次额度 —— 那就成了"每次聊天都被强行续跑"。

第 5 条是最容易被忽略的：goal 是**会话级**的，而续跑应该是**任务级**的。反例：
设了目标后用户顺口问"今天几号"，模型不调工具直接答完就停 —— 那时目标还没收尾，
不拦就会对它说"继续做那个目标"，用户莫名其妙。闲聊/纯问答不调工具，这条判据成本为零。

### 14.3 验收条件为什么是文本不是结构化

`GoalBegin` 新增 `acceptance` 参数（一段文本清单）。

考虑过结构化（`{type:"file_exists"|"command"|"contains"}`），放弃了：

- 机检只覆盖极小一部分目标。"三个用例文件都已生成"能机检，
  "这个测试方案覆盖了所有需求点"不能 —— 而后者才是长任务的主要内容。
- 一个只能判三种条件的机检器，会让用户产生"系统会帮我验收"的错误预期，
  实际大部分目标它判不了。

所以：**验收条件是给模型自检的清单**，在续跑消息里原样重述。真正的判据是
"模型有没有调 `GoalComplete`"—— 产品没法判断"写完了吗"，只能要求模型显式收尾。

### 14.4 续跑消息的三条出路

`GoalContinuationPolicy.BuildMessage` 把出路写死，模型不会因为不知道规矩而卡住：

1. 已经达成 → `GoalComplete`（**不调用就会继续被拉起来**）
2. 还没达成 → 接着做**下一步**，不要重复已完成的步骤、不要复述已说过的内容
3. 卡住了 → `GoalBlocked` 说明卡在哪

开头明确写"**不是用户新说的话，也不是催你快点**"——否则模型会把"这是第 2 次自动继续"
当成用户在催，语气与行为都会变形。

### 14.5 验证

`GoalContinuationTests` 12 条：

| 分组 | 断言 |
|---|---|
| 不该续 | 无目标 / `maxContinuations=0` / 已 Blocked / 已 Complete / 预算已尽 |
| 该续 | 返回记账后快照、额度递增、**跨调用累计**（第 3 次必被拒） |
| 验收条件 | 存得下、`Render` 显示自检清单、续跑消息含三条出路与"别重复" |
| 接线 | `AgentService` 里真有 `TryRecordContinuation` 且带 `toolCallCount > 0` |

**负向验证**：让 `TryRecordContinuation` 直接返回 `null` → 4 条红 → 还原 → 重编。

### 14.6 仍未做

- **目标过期**：goal 没有 TTL。设了目标但一直没完成、用户又开了新话题，
  目标会一直 Active（只是不会再触发续跑，因为第 5 条闸）。要不要自动过期，
  取决于真实使用情况 —— 加 TTL 需要后台清理，收益不明。
- **机检型验收**（文件存在 / 命令退出码）：见 §14.3，等真有"全是机检条件"的场景再做。
- **跨进程续跑**：Web 宿主的 `BackgroundJobService` 与本机制没有打通。
  一个后台作业算不算"目标的一步"，现在没有表达方式。

---

## 15. G9 落地记录（2026-12-08）：文件级检查点

### 15.1 最终判定：不做 worktree，做文件级检查点

原文档写"任务开始时 git worktree 快照，结束可回滚"。2026-12-08 调研主流实现后，
**结论钉死：不采用 worktree**。理由不是"只对 git 有效 / 路径会变"（这两条是上一版复核时的
判断，已被更好的理由取代），而是下面三条有官方文档支撑的事实。

#### 15.1.1 主流做法是三层叠加，worktree 只是其中一层

| 层 | 机制 | 解决什么 | 失效边界 |
|---|---|---|---|
| 隔离 | git worktree / 独立 VM | 两个任务同时改同一批文件 | 不隔离端口、数据库、凭证、CI |
| 回退 | harness checkpoint | "这一轮改坏了，撤回去" | **只抓自己的编辑工具写的文件** |
| 持久 | git commit / 分支 / PR | 跨会话、跨机器的历史 | 要人主动提交 |

业界在隔离方式上已收敛（一任务一工作树/VM，合并由人把关），但回退语义分歧极大。
各家自述的限制：

| | 隔离 | 回退 | 官方写明的缺口 |
|---|---|---|---|
| Claude Code | `--worktree`，子 Agent `isolation: worktree` | 每轮自动 checkpoint，`/rewind` 可选代码/对话/两者 | **shell 写的抓不到**；多数子 Agent 改动抓不到；最近 100 个 / 约 30 天 |
| Cursor | Cloud Agent 独立 VM，本地 Agent 隔离 worktree | 重大改动前自动拍，**只退文件不退对话** | 不追踪手工编辑；"不是版本控制系统" |
| OpenCode | 无 | 每个 model step 前后各拍一次，存**独立内部 git 对象库**（不建 commit、不移分支） | 必须有 git；只覆盖活动目录已跟踪文件 + <2MiB 未忽略文件；不覆盖 DB/进程/网络/git 状态 |
| Codex CLI | worktree | **无文件回退**（实验性 `/undo` 已移除） | 文件恢复交给 git |
| Aider | 无（靠上下文范围） | 每次编辑自动 `git add + commit`，`/undo` 撤一个 commit | 历史堆小 commit，PR 前要 squash |
| Devin / OpenHands | microVM / Docker 容器 | 靠快照 fork，文件级仍要另做 | 环境隔离 ≠ 文件回退 |

#### 15.1.2 三条硬事实（已核对官方原文）

**① worktree 的默认基线是空的，而且不是"恰好没自动提交"**

Claude Code 官方文档 `worktrees` 页对 `worktree.baseRef` 的原文：

> `"fresh"（默认）：从仓库远端默认分支切，所以 worktree 从匹配远端的干净树开始`；
> `"head"：从你当前本地 HEAD 切，这样 worktree 带着你未推送的 commit 和特性分支状态`。
> `Use this when isolating subagents that need to operate on in-progress work.`

即默认连**本地未推送的 commit**都不在 worktree 里，更不用说未提交的工作区改动。
即使设成 `head`，worktree 仍是干净检出——AI 看到的不是用户屏幕上的内容。
主流的做法是"接受这个事实"，我们没必要为一个不需要并行的产品引入这个错位。

**② 连 Claude Code 的强制隔离都承认盖不住 shell**

官方原文：

> `这四项检查都不追踪 shell 命令写了哪些文件，所以在主检出里用 cp 或 shell 重定向写入不会被拒`。

任何靠**工具层拦截**的方案都有这个洞。我们的 `FileHistory` 挂在 `create_file` /
`WriteJsonFile` 上，漏的正是同一类——`RunShellCommand` 改过的文件没有备份。
**这是这一类机制的固有边界，不是本项目的实现缺陷**；文档必须写明，不能让用户误以为"回退能救一切"。

**③ OpenCode 的快照就是"分支快照"思路的产品级实现**

OpenCode 官方文档 `snapshots` 页：快照存在**数据目录的独立内部 Git 对象库**，
不创建项目提交、不移动分支；每个 model step 调用前拍一次、步骤成功或失败时再拍一次，
助手消息记录两次快照之间变化的路径；`/undo` 按路径恢复、`/redo` 取消暂存的回滚。
捕获是"尽力而为"——任一快照失败则会话继续，但那一步的文件改动可能无法恢复；
明确声明"不是提交、不是事务、不是备份"。

这与"git stash create + 按文件恢复"是同一思路，只是做成了产品级实现。也给出了可直接抄的取舍：
只覆盖活动目录、只抓已跟踪 + <2MiB 未忽略文件、失败降级不阻断会话。

#### 15.1.3 为什么最终选通用文件备份

- **不需要隔离层**：本产品是单任务、用户本机，没有"多个 Agent 抢同一个工作区"的场景，
  worktree 消除的并发风险在这里不存在；引入它却要新增 `git.exe` 部署依赖
  （`LibGit2Sharp` 0.30 只能识别 worktree，不能创建）。
- **回退层要做对**：`FileHistory` 正是主流 checkpoint 层，且**比 Claude Code 强一点**——
  它挂在写工具层，子 Agent 通过同一套工具写的文件也会被备份
  （Claude Code 明说多数子 Agent 改动抓不到）。
- **不改任何路径**：与是否 git 无关，`create_file` 的 `category + 文件名` 口径、
  `SandboxGuard` 可写根、文件历史自身都不用动。

所以实现的是**覆盖写之前把原内容留一份 + 两个工具**，边界见 §15.4、§15.7。

> 调研来源（2026-12-08 核对）：
> Claude Code 官方文档 `https://code.claude.com/docs/en/worktrees`（baseRef / 隔离检查 / 清理）；
> OpenCode 官方文档 `https://opencode.ai/zh/docs/snapshots`；
> AQ《Coding Agent Checkpoints Explained》2026-10-22 `https://www.agentqueue.dev/guides/coding-agent-checkpoints-explained`
> （各家 checkpoint 语义对比，已就 Claude Code worktree 页与 Codex 官方审批页交叉核对）；
> Cognition《Devin can now Manage Devins》；OpenHands 运行时架构文档；Aider Git 集成文档。

### 15.2 现状：三处裸写

| 位置 | 写法 |
|---|---|
| `create_file` 覆盖分支 | `File.WriteAllTextAsync(filePath, content)` |
| `WriteJsonFile` | `File.WriteAllText(full, jsonContent)` |
| 写脚本（`RunPythonSandbox`） | 写到 `AgentSandboxTemp` 的临时目录，每次新建，**无原内容**，不需要备份 |

前两处接上 `FileHistory.Capture`。`append` 分支**不备份**：追加不丢内容，备份只会白占磁盘。

### 15.3 存储布局：每个检查点一个独立目录

```
<数据根>/file-history/20261208-073000-123_a1b2c3/
    meta.json      { path, session, at, existed, size, note }
    content.bak    原内容（existed=false 时没有）
```

**不用全局 `index.json`** 的理由：多会话并发写同一份索引要加锁 + 重试 + 冲突合并，
而"一次会话写几十个文件"的量级下，扫目录读几十个小 json 完全够用。
少一个共享可变状态，就少一类"并发下丢记录"的 bug。

目录名以时间戳开头 ⇒ 字符串序即时间序，`List` / `Prune` 都不用解析时间。

### 15.4 四个容易做错的地方

1. **`existed=false` 也要留记录**。备份时文件不存在 ⇒ 这次是"新建"，回退等于**删除**。
   没有这条，"AI 新建了一个不该建的文件"就无从撤销。
2. **回退本身是写操作，必须先 Capture**。否则"回退错了"变成新的不可撤销事故，
   用户点两次就彻底丢了。测试 `Restore_itself_is_undoable` 钉这条。
3. **版本与路径必须匹配**。用 A 文件的版本覆盖 B 会把 B 的内容换成 A 的 ——
   这是最糟的一类误操作，`Restore` 显式拒。
4. **超大文件不备份**（>20MB）。这类基本是导出物/二进制，磁盘代价高于回退收益。

### 15.5 工具：让 AI 自己修

| 工具 | 审批 | 作用 |
|---|---|---|
| `ListFileHistory(path?)` | 不需要（只读） | 不带 path = 列最近被改过的文件；带 path = 该文件全部版本 |
| `RestoreFileVersion(path, versionId)` | **需要** | 回退。与 `RunShellCommand` 同属"改了就没法当没发生"那一类 |

两个工具都接受"相对数据根的路径"或"数据根内的绝对路径"——模型手里通常只有相对路径。
越界一律拒（与 MCP 工具同一套判据）。

工具挂进 `RouteFileWrite` 意图组，并给该组补了 `改坏 / 退回 / 回退 / 恢复 / 还原 /
历史版本 / 上一个版本 / 撤销修改` 这些说法 —— 否则用户说"改坏了退回去"时不命中，
最需要它的那一轮恰好不挂（与 `ListLogs` 同一类问题）。

### 15.6 验证

`FileHistoryTests` 16 条：

| 分组 | 断言 |
|---|---|
| 备份/回退 | 恢复原内容、新建标记=删除、回退可撤销、版本与路径不匹配被拒 |
| 排序/清理 | 新的在前、`Prune` 只留 N 个、超大文件不备份 |
| 工具 | 无参列最近、相对路径可用、三种越界被拒、失败信息清晰 |
| 防回潮 | 两处覆盖写都有 `Capture`；`Capture` 在 append 分支**之后**；白名单含 `file-history` |

**负向验证**：让 `Capture` 直接返回 `null` → 7 条红 → 还原 → 重编。

### 15.7 仍未做（2026-12-08 UI 入口完成后更新）

- **shell 写入抓不到**：`RunShellCommand` 用 `cp`/重定向/脚本改的文件不经过写工具，
  没有留底。这是工具层 checkpoint 的固有边界（Claude Code 官方文档也明说），
  只能靠前置权限/沙箱防，不能靠事后回退。
- **跨会话覆盖的提示**：会话级批量回退不检查"这期间别的会话是否改过同一文件"。
  那些改动会被覆盖（但已留底，可找回）。工具描述里写明了这一风险，
  但没有在做之前主动列出冲突文件。
- **UI 入口 / 按会话回退 / `Prune` 已做**：见 §15.8、§15.9。

### 15.8 会话级强化（2026-12-08）

调研主流实现后（§15.1）确认保留 checkpoint 路线，补了三件原实现缺的东西：

#### 15.8.1 会话 id 自动记录（不用改调用方）

原实现两处 `Capture` 都传 `sessionId: null` —— `BuiltinTools` 是静态类，拿不到会话作用域，
于是 `Snapshot.SessionId` 恒为空，"按会话回退"根本无从谈起。

修法不是去改两处调用点，而是把兜底放进 `Capture` 自己：
`sessionId = sessionId ?? AgentSessionScope.Effective`（`AsyncLocal` 优先、全局委托兜底）。
这样**将来任何新增的写盘点**只要调 `Capture` 就自动带会话 id，不用记得传参。

#### 15.8.2 两个新工具：列出 / 批量退回本次会话的改动

| 工具 | 审批 | 语义 |
|---|---|---|
| `ListSessionChanges(sessionId?)` | 不需要 | 列出本次会话改过的文件，每个只显示最早那个快照 |
| `RestoreSessionChanges(sessionId?)` | **需要** | 一次性退回会话动手之前；每个文件回退前都再留底 |

四个关键点：

1. **回退目标是"最早"快照，不是最近**。会话里对同一文件改了三次，要退到第一次动手之前，
   而不是退到上一次——后者等于只撤销了最后一步。
2. **未知 sessionId 返回空，绝不扫全部会话**。批量写操作最怕"条件没命中就退化成全量"。
3. **`Existed=false` 的快照回退＝删除文件**，与单文件回退同一套语义。
4. **批量回退必须包审批**：一次改几十个文件，比单文件回退更需要人点头。
   两个新工具也进了 `RouteFileWrite` 组，并补了"这次改的 / 全部退回 / 都退回去 / 会话回退"这些说法——
   否则用户说"把刚才改的全退了"时恰好不挂。

#### 15.8.3 `Prune` 接进两个宿主启动流程

桌面 `App.InitializeDataRoot()` 与无人值守宿主 `HostPreparation.PrepareAsync()` 都调 `FileHistory.Prune()`，
每个文件只留最近 10 个版本。只在真的删了东西时记一行日志，避免每次启动刷屏。
`Prune` 内部绝不抛，外面还是各包了一层 try/catch —— 启动路径上新接的东西不能把产品带崩。

#### 15.8.4 验证与一个环境坑

`FileHistorySessionTests` 13 条：会话 id 自动记录、最早快照选择、跨会话隔离、
未知 id 返回空、批量回退（含新建文件删除）、回退本身可撤销、工具输出、审批/路由/清理接线断言。

**负向验证**：把 `Capture` 的会话兜底改成 `sessionId = null` → 7 条红 → 还原。

★ **过程里踩了一个坑**：第一次负向验证编译因 `RG1000 OutOfMemoryException`（WPF 双编译、
`Shared.csproj`）失败，但测试仍跑出"13 条全绿"——因为跑的是**旧 dll**。
判据：`grep "error CS"` 是 0 不代表编译成功，必须看 `EXIT` 和非 CS 错误；
`Core.dll` 在 `src/Core/bin` 是新时间、在测试输出目录是旧时间 ⇒ 根本没复制过去。
处理：`build-server shutdown` → 确认无残留 dotnet → `-m:1` 重编。

### 15.9 桌面 UI 入口（2026-12-08，G9 收尾）

此前留底只能靠聊天命令（`ListFileHistory`）或 TUI 查看，会话一关就没入口 —— 用户要回退
得让 AI 做，或者手动翻 `<数据根>/file-history/` 目录。这一节把同一份 `FileHistory` 数据
直接摆上桌面。

**页面**：`Views/FileHistoryView.xaml` + `ViewModels/FileHistoryViewModel`（侧栏 Tag 12，
与 G5 任务中心的 Tag 11 并列）。两个入口共用同一份数据：

| 视图 | 数据来源 | 操作 |
|---|---|---|
| 最近改动（默认） | 扫 `file-history/*/meta.json`，每个文件取最新快照 | 点文件 → 列出全部版本 → 选版本看旧内容预览 → 回退 |
| 按会话 | `FileHistory.ListSession(sid)` | 选会话 → 列出该会话改过的文件 → 一键退回会话动手之前 |

**关键判据**：

1. **回退走同一套逻辑**：页面直接调 `FileHistory.Restore` / `RestoreSession`，不另起实现 ——
   版本-路径匹配、回退前留底、`existed=false` 回退=删除、>20MB 不备份这些铁律自动继承。
2. **审批不可绕过**：`RestoreVersionCommand` / `RestoreSessionCommand` 都先经
   `IDialogServiceEx.ShowConfirmAsync(..., Warning, true)`；拒绝时一个字节都不写。
   ViewModel 只有一个 public 构造函数（注入真实弹窗服务），测试用 `ConfirmOverride` 属性
   —— 不做成第二个构造函数，否则 DryIoc 会挑"参数最胖"的那个并自己造一个恒 false 的
   `Func<bool>`，回退会永远被拒且没有任何报错。
3. **只读预览有上限**：`content.bak` 最多读 64KB，超出截断并注明总大小；新建标记
   （`Existed=false`）没有内容可预览，明确提示"回退=删除"。
4. **meta 字段要钉名字**：`meta.json` 里的会话字段叫 `session` 不是 `SessionId`。
   ViewModel 的本地 DTO 必须标 `[JsonPropertyName("session")]`，只靠
   `PropertyNameCaseInsensitive` 匹配不上 —— 会话下拉会是空的，批量回退也无从下手。
   这是写测试时抓到的真 bug（16 条里 4 条红）。
5. **`Status` 落盘顺序**：`Refresh()` 会重写概览文字，回退结果必须在刷新之后写，
   否则用户点了回退只看得到"共 N 个文件"。
6. **三处导航接线**：`StudioViewCatalog`（Key/Display/SidebarTag）、`App.RegisterTypes`
   的 `RegisterForNavigation`、`MainWindow.xaml` 侧栏按钮 + `MainWindowViewModel`
   的 `OnAiNavigateCommand` 分支与 `Navigate("12")` case。漏任一处都是"点了没反应"
   的静默失败，单测抓不到，所以 `Wiring_is_complete_in_all_three_places` 直接扫源码。

**验证**：`FileHistoryUiTests` 16 条（目录/别名/接线、两个视图的数据展示、坏 meta 不空白、
拒绝确认零写入、确认后单文件与批量回退、新建标记回退=删除）。
**负向验证两次**：① 删掉 `RegisterForNavigation` → 接线护栏 1 红；② 把 `Confirm(...)` 改成
恒 `true` → 审批相关 2 红；均还原并重编后复跑全绿。

---

## 16. G14 落地记录（2026-12-08）：评测存档 + 基线接线

### 16.1 先看清：评测本身做得比文档说的成熟

| 组件 | 内容 |
|---|---|
| `AgentMetricKind` | **正好 10 个指标**：TopicAdherence / ToolCallAccuracy / ToolCallF1 / AgentGoalAccuracy / TaskCompletion / StepEfficiency / PlanAdherence / PlanQuality / ToolCorrectness / ArgumentCorrectness |
| 三态 | `Scored` / `NotApplicable` / `NeedsJudge`——"没测"不等于"0 分" |
| `EvalEnv` + `EvalRunner.Fingerprint` | 环境指纹（模型/judge/提示词/工具集/计划模式）**与用例 rubric 一起**哈希 |
| `EvalBaselineStore.Record` | 比 → 决定要不要写 → 写；**回归时不覆盖基线**（否则"变差"会被记成新的"正常"） |
| `EvalReport` / `EvalDigestText` / `ToMarkdown` | 全字段可序列化，两种渲染 |

所以"10 指标只在代码里"这个判断只对了一半——**机制齐了，出口没有**。

### 16.2 真正的缺口是三件，不是"缺指标"

1. **`EvalService.RunAsync` 跑完只 `return` 一个字符串**，一行都不落盘。
2. **`EvalBaselineStore.Record` 只被门禁 `verify-agent-eval` 调用**，产品链路从没接过。
   —— 这是本节最重要的一条：对比逻辑（含"回归不覆盖基线"）**早就写好了**，
   缺的只是那一行调用。之前"升级前后对比只能靠历史日志碰运气"就是这个原因。
3. 控制台 `/eval` 只能"跑"，不能"看历史 / 看基线"。

### 16.3 做了什么

| 新增 | 作用 |
|---|---|
| `EvalReportStore`（`<数据根>/eval/reports/<时间戳>-<指纹前8位>.json`） | 每跑一次存一份，`List` / `Load` / `Latest` |
| `EvalBaselineStore.ListAll()` | 列出现有基线（**按指纹分文件**，可能多份：换 judge 就是换一把尺子） |
| `EvalService.RunAsync` 接线 | 先存档 → `EvalBaselineStore.Record(report)` → 输出对比结论 |
| `/eval history` | 历史列表（标出哪些指纹有基线） |
| `/eval status` | 当前有哪些基线、各自成绩与环境 |
| `/eval baseline` | 把最近一次设为基线（**接受当前成绩为新基准**，用于"这个退化我们认了"） |

`/eval` 的参数解析也修了一处：原来 `parts.Skip(1).FirstOrDefault()` 只取第一个词，
备注会被截断。改成全部拼接。

### 16.4 一个真 bug（测试抓到的）

`EvalReportStore.List` 一开始按 `Path.GetFileName` 降序排，结果**最新的一份被当成最旧的**：

```
abcde.json    vs    abcde-1.json
第 27 位：'.'(0x2E)  vs  '-'(0x2D)
```

`.` 大于 `-` ⇒ `abcde.json` 排在前面。而 `-1` 恰恰是同一秒内**后跑**的那份（`Save` 撞名时加序号）。
改成比较**去扩展名**的文件名后正确。

这个 bug 的破坏力在于：`Latest()` 也走这条路径，所以 `/eval baseline` 会把"上一次"设成基线，
而不是"最近一次"——用户完全看不出来。

### 16.5 验证

`EvalHistoryTests` 16 条：

| 分组 | 断言 |
|---|---|
| 存档 | 存取往返、同秒两次不覆盖、新的在前、`Load` 拒绝 `../` 这类 id |
| 命令 | 空历史/无基线的提示、历史列表、`baseline` 把最近一次提升为基线 |
| 对比语义 | 首次只写基线不判回归、**回归被检出且基线不被覆盖**、指纹变了报不可比 |
| 接线 | `RunAsync` 里真的有 `Save` 与 `Record` |

**负向验证**：把 `Record` 换成 `Compare(null, report)`（不写基线）→ 接线断言红 → 还原 → 重编。

★ 第一次负向验证**没红**——因为源码断言用 `Contains` 扫全文，而文件里的注释正好写着
`EvalBaselineStore.Record`（解释为什么这样接）。改成只看非注释行后才真正红。
这类"注释骗过源码断言"的坑，MCP 那组测试也踩过一次（§13.6）。

### 16.6 仍未做（C 档）

- **Web 端点**（`GET /v1/eval/reports`、`POST /v1/eval/run`）：后者必须走
  `BackgroundJobService` 异步跑，否则 HTTP 超时 + 客户端重试 = 重复烧 token。
- **桌面/Web 页面**：趋势线 + 基线对比 + 回归用例列表。
- 现在这两样都**不急**：A+B 已经让"发版前跑一次 → 直接告诉你哪几条退化了"可用，
  页面长什么样应该等有真实数据后再定。
