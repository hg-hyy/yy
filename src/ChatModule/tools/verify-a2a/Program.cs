// ─────────────────────────────────────────────────────────────────────────────
// verify-a2a —— A2A 客户端契约 harness（2026-11-15，A 档）
//
// 要回答的问题：**这段「标准 A2A 客户端」到底能不能真的跟一个 A2A 服务端说话。**
//   原实现零测试、config.json 里零端点，等于写完了但从没跑通过。
//   这里在本机起一个极简 A2A 服务端（TCP 手写 HTTP，不依赖外网 / 不依赖 Kestrel），
//   用官方 SDK 的真实链路跑：card 发现 → 工具挂载 → 消息 / Artifact / SSE 流式 → 错误排查。
//
//   T1  静态契约：格式化、流式、TTL、安全提示不许被删
//   T2  card 发现：名称 / 技能 / 协议绑定 / 接口 URL / 能力位
//   T3  安全声明：securitySchemes 进发现结果与工具描述；缺凭据给 401 可排查提示
//   T4  404：缺 well-known 时提示指向 agent-card.json
//   T5  消息往返：非流式文本
//   T6  Artifact / DataPart 不丢（原实现只取 response.Text 会整块吞掉）
//   T7  缓存：发现后工具描述带技能；InvalidateCache 后不联网也能退回本地描述
//   T8  流式：卡片声明 streaming 时 SendAsync 自动聚合；SendStreamingAsync 有多段增量
//   T9  空响应不崩
//
// 跑法：dotnet run --project src/ChatModule/tools/verify-a2a
// 只读产品源码做静态扫描，不写产品任何文件；所有网络流量只在 127.0.0.1 内。
// ─────────────────────────────────────────────────────────────────────────────

using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using System.Text.Json;
using Agent.Interfaces;
using Agent.Services;
using Core.Interfaces;
using Core.Models;

Console.OutputEncoding = Encoding.UTF8;

int pass = 0, fail = 0;
void Check(bool ok, string name, string detail = "")
{
    if (ok) { pass++; Console.WriteLine($"  + {name}{(detail.Length > 0 ? $" — {detail}" : "")}"); }
    else { fail++; Console.WriteLine($"  ! {name}{(detail.Length > 0 ? $" — {detail}" : "")}"); }
}

string RepoRoot()
{
    var dir = new DirectoryInfo(AppDomain.CurrentDomain.BaseDirectory);
    while (dir is not null)
    {
        if (File.Exists(Path.Combine(dir.FullName, "TestStudio.slnx"))) return dir.FullName;
        dir = dir.Parent;
    }
    return AppDomain.CurrentDomain.BaseDirectory;
}

IA2AService MakeService(params A2AAgentConfig[] agents)
{
    var proxy = DispatchProxy.Create<IStorageService, StorageStub>();
    ((StorageStub)proxy).Model = new ConfigModel
    {
        A2AConfig = new A2AConfig { Agents = agents.ToList() }
    };
    return new A2AService(proxy);
}

using var server = new MockA2AServer();
Console.WriteLine($"本地 mock A2A 服务：{server.BaseUrl}");

A2AAgentConfig Cfg(string scenario, string? token = null)
{
    var cfg = new A2AAgentConfig
    {
        Name = "远端" + scenario,
        Url = server.Url(scenario),
        IsEnabled = true
    };
    if (token is not null) cfg.Headers["Authorization"] = "Bearer " + token;
    return cfg;
}

string root = RepoRoot();

// ── T1 静态契约 ────────────────────────────────────────────────
string svc = File.ReadAllText(Path.Combine(root, "src", "Agent", "Services", "A2AService.cs"));
string proto = File.ReadAllText(Path.Combine(root, "src", "Agent", "Services", "A2AProtocol.cs"));
string iface = File.ReadAllText(Path.Combine(root, "src", "Agent", "Interfaces", "IA2AService.cs"));
Check(svc.Contains("A2AProtocol.FormatResponse") && svc.Contains("A2AProtocol.FormatUpdate"),
    "T1a 回复提取走 A2AProtocol，不再只取 response.Text");
Check(svc.Contains("RunStreamingAsync") && iface.Contains("SendStreamingAsync"),
    "T1b 流式 API 存在且挂在接口上");
Check(proto.Contains("CardCacheTtl") && svc.Contains("TryGetCachedCard"),
    "T1c 卡片缓存带 TTL");
Check(proto.Contains("DescribeSecurity") && proto.Contains("AuthHint"),
    "T1d 安全声明解析与鉴权提示存在");

// ── T2 card 发现 ───────────────────────────────────────────────
var plainService = MakeService(Cfg("plain"));
var plain = await plainService.DiscoverAsync(Cfg("plain"));
Check(plain.Name == "Mock Reporter", "T2a 卡片名称", plain.Name);
Check(plain.Skills.Contains("盘点"), "T2b 技能列表", string.Join("、", plain.Skills));
Check(plain.ProtocolBindings.Contains("HTTP+JSON"), "T2c 协议绑定", string.Join("、", plain.ProtocolBindings));
Check(plain.Interfaces?.Any(u => u.Contains("/plain/a2a/v1")) == true,
    "T2d 接口 URL", string.Join("、", plain.Interfaces ?? []));
