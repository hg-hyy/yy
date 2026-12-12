# TestStudio 迁移 Avalonia 跨平台：工作量与收益评估

> 评估日期：2026-11-03　评估对象：`C:\Users\Administrator\Desktop\TestStudio`（当前 WPF + Prism 9 + WebView2）
> 方法：代码库静态摸底（行数 / API 调用点 / 依赖清单）+ WBS 定额估算 + 方案对比
> 结论先行：**全量重写约 830–1300 人日（约 40–62 人月），不建议无条件启动；建议先做 2 周探针 + 平台抽象层分层改造，GUI 跨平台按"真实付费需求"再选 XPF 或 Avalonia。**

---

## 一、现状摸底（实测数据，非估算）

### 1.1 代码体量

| 维度 | 数量 | 说明 |
|---|---|---|
| C# 代码 | **211,974 行** | `src` + `Tests`，不含 obj/bin |
| XAML | **79,248 行 / 127 个文件** | 57 个 View + 43 个 Dialog + 27 个样式/资源 |
| 自研前端（HTML/JS/CSS） | **188,543 行** | 其中 monaco 71,299 行是 vendored，自研约 **42,800 行**（Electrical 33,398 / MindFlow 9,385） |
| 项目数 | 20 个 UI/逻辑项目 + 1 测试项目 | 全部 `net10.0-windows10.0.19041.0` |
| ViewModel | 108 个 | Prism MVVM，迁移成本最低的一层 |
| 合计待迁移资产 | **约 29.2 万行** | C# + XAML，未含前端 |

### 1.2 逻辑与 UI 的切分（关键有利因素）

按"文件是否引用 `System.Windows` / `WebView2`"粗分：

| 类别 | 行数 | 占比 | 迁移性质 |
|---|---|---|---|
| 纯逻辑（无 WPF 引用） | ~101,900 | 48% | 改 TFM 即可，几乎零改动 |
| WPF 耦合 | ~110,000 | 52% | 需逐文件处理 |

纯逻辑主力：`Tools` 24.3k、`Core` 20.4k、`Agent` 17.0k、`ProtocolKit` 2.6k、`PlaywrightModule` 0.8k。
**这意味着业务内核（协议栈、AI Agent、PLC 映射、脚本引擎）基本可原样复用，这是本次评估中最大的正面变量。**

### 1.3 迁移阻力点（实测调用点密度）

| 阻力项 | 实测 | 影响 |
|---|---|---|
| `<Trigger>` / `DataTrigger` / `EventTrigger` | **513 / 870 / 64**（密度 17.5 处/千行 XAML） | Avalonia 无 XAML 触发器，全部要改写为 Selector + 伪类，**语义级重构，无法机械转换** |
| `ControlTemplate` / `Style` / `DataTemplate` | 1076 / 1168 / 550 | 语法相近但模板契约不同，逐块验证 |
| `DataGrid` | **1256 处** | Avalonia DataGrid 列/编辑/虚拟化 API 与 WPF 差异大，是 UI 层最重的单点 |
| WebView2 API | `CoreWebView2` 493、`ExecuteScriptAsync` 166、`WebMessageReceived` 47、`PostWebMessageAsJson` 16、虚拟主机映射 6、环境/用户数据目录 20 | 分布在 **106 个文件 / 9 个项目**，需自建跨平台桥接层 |
| `i:Interaction`（Microsoft.Xaml.Behaviors） | 66 处 / 16 个项目引用 | Avalonia.Xaml.Behaviors 仅覆盖部分 Action |
| `DropShadowEffect` | 52 处 | Avalonia 无任意元素 Effect，需改 BoxShadow 或图片化 |
| AvalonEdit / LiveCharts.WPF / Markdig.Wpf | 6 / 1 / 2 个项目 | AvaloniaEdit、LiveCharts.Avalonia 有替代；**Markdig.Wpf 无对应**，需自写渲染 |
| 注册表 `Registry` | **322 处**（含 6 处读火绒 `SOFTWARE\WOW6432Node\Huorong`） | Windows 专有，Linux/macOS 需抽象替代 |
| `ServiceController` / `DllImport(user32,kernel32)` | 8 / 13 | Windows 专有 |
| Playwright 驱动 | 已裁剪为仅 win32_x64 | 跨平台需恢复对应平台 Node 二进制（体积 +400MB 量级） |

### 1.4 已具备的有利条件

