# Agent 运行态重构专项（P0-2 + P1-5 + P1-10）

> 2026-12-04。这三项**合成一个专项**做，不是三件事排三个期：审批挂起必然改循环形状（P1-5 依赖 P0-2 的单循环），授权规则表必须挂在审批判定链的固定位置上（P1-10 依赖 P1-5 的判定点）。分开做等于同一块代码改三遍。
>
> 状态：**P0-2 ✅ / P1-5a ✅（P1-5b 见 §3.3）/ P1-10 ✅**

---

## 0. 一句话结论

**原来有两条主循环、两套审批语义、一套只能表达"要不要问"的授权模型；现在是一条循环、一个审批出口、一张能表达"问什么"的规则表。**

非流式入口从 202 行独立实现变成 60 行收集器 —— 它自动继承了插话、goal 预算、截断续写、watchdog、空转判定。这不是"少写代码"，是**能力对齐**：以前子 Agent、文档生成、Codegen 走的那条路，恰恰是最需要预算却最弱的一条。

---

## 1. P0-2 循环合一

### 1.1 结构

| | 改动前 | 改动后 |
|---|---|---|
| run 外壳 | `SendImplAsync` / `SendStreamingImplAsync` 各一份 | 只有 `SendStreamingImplAsync` |
| 主循环 | `while(true)` + `RunAsync` / `while(!ct)` + `RunStreamingAsync` | 只有 `SendStreamingCoreAsync` |
| 非流式 | 202 行独立实现 | 60 行：`StringBuilder` 收集 + 两个旧语义 |
| 结局判定 | 两处各写一遍 | `Core/Models/AgentOutcomeClassifier`（唯一） |
| TurnTrace | 只有非流式有 | 搬到共用外壳（流式第一次有 OTLP span） |

### 1.2 非流式保留的两个旧语义（不能顺手改）

1. **取消要抛**：流式外壳把 `Cancelled` 写进结局不抛；但 `GenerateService` / `SubAgentTools` 里写好的 `catch (OperationCanceledException)` 依赖它。
2. **熔断时把提示拼进正文**：调用方拿到的是一段要落盘、要回传父 Agent 的文本。传了 `onCompleted` 就不拼（否则提示显示两遍）。

### 1.3 判据（可复现）

```bash
# 只剩一条主循环
grep -c "while (!ct.IsCancellationRequested)" src/Agent/Services/AgentService.cs   # 1
grep -c "_agent.RunAsync(" src/Agent/Services/AgentService.cs                       # 0（只剩 RunStreamingAsync）
grep -c "using var runScope = EnterRun();" src/Agent/Services/AgentService.cs       # 1
grep -c "TokenMeter.Begin((input, output, summary)" src/Agent/Services/AgentService.cs  # 1
```

源码断言（`SingleFlightGateTests` / `TokenUsageSummaryTests` / `AgentRuntimeAuditBatch4Tests`）已从"≥2 处"改成"**恰好 1 处**" —— 更严：多一处就说明又分叉了。

行为断言（`NonStreamingCollectorTests`，6 条）：非流式真的走流式（桩客户端的 `GetResponseAsync` 直接抛 `NotSupportedException`，能跑通就证明没回落）、分块顺序、结局分类、**goal 预算生效**、**空转判定生效**、取消抛异常。

### 1.4 一个真实的收益证据

`SendAsync_HonorsGoalBudget_WhichItNeverDidBefore`：设 `MaxRounds=1 / RoundsStarted=1` 后调 `SendAsync`，断言 `StopReason == GoalBudgetExhausted` **且桩客户端一次都没被调用**。

旧实现这条测试写不出来 —— 非流式主循环里根本没有 `TryConsumeRound`。这就是"子 Agent 不会中途停下"的根因。

---

## 2. P1-5 审批：先修真正痛的那一半

### 2.1 核实后发现的前提偏差

报告原本写的是"阻塞弹窗 + 挂起恢复双语义"，暗示要统一成挂起-恢复。核实后：

