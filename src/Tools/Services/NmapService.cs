using System.Diagnostics;
using System.IO;
using System.Text;
using System.Xml.Linq;
using Core.Interfaces;
using Core.Models;

namespace Tools.Services;

/// <summary>
/// Nmap 服务实现 - 通过进程调用 nmap 并解析 XML 输出
/// </summary>
public class NmapService : INmapService, IDisposable
{
    private Process _nmapProcess;
    private CancellationTokenSource _internalCts;
    private bool _isAvailable;
    private bool _isScanning;
    private string _nmapPath = "nmap";

    public bool IsAvailable => _isAvailable;
    public bool IsScanning => _isScanning;

    public event EventHandler<NmapProgressEventArgs> ScanProgressChanged;
    public event EventHandler<NmapHost> HostDiscovered;
    public event EventHandler<NmapOutputEventArgs> OutputReceived;

    #region 可用性检测

    public async Task<bool> CheckAvailabilityAsync()
    {
        try
        {
            var version = await GetVersionAsync();
            _isAvailable = !string.IsNullOrEmpty(version) && version.Contains("Nmap");
            return _isAvailable;
        }
        catch
        {
            _isAvailable = false;
            return false;
        }
    }

    public async Task<string> GetVersionAsync()
    {
        try
        {
            var result = await RunProcessAsync(_nmapPath, "--version", TimeSpan.FromSeconds(10));
            return result.Output?.Split(new[] { '\n', '\r' }, StringSplitOptions.RemoveEmptyEntries).FirstOrDefault()?.Trim();
        }
        catch (Exception)
        {
            return null;
        }
    }

    #endregion

    #region 扫描执行

    public async Task<NmapScanJob> ExecuteScanAsync(NmapScanConfig config, CancellationToken cancellationToken = default)
    {
        if (_isScanning)
            throw new InvalidOperationException("已有扫描任务正在执行");

        _nmapPath = config.NmapPath ?? "nmap";
        _isScanning = true;
        _internalCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);

        var job = new NmapScanJob
        {
            Id = Guid.NewGuid().ToString("N").Substring(0, 8),
            Name = $"Nmap_{DateTime.Now:yyyyMMdd_HHmmss}",
            Target = config.Target,
            Status = "进行中",
            StartTime = DateTime.Now,
            ScanType = config.ScanType
        };

        // 生成临时 XML 输出文件
        var xmlOutputPath = Path.Combine(Path.GetTempPath(), $"nmap_{job.Id}.xml");

        try
        {
            var arguments = BuildArguments(config, xmlOutputPath);
            job.CommandLine = $"{_nmapPath} {arguments}";

            RaiseOutput($"[*] 执行命令: {job.CommandLine}");
            RaiseOutput($"[*] 目标: {config.Target}");
            RaiseOutput($"[*] 开始时间: {job.StartTime:yyyy-MM-dd HH:mm:ss}");
            RaiseOutput("---");

            // 启动 nmap 进程
            await RunNmapProcessAsync(arguments, _internalCts.Token);

            // 解析 XML 结果
            if (File.Exists(xmlOutputPath))
            {
                var parsedJob = await ParseXmlResultAsync(xmlOutputPath);
                if (parsedJob != null)
                {
                    job.Hosts = parsedJob.Hosts;
                    job.HostsUp = parsedJob.HostsUp;
                    job.HostsTotal = parsedJob.HostsTotal;
                    job.OpenPorts = parsedJob.OpenPorts;
                }
            }

            job.Status = "已完成";
            job.Progress = 100;

            RaiseOutput("---");
            RaiseOutput($"[*] 扫描完成: 发现 {job.HostsUp} 台主机, {job.OpenPorts} 个开放端口");
        }
        catch (OperationCanceledException)
        {
            job.Status = "已取消";
            RaiseOutput("[!] 扫描已取消");
        }
        catch (Exception ex)
        {
            job.Status = "错误";
            RaiseOutput($"[!] 扫描错误: {ex.Message}", true);
        }
        finally
        {
            job.EndTime = DateTime.Now;
            _isScanning = false;

            // 清理临时文件
            try { if (File.Exists(xmlOutputPath)) File.Delete(xmlOutputPath); } catch { }

            _internalCts?.Dispose();
            _internalCts = null;
        }

