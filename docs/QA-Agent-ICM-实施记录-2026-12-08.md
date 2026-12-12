# QA-Agent-ICM 落地实施记录（第一批）

> 对应决策：B′ 目录形态 + 混合门禁 + `TestCases` 为用例事实源 + 无人值守（白名单 broker）。
> 时间：2026-12-08 18:42–19:25
> 范围：`CreateFile` 建父目录 → `QaWorkspace` 分类 → `TestCase.RequirementIds` + `CoverageGate` → `QaCycleApprovalBroker` + 无人值守 → vendor Python 挂 CI → 真跑一个周期 01–04。

---

## 1. 已完成（含验证）

| # | 改动 | 判据 | 测试 |
|---|---|---|---|
| 1 | `CreateFile` 写盘前建父目录（`EnsureParentDirectory`） | `category/子目录/文件` 能创建；`..` 仍被 `SandboxGuard` 拒 | `QaWorkspaceCategoryTests`（7 条，负向 1 红） |
| 2 | 新增 `FolderCategory.QaWorkspace = 29` | 枚举 / `AllCategoryNames`（自动派生）/ `InitializeProductStructure`（自动遍历）/ `FolderStepMapping` / 资源树 `versionCats` | 同上（4 条） |
| 3 | `TestCase.RequirementIds`（`Normalize()` 补空集合） | 老文件缺字段 → 空集合，不 NRE | `QaCoverageTests`（1 条） |
| 4 | `CoverageGate` 工具 + `QaCoverage` 纯逻辑 | 抽 `REQ-\d{3}`（frontmatter/标题/表格）、算覆盖、列未覆盖与悬空引用、**需求为 0 不算通过**、**P0 未建模显式标注** | `QaCoverageTests`（16 条，负向 1 红） |
| 5 | `QaCycleApprovalBroker` + `--qa-unattended` | 只放行写文件工具且目标在 `QaWorkspace`；解析 JSON 字段而非字符串包含；`..` 拒绝；工具面收窄为 8 个 | `QaCycleApprovalBrokerTests`（13 条） |
| 6 | `links.py` / `quotes.py` + 12 条 Python 测试挂 `ci.ps1` | 中文伪造引文必须 fail（原实现假绿）；表格 Inputs 必须检查；`-I` 下可运行 | `python -m unittest discover -s tests`（12 条） |
| 7 | 样例周期 `tests/fixtures/cycle-001`（01–04 + check.md） | `links`/`quotes` 全过；覆盖计算 100% | Python 3 条 + C# 2 条 |

**门禁**：全量 **3,549 / 0 failed**（10 skipped）；`build.bat -strict` **0 warning / 0 error**；`python -m unittest` **12/12**。

---

## 2. 真跑（`--cli --qa-unattended`）暴露并修掉的三个 bug

这一轮不是"看起来能跑"，而是**真起了一个 agent 去写文件**，于是撞出三个只有真跑才会暴露的问题：

### B1. `path` 里的第一段被无条件当成分类名 ⇒ 子目录永远写不进去
- 现象：`category=QaWorkspace, path="cycles/CYCLE-001/01_requirements/requirements.md"`
  → 报「无法解析目录分类 [cycles]」。
- 根因：`ExecuteFileToolAsync` / `ExecuteEditFileAsync` / `ExecuteReadFileAsync` 三处都写的是
  `if (path.Contains("/")) { catStr = parts[0]; ... }` —— 无条件拆第一段。
- 修法：抽 `SplitCategoryPath(category, path)`：**只有第一段是合法分类名**时才当分类，
  否则整段都是文件名（`TestCases/x.md` 旧写法保持兼容）。
- 测试：4 组 `[Theory]`（含"QaWorkspace + cycles/…"必须保留 category）。

### B2. 写盘**成功之后**的 UI 副作用把回执变成"失败"
- 现象：文件已经落盘，工具却返回 `UpstreamBroken / NullReferenceException`，
  于是模型以为没写进去，**改用 shell 重写一遍**（实测发生）。
- 根因：`create_file` 写完文件后同步刷新资源树/打开编辑器，用的是
  `_ea.GetEvent<...>()`、`_regionManager.RequestNavigate(...)`、`_appContext.CurrentView = ...`；
  CLI / 定时任务里这些静态注入点是 null。
- 修法：整段 UI 副作用 `try/catch` + 全部空安全，**UI 失败只记日志，不改变回执**。
- 判据：写盘结果不能被"锦上添花"的 UI 动作污染（这也是无人值守能用的前提）。

### B3. `read_file` 同一套解析 ⇒ 写进去读不回来
- 现象：`read_file(category=QaWorkspace, path=cycles/…)` 报同样的分类解析错误，
  模型因此认为"产品工具层不可达"。
