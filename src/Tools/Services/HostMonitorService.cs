using Core.Interfaces;
using Core.Models;
using System.Collections.Concurrent;
using System.Globalization;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Tools.Services;


public class HostMonitorService : IHostMonitor
{
    private readonly HttpClient _httpClient;
    private readonly ConcurrentDictionary<string, HostMetricsHistory> _histories = new();
    private readonly ConcurrentDictionary<string, HostMetricsSnapshot> _previousSnapshots = new();
    private readonly ConcurrentDictionary<string, Dictionary<string, double>> _previousRawMetrics = new();
    private readonly ConcurrentDictionary<string, int> _scrapeCounters = new();
    private readonly ConcurrentDictionary<string, int> _successCounters = new();
    private readonly List<AlertRule> _alertRules = new();
    private readonly ConcurrentDictionary<string, AlertEvent> _activeAlerts = new();
    private readonly ConcurrentDictionary<string, DateTime> _alertPendingSince = new();
    private CancellationTokenSource _monitoringCts = new();

    public event EventHandler<HostMetricsSnapshot> MetricsScraped;
    public event EventHandler<AlertEvent> AlertFired;
    public event EventHandler<AlertEvent> AlertResolved;
    public event EventHandler<string> LogOutput;


    #region ctor

    public HostMonitorService()
    {
        _httpClient = new HttpClient
        {
            Timeout = TimeSpan.FromSeconds(10)
        };

        InitializeDefaultAlertRules();
    }

    private void InitializeDefaultAlertRules()
    {
        _alertRules.AddRange(new[]
        {
                new AlertRule { Name = "CPU使用率过高", Metric = "cpu_usage", Condition = ">", Threshold = 90, DurationSeconds = 60, Severity = "严重" },
                new AlertRule { Name = "CPU使用率警告", Metric = "cpu_usage", Condition = ">", Threshold = 80, DurationSeconds = 120, Severity = "警告" },
                new AlertRule { Name = "内存使用率过高", Metric = "memory_usage", Condition = ">", Threshold = 90, DurationSeconds = 60, Severity = "严重" },
                new AlertRule { Name = "内存使用率警告", Metric = "memory_usage", Condition = ">", Threshold = 85, DurationSeconds = 120, Severity = "警告" },
                new AlertRule { Name = "磁盘空间不足", Metric = "disk_usage", Condition = ">", Threshold = 95, DurationSeconds = 0, Severity = "严重" },
                new AlertRule { Name = "磁盘空间警告", Metric = "disk_usage", Condition = ">", Threshold = 90, DurationSeconds = 0, Severity = "警告" },
            });
    }

    #endregion

    #region Prometheus API

    public async Task<List<HostConfig>> FetchPrometheusTargetsAsync(string prometheusUrl)
    {
        var list = new List<HostConfig>();
        try
        {
            var url = $"{prometheusUrl.TrimEnd('/')}/api/v1/targets?state=active";
            var response = await _httpClient.GetStringAsync(url);
            using var doc = JsonDocument.Parse(response);
            var root = doc.RootElement;

            if (root.GetProperty("status").GetString() == "success")
            {
                var activeTargets = root.GetProperty("data").GetProperty("activeTargets");
                foreach (var target in activeTargets.EnumerateArray())
                {
                    string instance = target.GetProperty("labels").GetProperty("instance").GetString() ?? string.Empty;
                    string job = target.GetProperty("labels").GetProperty("job").GetString() ?? string.Empty;

                    // activeTargets 里包含 health=down 的 target，必须带出来，否则会把死主机当成正常主机导入
                    string health = target.TryGetProperty("health", out var healthProp) ? healthProp.GetString() : null;
                    bool isUp = string.Equals(health, "up", StringComparison.OrdinalIgnoreCase);

                    // --- 自动判定端口和 OS ---
                    string osType = job.ToLowerInvariant().Contains("windows") ? "Windows" : "Linux";
                    int port = osType == "Windows" ? 9182 : 9100;
                    string host = instance;

                    var colon = instance.LastIndexOf(':');
                    if (colon > 0 && int.TryParse(instance[(colon + 1)..], out int p) && p is > 0 and <= 65535)
                    {
                        port = p;
                        host = instance[..colon];
                        // 9182 是 windows_exporter 的标准端口
                        if (port == 9182) osType = "Windows";
                    }

                    list.Add(new HostConfig
                    {
                        Name = job,
                        Host = host,
                        Port = port,
                        PrometheusInstance = instance, // 存储完整的标签值，这是查询的关键
                        PrometheusUrl = prometheusUrl,
                        MonitorMode = MonitorMode.Prometheus,
                        OsType = osType,
                        // 离线 target 默认不勾选；用户仍可手动勾选后导入
                        IsEnabled = isUp,
                        ConnectionStatus = isUp ? HostConnectionStatus.Connected : HostConnectionStatus.Disconnected
                    });
                }
            }
        }
        catch (Exception ex) { RaiseLog($"发现失败: {ex.Message}"); }
        return list;
    }


    /// <summary>
    /// Prometheus 即时查询 /api/v1/query
    /// 返回单个标量值；失败返回 double.NaN。
    /// </summary>
    private async Task<double> PrometheusInstantQueryAsync(string baseUrl, string query, CancellationToken ct)
    {
        try
        {
            var url = $"{baseUrl.TrimEnd('/')}/api/v1/query?query={Uri.EscapeDataString(query)}";
            var response = await _httpClient.GetStringAsync(url, ct);

            using var doc = JsonDocument.Parse(response);
            var root = doc.RootElement;

            if (root.GetProperty("status").GetString() == "success")
            {
                var result = root.GetProperty("data").GetProperty("result");
                if (result.GetArrayLength() > 0)
                {
                    // Prometheus 的数据结构: [timestamp, "value"]
                    var valStr = result[0].GetProperty("value")[1].GetString();
                    if (double.TryParse(valStr, NumberStyles.Float, CultureInfo.InvariantCulture, out double val))
                    {
                        return val;
                    }
                }
            }
        }
        catch (OperationCanceledException) { throw; }
        catch { /* 忽略错误，返回 NaN */ }
        return double.NaN;
    }


    /// <summary>
    /// Prometheus range query /api/v1/query_range
    /// 返回时序数据点列表；失败返回空列表。
    /// </summary>
    private async Task<List<DateTimePoint2>> PrometheusRangeQueryAsync(
        string prometheusUrl, string promql,
        DateTime start, DateTime end, int stepSeconds,
        CancellationToken ct)
    {
        var points = new List<DateTimePoint2>();
        try
        {
            var startTs = ((DateTimeOffset)start).ToUnixTimeSeconds();
            var endTs = ((DateTimeOffset)end).ToUnixTimeSeconds();

            // 核心修正：确保 step 格式为 "60s"，并且使用 Uri.EscapeDataString
            var url = $"{prometheusUrl.TrimEnd('/')}/api/v1/query_range" +
                      $"?query={Uri.EscapeDataString(promql)}" +
                      $"&start={startTs}&end={endTs}&step={stepSeconds}s";

            var json = await _httpClient.GetStringAsync(url, ct);
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;

            if (root.GetProperty("status").GetString() != "success") return points;

            // result 是 Vector 数组，每个元素代表一个标签组合的时序
            // 对于聚合 PromQL（avg by(instance)...），通常只有 1 个元素
            var results = root.GetProperty("data").GetProperty("result");
            foreach (var series in results.EnumerateArray())
            {
                foreach (var valuePair in series.GetProperty("values").EnumerateArray())
                {
                    var ts = valuePair[0].GetDouble();
                    var val = valuePair[1].GetString();
                    if (double.TryParse(val, NumberStyles.Float,
                        CultureInfo.InvariantCulture, out var d))
                    {
                        points.Add(new DateTimePoint2
                        {
                            DateTime = DateTimeOffset.FromUnixTimeSeconds((long)ts).LocalDateTime,
                            Value = d
                        });
                    }
                }
                // 只取第一个 series（聚合结果）
                break;
            }
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            RaiseLog($"[!] Prometheus range query 失败: {ex.Message}");
        }
        return points;
    }


    // NodeExporterService.cs 内部

    // 获取一组带标签的指标数据 (例如所有磁盘分区)
    private async Task<List<Tuple<string, double, Dictionary<string, string>>>> PrometheusVectorQueryAsync(
        string baseUrl, string query, CancellationToken ct)
    {
        var list = new List<Tuple<string, double, Dictionary<string, string>>>();
        try
        {
            var url = $"{baseUrl.TrimEnd('/')}/api/v1/query?query={Uri.EscapeDataString(query)}";
            var response = await _httpClient.GetStringAsync(url, ct);
            using var doc = JsonDocument.Parse(response);
            var root = doc.RootElement;

            if (root.GetProperty("status").GetString() == "success")
            {
                var results = root.GetProperty("data").GetProperty("result");
                foreach (var item in results.EnumerateArray())
                {
                    var labels = new Dictionary<string, string>();
                    foreach (var prop in item.GetProperty("metric").EnumerateObject())
                        labels[prop.Name] = prop.Value.GetString();

                    var valArray = item.GetProperty("value");
                    if (double.TryParse(valArray[1].GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out double val))
                    {
                        list.Add(new Tuple<string, double, Dictionary<string, string>>(query, val, labels));
                    }
                }
            }
        }
        catch (OperationCanceledException) { throw; }
        catch { }
        return list;
    }


