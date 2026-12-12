<!-- 本文与数据根下的 teststudio.md 同源（2026-12-02 重写）。
     权威副本放仓库里便于评审与追溯；改完请同步覆盖数据根那份。 -->

# TestStudio 目录约定（2026-12-02 修订）

> 本文描述**运行期**的两个根，不是源码目录。
>
> 上一版写于 2026-11 之前，那时"数据根"就是 `<exe>\TestStudio`；2026-11-30 数据根默认搬到
> `%USERPROFILE%\TestStudio` 之后，同一个相对路径指向了两个不同目录 —— 这是"迁移后缺了很多东西"
> 的根源。本版按现状重写。

## 1. 两个根（先分清，否则一切都会看错）

| | 路径 | 内容 | 可写 | 谁维护 |
|---|---|---|---|---|
| **发行根 InstallRoot** | `<exe>\TestStudio`（如 `…\bin\Debug\net10.0-windows10.0.19041.0\TestStudio`） | `DefaultSkills/`、`DefaultAgents/`、`DefaultCase/`、`DefaultTemplates/`、`AGENTS.md`、`SOP.md`、`eval/`、`web/`、`Tools/` | 只读 | 构建产物，跟着 exe 升级 |
| **数据根** | `%USERPROFILE%\TestStudio` | 配置、数据库、工作区、会话、日志、缓存、浏览器登录态 | 可写 | 产品运行期写入 |

**数据根解析优先级**：`--data-root` → 环境变量 `TESTSTUDIO_DATA_ROOT` → `portable.txt`
（exe 旁存在则用 InstallRoot）→ `%USERPROFILE%\TestStudio`。

> 所以"迁移后少了 DefaultSkills / DefaultTemplates / AGENTS.md / SOP.md / eval" **不是丢数据**：
> 它们是程序资产，按设计留在发行根，重装/升级时跟着换新。只有 `eval/` 例外 —— 用户自备的
> 评测用例可以放数据根 `eval/cases`（优先级高于发行根）。

## 2. 根目录规则：**只放 json 和 db**

> 日志一律进 `logs/`，外部工具一律进 `Tools/`，其余按功能进子目录。

| 文件 | 内容 |
|---|---|
| `config.json` | 主配置：模型与 API Key、工作区、部署、SoS、企微、A2A、全局变量。**含密钥，勿外传** |
| `Toolconfig.json` | 工具开关、技能/MCP 开关、审批模式 |
| `Treeconfig.json` | 资源树展开状态（纯 UI，可删） |
| `Activityconfig.json` | 首页活动流 |
| `Promoptconfig.json` | 提示词配置（拼写为历史遗留） |
| `settings.json` | 应用设置 |
| `mcp_state.json` | MCP 运行态开关 |
| `agent-hooks.json` | Agent Hook 规则 |
| `agent-console-session.json` / `agent-console-sessions.json` | 控制台当前会话 / 会话索引 |
| `automation-preferences.json` | 自动化脚本偏好（语言、框架、缺陷系统） |
| `autotest-memory.json` | 单测生成记忆 |
| `scheduled_tasks.json` | 定时任务 |
| `session_state.json` / `quick_phrases.json` | 聊天会话状态（草稿/滚动锚点）/ 快捷短语 |
| `userinfo-memory.json` | 用户长期记忆（丢了 Agent 会"忘了你是谁"） |
| `subagent-tasks.json` | 子 Agent 任务快照 |
| `ssh-known-hosts.json` | SSH 主机指纹 |
| `rag-index.json` | RAG 索引清单（文档 → 向量块的对应关系） |
| `data-root-migration.json` | **一次性**迁移报告（谁迁了什么、失败项），可归档 |
| `teststudio.md` | 本文（人工维护） |
| `chat_history.db` | 聊天消息 + AI 记忆 + 向量历史（SQLite） |
| `rag.db` | RAG 向量库（SQLite） |
| `quota.db` | 用量配额 |
| `a2a_tasks.db` | A2A 任务表 |

> 标"按需生成"的文件在没用到对应功能前不会出现，属正常。

## 3. `logs/`：所有日志与运行痕迹

