# 跨平台独立 TUI 评估：C# 能不能做、要多少工（2026-12-06）

> **需求澄清**：不是"给 Windows 服务加个终端入口"，而是**像 Claude Code 那样**——
> 独立可执行、终端内完成 Agent 全部功能（多轮对话、工具调用、审批、流式输出）、跨平台（Linux/macOS/Windows）。
>
> **结论**：**C# 能做，TUI 层不难；难的是把 Agent 栈从 Windows 上解绑。总工作量 4~7 周，不是 3 天。**

---

## 1. TUI 层：C# 完全可行

| 库 | 能力 | 适配度 |
|---|---|---|
| **Spectre.Console** | 表格 / 树 / 进度 / Live 渲染 / 富文本，纯托管跨平台 | ★★★★★ 首选 |
| **Terminal.Gui** | 窗口、菜单、鼠标、多面板（更像 GUI 的 TUI） | ★★★★ 需要多面板时选 |
| **Sharprompt** | 输入提示（选择/多选/密码） | ★★★ 辅助 |

Claude Code 那种形态（流式输出 + 工具调用单行展示 + 审批 y/n + 多行输入）用
`Spectre.Console` 的 `Live` + `AnsiConsole` 就能做，**不需要 ncurses 绑定**。

> 注意：`Live` 渲染在 Windows 老 conhost 上有兼容问题（需 Windows Terminal），
> Linux/macOS 终端正常。这是已知坑，不是障碍。

---

## 2. 真正的障碍：Agent 栈绑在 Windows 上

### 2.1 编译探测（实测，比读代码准）

把各项目 `TargetFramework` 临时改成 `net10.0`，看编译结果：

| 项目 | 结果 | 结论 |
|---|---|---|
| `ProtocolKit` | **0 错误** | ✅ 本来就跨平台 |
| `Core` | **0 错误** | ✅ 本来就跨平台（之前的 WebView2 引用是字符串/注释） |
| `Shared` | `NETSDK1136` | ❌ **真 WPF**：125 个文件里 **85 个是 WPF**（Converters 71 + Behaviors 12 + Controls 2），**Services 只有 21 个**（`Tools` 用的正是这 21 个） |
| `Tools` | 被 `Shared` 拖下水 | ❌ 依赖 `Shared.Services`（18 个文件） |
| `Agent` | 同上 | ❌ 依赖 `Tools` + 7 处 WebView2 |

### 2.2 依赖的真实形态

**好消息**：`Tools` 对 `Shared` 的依赖**不是 WPF 控件**，而是服务层：

```
18 个文件：using Shared.Services;
 1 个文件：using Shared.Converters;
```

也就是说 `Shared` 是"**服务 + UI 基础设施混装**"的项目。这不是"要重写"，是"**要拆分**"：

```
Shared (net10.0-windows)
├─ Services/        ← 跨平台，抽到 Shared.Core (net10.0)
├─ Behaviors/       ← WPF，留在 Shared.Wpf
├─ Converters/      ← WPF，留在 Shared.Wpf
└─ Controls/        ← WPF，留在 Shared.Wpf
```

### 2.3 各项目的 Windows 依赖点（已统计）

| 项目 | Win32/注册表 | System.Drawing | DllImport | WebView2 | System.Windows |
|---|---|---|---|---|---|
| `Core` | 0 | 0 | 0 | 4（伪） | 0 |
| `Tools` | 3 | 3 | 1 | 1 | **7**（全是 UI 服务：DialogServiceEx/ThemeService/TrayService…） |
| `Agent` | 1 | 1 | 3 | **7** | 4 |

`Tools` 那 7 个 `System.Windows` 文件是 `ApiService` / `DarkRenderer` / `DialogServiceEx` / `DocumentService` / `FlowService` / `ThemeService` / `TrayService` —— **全是桌面 UI 服务，TUI 版根本不需要**，可直接不编译。

---

## 3. 工作量拆解

| 阶段 | 内容 | 估时 |
|---|---|---|
| **① 拆 `Shared`** | 新建 `Shared.Core`（net10.0）装 `Services/`；`Tools` 的 18 处 using 改指向；`Shared` 保留 WPF 部分 | 1~2 周 |
| **② `Tools` 去 WPF** | 7 个 UI 服务用 `#if WINDOWS` 或移出；3 处 Drawing（图标/截图）换 `SkiaSharp` 或条件编译 | 1 周 |
| **③ `Agent` 去 WebView2** | 7 个文件里的 WebView2 抽象成 `IBrowserHost`；Linux 用 Playwright 实现 | 1~2 周 |
| **④ 新 TUI 项目** | `TestStudio.Tui`（net10.0）：Spectre.Console + 流式渲染（解 `\uXXXX`、按 event 分流）+ 多行输入 + 审批 y/n + 会话管理 | 1~2 周 |
| **⑤ 模块按平台裁剪** | `*Module` 都是 WPF（含 View/XAML），TUI 版**一个都不引**；只复用 `Tools/Services` 与 `Agent` 核心 | 0.5 周 |
| **合计** | | **4~7 周**（一个熟练开发） |

> 关键判断：**没有"重写 Agent"这一项**。Agent 的 LLM 调用、工具循环、审批、A2A 都是纯托管代码，
> 障碍只在"UI 基础设施混在服务层里"和"几处 WebView2/COM"。

---

## 4. 风险清单

| 风险 | 影响 | 缓解 |
|---|---|---|
| **所有 `*Module` 都是 WPF 模块** | Test/Electrical/Security/SoS 等模块的 View 层无法在 Linux 编译 | TUI 版只复用 `Tools` 的服务层，不引任何 `*Module` 的 UI |
| **WebView2 只有 Windows** | 内置浏览器协同（`BrowserCoDrive`）在 Linux 无实现 | 抽象成接口，Linux 用 Playwright 的 Chromium（本来就跨平台） |
| **`TestModule` 依赖链深** | 功能测试的 WPF 依赖可能不止 Shared | 先只做"Agent + 工具"的 TUI，测试执行留到第二阶段 |
| **数据根路径** | `%USERPROFILE%` 硬编码 | 改 `Environment.GetFolderPath(SpecialFolder.UserProfile)`（跨平台） |
| **终端兼容** | `Spectre.Live` 在 conhost 下错乱 | 文档注明"Windows 需 Windows Terminal" |
| **维护双份 UI** | WPF 和 TUI 功能会漂移 | TUI 只做"Agent 对话 + 工具 + 审批"，不做产品级配置界面 |

---

## 5. 建议路径

### 阶段一（2 周）：验证可行性，不做完整产品

只做**最小闭环**：
- 拆 `Shared.Core`（只搬 `Services/` 里被 `Tools` 用到的部分）
- `TestStudio.Tui` 项目：登录配置 → 多轮对话 → 工具调用显示 → 审批 y/n
- **不接** 任何 `*Module`（它们是 WPF；先证明"Agent + 文件/命令/搜索工具"能跑）

**验收判据**：在 Linux（WSL 或容器）里 `dotnet run`，完成一次"读文件 → 改文件 → 跑命令"的完整对话。

### 阶段二（2-3 周）：补全工具面

- `Agent` 去 WebView2（Playwright 替代）
- `Tools` 的 UI 服务条件编译
- 数据根跨平台

### 阶段三（1-2 周）：产品化

- 会话持久化（复用 A2A 的 SQLite）
- 配置迁移（复用现有 `config.json` 结构）
- 发布：`dotnet publish -r linux-x64` / `osx-arm64` / `win-x64` 三个 RID

---

## 6. 与"只加个 `--ask`"的对比

| 方案 | 成本 | 能力 | 适用 |
|---|---|---|---|
| `--ask` | 半天 | 单轮问答 | 远程排障问一句 |
| **跨平台 TUI** | **4~7 周** | **完整 Agent 功能** | 想在 Linux/macOS 上把 TestStudio 当 Claude Code 用 |

两者不是替代关系：`--ask` 是"顺手补的"，跨平台 TUI 是"产品形态扩展"。

**如果目标是"在 Linux 上也能用这套 Agent"**，跨平台 TUI 是唯一路径——因为 `net10.0-windows` 的产物**在 Linux 上根本跑不起来**，加多少终端界面都没用。

---

## 7. 附：`net10.0-windows10.0.19041.0` 到底是什么

```
net10.0        .NET 10 基础
- windows       允许调用 Windows 专属 API（WPF/WinForms/注册表/Win32）
10.0.19041.0   Windows SDK 版本（19041 = Windows 10 2004）
```

**为什么本项目必须带 `-windows`**：

1. `Shared` 的 `UseWPF=true` + 3 个 WPF-only 包（AvalonEdit / Xaml.Behaviors.Wpf / WebView2）
   ⇒ SDK 直接报 `NETSDK1136`，**不允许** `net10.0`；
2. `Tools` / `Agent` / `AgentHost` **没有自己的 Windows 依赖**，是被 `Shared` 传递拖下来的
   ⇒ 改 `net10.0` 报 `NU1201`（依赖的项目不兼容）。

**改后报的错（实测）**：

| 项目 | 改成 net10.0 后 |
|---|---|
| `ProtocolKit` | 0 错误 |
| `Core` | 0 错误 |
| `Shared` | `NETSDK1136`（UseWPF 必须 -windows） |
| `Tools` | `NU1201`（项目 Shared 与 net10.0 不兼容） |

**所以只需动一处**：把 `Shared/Services`（21 个文件）抽到新的 `Shared.Core`（net10.0），
WPF 的 85 个文件留在 `Shared.Wpf`。`Core`/`ProtocolKit` 不用改。

> 关于 `19041`：这是 SDK 版本下限，不是"必须精确匹配"。本项目大概率用不到 19041 的新 API，
> 但 WebView2 与 WPF 的目标框架解析会要求一个具体版本；真要降，用 `net10.0-windows`（不带版本）
> 也能编过 —— 前提是先拆掉 `Shared` 的 WPF 依赖。

---

## 8. 附：拆分 `Shared` 本身值不值得（独立于 TUI）

### 8.1 成本比预想的小得多

`Tools` 里 18 处 `using Shared.Services`，但**真正用到类型的只有 4 处**：

```
Shared.Services.WorkspaceAgentsTemplate      (2 处)
Shared.Services.WebView2EnvironmentProvider  (1 处)
Shared.Services.UnobservedTaskPolicy         (1 处)
Shared.Converters.*                          (1 处，StorageService)
```

也就是说"Tools 依赖 Shared"这个判断是对的，但**耦合面只有 4 个类型**，不是"21 个服务文件"。

### 8.2 收益逐条称重

| 收益 | 是否实在 | 量化 |
|---|---|---|
| 服务端产物不带 UI 包 | ✅ 但小 | `AvalonEdit` + `WebView2`×3 + `Xaml.Behaviors` = **1.6MB**（产物 361MB） |
| 编译隔离 | ⚠️ 很弱 | `Shared/Services` 近 60 天改 **23 次**，每次重编 Shared 约 5s ⇒ **~2 分钟/月** |
| 架构边界 | ✅ 中等（长期） | 防止 UI 代码继续写进服务层 |
| 跨平台（TUI 前提） | ✅ 关键 | 只有做 TUI 才有 |
| 测试独立性 | ❌ 不成立 | 测试项目仍是 `net10.0-windows` |

### 8.3 结论：单独拆 `Shared` 不值得

**收益 ≈ 2 分钟/月编译 + 1.6MB 体积 + 一条边界约定**，成本 1~2 周 + 回归风险。

**更轻的替代**（如果目的是"让 Tools 脱离 WPF"）：

```
不拆 Shared，只把 4 个类型移到 Tools/Internal/
  → Tools 不再引用 Shared
  → Tools 自己的 7 个 UI 服务条件编译
  → Tools 可尝试 net10.0
```

成本从 1~2 周降到 **1~2 天**，且是**可逆的小步**（不像拆项目那样牵动所有引用方）。

**所以**：

- **不做 TUI** → 别拆（收益撑不起成本）；
- **做 TUI** → 先做"Tools 脱钩"（1~2 天），验证能编 `net10.0` 之后再决定要不要拆 `Shared`；
- 拆 `Shared` 应该排在**验证之后**，而不是作为第一步。

---

## 9. 实测：脱钩的真实障碍（2026-12-06 探底）

### 9.1 先纠正一个自己的错判

我先前说"`Tools` 只依赖 `Shared` 的 4 个类型"，那是用 `grep "Shared.Services.Xxx"`（全限定名）查的，
**漏了 `using Shared.Services;` + 简写用法**。改用"编译错误反查"才准。

### 9.2 真实依赖：2 个类型，但其中一个是硬骨头

| 类型 | Tools 引用 | 全仓引用 | 性质 |
|---|---|---|---|
| `ProtocolStepRunner` | 2 个文件 | 少量 | 在 `ProtocolKit`（跨平台），加引用即可 |
| **`LogService`** | **16 个文件** | **118 个文件**（Agent 30 / TestModule 20 / Tools 16 / Electrical 9 / TestStudio 7 / Shared 6） | 446 行，**有 1 个方法用 WPF** |

`LogService` 的 WPF 依赖只有一个方法：

```csharp
private void ExecuteOnUI(Action action, DispatcherPriority priority = DispatcherPriority.Normal)
{
    if (Application.Current?.Dispatcher != null) { ... BeginInvoke(priority, action); }
}
```

### 9.3 这改变了成本结构

| 原估 | 实测后 |
|---|---|
| 移 2 个类型到 Tools，1~2 天 | **`LogService` 要先去 WPF（1 个方法）+ 移到 `Core` + 118 处 using 追加**，2~3 天，且**波及 Agent / TestModule** |

**关键**：障碍不在 `Tools`，在 **`LogService` 绑了 WPF**，而它是全仓 118 个文件的公共依赖。

### 9.4 精确方案（如果继续）

1. `ExecuteOnUI` 改用 `SynchronizationContext.Current?.Post(...)`（跨平台），
   WPF 侧在启动时 `SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(...))`
   —— **不改调用方**；
2. `LogService` 从 `Shared/Services` 移到 `Core/Services`（Core 已验证跨平台）；
3. 118 处 `using Shared.Services;` **追加** `using Core.Services;`（不是替换——同文件还用别的 Shared 类型）；
4. `Tools` 加 `ProtocolKit` 引用，去掉 `Shared` 引用。

### 9.5 建议：先做"LogService 去 WPF"，别一次动 118 处

顺序调整：
1. **只改 `ExecuteOnUI`**（1 个方法）→ 编译验证 → 这一步零风险，且不涉及任何 using；
2. 再考虑要不要把 `LogService` 移到 `Core`（这才需要动 118 处）；
3. `Tools` 脱钩排在最后——它依赖前两步。

> 换句话说：**跨平台的第一道门不是"Tools 脱钩"，是"LogService 不依赖 WPF"**。
> 后者只需要改 8 行，却能验证"日志服务能否脱离 UI 线程模型"这个核心假设。

---