- **Web 侧早就是挂起-恢复**（`WebApprovalBroker` + SSE + 回调 POST），因为 HTTP 没法阻塞。
- **桌面侧的取消其实是好的** —— 但走错了路：`AgentService` 调的是**同步** `Request` → `Dispatcher.Invoke` + 模态 `ShowDialog`，调用线程被钉在模态消息循环里，`ct` 在弹窗关闭前无法生效。
- 而**异步链路早就支持取消**：`DialogServiceEx.ShowToolApprovalAsync` 里有 `ct.Register(() => tcs.TrySetResult(false))`，`BeginInvoke` 不钉线程。

**所以真正的 bug 不是"没有挂起恢复"，是"桌面主链没用上已有的异步出口"。** 表现：点「停止」没反应，要等 30 秒超时。

### 2.2 P1-5a：改走异步出口（已做）

`ShowApprovalDialog` → `ShowApprovalDialogAsync`，内部 `_approvalChannel.Request(...)` → `await _approvalChannel.RequestAsync(...)`。

收益（三条都能量）：

| 项 | 改动前 | 改动后 |
|---|---|---|
| 调用线程 | `Dispatcher.Invoke` 钉住 | `BeginInvoke` 不钉 |
| 取消 | 弹窗关闭前无效 | `ct` 立刻收敛成拒绝 |
| 与 Web 的一致性 | 两套 | 同一份 `RequestAsync` |

门禁 C34 钉住：主链必须用 `RequestAsync`，且 `DialogServiceEx` 里必须有那句 `ct.Register`。

### 2.3 P1-5b：真正的挂起-恢复（本轮不做，理由如下）

要做的话代价是：

- 循环必须能在"有未决审批"时**干净退出**，并把未决列表 + 已收集的 `responseContents` 持久化；
- 恢复要重放"审批之后的那一轮请求"，且保证与模型侧的 tool_call/tool_result 配对不破；
- UI 要维护待审批队列，并在"等审批"期间允许切会话 / 看历史。

收益是**跨进程**（审批时可以关程序）与**崩溃恢复**。但：

1. Web 已经用 broker 拿到了这个收益；
2. 桌面有 30 秒超时兜底，不会永久挂住；
3. P1-5a 之后，取消已经能打断等待 —— 用户最痛的那一点没了。

**判据：等出现"审批没点完就关程序，重开后要能接着批"的真实需求再做。** 现在做等于为一个没有用户故事的功能付出主链改造的代价。

---

## 3. P1-10 资源级授权规则表

### 3.1 它补的是什么

三档（`Regular` / `Explicit` / `Prohibited`）解释"要不要问"，解释不了"问什么"。用户想说的是：

> 「`D:\build` 下面随便跑，`C:\Windows` 一律别碰。」

三档只能表达「run_shell 都要问」。结果是弹窗疲劳 —— 点到第十次已经不看内容了，三档退化成两档。

### 3.2 设计

文件 `logs/agent-permissions.json`：

```json
{
  "version": 1,
  "rules": [
    { "action": "run_shell", "resource": "*",              "effect": "ask" },
    { "action": "run_shell", "resource": "*D:\\build\\*",  "effect": "allow", "note": "构建目录免问" },
    { "action": "run_shell", "resource": "*rm -rf*",       "effect": "deny",  "note": "删除命令一律拒" },
    { "action": "read_url",  "resource": "*.internal.corp", "effect": "deny" }
  ]
}
```

**匹配语义（照搬 opencode 的规则引擎，因为它最容易映射到审批弹窗）**：

| 规则 | 说明 |
|---|---|
| last-match-wins | 按列表顺序，后者覆盖前者。"先宽后窄"可读 |
| 无命中 = ask | fail-closed。规则表只用来收窄或放宽已知场景 |
| 通配只有 `*` | 匹配任意字符（含路径分隔符）。不做 `**` 两级语义：资源串是命令/路径/URL 的混合体，多一级只会让规则难读 |
| 资源抽取 | 按工具类型从参数里取（`command` / `path` / `url` / `script`…），抽不到退化为整份 JSON |

**两条不能越过的边界**：

1. **红线（`Prohibited`）不看规则表** —— 判定位置在它之后。规则表连"能不能讨论"的资格都没有。
2. **`allow` 对不可逆档（`Explicit`）无效** —— 与「不可逆不吃 Auto」同一条铁律。规则是配置，不是授权。`deny` 对任何档位都有效（收窄永远安全）。

### 3.3 位置判据（门禁 C31~C33）

