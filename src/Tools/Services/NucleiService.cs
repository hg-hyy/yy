using Core.Interfaces;
using Core.Models;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Tools.Services;


/// <summary>
/// Nuclei 服务实现
/// </summary>
public class NucleiService : INucleiService
{
    // ── 状态字段 
    private readonly object _processLock = new();
    private Process _currentProcess;
    private CancellationTokenSource _internalCts;
    private readonly string _nucleiPath;

    public event EventHandler<NucleiProgressEventArgs> ScanProgressChanged;
    public event EventHandler<NucleiVulnerability> VulnerabilityFound;
    public event EventHandler<NucleiOutputEventArgs> OutputReceived;

    public NucleiService()
    {
        _nucleiPath = FindNucleiPath();
    }

    #region Public Methods

    public async Task<bool> CheckAvailabilityAsync()
    {
        try
        {
            var result = await RunCommandAsync("-version", TimeSpan.FromSeconds(10));
            return result.ExitCode == 0;
        }
        catch
        {
            return false;
        }
    }

    public async Task<string> GetVersionAsync()
    {
        try
        {
            var result = await RunCommandAsync("-version", TimeSpan.FromSeconds(10));
            if (result.ExitCode == 0)
            {
                var match = Regex.Match(result.Output + result.Error, @"v?(\d+\.\d+\.\d+)");
                if (match.Success)
                    return match.Value;

                var lines = result.Output.Split('\n');
                foreach (var line in lines)
                {
                    var trimmed = line.Trim();
                    if (!string.IsNullOrEmpty(trimmed))
                        return trimmed;
                }
            }
            return "未知版本";
        }
        catch (Exception ex)
        {
            return $"检测失败: {ex.Message}";
        }
    }

    public async Task<bool> UpdateTemplatesAsync()
    {
        try
        {
            RaiseOutput("[*] 正在更新 Nuclei 模板...", false);
            RaiseProgress(0, "正在更新模板...");

            var result = await RunCommandWithOutputAsync("-update-templates", TimeSpan.FromMinutes(10));

            if (result.ExitCode == 0)
            {
                RaiseOutput("[+] 模板更新完成", false);
                RaiseProgress(100, "模板更新完成");

                var addedMatch = Regex.Match(result.Output, @"Added\s+(\d+)\s+templates");
                var removedMatch = Regex.Match(result.Output, @"Removed\s+(\d+)\s+templates");
                var totalMatch = Regex.Match(result.Output, @"Total\s+(\d+)\s+templates");

                var summary = new StringBuilder("[*] 更新摘要: ");
                if (addedMatch.Success) summary.Append($"新增 {addedMatch.Groups[1].Value} | ");
                if (removedMatch.Success) summary.Append($"移除 {removedMatch.Groups[1].Value} | ");
                if (totalMatch.Success) summary.Append($"总计 {totalMatch.Groups[1].Value}");

                RaiseOutput(summary.ToString(), false);
                return true;
            }
            else
            {
                RaiseOutput($"[-] 模板更新失败: {result.Error}", true);
                RaiseProgress(0, "模板更新失败");
                return false;
            }
        }
        catch (Exception ex)
        {
            RaiseOutput($"[-] 模板更新异常: {ex.Message}", true);
            RaiseProgress(0, $"更新异常: {ex.Message}");
            return false;
        }
    }

    public async Task<List<string>> GetTemplateListAsync(string filter = null)
    {
        var templates = new List<string>();

        try
        {
            RaiseOutput("[*] 正在获取模板列表...", false);

            var args = new StringBuilder("-tl");

            if (!string.IsNullOrWhiteSpace(filter))
            {
                if (IsSeverityFilter(filter))
                    args.Append($" -severity {filter.ToLower()}");
                else if (IsProtocolFilter(filter))
                    args.Append($" -type {filter.ToLower()}");
                else
                    args.Append($" -tags {filter.ToLower()}");
            }

            var result = await RunCommandAsync(args.ToString(), TimeSpan.FromMinutes(2));

            if (result.ExitCode == 0 && !string.IsNullOrEmpty(result.Output))
            {
                var lines = result.Output.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
                foreach (var line in lines)
                {
                    if (IsTemplateLine(line))           // FIX #opt: 统一过滤逻辑
                        templates.Add(line.Trim());
                }
                RaiseOutput($"[+] 获取到 {templates.Count} 个模板", false);
            }
            else
            {
                RaiseOutput($"[-] 获取模板列表失败: {result.Error}", true);
            }
        }
        catch (Exception ex)
        {
            RaiseOutput($"[-] 获取模板列表异常: {ex.Message}", true);
        }

        return templates;
    }

