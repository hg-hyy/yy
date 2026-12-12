using Core.Models;

namespace Core.Interfaces;

public interface IHostMonitor
{
    event EventHandler<HostMetricsSnapshot> MetricsScraped;
    event EventHandler<AlertEvent> AlertFired;
    event EventHandler<AlertEvent> AlertResolved;
    event EventHandler<string> LogOutput;

    Task<bool> TestConnectionAsync(HostConfig host);
    Task<HostMetricsSnapshot> ScrapeMetricsAsync(HostConfig host, CancellationToken ct = default);
    Task StartMonitoringAsync(IEnumerable<HostConfig> hosts, CancellationToken ct = default);
    void StopMonitoring();

    HostMetricsHistory GetHistory(string hostId);

    /// <summary>最近一次成功采集的快照（用于切换主机时立即回填 UI）</summary>
    HostMetricsSnapshot GetLatestSnapshot(string hostId);
    StabilityReport GenerateStabilityReport(HostConfig host, DateTime startTime, DateTime endTime);

    // 增加一个异步生成方法
    Task<StabilityReport> GenerateStabilityReportAsync(HostConfig host, DateTime startTime, DateTime endTime);

    Task<string> ExportReportAsync(StabilityReport report, string format, string outputPath);

    // ── v2 新增 
    /// <summary>通过 Prometheus range query 查询历史数据</summary>
    Task<HistoryQueryResult> QueryHistoryAsync(HostConfig host, HistoryQueryRequest request, CancellationToken ct = default);

    /// <summary>从 Prometheus /api/v1/alerts 拉取当前告警</summary>
    Task<List<PrometheusAlert>> GetPrometheusAlertsAsync(string prometheusUrl, CancellationToken ct = default);

    /// <summary>测试 Prometheus 连接并返回版本信息</summary>
    Task<(bool success, string version)> TestPrometheusConnectionAsync(string prometheusUrl);

    Task<HostMetricsSnapshot> ScrapeViaPrometheusAsync(HostConfig host, CancellationToken ct);

    Task<List<HostConfig>> FetchPrometheusTargetsAsync(string prometheusUrl);

}

