# 「没有测试方案生成工具」——日志诊断与修复（2026-11-17 09:26~09:29）

> 现场：产品 `TestStudio.exe` 运行中，用户让 Agent 生成测试方案，Agent 最后回答**「没有测试方案生成工具」**。
> 结论：工具在产品里、也在测试模式的默认清单里，但**这一轮构建 Agent 时没被勾选**，于是它根本没被构造；
> 而 `RequestTools` 把这种「未启用」回答成了「没有匹配到类别」，模型据此认定"这个能力不存在"。

---

## 一、日志证据链

### 1. 挂载清单里"少了那一个"

`logs/TestStudio.log` 09:26:49 的 `[ToolLoggingMiddleware] call 35 tool(s)`：

```
GetActiveToolsList, ReadFile, ListDirectory, SummarizeTree, WebSearch, ReadUrl, OpenResource,
RunPythonSandbox, CreateFile, CreateProductVersion, RunShellCommand, RunScript,
GenerateTestCases, GenerateSmokeTests, GenerateScenarios, GenerateTestFlow,
GenerateApiTests, GenerateScript, GenerateReport, run_shell, RequestTools, ...
```

7 个生成工具都在，**唯独没有 `GenerateTestPlan`**。这不是随机现象：同一份清单在 09:26~09:28 的 6 次请求里一模一样。

### 2. 模型两次请求工具都拿到自相矛盾的回答

`logs/ToolCallLogs/20261117.log`：

| 时间 | 调用 | 返回 |
|---|---|---|
| 09:26:49 | `RequestTools("子Agent")` | `没有匹配到类别「子Agent」。可用类别：… / 子Agent / …` |
| 09:28:54 | `RequestTools("资源选择")` | `没有匹配到类别「资源选择」。可用类别：… / 资源选择` |

同一条消息里既说"没有这个类别"，又把该类别列进"可用类别"。模型能得出的唯一结论是：这个类别填了也没用 ⇒ 这个能力不存在。

### 3. 模型的行动轨迹

```
09:26:49  RequestTools(子Agent)   ← 失败
09:26:49  ListDirectory(PRDocuments/DSDocuments/TestPlans)  ← 改走文件
09:27:48  AskUser(工作区/产品)     ← 开始正常访谈
09:28:00  AskUser(被测系统)
09:28:10  AskUser(测试类型)       ← 「仅功能测试」
09:28:20  AskUser(环境)           ← 「有环境，信息稍后给」
09:28:40  AskUser(周期人力)       ← 「1 人 3 天」
09:28:47  AskUser(交付程度)       ← 「方案本身即可」
09:28:54  RequestTools(资源选择)  ← 又失败
09:28:59  （无工具调用）⇒ 直接作答「没有测试方案生成工具」
```

需求其实已经问全了，只差最后一步"生成"。**它不是不会用，是拿不到。**

---

## 二、根因（两层）

### 第一层：保存的工具清单缺一项，而工具池是按它过滤构造的

`Toolconfig.json`（产品 bin 下）：

| 键 | 内容 |
|---|---|
| `chatMode` | `Test` |
| `enabledToolsByMode.test` | **65 个**，含 `GenerateTestCases/SmokeTests/…/Report`，**不含 `GenerateTestPlan`** |
| `lastEnabledTools` | 同样不含 |
| `modeDefaultToolVersions` | `{ "chat": 1, "test": 1 }` |

`AgentFactory` 只构造「白名单里可能出现」的工具（省反射 + schema 成本）：

```csharp
IReadOnlyCollection<string>? p2ConstructFilter = filterTools is { Count: 0 } ? null : filterTools;
```

⇒ `GenerateTestPlan` 没进池 ⇒ 工具路由挂不上（它只挂"池里存在"的）⇒ `RequestTools` 也取不到。

### 第二层：默认集补齐机制靠人记，且已经漏了

`ChatModeCatalog` 有一套「一次性把默认集补进已保存清单」的机制，触发判据是 `DefaultToolsVersion`：

```csharp
if (versions.TryGetValue(key, out var applied) && applied >= ChatModeCatalog.DefaultToolsVersion) return;
```

配置里 `test = 1`，常量也是 `1` ⇒ 判据永远成立，**再也不会补**。而默认集在这之后变过（`GenerateTestPlan` 进了 `GenerationTools`），常量没跟着 +1。注释里写着"加工具必须 +1"——这次就是没 +。

`logs/archive/20261115/TestStudio.log` 有当时的证据：`「测试模式」默认工具集升级到 v1：补入 49 个（现共 66 个）`。现在是 65 ⇒ **之后被面板保存覆盖掉了一个**，正好是它。

