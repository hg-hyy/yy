# 内核极简 + 外围丰富：去 MAF 绑定与可换内核设计（2026-12-08）

> 方向：内核极简、外围丰富、不绑 MAF、后续可换内核。
> 基线：工作树当前 HEAD + 未提交改动；`Microsoft.Agents.AI.*` 1.28 批次；210 个 Agent 源文件；3,389 条测试。
> 本文是**调研报告 + 架构方案**，本轮未改任何产品代码。文末给出待确认范围。

---

## 调研背景：为什么现在提"去 MAF 绑定"

> 证据来自本仓既有调研：`agent-vs-mainstream-2026-12-07.md` 附录 C、`agent-borrowing-backlog-2026-11-16.md`、`agent-implementation-deep-dive-2026-12-07.md`。

**1. MAF 的升级税可量化，不是情绪判断**（附录 C）：

- 1.0 GA（2026-04-02）后 7 个月发 28 个 minor，平均 **7.8 天一个**；按月升级 = 每年 12 次兼容验证。
- 本仓同时引用 `1.28.0` / `1.28.0-preview` / `1.0.0-preview4` / `1.0.0` **四种版本语义**，`verify-provider-lockstep` 门禁只能防"漏改"，防不了上游行为变化。
- `Agent.csproj:25-30` 记录过真实事故：旧组合**编译通过、运行期 `MissingMethodException`**，最后靠锁 1.28 批次兜住。
- 真正隐形成本不是跑测试，而是**行为漂移**（压缩策略 / 工具调用顺序 / 审批语义）需要重新标定阈值。
- 生态信号弱：189 stars / 4 watchers、issue 仅协作者可提、AutoGen 已归档——冷门问题只能读源码；但 NuGet 累计 1,483 万下载说明它被广泛依赖，风险是"升级税"而非"框架会死"。

**2. 主流做法恰恰是"薄内核"**：

- FreeHand 的内核只有一把 `bash`（见 `freehand-verification-and-landing` §1）；pi / opencode 都自研极简循环；MAF 是少见的"重框架"。
- 本仓既有裁决（`agent-borrowing-backlog`）："给所有 provider 套统一抽象 = MAF 的路（36 个项目），**抽象泄漏大于收益**"——外围保持 MEAI 薄抽象比照搬 MAF 厚抽象更稳。

**3. 本仓结构已为此铺好路**：

- `deep-dive` §4.2 明确"内循环交给 MAF、外循环留给产品"；8 层链、四协议、221 工具都在 MEAI 抽象上。
- 因此"不绑定内核"**不需要推翻现有架构**，只需把那条已经存在、正在持续产生升级税的接缝（`AIAgent`）显式化为契约。

**结论**：这不是追新或重写，而是给一条已存在、且持续产生升级税的接缝装上标准接口。方向是"内核极简 + 外围丰富"——把 MAF 从"不可替代的内核"降级为"可替换的默认实现之一"。

---

## 0. 结论先行

1. **方向成立，且成本比"重写内核"低一个数量级**——因为该项目从一开始就是"MAF 内循环 + 自研外循环"的双层结构（`agent-implementation-deep-dive` §4.2）。所谓"外围丰富"里的绝大多数（8 层中间件、四协议适配、221 个工具、Skills、FileHistory、Eval、MCP、审批策略、goal、预算、日志）**已经挂在 MEAI `IChatClient` 抽象上，天然不绑 MAF**。真正绑 MAF 的只是 `AIAgent` 内循环及其四个伴随抽象。

2. **"可换内核"的线应该画在 `AIAgent` 这一层**，不是画在 `IChatClient`。给 `AgentService` 抽一个极简 `IAgentKernel` 接口，把 MAF 内循环收编成一个适配器实现，外围全部保持 MEAI 抽象不动。这样"换内核"= 换一个 `IAgentKernel` 实现，而不是重写 7 万行。

