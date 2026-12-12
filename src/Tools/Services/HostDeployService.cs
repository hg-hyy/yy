
using Core.Enums;
using Core.Interfaces;
using Core.Models;
using Renci.SshNet;
using Renci.SshNet.Common;
using Renci.SshNet.Sftp;
using Core.Services;
using System.Text;
using System.Text.RegularExpressions;

namespace Tools.Services;



public class HostDeployService : IHostDeploy
{

    private static readonly SemaphoreSlim _semaphore = new SemaphoreSlim(3, 3);

    /// <summary>
    /// 占住"这台主机"（2026-11-21）。占不到就把原因写进该主机日志并返回 false ——
    /// **不要排队等**：部署动辄几分钟，排队的那个会话只会看到"点了没反应"，
    /// 不如立刻告诉它"web-abc 正在部署，已 2 分钟"。
    /// </summary>
    private bool TryAcquireHost(HostTarget host, string action, out Core.Services.ResourceLease? lease)
    {
        var resource = $"host:{host.Ip}";
        if (Core.Services.ResourceArbiter.Default.TryAcquire(resource, out lease, note: $"{host.DeviceName} {action}"))
            return true;

        var holder = Core.Services.ResourceArbiter.Default.WhoHolds(resource);
        host.Status = "该主机正被其它会话操作";
        host.Progress = 0;
        host.DetailedLog += holder is null
            ? $"\n[仲裁] 主机 {host.Ip} 正被占用，本次{action}已跳过。\n"
            : $"\n[仲裁] {holder.Describe()}，本次{action}已跳过。\n";
        return false;
    }

    private readonly IStorageService _storageService;

    public HostDeployService(IStorageService storageService)
    {
        _storageService = storageService;
    }

    private enum ScriptRunResult
    {
        Success,
        NotFound,
        Failed,
        TimedOut
    }

    public async Task ExecuteDeployAsync(
        HostTarget host,
        IEnumerable<string> files,
        CancellationToken cancellationToken = default)
    {
        bool semaphoreAcquired = false;
        // ★ 2026-11-21 多用户仲裁：同一台主机同一时刻只允许一个会话操作（部署/清理/回滚互相排斥）
        Core.Services.ResourceLease? hostLease = null;

        try
        {
            await _semaphore.WaitAsync(cancellationToken);
            semaphoreAcquired = true;

            cancellationToken.ThrowIfCancellationRequested();

            if (!TryAcquireHost(host, "部署", out hostLease))
                return;

            host.IsProcessing = true;
            host.Progress = 0;
            host.Status = "准备部署";
            host.DetailedLog = $"[系统] {DateTime.Now:HH:mm:ss} --- 任务启动 (模式: {_storageService.ConfigModel.DeployConfig.ExecuteMode}) ---\n";

            var cfg = _storageService.ConfigModel.DeployConfig;
            string installPath = RemotePathHelper.Normalize(cfg.InstallPath ?? "/home/install");

            // 1. 预过滤文件 (根据主机类型 Publish/Collect)
            // ★ 2026-11-20：过滤逻辑抽到 HostPackageFilter（修 install.env 只看第 2 行、
            //   richisland_upgrade 被误判为发布端专属等缺陷），日志仍写回宿主的 DetailedLog
            var filteredFiles = HostPackageFilter.Filter(
                host, files?.ToList() ?? new List<string>(),
                msg => host.DetailedLog += msg + "\n");
            if (!filteredFiles.Any())
            {
                host.DetailedLog += "[警告] 经过类型过滤后，没有需要处理的文件。\n";
                host.Status = "无匹配任务";
                host.Progress = 100;
                return;
            }

            using var ssh = CreateSshClient(host, cancellationToken);
            host.Status = "正在连接...";
            await Task.Run(() => ssh.Connect(), cancellationToken);

            using var disconnectRegistration = cancellationToken.Register(() =>
            {
                try { ssh.Disconnect(); } catch { /* 取消时尽力断开，不再抛 */ }
            });

            // ★ 2026-11-20：安装前预检。阻断项不通过就**不上传、不执行** ——
            //   磁盘满/目录不可写/缺 tar 这些"装到一半才发现"的代价太大。
            if (cfg.PreflightEnabled)
            {
                host.Status = "安装前检查";

                long uploadBytes = 0;
                foreach (var f in filteredFiles)
                {
                    try { if (File.Exists(f)) uploadBytes += new FileInfo(f).Length; }
                    catch { /* 单个文件读不到不影响预检 */ }
                }

                var preflight = await DeployHealthCheck.PreflightAsync(
                    ssh, host, cfg, installPath, uploadBytes, cancellationToken);

                host.DetailedLog += "\n[预检]\n" + preflight.ToLog() + "\n";

                if (preflight.HasBlockingFailure)
                {
                    host.Status = "预检未通过";
                    host.Progress = 100;
                    host.DetailedLog += "[预检] 存在阻断项，已停止本次部署（未上传、未执行）。\n";
                    return;
                }
            }

            // ★ 2026-11-20：安装前快照（可选）。必须在上传前 —— 上传会覆盖同名文件，晚了备份不到旧版本。
            if (cfg.PreInstallBackup && cfg.ExecuteMode != DeployMode.ExecuteOnly)
                await BackupInstallDirAsync(ssh, host, installPath, "安装前", cancellationToken);

            // --- A. 上传阶段 ---
            if (cfg.ExecuteMode != DeployMode.ExecuteOnly)
            {
                await PerformUploadPhase(host, ssh, filteredFiles, installPath, cancellationToken);
            }
            else
            {
                host.DetailedLog += "[跳过] 仅执行模式，跳过上传步骤。\n";
                host.Progress = 50; // 直接给 50% 进度
            }

            cancellationToken.ThrowIfCancellationRequested();

            // --- B. 执行阶段 ---
            if (cfg.ExecuteMode == DeployMode.AutoExecute || cfg.ExecuteMode == DeployMode.ExecuteOnly)
            {
                await PerformExecutePhase(host, ssh, filteredFiles, installPath, cfg, cancellationToken);
            }
            else
            {
                host.Status = "上传完成 (手动)";
                host.Progress = 100;
            }

            if (ssh.IsConnected)
                ssh.Disconnect();
        }
        catch (OperationCanceledException)
        {
            host.Status = "已取消";
            host.DetailedLog += "\n[系统] 任务已被用户取消。\n";
        }
        catch (Exception ex)
        {
            host.Status = "部署异常";
            host.DetailedLog += $"\n[错误] {ex.Message}\n";
        }
        finally
        {
            host.IsProcessing = false;
            if (semaphoreAcquired)
                _semaphore.Release();
            hostLease?.Dispose();
        }
    }