    public async Task<Dictionary<string, int>> GetTemplateStatsAsync()
    {
        var stats = new Dictionary<string, int>();

        try
        {
            RaiseOutput("[*] 正在统计模板信息...", false);

            var severities = new[] { "critical", "high", "medium", "low", "info" };
            var protocols = new[] { "http", "dns", "tcp", "ssl", "file", "headless", "network", "code" };

            // FIX #medium-1: 并行执行所有子命令，从最坏情况 7 分钟降至单次最长超时
            var severityTasks = severities.Select(s =>
                RunCommandAsync($"-tl -severity {s}", TimeSpan.FromSeconds(30))
                    .ContinueWith(t => (key: s, result: t.Result))
            ).ToArray();

            var protocolTasks = protocols.Select(p =>
                RunCommandAsync($"-tl -type {p}", TimeSpan.FromSeconds(30))
                    .ContinueWith(t => (key: $"type:{p}", result: t.Result))
            ).ToArray();

            var totalTask = RunCommandAsync("-tl", TimeSpan.FromSeconds(30));

            await Task.WhenAll(severityTasks.Cast<Task>()
                .Concat(protocolTasks.Cast<Task>())
                .Append(totalTask));

            foreach (var t in severityTasks)
            {
                var (key, result) = await t;
                if (result.ExitCode == 0)
                    stats[key] = CountTemplateLines(result.Output);
            }

            foreach (var t in protocolTasks)
            {
                var (key, result) = await t;
                if (result.ExitCode == 0)
                {
                    var count = CountTemplateLines(result.Output);
                    if (count > 0) stats[key] = count;
                }
            }

            var totalResult = await totalTask;
            if (totalResult.ExitCode == 0)
                stats["total"] = CountTemplateLines(totalResult.Output);

            var summary = new StringBuilder("[+] 模板统计: ");
            summary.Append($"总计 {stats.GetValueOrDefault("total", 0)} | ");
            summary.Append($"Critical {stats.GetValueOrDefault("critical", 0)} | ");
            summary.Append($"High {stats.GetValueOrDefault("high", 0)} | ");
            summary.Append($"Medium {stats.GetValueOrDefault("medium", 0)} | ");
            summary.Append($"Low {stats.GetValueOrDefault("low", 0)} | ");
            summary.Append($"Info {stats.GetValueOrDefault("info", 0)}");
            RaiseOutput(summary.ToString(), false);
        }
        catch (Exception ex)
        {
            RaiseOutput($"[-] 统计模板异常: {ex.Message}", true);
        }

        return stats;
    }

    public async Task<NucleiScanJob> ExecuteScanAsync(NucleiScanConfig config, CancellationToken cancellationToken)
    {
        var job = new NucleiScanJob
        {
            Name = $"扫描_{DateTime.Now:HHmmss}",
            Target = config.Targets?.Split('\n').FirstOrDefault()?.Trim() ?? config.TargetFile ?? "未知",
            StartTime = DateTime.Now,
            Status = "运行中"
        };

        _internalCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);

        // FIX #1: 在调用 BuildCommandLine 之前先确定输出文件路径
        var outputFilePath = config.JsonOutput
            ? Path.Combine(Path.GetTempPath(), $"nuclei_output_{job.Id}.jsonl")
            : null;

