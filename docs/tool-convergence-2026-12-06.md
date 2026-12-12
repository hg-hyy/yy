# 工具收敛：为什么没直接合并，以及本轮做了什么（2026-12-06）

- 背景：按 2026-12-05 的建议优先级（浏览器 24→8 / 安全 18→7 / SOS 22→8 / 命名统一）推进。
- 结论：**这三项都是实现层重构，不是路由表能改的**。本轮交付了同方向上低风险、可测量的
  「单调挂载 TTL」，实测把长会话的挂载数从 47 降到 28；实现层合并单独排期（§4）。

---

## 1. 为什么不能只改路由表

### 1.1 浏览器是**三套真实实现**，且 SOP 依赖其中一套

| 实现 | 工具 | 来源 |
|---|---|---|
| 基础 | BrowserOpen / BrowserClick / BrowserType / BrowserGetText / BrowserScreenshot / BrowserEval / BrowserClose | `BuiltinTools.cs` |
| 协同 | BrowserPages / BrowserSnapshot / BrowserReadText / BrowserSwitchFrame / BrowserClickText / BrowserClickIndex … | `BrowserCoDriveTools.cs` |
| 智能 | SmartClick / SmartType / SmartWaitForSelector / SmartAssert / SmartGetText / SmartScreenshot / QuickNavigate / SwitchToIframe … | `PlaywrightTools.cs` |

- 引用 27 个、去重 24 个；其中 `BrowserOpen` / `BrowserType` / `BrowserScreenshot` 被 2 个组共享。
- 同义动作：**点击 5 种**（BrowserClick / BrowserClickText / BrowserClickIndex / SmartClick / ClickByText）、
  **取文本 3 种**、**切框架 3 种**。
- `src/Agent/Resources/SOP.md` 与 `DefaultSkills/browser-testing-and-debugging/SKILL.md`
  **直接引用 `SmartClick` 等名字**。从路由表删掉 = 模型调不到 = SOP 断裂。
- 三套的语义也不同：协同那套要求"先 Snapshot 拿编号再点"，基础那套是选择器直点。
  合并必须先定义统一语义（`target: selector|text|index` + `mode`），再迁移 SOP 与审批策略。

### 1.2 安全 18 个有**依赖链**

`连接扫描器 → 选目标 → 起扫 → 查进度 → 出报告 → 分析/误报`。
拆成子组后，用户说"扫一下漏洞"只会挂"扫描"子组，**没有 ConnectGvm** ⇒ 模型无法先连接。
所以安全的正确做法不是"拆细"，而是"**按任务状态常驻**"（扫描进行中才挂满 18 个），
需要接 `GvmService` 的运行状态 —— 属于功能改动。

### 1.3 SOS 22 个有**读写依赖**

`列目录/搜文件 → 签出 → 修改 → 签入`。按"读/写"拆组会让"签入"那轮没有"查文件"能力，
模型定位不到文件。同理，只合并**同向的细碎动作**（如 `SosGetDatabases/GetProjectTree/GetFileList`
合成 `sos_query(scope)`），读写边界必须保留（审批粒度依赖它）。

---

## 2. 本轮交付：单调挂载 TTL

### 2.1 问题

单调挂载（2026-11-15）只增不减，靠 `MaxMounted=28` 的 LRU 兜底。
但 28 是**上限**不是**预算**：会话中期只要没到 28，那些"问过一次就再也没用"的工具
（安全 18 / SOS 22 / 浏览器 11 这类大组）会一直跟着走。实测：一次"读文件"之后，
后面每一轮都多背 19 份 schema。

### 2.2 改动

- `ToolRoutingState.MountTtlRounds`（默认 6 轮），`logs/tool-routing.txt` 可用 `ttl=` 调。
- `Select` 注入 history 时按 `kv.Value >= _mountSeq - TTL` 过滤；`RememberLocked` 顺手清过期条目。
- **RequestTools 显式加载的（`_activated`）不受 TTL 约束** —— 那是用户明确要的。

### 2.3 一个必须记住的坑：自刷新

第一版实现「加了等于没加」：`RememberLocked` 用**最终挂载集合**刷新序号，
而 history 注入的工具每轮都在最终集合里 ⇒ **自己给自己续命，永远不过期**。

