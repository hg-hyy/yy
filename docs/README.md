# docs 索引

> 最后整理：2026-12-07。
> 约定：**当前有效** = 现在照着做不会错；**历史** = 结论已进代码/记忆，留作追溯；
> **已删除** = 内容被新文档完整取代（见文末）。

## 先读这几份

| 文档 | 用途 |
|---|---|
| `operations-manual.md` | **操作手册**：构建、门禁、工具收敛、浏览器自动化、提示词维护、排错 |
| `agent-architecture-20261119.html` | 架构与工具全景（**先读 §G「2026-12 变更」**，正文数据截至 11-19） |
| `agent-architecture.html` | 消息流专题：一条消息怎么变成一个答案 |
| `handover-2026-12-09.md` | **交接快照（最新）**：当前状态、待办、风险；上一份 `handover-2026-12-07.md`（12-08 无独立 handover，见 `work-plan-2026-12-08.md`） |
| `cross-check-pi-freehand-2026-12-09.md` | Pi / FreeHand 交叉验证：22 项矩阵 + 报告建议逐条核对；P0 calltrace / P1 meter / P2 空回复重试**均已补** |
| `data-root-conventions.md` | 数据根约定（新增条目/改名/迁移必看） |
| `ai-protocols-2026-12-07.md` | **四种接口协议**（OpenAI 兼容 / OpenAI Responses / Gemini 原生 / Anthropic 原生）：怎么配、路径与鉴权、已知限制、活体验证结论 |
| `tui-assessment-2026-12-06.md` | 跨平台 TUI 评估：C# 可行（Spectre.Console），真正成本在**拆 Windows 依赖**，4~7 周 |

---

## Agent 运行时

| 文档 | 状态 | 说明 |
|---|---|---|
| `a2a-server-2026-12-01` / `a2a-grpc-binding-2026-12-01` | 当前 | A2A 服务端与 gRPC 绑定 |
| `a2a-official-pipeline-2026-12-01` | 当前 | 迁官方管线的判据 |
| `a2a-client-task-lifecycle-2026-12-01` | 当前 | 客户端任务生命周期 |
| `a2a-task-persistence-2026-12-01` | 当前 | 任务持久化（SQLite） |
| `a2a-resubscribe-and-push-2026-12-01` | 当前 | 断线续收与推送 |
| `agui-official-sdk-2026-12-01` | 当前 | AG-UI 事件层（**序列化必须用 `AgUi.JsonOptions`**） |
| `agui-frontend-tools-2026-12-01` | 当前 | 前端工具登记 |
| `agui-interrupt-resume-2026-12-01` | 当前 | 中断/恢复 |
| `agui-reasoning-context-2026-12-01` | 当前 | 推理上下文 |
| `agui-state-and-generative-ui-2026-12-01` | 当前 | 状态同步与生成式 UI |
| `protocol-audit-2026-12-01` | 当前 | 协议审计 |
| `multi-agent-design-v1` | 当前 | 多 Agent 设计 |
| `multi-instance-session-isolation-2026-12-01` | 当前 | 多实例会话隔离 |
| `agent-cross-source-version-2026-12-02` | 当前 | 跨源写回的版本戳 |
| `agent-evidence-and-accounting-2026-12-02` | 当前 | 证据与记账 |
| `agent-runtime-refactor-2026-12-04` | 当前 | 最近的运行时重构 |
| `agent-implementation-deep-dive-2026-12-07` | 当前 | Agent 全栈实现调研：规模量化、架构分层、关键设计、可维护性风险、阅读顺序 |
| `agent-vs-mainstream-2026-12-07` | 当前 | 与 Claude Code / Codex / Antigravity / Pi / OpenCode / ZCode 的差异、短板与优化方案；附录 C：MAF 框架风险评估（star / 版本节奏 / 包碎片化 / 升级税） |
| `agent-gap-verification-2026-12-07` | 当前 | **上文的逐条复核**：G1–G15 实测判定（11 成立 / 3 部分 / 1 推翻）、正确代码锚点、沙箱实现参考（Claude/Codex/MAF） |
| `mcp-cli-2026-12-07` | 当前 | `mcp add/list/get/remove` 命令行：落盘格式、`mcp_state.json` 联动、user/project 作用域、WinExe 附加控制台 |

### 历史（结论已进代码/记忆）

`agent-runtime-audit-2026-11-15`、`agent-runtime-postfix-testplan-2026-11-15`、
`agent-module-deep-audit-2026-11-29`、`agent-module-multiprotocol-audit-2026-11-30`、
`agent-host-deploy-and-usage`（部署仍有效，审计部分为历史）、`agent-hosts-bug-audit-2026-12-05`

