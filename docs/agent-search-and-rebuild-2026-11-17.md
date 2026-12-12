# 「GlobalSearch 未真正挂载」+ 勾选工具后冒出一堆气泡 —— 日志诊断（2026-11-17 09:37 / 09:56）

> 两件事同一天、同一层：**运行时能看到的工具 ≠ 运行时能调用的工具**，以及**重建 Agent 时把历史重画了一遍**。
> 另外顺带定位了 09:38 那次 `HTTP 400 invalid_request_error 10013`。

---

## 一、`GlobalSearch` 到底发生了什么

### 证据（会话消息日志 `logs/sessions/261110104628652.messages.jsonl`）

```
72 user       帮我搜索024系统构成.md
73 assistant  (发起工具调用)
74 tool        Error: Requested function "GlobalSearch" not found.
75 assistant  GlobalSearch 未真正挂载（虽然上一次加载回执提到了它，但函数清单里没有）。改用本地 shell 精确检索。
```

第 74 行是**框架**给的错误：模型调用了一个不存在的函数。第 75 行是模型的自我纠正——它没有瞎说，它看到的确实是两套互相矛盾的信号。

### 根因：`RequestTools` 的池比「真会进请求的清单」大了一圈

`AgentFactory` 里有**两个不同的集合**：

| 集合 | 内容 | 用途 |
|---|---|---|
| `_alltools` | 所有**构造出来**的工具（不看面板勾选） | 曾经被当作 RequestTools 的池 |
| `tools` | 白名单过滤后、真正写进 `ChatOptions.Tools` 的那批 | 进请求、也决定**调用映射**（invoker） |

旧的 `RequestTools` 从 `_alltools` 取：

```csharp
var requestPool = _alltools.Where(t => !p2Disabled.Contains(t.Name)).ToList();
```

于是模型请求「文件读取」时，`GlobalSearch`（面板没勾选）也被塞进本轮 `context.Options.Tools`，回执写「已加载：…GlobalSearch…」。**但 `FunctionInvokingChatClient` 的调用映射是在建 Agent 时按 `ChatOptions.Tools` 建好的**——运行时往 options 里加一个函数对象，只让模型"看见了 schema"，并没有给这个函数注册 invoker。模型一调用，就是第 74 行那句 `Requested function "GlobalSearch" not found.`。

> 换句话说：**schema 是每轮现拼的，invoker 是建 Agent 时固定的**。两边一旦不一致，就出现「模型说它有、系统说它没有」。
> 反过来，路由按意图"暂时摘掉"的工具之所以还能被 RequestTools 捞回来，正是因为它们**本来就在 `ChatOptions.Tools` 里**（invoker 齐全），只是本轮没出现在 schema 里。

### 修

```csharp
// 池 = 白名单 ∩ 未被全局否决；并且是「真会进请求」的那份清单
var requestPool = tools.Where(t => !p2Disabled.Contains(t.Name)).ToList();
tools.Add(AgentFactoryTools.GetDynamicTools(() => requestPool, toolRouting.Activate));
```

配套两处措辞（上一轮已加，这次补全）：回执里**同时列出"这一类别还有哪些没启用"**，别让模型自己下一轮去发现落差。

```text
已加载：ReadFile、ListDirectory
（另有 GlobalSearch 本次没有启用：需要它们请让用户在工具面板勾选。）
```

---

## 二、勾选工具后为什么冒出一堆「工具调用」气泡

### 证据（`logs/TestStudio.log` 09:56:49）

```
09:56:49.409 [ChatPanel] 工具面板关闭：检测到工具勾选变化，重建 Agent...
09:56:49.458 [AgentFactory] [工具路由] 已启用：共 74 个工具...
09:56:49.581 [ChatPanel] 已从会话日志恢复 2 条结局提示
09:56:49.581 [ChatPanel] 工具面板关闭 加载会话成功: 你好，简单介绍下你能（60 条历史）
```

### 根因：重建 Agent 顺带把历史整段重画了

`RebuildAgent`（工具勾选 / 切模型都会走）→ `RestoreSessionAsync(CurrentSessionId)`：

```csharp
Messages.Clear();
foreach (var item in historyItems) Messages.Add(item);
```

而历史恢复的渲染规则和实时流式**不一样**（`AgentService.LoadHistoryAsync`）：