| 子项 | 内容 | 保留 |
|---|---|---|
| `TestStudio.log` | 应用主日志；10MB 归档到 `archive/yyyyMMdd/` | 归档 7 天 |
| `archive/` | 主日志归档 | 7 天 |
| `teststudio-crash.log` | 崩溃日志 | — |
| `teststudio-agent-debug.log` / `teststudio-gen-timing.log` | Agent 调试 / 生成耗时 | — |
| `agent-host-*.log` | 独立宿主（AgentHost）日志，按天 | — |
| `data-root-migration.log` | 数据根迁移过程 | — |
| `browser-engine.txt` | 执行引擎配置（`engine=webview2|moli`、`moliPath=`） | — |
| `ToolCallLogs/yyyyMMdd.log` | 每次工具调用的参数/结果摘要 | — |
| `TokenUsage/yyyyMMdd.log` | 每轮 token 用量 | — |
| `ContextBudget/yyyyMMdd.log` | 历史预算观测 + `ROTATE` 轮换行（自动调参依据） | — |
| `Stuck/yyyyMMdd.log` | 卡住检测样本 | — |
| `sessions/<会话>.jsonl` | 会话事件（turn / tool / end），回退与对账用 | — |
| `sessions/<会话>.messages.jsonl` | 会话正文原文（长会话数 MB） | — |
| `notes/` | 窗口轮换转存出去的上下文笔记（按会话分目录） | 30 天 |
| `effects/` | 工具副作用账（intent + outcome 两条流水） | 7 天 |
| `deadletters/` | 死信（重试耗尽 / 无法销账） | — |
| `toolerrors/` | 工具错误码统计 | — |
| `toolout/` | 工具结果裁剪前原文（排障用） | — |
| `goals/` / `plans/` | 目标与轮次预算 / 计划模式记录 | — |
| `subagents/<任务id>/` | 子 Agent 任务轨迹 | — |
| `notices/` | 通知收件箱 | — |
| `electrical_diag.log` / `plc_comm_diag.log` | 电气 / PLC 专项诊断 | — |

> **2026-12-02**：根级 `ToolCallLogs/`（早期版本写在根下的）已并入 `logs/ToolCallLogs/`；
> 启动时 `DataRootMigration.NormalizeLayout` 会自动做这件事（同名不覆盖）。
> 根下的 `electrical_diag.log` / `plc_comm_diag.log` 也已按同一规则处理（根级删除，
> 内容更全的旧版归档在 `logs/archive/legacy-root/`）。根下若再出现 `*.log`，那是旧版本残留，可以删 ——
> 启动时 `NormalizeLayout` 也会自动把这两个已知名字归位（`logs/` 已有新版就归档，不覆盖）。

## 4. `Tools/`：所有外部 exe

| 文件 | 用途 | 谁找它 |
|---|---|---|
| `moli.exe` | 外部无头浏览器引擎（CDP 9222，无人值守执行）；启动时探版本，低于实测基准 1.1.26 会提示（★ 当前随包引擎已是 1.1.31，但 94.1% 的保真度结论仍按 1.1.26 测；升级后 55 条未复测，别把 1.1.31 当"已测基准"） | `BrowserEngineManager` |
| `OpenCADStudio.exe` | DWG 导出引擎（`--export in.dxf out.dwg`） | `ElectricalCadExportService` |
| `soscmd.exe`（当前在 `SosCaches/`） | SoS 命令执行器 | `SosDbService` |
| `pandoc/pandoc.exe` | Word 导出转换 | `PandocService` |

**查找顺序**（`moliPath` 写相对路径时）：`<程序目录>` → `<程序目录>\TestStudio`（发行根）→ 数据根。
没写 `moliPath` 时先按 `InstallRoot\Tools\moli.exe`、`<数据根>\Tools\moli.exe` 找，再找 `PATH`。

> 为什么会认三处：2026-11-30 数据根迁移后，`TestStudio\Tools` 变成了两个目录
> （发行根下的、用户数据根下的）。只认其中一处就会出现"文件明明在，却报找不到"。

## 5. 应用通用数据（不是日志、不是 json/db）