    // 执行上传
    private async Task PerformUploadPhase(
        HostTarget host,
        SshClient ssh,
        List<string> files,
        string remoteDir,
        CancellationToken cancellationToken)
    {
        host.DetailedLog += $"[系统] 开始上传文件，共 {files.Count} 个...\n";

        // ★ 2026-11-20：install.env 里的 SERVER_NAME 是出包机器的地址（例如 192.168.18.149），
        //   原样上传会让装好的服务仍指向那台机器。上传前用**临时副本**改成本机 IPv4，不动源文件。
        string? rewriteDir = null;
        string? localIp = null;

        // 远程目录只创建一次；参数经过 POSIX 转义，路径里的空格/括号不会变成命令
        var mkdir = ssh.RunCommand($"mkdir -p -- {RemotePathHelper.ShellQuote(remoteDir)}");
        if (mkdir.ExitStatus != 0)
            throw new InvalidOperationException($"无法创建远程目录 {remoteDir}：{mkdir.Error.Trim()}");

        using var sftp = new SftpClient(ssh.ConnectionInfo);
        SshKnownHostsStore.Attach(
            sftp,
            GetHostKeyId(host),
            host.HostKeyFingerprint,
            msg => host.DetailedLog += msg + "\n");
        sftp.OperationTimeout = TimeSpan.FromMinutes(10);

        await Task.Run(() => sftp.Connect(), cancellationToken);
        using var disconnectRegistration = cancellationToken.Register(() =>
        {
            try { sftp.Disconnect(); } catch { /* ignore */ }
        });

        long totalSize = Math.Max(1, files.Sum(f => new FileInfo(f).Length));
        long uploadedBytes = 0;

        for (int i = 0; i < files.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();

            string localFile = files[i];
            string fileName = Path.GetFileName(localFile);
            if (string.IsNullOrWhiteSpace(fileName))
                throw new InvalidOperationException($"非法文件名：{localFile}");

            if (string.Equals(fileName, "install.env", StringComparison.OrdinalIgnoreCase))
            {
                rewriteDir ??= Path.Combine(Path.GetTempPath(), "TestStudio-deploy", Guid.NewGuid().ToString("N")[..8]);
                localIp ??= InstallEnvRewriter.DetectLocalIPv4();

                if (string.IsNullOrEmpty(localIp))
                {
                    host.DetailedLog += "[警告] 未取到本机 IPv4，install.env 的 SERVER_NAME 保持原值\n";
                }
                else
                {
                    var rewritten = InstallEnvRewriter.CreateRewrittenCopy(localFile, localIp, rewriteDir, out var oldValue);
                    if (rewritten != null)
                    {
                        host.DetailedLog += oldValue == null
                            ? $"[配置] install.env 追加 SERVER_NAME={localIp}\n"
                            : $"[配置] install.env SERVER_NAME: {oldValue} → {localIp}\n";
                        localFile = rewritten;
                    }
                    else
                    {
                        host.DetailedLog += "[警告] install.env 改写失败，按原内容上传\n";
                    }
                }
            }

            var localInfo = new FileInfo(localFile);
            if (!localInfo.Exists)
                throw new FileNotFoundException($"本地文件丢失：{localFile}");

            string remoteFile = $"{remoteDir}/{fileName}";
            string tempRemoteFile = $"{remoteFile}.part-{Guid.NewGuid():N}";

            host.Status = $"({i + 1}/{files.Count}) 上传: {fileName}";

            try
            {
                using var fs = File.OpenRead(localFile);
                long fileBase = uploadedBytes;

                var progress = new Progress<UploadFileProgressReport>(report =>
                {
                    double percent = (fileBase + (double)report.TotalBytesUploaded) / totalSize * 80;
                    host.Progress = Math.Clamp(percent, 0, 80);
                });

                // 先传临时文件，校验大小后再原子改名：避免网络中断留下半个安装包被 install.sh 误解压
                await sftp.UploadFileAsync(fs, tempRemoteFile, true, progress, cancellationToken);

                long remoteSize = sftp.GetAttributes(tempRemoteFile).Size;
                if (remoteSize != localInfo.Length)
                    throw new IOException($"上传校验失败：{fileName} 本地 {localInfo.Length} 字节，远端 {remoteSize} 字节");

                try
                {
                    // POSIX rename 覆盖目标；服务器不支持时退回“删除后改名”
                    sftp.RenameFile(tempRemoteFile, remoteFile, true);
                }
                catch (SshException)
                {
                    if (sftp.Exists(remoteFile))
                        sftp.DeleteFile(remoteFile);
                    sftp.RenameFile(tempRemoteFile, remoteFile);
                }

                uploadedBytes += localInfo.Length;
                host.Progress = Math.Clamp(uploadedBytes / (double)totalSize * 80, 0, 80);
                host.DetailedLog += $"[SFTP] {fileName} 上传完成 ({localInfo.Length} 字节)\n";
            }
            catch
            {
                // 失败时清理临时文件，别把半成品混进安装目录
                try
                {
                    if (sftp.Exists(tempRemoteFile))
                        sftp.DeleteFile(tempRemoteFile);
                }
                catch { /* 清理失败不能掩盖原始异常 */ }

                throw;
            }
        }

        host.DetailedLog += "[SFTP] 文件上传全部完成。\n";

        if (rewriteDir != null)
        {
            try { Directory.Delete(rewriteDir, true); } catch { /* 临时目录清不掉不影响部署 */ }
        }
    }