- 修法：与 B1 共用 `SplitCategoryPath`。

---

## 3. 真跑结果

命令：

```bat
TestStudio.AgentHost.exe --cli --qa-unattended --cli-timeout 420 --prompt "…按顺序完成 CYCLE-001 的 01~04…"
```

产出（真实数据根，产品 `Test / 应用开发平台 V3.0`）：

- `PRDocuments/需求-登录.md`（REQ-001 / REQ-002，各带验收标准）
- `QaWorkspace/cycles/CYCLE-001/01_requirements/{requirements.md, check.md}`
- `…/02_design_analysis/{design-analysis.md, check.md}`
- `…/03_test_plan/{test-plan.md, check.md}`
- `…/04_test_cases/check.md`（10 条计划用例与需求的映射表）

`CoverageGate` 真实输出：

```
需求 2 条 ｜ 已覆盖 0（0.0%）｜ 未覆盖 2 ｜ 悬空引用 0
用例 7 条，其中关联了需求 0 条（⚠ 一条都没关联需求）
未覆盖：REQ-001、REQ-002
P0 覆盖：未建模（TestCase 无 priority 字段）
结论：未通过 —— 2 条需求没有用例
```

**这个"未通过"是对的**：工作区已有的 7 条用例没有填 `requirementIds`。
门禁第一次跑就抓到了真问题，而不是给个绿灯。

---

## 4. 第二批：`SetCaseRequirements`（2026-12-08 19:28–19:40）

**为什么必须做它**：覆盖率门禁唯一缺的就是"用例关联需求"的入口。让 agent 直接写
`TestCases/*.json` 会绕过 `StorageService` 的 ID 分配与校验（那正是项目刚清理掉的"第二真源"问题），
所以做一个**只改一个字段**的工具。

| 项 | 实现 |
|---|---|
| 工具 | `SetCaseRequirements(caseId, requirementIds)`；不传 `caseId` = **列出用例**（模型没有别的入口能拿到 Id） |
| 校验 | `QaCoverage.ParseRequirementIdList`：只认 `REQ-###`，非法 Id **报错而不是静默丢弃**（否则用户以为关联上了、覆盖率没涨） |
| 安全 | 写前 `FileHistory.Capture`；写后**回读校验**；关联了 PRDocuments 里不存在的需求会明确警告（覆盖率不会涨，还会判悬空） |
| 档位 | `ApprovalRequiredAIFunction`（改的是产品用例库）；`QaCycleApprovalBroker` 白名单放行（窄变更，理由写在代码里） |
| 路由 | `RouteFileWrite` + 关键词"关联需求 / requirementIds / 用例关联" |

**真跑结果**（`--cli --qa-unattended`，同一周期）：

```
需求 2 条 ｜ 已覆盖 1（50.0%）｜ 未覆盖 1 ｜ 悬空引用 0
用例 7 条，其中关联了需求 7 条
未覆盖：REQ-002
结论：未通过 —— 1 条需求没有用例
```

覆盖率 **0% → 50%**，链路打通（补 REQ-002 用例后到 **100%**，见 §5）。而且 agent 的行为是对的：它明确说明"7 条用例名称里
没有任何一条提到登录或锁定，所以按兜底规则全部挂 REQ-001，这是按规则而非按证据"——
**没有假装匹配**。REQ-002 仍为零覆盖，这是真实缺口（工作区没有锁定相关用例）。

---

## 5. 第三批：按 REQ-002 生成用例并收口（2026-12-08 19:45–19:55）

用 `testcase-generation` 技能的规则生成一条锁定场景用例，把 CYCLE-001 打到 100%。

| 项 | 内容 |
|---|---|
| 用例 | `TestCases/TC-LOCK-001.json`（`TC_LOCK_001`，15 步） |
| 覆盖 | 第 5 次失败后锁定 → 锁定期内正确密码仍被拒 → 断言锁定提示可见 |
| 关联 | `RequirementIds = ["REQ-002"]` |
| 净化 | 无 `RawData["元数据"]`；每步都有 `ToolName` + 合法 JSON `args`；`步骤描述/预期输出` 与 `SyncStepsToTestCaseList` 逐字一致（CRLF）；`ExpectedResult` 全部是**可判定**文案（不是占位"步骤执行成功"） |
| 诚实标注 | `Description` 写明"设计阶段用例、未在 SUT 上执行验证"；并标注与铁律「登录收归框架」的冲突（锁定场景必须操作用户凭据，执行前需确认 `EnsureLoginAsync` 不短路）；**30 分钟自动解锁未覆盖**（需等时或改系统时间，另立用例） |

**重跑门禁**：

```
需求 2 条 ｜ 已覆盖 2（100.0%）｜ 未覆盖 0 ｜ 悬空引用 0
用例 8 条，其中关联了需求 8 条
结论：通过（每条需求都有用例，且无悬空引用）
```

