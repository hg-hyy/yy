# A2A 任务持久化（SQLite ITaskStore）

- 日期：2026-12-01
- 产物：`src/Agent/Services/SqliteA2ATaskStore.cs`（实现官方 `A2A.ITaskStore`）、`AgentWebHost` 覆盖注册、数据根白名单新增 `a2a_tasks.db`、`Tests/StudioTest/A2ATaskStoreTests.cs`

## 1. 为什么必须落盘

官方默认的 `InMemoryTaskStore` 在进程内。宿主一重启，所有 taskId 就都查不到了 —— 客户端拿着 taskId 来
`tasks/get` 只会得到 `not found`。而 A2A 的任务恰恰是**长任务**（跑一轮用例可能十几分钟），
"重启即丢任务"对编排方是灾难：既不能查结果，也不能续订阅。

## 2. 表结构

```sql
CREATE TABLE IF NOT EXISTS a2a_tasks (
    task_id    TEXT PRIMARY KEY,
    context_id TEXT NOT NULL,
    state      TEXT NOT NULL,
    updated_at TEXT NOT NULL,
    payload    TEXT NOT NULL          -- 整份 AgentTask 的 JSON
);
CREATE INDEX IF NOT EXISTS idx_a2a_tasks_context ON a2a_tasks(context_id, updated_at DESC);
```

**为什么整份存 JSON 而不是拆列**：`AgentTask` 是 SDK 模型（artifacts / status.message / metadata 全是嵌套结构），
拆成关系表既要跟着 SDK 演进、又会丢字段。这里只把 `task_id / context_id / state / updated_at` 提出来做索引与过滤，
整份对象放 `payload`，读写用**同一套序列化选项**（对称，不会因为字段改名而失配）。

**为什么不设 WAL**：数据根迁移是按"一级文件"复制的，WAL 会留下 `-wal`/`-shm` 两个伴生文件，
迁移时容易漏（漏了就是丢最后几个事务）。A2A 写入频率很低（一个任务几条记录），默认 journal 够用。

**上限**：保留最近 2000 条，超了按 `updated_at` 淘汰最旧的。

## 3. 四个坑

### 3.1 `TaskState?` 的 null 也会匹配 `not Unspecified`

```csharp
// ✗ 错：Status 是 TaskState?，null 不是 Unspecified ⇒ 条件成立 ⇒ 走 ToString()
//   而 Nullable<T>.ToString() 对 null 返回 **空串**
string? state = request is { Status: not TaskState.Unspecified } ? request.Status.ToString() : null;
// ⇒ SQL 变成 state = '' ⇒ 一条都查不到（而且不报错）
```

`tasks/list` 恒返回 0 条、`SaveTwice` 也看不到自己写的那条 —— 症状像"没写进去"，实际是过滤条件错了。
正确写法是先判有值：

```csharp
string? state = request?.Status is { } status && status != TaskState.Unspecified ? status.ToString() : null;
```

### 3.2 SDK 的集合属性默认是 `null`，不是空集合

`task.Artifacts.Add(...)` 直接 NRE。要 `??= []` 再 `Add`。

### 3.3 `NOT IN (空集)` 在 SQLite 里恒为真

淘汰语句 `DELETE ... WHERE task_id NOT IN (SELECT task_id ... LIMIT $keep)`：
一旦子查询返回空（参数绑定异常等），`x NOT IN ()` 判真 ⇒ **清空整表**。
改成先 `COUNT(*)`，超限才删。

### 3.4 版本要对齐，加包要 restore 所有引用方

- `Microsoft.Data.Sqlite` 必须钉 **10.0.10**（跟 `SoSModule` 的 `Microsoft.Data.Sqlite.Core` 一致），
  钉 10.0.15 会触发 `NU1605 包降级`（默认当错误）；
- 加到 Agent 后只 restore 了 Agent ⇒ 测试跑起来 `FileNotFoundException: Microsoft.Data.Sqlite, Version=10.0.15.0`
  （编译全绿、运行时才炸）。升/加包必须 restore **所有引用方**。

## 4. 验证

### 单测（`A2ATaskStoreTests`，6/0）

