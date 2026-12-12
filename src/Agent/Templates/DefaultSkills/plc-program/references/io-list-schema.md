# IO 清单格式与问题代码表

## io-list.json 结构（与产品 `IoList` 序列化格式一致，PascalCase，读取时大小写不敏感）

```json
{
  "ProjectName": "恒压供水控制",
  "ControllerType": "Siemens S7-1200 / S7-1500",
  "TargetPlatform": "TIA Portal (SCL)",
  "ControlRequirements": "控制要求文本（可空）",
  "Points": [ { "...": "见 IoPoint" } ],
  "Retired": []
}
```

### IoPoint 字段

| 字段 | 类型 | 说明 |
|---|---|---|
| `Enabled` | bool | 默认 true；false 的点位不参与生成与校验 |
| `Confirmed` | bool | 工程师已核对地址。草稿一律 false；未确认不得默默生成 |
| `Direction` | `"Input"` / `"Output"`（兼容 0/1 数字） | 输入/输出 |
| `Symbol` | string | 符号名，程序里以 `"Symbol"` 引用。命名要求见下 |
| `Address` | string | 位地址 `%I0.0`（兼容 `I0.0`/`%IX0.0`/`E0.0`/`A0.0`）；模拟量为图纸记法如 `AIW16` |
| `Module` | string | 模块位号，如 `PLC1` / `PLC1_DI` |
| `Channel` | string | 图纸端子/通道号，如 `DI0` |
| `Device` / `DeviceType` | string | 现场设备位号 / 元件 SymbolType |
| `Role` | string | 角色，见下表 |
| `Contact` | string | `NC` / `NO` / 空（未知或不适用） |
| `Comment` | string | 说明（进 IO 表与变量表注释） |
| `DataType` | string | `Bool`（数字量）/ `Word` 等（模拟量） |
| `Note` | string | 备注 |

### Role 取值（决定安全语义）

| Role | 典型器件 | 方向 | Contact 期望 |
|---|---|---|---|
| `EStop` | 急停按钮 Button_EStop | 输入 | NC |
| `Stop` | 停止按钮 Button_NC | 输入 | NC |
| `Start` | 启动按钮 Button_NO | 输入 | NO |
| `Overload` | 热继电器触点 FR_Contact_* | 输入 | NC（或 NO，需确认） |
| `Feedback` | 接触器辅助触点 KM/KA_Contact_* | 输入 | NO/NC |
| `Selector` | 选择开关 Switch_Selector | 输入 | 空 |
| `Coil` | 接触器/继电器线圈 KM_Contactor_Coil / KA_Relay_Coil | 输出 | 空 |
| `Indicator` | 指示灯 PilotLight* | 输出 | 空 |
| `Alarm` / `Valve` | 蜂鸣器 / 电磁阀 | 输出 | 空 |
| `Other` | 其它 | 任意 | 需人工确认 |

### 符号名规则（IoListValidator 口径）

- 正则 `^[A-Za-z_][A-Za-z0-9_]{0,127}$`；含中文只报 Warning（TIA 允许但不推荐）。
- 不得与 SCL 关键字/常用类型重名（`IF/END_IF/TON/BOOL/…`，见 `scripts/build_io_prompt.py` 的 `RESERVED`）。
- 全清单唯一（大小写不敏感）；地址唯一（按归一化后的 `%I0.0` 形式）。

### 地址口径（IoAddress）

- 位地址接受 `%I0.0`、`I0.0`、`%IX0.0`、`E0.0`（=I）、`A0.0`（=Q）；归一化输出 `%I0.0`。
- 字地址 `%IW64`/`%QD0`/`AIW16` 等只识别、不做位校验（模拟量导入 TIA 前必须按硬件组态核对）。
- 由通道号推算：DI n → `%I(n/8).(n%8)`（仅 CPU 本体成立，扩展模块必须人工修正）。

## IO 清单自检问题代码（build_io_prompt.py，镜像 IoListValidator）