### 顺手修掉的工具缺陷：`verify-case-sync` 对**产品自己的文件**全红

跑技能里的验证命令时发现：`verify-case-sync` 判「文件中存在该用例项」失败，
而**产品现有的每个用例文件都失败**（`DEF-12` 的 7 条全红）。

- 根因：`StorageService.SaveJson` 用的是默认 Newtonsoft 设置（**PascalCase**），
  而 harness 里查的是 `root["testCaseItemList"]`（**camelCase**）——
  它自己设的 `CamelCasePropertyNamesContractResolver` 只影响反序列化，不影响 `JObject.Parse` 的原始键名。
- 修法：两种键名都认（`root["testCaseItemList"] ?? root["TestCaseItemList"]`，item 的 `id ?? Id`，steps 同理）。
- 复验：新用例 **22 通过 / 0 失败**；`DEF-12` 从 7 红变 **0 红**。

---

## 6. Phase 2 起步：`CheckRun` 执行对账（2026-12-08 19:57–20:10）

**为什么先做对账**：报告最容易错的不是结论，而是**数字与证据对不上**（从 JUnit 手抄进报告）。
规则是"先对账，再写结论"——声明值（`run.md`）与证据值（`junit.xml`）逐项比，不一致就不许写"通过"。

| 项 | 实现 |
|---|---|
| 证据解析 | `QaRunReconcile.ParseJUnit`：认 `testsuites` / 单 `testsuite`；`failure`/`error` 都算失败；保留 `requirement` / `bug` 扩展属性（产品 `ExportJUnit` 会写） |
| 声明解析 | `ParseDeclared` 读 `run.md` frontmatter 的 total/passed/failed/skipped；**没写就是 null，不默认 0**（默认 0 会让对账假通过） |
| 对账规则 | 四项逐项比；另外要求声明值**自身自洽**（total = passed+failed+skipped）—— 否则"总数对上了、分项错"会溜过去；未声明 ⇒ 不通过 |
| 工具 | `CheckRun(runId)`：读 `QaWorkspace/records/runs/<RUN-ID>/{run.md,evidence/*.xml}`；也可直接传 junit.xml 绝对路径（此时必然"未声明"） |
| 措辞 | **"对账通过 ≠ 测试通过"**：有失败用例时结论行会追加"仍有 N 条失败需进 06_bug_triage" |

**真跑**（把样例运行记录放进真实工作区，再让 agent 调工具）：

```
### 执行对账（RUN-20261208-01）
证据：3 条 ｜ passed 2 ｜ failed 1 ｜ skipped 0
声明：total 3 ｜ passed 2 ｜ failed 1 ｜ skipped 0
失败 1 条：
  - [TC_LOCK_002] 锁定提示可见（REQ-002）（⚠ 无 Bug）：未出现锁定提示
结论：对账通过（声明值与证据逐项一致）——注意：仍有 1 条失败用例需进 06_bug_triage，对账通过不等于测试通过
```

**没有复用 `TestReportExporter` 的原因**：它是**写** JUnit 的（`ExportJUnit`），没有解析入口；
而这里要读 CI 产出的任意 JUnit（可能不是本产品生成的）。

> 第一次真跑还暴露了一个装配遗漏：`CheckRun` 没加进 `QaUnattendedTools`，agent 直接回
> "这个环境里没有 CheckRun 这个工具"，并且**拒绝用 shell 伪造输出**。补进白名单后才跑通 ——
> 这条值得记住：无人值守的工具面是**白名单**，新增工具必须同步。

---

## 7. Phase 2 收尾：`BugGate` / `IngestRun` / `ReportAudit`（2026-12-08 20:15–20:35）

三个门禁补齐，"执行 → 分诊 → 报告"这条链现在每个环节都有机器判据。

| 工具 | 判据 | 关键取舍 |
|---|---|---|
| `IngestRun(junitPath, commit, environment, mode, cycle)` | 从 CI 产物建 `records/runs/RUN-YYYYMMDD-NN`，复制 JUnit 到 `evidence/`，**声明值取自 JUnit 实际计数** | 拒绝建"空记录"（`Total==0` 直接报错）—— 那只会让报告看起来有证据 |
| `BugGate(runId)` | 每条失败必须有 `BUG-*` 或 `_meta/waivers.md` 的批准豁免；缺陷卡字段（severity/status 枚举、case/run 必填）也要合法 | 失败按**用例名**匹配缺陷卡的 `case`（JUnit 的 `name` 是 `DisplayName`，含 `[TC_xxx]` 前缀）；用例 Id 两种写法都认（`TC-102` 与 `TC_LOCK_001`）—— 只认连字符会让"明明写了豁免却判未分诊" |
| `ReportAudit(cycle)` | `source_runs`/`source_bugs` 必须存在；正文引用的 `RUN-*`/`BUG-*` 必须存在；报告声明的 total/passed/failed/skipped 必须等于 source_runs 合计；写"全部通过"但合计有失败 ⇒ 失败 | 只判"能不能复算"，不判"结论对不对"（那是人评审） |

