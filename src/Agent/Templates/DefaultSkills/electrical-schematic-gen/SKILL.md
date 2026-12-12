---
name: electrical-schematic-gen
version: 1.0.0
description: 生成 EPLAN 级电气原理图工程（.elecproj），产物与 TestStudio 手工绘图同源、可直接打开编辑。当用户用自然语言描述电气需求——如"电机正反转控制"、"星三角启动"、"PLC 控制柜原理图"、"380V 配电系统图"、"控制回路接线图"——并要求出原理图/电路图/电气图/接线图时使用本技能。它编码了 TestStudio 电气模块的全链路生成能力：蓝图坐标设计 → 静态同轴预检 → 真 Chrome CDP 逐页生成 → 导线铁律断言 → 审图探针 → 交付。触发词：原理图、电路图、电气图、接线图、EPLAN、电机控制、正反转、星三角、配电、控制回路、主回路、原理图工程、schematic、wiring diagram、motor control。
agent_created: true
license: MIT
compatibility: 需要 node ≥ 18 与 Chromium 内核浏览器（Chrome 或 Edge，脚本自动探测，可用 EDGE_PATH 覆盖）。★ 完全自包含：蓝本 / 报表引擎 / 前端渲染页 / 符号真源 / 探针全部在 skill 的 runtime/ 目录，任意机器整目录拷贝即用，不依赖 TestStudio 仓库、不查找本机源码。生成过程用 file:// 直开 runtime/Electrical/index.html + CDP，不需要启动 TestStudio；只有最后一步 deliver-to-studio.mjs 才需要产品运行（127.0.0.1:5567）。
---

# 电气原理图工程生成（EPLAN 级 · 导线铁律合规）

> **自包含声明（2026-10-23）**：本 skill 的所有运行时资产都在 `runtime/` 目录内——
> 蓝本 `blueprint.mjs`、报表引擎 `report-engine.mjs`、注入器 `page-builder-inject.js`、
> 前端渲染页 `Electrical/`（index.html + x6/dagre + js/1..16）、审图探针、契约套件。
> **不需要 TestStudio 仓库，不要去找本机源码**；换机器只需整目录拷贝本 skill。

## ⚡ 读取约定（2026-10-23 新增，必看）

1. **先读同目录 `QUICKSTART.md`（≤50 行）**：三条命令就能出图。**不要**先通读本文件。
2. 本文件是**索引**：只有 QUICKSTART 报错时，才按它末尾的「报错 → 查哪节」表，读 `references/` 的**指定一节**。
3. **禁止反复分段读取**：`Get-Content` / `Select-Object -Skip` 的输出会被截断，会造成无限重读、拿不到结论。
   用产品 AI 读本技能的正确写法：`read_file(category="SkillTemplates", path="electrical-schematic-gen/QUICKSTART.md")`。
4. 需要某符号的尺寸/端口时，**不要翻文档**，直接 `node runtime/dump-symbols.mjs <符号名>`（离线打印）。
5. **读不全 ≠ 文档有问题**：read_file 单次有显示上限，返回信息会给出 `offset=N`，续读时传 `offset=N` 即可，
   不要原样重复同一调用、不要改用 shell 分段读。

## 用途
把一句自然语言需求（"三相电机正反转控制，带自锁互锁和指示"）变成一份**完整的 .elecproj 工程**：多线原理图 + 工程报表 + 安装布置 + 系统拓扑，全部导线满足铁律、无穿元件/共线/悬空，可在 TestStudio 里直接打开继续编辑。

## 何时使用
- 用户要求"画/生成/做"原理图、电路图、电气图、接线图、控制系统图
- 用户给了器件清单或控制要求（启动/停止/正反转/星三角/联锁/保护/指示）
- 需要给 TestStudio 电气模块造演示工程或模板工程