修法：只按**本轮真正需要**的集合刷新 —— `groups + 显式加载 + StickyTools + 条件常驻`，
不含"因历史而带上"的。另外该集合是**名字集合**（可能含池里没注册的工具），
记入前必须再按 `_allNames` 过滤，否则 `MountedCount` 失真、白占名额。

### 2.4 实测

同一会话 9 轮（轮 1 命中文件读取，轮 2-9 闲聊）：

```
08:50:22 挂载 47/162 | 命中组 通用执行+文件读取
08:50:26 挂载 47/162 | 命中组 (核心)
08:50:38 挂载 28/162 | 命中组 (核心)   ← TTL 掉载
```

**47 → 28，省 19 个工具的 schema（约 1.4k token/轮）**，且不影响长任务（连续使用会刷新）。

### 2.5 验证

| 项 | 结果 |
|---|---|
| `build.bat -strict` | 0 warning / 0 error（1:36） |
| `ToolRoutingMonotonicTests` | 9/9（+2：TTL 掉载、显式加载不受 TTL） |
| `ToolRoutingTests` / `ToolDiscoveryTests` / `IntentLexiconTests` | 21/21、13/13、14/14 |
| `verify-tool-routing-coverage` / `verify-ag-ui` | 26/0、45/0 |
| 全量单测 | 3015 / 35 失败（同一批并行冲突，无新增） |

---

## 3. 关于"安全扫描工具是否太多"

- 22 个（SecurityScan 18 + BusinessScanner 4），**不是最多的**：浏览器 24、SOS 22、安全 22。
- 真正的问题不是数量，是**一次挂 18 个**且命中后长期常驻。TTL 已解决后者。
- 进一步收敛（18→7）按 §4 排期，优先级低于浏览器（安全是低频场景）。

---

## 4. 实现层合并方案（待排期）

### 4.1 浏览器 24 → 8

| 合并后 | 取代 | 语义 |
|---|---|---|
| `browser_click(target, mode)` | BrowserClick / BrowserClickText / BrowserClickIndex / SmartClick / ClickByText | mode: selector / text / index / smart |
| `browser_type(target, text, mode)` | BrowserType / SmartType | 同上 |
| `browser_read(what)` | BrowserGetText / BrowserReadText / SmartGetText | what: text / snapshot / attr |
| `browser_shot(full?)` | BrowserScreenshot / SmartScreenshot | — |
| `browser_frame(action, target?)` | BrowserSwitchFrame / SwitchToIframe / SwitchToMainFrame | action: enter / main / byUrl |
| `browser_navigate(url)` | BrowserOpen / QuickNavigate / NavigateAsync | — |
| `browser_assert(expect)` | SmartAssert | 保留 |
| `browser_eval(js)` | BrowserEval | 保留 |

**前置条件**：统一"点击"语义（快照编号 vs 选择器）、迁移 SOP 两处、更新
`ReadOnlyCallCache` 白名单与审批策略。工作量约 1 天，风险中（SOP 断裂可用门禁发现）。

### 4.2 安全 18 → 7

`soc_connect(action)`、`soc_target(list/add)`、`soc_scan(action)`、`soc_report(kind)`、
`soc_false_positive(action)`、`soc_ledger`、`soc_third_party(tool)`。
**前置条件**：把 18 个工具的"运行中状态"接入 `StickyTools`（扫描期间常驻），否则合并后
长任务仍会断。工作量约 1 天。

### 4.3 SOS 22 → 8

`sos_query(scope)`（4 个读）、`sos_checkout(target)`（2）、`sos_checkin(target)`（2）、
`sos_undo`、`sos_add(kind)`（2）、`sos_label`、`sos_project(action)`（2）、`sos_delete_or_rename(action)`。
**读写边界必须保留**（审批粒度）。工作量约半天。

### 4.4 命名统一

`run_shell` 与 `RunShellCommand` 并存 → 路由层只暴露后者，前者作为别名不注册进工具池。
工作量约 1 小时，但会影响 `ReadOnlyCallCache` 与既有测试。

---

## 5. 建议排期

