# 系统图 · 控制箱箱型与格兰头（2026-10-24 补档：产品已实现，此前 skill 未同步）

> 适用：**系统电缆连接图**（`sheetKind: "system"`）里的 `Sys_Cabinet` 控制箱。
> 产品前端 `runtime/Electrical/js/5.interactions.js` 已内置整套实现（与产品内右键菜单同一算法），
> 蓝图只需**声明**，改名 / 隐藏固定口 / 生成格兰头全部自动完成。

## 1. 两种声明方式（写在页面 `nodes` 的节点对象上，二选一）

### A. 箱型预设（推荐）—— `cabinetType: "<箱型键>"`

自动做三件事：① 改名 `label = "<名称> <编号>"`；② 隐藏固定电缆端口 C1..C9（置 r=0，**端口仍在、既有连线不断**）；
③ 按箱型默认配置生成动态格兰头（同侧均匀分布）。

```js
// ★ label 直接写"箱型名 编号"——图面渲染取的是 data.label（蓝图传入值），
//   cabinetType 只改 attrs.label.text；label 留空/写别的，画面就不会显示箱型名（2026-10-24 实测）
n("s_cab", "Sys_Cabinet", 200, 260, "电机控制柜 MCB", null, { cabinetType: "MCB" })
```

> **实测（2026-10-24）**：`attrs.label.text` 会被改成 `公用电源配电箱 GPDB`，但 `data.label` 仍是蓝图传的
> `"总配电箱"`，**画面上显示的是 data.label** ⇒ 蓝图 label 与箱型名不一致时，图面名字看起来"没生效"。

### B. 自定义格兰头数量 —— `glands: { top, bottom, left, right }`

只想控制进线口数量、不套箱型时用（不改名、不隐藏固定口）。

```js
n("s_cab", "Sys_Cabinet", 200, 260, "ACB", null, { glands: { top: 2, bottom: 4 } })
```

⚠ 两者同时写时 **`cabinetType` 优先**（其预设 glands 覆盖自定义值）。

## 2. 箱型表（`window.SYS_CABINET_TYPES`，13 种）

| 键 | 名称 | 编号 | 顶部 | 底部 |
|---|---|---|---|---|
| APJB-01 | 仪表电源接线箱 | APJB-01 | 1 | 8 |
| UPDB | 仪表电源配电箱 | UPDB | 2 | 6 |
| PZ | 正压柜 | PZ | 2 | 2 |
| JB | 接线盒 | JB | 0 | 2 |
| EJB-01 | 通信信号接线箱 | EJB-01 | 1 | 6 |
| AP1 | 操作柱 | AP1 | 0 | 1 |
| GDS-01 | GDS 信号接线箱 | GDS-01 | 1 | 8 |
| DJB-01 | 数字信号接线箱 | DJB-01 | 1 | 12 |
| UPJB-01 | 公用电源接线箱 | UPJB-01 | 1 | 8 |
| GPDB | 公用电源配电箱 | GPDB | 2 | 10 |
| ACB | 报警控制箱 | ACB | 2 | 4 |
| BCB | 增压泵控制箱 | BCB | 1 | 3 |
| MCB | 电机控制柜 | MCB | 1 | 3 |

表中未出现的 side（left/right）默认 **0**。

## 3. 运行时行为（生成期 / 产品右键菜单共用）

| 函数 | 行为 |
|---|---|
| `applyCabinetTypeToCell(cellId, typeKey)` | 改名 + `mergeCellData({cabinetType, symbolName, deviceTag})` + `hideFixedCabinetPorts` + `applyGlandPreset` |
| `hideFixedCabinetPorts(cell)` | C1..C9 固定口 `circle.r = 0` —— **端口保留**（既有连线不断），只隐藏圆点，避免与动态格兰头重叠 |
| `applyGlandPreset(cellId, {top,bottom,left,right})` | 按每侧数量重建动态格兰头（group = `GLAND_GROUP`） |
| `addGlandPortToCell(cellId, side, along)` | 单侧加一个格兰头，**同侧整体重排均匀**，同步 `data.customGlands` |
| `layoutGlandSide(cell, side)` | 整侧批量重排（等分 + 网格吸附 + 去重），**端口 id 不变 ⇒ 连线不断** |
| `glandLayoutPositions(...)` | 等分 + 吸附 + 去重的位置计算核心 |

## 4. 连线怎么连（2026-10-24 方案B：两条路径已统一）

**统一后的规则**：不论**交互式**（选设备→选箱）还是**蓝图批量出图**，建边都走同一个函数
`window.connectCableBetween(fromId, toId, opts)`，端口由 `pickGlandPortFor` 决定：

```
① 朝对方那侧的空闲格兰头 G*  →  ② 任意侧最近空闲格兰头  →  ③ 现场新建（addGlandPortToCell）  →  ④ 兜底固定口 C1..C9
```

| 场景 | 端口 | 说明 |
|---|---|---|
| 交互：点设备 → Ctrl 点控制箱 | 格兰头 `G*` | 实测 `G6`；裸箱自动建 `G1` |
| 蓝图：`w(from, C8, to, C7, ...)` | **同样迁到格兰头** | 注入器 2e 逐条调 `connectCableBetween`（`edgeId=w{i+1}`、`batch=true`） |
| 蓝图：**显式拐点**（`w(..., vertices)`） | **保留原端口（固定口）** | `keepPorts:true` —— 拐点坐标是按原端口算的，换端口必绕路（实测 `w2[-W1] len=264 > manh=224`） |

