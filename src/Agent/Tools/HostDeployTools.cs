using System.ComponentModel;
using System.Text;
using Core.Interfaces;
using Core.Models;
using ModelContextProtocol.Server;
using Tools.Services;

namespace Agent.Tools;

/// <summary>
/// 安装包部署工具（2026-11-20）。
///
/// <para><b>为什么加</b>：这条链路过去只在「部署」页由人点：选数据源 → 等它扫 SFTP → 勾包 →
/// 上传 → 执行。用户问"能不能自动从 FTP 拿对应（上下位机）的包然后安装"，agent 只能答"请你去界面上点"。
/// 现在把同一套服务（<see cref="FtpService"/> + <see cref="HostDeployService"/>）暴露成工具，
/// 过滤规则与界面**共用** <see cref="HostPackageFilter"/>，不存在两套判定。</para>
///
/// <para><b>安全</b>：部署是有副作用且不可逆的写操作 —— 执行前必须过一次审批弹窗；
/// 默认只下载**该主机类型匹配**的包（下位机不会拿到上位机专属包），
/// install.env 的 <c>SERVER_NAME</c> 在上传前改写成本机 IPv4。</para>
/// </summary>
public static class HostDeployTools
{
    private static IStorageService? _storage;

    public static void Init(IStorageService storage) => _storage = storage;

    private static string NotReady() => "错误: 部署服务未初始化（Agent 尚未启动完成）。";

    [McpServerTool]
    [Description("列出 SFTP 安装仓库里最新版本的安装包，并标出每个包适用的主机类型" +
                 "（上位机=发布端 Publish / 平台 Platform，下位机=采集端 Collect）。")]
    public static async Task<string> HostPackageList()
    {
        if (_storage is null) return NotReady();

        try
        {
            var ftp = new FtpService(_storage);
            var list = await ftp.GetPackageListAsync().ConfigureAwait(false);
            if (list.Count == 0)
                return "仓库里没有可用的安装包。请检查「部署」配置里的 RemotePath（SFTP 仓库路径）。";

            var sb = new StringBuilder();
            sb.AppendLine($"### 安装包（{list.Count} 个）");
            sb.AppendLine($"仓库：`{_storage.ConfigModel.DeployConfig.RemotePath}`");
            sb.AppendLine();
            sb.AppendLine("| 文件 | 版本 | 大小 | 上位机/平台 | 下位机 | 说明 |");
            sb.AppendLine("| :--- | :--- | :--- | :--- | :--- | :--- |");

            foreach (var p in list)
            {
                var up = HostPackageFilter.ClassifyByName(p.FileName, HostType.Publish);
                var down = HostPackageFilter.ClassifyByName(p.FileName, HostType.Collect);
                var version = RemotePathHelper.ExtractVersionText(p.RelativeDirectory, p.FileName) ?? "-";

                sb.AppendLine($"| {p.FileName} | {version} | {FormatSize(p.Size)} | "
                            + $"{Mark(up.Allowed)} | {Mark(down.Allowed)} | {Describe(up.Reason)} |");
            }

            sb.AppendLine();
            sb.AppendLine("> 判定口径：`richisland_up*` / `custom_config.ini` 仅上位机；`richisland_down*` / `richisland_dn*` 仅下位机；"
                        + "`radp` / `influxdb` / `gauss` 装上位机与平台；`dacq` 装上位机与下位机；`iotp` 全类型；"
                        + "`install.env` 还要看内容里的 `INSTALL_RADP=y/n`（上位机 y、下位机 n）。");
            return sb.ToString();
        }
        catch (Exception ex)
        {
            return $"错误: 读取安装包列表失败：{ex.Message}";
        }
    }

