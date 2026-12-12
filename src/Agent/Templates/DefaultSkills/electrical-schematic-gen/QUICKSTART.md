# 电气原理图生成 · QUICKSTART

> 本文件 **≤ 50 行，一次读完**。详细规范在 SKILL.md / references/，**只在报错时按表查指定一节**。
> `$SKILL` = 本文件所在目录（`scripts/` 与 `runtime/` 都在这里）。

## 🚫 四条红线（先读，违反即失败）

1. **禁止在回复正文里输出图纸源码**——不许贴 `<svg>`、HTML、JSON cells、ASCII 图、Markdown 表格画的电路。
   图纸只能由管线落成文件；你在正文贴代码 = 任务失败。
2. **唯一交付物 = `.elecproj`**（本技能管线产物，>100KB / ≥3 页 / 三道验证全绿），**放进 `ElectricalDesign` 分类**。
   `.svg`/`.png` 只是 `--preview` 从工程渲染出来的**附件**，**不许手写 SVG 充当图纸**；`.md` 只是附加说明。
3. **跑不通就如实报错**——写清「卡在第几步 + 执行的命令 + 报错原文 + 建议」。**禁止降级**（改交文档/贴源码/宣称完成）。
4. **绘制前必须与用户交底、确认清单**——不许照着截图/PDF 直接开画。先把图整理成结构化清单
   （箱体：型号/箱型键/**尺寸**/数量；设备：符号类型/位号/数量；电缆：两端/规格/用途；大致布局），
   **交用户确认后才生成**。用户给文字方案也要先回读确认。例外：用户说"先画一版看看"时可出 v0，
   但必须列出"我做了哪些假设"。（2026-10-24 按图直画翻车：6 阀画成 3 阀+3 声光、插座画成灯、
   大箱画成小箱、8 条走线绕路）

## 1. 生成骨架（只需填 PAGES）
```bash
node $SKILL/scripts/scaffold.mjs build-xxx.mjs --name "工程名" --no "XX-2026-001"
```
打开 `build-xxx.mjs`，把 `PAGES` 换成页面蓝图（每页 `nodes` + `edges`）。
坐标必须查真源（不要凭记忆）：`references/symbol-ports.md`（符号尺寸/端口）、
`references/page-layout.md`（A3 版面边界）、`references/wire-iron-rules.md`（合规画法）。

## 2. 静态预检（必须 0 不同轴才继续）
```bash
node $SKILL/scripts/check-coords.mjs build-xxx.mjs
```

## 3. 体检 → 生成 → 出图
```bash
node build-xxx.mjs --diag      # 不出产物，只报越界/压标题栏/铁律违规
node build-xxx.mjs             # 正式生成 .elecproj（打印绝对路径）
node build-xxx.mjs --preview   # 输出 PNG 供目检
```

## 4. 审图探针（全绿才交付）
```bash
PROJ_PATH=<产物.elecproj> node $SKILL/runtime/probe-wire-clearance.mjs
```

## 5. 交付（★ 默认自动，无需手动命令）
产物写盘成功后，build 脚本会**自动导入产品 Web 画布**（左侧「工程页导航器」立即可见）。
产品没运行时只告警、不影响产物；需要手动补导时：
```bash
node $SKILL/scripts/deliver-to-studio.mjs <产物.elecproj>    # 需产品已运行（127.0.0.1:5567）
```
关闭自动导入：`--no-import`（或 `STUDIO_AUTO_IMPORT=0`）；改地址：`--api http://127.0.0.1:端口`。