| 代码 | 级别 | 含义 |
|---|---|---|
| `EMPTY` | Error | 没有启用的点位 |
| `SYMBOL_EMPTY` | Error | 点位没有符号名 |
| `SYMBOL_RESERVED` | Error | 符号名是 SCL 关键字/常用类型 |
| `SYMBOL_CHARS` | Error/Warning | 非法字符（纯字母数字下划线→Warning，否则 Error） |
| `SYMBOL_DUP` | Error | 符号名重复 |
| `ADDR_INVALID` | Error | 不是合法位地址 |
| `DIR_MISMATCH` | Error | 输入点落在输出区 / 输出点落在输入区 |
| `ADDR_DUP` | Error | 地址被多个点位使用 |
| `CONTACT_UNKNOWN` | Warning | 起/停/急停/过载触点性质未知 |
| `ESTOP_NO` | Warning | 急停以常开接入（建议常闭） |
| `OVERLOAD_NO` | Warning | 过载以常开接入（请确认设计意图） |
| `UNCONFIRMED` | Error | 存在未确认点位 |

## SCL 静态检查问题代码（validate_scl.py，镜像 SclStaticValidator）

| 代码 | 级别 | 含义 |
|---|---|---|
| `COMMENT_UNBALANCED` | Error | `(*` 与 `*)` 数量不一致（输出可能被截断） |
| `NO_BLOCK` | Error | 找不到 OB/FB/FUNCTION/DB 定义 |
| `NO_BEGIN` | Error | 块定义缺少 BEGIN |
| `UNBALANCED` | Error | 块/VAR/IF/CASE/FOR/WHILE/REPEAT/REGION 配对不一致 |
| `CODESYS_PROGRAM` | Error | 混入 `PROGRAM`（TIA 用 ORGANIZATION_BLOCK） |
| `CODESYS_GLOBAL` | Error | 混入 `VAR_GLOBAL` |
| `CODESYS_AT` | Error | 混入 `AT %I0.0` 绝对地址声明 |
| `CODESYS_ATTRIBUTE` | Error | 混入 Codesys `{attribute …}` |
| `CODESYS_POINTER` | Error | 混入 `ADR(`/`THIS^`/`REFERENCE TO` |
| `FB_NO_INSTANCE` | Error | 裸调 `TON/TOF/TP/CTU/CTD/CTUD/R_TRIG/F_TRIG(`，未用实例 |
| `LOCAL_UNDECLARED` | Error | `#局部变量` 未在 VAR 段声明 |
| `SYMBOL_TYPO` | Error | 引用的符号不在 IO 清单，且与某符号编辑距离 ≤2（疑似拼错） |
| `SYMBOL_UNKNOWN` | Warning | 引用的符号不在 IO 清单（工程已有块需加到 `--known`） |
| `NAME_CASE` | Warning | 引用大小写与清单不一致 |
| `TAG_UNQUOTED` | Error | PLC 变量未加双引号 |
| `ADDR_UNKNOWN` | Error | 使用了清单之外的绝对地址 |
| `ADDR_ABSOLUTE` | Warning | 直接用了绝对地址（建议改符号名） |
| `ADDR_WORD` | Warning | 使用字/双字地址（清单只含位地址，需人工核对） |
| `NO_IO_USED` | Error | 程序没有引用任何 IO 符号 |
| `WRITE_INPUT` | Error | 输入点被赋值 |
| `MULTI_WRITE` | Warning | 同一输出被赋值 ≥3 处 |
| `SAFETY_UNUSED` | Error | 急停/过载输入未在程序中使用 |
| `INPUT_UNUSED` | Warning | 启动/停止输入未使用 |
| `OUTPUT_UNUSED` | Warning | 线圈/指示灯/阀/蜂鸣器输出从未赋值 |
| `POLARITY` | Info | NC/NO 信号读取次数与 NOT 次数（供人工核对极性） |

## 与产品的一致性说明

- 自检/静态检查逻辑镜像自 `ElectricalModule/Services/IoListBuilder.cs`（`IoListValidator`/`IoListExporter`）与 `ElectricalModule/Services/SclStaticValidator.cs`；
- 离线交叉验证可用产品 CLI：`dotnet run --project src/ElectricalModule/tools/scl-cli -- validate --scl x.scl --io io-list.json`（退出码约定：4=静态检查有错误）；
- C# 侧规则更新时，本目录脚本必须同步并重新交叉验证。
