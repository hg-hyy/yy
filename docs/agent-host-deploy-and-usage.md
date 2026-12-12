# TestStudio Agent 宿主 · 部署与使用手册

> 适用版本：`src/AgentHost`（2026-11-21 团队共用版）
> 读者：负责部署这台机器的人（运维/负责人）+ 日常使用的同事
> 相关文档：`src/AgentHost/README.md`（实现细节与踩坑）、`docs/agent-runtime-audit-2026-11-15.md`（Agent 运行时）

---

## 1. 它是什么

把「Agent + 上百个工具 + 模型调用」从 WPF 产品里搬出来，单独跑一个进程，对外提供：

- **一个网页**：同事用浏览器打开就能对话，不用装客户端；
- **一套 HTTP/SSE 接口**：给别的前端/脚本用（`/v1/chat`、`/v1/approvals`、`/v1/resources`）。

和桌面面板的关系：**同一份 Agent，不同的会话 key**。桌面是 `wpf-panel`，Web 是 `web-*`，
两边历史互不串（`HostedAgentService` 按 key 一个实例）。

### 能做什么

| 场景 | 说明 |
|---|---|
| 对话问答 | 走配置里的真实模型（DeepSeek / GLM 等），带工作区的技能与提示词 |
| 调工具干活 | 跑测试用例、部署到上下位机、读日志、查知识库、扫描器调度…… |
| 需要审批的写操作 | 弹审批卡片，人点「允许」才执行（默认超时 300s） |
| 多人同时用 | 每人一个会话、各自独立上下文；抢独占资源会明确告知占用者 |

### 不能做什么（诚实边界）

| 能力 | 原因 |
|---|---|
| 弹窗式确认（生成长任务等） | 宿主没有 UI，一律按「取消」回执 |
| Agent 反问（提问类工具） | 立刻返回「无人回答」，不挂住整轮 |
| 打开页面 / 切导航（`IRegionManager`） | 无 UI，工具不可用 |
| 「当前选中的用例/产品」 | 宿主没有选择动作，`Selection` 恒为空；工具会老实报「未选择」 |
| 按人分权 | 配置与凭据是进程级共享，不是多租户 |

---

## 2. 架构与端口

```
   同事浏览器 ──┐
   同事浏览器 ──┼─► http://<服务器IP>:5290  ──► TestStudio.AgentHost.exe
   你的浏览器 ──┘        （单端口，同源）           │
                                                   ├─ 静态页：<安装目录>\TestStudio\web
                                                   ├─ /v1/*  ：Bearer 令牌校验
                                                   ├─ Agent 实例（按会话 key 隔离）
                                                   └─ 工具 → 本机/远程主机/浏览器
```

- **单端口同源**：宿主自己托管前端产物，不再需要 8090 那个 dev server，也没有跨域问题。
- **令牌在运行时注入页面**（`window.__AGENT_RUNTIME__`）：换令牌只重启宿主，不用重编前端。
- **数据根** = `--data-root` 指定的目录（默认 `<安装目录>\TestStudio\`，**建议显式指到
  `D:\TestStudioData` 这类用户能直接打开的目录**）。用户数据都在这里：
  `config.json`、`logs/`、`chat_history.db`，以及 **`Workspaces\<工作区>\…`（所有生成物）**。
- **程序资产仍在安装目录**：`TestStudio\web\`（前端）、`AGENTS.md`、`SOP.md`、
  `DefaultSkills\`、`DefaultAgents\`、`Docs\`（知识库与 `rag.db` 索引）—— 这些随版本走，不进数据根。

---

## 3. 首次部署

### 3.1 前置条件

| 项 | 要求 |
|---|---|
| 系统 | Windows 10 19041+ / Windows Server 2019+（x64） |
| 运行时 | .NET 10 桌面运行时（自包含发布可免装） |
| 权限 | 注册服务需**管理员**；只手工跑不需要 |
| 磁盘 | ≥ 2 GB（单文件包约 180 MB + 知识库/日志） |
| 网络 | 团队网段可达该机器；出网可达模型网关 |

### 3.2 构建（两步，顺序不能反）

```powershell
# ① 前端（源码在 src\AgentWebUi，已随主仓库提供，不用再拉第二个仓库）
cd src\AgentWebUi
npm install          # 首次
npm run build

# ② 宿主（会把 dist 拷到 <宿主>\TestStudio\web，每次先删旧目录再拷）
cd <仓库根>
dotnet build src/AgentHost/AgentHost.csproj -m:1 --no-restore
```

或打成可分发单文件包：

```powershell
.\src\AgentHost\publish-host.ps1                    # 默认输出 src\AgentHost\bin\publish（bin 下，git 天然忽略）
.\src\AgentHost\publish-host.ps1 -OutDir D:\ts-host # 指定输出
```

> 发布包会自动带走 `TestStudio\AGENTS.md`、`SOP.md`、`DefaultSkills`、`DefaultAgents`、`web\`。
> 少这些的表现不是报错，而是「agent 不听话 / 一个技能都没有 / 打开 404」。

### 3.3 播种配置（第一次必须做）

宿主不内置模型配置，要从产品那份 `config.json` 拷一次（**只补缺，不覆盖**已存在的键）：

```powershell
.\TestStudio.AgentHost.exe --config "C:\...\产品\TestStudio\config.json"
```

看到 `配置目录: ...\TestStudio` 并正常退出即可。也可以直接把产品的 `config.json` 拷到
`<安装目录>\TestStudio\config.json`。

### 3.4 试运行（前台，先确认能聊）

```powershell
.\TestStudio.AgentHost.exe --urls http://0.0.0.0:5290 --token <令牌> `
  --model deepSeek-V4 --data-root D:\TestStudioData
