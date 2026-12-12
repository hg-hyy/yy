# TestStudio 优化方案（2026-12-11）

> 依据：`docs/agent-cross-validation-2026-12-11.md`（8 个 harness × 本仓审计的交叉结论）
> + `docs/agent-deep-audit-vs-claude-code-2026-12-11.md`（深度审计）
> + **2026-12-11 当晚在 AgentHost / DeskTodo 上的 16 个实测提交**（清单见附录 A）
>
> 标注：`[B]` 来自深度审计 · `[A]` 来自 8 harness 交叉验证 · `[实测]` 当晚动手改出来的 · `[推断]` 未运行验证

---

## 0. 进度（2026-12-12 更新）

**已拍板：走混合方案**（DeskTodo = 任务真相源，执行器无状态）。

| 项 | 状态 |
|---|---|
| A1 `--queue` 心跳（防双跑） | ✅ 每 30 秒 task-heartbeat，一轮结束停 |
| A2 `--queue` 每任务新会话 | ✅ 注入 `/new`，上下文不再串 |
| A3 验收收敛成一份 | ✅ `LoopRunner.Settle` 改调 `TaskEngine.Verify`，删掉重复规则 |
| A4 板上弱判据任务 | ✅ #18 已 drop（判据只查存在，无法证明内容） |
| B6 `CodeOnly` 假红源（10 处） | ✅ 单遍扫描，`//` 优先于 `/* */`；verify-agent-budget 转 35/0 |
| B7 CI 默认跑全量 | ✅ 4,186 条进 CI，`-FastTests` 才退回 112 条 |
| B9 `BackgroundJobTests` 竞态 | ✅ 订阅 + 轮询双路；13/13、0.98 秒（原 15 秒超时） |
| B5 门禁全绿 | ✅ **30/30**（会话开始 20/30）。十套转绿，末两套是"桩没接新通道" |
| B8/B10/B11/B12 | ⬜ 未动 |
| C14 `--headless` | ⬜ A1/A2 已备好前提，未做 |
| D 全部 | ⬜ 未动 |

---

## 0.1 一句话诊断

**它不缺能力，缺两样：边界契约、执行链。**

- **能力**（垂直链路、成本账本、审批账本、独立评审三件套）已经**超过行业中位** `[A §4]`——8 条最小门禁打分 5.5/8，其中第 6 条（独立验证者）显著超样本。
- **坏的两样**：跨边界传状态**没有契约**（当晚 4 类 bug 同源）、门禁**没人跑**（30 套 10 红、CI 空转 `[B §7]`）。

**排序逻辑**：执行链是 A 整套判据的前提 → 边界契约决定每次改动的成本 → 沙箱/受保护路径是 A 的 top-3 → 结构收敛最后做。**顺序反过来（先解耦内核、先砍工具面）会让前两阶段的收益被返工吃掉。**

---

## 1. 四类实测缺陷（当晚踩出来的，都有具体修法）

### 1.1 错误信息不给出路 —— 模型空转的根因

当晚实测三种拒绝，全都不告诉调用方"哪条路能走"：

| 拒绝 | 原文 | 模型的实际反应 |
|---|---|---|
| `run_skill_script` | `Skill 'dummy' not found` | 换 `doctor` 再试，再换 `sut-regression`，**5 次无效调用 + 5 次审批弹窗** |
| `CreateFile` | `无法解析目录分类 [docs]` | 不知道哪些分类可写，转去试 shell |
| `ReadFile` | `路径在工作区之外 [../docs/...]` | 不知道工作区根在哪，转去试技能脚本 |

> **工具的错误信息是给模型看的 API，不是给人看的日志。**

**修法**（当晚在 `SkillCallGuard` 上已验证有效）：拒绝时必须返回**可选值 + 下一步**。

```
[调用未执行] `dummy` 是占位符，不是技能名。
run_skill_script 的 skillName 只能取自已安装技能：electrical-schematic-gen、drawio、…
**不要重复同一个名字** —— 重试只会再失败一次，还会让用户白点一次审批。
```

**动作**：扫一遍所有 `return "错误：…"`，按"能不能据此自我纠正"分两档，不能的补清单/补下一步。
**验收**：抽 20 条拒绝路径，人工判断"模型看到后能否换一条合法路径"——≥18 条能。

### 1.2 跨进程边界无契约（3 个真 bug，同一类）

