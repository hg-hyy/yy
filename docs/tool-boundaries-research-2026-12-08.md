# 工具边界调研（2026-12-08）

> 对照：Claude Code 工具搜索/延迟加载、Skills 清单预算、MCP 输出限制；MAF discover/load/unload；FreeHand 极简单工具。
> 本轮只调研，未改产品代码。

---

## 0. 结论先行

1. **"工具边界"在本仓已经分成五层，且每层都有实现与门禁**——不是一项缺失能力，而是一套已经工程化的体系。五层：① 模型可见面（按需挂载）② 执行权限（审批/禁止）③ 数据路径（分类目录/沙箱）④ 跨 Agent 授权 ⑤ 会话归属。

2. **模型可见面这一层做得比主流更完整**：Claude Code 的 tool search 是"只加载名字 → 需要时加载 schema"；本仓同等实现（FindTools 只回索引 / RequestTools 加载 schema），还**多了一个对称的 `DropTools` 卸载入口**（主流只能等会话结束或阈值切换）。有 28 个按需名额 + TTL/LRU + 条件常驻 + 27% 占比的实测账。

3. **唯一值得注意的边界宽松点有两处，都有日志/门禁兜底，不是裸奔**：
   - `filterTools` 空列表 → 回退全量工具集（启动竞态，有 warning 日志，审批边界不因此失守）；
   - "目录未收录的工具一律常挂"（实测 45 挂载 vs 32 常驻，差额 13 个隐性常驻）——已写进 `LastUncatalogued` 诊断名单，可每次核对。

4. **跨 Agent 与会话归属边界已经很强**：子 Agent 能力 = 父 UI 白名单 ∩ 定义声明（再减 Disable），Web 会话归属 fail-closed（查不到 owner 404）。这两层在主流桌面 Agent 里普遍更松。

---

## 1. 五层边界逐层核对

### 1.1 模型可见面边界（工具 schema 占上下文的比例）

| 机制 | 本仓实现 | 落点 |
|---|---|---|
| 按需挂载 | 每次请求前把 `ChatOptions.Tools` 收敛成"常驻核心 + 本轮命中意图组" | `ToolRouting.cs:16` |
| 名字索引 | `FindTools(关键词)` 只回索引不加载 schema（注释明确对标 Anthropic ToolSearch "约 20 token/个"） | `AgentFactoryTools.cs:417-435` |
| 加载 / 卸载对称 | `RequestTools` 加载 + `DropTools` 卸载，均常驻 | `ToolRoutingCatalog.cs:33-41` |
| 名额上限 | `MaxMounted=28` + TTL 6 轮 + LRU 摘除；历史注入也受 `Take(MaxMounted - _activated.Count)` 约束 | `ToolRouting.cs:78,96,238-243,390` |
| 条件常驻 | 有 Goal/任务/笔记/库存在才挂，不占 28 名额 | `ToolRouting.cs:131,269` |
| ephemeral 不进历史 | 任务级工具本轮挂、下轮不自动带 | `ToolRouting.cs:~370` |
| 隐性常驻可见 | `LastUncatalogued` 名单写进路由日志 | `ToolRouting.cs:109-114,293-311` |
| 提示词对齐 | 明确告知"以本轮实际函数定义为唯一能力清单，缺的先调 RequestTools" | `PromptContextProvider.cs:69-78` |
| **实测账** | 工具 schema 占每轮输入 **27%（13,148 中 3,540）**；常驻从 28 涨到 32 后引入条件常驻 | `ToolRoutingCatalog.cs:97-101` |
| 门禁 | `verify-tool-routing-coverage` R1–R13：0 漏收录、32 个工具全在意图组无一进 AlwaysOn、每组有触发词、MaxMounted/记账形状不许回潮 | `verify-tool-routing-coverage/Program.cs` |

### 1.2 执行权限边界

- 三级制：`Regular` / `Explicit`（需审批）/ **`Prohibited`（不问不批不执行）**，禁止时给可执行替代方案（`ToolAccessPolicy.cs:20-31`）。
- `ApprovalRequiredAIFunction` + `UseToolApproval` 中间件，审批请求/决定双落日志。
- 高危命令与不可逆系统破坏 token 级判定；`SECRET_EXFIL`（读凭据 ∧ 发网络）组合拦截。
- `AskUserPolicy.EnterUnattended` 作用域（AsyncLocal）无人在场时不弹窗。
- **回退不破边界**：`filterTools` 空列表回退全量时有明确注释"审批边界由 ApprovalRequiredAIFunction + UseToolApproval 保证，不因回退失守"（`AgentFactory.cs:1306-1317`）。

### 1.3 数据路径边界

- `ReadFile` / `CreateFile` 需 `category`（限定 `FolderCategory` 枚举），路径不越界；
- `ReadExternalFile` 工作区外绝对路径 + 每次审批 + ≤2MB + 文本后缀；
- `SandboxPolicy.AllowsWrite` 路径边界（分隔符前缀比较）+ `FailClosed=true`；
- 子进程环境变量白名单 `ChildEnvironment`。

### 1.4 跨 Agent 授权边界

