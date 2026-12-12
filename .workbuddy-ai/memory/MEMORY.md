# TestStudio 项目长期备忘

## OpenCADStudio 引擎交互铁律（2026-10-15 实测，版本 2026.39）

0. **`OpenCadStudioClient` 的 Dispose 内部同步等待 HTTP**：UI 线程上必须
   `await using var client`（客户端已实现 `IAsyncDisposable`；同步 `Dispose()`
   内部走 `Task.Run(...).Wait(5s)` 防死锁）。曾经 `using var` + UI 线程 =
   sync-over-async 死锁：导入成功后 UI 永久卡死、而 WebView2 绘图区因独立
   进程仍可操作。库内所有 await 均已 `ConfigureAwait(false)`，不要退回。

1. **请求体必须 Content-Length，严禁 chunked**：.NET 10 起 `JsonContent.Create` 默认发
   `Transfer-Encoding: chunked`，引擎解析不了会**静默忽略 body**——`POST /documents`
   带 template 时表现为新建空白文档（`result:{}`、HTTP 201 不报错），`POST /query`
   时忽略 offset/limit/detail 只回默认首页（前 1000 条 summary 无 bounds）。
   客户端内所有 POST 请求体必须走 `OpenCadStudioClient.JsonBody()`（StringContent）。
2. **分页唯一通道是 `POST /query`**（body: offset/limit/type/layer/detail）；
   `GET /entities` 单页硬上限 1000 且忽略一切分页参数。detail 合法值仅
   summary/geometry/full（compact → 400）。已封装为 `GetAllEntitiesAsync` 自动翻页。
3. **REST 自动化必须无头单开**：`StartAsync(exe)` 不传文件 → `EnsureDocumentOpenAsync`
   单次 `POST /documents`。带文件启动是 GUI 模式（注册延迟），对同一文件重复打开会触发
   Windows os error 33 文件锁 → 引擎写 recovery_logs 并可能进 Recovery 模态（/query 降级）。
4. **销毁前先 discard 全部文档**（`DELETE /documents/{id}?discard=true`）再 Kill 进程，
   否则强杀脏文档留下恢复日志毒化下一次冷启动（客户端 Dispose 已内置 DiscardDocumentsBestEffort）。
5. **state 响应的活动文档字段是 `document_id`**（兼容 `active_document_id`）。

## 沙箱环境事实

- Bash 里 `cmd &` 启动的进程会随调用结束被 SIGTERM（exit 143）；需要跨调用持久的后台
  进程必须用工具级 `run_in_background`。
- bash 里 curl 默认走沙箱代理 `http_proxy=127.0.0.1:64222`（sandbox-cli.exe）；
  .NET HttpClient 也走该代理（http_proxy 环境变量在 .NET 10 生效）。要直连本地端口加
  `curl --noproxy '*'` 或 `SocketsHttpHandler { UseProxy = false }`。

## 主窗口最小化/恢复铁律（2026-10-15 修复「导入 CAD 最小化后无法打开」后）

- 主窗口最小化按钮必须用 `WindowState = Minimized`（保留任务栏入口），**禁止 `Hide()`**——
  隐藏窗口没有任务栏按钮，唯一恢复路径是托盘图标，用户极易"丢失"应用。
- `TrayService` 图标加载有三级回退（pack:// 资源 → exe 提取 → 系统图标），
  托盘只是辅助恢复路径，不是唯一入口。
- 耗时操作（如 CAD 导入的 `CadComponentConverter.Convert`）必须 `await Task.Run(...)`
  放后台线程；前台操作（导入 CAD）结束的 `finally` 里若主窗口处于隐藏态要
  `Show() + Activate()` 带回来；错误 `MessageBox` 必须指定 MainWindow 为所有者。

## 已验证的图纸导入基线（cad-import-cli，端口 8090）

- 1214C.dxf：4974 图元 / 4 图层 / 3903 SVG 图形 / 0 端子（德文西门子图纸）
- 1200.dwg：20109 图元 / 22 图层 / 338 端子
- CLI 用法：`cad-import-cli --exe <OpenCADStudio.exe> --file <图纸> --out <目录>`；
  退出码 0 成功 / 2 用法 / 3 无图元 / 4 引擎错误。

## CAD 导入元件的线宽铁律（2026-10-15 修复「线宽太粗看不见细节」后）

