using System;
using Core.Enums;

namespace Core.Services;

/// <summary>
/// 失败归类与"该不该提缺陷单"的统一判据(2026-11-18 从 TestRunViewModel 搬出来).
///
/// <para><b>为什么必须只有一处</b>:执行时要用它决定"建不建单",报告阶段也要用它补建
/// ——两处各写一套的话,同一批失败会出现"执行时没建,报告时建了"或反过来的分叉,
/// 而用户看到的只是"缺陷单时多时少".搬来 Core 后,ViewModel 的同名方法改为转调,
/// 既有调用点与单测不用改.</para>
/// </summary>
public static class FailureTriage
{
    /// <summary>失败文本 → 结构化分类.顺序从重到轻(人工介入/熔断优先于具体错误).</summary>
    public static TestFailureCode Classify(string? message)
    {
        var m = message ?? "";
        if (string.IsNullOrWhiteSpace(m)) return TestFailureCode.None;
        if (m.Contains("熔断")) return TestFailureCode.CircuitBroken;
        if (m.Contains("人工跳过")) return TestFailureCode.ManualSkipped;
        if (m.Contains("缺预期内容")) return TestFailureCode.MissingExpectation;
        if (m.Contains("断言失败") || m.Contains("[断言失败]")) return TestFailureCode.AssertionFailed;
        if (m.Contains("导航失败")) return TestFailureCode.NavigationFailed;
        if (m.Contains("未找到") || m.Contains("找不到")) return TestFailureCode.ElementNotFound;
        if (m.Contains("Timeout") || m.Contains("超时") || m.Contains("timed out")) return TestFailureCode.Timeout;
        if (m.Contains("执行异常") || m.Contains("工具执行异常")) return TestFailureCode.ToolError;
        if (m.Contains("登录") || m.Contains("浏览器") || m.Contains("CDP") || m.Contains("工作空间"))
            return TestFailureCode.EnvironmentError;
        return TestFailureCode.ToolError;
    }

    /// <summary>
    /// 该失败是否值得提缺陷单.环境/未验证/用例自身缺陷类**不该**提:
    /// 断言失败也很可能是"用例按旧文档写错",但仍值得提——它需要人核对实机.
    /// </summary>
    public static bool WorthFiling(TestFailureCode code) =>
        code is TestFailureCode.AssertionFailed
             or TestFailureCode.ElementNotFound
             or TestFailureCode.NavigationFailed;

    /// <summary>失败分类 → 疑似来源(写进缺陷单,决定它要不要被确认).</summary>
    public static string SuspectSource(TestFailureCode code) => code switch
    {
        TestFailureCode.AssertionFailed => "疑似用例问题/需求差异（需人工核对实机）",
        TestFailureCode.ElementNotFound => "疑似 UI 变更或页面结构变更",
        TestFailureCode.NavigationFailed => "疑似导航/菜单变更",
        TestFailureCode.Timeout => "环境问题（重跑可恢复）",
        TestFailureCode.ToolError => "环境问题（工具执行异常，重跑可恢复）",
        TestFailureCode.EnvironmentError => "环境问题（浏览器/登录/工作空间）",
        TestFailureCode.ManualSkipped => "未验证（人工跳过）",
        TestFailureCode.CircuitBroken => "未验证（熔断）",
        TestFailureCode.MissingExpectation => "用例缺陷（步骤没写预期内容，不是产品问题）",
        _ => "待人工判定",
    };

    /// <summary>失败码 → 报告/缺陷单里用的中文分类名.</summary>
    public static string CategoryName(TestFailureCode code) => code switch
    {
        TestFailureCode.AssertionFailed => "断言失败",
        TestFailureCode.ElementNotFound => "元素定位",
        TestFailureCode.NavigationFailed => "导航失败",
        TestFailureCode.Timeout => "超时",
        TestFailureCode.ToolError => "工具异常",
        TestFailureCode.ManualSkipped => "人工跳过",
        TestFailureCode.CircuitBroken => "熔断",
        TestFailureCode.EnvironmentError => "环境问题",
        TestFailureCode.MissingExpectation => "缺预期内容",
        _ => "",
    };

    /// <summary>把字符串失败码解析回来(旧数据 / 报告输入).认不出按 None.</summary>
    public static TestFailureCode Parse(string? raw)
        => Enum.TryParse<TestFailureCode>((raw ?? "").Trim(), ignoreCase: true, out var code)
            ? code
            : TestFailureCode.None;
}
