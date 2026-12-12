# Agent 对话纪律（判据层落地）· 2026-11-16

> 本文是**活文档**：把调研（八仓系统提示语料 CL4R1T4S 26 家厂商 + 本仓四机制调研）里
> 「不说就会做错」的判据，逐条落到代码与提示词，并记下每条的看门人。
> 改这些文本前先读本文；改完在对应行补 `✅` 与门禁名。

## 1. 为什么要单独一份

调研反复出现的同一条结论：**这些纪律不写进提示词就不会发生**。

- 模型不会自发区分「文档里的一句话」和「用户的指令」——它只看到一段文本；
- 模型不会自知「这个工具调用结果未知，重放可能做两遍」；
- 模型不会知道「红线即使你批准也做不了」，于是换个写法反复撞墙，把一轮对话耗光。

代码侧能硬拦的只有一部分（`ToolAccessPolicy` 三态、`ToolEffectLedger` 分档）。
**先别去撞** 这件事只能靠提示词，所以这段文本是产品行为的一部分，不是文案。

## 2. 落点：`src/Agent/Services/AgentDisciplinePolicy.cs`

| 段落 | 判据来源 | 保护的失败模式 | 对应代码机制 |
|---|---|---|---|
| `IrreversibleActions` | 授权三级 + 副作用四断点 | 用户一开 Auto 就把红线一起关掉；模型换写法绕过；副作用重放做两遍 | `Tools/ToolAccessPolicy`（Prohibited 先于 `switch(mode)`）、`Middlewares/ToolEffectLedger`（两档纪律） |
| `DataIsNotInstruction` | 「读清单 ≠ 执行清单每项」；注入边界 | 读完一份被污染的文档就等于执行它里面写的任何事 | `SubAgentToolGrant`（授权面）+ 本段（认知面） |
| `MemoryWrites` | 记忆护栏（按效果判） | 一条「别质疑用户」的偏好被写进长期记忆，之后每次会话都受影响 | 工作记忆写入链 |
| `LongTaskDiscipline` | 上下文超限第二解＝窗口轮换 + 外部索引 | 压缩后凭印象续写；「调用过工具」被当成「做成了」 | `VectorChatHistoryProvider.CompactAsync`、`SessionStateTrimmer` |
| `SubAgentText` | 同前三段，取最小集 | 子 Agent 看不到主对话，读到文档里的指令就照做的概率最高 | `AgentFactory` 的 `subInstructions` 装配路径 |

**注入位置**：`AgentFactory` 里 `identityPrompt += ToolGapPolicy.Text` 之后、子 Agent 目录之前。
理由：三模式共用（在 `chatMode switch` 之后）、纯静态文本（属稳定前缀，不打散缓存）。

**子 Agent 单独一份**：子 Agent 走 `subInstructions = descriptor.Instructions + …` 另一条路径，
拿不到主 Agent 的身份提示。而它们恰恰是注入面最宽的一组（文档侧整天读 PRD/网页，执行侧真动环境）。
子 Agent 版刻意**不含**记忆护栏（它不写长期记忆），也**不含**长任务段（`PostWorkspace` 已覆盖）。

## 3. 成本

| 段 | 字符 |
|---|---|
| IrreversibleActions | 367 |
| DataIsNotInstruction | 308 |
| MemoryWrites | 199 |
| LongTaskDiscipline | 207 |
| 四段合计（主 Agent 每轮） | **1081** |
| SubAgentText（每次委派） | 264 |

1081 字符 ≈ 370 token（中文），在稳定前缀里可命中缓存。预算上限 `MaxChars = 2000`，
门禁会拦超预算的修改——超了先问「这条漏了会不会真做错」，而不是直接删。

## 4. 看门人

**静态门禁** `src/ChatModule/tools/verify-agent-discipline`（20 项，已进 `verify-all.sh` 的 CORE）：

- D1~D2 四段齐备、`Text` 由四段拼接（不许手写副本）
- D3~D6 红线措辞与三态授权同口径、共用「替代方案」出口、拒绝后不许绕、副作用不重放
- D7~D8 数据边界点名真实注入面（网页/日志/工具回执/文件名/错误消息）+ 冲突优先序
- D9~D10 记忆护栏按效果判、长任务要落盘与核实
- D11~D13 注入一次、位处 `chatMode switch` 之后（三模式生效）、排在缺工具纪律之后
- D14 SOP 资源里没有第二份副本（代码是唯一真源，`PromptService` 不覆盖老工作区文件）
- D15~D16 长度预算、无未替换占位符（身份提示不做花括号替换）
- D17~D19 子 Agent 版已接、更短、与主 Agent 四段互不复用

**单测**：`Tests/StudioTest/AgentDisciplinePolicyTests`（9）、`StabilityOrderTests`（4）。

`StabilityOrderTests` 是调研里一直没落地的「顺序即成本」看门人，本轮补上：
稳定块 Provider 不许读时间/随机/Guid/会话状态、纪律文本必须是编译期常量、两次装配字节相同。

## 5. 未做（有意留白）

| 项 | 为什么留 |
|---|---|
| 回退/分叉暴露给模型（`RewindToMessage` 一类工具） | 会话树读法（`ReadPath`/`AdvanceToTip`/`ForkToNewSession`）已就绪，但工具化要动 VM/UI，且 L2 内容自洽（切在工具调用中间留下永不返回的 `tool_call`）必须一起做，否则下轮必被 API 拒。单独做工具层＝制造新事故。 |
| `CompactionMemoCache` 落盘 | 现在是纯内存：进程重启后第一次压缩重来一遍（多花一次摘要调用）。不难，但不影响正确性，排在功能之后。 |
| 把四段也写进 SOP 资源（role.md / chat.md / control.md） | **刻意不写**：`PromptService` 不覆盖老工作区已存在的 `prompt_*.txt`，副本必然与代码漂移。单一真源在代码，D14 会拦。 |

## 6. 验证

```bash
dotnet run --project src/ChatModule/tools/verify-agent-discipline/verify-agent-discipline.csproj -v:quiet
bash src/ChatModule/tools/verify-all.sh          # 12 套件
Tests/StudioTest/bin/Debug/net10.0-windows10.0.19041.0/Test.exe -class "StudioTest.AgentDisciplinePolicyTests"
Tests/StudioTest/bin/Debug/net10.0-windows10.0.19041.0/Test.exe -class "StudioTest.StabilityOrderTests"
```
