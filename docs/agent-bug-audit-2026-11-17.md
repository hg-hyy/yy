# Agent 全量缺陷审计（2026-11-17）

> 范围：`src/Agent`（运行时 / 工具 / Provider / 中间件 / 沙箱）+ `src/Shared/Services`（会话日志、收件箱、目标、待办、上下文、日志服务）+ 两侧门禁。
> 方法：静态模式扫描（async void / 空 catch / sync-over-async / 锁内 IO / 固定 tmp 名 / 静态可变状态）→ 逐模块人工审查 → 并发与资源专项 → 用测试与门禁钉住。
> 结果：**确认 23 项真实缺陷，全部已修**；1 项判定为误报并说明理由；6 项结构性风险列入待办。

---

## 1. 安全 / 数据丢失（8 项，已修）

| # | 位置 | 缺陷 | 后果 | 修法 |
|---|---|---|---|---|
| 1 | `Agent/Tools/ToolAccessPolicy.cs` | `rm` 红线只认 `rm -rf /` 一种写法 | `rm -r -f /`、`rm -rf --no-preserve-root /`、`rm --recursive --force /` 全部漏判 | 改成 token 级判定（同段内「既递归又强制」且目标不可界定），保留其余正则 |
| 2 | `Agent/Services/BackgroundJobService.cs` | `SaveIndex` 直接从内存 `_jobs` 过滤后写盘 | 新进程第一次 `Start` 时索引尚未加载 ⇒ **历史索引整份被冲掉**，无任何报错 | 写盘前 `EnsureLoadedByDir(dir)`，与写盘同处一把锁 |
| 3 | 同上 | tmp 文件名固定 `path + ".tmp"` | 两个作业同时收尾 ⇒ 一个写一半被覆盖，`File.Move` 抛异常被吞 ⇒ 状态更新静默丢失 | tmp 名带 `Guid`，写盘整段进锁 |
| 4 | 同上 | `EnsureLoadedByDir` 失败也保留「已加载」标记 | 索引被占用一次后，该会话历史**永久**不再加载，后续写盘还会拿空历史覆盖 | catch 里 `_loaded.Remove(dir)` |
| 5 | `Shared/Services/AgentTodoStore.cs` | `Save` 覆盖写非原子 | 写一半被杀 ⇒ 半截 JSON ⇒ `Load` 按「坏数据返回空表」⇒ **待办清单静默清空** | `tmp + File.Move(overwrite)`，加静态锁 |
| 6 | `Shared/Services/AgentGoalStore.cs` | `Save` 无锁、非原子，与 `TrySave` 不共用锁 | 与乐观锁写互踩；半截 JSON ⇒ `Load` 返回 null ⇒ 轮次预算清零 | 共用 `Gate` + 原子替换 |
| 7 | `Agent/Services/SubAgentHost.cs` | `Persist` 锁内只复制列表、锁外做序列化；直接覆盖写 | 写出「State 已终态、FinishedAt 为 null」的自相矛盾快照；半截 json ⇒ 子 Agent 任务历史全丢 | 序列化进锁 + tmp 原子替换 |
| 8 | `Shared/Services/AgentSessionLog.cs` | `PurgeArtifacts` 在锁外 `LastMessageIdByPath.Remove` | 与「同一会话仍在追加」并发时摘掉刚写入的映射 ⇒ 下一条消息挂错 `parentId`，**会话树断成两棵** | 与 Append 同锁 |

## 2. 功能错误（6 项，已修）

| # | 位置 | 缺陷 | 后果 | 修法 |
|---|---|---|---|---|
| 9 | `Agent/Tools/SearchTools.cs` | 文件名模式把用户 glob 与 `*pattern*` 一起交给 rg | rg 的多个 `--glob` 是**并集**：`*.md` 过滤形同虚设，结果里混进所有同名文件 | rg 只负责名字匹配，用户 glob 在解析后按**交集**过滤（`MatchesGlobsRel`） |
| 10 | 同上 | 同步路径写死 `CancellationToken.None` | 用户点「停止」后搜索仍跑满 45 秒（rg 子进程与回退扫描都感知不到） | 方法签名补 `CancellationToken`，由 `AIFunctionFactory` 注入（不进 schema） |
| 11 | 同上 | `ResolveRoot` 解析失败回落工作区 | 传不存在的盘符 ⇒ 静默改搜工作区并回「没有命中」⇒ 模型得出「那里没有这个文件」 | 返回原值，让 `Directory.Exists` 判掉 |
| 12 | 同上 | 回退路径命中够数后仍扫满 2 万文件；且 `full` 只是 summary 复读 | 大仓白扫；模型被指引去读一个与摘要相同的「完整结果文件」 | 够数整体 break；回退路径不再承诺完整文件，改说「已达上限，不是全量」 |
| 13 | `Agent/Middlewares/ModelPricing.cs` | 覆盖表按**字典序**遍历 | 同时写 `glm` 与 `glm-4.6` 时，短前缀抢先命中 ⇒ 长前缀那行永远不生效（注释承诺的正好相反） | 按前缀长度降序 |
| 14 | `Agent/Services/BackgroundJobService.cs` | `HasRunning(null)` = 只查 `SessionId` 为 null 的作业，而 `Recent(null)` = 全部 | 同一个参数两种含义，调用方按哪个理解都可能错 | 统一为 null = 全部 |

## 3. 进程 / 资源 / 并发（9 项，已修）