Check(!plain.Streaming && plain.PushNotifications,
    "T2e 能力位（普通端点不流式 / 声明推送）");

// ── T3 安全声明 ────────────────────────────────────────────────
var secureService = MakeService(Cfg("secure", "tok"));
var secure = await secureService.DiscoverAsync(Cfg("secure", "tok"));
Check(secure.SecuritySchemes is { Count: > 0 }, "T3a securitySchemes 进发现结果",
    string.Join("、", secure.SecuritySchemes ?? []));

string authError = "";
try { await MakeService(Cfg("secure")).DiscoverAsync(Cfg("secure")); }
catch (Exception ex) { authError = ex.Message; }
Check(authError.Contains("鉴权") || authError.Contains("Headers"),
    "T3b 缺凭据给可排查提示", authError);

var secureTools = secureService.GetTools();
// 每个端点现在是 2 条工具：发消息 + 任务生命周期（get/cancel/resubscribe，2026-12-01）
Check(secureTools.Count == 2 && secureTools.Any(t => t.Description?.Contains("鉴权") == true),
    "T3c 工具描述带鉴权提醒", secureTools.FirstOrDefault()?.Description ?? "");

// ── T4 404 ─────────────────────────────────────────────────────
string notFoundError = "";
try { await MakeService(Cfg("notfound")).DiscoverAsync(Cfg("notfound")); }
catch (Exception ex) { notFoundError = ex.Message; }
Check(notFoundError.Contains("agent-card.json"), "T4 404 提示指向 well-known 卡片", notFoundError);

// ── T5 / T6 消息往返 ────────────────────────────────────────────
string plainAnswer = "", plainError = "";
try { plainAnswer = await plainService.SendAsync(Cfg("plain"), "请盘点"); }
catch (Exception ex) { plainError = ex.ToString(); }
Check(plainAnswer.Contains("来自远端 Agent 的正文"), "T5 非流式消息往返",
    string.IsNullOrEmpty(plainError) ? plainAnswer : plainError[..Math.Min(400, plainError.Length)]);

string artifactAnswer = "", artifactError = "";
try { artifactAnswer = await MakeService(Cfg("artifact")).SendAsync(Cfg("artifact"), "导出报表"); }
catch (Exception ex) { artifactError = ex.ToString(); }
Check(artifactAnswer.Contains("正文") && artifactAnswer.Contains("[数据") && artifactAnswer.Contains("rows")
      && artifactAnswer.Contains("附表内容"),
    "T6 Artifact / DataPart 不被吞", string.IsNullOrEmpty(artifactError)
        ? artifactAnswer[..Math.Min(220, artifactAnswer.Length)]
        : artifactError[..Math.Min(400, artifactError.Length)]);

// ── T7 缓存与失效 ──────────────────────────────────────────────
var cachedTools = plainService.GetTools();
Check(cachedTools.Count == 2 && cachedTools.Any(t => t.Description?.Contains("盘点") == true),
    "T7a 发现后工具描述带远端技能");
plainService.InvalidateCache();
var uncachedTools = plainService.GetTools();
Check(uncachedTools.Count == 2 && uncachedTools.All(t => t.Description?.Contains("盘点") != true),
    "T7b InvalidateCache 后退回本地描述（不联网）");

// ── T8 流式 ────────────────────────────────────────────────────
var streamService = MakeService(Cfg("stream"));
string streamAnswer = "", streamError = "";
try { streamAnswer = await streamService.SendAsync(Cfg("stream"), "请分段输出"); }
catch (Exception ex) { streamError = ex.ToString(); }
Check(streamAnswer.Contains("第一段") && streamAnswer.Contains("第二段"),
    "T8a streaming 卡片自动聚合多段", string.IsNullOrEmpty(streamError)
        ? streamAnswer[..Math.Min(220, streamAnswer.Length)]
        : streamError[..Math.Min(400, streamError.Length)]);

var chunks = new List<string>();
string chunkError = "";
try
{
    await foreach (var chunk in streamService.SendStreamingAsync(Cfg("stream"), "请分段输出"))
        chunks.Add(chunk);
}
catch (Exception ex) { chunkError = ex.ToString(); }
Check(chunks.Count >= 2 && string.Concat(chunks).Contains("第一段"),
    "T8b SendStreamingAsync 返回多段增量",
    string.IsNullOrEmpty(chunkError) ? $"{chunks.Count} 段" : chunkError[..Math.Min(400, chunkError.Length)]);

// ── T9 空响应 ──────────────────────────────────────────────────
string emptyAnswer = "", emptyError = "";
try { emptyAnswer = await MakeService(Cfg("empty")).SendAsync(Cfg("empty"), "空"); }
catch (Exception ex) { emptyError = ex.Message; }
Check(string.IsNullOrEmpty(emptyError), "T9 远端空响应不崩",
    string.IsNullOrEmpty(emptyError) ? emptyAnswer : emptyError);