    private async Task PerformExecutePhase(
        HostTarget host,
        SshClient ssh,
        List<string> files,
        string remoteDir,
        DeployConfig cfg,
        CancellationToken cancellationToken)
    {
        host.DetailedLog += $"\n[系统] {DateTime.Now:HH:mm:ss} >>> 开始执行阶段 (模式: {cfg.UpdateMode}, 类型: {host.Type})\n";

        // 1. 验证模式与主机类型的匹配性 (SCWG 模式下平台主机不符合要求)
        if (cfg.UpdateMode == UpdateMode.SCWG && host.Type == HostType.Platform)
        {
            host.Status = "模式不匹配";
            host.DetailedLog += "[跳过] SCWG模式不适用于平台主机，已终止任务。\n";
            host.Progress = 100;
            return;
        }

        // 2. 确定执行策略
        // 是否需要运行 install.sh (ALL 和 WLW 模式需要)
        bool shouldRunInstall = (cfg.UpdateMode == UpdateMode.ALL || cfg.UpdateMode == UpdateMode.WLW);

        // 是否需要运行业务脚本 (ALL 和 SCWG 模式需要，且平台主机除外)
        bool shouldRunBusiness = (cfg.UpdateMode == UpdateMode.ALL || cfg.UpdateMode == UpdateMode.SCWG)
                                 && (host.Type == HostType.Publish || host.Type == HostType.Collect);

        // 3. 第一阶段：执行 install.sh
        if (shouldRunInstall)
        {
            host.Status = "正在执行 install.sh";
            ScriptRunResult installResult = await RunScriptWithLogsAsync(
                ssh, host, "install.sh", remoteDir, cfg, cancellationToken);

            if (installResult == ScriptRunResult.NotFound)
            {
                host.Status = "部署失败 (install.sh 缺失)";
                host.DetailedLog += "[失败] 目标目录没有 install.sh，无法继续安装。\n";
                host.Progress = 100;
                return;
            }

            if (installResult != ScriptRunResult.Success)
            {
                host.Status = installResult == ScriptRunResult.TimedOut ? "install.sh 执行超时" : "install.sh 失败";
                host.Progress = 100;
                return;
            }
        }

        // 4. 第二阶段：执行业务脚本 (richisland_up.sh / richisland_down.sh)
        if (shouldRunBusiness)
        {
            // 历史配置里同时出现过 richisland_down.sh 与 richisland_dn.sh，按顺序尝试，避免版本差异导致漏执行
            string[] businessScripts = host.Type == HostType.Publish
                ? new[] { "richisland_up.sh" }
                : new[] { "richisland_down.sh", "richisland_dn.sh" };

            ScriptRunResult businessResult = ScriptRunResult.NotFound;

            foreach (string businessScript in businessScripts)
            {
                cancellationToken.ThrowIfCancellationRequested();
                host.Status = $"正在执行 {businessScript}";
                businessResult = await RunScriptWithLogsAsync(
                    ssh, host, businessScript, remoteDir, cfg, cancellationToken);

                if (businessResult == ScriptRunResult.NotFound)
                    continue;

                break;
            }

            if (businessResult == ScriptRunResult.NotFound)
            {
                // 脚本不存在是“跳过”而不是成功，也不能覆盖成“部署成功”
                host.Status = "部署完成(脚本缺失)";
                host.DetailedLog += $"[提示] 未找到业务脚本：{string.Join(" / ", businessScripts)}\n";
                host.Progress = 100;
                return;
            }

            if (businessResult != ScriptRunResult.Success)
            {
                host.Status = businessResult == ScriptRunResult.TimedOut
                    ? "业务脚本执行超时"
                    : "业务脚本执行失败";
                host.Progress = 100;
                return;
            }
        }

        // ★ 2026-11-20：安装后健康检查。"install.sh 退出 0"不等于"服务起来了"——
        //   目录为空 / 服务 inactive / 端口没监听 / 健康地址 4xx，都按未通过处理，不写"部署成功"。
        if (cfg.PostcheckEnabled)
        {
            host.Status = "安装后健康检查";
            var postcheck = await DeployHealthCheck.PostcheckAsync(
                ssh, host, cfg, remoteDir, cancellationToken,
                cfg.HealthRetryCount, cfg.HealthRetryIntervalSeconds,
                msg => host.DetailedLog += msg + "\n");
            host.DetailedLog += "\n[健康检查]\n" + postcheck.ToLog() + "\n";

            if (postcheck.HasBlockingFailure)
            {
                host.Status = "部署完成(健康检查未通过)";
                host.Progress = 100;
                host.DetailedLog += "[健康检查] 有检查项未通过，服务可能未正常启动，请按上面明细排查。\n";
                return;
            }
        }

        // 5. 最终状态设置
        host.Status = "部署成功";
        host.Progress = 100;
    }

    /// <summary>
    /// 独立清理任务：清理旧安装包和目录
    /// </summary>
    public async Task<bool> ManualCleanupTaskAsync(HostTarget host, CancellationToken cancellationToken = default)
    {
        if (host == null) return false;

        bool semaphoreAcquired = false;
        // ★ 2026-11-21 多用户仲裁：同一台主机同一时刻只允许一个会话操作（部署/清理/回滚互相排斥）
        Core.Services.ResourceLease? hostLease = null;
        try
        {
            await _semaphore.WaitAsync(cancellationToken);
            semaphoreAcquired = true;
            cancellationToken.ThrowIfCancellationRequested();

            if (!TryAcquireHost(host, "清理", out hostLease))
                return false;

            var cfg = _storageService.ConfigModel.DeployConfig;
            string targetPath = RemotePathHelper.Normalize(cfg.InstallPath);
            AssertSafeCleanupTarget(targetPath);

            host.IsProcessing = true;
            host.Progress = 0;
            host.Status = "正在连接...";

            using var ssh = CreateSshClient(host, cancellationToken);
            await Task.Run(() => ssh.Connect(), cancellationToken);

            using var disconnectRegistration = cancellationToken.Register(() =>
            {
                try { ssh.Disconnect(); } catch { /* ignore */ }
            });

            // ★ 2026-11-20：清理是 rm -rf 一级子目录，不可逆；开了 PreInstallBackup 就先留一份快照
            if (cfg.PreInstallBackup)
                await BackupInstallDirAsync(ssh, host, targetPath, "清理前", cancellationToken);

            host.Status = "正在清理旧文件...";
            host.DetailedLog += $"\n[手动清理] {DateTime.Now:HH:mm:ss} >>> 目标路径: {targetPath}\n";

            bool success = await CleanupRemoteHostFilesAsync(ssh, host, targetPath, cancellationToken);

            if (success)
            {
                host.Status = "清理完成";
                host.Progress = 100;
                host.DetailedLog += "[成功] 清理任务结束\n";
            }
            else
            {
                host.Status = "清理失败";
                host.DetailedLog += "[失败] 清理任务未完成\n";
            }

            return success;
        }
        catch (OperationCanceledException)
        {
            host.Status = "已取消";
            host.DetailedLog += "\n[系统] 清理任务已被用户取消。\n";
            return false;
        }
        catch (Exception ex)
        {
            host.Status = "清理失败";
            host.DetailedLog += $"\n[错误] {ex.Message}\n";
            return false;
        }
        finally
        {
            host.IsProcessing = false;
            if (semaphoreAcquired)
                _semaphore.Release();
            hostLease?.Dispose();
        }
    }

