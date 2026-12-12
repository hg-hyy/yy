# QA Agent 工作流 × ICM 落地开发方案

> 合并《icm-architect 仓库调研报告》与《QA 工作流适配方案》，转化为可执行的建设计划：阶段目标、交付物、验收标准、命令与门禁。
>
> 版本：v1.0 · 2026-12-08 · 适用范围：需求分析 → 开发详设分析 → 测试方案 → 测试用例 → 测试执行 → Bug → 测试报告

---

## 0. 决策摘要

1. **采用混合架构**：ICM 管"设计与证据"（需求、影响分析、方案、用例、报告），CI/Jira 管"执行与状态"（跑测试、构建、缺陷流转）。不把 ICM 做成测试管理平台。
2. **四个建设阶段**：Phase 0 工具可信化 → Phase 1 设计侧 MVP → Phase 2 执行/缺陷/报告闭环 → Phase 3 可复制与治理。
3. **Phase 0 是硬前置**：先修 `quotes.py` 的非拉丁引文失效、`links.py` 的表格式 Inputs 漏检，并补测试与 CI；否则后面所有"已检查"都不可信。
4. **MVP 只做 4 段 + 2 个记录库**：需求、详设、方案、用例 + 用例库/缺陷库；执行与报告在 Phase 2 接入。禁止一开始铺七个阶段。
5. **验收以命令和证据为准**：每个阶段有 `check.md`，每个门禁有可执行脚本，每个结论有 run/bug/case 链接；"看起来完成了"不算通过。

---

## 1. 合并后的结论

### 1.1 调研结论（来自仓库调研）

- `icm-architect` 是**方法论 skill**（25 个文件 / 103 KB），不是运行时框架；核心是"文件夹即架构"：编号表示顺序、层级表示上下文范围、文件表示状态。
- 方法骨架：10 条不变量 + 3 个原语（Sequence / Shelf / Catalog）+ 5 种表单（Pipeline / Record library / Knowledge bundle / Context map / System map）+ Build / Restructure 双模式 + walk test。
- 真正有价值的是**可检查性**：每步 check、`check.md`、`quotes.py` 引文校验、`links.py` 链接校验、Restructure 的引用审计与大小写折叠提醒。
- 实测缺陷（P0/P1）：
  - `quotes.py` 的 `norm()` 用 `[^a-z0-9]`，**中文引文会被抹成空串而全部通过**；
  - `links.py` 只查 bullet 形式的 Inputs，**表格式 Inputs 不检查**；
  - 无测试、无 CI、无端到端示例；`viz.html` 有 XSS/CDN 依赖；单作者、无版本。
- 本机 Windows 10 + Python 3.13 可运行 4 个脚本，不需要 WSL/Docker。

### 1.2 适配结论（来自工作流评估）

你的流程约 **70% 适合 ICM**：

- **高适配**：需求分析、详设分析、测试方案、用例设计、测试报告——顺序、可审、可重复。
- **低适配（作为"agent 跑测试"）**：测试执行、Bug 生命周期——有外部状态、回环、并发，应该由 CI/Jira 承载。
- **正确形态**：Pipeline 编排"一个测试周期"，Record library 承载"用例/缺陷/运行记录"；ICM 只摄入执行证据，不做执行编排。

### 1.3 调研发现 → 方案决策

| 调研发现 | 对方案的影响 | 决策 |
|---|---|---|
| 方法适合顺序、可审、重复的工作 | 你的流程左半段高度匹配 | 采用 Pipeline + 两个 Record library |
| 执行/Bug 是带外部状态的循环 | 不能用线性 stage 模拟状态机 | CI/Jira 做事实源；ICM 做证据与追溯 |
| `quotes.py` 对 CJK 假绿 | 中文引文校验不可信 | Phase 0 修 Unicode + 负控制测试；修好前不把引文检查当门禁 |
| `links.py` 漏检表格式 Inputs | 既有 ICM 工作区可能带病运行 | Phase 0 扩展表格/空格路径检查 |
| 无示例、无测试、无 CI | 采用成本高、回归不可防 | Phase 0 建测试；Phase 1 的试点周期就是示例 |
| 单作者、无版本 | 上游可能变动或停更 | Vendor 固定 commit + 自有补丁 + `PATCHES.md` |
| `viz.html` 无 sanitizer、依赖 CDN | 映射不可信内容有风险 | 非关键路径；若使用则本地化 + sanitize |
| 容易过度结构化 | 七段全上会压垮采用 | MVP 只做 4 段；每周期只建实际用到的阶段 |

### 1.4 方案原则

1. **一个事实一个家**：需求在 PRD/Jira，执行在 CI，Bug 在 Jira（若有）；ICM 只存提炼、决策、证据链接，不复制全文。
2. **先证据后结论**：报告里的每个数字、每个"已修复"必须能追到 run/bug/case。
3. **每步可停**：阶段边界就是人的检查点；没有 check 的阶段不算完成。
4. **最小结构**：三个真阶段胜过七个想象中的阶段；空文件夹是负债。
5. **工具先可信**：检查器本身必须有测试；"脚本报 ok"不能作为质量结论。

---

## 2. 范围与角色

### 2.1 In scope

