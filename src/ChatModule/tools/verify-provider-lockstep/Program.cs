using System.IO;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Xml.Linq;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;

// ─────────────────────────────────────────────────────────────────────────────
// provider 依赖锁步与真实装配 smoke test（2026-11-29，MAF 方案 §5.7 / §7 P1）
//
// 这一条要防的失效方式很特殊：**编译通过、运行时 MissingMethodException**。
// MAF / MEAI / OpenAI adapter 是成套升级的；某个包单独升一级，
// 编译期看到的还是旧签名、运行期才在某个方法上炸——而且往往炸在"第一次流式"
// 或"第一次序列化 session"这种不常走的路径上。
//
// 这里做两件事：
//   A. 版本矩阵：扫全仓 csproj，把同一家族的包版本摆出来，主版本必须一致；
//   B. 装配 smoke：用假 IChatClient 走**与生产同一条装配链**
//      （AsAIAgent → AsBuilder → Use 中间件 → Build），把 6 条真实路径跑一遍。
//
// 不发真实网络请求：这一层要证明的是"签名还在、路径还通"，不是"模型答得好"。
// ─────────────────────────────────────────────────────────────────────────────

int pass = 0, fail = 0;

void Check(string name, bool ok, string hint = "")
{
    if (ok) { pass++; Console.WriteLine($"PASS {name}"); }
    else
    {
        fail++;
        Console.WriteLine($"FAIL {name}");
        if (!string.IsNullOrWhiteSpace(hint)) Console.WriteLine("     " + hint);
    }
}

string root = AppContext.BaseDirectory;
while (!File.Exists(Path.Combine(root, "TestStudio.slnx")) && root.Length > 3)
    root = Path.GetDirectoryName(root)!;

Console.WriteLine("── A. 版本矩阵（同一家族必须成套）──────────────────────────");

// ── 收集所有 csproj 里的 PackageReference ────────────────────────────────────
var refs = new List<(string Project, string Package, string Version)>();
foreach (var csproj in Directory.EnumerateFiles(Path.Combine(root, "src"), "*.csproj", SearchOption.AllDirectories))
{
    // bin/obj 里的临时工程（WPF 的 _wpftmp）不算真依赖
    if (csproj.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}")
        || csproj.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}"))
        continue;

    try
    {
        var doc = XDocument.Load(csproj);
        foreach (var pr in doc.Descendants("PackageReference"))
        {
            var name = pr.Attribute("Include")?.Value;
            if (string.IsNullOrWhiteSpace(name)) continue;

            // 版本可能写在属性里，也可能写在子元素里
            var version = pr.Attribute("Version")?.Value
                          ?? pr.Element("Version")?.Value
                          ?? "";
            if (string.IsNullOrWhiteSpace(version)) continue;

            refs.Add((Path.GetFileNameWithoutExtension(csproj), name, version));
        }
    }
    catch
    {
        // 单个 csproj 坏了不该让整条门禁挂掉，下面的"至少扫到多少条"会兜住
    }
}

Check("A1 扫到了包清单", refs.Count > 20, $"只扫到 {refs.Count} 条 PackageReference —— 扫描逻辑可能失效");

static bool InFamily(string name) =>
    name.StartsWith("Microsoft.Agents.", StringComparison.OrdinalIgnoreCase)
    || name.StartsWith("Microsoft.Extensions.AI", StringComparison.OrdinalIgnoreCase)
    || name.Equals("OpenAI", StringComparison.OrdinalIgnoreCase)
    || name.Equals("System.ClientModel", StringComparison.OrdinalIgnoreCase);

static string Major(string version)
{
    // 去掉 preview/prerelease 后缀再取第一段
    var core = version.Split('-')[0].Split('+')[0];
    return core.Split('.')[0];
}

var family = refs.Where(r => InFamily(r.Package))
                 .DistinctBy(r => (r.Package, r.Version))
                 .OrderBy(r => r.Package).ThenBy(r => r.Version)
                 .ToList();