    public async Task<HostMetricsSnapshot> ScrapeViaPrometheusAsync(HostConfig host, CancellationToken ct)
    {
        var prom = (host.PrometheusUrl ?? string.Empty).TrimEnd('/');
        if (string.IsNullOrWhiteSpace(prom))
        {
            RaiseLog($"[!] {host.DisplayName} 未配置 Prometheus 地址，已跳过采集");
            return null;
        }

        // instance 标签缺失时按 host:port 兜底，避免所有查询返回空集
        var inst = string.IsNullOrWhiteSpace(host.PrometheusInstance)
            ? $"{host.Host}:{host.Port}"
            : host.PrometheusInstance.Trim();
        var isWin = host.OsType == "Windows";

        _scrapeCounters.AddOrUpdate(host.Id, 1, (_, v) => v + 1);

        try
        {
            var snapshot = new HostMetricsSnapshot { HostId = host.Id, Timestamp = DateTime.Now };

            // 1. 构建 PromQL (Windows 用 or 兼容旧版 windows_exporter 指标名)
            string cpuQ = isWin
                ? $"100 - (avg(irate(windows_cpu_time_total{{instance='{inst}',mode='idle'}}[5m])) * 100)"
                : $"100 - (avg(irate(node_cpu_seconds_total{{instance='{inst}',mode='idle'}}[5m])) * 100)";

            string memTotalQ = isWin
                ? $"windows_memory_physical_total_bytes{{instance='{inst}'}} or windows_cs_physical_memory_bytes{{instance='{inst}'}}"
                : $"node_memory_MemTotal_bytes{{instance='{inst}'}}";
            string memAvailQ = isWin
                ? $"windows_memory_available_bytes{{instance='{inst}'}} or windows_os_physical_memory_free_bytes{{instance='{inst}'}}"
                : $"node_memory_MemAvailable_bytes{{instance='{inst}'}}";

            string cpuCoreQ = isWin
                ? $"count(windows_cpu_time_total{{instance='{inst}',mode='idle'}})"
                : $"count(node_cpu_seconds_total{{instance='{inst}',mode='idle'}})";

            // 网络总计查询 (用于顶部卡片)
            string netRxSumQ = isWin
                ? $"sum(irate(windows_net_bytes_received_total{{instance='{inst}'}}[5m]))"
                : $"sum(irate(node_network_receive_bytes_total{{instance='{inst}',device!='lo'}}[5m]))";
            string netTxSumQ = isWin
                ? $"sum(irate(windows_net_bytes_sent_total{{instance='{inst}'}}[5m]))"
                : $"sum(irate(node_network_transmit_bytes_total{{instance='{inst}',device!='lo'}}[5m]))";

            // 磁盘/网络 列表查询 (用于详情 Tab)
            string diskSizeQ = isWin
                ? $"windows_logical_disk_size_bytes{{instance='{inst}'}}"
                : $"node_filesystem_size_bytes{{instance='{inst}',fstype!~'tmpfs|devtmpfs|squashfs'}}";
            string diskFreeQ = isWin
                ? $"windows_logical_disk_free_bytes{{instance='{inst}'}}"
                : $"node_filesystem_avail_bytes{{instance='{inst}',fstype!~'tmpfs|devtmpfs|squashfs'}}";

            string netRxListQ = isWin ? $"irate(windows_net_bytes_received_total{{instance='{inst}'}}[5m])" : $"irate(node_network_receive_bytes_total{{instance='{inst}',device!='lo'}}[5m])";
            string netTxListQ = isWin ? $"irate(windows_net_bytes_sent_total{{instance='{inst}'}}[5m])" : $"irate(node_network_transmit_bytes_total{{instance='{inst}',device!='lo'}}[5m])";
            string netRxTotalQ = isWin ? $"windows_net_bytes_received_total{{instance='{inst}'}}" : $"node_network_receive_bytes_total{{instance='{inst}',device!='lo'}}";
            string netTxTotalQ = isWin ? $"windows_net_bytes_sent_total{{instance='{inst}'}}" : $"node_network_transmit_bytes_total{{instance='{inst}',device!='lo'}}";

            // 2. 并行执行所有任务（每个查询只发起一次）
            var tCpu = PrometheusInstantQueryAsync(prom, cpuQ, ct);
            var tMemTotal = PrometheusInstantQueryAsync(prom, memTotalQ, ct);
            var tMemAvail = PrometheusInstantQueryAsync(prom, memAvailQ, ct);
            var tCore = PrometheusInstantQueryAsync(prom, cpuCoreQ, ct);
            var tNetRxSum = PrometheusInstantQueryAsync(prom, netRxSumQ, ct);
            var tNetTxSum = PrometheusInstantQueryAsync(prom, netTxSumQ, ct);
            var tDiskSizes = PrometheusVectorQueryAsync(prom, diskSizeQ, ct);
            var tDiskFrees = PrometheusVectorQueryAsync(prom, diskFreeQ, ct);
            var tNetRxList = PrometheusVectorQueryAsync(prom, netRxListQ, ct);
            var tNetTxList = PrometheusVectorQueryAsync(prom, netTxListQ, ct);
            var tNetRxTotal = PrometheusVectorQueryAsync(prom, netRxTotalQ, ct);
            var tNetTxTotal = PrometheusVectorQueryAsync(prom, netTxTotalQ, ct);
            var tNetRxErr = isWin
                ? Task.FromResult(new List<Tuple<string, double, Dictionary<string, string>>>())
                : PrometheusVectorQueryAsync(prom, $"node_network_receive_errs_total{{instance='{inst}',device!='lo'}}", ct);
            var tNetTxErr = isWin
                ? Task.FromResult(new List<Tuple<string, double, Dictionary<string, string>>>())
                : PrometheusVectorQueryAsync(prom, $"node_network_transmit_errs_total{{instance='{inst}',device!='lo'}}", ct);

            await Task.WhenAll(tCpu, tMemTotal, tMemAvail, tCore, tNetRxSum, tNetTxSum,
                      tDiskSizes, tDiskFrees, tNetRxList, tNetTxList, tNetRxTotal, tNetTxTotal,
                      tNetRxErr, tNetTxErr);

            // 2.1 一条基础指标都查不到时，instance 实际不可采；不能造一个全 0 的"正常"快照
            bool hasAnyData = !double.IsNaN(tCpu.Result)
                || !double.IsNaN(tMemTotal.Result)
                || tDiskSizes.Result.Count > 0
                || tNetRxList.Result.Count > 0;
            if (!hasAnyData)
            {
                host.ConnectionStatus = HostConnectionStatus.Error;
                RaiseLog($"[!] {host.DisplayName} 无可用指标（target 可能已下线或 instance 标签不匹配: {inst}）");
                return null;
            }

            // 3. 填充基础快照数据
            snapshot.CpuUsagePercent = FixNaN(tCpu.Result);
            snapshot.CpuCoreCount = Math.Max(0, (int)FixNaN(tCore.Result));
            snapshot.MemoryTotalBytes = (long)FixNaN(tMemTotal.Result);
            snapshot.MemoryAvailableBytes = (long)FixNaN(tMemAvail.Result);
            if (snapshot.MemoryTotalBytes > 0 && snapshot.MemoryAvailableBytes > 0)
            {
                snapshot.MemoryAvailableBytes = Math.Min(snapshot.MemoryAvailableBytes, snapshot.MemoryTotalBytes);
                snapshot.MemoryUsedBytes = snapshot.MemoryTotalBytes - snapshot.MemoryAvailableBytes;
                snapshot.MemoryUsagePercent = (double)snapshot.MemoryUsedBytes / snapshot.MemoryTotalBytes * 100;
            }

            snapshot.NetworkReceiveBytesPerSec = FixNaN(tNetRxSum.Result);
            snapshot.NetworkTransmitBytesPerSec = FixNaN(tNetTxSum.Result);

            // 4. 组装磁盘分区列表
            var diskList = new List<DiskMetrics>();
            string diskLabel = isWin ? "volume" : "mountpoint";
            foreach (var sizeItem in tDiskSizes.Result)
            {
                var mountPoint = sizeItem.Item3.GetValueOrDefault(diskLabel) ?? "Unknown";
                var fsType = isWin ? "NTFS" : sizeItem.Item3.GetValueOrDefault("fstype") ?? string.Empty;

                if (!isWin && IsVirtualMount(mountPoint, fsType)) continue;

                var freeItem = tDiskFrees.Result.FirstOrDefault(f =>
                    f.Item3.GetValueOrDefault(diskLabel) == mountPoint &&
                    f.Item3.GetValueOrDefault("fstype") == fsType);
                freeItem ??= tDiskFrees.Result.FirstOrDefault(f => f.Item3.GetValueOrDefault(diskLabel) == mountPoint);

                double total = sizeItem.Item2;
                double free = freeItem?.Item2 ?? 0;
                if (free > total) free = total;

                diskList.Add(new DiskMetrics
                {
                    Device = isWin ? mountPoint : sizeItem.Item3.GetValueOrDefault("device") ?? mountPoint,
                    MountPoint = mountPoint,
                    FsType = fsType,
                    TotalBytes = (long)total,
                    AvailableBytes = (long)free,
                    UsedBytes = (long)Math.Max(0, total - free),
                    UsagePercent = total > 0 ? (1 - free / total) * 100 : 0
                });
            }
            snapshot.Disks = diskList;

            // 5. 组装网络接口列表
            var netList = new List<NetworkInterfaceMetrics>();
            string netLabel = isWin ? "nic" : "device";

            foreach (var rxItem in tNetRxList.Result)
            {
                var nicName = rxItem.Item3.GetValueOrDefault(netLabel) ?? "Unknown";

                var txItem = tNetTxList.Result.FirstOrDefault(x => x.Item3.GetValueOrDefault(netLabel) == nicName);
                var rxTotalItem = tNetRxTotal.Result.FirstOrDefault(x => x.Item3.GetValueOrDefault(netLabel) == nicName);
                var txTotalItem = tNetTxTotal.Result.FirstOrDefault(x => x.Item3.GetValueOrDefault(netLabel) == nicName);
                var rxErrItem = tNetRxErr.Result.FirstOrDefault(x => x.Item3.GetValueOrDefault(netLabel) == nicName);
                var txErrItem = tNetTxErr.Result.FirstOrDefault(x => x.Item3.GetValueOrDefault(netLabel) == nicName);

                netList.Add(new NetworkInterfaceMetrics
                {
                    Name = nicName,
                    ReceiveBytesPerSec = FixNaN(rxItem.Item2),
                    TransmitBytesPerSec = txItem != null ? FixNaN(txItem.Item2) : 0,
                    ReceiveBytesTotal = rxTotalItem != null ? (long)rxTotalItem.Item2 : 0,
                    TransmitBytesTotal = txTotalItem != null ? (long)txTotalItem.Item2 : 0,
                    ReceiveErrorsTotal = rxErrItem != null ? (long)rxErrItem.Item2 : 0,
                    TransmitErrorsTotal = txErrItem != null ? (long)txErrItem.Item2 : 0
                });
            }
            snapshot.NetworkInterfaces = netList;

            // 6. 写入历史与状态（报告/可用性都依赖这里）
            var history = _histories.GetOrAdd(host.Id, id => new HostMetricsHistory { HostId = id });
            history.AddSnapshot(snapshot);
            MonitorHistoryStore.Append(host.Id, snapshot);   // ★ 落盘：重启不丢趋势（2026-11-17）
            _successCounters.AddOrUpdate(host.Id, 1, (_, v) => v + 1);
            _previousSnapshots[host.Id] = snapshot;
            host.LastScrapeTime = snapshot.Timestamp;
            host.ConnectionStatus = HostConnectionStatus.Connected;

            CheckAlerts(host, snapshot);

            MetricsScraped?.Invoke(this, snapshot);
            return snapshot;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            host.ConnectionStatus = HostConnectionStatus.Error;
            RaiseLog($"[!] Prometheus 采集 {host.DisplayName} 失败: {ex.Message}");
            return null;
        }
    }

    private static bool IsVirtualMount(string mountPoint, string fsType)
    {
        if (fsType is "tmpfs" or "devtmpfs" or "squashfs") return true;
        return mountPoint.StartsWith("/snap", StringComparison.OrdinalIgnoreCase)
            || mountPoint.StartsWith("/sys", StringComparison.OrdinalIgnoreCase)
            || mountPoint.StartsWith("/proc", StringComparison.OrdinalIgnoreCase)
            || mountPoint.StartsWith("/run", StringComparison.OrdinalIgnoreCase);
    }

    private double FixNaN(double val) => double.IsNaN(val) || double.IsInfinity(val) ? 0 : val;