- 搭建 `qa-workspace/`：入口、周期模板、阶段契约、共享工厂、用例/缺陷/运行记录库。
- 开发/改造 8 个脚本：`links`、`index`、`quotes`、`validate`、`coverage_gate`、`check_run`、`bug_gate`、`report_audit`（前三个来自 vendor + 补丁）。
- 接入 CI：导出 JUnit/构建元数据，生成 run 记录，跑门禁。
- 一个真实试点周期：需求 → 详设 → 方案 → 用例 → 执行 → Bug → 报告。
- 运营材料：runbook、评审清单、季度审计。

### 2.2 Out of scope

- 替代 Jira/TestRail/测试管理平台；实时看板；测试数据管理；环境编排；并行分片调度。
- 自动修 Bug、自动回归、自动关单的闭环。
- 修改 `icm-architect` 上游仓库（只做 vendor + 补丁；可另提 PR）。
- 多团队权限/SSO/审计合规系统。

### 2.3 角色

| 角色 | 职责 | 关键门禁 |
|---|---|---|
| QA Lead（Owner） | 方案、模板、验收、季度审计 | 所有阶段最终签字 |
| Dev Lead | 详设分析、影响面确认 | 02 设计评审 |
| QA Engineer | 方案、用例、执行、Bug、报告 | 03/04/06/07 |
| CI Engineer | 测试作业、JUnit 导出、run 记录 | 05 执行证据 |
| Agent Operator | 驱动 agent 跑各阶段、维护 `check.md` | 每阶段 check |

---

## 3. 目标架构

```
┌────────────────────────────────────────────────────────────────────┐
│  ICM 层（本方案建设）                                               │
│  需求 → 详设影响分析 → 测试方案 → 用例库 → 执行汇总 → Bug 分诊 → 报告 │
│  产物：Markdown + YAML frontmatter + check.md + 证据链接             │
├────────────────────────────────────────────────────────────────────┤
│  门禁层（脚本）                                                     │
│  validate · coverage_gate · check_run · bug_gate · report_audit     │
│  links · index · quotes（vendor + 补丁）                            │
├────────────────────────────────────────────────────────────────────┤
│  事实源层（外部系统）                                               │
│  CI：真实执行、JUnit/Allure、构建号、环境                            │
│  Jira/TestRail（可选）：缺陷/用例的系统记录                          │
│  Git：需求文档、设计文档、代码                                        │
└────────────────────────────────────────────────────────────────────┘
```

**边界规则**：

- CI 是"跑过没有、结果如何"的唯一事实源；ICM 的 `05_execution` 只摄入，不重跑。
- Jira 存在时，Bug 状态以 Jira 为准；ICM 的 `records/bugs/` 是薄卡片 + 链接 + 追溯，不双写状态。
- 用例若已在 TestRail，ICM 只存设计卡与追溯；否则 ICM 的 `records/cases/` 是用例事实源。
- 报告是 ICM 的产物，但每个结论必须引用 run/bug/case。

---

## 4. 工作区信息架构

### 4.1 目录树

```
qa-workspace/
├─ AGENTS.md                         # L0：我在哪、新周期去哪、状态去哪看
├─ CONTEXT.md                        # L1：一个测试周期的流程
├─ _shared/                          # 工厂（稳定）
│  ├─ quality-gates.md               # 准入/准出、评审清单
│  ├─ test-strategy.md               # 测试类型、分层、优先级规则
│  ├─ severity.md                    # S1–S4 定义与示例
│  ├─ environments.md                # 环境、账号、数据约束
│  ├─ report-template.md             # 报告结构
│  └─ security.md                    # 脱敏、密钥、证据保存
├─ _templates/                       # 复制起点
│  ├─ requirement.md
│  ├─ design-analysis.md
│  ├─ test-plan.md
│  ├─ test-case.md
│  ├─ run.md
│  ├─ bug.md
│  └─ report.md
├─ _vendor/
│  └─ icm-architect/                 # 固定 commit 的上游副本（不参与工作区扫描）
├─ _tests/
│  ├─ fixtures/                      # 合法/非法样本（中文伪造引文、表格缺路径等）
│  └─ test_*.py                      # unittest
├─ _tools/                           # 脚本（vendor + 自研）
│  ├─ links.py  index.py  quotes.py  # 来自 icm-architect（打补丁）
│  ├─ validate.py
│  ├─ coverage_gate.py
│  ├─ ingest_run.py
│  ├─ check_run.py
│  ├─ bug_gate.py
│  ├─ report_audit.py
│  └─ PATCHES.md
├─ _meta/
│  ├─ schema.md                      # ID、字段、状态机、枚举
│  └─ waivers.md                     # 批准豁免（失败但暂不修），含理由/批准人/到期
├─ records/                          # 跨周期书架
│  ├─ cases/                         # 用例记录（TC-*）
│  ├─ bugs/                          # 缺陷记录（BUG-*）
│  └─ runs/                          # 执行记录（RUN-*，含 JUnit/证据）
├─ cycles/                           # Umbrella：每个测试周期一个 pipeline 实例
│  ├─ _template/                     # 复制成 CYCLE-xxx
│  └─ CYCLE-001/
│     ├─ 01_requirements/
│     ├─ 02_design_analysis/
│     ├─ 03_test_plan/
│     ├─ 04_test_cases/
│     ├─ 05_execution/
│     ├─ 06_bug_triage/
│     └─ 07_report/
└─ map/                              # 可选：System map（Phase 3）
```

### 4.2 形态选择