    [McpServerTool]
    [Description("从 SFTP 仓库自动挑包、下载、按主机类型过滤，然后部署到指定主机。" +
                 "上传前会把 install.env 的 SERVER_NAME 改写成本机 IPv4（dryRun=true 只列出计划，不部署）。")]
    public static async Task<string> HostDeployFromFtp(
        [Description("主机 IP 或设备名（先看 RemoteHostList）")] string host,
        [Description("只部署名字含这些关键字的包（逗号分隔），留空=该主机类型的全部匹配包")] string packages = "",
        [Description("只演练：列出将下载/上传的文件，不连主机、不部署")] bool dryRun = false)
    {
        if (_storage is null) return NotReady();
        if (string.IsNullOrWhiteSpace(host)) return "错误: host 不能为空。";

        var target = FindTarget(host);

        if (target is null)
            return $"错误: 找不到主机 [{host}]。先用 RemoteHostList 看有哪些可用主机。";

        var hostTypeLabel = target.Type switch
        {
            HostType.Publish => "上位机/发布端",
            HostType.Platform => "平台",
            _ => "下位机/采集端",
        };

        if (string.IsNullOrWhiteSpace(target.Ip))
            return $"错误: 主机 [{target.DeviceName}] 没有 IP。";

        var wanted = packages
            .Split([',', ';', ' '], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .ToList();

        var sb = new StringBuilder();
        var skipped = new List<string>();
        var cacheDir = Path.Combine(Path.GetTempPath(), "TestStudio-deploy",
                                    "cache-" + Guid.NewGuid().ToString("N")[..8]);

        try
        {
            var ftp = new FtpService(_storage);
            var all = await ftp.GetPackageListAsync().ConfigureAwait(false);
            if (all.Count == 0) return "仓库里没有可用的安装包（检查 RemotePath）。";

            var candidates = wanted.Count == 0
                ? all
                : all.Where(p => wanted.Any(w => p.FileName.Contains(w, StringComparison.OrdinalIgnoreCase))).ToList();

            if (candidates.Count == 0)
                return $"没有匹配 [{packages}] 的包。先用 HostPackageList 看仓库里有什么。";

            // 先按**文件名**筛掉不属于该主机类型的包，避免白下载几个 G
            var keep = new List<PackageModel>();
            foreach (var pkg in candidates)
            {
                var verdict = HostPackageFilter.ClassifyByName(pkg.FileName, target.Type);
                if (verdict.Allowed) keep.Add(pkg);
                else skipped.Add($"{pkg.FileName}（{verdict.Reason}）");
            }

            if (keep.Count == 0)
                return $"⛔ 没有适用于「{hostTypeLabel}」的包。\n被过滤：\n- {string.Join("\n- ", skipped)}";

            // 下载到临时缓存（不碰用户的本地目录）
            Directory.CreateDirectory(cacheDir);
            var localFiles = new List<string>();

            foreach (var pkg in keep)
            {
                var local = Path.Combine(cacheDir, Path.GetFileName(pkg.FileName));
                await ftp.DownloadFileAsync(pkg.FullPath, local).ConfigureAwait(false);

                // install.env 下载后按内容复核：文件名过关但 RADP 标志不符的，同样要拦
                if (string.Equals(Path.GetFileName(local), "install.env", StringComparison.OrdinalIgnoreCase))
                {
                    var match = HostPackageFilter.MatchInstallEnv(local, target.Type);
                    if (match == EnvHostMatch.Mismatch)
                    {
                        skipped.Add($"{pkg.FileName}（INSTALL_RADP 与 {hostTypeLabel} 不符）");
                        File.Delete(local);
                        continue;
                    }
                }

                localFiles.Add(local);
            }

            if (localFiles.Count == 0)
                return $"⛔ 过滤后没有可部署的文件。\n被过滤：\n- {string.Join("\n- ", skipped)}";

            sb.AppendLine($"### 部署计划：{target.DeviceName}（{target.Ip}，{hostTypeLabel}）");
            sb.AppendLine($"安装目录：`{RemotePathHelper.Normalize(_storage.ConfigModel.DeployConfig.InstallPath)}`");
            sb.AppendLine();
            sb.AppendLine("| 将上传 | 大小 |");
            sb.AppendLine("| :--- | :--- |");
            foreach (var f in localFiles)
                sb.AppendLine($"| {Path.GetFileName(f)} | {FormatSize(new FileInfo(f).Length)} |");

            if (skipped.Count > 0)
            {
                sb.AppendLine();
                sb.AppendLine("被过滤（不属于该主机类型）：");
                foreach (var s in skipped) sb.AppendLine($"- {s}");
            }

            // install.env 的改写预演（真实改写发生在上传阶段）
            var envFile = localFiles.FirstOrDefault(f =>
                string.Equals(Path.GetFileName(f), "install.env", StringComparison.OrdinalIgnoreCase));
            if (envFile != null)
            {
                var ip = InstallEnvRewriter.DetectLocalIPv4();
                sb.AppendLine();
                sb.AppendLine(ip == null
                    ? "> ⚠ 未取到本机 IPv4，install.env 的 SERVER_NAME 将保持原值"
                    : $"> install.env 的 SERVER_NAME 将改写为 `{ip}`（原文件不动，只改上传副本）");
            }

            if (dryRun)
            {
                sb.AppendLine();
                sb.AppendLine("（dryRun：未连接主机，未部署）");
                return sb.ToString();
            }

            // 副作用操作：先审批
            if (!RemoteHostTools.RequestApproval(new ToolApprovalPrompt
                {
                    ToolName = nameof(HostDeployFromFtp),
                    Headline = $"部署 {localFiles.Count} 个安装包到 {target.DeviceName}（{target.Ip}）",
                    Content = string.Join("\n", localFiles.Select(Path.GetFileName)),
                    IsCommand = true,
                    Language = "text",
                    Warning = $"将上传并执行 install.sh；类型：{hostTypeLabel}；安装目录 "
                            + RemotePathHelper.Normalize(_storage.ConfigModel.DeployConfig.InstallPath),
                }))
            {
                return "已取消：用户没有批准这次部署。\n不要换个写法反复重试；如需继续，请先向用户说明要装哪些包、装到哪台机器。";
            }

            var deploy = new HostDeployService(_storage);
            await deploy.ExecuteDeployAsync(target, localFiles).ConfigureAwait(false);

            sb.AppendLine();
            sb.AppendLine($"执行结果：{target.Status}（进度 {target.Progress}%）");

            var tail = (target.DetailedLog ?? "").Split('\n');
            sb.AppendLine();
            sb.AppendLine("```text");
            sb.AppendLine(string.Join("\n", tail.TakeLast(40)));
            sb.AppendLine("```");

            return sb.ToString();
        }
        catch (OperationCanceledException)
        {
            return "已取消：部署被中断。";
        }
        catch (Exception ex)
        {
            return $"部署失败：{ex.Message}\n" + (skipped.Count > 0 ? $"（已过滤：{string.Join("、", skipped)}）" : "");
        }
        finally
        {
            try { if (Directory.Exists(cacheDir)) Directory.Delete(cacheDir, true); } catch { }
        }
    }

    [McpServerTool]
    [Description("列出指定主机安装目录旁的历史快照（ts-backup-*.tar.gz，按时间倒序）。" +
                 "快照来自部署配置里的「安装前快照」开关。")]
    public static async Task<string> HostListBackups(
        [Description("主机 IP 或设备名（先看 RemoteHostList）")] string host)
    {
        if (_storage is null) return NotReady();
        if (string.IsNullOrWhiteSpace(host)) return "错误: host 不能为空。";

        var target = FindTarget(host);
        if (target is null) return $"错误: 找不到主机 [{host}]。先用 RemoteHostList 看有哪些可用主机。";

        try
        {
            var deploy = new HostDeployService(_storage);
            var list = await deploy.ListBackupsAsync(target).ConfigureAwait(false);

            if (list.Count == 0)
                return $"主机 {target.DeviceName}（{target.Ip}）没有快照。\n"
                     + "在部署页勾选「安装/清理前给当前目录做快照」后再部署一次即会产生。";

            var sb = new StringBuilder();
            sb.AppendLine($"### {target.DeviceName}（{target.Ip}）的快照（{list.Count} 个，新→旧）");
            sb.AppendLine("| 文件 | 大小 | 时间 |");
            sb.AppendLine("| :--- | :--- | :--- |");
            foreach (var b in list)
                sb.AppendLine($"| {b.FileName} | {b.SizeDisplay} | {b.ModifiedLocal:yyyy-MM-dd HH:mm} |");
            sb.AppendLine();
            sb.AppendLine("回滚：HostRollbackDeploy(host, backup) —— backup 留空表示最新一个。");
            return sb.ToString();
        }
        catch (Exception ex)
        {
            return $"错误: 读取快照失败：{ex.Message}";
        }
    }

    [McpServerTool]
    [Description("把主机回滚到指定快照（留空=最新一个）：停服务 → 回滚前再快照 → 解压覆盖 → 起服务 → 健康检查。需审批。")]
    public static async Task<string> HostRollbackDeploy(
        [Description("主机 IP 或设备名")] string host,
        [Description("快照文件名或完整路径；留空=最新一个（先用 HostListBackups 看）")] string backup = "")
    {
        if (_storage is null) return NotReady();
        if (string.IsNullOrWhiteSpace(host)) return "错误: host 不能为空。";

        var target = FindTarget(host);
        if (target is null) return $"错误: 找不到主机 [{host}]。先用 RemoteHostList 看有哪些可用主机。";

        var pick = string.IsNullOrWhiteSpace(backup) ? "最近一次快照" : backup;

        if (!RemoteHostTools.RequestApproval(new ToolApprovalPrompt
            {
                ToolName = nameof(HostRollbackDeploy),
                Headline = $"回滚 {target.DeviceName}（{target.Ip}）到 {pick}",
                Content = "流程：停服务 → 回滚前再快照 → tar 解压覆盖安装目录 → 起服务 → 健康检查",
                IsCommand = true,
                Language = "text",
                Warning = "会覆盖安装目录（回滚后才多出来的新文件不会被删除）；回滚前会自动再打一份快照。",
            }))
        {
            return "已取消：用户没有批准这次回滚。\n不要换个写法反复重试；如需继续，请先向用户说明要回滚到哪个快照。";
        }

        try
        {
            var deploy = new HostDeployService(_storage);
            var ok = await deploy.RollbackAsync(target, string.IsNullOrWhiteSpace(backup) ? null : backup)
                                     .ConfigureAwait(false);

            var sb = new StringBuilder();
            sb.AppendLine($"{(ok ? "✅" : "⚠")} 回滚结果：{target.Status}");
            sb.AppendLine();
            sb.AppendLine("```text");
            sb.AppendLine(string.Join("\n", (target.DetailedLog ?? "").Split('\n').TakeLast(40)));
            sb.AppendLine("```");
            return sb.ToString();
        }
        catch (Exception ex)
        {
            return $"回滚失败：{ex.Message}";
        }
    }

    private static HostTarget? FindTarget(string key)
        => _storage!.ConfigModel.HostTargets
               .FirstOrDefault(h => string.Equals(h.Ip?.Trim(), key.Trim(), StringComparison.OrdinalIgnoreCase))
           ?? _storage.ConfigModel.HostTargets
               .FirstOrDefault(h => string.Equals(h.DeviceName?.Trim(), key.Trim(), StringComparison.OrdinalIgnoreCase));

    private static string Mark(bool ok) => ok ? "✅" : "—";

    private static string Describe(string reason)
        => reason == HostPackageFilter.UnknownReason ? "通用文件（未命中专属规则）" : reason;

    private static string FormatSize(long bytes)
        => bytes >= 1024L * 1024 * 1024 ? $"{bytes / 1024.0 / 1024 / 1024:F1} GB"
         : bytes >= 1024 * 1024 ? $"{bytes / 1024.0 / 1024:F1} MB"
         : $"{bytes / 1024.0:F0} KB";
}