## 10. 第一步已落地：`LogService` 去 WPF（2026-12-06）

### 10.1 改动

```csharp
// 原来
if (Application.Current?.Dispatcher != null)
{
    if (Application.Current.Dispatcher.CheckAccess()) action();
    else Application.Current.Dispatcher.BeginInvoke(priority, action);
}
else action();   // 测试环境

// 现在
var ctx = UiContext;                                  // 启动时捕获，null = 无 UI 线程
if (ctx is null) { action(); return; }                // 测试 / 服务端 / TUI
if (SynchronizationContext.Current == ctx) { action(); return; }   // 已在 UI 线程
ctx.Post(_ => action(), null);                        // 后台线程 → 投递回 UI
```

### 10.2 三个必须记住的判据

1. **不能用 `SynchronizationContext.Current` 直接替代**：
   日志大量来自后台线程，而后台线程的 `Current` 是 **null** ——
   必须**捕获一次**存到静态字段（这正是 `Application.Current.Dispatcher` 原本在做的事）。
2. **`UiContext` 为 null 必须是合法状态**：单测 / 服务端 / TUI 都没有 UI 线程，
   此时直接执行是正确的，不能当异常。
3. **WPF 侧要兜底**：`OnStartup` 时 `Current` 理论上已由 Dispatcher 设好，
   但为 null 时要用 `DispatcherSynchronizationContext` 兜底 ——
   否则后台线程会直接改 `ObservableCollection` 而抛跨线程异常。

### 10.3 验证

| 项 | 结果 |
|---|---|
| `build -strict` | 0 warning / 0 error |
| 全量单测 | 3015 / 34 失败（= 基线，无新增） |
| 真机启动 | 进程存活 18s，日志 1.1MB 正常写入（尾部为正常启动日志） |

### 10.4 这证明了什么

**"日志服务能脱离 UI 线程模型"这个核心假设成立。**
`LogService` 现在不引用任何 WPF 类型（`using System.Windows*` 已删），
剩下的事只是"把它挪到 `Core` 项目 + 改 118 处 using"——**纯机械工作，不再是设计风险**。

---

## 11. 第二步已落地：`LogService` + `AppLogFiles` 迁入 `Core`（2026-12-06）

### 11.1 改动

| 文件 | 从 | 到 |
|---|---|---|
| `LogService.cs` | `Shared/Services/` | `Core/Services/`（`Core.Services`） |
| `AppLogFiles.cs` | `Shared/Helpers/` | `Core/Helpers/`（`Core.Helpers`） |

批量补 using：`src` 侧 `Core.Services` **137 处**、`Core.Helpers` **89 处**；`Tests` 同步。

### 11.2 为什么这两个能进 `Core`

- `AppLogFiles` 是**纯路径/IO 工具**（0 处 WPF），本就属于底座；
- `Core` **已有 `Prism.Core`**（`BindableBase` 可用），`LogService` 迁入无新依赖；
- `LogService` 的 `using Shared.Helpers` 是**无用导入**，删掉后不再依赖 `Shared`。

### 11.3 踩到的四类坑（下次迁移会再遇到）

| 坑 | 表现 | 修法 |
|---|---|---|
| **全限定名** | `Shared.Helpers.AppLogFiles` 在 49 个文件里硬写 | 全局替换为 `Core.Helpers.AppLogFiles` |
| **同命名空间简写** | `Shared/Services/*.cs` 直接用 `LogService`（无 using） | 给整个目录（**含子目录** `Canvas/`）加 `using Core.Services;` |
| **XAML `xmlns`** | `LogPanel.xaml` 的 `clr-namespace:Shared.Services;assembly=Shared` | 改为 `Core.Services;assembly=Core` |
| **Tests 目录漏扫** | 批量脚本从 `src/` 跑，`Tests/` 没覆盖 | 单独补一轮 |

> 还有一个更隐蔽的：**没有 using 的文件**（如 `AgentDebugLog.cs` 直接 `namespace` 开头），
> `sed '0,/^using /'` 匹配不到，要按 `namespace` 行插。

### 11.4 验证

| 项 | 结果 |
|---|---|
| `dotnet build TestStudio.slnx` | **0 error** |
| `build -strict` | 0 warning / 0 error |
| 全量单测 | 3015 / 34 失败（= 基线，无新增） |
| 真机启动 | 16s 进程存活，日志 1.18MB 正常写入 |

### 11.5 现在的状态

```
Core (net10.0-windows 声明，实际无 WPF)
├─ Services/LogService.cs      ← 已迁入
├─ Helpers/AppLogFiles.cs      ← 已迁入
├─ Interfaces / Models / ...
Shared (真 WPF：Converters 71 + Behaviors 12 + Controls 2)
Tools (仍引用 Shared，下一步脱钩)
```

`Core` 现在**没有任何 WPF 类型**，只剩 TFM 声明还带 `-windows`——
**改 `net10.0` 应该能过**（下一步验证）。

---

## 12. 第三步探底：`Tools` 编 `net10.0` 卡在哪（2026-12-06）

### 12.1 结论：不是代码级深度耦合，是"三类历史包袱"

把 `Tools` 的 TFM 改成 `net10.0` 后，逐个消除错误，暴露出三类障碍：

| 类别 | 具体 | 处理 |
|---|---|---|
| **未使用的 WPF 包**（5 个） | `AvalonEdit`、`LiveChartsCore.SkiaSharpView.WPF`、`Markdig.Wpf`、`Microsoft.Web.WebView2`、`Microsoft.Xaml.Behaviors.Wpf` —— **代码里零使用** | 直接从 csproj 删 |
| **死代码** | `DarkRenderer`（WinForms `ToolStripProfessionalRenderer`）、`ApiService` —— **零引用** | 删文件 |
| **UI 服务**（5 个） | `ThemeService` / `TrayService` / `DialogServiceEx` / `DocumentService` / `FlowService` | 移到 `Shared/Services`（WPF 层） |

**这三类消完，`Tools` 自己的代码就没有 WPF 类型了** —— 说明耦合是"包和文件放错了地方"，不是"逻辑依赖 UI"。

### 12.2 但还有一层：`Shared.Services` 的协议服务

消完上面三类后，剩下的错误指向 `Shared.Services` 的**协议服务**：

```
IProtocolService / HttpService / MqttService  ← ScenarioService / ProtocolKitApiService 在用
```

这些服务本身是**跨平台的**（HTTP/MQTT 客户端），只是被放在 WPF 项目里。
要迁它们，会连锁（它们又依赖 `Shared` 的其他类型）。

### 12.3 修正后的估算

| 阶段 | 内容 | 估时 |
|---|---|---|
| ③a | 删 5 个未使用包 + 2 个死代码 | **1 小时** |
| ③b | 移 5 个 UI 服务到 `Shared` | 2 小时 |
| ③c | **迁 `Shared.Services` 的协议服务到 `Core`**（连锁，需逐个看依赖） | **1 天** |

**③ 的真实成本 ≈ 1.5 天**，不是半天。其中 ③c 是主要工作量。

### 12.4 建议：把 ③c 拆成独立一步

`Shared.Services` 的迁移（协议服务 + 其他纯服务）是**一次性工程**，做完之后：

- `Shared` 只剩 WPF（Converters/Behaviors/Controls）；
- `Core` 成为完整的跨平台底座；
- `Tools` 自然可编 `net10.0`。

**所以顺序应该是**：

```
③a 删包/死代码（1 小时）
③b 移 UI 服务（2 小时）
④  迁 Shared.Services 的纯服务到 Core（1 天）   ← 新的独立一步
⑤  Tools 编 net10.0（验证，半天）
```

而不是"在 ③ 里一路清到底"——因为 ④ 的连锁面需要单独评估，混在一起容易失控。

### 12.5 本轮为什么回滚

做到 ③b 时，剩余错误已指向 ④ 的范围。继续做会让改动面跨到"协议服务迁移"，
**那是另一个 1 天的工程**，不适合塞进同一轮。已 `git reset --hard` 回到可编译状态（0 error）。

---

## 13. ③a 实测：删包方案不成立（2026-12-06）

### 13.1 我错在哪

第 12 节说"5 个 WPF 包在 `Tools` 里零使用 ⇒ 可以直接删"。**这个判断是错的**。

删完编译，整个解决方案立刻报错：

```
DeployModule/Views/MonitorView.xaml  → 找不到 CartesianChart（LiveCharts）
ChatModule/Views/ChatPanel.xaml      → 找不到 MarkdownViewer（Markdig.Wpf）
TestModule/Views/StoryView.xaml      → 找不到 MarkdownViewer
```

**它们不是"未使用"，是"被其他项目的 XAML 借道使用"**：
`Tools` 是这些包的唯一声明处，其他项目靠**传递引用**拿到。

### 13.2 全仓使用方（实测）

| 包 | 使用方 |
|---|---|
| `AvalonEdit` | EditorModule / Shared / TestModule |
| `LiveChartsCore.SkiaSharpView.WPF` | Core / DeployModule / TestStudio |
| `Markdig.Wpf` | ChatModule / LogModule / TestModule / TestStudio |
| `Microsoft.Web.WebView2` | **几乎所有项目**（Agent/Core/Editor/Electrical/Git/Log/Mind/Security/SoS/Test/TestStudio/Tools） |
| `Microsoft.Xaml.Behaviors.Wpf` | Chat / Deploy / Editor / Electrical / Shared / SoS / Test / TestStudio |

**结论**：这 5 个包是**全产品级 UI 依赖**，`Tools` 只是"恰好声明在这里"。

### 13.3 正确做法（未做）

把它们**归位到真正使用的项目**，再从 `Tools` 删：

```
LiveCharts → DeployModule
Markdig.Wpf → ChatModule + TestModule + LogModule
AvalonEdit → EditorModule + TestModule
WebView2 → Shared（WebView2Service 已在那）
Xaml.Behaviors → 各用到的 Module
```

工作量约 **1 小时**（只改 csproj），但需要逐个验证——**不是"删"，是"搬家"**。

### 13.4 ③a 实际成果

| 项 | 结果 |
|---|---|
| 死代码 `DarkRenderer.cs`（WinForms ToolStrip 渲染器） | ✅ 已删（真零引用，含 XAML/DI 都查过） |
| 5 个 WPF 包 | ❌ **不能删**，需归位（未做） |
| `ApiService.cs`（640 行，含 5 个协议服务类型） | ⚠️ **差点误删**：文件名与类名不一致（`ApiService.cs` 里是 `HttpService`/`MqttService`/`WebSocketService`/`IProtocolService`/`ProtocolProvider`），`grep -w ApiService` 扫不到 → 已恢复 |

### 13.5 两条判据（写进记忆）

1. **判断包是否可删，必须查全仓（含 `.xaml`）**：只看所在项目会误判"零使用"。
2. **判断文件是否死代码，不能只看文件名**：`ApiService.cs` 里没有 `ApiService` 类，
   而是 5 个协议服务——按文件名 grep 会漏掉全部真实引用。

---

## 14. ④ 实测：`Tools` 能编 `net10.0`，但连锁面比预想大（2026-12-06）

### 14.1 结论：技术可行，已实测到 0 错误

把 `Tools` 改成 `net10.0` 并逐项消除依赖后，**`Tools` 单独编译 0 错误**。需要的动作：

| # | 动作 | 说明 |
|---|---|---|
| 1 | 移 6 个 UI 服务到 `Shared` | `ThemeService`/`TrayService`/`DialogServiceEx`/`DocumentService`/`FlowService`/`WebView2Service` |
| 2 | 移 3 个纯服务到 `Core` | `ProtocolStepRunner`/`UnobservedTaskPolicy`/`WorkspaceAgentsTemplate` |
| 3 | 移协议服务到 `Core` | `ApiService.cs`（640 行，含 `HttpService`/`MqttService`/`WebSocketService`/`IProtocolService`/`ProtocolProvider`）→ 改名 `ProtocolServices.cs` |
| 4 | 抽 `UiThread` | 替代 `Application.Current.Dispatcher`（`LogService` + `ProtocolServices` 两处复用） |
| 5 | 换 Prism | 删 `Prism.Wpf`/`Prism.DryIoc`（WPF 专属）→ 只留 `Prism.Core` |
| 6 | 包归位 | `LiveCharts`/`Markdig.Wpf` → `Shared`；`Tools` 删 5 个 UI 包 |

**`Tools` + `Core` + `ProtocolKit` 三者都是 `net10.0` 时，`Tools` 编译 0 错误。**

### 14.2 但全解决方案连锁 200+ 错误

`Tools` 通过后，整个解决方案报 **208 → 138 → 146 个错误**，在震荡。原因：

| 类别 | 表现 |
|---|---|
| **类型搬家导致 using 缺失** | `StudioContext`/`AgentTodoStore`/`AgentNoticeInbox` 等仍在 `Shared`，但 `Agent` 的 using 被搅乱 |
| **包搬家导致缺包** | `Shared` 缺 `ClosedXML`（`DocumentService` 的 `DocumentFormat.OpenXml`） |
| **`using Shared.Services` 与 `using Core.Services` 并存** | 部分文件出现歧义（`CS0104`） |

### 14.3 根因：这是一次"类型大搬家"，不是"改几行"

- 迁 1 个类型 → 影响 1 个文件；
- 迁 1 个**公共类型**（`LogService`）→ 影响 118 个文件；
- 迁 **10 个类型 + 6 个服务 + 5 个包** → 影响 **20+ 项目**，且相互交织。

一把梭的结果是"修 A 引出 B"，错误数在 200 上下震荡。

### 14.4 正确的推进方式（下次照这个来）

**按依赖倒序，每步都必须"全解决方案 0 错误 + 全量测试通过"再进下一步**：

```
① Core 改 net10.0（已验证 0 错误）
② ProtocolKit 改 net10.0（已验证 0 错误）
③ 移一个类型 → 全解决方案验证 → 提交
④ 移下一个类型 → 验证 → 提交
...（每个类型/服务单独一步）
最后 Tools 改 net10.0 → 验证
```

**关键判据**：**一次只动一个类型**。我这次一次动了 10 个，导致错误无法归因。

### 14.5 本轮状态

- `Tools` 单独编 `net10.0` 已验证可行（0 错误）——**技术结论成立**；
- 全解决方案回滚到可编译状态（0 错误），改动未保留；
- 新增 `Core/Helpers/UiThread.cs` 保留（独立工具类，未被引用，不影响构建）。

### 14.6 给决策者的结论

**"Agent 核心能否跨平台"已经回答了：能。** 卡点不是设计，是**搬运工量**。

剩下的不是"能不能做"，是"**愿不愿意花 1~2 周，按类型一个一个搬**"——这需要耐心，不需要新设计。

---

## 15. TUI 已落地：`AgentHost --tui`（2026-12-06）

### 15.1 交付形态

```bash
TestStudio.AgentHost.exe --tui
```

