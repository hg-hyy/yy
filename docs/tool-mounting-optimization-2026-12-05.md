# 工具挂载优化：条件常驻 + FindTools 详情分级（2026-12-05）

- 背景：实测每轮输入 13,148 token，其中**工具 schema 3,540（26.9%）**；常驻工具 32 个。
  11-22 的旧结论"砍工具省不了多少（16%）"已失效（11-29 把 `kb_http_*` 四件升为常驻）。
- 目标：在不破坏"最需要时一定在"的前提下，把常驻集降下来。

## 1. 改了什么

### 1.1 条件常驻（`ToolRoutingCatalog.ConditionalGroups`）

把 10 个工具从 `AlwaysOn` 移到**按客观状态求值**的条件组：

| 条件 | 工具 | 判据（客观状态） |
|---|---|---|
| `goal` | GoalStatus / GoalComplete / GoalBlocked | `AgentGoalStore.Load(sessionId)` 有 Objective |
| `task` | TaskUpdate / TaskList | `TaskStateStore.ListRecent` 有本会话 Pending/Running |
| `notes` | ReadContextNote / SearchContextNotes | `ContextNoteStore.Index(sessionId,1)` 非空 |
| `kb` | kb_http_search / read / verify | `<数据根>/KnowledgeBase` 目录存在 |

入口工具（GoalBegin / TaskBegin / ListContextNotes / kb_http_capabilities）**保持常驻** ——
否则模型不知道有这项能力。

实现要点：
- `ToolRoutingState.ConditionalTools`（`Func<IReadOnlyCollection<string>>`），求值结果并入
  `allowed`，输出顺序仍按 `_allTools` 原序 ⇒ 前缀缓存不受影响。
- 求值带 **3 秒缓存**（一次对话会走十几次 Route，而求值要读 goal/task/notes 三类文件）；
  **换委托立刻失效缓存**（否则装配后重设/单测连续改会拿到旧值）。
- 条件常驻与 `AlwaysOn` 一样**不占 `MaxMounted` 名额**（否则会把按需组挤出去）。
- 所有状态读取包 `try/catch`：读失败 = 本轮不挂，绝不阻断路由。

### 1.2 FindTools 详情分级

新增 `detail` 参数（对齐 Anthropic `search_tools` / OpenAI `tool_search` 的 detail level）：

- `name`：只回名字（最省）
- `brief`：名字 + 一句话（默认，原行为）
- `full`：名字 + 完整说明

三档都**不加载 schema** —— 真正进上下文的 schema 只能由 `RequestTools` 触发，
所以这里给多长都不会变成每轮常驻成本。收集阶段改为保留原始描述（原来提前 `OneLine`，
`full` 无从取）。

## 2. 实测对比（同探针、同句子、各用新会话）

| 档位 | 改前 | 改后 | 变化 |
|---|---|---|---|
| 全量（默认） | 13,148 | **12,180** | **−968（−7.4%）** |
| `X-Toolset: minimal` | 9,608 | 9,482 | −126 |
| `X-Toolset: noskills` | 7,928 | 7,802 | −126 |
| 工具 schema（全量−minimal） | 3,540（26.9%） | **2,698（22.1%）** | **−842（−23.8%）** |
| 实际挂载数 | 45/162 | **38/162** | −7 |

`minimal/noskills` 各 −126 = AlwaysOn 减少的 7 个在缩减档里也生效（×~18 token）。

## 3. 一个额外发现（下一个靶子）

**改前挂载 45，但常驻只有 32** —— 差额 13 个来自 `Select` 的兜底分支：

> 非 AIFunction 与**目录未收录**的名字一律常挂

这 13 个是"隐性常驻"：`ToolRoutingCatalog.AllKnownNames()` 漏收录它们，于是每轮都被
兜底挂上，既不受 `MaxMounted` 约束、也不在评审视野里。**比 32 个常驻更难发现**。
下一步应先补齐这 13 个的收录（或把"未收录 ⇒ 常挂"改成"未收录 ⇒ 首次按需 + 记日志"）。

## 4. 验证

| 项 | 结果 |
|---|---|
| `build.bat -strict`（`-t:Rebuild`，分析器全开） | **0 warning / 0 error**（56.8s） |
| `ToolRoutingTests` | **21/21**（+2：条件常驻行为、AlwaysOn 总量上限 24） |
| `ToolRoutingMonotonicTests` / `ToolDiscoveryTests` | 7/7、13/13 |
| `verify-tool-routing-coverage` | **26 PASS / 0 FAIL** |
| `verify-ag-ui` / `verify-a2a` | 45/0、20/0 |
| 全量单测 | 3013 条 / 35 失败 —— 与改动前同一批并行冲突（Prism/socket/外部服务），**无新增** |