| 现象 | 根因 | 当晚修法 | 提交 |
|---|---|---|---|
| 子进程 `exit=5`、零输出、无日志 | 无控制台宿主（WinExe）起的子进程继承**无效 stdin 句柄** | 三处 `Process.Start` 都加 `RedirectStandardInput` + 立即 Close | DeskTodo `0d7b3ac`/`ea806f7` |
| agent 写 A、verify 在 B 找 | **cwd 没有单一来源**（agent 用它的 workspace 根，verify 用数据目录） | 新增 `WorkerCwd`，agent 与 verify 共用一份 | DeskTodo `dac15d8` |
| stderr 乱码 | OEM(936) 字节被当 UTF-8 解 | 读原始字节，UTF-8 严格解失败再按 OEM 解 | `ab1c17f9` |
| 命令行引号被层层剥离 | cmd / Start-Process / shell 各剥一层 | 只能改用 `--exec-file` 绕开 | DeskTodo `7d14ce8`（更早） |

**关键观察：这四个在 Linux 上、在终端里都不复现，只在「桌面宿主 + 管道」这条路径上出现。** 而这条路径正是产品的主路径（WPF 面板、TUI、任务板）。

**修法**：抽 `ProcessRunner` 收口所有 `Process.Start`（现在散在 `BuiltinTools` / `Worker` / `VerifyRunner` / `DeskTodo`），把三件事写死：

```csharp
// 1) stdin 永远重定向并立即关闭（无控制台宿主下子进程才拿得到合法句柄）
// 2) 编码按内容探测（UTF-8 严格 → OEM → Latin1），不依赖 chcp
// 3) cwd 必须显式传入，不允许隐式继承
```

**验收**：三条回归用例，**父进程是 WinExe**（不是控制台），分别在 Windows 上跑通；再加一条 Linux 用例证明不回归。

### 1.3 注册分散（B 说 8 处，当晚又验证两次）

- 加一个 `mcp` 子命令 → 改 `CliProtocol` + `Program` + `Cli` 分发
- 加一个中间件 → 改 `AgentFactory` 的 builder 链 + 单测桩

这是架构债，不是纪律问题。B 给的方向是源生成器/清单生成；**过渡期更便宜的做法**：加一个 `--verify-registration` 自检命令，把 8 个注册点声明成表，缺一处就红。

**验收**：`--verify-registration` 在 CI 里跑；新增工具只改 1 个文件（用脚本断言）。

### 1.4 假红源 `CodeOnly`（10 处复制）

`TestCases/*.json` 里的 `/*` 被当块注释开始，**吞掉后面整段代码** → 门禁报"代码里没有"，而代码里明明有 `[B §7.2]`。

**最小修法（10 分钟）**：先剥 `//`，再剥 `/* */`；或用 Roslyn `SyntaxNode.GetLeadingTrivia()`。

**这条不修，后面所有门禁的绿都不可信。** 假红比假绿更伤——它会训练人"门禁红了先怀疑门禁"。

---

## 2. 分阶段计划

> 原则：**先让门禁可信（0）→ 再收边界（0.5）→ 再补安全下限（1）→ 最后谈结构（2/3）**。

### 阶段 0：让门禁重新可信（本周）

| 动作 | 证据 |
|---|---|
| 修 10 套红门禁：编译（tool-gap）、崩溃（tool-approval/ask-user/bg-jobs/ui-perf）、断言漂移（budget/working-memory/plan-approval/agent-eval/subagent） | `[B §7.2]` |
| `CodeOnly` 换 Roslyn trivia（10 处同步） | §1.4 |
| 全量 4,186 条进 CI（串行），默认不再是 112 条（2.7%） | `[B §7.3]` |
| 门禁 exe 加"二进制新鲜度"检查（与 `ci.ps1:84-97` 同口径） | `[B]` |
| 修 `BackgroundJobTests.WaitForId` 的订阅竞态（先订阅后 Start） | `[B]` |

**验收**
- 门禁绿率 **30/30**，退出码全 0
- 全量单测 **0 failed**（skip ≤ 10，且每个 skip 带原因）
- CI 单次 ≤ 20 分钟；失败能 1 次点击定位到用例名
- `grep -c CodeOnly` 只剩 1 份共享库

### 阶段 0.5：边界契约（本周，**B 没有、当晚补的**）

| 动作 | 验收 |
|---|---|
| `ProcessRunner` 收口四处 `Process.Start` | 三件事（stdin/编码/cwd）只有一份实现 |
| WinExe 父进程的集成用例 ≥3 条 | 三条边界 bug 各有一条回归 |
| 工具拒绝路径补"可选值 + 下一步"（先改 20 条高频） | 20 条里 ≥18 条能自我纠正 |

