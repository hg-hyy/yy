# 多实例会话隔离（`/v1/chat` 跨进程租约）

- 日期：2026-12-01
- 产物：`src/Agent/Web/CrossProcessLease.cs`、`AgentWebHost`（流式 + 非流式两条路径接入）、`Tests/StudioTest/CrossProcessLeaseTests.cs`
- 前置：`a2a_locks` 租约表（见 `docs/a2a-task-persistence-2026-12-01.md` §5.3）

## 1. 问题：同 key 跨进程，历史会被静默污染

`TryBeginActive` 维护的是**本进程**的活跃会话表。服务 + 控制台同时开、或两个宿主都对外提供
Web UI 时，同一个 session key 会被两个进程同时驱动 —— 浏览器把 key 存在本地，两次请求落到
不同实例就会撞上。

实测（两个宿主、同数据根、同 key 并发）：

```
SessionId='web-iso-test'
17:10:39.067  seq=…700001  用户: 只回答：我是A          ← 进程 A
17:10:39.069  seq=…700002  用户: 只回答：我是B          ← 进程 B
17:10:39.126  seq=…710002  助手: 我是A                  ← 进程 A
17:10:39.127  seq=…710002  助手: 这个我不能直接回答…      ← 进程 B
```

两个后果：

1. **两条对话线混在一个 SessionId 下**，下次加载历史会看到「两个提问 + 两个回答」，配对错乱；
2. **`seq` 撞了**（`Seq` 是 `Interlocked.Increment` 的进程内自增，跨进程不唯一）。
   排序是 `(Timestamp, Seq)`，时间戳兜住了顺序，但「进程内唯一」的假设在双开下不成立。

整个过程**不报错、不告警、不打日志** —— 用户只会觉得"AI 记混了"。

## 2. 方案选择

| 方案 | 成本 | 效果 | 结论 |
|---|---|---|---|
| **A. 会话级跨进程租约** | 半天 | 同 key 跨进程 → 409 | ✅ 采用 |
| B. 全库单实例锁（第二个宿主拒绝启动） | 2 小时 | 彻底 | ❌ 改变部署形态，堵死"服务+控制台"这个正当用法 |
| C. 只告警不阻止 | 1 小时 | 日志可见，污染照旧 | ❌ 治不了病 |

选 A 的关键理由：租约设施（`a2a_locks` + TTL + 心跳 + fail-open）上一轮已经建好，这里只是复用。

## 3. 实现

### 3.1 租约随 **run** 释放，不随请求

这是最容易写错的地方。`/v1/chat` 有 interrupt/resume：挂起时**请求结束但 run 还活着**。
若把锁绑在请求作用域，挂起瞬间锁就没了，另一个实例会在挂起窗口里插进来。

所以锁挂在 `SessionRun.CrossProcess` 上，在 run 自己的 `finally` 里释放
（那里已经有 `Heartbeat?.Dispose()`、`SetActive(false)` 等收尾）。

### 3.2 两条路径都要接

| 路径 | 原有保护 | 补的 |
|---|---|---|
| 流式（`stream:true`） | `TryBeginActive`（进程内） | 抢锁 → 失败 409 |
| 非流式（`stream:false`） | **没有** `TryBeginActive`，只靠 `AgentService` single-flight | 同样抢锁 → 失败 409 |

非流式那条容易被漏掉：它直接 `hosted.SetActive(key, true)`，看起来"有保护"，其实只挡了同进程的并发执行。

### 3.3 心跳与 fail-open

- 心跳：60 秒续一次，TTL 3 分钟 —— 流式请求可能跑十几分钟，只靠首次抢到的租约不够；
- fail-open：租约存储异常时**放行**（返回一个不阻止的句柄）。跨进程互斥是加固、不是安全边界，
  它挂了不该让所有对话请求失败。

### 3.4 409 的文案

```
{"error":"这个会话正被另一个宿主实例处理（同一数据根多实例部署）。
          请稍后重试；如果那个请求已经断开，最多等 3 分钟租约自动过期。",
 "reason":"cross-process-lease"}
```

`reason` 是给前端/排障用的：能一眼区分"同实例已有流在跑"（原有 409）与"被别的实例占着"。

## 4. 验证

### 单测（`CrossProcessLeaseTests`，4/0）

两个 store 实例（同 db 文件）模拟两进程：只有一个拿到、释放后别人能拿、重复 Dispose 幂等、
同实例可重入（进程内互斥仍由 `TryBeginActive` 负责）。

### 真机（双开、同数据根）

```
A(5337) 起一个"数到 30"的流式长任务 → 占住 chat:iso2
B(5338) 同 key 发非流式请求
→ HTTP 409  {"reason":"cross-process-lease"}

A 的 run 结束（锁随 run 释放）
B 再发同 key
→ HTTP 200  {"key":"web-iso2","text":"我是B"}
```

回归：`A2ARuntimeStoreTests` 13/0、`A2ATaskStoreTests` 6/0、`A2AMethodAliasTests` 12/0、
`A2AGrpcAuthTests` 4/0、`A2AProtocolTests` 28/0、`DataRootMigrationTests` 12/0；
A2A 契约 HTTP 侧 30/0。

## 5. 边界

| 项 | 说明 |
|---|---|
| `Seq` 跨进程仍可能重复 | 排序靠 `(Timestamp, Seq)` 兜住；要彻底解决得改成「从库里取 MAX(Seq)+1」或「时间戳×1000+序号」，每轮多一次查询 |
| 只保护同数据根 | 不同 `--data-root` 的实例本来就互不干扰（各自的库），不需要锁 |
| 锁不覆盖 `/v1/sessions` 删除 | 删会话与对话并发时仍可能互相影响（窗口很小，未处理） |
| 非流式的锁持有时间 = 整次模型调用 | 与流式一致，符合"一个会话同一时刻只处理一个请求"的语义 |