新增的 `AlwaysOn_HasBudgetCeiling` 是**防回潮闸门**：常驻集 ≤ 24，且条件组里的名字
不得再出现在 `AlwaysOn`（否则等于没移出）。以后新增常驻必须显式改这个数字并在评审里解释。

## 5. 未做与后续

- ~~**13 个漏收录工具**：见 §3~~ → 已做，见 §6。
- **知识库条件偏宽**：当前判据是"目录存在"，所以有 KB 的部署只省 7 个（32→25）。
  收紧为"库里有文档"可再省 3 个，但要先确认"空库时模型仍能建库"的路径。
- **描述瘦身/英文**：实测收益约 0.3–0.5k/轮（工具 schema 里描述部分约 2.1k，中文占一半），
  优先级低于"补漏收录"。

## 6. 第二步：收编隐性常驻（同日完成）

### 6.1 先让它们可见

`ToolRoutingState` 新增 `LastUncatalogued`，路由日志改成：

```
[工具路由] 挂载 38/162 个工具 | 命中组 (核心) | 未收录常挂 10 个：RenderUiCard,clean_logs,...
```

第一次跑就拿到了完整名单（10 个，均为**低频域工具**）：

| 工具 | 域 | 归类 |
|---|---|---|
| SearchUser / GetDepartmentStructure / GetUserDepartmentMapping / CreateSchedule | 企业微信 | 新建 `RouteWeCom` 组（词：企业微信/企微/组织架构/部门/通讯录/同事/wecom） |
| ReadMentalModels / RefreshMentalModels / ScanRepeatedQuestions | 心理模型 | 并入 `RouteMemory`（词表已覆盖"记忆"） |
| RenderUiCard / clean_logs / clean_test_result | 展示/清理 | 并入 `RouteGeneral`（"生成/执行/日志"已覆盖） |

代价：`Groups` 29 → 30、`AllIntents` 65 → 66，两处计数断言同步更新。

### 6.2 三档复测（同探针、同句子、各用新会话）

| 档位 | 改前 | 条件常驻后 | **补收录后** | 累计变化 |
|---|---|---|---|---|
| 全量 | 13,148 | 12,180 | **11,146** | **−2,002（−15.2%）** |
| `minimal` | 9,608 | 9,482 | 9,230 | −378 |
| `noskills` | 7,928 | 7,802 | 7,550 | −378 |
| 工具 schema | 3,540（26.9%） | 2,698（22.1%） | **1,916（17.2%）** | **−1,624（−45.9%）** |
| 挂载数 | 45/162 | 38/162 | **28/162** | −17 |
| 未收录常挂 | 10 | 10 | **0** | −10 |

工具面占比从 **26.9% → 17.2%**，每轮省 2,002 token。

### 6.3 验证

| 项 | 结果 |
|---|---|
| `build.bat -strict` | **0 warning / 0 error**（1:37） |
| `IntentLexiconTests` | 14/14（组数 30、意图数 66） |
| `ToolRoutingTests` / `ToolDiscoveryTests` | 21/21、13/13 |
| `verify-tool-routing-coverage` | 26/0 |
| `verify-ag-ui` | 45/0 |
| 全量单测 | 3013 / 35 失败（同一批并行冲突，无新增） |

### 6.4 剩余空间

- **描述瘦身**：见 §7 —— 做了 A/B，结论是**不做**。
- **kb 条件收紧**：见 §5。
- **`RouteGeneral` 里的 3 个**：仍属"半常驻"（通用执行组触发词很广），
  如果后续实测发现它们几乎每轮都在，可单独成组。

## 7. 第三步：描述瘦身/英文（A/B 后决定不做）

### 7.1 先量化

100 个带描述的工具、合计 7,961 字符（中文约 40%）。最贵的五个：

| 工具 | 字符 | 中文 | 是否高频挂载 |
|---|---|---|---|
| RunShellCommand | 306 | 109 | 是（`RouteGeneral`/`RouteCommand` 几乎每轮命中） |
| RunScript | 289 | 117 | 是 |
| RunPerformanceTest | 249 | 133 | 否（仅"性能"类词） |
| CreateSkill | 230 | 103 | 否 |
| RemoteHostAdd | 230 | 87 | 否 |

反直觉的一点：**常驻 28 个的描述并不长**（最长的 ReadFile 185），
贵的是"命中通用执行组就一起挂上"的那批。

### 7.2 A/B 实测

把最贵的 6 个工具（RunShellCommand / RunScript / RunPerformanceTest / ReadFile /
ListLogs / SummarizeTree）改成英文，**保留全部约束与真实中文示例**，然后用同一句话对比：