// ── T10 任务生命周期（可选，打真机端点：A2A_LIVE=http://127.0.0.1:port）────
//   mock 只实现了 message/send，tasks/* 与 pushNotificationConfig 由真实服务端提供，
//   所以这一段是可选的——设了环境变量才跑。
string? liveUrl = Environment.GetEnvironmentVariable("A2A_LIVE");
if (!string.IsNullOrWhiteSpace(liveUrl))
{
    var liveCfg = new A2AAgentConfig { Name = "现场", Url = liveUrl, IsEnabled = true };
    // 宿主配了 --token 时 /a2a 也要带凭据，否则 T10 全是 401（看起来像"服务坏了"）
    if (Environment.GetEnvironmentVariable("A2A_TOKEN") is { Length: > 0 } liveToken)
        liveCfg.Headers["Authorization"] = "Bearer " + liveToken;
    var liveSvc = MakeService(liveCfg);

    A2ASendResult? sent = null;
    string sendError = "";
    try { sent = await liveSvc.SendWithTaskAsync(liveCfg, "只回答一个字：好"); }
    catch (Exception ex) { sendError = ex.Message; }
    Check(sent?.TaskId is { Length: > 0 }, "T10a message/send 带回远端 taskId",
        sent?.TaskId ?? sendError);
    Check(sent?.TaskId is { Length: > 0 } && liveSvc.LastTaskId(liveCfg) == sent!.TaskId,
        "T10b 最近任务 id 已记住", liveSvc.LastTaskId(liveCfg) ?? "(null)");

    if (sent?.TaskId is { Length: > 0 } taskId)
    {
        A2ATaskSnapshot? got = null;
        string getError = "";
        try { got = await liveSvc.GetTaskAsync(liveCfg, taskId, historyLength: 3); }
        catch (Exception ex) { getError = ex.Message; }
        Check(got is not null && got.TaskId == taskId && got.State.StartsWith("TASK_STATE_"),
            "T10c tasks/get 返回规范状态", got is null ? getError : $"{got.State} / 产物 {got.Text.Length} 字");

        string cancelError = "";
        A2ATaskSnapshot? canceled = null;
        try { canceled = await liveSvc.CancelTaskAsync(liveCfg, taskId); }
        catch (Exception ex) { cancelError = ex.Message; }
        // 已完成任务被拒也是**正确行为**（终态不可取消）；这里只要求"不崩、有话说"
        Check(canceled is not null || cancelError.Length > 0, "T10d tasks/cancel 有明确结果",
            canceled?.State ?? cancelError);

        // tasks/resubscribe：官方只允许**进行中**的任务订阅，终态任务会被明确拒绝。
        // 这不是缺陷 —— 终态任务用 tasks/get 取结果就够了，订阅没有后续事件可给。
        var replay = new List<string>();
        string resubError = "";
        try
        {
            await foreach (var line in liveSvc.ResubscribeAsync(liveCfg, taskId)) replay.Add(line);
        }
        catch (Exception ex) { resubError = ex.Message; }
        Check(resubError.Contains("terminal state") || resubError.Contains("cannot be subscribed"),
            "T10e 终态任务的 resubscribe 被明确拒绝", resubError.Length > 0 ? resubError : "(未抛错)");

        // pushNotificationConfig：set → get → list → delete 全链路
        string pushError = "", configId = "";
        try
        {
            var cfg = await liveSvc.CreatePushConfigAsync(liveCfg, taskId, server.BaseUrl + "push/cb", token: "cb-token");
            configId = cfg.Id ?? "";
            var readBack = configId.Length > 0 ? await liveSvc.GetPushConfigAsync(liveCfg, taskId, configId) : null;
            bool deleted = configId.Length > 0 && await liveSvc.DeletePushConfigAsync(liveCfg, taskId, configId);

            Check(configId.Length > 0 && readBack?.Url == cfg.Url && deleted,
                "T10f pushNotificationConfig set/get/delete",
                $"{configId} → {readBack?.Url ?? "(null)"} → deleted={deleted}");

            string afterDelete = "";
            try { await liveSvc.GetPushConfigAsync(liveCfg, taskId, configId); }
            catch (Exception ex) { afterDelete = ex.Message; }
            Check(afterDelete.Contains("not found") || afterDelete.Contains("不存在"),
                "T10g 删除后读回报不存在", afterDelete);
        }
        catch (Exception ex)
        {
            pushError = ex.Message;
            Check(false, "T10f pushNotificationConfig set/get/delete", pushError);
        }

        // 内联推送配置 + 真的投递：message/send 里带 configuration.pushNotificationConfig，
        // 任务收尾后宿主应 POST 到 mock。这是"投递"唯一的硬证据 —— 只验 set/get 是验不出投递的。
        string delivered = "";
        try
        {
            using var http = new System.Net.Http.HttpClient { Timeout = TimeSpan.FromSeconds(60) };
            var payload = new
            {
                jsonrpc = "2.0",
                id = "inline-push",
                method = "SendMessage",   // 官方 A2AServer 只认 proto 风格方法名
                @params = new
                {
                    message = new { messageId = "m-inline", role = "ROLE_USER", parts = new[] { new { text = "只回答一个字：好" } } },
                    configuration = new
                    {
                        // ★ 字段名是 taskPushNotificationConfig（proto: task_push_notification_config），
                        //   不是 pushNotificationConfig —— 写错不会报错，只是"配置没生效、也不投递"。
                        taskPushNotificationConfig = new { url = server.BaseUrl + "push/notify", token = "cb-secret" },
                    },
                },
            };
            using var request = new System.Net.Http.HttpRequestMessage(
                System.Net.Http.HttpMethod.Post, liveUrl!.TrimEnd('/') + "/a2a")
            {
                Content = new System.Net.Http.StringContent(
                    System.Text.Json.JsonSerializer.Serialize(payload), System.Text.Encoding.UTF8, "application/json"),
            };
            if (Environment.GetEnvironmentVariable("A2A_TOKEN") is { Length: > 0 } t2)
                request.Headers.TryAddWithoutValidation("Authorization", "Bearer " + t2);

            using var response = await http.SendAsync(request);
            string body = await response.Content.ReadAsStringAsync();

            // 投递是尽力而为 + 异步：等最多 5 秒看 mock 有没有收到
            for (int i = 0; i < 25 && delivered.Length == 0; i++)
            {
                delivered = server.Requests.FirstOrDefault(r => r.Contains("push/notify")) ?? "";
                if (delivered.Length == 0) await Task.Delay(200);
            }

            Check(delivered.Length > 0, "T10i 内联推送配置真的投递到回调地址",
                delivered.Length > 0 ? delivered[..Math.Min(120, delivered.Length)] : $"未收到投递；send 响应={body[..Math.Min(160, body.Length)]}");
        }
        catch (Exception ex)
        {
            Check(false, "T10i 内联推送配置真的投递到回调地址", ex.Message);
        }

        string badIdError = "";
        try { await liveSvc.GetTaskAsync(liveCfg, "task-not-exist"); }
        catch (Exception ex) { badIdError = ex.Message; }
        Check(badIdError.Length > 0, "T10h 不存在的任务给出错误而不是空快照", badIdError);
    }
}