**为什么排在这里**：它决定后面每次改动会不会再踩同一类坑。当晚 4 个 bug 里有 3 个属于这一类，且**都在主路径上**。

### 阶段 1：安全下限（2 周）

| 动作 | 对应 A 的门禁 |
|---|---|
| Windows：`RestrictedTokenSandbox` / `AppContainerSandbox` 接进 `ExecuteProcessAsync` 主路径 | #4 沙箱默认开 |
| Linux：明确声明"不支持沙箱"并写进启动日志/README（或引入 bubblewrap） | #4 |
| 受保护路径 deny：`.git` / `.env` / `.ssh` / 云凭据 | #5（当晚复核：`ToolPermissionRules` + `SandboxPolicy` **0 命中**） |
| 资源规则判定前移到 Auto 批准规则里 | 修 B 的 P1「Auto 绕过 deny」 |
| 轮换企微 Secret / 历史口令；`git filter-repo` 清理 | `[B §5.4]` |
| `config.json` 敏感字段 DPAPI 加密（读时迁移） | `[B]` |
| Web：内置 HTTPS 或强制反代（`X-Forwarded-Proto` 非 https 拒非回环） | `[B §5.3]` |

**验收**
- 越权写 5 用例（`..\..\Windows`、绝对路径、符号链接、UNC、环境变量展开）全拒
- 非回环 + 无 TLS → 启动失败（有单测）
- Auto 模式下 `deny` 规则命中率 100%（6 条新用例）
- `gitleaks` 全历史 0 命中

### 阶段 2：结构收敛（1 月）

| 动作 | 验收 |
|---|---|
| 工具/命令注册单一真源（源生成器或清单生成 8 处） | 新增工具只改 1 个文件 |
| 拆 `AgentService`：审批决策 / 流式消费 / 结局判定 三块独立可测 | `AgentService.cs` ≤1,200 行 |
| 工具路由从关键词升级为"目录 + 语义提示"，给出命中率 | 命中率 ≥95%（26 条 eval + 回放题） |
| Anthropic `cache_control` 接线（当晚复核：全仓 **0 处**） | `/cost` 能看到缓存命中率；Claude 模型单价下降 |
| `IAgentKernel` 抽象落地，MAF 变成默认实现之一 | 内核可替换（`kernel-decoupling-design` 的 L2 目标） |

### 阶段 3：平台资产轴的能力（按需，取决于 §4 的拍板）

| 动作 | 为什么 |
|---|---|
| 任务级回滚（不止文件级 checkpoint） | DeskTodo 任务板已经把形态推向"任务即资产"轴 |
| 审计导出（格式 + 保留期策略） | 平台资产轴要求"审计可导出"，现在只有账本没有出口 |
| 多端会话归属明确（谁拥有会话） | 现在是单进程 + 会话库，但 TUI/Web/A2A 都能看 |

---

## 3. 三条"不要做"

| 不做 | 理由 |
|---|---|
| 砍工具到十几个 | 258 个是垂直领域的价值。该优化路由，不是砍能力 `[B §8.4]` |
| 取消分类目录、改任意路径读写 | 那是安全模型的一部分。**该修的是"拒绝时给清单"，不是拆掉目录制**（当晚的 `CreateFile` 事件就是证据：问题不在目录制，在拒绝不给出路） |
| 只靠沙箱、取消审批 | Windows 上没有可用的 OS 沙箱（Claude Code 原生 Windows 同样不沙箱），审批是唯一防线 |

---

## 4. 需要先拍板的一个前提

交叉验证 §7 指出的错配：**TestStudio 是单进程架构，但 2026-12-11 新增的 DeskTodo 任务板把它推向「任务即平台资产」轴**（QwenWork / WorkBuddy 那一类）。

| 选择 | 后果 | 对计划的影响 |
|---|---|---|
| **A. 继续做单进程工具** | 会话是进程内存 + 一个库；门禁只需覆盖会话内 | 阶段 3 可跳过；重心在 0 / 0.5 / 1 |
| **B. 转做任务级平台** | 任务即资产：要审计可导出、多端可见、任务级回滚 | 阶段 3 提前到阶段 1 之后；第 7 条"可回滚"的粒度从文件级升到任务级 |

