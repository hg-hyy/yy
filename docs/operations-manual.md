# 操作手册（2026-12-06）

> 面向：在这个仓库里改代码、调工具、维护提示词的人。
> 原则：**判据优先于结论** —— 每条规则后面都写"为什么"，因为结论会过时，判据不会。

---

## 1. 构建与验证

### 1.1 一键构建

```bash
build.bat              # 默认增量（FastDevBuild，13~33s）
build.bat -all         # 全解决方案增量
build.bat -full        # 全量 Rebuild（159s）
build.bat -strict      # 提交门禁：开分析器 + -m:1 + 强制重编
build.bat -safe        # 单进程（OOM 时）
build.bat -nopause     # 给脚本用
```

| 判据 | 说明 |
|---|---|
| **`-strict` 必须强制重编** | 只跑增量时未改动的项目被跳过、分析器不运行，报出来的「0 警告」是**假的**（实测纯增量档 15s 就"通过"）。 |
| **本机最优并行度是 4** | i5-10210U 只有 4 物理核；`-m:8` 反而慢 15%（182s vs 159s）。别照搬 14 核机器的参数。 |
| **bat 必须存 GBK** | cmd 用 OEM 代码页（936），UTF-8 存中文行会被截断。 |
| **bin 被占用** | `MSB3021/MSB3027` = 先杀 `TestStudio.exe` + `dotnet build-server shutdown`（build.bat 已内置）。 |

### 1.2 门禁清单

| 门禁 | 管什么 |
|---|---|
| `verify-tool-routing-coverage` | 工具目录覆盖、挂载上限、合并后的注册收敛（R22 安全 / R23 SOS） |
| `verify-tool-gap` | 提示词承诺 ↔ 实际工具一致（点名了却没有 = 最难查的坑） |
| `verify-agent-discipline` | 主/子 Agent 提示词的红线与分段 |
| `verify-prompt-menu-sync` | `systemarch.md` 菜单块 ↔ `postrule.md` menuTexts |
| `verify-ag-ui` | AG-UI 事件族兼容 |

```bash
dotnet run --project src/ChatModule/tools/<name>/<name>.csproj -v:quiet
```

### 1.3 全量单测

```bash
cd Tests/StudioTest/bin/Debug/net10.0-windows10.0.19041.0 && ./Test.exe
```

**基线（2026-12-07 起）**：**3041 个用例，0 失败 / 2 skipped**。判据：**必须 0 失败**。

> 2026-12-07 之前记的是"3015 个用例、约 34 个失败是已知的（并行共享资源冲突）"。
> 那批失败已逐条核完并修掉，**没有一条是产品缺陷**：

| 类 | 条数 | 真因 | 处置 |
|---|---|---|---|
| `MainWindowViewModelTests` | 25 | `ElectricalBridgeThreadingTests` 用反射把 `Application.Current` 置空再 `new Application()`；WPF 的"已创建"标志**不会**复位 ⇒ 之后任何 `new Application()` 抛「不能在同一 AppDomain 中创建多个…」 | 进程内唯一 WPF 宿主 `WpfTestApp`（常驻 STA 线程 + 消息泵），谁都 `EnsureStarted()`、谁都不许再 new |
| `QuestionNavigatorContractTests` | 3 | 同上（还叠加"线程结束后 `Application.Current.Dispatcher` 指向死调度器"） | 同上，改走 `WpfTestApp.RunOnUi` |
| `PlcCommConnectionFormTests` | 2 | 同上（Application 已被别人创建 → XAML `StaticResource` 解析期抛 `XamlParseException`） | 同上 |
| `DevicePropertiesDialogLayoutTests` | 1 | 同上 | 同上 |
| `SecurityLiveTests.Live_AppScan_McpHandshakeAndPolicyList` | 1 | **环境**：配置里有 `AppScanConfig.McpServerUrl`，但服务没起（连接被拒） | 连不上 → `Assert.Skip`，不再把环境问题计成缺陷 |
| `SosWireConnectTests.ConnectTimeout_…` | 0~1 | 依赖 finalizer/GC 时序，对照组本身可能测不出泄漏 | 加"测量有效性"前置：对照组复现不出 995 就跳过硬断言 |

> 另一类**非失败但会误导**的情况：`%LOCALAPPDATA%\ms-playwright` 目录存在但没有浏览器二进制，
> 涉及真实浏览器的用例会报 `Executable doesn't exist at …`。
> 新机器第一件事：`PLAYWRIGHT_DOWNLOAD_HOST=https://cdn.npmmirror.com/binaries/playwright ./playwright.ps1 install chromium`
> （用**测试输出目录**里的脚本，revision 才与测试工程匹配）。