// ── T11 gRPC 绑定（可选，A2A_GRPC=http://127.0.0.1:port）──────────────
//   A2A SDK 不带 gRPC 传输，服务端是自己编译 a2a.proto 的；这里用**客户端存根**连上去，
//   证明"标准 gRPC 客户端能真的说上话"，而不是"我们以为能"。
string? grpcUrl = Environment.GetEnvironmentVariable("A2A_GRPC");
if (!string.IsNullOrWhiteSpace(grpcUrl))
{
    try
    {
        using var channel = global::Grpc.Net.Client.GrpcChannel.ForAddress(grpcUrl);
        var grpc = new global::Lf.A2a.V1.A2AService.A2AServiceClient(channel);
        // 配了令牌的宿主：T11 也要带 metadata，否则全是 Unauthenticated（那是 T12 要验的事）
        var grpcHeaders = new global::Grpc.Core.Metadata();
        if (Environment.GetEnvironmentVariable("A2A_GRPC_TOKEN") is { Length: > 0 } gt)
            grpcHeaders.Add("authorization", "Bearer " + gt);

        var send = await grpc.SendMessageAsync(new global::Lf.A2a.V1.SendMessageRequest
        {
            Message = new global::Lf.A2a.V1.Message
            {
                MessageId = "grpc-1",
                Role = global::Lf.A2a.V1.Role.User,
                Parts = { new global::Lf.A2a.V1.Part { Text = "只回答一个字：好" } },
            },
        }, grpcHeaders);
        string taskId = send?.Task?.Id ?? "";
        Check(taskId.Length > 0, "T11a gRPC SendMessage 返回 Task", taskId);

        if (taskId.Length > 0)
        {
            var got = await grpc.GetTaskAsync(new global::Lf.A2a.V1.GetTaskRequest { Id = taskId }, grpcHeaders);
            Check(got?.Status?.State == global::Lf.A2a.V1.TaskState.Completed,
                "T11b gRPC GetTask 状态", got?.Status?.State.ToString() ?? "(null)");
            Check(got?.Artifacts.Count > 0 && got.Artifacts[0].Parts.Count > 0,
                "T11c gRPC 产物非空",
                got is null ? "(null)" : $"{got.Artifacts.Count} 个 artifact");

            // 官方语义：终态任务不可取消（FailedPrecondition），不是"返回原状态"
            string cancelCode = "";
            try
            {
                await grpc.CancelTaskAsync(new global::Lf.A2a.V1.CancelTaskRequest { Id = taskId }, grpcHeaders);
            }
            catch (global::Grpc.Core.RpcException ex) { cancelCode = ex.StatusCode.ToString(); }
            Check(cancelCode == "FailedPrecondition",
                "T11d 终态任务 cancel 返回 FailedPrecondition", cancelCode);

            // SubscribeToTask：重放事件流（终态任务也能重放，客户端据此补全历史）
            int frames = 0, artifacts = 0, statuses = 0;
            string subError = "";
            try
            {
                using var call = grpc.SubscribeToTask(new global::Lf.A2a.V1.SubscribeToTaskRequest { Id = taskId }, grpcHeaders);
                while (await call.ResponseStream.MoveNext(default))
                {
                    frames++;
                    if (call.ResponseStream.Current.ArtifactUpdate is not null) artifacts++;
                    if (call.ResponseStream.Current.StatusUpdate is not null) statuses++;
                }
            }
            catch (global::Grpc.Core.RpcException ex) { subError = ex.StatusCode.ToString(); }
            Check(subError == "FailedPrecondition",
                "T11e 终态任务 SubscribeToTask 返回 FailedPrecondition",
                subError.Length > 0 ? subError : $"未抛错（{frames} 帧）");

            // gRPC 侧推送配置：create → get → list → delete
            string gcfgId = "", gpushError = "";
            try
            {
                var created = await grpc.CreateTaskPushNotificationConfigAsync(new global::Lf.A2a.V1.TaskPushNotificationConfig
                {
                    TaskId = taskId,
                    Url = "http://127.0.0.1:9/grpc-cb",
                    Token = "t1",
                }, grpcHeaders);
                gcfgId = created?.Id ?? "";
                var readBack = await grpc.GetTaskPushNotificationConfigAsync(
                    new global::Lf.A2a.V1.GetTaskPushNotificationConfigRequest { TaskId = taskId, Id = gcfgId }, grpcHeaders);
                var listed = await grpc.ListTaskPushNotificationConfigsAsync(
                    new global::Lf.A2a.V1.ListTaskPushNotificationConfigsRequest { TaskId = taskId }, grpcHeaders);
                await grpc.DeleteTaskPushNotificationConfigAsync(
                    new global::Lf.A2a.V1.DeleteTaskPushNotificationConfigRequest { TaskId = taskId, Id = gcfgId }, grpcHeaders);

                Check(gcfgId.Length > 0 && readBack?.Url == "http://127.0.0.1:9/grpc-cb" && listed.Configs.Count >= 1,
                    "T11g gRPC pushNotificationConfig 增删查", $"{gcfgId} / list={listed.Configs.Count}");
            }
            catch (global::Grpc.Core.RpcException ex)
            {
                gpushError = $"{ex.StatusCode}: {ex.Status.Detail}";
                Check(false, "T11g gRPC pushNotificationConfig 增删查", gpushError);
            }

            string missing = "";
            try { await grpc.GetTaskAsync(new global::Lf.A2a.V1.GetTaskRequest { Id = "task-not-exist" }, grpcHeaders); }
            catch (global::Grpc.Core.RpcException ex) { missing = ex.StatusCode.ToString(); }
            Check(missing == "NotFound", "T11h 不存在的任务报 NotFound", missing);
        }
    }
    catch (Exception ex)
    {
        Check(false, "T11 gRPC 绑定整体可用", ex.Message);
    }
}

