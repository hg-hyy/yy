# QA Agent 工作流 × ICM 方案：落地可行性复核

> 复核对象：`docs/QA-Agent-ICM-落地开发方案.md`（v1.0 · 2026-12-08）
> 复核方式：把方案里每一条"agent 要做什么 / 脚本跑在哪 / 证据落在哪"逐条对照**本仓现有实现**（agent 工具层、分类目录、工作流引擎、任务账、CI）。
> 结论口径：**能不能按方案原样落地**；不能，则给出最小改动。

---

## 0. 结论

**方法论成立，工程形态要改三处才能落地。**

方案对 ICM 的判断（"文件夹即架构"、只做设计侧、执行交给 CI）是对的，Phase 0 先修检查器的排序也是对的。
但它假设了两件本产品**当前不成立**的事：

1. **自由文件夹树** —— agent 能往任意路径写 `cycles/CYCLE-001/01_requirements/requirements/REQ-014.md`。
   实际：文件工具是**分类目录绑定**的（`FolderCategory` 枚举），且 `CreateFile` **不创建父目录**，深层路径直接写失败。
2. **脚本即门禁** —— `python _tools\validate.py cycles\CYCLE-001` 由 agent 随时执行。
   实际：`RunPythonSandbox` / `RunShellCommand` 都是**需审批工具**，定时任务在装配期就被剔除 ⇒ **无人值守跑不了**；且终端机器不保证有 Python。

外加一处**架构重复**风险：产品的 7 个分类目录与方案的 7 个阶段 1:1，再建一套 `cycles/01..07` 会制造第二个事实源（方案 §1.4 原则 1 自己禁止的事）。

| 阶段 | 原样落地 | 判定 |
|---|---|---|
| **Phase 0** 工具可信化 | 可以 | ✅ 与产品耦合最低；唯一要改的是把作业挂进 `ci.ps1` 而不是新建 workflow |
| **Phase 1** 设计侧 MVP | **需改** | ⚠ 目录形态要映射到分类目录（或新增一个 `QaWorkspace` 分类），否则深层写入失败 |
| **Phase 2** 执行/缺陷/报告闭环 | **需改** | ⚠ 一半能力产品已有（JUnit / run 账 / 报告导出），应复用而非重写；`05_execution` 与 `RunnedTestCases` 需定一个家 |
| **Phase 3** 可复制与治理 | 部分 | ⚠ `map/`、`status.md` 可行；"非作者独立完成"取决于门禁是否产品内工具化 |

---

## 1. 五处硬冲突（有代码证据）

### C1. 文件工具是"分类目录绑定"，且 `CreateFile` 不建父目录 —— 深层树写不进去

- `BuiltinTools.CreateFile(path, category, content, append)`（`src/Agent/Tools/BuiltinTools.cs:2710`）→ `ExecuteFileToolAsync`（`:3200`）：
  - `path` 含 `/` 时**第一段被当成分类名**（`:3210`），其余整段当文件名：`TestCases/cycles/CYCLE-001/x.md` → `cat=TestCases`、`fileName=cycles/CYCLE-001/x.md`；
  - 落盘 `Path.Combine(folder, fileName)`（`:3224`）后直接 `File.WriteAllTextAsync`（`:3269`）—— **中间没有 `Directory.CreateDirectory`**。
- 对照：`WriteJsonFile` **有**建目录（`:1909` `Directory.CreateDirectory(Path.GetDirectoryName(full)!)`）。这是"两条写路径行为不一致"，不是设计意图。
- 影响：方案 §4.1 的 `cycles/<id>/01_requirements/requirements/REQ-014.md`、`records/cases/TC-102.md`、`_tools/*.py` 这类**多级路径，agent 用 `CreateFile` 一律失败**。绕过只能 `RunShellCommand("mkdir …")`（每条都要审批），或让门禁脚本自己建目录。
- 最小改动：`create_file` 落盘前补一行 `Directory.CreateDirectory(Path.GetDirectoryName(filePath)!)`（`SandboxGuard.CheckWrite` 已在前面守住越界）。

### C2. 门禁脚本依赖 Python，而产品运行时不保证有 Python

