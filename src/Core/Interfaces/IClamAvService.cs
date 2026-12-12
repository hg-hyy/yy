using Core.Models;
using System;
using System.Collections.Generic;
using System.Text;

namespace Core.Interfaces;

/// <summary>
/// ClamAV 服务接口
/// </summary>
public interface IClamAvService
{
    /// <summary>
    /// 连接状态
    /// </summary>
    bool IsConnected { get; }

    /// <summary>
    /// 扫描进度事件
    /// </summary>
    event EventHandler<ClamAvProgressEventArgs> ScanProgressChanged;

    /// <summary>
    /// 单文件扫描完成事件
    /// </summary>
    event EventHandler<ClamAvScanResult> FileScanCompleted;

    /// <summary>
    /// 连接到 ClamAV 守护进程
    /// </summary>
    Task<bool> ConnectAsync(ClamAvConnectionConfig config);

    /// <summary>
    /// 断开连接
    /// </summary>
    void Disconnect();

    /// <summary>
    /// 测试连接（PING）
    /// </summary>
    Task<bool> PingAsync();

    /// <summary>
    /// 获取版本信息
    /// </summary>
    Task<string> GetVersionAsync();

    /// <summary>
    /// 获取数据库信息
    /// </summary>
    Task<List<ClamAvDatabaseInfo>> GetDatabaseInfoAsync();

    /// <summary>
    /// 重新加载病毒库
    /// </summary>
    Task<bool> ReloadDatabaseAsync();

    /// <summary>
    /// 扫描单个文件
    /// </summary>
    Task<ClamAvScanResult> ScanFileAsync(string filePath, CancellationToken cancellationToken = default);

    /// <summary>
    /// 扫描目录
    /// </summary>
    Task<List<ClamAvScanResult>> ScanDirectoryAsync(string directoryPath, bool recursive, CancellationToken cancellationToken = default);

    /// <summary>
    /// 扫描内存流
    /// </summary>
    Task<ClamAvScanResult> ScanStreamAsync(byte[] data, string fileName, CancellationToken cancellationToken = default);

    /// <summary>
    /// 获取统计信息
    /// </summary>
    Task<string> GetStatsAsync();
}

