# MindModule · 测试方案思维导图

TestStudio 的新增模块，把 **drawnix**（一体化白板：思维导图 / 流程图 / 自由画）与
**simple-mind-map**（思绪思维导图）两个开源项目的核心能力，用 WPF 原生实现并融入 TestStudio，
让 Agent 可以直接生成、编辑、导出**测试方案思维导图**。

> 渲染与交互参考了 TestStudio 既有的 `TestModule/Views/MindMapView.xaml`（Canvas + ItemsControl + RenderTransform）。

## 1. 目录结构

```
src/MindModule/
├── MindModule.csproj
├── TestMindModule.cs                 # Prism 模块入口（注册 View/Service，订阅 SelectMindMapEvent）
├── Models/
│   └── MindModels.cs                 # MindDocument / MindNode / MindNodeStyle / MindEdge / 枚举 / 调色板
├── Layout/
│   ├── MindLayoutEngine.cs           # 布局引擎（6 种布局 + 遍历度量化 + 连线路径）
│   └── MindShapes.cs                 # 节点形状 → SVG Path
├── Services/
│   ├── TestMindService.cs            # ITestMindService：门面 + Agent 入口 + 持久化
│   ├── MindMarkdownIO.cs             # Markdown ⇄ 脑图（Agent 输出解析核心）
│   ├── MindJsonIO.cs                 # JSON 序列化 + 与 Core.Models.MindMap 互转
│   ├── MindXMindIO.cs                # .xmind 导入导出（content.json / content.xml）
│   └── MindExportService.cs          # 导出 PNG / SVG（直接按几何绘制）
├── ViewModels/
│   └── MindWorkbenchViewModel.cs     # 文档 / 布局 / 编辑命令 / 撤销重做 / 搜索 / 导入导出
├── Converters/
│   └── MindLayoutNameConverter.cs
└── Views/
    ├── MindWorkbenchView.xaml        # 工具栏 + 画布 + 样式面板 + 状态栏
    └── MindWorkbenchView.xaml.cs     # 平移 / 缩放 / 拖拽挂接 / 快捷键 / 右键菜单
```

## 2. 已集成的核心功能

| 能力 | 来源 | 说明 |
| --- | --- | --- |
| 6 种布局 | simple-mind-map | 思维导图 / 逻辑结构图 / 组织结构图 / 目录组织图 / 时间轴 / 鱼骨图（+ 自由布局） |
| 节点形状 | simple-mind-map | 圆角矩形 / 矩形 / 椭圆 / 菱形 / 平行四边形 / 胶囊 / 下划线 |
| 富内容节点 | simple-mind-map | 备注、超链接、图标、图片位、标签集合 |
| 主题配色 | 两者 | Ocean / Forest / Sunset / Grape / Slate / Mono，按层级自动分配 |
| 四色独立 | simple-mind-map | 底色 / 边框色 / 连线色 / 字体色四者互不干扰（见 §2.1） |
| 分支方向 | drawnix | 默认随分支自动继承；显式选择“左/右”时通过 `DirectionLocked` 锁定，支持在左侧分支上挂右侧子主题 |
| 展开折叠 / 拖拽挂接 | drawnix | 拖拽到目标节点附近即吸附为其子节点（任意主题都可作为父主题）；拖拽节点自动置顶、只增量刷新相关连线 |
| 缩放平移 | MindMapView | 鼠标位置为中心的滚轮缩放 + 空白拖拽平移 + 自适应 |
| 快捷键 | 两者 | Tab 子主题、Enter 同级、Del 删除、F2 重命名、空格折叠、Ctrl+Z/Y 撤销重做 |
| 撤销重做 | drawnix | 快照栈（上限 60 步），覆盖结构 / 样式 / 布局变更 |
| 搜索高亮 | simple-mind-map | 命中的主题高亮，并自动展开其祖先链 |
| 导入导出 | 两者 | .md / .json / .testmind.json / .xmind / .png / .svg |

> ⚠️ **界面里所有颜色都必须用 `MindColorBrushConverter`，不要用 `Shared` 的 `StringToColorConverter`。**
> 后者会把 `"Transparent"` 和空串一律换成 `#64748B`，解析失败时换成 `#1E293B`。
> 下划线形状靠 `"Transparent"` 做透明底，被它一替换就变成一块不透明深色盖住文字
> —— 这就是「下划线形状背景黑色、字体看不清」的根因；边框色/字体色也一起被它污染。

### 2.0 坐标系：节点和连线必须同一套

布局是**两遍**跑的：