- 方案核心是 8 个 Python 脚本（`validate` / `coverage_gate` / `check_run` / `bug_gate` / `report_audit` + 3 个 vendor）。
- 产品侧执行 Python 只有 `RunPythonSandbox`（`BuiltinTools.cs:2379`），要求机器上有 python；沙箱策略 read-only 时直接拒绝（`:2395`）。
- 本仓自己的门禁是 **bash**（`src/ChatModule/tools/verify-all.sh`，30 套契约）+ PowerShell（`ci.ps1`），CI runner 两者都有，但**终端用户机器**不保证。
- 影响：门禁做成 Python，就变成"每个 QA 操作者都要装 Python 才能跑周期"，与 Phase 3 的"非作者独立完成"直接冲突。
- 建议（二选一，推荐前者）：
  - **门禁做成产品内 C# 工具**（`ValidateQaCycle` / `CoverageGate` / `CheckRun` / `BugGate` / `ReportAudit`），挂 `AgentFactoryTools`，审批档 `Explicit`。好处：无外部运行时依赖、可单测、能进 `-strict`、可复用产品已有的 JUnit 解析（见 §2.4）。
  - 保留 Python 但**由产品托管解释器**，并写进部署清单。

### C3. 无人值守跑不了（审批工具在定时任务装配期被剔除）

- `TaskSchedulerService.ExecuteToolInternal` → `CreateChatAgent(..., excludeApprovalRequiredTools: true)`；`AgentFactory.cs:1457-1469` 装配期剔除**全部** `ApprovalRequiredAIFunction`（`CreateFile`/`EditFile`/`WriteJsonFile`/`RunShellCommand`/`RunScript`/`RunPythonSandbox`…）。
- 影响："Agent Operator 驱动 agent 跑各阶段"只能**人机协作**（有人在场点审批），**不能做成每天定时自动跑一个周期**。与方案 §11.1 的评审节奏相容，但要写明：**不承诺定时全自动**。
- 若要无人值守：需要"QA 周期工作区"单独开一条**受限写入通道**（只允许写 `QaWorkspace`、不允许 shell），而不是把审批关掉。属产品级决策，不建议在 Phase 1 做。

### C4. 工作流引擎不是阶段编排，承载不了 `01..07` 状态机

- 现有工作流是**单任务 + 校验器 + 断点续跑**：`WorkflowCheckpointEntry`（`src/Agent/Workflow/WorkflowCheckpointJournal.cs:17`）字段为 `TaskType / Prompt / RequirementBrief / AuditFocus / RequireHumanApproval / PassScore / MaxAttempts / HadValidator / Status`；runner 是 `GenerationWorkflowRunner`（`src/Agent/Workflow/GenerationWorkflow.cs`，698 行）。
- 它回答"这次生成跑到第几次、上次评分多少、能否续跑"，**不表达"阶段图 + 阶段间产物依赖 + 门禁通过才放行"**。
- 结论：7 阶段**不能**映射成产品工作流节点；正确形态是"**阶段契约（skill/AGENTS.md）+ 门禁（工具）+ 人在环**"，工作流引擎只在"某阶段内部要多次重试"时用。方案 §6 的契约设计不需要工作流支持，但也不能声称"接入了工作流引擎"。

### C5. 两套事实源风险：分类目录 vs `cycles/01..07`

产品每个版本下**已有**七个分类目录，与方案七阶段一一对应（`src/Core/Enums/TestEnums.cs:185-215`）：

| 方案阶段 | 产品分类目录 |
|---|---|
| `01_requirements` | `PRDocuments`（需求文档） |
| `02_design_analysis` | `DSDocuments`（设计文档） |
| `03_test_plan` | `TestPlans`（测试方案） |
| `04_test_cases` | `TestCases`（测试用例） |
| `05_execution` | `RunnedTestCases`（执行历史） |
| `06_bug_triage` | `Bugs`（bug） |
| `07_report` | `TestReports`（测试报告） |

这七类已接在**资源树 UI、编辑器、搜索、报告导出、FileHistory** 上。再建 `cycles/CYCLE-001/01..07`，用户会看到两套同义目录，"哪套是真的"没人说得清。

两种自洽走法（推荐 B）：
- **A. 纯映射**：阶段 = 分类目录，`check.md` 与产物同目录；`records/cases`→`TestCases`、`records/bugs`→`Bugs`、`records/runs`→`RunnedTestCases` + `TaskStateStore`。零新增，但丢掉 ICM 的编号语义与"一次周期一套产物"的边界。
- **B. 一个 `QaWorkspace` 分类承载整棵树**（`cycles/`、`records/`、`_shared/`、`_templates/`、`_tools/` 全在它下面），阶段产物链接指向既有分类目录里的正式产物。方案目录树原样可用、与产品产物不打架；代价是新增一个 `FolderCategory`（见 §3）。

---