3. **最硬的一块是审批往返**。`ToolApprovalRequestContent` → 用户决定 → `ToolApprovalResponseContent` 回灌 → 再跑一轮，这个"暂停/恢复"状态机是 MAF 内循环深度支持的（`AgentService.cs:1392-1407, 1565-1704`）。自研内核必须复刻它；否则只能"拒绝后整轮重来"，代价是重复扣费 + 重复执行已成功的工具——与 SSE 回放分析里"重连绝不重发 run"的判据直接冲突。这是换内核的真实工作量所在，不能回避。

4. **建议分四级推进，本轮先做 L1（接口收编）**。L0 已达成；L1 低成本、不动语义、可独立验收；L2（契约去 MAF 化）是真解耦，中等成本；L3（写第二个非 MAF 内核并跑全量回归）是"后续可以换"的能力兑现，留作独立里程碑。**只有 L2 做完才算"不绑定"，只做 L1 是名义解耦**——这点必须说清楚，避免假绿。

---

## 1. 现状：内核与外围的精确边界

### 1.1 双层结构（已验证）

| 层 | 具体类型 | 绑定对象 | 是否绑 MAF |
|---|---|---|---|
| 模型通道 | `IChatClient` + 8 层链（ToolRouting / TokenBudget / StuckNudge / ToolLogging / MeterStatus / Usage / ChatClient / ModelRetry/Recovery） | MEAI | ❌ 不绑 |
| 协议适配 | `OpenAIResponsesChatClient` / `GeminiChatClient` / `AnthropicChatClient` | MEAI `IChatClient` | ❌ 不绑 |
| 工具定义 | `AIFunctionFactory.Create` + `ApprovalRequiredAIFunction` | MEAI（前者）/ MAF（后者） | ◐ 混合 |
| **内循环** | `ChatClientAgent` → `AIAgent.RunStreamingAsync` | **MAF** | ✅ 核心绑定 |
| 上下文注入 | `AIContextProvider` / `AIContext` / `InvokingContext` | MAF | ✅ 绑定 |
| 历史回放 | `ChatHistoryProvider`（`VectorChatHistoryProvider`） | MAF | ✅ 绑定 |
| 会话状态 | `AgentSession`（create / serialize / deserialize） | MAF | ✅ 绑定 |
| 工具中间件 | `FunctionInvocationContext`（ToolCallMiddleware） | MAF | ✅ 绑定 |
| 审批往返 | `UseToolApproval` + `ToolApprovalRequestContent/ResponseContent` | MAF | ✅ 最硬绑定 |
| 外循环 | `AgentService`（审批/插话/续写/预算/结局） | 自研，但依赖上述 MAF 类型 | ◐ 逻辑自研、类型绑 MAF |

**层间调用实际形态**（`AgentFactory.cs:1988-2025`）：

```
IChatClient（8 层链，MEAI）
  → .AsAIAgent(agentOptions, services)      ← MAF 内循环封装点
  → .AsBuilder()
     .Use(LogMiddleware)
     .Use(ToolCallMiddleware)               ← FunctionInvocationContext（MAF 类型）
     .UseToolApproval(...)                  ← MAF 审批状态机
  → .Build()  → AIAgent
       ↑ AgentService 持有 AIAgent _agent，调用 RunStreamingAsync
```

### 1.2 MAF 绑定精确清单（引用统计）

统计范围 `src/Agent` + `src/AgentHost` + `Tests`，`-w` 精确词匹配：

| MAF 类型 | 文件数 | 引用数 | 解耦难度 |
|---|---:|---:|---|
| `AIContext` | 34 | 125 | 中（多为 Provider 返回值，形状简单） |
| `InvokingContext` | 30 | 35 | 中 |
| `AIContextProvider` | 20 | 27 | 中（20 个 Provider 继承它） |
| `ApprovalRequiredAIFunction` | 13 | 62 | **高**（审批类型渗透到工具层） |
| `AgentSession` | 9 | 24 | 高（状态序列化全链路） |
| `FunctionInvocationContext` | 5 | 12 | 中 |
| `ChatHistoryProvider` | 4 | 9 | 中 |
| `AIAgent` | 5 | 9 | 低（集中在装配 + AgentService） |
| `ToolApprovalAgentOptions` | 1 | 2 | 低 |
| `ChatClientAgent` | 2 | 2 | 低 |

