# 数据根清单（2026-12-02，待审核）

> 目的：给 `teststudio.md` 换一版**能对得上现在两个根**的目录约定。
> 本文只列事实与建议，**未改 teststudio.md** —— 等你审核完再落笔。
>
> 依据：① 两个目录的实际内容；② 源码里所有写进数据根的一级条目（`DataRoot.Resolve()` /
> `AppDataRoot` / `StudioRoot` 拼出来的名字，共 46 个）；③ `DataRootMigration` 白名单。

## 0. 先澄清「迁移后缺失」的 7 项

| 老目录有、新根没有 | 它们是什么 | 该在哪 |
|---|---|---|
| `DefaultSkills/` | 内置技能（只读发行库） | **InstallRoot**：`<exe>\TestStudio\DefaultSkills` |
| `DefaultAgents/` | 内置子 Agent 定义 | InstallRoot |
| `DefaultCase/` | 内置默认用例（55 条网关用例） | InstallRoot |
| `DefaultTemplates/` | 内置 Word/用例模板（播种到工作区） | InstallRoot |
| `AGENTS.md` / `SOP.md` | 应用级提示词（Agent 装配时读） | InstallRoot |
| `eval/` | 评测用例（`eval/cases/*.json`） | InstallRoot（随产品）+ **数据根也支持用户自备** |

**结论：这 7 项不是丢数据，是"程序资产不跟着数据走"**。数据根迁移只搬用户数据
（`DataRootMigration` 的白名单），程序资产留在 exe 旁边，重装/升级时跟着换新。

> 老目录 `…\bin\Debug\net10.0-windows10.0.19041.0\TestStudio` 就是 **InstallRoot**，
> 它现在仍然在、仍然有效。两个根：
>
> - **InstallRoot（程序资产，只读）** = `<exe>\TestStudio`
> - **用户数据根（可写）** = `%USERPROFILE%\TestStudio`（`--data-root` / `TESTSTUDIO_DATA_ROOT` / `portable.txt` 可改）

## 1. 你点名的五个文件夹

| 目录 | 是什么 | 谁写 | 能删吗 |
|---|---|---|---|
| `monitor/` | **主机监控历史**。`monitor/history/<主机id>/yyyyMMdd.jsonl`，15s 采样一行、按天分文件、保留 7 天（启动清一次）。存 CPU/内存/磁盘曲线，删了只丢"过去 24 小时"的趋势 | `Tools/Services/MonitorHistoryStore.cs` | 可删（趋势清零） |
| `perf/` | **性能测试的判据与评分**。`perf/baseline/<产品>_<版本>_<网络档>.json` 是回归基线（下次跑完自动比回归）；`perf/lighthouse/<时间戳>.json` 是 Lighthouse 评分原始结果 | `Core/Services/PerfBaselineStore.cs`、`Agent/Services/LighthouseExporter.cs` | baseline 可删（等于重建基线）；lighthouse 可删 |
| `Recordings/` | **Playwright codegen 录制的原始脚本**（`codegen_yyyyMMdd_HHmmss.cs`）。用于"录制→改→存成测试脚本"的留档复查，不是执行链的一环 | `Agent/Services/PlaywrightCodegenService.cs` | 可删（留档） |
| `PackageCache/` | **部署包下载缓存**（安装包/依赖包，按主机下载后缓存，避免重复拉）。当前为空 | `DeployModule/ViewModels/DeployViewModel.cs` | 可删（会重下） |
| `agent-screenshots/`（原 `screenshots/`，2026-12-02 改名） | **Agent 失败取证与流程截图**（`fail_<工具>_<时间>.png`、流程自动化截图）。⚠ 与版本目录里的 `Screenshots/`（用例执行截图）**不是同一个东西** | `PlaywrightTools`、`FlowBrowserAutomation` | 可删 |

## 2. 清单 A：根目录 —— 按你的规则**只放 json / db**