## 十二条不可违反的铁律（2026-10-17 立律；2026-10-18 系统图标识；2026-10-24 末端收口/元件标注/交付物唯一性/回复禁源码/绘制前交底/端口朝向；2026-10-26 图纸类型↔电缆符号互斥）

**适用范围**：第 1~4 条只约束**电气原理图（schematic）**；系统电缆连接图（system）整体豁免对齐类规则（见第 6 条）。

1. **两端端口严格同 x 或同 y（容差 0.75），且只通过端口连接**——不对齐 ⇒ 导线自动删除；悬空端删除（2026-10-26 用户定版：原第 1/3 条合并）
2. **同轴端口之间必须是直线**，任何折点一律清除
3. **改变走向只能靠** T 节点 / 拐角 / 条线 / 十字接头 / 连接分线器（导线自身永不出折）
4. **系统拓扑页每根电缆必须挂电缆标识**：蓝图 `w(..., spec, usage)` 给出规格与用途，图面渲染为 `W<编号>: <规格> (<用途>)`；规格取产品预设清单 `BuildCommonCablePresets()` 写法（`5*10mm² (AC380V主电源)`…）。只给 wireNumber = 只有线号码 = 标识缺失（用户报障"系统电缆图没有电缆标识"的根因）。
5. **系统电缆连接图的电缆允许正交弯折，但必须使用拐点（Corner）——严禁导线自身弯折（2026-10-26 用户定版）**：
   电缆两端天然不对齐时可以 L/Z 形走线，但换向**只能靠中间落 Corner**（拆成两段各自同轴的直线），
   edge 自身永不弯折（manhattan 归一会降级 + 路由器重算 ⇒ 绕路不可控）。底线仍是不悬空 + 无斜线。
   判据 `window.wireIronApplies()`（前端单一真源）；蓝图用 `wL()` helper（自动拆 Corner + 两段边）。
6. **母排末端收口三态（2026-10-24 用户新增）**：母排/干线的最后一段按「该电位是否还有后续页」决定收口——
   - **有后续页继续使用** → 末端接 `InterruptionPoint`（IP），靠页间同名标签延续；
   - **本页已是最后使用页** → 末端**必须用 Corner 拐点闭合**（末分支直接挂 Corner 的 2 号口，不再摆 T 节点）；
   - ★ **禁止**「最后一个分支用 TNode 分接 + 末端再挂 IP」：IP 语义是跨页，无后续页时挂 IP 既多一个假跨页符号、又会让母线末端悬空（用户实测图面出现"T 节点 + 竖线 + 末端短段"的错误形态）。
7. **元件只标「位号 + 规格型号」，回路功能用独立文本放在元件下方（2026-10-24 用户新增）**：
   - 符号 `label` = 位号（`SB1` / `HL1` / `QF1` / `PSU1`）；`attributes` 只放**规格类**字段（型号、额定电流、输出电压、通道数、极数…）；
   - 回路功能（启动 / 停止 / 南北红灯 / 夜间黄闪…）**不写进符号属性**，用 `TextNote` 放在元件**正下方**；
   - 反例：`{ 功能: "南北红灯", 颜色: "红色" }` 塞进符号 attributes ⇒ 图面标签变成「HL1 南北红灯 红色」，噪声压过位号（用户实测截图）。
   - 细则与示例见 `references/element-labeling.md`。
