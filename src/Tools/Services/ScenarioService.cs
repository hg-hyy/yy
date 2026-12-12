using Core.Enums;
using Core.IAgentService;
using Core.Interfaces;
using Core.Models;
using Core.Services;
using System.Text.RegularExpressions;

namespace Tools.Services;

public class ScenarioService
{
    private readonly Dictionary<string, string> _scenarioContext = new();
    private readonly IApiRepository _apiRepository;
    private readonly HttpService _httpService;
    private readonly MqttService _mqttService;
    private readonly WebSocketService _wsService;
    private readonly IFlowAutomation _flowAutomation;
    private readonly IStorageService _storage;

    /// <summary>
    /// 工业协议步骤的执行器：整条场景共用一条链路与一个变量池。
    /// 协议/操作/参数名一律来自 provider 描述子 ⇒ 加新协议不用改场景解析。
    /// </summary>
    private readonly ProtocolStepRunner _protocol = new("业务场景");

    /// <summary>
    /// 场景引用「接口资产」时，如果那条接口是 ProtocolKit 类型（Modbus/S7…），走这个入口。
    /// 与 _protocol 是两个会话（接口资产可能被多个场景复用），互不干扰。
    /// </summary>
    private readonly ProtocolKitApiService _kitApi = new();


    private static readonly string[] StepKeywords = { "Given", "When", "Then", "And" };

    /// <summary>
    /// 「验证当前 URL 包含/等于 xxx」这类步骤的本地判据。
    /// 为什么不交给 AI 规划：动作清单里如果没这一项，模型只能猜选择器或干脆编一个
    /// 不支持的动作，断言就变成"看心情"。地址是真值，直接读当前页面地址比对最可靠。
    /// </summary>
    private static readonly Regex UrlAssertRegex = new(
        @"(?:URL|url|地址|网址)[^""'\r\n]{0,12}?(包含|含有|包括|等于|为)\s*[""“']?([^""“”'\s，。；]+)",
        RegexOptions.Compiled);

    /// <summary>步骤里选择器两侧的引号：ASCII 双引号或中文弯引号</summary>
    private const string Q = "(?:\"|\u201C)";
    private const string QClose = "(?:\"|\u201D)";
    private const string NotQ = "[^\"\u201D]";

    /// <summary>「在 "选择器" 输入 "值"」——外层用双引号，选择器内部的引号用单引号</summary>
    private static readonly Regex SelectorInputRegex = new(
        Q + "(" + NotQ + "+)" + QClose + @"\s*(?:中|里)?\s*输入\s*" + Q + "(" + NotQ + "*)" + QClose,
        RegexOptions.Compiled);

    /// <summary>「输入 "值" 到 "选择器"」</summary>
    private static readonly Regex InputToSelectorRegex = new(
        @"输入\s*" + Q + "(" + NotQ + "*)" + QClose + @"\s*(?:到|至|于)\s*" + Q + "(" + NotQ + "+)" + QClose,
        RegexOptions.Compiled);

    /// <summary>「点击 "选择器"」——只认双引号，避免把「点击「登录」按钮」这类自然语言误判成选择器</summary>
    private static readonly Regex ClickSelectorRegex = new(
        @"(?:点击|点选|单击)\s*" + Q + "(" + NotQ + "+)" + QClose,
        RegexOptions.Compiled);


    private IAgentFactory _agentFactory;
    private IAgentService _agentService;
    private IAgentService _uiPlanner;

    // 用于在步骤之间传递数据（如 Token、提取的 ID 等）

    public ScenarioService(
        IAgentFactory agentFactory,
        IApiRepository apiRepository,
        HttpService httpService,
        MqttService mqttService,
        WebSocketService wsService,
        IFlowAutomation flowAutomation,
        IStorageService storage)
    {
        _agentFactory = agentFactory;
        _apiRepository = apiRepository;
        _httpService = httpService;
        _mqttService = mqttService;
        _wsService = wsService;
        _flowAutomation = flowAutomation;
        _storage = storage;
    }


