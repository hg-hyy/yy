using Core.Enums;
using System.Collections.ObjectModel;

namespace Core.Models;


public class BugHistoryItem
{
    public string Date { get; set; }
    public string User { get; set; }
    public string Action { get; set; }
    public int Index { get; set; }
}



public class TestBug : TestBase
{
    // Id / Name / Description / FilePath / Origin / ImportOrCreatedDate /
    // LastModifiedDate / ProductName / Version 均来自 TestBase。
    public TestType Type { get; set; } = TestType.Functional;

    /// <summary>缺陷单的"创建人"沿用旧字段名 CreatedBy（与基类 CreateBy 并存，历史数据里有这个键）。</summary>
    public string CreatedBy { get; set; }

    public BugSeverity Severity { get; set; } = BugSeverity.Medium;
    public BugStatus Status { get; set; } = BugStatus.Active;
    public string ScreenshotPath { get; set; } = string.Empty;
    public string StackTrace { get; set; } = string.Empty;

    public DateTime? ResolvedDate { get; set; }
    public ZenDaoUser AssignedTo { get; set; }
    public string StepsToReproduce { get; set; } = string.Empty;

    public string ActualResult { get; set; }   // 实际结果
    public string ExpectedResult { get; set; } // 预期结果

    public int Priority { get; set; }//优先级
    public string Product { get; set; }//产品
    public string Module { get; set; }//模块

    public BugType BugType { get; set; } = BugType.Codeerror;//bug类型

    public ObservableCollection<BugHistoryItem> History { get; set; } = new();

    public string TestCaseId { get; set; } = string.Empty;// 哪个用例发现的
    public string TestReportId { get; set; } = string.Empty;  // 在哪次测试任务（报告）中发现的
    public string TestPlanId { get; set; } = string.Empty;        // 属于哪个测试方案
    public string TestCaseItemId { get; set; } = string.Empty;  // ✅ 新增：具体是哪条用例项执行失败
    public string TestCaseItemName { get; set; } = string.Empty; // ✅ 新增：直接记录名字，报告直接用，不用反查
    public string RunId { get; set; } = string.Empty; // 关联具体一次执行记录(RunnedTestCase)的 Id

    /// <summary>
    /// 是否为自动生成的**草稿**（2026-11-18）。草稿由失败用例自动建，待人确认后才算正式缺陷：
    /// 报告里单列「草稿（待确认）」，遗留/修复统计里排除，避免把未确认的判断混进正式缺陷池。
    /// </summary>
    public bool IsDraft { get; set; }

    /// <summary>★ 结构化失败分类（2026-10-29）：断言失败 / 元素定位 / 导航失败 / 超时 / 工具异常 / 人工跳过 / 熔断 / 环境问题。</summary>
    public string FailureCategory { get; set; } = string.Empty;

    /// <summary>★ 结构化失败码（TestFailureCode 名称）。</summary>
    public string FailureCode { get; set; } = string.Empty;

    /// <summary>★ 疑似来源：产品缺陷 / 用例问题 / 环境问题 / 未验证（决定要不要真提单）。</summary>
    public string SuspectSource { get; set; } = string.Empty;

    /// <summary>★ 是否可重试（环境/超时类重跑即可，不该当缺陷提单）。</summary>
    public bool IsRetryable { get; set; }


    // ✅ 新增：版本生命周期字段
    public string DiscoveredInVersion { get; set; } = string.Empty; // 在哪个版本发现
    public string FixedInVersion { get; set; } = string.Empty;      // 在哪个版本修复（空=未修复）
    public string FixedInRunId { get; set; } = string.Empty;        // 在哪次执行中确认修复

    // ✅ 新增：遗留标记（上一版本未修复，本版本继续跟踪）
    public bool IsCarriedOver { get; set; } = false;
    public string CarriedOverFromVersion { get; set; } = string.Empty;

    // ✅ 新增：关闭备注（转需求/设计如此/下版本修复 等）
    public string CloseRemark { get; set; } = string.Empty;
}