## 报错 → 只查这一节（别全文读 references）
| 现象 | 查哪里 |
|---|---|
| "不同轴" / 导线被删 | `references/wire-iron-rules.md` 第 1~3 节 |
| 越界 / 压标题栏 / 版面 | `references/page-layout.md` |
| 不确定某符号端口坐标 | `node $SKILL/runtime/dump-symbols.mjs <符号名>`（离线打印） |
| 探针报穿元件/共线/悬空/短路 | `references/wire-iron-rules.md` |
| Chrome 找不到 / 端口占用 | `references/environment.md` |
| 报表/BOM/电缆清单不对 | `references/build-pipeline.md` |
| 母排末端像"T 节点 + 断头" / 假跨页 | `references/wire-iron-rules.md` 模式 **B-1 末端收口三态**（无后续页 → Corner 闭合） |
| 元件标签挤满功能文字 / 位号不清 | `references/element-labeling.md`（只标位号+型号，功能用 TextNote 放下方） |
| 只交出了 .md 文档、没有 .elecproj | **铁律 9 交付物唯一性**：.md 不算交付；跑 `node build-xxx.mjs` 产出 .elecproj |
| 画出来和原图对不上（数量/类型/尺寸错） | **铁律 11**：按图直画必错——先整理清单交用户确认（箱体尺寸要显式 width/height） |
| 控制箱无名/没有进线口/线接到空处 | `references/system-cabinet-gland.md`（`cabinetType` 箱型预设；别连隐藏的 C1..C9，走格兰头 G*） |

## 系统图布局：用算法，别手摆

`node -e` 或 build 脚本里 `import { planSystemLayout } from "<skill>/scripts/layout.mjs"`：

```js
const plan = planSystemLayout({
  frame: { w: 980, h: 700, margin: 40 },          // A3 可用区
  cabinets: [{ id:"acb", label:"报警控制箱", cabinetType:"ACB", level:1 }, ...],
  devices:  [{ id:"v1", type:"Sys_Valve", w:40, h:40, under:"acb" }, ...],
  edges:    [{ from:"acb", to:"v1" }, ...],
});
// plan.nodes（优化后 x/y/w/h/rotate）/ plan.rotated / plan.warnings / plan.stats
```

算法做四件事：① 箱体尺寸按连接数分档（≥8 大箱 310×85 / ≥4 中 / 标准 220×75）；
② 分层定位 + 层内等距；③ **面积校验**（占用 >100% 会告警"建议分页"，别硬塞）；
④ 设备中心 x **对齐箱底口**（电缆竖直同轴 ⇒ 无绕路）+ 端口朝向判定（铁律 12）。
⚠ `warnings` 非空必须先解决（分页/缩尺寸/调层），再生成。

## 硬规则（违反就不出图）
1. 每条边两端端口**严格同 x 或同 y**（容差 0.75）→ 否则导线被删
2. 换向只能靠 `Corner` / `TNode` / `Wire_Jumper` / `Terminal`；导线自身永不出折点
3. 系统拓扑页每根电缆必须带**规格+用途**：`w(a, p, b, q, "5*2.5mm²", "电机动力")`
4. **母排末端**：有后续页 → IP；本页最后使用 → **Corner 拐点闭合**（禁止末分支 TNode + 末端 IP）
5. **元件标注**：`label` 只写位号，`attributes` 只写规格型号；回路功能用 `TextNote` 放元件正下方
6. **交付物只能是 `.elecproj`**（>100KB / ≥3 页 / 三道验证全绿）。**禁止用 CreateFile 写 .md 冒充图纸**；
   管线跑不通就如实报错（第几步 + 命令 + 报错原文），不许"文档降级"充数
7. **电气文件只有两个合法目录，禁止第三个**：
   · `<产品数据根>/ElectricalProjects/<工程名>/` = **内置演示工程/模板**（产品自带，AI 不写用户图纸）
   · `<工作区>/<产品>/<版本>/ElectricalDesign/<项目名>/` = **一切用户电气产物**（工程 / 设计说明 / PLC 程序 / 预览图）——
     每个项目一个文件夹；目录在左侧项目树可见，`.elecproj` 双击开电气工作台、`.svg` 双击由 htmview 打开
   · `out/`、`.workbuddy/output/`、`<exe>` 根、临时目录**都不是交付地**（中间产物区）
4. 需求解析要给出：电位（L1/L2/L3/N/PE/DC）、器件型号、控制逻辑、柜内/现场划分

