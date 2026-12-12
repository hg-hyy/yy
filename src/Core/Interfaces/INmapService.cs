using Core.Models;
using System;
using System.Collections.Generic;
using System.Text;

namespace Core.Interfaces;

/// <summary>
/// Nmap 服务接口
/// </summary>
public interface INmapService
{
    /// <summary>
    /// Nmap 是否可用
    /// </summary>
    bool IsAvailable { get; }

    /// <summary>
    /// 当前是否正在扫描
    /// </summary>
    bool IsScanning { get; }

    /// <summary>
    /// 扫描进度事件
    /// </summary>
    event EventHandler<NmapProgressEventArgs> ScanProgressChanged;

    /// <summary>
    /// 主机发现事件
    /// </summary>
    event EventHandler<NmapHost> HostDiscovered;

    /// <summary>
    /// 输出行事件（实时日志）
    /// </summary>
    event EventHandler<NmapOutputEventArgs> OutputReceived;

    /// <summary>
    /// 检测 Nmap 是否已安装
    /// </summary>
    Task<bool> CheckAvailabilityAsync();

    /// <summary>
    /// 获取 Nmap 版本
    /// </summary>
    Task<string> GetVersionAsync();

    /// <summary>
    /// 执行扫描
    /// </summary>
    Task<NmapScanJob> ExecuteScanAsync(NmapScanConfig config, CancellationToken cancellationToken = default);
    /// <summary>
    /// 使用用户自定义命令行执行扫描
    /// </summary>
    Task<NmapScanJob> ExecuteCustomCommandAsync(string commandLine, CancellationToken cancellationToken = default);

    /// <summary>
    /// 取消当前扫描
    /// </summary>
    void CancelScan();

    /// <summary>
    /// 构建命令行参数（预览用）
    /// </summary>
    string BuildCommandLine(NmapScanConfig config);

    /// <summary>
    /// 解析 XML 输出文件
    /// </summary>
    Task<NmapScanJob> ParseXmlResultAsync(string xmlFilePath);
}

