# 符号端口真源速查

> 坐标系：节点 `position` = 符号左上角；端口世界坐标 = `position + 端口局部坐标`。
> **最高真源**：产物 JSON 里每个节点的 `data.portBase`（前端 loadDiagram 水合结果，
> 已按 `data.direction` 重写）。Node 侧校验/设计时可直接读它；
> 设计新图时用下面的表。

## 1. 端口局部坐标怎么算（三类符号）

### A. 方向敏感符号（InterruptionPoint / TNode / Corner / Terminal）
按 `data.direction` 查方向表（下表）。**同一种符号换方向 = 端口坐标全变**，
设计时必须先定方向再算端口列。

| 符号 | 尺寸 | 方向 | 端口（局部坐标） |
|---|---|---|---|
| InterruptionPoint | 10×10 | `right` | in@(0,5) · out@(7.5,5) |
| | | `bottom` | in@(5,0) · out@(5,7.5) |
| | | `left` | in@(10,5) · out@(2.5,5) |
| | | `top` | in@(5,10) · out@(5,2.5) |
| TNode | 20×20 | `bottom` | 1左(0,10) · 2右(20,10) · 3下(10,20) |
| | | `top` | 1左(0,10) · 2右(20,10) · 3上(10,0) |
| | | `left` | 1上(10,0) · 2下(10,20) · 3左(0,10) |
| | | `right` | 1上(10,0) · 2下(10,20) · 3右(20,10) |
| Corner | 20×20 | `topLeft` | 1上(10,0) · 2右(20,10) |
| | | `topRight` | 1上(10,0) · 2左(0,10) |
| | | `bottomRight` | 1左(0,10) · 2上(10,0) |
| | | `bottomLeft` | 1右(20,10) · 2下(10,20) |
| | | `leftBottom` | 1左(0,10) · 2下(10,20) |
| Terminal | 20×20 | `vertical` | 1上(10,0) · 2下(10,20) |
| | | `horizontal` | 1左(0,10) · 2右(20,10) |

方向语义（选方向的判据）：**in = 箭头尾（进线侧），out = 箭头尖（出线侧）**；
IP 的 `dir` 必须与贴口那段导线走向一致（bottom↔垂直 / right↔水平），
否则探针判"方向不符"。
`rotateTNode/rotateCorner/rotateInterruptionPoint/rotateTerminal` 在生成期循环切换。

### B. 常规器件（分组端口 `ports: [{g, ids, xs, ys}]`）
- `g:"top"` → y=0（无 ys 时）；`g:"bottom"` → y=高度；`g:"left"` → x=0；`g:"right"` → x=宽度
- 带 `ys` 时以 ys 为准（如 Ground_Busbar 顶口 y=20）

### C. 连接件
| 符号 | 尺寸 | 端口 |
|---|---|---|
| Wire_Jumper | 40×40 | V1@(20,0) · V2@(20,40) · H1@(0,20) · H2@(40,20) |
| Potential_Definition_Point | 20×20 | 1@(10,15)（圆心，**只有一个口**） |
| Line_Splitter_T / Cross | 20×20 | 同 TNode 三向/四向 |
| TextNote | 140×50 | 无端口 |

⚠ **Wire_Jumper 的 H 通道在 y+20** ⇒ 要让 H 通道落在母线高 `Y` 上，
节点 y 必须 = `Y − 20`；V 通道落在竖线 x 上 ⇒ 节点 x = `竖线x − 20`。

## 2. 常用器件端口表（局部坐标，均为 top/bottom 分组）

### 断路器 / 保护
| 符号 | 尺寸 | 顶口 | 底口 |
|---|---|---|---|
| Breaker_3P | 120×60 | 1/3/5@(20/60/100,0) | 2/4/6@(20/60/100,60) |
| Breaker_2P | 80×60 | 1/3@(20/60,0) | 2/4@(20/60,60) |
| Breaker_1P | 40×60 | 1@(20,0) | 2@(20,60) |
| Fuse_1P / Fuse_3P | 40/120×60 | 1/3/5 | 2/4/6 |

### 接触器 / 继电器 / 热保护
| 符号 | 尺寸 | 端口 |
|---|---|---|
| KM_Contactor_Main | 120×60 | 顶 L1/L2/L3@(20/60/100,0) · 底 T1/T2/T3@(20/60/100,60) |
| KM_Contactor_Coil | 40×50 | 顶 A1@(20,0) · 底 A2@(20,50) |
| KM_Contactor_Full | 120×110 | 主触点 + 线圈 + 辅助 同占一体 |
| KM_Aux_LADN02（2NO） | 50×60 | 顶 51@(15,0)/61@(35,0) · 底 52@(15,60)/62@(35,60) |
| KM_Aux_LADN11（1NC+1NO） | 50×60 | 顶 53@(15,0)/61@(35,0) · 底 54@(15,60)/62@(35,60)（**53-54=NC，61-62=NO**） |
| KM_Aux_LADN20（2NC） | 50×60 | 顶 53/63 · 底 54/64 |
| KM_Contact_NO / KM_Contact_NC | 60×40 **水平** | 左 13/21@(0,13/21) · 右 14/22@(60,13/21) |
| KA_Relay_Coil | 40×50 | 顶 A1@(20,0) · 底 A2@(20,50) |
| KA_Contact_NO/NC | 60×40 **水平** | 左 13/21 · 右 14/22 |
| KT_*_OnDelay/OffDelay | 60×60 | 顶/底 成对 |
| FR_ThermalRelay | 120×50 | 顶 L1/L2/L3@(20/60/100,0) · 底 T1/T2/T3@(20/60/100,50) |
| FR_Contact_NC | 50×60 | 顶 95@(30,0) · 底 96@(30,60) |
| Contact_Changeover | 60×40 水平 | 左 13 · 右 14/12 |