## 2. 可直接复用的资产（能省掉 Phase 1/2 一半工作量）

### 2.1 分类目录 = 现成的阶段目录
见 §1 C5 表。`GetFolder` 按需建目录，资源树/编辑器/搜索都认。

### 2.2 任务账 = 现成的 `RUN-*` / 步骤 / 产物
`src/Core/Services/TaskStateStore.cs`：`TaskRecord{Id,Title,Kind,SessionId,Status,Steps[],Owner,Version,ObservedStamp}`，`TaskStep{Id,Title,Status,Attempts,StartedAt/EndedAt,ErrorCode,Error,Artifacts[],Note}`，`MaxSteps=50`、`MaxArtifactsPerStep=20`、`RetentionDays=30`、`VersionStamp` 跨进程互斥写。
→ 方案 §5.2 的 `RUN-*`（commit/environment/mode/total/passed/failed/skipped/evidence）几乎就是它的超集，建议**扩字段而不是另建 records/runs**；`check_run` 的"对账"落在 `TaskStep.Artifacts` + `Status`。

### 2.3 FileHistory = 现成的证据留底
`Core/Helpers/FileHistory.cs`：写前留底 + 会话级回退 + 20MB 上限。§9.1 的"证据可追溯"可直接借它。

### 2.4 JUnit 解析已存在
`src/TestModule/Execution/TestRunLedger.cs`、`src/Core/Reporting/TestReportExporter.cs`、`src/TestModule/tools/run-sut-suite/Program.cs`。
→ `ingest_run.py` / `check_run.py` 的"解析 JUnit + 对账"**已有 C# 实现**，别用 Python 重写（重写必然与产品口径分叉）。

### 2.5 CI 已有骨架
`.github/workflows/ci.yml`（windows-latest）→ `ci.ps1`：build → `Tests/StudioTest`（xUnit，`Test.exe` 可直接跑）→ `verify-all.sh`（30 套契约，需 Git Bash）。
→ §7.5 的 `qa-icm-tools` 应作为**一个步骤挂进 `ci.ps1`**，不要新建 workflow。

### 2.6 阶段契约的天然载体
- L0/L1 指令：`Core/Services/WorkspaceAgentsTemplate.cs` 生成工作区 `AGENTS.md`，agent 装配时必读。
- 阶段契约：`Templates/SkillTemplates`（工作区）→ `<数据根>/skills`（用户）→ `DefaultSkills`（发行）三棵根，先到先得；`CONTEXT.md` 的 Inputs/Process/Outputs/Check 四段正好写成 SKILL.md。
→ `_shared/*.md`（quality-gates / test-strategy / severity）放 skill 或由 `AGENTS.md` 引用，比自建 `_shared/` 更容易被 agent 读到。

### 2.7 写入边界已守好
`Sandbox.SandboxGuard.CheckWrite` 在 `CreateFile` / `EditFile` / `WriteJsonFile` 前拦路径穿越（`BuiltinTools.cs:3232`、`:2860`、`:1907`）。"证据目录只写不读外部"这类约束可直接依赖它。

---

## 3. 按 B 方案落地：改动清单（按依赖顺序）

1. **`CreateFile` 补建父目录**（1 行，与 `WriteJsonFile` 对齐）
   `BuiltinTools.cs:3269` 前加 `Directory.CreateDirectory(Path.GetDirectoryName(filePath)!);`
   判据：`TestCases/cycles/CYCLE-001/01/x.md` 能创建；`../..` 越界仍被 `SandboxGuard` 拒绝。
2. **新增 `FolderCategory.QaWorkspace`** —— 三处同动：
   - `src/Core/Enums/TestEnums.cs`（枚举加值）
   - `BuiltinTools.AllCategoryNames`（`BuiltinTools.cs:54`）
   - `StorageService.InitializeProductStructure`（建目录）
   - `ExplorerPanelViewModel.versionCats`（`src/EditorModule/ViewModels/ExplorerPanelViewModel.cs:820`）
   参照 `Tasks` 先例（`:852` 注释）：不需要每版本建空目录的类别不进 `versionCats`。
   配套测试：`DataRoot` 白名单漂移（`KnownUserDataEntries` 扫 `src/**/*.cs`）、分类目录三处一致性。
3. **门禁工具化**（5 个脚本 → C# 工具，或先做 `Validate` + `CoverageGate`）
   落点：`AgentFactoryTools` 注册 + `ToolRoutingCatalog` 归 `RouteFileWrite`/新路由 + `IntentLexicon` 补词；审批档 `Explicit`；失败返回**可读理由**（给模型改，而不是只给 exit code）。