8. **交付物唯一性（2026-10-24 用户新增）**：本技能唯一合法交付物是 **`.elecproj` 工程文件**（`runtime/blueprint.mjs` 管线产物，且三道验证全绿）。
   - ✗ **禁止用 `CreateFile` 写 `.md` / `.txt` / `.docx` 冒充图纸**——设计说明不是图纸工程：产品里打不开、不能编辑、出不了 BOM/端子表。
   - ✗ **禁止"文档降级"**：管线跑不通时（node 缺失 / 浏览器缺失 / 命令超时 / 工具调用失败）**不许**改输出替代文档充数，必须如实报错：卡在第几步、执行的命令、报错原文、修复建议。
   - ✓ `.md` 只能作为**附加说明**（可选），且必须发生在 `.elecproj` 交付之后；命名 `<工程名>-设计说明.md`，不与工程同名。
   - ✓ **交付前自检**：后缀 `.elecproj` + 体积 > 100KB + 页数 ≥ 3 + `check-coords` 0 不同轴 + `--diag` 0 异常 + 审图探针全 0。任一不满足 = 未交付。
   - 反例（用户实测）：只交了「11 章设计文档 .md」，`ElectricalDesign` 目录里一个 `.elecproj` 都没有。
   - ★★ **电气文件只允许落在两个目录，禁止第三个（2026-10-24 用户最终定版）**：

     | 目录 | 放什么 | 谁写 |
     |---|---|---|
     | `<产品数据根>/ElectricalProjects/<工程名>/` | **内置演示工程 / 模板**（`<工程名>.elecproj` + `<工程名>.json`） | 产品自带，**AI 不往这里写用户图纸** |
     | `<工作区>/<产品>/<版本>/ElectricalDesign/` | **除内置演示以外的一切电气产物** | AI 交付的唯一目标 |

     · `ElectricalDesign` 在**产品左侧项目树可见**；`.elecproj` **双击由电气工作台直接打开**，也可经 Web 查看器导入打开；
       `.svg` **双击由 htmview（内置 WebView）打开** —— 所以预览图放这里是有意义的（不开应用也能看图）。
     · `ElectricalDesign` 里放：`.elecproj`（工程）、`-设计说明.md`、I/O 表、**PLC 程序**（SCL/梯形图/io-list.json）、
       预览 `.svg/.png`。统一前缀命名：`<工程名>.elecproj` / `<工程名>-设计说明.md` / `<工程名>-<页名>.svg`。
     · ★ **每个项目一个文件夹（2026-10-24 用户要求）**：`ElectricalDesign/<项目名>/` 下放该项目的全部产物
       （工程、说明、PLC 程序、预览）。目录根不再平铺散文件——`ElectricalDesign/十字路口红绿灯/…`。
       左侧项目树按文件夹两级展示，双击 `.elecproj` / `.svg` 直接打开。（多项目并存时互不干扰）
     · **预览只能由 `node build-xxx.mjs --preview` 从 .elecproj 渲染产生**；严禁手写 SVG/HTML 充当图纸。
     · ✗ **禁止第三个目录**：`out/`、`.workbuddy/output/`、`<exe>` 根、临时目录**都不是交付地**（仅为中间产物区，
       生成后可清理）；也不得在 `ElectricalProjects` 下新增用户工程目录。
     · ✗ 不得把内置演示工程复制进 `ElectricalDesign`（演示归 `ElectricalProjects`，用户图纸归 `ElectricalDesign`）。
9. **禁止在回复正文输出图纸源码（2026-10-24 用户新增 · 第 4 次同类报障）**：
   - ✗ 不许在聊天回复里贴 `<svg ...>`、HTML、JointJS cells JSON、ASCII 电路图、用 Markdown 表格"画"电路。
   - ✗ 不许把 SVG/HTML 文本当"交付内容"输出（用户实测：AI 直接把 1122×794 的 SVG 源码贴进聊天，一个文件都没生成）。
   - ✓ 图纸只有一条出路：**写进文件**（`.elecproj` 由管线产生；预览由 `--preview` 产生），然后在回复里给**路径**。
   - ✓ 若工具不可用（无法执行命令/无法写文件）：**立即如实报错**「当前无法执行管线：<原因>」并给出下一步，
     不许用贴源码来"看起来完成"。