        try
        {
            // FIX #1: 将路径作为参数传入，不再依赖字段状态
            var commandLine = BuildCommandLine(config, outputFilePath);
            job.CommandLine = $"nuclei {commandLine}";

            RaiseOutput($"[*] 执行命令: nuclei {commandLine}", false);
            if (outputFilePath != null)
                RaiseOutput($"[*] 输出文件: {outputFilePath}", false);
            RaiseProgress(0, "正在启动扫描...");

            var startInfo = new ProcessStartInfo
            {
                FileName = _nucleiPath,
                Arguments = commandLine,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8
            };

            // ── 关键修复 A ──────────────────────────────────────────
            // ConfigureAwait(false) 让后续代码全部在线程池线程上执行，
            // 不再占用 UI SynchronizationContext，UI 立即恢复响应。
            // Process.Start() 本身是同步的，放到线程池后不阻塞 UI。
            await Task.Run(() =>
            {
                lock (_processLock)
                {
                    _currentProcess = new Process { StartInfo = startInfo };
                    _currentProcess.Start();
                }
            }).ConfigureAwait(false);

            // ── 关键修复 B ──────────────────────────────────────────
            // 先拿 StandardOutput/StandardError 的引用（Start 后立即可用），
            // 再启动读取任务——两者都在线程池线程，不回 UI 线程。
            var outputTask = ReadOutputAsync(_currentProcess.StandardOutput, false, _internalCts.Token);
            var errorTask = ReadOutputAsync(_currentProcess.StandardError, true, _internalCts.Token);

            // WaitForExitAsync 在线程池等待，不阻塞 UI
            try
            {
                await _currentProcess.WaitForExitAsync(_internalCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                KillProcess();
                job.Status = "已取消";
                RaiseOutput("[!] 扫描已取消", false);
            }

            // 确保两个流都读完，避免丢失最后几行
            await Task.WhenAll(outputTask, errorTask).ConfigureAwait(false);

            if (job.Status != "已取消")
            {
                job.Status = _currentProcess.ExitCode == 0 ? "完成" : "异常退出";
            }

            job.EndTime = DateTime.Now;

            // FIX #4: 只在 JsonOutput 且文件存在时才解析
            if (outputFilePath != null && File.Exists(outputFilePath))
            {
                var vulns = await ParseJsonOutputAsync(outputFilePath);
                job.Vulnerabilities = vulns;
                job.TotalFindings = vulns.Count;
                job.CriticalCount = vulns.Count(v => v.Severity?.ToLower() == "critical");
                job.HighCount = vulns.Count(v => v.Severity?.ToLower() == "high");
                job.MediumCount = vulns.Count(v => v.Severity?.ToLower() == "medium");
                job.LowCount = vulns.Count(v => v.Severity?.ToLower() == "low");
                job.InfoCount = vulns.Count(v => v.Severity?.ToLower() == "info");
            }

            RaiseOutput($"[*] 扫描完成，耗时: {job.Duration}，发现: {job.TotalFindings}", false);
            RaiseProgress(100, $"扫描完成 - {job.Summary}");
        }
        catch (OperationCanceledException)
        {
            job.Status = "已取消";
            job.EndTime = DateTime.Now;
            RaiseOutput("[!] 扫描已取消", false);
        }
        catch (Exception ex)
        {
            job.Status = $"错误: {ex.Message}";
            job.EndTime = DateTime.Now;
            RaiseOutput($"[-] 扫描异常: {ex.Message}", true);
            RaiseProgress(0, $"扫描失败: {ex.Message}");
        }
        finally
        {
            CleanupProcess();

            // FIX #medium-3: 扫描结束后清理临时文件
            if (outputFilePath != null && File.Exists(outputFilePath))
            {
                try { File.Delete(outputFilePath); } catch { /* 删除失败不影响主流程 */ }
            }
        }

        return job;
    }

    /// <summary>
    /// FIX #1: outputFile 参数化，预览时传 null 不附加 -o
    /// </summary>
    public string BuildCommandLine(NucleiScanConfig config, string outputFile = null)
    {
        var args = new List<string>();

        // 目标
        if (!string.IsNullOrWhiteSpace(config.Targets))
        {
            var targets = config.Targets
                .Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)
                .Select(t => t.Trim())
                .Where(t => !string.IsNullOrEmpty(t));

            foreach (var target in targets)
                args.Add($"-u \"{target}\"");
        }

        if (!string.IsNullOrWhiteSpace(config.TargetFile))
            args.Add($"-l \"{config.TargetFile}\"");

        // 模板
        if (!string.IsNullOrWhiteSpace(config.TemplatesPath))
            args.Add($"-t \"{config.TemplatesPath}\"");

        if (!string.IsNullOrWhiteSpace(config.TemplateId))
        {
            var ids = config.TemplateId.Split(',')
                .Select(id => id.Trim())
                .Where(id => !string.IsNullOrEmpty(id));
            foreach (var id in ids)
                args.Add($"-id {id}");
        }