    public async Task<HistoryQueryResult> QueryHistoryAsync(
    HostConfig host, HistoryQueryRequest request, CancellationToken ct = default)
    {
        var result = new HistoryQueryResult
        {
            HostId = host.Id,
            StartTime = request.StartTime,
            EndTime = request.EndTime,
        };

        if (host.MonitorMode != MonitorMode.Prometheus)
        {
            // NodeExporter 模式：从本地内存历史读取
            return BuildHistoryFromLocalCache(host.Id, request, result);
        }

        // Prometheus 模式：发起 range query
        var prom = host.PrometheusUrl.TrimEnd('/');
        var inst = string.IsNullOrWhiteSpace(host.PrometheusInstance)
                   ? $"{host.Host}:{host.Port}" : host.PrometheusInstance;

        var queries = host.OsType == "Windows"
            ? HistoryQueryRequest.WindowsQueries
            : request.Queries;

        var totalSeconds = Math.Max(0, (request.EndTime - request.StartTime).TotalSeconds);
        var step = Math.Max(Math.Max(request.StepSeconds, 5), (int)Math.Ceiling(totalSeconds / 1000));

        RaiseLog($"[~] Prometheus 历史查询: {request.StartTime:HH:mm} ~ {request.EndTime:HH:mm} step={step}s");

        var tasks = queries.ToDictionary(
            kv => kv.Key,
            kv => PrometheusRangeQueryAsync(
                prom,
                kv.Value.Replace("{instance}", inst),
                request.StartTime, request.EndTime, step, ct));

        try
        {
            await Task.WhenAll(tasks.Values);
            foreach (var kv in tasks)
                result.Series[kv.Key] = kv.Value.Result;

            var totalPoints = result.Series.Values.Sum(v => v.Count);
            if (totalPoints == 0)
            {
                // 全部为空通常是 instance 标签写错或该时段无采集数据，必须如实反馈
                result.IsSuccess = false;
                result.ErrorMessage = $"Prometheus 在所选时段未返回数据（instance={inst}）";
                RaiseLog($"[!] 历史查询无数据: {inst}");
                return result;
            }

            result.IsSuccess = true;

            // 同步数据到缓存，供报告引擎使用（空序列不覆盖已有缓存）
            var history = _histories.GetOrAdd(host.Id, id => new HostMetricsHistory
            {
                HostId = id,
                MaxDataPoints = 5000 // 增加容量以容纳更长的时间范围
            });

            if (result.Series.TryGetValue("CPU 使用率", out var cpuData) && cpuData.Count > 0)
                history.CpuUsage = ToMetricPoints(cpuData);

            if (result.Series.TryGetValue("内存使用率", out var memData) && memData.Count > 0)
                history.MemoryUsage = ToMetricPoints(memData);

            if (result.Series.TryGetValue("磁盘读速率", out var drData) && drData.Count > 0)
                history.DiskRead = ToMetricPoints(drData);

            if (result.Series.TryGetValue("磁盘写速率", out var dwData) && dwData.Count > 0)
                history.DiskWrite = ToMetricPoints(dwData);

            if (result.Series.TryGetValue("网络接收速率", out var rxData) && rxData.Count > 0)
                history.NetworkReceive = ToMetricPoints(rxData);

            if (result.Series.TryGetValue("网络发送速率", out var txData) && txData.Count > 0)
                history.NetworkTransmit = ToMetricPoints(txData);

            if (result.Series.TryGetValue("磁盘使用率", out var duData) && duData.Count > 0)
                history.DiskUsage = ToMetricPoints(duData);

            RaiseLog($"[✓] 历史查询并同步缓存完成，共 {totalPoints} 个数据点");
        }
        catch (Exception ex)
        {
            result.IsSuccess = false;
            result.ErrorMessage = ex.Message;
            RaiseLog($"[!] 历史查询失败: {ex.Message}");
        }

        return result;
    }

    private static List<MetricDataPoint> ToMetricPoints(List<DateTimePoint2> points)
        => points.Select(p => new MetricDataPoint { Timestamp = p.DateTime, Value = p.Value }).ToList();


    /// <summary>从本地内存缓存构建历史结果（NodeExporter 模式）</summary>
    private HistoryQueryResult BuildHistoryFromLocalCache(
        string hostId, HistoryQueryRequest request, HistoryQueryResult result)
    {
        if (!_histories.TryGetValue(hostId, out var live))
        {
            result.IsSuccess = false;
            result.ErrorMessage = "暂无本地历史数据，请先启动监控";
            return result;
        }

        var h = live.Snapshot();

        List<DateTimePoint2> Filter(List<MetricDataPoint> src)
            => src
                .Where(p => p.Timestamp >= request.StartTime && p.Timestamp <= request.EndTime)
                .Select(p => new DateTimePoint2 { DateTime = p.Timestamp, Value = p.Value })
                .ToList();

        result.Series["CPU 使用率"] = Filter(h.CpuUsage);
        result.Series["内存使用率"] = Filter(h.MemoryUsage);
        result.Series["磁盘使用率"] = Filter(h.DiskUsage);
        result.Series["磁盘读速率"] = Filter(h.DiskRead);
        result.Series["磁盘写速率"] = Filter(h.DiskWrite);
        result.Series["网络接收速率"] = Filter(h.NetworkReceive);
        result.Series["网络发送速率"] = Filter(h.NetworkTransmit);

        if (!result.Series.Values.Any(v => v.Count > 0))
        {
            result.IsSuccess = false;
            result.ErrorMessage = "所选时段内没有本地采集数据";
            return result;
        }

        result.IsSuccess = true;
        return result;
    }

