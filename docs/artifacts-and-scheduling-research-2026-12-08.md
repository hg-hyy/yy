# Artifacts 与定时任务调研（2026-12-08）

> 范围：核对 FreeHand 与 TestStudio 两项能力的真实实现，对照 Claude / Claude Code 的产品形态，给出可落地判断。
> 本轮只做调研，未改任何产品代码。

---

## 0. 结论先行

1. **定时任务：TestStudio 已经做得比 FreeHand 完整得多**，和 Claude Code 本地计划任务是同一形态（进程内、持久化、重启恢复）；**唯一实质缺口是 worktree 隔离**——Claude Code 可选"每次运行拿独立 Git worktree"，TestStudio 目前所有定时任务跑在同一工作目录（含未提交改动），多任务/与用户并发时会互相踩踏。这是值得做、且成本可控的一项。
2. **Artifacts：TestStudio 有"产物"，没有"工件"**。产物文件（方案/用例/报告、`artifact-builder`、任务账 `Artifacts[]`、A2A artifact）都有；但 Claude 意义上的 Artifacts（独立面板、实时更新、可编辑、可导出、可分享）完全没做。**不建议照搬**——Claude Code 的 Artifacts 是发布到 claude.ai 云端的分享页（需登录/付费/有审批），与 TestStudio 的本地优先、数据不出本机定位冲突。
3. **FreeHand 两项都没有**：artifact 19 处命中全是 CI/测试产物与文档措辞；"定时" 50 处全是 UI 防抖/超时/空闲计时器，无任何 cron 或计划任务入口。它不是这两项的参照物。

---

## 1. 术语澄清：Artifacts 是两层含义

| 形态 | 什么 | 出处 |
|---|---|---|
| Claude 网页 Artifacts | 对话旁的独立窗口：文档/幻灯片/设计/代码，可直接在里面编辑、导出 Word/PDF/PPT/HTML/MP4，集中存放在 claude.ai/artifacts | Anthropic 帮助中心 17153992 |
| Claude Code Artifacts | 把会话工作**发布成 claude.ai 上的实时交互网页**（2026-06 引入，v2.1.178+），随会话继续原地更新；可私密/组织内/公开链接 | `code.claude.com/docs/en/artifacts` |
| 本仓已有 "artifact" | ① A2A 协议的 `Artifact`/`DataPart`（远端 Agent 任务产物）；② `artifact-builder` Agent 产出的方案/用例/报告文件；③ 任务账 `TaskStateStore.Artifacts[]`；④ `AgentSessionLog.PurgeArtifacts`（会话日志清理） | 本仓源码 |

**判据**：前两者是"展示/分享层"，本仓的是"产物文件层"。名字相同，语义不同，不能混为一谈。

---

## 2. 定时任务：三方对照

### 2.1 FreeHand：没有
- 全仓 `cron|schedul|recurring|定时` 排除 UI 关键词后 **0 命中**。
- 出现的都是 `threading.Timer`（copilot 空闲关闭、suggestions 过期）和前端 `setTimeout`（防抖、hover、轮询），属于 UI 计时，不是任务调度。
- 结论：不是参照物。

### 2.2 Claude Code：三种调度形态

| 形态 | 运行位置 | 需要机器开启 | 最小间隔 | 隔离 | 触发 |
|---|---|---|---|---|---|
| `/loop` | 会话内 | 是 | 1 分钟 | 无 | 固定或动态间隔（动态由模型按观察选 1–60 分钟） |
| Desktop 本地计划任务 | 本机 | 是（App 开+唤醒） | 表单 1 小时 / 对话式 1 分钟 | **可选 Git worktree** | cron+一次性 |
| 云端 Routines | Anthropic 云 | 否 | 1 小时 | 新克隆 | cron / API / GitHub webhook |

关键语义：本地任务默认跑在工作目录**当前状态（含未提交改动）**，可勾选 Worktree 让每次运行独立；权限模式每任务可配；动态 `/loop` 30 天后过期；会话内触发的 publish 需额外审批。

### 2.3 TestStudio：已有完整实现

- `src/Tools/Services/TaskSchedulerService.cs`（308 行）：10 秒轮询、`scheduled_tasks.json` 持久化（数据根下）、重启恢复（Running→Waiting）、**30 分钟总时限**、**轮询重入闸**（防上一轮没跑完就重叠触发）、`async void` 异常自兜。
- `BuiltinTools.ScheduleTask/ListScheduledTasks/CancelScheduledTask`：`intervalMinutes=0` 单次、`1440` 每天、`60` 每小时；关机错过的点跳过不补跑。
- 执行体 `ExecuteToolInternal`：用 `TaskAgent` + skills 注入，装配期剔除需审批工具（无人值守没人点），整轮包 `AskUserPolicy.EnterUnattended()`（防半夜弹窗），固定标记判读 `TaskOutcome`。
- 启动接线 `App.xaml.cs:223` `scheduler.Start()`；G5 任务中心（TasksView）只是展示入口。

### 2.4 差距与建议