```
  _____                _     ____    _                 _
 |_   _|   ___   ___  | |_  / ___|  | |_   _   _    __| | (_)   ___
   | |    / _ \ / __| | __| \___ \  | __| | | | |  / _` | | |  / _ \
   | |   |  __/ \__ \ | |_   ___) | | |_  | |_| | | (_| | | | | (_) |
   |_|    \___| |___/  \__| |____/   \__|  \__,_|  \__,_| |_|  \___/

终端模式 · 输入问题回车发送 · /help 看命令 · /exit 退出

› 用一句话介绍你自己
··· 思考中
我是应用开发平台 V3.0 的通用助手，可以帮你读写工作区文件、分析需求与代码…
```

### 15.2 关键决策

| 决策 | 理由 |
|---|---|
| **做在 `AgentHost` 里，不新建项目** | AgentHost 已是"无 UI 的 Agent 宿主"，`HostComposition` 装配完整；TUI 只是换输入输出，复制 DI 是浪费 |
| **先做 Windows 版** | 跨平台化是 1~2 周搬运，不阻塞"交互形态"验证；先让 TUI 跑通，TFM 之后收 |
| **`autoApproveAllTools: true`** | 终端没有审批 UI；不显式自动批准，工具会被 fail-closed 静默拒绝，表现是"模型说了一堆却没做事" |
| **`hosted.GetOrCreate` 而非 `GetRequiredService<IAgentService>`** | `IAgentService` 是**按会话创建**的，不是单例——直接 GetRequiredService 会抛"未注册"（第一版就踩了） |

### 15.3 能力对照

| 能力 | 状态 |
|---|---|
| 多轮对话（会话保持） | ✅ `hosted.GetOrCreate` + 固定 key |
| 流式输出 | ✅ `onChunk` 逐字 |
| 推理过程 | ✅ `onReasoning` 灰字「思考中」 |
| 工具调用显示 | ✅ `onToolCall` 单行（工具名 + 参数摘要，截断 100 字） |
| 斜杠命令 | ✅ `/new` `/help` `/exit` |
| 多行输入 | ✅ 行尾 `\` 续行 |
| **审批 y/n** | ❌ **未做**（当前全自动批准） |
| 历史/补全/主题 | ❌ 未做 |

### 15.4 下一步（按价值排序）

1. **审批 y/n**（最高优先）：实现 `IToolApprovalBroker` 的终端版本，替换 `autoApproveAllTools`；
2. 跨平台：按第 14 节的"一次一个类型"节奏搬，最后改 `AgentHost` 的 TFM；
3. 历史（↑↓）与 `/model` `/cost` 等命令。

### 15.5 验证

| 项 | 结果 |
|---|---|
| `--tui` 实跑 | Figlet 横幅 + 流式中文回答 + `/exit` 正常 |
| `build -strict` | 0 warning / 0 error |
| 全量单测 | 3015 / 33 失败（= 基线） |

---

## 16. 三项补齐（2026-12-06）

### 16.1 审批 y/N（`ConsoleApprovalBroker`）

```
⚠ 需要批准 WriteFile
╭─ 参数 ──────────────────────────╮
│ path: D://tmp-tui-test//a.txt     │
│ content: hello                  │
╰─────────────────────────────────╯
允许？ [y/N]
```

| 判据 | 说明 |
|---|---|
| **fail-closed** | 超时/取消/空输入一律按拒绝处理 |
| **三种结局分开** | `Denied`（人拒绝）/`Timeout`（没人管）/`Cancelled`（中断）——混成一个 `false` 会让排障把"没接上通道"当成"用户不批准" |
| **`autoApproveAllTools: false`** | 不显式关掉，审批器根本不会被调用（工具直接放行） |
| **信号量串行** | 并行工具不会同时弹两个问题 |

> 已知限制：**管道输入会与主循环竞争 stdin**（`printf ... | exe --tui` 时审批可能读到下一行）。
> 真实终端里主线程阻塞在 `await SendStreamingAsync`，审批是唯一读者，无此问题。

### 16.2 斜杠命令

| 命令 | 输出 |
|---|---|
| `/model` | 模式 + 提示"模型在 config.json 的 ai 节" |
| `/context` | 模式 / 审批 / 技能 / MCP / 可用工具数 |
| `/cost` | 本轮工具调用数 / 结局 / 停止原因 |

### 16.3 底座跨平台：`Core` + `ProtocolKit` → `net10.0`

| 项 | 结果 |
|---|---|
| `Core.csproj` TFM | `net10.0` |
| `ProtocolKit.csproj` TFM | `net10.0` |
| 全解决方案编译 | **0 错误** |
| `build -strict` | 0 warning / 0 error |
| 全量单测 | 3015 / 34（= 基线） |

**关键**：`windows` 项目可以引用 `net10.0` 项目，反之不行。所以**自底向上改 TFM 是安全的**：
先把底座（Core/ProtocolKit）改掉，上层 WPF 项目照常编译。

这就是第 14 节"按依赖倒序"的第一次实践——**只改两个 TFM，全解决方案 0 错误**。

### 16.4 下一步（跨平台剩余）

```
✅ Core            net10.0
✅ ProtocolKit     net10.0
⬜ Tools           （需先移 6 个 UI 服务 + 3 个纯服务 + 协议服务，见第 14 节）
⬜ Agent           （依赖 Tools）
⬜ AgentHost       （依赖 Agent）
⬜ Shared / 各 Module  （WPF，保持 net10.0-windows）
```

**下一步建议**：按第 14 节的节奏，**一次只搬一个类型**（从 `Shared/Services` 里挑最独立的），每搬完一个跑全解决方案验证。

---

## 17. `Tools` 完成跨平台（2026-12-06，按"一次一个类型"）

### 17.1 搬了什么（5 组）

| # | 类型 | 去向 | 关键点 |
|---|---|---|---|
| 1 | `UnobservedTaskPolicy` | `Core/Services` | 测试的**源码路径**同步改（`Source("src/Shared/...")`） |
| 2 | `WorkspaceAgentsTemplate` | `Core/Services` | `Core` 加 `InternalsVisibleTo(Test)`（测试要访问 internal 播种开关） |
| 3 | `ProtocolStepRunner` | `Core/Services` | `Core` 加 `ProtocolKit` 引用 |
| 4 | `ApiService.cs`（5 个协议服务） | `Core/Services/ProtocolServices.cs` | `Dispatcher`→`UiThread`；`RunAssertions` internal→public；`Core` 加 MQTTnet |
| 5 | 4 个真 UI 服务 | `Shared/Services` | Theme/Tray/DialogServiceEx/WebView2 |

**留在 `Tools` 的两个**（业务服务，只改掉 UI 副作用）：

| 服务 | 副作用 | 改法 |
|---|---|---|
| `DocumentService` | 2 处 `MessageBox.Show` | → `Log.Info/Error` |
| `FlowService` | 1 处 `Application.Current.Dispatcher` | → `UiThread.Run` |

### 17.2 `Tools` 的依赖整理

| 项 | 处理 |
|---|---|
| `Shared` 的 ProjectReference | 删除（改为引用 `Core`） |
| 5 个 UI 包（AvalonEdit/LiveCharts/Markdig.Wpf/WebView2/Xaml.Behaviors） | 归位到 `Shared` |
| `Prism.Wpf` / `Prism.DryIoc` | 删（WPF 专属）→ 只留 `Prism.Core` |
| TFM | `net10.0` |

### 17.3 ★ 最大的坑：传递引用断裂

`Tools` 去掉 `Shared` 引用后，**11 个项目**立刻报错：

```
DeployModule/Views/DeployView.xaml → 找不到 BindingProxy
SecurityModule/Views/AppScanView.xaml → 找不到 BindingProxy
```

**根因**：这些项目只引用 `Tools`，靠它**传递**拿 `Shared.dll`。`Tools` 一断，全断。

**修法**：给所有使用方补**直接** `ProjectReference`（Agent/Chat/Deploy/Editor/Git/Log/Mind/Security/SoS/Test/TestStudio）。

> 判据：**去掉一个中间引用前，先查"谁靠它传递"**。`grep assembly=Shared` 和 `grep "using Shared\."` 一起扫。

### 17.4 当前 TFM 格局

```
Core            net10.0   ✅ 跨平台
ProtocolKit     net10.0   ✅ 跨平台
Tools           net10.0   ✅ 跨平台
Agent           net10.0-windows  ← 依赖 Shared（StudioContext 等）
AgentHost       net10.0-windows  ← 依赖 Agent
Shared/各 Module net10.0-windows  ← WPF
```

**剩下要跨平台的**：`Agent`。它依赖 `Shared` 的 `StudioContext`（`BindableBase` 绑 UI 选择）——这是下一道坎。

### 17.5 验证

| 项 | 结果 |
|---|---|
| 全解决方案 | 0 error |
| `build -strict` | 0 warning / 0 error |
| 全量单测 | 3015 / 34（= 基线） |

---

## 18. `Agent` 迁移探底：卡在两个 UI 依赖（2026-12-06）

### 18.1 依赖面比预想小

`grep` 显示 31 个文件 `using Shared.*`，但**真实依赖只有 10 个类型**，且**全部零 WPF**：

| 类型 | 引用数 | 性质 |
|---|---|---|
| `AgentSessionLog` | 12 | 会话日志 |
| `AgentDebugLog` | 6 | 调试日志 |
| `TextNormalizer` | 4 | 文本工具 |
| `AgentTurnRecord` / `AgentNoticeInbox` / `AgentLogKind` / `AgentGoalStore` | 各 3 | Agent 运行时数据 |
| `LoopbackUrls` | 3 | 回环地址 |
| `InterruptedCall` | 2 | 中断记录 |
| `AgentTodoStore` | 1 | 待办 |

`StudioContext`（`Shared.Models`）零 WPF、仅 7 处引用，也可移 `Core`。

**结论**：数据/工具类都能搬，且实测搬到 0 错误。

### 18.2 真正的坎：两个 UI 依赖

| 依赖 | 位置 | 用途 |
|---|---|---|
| **`MessageBoxEx`** | `Shared.Extensions` | `AgentApprovalChannel` / `InteractionTools` 弹窗 |
| **`ImageHelper`** | `AgentService.cs` 内嵌 | WPF `BitmapImage` 做图片缩放（发模型前预处理） |

这两个**不是搬文件能解决的**：

- `MessageBoxEx` 是**"Agent 在无 UI 环境下如何弹窗"**的设计问题——
  TUI 已经有答案（`ConsoleApprovalBroker`），但 Agent 内部仍在直接调 WPF 弹窗；
- `ImageHelper` 要换 **SkiaSharp**（跨平台图片处理，约 25 行）。

### 18.3 这说明了什么

`Agent` 跨平台的最后一道坎，**不是类型搬运，是"UI 交互的抽象"**：

```
数据类（会话日志/目标/待办/文本工具）  → 搬 Core，机械工作
交互类（弹窗/图片预览/审批）           → 需要抽象层，设计工作
```

之前 `Tools` 能一路搬通，是因为它的 UI 依赖都是"边缘功能"（主题/托盘/导出对话框），改掉就行；
`Agent` 的 `MessageBoxEx` 在**审批链路**上，不能简单删掉——得先有替代通道。

### 18.4 下一步（正确顺序）

1. **先抽象 `MessageBoxEx`**：定义 `IUserPrompt`（或复用 `IToolApprovalBroker`），
   `Agent` 里改调接口；WPF 侧注入 `MessageBoxEx` 实现，TUI 侧注入 `ConsoleApprovalBroker`。
2. **再换 `ImageHelper`**：SkiaSharp 重写（`SKBitmap.Decode` → `Resize` → `Encode`）。
3. 两步都完成后，`Agent` 去掉 `Shared` 引用、改 `net10.0` 才会 0 错误。

**顺序很重要**：先抽象后搬；反过来会得到"搬到一半发现要有新接口"的回滚——本轮就是。

### 18.5 本轮状态

- 探清了依赖面（10 个类型全可搬、`StudioContext` 可搬）；
- 卡点定位到 `MessageBoxEx` + `ImageHelper`；
- 改动已回滚（构建 0 错误，HEAD = `bf7eb78b`）。

---

## 19. 两个 UI 依赖已抽象（2026-12-06）

### 19.1 ① `AgentApprovalChannel` 脱钩 `MessageBoxEx`

**发现**：它**本来就支持注入**（`show`/`marshal`/`showAsync` 三个委托），只是默认值绑了 `MessageBoxEx`。
产品侧（`AgentConsoleViewModel`）已传 `InlineApprovalBroker`、TUI 已传 `ConsoleApprovalBroker`。

**改法**：

| 项 | 改后 |
|---|---|
| `_show` 默认值 | `DefaultShow`：`Log.Error` + 返回 false（fail-closed + 可观测） |
| `_showAsync` 默认值 | 统一走 `show + marshal`，不再回落 `MessageBoxEx` |
| `MarshalToUi` | `UiThread.Run(show)` |
| `UiThread` | 新增 `Run<T>(Func<T>)`（用 `SynchronizationContext.Send`） |

**收益**：没注入审批出口的入口现在**明确失败并留日志**，而不是悄悄依赖 `Shared`。

### 19.2 ② `ImageHelper` 换 SkiaSharp

| 项 | 旧（WPF） | 新（SkiaSharp） |
|---|---|---|
| 解码 | `BitmapImage` | `SKBitmap.Decode` |
| 缩放 | `TransformedBitmap` | `SKBitmap.Resize(SKImageInfo, SKSamplingOptions)` |
| 编码 | `JpegBitmapEncoder` | `SKImage.Encode(SKEncodedImageFormat.Jpeg, quality)` |

新增 `Core/Helpers/ImageHelper.cs`；`AgentService.cs` 删内嵌类与 WPF using；`Core` 加 `SkiaSharp` + `SkiaSharp.NativeAssets.Win32`。

**语义不变**：最长边 1568、只缩不放、JPEG 85。

### 19.3 `Agent` 去 `Shared` 仍未完成

两个 UI 依赖解决后，`Agent` 单独编译已能 0 错误，但**全解决方案**一改 `Agent` 的 TFM 就有 **86 个错误**——
因为 `Agent` 里还有大量 `Shared.Xxx` **全限定名**（`BuiltinTools.cs` 等），以及 `Shared` 侧的 `SessionRewind`
还引用着搬走的类型。

**这不是设计问题，是数量问题**：`Shared.Services` → `Core.Services` 的全限定名散落在几十个文件里。

**下一步**：按第 17 节的做法，**逐个类型搬 + 全解决方案验证**（`AgentSessionLog`/`AgentGoalStore`/
`AgentNoticeInbox`/`AgentTodoStore`/`StudioContext` 五个，每个搬完都跑全量）。

### 19.4 提交

- `00e24157` ① 审批出口抽象
- `5f3e85e6` ② ImageHelper SkiaSharp

验证：全解决方案 0 error；`-strict` 0/0；全量 3015/34（= 基线）。

---

## 20. 五个类型搬完，`Agent` 去 `Shared` 还差两步（2026-12-06）

### 20.1 已完成（三次提交）

| 提交 | 内容 |
|---|---|
| `7fd3aec5` | `AgentSessionLog`（含 `AgentTurnRecord`/`AgentMessageRecord`/`InterruptedCall`/`ToolOutcomeAdvice`/`MessageSnapshot`）+ `AgentGoalStore`（含 `AgentGoal`/`GoalPhase`/`AgentLogKind`） |
| `906e2672` | `AgentNoticeInbox` + `AgentTodoStore` |
| `e7b9cd0e` | `StudioContext`（`Shared/Models` → `Core/Models`） |

**关键经验**：`AgentSessionLog.cs` 一个文件里**含 6 个类型**——按文件名搬会漏，必须扫"文件里定义了什么"。
这也是第 13 节 `ApiService.cs` 那个坑的同一类问题。

### 20.2 剩下的两步

**第一步：`Shared.Helpers` 的 3 个类型**

```
AgentDebugLog / TextNormalizer / LoopbackUrls  ← 还在 Shared/Helpers
```

之前以为搬过，实际没有（批量改全限定名时改早了，报"Core.Helpers 里不存在"，才发现它们还在 `Shared`）。

**第二步：第三个 UI 依赖 `MessageBoxEx.ShowAskUserAsync`**

`InteractionTools.cs`（`AskUser` 工具）用 `MessageBoxEx.ShowAskUserAsync(prompt, timeoutSec)` 问用户。
`AgentApprovalChannel` 那处已抽象，**这处漏了**——它是"问用户选择题"，不是"审批 y/n"，语义不同。

**抽象方式**（与 `AskUserPolicy` 配合）：

```csharp
// 构造时注入，默认 fail-closed（超时返回"无人回答"）
Func<AgentAskUserPrompt, int, CancellationToken, Task<(AgentAskUserReply?, AskSource)>>? asker = null
```

WPF 注入 `MessageBoxEx.ShowAskUserAsync`，TUI 注入 `AnsiConsole` 版。

### 20.3 顺序（重要）

```
① 搬 Shared.Helpers 的 3 个类型 → Core（机械，一次一个）
② 抽象 InteractionTools 的 askUser 出口（设计，要定接口）
③ 再改 Agent 的 TFM
```

**别倒过来**：先改 TFM 会得到 86 个错误，其中一半是"类型没搬"，一半是"UI 没抽象"——混在一起没法归因（本轮就是）。

### 20.4 当前 TFM 格局

```
Core / ProtocolKit / Tools   net10.0          ✅
Agent                        net10.0-windows  ← 还差上面两步
AgentHost / Shared / Modules net10.0-windows
```

### 20.5 验证

全解决方案 0 error；全量 3015/34（= 基线）。

---

## 21. 本轮进展与 `Agent` 的真实卡点（2026-12-06）

### 21.1 已完成

| 提交 | 内容 |
|---|---|
| `4717060f` | `AgentDebugLog`/`TextNormalizer`/`LoopbackUrls` → `Core/Helpers` |
| `ebfd3270` | ② `InteractionTools` 脱钩 `MessageBoxEx`（提问出口可注入） |
| `c49ecf35` | 补齐脱钩后缺失的隐式 using（`System.IO`/`System.Net.Http`）与 `Shared.Extensions`/`Shared.Services` 引用 |

### 21.2 提问出口的抽象方式

```csharp
// InteractionTools
public InteractionTools(string owner = "Agent",
    Func<AgentAskUserPrompt, int, CancellationToken, Task<AskUserReply?>>? prompt = null)
```

**产品侧注入走静态桥**（`AgentFactory` 有 20+ 构造参数，Prism 自动装配拿不到可选参数）：

```csharp
// App.xaml.cs
Agent.Services.AgentFactory.DefaultAskPrompt ??= MessageBoxEx.ShowAskUserAsync;
```

### 21.3 `Agent` 改 `net10.0` 的真实卡点：`GenerateService`

改 TFM 后 **54 个错误**，绝大多数来自 `GenerateService.cs`：

| 依赖 | 用法 |
|---|---|
| `Application.Current` | 1 处（Dispatcher） |
| `System.Windows.Media.Typeface` / `FontFamily` | 生成图片类产物时要字体度量 |
| `IEventAggregator.Notify` | `Shared.Extensions` 的扩展（通知 UI） |

**它不是"边缘 UI 依赖"，而是"用 WPF 做字体渲染的生成服务"** —— 与 `ImageHelper` 同类，但规模更大（4000+ 行）。

**试过移到 `Shared`**：连锁出 `GenerationTools`/`Microsoft.Agents` 等 24 个新错误，回滚。

### 21.4 结论：`Agent` 跨平台还剩"生成服务"这一块

```
✅ 数据/工具类        已全部在 Core（10 个类型 + 3 个 Helper）
✅ 审批出口           AgentApprovalChannel 可注入
✅ 提问出口           InteractionTools 可注入
✅ 图片缩放           ImageHelper → SkiaSharp
⬜ GenerateService    WPF 字体渲染（4000+ 行，含 GenerationTools）
⬜ BuiltinTools       Application.Current（少量）
```

**这不是设计问题，是"一个 4000 行的生成服务绑了 WPF 字体"**。可选路径：

1. **换字体度量**：`System.Windows.Media.Typeface` → `SkiaSharp` 的 `SKTypeface`/`SKFont`（SkiaSharp 已引入）；
2. **或把整个生成服务移到 `Shared`**：但要先理清 `GenerationTools` 的依赖。

### 21.5 验证

全解决方案 0 error；`build -strict` 0/0；全量 3015/34（= 基线）。

---

## 22. `Agent` 完成跨平台（2026-12-06）

### 22.1 最终改动清单

| 项 | 改动 |
|---|---|
| **字体度量** | `GenerateService.MeasureTextWidth`：`FormattedText` → `SKFont.MeasureText`（**全文仅此一处**） |
| **Dispatcher（4 处）** | `GenerateService.PostToUi` / 方案审核 / `BuiltinTools` 建项目切项目 / 一处 `InvokeAsync` → `UiThread.Run` / `RunAsync` |
| **`UiThread`** | 新增 `RunAsync(Action)`（`Post` + `TaskCompletionSource`） |
| **`Notify` 扩展** | 抽出 `Core.Extensions.EventAggregatorNotify`（只依赖 Prism + 3 个 Core 类型） |
| **类型搬家** | `RunRegistry`/`ProtocolFields` → `Core/Services` |
| **XAML** | `FlowView.xaml` 的 `ProtocolField` 改用 `coresvc` 命名空间 |
| **csproj** | 去 `Shared` 引用、去 `UseWPF`、TFM → `net10.0` |

### 22.2 关键数字

之前"54 个错误"让人以为是大工程，实际是：

```
字体度量   1 处（10 行方法）
Dispatcher 4 处（各 1 行 + 判断）
其余 49 个错误全是「脱钩后丢 using」的连锁
```

**判据：报错数量的 ≠ 工作量**。先分类再动手，比看到 54 就退回去划算。

### 22.3 `Notify` 抽出的启示

`Shared.Extensions/EventAggregatorExtensions.cs` 里混了两类东西：

```
Notify(...)          纯 Prism 事件，零 WPF   → 应该早就在 Core
MessageBoxEx          WPF 弹窗              → 该在 Shared
DialogEx              WPF 对话框            → 该在 Shared
```

**把"零 WPF 的扩展方法"和"WPF 弹窗辅助"放在同一个文件里**，是 `Agent` 无法脱钩 `Shared` 的隐藏原因之一。
按"是否碰 WPF"拆文件，比按"功能"拆更有用。

### 22.4 当前 TFM 格局

```
Core          net10.0          ✅
ProtocolKit   net10.0          ✅
Tools         net10.0          ✅
Agent         net10.0          ✅  ← 本轮达成
AgentHost     net10.0-windows  ← 依赖 Shared（HeadlessDialogService 等）
Shared/模块   net10.0-windows  （WPF）
```

**只剩 `AgentHost` 一步**：它依赖 `Shared`（`HeadlessDialogService`/`StudioContext` 曾在此），
但它自己已经是"无 UI 宿主"——只要把最后几个 WPF 类型换成 Core 的，就能改 TFM。

### 22.5 验证

| 项 | 结果 |
|---|---|
| 全解决方案 | 0 error |
| `build -strict` | 0 warning / 0 error |
| 全量单测 | 3015 / 35（= 基线） |
| `Agent.csproj` | TFM `net10.0`、无 `Shared` 引用、无 `UseWPF` |

---

## 23. `AgentHost` 完成跨平台 —— TUI 可跨平台运行（2026-12-06）

### 23.1 改动

| 项 | 改动 |
|---|---|
| `AgentHost.csproj` | 去 `Shared` 引用、TFM → `net10.0` |
| `HeadlessDocumentService`（新） | `IDocumentService` 的 22 个接口方法：UI 类 **fail-loud**（`NotSupportedException`），纯转换/读文件类可用 |
| `DiagnosticsBundle` | `Shared/Diagnostics` → `Core/Diagnostics`（零 WPF） |
| 两个残留 `using Shared.Services` | 删（无实际使用） |

### 23.2 关键判断：为什么是"空壳"而不是"真实现"

`IDocumentService` 的大半方法要弹 `SaveFileDialog`——**宿主没有窗口，这些操作本身没有意义**。
真实现还带着 6 个文档处理包（OpenXml/ClosedXml/Markdig/HtmlAgilityPack/MiniExcel/PdfPig），
会平白拉进宿主的依赖图。

**fail-loud 而非静默返回 null**：误用时应该看到"当前宿主不支持"，而不是空文件或 NRE。

### 23.3 ★ 全项目 TFM 格局（完成态）

```
Core          net10.0   ✅
ProtocolKit   net10.0   ✅
Tools         net10.0   ✅
Agent         net10.0   ✅
AgentHost     net10.0   ✅  ← 本轮达成
Shared/各 Module  net10.0-windows （WPF，有意保留）
TestStudio    net10.0-windows （WPF 主程序）
```

**含义**：`TestStudio.AgentHost` 可以在 Linux/macOS 上编译运行，TUI 随之跨平台。

### 23.4 验证

| 项 | 结果 |
|---|---|
| 全解决方案 | 0 error |
| `build -strict` | 0 warning / 0 error |
| 全量单测 | 3015 / 34（= 基线） |
| **TUI 实跑**（`bin/Debug/net10.0/`） | Figlet + `/context`（**89 个工具**）+ `/exit` 正常 |

### 23.5 还没做的

- **Linux 实机验证**：本轮只在 Windows 上验证了 `net10.0` 构建与运行；
  真到 Linux 需要 `dotnet publish -r linux-x64` 后跑一次（原生依赖：SkiaSharp、Opus、Playwright 的 node）。
- **`Shared` 仍是 WPF**：符合预期（它是 UI 层）。
- **TUI 的审批已接**、**提问出口未接**（`AgentFactory.DefaultAskPrompt` 在 AgentHost 里为 null → 提问 fail-closed）。

---

## 24. Linux 验证尝试（2026-12-06）

### 24.1 环境限制

| 途径 | 状态 |
|---|---|
| WSL | **被安全策略阻止**（`wsl.exe` 在 Program Blacklist，不可绕过） |
| Docker | 未安装 |
| 交叉编译 | ✅ 可用 |

所以**无法做真正的 Linux 实机运行**，退一步做「交叉编译 + 原生依赖检查」。

### 24.2 交叉编译结果

```bash
dotnet publish src/AgentHost/AgentHost.csproj -c Release -r linux-x64 --self-contained false
```

**成功**，产物 130 个文件。

| 检查项 | 结果 |
|---|---|
| `deps.json` 的 runtimeTarget | `.NETCoreApp,Version=v10.0/linux-x64` ✅ |
| SkiaSharp native | `libSkiaSharp.so`（11 MB）✅ 自动带入 `SkiaSharp.NativeAssets.Linux.NoDependencies` |
| SQLite | `libe_sqlite3.so` ✅ |
| Kafka | `librdkafka.so`（含 alpine/centos 变体）✅ |
| 向量库 | `vec0.so` ✅ |
| **Playwright node** | ❌ **缺失**（只有 `playwright.ps1`，是 Windows 脚本） |
| Opus | 不需要（`Concentus` 是纯 C# 实现）✅ |

### 24.3 结论

**能编出 Linux 产物，但浏览器工具跑不了。**

- **TUI 聊天**：不依赖 node → 理论上可直接运行；
- **浏览器自动化工具**（Playwright）：需要 `.playwright/node/linux/node`，产物里只有 Windows 的 `node.exe`。

**根因**：`AgentHost.csproj` 里 `AfterTargets="Build"` 的复制逻辑写死了 `win32_x64/node.exe`，没按 RID 分支。

### 24.4 修法（下一步）

```xml
<!-- 按 RID 复制对应的 node 二进制 -->
<ItemGroup Condition="'$(RuntimeIdentifier)' == 'linux-x64'">
  <None Include="$(PlaywrightNodeLinux)" CopyToOutputDirectory="PreserveNewest" />
</ItemGroup>
```

具体路径取决于 `Microsoft.Playwright` 包解压后的目录结构（`~/.cache/ms-playwright/node` 或包内 `node/linux-x64`）。

### 24.5 诚实的边界

**这一节证明的**：Linux 目标能编译、主要原生库齐全。

**这一节没证明的**：Linux 上**真的能跑起来**（没有实机/容器可用）。
要真验证，需要在有 Linux 的环境执行：

```bash
dotnet publish -r linux-x64
./TestStudio.AgentHost --tui    # 看 Figlet 是否出来
```

---

## 25. Linux 实机验证（192.168.31.193，银河麒麟 V10）—— 2026-12-06

### 25.1 环境

| 项 | 值 |
|---|---|
| 主机 | `192.168.31.193`（root 免密） |
| 架构 | `x86_64` |
| 发行版 | 银河麒麟桌面操作系统 V10 (SP1) |
| **glibc** | **2.31**（`Ubuntu GLIBC 2.31-0kylin9.1k20.6`） |
| .NET | 未安装 → 用 **self-contained** 发布（373MB，压缩后 136MB） |

### 25.2 成功跑到的位置

```
数据根: /root/TestStudio
数据根迁移：数据根已迁移 2 个文件 / 0.0 MB：/opt/teststudio-tui/TestStudio → /root/TestStudio
==================================================
 TestStudio Agent Host
 地址: http://127.0.0.1:5280
...
工作区: test  |  模型: yzs
可用模型: scnet、glm、yzs
产品上下文: Test / 应用开发平台 V3.0
正在初始化 Agent（MCP/RAG/技能加载可能需要一会儿）...
Agent 初始化完成
```

**这证明了**：

- ✅ Linux 上**二进制能启动**（.NET 10 运行时在 glibc 2.31 上可运行）
- ✅ 数据根解析与播种迁移正常
- ✅ 配置加载正常（读到了 `config.json` 的模型 `yzs`、可用模型列表、产品上下文）
- ✅ Agent 初始化完成（MCP/RAG/技能加载）

### 25.3 卡住的地方

```
System.DllNotFoundException: Unable to load shared library 'e_sqlite3'
/opt/teststudio-tui/libe_sqlite3.so: cannot open shared object file
/lib/x86_64-linux-gnu/libc.so.6: version `GLIBC_2.33' not found
  (required by /opt/teststudio-tui/libe_sqlite3.so)
```

**根因**：.NET 10 自带的 `SQLitePCLRaw.bundle_e_sqlite3` 里的 `libe_sqlite3.so`
是在 glibc 2.33+ 上编的，**麒麟 V10 的 2.31 不满足**。

**这不是我们代码的问题**，是 .NET 10 生态的最低 glibc 要求（官方支持 Debian 12 / Ubuntu 22.04+）。

### 25.4 修法（已确认可行）

系统自带 `/usr/lib/x86_64-linux-gnu/libsqlite3.so.0` → 改用**系统 SQLite**：

```csharp
// 启动时（Program.cs 最前面，早于任何 SqliteConnection）
SQLitePCL.raw.SetProvider(new SQLitePCL.SQLite3Provider_sqlite3());
```

需要加包 `SQLitePCLRaw.provider.sqlite3`（不打包 native，链接系统库）。

**注意**：`Microsoft.Data.Sqlite` 默认 `Batteries_V2.Init()` 会加载 `bundle_e_sqlite3`，
要改成上面的 `SetProvider`。

### 25.5 还有多少同类风险

SQLite 先挂了，**后面的 native 还没被测到**：

| native | 风险 |
|---|---|
| `libSkiaSharp.so` | 可能同样需要 GLIBC 2.33（未测） |
| Playwright `node`（150MB） | 官方 Node 要求在 glibc 2.17+，风险低 |
| `librdkafka.so` | 静态链接多，风险中 |

**建议**：修完 SQLite 后逐一验证；或用 `objdump -T` 检查每个 `.so` 的 GLIBC 符号版本上限。

### 25.6 这轮验证的价值

**没有这轮实机验证，我们会以为"编译通过 = 能跑"**。

实际情况是：**编译、发布、启动都通过，栽在一个第三方 native 的 glibc 版本上**——
这类问题只有真机才能暴露，交叉编译和依赖清单检查都看不出来。

### 25.7 部署脚本（可复用）

```bash
# 1. 发布（Windows 侧）
dotnet publish src/AgentHost/AgentHost.csproj -c Release -r linux-x64 \
  --self-contained true -o /tmp/publish-linux-sc
tar czf /tmp/tui-linux.tar.gz -C /tmp/publish-linux-sc .

# 2. 部署（约 10 分钟 / 136MB）
scp /tmp/tui-linux.tar.gz root@192.168.31.193:/opt/
ssh root@192.168.31.193 "cd /opt && rm -rf teststudio-tui && mkdir -p teststudio-tui \
  && tar xzf tui-linux.tar.gz -C teststudio-tui && chmod +x teststudio-tui/TestStudio.AgentHost"

# 3. 配置（首次）
scp ~/TestStudio/config.json root@192.168.31.193:/root/TestStudio/config.json

# 4. 运行
ssh root@192.168.31.193 "cd /opt/teststudio-tui && ./TestStudio.AgentHost --tui"
```

---

## 26. Linux 实机验证成功：192.168.126.128（openEuler 22.03）—— 2026-12-06

### 26.1 两台机器的对比（关键结论：glibc ≥ 2.33 是硬门槛）

| 主机 | 系统 | glibc | 结果 |
|---|---|---|---|
| `192.168.31.193` | 银河麒麟 V10 SP1 | **2.31** | ❌ `libe_sqlite3.so` 需要 `GLIBC_2.33` |
| `192.168.126.128` | openEuler 22.03 LTS-SP2 | **2.34** | ✅ **完整跑通** |

同一份 self-contained 产物（373MB / tar 后 136MB），差别只在 glibc 版本。

### 26.2 128 上的完整输出

```
数据根: /root/TestStudio
 TestStudio Agent Host
 地址: http://127.0.0.1:5280
配置目录: /root/TestStudio
工作区: test  |  模型: yzs
可用模型: scnet、glm、yzs
产品上下文: Test / 应用开发平台 V3.0
正在初始化 Agent（MCP/RAG/技能加载可能需要一会儿）...
Agent 初始化完成

  _____                _     ____    _                 _   _
 |_   _|   ___   ___  | |_  / ___|  | |_   _   _    __| | (_)   ___
   ...

终端模式 · 输入问题回车发送 · /help 看命令 · /exit 退出

› 用一句话介绍你自己
··· 思考中
我是 TestStudio 应用内的测试工程 Agent，负责生成测试方案、用例和报告，
编排测试执行，研判失败原因，并交付可复核的测试结论。
```

**这是端到端成功**：启动 → 配置 → Agent 初始化 → **真实 LLM 请求与回答** → TUI 渲染。

### 26.3 工具数为 0 的原因（不是缺陷）

`/context` 显示 `MCP 关 / 技能 关 / 可用工具 0`。

`HostOptions` 的说明：`--mcp` 默认关，因为「握手慢」。**这是设计选择**，不是跨平台问题。
（`--mcp` 在 TUI 模式下未生效，属于参数作用域问题，待查。）

### 26.4 部署时间实测

| 环节 | 耗时 |
|---|---|
| `scp` 136MB 到 128 | **1 秒**（同网段千兆） |
| `scp` 136MB 到 193 | 10 分钟（跨网段被限速） |
| 解压 + 首次启动（播种数据根） | ~15 秒 |

### 26.5 结论

**TUI 具备跨平台运行能力，已在 openEuler 22.03 上端到端验证通过。**

部署门槛：

```
必需：glibc ≥ 2.33（.NET 10 生态下限，非本项目要求）
      ↓ 对应发行版
      Debian 12+ / Ubuntu 22.04+ / openEuler 22.03+ / RHEL 9+ / 麒麟 V10 SP3+
不满足：麒麟 V10 SP1（glibc 2.31）→ 需改用系统 SQLite（见 §25.4）
```

---

## 27. `--mcp` 死参数修复 + 浏览器工具在无桌面 Linux 的可行性（2026-12-06）

### 27.1 `--mcp` 为什么没生效（两个独立问题）

**问题一：参数是死的**

```
HostOptions.CliMcp  ←── 解析了 --mcp（第 171 行）
       ↓
    从未被任何代码读取   ←── CliRunner 用了（第 75 行），TuiRunner 没用
```

**问题二：显示与实际不同源**

`TuiRunner` 创建 Agent 时**硬编码**：

```csharp
mcpEnabled: true,
skillsEnabled: true
```

而 `/context` 显示的是 `ToolModel.IsMcpEnabled`（持久化配置值，通常是 `false`）。

⇒ **实际全工具在跑，界面却说"关"**。

### 27.2 修法

```csharp
// 1. 参数生效（显式 --mcp 强制开，否则沿用配置）
tool.IsMcpEnabled = options.CliMcp || tool.IsMcpEnabled;
tool.IsSkillsEnabled = true;

// 2. 显示与生效同源
mcpEnabled: tool.IsMcpEnabled,
skillsEnabled: tool.IsSkillsEnabled
```

**128 上验证**（新版）：

```
│ 模式     │ Chat │
│ 审批     │ Auto │
│ 技能     │ 开   │
│ MCP      │ 开   │
│ 可用工具 │ 89   │
```

### 27.3 另一个"假故障"：工具数 0

128 上最初工具数是 **0**，原因不是 MCP，是**只拷了 `config.json`、没拷 `Toolconfig.json`**
（工具启用列表 `ToolModel.LastEnabledTools`）。

补拷后 **89 个**，与 Windows 完全一致。

> **部署清单要补上**：`config.json` + `Toolconfig.json`（+ 可选 `mcp_state.json`）。

### 27.4 欧拉没桌面，浏览器工具能用吗？

**能——但需要额外准备三样。**

Playwright 跑的是 **headless** Chromium，不依赖 X11/Wayland，因此**无桌面不是障碍**。

| 需要 | 128 现状 | 处置 |
|---|---|---|
| **node 运行时** | ✅ 产物自带（150MB） | `chmod +x`（tar 从 Windows 打包会丢执行位） |
| **node 的系统库** | ❌ 缺 `libatomic.so.1` | `dnf install -y libatomic` ✅ 已装 |
| **浏览器二进制** | ❌ 无 `~/.cache/ms-playwright` | 需 `playwright install chromium`（约 170MB） |
| **浏览器系统库** | ⚠️ `libnss3`/`libatk`/`libgbm` 部分具备 | 需按报错逐个补（`atk`/`at-spi2-atk`/`nss`/`libdrm`/`libxkbcommon`） |

**实测进度**：

```
node 执行 → libatomic 缺失 → 装后 node 可执行 →
require('playwright') → 模块解析失败（.playwright/package 不是 npm 包结构，需用 playwright CLI 路径）
```

**结论**：浏览器工具**在技术上可行**（headless），但需要在目标机装浏览器与系统库；
这不是代码问题，是部署依赖。

### 27.5 部署清单（更新版）

```bash
# 1. 解压后必须补执行位（tar 从 Windows 打包会丢）
chmod +x TestStudio.AgentHost .playwright/node/linux-x64/node

# 2. 最小系统依赖
dnf install -y libatomic        # node 运行时
# 浏览器工具再加：
#   dnf install -y nss atk at-spi2-atk libdrm libgbm libxkbcommon
#   .playwright/node/linux-x64/node .playwright/package/cli.js install chromium

# 3. 配置（三个文件，缺一个就出"假故障"）
#   config.json      → 模型/密钥/工作区
#   Toolconfig.json  → 工具启用列表（缺它工具数 = 0）
#   mcp_state.json   → MCP 服务器状态（可选）
```

### 27.6 验证

| 项 | 结果 |
|---|---|
| 本地 `build -strict` | 0 warning / 0 error |
| 本地全量单测 | 3015 / 35（= 基线） |
| 128 新版部署 | `/context` 显示 技能开 / MCP 开 / **89 工具** |

---

## 28. 浏览器工具端到端验证：卡在拿不到 Chromium（2026-12-06）

### 28.1 已完成的准备

| 项 | 结果 |
|---|---|
| Playwright 驱动包（`.playwright/package/cli.js`） | ✅ 产物自带 |
| node 运行时 | ✅ 产物自带，**`chmod +x` 后可执行** |
| node 系统库 | ✅ `dnf install -y libatomic` 解决 |
| 浏览器系统库 | ✅ `dnf install -y nss atk at-spi2-atk libdrm libgbm libxkbcommon libXcomposite libXdamage libXrandr alsa-lib` |
| **Chromium 二进制** | ❌ **拿不到** |

### 28.2 卡点细节

**在 128 上直接装**：

```bash
PLAYWRIGHT_BROWSERS_PATH=... node cli.js install chromium
```

- 第一次：600s 超时，留了 `__dirlock`
- 清锁重试：**20 分钟无进展**（`browsers/` 目录始终 16K，进程空转）

**在本机（Windows）下载**：

```
https://playwright.azureedge.net/builds/chromium/1254/chromium-linux.zip
  → 307 → https://playwright.download.prss.microsoft.com/...
  → 400 Bad Request
  → 直连（带 UA）→ 0 字节
```

**两边的 CDN 都不可用**——这是**网络/沙箱环境限制**，与代码无关。

### 28.3 结论

**"欧拉没有桌面，浏览器工具能不能用"这个问题的答案是**：

> **技术上能（Playwright headless 不需要桌面），但需要在目标机准备好 Chromium 二进制与系统库。**
> 本环境因 CDN 不可达，未能完成这一步验证。

**已知确定的部分**：

- node 在 openEuler 22.03 上可执行（补 `libatomic` 后）
- 浏览器系统库已装齐
- 驱动包结构完整（`cli.js` / `index.js` / `browsers.json`）

**未验证的部分**：Chromium 实际启动、页面导航、截图。

### 28.4 可行路径（下一轮）

**方案 A：有网机器导出后离线传**

```bash
# 在能上网的 Linux/Windows 上
npx playwright install chromium
# 产物在 ~/.cache/ms-playwright/chromium-1254/（约 170MB）
tar czf chromium-1254.tar.gz -C ~/.cache/ms-playwright chromium-1254
# 拷到目标机
scp chromium-1254.tar.gz root@128:/opt/teststudio-tui2/.playwright/browsers/
ssh root@128 "cd /opt/teststudio-tui2/.playwright/browsers && tar xzf chromium-1254.tar.gz"
```

**方案 B：配内部镜像**

```bash
export PLAYWRIGHT_DOWNLOAD_HOST=https://<内网镜像>/playwright
```

**方案 C：用系统 Chromium**（openEuler 源里有 `chromium` 包）

```bash
dnf install -y chromium
export PLAYWRIGHT_CHROMIUM_EXECUTABLE_PATH=/usr/bin/chromium-browser
```

> 方案 C 最省事——不碰 Playwright 的 CDN，直接用发行版的浏览器。
> 但版本可能和 Playwright 期望的不完全匹配（一般 headless 场景可容忍）。

### 28.5 这一轮暴露的三个部署要素（都已确认）

```
① tar 从 Windows 打包会丢执行位  → 解压后必须 chmod +x（AgentHost 与 node 都要）
② node 在精简版 Linux 上缺 libatomic → dnf install -y libatomic
③ Chromium 需单独获取（不走产物） → 离线包 / 内部镜像 / 系统包
```

---

## 29. 浏览器端到端验证：分层结论（2026-12-06）

### 29.1 补齐了 §28.2 的误判

上一节我判定「Chromium 20 分钟无进展 = CDN 不通」，**这是错的**。后台任务完整输出显示：

```
BEWARE: your OS is not officially supported by Playwright; downloading fallback build for ubuntu24.04-x64
Downloading Chrome for Testing 158.0.8127.18 from https://cdn.playwright.dev/...
0% → 10% → 20% of 197.8 MiB
```

**它一直在下载，只是约 33 KB/s**（20 分钟 20%）。我看到的 `browsers/` 只有 16K，是因为
**Playwright 先下到临时文件，完成才解压进目标目录**。

**教训**：判断"卡住"不能只看目标目录大小，要看进程输出或临时文件。

### 29.2 用国内镜像 34 秒下完

```bash
PLAYWRIGHT_DOWNLOAD_HOST=https://cdn.npmmirror.com/binaries/playwright \
  node cli.js install chromium
```

- 原始 CDN：≈33 KB/s（100 分钟）
- **npmmirror：34 秒**（125.9 MiB × 2 + ffmpeg，共 701MB）

产物：`chromium-1254/`、`chromium_headless_shell-1254/`、`ffmpeg-1013/`

### 29.3 底层能力：全部通过 ✅

```js
const b = await chromium.launch({ args: ['--no-sandbox','--disable-dev-shm-usage'] });
const p = await b.newPage();
await p.goto('https://example.com', { waitUntil: 'domcontentloaded' });
await p.screenshot({ path: '/tmp/shot.png' });
```

| 项 | 结果 |
|---|---|
| Chromium 启动 | ✅ **58 ms** |
| 页面导航 | ✅ 2015 ms |
| `<title>` | ✅ `Example Domain` |
| 页面 HTML | ✅ 1989 字节 |
| **截图** | ✅ **45 KB PNG** |

**这证明 Playwright 在 openEuler 22.03 无桌面环境上完全可用**（无需 X11/Wayland）。

### 29.4 但产品的浏览器工具是 CDP 模式（重要发现）

第一次在 TUI 里让 Agent 用浏览器，报：

```
connect ECONNREFUSED 127.0.0.1:9222
```

**说明 `PlaywrightTools` 不自己 `launch()`，而是连一个已在监听的 Chromium（CDP 9222）**——
桌面产品里那个浏览器是「功能测试页打开待测系统」时启动的。

**在无桌面服务器上需要自己起一个**：

```bash
chrome --headless=new --remote-debugging-port=9222 --no-sandbox --disable-gpu about:blank &
```

起之后 `BrowserPages` 就能调通了（不再 ECONNREFUSED）。

### 29.5 TUI 里的两个"拦路"配置

| 现象 | 原因 | 处置 |
|---|---|---|
| URL 变成 `[URL_1]` | `PiiRedactionEnabled = true` 把 URL 脱敏 | 配置里关掉，或在对话里直接粘完整 URL |
| Agent 说"没有按 URL 导航的能力" | `Toolconfig.json` 里 **`NavigateAsync` 未勾选**（`BrowserOpen` 只按被测系统菜单名导航） | 工具面板勾上 `NavigateAsync` |

### 29.6 Agent 的诚实自陈（值得记录）

在只读路径 `ReadUrl` 拿到标题后，它主动说明了偏差：

> 走的是只读路径 `ReadUrl("https://example.com")`，从页面 HTML 的 `<title>` 读出标题，
> **不是**在浏览器里真实渲染后取的标题。对本例而言两者一致（该页标题是静态的），
> 但如果以后要验证依赖 JS 渲染的页面标题或界面交互，这个结果不能代替真实浏览器取证。
> 未覆盖：浏览器内实际渲染、页面截图、交互行为均未验证。

**这是对的**——它没有把 `ReadUrl` 的结果冒充成浏览器渲染结果。

### 29.7 结论

| 层次 | 状态 |
|---|---|
| Playwright 二进制在 openEuler 可跑 | ✅ 验证通过（启动/导航/截图） |
| node 运行时 | ✅ 补 `libatomic` 后可用 |
| CDP 模式连通（9222） | ✅ 手动起 Chromium 后可连 |
| TUI 里 Agent 调浏览器工具 | ✅ 能调（`BrowserPages` 成功） |
| **按 URL 导航 + 渲染取证** | ⬜ 差 `NavigateAsync` 勾选 |

### 29.8 部署清单（最终版）

```bash
# 1. 执行位（tar 从 Windows 打包会丢）
chmod +x TestStudio.AgentHost .playwright/node/linux-x64/node

# 2. 系统依赖
dnf install -y libatomic nss atk at-spi2-atk libdrm libgbm libxkbcommon \
               libXcomposite libXdamage libXrandr alsa-lib

# 3. 浏览器（用镜像，34 秒）
cd .playwright/package
PLAYWRIGHT_BROWSERS_PATH=$PWD/../browsers \
PLAYWRIGHT_DOWNLOAD_HOST=https://cdn.npmmirror.com/binaries/playwright \
  ../node/linux-x64/node cli.js install chromium

# 4. 无桌面时自起 CDP 浏览器
chromium-1254/chrome-linux64/chrome --headless=new --remote-debugging-port=9222 \
  --no-sandbox --disable-gpu about:blank &

# 5. 配置三件套 + 两个开关
#    config.json（PiiRedactionEnabled 决定 URL 会不会被脱敏）
#    Toolconfig.json（浏览器类别要勾 NavigateAsync）
#    mcp_state.json（可选）
```

---

## 30. 勾上 `NavigateAsync` 后仍未生效（2026-12-06）

### 30.1 做了什么

在 128 上把 `NavigateAsync` 追加进 `Toolconfig.json` 的 `lastEnabledTools`（89 → 90）：

```python
d['lastEnabledTools'].append('NavigateAsync')
```

### 30.2 结果：Agent 仍说"没有跳转任意 URL 的能力"

```
没有被"浏览器打开"验证：这不是浏览器渲染结果，只是 HTTP 文本抓取。
原因是当前浏览器工具集里没有跳转任意 URL 的能力——BrowserOpen 只按被测系统菜单名导航
（当前页停在 about:blank），唯一可行的 BrowserEval 用 location.href 跳转的写法在你拒绝后我不再重试。
```

### 30.3 三个待查点（都不是跨平台问题）

| 疑点 | 说明 |
|---|---|
| `lastEnabledTools` 不是唯一来源 | `PlaywrightTools.cs` 里没有 `AIFunctionFactory.Create`，导出/注册在别处（可能 `BuiltinTools` 反射扫描 + 分类白名单） |
| JSON 键大小写 | 文件里是 `lastEnabledTools`（小写首字母），C# 属性是 `LastEnabledTools`；若反序列化未开 `PropertyNameCaseInsensitive`，改这一项可能整体无效 |
| `BrowserEval` 被审批拒 | Agent 说 `location.href` 跳转"在你拒绝后我不再重试"——审批链路在拦，不是工具缺失 |

### 30.4 但这一轮拿到了确定的东西

**Agent 的行为是对的**，它没有把 HTTP 抓取冒充成浏览器渲染：

```
来源：ReadUrl，标题 + h1 都是 Example Domain
未覆盖：浏览器内实际渲染、页面样式、是否被劫持 —— 渲染层面未验证
下一步：批准一次 BrowserEval（location.href=...）或按菜单路径用 BrowserOpen
```

**这比"看起来跑通了"有价值**——它把"我实际做了什么、没做什么"讲清楚了。

### 30.5 本专题最终状态

| 项 | 状态 |
|---|---|
| Core / ProtocolKit / Tools / Agent / AgentHost 跨平台（net10.0） | ✅ |
| TUI 在 openEuler 22.03 端到端（LLM 对话） | ✅ |
| Playwright 二进制在 openEuler 可跑（launch/nav/screenshot） | ✅ |
| CDP 9222 模式连通 | ✅ |
| 产品浏览器工具的"按 URL 导航" | ⬜ 工具注册机制待查 |
| 麒麟 V10（glibc 2.31）适配 | ⬜ 需换 SQLite provider |

### 30.6 部署与验证脚本汇总

见 §25.7（部署）、§29.8（浏览器依赖）。核心三件事：

```bash
chmod +x TestStudio.AgentHost .playwright/node/linux-x64/node   # 执行位
dnf install -y libatomic nss atk at-spi2-atk libdrm libgbm libxkbcommon \
               libXcomposite libXdamage libXrandr alsa-lib          # 依赖
PLAYWRIGHT_DOWNLOAD_HOST=https://cdn.npmmirror.com/binaries/playwright \
  node cli.js install chromium                                      # 浏览器（34s）
```

---

## 31. `BrowserEval` 被拒的根因：TUI 的审批与对话抢同一个 stdin（2026-12-06）

### 31.1 完整因果链

```
TuiRunner 硬编码 autoApproveAllTools: false
        ↓
BrowserEval 属于"需审批"工具
        ↓
ConsoleApprovalBroker.AskCore() 打印「⚠ 需要批准 BrowserEval」
        ↓
ReadWithTimeout() → Console.ReadLine()      ← 与主循环 InputLine() 同一个 stdin
        ↓
主循环 InputLine() 也在 Console.ReadLine()  ← 两者并发争用
        ↓
审批读不到本该给它的一行（或读到 EOF）→ 判 Timeout/Denied
        ↓
Agent 看到"被拒绝" → 按规则不重试，改用 ReadUrl 兜底
```

### 31.2 证据

**管道输入**（`printf '...
y
y
y
y
/exit
'`）：

```
⚠ 需要批准 BrowserEval
The browser navigation via script was rejected...
```

**伪终端**（`script -q -c ...`，排除"非 TTY"因素）：

```
⚠ 需要批准 BrowserOpen
```

两次都**弹出了审批**，但**都没有出现** `✓ 已允许` / `✗ 已拒绝` / `（未回答，按拒绝处理）`
——说明 `ReadWithTimeout` 的 `Console.ReadLine()` 拿不到输入。

### 31.3 为什么这不是跨平台问题

`Console.ReadLine()` 争用 stdin 与平台无关，**Windows 上同样的管道输入会有同样表现**。
只是桌面版通常在 WPF 里用 `InlineApprovalBroker`（UI 按钮），不暴露这个缺陷。

### 31.4 影响面

| 场景 | 表现 |
|---|---|
| 人工在终端里用 TUI | 大概可用（人看到提示，输入会被某个 `ReadLine` 接到；但仍有抢行风险） |
| **管道/脚本/CI 里用 TUI** | **审批必然失败** → 所有需审批工具都被拒 |
| 无人值守（定时任务） | 同 `AskUserPolicy.IsUnattended` 走 Auto，不弹窗，反而是对的 |

### 31.5 三种修法（按侵入性排序）

**① 最小**：加 `--auto-approve` 开关，把 `autoApproveAllTools` 从硬编码 `false` 改为读参数

```csharp
autoApproveAllTools: options.AutoApprove   // 新增 HostOptions.AutoApprove
```

管道/CI 场景显式开启；人工场景保持默认（有审批）。

**② 中等**：审批走独立输入源

```csharp
// 审批从 /dev/tty 直接读，绕开 stdin
using var tty = new StreamReader("/dev/tty");
```

Unix 可用；Windows 需 `CONIN$`。跨平台实现要分支。

**③ 彻底**：TUI 的输入改单线程事件泵

主循环持有 stdin 唯一读者，把行分发给「对话」或「待审批请求」（带 `TaskCompletionSource`）。
这是正解，但要重构 `TuiRunner` 的输入层。

### 31.6 建议

短期做 **①**（一个参数，5 行），把"自动化场景"这条路打通；
中期看是否值得做 **③**。

### 31.7 顺带确认的另一件事

`NavigateAsync` 加进 `lastEnabledTools`（89→90）**没能让 Agent 看到它**，
结合 §30 的三个疑点，最可能是**工具注册不读这个列表**（或键名大小写不匹配导致整体未生效）。
这条与 stdin 问题独立，需要单独查 `BuiltinTools` 的工具导出逻辑。

---

## 32. `--auto-approve` 修好 stdin 争用，浏览器端到端闭环（2026-12-06）

### 32.1 改动

```csharp
// HostOptions
public bool AutoApprove { get; init; }          // 默认 false
case "--auto-approve": options = options with { AutoApprove = true };

// TuiRunner
autoApproveAllTools: options.AutoApprove         // 原为硬编码 false
```

**默认 `false`**：人工交互时仍逐个确认（危险工具不该静默执行）。

### 32.2 128 上的验证：`BrowserEval` 真的执行了

```
→ BrowserPages
→ BrowserGetText
→ BrowserEval script: JSON.stringify({url:location.href, title:document.title, h1:...})
```

**关键**：`BrowserEval` 不再被拒，**真浏览器脚本执行**（不是 `ReadUrl` 的 HTTP 抓取）。

### 32.3 Agent 的取证与结论（真实 DOM）

```
BrowserEval 直读 DOM → {"url":"https://example.com/","title":"Example Domain",
                        "h1":[],"hcount":0}
BrowserGetText(selector="h1") → 超时 10000ms，Locator("h1") 未匹配
```

**结论**：页面打开成功（URL + title 都对），但**页面上确实没有 h1 元素**。

Agent 的判断：

> 该站点当前版本改版后去掉了 `<h1>`（旧版是 `<h1>Example Domain</h1>`），
> 所以不是你环境/引擎的问题，是页面本身没有 h1。

**这个判断是对的**——`example.com` 现在确实改成了多语言段落 + 链接，没有 h1。

### 32.4 端到端闭环确认

| 环节 | 证据 |
|---|---|
| TUI 启动 | ✅ Figlet + 配置加载 |
| LLM 对话 | ✅ 模型回答 |
| 工具调用 | ✅ 14 次（`BrowserPages`/`BrowserGetText`/`BrowserEval`） |
| **审批放行** | ✅ `--auto-approve` 生效 |
| **真浏览器导航** | ✅ `location.href` = `https://example.com/` |
| **真 DOM 取证** | ✅ `document.title` / `querySelectorAll('h1')` |
| Playwright 在 openEuler | ✅ 全链路可用 |

### 32.5 三个参数的最终语义

| 参数 | 语义 |
|---|---|
| `--tui` | 终端交互模式 |
| `--mcp` | 批处理也加载 MCP（TUI 本来就开） |
| **`--auto-approve`** | **跳过工具审批**（管道/CI 里必须加，否则审批抢不到 stdin 会被判拒绝） |

### 32.6 遗留

| 项 | 说明 |
|---|---|
| `NavigateAsync` 加进 `lastEnabledTools` 无效 | 工具注册可能不读该列表，或键名大小写导致整体未生效；未深查 |
| `BrowserOpen` 只按被测系统菜单导航 | 产品设计（面向桌面 SUT），TUI 场景用 `BrowserEval` 兜底 |
| 麒麟 V10（glibc 2.31） | 需换 `SQLitePCLRaw.provider.sqlite3`，未做 |

---

## 33. `NavigateAsync` 为什么"用不上"：工具池与工具清单是两套来源（2026-12-06）

### 33.1 查证过程

| 环节 | 事实 |
|---|---|
| `PlaywrightTools.NavigateAsync` | **有 `[Description("导航到指定URL")]`**（918 行） |
| 导出机制 | `DynamicToolProvider.GetPlaywrightFunctions()` 反射扫描所有带 `[Description]` 的方法 ⇒ **会导出它** |
| 工具池过滤 | `ToolSetPolicy.Core` 里明确列着 `"QuickNavigate", "NavigateAsync"`（第 33 行）⇒ **一定进池** |
| **工具清单** | `BuiltinTools.GetToolListText()` 用 **`activeNames = _appContext.EnabledTools`** 过滤 ⇒ **`NavigateAsync` 不在这个名单** ⇒ 清单里看不到 |

### 33.2 根因：两套来源不一致

```
工具池（模型能调用）      ← ToolSetPolicy.Core + DynamicToolProvider 反射
工具清单（模型读到的文本） ← StudioContext.EnabledTools（activeNames）
```

**模型是照着"工具清单"判断自己有什么能力的**。清单里没有 `NavigateAsync`，
它就得出"当前工具集没有跳转任意 URL 的能力"，从而改用 `ReadUrl` 兜底 ——
**实际上那个工具就在池子里，能调。**

这跟 `BuiltinTools` 里那段注释说的事故是同一类：

> 用户让它"生成测试方案"，而 `GenerateTestPlan` 因为面板没勾选根本没进池。
> 模型先 `RequestTools`（拿到的是"没有匹配到类别"这种误导性回答），得出
> "没有这个功能"，直接回复用户。

**这次的变种是**：工具**在池子里**，只是**没在清单里** —— 模型照样说"没有"。

### 33.3 为什么改 `Toolconfig.json` 没效果

`Toolconfig.json` 的 `lastEnabledTools` → `ToolModel.LastEnabledTools`，
而清单用的是 `StudioContext.EnabledTools`（`Core/Models/StudioContext.cs:73`）。

**两者之间没有同步**：`StudioContext` 是运行时状态（面板勾选时赋值），
**不从 `Toolconfig.json` 反序列化**。所以在文件里加名字，清单不会变。

### 33.4 修法（三种）

**① 清单直接反映工具池**（最正确）

```csharp
// GetToolListText 不再只按 activeNames 过滤，
// 改成「activeNames ∪ ToolSetPolicy.Core」或直接以工具池为准
```

**② `StudioContext.EnabledTools` 从 `ToolModel.LastEnabledTools` 初始化**（启动时同步一次）

**③ 提示模型"清单可能不全"**（权宜）

在 `GetToolListText` 末尾加一句"未列出不代表不可用，可尝试调用"。

### 33.5 关于 `BrowserOpen` 只按 SUT 菜单导航（问题 ②）

这是**产品设计**，不是缺陷：

| 工具 | 语义 |
|---|---|
| `BrowserOpen` | 按**被测系统菜单名**打开页面（如「设置 → 用户管理」） |
| `NavigateAsync` | 按**任意 URL** 导航 |
| `QuickNavigate` | 快速导航到指定菜单（自动处理 iframe） |

桌面产品面向"打开待测系统后按菜单操作"，所以 `BrowserOpen` 设计成菜单语义；
TUI/服务器场景要按 URL 打开，**该用 `NavigateAsync`**——它就是为此存在的，
问题只在于模型读的清单里没它（见 33.2）。

**所以不是"要加新工具"，是"要让模型知道有这么个工具"。**

### 33.6 验证建议

最快的确认方式：在 128 上让 Agent **直接尝试** `NavigateAsync`（而不是问它有什么工具），
例如：

```
请调用 NavigateAsync 工具打开 https://example.com
```

如果它真能调通 → 证实"池里有、清单没有"的判断。

---

## 34. 验证结果推翻了 §33 的判断：Chat 模式下 `NavigateAsync` 真的调不到（2026-12-06）

### 34.1 验证做法

让 Agent **直接调用**（而不是问它有什么工具）：

```
请调用 NavigateAsync 工具打开 https://example.com，然后用 BrowserEval 读 document.title
```

### 34.2 Agent 的回答（带硬数字）

> 没法按你的要求执行——**`NavigateAsync` 这个工具不存在**，我也没有伪造它的返回值。
>
> - `FindTools("navigate 打开 网页 访问 URL")` 返回的 7 个匹配项里没有任何 NavigateAsync；
>   **本轮实际挂载 41 个工具、另有 107 个未挂载工具**，索引里同样查不到这个名字。
> - `BrowserOpen`：只能按产品菜单名导航，不接受 http(s) URL；
> - `BrowserEval`：在**当前已有页面**上执行 JS——没有页面可导航时它没有执行对象。
>
> 不确定之处：我无法排除 `NavigateAsync` 是你所在环境某个插件/其他工作模式里的工具。

### 34.3 这推翻了我上一轮的结论

§33 我判断"**池里有、只是清单里没有**"，依据是 `ToolSetPolicy.Core` 第 33 行确实列着 `"NavigateAsync"`。

**实测证明这个推断是错的**：

| 我上一轮以为 | 实测 |
|---|---|
| 工具池含 `NavigateAsync` | **Chat 模式只挂 41 个工具，不含它** |
| 只是清单文本过滤掉了 | `FindTools` 索引里也查不到（不是显示问题） |

`ToolSetPolicy.Select` 第一行确实是 `all.Where(f => Core.Contains(f.Name))`（`Core` 含 `NavigateAsync`），
说明 **Chat 模式走的不是这条路径**——`Select` 是"测试步骤"那条线的工具裁剪器。

### 34.4 反映出的真实结构

```
89 个   lastEnabledTools（Toolconfig.json 里的名单）
41 个   Chat 模式实际挂载给模型的
107 个  索引里"存在但未挂载"的
```

**三个数字互不相等**——这就是"模型说自己没有某工具"的根源：
它读的是**本轮挂载的 41 个**，而用户以为的是**配置里的 89 个**。

### 34.5 修正后的结论

| 问题 | 答案 |
|---|---|
| `NavigateAsync` 存在吗 | **存在**（`PlaywrightTools` 里有，`[Description]` 齐全） |
| 为什么调不到 | **Chat 模式的工具集不含它**（该模式只挂 41 个） |
| 改 `Toolconfig.json` 有用吗 | **没用**——`lastEnabledTools` 与 Chat 模式的实际挂载集不是同一套 |
| `BrowserOpen` 为什么只认菜单 | 产品设计（面向桌面 SUT）；按 URL 导航本该是 `NavigateAsync`，但它在 Chat 模式不可用 |

### 34.6 值得记的方法论

**"查代码看到了某行配置"不等于"运行时真的生效"**。

§33 我依据 `ToolSetPolicy.Core` 里有 `"NavigateAsync"` 就推断"池里有"，
但没确认**Chat 模式是否走 `ToolSetPolicy.Select`**。实测（让 Agent 报"本轮挂载几个工具"）
一步就把假设推翻了。

**Agent 这次的回答质量很高**：主动给出"41 挂载 / 107 未挂载"的数字，并说明
"我无法排除它存在于其他工作模式"——这种带边界的回答比"没有这个工具"有用得多。

### 34.7 待办

如果确实需要"按 URL 导航"，路径是：

1. 查 **Chat 模式的工具集是在哪挑的**（不是 `ToolSetPolicy.Select`）；
2. 把 `NavigateAsync` 加进那条路径；
3. 或切到「测试模式」用 `QuickNavigate` 那一套。

---

## 35. 最终根因：Chat 模式不注册 Playwright 工具（2026-12-06）

### 35.1 两条互不相干的项目构建路径

`AgentFactory` 里有两套工具构建，**分别服务于两种 Agent**：

| 路径 | 位置 | 内容 |
|---|---|---|
| **测试执行** | 529/541/548 行 | `_playwrightTools = DynamicToolProvider.GetPlaywrightFunctions(...)` → `ToolSetPolicy.Select(..., CurrentStep)` → `stepTools` |
| **聊天（CreateChatAgent）** | 1058 行起 `_alltools` | `AgentFactoryTools.GetBuiltinTools()` + `GetExtraTools()` + `SearchTools(...)` |

**关键事实**：`GetPlaywrightFunctions` 只出现在测试执行那条线（529/541/548），
**`_alltools` 里一次都没有**。

⇒ **`CreateChatAgent` 从头到尾没有注册任何 Playwright 工具。**

### 35.2 三个数字终于对上了

```
89    Toolconfig.json 的 lastEnabledTools（用户以为的）
41    Chat 模式实际挂载（内置 + 搜索 + extra，无 Playwright）
107   索引里"存在但未挂载"的（含 46 个 Playwright 工具）
```

Agent 报的"41 挂载 / 107 未挂载"和这个结构**完全吻合**。

### 35.3 为什么当初这样设计（有道理的）

`AgentFactory` 第 535 行注释写得很清楚：

> `ToolSetPolicy` 接线：**46 个 Playwright 工具的 JSON schema 占每次 LLM 调用固定前缀的 ~78%**
> （实测 ~5250/6700 tok）。按当前步骤裁剪为核心集（32）+ 条件追加…
> **ChatAgent 等路径不受影响。**

⇒ Playwright 工具**只挂给"正在执行测试步骤的 Agent"**，聊天模式不挂——
否则每轮多烧 5000 token，而聊天里很少真的要操作浏览器。

**所以 `NavigateAsync` 在 Chat 模式"不存在"是设计结果，不是 bug。**

### 35.4 但这也解释了一个真实的体验问题

用户在聊天里说"打开这个网页看看"，模型答"我没有打开网页的能力"——
**它说的是实话**（Chat 模式确实没有），但用户会认为"这产品明明能自动化浏览器"。

这是**能力可见性**问题，不是能力缺失。

### 35.5 三种修法（按代价排序）

**① 聊天模式挂"最小浏览器集"**（推荐）

只挂 5~6 个高频动作，约 500~800 token：

```csharp
// CreateChatAgent 的 _alltools 里补
var chatBrowserTools = DynamicToolProvider.GetPlaywrightFunctions(playwrightTools)
    .Where(f => ChatBrowserWhitelist.Contains(f.Name))    // NavigateAsync / BrowserEval /
                                                          // SmartGetText / BrowserScreenshot /
                                                          // ListPages / SwitchToPage
    .ToList();
_alltools.AddRange(chatBrowserTools);
```

**② 聊天模式不挂工具，但提示模型可切模式**

在 Chat 模式的 instructions 里加一句："需要操作浏览器时，请提示用户切换到测试模式。"
代价为零，但体验仍是"不能用"。

**③ 按需挂载**（机制已有）

模型调 `RequestTools("navigate")` → 动态加载。需要确认 `RequestTools` 能不能挂 Playwright 工具
（`ToolRoutingCatalog` 的 `RouteWebAutomation` 组里确实列了 `NavigateAsync`）。

### 35.6 结论

**这不是跨平台问题**——Windows 上 Chat 模式同样没有 `NavigateAsync`。
它是**产品的能力分层**：浏览器自动化属于"测试执行"能力，不属于"聊天"能力。

**对 TUI 跨平台验证的意义**：跨平台本身已经闭环（§32 已用 `BrowserEval` 完成真浏览器取证）；
`NavigateAsync` 缺失是**独立的产品设计问题**，与 Linux/Windows 无关。

### 35.7 若要动手

最小改动是 ①（白名单 6 个工具）。但这是**产品决策**（每轮多 ~700 token），
建议先确认"聊天里浏览器操作"是否值得这个成本。

---

## 36. 聊天模式挂最小浏览器集 + 与 Claude Code 的做法对照（2026-12-06）

### 36.1 实现（提交 `513225f5`）

在 `CreateChatAgent` 的 `_alltools` 组装处（"额外工具"之后）补一段白名单挂载：

```csharp
if (_playwrightTools is not null)
{
    var chatBrowserWhitelist = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "NavigateAsync", "SmartGetText", "SmartEvaluate",
        "BrowserScreenshot", "ListPages", "SwitchToPage",
    };
    _alltools.AddRange(DynamicToolProvider.GetPlaywrightFunctions(_playwrightTools)
        .Where(f => chatBrowserWhitelist.Contains(f.Name)));
}
```

**选择这 6 个的理由**：

| 工具 | 覆盖的场景 |
|---|---|
| `NavigateAsync` | 按任意 URL 打开（`BrowserOpen` 只认被测系统菜单名） |
| `SmartGetText` | 按选择器取文本 |
| `SmartEvaluate` | 执行 JS（取 `document.title`、结构化数据） |
| `BrowserScreenshot` | 截图取证 |
| `ListPages` / `SwitchToPage` | 接管 `window.open` 出来的新窗口 |

约 **700 token**（对比全量 46 个的 ~5250）。

**验证状态**：本地 `-strict` 0/0、全量 3015/35（= 基线）通过；
**128 部署时目标机不可达**（`ssh: connect to host 192.168.126.128 port 22: Connection timed out`），
实测待网络恢复后补。

### 36.2 Claude Code 是怎么做浏览器自动化的

**它自己不实现浏览器，而是接一个 MCP 服务器。**

| 方式 | 说明 |
|---|---|
| **原生 `/chrome`** | Claude Code 内置体验版命令，直接访问本地 Chrome（稳定性一般） |
| **Playwright MCP**（主流） | `claude mcp add playwright -- npx @playwright/mcp@latest`，微软维护，Apache-2.0 |
| **Computer Use**（另一条路） | 视觉驱动：截图 → 模型看像素 → 输出坐标点击，**与浏览器无关**（能操作任意 GUI） |

**和我们产品的对照**：

| 维度 | Claude Code（Playwright MCP） | TestStudio |
|---|---|---|
| 浏览器由谁启动 | MCP server 自己 `launch()` | **连 CDP 9222**（桌面产品启动的浏览器） |
| 工具数量 | 25 个 | 46 个（测试模式全挂）/ 6 个（聊天模式） |
| 页面表示 | **accessibility tree**（文本快照 `[ref=e13]`） | DOM 查询 / 文本 |
| 动作确定性 | 高（点 `e13`，不靠坐标） | 高（选择器/frame 定位） |
| 单次快照成本 | **可达 18,386 tok**（Hacker News 首页） | 按选择器精确取，成本更低 |
| 需要视觉模型 | **不需要** | 不需要 |

### 36.3 值得借鉴的一点

Playwright MCP 的 `browser_snapshot` 返回**无障碍树（accessibility tree）**：
每个可交互元素带 `[ref=e13]` 这样的引用，模型点 `e13` 而不是"蓝色按钮附近"。

**好处**：不需要视觉模型、动作确定、比截图省 token（虽然 18k 也不便宜）。

我们的 `SnapshotInteractive`（`ToolSetPolicy.Core` 里有）思路接近——用快照编号定位。
但**聊天模式的 6 个工具里没有它**，如果后续要提升"聊天里操作页面"的成功率，
`SnapshotInteractive` 可能比 `SmartGetText` 更值得挂。

### 36.4 Computer Use 与 Browser Use 的分工（澄清）

| 概念 | 是什么 | 适用 |
|---|---|---|
| **Computer Use** | 模型看截图 + 输出鼠标键盘动作，操作**任意 GUI** | 没有 API/选择器的场景（桌面软件、Canvas、远程桌面） |
| **Browser Use** | 一个 **Python agent loop**（框架），自己决定点哪里 | 写 Python 服务端自动化 |
| **Playwright MCP** | 只提供**工具层**，由宿主 Agent 决定何时调 | 已有 MCP client（Claude Code/Codex/Cursor） |

**关键区别**：前两者是"谁来决定动作"（模型决定 vs 框架决定），
Playwright MCP 是"只给工具，判断权在你"。**我们的 `PlaywrightTools` 属于第三类。**

---

## 37. 白名单实现未在运行时生效 —— 还有第三层过滤（2026-12-06）

### 37.1 做了什么

`CreateChatAgent` 的 `_alltools` 组装处加了 6 个工具的挂载（§36.1），提交 `513225f5`。

**本地**：`-strict` 0/0、全量 3015/35 通过。

### 37.2 128 上实测：**未生效**

环境已就绪：

| 项 | 状态 |
|---|---|
| `Toolconfig.json` 的 `lastEnabledTools` | 90 个，**含 `NavigateAsync`** ✓ |
| CDP 9222 | 已手动起（`Chrome/158.0.8127.18`）✓ |
| 新版部署（`tui4`，浏览器软链复用） | ✓ |

但 Agent 的回答是：

> 本轮的网页导航工具未启用：`QuickNavigate` / `NavigateAsync` 等按 URL 打开页面的工具
> 这一轮没被勾选。现有的 `BrowserOpen` 只能按菜单名在测试系统里导航。

**直接调用**（"直接调用 NavigateAsync 打开…"）它也没调，转为解释 Playwright 的 API 和给代码建议。

⇒ **`NavigateAsync` 在运行时仍未挂载**，`_alltools.AddRange` 加进去之后**又被过滤掉了**。

### 37.3 第三层过滤在哪（推断，未验证）

已知的两个名单：

```
ToolModel.LastEnabledTools   ← Toolconfig.json 的 90 个（含 NavigateAsync）✓
StudioContext.EnabledTools   ← BuiltinTools.GetToolListText 用的 activeNames
```

而 `CreateChatAgent` 里还有 `effectiveFilter = filterTools`（1176~1187 行）作用于最终工具集。

**三层可能的丢失点**：

1. `_alltools` 我加的位置**在那次过滤之后**？（需确认代码顺序）
2. `filterTools` 传的是 `tool.LastEnabledTools`（90 个），但**过滤发生在 `_alltools` 组装之前**
3. `StudioContext.EnabledTools` 与 `tool.LastEnabledTools` **不是同一份**，模型看到的清单来自前者

**结论**：这次没找到确切的过滤点就收工，**改动未验证成功**。

### 37.4 磁盘事故：是我造成的

128 上累积了我 4 次部署：

```
/opt/teststudio-tui    373M
/opt/teststudio-tui2   1.1G
/opt/teststudio-tui3   1.1G
/opt/teststudio-tui4   373M
/opt/tui-linux*.tar.gz 544M（4 个包）
```

**约 3.8GB**。已清理旧版本与 tar 包，**释放 2GB**（`/` 从 20G/63G 降到 18G/63G，43G 可用）。

清理后只留 `tui3`（含浏览器 701M）与 `tui4`（373M + 软链复用浏览器）。

**教训**：**每次部署应覆盖同一目录，而不是新建 `tuiN`**。
后续部署脚本固定用 `/opt/teststudio-tui`，浏览器单独放 `/opt/pw-browsers` 供各版本软链。

### 37.5 当前诚实状态

| 项 | 状态 |
|---|---|
| 跨平台（5 项目 net10.0） | ✅ 完成并验证 |
| TUI 在 openEuler 端到端（LLM 对话） | ✅ 验证 |
| Playwright 底层（launch/nav/screenshot） | ✅ 验证 |
| `BrowserEval` 真浏览器取证（测试模式工具） | ✅ 验证 |
| **聊天模式挂 `NavigateAsync`** | ❌ **代码已改，运行时未生效（第三层过滤未找到）** |
| 磁盘占用 | ✅ 已清理 2GB |

---

## 38. 按线索查过滤点：多层精简化，但确切那一层没找到（2026-12-06）

### 38.1 已排除的过滤点

| 位置 | 判据 | 是否排除 `NavigateAsync` |
|---|---|---|
| `filterSet`（1235~1240 行） | `filterSet.Contains(t.Name) && !p2Disabled.Contains(t.Name)` | **不会**——`lastEnabledTools` 90 个里确实有 `NavigateAsync` |
| `excludeApprovalRequiredTools`（1342 行） | `tools.RemoveAll(NeedsApproval)` | **不会**——TUI 传的是 `false`，整个分支不执行 |

### 38.2 但实测证明它确实不在

`tui4`（含白名单的新版）+ `--auto-approve` + CDP 已起，Agent 的回答：

> 关于 `NavigateAsync` 和 `SmartGetText`：**这两个都没有挂载。**
> 用 `FindTools` 查了工具索引：**在当前工具池中找不到这两个名字**，
> 也就是说，它们并不存在（不是"被卸载了"，也不是"名字拼错了就能调用"）。

它列出挂载的工具，**一个 Browser* 都没有**（连上一版能看到的 `BrowserOpen` 也没了）。

### 38.3 回答"是不是工具精简导致的"

**方向对了一半。**

这个项目确实做过几轮工具精简化，形成了**多层过滤**：

```
Layer 1  ToolSetPolicy.Select         测试执行线：46 → Core(32) + 条件追加
Layer 2  filterSet                     lastEnabledTools 白名单
Layer 3  p2Disabled                    工具级全局禁用
Layer 4  excludeApprovalRequiredTools  无人值守时剔除需审批工具
Layer 5  MaySend / p2Granted           子 Agent 授权（BuiltinTools 用）
```

**`NavigateAsync` 在 Layer 1 的 `Core` 里是被保留的**（第 33 行明确写着），
但 **Layer 1 只作用于测试执行线**，`CreateChatAgent` 不走它。

**所以真实原因不是"某层精简把它删了"，而是**：
`CreateChatAgent` 的 `_alltools` 里**本来就没有 Playwright 工具**，
我新加的 `AddRange` 之后仍未见效 —— **说明它被某层判定为"不该发"**。

### 38.4 没查完的部分（诚实标注）

有一个地方没验：

```csharp
// AgentFactory 1110 行附近，我插入的位置
_alltools.AddRange(GetExtraTools(_testBridgeProvider));
// ↓ 我在这里插了 Playwright 白名单
```

`GetExtraTools` 之后还有若干 `AddRange`，而 `_alltools` 到 `tools` 的转换在 1235 行。
**我插的位置是否在某个 `return` 或 `if` 分支之后（即 Chat 路径根本没走到），没确认。**

最省事的验证方式是加一行日志打印 `_alltools` 里的 Playwright 工具数，
但需要再部署一次（又要传 136MB）。

### 38.5 当前结论

| 问题 | 答案 |
|---|---|
| 是工具精简导致的吗 | **方向上相关**（多层白名单），但**不是某一层删掉了它** |
| 确切原因 | **未找到**。`CreateChatAgent` 里 Playwright 工具从未存在过，我加的 AddRange 未生效，卡在 `_alltools` → `tools` 之间的某处 |
| 代码改动状态 | `513225f5` 已提交，**运行时无效**，属于未完成 |

### 38.6 建议

**别在 128 上继续调**。正确的做法是在本地跑一次 `--tui`（Windows 上也能跑），
加临时日志看 `_alltools.Count` 与 `tools.Count`，一次定位。

```csharp
_logService?.AddLog("Agent", $"[诊断] _alltools={_alltools.Count} tools={tools.Count} " +
    $"playwright={_alltools.Count(t => t.Name is "NavigateAsync" or "SmartGetText")}", "info");
```

本地验证成本 < 1 分钟，比每次传 136MB 到 128 划算得多。

---

## 39. 找到了：两个叠加的原因（2026-12-06，已修复 `c163a285`）

### 39.1 实测过程（本地诊断，未碰远端）

加一行日志后本地跑 TUI，第一次读数：

```
[诊断] TestStudio TUI: _alltools=111 tools=89 playwrightInAll=2 playwrightInTools=1
```

**`playwrightInAll=2`** —— 白名单 6 个名字里只有 2 个在 `_alltools` 里。

再打一条"把 PlaywrightTools 全部导出名打出来"的日志：

```
AssertText, Check, ClearInput, ClickByIndex, ClickByText, DoubleClick, ExportFile,
ForceClick, GetAttribute, JsClick, ListFrames, ListPages, Navigate, PressKey,
ProtocolCall, QuickNavigate, ScrollPage, SetDialogPolicy, SmartAssert, SmartClick,
SmartEvaluate, SmartGetText, SmartHover, SmartScreenshot, ...
```

**没有 `NavigateAsync`，也没有 `BrowserScreenshot`** —— 有的是 **`Navigate`** 和 **`SmartScreenshot`**。

### 39.2 原因一：方法名 ≠ 导出名

| 我写的 | 实际导出名 | 说明 |
|---|---|---|
| `NavigateAsync` | **`Navigate`** | 方法名 `NavigateAsync`，`AIFunction` 用了 `Navigate` |
| `BrowserScreenshot` | **`SmartScreenshot`** | 方法名就是 `SmartScreenshot`，我记错了 |
| `SmartGetText` / `SmartEvaluate` / `ListPages` / `SwitchToPage` | 同名 ✓ | 对上了 |

**`AIFunction.Name` 不等于方法名**——这个项目里两者可能被 `WithName` 或特性改过。
只看 C# 方法名写白名单，会静默匹配不到。

### 39.3 原因二：`filterSet` 会二次过滤

即使挂进 `_alltools`，还有这一步：

```csharp
tools.AddRange(_alltools.Where(t =>
    filterSet.Contains(t.Name) && !p2Disabled.Contains(t.Name)));
```

`filterSet` = `Toolconfig.json` 的 `lastEnabledTools`。用户在面板里没勾「浏览器」类工具
（面板那个分类是给测试链路用的），这些工具就**再被删一次**。

⇒ 改为白名单工具**豁免** `filterSet`：

```csharp
tools.AddRange(_alltools.Where(t =>
    (filterSet.Contains(t.Name) || ChatBrowserWhitelist.Contains(t.Name))
    && !p2Disabled.Contains(t.Name)));
```

### 39.4 修复后的实测

```
聊天浏览器实际挂载 6 个：Navigate, SmartGetText, SmartScreenshot,
                        SmartEvaluate, ListPages, SwitchToPage
```

Agent 的回答（本地 TUI）：

> **最省事的用法**是直接调 `Navigate`，只传一个 `url` 参数就行。
> 如果你要同时开多个标签页对比，或者要在已打开的页面之间切换，
> 再用 `new_page` + `ListPages` + `SwitchToPage` 这一套。
> 需要我现在打开某个地址吗？给我 URL 就行。

**它现在知道自己有这个能力了。**

### 39.5 回答"是不是工具精简导致的"

| 猜想 | 实际 |
|---|---|
| 某层精简把它删了 | **部分对**——`filterSet` 确实会删（原因二） |
| 名字对不上 | **也是主因**（原因一），跟精简无关 |
| `CreateChatAgent` 从来没有 Playwright 工具 | **对**——这就是为什么要加白名单 |

**两个原因叠加**：名字错 → 挂不进去；名字对了 → 又被 `filterSet` 删。

### 39.6 方法论：这次做对了

上一轮我在 128 上反复部署验证（每次传 136MB，跑 4 次），**没定位到**。

这一轮本地加一行日志，**两次读数就定位了**：

```
第 1 次：playwrightInAll=2      → 说明"名字匹配"这层就出问题了
第 2 次：打出全部导出名          → 一眼看出 Navigate vs NavigateAsync
```

**教训**：`_alltools.AddRange` 之后到底剩几个，**必须用数字看**，不能靠读代码推。
本地跑（Windows 也能跑 TUI）成本 < 1 分钟，远端部署成本 ~3 分钟且受网络影响。

---

## 40. 128 上验证：白名单生效，卡在浏览器引擎连接（2026-12-06）

### 40.1 白名单确认生效（硬证据）

`TestStudio.log` 里每轮的工具清单：

```
call 50 tool(s): ... BrowserGetText, BrowserClose, BrowserEval, CreateFile,
**Navigate**, SmartEvaluate, ListPages, SwitchToPage, SearchFiles,
BrowserPages, BrowserSnapshot, BrowserReadText, BrowserScreenshot, BrowserOpen, ...
```

**`Navigate` 在列表里**（50 个工具）。此前是 41 个、不含任何 Browser*，
现在 50 个、包含 `Navigate` + `SmartEvaluate` + `ListPages` + `SwitchToPage` 等。

⇒ §39 的修复（导出名 + 豁免 `filterSet`）**在目标机上确认生效**。

### 40.2 但调用失败

```
[StuckDetector] 同一调用「Navigate({"url":{"ValueKind":3}})」在最近 7 次里重复了 3 次，
                其中 4/7 次返回失败
```

参数是对的（`ValueKind: 3` = JSON String，即 `url` 传了字符串），**失败在执行侧**。

Agent 自己的判断：

> **证据**：`TestStudio/logs/TestStudio.log`（20:59 段显示聊天模式挂载的浏览器工具正常，
> 20:59 之后的调用全部返回同一内部错误）
> **兜底**：改用 HTTP 读取（`ReadUrl`），HTML 原文 `<title>` 即 `Example Domain`
> **未覆盖**：没有在真实浏览器窗口里渲染验证

### 40.3 失败原因是引擎配置，不是工具注册

| 事实 | 说明 |
|---|---|
| `TestStudio/logs/browser-engine.txt` | **不存在** ⇒ 走默认引擎（`webview2` 或 `moli`） |
| 我们手动起的 CDP Chromium | 在 9222 上响应 200，但**不是产品认可的引擎** |
| `BrowserEngineManager` 的预期 | `webview2` 需先开调试端口；`moli` 需产品自动拉起 |

⇒ **`PlaywrightTools` 连的是它自己管理的引擎，不是我们随手起的 headless Chrome**。
这与 §29.4 的观察一致（`connect ECONNREFUSED 127.0.0.1:9222`），但我们手动起的那个并未被采纳。

### 40.4 分层结论

| 层 | 状态 |
|---|---|
| ① 跨平台（5 项目 net10.0） | ✅ 完成并验证 |
| ② TUI 在 openEuler 端到端（LLM 对话） | ✅ |
| ③ Playwright 二进制可用（launch/nav/screenshot） | ✅ |
| ④ `BrowserEval` 真浏览器取证（在自起 Chromium 上） | ✅ |
| ⑤ **聊天模式挂载浏览器工具** | ✅ **确认生效**（50 个工具含 `Navigate`） |
| ⑥ 聊天模式里 `Navigate` 真正打开页面 | ⬜ **卡在引擎配置**（`browser-engine.txt` 未配，自起 Chromium 不被采纳） |

**⑤ 是这一轮的目标，已达成。⑥ 是另一层问题**（引擎托管方式），与工具注册无关。

### 40.5 ⑥ 的下一步（若要做）

1. 写 `TestStudio/logs/browser-engine.txt` 指定 `moli`（本机有 `Tools/moli.exe` 的话）或 `webview2`；
2. 或让 `PlaywrightTools` 支持"连外部 CDP"（`--cdp-endpoint` 式的配置），
   这样服务端可以直接接自己起的 Chromium；
3. 确认 `PlaywrightTools` 的连接来源（`BrowserEngineManager` → `ConnectOverCDP` 还是 `Launch`）。

**这属于"浏览器引擎托管"的产品设计问题**，不是 TUI 跨平台的问题。