        // 过滤
        if (!string.IsNullOrWhiteSpace(config.SelectedSeverity) && config.SelectedSeverity != "全部")
            args.Add($"-severity {config.SelectedSeverity.ToLower()}");

        if (!string.IsNullOrWhiteSpace(config.SelectedProtocol) && config.SelectedProtocol != "全部")
            args.Add($"-type {config.SelectedProtocol.ToLower()}");

        if (!string.IsNullOrWhiteSpace(config.Tags))
            args.Add($"-tags {config.Tags.Trim()}");

        if (!string.IsNullOrWhiteSpace(config.ExcludeTags))
            args.Add($"-etags {config.ExcludeTags.Trim()}");

        if (!string.IsNullOrWhiteSpace(config.Author))
            args.Add($"-author {config.Author.Trim()}");

        // 性能
        if (config.RateLimit > 0 && config.RateLimit != 150)
            args.Add($"-rl {config.RateLimit}");

        if (config.BulkSize > 0 && config.BulkSize != 25)
            args.Add($"-bs {config.BulkSize}");

        if (config.Concurrency > 0 && config.Concurrency != 25)
            args.Add($"-c {config.Concurrency}");

        if (config.Timeout > 0 && config.Timeout != 10)
            args.Add($"-timeout {config.Timeout}");

        if (config.Retries > 1)
            args.Add($"-retries {config.Retries}");

        // 选项
        if (config.FollowRedirects) args.Add("-fr");
        if (config.Headless) args.Add("-headless");
        if (config.NewTemplates) args.Add("-nt");
        if (config.AutomaticScan) args.Add("-as");
        if (config.SystemDnsResolver) args.Add("-sr");
        if (config.Verbose) args.Add("-v");
        if (config.Silent) args.Add("-silent");
        if (config.NoColor) args.Add("-nc");

        // 网络
        if (!string.IsNullOrWhiteSpace(config.Proxy))
            args.Add($"-proxy \"{config.Proxy.Trim()}\"");

        if (!string.IsNullOrWhiteSpace(config.Headers))
        {
            var headers = config.Headers.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
            foreach (var header in headers)
            {
                var trimmed = header.Trim();
                if (!string.IsNullOrEmpty(trimmed))
                    args.Add($"-H \"{trimmed}\"");
            }
        }

        if (!string.IsNullOrWhiteSpace(config.InteractshUrl))
            args.Add($"-iserver \"{config.InteractshUrl.Trim()}\"");

        // FIX #1: JSON 输出路径由参数控制，不再依赖字段
        if (config.JsonOutput)
        {
            args.Add("-jsonl");
            if (!string.IsNullOrEmpty(outputFile))
                args.Add($"-o \"{outputFile}\"");
        }

        // 自定义参数
        if (!string.IsNullOrWhiteSpace(config.CustomFlags))
            args.Add(config.CustomFlags.Trim());

