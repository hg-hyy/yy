# 交叉验证：8 个主流 Harness × TestStudio 审计

> 对象文档：
> - **A**：`docs/Agent-Harness横向交叉验证-8个主流Agent×五层质量闸门.md`（926 行，2026-12-11 23:02）
> - **B**：`docs/agent-deep-audit-vs-claude-code-2026-12-11.md`（571 行，2026-12-11 21:37）
>
> 本文目的：**用 A 的行业判据去检验 B 的自评，用 B 的实测证据去检验 A 的结论**——互为对照组。
>
> 标注约定：`[A]` 来自 A 文 · `[B]` 来自 B 文 · `[实测]` 本文复核（命令与结果见附录）· `[推断]` 由代码路径推出、未运行验证

---

## 0. 一页结论

**A 给判据，B 给样本。合起来能得出三条单看任一份都得不到的结论：**

1. **门禁的第二遍最容易漏**——A 说"规则要写两遍"（7/8 收敛），B 实测 TestStudio 两层都有，但第二遍只覆盖弹窗路径，Auto 放行路径绕过它。判据要精确化成：**不是有没有第二遍，而是第二遍是否覆盖所有放行路径**。
2. **A 的"环境 > 指令需改写"，被 B 的 bug 精确验证**——B 的 `Auto 绕过 deny` 就是"指令层写得再厚，环境层绕过去等于没有"的实例。
3. **A 的三条预测在 B 上全部命中**：门禁因维护成本而腐烂（B 实测 10/30 红 + CI 空转）、可回滚必须配 git（B 只到文件级且未列入 P0/P1）、沙箱不覆盖 MCP（TestStudio 更糟：shell 本身不在沙箱里）。

**按 A 的 8 条最小门禁打分：TestStudio 5.5 / 8。** 唯一显著超过行业中位的是第 6 条（独立验证者）。

**但 A 的 8 条之外还有一条第 0 条：门禁的执行链。** B 的 P0 不是"缺哪条门禁"，而是"门禁红了没人知道"。执行链断了，后面 7 条写得再好也只是文档。

---

## 1. 两份文档的关系与证据边界

| | A | B |
|---|---|---|
| 视角 | **横向**：8 个产品之间比 | **纵向**：一个产品往死里挖 |
| 样本 | Claude Code / Codex / DeepSeek / opencode / Pi / Antigravity / WorkBuddy / QwenWork | TestStudio（1,503 个 `.cs` / 389,157 行） |
| 方法 | 官方文档 + 源码 + 官方博客，**排除二手评测** | 全仓静态阅读 + 实测构建 + 全量单测 + 30 套门禁逐套跑 |
| 证据等级 | A/B 级（一手文档），明确列出 6 条盲区 | 三类标注（事实/推断/外部声明），明确列出 8 条未验证项 |
| 弱点 | 没有"垂直领域 + 自建门禁体系"这一类样本 | 4 套红门禁未定位根因；未接真实模型 |

**互补点**：A 的样本全是通用 harness，B 的样本恰好是 A 缺的那一类（垂直领域、258 工具、自建审批与门禁体系）。所以 B 能测出 A 看不到的东西，A 能判出 B 自己低估的东西。

---

## 2. 三条双向证实

### 2.1 「规则写两遍」——成立，但要精确化

A 的结论：AGENTS.md（软）+ hooks/sandbox（硬）在 4 家同时存在，是行业事实标准。`[A]`

B 的实测：TestStudio **两层都有**——

- 软：`ProjectInstructions` 全局 → 工作区 → 子目录分层注入 `[B]`
- 硬：`HookAIFunction` 的 Pre/PostToolUse + `ToolAccessPolicy.Prohibited`（Auto 也绕不过）`[B]`

**但第二遍是漏的** `[B §5.2 缺口 B，推断]`：

```
AgentFactory.cs:921   IrreversibleAwareAutoApproval   ← 在 MAF 层直接放行
AgentService.cs:2015  ToolPermissionRules.Evaluate    ← 只在弹窗路径里调用
```

后果：**Auto 模式下，用户写的 `deny` 规则对 `CreateFile`/`EditFile`/`BrowserEval`/`RemoteHostExec` 等"非不可逆"工具不生效**，只对不可逆工具与危险命令生效。