    // 解析
    public ScenarioModel Parse(string content)
    {
        content ??= string.Empty;
        var scenario = new ScenarioModel();

        // ✅ 关键点 1：使用 StringSplitOptions.None，保留所有行（包括空行）以确保索引准确
        var lines = content.Split(new[] { "\r\n", "\r", "\n" }, StringSplitOptions.None);

        // ✅ 关键点 2：使用 for 循环通过索引记录原始行号
        for (int i = 0; i < lines.Length; i++)
        {
            var rawLine = lines[i];
            var l = rawLine.Trim();

            // 编辑器通常是 1-based (从1开始计数)
            int currentLineNumber = i + 1;

            if (string.IsNullOrWhiteSpace(l)) continue;

            // 1. 解析 Feature
            if (l.StartsWith("Feature:"))
            {
                scenario.FeatureName = l.Replace("Feature:", "").Trim();
                continue;
            }

            // 2. 解析 Scenario
            if (l.StartsWith("Scenario:"))
            {
                scenario.Name = l.Replace("Scenario:", "").Trim();
                continue;
            }

            // 3. 解析 Steps (Given, When, Then, And)
            //    关键字必须独立成词（后接空白或行尾），否则 "Android ..." 会被误判成 And 步骤
            string keyword = null;
            foreach (var kw in StepKeywords)
            {
                if (l.StartsWith(kw, StringComparison.Ordinal)
                    && (l.Length == kw.Length || char.IsWhiteSpace(l[kw.Length])))
                {
                    keyword = kw;
                    break;
                }
            }

            if (keyword != null)
            {
                scenario.Steps.Add(new ScenarioStepModel
                {
                    Keyword = keyword,
                    Text = l.Length > keyword.Length ? l[keyword.Length..].Trim() : "",
                    // ✅ 注入解析时的真实行号
                    LineNumber = currentLineNumber
                });
            }
        }

        return scenario;
    }


    /// <summary>
    /// 执行整个场景
    /// </summary>
    public async Task RunScenario(ScenarioModel scenario)
    {
        _scenarioContext.Clear();
        _protocol.Vars.Clear();
        _protocol.CloseSessions();
        await _kitApi.DisconnectAsync();

        LogScenarioModel();

        LogService.Instance.AddLog("Engine", $"开始执行场景: {scenario.Name}");

        bool stopped = false;
        foreach (var step in scenario.Steps)
        {
            if (stopped)
            {
                step.Status = StepStatus.Skipped;
                step.Log = "前序步骤未通过，已跳过。";
                continue;
            }

            step.Status = StepStatus.Running;
            step.Log = "正在分析步骤...";

            bool success;
            try
            {
                success = await DispatchStep(step);
            }
            catch (Exception ex)
            {
                // 单步异常（AI 不可用、网络中断等）不能让步骤永久停在 Running
                step.Status = StepStatus.Failed;
                step.Log = $"步骤执行异常: {ex.Message}{DescribeModelError(ex)}";
                LogService.Instance.AddLog("Engine", $"步骤异常: {step.Text} — {ex.Message}", "error");
                stopped = true;
                continue;
            }

            if (step.Status == StepStatus.Blocked)
            {
                LogService.Instance.AddLog("Engine", $"步骤阻塞: {step.Text}（{step.Log}）", "warning");
                stopped = true;
            }
            else if (success)
            {
                step.Status = StepStatus.Passed;
                LogService.Instance.AddLog("Engine", $"步骤通过: {step.Text}", "success");
            }
            else
            {
                step.Status = StepStatus.Failed;
                LogService.Instance.AddLog("Engine", $"步骤失败: {step.Text}", "error");
                stopped = true; // 发现失败即停止执行
            }
        }

        // 场景跑完释放协议链路：陈旧的 PLC 连接会占住从站，影响下一次运行
        _protocol.CloseSessions();
        await _kitApi.DisconnectAsync();
    }

