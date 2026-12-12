---
name: mindflow-diagram
version: 1.4.0
description: 用一句话或一张参考图绘制任意 MindFlow 图表（泳道图、流程图、系统构成图/架构图、拓扑图、思维导图/脑图），自动完成坐标布局、正交连线路由、真实前端无头渲染、文字出框/斜线/越界校验，并产出可再编辑的 .mindflow.json 与 PNG；需要交付外部软件时用 --svg 出矢量、--vsdx 出 Visio 原生形状（纯 Node 实现，不依赖 draw.io/Visio）；要让人在浏览器里看图甚至直接改图时用 runtime/MindFlow/index.html?view=1 的看图壳（功能区与产品同源、可拖拽编辑）；产物可用本地 API（回环 127.0.0.1:5568 的 /mindflow/import|generate|status）一条命令推回 TestStudio 产品继续编辑或驱动产品内 AI 生成。触发词：画图、画一张、流程图、泳道图、架构图、系统构成图、拓扑图、思维导图、脑图、MindFlow、mindflow、出图、导入 Visio、vsdx、导出矢量图、看图、浏览器打开、浏览器里改图、查看 mindflow.json、导入产品、在产品里编辑、推送到 TestStudio。
---

# MindFlow 图表绘制

一句话调用：`/mindflow-diagram 画一张订单交付泳道图，客户/销售/交付三个角色，三个阶段`。
也可以直接在对话里说"画一张……"，本技能会接管。

把"一句话需求"变成一张能在 TestStudio / MindFlow 里直接打开、编辑的图。

产物：`<名称>.mindflow.json`（可编辑源文件）+ `<名称>.png`（交付截图）；按需再加 `<名称>.svg`（通用矢量）或 `<名称>.vsdx`（Visio 原生形状）。

VSDX 与产品同源：真正的生成器是产品前端 `src/TestStudio/wwwroot/MindFlow/js/14.vsdx.js`（`window.MF_VSDX`），本技能 `scripts/lib/vsdx.mjs` 只是把它读进 Node 的壳。产品 ribbon「文件 · 导出」组里的 Visio 按钮与这里跑的是同一份代码。

## 铁律（违反任意一条都会被校验拦下）

1. **连线只能正交**。所有连线是绝对坐标折线，MindFlow 的 `flowStraight` 原样绘制，每段必须水平或垂直。优先用 `d.link()` 自动路由，不要手写斜线。
2. **渲染必须过真实前端**。不要用 canvas/SVG 自己画图，必须 `draw.mjs` 启动无头 Chrome 加载 MindFlow 渲染。PNG 是前端真实输出。
3. **文字必须量出来**。框宽按字数估算（见下），渲染后检查 `文字出框`，不为 0 就加宽/缩字号/换行。
4. **活动盒整组命名**。活动根 / 编号条 / 标题必须成 `a001`、`a001_num`、`a001_t`；胶囊必须 `tag_<活动id>` / `rv_<活动id>`。否则编辑器拖动会散架。
5. **每张图必须有标题 + 外框**（画布任务允许例外），画布四周留 ≥ 12px。
6. **交付前必须亲眼看 PNG**。自动校验只抓斜线/出框/越界/JS 错误，抓不到重叠、箭头指向错误、留白失衡。
7. **VSDX 只用英寸**。Visio 内部单位是英寸，`px / 96` 后才写进 `PinX/Y`、`Width/Height`、Geometry 行和字号；页面属性只放 `pages.xml`，`page1.xml` 里只留 `<Shapes>`。`visio/document.xml`（样式表 0~6）内联在 `js/14.vsdx.js` 里，不要拆成旁路文件 —— 看图壳与渲染器都跑在 `file://`，旁路文件 fetch 不到。

## 流程

> 下文用 `$SKILL_DIR` 表示技能根目录（即本文件所在目录）。执行前先定位：
> Qoder 用户级：`SKILL_DIR="$HOME/.qoder/skills/mindflow-diagram"`；
> TestStudio 内置：`SKILL_DIR="<工作区>/Templates/SkillTemplates/mindflow-diagram"`。