| 版本 | 问题 | 挂载 | 输入 token |
|---|---|---|---|
| 英文（6 个改写） | 帮我分析一下这句话的意思：今天天气不错 | 51/162 | **15,925** |
| 中文（原文） | 同上 | 51/162 | 16,032 |
| 差异 | | | **−107（−0.67%）** |

另一组（"只回复两个字：收到"，只挂 28 个）：11,146 → 11,133（−13），
因为该问题只挂到 2 个被改工具。

### 7.3 结论

**不做。** 依据：

1. **中文 tokenizer 对中文的压缩率高于英文**（GLM/DeepSeek 系模型，中文约 0.6–1.2 token/字，
   英文约 0.25 token/字符）。逐条翻译后字符数反而增加 437，token 只降 0.67%。
2. 每个工具平均只省约 36 token；全量 51 个挂载工具才约 1.8k，但要改 150+ 处描述。
3. 风险不对称：**丢一条约束 = 模型用错参数 = 多一轮试错（约 11k）**，
   收益远小于风险。
4. 中英混杂还会让描述风格不一致，后续维护要双语考虑。

已 `git checkout` 回滚，保持中文描述。

### 7.4 真正的杠杆在哪

- **挂载数量**：已做（§1/§6），累计 −2,002。
- **`RouteGeneral` 触发词过宽**：见 §8，已做。

## 8. 第四步：通用执行组触发词收缩（50 → 33）

### 8.1 删了什么

`RouteGeneral` 从 50 词收到 33 词，删掉 17 个"不含执行信息"的词：

| 档 | 词 | 理由 |
|---|---|---|
| A 中文虚词（8） | 帮我 / 请 / 查一下 / 搜一下 / 对比 / 统计 / 计算 / 优化 | 客套、口语填充、泛动词；执行类请求另有实体词 |
| B 英文单字（9） | fix / build / run / check / read / write / file / code / test | 与中文实体词重复；且是**子串匹配**（file 命中 profile、code 命中 encode、test 命中 latest） |

**C 档（分析 / 检查）按用户决定保留** —— 它们常与实体词同现（"分析日志"），单独删收益小、误伤面大。

保留判据：词本身能指示"要动手"或"动什么"，且没有其他组能替代。两个特例：
- `测试` 不能删：`RouteTestRun` 只认「执行用例/跑用例/测试进度」，不认「测试一下这个接口」；
- `处理` 不能删：它是"要动手"的信号（"处理一下这个 bug"）。

### 8.2 实测（同问题、单轮、改前/改后）

| 问题 | 改前 | 改后 | 变化 |
|---|---|---|---|
| 请帮我看看这个（纯客套，无实体词） | 51 个挂载 / **15,665** | 28 个挂载 / **11,239** | **−4,426（−28.3%）** |
| 帮我读一下这个项目的配置文件（有实体词） | 51 个挂载 | 51 个挂载 | **不变（未误伤）** |

收益比预估（1.3–1.5k）大，因为 51 个挂载里含 `GenerateTestPlan`、`RunPerformanceTest`
这类"参数多、schema 大"的工具，单个就有数百 token。

### 8.3 风险与边界

- 真正的漏网是**纯英文提问**（"fix the build"）：删英文单字后不命中任何组，只能靠常驻的
  `FindTools` 兜底。这类请求占比低。→ 已补实体词，见 §9。
- "帮我处理一下这个 bug" 仍命中（`处理` 保留）；"看看这段代码"仍命中（`代码`）。
- 如果后续发现某些场景"该挂却没挂"，优先**加实体词**（如 `bug`、`报错`），
  而不是把客套词加回来 —— 客套词对判据没有信息量。

### 8.4 四步累计

| 场景 | 最初 | 现在 | 变化 |
|---|---|---|---|
| 纯问答（"只回复两个字：收到"） | 13,148 | **11,146** | **−15.2%** |
| 纯客套咨询（"请帮我看看这个"） | 15,665 | **11,239** | **−28.3%** |
| 执行类（"读配置文件"） | 51 挂载 | 51 挂载 | 不变（正确） |
| 工具 schema（问答场景） | 3,540（26.9%） | **1,916（17.2%）** | **−45.9%** |

### 8.5 验证

| 项 | 结果 |
|---|---|
| `build.bat -strict` | 0 warning / 0 error（1:39） |
| `IntentLexiconTests` / `ToolRoutingTests` / `ToolDiscoveryTests` | 14/14、21/21、13/13 |
| `verify-tool-routing-coverage` / `verify-ag-ui` | 26/0、45/0 |
| 全量单测 | 3013 / 35 失败（同一批并行冲突，无新增） |

## 9. 第五步：补实体词（排障场景）

### 9.1 加了什么

`RouteGeneral` 追加 7 个"明确指向运行故障"的词：

```
bug / 报错 / 异常 / 崩溃 / 堆栈 / traceback / exception
```

