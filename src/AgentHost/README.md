# TestStudio Agent Host（独立进程）

> **部署与使用手册**（给运维和同事看的版本）→ `docs/agent-host-deploy-and-usage.md`
> 本文件偏实现细节与踩坑记录。

把「Agent + 工具 + HTTP/SSE 入口」从 WPF 产品里搬出来单独跑。桌面面板照旧，两边用
**不同的会话 key**，互不串历史（`HostedAgentService` 按 key 隔离实例）。

## 为什么值得单独一个进程

| 产品进程内（原方案） | 独立宿主 |
|---|---|
| 必须先选工作区，服务端没人点 | 命令行指定工作区，随服务启动 |
| 崩了带走整个产品 | 崩了只影响服务，产品照常 |
| 关掉界面就没了 | 可注册成 Windows 服务常驻 |

## 发布 / 部署 / 运行

```powershell
# 1) 打部署包（单文件 exe + 运行时资产 + 安装脚本）
.\src\AgentHost\publish-host.ps1                 # 默认输出 src\AgentHost\bin\publish（在 bin 下，天然被 git 忽略）

# 2) 目标机器上：先跑一次（播种配置），再注册成服务（管理员）
.\TestStudio.AgentHost.exe --config <产品的 TestStudio\config.json>
.\install-host.ps1 -Port 5280 -Model deepSeek-V4

# 开发时直接跑（不发布）
dotnet build src/AgentHost/AgentHost.csproj -m:1
cd src/AgentHost/bin/Debug/net10.0-windows10.0.19041.0
.\TestStudio.AgentHost.exe --urls http://127.0.0.1:5290 --model deepSeek-V4
```

> `install-host.ps1 -DryRun` 只打印会执行的服务命令，不落任何改动（沙箱/只读环境可用它核对配置）。

### 装 MCP 服务器（`mcp` 子命令，等同 `claude mcp add`）

```bash
# 个人级（默认）：落到 <数据根>\skills\<name>.json —— 所有工作区都生效
TestStudio.AgentHost.exe mcp add pixelwise -- npx -y pixelwise mcp

# 项目级：落到当前工作区 Templates\SkillTemplates（只对这个工作区生效）
TestStudio.AgentHost.exe mcp add proj-tool --scope project -- npx -y foo

# HTTP/SSE 类
TestStudio.AgentHost.exe mcp add web --transport sse --url http://127.0.0.1:8080/sse -H "Authorization: Bearer xx"

TestStudio.AgentHost.exe mcp list
TestStudio.AgentHost.exe mcp get pixelwise
TestStudio.AgentHost.exe mcp remove pixelwise
```

- `--` 之后一律是子进程参数（`npx -y xxx` 里的 `-y` 不会被当成本命令的选项）。
- 会同时把该 id 在数据根 `mcp_state.json` 里置 `true`（否则重启后按默认 false 跳过启动 = "装了没反应"）。
- 产品主程序 `TestStudio.exe mcp add ...` 也支持（WinExe 会自动 AttachConsole 回父控制台）。
- 详细说明见 `docs/mcp-cli-2026-12-07.md`。

第一次运行会把产品那份配置**播种**进来（只补缺、不覆盖）：

```powershell
.\TestStudio.AgentHost.exe --config "C:\...\产品\TestStudio\config.json"
```

| 参数 | 说明 |
|---|---|
| `--urls` | 监听地址，默认 `http://127.0.0.1:5280` |
| `--token` | 共享令牌（`Authorization: Bearer` / `X-Api-Key`）；非本机监听时与 `--identity` 二选一 |
| `--identity` | 个人身份表 JSON（每人一个令牌 + 每日配额）；格式见 `identity.example.json` 与部署手册 6.8 |
| `--quota-requests` / `--quota-tokens` | 默认每人每天上限，0 不限；身份文件里的值优先。账落在数据根的 `quota.db`，重启不清零、同根多实例共享 |
| `--alerts` | 告警规则 JSON（配额阈值/事件计数/会话数，可选 webhook）；格式见 `alerts.example.json`，不配就不评估 |
| `--config` | 用产品的 `config.json` 播种（模型/工具/工作区都在里面） |
| `--workspace` | 指定工作区名（技能、提示词、用例都从这里读） |
| `--model` | 指定对话模型（配置里的键名，如 `deepSeek-V4`） |
| `--init-timeout` | 初始化超时分钟（默认 3）；超时后先起服务，`/v1/chat` 返回 503 直到就绪 |
| `--service` | 以 Windows 服务方式跑（无控制台，日志进 `TestStudio\logs`）；由安装脚本写入 binPath |

## 接口

