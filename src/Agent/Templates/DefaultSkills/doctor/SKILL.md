---
name: doctor
version: 1.0.0
description: yy 环境自检（对齐 Claude Code 的 /doctor）：模型配置、工作区、MCP、技能、权限白名单、回收站积压、最近报错。当用户说"跑不起来/没反应/报错/检查环境/配置对不对"时使用。
license: MIT
compatibility: 需要 ReadFile / ListDirectory / RunShellCommand。全程只读，不改任何配置。
---

# yy Doctor

**铁律：只读。** 本 skill 只做诊断与取证，不改配置、不删文件、不重启服务。需要改动时先把方案交给用户确认。

## 检查顺序

按下面的顺序逐项检查，**每项都要给"证据"**（文件路径 / 命令输出 / 日志行），不要凭印象下结论。

### 1. 配置与模型

- 读 `{数据根}/config.json`（数据根见下方"路径约定"）。
- 检查 `aiModels` 非空；`lastModelName` 指向的键**确实存在于** `aiModels`。
- 若为空或指向不存在的键 → 报"没有可用模型"，并列出 `aiModels` 里真实的键。

### 2. 工作区

- 检查 `currentWorkspaceName` 是否在 `workspaces` 的键里。
- 不在 → 提示当前是"未设置工作区"，工具会退到数据根。

### 3. MCP

- 读 `{数据根}/mcp_state.json`，列出每个服务器的 `enabled` 状态。
- 读 `{数据根}/mcp.json`（若有）确认配置本身能解析（JSON 语法错误是最常见的"起了但没工具"）。

### 4. 技能

- 列 `{数据根}/skills`（用户级）与 `{数据根}/DefaultSkills`（内置）下的 `SKILL.md`。
- 数一下两边各多少个；同名时**用户级覆盖内置**。

### 5. 权限白名单

- 读 `{数据根}/.teststudio/approvals.json`（若存在）。
- 列出 `Rules`：每条是 `Tool` + 可选 `Prefix`。
- **提醒**：这里放行的工具不会再弹审批，是安全敏感项。

### 6. 回收站积压

- 跑 `python tools/clean-recyclebin/clean_recycle_bin.py`（**不加 --apply，dry-run**）。
- 输出里有 `$I=` 与 `候选删除=`。数量过万 → 提示"回收站被编译产物撑大，建议 --apply 清理"。

### 7. 最近报错

- 读 `{数据根}/logs/agent-host-*.log` 最后 100 行，筛 `error` / `Exception` / `失败`。
- 只报**最近 3 条**，带时间戳。

## 输出格式

先给一行结论，再给表格：

```
结论：<正常 / 有 N 个问题>
```

| 项 | 状态 | 证据 |
|---|---|---|
| 模型 | ✅/❌ | config.json 的 lastModelName=…，aiModels 有 … |
| 工作区 | ✅/⚠️ | currentWorkspaceName=… |
| MCP | ✅/⚠️ | mcp_state.json：x 启用 / y 禁用 |
| 技能 | ✅ | 用户级 N 个 / 内置 M 个 |
| 权限白名单 | ✅/⚠️ | approvals.json：N 条规则 |
| 回收站 | ✅/⚠️ | dry-run：$I=N |
| 最近报错 | ✅/❌ | 最近 1 条：<时间> <消息> |

## 路径约定

- **数据根**：默认 `%USERPROFILE%\TestStudio`（即 `C:\Users\<你>\TestStudio`）。若环境变量 `TESTSTUDIO_DATA_ROOT` 或启动参数 `--data-root` 存在，以它为准。
- **仓库根**：当前工作目录（`git rev-parse --show-toplevel` 或直接看有没有 `TestStudio.slnx`）。

## 常见症状对照

| 症状 | 先查 |
|---|---|
| "模型说了一堆但什么都没做" | 权限白名单 / 审批通道 / 工具是否挂载（`GetActiveToolsList`） |
| "报 400 / 上下文超限" | `aiModels` 的 `maxTokens` 与 `TokenBudget` 配置 |
| "起了但没工具" | `mcp.json` 语法 / `mcp_state.json` 是否全禁用 |
| "构建后磁盘暴涨" | 回收站积压（第 6 项） |
| "技能不生效" | 用户级与内置同名覆盖顺序（第 4 项） |