| # | 位置 | 缺陷 | 后果 |
|---|---|---|---|
| 15 | `Agent/Tools/SubprocessScriptRunner.cs` | 先 `await stdout` 再读 stderr | 子进程往 stderr 写超过管道缓冲时双方互等 ⇒ **死锁**（跑 build/npm 必现） |
| 16 | `Agent/Services/SkillService.cs` | 三处 `WaitForExitAsync()` 无超时、无令牌 | 卡死的脚本让整轮永远停在「正在执行」，用户点停止也无效 |
| 17 | `Agent/Sandbox/SandboxPolicy.cs` | `CreateScope()` 只建不删 | 每跑一次 Python 沙箱留一个目录在 `%TEMP%`，永久增长（含脚本产物） |
| 18 | `Agent/Services/SutEvidenceCollector.cs` | `NewPageAsync().Result` | UI 按钮直接 await 本方法 ⇒ 恢复点在 UI 上下文 ⇒ sync-over-async 死锁 |
| 19 | `Shared/Services/LogService.cs` | `lock` 内调 `Dispatcher.BeginInvoke` | 与 UI 线程上的 `FlushPendingLogs` 取同一把锁构成 ABBA 窗口 ⇒ 界面卡死 |
| 20 | `Agent/Services/SubAgentHost.cs` | `RegisterCancel` 覆盖 `_hubIds` 不注销旧登记 | 静态表只增不减；「全局取消」会去打一个早已结束任务的令牌 |
| 21 | `Shared/Services/AgentNoticeInbox.cs` | 迭代器里无法 `catch`，`finally` 写成空块 | 契约写着「读失败当空」，实际会抛（收件箱被独占/正在删） |
| 22 | `Agent/Tools/SearchTools.cs` | 超时分支直接 return，stderr 读取任务未观察 | 异常无人观察，挂在已 Dispose 的流上 |
| 23 | `Shared/Services/StudioContext.cs` | `_instance ??= new()` | 后台线程与 UI 线程同时首次访问会各造一个 ⇒ 模型读到空的选择上下文 |

## 4. 判定为误报（1 项）

- **`AgentApprovalChannel.RequestAsync` 的 `Task.Run(..., ct)` 会在取消时提前释放审批闸门。**
  不成立：`Task.Run` 的令牌只影响**调度前**；一旦 `_marshal` 已进入 `Dispatcher.Invoke`，弹窗会一直阻塞到用户关闭。取消发生在调度前则弹窗根本没展示，不存在「两个弹窗并行」。不改。

## 5. 未修：结构性风险（6 项，已进待办）

1. **事件日志无上限增长 + `ReadEvents` 全量读**：`compact/end` 会把整份压缩后历史写成一行 JSON，`ReadLastCompaction` 仍然整文件读。会话长了是 O(n)，且日志会持续膨胀。需要「按事件类型分文件」或「索引化尾部读取」。
2. **`RunPythonSandbox` 产物目录不删**：目前只清 24 小时前的旧作用域；当次目录保留是为了让模型按路径读产物。要更激进就得先给产物一个稳定的交付位置。
3. **ChatModule `_inMenuFallback` 是全局标志**（菜单打开时跨会话互斥），应改 `AsyncLocal` 或按面板实例。
4. **`WebView2EnvironmentProvider` 在锁外读共享引用**：低概率读到半初始化实例。
5. **回退/分叉未工具化**（`RewindToMessage`）：必须与「L2 内容自洽」一起做，单独做会留下永不返回的 `tool_call`。
6. **门禁侧修正**：`verify-paste-image` P5 原来测的是「这台机器的剪贴板里有没有图」（干净机器必红）。改为先把标准位图写进剪贴板再 `Paste()`；无可见窗口的 harness 里该路径 WPF 不触发 `Pasting`，按宿主限制 SKIP，真机仍会断言。

## 6. 新增回归（防复发）

**单元测试**（`Tests/StudioTest/`）：

- `ToolAccessPolicyTests`：+6 条等价写法必须拦（`-r -f` / `-fr` / `--no-preserve-root` / `--recursive --force` / `sudo` + `/*` / `cd && rm -rf ~`）；+3 条具体目录必须放行（`/tmp/...`、`obj bin`、`stale.lock`）。
- `SearchToolsTests`：+3 条 —— 用户 glob 是过滤不是并集、过滤仍保留正确命中、**取消令牌不出现在 schema 里**。
- `BackgroundJobTests`：+1 条 —— 新进程第一次 `Start` 不冲掉历史索引（用第三个冷实例读盘验证）。

**门禁**（`verify-bg-jobs`，35 → 40）：

- B29 写索引前先并入历史
- B30 索引 tmp 名唯一
- B31 同步搜索接取消令牌
- B32 文件名模式的 glob 是交集
- B33 目录解析失败不回落工作区

## 7. 验证

| 项 | 结果 |
|---|---|
| `dotnet build src/Shared` / `src/Agent` | 0 警告 0 错误 |
| `dotnet build Tests/StudioTest/Test.csproj` | 0 错误（40 条既有 xUnit 分析器警告，非本次引入） |
| Agent 核心 17 个测试类 | 163 项 0 失败 |
| `verify-bg-jobs` | 40 / 0 |
| `verify-paste-image` | 6 PASS / 0 FAIL（1 SKIP，宿主限制） |
| `bash src/ChatModule/tools/verify-all.sh` | 13 套件全绿 |