- `CadComponentConverter.Convert` 的 stroke-width **按图纸几何特征尺度自适应**：
  采样 Line 线段长 / LwPolyline 分段长 / Circle 半径，取中位数 ×0.3，再按外框
  clamp 到 [外框×0.00001, 外框×0.0004]。**禁止回退固定值**——实测 1200.dwg
  （9080×17777）中位线长仅 0.65、图纸自标线宽 0.09mm，固定 1.5 会把细节糊成色块。
- 实测修复值：1200.dwg=0.178、1214C.dxf=0.163（较修复前细 8-9 倍，图形数/端子/包围盒不变）。
- 前端 `svgStringToJsonMarkup`（7.bridge.js）对 stroke-width 原样透传；
  `applyContentStrokeScale`（1.graph.js）保证线宽不随元件缩放（补偿的是节点 scale，
  不是画布 viewport zoom——zoom 仍会同步放大所有描边）。
- 导入元件 = 静态 SVG 符号：可编辑限于位号/属性/位置大小旋转/端子标签，
  内部 CAD 线不可逐条编辑（改几何请重新导入替换符号）。

## CAD 导入元件的文字铁律（2026-10-15 修复"文字丢失"后）

- **"文字看不清/丢失"分两种成因，先分清再修**：
  ① 图纸文字在 CAD 端已被**炸开成线段**（无 Text 实体）——比如 ST30.dxf
     端子区 6048 图元里只有 14 个 MText 且全是标题栏，"24VDC OUTPUTS/X12/3L+3M"
     是 4267 条 Line 中的字符笔画（78.9% 短于 2 单位）。这种与字体无关，
     靠自适应线宽保证可辨；② 图纸有真 Text/MText 而转换器**整体丢弃**
     （1200.dwg 2933 个）——已修复为渲染 SVG `<text>`。
- **不是字体缺失**：引擎报的 CAD 字体名是 YouYuan/Microsoft YaHei 等 TTF，
  但渲染刻意用 Web 安全栈（Arial + 中文回退），不引用 CAD 字体名，杜绝 tofu。
- Text/MText 渲染要点：text/height/insertion_point|position/rotation/
  horizontal_alignment+vertical_alignment（Text）、attachment_point（MText）；
  多行拆 tspan（**空行要保留**，是真实垂直间距）；Y 翻转后旋转角取负；
  XML 转义必做（DOMParser 解析失败=整个符号被跳过）；invisible 与 Defpoints 层跳过。
- `svgStringToJsonMarkup`（7.bridge.js）**展平外层 `<svg viewBox>` 外壳**后返回
  顶层图元数组（2026-10-15 修复"比例不正确/放大 1000 倍才看清"）：嵌套 svg 无
  width/height 会按**浏览器视口**自适应，节点框只是选择框、内部尺度失控；展平后
  图元在节点坐标系 1:1 渲染，节点框是内部尺度的唯一真源（与内置符号一致）。
  统计 text 要递归 children（多行文字有 tspan）。
- 符号库预览 `buildPreview`（11.shortcuts.js）对 CAD markup 元素需回退
  `attrs[selector] || m.attrs` 并渲染 children，否则线（默认 stroke:none）
  和文字在预览里全部不可见。

## CAD 导入：归一化外框与文字渲染两条硬约束（2026-10-15）

- **归一化外框只统计"会被渲染"的图元**（`CadComponentConverter.IsRenderableEntity`）：
  k=320/外框、strokeWidth 两档、字号保底判定都必须用同一口径。不渲染图元
  （invisible / Defpoints / 未支持类型 Spline·Ellipse·Arc·Hatch）的 bounds 一旦
  计入，外框被撑大、k 偏小、可见内容等比缩小——ST30 实测：39 个直径 ~1400 的
  框外椭圆把外框从 597×420 撑到 1778×1930，图框只占节点框 1/3。
  修复后三图纸：ST30 320×225.14、1214C 320×293.38、1200 142.32×320（内容铺满）。
