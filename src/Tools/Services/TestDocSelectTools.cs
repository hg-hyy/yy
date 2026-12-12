using Core.Enums;
using Core.Interfaces;
using Core.Models;
using Newtonsoft.Json;
using System.ComponentModel;

namespace Tools.Services;


public class TestDocSelectTools111
{
    private readonly IStorageService _storage;

    private readonly IStudioInterface _appContext;

    public TestDocSelectTools111(IStorageService storage, IStudioInterface studioInterface)
    {
        _storage = storage;

        _appContext = studioInterface;
    }

    [Description("列出所有生成任务所需的上下文资源（需求文档(PRD)、设计文档(DS)、各类模板、测试方案和测试结果。")]
    public string ListAvailableResources()
    {
        var resources = new Dictionary<string, List<string>>
        {
            ["需求文档 (PRD)"] = _storage.GetPRDocuments().Select(d => d.Name).ToList(),
            ["设计文档 (DS)"] = _storage.GetDSDocuments().Select(d => d.Name).ToList(),
            ["测试方案模板"] = _storage.GetTestPlanTemplates().Select(t => t.Name).ToList(),
            ["测试用例模板"] = _storage.GetTestCaseTemplates().Select(t => t.Name).ToList(),
            ["测试报告模板"] = _storage.GetTestReportTemplates().Select(t => t.Name).ToList(),
            ["测试方案(用于报告)"] = _storage.GetTestPlans().Select(p => p.Name).ToList(),
            ["测试结果(用于报告)"] = _storage.GetRunnedTestCases().Select(c => c.Name).ToList(),
            ["GHERKIN(用于测试流程)"] = _storage.GetScenarios().Select(s => s.Name).ToList()
        };

        return JsonConvert.SerializeObject(resources, Formatting.Indented);
    }

    [Description("选择并设置生成任务所需的上下文资源（需求、方案、模板等）。支持名称模糊匹配。")]
    public string SelectResource(
        [Description("类别: PRD, DS, PlanTemplate, CaseTemplate, ReportTemplate, Plan, ExecutedCase,Gherkin, Language, FlowMode")] string category,
        [Description("资源名称或部分关键字")] string resourceName)
    {
        if (string.IsNullOrWhiteSpace(resourceName))
            return "错误：资源名称不能为空。";

        string cat = category.ToUpper();
        try
        {
            // 1. 处理非存储类别的特殊选项（语言和模式）
            if (cat == "LANGUAGE")
            {
                var lang = resourceName.ToLower();
                if (lang.Contains("python"))
                {
                    _appContext.CurrentSelectedLanguage = new ScriptLanguageOption { Name = "Python", LanguageEnum = ScriptLanguage.Python };
                    return "成功：已设置目标语言为 Python。";
                }
                if (lang.Contains("java"))
                {
                    _appContext.CurrentSelectedLanguage = new ScriptLanguageOption { Name = "JavaScript", LanguageEnum = ScriptLanguage.JavaScript };
                    return "成功：已设置目标语言为 JavaScript。";
                }
                return "错误：目前仅支持 Python 或 JavaScript。";
            }

            if (cat == "FLOWMODE")
            {
                var mode = resourceName.ToLower().Contains("gherkin") ? "gherkin" : "desc";
                _appContext.CurrentMode = new ScenarioMode { Name = mode, Mode = mode };
                return $"成功：已设置流程生成模式为 [{mode}]。";
            }

            // 2. 获取存储中的候选列表
            IEnumerable<dynamic> candidates = cat switch
            {
                "PRD" => _storage.GetPRDocuments(),
                "DS" => _storage.GetDSDocuments(),
                "PLANTEMPLATE" => _storage.GetTestPlanTemplates(),
                "CASETEMPLATE" => _storage.GetTestCaseTemplates(),
                "REPORTTEMPLATE" => _storage.GetTestReportTemplates(),
                "PLAN" => _storage.GetTestPlans(),
                "EXECUTEDCASE" => _storage.GetRunnedTestCases(),
                "GHERKIN" => _storage.GetScenarios(),
                _ => throw new ArgumentException($"不支持的类别: {category}")
            };

            if (candidates == null || !candidates.Any())
                return $"匹配失败：系统中没有任何 [{category}] 资源，请确认是否已导入。";

            // 3. 匹配逻辑
            // A. 尝试精确匹配（忽略大小写）
            var exactMatch = candidates.FirstOrDefault(x => x.Name.Equals(resourceName, StringComparison.OrdinalIgnoreCase));
            if (exactMatch != null)
            {
                ApplyToContext(cat, exactMatch);
                return $"成功：已精确匹配并选择 [{exactMatch.Name}] 为当前的 [{category}]。";
            }

            // B. 尝试模糊匹配（包含关系）
            var partialMatches = candidates.Where(x => x.Name.Contains(resourceName, StringComparison.OrdinalIgnoreCase)).ToList();

            if (partialMatches.Count == 1)
            {
                ApplyToContext(cat, partialMatches[0]);
                return $"成功：通过模糊匹配选择 [{partialMatches[0].Name}] 为当前的 [{category}]。";
            }
            else if (partialMatches.Count > 1)
            {
                var names = string.Join(", ", partialMatches.Select(x => x.Name));
                return $"匹配不唯一：找到多个包含 '{resourceName}' 的项: [{names}]。请提供更完整的名称以精确定位。";
            }

            return $"匹配失败：未找到包含 '{resourceName}' 的 [{category}]。请调用 ListAvailableResources 查看可用列表。";
        }
        catch (Exception ex)
        {
            return $"执行异常：{ex.Message}";
        }
    }

