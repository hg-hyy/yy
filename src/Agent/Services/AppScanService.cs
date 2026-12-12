using Core.Interfaces;
using Core.Services;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Core.Models;

namespace Agent.Services;


/// <summary>
/// AppScan 服务层 - 通过 MCP 协议调用 AppScanMcpTools 后端
/// 适配服务端统一 JSON 响应格式 { success, error, data }
/// </summary>
public class AppScanService : IAppScanService, IAsyncDisposable
{
    public bool IsConfigured { get; private set; }
    public string Version { get; private set; } = "";

    private ILogService _logService;
    private McpClient? _mcp;
    private string _mcpServerUrl;
    private readonly SemaphoreSlim _initLock = new(1, 1);
    private bool _initialized;
    private bool _isDisposed; // 增加一个状态位
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNameCaseInsensitive = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) }
    };

    public AppScanService(ILogService logService,string initialUrl = "")
    {
        _mcpServerUrl = initialUrl;
        _logService = logService;
    }


    public async Task DisconnectAsync()
    {
        await _initLock.WaitAsync();
        try
        {
            await CloseConnectionInternalAsync(); // 调用之前定义的私有清理方法
        }
        finally
        {
            _initLock.Release();
        }
    }

    private async Task CloseConnectionInternalAsync()
    {
        if (_mcp != null)
        {
            try
            {
                if (_mcp is IAsyncDisposable ad) await ad.DisposeAsync();
                else if (_mcp is IDisposable d) d.Dispose();
            }
            catch { /* 忽略关闭时的异常 */ }
            finally
            {
                _mcp = null;
                _initialized = false;
                IsConfigured = false; // 连接断开，配置状态应重置
            }
        }
    }

    public async Task<(bool success, string error)> TryConnectAsync(string url, CancellationToken ct = default)
    {
        if (_isDisposed) throw new ObjectDisposedException(nameof(AppScanService));

        string normalizedUrl = NormalizeMcpUrl(url);
        await _initLock.WaitAsync(ct);
        try
        {
            // 1. 清理旧客户端（不再调用 DisposeAsync）
            await CloseConnectionInternalAsync();

            _mcpServerUrl = normalizedUrl;

            // 验证 URI 合法性
            if (!Uri.TryCreate(_mcpServerUrl, UriKind.Absolute, out var uri))
            {
                return (false, "无效的服务器地址格式");
            }

            // 2. 建立新连接
            var transport = new HttpClientTransport(new HttpClientTransportOptions
            {
                Endpoint = new Uri(_mcpServerUrl)
            });

            // 注意：这里可能需要设置超时，防止死等
            _mcp = await McpClient.CreateAsync(transport, cancellationToken: ct);

            _initialized = true;
            // 建议：此处可以调用一个简单的 MCP 工具来验证 AppScan 是否真的可用
            return (true, "");
        }
        catch (Exception ex)
        {
            _initialized = false;
            return (false, $"连接失败: {ex.Message}");
        }
        finally
        {
            if (!_isDisposed) _initLock.Release();
        }
    }


    // 辅助方法：处理 MCP 服务端地址
    private string NormalizeMcpUrl(string url)
    {
        if (string.IsNullOrWhiteSpace(url)) return "";
        url = url.Trim();

        // 如果已经包含协议，直接返回
        if (url.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
            url.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            return url;
        }

        // 默认补全 http:// (MCP SSE 通常是 http)
        return "http://" + url;
    }




    // 资源释放逻辑
    public async ValueTask DisposeAsync()
    {
        if (_isDisposed) return;
        _isDisposed = true;

        await CloseConnectionInternalAsync();
        _initLock.Dispose(); // 只有在服务彻底销毁时才释放锁
    }


    // MCP 连接与调用基础设施
    private async Task EnsureInitializedAsync111(CancellationToken ct = default)
    {
        if (_initialized && _mcp != null) return;

        // 如果未初始化，尝试使用记录的 URL 自动重连
        var (ok, err) = await TryConnectAsync(_mcpServerUrl, ct);
        if (!ok) throw new Exception($"服务未就绪，请先检查连接设置: {err}");
    }


    private async Task EnsureInitializedAsync(CancellationToken ct = default)
    {
        if (_isDisposed) throw new ObjectDisposedException(nameof(AppScanService));
        if (_initialized && _mcp != null) return;

        var (ok, err) = await TryConnectAsync(_mcpServerUrl, ct);
        if (!ok) throw new Exception($"服务未就绪: {err}");
    }



    /// 调用 MCP Tool，解包统一响应格式，返回 data 节点的 JsonNode
    private async Task<JsonNode?> CallToolAsync(string toolName, Dictionary<string, object?> arguments, CancellationToken ct = default)
    {
        await EnsureInitializedAsync(ct);

        if (_mcp == null)
            throw new InvalidOperationException("MCP 客户端未初始化");

        // 移除 null 值参数
        var args = new Dictionary<string, object>();
        foreach (var kvp in arguments)
        {
            // 移除 null 和空字符串，避免服务端收到无意义参数
            if (kvp.Value == null) continue;
            if (kvp.Value is string s && string.IsNullOrWhiteSpace(s)) continue;
            args[kvp.Key] = kvp.Value;
        }

        var result = await _mcp.CallToolAsync(toolName, args, progress: null, cancellationToken: ct);

        var textContent = result.Content
            .OfType<TextContentBlock>()
            .Select(c => c.Text)
            .FirstOrDefault();

        if (string.IsNullOrWhiteSpace(textContent))
            throw new McpCallException(toolName, "MCP 返回内容为空");

        // 解析统一响应包装
        var envelope = JsonNode.Parse(textContent);
        if (envelope == null)
            throw new McpCallException(toolName, "MCP 返回内容不是有效 JSON");

        bool success = envelope["success"]?.GetValue<bool>() ?? false;
        if (!success)
        {
            string error = envelope["error"]?.GetValue<string>() ?? "未知错误";
            string? code = envelope["code"]?.GetValue<string>();
            throw new McpCallException(toolName, error, code);
        }

        return envelope["data"];
    }

    /// 调用 MCP Tool 并将 data 反序列化为指定类型
    private async Task<T> CallToolAsync<T>(string toolName, Dictionary<string, object?> arguments, CancellationToken ct = default)
    {
        var dataNode = await CallToolAsync(toolName, arguments, ct);
        if (dataNode == null)
            throw new McpCallException(toolName, "返回的 data 字段为 null");

        var result = dataNode.Deserialize<T>(JsonOpts);
        return result ?? throw new McpCallException(toolName, "data 反序列化结果为 null");
    }

    // 配置

    public async Task<(bool ok, string version)> AutoDetectInstallPathAsync(CancellationToken ct = default)
    {
        try
        {
            var data = await CallToolAsync<McpConfigureData>("configure_app_scan", new(), ct);
            Version = data.Version ?? "";
            IsConfigured = true;
            return (true, Version);
        }
        catch (McpCallException)
        {
            return (false, "");
        }
    }

    public async Task<string> DownloadFileChunkRawAsync(string toolName, object payload, CancellationToken ct)
    {
        await EnsureInitializedAsync(ct);
        var args = JsonSerializer.Deserialize<Dictionary<string, object>>(JsonSerializer.Serialize(payload));

        // 直接调用并获取返回的原始文本（因为我们要手动解析内部的 data 节点）
        var result = await _mcp.CallToolAsync(toolName, args, cancellationToken: ct);
        return result.Content.OfType<TextContentBlock>().FirstOrDefault()?.Text ?? "";
    }

    public async Task<List<string>> GetAvailablePoliciesAsync(CancellationToken ct = default)
    {
        try
        {
            var data = await CallToolAsync<McpPoliciesData>("get_test_policies", new(), ct);
            return data.Policies?.ToList() ?? GetDefaultPolicyNames();
        }
        catch
        {
            return GetDefaultPolicyNames();
        }
    }

    public async Task<List<string>> GetAvailableTemplatesAsync(CancellationToken ct = default)
    {
        try
        {
            var data = await CallToolAsync<McpTemplatesData>("get_report_templates", new(), ct);
            return data.Templates?.ToList() ?? GetDefaultTemplateNames();
        }
        catch
        {
            return GetDefaultTemplateNames();
        }
    }

    // 扫描
    public async Task<ScanSession> StartScanAsync(ScanConfig config, CancellationToken ct = default)
    {
        string? loginPath = config.LoginFilePath;

        string? templatePath = config.TemplateFilePath;


        if (!string.IsNullOrEmpty(loginPath) && File.Exists(loginPath))
        {
            try
            {
                loginPath = await UploadFileAsync(loginPath, "logins", ct);
            }
            catch (Exception ex)
            {
                _logService.AddLog("AppScanService", $"同步登录文件失败: {ex.Message}", "error");
                throw new InvalidOperationException($"无法同步登录文件到扫描服务器: {ex.Message}", ex);
            }
        }

        if (!string.IsNullOrEmpty(templatePath) && File.Exists(templatePath))
        {
            try
            {
                templatePath = await UploadFileAsync(templatePath, "templates", ct);
            }
            catch (Exception ex)
            {
                _logService.AddLog("AppScanService", $"同步模板文件失败: {ex.Message}", "error");
                throw new InvalidOperationException($"无法同步模板文件到扫描服务器: {ex.Message}", ex);
            }
        }

        var arguments = new Dictionary<string, object?>
        {
            ["sessionId"] = config.SessionId,
            ["startingUrl"] = config.StartingUrl,
            ["policy"] = config.TestPolicy,
            ["template"] = templatePath,
            ["credentials"] = config.Credentials,
            ["loginFile"] = loginPath,
            ["exploreOnly"] = config.ExploreOnly,
            ["testOnly"] = config.TestOnly,
            ["baseScan"] = config.ExistingScanFile,
            ["incremental"] = config.Incremental
        };

        var data = await CallToolAsync<McpStartScanData>("start_scan", arguments, ct);

        return new ScanSession
        {
            Id = data.SessionId,
            Url = data.TargetUrl,
            ScanFilePath = data.ScanFilePath,
            StartTime = DateTime.Now
        };
    }

    public async Task<ScanSession> ResumeScanAsync(string scanFilePath, string sessionId, string targetUrl = "", CancellationToken ct = default)
    {
        var config = new ScanConfig
        {
            SessionId = sessionId, // <--- 传入 ID
            StartingUrl = targetUrl,    // ★ 从 JobItem 传入
            ExistingScanFile = scanFilePath,
            SavePath = scanFilePath,
            TestOnly = false,
            ExploreOnly = false,
            AutoExportXml = true,
        };
        return await StartScanAsync(config, ct);
    }

    public async Task<ScanSession> GetScanStatusAsync111(ScanSession session, CancellationToken ct = default)
    {
        try
        {
            var json = await CallToolAsync<string>("get_scan_status", new()
            {
                ["sessionId"] = session.Id,
            }, ct);

            var data = JsonSerializer.Deserialize<McpScanStatusData>(json,
                new JsonSerializerOptions
                {
                    PropertyNameCaseInsensitive = true,
                });

            if (data == null)
            {
                return new ScanSession
                {
                    Id = session.Id,

                    ExitCode = null,

                    hasScanFile = false
                };
            }

            var progress = new ScanSession
            {
                Id = data.SessionId ?? session.Id,

                Elapsed = TimeSpan.FromSeconds(Math.Max(0, data.ElapsedSeconds)),

                ExitCode = data.ExitCode,

                hasScanFile = data.hasScanFile
            };

            return progress;
        }
        catch (Exception ex)
        {
            _logService.AddLog("AppScanService", $"[GetScanSession Error] {ex.Message}", "error");

            return new ScanSession
            {
                Id = session.Id,
                ExitCode = null,
                hasScanFile = false
            };
        }
    }


    public async Task<ScanSession> GetScanStatusAsync(ScanSession session, CancellationToken ct = default)
    {
        if (session == null || string.IsNullOrEmpty(session.Id))
        {
            return new ScanSession { Id = session?.Id ?? "Unknown", ExitCode = null, hasScanFile = false };
        }

        try
        {
            // 直接反序列化为目标类型，不再经过 string 中间层
            var data = await CallToolAsync<McpScanStatusData>("get_scan_status", new()
            {
                ["sessionId"] = session.Id,
            }, ct);

            return new ScanSession
            {
                Id = data.SessionId ?? session.Id,
                Elapsed = TimeSpan.FromSeconds(Math.Max(0, data.ElapsedSeconds)),
                ExitCode = data.ExitCode,
                hasScanFile = data.hasScanFile
            };
        }
        catch (Exception ex)
        {
            _logService.AddLog("AppScanService", $"[GetScanStatus Error] {ex.Message}", "error");
            return new ScanSession { Id = session.Id, ExitCode = null, hasScanFile = false };
        }
    }


    public async Task StopScanAsync(ScanSession session, CancellationToken ct = default)
    {
        await CallToolAsync("stop_scan", new()
        {
            ["sessionId"] = session.Id,
        }, ct);
    }



    public async Task<List<AppScanSessionInfo>> GetActiveSessionsAsync()
    {
        try
        {
            var result = await CallToolAsync("list_scan_sessions", new());
            if (result == null)
                return new List<AppScanSessionInfo>();

            // result 是 JsonObject，key "sessions" 对应 session 数组
            var sessionsNode = result["sessions"];
            if (sessionsNode is not JsonArray sessionsArray)
                return new List<AppScanSessionInfo>();

            var list = new List<AppScanSessionInfo>();
            foreach (var item in sessionsArray)
            {
                if (item == null) continue;
                var info = new AppScanSessionInfo
                {
                    Id = item["sessionId"]?.GetValue<string>() ?? "",
                    TargetUrl = item["targetUrl"]?.GetValue<string>(),
                    Status = Enum.TryParse<ScanStatus>(item["status"]?.GetValue<string>(), out var s) ? s : ScanStatus.Failed,
                    StartTime = DateTime.TryParse(item["startTime"]?.GetValue<string>(), out var dt)
                                ? dt : DateTime.Now,
                    ElapsedSeconds = item["elapsedSeconds"]?.GetValue<int>() ?? 0,
                };
                list.Add(info);
            }
            return list;
        }
        catch (Exception ex)
        {
            _logService.AddLog("AppScanService", $"获取活跃 session 失败：{ex.Message}", "warn");
            return new List<AppScanSessionInfo>();
        }
    }

    public async Task<bool> CleanupSessionAsync(string sessionId, bool deleteFiles = false, CancellationToken ct = default)
    {
        try
        {
            await CallToolAsync("cleanup_sessions", new()
            {
                ["sessionId"] = sessionId,
                ["deleteFiles"] = deleteFiles,
            }, ct);
            return true;
        }
        catch
        {
            return false;
        }
    }


    //日志

    public async Task<List<string>> GetScanLogAsync(string sessionId, int tailLines = 100, CancellationToken ct = default)
    {
        try
        {
            // 调用服务端我们之前写好的 read_scan_log 工具
            var result = await CallToolAsync("read_scan_log", new()
            {
                ["source"] = sessionId,
                ["tailLines"] = tailLines
            }, ct);

            if (result == null) return new List<string>();

            // 解析返回的 JSON 中的 lines 数组
            var linesNode = result["lines"] as JsonArray;
            return linesNode?.Select(n => n?.GetValue<string>() ?? "").ToList() ?? new List<string>();
        }
        catch (Exception ex)
        {
            _logService.AddLog("AppScan", $"读取日志失败: {ex.Message}", "warn");
            return new List<string> { "扫描日志未生成..." };
        }
    }



    // 报告导出
    public async Task<List<ScanReport>> GetRemoteReportsAsync(CancellationToken ct = default)
    {
        try
        {
            var dataNode = await CallToolAsync("get_report_list", new(), ct);
            if (dataNode == null) return new List<ScanReport>();

            var reportsNode = dataNode["reports"] as JsonArray;
            var list = new List<ScanReport>();

            foreach (var item in reportsNode)
            {
                list.Add(new ScanReport
                {
                    Name = item["friendlyName"]?.GetValue<string>() ?? "未知报告",
                    // 关键点：这里必须匹配服务端返回的 targetUrl 字段
                    TargetUrl = item["targetUrl"]?.GetValue<string>() ?? "未知任务",
                    CreatedTime = DateTime.TryParse(item["startTime"]?.GetValue<string>(), out var dt) ? dt : DateTime.Now,
                    Status = item["status"]?.GetValue<string>() ?? "已完成",
                    Format = Path.GetExtension(item["fileName"]?.GetValue<string>() ?? "").ToUpper().Replace(".", ""),
                    FilePath = item["reportPath"]?.GetValue<string>() ?? "",
                });
            }
            return list;
        }
        catch { return new List<ScanReport>(); }
    }

    public async Task<bool> DeleteReportAsync(string fileName, CancellationToken ct = default)
    {
        try
        {
            await CallToolAsync("delete_report_file", new() { ["fileName"] = fileName }, ct);
            return true;
        }
        catch (Exception ex)
        {
            _logService.AddLog("AppScanService", $"同步删除远程文件失败: {ex.Message}", "warn");
            return false;
        }
    }


    public async Task<string> ExportXmlReportAsync(string scanFilePath, string outputPath, CancellationToken ct = default)
    {
        return await ExportReportInternalAsync(scanFilePath, "Xml", "", outputPath, ct);
    }

    public async Task<string> ExportFormattedReportAsync(string scanFilePath, string outputPath, string templateName, string format = "pdf", CancellationToken ct = default)
    {
        return await ExportReportInternalAsync(scanFilePath, format, templateName, outputPath, ct);
    }

    private async Task<string> ExportReportInternalAsync(string source, string format, string templateName, string outputPath, CancellationToken ct)
    {
        var data = await CallToolAsync<McpExportReportData>("export_report", new()
        {
            ["source"] = source,
            ["format"] = format,
            ["templateName"] = string.IsNullOrEmpty(templateName) ? null : templateName,
            ["outputPath"] = string.IsNullOrEmpty(outputPath) ? null : outputPath,
        }, ct);

        return data.FilePath ?? outputPath;
    }

    // 漏洞分析
    public async Task<ScanReport> ImportXmlReportAsync(string xmlFilePath, CancellationToken ct = default)
    {
        // 使用 AnalyzeVulnerabilities 获取摘要
        var summary = await CallToolAsync<McpVulnSummaryData>("analyze_vulnerabilities", new()
        {
            ["source"] = xmlFilePath,
            ["topCount"] = 50,
        }, ct);

        // 使用 GetVulnerabilityDetails 获取详情
        var details = await CallToolAsync<McpVulnDetailsData>("get_vulnerability_details", new()
        {
            ["source"] = xmlFilePath,
            ["limit"] = 100,
        }, ct);

        var report = new ScanReport
        {
            XmlFilePath = xmlFilePath,
            JobName = Path.GetFileNameWithoutExtension(xmlFilePath),
            TargetUrl = summary.Source ?? "",
        };

        if (summary.SeverityCounts != null)
        {
            // 可用于 UI 展示统计
        }

        if (details.Issues != null)
        {
            report.ScanIssues = details.Issues.Select(MapServerIssueToModel).ToList();
        }

        return report;
    }


    /// 传入 XML 文本内容进行解析（用于本地 XML 文件导入）。
    public async Task<ScanReport> ImportXmlReportFromContentAsync(string xmlContent, string sourceName, CancellationToken ct = default)
    {
        // 调用服务端 analyze_vulnerabilities，传 xmlContent 参数
        var summary = await CallToolAsync<McpVulnSummaryData>("analyze_vulnerabilities", new()
        {
            ["source"] = Path.GetFileName(sourceName),
            ["xmlContent"] = xmlContent,
            ["topCount"] = 50,
        }, ct);

        // 同时获取详情
        var details = await CallToolAsync<McpVulnDetailsData>("get_vulnerability_details", new()
        {
            ["source"] = Path.GetFileName(sourceName),
            ["xmlContent"] = xmlContent,
            ["limit"] = 100,
        }, ct);

        return BuildReportFromMcpData(summary, details, sourceName);
    }

    /// 使用服务端已存在的 XML 文件路径解析报告。
    public async Task<ScanReport> ImportXmlReportFromServerPathAsync(string serverXmlPath, CancellationToken ct = default)
    {
        var summary = await CallToolAsync<McpVulnSummaryData>("analyze_vulnerabilities", new()
        {
            ["source"] = serverXmlPath,
            ["topCount"] = 50,
        }, ct);

        var details = await CallToolAsync<McpVulnDetailsData>("get_vulnerability_details", new()
        {
            ["source"] = serverXmlPath,
            ["limit"] = 100,
        }, ct);

        return BuildReportFromMcpData(summary, details, serverXmlPath);
    }

    /// 将 MCP 返回的摘要 + 详情数据组装为 AppScanReport。
    private static ScanReport BuildReportFromMcpData(McpVulnSummaryData summary, McpVulnDetailsData details, string sourcePath)
    {
        var report = new ScanReport
        {
            XmlFilePath = sourcePath,
            JobName = Path.GetFileNameWithoutExtension(sourcePath),
            TargetUrl = summary.Source ?? "",
        };

        if (details.Issues != null)
        {
            report.ScanIssues = details.Issues.Select(MapServerIssueToModel).ToList();
        }

        return report;
    }

    /// 将本地文件上传到 MCP 服务端，返回服务端绝对路径。
    public async Task<string> UploadFileAsync111(string localFilePath, string subDir = "uploads", CancellationToken ct = default)
    {
        if (!File.Exists(localFilePath))
            throw new FileNotFoundException($"本地文件不存在: {localFilePath}");

        var fileBytes = await File.ReadAllBytesAsync(localFilePath, ct);
        var base64 = Convert.ToBase64String(fileBytes);
        var fileName = Path.GetFileName(localFilePath);

        var result = await CallToolAsync<UploadFileResponse>("upload_file", new()
        {
            ["fileName"] = fileName,
            ["base64Content"] = base64,
            ["subDir"] = subDir,
        }, ct);

        return result.ServerPath;
    }


    public async Task<string> UploadFileAsync(string localFilePath, string subDir = "uploads", CancellationToken ct = default)
    {
        if (!File.Exists(localFilePath))
            throw new FileNotFoundException($"本地文件不存在: {localFilePath}");

        const int ChunkSize = 5 * 1024 * 1024; // 5MB 每块
        var fileInfo = new FileInfo(localFilePath);
        string uploadId = Guid.NewGuid().ToString();
        string fileName = Path.GetFileName(localFilePath);

        using var fs = new FileStream(localFilePath, FileMode.Open, FileAccess.Read);
        byte[] buffer = new byte[ChunkSize];
        int bytesRead;
        int chunkIndex = 0;
        long totalRead = 0;

        while ((bytesRead = await fs.ReadAsync(buffer, 0, buffer.Length, ct)) > 0)
        {
            totalRead += bytesRead;
            bool isFinal = (totalRead >= fileInfo.Length);

            // 如果是最后一块，只取实际读取的内容
            byte[] actualChunk = new byte[bytesRead];
            Buffer.BlockCopy(buffer, 0, actualChunk, 0, bytesRead);

            var args = new Dictionary<string, object?>
            {
                ["uploadId"] = uploadId,
                ["fileName"] = fileName,
                ["chunkBase64"] = Convert.ToBase64String(actualChunk),
                ["chunkIndex"] = chunkIndex,
                ["isFinal"] = isFinal
            };

            var result = await CallToolAsync("upload_file_chunk", args, ct);

            if (isFinal)
            {
                return result?["serverPath"]?.GetValue<string>() ?? "";
            }

            chunkIndex++;
        }
        throw new Exception("上传失败");
    }



    public async Task<ScanTask> ImportScanFileAsync(string scanFilePath, CancellationToken ct = default)
    {
        // 先导出 XML，再解析
        string xmlPath = Path.ChangeExtension(scanFilePath, ".xml");
        await ExportXmlReportAsync(scanFilePath, xmlPath, ct);

        var summary = await CallToolAsync<McpVulnSummaryData>("analyze_vulnerabilities", new()
        {
            ["source"] = xmlPath,
        }, ct);

        return new ScanTask
        {
            //Id = Guid.NewGuid().ToString().Substring(0, 12), // 给导入的任务分配一个ID
            ScanFilePath = scanFilePath,                    // 这里的 scanFilePath 是服务端路径
            Name = Path.GetFileNameWithoutExtension(scanFilePath),
            Url = summary.Source ?? "",
            Status = ScanStatus.Completed,
            CriticalCount = summary.SeverityCounts?.Critical ?? 0,
            HighCount = summary.SeverityCounts?.High ?? 0,
            MediumCount = summary.SeverityCounts?.Medium ?? 0,
            LowCount = summary.SeverityCounts?.Low ?? 0,
            InfoCount = summary.SeverityCounts?.Info ?? 0,
            StartTime = DateTime.Now,  // 设置为当前导入时间
            EndTime = DateTime.Now
        };
    }

    // 内部映射
    private static ScanIssue MapServerIssueToModel(McpVulnIssueItem item)
    {
        return new ScanIssue
        {
            Name = item.TypeName ?? "",
            IssueType = item.TypeName ?? "",           // ← fallback
            ThreatClass = item.ThreatClass ?? "",      // ← 新增
            Severity = ParseSeverity(item.Severity),
            Url = item.Url ?? "",
            Method = item.Method ?? "",
            CweId = item.Cwe ?? "",
            Request = item.Request ?? "",
            Response = item.Response ?? "",
            Remediation = item.Remediation ?? "",
        };
    }

    private static ScanSeverity ParseSeverity(string? severity)
    {
        if (string.IsNullOrEmpty(severity)) return ScanSeverity.Info;
        return severity.ToLowerInvariant() switch
        {
            "critical" => ScanSeverity.Critical,
            "high" => ScanSeverity.High,
            "medium" => ScanSeverity.Medium,
            "low" => ScanSeverity.Low,
            "informational" or "info" => ScanSeverity.Info,
            _ => ScanSeverity.Info
        };
    }

    private static string ReadAppScanVersion(string exePath)
    {
        try
        {
            return FileVersionInfo.GetVersionInfo(exePath).ProductVersion ?? "";
        }
        catch { return ""; }
    }

    private static List<string> GetDefaultPolicyNames() => new()
    {
        "Default", "Application-Only", "Infrastructure-Only",
        "Invasive", "OWASP Top 10 - 2021", "PCI DSS"
    };

    private static List<string> GetDefaultTemplateNames() => new()
    {
        "Default", "Security Issues", "Executive Summary",
        "Detailed", "Developer", "OWASP Top 10"
    };

    // 资源释放
    public async ValueTask DisposeAsync111()
    {
        if (_mcp is IAsyncDisposable asyncDisposable)
            await asyncDisposable.DisposeAsync();
        else if (_mcp is IDisposable disposable)
            disposable.Dispose();

        _initLock.Dispose();
        _mcp = null;
        _initialized = false;
    }


}

// MCP 异常
public class McpCallException : Exception
{
    public string ToolName { get; }
    public string? ErrorCode { get; }

    public McpCallException(string toolName, string message, string? code = null)
        : base($"[{toolName}] {message}")
    {
        ToolName = toolName;
        ErrorCode = code;
    }
}
