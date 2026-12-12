# 目录形态与门禁选型分析（供决策）

> 对应问题：① A/B 目录形态优劣 ② C# + Python 混合门禁是否可行 ③ `records/cases` 从哪来、与 `TestCases` 冲突怎么办 ④ 要无人值守怎么落
> 前提：已确认 `TestCases` 是用例事实源；目标包含无人值守。
> 时间：2026-12-08 18:30

---

## 0. 先给结论（我的建议值，供你拍板）

| 决策项 | 建议 | 一句话理由 |
|---|---|---|
| 目录形态 | **B′（混合）**：新增 `QaWorkspace` 只装"过程 + 门禁 + 周期边界"，**正式产物仍落既有分类目录** | 既保住 ICM 的编号/周期语义，又不产生第二份事实源；而且无人值守的写入白名单天然收敛成"一个目录" |
| 门禁语言 | **混合**：Python 只留 vendor 三个（`links/index/quotes`），其余 5 个业务门禁用 **C#** | 按职责切：静态文档检查 vs 产品语义检查；用户机器不需要 Python |
| `records/cases` | **删除**（最多保留脚本生成的 `_index.md` 视图） | 产品 `TestCases/*.json` 已有自己的 schema，再建 frontmatter 卡片就是第三套 schema |
| 无人值守 | **受限写入通道 + 外部调度**：定时任务只做编排与受限写入，跑测试交给 CLI/CI | 现在定时任务**没有任何写权限**，直接放开审批等于把沙箱拆了 |

---

## 1. Q1：A（阶段=分类目录） vs B（`QaWorkspace` 装整棵树） vs B′（混合）

### 1.1 三种形态的定义

- **A**：不新增目录。`01_requirements` = `PRDocuments`、`02` = `DSDocuments`、`03` = `TestPlans`、`04` = `TestCases`、`05` = `RunnedTestCases`、`06` = `Bugs`、`07` = `TestReports`；`check.md` 与产物同目录。
- **B**：新增 `FolderCategory.QaWorkspace`，方案 §4.1 的整棵树（`cycles/`、`records/`、`_shared/`、`_templates/`、`_tools/`、`_meta/`）原样放进去；产物也写在里面。
- **B′**：`QaWorkspace` 只装 `cycles/<id>/{01..07}/check.md`、`_shared/`、`_templates/`、`_tools/`、`_meta/`、`records/{runs,bugs}/` 的**索引卡**；**正式产物（需求文档、方案、用例、报告、Bug）仍落既有分类目录**，cycle 目录里放链接与结论。

### 1.2 八维对比

| 维度 | A（纯映射） | B（整棵树独立） | **B′（混合）** |
|---|---|---|---|
| ICM 语义保真（编号/层级/周期边界） | ❌ 编号与层级全丢，只剩 7 个平级目录 | ✅ 原样 | ✅ 周期边界与编号保留（`01..07` + `check.md`） |
| 事实源唯一性 | ✅ 只有分类目录 | ⚠ 两套（cycle 里一份、分类目录一份），靠纪律 | ✅ 产物只有一份（分类目录），cycle 里只有检查与链接 |
| 产品 UI / 搜索 / 报告导出 | ✅ 全复用 | ⚠ 新目录要接资源树；产物在新目录里，报告导出/搜索看不到 | ✅ 产物在熟悉的位置，新增目录只显示"过程" |
| 多周期隔离（同版本跑 3 个周期） | ❌ 三个周期的需求/用例混在同一目录 | ✅ 天然隔离 | ✅ 天然隔离 |
| 无人值守写入白名单 | ⚠ 要往**用户正式产物目录**写，白名单必须逐个分类枚举，误伤面大 | ✅ 白名单就一个目录 | ✅ 白名单 = `QaWorkspace`（过程文件），正式产物由门禁工具或人写 |
| 实现成本 | 最低（零新增） | 中（新增分类 + 三处同动 + UI 接） | 中（同 B，但不用改产物落点） |
| 迁移/回退成本 | 零 | 中（已有产物不必搬，但链接规则要定） | 低（只多一个过程目录，删掉不影响产物） |
| 与 `CreateFile` 深层路径的冲突 | 轻（一层就够：`TestCases/xx.md`） | 重（要补建父目录） | 中（cycle 目录 2~3 层，仍需补建父目录，但只影响过程文件） |

### 1.3 各自的"会在哪里出问题"

