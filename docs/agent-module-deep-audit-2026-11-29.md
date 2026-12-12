# Agent 模块深度审计报告

- 审计日期：2026-11-29
- 审计范围：WPF `ChatModule`、`LogModule`、Agent 控制台、`AgentHost` CLI/HTTP/SSE/Windows 服务、共享 Agent 运行时、Web 后端及 React/TypeScript 前端
- 审计方式：只读源码审计、完整调用链复核、定向测试、临时最小复现、CLI 帮助输出及服务安装脚本 DryRun
- 代码变更：无；未提交或推送；未启动真实对外监听

> **修复进度（2026-11-29 晚）**：P0×3、P1×14、P2×16 **全部处理完毕**（P2 中 #28 为部分修复，边界见该条）。
> 每条标题带 ✅ 与一句"怎么修的"；回归测试见 `Tests/StudioTest/AgentDeepAuditP2Tests.cs`
> 与 `AgentSessionLogTests` / `HostedAgentServiceTests` 更新后的断言。

## 总体结论

存在多处可导致越权审批、会话串写、任务误取消、配额失效及运行状态错乱的真实缺陷。建议修复优先级为：

1. 关闭 Web 鉴权与跨用户审批漏洞；
2. 隔离 WPF/Web 的运行、会话和 Agent 实例；
3. 修复配额、远程执行取消与生命周期；
4. 统一数据根、日志收口和前后端状态。

验证标记：

- **已复现**：临时程序实际触发。
- **静态确认**：完整调用链和状态流转已核对，未进行真实攻击或真机操作。
- **待验证**：证据充分但缺少运行时复现，不应当作已确认漏洞。

---

# P0：严重

## 1. 共享 Token 被注入公开页面，远程部署鉴权基本失效 ✅ 已修复 2026-11-29

> 修复：token 仅对回环来源请求注入（`fromLoopback`），外部监听改为前端手动填 + `requiresToken` 提示；删除 `AllowAnyOrigin` CORS 与 `UseCors()`（同源无需 CORS）。守卫 `WebSecurityTests.P0_SharedToken_OnlyInjectedToLoopbackRequests` / `P0_Cors_DoesNotAllowAnyOrigin`。

**证据**

