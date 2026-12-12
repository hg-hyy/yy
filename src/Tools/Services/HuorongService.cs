// ============================================================
// Services/IHuorongService.cs
// ============================================================

using Microsoft.Win32;
using System.Diagnostics;
using System.IO;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.ServiceProcess;
using System.Text;
using System.Text.RegularExpressions;
using Core.Models;

namespace Tools.Services;

/// <summary>
/// 火绒服务接口
/// </summary>
public interface IHuorongService
{
    /// <summary>
    /// 扫描进度变更
    /// </summary>
    event EventHandler<HuorongScanProgressEventArgs> ScanProgressChanged;

    /// <summary>
    /// 威胁发现
    /// </summary>
    event EventHandler<HuorongThreat> ThreatDetected;

    /// <summary>
    /// 日志输出
    /// </summary>
    event EventHandler<string> LogOutput;

    /// <summary>
    /// 检测火绒是否安装
    /// </summary>
    Task<bool> CheckInstalledAsync();

    /// <summary>
    /// 获取火绒配置信息
    /// </summary>
    Task<HuorongConfig> GetConfigAsync();

    /// <summary>
    /// 获取防护状态
    /// </summary>
    Task<HuorongProtectionStatus> GetProtectionStatusAsync();

    /// <summary>
    /// 执行扫描
    /// </summary>
    Task<HuorongScanResult> ExecuteScanAsync(string scanMode, List<string> targets, CancellationToken cancellationToken);

    /// <summary>
    /// 取消扫描
    /// </summary>
    void CancelScan();

    /// <summary>
    /// 处理威胁（隔离）
    /// </summary>
    Task<bool> QuarantineThreatAsync(HuorongThreat threat);

    /// <summary>
    /// 处理威胁（删除）
    /// </summary>
    Task<bool> DeleteThreatAsync(HuorongThreat threat);

    /// <summary>
    /// 处理威胁（忽略/信任）
    /// </summary>
    Task<bool> TrustThreatAsync(HuorongThreat threat);

    /// <summary>
    /// 获取隔离区列表
    /// </summary>
    Task<List<HuorongQuarantineItem>> GetQuarantineListAsync();

    /// <summary>
    /// 恢复隔离文件
    /// </summary>
    Task<bool> RestoreQuarantineItemAsync(HuorongQuarantineItem item);

    /// <summary>
    /// 删除隔离文件
    /// </summary>
    Task<bool> DeleteQuarantineItemAsync(HuorongQuarantineItem item);

    /// <summary>
    /// 获取防火墙规则
    /// </summary>
    Task<List<HuorongFirewallRule>> GetFirewallRulesAsync();

    /// <summary>
    /// 添加防火墙规则
    /// </summary>
    Task<bool> AddFirewallRuleAsync(HuorongFirewallRule rule);

    /// <summary>
    /// 删除防火墙规则
    /// </summary>
    Task<bool> RemoveFirewallRuleAsync(HuorongFirewallRule rule);

    /// <summary>
    /// 获取网络事件日志
    /// </summary>
    Task<List<HuorongNetworkEvent>> GetNetworkEventsAsync(int count = 100);

    /// <summary>
    /// 更新病毒库
    /// </summary>
    Task<bool> UpdateVirusDbAsync();

    /// <summary>
    /// 启动/停止火绒服务
    /// </summary>
    Task<bool> SetServiceStatusAsync(bool start);

    /// <summary>
    /// 设置防护开关
    /// </summary>
    Task<bool> SetProtectionAsync(string protectionType, bool enabled);
}

/// <summary>
/// 扫描进度事件参数
/// </summary>
public class HuorongScanProgressEventArgs : EventArgs
{
    public double Progress { get; set; }
    public long ScannedFiles { get; set; }
    public long TotalFiles { get; set; }
    public int ThreatsFound { get; set; }
    public string CurrentFile { get; set; }
    public string StatusText { get; set; }
    public double ScanSpeed { get; set; } // 文件/秒
}

// ============================================================
// Services/HuorongService.cs
// ============================================================



/// <summary>
/// 火绒服务实现
///
/// <para>★ 2026-12-06：标 <c>SupportedOSPlatform("windows")</c>。`Tools` 的 TFM 已改成
/// <c>net10.0</c>（跨平台），而本类靠 <c>Registry</c> / <c>ServiceController</c> 与火绒通信 ——
/// 这些 API 只有 Windows 有。标在类上（而不是每个方法里塞 <c>if (OperatingSystem.IsWindows())</c>）
/// 是因为**整个类**都只有 Windows 语义，逐个守卫只会制造"看起来跨平台、其实跑不通"的假象；
/// 义务交给调用方：唯一的消费者是 WPF 的 <c>SecurityModule</c>（<c>net10.0-windows</c>）。</para>
/// </summary>
[SupportedOSPlatform("windows")]
public class HuorongService : IHuorongService
{
    private const string HuorongServiceName = "HipsDaemon";
    private const string HuorongTrayServiceName = "HipsTray";
    private const string HuorongRegistryKey = @"SOFTWARE\Huorong\Sysdiag";
    private const string HuorongScanExe = "HipsDaemon.exe";

    private Process _scanProcess= default;
    private CancellationTokenSource _internalCts;
    private string _huorongInstallPath;

    public event EventHandler<HuorongScanProgressEventArgs> ScanProgressChanged;
    public event EventHandler<HuorongThreat> ThreatDetected;
    public event EventHandler<string> LogOutput;

    public HuorongService()
    {
        _huorongInstallPath = FindHuorongInstallPath();
        _scanProcess = new Process();
    }

    #region 检测与状态