    /// <inheritdoc/>
    public async Task<List<PrometheusAlert>> GetPrometheusAlertsAsync(
        string prometheusUrl, CancellationToken ct = default)
    {
        var alerts = new List<PrometheusAlert>();
        try
        {
            var url = $"{prometheusUrl.TrimEnd('/')}/api/v1/alerts";
            var json = await _httpClient.GetStringAsync(url, ct);
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.GetProperty("status").GetString() != "success") return alerts;

            foreach (var a in root.GetProperty("data").GetProperty("alerts").EnumerateArray())
            {
                var labels = a.GetProperty("labels");
                var annotations = a.TryGetProperty("annotations", out var ann) ? ann : default;

                string GetLabel(string key)
                    => labels.TryGetProperty(key, out var v) ? v.GetString() ?? "" : "";
                string GetAnnotation(string key)
                    => annotations.ValueKind != JsonValueKind.Undefined &&
                       annotations.TryGetProperty(key, out var v) ? v.GetString() ?? "" : "";

                string activeAt = a.TryGetProperty("activeAt", out var at) ? at.GetString() : null;

                alerts.Add(new PrometheusAlert
                {
                    Name = GetLabel("alertname"),
                    State = a.TryGetProperty("state", out var st) ? st.GetString() : "unknown",
                    Severity = GetLabel("severity"),
                    Summary = GetAnnotation("summary"),
                    Instance = GetLabel("instance"),
                    ActiveAt = activeAt != null && DateTime.TryParse(activeAt, out var dt)
                                ? dt.ToLocalTime() : DateTime.Now
                });
            }
        }
        catch (Exception ex)
        {
            RaiseLog($"[!] 获取 Prometheus 告警失败: {ex.Message}");
        }
        return alerts;
    }

    /// <inheritdoc/>
    public async Task<(bool success, string version)> TestPrometheusConnectionAsync(string prometheusUrl)
    {
        try
        {
            var url = $"{prometheusUrl.TrimEnd('/')}/api/v1/status/buildinfo";
            var json = await _httpClient.GetStringAsync(url);
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.GetProperty("status").GetString() == "success")
            {
                var ver = root.GetProperty("data")
                              .TryGetProperty("version", out var v) ? v.GetString() : "unknown";
                return (true, ver);
            }
            return (false, "响应格式异常");
        }
        catch (Exception ex)
        {
            return (false, ex.Message);
        }
    }

    #endregion

    #region Connection & Scraping

    public async Task<bool> TestConnectionAsync(HostConfig host)
    {
        try
        {
            if (host.MonitorMode == MonitorMode.Prometheus)
            {
                var prom = (host.PrometheusUrl ?? string.Empty).TrimEnd('/');
                if (string.IsNullOrWhiteSpace(prom)) return false;

                // 只测 Prometheus 自身 /-/healthy 会把"服务在线但目标已下线"判成成功，
                // 这里直接确认该 instance 是否真的有主机指标
                var inst = string.IsNullOrWhiteSpace(host.PrometheusInstance)
                    ? $"{host.Host}:{host.Port}"
                    : host.PrometheusInstance.Trim();
                var metric = host.OsType == "Windows" ? "windows_cpu_time_total" : "node_cpu_seconds_total";
                var count = await PrometheusInstantQueryAsync(
                    prom, $"count({metric}{{instance='{inst}'}})", CancellationToken.None);
                return count >= 1;
            }
            else
            {
                // 测试直连 Exporter 的 metrics 接口
                var response = await _httpClient.GetAsync(host.Endpoint);
                return response.IsSuccessStatusCode;
            }
        }
        catch
        {
            return false;
        }
    }

    public async Task<HostMetricsSnapshot> ScrapeMetricsAsync(HostConfig host, CancellationToken ct = default)
    {
        try
        {
            var response = await _httpClient.GetStringAsync(host.Endpoint, ct);
            var metrics = ParsePrometheusMetrics(response);
            var snapshot = BuildSnapshot(host, metrics);

            host.ConnectionStatus = HostConnectionStatus.Connected;
            host.LastScrapeTime = DateTime.Now;

            // 存储历史
            var history = _histories.GetOrAdd(host.Id, _ => new HostMetricsHistory { HostId = host.Id });
            history.AddSnapshot(snapshot);
            MonitorHistoryStore.Append(host.Id, snapshot);   // ★ 落盘：重启不丢趋势（2026-11-17）

            // 更新计数器
            _scrapeCounters.AddOrUpdate(host.Id, 1, (_, v) => v + 1);
            _successCounters.AddOrUpdate(host.Id, 1, (_, v) => v + 1);

            // 保存当前原始指标用于下次计算速率
            _previousRawMetrics[host.Id] = metrics;
            _previousSnapshots[host.Id] = snapshot;

            // 检查告警
            CheckAlerts(host, snapshot);

            MetricsScraped?.Invoke(this, snapshot);
            return snapshot;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            host.ConnectionStatus = HostConnectionStatus.Error;
            _scrapeCounters.AddOrUpdate(host.Id, 1, (_, v) => v + 1);
            RaiseLog($"[-] 采集 {host.DisplayName} 失败: {ex.Message}");
            return null;
        }
    }

    public async Task StartMonitoringAsync(IEnumerable<HostConfig> hosts, CancellationToken ct = default)
    {
        var hostList = hosts.ToList();

        RaiseLog($"[+] 监控循环已启动: {string.Join(", ", hostList.Select(h => h.DisplayName))}");

        while (!ct.IsCancellationRequested)
        {
            var tasks = hostList
                .Where(h => h.IsEnabled)
                .Select(h => ScrapeMetricsAsync(h, ct));

            try
            {
                await Task.WhenAll(tasks);
            }
            catch (OperationCanceledException) { break; }

            var minInterval = hostList
                .Where(h => h.IsEnabled)
                .Select(h => h.ScrapeIntervalSeconds)
                .DefaultIfEmpty(15)
                .Min();

            try
            {
                await Task.Delay(TimeSpan.FromSeconds(Math.Max(minInterval, 5)), ct);
            }
            catch (TaskCanceledException) { break; }
        }

        RaiseLog($"[*] 监控循环已停止: {string.Join(", ", hostList.Select(h => h.DisplayName))}");
    }

    public void StopMonitoring()
    {
        _monitoringCts?.Cancel();
    }

    #endregion

    #region Metrics Parsing

    private Dictionary<string, double> ParsePrometheusMetrics(string metricsText)
    {
        var result = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);

        foreach (var line in metricsText.Split('\n'))
        {
            if (string.IsNullOrWhiteSpace(line) || line.StartsWith('#'))
                continue;

            // 格式: metric_name{labels} value [timestamp]
            // 或: metric_name value [timestamp]
            var match = Regex.Match(line, @"^([a-zA-Z_:][a-zA-Z0-9_:]*)(\{[^}]*\})?\s+([-+]?[0-9]*\.?[0-9]+(?:[eE][-+]?[0-9]+)?)\s*(\d+)?$");

            if (match.Success)
            {
                var metricName = match.Groups[1].Value;
                var labels = match.Groups[2].Value;
                var valueStr = match.Groups[3].Value;

                if (double.TryParse(valueStr, NumberStyles.Float, CultureInfo.InvariantCulture, out var value))
                {
                    var key = string.IsNullOrEmpty(labels) ? metricName : $"{metricName}{labels}";
                    result[key] = value;
                }
            }
        }

        return result;
    }

    private HostMetricsSnapshot BuildSnapshot(HostConfig host, Dictionary<string, double> metrics)
    {
        var snapshot = new HostMetricsSnapshot
        {
            HostId = host.Id,
            Timestamp = DateTime.Now
        };

        // 获取上一次的原始指标用于计算速率
        _previousRawMetrics.TryGetValue(host.Id, out var prevMetrics);
        _previousSnapshots.TryGetValue(host.Id, out var prevSnapshot);
        var timeDelta = prevSnapshot != null
            ? (DateTime.Now - prevSnapshot.Timestamp).TotalSeconds
            : host.ScrapeIntervalSeconds;

        if (timeDelta <= 0) timeDelta = host.ScrapeIntervalSeconds;

        // CPU
        BuildCpuMetrics(snapshot, metrics, prevMetrics, timeDelta, host.OsType);

        // Memory
        BuildMemoryMetrics(snapshot, metrics, host.OsType);

        // Disk
        BuildDiskMetrics(snapshot, metrics, prevMetrics, timeDelta, host.OsType);

        // Network
        BuildNetworkMetrics(snapshot, metrics, prevMetrics, timeDelta, host.OsType);

        // System
        BuildSystemMetrics(snapshot, metrics);

        return snapshot;
    }

    private void BuildCpuMetrics(HostMetricsSnapshot snapshot, Dictionary<string, double> metrics,
        Dictionary<string, double> prevMetrics, double timeDelta, string osType)
    {
        /*        if (osType == "Windows")
                {
                    // windows_exporter 使用 windows_cpu_time_total
                    var cpuModes = new[] { "idle", "user", "privileged", "interrupt", "dpc" };
                    double totalCurrent = 0, idleCurrent = 0;
                    double totalPrev = 0, idlePrev = 0;
                    int coreCount = 0;

                    var corePattern = new Regex(@"windows_cpu_time_total\{core=""(\d+)"",mode=""(\w+)""\}");
                    var cores = new HashSet<string>();

                    foreach (var kvp in metrics.Where(m => m.Key.StartsWith("windows_cpu_time_total")))
                    {
                        var match = corePattern.Match(kvp.Key);
                        if (match.Success)
                        {
                            cores.Add(match.Groups[1].Value);
                            var mode = match.Groups[2].Value;
                            totalCurrent += kvp.Value;
                            if (mode == "idle") idleCurrent += kvp.Value;

                            if (prevMetrics != null && prevMetrics.TryGetValue(kvp.Key, out var prev))
                            {
                                totalPrev += prev;
                                if (mode == "idle") idlePrev += prev;
                            }
                        }
                    }

                    coreCount = cores.Count;
                    snapshot.CpuCoreCount = coreCount > 0 ? coreCount : 1;

                    if (prevMetrics != null && totalCurrent > totalPrev)
                    {
                        var totalDelta = totalCurrent - totalPrev;
                        var idleDelta = idleCurrent - idlePrev;
                        snapshot.CpuUsagePercent = Math.Max(0, Math.Min(100, (1 - idleDelta / totalDelta) * 100));
                    }
                }
        */
        if (osType == "Windows")
        {
            // 修正正则表达式：将 (\d+) 改为 ([^""]+)，以支持 "0,0" 这种带逗号的格式
            var corePattern = new Regex(@"windows_cpu_time_total\{core=""([^""]+)"",mode=""(\w+)""\}");
            double totalCurrent = 0, idleCurrent = 0;
            double totalPrev = 0, idlePrev = 0;
            var cores = new HashSet<string>();

            foreach (var kvp in metrics.Where(m => m.Key.StartsWith("windows_cpu_time_total")))
            {
                var match = corePattern.Match(kvp.Key);
                if (match.Success)
                {
                    cores.Add(match.Groups[1].Value); // 现在能匹配 "0,0"
                    var mode = match.Groups[2].Value;
                    totalCurrent += kvp.Value;
                    if (mode == "idle") idleCurrent += kvp.Value;

                    if (prevMetrics != null && prevMetrics.TryGetValue(kvp.Key, out var prev))
                    {
                        totalPrev += prev;
                        if (mode == "idle") idlePrev += prev;
                    }
                }
            }

            // 如果上述匹配失败，尝试获取总逻辑核心数指标
            if (cores.Count == 0 && metrics.TryGetValue("windows_cpu_logical_processor", out var count))
                snapshot.CpuCoreCount = (int)count;
            else
                snapshot.CpuCoreCount = cores.Count > 0 ? cores.Count : 1;

            if (prevMetrics != null && totalCurrent > totalPrev)
            {
                var totalDelta = totalCurrent - totalPrev;
                var idleDelta = idleCurrent - idlePrev;
                snapshot.CpuUsagePercent = Math.Max(0, Math.Min(100, (1 - idleDelta / totalDelta) * 100));
            }
        }


        else
        {
            // Linux node_exporter: node_cpu_seconds_total
            var cpuPattern = new Regex(@"node_cpu_seconds_total\{cpu=""(\d+)"",mode=""(\w+)""\}");
            var currentByMode = new Dictionary<string, double>();
            var prevByMode = new Dictionary<string, double>();
            var cores = new HashSet<string>();

            foreach (var kvp in metrics.Where(m => m.Key.StartsWith("node_cpu_seconds_total")))
            {
                var match = cpuPattern.Match(kvp.Key);
                if (match.Success)
                {
                    var core = match.Groups[1].Value;
                    var mode = match.Groups[2].Value;
                    cores.Add(core);

                    currentByMode.TryGetValue(mode, out var cur);
                    currentByMode[mode] = cur + kvp.Value;

                    if (prevMetrics != null && prevMetrics.TryGetValue(kvp.Key, out var prev))
                    {
                        prevByMode.TryGetValue(mode, out var p);
                        prevByMode[mode] = p + prev;
                    }
                }
            }

            snapshot.CpuCoreCount = cores.Count > 0 ? cores.Count : 1;

            if (prevMetrics != null && currentByMode.Count > 0 && prevByMode.Count > 0)
            {
                double totalDelta = 0;
                double idleDelta = 0;
                double userDelta = 0;
                double systemDelta = 0;
                double iowaitDelta = 0;

                foreach (var mode in currentByMode.Keys)
                {
                    var delta = currentByMode[mode] - (prevByMode.ContainsKey(mode) ? prevByMode[mode] : 0);
                    totalDelta += delta;

                    switch (mode)
                    {
                        case "idle": idleDelta = delta; break;
                        case "user": userDelta = delta; break;
                        case "system": systemDelta = delta; break;
                        case "iowait": iowaitDelta = delta; break;
                    }
                }

                if (totalDelta > 0)
                {
                    snapshot.CpuUsagePercent = Math.Max(0, Math.Min(100, (1 - idleDelta / totalDelta) * 100));
                    snapshot.CpuUserPercent = userDelta / totalDelta * 100;
                    snapshot.CpuSystemPercent = systemDelta / totalDelta * 100;
                    snapshot.CpuIoWaitPercent = iowaitDelta / totalDelta * 100;
                }
            }

            // Load Average
            if (metrics.TryGetValue("node_load1", out var load1))
                snapshot.LoadAverage1 = load1;
            if (metrics.TryGetValue("node_load5", out var load5))
                snapshot.LoadAverage5 = load5;
            if (metrics.TryGetValue("node_load15", out var load15))
                snapshot.LoadAverage15 = load15;
        }
    }

    private void BuildMemoryMetrics(HostMetricsSnapshot snapshot, Dictionary<string, double> metrics, string osType)
    {
        if (osType == "Windows")
        {
            // 尝试新版本 v0.31+ 指标名
            if (metrics.TryGetValue("windows_memory_physical_total_bytes", out var total))
                snapshot.MemoryTotalBytes = (long)total;
            // 兼容老版本指标名
            else if (metrics.TryGetValue("windows_cs_physical_memory_bytes", out var totalOld))
                snapshot.MemoryTotalBytes = (long)totalOld;

            // 尝试新版本 v0.31+ 指标名 (Available)
            if (metrics.TryGetValue("windows_memory_available_bytes", out var avail))
                snapshot.MemoryAvailableBytes = (long)avail;
            // 兼容老版本指标名
            else if (metrics.TryGetValue("windows_os_physical_memory_free_bytes", out var freeOld))
                snapshot.MemoryAvailableBytes = (long)freeOld;

            if (snapshot.MemoryTotalBytes > 0)
            {
                snapshot.MemoryUsedBytes = snapshot.MemoryTotalBytes - snapshot.MemoryAvailableBytes;
                snapshot.MemoryUsagePercent = (double)snapshot.MemoryUsedBytes / snapshot.MemoryTotalBytes * 100;
            }
        }
        else
        {
            // Linux node_exporter
            if (metrics.TryGetValue("node_memory_MemTotal_bytes", out var memTotal))
                snapshot.MemoryTotalBytes = (long)memTotal;

            if (metrics.TryGetValue("node_memory_MemAvailable_bytes", out var memAvail))
                snapshot.MemoryAvailableBytes = (long)memAvail;
            else if (metrics.TryGetValue("node_memory_MemFree_bytes", out var memFree))
                snapshot.MemoryAvailableBytes = (long)memFree;

            if (snapshot.MemoryTotalBytes > 0)
            {
                snapshot.MemoryUsedBytes = snapshot.MemoryTotalBytes - snapshot.MemoryAvailableBytes;
                snapshot.MemoryUsagePercent = (double)snapshot.MemoryUsedBytes / snapshot.MemoryTotalBytes * 100;
            }

            if (metrics.TryGetValue("node_memory_SwapTotal_bytes", out var swapTotal))
                snapshot.SwapTotalBytes = (long)swapTotal;
            if (metrics.TryGetValue("node_memory_SwapFree_bytes", out var swapFree))
                snapshot.SwapUsedBytes = snapshot.SwapTotalBytes - (long)swapFree;
            if (snapshot.SwapTotalBytes > 0)
                snapshot.SwapUsagePercent = (double)snapshot.SwapUsedBytes / snapshot.SwapTotalBytes * 100;
        }
    }

    private void BuildDiskMetrics(HostMetricsSnapshot snapshot, Dictionary<string, double> metrics,
        Dictionary<string, double> prevMetrics, double timeDelta, string osType)
    {
        var disks = new List<DiskMetrics>();

        if (osType == "Windows")
        {
            // windows_logical_disk_size_bytes, windows_logical_disk_free_bytes
            var diskPattern = new Regex(@"windows_logical_disk_size_bytes\{volume=""([^""]+)""\}");
            foreach (var kvp in metrics.Where(m => m.Key.Contains("windows_logical_disk_size_bytes")))
            {
                var match = diskPattern.Match(kvp.Key);
                if (match.Success)
                {
                    var volume = match.Groups[1].Value;
                    var freeKey = $"windows_logical_disk_free_bytes{{volume=\"{volume}\"}}";

                    var disk = new DiskMetrics
                    {
                        Device = volume,
                        MountPoint = volume,
                        FsType = "NTFS",
                        TotalBytes = (long)kvp.Value
                    };

                    if (metrics.TryGetValue(freeKey, out var freeBytes))
                    {
                        disk.AvailableBytes = (long)freeBytes;
                        disk.UsedBytes = disk.TotalBytes - disk.AvailableBytes;
                        disk.UsagePercent = disk.TotalBytes > 0
                            ? (double)disk.UsedBytes / disk.TotalBytes * 100
                            : 0;
                    }

                    disks.Add(disk);
                }
            }

            // Disk IO
            double readTotal = 0, writeTotal = 0, prevReadTotal = 0, prevWriteTotal = 0;
            foreach (var kvp in metrics.Where(m => m.Key.Contains("windows_logical_disk_read_bytes_total")))
            {
                readTotal += kvp.Value;
                if (prevMetrics != null && prevMetrics.TryGetValue(kvp.Key, out var prev))
                    prevReadTotal += prev;
            }
            foreach (var kvp in metrics.Where(m => m.Key.Contains("windows_logical_disk_write_bytes_total")))
            {
                writeTotal += kvp.Value;
                if (prevMetrics != null && prevMetrics.TryGetValue(kvp.Key, out var prev))
                    prevWriteTotal += prev;
            }

            if (prevMetrics != null && timeDelta > 0)
            {
                snapshot.DiskReadBytesPerSec = Math.Max(0, (readTotal - prevReadTotal) / timeDelta);
                snapshot.DiskWriteBytesPerSec = Math.Max(0, (writeTotal - prevWriteTotal) / timeDelta);
            }
        }
        else
        {
            // Linux: node_filesystem_size_bytes, node_filesystem_avail_bytes
            var fsPattern = new Regex(@"node_filesystem_size_bytes\{device=""([^""]*)"",fstype=""([^""]*)"",mountpoint=""([^""]*)""\}");

            foreach (var kvp in metrics.Where(m => m.Key.Contains("node_filesystem_size_bytes")))
            {
                var match = fsPattern.Match(kvp.Key);
                if (match.Success)
                {
                    var device = match.Groups[1].Value;
                    var fstype = match.Groups[2].Value;
                    var mountpoint = match.Groups[3].Value;

                    // 跳过虚拟文件系统
                    if (fstype == "tmpfs" || fstype == "devtmpfs" || fstype == "squashfs" ||
                        mountpoint.StartsWith("/snap") || mountpoint.StartsWith("/sys") ||
                        mountpoint.StartsWith("/proc") || mountpoint.StartsWith("/run"))
                        continue;

                    var availKey = $"node_filesystem_avail_bytes{{device=\"{device}\",fstype=\"{fstype}\",mountpoint=\"{mountpoint}\"}}";

                    var disk = new DiskMetrics
                    {
                        Device = device,
                        MountPoint = mountpoint,
                        FsType = fstype,
                        TotalBytes = (long)kvp.Value
                    };

                    if (metrics.TryGetValue(availKey, out var availBytes))
                    {
                        disk.AvailableBytes = (long)availBytes;
                        disk.UsedBytes = disk.TotalBytes - disk.AvailableBytes;
                        disk.UsagePercent = disk.TotalBytes > 0
                            ? (double)disk.UsedBytes / disk.TotalBytes * 100
                            : 0;
                    }

                    disks.Add(disk);
                }
            }

            // Disk IO: node_disk_read_bytes_total, node_disk_written_bytes_total
            double readTotal = 0, writeTotal = 0, prevReadTotal = 0, prevWriteTotal = 0;
            foreach (var kvp in metrics.Where(m => m.Key.Contains("node_disk_read_bytes_total")))
            {
                readTotal += kvp.Value;
                if (prevMetrics != null && prevMetrics.TryGetValue(kvp.Key, out var prev))
                    prevReadTotal += prev;
            }
            foreach (var kvp in metrics.Where(m => m.Key.Contains("node_disk_written_bytes_total")))
            {
                writeTotal += kvp.Value;
                if (prevMetrics != null && prevMetrics.TryGetValue(kvp.Key, out var prev))
                    prevWriteTotal += prev;
            }

            if (prevMetrics != null && timeDelta > 0)
            {
                snapshot.DiskReadBytesPerSec = Math.Max(0, (readTotal - prevReadTotal) / timeDelta);
                snapshot.DiskWriteBytesPerSec = Math.Max(0, (writeTotal - prevWriteTotal) / timeDelta);
            }
        }

        snapshot.Disks = disks;
    }

    private void BuildNetworkMetrics(HostMetricsSnapshot snapshot, Dictionary<string, double> metrics,
        Dictionary<string, double> prevMetrics, double timeDelta, string osType)
    {
        var interfaces = new List<NetworkInterfaceMetrics>();
        double totalRxCurrent = 0, totalTxCurrent = 0;
        double totalRxPrev = 0, totalTxPrev = 0;

        if (osType == "Windows")
        {
            var nicPattern = new Regex(@"windows_net_bytes_received_total\{nic=""([^""]+)""\}");

            foreach (var kvp in metrics.Where(m => m.Key.Contains("windows_net_bytes_received_total")))
            {
                var match = nicPattern.Match(kvp.Key);
                if (!match.Success) continue;

                var nicName = match.Groups[1].Value;
                var txKey = $"windows_net_bytes_sent_total{{nic=\"{nicName}\"}}";

                var iface = new NetworkInterfaceMetrics
                {
                    Name = nicName,
                    ReceiveBytesTotal = (long)kvp.Value
                };

                if (metrics.TryGetValue(txKey, out var txBytes))
                    iface.TransmitBytesTotal = (long)txBytes;

                totalRxCurrent += kvp.Value;
                totalTxCurrent += iface.TransmitBytesTotal;

                if (prevMetrics != null)
                {
                    if (prevMetrics.TryGetValue(kvp.Key, out var prevRx))
                    {
                        totalRxPrev += prevRx;
                        iface.ReceiveBytesPerSec = Math.Max(0, (kvp.Value - prevRx) / timeDelta);
                    }
                    if (prevMetrics.TryGetValue(txKey, out var prevTx))
                    {
                        totalTxPrev += prevTx;
                        iface.TransmitBytesPerSec = Math.Max(0, (iface.TransmitBytesTotal - prevTx) / timeDelta);
                    }
                }

                interfaces.Add(iface);
            }
        }
        else
        {
            // Linux: node_network_receive_bytes_total, node_network_transmit_bytes_total
            var netPattern = new Regex(@"node_network_receive_bytes_total\{device=""([^""]+)""\}");

            foreach (var kvp in metrics.Where(m => m.Key.Contains("node_network_receive_bytes_total")))
            {
                var match = netPattern.Match(kvp.Key);
                if (!match.Success) continue;

                var device = match.Groups[1].Value;

                // 跳过 loopback
                if (device == "lo") continue;

                var txKey = $"node_network_transmit_bytes_total{{device=\"{device}\"}}";
                var rxPktKey = $"node_network_receive_packets_total{{device=\"{device}\"}}";
                var txPktKey = $"node_network_transmit_packets_total{{device=\"{device}\"}}";
                var rxErrKey = $"node_network_receive_errs_total{{device=\"{device}\"}}";
                var txErrKey = $"node_network_transmit_errs_total{{device=\"{device}\"}}";

                var iface = new NetworkInterfaceMetrics
                {
                    Name = device,
                    ReceiveBytesTotal = (long)kvp.Value
                };

                if (metrics.TryGetValue(txKey, out var txBytes))
                    iface.TransmitBytesTotal = (long)txBytes;
                if (metrics.TryGetValue(rxPktKey, out var rxPkt))
                    iface.ReceivePacketsTotal = (long)rxPkt;
                if (metrics.TryGetValue(txPktKey, out var txPkt))
                    iface.TransmitPacketsTotal = (long)txPkt;
                if (metrics.TryGetValue(rxErrKey, out var rxErr))
                    iface.ReceiveErrorsTotal = (long)rxErr;
                if (metrics.TryGetValue(txErrKey, out var txErr))
                    iface.TransmitErrorsTotal = (long)txErr;

                totalRxCurrent += kvp.Value;
                totalTxCurrent += iface.TransmitBytesTotal;

                if (prevMetrics != null)
                {
                    if (prevMetrics.TryGetValue(kvp.Key, out var prevRx))
                    {
                        totalRxPrev += prevRx;
                        iface.ReceiveBytesPerSec = Math.Max(0, (kvp.Value - prevRx) / timeDelta);
                    }
                    if (prevMetrics.TryGetValue(txKey, out var prevTx))
                    {
                        totalTxPrev += prevTx;
                        iface.TransmitBytesPerSec = Math.Max(0, (iface.TransmitBytesTotal - prevTx) / timeDelta);
                    }
                }

                interfaces.Add(iface);
            }
        }

        snapshot.NetworkInterfaces = interfaces;

        if (prevMetrics != null && timeDelta > 0)
        {
            snapshot.NetworkReceiveBytesPerSec = Math.Max(0, (totalRxCurrent - totalRxPrev) / timeDelta);
            snapshot.NetworkTransmitBytesPerSec = Math.Max(0, (totalTxCurrent - totalTxPrev) / timeDelta);
        }
    }

    private void BuildSystemMetrics(HostMetricsSnapshot snapshot, Dictionary<string, double> metrics)
    {
        if (metrics.TryGetValue("node_boot_time_seconds", out var bootTime) && bootTime > 0)
        {
            var bootDateTime = DateTimeOffset.FromUnixTimeSeconds((long)bootTime).LocalDateTime;
            snapshot.UptimeSeconds = Math.Max(0, (DateTime.Now - bootDateTime).TotalSeconds);
        }
        else if (metrics.TryGetValue("windows_system_system_up_time", out var winBootTime) && winBootTime > 0)
        {
            // windows_exporter 该指标是"开机时间戳(秒)"，不是已运行秒数
            if (winBootTime > 1_000_000_000)
                snapshot.UptimeSeconds = Math.Max(0, DateTimeOffset.Now.ToUnixTimeSeconds() - winBootTime);
            else
                snapshot.UptimeSeconds = winBootTime;
        }
    }

    #endregion

    #region Alerts

    private void CheckAlerts(HostConfig host, HostMetricsSnapshot snapshot)
    {
        var now = DateTime.Now;

        foreach (var rule in _alertRules.Where(r => r.IsEnabled))
        {
            var value = GetMetricValue(rule.Metric, snapshot);
            var isTriggered = EvaluateCondition(value, rule.Condition, rule.Threshold);
            var alertKey = $"{host.Id}_{rule.Name}";

            if (isTriggered)
            {
                if (_activeAlerts.ContainsKey(alertKey)) continue;

                // 规则里配置了 DurationSeconds 就必须持续满足才触发，避免瞬时抖动刷屏
                var since = _alertPendingSince.GetOrAdd(alertKey, now);
                if (rule.DurationSeconds > 0 && (now - since).TotalSeconds < rule.DurationSeconds) continue;

                var alert = new AlertEvent
                {
                    HostId = host.Id,
                    HostName = host.DisplayName,
                    RuleName = rule.Name,
                    Metric = rule.Metric,
                    CurrentValue = value,
                    Threshold = rule.Threshold,
                    Severity = rule.Severity,
                    FiredAt = now
                };

                _alertPendingSince.TryRemove(alertKey, out _);
                _activeAlerts[alertKey] = alert;
                AlertFired?.Invoke(this, alert);
                RaiseLog($"[!] 告警: {host.DisplayName} - {rule.Name} ({value:F1}% {rule.Condition} {rule.Threshold}%)");
            }
            else
            {
                _alertPendingSince.TryRemove(alertKey, out _);

                if (_activeAlerts.TryRemove(alertKey, out var resolved))
                {
                    resolved.ResolvedAt = now;
                    AlertResolved?.Invoke(this, resolved);
                    RaiseLog($"[✓] 恢复: {host.DisplayName} - {rule.Name}");
                }
            }
        }
    }

    private double GetMetricValue(string metric, HostMetricsSnapshot snapshot)
    {
        return metric switch
        {
            "cpu_usage" => snapshot.CpuUsagePercent,
            "memory_usage" => snapshot.MemoryUsagePercent,
            "disk_usage" => snapshot.Disks.Count > 0 ? snapshot.Disks.Max(d => d.UsagePercent) : 0,
            "network_receive" => snapshot.NetworkReceiveBytesPerSec,
            "network_transmit" => snapshot.NetworkTransmitBytesPerSec,
            "load_average" => snapshot.LoadAverage1,
            _ => 0
        };
    }

    private bool EvaluateCondition(double value, string condition, double threshold)
    {
        return condition switch
        {
            ">" => value > threshold,
            ">=" => value >= threshold,
            "<" => value < threshold,
            "<=" => value <= threshold,
            "==" => Math.Abs(value - threshold) < 0.001,
            _ => false
        };
    }

    #endregion

    #region History & Reports

    public HostMetricsHistory GetHistory(string hostId)
    {
        // 返回副本：调用方在 UI 线程读取，不能与采集线程共享可变 List
        if (_histories.TryGetValue(hostId, out var history)) return history.Snapshot();

        // ★ 2026-11-17：内存里没有（应用刚重启 / 主机刚被选中）就从磁盘读回来。
        //   旧实现直接返回 null ⇒ 重启后“过去 24 小时”永远是空白，而数据其实采过。
        var loaded = MonitorHistoryStore.Load(hostId);
        if (loaded.CpuUsage.Count == 0) return null;

        _histories.TryAdd(hostId, loaded);
        return loaded.Snapshot();
    }

    public HostMetricsSnapshot GetLatestSnapshot(string hostId)
    {
        return _previousSnapshots.TryGetValue(hostId, out var snapshot) ? snapshot : null;
    }

    public async Task<StabilityReport> GenerateStabilityReportAsync(HostConfig host, DateTime startTime, DateTime endTime)
    {
        // 1. 如果是 Prometheus 模式，先同步数据到临时 history 对象
        if (host.MonitorMode == MonitorMode.Prometheus)
        {
            await FetchHistoryToLocalCacheAsync(host, startTime, endTime);
        }

        // 2. 现在调用原有的计算逻辑（此时 _histories 已经被填满了）
        return GenerateStabilityReport(host, startTime, endTime);
    }

    private async Task FetchHistoryToLocalCacheAsync(HostConfig host, DateTime startTime, DateTime endTime)
    {
        // QueryHistoryAsync 已负责把 Prometheus 结果写入 _histories，这里只需发起查询
        var request = new HistoryQueryRequest
        {
            HostId = host.Id,
            StartTime = startTime,
            EndTime = endTime,
            StepSeconds = 60, // 报告精度：1分钟一个点足够
            Queries = host.OsType == "Windows" ? HistoryQueryRequest.WindowsQueries : HistoryQueryRequest.DefaultQueries
        };

        await QueryHistoryAsync(host, request);
    }

    public StabilityReport GenerateStabilityReport(HostConfig host, DateTime startTime, DateTime endTime)
    {
        // 检查缓存中是否有该主机的数据
        if (!_histories.TryGetValue(host.Id, out var live))
            return null;

        var history = live.Snapshot();

        var report = new StabilityReport
        {
            HostId = host.Id,
            HostName = host.DisplayName,
            OsType = host.OsType,
            ReportStartTime = startTime,
            ReportEndTime = endTime
        };

        // 1. 提取并过滤时间段内的数据
        var cpuData = history.CpuUsage.Where(d => d.Timestamp >= startTime && d.Timestamp <= endTime).ToList();
        var memData = history.MemoryUsage.Where(d => d.Timestamp >= startTime && d.Timestamp <= endTime).ToList();
        var diskReadData = history.DiskRead.Where(d => d.Timestamp >= startTime && d.Timestamp <= endTime).ToList();
        var diskWriteData = history.DiskWrite.Where(d => d.Timestamp >= startTime && d.Timestamp <= endTime).ToList();
        var diskUsageData = history.DiskUsage?.Where(d => d.Timestamp >= startTime && d.Timestamp <= endTime).ToList() ?? new List<MetricDataPoint>();
        var netRxData = history.NetworkReceive.Where(d => d.Timestamp >= startTime && d.Timestamp <= endTime).ToList();

        // 2. CPU 统计
        if (cpuData.Count > 0)
        {
            var values = cpuData.Select(d => d.Value).OrderBy(v => v).ToList();
            report.CpuAvgPercent = values.Average();
            report.CpuMaxPercent = values.Max();
            report.CpuMinPercent = values.Min();
            report.CpuP95Percent = GetPercentile(values, 95);
            report.CpuP99Percent = GetPercentile(values, 99);
            report.CpuHighUsageCount = values.Count(v => v > 80);
        }

        // 3. Memory 统计
        if (memData.Count > 0)
        {
            var values = memData.Select(d => d.Value).OrderBy(v => v).ToList();
            report.MemoryAvgPercent = values.Average();
            report.MemoryMaxPercent = values.Max();
            report.MemoryMinPercent = values.Min();
            report.MemoryP95Percent = GetPercentile(values, 95);
            report.MemoryHighUsageCount = values.Count(v => v > 85);
        }

        // 4. Disk 统计
        if (diskUsageData.Count > 0) report.DiskMaxUsagePercent = diskUsageData.Max(d => d.Value);
        if (diskReadData.Count > 0)
        {
            report.DiskAvgReadBytesPerSec = diskReadData.Average(d => d.Value);
            report.DiskMaxReadBytesPerSec = diskReadData.Max(d => d.Value);
        }
        if (diskWriteData.Count > 0)
        {
            report.DiskAvgWriteBytesPerSec = diskWriteData.Average(d => d.Value);
            report.DiskMaxWriteBytesPerSec = diskWriteData.Max(d => d.Value);
        }

        // 5. Network 统计
        if (netRxData.Count > 0)
        {
            report.NetworkAvgReceiveBytesPerSec = netRxData.Average(d => d.Value);
            report.NetworkMaxReceiveBytesPerSec = netRxData.Max(d => d.Value);
        }

        // 6. 可用性计算
        if (host.MonitorMode == MonitorMode.Prometheus)
        {
            // Prometheus 模式：可用性 = 实际点数 / 理论点数
            // 理论点数必须按实际采样步长算，否则 ceil(分钟数) 会让满数据的小时区间只显示 98.36%，
            // 而 24h 以上区间（step 会被自动放大）更是会把可用性算成 70% 以下。
            double stepSeconds = 60;
            if (cpuData.Count > 1)
            {
                // 取相邻点间隔的中位数，避免缺采产生的长间隔把步长带偏
                var deltas = new List<double>(cpuData.Count - 1);
                for (int i = 1; i < cpuData.Count; i++)
                {
                    var delta = (cpuData[i].Timestamp - cpuData[i - 1].Timestamp).TotalSeconds;
                    if (delta > 0) deltas.Add(delta);
                }
                if (deltas.Count > 0)
                {
                    deltas.Sort();
                    stepSeconds = deltas[deltas.Count / 2];
                }
            }

            // 理论点数按"数据实际覆盖区间 + 两端真正缺失的区间"推算：
            // Prometheus 返回的时间戳只精确到秒，窗口边界差 1 秒不应被判成一次不可用
            var expected = 1;
            if (cpuData.Count > 0)
            {
                var covered = (cpuData[^1].Timestamp - cpuData[0].Timestamp).TotalSeconds;
                expected = (int)Math.Round(covered / stepSeconds) + 1;

                var leadGap = (cpuData[0].Timestamp - startTime).TotalSeconds;
                var tailGap = (endTime - cpuData[^1].Timestamp).TotalSeconds;
                if (leadGap > stepSeconds) expected += (int)Math.Round(leadGap / stepSeconds);
                if (tailGap > stepSeconds) expected += (int)Math.Round(tailGap / stepSeconds);
            }

            report.TotalScrapeCount = Math.Max(Math.Max(1, expected), cpuData.Count);
            report.SuccessfulScrapeCount = cpuData.Count;
        }
        else
        {
            // NodeExporter 直连模式
            _scrapeCounters.TryGetValue(host.Id, out var total);
            _successCounters.TryGetValue(host.Id, out var success);
            report.TotalScrapeCount = total;
            report.SuccessfulScrapeCount = success;

            // 如果计数器为空（例如刚启动），回填点数防止可用性为 0
            if (report.TotalScrapeCount == 0)
            {
                report.TotalScrapeCount = cpuData.Count;
                report.SuccessfulScrapeCount = cpuData.Count;
            }
        }

        // 7. 计算评分和建议
        CalculateStabilityScore(report);
        GenerateRecommendations(report);

        return report;
    }


    private void CalculateStabilityScore(StabilityReport report)
    {
        double score = 100;
        var issues = new List<StabilityIssue>();

        // CPU 扣分
        if (report.CpuP95Percent > 90)
        {
            score -= 20;
            issues.Add(new StabilityIssue
            {
                Category = "CPU",
                Severity = "严重",
                Description = $"CPU P95使用率达到 {report.CpuP95Percent:F1}%，系统负载过高",
                OccurrenceCount = report.CpuHighUsageCount
            });
        }

        else if (report.CpuP95Percent > 80)
        {
            score -= 10;
            issues.Add(new StabilityIssue
            {
                Category = "CPU",
                Severity = "警告",
                Description = $"CPU P95使用率达到 {report.CpuP95Percent:F1}%，建议关注",
                OccurrenceCount = report.CpuHighUsageCount
            });
        }

        if (report.CpuMaxPercent > 95)
        {
            score -= 5;
            issues.Add(new StabilityIssue
            {
                Category = "CPU",
                Severity = "警告",
                Description = $"CPU峰值使用率达到 {report.CpuMaxPercent:F1}%"
            });
        }

        // Memory 扣分
        if (report.MemoryP95Percent > 90)
        {
            score -= 20;
            issues.Add(new StabilityIssue
            {
                Category = "Memory",
                Severity = "严重",
                Description = $"内存 P95使用率达到 {report.MemoryP95Percent:F1}%，存在OOM风险",
                OccurrenceCount = report.MemoryHighUsageCount
            });
        }
        else if (report.MemoryP95Percent > 85)
        {
            score -= 10;
            issues.Add(new StabilityIssue
            {
                Category = "Memory",
                Severity = "警告",
                Description = $"内存 P95使用率达到 {report.MemoryP95Percent:F1}%",
                OccurrenceCount = report.MemoryHighUsageCount
            });
        }

        // Disk 扣分
        if (report.DiskMaxUsagePercent > 90)
        {
            score -= 15;
            issues.Add(new StabilityIssue
            {
                Category = "Disk",
                Severity = "严重",
                Description = $"磁盘最大使用率达到 {report.DiskMaxUsagePercent:F1}%，空间即将耗尽"
            });
        }
        else if (report.DiskMaxUsagePercent > 80)
        {
            score -= 5;
            issues.Add(new StabilityIssue
            {
                Category = "Disk",
                Severity = "警告",
                Description = $"磁盘最大使用率达到 {report.DiskMaxUsagePercent:F1}%"
            });
        }

        // 可用性扣分
        if (report.AvailabilityPercent < 99)
        {
            score -= 15;
            issues.Add(new StabilityIssue
            {
                Category = "Availability",
                Severity = "严重",
                Description = $"可用性仅为 {report.AvailabilityPercent:F2}%，存在频繁不可达"
            });
        }
        else if (report.AvailabilityPercent < 99.9)
        {
            score -= 5;
            issues.Add(new StabilityIssue
            {
                Category = "Availability",
                Severity = "警告",
                Description = $"可用性为 {report.AvailabilityPercent:F2}%"
            });
        }

        report.StabilityScore = Math.Max(0, Math.Min(100, score));
        report.StabilityLevel = report.StabilityScore switch
        {
            >= 90 => "优秀",
            >= 75 => "良好",
            >= 60 => "一般",
            >= 40 => "较差",
            _ => "危险"
        };
        report.Issues = issues;
    }

    private void GenerateRecommendations(StabilityReport report)
    {
        var recommendations = new List<string>();

        if (report.CpuP95Percent > 80)
        {
            recommendations.Add("建议扩容CPU资源或优化高CPU消耗的进程");
            recommendations.Add("检查是否存在异常进程占用CPU");
        }

        if (report.MemoryP95Percent > 85)
        {
            recommendations.Add("建议增加内存或优化内存使用");
            recommendations.Add("检查是否存在内存泄漏");
        }

        if (report.DiskMaxUsagePercent > 80)
        {
            recommendations.Add("建议清理磁盘空间或扩容磁盘");
            recommendations.Add("检查日志文件是否需要轮转清理");
        }

        if (report.AvailabilityPercent < 99.9)
        {
            recommendations.Add("检查网络连通性和主机稳定性");
            recommendations.Add("确认node_exporter服务是否正常运行");
        }

        if (report.CpuAvgPercent < 10 && report.MemoryAvgPercent < 30)
        {
            recommendations.Add("主机资源利用率较低，可考虑缩容以节省成本");
        }

        if (recommendations.Count == 0)
        {
            recommendations.Add("系统运行稳定，各项指标正常");
        }

        report.Recommendations = recommendations;
    }

    private double GetPercentile(List<double> sortedValues, int percentile)
    {
        if (sortedValues.Count == 0) return 0;
        var index = (int)Math.Ceiling(percentile / 100.0 * sortedValues.Count) - 1;
        return sortedValues[Math.Max(0, Math.Min(index, sortedValues.Count - 1))];
    }

    #endregion

    #region Export

    private string GetEmbeddedChartJs()
    {
        // 这里的路径格式为: 你的命名空间.文件夹名.文件名
        var resourceName = "TestStudio.Resources.chart.umd.js";
        using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream(resourceName);
        if (stream == null) return string.Empty;
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    public async Task<string> ExportReportAsync(StabilityReport report, string format, string outputPath)
    {
        string content;

        switch (format.ToLower())
        {
            case "html":
                string chartJsLib = GetEmbeddedChartJs();
                var history = GetHistory(report.HostId);
                var cpuPoints = history?.CpuUsage ?? new List<MetricDataPoint>();
                var memPoints = history?.MemoryUsage ?? new List<MetricDataPoint>();
                // 2. 转换为 JSON 字符串
                var cpuDataJson = JsonSerializer.Serialize(cpuPoints.Select(x => new { t = x.Timestamp.ToString("yyyy-MM-dd HH:mm:ss"), y = x.Value }));
                var memDataJson = JsonSerializer.Serialize(memPoints.Select(x => new { t = x.Timestamp.ToString("yyyy-MM-dd HH:mm:ss"), y = x.Value }));

                content = GenerateHtmlReport(report, cpuDataJson, memDataJson, chartJsLib);
                break;
            case "csv":
                content = GenerateCsvReport(report);
                break;
            case "txt":
            default:
                content = GenerateTextReport(report);
                break;
        }

        // 导入主机的 HostName 直接取自 Prometheus job（形如 192.168.18.136:node-exporter），
        // 带冒号的文件名在 Windows 上会写成 NTFS 数据流，表面成功但落盘是个 0 字节文件
        var safeHostName = string.Concat(report.HostName.Select(c =>
            Path.GetInvalidFileNameChars().Contains(c) ? '_' : c));
        var fileName = $"stability_report_{safeHostName}_{report.ReportEndTime:yyyyMMdd_HHmmss}.{format}";
        var filePath = Path.Combine(outputPath, fileName);

        await File.WriteAllTextAsync(filePath, content, Encoding.UTF8);
        RaiseLog($"[+] 报告已导出: {filePath}");
        return filePath;
    }

    private string GenerateTextReport(StabilityReport report)
    {
        var sb = new StringBuilder();
        sb.AppendLine("═══════════════════════════════════════════════════════════════");
        sb.AppendLine("                    主机稳定性报告");
        sb.AppendLine("═══════════════════════════════════════════════════════════════");
        sb.AppendLine();
        sb.AppendLine($"  主机名称: {report.HostName}");
        sb.AppendLine($"  操作系统: {report.OsType}");
        sb.AppendLine($"  报告时段: {report.ReportStartTime:yyyy-MM-dd HH:mm} ~ {report.ReportEndTime:yyyy-MM-dd HH:mm}");
        sb.AppendLine($"  报告时长: {report.ReportDuration.TotalHours:F1} 小时");
        sb.AppendLine($"  可用性:   {report.AvailabilityPercent:F2}% ({report.SuccessfulScrapeCount}/{report.TotalScrapeCount})");
        sb.AppendLine();
        sb.AppendLine($"  ★ 稳定性评分: {report.StabilityScore:F0}/100 ({report.StabilityLevel})");
        sb.AppendLine();
        sb.AppendLine("───────────────────────────────────────────────────────────────");
        sb.AppendLine("  CPU 使用率");
        sb.AppendLine("───────────────────────────────────────────────────────────────");
        sb.AppendLine($"  平均: {report.CpuAvgPercent:F1}%  最大: {report.CpuMaxPercent:F1}%  最小: {report.CpuMinPercent:F1}%");
        sb.AppendLine($"  P95:  {report.CpuP95Percent:F1}%  P99: {report.CpuP99Percent:F1}%");
        sb.AppendLine($"  高负载次数(>80%): {report.CpuHighUsageCount}");
        sb.AppendLine();
        sb.AppendLine("───────────────────────────────────────────────────────────────");
        sb.AppendLine("  内存使用率");
        sb.AppendLine("───────────────────────────────────────────────────────────────");
        sb.AppendLine($"  平均: {report.MemoryAvgPercent:F1}%  最大: {report.MemoryMaxPercent:F1}%  最小: {report.MemoryMinPercent:F1}%");
        sb.AppendLine($"  P95:  {report.MemoryP95Percent:F1}%");
        sb.AppendLine($"  高使用次数(>85%): {report.MemoryHighUsageCount}");
        sb.AppendLine();
        sb.AppendLine("───────────────────────────────────────────────────────────────");
        sb.AppendLine("  磁盘");
        sb.AppendLine("───────────────────────────────────────────────────────────────");
        sb.AppendLine($"  最大使用率: {report.DiskMaxUsagePercent:F1}%");
        sb.AppendLine($"  平均读速率: {FormatBytesPerSec(report.DiskAvgReadBytesPerSec)}");
        sb.AppendLine($"  平均写速率: {FormatBytesPerSec(report.DiskAvgWriteBytesPerSec)}");
        sb.AppendLine($"  峰值读速率: {FormatBytesPerSec(report.DiskMaxReadBytesPerSec)}");
        sb.AppendLine($"  峰值写速率: {FormatBytesPerSec(report.DiskMaxWriteBytesPerSec)}");
        sb.AppendLine();
        sb.AppendLine("───────────────────────────────────────────────────────────────");
        sb.AppendLine("  网络");
        sb.AppendLine("───────────────────────────────────────────────────────────────");
        sb.AppendLine($"  平均接收: {FormatBytesPerSec(report.NetworkAvgReceiveBytesPerSec)}");
        sb.AppendLine($"  平均发送: {FormatBytesPerSec(report.NetworkAvgTransmitBytesPerSec)}");
        sb.AppendLine($"  峰值接收: {FormatBytesPerSec(report.NetworkMaxReceiveBytesPerSec)}");
        sb.AppendLine($"  峰值发送: {FormatBytesPerSec(report.NetworkMaxTransmitBytesPerSec)}");
        sb.AppendLine();

        if (report.Issues.Count > 0)
        {
            sb.AppendLine("───────────────────────────────────────────────────────────────");
            sb.AppendLine("  发现的问题");
            sb.AppendLine("───────────────────────────────────────────────────────────────");
            foreach (var issue in report.Issues)
            {
                sb.AppendLine($"  [{issue.Severity}] [{issue.Category}] {issue.Description}");
            }
            sb.AppendLine();
        }

        sb.AppendLine("───────────────────────────────────────────────────────────────");
        sb.AppendLine("  建议");
        sb.AppendLine("───────────────────────────────────────────────────────────────");
        foreach (var rec in report.Recommendations)
        {
            sb.AppendLine($"  • {rec}");
        }
        sb.AppendLine();
        sb.AppendLine("═══════════════════════════════════════════════════════════════");
        sb.AppendLine($"  生成时间: {DateTime.Now:yyyy-MM-dd HH:mm:ss}");
        sb.AppendLine("═══════════════════════════════════════════════════════════════");

        return sb.ToString();
    }

    private string GenerateHtmlReport(StabilityReport report, string CpuData, string MemData, string chartJsLib)
    {
        var sb = new StringBuilder();
        sb.AppendLine("<!DOCTYPE html>");
        sb.AppendLine("<html lang=\"zh-CN\">");
        sb.AppendLine("<head>");
        sb.AppendLine("<meta charset=\"UTF-8\">");
        sb.AppendLine("<title>主机稳定性报告</title>");
        sb.AppendLine("<style>");
        // 基础布局：将容器宽度调大（或设为 95%）以占满屏幕
        sb.AppendLine("body { font-family: 'Microsoft YaHei', sans-serif; background: #1e1e2e; color: #cdd6f4; padding: 20px; margin: 0; }");
        sb.AppendLine(".container { max-width: 1400px; margin: 0 auto; width: 95%; }");

        // 图表行布局：使用 Flex 布局实现两列并排
        sb.AppendLine(".charts-row { display: flex; flex-wrap: wrap; gap: 20px; margin: 24px 0; }");
        sb.AppendLine(".chart-container { flex: 1; min-width: 450px; background: #313244; padding: 20px; border-radius: 12px; box-shadow: 0 4px 6px rgba(0,0,0,0.2); box-sizing: border-box; }");
        sb.AppendLine(".chart-header { color: #89b4fa; margin-bottom: 15px; font-size: 16px; font-weight: bold; text-align: center; }");

        sb.AppendLine("h1 { color: #89b4fa; text-align: center; border-bottom: 2px solid #313244; padding-bottom: 16px; margin-top: 20px; }");
        sb.AppendLine("h2 { color: #a6e3a1; margin-top: 32px; border-left: 4px solid #a6e3a1; padding-left: 10px; }");
        sb.AppendLine(".info-grid { display: grid; grid-template-columns: repeat(auto-fit, minmax(200px, 1fr)); gap: 12px; margin: 16px 0; }");
        sb.AppendLine(".info-item { background: #313244; padding: 12px 16px; border-radius: 8px; }");
        sb.AppendLine(".info-label { color: #a6adc8; font-size: 12px; }");
        sb.AppendLine(".info-value { color: #cdd6f4; font-size: 18px; font-weight: bold; margin-top: 4px; }");
        sb.AppendLine(".score { text-align: center; margin: 24px 0; background: #313244; padding: 20px; border-radius: 12px; }");
        sb.AppendLine(".score-value { font-size: 64px; font-weight: bold; }");
        sb.AppendLine(".score-excellent { color: #a6e3a1; }");
        sb.AppendLine(".score-good { color: #89b4fa; }");
        sb.AppendLine(".score-fair { color: #f9e2af; }");
        sb.AppendLine(".score-poor { color: #fab387; }");
        sb.AppendLine(".score-danger { color: #f38ba8; }");
        sb.AppendLine("table { width: 100%; border-collapse: collapse; margin: 16px 0; background: #313244; border-radius: 8px; overflow: hidden; }");
        sb.AppendLine("th { background: #45475a; color: #a6adc8; padding: 12px; text-align: left; }");
        sb.AppendLine("td { padding: 12px; border-bottom: 1px solid #45475a; }");
        sb.AppendLine(".issue-critical { background: rgba(243, 139, 168, 0.1); color: #f38ba8; }");
        sb.AppendLine(".issue-warning { background: rgba(249, 226, 175, 0.1); color: #f9e2af; }");
        sb.AppendLine(".recommendation { background: #313244; padding: 12px; border-radius: 6px; margin: 8px 0; border-left: 4px solid #89b4fa; }");
        sb.AppendLine("</style>");

        sb.AppendLine("<script>");
        sb.AppendLine($"{chartJsLib}");
        sb.AppendLine("</script>");
        sb.AppendLine("</head>");

        sb.AppendLine("<body>");
        sb.AppendLine("<div class=\"container\">");
        sb.AppendLine("<h1>🖥️ 主机稳定性报告</h1>");

        // 基本信息
        sb.AppendLine("<div class=\"info-grid\">");
        sb.AppendLine($"<div class=\"info-item\"><div class=\"info-label\">主机名称</div><div class=\"info-value\">{report.HostName}</div></div>");
        sb.AppendLine($"<div class=\"info-item\"><div class=\"info-label\">操作系统</div><div class=\"info-value\">{report.OsType}</div></div>");
        sb.AppendLine($"<div class=\"info-item\"><div class=\"info-label\">报告时段</div><div class=\"info-value\">{report.ReportStartTime:MM-dd HH:mm} ~ {report.ReportEndTime:MM-dd HH:mm}</div></div>");
        sb.AppendLine($"<div class=\"info-item\"><div class=\"info-label\">可用性</div><div class=\"info-value\">{report.AvailabilityPercent:F2}%</div></div>");
        sb.AppendLine("</div>");

        // 评分
        var scoreClass = report.StabilityScore switch
        {
            >= 90 => "score-excellent",
            >= 75 => "score-good",
            >= 60 => "score-fair",
            >= 40 => "score-poor",
            _ => "score-danger"
        };
        sb.AppendLine($"<div class=\"score\"><div class=\"score-value {scoreClass}\">{report.StabilityScore:F0}</div><div>稳定性评分 - {report.StabilityLevel}</div></div>");

        // 核心改进点：图表并排容器
        sb.AppendLine("<h2>📈 性能曲线</h2>");
        sb.AppendLine("<div class=\"charts-row\">");

        // CPU 图表列
        sb.AppendLine("  <div class=\"chart-container\">");
        sb.AppendLine("    <div class=\"chart-header\">CPU 使用率趋势 (%)</div>");
        sb.AppendLine("    <canvas id=\"cpuChart\"></canvas>");
        sb.AppendLine("  </div>");

        // 内存 图表列
        sb.AppendLine("  <div class=\"chart-container\">");
        sb.AppendLine("    <div class=\"chart-header\">内存使用率趋势 (%)</div>");
        sb.AppendLine("    <canvas id=\"memChart\"></canvas>");
        sb.AppendLine("  </div>");

        sb.AppendLine("</div>"); // 结束 charts-row

        // 资源统计表格
        sb.AppendLine("<h2>📊 资源使用详细统计</h2>");
        sb.AppendLine("<table>");
        sb.AppendLine("<tr><th>指标</th><th>平均</th><th>最大</th><th>P95</th></tr>");
        sb.AppendLine($"<tr><td>CPU使用率</td><td>{report.CpuAvgPercent:F1}%</td><td>{report.CpuMaxPercent:F1}%</td><td>{report.CpuP95Percent:F1}%</td></tr>");
        sb.AppendLine($"<tr><td>内存使用率</td><td>{report.MemoryAvgPercent:F1}%</td><td>{report.MemoryMaxPercent:F1}%</td><td>{report.MemoryP95Percent:F1}%</td></tr>");
        sb.AppendLine($"<tr><td>磁盘最大使用率</td><td colspan=\"3\">{report.DiskMaxUsagePercent:F1}%</td></tr>");
        sb.AppendLine($"<tr><td>网络接收 (Avg/Max)</td><td colspan=\"2\">{FormatBytesPerSec(report.NetworkAvgReceiveBytesPerSec)}</td><td colspan=\"1\">{FormatBytesPerSec(report.NetworkMaxReceiveBytesPerSec)}</td></tr>");
        sb.AppendLine("</table>");

        // 问题列表
        if (report.Issues.Count > 0)
        {
            sb.AppendLine("<h2>⚠️ 异常事件分析</h2>");
            sb.AppendLine("<table>");
            sb.AppendLine("<tr><th>级别</th><th>类别</th><th>描述</th><th>次数</th></tr>");
            foreach (var issue in report.Issues)
            {
                var cssClass = issue.Severity == "严重" ? "issue-critical" : "issue-warning";
                sb.AppendLine($"<tr class=\"{cssClass}\"><td>{issue.Severity}</td><td>{issue.Category}</td><td>{issue.Description}</td><td>{issue.OccurrenceCount}</td></tr>");
            }
            sb.AppendLine("</table>");
        }

        // 建议
        sb.AppendLine("<h2>💡 优化建议</h2>");
        foreach (var rec in report.Recommendations)
        {
            sb.AppendLine($"<div class=\"recommendation\">{rec}</div>");
        }

        // Chart.js 初始化脚本
        sb.AppendLine($$"""
        <script>
        const commonOptions = {
            responsive: true,
            maintainAspectRatio: true,
            scales: {
                y: { 
                    min: 0, 
                    max: 100,
                    grid: { color: '#45475a' },
                    ticks: { color: '#bac2de' }
                },
                x: {
                    grid: { display: false },
                    ticks: { color: '#bac2de', maxRotation: 0, autoSkip: true, maxTicksLimit: 10 }
                }
            },
            plugins: {
                legend: { display: false }
            }
        };

        const cpuDataRaw = {{CpuData}};
        const memDataRaw = {{MemData}};

        new Chart(document.getElementById('cpuChart'), {
            type: 'line',
            data: {
                labels: cpuDataRaw.map(d => d.t),
                datasets: [{
                    data: cpuDataRaw.map(d => d.y),
                    borderColor: '#89b4fa',
                    backgroundColor: 'rgba(137, 180, 250, 0.2)',
                    fill: true,
                    tension: 0.3,
                    pointRadius: 0
                }]
            },
            options: commonOptions
        });

        new Chart(document.getElementById('memChart'), {
            type: 'line',
            data: {
                labels: memDataRaw.map(d => d.t),
                datasets: [{
                    data: memDataRaw.map(d => d.y),
                    borderColor: '#a6e3a1',
                    backgroundColor: 'rgba(166, 227, 161, 0.2)',
                    fill: true,
                    tension: 0.3,
                    pointRadius: 0
                }]
            },
            options: commonOptions
        });
        </script>
    """);

        sb.AppendLine($"<p style=\"text-align:center;color:#6c7086;margin-top:40px;padding-bottom:20px;\">报告生成于: {DateTime.Now:yyyy-MM-dd HH:mm:ss} | NodeExporter 监控系统</p>");
        sb.AppendLine("</div></body></html>");

        return sb.ToString();
    }

    private string GenerateCsvReport(StabilityReport report)
    {
        var sb = new StringBuilder();
        sb.AppendLine("指标,平均值,最大值,最小值,P95,P99");
        sb.AppendLine($"CPU使用率(%),{report.CpuAvgPercent:F2},{report.CpuMaxPercent:F2},{report.CpuMinPercent:F2},{report.CpuP95Percent:F2},{report.CpuP99Percent:F2}");
        sb.AppendLine($"内存使用率(%),{report.MemoryAvgPercent:F2},{report.MemoryMaxPercent:F2},{report.MemoryMinPercent:F2},{report.MemoryP95Percent:F2},");
        sb.AppendLine($"磁盘使用率(%),,{report.DiskMaxUsagePercent:F2},,,");
        sb.AppendLine($"磁盘读(B/s),{report.DiskAvgReadBytesPerSec:F0},{report.DiskMaxReadBytesPerSec:F0},,,");
        sb.AppendLine($"磁盘写(B/s),{report.DiskAvgWriteBytesPerSec:F0},{report.DiskMaxWriteBytesPerSec:F0},,,");
        sb.AppendLine($"网络接收(B/s),{report.NetworkAvgReceiveBytesPerSec:F0},{report.NetworkMaxReceiveBytesPerSec:F0},,,");
        sb.AppendLine($"网络发送(B/s),{report.NetworkAvgTransmitBytesPerSec:F0},{report.NetworkMaxTransmitBytesPerSec:F0},,,");
        sb.AppendLine();
        sb.AppendLine($"稳定性评分,{report.StabilityScore:F0}");
        sb.AppendLine($"稳定性等级,{report.StabilityLevel}");
        sb.AppendLine($"可用性(%),{report.AvailabilityPercent:F2}");
        return sb.ToString();
    }

    private static string FormatBytesPerSec(double bytesPerSec)
    {
        if (bytesPerSec < 1024) return $"{bytesPerSec:F0} B/s";
        if (bytesPerSec < 1024 * 1024) return $"{bytesPerSec / 1024:F1} KB/s";
        if (bytesPerSec < 1024.0 * 1024 * 1024) return $"{bytesPerSec / (1024 * 1024):F1} MB/s";
        return $"{bytesPerSec / (1024.0 * 1024 * 1024):F2} GB/s";
    }

    private void RaiseLog(string message)
    {
        LogOutput?.Invoke(this, $"[{DateTime.Now:HH:mm:ss}] {message}");
    }

    #endregion
}
