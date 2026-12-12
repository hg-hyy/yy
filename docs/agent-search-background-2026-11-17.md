# 「搜索没有在后台进行，会话一直保持」—— 日志诊断（2026-11-17 10:34~10:35）

> 现象：让 Agent 搜索文件，它没有走后台，会话一直停在「正在处理」。
> 结论：**`SearchFiles` / `CheckBackgroundJob` 这两个工具从来没进过任何模式的默认工具集**，
> 面板里也没有它们 ⇒ 未勾选 ⇒ 不构造 ⇒ 挂载不到。模型只剩 `run_shell` 一条路，
> 于是连做 9 次 `Get-ChildItem -Recurse` 全盘递归，每次 2.5~16 秒、输出 6 万字符。

---

## 一、证据

### 1. 全天 `SearchFiles` 调用次数 = 0

`logs/ToolCallLogs/20261117.log` 里 grep `SearchFiles`：**0 次**。模型没有"选了同步模式"，它压根没有这个工具。

### 2. 用的是 shell 全盘递归，而且反复做

| 时间 | 工具 | 耗时 | 结果 |
|---|---|---|---|
| 09:38:12 | `run_shell` | 15,878 ms | 文件名含「系统构成」的清单 |
| 10:34:01 | `run_shell` | 4,197 ms | `Get-ChildItem -Path $base -Recurse -File` |
| 10:34:12 | `run_shell` | 6,924 ms | 结果 65,569 字符 → 剪枝到 3,182 |
| 10:34:59 | `run_shell` | 2,517 ms | 桌面递归，结果 64,846 字符 |
| 10:35:15 | `run_shell` | … | 又是一次全盘递归 |

同一时刻的卡住检测已经在喊：

```
10:34:12 [StuckDetector] 同一调用「run_shell(...)」在最近 12 次里重复了 8 次，窗口内只有 4 种不同动作
10:35:01 [StuckDetector] …重复了 9 次…
```

### 3. 挂载清单里没有搜索工具

```
10:35:01 [ToolLoggingMiddleware] call 28 tool(s): GetActiveToolsList, ReadFile, ListDirectory,
SummarizeTree, WebSearch, ReadUrl, OpenResource, RunPythonSandbox, CreateFile, CreateProductVersion,
RunShellCommand, RunScript, run_shell, RequestTools, …（共 28）
```

`SearchFiles`、`CheckBackgroundJob` 都不在。`Toolconfig.json` 里 `test`(67 个) / `chat`(34 个) 两个白名单也都没有这两个名字。

---

## 二、根因（三层，缺一层都不会是现在这个样子）

### ① 工具只进了「路由目录」，没进「默认勾选」

`ToolRoutingCatalog` 里有 `SearchFiles`（还同时归了「通用执行」和「文件读取」两组），
但 `ChatModeCatalog` 的 `BaseTools` / `BridgeTools` / `SelectionTools` / `GenerationTools` 里**一个都没有**。

这两张表是**两套东西**：

| 表 | 作用 | 漏了会怎样 |
|---|---|---|
| `ToolRoutingCatalog.Groups` | 按意图决定"本轮挂哪些"（前提是工具已构造） | 每轮全量发 schema（有门禁守着） |
| `ChatModeCatalog.DefaultTools(mode)` | 决定"这个模式默认勾哪些"（构造期过滤） | **面板里没有这个工具 ⇒ 永远不构造 ⇒ 路由挂不上** |

上一轮的 `GenerateTestPlan` 是同一类事故的另一半（它在默认集里、却被面板保存覆盖掉）；
这次更彻底：它根本没进过默认集。

### ② 意图词表里"文件读取"没有任何"搜索/查找"词

`IntentLexicon.RouteFileRead` 原来是：`读文件 / 读一下 / 列目录 / 文件内容 / 读配置 / 看源码 / cat / readfile / 检索文档`。
用户说「帮我搜索 024系统构成.md」时，命中的是 `RouteWebSearch`（它有裸词「搜索」）⇒ 只挂联网搜索。

### ③ 提示层没有"优先顺序"

`WorkflowHintsProvider` 的「工作区资源读取 SOP」原文是
`ListDirectory → ReadFile`，没提搜索，更没提"不要用 shell 递归"。模型手上只有 `run_shell` 时，
这是它最熟的路——**它并不知道这条路很贵**（一次 6 万字符、耗时 4~16 秒）。

---

## 三、修复