### 操作件 / 指示 / 电机
| 符号 | 尺寸 | 端口 |
|---|---|---|
| Button_NO | 60×60 | 顶 13@(30,0) · 底 14@(30,60) |
| Button_NC | 40×60 | 顶 11@(20,0) · 底 12@(20,60) |
| Button_EStop | 60×60 | 顶 13 · 底 14 |
| Switch_Selector(_V) | 60×60 | 顶/底 成对 |
| PilotLight_Red/Green/Yellow | 40×60 | 顶 X1@(20,0) · 底 X2@(20,60) |
| Horn_Sounder | 60×60 | 顶/底 成对 |
| Motor_3P | 80×60 | 顶 U/V/W@(0/40/80,0) · 底 PE@(40,60) |
| Motor_1P | 60×60 | 顶 U/V · 底 PE |
| Heater_Element | 40×60 | 顶 1 · 底 2 |
| VF（变频器） | 120×90 | 顶 L1/L2/L3 · 底 U/V/W + PE/+24V/0V/AI1/COM |
| Solenoid_Valve | 60×60 | 顶 A1 · 底 A2 |
| PowerSupply_24V | 120×100 | 顶 L/N/PE · 底 +24V_1/0V_1 |

### 端子 / 接地 / 母排 / 电缆
| 符号 | 尺寸 | 端口 |
|---|---|---|
| Terminal | 20×20 | vertical: 1上(10,0)/2下(10,20) |
| Ground_PE | 40×40 | 顶 PE@(20,0) |
| Ground_General / Chassis | 40×40 | 顶 PE |
| Ground_Busbar | 160×40 | 顶 PE1..PE7@(10/30/50/70/90/110/130, **20**)（铜条在世界 y+20） |
| Cable_Definition_Line | 240×46 | **无端口**（标注线；蓝线本地 (100,40)→(240,40)，铭牌区本地 x 0..100） |
| Cable_Marker / Jumper_Marker_Arrow | 20×20 | 无端口（Cable_Marker = 电缆标记，套在电缆线上；系统图的电缆标识首选**边标识** `w(...,spec,usage)`，本符号仅作图面点缀） |
| Cable_Shielding | 20×20 | 无端口 |

### 电位 / 连接点 / 分线器
| 符号 | 尺寸 | 端口 |
|---|---|---|
| Potential_Definition_Point | 20×20 | 1@(10,15) 单口（导线穿过空心圆 = 电位赋予） |
| Device_Connection_Point | 20×20 | 无端口（吸附点） |
| Connection_Def_Point | 20×20 | 无端口 |
| Busbar_Connection_Point | 20×20 | 无端口 |
| TNode / Corner | 20×20 | 见方向表 |
| Wire_Jumper | 40×40 | V1/V2 竖通道 · H1/H2 横通道（**两组不互通**） |
| Line_Splitter_T / Cross | 20×20 | T 型三向 / 十字四向 |
| Diagonal_Cross_Joint | 20×20 | 斜跨交接 |
| Junction（自动汇合点） | 8×8 | 由 6.junctions.js 自动增删，**不手放** |

### 系统图（Sys_*，13.systemdef.js）
| 符号 | 尺寸 | 端口 |
|---|---|---|
| Sys_Cabinet | 220×76 | 底 C1..C6@(30/60/90/130/160/190,76) · 左 C7@(0,38) · 右 C8@(220,38) · 底 C9@(205,76)（`attachSystemCablePorts` 动态挂）。★ **套箱型（`cabinetType`）后 C1..C9 被隐藏（r=0）**，进线改走动态格兰头 `G1,G2…` —— 见 `references/system-cabinet-gland.md` |
| Sys_Ex_Fan_Motor | 60×60 | 顶 cableIn@(30,0) |
| 其余 Sys_* | 各异 | 未自声明端口者默认顶口中点一个 |

### 安装板 / 物理件（3.graphdef.js，仅布置页用）
| 符号 | 尺寸 | 备注 |
|---|---|---|
| Panel_Backplate | 800×600 | 底板，可传 width/height 覆盖 |
| Panel_Door | 800×600 | 门板，可覆盖 |
| Panel_CableDuct | 700×40 | 线槽 |
| Panel_DinRail | 700×35 | 导轨，中心线 y+17.5 |
| Graph_Breaker_3P / _2P | 81/54×81 | |
| Graph_KM_Contactor | 45×85 | |
| Graph_FR_ThermalRelay | 46×110 | |
| Graph_Terminal / _PE | 6.2×42.5 / 5.2×48.6 | |
| Graph_Button_NO/NC | 32×32 | |
| Graph_PilotLight_* | 30×30 | |
| Graph_PowerSupply_SITOP | 56×123 | |
| Graph_PLC_ST40 | 125×100 | |
| Graph_Ground_Busbar | 220×40 | |
| Physical_* | 各异 | 布置页实物件，**不能上原理图页** |

## 3. 两个速查口诀
- **IP 出线口永远在"箭头尖那一侧、距边 2.5px"**：bottom 出线在 `(x+5, y+7.5)`
  ⇒ 节点 x = 目标口 x − 5；right 出线在 `(x+7.5, y+5)` ⇒ 节点 y = 目标线 y − 5。
- **TNode 的 3 号口是分支口**（bottom/top 朝下/上，left/right 朝左/右）；
  1/2 是贯通口，**母排链上每个 TNode 的 1 和 2 都必须两端接线**（探针硬规则）。
