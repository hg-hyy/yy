---
name: yy-api
version: 1.0.0
description: yy 的 API 参考（对齐 Claude Code 的 /claude-api）：斜杠命令、工具清单、配置项、数据目录布局、权限模型。当用户问"yy 有哪些命令/工具/配置在哪/怎么改模型或工作区"时使用。
license: MIT
compatibility: 纯文档，无外部依赖。
---

# yy API 参考

## 斜杠命令（TUI）

| 命令 | 作用 |
|---|---|
| `/help` | 列出全部命令 |
| `/plan` | 切换计划模式（先出计划不动手；ExitPlanMode 走审批） |
| `/auto` | 切换审批模式（逐个询问 / 自动）；`/auto clear` 清空项目白名单 |
| `/model` | 列出模型；`/model <名>` 当场切换（不退出、不改配置） |
| `/ws` | 列出工作区；`/ws <名>` 当场切换 |
| `/resume` | 列出最近会话并切换 |
| `/new` | 开新会话 |
| `/rewind` / `/undo` | 回退本会话的文件改动 |
| `/compact` | 手动压缩当前会话（未到阈值不会真压） |
| `/context` | 看上下文用量、审批模式、技能/MCP 开关 |
| `/cost` | 看本轮工具调用次数与停止原因 |
| `/last` | 看最近几次工具输出的全文 |
| `/think` | 切换思考内容折叠/展开 |
| `/verbose` | 切换详细输出 |
| `/img` | 附加图片 |
| `/mcp` | 看 MCP 服务器状态 |
| `/exit` / `/quit` | 退出 |

## 工具清单（按用途分组）

**文件与检索**
`ReadFile`、`CreateFile`、`EditFile`、`WriteJsonFile`、`ListDirectory`、`GlobalSearch`、`ReadExternalFile`

**执行**
`RunShellCommand`、`RunScript`、`RunPythonSandbox`、`RunInTerminal`、`SendTerminalCommand`

**浏览器**
`BrowserOpen`、`BrowserClick`、`BrowserType`、`BrowserGetText`、`BrowserEval`、`BrowserScreenshot`、`BrowserClose`

**测试执行**
`RunSelectedTestCases`、`GetExecutionStatus`、`GetAvailableTestCases`、`StopTestExecution`、`ResetExecutionState`、`CheckRun`、`IngestRun`

**性能**
`RunPerformanceTest`、`GetPerformanceResult`

**技能与 MCP**
`ListSkills`、`CreateSkill`、`InstallSkill`、`UninstallSkill`、`SetSkillEnabled`、`GetFormattedSkillsList`、`ListMcpServers`、`ControlMcpServer`、`GetFormattedMcpList`

**调度与杂项**
`ScheduleTask`、`CancelScheduledTask`、`ListScheduledTasks`、`GetCurrentDateTime`、`GetActiveToolsList`、`OpenResource`、`SwitchView`、`GetCurrentView`、`SetPanelStatus`

> 工具是**按意图路由**挂载的，不是全部常驻。想知道"本轮到底有哪些"，让模型调 `GetActiveToolsList`。

## 配置项（`{数据根}/config.json`）

| 键 | 说明 |
|---|---|
| `aiModels` | 模型字典，键是用户起的名字（如 `yzs`），值是端点/密钥/模型名 |
| `lastModelName` | 上次用的模型键（粘性，`AiModelResolver` 优先它） |
| `currentWorkspaceName` | 当前工作区 |
| `workspaces` | 工作区字典，值是 `WorkspaceModel`（含产品/版本） |
| `workflowCheckpointEnabled` | 生成链断点续跑开关（默认开） |

## 权限模型

审批是**四档滑梯**：

| 档 | 作用域 | 存续 |
|---|---|---|
| 1 允许一次 | 单次 | 立即失效 |
| 2 本会话 | 进程内 | 退出即失效 |
| 3 本项目 | 仓库 | 持久化到 `.teststudio/approvals.json` |
| 4 拒绝 | — | — |
| 5 本项目仅某前缀 | 命令前缀（如 `git`） | 持久化 |

**优先级**：Deny 规则 > 项目白名单 > 会话白名单 > 逐次询问。`Prohibited` 档的工具**根本不进审批**（不问、不批、不执行）。

## 数据目录（默认 `%USERPROFILE%\TestStudio`）

| 目录/文件 | 内容 |
|---|---|
| `config.json` | 模型/工作区/开关 |
| `mcp.json` / `mcp_state.json` | MCP 配置与启用状态 |
| `skills/` | 用户级技能（覆盖内置同名） |
| `DefaultSkills/` | 内置技能（随包分发） |
| `.teststudio/approvals.json` | 项目级审批白名单 |
| `sessions/sessions_index.json` | 会话索引（`/resume` 读它） |
| `logs/` | 运行日志、审批记录、任务状态 |

## 常用操作

**换模型**：`yy --model bszs`（本次）或改 `config.json` 的 `lastModelName`（永久）。
**换工作区**：`yy --workspace test`（本次）或改 `currentWorkspaceName`（永久）。
**TUI 内切换**：`/model <名>`、`/ws <名>`（不退出、不写配置）。