| 目录 | 是什么 | 谁写 | 能删 |
|---|---|---|---|
| `Workspaces/` | **产品相关业务数据**（见第 6 节） | `StorageService` | ❌ |
| `skills/` | **个人级技能根**（2026-12-07）：个人技能包 / 顶层 md / MCP 服务器 json，跨工作区生效 | `StorageService`、`mcp add --scope user` | ❌（等于删个人技能） |
| `Sessions/` | 会话索引 `sessions_index.json` + `history_<id>.json` | `SessionStore` | 会丢聊天列表 |
| `ChatMemory/<会话>/memory.md` | 会话工作记忆（每轮问答摘要） | `WorkingMemoryService` | 会丢记忆 |
| `ChatAttachments/` | 剪贴板贴图（发送前暂存） | `ClipboardImagePaste` | ✅ |
| `PastedImages/` | 聊天粘贴图片（发出后留档） | `ChatPanelViewModel` | ✅ |
| `agent-screenshots/` | **Agent 失败取证 / 流程截图**（`fail_*.png`） | `PlaywrightTools`、`FlowBrowserAutomation` | ✅ |
| `Recordings/` | Playwright codegen 录制的原始脚本（`codegen_*.cs`） | `PlaywrightCodegenService` | ✅（留档） |
| `monitor/history/` | 主机监控历史，15s 采样、按天分文件 | `MonitorHistoryStore` | ✅（趋势清零） |
| `perf/baseline/` | 性能回归基线（下次跑完自动比回归） | `PerfBaselineStore` | ✅（等于重建基线） |
| `perf/lighthouse/` | Lighthouse 评分原始结果 | `LighthouseExporter` | ✅ |
| `PackageCache/` | 部署包下载缓存 | `DeployViewModel` | ✅（会重下） |
| `KnowledgeBase/` | **RAG 知识库源文档**（docx/pdf，索引进 `rag.db`） | `KnowledgeBaseService`、`RagIndexer` | ❌（等于清知识库） |
| `SosCaches/` | 每产品 SoS 协议库 `<产品>.db` + `soscmd.exe` | `SosDbService` | ❌ |
| `Components/` | 电气符号库 `library.json` / `library.manifest.json` | `ElectricalCatalog` | ❌ |
| `Diagrams/` | 电气图导出 `diagram_*.json` / `wirelist_*.csv` | `ElectricalDesignViewModel` | ✅ |
| `ElectricalProjects/` | 电气工程 `.elecproj`、`_templates/`、`_backup_*` | 电气模块 | ❌ |
| `story_analysis/` | 需求分析缓存 `story_analysis_cache.json` | `StorageService` | ✅ |
| `Downloads/` | 浏览器下载导出（Playwright `exportFilePath`） | `PlaywrightTools` | ✅ |
| `dwg2dxf/` | CAD 转换临时目录 | 电气模块 | ✅ |
| `pending-queue/` | 待发送消息队列（按会话） | `PendingQueueStore` | 会丢未发送消息 |
| `workflow-checkpoints/` | 生成工作流断点 | `GenerationWorkflow` | ✅ |
| `SecurityReports/` | 安全测试报告导出 | 安全模块 | ✅ |
| `eval/cases/` | **用户自备**评测用例（控制台 `/eval` 读它） | `EvalCasePaths` | ✅ |
| `WebView2_Default_Data/` | 主界面 WebView2 profile | `WebView2EnvironmentProvider` | ✅（丢登录态） |
| `WebView2_Editor_Data/` | 编辑器 profile | 同上 | ✅（丢登录态） |
| `WebView2_Playwright_Data/` | Playwright 驱动的 profile | 同上 | ✅（丢登录态） |

> **2026-12-02 两处改名**（旧名会被启动时自动搬过去）：
> `screenshots/` → `agent-screenshots/`（它只是 Agent 取证，别和版本级 `Screenshots/` 混）；
> `Docs/` → `KnowledgeBase/`（它是知识库源文档，不是文档产物）。

## 6. `Workspaces/`：产品相关，全部放这里

