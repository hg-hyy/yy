# 提示词注入与权限隔离调研（2026-12-08）

> 对照：OWASP LLM01:2025、NIST AI 100-2 E2025、Claude Code 权限模型、主流 Agent 纵深防御实践；TestStudio 现状逐文件核对。
> 边界：注入无法根治，工程目标是**限制注入成功后的爆炸半径**。本轮只调研，未改产品代码。

---

## 0. 结论先行

1. **TestStudio 的"权限隔离"做得比主流更细，不是缺口。** 有完整的 `Prohibited`（不问不批不执行）、不可逆系统破坏判定、凭据外泄组合拦截（SECRET_EXFIL）、四套 OS 级沙箱、fail-closed、子进程环境变量白名单、路径边界。而且立场正确——安全纪律写在技能里明确说"**系统提示词不是安全边界，权限在代码里强制**"（`security-and-hardening/SKILL.md:162`），与 OWASP 一致。

2. **真正的缺口在"提示词注入的架构级防御"，且它被误当成"给模型看的纪律"。** 现有注入防护是 `source-driven-development` / `security-and-hardening` 两个技能里的文本指引（"fetched content is data"），**没有任何确定性代码**：没有运行时注入检测、没有 Spotlighting 分界符、没有把 MCP 工具描述当不可信输入处理、没有上下文组装后的整体检测、没有 Agents Rule of Two 的能力组合约束。模型读到的网页/PDF/工具结果仍可能直接携带指令。

3. **最有价值、成本最低的一步：把 `AgentPermissionClassifier` 从默认关闭打开并接到正确位置。** 它已实现（用快/思考两个分类器客户端判定工具调用是否与用户请求一致），但 `PermissionClassifierEnabled=false` 默认关。这正是 Claude Code `auto` 模式"后台分类器检查动作是否与请求一致"的同构机制——**代码已在，只差启用与接线**。

4. **第二有价值：`SECRET_EXFIL` 的思路可以推广成"能力组合闸门"雏形。** 现在只拦"读凭据+发网络"一种组合；主流的 Rule of Two（不可信输入 / 敏感数据 / 对外通信，一个会话最多两项）是通用原则。可先做检测与提示，不必一刀切拦截。

---

## 1. 权威框架要点（决定判据的部分）

| 框架 | 要点 | 对本仓的意义 |
|---|---|---|
| OWASP LLM01:2025 | 提示注入居首；**多模态**（图片内嵌指令）为新增攻击面 | Web 预览图片/Markdown 入口需纳入威胁模型 |
| NIST AI 100-2 E2025 | 纳入对抗机器学习分类 | 评测需含自适应攻击，不只静态 payload |
| Agents Rule of Two（Meta） | 不可信输入 / 敏感数据 / 对外通信，会话最多同时两项，否则需人工批准 | 可作为会话级能力组合检查的判据 |
| 致命三要素 | 私有数据 + 不可信内容 + 对外通信同时存在＝高危 | 与 RAG + 网络工具 + 本地文件组合直接相关 |
| 纵深防御共识 | 工具权限收敛 > 人审 > 输出校验 > Spotlighting > 检测器（越靠前越确定） | 本仓强在权限收敛，弱在检测与数据标记 |
| 自适应攻击（Nasr 2025） | 12 种近期防御被自适应攻击绕过，多数成功率 >90% | 不要把"分类器/Spotlighting"当安全边界 |
| MCP 工具投毒 | 第三方工具 `description` 可藏指令；界面不显示 | 本仓 MCP 描述未做不可信处理 |

**一句话**：模型训练/提示改写/检测器都只是降低概率；**可证明的保护来自架构**——让不可信数据无法决定执行哪些动作（权限在确定性代码里 + 最小权限 + 出口白名单 + 显示真实参数的人工确认）。

---

## 2. TestStudio 现状核对

### 2.1 已具备（且比主流更细）

| 能力 | 落点 | 评价 |
|---|---|---|
| 工具访问三级制 | `ToolAccessPolicy.cs`：Regular / Explicit / **Prohibited** | Prohibited＝不问不批不执行，比主流 deny 更明确 |
| 不可逆系统破坏拦截 | `IrreversiblePatterns`、`RmIsIrreversible`、命令 token 级判定 | 根/家/系统盘、整盘删、关机重启一律拒绝并给替代方案 |
| 凭据外泄组合拦截 | `Explain()` 的 `SECRET_EXFIL`：SecretSource ∧ NetworkSink | **Rule of Two 的一个具体实例**，主流产品少见这么明确 |
| 子进程凭据隔离 | `ChildEnvironment.cs`：环境变量白名单（非黑名单） | 比主流更严；注释明确"任何凭据都不该出现在子进程环境" |
| OS 级沙箱四套 | `RestrictedTokenSandbox` / `AppContainerSandbox` / `JobObjectSandbox` / `SandboxGuard` | 进程级 FS/写入边界，印证 `agent-gap-verification` §3 的结论 |
| 沙箱 fail-closed | `SandboxPolicy.FailClosed=true`；`AllowsWrite` 路径边界 + 分隔符前缀比较 | 拒绝优先、路径穿越防护 |
| 审批双落日志 | `AgentLogKind.Approval`，请求先落再决定 | 对齐 MAF DevUI 判据 |
| 无人值守作用域 | `AskUserPolicy.EnterUnattended`（AsyncLocal）+ 装配期剔除需审批工具 | 防"半夜弹窗没人点"，比主流定时任务的权限处理更细 |
| 用户确认绑定参数 | 审批对话框显示完整参数，`DecideByPolicyAsync` fail-closed | 符合"确认必须绑定精确操作和参数" |
| 提示分层与纪律 | `PlanModeContextProvider`、`ToolAccessPolicy`、SKILL 安全纪律 | 但见 §2.2——这是概率层，不是边界 |

