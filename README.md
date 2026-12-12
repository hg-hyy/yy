# TestStudio

> AI 驱动的测试平台：把「需求文档 → 测试方案 → 测试用例 → 自动执行 → 测试报告」串成一条可审计的流水线。
> 前身代号 `TestFrameworkApp`（旧文档里的项目名），现名 **TestStudio**。

TestStudio 不是通用编码 Agent，而是**垂直测试 Agent 平台**：它真正擅长的是「驱动真实系统做验证、留下可审计证据」——
浏览器自动化、接口/性能/稳定性/安全测试、SOS 文档与电气设计，以及贯穿全程的审批账本、成本计量与评测。

---

## 1. 核心能力

| 能力 | 说明 |
|---|---|
| 需求解析 | 导入 PDF / Word 需求文档，抽取正文与表格结构，进入全局上下文与知识库（RAG） |
| 方案生成 | 模板驱动（Markdown 模板），AI 按模板结构产出测试方案；源码编辑 + 实时预览双模 |
| 用例生成 | 按 Excel 模板**动态列对齐**（读取表头 → 强制 AI 输出的 JSON key 与列名一致），支持导入既有用例 |
| 自动执行 | 「观察—思考—行动」工具循环：DOM 快照 → 模型决策 → 工具执行 → 结果回灌，失败自动自愈重试 |
| 多类型测试 | 功能（浏览器/终端）、接口、性能、稳定性（监控）、安全（nuclei / AWVS） |
| 证据留痕 | 每步截图、工具调用日志、Token/费用账本、会话事件流，可回放可审计 |
| 报告汇总 | 执行结果汇总与套件报告（`run-sut-suite`）；产品内独立报告页仍待补 |

---

## 2. 工作流

```
需求文档 → 测试方案 → 测试用例 → 方案评审 → 测试执行 → Bug 回归 → 测试报告 → 定版评审
```

| # | 环节 | 现状 |
|---|---|---|
| 1 | 阅读开发需求文档 | ✅ PDF / Word 解析 + 知识库检索 |
| 2 | 生成测试方案 | ✅ 模板驱动，Markdown 产出 |
| 3 | 编写测试用例 | ✅ JSON 存储，按 Excel 模板列名对齐，可导出 |
| 4 | 测试方案评审 | ◐ 编辑器内人工评审 + AI 助手改写，无强制评审闸门 |
| 5 | 测试执行 | ✅ 浏览器 / 终端 / 接口 / 性能 / 稳定性 |
| 6 | Bug 回归 | ◐ 失败自愈 + 截图日志留证；无独立缺陷单系统 |
| 7 | 输出测试报告 | ◐ 套件报告与执行汇总已有，产品内报告页未做 |
| 8 | 定版评审 | ○ 人工环节 |

---

## 3. 功能页面

左侧 ActivityBar（`Core/Models/StudioViewCatalog.cs` 是唯一真源，AI 也按这张表导航）：

| 页面 | 说明 |
|---|---|
| 资源管理器 | 工作区 / 产品 / 版本 / 用例 / 方案 / 报告的树形浏览 |
| 功能测试 | 测试执行控制台：用例勾选、实时步骤、截图、失败重试 |
| 代码生成（录制） | 操作录制 → 生成可复用的 Playwright 脚本 |
| 安全测试 | 漏洞扫描（nuclei / AWVS）与结果查看 |
| 稳定性测试 | 长时间运行监控与异常捕获 |
| 性能测试 | 压测配置与结果 |
| 主机运维 | SSH 远程主机、部署包管理 |
| SOS 文档 | 在线文档与 SOS 平台对接 |
| 电气设计 | 原理图绘制、PLC 映射、元件库 |
| 思维导图 | 脑图 / 流程图 |
| 源代码管理 | Git 提交、分支、差异 |

另有 AI/编辑器内部导航的页面：首页、场景编辑、流程图。

---

## 4. 架构与技术栈

**四个宿主，同一套 Agent 内核：**

| 宿主 | 形态 |
|---|---|
| `TestStudio` | WPF 桌面（主产品） |
| `AgentHost` | 无界面宿主：`--tui` 终端界面、`--cli` JSON 事件流、Windows 服务（HTTP/SSE + AG-UI） |
| `AgentWebUi` | Web 前端（AG-UI 协议对接） |
| `ProtocolKit` | A2A / AG-UI 协议实现 |

**技术栈：**

- **运行时**：.NET 10（`net10.0-windows10.0.19041.0`）
- **UI**：WPF + Prism 9（DryIoc 容器）
- **Agent**：Microsoft Agent Framework 1.28（`Microsoft.Agents.AI`）+ Microsoft.Extensions.AI 10.11
- **浏览器**：Playwright 1.65，三引擎可切：**Chromium**（自带，可共享 CDP）/ **Moli** / **WebView2**
- **存储**：SQLite + sqlite-vec（向量检索）、Newtonsoft.Json
- **表格与文档**：ClosedXML / MiniExcel / NPOI / PdfPig
- **扩展**：MCP 客户端（`ModelContextProtocol`）、技能包（SKILL.md）、子 Agent 定义、A2A 服务端

