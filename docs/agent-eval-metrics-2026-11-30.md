# Agent 评测指标与工程纪律落点（2026-11-30）

> 范围：把 RAGAS / DeepEval 的 10 个官方 Agent 指标落成**可复算的代码**，并把用户给的 46 条工程纪律逐条对到现有实现。
> 代码：`src/Agent/Eval/AgentMetrics.cs`（指标）、`LlmMetricJudge.cs`（判定器）、`EvalRunner.cs`（接线）、`eval/cases/metrics.json`（示例用例）。
> 门禁：`AgentMetricsTests` 26/0、`verify-agent-eval` 25/0、`AgentEvalTests` 20/0、`LiveEvalExecutorTests` 4/0。

---

## 一、10 个指标：口径与落点

| # | 指标 | 实现方式 | 需要的参考数据 | 现状 |
|---|---|---|---|---|
| 1 | Topic Adherence | keyword 判定逐条对话是否在题内，输出 P / R / F1 | `metrics.topics[].keywords` | ✅ 可算（下限估计） |
| 2 | Tool Call Accuracy | **有序**严格比对：条数 + 工具名 + 参数，命中 1 否则 0 | `metrics.toolCalls` | ✅ 可算 |
| 3 | Tool Call F1 | **无序**多重集配对，P/R/F1 | `metrics.toolCalls` | ✅ 可算 |
| 4 | Agent Goal Accuracy | 有参考终态 → JSON **子集**匹配（1/0）；无参考 → 判定器 | `metrics.expectedFinalState` 或判定器 | ✅ 可算 / 需判定器 |
| 5 | Task Completion | 判定器（0..1） | 判定器 | ✅ 已接（需判定器） |
| 6 | Step Efficiency | ① `idealSteps / 实际步数`（未完成不给分）② 无参考 → 重复调用冗余代理 | `metrics.idealSteps` | ✅ 可算（两种口径分开记） |
| 7 | Plan Adherence | 判定器比较执行轨迹与计划步骤 | `trace.planSteps` + 判定器 | ⚠ 已实现，**缺计划来源**（见 §4） |
| 8 | Plan Quality | 判定器评计划本身（逻辑/完整/高效） | `trace.planSteps` + 判定器 | ⚠ 同上 |
| 9 | Tool Correctness | 期望工具覆盖率；多调的工具写进 Detail，**不擅自折算成分数** | `metrics.toolCalls` | ✅ 可算 |
| 10 | Argument Correctness | 有参考 → 配对比较（分母取实际调用数）；无参考 → 判定器 | `metrics.toolCalls` 或判定器 | ✅ 可算 / 需判定器 |

### 1.1 三条不写在定义里、但决定数字真假的规则

1. **没测 ≠ 0 分**。每个指标返回三态：`Scored` / `NotApplicable`（用例没给参考）/ `NeedsJudge`（要判定器但没配或判定失败）。后两种**不进平均分**，未打分原因单独记在 `MetricAggregate.Missing`。
   > 把 NA 当 0 摊进平均，会让"用例没写参考"看起来像"模型全错"——这是最容易骗过自己也骗过评审的一类假数据。
2. **不同方法的分数不可混算**。聚合键是 `指标 + 方法`：`step_efficiency` 的 `ideal-ratio` 与 `redundancy` 是两个口径；`topic_adherence` 的 `keyword` 与判定器版本也不能平均。
3. **缺参数 ≠ 参数为空**。离线老日志只有工具名（`tool/call` 事件不带参数），参数类指标返回 `NotApplicable`；把缺失当空字典，只会得到假满分（参考没写参数时一律匹配）或假零分。

### 1.2 几个刻意的口径

- **Accuracy 有序、F1 无序**：这是官方两者的区别所在，不是实现偷懒。顺序错但工具全对，Accuracy=0、F1=1。
- **F1 按出现次数配对**：期望"同一调用两次"、实际只调一次，必须扣分；用 `HashSet` 去重会算成满分（"少做一遍"被当成做对）。
- **Step Efficiency 未完成不给分**："三步就放弃"不该因为步数少而显得高效。
- **Plan 类指标先看有没有计划**：轨迹里没有计划步骤时返回 `NotApplicable`，不把空计划喂给判定器打 0 分。

---

## 二、用法

### 2.1 给用例加参考数据（`eval/cases/*.json`）

```json
{
  "id": "m01-log-triage",
  "prompt": "看一下最新一轮运行为什么没成功",
  "mustCall": ["ListLogs"],
  "metrics": {
    "topics": [{ "name": "运行日志", "keywords": ["日志", "log"] }],
    "toolCalls": [{ "name": "ListLogs" }, { "name": "ReadFile", "args": { "category": "logs" } }],
    "idealSteps": 2,
    "expectedFinalState": "{\"critical\": 2}"
  }
}
```

参数匹配：参考写了的键必须存在且相等（大小写不敏感），值写 `*` 表示任意；参考没写参数 ⇒ 只看工具名。

### 2.2 跑评测

