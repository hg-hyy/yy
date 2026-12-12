# 故障排查

按输出症状查表。改完 spec 一定重跑 `draw.mjs`，不要凭猜测交付。

## 1. 静态校验失败（`--dry` 阶段）

| 报错 | 原因 | 修法 |
|---|---|---|
| `重复的节点/边 id` | 手工 id 与自动 id 撞车，或重复调用同一个 `act` | 换显式 id；自动 id 前缀加区分（`prefix:"svc"`） |
| `斜线段: eNN 第k段` | 手工 `via` 点不共线 | 让相邻点共享 x 或 y；或删掉 `via` 改用 `link` |
| `非法坐标: eNN` | 点为 `undefined`/`NaN` | 检查节点是否真的创建成功、`anchor` 的 id 是否存在 |
| `spec 必须返回 Diagram` | 忘了 `return d` / 导出名不对 | `export default function (...) { ... return d; }` |
| `找不到 spec 文件` | 相对路径基于 cwd | 用绝对路径，或先 `cd` 到 spec 所在目录 |

## 2. 渲染失败

| 症状 | 原因 | 修法 |
|---|---|---|
| `找不到 Chrome/Edge` | 未安装或路径非默认 | 设 `CHROME_PATH` 指向 `chrome.exe`/`msedge.exe` |
| `找不到 MindFlow 前端` | 在仓库外运行且自带副本缺失 | `--mindflow <目录>` 或设 `MINDFLOW_DIR` |
| 连接 CDP 超时 | 端口被占用 / 上次 Chrome 未退 | 删掉 `.chrome-profile-mf-*` 临时目录，重跑；必要时换端口重开 |
| `等待 MindFlow 就绪超时` | 前端加载报错（脚本 404/CSP） | 用 `--mindflow` 指向完整前端目录，确认 `index.html` 同级有 `js/`、`x6.min.js` |
| `Object reference chain is too long` | CDP 试图序列化 X6 图对象（脚本问题，不是 spec 问题） | 确认用的是技能自带 `render.mjs` 的 `exec()`；不要把 `graph` 作为表达式返回值 |
| 渲染成功但节点数为 0 | `MF_RESTORE` 前页面初始化未完成 | 保持 `settle ≥300ms`；不要删 `render.mjs` 里的就绪等待 |
| 流程图多一个"中心主题" | 页面空图初始化晚于恢复 | 脚本已在恢复后清理 mind 图元；若仍出现，确认 `mode:"flow"` 且未混入 `kind:"mind"` cell |

## 3. 自动校验非 0

| 输出 | 原因 | 修法 |
|---|---|---|
| `斜线段 N` | 某条边有斜段 | 用 `d.link()`；`via` 折线让相邻点共享坐标；或直接 `d.edge()` 让 `orthoPoints` 修正 |
| `文字出框 N/M` + `出框: id "文本" (xpx,ypx)` | 框太窄/太高、字号大、`lineHeight` 大 | 加宽 10~20%；缩 `fs` 1~2；缩短文案；标题 `h=40,lh=34` |
| `越界 N` | 图元在画布外 | 挪进内容区；或增大 `width/height`；或 `autoSize:true` |
| `JS 错误 N` | 前端运行时异常 | 看错误文本；常见是 cell attrs 类型不对（如 `points` 写成数组） |
| `自动缩字: … → 仍有出框` | 框小到缩字也放不下 | 必须加宽或改文案，不要只靠缩字 |

### 出框定位技巧

- 报 `a003_t`：活动标题；加宽活动盒或缩短标题。
- 报 `b021_t`：横向条标题；条高 36、字号 11，长标题容易横向溢出。
- 报 `n2`：通用标签；检查 `label()` 的 `w/h` 与 `fs` 是否匹配。
- 报 `title`：标题行高；用 `h:40, lh:34`。

## 4. 视觉问题（校验为 0 但不好看）

| 症状 | 原因 | 修法 |
|---|---|---|
| 连线穿框/穿胶囊 | 端口落点被其他图元挡住 | 换 `fromSide/toSide`；用 `fromFrac/toFrac` 错开；或让线从外侧绕 |
| 连线贴边 | 端点正好落在框边或两条线重合 | 端点留 16px 出线桩（默认 `stub:16`）；平行线错开 4~6px |
| 箭头指向错误 | 端口顺序与行进方向相反 | 交换 `from/to`，或显式指定 `fromSide/toSide` |
| 文字压线 | 标签 z 序低于线或位置重叠 | 标签 `z:30+`；把标签移出连线路径 |
| 留白失衡 | 内容集中在一侧 | 调整层/列 x；让主链路居中，外部系统靠右 |
| 泳道标题竖排难看 | 泳道名较短但仍竖排 | 设 `verticalHeaders:false`，或加宽 `headerW` |
| 思维导图很挤 | 分支过多/文字过长 | 拆一级分支；缩短节点文案；`--padding 100` 加大留白 |