        return string.Join(" ", args);
    }

    public void CancelScan()
    {
        _internalCts?.Cancel();
        KillProcess();
    }

    public async Task<List<NucleiVulnerability>> ParseJsonOutputAsync(string filePath)
    {
        var vulnerabilities = new List<NucleiVulnerability>();

        if (!File.Exists(filePath))
            return vulnerabilities;

        try
        {
            var lines = await File.ReadAllLinesAsync(filePath, Encoding.UTF8);

            foreach (var line in lines)
            {
                if (string.IsNullOrWhiteSpace(line)) continue;

                try
                {
                    var vuln = ParseJsonLine(line);
                    if (vuln != null)
                        vulnerabilities.Add(vuln);
                }
                catch
                {
                    // 跳过无法解析的行
                }
            }
        }
        catch (Exception ex)
        {
            RaiseOutput($"[-] 解析输出文件失败: {ex.Message}", true);
        }

        return vulnerabilities;
    }

    // FIX #opt: 实现 Dispose，释放托管资源
    public void Dispose()
    {
        CancelScan();
        lock (_processLock)
        {
            _currentProcess?.Dispose();
            _currentProcess = null;
        }
        _internalCts?.Dispose();
        _internalCts = null;
    }

    #endregion

    #region Private Methods

    private NucleiVulnerability ParseJsonLine(string jsonLine)
    {
        using var doc = JsonDocument.Parse(jsonLine);
        var root = doc.RootElement;

        var vuln = new NucleiVulnerability { Timestamp = DateTime.Now };

        if (root.TryGetProperty("template-id", out var templateId))
            vuln.TemplateId = templateId.GetString();
        else if (root.TryGetProperty("templateID", out var templateId2))
            vuln.TemplateId = templateId2.GetString();

        if (root.TryGetProperty("info", out var info))
        {
            if (info.TryGetProperty("name", out var name))
                vuln.TemplateName = name.GetString();

            if (info.TryGetProperty("severity", out var severity))
                vuln.Severity = severity.GetString();

            if (info.TryGetProperty("description", out var desc))
                vuln.Description = desc.GetString();

            if (info.TryGetProperty("author", out var author))
            {
                vuln.Author = author.ValueKind == JsonValueKind.Array
                    ? string.Join(", ", author.EnumerateArray().Select(a => a.GetString()))
                    : author.GetString();
            }

            if (info.TryGetProperty("reference", out var reference))
            {
                vuln.Reference = reference.ValueKind == JsonValueKind.Array
                    ? string.Join("\n", reference.EnumerateArray().Select(r => r.GetString()))
                    : reference.GetString();
            }

            if (info.TryGetProperty("tags", out var tags))
            {
                vuln.Tags = new System.Collections.ObjectModel.ObservableCollection<string>();
                if (tags.ValueKind == JsonValueKind.Array)
                {
                    foreach (var tag in tags.EnumerateArray())
                        vuln.Tags.Add(tag.GetString());
                }
                else if (tags.ValueKind == JsonValueKind.String)
                {
                    foreach (var tag in tags.GetString().Split(','))
                        vuln.Tags.Add(tag.Trim());
                }
            }

            if (info.TryGetProperty("classification", out var classification))
            {
                if (classification.TryGetProperty("cve-id", out var cveId))
                    vuln.CveId = cveId.ValueKind == JsonValueKind.Array
                        ? string.Join(", ", cveId.EnumerateArray().Select(c => c.GetString()))
                        : cveId.GetString();

                if (classification.TryGetProperty("cwe-id", out var cweId))
                    vuln.CweId = cweId.ValueKind == JsonValueKind.Array
                        ? string.Join(", ", cweId.EnumerateArray().Select(c => c.GetString()))
                        : cweId.GetString();

                if (classification.TryGetProperty("cvss-score", out var cvssScore)
                    && cvssScore.ValueKind == JsonValueKind.Number)
                    vuln.CvssScore = cvssScore.GetDouble();

                if (classification.TryGetProperty("cvss-metrics", out var cvssMetrics))
                    vuln.CvssMetrics = cvssMetrics.GetString();
            }
        }

        if (root.TryGetProperty("type", out var type))
            vuln.Type = type.GetString();

        if (root.TryGetProperty("host", out var host))
            vuln.Host = host.GetString();

        if (root.TryGetProperty("matched-at", out var matchedAt))
            vuln.MatchedUrl = matchedAt.GetString();

        if (root.TryGetProperty("ip", out var ip))
            vuln.Ip = ip.GetString();

        // FIX #opt: port 字段兼容字符串和数字两种格式
        if (root.TryGetProperty("port", out var port))
        {
            if (port.ValueKind == JsonValueKind.Number)
                vuln.Port = port.GetInt32();
            else if (port.ValueKind == JsonValueKind.String
                     && int.TryParse(port.GetString(), out var portNum))
                vuln.Port = portNum;
        }

        if (root.TryGetProperty("scheme", out var scheme))
            vuln.Scheme = scheme.GetString();

        if (root.TryGetProperty("matcher-name", out var matcherName))
            vuln.MatcherName = matcherName.GetString();

        if (root.TryGetProperty("curl-command", out var curl))
            vuln.CurlCommand = curl.GetString();

        if (root.TryGetProperty("extracted-results", out var extracted))
        {
            vuln.ExtractedResults = extracted.ValueKind == JsonValueKind.Array
                ? string.Join("\n", extracted.EnumerateArray().Select(e => e.GetString()))
                : extracted.GetString();
        }

        if (root.TryGetProperty("timestamp", out var timestamp)
            && DateTime.TryParse(timestamp.GetString(), out var ts))
            vuln.Timestamp = ts;

        return vuln;
    }

    private async Task ReadOutputAsync(StreamReader reader, bool isError, CancellationToken ct)
    {
        try
        {
            string? line;
            while ((line = await reader.ReadLineAsync()) != null)
            {
                if (ct.IsCancellationRequested) break;

                line = await reader.ReadLineAsync();
                if (line == null) break;

                RaiseOutput(line, isError);

                if (!isError && line.TrimStart().StartsWith("{"))
                {
                    try
                    {
                        var vuln = ParseJsonLine(line);
                        if (vuln != null)
                            VulnerabilityFound?.Invoke(this, vuln);
                    }
                    catch { /* 非漏洞 JSON，忽略 */ }
                }

                ParseProgressFromLine(line);
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) when (ex is not ObjectDisposedException)
        {
            RaiseOutput($"[!] 读取输出异常: {ex.Message}", true);
        }
    }

    private void ParseProgressFromLine(string line)
    {
        var percentMatch = Regex.Match(line, @"\((\d+)%\)");
        if (!percentMatch.Success || !int.TryParse(percentMatch.Groups[1].Value, out var percent))
            return;

        var progressArgs = new NucleiProgressEventArgs { Progress = percent };

        var rpsMatch = Regex.Match(line, @"RPS:\s*(\d+)");
        if (rpsMatch.Success)
            progressArgs.RequestsPerSecond = int.Parse(rpsMatch.Groups[1].Value);

        var requestsMatch = Regex.Match(line, @"Requests:\s*(\d+)/(\d+)");
        if (requestsMatch.Success)
        {
            progressArgs.TemplatesExecuted = int.Parse(requestsMatch.Groups[1].Value);
            progressArgs.TotalTemplates = int.Parse(requestsMatch.Groups[2].Value);
        }

        progressArgs.StatusText =
            $"进度 {percent}% | RPS: {progressArgs.RequestsPerSecond} | 请求: {progressArgs.TemplatesExecuted}/{progressArgs.TotalTemplates}";

        ScanProgressChanged?.Invoke(this, progressArgs);
    }

    // FIX #5: 用 WaitForExitAsync + CancellationTokenSource 替换同步 WaitForExit，避免流句柄泄漏
    private async Task<CommandResult> RunCommandAsync(string arguments, TimeSpan timeout)
    {
        var result = new CommandResult();

        try
        {
            var startInfo = new ProcessStartInfo
            {
                FileName = _nucleiPath,
                Arguments = arguments,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8
            };

            using var process = new Process { StartInfo = startInfo };
            process.Start();

            var outputTask = process.StandardOutput.ReadToEndAsync();
            var errorTask = process.StandardError.ReadToEndAsync();

            using var cts = new CancellationTokenSource(timeout);
            try
            {
                await process.WaitForExitAsync(cts.Token);
            }
            catch (OperationCanceledException)
            {
                try { process.Kill(true); } catch { }
                // 仍然 await 流，让它们正常关闭
                await Task.WhenAll(outputTask, errorTask);
                result.ExitCode = -1;
                result.Error = "命令执行超时";
                result.Output = await outputTask;
                return result;
            }

            result.Output = await outputTask;
            result.Error = await errorTask;
            result.ExitCode = process.ExitCode;
        }
        catch (Exception ex)
        {
            result.ExitCode = -1;
            result.Error = ex.Message;
        }

        return result;
    }

    private async Task<CommandResult> RunCommandWithOutputAsync(string arguments, TimeSpan timeout)
    {
        var result = new CommandResult();
        var outputBuilder = new StringBuilder();
        var errorBuilder = new StringBuilder();

        try
        {
            var startInfo = new ProcessStartInfo
            {
                FileName = _nucleiPath,
                Arguments = arguments,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8
            };

            using var process = new Process { StartInfo = startInfo };
            process.OutputDataReceived += (_, e) =>
            {
                if (e.Data != null) { outputBuilder.AppendLine(e.Data); RaiseOutput(e.Data, false); }
            };
            process.ErrorDataReceived += (_, e) =>
            {
                if (e.Data != null) { errorBuilder.AppendLine(e.Data); RaiseOutput(e.Data, true); }
            };

            process.Start();
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();

            using var cts = new CancellationTokenSource(timeout);
            try
            {
                await process.WaitForExitAsync(cts.Token);
            }
            catch (OperationCanceledException)
            {
                try { process.Kill(true); } catch { }
                result.ExitCode = -1;
                result.Error = "命令执行超时";
                result.Output = outputBuilder.ToString();
                return result;
            }

            result.Output = outputBuilder.ToString();
            result.Error = errorBuilder.ToString();
            result.ExitCode = process.ExitCode;
        }
        catch (Exception ex)
        {
            result.ExitCode = -1;
            result.Error = ex.Message;
        }

        return result;
    }

    // FIX #opt: 用 which/where 定位可执行文件，去除重复的 PATH 遍历
    private string FindNucleiPath()
    {
        // 1. 环境变量优先
        var envPath = Environment.GetEnvironmentVariable("NUCLEI_PATH");
        if (!string.IsNullOrEmpty(envPath) && File.Exists(envPath))
            return envPath;

        // 2. 使用系统 which/where 定位
        try
        {
            var isWindows = RuntimeInformation.IsOSPlatform(OSPlatform.Windows);
            var locator = isWindows ? "where" : "which";
            var exeName = isWindows ? "nuclei.exe" : "nuclei";

            using var p = Process.Start(new ProcessStartInfo(locator, exeName)
            {
                RedirectStandardOutput = true,
                UseShellExecute = false,
                CreateNoWindow = true
            });
            var located = p?.StandardOutput.ReadLine()?.Trim();
            if (File.Exists(located))
                return located;
        }
        catch { /* which/where 不可用时回退 */ }

        // 3. 检查常见硬编码路径
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var candidates = RuntimeInformation.IsOSPlatform(OSPlatform.Windows)
            ? new[]
            {
                Path.Combine(home, "go", "bin", "nuclei.exe"),
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "nuclei", "nuclei.exe"),
                @"C:\Tools\nuclei.exe",
                @"C:\nuclei\nuclei.exe"
            }
            : new[]
            {
                "/usr/local/bin/nuclei",
                "/usr/bin/nuclei",
                Path.Combine(home, "go", "bin", "nuclei"),
                "/opt/nuclei/nuclei"
            };

        foreach (var path in candidates)
            if (File.Exists(path)) return path;

        // 4. 最终回退：依赖 PATH
        return "nuclei";
    }

    // FIX #3: 加锁保护，防止与 CleanupProcess 并发导致 double-dispose
    private void KillProcess()
    {
        lock (_processLock)
        {
            try
            {
                if (_currentProcess is { HasExited: false })
                    _currentProcess.Kill(true);
            }
            catch { }
        }
    }

    private void CleanupProcess()
    {
        lock (_processLock)
        {
            try { _currentProcess?.Dispose(); } catch { }
            _currentProcess = null;
        }
        try { _internalCts?.Dispose(); } catch { }
        _internalCts = null;
    }

    // FIX #opt: 统一过滤规则，GetTemplateListAsync 和 CountTemplateLines 共用
    private static bool IsTemplateLine(string line)
    {
        if (string.IsNullOrWhiteSpace(line)) return false;
        var t = line.Trim();
        if (t.StartsWith('[')) return false; // [INF] [WRN] 等日志
        if (t.StartsWith('/') || t.StartsWith('\\')) return false;
        if (t.Contains("nuclei-templates")) return false;
        return true;
    }

    private int CountTemplateLines(string output)
    {
        if (string.IsNullOrEmpty(output)) return 0;
        return output
            .Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)
            .Count(IsTemplateLine);
    }

    private bool IsSeverityFilter(string filter)
    {
        var severities = new[] { "critical", "high", "medium", "low", "info", "unknown" };
        return severities.Contains(filter.ToLower());
    }

    private bool IsProtocolFilter(string filter)
    {
        var protocols = new[] { "http", "dns", "tcp", "ssl", "file", "headless", "network", "websocket", "whois", "code", "javascript" };
        return protocols.Contains(filter.ToLower());
    }

    private void RaiseOutput(string line, bool isError)
    {
        OutputReceived?.Invoke(this, new NucleiOutputEventArgs
        {
            Line = line,
            IsError = isError,
            IsJson = line?.TrimStart().StartsWith("{") ?? false
        });
    }

    private void RaiseProgress(int progress, string statusText)
    {
        ScanProgressChanged?.Invoke(this, new NucleiProgressEventArgs
        {
            Progress = progress,
            StatusText = statusText
        });
    }

    #endregion

    #region Inner Types

    private class CommandResult
    {
        public int ExitCode { get; set; }
        public string Output { get; set; } = "";
        public string Error { get; set; } = "";
    }

    #endregion
}