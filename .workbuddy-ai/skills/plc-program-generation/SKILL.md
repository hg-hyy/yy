---
name: plc-program-generation
description: TestStudio 项目「PLC 程序生成（TIA SCL）」能力的总入口。当任务涉及生成/修改/校验 PLC 程序、SCL 提示词、IO 清单提取、plc-program skill 产物或其回归测试时使用。涵盖 C# 生产链路（ElectricalDesignViewModel → SclPromptBuilder → SclStaticValidator）、skill 产物位置与 scl-cli 离线链路。
---

# TestStudio PLC 程序生成（TIA SCL）知识地图

## 三大真源（改规则必须同步）

| 真源 | 位置 | 管什么 |
|---|---|---|
| SCL 生成规则 | `src/ElectricalModule/Resources/Prompts/plc_tia_scl.md` | TIA SCL 方言、输出骨架、安全语义 |
| IO 提取/清单 | `src/ElectricalModule/Services/ElectricalService.cs`（`ExtractPlcIoContext(FromChannels)`、`DescribeDevice`）+ `IoListBuilder.cs`（`MakeSymbol`/`IoListValidator`/`IoListExporter`）+ `IoModels.cs`（`IoAddress`） | 拓扑提取、角色/触点判定、符号命名、地址口径、自检 |
| 静态检查 | `src/ElectricalModule/Services/SclStaticValidator.cs` | 25 类问题代码（CODESYS_* / TAG_UNQUOTED / SAFETY_UNUSED …），3 轮重试消息 |

## 应用内生产链路

`ElectricalDesignViewModel.ExecuteGeneratePlcCodeAsync`：前端 `window.scanAllPlcChannelsOnGraph()` → `ExtractPlcIoContextFromChannels` → `IoListBuilder.FromContext` → IO 清单确认对话框 → `CreateGeneralAgent("PlcProgrammer", ReadPlcTiaPrompt())` → 生成/`ExtractCodeBlock` → `SclStaticValidator.Validate` → 失败 `BuildRetryMessage` 重试（`MaxSclAttempts=3`）→ 带头部安全横幅存 `.scl` + 导 `tags.csv`。

## 已固化的 skill 产物（2026-10-15）

`src/Agent/Templates/DefaultSkills/plc-program/`（文件型 AgentFileSkill，随构建发布）：

```
plc-program/
├── SKILL.md                        # 智能体工作流：自检→确认闸门→生成→校验→≤3轮修正→交付
├── references/tia-scl-rules.md     # 与 plc_tia_scl.md 同源
├── references/io-list-schema.md    # io-list.json schema + 问题代码表
├── references/schematic-extraction.md  # .elecproj → io-list.json 提取规则（镜像 C#）
└── scripts/build_io_prompt.py      # 镜像 IoListValidator/IoListExporter/SclPromptBuilder
    scripts/validate_scl.py         # 镜像 SclStaticValidator（含 --retry-message）
    scripts/plc_common.py           # 地址口径/转义/levenshtein 共享helper
```

- 播种：`Agent/Services/SkillService.cs` `EnsureDefaultSkills()` 把 SKILL.md 目录树复制进工作区 `SkillTemplates/`（已存在不覆盖）；JSON 动态技能仍按原语义只在空目录时播种。
- 发布：`Agent.csproj` 的 `Templates\DefaultSkills\**` Content 项；运行目录即 `AppDomain.CurrentDomain.BaseDirectory/Templates/DefaultSkills`。

## 回归测试（改规则/改脚本后必跑）

```bash
python src/Agent/tests/plc-program-skill/run-tests.py            # A 正向 + B 反向变异 + C 与 C# 交叉验证
python src/Agent/tests/plc-program-skill/run-tests.py --skip-csharp
```

- B 层变异表即反向验证证据（11 个 SCL 变异 + 3 个 IO 变异，每个都必须触发预期问题代码）。
- C 层构建 `src/ElectricalModule/tools/scl-cli`，对同输入比对 Python 与 C# `SclStaticValidator` 的 findings 代码集合（当前 12/12 一致）。
- 注意：scl-cli 的 `JsonOpt` 无字符串枚举转换器，喂给它的 io-list.json 的 `Direction` 必须是数字（Input=0/Output=1）；skill 脚本两种形态都吃。

## 离线手工链路（不依赖 App）

```bash
dotnet run --project src/ElectricalModule/tools/scl-cli -- extract --nodes n.json --edges e.json --out out/
# 按 out/prompt.md 让模型写 .scl，然后：
dotnet run --project src/ElectricalModule/tools/scl-cli -- validate --scl x.scl --io out/io-list.json
```

## 红线

- 急停/过载逻辑不允许自动恢复运行；交付必须带「未经 TIA 编译、仿真和现场验证」横幅。
- 检查器会剥注释，禁止用注释/删逻辑骗过静态检查。
