using Core.Models;
using System;
using System.Collections.Generic;
using System.Text;

namespace Core.Interfaces;

/// <summary>
/// AWVS API 服务接口 — 统一入口
/// </summary>
public interface IAwvsApiService
{
    bool IsConnected { get; }
    event Action<AwvsScanTask>? OnScanProgressUpdated;

    // ── 连接 ───────────────────────────────────────────────────────
    Task<(bool ok, string error, string version)> ConnectAsync(AwvsConfig cfg, CancellationToken ct = default);
    void Disconnect();

    // ── 目标 ───────────────────────────────────────────────────────
    Task<List<AwvsTarget>> GetTargetsAsync(int limit = 100, CancellationToken ct = default);
    Task<string> CreateTargetAsync(string address, string description, AwvsTargetAuth? auth = null, CancellationToken ct = default);
    Task ConfigureTargetAsync(string targetId, AwvsTargetConfiguration config, CancellationToken ct = default);
    Task DeleteTargetAsync(string targetId, CancellationToken ct = default);

    // ── 扫描 ───────────────────────────────────────────────────────
    Task<List<AwvsScanTask>> GetScansAsync(int limit = 100, CancellationToken ct = default);
    Task<string> CreateScanAsync(string targetId, string profileId, CancellationToken ct = default);
    Task<AwvsScanTask> GetScanStatusAsync(string scanId, CancellationToken ct = default);
    Task<List<AwvsVulnerability>> GetScanVulnerabilitiesAsync(string scanId, string sessionId, CancellationToken ct = default);

    Task PauseScanAsync(string scanId, CancellationToken ct = default);
    Task ResumeScanAsync(string scanId, CancellationToken ct = default);
    Task AbortScanAsync(string scanId, CancellationToken ct = default);
    Task DeleteScanAsync(string scanId, CancellationToken ct = default);

    // ── 漏洞 ───────────────────────────────────────────────────────
    Task<AwvsVulnerability> GetVulnerabilityDetailAsync(string scanId, string sessionId, string vulnId, CancellationToken ct = default);

    // ── 报告 ───────────────────────────────────────────────────────
    Task<List<AwvsReportTemplate>> GetReportTemplatesAsync(CancellationToken ct = default);
    Task<string> CreateReportAsync(string scanId, string templateId, CancellationToken ct = default);
    Task<(bool ready, List<string> downloadUrls)> CheckReportStatusAsync(string reportId, CancellationToken ct = default);
    Task<byte[]> DownloadReportAsync(string downloadUrl, CancellationToken ct = default);
    Task<AwvsScanReport> GetScanReportAsync(string scanId, CancellationToken ct = default);

    // ── 统计 / 配置 ───────────────────────────────────────────────
    Task<(int targets, int scans, int running)> GetDashboardCountsAsync(CancellationToken ct = default);
    List<AwvsScanProfile> GetScanProfiles();
}