## 5. 重开校验

| 输出 | 含义 | 处理 |
|---|---|---|
| `几何问题 0` + `重开稳定` | 通过 | 交付 |
| `节点位移 flow >0.5px` | 保存/重开坐标不一致 | 通常是手改了 JSON；重新用 `draw.mjs` 生成 |
| `节点位移 mind ≤3px` | 字形重测噪声 | 属正常，已内置容差 |
| `节点位移 mind >3px` | 布局参数或父级关系被改 | 检查 `parentId`/`side`/`branch` 是否成环或断链 |
| `连线端点/折点变化` | 保存的边没有用 `flowStraight` 或顶点顺序丢失 | 用 builder 的 `edge()` 生成，别手写 connector |
| `丢失节点` | `data.kind` 不匹配当前模式被隐藏 | flow 图所有图元 `kind:"flow"`；mind 图 `kind:"mind"` |

## 6. 活动拖动散架

现象：编辑器里拖活动盒，编号条/标题/胶囊不跟着走。

- 根因：id 不符合 `root` / `root_num` / `root_t` / `tag_root` / `rv_root` 约定。
- 修法：用 `act()`/`bar()`/`vbar()`/`ioBox()`/`gateTag()`/`reviewTag()` 生成，不要手拼 id。
- 自检：`data.kind` 必须是 `"flow"`（`flowGroupOf` 会校验根的 kind）。

## 6.5 拖动图形后连线不跟随（编辑器 / 浏览器壳）

现象：拖一个框，连着它的绝对边不动、或整条线歪掉/打弯。

- 根因：`.mindflow.json` 的 `mfDoc` 不存拓扑，边端点是纯 `{x,y}` 绝对坐标，X6 不会自动跟着节点走。
- 实现：`3.flowchart.js` 在运行时按「端点落在哪个框的边附近（垂距 ≤ 8px）」建立 `edgeId → {s,t}` 归属表；拖动结束、`fromJSON` 恢复、自动布局后各重算一次。
- 语义：被拖图形的绑住端点按原 `side/frac` 重新锚回框边；没被拖的那端**不重锚**；折点按前半/后半随两端平移；整链重新正交化，所以拖完仍零斜线段。
- 边界：归属只在拖动/恢复时算，**加载时绝不改写几何** —— 所以「重开稳定：几何零漂移」这条不受影响。
- 兜底：端点本来就没贴在框边上（悬空线）就不参与跟随，这是设计而非 bug；版面大幅挪动后认错了，点功能区「流程布局 → 重绑连线」（`MF_BIND_FLOW_EDGES()`）重算归属，只改归属不改线形。
- 自检：`MF_FLOW_BIND_STATS()` 返回 `{bound, total}`；`bound < total` 说明有悬空端点。
- 对齐参考线：`1.core.js` 装配了 `X6.Snapline`（`anchor:true`、`tolerance:8`，仅 flow 模式启用）。坑在于本 min 包里**没有 `setEnabled`**，构造后必须用 `toggleEnabled(on)`，否则 `options.enabled` 一直是 false、容器都不建，线永远画不出来。

## 6.6 浏览器壳里"看起来只读"

- `index.html?view=1` 的壳**不加只读锁**（2026-11-02 起）：功能区、拖拽、双击改字、Ctrl+S 全都和产品一致。
- 若确实拖不动：先看 `MF_VIEWER_STATUS().editable / ribbonVisible`，两者都 true 才谈别的；再核对 `runtime/MindFlow` 是否落后于产品 `wwwroot/MindFlow`。
- 存档带 `ribbonCollapsed:true` 时功能区是收起的，壳会在载入后自动展开；用户自己按过 ⌃ 之后本会话不再插手。

## 6.7 文档页签栏（多图同开）

页签层在 `js/13.doctabs.js`，只挂在产品核心的几个钩子上，**不改 `.mindflow.json` 格式、不碰渲染管线**。页签身份 = `mfDoc.id`。

| 症状 | 原因 | 修法 |
|---|---|---|
| 页签栏不显示 | `#doc-tabs` / `js/13.doctabs.js` 没进 `index.html`，或 `?v=` 与 `MF_ASSETS_VERSION` 没成对 bump | 补 script 标签并同步版本号；自检 `MF_TABS_STATUS()` 是否存在 |
| 切页签后内容还是上一张 | 换血前没 `store()`：`MF_SERIALIZE` 的过滤按 `data.kind`（`flow` / `flow-edge` / `mind*`），kind 写错的 cell 会被静默丢弃 | 外来文档的 cell 必须用合法 kind；页签层收档走 `MF_TABS_CAPTURE` |
| 关掉页签没弹确认 | 该页签没标脏：只有真实编辑路径（拖动、连线、改字）会 `MF_TAB_MARK_DIRTY`，脚本里 `node.setPosition()` 不触发 `node:moved` | 无头验证要用 CDP 真实拖拽，别用 API 挪节点 |
| Ctrl+Z 把刚打开的整张图撤没 | 载入点之前留了撤销项 | `MF_TABS_ON_RESTORE` 在接管 / 新开区块里 `giveHist(null)`，载入即历史零点 |
| 撤销 / 重做时冒出个新页签 | 旧快照的 `mfDoc.id` 与当前页签不同，被当成外来文档 | 核心 `undo`/`redo` 已被包进 `swapping`，归位逻辑会跳过 |
| 页签标题串成别人的 | `refreshCounts → MF_TAB_SYNC` 跑在页签归位之前 | `MF_TAB_SYNC` 已加 `swapping / pendingHostId / doc.id !== t.id` 三道拦网 |