`using Microsoft.Agents.AI` 出现在 41 / 210 个源文件（19.5%）。**这个比例说明解耦面是局部的，不是全仓重构。**

### 1.3 关键事实：外循环"逻辑自研、类型绑 MAF"

`AgentService` 依赖 `AIAgent` 的地方只有两类（`grep _agent.` 全量）：

- **生命周期**：`CreateSessionAsync` / `SerializeSessionAsync` / `DeserializeSessionAsync` / `GetService<VectorChatHistoryProvider>()` / `PrimeCompaction`（`:318-999`，约 12 处）
- **执行**：`RunStreamingAsync(messages | text, session)`（`:1379-1380` 及续写回合 `:1405`）

审批往返完全在 `AgentService` 自己的循环里（`:1392-1407`、`:1565-1704`），**逻辑是项目的，但载体类型是 MAF 的 `ToolApprovalRequestContent`**。这是 L2 要动的地方。

---

## 2. 什么叫"可换内核"——契约设计

### 2.1 内核最小职责

剥掉所有产品能力后，"内核"只做一件事：**驱动 model↔tool 循环**，即在给定消息、工具、上下文、历史的前提下，反复调用模型通道并执行工具，直到模型不再产生工具调用或命中终止条件，产出更新流。

产品特有的一切（审批策略、goal、预算、插话、续写、结局判定、FileHistory、Eval）都在**外循环或外围**，不属于内核。

### 2.2 建议契约 `IAgentKernel`

```csharp
/// <summary>极简内核：只驱动 model↔tool 循环，不含任何产品策略。</summary>
public interface IAgentKernel
{
    /// <summary>跑一轮，产出更新流。工具执行的审批/熔断等横切由外围注册的 hook 处理。</summary>
    IAsyncEnumerable<KernelUpdate> RunStreamingAsync(
        IReadOnlyList<ChatMessage> messages,   // MEAI 类型
        ChatOptions options,                    // MEAI 类型（含 tools）
        AgentRunContext context,                // 自研：sessionId / runId / 取消 / trace
        CancellationToken ct);

    /// <summary>把用户回灌（审批决定 / 插话）作为新一轮输入继续。</summary>
    IAsyncEnumerable<KernelUpdate> ResumeAsync(
        IReadOnlyList<ChatMessage> replies,
        AgentRunContext context,
        CancellationToken ct);
}

/// <summary>内核无关的更新信封；MAF 的 AgentResponseUpdate 在适配器里转成它。</summary>
public sealed record KernelUpdate(
    KernelUpdateKind Kind,      // Text / Reasoning / ToolCall / ToolResult / ApprovalRequest / Finish
    string? Text,
    AIContent? Raw,             // MEAI 内容，保留无损信息
    string? ToolName,
    string? ApprovalId);
```

**三条契约铁律**：

1. **契约里不出现任何 `Microsoft.Agents.AI` 类型**——出现一个就是下一次换内核的钉子。这是"真解耦"的唯一判据。
2. **模型通道（8 层 `IChatClient` 链）由外围注入**，内核只持有 `IChatClient`，不知道链怎么拼。四协议适配因此完全保留。
3. **审批"暂停/恢复"必须是一等公民**：`ApprovalRequest` 更新 + `ResumeAsync` 回灌，正是 MAF `ToolApprovalRequestContent` 往返的抽象化。缺了这条，换内核就会退化成整轮重来。

### 2.3 适配器形态

