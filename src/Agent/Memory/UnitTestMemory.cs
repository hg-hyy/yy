using Agent.Services;
using Agent.Tools;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using Newtonsoft.Json;
using Core.Services;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;
using MEAI = Microsoft.Extensions.AI;

namespace Agent.Memory;

public class TestCaseRecord
{
    public string Name { get; set; } = "";
    public string TargetMethod { get; set; } = "";
    public string Framework { get; set; } = "";
    public DateTime CreatedAt { get; set; }
}
public class UnitTestContext
{
    public string? Framework { get; set; }
    public string? Language { get; set; }
    public string? AssertStyle { get; set; }
    public string? NamingStyle { get; set; }
    public string? ProjectName { get; set; }

    public List<TestCaseRecord> GeneratedTests { get; set; } = [];

    /// <summary>
    /// ★ 2026-10-31：偏好提取的尝试次数（**全局**累计，持久化到
    /// <c>autotest-memory.json</c>）。
    ///
    /// 为什么必须有计数：提取器只能从**用户原话**里抠出框架/语言/断言风格，
    /// 而绝大多数对话根本不会提这些 —— 于是"偏好没填满"这个前提永远成立，
    /// 每轮对话结束后都会额外发一次完整 LLM 请求（带系统提示 + 完整输出），
    /// 一次也不会自己停下来。用户侧的体感就是"token 省不下来"。
    ///
    /// <para><b>★★ 2026-11-15（P2，K3）：这个计数以前被当成"本会话试过了"用，
    /// 但它存在全局文件里 ⇒ 语义变成「这个产品试过了」。新会话里用户明确说
    /// 「用 pytest」也不会再提取。现在拆成两层：</b></para>
    /// <list type="bullet">
    /// <item>本字段 = **全局累计**，只做 <see cref="UnitTestMemory.MaxGlobalExtractAttempts"/>
    /// 这种防呆上限（避免"每个会话花 2 次"无限堆成本）；</item>
    /// <item><see cref="SessionExtractAttempts"/> = **本会话**次数，不落盘（见那边的说明）。</item>
    /// </list>
    /// </summary>
    public int ExtractAttempts { get; set; }

    /// <summary>
    /// ★★ 2026-11-15（P2，K3）：**本会话**的提取次数。
    ///
    /// <para>状态本身由 <c>ProviderSessionState</c> 按 <c>AgentSession</c> 存 ⇒ 天然按会话隔离；
    /// 标记 <see cref="JsonIgnoreAttribute"/> 是为了**不随 <c>autotest-memory.json</c> 落盘**：
    /// 一落盘就又变回"全局计数"，K3 立刻复现。</para>
    ///
    /// <para>代价：重启后同一会话可再试 2 次（每次输出上限 256 token），这是有意接受的
    /// ——"这个会话试过了"本就该随进程生命周期走。</para>
    /// </summary>
    [JsonIgnore]
    public int SessionExtractAttempts { get; set; }
}
public class UnitTestMemory : AIContextProvider
{
    private readonly ProviderSessionState<UnitTestContext> _state;
    private readonly IChatClient _chatClient;
    private IReadOnlyList<string>? _stateKeys;

    /// <summary>本会话的提取尝试上限（见 <see cref="UnitTestContext.SessionExtractAttempts"/>）。</summary>
    private const int MaxExtractAttempts = 2;

    /// <summary>
    /// ★ P2（K3）：全局累计上限。防"每个会话各花 2 次"无限堆成本；
    /// 它**不参与**"本会话还能不能试"的判断（那是 <see cref="UnitTestContext.SessionExtractAttempts"/> 的事）。
    /// </summary>
    private const int MaxGlobalExtractAttempts = 50;

    /// <summary>
    /// 提取请求的输出上限。它只要一个 ~40 token 的 JSON；不设上限时，
    /// 推理型模型（qwen3.7-flash / GLM 系）会先写大段思考再给 JSON，
    /// 实测单次 1.4k~4.6k 输出 token，而结果照样被判为"没提取到"。
    /// </summary>
    private const int ExtractMaxOutputTokens = 256;

    /// <summary>用户话里出现这些词才值得花一次 LLM 调用；否则提取注定返回全 null。</summary>
    private static readonly string[] PreferenceHints =
    {
        "xunit", "nunit", "mstest", "pytest", "jest", "vitest", "junit",
        "fluentassertions", "shouldly", "断言", "测试框架", "命名规范",
        "c#", "python", "typescript", "java", "项目名"
    };

    private static readonly string _persistPath = Path.Combine(
        AgentService.AppDataRoot, "autotest-memory.json");

    public UnitTestMemory(IChatClient chatClient)
    {
        _chatClient = chatClient;
        _state = new ProviderSessionState<UnitTestContext>(
            _ => LoadFromDisk(),
            nameof(UnitTestMemory));
    }

