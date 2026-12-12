using Core.Enums;

namespace Core.Models;

public class SelectionContext : BindableBase
{
    // 支持多选的内容
    public List<PRDocument> PRDocuments { get; set; } = new();
    public List<DSDocument> DSDocuments { get; set; } = new();
    public List<TestCase> RunnedTestCases { get; set; } = new();

    // 保持单选的内容
    public TestPlan TestPlan { get; set; } = new();
    public TestPlanTemplate? TestPlanTemplate { get; set; }
    public TestCaseTemplate? TestCaseTemplate { get; set; }
    public TestReportTemplate? TestReportTemplate { get; set; }
    public ScriptLanguageOption? Language { get; set; }
    public ScenarioMode? Mode { get; set; } = new ScenarioMode { Name = "文本描述模式", Mode = "desc" };
    public string AddonContent { get; set; } = "";
    public ScenarioModel? ScenarioModel { get; set; }
    public bool IsGenerateMindmap { get; set; }


    // ★ 2026-11-15：集合可能被外部赋值 / 反序列化成 null（全新会话、坏数据）。
    //   聚合属性自身必须 null-safe —— 只修调用方，别的调用点还会踩同一个坑。
    public string AllPRDNames => PRDocuments?.Any() == true
        ? string.Join(", ", PRDocuments.Where(x => x is not null).Select(x => x.Name))
        : "无";

    public string AllDSNames => DSDocuments?.Any() == true
        ? string.Join(", ", DSDocuments.Where(x => x is not null).Select(x => x.Name))
        : "无";

    public string AllRunnedCaseNames => RunnedTestCases?.Any() == true
        ? string.Join(", ", RunnedTestCases.Where(x => x is not null).Select(x => x.Name))
        : "无";

    // ★ 2026-11-22：TestPlan 默认是 new TestPlan()（非 null），`?.Name ?? "未选择"` 会得到空字符串
    public string TestPlanName => TestPlan is { IsEmpty: false } ? TestPlan.Name : "未选择";

    // 获取所有选中项的统计摘要
    public string GetSelectionSummary()
    {
        return $"需求:{PRDocuments?.Count ?? 0}份; " +
               $"设计:{DSDocuments?.Count ?? 0}份; " +
               $"方案:{TestPlanName}; " +
               $"待分析结果:{RunnedTestCases?.Count ?? 0}份";
    }

    public SelectionContext Clone()
    {
        return new SelectionContext
        {
            PRDocuments = this.PRDocuments is null ? new() : new List<PRDocument>(this.PRDocuments),
            DSDocuments = this.DSDocuments is null ? new() : new List<DSDocument>(this.DSDocuments),
            RunnedTestCases = this.RunnedTestCases is null ? new() : new List<TestCase>(this.RunnedTestCases),

            TestPlan = this.TestPlan,
            TestPlanTemplate = this.TestPlanTemplate,
            TestCaseTemplate = this.TestCaseTemplate,
            TestReportTemplate = this.TestReportTemplate,
            IsGenerateMindmap = this.IsGenerateMindmap,
            Language = this.Language,
            Mode = this.Mode,
            ScenarioModel = this.ScenarioModel,
            AddonContent = this.AddonContent,
        };
    }

    public void Clear()
    {
        PRDocuments?.Clear();
        DSDocuments?.Clear();
        RunnedTestCases?.Clear();

        // 单选项置空
        TestPlan = null;
        TestPlanTemplate = null;
        TestCaseTemplate = null;
        TestReportTemplate = null;
        IsGenerateMindmap = false;
        Language = new ScriptLanguageOption { Name = "Python", Extension = ".py", LanguageEnum = ScriptLanguage.Python };
        Mode = new ScenarioMode { Name = "文本描述模式", Mode = "desc" };
        ScenarioModel = null;
        AddonContent = "";

    }
}