1. **浏览器 24→8**（最高频、最冗余，收益最大）—— 1 天
2. **SOS 22→8**（读写边界清晰，风险最低）—— 半天
3. **安全 18→7**（需要状态接入，最后做）—— 1 天
4. 命名统一（顺手做）

每步的验收口径：`-strict` 0 warning、`verify-tool-routing-coverage` 全绿、
`ToolRoutingTests` 全绿、探针测出"同类请求的挂载数下降"。

---

## 6. 第 1 项的实际进展（2026-12-06 同日）

### 6.1 做了什么

**① 统一点击入口**：`BrowserCoDriveTools.BrowserClick(target, tagHint, row, index, scope)`。
`target` 自动识别三种定位：

| 输入 | 走哪条 |
|---|---|
| 纯数字（`7`） | `ClickByIndex`（快照编号） |
| 以 `#` `.` `[` `>` 开头，或 `css:` 前缀 | `SmartClick`（CSS 选择器） |
| 其余（含中文） | `ClickByText`（可见文字） |

判据里**排除中文**：用户说"点击确定。"句末带句号，不能因为含 `.` 就当选择器。

**② 装配期自动顶替**：`AgentFactory` 已有"CoDrive 同名工具优先"的去重逻辑
（`tools.RemoveAll(f => coDriveNames.Contains(f.Name))`），所以新的 `BrowserClick`
会自动顶掉 `BuiltinTools` 里那个"裸选择器、无审批"的旧版 —— 无需额外改动。

**③ 路由层收敛**：

| 组 | 改前 | 改后 |
|---|---|---|
| BrowserCoDrive | BrowserClickText / BrowserClickIndex | BrowserClick |
| WebAutomation | SmartClick / ClickByText | （移除） |

**④ `KnownAliases` 机制**：4 个旧名（BrowserClickText / BrowserClickIndex / SmartClick / ClickByText）
保留在工具池、算"已知"（不进兜底常挂）、但不在任何意图组（不默认挂载）。
模型仍可 `FindTools` 查到并用 `RequestTools` 显式加载 —— **少挂不等于能力丢失**。

### 6.2 实测结果：Chat 模式没有差异

同一句话「打开浏览器，点击新建按钮」：

| 版本 | 挂载数 | 名单里的点击类工具 |
|---|---|---|
| 改前（stash 对比） | 58/162 | — |
| 改后 | 58/162 | **BrowserClick ×1** |

**挂载数完全相同。** 原因是：**Chat 模式的默认工具集本来就不含** `BrowserClickText` /
`BrowserClickIndex` / `SmartClick` / `ClickByText` —— 它们被 `ChatModeCatalog` 的默认清单
过滤掉了。也就是说，"5 种点击"的重叠**只在 Test/Control（全启用）模式下存在**，
Chat 模式早就是"每类动作 1 个"。

### 6.3 这次改动的真实价值与局限

**价值**：
- 模型在协同场景只需要记一个点击工具（`target` 给文字/编号/选择器都行），少一次"该用哪个"的决策；
- Test/Control 模式下确实少挂 3–4 个（未实测，因为要切模式）；
- `KnownAliases` 提供了一个可复用的收敛手法（不删实现、只撤默认挂载）。

**局限**：
- **总工具数没降**（162 → 162，BrowserCoDrive 还多了 1 个方法）。
- 想真正减少总工具数，必须**删实现或合并方法**（把 BrowserClickText/Index 的逻辑并进
  BrowserClick 然后删掉），那会动到 `ReadOnlyCallCache`、审批名单与测试 —— 属于 §4.1 的完整方案。

### 6.4 验证

`-strict` 0 warning / 0 error（1:35）；`BrowserCoDriveTests` 6/6（暴露集合 9→10、写操作 4→5）；
`ToolRoutingTests` 21/21、`ToolRoutingMonotonicTests` 9/9、`ToolDiscoveryTests` 13/13、
`IntentLexiconTests` 14/14；`verify-tool-routing-coverage` 26/0、`verify-ag-ui` 45/0；
全量 3015 / 35 失败（同一批并行冲突，无新增）。

### 6.5 建议

- 如果目标是"模型更好用"：统一入口已达成，保留即可。
- 如果目标是"减少总工具数"：按 §4.1 做完整合并（删方法），并在 Test/Control 模式下验收。
- 优先级建议下调：**浏览器重叠只影响全启用模式**，而安全/SOS 的 18/22 个是**每次命中都挂**
  （已在 TTL 中缓解），收益面更大。

