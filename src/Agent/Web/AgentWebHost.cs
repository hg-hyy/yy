using Core.Helpers;
using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using A2A;
using A2A.AspNetCore;
// ★ AG-UI 官方类型：**用别名**而不是整包 using —— AGUI.Abstractions 里有个
//   AgentCapabilities，和 A2A 的同名类型撞（CS0104）。只引要用的几个，碰撞面最小。
using RunAgentInput = AGUI.Abstractions.RunAgentInput;
using AGUIContent = AGUI.Abstractions.AGUIContent;
using AGUIUserMessage = AGUI.Abstractions.AGUIUserMessage;
using AGUIAssistantMessage = AGUI.Abstractions.AGUIAssistantMessage;
using AGUIToolMessage = AGUI.Abstractions.AGUIToolMessage;
using AGUITextInputContent = AGUI.Abstractions.AGUITextInputContent;
using Core.Enums;
using Core.Interfaces;
using Core.Models;
using Core.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using System.Net;

namespace Agent.Web;

/// <summary>
/// Agent 的 HTTP/SSE 宿主（2026-11-21）。
///
/// <para><b>为什么不用 MAF 的 DevUI / Hosting.OpenAI</b>：产品当前锁的是
/// <c>Microsoft.Agents.AI.Workflows 1.15.0</c>，而 DevUI 1.28 会把它顶到 1.28 —— 版本一跳，
/// 工作流与工具协议都可能变。这里只用 Kestrel + <see cref="IAgentService"/>，
/// 对外给一个**最小、稳定**的契约，先把「同一份 Agent 给多个前端用」跑通。</para>
///
/// <para><b>安全口径</b>（Web 是远程入口，比桌面严格）：</para>
/// <list type="bullet">
/// <item>会话按 <c>key</c> 隔离，一个 key 一个 Agent 实例（不共享历史/插话队列）；</item>
/// <item><c>excludeApprovalRequiredTools: true</c> —— **需要审批的工具（写文件/跑用例/部署）不进 Web**，
///   否则 Web 用户一点，弹窗会弹到桌面那台机器上，归属完全错乱；</item>
/// <item>非 loopback 监听必须配 token，否则拒绝启动。</item>
/// </list>
///
/// <para><b>端点清单（2026-12-04，按域分组；30 个端点全在 <see cref="Start"/> 里）</b></para>
/// <list type="table">
/// <item><term>基础</term><description><c>/healthz</c> <c>/meta</c> <c>/v1/meta</c> <c>/v1/catalog</c>
///   <c>/v1/cases[/{id}]</c> <c>/v1/selection</c> <c>/v1/workspaces</c> <c>/v1/agent-config[/model|/workspace]</c></description></item>
/// <item><term>会话</term><description><c>/v1/sessions[/{key}|/{key}/events]</c> <c>/v1/runs[/resumable]</c>
///   <c>/v1/approvals[/{id}]</c> <c>/v1/contexts</c> <c>/v1/resources</c></description></item>
/// <item><term>运维</term><description><c>/v1/usage</c> <c>/v1/diagnostics</c> <c>/metrics</c>
///   <c>/v1/alerts</c> <c>/v1/logs</c></description></item>
/// <item><term>对话</term><description><c>/v1/chat</c> <c>/v1/ag-ui</c>（共用 <c>ChatCore</c>，1028 行）</description></item>
/// <item><term>A2A</term><description><c>MapA2A</c> <c>/v1/a2a/tasks/{taskId}/events</c> <c>MapWellKnownAgentCard</c></description></item>
/// </list>
///
/// <para><b>为什么不拆成 partial 文件</b>：<c>Start</c> 里的 30 个端点与 5 个局部函数
/// （<c>ChatCore</c> / <c>BrokerOf</c> / <c>ContextOf</c> / <c>StartLeaseHeartbeat</c> /
/// <c>ConsumePendingFrontendTool</c>）构成一个**闭包** —— 抽任何一个都要连带抽一片。
/// 实测把 <c>ChatCore</c>（1028 行）搬到 partial 文件后立刻暴露出 8 个闭包依赖，
/// 其中 5 个是局部函数；拆错的后果是"端点 404"或"审批落到别人的会话"，都不报错。
/// 所以这里只做**可发现性**：清单 + <c>#region</c> 分组 + <c>WebEndpointInventoryTests</c>
/// 钉住端点集合（防"改的时候丢了一个"）。真要物理拆分，等有 IDE 重构工具时做。</para>
///
/// </summary>
public sealed class AgentWebHost : IAsyncDisposable
{
    private readonly WebApplication _app;

    /// <summary>每个会话一个审批出口（审批必须回到发起对话的那个人）。</summary>
    private readonly ConcurrentDictionary<string, WebApprovalBroker> _brokers;
    private readonly ConcurrentDictionary<string, SessionRun> _runs;

    /// <summary>每个会话一个上下文（选中项/工具集/运行标志），2026-11-21。</summary>
    private readonly ConcurrentDictionary<string, SessionContext> _contexts;

    public string Url { get; }

    private AgentWebHost(WebApplication app, string url,
        ConcurrentDictionary<string, WebApprovalBroker> brokers,
        ConcurrentDictionary<string, SessionContext> contexts,
        ConcurrentDictionary<string, SessionRun> runs)
    {
        _app = app;
        Url = url;
        _brokers = brokers;
        _contexts = contexts;
        _runs = runs;
    }

    /// <summary>一个 Web 会话的上下文（不是桌面那份单例）。</summary>
    internal sealed record SessionContext(int Seq, StudioContext Context);

    public static AgentWebHost Start(IHostedAgentService hosted, IAgentFactory factory, string url, string? token,
        Action<string>? log = null, IStorageService? storage = null, bool toolsetProbe = false,
        ILogService? logService = null, HostIdentity? identity = null, UserQuotaTracker? quotaTracker = null,
        AlertEngine? alerts = null, string? grpcUrl = null,
        Prism.Events.IEventAggregator? eventAggregator = null)
    {
        // ★ 2026-11-29(P0)：严格判定"整个监听地址是否全为回环"——旧字串 Contains 会被
        //   "0.0.0.0;127.0.0.1" 混合监听 / localhost.evil.com 骗过而跳过强制鉴权。
        var isLoopback = Core.Helpers.LoopbackUrls.AreAllLoopback(url);
        identity ??= HostIdentity.Empty();
        quotaTracker ??= new UserQuotaTracker(identity);
        alerts ??= new AlertEngine();   // 没配规则文件：完全不评估，老部署零行为变化

        // 对外监听的硬门槛：要么老式共享 token，要么配了个人身份表（里面有各人 token）
        if (!isLoopback && string.IsNullOrWhiteSpace(token) && !identity.HasUsers)
            throw new InvalidOperationException("监听非本机地址时必须配置 WebUiToken 或 --identity 个人身份表（否则同网段任何人都能驱动 Agent）。");

        var builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();

        // gRPC 服务的工厂要等下面 brokers/logApproval 声明后才拿得到（它们在同一方法体后面），
        // 而 DI 注册必须发生在 Build 之前 —— 用一层前向间接：请求到达时这个委托早已赋值。
        Func<string, IAgentService>? a2aAgentFactory = null;

        // ★ 2026-12-01：gRPC 绑定单独占一个端口。
        //   明文 HTTP/2（h2c）在 Kestrel 上要求端点**只允许 HTTP/2**，而浏览器页面必须走
        //   HTTP/1.1 —— 同一个端口没法同时伺候两者（除非上 TLS+ALPN）。所以这里一旦配了
        //   --grpc-url，就把两个端点都显式 Listen：主端口 Http1，gRPC 端口 Http2。
        var grpcEnabled = !string.IsNullOrWhiteSpace(grpcUrl);
        if (grpcEnabled)
        {
            // ★ 2026-12-01：gRPC 必须自己校验令牌 —— HTTP 那套中间件管不到 gRPC 请求处理路径。
            builder.Services.AddGrpc(o => o.Interceptors.Add<A2AGrpcAuthInterceptor>());
            builder.Services.AddSingleton(new A2AGrpcAuthInterceptor(identity, token));
            // 官方 gRPC 绑定：把 A2A gRPC 服务挂到同一个 IA2ARequestHandler 上（与 JSON-RPC 共用实现）
            builder.Services.AddA2AGrpc();
            builder.WebHost.ConfigureKestrel(k =>
            {
                foreach (var spec in HttpEndpoints(url, HttpProtocols.Http1)
                             .Concat(HttpEndpoints(grpcUrl!, HttpProtocols.Http2)))
                {
                    var endpoint = spec;
                    k.Listen(endpoint.Address, endpoint.Port, o => o.Protocols = endpoint.Protocols);
                }
            });
        }
        else
        {
            builder.WebHost.UseUrls(url);
        }

        // ── A2A 服务端：官方 A2AServer 管线（2026-12-01 重构）──────────────
        // 我们只提供"把一个 TestStudio Agent 跑成一条任务"的 IAgentHandler；
        // 任务表、事件缓冲（resubscribe）、pushNotificationConfig、方法名兼容全部由 SDK 负责。
        var a2aCard = BuildA2ACard(url, grpcUrl);
        // ★ AddA2AAgent<T> 是**按构造函数激活** T 的（不是用我们注册的工厂），所以它的依赖必须也在容器里：
        //   IHostedAgentService 与 Func<string, IAgentService>（后者容器不会自己解，显式给工厂）。
        //   第一次没注册这两个，启动即 "Unable to resolve service for type 'IHostedAgentService'"。
        builder.Services.AddSingleton(hosted);
        builder.Services.AddSingleton<Func<string, IAgentService>>(_ => key => a2aAgentFactory!(key));
        // 推送地址校验：官方默认只允许 https（SSRF 防护）。本机回环的 http 是常见调试场景
        // （本地接收器、内网回调），用官方自带的 AllowLoopback 开关放开这一种，其余仍按默认。
        builder.Services.AddSingleton<IPushNotificationUrlValidator>(
            _ => new DefaultPushNotificationUrlValidator(new PushNotificationUrlOptions { AllowLoopback = true }));

        builder.Services.AddA2AAgent<TestStudioA2AHandler>(a2aCard);

        // ★ 任务持久化：覆盖官方默认的 InMemoryTaskStore。宿主重启后 taskId 仍查得到
        //   （长任务跑一轮用例十几分钟，重启即丢任务对编排方是灾难）。
        //   必须 RemoveAll 再 Add：官方注册若用 AddSingleton，后注册的才是 GetRequiredService 拿到的那个。
        builder.Services.RemoveAll<ITaskStore>();
        // 同一个实例注册两次：SDK 按 ITaskStore 拿，handler 按具体类型拿（它要用锁与事件表）。
        var a2aStore = new Agent.Services.SqliteA2ATaskStore(
            Agent.Services.SqliteA2ATaskStore.DefaultPath, log);
        builder.Services.AddSingleton(a2aStore);
        builder.Services.AddSingleton<ITaskStore>(a2aStore);
        // ★★★ 2026-11-29(P0)：**不再配置 AllowAnyOrigin 的 CORS**。
        //   旧配置 `AllowAnyOrigin().AllowAnyHeader().AllowAnyMethod()` 等于取消浏览器同源
        //   保护：任意恶意网页都能跨源读取页面/触发 /v1/*。本宿主的前端是**同源托管**
        //   （index.html 与 /v1/* 同一 origin），同源请求根本不需要 CORS 头——浏览器直接放行。
        //   因此这里只做同源放行：移除通配策略，跨源请求由浏览器按同源策略拦截。
        //   （确实需要跨源共享的部署应显式 WithOrigins(<具体源>) 并自行评估风险，默认不做。）

        var app = builder.Build();
        // ★ 2026-11-29(P0)：不再 app.UseCors()——未配置 CORS 策略时同源请求正常工作，
        //   跨源一律被浏览器拦下（这正是我们要的）。旧 AllowAnyOrigin 已移除。

        // ★ 2026-11-22：被淘汰的会话要顺手清掉用量计数，否则 /v1/usage 会一直列着
        //   已经不存在的会话（看起来像"它还活着"）。
        // 会话 → 用户：/metrics 与 /v1/usage 要按人聚合，不能只给一串 web-xxx 内部 id。
        var sessionUsers = new ConcurrentDictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        // 会话 → 审批出口。按 key 惰性创建，与 Agent 实例同粒度（不同会话不串审批）。
        var brokers = new ConcurrentDictionary<string, WebApprovalBroker>(StringComparer.OrdinalIgnoreCase);
        var contexts = new ConcurrentDictionary<string, SessionContext>(StringComparer.OrdinalIgnoreCase);
        // 会话 → 可挂起的 run（2026-12-01 AG-UI interrupt/resume）：channel 跨 HTTP 连接存活，
        // 审批中断时连接结束、run 继续在后台等，resume 时重新挂上同一条 channel。
        var runs = new ConcurrentDictionary<string, SessionRun>(StringComparer.OrdinalIgnoreCase);
        // 会话 → 上一轮发给客户端、**还没被消费**的前端工具调用 id（2026-12-01）。
        // 作用是把"客户端回传的 role:tool 结果"和"这一轮真正新增的"对上 —— AG-UI 客户端
        // 通常整段重发历史，不认 id 就会把上上轮的结果反复注入（烧 token + 误导模型）。
        var pendingFrontendTools = new ConcurrentDictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);