宿主 `loadDoc`（含 `POST /mindflow/import`）与看图壳导入都经 `restoreGraph` 归位：同 id 回到原页签，新 id 另开一页签，空白页签会被外来文档接管而不额外占位。

## 7. VSDX / SVG 导出（Visio）

VSDX 核心在前端 `js/14.vsdx.js`（`window.MF_VSDX`，OPC/ZIP + Visio 2012 XML，不依赖 Visio 或 draw.io）；`scripts/lib/vsdx.mjs` 只是把它读进 Node 的壳，产品 ribbon「文件 · 导出」组的 Visio 按钮走同一个入口。
Visio 内部单位是**英寸**，一切坐标都要 `px / 96`；这是本节大多数坑的根源。

| 症状 | 原因 | 修法 |
|---|---|---|
| Visio 打开弹"修复" | `js/14.vsdx.js` 里的 `TEMPLATE_XML`（样式表 0~6）被截断或改动 | 还原内联模板；不要手写精简版 document.xml，也不要把它拆回旁路文件（`file://` 下 fetch 不到） |
| 浏览器 / 看图壳里点「Visio」导出报「读不到模板」 | 内联模板被拆成旁路 `vsdx-document.xml` 后 `file://` 取不到 | 用 `js/14.vsdx.js` 内联的 `TEMPLATE_XML`；Node 侧由壳把 `api.TEMPLATE_XML` 透传 |
| Visio 打开后图形放大 96 倍 / 只看到一个角 | Geometry 行的 `X`/`Y` 写了 px 而不是英寸 | `geometryRect` / `geometryPolygon` 一律传 `inch()` 后的值 |
| Visio 里形状位置整体上下颠倒 | Y 轴方向没翻转 | 节点 `y = inch(pageHpx - (c.y - origin.y + pad) - h)`；连线端点同样先翻再 `inch()` |
| 打开正常但 `Page.Export` PNG 抛异常 | 某个形状几何越界（见第 2 行），页面导出尺寸过大 | 逐形状二分：单节点 vsdx 逐个导出，定位到肇事形状再查单位 |
| EMF 导出成功但栅格化后内容缩在角落 | Visio 的 EMF `rclFrame` 与实际尺寸不成比例 | 别用 EMF 做视觉校验，改用 `Page.Export` PNG；或按内容包围盒指定目标尺寸 |
| 连线在 Visio 里拖动框不跟随 | 折线被拆成独立 1-D 段，没有 `<Connects>` 粘连 | 属已知限制；改完 JSON 重新导出，或在 Visio 里手工粘连 |
| 文字在 Visio 里偏小/字体不对 | `Size` 单元格写成 px | Character 的 `Size` 用 `inch(fs)`（Visio 字号单位是英寸） |
| PowerShell 脚本读不到中文文件名 | UTF-8 无 BOM 的 `.ps1` 被 PS5 当 ANSI | 校验时先 `cp` 成 ASCII 文件名，脚本内容全 ASCII |

自检命令（有 Visio 时才需要）：

```powershell
$app = New-Object -ComObject Visio.Application; $app.Visible = $false
$doc = $app.Documents.Open("C:\path\图名.vsdx")
$doc.Pages.Item(1).Shapes.Count          # 应等于导出的形状数
$doc.Pages.Item(1).Export("C:\path\check.png")
$doc.Close(); $app.Quit()
```

## 8. 排查顺序（省时间）

1. `--dry`：先排除 id/斜线/坐标。
2. 单图元最小化：删到只剩标题 + 两个框 + 一条线，确认能渲染。
3. 逐步加回：每次只加一层/一组，定位是哪一步引入问题。
4. 对照模板：把出问题的段替换成 `templates/` 里的同款写法。
5. 看 PNG：Read 工具打开图，别只看日志。
6. VSDX 异常：先查单位（px vs 英寸）→ 再查 PageSheet 归属（只在 `pages.xml`）→ 再查内联模板是否完整 → 最后逐形状二分定位。产品按钮与技能 CLI 结果不一致时，先确认两边用的是同一份 `js/14.vsdx.js`（`diff` 产品 `wwwroot/MindFlow/js` 与 `runtime/MindFlow/js`）。