    /// <summary>
    /// 清理远程主机旧的安装包和解压文件夹，保留脚本和配置
    /// </summary>
    private async Task<bool> CleanupRemoteHostFilesAsync(
        SshClient ssh,
        HostTarget host,
        string targetPath,
        CancellationToken cancellationToken)
    {
        host.DetailedLog += $"\n[系统] {DateTime.Now:HH:mm:ss} >>> 正在清理所有历史安装包及解压文件夹，保留脚本和配置...\n";

        try
        {
            string targetPathQuoted = RemotePathHelper.ShellQuote(targetPath);

            using var stream = ssh.CreateShellStream("xterm", 200, 24, 800, 600, 8192);
            var writer = new StreamWriter(stream) { AutoFlush = true };

            // 1. 定义压缩包匹配规则
            string fileExtensions = "\\( -name \"*.tar.gz\" -o -name \"*.tar.xz\" -o -name \"*.zip\" -o -name \"*.tar\" \\)";

            /* 
             * 指令逻辑：
             * A. 查找所有匹配后缀的文件并直接删除 (-delete)
             * B. 查找所有一级子目录并强制删除 (rm -rf)，mindepth 1 确保不删当前目录本身
             */
            string cleanupFilesCmd = $"find . -maxdepth 1 -type f {fileExtensions} -delete";
            string cleanupDirsCmd = "find . -maxdepth 1 -mindepth 1 -type d -exec rm -rf {} +";

            string nonce = Guid.NewGuid().ToString("N")[..8];
            string doneMarker = $"###TS_CLEAN_DONE_{nonce}:";

            // stty -echo 防止命令本身回显；即使回显，标记后面要求数字，也不会被误判
            writer.WriteLine("stty -echo 2>/dev/null || true");
            await Task.Delay(60, cancellationToken);
            writer.WriteLine($"cd {targetPathQuoted} && {cleanupFilesCmd} && {cleanupDirsCmd}; printf '{doneMarker}%d###\\n' \"$?\"");

            StringBuilder fullOutput = new StringBuilder();
            bool isFinished = false;
            bool isSuccess = false;
            DateTime lastDataTime = DateTime.Now;
            TimeSpan maxIdleTime = TimeSpan.FromSeconds(30);

            while (ssh.IsConnected && !isFinished)
            {
                cancellationToken.ThrowIfCancellationRequested();

                if (DateTime.Now - lastDataTime > maxIdleTime)
                {
                    host.DetailedLog += "\n[提示] 清理任务超时，已停止等待。\n";
                    host.Status = "清理超时";
                    return false;
                }

                if (stream.DataAvailable)
                {
                    string data = stream.Read();
                    host.DetailedLog += data;
                    fullOutput.Append(data);
                    lastDataTime = DateTime.Now;

                    string full = fullOutput.ToString();
                    Match match = Regex.Match(full, Regex.Escape(doneMarker) + @"(?<code>\d+)###");
                    if (match.Success)
                    {
                        isSuccess = match.Groups["code"].Value == "0";
                        isFinished = true;
                    }
                }

                await Task.Delay(50, cancellationToken);
            }

            if (!isFinished)
                host.DetailedLog += "\n[警告] SSH 连接在清理完成前断开。\n";

            if (isSuccess)
                host.DetailedLog += "[完成] 所有安装包及解压目录已清理，仅保留脚本和配置文件。\n";

            return isSuccess;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            host.DetailedLog += $"\n[错误] 清理过程中出现异常: {ex.Message}\n";
            return false;
        }
    }

    // ══════════════════════════════════════════════════════════════
    // 回滚（2026-11-20）
    // ══════════════════════════════════════════════════════════════

    /// <summary>安装目录的父目录（POSIX 语义；C# 的 Path.GetDirectoryName 在 Linux 路径上不可靠）。</summary>
    public static string PosixParent(string path)
    {
        var p = (path ?? "").TrimEnd('/');
        var i = p.LastIndexOf('/');
        return i > 0 ? p[..i] : "/";
    }

    /// <summary>枚举安装目录旁的快照（按 mtime 倒序）。不抛异常，读不到就是空列表。</summary>
    private static List<RemoteBackupInfo> ListBackupFiles(SshClient ssh, string installPath)
    {
        var list = new List<RemoteBackupInfo>();
        try
        {
            var parent = PosixParent(installPath);
            var ls = ssh.RunCommand($"ls -1t {RemotePathHelper.ShellQuote(parent)}/ts-backup-*.tar.gz 2>/dev/null");
            foreach (var raw in ls.Result.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                if (!raw.EndsWith(".tar.gz", StringComparison.OrdinalIgnoreCase)) continue;

                var stat = ssh.RunCommand($"stat -c '%s %Y' {RemotePathHelper.ShellQuote(raw)} 2>/dev/null");
                var parts = stat.Result.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
                long size = parts.Length > 0 && long.TryParse(parts[0], out var sz) ? sz / 1024 : 0;
                DateTime mtime = parts.Length > 1 && long.TryParse(parts[1], out var epoch)
                    ? DateTimeOffset.FromUnixTimeSeconds(epoch).LocalDateTime
                    : DateTime.MinValue;

                list.Add(new RemoteBackupInfo
                {
                    Path = raw,
                    FileName = raw[(raw.LastIndexOf('/') + 1)..],
                    SizeKb = size,
                    ModifiedLocal = mtime,
                });
            }
        }
        catch (Exception ex)
        {
            // 读不到就返回空；调用方会给出"没有可回滚的快照"
            _ = ex;
        }
        return list;
    }

    public async Task<List<RemoteBackupInfo>> ListBackupsAsync(HostTarget host, CancellationToken cancellationToken = default)
    {
        if (host == null) return new List<RemoteBackupInfo>();

        var cfg = _storageService.ConfigModel.DeployConfig;
        var installPath = RemotePathHelper.Normalize(cfg.InstallPath);

        using var ssh = CreateSshClient(host, cancellationToken);
        await Task.Run(() => ssh.Connect(), cancellationToken).ConfigureAwait(false);

        var list = await Task.Run(() => ListBackupFiles(ssh, installPath), cancellationToken).ConfigureAwait(false);

        // 顺手写回主机对象，界面/工具都能直接用
        host.Backups.Clear();
        foreach (var b in list) host.Backups.Add(b);

        return list;
    }