---

## 7. 第 2 项：安全扫描 18 → 7（2026-12-06 完成）

### 7.1 合并映射（按生命周期，不是按动词）

| 入口 | 覆盖的旧工具 | action |
|---|---|---|
| `SecConnect` | GetGvmConnectionStatus / ConnectGvm / DisconnectGvm | status / connect / disconnect |
| `SecScan` | StartSecurityScan / StopSecurityScan / GetScanProgress / ListGvmTasks | start / stop / progress / tasks |
| `SecTargets` | ListGvmTargets | — |
| `SecReport` | GetScanReport / GenerateSecurityReport / GenerateConsolidatedReport | raw / formal / consolidated |
| `SecAnalyze` | AnalyzeSecurityReport / AnalyzeConsolidatedReport / TranslateSecurityReport / GetVulnLedger | summary / consolidated / translate / ledger |
| `SecFalsePositive` | ManageFalsePositives | list / add / remove / import |
| `SecThirdParty` | RunNmapScan / RunNucleiScan | nmap / nuclei |

**为什么不按动词合并**：`get/set/delete` 合成一个会让模型在"读"和"删"之间选错，
而且审批粒度会变粗（读免审批、写要审批，合成后只能整工具放行）。按生命周期合并时，
同一时刻只会在一个阶段，选错的代价小。

### 7.2 三个必须一起改的地方

1. **注册块**（`AgentFactoryTools`）：18 个 `tools.Add` → 7 个。原方法保留在
   `SecurityScanTools` 里供内部调用，**只是不再注册给模型**。
2. **模式默认清单**（`ChatModeCatalog.BridgeTools`）：18 个旧名 → 7 个新名，
   并把 `DefaultToolsVersion` **19 → 20**。
   > 这一步不能漏：老配置里存的是旧名，那些方法已不注册 ⇒ 不重新播种的话
   > 用户会**一个安全工具都看不到**（能力静默消失，最难查）。
3. **门禁**（`verify-tool-routing-coverage`）：R4 的补收录清单、R18 的 registryOnly、
   新增 **R22**（钉住"注册块里只有 7 个新名、18 个旧名一个都不在"）。

### 7.3 审批口径（保持合并前一致）

| 入口 | 审批 | 理由 |
|---|---|---|
| SecConnect | ✓ | 连接/断开改变远端会话状态 |
| SecScan | ✓ | 起扫/停止会真的打流量 |
| SecThirdParty | ✓ | nmap/nuclei 直接扫描 |
| SecFalsePositive | ✓ | 加错一条会把真漏洞免掉 |
| SecTargets / SecReport / SecAnalyze | ✗ | 只读（SecReport 的 formal 只写本地文件） |

### 7.4 验证

| 项 | 结果 |
|---|---|
| `build.bat -strict` | 0 warning / 0 error（1:00） |
| `verify-tool-routing-coverage` | **27 PASS / 0 FAIL**（新增 R22） |
| `verify-ag-ui` | 45/0 |
| `ChatModeCatalogTests` / `SelectedLogWiringTests` / `SubAgentRoutePolicyTests` | 15/15、9/9、11/11 |
| `ToolRoutingTests` / `ToolRoutingMonotonicTests` / `ToolDiscoveryTests` / `IntentLexiconTests` | 21/21、9/9、13/13、14/14 |
| 全量单测 | 3015 / 34 失败（同一批并行冲突，无新增） |

**一个没测到的点（如实说明）**：探针宿主（AgentHost）没有加载 SecurityModule，
`SecurityToolsRegistry.Logic == null`，所以**运行时挂载数测不出来**（"安全扫描一下"只挂 28 个常驻）。
这条只能靠门禁 R22 + R18 保证：注册块里只有 7 个新名、7 个新名都在组里。
要实测运行时，需要在完整桌面端（TestStudio.exe）里跑。

### 7.5 净效果

- 模型可见的安全工具：**18 → 7**；
- 命中"安全扫描"时的挂载数：**18 → 7**（省 11 份 schema，约 700–900 token/轮）；
- 总工具数：162 → **151**。