1. **电气模块 / MindFlow 的绘图内核已经是 HTML/JS**，跑在 WebView2 里。Avalonia 12 起 **WebView 组件已开源**（Win/macOS/Linux 原生渲染器 + 双向 JS interop），这 4.3 万行前端资产可整体复用，只需替换宿主与桥接。
2. **Prism 体系可平移**：`Prism.Avalonia` / `Prism.DryIoc.Avalonia` 已支持到 Avalonia 12.1（2026-09 PR 合入），108 个 ViewModel 与 EventAggregator、Region 用法基本不变。
3. **`System.Windows.Forms.Integration` 的 446 处 using 全部是死引用**，实测 `WindowsFormsHost` / `ElementHost` 使用数为 **0**，不存在 WinForms 互操作包袱（清掉即可，顺带减小依赖）。
4. 部署链路、工程文件格式（`.elecproj`）、协议（`sos-wire-protocol.md`）均与 UI 解耦。

---

## 二、工作量估算（WBS）

单位：人日（pd，1 人日 = 6 有效小时）。区间为"乐观 / 现实 / 悲观"。

| # | 工作项 | 低 | 现实 | 高 | 依据 |
|---|---|---:|---:|---:|---|
| 1 | 工程基建：TFM 多目标、Prism.Wpf→Prism.Avalonia、DryIoc、20 个项目模块注册、CI | 25 | 30 | 35 | 20 个项目 × 1–1.5 pd |
| 2 | 设计系统：`Shared` 4,783 行样式、图标字体（Codicon）、主题、控件库 | 30 | 38 | 45 | 1076 个 ControlTemplate 的基准皮肤 |
| 3 | **视图迁移：127 个 XAML / 79,248 行** | 280 | 355 | 430 | 见下方分档 |
| 4 | WebView2 → 跨平台 WebView 桥（抽象层 + 106 文件改造 + 前端运行时兼容） | 90 | 120 | 150 | 493 处 CoreWebView2 + WebKit/WKWebView 行为差异 |
| 5 | 第三方控件替换（DataGrid 1256 处、AvalonEdit、Charts、Markdig、Behaviors） | 90 | 120 | 150 | DataGrid 占大头 |
| 6 | Windows 专有能力抽象（注册表 322、服务、DllImport、单实例、文件关联） | 40 | 50 | 60 | 三平台各写一套实现 |
| 7 | 非 UI 逻辑适配（10 万行纯逻辑 + 路径/编码/进程） | 30 | 40 | 50 | GBK 需 `CodePagesEncodingProvider`；`cmd /c` 调用需重写 |
| 8 | 打包分发：MSIX / AppImage / dmg、自动更新、签名、许可证 | 40 | 50 | 60 | 三条独立流水线 |
| 9 | 测试资产与三平台回归（`Tests/StudioTest` 77 个文件 + 手工回归） | 70 | 90 | 110 | 每平台一轮全量回归 |
| — | 小计 | 695 | **893** | 1090 | |
| 10 | 风险缓冲 20% | 139 | 179 | 218 | 见第四节 |
| — | **合计** | **834** | **1,072** | **1,308** | 约 **40 / 51 / 62 人月** |

### 视图迁移分档依据（第 3 项）

| 档位 | 文件数 | 行数 | 单件定额 | 小计 |
|---|---:|---:|---|---:|
| ≥3000 行（ElectricalDesignView 6311 / ConfigView 3888 / FlowView 3366） | 3 | 13,565 | 15–20 pd | 45–60 |
| 1000–2999 行 | 23 | 36,541 | 6–9 pd | 138–207 |
| 300–999 行 | 41 | 19,837 | 2–3.5 pd | 82–143 |
| <300 行 | 60 | 9,305 | 0.5–1.5 pd | 30–90 |

折算约 **208 行/人日**。这一速率对"含大量 Trigger 与自定义模板"的 WPF 视图属于中性偏乐观（纯机械转换可达 400+ 行/日，但此处必须逐块视觉校验）。

### 关键前提

- 团队已具备 WPF/XAML 深度经验，且 **至少有 2 人全职投入**；
- 迁移期间业务需求冻结或大幅降速（并行开发会让成本上浮 30–50%）；
- 三平台中 **Linux 取 Ubuntu 22.04 + 麒麟 V10 各一台真机**（WebKitGTK 版本差异是主要不确定源）。

### 工期换算

| 投入人力 | 现实工作量 1,072 pd 对应工期 |
|---|---|
| 3 人 | ≈ 17 个月 |
| 5 人 | ≈ 10 个月 |
| 8 人 | ≈ 6.5 个月 |

> 1000+ 人日的重写，任何"3 个月搞定"的计划都不成立。

