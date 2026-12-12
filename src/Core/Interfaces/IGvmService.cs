using Core.Models;
using System;
using System.Collections.Generic;
using System.Text;

namespace Core.Interfaces;

public interface IGvmService
{
    bool IsConnected { get; }
    bool IsAuthenticated { get; }

    /// <summary>实际生效的接入方式（Auto 模式下可能是 GSA 也可能是 GMP）—— 界面/日志要能说出来。</summary>
    GvmAccessMode ActiveMode { get; }

    // ── 连接 / 断开 ────────────────────────────────────────────────
    Task<(bool ok, string error)> ConnectAndAuthAsync(
        GvmConfig cfg, CancellationToken token = default);
    Task DisconnectAsync();
    Task<string> GetVersionAsync(CancellationToken token = default);

    // ── 元数据 ─────────────────────────────────────────────────────
    Task<List<GvmScanConfig>> GetScanConfigsAsync(CancellationToken token = default);
    Task<List<GvmScanner>> GetScannersAsync(CancellationToken token = default);
    Task<List<GvmPortList>> GetPortListsAsync(CancellationToken token = default);

    // ── 目标 ───────────────────────────────────────────────────────
    Task<List<GvmScanTarget>> GetTargetsAsync(CancellationToken token = default);
    Task<string> CreateTargetAsync(GvmScanTarget target, CancellationToken token = default);
    Task<bool> DeleteTargetAsync(string targetId, CancellationToken token = default);

    // ── 任务 ───────────────────────────────────────────────────────
    Task<List<GvmScanTask>> GetTasksAsync(CancellationToken token = default);

    /// <param name="scannerId">null → 使用 OpenVAS 默认扫描器</param>
    Task<string> CreateTaskAsync(
        string name, string targetId, string configId,
        string comment, string? scannerId = null,
        CancellationToken token = default);

    /// <returns>已提交的 Report ID（可能为空）</returns>
    Task<string> StartTaskAsync(string taskId, CancellationToken token = default);
    Task<bool> StopTaskAsync(string taskId, CancellationToken token = default);
    Task<bool> DeleteTaskAsync(string taskId, CancellationToken token = default);
    Task<GvmScanTask> GetTaskStatusAsync(string taskId, CancellationToken token = default);

    // ── 报告 ───────────────────────────────────────────────────────
    Task<GvmScanReport> GetReportAsync(string reportId, CancellationToken token = default);

    /// <summary>取报告原始 XML（翻译/留档用，吃 GMP 原格式不能回序列化）。</summary>
    Task<System.Xml.Linq.XDocument> GetReportXmlAsync(string reportId, CancellationToken token = default);

    /// <summary>NVT 漏洞库日期（yyyy-MM-dd）；取不到返回空串，不抛。</summary>
    Task<string> GetFeedVersionAsync(CancellationToken token = default);

    event Action<GvmScanTask>? OnTaskProgressUpdated;

    // ── 报告 ───────────────────────────────────────────────────────
    Task<List<string>> GetTaskReportIdsAsync(string taskId, CancellationToken token = default);
}