1. 第一遍只量包围盒，算出把整图挪进留白所需的偏移 `(_ox, _oy)`；
2. 第二遍带着 `_ox/_oy` **参与坐标计算**，节点和连线路径在同一次布局里产出，天然同坐标系。

> 这里曾经是「布局完成后调用 `Normalize()` 把所有节点平移到留白里」。
> 它只平移节点、不平移已经定型的连线路径字符串，于是整组连线偏移到左上角，
> 看起来就是**「连线和主题分开」**。`Normalize()` 已删除，改为 `_ox/_oy`。

鱼骨图的鱼刺同样修正为 `Polyline((根右侧中点) → (脊柱点) → (主节点))`，
而不是从脊柱上的游标起笔 —— 否则越靠右的鱼刺离根节点越远，也是悬空的线。

### 2.1 颜色与方向的规则

面板四个色板各自独立：

1. **底色** 只改 `Fill`。一级分支（`Level == 1`）额外同步 `BranchColor`，改它整条分支的连线会跟着走。若当前形状是下划线，会自动切回圆角矩形（线没有底色可填）。
2. **边框色** 只改 `BorderColor`，并在线宽 < 1.2 时自动补到 1.5 —— 根/一级节点默认 `BorderThickness = 0`，不补就“点了没反应”。**不会**影响连线色。另有「边框粗细」滑杆可显式设成 0（无边框）。
3. **连线色** 改该主题「入边」的颜色（`MindNodeStyle.LineColor`），面板的 `A` 按钮重置为空串 → 回落到分支配色。
4. **字体色** 改 `TextColorOverride`；为空时按底色自动取对比色：深底给浅字、浅底给深字；**底色透明**（透明底 / 下划线）在深色画布上固定取 `MindColors.TextOnTransparentCanvas = #E2E8F0`。

连线色解析链：`LineColor → child.BranchColor → parent.BranchColor → #94A3B8`，**刻意不用 `BorderColor`** —— 这正是「改边框色结果连线变色」的根因。

下划线形状会把它原来的底色记在 `MindNode.FillBeforeUnderline` 上，切回实体形状时原样还原，不会丢失配色，也不会串到别的节点。

方向规则：`DirectionLocked == true` 的节点不再继承父分支方向。右键「添加子主题（左/右）」把新节点锁在指定一侧；`Tab` 新建的不锁定（根节点下自动左右均衡）。

### 2.2 拖拽：挂接与自由摆放

- **拖到另一个主题上** → `Reparent` 挂接为其子主题，吸附目标会有青色发光环。
- **拖到空白处** → `EnableFreePlacement()`：切到自由布局，并把全图**当前坐标一次性「认领」为手工坐标**，所以只有你拖的那个主题移动，其余主题一个都不会被重排。顶部的布局下拉可以随时切回自动排布。
- **吸附判定**：`node.IsDescendantOf(_draggingNode)` 为真才跳过。也就是**只有自己的子孙**不能当父主题，父主题 / 祖先 / 兄弟都可以 —— 判断写反会让「拖回父主题」失效，同时把子节点放进来直接成环。
- **成环兜底**：`MindLayoutEngine.EnsureAcyclic()` 在每次布局前沿 DFS 路径做一次回边检测，命中就从父节点摘除。成环会让测量/布局无限递归，表现就是「一拖就卡死」。
- **自由布局**：`MindNode.HasManualPosition` 标记节点是否已有人工坐标；为 `false` 的子节点会紧贴父节点自动落位（`PlaceNear` / `WalkFree`），所以新增主题不会全堆在 `(0,0)`。该标记与 `X/Y` 都参与序列化，自由布局的手工位置能存下来、撤销重做也不丢。

## 3. Agent 集成：AI 怎么生成思维导图

一共**两条入口**，都最终落到「脑图工作台」里打开。

### 3.1 入口 A —— Agent 对话（推荐）

用户对 AI 说「根据当前测试方案生成思维导图」，Agent 走到生成服务里现成的链路：

1. 生成服务按 `src/Agent/Resources/Prompts/generation.md` 的 `[TASK_MINDMAP]` 提示词，把选中的**测试方案文档**连同产品模型一起交给大模型；
2. 大模型返回 **Markdown 大纲**（`#` / `-` 层级）；
3. `ParseMarkdownToMindMap` 解析成 `Core.Models.MindMap`，`_storageService.SaveMindMap(mindMap)` 落盘到工作空间 `MindMaps` 目录；
4. 关键收尾：紧接着 `_ea.GetEvent<SelectMindMapEvent>().Publish(mindMap)`，脑图工作台订阅了这个事件 → **自动切到脑图并加载刚生成的那张图**。