**真跑（三次调用，全部通过）**：

```
IngestRun → 成功：RUN-20261208-02 ｜ total 3 / passed 2 / failed 1 / skipped 0
CheckRun(RUN-20261208-02) → 对账通过（声明值与证据逐项一致）——仍有 1 条失败需进 06_bug_triage
BugGate(RUN-20261208-02) → 通过（失败 1 条 ｜ 缺陷卡 1 张 ｜ 豁免 0 条）
ReportAudit(CYCLE-001) → 通过（引用都存在，数字可由 source_runs 复算）
```

**这一轮 agent 的表现值得记**：我在 prompt 里让它先 Ingest 再审计 `RUN-20261208-01`，
它照做后**主动指出**"IngestRun 实际分配的是 `-02`，你让我审计的是 `-01`，第 2/3 步审计的
可能不是刚灌入的那条运行"——没有把不一致糊过去。这正是这套门禁想要的协作方式。

**顺手改的措辞**：`CheckRun` 原来对没标 `bug` 属性的失败写"⚠ 无 Bug"，容易让人以为漏单；
改成"⚠ JUnit 未标 bug，以 BugGate 为准"——分诊的权威判据是 `BugGate`，不是 JUnit 的可选标注。

---

## 8. Phase 3 起步：周期骨架 + 状态汇总（2026-12-08 20:33–20:50）

| 工具 | 作用 | 关键取舍 |
|---|---|---|
| `InitQaCycle(cycle)` | 建 `cycles/<CYCLE-ID>/01..07`，每段带 `CONTEXT.md`（Inputs/Process/Outputs/Check 四段）与 `check.md`；补齐 `_shared/quality-gates.md`、`severity.md`、`_meta/waivers.md` | **已存在不覆盖**（否则会把人工写的检查记录抹掉）；`check.md` 初始 **todo** 不是 pass —— 空白周期一建出来就全绿＝把"没做"伪装成"做完" |
| `QaStatus(cycle)` | 生成 `QaWorkspace/status.md`：周期阶段完成度、运行合计、未关闭缺陷、需求覆盖率 | 数字全部**由磁盘复算**；只做静态汇总，不做实时看板（看板会诱导人盯数字而不是修失败） |

**真跑**：

```
InitQaCycle(CYCLE-002) → 新建 15 个文件（7×(CONTEXT+check) + 周期 CONTEXT）
QaStatus() →
| CYCLE-001 | 4/7 | 05_execution(missing)、06_bug_triage(missing)、07_report(missing) |
| CYCLE-002 | 0/7 | 01_requirements(todo)、…、07_report(todo) |
运行 共 2 条 ｜ 用例合计 6 ｜ 失败合计 2
缺陷 共 1 张 ｜ 未关闭 1 张（BUG-031，S2）
需求覆盖 2 条 ｜ 已覆盖 2（100.0%）
```

### 真跑又抓到一个解析 bug

第一版 `QaStatus` 把 `CYCLE-001` 显示成 **0/7**，而它的 01–04 明明是 `pass`。

- 根因：agent 把 `check.md` 写成一行 `pass | 检查人：QA 周期执行者 | 日期：2026-12-08`，
  而 `ReadCheckStatus` 拿**整行**去比 `"pass"` —— 不相等就判未通过；竖线还把 Markdown 表格撑坏。
- 修法：状态只取**第一个词**（按空格/`|`/`：`切分）；表格里的状态再做 `\|` 转义。
- 复验：`CYCLE-001` 正确显示 **4/7**；补了一条 `[InlineData("pass | 检查人：…", "pass")]` 钉住。

---

## 9. CYCLE-001 走完 05/06/07（2026-12-08 21:10–21:20）

用现有样例数据（两条运行 + BUG-031）把后三个阶段走了一遍，全部由 agent 在无人值守下完成：

| 阶段 | 产物 | check.md |
|---|---|---|
| `05_execution` | `execution-summary.md`：两条运行的 total/passed/failed/skipped + 失败用例表 + "对账结论以 CheckRun 输出为准" | pass（QA Engineer / 2026-12-08 / 证据 execution-summary.md + CheckRun） |
| `06_bug_triage` | `triage.md`：[TC_LOCK_002] → BUG-031（S2/confirmed），**写了归属依据**（两轮稳定复现、JUnit 未标 bug 所以需人工归属、断言的是 REQ-002 要求的提示、S2 不阻断主流程） | pass（QA Lead / triage.md + BUG-031） |
| `07_report` | `test-report.md`（已存在，未覆盖） | pass（QA Lead / test-report.md + ReportAudit） |

