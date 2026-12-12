# Claude Code 13 项内置工具覆盖核对（2026-12-08）

> 核对清单：Read / Write / Edit / Glob / Grep / NotebookEdit / Bash / BashOutput / KillShell / WebFetch / WebSearch / Task / TodoWrite
> 核对方式：`BuiltinTools` / `AgentFactoryTools` / `ToolRoutingCatalog` / `SearchTools` / `TodoTools` / `TaskTools` / `AgentFactory` 的真实注册点，排除 bin/obj 与注释。
> 判据：**看能力，不只看名字**——TestStudio 大量工具用不同命名与不同拆分方式。

---

## 0. 结论

**13 项里：11 项有等价能力（其中 3 项只是名字/拆分不同），2 项确实缺失。**

| 状态 | 工具 |
|---|---|
| ✅ 直接等价 | Glob、Grep、Bash、WebSearch、Task、TodoWrite |
| ◐ 有等价能力但形态不同 | Read、Write、Edit、WebFetch |
| ⚠ 真实缺口 | **NotebookEdit**、**BashOutput + KillShell**（后台 shell 会话控制） |

一句话：**基础文件/搜索/命令/待办/任务/联网都已覆盖；缺的是"Notebook 单元格编辑"和"后台 shell 会话的输出读取与终止"这两组能力。**

---

## 1. 逐项核对表

| # | Claude Code 工具 | TestStudio 对应 | 状态 | 精确落点 / 差异 |
|---|---|---|---|---|
| 1 | **Read** | `ReadFile`（工作区，分类目录）+ `ReadExternalFile`（绝对路径，需审批） | ◐ | `BuiltinTools.cs:2730` / `:2812`；注册 `AgentFactoryTools.cs:63,90`。**差异**：ReadFile 要 `category` 参数且限文本类后缀（.json/.md/.py/...），不能读任意二进制；工作区外必须 `ReadExternalFile` 且每次弹审批。支持批量 `paths`（≤8）、`offset` 续读、`tail` 日志——比 CC 的 Read 更结构化 |
| 2 | **Write** | `CreateFile`（分类目录，需审批）+ `WriteJsonFile` + `CreateProductVersion` | ◐ | `BuiltinTools.cs:2708` / `:1895`；注册 `AgentFactoryTools.cs:151,168`。**差异**：`category` 必填（限定 `FolderCategory` 白名单），不是任意路径覆盖写；无"直接写绝对路径"工具 |
| 3 | **Edit** | ❌ 无独立 EditFile；靠 `CreateFile(append=)` 追加 + `RunPythonSandbox`/`RunScript` 改文件 + `SosModify` | ◐ | `grep -iw EditFile/ReplaceInFile` 全仓 **0 命中**。**差异**：编辑现有工作区文件没有"精确字符串替换"工具；覆盖了但手段曲折（走脚本或整文件覆盖），且会触发审批。这是能力等价但工程体验差的一项 |
| 4 | **Glob** | `SearchFiles(searchContent=false)` | ✅ | `SearchTools.cs:87`，注册 `AgentFactory.cs:1232`；ripgrep 文件名通配，`glob` 参数支持 `*.cs;*.md` 多模式 |
| 5 | **Grep** | `SearchFiles(searchContent=true)` | ✅ | 同一工具，`pattern` 支持正则，返回 `路径:行号:内容`，`maxHits` 上限 300。Glob+Grep 合一，能力等价 |
| 6 | **NotebookEdit** | ❌ 无 | ⚠ | `grep -i notebook` 源码 **0 命中**。jupyter notebook 单元格编辑完全没有 |
| 7 | **Bash** | `RunShellCommand`（ ApprovalRequired）+ `run_shell`（持久、`LocalShellExecutor`）+ `RunInTerminal` + `RunScript` + `RunPythonSandbox` | ✅ | `BuiltinTools.cs:1866/1186/1822/2377`；`LocalShellExecutor` 来自 `Microsoft.Agents.AI.Tools.Shell`，`AgentFactory.cs:1373` 装配。能力比 CC 的 Bash 更丰富（持久会话 + 沙箱 + 脚本） |
| 8 | **BashOutput** | ❌ 无独立工具 | ⚠ | 0 命中。持久 shell 是**单会话同步调用**，没有"后台会话 ID → 读输出"的 API。CC 的 `Bash(run_in_background=true)` + `BashOutput` 多会话模型不存在 |
| 9 | **KillShell** | ❌ 无独立工具 | ⚠ | 0 命中。能取消当前 run（`cts`）与 `StopTestExecution`，但没有按 shell_id 终止后台会话的工具 |
| 10 | **WebFetch** | `ReadUrl`（`WebTools.cs:141`） | ◐ | 注册 `AgentFactoryTools.cs:99`。**差异**：名字不同、能力等价（抓 URL 转文本）；CC 的 WebFetch 有 prompt 式提炼，TestStudio 是原样读取 + 后续模型处理 |
| 11 | **WebSearch** | `WebSearch`（`WebTools.cs:87`） | ✅ | ApprovalRequired 注册 `AgentFactoryTools.cs:98`，搜索引擎实现齐备 |
| 12 | **Task** | `TaskBegin` / `TaskUpdate` / `TaskList`（`TaskTools.cs`，落盘 `TaskStateStore`） | ✅ | 注册 `AgentFactoryTools.cs:76-78`。**差异**：CC 的 Task 是子 Agent 委派；TestStudio 的 Task 是**多步骤长任务记账**（重启可恢复、步骤状态/产物/失败码）。子 Agent 委派另有 `SubAgentTools.RunSubAgent`。两者分工不同但都覆盖 |
| 13 | **TodoWrite** | `TodoWrite` + `TodoRead`（`TodoTools.cs`） | ✅ | `AgentFactory.cs:1528` 真实挂载；`ChatPanelViewModel.cs:2693` 也注册给旧路径 |