    /// <summary>
    /// 执行前把「这次到底用哪个模型」写进日志。
    /// 业务场景的 AI 步骤走 General 槽：该槽没有激活模型时，解析器会回退到同类型第一个配置，
    /// 可能是一个早已失效的令牌 —— 旧实现下用户只看到"步骤失败/没反应"，日志里查不到原因。
    /// </summary>
    private void LogScenarioModel()
    {
        try
        {
            var cfg = AiModelResolver.Resolve(
                _storage.ConfigModel.AiModels, AiTaskType.General, _storage.ConfigModel.LastModelName);
            if (cfg == null) return;

            LogService.Instance.AddLog("Engine",
                $"AI 步骤模型: {cfg.Model}（{cfg.Endpoint}，类型 General{(cfg.IsActive ? "" : "，未激活")}）",
                cfg.IsActive ? "info" : "warning");

            if (!cfg.IsActive)
            {
                LogService.Instance.AddLog("Engine",
                    "General 类型下没有已激活的模型，已回退到上述配置；若步骤因 401/403/429 失败，"
                    + "请到「AI配置」把 General 类型下可用的模型勾选激活。", "warning");
            }
        }
        catch (Exception ex)
        {
            LogService.Instance.AddLog("Engine", $"读取 AI 模型配置失败: {ex.Message}", "warning");
        }
    }

    /// <summary>把模型侧的鉴权/额度错误翻译成人能直接照做的提示。</summary>
    private static string DescribeModelError(Exception ex)
    {
        string m = ex.Message ?? "";
        if (m.Contains("429") || m.Contains("余额不足") || m.Contains("quota", StringComparison.OrdinalIgnoreCase))
            return "\n（模型额度不足或触发限流：请到「AI配置」更换模型或充值）";
        if (m.Contains("401") || m.Contains("403") || m.Contains("InvalidToken", StringComparison.OrdinalIgnoreCase)
            || m.Contains("invalid_api_key", StringComparison.OrdinalIgnoreCase)
            || m.Contains("无效的Token"))
            return "\n（模型鉴权失败：当前模型的 API Key 无效/过期，请到「AI配置」更换可用模型）";
        return "";
    }

    /// <summary>
    /// 步骤分发器：判断步骤类型并分发给不同的处理器
    /// </summary>
    private async Task<bool> DispatchStep(ScenarioStepModel step)
    {
        string fullText = step.Text.Trim();

        // 0. 逻辑分支：工业协议设备读写（数采网关、PLC、仪表…）
        //    写法：调用协议 "modbus_tcp.read_holding_registers" 参数 {address:42, count:1, output:hr42}
        //    语法与参数表都在 ProtocolStepRunner 里，由 provider 描述子决定 ⇒ 这里不认任何具体协议。
        if (fullText.Contains("协议") && !fullText.Contains("接口"))
        {
            return await HandleProtocolStep(step, fullText);
        }

        // 1. 逻辑分支：调用预定义的 API 接口资产
        // 匹配模式：调用接口 "登录接口" 或 执行接口 "查询余额"
        var apiMatch = Regex.Match(fullText, @"(?:调用|执行)接口\s*[""'](.+?)[""']");
        if (apiMatch.Success)
        {
            string apiName = apiMatch.Groups[1].Value;
            return await HandleApiStep(step, apiName);
        }

        // 2. 逻辑分支：AI 验证/断言
        //    有接口返回数据时按接口内容断言；纯 UI 场景（没有接口上下文）的 Then
        //    必须走浏览器断言，否则会拿"无最近接口数据"去判失败。
        bool hasApiContext = _scenarioContext.ContainsKey("LastResponse");
        if (fullText.StartsWith("验证") || fullText.StartsWith("断言") || step.Keyword == "Then")
        {
            if (hasApiContext) return await HandleAiAssertionStep(step);
            return await HandleAiAgentStep(step);
        }

        // 3. 逻辑分支：通用的 AI 自动化操作 (UI 操作)
        // 凡是不符合上述模式的，都交给 AI Agent 根据提示词操作浏览器
        return await HandleAiAgentStep(step);
    }