**20 个工程目录**：4 宿主（上表）+ 12 业务模块（Test / Chat / Log / SoS / Electrical / Security / Deploy / Git / Mind / Explorer / Editor / TestMind）+ 4 底座（Core / Shared / Tools / Agent）。

---

## 5. 模型接口：四种协议

AI 配置里每一条模型都要选**协议**，它唯一决定请求路径、鉴权头与 body 形态：

| 协议 | 端点 | 用途 |
|---|---|---|
| `OpenAI`（默认） | `…/v1` | 一切 Chat Completions 兼容端点（DeepSeek / Qwen / GLM / one-api / LiteLLM） |
| `OpenAIResponses` | `…/v1`（自动拼 `/responses`） | 走 `/v1/responses`，需端点明确支持 |
| `Gemini` | `…/v1beta` | 原生 `generateContent` / `streamGenerateContent` |
| `Anthropic` | `https://api.anthropic.com` | 原生 `/v1/messages`（含 prompt cache、thinking） |

细节与排障见 [`docs/ai-protocols-2026-12-07.md`](docs/ai-protocols-2026-12-07.md)。

---

## 6. 数据存储

默认数据根：`%USERPROFILE%\TestStudio`（优先级：`--data-root` → `TESTSTUDIO_DATA_ROOT` → `portable.txt` → 用户目录）。

```
<数据根>/
├── config.json               # 工作区、AI 模型、各类开关
├── Workspaces/<工作区>/<产品>/<版本>/
│                             # 用例、方案、报告、模板、截图
├── KnowledgeBase/            # 知识库源文档 + 索引（rag.db）
├── skills/                   # 用户级技能（个人技能 + 个人装的 MCP，跨工作区）
├── sessions/ chatMemory/     # 会话与长期记忆
├── logs/                     # 运行日志、审批配置、Token 用量、笔记
├── sosCaches/ electricalProjects/ components/
└── eval/ pending-queue/ workflow-checkpoints/
```

发行资产（内置技能、模板、工具 exe）在**安装目录**下，只读引用，不复制进数据根。
完整约定见 [`docs/data-root-conventions.md`](docs/data-root-conventions.md)。

---

## 7. 构建、运行与验证

```bat
build.bat                 :: 快速编产品（-m:4，10~30s）
build.bat -all            :: 编整个 slnx
build.bat -strict         :: 提交门禁：分析器全开 + 强制 Rebuild，要求 0 warning / 0 error

:: 运行
src\TestStudio\bin\Debug\net10.0-windows10.0.19041.0\TestStudio.exe

:: 无界面宿主
src\AgentHost\bin\Debug\net10.0\TestStudio.AgentHost.exe --tui
src\AgentHost\bin\Debug\net10.0\TestStudio.AgentHost.exe --urls http://127.0.0.1:5280
```

**测试与门禁：**

```bat
Tests\StudioTest\bin\Debug\net10.0-windows10.0.19041.0\Test.exe          :: 全量（3,100+ 条）
...\Test.exe -class "StudioTest.AiProtocolTests"                          :: 按类跑
```

另有 96 个 `src/*/tools/verify-*` 验证夹具，覆盖协议、工具审批、数据根、技能 overlay、MCP、引擎契约等。

**首次使用**：启动 → AI 配置里新建模型（选协议、填端点/Key/模型名）→ 选工作区 → 导入需求文档。

---

## 8. 文档

入口：[`docs/README.md`](docs/README.md)（索引，标注每份是「当前有效」还是「历史」）。

| 想了解 | 看这份 |
|---|---|
| 构建、门禁、工具收敛、排错 | `docs/operations-manual.md` |
| 架构与工具全景 | `docs/agent-architecture-20261119.html`（先看 §G「2026-12 变更」） |
| 一条消息怎么变成答案 | `docs/agent-architecture.html` |
| Agent 实现全栈调研 | `docs/agent-implementation-deep-dive-2026-12-07.md` |
| 与主流 Agent 的差距与优化方案 | `docs/agent-vs-mainstream-2026-12-07.md` |
| 模型协议配置 | `docs/ai-protocols-2026-12-07.md` |
| 数据根约定 | `docs/data-root-conventions.md` |

---

## 9. 路线图

近期只押三件事（详见 `docs/agent-vs-mainstream-2026-12-07.md`）：

1. **把执行关进沙箱** —— 从「审批兜底」走向「沙箱先行」（三档策略 + 文件/网络隔离）。
2. **把任务做成一等公民** —— 任务中心、离开客户端后继续跑、断点恢复。
3. **把能力暴露成 MCP / SDK** —— 让 CI 与其他 Agent 能把 TestStudio 当测试能力节点调用。

其余（hooks、插件包、跨平台内核、质量看板、独立报告页、多语言）挂在这三件事之后。