- **X6 基础配置 `attrs.text` 会按标签名覆盖节点内所有 `<text>`**：
  `Ef.config({attrs:{text:{fontSize:14, fill:"#000000", fontFamily:"Arial…",
  textAnchor:"middle", textVerticalAnchor:"middle", refX:.5, refY:.5}}})`——
  在 markup 属性之后逐属性生效，CAD 转换器算好的字号（稀疏图纸 3.5px 保底）、
  currentColor 填充、逐段对齐全部作废（实测 3.5→14px、当前色→黑、长标题
  320 宽节点溢出到 554）。生产 electrical-symbol 注册只覆盖了 refX/refY/
  textAnchor/textVerticalAnchor，fontSize/fill/fontFamily 仍被接管。
  **修法**：`svgStringToJsonMarkup` 给每段 `<text>` 打唯一 `selector:"cadtextN"`
  （同一 markup 内序号唯一，X6 重复 selector 会抛 TypeError），
  `createComponentAt` 的 def.custom 分支用 `collectCadTextAttrs()` 把
  resolveCurrentColor/scaleFontSize **之后**的最终 fontSize/fill/fontFamily/
  textAnchor 回填为节点级 attrs——特定 selector 的 attrs 后应用且逐属性取胜。
  新增 CAD 文字样式一律走这两处，别在 markup 上单独写样式。
- 已知边界：引擎 MText bounds 宽度不可靠（同一图纸里"100"报宽 2.6 倍、
  零件号报窄 34%），**不能用 textLength 强行贴合**；浏览器按 Arial 渲染的宽度
  与 CAD 原字体差 ±5%，个别标题会略微超出节点框（ST30 最大 4.3%，无裁剪）。
  Spline/Ellipse/Arc/Hatch 暂不渲染（ST30 占 28% 图元），其 bounds 也不进外框。

## 内置演示项目 git 铁律（2026-10-19 落地）

- 演示产物（`src/ElectricalModule/Resources/DemoProject*.elecproj` + `*.pages.json`）
  随仓库 git 管理并内嵌进 dll；**重跑 build-demo-project*.mjs 后必须
  git add + commit**，否则"未提交 = 旧演示"。守卫：
  `node tools/verify-demo-in-sync.mjs [--workspace]`。
- `DemoProjectService.EnsureSeeded` 保活升级：播种时给项目盖
  `BuiltInTemplateHash`（内容指纹，排除 ProjectFilePath/IsDirty/IsClosed/
  Metadata 时间戳/DeviceDefinitions 水合/每页 Id，JsonContent 键序规范化）。
  模板更新且副本"用户没动过"→ 自动刷新（旧文件进
  `ElectricalProjects/_backup_templateupgrade_*`）；改过 → 保留；
  无指纹旧数据 → 指路 `tools/reset-demo-workspace.sh`（应用关闭时跑）。
- 比 git 是否同步**必须用 `git hash-object` 比 blob 哈希**：本仓
  `core.autocrlf=true`，`git show` 会把 LF 转 CRLF（文本比较必误报），
  且 execFileSync 默认 maxBuffer 1MB 会被 2.5MB 的 .elecproj 撑爆（ENOBUFS）。
- 存量坑：verify-demo-project*.js 的 `stripCs` 必须**先剥行注释再剥块注释**——
  VM 注释里的 `/electrical/*` 曾被当块注释开头吞掉 12 万字符真代码。

## ChatModule / Agent 三条铁律（2026-10-19）

- **Prism 视图代码后构造函数里 DataContext 必为 null**：任何
  `if (DataContext is XxxViewModel vm)` 的订阅（CollectionChanged/事件）都是死代码。
  必须挂 `Loaded` + `DataContextChanged`，`Unloaded` 解绑；VM 侧对"内容原地增长"
  （流式刷新）要发显式事件（ScrollToBottomRequested），CollectionChanged 覆盖不到。
  `ScrollToEnd()` 前必须 `UpdateLayout()`，否則 ExtentHeight 是旧值=停在"旧底部"。
- **AgentFactory 失败绝不伪装就绪**：`finally { _isInitialized = true; }` 会让
  MCP/RAG 中途失败的工厂"假装就绪"，随后 BuildInTools.Init 没跑 → 静态 _appContext
  为 null → 模型调 GetActiveToolsList NRE。Init（纯存引用）必须提到初始化最前；
  失败保持 false + RebuildAgent 自愈重试；InitializeAsync 加 SemaphoreSlim 并发闸。
- **流式接口扩展参数只能追加在末尾且给默认值**：`SendStreamingAsync` 的
  `Action<string>? onReasoning = null` 放最后，verify-tool-approval 等按位传参的
  调用方才能不破。改 AgentService 方法签名/名字前先 grep verify-*/Program.cs 的
  源码文本守卫（如 C4 段尾标记）。