---

## 8. 第 3 项：SOS 22 → 8（2026-12-06 完成）

### 8.1 合并映射（读写边界保留）

| 入口 | 覆盖的旧工具 | action |
|---|---|---|
| `SosBrowse` | GetDatabases / GetProjectTree / GetProject / GetFileList | databases / tree / projects / filelist |
| `SosSearch` | SearchFiles / SearchContent / BuildTextIndex | files / content / index |
| `SosReadFile` | GetFile / GetFileInfo | infoOnly=true 只看元信息 |
| `SosHistory` | GetFileHistory / GetProjectHistory | file / project |
| `SosCheckout` | CheckOutFile / CheckOutProject | file / project |
| `SosCheckin` | CheckInFile / CheckInProject | file / project |
| `SosUndoCheckout` | UndoCheckOut | — |
| `SosModify` | AddFile / AddFolder / CreateProject / AddLabel / Delete / Rename | 6 个 action |

**读写边界没有合并**：读（Browse/Search/ReadFile/History）与写（Checkout/Checkin/UndoCheckout/Modify）
分属不同工具，审批粒度才能保持。这是与"按动词合并"的关键区别。

### 8.2 顺带修掉一个隐性常驻

`SosPullToKnowledgeBase`（下载+进知识库+建索引）**注册了但不在任何意图组**，
一直走"目录未收录 ⇒ 一律常挂"的兜底。这次把它归入 `RouteSos`
（组内 8 个合并入口 + 它 = 9 个引用）。

### 8.3 三处联动（同安全扫描）

1. 注册块：22 个 `tools.Add` → 8 个（`SosPullToKnowledgeBase` 保留，仍包审批）；
2. 默认清单：22 个旧名 → 8 个新名，`DefaultToolsVersion` **20 → 21**；
3. 门禁：新增 **R23**（注册块里只有 8 个新名、22 个旧名一个都不在）。

### 8.4 验证

| 项 | 结果 |
|---|---|
| `build.bat -strict` | 0 warning / 0 error（1:33） |
| `verify-tool-routing-coverage` | **28 PASS / 0 FAIL**（新增 R23） |
| `ChatModeCatalogTests` / `SelectedLogWiringTests` / `ToolRoutingTests` | 15/15、9/9、21/21 |
| 全量单测 | 3015 / 34 失败（同一批并行冲突，无新增） |

### 8.5 净效果

- 模型可见的 SOS 工具：**22 → 8**（+1 个复合入口 `SosPullToKnowledgeBase`，共 9 个引用）；
- 命中"SOS/版本库/签入/检出"时的挂载数：**22 → 9**（省 13 份 schema，约 800–1000 token/轮）；
- 总工具数：151 → **137**。

### 8.6 三项累计

| 项 | 模型可见工具 | 命中时挂载 |
|---|---|---|
| 安全扫描 | 18 → 7 | 18 → 7 |
| SOS | 22 → 8 | 22 → 9 |
| 浏览器点击 | 5 → 1（仅协同场景） | Chat 模式无变化 |

总工具数：**162 → 137**（−25）。

---

## 9. 第 4 批：SOS 审批 / 自动穿透 / 通用执行收敛（2026-12-06）

### 9.1 SOS 写操作补审批

| 入口 | 审批 | 理由 |
|---|---|---|
| SosCheckout / SosCheckin | ✓ | 锁文件、改版本库状态 |
| SosUndoCheckout | ✓ | 丢本地修改 |
| SosModify | ✓ | 含 delete / rename（不可逆） |
| SosBrowse / SosSearch / SosReadFile / SosHistory | ✗ | 只读 |

**已知代价**：`SosModify` 里的 `add-label` 也会跟着审批（审批粒度按工具走）。
如果以后嫌吵，正确做法是把 `delete`/`rename` 拆回独立工具，**而不是给整个 Modify 放行**。

### 9.2 自动穿透（iframe 定位）

**实现位置**：`BrowserCoDriveTools`，不改 `PlaywrightTools` 的定位核心。

- `BrowserClick`：先按原逻辑（当前绑定页）点；结果是"未找到/超时/失败"时，
  遍历 `tools._page.Frames` 逐个尝试，命中即点。