`QaStatus()` 从 **4/7 → 7/7**。

### 又抓到一个"漏报"漏洞（这次是判据不够，不是解析）

走完后 `ReportAudit` 报**通过**，但 `records/runs` 里有两条运行，报告只引用了 `RUN-20261208-01`。
数字自洽（3/2/1/0），可实际上**少报了一轮**。

- 根因：审计只查"引用的东西存在"，没查"同周期的运行有没有被漏掉"。
- 修法：`Audit` 增加 `runCycles` 参数 —— **同一 cycle 的运行必须出现在 `source_runs` 或正文里**，
  否则报"漏报一轮"（别的周期的运行不要求，避免把历史 run 也拉进来）。
- 修完复跑：`ReportAudit` 立刻从"通过"变成 **未通过 —— 同周期的运行 RUN-20261208-02 没有被报告引用**。
- 把报告补成 `source_runs: -01, -02`、数字改 6/4/2/0 后，再次审计 **通过**。

> 这一条比"解析 bug"重要：它说明门禁的**判据本身**也会漏。数字对得上 ≠ 没有漏报。

---

## 10. 收尾三件（2026-12-08 21:21–21:40）

### 10.1 清空 7 条用例的兜底 `REQ-001`

用 `SetCaseRequirements(caseId, "")` 逐条清空（改前都有 `FileHistory` 留底）。

结果：**覆盖率 100% → 50%**（`REQ-001` 变成未覆盖）。这是清理兜底关联的必然结果 ——
那 7 条是 IoT 平台用例，本来就没覆盖"手机号登录"。

⚠ **副作用**：`CYCLE-001/04_test_cases/check.md` 仍写着 `pass`，与现在的 50% 不符。
要么补一条覆盖 `REQ-001` 的登录用例，要么把该 `check.md` 改回 `todo` —— 需要拍板。

### 10.2 清掉工作区遗留

**没有硬删**，移到 `QaWorkspace/_trash/2026-12-08/`（可恢复）：

| 原位置 | 说明 |
|---|---|
| `cycles/CYCLE-001/01_requirements/probe.md` | 探针文件（8 字节） |
| `cycles/CYCLE-001/04_test_data/check.md` | 首轮 agent 猜出来的目录名（已废弃） |
| `ci-junit.xml`（仓库根） | 我复制进去的样例 JUnit |

确认不需要后直接删 `_trash/` 即可。

### 10.3 BUG-031 复跑：**没有复跑，也不该伪造**

`BUG-031`（锁定提示未出现）要"复跑"需要三件事同时成立：真实的 SUT、真实的修复、真实的执行。
现在**三件都不具备**（SUT 上没有这套登录/锁定实现，代码也没改）。

如果为了让报告好看，手写一份 `junit.xml` 说"这次通过了"，那正是这套门禁要防的事 ——
所以这一轮**不伪造复跑**，改为补上"不许空口关闭"的判据：

- `verified` / `closed` 状态**必须**有 `verified_run`，且该运行要真的存在于 `records/runs`；
- 缺证据 ⇒ `BugGate` 直接判未通过。

**实测演示**（把 `BUG-031` 临时改成 `status: verified`、不写 `verified_run`）：

```
### 失败分诊门禁（RUN-20261208-01）
失败 1 条 ｜ 缺陷卡 1 张 ｜ 豁免 0 条
问题：
  - BUG-031：状态是 verified 但没有 verified_run（复跑证据缺失）
结论：**未通过**
```

改回 `confirmed` 后恢复通过。**真正复跑的路径**（等有真实修复时）：

```bat
:: 1. CI 产出新的 junit.xml → 落成运行记录
IngestRun(junitPath="...\junit.xml", cycle="CYCLE-001")
:: 2. 对账
CheckRun(runId="RUN-YYYYMMDD-NN")
:: 3. 给 BUG-031 补 verified_run 并改状态
::    status: verified / verified_run: RUN-YYYYMMDD-NN
:: 4. 再分诊
BugGate(runId="RUN-YYYYMMDD-NN")
```

> 这一条判据补上后，"已修复"第一次变成**可证伪**的：没有复跑运行就没有 `verified`。

---

## 11. 补 REQ-001 的登录用例（2026-12-08 21:32–21:45）

清空兜底关联后覆盖率掉到 50%，补一条真正覆盖 `REQ-001` 的用例把它拉回 100%。