| 名称 | 类型 | 功能 | 代码 | 新根现状 |
|---|---|---|---|---|
| `config.json` | json | 主配置：模型/API Key、工作区、部署、SoS、企微、A2A、全局变量 | `StorageService` | ✅ |
| `Toolconfig.json` | json | 工具开关、技能/MCP 开关、审批模式 | `StorageService` | ✅ |
| `Treeconfig.json` | json | 资源树展开状态（纯 UI） | `ExplorerPanelViewModel` | ✅ |
| `Activityconfig.json` | json | 首页活动流 | `StorageService` | ✅ |
| `Promoptconfig.json` | json | 提示词配置（拼写就是 Promopt，历史遗留） | `StorageService` | ➖ 未生成 |
| `settings.json` | json | 应用设置 | `StorageService` | ➖ 未生成 |
| `mcp_state.json` | json | MCP 运行态开关 | `McpService` | ✅ |
| `agent-hooks.json` | json | Agent Hook 规则 | `AgentHookEngine` | ➖ 未生成 |
| `agent-console-session.json` | json | 控制台当前会话 | `AgentConsoleViewModel` | ✅ |
| `agent-console-sessions.json` | json | 控制台会话索引 | 同上 | ➖ 未生成 |
| `automation-preferences.json` | json | 自动化脚本偏好（语言/框架/缺陷系统） | `StorageService` | ✅ |
| `autotest-memory.json` | json | 单测生成记忆 | `StorageService` | ✅ |
| `scheduled_tasks.json` | json | 定时任务 | `Scheduler` | ➖ 未生成 |
| `session_state.json` | json | 聊天会话状态（草稿/滚动锚点） | `ChatPanelViewModel` | ➖ 未生成 |
| `quick_phrases.json` | json | 聊天快捷短语 | `ChatPanelViewModel` | ➖ 未生成 |
| `userinfo-memory.json` | json | 用户长期记忆（丢了 Agent 忘用户） | `UserInfoMemory` | ➖ 未生成 |
| `subagent-tasks.json` | json | 子 Agent 任务快照 | `SubAgentHost` | ✅ |
| `ssh-known-hosts.json` | json | SSH 主机指纹 | `SshKnownHostsStore` | ✅ |
| `rag-index.json` | json | RAG 索引元数据（路径→向量） | `RagIndexer` | ✅ |
| `data-root-migration.json` | json | **一次性**迁移报告（谁迁了什么/失败项） | `DataRootMigration` | ✅ |
| `teststudio.md` | md | 本文档（人工维护，非程序写） | — | ✅ |
| `chat_history.db` | db | 聊天消息 + AI 记忆 + 向量历史（SQLite） | `VectorChatHistoryProvider` | ✅ |
| `rag.db` | db | RAG 向量库（SQLite） | `RagIndexer` | ✅ |
| `quota.db` | db | 用量配额（AgentHost 记账） | `AgentHost/Program.cs` | ✅ |
| `a2a_tasks.db` | db | A2A 任务表 | `SqliteA2ATaskStore` | ✅ |

> ⚠ 根目录现在还有 3 个**不该在根**的日志：`electrical_diag.log`、`plc_comm_diag.log`
> （见 §4 冲突 2）。

## 3. 清单 B：`logs/` —— 所有日志与"运行痕迹"

| 子项 | 功能 | 代码 |
|---|---|---|
| `TestStudio.log` | 应用主日志（10MB 归档到 `archive/yyyyMMdd/`，保留 7 天） | `AppLogFiles` / `LogService` |
| `archive/` | 主日志归档（按天） | `AppLogFiles` |
| `teststudio-crash.log` | 崩溃日志 | `CrashReporter` |
| `teststudio-agent-debug.log` / `teststudio-gen-timing.log` | Agent 调试 / 生成耗时 | `AgentMiddlewares`、生成链 |
| `agent-host-*.log` | AgentHost 独立宿主日志（按天） | `AgentHost` |
| `data-root-migration.log` | 数据根迁移过程日志 | `DataRootMigration` |
| `browser-engine.txt` | 执行引擎配置（`engine=` / `moliPath=`） | `BrowserEngineManager` |
| `ToolCallLogs/yyyyMMdd.log` | 每次工具调用的参数/结果摘要 | `AgentMiddlewares` |
| `TokenUsage/yyyyMMdd.log` | 每轮 token 用量 | `AgentMiddlewares` |
| `ContextBudget/yyyyMMdd.log` | 历史预算观测 + `ROTATE` 轮换行（自动调参依据） | `ContextBudgetMeter` |
| `Stuck/yyyyMMdd.log` | 卡住检测样本 | `StuckDetector` |
| `sessions/<会话>.jsonl` | 会话事件（turn/tool/end，供回退与对账） | `AgentSessionLog` |
| `sessions/<会话>.messages.jsonl` | 会话正文（每轮问答原文，数 MB 级） | `VectorChatHistoryProvider` |
| `notes/` | 窗口轮换转存出去的上下文笔记（按会话分目录） | `ContextNoteStore` |
| `effects/` | 工具副作用账（intent/outcome 两条流水，7 天） | `ToolEffectStore` |
| `deadletters/` | 死信（重试耗尽/无法销账） | `DeadLetterStore` |
| `toolerrors/` | 工具错误码统计 | `ToolErrorLog` |
| `toolout/` | 工具结果裁剪前的原文（排障用） | `ToolResultPruner` |
| `goals/` | 目标与轮次预算 | `AgentGoalStore` |
| `plans/` | 计划模式的计划记录 | `PlanTools` |
| `subagents/<任务id>/` | 子 Agent 任务轨迹 | `SubAgentHost` |
| `notices/` | 通知收件箱 | `AgentNoticeInbox` |
| `electrical_diag.log` / `plc_comm_diag.log` | 电气 / PLC 专项诊断（**已在 logs 下**） | 电气模块 |