**A 的致命点**：多周期。真实节奏是"同一版本跑多轮回归"，A 会把第 2 轮的需求/方案/用例和第 1 轮混在 `TestCases/` 一个目录里 —— 没有周期边界，`coverage_gate` 无法回答"这一轮的需求覆盖了多少"。而方案 §6 的每个阶段验收都依赖"本周期的产物"这个集合。

**B 的致命点**：两套产物。`cycles/CYCLE-001/04_test_cases/` 里写一份用例、`TestCases/` 里再写一份，用户看到两处都有"登录用例"，改了一份另一份不动 —— 这正是方案 §1.4 原则 1 禁止的。要避免只能靠纪律，而纪律在 3 个周期后必然失效。

**B′ 的取舍**：`check.md` 与链接放 `QaWorkspace/cycles/CYCLE-001/04_test_cases/check.md`，用例本体在 `TestCases/`；`check.md` 里写"本轮纳入的用例：TC-101, TC-102…"（链接）。`coverage_gate` 读两处：`TestCases/*.json`（本体）+ `cycles/*/04_test_cases/check.md`（本轮纳入范围）。**"本轮范围"是 B′ 唯一新增的概念，也是它比 A/B 都强的地方** —— A 没有范围，B 有两份本体。

### 1.4 结论

- 若你只打算跑**单周期、且不追求 ICM 编号语义** → A 最省。
- 若要**多周期 + 无人值守**（你的现状）→ **B′**。
- B（整棵树含产物）不推荐：它把"过程"和"产物"混在一个目录里，两者生命周期不同（产物长期留存，过程可归档）。

---

## 2. Q2：C# + Python 混合门禁，可以吗？

**可以，而且比"全 C#"或"全 Python"都合理** —— 前提是**按职责切边界，而不是按顺手切**。

### 2.1 边界怎么切

| 脚本 | 语言 | 职责边界 | 为什么不能换 |
|---|---|---|---|
| `links.py` | **Python（vendor）** | 纯 Markdown 链接/路径存在性 | 与上游一致，补丁可回放；纯文本，无产品语义 |
| `index.py` | **Python（vendor）** | 目录 → `_index.md` | 同上 |
| `quotes.py` | **Python（vendor）** | 引文与源文比对（CJK 归一化） | 上游资产 + 我们打的 Unicode 补丁；换语言等于自己重写一套等价算法 |
| `validate.py` | **C# 工具** | frontmatter/schema/ID/状态机 | 要读产品 `TestCase`/`TaskRecord` 的既有字段，Python 读不到产品模型 |
| `coverage_gate.py` | **C# 工具** | 需求→用例覆盖 | 同上，且要复用产品 JSON 解析 |
| `ingest_run.py` / `check_run.py` | **C# 工具** | JUnit/CSV 对账 | JUnit 解析**产品里已有**（`TestRunLedger`/`TestReportExporter`），重写必然口径分叉 |
| `bug_gate.py` | **C# 工具** | 失败→Bug/豁免 | 要读 `Bugs` 目录与 `TaskStep.Artifacts` |
| `report_audit.py` | **C# 工具** | 报告证据审计 | 要复算 `TaskStateStore` 的数字 |

一句话：**Python 管"文件长得对不对"，C# 管"业务对不对"**。

### 2.2 混合的四条纪律（不遵守就会变成两套互相打脸的门禁）

1. **一条规则只有一个家**：路径存在性只由 `links.py` 判；C# 的 `validate` 不重复做路径检查（否则两边口径不同时，用户不知道该信谁）。
2. **Python 只在 CI/开发机跑，产品内不跑**：C# 门禁工具**不得**内部 `Process.Start("python")`（那等于把依赖偷偷带回来）。产品内若需要链接检查，用 C# 重写一个 200 行的 `links` 子集，并在报告里注明"与 CI 的 links.py 同源规则，规则版本 vX"。
3. **降级必须显式**：C# 侧拿不到 Python 结果时（例如离线），输出必须是"**未做链接检查**"而不是"通过"——否则就是假绿（本项目已经踩过"编译失败跑旧 dll 全绿"的坑）。
4. **两套测试都要进 CI**：`python -m unittest discover -s _tests`（vendor 12 条）+ `Test.exe -class StudioTest.QaGate*`（C# 门禁）。CI 里任何一个红都阻断。

### 2.3 成本与风险