    /// <summary>
    /// 内部辅助：将匹配到的对象设置到 AppContext 对应的槽位中
    /// </summary>
    private void ApplyToContext(string category, dynamic match)
    {
        switch (category)
        {
            case "PRD":
                _appContext.CurrentSelectedPRDocument = match;
                break;
            case "DS":
                _appContext.CurrentSelectedDSDocument = match;
                break;
            case "PLANTEMPLATE":
                _appContext.CurrentSelectedTestPlanTemplate = match;
                break;
            case "CASETEMPLATE":
                _appContext.CurrentSelectedTestCaseTemplate = match;
                break;
            case "REPORTTEMPLATE":
                _appContext.CurrentSelectedTestReportTemplate = match;
                break;
            case "PLAN":
                _appContext.CurrentSelectedTestPlan = match;
                break;
            case "EXECUTEDCASE":
                _appContext.CurrentSelectedRunnedTestCase = match;
                break;
            case "GHERKIN":
                _appContext.CurrentGherkinContent = match;
                break;
        }
    }


    [Description("获取当前 AppContext 中已选中的资源状态。")]
    public string GetCurrentContextStatus()
    {
        var status = new
        {
            SelectedPRD = _appContext.CurrentSelectedPRDocument?.Name ?? "未选择",
            SelectedDS = _appContext.CurrentSelectedDSDocument?.Name ?? "未选择",
            SelectedPlanTemplate = _appContext.CurrentSelectedTestPlanTemplate?.Name ?? "未选择",
            SelectedCaseTemplate = _appContext.CurrentSelectedTestCaseTemplate?.Name ?? "未选择",
            SelectedReportTemplate = _appContext.CurrentSelectedTestReportTemplate?.Name ?? "未选择",
            SelectedPlan = _appContext.CurrentSelectedTestPlan?.Name ?? "未选择",
            SelectedLanguage = _appContext.CurrentSelectedLanguage?.Name ?? "未选择",
            SelectedGherkin = _appContext.CurrentGherkinContent ?? "未选择",
            SelectedMode = _appContext.CurrentMode ?? new ScenarioMode { Mode = "desc", Name = "desc" },
            SelectedAddon = _appContext.CurrentAddon ?? "未选择",

        };
        return JsonConvert.SerializeObject(status, Formatting.Indented);
    }
}

public class TestDocSelectTools
{
    private readonly IStorageService _storage;
    private readonly IStudioInterface _defaultAppContext;

    /// <summary>
    /// 会话级上下文（2026-11-22）。选择类工具写的必须是"这个人这个会话"的选中项：
    /// 写成进程级字段的话，Web 上 A 选完 B 也在选，互相覆盖；而会话隔离的其余部分
    /// （ScopedAppContext / ScopedWorkspace / ScopedProduct）又都是按会话取的，
    /// 会造成"选的和生成用的不是同一份"，且不报错。
    /// </summary>
    private IStudioInterface _appContext => Core.Services.ScopedAppContext.Current ?? _defaultAppContext;

    public TestDocSelectTools(IStorageService storage, IStudioInterface studioInterface)
    {
        _storage = storage;
        _defaultAppContext = studioInterface;
    }

    // ─────────────────────────────────────────────────────────────────────────
    // ★ 2026-11-15（GetCurrentContextStatus 报 NRE）：AI 工具不许因「还没选资源」
    //   把异常抛回生成链。Selection 及其集合/单选项都可能为 null（全新会话、
    //   Clear()、外部赋值、坏数据），所以：写路径统一自愈，查询路径统一降级成
    //   可解析 JSON，四个 public 工具一律 try/catch。
    // ─────────────────────────────────────────────────────────────────────────