```

启动日志应包含：

```
数据根: D:\TestStudioData
地址: http://0.0.0.0:5290
鉴权: 已启用
工作区: 高桥  |  模型: deepSeek-V4
Agent 初始化完成
前端页面: ...\TestStudio\web（同源，访问根路径即可）
✔ 监听 http://0.0.0.0:5290
```

> `--data-root` 不是可选的"高级项"：不指定时数据落在 `<exe>\TestStudio\`（也就是
> `src\AgentHost\bin\Debug\...` 下面），用户根本找不到。**部署时一定显式指定。**

本机自检：

```powershell
curl.exe http://127.0.0.1:5290/healthz                                  # {"ok":true,...}
curl.exe -o NUL -w "%{http_code}" http://127.0.0.1:5290/v1/sessions      # 401（没令牌）
curl.exe -H "Authorization: Bearer <令牌>" http://127.0.0.1:5290/v1/sessions   # 200 []
```

### 3.5 对外监听的三条硬规则

1. **监听非本机地址必须给 `--token`**，否则拒绝启动（不带令牌的 `0.0.0.0` 等于把本机工具全公开）。
2. **不要映射到公网**。跨网段请配 TLS 反代 + 来源 IP 限制。
3. 令牌别用弱口令 —— 它会出现在服务定义里（`sc qc <服务名>` 管理员可见）。

### 3.6 防火墙

用安装脚本时会自动加规则；手工跑的话确认有入站放行：

```powershell
# 按端口放行（推荐：只开这一个口）
New-NetFirewallRule -DisplayName "TestStudio Agent Host" -Direction Inbound `
  -Protocol TCP -LocalPort 5290 -Action Allow -Profile Domain,Private
```

> 网络类别是「公用」时，`-Profile Domain,Private` 的规则**不生效**。先看
> `Get-NetConnectionProfile` 的 `NetworkCategory`；公用网络应改成专用，或把 Profile 加上 Public
> （后者意味着同网段任何设备都能连，自行权衡）。

### 3.7 注册成 Windows 服务（常驻）

在**发布目录**里、**管理员**终端执行：

```powershell
# 只监听本机（产品内调试用）
.\install-host.ps1 -Port 5290 -Model deepSeek-V4

# 团队共用（对外监听 + 自动开防火墙 + 必须给令牌 + 数据放用户可见目录）
.\install-host.ps1 -AllowRemote -Port 5290 -Token '<强口令>' -Model deepSeek-V4 -DataRoot 'D:\TestStudioData'

# 只看会做什么，不落任何改动
.\install-host.ps1 -DryRun -AllowRemote -Port 5290 -Token '<强口令>'
```

脚本做的事：写 `binPath`（`--service --urls … --token …`）、启动类型自动、崩溃自动重启
（5s/10s/30s，每天重置计数）、加防火墙规则、起服务并做一次健康检查。

常用命令：

```powershell
sc.exe query  TestStudioAgentHost
sc.exe stop   TestStudioAgentHost
sc.exe start  TestStudioAgentHost
sc.exe qc     TestStudioAgentHost     # 看 binPath（含令牌）
```

### 3.8 验收清单（部署完照着勾）

- [ ] 本机 `http://127.0.0.1:5290/healthz` 返回 `{"ok":true}`
- [ ] 本机打开 `http://127.0.0.1:5290/` 能看到对话界面（不是白页、不是 401）
- [ ] 页面里发一句「只回复两个字：在线」，能流式收到回复
- [ ] 另一台机器用 `http://<服务器IP>:5290` 打开同样正常
- [ ] 左侧「工作区」下拉能列出工作区；选中后下方显示 `D:\TestStudioData\Workspaces\…` 真实路径
- [ ] 点 `+` 新建一个工作区，磁盘上确实出现同名目录
- [ ] 不带令牌访问 `/v1/sessions` 返回 401
- [ ] `<安装目录>\TestStudio\logs\agent-host-<日期>.log` 有启动记录

---

## 4. 升级与回退

**升级**（保持数据不动）：

```powershell
sc.exe stop TestStudioAgentHost
# 覆盖 exe / dll / TestStudio\web（保留 TestStudio\config.json、logs、Docs、chat_history.db）
sc.exe start TestStudioAgentHost
```

- 前端产物每次构建会**先清空** `TestStudio\web` 再拷，不会堆积旧 hash 文件。
- 配置项只增不删：新增键走默认值，老 `config.json` 可直接用。
- **回退**：把旧版本目录整体换回（服务 binPath 指向原目录），或 `install-host.ps1 -Uninstall`
  后再用旧包安装。卸载**不会**删 `TestStudio\` 数据目录。

---

## 5. 使用手册（同事视角）

### 5.1 打开

浏览器访问 **`http://<服务器IP>:5290`**，收藏即可。手机/平板同网段也能开。

### 5.1.1 先选工作区（第一次必做）

左侧栏「新对话」下面有一条**工作区**下拉：

- **选一个**：所有生成物（方案、用例、报告）都落 `<数据根>\Workspaces\<工作区>\…`，
  下拉下方会显示完整路径，资源管理器里能直接打开。
- **新建**：点 `+` 输入名字（如 `现场-A柜`），目录立刻建好并自动选中。
- **默认值**：第一次打开会落到服务器当前工作区；之后记住你选的（存本机浏览器）。
- **各选各的**：这个选择**只影响你自己**（随每次对话以 `X-Workspace` 头带给宿主），
  同事切工作区不会把你的产物带走；工作区目录本身是全组共享，谁建的大家都能看到。

> 以前这里是**进程级全局**的：谁切一下，所有人都跟着换 —— 表现为"东西跑到别人目录里去了"。
> 现在按会话隔离（`ScopedWorkspace`，AsyncLocal），已用两个会话同时列目录验证过互不干扰。

### 5.1.2 再选产品 / 版本 / 文档（生成前必做）

工作区下面还有三行：**产品**、**版本**（+ 文档按钮）、**方案**。

| 操作 | 说明 |
|---|---|
| 产品 / 版本下拉 | 列出该工作区里真实存在的产品与版本（来自 `config.json` + 磁盘目录） |
| 文档 → 勾选 | 需求文档（PRD）与设计文档（DS）**各至少一份**，否则生成工具会直接返回「请先选择」 |
| 文档 → 测试方案 | 单选。**生成用例 / 脑图 / 报告**必须先选一份方案（它们在「方案」这行显示当前选择） |
| 记住选择 | 按工作区记在本机浏览器；换工作区各自一套，互不覆盖 |