## 4. 清单 C：`Tools/` —— 所有外部 exe

| 文件 | 功能 | 谁找它 |
|---|---|---|
| `moli.exe` | 外部无头浏览器引擎（CDP 9222，无人值守执行） | `BrowserEngineManager`（三基点：`<exe>` / `<exe>\TestStudio` / 数据根） |
| `OpenCADStudio.exe` | DWG 导出引擎（`--export in.dxf out.dwg`） | `ElectricalCadExportService`（同样三处 + 向上逐级探） |
| `soscmd.exe`（现在在 `SosCaches/`） | SoS 命令执行器 | `SosDbService` |
| `pandoc/pandoc.exe`（代码支持） | Word 导出转换 | `PandocService` |

## 5. 清单 D：应用通用数据（不是日志、不是 json/db）

| 名称 | 功能 | 代码 |
|---|---|---|
| `Workspaces/` | **产品相关业务数据**（工作区/产品/版本/模板/用例/报告），见清单 E | `StorageService` |
| `skills/` | **个人级技能根**（2026-12-07）：个人技能包 / 顶层 md / `mcp add --scope user` 装的 MCP 服务器 json，跨工作区生效 | `StorageService`、`McpCli` |
| `Sessions/` | 会话索引 `sessions_index.json` + `history_<id>.json`（界面历史） | `SessionStore` |
| `ChatMemory/<会话>/memory.md` | 会话工作记忆（每轮问答摘要） | `WorkingMemoryService` |
| `ChatAttachments/` | 剪贴板贴图（发送前暂存） | `ClipboardImagePaste` |
| `PastedImages/` | 聊天粘贴图片（发出后留档） | `ChatPanelViewModel` |
| `screenshots/` | Agent 失败取证 / 流程截图 | 见 §1 |
| `Recordings/` | codegen 原始脚本 | 见 §1 |
| `monitor/`、`perf/`、`PackageCache/` | 见 §1 | |
| `KnowledgeBase/`（原 `Docs/`，2026-12-02 改名） | **RAG 知识库源文档**（docx/pdf，索引进 `rag.db`）。⚠ 名字像"文档产物"，其实是知识库 | `KnowledgeBaseService`、`RagIndexer` |
| `SosCaches/` | 每产品 SoS 协议库 `<产品>.db` + `soscmd.exe` | `SosDbService` |
| `Components/` | 电气符号库 `library.json` / `library.manifest.json` | `ElectricalCatalog` |
| `Diagrams/` | 电气图导出 `diagram_*.json` / `wirelist_*.csv` | `ElectricalDesignViewModel` |
| `ElectricalProjects/` | 电气工程 `.elecproj` + `_templates/` + `_backup_*` | 电气模块 |
| `story_analysis/` | 需求分析缓存 `story_analysis_cache.json` | `StorageService.StoryAnalysisDir` |
| `Downloads/` | 浏览器下载导出（Playwright `exportFilePath`） | `PlaywrightTools` |
| `dwg2dxf/` | CAD 转换临时目录 | 电气模块 |
| `pending-queue/` | 待发送消息队列（按会话） | `PendingQueueStore` |
| `workflow-checkpoints/` | 生成工作流断点 | `GenerationWorkflow` |
| `SecurityReports/` | 安全测试报告导出 | 安全模块 |
| `eval/cases/` | **用户自备**评测用例（控制台 `/eval` 读它） | `EvalCasePaths` |
| `WebView2_Default_Data/` | 主界面 WebView2 profile（Cookie/缓存） | `WebView2EnvironmentProvider` |
| `WebView2_Editor_Data/` | 编辑器 profile | 同上 |
| `WebView2_Playwright_Data/` | Playwright 驱动 profile（登录态） | 同上 |