往返（含 artifacts 文本）、不存在返回 null、同 id 二次保存是更新、删除、按 contextId 过滤、
**换一个 store 实例读同一文件仍在**（对应"重启后继续读"）。

### 真机：重启后任务还在（这才是持久化的意义）

```bash
# 第一次启动
TestStudio.AgentHost.exe --urls http://127.0.0.1:5326 --token tk-live-991 --data-root C:/Users/Administrator/TestStudio
# 发消息
→ taskId = 18fc17c260b04b8482b63e1b8353a666
# 确认落盘
-rw-r--r-- 16384 Dec  1 14:57 C:/Users/Administrator/TestStudio/a2a_tasks.db

# 杀掉进程，重新启动（同数据根），再查同一个 taskId
→ {"result":{"id":"18fc17c260b04b8482b63e1b8353a666",
             "contextId":"e46ab040d4de42c3b453350f5e64c99d",
             "status":{"state":"TASK_STATE_COMPLETED",...},
             "artifacts":[{"artifactId":"reply","parts":[{"text":"好"}]}]}}
```

契约回归：`44/0`；其余单测 `A2AMethodAliasTests` 12/0、`A2AGrpcAuthTests` 4/0、`A2AProtocolTests` 28/0、
`DataRootMigrationTests` 12/0（白名单防漂移锁通过）。

## 5. 三项补全（2026-12-01 下午）

### 5.1 事件流持久化：能落盘、能回放，但**接管不了官方 resubscribe**

新增 `a2a_events(id, task_id, kind, text, created_at)`，handler 在 chunk 泵里逐条写入
（每任务保留最近 2000 条）。`LoadEventsAsync(taskId)` 按写入顺序读回。

**诚实的边界**：这**不能**让官方 `tasks/resubscribe` 回放历史 ——
`ChannelEventNotifier` 是具体类（不是接口，`A2AServer` 构造里直接收它），换不掉；
而且官方对**终态任务直接拒绝订阅**（`Task is in a terminal state and cannot be subscribed to`），
所以"重启后订阅中断任务"这条路 SDK 本身就不开。

它的真实用途是两个：
1. 崩溃后诊断——能看清中断前到底产出了什么（`payload` 只存任务快照，chunk 级细节只在这里）；
2. 需要时由我们自己的接口回放（`LoadEventsAsync` 已就绪，暂未接 HTTP 端点）。

### 5.2 运行中任务：重启收口

`RecoverOrphanedAsync()` 在宿主启动时跑一次：把 `state IN (Working, Submitted)` 且
**`owner <> 本实例`** 的任务标成 `FAILED`（message：宿主重启，任务被中断），
**已产出的 artifacts 保留** —— 中断不等于没价值。

按 owner 过滤是必须的：同一数据根可能跑着第二个宿主（调试/双开），
不区分就会把**对方正在跑**的任务标死。

两个坑：

| 现象 | 根因 | 修法 |
|---|---|---|
| 启动报 `no such column: owner` | `CREATE TABLE IF NOT EXISTS` **不会给已存在的表加列**（旧数据根的库早就建好了） | 查 `pragma_table_info('a2a_tasks')`，缺列就 `ALTER TABLE ADD COLUMN` |
| 收口静默不生效（日志都没有） | `state` 列存的是**枚举名** `Working`（`TaskState.Working.ToString()`），恢复 SQL 却查 `'TASK_STATE_WORKING'` | 两种写法都认，兼容早期数据 |

### 5.3 跨进程单流保护

`a2a_locks(context_id PK, owner, expires_at)` + 租约：

- 获取：`INSERT ... ON CONFLICT DO UPDATE ... WHERE expires_at < now OR owner = me`，`changes > 0` 即拿到；
- 续租：60 秒一次心跳（TTL 3 分钟），持有者崩溃后最多 3 分钟别人能接管；
- 释放：`DELETE ... WHERE owner = me`（别人的锁删不掉）；
- **fail-open**：锁表本身出错时放行 —— 跨进程互斥是加固、不是安全边界，它挂了不该让所有 A2A 请求失败。