> 落点：`src/Agent/Services/GenerateService.cs` 的 `GenerateMindmap` / `GenerateTestPlanMindMap`。
> 两处 `SaveMindMap` 之后都必须跟一句 `SelectMindMapEvent.Publish`，否则图存下来了但界面不动，用户会以为「生成失败」。

Agent 侧对 Chat 暴露的工具是 `GenerationTools.GenerateMindmap()`（`GenerationTools` 的实例方法由 `AgentFactory` 反射发现，也登记在 `BuiltinTools.cs` 的工具清单里）。

### 3.2 入口 B —— 脑图工作台工具栏的「AI 生成」按钮

工具栏中间那枚紫色「AI 生成」按钮（`x:Name="AiGenerateBtn"`），给的是**不打开对话也能生成**的快捷路径：

1. 先在左侧资源管理器**选中一份「测试方案」**；
2. 点「AI 生成」→ `AiGenerate_Click` → `MindMapAiBridge.Runner()`；
3. `Runner` 里取 `studio.Selection.Clone()`，若 `context.TestPlan == null` 直接返回提示文案；否则调 `generator.GenerateMindmap(studio.CurrentProductModel, context)`；
4. 结果说明写回 `Vm.StatusText`（状态栏），生成出的图通过同一条 `SelectMindMapEvent` 自动打开。

`MindMapAiBridge` 是 `MindModule` 与 `Agent` 之间的**解耦点**：MindModule 不引用 Agent 的生成流程，只留一个 `Func<Task<string>>? Runner` 静态委托，由 App 启动时注入 —— 与 `BuiltinTools.TestMindGenerator` 同一套做法。因此**单独跑 MindModule（不挂主程序）时 `Runner` 为 null**，按钮会置灰并提示「AI 生成通道未就绪」。

`AiGenerate_Click` 的健壮性细节：调用期间把按钮置为「生成中…」并 `IsEnabled=false` 防重复点击，`finally` 里恢复文案并重新 `SyncAiButtonAvailability()`；异常不吞，写进状态栏并弹一个 `MessageBox`。

### 3.3 入口 C —— 工具直调（Markdown 直通）

Agent 也可以直接产出 Markdown 再调工具，跳过生成服务的提示词：

- 工具 `GenerateTestPlanMindMap(title, markdown)` → `BuiltinTools.TestMindGenerator`（由 App 启动时注入 `ITestMindService.GenerateAndOpenAsync`）；
- 服务解析 Markdown → 同时写**标准 JSON** 与**富格式 `.testmind.json`** → 切到脑图工作台。

### 3.4 反向打开

资源管理器双击「测试脑图」，或任意模块发布 `SelectMindMapEvent`，都会在脑图工作台打开。注意 `TestMindModule` 与旧的 `MindMapViewModel` **都**订阅了该事件；MindModule 模块加载后是它在接收，旧视图被遮蔽。

## 4. 接入点

- `TestStudio.slnx` / `src/TestStudio/TestStudio.csproj`：加入 MindModule 项目引用
- `src/TestStudio/App.xaml.cs`：
  - `moduleCatalog.AddModule<MindModule.TestMindModule>()`
  - `BuiltinTools.TestMindGenerator = testMind.GenerateAndOpenAsync`
  - `MindMapAiBridge.Runner = async () => ...`（读 `studio.Selection` → `generator.GenerateMindmap`）
- `src/Agent/Services/GenerateService.cs`：两处 `SaveMindMap` 后补 `SelectMindMapEvent.Publish`
- `src/MindModule/Services/MindMapAiBridge.cs`：工具栏「AI 生成」按钮的解耦桥接点
- `src/Agent/Tools/BuiltinTools.cs` + `AgentFactoryTools.cs`：新增 `GenerateTestPlanMindMap` 工具
- `src/EditorModule|ExplorerModule/ViewModels/ExplorerPanelViewModel.cs`：`25 => "MindWorkbenchView"`
- `src/TestStudio/Views/MainWindow.xaml`：视图菜单新增「脑图工作台 (MindModule)」

## 5. 持久化格式

- **标准格式**：`<工作空间>/<产品>/<版本>/MindMaps/<id>.json`（`Core.Models.MindMap`，与其它模块互通）
- **富格式**：同目录 `<id>.testmind.json`（保留形状 / 布局 / 图标 / 标签等 MindModule 专有字段）
- 打开时优先加载富格式，缺失则回退标准格式。