    public async Task<bool> RollbackAsync(HostTarget host, string? backupPath = null, CancellationToken cancellationToken = default)
    {
        if (host == null) return false;

        var cfg = _storageService.ConfigModel.DeployConfig;
        var installPath = RemotePathHelper.Normalize(cfg.InstallPath);
        AssertSafeCleanupTarget(installPath);

        bool semaphoreAcquired = false;
        // ★ 2026-11-21 多用户仲裁：同一台主机同一时刻只允许一个会话操作（部署/清理/回滚互相排斥）
        Core.Services.ResourceLease? hostLease = null;
        try
        {
            await _semaphore.WaitAsync(cancellationToken).ConfigureAwait(false);
            semaphoreAcquired = true;

            if (!TryAcquireHost(host, "回滚", out hostLease))
                return false;

            host.IsProcessing = true;
            host.Progress = 0;
            host.Status = "正在连接...";
            host.DetailedLog += $"\n[回滚] {DateTime.Now:HH:mm:ss} 目标目录 {installPath}\n";

            using var ssh = CreateSshClient(host, cancellationToken);
            await Task.Run(() => ssh.Connect(), cancellationToken).ConfigureAwait(false);

            // 1) 选快照
            var backups = ListBackupFiles(ssh, installPath);
            host.Backups.Clear();
            foreach (var b in backups) host.Backups.Add(b);

            if (backups.Count == 0)
            {
                host.Status = "没有可回滚的快照";
                host.DetailedLog += "[回滚] 安装目录旁没有 ts-backup-*.tar.gz（可能未开启安装前快照）\n";
                host.Progress = 100;
                return false;
            }

            var target = string.IsNullOrWhiteSpace(backupPath)
                ? backups[0].Path
                : backups.FirstOrDefault(b => string.Equals(b.Path, backupPath, StringComparison.Ordinal))?.Path
                  ?? backups.FirstOrDefault(b => string.Equals(b.FileName, backupPath, StringComparison.OrdinalIgnoreCase))?.Path;

            if (string.IsNullOrEmpty(target))
            {
                host.Status = "指定的快照不存在";
                host.DetailedLog += $"[回滚] 快照不在列表里：{backupPath}\n";
                host.Progress = 100;
                return false;
            }

            host.DetailedLog += $"[回滚] 使用快照：{target}\n";

            // 2) 停服务（不停就解压，运行中的程序可能一边被覆盖一边写文件）
            var services = DeployHealthCheck.ParseCsv(cfg.HealthCheckServices);
            bool stopServices = cfg.RollbackStopServices && services.Count > 0;
            if (stopServices)
            {
                host.Status = "停止服务";
                foreach (var s in services)
                {
                    var r = ssh.RunCommand($"systemctl stop {RemotePathHelper.ShellQuote(s)} >/dev/null 2>&1; echo rc=$?");
                    host.DetailedLog += $"[回滚] 停止 {s}：{(r.Result.Trim().Contains("rc=0") ? "OK" : "失败/未安装")}\n";
                }
            }

            // 3) 回滚前再快照一次 —— 否则"回滚错了"就没法回到回滚前
            host.Status = "回滚前快照";
            await BackupInstallDirAsync(ssh, host, installPath, "回滚前", cancellationToken).ConfigureAwait(false);

            // 4) 解压覆盖
            host.Status = "正在回滚";
            var mkdir = ssh.RunCommand($"mkdir -p -- {RemotePathHelper.ShellQuote(installPath)}");
            if (mkdir.ExitStatus != 0)
                throw new InvalidOperationException($"无法创建目标目录：{mkdir.Error.Trim()}");

            var extractCmd = ssh.CreateCommand(
                $"tar -xzf {RemotePathHelper.ShellQuote(target)} -C {RemotePathHelper.ShellQuote(installPath)} 2>&1");
            extractCmd.CommandTimeout = TimeSpan.FromMinutes(20);
            var extractOut = await Task.Run(() => extractCmd.Execute(), cancellationToken).ConfigureAwait(false);
            var extractExit = extractCmd.ExitStatus ?? -1;

            if (extractExit != 0)
            {
                host.Status = "回滚失败(解压出错)";
                host.DetailedLog += $"[回滚] 解压失败：{(extractCmd.Error + extractOut).Trim()}\n";
                host.Progress = 100;
                return false;
            }

            host.DetailedLog += "[回滚] 已解压覆盖（注意：回滚后才多出来的新文件不会被删除）\n";

            // 5) 起服务
            if (stopServices)
            {
                host.Status = "启动服务";
                foreach (var s in services)
                {
                    var r = ssh.RunCommand($"systemctl start {RemotePathHelper.ShellQuote(s)} >/dev/null 2>&1; echo rc=$?");
                    host.DetailedLog += $"[回滚] 启动 {s}：{(r.Result.Trim().Contains("rc=0") ? "OK" : "失败")}\n";
                }
            }

            // 6) 健康检查（带重试）
            if (cfg.PostcheckEnabled)
            {
                host.Status = "回滚后健康检查";
                var post = await DeployHealthCheck.PostcheckAsync(
                    ssh, host, cfg, installPath, cancellationToken,
                    cfg.HealthRetryCount, cfg.HealthRetryIntervalSeconds,
                    msg => host.DetailedLog += msg + "\n").ConfigureAwait(false);

                host.DetailedLog += "\n[回滚后健康检查]\n" + post.ToLog() + "\n";

                if (post.HasBlockingFailure)
                {
                    host.Status = "回滚完成(健康检查未通过)";
                    host.Progress = 100;
                    return false;
                }
            }

            host.Status = "回滚成功";
            host.Progress = 100;
            return true;
        }
        catch (OperationCanceledException)
        {
            host.Status = "已取消";
            host.DetailedLog += "\n[系统] 回滚已被取消。\n";
            return false;
        }
        catch (Exception ex)
        {
            host.Status = "回滚失败";
            host.DetailedLog += $"\n[错误] 回滚失败：{ex.Message}\n";
            return false;
        }
        finally
        {
            host.IsProcessing = false;
            if (semaphoreAcquired) _semaphore.Release();
            hostLease?.Dispose();
        }
    }

    /// <summary>
    /// 给当前安装目录做一份 tar 快照（2026-11-20）。
    /// <para>失败只告警、不阻断：备份是保险，不能因为备份失败连部署都不做。
    /// 磁盘剩余 < 目录大小 ×1.2 时直接跳过，避免把机器写满后连安装都跑不了。</para>
    /// </summary>
    private async Task BackupInstallDirAsync(
        SshClient ssh, HostTarget host, string installPath, string reason, CancellationToken cancellationToken)
    {
        try
        {
            var quoted = RemotePathHelper.ShellQuote(installPath);
            var probe = ssh.RunCommand(
                $"if [ -d {quoted} ] && [ -n \"$(ls -A {quoted} 2>/dev/null)\" ]; then echo TS_DIR_YES; else echo TS_DIR_NO; fi");

            if (!probe.Result.Contains("TS_DIR_YES"))
            {
                host.DetailedLog += $"[备份] 安装目录不存在或为空，跳过{reason}快照\n";
                return;
            }

            var du = ssh.RunCommand($"du -sk {quoted} 2>/dev/null | awk '{{print $1}}'");
            long needKb = long.TryParse(du.Result.Trim(), out var kb) ? kb : 0;
            var df = ssh.RunCommand($"df -k {quoted} 2>/dev/null | awk 'NR==2 {{print $4}}'");
            long freeKb = long.TryParse(df.Result.Trim(), out var fk) ? fk : 0;

            if (needKb > 0 && freeKb > 0 && freeKb < needKb * 12 / 10)
            {
                host.DetailedLog += $"[备份] ⚠ 磁盘空间不足（目录 {needKb / 1024}MB，可用 {freeKb / 1024}MB），跳过{reason}快照\n";
                return;
            }

            var stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss");
            var backupPath = $"{installPath.TrimEnd('/')}/../ts-backup-{stamp}.tar.gz";
            var cmd = $"tar -czf {RemotePathHelper.ShellQuote(backupPath)} "
                    + "--exclude='*.tar.gz' --exclude='*.tar.xz' --exclude='*.zip' --exclude='*.tar' "
                    + $"-C {quoted} . 2>&1";

            host.Status = $"{reason}备份中";
            // SSH.NET 的 RunCommand 没有超时重载，必须走 CreateCommand + CommandTimeout
            var tarCommand = ssh.CreateCommand(cmd);
            tarCommand.CommandTimeout = TimeSpan.FromMinutes(10);
            var output = await Task.Run(() => tarCommand.Execute(), cancellationToken).ConfigureAwait(false);
            var exitStatus = tarCommand.ExitStatus;
            var stderr = tarCommand.Error;

            if (exitStatus == 0)
                host.DetailedLog += $"[备份] 已创建{reason}快照：{backupPath}（源目录约 {needKb / 1024}MB）\n";
            else
                host.DetailedLog += $"[备份] ⚠ {reason}快照失败（不阻断部署）：{(stderr + output).Trim()}\n";
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            host.DetailedLog += $"[备份] ⚠ {reason}快照异常（不阻断部署）：{ex.Message}\n";
        }
    }