| 方法 | 路径 | 说明 |
|---|---|---|
| GET | `/healthz` | `{"ok":true,"sessions":["web-…"]}` |
| GET | `/v1/sessions` | 全部会话 key（含桌面面板的 `wpf-panel`，如果同一进程里有的话） |
| GET | `/v1/workspaces` | 工作区列表：名称、磁盘路径、目录是否存在、产品/版本 |
| POST | `/v1/workspaces` | `{"name","description"}` 新建工作区（建目录 + 播种模板）；同名 409 |
| DELETE | `/v1/sessions/{key}` | 释放该会话的 Agent 实例（key 会自动补 `web-` 前缀） |
| POST | `/v1/chat` | `{"key","text","stream"}`；流式回 `chunk` / `approval_required` / `done`；头 `X-Workspace` 指定产物工作区 |
| POST | `/v1/approvals/{id}` | `{"approved":true}`；**404 = 这条审批已失效**（超时/已答复/连接已断） |
| GET | `/v1/approvals` | 当前挂着的审批（断线重连后拉一次） |
| GET | `/v1/usage` | 按会话 + 按人的 token 用量 |
| GET | `/metrics` | Prometheus 文本监控（同令牌；配额余量、按人用量、资源占用、告警计数） |
| GET | `/v1/alerts` | 告警规则摘要与最近触发记录（不回显 webhook/密钥） |

工具审批：会话创建时注入 `WebApprovalBroker`（SSE 推 + 回调 POST）。**没有 SSE 通道时
（非流式请求）审批立刻按 `NoChannel` 拒绝**，日志写 `[审批/NoChannel] …`，不会挂着等。

## 团队内部共用（单端口同源）

一个进程、一个端口、一个地址：`http://<本机IP>:5290`。同事用它打开就能聊，不用再管第二个
端口和跨域。

```powershell
# 1) 前端构建（源码就在 src\AgentWebUi；产物 dist 由宿主构建时拷进 TestStudio\web）
cd ..\AgentWebUi; npm install; npm run build

# 2) 宿主构建：会把 dist 拷到 <宿主>\TestStudio\web（每次先删干净再拷，避免旧 hash 堆积）
cd <仓库根>; dotnet build src/AgentHost/AgentHost.csproj -m:1

# 3) 对外监听（非 loopback 必须带 token，否则拒绝启动）
.\TestStudio.AgentHost.exe --urls http://0.0.0.0:5290 --token <令牌> --model deepSeek-V4 --data-root D:\TestStudioData
```

