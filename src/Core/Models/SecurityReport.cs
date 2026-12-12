using Newtonsoft.Json;

﻿
namespace Core.Models
{
    #region 统一漏洞模型

    /// <summary>
    /// 统一漏洞条目，汇总各扫描工具的结果
    /// </summary>
    public class UnifiedVulnerability
    {
        public string Id { get; set; } = Guid.NewGuid().ToString("N")[..8].ToUpper();
        public string Title { get; set; }
        public string Description { get; set; }
        public VulnSeverity Severity { get; set; }
        public string CveId { get; set; }

        /// <summary>
        /// 漏洞的外部标识（2026-11-05）：Nuclei 用 TemplateId，GVM 可用 NVT OID。
        /// 很多模板扫描漏洞没有 CVE，只靠 Title 关联会漏合并——这个字段就是给去重用的。
        /// </summary>
        public string ExternalId { get; set; } = "";
        public string CweId { get; set; }
        public double CvssScore { get; set; }
        public string AffectedTarget { get; set; }
        public string AffectedComponent { get; set; }
        public string Port { get; set; }
        public string Protocol { get; set; }
        public string Evidence { get; set; }
        public string SourceTool { get; set; }
        public string SourceCategory { get; set; }
        public DateTime DetectedAt { get; set; } = DateTime.Now;
        public VulnStatus Status { get; set; } = VulnStatus.Open;
        public string Remediation { get; set; }
        public string RemediationPriority { get; set; }
        public int RemediationEffortDays { get; set; }
        public List<string> References { get; set; } = new();
        public List<string> Tags { get; set; } = new();

        public string SeverityDisplay => Severity switch
        {
            VulnSeverity.Critical => "严重",
            VulnSeverity.High => "高危",
            VulnSeverity.Medium => "中危",
            VulnSeverity.Low => "低危",
            VulnSeverity.Info => "信息",
            _ => "未知"
        };

        public string StatusDisplay => Status switch
        {
            VulnStatus.Open => "待修复",
            VulnStatus.InProgress => "修复中",
            VulnStatus.Fixed => "已修复",
            VulnStatus.Accepted => "已接受",
            VulnStatus.FalsePositive => "误报",
            _ => "未知"
        };
    }

    public enum VulnSeverity
    {
        Info = 0,
        Low = 1,
        Medium = 2,
        High = 3,
        Critical = 4
    }

    public enum VulnStatus
    {
        Open,
        InProgress,
        Fixed,
        Accepted,
        FalsePositive
    }

    #endregion

    #region 扫描工具结果摘要

    /// <summary>
    /// 单个扫描工具的结果摘要
    /// </summary>
    public class ToolScanSummary
    {
        public string ToolName { get; set; }
        public string ToolCategory { get; set; }
        public string ToolVersion { get; set; }
        public string TargetScanned { get; set; }
        public DateTime ScanStartTime { get; set; }
        public DateTime ScanEndTime { get; set; }
        public TimeSpan Duration => ScanEndTime - ScanStartTime;
        public string DurationDisplay => Duration.TotalMinutes < 1
            ? $"{Duration.TotalSeconds:F0}秒"
            : Duration.TotalHours < 1
                ? $"{Duration.TotalMinutes:F0}分钟"
                : $"{Duration.TotalHours:F1}小时";
        public bool IsCompleted { get; set; }
        public string ErrorMessage { get; set; }
        public int TotalFindings { get; set; }
        public int CriticalCount { get; set; }
        public int HighCount { get; set; }
        public int MediumCount { get; set; }
        public int LowCount { get; set; }
        public int InfoCount { get; set; }

        public string StatusDisplay => IsCompleted ? "已完成" : "失败";
    }

    #endregion

    #region 修复建议

    /// <summary>
    /// 修复建议条目
    /// </summary>
    public class RemediationItem
    {
        public int Priority { get; set; }
        public string PriorityDisplay => Priority switch
        {
            1 => "P1-紧急",
            2 => "P2-高",
            3 => "P3-中",
            4 => "P4-低",
            _ => "P5-建议"
        };
        public string Category { get; set; }
        public string Title { get; set; }
        public string Description { get; set; }
        public string DetailedSteps { get; set; }
        public int AffectedCount { get; set; }
        public int EstimatedEffortDays { get; set; }
        public string EffortDisplay => EstimatedEffortDays <= 1 ? "1天内" : $"{EstimatedEffortDays}天";
        public List<string> RelatedVulnIds { get; set; } = new();
        public string Responsible { get; set; }
    }

    #endregion