    private static UnitTestContext LoadFromDisk()
    {
        try
        {
            if (!File.Exists(_persistPath)) return new UnitTestContext();
            var json = File.ReadAllText(_persistPath);
            return JsonConvert.DeserializeObject<UnitTestContext>(json) ?? new UnitTestContext();
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[UnitTestMemory] 加载失败: {ex.Message}");
            return new UnitTestContext();
        }
    }

    private void SaveToDisk(UnitTestContext ctx)
    {
        try
        {
            Directory.CreateDirectory(AgentService.AppDataRoot);
            File.WriteAllText(_persistPath, JsonConvert.SerializeObject(ctx));
        }
        catch (Exception ex) { Debug.WriteLine($"[UnitTestMemory] 保存失败: {ex.Message}"); }
    }

    public override IReadOnlyList<string> StateKeys =>
        _stateKeys ??= [_state.StateKey];

    protected override async ValueTask StoreAIContextAsync(
        InvokedContext context, CancellationToken ct = default)
    {
        var ctx = _state.GetOrInitializeState(context.Session);

        // 只有在偏好未完整时才触发提取，避免每轮都产生额外 LLM 调用
        bool needExtract = ctx.Framework == null || ctx.Language == null || ctx.AssertStyle == null;
        if (!needExtract) return;

        // ★ 2026-10-31：尝试次数上限。上面的 needExtract 在"用户从不提框架偏好"时
        //   恒为 true —— 旧实现因此每轮都发一次 LLM 请求且永不停止。
        // ★★ 2026-11-15（P2，K3）：判据拆成「本会话」+「全局防呆」两层。
        //   旧实现只看持久化的全局 `ExtractAttempts` ⇒ 新会话里用户明明说了「用 pytest」
        //   也不会再提取，而且用户无从知晓。现在：
        //     · 本会话已试满 2 次 → 本会话不再试（会话级语义，符合直觉）；
        //     · 全局累计到 50 次 → 彻底停（防"每个会话各 2 次"无限堆成本）。
        if (ctx.SessionExtractAttempts >= MaxExtractAttempts)
        {
            if (ctx.SessionExtractAttempts == MaxExtractAttempts)   // 只在刚越界那次记一条
            {
                ctx.SessionExtractAttempts = MaxExtractAttempts + 1;
                _state.SaveState(context.Session, ctx);
                LogService.Instance.AddLog("Memory",
                    $"[UnitTestMemory] 本会话已尝试 {MaxExtractAttempts} 次仍未从对话中提取到测试偏好，"
                    + "本次会话不再追加提取调用（新会话会重新给两次机会；也可在设置里手动填写）。",
                    "notice");
            }
            return;
        }

        if (ctx.ExtractAttempts >= MaxGlobalExtractAttempts)
        {
            if (ctx.ExtractAttempts == MaxGlobalExtractAttempts)
            {
                ctx.ExtractAttempts = MaxGlobalExtractAttempts + 1;
                _state.SaveState(context.Session, ctx);
                SaveToDisk(ctx);
                LogService.Instance.AddLog("Memory",
                    $"[UnitTestMemory] 累计提取已达 {MaxGlobalExtractAttempts} 次仍未得到偏好，"
                    + "全局停止该功能（需要时可在设置里手动填写测试偏好）。",
                    "notice");
            }
            return;
        }

        // 修复：只取真实的 User 消息文本，过滤工具调用消息
        var userMessages = context.RequestMessages
            .Where(m =>
                m.Role == ChatRole.User &&
                !m.Contents.OfType<FunctionCallContent>().Any() &&
                !m.Contents.OfType<FunctionResultContent>().Any() &&
                m.Contents.OfType<TextContent>().Any(t => !string.IsNullOrWhiteSpace(t.Text)))
            .ToList();

        if (!userMessages.Any()) return;

        // 只传最后一条用户消息（减少 token 消耗和出错概率）—— 先取出来做关键词门禁
        var lastUserMsg = userMessages.Last();
        var lastUserText = lastUserMsg.Text ?? "";

        // ★ 2026-11-01：关键词门禁。用户只是「打开某某文档 / 改个版本号」时，
        //   这条消息里不可能有框架偏好，提取必然返回全 null —— 但旧实现照样发请求、
        //   照样烧掉一次尝试额度。实测一轮简单对话里这类调用输出 1.4k~4.6k token。
        if (!PreferenceHints.Any(h => lastUserText.Contains(h, StringComparison.OrdinalIgnoreCase)))
            return;

        try
        {
            // ★ 记账必须在调用之前：无论这次调用成功、返回 null 还是抛异常，
            //   它都已经烧掉了一次请求，不算数就会退化成"无限重试"。
            //   ★ K3：两个计数一起涨 —— 会话级决定"本会话还试不试"，全局级只做防呆上限。
            ctx.SessionExtractAttempts++;
            ctx.ExtractAttempts++;
            _state.SaveState(context.Session, ctx);
            SaveToDisk(ctx);

            var result = await _chatClient.GetResponseAsync(
                [lastUserMsg],
                new ChatOptions
                {
                    ResponseFormat = MEAI.ChatResponseFormat.Json,
                    MaxOutputTokens = ExtractMaxOutputTokens,
                    Instructions = """
                        从用户消息中提取测试框架偏好。只返回 JSON，不要任何解释。
                        格式：{"Framework":"xUnit","Language":"C#","AssertStyle":"FluentAssertions","NamingStyle":"GivenWhenThen","ProjectName":null}
                        如果某字段未提及，返回 null。
                        Framework 只能是: xUnit / NUnit / MSTest / pytest / jest / null
                        Language 只能是: C# / Python / TypeScript / Java / null
                        AssertStyle 只能是: FluentAssertions / Shouldly / assert / null
                        NamingStyle 只能是: GivenWhenThen / MethodName_Scenario / null
                        """
                },
                cancellationToken: ct);

            var rawJson = CleanJsonString(result.Text ?? "");
            if (string.IsNullOrWhiteSpace(rawJson) || rawJson == "{}") return;

            var extracted = JsonConvert.DeserializeObject<UnitTestContext>(rawJson);
            if (extracted != null)
            {
                bool changed = false;
                if (ctx.Framework == null && extracted.Framework != null)
                { ctx.Framework = extracted.Framework; changed = true; }
                if (ctx.Language == null && extracted.Language != null)
                { ctx.Language = extracted.Language; changed = true; }
                if (ctx.AssertStyle == null && extracted.AssertStyle != null)
                { ctx.AssertStyle = extracted.AssertStyle; changed = true; }
                if (ctx.NamingStyle == null && extracted.NamingStyle != null)
                { ctx.NamingStyle = extracted.NamingStyle; changed = true; }
                if (ctx.ProjectName == null && extracted.ProjectName != null)
                { ctx.ProjectName = extracted.ProjectName; changed = true; }

                if (changed)
                {
                    _state.SaveState(context.Session, ctx);
                    SaveToDisk(ctx);
                }
            }
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[UnitTestMemory] 结构化提取失败（已跳过）: {ex.Message}");
        }
    }