---

## 工具系统

| 文档 | 状态 | 说明 |
|---|---|---|
| `tool-convergence-2026-12-06` | **当前** | 工具收敛全过程：安全 18→7、SOS 22→8、浏览器统一入口、自动穿透、label 定位、Vue 直设、通用执行 25→9 |
| `tool-mounting-optimization-2026-12-05` | 当前 | 按需挂载 + TTL + 条件常驻 |
| `prompts-sync-2026-12-06` | **当前** | 提示词同步 + systemarch 自动更新（脚本/门禁/技能） |
| `agent-tool-missing-diagnosis-2026-11-17` | 历史 | "实现了但拿不到"的诊断 |
| `agent-search-and-rebuild-2026-11-17` / `agent-search-background-2026-11-17` | 历史 | 搜索路由修复 |

---

## 浏览器与 SUT

| 文档 | 状态 | 说明 |
|---|---|---|
| `iframe-probe-fudao-2026-12-06` | **当前** | 富岛平台 iframe 实测：整页跳转 + iframe 重建、三层定位 |
| `sut-gap-report-2026-11-18` | 当前 | SUT 能力差距（moli vs Chromium） |
| `web-selection-design-v1` | 当前 | 元素选择设计 |
| `awvs-fdcsb-verification-2026-12-03` | 历史 | AWVS 验证 |

---

## 数据根

| 文档 | 状态 |
|---|---|
| `data-root-conventions` | **当前（必读）** |
| `data-root-2026-11-30` | 当前（设计） |
| `data-root-migration-audit-2026-11-30` | 当前（迁移审计） |
| `data-root-inventory-2026-12-02` | 当前（条目清单） |
| `default-templates-move-audit-2026-12-02` | 历史 |

---

## 构建与性能

| 文档 | 状态 | 说明 |
|---|---|---|
| `build-benchmark-local-2026-12-04` | **当前** | 本机（i5-10210U）最优 `-m:4` |
| `build-benchmark-ultra5-2026-12-03` | 当前 | **另一台机器**（Ultra 5 225H）基线，用于跨机对比 |
| `build-optimization-2026-11-30` | 当前 | 增量构建优化（复制完再删、WPF 双编译） |
| `ci-2026-12-02` | 当前 | CI 配置 |
| `test-suite-repair-2026-12-04` | 当前 | 测试套件修复 |

---

## 评测与治理

`agent-audit-framework-2026-11-17`（当前，审计框架）、`agent-budget-2026-11-17`（当前，预算/轮换）、
`agent-eval-metrics-2026-11-30`（当前）、`agent-gap-assessment-2026-12-04`（当前，差距评估）、
`agent-discipline-2026-11-16`（当前，纪律）、`agent-borrowing-backlog-2026-11-16`（历史）、
`agent-bug-audit-2026-11-17`（历史）、`avalonia-rewrite-assessment-2026-11`（历史，未采用）

---

## 其他

`sos-wire-protocol`（**当前**，SOS 协议）、`electrical-symbol-standard-v1` / `electrical-highlight-rules-v1` / `plc-mapping-spec-v1`（当前，电气规范）、
`provider-compat-matrix`（当前，模型/端点兼容）、`gitee-go-setup`（当前，Gitee Go 配置）、
`cleanup-global-styles-converters-2026-12-03`（历史）、`three-repo-capability-gap-2026-12-01`（历史）、
`repo-research-hindsight-freehand-2026-12-04`（历史）、`sqlite-retrieval-without-rag-2026-12-04`（历史）

---

## 2026-12-06 整理

| 文件 | 处置 | 理由 |
|---|---|---|
| `agent-architecture.html`（112KB） | **保留** | "一条消息怎么变成一个答案"——消息流专题，流程未变 |
| `agent-architecture-20261119.html`（184KB） | **保留 + 补全 §G** | 架构与工具全景。正文与图的数据截至 11-19，新增「2026-12 变更」章节：工具收敛、按需挂载、A2A、AG-UI、浏览器能力 |
| `handover-2026-11-29.md` | 删除 | 被 `handover-2026-12-02.md` 取代（同一分支的后续交接） |

> `handover-2026-11-29.md` 在 git 历史里（`git log --diff-filter=D -- docs/` 可查）。
> 两份架构 HTML 曾被我误判为"过时"而删除，已恢复——**图没重画，但 §G 补了之后的四类变化**，
> 读的时候先看 §G 再看正文。