- `BrowserType`：同上，按 `placeholder:` / `label:` / CSS 解析后在各帧找输入框。

**为什么"失败才穿透"**：成功路径零开销；失败才付出遍历成本。

**实测（富岛平台 `192.168.18.149`，登录后点一级「数据查询」）**：

| 查找 | 结果 |
|---|---|
| `button:has-text("导出")` | ✓ 命中 `(main) > radpFrame244`（iframe 内），坐标 (1505, 61) |
| `button:has-text("查询")` | ✓ 命中 iframe 内按钮 (1422, 61) |
| `text=查询`（不带 tag） | ✗ 命中 **主 frame 的菜单 li** (383, 0) —— 这就是"点错层" |
| `input[placeholder*="请输入标签点"]` | ✓ 在 `radpFrame244` 内 |

结论：**穿透有效，但必须带 tag 约束**。不带 tag 时同名文字会先命中菜单。
所以 `BrowserClick` 的 `tagHint` 不是可选项，是穿透正确性的前提。

### 9.3 通用执行组 25 → 9

移除的 16 个引用（GlobalSearch / SummarizeTree / WriteJsonFile / RunShellCommand /
RunScript / run_shell / RunPythonSandbox / RunInTerminal / WebSearch / ReadUrl /
SearchFiles / ReadExternalFile / ListLogs / ListDeadLetters / TaskBegin / ListContextNotes）
**在专用组或 AlwaysOn 里都有归属**：

- 写文件 → `RouteFileWrite`；跑命令 → `RouteCommand`；搜索 → `RouteWebSearch`；
  读文件/列目录 → `RouteFileRead`；日志/死信/任务/笔记入口 → `AlwaysOn`。

**保留的 9 个**：`ReadFile` / `ListDirectory`（"帮我看看这个项目"这类请求只命中通用执行，
至少要能读、能列目录）、`CreateFile`（"生成一份说明"的常见落地是写文件）、
`OpenResource` / `CreateProductVersion` / `CheckBackgroundJob` / `RenderUiCard` /
`clean_logs` / `clean_test_result`（无其他归属）。

**两处连带改动**：
1. "执行 / 运行"从通用执行的触发词移到 `RouteCommand` —— 否则"帮我执行一下"会命中
   通用执行却拿不到任何命令工具。
2. `ToolRoutingTests.TaskQuestion_MountsWorkset` 的断言更新：该句不再挂 `WebSearch`
   （"搜索"命中 RouteWebSearch 就够了，这句话里没有搜索词）。

**实测**："帮我看看这个项目" → 挂载 **37/149**，其中通用执行组只贡献 9 个（改前 25 个）。

### 9.4 验证

| 项 | 结果 |
|---|---|
| `build.bat -strict` | 0 warning / 0 error（1:37） |
| `verify-tool-routing-coverage` | 28/0 |
| `verify-ag-ui` | 45/0 |
| `ToolRoutingTests` / `ToolRoutingMonotonicTests` / `ToolDiscoveryTests` / `IntentLexiconTests` | 21/21、9/9、13/13、14/14 |
| 全量单测 | 3015 / 34 失败（同一批并行冲突，无新增） |

### 9.5 累计

| 项 | 模型可见工具 | 命中时挂载 |
|---|---|---|
| 安全扫描 | 18 → 7 | 18 → 7 |
| SOS | 22 → 8 | 22 → 9 |
| 浏览器点击 | 5 → 1（协同场景） | Chat 模式无变化 |
| 通用执行 | 25 → 9 | 25 → 9 |

工具池：**162 → 149**（安全模块未加载时）；全量部署下约 137。

---

## 10. 下拉框 + 绑定重绑（2026-12-06）

### 10.1 `BrowserSelect`：Element UI 下拉框

`BrowserCoDriveTools.BrowserSelect(target, option, scope)`：
`target` 支持占位文字 / `label:` / CSS，内部按帧穿透找到下拉框，点开后再点选项。

**实测（富岛平台「数据查询」页）暴露四个必须处理的细节**：