### 2.2 缺口（架构级注入防御）

| 缺口 | 现状证据 | 风险 |
|---|---|---|
| **运行时注入检测** | 源码无 `injection detect`/canary/spotlight 命中；只有 `AgentPermissionClassifier`（默认关闭） | 网页/PDF/工具结果携带的指令直接进入上下文 |
| **MCP 工具描述当不可信输入** | `McpLoader` 无描述净化/标记 | 第三方 server 可在 description 藏指令，界面不显示 |
| **上下文组装后整体检测** | 无；逐通道都没有，更没有组装后 | 跨通道分片注入（FreeBuf 2026-09 实测）无法发现 |
| **不可信数据标记（Spotlighting）** | 仅技能里文本指引"fetched content is data"，无运行时分界符 | 模型无法可靠区分指令与数据 |
| **能力组合（Rule of Two）通用化** | 只有 `SECRET_EXFIL` 一种固定组合 | RAG + 网络 + 本地文件的三要素组合无会话级检查 |
| **权限分类器默认关闭** | `ConfigModel.PermissionClassifierEnabled=false`，`AgentFactory.cs:2054` 仅在开启时注入 | 现成的"动作与请求一致性"检查没用上 |
| **多模态注入** | 图片/Markdown 预览入口无注入检测 | OWASP 2025 新增攻击面 |

---

## 3. 对照主流：一句话结论

- **Claude Code**：权限规则 `deny → ask → allow`（第一个匹配胜出，deny 优先）、`Tool(param:value)` 参数级匹配、5 种模式（default/acceptEdits/plan/dontAsk/bypassPermissions）、**"权限由 Claude Code 强制而非模型"**。`bypassPermissions` 仅限隔离环境、可被管理策略禁用。
- **本仓对应**：`ToolAccessPolicy` 的 Prohibited 等价于 deny 且带替代方案；`ApprovalRequiredAIFunction` 等价于 ask；白名单工具等价于 allow。缺的是**参数级规则**（如 `Bash(npm run build)`）与**可配置的规则顺序**，但现有三级制对本仓场景够用。
- **本仓多出的**：OS 级沙箱、子进程凭据白名单、无人值守作用域——这些是主流桌面 Agent 普遍没有的。

---

## 4. 落地建议（按收益排序）

### P0：启用并接好权限分类器（代码已在，收益最高）

- **动作**：评估将 `PermissionClassifierEnabled` 默认打开的风险与误判率；确认 `AgentPermissionClassifier` 的判定结果真正影响工具执行（而非只记日志）。
- **判据**：① 分类器拒绝时工具不执行（fail-closed）；② 分类失败/超时按拒绝或提示处理，不放行；③ 有开关与回滚；④ 用一组"请求 vs 动作"一致/不一致样本回归误判率。
- **收益**：用现成代码补上"后台检查动作是否与请求一致"这一层，正好对冲间接注入——成本远低于新建检测器。

### P1：把 MCP 工具描述标记为不可信输入

- **动作**：MCP 工具加载时对 `description` 做不可信标记/净化（去 `IMPORTANT:` 式指令、控制字符、超长文本），并在审批/工具列表里展示原样的来源标注。
- **判据**：第三方 description 中的指令性文本不得进入系统提示层级；有负向测试（注入 payload 不被当成指令）。

### P2：能力组合提示（Rule of Two 雏形）

- **动作**：会话级检测"不可信内容源（网页/RAG/外部文件）+ 敏感数据访问 + 对外通信"三者是否同时启用，命中时提示或升级审批，不一刀切。
- **判据**：只提示不阻断（避免误伤），但要在审计日志里留痕；先看 `SECRET_EXFIL` 的误报数据决定推广范围。

### P3：运行时注入检测与 Spotlighting（谨慎，别当边界）

- **动作**：在上下文组装完成后做一次整体检测（而非逐通道），配合外部内容分界符标记为数据。
- **判据**：明确标注"降低概率，非安全边界"；用自适应攻击样本回测，不只看静态 payload。

### 不建议

- 不建议把系统提示加固当防护（本仓技能已正确说明它不是边界）。
- 不建议为对齐 Claude Code 而引入 `bypassPermissions` 模式——本仓有 OS 沙箱 + Prohibited，没必要开这个口子。
- 不建议新建第二套审批/权限体系——复用 `ToolAccessPolicy` + `ApprovalRequiredAIFunction` + `AskUserPolicy`。
- 不建议把检测器结果作为"放行"依据——只作为"升级审批"信号。

---

## 5. 与其他调研的关系

- 与 `work-plan-2026-12-08.md`：本调研的 P0（权限分类器启用）建议插入**批次 B（近期）**，与"浏览器回执语义对齐"同批——两者都是"安全敏感 + 先核对后实现"。
- 与 Alma 复核：Alma 的 Chrome Relay 继承真实登录态 + Server `ALMA_TOOL_APPROVAL=auto` 是典型的高危能力组合；本仓浏览器只用内置窗口、`ReadExternalFile` 每次审批，风险面更小。
- 与去 MAF 方案：权限/审批属于 L1 能力层（MEAI 抽象），换内核时自动继承，不随内核改动。

---

## 6. 一句话收尾

**权限隔离已经很强，缺的是注入的架构级防御；最快的收益是把默认关闭的权限分类器启用并验证它真能拦住工具执行——这是"代码已在、只差接线"的最高性价比项。**