| 对象 | 形态 | 原因 |
|---|---|---|
| 一个测试周期 | **Pipeline**（`cycles/CYCLE-xxx/01..07`） | 有顺序、有阶段边界、每次交付一套报告 |
| 用例 | **Record library**（`records/cases/`） | 用例会累积、复用、有生命周期 |
| 缺陷 | **Record library**（`records/bugs/`） | 缺陷有状态机、跨周期存活 |
| 执行 | **Record library**（`records/runs/`） | 每次运行是一条记录，含构建/环境/证据 |
| 影响分析 | **System map**（`map/`，Phase 3） | 回答"改这个会碰到什么" |
| 多周期 | **Umbrella** | 根 catalog 路由到各周期，共享 records/工厂 |

---

## 5. 数据模型与追溯

### 5.1 ID 规则

| 对象 | 格式 | 示例 |
|---|---|---|
| 需求 | `REQ-###` | `REQ-014` |
| 设计条目/影响点 | `DES-###` | `DES-007` |
| 用例 | `TC-###` | `TC-102` |
| 执行记录 | `RUN-YYYYMMDD-##` | `RUN-20261208-01` |
| 缺陷 | `BUG-###` | `BUG-031` |
| 报告 | `RPT-YYYYMMDD-##` | `RPT-20261212-01` |

规则：ID 一旦分配不复用；归档后仍可检索；跨周期引用用原 ID。

### 5.2 Frontmatter Schema

**Requirement（`cycles/<id>/01_requirements/requirements/REQ-014.md`，一条一个文件；`requirements.md` 是索引）**

| 字段 | 必填 | 取值 |
|---|---|---|
| `id` | 是 | `REQ-\d{3}` |
| `title` | 是 | 字符串 |
| `priority` | 是 | `P0/P1/P2` |
| `status` | 是 | `draft/reviewed/approved/changed` |
| `source` | 是 | PRD/Jira/需求的路径或链接 |
| `owner` | 否 | 责任人 |

验收标准写在正文 `## Acceptance criteria` 下，每条一行，便于人读；不放进 frontmatter，避免解析器复杂化。

**Case（`records/cases/TC-102.md`）**

| 字段 | 必填 | 取值 |
|---|---|---|
| `id` | 是 | `TC-\d{3}` |
| `title` | 是 | 字符串 |
| `requirements` | 是 | 逗号分隔的 `REQ-*` |
| `design` | 否 | 逗号分隔的 `DES-*` |
| `priority` | 是 | `P0/P1/P2` |
| `type` | 是 | `functional/api/ui/performance/security` |
| `automation` | 是 | `auto/manual` |
| `status` | 是 | `draft/reviewed/automated/passing/failing/blocked` |
| `external_id` | 否 | TestRail/Jira 的 ID |

正文固定段：`## Preconditions`、`## Steps`、`## Expected`、`## Notes`。步骤和预期要可执行、可判定。

**Run（`records/runs/RUN-20261208-01/run.md`）**

| 字段 | 必填 | 取值 |
|---|---|---|
| `id` | 是 | `RUN-\d{8}-\d{2}` |
| `cycle` | 是 | `CYCLE-*` |
| `commit` | 是 | Git SHA |
| `environment` | 是 | `dev/staging/prod-like` + 版本 |
| `mode` | 是 | `ci/manual` |
| `total` / `passed` / `failed` / `skipped` | 是 | 整数 |
| `started` / `finished` | 是 | ISO 时间 |
| `evidence` | 是 | `evidence/junit.xml` 或 `evidence/results.csv` |

**Bug（`records/bugs/BUG-031.md`）**

| 字段 | 必填 | 取值 |
|---|---|---|
| `id` | 是 | `BUG-\d{3}` |
| `severity` | 是 | `S1/S2/S3/S4` |
| `priority` | 是 | `P0/P1/P2` |
| `status` | 是 | `new/confirmed/fixed/verified/closed/reopened/rejected` |
| `case` | 是 | `TC-*` |
| `run` | 是 | `RUN-*`（发现它的运行） |
| `requirement` | 否 | `REQ-*` |
| `jira` | 否 | Jira key/链接（若 Jira 是事实源） |
| `fix_commit` / `verified_run` | 否 | 修复/验证证据 |

**Report（`07_report/test-report.md`）**

| 字段 | 必填 | 取值 |
|---|---|---|
| `id` | 是 | `RPT-*` |
| `cycle` | 是 | `CYCLE-*` |
| `source_runs` | 是 | 逗号分隔的 `RUN-*` |
| `source_bugs` | 是 | 逗号分隔的 `BUG-*` |
| `status` | 是 | `draft/reviewed/final` |

### 5.3 状态机

```
Case:  draft → reviewed → automated → passing
                              ↘ failing → blocked
Bug:   new → confirmed → fixed → verified → closed
         ↘ rejected        ↑                ↓
                         reopened ←──────────┘
Run:   ingested → reconciled（check_run 通过）
Report:draft → reviewed → final
```

状态只写在对象自己文件里（"状态在磁盘上"）；不允许在别处维护一份状态表。若 Jira 是事实源，ICM 卡片记录 `jira:` 与镜像状态，并在 `check.md` 里注明"以 Jira 为准"。

### 5.4 追溯规则