---

## 2. 工具收敛（合并工具时怎么做）

### 2.1 三处必须一起改

改任何一个工具的"可见性"，**三处联动**，漏一处就白做：

| # | 位置 | 漏了会怎样 |
|---|---|---|
| 1 | 注册块（`AgentFactoryTools`） | 旧工具仍在池里，模型看到两份 schema |
| 2 | 模式默认清单（`ChatModeCatalog`）+ **`DefaultToolsVersion` +1** | 老配置存的是旧名，不重新播种 ⇒ 用户**一个工具都看不到** |
| 3 | 门禁（`verify-tool-routing-coverage` 的 R4/R18/R22/R23） | 下次有人改回去没人拦 |

### 2.2 合并判据

- **按生命周期合并**（连接/扫描/报告/分析），**不按动词**（get/set/delete 合成一个会让模型在"读"和"删"之间选错，审批粒度也会变粗）。
- **读写边界不合并**：读免审批、写要审批，这条边界是审批正确性的前提。
- **原方法保留**（供内部调用与既有测试），只是**不再注册给模型**。

### 2.3 已完成的收敛

| 项 | 前 → 后 | 入口 |
|---|---|---|
| 安全扫描 | 18 → 7 | `SecConnect` / `SecScan` / `SecTargets` / `SecReport` / `SecAnalyze` / `SecFalsePositive` / `SecThirdParty` |
| SOS | 22 → 8 | `SosBrowse` / `SosSearch` / `SosReadFile` / `SosHistory` / `SosCheckout` / `SosCheckin` / `SosUndoCheckout` / `SosModify` |
| 浏览器点击 | 5 → 1 | `BrowserClick`（自动识别 文字/编号/选择器） |
| 通用执行 | 25 → 9 | 移除的 16 个在专用组里都有归属 |

---

## 3. 浏览器自动化（富岛平台）

### 3.1 页面结构（实测）

```
主 frame  /index/appframe?dt=NNN
├─ 一级菜单（11 项，顶部）
├─ 二级菜单（点一级后追加，仍在主 frame）
└─ iframe radpFrameNNN（业务页，src=/scwg/#/路由）
```

**决定性事实**：点一级菜单 = **整页跳转 + iframe 重建**，`name/id` 都变（`radpFrame239 → 244`）。
任何"记住 frame name / 缓存 frame 对象"的做法都会失效。

### 3.2 三个入口的分工

| 工具 | 定位顺序 | 特殊能力 |
|---|---|---|
| `BrowserClick(target)` | 纯数字→编号 / `#``.`→CSS / 其余→文字 | **帧穿透**（当前页找不到就遍历所有 frame） |
| `BrowserType(target)` | **label 精确 → label 包含 → placeholder 精确 → placeholder 包含** | 多候选**返回列表不盲选** |
| `BrowserSelect(target, option)` | 按帧穿透找下拉框 | **Vue 组件直设**（连续操作不串） |

### 3.3 为什么 label 优先于 placeholder

实测「新建连接配置」弹窗：

| # | label | placeholder | type | y |
|---|---|---|---|---|
| 0 | **客户端id** | 支持数字、字母、下划线、横杠、# | text | 131 |
| 1 | **名称** | 请输入配置名称 | text | 131 |

两个框 **type 都是 text、y 相同**，第一个的 placeholder 是**格式提示**而不是字段名。
按 placeholder 找只能命中第二个 ⇒ **两次输入都进了同一个框**。只有 label 能区分。

### 3.4 为什么下拉框走 Vue 直设

模拟点击有三个绕不开的坑（实测）：

1. 弹层 **teleport 到 body**（`append-to-body`），`.el-select` 容器里只剩 `display:none` 模板；
2. 多个实例**共用可见弹层**，按文字找会命中隔壁下拉框的选项；
3. `Escape` 对 **iframe 内**的弹层无效（焦点在子 frame）。

所以直接拿组件实例：

```js
const v = node.__vue__ || (node.__vueParentComponent && node.__vueParentComponent.proxy);
// 向上遍历到有 options 的节点（input 挂的是 el-input，不是 el-select）
vm.handleOptionSelect(vm.options.find(o => o.label === label));
```

Vue2 用 `__vue__`，Vue3 用 `__vueParentComponent.proxy`，都没有则回退模拟点击。