    /// <summary>取上下文的唯一入口：Selection 为空时自愈出一个可用实例并回写。</summary>
    private SelectionContext EnsureSelection()
    {
        var s = _appContext?.Selection;
        if (s is null)
        {
            s = new SelectionContext();
            if (_appContext is not null)
                _appContext.Selection = s;
        }
        return s;
    }

    /// <summary>存储方法返回 null / 列表里混进坏元素时，仍给出干净的名称数组。</summary>
    private static List<string> SafeNames<T>(IEnumerable<T>? items, Func<T, string?> nameOf)
    {
        var names = new List<string>();
        if (items is null) return names;
        foreach (var item in items)
        {
            if (item is null) continue;
            var name = nameOf(item);
            if (!string.IsNullOrWhiteSpace(name)) names.Add(name);
        }
        return names;
    }

    private static string JoinNames<T>(IEnumerable<T>? items, Func<T, string?> nameOf)
    {
        var names = SafeNames(items, nameOf);
        return names.Count == 0 ? "无" : string.Join(", ", names);
    }

    [Description("列出所有可用的资源名称，在选择资源前应先调用此方法。")]
    public string ListAvailableResources()
    {
        try
        {
            var resources = new Dictionary<string, List<string>>
            {
                ["PRD"] = SafeNames(_storage.GetPRDocuments(), d => d?.Name),
                ["DS"] = SafeNames(_storage.GetDSDocuments(), d => d?.Name),
                ["PlanTemplate"] = SafeNames(_storage.GetTestPlanTemplates(), t => t?.Name),
                ["CaseTemplate"] = SafeNames(_storage.GetTestCaseTemplates(), t => t?.Name),
                ["ReportTemplate"] = SafeNames(_storage.GetTestReportTemplates(), t => t?.Name),
                ["Plan"] = SafeNames(_storage.GetTestPlans(), p => p?.Name),
                ["ExecutedCase"] = SafeNames(_storage.GetRunnedTestCases(), c => c?.Name),
                ["Gherkin"] = SafeNames(_storage.GetScenarios(), s => s?.Name)
            };
            return JsonConvert.SerializeObject(resources, Formatting.Indented);
        }
        catch (Exception ex)
        {
            return JsonConvert.SerializeObject(
                new { 状态 = "错误", 说明 = ex.Message }, Formatting.Indented);
        }
    }

    [Description("选择并设置唯一的上下文资源。会清空该类别之前已选的内容。适用于模板选择或单文档参考。")]
    public string SelectResource(
        [Description("类别: PRD, DS, PlanTemplate, CaseTemplate, ReportTemplate, Plan, ExecutedCase, Gherkin, Language, FlowMode, Config, Addon")] string category,
        [Description("资源名称")] string resourceName)
    {
        try
        {
            // 1. 先清空该类别的旧数据 (实现 Select 逻辑：即“只选这一个”)
            //    ★ 必须在 try 内：空上下文时 ClearCategory 也会抛，旧实现漏在外面。
            ClearCategory(category);
            // 2. 执行添加逻辑
            return AddResourceToContext(category, resourceName);
        }
        catch (Exception ex) { return $"执行失败: {ex.Message}"; }
    }

    [Description("向当前上下文中追加一个资源。不会清除已选内容。适用于需要关联多个 PRD 或多个执行结果的场景。")]
    public string AddResourceToContext(string category, string resourceName)
    {
        if (string.IsNullOrWhiteSpace(resourceName)) return "错误：名称不能为空。";
        string cat = category.ToUpper();

        try
        {
            // 处理非存储类 (Language/Mode)
            var specialResult = HandleSpecialConfig(cat, resourceName);
            if (specialResult != null) return specialResult;

            // 获取候选并匹配（存储方法返回 null 时按「无候选」处理，不让 LINQ 抛）
            var candidates = GetCandidates(cat) ?? Array.Empty<dynamic>();
            var match = candidates.FirstOrDefault(x => x.Name.Contains(resourceName, StringComparison.OrdinalIgnoreCase));

            if (match == null) return $"未找到匹配的 {category}: {resourceName}";

            ApplyToContext(cat, match, isAdd: true);
            return $"成功：已将 [{match.Name}] 添加到 [{category}] 上下文。";
        }
        catch (Exception ex) { return $"执行失败: {ex.Message}"; }
    }