- 每条用例必须至少引用一个 `REQ-*`。
- 每个 `P0` 需求至少一条 `TC-*`；每个 `P0` 用例必须有运行结果。
- 每个失败用例必须有 `BUG-*` 或 `_meta/waivers.md` 中的批准豁免。
- 每个 Bug 必须引用发现它的 `RUN-*` 与 `TC-*`。
- 报告必须引用 `source_runs` / `source_bugs`；报告中的数字必须能由这些记录复算。
- 追溯用 frontmatter 的 ID + 正文链接；`links.py` 查链接，`coverage_gate.py` / `bug_gate.py` 查 ID 关系。

---

## 6. 阶段契约与验收

### 6.1 阶段总表

| 阶段 | Inputs | Outputs | Check | 验收要点 |
|---|---|---|---|---|
| `01_requirements` | PRD/Jira、访谈、`_shared/quality-gates.md` | `requirements/REQ-*.md`、`requirements.md`（索引）、`open-questions.md` | 评审人 + `validate.py` | 每条需求有 ID/优先级/验收标准；歧义进 Open |
| `02_design_analysis` | 需求、设计文档、代码/`map/` | `design-analysis.md`、`impact-map.md` | Dev Lead + System map walk | 每条需求映射到设计点；Hits/Does not hit 明确 |
| `03_test_plan` | 需求、影响分析、`_shared/test-strategy.md` | `test-plan.md`、`coverage-matrix.md` | QA Lead 评审 | 范围/不在范围、环境、准入准出、风险齐全 |
| `04_test_cases` | 方案、需求、设计、模板 | `records/cases/TC-*.md`、`case-set.md` | `coverage_gate.py` + 同行评审 | 需求覆盖率 100%；P0 用例可执行；无重复 |
| `05_execution` | 方案、用例、`records/runs/*`（CI/手工） | `execution-summary.md`、`evidence/` | `check_run.py` | 总数与 CI 一致；P0 100% 有结果；无未分诊失败 |
| `06_bug_triage` | 执行汇总、失败清单、`records/bugs/` | `triage.md`、更新 `records/bugs/*` | `bug_gate.py` + 分诊评审 | 每个失败有 Bug/豁免；严重级符合定义 |
| `07_report` | 方案、执行汇总、Bug、覆盖率 | `test-report.md` | `report_audit.py` + QA Lead | 数字可复算；结论有证据；无"全过"空话 |

### 6.2 每个阶段的通用验收

- `CONTEXT.md` 存在，且 Inputs/Process/Outputs/Check 四段齐全；
- 输入路径存在（`links.py` 通过）；
- 输出存在且非空；
- `check.md` 首行 `pass`，含检查人/日期/证据；
- 阶段产物在 `cycle` 目录下，跨周期对象在 `records/` 下；
- walk test：冷启动 agent 能在 ≤2 次读取内找到该阶段的入口。

### 6.3 `05_execution` 的推荐契约（完整示例见附录 A）

- **不执行测试**：只读 `records/runs/<id>/` 的 JUnit/CSV + `build.json` + `environment`。
- **先对账再写结论**：`check_run.py` 先比对 total/passed/failed/skipped；不一致就 fail，不写"通过"。
- **失败必须可归属**：每条失败链接到 `TC-*`；对不上用例的失败进 `unmapped.md`，不得静默丢弃。

### 6.4 `07_report` 的硬规则

- 报告首段必须有 `Scope`、`Runs`、`Bugs`、`Verdict` 四块；
- 每个数字标注来源（`RUN-*` / `BUG-*` / `TC-*`）；
- "已知风险/未覆盖"必须单独成段；
- `report_audit.py` 检查：引用的 run/bug 存在、合计一致、P0 结果齐全、无未链接的断言。

---

## 7. 工具链开发

### 7.1 Vendor 与补丁策略

- 把 `icm-architect` 固定到某个 commit，放到 `_vendor/icm-architect/`，保留 MIT LICENSE。
- 只把需要的 `links.py`、`index.py`、`quotes.py` 复制到 `_tools/`；`viz.py` 非关键路径，暂不进入 CI。
- 把 `_vendor`、`_tests` 加入 `links.py` / `quotes.py` 的 SKIP，避免扫描上游文件与故意损坏的测试样本。
- `_tools/PATCHES.md` 记录：上游 SHA、补丁列表、每条补丁的理由、对应测试、上游 PR（若提）。
- 上游更新流程：先跑 `_tests/`，再重放补丁；不允许直接覆盖。

### 7.2 脚本清单

| 脚本 | 来源 | 职责 | 关键实现要求 |
|---|---|---|---|
| `links.py` | vendor + 补丁 | 链接/输入路径校验 | 支持 bullet 与**表格单元格**、含空格路径；跳过 `Do NOT load`、`_vendor`、`_tests` |
| `index.py` | vendor | 生成 `_index.md` | 不改；用于 cases/bugs/runs |
| `quotes.py` | vendor + 补丁 | 引文/keep-out 校验 | **Unicode 归一化**（NFKC + `\w`）；中文/日文/俄文负控制测试 |
| `validate.py` | 自研 | frontmatter schema 校验 | ID 格式、必填字段、枚举、状态机合法迁移 |
| `coverage_gate.py` | 自研 | 需求→用例覆盖门禁 | 100% 需求有 case；P0 需求/用例达标；输出计数 |
| `ingest_run.py` | 自研 | CI 产物→run 记录 | 分配 `RUN-*`；复制 JUnit/CSV 到 `evidence/`；写 build/env/commit |
| `check_run.py` | 自研 | 运行记录对账 | 解析 JUnit XML 与 CSV；总数一致；P0 结果齐全 |
| `bug_gate.py` | 自研 | 失败→Bug/豁免门禁 | 每个失败有归属；Bug 字段/状态合法 |
| `report_audit.py` | 自研 | 报告证据审计 | 引用存在、数字复算、P0 齐全、无未链接断言 |