        return job;
    }




    public void CancelScan()
    {
        _internalCts?.Cancel();

        try
        {
            if (_nmapProcess != null && !_nmapProcess.HasExited)
            {
                _nmapProcess.Kill();
            }
        }
        catch { }
    }

    public string BuildCommandLine(NmapScanConfig config)
    {
        return $"{config.NmapPath ?? "nmap"} {BuildArguments(config, null)}";
    }


    public async Task<NmapScanJob> ExecuteCustomCommandAsync111(string commandLine, CancellationToken cancellationToken = default)
    {
        if (_isScanning)
            throw new InvalidOperationException("已有扫描任务正在执行");

        _isScanning = true;
        _internalCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);



        string detectedTarget = "自定义扫描";
        var parts = commandLine.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
        for (int i = parts.Length - 1; i >= 1; i--)
        {
            if (!parts[i].StartsWith("-"))
            {
                detectedTarget = parts[i];
                break;
            }
        }


        var job = new NmapScanJob
        {
            Id = Guid.NewGuid().ToString("N").Substring(0, 8),
            Name = $"Custom_{DateTime.Now:yyyyMMdd_HHmmss}",
            Target = detectedTarget, // 使用识别到的目标
            Status = "进行中",
            StartTime = DateTime.Now,
            ScanType = "手动输入",
            CommandLine = commandLine
        };

        // 从命令行中分离 nmap 路径和参数
        string nmapPath;
        string arguments;

        var trimmed = commandLine.Trim();
        if (trimmed.StartsWith("nmap ", StringComparison.OrdinalIgnoreCase))
        {
            nmapPath = "nmap";
            arguments = trimmed.Substring(5).Trim();
        }
        else
        {
            // 尝试找到第一个空格分隔
            var spaceIndex = trimmed.IndexOf(' ');
            if (spaceIndex > 0)
            {
                nmapPath = trimmed.Substring(0, spaceIndex);
                arguments = trimmed.Substring(spaceIndex + 1).Trim();
            }
            else
            {
                nmapPath = trimmed;
                arguments = "";
            }
        }

        _nmapPath = nmapPath;

        // 注入 XML 输出参数（如果用户没有指定）
        var xmlOutputPath = Path.Combine(Path.GetTempPath(), $"nmap_{job.Id}.xml");
        if (!arguments.Contains("-oX"))
        {
            arguments += $" -oX \"{xmlOutputPath}\"";
        }
        else
        {
            // 用户指定了 -oX，提取路径
            var oXIndex = arguments.IndexOf("-oX");
            var pathStart = oXIndex + 3;
            while (pathStart < arguments.Length && arguments[pathStart] == ' ') pathStart++;
            var pathEnd = arguments.IndexOf(' ', pathStart);
            if (pathEnd < 0) pathEnd = arguments.Length;
            xmlOutputPath = arguments.Substring(pathStart, pathEnd - pathStart).Trim('"');
        }

        try
        {
            RaiseOutput($"[*] 执行自定义命令: {nmapPath} {arguments}");
            RaiseOutput($"[*] 开始时间: {job.StartTime:yyyy-MM-dd HH:mm:ss}");
            RaiseOutput("---");

            await RunNmapProcessAsync(arguments, _internalCts.Token);

            // 解析 XML 结果
            if (File.Exists(xmlOutputPath))
            {
                var parsedJob = await ParseXmlResultAsync(xmlOutputPath);
                if (parsedJob != null)
                {
                    job.Hosts = parsedJob.Hosts;
                    job.HostsUp = parsedJob.HostsUp;
                    job.HostsTotal = parsedJob.HostsTotal;
                    job.OpenPorts = parsedJob.OpenPorts;
                }
            }
            else
            {
                RaiseOutput("[!] 未找到 XML 输出文件，无法解析结构化结果", true);
            }

            job.Status = "已完成";
            job.Progress = 100;

            RaiseOutput("---");
            RaiseOutput($"[*] 扫描完成: 发现 {job.HostsUp} 台主机, {job.OpenPorts} 个开放端口");
        }
        catch (OperationCanceledException)
        {
            job.Status = "已取消";
            RaiseOutput("[!] 扫描已取消");
        }
        catch (Exception ex)
        {
            job.Status = "错误";
            RaiseOutput($"[!] 扫描错误: {ex.Message}", true);
        }
        finally
        {
            job.EndTime = DateTime.Now;
            _isScanning = false;

            try { if (File.Exists(xmlOutputPath)) File.Delete(xmlOutputPath); } catch { }

            _internalCts?.Dispose();
            _internalCts = null;
        }

        return job;
    }


    /// <summary>
    /// 执行用户手动输入的自定义 Nmap 命令
    /// </summary>
    public async Task<NmapScanJob> ExecuteCustomCommandAsync(string commandLine, CancellationToken cancellationToken = default)
    {
        if (_isScanning)
            throw new InvalidOperationException("已有扫描任务正在执行");

        if (string.IsNullOrWhiteSpace(commandLine))
            throw new ArgumentException("命令不能为空");

        _isScanning = true;
        _internalCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);

        // 1. 尝试从命令行中识别目标 (用于 Job 列表显示)
        string detectedTarget = "自定义扫描";
        var parts = commandLine.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
        // 从后往前找第一个不以 '-' 开头且不是 'nmap' 的单词作为目标
        for (int i = parts.Length - 1; i >= 0; i--)
        {
            string p = parts[i];
            if (!p.StartsWith("-") && !p.Equals("nmap", StringComparison.OrdinalIgnoreCase))
            {
                detectedTarget = p;
                break;
            }
        }

        var job = new NmapScanJob
        {
            Id = Guid.NewGuid().ToString("N").Substring(0, 8),
            Name = $"手动_{DateTime.Now:yyyyMMdd_HHmm}",
            Target = detectedTarget,
            Status = "进行中",
            StartTime = DateTime.Now,
            ScanType = "手动输入",
            CommandLine = commandLine
        };

        // 2. 分离执行程序路径和参数
        string nmapExe = "nmap";
        string arguments = "";
        var trimmed = commandLine.Trim();

        if (trimmed.StartsWith("nmap ", StringComparison.OrdinalIgnoreCase))
        {
            nmapExe = "nmap";
            arguments = trimmed.Substring(5).Trim();
        }
        else if (trimmed.Contains(":\\") || trimmed.StartsWith("/")) // 处理绝对路径情况
        {
            var firstSpace = trimmed.IndexOf(' ');
            if (firstSpace > 0)
            {
                nmapExe = trimmed.Substring(0, firstSpace).Trim('"');
                arguments = trimmed.Substring(firstSpace + 1).Trim();
            }
            else
            {
                nmapExe = trimmed.Trim('"');
            }
        }
        else
        {
            // 如果用户直接输入参数如 "-sS 192.168.1.1"
            arguments = trimmed;
        }

        _nmapPath = nmapExe;

        // 3. 强制注入 XML 输出参数 (必须注入，否则程序无法解析结构化结果)
        // 如果用户写了 -oX，我们需要将其替换为我们的临时路径，或者确保我们知道那个路径
        var xmlOutputPath = Path.Combine(Path.GetTempPath(), $"nmap_custom_{job.Id}.xml");

        // 移除用户可能输入的 -oX, -oA, -oN 等输出参数，避免冲突 (可选，这里采用追加方式)
        if (arguments.Contains("-oX"))
        {
            // 简单处理：如果用户输入了 -oX，为了能让程序自动解析结果，我们建议直接在后面追加一个新的 -oX
            // Nmap 会以最后一个 -oX 参数为准
            arguments += $" -oX \"{xmlOutputPath}\"";
        }
        else
        {
            arguments += $" -oX \"{xmlOutputPath}\"";
        }

        // 确保有进度输出
        if (!arguments.Contains("--stats-every"))
        {
            arguments += " --stats-every 2s";
        }

        try
        {
            RaiseOutput($"[*] 启动手动命令: {nmapExe} {arguments}");
            RaiseOutput($"[*] 识别目标: {detectedTarget}");
            RaiseOutput("---");

            // 4. 执行进程
            await RunNmapProcessAsync(arguments, _internalCts.Token);

            // 5. 扫描结束后解析生成的 XML
            if (File.Exists(xmlOutputPath))
            {
                RaiseOutput("[*] 正在解析扫描结果...");
                var parsedJob = await ParseXmlResultAsync(xmlOutputPath);
                if (parsedJob != null)
                {
                    job.Hosts = parsedJob.Hosts;
                    job.HostsUp = parsedJob.HostsUp;
                    job.HostsTotal = parsedJob.HostsTotal;
                    job.OpenPorts = parsedJob.OpenPorts;
                }
            }
            else
            {
                RaiseOutput("[!] 未能获取到 XML 输出文件，无法更新结构化列表。", true);
            }

            job.Status = "已完成";
            job.Progress = 100;
            RaiseOutput("---");
            RaiseOutput($"[*] 手动扫描完成: 发现 {job.HostsUp} 台主机, {job.OpenPorts} 个开放端口");
        }
        catch (OperationCanceledException)
        {
            job.Status = "已取消";
            RaiseOutput("[!] 扫描已被用户取消");
        }
        catch (Exception ex)
        {
            job.Status = "错误";
            RaiseOutput($"[!] 运行错误: {ex.Message}", true);
        }
        finally
        {
            job.EndTime = DateTime.Now;
            _isScanning = false;

            // 清理临时 XML 文件
            try { if (File.Exists(xmlOutputPath)) File.Delete(xmlOutputPath); } catch { }

            _internalCts?.Dispose();
            _internalCts = null;
        }

        return job;
    }


    #endregion

    #region XML 解析

    public async Task<NmapScanJob> ParseXmlResultAsync(string xmlFilePath)
    {
        if (!File.Exists(xmlFilePath))
            return null;

        return await Task.Run(() =>
        {
            var job = new NmapScanJob();

            try
            {
                var doc = XDocument.Load(xmlFilePath);
                var root = doc.Root;

                if (root == null) return job;

                // 解析 runstats
                var runstats = root.Element("runstats");
                if (runstats != null)
                {
                    var hosts = runstats.Element("hosts");
                    if (hosts != null)
                    {
                        job.HostsUp = int.TryParse(hosts.Attribute("up")?.Value, out var up) ? up : 0;
                        job.HostsTotal = int.TryParse(hosts.Attribute("total")?.Value, out var total) ? total : 0;
                    }
                }

                // 解析主机
                var totalOpenPorts = 0;
                foreach (var hostElement in root.Elements("host"))
                {
                    var host = ParseHostElement(hostElement);
                    if (host != null)
                    {
                        job.Hosts.Add(host);
                        totalOpenPorts += host.OpenPortCount;

                        HostDiscovered?.Invoke(this, host);
                    }
                }

                job.OpenPorts = totalOpenPorts;
            }
            catch (Exception ex)
            {
                RaiseOutput($"[!] XML 解析错误: {ex.Message}", true);
            }

            return job;
        });
    }

    private NmapHost ParseHostElement(XElement hostElement)
    {
        var host = new NmapHost();

        // 状态
        var status = hostElement.Element("status");
        host.State = status?.Attribute("state")?.Value ?? "unknown";

        // 地址
        foreach (var addr in hostElement.Elements("address"))
        {
            var addrType = addr.Attribute("addrtype")?.Value;
            if (addrType == "ipv4" || addrType == "ipv6")
            {
                host.IpAddress = addr.Attribute("addr")?.Value;
            }
            else if (addrType == "mac")
            {
                host.MacAddress = addr.Attribute("addr")?.Value;
                host.Vendor = addr.Attribute("vendor")?.Value;
            }
        }

        // 主机名
        var hostnames = hostElement.Element("hostnames");
        if (hostnames != null)
        {
            var hostname = hostnames.Elements("hostname").FirstOrDefault();
            host.Hostname = hostname?.Attribute("name")?.Value;
        }

        // 端口
        var ports = hostElement.Element("ports");
        if (ports != null)
        {
            foreach (var portElement in ports.Elements("port"))
            {
                var port = ParsePortElement(portElement);
                if (port != null)
                {
                    host.Ports.Add(port);
                }
            }
        }

        host.OpenPortCount = host.Ports.Count(p => p.State == "open");
        host.ClosedPortCount = host.Ports.Count(p => p.State == "closed");
        host.FilteredPortCount = host.Ports.Count(p => p.State == "filtered" || p.State == "open|filtered");

        // OS 检测
        var os = hostElement.Element("os");
        if (os != null)
        {
            var osmatch = os.Elements("osmatch").FirstOrDefault();
            if (osmatch != null)
            {
                host.OsFamily = osmatch.Attribute("name")?.Value;
                host.Accuracy = int.TryParse(osmatch.Attribute("accuracy")?.Value, out var acc) ? acc : 0;

                var osclass = osmatch.Elements("osclass").FirstOrDefault();
                if (osclass != null)
                {
                    host.OsGeneration = osclass.Attribute("osfamily")?.Value;
                }
            }
        }

        // 延迟
        var times = hostElement.Element("times");
        if (times != null)
        {
            if (double.TryParse(times.Attribute("srtt")?.Value, out var srtt))
            {
                host.Latency = srtt / 1000.0; // 微秒转毫秒
            }
        }

        return host;
    }

    private NmapPort ParsePortElement(XElement portElement)
    {
        var port = new NmapPort();

        port.PortNumber = int.TryParse(portElement.Attribute("portid")?.Value, out var portId) ? portId : 0;
        port.Protocol = portElement.Attribute("protocol")?.Value ?? "tcp";

        var state = portElement.Element("state");
        port.State = state?.Attribute("state")?.Value ?? "unknown";

        var service = portElement.Element("service");
        if (service != null)
        {
            port.Service = service.Attribute("name")?.Value;
            port.Product = service.Attribute("product")?.Value;
            port.Version = service.Attribute("version")?.Value;
            port.ExtraInfo = service.Attribute("extrainfo")?.Value;

            var cpe = service.Elements("cpe").FirstOrDefault();
            port.Cpe = cpe?.Value;
        }

        // 脚本结果
        foreach (var script in portElement.Elements("script"))
        {
            port.ScriptResults.Add(new NmapScriptResult
            {
                ScriptId = script.Attribute("id")?.Value,
                Output = script.Attribute("output")?.Value,
                Severity = DetermineScriptSeverity(script.Attribute("id")?.Value, script.Attribute("output")?.Value)
            });
        }

        return port;
    }

    private string DetermineScriptSeverity(string scriptId, string output)
    {
        if (string.IsNullOrEmpty(scriptId)) return "info";

        if (scriptId.Contains("vuln"))
        {
            if (output != null && (output.Contains("VULNERABLE") || output.Contains("State: VULNERABLE")))
                return "high";
            return "medium";
        }

        if (scriptId.Contains("brute") || scriptId.Contains("exploit"))
            return "critical";

        if (scriptId.Contains("auth") || scriptId.Contains("ssl"))
            return "medium";

        return "info";
    }

    #endregion

    #region 私有方法 - 进程管理

    private string BuildArguments(NmapScanConfig config, string xmlOutputPath)
    {
        var args = new StringBuilder();

        // 扫描类型
        switch (config.ScanType)
        {
            case "TCP SYN": args.Append("-sS "); break;
            case "TCP Connect": args.Append("-sT "); break;
            case "UDP": args.Append("-sU "); break;
            case "ACK": args.Append("-sA "); break;
            case "FIN": args.Append("-sF "); break;
            case "Xmas": args.Append("-sX "); break;
            case "Null": args.Append("-sN "); break;
            case "Ping": args.Append("-sn "); break;
            default: args.Append("-sS "); break;
        }

        // 端口范围
        if (!string.IsNullOrWhiteSpace(config.PortRange) && config.ScanType != "Ping")
        {
            args.Append($"-p {config.PortRange} ");
        }

        // 服务检测
        if (config.ServiceDetection)
            args.Append("-sV ");

        // OS 检测
        if (config.OsDetection)
            args.Append("-O ");

        // 脚本扫描
        if (config.ScriptScan && !string.IsNullOrWhiteSpace(config.ScriptCategory))
        {
            args.Append($"--script={config.ScriptCategory} ");
        }

        // 时间模板
        if (!string.IsNullOrWhiteSpace(config.TimingTemplate))
        {
            args.Append($"-{config.TimingTemplate} ");
        }

        // 重试次数
        args.Append($"--max-retries {config.MaxRetries} ");

        // 主机超时
        args.Append($"--host-timeout {config.HostTimeout}s ");

        // 并行度
        args.Append($"--max-parallelism {config.MaxParallelism} ");

        // Ping 发现
        if (!config.PingDiscovery)
            args.Append("-Pn ");

        // DNS 解析
        if (!config.DnsResolution)
            args.Append("-n ");

        // 详细输出 + 进度显示
        args.Append("-v --stats-every 2s ");

        // XML 输出
        if (!string.IsNullOrEmpty(xmlOutputPath))
        {
            args.Append($"-oX \"{xmlOutputPath}\" ");
        }

        // 额外参数
        if (!string.IsNullOrWhiteSpace(config.ExtraArguments))
        {
            args.Append($"{config.ExtraArguments} ");
        }

        // 目标
        args.Append(config.Target);

        return args.ToString().Trim();
    }

    private async Task RunNmapProcessAsync(string arguments, CancellationToken cancellationToken)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = _nmapPath,
            Arguments = arguments,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };

        _nmapProcess = new Process { StartInfo = startInfo };
        _nmapProcess.Start();

        // 异步读取输出
        var outputTask = ReadOutputAsync(_nmapProcess.StandardOutput, false, cancellationToken);
        var errorTask = ReadOutputAsync(_nmapProcess.StandardError, true, cancellationToken);

        // 等待进程结束
        await Task.Run(() =>
        {
            while (!_nmapProcess.HasExited)
            {
                if (cancellationToken.IsCancellationRequested)
                {
                    try { _nmapProcess.Kill(); } catch { }
                    cancellationToken.ThrowIfCancellationRequested();
                }
                Thread.Sleep(100);
            }
        }, cancellationToken);

        await Task.WhenAll(outputTask, errorTask);

        if (_nmapProcess.ExitCode != 0 && !cancellationToken.IsCancellationRequested)
        {
            RaiseOutput($"[!] Nmap 退出码: {_nmapProcess.ExitCode}", true);
        }
    }

    private async Task ReadOutputAsync(StreamReader reader, bool isError, CancellationToken cancellationToken)
    {
        try
        {
            string line;
            while ((line = await reader.ReadLineAsync()) != null)
            {
                if (cancellationToken.IsCancellationRequested) break;

                RaiseOutput(line, isError);
                ParseProgressFromOutput(line);
            }
        }
        catch (OperationCanceledException) { }
        catch { }
    }

    private void ParseProgressFromOutput(string line)
    {
        // 解析 nmap 的进度输出
        // 格式示例: "Stats: 0:00:05 elapsed; 0 hosts completed (1 up), 1 undergoing SYN Stealth Scan"
        // 或: "SYN Stealth Scan Timing: About 45.00% done; ETC: 12:34 (0:00:10 remaining)"
        if (string.IsNullOrEmpty(line)) return;

        if (line.Contains("% done"))
        {
            try
            {
                var percentIndex = line.IndexOf("% done");
                var startIndex = line.LastIndexOf(' ', percentIndex - 1) + 1;
                if (startIndex < percentIndex)
                {
                    var percentStr = line.Substring(startIndex, percentIndex - startIndex);
                    if (double.TryParse(percentStr, out var percent))
                    {
                        ScanProgressChanged?.Invoke(this, new NmapProgressEventArgs
                        {
                            Progress = (int)percent,
                            StatusText = line.Trim()
                        });
                    }
                }
            }
            catch { }
        }
        else if (line.Contains("hosts completed"))
        {
            try
            {
                // "Stats: 0:00:05 elapsed; 2 hosts completed (3 up), 1 undergoing..."
                var parts = line.Split(';');
                if (parts.Length >= 2)
                {
                    var hostPart = parts[1].Trim();
                    var completedStr = hostPart.Split(' ')[0];
                    if (int.TryParse(completedStr, out var completed))
                    {
                        ScanProgressChanged?.Invoke(this, new NmapProgressEventArgs
                        {
                            HostsScanned = completed,
                            StatusText = line.Trim()
                        });
                    }
                }
            }
            catch { }
        }
        else if (line.StartsWith("Discovered open port"))
        {
            RaiseOutput($"  [+] {line}");
        }
    }

    private async Task<ProcessResult> RunProcessAsync(string fileName, string arguments, TimeSpan timeout)
    {
        var result = new ProcessResult();
        var outputBuilder = new StringBuilder();
        var errorBuilder = new StringBuilder();

        var startInfo = new ProcessStartInfo
        {
            FileName = fileName,
            Arguments = arguments,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8
        };

        using (var process = new Process { StartInfo = startInfo })
        using (var cts = new CancellationTokenSource(timeout))
        {
            process.Start();

            var outputTask = process.StandardOutput.ReadToEndAsync();
            var errorTask = process.StandardError.ReadToEndAsync();

            var completed = await Task.Run(() => process.WaitForExit((int)timeout.TotalMilliseconds));

            if (!completed)
            {
                try { process.Kill(); } catch { }
                throw new TimeoutException($"进程执行超时 ({timeout.TotalSeconds}s)");
            }

            result.Output = await outputTask;
            result.Error = await errorTask;
            result.ExitCode = process.ExitCode;
        }

        return result;
    }

    private void RaiseOutput(string line, bool isError = false)
    {
        OutputReceived?.Invoke(this, new NmapOutputEventArgs { Line = line, IsError = isError });
    }

    #endregion

    #region IDisposable

    public void Dispose()
    {
        CancelScan();
        _nmapProcess?.Dispose();
        _internalCts?.Dispose();
    }

    #endregion

    private class ProcessResult
    {
        public string Output { get; set; }
        public string Error { get; set; }
        public int ExitCode { get; set; }
    }
}