```
Prohibited 判定  <  规则表判定  <  Auto 分支
```

放错位置的后果是**静默的**：

- 放在 `Prohibited` 之前 ⇒ 一条 `{action:"*",effect:"allow"}` 就能放行所有禁止操作；
- 放在 Auto 之后 ⇒ Auto 模式下规则表完全失效（用户配了也没用）。

### 3.4 失败行为

| 情况 | 行为 |
|---|---|
| 文件不存在 | 空规则表（全 ask，与改动前完全一致） |
| JSON 解析失败 | 空规则表 + 一条 warn。**绝不因为文件坏了就放行** |
| `effect` 写了非法值 | 该条按 `ask` 处理 + 告警 |
| `action` 为空 | 按 `*` 处理 + 告警 |

### 3.5 单元测试（17 条）

`ToolPermissionRulesTests`：无文件全 ask、坏 JSON 回落、非法 effect、last-match-wins（宽→窄、窄→deny）、action 通配族、大小写、资源抽取（command 优先于 timeout / path 优先于 content / url / 抽不到退化）、**allow 对不可逆无效**、**deny 对不可逆有效**、`GlobMatch` 字面量语义。

写真实文件而不是注入桩 —— 规则表的失效方式就是**文件读错**（字段名、大小写、注释、尾逗号），只有真走一遍 `File.ReadAllText + JsonSerializer` 才测得到。

---

## 4. 验收

| 项 | 结果 |
|---|---|
| `dotnet build src/Agent` | 0 warning / 0 error |
| 全量测试 | **2866 / 0 失败 / 2 skip**（串行 132.0s 验收；并行 83.4s 偶发 `SosWireConnectTests` 红，单跑绿 —— 已知并行干扰，非产品行为） |
| `verify-tool-approval` | 93 PASS（+C31/C32/C33/C34） |
| `verify-all.sh` | 见 §4.1 |
| 新增测试 | `NonStreamingCollectorTests` 6 / `ToolPermissionRulesTests` 17 |

### 4.1 门禁全套

`bash src/ChatModule/tools/verify-all.sh` → **30 套件全绿 / 0 失败 / 0 跳过**（4m52s）。

本轮改了 7 处门禁口径，都是"两处 → 恰好一处"或"判定搬了位置"。**改结构不同步改断言，就是一片假红**：

| 门禁 | 原断言 | 新口径 |
|---|---|---|
| `SingleFlightGateTests` | `EnterRun()` ≥2 | ==1 |
| `TokenUsageSummaryTests` | `TokenMeter.Begin` ==2 | ==1 |
| `AgentRuntimeAuditBatch4Tests` | `ResetPerRunState()` ≥2 | ==1 |
| `verify-idempotency` I15 | `AgentSessionScope.Use` ≥2 | ==1 |
| `verify-context-notes` N22 | `Use` ≥2 | ==1 |
| `verify-tool-approval` C22 | 两处 `ResolveApprovalAsync` | 一处 + `ShowApprovalDialogAsync` |
| `AgentDeepAuditTests` L2 | 读 `AgentService` 找分支 | 读 `AgentOutcomeClassifier` |

`verify-subagent` 那条更值得记：它断言的是 `CollectCallTrace(response.Messages)` —— 而那正是本次**真正踩到的回归**（方法失去调用方）。断言改指向 `RecordCallTrace(DisplayToolName(fc))`，并加了一句 why。

---

## 5. 剩余（专项之外）

C 组 4 项仍是结构债：P2-16 工具 schema 两段式、P2-17 大文件拆分（`AgentWebHost` 3.5k / `ChatPanelViewModel` 4.7k）、P2-18 中间件去重、P2-13 异常语义。

其中 **P2-18 与本次改动有协同**：中间件成对复制的根因是"流式/非流式两条路"，现在只剩一条，`XxxMiddleware` + `XxxStreamingMiddleware` 的**策略部分**已经可以合并（适配器仍需两个，因为 `GetResponseAsync` 与 `GetStreamingResponseAsync` 的输入形态不同）。

**P2-17 建议跟着「运行态重构」的下一段做**：`ChatPanelViewModel` 里的运行态管理（流式壳、代次闸门、审批）在 P1-5a 之后少了一块（不再需要处理"同步弹窗挡住 UI"），拆起来比之前干净。