    #region 安全测试报告

    /// <summary>
    /// 安全测试报告
    /// </summary>
    public class SecurityTestReport
    {
        // 基本信息
        public string ReportId { get; set; } = Guid.NewGuid().ToString("N")[..12].ToUpper();
        public string ProjectName { get; set; }
        public string ProjectVersion { get; set; }
        public string TargetEnvironment { get; set; }
        public string TestedBy { get; set; }
        public DateTime GeneratedAt { get; set; } = DateTime.Now;
        public DateTime TestStartTime { get; set; }
        public DateTime TestEndTime { get; set; }
        public string TestScope { get; set; }

        // 工具扫描摘要
        public List<ToolScanSummary> ToolSummaries { get; set; } = new();

        // 统一漏洞列表
        public List<UnifiedVulnerability> Vulnerabilities { get; set; } = new();

        // 修复建议
        public List<RemediationItem> Remediations { get; set; } = new();

        // 统计
        public int TotalVulnerabilities => Vulnerabilities.Count;
        public int CriticalCount => Vulnerabilities.Count(v => v.Severity == VulnSeverity.Critical);
        public int HighCount => Vulnerabilities.Count(v => v.Severity == VulnSeverity.High);
        public int MediumCount => Vulnerabilities.Count(v => v.Severity == VulnSeverity.Medium);
        public int LowCount => Vulnerabilities.Count(v => v.Severity == VulnSeverity.Low);
        public int InfoCount => Vulnerabilities.Count(v => v.Severity == VulnSeverity.Info);

        // 风险评分 (0-100, 越低越安全)
        public double RiskScore { get; set; }
        public string RiskLevel => RiskScore switch
        {
            >= 90 => "极高风险",
            >= 70 => "高风险",
            >= 50 => "中等风险",
            >= 30 => "低风险",
            _ => "安全"
        };
        public string RiskLevelColor => RiskScore switch
        {
            >= 90 => "#f38ba8",
            >= 70 => "#fab387",
            >= 50 => "#f9e2af",
            >= 30 => "#89b4fa",
            _ => "#a6e3a1"
        };

        // 按工具分组统计（计算属性，不能进 JSON：Key 可能为 null，ToDictionary 直接抛
        //   "Value cannot be null (Parameter 'key')"，整份报告保存失败）
        [JsonIgnore]
        public Dictionary<string, int> VulnsByTool =>
            Vulnerabilities.GroupBy(v => string.IsNullOrWhiteSpace(v.SourceTool) ? "未知" : v.SourceTool)
                .ToDictionary(g => g.Key, g => g.Count());

        // 按类别分组统计（同上：必须 JsonIgnore + Key 兜底）
        [JsonIgnore]
        public Dictionary<string, int> VulnsByCategory =>
            Vulnerabilities.GroupBy(v => string.IsNullOrWhiteSpace(v.SourceCategory) ? "未分类" : v.SourceCategory)
                .ToDictionary(g => g.Key, g => g.Count());

        // 合规性检查结果
        public List<ComplianceCheckResult> ComplianceResults { get; set; } = new();

        // 总结
        public string ExecutiveSummary { get; set; }
        public List<string> KeyFindings { get; set; } = new();
        public List<string> ImmediateActions { get; set; } = new();
    }

    /// <summary>
    /// 合规性检查结果
    /// </summary>
    public class ComplianceCheckResult
    {
        public string Standard { get; set; } // 如 OWASP Top 10, 等保2.0
        public string CheckItem { get; set; }
        public bool IsPassed { get; set; }
        public string Details { get; set; }
        public List<string> RelatedVulnIds { get; set; } = new();
    }

    #endregion
}

/// <summary>报告索引项（2026-11-05）：列表页只需要这几个字段，不必反序列化整份报告。</summary>
public class SecurityReportIndexItem
{
    public string ReportId { get; set; } = "";
    public string ProjectName { get; set; } = "";
    public string ProjectVersion { get; set; } = "";
    public string TargetEnvironment { get; set; } = "";
    public string TestedBy { get; set; } = "";
    public DateTime GeneratedAt { get; set; }

    public int Total { get; set; }
    public int Critical { get; set; }
    public int High { get; set; }
    public int Medium { get; set; }
    public int Low { get; set; }

    public string JsonPath { get; set; } = "";
    public string HtmlPath { get; set; } = "";

    public string DisplayLabel =>
        $"{GeneratedAt:MM-dd HH:mm} · {ProjectName} {ProjectVersion} · {Total} 漏洞（严重 {Critical} / 高危 {High}）";
}