**为什么网页上必须有这个**：桌面版的「当前产品 / PRD / DS / 方案」来自左侧资源树的点选；
网页上没有资源树，所以以前在网页上说"生成测试方案"，模型只会回一句"请先选择需求文档"。
现在这些由页面提供，随每条消息带给宿主（`/v1/chat` 的 `selection` 字段），按会话落地。

**硬验证过**：
- 只带 PRD/DS ⇒ `GenerateTestPlan` 成功，产物落 `…\V2.0\TestPlans\<guid>.json`
- 再加 `plan` ⇒ `GenerateTestCases` 成功，**12 条用例**落 `…\V2.0\TestCases\<guid>.json`（65 KB，2~5 步/条，都带 assert）
- 不选方案就要求生成用例 ⇒ 立刻返回「请先选择或生成一个测试方案」，**不再凭空造**

> 换产品/换版本会**清空已勾选的文档与方案**（不同版本的材料不同，留着旧选择等于拿错材料生成）。

#### 生成用例时"条数比预期少"

模型单次输出上限是 8192 token（非 GLM），一份大方案的用例 JSON 会被截断。现在两种处理：

- **先约束规模**：提示词要求"最多 12 条、每条 ≤5 步、每步说明 ≤40 字"；
- **截断也不整批丢**：从断点前抢救完整的用例落盘，并在工具返回里明确写
  「⚠ 输出被截断，仅保留前 N 条」，同时日志有 `输出被截断` 警告。

所以看到"12 条"或"⚠ 被截断"都不是 bug，是输出预算的边界。要更全就分批生成
（换个对话让它按模块再来一批），或把模型的 `MaxOutputTokens` 配大（端点不支持会 400）。

### 5.2 首次设置

正常情况下**不用设置**：宿主托管页面时已把令牌注入页面，地址按当前网址自动推导成同源。

需要手工填的情况（页面右上角设置 → Agent 宿主）：

| 字段 | 填法 |
|---|---|
| 地址 | `http://<服务器IP>:5290`（改了端口就用新端口） |
| 令牌 | 找部署的人要 |
| 保存并测试 | 会探 `/healthz`；绿了就说明通 |

> 地址留空 = 回到原来的 DeepSeek 开放平台通道（自己填 API Key），与团队共用无关。

### 5.3 会话与历史

- 每次新对话是一个独立会话，**各人各浏览器互不影响**；刷新页面历史还在（存本地）。
- 服务端会话 key 统一带 `web-` 前缀；同名不会撞上桌面面板。
- 想看服务端现在有哪些会话：`GET /v1/sessions`（带令牌）。
- 释放某个会话（连同它占的资源）：`DELETE /v1/sessions/<key>`。

### 5.3.1 生成的产物存在哪（方案/用例/报告）

数据根（默认 `<exe目录>\TestStudio`，可用 `--data-root` 改）往下按「工作区 / 产品 / 版本 / 分类」分层。
**同一个根下的用户数据**还有：`chat_history.db`（聊天历史，WAL）、`Sessions\`、`Screenshots\`、
`Downloads\`、`Recordings\`、`perf\` —— 也就是说 `--data-root` 一改，这些全都跟着走。

```
<安装目录>\TestStudio\Workspaces\<工作区>\<产品名>\<版本号>\
    TestPlans\<guid>.json        # 测试方案（一个方案一个 JSON，content 是 Markdown 全文）
    TestCases\                   # 用例
    PRDocuments\ DSDocuments\    # 需求 / 设计文档（生成方案的输入）
    TestReports\ Scenarios\ MindMaps\ ...