### 第 1 步：解析一句话

从用户描述里抽出：**图种**、**主体对象**、**层次/阶段/角色**、**关系/流向**、**要强调的异常分支**。缺省值自己补，不要反问；只在"图种完全无法判断"时选最接近的（默认流程图）。

| 用户说法 | 图种 | 模板 |
|---|---|---|
| 泳道、跨部门、角色流程、阶段分工 | 泳道图 | `templates/swimlane.mjs` |
| 流程、步骤、判断、审批、如果…则… | 流程图 | `templates/flowchart.mjs` |
| 系统构成、架构、分层、模块、部署 | 架构图 | `templates/architecture.mjs` |
| 拓扑、组网、接入、上下游、链路 | 架构图（虚线连外部） | `templates/architecture.mjs` |
| 思维导图、脑图、能力地图、大纲 | 思维导图 | `templates/mindmap.mjs` |

> 先读对应模板，照抄结构再改内容。模板就是"能过校验的坐标范式"。

### 第 2 步：写 spec 文件

spec 是一个 `.mjs`，默认导出一个函数，返回 `Diagram`：

```js
// tmp-mindflow-<slug>.mjs  （放在当前工作目录）
export default function ({ Diagram, C }) {
  const d = new Diagram({ title: "图名", width: 1600, height: 900 });
  d.frame(6, 6, 1588, 884);
  d.title("图名");

  // ……图元与连线……

  return d;
}
```

坐标全部是**画布绝对坐标**，原点左上，单位 px。

### 第 3 步：静态校验

```bash
node "$SKILL_DIR/scripts/draw.mjs" tmp-mindflow-<slug>.mjs --dry
```

`--dry` 只做静态体检（重复 id、斜线段、非法坐标）。报错先修 spec，不要进入渲染。

### 第 4 步：渲染 + 自动校验

```bash
node "$SKILL_DIR/scripts/draw.mjs" tmp-mindflow-<slug>.mjs --name "图名"
```

输出必须同时满足：

```
斜线段 0 · 文字出框 0/N · 越界 0 · JS 错误 0
```

任何一项非 0，按 `references/troubleshooting.md` 修，然后重跑。失败时脚本退出码为 1。

用户要 Visio 交付时在同一条命令加 `--vsdx`（要通用矢量加 `--svg`），不要为了导出而改图内容。

### 第 5 步：看图 + 重开校验

1. 用 Read 工具打开生成的 PNG，逐项检查：文字不重叠、箭头不穿框、连线不贴边、留白均衡、标题没被截。
2. 需要交付源文件时跑重开校验：

   ```bash
   node "$SKILL_DIR/scripts/verify.mjs" "docs/mindflow-diagrams/图名.mindflow.json"
   ```

   必须输出 `重开稳定：几何零漂移`（思维导图允许 ≤3px 字形度量噪声）。
3. 出了 VSDX 就要在 Visio 里看一眼：打开不弹修复、形状数对得上、箭头/圆角/文字位置与 PNG 一致。没装 Visio 就跳过，不要谎称验证过。

### 第 6 步：汇报

只报：PNG 路径、JSON 路径（导出过 SVG/VSDX 时一并给出）、图元数量、校验四项数字。不要贴大段代码。

用户表现出"我只是想看看图"（不想装产品、要在别的机器上打开）时，追加一句「网页看图 / 改图」里的打开方式即可，不要为此再产一份图片交付物——那个壳在浏览器里就能直接编辑。反过来，用户说"我要在产品里改"或在跑 TestStudio 时，走「交付进产品编辑」的 import。

## CLI 参考

```
node scripts/draw.mjs <spec.mjs> [选项]

--name <名称>       输出文件名，默认取 spec.title
--out <目录>        输出目录；默认 <cwd>/docs/mindflow-diagrams（无 docs 则 <cwd>/mindflow-out）
--scale <倍数>      PNG 缩放，默认 1.5（宽 >2600 时 1.2）
--padding <px>      autoSize 画布留白，flow 默认 12，mind 默认 70
--settle <ms>       恢复后静置时间，默认 450
--mindflow <目录>   指定 MindFlow 前端目录，覆盖自动探测
--dry               只做静态校验
--svg               同时导出 <名称>.svg（矢量，可导入 Visio / Illustrator / draw.io）
--vsdx              同时导出 <名称>.vsdx（Visio 原生形状，无需 draw.io）
--no-png / --no-json
```

