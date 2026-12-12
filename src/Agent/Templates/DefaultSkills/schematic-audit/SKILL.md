---
name: schematic-audit
version: 1.0.0
description: 审查 TestStudio 电气原理图工程（.elecproj）——本地脚本先跑结构/悬空/走线铁律检查，再按 18 条工程规则库（与产品内 AI 审图同源）做工程判断，输出结构化问题清单（targetId/severity/ruleId/message/evidence）。当用户要求"审图/审查图纸/检查这张电路图/帮我看看这张原理图有没有问题/审计电气图/复核接线"时使用。触发词：审图、图纸审查、检查原理图、审查电路、检查接线、schematic audit、review drawing。
license: MIT
compatibility: 需要 node（本地检查脚本 audit-local.mjs 以 node 运行）。本 skill 只审 .elecproj 文件、离线可跑；产品画布"当前图纸"需先保存。规则库与产品 ElectricalModule/Resources/Prompts/audit_rules.json 同源，产品侧更新后需同步 references/audit-rules.json。
---

# 电气原理图审图（.elecproj · 本地铁律 + 规则库工程判断）

## 用途

对一份 TestStudio 电气原理图工程（`.elecproj`，含 schematic/system/graphic 页）做完整审查：

1. **本地脚本**（`scripts/audit-local.mjs`，纯 Node 无浏览器）：结构检查 + 走线四铁律 + 系统页电缆标识 + 悬空端子，输出事实 JSON 与程序判定问题；
2. **你（AI）做工程判断**：按 `references/audit-rules.json`（18 条规则库）与 `references/audit-prompt.md`（审查角色/分工/输出契约），只补程序判不了的工程问题（控制逻辑、选型工况、缺失保护、规则未覆盖的明显缺陷）；
3. 合并输出**结构化问题清单 + 分级报告**（error/warning/info），给修复建议。

> 与产品内「电气设计视图 → AI 审图按钮」的关系：规则库与提示词同源（`ElectricalModule/Resources/Prompts/{audit_rules.json,postrule.md}` 的 skill 化拷贝），产品侧面向**当前画布**且用 WebView 导出语义数据；本 skill 面向 **.elecproj 文件**、可离线跑，Chat/CLI 场景随时可审。

## 何时使用

- 用户要求"审图 / 审查图纸 / 检查这张电路图 / 帮我看看有没有问题 / 复核接线 / 审计电气图"
- 生成图纸后要一份独立复核（与生成技能 `electrical-schematic-gen` 的 `--diag` 体检互补：那个是生成器自检，这个是审查员视角）
- 用户给一个 .elecproj 路径要求评估

## 工作流（严格按序）

### 1. 定位图纸

- 用户给了路径就用它；
- 没给路径就在工作区找：`ListDirectory` 看 `<工作区>/ElectricalDesign/*.elecproj`（或 `src/ElectricalModule/Resources/*.elecproj`）；
- 产品正在运行且用户说"当前图纸"：提示用户先保存，或到 `http://127.0.0.1:5567/` 导出/直接给路径（skill 只审文件，不读画布）。
- 找不到就停下问用户要路径，**不要猜**。

### 2. 本地检查（必做，先跑）

```bash
node scripts/audit-local.mjs <工程.elecproj> --json audit-facts.json
```

- 看 stdout 摘要：`程序判定: N error / M warning`；
- 完整事实（devices/wires/nets/potentials/programFindings）在 `--json` 输出里，供第 3 步使用；
- 退出码：0=无 error；1=有 error；2=用法/文件错误。

**脚本已覆盖（不要重复报告）**：`NODE_ID_DUP`、`EDGE_NODE_MISSING`、`EDGE_PORT_MISSING`、`EDGE_SELF_LOOP`、`NODE_ISOLATED`、`WIRE_EMPTY`、`DANGLING_PORT`（悬空端子）、`WIRE-IRON-01~04`（端口不对齐/斜线/自身折弯）、`CABLE-SPEC-MISSING`、`CABLE-SLANTED`。

**判读口径**（重要，避免误报）：
- schematic 页导线上带 `vertices` **不等于**违规——共线途经点是合规蓝本的正常数据；只有线段方向发生变化（H↔V 换向）或出现斜线段才算违反铁律②/④。
- 系统电缆连接图（system 页）**豁免对齐类铁律**（两端天然不对齐，允许正交弯折），但仍不得有斜线电缆，且每根电缆必须挂标识（规格+用途，铁律⑤）。
- `DANGLING_PORT` 是 warning 不是 error；母排预留端子、中断点、PLC 备用通道属常见合理项，你可以在报告里汇总说明，不必逐条放大。

### 3. AI 工程判断（本 skill 的核心价值）

把 `--json` 的事实读进来，然后：

1. 读 `references/audit-rules.json`——只引用其中存在的规则 id；
2. 按 `references/audit-prompt.md` 的角色、审查重点、判断原则与**输出 JSON 格式**执行；
3. 输入事实以脚本输出的 `devices`/`wires`/`nets`/`potentials`/`programFindings`/`unknowns` 为准——**只依据事实下结论，没有的信息不要假设**；
4. 程序已判定的问题（`programFindings`）不要重复；对其中"需人工确认"类的项，能判断是合法设计的（如换相回路）输出一条说明性意见。

### 4. 合并输出报告

```
审图报告：<文件名>（N 页 / 器件 D 个 / 导线 W 条）
├─ 本地程序判定：error X / warning Y
├─ AI 工程判断：error A / warning B / info C
└─ 汇总
```

- **结构化清单**：每条 = `severity | ruleId/code | targetId(器件:端子) | 问题 | 建议`；error 在前，同一器件的问题合并；
- **报告正文**：按"必须处理（error）/ 建议处理（warning）/ 提示（info）"分组，每条给出现实依据（evidence）；没有问题就明说"未发现问题"，不要凑数；
- 最后给**修复建议优先级**：先 error（安全/铁律），再 warning；
- 交付时用 `present_files` 出示报告文件（把 JSON 清单 + Markdown 报告落盘再出示）。

## 复用资产

| 资产 | 用途 |
| :--- | :--- |
| `scripts/audit-local.mjs` | 本地检查（结构/悬空/铁律/电缆标识），输出事实 JSON |
| `references/audit-rules.json` | 18 条工程规则库（id/severity/standard/check），与产品内 AI 审图同源 |
| `references/audit-prompt.md` | 审查角色、输入事实字段表、审查重点、输出 JSON 契约 |
| `references/elecproj-schema.md` | .elecproj 提取 schema（Pages→JsonContent→cells），改脚本时查 |

## 排错速查

| 症状 | 根因 / 修法 |
| :--- | :--- |
| 退出码 2 | 文件不存在或不是合法 .elecproj JSON（确认路径/后缀） |
| "页面 JsonContent 解析失败" | 该页 JsonContent 是损坏/非 JSON 字符串——按 error 报给用户 |
| 端口坐标算不出（IRON-01 大面积误报） | 节点 ports.items 缺失且无 `data.portBase`：检查该页是否老格式图纸；脚本按"算不出就跳过对齐判定"处理 |
| 规则 id 不存在 | 只引用 `audit-rules.json` 里的 id；未覆盖的问题用 `none` |
| 图纸在画布上还没保存 | 本 skill 只审文件；让用户先保存 .elecproj 或提供路径 |
| 与产品按钮结果不一致 | 产品侧还跑 C# 规则引擎（CircuitAnalyzer/RuleEngine，电位/电机回路/电压等级推导），本 skill 的事实更朴素——涉及这些深度的结论以事实为界，拿不准就 `info` + `needsHumanCheck` |