    private static string CleanJsonString(string input)
    {
        if (string.IsNullOrWhiteSpace(input)) return "{}";
        var match = Regex.Match(input, @"```(?:json)?\s*([\s\S]*?)\s*```");
        if (match.Success) return match.Groups[1].Value.Trim();
        // 尝试直接找 JSON 对象
        var objMatch = Regex.Match(input, @"\{[\s\S]*\}");
        return objMatch.Success ? objMatch.Value.Trim() : "{}";
    }

    public void RecordGeneratedTest(
        AgentSession session, string testName,
        string targetMethod, string framework)
    {
        var ctx = _state.GetOrInitializeState(session);
        if (ctx.GeneratedTests.Any(t => t.Name == testName && t.TargetMethod == targetMethod))
            return;

        ctx.GeneratedTests.Add(new TestCaseRecord
        {
            Name = testName,
            TargetMethod = targetMethod,
            Framework = framework,
            CreatedAt = DateTime.UtcNow,
        });

        _state.SaveState(session, ctx);
        SaveToDisk(ctx);
    }

    protected override ValueTask<AIContext> ProvideAIContextAsync(
        InvokingContext context, CancellationToken ct = default)
    {
        var ctx = _state.GetOrInitializeState(context.Session);
        var parts = new List<string>(2);

        // ── 偏好：**每轮都给**（Instructions 不进历史，跳过注入 = 第 2 轮起模型失忆）
        if (ctx.Framework is not null)
        {
            parts.Add(
                $"[测试偏好] 框架:{ctx.Framework}" +
                $" 语言:{ctx.Language ?? "未指定"}" +
                $" 断言:{ctx.AssertStyle ?? "默认"}" +
                (ctx.NamingStyle is not null ? $" 命名:{ctx.NamingStyle}" : ""));
        }

        // ── 去重列表：只发新增部分 
        int prevCount = SessionInjectionTracker.SwapCount(
            context.Session, "unit_cases", ctx.GeneratedTests.Count);

        var newCases = ctx.GeneratedTests.Skip(prevCount).ToList();

        if (newCases.Count > 0)
        {
            parts.Add($"[新增用例-勿重复] {string.Join(", ", newCases.Select(c => c.Name))}");
        }
        else if (prevCount == 0 && ctx.GeneratedTests.Count > 0)
        {
            // 首次注入但已有历史用例（磁盘恢复）
            var recent = ctx.GeneratedTests.TakeLast(3);
            parts.Add($"[已有用例-勿重复] {string.Join(", ", recent.Select(c => c.Name))}");
        }

        return ValueTask.FromResult(
            parts.Count > 0
                ? new AIContext { Instructions = string.Join("\n", parts) }
                : new AIContext());
    }

    public UnitTestContext GetContext(AgentSession session) =>
        _state.GetOrInitializeState(session);

    public void ClearPersisted(AgentSession session)
    {
        var empty = new UnitTestContext();
        _state.SaveState(session, empty);
        SaveToDisk(empty);
    }
}