| # | 改动 | 文件 |
|---|---|---|
| 1 | `BaseTools` 加入 `SearchFiles` / `CheckBackgroundJob`（聊天 + 测试模式默认都有） | `ChatModeCatalog.cs` |
| 2 | `DefaultToolsVersion` 2 → **3**（老配置槽位才会补入这两个） | 同上 |
| 3 | `RouteFileRead` 补词：`搜索 / 查找 / 搜一下 / 搜文件 / 找文件 / 搜代码 / grep / find / 文件名` | `IntentLexicon.cs` |
| 4 | 读取 SOP 写明优先顺序：先 `SearchFiles(pattern, glob[, background=true])`，**禁止** `Get-ChildItem -Recurse` | `WorkflowHintsProvider.cs` |
| 5 | 卡住提示：重复的是 shell 递归时，直接点名 `SearchFiles(background=true)` | `StuckDetector.cs` |

关于 ③ 里刻意让「搜索」同时命中两组：**两条都是只读、都便宜**，宁可多挂一组 schema，
也不要再出现"想找文件却只有一个网页搜索工具"。

## 四、验证

| 项 | 结果 |
|---|---|
| `verify-bg-jobs` | 52 → **55**（B46 默认集必须含两工具 / B47 版本已升 / B48 提示里有 SearchFiles） |
| `verify-agent-budget` | 27 → **28**（T28 shell 递归时给具体替代） |
| `verify-all.sh` | **14 套件全绿** |
| 单测 | `StuckDetectorTests` 14 → **16**（shell 递归给具体替代 / 其它工具不塞"找文件"建议）；相关 6 类 **90 项 0 失败** |
| 意图词 | `verify-tool-routing-coverage` 21/0（新词不破坏关键词单一真源） |

## 五、用户要做的事

**重启产品**。启动时会打印：

```
「测试模式」默认工具集升级到 v3：补入 2 个（现共 69 个）
```

之后「搜索 xxx」会走 `SearchFiles`（ripgrep）；大范围搜索时模型会自己加 `background=true`，
**先结束本轮**，跑完由收件箱叫醒它再汇报——这正是你原来期待的行为。

## 六、仍存在的一个取舍（要不要改，你说）

`SearchFiles` 的 `background` 默认仍是 `false`：

- **同步**：结果当场拿到，能接着推理；代价是这几秒里会话是"忙"的（rg 通常 < 2 秒，可接受）。
- **后台**：立刻返回、跑完通知并要求 agent 再起一轮；小搜索会多一次往返与一条通知。

现在由模型按规模自己选（SOP 里写了"大范围用后台"）。如果你希望**所有搜索都默认后台**，
把 `SearchFile` 的默认值改成 `true` 即可——但那会让"搜一下 xxx"这类小动作也变成两轮，
我倾向保持现状，只在提示层引导。

---

## 七、定版变更（2026-11-17 10:57，用户决定）

> 用户原话：**「rg 作为内置工具，不用勾选，不用后台」**。上面第六节的两个取舍按此定版。

| 项 | 之前 | 现在 |
|---|---|---|
| 是否要勾选 | 只在模式默认集里（历史勾选清单没有 ⇒ 面板见不到） | **锁进核心工具**（`coreTools`）：任何模式、任何配置都开箱可用，面板里不可取消 |
| 本轮是否挂载 | 由意图组决定（"搜索/查找"命中才挂） | **常驻核心**（`ToolRoutingCatalog.AlwaysOn`）：每轮都在 schema 里 |
| 执行方式 | `background=false` 同步 / `true` 派后台 | **只有同步**：`background` 形参已删除，45 秒超时杀掉并提示缩小范围 |
| `CheckBackgroundJob` | 默认勾选 | 不进默认集（搜索不再产生后台任务，留一个"查后台任务"只会诱导模型去查空表）；工具仍在，需要时可在面板开 |

配套改动：

- `SearchTools.SearchFiles` 删掉 `background` 形参与整个派出分支；`BackgroundTimeoutSeconds` 一并删除。
- 类注释与工具描述改为「常驻内置、同步返回」，提示层（`WorkflowHintsProvider`）与卡住提示（`StuckDetector`）里的 `background=true` 全部去掉。
- 测试：原来的 `Background_ReturnsImmediately_AndDeliversNotice` 改成 `Search_IsSynchronous_AndCreatesNoBackgroundJob`（同步返回 + 不产生后台任务 + 收件箱为空），另加 `SearchFiles_HasNoBackgroundParameter`（反射钉住形参不存在）。
- 门禁：`verify-bg-jobs` B20 改为「搜索工具常驻且同步」、B46 改为「只需 SearchFiles，不需要 CheckBackgroundJob 陪跑」、新增 B49「锁进核心勾选」。

**后台任务设施保留**：`BackgroundJobService` / `AgentNoticeInbox` / 叫醒链路仍在使用（子 Agent 完成通知走的是同一条收件箱），只是不再由搜索触发。