4. **阶段契约写成 skill**
   `DefaultSkills/qa-cycle-0x-*/SKILL.md`：Inputs/Process/Outputs/Check 四段 + "Do NOT load" 段；`AGENTS.md` 加一段"本工作区跑 QA 周期，入口见 skill"。
5. **run 记录扩字段而非新建目录**
   `TaskStateStore.TaskRecord` 加 `Commit / Environment / Mode / Totals`（或 `Note` 里的 JSON 段），`TaskStep.Artifacts` 存 JUnit 路径。
6. **CI 挂步骤**
   `ci.ps1` 增 `-QaGates`：跑工具自测 + 对试点周期跑 `validate`/`coverage_gate`。

---

## 4. Phase 逐条复核

### Phase 0（工具可信化）—— 可以原样做，两处调整
- ✅ 修 `quotes.py` Unicode、`links.py` 表格 Inputs、`_tests` 负控制、`PATCHES.md`：与产品无耦合。
- ⚠ `_tests` 用 `unittest` 可以，但要挂进 `ci.ps1`（windows-latest 已预装 Python），不要新建 workflow。
- ⚠ `python -I` 的 `sys.path` 坑（§7.3(3)）成立；若走 §3.3 的"门禁工具化"，这条自动消失。

### Phase 1（设计侧 MVP）—— 需改目录形态
- ✅ 4 段契约、`check.md`、`validate`/`coverage_gate` 的设计成立。
- ⚠ `cycles/CYCLE-001/01..04` 深层写入需要 §3.1 的补丁（否则 agent 只能靠 `mkdir`）。
- ⚠ `records/cases/` 与 `TestCases` 重复：必须二选一（推荐 `TestCases` 为事实源）。
- ⚠ 冷启动 walk test（≤2 次读取）改成"`AGENTS.md` → skill → 分类目录"三段，指标可保留。

### Phase 2（执行/缺陷/报告闭环）—— 需复用而非重写
- ✅ "05 只摄入不重跑"与产品定位一致（`RunnedTestCases` 就是执行历史）。
- ⚠ `ingest_run.py` / `check_run.py`：JUnit 解析已在 `TestRunLedger` / `TestReportExporter`，**应做成工具复用**。
- ⚠ `bug_gate`：`Bugs` 分类已有文件与 UI，可在工具里读其 frontmatter 实现。
- ❌ "CI 作业 `test-execution` 跑真实测试"：`ci.ps1` 跑的是**产品自身**的 3,500+ 单测；方案要跑的是**被测系统（SUT）**的测试，那是 `run-sut-suite` 工具的职责。改成"用 `run-sut-suite` 产出 JUnit → 落 `RunnedTestCases`"。

### Phase 3（可复制与治理）—— 部分可行
- ✅ `map/`（System map）、`status.md` 生成、季度审计清单：纯文档/脚本。
- ⚠ "2 个周期由非作者独立完成、0 次作者介入"取决于门禁是否工具化（§3.3）；仍是 Python 就会退化成"每个操作者都要配 Python"。
- ⚠ "向上游提 PR"与产品无关，保留。

---

## 5. 待确认问题（需要拍板）

1. **目录形态**：A（阶段=既有分类目录，零新增）还是 B（新增 `QaWorkspace` 承载整棵树）？倾向 **B** —— 方案的价值就在"文件夹即架构"，映射到分类目录会把编号/层级语义丢掉。
2. **门禁实现语言**：C# 工具（无依赖、可进 `-strict`、复用 JUnit 解析）还是 Python（改动小、与上游 vendor 一致）？倾向 **C#**，Python 只留 vendor 的三个检查器。
3. **`records/cases` 与 `TestCases` 谁是事实源**：必须定一个，否则 Phase 1 的 `coverage_gate` 会算错覆盖率。
4. **是否要求无人值守**：若要，需要产品级"受限写入通道"（只允许写 QA 工作区、无 shell），不在 Phase 1 范围；若不要，方案里"Agent Operator 驱动"的措辞要写明**人在环**。

---

## 6. 一句话

**方案本身站得住（方法论、阶段划分、门禁优先都对），但按现在的形态原样落地会卡在"深层路径写不进去 + 门禁要 Python + 无人值守无写权限 + 工作流引擎不是阶段编排 + 与既有分类目录重复"这五处；补 1 行建目录、加 1 个分类、把门禁工具化，就能落地。**