| 现象 | 处理 |
|---|---|
| 下拉框在 iframe 内（`radpFrame244/200`），`input` 是 `readOnly=true` 的 el-select | 遍历所有 frame 找，且不因 readonly 跳过 |
| **多个下拉框的弹层共用 body 下的 DOM**：按文字找 `.el-select-dropdown__item` 会命中"质量"下拉的 `All/Bad/…` 或分页的 `50条/页` | 必须限定 **`.el-select-dropdown:visible`**（当前展开的那个） |
| **`aria-expanded` 是 `null`** —— Element UI 的 input 根本不设这个属性 | 第一版的 `aria-expanded` 保护**完全无效**（永远走"点击"分支 → 第二次点击把弹层收起）。改为"**可见弹层不存在才点**，最多点两次" |
| 弹层被 **teleport 到 body**（`append-to-body`），`.el-select` 容器里只剩 `display:none` 的模板 | 不能用"容器内找弹层"，只能全局找可见弹层 |

### 10.1.1 端到端验证结果

| 检查 | 结果 |
|---|---|
| 探测选项 | `before="All"`，选项 `[All, Bad, Not_Exist, Uncertain, Good]` ✓ |
| **单次选中变化** | 选 `Bad` → `after="Bad"`，**值真的变了**（`All → Bad`）✓ |
| 连续两次调用同一下拉框 | 第二次仍能看到 5 个选项（弹层没被点收起）✓ |
| **连续操作两个不同下拉框** | ❌ **未能稳定通过** |

### 10.1.2 最终方案：Vue 组件直设（解决了连续操作）

模拟点击的三次尝试全部失败（见下表），换了一条路：**直接调 el-select 组件实例**。

| 尝试 | 做法 | 失败原因 |
|---|---|---|
| 1 | `finally { Escape }` 收弹层 | Escape 对 iframe 内的弹层无效（焦点在子 frame） |
| 2 | 从 input 向上找 `.el-select` 容器，容器内取弹层 | 弹层 teleport 到 body，容器里只剩 `display:none` 模板 |
| 3 | 按位置匹配（弹层顶边贴 input 底边） | 实际坐标差超出阈值，稳定命中失败 |
| **4** | **拿 `__vue__` 实例，调 `handleOptionSelect`** | **通过** |

**关键实现**：input 自身挂的是 `el-input`（没有 `options`），要**向上遍历到 `.el-select`** 才是 `ElSelect`：

```js
let node = el, depth = 0, vm = null;
while (node && depth < 12) {
  const v = node.__vue__;
  if (v && Array.isArray(v.options)) { vm = v; break; }
  node = node.parentElement; depth++;
}
vm.handleOptionSelect(vm.options.find(o => o.label === label));
```

**实测（富岛平台）**：

| 步骤 | 结果 |
|---|---|
| 设「请选择质量」= Bad | 输入框值 `Bad` ✓ |
| 紧接着设「请选择采集源」= UA1 | 输入框值 `UA1` ✓ **不串** |
| 反向再设「请选择质量」= Good | 质量 `Good`、采集源 `UA1` **两个都保持** ✓ |

**回退策略**：`SelectByVueAsync` 返回 null（非 Vue 站点 / 拿不到实例）时，自动走原来的模拟点击。
即：Vue 站点稳定，非 Vue 站点仍可用（但连续操作仍有串弹层风险）。

### 10.1.3 placeholder 歧义（"没有 key/name，只能靠 placeholder"）

实测该页面有**三个都含「请选择」的 input**：`请选择采集源` / `请选择质量` / `请选择`。

- **原状态**：`input[placeholder*="X"]` 是包含匹配，`target="请选择"` 会命中第一个（采集源）——**歧义未解决**；
- **现在**：Vue 路径改为**精确优先**——`all.find(e => e.placeholder === ph) || all[0]`，
  所以 `target="请选择"` 命中泛 placeholder 那个，`target="请选择质量"` 精确命中质量那个；
- **点击路径**（非 Vue 站点）仍是包含匹配，建议用完整文字或 `BrowserSnapshot` 拿编号点击。

### 10.2 `_boundPage` 的 detach 重绑

**原逻辑的缺口**：`BindAsync` 只按"`page` 引用是否变化"重绑：

```csharp
if (_boundPage is null || !ReferenceEquals(_boundPage.Page, page)) { ...重绑... }
```