Console.WriteLine();
Console.WriteLine($"  {"包",-46} {"版本",-26} 出现在");
Console.WriteLine($"  {new string('-', 46)} {new string('-', 26)} {new string('-', 24)}");
foreach (var group in family.GroupBy(r => r.Package).OrderBy(g => g.Key))
{
    foreach (var (project, package, version) in group)
        Console.WriteLine($"  {package,-46} {version,-26} {project}");
}

// A2：Microsoft.Agents.* 家族主版本必须一致（1.x 与 2.x 混用是最典型的"编译过、运行炸"）
var agentsPackages = family.Where(r => r.Package.StartsWith("Microsoft.Agents.", StringComparison.OrdinalIgnoreCase)).ToList();
var agentsMajors = agentsPackages.Select(r => Major(r.Version)).Distinct().ToList();

Check("A2 Microsoft.Agents.* 主版本一致",
    agentsMajors.Count <= 1,
    $"出现多个主版本：{string.Join(" / ", agentsMajors)} —— 成套升级，不能只升一个");

// A3：MEAI 主版本与目标框架配套（net10 ⇒ 10.x）。MEAI 大版本跳变会同时改 ChatOptions/中间件契约。
var meai = family.Where(r => r.Package.StartsWith("Microsoft.Extensions.AI", StringComparison.OrdinalIgnoreCase)).ToList();
var meaiMajors = meai.Select(r => Major(r.Version)).Distinct().ToList();

Check("A3 Microsoft.Extensions.AI 主版本一致且与 net10 配套",
    meaiMajors.Count == 1 && meaiMajors[0] == "10",
    $"实际：{string.Join(" / ", meaiMajors)}（期望只有 10）—— MEAI 跳大版本会同时改 ChatOptions/中间件契约");

// A4：不允许同一个包在多个项目里写两个不同版本（散装版本是 MissingMethodException 的温床）
var split = family.GroupBy(r => r.Package)
                  .Select(g => (Package: g.Key, Versions: g.Select(x => x.Version).Distinct().ToList()))
                  .Where(x => x.Versions.Count > 1)
                  .ToList();

Check("A4 同一个包不在不同项目里写两个版本",
    split.Count == 0,
    split.Count == 0 ? "" : "分裂：" + string.Join("；", split.Select(s => $"{s.Package} = {string.Join("/", s.Versions)}")));

Console.WriteLine();
Console.WriteLine("── B. 装配 smoke（与生产同一条链，不发真实请求）─────────────");

var fake = new ScriptedClient();

AIFunction echo = AIFunctionFactory.Create(
    (string text) => "echo:" + text,
    "echo",
    "回显传入的文本（smoke 用）");

var agentOptions = new ChatClientAgentOptions
{
    Name = "lockstep-smoke",
    ChatOptions = new ChatOptions
    {
        Instructions = "smoke",
        Tools = [echo],
    },
};

AIAgent agent;
try
{
    // ★ 与 AgentFactory 完全同构：AsAIAgent → AsBuilder → Use（日志/工具中间件）→ Build
    agent = fake.AsAIAgent(agentOptions)
        .AsBuilder()
        // 与 AgentFactory 同构：运行日志（非流式 + 流式）一组，工具调用一组
        .Use(Agent.Middlewares.AgentMiddlewares.LogMiddleware,
             Agent.Middlewares.AgentMiddlewares.LogStreamingMiddleware)
        .Use(Agent.Middlewares.AgentMiddlewares.ToolCallMiddleware)
        .Build();

    Check("B1 ChatClientAgent + 我们的三条中间件能装配", true);
}
catch (Exception ex)
{
    Console.WriteLine("     " + ex);
    Check("B1 ChatClientAgent + 我们的三条中间件能装配", false, ex.Message);
    return Finish();
}

// B2：非流式路径（签名变了这里最先炸）
try
{
    fake.Script = _ => new ChatResponse([new ChatMessage(ChatRole.Assistant, "非流式完成")]);
    var reply = await agent.RunAsync("你好");
    Check("B2 非流式 RunAsync 可用", reply.Text?.Contains("非流式完成") == true, $"实际：{reply.Text}");
}
catch (Exception ex) { Check("B2 非流式 RunAsync 可用", false, ex.GetType().Name + ": " + ex.Message); }