// ── T12 gRPC 令牌鉴权（A2A_GRPC_TOKEN=<宿主 --token 的值>）────────────
//   这条只在"配了令牌的宿主"上有意义：无令牌的部署本来就不校验（只监听回环）。
string? grpcToken = Environment.GetEnvironmentVariable("A2A_GRPC_TOKEN");
if (!string.IsNullOrWhiteSpace(grpcUrl) && !string.IsNullOrWhiteSpace(grpcToken))
{
    using var anonChannel = global::Grpc.Net.Client.GrpcChannel.ForAddress(grpcUrl);
    var anon = new global::Lf.A2a.V1.A2AService.A2AServiceClient(anonChannel);

    string anonCode = "";
    try { await anon.GetTaskAsync(new global::Lf.A2a.V1.GetTaskRequest { Id = "task-probe" }); }
    catch (global::Grpc.Core.RpcException ex) { anonCode = ex.StatusCode.ToString(); }
    Check(anonCode == "Unauthenticated", "T12a 无令牌 gRPC 调用被拒", anonCode);

    var headers = new global::Grpc.Core.Metadata
    {
        { "authorization", "Bearer " + grpcToken },
    };
    var auth = new global::Lf.A2a.V1.A2AService.A2AServiceClient(anonChannel);

    string authCode = "";
    try { await auth.GetTaskAsync(new global::Lf.A2a.V1.GetTaskRequest { Id = "task-probe" }, headers); }
    catch (global::Grpc.Core.RpcException ex) { authCode = ex.StatusCode.ToString(); }
    // 带令牌 ⇒ 通过鉴权；任务不存在是 NotFound（不是 Unauthenticated）
    Check(authCode == "NotFound", "T12b 带令牌通过鉴权（NotFound 而非 Unauthenticated）", authCode);

    string wrongCode = "";
    try
    {
        await auth.GetTaskAsync(new global::Lf.A2a.V1.GetTaskRequest { Id = "task-probe" },
            new global::Grpc.Core.Metadata { { "authorization", "Bearer wrong-token" } });
    }
    catch (global::Grpc.Core.RpcException ex) { wrongCode = ex.StatusCode.ToString(); }
    Check(wrongCode == "Unauthenticated", "T12c 错误令牌被拒", wrongCode);
}