```
AgentService ──依赖──> IAgentKernel（契约）
                          ▲              ▲
                          │              │
                   MafAgentKernel    FutureKernel（自研 / 其他框架）
                   （收编现有 .AsAIAgent + UseToolApproval）
                          │
                          └─ 内部把 AgentResponseUpdate ↔ KernelUpdate 双向转换
```

`MafAgentKernel` 是**唯一允许 `using Microsoft.Agents.AI` 的新文件**（外加现有 Provider 的适配层，见 §3）。加一道源码扫描护栏：除白名单外，`src/Agent/Services` 与 `AgentService.cs` 不得出现 MAF 类型。

---

## 3. 四个 MAF 绑定点逐一处理

| 绑定点 | 现状 | L2 处理 | 风险 |
|---|---|---|---|
| **上下文注入** `AIContextProvider` | 20 个 Provider 继承，返回 `AIContext` | 改为自研 `IProductContextProvider`（`ValueTask<ChatMessage?> ProvideAsync(InvokingContextLite)`）；20 个 Provider 只改基类 + 返回类型，业务逻辑不动 | 低：形状简单，注入时机需与历史侧对齐 |
| **历史回放** `ChatHistoryProvider` | `VectorChatHistoryProvider` 承担裁/压/落盘/双写 | 内核契约加 `IHistorySource` 端口；`VectorChatHistoryProvider` 实现它。压缩/预算/稳定 DB key 全部保留在适配器 | 中：状态序列化依赖 `AgentSession`（见下行） |
| **会话状态** `AgentSession` | create/serialize/deserialize + `GetService` | 引入自研 `AgentStateEnvelope`，MAF 适配器内部 `SerializeSessionAsync` ↔ envelope 转换；会话持久化格式不变 | 中高：序列化兼容必须端到端回归 |
| **审批往返** `UseToolApproval` + `ToolApprovalRequestContent` | MAF 内容类型往返，外循环解析 | 契约里用 `KernelUpdate(ApprovalRequest)` + `ResumeAsync(replies)`；MAF 适配器做内容类型 ↔ 信封转换；审批策略（`DecideByPolicyAsync` / `ResolveApprovalAsync`）保持在外循环，一字不动 | **高**：暂停/恢复状态机是换内核的核心难点 |

**明确不动的**（已是 MEAI 抽象，换内核零收益）：8 层 `IChatClient` 中间件、`ModelRecovery` / `ModelRetry`、四协议适配器、`AIFunctionFactory` 工具定义、ToolConcurrencyGate、HookAIFunction、FileHistory、Eval、MCP、A2A 工具、goal/预算/日志/审计。

---

## 4. 分级路线

### L0 — 已达成（无需做）
外围已在 MEAI 抽象上；四协议可换端点不改内核；8 层链与工具候选框架无关。

### L1 — 接口收编（低成本，建议本轮先做）
- 新增 `IAgentKernel` 契约（§2.2）；把现有 `.AsAIAgent(...).AsBuilder()...Build()` 收编进 `MafAgentKernel`。
- `AgentService` 构造参数从 `AIAgent` 改为 `IAgentKernel`，外循环逻辑不动。
- 验收：全量 3,389 测试绿 + `-strict` 0 warning；新增"注入 ScriptedKernel 能跑完一轮对话"测试。
- **局限**：契约里若仍带 MAF 类型则只是名义解耦，必须配合 L2 才算数。

### L2 — 契约去 MAF 化（真解耦，中等成本）
- 按 §3 表把四个绑定点逐个换成自研端口，`KernelUpdate` / `AgentRunContext` / `AgentStateEnvelope` 完全不含 MAF 类型。
- 20 个 Provider 改基类、审批往返改为信封、历史改为端口。
- 验收：源码扫描护栏——`IAgentKernel` 契约及其实现产物之外，`AgentService` / `Services` / `Providers` / `Tools` 目录零 MAF 类型引用；全量绿。
- **这一步做完才叫"不绑定 MAF"。**

