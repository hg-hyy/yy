# provider 依赖兼容矩阵（MAF / MEAI / adapter）

> 门禁：`verify-provider-lockstep`（10 条断言）。改了任何 AI 相关包的版本，先跑它。
> 来源：MAF 方案 §5.7 / §7 P1；教训来自 scribe 的 `Directory.Packages.props` 注释——
> OpenAI / MEAI / MAF adapter **必须成套升级**，否则可能编译通过但运行时 `MissingMethodException`。

## 当前版本（2026-11-29）

| 包 | 版本 | 声明位置 | 说明 |
|---|---|---|---|
| Microsoft.Agents.AI.OpenAI | 1.28.0 | `src/Agent/Agent.csproj` | 主力 adapter，传递引入 AI.Abstractions 1.28.0 |
| Microsoft.Agents.AI.Abstractions | 1.28.0 | 仅 `verify-a2a` 显式声明 | 产品侧靠传递依赖；**不要**为了"看得见"而乱加显式引用 |
| Microsoft.Agents.AI.Workflows | 1.28.0 | `src/Agent/Agent.csproj` + `Tests/StudioTest/Test.csproj` | 工作流引擎（checkpoint / Resume 所在包）；**测试工程必须同版本**，否则反向降级产品依赖（NU1605） |
| Microsoft.Agents.AI.Workflows.Generators | 1.28.0 | 同上 | 源生成器，必须与 Workflows 同版本 |
| Microsoft.Agents.AI.A2A | 1.28.0-preview.261106.1 | `src/Agent/Agent.csproj` | A2A 端点（默认关）。**明确接受 preview 并锁死 261106.1**（见下） |
| Microsoft.Agents.AI.Tools.Shell | 1.28.0-preview.261106.1 | `src/Agent/Agent.csproj` + `Test.csproj` | Shell 工具，同批次锁定 |
| Microsoft.Extensions.AI.Abstractions | 10.11.0 | 各 tools 项目 | 与 net10 配套；**主版本必须是 10** |
| Microsoft.Playwright | 1.65.0 | `src/Agent/Agent.csproj` | 浏览器引擎，与 Chromium 版本绑定 |
| ModelContextProtocol | 2.4.0 | `src/Agent/Agent.csproj` | MCP SDK；协议版本由代码钉住（见 REF 记忆的 MCP 段） |

## 版本落差：已消除（2026-11-29 对齐）

对齐前是 **OpenAI 1.28 + Workflows 1.15 + Shell 1.11-preview + A2A 1.15-preview** 的混合状态，
靠"碰巧没调到差异方法"才没炸。现在全家族统一到 **1.28 批次**，`verify-provider-lockstep` 的
A1~A4 会在版本再次漂移时立刻变红。

### A2A / Shell 的 preview 决策（明确接受，不是忘了升）

- 这两个包在 1.28 **只有 preview**（`1.28.0-preview.261106.1`）。项目本来就在用这两个包的
  preview（1.15-preview / 1.11-preview），所以"接受 preview"不是新增风险，而是延续现状；
  锁到与 Workflows 同批次反而消除了跨版本落差。
- **回退方式**：把 `Agent.csproj` 与 `Test.csproj` 里这两行改回旧值即可，不需要改代码。
  回退后 `verify-provider-lockstep` A2/A4 只会提示"同包不同版本"，不会静默放过。
- 判断依据：A2A 默认关（`IsA2AEnabled`）、Shell 是可选工具集，坏了不影响主链；
  但升级后**必须**跑 `verify-a2a`（20 条）——它真的起 mock 服务跑一遍非流式/流式/Artifact/鉴权。

### DevUI：不引入生产项目

DevUI 是 alpha 通道的开发者界面。**不放进 `TestStudio` / `AgentHost`**——理由不是"用不上"，
而是 alpha 包会进入产品依赖树，把"能不能编译"变成"取决于一个 alpha 包今天长什么样"。
确需调试时放**独立开发宿主**（单独 csproj、只引用 Agent），随用随删。

## 升级规则

1. **成套升级**：`OpenAI` / `Abstractions` / `Workflows` / `Workflows.Generators` 一次升同一批，
   不要"只升 OpenAI 试试"。
2. **不要手写 `AI.Abstractions` 的显式引用**（产品侧让它跟 adapter 走传递依赖）。
   显式写死一个低版本会把 adapter 降级，症状是运行期缺方法。
3. **`Workflows` 与 `Workflows.Generators` 必须同版本**——源生成器与运行时不同版本时，
   生成的代码调用的方法可能不存在。
4. **MEAI 主版本跟 TFM 走**（net10 ⇒ 10.x）。MEAI 跳大版本会同时改 `ChatOptions` / 中间件契约，
   影响面覆盖整个 Agent 层。
5. **升级后必须跑**：
   ```
   verify-provider-lockstep    # 本矩阵 + 装配 smoke
   verify-tool-approval        # 审批链（ApprovalRequiredAIFunction + UseToolApproval）
   verify-agent-eval           # 行为回归
   verify-otlp-trace           # 观测出口
   ```
6. **真机验证六条路径**（smoke 只证明签名在，不证明行为对）：
   Chat Completions、Responses、工具调用、流式、审批弹窗、session 重启恢复。

7. **`Tests/StudioTest/Test.csproj` 必须跟 `Agent` 同版本**：测试工程显式引用旧版会把产品依赖
   反向降级（NU1605 直接报错），更隐蔽的情况是"编译过了但测试跑在另一套运行时上"——测出来的结论不可信。
8. **不要显式引用 `Microsoft.Extensions.DependencyInjection`**：.NET 10 已自动提供（NU1510），
   显式引用只会在升级时制造一个假依赖。
9. **门禁工具自己也要钉版本**：`verify-a2a` 只靠 Agent 传递引用时，bin 里会残留旧 `A2A.dll`
   （时间戳几个月前），表现为运行时 `FileNotFoundException ... Version=1.28.0.0`——
   编译全绿、门禁一半失败，很容易被误判成"升级把 A2A 搞坏了"。

## smoke 覆盖的六条路径

`verify-provider-lockstep` 的 Part B 用假 `IChatClient` 走**与生产同一条装配链**
（`AsAIAgent → AsBuilder → Use(日志/流式/工具中间件) → Build`）：

| 断言 | 覆盖 | 失效症状 |
|---|---|---|
| B1 | 装配链 + 三条中间件 | 启动即炸 / 工具事件不记 |
| B2 | 非流式 `RunAsync` | 聊天直接不可用 |
| B3 | 流式 `RunStreamingAsync` | 界面一直转圈、无输出 |
| B4 | 工具调用闭环（functionCall → 执行 → 回灌） | 模型说"我调用了"但实际没执行 |
| B5 | `ApprovalRequiredAIFunction` 包装 | **危险工具绕过审批**（最危险） |
| B6 | session 创建/序列化/反序列化 | 重启后会话恢复失败、历史丢失 |
