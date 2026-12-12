using Core.Models;
using System;
using System.Collections.Generic;
using System.Text;

namespace Core.Interfaces;

/// <summary>
/// Nuclei 服务接口
/// </summary>
public interface INucleiService : IDisposable
{
    Task<bool> CheckAvailabilityAsync();
    Task<string> GetVersionAsync();
    Task<NucleiScanJob> ExecuteScanAsync(NucleiScanConfig config, CancellationToken cancellationToken = default);
    Task<Dictionary<string, int>> GetTemplateStatsAsync();

    /// <summary>
    /// 构建命令行。outputFile 为空时不附加 -o 参数（用于预览）。
    /// </summary>
    string BuildCommandLine(NucleiScanConfig config, string outputFile = null);

    void CancelScan();
    Task<List<NucleiVulnerability>> ParseJsonOutputAsync(string filePath);

    event EventHandler<NucleiProgressEventArgs> ScanProgressChanged;
    event EventHandler<NucleiVulnerability> VulnerabilityFound;
    event EventHandler<NucleiOutputEventArgs> OutputReceived;

    Task<bool> UpdateTemplatesAsync();
    Task<List<string>> GetTemplateListAsync(string filter = null);
}