- `SubAgentToolGrant`：子 Agent 能力 = **父 UI 白名单 ∩ 定义声明 − Disable**；`MayConstruct` / `IsPoolAllowed` / `FilterPoolNames` 三道检查（`SubAgentToolGrant.cs:11,39-102`）。
- 持久 shell 铁律：全工厂只 new 一次，子 Agent 只能拿父注入的 `host.PersistentShell`，不许自建（`AgentFactory.cs:647-722`、`verify-subagent` 门禁）。
- `ToolSetPolicy`（自愈场景）：32 核心 + 按步骤条件追加，四个 schema 合计约 300 token。

### 1.5 会话归属边界

- Web `sessionUsers` 表 + `NormalizeKey`，fail-closed（无 owner → 404）；
- 定时任务文件历史端点各自查归属（今天 Web 回退负向验证的教训）；
- 跨进程租约 + 单流 CAS 防并发。

---

## 2. 主流对照

| 维度 | Claude Code | 本仓 | 判断 |
|---|---|---|---|
| 工具延迟加载 | tool search 默认开：只加载名字 + server instructions，需要时加载 schema | `FindTools` 索引 + `RequestTools` 加载 | ✅ 等价 |
| 卸载能力 | 无对称卸载（阈值/会话切换才重算） | `DropTools` 显式卸载 | ✅ 本仓更强 |
| 常驻预算 | `alwaysLoad` 少数工具常驻；skills 清单 1% 窗口 / 1536 字符 | 32 常驻 + 条件常驻 + 28 按需名额 | ◐ 本仓是绝对数，CC 是比例数 |
| 描述长度限制 | 预加载 4,096 / 按需 16,384 字符（`CLAUDE_CODE_MAX_MCP_DESCRIPTION_LENGTH`） | 无显式工具描述长度上限 | ⚠ 小缺口（见 §3） |
| 输出预算 | 10K token 警告 / 25K 截断 / 超长落文件 | `ToolResultPruner` + `BatchOutput` 24,000 字符 / `read_url` 8,000–24,000 | ✅ 等价（口径不同） |
| 截断工具调用 | — | `TruncatedToolCallGuard`：被 max_tokens 截断的调用一律不执行 | ✅ 本仓更强 |
| 规则粒度 | `Tool(param:value)` 参数级 deny/ask/allow，`deny→ask→allow` 顺序 | 工具名级三级制 + 命令 token 判定 | ◐ 本仓无参数级规则 |
| 极简参照 | — | FreeHand：约 200 词 + 1 个 bash 工具 | 光谱另一端，不适用 |

---

## 3. 缺口与建议（按收益排序）

### P1：工具描述长度上限（小缺口，成本低）

- **现状**：无显式上限；MCP 工具描述来自第三方 server，理论上有超长/投毒空间（与注入调研 P1 的 MCP 描述不可信处理是同一处）。
- **动作**：给工具描述加软上限（对齐主流：预加载 4K / 按需 16K 字符），超长截断并在审批/工具列表标注来源。
- **判据**：与注入调研 P1 合并做，避免重复改 `McpLoader`。

### P2：参数级权限规则（可选，收益取决于场景）

- **现状**：工具名级三级制 + 命令 token 判定已够用；缺 `Tool(param:value)` 那种"只禁止某参数值"的规则。
- **动作**：若出现"允许 ReadFile 但禁止 category=External"这类需求，在 `ToolAccessPolicy.Explain` 加参数级 pattern，**复用现有三级制**，不另建规则体系。
- **判据**：deny 优先、fail-closed、不破坏"禁止时给替代方案"。

### P3：隐性常驻名额收紧（低优先）

- **现状**："目录未收录一律常挂"的兜底导致实测 45 挂载 vs 32 常驻，已有 `LastUncatalogued` 诊断名单。
- **动作**：先观察名单稳定性；若长期固定，考虑把稳定项收录进目录（走 `verify-tool-routing-coverage` R1），而不是改兜底逻辑（改兜底风险高——新工具漏收录就等于模型看不见）。

### 不建议

- 不建议把 28 个按需名额改成 CC 那种百分比预算——本仓已有实测账（27% 占比），绝对数在本仓工具规模下更可控；改比例会让"28 个名额被挤爆"的既有教训重新出现。
- 不建议为对齐 CC 而取消分类目录限制或 `ReadExternalFile` 审批。
- 不建议拆掉 `DropTools`/`FindTools`/`RequestTools` 三件套——这是本仓相对主流的优势。

---

## 4. 与其他调研的关系

- 与 `prompt-injection-and-permission-isolation`：本调研 §1.2/1.5 的权限与归属层是那篇"已具备"结论的细化；两篇的 P1 都指向 MCP 描述处理，建议合并实现。
- 与 `claude-code-tool-coverage-check`：那篇核对"有没有工具"，本篇核对"工具如何被约束"——EditFile 缺口应继承本篇的分类目录 + 审批 + FileHistory 边界。
- 与 `work-plan-2026-12-08.md`：本篇 P1 建议并入批次 B（安全敏感），与权限分类器启用同批。

---

## 5. 一句话收尾

**工具边界是本仓的强项而非短板：五层都有实现、有门禁、有实测账；唯一确定的小缺口是工具描述长度上限（与 MCP 描述不可信处理合并做），参数级规则按需再说。**
