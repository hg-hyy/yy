# 失败取证与会话记账：两个"看起来有、其实没有"（2026-12-02）

> 上一轮音频口径收口后盘点"还有哪些未完成"，挑出两条**静默型**问题修掉。
> 两条的共同点：不报错、日志正常、界面正常，只是"该做的事从来没做"。

## 1. 工具失败截图是个空壳

### 现象

`AgentMiddlewares` 的 `ToolCallMiddleware` 在每次工具失败时都会调
`TryCaptureScreenshotAsync(functionName)`。函数体是：

```csharp
var screenshotsDir = Path.Combine(DataRoot.Resolve(), "screenshots");
Directory.CreateDirectory(screenshotsDir);
var file = Path.Combine(screenshotsDir, $"{functionName}_{DateTime.Now:yyyyMMdd_HHmmss}.png");
// TODO: 接你的 Playwright page.ScreenshotAsync(file)
await Task.CompletedTask;
```

建目录、拼文件名、**然后什么都不做**，`catch {}` 吞掉一切。于是"工具失败自动取证"
从上线起就没生效过，唯一可见的副作用是 `screenshots/` 目录被建出来。

### 为什么不能"填一行"

中间件是 `static`，手里没有 `IPage`。产品里有 5 处各自 `new PlaywrightTools(...)`
（`TestRunViewModel` / `FlowBrowserAutomation` / `SutEvidenceCollector` /
`BrowserCoDriveTools` / `HostComposition` 的 DI 单例），**DI 那个单例不知道真实用例跑在哪一页**。
所以"在 DI 上加个服务"解决不了，必须由真正持有页面的实例登记。

### 修法

`PlaywrightTools`：

- `SetPage` 时登记**弱引用** `_lastOwner`（不延长生命周期；页面摘掉时只撤自己的登记）；
- 新增静态 `TryCaptureFailureScreenshotAsync(toolName, ct)`：从弱引用取实例 → 取 `_page` →
  截一张到 `{DataRoot}/Screenshots/fail_{tool}_{时间}.png` → 返回路径。

四个"不截"的判据（写进代码注释，也钉在用例里）：

| 情况 | 为什么 |
|---|---|
| 从没 `SetPage` | 纯文件 / 协议工具，截不出"现场" |
| `page.IsClosed` | 只会拿到 `TargetClosedException` |
| 用户已取消 | 停止后不需要现场，也不该再拖 5 秒 |
| 同名工具 60 秒内已截过 | 批量失败会刷出上百张同一页的图 |

另外两条：

- **不再静默**：截图失败记一条 `warning`。旧实现吞光的结果是"以为有图、其实没有"，排障两头空。
- **路径回填给模型**：`agentText += "\n[screenshot] 失败现场已截图：{path}…"`。
  不告诉模型就等于只对"事后翻目录的人"可见，模型既不知道有图，也不会提议打开。

顺手统一路径口径：旧代码写 `screenshots`（小写），`PlaywrightTools` / `BuiltinTools` 写
`Screenshots`。Windows 不敏感，但换到 Linux 就是两个目录。

## 2. 会话作用域建了，读的一侧没改

### 现象

`AgentPlanMode.CurrentSessionId` 是**进程级静态委托**（"当前 UI 选中的会话"）。
Web 多实例 / 并发两条流并存时，最后一个设置的人赢。

2026-11-30 已经在 `AgentService.SendImplAsync` 里立了 `AgentSessionScope`（`AsyncLocal`），
注释甚至写明"工具可能拿着别人的会话 id 去读写"。但**读的那一侧没改**：

- `AgentMiddlewares` 6 处（效果账 `ToolEffectStore` / 错误账 `ToolErrorLog` / 死信 `DeadLetterStore`）
- `AgentService.SessionId`（goal 轮次预算、请求日志、trace 归属）

后果不是报错，而是**账记到别人头上**：A 的失败记进 B 的错误账、A 的死信去 B 的队列里销账、
B 的窗口轮换笔记被 A 的工具读到。

### 修法

- `AgentMiddlewares.AccountingSessionId()`：`AgentSessionScope.Current ?? AgentPlanMode.CurrentSessionId`，
  6 处统一走它。没有作用域时（控制台 / 单测 / 脚本直调）行为与旧实现**完全一致**。
- `AgentService.SessionId` 同样改成就地优先，`TurnTrace.Begin` 直接用它（原来单独再取一次全局值）。
- 顺带修一个嵌套坑：`SendImplAsync` 建立作用域时用
  `_sessionIdProvider?.Invoke() ?? AgentSessionScope.Current`。
  子 Agent / 程序化调用方不传 provider，旧写法会把作用域**清成 null**，
  于是子 Agent 的工具失败、死信、trace 全掉进 `default`，父会话那边一条痕迹都看不到。

### 哪些地方**不该**跟着作用域走

"作用域优先"不能无脑全局铺开。同一个 `SessionId` 属性被四个口径共用，它们的正确值不一样：

| 口径 | 用谁 | 为什么 |
|---|---|---|
| 错误账 / 死信 / 效果账（中间件） | **作用域** | 这才是本次修复目标：账要记在这一轮的真实归属上 |
| `TurnTrace` / `AgentRequestLog` | **作用域** | 纯日志，跟着实际执行流才可追溯 |
| `RunBudgetGuard` | **作用域** | 委派出去的 run 本就该复用父的共享计数器（防止主+子+孙把一轮放大到 120 轮） |
| goal 轮次预算（`AgentGoalStore`） | **本实例委托** | 子 Agent 继承父作用域后，每一轮模型请求都会去扣**父会话**的 goal 预算；一轮主对话挂几个子 Agent 就 `GoalBudgetExhausted` 了。口径必须与 `GoalTools` 一致 |
| 会话日志 JSONL / UI `turn` 事件 | **本实例委托** | 子 Agent 从不发 `turn/end`；让它写父会话的 JSONL，UI 会收到永不闭合的 start，原文里也混进子 Agent 的活动 |

## 3. 门禁

| 门禁 | 结果 |
|---|---|
| 反证：注释掉 `RememberAsLastPageOwner` + 把 `AccountingSessionId` 回退成全局 | **5 条红**（2 截图 + 3 会话），恢复后全绿 |
| `FailureScreenshotTests`（新，5 条：无页面 / 真落盘 / 节流 / 已关闭 / 已取消） | PASS |
| `FailureScreenshotLiveTests`（新，活体：真 Chromium 截一张） | 带 `TESTSTUDIO_PLAYWRIGHT_LIVE=1` 跑通（9.3s，PNG > 1KB）；默认 SKIP |
| `TurnSessionAccountingTests`（新，4 条：作用域优先 / 作用域外兼容 / 并发不串 / 嵌套恢复） | PASS |
| `*Agent*`（301 条） | PASS |
| `*Agent*`+`*AgUi*`+`*SubAgent*`+`*Tool*`+`*Playwright*`+新增两组（711 条） | PASS（2 SKIP：音频活体 / 截图活体） |
| `dotnet build TestStudio.slnx` | 0 错误；改动文件 0 警告 |

假页面用 `DispatchProxy`，只拦 `ScreenshotAsync`（往 `Path` 写 PNG 头并计数）与 `IsClosed`，
其余成员给默认值 —— 为一条"失败兜底"用例起真浏览器不划算。