---

## 三、收益评估

### 3.1 直接收益（可量化）

| 项 | 数值 | 说明 |
|---|---|---|
| 新增可运行平台 | +2（Linux / macOS） | 若目标含信创（麒麟 / 统信 UOS），这是**唯一实际可行的 GUI 路径** |
| 单代码库 | 由 1 套 Windows-only 变 1 套三平台 | 消除未来可能出现的"双端双写" |
| 渲染与性能 | Avalonia 12 宣称复杂视觉树 FPS 提升至多 1,867% | 对本项目 1256 处 DataGrid、大图元画布有实际意义 |
| 无 Chromium 依赖 | Avalonia 12 WebView 用平台原生渲染器 | 安装包可比 WebView2 Runtime 方案更可控 |
| 技术债清理 | 移除 446 处死 using、WinForms 残留、Win32 直调收口 | 即使不跨平台也有收益 |

### 3.2 成本对照（三种路径）

| 路径 | 一次性投入 | 持续成本 | 交付周期 | 适用条件 |
|---|---|---|---|---|
| **A. 维持 Windows-only** | 0 | 0 | — | 客户 100% Windows；无跨平台询单 |
| **B. Avalonia XPF**（WPF 兼容层，保留现有代码） | 60–90 pd | **€9,500/年**（内部使用）/ **€29,500/年**（对外销售） | 2–3 个月 | 要"最快让现有程序跑在 mac/Linux" |
| **C. Avalonia 全量重写** | **834–1,308 pd**（≈150–240 万元全成本） | 约 +10% UI 维护（生态控件需自研） | 6.5–17 个月 | 有明确多平台营收或招标硬性要求 |
| **D. 内核服务化 + Web 前端**（Agent/协议栈做成跨平台 daemon，GUI 走浏览器） | 120–200 pd | 需前端团队长期投入 | 3–5 个月 | 只需"非 Windows 端能用/能看"，可接受 Web 交互 |

> **B 路径的致命细节**：XPF 能让 WPF 代码跑起来，但 **WebView2 是 Windows 专有 COM 控件，在 macOS/Linux 上不可用**。也就是说 XPF 只能省掉第 3、5 项（视图与控件），**第 4 项（WebView 桥，90–150 pd）仍必须做**，且电气与 MindFlow 两个核心模块恰恰全押在 WebView 上。XPF 的实际节省约为总工作量的 55–65%，不是 90%。

### 3.3 盈亏平衡

- C 路径全成本约 150–240 万元；按单套授权 3 万元估算，需 **50–80 套新增跨平台销量**才能回本。
- B 路径年费 23 万元（Business 档），**8 套新增销量**即可覆盖当年成本。
- 若跨平台需求仅来自 1–2 个客户的定制要求，C 路径在财务上不成立，B 或 D 才合理。

---

## 四、风险清单（按严重度排序）

| 级别 | 风险 | 说明与缓解 |
|---|---|---|
| 🔴 极高 | **WebKitGTK / WKWebView 与 Chromium 的行为差异** | Electrical 3.3 万行 canvas 代码在 WebKit 上的字体度量、`devicePixelRatio`、剪贴板、文件对话框、打印、`localStorage` 路径均可能不同。缓解：探针阶段必须真机跑通一次完整绘图与保存回路，不接受"看起来能开" |
| 🔴 极高 | **1,383 处 Trigger 无等价物** | 不是语法替换而是交互语义重写，视觉回归工作量易被低估 2–3 倍。缓解：建立截图对比基线（`docs/preview/` 已有 8 张，需扩到全量视图） |
| 🟠 高 | **DataGrid 1256 处** | Avalonia DataGrid 的列模板、编辑提交、行详情、虚拟化行为均不同；TestModule/Security 三个巨型视图是重灾区 |
| 🟠 高 | **Prism 9 双许可 + Prism.Avalonia 滞后** | Prism 9 起对大组织要求商业许可；Prism.Avalonia 长期落后 Avalonia 主干（12.1 支持 2026-09 才合入）。缓解：预算许可费，或用 CommunityToolkit.Mvvm 替换 Prism（又是额外 30–50 pd） |
| 🟠 高 | **Windows 系统集成** | 注册表 322 处（含读火绒安装信息）、服务控制、`kernel32` 直调、Playwright 仅 win32；Linux 上需 XDG / systemd 替代并重新验证 |
| 🟡 中 | **部署与运行锁链路** | 现网部署依赖 `bin` 目录锁定、`wwwroot/Electrical/**` 拷贝、工程文件落盘规则；三平台各一套脚本，且需重跑整套"推送必须经用户测试"的流程 |
| 🟡 中 | **GBK / 编码** | 协议层按 GBK 组帧，.NET on Linux 需显式注册 `CodePagesEncodingProvider`，否则中文乱码且只在真机暴露 |
| 🟡 中 | **团队曲线与双轨期** | 迁移期两套 UI 并存，同一个 bug 修两遍；建议按模块"迁一个、切一个、删一个"，禁止长期并存 |
| 🟢 低 | AvalonEdit / LiveCharts / Behaviors | 均有 Avalonia 对应实现，替换即可 |
| 🟢 低 | Markdig.Wpf | 无对应包，需自写 Markdown→控件渲染（约 5–10 pd） |