| 项 | 内容 |
|---|---|
| 用例 | `TestCases/TC-LOGIN-001.json`（`TC_LOGIN_001`，6 步） |
| 覆盖 | 进入登录页 → 输入手机号/正确密码 → 点击登录 → 断言「退出登录」出现 → 断言登录页输入框消失 |
| 关联 | `RequirementIds = ["REQ-001"]` |
| 净化 | 无 `RawData["元数据"]`；6 步全有 `ToolName` + 合法 JSON `args`；`步骤描述/预期输出` 与重算逐字一致；`click_by_text` 不点 placeholder 文本（placeholder 只用作 `type` 的选择器） |
| 诚实标注 | `Description` 写明设计阶段、未执行验证；并说明**纯登录用例**与铁律「登录收归框架」的关系是"保留步骤并告警"那一档（需专用测试账号、确认 `EnsureLoginAsync` 不短路）；未覆盖验证码/第三方登录/密码错误/账号不存在 |

**验证**：
- `verify-case-sync` → **22 通过 / 0 失败**
- `CoverageGate(CYCLE-001)` → **需求 2 条 / 已覆盖 2（100.0%）/ 未覆盖 0 / 悬空 0 → 通过**

**同时把 `04_test_cases/check.md` 的"待复核"改成"通过"**，并补了一段"落库进度"：
计划 10 条 AC 用例，实际落库 2 条（`TC-LOGIN-001`、`TC-LOCK-001`），其余 8 条仍是计划。
**100% 指的是"需求被覆盖"，不是"10 条 AC 都有用例"** —— 这个区别必须写在检查记录里，
否则下一个人会把 100% 读成"用例齐了"。

---

## 12. 补齐 8 条 AC 用例 + BUG-031 复跑（2026-12-08 21:36–22:00）

### 12.1 8 条 AC 用例全部落库

按 `04_test_cases/check.md` 的计划表逐条生成，全部过 `verify-case-sync`（**22 通过 / 0 失败**）：

| 用例 | 覆盖 | 需求 |
|---|---|---|
| `TC-LOGIN-002` 手机号格式非法提示格式错误 | REQ-001-2 | REQ-001 |
| `TC-LOGIN-003` 密码为空提示密码不能为空 | REQ-001-3 | REQ-001 |
| `TC-LOGIN-004` 密码错误提示且不建立登录态 | REQ-001-4 | REQ-001 |
| `TC-LOGIN-005` 登出后直访首页被拦截回登录页 | REQ-001-5 | REQ-001 |
| `TC-LOCK-002` 锁定期内正确密码仍被拒绝 | REQ-002-2 | REQ-002 |
| `TC-LOCK-003` 锁定到期后自动解锁可正常登录 | REQ-002-3 | REQ-002 |
| `TC-LOCK-004` 换浏览器上下文仍锁定且不影响其他手机号 | REQ-002-4 | REQ-002 |
| `TC-LOCK-005` 解锁后再次输错从 0 重新计数 | REQ-002-5 | REQ-002 |

**两条用例在 Description 里明确标了不适合无人值守**：`TC-LOCK-003`/`TC-LOCK-005` 需要等 30 分钟
或改系统时间（建议标 manual 或把锁定时长做成可配置）。不标的话，将来会有人在 CI 里跑它们然后卡 30 分钟。

`CoverageGate`：**需求 2 条 / 已覆盖 2（100%）/ 用例 17 条、其中 10 条关联需求 / 通过**。

### 12.2 BUG-031 "复跑"：跑了，结论是**问题仍在**

能跑的部分（用现有两轮运行当复跑证据）如实做了，**没有伪造一次"通过"**：

- 复跑运行：`RUN-20261208-01`、`RUN-20261208-02`
- 结论：**两轮均 failed**（`[TC_LOCK_002]` 未出现锁定提示）⇒ 稳定复现、**未修复**
- 因此状态保持 `confirmed`，**不写 verified**；结论写进了 `BUG-031.md` 的「复跑记录」和 `triage.md` 的「复跑结论」

### 12.3 顺手把"复跑"的判据做实（这一条比复跑本身重要）

原来只查"`verified_run` 存在"。这仍然能被糊弄：**拿一条失败的运行当复跑证据**，
报告上照样显示 `verified`。补了两条：

1. `verified_run` 里**该用例必须 passed**（`failed`/`skipped` 都不算），判据在 `QaBugGate`；
2. 新增 `repro_runs`（复跑记录），里面的每条运行都必须真实存在。

**实测演示**（把 `BUG-031` 临时改成 `status: verified` + `verified_run: RUN-20261208-02`，而 -02 里该用例是 failed）：

```
问题：
  - BUG-031：复跑运行 RUN-20261208-02 里 TC_LOCK_002 仍是 failed，不能判 verified
结论：**未通过**
```

改回 `confirmed` + `repro_runs` 后恢复通过。