```text
Workspaces/<工作区>/
├─ .git/ .gitignore          工作区自己的版本管理（业务资产，不是源码库）
├─ last-run.json             最近一次执行摘要
├─ McpServer/                工作区私有 MCP Server
├─ Templates/                工作区级模板（跨产品共享）
│  ├─ SkillTemplates/ PromptTemplates/ TestCaseTemplates/
│  └─ WordTemplates/ TestPlanTemplates/ TestReportTemplates/
└─ <产品>/<版本>/             版本级业务数据（按 FolderCategory）
   PRDocuments/ DSDocuments/ TestPlans/ TestCases/ RunnedTestCases/
   Bugs/ TestReports/ Scenarios/ FlowGraph/ MindMaps/ TestScripts/
   ElectricalDesign/ Screenshots/ Logs/ Temp/ Api/{Http,Mqtt,Websocket}/
```

- 版本路径 = `Workspaces/<工作区>/<产品>/<版本>`，由 `StorageService.GetVersionRoot` 决定。
- 版本级 `Screenshots/` 是**用例执行截图**，与数据根 `agent-screenshots/` 不是一回事。
- **`Tasks/` 不建目录**：任务账在 `logs/tasks/`，资源树里是独立根节点。

## 7. 清理、备份与迁移

**可以安全删（会自动重建）**：`logs/`、`PackageCache/`、`agent-screenshots/`、`PastedImages/`、
`ChatAttachments/`、`Recordings/`、`Diagrams/`、`story_analysis/`、`Downloads/`、`dwg2dxf/`、
`perf/lighthouse/`、`monitor/`、各版本 `Temp/`、`WebView2_*_Data/`（丢登录态）、
`config.json.bak-*`、`data-root-migration.json`。

**不要删**：`Workspaces/`、`skills/`、`KnowledgeBase/`、`SosCaches/`、`Components/`、`ElectricalProjects/`、
`config.json`、`Toolconfig.json`、`chat_history.db`、`rag.db`、`quota.db`、`a2a_tasks.db`、
各工作区 `.git/`。

**备份/迁移**：

1. 备份**数据根**（`%USERPROFILE%\TestStudio`）即可覆盖全部业务数据与配置；
   发行根是程序资产，重装即恢复，不必备份（`Tools/` 里自己放的 exe 除外）。
2. 便携迁移：在 exe 旁放 `portable.txt` → 数据根变成 `InstallRoot`；启动时会把默认用户目录那份
   **反向补齐**过来（只复制、不覆盖）。
3. 换机器：连同 `Tools/`（moli.exe / OpenCADStudio.exe）一起带走，否则执行链会报"找不到引擎"。

## 7.1 发布（开箱即用）

单文件发布分两步（脚本自己不 build，资产从构建输出拷）：

```powershell
.\build.ps1 -Target src/TestStudio/TestStudio.csproj -Configuration Release   # 先构建
.\src\TestStudio\publish-app.ps1 -NoR2R                                        # 再打包
```

- `-NoR2R` 关掉 ReadyToRun 本机码预编译：实测 R2R 卡在 `crossgen2` 10 分钟以上（退出码 143 / `NETSDK1096`），关掉后打包仅 36 秒。**内部联调用它**；正式发版去掉开关走默认 R2R（冷发布约 13 分钟）。
- `-IncludeTools` 才带上 moli/OpenCADStudio。

它做的事：单文件 exe + 从**构建输出**补齐运行时资产（publish 收集链路带不全）+ **发布后 11 项校验**（缺一项就失败）。
必须与 exe 同级的资产：`TestStudio\`（AGENTS.md / SOP.md / DefaultSkills / DefaultAgents / DefaultTemplates / DefaultCase / eval）、`wwwroot\`、`.playwright\`（110M，缺了所有浏览器工具不可用）。

## 8. FAQ：五个最常被问的目录

| 目录 | 一句话 | 删了会怎样 |
|---|---|---|
| `monitor/` | 主机监控历史（CPU/内存/磁盘曲线，15s 采样、7 天） | 只丢"过去 24 小时"的趋势图 |
| `perf/` | 性能判据（`baseline/`）+ 评分结果（`lighthouse/`） | 下次跑完会重建基线，"与上次比"失效 |
| `Recordings/` | Playwright codegen 录制的原始脚本 | 只丢录制留档，不影响执行 |
| `PackageCache/` | 部署包下载缓存 | 下次部署重新下载 |
| `agent-screenshots/` | Agent 失败取证 / 流程截图（**不是**用例截图） | 只丢取证图片；用例截图在版本目录 `Screenshots/` |
