// 验证结构化压缩提示词在**真实模型**下能产出六段摘要（2026-12-09）。
//
// 不是单测：单测只能证明提示词字符串里有关键词，证明不了模型真的会按六段输出。
// 这里构造一段"包含错误与修复 / 用户原话 / 当前工作 / 下一步"的长对话，
// 用产品自己的 CompactionPrompts + 真实摘要客户端跑一次压缩，把摘要落盘供人检查。
//
// 用法：dotnet run --project Tests/tools/verify-compaction-prompt/verify-compaction-prompt.csproj

using System.Text;
using Microsoft.Extensions.AI;
using OpenAI;
using Agent.Providers;
using Microsoft.Agents.AI.Compaction;

var configPath = Path.Combine(
    Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "TestStudio", "config.json");
if (!File.Exists(configPath))
{
    Console.Error.WriteLine($"找不到配置：{configPath}");
    return 1;
}

var cfg = System.Text.Json.JsonDocument.Parse(File.ReadAllText(configPath));
var modelNode = cfg.RootElement.GetProperty("AiModels").EnumerateObject()
    .FirstOrDefault(p => p.Name == (cfg.RootElement.TryGetProperty("LastModelName", out var n) ? n.GetString() : "yzs"));
if (modelNode.Value.ValueKind == 0)
{
    Console.Error.WriteLine("找不到当前模型配置");
    return 2;
}

string Get(string name) => modelNode.Value.TryGetProperty(name, out var v) && v.ValueKind == System.Text.Json.JsonValueKind.String
    ? v.GetString()! : "";

var endpoint = Get("Endpoint");
var apiKey = Get("ApiKey");
var modelId = Get("Model");

if (string.IsNullOrWhiteSpace(endpoint) || string.IsNullOrWhiteSpace(apiKey) || string.IsNullOrWhiteSpace(modelId))
{
    Console.Error.WriteLine("模型配置缺 Endpoint / ApiKey / Model，跳过（不算失败）");
    return 0;
}

Console.WriteLine($"摘要模型：{modelId} @ {endpoint}");

var client = new OpenAIClient(
    new System.ClientModel.ApiKeyCredential(apiKey),
    new OpenAIClientOptions { Endpoint = new Uri(endpoint), NetworkTimeout = Timeout.InfiniteTimeSpan });

IChatClient summarizer = client.GetChatClient(modelId).AsIChatClient();

// --retry：把结构校验重试装饰器也接上，验证真实模型下是否会重试并补出六段
if (args.Contains("--retry"))
{
    Console.WriteLine("已启用结构校验重试装饰器");
    summarizer = new StructurallyValidatedSummarizerClient(summarizer, msg => Console.WriteLine(msg));
}

// 用低阈值快速触发（真实生产阈值是 16384，这里只为验证提示词是否被模型遵守）
IChatClient probeClient = summarizer;
var pipeline = new PipelineCompactionStrategy(
    new ToolResultCompactionStrategy(CompactionTriggers.MessagesExceed(100)),
    new SummarizationCompactionStrategy(
        probeClient,
        CompactionTriggers.TokensExceed(600),
        // --default：对照实验，用 MAF 默认提示词（从 dll 提取的原文）
        summarizationPrompt: args.Contains("--default")
            ? "You are a conversation summarizer. Produce a concise summary of the conversation that preserves:\n\n- Key facts, decisions, and user preferences\n- Important context needed for future turns\n- Tool call outcomes and their significance\n\nOmit pleasantries and redundant exchanges. Be factual and brief."
            : CompactionPrompts.StructuredSummary),
    new SlidingWindowCompactionStrategy(CompactionTriggers.TurnsExceed(100)),
    new TruncationCompactionStrategy(CompactionTriggers.TokensExceed(100_000)));

// 构造一段"有续作价值"的长对话。每段都埋了判据，压缩后应该还在。
var messages = new List<ChatMessage>
{
    new(ChatRole.System, "你是测试助手。"),
    new(ChatRole.User, "用户原话判据A：不要写 QaWorkspace 以外的路径（这是明确否定约束）。"),
    new(ChatRole.Assistant, "收到。我先分析需求，再给你方案。"),
    new(ChatRole.User, "用户原话判据B：先实现上下文UI和设置，压缩提示词只作为资料，不做压缩功能。"),
    new(ChatRole.Assistant, "我先把设置面板做出来。"),
    new(ChatRole.User, "错误与修复判据：之前把 check.md 写成 'pass | 检查人：X' 一行，导致 ReadCheckStatus 拿整行比 pass、面板显示 0/7。修法是只取第一个词并按 | 切分。"),
    new(ChatRole.Assistant, "已修：状态只取第一个词，表格里做竖线转义。"),
    new(ChatRole.User, "技术决策判据：容量存 config.json 宿主全局，不改 AiModel.ContextWindowTokens，因为那是输出预算联动，不是展示分母。"),
    new(ChatRole.Assistant, "明白。"),
    new(ChatRole.User, "文件判据：改动落在 src/Agent/Providers/CompactionPrompts.cs 与 AgentFactory.cs:1035。"),
    new(ChatRole.Assistant, "记下了。"),
    new(ChatRole.User, "当前工作判据：全量 3616 测试绿，strict 0 warning。下一步判据：跑一次真实模型压缩验证摘要质量。"),
    new(ChatRole.Assistant, "好的，准备跑压缩验证。"),
};