- 成本：多一套测试框架（unittest + xUnit），但 Python 部分**冻结在 vendor**（一年改 1~2 次），C# 部分本来就在 xUnit 里。
- 风险：`links.py` 与 C# `validate` 对"表格里的路径"处理不一致 → 用 §2.2 纪律 1 消掉。
- 风险：Python 版本差异（3.9 vs 3.13）→ 钉 `python_requires` 并在 CI 里只用一个版本。

**结论：混合可行，推荐。** 若你要求"用户机器零 Python"，则把 `links/index/quotes` 也用 C# 重写 —— 代价是丢掉与上游补丁的可回放性，`PATCHES.md` 的意义也随之消失。

---

## 3. Q3：`records/cases` 是哪来的？为什么和 `TestCases` 冲突？

### 3.1 出处

`records/cases/` **不是产品里的东西**，它是 ICM 方法论的 **Record library 原语**，由方案自己定义：

- 方案 §4.1 目录树：`records/cases/ # 用例记录（TC-*）`
- 方案 §4.2 形态选择表：`用例 | Record library（records/cases/）| 用例会累积、复用、有生命周期`
- 方案 §5.2 Case schema：`id/title/requirements/design/priority/type/automation/status/external_id` + 四段正文

### 3.2 冲突在哪（有代码证据）

产品的用例是**结构化 JSON**，不是 Markdown + frontmatter：

- `src/Core/Models/TestCase.cs`：`TestType Type`、`List<TestCaseItem> TestCaseItemList`、`TestPlanId`、`IsReview`、`SourceTestCaseId`，且注释明确 **`TestCaseSteps` 是唯一真源**，`RawData["元数据"]` 这种"第二份副本"已被废弃（曾造成"11/11 条 steps 为空而元数据 71 步"的事故）。
- `StorageService.GetTestCases() => LoadItems<TestCase>(FolderCategory.TestCases)`，落盘是 `TestCases/<Id>.json`。

也就是说：如果按方案在 `records/cases/TC-102.md` 里写 frontmatter，产品里会出现**第三套用例表示**（JSON 本体 / 方案卡片 / 旧的 RawData 元数据），而项目刚刚花力气把"第二份副本"清掉。

### 3.3 三个选项

| 选项 | 做法 | 评价 |
|---|---|---|
| **C1（推荐）删除 `records/cases`** | 用例本体 = `TestCases/*.json`；`coverage_gate` 直接读 JSON（`Name`/`TestPlanId`/`TestCaseSteps`）；"本轮纳入范围"记在 `cycles/<id>/04_test_cases/check.md` | 零新增 schema；代价是要给 `TestCase` 加一个"关联需求"字段（见下） |
| C2 旁挂设计卡 | `TestCases/TC-102.md` 作为**设计卡**（人读），JSON 仍是本体；卡片由 `CreateFile` 生成，字段与 JSON 对齐 | 双份内容但职责不同（人读 vs 机器）；风险是二者漂移，需要门禁校验"卡片与 JSON 的 steps 条数一致" |
| C3 保留 `records/cases` | 卡片是事实源，JSON 由工具生成 | ❌ 不推荐：等于让 agent 写产品数据文件，绕过 `StorageService` 的 ID 分配/校验，产品 UI 会读不到或读到坏数据 |

**C1 需要的一个产品改动**：`TestCase` 加 `RequirementIds`（`List<string>` 或逗号串），否则"需求→用例"追溯无处可存。这是 1 个字段 + 序列化兼容（老文件缺字段 → 空集合），风险低。

---

## 4. Q4：无人值守怎么做

### 4.1 现状（这是硬事实，不是配置问题）

| 通道 | 现在的能力 | 证据 |
|---|---|---|
| 产品内定时任务 | **无任何写权限、无 shell** | `TaskSchedulerService.cs:347` `CreateChatAgent(..., excludeApprovalRequiredTools: true)`；`AgentFactory.cs:1457-1469` 装配期剔除全部需审批工具 |
| AgentHost `--cli` | **有写权限，但审批全量放行** | `CliRunner`：`autoApproveAllTools: !options.NoAutoApprove`（默认 true）→ `AllToolsAutoApprovalRule`，中间件层直接放行，连 `git push --force` 都不问 |
| 桌面交互 | 正常审批 | 默认通道 |

也就是说：**"无人值守"今天只有两条路 —— 要么什么都干不了，要么什么都能干**。中间那档（"只允许写 QA 过程文件"）不存在，这正是要补的东西。

### 4.2 三种可选实现