- 实时流式：工具调用**内联**在助手气泡里；
- 恢复历史：中间态被压缩成**独立气泡**「🔧 调用了工具：ReadFile、ListDirectory」。

于是一段 60 条的对话在"重建"前后长得完全不同 —— 用户看到的是屏幕上突然多出一大片工具气泡。**重建只是换 Agent（工具集），历史一个字都没变。**

### 修

加一个「界面上当前显示的是哪个会话」的标记（`_renderedSessionId`），同一会话已显示过就不重画，只重绑 Agent：

```csharp
var alreadyRendered = string.Equals(_renderedSessionId, sessionId, StringComparison.Ordinal)
                      && Messages.Count > 0;
```

判据选「已渲染的会话 id」而不是"这次是不是重建"：切会话、清空、删会话都会让 `Messages` 变空或换 id，这两种情况下自然对不上，照旧重画。

---

## 三、顺带：09:38 那次 `HTTP 400 invalid_request_error 10013`

`ChatClientMiddleware` 的失败转储里写着：

```
[4] assistant: text:0字符+TextReasoningContent×6 ...
...
⚠ 含多模态 content（list 形态）的消息 16 条
Tools: 35 个；MaxOutputTokens: 8192
```

`TextReasoningContent` 被打包成 **content 数组**回传给了端点。DeepSeek 对推理内容回灌直接 400（10013），GLM coding 端点对应 1210。而旧实现只在「审批往返轮」降级时才顺手丢 reasoning —— 普通工具循环（这次 7 连 `run_shell`）一路把它全带上了。

**修**：`SanitizeMessagesForEndpoint` 里**无条件**摘掉 `TextReasoningContent`（只含 reasoning 的消息整条丢弃，保留 tool_call / 正文 / 结果）。

顺带省 token：reasoning 往往比正文长好几倍，对下一轮推理没有信息量。

---

## 四、修复清单

| # | 改动 | 文件 |
|---|---|---|
| 1 | RequestTools 池改为「白名单 ∩ 未否决」（= 有 invoker 的那批） | `AgentFactory.cs` |
| 2 | 回执同时报「同类还有哪些没启用」，不让模型下一轮才发现落差 | `AgentFactoryTools.cs` |
| 3 | 重建 Agent 不重画同一会话的历史（`_renderedSessionId`） | `ChatPanelViewModel.cs` |
| 4 | 无条件摘掉 reasoning 再发请求（400/1210 的直接来源） | `AgentMiddlewares.cs` |

## 五、验证

| 项 | 结果 |
|---|---|
| `verify-all.sh` | **14 套件全绿** |
| `verify-tool-routing-coverage` | R21 改判「池不超出会进请求的清单」→ 21/0 |
| `verify-subagent` | 同一判据同步 → 205/0 |
| `verify-agent-budget` | T25/T26/T27 新增 → **27/0** |
| `EndpointSanitizeTests`（新） | 5 项：reasoning 永不回灌 / 摘完仍保持 tool_call 配对 / 纯 reasoning 整条丢 / 普通消息不动 / 审批轮降级 |
| 相关测试类回归 | 7 类 **89 项 0 失败** |

## 六、用户要做的事

1. **重启产品**：这是代码级修复（池、渲染、清洗三处），不重启拿不到。
2. `GlobalSearch` 现在通常**不用再开**：同目录里已经有更合适的 `SearchFiles`（ripgrep，支持 `background=true` 后台跑、完成后叫醒）。`GlobalSearch` 是产品内的全文检索（走工作区索引），要它就在工具面板勾选。
3. 若再看到「已加载：X」之后报 `Requested function "X" not found.`，那是**新的一类漂移**：说明有人又往 options 里塞了没注册 invoker 的工具。把日志给我即可定位（这条判据现在有门禁守着）。

## 七、仍未做

- `GetActiveToolsList` 输出的「未启用」段是按**方法名反射**列的，可能与真实白名单有细微出入（比如 MCP 工具不在反射范围）。要彻底准确需要一份「工具注册表」：把 `GetBuiltinTools` / `GetExtraTools` / MCP / 技能函数统一登记，构造期即产出 `name → invoker` 映射。那是一次中等重构，收益是"工具可见性与可调用性永远一致"。
- 历史恢复的「🔧 调用了工具」气泡仍然存在（切换会话时该看到）。若嫌吵，可把**连续多轮工具调用**折叠成一个可展开的"执行了 N 步"，属于展示层改动。