        // 会话 → **已经注入过**的前端工具结果 callId（2026-12-01）。
        // 客户端整段重发历史时，同一条 tool 结果会一轮又一轮地出现在 messages 里；
        // 只靠 pending 匹配兜不住"服务端重启 / 客户端自造 id"的回退路径，这里再做一道幂等。
        var injectedFrontendResults = new ConcurrentDictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);

        // 会话 → 最近一次发给客户端的 AG-UI 共享状态（2026-12-01）。
        // 用途只有一个：用户运行中改选择时算出 RFC 6902 增量，而不是每次都整份重发。
        var lastStates = new ConcurrentDictionary<string, Dictionary<string, object?>>(StringComparer.OrdinalIgnoreCase);

        /// <summary>
        /// 会话离开登记表（显式删除 / LRU 淘汰）时要清掉的**全部**进程级状态。
        ///
        /// <para>★ 2026-12-05：淘汰路径原来只清 usage 与 sessionUsers，其余五张表全部残留。
        /// 残留 Broker 的 sink 指向已 Complete 的 channel ⇒ 新会话的审批既推不出去、也不会
        /// 立刻拿到 NoChannel（sink 非 null），只能一直等到超时按拒绝 —— 与删除路径注释里
        /// 描述的坑完全一样。现在两条路径共用这一份清单，避免再漂移。</para>
        /// </summary>
        void ForgetSession(string key)
        {
            SessionUsageTracker.Forget(key);
            sessionUsers.TryRemove(key, out _);
            lastStates.TryRemove(key, out _);
            pendingFrontendTools.TryRemove(key, out _);
            injectedFrontendResults.TryRemove(key, out _);
            // 淘汰时 Active=false，runs 里通常没有它；保险起见一并摘掉，
            // 避免复用的 key 命中一条已 Complete 的死 channel。
            runs.TryRemove(key, out _);
            contexts.TryRemove(key, out _);

            if (brokers.TryRemove(key, out var deadBroker))
            {
                try
                {
                    deadBroker.AttachSink(null);
                    deadBroker.AttachNoticeSink(null);
                    deadBroker.CancelAll();
                }
                catch { /* 清理失败不该让删除/淘汰失败 */ }
            }
        }

        if (hosted is Agent.Services.HostedAgentService hostedConcrete)
            hostedConcrete.OnEvicted = ForgetSession;

        /// <summary>登记一条工具结果为"已注入"；返回 false ＝ 之前就注入过（跳过）。</summary>
        bool MarkFrontendResultInjected(string key, string callId)
        {
            var set = injectedFrontendResults.GetOrAdd(key, _ => new HashSet<string>(StringComparer.Ordinal));
            lock (set)
            {
                if (!set.Add(callId)) return false;
                if (set.Count > 256) set.Clear();   // 只做去重窗口，不做历史账本
                return true;
            }
        }

        /// <summary>登记本轮发给客户端的前端工具调用 id（供下一轮匹配结果）。</summary>
        void RecordPendingFrontendTools(string key, IEnumerable<string> ids)
        {
            var set = pendingFrontendTools.GetOrAdd(key, _ => new HashSet<string>(StringComparer.Ordinal));
            lock (set) { foreach (var id in ids) set.Add(id); }
        }

        /// <summary>匹配并消费一条前端工具 id：命中才说明这条结果是"我们请它执行的"。</summary>
        bool ConsumePendingFrontendTool(string key, string id)
        {
            if (!pendingFrontendTools.TryGetValue(key, out var set)) return false;
            lock (set) return set.Remove(id);
        }

        var contextSeq = 0;

        SessionContext ContextOf(string key) => contexts.GetOrAdd(key, _ => new SessionContext(
            Interlocked.Increment(ref contextSeq), new StudioContext()));

        // 日志先走参数（App 会接到产品日志面板），实例创建后再补上实例自己的出口
        Action<ToolApprovalOutcome, WebApprovalRequest?, string> logApproval = (outcome, request, message) =>
        {
            var line = $"[审批/{outcome}] {message}{(request is null ? "" : $"（工具 {request.ToolName}）")}";
            try { log?.Invoke(line); } catch { }
            Console.WriteLine(line);
        };

        WebApprovalBroker BrokerOf(string key)
            => brokers.GetOrAdd(key, k => new WebApprovalBroker(k, logApproval));

        // ★ 2026-11-29(P1-10)：长任务续租心跳。每 10 分钟 Touch 一次租约，避免一轮跑超过
        //   30 分钟时被 SweepStale 当死租约回收（否则结束 Settle 落空、配额被绕过）。
        //   返回的可释放对象负责停表；任务结束（using 作用域退出）即停止。
        static IDisposable StartLeaseHeartbeat(QuotaLease lease)
            => new Timer(_ => { try { lease.Touch(); } catch { } },
                null, TimeSpan.FromMinutes(10), TimeSpan.FromMinutes(10));

        {
            app.Use(async (ctx, next) =>
            {
                // 只保护 /v1/* 与 /metrics：前端静态资源（index.html / js / css）是浏览器直接取的，
                // 带不了 Authorization 头。把静态页也拦掉的表现是"打开一片 401 白页"。
                // 这不是安全边界（页面/配置里就有令牌），内网信任模型，别对外网暴露端口。
                var path = ctx.Request.Path.Value ?? "";
                var guarded = ctx.Request.Path.StartsWithSegments("/v1")
                              || ctx.Request.Path.StartsWithSegments(A2AEndpoints.RpcPath)
                              || path.Equals("/metrics", StringComparison.OrdinalIgnoreCase);
                if (!guarded) { await next(); return; }

                string user;
                if (identity.HasUsers || !string.IsNullOrWhiteSpace(token))
                {
                    var auth = ctx.Request.Headers.Authorization.ToString();
                    var provided = auth.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)
                        ? auth[7..].Trim()
                        : ctx.Request.Headers["X-Api-Key"].ToString().Trim();

                    if (!identity.HasUsers)
                    {
                        // 老模式：一个共享 token（或无令牌的本机调试），所有人记成 shared
                        if (!string.Equals(provided, token, StringComparison.Ordinal))
                        {
                            ctx.Response.StatusCode = StatusCodes.Status401Unauthorized;
                            await ctx.Response.WriteAsJsonAsync(new { error = "401：需要 Authorization: Bearer <WebUiToken>" });
                            return;
                        }
                        user = HostIdentity.SharedUser;
                    }
                    else if (!identity.TryResolve(provided, out user))
                    {
                        // ★ 个人令牌无效要说"个人"，别让同事以为是服务挂了或网络断了
                        ctx.Response.StatusCode = StatusCodes.Status401Unauthorized;
                        await ctx.Response.WriteAsJsonAsync(new
                        {
                            error = "401：个人令牌无效或缺失，请在「设置 → Agent 宿主」里填自己的令牌",
                        });
                        return;
                    }
                }
                else
                {
                    user = HostIdentity.SharedUser;   // 无 token 的本机调试，行为不变
                }

                ctx.Items["agent.user"] = user;
                using var userScope = ScopedUser.Use(user);
                // ★ 2026-11-26：个人模型凭据随请求作用域传到 AgentFactory.CreateClientFor。
                //   只在建 Agent 时读，桌面/无身份的部署读回 null，行为不变。
                using var credentialScope = ScopedModelCredential.Use(identity.CredentialFor(user));
                await next();
            });
        }

        // ── 前端静态页（2026-11-21 团队共用）──────────────────────────
        // 单端口同源：同事只记一个地址（http://<本机IP>:5290），不用再管 8090 与 CORS；
        // 前端在 5290 上打开时会把宿主地址推导成同源（见 settings.ts derivedAgentOrigin）。
        // 目录不存在就直接跳过 —— 只跑 API 的部署（无前端产物）照旧可用。
        var webRoot = Path.Combine(AppContext.BaseDirectory, "TestStudio", "web");
        var indexFile = Path.Combine(webRoot, "index.html");
        if (Directory.Exists(webRoot) && File.Exists(indexFile))
        {
            // ★ token 在**运行时**注入 index.html，而不是构建期打进 bundle：
            //   换令牌不该重编前端（一次生产构建 30s+，还得记得带 env）；而且页面里的
            //   令牌和宿主命令行是同一个变量，不会出现"页面拿旧令牌一直被 401"。
            //
            // ★ 2026-11-22：必须同时注入 **origin**，而且按**这次请求**的 Host 生成。
            //   之前只注入了 token，于是前端要靠 `location` 推导；某次改动后推导落空 ⇒
            //   agentOrigin 为空 ⇒ 前端认为"没接宿主"，退回 DeepSeek 直连通道 ⇒
            //   点发送弹「输入 API Key 开始使用」—— 团队共用形态下完全误导。
            //   按请求 Host 生成还顺带支持反向代理/端口映射（外面是 80、里面是 5290 也对）。
            app.Use(async (ctx, next) =>
            {
                var path = ctx.Request.Path.Value ?? "/";
                var isPage = path == "/" || path.Equals("/index.html", StringComparison.OrdinalIgnoreCase);
                if (!isPage) { await next(); return; }

                // ★ 2026-11-26：启用个人身份表时**不注入共享令牌** —— 否则所有人拿到同一个
                // 身份，配额和"谁在烧钱"全部失真。前端设置面板里每人填自己的 token。
                // ★★★ 2026-11-29(P0)：**共享令牌也只在请求来自回环时才注入**。
                //   旧实现在共享 token 模式把 token 写进所有人拿到的 HTML，同网段访客/恶意网页
                //   直接读 window.__AGENT_RUNTIME__.token 即可驱动 Agent。现在只有本机
                //   （回环来源）调试时才下发，保持"双击就能用"；外部监听时前端拿不到 token，
                //   由用户在设置面板手动填（仅存会话/内存），配合强制鉴权形成闭环。
                bool fromLoopback = Core.Helpers.LoopbackUrls.IsLoopbackHost(
                    ctx.Connection.RemoteIpAddress?.ToString());

                // ★★★ 2026-11-30(P0 补刀)：**只看请求来源还不够**。反向代理/端口映射部署里，
                //   所有请求的 RemoteIpAddress 都是 127.0.0.1（nginx 在同一个进程里转发），
                //   于是"来自回环"成立 ⇒ 共享令牌被写进**任何人**打开的那个页面。
                //   判定必须同时满足"监听的地址全是回环"：两者都成立才算本机调试。
                //   （反代部署的用户在设置面板里填一次自己的令牌即可，见 requiresToken。）
                var localOnly = isLoopback && fromLoopback;

                var runtime = "<script>window.__AGENT_RUNTIME__="
                              + JsonSerializer.Serialize(new
                              {
                                  origin = $"{ctx.Request.Scheme}://{ctx.Request.Host}",
                                  token = (identity.HasUsers || !localOnly) ? "" : token ?? "",
                                  identity = identity.HasUsers,
                                  // 前端据此提示"请填写令牌"，而不是静默 401
                                  requiresToken = !identity.HasUsers && !localOnly && !string.IsNullOrWhiteSpace(token),
                              })
                              + ";</script>";

                var html = await File.ReadAllTextAsync(indexFile);
                var head = html.LastIndexOf("</head>", StringComparison.OrdinalIgnoreCase);
                html = head >= 0 ? html.Insert(head, runtime) : runtime + html;

                // 注入内容随后台令牌变化 ⇒ 页面不能缓存（静态 js/css 带哈希，随便缓存）
                ctx.Response.Headers.CacheControl = "no-store";
                ctx.Response.ContentType = "text/html; charset=utf-8";
                await ctx.Response.WriteAsync(html);
            });

            var files = new Microsoft.Extensions.FileProviders.PhysicalFileProvider(webRoot);
            app.UseStaticFiles(new StaticFileOptions { FileProvider = files });
            log?.Invoke($"前端页面: {webRoot}（同源，访问根路径即可）");
        }

        // ── 会话级工作区（2026-11-21）────────────────────────────────
        // 产物落点由**请求自己选的工作区**决定（头 X-Workspace），不是进程级全局状态：
        // 团队共用一个宿主时，A 切到"高桥"不能让 B 的方案跑到"高桥"里。
        // 没带这个头 ⇒ 回落 config 里的 CurrentWorkspaceName，单机行为完全不变。
        app.Use(async (ctx, next) =>
        {
            var ws = WorkspaceHeader(ctx);
            if (string.IsNullOrWhiteSpace(ws)) { await next(); return; }
            using var workspaceScope = ScopedWorkspace.Use(ws);
            await next();
        });

        // ★ 2026-11-30：探活接口**不鉴权**（监控/前端都靠它判断"通不通"），所以只能放
        //   "能不能用"，不能放"有谁在用"。旧实现无条件返回会话 key 列表 —— 对外监听时
        //   等于把所有人的会话 id 挂在一个匿名端点上（配合已删除的归属校验，就是删除/审批
        //   的入口清单）。现在只有本机请求才拿得到 key 列表，远端只给个数。
        #region 基础元数据 / 用例 / 选择 / 工作区 / 配置
        app.MapGet("/healthz", (HttpContext ctx) =>
        {
            var fromLoopback = Core.Helpers.LoopbackUrls.IsLoopbackHost(
                ctx.Connection.RemoteIpAddress?.ToString());
            var keys = hosted.Keys;

            return Results.Ok(new
            {
                ok = true,
                sessions = fromLoopback ? keys : null,
                sessionCount = keys.Count,
            });
        });

        // ── 能力协商（2026-11-29）──────────────────────────────────────
        // ★★★ 为什么需要：前端只能"猜"宿主支持什么 —— 猜错的表现是静默的：
        //   面板点开会空、审批卡片永远等不到、工具执行期间页面像卡死。
        //   有了 /meta，客户端先问再渲染；不支持的入口干脆不出现，而不是点开才发现是空的。
        //
        // ★ 刻意**不鉴权**（中间件只保护 /v1/* 与 /metrics）：客户端必须先知道
        //   "要不要带 token" 才能发第一个受保护请求；否则未配令牌的部署会被 401 卡死。
        //   因此这里**只放能力与限额**，绝不放令牌、模型 Key、工作区内容、路径。
        object BuildMeta() => new
        {
            name = "TestStudio.AgentHost",
            protocol = "sse-v1",
            protocolVersion = 1,
            serverVersion = typeof(AgentWebHost).Assembly.GetName().Version?.ToString(),
            serverTime = DateTimeOffset.Now,
            auth = new
            {
                mode = identity.HasUsers ? "identity"
                       : string.IsNullOrWhiteSpace(token) ? "none" : "shared",
                // 前端据此决定是否注入 Authorization；未配令牌的纯本机部署不用填
                requiresToken = identity.HasUsers || !string.IsNullOrWhiteSpace(token),
                loopbackOnly = isLoopback,
            },
            capabilities = new
            {
                chat = true,
                stream = true,
                approvals = true,
                approvalResolved = true,
                // ★ 2026-11-29：工具轨迹走独立 `event: tool`（不再塞进正文流）
                toolEvents = true,
                agUi = true,
                selection = storage is not null,
                catalog = storage is not null,
                workspaces = true,
                sessions = true,
                runs = true,
                usage = true,
                metrics = true,
                resources = true,
                alerts = alerts.Enabled,
                // 诊断包只走离线 CLI（`--diagnostics`）：端点意味着任何能访问 /v1 的人都能导日志
                diagnostics = false,
                // ★ 端点不支持"跨请求复用工具定义"，因此这里如实声明 false（见 backlog ⑨）。
                //   ★ 2026-12-07（G7）更正：false 的理由是"不能跨请求复用"，**不是**"每轮发全量"——
                //   两段式路由让每轮只发 22~39 个（全量 176），两者是不同的东西，别混成一条。
                toolSchemaDelta = false,
                images = false,
                attachments = "text-inline",
            },
            limits = new
            {
                maxSessions = (hosted as Agent.Services.HostedAgentService)?.MaxSessions ?? 0,
                approvalTimeoutSeconds = Core.Models.ToolApprovalPolicy.TimeoutSeconds,
            },
            features = new { toolsetProbe },
            endpoints = new[]
            {
                "/v1/chat", "/v1/ag-ui", "/v1/approvals", "/v1/selection", "/v1/catalog",
                "/v1/workspaces", "/v1/sessions", "/v1/runs", "/v1/usage", "/v1/contexts",
                "/v1/agent-config", "/v1/agent-config/model", "/v1/agent-config/workspace",
            },
            notes = new
            {
                // ★★★ 2026-12-07（G7）：原文写"每轮仍发全量 schema" —— **这是错的**。
                //   两段式路由（ToolRoutingState）早就在聊天链生效：每轮只发"常驻核心 + 本轮意图组"，
                //   其余工具靠 FindTools 找名字、RequestTools 加载。实测 176 个工具里每轮只发 22~39 个。
                //   声明成"全量"会让客户端/运维按 176 份 schema 估成本，直接高估 4~8 倍。
                toolSchemaDelta = "端点无状态，不支持跨请求复用工具定义（每轮必须带 tools）。"
                                + "但两段式路由已启用：每轮只发常驻核心 + 本轮意图命中的组，"
                                + "其余工具经 FindTools / RequestTools 按需加载。",
                diagnostics = "用 TestStudio.AgentHost.exe --diagnostics [zip] 离线生成脱敏诊断包。",
            },
        };

        app.MapGet("/meta", () => Results.Ok(BuildMeta()));
        // 带版本前缀的别名：被鉴权中间件保护，给"已经拿到令牌、想按统一前缀访问"的客户端
        app.MapGet("/v1/meta", () => Results.Ok(BuildMeta()));

        // ── 目录与选择（2026-11-22）──────────────────────────────────
        // 目的：Web 端能做完"生成测试方案"的前置动作（选工作区 → 产品/版本 → PRD/DS）。
        // 之前 Selection 恒空，GenerateTestPlan 第一句就返回"请先选择需求文档"。
        app.MapGet("/v1/catalog", (HttpContext ctx) =>
        {
            if (storage is null)
                return Results.Ok(new { workspace = (string?)null, products = Array.Empty<object>() });

            var ws = ctx.Request.Query["workspace"].ToString();
            if (string.IsNullOrWhiteSpace(ws)) ws = ScopedWorkspace.Current ?? storage.ConfigModel.CurrentWorkspaceName;

            if (string.IsNullOrWhiteSpace(ws) || !storage.ConfigModel.Workspaces.TryGetValue(ws, out var workspace))
                return Results.NotFound(new { error = $"工作区 [{ws}] 不存在" });

            var products = new List<object>();

            // 目录查询必须逐个版本切作用域：GetPRDocuments/GetDSDocuments/GetTestPlans 都按
            // "当前工作区 + 当前产品/版本"定位路径，不切就会把同一个版本的文档列成所有版本的。
            using (ScopedWorkspace.Use(ws))
            {
                foreach (var product in workspace.ProductModels.Values
                             .OrderBy(p => p.ProductName, StringComparer.OrdinalIgnoreCase))
                {
                    var versions = new List<object>();

                    foreach (var version in product.ProductVersions
                                 .OrderBy(v => v.VersionNumber, StringComparer.OrdinalIgnoreCase))
                    {
                        using var scope = ScopedProduct.Use(product.ProductName, version.VersionNumber);

                        // ★ 2026-11-22 实测坑：从 docx/pdf/md 读出来的文档对象是**每次新建**的
                        //   （PRDocument 构造即 generateId），所以 d.Id **每次请求都不同**，
                        //   前端拿它回传必然"找不到文档"。这里用**文件名**当稳定标识，
                        //   原始 Id 另放 fileId（json 文档才有意义）。
                        versions.Add(new
                        {
                            number = version.VersionNumber,
                            active = string.Equals(product.ActiveVersionModel?.VersionNumber, version.VersionNumber,
                                StringComparison.OrdinalIgnoreCase),
                            prd = SafeList(() => storage.GetPRDocuments())
                                .Select(d => new { id = d.Name, name = d.Name, fileId = d.Id }).ToArray(),
                            ds = SafeList(() => storage.GetDSDocuments())
                                .Select(d => new { id = d.Name, name = d.Name, fileId = d.Id }).ToArray(),
                            plans = SafeList(() => storage.GetTestPlans())
                                .Select(t => new { id = t.Name, name = t.Name, fileId = t.Id, status = t.Status.ToString() })
                                .ToArray(),
                        });
                    }

                    products.Add(new { name = product.ProductName, versions });
                }
            }

            return Results.Ok(new { workspace = ws, products });
        });

        // ── 生成出来的用例（2026-11-22）────────────────────────────────
        // 生成完只能让模型 ReadFile 念 65KB JSON —— 人看不下去，也没法抽检。
        // 这里把「用例集列表 / 单集详情（含步骤）」开成只读接口，网页上有地方看。
        app.MapGet("/v1/cases", (HttpContext ctx) =>
        {
            if (storage is null) return Results.Ok(new { items = Array.Empty<object>() });

            var ws = ctx.Request.Query["workspace"].ToString();
            var product = ctx.Request.Query["product"].ToString();
            var version = ctx.Request.Query["version"].ToString();

            // all=1：把工作区内**所有**产品/版本的用例都列出来（界面上"在这个产品下没找到"时用）。
            // 没有它的话，选择条一旦没对齐（产品名跨工作区、版本被删），用户看到的就是
            // "这个产品/版本下还没有用例" —— 明明磁盘上有，却像是没生成。
            var all = string.Equals(ctx.Request.Query["all"].ToString(), "1", StringComparison.Ordinal);

            if (all)
            {
                if (string.IsNullOrWhiteSpace(ws)) ws = ScopedWorkspace.Current ?? storage.ConfigModel.CurrentWorkspaceName;
                if (string.IsNullOrWhiteSpace(ws) || !storage.ConfigModel.Workspaces.TryGetValue(ws, out var workspace))
                    return Results.Ok(new { workspace = ws, product = "", version = "", items = Array.Empty<object>() });

                var rows = new List<object>();
                using (ScopedWorkspace.Use(ws))
                {
                    foreach (var p in workspace.ProductModels.Values.OrderBy(x => x.ProductName, StringComparer.OrdinalIgnoreCase))
                    foreach (var v in p.ProductVersions.OrderBy(x => x.VersionNumber, StringComparer.OrdinalIgnoreCase))
                    {
                        using var scope = ScopedProduct.Use(p.ProductName, v.VersionNumber);
                        foreach (var c in SafeList(() => storage.GetTestCases()))
                        {
                            rows.Add(new
                            {
                                id = string.IsNullOrWhiteSpace(c.Id) ? Path.GetFileNameWithoutExtension(c.FilePath) : c.Id,
                                name = c.Name,
                                count = c.TestCaseItemList?.Count ?? 0,
                                file = Path.GetFileName(c.FilePath),
                                modified = c.LastModifiedDate == default ? null : c.LastModifiedDate.ToString("yyyy-MM-dd HH:mm"),
                                product = p.ProductName,
                                version = v.VersionNumber,
                            });
                        }
                    }
                }

                return Results.Ok(new { workspace = ws, product = "*", version = "*", items = rows.ToArray() });
            }

            // 产品/版本没传或不属于这个工作区时**不能直接拿去立作用域** ——
            // GetCategoryPath 会因为"产品不在工作区"（或该产品在 config 里没有 ActiveVersionModel）
            // 返回 null，于是查到空列表且不报错。ResolveScope 只算值，作用域还得自己开。
            var scope2 = ResolveScope(storage, null, string.IsNullOrWhiteSpace(ws) ? null : ws,
                string.IsNullOrWhiteSpace(product) ? null : product,
                string.IsNullOrWhiteSpace(version) ? null : version);

            Core.Models.TestCase[] items2;
            using (ScopedWorkspace.Use(scope2.Workspace))
            using (ScopedProduct.Use(scope2.Product?.ProductName, scope2.Version?.VersionNumber))
            {
                items2 = SafeList(() => storage.GetTestCases()).ToArray();
            }

            var items = items2.Select(c => new
            {
                id = string.IsNullOrWhiteSpace(c.Id) ? Path.GetFileNameWithoutExtension(c.FilePath) : c.Id,
                name = c.Name,
                count = c.TestCaseItemList?.Count ?? 0,
                file = Path.GetFileName(c.FilePath),
                modified = c.LastModifiedDate == default ? null : c.LastModifiedDate.ToString("yyyy-MM-dd HH:mm"),
                product = scope2.Product?.ProductName ?? "",
                version = scope2.Version?.VersionNumber ?? "",
            }).ToArray();

            return Results.Ok(new
            {
                workspace = scope2.Workspace,
                product = scope2.Product?.ProductName ?? "",
                version = scope2.Version?.VersionNumber ?? "",
                items,
            });
        });

        app.MapGet("/v1/cases/{id}", (string id, HttpContext ctx) =>
        {
            if (storage is null) return Results.NotFound(new { error = "宿主没有装配存储服务" });

            var ws = ctx.Request.Query["workspace"].ToString();
            var product = ctx.Request.Query["product"].ToString();
            var version = ctx.Request.Query["version"].ToString();

            // 列表项自带 product/version，正常路径就按它取；缺了才回落工作区的有效产品
            var scope = ResolveScope(storage, null, string.IsNullOrWhiteSpace(ws) ? null : ws,
                string.IsNullOrWhiteSpace(product) ? null : product,
                string.IsNullOrWhiteSpace(version) ? null : version);

            TestCase? found;
            using (ScopedWorkspace.Use(scope.Workspace))
            using (ScopedProduct.Use(scope.Product?.ProductName, scope.Version?.VersionNumber))
            {
                found = SafeList(() => storage.GetTestCases()).FirstOrDefault(c =>
                    string.Equals(c.Id, id, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(Path.GetFileNameWithoutExtension(c.FilePath), id, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(c.Name, id, StringComparison.OrdinalIgnoreCase));
            }

            if (found is null) return Results.NotFound(new { error = $"用例集 [{id}] 不存在" });

            // RawData 里还留着整份 steps 原始 JSON，界面上不需要（下面已经有结构化步骤），剔掉免得响应翻倍
            var items = (found.TestCaseItemList ?? []).Select((item, index) => new
            {
                index = index + 1,
                name = item.Name,
                displayName = item.DisplayName,
                meta = (item.RawData ?? new Dictionary<string, object>())
                    .Where(kv => !string.Equals(kv.Key, "steps", StringComparison.OrdinalIgnoreCase))
                    .ToDictionary(kv => kv.Key, kv => kv.Value?.ToString() ?? ""),
                steps = (item.TestCaseSteps ?? []).Select(s => new
                {
                    n = s.StepNumber,
                    action = s.StepAction,
                    expected = s.ExpectedResult,
                    tool = s.ToolName,
                    status = s.Status.ToString(),
                }).ToArray(),
            }).ToArray();

            return Results.Ok(new
            {
                id = string.IsNullOrWhiteSpace(found.Id) ? Path.GetFileNameWithoutExtension(found.FilePath) : found.Id,
                name = found.Name,
                description = found.Description,
                count = items.Length,
                modified = found.LastModifiedDate == default ? null : found.LastModifiedDate.ToString("yyyy-MM-dd HH:mm"),
                items,
            });
        });

        // 应用选择：写进**本会话**的 StudioContext.Selection（GenerateTestPlan 读的就是它）
        app.MapPost("/v1/selection", (HttpContext ctx, SelectionBody body) =>
        {
            var key = NormalizeKey(body.Key);

            // ★★★ 2026-12-05：选择写端点必须校验归属（旧实现只归一化 key）。
            //   个人身份模式下，A 知道 B 的 key 就能改写 B 的产品/版本/文档选择，
            //   让 B 的下一轮按错误基线生成 —— 与删除/审批同族，只是更隐蔽。
            //   首轮尚未绑定（前端先选后聊）时按"抢占绑定"处理，与 ChatCore 的原子占用同手法。
            var me = ctx.Items["agent.user"] as string ?? ScopedUser.Current ?? HostIdentity.SharedUser;
            var bound = sessionUsers.GetOrAdd(key, me);
            if (!string.Equals(bound, me, StringComparison.OrdinalIgnoreCase))
            {
                // 不泄露"这个 key 属于谁、选了什么"
                return Results.NotFound(new { error = "会话不存在（或不属于当前用户）。" });
            }

            var session = ContextOf(key).Context;

            var result = ApplySelection(session, storage, WorkspaceHeader(ctx),
                body.Product, body.Version, body.Prd, body.Ds, body.Plan);

            if (!result.Ok)
            {
                return result.MissingPrd is null && result.MissingDs is null
                    ? Results.BadRequest(new { error = result.Error })
                    : Results.BadRequest(new
                    {
                        error = result.Error,
                        missingPrd = result.MissingPrd,
                        missingDs = result.MissingDs,
                        hint = "不做部分成功：否则模型会按错的假设继续生成",
                    });
            }

            log?.Invoke($"[选择] {key} → {result.Workspace}/{result.Product}/{result.Version} " +
                        $"PRD {result.Prd.Count} 份 / DS {result.Ds.Count} 份");

            // ★ 2026-12-01：运行中改选择 ⇒ 给正在跑的那条流推 STATE_DELTA。
            //   旧行为是"改了也白改"：本轮模型已经拿着旧选择在跑，前端侧栏也不会变，
            //   用户以为切换生效了，实际这一轮仍按旧基线生成。
            try
            {
                var newState = BuildAgentState(session, storage);
                lastStates.TryGetValue(key, out var before);
                var ops = DiffState(before, newState);
                lastStates[key] = newState;

                if (ops.Count > 0 && runs.TryGetValue(key, out var active))
                {
                    active.Channel.Writer.TryWrite(AgentStreamFrame.StateDelta(ops));
                    log?.Invoke($"[选择] {key} 运行中推送 STATE_DELTA（{ops.Count} 项）");
                }
            }
            catch { /* 状态推送失败不能影响选择本身 */ }

            return Results.Ok(new
            {
                key,
                workspace = result.Workspace,
                product = result.Product,
                version = result.Version,
                prd = result.Prd.Select(d => new { id = d.Id, name = d.Name }).ToArray(),
                ds = result.Ds.Select(d => new { id = d.Id, name = d.Name }).ToArray(),
                plan = result.Plan is { IsEmpty: false } p ? new { id = p.Id, name = p.Name } : null,
                applied = true,
            });
        });

        // 本会话当前选择（前端刷新后回显用）
        app.MapGet("/v1/selection", (HttpContext ctx) =>
        {
            var key = NormalizeKey(ctx.Request.Query["key"].ToString());

            // ★★★ 2026-12-05：读端点同样校验归属。已绑定且不是我的 ⇒ 404（连"存在"都不说）。
            //   与事件回放（/v1/sessions/{key}/events）的区别：那里的数据在磁盘上，未绑定也可能
            //   有历史；这里的数据只在内存 contexts 里，未绑定就意味着没有别人的选择可读，
            //   所以放行不会泄露（且保住"刷新后回显"这条路径）。
            var me = ctx.Items["agent.user"] as string ?? ScopedUser.Current ?? HostIdentity.SharedUser;
            if (identity.HasUsers
                && sessionUsers.TryGetValue(key, out var owner)
                && !string.Equals(owner, me, StringComparison.OrdinalIgnoreCase))
                return Results.NotFound(new { error = "会话不存在（或不属于当前用户）。" });

            var session = ContextOf(key).Context;

            return Results.Ok(new
            {
                key,
                workspace = session.CurrentWorkspaceModel?.Name
                            ?? ScopedWorkspace.Current ?? storage?.ConfigModel.CurrentWorkspaceName,
                product = session.CurrentProductModel?.ProductName,
                version = session.CurrentVersionModel?.VersionNumber,
                prd = session.Selection.PRDocuments.Select(d => new { id = d.Id, name = d.Name }).ToArray(),
                ds = session.Selection.DSDocuments.Select(d => new { id = d.Id, name = d.Name }).ToArray(),
                // 刷新后要能回显"当前用的是哪份方案"（生成用例的硬前置）
                plan = session.Selection.TestPlan is { IsEmpty: false } plan
                    ? new { id = plan.Id, name = plan.Name }
                    : null,
            });
        });

        // ★ 2026-11-30：会话列表按人过滤。旧实现把**所有**会话 key 返给任何持令牌的人，
        //   既泄露"还有谁在用"，也给删除/审批端点提供了一份可枚举的候选清单
        //   （那两处现在都校验归属，这里同样不该主动递名单）。共享 token 模式所有人同一身份，照旧全量。
        app.MapGet("/v1/sessions", (HttpContext ctx) =>
        {
            if (!identity.HasUsers) return Results.Ok(hosted.Keys);

            var me = ctx.Items["agent.user"] as string ?? ScopedUser.Current ?? HostIdentity.SharedUser;
            return Results.Ok(hosted.Keys
                .Where(k => sessionUsers.TryGetValue(k, out var owner)
                            && string.Equals(owner, me, StringComparison.OrdinalIgnoreCase))
                .ToList());
        });

        // ── run 注册表 + 断线增量（2026-11-29，MAF §4.2 "durable run" 的读侧）───────
        // 从**事件日志**推导，不新写一份账本：进程内的 HostedAgentService 重启即空，
        // 而 sessions/*.jsonl 一直在盘上——重启后照样能回答"上次那个 run 是跑完了、
        // 失败了，还是被进程带走了（interrupted）"。
        app.MapGet("/v1/runs", (HttpContext ctx) =>
        {
            var me = ctx.Items["agent.user"] as string ?? ScopedUser.Current ?? HostIdentity.SharedUser;
            var runs = RunRegistry.List();

            // 共享 token 模式：所有人同一身份，全量返回
            if (!identity.HasUsers) return Results.Ok(runs);

            // 个人身份模式只返回自己的会话。映射不到的 key（历史遗留）不返回——
            // 宁可少列，也不要跨用户泄露"谁在用、在跑什么"
            var mine = runs
                .Where(r => sessionUsers.TryGetValue(r.SessionId, out var owner)
                            && string.Equals(owner, me, StringComparison.OrdinalIgnoreCase))
                .ToList();
            return Results.Ok(mine);
        });

        // 断线重连：按序号把断线期间的事件补齐。
        // 序号是**文件行序**（不是时间戳）：时间戳会被系统时钟回拨坑，行序不会。
        app.MapGet("/v1/sessions/{key}/events", (HttpContext ctx, string key, int? since, int? take) =>
        {
            var sid = NormalizeKey(key);
            var me = ctx.Items["agent.user"] as string ?? ScopedUser.Current ?? HostIdentity.SharedUser;

            // ★★★ 2026-12-05：改成与审批/删除同一口径（fail-closed）。
            //   旧写法 `TryGetValue && owner != me` 在 sessionUsers 查不到时放行 —— 而这张表
            //   是进程内的，宿主一重启就空 ⇒ 任意令牌都能读任意会话的工具参数与审批内容。
            //   事件日志在磁盘上，"没绑定"不等于"没数据"，所以查不到归属就当作不是你的。
            if (identity.HasUsers
                && (!sessionUsers.TryGetValue(sid, out var owner)
                    || !string.Equals(owner, me, StringComparison.OrdinalIgnoreCase)))
                return Results.NotFound(new { error = "会话不存在" });

            var events = RunRegistry.ReadEventsSince(sid, since ?? 0, take ?? 200, out var next);
            return Results.Ok(new
            {
                session = sid,
                since = since ?? 0,
                next,
                count = events.Count,
                // 明确写出来：这里只有形状，没有正文 chunk（正文不落事件日志）
                note = "事件只含形状（工具/审批/结局），不含正文片段；断线期间的文字需重新生成",
                events,
            });
        });

        // ── 文件历史 / 回退（2026-12-08，FreeHand Web UI 借鉴）────────────────
        // 与桌面 FileHistoryView 共用 FileHistory.ListSession/RestoreSession：
        // ① 用 NormalizeKey(sid) **显式**传会话 id —— HTTP 请求栈里没有 AgentSessionScope，
        //    传 null 会退回进程级全局（"最后构造者"的值），A 会话能看到 B 会话的改动；
        // ② 归属校验与 events / 删除 / 审批同一口径：查不到 owner 一律 404（fail-closed）；
        // ③ 回退是写操作，确认由前端 Modal 负责（同桌面 ShowConfirmAsync），这里只做归属
        //    与语义校验；"批量回退前留底 / 新建标记回退=删除"由 FileHistory 继承。
        app.MapGet("/v1/sessions/{key}/file-changes", (HttpContext ctx, string key) =>
        {
            var sid = NormalizeKey(key);
            var me = ctx.Items["agent.user"] as string ?? ScopedUser.Current ?? HostIdentity.SharedUser;
            if (identity.HasUsers
                && (!sessionUsers.TryGetValue(sid, out var owner)
                    || !string.Equals(owner, me, StringComparison.OrdinalIgnoreCase)))
                return Results.NotFound(new { error = "会话不存在" });

            var changes = FileHistory.ListSession(sid);

            // ★ 2026-12-09（G9 冲突预检）：把"之后被别的会话改过"的文件一并给前端，
            //   让用户点回退**之前**就看到，而不是等回退被拒再解释。
            var conflicts = changes
                .Select(c => new
                {
                    path = c.Path,
                    conflict = FileHistory.DetectConflict(c.Path, c.FirstSnapshotId),
                })
                .Where(x => x.conflict is not null)
                .ToList();

            return Results.Ok(new { session = sid, count = changes.Count, changes, conflicts });
        });

        app.MapPost("/v1/sessions/{key}/file-changes/restore", (HttpContext ctx, string key, bool? force) =>
        {
            var sid = NormalizeKey(key);
            var me = ctx.Items["agent.user"] as string ?? ScopedUser.Current ?? HostIdentity.SharedUser;
            if (identity.HasUsers
                && (!sessionUsers.TryGetValue(sid, out var owner)
                    || !string.Equals(owner, me, StringComparison.OrdinalIgnoreCase)))
                return Results.NotFound(new { error = "会话不存在" });

            // ★ 默认不覆盖跨会话冲突：前端第一次点"回退"拿到 conflicts，
            //   用户在弹窗里确认后才带 force=true 重发。归属校验与语义校验都不变。
            var result = FileHistory.RestoreSession(sid, force == true);
            return Results.Ok(new
            {
                session = sid,
                restored = result.Restored,
                errors = result.Errors,
                conflicts = result.Conflicts.Select(c => new
                {
                    path = c.Path,
                    detail = c.Conflict.Detail,
                    latestSession = c.Conflict.LatestSession,
                    latestAt = c.Conflict.LatestAt,
                    latestSnapshotId = c.Conflict.LatestSnapshotId,
                }),
            });
        });

        // 可恢复的生成任务（checkpoint 账本）。只给元信息，**不带 Prompt 原文**——
        // 需求全文属于用户内容，说明用途用 Title 就够了。
        app.MapGet("/v1/runs/resumable", () =>
        {
            var entries = Agent.Workflow.WorkflowCheckpointJournal.ListResumable()
                .Select(e => new
                {
                    sessionId = e.SessionId,
                    taskType = e.TaskType,
                    title = e.Title,
                    status = e.Status,
                    requireHumanApproval = e.RequireHumanApproval,
                    hadValidator = e.HadValidator,
                    updatedAt = e.UpdatedAt,
                })
                .ToList();

            return Results.Ok(new { count = entries.Count, entries });
        });

        // ── 工作区（2026-11-21）──────────────────────────────────────
        // 「产物落哪」必须由用的人自己选。目录一律在 <数据根>\Workspaces\<工作区> 下，
        // 用户在资源管理器里能直接打开；不再埋在 bin 目录里靠猜。
        app.MapGet("/v1/workspaces", () =>
        {
            if (storage is null)
                return Results.Ok(new { root = (string?)null, current = (string?)null, items = Array.Empty<object>() });

            var root = storage.WorkspacesRoot;
            var items = storage.ConfigModel.Workspaces.Values
                .OrderBy(w => w.Name, StringComparer.OrdinalIgnoreCase)
                .Select(w =>
                {
                    var path = Path.Combine(root, w.Name);
                    return new
                    {
                        name = w.Name,
                        path,
                        exists = Directory.Exists(path),
                        products = w.ProductModels.Values.Select(p => new
                        {
                            name = p.ProductName,
                            versions = p.ProductVersions.Select(v => v.VersionNumber).ToArray(),
                        }).ToArray(),
                    };
                }).ToArray();

            return Results.Ok(new { root, current = storage.ConfigModel.CurrentWorkspaceName, items });
        });

        app.MapPost("/v1/workspaces", (CreateWorkspaceBody body) =>
        {
            if (storage is null)
                return Results.BadRequest(new { error = "宿主没有装配存储服务，无法新建工作区" });

            var name = (body.Name ?? "").Trim();
            if (name.Length == 0) return Results.BadRequest(new { error = "工作区名称不能为空" });
            if (name.Length > 64) return Results.BadRequest(new { error = "工作区名称最长 64 个字符" });
            if (name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || name.Contains('/') || name.Contains('\\'))
                return Results.BadRequest(new { error = "工作区名称不能包含路径分隔符或非法字符" });
            if (name.StartsWith('.')) return Results.BadRequest(new { error = "工作区名称不能以 . 开头" });
            if (storage.ConfigModel.Workspaces.ContainsKey(name))
                return Results.Conflict(new { error = $"工作区 {name} 已存在", name });

            var path = Path.Combine(storage.WorkspacesRoot, name);
            var workspace = new WorkspaceModel
            {
                Name = name,
                Description = string.IsNullOrWhiteSpace(body.Description) ? "Web 新建" : body.Description!.Trim(),
            };

            try
            {
                storage.ConfigModel.Workspaces[name] = workspace;
                storage.SaveAppConfig("Web 新建工作区");

                // 模板/技能播种必须在**这个**工作区的作用域下跑，否则补到的是当前全局工作区
                using (ScopedWorkspace.Use(name)) storage.EnsureWorkspaceDirectories();
            }
            catch (Exception ex)
            {
                return Results.Problem($"新建工作区失败：{ex.Message}");
            }

            log?.Invoke($"[工作区] 新建 {name} → {path}");
            return Results.Ok(new { name, path, exists = Directory.Exists(path) });
        });

        // ── 2026-12-03：Agent 配置热切换（给 WPF「AI 工具管理 → AG-UI」面板用）──
        // ★ 模型/工作区切换只影响**新会话**：hosted.GetOrCreate(key, CreateChatAgent) 按会话
        //   缓存 Agent，已存在会话仍用旧模型；不主动清缓存，避免打断正在跑的任务。
        //   ApiKey 一律不回显（面板只需要配置名列表）。
        app.MapGet("/v1/agent-config", () =>
        {
            if (storage is null)
                return Results.Ok(new { available = false, models = Array.Empty<object>(),
                    activeModel = (string?)null, workspaces = Array.Empty<string>(),
                    activeWorkspace = (string?)null, note = "宿主没有装配存储服务" });

            var cfg = storage.ConfigModel;
            // 对话模型 = 当前 Chat 类型里 IsActive 的那个；没有则回退 LastModelName
            var activeModel = cfg.AiModels
                .Where(kv => kv.Value.TaskType == Core.Enums.AiTaskType.Chat && kv.Value.IsActive)
                .Select(kv => kv.Key)
                .FirstOrDefault() ?? cfg.LastModelName;

            return Results.Ok(new
            {
                available = true,
                models = cfg.AiModels
                    .Where(kv => kv.Value.TaskType == Core.Enums.AiTaskType.Chat)
                    .OrderBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase)
                    .Select(kv => new { name = kv.Key, model = kv.Value.Model, active = kv.Value.IsActive })
                    .ToArray(),
                activeModel,
                workspaces = cfg.Workspaces.Keys.OrderBy(w => w, StringComparer.OrdinalIgnoreCase).ToArray(),
                activeWorkspace = cfg.CurrentWorkspaceName,
                note = "切换只影响新会话；已打开的会话仍用原模型/工作区，不中断正在跑的任务"
            });
        });

        // ── 统一 meter（2026-12-09）────────────────────────────────────────
        // 报告交叉验证的结论：数据都有，但碎在 TokenMeter 日志 / /v1/usage / 上下文面板三处。
        // 这里按 FreeHand 的单一 meter 口径合到一端点：turn / context / tokens / cost / elapsed。
        //
        // ★ 口径纪律：**只做归并，不另建计量**。turn 取 RunBudgetGuard，tokens/cost 取
        //   TokenMeter.CurrentSnapshot（与日志同一份 BuildSummary），容量取 config.json。
        //   context 的"已用"由前端 POST /v1/context-usage/estimate 补（后端拿不到浏览器历史），
        //   所以这里只给 capacity + note，绝不报一个假的 used。
        app.MapGet("/v1/meter", () =>
        {
            var budget = Middlewares.RunBudgetGuard.Snapshot();
            var tokens = Middlewares.TokenMeter.CurrentSnapshot();
            var cap = storage?.ConfigModel.ContextCapacityTokens ?? 960_000;
            if (cap < 32_000 || cap > 2_000_000) cap = 960_000;

            var limits = Middlewares.RunBudget.Current;
            return Results.Ok(new
            {
                at = DateTimeOffset.UtcNow,

                turn = new
                {
                    iterationsSeen = budget.MaxIterationsSeen,
                    maxIterations = limits.MaxIterations,
                    toolCalls = budget.ToolCalls,
                    maxToolCalls = limits.MaxToolCalls,
                    identicalBlocks = budget.IdenticalBlocks,
                    limitBlocks = budget.LimitBlocks,
                    sourceOps = budget.SourceOps,
                    sourceChars = budget.SourceChars,
                },

                elapsedMs = (long)budget.Elapsed.TotalMilliseconds,

                tokens = new
                {
                    input = tokens.Input,
                    output = tokens.Output,
                    total = tokens.Total,
                    records = tokens.Records,
                    cachedInput = tokens.CachedInput,
                    cacheReported = tokens.CacheReported,
                    models = tokens.Models,
                    tags = tokens.Tags,
                    // 没有计量盒（程序化调用未 Begin）⇒ 不要把"读不到"伪装成 0
                    active = !tokens.IsEmpty,
                },

                cost = new
                {
                    micros = tokens.CostMicros,
                    budgetMicros = limits.MaxCostMicros,
                    capEnabled = limits.MaxCostMicros > 0,
                    cacheDiscountMicros = tokens.CacheDiscountMicros,
                    unpricedRecords = tokens.UnpricedRecords,
                },

                context = new
                {
                    capacityTokens = cap,
                    estimated = true,
                    note = "容量是展示分母，不改模型真实窗口；已用请 POST /v1/context-usage/estimate",
                },
            });
        });

        // ── 上下文容量 + 用量估算（2026-12-08）────────────────────────────
        // 容量存 config.json，宿主全局、所有会话共享；估算在服务端做，前端只报五类字符数。
        // ★ 只动"展示分母"，不改 AiModel.ContextWindowTokens / 输出预算联动。
        app.MapGet("/v1/context-capacity", () =>
        {
            var defaultCap = 960_000;
            var cap = storage?.ConfigModel.ContextCapacityTokens ?? defaultCap;
            if (cap < 32_000 || cap > 2_000_000) cap = defaultCap;
            return Results.Ok(new { capacity = cap, min = 32_000, max = 2_000_000, estimated = true });
        });

        app.MapPost("/v1/context-capacity", (ContextCapacityBody body) =>
        {
            if (storage is null) return Results.BadRequest(new { error = "宿主没有装配存储服务" });
            var cap = body.Capacity;
            if (cap < 32_000 || cap > 2_000_000)
                return Results.BadRequest(new { error = "容量范围 32k~2m", min = 32_000, max = 2_000_000 });

            try
            {
                storage.ConfigModel.ContextCapacityTokens = cap;
                storage.SaveAppConfig("Web 调整上下文容量");
                log?.Invoke($"[配置] 上下文容量 → {cap / 1000}k（仅影响用量面板分母）");
                return Results.Ok(new { capacity = cap, note = "全局生效；不改模型的真实窗口与输出预算" });
            }
            catch (Exception ex) { return Results.Problem($"保存上下文容量失败：{ex.Message}"); }
        });

        app.MapPost("/v1/context-usage/estimate", (ContextUsageBody body) =>
        {
            var cap = storage?.ConfigModel.ContextCapacityTokens ?? 960_000;
            if (cap < 32_000 || cap > 2_000_000) cap = 960_000;

            // ★ 前端没传的几类，用宿主侧**真实可得**的文本兜底 ——
            //   否则面板会显示五个 0，那不是"估算"，是"没接上"。
            var systemText = body.System ?? LoadInstructions();
            var toolsText = body.Tools ?? string.Join("\n",
                Agent.Tools.ToolRoutingCatalog.Groups.Values
                    .SelectMany(names => names)
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .OrderBy(n => n, StringComparer.OrdinalIgnoreCase));
            var mcpText = body.Mcp ?? LoadCatalogNames("mcp_state.json", "mcp");
            var skillsText = body.Skills ?? LoadCatalogNames("skills", "skills");

            var parts = new (string Key, string? Text)[]
            {
                ("system", systemText),
                ("tools", toolsText),
                ("messages", body.Messages ?? ""),
                ("mcp", mcpText),
                ("skills", skillsText),
            };

            var labels = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["system"] = "系统提示词",
                ["tools"] = "工具及子智能体",
                ["messages"] = "对话消息",
                ["mcp"] = "连接器及MCP",
                ["skills"] = "技能",
            };

            var snap = Core.Services.ContextUsageEstimator.Build(cap, parts, labels);
            return Results.Ok(new
            {
                capacityTokens = snap.CapacityTokens,
                usedTokens = snap.UsedTokens,
                ratio = snap.Ratio,
                note = snap.Note,
                items = snap.Items.Select(i => new { key = i.Key, label = i.Label, tokens = i.Tokens, ratio = i.Ratio }).ToArray(),
            });
        });

        app.MapPost("/v1/agent-config/model", (AgentConfigBody body) =>
        {
            if (storage is null) return Results.BadRequest(new { error = "宿主没有装配存储服务" });
            var name = (body.Name ?? "").Trim();
            if (name.Length == 0) return Results.BadRequest(new { error = "模型名不能为空" });
            if (!storage.ConfigModel.AiModels.TryGetValue(name, out var target) || target is null)
                return Results.NotFound(new { error = $"找不到模型 [{name}]", available = storage.ConfigModel.AiModels.Keys.ToArray() });

            try
            {
                Core.Models.AiModelResolver.Activate(storage.ConfigModel.AiModels, name, Core.Enums.AiTaskType.Chat);
                storage.ConfigModel.LastModelName = name;
                storage.SaveAppConfig("Web 切换对话模型");
            }
            catch (Exception ex) { return Results.Problem($"切换模型失败：{ex.Message}"); }

            log?.Invoke($"[配置] 对话模型 → {name}（新会话生效）");
            return Results.Ok(new { activeModel = name, note = "新会话生效；已打开的会话保持原模型" });
        });

        app.MapPost("/v1/agent-config/workspace", (AgentConfigBody body) =>
        {
            if (storage is null) return Results.BadRequest(new { error = "宿主没有装配存储服务" });
            var name = (body.Name ?? "").Trim();
            if (name.Length == 0) return Results.BadRequest(new { error = "工作区名不能为空" });
            if (!storage.ConfigModel.Workspaces.ContainsKey(name))
                return Results.NotFound(new { error = $"找不到工作区 [{name}]", available = storage.ConfigModel.Workspaces.Keys.ToArray() });

            try
            {
                storage.ConfigModel.CurrentWorkspaceName = name;
                storage.SaveAppConfig("Web 切换工作区");
                using (ScopedWorkspace.Use(name)) storage.EnsureWorkspaceDirectories();
            }
            catch (Exception ex) { return Results.Problem($"切换工作区失败：{ex.Message}"); }

            log?.Invoke($"[配置] 工作区 → {name}（新会话生效）");
            return Results.Ok(new { activeWorkspace = name, note = "新会话生效；已打开的会话保持原工作区" });
        });

        #endregion
        #region 会话 / 运行 / 审批 / 上下文
        app.MapDelete("/v1/sessions/{key}", (HttpContext ctx, string key) =>
        {
            var normalized = NormalizeKey(key);

            // ★ 2026-11-30(P0 同族)：删除也必须校验归属。旧实现只按 key 删 —— 只要知道
            //   会话 key，任何人都能删掉别人的会话（连带历史/上下文/资源占用）。审批回执
            //   早就按用户校验了，删除这种**不可逆**动作更该校验。别人的会话一律 404：
            //   连"存不存在"都不泄露。
            var reqUser = ctx.Items["agent.user"] as string ?? ScopedUser.Current ?? HostIdentity.SharedUser;
            if (!sessionUsers.TryGetValue(normalized, out var owner)
                || !string.Equals(owner, reqUser, StringComparison.OrdinalIgnoreCase))
            {
                return Results.NotFound(new { error = "会话不存在（或不属于当前用户）。" });
            }

            // ★★★ 2026-11-29(P1-14)：**运行中的会话不能删**。旧实现直接 Remove，会把在途
            //   Agent 释放掉——工具继续执行但实例已失联，资源仲裁也被提前释放，另一个会话
            //   可能同时占用同一设备。这里拒绝并把"为什么"说清楚，让前端提示用户先停止。
            if (hosted.IsActive(normalized))
            {
                return Results.Conflict(new
                {
                    error = "这个会话正在执行任务，不能删除。请先停止本轮，等它结束后再删除。",
                });
            }

            // 会话没了还占着资源（部署/跑用例），后面的人会一直等 —— 一并释放并记一笔
            var released = 0;
            foreach (var holder in ResourceArbiter.Default.Snapshot()
                         .Where(h => string.Equals(h.Owner, normalized, StringComparison.OrdinalIgnoreCase)))
            {
                released++;
                Console.WriteLine($"[仲裁] 会话 {normalized} 被删除，释放资源 {holder.Resource}");
            }
            ResourceArbiter.Default.ReleaseAll(normalized);

            // ★★★ 2026-12-05：进程级状态统一走 ForgetSession —— 与 LRU 淘汰共用同一份清单。
            //   旧实现这里手工清 7 项、淘汰路径只清 2 项，两份清单必然漂移
            //   （漂移的后果见 ForgetSession 的注释：新会话审批挂到死 channel 上）。
            ForgetSession(normalized);

            // ★ 2026-11-30：窗口轮换的笔记也归这个会话（Web 的轮换 key 就是会话 key）。
            //   不清就等于"删了会话，它的对话原文还躺在磁盘上，还能被工具读回来"。
            Core.Context.ContextNoteStore.Purge(normalized);

            return Results.Ok(new { removed = hosted.Remove(normalized), releasedResources = released });
        });

        // ── 审批回调（2026-11-21）──────────────────────────────────────
        // 前端收到 SSE 的 approval_required 后 POST 这里。返回 resolved=false 说明
        // 这条审批已经超时/已答复/连接已断 —— 前端要按"已失效"提示，别让用户白点。
        app.MapPost("/v1/approvals/{id}", (HttpContext ctx, string id, ApprovalDecision body) =>
        {
            // ★ 2026-11-29(P0)：审批回执必须校验归属——旧实现遍历全局 broker、只按 id 结算，
            //   于是 B 能批准 A 的审批（跨用户放行文件写入/脚本执行）。这里用 session→user
            //   映射校验当前请求用户是否拥有这个会话；共享 token 模式所有人都是 SharedUser，
            //   校验天然一致，不误伤。
            var reqUser = ctx.Items["agent.user"] as string ?? ScopedUser.Current ?? HostIdentity.SharedUser;
            foreach (var kv in brokers)
            {
                // 只允许结算"自己拥有的会话"上挂起的审批；别人的审批当作不存在（404），
                // 连"存在与否"都不泄露。
                // ★ 2026-11-30：**无主 broker 同样不能结算**。旧写法是"查不到 owner 就继续
                //   （等于放行）"——fail-open。会话在绑定用户之前失败退出（选型非法 / 409 /
                //   模型未就绪）时会留下一个没有归属记录的 broker，这条分支就把它的审批
                //   开放给了任何持令牌的人。查不到归属 = 不属于你。
                if (!sessionUsers.TryGetValue(kv.Key, out var owner)
                    || !string.Equals(owner, reqUser, StringComparison.OrdinalIgnoreCase))
                    continue;

                if (kv.Value.Resolve(id, body.Approved, body.Feedback, out var outcome))
                {
                    return Results.Ok(new
                    {
                        resolved = true,
                        session = kv.Key,
                        approved = body.Approved,
                        outcome = outcome.ToString(),
                        feedback = body.Feedback,
                    });
                }
            }

            return Results.NotFound(new
            {
                resolved = false,
                error = "审批不存在或已失效（可能已超时、已答复，或连接已断开）",
            });
        });

        // ── 资源占用（2026-11-21）──────────────────────────────────
        // 多人同时用时，"谁在跑用例 / 谁在部署哪台主机"必须能查得到；
        // 否则第二个人只会看到"点了没反应"或"引擎正在运行中"。
        #endregion
        #region 运维视图（用量 / 诊断 / 指标 / 告警 / 日志）
        app.MapGet("/v1/resources", () => Results.Ok(ResourceArbiter.Default.Snapshot()));

        // 每个会话的上下文（诊断"模型说的用例不是我选的"这类问题）
        app.MapGet("/v1/contexts", (HttpContext ctx) =>
        {
            // ★ 2026-11-30：上下文诊断按人过滤 —— 里面带着产品/版本/用例名，
            //   是"别人在做什么"的直接线索。共享 token 模式所有人同一身份，照旧全量。
            var me = ctx.Items["agent.user"] as string ?? ScopedUser.Current ?? HostIdentity.SharedUser;

            var visible = contexts.Where(kv => !identity.HasUsers
                || (sessionUsers.TryGetValue(kv.Key, out var owner)
                    && string.Equals(owner, me, StringComparison.OrdinalIgnoreCase)));

            return Results.Ok(visible.Select(kv => new
            {
                key = kv.Key,
                instance = kv.Value.Seq,
                view = kv.Value.Context.CurrentView,
                product = kv.Value.Context.CurrentProductModel?.ProductName,
                version = kv.Value.Context.CurrentVersionModel?.VersionNumber,
                testCase = kv.Value.Context.CurrentSelectedTestCase?.Name,
                tools = kv.Value.Context.EnabledTools?.Count ?? 0,
                running = kv.Value.Context.Isrunning,
                user = sessionUsers.TryGetValue(kv.Key, out var u) ? u : HostIdentity.SharedUser,
            }).ToList());
        });

        // ── 用量（2026-11-22 / 2026-11-26 加按人视图）────────────────
        // 多人共用一份 Key，必须能回答"谁在烧钱"。进程内计数，重启清零（不落盘）。
        app.MapGet("/v1/usage", () =>
        {
            var snap = SessionUsageTracker.Snapshot();
            return Results.Ok(new
            {
                since = snap.Since,
                total = snap.Total,
                sessions = snap.Sessions.Select(r => new
                {
                    key = r.Key,
                    user = sessionUsers.TryGetValue(r.Key, out var u) ? u : HostIdentity.SharedUser,
                    r.Requests,
                    r.InputTokens,
                    r.OutputTokens,
                    r.TotalTokens,
                    r.FirstAt,
                    r.LastAt,
                }).ToArray(),
                users = quotaTracker.Snapshot(),
            });
        });

        // ★ 2026-11-22：运维诊断。多人共用时最先要看的是"现在有几个实例 / 谁在占资源"，
        //   实例只增不减曾经是 OOM 的来源（现在有上限与 LRU 淘汰，见 HostedAgentService）。
        app.MapGet("/v1/diagnostics", () => Results.Ok(new
        {
            agentCount = hosted.Count,
            maxSessions = (hosted as Agent.Services.HostedAgentService)?.MaxSessions,
            idleTimeoutMinutes = (hosted as Agent.Services.HostedAgentService)?.IdleTimeout.TotalMinutes,
            sessions = hosted.Keys,
            resources = ResourceArbiter.Default.Snapshot(),
            dataRoot = storage?.AppDataRoot,
            workspacesRoot = storage?.WorkspacesRoot,
            workspace = ScopedWorkspace.Current ?? storage?.ConfigModel.CurrentWorkspaceName,
            identity = identity.HasUsers,
            credentialUsers = identity.CredentialUsers,   // 只给人数，凭据本身不外泄
            user = ScopedUser.Current ?? HostIdentity.SharedUser,
            quotaUsers = quotaTracker.Snapshot(),
            metrics = "/metrics",
        }));

        // ── Prometheus 监控（2026-11-26）──────────────────────────────
        // 和 /v1/diagnostics 的分工：后者是给人看的 JSON，这个是给采集器看的纯文本。
        // 走同一个 token（含个人 token），没有令牌的本机调试才匿名开放。
        MetricsSnapshot SnapshotNow() => new(
            hosted.Count,
            (hosted as Agent.Services.HostedAgentService)?.MaxSessions ?? 0,
            (hosted as Agent.Services.HostedAgentService)?.IdleTimeout.TotalMinutes ?? 0,
            identity.HasUsers,
            quotaTracker.Snapshot(),
            SessionUsageTracker.Snapshot(),
            new Dictionary<string, string>(sessionUsers),
            ResourceArbiter.Default.Snapshot(),
            brokers.Values.Sum(b => b.ListPending().Count),
            alerts.FiredTotal,
            alerts.Recent);

        app.MapGet("/metrics", () =>
        {
            var snapshot = SnapshotNow();
            // 采集器通常 15~60 秒来一次：顺手评估一次规则，配合后台定时器把发现延迟压到采集间隔。
            // 触发带冷却，不会因为多个人同时 scrape 就重复告警。
            alerts.Evaluate(snapshot);
            // 用评估后的计数渲染，本次 scrape 就能看到刚触发的告警，不用等下一次
            return Results.Text(MetricsRenderer.Render(snapshot with
            {
                AlertsFired = alerts.FiredTotal,
                RecentAlerts = alerts.Recent,
            }), "text/plain; version=0.0.4; charset=utf-8");
        });

        // 告警历史给人看（不回显 webhook/密钥）；Prometheus 只看 fired_total。
        app.MapGet("/v1/alerts", () => Results.Ok(new
        {
            enabled = alerts.Enabled,
            firedTotal = alerts.FiredTotal,
            rules = alerts.Rules.Select(r => new { r.Name, r.Kind, r.Severity, r.Threshold, r.Event, r.WindowMinutes, r.CooldownMinutes }),
            recent = alerts.Recent,
        }));

        // ── 运行日志（2026-11-22）──────────────────────────────────────
        // 远端排障第一需求：服务/工具内部的异常在页面上是**看不见**的，只能靠模型复述
        // （实测就是"生成调用报错"四个字，堆栈完全缺失，只能靠猜）。这里把内存日志开成只读接口。
        // 只读、有上限、可选 type 过滤（error / warning）。
        app.MapGet("/v1/logs", (int? take, string? type) =>
        {
            if (logService is null) return Results.Ok(Array.Empty<object>());

            var n = Math.Clamp(take ?? 50, 1, 500);

            Core.Models.LogModel[] all;
            try { all = logService.Logs.ToArray(); }
            catch { all = Array.Empty<Core.Models.LogModel>(); }   // 集合正被写时读不到就返回空，不抛

            IEnumerable<Core.Models.LogModel> pick = all;
            if (!string.IsNullOrWhiteSpace(type))
                pick = pick.Where(l => string.Equals(l.LogType.ToString(), type, StringComparison.OrdinalIgnoreCase));

            var rows = pick.Reverse().Take(n).Select(l => new
            {
                time = l.CreatedAt.ToString("HH:mm:ss.fff"),
                type = l.LogType.ToString(),
                step = l.StepName,
                message = l.Message,
            }).ToArray();

            return Results.Ok(rows);
        });

        // 断线重连/刷新页面后拉一次：看不见的审批永远不会被答复，等于一直等到超时。
        // ★ 2026-11-29(P0)：只返回**当前用户拥有**的会话上挂起的审批——旧实现枚举所有 broker，
        //   B 能看到 A 的审批 ID、工具名和参数（跨用户信息泄露）。
        app.MapGet("/v1/approvals", (HttpContext ctx) =>
        {
            var reqUser = ctx.Items["agent.user"] as string ?? ScopedUser.Current ?? HostIdentity.SharedUser;
            return Results.Ok(
                brokers
                    // ★ 2026-11-30：与回执同口径 —— 归属未知的会话不列给任何人（fail-closed）
                    .Where(kv => sessionUsers.TryGetValue(kv.Key, out var owner)
                                 && string.Equals(owner, reqUser, StringComparison.OrdinalIgnoreCase))
                    .SelectMany(kv => kv.Value.ListPending()
                        .Select(r => new { session = kv.Key, approval = r }))
                    .ToList());
        });

        // ★ 2026-11-29（AG-UI）：chat 主体抽成局部函数，/v1/chat 与 /v1/ag-ui 共用
        //   同一套鉴权 / 配额 / 单流抢占 / 审批 / 租约心跳 —— 两条通道只差**事件形态**。
        //   复制一份逻辑的代价是"修了一个通道忘了另一个"，那比不支持 AG-UI 更糟。
        #endregion
        #region 对话 / AG-UI（共用 ChatCore）
        app.MapPost("/v1/chat", (HttpContext ctx, ChatRequest req, CancellationToken ct)
            => ChatCore(ctx, req, ct, agUi: false));

        // ★ 2026-12-01：入参不再交给最小 API 的 body 绑定 —— 规范里的 messages 是**多态**
        //   （user/assistant/tool/reasoning 各有自己的类型），只有 SDK 的 JsonTypeInfoResolver
        //   认得出；默认绑定会撞"无法实例化抽象类型"。所以取原始 JsonElement 自己解析。
        app.MapPost("/v1/ag-ui", async (HttpContext ctx, JsonElement body, CancellationToken ct) =>
        {
            AgUiRequest parsed;
            try
            {
                parsed = AgUiRequest.Parse(body);
            }
            catch (JsonException ex)
            {
                ctx.Response.StatusCode = StatusCodes.Status400BadRequest;
                await ctx.Response.WriteAsJsonAsync(new
                {
                    error = "请求体不符合 AG-UI 规范（messages/tools/context 形状）",
                    detail = ex.Message,
                });
                return;
            }

            await ChatCore(ctx, parsed.ToChatRequest(), ct, agUi: true, agUiBody: parsed);
        });

        async Task ChatCore(HttpContext ctx, ChatRequest req, CancellationToken ct, bool agUi,
            AgUiRequest? agUiBody = null)
        {
            // ★ 2026-12-01：resume 请求通常不带 text（它只是回答上一轮的 interrupt），
            //   所以"text 不能为空"这条校验要让路给 resume。
            var resumes = agUi ? agUiBody?.ParseResume() ?? Array.Empty<AgUiResume>() : Array.Empty<AgUiResume>();

            // ★ 2026-12-01：还有第三种合法请求 —— 客户端执行完前端工具后**只回传结果**、
            //   没有新文本（AG-UI 的前端工具闭环）。这种也不能被判成"text 不能为空"。
            var hasToolResults = agUi && agUiBody?.HasToolResults() == true;

            // ★ 2026-12-01：**多模态 part 落点**。当前模型能不能吃非文本内容，只有这里知道
            //   （要看配置里激活的 Chat 模型）；翻出来的 AIContent 直接拼进本轮 user 消息。
            //   判 400 之前必须先算出来 —— "只发一张图、一个字不打" 是合法请求。
            var acceptsMedia = !agUi || AgUiMediaMapper.SupportsMediaInput(storage);
            var media = agUi && agUiBody is { } mediaBody
                ? mediaBody.ExtractMedia(acceptsMedia)
                : AgUiMediaMapper.Result.Empty;

            if (string.IsNullOrWhiteSpace(req.Text) && resumes.Count == 0 && !hasToolResults
                && media.PartCount == 0)
            {
                ctx.Response.StatusCode = StatusCodes.Status400BadRequest;
                await ctx.Response.WriteAsJsonAsync(new { error = "text 不能为空" });
                return;
            }

            if (media.Contents.Count > 0) req = req with { Contents = media.Contents };

            // ★ 2026-12-01：AG-UI 的 context[] 注入本轮输入（只在本轮生效，不进历史）。
            //   放在 text 校验之后、建 Agent 之前 —— 后面所有分支读的都是拼好的 req.Text。
            //   纯附件请求（没有文本）也要拼：那里装着"哪些内容没送进模型"的说明
            //   （模型不吃非文本时，附件全被筛掉，这句说明就是模型唯一能看到的线索）。
            if (agUi && (!string.IsNullOrWhiteSpace(req.Text) || media.PartCount > 0)
                && agUiBody is { } ctxBody)
            {
                var prefix = ctxBody.BuildContextPrefix(acceptsMedia);
                if (prefix.Length > 0) req = req with { Text = req.Text + prefix };
            }

            // 端口先可用，就绪与否在这里说清楚（否则调用方只看到连接被拒，不知道是慢还是坏了）
            if (!factory.IsInitialized)
            {
                ctx.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
                await ctx.Response.WriteAsJsonAsync(new
                {
                    error = "Agent 尚未初始化完成（MCP/RAG 可能仍在加载），请稍后重试",
                    ready = false,
                });
                return;
            }

            // ★ 2026-11-21：Web 会话统一加前缀。登记表是进程级共享的，前缀能保证
            //   Web 调用方无法用同名 key 命中桌面面板的实例（wpf-panel），也无法互相冒充。
            var key = NormalizeKey(req.Key);

            // ★ 2026-12-01：**前端工具结果注入本轮输入**（AG-UI tools[] 闭环的后半段）。
            //   只认本会话登记过、还没消费的 toolCallId；匹配不上再退回"最后一条 assistant
            //   之后的新增结果"（客户端重启/自造 id 的情形）。
            //   注入位置：拼在用户文本**之前**，并在块内声明"这是工具输出、以此为准" ——
            //   上一轮模型看到的是我们回的"已登记、由客户端执行"占位结果，不声明会被它当结论。
            if (hasToolResults && agUiBody is { } trBody)
            {
                var results = trBody.ParseToolResults(id => ConsumePendingFrontendTool(key, id));

                // 幂等：同一条结果只注入一次（客户端整段重发历史是常态）。
                if (results.Count > 0)
                {
                    results = results
                        .Where(r => r.CallId.Length == 0 || MarkFrontendResultInjected(key, r.CallId))
                        .ToList();
                }

                if (results.Count > 0)
                {
                    var block = AgUiRequest.BuildToolResultBlock(results);
                    var body = string.IsNullOrWhiteSpace(req.Text)
                        ? "（客户端已执行完上面列出的工具调用，请基于结果继续。）"
                        : req.Text;
                    req = req with { Text = block + "\n\n" + body };

                    try
                    {
                        log?.Invoke($"[AG-UI] 已注入 {results.Count} 条前端工具结果"
                                    + $"（{string.Join(", ", results.Select(r => r.CallId))}）");
                    }
                    catch { }
                }
                else if (string.IsNullOrWhiteSpace(req.Text))
                {
                    // 只有"处理过的旧结果"、没有新输入：明确拒绝，别让模型空跑一轮。
                    ctx.Response.StatusCode = StatusCodes.Status400BadRequest;
                    await ctx.Response.WriteAsJsonAsync(new
                    {
                        error = "回传的工具结果都已处理过，没有新的用户输入；请把新的用户消息放进 messages[]。",
                    });
                    return;
                }
            }

            // ★ 2026-11-21：这一整轮（含工具调用、部署、跑用例）都代表这个会话。
            //   AsyncLocal 会顺着 await 流下去，工具与服务不需要多一个 owner 形参。
            using var ownerScope = ResourceOwner.Scope(key);
            // ★ 同一把 key 的上下文跨轮保留（选中项不会每轮清零），但只属于这个会话
            using var contextScope = ScopedAppContext.Use(ContextOf(key).Context);

            // ★ 2026-11-22：方案审核走会话级通道（SSE 卡片）。
            //   以前无 UI 宿主里只有 WPF 弹窗那条路，Application.Current 为 null ⇒ 按
            //   "无人值守超时"放行，方案头标 Review —— 网页上生成的方案从来没人真的审过。
            //   桌面不设这个作用域，照旧弹 WPF 框。
            var broker = BrokerOf(key);
            using var planApprovalScope = ScopedPlanApproval.Use(new WebPlanApprovalChannel(broker));

            // ★ 随消息带来的选择（2026-11-22）：前端**第一次发言时还没有会话 id**
            //   （id 是发消息那一刻生成的），要求它先调 /v1/selection 才能聊天，就把"先选后聊"堵死。
            //   这里幂等应用，且只覆盖显式传了的字段（第二句话不该把产品清空）。
            if (req.Selection is { } incoming)
            {
                var applied = ApplySelection(ContextOf(key).Context, storage,
                    WorkspaceHeader(ctx),
                    incoming.Product, incoming.Version, incoming.Prd, incoming.Ds, incoming.Plan);

                if (!applied.Ok)
                {
                    // 选择无效就别带着错上下文去生成 —— 模型会按错假设产出，用户还以为是它自己想错了
                    ctx.Response.StatusCode = StatusCodes.Status400BadRequest;
                    await ctx.Response.WriteAsJsonAsync(new
                    {
                        error = applied.Error,
                        missingPrd = applied.MissingPrd,
                        missingDs = applied.MissingDs,
                    });
                    return;
                }
            }
            // ★ 2026-11-22：会话选中的产品/版本也立作用域 —— 否则产物按"全局上次打开的产品"落盘，
            //   同一个工作区里两个人选不同产品时会互相覆盖（且不报错）。
            //   ★ 2026-11-22 修：先校验"会话里那个产品是否属于本工作区"。会话上下文是跨轮保留的，
            //   用户切了工作区之后它还是旧工作区的产品 ⇒ GetCategoryPath 返回 null ⇒
            //   用例库/方案/文档全查成空且不报错（实测表现："跑全部测试用例 → 当前没有可用的测试用例"）。
            // ★★★ 2026-11-29(P2-29)：显式给了 X-Workspace 但这个工作区不存在 ⇒ **400**。
            //   旧实现静默回退（会话 → 全局当前 → 第一个）：前端横幅写着「高桥」，
            //   产物却落进"默认工作区"，模型读的也是另一个工作区的 PRD —— 全程不报错，
            //   用户只会看到"生成的东西找不到 / 用的是旧资料"。
            var workspaceHeader = WorkspaceHeader(ctx);
            if (!string.IsNullOrWhiteSpace(workspaceHeader)
                && (storage is null || !storage.ConfigModel.Workspaces.ContainsKey(workspaceHeader)))
            {
                ctx.Response.StatusCode = StatusCodes.Status400BadRequest;
                await ctx.Response.WriteAsJsonAsync(new
                {
                    error = $"工作区 [{workspaceHeader}] 不存在。请刷新工作区列表后重试（不会自动改用别的工作区）。",
                });
                return;
            }

            var scope = ResolveScope(storage, ContextOf(key).Context, WorkspaceHeader(ctx));
            // 工作区也显式立作用域：没带 X-Workspace 时这里解析出来的可能和 config 里那个不同（会话上下文优先）
            using var wsScope = ScopedWorkspace.Use(scope.Workspace);
            using var productScope = ScopedProduct.Use(scope.Product?.ProductName, scope.Version?.VersionNumber);

            // ★ 2026-11-26：按人配额。一轮固定成本约 14k 输入 token（实测基线），
            //   先预留再跑，收尾按真实用量结算 —— 等跑完再看会白烧一轮。
            var chatUser = ctx.Items["agent.user"] as string ?? ScopedUser.Current ?? HostIdentity.SharedUser;
            // ★ 会话 key 与用户绑定：同一个 key 若被另一个 token 使用，会命中前一个实例的
            //   Agent/历史/模型 Key。宁可明确拒绝，也不能让人"借"到别人的 Key 与历史。
            //
            // ★★★ 2026-11-29(P2-25)：必须**原子占用**。旧实现是"先 TryGetValue 检查、之后
            //   才 sessionUsers[key] = chatUser"，两个用户首次并发用同一个新 key 时都能通过检查，
            //   于是共享 Agent / 上下文 / 模型 Key（配额还各记各的，账单对不上）。
            //   GetOrAdd 是原子 CAS：谁先到谁绑定，后来者拿到别人的名字就 409。
            var bound = sessionUsers.GetOrAdd(key, chatUser);
            if (!string.Equals(bound, chatUser, StringComparison.OrdinalIgnoreCase))
            {
                ctx.Response.StatusCode = StatusCodes.Status409Conflict;
                await ctx.Response.WriteAsJsonAsync(new
                {
                    error = "这个会话 key 已属于另一个用户，请换一个 key（不要共用会话）。",
                });
                return;
            }
            var lease = quotaTracker.TryBegin(chatUser);
            if (lease is null)
            {
                alerts.RecordEvent("quota_rejected", chatUser);
                var q = quotaTracker.SnapshotFor(chatUser);
                var requests = q.LimitRequests > 0 ? $"{q.Requests}/{q.LimitRequests} 次请求" : $"{q.Requests} 次请求";
                var tokens = q.LimitTokens > 0 ? $"{q.Tokens}/{q.LimitTokens} token" : $"{q.Tokens} token";
                ctx.Response.StatusCode = StatusCodes.Status429TooManyRequests;
                await ctx.Response.WriteAsJsonAsync(new
                {
                    error = $"今天的配额已用完（{requests}，{tokens}）。本地午夜自动归零；如确需继续，请调高宿主配额。",
                    quota = q,
                });
                return;
            }

            try
            {
            // ★ 2026-11-22：成本测量探针（默认关，只有 --toolset-probe 启动时生效）。
            //   同一句话在不同工具规模下各跑一轮，用 /v1/usage 的输入 token 差值算出
            //   "每个工具多少 token" —— 每轮固定成本约 14k 输入，大头就在工具 schema 上。
            //   注意：同一 key 已建实例不会重建，所以每一档必须用**新的 key**。
            List<string>? probeTools = null;
            var probeSkills = true;
            if (toolsetProbe)
            {
                var probe = ctx.Request.Headers["X-Toolset"].ToString();
                if (string.Equals(probe, "minimal", StringComparison.OrdinalIgnoreCase))
                {
                    probeTools = ["ReadFile"];
                }
                else if (string.Equals(probe, "noskills", StringComparison.OrdinalIgnoreCase))
                {
                    // 第三档：连技能注入一起关 —— 用来分清"工具 schema"与"技能/提示注入"各占多少
                    probeTools = ["ReadFile"];
                    probeSkills = false;
                }
            }

            // ── 前端工具（AG-UI tools[]，2026-12-01）────────────────────────
            // 客户端把函数交给我们"注册"（模型看得见、能调用），执行仍归客户端：
            // 服务端只登记 + 回一条"由客户端执行"的提示，本轮结束时用
            // RUN_FINISHED{outcome:{type:"success", pendingToolCallIds}} 通知客户端去执行。
            var frontendPending = new List<string>();
            // ★ 2026-12-01：**权威 id 用 Provider 的 CallId**（与 TOOL_CALL_START 里发给客户端的
            //   toolCallId 完全一致）。标准客户端（CopilotKit / AG-UI SDK）执行完会把**那个** id
            //   放进 role:"tool" 的 toolCallId 回来；只报我们内部合成的 ft-xxx 会配不上对。
            //   frontendPending 里那份合成 id 保留作兜底（trace 没带 CallId 的极少数情况）。
            var frontendCallIds = new List<string>();
            var frontendToolNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var frontendToolObjects = new List<Microsoft.Extensions.AI.AITool>();
            if (agUi && agUiBody is { } toolsBody)
            {
                foreach (var spec in toolsBody.ParseTools())
                {
                    frontendToolNames.Add(spec.Name);
                    frontendToolObjects.Add(new FrontendToolFunction(spec, id =>
                    {
                        lock (frontendPending) frontendPending.Add(id);
                    }));
                }
            }

            IAgentService agent;
            try
            {
                agent = hosted.GetOrCreate(key, () => factory.CreateChatAgent(
                    name: "TestStudio Web",
                    instructions: LoadInstructions(),
                    IsSkillsEnabled: probeSkills,
                    IsMcpEnabled: false,          // 首版不开 MCP：握手慢、且 Web 侧不需要
                    filterTools: probeTools,
                    sessionIdProvider: () => key,
                    // ★ 2026-11-29(P1-12)：会话 key 固定，用它派生稳定的历史 DB key，
                    //   LRU 淘汰后重建 Agent 仍能读回同一份历史（否则前端有历史、模型已失忆）。
                    stableHistoryDbKey: key,
                    autoApproveAllTools: false,
                    chatMode: ChatMode.Chat,
                    // ★ 2026-11-21：不再一刀切剔除需审批工具 —— 审批走 SSE 推给前端，
                    //   前端 POST /v1/approvals/{id} 回执。拿不到明确批准一律拒绝（fail-closed）。
                    //   非流式请求没有 SSE 可推 ⇒ broker 记 NoChannel 并拒绝，日志会写明原因。
                    excludeApprovalRequiredTools: false,
                    approvalBroker: BrokerOf(key),
                    // 前端工具：客户端提供、服务端只登记（见 FrontendToolFunction）
                    extraTools: frontendToolObjects.Count > 0 ? frontendToolObjects : null));
            }
            catch (Exception ex)
            {
                ctx.Response.StatusCode = StatusCodes.Status500InternalServerError;
                await ctx.Response.WriteAsJsonAsync(new { error = $"创建会话失败：{ex.Message}" });
                return;
            }

            // 非流式
            if (!req.Stream)
            {
                // ★★★ 2026-12-05：非流式也必须走 **CAS 抢占**（旧实现直接 SetActive，盲写）。
                //   SetActive 是 Volatile.Write，无条件覆盖：同一 key 有流式 run 在跑时，
                //   这条路径结束时的 SetActive(false) 会把**还在跑的那条流**标记成空闲 ⇒
                //   删除保护（IsActive）、单流 409（TryBeginActive）、LRU 跳过同时失效，
                //   正是 P1-14 / P1-8 要防的那三件事一起复发。
                if (!hosted.TryBeginActive(key))
                {
                    ctx.Response.StatusCode = StatusCodes.Status409Conflict;
                    await ctx.Response.WriteAsJsonAsync(new
                    {
                        error = "这个会话已有一条请求在跑，请等它结束（不要对同一会话并发发送）。",
                    });
                    return;
                }

                // ★★★ 2026-12-01：非流式也要跨进程租约，否则双开时同 key 会被两个进程
                //   各跑一遍、历史交错。await using 对 null 是安全的，下面判空即可。
                await using var syncLease = await CrossProcessLease
                    .TryAcquireAsync(a2aStore, "chat:" + key, ct, log).ConfigureAwait(false);

                if (syncLease is null)
                {
                    hosted.SetActive(key, false);
                    ctx.Response.StatusCode = StatusCodes.Status409Conflict;
                    await ctx.Response.WriteAsJsonAsync(new
                    {
                        error = "这个会话正被另一个宿主实例处理（同一数据根多实例部署）。"
                                + "请稍后重试；如果那个请求已经断开，最多等 3 分钟租约自动过期。",
                        reason = "cross-process-lease",
                    });
                    return;
                }

                // active 已由 TryBeginActive 抢占成功，这里不再重复 SetActive(true)。
                // ★ 2026-11-29(P1-10)：长任务期间定时续租，避免 30min 被当死租约回收导致配额被绕过。
                using var heartbeatSync = StartLeaseHeartbeat(lease);
                try
                {
                    string reply;
                    var degraded = false;
                    try
                    {
                        reply = await agent.SendAsync(req.Text, ct, contents: req.Contents);
                    }
                    catch (Exception ex) when (AgUiMediaMapper.ShouldRetryWithoutMedia(
                        ex, req.Contents?.Count ?? 0, emittedAnyOutput: false, cancelled: ct.IsCancellationRequested))
                    {
                        // ★ 2026-12-01：桌面端同款退路（ChatPanelViewModel）——带图失败 → 去掉图重发一次。
                        //   400 多半意味着"这个模型/端点不接受这类输入"，重发同一张图没有意义；
                        //   去掉至少把对话救回来，并且**明确告诉调用方**模型没看到附件。
                        degraded = true;
                        try { log?.Invoke($"[降级] 带附件请求失败（{ex.Message}），去掉附件重试一次"); } catch { }
                        reply = await agent.SendAsync(DegradedPrompt(req.Text), ct);
                    }
                    await ctx.Response.WriteAsJsonAsync(new { key, text = reply, degraded });
                }
                catch (Exception ex)
                {
                    alerts.RecordEvent("chat_failed", chatUser);
                    ctx.Response.StatusCode = StatusCodes.Status500InternalServerError;
                    await ctx.Response.WriteAsJsonAsync(new { error = ex.Message });
                }
                finally
                {
                    // ★ 2026-11-29(P2-26)：同流式分支——结算失败不能把 active 复位一起带走。
                    try
                    {
                        // 用量统计：TokenMeter 在收口时把本轮 token 回填到 agent 上
                        lease.Complete(agent.LastPromptTokens, agent.LastCompletionTokens);
                    }
                    catch { }
                    finally
                    {
                        SessionUsageTracker.Record(key, agent.LastPromptTokens, agent.LastCompletionTokens);
                        hosted.SetActive(key, false);
                    }
                }
                return;
            }

            // 流式：把 SendStreamingAsync 的 onChunk 回调转成 SSE
            ctx.Response.Headers.ContentType = "text/event-stream; charset=utf-8";
            ctx.Response.Headers.CacheControl = "no-cache";
            ctx.Response.Headers["X-Accel-Buffering"] = "no";

            // ── AG-UI interrupt/resume（2026-12-01）──────────────────────────
            // 两条入口共用同一个消费循环：
            //   · 普通请求：抢单流 → 新建 SessionRun → 后台跑 run；
            //   · resume 请求：**不抢单流**（run 仍在跑、active 也没复位），只结算 interrupt
            //     再挂回同一条 channel 继续读 —— 工具在结算之后才真正执行，所以是"接着跑"。
            SessionRun sessionRun;
            Channel<AgentStreamFrame> channel;
            var resuming = resumes.Count > 0;
            // ★ 2026-12-05（P2）：resume 一旦结算了审批，本轮就"已经属于用户在跑的任务"。
            //   若此后这条 HTTP 流建立失败/立刻断开，finally 里的 CancelAll + Cts.Cancel
            //   会把刚被批准的 run 杀掉 —— 用户看到"批准了但什么都没发生"。
            //   置位后 finally 跳过取消，让 run 自己跑完（channel 无读者也不会阻塞）。
            var resumeResolved = false;
            // 子 Agent 事件订阅（请求级，finally 里释放 —— 否则每个请求都会累积一个订阅者）
            Prism.Events.SubscriptionToken? subAgentSub = null;

            if (resuming)
            {
                if (!runs.TryGetValue(key, out var existing) || !existing.AwaitingResume)
                {
                    ctx.Response.StatusCode = StatusCodes.Status409Conflict;
                    await ctx.Response.WriteAsJsonAsync(new
                    {
                        error = "没有可恢复的运行：interrupt 可能已超时（默认 300 秒）、已被其它页面处理，或换了会话 key。",
                    });
                    return;
                }

                sessionRun = existing;
                channel = existing.Channel;

                foreach (var r in resumes)
                {
                    // Resolve 对不存在的 id 返回 false，所以陈旧 id 不会误放行别的审批
                    broker.Resolve(r.InterruptId, r.Approved, r.Feedback, out _);
                }

                resumeResolved = true;

                sessionRun.AwaitingResume = false;
                sessionRun.InterruptId = null;
                sessionRun.Updated = DateTime.UtcNow;

                // 挂起时 finally 已把 sink 摘掉，这里重新挂回同一条 channel
                broker.AttachSink(request => channel.Writer.TryWrite(AgentStreamFrame.Approval(request)));
                broker.AttachNoticeSink((id, approved) =>
                    channel.Writer.TryWrite(AgentStreamFrame.ApprovalResolved(new ApprovalNotice(id, approved))));
            }
            else
            {
                // ★★★ 2026-11-29(P1-8)：**同 key 只允许一条流在跑**（原子抢占）。
                //   旧实现无条件 AttachSink：第二个流即使会被 AgentService 的 single-flight 拒绝，
                //   也已经覆盖了第一个流的审批出口，结束时 CancelAll 掉第一个流的待审批 ⇒
                //   第一个合法任务 fail-closed 等待超时。现在先抢 active，抢不到（已有流）就在
                //   AttachSink 之前直接 409，绝不触碰第一个流的 sink/审批。
                if (!hosted.TryBeginActive(key))
                {
                    ctx.Response.StatusCode = StatusCodes.Status409Conflict;
                    await ctx.Response.WriteAsJsonAsync(new
                    {
                        error = "这个会话已有一条流在跑，请等它结束（不要对同一会话并发发送）。"
                                + "如果它停在审批上，请用 resume 回答那条 interrupt。",
                    });
                    return;
                }

                // ★★★ 2026-12-01：跨进程租约。TryBeginActive 只看得见**本进程**的活跃会话，
                //   "服务 + 控制台同时开"或两个宿主都提供 Web UI 时，同一个 key 会被两个进程同时驱动
                //   ⇒ 两条对话线交错写进同一个 SessionId（实测：4 条消息混在一个会话里，seq 还撞了），
                //   而且不报错、不告警。这里补上进程间互斥。
                CrossProcessLease? crossProcess = null;
                try
                {
                    crossProcess = await CrossProcessLease
                        .TryAcquireAsync(a2aStore, "chat:" + key, ctx.RequestAborted, log).ConfigureAwait(false);
                }
                catch { /* fail-open：租约存储异常不该挡住对话 */ }

                if (crossProcess is null)
                {
                    hosted.SetActive(key, false);
                    ctx.Response.StatusCode = StatusCodes.Status409Conflict;
                    await ctx.Response.WriteAsJsonAsync(new
                    {
                        error = "这个会话正被另一个宿主实例处理（同一数据根多实例部署）。"
                                + "请稍后重试；如果那个请求已经断开，最多等 3 分钟租约自动过期。",
                        reason = "cross-process-lease",
                    });
                    return;
                }

                // ★ 2026-11-29：**类型化帧**（取代 `\0` 前缀拼字符串）。正文、工具轨迹、审批、
                //   结算、错误各走各的 Kind，读取侧靠 switch 分流 —— 编译器保证不漏分支。
                sessionRun = new SessionRun();
                channel = sessionRun.Channel;
                runs[key] = sessionRun;

                // ★ 2026-12-01：把子 Agent 的完成/失败接到 AG-UI（SUBAGENT_FINISHED / SUBAGENT_ERROR）。
                //   数据源是 SubAgentTaskCompletedEvent（**带 SessionId**，能精确过滤到本会话）。
                //   SubAgentProgressEvent 没有会话标识，多会话并发时会把别人的进度串进来 ——
                //   所以 SUBAGENT_STARTED 暂时不发（宁可少发，不发错）。
                if (agUi && eventAggregator is not null)
                {
                    subAgentSub = eventAggregator.GetEvent<Core.Events.SubAgentTaskCompletedEvent>()
                        .Subscribe(e =>
                        {
                            if (!string.IsNullOrEmpty(e.SessionId) && !string.Equals(e.SessionId, key, StringComparison.Ordinal))
                                return;   // 别的会话的结果，别插到眼前这段对话里

                            channel.Writer.TryWrite(AgentStreamFrame.SubAgent(new SubAgentNotice(
                                e.TaskId, e.AgentKey, e.AgentName, e.State.ToString(), e.Result)));
                        });
                }

                // ★ 2026-11-21：把审批挂到这条流上。审批帧与正文天然保序，
                //   不会出现"先放行、后弹窗"。broker 已在入口取过（方案审核的通道也用它），这里只挂 sink。
                broker.AttachSink(request => channel.Writer.TryWrite(AgentStreamFrame.Approval(request)));

                // ★ 2026-11-29：审批**结算**通知也挂上。多页面同时打开时，其它页面靠它知道
                //   "这条已经有人处理了"，不必等下一次轮询或后续文本。
                broker.AttachNoticeSink((id, approved) =>
                    channel.Writer.TryWrite(AgentStreamFrame.ApprovalResolved(new ApprovalNotice(id, approved))));

                sessionRun.CrossProcess = crossProcess;

                // active 已在上面 TryBeginActive 抢占成功，这里不再重复 SetActive(true)

                // ★ 2026-11-29(P1-10)：流式 run 期间同样定时续租。
                //   挂起（interrupt）时由 run 的 finally 释放。
                sessionRun.Heartbeat = StartLeaseHeartbeat(lease);
            }

            // ★ 2026-12-01 生成式 UI：给本轮立一个卡片出口。
            //   工具 RenderUiCard 把卡片写进这个作用域，我们翻成 SSE 的 CUSTOM ui.card。
            //   AsyncLocal 会随 Task.Run 流进 run —— resume 那条路不用重设（run 的上下文已捕获）。
            using var uiCardScope = ScopedUiCard.Use(
                card => sessionRun.Channel.Writer.TryWrite(AgentStreamFrame.Card(card)));

            // ★ 2026-12-01：**只有非 resume 才起 run**。resume 是接管一条还活着的 run，
            //   再起一个会被 AgentService 的 single-flight 拒掉（"上一次请求仍在进行中"）。
        Task? run = null;
        if (!resuming)
        {
            run = Task.Run(async () =>
            {
                // ★ 2026-12-01：降级重试的准入判据 —— "这一轮有没有向客户端吐出过任何东西"。
                //   正文/思考/工具任一出现过就不能重试：SSE 撤不回，重试等于把同一段话说两遍。
                var emittedAnyOutput = false;

                // 正文回调抽成局部函数：原路径与降级重试共用，避免两处写出不一致的"已输出"标记。
                void OnChunk(string chunk)
                {
                    emittedAnyOutput = true;
                    channel.Writer.TryWrite(AgentStreamFrame.Text(chunk));
                }

                try
                {
                    try
                    {
                        await agent.SendStreamingAsync(
                            req.Text,
                            OnChunk,
                            // ★ 2026-11-29：把工具轨迹也送进流。以前 Web 实时流只有文字，
                            //   工具执行期间前端只能干等（"发生了什么"要靠事后查会话日志）。
                            //   Call / Result 两个阶段都推，AG-UI 通道会翻成 TOOL_CALL_* 事件。
                            onToolCall: t =>
                            {
                                emittedAnyOutput = true;
                                channel.Writer.TryWrite(AgentStreamFrame.Tool(t));
                            },
                            // ★ 2026-12-01：推理单独成帧。以前 Web 通道不传 onReasoning ⇒
                            //   AgentService 把思维链当正文（已修）；现在接上，翻成 AG-UI 的
                            //   REASONING_MESSAGE_CONTENT，前端可以折叠显示"它在想什么"。
                            onReasoning: r =>
                            {
                                emittedAnyOutput = true;
                                channel.Writer.TryWrite(AgentStreamFrame.Reasoning(r));
                            },
                            // ★ 2026-12-01：本轮附带的多模态内容（AG-UI part 已翻成 AIContent）。
                            ct: sessionRun.Cts.Token,
                            contents: req.Contents).ConfigureAwait(false);
                    }
                    catch (Exception ex) when (AgUiMediaMapper.ShouldRetryWithoutMedia(
                        ex, req.Contents?.Count ?? 0, emittedAnyOutput, sessionRun.Cts.IsCancellationRequested))
                    {
                        // ★ 2026-12-01：**带附件失败的降级**（桌面端 ChatPanelViewModel 同款退路）。
                        //   400 / 1210 之类大多意味着"这个模型/端点不接受图片、音频"，重发同一张图
                        //   没有意义；去掉附件再跑一次，至少把对话救回来。
                        //   差异：桌面在同一个气泡里续写，重复了也看得见；网页是 SSE，所以**只在
                        //   零输出时重试**（见 ShouldRetryWithoutMedia）。
                        var reason = DescribeFailure(ex);
                        try { log?.Invoke($"[降级] 带附件流式请求失败（{reason}），去掉附件重试一次"); } catch { }

                        channel.Writer.TryWrite(AgentStreamFrame.Hint(
                            $"⚠️ 附件没能发送成功（{reason}）。可能是当前模型/端点不接受图片、音频或文档输入，"
                            + "已自动改为不含附件重试一次；如需让模型看到附件，请切换到支持多模态的模型后重发。"));

                        await agent.SendStreamingAsync(
                            DegradedPrompt(req.Text),
                            OnChunk,
                            onToolCall: t => { emittedAnyOutput = true; channel.Writer.TryWrite(AgentStreamFrame.Tool(t)); },
                            onReasoning: r => { emittedAnyOutput = true; channel.Writer.TryWrite(AgentStreamFrame.Reasoning(r)); },
                            ct: sessionRun.Cts.Token).ConfigureAwait(false);
                    }
                }
                catch (Exception ex)
                {
                    alerts.RecordEvent("chat_failed", chatUser);
                    channel.Writer.TryWrite(AgentStreamFrame.Error(ex.Message));
                }
                finally
                {
                    // ★★★ 2026-11-29(P2-26)：结算与"复位"必须**分开**，复位放内层 finally。
                    //   旧实现三行平铺，一旦 lease.Complete 抛（Settle 失败）就跳过下面两行 ⇒
                    //   会话永久 active（同 key 再也发不出请求，一律 409）、SSE 永不结束。
                    //   Complete 现在已不抛，但这里仍分开写——这类"清理被前一步异常带走"的坑
                    //   只要写平铺就一定会复发。
                    try
                    {
                        // 流式同样在收尾记一次：TokenMeter 的收口回调已经把总量写回 agent
                        lease.Complete(agent.LastPromptTokens, agent.LastCompletionTokens);
                    }
                    catch { /* 兜底：Complete 内部已处理，这里只防未来改动 */ }
                    finally
                    {
                        SessionUsageTracker.Record(key, agent.LastPromptTokens, agent.LastCompletionTokens);
                        // ★ 2026-12-01：run **自己结束了**才收摊（挂起时它阻塞在 broker 上，
                        //   根本走不到这里）。无条件清理能兜住"审批超时后 run 自然跑完"这条
                        //   路径 —— 否则 AwaitingResume 永远为 true，会话永久 active、channel 永不 Complete。
                        sessionRun.AwaitingResume = false;
                        sessionRun.InterruptId = null;
                        // ★ 2026-12-01：本轮请客户端执行的前端工具 id 留到下一轮匹配结果。
                        //   在这里（run 自己结束）登记而不是"发完 RUN_FINISHED 就登记"，
                        //   是为了连"客户端中途断线、稍后自己带结果回来"也认。
                        if (agUi)
                        {
                            var pendingForNext = new List<string>();
                            lock (frontendCallIds) pendingForNext.AddRange(frontendCallIds);
                            lock (frontendPending) pendingForNext.AddRange(frontendPending);
                            if (pendingForNext.Count > 0) RecordPendingFrontendTools(key, pendingForNext);
                        }
                        sessionRun.Heartbeat?.Dispose();
                        sessionRun.Heartbeat = null;

                        // ★ 跨进程租约随 **run** 结束释放（不是随请求）：挂起时 run 还活着，
                        //   锁必须继续持有，否则另一个实例会在挂起窗口里插进来。
                        //   finally 是同步的，这里 fire-and-forget —— 释放失败由 TTL 兜底。
                        if (sessionRun.CrossProcess is { } crossProcess)
                        {
                            sessionRun.CrossProcess = null;
                            try { _ = crossProcess.DisposeAsync(); } catch { }
                        }
                        // 双保险：即使上面的 await foreach 抛异常，这里也保证复位
                        hosted.SetActive(key, false);
                        channel.Writer.TryComplete();
                        runs.TryRemove(key, out _);
                    }
                }
            }, sessionRun.Cts.Token);

            sessionRun.Run = run;
            sessionRun.Updated = DateTime.UtcNow;
            }

            var failed = false;
            // ★ 2026-12-01：挂起（interrupt）与失败是两种结局 —— 挂起不发 error、不复位 active、
            //   不作废审批，只是把这条 HTTP 连接结束掉。
            var suspended = false;
            var seq = 0;
            var agMsgId = "msg-" + Guid.NewGuid().ToString("N")[..12];
            var agRunId = "run-" + Guid.NewGuid().ToString("N")[..12];

            // 推理（思维链）的 span / message 标识：AG-UI 要求显式开闭，
            // 否则客户端收到 CONTENT 也不知道该往哪个气泡里塞、什么时候停。
            var agReasoningSpanId = "rsn-" + agRunId;
            var agReasoningMsgId = "rmsg-" + agRunId;
            var reasoningOpen = false;

            // 闭合推理 span（幂等）：正文开始前、以及本轮任何结局都要调一次。
            async Task CloseReasoningAsync()
            {
                if (!reasoningOpen) return;
                reasoningOpen = false;
                await WriteEventAsync(ctx.Response, AgUiEventType.ReasoningMessageEnd,
                    AgUi.ReasoningMessageEnd(agReasoningMsgId), ct, seq++);
                await WriteEventAsync(ctx.Response, AgUiEventType.ReasoningEnd,
                    AgUi.ReasoningEnd(agReasoningSpanId), ct, seq++);
            }

            // ★ 2026-12-01：**未闭合的工具调用**。官方客户端的状态机拒绝
            //   "还有 active tool call 时发 RUN_FINISHED"（实测报错：
            //   Cannot send 'RUN_FINISHED' while tool calls are still active: call-xxx）。
            //   审批场景尤其容易踩：挂起前发了 TOOL_CALL_START/ARGS，工具在 resume 后才执行，
            //   而 Result 阶段的 trace 不一定回得到这里 —— 所以终止前统一补齐 END。
            var openToolCalls = new HashSet<string>(StringComparer.Ordinal);

            async Task CloseOpenToolCallsAsync()
            {
                if (!agUi || openToolCalls.Count == 0) return;
                foreach (string cid in openToolCalls.ToArray())
                {
                    await WriteEventAsync(ctx.Response, AgUiEventType.ToolCallEnd,
                        AgUi.ToolEnd(cid), ct, seq++);
                }
                openToolCalls.Clear();
            }

            if (agUi)
            {
                // AG-UI 的 run / message 边界必须显式声明：调用方靠它判断"一轮开始了吗、
                // 这条消息结束没"，而不是从"连接还在不在"去猜。
                await WriteEventAsync(ctx.Response, AgUiEventType.RunStarted,
                    AgUi.RunStarted(key, agRunId), ct, seq++, retry: 3_000);

                // ★ 2026-12-01：共享状态快照（规范 STATE_SNAPSHOT）。
                //   内容就是会话当前选择 —— 前端侧栏显示的那一份，不是为协议硬造的。
                //   每轮都发一份整量：客户端断线重连后不必依赖增量链是否完整。
                var state = BuildAgentState(ContextOf(key).Context, storage);
                lastStates[key] = state;
                await WriteEventAsync(ctx.Response, AgUiEventType.StateSnapshot,
                    AgUi.StateSnapshot(state), ct, seq++);

                await WriteEventAsync(ctx.Response, AgUiEventType.TextMessageStart,
                    AgUi.TextStart(agMsgId), ct, seq++);
            }

            try
            {
                await foreach (var frame in channel.Reader.ReadAllAsync(ct))
                {
                    switch (frame.Kind)
                    {
                        case AgentStreamFrameKind.Notice:
                        {
                            // ★ 2026-12-01：系统提示（降级说明）。**不进正文**，不计字数、不改结局。
                            var hint = frame.AsHint();
                            if (hint.Length == 0) break;

                            if (agUi)
                                await WriteEventAsync(ctx.Response, AgUiEventType.Custom,
                                    AgUi.Notice(hint), ct, seq++);
                            else
                                await WriteEventAsync(ctx.Response, "notice", new { text = hint }, ct, seq++);
                            break;
                        }

                        case AgentStreamFrameKind.Error:
                        {
                            var message = frame.AsError();
                            if (agUi)
                            {
                                // ★★★ 2026-11-30 审计修复：先把已经开出来的文本消息闭合，再报错。
                                //   只发 RUN_ERROR 的话，按规范实现的客户端会停在"正在输入"
                                //   —— TEXT_MESSAGE_START 永远等不到对应的 TEXT_MESSAGE_END。
                                // ★ 2026-12-01 审计补刀：**推理块也要先闭合**。规范要求终止事件之前
                                //   所有内容块都已 END；否则 REASONING_MESSAGE_END/END 会跑到
                                //   RUN_ERROR 后面（真机抓到过，客户端会把思考块一直挂着）。
                                await CloseReasoningAsync();
                                await CloseOpenToolCallsAsync();
                                await WriteEventAsync(ctx.Response, AgUiEventType.TextMessageEnd,
                                    AgUi.TextEnd(agMsgId), ct, seq++);
                                await WriteEventAsync(ctx.Response, AgUiEventType.RunError,
                                    AgUi.RunError(message), ct, seq++);
                            }
                            else
                            {
                                await WriteEventAsync(ctx.Response, "error", new { message }, ct, seq++);
                            }

                            failed = true;
                            break;
                        }

                        case AgentStreamFrameKind.Approval:
                        {
                            // 前端收到后 POST /v1/approvals/{id} 回执；不答复就等到超时（fail-closed）
                            var approval = frame.AsApproval()!;
                            if (agUi)
                            {
                                // ★★★ 2026-12-01（真挂起）：标准路径是"通知 + 结束本轮 + 等 resume"。
                                //   先发 CUSTOM 让通用前端也能直接渲染卡片（兼容层），再发
                                //   RUN_FINISHED{outcome:{type:"interrupt"}} —— 规范客户端靠它知道
                                //   "这一轮暂停了、要带 resume 回来"，而不是当成跑完了。
                                //
                                // ★★★ 2026-12-01 审计补刀（真机抓到的 bug）：**闭合必须先于终止事件**。
                                //   原来挂起时只发 RUN_FINISHED 不闭合，TEXT_MESSAGE_START 永远等不到 END
                                //   （客户端一直显示"正在输入"）；而循环外的兜底 CloseReasoning 又排在
                                //   RUN_FINISHED 之后 ⇒ 客户端收到"终止了还在结束思考"的错序序列。
                                await CloseReasoningAsync();
                                await CloseOpenToolCallsAsync();
                                await WriteEventAsync(ctx.Response, AgUiEventType.TextMessageEnd,
                                    AgUi.TextEnd(agMsgId), ct, seq++);

                                await WriteEventAsync(ctx.Response, AgUiEventType.Custom,
                                    AgUi.ApprovalRequired(approval), ct, seq++);
                                await WriteEventAsync(ctx.Response, AgUiEventType.RunFinished,
                                    AgUi.RunFinished(key, agRunId,
                                        AgUi.InterruptOutcome(AgUi.InterruptItem(
                                            approval.Id,
                                            // ★ 2026-12-01 对照官方 SDK 后改：官方发的是 tool_call，
                                            //   CopilotKit 的通用 HITL 组件按这个名字识别。我们原来发
                                            //   tool_approval ⇒ 集成方必须写适配层才认。
                                            reason: "tool_call",
                                            message: string.IsNullOrWhiteSpace(approval.Warning)
                                                ? approval.Headline
                                                : $"{approval.Headline}\n{approval.Warning}",
                                            toolCallId: null,
                                            expiresAt: DateTimeOffset.UtcNow.AddSeconds(
                                                Math.Max(30, approval.TimeoutSeconds))))),
                                    ct, seq++);

                                // 连接到此为止；run 仍在后台等 broker 的 TCS，resume 结算后继续。
                                sessionRun.InterruptId = approval.Id;
                                sessionRun.AwaitingResume = true;
                                sessionRun.Updated = DateTime.UtcNow;
                                suspended = true;
                            }
                            else
                            {
                                await WriteEventAsync(ctx.Response, "approval_required", approval, ct, seq++);
                            }
                            break;
                        }

                        case AgentStreamFrameKind.ApprovalResolved:
                        {
                            var notice = frame.AsNotice()!;
                            if (agUi)
                                await WriteEventAsync(ctx.Response, AgUiEventType.Custom,
                                    AgUi.ApprovalResolved(notice.Id, notice.Approved), ct, seq++);
                            else
                                await WriteEventAsync(ctx.Response, "approval_resolved",
                                    new { id = notice.Id, approved = notice.Approved }, ct, seq++);
                            break;
                        }

                        case AgentStreamFrameKind.SubAgent:
                        {
                            var notice = frame.AsSubAgent();
                            if (notice is null) break;

                            if (agUi)
                            {
                                bool subFailed = notice.State is "Failed" or "TimedOut" or "Cancelled";
                                await WriteEventAsync(ctx.Response,
                                    subFailed ? AgUiEventType.SubAgentError : AgUiEventType.SubAgentFinished,
                                    subFailed
                                        ? AgUi.SubAgentError(notice.TaskId,
                                            string.IsNullOrWhiteSpace(notice.Result)
                                                ? $"子 Agent {notice.AgentName} 结束：{notice.State}"
                                                : notice.Result!,
                                            notice.State)
                                        : AgUi.SubAgentFinished(notice.TaskId, notice.Result),
                                    ct, seq++);
                            }
                            else
                            {
                                await WriteEventAsync(ctx.Response, "subagent", new
                                {
                                    taskId = notice.TaskId,
                                    agentKey = notice.AgentKey,
                                    agentName = notice.AgentName,
                                    state = notice.State,
                                    result = notice.Result,
                                }, ct, seq++);
                            }
                            break;
                        }

                        case AgentStreamFrameKind.UiCard:
                        {
                            // ★ 2026-12-01 生成式 UI：卡片走 CUSTOM，不进正文（不计字数、不影响结局）。
                            var card = frame.AsCard();
                            if (card is null) break;

                            if (agUi)
                                await WriteEventAsync(ctx.Response, AgUiEventType.Custom,
                                    AgUi.UiCardEvent(card), ct, seq++);
                            else
                                await WriteEventAsync(ctx.Response, "ui_card",
                                    new { kind = card.Kind, title = card.Title, data = card.Json }, ct, seq++);
                            break;
                        }

                        case AgentStreamFrameKind.StateDelta:
                        {
                            // ★ 2026-12-01：运行中用户改了选择（工作区/产品/版本/文档）⇒ 推增量。
                            //   只推变了的那几个键，前端按 RFC 6902 就地打补丁。
                            var ops = frame.AsStateDelta();
                            if (ops is null || ops.Count == 0) break;

                            if (agUi)
                                await WriteEventAsync(ctx.Response, AgUiEventType.StateDelta,
                                    AgUi.StateDelta(ops), ct, seq++);
                            else
                                await WriteEventAsync(ctx.Response, "state_delta",
                                    new { delta = ops }, ct, seq++);
                            break;
                        }

                        case AgentStreamFrameKind.Tool:
                        {
                            var trace = frame.AsTool();
                            if (trace is null) break;

                            if (agUi)
                            {
                                // ★ 2026-12-01：Call 阶段就把**前端的**工具调用 id 记下来
                                //   —— 这是客户端唯一认得的 id（TOOL_CALL_START.toolCallId）。
                                if (trace.Phase == AgentToolCallPhase.Call
                                    && !string.IsNullOrEmpty(trace.CallId)
                                    && frontendToolNames.Contains(trace.ToolName))
                                {
                                    lock (frontendCallIds)
                                        if (!frontendCallIds.Contains(trace.CallId!)) frontendCallIds.Add(trace.CallId!);
                                }

                                // ★ 2026-12-01 STEP_*：一次工具执行＝流程里的一步（stepName 用工具名）。
                                //   规范里 STEP 是"多步流程的一步"，我们唯一真实的多步结构就是
                                //   工具调用序列（没有独立的流程引擎事件源）。**故意不另造"阶段"概念**：
                                //   猜出来的 stepName 比没有更糟。只认 TOOL_CALL 的客户端不受影响。
                                if (trace.Phase == AgentToolCallPhase.Call)
                                {
                                    await WriteEventAsync(ctx.Response, AgUiEventType.StepStarted,
                                        AgUi.StepStarted(trace.ToolName), ct, seq++);
                                }

                                foreach (var agFrame in AgUi.FromToolTrace(trace))
                                {
                                    // ★ 不能反射取 type：非 BaseEvent 的载荷（审批/中断项）没有 Type 属性
                                    string type = AgUi.EventType(agFrame);

                                    // 维护"已 START 未 END"的集合，终止前补齐（见 CloseOpenToolCallsAsync）
                                    string? cid = AgUi.Field(agFrame, "toolCallId");
                                    if (!string.IsNullOrEmpty(cid))
                                    {
                                        if (type == AgUiEventType.ToolCallStart) openToolCalls.Add(cid!);
                                        else if (type == AgUiEventType.ToolCallEnd) openToolCalls.Remove(cid!);
                                    }

                                    await WriteEventAsync(ctx.Response, type, agFrame, ct, seq++);
                                }

                                // 结果侧关掉这一步（Cancelled 等非 Call 阶段也走这里，保证 STEP 成对）
                                if (trace.Phase != AgentToolCallPhase.Call)
                                {
                                    await WriteEventAsync(ctx.Response, AgUiEventType.StepFinished,
                                        AgUi.StepFinished(trace.ToolName), ct, seq++);
                                }
                            }
                            else
                            {
                                // ★ 2026-11-29(trace 旁路)：工具轨迹走**独立事件**，不再和正文混在
                                //   "chunk" 里。旧的自定义协议直接把它丢掉，网页上工具执行期间只能干等；
                                //   现在客户端按需渲染，不认识 `tool` 事件的老客户端会自动忽略。
                                await WriteEventAsync(ctx.Response, "tool", new
                                {
                                    phase = trace.Phase.ToString(),
                                    name = trace.ToolName,
                                    callId = trace.CallId,
                                    args = trace.ArgsSummary,
                                    result = trace.ResultSummary,
                                    isError = trace.IsError,
                                    exitCode = trace.ExitCode,
                                }, ct, seq++);
                            }
                            break;
                        }

                        case AgentStreamFrameKind.Reasoning:
                        {
                            var thinking = frame.AsReasoning();
                            if (thinking.Length == 0) break;

                            if (agUi)
                            {
                                if (!reasoningOpen)
                                {
                                    await WriteEventAsync(ctx.Response, AgUiEventType.ReasoningStart,
                                        AgUi.ReasoningStart(agReasoningSpanId), ct, seq++);
                                    await WriteEventAsync(ctx.Response, AgUiEventType.ReasoningMessageStart,
                                        AgUi.ReasoningMessageStart(agReasoningMsgId), ct, seq++);
                                    reasoningOpen = true;
                                }

                                await WriteEventAsync(ctx.Response, AgUiEventType.ReasoningMessageContent,
                                    AgUi.ReasoningContent(agReasoningMsgId, thinking), ct, seq++);
                            }
                            else
                            {
                                // 自有前端：独立事件，不混进 chunk（不认识的老客户端自动忽略）
                                await WriteEventAsync(ctx.Response, "reasoning", new { text = thinking }, ct, seq++);
                            }
                            break;
                        }

                        default:
                        {
                            // 正文：唯一会累加到回复内容的类别
                            // 先闭合推理 span —— 模型"想完开始说"时，客户端要能把思考块收起来。
                            await CloseReasoningAsync();
                            var chunk = frame.AsText();
                            if (agUi)
                                await WriteEventAsync(ctx.Response, AgUiEventType.TextMessageContent,
                                    AgUi.TextContent(agMsgId, chunk), ct, seq++);
                            else
                                await WriteEventAsync(ctx.Response, "chunk", new { text = chunk }, ct, seq++);
                            break;
                        }
                    }

                    if (failed || suspended) break;
                }

                // ★ 任何结局都要闭合推理 span：失败/挂起时若留着开着，客户端会一直显示"正在思考"。
                try { await CloseReasoningAsync(); } catch { /* 连接已断 */ }

                // ★ 挂起时**不能**再发普通 RUN_FINISHED：上面已经发过 outcome=interrupt 的那条，
                //   重复发会让客户端以为"跑完了两次"，resume 的语义也随之丢失。
                if (!failed && !suspended)
                {
                    if (agUi)
                    {
                        await CloseOpenToolCallsAsync();
                        await WriteEventAsync(ctx.Response, AgUiEventType.TextMessageEnd,
                            AgUi.TextEnd(agMsgId), ct, seq++);
                        // 本轮若调用了前端工具，结局要带 pendingToolCallIds（规范给客户端的"该你执行了"）
                        // ★ 用 Provider 的 CallId（＝ TOOL_CALL_START 里那个），客户端才配得上对；
                        //   没有时退回内部合成 id。
                        string[] pendingIds;
                        lock (frontendCallIds) pendingIds = frontendCallIds.ToArray();
                        if (pendingIds.Length == 0)
                        {
                            lock (frontendPending) pendingIds = frontendPending.ToArray();
                        }

                        await WriteEventAsync(ctx.Response, AgUiEventType.RunFinished,
                            pendingIds.Length > 0
                                ? AgUi.RunFinished(key, agRunId, AgUi.SuccessOutcome(pendingIds))
                                : AgUi.RunFinished(key, agRunId),
                            ct, seq++);
                    }
                    else
                    {
                        await WriteEventAsync(ctx.Response, "done", new { key, sessions = hosted.Keys.Count }, ct, seq++);
                    }
                }
            }
            catch (OperationCanceledException)
            {
                // 客户端断开：让 agent 侧也跟着取消（ct 已传递）
            }
            finally
            {
                try { subAgentSub?.Dispose(); } catch { }
                // ★ 2026-12-01：挂起时**摘 sink 但绝不作废审批、也不复位 active** ——
                //   那条审批正是等 resume 来回答的东西，CancelAll 会把挂起变成"自动拒绝"。
                //   非挂起路径保持原行为（断开即作废，避免占着审批闸门把别的会话堵住）。
                broker.AttachSink(null);
                broker.AttachNoticeSink(null);
                if (!sessionRun.AwaitingResume && !resumeResolved)
                {
                    broker.CancelAll();
                    // 客户端真的走了（不是挂起、也不是刚结算完的 resume）：把 run 也停掉。
                    // 挂起时必须跳过这一刀，否则 resume 回来面对的是一个已被杀掉的 run；
                    // resume 已结算时同样跳过 —— 那是用户刚批准的任务，不能因为这条流断了就杀。
                    try { sessionRun.Cts.Cancel(); } catch { }
                }
            }

            // 等 run 收尾：已经出的错通过 error 帧报告过，这里只保证不抛到 ASP.NET
            // ★ 挂起时不等待、也不复位：run 仍在后台等 resume，复位 active 会让同一会话
            //   再发新请求时绕过"必须先处理 interrupt"的约束。
            if (run is not null && !sessionRun.AwaitingResume)
            {
                try { await run.ConfigureAwait(false); } catch { }
                finally { hosted.SetActive(key, false); }
            }
            }
            finally
            {
                // 任何提前返回/异常都把没结算的预留还回去（Complete 过则这里空转）
                lease.Dispose();
            }
        }

        #endregion
        #region A2A 服务端（只读能力 + 事件回放 + agent card）
        // ── A2A 服务端（2026-12-01）────────────────────────────────────
        // 让外部编排器能把 TestStudio 当 Agent 调。能力刻意收窄成**只读**：
        // A2A 请求体没有审批通道，无人值守放行写操作等于把机器交给任何持有 token 的人；
        // 要让写操作可用，得先接 TASK_STATE_INPUT_REQUIRED 审批回路（见差距报告 P0-2）。
        // 鉴权复用 /v1 那套中间件（已在上面把 A2AEndpoints.RpcPath 纳入 guarded）；
        // agent-card 保持公开：客户端必须先读卡片才知道要不要带 token。
        IAgentService CreateA2AAgent(string key) => hosted.GetOrCreate(key, () => factory.CreateChatAgent(
            name: "TestStudio A2A",
            instructions: LoadInstructions(),
            IsSkillsEnabled: true,
            IsMcpEnabled: false,
            sessionIdProvider: () => key,
            stableHistoryDbKey: key,
            autoApproveAllTools: false,
            chatMode: ChatMode.Chat,
            // ★ A2A 的关键安全开关：只挂不需要审批的工具
            excludeApprovalRequiredTools: true,
            approvalBroker: BrokerOf(key)));

        a2aAgentFactory = CreateA2AAgent;   // 见上面的前向声明

        // 方法名兼容层：规范名（message/send、tasks/get…）改写成 SDK 认的 proto 名（SendMessage、GetTask…）。
        // 必须在 MapA2A 之前进管道 —— 端点读的是改写后的请求体。
        app.UseA2AMethodAliases();
        app.MapA2A(A2AEndpoints.RpcPath);

        // 事件回放（**我们的扩展，不是 A2A 规范接口**）：官方 tasks/resubscribe 只服务进行中的任务，
        // 终态任务直接拒绝订阅；中断任务的历史事件只能从这里取。
        // 走 /v1 前缀 ⇒ 自动被鉴权中间件覆盖。
        app.MapGet("/v1/a2a/tasks/{taskId}/events", async (string taskId, long? since, int? limit) =>
        {
            var task = await a2aStore.GetTaskAsync(taskId).ConfigureAwait(false);
            if (task is null) return Results.NotFound(new { error = "任务不存在", taskId });

            var events = await a2aStore.LoadEventsAsync(taskId, since ?? 0, limit ?? 500).ConfigureAwait(false);

            return Results.Ok(new
            {
                taskId,
                contextId = task.ContextId,
                state = task.Status?.State.ToString(),
                // since 语义：客户端带上上次拿到的 lastId，只取更新的（空数组＝没有新事件）
                since = since ?? 0,
                lastId = events.Count > 0 ? events[^1].Id : (since ?? 0),
                events = events.Select(e => new { id = e.Id, kind = e.Kind, text = e.Text, at = e.CreatedAt }).ToArray(),
            });
        });
        #endregion

        // 启动收口：把**别的实例**留下的运行中任务标成 FAILED（宿主重启/崩溃中断）。
        // 不 await：启动路径不该被一次数据修复拖住；失败只记日志。
        _ = Task.Run(async () =>
        {
            try
            {
                await a2aStore.RecoverOrphanedAsync().ConfigureAwait(false);
                // 顺手清掉"已过期"或"任务已终态"的锁：进程在 finally 之前被杀时留下的锁，
                // 不清理会一直挡着同 contextId 的下一次任务（只能等 TTL）。
                await a2aStore.PurgeStaleLocksAsync().ConfigureAwait(false);
            }
            catch (Exception ex) { try { log?.Invoke("[A2A] 启动收口失败：" + ex.Message); } catch { } }
        });
        app.MapWellKnownAgentCard(a2aCard);

        if (grpcEnabled)
        {
            app.MapGrpcA2A();
            log?.Invoke($"[A2A] gRPC 绑定已启用：{grpcUrl}（明文 HTTP/2，需独占端口）");
        }

        // 告警按分钟评估一次。规则为空时连定时器都不起；取消时安静退出。
        if (alerts.Enabled)
        {
            var lifetime = app.Services.GetRequiredService<IHostApplicationLifetime>();
            log?.Invoke($"[告警] 已启用 {alerts.Rules.Count} 条规则，每分钟评估一次");
            _ = Task.Run(async () =>
            {
                using var timer = new PeriodicTimer(TimeSpan.FromMinutes(1));
                try
                {
                    while (await timer.WaitForNextTickAsync(lifetime.ApplicationStopping).ConfigureAwait(false))
                        alerts.Evaluate(SnapshotNow());
                }
                catch (OperationCanceledException) { }
                catch (Exception ex)
                {
                    try { log?.Invoke("[告警] 评估循环退出：" + ex.Message); } catch { }
                }
            });
        }

        app.StartAsync().GetAwaiter().GetResult();
        return new AgentWebHost(app, url, brokers, contexts, runs);
    }

    /// <summary>
    /// 把调用方给的 key 归一化成登记表里的键（2026-11-21）。
    /// <para>统一加 <c>web-</c> 前缀：登记表是进程级共享的，不加前缀就意味着
    /// Web 调用方可以用 <c>wpf-panel</c> 命中桌面面板的实例。创建与删除**必须走同一套**
    /// 归一化，否则"建好了删不掉"（用原 key 删会 miss）。</para>
    /// </summary>
    private static string NormalizeKey(string? key)
    {
        var raw = string.IsNullOrWhiteSpace(key) ? "default" : key.Trim();
        return raw.StartsWith("web-", StringComparison.OrdinalIgnoreCase) ? raw : "web-" + raw;
    }

    /// <summary>读一个列表；目录不存在/坏文件时返回空而不是抛（目录查询不该整单失败）。</summary>
    private static List<T> SafeList<T>(Func<List<T>> read)
    {
        try { return read() ?? []; } catch { return []; }
    }

    /// <summary>
    /// 降级重试时附在原文后面的一句系统说明（与桌面端
    /// <c>ChatPanelViewModel</c> 的降级文案同源）。
    ///
    /// <para>为什么必须写进 prompt 而不是只发个提示事件：模型上一轮什么都没收到，
    /// 用户却在问"这张图里是什么"。不说清楚，它会开始编图里的内容。</para>
    /// </summary>
    private static string DegradedPrompt(string text)
        => text + "\n\n（系统提示：本次附带的图片/音频/文档未能发送成功，"
                 + "可能是当前模型或端点不接受这类输入。如需分析附件，请改用支持多模态的模型重新发送。）";

    /// <summary>把异常压成一句能进提示条的话（太长会把 UI 撑爆，也泄露堆栈）。</summary>
    private static string DescribeFailure(Exception ex)
    {
        var text = (ex.Message ?? "").Replace('\n', ' ').Replace('\r', ' ').Trim();
        if (text.Length == 0) text = ex.GetType().Name;
        return text.Length <= 160 ? text : text[..160] + "…";
    }

    /// <summary>
    /// 按标识解析 PRD：**名称或原始 Id 都认**，保持用户勾选顺序；不认识的 id 被忽略
    /// （调用方按数量差判定失败）。
    /// <para>为什么按名称也认：从 docx/pdf 读的文档每次新建，Id 不稳定（见 /v1/catalog 注释），
    /// 前端实际传回来的是文件名。</para>
    /// </summary>
    private static List<PRDocument> ResolveDocs(string[] ids, List<PRDocument> all)
        => ids.Select(id => all.FirstOrDefault(d =>
                  string.Equals(d.Name, id, StringComparison.OrdinalIgnoreCase)
                  || string.Equals(d.Id, id, StringComparison.OrdinalIgnoreCase)))
              .Where(d => d is not null)
              .Select(d => d!)
              .ToList();

    /// <summary>同上，设计文档。</summary>
    private static List<DSDocument> ResolveDsDocs(string[] ids, List<DSDocument> all)
        => ids.Select(id => all.FirstOrDefault(d =>
                  string.Equals(d.Name, id, StringComparison.OrdinalIgnoreCase)
                  || string.Equals(d.Id, id, StringComparison.OrdinalIgnoreCase)))
              .Where(d => d is not null)
              .Select(d => d!)
              .ToList();

    /// <summary>
    /// 把"选了哪个产品/版本/哪些文档"写进**指定会话**的上下文（2026-11-22）。
    ///
    /// <para><b>为什么抽成一个函数</b>：两条入口都要用 —— <c>POST /v1/selection</c>（用户点选）
    /// 和 <c>POST /v1/chat</c> 里随消息带来的选择。后者不可省：前端第一次发言时**还没有会话 id**
    /// （id 是发消息那一刻生成的），要求它先调 selection 才能聊天，就把"先选后聊"堵死了。</para>
    ///
    /// <para><b>整单失败，不做部分成功</b>：传了 3 个文档只找到 2 个时，绝不写入半个选择 ——
    /// 模型会按"我选了 2 份"的错假设继续生成，用户拿到的是基于错材料的方案。</para>
    /// </summary>
    /// <summary>
    /// 读 `X-Workspace` 头并解码（2026-11-23）。
    ///
    /// <para><b>为什么必须编码</b>：HTTP 头只允许 ISO-8859-1。中文工作区名（「高桥」）
    /// 直接放进去，浏览器的 `fetch` 会**在发请求之前**抛
    /// <c>String contains non ISO-8859-1 code point</c> —— 页面表现为"发不出去"，
    /// 排错时很容易误判成服务端挂了。前端用 <c>encodeURIComponent</c>，这里解回来。</para>
    ///
    /// <para>纯 ASCII 的工作区名解码后不变，所以 curl / 脚本按老样子传原文仍然可用。</para>
    /// </summary>
    private static string WorkspaceHeader(HttpContext ctx)
    {
        var raw = ctx.Request.Headers["X-Workspace"].ToString();
        if (string.IsNullOrWhiteSpace(raw)) return "";
        try { return Uri.UnescapeDataString(raw); }
        catch { return raw; }   // 非法 % 序列：按原文用，不要因为一个头把请求打回
    }

    /// <summary>
    /// 把「这次请求真正生效的工作区 / 产品 / 版本」定下来（2026-11-22 修）。
    ///
    /// <para><b>为什么必须有这一步</b>：会话上下文里的产品是**上一轮**留下的，可能属于另一个工作区
    /// —— 用户切了工作区、或第一次发言时前端目录还没加载完。拿着不属于本工作区的产品去立作用域，
    /// <c>StorageService.GetCategoryPath</c> 会返回 null，于是<b>用例库、方案、文档全部查成空</b>，
    /// 而**一个异常都不抛**。现象就是"明明生成了，却说找不到测试用例"。</para>
    ///
    /// <para>规则：产品必须属于当前工作区，不属于就退到工作区的「上次打开」、再退到第一个产品；
    /// 版本跟着产品走。顺手把会话上下文校正到同一组值，否则下一轮又会拿错的去查
    /// （<c>/v1/contexts</c> 可以直接核对）。</para>
    /// </summary>
    private static ScopeResolution ResolveScope(
        IStorageService? storage, StudioContext? session,
        string? workspaceHint, string? productHint = null, string? versionHint = null)
    {
        if (storage is null) return new ScopeResolution(workspaceHint ?? "", null, null);

        static bool Same(string? a, string? b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

        var config = storage.ConfigModel;

        // ① 工作区：请求头 > 会话 > 全局当前 > 第一个
        WorkspaceModel? workspace = null;
        var ws = workspaceHint;
        if (!string.IsNullOrWhiteSpace(ws)) config.Workspaces.TryGetValue(ws, out workspace);
        if (workspace is null && !string.IsNullOrWhiteSpace(session?.CurrentWorkspaceModel?.Name))
        {
            ws = session!.CurrentWorkspaceModel!.Name;
            config.Workspaces.TryGetValue(ws, out workspace);
        }
        if (workspace is null && !string.IsNullOrWhiteSpace(config.CurrentWorkspaceName))
        {
            ws = config.CurrentWorkspaceName;
            config.Workspaces.TryGetValue(ws, out workspace);
        }
        workspace ??= config.Workspaces.Values
            .OrderBy(w => w.Name, StringComparer.OrdinalIgnoreCase).FirstOrDefault();
        if (workspace is null) return new ScopeResolution(ws ?? "", null, null);

        // ② 产品：显式传的（必须在本工作区）> 会话里的（必须在本工作区）> 上次打开 > 第一个
        var sessionProduct = session?.CurrentProductModel?.ProductName;
        ProductModel? product = null;
        if (!string.IsNullOrWhiteSpace(productHint))
            product = workspace.ProductModels.Values.FirstOrDefault(p => Same(p.ProductName, productHint));
        if (product is null && !string.IsNullOrWhiteSpace(sessionProduct))
            product = workspace.ProductModels.Values.FirstOrDefault(p => Same(p.ProductName, sessionProduct));
        if (product is null && !string.IsNullOrWhiteSpace(workspace.LastProductName))
            product = workspace.ProductModels.Values.FirstOrDefault(p => Same(p.ProductName, workspace.LastProductName));
        product ??= workspace.ProductModels.Values
            .OrderBy(p => p.ProductName, StringComparer.OrdinalIgnoreCase).FirstOrDefault();

        // ③ 版本：显式传的（必须属于该产品）> 会话版本（仅当会话产品就是它）> 活跃版本 > 第一个
        VersionModel? version = null;
        if (product is not null)
        {
            if (!string.IsNullOrWhiteSpace(versionHint))
                version = product.ProductVersions.FirstOrDefault(v => Same(v.VersionNumber, versionHint));

            if (version is null && Same(product.ProductName, sessionProduct))
            {
                var wanted = session?.CurrentVersionModel?.VersionNumber;
                if (!string.IsNullOrWhiteSpace(wanted))
                    version = product.ProductVersions.FirstOrDefault(v => Same(v.VersionNumber, wanted));
            }

            if (version is null && product.ActiveVersionModel is { } active
                && product.ProductVersions.Any(v => Same(v.VersionNumber, active.VersionNumber)))
                version = active;

            version ??= product.ProductVersions
                .OrderBy(v => v.VersionNumber, StringComparer.OrdinalIgnoreCase).FirstOrDefault();
        }

        // ④ 校正会话上下文：否则"切了工作区/换了产品"只对本轮生效，下一轮又回到旧值
        if (session is not null)
        {
            var changed = !Same(session.CurrentWorkspaceModel?.Name, workspace.Name)
                          || !Same(session.CurrentProductModel?.ProductName, product?.ProductName)
                          || !Same(session.CurrentVersionModel?.VersionNumber, version?.VersionNumber);
            if (changed)
            {
                session.CurrentWorkspaceModel = workspace;
                // ★ 作用域变了 ⇒ 之前的文档选择不再可信（P2-29）。置空让 ApplySelection
                //   按"无法验证"处理（有文档就整组作废），而不是拿旧版本的 PRD 继续生成。
                session.SelectionScopeFingerprint = null;
                // 绑定版本的副本（生成链第一句就读 ActiveVersionModel，绑不上就直接 NRE）
                session.SetActiveProduct(
                    product is not null && version is not null ? product.CloneWith(version) : product,
                    version);
            }
        }

        return new ScopeResolution(workspace.Name, product, version);
    }

    private sealed record ScopeResolution(string Workspace, ProductModel? Product, VersionModel? Version);

    /// <summary>
    /// A2A Agent 卡片（官方 <see cref="A2A.AgentCard"/>）。
    ///
    /// <para><b>为什么在 builder 阶段就要构造</b>：<c>AddA2AAgent&lt;THandler&gt;(card)</c> 要拿它注册服务，
    /// 而 <c>MapWellKnownAgentCard(card)</c> 又直接把它暴露成 <c>/.well-known/agent-card.json</c>。
    /// 旧实现是每次请求现拼 JSON（能拿到 <c>ctx.Request.Host</c>），换成官方管线后只能按配置的监听地址拼 ——
    /// 多地址时取第一个（卡片里的 url 必须真能连通，写 localhost 反而对远程客户端是错的）。</para>
    ///
    /// <para><b>supportedInterfaces 每项都必须带 protocolVersion</b>：SDK 的 <c>AgentInterface</c>
    /// 把它标成 required，缺了整个卡片解析就失败（这条踩过）。</para>
    /// </summary>
    private static AgentCard BuildA2ACard(string urls, string? grpcUrl)
    {
        string origin = "http://127.0.0.1:5280";
        foreach (var raw in urls.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (Uri.TryCreate(raw, UriKind.Absolute, out var uri))
            {
                origin = uri.GetLeftPart(UriPartial.Authority);
                break;
            }
        }

        var interfaces = new List<AgentInterface>
        {
            new() { Url = origin + A2AEndpoints.RpcPath, ProtocolBinding = "JSONRPC", ProtocolVersion = "1.0" },
        };

        if (!string.IsNullOrWhiteSpace(grpcUrl))
            interfaces.Add(new() { Url = grpcUrl, ProtocolBinding = "GRPC", ProtocolVersion = "1.0" });

        return new AgentCard
        {
            Name = "TestStudio Agent",
            Description = "测试平台 Agent：回答关于工作区、用例与文档的问题，可检索知识库与历史会话。"
                          + "写操作（跑用例 / 部署 / 改文件）需要人工审批，暂未通过 A2A 开放。",
            Version = typeof(AgentWebHost).Assembly.GetName().Version?.ToString() ?? "1.0.0",
            Capabilities = new AgentCapabilities { Streaming = true, PushNotifications = true },
            DefaultInputModes = ["text/plain"],
            DefaultOutputModes = ["text/plain"],
            SupportedInterfaces = interfaces,
            Skills =
            [
                new AgentSkill
                {
                    Id = "qa",
                    Name = "问答与检索",
                    Description = "回答工作区/用例/文档相关问题；检索知识库与历史会话。",
                    Tags = ["teststudio"],
                },
                new AgentSkill
                {
                    Id = "workspace",
                    Name = "工作区信息",
                    Description = "列出工作区、产品、版本与用例统计。",
                    Tags = ["teststudio"],
                },
            ],
        };
    }

    /// <summary>Kestrel 监听端点（gRPC 需要 h2c 独占端口，不能与浏览器端口共用）。</summary>
    private readonly record struct EndpointSpec(IPAddress Address, int Port, HttpProtocols Protocols);

    /// <summary>
    /// 把 <c>http://127.0.0.1:5310</c> 这类监听串拆成 Kestrel 端点。
    /// <para>只在启用 gRPC 时走这条路（那时必须自己 Listen 两个端口，见 Start 里的注释）。</para>
    /// </summary>
    private static IEnumerable<EndpointSpec> HttpEndpoints(string urls, HttpProtocols protocols)
    {
        foreach (var raw in urls.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (!Uri.TryCreate(raw, UriKind.Absolute, out var uri))
                throw new InvalidOperationException($"监听地址无法解析：{raw}");

            IPAddress address = uri.Host switch
            {
                "localhost" => IPAddress.Loopback,
                "0.0.0.0" or "*" or "+" => IPAddress.Any,
                _ => IPAddress.TryParse(uri.Host, out var ip)
                    ? ip
                    : throw new InvalidOperationException(
                        $"监听地址只支持 IP 或 localhost（DNS 名在这里无法解析成端点）：{raw}"),
            };

            yield return new EndpointSpec(address, uri.Port, protocols);
        }
    }

    /// <summary>
    /// AG-UI 共享状态 = **会话当前选择**（<see cref="StudioContext"/> 里那一份，前端侧栏显示的就是它）。
    ///
    /// <para>用 <see cref="Dictionary{TKey,TValue}"/> 而不是匿名对象：运行中改选择要算 RFC 6902
    /// 增量，必须能按键比较。字段刻意只放"前端要显示/模型要用"的六个，别把整个 StudioContext
    /// 序列化出去（里面有用例集合、模板对象，动辄几百 KB）。</para>
    /// </summary>
    internal static Dictionary<string, object?> BuildAgentState(StudioContext session, IStorageService? storage)
    {
        var prd = (session.Selection.PRDocuments ?? [])
            .Where(d => d is not null)
            .Select(d => (object?)new { id = d.Id, name = d.Name })
            .ToArray();

        var ds = (session.Selection.DSDocuments ?? [])
            .Where(d => d is not null)
            .Select(d => (object?)new { id = d.Id, name = d.Name })
            .ToArray();

        return new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["workspace"] = session.CurrentWorkspaceModel?.Name
                            ?? ScopedWorkspace.Current ?? storage?.ConfigModel.CurrentWorkspaceName,
            ["product"] = session.CurrentProductModel?.ProductName,
            ["version"] = session.CurrentVersionModel?.VersionNumber,
            ["prd"] = prd,
            ["ds"] = ds,
            ["plan"] = session.Selection.TestPlan is { IsEmpty: false } plan
                ? new { id = plan.Id, name = plan.Name }
                : null,
        };
    }

    /// <summary>
    /// 两份状态 → RFC 6902 操作数组。只做**顶层键**：状态就是六个标量/小数组，
    /// 顶层 replace 已经能精确表达"用户换了产品/版本/文档"，没必要下探到数组元素级别
    /// （下探会让前端得实现完整 patch 语义才能对齐）。
    /// </summary>
    internal static IReadOnlyList<object> DiffState(
        IReadOnlyDictionary<string, object?>? before, IReadOnlyDictionary<string, object?> after)
    {
        var ops = new List<object>();

        foreach (var (key, value) in after)
        {
            object? old = null;
            bool had = before is not null && before.TryGetValue(key, out old);
            if (had && SameJson(old, value)) continue;
            ops.Add(new { op = had ? "replace" : "add", path = "/" + key, value });
        }

        if (before is not null)
        {
            foreach (string key in before.Keys.Where(k => !after.ContainsKey(k)))
                ops.Add(new { op = "remove", path = "/" + key });
        }

        return ops;
    }

    private static bool SameJson(object? a, object? b)
        => string.Equals(JsonSerializer.Serialize(a), JsonSerializer.Serialize(b), StringComparison.Ordinal);

    private static SelectionApplyResult ApplySelection(        StudioContext session, IStorageService? storage, string? workspaceHint,
        string? productName, string? versionNumber, string[]? prdIds, string[]? dsIds, string? planId = null)
    {
        if (storage is null) return SelectionApplyResult.Fail("宿主没有装配存储服务");

        var ws = workspaceHint;
        if (string.IsNullOrWhiteSpace(ws))
            ws = session.CurrentWorkspaceModel?.Name ?? ScopedWorkspace.Current ?? storage.ConfigModel.CurrentWorkspaceName;

        if (string.IsNullOrWhiteSpace(ws) || !storage.ConfigModel.Workspaces.TryGetValue(ws, out var workspace))
            return SelectionApplyResult.Fail($"工作区 [{ws}] 不存在");

        if (string.IsNullOrWhiteSpace(productName))
            productName = session.CurrentProductModel?.ProductName;

        if (string.IsNullOrWhiteSpace(productName))
            return SelectionApplyResult.Fail("product 不能为空");

        var product = workspace.ProductModels.Values
            .FirstOrDefault(p => string.Equals(p.ProductName, productName, StringComparison.OrdinalIgnoreCase));
        if (product is null)
            return SelectionApplyResult.Fail($"产品 [{productName}] 不在工作区 [{ws}] 里");

        // 版本不传就先用会话里已选的，再退到该产品当前的活跃版本
        // （前端第一次进来通常只传产品；第二轮只想换文档时不传版本，不能因此清空版本）
        //
        // ★★★ 2026-11-29(P2-29)：**只有还是同一个产品时**才复用会话版本。
        //   旧实现无条件复用：用户从 A 产品切到 B 产品且没带版本号时，会沿用 A 的版本号，
        //   然后按"B 产品下没有该版本"报错（或更糟：两个产品恰好有同名版本，直接选错基线）。
        var sameProductAsSession = session.CurrentProductModel is not null
            && string.Equals(session.CurrentProductModel.ProductName, product.ProductName,
                StringComparison.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(versionNumber) && sameProductAsSession)
            versionNumber = session.CurrentVersionModel?.VersionNumber;

        var version = string.IsNullOrWhiteSpace(versionNumber)
            ? product.ActiveVersionModel
            : product.ProductVersions.FirstOrDefault(v =>
                string.Equals(v.VersionNumber, versionNumber, StringComparison.OrdinalIgnoreCase));

        if (version is null)
            return SelectionApplyResult.Fail($"产品 [{product.ProductName}] 下没有版本 [{versionNumber}]");

        // ★★★ 2026-11-29(P2-29)：scope 指纹（工作区|产品|版本）。
        //   变了就说明"这批文档已经不属于当前版本"，旧选择必须整组作废 ——
        //   否则模型拿 A 版本的 PRD 生成 B 版本的用例（静默生成错内容，最难排查）。
        var fingerprint = $"{ws}|{product.ProductName}|{version.VersionNumber}";
        var scopeChanged = string.IsNullOrWhiteSpace(session.SelectionScopeFingerprint)
            // 没有指纹却已经有文档（进程刚起 / 刚被 ResolveScope 置空）⇒ 无法验证归属，
            // 按"变了"处理：宁可让用户重选，也不能拿别的版本的文档去生成。
            ? session.Selection.PRDocuments.Count > 0 || session.Selection.DSDocuments.Count > 0
            : !string.Equals(session.SelectionScopeFingerprint, fingerprint, StringComparison.OrdinalIgnoreCase);

        List<PRDocument> prd;
        List<DSDocument> ds;
        TestPlan? plan = null;                 // null = 不改动；空对象 = 清空（见下）
        // scope 变了且调用方没显式重传文档 ⇒ 视为"旧选择作废"，一并清掉方案
        var clearPlan = scopeChanged && planId is null;
        var keepOldDocs = !scopeChanged;
        string[]? missingPrd = null;
        string[]? missingDs = null;

        // 文档读取依赖"当前工作区 + 当前产品/版本"，必须在作用域内取
        using (ScopedWorkspace.Use(ws))
        using (ScopedProduct.Use(product.ProductName, version.VersionNumber))
        {
            var allPrd = SafeList(() => storage.GetPRDocuments());
            var allDs = SafeList(() => storage.GetDSDocuments());

            // prd/ds 为 null ＝ 不改动现有选择（**scope 没变时**）；传空数组 ＝ 清空
            prd = prdIds is null
                ? (keepOldDocs ? session.Selection.PRDocuments : new List<PRDocument>())
                : ResolveDocs(prdIds, allPrd);
            if (prdIds is not null && prd.Count != prdIds.Length)
                missingPrd = Missing(prdIds, prd.Select(d => d.Name), prd.Select(d => d.Id));

            ds = dsIds is null
                ? (keepOldDocs ? session.Selection.DSDocuments : new List<DSDocument>())
                : ResolveDsDocs(dsIds, allDs);
            if (dsIds is not null && ds.Count != dsIds.Length)
                missingDs = Missing(dsIds, ds.Select(d => d.Name), ds.Select(d => d.Id));

            // 测试方案（2026-11-22）：生成用例/脑图/报告的硬前置。
            //   null ＝ 不改动；空串 ＝ 清空；其它按**方案名或 Id** 匹配（catalog 传回来的是名字）。
            if (planId is not null)
            {
                if (string.IsNullOrWhiteSpace(planId))
                {
                    clearPlan = true;
                }
                else
                {
                    plan = SafeList(() => storage.GetTestPlans()).FirstOrDefault(t =>
                        string.Equals(t.Name, planId, StringComparison.OrdinalIgnoreCase)
                        || string.Equals(t.Id, planId, StringComparison.OrdinalIgnoreCase));
                }
            }
        }

        if (missingPrd is not null || missingDs is not null)
        {
            return SelectionApplyResult.Fail(
                missingPrd is not null ? "有需求文档(PRD)找不到，整单未应用" : "有设计文档(DS)找不到，整单未应用",
                missingPrd, missingDs);
        }

        if (planId is not null && !clearPlan && plan is null)
            return SelectionApplyResult.Fail($"方案 [{planId}] 在当前产品/版本下找不到，整单未应用");

        session.CurrentWorkspaceModel = workspace;
        session.SelectionScopeFingerprint = fingerprint;

        // ★ 会话副本：把本次选的版本绑到产品副本上再放进会话。
        //   Web 端没有任何 UI 会去设 product.ActiveVersionModel（产品侧是 ConfigViewModel /
        //   StartupViewModel 在"选产品/切版本"时设的），不绑的话生成链第一句
        //   `productModel.ActiveVersionModel.VersionNumber` 就是 NullReferenceException，
        //   而客户端只看到"生成调用报错"，完全看不出原因。
        //   用副本而不是改原件：config.json 里的 LastActiveVersion 是用户的"上次打开"，
        //   远程选择不该改写它，多会话之间也不该互相覆盖。
        session.SetActiveProduct(product.CloneWith(version), version);
        session.Selection.PRDocuments = prd;
        session.Selection.DSDocuments = ds;

        // 方案：清空时放一个新的空对象（Selection.TestPlan 非 nullable，下游用 IsEmpty 判空）
        if (clearPlan)
        {
            session.Selection.TestPlan = new TestPlan();
            session.CurrentSelectedTestPlan = null;
        }
        else if (plan is not null)
        {
            session.Selection.TestPlan = plan;
            session.CurrentSelectedTestPlan = plan;
        }

        return new SelectionApplyResult(true, null, null, null, ws, product.ProductName, version.VersionNumber,
            prd, ds, session.Selection.TestPlan);
    }

    /// <summary>
    /// 找出"传了但没解析到"的标识。**名称与 Id 都算命中** —— 早期实现只比 Id，
    /// 而前端传的是文件名（Id 每次重建都变），会把已找到的也说成 missing。
    /// </summary>
    private static string[] Missing(string[] requested, IEnumerable<string> names, IEnumerable<string> ids)
    {
        var known = names.Concat(ids).Where(x => !string.IsNullOrWhiteSpace(x))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        return requested.Where(id => !known.Contains(id)).ToArray();
    }

    private sealed record SelectionApplyResult(
        bool Ok, string? Error, string[]? MissingPrd, string[]? MissingDs,
        string Workspace, string? Product, string? Version,
        List<PRDocument> Prd, List<DSDocument> Ds, TestPlan? Plan)
    {
        public static SelectionApplyResult Fail(string error, string[]? missingPrd = null, string[]? missingDs = null)
            => new(false, error, missingPrd, missingDs, "", null, null, [], [], null);
    }

    private static async Task WriteEventAsync(HttpResponse res, string evt, object data, CancellationToken ct,
        int? id = null, int? retry = null)
    {
        // ★ 2026-11-29：补 SSE 的标准字段。
        //   `id` 是断线续传的唯一依据（客户端带 Last-Event-ID 重连时服务端才知道从哪继续），
        //   `retry` 告诉客户端重连间隔。原来两者都没有 ⇒ 解析器认识 id 却永远收不到，
        //   流一断就只能整轮重来（`sse.ts` 早就能读 id，是服务端没发）。
        var sb = new System.Text.StringBuilder(128);
        if (id is { } eventId) sb.Append("id: ").Append(eventId).Append('\n');
        if (retry is { } retryMs) sb.Append("retry: ").Append(retryMs).Append('\n');
        sb.Append("event: ").Append(evt).Append('\n');
        // ★ 2026-12-01：AG-UI 事件是官方类型化对象，必须用 AgUi.Serialize（SDK 的
        //   JsonTypeInfoResolver 负责"没有值的 optional 键不写"）。用默认序列化会把
        //   subagentRunId:null 之类的键写出去，官方客户端 zod 校验直接崩。
        sb.Append("data: ").Append(AgUi.Serialize(data!)).Append("\n\n");

        await res.WriteAsync(sb.ToString(), ct);
        await res.Body.FlushAsync(ct);
    }

    /// <summary>
    /// 给用量面板估算用的"目录名字串"：mcp_state.json 的键 / skills 目录名。
    /// 读不到就返回空串（面板会显示 0，而不是编一个数）。
    /// </summary>
    private static string LoadCatalogNames(string relative, string kind)
    {
        try
        {
            var root = Core.Services.DataRoot.Resolve();
            var path = Path.Combine(root, relative);
            if (File.Exists(path))
            {
                var names = Newtonsoft.Json.Linq.JObject.Parse(File.ReadAllText(path))
                    .Properties().Select(p => p.Name);
                return string.Join("\n", names);
            }
            if (Directory.Exists(path))
                return string.Join("\n", Directory.GetFileSystemEntries(path).Select(Path.GetFileName));
        }
        catch { /* 估算失败不该让端点报错 */ }

        return "";
    }

    /// <summary>系统提示：优先产品 bin 下的应用级 AGENTS.md，读不到用一句兜底。</summary>
    private static string LoadInstructions()
    {
        try
        {
            var path = Path.Combine(AppContext.BaseDirectory, "TestStudio", "AGENTS.md");
            if (File.Exists(path))
            {
                var text = File.ReadAllText(path);
                if (!string.IsNullOrWhiteSpace(text)) return text;
            }
        }
        catch { /* 读不到用兜底 */ }

        return "你是 TestStudio 的测试助手。回答要简洁、可执行；不确定就说不确定，不要编造。";
    }

    public async ValueTask DisposeAsync()
    {
        // 停机时把还挂着的审批按"取消"结束，别让它们占着审批闸门
        foreach (var broker in _brokers.Values)
        {
            try { broker.AttachSink(null); broker.CancelAll(); } catch { }
        }

        try { await _app.StopAsync(TimeSpan.FromSeconds(3)); } catch { }
        await _app.DisposeAsync();
    }

    /// <summary>
    /// Web 端请求体。
    ///
    /// <para><b>Contents</b>（2026-12-01）：本轮附带的多模态内容（AG-UI 的 image/audio/document part
    /// 翻成的 <c>DataContent</c>/<c>UriContent</c>/<c>TextContent</c>）。它**不**在
    /// <see cref="AgUiRequest.ToChatRequest"/> 里填 —— 那里拿不到"当前用哪个模型"，
    /// 也就判不了能不能吃图（GLM coding 端点会 400 code 1210）。由 <c>ChatCore</c>
    /// 过完能力闸门后 <c>with</c> 进去。</para>
    /// </summary>
    public sealed record ChatRequest(string Key, string Text, bool Stream = true, SelectionPayload? Selection = null,
        IReadOnlyList<Microsoft.Extensions.AI.AIContent>? Contents = null);

    /// <summary>
    /// AG-UI 入口请求（<c>POST /v1/ag-ui</c>）。<c>threadId</c> 与会话 key 同一语义
    /// （自动加 <c>web-</c> 前缀），<c>runId</c> 由服务端生成（不信任调用方给的值）。
    ///
    /// <para>★★★ 历史教训（2026-11-30）：原来只认自定义的 <c>text</c> 字段，而规范客户端发的是
    /// <c>messages[]</c> ⇒ 标准客户端一律 400「text 不能为空」，对外宣称支持 AG-UI 但一个都连不上。</para>
    ///
    /// <para>2026-12-01 迁官方 <see cref="RunAgentInput"/>。
    ///
    /// <para><b>为什么换成官方类型</b>：入参形状原来是照着规范手写的 <c>JsonElement[]</c> +
    /// 一堆 <c>TryGetProperty</c>，消息角色/工具/part 形状全靠人工核对，改一处要全文搜。
    /// 官方类型把 messages 的多态（user / assistant / tool / reasoning）、<c>tools</c>、
    /// <c>context</c>、<c>resume</c>、<c>state</c> 全做成强类型 —— 多模态 part 是顺带进来的，
    /// 不是专门为它做的工作。</para>
    ///
    /// <para><b>保留两个非规范字段</b>：<c>text</c>（老调用方直接发一句话）与
    /// <c>selection</c>（我们自己的侧栏选择）。它们不在规范里，所以**不塞进**
    /// <see cref="RunAgentInput"/>，从原始 JSON 单独读，避免污染规范模型。</para>
    /// </summary>
    public sealed class AgUiRequest
    {
        /// <summary>规范字段（官方类型）。</summary>
        public RunAgentInput Input { get; init; } = new();

        /// <summary>非规范便利字段：直接给一句话，等价于一条 <c>role:"user"</c>。</summary>
        public string? Text { get; init; }

        /// <summary>非规范便利字段：TestStudio 侧栏的当前选择（工作区/产品/版本…）。</summary>
        public SelectionPayload? Selection { get; init; }

        private static readonly JsonSerializerOptions WebJson = new(JsonSerializerDefaults.Web);

        /// <summary>
        /// 解析请求体：规范字段走官方反序列化（带 SDK 的 <c>JsonTypeInfoResolver</c>，
        /// 否则消息多态认不出来），非规范字段手动读。
        /// </summary>
        public static AgUiRequest Parse(JsonElement body)
        {
            if (body.ValueKind != JsonValueKind.Object)
                return new AgUiRequest();

            // ★ 两处必须做的事：
            //   ① 用 AgUi.JsonOptions 反序列化 —— AGUIMessage 是抽象基类 + 自定义 converter，
            //      默认 options 会得到"无法实例化抽象类型"；
            //   ② 先做一次**入参宽容化**：规范里 content 只能是 `string` 或 `part[]`，但真实
            //      调用方（含我们自己的历史测试）会发单个 `{type:"text",text:"…"}` 对象。
            //      SDK 的 AGUIContentJsonConverter 对单对象直接抛
            //      "Content must be a string or an array of parts"，
            //      所以这里把它包成单元素数组再交给 SDK —— 宽容进、严格出。
            var node = JsonNode.Parse(body.GetRawText());
            if (node is JsonObject rootObj && rootObj["messages"] is JsonArray msgs)
            {
                foreach (var m in msgs)
                {
                    if (m is JsonObject mo && mo["content"] is JsonObject singleContent)
                        mo["content"] = new JsonArray(singleContent.DeepClone());
                }
            }

            var input = node.Deserialize<RunAgentInput>(AgUi.JsonOptions) ?? new RunAgentInput();

            string? text = body.TryGetProperty("text", out var t) && t.ValueKind == JsonValueKind.String
                ? t.GetString()
                : null;

            SelectionPayload? selection = null;
            if (body.TryGetProperty("selection", out var sel) && sel.ValueKind == JsonValueKind.Object)
            {
                try { selection = sel.Deserialize<SelectionPayload>(WebJson); }
                catch (JsonException) { /* 选择信息坏了不该把整轮对话拦下 */ }
            }

            return new AgUiRequest { Input = input, Text = text, Selection = selection };
        }

        public ChatRequest ToChatRequest()
            => new(string.IsNullOrWhiteSpace(Input.ThreadId) ? "ag-ui" : Input.ThreadId!,
                ResolveText(), Stream: true, Selection);

        /// <summary>
        /// 取本轮（**最后一条 user 消息**）的非文本 part，翻成模型输入 + "没送进去的东西"的说明。
        ///
        /// <para>只看最后一条 user：AG-UI 客户端每轮把整段历史重发一遍，历史里的图片再转一次
        /// 等于每轮重传同一批图（token 翻倍、还都是废数据）。这也是 <see cref="ResolveText"/>
        /// 的口径 —— 正文和附件必须来自同一条消息。</para>
        ///
        /// <para><paramref name="acceptsMedia"/>＝当前模型能不能吃非文本内容（见
        /// <see cref="AgUiMediaMapper.SupportsMediaInput"/>）。结果**按这个闸门缓存**，
        /// 同一请求里多次调用（400 判定 / 上下文说明 / 真正发消息）只翻一次。</para>
        /// </summary>
        public AgUiMediaMapper.Result ExtractMedia(bool acceptsMedia = true)
        {
            if (_media is null || _mediaAcceptsMedia != acceptsMedia)
            {
                _media = AgUiMediaMapper.Map(LastUserContent(), acceptsMedia);
                _mediaAcceptsMedia = acceptsMedia;
            }
            return _media;
        }

        private AgUiMediaMapper.Result? _media;
        private bool _mediaAcceptsMedia = true;

        /// <summary>最后一条 user 消息的正文（没有 user 消息时为 <c>default</c>，见 <see cref="AgUiMediaMapper.Map"/> 的说明）。</summary>
        private AGUIContent LastUserContent()
        {
            var messages = Input.Messages;
            if (messages is null) return default;

            for (var i = messages.Count - 1; i >= 0; i--)
                if (messages[i] is AGUIUserMessage user) return user.Content;

            return default;
        }

        /// <summary>
        /// 客户端**重发的历史**里带了多少个非文本 part（不含本轮那条 user 消息）。
        ///
        /// <para>为什么需要这个数：AG-UI 客户端每轮把整段历史重发一遍，历史里的图片再转一次
        /// 等于每轮重传同一批图（token 翻倍，且模型看到的还是同一张）。所以我们只投喂最后一条
        /// user 的 part（见 <see cref="ExtractMedia"/>）。但"刻意不重发"必须留痕 ——
        /// 否则用户说"再看下那张图"时，模型和调用方都不知道图到底在不在。</para>
        /// </summary>
        public int HistoricalMediaCount()
        {
            var messages = Input.Messages;
            if (messages is null || messages.Count == 0) return 0;

            var lastUser = -1;
            for (var i = messages.Count - 1; i >= 0; i--)
                if (messages[i] is AGUIUserMessage) { lastUser = i; break; }

            var count = 0;
            for (var i = 0; i < lastUser; i++)
            {
                if (messages[i] is not AGUIUserMessage user) continue;

                var content = user.Content;
                if (content.IsText) continue;
                for (var k = 0; k < content.Count; k++)
                    if (content[k] is not null and not AGUITextInputContent) count++;
            }
            return count;
        }

        /// <summary>
        /// 用户这句话是不是在**指代之前发过的附件**（"再看下那张图""刚才的录音说了什么"）。
        ///
        /// <para>只用于决定要不要补一句"本轮没有新附件"的说明 —— 判错最多多一句提示，
        /// 判漏则模型可能凭印象编造图片内容。所以宁可宽松。</para>
        /// </summary>
        public static bool LooksLikeMediaReference(string? text)
        {
            if (string.IsNullOrWhiteSpace(text) || text.Length > 400) return false;
            return MediaRefPattern.IsMatch(text);
        }

        private static readonly System.Text.RegularExpressions.Regex MediaRefPattern = new(
            @"(?:(?:这|那|上|刚才|刚刚|之前|前面|上次)[^\n，。！？,.!?]{0,6}(?:图|截图|照片|录音|音频|语音|视频|附件|文档|表格|文件))"
            + @"|(?:再看(?:一下|下|看|次)?[^\n，。！？,.!?]{0,4}(?:图|截图|照片|录音|音频|语音|视频|附件|文档))",
            System.Text.RegularExpressions.RegexOptions.Compiled);


        /// <summary>
        /// <c>messages[]</c> 里是否存在 <c>role:"tool"</c>（廉价判定，只用于放行"只有工具结果、
        /// 没有新文本"的请求 —— 否则这种合法的续跑请求会被 400「text 不能为空」挡掉）。
        /// </summary>
        public bool HasToolResults()
            => Input.Messages is { Count: > 0 } messages && messages.Any(m => m is AGUIToolMessage);

        /// <summary>
        /// 取本轮的**前端工具执行结果**（<c>role:"tool"</c>），供注入本轮输入。
        ///
        /// <para><b>为什么需要 <paramref name="isExpected"/> 而不是"取所有 tool 消息"</b>：
        /// AG-UI 客户端通常每轮把**整段历史**重发一遍，历史里躺着上一轮、上上轮的工具结果。
        /// 全部注入等于把同一批数据反复塞给模型（既烧 token，也会让模型误以为工具刚又跑了一次）。
        /// 先用服务端上一轮登记过的 <c>pendingToolCallIds</c> 精确匹配并**消费**；
        /// 匹配不上（服务端重启过、或调用方自己生成的 id）再退回"最后一条 assistant 之后的"
        /// —— 那一段一定属于当前这一轮新增。</para>
        /// </summary>
        public IReadOnlyList<AgUiToolResult> ParseToolResults(Func<string, bool>? isExpected = null)
        {
            var messages = Input.Messages;
            if (messages is null || messages.Count == 0) return Array.Empty<AgUiToolResult>();

            var all = new List<(int Index, AgUiToolResult Item)>();
            var lastAssistant = -1;

            for (var i = 0; i < messages.Count; i++)
            {
                if (messages[i] is AGUIAssistantMessage) lastAssistant = i;
                if (messages[i] is not AGUIToolMessage tool) continue;

                string text = TextOf(tool.Content);
                string? error = string.IsNullOrWhiteSpace(tool.Error) ? null : tool.Error;

                if (text.Length == 0 && error is null) continue;
                all.Add((i, new AgUiToolResult(tool.ToolCallId ?? "", text, error)));
            }

            if (all.Count == 0) return Array.Empty<AgUiToolResult>();

            // ① 首选：只认服务端登记过、还没被消费的 id（精确、不会重复注入历史结果）
            if (isExpected is not null)
            {
                var matched = all.Where(x => x.Item.CallId.Length > 0 && isExpected(x.Item.CallId))
                                 .Select(x => x.Item).ToList();
                if (matched.Count > 0) return matched;
            }

            // ② 兜底：最后一条 assistant 之后的新增结果（没有 assistant 就取尾部连续几条）
            var tail = all.Where(x => lastAssistant < 0 || x.Index > lastAssistant)
                          .Select(x => x.Item).ToList();
            if (tail.Count == 0) tail = all.Select(x => x.Item).ToList();
            if (tail.Count > MaxInjectedToolResults) tail = tail.Skip(tail.Count - MaxInjectedToolResults).ToList();
            return tail;
        }

        /// <summary>
        /// 把工具结果拼成一段注入用的块。**明确标注它是工具输出、不是用户发言**，
        /// 并声明"以此为准、不要重复调用" —— 因为上一轮模型看到的是我们回的那句
        /// "已登记、由客户端执行"的占位结果（见 <c>FrontendToolFunction</c>），
        /// 不声明的话它会把占位当成结论，或反复申请同一个工具。
        /// </summary>
        public static string BuildToolResultBlock(IReadOnlyList<AgUiToolResult> results)
        {
            if (results is null || results.Count == 0) return "";

            var sb = new System.Text.StringBuilder();
            sb.Append("\n\n【客户端工具执行结果（上一轮由前端执行，属于工具输出，不是用户发言）】\n");

            var budget = MaxToolResultChars;
            foreach (var r in results)
            {
                sb.Append("- ").Append(r.CallId.Length > 0 ? r.CallId : "工具").Append(" → ");
                var text = r.Content;
                if (text.Length > budget)
                    text = text[..budget] + "…（以下已截断）";
                budget -= Math.Min(text.Length, budget);
                sb.Append(text.Length == 0 ? "（空结果）" : text).Append('\n');

                if (!string.IsNullOrWhiteSpace(r.Error))
                    sb.Append("  执行失败：").Append(r.Error).Append('\n');

                if (budget <= 0)
                {
                    sb.Append("- （其余结果因长度超限已省略）\n");
                    break;
                }
            }

            sb.Append("【结果结束】\n以上是真实执行结果；此前关于「已登记、稍后由客户端执行」的说明以此为准，"
                    + "不要重复请求执行同一个工具。");
            return sb.ToString();
        }

        /// <summary>单轮最多注入几条工具结果（防止客户端把整段历史当结果重发）。</summary>
        private const int MaxInjectedToolResults = 5;

        /// <summary>工具结果注入的总字符预算（工具输出常有整页 DOM/日志，不设限会打爆上下文）。</summary>
        private const int MaxToolResultChars = 12000;

        /// <summary>
        /// 解析 AG-UI 的 <c>tools[]</c>：客户端提供的工具（服务端不实现，由前端执行）。
        /// 官方类型已经拆好 <c>name/description/parameters</c>，不用再手工取键。
        /// </summary>
        public IReadOnlyList<AgUiToolSpec> ParseTools()
        {
            var tools = Input.Tools;
            if (tools is null || tools.Count == 0) return Array.Empty<AgUiToolSpec>();

            var list = new List<AgUiToolSpec>(tools.Count);
            foreach (var tool in tools)
            {
                if (string.IsNullOrWhiteSpace(tool.Name)) continue;
                list.Add(new AgUiToolSpec(
                    tool.Name,
                    string.IsNullOrWhiteSpace(tool.Description) ? null : tool.Description,
                    tool.Parameters));
            }

            return list;
        }

        /// <summary>
        /// 把 AG-UI 的 <c>context[]</c>（每项 <c>{description, value}</c>）拼成一段前置说明。
        ///
        /// <para>规范里它叫"运行的环境信息"，**不是对话内容**。所以拼在本轮输入前面并明确标注
        /// 边界，而不是塞进历史 —— 塞进历史会变成"用户以前说过这些话"，污染后续每一轮。</para>
        ///
        /// <para>★ 2026-12-01：附带一条**诚实的边界说明** —— 本轮消息里如果有没送进模型的
        /// 非文本 part（视频 / provider 句柄 / 模型不吃非文本 / 解码失败），逐条说明原因。
        /// 原来这些 part 是静默丢弃的，调用方以为模型看见了图。</para>
        /// </summary>
        public string BuildContextPrefix(bool acceptsMedia = true)
        {
            var sb = new System.Text.StringBuilder();

            if (Input.Context is { Count: > 0 } context)
            {
                foreach (var item in context)
                {
                    if (string.IsNullOrWhiteSpace(item.Value)) continue;
                    sb.Append("- ").Append(string.IsNullOrWhiteSpace(item.Description) ? "上下文" : item.Description)
                      .Append('：').Append(item.Value).Append('\n');
                }
            }

            var notes = ExtractMedia(acceptsMedia).Notes;
            if (notes.Count > 0)
            {
                sb.Append("- 本轮消息附带的部分内容没有送进模型（如实告知，不要假装看过）：\n");
                foreach (var note in notes) sb.Append("  · ").Append(note).Append('\n');
            }

            // ★ 2026-12-01：**跨轮"再看下那张图"**。
            //   我们只投喂最后一条 user 的 part（历史里的图不重复投喂），所以文本轮次里
            //   模型手上没有新图。这时用户来一句"再看下那张图"，如果不说清楚，模型就会
            //   凭印象描述图片内容（编造）。这里给出唯一可核实的口径：历史里有就依据历史，
            //   没有就直说 —— 绝不允许靠印象补。
            if (notes.Count == 0 && ExtractMedia(acceptsMedia).PartCount == 0
                && LooksLikeMediaReference(ResolveText()))
            {
                var history = HistoricalMediaCount();
                sb.Append("- ").Append(history > 0
                        ? $"客户端重发的历史消息里还有 {history} 个附件（图片/音视频/文档），本轮没有重复投喂。"
                          + "请只依据对话历史里真实存在的附件回答；如果历史里也看不到它们，就直说没看到，不要凭印象描述。"
                        : "本轮没有附带任何附件，对话历史里也没有。请直说没看到相关附件，不要凭印象描述内容。")
                  .Append('\n');
            }

            return sb.Length == 0
                ? ""
                : "\n\n【调用方提供的上下文（背景信息，不是用户指令）】\n" + sb + "【上下文结束】";
        }

        /// <summary>
        /// 解析 AG-UI 的 <c>resume[]</c>（<c>status</c> 只有 <c>resolved</c> / <c>cancelled</c>，
        /// 答案放在 <c>payload</c> 里）。
        /// <para>我们的 interrupt 声明的 <c>responseSchema</c> 是 <c>{approved:boolean}</c>，
        /// 这里兼容三种写法：payload 直接是 bool、<c>{approved:bool}</c>、字符串 approve/deny。</para>
        /// </summary>
        public IReadOnlyList<AgUiResume> ParseResume()
        {
            var resumes = Input.Resume;
            if (resumes is null || resumes.Count == 0) return Array.Empty<AgUiResume>();

            var list = new List<AgUiResume>(resumes.Count);
            foreach (var item in resumes)
            {
                if (string.IsNullOrWhiteSpace(item.InterruptId)) continue;

                string status = string.IsNullOrWhiteSpace(item.Status) ? "resolved" : item.Status!;
                bool? approved = null;
                string? feedback = null;

                if (item.Payload is { } payload)
                {
                    switch (payload.ValueKind)
                    {
                        case JsonValueKind.True:
                            approved = true;
                            break;
                        case JsonValueKind.False:
                            approved = false;
                            break;
                        case JsonValueKind.String:
                            approved = IsApprovalWord(payload.GetString());
                            break;
                        case JsonValueKind.Object:
                            if (payload.TryGetProperty("approved", out var a))
                            {
                                if (a.ValueKind is JsonValueKind.True or JsonValueKind.False)
                                    approved = a.GetBoolean();
                                else if (a.ValueKind == JsonValueKind.String)
                                    approved = IsApprovalWord(a.GetString());
                            }
                            foreach (var key in new[] { "feedback", "reason", "comment" })
                            {
                                if (payload.TryGetProperty(key, out var f) && f.ValueKind == JsonValueKind.String)
                                {
                                    feedback = f.GetString();
                                    break;
                                }
                            }
                            break;
                    }
                }

                // status=cancelled ＝ 客户端放弃回答 ⇒ 按拒绝处理（fail-closed，绝不默认放行）
                bool isCancelled = status.Equals("cancelled", StringComparison.OrdinalIgnoreCase);
                list.Add(new AgUiResume(item.InterruptId!, status, !isCancelled && approved == true, feedback));
            }

            return list;
        }

        private static bool IsApprovalWord(string? word)
            => word is not null && (word.Equals("approve", StringComparison.OrdinalIgnoreCase)
                                    || word.Equals("approved", StringComparison.OrdinalIgnoreCase)
                                    || word.Equals("allow", StringComparison.OrdinalIgnoreCase)
                                    || word.Equals("yes", StringComparison.OrdinalIgnoreCase)
                                    || word.Equals("ok", StringComparison.OrdinalIgnoreCase));

        /// <summary>取本轮用户输入：优先自定义 <c>text</c>，否则从 <c>messages</c> 里取最后一条 user。</summary>
        private string ResolveText()
        {
            if (!string.IsNullOrWhiteSpace(Text)) return Text!;

            var messages = Input.Messages;
            if (messages is null || messages.Count == 0) return "";

            for (var i = messages.Count - 1; i >= 0; i--)
            {
                if (messages[i] is not AGUIUserMessage user) continue;
                var text = TextOf(user.Content);
                if (text.Length > 0) return text;
            }

            return "";
        }

        /// <summary>
        /// 取 <c>AGUIContent</c> 的文本部分：纯字符串直接用；parts 数组只拼 text part。
        /// 图片/音频/文档不在这里（它们走 <see cref="ExtractMedia"/> 变成模型能吃的 AIContent）。
        /// </summary>
        private static string TextOf(AGUIContent content)
        {
            if (content.IsText) return content.Value as string ?? "";

            var sb = new System.Text.StringBuilder();
            for (var i = 0; i < content.Count; i++)
            {
                if (content[i] is AGUITextInputContent { Text: { Length: > 0 } t }) sb.Append(t);
            }
            return sb.ToString();
        }
    }
    /// <summary>
    /// 一次**可挂起**的 run（2026-12-01，AG-UI interrupt/resume）。
    ///
    /// <para>与旧的"同流等待审批"的区别：审批中断时 **HTTP 响应结束、run 不结束** ——
    /// channel 留在这张表里，run 继续阻塞在 broker 的 TCS 上；客户端带 <c>resume</c> 回来时
    /// 只做两件事：结算那条 interrupt + 重新挂到同一条 channel 继续读。工具在 resume 之后
    /// 才真正执行，所以这是"从断点继续"，不是"重跑一轮"（重跑会重复已完成的工具调用）。</para>
    /// </summary>
    internal sealed class SessionRun
    {
        public Channel<AgentStreamFrame> Channel { get; } =
            System.Threading.Channels.Channel.CreateUnbounded<AgentStreamFrame>(
                new UnboundedChannelOptions { SingleReader = true, SingleWriter = false });

        /// <summary>当前挂起等待 resume 的 interrupt id（null ＝ 没在挂起）。</summary>
        /// <para>★ 2026-12-05：run 线程写、请求线程读（resume 判定），必须 volatile ——
        /// 与 <see cref="AwaitingResume"/> 同一对读写关系，不能只把后者标上。</para>
        public volatile string? InterruptId;

        /// <summary>true ＝ 连接已结束但 run 还在等：此时**禁止** CancelAll 与 SetActive(false)。</summary>
        public volatile bool AwaitingResume;

        /// <summary>配额租约续租定时器（挂起时随 run 结束一并释放）。</summary>
        public IDisposable? Heartbeat;

        /// <summary>
        /// 跨进程会话租约（<c>chat:{key}</c>）。挂在 run 上而不是请求上：
        /// 挂起（interrupt）时请求会结束但 run 还活着，锁必须跟着 run 一起留。
        /// </summary>
        public CrossProcessLease? CrossProcess;

        /// <summary>
        /// run 自己的取消源。**不能用 <c>HttpContext.RequestAborted</c>**：
        /// 挂起时连接一定会结束，用请求 ct 会在挂起瞬间把 run 一起取消
        /// （实测表现：resume 成交了，但连接里一条正文都没有 —— run 已经被"客户端断开"杀掉）。
        /// </summary>
        public readonly CancellationTokenSource Cts = new();

        public Task? Run;
        public DateTime Updated = DateTime.UtcNow;
    }

    /// <summary>审批结算通知（channel 里 <c>\0NOTICE:</c> 前缀的载荷）。</summary>
    public sealed record ApprovalNotice(string Id, bool Approved);

    /// <summary>解析后的一条 AG-UI resume（见 <see cref="AgUiRequest.ParseResume"/>）。</summary>
    public sealed record AgUiResume(string InterruptId, string Status, bool Approved, string? Feedback);

    /// <summary>审批回执（<c>POST /v1/approvals/{id}</c>）。<c>Feedback</c> 只在"打回"时有意义（方案审核用）。</summary>
    public sealed record ApprovalDecision(bool Approved, string? Feedback = null);

    /// <summary>新建工作区（<c>POST /v1/workspaces</c>）。</summary>
    public sealed record CreateWorkspaceBody(string? Name, string? Description);

    /// <summary>配置热切换（<c>POST /v1/agent-config/model</c> 与 <c>/workspace</c>）。</summary>
    public sealed record AgentConfigBody(string? Name);

    /// <summary>写入上下文容量（token）。</summary>
    public sealed record ContextCapacityBody(int Capacity);

    /// <summary>
    /// 前端按分类报来的文本。为了避免把整段历史再传一遍，这里只取前端已经持有的字符串；
    /// 服务端按字符数折算 token（见 <see cref="Core.Services.ContextUsageEstimator"/>）。
    /// </summary>
    public sealed record ContextUsageBody(
        string? System, string? Tools, string? Messages, string? Mcp, string? Skills);

    /// <summary>应用选择（<c>POST /v1/selection</c>）。<c>Prd</c>/<c>Ds</c> 为 null ＝ 不改动；<c>Plan</c> 为 null ＝ 不改动、空串 ＝ 清空。</summary>
    public sealed record SelectionBody(string? Key, string? Product, string? Version, string[]? Prd, string[]? Ds, string? Plan = null);

    /// <summary>
    /// 随消息带来的选择（<c>POST /v1/chat</c> 的 <c>selection</c> 字段）。
    /// <para>与 <see cref="SelectionBody"/> 分开：这里没有 key —— key 由外层请求决定，
    /// 让调用方在 payload 里再传一个 key 只会制造"两个 key 不一致"的可能。</para>
    /// </summary>
    public sealed record SelectionPayload(string? Product, string? Version, string[]? Prd, string[]? Ds, string? Plan = null);

    /// <summary>
    /// 把「方案审核」接到 SSE 审批卡片上（2026-11-22）。
    ///
    /// <para>复用工具审批那条通道：推送用 <see cref="WebApprovalBroker"/>，回执走
    /// <c>POST /v1/approvals/{id}</c>。前端按 <c>ToolName == "GenerateTestPlan"</c> 渲染成
    /// 「通过 / 打回」两键的方案卡片。</para>
    ///
    /// <para><b>三种结局必须分开</b>：
    /// <list type="bullet">
    /// <item>人点通过 ⇒ <c>Human</c>，方案按 <c>Status=Approved</c> 落盘、无"未审核"标记；</item>
    /// <item>人点打回 ⇒ <c>Human</c> + 意见，本轮不保存，模型带着意见重写；</item>
    /// <item>超时 / 没通道 / 取消 ⇒ 返回 null，交回 <see cref="PlanApprovalPolicy"/>
    /// 按无人值守语义处理（标 Review 放行）—— **绝不伪造成"人拒绝了"**。</item>
    /// </list></para>
    /// </summary>
    private sealed class WebPlanApprovalChannel(WebApprovalBroker broker) : IPlanApprovalChannel
    {
        public async Task<HumanDecision?> AskAsync(PlanApprovalAsk ask, CancellationToken ct = default)
        {
            var prompt = new ToolApprovalPrompt
            {
                // 前端靠这个字段区分"命令审批"与"方案审批"（渲染与按钮文案都不同）
                ToolName = "GenerateTestPlan",
                Headline = string.IsNullOrWhiteSpace(ask.Title) ? "测试方案审核" : ask.Title,
                Content = ask.Content,
                IsCommand = false,
                Language = "markdown",
                Warning = "通过：方案按「已人工审核」保存（Status=Approved）。"
                          + "打回：本轮不保存，Agent 会带着你填的意见重写（最多 2 次）。",
            };

            var (approved, outcome, feedback) = await broker
                .AskDetailedAsync(prompt, ask.TimeoutSeconds, ct)
                .ConfigureAwait(false);

            var human = PlanApprovalPolicy.SourceToString(ApprovalSource.Human);

            return outcome switch
            {
                ToolApprovalOutcome.Approved => new HumanDecision
                {
                    Approved = true,
                    ApprovalSource = human,
                    Feedback = "网页人工审核通过",
                },
                ToolApprovalOutcome.Denied => new HumanDecision
                {
                    Approved = false,
                    ApprovalSource = human,
                    Feedback = string.IsNullOrWhiteSpace(feedback)
                        ? "网页人工打回（未填具体意见，请按现有方案自查完整性后重写）"
                        : feedback,
                },
                // Timeout / NoChannel / Cancelled：没有人工决定，交回策略层
                _ => null,
            };
        }
    }
}