```

方案 JSON 的关键字段：`id / name / content / type(Functional|Stability|Performance|Safety) /
status(Approved|Review|Draft) / productName / version / filePath / origin / createBy`。

**看生成的用例**：侧栏「用例」按钮 → 选用例集 → 点开任意一条展开步骤表
（动作 / 预期 / 工具），上方还有用例编号、功能模块、级别等元数据。
不用再去啃 65 KB 的 JSON。

**跑用例（协同执行）**：在对话里说「跑全部用例」或「跑 TC_001」，宿主会把它转给
**开着的桌面产品**执行，结果（总数 / 通过 / 失败 / 跳过）回到对话里。

| 情况 | 你会看到 |
|---|---|
| 桌面产品没开 | 「桌面产品没有在运行（协同执行需要先打开 TestStudio 产品窗口）」 |
| 开了但没进「功能测试」页 | 「桌面产品的「功能测试」页还没创建（执行器未就绪）」 |
| 产品端已有一轮在跑 | 「桌面端已有一轮用例在执行，等它跑完再发起」 |
| 用例名没匹配上 | 列出"要找的"与"当前产品/版本下有的"用例集名 |
| 跑超过等待时间（默认 90s） | 「已等待 90s 仍未结束，可用状态查询继续跟进」——不是失败 |

> 为什么必须开着桌面：执行器就是那个页面的 ViewModel（含登录、菜单扫描、失败放行、
> 截图取证）。宿主侧没有独立执行引擎，硬跑只会一条用例都执行不了。

> ⚠ **宿主的 `Workspaces` 和 WPF 产品的那一份默认不是同一个目录**：产品固定在
> `<产品bin>\TestStudio\Workspaces`，宿主跟着 `--data-root` 走。所以
> **Web 上生成的方案不会自动出现在桌面产品的资源树里**，反之亦然。
> 想让桌面也看得到同一批产物，两条路：① 产品里「导入」那些 JSON；
> ② 把 `--data-root` 指到产品那份 `<产品bin>\TestStudio`（能共用，但**两个进程会同时写
> `config.json` / `chat_history.db`**，务必约定同一时间只开一边）。

### 5.4 工具审批

需要动文件/跑用例/部署/跑命令时，会弹出审批卡片：

| 卡片状态 | 含义 | 该怎么办 |
|---|---|---|
| 待确认（倒计时） | 等你点「允许 / 拒绝」 | 看清命令原文再点 |
| 已允许 | 已执行 | 看后面的结果 |
| 已拒绝 | 你拒绝了 | 想改就说清要什么 |
| 已失效 | 超时（默认 300s）或连接断了 | 重新发一次要求，别狂点 |

要点：
- 卡片上的**命令原文**是实际要执行的，不是摘要 —— 先看清楚再允许。
- 审批**不写进聊天记录**，刷新即消失；过期了就是过期了，没有「补批」。
- 断线重连后可以拉 `GET /v1/approvals` 看还挂着哪些。

### 5.4.1 方案审核（和工具审批同一张卡，语义不同）

生成**测试方案**时也会弹一张卡，但它是「这份方案要不要留下」：

| 你的操作 | 结果 |
|---|---|
| **通过** | 方案按 `Status=Approved` 保存，方案头**没有**「未人工审核」标记 —— 后续用它生成的用例报告可以当基线 |
| **打回** | 本轮**不保存**；点一次「打回」会展开意见框，写清哪里不对再点「确认打回」，模型带着你的意见重写，重写完会再弹一次卡 |
| 不点（超时 300s） | 按无人值守放行，`Status=Review`，方案头写明「未人工审核」—— 能看，但不能当已评审基线 |

- 卡片显示的是方案正文（最多 4000 字，可滚动），不是命令行。
- 实测：打回时写「补上批量导出上限保护与报警超时三态判定」，重写版确实补齐了这两块，第二次通过后 `Status=Approved`、无标记。
- 想让某条链路**必须**人工签字（超时即失败），设 `TESTSTUDIO_PLAN_APPROVAL_MODE=block`。

> 以前网页上没有这条路：`Application.Current` 在无 UI 宿主里是 null ⇒ 审核"通道不存在" ⇒
> 一律按超时放行标 Review。表现是"网页上生成的方案从来没人真的看过"。

### 5.5 多人同时用（重要）

对话之间互不影响，但**独占资源会互斥**：

| 资源 | 场景 | 表现 |
|---|---|---|
| `test-exec` | 跑测试用例 | 第二个人的请求会被拒，并告知「谁在占、已占多久、最长多久」 |
| `host:<IP>` | 部署/清理/回滚同一台主机 | 同上 |

**不排队，直接告知** —— 因为部署动辄几分钟，排队的人只会看到「点了没反应」。
查当前占用：`GET /v1/resources`。

> 建议约定：跑用例/部署前先在群里说一声，别同时点。

### 5.6 常用说法示例

| 想做的事 | 怎么说 |
|---|---|
| 查某台主机装了什么 | 「列一下 192.168.18.149 上已安装的包」 |
| 跑回归 | 「跑一下登录模块的用例集」 |
| 看日志 | 「看今天的执行日志，有没有失败的步骤」 |
| 部署 | 「把最新包部署到 192.168.18.149，装完做健康检查」 |
| 查知识库 | 「知识库里关于 SOS 协议的说明是什么」 |

---

## 6. 运维

### 6.1 日志

| 文件 | 内容 |
|---|---|
| `<安装目录>\TestStudio\logs\agent-host-YYYYMMDD.log` | 启动、会话、审批、错误（单文件超 32MB 只记时间，防写满盘） |
| `<安装目录>\TestStudio\logs\` 其他子目录 | 工具执行账 `effects/`、错误 `toolerrors/`、任务账 `tasks/`、提审记录等 |

### 6.2 接口一览

| 方法 | 路径 | 鉴权 | 说明 |
|---|---|---|---|
| GET | `/` | 否 | 前端页面（注入了运行时令牌） |
| GET | `/healthz` | 否 | `{"ok":true,"sessions":[…]}`，给探活用 |
| GET | `/v1/sessions` | 是 | 全部会话 key |
| GET | `/v1/workspaces` | 是 | 工作区列表（名称、磁盘路径、是否存在、产品/版本） |
| POST | `/v1/workspaces` | 是 | 新建工作区 `{"name","description"}`；同名 409 |
| DELETE | `/v1/sessions/{key}` | 是 | 释放实例 + 它占的资源 |
| POST | `/v1/chat` | 是 | `{"key","text","stream":true,"selection"?}` → SSE：`chunk` / `approval_required` / `done` / `error` |
| GET | `/v1/catalog?workspace=` | 是 | 产品 → 版本 → PRD/DS/方案（网页选择器用它填下拉） |
| POST | `/v1/selection` | 是 | 应用选择 `{"key","product","version","prd":[],"ds":[]}`；文档找不到**整单失败** |
| GET | `/v1/selection?key=` | 是 | 本会话当前选择（刷新后回显） |
| GET | `/v1/cases?workspace=&product=&version=` | 是 | 用例集列表（id / 名称 / 条数 / 修改时间） |
| GET | `/v1/cases/{id}?workspace=&product=&version=` | 是 | 单个用例集详情：每条用例的元数据（用例编号/功能模块/级别）+ 结构化步骤（动作/预期/工具） |
| GET | `/v1/approvals` | 是 | 当前挂着的审批（断线重连后拉） |
| POST | `/v1/approvals/{id}` | 是 | `{"approved":true}`；方案打回可带 `{"approved":false,"feedback":"哪里不对"}`；**404 = 已失效**（超时/已答复/连接断） |
| GET | `/v1/resources` | 是 | 资源占用快照 |
| GET | `/v1/contexts` | 是 | 各会话的上下文（`instance` 不同 ⇒ 确实是不同实例） |
| GET | `/v1/diagnostics` | 是 | 实例数/上限、资源占用、数据根、当前工作区（运维第一眼看的） |
| GET | `/v1/usage` | 是 | 按会话 + 按人的 token 用量（进程内计数，重启清零） |
| GET | `/metrics` | 是 | Prometheus 文本监控：会话数、按人请求/token、配额余量、资源占用、告警计数 |
| GET | `/v1/alerts` | 是 | 告警规则摘要与最近触发记录（不回显 webhook/密钥） |
| GET | `/v1/logs?take=50&type=error` | 是 | 运行日志（内存，最近 N 条，可按 error/warning 过滤）——**页面报「生成调用报错」时先看这里** |

鉴权头：`Authorization: Bearer <token>` 或 `X-Api-Key: <token>`。

工作区头：`X-Workspace: <工作区名>` —— 决定这一轮产物落哪个工作区（不带就按配置里的当前工作区）。
**会话级**：只影响这个请求，不改服务端全局状态，所以多人同时用不会互相踩。

`/v1/chat` 在 Agent 还没初始化完时返回 **503**（不是错误，稍后重试即可）。

### 6.3 故障排查表

| 症状 | 最可能的原因 | 处理 |
|---|---|---|
| 打开页面一片白 | 打开的是 8090 那个 dev server / 直接访问了别的端口 | 用 5290；确认 `TestStudio\web\index.html` 存在 |
| 打开就 401 JSON | 用了 `/v1/...` 地址，或页面没拿到运行时令牌 | 访问根路径 `/`；重启宿主让令牌重新注入 |
| 页面能开，一问就转圈 | 模型没配 / 网关不通 / 初始化未完成 | 看日志；`/v1/chat` 返 503 就等；检查 `config.json` 的模型与 Key |
| 同事连不上，本机正常 | 防火墙 / 监听地址是 127.0.0.1 | 确认 `--urls http://0.0.0.0:<端口>`；补入站规则；核对网络类别 |
| 审批卡片点了没反应 | 该审批已超时（默认 300s）或流已断 | 卡片显示「已失效」就重新发一次要求 |
| 「明明有工具却用不上」 | 工具不在默认集 / 路由目录 | 让 Agent 用 `FindTools` 找、`RequestTools` 挂；或改 `DefaultTools` |
| 「未选择用例/产品」 | 宿主没有 UI 选择动作 | 先在网页上选产品/版本/文档（5.1.2）；仍不行就用带参数的明确说法 |
| 「生成调用报错」但没说原因 | 工具异常只把 message 给了模型 | `GET /v1/logs?take=20&type=error` 看完整异常与堆栈 |
| 用例只有 12 条 / 提示「输出被截断」 | 单次输出上限 8192 token（非 GLM） | 分批生成，或把模型 `MaxOutputTokens` 配大（端点不支持会 400） |
| 点发送弹「输入 API Key 开始使用」 | 页面没拿到宿主地址 ⇒ 退回 DeepSeek 直连通道（旧版本只注入了 token，没注入 origin） | 本版已修：宿主按**这次请求的 Host** 注入 `origin`；仍出现就清一次站点数据（localStorage 里可能存过空地址）再刷新 |
| 提示「被 web-xxx 占用」 | 别人在跑用例/部署同一主机 | 等对方完成，或让其 `DELETE /v1/sessions/<key>` 释放 |
| 「与执行后端通信失败：Unexpected end when reading JSON」 | 桌面端把管道响应写成**多行缩进 JSON**，宿主 `ReadLine` 只拿到第一行 `{`（2026-11-26 实测，服务端日志干净） | 本版已修：服务端强制 `Formatting.None`；升级桌面产品后重试。旧产品要更新到含该修复的版本 |
| 服务起不来，日志空 | 配置目录不对 / 缺运行时资产 | 前台跑一次看输出；确认 `<安装目录>\TestStudio\` 完整 |
| 重启后额度还是用完的 | 配额现在落 `<数据根>\quota.db`，**不会**随重启清零 | 确认所有实例指向同一 `--data-root`；确需清账先停服务再备份/删库 |
| 配了 `--alerts` 却没告警 | 规则没加载 / 阈值没到 / 冷却中 / webhook 为空 | `GET /v1/alerts` 看 `enabled`、`rules`、`recent`；日志有 `[告警]` 前缀 |
| 换个人用同一个会话 key 报 409 | 会话 key 与用户绑定（防借到别人的 Key 与历史） | 换一个 key，或让原用户 `DELETE /v1/sessions/<key>` |

### 6.4 日常巡检

```powershell
# 服务状态 + 健康检查
sc.exe query TestStudioAgentHost
curl.exe http://127.0.0.1:5290/healthz