但整页跳转（富岛点一级菜单：`/index/appframe?dt=239` → `dt=244`）时，
**page 对象可能已被关闭而引用不变** ⇒ 判断不触发，后续每个操作都失败一次才靠 catch 自愈。

**修法**：在取到 page 后显式检查 `IsClosed`，关闭就作废绑定并**自动重取一次**（只重试一次，避免死循环）：

```csharp
bool closed; try { closed = page.IsClosed; } catch { closed = true; }
if (closed)
{
    _session.Invalidate();
    _boundPage = null;
    _tools = null;
    var (retry, retryErr) = await _session.GetPageAsync();
    if (retry is null) return (null, retryErr);
    page = retry;
    if (page.IsClosed) return (null, "页面已关闭且无法重新获取…");
}
```

这样"跳转后的第一次操作"从**失败一次**变成**直接成功**。

### 10.3 验证

| 项 | 结果 |
|---|---|
| `build.bat -strict` | 0 warning / 0 error（1:36） |
| `BrowserCoDriveTests` | 6/6（暴露集合 10 → 11、写操作 5 → 6） |
| `ToolRoutingTests` / `ToolDiscoveryTests` | 21/21、13/13 |
| `verify-tool-routing-coverage` / `verify-ag-ui` | 28/0、45/0 |
| 全量单测 | 3015 / 34 失败（同一批并行冲突，无新增） |

---

## 11. 输入框定位：label 优先 + Vue3 支持（2026-12-06）

### 11.1 历史遗留问题：两个输入框填到同一个

**实测根因**（富岛「采集配置 → OPCDA采集 → 新建连接配置」弹窗）：

| # | label | placeholder | type | y |
|---|---|---|---|---|
| 0 | **客户端id** | 支持数字、字母、下划线、横杠、# | text | 131 |
| 1 | **名称** | 请输入配置名称 | text | 131 |

两个框 **type 都是 text、y 坐标相同**，而第一个的 placeholder 是**格式提示**而不是字段名。
模型按 placeholder 找（"请输入…"）只能命中第二个 ⇒ **两次输入都进了"名称"框**。

**修法**：`BrowserType` 先做 **label 解析**，顺序：

```
label 精确 → label 包含 → placeholder 精确 → placeholder 包含（唯一）→ 多候选则返回候选列表
```

label 优先是关键：**只有 label 能区分这两个框**。

### 11.2 实测（6 PASS / 0 FAIL）

| 场景 | target | 命中方式 | 结果 |
|---|---|---|---|
| 登录页 | 登录名 | `ph-contains` → 请输入登录名 | `administrator` ✓ |
| 登录页 | 密码 | `ph-contains` → 请输入密码 | `ra@210619dp` ✓ |
| 新建配置 | 客户端id | `label-exact` → 客户端id | `cli_001` ✓ |
| 新建配置 | 名称 | `label-exact` → 名称 | `测试配置` ✓ |

**两个框的值不同**（`cli_001` vs `测试配置`）—— 确认没有落进同一个框。

### 11.3 Vue 3 支持

`SelectByVueAsync` 的实例探测同时兼容两代：

```js
const v = node.__vue__ || (node.__vueParentComponent && node.__vueParentComponent.proxy);
```

- Vue 2（Element UI）：`__vue__`
- Vue 3：`__vueParentComponent.proxy`
- 都拿不到（React / 非 Vue）→ 返回 null，回退模拟点击

### 11.4 歧义检测

匹配到**多个**输入框时返回候选列表而不是盲选：

```
「名称」匹配到多个输入框：label「名称」/ placeholder「请输入配置名称」；…
请用更完整的字段名（label），或直接给 CSS 选择器。
```

> 注：验证脚本里用 `target="输入"` 测歧义，实际只匹配到 1 个（"请输入配置名称"），
> 走的是唯一命中分支。**歧义分支逻辑在，但没有构造出真实的多候选用例** —— 如实记录。

### 11.5 验证

| 项 | 结果 |
|---|---|
| `build.bat -strict` | 0 warning / 0 error（1:37） |
| `verify-tool-routing-coverage` / `verify-ag-ui` | 28/0、45/0 |
| 全量单测 | 3015 / 34 失败（同一批并行冲突，无新增） |
| 真站点实测 | 6 PASS / 0 FAIL |