### 7.3 三个必须做对的实现细节

**（1）Unicode 归一化（修 P0）**

```python
import re
import unicodedata

def norm(s: str) -> str:
    s = unicodedata.normalize("NFKC", s).lower()
    s = s.replace("’", "'").replace("'", "")
    s = re.sub(r"[^\w]+", " ", s, flags=re.UNICODE)
    return re.sub(r"\s+", " ", s).strip()
```

验收：中文/日文/俄文/法文的"合法引文"通过；"源文里不存在的引文"必须 fail。

**（2）表格式 Inputs（修 P1）**

在 `## Inputs` 段内，扫描所有非代码围栏行中的反引号路径，而不仅是 `-`/`*` 列表行；遇到 `Do NOT load` 行跳过。表格式：

```markdown
| Source | File |
|---|---|
| Reference | `../../../_shared/voice.md` |
```

验收：表格里放不存在路径必须 fail；含空格路径也要检查。

**（3）`-I` 兼容**

`python -I` 不会把脚本目录加入 `sys.path`。新脚本若共用 `_tools/lib.py`，必须在文件顶部显式：

```python
import sys
from pathlib import Path
sys.path.insert(0, str(Path(__file__).resolve().parent))
```

或者保持每个脚本独立、零共享，避免 `-I` 下的导入失败。

### 7.4 测试与负控制

`_tests/` 使用标准库 `unittest`，至少覆盖：

| 测试 | 输入 | 期望 |
|---|---|---|
| 英文合法引文 | 源文包含 | exit 0 |
| 英文伪造引文 | 源文不包含 | exit 1 |
| 中文合法引文 | 源文包含 | exit 0 |
| 中文伪造引文 | 源文不包含 | **exit 1**（当前 P0 修复的验收） |
| 日文/俄文/法文 | 合法/伪造各一 | 同上 |
| bullet 缺路径 | 不存在 | exit 1 |
| 表格缺路径 | 不存在 | exit 1 |
| 含空格路径 | 存在/不存在 | 分别 0/1 |
| 状态机非法迁移 | 例：`closed → fixed` | exit 1 |
| 报告数字不一致 | total ≠ passed+failed+skipped | exit 1 |

命令：

```bat
python -m unittest discover -s _tests -v
python -I _tools\links.py _tests\fixtures\good
python -I _tools\quotes.py _tests\fixtures\bad
```

### 7.5 CI 集成

| 作业 | 触发 | 内容 | 阻断 |
|---|---|---|---|
| `qa-icm-tools` | 每次 PR | 脚本单测 + fixtures 负控制 | 是 |
| `qa-icm-design` | 周期目录变更 | `links` + `validate` + `coverage_gate` | 是 |
| `test-execution` | 手动/定时 | 真实测试，产出 JUnit + build.json | 是（测试失败） |
| `qa-icm-exec` | 执行后 | 写 run 记录 + `check_run` + `bug_gate` | 是 |
| `qa-icm-report` | 报告变更 | `report_audit` | 是 |
| `qa-icm-audit` | 每周 | 全量 links/validate + 生成 `status.md` | 否（告警） |

原则：CI 不自动修、不自动关 Bug、不自动改报告；只产出证据和门禁结果。

---

## 8. 分阶段实施计划

### Phase 0 — 工具可信化（前置门禁）

**目标**：在搭建任何流程之前，先让"检查器"可信；修复已知 P0/P1，建立测试与 CI。

**工作项**

1. Vendor `icm-architect` 到 `_vendor/icm-architect/`，记录 commit SHA。
2. 打补丁：`quotes.py` Unicode 归一化；`links.py` 表格/空格路径；`PATCHES.md` 记录。
3. 建 `_tests/`（unittest）与 `fixtures/`（中/英/日/俄/法、bullet/table、空格路径、状态机、报告对账）。
4. 建 CI 作业 `qa-icm-tools`。
5. 建 `_tools/validate.py` 的 schema 骨架（字段/枚举/ID）。

**交付物**

- `_vendor/icm-architect/` + `_tools/{links,index,quotes}.py` + `_tools/PATCHES.md`
- `_tests/` + `_tests/fixtures/` + `run_checks.bat`
- `.github/workflows/qa-icm.yml`（或等价 CI 配置）
- `_meta/schema.md` v0.1

**验收标准**

- [ ] `python -m unittest discover -s _tests -v` 全绿，测试数 ≥ 12。
- [ ] 中文伪造引文被 `quotes.py` 判 fail（exit 1），中文合法引文 pass（exit 0）。
- [ ] 表格 Inputs 中不存在的路径被 `links.py` 判 fail（exit 1）。
- [ ] 含空格路径的输入能被正确检查（存在 pass / 不存在 fail）。
- [ ] `links.py` 在 golden fixture 上 0 broken，且无误报。
- [ ] `PATCHES.md` 列出上游 SHA、补丁、理由、测试；`_vendor` 与 `_tools` 一致。
- [ ] CI `qa-icm-tools` 在 PR 上通过。

**退出条件**：QA Lead 签字；无未关闭的 P0 工具缺陷。

---