    /// <summary>
    /// 协议步骤：整行文本交给 ProtocolStepRunner，读到的值写回场景上下文
    /// （后续步骤的 {{变量}}、接口资产与断言都能取）。失败判定看返回文案里的失败标记。
    /// </summary>
    private async Task<bool> HandleProtocolStep(ScenarioStepModel step, string fullText)
    {
        step.Log = $"正在调用协议步骤: {fullText}";

        string text = await _protocol.RunStepAsync(fullText, CancellationToken.None);

        // 变量名与流程引擎一致 ⇒ 同一次读数在场景、流程、断言里是同一个键
        foreach (var (key, value) in _protocol.Vars) _scenarioContext[key] = value;

        bool ok = !text.Contains("失败");
        step.Log = text;
        return ok;
    }

    /// <summary>
    /// 处理 API 调用步骤
    /// </summary>
    private async Task<bool> HandleApiStep(ScenarioStepModel step, string apiName)
    {
        step.Log = $"正在检索接口资产: {apiName}...";
        var apiModel = await _apiRepository.FindApiByNameAsync(apiName);

        if (apiModel == null)
        {
            step.Log = $"错误：在资源管理器中未找到名为 [{apiName}] 的接口定义。";
            return false;
        }

        // 变量替换：将 Context 中的值替换到 API 请求中（如 {{token}}）
        ApplyContextToApi(apiModel);

        var response = new ApiResponseModel();
        step.Log = $"正在发起 {apiModel.Protocol} 请求...";

        try
        {
            switch (apiModel.Protocol)
            {
                case ApiProtocol.HTTP:
                    await _httpService.ExecuteAsync(apiModel, response, CancellationToken.None);
                    break;
                case ApiProtocol.MQTT:
                    await _mqttService.ExecuteAsync(apiModel, response, CancellationToken.None);
                    break;
                case ApiProtocol.WebSocket:
                    await _wsService.ExecuteAsync(apiModel, response, CancellationToken.None);
                    break;
                case ApiProtocol.ProtocolKit:
                    await _kitApi.ExecuteAsync(apiModel, response, CancellationToken.None);
                    break;
            }

            // 将响应内容存入 Context 供后续步骤使用（简单实现：存入 RawBody）
            UpdateContextFromResponse(apiName, response);

            step.Log = $"接口返回码: {response.StatusCode}\n响应预览: {Truncate(response.RawBody)}";
            return response.Status == ApiTestStatus.Success;
        }
        catch (Exception ex)
        {
            step.Log = $"接口执行崩溃: {ex.Message}";
            return false;
        }
    }

    /// <summary>
    /// 处理 AI 断言步骤 (逻辑判断)
    /// </summary>
    private async Task<bool> HandleAiAssertionStep(ScenarioStepModel step)
    {
        step.Log = "正在利用 AI 进行逻辑验证...";

        // 获取最近一次 API 的返回作为上下文
        string lastResponse = _scenarioContext.GetValueOrDefault("LastResponse", "无最近接口数据");

        string prompt = $"根据以下接口返回内容，验证是否符合预期：\n" +
                        $"【预期】: {step.Text}\n" +
                        $"【实际接口返回数据】: {lastResponse}\n" +
                        $"请直接回复 [PASS] 或 [FAIL: 错误原因]";

        _agentService = _agentFactory.CreateGeneralAgent("ScenarioAgent", "你是一个业务场景测试专家");
        string aiResult = await _agentService.SendAsync(prompt);

        // 先判 FAIL：避免 "FAIL: 期望包含 PASS" 这类回答被当成通过
        bool passed = !aiResult.Contains("FAIL", StringComparison.OrdinalIgnoreCase)
                      && aiResult.Contains("PASS", StringComparison.OrdinalIgnoreCase);

        if (passed)
        {
            step.Log = $"AI 验证通过: {aiResult}";
            return true;
        }
        else
        {
            step.Log = $"AI 验证失败: {aiResult}";
            return false;
        }
    }