| 维度 | Claude Code | TestStudio | 判断 |
|---|---|---|---|
| 持久化 + 重启恢复 | ✅ | ✅ | 已具备 |
| 重复任务 + 错峰跳过 | ✅ | ✅ | 已具备 |
| 总时限 + 重入闸 | ✅ | ✅ | 已具备，且更细 |
| 无人值守（不弹窗） | 权限模式每任务配 | 装配期剔除+作用域 | 已具备，语义不同但等价 |
| **Git worktree 隔离** | ✅ 可选 | ❌ 跑在共享工作目录 | **真缺口，建议做** |
| 云端触发（关机器也跑） | ✅ Routines | ❌ | 不建议（本地优先定位） |
| 动态间隔（模型自定） | ✅ `/loop` | ❌ 固定间隔 | 低价值，可选 |
| UI 管理页 | ✅ Scheduled tasks 页 | ◐ 只有 AI 工具 + 任务中心展示 | 可做，但非阻断 |

---

## 3. Artifacts：三方对照

### 3.1 能落地的核心判据
Claude Code Artifacts 的本质：**把终端不擅长展示的产物（带注释 diff、仪表盘、方案对比、调查时间线）发布成一个实时网页**。三个硬约束：① 需要 claude.ai 登录与付费计划；② 单页、无后端；③ 发布有审批门（plan mode / 能力声明 / 公开分享都要问）。

### 3.2 TestStudio 已有 vs 缺什么

| 能力 | 现状 | 落点 |
|---|---|---|
| 产物文件生成 | ✅ `artifact-builder` Agent + `RunScript`/`WriteJsonFile`/`CreateFile` + `VerifyFileExists`，约定 `artifacts/index` 清单、`artifacts/blocked` 缺项 | `src/Agent/Templates/DefaultAgents/artifact-builder.md` |
| 任务账产物路径 | ✅ `TaskStateStore.Artifacts[]`（重跑前先核实） | `src/Core/Services/TaskStateStore.cs:50` |
| A2A 产物提取 | ✅ `A2AProtocol.AppendArtifact` 展开 Artifact/DataPart/任务状态，不丢内容 | `src/Agent/Services/A2AProtocol.cs:275-560` |
| 产物清理 | ✅ `AgentSessionLog.PurgeArtifacts` 只删三种已知产物、文件名 Sanitize、单文件 try/catch | `src/Core/Services/AgentSessionLog.cs:386` |
| Web 内联预览 | ✅ 图片/Markdown/PDF(30MB)/CSV(2MB)/TSV，HTML/SVG 按源码展示不执行（FreeHand 能力，TestStudio 部分具备） | 需核对 `AgentWebUi` 预览组件 |
| **独立工件面板 / 实时更新 / 版本历史 / 导出 / 分享链接** | ❌ | 无 |

### 3.3 建议

- **不搬 Claude Code 的云端发布**：需要 claude.ai 账号 + 服务端托管 + 公开链接，违反本地优先与数据不出本机。
- **可搬"展示层"思路，用本地形态**：给产物文件加一个本地预览面板（Markdown/HTML 源码/PDF/CSV 已有基建），挂到现有 G5 任务中心或 Web 侧栏。但这是 UI 增强，不是新内核能力。
- **`artifact-builder` 的纪律值得保留**：覆盖前先读、不像自己的就新建版本后缀、路径 VerifyFileExists、产物不含明文口令——这些已经工程化，无需重做。
- **优先级低于 worktree 隔离**：Artifacts 展示层是"锦上添花"，worktree 隔离是"多任务正确性"。

---

## 4. 落地建议（按优先级）

1. **P0：定时任务 worktree 隔离**（真缺口）
   - 在 `ScheduleTask` 加可选 `useWorktree`；执行时为任务创建独立 Git worktree，跑完保留或按策略清理（脏 worktree 绝不强制删——沿用 FreeHand workbench 的判据）。
   - 关键约束：任务账要记录 worktree 路径；`scheduled_tasks.json` 持久化要带该字段；重启恢复后路径失效要重建或明确失败，不能静默跑在共享目录。
2. **P1：定时任务 UI 管理页**（G5 任务中心加 tab）
   - 现状只有 AI 工具增删查，用户要看/改/取消得让 AI 做。加一个只读+取消的面板即可，编辑仍走 AI。
3. **P2：本地产物预览面板**（Artifacts 展示层，本地形态）
   - 复用现有 Web 预览基建，不引云端。仅当"产物看不懂"成为实际痛点时做。

---

## 5. 风险与边界

- worktree 隔离依赖仓库是 Git 仓库（非 Git 工作区要优雅降级：提示不支持，而不是失败或偷偷跑共享目录）。
- 定时任务与用户并发的风险已由重入闸 + 无人值守作用域控制，worktree 是隔离而非替代。
- Artifacts 任何"分享链接"形态都必须明确数据边界，不得默认公开。

---

## 6. 一句话收尾

**定时任务：补齐 worktree 隔离即可对齐主流；Artifacts：产物能力已够，展示层按需本地化，坚决不搬云端发布。**