// B3：流式路径（MAF 多次在流式上改签名）
try
{
    var chunks = new List<string>();
    await foreach (var update in agent.RunStreamingAsync("你好"))
    {
        if (!string.IsNullOrEmpty(update.Text)) chunks.Add(update.Text!);
    }
    Check("B3 流式 RunStreamingAsync 可用", chunks.Count > 0, "一个 update 都没拿到");
}
catch (Exception ex) { Check("B3 流式 RunStreamingAsync 可用", false, ex.GetType().Name + ": " + ex.Message); }

// B4：工具调用闭环（模型发 functionCall → 框架执行 → 结果回灌 → 再出一轮）
try
{
    var round = 0;
    fake.Script = options =>
    {
        round++;
        if (round == 1 && options?.Tools is { Count: > 0 })
        {
            var call = new FunctionCallContent("call-smoke", "echo",
                new Dictionary<string, object?> { ["text"] = "ping" });
            return new ChatResponse([new ChatMessage(ChatRole.Assistant, [call])]);
        }
        return new ChatResponse([new ChatMessage(ChatRole.Assistant, "工具已回显")]);
    };

    var reply = await agent.RunAsync("调用 echo");
    Check("B4 工具调用闭环（functionCall → 执行 → 回灌）",
        round >= 2 && reply.Text?.Contains("工具已回显") == true,
        $"round={round}, text={reply.Text}");
}
catch (Exception ex) { Check("B4 工具调用闭环（functionCall → 执行 → 回灌）", false, ex.GetType().Name + ": " + ex.Message); }

// B5：审批包装（AgentFactory 逐工具包 ApprovalRequiredAIFunction；这条路径坏了 = 危险工具免审批）
try
{
    AIFunction wrapped = new ApprovalRequiredAIFunction(echo);
    Check("B5 ApprovalRequiredAIFunction 可包装 AIFunction", wrapped is ApprovalRequiredAIFunction,
        "包不上去 ⇒ 危险工具会绕过审批");
}
catch (Exception ex) { Check("B5 ApprovalRequiredAIFunction 可包装 AIFunction", false, ex.GetType().Name + ": " + ex.Message); }

// B6：session 序列化往返（重启恢复会话的唯一通道；API 改名只会在运行期暴露）
try
{
    var session = await agent.CreateSessionAsync();
    var json = await agent.SerializeSessionAsync(session);
    var restored = await agent.DeserializeSessionAsync(json);

    Check("B6 session 创建 / 序列化 / 反序列化往返",
        session is not null && restored is not null && json.ValueKind == JsonValueKind.Object,
        $"session={(session is null ? "null" : "ok")}, json={json.ValueKind}");
}
catch (Exception ex) { Check("B6 session 创建 / 序列化 / 反序列化往返", false, ex.GetType().Name + ": " + ex.Message); }

return Finish();

int Finish()
{
    Console.WriteLine();
    Console.WriteLine($"========== provider 锁步: {pass} PASS / {fail} FAIL ==========");
    if (fail > 0)
    {
        Console.WriteLine("升级 MAF/MEAI 时按 docs/provider-compat-matrix.md 成套升级，不要只升一个包。");
    }
    return fail == 0 ? 0 : 1;
}

/// <summary>可编排的假模型：按脚本返回，用来走通非流式 / 流式 / 工具调用三条路径。</summary>
internal sealed class ScriptedClient : IChatClient
{
    public Func<ChatOptions?, ChatResponse> Script { get; set; }
        = _ => new ChatResponse([new ChatMessage(ChatRole.Assistant, "ok")]);

    public Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        => Task.FromResult(Script(options));

    public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var response = Script(options);
        foreach (var content in response.Messages.SelectMany(m => m.Contents))
            yield return new ChatResponseUpdate(ChatRole.Assistant, [content]);
        await Task.Yield();
    }

    public object? GetService(Type serviceType, object? serviceKey = null) => null;

    public void Dispose() { }
}