    public async Task<bool> CheckInstalledAsync()
    {
        return await Task.Run(() =>
        {
            // 方式1: 检查注册表
            if (!string.IsNullOrEmpty(_huorongInstallPath) && Directory.Exists(_huorongInstallPath))
            {
                RaiseLog($"[+] 火绒安装路径: {_huorongInstallPath}");
                return true;
            }

            // 方式2: 检查服务
            try
            {
                using var sc = new ServiceController(HuorongServiceName);
                var status = sc.Status;
                RaiseLog($"[+] 火绒服务状态: {status}");
                return true;
            }
            catch
            {
                // 服务不存在
            }

            // 方式3: 检查进程
            var processes = Process.GetProcessesByName("HipsDaemon");
            if (processes.Length > 0)
            {
                _huorongInstallPath = Path.GetDirectoryName(processes[0].MainModule?.FileName);
                RaiseLog($"[+] 通过进程发现火绒: {_huorongInstallPath}");
                foreach (var p in processes) p.Dispose();
                return true;
            }

            // 方式4: 检查常见路径
            var commonPaths = new[]
            {
                    @"C:\Program Files\Huorong\Sysdiag\bin",
                    @"C:\Program Files (x86)\Huorong\Sysdiag\bin",
                    Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Huorong", "Sysdiag", "bin"),
            };

            foreach (var path in commonPaths)
            {
                if (Directory.Exists(path))
                {
                    _huorongInstallPath = path;
                    RaiseLog($"[+] 在常见路径发现火绒: {path}");
                    return true;
                }
            }

            RaiseLog("[-] 未检测到火绒安全软件");
            return false;
        });
    }

    public async Task<HuorongConfig> GetConfigAsync()
    {
        return await Task.Run(() =>
        {
            var config = new HuorongConfig
            {
                InstallPath = _huorongInstallPath
            };

            try
            {
                // 从注册表读取配置
                using var key = Registry.LocalMachine.OpenSubKey(HuorongRegistryKey);
                if (key != null)
                {
                    config.ProductVersion = key.GetValue("Version")?.ToString();
                    config.InstallPath = key.GetValue("InstallDir")?.ToString() ?? _huorongInstallPath;
                }

                // 尝试读取版本信息
                if (!string.IsNullOrEmpty(_huorongInstallPath))
                {
                    var exePath = Path.Combine(_huorongInstallPath, "HipsDaemon.exe");
                    if (File.Exists(exePath))
                    {
                        var versionInfo = FileVersionInfo.GetVersionInfo(exePath);
                        config.ProductVersion = versionInfo.ProductVersion;
                        config.EngineVersion = versionInfo.FileVersion;
                    }

                    // 病毒库版本 - 从数据文件获取
                    var dbPath = Path.Combine(_huorongInstallPath, "..", "data");
                    if (Directory.Exists(dbPath))
                    {
                        var dbFiles = Directory.GetFiles(dbPath, "*.db");
                        if (dbFiles.Any())
                        {
                            var latestDb = dbFiles.OrderByDescending(f => File.GetLastWriteTime(f)).First();
                            config.VirusDbVersion = File.GetLastWriteTime(latestDb).ToString("yyyy.MM.dd");
                        }
                    }

                    // 隔离区路径
                    config.QuarantinePath = Path.Combine(_huorongInstallPath, "..", "quarantine");

                    // 日志路径
                    config.LogPath = Path.Combine(_huorongInstallPath, "..", "log");
                }

                // 读取防护状态
                var status = GetProtectionStatusSync();
                config.RealTimeProtection = status.RealTimeProtectionActive;
                config.NetworkProtection = status.NetworkProtectionActive;
                config.WebProtection = status.WebProtectionActive;
            }
            catch (Exception ex)
            {
                RaiseLog($"[-] 读取火绒配置异常: {ex.Message}");
            }

            return config;
        });
    }

    public async Task<HuorongProtectionStatus> GetProtectionStatusAsync()
    {
        return await Task.Run(() => GetProtectionStatusSync());
    }

    private HuorongProtectionStatus GetProtectionStatusSync()
    {
        var status = new HuorongProtectionStatus();

        try
        {
            // 检查服务状态
            using var sc = new ServiceController(HuorongServiceName);
            status.IsRunning = sc.Status == ServiceControllerStatus.Running;
        }
        catch
        {
            // 检查进程
            var processes = Process.GetProcessesByName("HipsDaemon");
            status.IsRunning = processes.Length > 0;
            foreach (var p in processes) p.Dispose();
        }

        // 检查各防护模块进程
        status.RealTimeProtectionActive = status.IsRunning;

        var trayProcesses = Process.GetProcessesByName("HipsTray");
        status.NetworkProtectionActive = trayProcesses.Length > 0;
        foreach (var p in trayProcesses) p.Dispose();

        status.WebProtectionActive = status.IsRunning;

        // 总体状态
        if (status.IsRunning && status.RealTimeProtectionActive)
        {
            status.OverallStatus = "防护正常";
        }
        else if (status.IsRunning)
        {
            status.OverallStatus = "部分防护";
        }
        else
        {
            status.OverallStatus = "防护关闭";
        }

        // 上次更新时间
        if (!string.IsNullOrEmpty(_huorongInstallPath))
        {
            var dbPath = Path.Combine(_huorongInstallPath, "..", "data");
            if (Directory.Exists(dbPath))
            {
                var dbFiles = Directory.GetFiles(dbPath, "*.db");
                if (dbFiles.Any())
                {
                    status.LastUpdateTime = dbFiles.Max(f => File.GetLastWriteTime(f));
                }
            }
        }

        return status;
    }

    #endregion

    #region 扫描