已保存的图可单独补 SVG / VSDX：

```bash
node "$SKILL_DIR/scripts/svg.mjs" "docs/mindflow-diagrams/图名.mindflow.json"
node "$SKILL_DIR/scripts/vsdx.mjs" "docs/mindflow-diagrams/图名.mindflow.json"
```

`vsdx.mjs` 是 Node 壳：核心（OPC/ZIP + Visio 2012 XML）在 `js/14.vsdx.js`，产品按钮与这里共用；壳只补 Node 才有的 `deflateRawSync` 与模板取值。不依赖 Visio、draw.io 或任何 npm 包。`--out` 目录不存在会自动创建。

前端探测顺序：`--mindflow` → 环境变量 `MINDFLOW_DIR` → 从 cwd 向上找 `src/TestStudio/wwwroot/MindFlow` → 技能自带 `runtime/MindFlow`。在 TestStudio 仓库内跑就用仓库里的最新前端；仓库外自动用自带副本。

浏览器探测：`CHROME_PATH` → `EDGE_PATH` → Windows 的 Chrome/Edge 默认路径 → Linux/macOS 常见路径。都找不到时明确告诉用户装 Chrome/Edge 或设 `CHROME_PATH`。

## 导入 Visio

`.mindflow.json` 是 MindFlow 自己的可编辑源文件，Visio 打不开。按需要选一条路：

1. **原生 VSDX（首选）**：绘制时加 `--vsdx`，或对已有图跑 `scripts/vsdx.mjs`；**已经在产品里打开的图**直接用 ribbon「文件 · 导出」组里的 Visio 按钮（同一个生成器，无需回到命令行）。Visio 直接双击打开，每个框/连线都是可编辑的 Visio 形状（填充、描边、圆角、文字、箭头都保留）。
2. **SVG**：加 `--svg` 或跑 `scripts/svg.mjs`（这条目前只有命令行版本，产品里没按钮）；Visio 2016+ `插入 → 图片` 选 SVG，右键"组合 → 取消组合"后改文字线条。适合只要矢量外观、不要形状模型的场景。
3. **PNG**：`插入 → 图片`，只能看不能改。

VSDX 映射规则：矩形/圆角矩形/胶囊 → `Rounding`；判断、平行四边形等多边形 → Geometry 折线；圆 → Ellipse；连线每段 → 1-D 形状（`BeginX/Y`、`EndX/Y`、`EndArrow=4`）。页面按内容包围盒自动定尺寸，1px = 1/96 in。

> 导出的 SVG 是纯 `<text>` + 路径，没有 `foreignObject`，Visio 可直接渲染。
> VSDX 里的连线是按折线点拆成的独立 1-D 段，不粘到形状上；在 Visio 里拖动框不会自动跟随，需要重新导出。
> Visio 打开提示"修复"：一般是 `scripts/lib/vsdx-document.xml` 被截断（样式表 0~6 缺一不可），还原该文件即可。

## 网页看图 / 改图（浏览器直接编辑）

用户想在浏览器里看图、甚至就地改图时，给他这条，不用打包产品：

```bash
# 双击这个入口即可（file:// 下浏览器禁止 fetch，只能用「导入 / 拖放」选文件）
<技能目录>/runtime/MindFlow/viewer.html

# 有静态服务时一步到位，直接把图灌进画布
http://<host>/<路径>/index.html?view=1&url=/<路径>/图名.mindflow.json
```

`viewer.html` 只做一次 `location.replace("index.html?view=1")`；`?view=1` 是套在同一份产品前端（`1.core…13.doctabs` 一字未改）外面的**外壳，不是只读锁**：功能区、拖拽、连线、双击改字、撤销、快捷键全都在，和产品里编辑是同一套交互。顶栏有 导入 / 前后翻页 / 缩放 / 适应 / 100% / 下载 JSON / 送到产品画布，左侧列出本次会话导入的多份文档。

