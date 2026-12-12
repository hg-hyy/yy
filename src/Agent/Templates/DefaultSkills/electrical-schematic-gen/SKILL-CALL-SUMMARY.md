# electrical-schematic-gen · 调用总结

> 记录一次完整调用：从一句自然语言需求到可交付的 .elecproj 工程。
> 案例：**「PLC 控制通过变频器控制水泵」**（2026-10-18，11 页工程，三道验证全绿）
> 本文档随 skill 一起走（项目级 + 用户级两份），供下次调用直接照抄流程与避坑。

---

## 一、这次调用做了什么

| 项 | 内容 |
|---|---|
| 用户需求 | 「帮我创建一个电气图：plc控制通过变频器控制水泵」 |
| 产物 | `C:\Users\Administrator\Desktop\TestStudio\.workbuddy\output\DemoProjectNew.elecproj` |
| 规模 | 11 页 / 101 节点 / 80 导线 / 895 KB |
| 验证 | check-coords 80 边 0 不同轴 · `--diag` 0 异常 0 铁律违规 · 审图探针 20 类检查全 0 |
| 交付 | 产品未运行，待用户启动后 `deliver-to-studio.mjs` 导入（或浏览器 `127.0.0.1:5567/` 拖入查看） |

### 工程页结构（11 页）

| # | 页 | 结构标识符 | 内容 |
|---|---|---|---|
| 1-6 | 封面 / 目录 / BOM / 材料 / 电缆总览 / 电缆图表 | — | 报表引擎自动算（16 类部件、2 根电缆、2 排端子） |
| 7 | 三相五线进线 → PDP → QF0 → 分配母排 → 跨页中断点 | `=GP+GPDB&EFS1` | 四色相线母排 + N + PE 铜排 |
| 8 | QF2 → 变频器 VFD1 → XT3 → 水泵电机 M1（含 -W1 电缆定义线） | `=MC+MCB&EFS1` | 控制侧 5 只跨页中断点（FWD/STOP/COM/RO1A/RO1C） |
| 9 | DC24V 电源 → PLC SR30 → 变频器控制端子 / 指示灯 | `=MC+MCB&EFS1` | +24V / 0V 双母排，按钮 2 只，灯 2 只 |
| 10 | PLC / 电源 / 断路器骑跨 DIN 导轨 + 面板器件 | `=MC+MCB&Plate` | 安装板布置（无连线） |
| 11 | 总配电箱 → 控制柜 → 水泵机组 + **-W0/-W1 电缆定义线** | `=FIELD&Topology` | 系统拓扑 |

---

## 二、调用方式（三种触发都行）

1. **自然语言**：直接把需求说给助手——"画一个三相电机星三角启动原理图，带运行/停止指示"。
2. **斜杠命令**：`/electrical-schematic-gen 需求描述`。
3. **显式点名**："用 electrical-schematic-gen 技能生成……"。

**skill 安装位置（关键）**：Skill 工具只从**用户级** `C:\Users\Administrator\.workbuddy\skills\electrical-schematic-gen\` 发现技能；
仓库内的 `.workbuddy/skills/electrical-schematic-gen/` 只做 git 同步，**不被技能列表发现**。两份需保持同步（改仓库副本后 cp 到用户级）。

---

## 三、完整流程（照抄即可）

> 2026-10-23 起 skill **完全自包含**：所有资产在 skill 的 `runtime/` 下，
> 命令不再需要 TestStudio 仓库（`$REPO`）。以下为自包含版流程。

```bash
SKILL=<skill 目录>            # 例如 ~/.workbuddy/skills/electrical-schematic-gen
WORK=<工作目录>                # build 脚本 + 产物（out/）+ 截图都落这里
NODE=node

# 0) 需求解析 → 页面规划（人工/助手分析：电位、器件清单、控制逻辑、页集合）

# 1) scaffold 生成骨架（--out 指定产物目录，默认 <cwd>/out）
cd $WORK && $NODE $SKILL/scripts/scaffold.mjs build-xxx.mjs --name "工程名" --no "XX-2026-001"