// ── T13 官方 A2AGrpcClient 连我们**手写**的服务端（线格式兼容的硬证据）──────
//   我们服务端的 proto 是自编译的 Lf.A2a.V1，官方包生成的是 A2A.Grpc.Protos ——
//   命名空间不同、线格式必须一致。只有官方客户端能连上，才说明"自编译副本没走样"。
if (!string.IsNullOrWhiteSpace(grpcUrl))
{
    try
    {
        using var officialHttp = new System.Net.Http.HttpClient { Timeout = TimeSpan.FromSeconds(60) };
        if (Environment.GetEnvironmentVariable("A2A_GRPC_TOKEN") is { Length: > 0 } ot)
            officialHttp.DefaultRequestHeaders.TryAddWithoutValidation("Authorization", "Bearer " + ot);

        using var official = new global::A2A.Grpc.A2AGrpcClient(new Uri(grpcUrl), officialHttp);

        var officialResp = await official.SendMessageAsync(new global::A2A.SendMessageRequest
        {
            Message = new global::A2A.Message
            {
                MessageId = "official-grpc-1",
                Role = global::A2A.Role.User,
                Parts = { global::A2A.Part.FromText("只回答一个字：好") },
            },
        });
        string officialTaskId = officialResp?.Task?.Id ?? "";
        Check(officialTaskId.Length > 0, "T13a 官方 A2AGrpcClient 调到我们的服务端", officialTaskId);

        if (officialTaskId.Length > 0)
        {
            var officialTask = await official.GetTaskAsync(new global::A2A.GetTaskRequest { Id = officialTaskId });
            Check(officialTask?.Status?.State == global::A2A.TaskState.Completed,
                "T13b 官方客户端读回任务状态", officialTask?.Status?.State.ToString() ?? "(null)");

            // 终态任务订阅会被官方服务端拒绝 —— 这条同时验证了"错误语义对客户端可读"
            string officialSubError = "";
            try
            {
                await foreach (var _ in official.SubscribeToTaskAsync(
                    new global::A2A.SubscribeToTaskRequest { Id = officialTaskId })) { }
            }
            catch (Exception ex) { officialSubError = ex.Message; }
            Check(officialSubError.Contains("terminal state") || officialSubError.Contains("cannot be subscribed"),
                "T13c 官方客户端订阅终态任务被明确拒绝", officialSubError);
        }
    }
    catch (Exception ex)
    {
        Check(false, "T13 官方 A2AGrpcClient 调到我们的服务端", ex.Message);
    }
}

// ── T14 A2AService 走 gRPC 绑定（产品代码路径，不是 harness 手搓）──────────
if (!string.IsNullOrWhiteSpace(grpcUrl) && !string.IsNullOrWhiteSpace(liveUrl))
{
    try
    {
        var grpcCfg = new A2AAgentConfig
        {
            Name = "gRPC 端点",
            Url = liveUrl!,
            IsEnabled = true,
            PreferredBinding = "grpc",
        };
        if (Environment.GetEnvironmentVariable("A2A_TOKEN") is { Length: > 0 } gt2)
            grpcCfg.Headers["Authorization"] = "Bearer " + gt2;

        var grpcSvc = MakeService(grpcCfg);
        var grpcSent = await grpcSvc.SendWithTaskAsync(grpcCfg, "只回答一个字：好");
        Check(grpcSent.TaskId is { Length: > 0 }, "T14 A2AService 按 PreferredBinding=grpc 走通", grpcSent.TaskId ?? "");
    }
    catch (Exception ex)
    {
        Check(false, "T14 A2AService 按 PreferredBinding=grpc 走通", ex.Message);
    }
}

// ── T15 规范方法名（message/send）也能用：兼容层生效 ──────────────────
//   官方 A2AServer 只认 proto 名 SendMessage；我们在入口做了名字改写，
//   所以"照规范手写"的客户端不该撞 -32601。
if (!string.IsNullOrWhiteSpace(liveUrl))
{
    try
    {
        using var http = new System.Net.Http.HttpClient { Timeout = TimeSpan.FromSeconds(90) };
        string body = """{"jsonrpc":"2.0","id":"canon-1","method":"message/send","params":{"message":{"messageId":"m-canon","role":"ROLE_USER","parts":[{"text":"只回答一个字：好"}]}}}""";

        using var request = new System.Net.Http.HttpRequestMessage(
            System.Net.Http.HttpMethod.Post, liveUrl!.TrimEnd('/') + "/a2a")
        {
            Content = new System.Net.Http.StringContent(body, System.Text.Encoding.UTF8, "application/json"),
        };
        if (Environment.GetEnvironmentVariable("A2A_TOKEN") is { Length: > 0 } t3)
            request.Headers.TryAddWithoutValidation("Authorization", "Bearer " + t3);

        using var response = await http.SendAsync(request);
        string text = await response.Content.ReadAsStringAsync();

        bool ok = text.Contains("\"task\"") && !text.Contains("-32601");
        Check(ok, "T15 规范方法名 message/send 可用（兼容层）",
            ok ? "返回 task" : text[..Math.Min(200, text.Length)]);
    }
    catch (Exception ex)
    {
        Check(false, "T15 规范方法名 message/send 可用（兼容层）", ex.Message);
    }
}