**交叉验证的增量**：A 的 8 个产品里没有"多层放行"的复杂度（它们只有一个审批入口），所以 A 的判据停在"要写两遍"。只有自研体系才会出现"第二遍只覆盖部分路径"这种形态。**判据应改写为：门禁必须覆盖每一条能到达执行的路径。**

### 2.2 「环境比指令重要」——A 的改写被 B 的 bug 验证

A 说这条要改写：环境决定安全下限，指令决定质量上限，两者不是同一根轴，不能互相替代。`[A]`

B 的 `Auto 绕过 deny` 是这句话最干净的实例：**指令层（规则表）写得再细，环境层（auto-approval 路径）绕过去就等于没有。**

反向也成立。B 评价 TestStudio 的权限体系"完整度超过多数商业 Agent 的公开实现"`[B §5.1]`；A 的框架会补一句：**那只是指令层厚，环境层是空的**（沙箱只做进程收容）。两边说的是同一件事的两面。

### 2.3 「写的人不查自己的作业」——TestStudio 超过行业中位

A：5/8 有显式独立验证者（Codex `auto_review`、Antigravity `/teamwork` 四角色、Claude Code `/code-review`）。`[A]`

B：TestStudio 有三件套 `[B §8.3 ⑤]` `[实测]`：

| 组件 | 解决什么 |
|---|---|
| `ReviewProtocol` + `ReviewContextProvider` | 零上下文评审：连续两轮 clean、5 轮上限、只读白名单 |
| `DelegationLedger` | 派发台账（verdict / cause / gap），核对子代理是否真干了 |
| `WorkspaceProbe` | 派发前后 git 快照比对，抓"只读子代理偷偷写文件" |

**这是 TestStudio 唯一显著超过 A 样本中位的门禁**——A 的 8 个产品里没有一家同时具备这三样。A 自己也说"第 6 条的投入产出比通常高于第 3 条（lint 回路）"，TestStudio 恰好把注押在了第 6 条上。

---

## 3. A 预测、B 实测命中的三条

### 3.1 门禁因维护成本而腐烂

A：「门禁的维护成本，决定了它会不会被用起来。」`[A §7]`

B 的实测：**30 套门禁 20 绿 10 红，且没有任何自动化门禁在跑** `[B §7]`。腐烂的具体形态是**执行链断了**，不是没写测试：

| 断点 | 证据 |
|---|---|
| `verify-tool-gap` 连编译都过不了，仍留在 `verify-all.sh` 默认清单第 9 位 | `[B]` |
| CI 默认只跑 112 / 4,186 条（2.7%） | `ci.ps1:117-138` `[B]` |
| 远程在 Gitee，`.github/workflows` 不生效；Gitee Go 配置自带"step 待确认" | `[B]` |
| 假红源：`CodeOnly` 剥注释时把 `TestCases/*.json` 里的 `/*` 当块注释开始，吞掉整段代码，被 10 套门禁复制 | `[B §7.2]` |

**这是本文最重要的一条**：A 用 8 个产品得出"门禁会腐烂"的规律，B 用一个产品证明了腐烂的**具体机制**——不是能力不足，是**没有人在跑它**。

### 3.2 可回滚必须配 git——B 低估了

A：「没有一个产品的回滚是完整的……第 7 条（可回滚）必须配 git，不能只靠 harness。」`[A §9.6]`

B 的实测：TestStudio 的 checkpoint 是**文件级**、非 worktree、`append` 不备份 `[B]`。

**判定：TestStudio 落在 A 说的"不完整"桶里，而且 B 的路线图没把这条列进 P0/P1**——只在 §5 描述 checkpoint 时顺带提了一句。按 A 的 top-3 排序（2 拦破坏 / 4 拦泄露 / 7 兜底），这是 B 的一处漏项。

### 3.3 沙箱语义缺口——TestStudio 比行业更糟

A：「几乎所有产品的沙箱都不覆盖 MCP」`[A §9.3]`，列了 4 条：DeepSeek 只管文件、opencode/Pi 无沙箱、Claude Code 只覆盖 shell、Codex 不约束 MCP。

TestStudio 的位置更靠下：**连 shell 本身都不在沙箱里**。`SandboxPolicy.cs:22-26` 自述"JobObject 只做进程收容 + 资源上限，不做文件系统隔离"`[B]`；`RestrictedTokenSandbox`（635 行）/ `AppContainerSandbox`（353 行）存在但**没接进主执行路径** `[B，rg 只在 Sandbox 内部互相引用]`。

