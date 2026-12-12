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

public class TotalTestContext
{
    // 有合理默认值的字段
    public string ScriptLanguage { get; set; } = "C#";
    public string AutomationLibrary { get; set; } = "Playwright";

    // 需要从对话中学习的字段
    public string? BusinessDomain { get; set; }
    public string? ScriptPattern { get; set; }
    public string? BugSystem { get; set; }

    /// <summary>
    /// ★ 2026-10-31：偏好提取的尝试次数（持久化）。
    /// 与 UnitTestContext.ExtractAttempts 同因同解：提取只认用户原话，
    /// 没人提业务领域时 `BusinessDomain == null` 永远成立 ⇒ 旧实现每轮都追加一次
    /// 完整 LLM 请求，永不停歇。达到上限即放弃。
    /// </summary>
    public int ExtractAttempts { get; set; }
}
public class TotalTestMemory : AIContextProvider
{
    private readonly ProviderSessionState<TotalTestContext> _state;
    private readonly IChatClient _chatClient;
    private IReadOnlyList<string>? _stateKeys;

    /// <summary>偏好提取最多尝试几次（见 <see cref="TotalTestContext.ExtractAttempts"/>）。</summary>
    private const int MaxExtractAttempts = 2;

    /// <summary>提取请求的输出上限（它只需要一个几十 token 的 JSON，见 UnitTestMemory 同名字段）。</summary>
    private const int ExtractMaxOutputTokens = 256;

    /// <summary>用户话里出现这些词才值得花一次 LLM 调用；否则提取注定返回全 null。</summary>
    private static readonly string[] PreferenceHints =
    {
        "playwright", "selenium", "cypress", "pageobject", "page object",
        "禅道", "zentao", "jira", "业务域", "脚本语言", "自动化库",
        "c#", "python", "typescript", "java"
    };

    private static readonly string _persistPath = Path.Combine(
        AgentService.AppDataRoot, "automation-preferences.json");

    public TotalTestMemory(IChatClient chatClient)
    {
        _chatClient = chatClient;
        _state = new ProviderSessionState<TotalTestContext>(
            _ => LoadFromDisk(),
            nameof(TotalTestMemory));
    }

    private static TotalTestContext LoadFromDisk()
    {
        if (!File.Exists(_persistPath)) return new TotalTestContext();
        try
        {
            return JsonConvert.DeserializeObject<TotalTestContext>(
                       File.ReadAllText(_persistPath)) ?? new TotalTestContext();
        }
        catch { return new TotalTestContext(); }
    }