### 第三层（放大器）：`RequestTools` 把三种不同的事说成一句话

```csharp
if (tool is null) continue;              // 工具没构建
...
return $"没有匹配到类别「{description}」…";   // ← 无论哪种原因都落到这里
```

- 类别拼错 → 该换类别；
- 类别对但工具未启用 → **换类别永远试不出来**，只能让用户去面板勾选；
- 已经挂载 → 直接调用即可。

三者处置完全不同，却共用一句话。模型的"没有这个功能"是这句话的直接后果，不是它乱说。

---

## 三、修复

| # | 改动 | 文件 |
|---|---|---|
| 1 | **`RequestTools` 三态回答**：类别不存在（列可用类别）/ 工具本次未启用（点名名字 + "请用户在工具面板勾选" + "不是不存在" + 列出同类已可用的）/ 已全部挂载（直接用） | `src/Agent/Tools/AgentFactoryTools.cs` |
| 2 | **`GetActiveToolsList` 增加「存在但未启用」段**：模型可自查"这个能力是没开还是真没有"，并据此说对话 | `src/Agent/Tools/BuiltinTools.cs` |
| 3 | **默认集补齐加内容指纹** `DefaultToolsSignature`（FNV-1a，跨进程稳定；不能用 `string.GetHashCode`）：版本没 +1 也能靠指纹触发一次补齐 | `ChatModeCatalog.cs` / `ConfigModel.cs` / `ChatPanelViewModel.cs` |
| 4 | **`DefaultToolsVersion` 1 → 2**：本次数据修复，重启即把 `GenerateTestPlan` 补回 | `ChatModeCatalog.cs` |
| 5 | **卡住检测排除 `AskUser`**（本次日志里的误报）：连续追问是澄清，不是空转 | `StuckDetector.cs` |

### 关于卡住检测的那条误报

09:28:54 我们的新检测器报了：

```
同一调用「AskUser({"choices":…})」在最近 12 次里重复了 6 次，窗口内只有 4 种不同动作
```

机制没错（窗口 12、不同动作 4 ≤ 12/3），但**判据对象错了**：那 4 个问题内容各不相同，是缺信息时的正确动作，墙面不会因为提问而移动。现在 `AskUser` 不参与 churn 统计（仍计入消息，只是不算"空转"）；反复撞同一堵墙时照样会提示。

---

## 四、验证

| 项 | 结果 |
|---|---|
| `verify-tool-gap` | 18 → **25 PASS / 0 FAIL**（新增 T17~T23：三态回答、未启用可见、指纹稳定性） |
| `verify-all.sh` | **14 套件全绿** |
| `ChatModeCatalogTests` | 7 → **12 项**（版本 ≥2、指纹稳定/编码条数/跨模式不同、MergeDefaults 幂等、用户自定义勾选不被删） |
| `StuckDetectorTests` | 12 → **14 项**（连续 AskUser 不判卡住、提问不掩盖真重复） |
| 相关门禁 | `verify-tool-approval` 82/0、`verify-subagent` 205/0、`verify-tool-routing-coverage` 21/0 |

---

## 五、用户需要做的一件事

**重启产品**。启动时 `ApplyModeDefaultsOnce` 会发现 `test` 模式的指纹缺失/不匹配，补入 `GenerateTestPlan` 并落盘（日志会出现一条 `「测试模式」默认工具集升级到 v2：补入 1 个`）。

不想重启也可以手动开：右侧「工具」面板 → 「生成工具」分类 → 勾上 `GenerateTestPlan`。

### 这次为什么值得改代码而不只是补配置

只补配置能救这一台机器；下次谁再往默认集里加工具、又忘了 +1，**同样的"模型说没有这个功能"会再来一次**，而且依然没有任何报错。指纹把这条靠人记的规则换成了自检。

### 仍未做的

- 工具白名单是「构造期过滤」，所以**未启用的工具在运行时无法被 `RequestTools` 动态补上**（池里没有对象）。要做到"请求即启用"需要把构造从白名单驱动改成按需构造，代价是要么每轮全量反射（贵），要么给每个类别写惰性工厂（大改）。当前用"如实告知 + 让用户勾选"覆盖，成本最低。
- `verify-tool-routing-coverage` 只校验"目录里的名字都归了组"，**不校验"归了组的名字真的能构造出来"**。要补这条，得把工具构造抽成可枚举的注册表（现在散在 `GetBuiltinTools` + `GetExtraTools` 两处反射里）。