- **本环境显示层会转义 think 标签字面量**（two tags wrapping "think" with angle brackets）：Read/grep 看到的可能是假的，
  核对用 `python repr()`/ord 码；用 python 脚本改写含此类字面量的文件最稳。
  python 写文件 `newline=''` 会产出 LF，改完必须字节级核对行尾（仓库 CRLF）。

## 默认 skill 的官方落地路径（2026-10-19）

- **仓库源 = `src/Agent/Templates/DefaultSkills/<name>/`**（SKILL.md + scripts/ +
  references/，frontmatter 惯例：name/description/license/compatibility；目录名必须
  与 frontmatter name 一致）。构建自动打进各 bin 的 `Templates/DefaultSkills`；
  `SkillService.EnsureDefaultSkills()` 首次为工作区播种到
  `<工作区>/Templates/SkillTemplates`，**已存在不覆盖**。要立即生效需手工同步
  工作区副本。另：运行态 SkillTemplates 是 agent 自建技能的家（electrical-schematic-gen
  就在那，agent_created: true）——持久化默认技能别只放那里。
- **电气侧现有技能（三个都已是官方 DefaultSkills）**：electrical-schematic-gen（生成，
  2026-10-19 从工作区自建转正）、plc-program（PLC 生成）、schematic-audit（审图）。
  审图规则库与产品
  `ElectricalModule/Resources/Prompts/{audit_rules.json,postrule.md}` 同源，产品更新需同步。
  ★ 技能里别写死机器路径：仓库根用 `STUDIO_REPO` / 向上找 `TestStudio.slnx` 探测；
  出图页是 `file:///<repo>/src/TestStudio/wwwroot/Electrical/index.html`（headless
  Chrome/Edge + CDP，**不用启动产品**）；`http://127.0.0.1:5567/` 只是只读 viewer。
  ★ `EnsureDefaultSkills` 只在工作区目录不存在时播种 ⇒ 默认技能的后续更新不会自动
  覆盖已存在的工作区副本，升级要手工同步（或删掉副本让它重播）。

## 技能库（SkillTemplates）三条链路（2026-10-19）

- **Agent 感知**：`SkillLibraryContextProvider` 注入技能库路径+清单+安装入口；
  指纹用 `SessionInjectionTracker("skilllib", root|name|descLen)`，技能集不变不重复注入。
- **安装/卸载**：BuiltinTools.InstallSkill / CreateSkill / UninstallSkill
  （前两者带审批）；统一走 `SkillLibrary` 助手：frontmatter 必填 name/description、
  name 必须 kebab-case 且与目录名一致（防 `..` 穿越）、同名默认拒绝需 overwrite=true。
  装完发 `SkillsChangedEvent` → ChatPanel RebuildAgent 生效。
- **播种链**：`src/Agent/Templates/DefaultSkills/<name>/`（仓库源）→ 构建进 bin →
  `SkillService.EnsureDefaultSkills()` 播种到工作区 SkillTemplates（**已存在不覆盖**，
  官方默认技能被卸载后重启会复活）。agent 自建技能只活在运行态工作区。

## 消息队列与「绕过审批」的正确实现（2026-10-20）

- **消息队列**：`ChatPanelViewModel.MessageQueue`（QueuedMessage）——忙时入队、
  顶部面板展示（编辑=取回输入框需重发 / 删除）、`DrainQueueAsync` 顺序消费；
  停止后不自动续跑；`SendChatCommand` 忙时仍可点（排队）。防重入 `_drainingQueue`。
- **绕过审批必须走中间件层**：`ToolApprovalAgent.AllToolsAutoApprovalRule`
  （`CreateChatAgent(autoApproveAllTools: true)`）——不产生审批请求；
  仅在 ResolveApproval 里返回 true 只覆盖经过我们循环的请求，旁路仍会弹窗。
  切换模式后需 `RebuildAgent` 让中间件规则生效。
- **审批旁路清单**：聊天主路径（SelectedApproval）之外，`OnEditRequest`/`OnCompleteRequest`
  曾硬编码 Default —— 已改为跟随模式；新增流程务必检查是否传了模式。
- **框架源码**：`D:/agent-framework/dotnet`（src 各包 + samples 官方 demo），
  查审批/工具/压缩等行为先看这里，比读 nuget dll 猜准。