    /// <summary>
    /// 处理 AI Agent 步骤 (UI 自动化)：由 AI 产出动作序列，再通过 IFlowAutomation 真实执行。
    /// 浏览器不可用时标记 Blocked（而非伪装成通过），便于运行结果如实反映环境问题。
    /// </summary>
    private async Task<bool> HandleAiAgentStep(ScenarioStepModel step)
    {
        // 明确写了「URL 包含 xxx」的步骤先本地判定：读当前地址即可，不需要规划、也不会猜选择器
        if (TryExtractUrlAssertion(step.Text, out var expectedUrlPart, out var urlExact))
            return await AssertCurrentUrl(step, expectedUrlPart, urlExact);

        // 步骤里显式写了 URL：先导航，避免让 AI 去猜
        var url = ExtractUrl(step.Text);
        if (url != null)
        {
            step.Log = $"正在打开页面: {url}";
            var ready = await _flowAutomation.EnsureReadyAsync("chromium", CancellationToken.None);
            if (!ready.Success) return Block(step, $"浏览器不可用: {ready.Message}");

            var nav = await _flowAutomation.NavigateAsync(url, CancellationToken.None);
            step.Log = nav.Message;
            return nav.Success;
        }

        // 步骤里写了明确的 CSS 选择器：本地执行，不让 AI 猜选择器
        if (await TryExecuteSelectorStepAsync(step) is { } selectorResult)
            return selectorResult;

        step.Log = "AI 正在规划浏览器操作...";
        IReadOnlyList<UiAction> actions;
        try
        {
            actions = await PlanUiActionsAsync(step.Text);
        }
        catch (Exception ex)
        {
            return Block(step, $"AI 规划失败: {ex.Message}{DescribeModelError(ex)}");
        }

        if (actions.Count == 0)
            return Block(step, "AI 未返回可执行的浏览器动作，请把步骤写得更具体（含按钮/输入框文案）。");

        var ensure = await _flowAutomation.EnsureReadyAsync("chromium", CancellationToken.None);
        if (!ensure.Success) return Block(step, $"浏览器不可用: {ensure.Message}");

        var logs = new List<string>();
        foreach (var action in actions)
        {
            var result = await ExecuteUiActionAsync(action, CancellationToken.None);
            logs.Add($"{action.Action}: {result.Message}");

            if (!result.Success)
            {
                step.Log = string.Join("\n", logs);
                return false;
            }
        }

        step.Log = "AI Agent 已完成浏览器操作。\n" + string.Join("\n", logs);
        return true;
    }

    private async Task<IReadOnlyList<UiAction>> PlanUiActionsAsync(string stepText)
    {
        _uiPlanner ??= _agentFactory.CreateGeneralAgent(
            "ScenarioUiPlanner",
            "你是浏览器自动化执行器。只输出 JSON 动作数组，不要输出解释、Markdown 代码块或多余文字。");

        string prompt =
            "根据步骤描述输出浏览器动作 JSON 数组（只输出数组）。每个动作形如：\n" +
            "{\"action\":\"goto\",\"url\":\"https://...\"}\n" +
            "{\"action\":\"click\",\"selector\":\"CSS 选择器\"}\n" +
            "{\"action\":\"input\",\"selector\":\"CSS 选择器\",\"value\":\"文本\"}\n" +
            "{\"action\":\"select\",\"selector\":\"CSS 选择器\",\"value\":\"选项值\"}\n" +
            "{\"action\":\"wait\",\"selector\":\"CSS 选择器\",\"timeout\":10000}\n" +
            "{\"action\":\"scroll\",\"selector\":\"CSS 选择器或空\",\"direction\":\"down\",\"amount\":600}\n" +
            "{\"action\":\"getText\",\"selector\":\"CSS 选择器\"}\n" +
            "{\"action\":\"assertText\",\"selector\":\"CSS 选择器\",\"value\":\"期望包含的文本\"}\n" +
            "{\"action\":\"assertUrl\",\"value\":\"期望地址包含的片段\"}\n" +
            "{\"action\":\"screenshot\",\"value\":\"保存路径(可空)\"}\n" +
            "如果步骤是验证/断言（Then、验证、断言）：校验页面地址用 assertUrl，校验元素文字用 assertText（必要时先 wait 等元素出现）。\n" +
            $"当前页面: {(_flowAutomation.CurrentUrl is { Length: > 0 } current ? current : "未打开")}\n" +
            $"步骤: {stepText}";

        string reply = await _uiPlanner.SendAsync(prompt);
        return ParseUiActions(reply);
    }