所以 A 的"沙箱不覆盖 MCP"对 TestStudio 是个更前置的问题：**批准一次 `RunShellCommand` = 全盘可读写 + 可外发**，审批是唯一防线。

---

## 4. 按 A 的 8 条最小门禁打分

| # | 门禁（A 的原文） | 判定 | 证据 |
|---|---|---|---|
| 1 | 指令文件单一真相源（根 + 目录级覆盖） | ✅ | `ProjectInstructions` 全局→工作区→子目录，超预算先丢外层 `[B]` |
| 2 | `PreToolUse` 硬拦截（危险命令 deny） | ✅ | `HookAIFunction` + `ToolAccessPolicy.Prohibited`（不看规则表，Auto 也绕不过）`[B]` |
| 3 | `PostToolUse` 机械校验（Edit/Write 后强制 lint） | ⚠️ | 机制存在（`HookAIFunction.cs:127`）`[实测]`；没看到 lint/typecheck 回路被接上 |
| 4 | 沙箱默认开 + 网络默认关 | ❌ | 无 FS 隔离、无网络管控；两个沙箱实现未接主路径 `[B]` |
| 5 | 受保护路径 deny（`.git`/`.env`/`.ssh`/云凭据） | ❌ | `ToolPermissionRules.cs` 与 `SandboxPolicy.cs` 里 **0 命中** `[实测]` |
| 6 | 独立验证者角色 | ✅✅ | `ReviewProtocol` + `DelegationLedger` + `WorkspaceProbe` `[实测]`，强于 A 样本的 5/8 |
| 7 | 可回滚（checkpoint 或强制 git） | ⚠️ | 文件级 checkpoint，非 worktree，append 不备份 `[B]` |
| 8 | 审计出口（OTel / 平台日志） | ✅ | 审批账本（请求-决定-耗时-nonce）+ 工具 trace + 计量 `[B]` |

**5.5 / 8**（⚠️ 计 0.5）。

**读法**：TestStudio 的门禁**数量**已超过行业最小集，短板集中在"限制损失"的三条（4/5/7），而这三条恰好是 A 说的 top-3 里的两条 + 成本最低的一条。

---

## 5. B 补了 A 的哪些盲区

A 的样本全是通用 harness，没有"垂直领域 + 自建门禁体系"这一类。TestStudio 作为这类样本，暴露了两个 A 看不到的问题：

### 5.1 超宽工具面是"懒加载"的副作用放大器

A 说上下文是唯一稀缺资源，8 个产品的解法都是按需加载。`[A §0 结论四]`

TestStudio 独立收敛到同一结论（258 个工具声明 → 常驻 22 + 路由 cap 28）`[B §3.2]`，但代价是 A 的样本规模不够、没暴露的：

- **注册分散 8 处**，漏一处就"面板勾了但调不到"（架构级设计债，不是纪律问题）`[B §4]`
- **工具描述本身占每轮输入 27%（约 3,540 token）**`[B §8.3 ②]`
- 路由靠关键词，长尾意图会多一次 `RequestTools` 往返

### 5.2 "懂原理"和"拿到收益"之间还有一层接线

A 谈的都是原理层（前缀缓存、Provider 排序）。B 给了一个接线级反例：

- TestStudio 把"稳定块在前、变化块在后"写成了 Provider 链的硬约束，还有 `PromptCacheMeter` / `CacheChurnDetector` 观测 `[B]`
- **但 Anthropic 客户端全仓 0 处 `cache_control`** `[B §5.5]` `[实测：grep -rc cache_control → 无命中]`

用 Claude 模型时，这套精心设计的前缀稳定性拿不到任何缓存折扣——**设计对、接线漏**。这是 A 的框架里没有的失效模式。

---

## 6. 合并后的处置顺序

A 说"只能做三条就做 2、4、7"（拦破坏 / 拦泄露 / 兜底）。TestStudio 有 2，缺 4 和 7。但 B 的实测说明还有一条**第 0 条**，且它必须排在最前：