    private async Task<ScriptRunResult> RunScriptWithLogsAsync(
        SshClient ssh,
        HostTarget host,
        string scriptName,
        string targetPath,
        DeployConfig cfg,
        CancellationToken cancellationToken)
    {
        if (!RemotePathHelper.IsSafeScriptName(scriptName))
            throw new ArgumentException($"非法脚本名：{scriptName}", nameof(scriptName));

        string targetPathQuoted = RemotePathHelper.ShellQuote(targetPath);
        string scriptRemotePath = targetPath.TrimEnd('/') + "/" + scriptName;

        // RunCommand 不会回显命令，先做存在性判断：脚本缺失必须返回“缺失”，不能当成成功
        var existsCheck = ssh.RunCommand(
            $"test -f {RemotePathHelper.ShellQuote(scriptRemotePath)} && echo TS_SCRIPT_YES || echo TS_SCRIPT_NO");

        if (existsCheck.ExitStatus != 0 || !existsCheck.Result.Contains("TS_SCRIPT_YES"))
        {
            host.DetailedLog += $"\n[提示] 脚本 {scriptName} 不存在，已跳过。\n";
            return ScriptRunResult.NotFound;
        }

        host.DetailedLog += $"\n[系统] {DateTime.Now:HH:mm:ss} >>> 进入目录并启动脚本: {scriptName}\n";

        try
        {
            using var stream = ssh.CreateShellStream("xterm", 200, 24, 800, 600, 8192);
            var writer = new StreamWriter(stream) { AutoFlush = true };

            string nonce = Guid.NewGuid().ToString("N")[..8];
            string doneMarker = $"###TS_EXIT_{nonce}:";
            string scriptQuoted = RemotePathHelper.ShellQuoteToken(scriptName);

            // stty -echo：命令本身不进入输出，避免标记文本被误认成脚本输出
            writer.WriteLine("stty -echo 2>/dev/null || true");
            await Task.Delay(60, cancellationToken);

            // chmod 失败时 && 会短路；printf 始终输出退出码
            writer.WriteLine(
                $"cd {targetPathQuoted} && chmod +x {scriptQuoted} && ./{scriptName}; "
                + $"printf '{doneMarker}%d###\\n' \"$?\"");

            StringBuilder fullOutput = new StringBuilder();
            StringBuilder pendingLine = new StringBuilder();
            bool isFinished = false;
            bool isSuccess = false;
            int passwordPrompts = 0;   // ★ 连续询问密码的次数（用于判"密码错"，而不是傻等超时）

            DateTime lastDataTime = DateTime.Now;
            // ★ 2026-11-20：数据库初始化阶段可能长时间无输出，3 分钟太短；
            //   改成可配（默认 5 分钟），避免"装到一半被判超时"。
            TimeSpan maxIdleTime = TimeSpan.FromMinutes(Math.Clamp(cfg.ScriptIdleTimeoutMinutes, 1, 60));

            while (ssh.IsConnected && !isFinished)
            {
                cancellationToken.ThrowIfCancellationRequested();

                if (DateTime.Now - lastDataTime > maxIdleTime)
                {
                    host.DetailedLog += "\n[严重错误] 脚本长时间无输出，已停止等待。\n"
                                     + "[提醒] 远程脚本可能仍在运行（SSH 断开不一定杀掉子进程），"
                                     + "请登机检查 ps 与安装目录后再重试。\n";
                    host.Status = "脚本超时卡死";
                    return ScriptRunResult.TimedOut;
                }

                if (stream.DataAvailable)
                {
                    string data = stream.Read();
                    host.DetailedLog += data;
                    fullOutput.Append(data);
                    lastDataTime = DateTime.Now;

                    // === 维护 pendingLine：只保留最后一个 \n 之后的内容 ===
                    pendingLine.Append(data);
                    string pendingStr = pendingLine.ToString();
                    int lastNewline = pendingStr.LastIndexOf('\n');
                    if (lastNewline >= 0)
                    {
                        pendingLine.Clear();
                        pendingLine.Append(pendingStr.Substring(lastNewline + 1));
                    }

                    // === 全局状态检测（用 fullOutput） ===
                    string full = fullOutput.ToString();
                    Match match = Regex.Match(full, Regex.Escape(doneMarker) + @"(?<code>\d+)###");
                    if (match.Success)
                    {
                        isSuccess = match.Groups["code"].Value == "0";
                        isFinished = true;
                        continue;
                    }

                    // === 交互应答（只用 pendingLine，即当前光标行） ===
                    // ★ 2026-11-20：规则抽到 InstallInteraction（可单测）。识别不了就答 n 并判失败，
                    //   不再出现"答 n 但脚本 exit 0 ⇒ 显示部署成功"。
                    string currentLine = pendingLine.ToString();
                    if (currentLine.Length < 5)
                    {
                        await Task.Delay(50, cancellationToken);
                        continue;
                    }

                    var decision = InstallInteraction.Decide(
                        currentLine, cfg.AutoBackup, cfg.OldConfig, cfg.DbPassword, passwordPrompts);

                    if (decision.Kind == InstallInteraction.Kind.None)
                    {
                        await Task.Delay(50, cancellationToken);
                        continue;
                    }

                    if (decision.Kind == InstallInteraction.Kind.Password)
                        passwordPrompts++;

                    if (!string.IsNullOrEmpty(decision.Log))
                        host.DetailedLog += $"\n[自动应答] {decision.Log}\n";

                    if (!string.IsNullOrEmpty(decision.Answer))
                    {
                        writer.Write(decision.Answer + "\n");
                        writer.Flush();
                    }

                    if (!string.IsNullOrEmpty(decision.FailReason))
                    {
                        host.DetailedLog += $"\n[失败] {decision.FailReason}\n";
                        host.Status = "需要人工处理";
                        return ScriptRunResult.Failed;
                    }

                    pendingLine.Clear();
                    await Task.Delay(200, cancellationToken);
                }

                await Task.Delay(50, cancellationToken);
            }

            if (!isFinished)
                host.DetailedLog += $"\n[警告] SSH 连接在脚本 {scriptName} 退出前断开。\n";

            return isFinished && isSuccess
                ? ScriptRunResult.Success
                : ScriptRunResult.Failed;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            host.DetailedLog += $"\n[异常] {ex.Message}\n";
            return ScriptRunResult.Failed;
        }
    }