**为什么不用文件锁 / 命名 Mutex**：那些没有超时语义，持有者崩溃就是永久死锁；
SQLite 租约自带 TTL，最坏情况只是多等一个 TTL。

真机（同数据根起两个宿主）：

```
A(5327) 正在跑 ctx-lock 的长任务
B(5328) 用同一 contextId 发消息
→ {"state":"TASK_STATE_REJECTED",
   "message":{"parts":[{"text":"这个 contextId 已被另一个宿主实例占用"}]}}
```

### 5.4 验证

| 项 | 结果 |
|---|---|
| 跨进程锁 | B 被拒（REJECTED + 明确文案） |
| 事件落盘 | `a2a_events` 有 1 条 `artifact '好'` |
| 崩溃收口 | 杀掉正在跑的宿主 → 重启 → 该任务 `TASK_STATE_FAILED` + artifacts 保留 |
| 单测 | `A2ARuntimeStoreTests` **9/0**（锁互斥/重入/续租/接管、事件顺序与裁剪、收口只清别人的） |
| 契约回归 | **44/0** |

### 5.5 事件回放端点（**我们的扩展，不是 A2A 规范接口**）

```
GET /v1/a2a/tasks/{taskId}/events?since=<lastId>&limit=<1..2000>
Authorization: Bearer <token>

{"taskId":"44b1…","contextId":"ctx-replay","state":"Completed",
 "since":0,"lastId":8,
 "events":[{"id":8,"kind":"artifact","text":"A\nB\nC","at":"2026-12-01T09:02:48Z"}]}
```

- **增量**：客户端记住 `lastId`，下次带 `?since=<lastId>`，只拿更新的；没有新事件返回空数组、`lastId` 不变。
- **鉴权**：挂在 `/v1` 前缀下，自动被那套 token 中间件覆盖（无令牌 401）。
- **404**：任务不存在。
- **为什么不是 A2A 规范接口**：规范里没有"读历史事件"的 RPC（`tasks/resubscribe` 只服务进行中的任务），
  所以这是给**我们自己的排障/回放**用的，官方客户端不认。

真机：

```
GET …/events            → 1 条事件，lastId=8
GET …/events?since=8    → events=[]，lastId=8
GET …/events?since=7    → lastId=8（1 条）
GET …/tasks/task-nope/events → 404
GET …/events（无令牌）  → 401
```

### 5.6 锁与任务的原子性

**问题**：抢锁与"任务落库"是两条语句（任务由 SDK 在 `SubmitAsync` 时写），
进程若在 `finally` 释放之前被杀，锁会一直留到 TTL（3 分钟），期间同 contextId 的请求全被拒。

**做法**：给锁加 `task_id` 绑定 + 启动时清理：

1. handler 在 `SubmitAsync` 之后立刻 `BindLockTaskAsync(contextId, taskId)`；
2. 启动时 `PurgeStaleLocksAsync()` 删两类锁（**只删别人的**）：
   - `expires_at < now`（持有者崩了没续租）；
   - 绑定的任务已 `Completed/Failed/Canceled/Rejected`（进程在 finally 前被杀）。

**边界（诚实）**：这不是事务级原子性 —— 任务由 SDK 写，无法与抢锁同事务。
但把"锁泄漏窗口"从 **3 分钟** 降到了 **下次启动即清**，而且"锁拿到了但任务没登记"
（task_id 为空）仍只能等 TTL 兜底。

真机：造一条"未过期但任务已 Completed"的锁 → 重启宿主：

```
[A2A] 清理 1 条陈旧锁
锁表 → []
同一 contextId 立刻可用 → TASK_STATE_COMPLETED（不用等 3 分钟）
```

## 6. 还没做

| 项 | 说明 |
|---|---|
| 锁与任务的真事务 | 任务由 SDK 写，无法与抢锁同事务；"锁在、任务没登记"仍靠 TTL 兜底 |
| 多实例的会话隔离 | 任务表共享了，但 `chat_history.db` 的会话仍是各进程各写 |
| 事件回放的实时性 | 端点只读落盘数据（任务结束/中断后完整），**不推送**；进行中的实时流仍走官方 `resubscribe` |