    private void SaveToDisk(TotalTestContext ctx)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_persistPath)!);
        File.WriteAllText(_persistPath,
            JsonConvert.SerializeObject(ctx, Formatting.Indented));
    }

    public override IReadOnlyList<string> StateKeys =>
        _stateKeys ??= [_state.StateKey];

    protected override async ValueTask StoreAIContextAsync(
        InvokedContext context, CancellationToken ct = default)
    {
        var ctx = _state.GetOrInitializeState(context.Session);

        // 修复：只有在有明显业务/技术偏好信息缺失时才提取，避免无谓 LLM 调用
        bool needExtract =
            ctx.ScriptLanguage == "C#" && ctx.AutomationLibrary == "Playwright" &&
            ctx.BusinessDomain == null;  // 使用默认值时才尝试提取

        if (!needExtract) return;

        // ★ 2026-10-31：尝试上限，见 TotalTestContext.ExtractAttempts 的说明
        if (ctx.ExtractAttempts >= MaxExtractAttempts)
        {
            if (ctx.ExtractAttempts == MaxExtractAttempts)
            {
                ctx.ExtractAttempts = MaxExtractAttempts + 1;
                _state.SaveState(context.Session, ctx);
                SaveToDisk(ctx);
                LogService.Instance.AddLog("Memory",
                    $"[TotalTestMemory] 已尝试 {MaxExtractAttempts} 次仍未提取到自动化偏好，"
                    + "停止每次对话追加一次提取调用。", "notice");
            }
            return;
        }

        var userMessages = context.RequestMessages
            .Where(m =>
                m.Role == ChatRole.User &&
                !m.Contents.OfType<FunctionCallContent>().Any() &&
                !m.Contents.OfType<FunctionResultContent>().Any() &&
                m.Contents.OfType<TextContent>().Any(t => !string.IsNullOrWhiteSpace(t.Text)))
            .ToList();

        if (!userMessages.Any()) return;

        var lastUserMsg = userMessages.Last();

        // ★ 2026-11-01：关键词门禁（同 UnitTestMemory）——没聊技术栈就别发请求
        var lastUserText = lastUserMsg.Text ?? "";
        if (!PreferenceHints.Any(h => lastUserText.Contains(h, StringComparison.OrdinalIgnoreCase)))
            return;

        try
        {
            // 记账在调用之前：无论成功/失败/异常，这次请求都已经花掉了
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
                        从用户消息提取自动化测试偏好。只返回 JSON，不要任何解释。
                        格式：{"ScriptLanguage":null,"AutomationLibrary":null,"BusinessDomain":null,"ScriptPattern":null,"BugSystem":null}
                        只在消息中明确提及时才填写，否则返回 null。
                        ScriptLanguage: C# / Python / TypeScript / Java / null
                        AutomationLibrary: Playwright / Selenium / Cypress / null
                        ScriptPattern: PageObjectModel / Linear / null
                        BugSystem: ZenTao / Jira / null
                        """
                },
                cancellationToken: ct);
            var rawJson = CleanJsonString(result.Text ?? "");
            if (string.IsNullOrWhiteSpace(rawJson) || rawJson == "{}") return;

            var extracted = JsonConvert.DeserializeObject<TotalTestContext>(rawJson);
            if (extracted != null)
            {
                bool changed = false;
                if (extracted.ScriptLanguage != null && ctx.ScriptLanguage == "C#")
                { ctx.ScriptLanguage = extracted.ScriptLanguage; changed = true; }
                if (extracted.AutomationLibrary != null && ctx.AutomationLibrary == "Playwright")
                { ctx.AutomationLibrary = extracted.AutomationLibrary; changed = true; }
                if (ctx.BusinessDomain == null && extracted.BusinessDomain != null)
                { ctx.BusinessDomain = extracted.BusinessDomain; changed = true; }
                if (ctx.ScriptPattern == null && extracted.ScriptPattern != null)
                { ctx.ScriptPattern = extracted.ScriptPattern; changed = true; }
                if (ctx.BugSystem == null && extracted.BugSystem != null)
                { ctx.BugSystem = extracted.BugSystem; changed = true; }

                if (changed)
                {
                    _state.SaveState(context.Session, ctx);
                    SaveToDisk(ctx);
                }
            }
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[TotalTestMemory] 结构化提取失败（已跳过）: {ex.Message}");
        }
    }

    private static string CleanJsonString(string input)
    {
        if (string.IsNullOrWhiteSpace(input)) return "{}";
        var match = Regex.Match(input, @"```(?:json)?\s*([\s\S]*?)\s*```");
        if (match.Success) return match.Groups[1].Value.Trim();
        var objMatch = Regex.Match(input, @"\{[\s\S]*\}");
        return objMatch.Success ? objMatch.Value.Trim() : "{}";
    }

    protected override ValueTask<AIContext> ProvideAIContextAsync(
        InvokingContext context, CancellationToken ct = default)
    {
        var ctx = _state.GetOrInitializeState(context.Session);

        // ★ 2026-10-31：**取消指纹去重**。
        //   旧实现按 "语言|库|业务域|模式|缺陷系统" 比对，没变就整段不注入。
        //   但 Instructions 只对本次请求有效、不进对话历史 ⇒ 第 2 轮起模型就看不到
        //   这些偏好，只能凭上一轮自己的复述去猜。这段只有几十个字符，
        //   每轮给一次远比"模型偶尔写错语言"便宜。
        var sb = new StringBuilder("[自动化测试偏好]\n");
        sb.AppendLine($"脚本语言: {ctx.ScriptLanguage}");
        sb.AppendLine($"自动化库: {ctx.AutomationLibrary}");
        if (ctx.BusinessDomain != null) sb.AppendLine($"业务域: {ctx.BusinessDomain}");
        if (ctx.ScriptPattern != null) sb.AppendLine($"脚本模式: {ctx.ScriptPattern}");
        if (ctx.BugSystem != null) sb.AppendLine($"缺陷系统: {ctx.BugSystem}");

        return ValueTask.FromResult(new AIContext
        {
            Instructions = sb.ToString().TrimEnd()
        });
    }

    public TotalTestContext GetContext(AgentSession session) =>
        _state.GetOrInitializeState(session);

    public void UpdateContext(AgentSession session, Action<TotalTestContext> updater)
    {
        var ctx = _state.GetOrInitializeState(session);
        updater(ctx);
        _state.SaveState(session, ctx);
        SaveToDisk(ctx);
        // 注意：这里原先调 SessionInjectionTracker.Invalidate(session, "total_pref")
        // 让"下一轮重新注入"。现在每轮都注入，不需要失效动作了。
    }
}