    private static IReadOnlyList<UiAction> ParseUiActions(string reply)
    {
        if (string.IsNullOrWhiteSpace(reply)) return Array.Empty<UiAction>();

        int start = reply.IndexOf('[');
        int end = reply.LastIndexOf(']');
        string json = start >= 0 && end > start ? reply.Substring(start, end - start + 1) : null;

        if (json == null)
        {
            // 模型只返回了单个动作对象时也接受
            int objStart = reply.IndexOf('{');
            int objEnd = reply.LastIndexOf('}');
            if (objStart < 0 || objEnd <= objStart) return Array.Empty<UiAction>();
            json = "[" + reply.Substring(objStart, objEnd - objStart + 1) + "]";
        }

        try
        {
            var array = Newtonsoft.Json.Linq.JArray.Parse(json);
            return array.OfType<Newtonsoft.Json.Linq.JObject>()
                .Select(o => new UiAction(
                    (string?)o["action"] ?? "",
                    (string?)o["url"],
                    (string?)o["selector"],
                    (string?)o["value"],
                    (string?)o["direction"],
                    o.Value<int?>("amount"),
                    o.Value<int?>("timeout")))
                .Where(a => !string.IsNullOrWhiteSpace(a.Action))
                .ToList();
        }
        catch
        {
            return Array.Empty<UiAction>();
        }
    }

    private async Task<FlowAutomationResult> ExecuteUiActionAsync(UiAction action, CancellationToken ct)
    {
        switch (action.Action.Trim().ToLowerInvariant())
        {
            case "goto":
            case "navigate":
                if (string.IsNullOrWhiteSpace(action.Url))
                    return FlowAutomationResult.Fail("goto 缺少 url");
                return await _flowAutomation.NavigateAsync(action.Url, ct);

            case "click":
                if (string.IsNullOrWhiteSpace(action.Selector))
                    return FlowAutomationResult.Fail("click 缺少 selector");
                return await _flowAutomation.ClickAsync(action.Selector, ct);

            case "input":
            case "fill":
                if (string.IsNullOrWhiteSpace(action.Selector))
                    return FlowAutomationResult.Fail("input 缺少 selector");
                return await _flowAutomation.InputAsync(action.Selector, action.Value ?? "", ct);

            case "select":
                if (string.IsNullOrWhiteSpace(action.Selector))
                    return FlowAutomationResult.Fail("select 缺少 selector");
                return await _flowAutomation.SelectAsync(action.Selector, action.Value ?? "", ct);

            case "wait":
                if (string.IsNullOrWhiteSpace(action.Selector))
                    return FlowAutomationResult.Fail("wait 缺少 selector");
                return await _flowAutomation.WaitForElementAsync(action.Selector, action.Timeout ?? 10000, ct);

            case "scroll":
                return await _flowAutomation.ScrollAsync(
                    action.Selector ?? "", action.Direction ?? "down", action.Amount ?? 600, ct);

            case "gettext":
            {
                if (string.IsNullOrWhiteSpace(action.Selector))
                    return FlowAutomationResult.Fail("getText 缺少 selector");
                var text = await _flowAutomation.GetTextAsync(action.Selector, ct);
                if (text.Success)
                    _scenarioContext["LastText"] = text.Value ?? "";
                return text;
            }

            case "asserttext":
            {
                if (string.IsNullOrWhiteSpace(action.Selector))
                    return FlowAutomationResult.Fail("assertText 缺少 selector");
                var text = await _flowAutomation.GetTextAsync(action.Selector, ct);
                if (!text.Success) return text;

                string actual = text.Value ?? "";
                string expected = action.Value ?? "";
                return actual.Contains(expected, StringComparison.OrdinalIgnoreCase)
                    ? FlowAutomationResult.Ok($"断言通过: 包含 \"{expected}\"")
                    : FlowAutomationResult.Fail($"断言失败: 期望包含 \"{expected}\"，实际 \"{Truncate(actual)}\"");
            }

            case "asserturl":
            {
                if (string.IsNullOrWhiteSpace(action.Value))
                    return FlowAutomationResult.Fail("assertUrl 缺少 value");

                string current = _flowAutomation.CurrentUrl ?? "";
                if (string.IsNullOrWhiteSpace(current))
                    return FlowAutomationResult.Fail("断言失败: 浏览器还没有打开任何页面，拿不到当前地址");

                return current.Contains(action.Value, StringComparison.OrdinalIgnoreCase)
                    ? FlowAutomationResult.Ok($"URL 断言通过: {current} 包含 \"{action.Value}\"")
                    : FlowAutomationResult.Fail($"URL 断言失败: 当前地址 {current} 不包含 \"{action.Value}\"");
            }

            case "screenshot":
            {
                string path = string.IsNullOrWhiteSpace(action.Value)
                    ? System.IO.Path.Combine(
                        System.IO.Path.GetTempPath(),
                        $"scenario-{DateTime.Now:yyyyMMdd-HHmmss-fff}.png")
                    : action.Value;
                return await _flowAutomation.ScreenshotAsync(path, ct);
            }

            default:
                return FlowAutomationResult.Fail($"不支持的动作: {action.Action}");
        }
    }