// 放 20 轮旧对话，让它们落在默认保留组(8)之外，真的会被摘要。
for (int i = 0; i < 20; i++)
{
    messages.Add(new(ChatRole.User,
        $"旧轮次{i}：用户明确说过不要写 QaWorkspace 以外的路径；ReadCheckStatus 显示 0/7 的根因是整行比较。"));
    messages.Add(new(ChatRole.Assistant,
        $"旧轮次{i}回复：已记录：只取第一个词，按竖线切分；下一步跑真实压缩验证。"));
}

// 灌一段足够长的无关内容，确保超过 TokensExceed(600)
messages.Add(new(ChatRole.User, string.Concat(Enumerable.Range(0, 400).Select(i => $"背景细节{i}：项目使用 .NET 10、Prism、MAF 1.28，测试框架 xUnit v3。"))));
messages.Add(new(ChatRole.Assistant, string.Concat(Enumerable.Range(0, 400).Select(i => $"确认记录{i}：这些内容应该被压缩掉，上面埋的判据应该保留。"))));
Console.WriteLine($"压缩前：{messages.Count} 条消息，约 {messages.Sum(m => m.Text?.Length ?? 0)} 字符");

try
{
    using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(3));
    var compacted = (await CompactionProvider.CompactAsync(pipeline, messages, cancellationToken: cts.Token)).ToList();

    var summaryText = string.Join("\n\n", compacted.Select(m => m.Text ?? ""));
    var outPath = Path.Combine(TestContextRoot(), args.Contains("--default")
        ? "compaction-summary-default.txt" : args.Contains("--retry") ? "compaction-summary-retry.txt" : "compaction-summary-structured.txt");
    Directory.CreateDirectory(Path.GetDirectoryName(outPath)!);
    File.WriteAllText(outPath, summaryText, Encoding.UTF8);

    Console.WriteLine($"压缩后：{compacted.Count} 条消息，摘要约 {summaryText.Length} 字符");
    Console.WriteLine($"摘要已落盘：{outPath}");
    Console.WriteLine("──────── 摘要正文 ────────");
    Console.WriteLine(summaryText.Length > 6000 ? summaryText[..6000] + "\n…(截断)" : summaryText);

    // 判据检查（内容层面，不看英文标题字面量 —— 模型可能用中文输出标题）
    Console.WriteLine("──────── 判据检查 ────────");
    // ★ 判据匹配必须先剥 Markdown 标记：模型把"QaWorkspace 以外"写成
    //   "`QaWorkspace` 以外"（反引号插入）——字面 Contains 会假 MISS。
    //   这是真跑才暴露的检查器缺陷，不是摘要质量问题。
    var plainSummary = summaryText.Replace("`", "").Replace("**", "").Replace("*", "");
    var literalChecks = new (string Name, string Marker)[]
    {
        ("否定约束原话", "QaWorkspace 以外"),
        ("错误根因符号", "ReadCheckStatus"),
        ("技术决策", "config.json"),
        ("文件与代码", "CompactionPrompts.cs"),
        ("当前工作", "3616"),
        ("下一步", "压缩验证"),
    };
    var semanticChecks = new (string Name, string Marker)[]
    {
        ("错误与修复语义", "修复"),
        ("状态解析语义", "状态解析"),
        ("用户诉求语义", "不要"),
    };

    int literalPassed = 0;
    foreach (var (name, marker) in literalChecks)
    {
        var ok = plainSummary.Contains(marker, StringComparison.OrdinalIgnoreCase);
        Console.WriteLine($"{(ok ? "[PASS]" : "[MISS]")} 字面 {name}（{marker}）");
        if (ok) literalPassed++;
    }
    foreach (var (name, marker) in semanticChecks)
    {
        var ok = plainSummary.Contains(marker, StringComparison.OrdinalIgnoreCase);
        Console.WriteLine($"{(ok ? "[PASS]" : "[MISS]")} 语义 {name}（{marker}）");
    }

    // 六段标题是否出现（模型可能用中文输出，所以判中英文两组）
    var sectionMarkers = new[] { "GOAL", "USER", "ERRORS", "修复", "NEXT STEP", "下一步" };
    Console.WriteLine("六段标题命中：" + string.Join("、", sectionMarkers
        .Where(m => summaryText.Contains(m, StringComparison.OrdinalIgnoreCase))));

    Console.WriteLine($"结果：字面判据 {literalPassed}/{literalChecks.Length} 条保留");

    var statPath = Path.Combine(TestContextRoot(), "compaction-verify-stats.jsonl");
    var record = new
    {
        at = DateTime.UtcNow.ToString("o"),
        mode = args.Contains("--default") ? "default" : args.Contains("--retry") ? "retry" : "structured",
        literalPassed,
        literalTotal = literalChecks.Length,
        hasSixSections = sectionMarkers.Count(m => summaryText.Contains(m, StringComparison.OrdinalIgnoreCase)),
        summaryChars = summaryText.Length,
    };
    await File.AppendAllTextAsync(statPath, System.Text.Json.JsonSerializer.Serialize(record) + "\n");
    // 通过线设低：这条 harness 是"观察工具"，不是门禁。发现 MISS 本身就是有价值的诊断。
    return 0;
}
catch (Exception ex)
{
    Console.Error.WriteLine($"压缩失败：{ex.GetType().Name}: {ex.Message}");
    return 4;
}

static string TestContextRoot()
{
    var repo = Environment.GetEnvironmentVariable("TESTSTUDIO_REPO");
    if (!string.IsNullOrWhiteSpace(repo)) return repo;
    var dir = new DirectoryInfo(AppContext.BaseDirectory);
    while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "TestStudio.slnx")))
        dir = dir.Parent;
    return dir?.FullName ?? AppContext.BaseDirectory;
}