10. **绘制前必须与用户交底、确认清单（2026-10-24 用户定版 · 按图直画翻车后立）**：
   - ✗ **不许照着截图 / PDF / 照片直接开画**——图片是"渲染结果"（有损、有歧义、缺语义），
     照着猜必然丢信息。实测翻车：6 个电磁阀画成 3 阀 + 3 声光；检修插座画成日光灯还错标"吊扇"；
     ACB/BCB 大箱被画成和接线盒一样大；8 条走线绕路——全部源于跳过"整理-确认"环节。
   - ✓ **收到"按这张图绘制"类需求**：先把图整理成**结构化清单**，交用户确认后才生成蓝图。
     清单四要素：① **箱体清单**（型号 / 箱型键 / **尺寸** / 数量——大箱必须显式 `width/height`，
     `n(id,"Sys_Cabinet",x,y,label,null,{cabinetType:"ACB", width:420, height:120})`，别用默认 220×76 一把尺）
     ② **设备清单**（符号类型 / 位号 / 数量，逐个数字符，不靠目测）③ **电缆清单**（两端 / 规格 / 用途）
     ④ **大致布局**（分几层 / 每层放什么）。
   - ✓ **用户已给文字方案/清单**：也要先"回读确认"——把自己的理解（数量、类型、尺寸、规格）
     复述一遍请用户纠正，再进管线。
   - ✓ 例外：用户明确说"你先画一版给我看"时可先出 v0，但**回复里必须列出"我做了哪些假设"**，
     并提示用户按清单逐项核对。
   - ★ 为什么文字方案成功率高：skill 整条管线（check-coords → diag → 铁律终检）吃的是结构化意图；
     文字蓝图（15 页蓝本）实测 0 异常 / 0 铁律，按图直画实测 4 类错误 + 8 条告警。

⇒ 画法只有一种合法形态：**每条边两端端口严格同 x 或同 y；所有换向由 Corner/TNode/Terminal 完成**。
★ **2026-10-31 用户定版（两条新规）**：
  · **禁用 Wire_Jumper 导线跨接**——同电位分接一律 TNode（四向：bottom/left/**top 向上**/right，
    载图方向水合已补齐），异电位需要穿越时改布局避开（错层/错列），不许裸交叉；
  · **母线末端一律 Corner 收口**（末分支挂 Corner 的 2 号口），末端不再挂出线 IP——
    跨页衔接只在进线侧放 IP（详见 wire-iron-rules.md 模式 B-1 / 模式 C）。
★ **2026-10-24 用户定版：系统电缆连接图同样执行此律**——电缆没有分支、只会改向，用拐点完全满足：
  · 电缆要转向 ⇒ 中间落一个 `Corner`，拆成两段同轴直线，**edge 本身永不弯折**；
  · 蓝图用 helper `wL(fromId, fromPort, toId, toPort, wireNumber, cx, cy, { fromSide, toSide, spec, usage })`
    （返回 `{nodes:[Corner], edges:[两段边]}`，在 PAGES 里 spread），`fromSide/toSide` = 来源/目标相对拐角的方位
    （top/bottom/left/right）→ 自动推 Corner 朝向；
  · 为什么：edge 弯折会被 loadDiagram 的 manhattan 归一降级 + 路由器重算 ⇒ 绕路/不可控（实测 473 vs 174）；
    Corner 链的每段都是同轴直线 ⇒ 走线完全可控、`len = manh`、不触发绕路铁律。