    private static bool Block(ScenarioStepModel step, string reason)
    {
        step.Status = StepStatus.Blocked;
        step.Log = reason;
        return false;
    }

    private static string ExtractUrl(string text)
        => Regex.Match(text ?? "", @"https?://[^\s'""）)]+").Value is { Length: > 0 } url ? url : null;

    /// <summary>从「验证 URL 包含 "/index"」这类步骤里取出期望值与比较方式。</summary>
    internal static bool TryExtractUrlAssertion(string? text, out string expected, out bool exact)
    {
        expected = "";
        exact = false;

        var m = UrlAssertRegex.Match(text ?? "");
        if (!m.Success) return false;

        string keyword = m.Groups[1].Value;
        expected = m.Groups[2].Value.Trim();
        if (expected.Length == 0) return false;

        // 「等于 / 为」按全等比较，其余（包含/含有/包括）按包含比较
        exact = keyword is "等于" or "为";
        return true;
    }

    /// <summary>当前地址与期望比对。页面没打开时直接判失败并说清原因，不冒充通过。</summary>
    private async Task<bool> AssertCurrentUrl(ScenarioStepModel step, string expected, bool exact)
    {
        string current = _flowAutomation.CurrentUrl ?? "";
        if (string.IsNullOrWhiteSpace(current))
        {
            step.Log = $"URL 断言失败：浏览器还没有打开任何页面，无法校验是否{(exact ? "等于" : "包含")} \"{expected}\"";
            return false;
        }

        // 登录/提交这类操作后路由是异步跳转的，点完立刻读地址多半还是旧页。
        // 这里最多等 10 秒，等地址落到期望值就提前返回；超时仍拿真实地址判失败。
        bool ok = UrlMatches(current, expected, exact);
        if (!ok)
        {
            for (int i = 0; i < 20 && !ok; i++)
            {
                await Task.Delay(500);
                current = _flowAutomation.CurrentUrl ?? current;
                ok = UrlMatches(current, expected, exact);
            }
        }

        step.Log = ok
            ? $"URL 断言通过：当前地址 {current} {(exact ? "等于" : "包含")} \"{expected}\""
            : $"URL 断言失败：当前地址 {current} {(exact ? "不等于" : "不包含")} \"{expected}\"";
        return ok;
    }

