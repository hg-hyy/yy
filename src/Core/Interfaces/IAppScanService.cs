using Core.Models;

namespace Core.Interfaces;

public interface IAppScanService
{
    // ── 状态 ───
    bool IsConfigured { get; }
    string Version { get; }

    // ── 配置（MCP）───
    Task<(bool ok, string version)> AutoDetectInstallPathAsync(CancellationToken ct = default);

    Task<(bool success, string error)> TryConnectAsync(string url, CancellationToken ct = default);
    // ── XML / .scan 文件导入 ───
    Task<ScanReport> ImportXmlReportAsync(string xmlFilePath, CancellationToken ct = default);
    Task<ScanTask> ImportScanFileAsync(string scanFilePath, CancellationToken ct = default);

    // ── 扫描执行 ───
    Task<ScanSession> StartScanAsync(ScanConfig config, CancellationToken ct = default);
    Task<ScanSession> ResumeScanAsync(string scanFilePath, string sessionId, string targetUrl = "", CancellationToken ct = default);
    Task<ScanSession> GetScanStatusAsync(ScanSession session, CancellationToken ct = default);
    Task StopScanAsync(ScanSession session, CancellationToken ct = default);
    Task<List<string>> GetScanLogAsync(string sessionId, int tailLines = 100, CancellationToken ct = default);

    Task DisconnectAsync();
    // ── 报告导出 ───
    Task<string> ExportXmlReportAsync(string scanFilePath, string outputPath, CancellationToken ct = default);
    Task<string> ExportFormattedReportAsync(string scanFilePath, string outputPath, string templateName, string format = "pdf", CancellationToken ct = default);

    // ── 事件 ───

    Task<List<string>> GetAvailablePoliciesAsync(CancellationToken ct = default);
    Task<List<string>> GetAvailableTemplatesAsync(CancellationToken ct = default);

    Task<List<AppScanSessionInfo>> GetActiveSessionsAsync();

    Task<bool> CleanupSessionAsync(string sessionId, bool deleteFiles = false, CancellationToken ct = default);

    Task<ScanReport> ImportXmlReportFromContentAsync(string xmlContent, string sourceName, CancellationToken ct = default);
    Task<ScanReport> ImportXmlReportFromServerPathAsync(string serverXmlPath, CancellationToken ct = default);

    Task<string> UploadFileAsync(string localFilePath, string subDir = "uploads", CancellationToken ct = default);
    Task<string> DownloadFileChunkRawAsync(string toolName, object payload, CancellationToken ct);

    Task<List<ScanReport>> GetRemoteReportsAsync(CancellationToken ct = default);

    Task<bool> DeleteReportAsync(string fileName, CancellationToken ct = default);


}