# 今天有没有 ERROR
Select-String -Path "<安装目录>\TestStudio\logs\agent-host-$(Get-Date -f yyyyMMdd).log" -Pattern "错误|error|异常" | Select -Last 20

# 谁在占资源
curl.exe -H "Authorization: Bearer <令牌>" http://127.0.0.1:5290/v1/resources
```

### 6.5 多人共用时的容量口径（30 人级）

| 项 | 现在怎么处理 | 撞上了怎么办 |
|---|---|---|
| **会话实例** | 上限 `--max-sessions`（默认 64），超出按 LRU 淘汰空闲实例；**正在执行一轮的跳过**（`SetActive` 标记） | 看 `/v1/diagnostics` 的 `agentCount`；长期贴上限就调大，或让同事删旧会话（`DELETE /v1/sessions/<key>`） |
| **历史库并发** | `chat_history.db` 启动时切 **WAL**，写不阻塞读；仍写-写串行（SQLite 天然） | 日志里出现 `database is locked` ⇒ 确认库确实在 WAL（`PRAGMA journal_mode` 应为 `wal`） |
| **模型限流** | 默认一份 Key 全员共用；身份表里可给每人单独配 `apiKey`/`endpoint`/`model`（6.8） | 429 变多 ⇒ 给重用户单独配 Key，或错峰 |
| **独占资源** | `test-exec` / `host:<ip>` 一把锁，占不到立刻告知 | 看 `/v1/resources` 的 `owner` 与 `heldSeconds`；让别人先 `DELETE` 掉自己的会话 |
| **按人身份** | `--identity` 个人令牌表：每人一个 token，鉴权时换成用户名；不配就还是共享 `shared` | `/v1/diagnostics` 看 `identity` / `quotaUsers`；页面设置里填自己的令牌 |
| **按人配额** | 每轮先预留约 14k 输入 token，超了直接 429，收尾按真实用量结算；账落 `<数据根>\quota.db`，本地午夜归零、重启不清零、同根多实例共享 | 看 429 响应里的 `quota` 字段，或 `/metrics` 的 `teststudio_quota_tokens_remaining` |
| **告警** | `--alerts` 规则文件：配额阈值/超额事件/会话数/待审批；按规则+对象冷却，日志 + 可选 webhook + `/v1/alerts` + `/metrics` | 看 `/v1/alerts` 的 `recent`；`teststudio_alerts_fired_total` 做采集告警 |

> **不排队是刻意的**：部署动辄几分钟，排队的只看到"点了没反应"。真正需要并发时应该拆资源
> （两台主机、两套引擎），而不是把锁改成队列。

**还没有的**（上 30 人前要接受的边界）：会话用量 `/v1/usage` 仍是进程内计数（重启清零）、
告警状态在内存（重启后冷却重新开始）、单机无 HA、没有真正的多租户权限系统。详见第 7 节。

### 6.6 怎么看谁在烧 token

```powershell
curl.exe -H "Authorization: Bearer <令牌>" http://127.0.0.1:5290/v1/usage
```

```json
{"since":"...","total":{"sessions":2,"requests":2,"inputTokens":27624,"outputTokens":17,"totalTokens":27641},
 "sessions":[{"key":"web-usageB","user":"alice","requests":1,"inputTokens":13812,"outputTokens":14,"totalTokens":13826,"lastAt":"..."}],
 "users":[{"user":"alice","requests":1,"tokens":13826,"limitRequests":50,"limitTokens":100000,"remainingTokens":86174,"date":"2026-11-26"}]}