    private static bool UrlMatches(string current, string expected, bool exact)
        => exact
            ? string.Equals(current.TrimEnd('/'), expected.TrimEnd('/'), StringComparison.OrdinalIgnoreCase)
            : current.Contains(expected, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// 步骤里给了明确的 CSS 选择器时本地执行，不交给 AI 猜。
    /// 支持三种写法（选择器内层用单引号，避免和外层双引号打架）：
    ///   在 "选择器" 输入 "值" / 输入 "值" 到 "选择器" / 点击 "选择器"
    /// 返回 null 表示这条步骤不是这种写法，交给 AI 规划。
    /// </summary>
    private async Task<bool?> TryExecuteSelectorStepAsync(ScenarioStepModel step)
    {
        if (TryParseInputStep(step.Text, out var inputSelector, out var inputValue))
            return await RunInputAsync(step, inputSelector, inputValue);

        if (TryParseClickStep(step.Text, out var clickSelector))
        {
            var ensure = await _flowAutomation.EnsureReadyAsync("chromium", CancellationToken.None);
            if (!ensure.Success) return Block(step, $"浏览器不可用: {ensure.Message}");

            var result = await _flowAutomation.ClickAsync(clickSelector, CancellationToken.None);
            step.Log = result.Message;
            return result.Success;
        }

        return null;
    }

    internal static bool TryParseInputStep(string? text, out string selector, out string value)
    {
        selector = "";
        value = "";

        var m = InputToSelectorRegex.Match(text ?? "");
        if (m.Success)
        {
            value = m.Groups[1].Value;
            selector = m.Groups[2].Value.Trim();
            return selector.Length > 0;
        }

        m = SelectorInputRegex.Match(text ?? "");
        if (!m.Success) return false;

        selector = m.Groups[1].Value.Trim();
        value = m.Groups[2].Value;
        return selector.Length > 0;
    }

    internal static bool TryParseClickStep(string? text, out string selector)
    {
        selector = "";
        var m = ClickSelectorRegex.Match(text ?? "");
        if (!m.Success) return false;
        selector = m.Groups[1].Value.Trim();
        return selector.Length > 0;
    }

    private async Task<bool> RunInputAsync(ScenarioStepModel step, string selector, string value)
    {
        if (string.IsNullOrWhiteSpace(selector))
            return Block(step, "输入步骤缺少选择器");

        var ensure = await _flowAutomation.EnsureReadyAsync("chromium", CancellationToken.None);
        if (!ensure.Success) return Block(step, $"浏览器不可用: {ensure.Message}");

        var result = await _flowAutomation.InputAsync(selector, value, CancellationToken.None);
        step.Log = result.Message;
        return result.Success;
    }

    private sealed record UiAction(
        string Action,
        string Url,
        string Selector,
        string Value,
        string Direction,
        int? Amount,
        int? Timeout);

    #region 辅助方法

    private void ApplyContextToApi(ApiRequestModel api)
    {
        foreach (var kv in _scenarioContext)
        {
            string placeholder = "{{" + kv.Key + "}}";
            api.Url = api.Url.Replace(placeholder, kv.Value);
            api.Body = api.Body?.Replace(placeholder, kv.Value);
            foreach (var h in api.Headers) h.Value = h.Value.Replace(placeholder, kv.Value);
        }
    }

    private void UpdateContextFromResponse(string apiName, ApiResponseModel response)
    {
        // 记录最后一次响应，供 AI 验证
        string body = response.RawBody ?? string.Empty;
        _scenarioContext["LastResponse"] = body;

        // 简单的 Token 提取尝试（示例：如果返回中有 token 字段则自动记录）
        if (body.Contains("token"))
        {
            var match = Regex.Match(body, @"""token"":\s*""([^""]+)""");
            if (match.Success) _scenarioContext["token"] = match.Groups[1].Value;
        }
    }

    private string Truncate(string text, int max = 200)
    {
        if (string.IsNullOrEmpty(text)) return "";
        return text.Length <= max ? text : text.Substring(0, max) + "...";
    }

    #endregion
}