    /// <summary>
    /// 建 SSH 客户端（含主机密钥校验）。★ 2026-11-17：改 internal static，让
    /// <see cref="HostShellService"/> 复用同一条"读指纹 + 校验 + 记日志"的路 ——
    /// 再写一份就等于把 known_hosts 校验分叉成两套。
    /// </summary>
    internal static SshClient CreateSshClient(HostTarget host, CancellationToken cancellationToken)
    {
        int port = host.Port > 0 ? host.Port : 22;

        // ★ 2026-11-17：认证方式改成"私钥优先（免密）+ 密码兜底"，装配逻辑集中在 SshAuthMethods。
        //   原来是写死的 PasswordAuthenticationMethod —— 配好免密的主机连不上，而且
        //   HostTarget.Password 有个硬编码默认值，失败时报错也指不到真正原因。
        var authMethods = SshAuthMethods.Build(host, msg =>
        {
            host.DetailedLog += msg + "\n";
            LogService.Instance.AddLog("Ssh", msg, "info");
        });

        var connectionInfo = new ConnectionInfo(
            host.Ip,
            port,
            host.User,
            authMethods.ToArray())
        {
            Timeout = TimeSpan.FromSeconds(15)
        };

        var ssh = new SshClient(connectionInfo);
        SshKnownHostsStore.Attach(
            ssh,
            GetHostKeyId(host),
            host.HostKeyFingerprint,
            msg =>
            {
                host.DetailedLog += msg + "\n";
                LogService.Instance.AddLog("Deploy", msg, "warning");
            });

        return ssh;
    }

    private static string GetHostKeyId(HostTarget host)
        => $"{host.User}@{host.Ip}:{(host.Port > 0 ? host.Port : 22)}";

    private static void AssertSafeCleanupTarget(string targetPath)
    {
        if (targetPath == "/")
            throw new InvalidOperationException("拒绝清理根目录 '/'，请先把安装目录配置为具体子目录。");

        if (targetPath.Split('/', StringSplitOptions.RemoveEmptyEntries).Length < 2)
            throw new InvalidOperationException($"安装目录 {targetPath} 层级过浅，拒绝执行清理。");
    }

}


public interface IFtpService
{
    Task<bool> TestConnectionAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// 列出仓库目录。根目录直接文件全部返回；子目录只返回升级包/脚本类文件（附带相对目录）。
    /// </summary>
    Task<List<PackageModel>> GetPackageListAsync(CancellationToken cancellationToken = default);

    Task DownloadFileAsync(
        string remotePath,
        string localPath,
        IProgress<double>? progressProvider = null,
        CancellationToken cancellationToken = default);
}

public class FtpService : IFtpService
{
    private const int MaxScanDepth = 6;
    private const int MaxScannedEntries = 3000;

    private readonly IStorageService _storageService;

    public FtpService(IStorageService storageService)
    {
        _storageService = storageService;
    }

    private ConnectionInfo GetConnectionInfo()
    {
        var cfg = _storageService.ConfigModel.DeployConfig;

        if (string.IsNullOrWhiteSpace(cfg.Host))
            throw new InvalidOperationException("未配置仓库服务器地址。");

        int port = cfg.Port > 0 ? cfg.Port : 22;

        return new ConnectionInfo(cfg.Host, port, cfg.User,
            new PasswordAuthenticationMethod(cfg.User, cfg.Password))
        {
            Timeout = TimeSpan.FromSeconds(10)
        };
    }

    private SftpClient CreateClient(DeployConfig cfg)
    {
        int port = cfg.Port > 0 ? cfg.Port : 22;

        var client = new SftpClient(GetConnectionInfo())
        {
            OperationTimeout = TimeSpan.FromMinutes(10)
        };

        SshKnownHostsStore.Attach(
            client,
            $"{cfg.User}@{cfg.Host}:{port}",
            cfg.SshHostKeyFingerprint,
            msg => LogService.Instance.AddLog("SFTP", msg,
                msg.Contains("失败", StringComparison.Ordinal) ? "error" : "warning"));

        return client;
    }