### Phase 1 — 设计侧 MVP（4 段 + 用例库）

**目标**：用一个真实需求集跑通"需求 → 详设影响分析 → 测试方案 → 用例"，产出可评审的测试设计包，并建立 100% 追溯。

**工作项**

1. 建 `qa-workspace/` 模板：`AGENTS.md`、`CONTEXT.md`、`_shared`、`_templates`、`_meta`、`records/`、`cycles/_template`。
2. 写 4 个阶段的 `CONTEXT.md` 与 `check.md` 模板；`_shared/quality-gates.md`、`test-strategy.md`、`severity.md`。
3. 开发 `validate.py` v1（需求/用例/方案字段）。
4. 开发 `coverage_gate.py` v1（需求→用例）。
5. 选一个真实功能作为 `CYCLE-001`，走完 01–04 + 07 草稿（报告只写范围/方法/覆盖，不写执行结论）。
6. 做一次冷启动 walk test，记录到 `cycles/CYCLE-001/walktest.md`。

**交付物**

- 可复制的 `qa-workspace/` 模板
- `cycles/CYCLE-001/01..04` + `07_report` 草稿
- `records/cases/` 首批用例 + `_index.md`
- `validate.py`、`coverage_gate.py`
- `walktest.md`、评审记录

**验收标准**

- [ ] `validate.py cycles/CYCLE-001` exit 0；所有必填字段/枚举/ID 合法。
- [ ] `coverage_gate.py cycles/CYCLE-001` exit 0，输出：需求覆盖率 100%、P0 需求覆盖 100%、P0 用例覆盖 100%。
- [ ] `links.py .` 0 broken；`_index.md` 由脚本生成，无手改。
- [ ] 01–04 每个阶段都有 `check.md`，首行 `pass`，含评审人/日期/证据。
- [ ] 至少 3 条用例被同行逐条评审，记录在 `check.md` 或评审记录。
- [ ] 冷启动 walk test：2 名独立评审者能在 ≤2 次读取内从 `AGENTS.md` 找到任一需求的用例；记录通过。
- [ ] `07_report` 草稿不含执行结论/通过率；只含范围、方法、覆盖、风险。
- [ ] 模板可复制：用 `cycles/_template` 新建 `CYCLE-002` 空周期，`links.py` 通过。

**退出条件**：QA Lead + Dev Lead 评审通过；模板冻结 v1；批准进入 Phase 2。

---

### Phase 2 — 执行/缺陷/报告闭环

**目标**：把一次真实运行（CI 或手工）接进来，完成"执行汇总 → Bug 分诊 → 测试报告 → 回归关闭"的闭环，报告每个数字可复算。

**工作项**

1. 建 `records/runs/` schema 与 `ingest_run.py`（CI/手工产物 → `run.md` + `evidence/`）。
2. 开发 `check_run.py`（JUnit XML + CSV；总数对账；P0 覆盖）。
3. 开发 `bug_gate.py`（失败→Bug/豁免；Bug 字段/状态校验）。
4. 开发 `report_audit.py`（引用存在、数字复算、P0 齐全、无未链接断言）。
5. 写 `05_execution`、`06_bug_triage`、`07_report` 的契约与模板。
6. 在 `CYCLE-001` 上接入一次真实运行：JUnit 或 `results.csv`、构建号/版本、环境；跑 `05`、`06`、`07`。
7. 选一个 Bug 做完整回归：fixed → 新 run → verified → closed。

**交付物**

- `records/runs/RUN-*` + `evidence/`
- `cycles/CYCLE-001/05_execution/execution-summary.md`
- `cycles/CYCLE-001/06_bug_triage/triage.md` + `records/bugs/BUG-*`
- `cycles/CYCLE-001/07_report/test-report.md`（final）
- `ingest_run.py`、`check_run.py`、`bug_gate.py`、`report_audit.py`
- CI 作业 `test-execution` + `qa-icm-exec` + `qa-icm-report`

**验收标准**

- [ ] `check_run.py records/runs/RUN-...` exit 0；total/passed/failed/skipped 与 JUnit 或 `results.csv` **逐项一致**。
- [ ] 100% P0 用例有结果；0 条"未映射到用例"的失败（或全部进 `unmapped.md` 并有人签字）。
- [ ] 100% 失败有 `BUG-*` 或 `_meta/waivers.md` 批准豁免；`bug_gate.py` exit 0。
- [ ] 每个 Bug 引用 `case` 与 `run`；状态迁移合法；`jira:` 存在时与 Jira 状态一致。
- [ ] `report_audit.py cycles/CYCLE-001/07_report` exit 0；报告数字可由 run+bugs 复算；无未链接断言。
- [ ] 报告明确列出：范围、运行、缺陷、结论、未覆盖/风险；无"全部通过"但无证据的表述。
- [ ] 回归闭环：一个 Bug 从 `fixed` → 新 `RUN-*` → `verified` → `closed`，证据链完整。
- [ ] CI 作业（或等价执行脚本）在真实运行上产出 JUnit/CSV 与 run 记录；失败时 `qa-icm-exec` 阻断。

**退出条件**：QA Lead + Dev Lead 签字；试点周期关闭；批准进入 Phase 3。

---

### Phase 3 — 可复制与治理

**目标**：不依赖作者也能重复跑；建立影响分析、状态汇总、审计与上游同步机制。

**工作项**