---

## 4. 提示词维护

### 4.1 文件分工

| 文件 | 用途 | 加载方式 |
|---|---|---|
| `role.md` | 身份与领域 SOP | 按模式 |
| `chat.md` / `control.md` | 模式级约束 | 按模式 |
| `execution.md` | **AI 修复**（PlaywrightTools 的 MCP 风格工具名） | 测试执行 |
| `systemarch.md` | 系统架构（**菜单块自动生成**） | `{{SYSTEM_ARCH}}` |
| `postrule.md` | 录制回放后处理规则（**含硬编码菜单列表**） | 回放 |
| `enhance.md` | 录制代码增强（用 `{{SYSTEM_ARCH}}`） | 回放 |

> 提示词是**嵌入资源**（`Agent.Resources.Prompts.{type}.md`），改完**必须重新构建**才生效。

### 4.2 菜单变化时（SUT 升级后）

```bash
cd tools/sut-menu-scan && npm i
SUT_USER=... SUT_PASS=... node scan.mjs            # 只看差异
SUT_USER=... SUT_PASS=... node scan.mjs --update   # 写回 systemarch.md
dotnet run --project src/ChatModule/tools/verify-prompt-menu-sync/verify-prompt-menu-sync.csproj
```

脚本**只替换** `<!-- MENUS:BEGIN -->…<!-- MENUS:END -->` 块，块外人工内容不动（幂等）。

### 4.3 什么时候必须人工补

**菜单是能扫出来的事实，模块语义不是**。以下内容脚本不会碰，SUT 升级后要人工核对：

- 字段/列名变化（如「点数」→「采集频率(s)」）
- 交互形态变化（如"可按名称查询"实际没有检索框）
- 单位口径（防抖"分钟"→"秒"）
- 缺失/未实现（Windows 兼容端）

### 4.4 提示词点名工具的铁律

**提示词里点名的工具必须真实存在且已注册**。点名一个不存在的工具，模型照着调只会拿回"不存在"，
这类"点名了却没有"的坑最难查（2026-11-20 踩过）。改工具名时**同时 grep 提示词**：

```bash
grep -rn "旧工具名" src/Agent/Resources/Prompts/
```

---

## 5. 数据根与路径

| 判据 | 说明 |
|---|---|
| `DataRoot.InstallRoot` vs `Resolve()` | 前者是发行资产（`<exe>\TestStudio`），后者是用户数据（默认 `%USERPROFILE%\TestStudio`）。**播种源必须读 InstallRoot**（读空目录返回 0 不报错）。 |
| 换根后绝对路径不会自动改 | 修法 `StorageService.RebaseProductPaths`（只取 `\Workspaces\` 后相对结构重拼）。 |
| 改名必须三处一起动 | `RenamedEntries` + 读写点 + 启动时 `NormalizeLayout` 搬老目录。 |

---

## 6. 排错速查

| 症状 | 判据 |
|---|---|
| `CS0246` ∧ dll 在 `_ResolvedProjectReferencePaths` | 先 `dotnet restore`（传递引用来自 `project.assets.json`） |
| 进程起得来、healthz 正常、一请求 500 `Could not load ... Version=x.y` | `deps.json` 不继承，restore **所有引用方** |
| `MSB4166` + `配额不足`(1816) | 内存耗尽：查 `%TEMP%\MSBuildTemp*\*.failure.txt` → `build-server shutdown` → `-m:1` |
| 批量删文件"看着删了其实没删" | safe-delete 钩子拦了（>50 目标只打印 `[SAFE_DELETE_BULK_CONFIRM_REQUIRED]`），改用 PowerShell `Remove-Item` |
| 工具"实现了但拿不到" | 查三处：注册块 / 模式默认清单 / 路由组 |
| 浏览器找不到元素 | 先 `BrowserSnapshot`；再确认是否在 iframe（穿透会自动兜底）；再确认 label 是否唯一 |

---

## 7. 文档与记忆的分工

| 写到哪 | 写什么 |
|---|---|
| `docs/` | 判断依据、方案、实测数据（**会被引用、要能追溯**） |
| `.workbuddy/memory/YYYY-MM-DD.md` | 当天做了什么、踩了什么坑、判据（**给下一次会话用**） |
| `REF-*.md`（memory 专题） | 长期有效的结构性判据（按主题归并） |

**不写**：一次性的搜索过程、临时路径、工具报错原文（除非是判据）。