```
`sessions[].user` 来自鉴权时解析出的个人令牌；没有身份表时一律是 `shared`。

**先看输入 token，不要看输出。** 实测（2026-11-22，工作区「高桥」、Chat 模式、同一句话
「只回复两个字：收到」，每个档位用**新会话**跑一轮）：

| 档位 | 输入 token | 相对全量 |
|---|---|---|
| 全量工具（默认） | **13,812** | — |
| 只挂 1 个工具（`X-Toolset: minimal`） | 11,546 | −2,266（**−16%**） |
| 只挂 1 个工具 + 关技能注入（`X-Toolset: noskills`） | 10,043 | −3,769（**−27%**） |

**2026-12-05 复测**（同一句话、同三档、各用新会话；当前代码 = 常驻 32 个）：

| 档位 | 输入 token | 相对全量 |
|---|---|---|
| 全量工具 | **13,148** | — |
| `X-Toolset: minimal` | 9,608 | −3,540（**−26.9%**） |
| `X-Toolset: noskills` | 7,928 | −5,220（**−39.7%**） |

工具 schema 从 2,266 涨到 **3,540**（16% → 27%），与 2026-11-29 把 `kb_http_*` 四件升为常驻
（常驻 28 → 32）吻合。**结论已变**：工具面现在是第二大项，砍常驻（约 1–1.5k/轮）的收益
大于描述改英文（约 0.3–0.5k/轮）。技能注入 1,680（12.8%），提示词/框架 7,928（60.3%）。

**11-22 的结论（当时成立）：砍工具省不了多少。** 剩下的 **10,043（73%）是提示词本身** ——
`AGENTS.md` 5,991 字符 + `prompt_chat.txt` 1,784 字符 + 框架性指令。工具 schema 占 16%，
技能注入占 11%。

**精简 AGENTS.md 的实测收益**（5,991 → 4,333 字符，-28%）：输入 **13,812 → 13,082（−730，−5.3%）**。
换算约 **0.44 token/字符** —— 也就是说可编辑的两份 md 总共只值 ~2.7k，
剩下 ~10k 来自代码里的 Provider 注入（系统提示/工具说明/技能清单/上下文提供者）。
**继续降本要审 Provider 链，不是再删 md。**

### 6.7 每轮到底发了什么（`--dump-prompt`）

```powershell
.\TestStudio.AgentHost.exe ... --dump-prompt
# 每轮落一个文件：<数据根>\logs\prompt-dump\prompt-<模式>-<时分秒>-<序号>.md
```

实测一轮（Chat 模式、问一句话）的 Instructions = **17,423 字符**，按段拆：

| 段 | 字符 | 占比 | 是什么 |
|---|---|---|---|
| `## Shell environment` | 4,282 | 24% | shell 说明 + **107 个技能的 name/description 全量清单** + SOP 索引 |
| `## 【长任务与上下文】` | 3,519 | 20% | 对话纪律（代码常量 `AgentDisciplinePolicy.Text`） |
| `## 【重要：工具按需挂载】` | 2,477 | 14% | 工具声明 + 类别清单（`PromptContextProvider`） |
| `## 5. 能力入口` | 1,030 | 5% | AGENTS.md 第 5 节 |
| 其余（红线/取证/骨架/环境/失败处理…） | 5,995 | 34% | AGENTS.md 各节 + 环境上下文 |

**三个可优化的大头**（都不是 md，而是代码注入）：
技能清单全量（≈1,500 token）→ 改成按需；长任务纪律（≈1,550）→ 压缩；工具挂载声明（≈1,090）→ 压缩。

> dump 里有工作区内容和用户问题，**别在共享环境开着跑**；默认关闭。

30 人 × 每天 10 轮 ≈ **414 万输入 token/天**，其中约 300 万是那 73% 的提示词。

> 探针默认关闭，测量时加 `--toolset-probe` 启动，再带 `X-Toolset: minimal|noskills` 头。
> 生产上没人能用它绕过工具白名单。

> **这里的 `/v1/usage` 是进程内计数**（重启清零），回答"这台机器这次运行里谁花得多"；
> 按人的**硬额度**在 `<数据根>\quota.db`（6.8，重启不清零）。两者不是一回事：
> 前者是观测，后者是闸门。要出账期账单还得把 usage 也落库并按 `user` 聚合。