- **文档页签栏**（ribbon 下方，产品与壳同源，见 `js/13.doctabs.js`）：一张画布同时开多份图，页签按 `mfDoc.id` 认，各自带撤销栈与视图位置。双击空白处或点 ＋ 新建；右键出「关闭左侧 / 关闭右侧 / 关闭所有」，有未保存改动时一次确认；标题前的紫点 = 该页签有改动没落盘。
- 导入支持单份 `{cells,mfDoc}`、纯 X6 `{cells}`，以及把它们组成数组一次进多份。
- 保存走产品自己的通道：浏览器里没有宿主，点「保存」/ Ctrl+S 自动退化成下载 `.mindflow.json`。
- 切文档 / 下载 / 推送前壳会把画布现状收回列表项（`MF_SERIALIZE`），推的是**改完的活文档**，不是当初导入的那份文本。
- 不影响产品：URL 不带 `?view=1` 时 `js/12.viewer.js` 直接 return，DOM 与交互与改造前一致。
- 宿主注入用 `window.MF_VIEWER_LOAD(jsonText, 名称)`；无头自检用 `window.MF_VIEWER_STATUS()`（含 `editable` / `ribbonVisible` / `liveNodes`）与 `window.MF_TABS_STATUS()`（含 `ids` / `titles` / `dirty` / `cells`）。
- 存档常带 `ribbonCollapsed:true`（截图更干净），壳会在载入后自动展开功能区，用户自己按过 ⌃ 之后不再插手。

## 交付进产品编辑（本地 API，回环 127.0.0.1:5568）

TestStudio 启动时 Mind 模块会自动起一个只监听回环的 HTTP 服务，把技能产物直接灌进产品里的 MindFlow 工作台，用户接着拖拽改图即可，不用来回导文件：

```bash
# 导入并在画布打开（同 mfDoc.id 回到原页签；不同 id 另开一个页签，不会顶掉手上那张图；path 必须是绝对路径）
curl -s -X POST http://127.0.0.1:5568/mindflow/import \
  -H "Content-Type: application/json" -d '{"path":"C:/abs/图名.mindflow.json"}'
#   内联形态：{"json":"<.mindflow.json 原文>","title":"图名"}

# 画布状态：hostAttached / canvasReady / currentTitle / mode / nodes / statusText
curl -s http://127.0.0.1:5568/mindflow/status

# 驱动产品内 AI 生成（立即 accepted，进度轮询上面的 status）
curl -s -X POST http://127.0.0.1:5568/mindflow/generate \
  -H "Content-Type: application/json" -d '{"prompt":"登录功能测试","mode":"mind"}'   # mode: mind | flow

curl -s http://127.0.0.1:5568/mindflow/capabilities    # 端点清单
```

- `rendered:true` = 前端已回执渲染完成；`rendered:false` 但 `ok:true` = 文件已落进 MindMaps 工作目录，只是工作台没打开或回执超时。
- 只接受含 `mfDoc` 与 `cells` 的 MindFlow 文档，其它 JSON 一律 400。
- 400 的两种正常含义（都是产品前置条件，不是 API 坏了）：报「MindMaps 目录不可用」= 用户还没在产品里选中产品/版本；报「画布未就绪」= 工作台视图已登记但 WebView2 尚未加载完，让用户在前台点开 MindFlow 工作台再重试。
- Windows Git Bash 里 `curl -d '{"path":"中文路径"}'` 的中文会被转码打乱、服务端回「文件不存在」。改投 ASCII 文件名，或改用 `{"json":…,"title":"图名"}` 内联形态（PowerShell 以 UTF-8 字节体提交）。
- 连不上时的处置：确认产品已启动；仍不行则 `netsh http add urlacl url=http://127.0.0.1:5568/ user=Everyone` 后重启产品（端口被占同理，产品日志会写明原因）。
- 用户想「浏览器里看 + 顺手推回产品改」时给他 `http://127.0.0.1:5568/viewer.html`，顶栏会自动多出「送到产品画布」（推当前编辑后的活文档）；file:// 或第三方静态托管下该按钮自动隐藏。
- 交付话术：报完 PNG / JSON 路径后补一句「要改就 `curl -X POST http://127.0.0.1:5568/mindflow/import -d {"path":"…"} ` 直接进产品」。