    public async Task<bool> TestConnectionAsync(CancellationToken cancellationToken = default)
    {
        return await Task.Run(() =>
        {
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                var cfg = _storageService.ConfigModel.DeployConfig;

                using var client = CreateClient(cfg);
                client.Connect();
                bool ok = client.IsConnected;
                client.Disconnect();
                LogService.Instance.AddLog("SFTP", "连接成功", "success");
                return ok;
            }
            catch (OperationCanceledException)
            {
                return false;
            }
            catch (Exception ex)
            {
                LogService.Instance.AddLog("SFTP", $"连接失败: {ex.Message}", "error");
                return false;
            }
        }, cancellationToken);
    }

    public async Task<List<PackageModel>> GetPackageListAsync(CancellationToken cancellationToken = default)
    {
        return await Task.Run(() =>
        {
            var cfg = _storageService.ConfigModel.DeployConfig;
            var list = new List<PackageModel>();
            int scannedEntries = 0;
            bool truncated = false;

            try
            {
                string root = RemotePathHelper.Normalize(cfg.RemotePath);
                cancellationToken.ThrowIfCancellationRequested();

                using var client = CreateClient(cfg);
                client.Connect();

                if (!client.Exists(root))
                    throw new DirectoryNotFoundException($"远程目录不存在：{root}");

                var rootAttributes = client.GetAttributes(root);
                if (!rootAttributes.IsDirectory)
                    throw new InvalidOperationException($"远程路径不是目录：{root}");

                // 仓库根目录按版本分了 40+ 个子目录，全量递归要扫几分钟（很容易被取消）。
                // 用户只需要最新版：先定位版本号最大的目录，只递归它；没有版本目录时才回退全量扫描。
                var rootEntries = client.ListDirectory(root).ToList();
                var (latestDirectory, latestVersion) = FindLatestVersionDirectory(rootEntries);

                if (latestDirectory is not null)
                {
                    LogService.Instance.AddLog(
                        "SFTP",
                        $"仓库最新版本目录：{latestDirectory.Name}（版本 {latestVersion}），只扫描该目录",
                        "info");

                    ScanDirectory(
                        client, root, latestDirectory.FullName, latestDirectory.Name, 0,
                        list, ref scannedEntries, ref truncated, cancellationToken);

                    // 根目录下也可能直接放着安装包/脚本，一并保留
                    foreach (var entry in rootEntries)
                    {
                        if (entry.IsDirectory || entry.IsSymbolicLink || entry.Name.StartsWith('.')) continue;
                        if (!RemotePathHelper.IsInstallerCandidate(entry.Name)) continue;

                        list.Add(new PackageModel
                        {
                            FileName = entry.Name,
                            FullPath = entry.FullName,
                            RelativeDirectory = string.Empty,
                            Size = entry.Attributes.Size,
                            Modified = entry.Attributes.LastWriteTimeUtc
                        });
                    }
                }
                else
                {
                    // 没有版本目录（比如用户把仓库路径直接指到某个版本目录）：保持原行为全量递归
                    ScanDirectory(
                        client, root, root, string.Empty, 0,
                        list, ref scannedEntries, ref truncated, cancellationToken);
                }

                client.Disconnect();

                LogService.Instance.AddLog("SFTP", $"成功获取文件数: {list.Count}（目录 {root}，含子目录）", "success");
                if (truncated)
                {
                    LogService.Instance.AddLog(
                        "SFTP",
                        $"目录扫描达到上限（{MaxScannedEntries} 项），只显示了前 {list.Count} 个候选文件。请改用更具体的仓库路径。",
                        "warning");
                }
            }
            catch (OperationCanceledException)
            {
                // 正常取消（切换数据源 / 重复刷新 / 关闭页面），交给上层保留原列表
                throw;
            }
            catch (Exception ex)
            {
                // 不能再吞掉异常只返回空列表，否则界面会显示“0 个包”而看不到失败原因
                LogService.Instance.AddLog("SFTP", $"获取列表失败: {ex.Message}", "error");
                throw;
            }

            return list
                .OrderBy(p => p.RelativeDirectory, StringComparer.OrdinalIgnoreCase)
                .ThenBy(p => p.FileName, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }, cancellationToken);
    }

    /// <summary>
    /// 从仓库根目录里挑出“版本号最大”的子目录（同版本取修改时间最新、名称更短者）。
    /// 名称里解析不出有效版本（如 docx、linux 这类普通目录）时忽略；一个都没有返回 null。
    /// </summary>
    private static (ISftpFile? Directory, string? Version) FindLatestVersionDirectory(
        IEnumerable<ISftpFile> rootEntries)
    {
        var directories = rootEntries
            .Where(e => e.IsDirectory && !e.IsSymbolicLink && !e.Name.StartsWith('.'))
            .ToList();

        string? latestName = RemotePathHelper.SelectLatestVersionDirectoryName(
            directories.Select(e => (e.Name, e.Attributes.LastWriteTimeUtc)));

        if (latestName is null)
            return (null, null);

        var latest = directories.First(e => string.Equals(e.Name, latestName, StringComparison.Ordinal));
        return (latest, RemotePathHelper.ExtractVersionText(latest.Name, null));
    }

    private static void ScanDirectory(
        SftpClient client,
        string root,
        string directory,
        string relativeDirectory,
        int depth,
        List<PackageModel> list,
        ref int scannedEntries,
        ref bool truncated,
        CancellationToken cancellationToken)
    {
        if (depth > MaxScanDepth || scannedEntries >= MaxScannedEntries)
        {
            truncated = true;
            return;
        }

        cancellationToken.ThrowIfCancellationRequested();

        IEnumerable<ISftpFile> entries;
        try
        {
            entries = client.ListDirectory(directory);
        }
        catch (Exception ex)
        {
            LogService.Instance.AddLog("SFTP", $"读取子目录失败（已跳过）：{directory}：{ex.Message}", "warning");
            return;
        }

        foreach (var entry in entries)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (entry.Name.StartsWith('.')) continue;

            if (++scannedEntries > MaxScannedEntries)
            {
                truncated = true;
                return;
            }

            if (entry.IsDirectory)
            {
                // 不跟随符号链接，避免目录环 / 重复扫描
                if (entry.IsSymbolicLink) continue;

                if (depth >= MaxScanDepth)
                {
                    truncated = true;
                    continue;
                }

                string childRelative = relativeDirectory.Length == 0
                    ? entry.Name
                    : $"{relativeDirectory}/{entry.Name}";

                ScanDirectory(
                    client, root, entry.FullName, childRelative, depth + 1,
                    list, ref scannedEntries, ref truncated, cancellationToken);
                continue;
            }

            // 根目录的直接文件保持原行为全部显示；更深层只显示升级包/脚本类文件
            if (depth > 0 && !RemotePathHelper.IsInstallerCandidate(entry.Name))
                continue;

            list.Add(new PackageModel
            {
                FileName = entry.Name,
                FullPath = entry.FullName,
                RelativeDirectory = relativeDirectory,
                Size = entry.Attributes.Size,
                Modified = entry.Attributes.LastWriteTimeUtc
            });
        }
    }

    // 下载文件
    public async Task DownloadFileAsync(
        string remotePath,
        string localPath,
        IProgress<double>? progressProvider = null,
        CancellationToken cancellationToken = default)
    {
        string remote = RemotePathHelper.Normalize(remotePath);

        // 防御逻辑：如果 remotePath 包含盘符（如 C:），说明逻辑传错了
        if (remote.Contains(':'))
            throw new ArgumentException($"非法远程路径：{remotePath}", nameof(remotePath));

        Directory.CreateDirectory(Path.GetDirectoryName(localPath)!);

        await Task.Run(async () =>
        {
            var cfg = _storageService.ConfigModel.DeployConfig;
            using var client = CreateClient(cfg);
            client.Connect();

            try
            {
                var attributes = client.GetAttributes(remote);
                if (attributes.IsDirectory)
                    throw new InvalidOperationException($"远程路径是目录，不能下载：{remote}");

                using var fs = File.Create(localPath);

                IProgress<DownloadFileProgressReport>? progress = progressProvider == null
                    ? null
                    : new Progress<DownloadFileProgressReport>(report =>
                    {
                        double percent = attributes.Size <= 0
                            ? 0
                            : report.TotalBytesDownloaded / (double)attributes.Size * 100;
                        progressProvider.Report(Math.Clamp(percent, 0, 100));
                    });

                await client.DownloadFileAsync(remote, fs, progress, cancellationToken);
                fs.Flush();

                if (fs.Length != attributes.Size)
                    throw new IOException($"下载校验失败：期望 {attributes.Size} 字节，实际 {fs.Length} 字节");
            }
            catch
            {
                try { if (File.Exists(localPath)) File.Delete(localPath); } catch { /* ignore */ }
                throw;
            }
            finally
            {
                if (client.IsConnected) client.Disconnect();
            }
        }, cancellationToken);
    }
}
