# 全局样式与转换器清理清单（2026-12-03）

> 范围：`src/Shared/Resources/*.xaml` 与 `src/Shared/Converters/*.cs`，引用检查覆盖 `src/**` 与 `Tests/**` 的 `.xaml` / `.cs`。
> 方法：提取 346 个资源 key、121 条转换器注册、129 个转换器类；先做字符串边界匹配，再做资源依赖闭包，最后对每个候选逐项 grep 复核。隐式样式（无 `x:Key`）按根节点处理，不计入候选。
> 代码版本：删除前 `65f18665`（工作区仅记忆文件有改动）。

## 1. 删除清单（27 项，净删约 700 行）

### 1.1 具名控件样式（12 个）

| # | 资源 key | 位置（删除前） | 引用证据 |
|---|---|---|---|
| 1 | `LoadingSpinner` | `ButtonStyle.xaml:723` | 仅定义行 |
| 2 | `LoadingStyle` | `ButtonStyle.xaml:779` | 仅定义行 |
| 3 | `GlowTextBoxStyle` | `ControlStyles.xaml:97` | 仅定义行 |
| 4 | `ClockwiseGlowTextBox` | `ControlStyles.xaml:185` | 仅定义行 |
| 5 | `GlowTextBlockStyle` | `ControlStyles.xaml:363` | 仅定义行 |
| 6 | `ListBoxStyle` | `ControlStyles.xaml:608` | 仅定义行；项目中实际使用 `DarkListBoxStyle` |
| 7 | `ToolTipStyle` | `ControlStyles.xaml:788` | 仅定义行；局部使用 `ScrollableToolTipStyle` |
| 8 | `DarkDataGridStyle` | `ControlStyles.xaml:940` | 仅定义行 |
| 9 | `DarkDataGridColumnHeaderStyle` | `ControlStyles.xaml:955` | 仅定义行 |
| 10 | `StepPanelStyle` | `ControlStyles.xaml:992` | 仅定义行 |
| 11 | `VSCodeExpanderStyle` | `ControlStyles.xaml:1007` | 仅定义行；实际使用 `ExpanderStyle` |
| 12 | `StatusBadgeStyle` | `ControlStyles.xaml:1402` | 仅定义行 |

### 1.2 转换器注册项（3 条）

| # | key | 类 | 位置（删除前） | 说明 |
|---|---|---|---|---|
| 13 | `IsMultiConv` | `IsMultilineConverter` | `Converters.xaml:27` | 页面与代码均无引用 |
| 14 | `StringToVis` | `StringToVisConverter` | `Converters.xaml:134` | 实际使用的是 `StringToVisibilityConverter` |
| 15 | `ConnectionActiveToBrush` | `ConnectionActiveToBrushConverter` | `Converters.xaml:192` | 页面与代码均无引用 |

### 1.3 无引用转换器类与文件（12 个类，含 3 个整文件）

| # | 类 / 文件 | 处理 |
|---|---|---|
| 16 | `BoolToColorConverter111` | 从 `BoolToColorConverter.cs` 删除类 |
| 17 | `BoolToStringConverter111` | 从 `BoolToStringConverter.cs` 删除类 |
| 18 | `NullToVisibilityConverter111` | 从 `NullToVisibilityConverter.cs` 删除类 |
| 19 | `StringToVisibilityConverter111` | 从 `StringToVisibilityConverter.cs` 删除类 |
| 20 | `StringToVisConverter` | 同上文件删除类 |
| 21 | `BytesFormatConverter` | 从 `ThresholdConverter.cs` 删除类 |
| 22 | `NodeTypeToShapeConverter` | 从 `FlowConverters.cs` 删除类 |
| 23 | `ConnectionActiveToBrushConverter` | 从 `FlowConverters.cs` 删除类 |
| 24 | `IsMultilineConverter.cs` | 整文件删除 |
| 25 | `WidthSubtractConverter.cs` | 整文件删除 |
| 26 | `NucleiConverters.cs` | 整文件删除（`SeverityToColorConverter`、`SeverityToBackgroundConverter` 均无注册、无引用） |

### 1.4 空资源文件（1 个）

| # | 文件 | 说明 |
|---|---|---|
| 27 | `src/Shared/Resources/ScrollViewerStyle.xaml` | 0 字节，未被 `App.xaml` 合并，全仓库无引用 |

## 2. 保留清单与理由

| 类别 | 数量 | 理由 |
|---|---|---|
| 隐式样式（无 `x:Key`） | 13 | 按 `TargetType` 自动生效，删除会直接改变控件外观；闭包分析中作为根节点 |
| DarkTheme 语义 token | 71 | 颜色、画刷、圆角、阴影等设计系统条目。当前无页面引用，但属命名化设计 API，删除收益仅为文件体积，风险与后续复用时成本更高 |
| MenuItem / Ribbon 主题 token | 5 | `MenuItemSelectedBackground`、`MenuItemGutterBackground`、`RibbonTabBackground`、`RibbonAccent`、`RibbonSeparator`，与上同类 |
| 仅同文件引用的内部链 | 50 | 被同文件其它资源引用（如 Color 被 Brush 引用），属有效依赖，不是死代码 |
| `InverseBoolToVisibility` | 1 | 闭包脚本判为不可达，但 `TreeViewStyle.xaml:174/187` 实际使用；逐项 grep 复核后保留，也说明脚本结论必须人工复核 |

## 3. 验证

```
dotnet build TestStudio.slnx -c Debug --no-restore -m:8
→ EXIT=0，0 error，238 warning（与清理前完全一致），已用时间 00:00:51.01
```

- 警告数未增加，说明删除未引入新的可空性或分析器告警。
- 全量构建包含 XAML 编译与 `App.xaml` 资源合并，可覆盖“资源 key 被页面引用”的检查。
- 残留引用扫描：删除的 key 与类在 `src`、`Tests` 中无命中（`StringToVisibilityConverter`、`ScrollableToolTipStyle` 为保留项的同名前缀，非残留）。

## 4. 回退

所有改动均在 git 工作区，可用 `git checkout -- src/Shared` 整体回退；本次未改动项目文件与 `App.xaml` 合并列表。

## 5. 附：改动统计

```
14 files changed, 17 insertions(+), 700 deletions(-)
src/Shared/Resources/ControlStyles.xaml      | 371 +--------------------
src/Shared/Resources/ButtonStyle.xaml        |  83 -----
src/Shared/Converters/NucleiConverters.cs    |  72 ----
...
```