11. **系统图元件电缆端口必须朝向控制箱（2026-10-24 用户定版）**：
   - 元件的电缆接入端口（`cableIn` / `IN+` 等）必须**朝向为它供电/发信号的控制箱**：
     · 元件在箱体**下方** → 用顶口（多数符号默认）✓；
     · 元件在箱体**上方** → **旋转元件 180°**（让端口朝上；或改用有底口的符号）；
     · 元件在箱体**侧面** → 端口朝该侧。
   - 判定：端口法线方向 vs「元件→箱」方向，夹角 >90° 即旋转。布局算法
     `scripts/layout.mjs` 的 `orientPorts()` 自动做这件事（返回 `rotate:true` 的元件清单）。
   - 违背后果：电缆从元件"背面"接入——视觉上线穿元件或贴边，工程上不合规。

  · ⚠ **当前产品环境尚未支持（2026-10-24 实测后回滚）**：`CORNER_DIRECTIONS` 的 per-dir 端口**没有被水合使用**
    （四种 dir 端口全是默认 top/right），而 2a 又会 `rotateCorner` 旋转一次 ⇒ 两者职责冲突：
    改水合会让 15 页蓝本原理图页 33 条违规（原理图依赖"2a 旋转"这条老路），撤 2a 旋转又让图形/端口不一致。
    ⇒ **系统图 Corner 链需产品侧先统一"端口由水合按 direction 设置 + 2a 不再旋 Corner"才能启用**；
    在那之前系统图电缆仍走既有方式（同轴直线优先，L 形接受绕路告警并在 build 脚本层放行）。
    `wL()` helper 与对照表已就绪，产品侧修复后即可直接用。
★ **改了产品前端（`src/TestStudio/wwwroot/Electrical`）必须跑 `node src/Agent/build/sync-runtime.mjs`**（仓库根执行，可加 `--check` 只对比）—— skill 的 `runtime/Electrical` 是派生拷贝，不同步就会出现"两份行为不一致"（2026-10-24 实测漂移过一次：wwwroot=25 / runtime=42）。构建 Agent 项目时也会自动跑一次。

合规模式（母排/分支/下绕/换相/跨接/末端收口）见 `references/wire-iron-rules.md`（第 1~5 节原理图 / 第 7 节系统图两套口径）；元件标注见 `references/element-labeling.md`。

**系统图控制箱（`Sys_Cabinet`）**：蓝图用 `cabinetType: "<箱型键>"`（推荐，自动改名 + 隐藏固定口 + 套格兰头预设）
或 `glands: {top,bottom,left,right}` 声明进线口；13 种箱型表、连线禁忌（不要连被隐藏的 C1..C9）见
`references/system-cabinet-gland.md`。⚠ 该能力产品前端早已实现，此前 skill 未记载（2026-10-24 补齐）。

12. **图纸类型 ↔ 电缆符号双向互斥 + 电缆定义的位置（2026-10-26 用户定版，两次报障）**：
   - **原理图导线只用线号（wireNumber）**——严禁任何"电缆标记"形态：
     ① 禁放 `Cable_Marker` 符号；② 导线 data 禁带 `cableSpec/cableUsage/isIndustrialCable`
     （带了会被渲染成电缆标记，用户报障"原理图使用的是电缆标记，全部改为线号"）。
   - **原理图表达电缆只能用 `Cable_Definition_Line`（电缆定义线）**；`Cable_Marker` 仅限系统图。
   - **电缆定义的位置**：在**控制柜与外部（现场设备）连接处**插入；
     **必须用端子（Terminal）连接电缆**，**电缆定义必须在端子和现场设备之间**
     （拓扑：柜内 → 端子 → 电缆定义 → 现场设备）。
   - 判据四处：`placeCableMarker` 前端拦截；inject 构建期**清理执行器**（schematic 页出口清
     cableSpec/cableUsage）；`__demoCheckIronRules` 断言（导线禁电缆数据 / 含现场设备必须有
     Cable_Definition_Line + Terminal）；`verify-electrical-ui-contract` 静态守卫。

## 成本决策树（开工前先判断——避免中途崩掉）

本管线是**重流程**：一张可交付的图 ≈ **20+ 次工具调用**（scaffold → 填 PAGES → check-coords → diag → 生成 → 探针 → 交付），
每次 shell 输出都可能很长、可能触发审批。**先判断再动手**：

