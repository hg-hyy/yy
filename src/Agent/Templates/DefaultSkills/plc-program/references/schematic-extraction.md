# 从 TestStudio 电气工程提取 IO 清单（io-list.json 草稿）

规则镜像自产品代码：`ElectricalService.ExtractPlcIoContext` / `ExtractPlcIoContextFromChannels` /
`IoListBuilder.FromContext` / `DescribeDevice`（`src/ElectricalModule/Services/ElectricalService.cs`、`IoListBuilder.cs`）。
**C# 代码是最终真源**；本文件是操作摘要，两者冲突时以 C# 为准。

## 1. 读工程文件

`.elecproj` 是 JSON，根字段 **PascalCase**：

| 字段 | 说明 |
|---|---|
| `Pages[]` | 每页一个对象：`Title`、`SheetKind`、`JsonContent` |
| `JsonContent` | **字符串**，内含 X6 画布 JSON `{"cells":[...]}`（要二次解析） |
| `ProjectName` | 工程名（io-list.json 的 `ProjectName`） |

逐页解析 `cells`：

- **节点**：`shape == "electrical-symbol"`；`id`；`data.symbolType`；位号 = `data.label`（回退 `attrs.label.text`）；属性 = `data.attributes`。
- **连线**：`shape == "edge"`；端点 `source`/`target` 形如 `{"cell":"<节点id>","port":"<端口id>"}`；线号 = `data.wireNumber`。
- 只处理 `SheetKind` 为空或 `schematic` 的页；布局图/系统图页没有 PLC 通道。

## 2. 找 PLC 通道

- **PLC 模块**：`SymbolType` 以 `PLC` 开头（大小写不敏感）且位号非空（如 `PLC_CPU_SR30`、`PLC_EM_AE08`、`PLC_EM_DQ16`）。
- **端口命名**：旧版集中式画法端口 id 匹配 `^D([IQ])(\d+)$`（如 `DI0`、`DQ3`）。
  - `I` → 输入，`Q` → 输出；`pin` = 端口 id 大写；`idx` = 数字部分；
  - 地址 = `%I{idx/8}.{idx%8}` 或 `%Q{idx/8}.{idx%8}`（**推算值，仅 CPU 本体成立**）。
- 分布式画法（端口 `IN`/`OUT`/`4` 等）**无法**从边拓扑提取 —— 只有应用内通道扫描
  （`window.scanAllPlcChannelsOnGraph` → `PlcChannelModel`）能覆盖；离线遇此画法要在交付说明中显式告知用户"请在应用内生成"。

## 3. 沿导线找现场设备（ResolveFieldDevice）

从 PLC 端口端点出发 BFS：

1. 跳过 `PLC*` 节点；
2. **透明穿透件**：`Terminal`、`TNode`、`Wire_Jumper` —— 从它的**其它端口**继续向前找（可穿越端子排和 T 节点）；
3. 第一个非透明、非 PLC 的节点 = 现场设备；其位号 = `ConnectedDevice`，`SymbolType` = `DeviceType`；
4. 找不到设备 → 该通道记 Warning「未接到现场设备」，跳过。

去重/冲突：同一 `pin` 已被占用 → Warning「重复接线」，忽略后者。

## 4. 角色与触点性质（DescribeDevice，按 SymbolType 判定，不看位号字符串）