**刻意不加**：`错误` / `失败` / `问题`。
理由：它们太泛——"这个错误是什么意思""我有个问题"是纯咨询，
加了等于把 §8 刚删掉的误命中原样装回来。

### 9.2 实测（只看第一轮挂载，避开单调挂载与工具循环的干扰）

| 问题 | 第一轮挂载 | 命中组 | 判定 |
|---|---|---|---|
| 这个 bug 怎么修 | 51 | 通用执行 | ✓ 实体词生效 |
| 报错了，帮我看下日志 | 51 | 通用执行 | ✓ 实体词生效 |
| 这个错误是什么意思 | **28** | (核心) | ✓ 边界正确（没过度扩张） |

### 9.3 判据（下次加词照此办理）

一个词值得加进 `RouteGeneral`，必须同时满足：

1. **指向具体动作或具体故障**（bug/报错/崩溃），不是客套（帮我/请）也不是泛动词（优化/处理）；
2. **删掉它会导致"该挂却没挂"**（有真实场景，不是想象）；
3. **不会在咨询类问句里大量出现**（"错误/失败/问题"就是反例）。

反过来，如果发现某类请求漏挂，**先补实体词**，不要回退客套词——
客套词对判据没有信息量，加回来只是把成本还回去。

### 9.4 验证

`-strict` 0 warning / 0 error（1:29）；`IntentLexiconTests` 14/14、`ToolRoutingTests` 21/21、
`ToolDiscoveryTests` 13/13；`verify-tool-routing-coverage` 26/0、`verify-ag-ui` 45/0；
全量 3013 / 35 失败（同一批并行冲突，无新增）。

## 10. 挂载名单可见化 + 修掉"绕过条件"的四个工具

### 10.1 日志现在打名单

`LogOnce` 增加 `| 名单：...`，路由日志从"只有数量"变成"数量 + 实际挂载的工具名"。
这是排障与成本复盘的第一手证据（"这轮为什么挂了 47 个 / 到底是哪些"以前只能猜）。

### 10.2 查名单时发现的真问题

第一版名单（51 个）里混着 `TaskUpdate / TaskList / ReadContextNote / SearchContextNotes` ——
它们**已经移到 ConditionalGroups**，但 `RouteGeneral` 组里还留着一份副本，
于是"通用执行"一命中就绕过条件，条件常驻对这四个形同虚设。

修法两步，缺一不可：

1. 从 `RouteGeneral` 删掉这 4 个（入口 `TaskBegin` / `ListContextNotes` 保留）；
2. `AllKnownNames()` 纳入 `ConditionalGroups` —— 否则删掉组内副本后它们变成"未收录"，
   又被"目录未收录 ⇒ 一律常挂"的兜底挂上，**等于换个地方常驻**。

改完实测：**51 → 47**，未收录常挂 0。

### 10.3 47 个的构成（"帮我读一下这个项目的配置文件"）

| 类别 | 数 | 工具 |
|---|---|---|
| 常驻核心 | 22 | GetActiveToolsList / RequestTools / FindTools / DropTools / EnterPlanMode / ExitPlanMode / TodoRead / TodoWrite / ReadWorkingMemory / AppendWorkingMemory / UpdateWorkingMemory / GoalBegin / AskUser / ReadWorkspace / PostWorkspace / SummarizeTree / SearchFiles / ListLogs / ListDeadLetters / TaskBegin / ListContextNotes / kb_http_capabilities |
| 条件常驻（知识库存在） | 3 | kb_http_search / kb_http_read / kb_http_verify |
| 命中「通用执行 + 文件读取」 | 19 | ReadFile / ListDirectory / GlobalSearch / CreateFile / WriteJsonFile / CreateProductVersion / RunShellCommand / RunScript / run_shell / RunPythonSandbox / RunInTerminal / WebSearch / ReadUrl / CheckBackgroundJob / ReadExternalFile / OpenResource / RenderUiCard / clean_logs / clean_test_result |
| **框架注入（路由层看不见）** | 3 | load_skill / read_skill_resource / run_skill_script |

### 10.4 技能三件为什么管不到

`load_skill` / `read_skill_resource` / `run_skill_script` 由 MAF 的 `AgentSkillsProvider`
**直接注入到 ChatOptions.Tools**，不在 `_allTools` 快照里，因此：

- 不进 `Select` 的兜底统计（日志的"未收录"是 0）；
- 走 `Route` 的"current 里不在快照 ⇒ 保留"分支，每轮都在。

它们约 150–250 token/轮，是**固定成本**。要收敛只能：
① 在装配时按 `IsSkillsEnabled` 决定是否挂 Provider（技能关掉时零成本）；
② 或接受它（Control 模式技能必开，属于功能成本）。