### L3 — 写第二个内核（能力兑现，高成本，独立里程碑）
- 实现一个自研极简内核（直接基于 `IChatClient` 跑 model↔tool 循环 + 审批状态机），作为"可换"的证明。
- 验收：同一组 eval 用例在 MAF 内核与自研内核上跑出等价结果；全量绿；行为漂移逐项标定。
- **风险**：审批状态机、压缩相位、工具调用顺序的行为漂移是主要成本（呼应附录 C 的"升级税隐性成本"）。此时换内核的收益（摆脱 1.28 升级税）才真正兑现。

---

## 5. 不建议做

1. **不建议现在就重写内核或引入第三个框架**：MAF 1.28 虽锁批次且有门禁，但当前稳定；L1/L2 完成前换内核是在没有安全网的情况下动最硬的状态机。
2. **不建议把 8 层 `IChatClient` 中间件也抽象掉**：它们已是 MEAI 标准、框架无关，重做只会引入回归面，零解耦收益。
3. **不建议保留"名义解耦"当终点**：只抽 `IAgentKernel` 但契约里带 MAF 类型，会制造"看起来能换、实际换不动"的假象，比不抽更危险。源码护栏必须钉死"契约零 MAF 类型"。
4. **不建议把审批策略下沉到内核**：`DecideByPolicyAsync` / Prohibited / Auto / fail-closed 是产品语义，下沉会污染内核且让策略无法独立审计。
5. **不建议丢掉审批暂停/恢复语义**：整轮重来 = 重复扣费 + 重复执行副作用工具，与既有收口/回放判据冲突。

---

## 6. 风险与验收判据

| 风险 | 判据 | 缓解 |
|---|---|---|
| 契约泄漏 MAF 类型 → 假解耦 | 源码扫描：`IAgentKernel` 及契约文件零 `Microsoft.Agents.AI` 引用 | 护栏测试，负向验证：故意加一个 MAF 类型必须红 |
| 审批往返行为漂移 | 同一审批剧本（Prohibited/Auto/人工/连续全拒 3 轮/60 轮熔断）在两内核等价 | L3 用 eval 用例集锁；L2 保持策略逻辑不动 |
| 会话序列化不兼容 | `SerializeSessionAsync` ↔ envelope 往返后历史/状态等价 | 端到端回归 + 负向验证 |
| 上下文注入时机错 | 30 个 Provider 注入内容在换内核前后逐字节对齐 | 用现有 `PromptStabilityProvider` / `PromptDumpProvider` 做差分 |
| 负向验证假绿 | 编译 OOM 但测试跑旧 dll → 看 EXIT + 比 dll 时间戳 | `build-server shutdown` → `-m:1`（既有纪律） |

**总验收判据**：能在不引用任何 MAF 类型的前提下，用 `IAgentKernel` 契约跑通一轮"含工具调用 + 含审批往返 + 含历史回放"的对话，且全量测试绿。这是"可换内核"的唯一硬证明。

---

## 7. 本轮交付与待确认

**本轮已交付**：架构方向文档（本文）——精确耦合边界、内核契约、四个绑定点方案、L0–L3 路线、风险判据。**未改产品代码。**

**待确认范围**（影响工作量一个数量级，需先对齐）：

- **A. 只做 L1**：抽 `IAgentKernel` + `MafAgentKernel` 适配器，`AgentService` 改依赖接口。语义不变、风险最低，但属名义解耦。
- **B. 做 L1+L2**（推荐）：完成契约去 MAF 化，真正"不绑定"。四个绑定点全改，中等成本，全量回归。
- **C. 直接冲 L3**：写第二个自研内核证明可换。成本最高，行为漂移需逐项标定，建议作为 L2 之后的独立里程碑。

我的建议是 **B**：只有 L2 兑现"不绑定 MAF"，且 L1 的收益必须通过 L2 才不沦为假绿；L3 留作后续独立立项。