| 方案 | 做法 | 优点 | 缺点/风险 |
|---|---|---|---|
| **U1 白名单审批 broker（推荐）** | 新增 `QaCycleApprovalBroker : IToolApprovalBroker`：`Ask(prompt)` 时按"工具名 + 参数路径"判 —— 写 `QaWorkspace` 下 → 允许；写别处 / shell / 脚本 / 删除 → 拒绝。定时任务装配改成 `excludeApprovalRequiredTools: false` + `approvalBroker: qaBroker` | 复用现有审批链路，改动集中在 1 个类；可单测（`Ask` 是纯函数）；拒绝理由可记日志 | `IToolApprovalBroker.Ask` 只返回 `bool`，**带不了拒绝理由**给模型；需要顺带扩一个 `AskWithReason` 或让 broker 把理由写进 `LastOutcome` |
| U2 专用受限写工具 | 新增 `WriteQaArtifact(path, content)`：非审批工具，但硬白名单（仅 `QaWorkspace`）+ 禁删除 + 大小上限 | 语义最干净，模型看到的就是"只能写这里" | 与 `CreateFile` 功能重叠；`EditFile` 也要来一份；工具数 +2 |
| U3 外部调度 CLI | Windows 计划任务/CI 调 `AgentHost.exe --cli --auto-approve`，靠 `enabledTools` + 沙箱档位收窄 | 零产品改动，已有 `--session-key` 供外部调度 | `--auto-approve` 是**全量**放行；只能靠"工具清单 + 沙箱档位"间接约束，边界不硬 |

### 4.3 推荐组合（U1 + U3）

- **编排在定时任务里**（`TaskSchedulerService`）：每天/每周触发一个周期阶段，只调用 C# 门禁工具 + 受限写入（U1 的 broker 兜底）。
- **重活在外部**：跑 SUT 测试用 `run-sut-suite` / `AgentHost --cli`，产物 JUnit 落 `RunnedTestCases`；定时任务只负责"读结果 → 对账 → 写汇总 → 判断能否进入下一阶段"。
- **为什么不全塞进定时任务**：跑测试要 shell（`run-sut-suite` 是独立进程），而 shell 一旦进无人值守，爆炸半径就不是"写错一个 md"了。

### 4.4 无人值守必须同时定的四条策略（否则会挂住或失控）

1. **`Ask` 在无人值守下 = `Deny`**：分类器判 `Ask`（要人拍板）时，没有人可拍 ⇒ 必须转成拒绝并让模型改路，否则定时任务会等到超时。落点：`AgentService` 里按"是否有 broker"分流（已有 `approvalChannel == null` 的判据可复用）。
2. **`Deny` 必须能带理由**：无人值守时模型唯一的信息来源就是那条拒绝理由，`bool` 不够（见 U1 的缺点）。
3. **产物按 run 隔离**：已有 `TaskRunScope`（`TestReports/<runId>`），QA 周期同样应该一个 run 一个子目录，避免两轮互相覆盖。
4. **证据脱敏**：无人值守会把日志/截图原样落盘，`_shared/security.md` 的脱敏规则必须由门禁工具强制（扫 `evidence/` 里的密钥模式），不能只写在文档里。

---

## 5. 决策清单（勾一个就走）

| # | 决策 | 选项 | 我的建议 |
|---|---|---|---|
| 1 | 目录形态 | A / B / **B′** | **B′** |
| 2 | 门禁语言 | 全 C# / **混合** / 全 Python | **混合**（Python 仅 vendor 3 个，只跑 CI） |
| 3 | 用例表示 | **C1 删除 records/cases** / C2 旁挂设计卡 / C3 卡片为源 | **C1**（+ `TestCase.RequirementIds` 字段） |
| 4 | 无人值守 | U1 / U2 / U3 / **U1+U3** | **U1+U3**（broker 白名单 + 外部跑测试） |

选完后的实施顺序（每步都有测试与负向验证）：
1. `CreateFile` 补建父目录（1 行）+ 新增 `FolderCategory.QaWorkspace`（三处同动 + `versionCats`）；
2. `TestCase.RequirementIds` + `coverage_gate`（C# 工具）；
3. `QaCycleApprovalBroker` + `Ask→Deny` 分流 + 单测（白名单内允许 / 白名单外拒绝 / shell 拒绝）；
4. vendor Python 3 个 + `_tests` 挂进 `ci.ps1`；
5. 一个真实周期跑通 01–04，再决定要不要接 05–07。