**注入器新顺序**（`page-builder-inject.js`）：
`loadDiagram(只节点)` → 2a 方向 → 2b → **2d 生成格兰头** → **2e 逐条 connectCableBetween 建电缆** → **2c 走线锁定** → 3 图框。

**回归**：15 页蓝本 `--diag` 136 节点 / 109 连线 / 异常 0 / 铁律 0；最小系统图电缆两端 `G2 → G2`、线号 `-W0`、规格 `5*10mm²`。

⚠ 蓝图写法不变（仍可写 `C8/C7`），由注入器自动迁移；**显式拐点边保持固定口**是唯一例外。

### 电缆转向：用 Corner，不让 edge 弯折（2026-10-24 铁律）

电缆没有分支、只会改向 ⇒ **换向一律落 `Corner` 节点**，拆成两段同轴直线（与原理图同规）：

```js
const cw = wL("acb", "C1", "p1", "cableIn", "-W26", 400, 480, { fromSide: "top", toSide: "bottom" });
// PAGES: nodes: [ ..., ...cw.nodes ],  edges: [ ..., ...cw.edges ]
```

| `fromSide` / `toSide` | Corner `dir` | 形态 |
|---|---|---|
| top / right | `topLeft` | 来源在上、目标在右（└） |
| top / left | `topRight` | 来源在上、目标在左（┘） |
| bottom / right | `bottomLeft` | 来源在下、目标在右（┌） |
| bottom / left | `bottomRight` | 来源在下、目标在左（┐） |

收益：拐点坐标显式（走线可控）· 不受 loadDiagram manhattan 归一/路由器重算 · 两段同轴 ⇒ `len = manh` 不触发绕路铁律。

> ⚠ **当前产品环境不可用（2026-10-24 实测回滚）**：`CORNER_DIRECTIONS` 的 per-dir 端口没被水合使用，
> 2a 又旋转一次 ⇒ 职责冲突。修水合 ⇒ 原理图 33 条违规；撤 2a 旋转 ⇒ 图形/端口不一致。
> 需产品侧统一为「水合按 direction 设端口 + 2a 不再旋 Corner」。`wL()` 已就绪待启用。
反例（2026-10-24 实测）：给 edge 传 `vertices` 走 L 形，终检重新 loadDiagram 时拐点被降级 ⇒ `473 vs manh 174`。

## 6. 选中设备 + 再选控制箱 → 自动连接电缆（产品原生 `connectCableBetween`）

**操作**：点选一个元件（现场设备/传感器/电机示意）→ **按住 Ctrl 再点控制箱** → 自动生成一根电缆并挂好标识。

**规则（产品前端 `13.systemdef.js` 的 `window.connectCableBetween` + `pickGlandPortFor`）**：

| 项 | 规则 |
|---|---|
| 触发条件 | 产品原生「先点设备（Sys_* 非箱）→ 再点控制箱」机制（`_pendingCableFrom`）；点空白/Esc/再点同一设备取消 |
| 不触发 | 两个箱 / 两个普通元件（避免误连）—— 用右键菜单或手工连线 |
| 箱端端口 | ① 朝对方那侧、**空闲**的格兰头 `G*` → ② 任意侧**最近**的空闲格兰头 → ③ 一个空闲都没有则**现场新建**（`addGlandPortToCell`，同侧自动重排）→ ④ 兜底固定口 `C1..C9` |
| 元件端端口 | 朝箱那侧、未占用的端口（如 `Sys_Sensor` 的 `cableIn`） |
| 电缆编号 | `window.nextWireNumber()`（如 `A101`、`A102`） |
| 规格推断 | `window.inferCableForNodes(a,b)`：按**非箱那一侧的设备类型**查 `CABLE_INFER_RULES`（如 `Sys_Sensor` → `流量信号 4-20mA`，2 芯），并从宿主预置清单挑规格 |
| 用途 | 由推断规则给出（如 `流量信号 4-20mA`、`电机动力`） |
| 防重 | 两节点间已有电缆 → 不建，状态栏提示 |
| 返回值 | `{ ok, message }`，message 形如「已生成电缆 A101（2*1.5mm²，2 芯），已智能推断为 2 芯（Sys_Sensor → 流量信号 4-20mA）」 |

**实测（headless CDP，2026-10-24，两场景）**：
· 已套箱型 ACB（6 个格兰头）→ `c1.G6 → d1.cableIn`，`A101` / `2*1.5mm²` / `流量信号 4-20mA` ✓
· 裸箱（0 格兰头）→ **自动新建 G1** 后连接，`glands 0 → 1`，`A102` ✓

⚠ 该功能属**产品前端**（`src/TestStudio/wwwroot/Electrical/js/5.interactions.js`），三份拷贝需同步：
产品源码 `wwwroot` · skill 项目级 `runtime/Electrical/js` · skill 产品模板 `Templates/DefaultSkills/.../runtime/Electrical/js`。