**数据根 `--data-root`**：不指定时数据在 `<exe>\TestStudio\`，也就是 `bin\Debug\...` 下面 ——
用户找不到，这是"生成的方案在哪"最常见的答案。部署时显式指到 `D:\TestStudioData` 这类目录，
工作区与全部产物都在那下面。装服务时用 `install-host.ps1 -DataRoot` 传同一个值，否则
服务一起来数据又跑回 bin 目录。

**工作区按会话隔离**（`ScopedWorkspace`，AsyncLocal）：前端以 `X-Workspace` 头指定，
`IStorageService.GetFolder/CurrentWorkspace/WorkspaceRoot` 优先读它；没有作用域时回落
`ConfigModel.CurrentWorkspaceName`，桌面行为一个字不变。

关键设计（改动前先看这三条）：

- **令牌在运行时注入 `index.html`**（宿主把 `window.__AGENT_RUNTIME__={"token":…}` 插进
  `<head>`），不打进 bundle ⇒ 换令牌只重启宿主，不必重编前端；页面 `Cache-Control: no-store`，
  否则浏览器会拿着旧令牌一直 401。
- **鉴权只拦 `/v1/*`**。静态页是浏览器直接取的，带不了 `Authorization` ⇒ 把静态也拦掉的表现是
  "打开一片 401 白页"。
- **前端地址推导**（`settings.ts` 的 `derivedAgentOrigin`）：页面端口就是 5290 ⇒ 用同源；
  否则用 `location.hostname:5290`。**不能注入固定 `127.0.0.1`** —— 同事打开页面时那是他自己那台机器。

防火墙：`node.exe` / `teststudio.agenthost.exe` 有程序级入站放行即可；用脚本装服务时
`install-host.ps1 -AllowRemote` 会自己开端口（域/专用网络）。

> **信任模型要说清**：bundle 和页面里都有令牌，任何人打开页面都能拿到 —— 它是"防误连/防外网"，
> **不是权限边界**。要区分"谁能做什么"得做多租户（见下节"仍然共享的"）；要跨网段用请配 TLS 反代
> 并限制来源 IP，别把 5290 直接映射到公网。

## 注册成 Windows 服务

```powershell
# 只监听本机（最常用）
.\install-host.ps1 -Port 5280 -Model deepSeek-V4

# 对外提供服务：必须给强口令，脚本会自动开防火墙（域/专用网络）
.\install-host.ps1 -AllowRemote -Port 5280 -Token 'S3cure-T0ken' -Model deepSeek-V4

# 卸载 / 只看会做什么
.\install-host.ps1 -Uninstall
.\install-host.ps1 -DryRun -Port 5280
```

脚本做的事（`sc qc TestStudioAgentHost` 能看到全部）：binPath 写
`--service --urls … --token … --model …`、启动类型自动、崩溃自动重启
（5s / 10s / 30s，一天重置计数）。令牌在服务定义里对管理员可见 —— 这是取舍；
对外部署请配 TLS 反代并限制来源 IP。

日志：`<安装目录>\TestStudio\logs\agent-host-YYYYMMDD.log`
（单文件超 32MB 后只记时间，避免长期运行写满盘）。

## 多用户资源仲裁

多人同时用时，真正会互相踩的不是对话，而是**独占资源**：跑用例（一套引擎、一份选中项）、
部署同一台主机、同一套浏览器。没有仲裁时现象是"两个人都以为自己在下命令，结果互相打断/结果归属错"。

| 资源 | 谁占 | 谁读 |
|---|---|---|
| `test-exec` | `TestRunViewModel.RunQueueAsync`（finally 释放） | `RunSelectedTestCases` 报错时说明占用者 |
| `host:<ip>` | `HostDeployService` 的部署/清理/回滚（finally 释放） | 该主机的 `DetailedLog` 写 `[仲裁] …` |
| 未来：`browser`、`deploy:<路径>` | 同上模式 | 同上 |

**占不到就立刻说清楚，不排队**。部署动辄几分钟，排队的那个会话只会看到"点了没反应"。
实际文案：`「test-exec」被 web-abc 占用（已 92s，最长 1800s）：连续运行全部用例集`。

机制要点：

- 占用者是 `ResourceOwner.Current`（`AsyncLocal`）：Web 请求入口按 `web-<key>` 立作用域，
  异步链路自动继承 —— 106 个工具不需要多一个 owner 形参；桌面/后台默认 `desktop`。
- 同一 owner 可重入（深度计数），嵌套调用不会自己锁死自己。
- 释放**校验租约 id**，超时后的旧租约不会把新持有者的锁解掉。
- TTL 是兜底（默认 30 分钟）：仅当异常路径没走到 `Dispose` 时生效。
- `DELETE /v1/sessions/{key}` 会释放该会话占着的全部资源，并在返回里给 `releasedResources`。

查占用：`GET /v1/resources`

```json
[{ "resource": "test-exec", "owner": "web-abc", "acquiredAt": "…", "expiresAt": "…",
   "depth": 1, "note": "连续运行全部用例集", "heldSeconds": 92 }]
```

**会话上下文（`AppContext`）已按会话隔离**：每个 Web 会话一个 `StudioContext`（选中产品/版本/用例、
工具清单、运行标志），请求入口用 `ScopedAppContext.Use(...)` 立在 `AsyncLocal` 上，
工具里 106 处读取自动拿到**自己会话**的那一份。查：`GET /v1/contexts`
（`instance` 序号不同 ⇒ 确实是两个对象）。

**仍然共享的（诚实说明）**：配置与凭据（`config.json` 里的模型、主机、FTP、token）是进程级的，
一个会话改了另一个也看得见 —— 那是"多租户"才需要隔离的东西，本宿主的目标是"多人协同用同一台机器"。


## 无 UI 带来的边界（都是 fail-closed）

| 能力 | 宿主里的行为 |
|---|---|
| 工具审批 | **可用** —— 走 SSE + 回调（`WebApprovalBroker`） |
| 弹窗类确认（生成长任务等） | `HeadlessDialogService` 一律按「取消」回执，日志记 `[无 UI]` |
| Agent 提问（ask/user-questions） | 立刻返回「超时/无人回答」，不挂住整轮 |
| 区域导航类工具（打开资源/切页面） | 不可用（`IRegionManager` 为 null） |
| Prism 事件总线的 UI 线程订阅 | 由 `HostSynchronizationContext` 提供一条消息泵线程（串行执行，不是 WPF UI） |

## 踩过的坑（改动前先读）

- ★★★ **Prism 的 `EventAggregator` 在构造时抓 `SynchronizationContext.Current`** 当 UI 线程；
  控制台里为 null ⇒ `DocumentService` 一构造就抛「must be constructed on the UI thread」。
  ⇒ 必须在建容器**之前**装上 `HostSynchronizationContext`。
- ★★★ **容器要 `await using` 释放**：`McpService` 只实现 `IAsyncDisposable`，同步 `Dispose()`
  会抛异常，而且这个异常会把真正的启动错误盖掉（只看得到 Dispose 失败）。
- ★★★ **运行时资产要自己拷**：Agent 工程的 Copy Target 只往 Agent 自己的 TargetDir 拷，
  宿主读的是 `<宿主 exe>/TestStudio/`。少拷一次＝提示词整段不生效、技能一个都没有，
  现象只是"agent 不听话"。`AgentHost.csproj` 里 `CopyRuntimeAssetsIntoHostFolder` 负责这件事。
- ★ `IRegionManager` 不能注册成 `null`（`GetRequiredService` 会当成"没注册"抛），
  要用 `GetService` 取、取到 null 就传 null。