if (fail > 0)
{
    Console.WriteLine("\n--- mock 服务收到的请求（诊断） ---");
    foreach (var log in server.Requests) Console.WriteLine("  " + log);
}

Console.WriteLine($"\n{pass}/{fail} —— {(fail == 0 ? "A2A 客户端契约全绿" : "存在失败项")}");
return fail == 0 ? 0 : 1;

// ─────────────────────────────────────────────────────────────────────────────
// 极简 A2A 服务端：手写 HTTP/1.1，避免 HttpListener 的 URL ACL / 管理员要求。
// 所有响应 Connection: close，客户端每次新建连接，和 SDK 行为一致。
// ─────────────────────────────────────────────────────────────────────────────
sealed class MockA2AServer : IDisposable
{
    private readonly TcpListener _listener;
    private readonly CancellationTokenSource _cts = new();
    public ConcurrentQueue<string> Requests { get; } = new();
    public string BaseUrl { get; }
    public int CardHits;
    public int MessageHits;

    public MockA2AServer()
    {
        _listener = new TcpListener(IPAddress.Loopback, 0);
        _listener.Start();
        int port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        BaseUrl = $"http://127.0.0.1:{port}/";
        _ = Task.Run(LoopAsync);
    }

    public string Url(string scenario) => BaseUrl + scenario + "/";

    private async Task LoopAsync()
    {
        while (!_cts.IsCancellationRequested)
        {
            TcpClient client;
            try { client = await _listener.AcceptTcpClientAsync(_cts.Token); }
            catch { return; }
            _ = Task.Run(() => HandleAsync(client));
        }
    }