1. 用同一模板完成 `CYCLE-002`、`CYCLE-003`，由非作者操作；记录阻塞点并修模板。
2. 为 Top 3 核心模块建 `map/` System map（objects/processes/effects），接到 `02_design_analysis`。
3. 加 `status.md` 生成脚本：从 records/cycles 汇总覆盖率、通过率、未关闭 Bug；不做实时看板。
4. 写 runbook + 一次培训/走查；新操作者独立完成一个空周期。
5. 向上游提交 Unicode/表格补丁 PR，或维护 fork + `PATCHES.md`；演练一次上游升级。
6. 建立季度审计：随机 10% 用例/报告/缺陷，检查证据与追溯。

**交付物**

- `cycles/CYCLE-002`、`CYCLE-003` 完整周期
- `map/` System map + 3 个"改动影响"问答样例
- `status.md` 生成脚本 + 样例
- runbook、培训记录、新操作者 dry-run 记录
- 上游 PR 链接或 fork 同步说明
- 季度审计清单与首份审计报告

**验收标准**

- [ ] 2 个周期由非作者独立完成，0 次作者介入；所有门禁通过。
- [ ] System map 覆盖 Top 3 模块；3 个"改 X 会碰到什么"问题能在 ≤2 次读取内回答；0 个 ghost 被当作 live 实现。
- [ ] `status.md` 由脚本生成，数字与 records 一致；无手改。
- [ ] 10% 抽样审计：0 条无证据结论、0 条断链、100% `check.md` 存在且 pass。
- [ ] 上游升级演练：新 commit + 重放补丁 + 测试全绿；`PATCHES.md` 更新。
- [ ] 新操作者按 runbook 完成一个空周期，walk test 通过。
- [ ] 模板无空阶段/空书架；每个 cycle 只保留实际使用的目录。

**退出条件**：Owner 接受运营；季度审计排期；进入常态运行。

---

## 9. 全局验收标准与度量

### 9.1 Definition of Done（每个周期）

- [ ] 01–07 中实际使用的阶段都有 `CONTEXT.md` + `check.md`（pass + 人/日期/证据）。
- [ ] `links.py` 0 broken；`validate.py` 0 error。
- [ ] 需求覆盖率 100%；P0 需求/用例覆盖 100%。
- [ ] 100% 失败有用例映射；100% 失败有 Bug 或批准豁免。
- [ ] 报告数字可由 `source_runs` / `source_bugs` 复算；0 条无证据结论。
- [ ] 所有记录在 `records/` 或 `cycles/` 有唯一家；无重复状态表。
- [ ] 无密钥/客户敏感信息进入证据；脱敏规则见 `_shared/security.md`。
- [ ] 冷启动 walk test 通过（≤2 次读取定位）。

### 9.2 度量

| 指标 | 定义 | 目标 |
|---|---|---|
| 需求覆盖率 | 有 ≥1 用例的 `REQ-*` / 全部 `REQ-*` | 100% |
| P0 结果覆盖 | 有运行结果的 P0 用例 / 全部 P0 用例 | 100% |
| 失败分诊率 | 有 Bug/豁免的失败 / 全部失败 | 100% |
| 断链数 | `links.py` broken | 0 |
| 无证据结论率 | 抽样中无 run/bug/case 链接的结论 / 抽样结论 | 0 |
| 评审返工率 | 评审未通过退回的用例 / 提交评审的用例 | 建立基线；3 个周期后下降 50% |
| 逃逸缺陷 | 发布后发现的 S1/S2 / 周期 | 逐周期复盘，趋势下降 |

> 不承诺日历时间；以"周期"为节奏，以门禁为退出条件。

### 9.3 审计抽样

- 每周期随机抽 10% 用例（至少 5 条）核对：步骤可执行、预期可判定、追溯正确。
- 每份报告抽 3 条结论核对：数字来源、Bug 状态、范围一致性。
- 审计结果写 `cycles/<id>/audit.md`；发现问题回流模板/培训，不直接改历史记录。

---

## 10. 风险与应对

| 级别 | 风险 | 触发信号 | 应对 |
|---|---|---|---|
| **P0** | `quotes.py` 对中文仍假绿 | 中文伪造引文通过 | Phase 0 修 Unicode + 负控制测试；修好前禁用引文门禁 |
| **P0** | 检查器无测试，回归无人知 | 脚本改动后行为变化 | Phase 0 建 unittest + CI；任何脚本改动必须带测试 |
| **P1** | Agent 不按契约读/写 | 阶段产物缺段、路径不存在 | `validate.py` + `links.py` + `check.md`；冷启动 walk test |
| **P1** | 过度结构化 | 空阶段、空书架、没人看的字段 | MVP 4 段；每周期只建实际用到的目录；季度清理 |
| **P1** | 执行结果与报告对不上 | 报告数字 > CI 证据 | `check_run.py` + `report_audit.py` 阻断；先对账再写结论 |
| **P1** | Bug 双写（Jira + ICM）漂移 | 两边状态不一致 | 指定唯一事实源；ICM 只镜像 + 链接；`check.md` 注明 |
| **P1** | 上游单作者/停更 | 无新 commit、issue 不响应 | Vendor 固定 commit + 自有 fork + `PATCHES.md`；不自动升级 |
| **P2** | Flaky 测试污染结论 | 同用例跨 run 结果不稳 | run 记录加 `flaky` 标记；CI 重试策略；报告单列"不稳定" |
| **P2** | `viz.html` XSS/CDN | 映射外部内容 | 非关键路径；本地化 cytoscape/marked + sanitize；不在 CI 用 |
| **P2** | 证据含密钥/客户数据 | 日志/截图泄露 | `_shared/security.md`；提交前 secret scan；证据脱敏 |
| **P2** | 记录膨胀、上下文超预算 | 单阶段读取 > 8k tokens | 每周期归档；`index.py` 摘要；只读当前周期 + 相关记录 |