| SymbolType | Role | Contact | 描述 |
|---|---|---|---|
| `Button_EStop` | EStop | NC | 急停按钮（常闭：回路完好=TRUE，急停动作=FALSE） |
| `Button_NC` | Stop | NC | 停止按钮（常闭：未按=TRUE，按下=FALSE） |
| `Button_NO` | Start | NO | 启动按钮（常开：按下=TRUE） |
| `FR_Contact_NC` / `FR_ThermalRelay` | Overload | NC | 热继电器常闭触点（正常=TRUE，过载=FALSE） |
| `FR_Contact_NO` | Overload | NO | 热继电器常开触点（过载=TRUE） |
| `KM_Contact_NO` / `KA_Contact_NO` | Feedback | NO | 接触器/继电器常开辅助触点（吸合反馈=TRUE） |
| `KM_Contact_NC` / `KA_Contact_NC` | Feedback | NC | 接触器/继电器常闭辅助触点（释放反馈=TRUE） |
| `Switch_Selector` / `Switch_Selector_V` | Selector | （空） | 旋钮选择开关 |
| `KM_Contactor_Coil` / `KA_Relay_Coil` | Coil | （空） | 接触器/继电器线圈（输出驱动） |
| `Horn_Sounder` | Alarm | （空） | 蜂鸣器（输出驱动） |
| `Solenoid_Valve` | Valve | （空） | 电磁阀（输出驱动） |
| `PilotLight*`（前缀） | Indicator | （空） | 指示灯（输出驱动） |
| 其它 | Other | （空） | 「{位号} 信号（类型 {type}，触点性质需人工确认）」 |

工程级 Warning：

- 输入里没有任何 `EStop` → 「未检测到接入 PLC 的急停输入：请确认急停是否已在硬件回路中直接切断负载，不要仅依赖 PLC 程序实现急停」。

## 5. 符号命名（MakeSymbol）

`方向前缀` + `角色记号` + `设备字母`：

1. 前缀：输入 `I`，输出 `Q`；
2. 角色记号：`EStop→EStop`、`Stop→Stop`、`Start→Start`、`Overload→Overload`、`Feedback→Fb`、`Selector→Sel`、`Coil→Coil`、`Indicator→Lamp`、`Alarm→Horn`、`Valve→Valve`，其它角色无记号；
3. 设备字母：位号里第一个 `[A-Za-z][A-Za-z0-9]*` 匹配（如 `SB1`→`SB1`、`KM1_OL`→`KM`）；
4. 三者皆空 → 用 `pin`（如 `I_DI0`）；
5. 重名加后缀 `_2`、`_3`…

例：`I_EStop_SB1`、`I_Start_SB2`、`Q_Coil_KM1`、`Q_Lamp_HL1`。

## 6. 组装草稿

每个点位：

| IoPoint 字段 | 取值 |
|---|---|
| `Direction` | Input / Output |
| `Address` | 第 2 步推算地址 |
| `Module` | PLC 位号 |
| `Channel` | pin（如 DI0） |
| `Device` / `DeviceType` | 现场设备位号 / SymbolType |
| `Role` / `Contact` | 第 4 步结论 |
| `Comment` | `"{设备位号} {功能描述}".Trim()` |
| `DataType` | Bool（数字量） |
| `Symbol` | 第 5 步命名 |
| `NameSource` | `Auto` |
| `Confirmed` | **false**（草稿） |
| `Note` | 「地址按通道号推算，请对照硬件组态确认（扩展模块尤其要核对）」 |

`Inputs`/`Outputs` 各按 `Index` 升序；`ControlRequirements` 留空（等用户提供）。
产出后**必须**先跑 `scripts/build_io_prompt.py` 自检，再走 SKILL.md 第 2 步的人工确认闸门。

## 7. 通道扫描路线（应用内导出时）

若用户从应用内导出（或提供 `PlcChannelModel` 列表 JSON），按 `ExtractPlcIoContextFromChannels` 消费：

- 通道字段：`ModuleName`、`PortId`、`Type`（DI/DQ/AI/AQ）、`Address`、`DataType`、`FunctionText`、`ConnectedCellId`、`ConnectedTarget`、`ExtraTargets`；
- `ConnectedCellId` 按画布 UUID 精确定位器件（位号会重名，不能当键）；
- 跳过：无地址的通道、未接现场设备的通道、接到另一个 PLC 点的通道；
- `DI/AI` → 输入，`DQ/AQ` → 输出；`AI/AQ` 为模拟量（DataType 默认 Word），地址是 EPLAN 字通道记法，必须 Warning「导入 TIA 前需按硬件组态核对成 %IW/%QW」；
- 位地址经 `IoAddress` 归一化；非位地址取结尾数字为 Index；`pin` = `PortId` 或地址；
- `ExtraTargets > 0` 时描述追加「（该通道还带 N 个其他负载，请确认是否为并联）」。