## 6. 清单 E：`Workspaces/` —— 产品相关（你已熟悉，仅列结构）

```
Workspaces/<工作区>/
├─ .git/ .gitignore          工作区自己的版本管理（业务资产，不是源码库）
├─ last-run.json             最近一次执行摘要
├─ McpServer/                工作区私有 MCP Server
├─ Templates/                工作区级模板（技能/提示词/方案/用例/报告/Word）
└─ <产品>/<版本>/            版本级业务数据（按 FolderCategory）
   PRDocuments DSDocuments TestPlans TestCases RunnedTestCases Bugs TestReports
   Api/{Http,Mqtt,Websocket} Scenarios FlowGraph MindMaps TestScripts ElectricalDesign
   Screenshots Logs Temp Tasks(不建)
```

> `Tasks` 不建目录：任务账在数据根 `logs/tasks`，资源树里是独立根节点（2026-12-02 的决定）。

## 7. 需要你裁决的 8 处不一致

| # | 现象 | 裁决 / 处理 |
|---|---|---|
| 1 | 根级 `ToolCallLogs/`（7 月的老文件）与 `logs/ToolCallLogs/`（真正在写）**重复** | ✅ **已执行**：老日志并入 `logs/ToolCallLogs/`（同名不覆盖），根级目录收掉；启动时 `DataRootMigration.NormalizeLayout` 也会自动做（其他机器/以后复现都能自愈） |
| 2 | 根级 `electrical_diag.log` / `plc_comm_diag.log` 与 `logs/` 下同名文件**各一份** | ✅ **已删**（用户裁决"直接删"）：根级两份是 10/28、10/31 的旧版，`logs/` 下是 11/14、11/20 的新版；删除前备份到 `%TEMP%\ts-data-rename-backup-20261202\root-legacy-logs` |
| 3 | `screenshots`（实际小写）vs 代码里 `Screenshots`（大写），且与版本级 `Screenshots/` 同名不同义 | ✅ **已改名** `agent-screenshots`：代码走 `DataRoot.AgentScreenshots`，磁盘已搬，启动归一兜底 |
| 4 | `Docs/` 名字像文档产物，实际是 RAG 知识库 | ✅ **已改名** `KnowledgeBase`：`KnowledgeBaseService` / `RagIndexer` 都改走 `DataRoot.KnowledgeBase` |
| 5 | `perf/` 混了"判据"（baseline）与"报告"（lighthouse） | 保留，`teststudio.md` 里已分开说明 |
| 6 | `story_analysis/` 是个目录里放一个 json，名字与内容不符 | 保留，`teststudio.md` 写明 |
| 7 | `eval/` 只在 InstallRoot；用户自备应放数据根（代码已支持，目录不存在） | `teststudio.md` 已写两处与优先级（数据根 > 发行库） |
| 8 | `data-root-migration.json` 是一次性报告，却常驻根目录 | 保留（排障用），`teststudio.md` 标注"可归档" |

> 改名的实现口径（三条一起动，缺一条就会出现"数据看起来没了"）：
> ① `DataRoot.RenamedEntries` 是唯一改名表；② 读写点走 `DataRoot.AgentScreenshots` /
> `DataRoot.KnowledgeBase`；③ 启动时 `DataRootMigration.NormalizeLayout` 把老目录搬过去
> （两个都在时不动，只记一条"需人工合并"）。迁移白名单同时保留新旧名字。


## 8. 修订后的 `teststudio.md` 结构（草案，待你审核后写）

1. 两个根：InstallRoot（程序资产，只读）vs 用户数据根（可写），以及解析优先级
2. 根目录规则：**只放 json / db**（清单 A）
3. `logs/`：所有日志与运行痕迹（清单 B）
4. `Tools/`：所有外部 exe + 三个查找基点（清单 C）
5. 应用通用数据（清单 D）—— 每个目录一段：是什么、谁写、能不能删
6. `Workspaces/`：产品相关（清单 E）
7. 清理与备份：可删 / 不可删 / 迁移注意（旧文档第 9 节，改成"两个根分别怎么办"）
8. 五个高频疑问（monitor / perf / Recordings / PackageCache / screenshots）做成 FAQ