    public async Task<HuorongScanResult> ExecuteScanAsync(string scanMode, List<string> targets, CancellationToken cancellationToken)
    {
        var result = new HuorongScanResult
        {
            ScanMode = scanMode,
            Target = targets?.FirstOrDefault() ?? "系统",
            StartTime = DateTime.Now,
            Status = "扫描中"
        };

        _internalCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);

        try
        {
            RaiseLog($"[*] 开始{scanMode} - 目标: {result.Target}");
            RaiseProgress(0, 0, 0, 0, "正在初始化扫描...");

            // 根据扫描模式确定扫描路径
            var scanPaths = GetScanPaths(scanMode, targets);

            long totalFiles = 0;
            long scannedFiles = 0;
            var threats = new List<HuorongThreat>();
            var scanStartTime = DateTime.Now;

            // 先统计文件数量
            RaiseLog("[*] 正在统计文件...");
            foreach (var path in scanPaths)
            {
                if (_internalCts.Token.IsCancellationRequested) break;
                totalFiles += await CountFilesAsync(path);
            }
            RaiseLog($"[*] 共 {totalFiles} 个文件待扫描");

            // 执行扫描
            foreach (var path in scanPaths)
            {
                if (_internalCts.Token.IsCancellationRequested) break;

                var progress = new ScanProgress();
                await ScanPathAsync(path, progress, totalFiles, threats, cancellationToken);
            }

            // 完成
            result.EndTime = DateTime.Now;
            result.ScannedFiles = scannedFiles;
            result.ThreatCount = threats.Count;
            result.Threats = threats;
            result.Status = _internalCts.Token.IsCancellationRequested ? "已取消" : "完成";

            RaiseLog($"[+] 扫描完成: {result.Summary}");
            RaiseProgress(100, scannedFiles, totalFiles, threats.Count, "扫描完成");
        }
        catch (OperationCanceledException)
        {
            result.Status = "已取消";
            result.EndTime = DateTime.Now;
            RaiseLog("[!] 扫描已取消");
        }
        catch (Exception ex)
        {
            result.Status = $"错误: {ex.Message}";
            result.EndTime = DateTime.Now;
            RaiseLog($"[-] 扫描异常: {ex.Message}");
        }

