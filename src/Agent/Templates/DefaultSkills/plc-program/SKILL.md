---
name: plc-program
version: 1.0.0
description: 从电气原理图 IO 清单生成西门子 S7-1200/1500 TIA Portal SCL 程序（外部源文件），含 IO 清单自检、静态检查与最多 3 轮自动修正。当用户要求"生成 PLC 程序 / 写 SCL / ST 程序 / TIA 程序 / 根据原理图或 IO 清单编程"时使用。Generate Siemens TIA Portal SCL (ST) programs from an electrical schematic IO list, with IO self-check, static validation and up to 3 auto-fix rounds.
license: MIT
compatibility: 需要 python（脚本以 python 子进程运行）。生成结果未经 TIA 编译，下载到 PLC 前必须人工审查。
---

# PLC 程序生成（TIA Portal SCL）

把「电气原理图 → PLC 程序」固化为可重复执行的流程：**IO 清单自检 → 生成 SCL → 静态检查 → 修正重试（≤3 轮）→ 交付**。
静态检查由脚本确定性执行，**不要**靠模型自查代替脚本；SCL 代码由你（模型）按规则编写。

## 何时使用

- 用户提供 TestStudio 电气工程（`*.elecproj`）或 IO 清单，要求生成 PLC 程序 / SCL / ST 程序。
- 用户提供一份已生成的 `.scl`，要求检查 / 修正。

## 输入契约（IO 清单 io-list.json）

字段与取值见 `references/io-list-schema.md`（必须读完再动手）。获取途径，按优先级：

1. 用户直接提供 `io-list.json`；
2. 用户提供电气工程文件：按 `references/schematic-extraction.md` 的规则从图纸提取，产出 io-list.json **草稿**（`Confirmed` 一律 false）；
3. 用户在 TestStudio 应用内用「生成 PLC 程序」导出（最权威，已经过工程师确认对话框）。

## 工作流（严格按顺序）

### 第 1 步：组装提示词并自检 IO 清单

```bash
python scripts/build_io_prompt.py --io <io-list.json> [--control "<控制要求 或 @文件>"] [--out <输出目录>]
```

- 产物：`prompt.md`（系统规则+用户提示词，可直接喂给任何模型）、`io-table.md`、`tags.csv`（TIA 变量表）、`io-issues.json`。
- 退出码：`0` 通过；`5` 存在 Error 级问题（清单不可用）。
- **有 Error 必须停下来**：把问题列给用户/工程师修正（重复符号、非法地址、方向不匹配、点位未确认等），不要带着错误清单生成程序。

### 第 2 步：人工确认闸门

- `Confirmed=false` 的点位其地址是**按通道号推算**的（扩展模块尤其不可靠）。生成前必须提醒工程师对照硬件组态核对；用户明确确认前，把这些点位的问题写进交付说明，不得默默当作已确认。
- 控制要求（工艺流程、运行模式、延时、报警）缺失时，**只实现最通用的启保停 + 急停 + 过载处理**，不知道的一律注释「需补充：…」，禁止编造工艺顺序。

### 第 3 步：编写 SCL

先读 `references/tia-scl-rules.md`（TIA SCL 方言与输出格式的完整规则，唯一真源），再写程序：

- 只输出 **一个** ` ```scl ` 代码块，代码块外不写任何解释；
- 骨架：一个 FB + 它的背景 DB + 一个调用它的 OB，以 `END_ORGANIZATION_BLOCK` 结束；
- 只能使用 IO 清单里的符号（带双引号引用），不得虚构符号或地址；
- 定时器/计数器/边沿检测必须声明实例后用 `#实例(...)` 调用，**禁止**裸调 `TON(...)`；
- 急停/过载最高优先级：动作即复位全部输出，且必须经复位上升沿才允许重新运行，**不得自动恢复**。

### 第 4 步：静态检查

```bash
python scripts/validate_scl.py --scl <program.scl> --io <io-list.json> [--known "已有块名1,已有块名2"] [--retry-message <输出文件>]
```

- 退出码：`0` 通过；`4` 有 Error。
- 检查项与 IO 清单引用、Codesys 混用、实例调用、输入赋值、绝对地址、安全信号未使用等，规则清单见 `references/io-list-schema.md` 的「问题代码表」。
- `--retry-message` 会生成一份修正提示词（含检查结果与上一次代码），可直接作为下一轮输入。

### 第 5 步：修正重试（最多 3 轮，与产品 MaxSclAttempts 一致）

- 每轮：读 `--retry-message` → 逐条修正 → **重新输出完整程序**（不要只给差异）→ 再跑 `validate_scl.py`。
- 3 轮后仍有 Error：**停止重试**，把遗留 Error 原样交付并明确标注「未通过静态检查，禁止下载」。

### 第 6 步：交付

最终 `.scl` 文件头部必须带安全声明（与产品横幅一致）：

```
(* AI 生成，未经 TIA 编译、仿真和现场验证。下载到 PLC 前必须由工程师审查，尤其是急停、过载和联锁逻辑。 *)
(* 程序中的急停处理不能替代硬件急停，急停必须由硬件回路或安全继电器切断负载。 *)
```

同时交付 `tags.csv`（供 TIA 先导入变量表）和一段摘要：输入/输出点数、静态检查结果、遗留的 Warning/未确认点位。
**对用户的最后一句提醒必须是**：程序未经 TIA 编译与仿真，下载到 PLC 前必须人工审查。

## 红线（违反即任务失败）

1. 不得使用 IO 清单之外的符号或地址；
2. 不得给输入点赋值；
3. 不得为了"通过检查"而注释掉代码或删逻辑——检查器会剥注释，此路不通；
4. 不得把 Error 级问题降级为 Warning 交付；
5. 急停、过载逻辑不允许"自动恢复运行"。