| 需求与自带蓝本的关系 | 走法 |
|---|---|
| 就是自带蓝本主题（电机正反转）/ 只改名称与少量元件 | **直接改蓝本**（`runtime/blueprint.mjs` 的 PAGES）——最省 |
| 结构相近（换负载 / 多几路同类回路） | scaffold + 复制蓝本同类页，改坐标 |
| 结构全新（如交通灯、配电柜、PLC 综合柜） | scaffold 全流程，**先告知用户**：预计 20+ 步、会被审批打断、需要 10~20 分钟 |

⚠ **环境自检不过就停**：无 node、无 Chrome/Edge、命令持续失败、审批无法通过 → **第 1~2 步就如实报错**，
不要硬撑到上下文耗尽（撑下去的结果一定是退化：贴源码 / 交文档 / 反复重试）。

## 工作流（严格按序，前一步不过不进下一步）

### 1. 需求解析 → 页面规划
- 从需求提取：电位定义（L1/L2/L3/N/PE/DC）、器件清单（含型号）、控制逻辑（启停/联锁/保护/指示）、柜内/现场划分
- 定页集合（参照 15 页蓝本）：封面/目录/BOM/材料/电缆总览/电缆图表（6 张报表）+ N 张原理图 + 安装板/前面板 + 端子报表 + 系统拓扑
- 结构标识符每页都要填：`=高层代号 +位置代号 &文档类型`（如 `=MC+MCB&EFS1`），页号用全局流水号 1..N

### 2. 蓝图设计（坐标级，最容易出错的一步）
- 用 `scripts/scaffold.mjs` 生成 build 脚本骨架（CDP 客户端/铁律注入/报表/关联参考全部预接线），只填 `PAGES`
- 坐标设计三份真源（**不要凭记忆**）：
  - 符号端口 → `references/symbol-ports.md`
  - 版面边界/零交叉纪律 → `references/page-layout.md`
  - 合规画法模式 → `references/wire-iron-rules.md`
- 每个器件先定位端口列，再让导线"同轴直落"；母线分层、末端 Corner 收口；穿越改布局避开（2026-10-31 起禁 Wire_Jumper，分接统一 T 节点）
- 想确认某个符号的尺寸/端口：`node runtime/dump-symbols.mjs <符号名>`（离线打印，不打浏览器）

### 3. 静态预检（Node 侧，免起浏览器——能省 3 轮 CDP 迭代）
```bash
node scripts/check-coords.mjs <build-script.mjs>
```
逐边用 skill 自带符号真源（`runtime/Electrical/js/`）重算两端世界坐标，报"不同轴"即蓝图有坐标错。
**schematic 页必须 0 不同轴才进第 4 步**；system / graphic / table 页按铁律⑥豁免（单独报"另豁免 N 条"）。

### 4. 生成（真 Chrome + CDP）
```bash
node <build-script.mjs> --diag     # 先体检：符号白名单 + 逐页渲染 + 越界/压标题栏/孤儿边 + 铁律 + 报表回填（不出产物）
node <build-script.mjs>            # 正式生成：含铁律终检，不达标不出 .elecproj
node <build-script.mjs> --preview  # 出图目检
```

### 5. 三道验证 + 交付
```bash
node <skill目录>/runtime/verify-contract.js <产物.elecproj>     # 契约套件（照它复制改造）
PROJ_PATH=<产物.elecproj> node <skill目录>/runtime/probe-wire-clearance.mjs   # 审图探针
```
全绿才交付；`present_files` 出示 .elecproj + 三张核心原理图截图。

★ **交付物唯一性（铁律 9）**：交付的那个文件必须是 `.elecproj`（>100KB、≥3 页）。
写 `.md` 设计说明**不算交付**；管线失败时如实报错，不要用文档替代。