## Builder API 速查

`Diagram` 构造参数：`title, mode("flow"|"mind"), width, height, bg, autoSize, mindLayout("mindmap"|"logic"|"org"), mindEdgeType("curve"|"straight")`。

| 方法 | 用途 |
|---|---|
| `d.title(text, o)` | 左上标题，默认 26px 粗体，高 40 |
| `d.frame(x,y,w,h,o)` | 外框 |
| `d.note(text,x,y,w,o)` | 底部说明小字 |
| `d.label(x,y,w,h,text,o)` | 任意文字块；`o.align:"left"`, `o.valign:"top"`, `o.color`, `o.fs` |
| `d.node({x,y,w,h,text,fill,stroke,sw,rx,dash,id})` | 通用矩形 |
| `d.shape(kind,text,x,y,{w,h,id,...})` | 流程图图形：`terminator` / `process` / `decision` / `data` / `circle` / `note` |
| `d.act(num,title,x,y,w,{h,id,fs})` | 活动盒＝编号条＋标题，返回 `a<num>` |
| `d.bar(num,title,x,y,w,{h})` | 横向长条，返回 `b<num>` |
| `d.vbar(num,title,x,y,w,h,{titleH})` | 竖向长条（跨泳道） |
| `d.ioBox(title,x,y,w,h,{headerText})` | 带表头的输入/输出盒 |
| `d.pill(text,x,y,{w,h,fill,stroke,id})` | 圆角胶囊（独立放置） |
| `d.gateTag(actId,text,y)` | 活动下方阶段门胶囊，自动命名 `tag_<id>` |
| `d.reviewTag(actId)` | 活动上方"评审"胶囊，自动命名 `rv_<id>` |
| `d.link(from,to,o)` | 正交连线；`o.fromSide/toSide` 取 `"l" "r" "t" "b"`，`o.fromFrac/toFrac` 取 0~1 端口位置，`o.color/width/dash/arrow/via/stub` |
| `d.loop(id,{fromSide,toSide,frac,out})` | 自环 |
| `d.edge(points,o)` | 手工点列折线，自动正交化；`points` 支持 `[x,y]` 或 `{x,y}` |
| `d.chain([a,b,c],o)` | 依次连线 |
| `d.swimlane({x,y,w,headerW,lanes,phases})` | 泳道骨架；返回 `sw.lane(name)`、`sw.phase(i)`、`sw.act/bar/vbar`（自动垂直居中） |
| `d.legend(x,y,items)` | 图例；`items` 元素 `{label,fill,stroke,rx,dash}` 或 `{label,kind:"line",color,dash}` |
| `d.mindmap({root,branches} | "根节点", {rootId})` | 思维导图，布局交给前端 |
| `d.spec()` | 校验并产出渲染 spec（draw.mjs 自动调用） |

`C` 调色板：`ink/sub/faint/line/boxFill/boxStroke/barFill/barStroke/headFill/headStroke/phaseFill/phaseStroke/laneLine/divider/gateFill/gateStroke/gateText/note/bg/green/greenFill/amber/amberFill/blue/blueFill`。

## 坐标与尺寸经验值

- 画布：架构图 1600×900~1000，泳道图 1600×700，流程图 1240×780。超出 2600 宽时 `--scale` 自动降到 1.2。
- 框高：单行 46~56；标题条 15；活动盒标题区 31。
- 字宽估算（Microsoft YaHei）：中文 ≈ `fs`，英文/数字 ≈ `0.55×fs`，空格 ≈ `0.3×fs`；单行框宽 ≥ 文本宽 + 16，需要换行时框宽 ÷ 文本宽 ≥ 2 再考虑。
- 标题 26px 时 `lineHeight` 用 34；正文 `lineHeight ≈ fs × 1.24`。
- 泳道阶段宽之和 = 表体宽；活动盒放在阶段内，左右各留 ≥ 20。
- 文字基线：`label` 默认垂直居中；需要贴顶时用 `valign:"top"`，不要靠调 y 硬凑。