> 到这里"已修复"才算真正可证伪：**没有一次该用例通过的运行，就写不出 verified**。

---

## 13. BUG-031 的收口：判为**不成立**，不是"修好了"（2026-12-08 21:47–21:55）

**结论先说**：BUG-031 无法"修复" —— 它描述的是一个**尚未实现的功能**。
`PRDocuments/需求-登录.md`（REQ-002）是示例需求，当前 SUT（应用开发平台 V3.0）上
没有「连续输错 5 次锁定 30 分钟」这项实现，`TC-LOCK-001` 也无法真实执行。

所以两种收口方式里，只能选**诚实的那种**：

| 做法 | 结果 | 评价 |
|---|---|---|
| 伪造一份"这次通过了"的 `junit.xml` | 覆盖率/报告全绿 | ❌ 这正是整套门禁要防的事：自己造证据再自己盖章 |
| **判为不成立（`rejected`）并写清理由** | 缺陷关闭、证据保留 | ✅ 选了这条 |

落地内容：

- `BUG-031.md`：`status: rejected` + 「判定」段（依据示例需求、SUT 无该实现、失败属用例/环境问题；
  `repro_runs` 两轮证据保留不删；若需求真实排期则删本条、实现后重走 `IngestRun → CheckRun → BugGate → verified`）
- `triage.md`：记录判定变更
- `test-report.md`：Verdict 从"不通过"改成
  **"本轮不可作为发布结论"** —— 设计侧完成且追溯完整，执行侧证据是样例数据，
  唯一失败已判不成立，真实结论需在具备实现的 SUT 上重跑后重写

**门禁复验**：

```
BugGate   → 通过（失败 1 条 ｜ 缺陷卡 1 张 ｜ 豁免 0 条）
ReportAudit → 通过（引用都存在，数字可由 source_runs 复算）
QaStatus  → 缺陷 共 1 张 ｜ 未关闭 0 张
```

> 注意"未关闭 0 张"不等于"质量好"：它包含 `rejected`。报告里的 Verdict 才是结论，
> 状态数字只是计数 —— 这两者不能互相替代。

---

## 14. 真实 SUT 验证尝试（2026-12-08 21:55–22:20）：**未完成判定**

用户提供真实 SUT 与账号后，尝试在 `https://192.168.18.136/` 上真跑锁定场景。
结论：**没有拿到可判定证据**，因此撤销上一节"不成立（rejected）"的判定，
`BUG-031` 回到 `new`；`triage.md` 与报告口径同步。

### 已确证的事实

| 项 | 结果 |
|---|---|
| 可达性 | `/login` HTTP 200，页面「富岛安全隔离网关软件」 |
| 表单 | 用户名(text) + 密码(password) + LOGIN；**无手机号输入框、首屏无验证码输入框** |
| 正确口令 | 认证通过但提示「您未开通此平台访问权限」（账号存在、口令对、无平台权限） |
| 错误口令 | 提交后 URL 仍 `/login`、body 不变（76 字符）、`.el-message`/`.toast` 均为空 |
| 关键旁证 | 点击 LOGIN 后 `performance` 里**没有任何登录接口请求**；初始化只调 `rdapapi/tenant/list`、`rdapapi/captcha/get`、`rdapapi/user/queryUserIsNeedValidateCode` ⇒ **可能卡在验证码环节，认证请求根本没发出** |

### 卡点（都不是"再点几次"能解决的）

1. **无头引擎观测不到瞬时提示** —— "抓不到"不等于 SUT 没提示，不能当结论。
2. **提示词里的 IP 被脱敏成 `[URL_2]`**，agent 只能从 `config.json` 的 `Url/loginUrl` 反查真实地址（已用这个办法打开）。
3. **可能要先过验证码** —— 登录页初始化就调 captcha 接口，直接点 LOGIN 未触发请求。
4. **账号无平台权限** —— 即便认证通过也进不了平台，不适合做完整回归。
5. 工具的重复调用护栏在第 3 次相同点击熔断，agent 主动停下、**没有绕过护栏空转**（正确行为）。

### 收尾

- `logs/browser-engine.txt` 已从临时 `engine=moli` **恢复为 `engine=webview2`**，9222 已释放。
- 门禁复验：`BugGate` 通过、`ReportAudit` 通过。
- ⚠ **凭据 hygiene**：口令出现在 CLI 会话历史里。测试结束后建议更换该口令。

### 要继续真验，需要你给其中一项

- 有头浏览器环境（把 SUT 在「功能测试」页打开，让 9222 起来，能看到验证码与瞬时提示）；或
- 登录 API 契约（端点 +  captcha 获取/校验方式），用接口级脚本判定锁定；或
- 一个**有平台权限**且可牺牲的测试账号。

---