### 5b. 产品内复核：电气审查按钮（2026-10-31 新功能）
生成交付后可在产品里二次复核：Ribbon → 电气 → **电气审查** —— 勾选检查项（铁律①②③ / 母排末端收口 /
禁 Wire_Jumper / 电缆互斥与端子 / 扇出 / 悬空端子 / 电位唯一与成对 / 短路 / 方向水合 / 图框 / 越界 /
穿元件等 17 条，判据与 probe-wire-clearance 同口径）→ 开始检查 → 输出问题清单 + 整改建议。
规则引擎在产品前端 `js/17.rulecheck.js`（纯数据、portBase 真源），规则 id 与产品 C# `ElectricalAuditRules` 由契约测试钉死。

### 6. 自动导入产品 Web 画布（生成即上线，★ 默认自动，无需手动）
**产物写盘成功后，build 脚本会自动 POST `/electrical/import` 把工程推进 TestStudio 画布**——
产品左侧「工程页导航器」立即可见、可继续编辑，Web 查看器 `http://127.0.0.1:5567/` 同步可看。
- 默认开启；产品没运行时只打印告警，**不影响生成结果与退出码**（产物照常落盘）。
- 关闭：`--no-import` 或 `STUDIO_AUTO_IMPORT=0`；改地址：`--api http://127.0.0.1:端口` 或 `STUDIO_API`。
- 仅在全页成功时导入（`failed=0`），半成品不会推上画布。
- 需要**手动补导**时（如产品是生成后才启动的）：
```bash
node scripts/deliver-to-studio.mjs <产物.elecproj>            # 导入产品工作区（同名自动换血）
node scripts/deliver-to-studio.mjs --generate "星三角启动控制" --mode multisheet  # 或直接驱动产品内 AI 生成
```
- 产品侧接口（随电气模块自动启动，仅监听 127.0.0.1）：
  `POST /electrical/import`（{path} 或 {json,name}）、`POST /electrical/generate`（{prompt,mode}）、
  `GET /electrical/status`（轮询生成进度）、`GET /electrical/demo`（内置演示）、
  `GET /`（**Web 原理图查看器**：手动导入 .elecproj，浏览器里翻页/缩放查看，还能一键推回产品编辑）。
- 连不上时的处置：确认产品已启动；仍不行则 `netsh http add urlacl url=http://127.0.0.1:5567/ user=Everyone` 后重启产品。
- 用户只想要"看一眼"：把 .elecproj 路径给用户，让 TA 浏览器开 `http://127.0.0.1:5567/` 拖文件进去即可（无需装任何东西）。

## 复用资产
| 资产 | 用途 |
|---|---|
| `scripts/scaffold.mjs` | 生成新 build 脚本骨架（400 行样板代码预接线；`--out` 指定产物目录） |
| `scripts/check-coords.mjs` | 蓝图静态同轴校验（第 3 步） |
| `scripts/layout.mjs` | **系统图布局算法** `planSystemLayout({frame, cabinets, devices, edges})`：箱体尺寸按连接数分档 / 分层定位 / 面积校验（画不下会告警）/ 设备对齐箱底口（电缆竖直同轴无绕路）/ 端口朝向（铁律 12） |
| `scripts/deliver-to-studio.mjs` | 交付进产品：导入 .elecproj / 驱动产品内 AI 生成（第 6 步） |
| `runtime/blueprint.mjs` | **已验证蓝本**（15 页电机正反转，scaffold 的底本，可直接跑） |
| `runtime/report-engine.mjs` | 报表引擎（9 张表单自动回填） |
| `runtime/page-builder-inject.js` | 共享注入器（toPageSpec / writeRefAlignedNode / INJECT_*） |
| `runtime/Electrical/` | 前端渲染运行时（index.html + x6/dagre + js/1..16 符号与交互真源） |
| `runtime/probe-wire-clearance.mjs` | 审图探针（20 类检查） |
| `runtime/verify-contract.js` | 契约套件 |
| `runtime/dump-symbols.mjs` | 离线符号表导出（`node runtime/dump-symbols.mjs <符号名>`） |
| `references/symbol-ports.md` | 符号尺寸/端口坐标/方向表真源速查 |
| `references/wire-iron-rules.md` | 铁律机制 + 6 类合规画法模式 + 常见坑 |
| `references/page-layout.md` | A3 图框几何、可用绘图区、零交叉布局纪律 |
| `references/build-pipeline.md` | 全链路 API/产物 schema/报表/关联参考/排错手册 |
| `references/system-cabinet-gland.md` | **系统图控制箱**：`cabinetType`/`glands` 声明、13 种箱型表、格兰头生成与重排、固定口 C1..C9 隐藏规则、连线禁忌 |
| `references/element-labeling.md` | 元件标注规范（位号+型号，功能用 TextNote 置下方）|
| `references/environment.md` | 环境说明（自包含运行时布局 + 实测基线） |