---

## 11. 运营与变更

### 11.1 评审节奏

- 每个周期：01/02/03/04 各一次评审；05/06/07 各一次对账评审。
- 每周：`qa-icm-audit` 跑全量链接/校验，生成 `status.md`；不阻断，只告警。
- 每季度：10% 抽样审计 + 模板复盘 + 上游同步演练。

### 11.2 变更控制

- `_templates` / `_tools` / `_meta/schema.md` 变更走 PR；必须带测试与迁移说明。
- 已关闭周期的记录不修改；需要更正时新增 `CORRECTION-*` 记录并链接原记录。
- 上游升级：先跑 `_tests/` → 重放补丁 → 跑一个空周期 → 再合并；失败则回退 vendor commit。

### 11.3 明确不做

- 不做测试管理平台替代品；不做实时看板；不做自动修 Bug/自动关单；不做并行调度；不做环境/数据编排。
- 不把 `viz.html` 作为交付物；它只是本地观察工具。

---

## 12. 附录

### A. `05_execution` 契约样例

```markdown
# 05_execution - turn one run into an auditable record

One job: reconcile one test run against the cases and the plan.

## Inputs
- Working (this run): `../../../records/runs/RUN-20261208-01/evidence/junit.xml`
- Working (this run): `../../../records/runs/RUN-20261208-01/run.md`
- Reference (every run): `../../../_shared/environments.md`
- Reference (every run): `../../../_shared/quality-gates.md`

Do NOT load: other cycles' outputs, the whole `records/cases/` shelf, raw CI logs.

## Process
1. If the run record or JUnit is missing, stop and name it.
2. Run `python _tools/check_run.py records/runs/RUN-20261208-01`.
3. If totals disagree, stop; do not write a summary.
4. Map every failure to a `TC-*`; unmapped failures go to `unmapped.md`.
5. Write counts, P0 coverage, failures, and evidence links.

## Outputs
- `execution-summary.md` -> `output/`
- `unmapped.md` -> `output/` (only if needed)

## Check
`python _tools/check_run.py records/runs/RUN-20261208-01` exits 0
and `python _tools/coverage_gate.py cycles/CYCLE-001` exits 0.
A person confirms every failure has a case ID or an entry in `unmapped.md`.
```

### B. 命令清单

```bat
:: 工具自测
python -m unittest discover -s _tests -v

:: 链接 / 索引
python -I _tools\links.py .
python -I _tools\index.py records\cases
python -I _tools\index.py records\bugs

:: 结构 / 覆盖
python -I _tools\validate.py cycles\CYCLE-001
python -I _tools\coverage_gate.py cycles\CYCLE-001

:: 执行对账 / 缺陷 / 报告
python -I _tools\check_run.py records\runs\RUN-20261208-01
python -I _tools\bug_gate.py cycles\CYCLE-001
python -I _tools\report_audit.py cycles\CYCLE-001\07_report
```

### C. 交付物清单

| 交付物 | 阶段 | 验收 |
|---|---|---|
| `qa-workspace/` 模板 | P1 | 可用 `cycles/_template` 新建周期并通过 links |
| `_tools/` 补丁版 3 脚本 | P0 | 单测 + 负控制全绿 |
| `validate.py` / `coverage_gate.py` | P1 | 试点周期 100% 覆盖 |
| `ingest_run.py` / `check_run.py` / `bug_gate.py` / `report_audit.py` | P2 | 真实 run 对账 + 报告审计通过 |
| `cycles/CYCLE-001` 完整周期 | P1–P2 | 所有门禁 + 评审签字 |
| `map/` System map | P3 | 3 个影响问答 + 0 ghost |
| `status.md` 生成脚本 | P3 | 数字与 records 一致 |
| runbook / 培训 | P3 | 新操作者独立完成空周期 |
| 上游 PR / fork 说明 | P3 | 升级演练通过 |

### D. 与调研报告的对应

| 调研结论 | 本方案落点 |
|---|---|
| ICM 适合顺序/可审/重复工作 | §1.2、§4.2 |
| 执行/Bug 应交给 CI/Jira | §2.1、§3、§6.3 |
| `quotes.py` CJK 假绿 | §7.3（1）、Phase 0 验收 |
| `links.py` 漏表格 Inputs | §7.3（2）、Phase 0 验收 |
| 无示例/无测试/无 CI | Phase 0 测试、Phase 1 试点即示例 |
| 单作者/无版本 | §7.1 vendor + `PATCHES.md` |
| `viz` XSS/CDN | §10 P2；非关键路径 |
| 过度结构化风险 | §1.4、Phase 1 MVP 4 段 |

---

**最终判断**：这套方案把 ICM 用在它真正擅长的地方——**把测试设计与证据变成可审、可追溯、可交接的文件**；把执行和缺陷状态留给 CI/Jira。只要 Phase 0 的工具修复和测试做到位，后续每个阶段的验收都可以用命令和证据说话，而不是靠"agent 说完成了"。