    private void ApplyToContext(string category, dynamic match, bool isAdd)
    {
        var s = EnsureSelection();
        switch (category)
        {
            case "PRD": (s.PRDocuments ??= new()).Add(match); break;
            case "DS": (s.DSDocuments ??= new()).Add(match); break;
            case "EXECUTEDCASE": (s.RunnedTestCases ??= new()).Add(match); break;
            case "PLAN": s.TestPlan = match; break;
            case "PLANTEMPLATE": s.TestPlanTemplate = match; break;
            case "CASETEMPLATE": s.TestCaseTemplate = match; break;
            case "REPORTTEMPLATE": s.TestReportTemplate = match; break;
            case "GHERKIN": s.ScenarioModel = match; break;
        }
    }

    private void ClearCategory(string category)
    {
        var s = EnsureSelection();
        switch (category.ToUpper())
        {
            case "PRD": s.PRDocuments?.Clear(); break;
            case "DS": s.DSDocuments?.Clear(); break;
            case "EXECUTEDCASE": s.RunnedTestCases?.Clear(); break;
            case "PLAN": s.TestPlan = null; break; // 补全
            case "GHERKIN": s.ScenarioModel = null; break; // 补全
        }
    }

    private IEnumerable<dynamic> GetCandidates(string cat) => cat switch
    {
        "PRD" => _storage.GetPRDocuments(),
        "DS" => _storage.GetDSDocuments(),
        "PLANTEMPLATE" => _storage.GetTestPlanTemplates(),
        "CASETEMPLATE" => _storage.GetTestCaseTemplates(),
        "REPORTTEMPLATE" => _storage.GetTestReportTemplates(),
        "PLAN" => _storage.GetTestPlans(),
        "EXECUTEDCASE" => _storage.GetRunnedTestCases(),
        "GHERKIN" => _storage.GetScenarios(),
        _ => throw new Exception("未知类别")
    };


    [Description("设置任务参数（语言、模式、开关、附件）。")]
    private string? HandleSpecialConfig(string category, string val)
    {
        string cat = category.ToUpper();
        var s = EnsureSelection();
        switch (cat)
        {
            case "LANGUAGE":
                s.Language = val.ToLower().Contains("python")
                    ? new ScriptLanguageOption { Name = "Python", LanguageEnum = ScriptLanguage.Python }
                    : new ScriptLanguageOption { Name = "JavaScript", LanguageEnum = ScriptLanguage.JavaScript };
                return $"成功：已设置脚本语言为 [{s.Language.Name}]。";

            case "FLOWMODE":
                // 根据 Agent 传入的 val 判断模式
                bool isGherkin = val.ToLower().Contains("gherkin");
                s.Mode = isGherkin
                    ? new ScenarioMode { Name = "Gherkin 模式", Mode = "gherkin" }
                    : new ScenarioMode { Name = "文本描述模式", Mode = "desc" };
                return $"成功：已设置生成模式为 [{s.Mode.Name}]。";

            case "CONFIG":
                if (val.Contains("思维导图"))
                {
                    s.IsGenerateMindmap = !val.Contains("关闭");
                    return $"成功：已{(s.IsGenerateMindmap ? "开启" : "关闭")}思维导图同步生成。";
                }
                break;

            case "ADDON": // 附件说明
                s.AddonContent = val;
                return "成功：已添加附件说明。";
        }
        return null;
    }

    [Description("查看当前已选中的所有文档和配置摘要。")]
    public string GetCurrentContextStatus()
    {
        try
        {
            var s = EnsureSelection();
            return JsonConvert.SerializeObject(new
            {
                需求文档 = JoinNames(s.PRDocuments, d => d?.Name),
                设计文档 = JoinNames(s.DSDocuments, d => d?.Name),
                测试方案 = s.TestPlan is { IsEmpty: false } ? s.TestPlan.Name : "未选",
                测试方案模板 = s.TestPlanTemplate?.Name ?? "未选",
                测试用例模板 = s.TestCaseTemplate?.Name ?? "未选",
                测试报告模板 = s.TestReportTemplate?.Name ?? "未选",
                测试用例执行结果 = s.RunnedTestCases?.Count ?? 0,
                测试用例执行结果名称 = JoinNames(s.RunnedTestCases, c => c?.Name),
                业务场景 = s.ScenarioModel?.Name ?? "未选",
                生成模式 = s.Mode?.Name ?? "文本描述模式",
                脚本语言 = s.Language?.Name ?? "未选",
                附件说明 = string.IsNullOrWhiteSpace(s.AddonContent) ? "无" : s.AddonContent,
                是否生成思维导图 = s.IsGenerateMindmap ? "是" : "否",
            }, Formatting.Indented);
        }
        catch (Exception ex)
        {
            // ★ 工具层绝不把异常抛进生成链：给模型一份可读的降级 JSON。
            return JsonConvert.SerializeObject(
                new { 状态 = "错误", 说明 = ex.Message }, Formatting.Indented);
        }
    }
}