**skill 目录整份拷贝即用**（含 `runtime/`，约 2.3 MB）：不需要 TestStudio 仓库、
不需要 `C:/TestStudio`、不需要任何源码。产物默认落在运行目录的 `out/`。

## 快速开始（已端到端冒烟验证）
```bash
# 0) 确认整个 skill 目录（含 runtime/）已完整拷贝——本 skill 不依赖任何外部仓库
# 1) 从自带蓝本生成骨架（放任何目录都能跑；--out 指定产物目录，默认 ./out）
node scripts/scaffold.mjs build-star-delta.mjs --name "星三角启动演示（内置）" --no "SD-2026-001"
# 2) 填 PAGES（模板页已注释在骨架里，取消注释即用）
# 3) 静态预检：schematic 页必须 0 不同轴
node scripts/check-coords.mjs build-star-delta.mjs
# 4) 体检 → 正式生成（产物落 ./out/）
node build-star-delta.mjs --diag
node build-star-delta.mjs
node build-star-delta.mjs --preview     # 出图目检
```
验证：7 页含 1 张原理图页的骨架，`--diag` 全绿、铁律 0 违规（2026-10-18 实测）；
2026-10-23 隔离环境（无 TestStudio 源码）复测通过。

## 排错速查
| 症状 | 根因 / 修法 |
|---|---|
| `skill runtime 不完整` / `蓝本缺少锚点` | skill 目录没拷全（常见：只拷了 SKILL.md 或漏了 runtime/Electrical）→ 整目录重新拷贝 |
| `找不到 Chrome / Edge` | 装一个 Chromium 内核浏览器，或用 `EDGE_PATH=<浏览器exe>` 指定 |
| 铁律① 端口不对齐 | 端口列算错：IP 的 out 口在 `x+7.5/y+5`；Wire_Jumper H 通道在 `y+20`；TNode `left` 的 3 号口在 `(x, y+10)` |
| 探针报"穿元件" | 导线穿过非透明节点盒；Ground_Busbar 端口在铜条上(`y+20`)，水平出线必压铜条 ⇒ 先下扎再水平 |
| 探针报"自穿透" | 导线扎进自己端点节点的盒超过 20px（端头 20px 本就会被跳过，再长就超） |
| 电位色断链 | Ground_Busbar / 接触器 / 灯都是电位分界；母排之后的段要显式 `potential:"PE"` 等 |
| 系统图电缆没有标识（只有 "W26" 线号码） | 蓝图 `w()` 没给 `spec`/`usage`：补第 8/9 参（规格取预设清单写法 + 用途），构建期 5b 会走 `setEdgeCableSpec` 挂完整标识；存盘重开由 `loadDiagram` 水合自愈 |
| 系统图端口对不齐连不上/电缆被删 | 铁律只约束原理图：确认前端 `window.CURRENT_SHEET_KIND === "system"`（C# 先 setSheetKind 再下发图纸）；系统图电缆允许正交弯折 |
| 中途改蓝图不生效 | 必须重跑生成脚本；.elecproj 是产物，手改会被下次生成覆盖 |