### 6.8 身份 / 配额 / 监控（2026-11-26）

**1. 配个人身份表**

```powershell
# 1) 复制模板，改成真实人名与个人令牌（令牌只放宿主机器，别提交到 git）
copy src\AgentHost\identity.example.json D:\TestStudioData\identity.json

# 2) 启动或装服务时带上它
.\TestStudio.AgentHost.exe --urls http://0.0.0.0:5290 --identity D:\TestStudioData\identity.json `
    --quota-requests 100 --quota-tokens 200000 --data-root D:\TestStudioData
# 服务方式：install-host.ps1 -AllowRemote -Identity D:\TestStudioData\identity.json -QuotaRequests 100 -QuotaTokens 200000
```

身份文件格式（`default` 与用户级配额可省略；**文件里的值优先于命令行**）：

```json
{
  "default": { "dailyRequests": 100, "dailyTokens": 200000 },
  "users": [
    { "name": "alice", "token": "个人令牌A", "dailyRequests": 50, "dailyTokens": 100000,
      "apiKey": "alice自己的模型Key", "endpoint": "https://alice-gateway.example/v1", "model": "alice-model" },
    { "name": "bob",   "token": "个人令牌B" }
  ]
}
```

- 配了身份表后，宿主**不再向页面注入共享令牌**；同事在「设置 → Agent 宿主」里填自己的令牌。
  不填会明确回 `401：个人令牌无效或缺失`，不会假装成网络故障。
- 不配身份表时行为完全不变：仍是单个 `--token`（或本机无令牌调试），所有人记为 `shared`。
- **个人模型凭据（可选）**：`apiKey` / `endpoint` / `model` 三个字段都留空（或干脆不写）
  就沿用共享配置；写了哪个覆盖哪个。凭据在**建这个人的 Agent 时**生效，子 Agent 也跟着用。
  它们只存宿主侧：`/v1/diagnostics` 只给 `credentialUsers` 人数，接口和日志都不会回显 Key
  （`ModelCredential.ToString()` 主动脱敏）。
- **会话 key 与用户绑定**：同一个 key 换个人用会回 409，避免借到别人的 Agent 历史与模型 Key。
- 令牌是**记账主体**，不是权限系统：工作区配置、主机账号等仍是进程级共享（第 7 节）。

**2. 配额怎么算**

- 一轮 `/v1/chat` 先预留 `14,000` 输入 token（实测的固定成本），收尾按真实 token 结算；
  超额直接 **429**，响应体带 `quota` 明细，不会把已经烧掉的一轮伪装成"稍后再试"。
- **本地午夜归零**；账落在 `<数据根>\quota.db`（SQLite，WAL），**重启不清零、同一数据根的
  多个实例共用一份额度**，不会再出现"起两个宿主额度翻倍"。
- 每次预留写一条租约，结算按租约 id 幂等；进程被杀没结算的预留 30 分钟后自动回收。
  请求被取消 / 建会话失败会立刻归还预留。
- 上限为 0 表示不限；`--quota-*` 给没单独写配额的人兜底。
- **所有实例必须用同一个 `--data-root`**；指到不同目录等于两套账，等于没做跨实例限额。

**3. 监控**

```powershell
curl.exe -H "Authorization: Bearer <个人令牌>" http://127.0.0.1:5290/metrics
```

关键序列：`teststudio_sessions`、`teststudio_chat_requests_total{user=...}`、
`teststudio_chat_input_tokens_total{user=...}`、`teststudio_chat_output_tokens_total{user=...}`、
`teststudio_quota_tokens_remaining{user=...}`（`-1` 表示不限）、`teststudio_resource_holds{owner=...}`。
Prometheus 侧用 `authorization` 配置 Bearer；`/metrics` 与 `/v1/*` 同一套令牌。

**4. 告警**

```powershell
copy src\AgentHost\alerts.example.json D:\TestStudioData\alerts.json
.\TestStudio.AgentHost.exe --urls http://0.0.0.0:5290 --identity D:\TestStudioData\identity.json `
    --alerts D:\TestStudioData\alerts.json
# 服务方式：install-host.ps1 -AllowRemote -Identity ... -Alerts D:\TestStudioData\alerts.json
```

规则字段：`kind` 支持 `quotaTokensPct` / `quotaRequestsPct`（按人百分比）、
`events`（配合 `event`：`quota_rejected` / `chat_failed`，按 `windowMinutes` 计数）、
`sessions`、`pendingApprovals`；`threshold` 是数值，`severity` 默认 `warning`，
`cooldownMinutes` 默认 30（同一规则+对象只报一次）。`webhook` 留空就只写日志
（填企业微信机器人地址则 POST `{"msgtype":"text","text":{"content":...}}`，失败不影响对话）。

- 每分钟评估一次；`/v1/alerts` 看规则与最近记录，`/metrics` 看 `teststudio_alerts_fired_total`。
- **不配 `--alerts` 就不起定时器、不发 webhook**，老部署零行为变化。
- 告警冷却状态在内存里，重启后重新计时；规则文件/凭据文件都别提交到 git。

> **边界**：配额账（`<数据根>\quota.db`）跨重启/跨实例持久；但 `/v1/usage` 仍是进程内观测，
> 告警冷却也是内存态。要做出账级账单还得把 usage 落库并按 `user` 聚合。

---

## 7. 安全与已知边界

1. **令牌不是权限边界**。共享模式下页面和 bundle 里都能拿到它 —— 它的作用是「防误连、防外网裸奔」。
   个人身份表（6.8）只把令牌换成记账用的用户名，**不是多租户授权**：能连上这台机器的人
   依然能驱动它的工具。要区分「谁能做什么」得做真正的权限系统，本宿主没做。
2. **进程级共享的仍是配置与运维凭据**：工作区配置、主机账号、FTP、扫描器令牌，谁改了全体生效。
   模型 Key 可按人在身份表里分片（6.8），但只在建 Agent 时读取；已建好的会话换 Key 要删会话重建。
3. **本机工具真的有权限**：Web 上的审批放行后，执行的命令就是那台服务器上的真实权限。
   别把 5290 暴露到公网；能连上这台机器的人=能驱动它的工具。
4. **回滚是覆盖同名文件**，不会删掉回滚后新增的文件。
5. **服务注册**需管理员；沙箱/受限环境可用 `-DryRun` 核对配置而不落改动。
6. **跑用例要开着桌面产品**（协同执行，2026-11-22）。执行链在桌面产品的
   `TestRunViewModel`（4907 行，与界面渲染、失败转人工放行、截图证据强耦合），
   独立宿主里**没有执行器**。所以网页上的「跑用例」是这样走的：

   ```
   网页 → Agent 宿主 → 命名管道 TestStudio.Exec.v1 → 桌面产品（TestRunViewModel）
                    ← 结果（总数/通过/失败/跳过）←
   ```

   前提两条，缺一不可：
   - **桌面产品开着**（进程在跑）；
   - 产品里**进过「功能测试」页**（执行器 = 那个页的 ViewModel，没打开就没有执行器）。

   缺了会明确告诉你缺哪条（"桌面产品没有在运行" / "功能测试页还没创建"），
   不会静默等到 90 秒 —— 这一点有单测钉着。

   以后若要「不需要开桌面」的真无人值守执行，得把 `ExecuteTestCaseItem` / 步骤执行 /
   断言从 VM 抽成服务（约 3~5 人日），并重新定义无 UI 下的「失败转人工 / 步进放行」语义。

---

## 8. 附录

### 8.1 命令行参数

| 参数 | 默认 | 说明 |
|---|---|---|
| `--urls` | `http://127.0.0.1:5280` | 监听地址；对外必须配 `--token` 或 `--identity` |
| `--token` | 空 | 共享令牌：`Authorization: Bearer` / `X-Api-Key` |
| `--identity` | 空 | 个人身份表 JSON（6.8）；配了就不注入共享令牌 |
| `--quota-requests` | 0（不限） | 默认每人每天请求上限；身份文件里的值优先 |
| `--quota-tokens` | 0（不限） | 默认每人每天 token 上限；身份文件里的值优先 |
| `--alerts` | 空 | 告警规则 JSON（6.8）；格式见 `alerts.example.json`，不配就不评估 |
| `--config` | 空 | 用产品 `config.json` 播种（只补缺，不覆盖） |
| `--data-root` | `<exe>\TestStudio` | **数据根**：工作区/配置/日志/产物都在这下面，部署时务必显式指定 |
| `--workspace` | 配置里的当前工作区 | 技能/提示词/用例都从这里读 |
| `--model` | 配置里的 `lastModelName` | 配置里的键名，如 `deepSeek-V4` |
| `--init-timeout` | 3（1~60） | 初始化超时；超时先起服务，`/v1/chat` 返 503 |
| `--max-sessions` | 64（1~512） | 会话实例上限；超出按 LRU 淘汰空闲实例，**正在执行一轮的不淘汰** |
| `--toolset-probe` | 关 | 允许 `X-Toolset` 头临时缩减工具集（**仅成本测量**，生产别开） |
| `--service` | 关 | 服务方式运行（无控制台，日志进文件） |
| `-h` / `--help` | — | 帮助 |

### 8.2 目录结构

```
<安装目录>\
  TestStudio.AgentHost.exe     # 主程序（单文件发布时只有它 + TestStudio\）
  TestStudio\
    config.json                # 模型/工作区/主机/凭据（进程级共享）
    AGENTS.md                  # 应用级指令（每轮现读，改这里才随升级生效）
    SOP.md                     # 场景 SOP（段落自带 keywords）
    DefaultSkills\             # 内置技能（107 个）
    DefaultAgents\             # 子 Agent 定义
    Docs\                      # 知识库文档 + rag.db（索引）
    web\                       # 前端产物（宿主同源托管）
    logs\                      # 运行日志与各类账本
    chat_history.db            # 会话向量库（不能删）
    Workspaces\                # ★ 产物都在这里（--data-root 指到别处时随之搬走）
      <工作区>\
        Templates\             # 该工作区的提示词/技能/模板
        McpServer\  AGENTS.md
        <产品>\<版本>\
          TestPlans\  TestCases\  PRDocuments\  DSDocuments\  TestReports\ …
```

> 数据根换成 `--data-root D:\TestStudioData` 后：`config.json` / `logs\` / `chat_history.db` /
> `Workspaces\` 都搬到 `D:\TestStudioData\` 下；而 `AGENTS.md`、`SOP.md`、`DefaultSkills\`、
> `DefaultAgents\`、`Docs\`、`web\` 这些**程序资产**仍留在安装目录（随版本升级覆盖，别往里放数据）。

### 8.3 命令速查

```powershell
# 前台调试
.\TestStudio.AgentHost.exe --urls http://0.0.0.0:5290 --token <令牌> --model deepSeek-V4 --data-root D:\TestStudioData

# 播种配置（首次，--config 指向产品那份）
.\TestStudio.AgentHost.exe --config "C:\...\TestStudio\config.json" --data-root D:\TestStudioData

# 装/卸服务
.\install-host.ps1 -AllowRemote -Port 5290 -Token '<强口令>' -Model deepSeek-V4 -DataRoot 'D:\TestStudioData'
.\install-host.ps1 -Uninstall

# 工作区：列 / 建（接口调试）
curl.exe -H "Authorization: Bearer <令牌>" http://127.0.0.1:5290/v1/workspaces
curl.exe -X POST -H "Authorization: Bearer <令牌>" -H "Content-Type: application/json" `
  -d '{\"name\":\"现场-A柜\"}' http://127.0.0.1:5290/v1/workspaces

# 发一轮对话（指定工作区）
curl.exe -N -X POST http://127.0.0.1:5290/v1/chat `
  -H "Authorization: Bearer <令牌>" -H "X-Workspace: 现场-A柜" -H "Content-Type: application/json" `
  -d "{\"key\":\"smoke\",\"text\":\"只回复两个字：在线\",\"stream\":true}"
```