---

## 2. 三个需要展开的差异

### 2.1 文件工具是"分类目录制"，不是"任意路径制"

Claude Code 的 Read/Write/Edit 接受任意绝对路径。TestStudio 的设计是：

- **工作区内**：`ReadFile(category, path)` / `CreateFile(category, path)` —— `category` 必填且限定 `FolderCategory` 枚举（TestPlans/TestCases/...），路径不能越界。
- **工作区外**：只有 `ReadExternalFile(绝对路径)`，且**每次调用都需用户批准**（与 `run_shell` 同档），后缀限文本类、单文件 ≤ 2MB。
- **写入工作区外**：没有直接工具（可经 shell/sandbox 间接实现，同样受审批）。

这不是"缺失"，是**有意的安全边界**——与数据根白名单、`StorageService`、文件历史审批Gate 一脉相承。不要为了对齐 CC 而拆掉。

### 2.2 Edit 是体验缺口，不是能力缺口

没有 `EditFile`/`ReplaceInFile` 工具，但有 `CreateFile(append=)`、`WriteJsonFile`、`RunPythonSandbox` 等路径可以改文件。代价是：
- 精确替换字符串要走脚本或整文件覆盖；
- 整文件覆盖触发审批 + FileHistory 留底（这本身是好事）；
- 模型不会像 CC 那样"局部 patch"，容易重写整个文件。

**若要补**，最小形态是加一个 `EditFile(category, path, oldText, newText, replaceAll)`：校验唯一匹配、复用审批与 FileHistoryCapture，不碰分类目录边界。成本低、收益明确。

### 2.3 BashOutput / KillShell 是真正的机制缺口

CC 的模型：`Bash(run_in_background=true)` 返回 `shell_id` → `BashOutput(shell_id)` 轮询输出 → `KillShell(shell_id)` 终止。TestStudio 的 `LocalShellExecutor` 是**一个有状态进程、单次同步调用**：
- 能连续 `cd`、保环境、多轮复用（AgentFactory.cs:1373）；
- 一次命令跑完才返回，超时靠 `CancellationTokenSource`；
- 没有 shell_id 枚举、没有后台启动/输出拉取/按 id 终止三件套。

这与本项目"后台作业"体系（`BackgroundJobService` + `SearchTools.CheckBackgroundJob`）是两条平行轨道：前者是 shell 会话，后者是产品级后台任务。**若要补**，应先决定是给 `LocalShellExecutor` 加会话 ID 管理，还是统一到 `BackgroundJobService`——不要两套并存。

NotebookEdit 则是独立的小缺口（jupyter 单元格编辑），优先级取决于是否有 notebook 使用场景。

---

## 3. 与"内核可换"方向的关联

本次核对同时印证了 `kernel-decoupling-design` 的判断：工具层（L1 能力层）几乎全部以 `AIFunction` 形式注册在 MEAI 抽象上，**不绑 MAF**。因此：

- 补齐 Edit / BashOutput / KillShell / NotebookEdit 是纯 L1 增量，不碰内核；
- 工具形态差异（分类目录、审批包装）由 `HookAIFunction` + `ApprovalRequiredAIFunction` 统一处理，换内核时自动继承；
- "补齐 CC 工具名"不应成为目标——目标是覆盖其**能力语义**并保留本仓安全边界。

---

## 4. 建议优先级

| 优先级 | 项 | 成本 | 判据 |
|---|---|---|---|
| P0 | `EditFile`（精确替换） | 低 | 唯一匹配校验 + 复用审批/FileHistory + 不动分类目录边界 |
| P1 | 后台 shell 三件套 | 中 | 先定"并入 BackgroundJobService"还是"给 LocalShellExecutor 加会话管理"，二选一 |
| P2 | NotebookEdit | 低 | 仅在有 .ipynb 场景时做；否则明确"不支持"即可 |

不建议：为对齐 CC 而拆掉分类目录限制或 `ReadExternalFile` 审批——那是本仓安全模型的一部分。

---

## 5. 一句话收尾

**11/13 已覆盖或等价；真缺口只有 NotebookEdit 与后台 shell 会话控制（BashOutput/KillShell）；Edit 是体验缺口，补一个精确替换工具即可。**