    private async Task HandleAsync(TcpClient client)
    {
        try
        {
            using var c = client;
            using var stream = c.GetStream();
            var buffer = new List<byte>();
            var tmp = new byte[4096];
            int headerEnd;
            while ((headerEnd = FindHeaderEnd(buffer)) < 0)
            {
                int n = await stream.ReadAsync(tmp);
                if (n == 0) return;
                for (int i = 0; i < n; i++) buffer.Add(tmp[i]);
            }

            string head = Encoding.ASCII.GetString(buffer.ToArray(), 0, headerEnd);
            string[] lines = head.Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
            string requestLine = lines.Length > 0 ? lines[0] : "";
            string[] parts = requestLine.Split(' ');
            string method = parts.Length > 0 ? parts[0] : "";
            string path = parts.Length > 1 ? parts[1] : "/";

            int contentLength = 0;
            foreach (string line in lines)
            {
                if (line.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase)
                    && int.TryParse(line["Content-Length:".Length..].Trim(), out int len))
                    contentLength = len;
            }

            var all = buffer.ToArray();
            int bodyStart = headerEnd + 4;
            var bodyBytes = new List<byte>();
            for (int i = bodyStart; i < all.Length; i++) bodyBytes.Add(all[i]);
            while (bodyBytes.Count < contentLength)
            {
                int n = await stream.ReadAsync(tmp);
                if (n == 0) break;
                for (int i = 0; i < n; i++) bodyBytes.Add(tmp[i]);
            }

            string body = Encoding.UTF8.GetString(bodyBytes.Take(contentLength).ToArray());
            string auth = lines.Any(l => l.StartsWith("Authorization:", StringComparison.OrdinalIgnoreCase))
                ? " [auth]" : "";
            Requests.Enqueue($"{method} {path}{auth} body={Clip(body, 160)}");

            string[] segs = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
            string scenario = segs.Length > 0 ? segs[0] : "";
            bool isCard = path.EndsWith("/.well-known/agent-card.json", StringComparison.OrdinalIgnoreCase);
            bool isStream = path.Contains("stream", StringComparison.OrdinalIgnoreCase);

            if (method.Equals("GET", StringComparison.OrdinalIgnoreCase) && isCard)
            {
                if (scenario == "notfound")
                {
                    await WriteAsync(stream, 404, "application/json", "{\"error\":\"no card\"}");
                    return;
                }
                if (scenario == "secure" && !auth.Contains("[auth]"))
                {
                    await WriteAsync(stream, 401, "application/json", "{\"error\":\"auth required\"}");
                    return;
                }
                Interlocked.Increment(ref CardHits);
                await WriteAsync(stream, 200, "application/json", CardJson(scenario));
                return;
            }

            if (method.Equals("POST", StringComparison.OrdinalIgnoreCase))
            {
                Interlocked.Increment(ref MessageHits);
                if (isStream || scenario == "stream")
                {
                    await WriteSseAsync(stream, scenario);
                    return;
                }
                await WriteAsync(stream, 200, "application/json", MessageJson(scenario));
                return;
            }

            await WriteAsync(stream, 404, "text/plain", "unsupported");
        }
        catch (Exception ex)
        {
            Requests.Enqueue("[server error] " + ex.Message);
        }
    }

    private string CardJson(string scenario)
    {
        var card = new Dictionary<string, object?>
        {
            ["name"] = "Mock Reporter",
            ["description"] = "本地契约用远端 Agent",
            ["version"] = "1.0.0",
            ["supportedInterfaces"] = new[]
            {
                new Dictionary<string, object?>
                {
                    ["url"] = BaseUrl + scenario + "/a2a/v1",
                    ["protocolBinding"] = "HTTP+JSON",
                    ["protocolVersion"] = "1.0"
                }
            },
            ["capabilities"] = new Dictionary<string, object?>
            {
                ["streaming"] = scenario == "stream",
                ["pushNotifications"] = true,
                ["extendedAgentCard"] = false
            },
            ["defaultInputModes"] = new[] { "text/plain" },
            ["defaultOutputModes"] = new[] { "text/plain" },
            ["skills"] = new[]
            {
                new Dictionary<string, object?>
                {
                    ["id"] = "report", ["name"] = "盘点", ["description"] = "生成盘点报告",
                    ["tags"] = new[] { "report" }
                }
            }
        };

        if (scenario == "secure")
        {
            card["securitySchemes"] = new Dictionary<string, object?>
            {
                ["bearer"] = new Dictionary<string, object?>
                {
                    ["httpAuthSecurityScheme"] = new Dictionary<string, object?> { ["scheme"] = "Bearer" }
                }
            };
            card["security"] = new[] { new Dictionary<string, object?> { ["bearer"] = Array.Empty<string>() } };
        }

        return JsonSerializer.Serialize(card);
    }

    private string MessageJson(string scenario) => scenario switch
    {
        "artifact" => """
            {"message":{"role":"ROLE_AGENT","parts":[{"text":"正文"},{"data":{"rows":3}},{"text":"附表内容"}],"messageId":"m-2","contextId":"c-1"}}
            """,
        "empty" => """
            {"message":{"role":"ROLE_AGENT","parts":[],"messageId":"m-3","contextId":"c-1"}}
            """,
        _ => """
            {"message":{"role":"ROLE_AGENT","parts":[{"text":"来自远端 Agent 的正文"}],"messageId":"m-1","contextId":"c-1"}}
            """
    };

    private async Task WriteSseAsync(NetworkStream stream, string scenario)
    {
        string first = scenario == "stream"
            ? "第一段" : "来自远端 Agent 的正文";
        string[] events =
        [
            JsonSerializer.Serialize(MessageObject(first, "s-1")),
            JsonSerializer.Serialize(MessageObject("第二段", "s-2"))
        ];

        var sb = new StringBuilder();
        sb.Append("HTTP/1.1 200 OK\r\n")
          .Append("Content-Type: text/event-stream\r\n")
          .Append("Cache-Control: no-cache\r\n")
          .Append("Connection: close\r\n\r\n");
        foreach (string ev in events)
            sb.Append("data: ").Append(ev).Append("\n\n");

        byte[] bytes = Encoding.UTF8.GetBytes(sb.ToString());
        await stream.WriteAsync(bytes);
        await stream.FlushAsync();
    }

    private static object MessageObject(string text, string id) => new
    {
        message = new
        {
            role = "ROLE_AGENT",
            parts = new[] { new { text } },
            messageId = id,
            contextId = "c-1"
        }
    };

    private static async Task WriteAsync(NetworkStream stream, int status, string contentType, string body)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(body);
        string head = $"HTTP/1.1 {status} {(status == 200 ? "OK" : status == 401 ? "Unauthorized" : "Not Found")}\r\n"
                    + $"Content-Type: {contentType}\r\n"
                    + $"Content-Length: {bytes.Length}\r\n"
                    + "Connection: close\r\n\r\n";
        byte[] headBytes = Encoding.ASCII.GetBytes(head);
        await stream.WriteAsync(headBytes);
        await stream.WriteAsync(bytes);
        await stream.FlushAsync();
    }

    private static int FindHeaderEnd(List<byte> data)
    {
        for (int i = 3; i < data.Count; i++)
        {
            if (data[i - 3] == '\r' && data[i - 2] == '\n' && data[i - 1] == '\r' && data[i] == '\n')
                return i - 3;
        }
        return -1;
    }

    private static string Clip(string text, int max)
        => text.Length <= max ? text : text[..max] + "…";

    public void Dispose()
    {
        _cts.Cancel();
        _listener.Stop();
        _cts.Dispose();
    }
}

/// <summary>只给 A2AService 提供 ConfigModel，其余 IStorageService 成员一律返回默认值。</summary>
public class StorageStub : DispatchProxy
{
    public ConfigModel Model { get; set; } = new();

    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
    {
        if (targetMethod is null) return null;
        if (targetMethod.Name == "get_ConfigModel") return Model;
        Type t = targetMethod.ReturnType;
        if (t == typeof(void)) return null;
        return t.IsValueType ? Activator.CreateInstance(t) : null;
    }
}
