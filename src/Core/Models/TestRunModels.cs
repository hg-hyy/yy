using Core.Enums;

namespace Core.Models;

public class StepResult
{
    public bool IsSuccess { get; set; }
    public string Message { get; set; } = "";

    public int StepIndex { get; init; }
    public string StepName { get; init; } = "";
    public StepStatus Status { get; init; }

    public bool IsSkipped { get; set; }    // 人工跳过
    public bool IsRepaired { get; set; }   // AI 自愈成功

    public string ExecutedBy { get; init; } = "codegen";

    public static StepResult Ok(string msg = "成功", string by = "codegen")
        => new()
        {
            IsSuccess = true,
            Message = msg,
            ExecutedBy = by,
            Status = StepStatus.Passed      // ← 修复B
        };

    public static StepResult Fail(string msg = "失败", string by = "codegen")
        => new()
        {
            IsSuccess = false,
            Message = msg,
            ExecutedBy = by,
            Status = StepStatus.Failed      // ← 修复B
        };

    public static StepResult Skip(string msg = "已跳过")
        => new()
        {
            IsSuccess = true,
            IsSkipped = true,
            Message = msg,
            ExecutedBy = "skipped",
            Status = StepStatus.Skipped     // ← 修复B
        };

    public static StepResult Repair(string msg)
        => new()
        {
            IsSuccess = true,
            IsRepaired = true,
            Message = msg,
            ExecutedBy = "ai",                  // ← 修复A
            Status = StepStatus.Repaired    // ← 修复B
        };

    public static StepResult Block(string msg)
        => new()
        {
            IsSuccess = false,
            Message = msg,
            ExecutedBy = "ai",
            Status = StepStatus.Blocked
        };
}

public class HealthCheckResult
{
    public bool IsHealthy { get; set; } = true;
    public string Issue { get; set; } = "";
    public bool AutoRecovered { get; set; }
}

public class Checkpoint
{
    public string StepId { get; set; } = "";
    public string PageUrl { get; set; } = "";
    public string PageTitle { get; set; } = "";
    public bool IsInIframe { get; set; }
    public Dictionary<string, string> Variables { get; set; } = new();
    public DateTime SavedAt { get; set; } = DateTime.Now;
}

/// <summary>AI 自愈缓存条目</summary>
public class RepairCacheEntry
{
    public string OriginalToolName { get; set; } = "";
    public string OriginalToolArgs { get; set; } = "";
    public string RepairedToolName { get; set; } = "";
    public string RepairedToolArgs { get; set; } = "";
    public int SuccessCount { get; set; }   // 连续成功次数（≥3 则固化）
    public bool IsConfirmed { get; set; }   // 是否已固化

    /// <summary>
    /// ★ A5：固化路径**连续失败**次数。站点改版后旧路径会失效，
    ///   如果一直重放就会一直失败；累计到阈值即自动作废并告警。
    /// </summary>
    public int FailureCount { get; set; }

    /// <summary>最后一次失败时间（诊断用）。</summary>
    public DateTime? LastFailedAt { get; set; }
}

public class StepExecutionSnapshot
{
    public int StepNumber { get; set; }
    public string StepAction { get; set; } = "";
    public string ExpectedResult { get; set; } = "";
    public string ActualResult { get; set; } = "";   // 工具返回值 or AI 回复摘要
    public bool Passed { get; set; }
    public string? FailReason { get; set; }          // 仅失败时有值
    public string ExecutedBy { get; set; } = "";    // "codegen" | "ai" | "skipped"
    public DateTime ExecutedAt { get; set; } = DateTime.Now;
}