---

## 五、建议路线（分阶段，先小钱验证再大钱投入）

### 阶段 0：可行性探针（2 周，约 20–25 pd）— **无论最终是否跨平台都应做**

1. 用 **Avalonia 12.1 + Prism.Avalonia 9** 迁 2 个最小模块：`LogModule`（1,104 行 XAML）+ `MonitorModule`（1,397 行）。
2. 单独做 **WebView 桥 PoC**：在 Linux 真机上加载现有 `wwwroot/Electrical/index.html`，跑通"绘制 → 保存 → 回传宿主"全回路。
3. 三平台打包各出一份可执行产物。

**产出 Go/No-Go 判据**：
- ✅ Go：两个模块迁移 ≤ 15 pd，且 WebView PoC 在 Linux 上绘图无致命差异；
- ❌ No-Go：WebView 侧出现无法规避的渲染/交互缺陷，或单模块迁移 > 25 pd（说明总量会突破 1,500 pd）。

### 阶段 1：平台抽象层（3–4 周，约 60–80 pd）— **独立价值，与跨平台解耦**

把注册表、服务、路径、进程调用、编码、单实例收敛到 `IPlatformService`，`Core/Agent/Tools/ProtocolKit` 改多目标 `net10.0`（去掉 `-windows`）。
即使最终不跨平台，这层也能降低耦合、提升可测试性，属于纯赚。

### 阶段 2：按模块分批迁移（主体工作）

推荐顺序（按"风险从低到高、依赖从少到多"）：
`LogModule` → `MonitorModule` → `SoSModule` → `ChatModule` → `GitModule` → `EditorModule` → `MindModule` → `DeployModule` → `SecurityModule` → `TestModule` → `ElectricalModule`（最后，因 6,311 行主视图 + WebView 画布）

**每个模块的完成定义**：XAML 全量迁移 + 截图基线比对通过 + 该模块测试用例在三平台跑通 + 旧 WPF 工程文件删除。

### 如果目标只是"尽快有 mac/Linux 版本"

选 **B（XPF）**：先做阶段 1 的抽象层，再用 XPF 上双平台，只替换 WebView 宿主。2–3 个月可交付，年费 23 万元，远低于重写成本。代价是长期被 XPF 授权绑定，且 Windows 端继续用 WPF。

---

## 六、决策清单（谁该拍板、拍什么）

请先回答这 5 个问题，答案会直接决定走 A/B/C/D 哪条路：

1. **跨平台需求来自哪里？** 已有付费客户 / 招标文件硬性条款 / 销售预期 / 内部技术兴趣？
2. **必须支持哪些发行版？** 若含麒麟 / 统信，需提前验证 WebKitGTK 版本与国产 GPU 驱动。
3. **是否需要 GUI，还是只需"非 Windows 端能跑自动化任务"？** 后者只需 D 路径（120–200 pd）。
4. **能否接受业务需求冻结 2–3 个季度？**
5. **Prism 商业许可预算是否批准？**（Prism 9 起大组织需付费）

---

## 七、一句话结论

> TestStudio 的业务内核（10 万行）几乎可以原样搬到 Avalonia，这是好消息；但**界面层（7.9 万行 XAML，1,383 处 Trigger，1,256 处 DataGrid）加上 WebView 桥（106 个文件、4.3 万行自研前端）才是真正的成本中心**，合计约 **1,000 人日、半年到一年半、150–240 万元**。
> 在拿到明确的跨平台营收或招标要求之前，**不要启动全量重写**；先花 2 周做探针（20 pd）、再花 3–4 周做平台抽象层（60 pd），这两笔钱无论走哪条路都不浪费。若只求尽快上 mac/Linux，XPF 是性价比最高的一步棋（年费 23 万元），但请记住它救不了 WebView2。