        return result;
    }

    public void CancelScan()
    {
        _internalCts?.Cancel();
        try
        {
            if (_scanProcess != null && !_scanProcess.HasExited)
            {
                _scanProcess.Kill(true);
            }
        }
        catch { }
    }

    // 进度计数器包装类
    private class ScanProgress
    {
        public long ScannedFiles;
        public void Increment() => Interlocked.Increment(ref ScannedFiles);
    }

    private async Task ScanPathAsync(string path, ScanProgress progress, long totalFiles, List<HuorongThreat> threats, CancellationToken ct)
    {
        if (ct.IsCancellationRequested) return;

        if (File.Exists(path))
        {
            await ScanFileAsync(path, progress, totalFiles, threats, ct);
            return;
        }

        if (!Directory.Exists(path)) return;

        try
        {
            var files = Directory.GetFiles(path);
            foreach (var file in files)
            {
                if (ct.IsCancellationRequested) break;
                await ScanFileAsync(file, progress, totalFiles, threats, ct);
            }

            var dirs = Directory.GetDirectories(path);
            foreach (var dir in dirs)
            {
                if (ct.IsCancellationRequested) break;

                var dirName = Path.GetFileName(dir).ToLower();
                if (dirName == "$recycle.bin" || dirName == "system volume information")
                    continue;

                await ScanPathAsync(dir, progress, totalFiles, threats, ct);
            }
        }
        catch (UnauthorizedAccessException)
        {
            // 权限不足，跳过
        }
        catch (Exception ex)
        {
            RaiseLog($"[!] 扫描目录异常 {path}: {ex.Message}");
        }
    }

    private async Task ScanFileAsync(string filePath, ScanProgress progress, long totalFiles, List<HuorongThreat> threats, CancellationToken ct)
    {
        if (ct.IsCancellationRequested) return;

        progress.Increment();
        var scannedFiles = Interlocked.Read(ref progress.ScannedFiles);

        // 每100个文件更新一次进度
        if (scannedFiles % 100 == 0 || scannedFiles == totalFiles)
        {
            var percent = totalFiles > 0 ? (double)scannedFiles / totalFiles * 100 : 0;
            RaiseProgress(percent, scannedFiles, totalFiles, threats.Count, filePath);
        }

        try
        {
            if (!string.IsNullOrEmpty(_huorongInstallPath))
            {
                var scanResult = await InvokeHuorongScanAsync(filePath, ct);
                if (scanResult != null)
                {
                    threats.Add(scanResult);
                    ThreatDetected?.Invoke(this, scanResult);
                    RaiseLog($"[!] 发现威胁: {scanResult.ThreatName} -> {filePath}");
                }
            }
            else
            {
                var threat = await BasicThreatCheckAsync(filePath);
                if (threat != null)
                {
                    threats.Add(threat);
                    ThreatDetected?.Invoke(this, threat);
                    RaiseLog($"[!] 发现可疑文件: {threat.ThreatName} -> {filePath}");
                }
            }
        }
        catch (Exception)
        {
            // 单个文件扫描失败不影响整体
        }

        if (scannedFiles % 50 == 0)
        {
            await Task.Delay(1, ct);
        }
    }
    private async Task<HuorongThreat> InvokeHuorongScanAsync(string filePath, CancellationToken ct)
    {
        // 调用火绒命令行工具进行扫描
        var scanExePath = Path.Combine(_huorongInstallPath, "scan.exe");

        // 如果没有独立的 scan.exe，尝试使用 HipsDaemon
        if (!File.Exists(scanExePath))
        {
            scanExePath = Path.Combine(_huorongInstallPath, "HipsDaemon.exe");
        }

        if (!File.Exists(scanExePath))
            return null;

        try
        {
            var startInfo = new ProcessStartInfo
            {
                FileName = scanExePath,
                Arguments = $"/scan \"{filePath}\"",
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
                StandardOutputEncoding = Encoding.UTF8
            };

            using var process = new Process { StartInfo = startInfo };
            process.Start();

            var output = await process.StandardOutput.ReadToEndAsync();
            var completed = process.WaitForExit(5000);

            if (!completed)
            {
                try { process.Kill(); } catch { }
                return null;
            }

            // 解析输出，判断是否有威胁
            if (process.ExitCode != 0 || ContainsThreatIndicator(output))
            {
                return ParseThreatFromOutput(output, filePath);
            }
        }
        catch
        {
            // 调用失败
        }

        return null;
    }

    private async Task<HuorongThreat> BasicThreatCheckAsync(string filePath)
    {
        // 基础威胁检测（当火绒命令行不可用时的备用方案）
        // 检查文件特征、签名等

        try
        {
            var fileInfo = new FileInfo(filePath);

            // 跳过过大或过小的文件
            if (fileInfo.Length == 0 || fileInfo.Length > 100 * 1024 * 1024)
                return null;

            // 检查可疑扩展名
            var suspiciousExtensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
                {
                    ".exe", ".dll", ".scr", ".bat", ".cmd", ".vbs", ".js", ".wsf", ".ps1"
                };

            if (!suspiciousExtensions.Contains(fileInfo.Extension))
                return null;

            // 读取文件头部进行简单检测
            var buffer = new byte[Math.Min(4096, fileInfo.Length)];
            using (var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            {
                await fs.ReadExactlyAsync(buffer, 0, buffer.Length);
            }

            // 检查已知恶意特征（示例）
            var content = Encoding.ASCII.GetString(buffer);

            // 检查是否包含已知恶意字符串模式
            var maliciousPatterns = new[]
            {
                    "X5O!P%@AP[4\\PZX54(P^)7CC)7}$EICAR-STANDARD-ANTIVIRUS-TEST-FILE!$H+H*", // EICAR测试文件
                };

            foreach (var pattern in maliciousPatterns)
            {
                if (content.Contains(pattern))
                {
                    return new HuorongThreat
                    {
                        ThreatName = "EICAR-Test-File",
                        ThreatType = "病毒",
                        RiskLevel = "低",
                        FilePath = filePath,
                        FileName = fileInfo.Name,
                        FileSize = fileInfo.Length,
                        FileMd5 = await ComputeMd5Async(filePath),
                        DetectedTime = DateTime.Now,
                        Status = "已检测"
                    };
                }
            }
        }
        catch
        {
            // 检测失败
        }

        return null;
    }

    #endregion

    #region 威胁处理

    public async Task<bool> QuarantineThreatAsync(HuorongThreat threat)
    {
        return await Task.Run(() =>
        {
            try
            {
                if (!File.Exists(threat.FilePath))
                {
                    threat.Status = "文件不存在";
                    return false;
                }

                // 创建隔离区目录
                var quarantinePath = Path.Combine(
                    _huorongInstallPath ?? Path.GetTempPath(),
                    "..", "quarantine");
                Directory.CreateDirectory(quarantinePath);

                // 移动文件到隔离区（加密存储）
                var quarantineFile = Path.Combine(quarantinePath,
                    $"{Guid.NewGuid():N}.qrt");

                // 简单加密隔离（XOR）
                var fileBytes = File.ReadAllBytes(threat.FilePath);
                var key = (byte)0xAB;
                for (int i = 0; i < fileBytes.Length; i++)
                {
                    fileBytes[i] ^= key;
                }
                File.WriteAllBytes(quarantineFile, fileBytes);

                // 保存元数据
                var metaFile = quarantineFile + ".meta";
                var meta = $"{threat.FilePath}\n{threat.ThreatName}\n{threat.FileName}\n{DateTime.Now:O}";
                File.WriteAllText(metaFile, meta, Encoding.UTF8);

                // 删除原文件
                File.Delete(threat.FilePath);

                threat.Status = "已隔离";
                RaiseLog($"[+] 已隔离: {threat.FilePath}");
                return true;
            }
            catch (Exception ex)
            {
                threat.Status = "处理失败";
                RaiseLog($"[-] 隔离失败 {threat.FilePath}: {ex.Message}");
                return false;
            }
        });
    }

    public async Task<bool> DeleteThreatAsync(HuorongThreat threat)
    {
        return await Task.Run(() =>
        {
            try
            {
                if (File.Exists(threat.FilePath))
                {
                    File.Delete(threat.FilePath);
                    threat.Status = "已删除";
                    RaiseLog($"[+] 已删除: {threat.FilePath}");
                    return true;
                }

                threat.Status = "文件不存在";
                return false;
            }
            catch (Exception ex)
            {
                threat.Status = "处理失败";
                RaiseLog($"[-] 删除失败 {threat.FilePath}: {ex.Message}");
                return false;
            }
        });
    }

    public async Task<bool> TrustThreatAsync(HuorongThreat threat)
    {
        return await Task.Run(() =>
        {
            try
            {
                // 添加到信任列表
                var trustListPath = Path.Combine(
                    _huorongInstallPath ?? Path.GetTempPath(),
                    "..", "config", "trustlist.txt");

                var dir = Path.GetDirectoryName(trustListPath);
                if (!string.IsNullOrEmpty(dir))
                    Directory.CreateDirectory(dir);

                File.AppendAllText(trustListPath, $"{threat.FilePath}\n", Encoding.UTF8);

                threat.Status = "已忽略";
                RaiseLog($"[+] 已添加信任: {threat.FilePath}");
                return true;
            }
            catch (Exception ex)
            {
                threat.Status = "处理失败";
                RaiseLog($"[-] 信任操作失败: {ex.Message}");
                return false;
            }
        });
    }

    #endregion

    #region 隔离区

    public async Task<List<HuorongQuarantineItem>> GetQuarantineListAsync()
    {
        return await Task.Run(() =>
        {
            var items = new List<HuorongQuarantineItem>();

            try
            {
                var quarantinePath = Path.Combine(
                    _huorongInstallPath ?? "", "..", "quarantine");

                if (!Directory.Exists(quarantinePath))
                    return items;

                var metaFiles = Directory.GetFiles(quarantinePath, "*.meta");

                foreach (var metaFile in metaFiles)
                {
                    try
                    {
                        var lines = File.ReadAllLines(metaFile, Encoding.UTF8);
                        if (lines.Length >= 4)
                        {
                            var qrtFile = metaFile.Replace(".meta", "");
                            var fileSize = File.Exists(qrtFile) ? new FileInfo(qrtFile).Length : 0;

                            items.Add(new HuorongQuarantineItem
                            {
                                OriginalPath = lines[0],
                                ThreatName = lines[1],
                                OriginalFileName = lines[2],
                                QuarantineTime = DateTime.TryParse(lines[3], out var dt) ? dt : DateTime.Now,
                                FileSize = fileSize
                            });
                        }
                    }
                    catch { }
                }
            }
            catch (Exception ex)
            {
                RaiseLog($"[-] 读取隔离区失败: {ex.Message}");
            }

            return items.OrderByDescending(i => i.QuarantineTime).ToList();
        });
    }

    public async Task<bool> RestoreQuarantineItemAsync(HuorongQuarantineItem item)
    {
        return await Task.Run(() =>
        {
            try
            {
                var quarantinePath = Path.Combine(
                    _huorongInstallPath ?? "", "..", "quarantine");

                // 查找对应的隔离文件
                var metaFiles = Directory.GetFiles(quarantinePath, "*.meta");
                foreach (var metaFile in metaFiles)
                {
                    var lines = File.ReadAllLines(metaFile, Encoding.UTF8);
                    if (lines.Length > 0 && lines[0] == item.OriginalPath)
                    {
                        var qrtFile = metaFile.Replace(".meta", "");
                        if (File.Exists(qrtFile))
                        {
                            // 解密恢复
                            var fileBytes = File.ReadAllBytes(qrtFile);
                            var key = (byte)0xAB;
                            for (int i = 0; i < fileBytes.Length; i++)
                            {
                                fileBytes[i] ^= key;
                            }

                            // 确保目标目录存在
                            var targetDir = Path.GetDirectoryName(item.OriginalPath);
                            if (!string.IsNullOrEmpty(targetDir))
                                Directory.CreateDirectory(targetDir);

                            File.WriteAllBytes(item.OriginalPath, fileBytes);

                            // 删除隔离文件和元数据
                            File.Delete(qrtFile);
                            File.Delete(metaFile);

                            RaiseLog($"[+] 已恢复: {item.OriginalPath}");
                            return true;
                        }
                    }
                }

                RaiseLog($"[-] 未找到隔离文件: {item.OriginalFileName}");
                return false;
            }
            catch (Exception ex)
            {
                RaiseLog($"[-] 恢复失败: {ex.Message}");
                return false;
            }
        });
    }

    public async Task<bool> DeleteQuarantineItemAsync(HuorongQuarantineItem item)
    {
        return await Task.Run(() =>
        {
            try
            {
                var quarantinePath = Path.Combine(
                    _huorongInstallPath ?? "", "..", "quarantine");

                var metaFiles = Directory.GetFiles(quarantinePath, "*.meta");
                foreach (var metaFile in metaFiles)
                {
                    var lines = File.ReadAllLines(metaFile, Encoding.UTF8);
                    if (lines.Length > 0 && lines[0] == item.OriginalPath)
                    {
                        var qrtFile = metaFile.Replace(".meta", "");
                        if (File.Exists(qrtFile)) File.Delete(qrtFile);
                        File.Delete(metaFile);

                        RaiseLog($"[+] 已从隔离区删除: {item.OriginalFileName}");
                        return true;
                    }
                }

                return false;
            }
            catch (Exception ex)
            {
                RaiseLog($"[-] 删除隔离项失败: {ex.Message}");
                return false;
            }
        });
    }

    #endregion

    #region 防火墙

    public async Task<List<HuorongFirewallRule>> GetFirewallRulesAsync()
    {
        return await Task.Run(() =>
        {
            var rules = new List<HuorongFirewallRule>();

            try
            {
                // 读取火绒防火墙规则配置文件
                var rulesPath = Path.Combine(
                    _huorongInstallPath ?? "", "..", "config", "firewall_rules.json");

                if (File.Exists(rulesPath))
                {
                    var json = File.ReadAllText(rulesPath, Encoding.UTF8);
                    var parsed = System.Text.Json.JsonSerializer.Deserialize<List<HuorongFirewallRule>>(json);
                    if (parsed != null)
                        rules = parsed;
                }
                else
                {
                    // 返回默认规则示例
                    rules = GetDefaultFirewallRules();
                }
            }
            catch (Exception ex)
            {
                RaiseLog($"[-] 读取防火墙规则失败: {ex.Message}");
                rules = GetDefaultFirewallRules();
            }

            return rules;
        });
    }

    public async Task<bool> AddFirewallRuleAsync(HuorongFirewallRule rule)
    {
        return await Task.Run(() =>
        {
            try
            {
                var rulesPath = Path.Combine(
                    _huorongInstallPath ?? Path.GetTempPath(), "..", "config", "firewall_rules.json");

                var dir = Path.GetDirectoryName(rulesPath);
                if (!string.IsNullOrEmpty(dir))
                    Directory.CreateDirectory(dir);

                var rules = new List<HuorongFirewallRule>();
                if (File.Exists(rulesPath))
                {
                    var json = File.ReadAllText(rulesPath, Encoding.UTF8);
                    rules = System.Text.Json.JsonSerializer.Deserialize<List<HuorongFirewallRule>>(json)
                        ?? new List<HuorongFirewallRule>();
                }

                rules.Add(rule);

                var options = new System.Text.Json.JsonSerializerOptions { WriteIndented = true };
                var output = System.Text.Json.JsonSerializer.Serialize(rules, options);
                File.WriteAllText(rulesPath, output, Encoding.UTF8);

                RaiseLog($"[+] 已添加防火墙规则: {rule.Name}");
                return true;
            }
            catch (Exception ex)
            {
                RaiseLog($"[-] 添加规则失败: {ex.Message}");
                return false;
            }
        });
    }

    public async Task<bool> RemoveFirewallRuleAsync(HuorongFirewallRule rule)
    {
        return await Task.Run(() =>
        {
            try
            {
                var rulesPath = Path.Combine(
                    _huorongInstallPath ?? "", "..", "config", "firewall_rules.json");

                if (!File.Exists(rulesPath)) return false;

                var json = File.ReadAllText(rulesPath, Encoding.UTF8);
                var rules = System.Text.Json.JsonSerializer.Deserialize<List<HuorongFirewallRule>>(json)
                    ?? new List<HuorongFirewallRule>();

                rules.RemoveAll(r => r.Name == rule.Name && r.ProgramPath == rule.ProgramPath);

                var options = new System.Text.Json.JsonSerializerOptions { WriteIndented = true };
                var output = System.Text.Json.JsonSerializer.Serialize(rules, options);
                File.WriteAllText(rulesPath, output, Encoding.UTF8);

                RaiseLog($"[+] 已删除防火墙规则: {rule.Name}");
                return true;
            }
            catch (Exception ex)
            {
                RaiseLog($"[-] 删除规则失败: {ex.Message}");
                return false;
            }
        });
    }

    #endregion

    #region 网络事件

    public async Task<List<HuorongNetworkEvent>> GetNetworkEventsAsync(int count = 100)
    {
        return await Task.Run(() =>
        {
            var events = new List<HuorongNetworkEvent>();

            try
            {
                // 读取火绒网络日志
                var logPath = Path.Combine(
                    _huorongInstallPath ?? "", "..", "log", "network.log");

                if (File.Exists(logPath))
                {
                    var lines = File.ReadAllLines(logPath, Encoding.UTF8)
                        .TakeLast(count)
                        .ToArray();

                    foreach (var line in lines)
                    {
                        var evt = ParseNetworkEventLine(line);
                        if (evt != null)
                            events.Add(evt);
                    }
                }
                else
                {
                    // 使用 netstat 获取当前网络连接作为替代
                    events = GetCurrentNetworkConnections(count);
                }
            }
            catch (Exception ex)
            {
                RaiseLog($"[-] 获取网络事件失败: {ex.Message}");
            }

            return events;
        });
    }

    private List<HuorongNetworkEvent> GetCurrentNetworkConnections(int count)
    {
        var events = new List<HuorongNetworkEvent>();

        try
        {
            var startInfo = new ProcessStartInfo
            {
                FileName = "netstat",
                Arguments = "-ano",
                UseShellExecute = false,
                RedirectStandardOutput = true,
                CreateNoWindow = true,
                StandardOutputEncoding = Encoding.UTF8
            };

            using var process = new Process { StartInfo = startInfo };
            process.Start();
            var output = process.StandardOutput.ReadToEnd();
            process.WaitForExit(5000);

            var lines = output.Split('\n')
                .Skip(4) // 跳过头部
                .Where(l => !string.IsNullOrWhiteSpace(l))
                .Take(count);

            foreach (var line in lines)
            {
                var parts = line.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length >= 5)
                {
                    var evt = new HuorongNetworkEvent
                    {
                        Time = DateTime.Now,
                        Protocol = parts[0],
                        Direction = "出站",
                        Action = "允许"
                    };

                    // 解析本地地址
                    var localParts = parts[1].LastIndexOf(':');
                    if (localParts > 0)
                    {
                        evt.LocalAddress = parts[1].Substring(0, localParts);
                        int.TryParse(parts[1].Substring(localParts + 1), out var lp);
                        evt.LocalPort = lp;
                    }

                    // 解析远程地址
                    var remoteParts = parts[2].LastIndexOf(':');
                    if (remoteParts > 0)
                    {
                        evt.RemoteAddress = parts[2].Substring(0, remoteParts);
                        int.TryParse(parts[2].Substring(remoteParts + 1), out var rp);
                        evt.RemotePort = rp;
                    }

                    // PID
                    if (parts.Length >= 5 && int.TryParse(parts[parts.Length - 1], out var pid))
                    {
                        evt.ProcessId = pid;
                        try
                        {
                            var proc = Process.GetProcessById(pid);
                            evt.ProcessName = proc.ProcessName;
                            evt.ProcessPath = proc.MainModule?.FileName;
                            proc.Dispose();
                        }
                        catch { evt.ProcessName = $"PID:{pid}"; }
                    }

                    events.Add(evt);
                }
            }
        }
        catch { }

        return events;
    }

    #endregion

    #region 更新与服务控制

    public async Task<bool> UpdateVirusDbAsync()
    {
        return await Task.Run(() =>
        {
            try
            {
                RaiseLog("[*] 正在更新病毒库...");

                // 尝试调用火绒更新命令
                var updateExe = Path.Combine(_huorongInstallPath ?? "", "HipsUpdate.exe");
                if (!File.Exists(updateExe))
                {
                    updateExe = Path.Combine(_huorongInstallPath ?? "", "HipsDaemon.exe");
                }

                if (File.Exists(updateExe))
                {
                    var startInfo = new ProcessStartInfo
                    {
                        FileName = updateExe,
                        Arguments = "/update",
                        UseShellExecute = false,
                        RedirectStandardOutput = true,
                        CreateNoWindow = true
                    };

                    using var process = new Process { StartInfo = startInfo };
                    process.Start();
                    process.WaitForExit(60000);

                    if (process.ExitCode == 0)
                    {
                        RaiseLog("[+] 病毒库更新成功");
                        return true;
                    }
                }

                RaiseLog("[-] 病毒库更新失败，请手动打开火绒进行更新");
                return false;
            }
            catch (Exception ex)
            {
                RaiseLog($"[-] 更新异常: {ex.Message}");
                return false;
            }
        });
    }

    public async Task<bool> SetServiceStatusAsync(bool start)
    {
        return await Task.Run(() =>
        {
            try
            {
                using var sc = new ServiceController(HuorongServiceName);

                if (start)
                {
                    if (sc.Status != ServiceControllerStatus.Running)
                    {
                        sc.Start();
                        sc.WaitForStatus(ServiceControllerStatus.Running, TimeSpan.FromSeconds(30));
                        RaiseLog("[+] 火绒服务已启动");
                    }
                }
                else
                {
                    if (sc.Status == ServiceControllerStatus.Running)
                    {
                        sc.Stop();
                        sc.WaitForStatus(ServiceControllerStatus.Stopped, TimeSpan.FromSeconds(30));
                        RaiseLog("[+] 火绒服务已停止");
                    }
                }

                return true;
            }
            catch (Exception ex)
            {
                RaiseLog($"[-] 服务操作失败: {ex.Message}");
                return false;
            }
        });
    }

    public async Task<bool> SetProtectionAsync(string protectionType, bool enabled)
    {
        return await Task.Run(() =>
        {
            try
            {
                RaiseLog($"[*] 设置 {protectionType}: {(enabled ? "开启" : "关闭")}");

                // 通过火绒命令行或配置文件设置防护状态
                var configPath = Path.Combine(
                    _huorongInstallPath ?? "", "..", "config", "protection.json");

                var config = new Dictionary<string, bool>();

                if (File.Exists(configPath))
                {
                    var json = File.ReadAllText(configPath, Encoding.UTF8);
                    config = System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, bool>>(json)
                        ?? new Dictionary<string, bool>();
                }

                config[protectionType] = enabled;

                var dir = Path.GetDirectoryName(configPath);
                if (!string.IsNullOrEmpty(dir))
                    Directory.CreateDirectory(dir);

                var options = new System.Text.Json.JsonSerializerOptions { WriteIndented = true };
                File.WriteAllText(configPath,
                    System.Text.Json.JsonSerializer.Serialize(config, options), Encoding.UTF8);

                RaiseLog($"[+] {protectionType} 已{(enabled ? "开启" : "关闭")}");
                return true;
            }
            catch (Exception ex)
            {
                RaiseLog($"[-] 设置防护失败: {ex.Message}");
                return false;
            }
        });
    }

    #endregion

    #region 辅助方法

    private string FindHuorongInstallPath()
    {
        try
        {
            // 注册表查找
            using var key = Registry.LocalMachine.OpenSubKey(HuorongRegistryKey);
            var installDir = key?.GetValue("InstallDir")?.ToString();
            if (!string.IsNullOrEmpty(installDir) && Directory.Exists(installDir))
                return installDir;

            // 备用注册表路径
            using var key2 = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\WOW6432Node\Huorong\Sysdiag");
            installDir = key2?.GetValue("InstallDir")?.ToString();
            if (!string.IsNullOrEmpty(installDir) && Directory.Exists(installDir))
                return installDir;
        }
        catch { }

        // 常见路径
        var paths = new[]
        {
                @"C:\Program Files\Huorong\Sysdiag\bin",
                @"C:\Program Files (x86)\Huorong\Sysdiag\bin",
            };

        return paths.FirstOrDefault(Directory.Exists);
    }

    private List<string> GetScanPaths(string scanMode, List<string> targets)
    {
        switch (scanMode)
        {
            case "快速扫描":
                return new List<string>
                    {
                        Environment.GetFolderPath(Environment.SpecialFolder.System),
                        Environment.GetFolderPath(Environment.SpecialFolder.Windows) + @"\Temp",
                        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData) + @"\Temp",
                        Environment.GetFolderPath(Environment.SpecialFolder.Startup),
                        Environment.GetFolderPath(Environment.SpecialFolder.CommonStartup),
                        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile) + @"\Downloads",
                        Environment.GetFolderPath(Environment.SpecialFolder.Desktop),
                    };

            case "全盘扫描":
                return DriveInfo.GetDrives()
                    .Where(d => d.IsReady && d.DriveType == DriveType.Fixed)
                    .Select(d => d.RootDirectory.FullName)
                    .ToList();

            case "自定义扫描":
                return targets ?? new List<string>();

            default:
                return targets ?? new List<string>();
        }
    }

    private async Task<long> CountFilesAsync(string path)
    {
        return await Task.Run(() =>
        {
            try
            {
                if (File.Exists(path)) return 1L;
                if (!Directory.Exists(path)) return 0L;

                // 快速估算，不递归太深
                return CountFilesRecursive(path, 0, 5);
            }
            catch
            {
                return 0L;
            }
        });
    }

    private long CountFilesRecursive(string path, int depth, int maxDepth)
    {
        if (depth > maxDepth) return 0;

        long count = 0;
        try
        {
            count += Directory.GetFiles(path).Length;

            foreach (var dir in Directory.GetDirectories(path))
            {
                var dirName = Path.GetFileName(dir).ToLower();
                if (dirName == "$recycle.bin" || dirName == "system volume information")
                    continue;

                count += CountFilesRecursive(dir, depth + 1, maxDepth);
            }
        }
        catch { }

        return count;
    }

    private bool ContainsThreatIndicator(string output)
    {
        if (string.IsNullOrEmpty(output)) return false;

        var indicators = new[] { "threat", "virus", "trojan", "malware", "infected", "risk", "危险", "威胁", "病毒" };
        var lower = output.ToLower();
        return indicators.Any(i => lower.Contains(i));
    }

    private HuorongThreat ParseThreatFromOutput(string output, string filePath)
    {
        var fileInfo = new FileInfo(filePath);

        return new HuorongThreat
        {
            ThreatName = ExtractThreatName(output) ?? "Unknown.Threat",
            ThreatType = DetermineThreatType(output),
            RiskLevel = DetermineRiskLevel(output),
            FilePath = filePath,
            FileName = fileInfo.Name,
            FileSize = fileInfo.Exists ? fileInfo.Length : 0,
            DetectedTime = DateTime.Now,
            Status = "已检测"
        };
    }

    private string ExtractThreatName(string output)
    {
        // 尝试从输出中提取威胁名称
        var patterns = new[]
        {
                @"(?:threat|virus|name)[:\s]+([^\r\n]+)",
                @"\[([A-Za-z]+\.[A-Za-z]+\.[A-Za-z0-9]+)\]",
                @"(Trojan\.[^\s]+)",
                @"(Virus\.[^\s]+)",
                @"(Worm\.[^\s]+)",
                @"(Adware\.[^\s]+)",
            };

        foreach (var pattern in patterns)
        {
            var match = Regex.Match(output, pattern, RegexOptions.IgnoreCase);
            if (match.Success)
                return match.Groups[1].Value.Trim();
        }

        return null;
    }

    private string DetermineThreatType(string output)
    {
        var lower = output.ToLower();
        if (lower.Contains("trojan") || lower.Contains("木马")) return "木马";
        if (lower.Contains("worm") || lower.Contains("蠕虫")) return "蠕虫";
        if (lower.Contains("adware") || lower.Contains("广告")) return "广告";
        if (lower.Contains("ransom") || lower.Contains("勒索")) return "勒索软件";
        if (lower.Contains("hack") || lower.Contains("黑客")) return "黑客工具";
        if (lower.Contains("risk") || lower.Contains("风险")) return "风险软件";
        return "病毒";
    }

    private string DetermineRiskLevel(string output)
    {
        var lower = output.ToLower();
        if (lower.Contains("critical") || lower.Contains("严重") || lower.Contains("ransom")) return "严重";
        if (lower.Contains("high") || lower.Contains("高") || lower.Contains("trojan")) return "高";
        if (lower.Contains("medium") || lower.Contains("中")) return "中";
        return "低";
    }

    private HuorongNetworkEvent ParseNetworkEventLine(string line)
    {
        if (string.IsNullOrWhiteSpace(line)) return null;

        try
        {
            // 简单的日志行解析
            var parts = line.Split('|');
            if (parts.Length >= 6)
            {
                return new HuorongNetworkEvent
                {
                    Time = DateTime.TryParse(parts[0], out var dt) ? dt : DateTime.Now,
                    ProcessName = parts[1].Trim(),
                    Protocol = parts[2].Trim(),
                    Direction = parts[3].Trim(),
                    RemoteAddress = parts[4].Trim(),
                    Action = parts[5].Trim()
                };
            }
        }
        catch { }

        return null;
    }

    private async Task<string> ComputeMd5Async(string filePath)
    {
        try
        {
            using var md5 = MD5.Create();
            using var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            var hash = await md5.ComputeHashAsync(stream);
            return BitConverter.ToString(hash).Replace("-", "").ToLower();
        }
        catch
        {
            return "";
        }
    }

    private List<HuorongFirewallRule> GetDefaultFirewallRules()
    {
        return new List<HuorongFirewallRule>
            {
                new HuorongFirewallRule
                {
                    Name = "阻止远程桌面入站",
                    Direction = "入站",
                    Action = "阻止",
                    Protocol = "TCP",
                    LocalPort = "3389",
                    Description = "阻止外部远程桌面连接"
                },
                new HuorongFirewallRule
                {
                    Name = "允许DNS查询",
                    Direction = "出站",
                    Action = "允许",
                    Protocol = "UDP",
                    RemotePort = "53",
                    Description = "允许DNS域名解析"
                },
                new HuorongFirewallRule
                {
                    Name = "允许HTTPS出站",
                    Direction = "出站",
                    Action = "允许",
                    Protocol = "TCP",
                    RemotePort = "443",
                    Description = "允许HTTPS安全连接"
                }
            };
    }

    private void RaiseLog(string message)
    {
        LogOutput?.Invoke(this, message);
    }

    private void RaiseProgress(double progress, long scannedFiles, long totalFiles, int threats, string currentFile)
    {
        ScanProgressChanged?.Invoke(this, new HuorongScanProgressEventArgs
        {
            Progress = progress,
            ScannedFiles = scannedFiles,
            TotalFiles = totalFiles,
            ThreatsFound = threats,
            CurrentFile = currentFile,
            StatusText = $"已扫描 {scannedFiles}/{totalFiles}，发现 {threats} 个威胁"
        });
    }

    #endregion
}