## 写图范式

### 泳道图

```js
const sw = d.swimlane({
  x: 140, y: 96, w: 1430, headerW: 120,
  lanes: [{ name: "客户", h: 120 }, { name: "销售", h: 140 }, { name: "交付", h: 170 }],
  phases: [{ title: "需求分析", w: 470 }, { title: "签约准备", w: 460 }, { title: "交付验收", w: 500 }],
});
const a1 = sw.act("001", "提交需求", "客户", 170, 160);
const a2 = sw.act("002", "需求评审", "销售", 370, 160);
d.reviewTag(a2);
d.link(a1, a2);
```

### 流程图（带判断回环）

```js
const d1 = d.shape("decision", "需求是否明确？", 525, 306, { w: 190, h: 100 });
const p4 = d.shape("process", "补充需求", 180, 328, { w: 170, h: 56 });
d.link(d1, p4, { fromSide: "l", toSide: "r", color: C.amber });
d.link(p4, p1, { fromSide: "l", toSide: "l", via: [[120, 356], [120, 228]], color: C.amber });
d.label(630, 428, 36, 18, "是", { fs: 11, align: "left", color: C.green });
```

### 架构图（分层 + 外部系统）

```js
d.node({ x: 200, y: 96, w: 1000, h: 150, fill: "#F7FAFD", stroke: "#DCE6F2", dash: true, z: 1 });
d.label(214, 106, 200, 20, "用户层", { fs: 12, align: "left", color: C.faint });
d.link(userA, gateway, { toFrac: 0.3, dash: true });
```

### 思维导图

```js
d.mindmap({
  root: "交付能力",
  branches: [
    { text: "需求与规划", children: ["市场洞察", "路线图"] },
    "研发与测试",
  ],
});
```

mind 模式不要设坐标，`MF_LAYOUT_MIND` 会重排；画布按内容自动尺寸。

## 常见修法（详见 references/troubleshooting.md）

| 症状 | 首选修法 |
|---|---|
| 斜线段 > 0 | 改用 `d.link()`；若必须 `via`，让相邻点共享 x 或 y |
| 文字出框 | 加宽框 / 降 `fs` / 缩短文案 / 拆行 |
| 越界 | 挪进画布，或加大 `width/height`，或改 `autoSize:true` |
| 连线穿框 | 换 `fromSide/toSide` 或调 `fromFrac/toFrac` |
| 连线贴边 | 端点用 `frac` 错开，或增加 `stub` |
| 多出"中心主题" | 确认 flow 模式；脚本已自动清理，仍有则报告 |
| PNG 里有工具栏 | 不应出现；`render.mjs` 的 `HIDE_UI` 失效，检查前端 DOM 版本 |
| 产品/浏览器里拖动图形后连线没跟上 | 绝对边端点归属靠坐标判定，点功能区「重绑连线」重算归属（不动线形）；仍不对就是该端点本就没贴在框边上 |
| 用户在浏览器壳里说"改不了 / 只读" | `?view=1` 早就不是只读锁了，核对 `runtime/MindFlow` 是否落后于产品 `wwwroot/MindFlow`（仓库内跑 `node src/Agent/build/sync-runtime.mjs --check` 一目了然） |

## 资源

- `QUICKSTART.md`：三条命令跑通。
- `templates/`：四种图的完整可跑范例，改内容即可复用。
- `references/schema.md`：cell / mfDoc 字段、活动组 id 约定、图形 markup。
- `references/layout.md`：坐标数学、路由规则、泳道算式、文字度量、校验阈值。
- `references/troubleshooting.md`：症状 → 原因 → 修法。
- `scripts/svg.mjs` / `scripts/vsdx.mjs`：从 `.mindflow.json` 单独补出 SVG / Visio 原生 VSDX（VSDX 核心在前端 `js/14.vsdx.js`，与产品「文件 · 导出 → Visio」按钮同源）。
- `runtime/MindFlow/`：前端副本，仓库外使用。