```csharp
var judge = agentFactory.CreateEvalJudge();          // Chat 槽模型 + 重试链；不配就传 null
var report = await new EvalRunner(LiveEvalExecutor.Create(() => agent))
    .RunAsync(cases, fingerprint, repeats: 3, judge: judge);

Console.WriteLine(report.ToMarkdown());   // 末尾附「指标」表：分数 / 已评分次数 / 未打分原因
```

`ToMarkdown()` 的指标表长这样（`—` 表示这次没测成）：

```
| 指标 | 方法 | 分数 | 已评分/总运行 | 说明 |
| ToolCallAccuracy | exact | 1.000 | 3/3 |  |
| TaskCompletion | llm-judge | — | 0/3 | 未配置判定器（LLM as judge），这项指标本次不参与评分 |
```

### 2.3 判定器契约（`IAgentMetricJudge`）

- 输入只有**摘要**：任务、计划、工具名/参数（每次调用最多 12 个键、值 200 字）、最终回答；整体 6k 字符截断。**不把原始网页 / 完整工具输出塞进去**——判定器被长上下文淹掉，比不判更糟。
- 输出必须是 `{"score": 0..1, "reason": "..."}`；二元指标（Goal Accuracy）只接受 0 或 1。
- 超时（25s）/ 非 JSON / 分数越界 / 二元给了 0.7 → 一律 `Fail`，上层记 `NeedsJudge`，**不记 0 分**。

---

## 三、46 条工程纪律：落点与缺口

状态说明：**✅ 已强制**＝有代码或门禁兜住；**◐ 部分**＝机制在但覆盖不全；**✗ 缺口**＝确认没有；**？**＝本轮未逐行核实（不冒充已核对）。

### 3.1 评测与回归（第 12、27 条 + 指标 1~10）

| 条目 | 状态 | 落点 |
|---|---|---|
| 评测集要前置，别凭感觉改提示词 | ✅ | `eval/cases/*.json` + `EvalRunner.Fingerprint`（判据变了就不比）+ 基线不覆盖变差结果 |
| 用真实失败案例扩充回归集 | ◐ | 用例库持续增长；缺陷草稿链路在，但"失败自动转用例"仍是手工 |
| 十项官方指标 | ✅ | `AgentMetricSuite`（26 条单测，含"NA 不进平均""去重会白送分""缺参数不可判"） |

### 3.2 成本、步数、终止（第 8、16、17、18、24、25 条）

| 条目 | 状态 | 落点 |
|---|---|---|
| 必须设置最大步数，防死循环烧钱 | ✅ | `Middlewares/RunBudgetGuard.cs`（代码级预算，注释明确"替代提示词里写最多 N 步"）+ `GoalBegin(maxRounds)` + `AgentStopReason.GoalBudgetExhausted` |
| 明确任务终止条件，防无限废话 | ✅ | `AgentStopReason`（None / OutputLength / NoFinalAnswer / EmptyReply / ApprovalLimit / DenialStreak…）+ 空转兜底 `EmptyReply` |
| 简单路由用小模型，复杂推理上大模型 | ✅ | `AiTaskType.Fast / Thinking` 分档；分类器 Stage1 快档、Stage2 思考档 |
| 限制单次 Token 预算 | ✅ | `ClientChainFeature.TokenBudget` + `UserQuotaTracker` / `QuotaLease`（预留 14k 再结算） |
| 外部调用必须设超时与重试 | ✅ | `ClientChainFeature.ModelRetry`；MCP 连接 15s / 握手 30s；KB HTTP 读 `Retry-After` |
| 工具少而精、描述清晰 | ◐ | `ToolRoutingCatalog` 按组挂载 + 默认 18 个工具；但"少"依赖路由表人工维护 |
| 合并细碎接口，设计面向意图的工具 | ◐ | 已收拢的例：浏览器协同 9 工具、KB HTTP 4 工具；仍有同类细碎工具并存 |
| 根据任务失败的破坏性分配模型与推理预算 | ◐ | 有（不可逆工具不吃 Auto、分类器分档），但"破坏性→预算"没有统一策略表 |

### 3.3 工具与权限（第 3、4、10、15、16、20、23 条）

| 条目 | 状态 | 落点 |
|---|---|---|
| 工具报错要写人话，方便自我纠错 | ✅ | `ToolProhibition.Refusal` 带替代方案；`StuckDetector` 给具体替代路径 |
| 高风险操作必须人工确认 | ✅ | 审批闸门 + `IrreversibleAwareAutoApproval`（名单只在 `ToolAccessPolicy.IsIrreversible`）+ `verify-tool-approval` 89 项 |
| 做好权限隔离，绝不给越权接口 | ✅ | 工具池 = 白名单 ∩ 未否决；子 Agent 授权真源＝frontmatter `tools:`；`ResourceArbiter` 独占 `test-exec` |
| 用代码约束行为，不要指望提示词 | ✅ | 审批 / 预算 / 红线 / fail-closed 全在代码层；提示词只是第二道 |
| 安全检查必须部署在实际执行路径上 | ✅ | 审批在 `AgentService` 调用路径上，不在 UI 上（Web 与桌面共用） |
| 工具调用失败与空结果严格区分 | ✅ | 工具结果结构化（退出码 / 边界 / stdout）+ 中断恢复不重放 |
| 给模型尽量少的工具 | ◐ | 见 3.2 同类 |