**这个决定不做，后面所有门禁的粒度都可能返工**——尤其是阶段 1 的沙箱边界与阶段 3 的回滚粒度，两者都取决于"一次任务的边界在哪"。

> **2026-12-12 已拍板：选 B 的"混合"形态，但明确画线——**
>
> ```
> DeskTodo       = 任务真相源（唯一）：队列、租约、判据、事件流
> AgentHost      = 无状态执行器：领 → 跑 → 交回，本地不留任务状态
> ```
>
> 三条硬约束（已落到代码）：
> 1. **执行器不落任务状态**：`yy --queue` 只做领/跑/交回，验收由 `task-verify` 在真相源侧跑
> 2. **验收只在真相源侧**：`LoopRunner.Settle` 与 `task-verify` 现在是同一份 `TaskEngine.Verify`
> 3. **工作目录由任务携带**：`--cwd` 跟着任务走，不再是执行器的全局配置
>
> 因此阶段 3 砍掉一半：只保留**任务级回滚**与**审计导出**，砍掉 RBAC / SSO / 多端一致性。

---

## 5. 局限

1. 阶段 0 的 10 套红门禁来自 `[B]` 的实测，**本文未复跑**；其中 4 套 B 自己也没定位到根因。
2. §1.1 的"模型看到后能否自我纠正"是人工判断，无量化指标；建议做成 eval 用例后再谈通过率。
3. 「Auto 绕过 deny」是代码路径推断 `[B]`，未用真实模型触发。
4. 阶段 1 的沙箱工作量取决于 Windows 版本（AppContainer 需 Win11 24H2+），本机是 Win10 21H2 → 只能用 `RestrictedTokenSandbox`，能力弱于 AppContainer。

---

## 附录 A：当晚的 16 个实测提交（证据链）

**TestStudio（11 个）**

| 提交 | 内容 | 归属缺陷 |
|---|---|---|
| `bcf9466c` | banner 上下留空行 + 提示行改写 | — |
| `8baa21c0` | 去掉 `▐(Y-Y)▌` 徽章 | — |
| `c1eea383` | `--queue` 队列模式（TUI 领 DeskTodo 任务） | 产品能力 |
| `e57cc1f3` | banner 下方留空行；队列提示静音 | — |
| `2c208eb0` | 审批提示符被画两次；新增 `/indent` `/color` | §1.2（状态与渲染抢行） |
| `9dcbb0e6` | 禁止用占位符调 `run_skill_script` | §1.1 |
| `49d0f65f` | `SkillCallGuard` + 审批不换提示符 + 队列静音 | §1.1 / §1.2 |
| `d037aeae` | 改成"必须先 `load_skill`"硬门槛 | §1.1 |
| `3141c6bd` | 横幅改单行（终端宽度无关） | — |
| `ab1c17f9` | 子进程输出按内容猜编码 | §1.2 |
| `dd60da97` | 交叉验证文档 | — |

**DeskTodo（5 个）**

| 提交 | 内容 | 归属缺陷 |
|---|---|---|
| `8486a93` | 打开面板即闭环 | — |
| `0d7b3ac` | 闭环搬进 C# 进程内（删 python 三件套） | §1.2（跨进程边界） |
| `ea806f7` | 删 python 脚本；worker 进程内直调 | §1.2 |
| `e1d4ef1` | 跨机推送用 C# TcpListener；MCP 搬 C# | 产品能力 |
| `dac15d8` | 工作目录贯穿 agent 与验收；空转要说清原因 | §1.1 / §1.2 |

## 附录 B：当晚复核命令

```bash
# 受保护路径（阶段 1 第 3 项的依据）
grep -rn '\.ssh\|\.env\|\.git' src/Agent/Tools/ToolPermissionRules.cs src/Agent/Sandbox/SandboxPolicy.cs
# → 0 命中

# Anthropic 前缀缓存（阶段 2 第 4 项的依据）
grep -rc "cache_control" --include=*.cs src/ | grep -v ":0"
# → 无输出（全仓 0 处）

# 独立验证三件套（8 条门禁第 6 条的依据）
ls src/Agent/Services/DelegationLedger.cs src/Agent/Services/WorkspaceProbe.cs
grep -rn "ReviewProtocol" --include=*.cs src/Agent/Providers/ReviewContextProvider.cs
# → 均在
```

---

**一句话收尾**：先让门禁说话（阶段 0），再让边界有契约（0.5），然后才是沙箱（1）与结构（2）——**顺序反了，收益会被返工吃掉**。
