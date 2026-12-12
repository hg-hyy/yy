using Core.Enums;

namespace Core.Models;

#region DTO

public class BugTicket
{
    public string Title { get; set; } = "";
    public string Description { get; set; } = "";
    public BugPriority Severity { get; set; }
    public List<string> Labels { get; set; } = new();
    public List<string> AffectedUrls { get; set; } = new();
    public string VulnerabilityName { get; set; } = "";
    public string CweId { get; set; } = "";
    public List<string> CveIds { get; set; } = new();
    public string Recommendation { get; set; } = "";
    public string ScanId { get; set; } = "";
    public string TargetAddress { get; set; } = "";
    public DateTime DetectedAt { get; set; }
    public int VulnCount { get; set; }
    public string ExternalId { get; set; } = "";
    public string ExternalUrl { get; set; } = "";
    public BugSyncStatus SyncStatus { get; set; }
    public string SyncMessage { get; set; } = "";
}

public class AiVulnAnalysisContext
{
    public string TargetAddress { get; set; } = "";
    public string ScanProfile { get; set; } = "";
    public DateTime ScanDate { get; set; }
    public int TotalVulnerabilities { get; set; }
    public int CriticalCount { get; set; }
    public int HighCount { get; set; }
    public int MediumCount { get; set; }
    public int LowCount { get; set; }
    public int InfoCount { get; set; }
    public List<VulnSummaryForAi> VulnerabilitySummaries { get; set; } = new();
    public List<VulnTypeCount> VulnTypeDistribution { get; set; } = new();
}

public class VulnSummaryForAi
{
    public string Name { get; set; } = "";
    public string Severity { get; set; } = "";
    public string CvssScore { get; set; } = "";
    public string AffectedUrl { get; set; } = "";
    public string Parameter { get; set; } = "";
    public string CweId { get; set; } = "";
    public string Description { get; set; } = "";
    public string Recommendation { get; set; } = "";
}

public class VulnTypeCount
{
    public string Name { get; set; } = "";
    public int Count { get; set; }
    public AwvsSeverity MaxSeverity { get; set; }
}

#endregion