# 2) 填 PAGES（蓝图坐标。三份真源必须查，不要凭记忆）
#    $SKILL/references/symbol-ports.md     符号尺寸/端口坐标/方向表
#    $SKILL/references/page-layout.md      A3 图框 1050×740 / 标题栏顶 640 / 纵向节奏
#    $SKILL/references/wire-iron-rules.md  母排/分支/下绕/换相/跨接六类合规画法

# 3) 静态预检：schematic 页必须 0 不同轴（免起浏览器，省 3 轮 CDP 迭代）
$NODE $SKILL/scripts/check-coords.mjs build-xxx.mjs

# 4) 体检 → 正式生成 → 出图
$NODE build-xxx.mjs --diag        # 逐页渲染 + 越界/压标题栏/孤儿边 + 铁律 + 报表回填（不出产物）
$NODE build-xxx.mjs               # 正式生成（铁律终检不过不写产物）
$NODE build-xxx.mjs --preview     # 出 PNG 目检

# 5) 审图探针（20 类检查）
PROJ_PATH=<产物.elecproj> $NODE $SKILL/runtime/probe-wire-clearance.mjs

# 6) 交付：★ 正式生成成功即自动导入产品 Web 画布（无需手动；--no-import 可关）
#    仅在全页成功时导入，产品未运行只告警、不影响产物与退出码。
#    手动补导（如产品是生成后才启动的）：
$NODE $SKILL/scripts/deliver-to-studio.mjs <产物.elecproj>
# 或驱动产品内 AI 生成：deliver-to-studio.mjs --generate "需求" --mode single|multisheet|system
```

---

## 四、这次的坑与解法（下次直接避开）

### A. 定坐标阶段（check-coords / --diag 抓到的）

| # | 症状 | 根因 | 解法 |
|---|---|---|---|
| 1 | `蓝本缺少锚点` | 仓库检出是 CRLF，scaffold 锚点用 `\n` | **已修**：scaffold/check-coords 行尾归一（`ca1171f` 前身） |
| 2 | `Wire_Jumper H1@(x,y+20)` 不同轴 | WJ 的 H 通道在 **y+20**（不是 y+10） | 母线 y=300 ⇒ **WJ.y=280** |
| 3 | TNode 转角被探针判"母线末端未收口" | TNode 是**分支**符号，用来做"直通+转弯"会留下悬空贯通口 | 纯转弯用 **Corner topLeft/bottomLeft**，转弯处两口都接 |
| 4 | `方向不符 c_ip_xx 应为 H 实为 V` | 中断点 dir=right 的 `in` 口朝左，却接竖线 | 竖线进给用 **dir=bottom**（in 朝上）；水平进给才用 dir=right |
| 5 | `自穿透 5 处` | 线从上方进 Ground_PE（端口在盒顶边），端头 20px 全在盒内 | 线与盒内端口距离 **≤20px 或从盒外绕**；PSU 的 PE 口留空更省事 |
| 6 | `自穿透 1 处`（PLC N 线） | PLC 左列端口在盒内 10px，垂直线穿盒底 30px | **左行出盒再下扎**（水平进盒 10px 在豁免内） |
| 7 | `绕路 len=6.5 > manh=5.0` | 5px 短馈线被端口法线延伸出 1.5px | **tap 馈线保持 ≥12px**（10px 也有风险） |
| 8 | `短路 1M+L 同网` | 1M（DI 公共端）错接 +24V 与 L 同网 | **1M 必须接 0V**（PNP 输入：+24V→按钮→DI→1M→0V 才成回路） |
| 9 | `短路 1M+N 同网`（误伤） | PLC/电源类元件端口本就分属不同电源域 | **已修工具**：探针豁免 `PLC_*`/`PowerSupply_*`（`589ad4f`） |

### B. 用户看图反馈（审美即验收标准）

| # | 用户原话 | 问题 | 修法 |
|---|---|---|---|
| 1 | "出现了悬空的 T 节点和拐角" | 母排末端叠了 `leftBottom` 收口拐角，只接 1 口 → 孤悬小竖钩 | **删除收口拐角**；母排末端直接终止于**分支节点**（TNode 2 口空）或**中断点出口** |
| 2 | "错误的使用了 T 节点，应该使用拐角" | 纯延续/转弯处用了 TNode（分支口悬空） | 纯转弯一律 **Corner**；TNode 只用于"干线 + 分支" |
| 3 | "系统电缆图没有使用电缆定义" → 后修正为**"电缆定义只能用于原理图，拓扑用电缆标记"** | 拓扑页只有普通导线；随后又发现拓扑页不该用 Cable_Definition_Line | 拓扑页用 **Cable_Marker** 套在电缆线上（路由透明；垂直电缆把 label/spec 右对齐到符号左侧）；**Cable_Definition_Line 只用于原理图** |
| 4 | "BuildCommonCablePresets / 是这个" | 电缆规格写法与产品预设不一致 | 规格/功能文本取 `BuildCommonCablePresets()` 预设（`5*10mm² (AC380V主电源)`、`5*2.5mm² (电机动力)`），蓝图必须给 `data:{cableCoreCount, cableSpecLocked:true}` + `attrs.tagSpec.text`，否则被 `updateCableIntersections` 按跨越数改写成 `4x1.5mm²` |
| 5 | "如果是最后一个分支要使用拐角而不是 T 节点" | 母线末端用 TNode 收尾（2 口空） | 干线**最后一个分支一律用 Corner**（右进下出，两口都接）；TNode 只用于中段分支 |
| 6 | "元件出现遮挡，注意留出空间" | HL2 指示灯左沿压住 PLC 盒右沿，遮 Q0.4/Q0.5 端口标签 | 元件间距 **≥20px**；中断点 label 在符号右侧也要计入占位（本次 RO1A 标签压住 SB2）；同类贴边一并清理 |

**由此固化为项目铁律 26**（见 `.workbuddy/memory/MEMORY.md`）：禁止悬空符号；TNode 必须"贯通口至少接一个 + 分支口有负载"；Corner 两口都接；系统电缆图必须有电缆定义线。

---

## 五、下次最快出图的复用清单

1. **先查三份 references**（端口/版面/画法），不要凭记忆算坐标——本次 8 成返工来自端口坐标记错。
2. **先跑 check-coords 再起浏览器**——Node 侧 1 秒抓出不同轴，比 CDP 迭代快 3 倍。
3. **母排画法**：拐角起（两口接）→ TNode 链（1/2 贯通 + 3 分支）→ **末端转折用 Corner**（最后一段分支不用 T 节点）；跨接（WJ）打断穿越；绝不叠单口收口拐角。
4. **控制页布局**：左侧电源列（IP→XT→QF→PSU）→ 横向双母排（+24V 在上、0V 在下）→ 按钮挂在 +24V 下、输出经 Corner 进 DI → DO 侧接 IP/灯 → 灯回 0V 母排。
5. **PLC 接法**：1M→0V、L→+24V、N→0V、PE→就近 Ground_PE（短垂 ≤20px）；DI 线水平进盒 10px 豁免。
6. **电缆标注**：原理图用 `Cable_Definition_Line`（蓝线横跨导线数=芯数，规格取产品预设 `BuildCommonCablePresets`，锁定用 `cableSpecLocked`）；**拓扑图用 `Cable_Marker`**。
7. **交付**：产物落 `.workbuddy/output/`，产物路径必须明确告知用户；产品运行中直接 `deliver-to-studio.mjs`。
8. **版面留白**：器件/符号之间 **≥20px**，重点检查「PLC 端口标签 vs 右侧负载」「IP 的 label（右侧文字）vs 邻接元件」「端子排 vs 接地符号」——本次三类遮挡都是贴边引起，坐标算完用 `--preview` 整页图再核一遍。

## 六、待改进（下次可做）

- `Cable_Definition_Line` 不能旋转 ⇒ 水平电缆（如拓扑页箱间电缆）的定义线只能作旁注，蓝线无法真正横跨。
- scaffold 骨架缺「PLC 控制页」模板（本次从零设计，耗时最长）——可把本次 `new-plc` 页沉淀为模板。
- `--diag` 的"绕路"阈值对 <12px 短线敏感，可在骨架里生成时自动警告过短馈线。
- 安装板页的 `Graph_*` 器件高度需手工查表（`railCenterY` 的 SYM_H 未覆盖 PLC/PSU），建议补全。