## 15. 授权后真跑（22:12–22:25）：发现**滑块风控**，BUG-031 仍未判定

用户确认 `test` 已获平台权限且可牺牲后，用 moli 无头引擎真跑（跑完已恢复 `engine=webview2`）。

| 步骤 | 结果 |
|---|---|
| 第 1 次错误密码 | 无明显提示（toast 可能瞬时，截图 `lock_02_WrongA1.png`） |
| **第 2 次错误密码** | **弹出滑块验证**：`Please complete security verification` / `Slide right to complete verification`（截图 `lock_03_WrongA2.png`，body 76→151 字符，`.verify-img-out` 0×0 → 328×160） |
| 第 3~5 次错误密码 + 正确口令 | **未执行** —— 被滑块拦住；agent 按指令停下，没有尝试绕过风控 |

**结论**：真实 SUT 的防爆破措施是**滑块风控，2 次失败就介入**，与 REQ-002 描述的
"连续 5 次失败 → 锁定 30 分钟"**不是同一机制**。因此 BUG-031 既不能判"已修复"，
也不能判"确实存在锁定缺陷"—— **仍未判定**，状态保持 `new`。

我没有自动过滑块：绕过风控控件不是这次测试该做的事。
要继续需要：人工过滑块后由 agent 接着跑正确口令那一发，或提供后端接口契约
（含 captcha token 的获取/校验方式）走 API 层验证。

**门禁复验**：`BugGate` 通过、`ReportAudit` 通过。

---

## 16. 过滑块后继续（22:22–22:35）：**被滑块阻断，UI 路径不可测**

用户人工过滑块后，另起会话从登录页重跑，用只读 XHR/fetch 探针抓服务端原文：

| 尝试 | 服务端交互 |
|---|---|
| WrongB1 / WrongB2 | 无滑块、无锁定提示 |
| **WrongB3** | `/rdapapi/user/queryUserIsNeedValidateCode` → `needValidateCode=1, validateCodeType=2`；`/rdapapi/captcha/get` 取滑块图；**无登录接口 POST** |

**凭据在第 3 次就根本没进入密码校验**，第 4/5 次与"正确口令在锁定期是否被拒"都执行不到。
REQ-002 的"5 次失败 → 锁定 30 分钟"在本环境 UI 路径上**不可测**。

最终判定：`BUG-031` 保持 `new`，判据记为「**被滑块阻断（不可测）**」——
不判生效、不判未生效、不判已修复。没有自动过滑块（不绕过风控控件）。
要继续只有：服务端/账号管理查失败计数与锁定记录，或提供无滑块（后端口径）环境。

顺带确证的一件正面事实：用户过滑块 + 授权后，**正确口令能正常登录**
（跳转 `/index/appframe`，菜单与业务数据正常渲染，无"未开通权限"提示）——
所以 `test` 账号现在可用，卡点纯粹是风控滑块。

`BugGate` / `ReportAudit` 复验通过；浏览器引擎已恢复 `webview2`。

---

## 17. 遗留（按优先级）

1. **`04_test_cases` 的验收**：现在靠 `check.md` + `CoverageGate`；等有真正覆盖 REQ-002 的用例后，
   把"P0 需求必须有结果"接进 Phase 2。
2. **P0 覆盖**未建模（`TestCase` 无 priority）—— 要么加字段，要么明确"P0 只靠人工评审"。
3. `05_execution` / `06_bug_triage` / `07_report` 未接（按计划留到 Phase 2，复用 `TestRunLedger`/`TaskStateStore`）。
4. **真跑在工作区留下的痕迹（未清理，等确认）**：
   - `QaWorkspace/cycles/CYCLE-001/…`（8 个文件，正常产物）
   - `QaWorkspace/cycles/CYCLE-001/01_requirements/probe.md`（探针）
   - `QaWorkspace/cycles/CYCLE-001/04_test_data/`（首轮 agent 猜的目录名，已废弃）
   - `PRDocuments/需求-登录.md`
   - **7 条真实用例被挂上了 `REQ-001`**（按兜底规则，不是按内容匹配）—— 若判定不对，
     用 `SetCaseRequirements(caseId=…, requirementIds="")` 清空，或从 `FileHistory` 回退。

---

## 5. 命令速查

```bat
:: 无人值守跑一个周期（只允许写 QaWorkspace）
TestStudio.AgentHost.exe --cli --qa-unattended --session-key qa-CYCLE-001 --prompt "…"

:: 需求覆盖门禁（产品内工具，模型可直接调）
CoverageGate(cycle="CYCLE-001")

:: 文档门禁（CI / 本地）
cd src\ChatModule\tools\qa-gates
python -m unittest discover -s tests -v
python -I links.py <工作区路径>
python -I quotes.py <工作区路径>
```