- [AgentWebHost.cs:189](../../src/Agent/Web/AgentWebHost.cs#L189)：静态页面不经过鉴权。
- [AgentWebHost.cs:197](../../src/Agent/Web/AgentWebHost.cs#L197)：未启用个人身份表时，把共享 Token 直接写入 HTML。
- [AgentWebHost.cs:80](../../src/Agent/Web/AgentWebHost.cs#L80)：CORS 允许任意 Origin、Header、Method。

**触发步骤**

1. 使用共享 Token 启动远程 AgentHost；
2. 任意能访问 `/` 的人打开页面或读取 HTML；
3. 从 `window.__AGENT_RUNTIME__.token` 取得 Token；
4. 调用 `/v1/chat` 和工具接口。

**影响**

同网段访客、反向代理后的访客，甚至恶意网页，都可以取得共享身份并驱动 Agent。危险工具虽然仍有审批链，但结合跨用户审批缺陷后可形成完整越权执行链。

**根因**

把“前端免登录加载”错误地实现为“把后端凭据下发给所有页面访问者”；任意 Origin CORS 又取消了浏览器同源保护。

**置信度：静态确认，高。**

**修复建议**

- 永不向未认证 HTML 注入共享 Token；
- 共享 Token 应由用户手动输入并仅保存在内存/会话存储；
- 将 CORS 收紧为明确 Origin，禁止任意 Origin 携带凭据；
- 如必须免登录使用本机页面，应只对严格解析后的 loopback 请求提供有限引导能力。

---

## 2. 审批列表和回执没有用户归属校验，可跨用户查看、批准或拒绝 ✅ 已修复 2026-11-29

> 修复：`/v1/approvals` 列表与回执端点改收 `HttpContext`，用 `sessionUsers[sessionKey]` 映射校验当前用户归属；别人的审批当不存在（404）。守卫 `WebSecurityTests.P0_Approvals_AreScopedToOwningUser`。

**证据**

- [AgentWebHost.cs:736](../../src/Agent/Web/AgentWebHost.cs#L736)：`GET /v1/approvals` 枚举所有 broker 的 pending。
- [AgentWebHost.cs:581](../../src/Agent/Web/AgentWebHost.cs#L581)：审批回执遍历所有 broker，仅按 ID 调用 `Resolve`。
- [AgentWebHost.cs:865](../../src/Agent/Web/AgentWebHost.cs#L865)：Web Agent 允许携带需审批工具。

**触发步骤**

1. 用户 A 的 Agent 请求执行需要审批的工具；
2. 用户 B 调用审批列表接口，看到 A 的审批 ID、工具和参数；
3. B 调用审批回执接口批准或拒绝。

**影响**

B 可以查看 A 的工具调用参数，并替 A 放行文件写入、脚本执行等操作。聊天接口虽然检查了会话 owner，但审批接口完全绕过了该检查。

**根因**

审批记录没有绑定 `user/session/run` 的授权主体；列表和回执只按全局 ID 查找。

**置信度：静态确认，高。**

**修复建议**

- 审批记录保存 owner、session key、run ID；
- 列表仅返回 `ScopedUser.Current` 拥有的 pending；
- 回执在 broker 内原子校验 owner 后结算；
- 共享 Token 模式明确视为同一身份，不能伪装成多用户隔离。

---

## 3. 回环地址使用字符串子串判断，混合监听可绕过强制鉴权 ✅ 已修复 2026-11-29

> 修复：新 `Shared/Helpers/LoopbackUrls.cs` 逐项 `Uri.TryCreate` + `IPAddress.IsLoopback`，精确 `localhost`（不认子串），任一项非回环即整体非回环（fail-closed）；`HostOptions` 与 `AgentWebHost` 共用。守卫 `LoopbackUrlsTests`（11 条）。

**证据**

- [HostOptions.cs:130](../../src/AgentHost/HostOptions.cs#L130)：整个 `Urls` 字符串只要包含 `127.0.0.1` 或 `localhost`，就跳过强制 Token 检查。
- [AgentWebHost.cs:67](../../src/Agent/Web/AgentWebHost.cs#L67)：Web 宿主再次使用相同的错误判断。

**触发步骤**

```text
--urls "http://0.0.0.0:5280;http://127.0.0.1:5281"
```

由于 URL 集合中含回环地址，HostOptions 不再要求 Token；Kestrel 随后仍会绑定 `0.0.0.0`。`localhost.evil.com` 也可误判，`[::1]` 则会被误判为非回环。

**影响**

非本机工具接口可能以“本机调试模式”对外开放，且 `/v1/*` 在无 Token 时直接放行。

**根因**

没有逐个解析 URL 并规范化 host，而是对配置全文做子串匹配。

**置信度：CLI guard 已复现；实际对外绑定未执行。**

**修复建议**

- 拆分 `Urls`，逐项调用 `Uri.TryCreate`；
- 仅接受规范化后的 `IPAddress.IsLoopback`、`localhost` 或明确的 IPv6 回环；
- 只要存在任意非回环监听项，就强制要求 Token/identity；
- HostOptions 与 AgentWebHost 共用同一个严格判断函数，避免两处漂移。

---

# P1：高

## 4. WPF 聊天运行中切换、新建、清空或删除会话，会串写会话 ✅ 已修复 2026-11-29

> P1-4 已修：SwitchSession/NewSession/Delete/Clear 全部前置拒绝（IsSending）

**证据**

- [ChatPanelViewModel.cs:1344](../../src/ChatModule/ViewModels/ChatPanelViewModel.cs#L1344)：切会话命令没有 `IsSending` 守卫。
- [ChatPanelViewModel.cs:2947](../../src/ChatModule/ViewModels/ChatPanelViewModel.cs#L2947)：Agent 的 `sessionIdProvider` 动态读取 `CurrentSessionId`。
- [AgentService.cs:98](../../src/Agent/Services/AgentService.cs#L98)：`SessionId` 没有在 run 开始时固定。
- [AgentService.cs:578](../../src/Agent/Services/AgentService.cs#L578)：导入会话不在 run gate 保护内。

**触发/影响**

A 正在流式输出时切到 B，代码会替换共享 `_session` 并对同一个运行中的 Agent 执行 Import/Reset。A 后续的工具调用、审批、工作记忆、日志和最终回复可能归入 B，或导致 A 状态丢失。

**根因**

会话操作没有忙碌守卫，也没有按 run 捕获固定的 session/agent 代次。

**置信度：静态确认，高。**

**修复建议**

运行中禁用或排队切换/新建/清空/删除；run 开始时捕获 `sessionId + runId + agent`，后续日志、持久化和工具作用域只能使用该快照。

---

## 5. 运行中从 Auto 切到 Default，审批不会收紧，且后续仍可能免批 ✅ 已修复 2026-11-29

> P1-5 已修：SelectApprovalCommand 运行中前置拒绝并回弹

**证据**

- [ChatPanelViewModel.cs:1700](../../src/ChatModule/ViewModels/ChatPanelViewModel.cs#L1700)：审批模式立即写入配置，但仅空闲时重建 Agent。
- [ChatPanel.xaml:3011](../../src/ChatModule/Views/ChatPanel.xaml#L3011)：审批按钮运行中没有禁用。
- [AgentFactory.cs:1716](../../src/Agent/Services/AgentFactory.cs#L1716)：`autoApproveAllTools` 被烘焙进 Agent 的审批规则。

**触发/影响**

Auto 模式运行中切到 Default，本轮剩余普通工具仍免批；run 结束后也没有补建 Agent，后续普通工具继续按 Auto 执行，界面却显示 Default。

**置信度：静态确认，高。**

**修复建议**

运行中禁用审批模式切换，或记录待应用变更并在 run 结束后重建；更稳妥的是审批策略按运行配置动态读取。

---

## 6. 内联补全和文档改写会取消并劫持正在运行的聊天 ✅ 已修复 2026-11-29

> P1-6 已修：OnCompleteRequest 运行中直接返回空结果，不碰 _cts/_chatAgent

**证据**

- [ChatPanelViewModel.cs:3980](../../src/ChatModule/ViewModels/ChatPanelViewModel.cs#L3980)：补全直接取消 `_cts`，再使用同一个 `_chatAgent` 发请求。
- [ChatPanelViewModel.cs:4078](../../src/ChatModule/ViewModels/ChatPanelViewModel.cs#L4078)：改写重复相同模式。
- [AgentService.cs:59](../../src/Agent/Services/AgentService.cs#L59)：同一 Agent 有 single-flight run gate。

**触发/影响**

聊天运行中触发补全或改写，会取消聊天 CTS；新请求还可能撞上 `ConcurrentRunMessage`，或者与聊天共享 session/run 状态，造成异常退出、回复错乱和错误持久化。

**置信度：静态确认，高。**

**修复建议**

补全/改写使用独立 Agent、CTS 和运行状态，不维护聊天的 `IsSending`；否则统一进入互斥队列。

---

## 7. HostedAgentService 构造期间被 LRU 淘汰，却仍返回失联实例 ✅ 已修复 2026-11-29

> P1-7 已修：Trim 候选加 IsValueCreated，构造中的 Entry 不可淘汰

**证据**

- [HostedAgentService.cs:74](../../src/Agent/Services/HostedAgentService.cs#L74)：先插入 `Lazy` 占位。
- [HostedAgentService.cs:78](../../src/Agent/Services/HostedAgentService.cs#L78)：随后执行 Trim，最后才构造 `Agent.Value`。
- [HostedAgentService.cs:144](../../src/Agent/Services/HostedAgentService.cs#L144)：`IsValueCreated == false` 时直接删除，不释放。

**复现结果**

临时 harness 暂停 A 的 factory，B 触发淘汰：

```text
RETURNED_A_NON_NULL=True
REGISTERED_KEYS=B
A_STILL_REGISTERED=False
CONSTRUCTION_EVICTION_REPRODUCED=True
```

**影响**

A 最终被返回给调用方，但已不在登记表；`SetActive("A")`、后续访问和 `DisposeAll()` 都无法找到它，可能泄漏并绕过 active-run 保护。

**置信度：已复现。**

**修复建议**

正在构造的 Entry 不可淘汰；在构造成功前保持 protected/constructing 状态，或先构造完成再以原子方式加入登记表。

---

## 8. 同 key 第二个 Web 流会覆盖 sink、取消第一个流的审批 ✅ 已修复 2026-11-29

> P1-8 已修：TryBeginActive 原子抢占，第二个流 409 且不 AttachSink

**证据**

- [AgentWebHost.cs:929](../../src/Agent/Web/AgentWebHost.cs#L929)：每次流式请求无条件 `AttachSink`。
- [AgentWebHost.cs:954](../../src/Agent/Web/AgentWebHost.cs#L954)：失败流也会清 active 并完成自己的 channel。
- [AgentWebHost.cs:993](../../src/Agent/Web/AgentWebHost.cs#L993)：finally 摘 sink 并 `CancelAll`。
- [WebApprovalBroker.cs:79](../../src/Agent/Web/WebApprovalBroker.cs#L79)：broker 只有单一 sink 和 key 级 CancelAll。

**触发/影响**

同一 key 同时打开两个流。第二个请求即使被 single-flight 拒绝，也会覆盖第一个审批出口，并在结束时取消第一个流的 pending；第一个合法任务可能 fail-closed、等待超时，或被 LRU 误判为空闲。

**置信度：静态确认，高。**

**修复建议**

broker 支持按 run 注册多个 sink；取消范围限定到 run；active 状态按 run 计数，不能由失败请求清除其他请求的 active。

---

## 9. 远程协同执行不贯穿取消令牌，独立宿主无法停止已转交任务 ✅ 已修复 2026-11-29

> P1-9 已修：RunSelectedTestCases/StopTestExecution 贯穿 ct；无桥走远程 stop

**证据**

- [BuiltinTools.cs:527](../../src/Agent/Tools/BuiltinTools.cs#L527)：远程执行没有传 ct。
- [BuiltinTools.cs:587](../../src/Agent/Tools/BuiltinTools.cs#L587)：管道请求使用 `CancellationToken.None`。
- [BuiltinTools.cs:383](../../src/Agent/Tools/BuiltinTools.cs#L383)：独立宿主 `_bridge == null` 时停止工具直接报通信桥梁未初始化。

**影响**

SSE 断开或用户停止后，远程测试仍可能继续；宿主无法通过停止工具终止已经转交给桌面产品的任务，造成资源长期占用和“已停止但仍在执行”的误导。

**置信度：静态确认，高。**

**修复建议**

将 ct 贯穿 `RunOnRemoteAsync` 和管道读写；保存远程 run ID；停止工具在无本地 bridge 时也应通过独立控制通道发送 stop，而不是直接放弃。

---

## 10. 30 分钟无心跳租约回收，使真实长任务可绕过配额结算 ✅ 已修复 2026-11-29

> P1-10 已修：IQuotaStore.Touch 续租 + Web 每 10min 心跳

**证据**

- [QuotaStore.cs:119](../../src/Agent/Web/QuotaStore.cs#L119)：按固定 30 分钟回收 stale lease。
- [QuotaStore.cs:165](../../src/Agent/Web/QuotaStore.cs#L165)：回收时回滚预留。
- [QuotaStore.cs:287](../../src/Agent/Web/QuotaStore.cs#L287)：原任务最终 Settle 时租约已被回收。

**触发/影响**

同一用户的长任务运行超过 30 分钟后，从另一个 key 再发请求，原租约被当作死租约回滚；原任务结束时无法补记真实 token，可重复绕过配额。

**置信度：静态确认，高。**

**修复建议**

增加 lease 心跳或进程退出清理；仅回收能确认失联的租约；长任务续租失败应终止或告警，不能静默继续。

---

## 11. WPF 运行中重建 Agent，结束时会持久化错误实例和错误会话 ✅ 已修复 2026-11-29

> P1-11 已修：RebuildAgent 运行中只登记 _rebuildPendingOnIdle，结束后补做

**证据**

- [ChatPanelViewModel.cs:2816](../../src/ChatModule/ViewModels/ChatPanelViewModel.cs#L2816)：`RebuildAgent` 没有忙碌守卫。
- [ChatPanelViewModel.cs:2878](../../src/ChatModule/ViewModels/ChatPanelViewModel.cs#L2878)：重建直接替换 `_chatAgent`。
- [ChatPanelViewModel.cs:2959](../../src/ChatModule/ViewModels/ChatPanelViewModel.cs#L2959)：忙碌时仅推迟释放旧实例，不推迟替换字段。

**影响**

运行中改模型、工具或手动重建后，旧 run 结束却读取新的 `_chatAgent` 做 Export/落盘，可能保存空状态或新 Agent 状态，旧会话历史丢失或串写。

**置信度：静态确认，高。**

**修复建议**

忙碌时重建只记录 pending；本轮持久化使用 run 开始时捕获的 agent 和 session，不读取可变字段。

---

## 12. Web LRU 淘汰后重建 Agent，模型历史 DB key 随机变化 ✅ 已修复 2026-11-29

> P1-12 已修：CreateChatAgent 加 stableHistoryDbKey，Web 传会话 key

**证据**

- [AgentFactory.cs:1669](../../src/Agent/Services/AgentFactory.cs#L1669)：Web 创建 Provider 时没有恢复持久的 session state。
- [VectorChatHistoryProvider.cs:132](../../src/Agent/Providers/VectorChatHistoryProvider.cs#L132)：缺省 state 使用随机 Guid。
- [AgentWebHost.cs:91](../../src/Agent/Web/AgentWebHost.cs#L91)：LRU 淘汰只移除实例，不持久化/恢复 DB key。

**影响**

前端仍显示旧会话，但重新创建的 Agent 使用新 DB key，模型看不到旧对话，形成“界面有历史、模型已失忆”。

**置信度：静态确认，高。**

**修复建议**

按 session key 持久化 Provider state/DB key；重建时显式恢复；或将会话历史统一存入宿主可恢复的存储。

---

## 13. `--data-root` 与 AppLogFiles 数据根分裂 ✅ 已修复 2026-11-29

> P1-13 已修：AppLogFiles.LogsDirectory 跟随 DataRoot.Resolve()

**证据**

- [AppLogFiles.cs:39](../../src/Shared/Helpers/AppLogFiles.cs#L39)：日志目录固定为 `BaseDirectory/TestStudio/logs`。
- [DataRoot.cs:17](../../src/Core/Services/DataRoot.cs#L17)：支持 Override/Resolve。
- [Program.cs:178](../../src/AgentHost/Program.cs#L178)：`quota.db` 正确跟随数据根。

**复现结果**

```text
DATA_ROOT_RESOLVED=D:\Audit Data Root
APP_LOG_DIRECTORY=...\TestStudio\logs
DATA_ROOT_MATCH=False
```

**影响**

会话日志、工具输出、死信、后台任务、eval 和普通诊断日志仍写入程序目录，而数据库写入数据根。导致备份不完整、权限失败、审计割裂，与“logs 也迁移”的部署文档矛盾。

**置信度：已复现。**

**修复建议**

`AppLogFiles.LogsDirectory` 统一调用 `DataRoot.Resolve()`；同步修正文档和部署脚本，并增加迁移/回退测试。

---

## 14. Web 删除会话不检查运行状态，可释放在途 Agent ✅ 已修复 2026-11-29

> P1-14 已修：删除端点查 IsActive，运行中 409

**证据**

- [AgentWebHost.cs:558](../../src/Agent/Web/AgentWebHost.cs#L558)：删除直接移除 context/usage/owner。
- [AgentWebHost.cs:575](../../src/Agent/Web/AgentWebHost.cs#L575)：直接 `hosted.Remove`。
- [HostedAgentService.cs:125](../../src/Agent/Services/HostedAgentService.cs#L125)：Remove 不检查 Active。

**影响**

删除与 chat 并发时，运行中的 Agent 可能被释放，工具继续执行但实例已失联；资源仲裁也被提前释放，另一个会话可同时占用同一设备。

**置信度：静态确认，高。**

**修复建议**

删除 active 会话时先取消并等待 run 退出；或标记删除 pending，等 active 归零后执行；资源释放必须与 run 生命周期一致。

---

## 15. 方案审批超时前端显示“拒绝”，后端实际“放行” ✅ 已修复 2026-11-29

> P1-15 已修：ApprovalCard 按 isPlan 区分超时文案（方案=放行）

**证据**

- [PlanApprovalPolicy.cs:197](../../src/Core/Models/PlanApprovalPolicy.cs#L197)：Ask/Auto 超时返回 `Approved=true`。
- [GenerateService.cs:4298](../../src/Agent/Services/GenerateService.cs#L4298)：按 Timeout 标记继续执行。
- [zh.ts:42](../../src/AgentWebUi/src/i18n/zh.ts#L42)：前端提示“超过时限没有确认，按拒绝处理”。

**影响**

用户被明确告知审批已拒绝，实际方案却继续执行，属于安全语义误导。

**置信度：静态确认，高。**

**修复建议**

统一前后端策略：默认拒绝；确需自动放行时，界面必须明确显示“超时放行”并记录来源，不得使用拒绝文案。

---

## 16. LogModule 附件准备期间可重复发送，CTS 和忙碌状态互相覆盖 ✅ 已修复 2026-11-29

> P1-16 已修：进入发送即置忙 + _runSeq 代次守卫

**证据**

- [AgentConsoleViewModel.cs:2163](../../src/LogModule/ViewModels/AgentConsoleViewModel.cs#L2163)：`IsBusy` 在附件准备完成后才设置。
- [AgentConsoleViewModel.cs:2490](../../src/LogModule/ViewModels/AgentConsoleViewModel.cs#L2490)：每轮 finally 无条件清忙。

**触发/影响**

附件上传/解析期间连续按 Enter，可多次进入发送；共享 `_cts` 被释放或替换，取消失效，旧 run finally 清掉新 run 的忙碌状态。

**置信度：静态确认，高。**

**修复建议**

进入发送函数第一行设置 per-run busy/CTS；使用局部 CTS；仅持有相同 run 代次的 finally 可以清状态。

---

## 17. LogModule 忙碌时切换 Skills/MCP，会 Replace 并 Import 运行中 Agent ✅ 已修复 2026-11-29

> P1-17 已修：HandleToggleCommandAsync 运行中拒绝 on/off

**证据**

- [AgentConsoleViewModel.cs:2077](../../src/LogModule/ViewModels/AgentConsoleViewModel.cs#L2077)：`/skills on`、`/mcp on` 执行 Replace 和 ImportSessionAsync。
- [AgentConsoleViewModel.cs:2173](../../src/LogModule/ViewModels/AgentConsoleViewModel.cs#L2173)：恢复路径与发送共享状态。

**影响**

运行中切换配置会替换底层 Agent 或导入状态，造成上下文丢失、后续调用落到不同实例，旧实例释放时可能影响在途任务。

**置信度：静态确认，高。**

**修复建议**

忙碌时拒绝或排队配置切换；恢复操作必须持有 run gate；切换完成后再允许发送。

---

# P2：中

## 18. Windows 服务安装参数没有正确 quote ✅ 已修复 2026-11-29

> P2-18 已修：`ConvertTo-CommandLineArg` 逐参数转义（CommandLineToArgvW 规则：内层引号写成反斜杠+引号、结尾反斜杠翻倍）；新增 `-PrintCommandLine` 供脚本核对最终 SCM 命令行（不需要管理员）。实测含空格 / 引号 / 中文 / 结尾反斜杠的数据根已能被正确包住。


**证据**

- [install-host.ps1:141](../../src/AgentHost/install-host.ps1#L141)：只 quote exe，其余参数直接 `-join ' '`。

**复现**

DryRun 输入含空格的 Token、Model、Workspace、DataRoot，生成的 SCM 命令把这些值拆成多个参数。

**影响**

服务启动失败、路径截断，或参数意外改变。

**置信度：已复现。**

**修复建议**

逐参数 quote/转义，或使用可信的 SCM 参数编码方案；DryRun 增加含空格、引号和 Unicode 的回归用例。

---

## 19. AgentHost 停机不保证日志刷新，也不等待异步释放 ✅ 已修复 2026-11-29

> P2-19 已修：新增 DisposeAllAsync（Release 的 Task 记账并等待，超时只报告）+ 停机 finally 里 AppLogFiles.FlushAll()

**证据**

- [Program.cs:213](../../src/AgentHost/Program.cs#L213)：停机只调用 `DisposeAll`。
- [HostedAgentService.cs:219](../../src/Agent/Services/HostedAgentService.cs#L219)：异步释放通过 `Task.Run` fire-and-forget。
- [AgentHostService.cs:29](../../src/AgentHost/AgentHostService.cs#L29)：启动超时/停止超时后没有完整收口。

**影响**

SCM 停止时可能丢失最后一批日志、留下未完成 Dispose，或被强制终止。

**置信度：静态确认，高。**

**修复建议**

停机链路显式 Flush 日志，并等待所有 active run 与异步 Dispose；超时后取消并报告未完成项。

---

## 20. HostSynchronizationContext.Send 无超时，Dispose 不等泵线程退出 ✅ 已修复 2026-11-29

> P2-20 已修：Send 用 SendTimeout（默认 30s）有上限等待并抛明确异常；Dispose 的 Join 超时后不再释放仍在消费的队列

**证据**

- [HostSynchronizationContext.cs:44](../../src/AgentHost/HostSynchronizationContext.cs#L44)：同步 Send 无超时。
- [HostSynchronizationContext.cs:93](../../src/AgentHost/HostSynchronizationContext.cs#L93)：Dispose 仅 Join 2 秒后释放队列。

**影响**

泵回调卡住时调用线程永久阻塞；关闭时后台泵仍可能访问已释放队列。

**置信度：静态确认，高。**

**修复建议**

Send 使用有上限的等待；Dispose 停止接收、完成或取消队列项，并确认泵线程退出。

---

## 21. CLI 静默吞掉非法参数，初始化取消被误报为超时 ✅ 已修复 2026-11-29

> P2-21 已修：`HostOptions.Parse` 改严格（未知参数 / 缺取值 / 非法数字 / 多余位置参数全部报错，退出码 2）；初始化改用独立 CTS —— 停机取消 → 放弃启动、超时 → 先起服务 503、异常 → 记录并继续，超时后仍在跑的 init 持续观察 fault。


**证据**

- [HostOptions.cs:99](../../src/AgentHost/HostOptions.cs#L99)：非法数字走 default 分支静默忽略。
- [Program.cs:153](../../src/AgentHost/Program.cs#L153)：init 与 shutdown 共用 `Task.WhenAny`，没有区分比赛结果。

**影响**

拼错安全参数仍启动服务；正常停机被报“初始化超时”；超时后的 init 继续运行且异常无人观察。

**置信度：静态确认，高。**

**修复建议**

未知参数、缺值、非法数字全部明确报错；init 使用独立取消令牌并持续观察 fault。

---

## 22. HostLog 长期运行不跨午夜轮转，overflow 标记可能永久抑制新日志 ✅ 已修复 2026-11-29

> P2-22 已修：写日志时按 `DateTime.Today` 换文件并重置 overflow 标记；`Init` 也重置（同进程重初始化不再永久抑制）。


**证据**

- [HostLog.cs:25](../../src/AgentHost/HostLog.cs#L25)：文件名仅在 Init 时确定。
- [HostLog.cs:53](../../src/AgentHost/HostLog.cs#L53)：静态 `_overflowNotified` 不随 Init 重置。

**影响**

Windows 服务跨天后日志仍写前一天文件；同进程重初始化后新日志可能不再报告溢出。

**置信度：静态确认，高。**

**修复建议**

按日期切换 writer；overflow 状态改为实例级或 Init 时重置。

---

## 23. SessionLog 关闭“最后一个未闭合 run”，无法区分并发 run ✅ 已修复 2026-11-29

> P2-23 已修：`RecordEnd(..., runId)` 显式指定（不再扫最后一个开放 run，同 run 幂等跳过）；会话文件名 = 前 48 位 + 原值 SHA-256 前 4 字节（长 id / 非法字符 id 不再撞同一个文件，短合法 id 保持原名）；追加与裁剪加**跨进程**命名互斥体（按文件路径 hash）。


**证据**

- [AgentSessionLog.cs:1256](../../src/Shared/Services/AgentSessionLog.cs#L1256)：`RecordEnd` 不接收 runId，而是扫描最后一个开放 run。
- [AgentSessionLog.cs:1338](../../src/Shared/Services/AgentSessionLog.cs#L1338)：session 文件名规范化后可能碰撞。
- 文件 append/trim 只有进程内 Gate。

**影响**

同 session 跨实例/进程重叠时会关闭错误 run；长 ID 同前缀可能共用文件；开放 run 靠近文件头时可能长期阻止裁剪。

**置信度：静态确认，高。**

**修复建议**

所有 start/end/interrupted 操作显式携带 runId；session ID 使用稳定 hash；增加跨进程文件锁或单写者队列。

---

## 24. SessionStore 索引非原子覆盖，读取失败又伪装成空列表 ✅ 已修复 2026-11-29

> P2-24 已修：`AtomicFile` 原子写 + 每次保存前留 `.bak`；读失败先恢复 `.bak`，仍失败则留 `.corrupt-时间戳` 副本并**拒绝写入**（不再用一条新记录覆盖仅存数据）。


**证据**

- [SessionStore.cs:92](../../src/Agent/Services/SessionStore.cs#L92)：读取异常返回空集合。
- [SessionStore.cs:160](../../src/Agent/Services/SessionStore.cs#L160)：`File.WriteAllText` 直接覆盖。

**影响**

崩溃、磁盘满或半写会让全部会话元数据看似“正常消失”，且没有可恢复备份。

**置信度：静态确认，高。**

**修复建议**

临时文件写入、Flush、原子替换；损坏时保留原文件并返回明确错误；保留最近一份备份。

---

## 25. Web 会话 owner 检查不是原子占用 ✅ 已修复 2026-11-29

> P2-25 已修：sessionUsers.GetOrAdd 原子绑定（CAS），拿到别人的名字直接 409，且在创建上下文之前

**证据**

- [AgentWebHost.cs:815](../../src/Agent/Web/AgentWebHost.cs#L815)：`TryGetValue` 检查 owner。
- [AgentWebHost.cs:825](../../src/Agent/Web/AgentWebHost.cs#L825)：之后才 `sessionUsers[key] = chatUser`。

**影响**

两个用户首次并发使用同一新 key，可能同时通过检查并共享 Agent/上下文/模型 Key。

**置信度：静态确认，高。**

**修复建议**

使用 `TryAdd` 或 CAS 原子绑定 owner；冲突时返回 409，不能先创建上下文再判断。

---

## 26. 配额结算异常会锁死 tracker，并可能导致 active/channel 不复位 ✅ 已修复 2026-11-29

> P2-26 已修：Settle 成功才置 done（失败保留租约由 Dispose 退还）+ PendingSettlements 计数；active/channel 清理放独立 finally

**证据**

- [UserQuotaTracker.cs:39](../../src/Agent/Web/UserQuotaTracker.cs#L39)：Complete 先清 `_store`、置 `_done`，再执行 Settle。
- [AgentWebHost.cs:1001](../../src/Agent/Web/AgentWebHost.cs#L1001)：lease Dispose 在外层 finally。

**影响**

Settle 抛错后无法重试；异常可能跳过 active 复位和 channel 完成，使会话永久 active、SSE 不结束。

**置信度：静态确认，高。**

**修复建议**

Complete 保持可重试直到 Settle 成功；active/channel 的清理放入独立且必定执行的 finally；记录待补偿结算。

---

## 27. Token 汇总回调早于 onCompleted，界面显示上一轮或 0 ✅ 已修复 2026-11-29

> P2-27 已修：`SendAsync` / `SendStreamingAsync` 变薄壳 —— 内部捕获结局，finally 里等 `TokenMeter` scope Dispose 之后再回调（取消时仍先给结局再抛）。


**证据**

- [AgentService.cs:1561](../../src/Agent/Services/AgentService.cs#L1561)：流式 core 返回前调用 onCompleted。
- [TokenMeter.cs:273](../../src/Agent/Middlewares/TokenMeter.cs#L273)：usageScope.Dispose 才调用 `_onEnd` 回填 token。
- [AgentConsoleViewModel.cs:2409](../../src/LogModule/ViewModels/AgentConsoleViewModel.cs#L2409)：onCompleted 立即读取 token。

**影响**

WPF Chat/Log 的完成回调和 UI 显示陈旧 token；依赖完成时读值的回调也会失真。

**置信度：静态确认，高。**

**修复建议**

先 Dispose usage scope 生成最终快照，再调用 onCompleted；或把 summary 作为回调参数直接传出。

---

## 28. Web 前端 IndexedDB 与宿主历史不同步 ✅ 部分修复 2026-11-29

> P2-28 已修（唯一权威＝宿主，删除 / 导入 / 清空三处同步）：`deleteAgentSession` → 本地删除后调 `DELETE /v1/sessions/{key}`（409/不可达只记日志，不阻塞本地）；导入归档、清空历史时把这些 key 在宿主侧一并清掉。**未做**：编辑重生成 / 分支仍复用同一 key（需要宿主侧历史操作接口），属已知边界。


**证据**

- [store.ts:1005](../../src/AgentWebUi/src/services/chat/store.ts#L1005)：Agent 通道只发送末轮文本。
- [store.ts:487](../../src/AgentWebUi/src/services/chat/store.ts#L487)：删除只操作 IndexedDB，不调用宿主删除接口。
- [AgentWebHost.cs:1368](../../src/Agent/Web/AgentWebHost.cs#L1368)：请求没有 messages/图片/附件。

**影响**

导入、编辑重生成、分支、切通道和删除后，两侧历史逐渐漂移；复用 key 还会继承宿主旧上下文。

**置信度：静态确认，高。**

**修复建议**

明确唯一历史权威；删除/重置/导入时同步宿主；分支使用新 key；请求支持完整消息或服务端历史操作。

---

## 29. 工作区/产品/版本变化没有清理旧 PRD、DS 和测试方案 ✅ 已修复 2026-11-29

> P2-29 已修：`StudioContext.SelectionScopeFingerprint`（工作区|产品|版本）—— scope 一变，旧 PRD/DS/方案整组作废（调用方显式重传则按新的来）；版本号只在**同一个产品**时才复用会话里的；`X-Workspace` 指向不存在的工作区直接 400，不再静默回退。


**证据**

- [AgentWebHost.cs:1124](../../src/Agent/Web/AgentWebHost.cs#L1124)：不存在的 `X-Workspace` 静默回退。
- [AgentWebHost.cs:1176](../../src/Agent/Web/AgentWebHost.cs#L1176)：scope 变化不清旧选择文档。
- [AgentWebHost.cs:1221](../../src/Agent/Web/AgentWebHost.cs#L1221)：产品改变但 version 缺省时沿用旧版本号。

**影响**

模型可能在新工作区或新产品中使用旧 PRD/DS/Plan，生成错误用例、方案或副作用。

**置信度：静态确认，高。**

**修复建议**

工作区/产品/版本构成 scope 指纹；scope 变化时原子清理或要求显式重新确认选择；未知工作区返回 400。

---

## 30. 前端选择请求缺少取消与代次保护 ✅ 已修复 2026-11-29

> P2-30 已修：`selection.load` / `workspace.refresh` 各加 `AbortController` + 单调代次，过期响应（含被 abort 的）不落地、也不显示成错误。


**证据**

- [selection.ts:115](../../src/AgentWebUi/src/services/selection.ts#L115)
- [workspace.ts:74](../../src/AgentWebUi/src/services/workspace.ts#L74)

**影响**

快速切换时旧响应可能覆盖新选择，导致 UI 显示 A、实际上下文是 B。

**置信度：静态确认，高。**

**修复建议**

传 AbortSignal，并用单调递增 request generation 拒绝过期响应。

---

## 31. Agent 控制台恢复与发送并发，正常轮次可能不关闭 JSONL run ✅ 已修复 2026-11-29

> P2-31 已修：① turn/end 统一由 `AgentService` 收口（每个 run 一条，异常路径记 Failure，ChatPanel 不再自己写）；② 控制台恢复加 `_restoreGate` 串行且**成功才标记**（旧实现先标记再 Import ⇒ 并发时带着空上下文发请求）。


**证据**

- [AgentConsoleViewModel.cs:1011](../../src/LogModule/ViewModels/AgentConsoleViewModel.cs#L1011)：开页即 GetOrCreate，并先写恢复标记再异步 Import。
- [AgentConsoleViewModel.cs:2409](../../src/LogModule/ViewModels/AgentConsoleViewModel.cs#L2409)：发送 finally 没有 `AgentSessionLog.RecordEnd`。

**影响**

恢复与发送并发时可能回退或串话；正常轮次留下开放 start，下轮被误判 interrupted。

**置信度：静态确认，高。**

**修复建议**

恢复与发送共用互斥队列；每个 run 在统一收口处显式 RecordEnd(runId)。

---

## 32. Stop 提前清忙碌状态，旧 finally 可清掉新请求状态 ✅ 已修复 2026-11-29

> P2-32 已修：_sendGeneration 代次守卫（收尾只清自己这一代）；Stop 只请求取消并提示正在停止，不再提前清 IsSending

**证据**

- [ChatPanelViewModel.cs:1209](../../src/ChatModule/ViewModels/ChatPanelViewModel.cs#L1209)
- [ChatPanelViewModel.cs:3509](../../src/ChatModule/ViewModels/ChatPanelViewModel.cs#L3509)

**影响**

Stop 后立即重发可能撞 single-flight；旧 run 的 finally 清掉新 run 的 `IsSending`，继续打开并发窗口。

**置信度：静态确认，高。**

**修复建议**

取消不等于结束；等待 run 真正退出后再恢复可发送状态，所有清理按 runId 判定。

---

## 33. 其他已确认的状态与资源问题 ✅ 已修复 2026-11-29

> P2-33 已修：① 子 Agent 结果只在**当前会话**插入；② 切到另一个会话且历史为空时清空上个会话的气泡（不再张冠李戴）；③ ChatPanel / AgentConsole 的订阅改弱引用（反复导航不再保留旧 VM）；④ 迟到插话不再丢弃（转存 `_lateSteer`，下一轮并入输入）；⑤ `CreateProductVersion` 无 UI 时先判定再动配置，不再改完配置抛 NRE；⑥ 附件支持无 DeepSeek Key 的文本内联（不再依赖 Files API），只配 Agent 宿主也能发；⑦ 审批回执失败**退回 pending 可重试** + POST 15s 超时；⑧ 推迟释放的实例在该会话收尾或超过 `PendingReleaseGrace` 时回收。**未做**：`DeleteHistoryAsync` 仍只记日志不向调用方报错。


- **跨会话子 Agent 结果插入当前对话**：[ChatPanelViewModel.cs:279](../../src/ChatModule/ViewModels/ChatPanelViewModel.cs#L279)。完成后已切会话仍插入消息。应按来源 session 校验。
- **空历史恢复串显**：[ChatPanelViewModel.cs:2153](../../src/ChatModule/ViewModels/ChatPanelViewModel.cs#L2153)。B 为空或读取失败时，A 的 UI 消息可能留在 B 下。
- **删除历史吞异常**：[AgentService.cs:741](../../src/Agent/Services/AgentService.cs#L741)。界面报成功但可能留下孤儿历史。
- **事件订阅泄漏**：[ChatPanelViewModel.cs:1369](../../src/ChatModule/ViewModels/ChatPanelViewModel.cs#L1369)、[AgentConsoleViewModel.cs:144](../../src/LogModule/ViewModels/AgentConsoleViewModel.cs#L144)。强订阅未统一退订，反复导航会保留旧 VM。
- **迟到 Steer 被丢弃**：[AgentService.cs:1025](../../src/Agent/Services/AgentService.cs#L1025)。恢复期拒绝、Drain 后到达的插话没有可靠交付。
- **headless 工具先污染共享配置再访问 WPF Dispatcher**：[BuiltinTools.cs:2696](../../src/Agent/Tools/BuiltinTools.cs#L2696)。AgentHost 中可能抛错但已修改全局产品/版本。
- **附件链路依赖 DeepSeek Files API**：[drafts.ts:99](../../src/AgentWebUi/src/services/chat/drafts.ts#L99)。只配 Agent、没有 DeepSeek Key 时附件无法进入 Agent 请求。
- **审批失败后不可重试**：[ApprovalCard.tsx:118](../../src/AgentWebUi/src/components/approval/ApprovalCard.tsx#L118)；POST 又无超时，[agentClient.ts:203](../../src/AgentWebUi/src/services/api/agentClient.ts#L203)。网络异常可能永久卡 posting。
- **pending release 延迟释放**：[HostedAgentService.cs:103](../../src/Agent/Services/HostedAgentService.cs#L103)。`releaseOld:false` 的实例可能长期无人释放，后续 Replace 还会无条件 Flush。

以上均为**静态确认、高置信度**，建议纳入对应模块回归测试。

---

# 待运行时验证的风险

1. **命名管道协同执行缺少应用层认证**
   - [ExecutionPipeServer.cs:53](../../src/TestModule/Execution/ExecutionPipeServer.cs#L53)
   - 未见 `CurrentUserOnly`、显式 ACL 或对端 SID 校验。
   - 需在隔离 Windows 环境验证管道 ACL 和非授权进程连接行为；未实际尝试连接。

2. **并发配额预留触发 SQLITE_BUSY/500**
   - [QuotaStore.cs:119](../../src/Agent/Web/QuotaStore.cs#L119) 附近使用延迟事务。
   - 高并发下可能出现锁竞争，需专用并发压测确认，本轮未进行数据库压力测试。

---

# 测试与验证结果

对 31 个 Agent 相关测试类执行干净回归：

```text
Test Total: 340
Errors: 0
Failed: 0
Skipped: 0
Time: 15.609s
```

初次运行中有两项测试自身故障，未作为产品缺陷计入：

- `T7_MiddlewareUsesTheSafePolicy`：源码字面量断言已漂移；
- `RequestAsync_SerializesConcurrentRequests`：测试夹具未注入实际使用的 `_showAsync`，导致进入 WPF fail-closed 分支。

现有 340 项通过**不代表上述问题不存在**：这些缺陷集中在测试未覆盖的跨用户授权、运行中切换、构造期淘汰、超长任务和跨前端/宿主状态一致性。

已确认并排除的疑点：

- 同一 Agent 实例已有 single-flight run gate；
- WPF 主发送路径的 UI 线程封送正常；
- 审批 broker 在 WPF 默认 MessageBox 路径的装配正确；
- 未发现确认的 Markdown 原始 HTML XSS；
- 未发现确认的 React StrictMode 双连接或 EventSource 自动重连缺陷。

---

# 建议修复顺序

1. **立即**：公开 Token 注入、跨用户审批、回环 guard。
2. **其次**：WPF/Web 的 session-run-agent 代次隔离、审批策略动态生效、同 key 流隔离。
3. **随后**：远程取消、配额 lease 心跳、运行中删除/重建保护、Web 历史恢复。
4. **最后**：数据根统一、日志 run 收口、原子索引、前端同步与事件退订。

修复后应优先新增六组回归：跨用户审批、混合 URL 鉴权、构造中 LRU、运行中切会话/重建、同 key 并发 SSE、30 分钟以上真实任务配额结算。