### 3.4 多 Agent 与调度（第 1~12 条 之 多 Agent 部分）

| 条目 | 状态 | 落点 |
|---|---|---|
| 每个 Agent 明确职责边界 | ✅ | 子 Agent 定义（frontmatter 的 tools / taskType / instructions） |
| 专业问题交给专业 Agent | ◐ | `SubAgentCatalogProvider` + 委派工具在；"何时委派"仍靠提示词判断 |
| 子 Agent 不继承父上下文；委派要给背景与验收标准 | ✅ | 子 Agent 独立 `ChatHistoryProvider`；委派描述要求写入背景/验收 |
| 父退出后回收仍在消耗额度的子 Agent | ◐ | `HostedAgentService` 推迟释放 + 宽限回收；按额度回收未做 |
| 所有承诺落实为调度任务 | ◐ | 有 Goal（轮次预算）与 checkpoint；"未来时间点执行"没有通用调度工具 |
| 所有循环任务必须有退出机制 | ✅ | `RunBudgetGuard` + `GoalBudgetExhausted` + 卡住检测（合取条件） |

### 3.5 记忆（第 5~7 条）

| 条目 | 状态 | 落点 |
|---|---|---|
| 记忆从文件做起，别急着上向量库 | ✅ | `AgentGoalStore`（JSON + 乐观锁 + 原子写）先于向量检索 |
| 每条记忆可追溯来源 | ✗ **缺口** | 全仓无 provenance 字段：记忆条目只有内容与时间，没有"来自哪次对话/哪份文件"。补法：写入时带 `source{sessionId,msgId,path}`，检索结果回显来源 |
| 防止生成内容污染记忆 | ◐ | 记忆写入是显式动作（不是自动摘要回灌）；但"模型自己写的结论再被当事实读回"没有标记 |

### 3.6 上下文与长任务（第 11、14、21、26 条）

| 条目 | 状态 | 落点 |
|---|---|---|
| 别把原始网页/大 JSON 塞上下文 | ✅ | 报告/日志走"发现→读尾部"；判定器输入 6k 截断；工具结果折叠且截断 |
| 长任务状态外置 | ✅ | Goal store + Workflow checkpoint（输入可序列化）+ 事件日志为真源 |
| 把复杂任务拆小 | ◐ | 委派 + 计划提示；缺"自动分解" |
| 宁可承认不会，别瞎编 | ？ | 纪律文件有"结果未知不重放 / 信息不足要说明"，但是否覆盖"不知道就说不知道"未逐条核实 |

### 3.7 可观测与配置（第 9、13、14、15、19、20 条 之 运维部分）

| 条目 | 状态 | 落点 |
|---|---|---|
| 全链路日志，调试不靠盲猜 | ✅ | 会话事件日志（跨进程锁、按 run 幂等）+ `/metrics` + OTel（`verify-otlp-trace` 17 项） |
| 监控"完成工作"而不是"进程存活" | ◐ | 有 run 结局与 stopReason 统计；告警仍以端点/资源为主 |
| 结果变化才推送，避免噪音 | ？ | 未核实去重实现 |
| 同一项配置只允许一个写入源 | ◐ | 配置写入集中在 `IStorageService`；但历史库键、会话文件名等处仍有"两处推导同名"的历史痕迹（见 P2 修复记录） |
| 先建监控与安全，再扩规模 | ◐ | 监控/审批/配额齐；对外部署的 P0 三条（共享 token、审批归属、回环判定）仍待核实 |

---

## 四、确认的缺口与下一步

1. **Plan Adherence / Plan Quality 缺计划来源**（最高优先，因为它让两个指标空转）
   现状：`GoalBegin` 只存一句 `objective`，轨迹里没有步骤列表 ⇒ 两项返回 `NotApplicable`。
   补法（小）：计划类工具输出步骤数组时，`LiveEvalExecutor` 把 `t.Args["steps"]`（或 `GoalBegin` 新增 `steps` 参数）填进 `EvalTrace.PlanSteps`。**不要**从正文里正则抽计划——那会把"模型的措辞"当成"计划事实"。
2. **记忆来源追溯缺失**：写入带 `source`，检索回显；顺带解决"生成内容污染记忆"（来源=模型时明确标注）。
3. **失败自动转用例**：把 `EvalCaseReport.Failures` 一键生成候选用例（带 `mustCall` 建议），人只需确认。这是"用真实失败扩充回归集"的唯一可持续做法。
4. **判定器基线隔离**：换判定器模型等于换尺子。建议把 judge 模型名写进 `Fingerprint`，否则两次分数会被误当可比。

---

## 五、验证

```
dotnet build TestStudio.slnx -m:1 --no-restore      # 0 警告 0 错误
Test.exe -class StudioTest.AgentMetricsTests         # 26/0
Test.exe -class StudioTest.AgentEvalTests            # 20/0
Test.exe -class StudioTest.LiveEvalExecutorTests     # 4/0
verify-agent-eval                                    # 25/0（含"mustCall 里每个工具都真实注册过"）
```