```
第 0 条：门禁的执行链                      ← B 的 P0，A 的框架里没有
  ├─ 30/30 绿 + 全量 4,186 条进 CI（现在默认 2.7%）
  ├─ CodeOnly 换 Roslyn trivia（10 处同步），消灭假红源
  ├─ 门禁 exe 的二进制新鲜度检查（与 ci.ps1:84-97 同口径）
  └─ 修 BackgroundJobTests 的订阅竞态
        ↓
第 4 条：沙箱 + 网络默认关                 ← A 的 top-3 之一，B 的 P1
第 7 条：可回滚（checkpoint 或强制 git）    ← A 的 top-3 之一，B 漏了
        ↓
第 5 条：受保护路径 deny（成本最低）        ← 本次复核确认 0 命中
        ↓
B 的 P2：工具注册单一真源 / 拆 AgentService / 内核解耦
```

**为什么第 0 条排最前**：A 的整套门禁体系建立在"门禁会被执行"这个前提上。执行链断了，后面 7 条写得再好也只是文档。B 的 10 套红门禁就是这个前提失效的证据——**假红比假绿更伤**，它会训练人"门禁红了先怀疑门禁"。

---

## 7. 双方都没说、但影响最大的一条

A 的第三根轴"谁拥有会话"决定了并行/审计/远程的上限 `[A §3.3]`：单进程（Pi/Codex CLI）/ 服务端对象（opencode）/ 平台资产（QwenWork/WorkBuddy/Antigravity）/ 云端 workspace。

B 判定 TestStudio 是**单进程 + 会话库** `[B §8.1]`。

**但 2026-12-11 当天新增的 DeskTodo 任务板（任务即资产、闭环自动认领/验收）实际上把它推向了"平台资产"轴**——那一类产品的能力前提是：审计可导出、多端可见、任务级回滚。

**现在的实现是"用单进程的门禁去支撑平台资产的形态"**：

| 平台资产轴要求 | TestStudio 现状 |
|---|---|
| 审计可导出 | 有账本与 trace，但没有导出格式/保留期策略 |
| 多端可见 | TUI + Web + A2A 都能看，但会话归属仍在单进程 |
| 任务级回滚 | 只有文件级 checkpoint，且 append 不备份 |

这是两份文档都没覆盖的**错配**。这条轴一旦选错，后面所有门禁的形态都要跟着返工——**建议在动第 0 条之前先把这条轴定下来**（继续做单进程工具，还是做任务级平台），因为它决定第 7 条"可回滚"要做到什么粒度。

---

## 8. 未验证项与本文局限

1. **B 的 10 套红门禁未复跑**：本文引用其结论，未独立验证（A 与 B 都注明其中 4 套未定位根因）。
2. **Auto 绕过 deny 是代码路径推断**，B 自己也标了 `[推断]`；需要真实模型触发 Auto 路径才能确证。
3. **第 3、5 条的 ⚠️/❌ 只做了静态检索**：`PostToolUse` 是否有 lint 回路、受保护路径是否有别处兜底（如 hooks 脚本），未逐条追。
4. **A 的产品结论全部来自其自述证据**，本文未对 8 个产品做独立复核；A 已列出 6 条盲区（QwenWork 是作者运行环境、WorkBuddy 与 CodeBuddy 同内核无官方声明等）。
5. **未做同任务对照实验**：TestStudio 与任一产品的行为差异，本文只做静态判断。

---

## 附录：本次复核命令与结果

```bash
# 受保护路径（.git / .env / .ssh）是否在规则里
grep -rn '\.ssh\|\.env\|\.git' src/Agent/Tools/ToolPermissionRules.cs src/Agent/Sandbox/SandboxPolicy.cs
# → 0 命中  ⇒ 第 5 条 ❌

# Anthropic 前缀缓存断点
grep -rc "cache_control" --include=*.cs src/ | grep -v ":0"
# → 无输出  ⇒ 全仓 0 处，B 的 P1 成立

# PostToolUse 是否实现
grep -rn "PostToolUse" --include=*.cs src/Agent/
# → HookAIFunction.cs:121,127  ⇒ 第 3 条机制存在

# 独立验证三件套是否真实存在
ls src/Agent/Services/DelegationLedger.cs src/Agent/Services/WorkspaceProbe.cs
grep -rn "ReviewProtocol" --include=*.cs src/Agent/Providers/ReviewContextProvider.cs
# → 三者均在  ⇒ 第 6 条 ✅✅
```

**一句话收尾**：A 的判据证明 TestStudio 的门禁**数量够了**，B 的实测证明这些门禁**没在跑**。两份文档合起来的结论比任何一份都尖锐——**它不缺门禁，缺的是让门禁说话的那条链**。
