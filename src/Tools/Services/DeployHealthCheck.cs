using System.Globalization;
using Renci.SshNet;
using Core.Models;

namespace Tools.Services;

/// <summary>一条检查结果。</summary>
public sealed class DeployCheckItem
{
    public string Name { get; init; } = "";
    public bool Ok { get; init; }

    /// <summary>true = 不通过就阻断部署；false = 只告警。</summary>
    public bool Blocking { get; init; }

    /// <summary>
    /// 这项失败是否值得等一会儿再看（服务启动中、端口还没监听）。
    /// 目录为空、磁盘不足这类等多久都不会变，重试只会拖时间。
    /// </summary>
    public bool Retryable { get; init; }

    public string Detail { get; init; } = "";
}

/// <summary>一次检查的整体结论。</summary>
public sealed class DeployHealthReport
{
    public List<DeployCheckItem> Items { get; } = new();

    public bool HasBlockingFailure => Items.Any(i => !i.Ok && i.Blocking);
    public bool HasAnyFailure => Items.Any(i => !i.Ok);

    /// <summary>实际跑了几轮（1 = 一次通过，没有重试）。</summary>
    public int Attempts { get; set; } = 1;

    /// <summary>
    /// 这次失败是否值得等一会儿再试：有阻断项失败，且其中至少一项是可恢复的
    /// （服务还在起、端口还没监听）。目录为空/磁盘不足 ⇒ 不重试。
    /// </summary>
    public bool ShouldRetry => HasBlockingFailure && Items.Any(i => !i.Ok && i.Blocking && i.Retryable);

    public string ToLog()
    {
        if (Items.Count == 0) return "（未启用检查项）";
        return string.Join("\n", Items.Select(i =>
            $"{(i.Ok ? "✔" : i.Blocking ? "✘" : "⚠")} {i.Name}：{i.Detail}"));
    }
}

/// <summary>
/// 部署前预检 + 安装后健康检查（2026-11-20）。
///
/// <para><b>为什么需要</b>：原来的"部署成功"只等于 <c>install.sh</c> 退出码 0。
/// 磁盘满了、目录不可写、端口被旧版本占着、装完服务根本没起来 —— 这些都会显示"成功"，
/// 等到人上去点页面才发现。检查项分两档：<b>阻断</b>（不满足就别装）与<b>告警</b>（记录但继续）。</para>
///
/// <para><b>不做猜测</b>：服务名/端口/健康 URL 一律来自部署配置，没配就跳过该项，
/// 不会去猜 "gaussdb" 或某个端口号 —— 猜错的告警比不报更糟。</para>
/// </summary>
public static class DeployHealthCheck
{
    /// <summary>执行一条远程命令（带超时，异常不外抛）。</summary>
    private static (string Output, int Exit) Run(SshClient ssh, string command, int timeoutSec = 20)
    {
        try
        {
            var cmd = ssh.CreateCommand(command);
            cmd.CommandTimeout = TimeSpan.FromSeconds(timeoutSec);
            var output = cmd.Execute() ?? "";
            var error = cmd.Error ?? "";
            return ((output + error).Trim(), cmd.ExitStatus ?? -1);
        }
        catch (Exception ex)
        {
            return ("__ERR__" + ex.Message, -1);
        }
    }

    /// <summary>解析逗号/分号/空格分隔的列表（用于服务名）。</summary>
    public static List<string> ParseCsv(string? raw)
        => (raw ?? "")
            .Split([',', ';', ' ', '\t', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

    /// <summary>解析端口列表，过滤非法与越界值。</summary>
    public static List<int> ParsePorts(string? raw)
        => ParseCsv(raw)
            .Select(p => int.TryParse(p, NumberStyles.Integer, CultureInfo.InvariantCulture, out var v) ? v : -1)
            .Where(v => v is > 0 and <= 65535)
            .Distinct()
            .ToList();

    /// <summary>
    /// 安装前预检。<paramref name="uploadBytes"/> 是本批要上传的字节数（用于估算磁盘需求）。
    /// </summary>
    public static async Task<DeployHealthReport> PreflightAsync(
        SshClient ssh,
        HostTarget host,
        DeployConfig cfg,
        string installPath,
        long uploadBytes,
        CancellationToken cancellationToken)
    {
        var report = new DeployHealthReport();

        await Task.Run(() =>
        {
            var quoted = RemotePathHelper.ShellQuote(installPath);

            // 1) 目录可写（不存在则看父目录能否创建）
            var writable = Run(ssh,
                $"if [ -d {quoted} ]; then test -w {quoted} && echo TS_W_OK || echo TS_W_NO; " +
                $"else mkdir -p {quoted} 2>/dev/null && test -w {quoted} && echo TS_W_OK || echo TS_W_NO; fi");
            var canWrite = writable.Output.Contains("TS_W_OK");
            report.Items.Add(new DeployCheckItem
            {
                Name = "安装目录可写",
                Ok = canWrite,
                Blocking = true,
                Detail = canWrite ? installPath : $"不可写或无法创建：{installPath}（{writable.Output}）",
            });

            // 2) 磁盘空间：至少 max(配置下限, 包大小 ×2) —— 解压 + 备份都要地方
            var df = Run(ssh, $"df -Pk {quoted} 2>/dev/null | awk 'NR==2{{print $4}}'");
            long freeKb = long.TryParse(df.Output.Trim(), out var fk) ? fk : -1;

            long configuredKb = Math.Max(0, cfg.MinFreeDiskGb) * 1024L * 1024L;
            long neededKb = Math.Max(configuredKb, uploadBytes / 1024 * 2);

            if (freeKb < 0)
            {
                report.Items.Add(new DeployCheckItem
                {
                    Name = "磁盘空间",
                    Ok = false,
                    Blocking = false,
                    Detail = "无法读取剩余空间（df 不可用），已跳过判定",
                });
            }
            else
            {
                report.Items.Add(new DeployCheckItem
                {
                    Name = "磁盘空间",
                    Ok = freeKb >= neededKb,
                    Blocking = true,
                    Detail = $"剩余 {freeKb / 1024}MB，需要 ≥ {neededKb / 1024}MB"
                             + $"（配置下限 {cfg.MinFreeDiskGb}GB / 包体 {uploadBytes / 1024}MB×2 取大）",
                });
            }

            // 3) 依赖命令
            var hasTar = Run(ssh, "command -v tar >/dev/null 2>&1 && echo TS_YES || echo TS_NO").Output.Contains("TS_YES");
            if (cfg.PreInstallBackup)
            {
                report.Items.Add(new DeployCheckItem
                {
                    Name = "备份依赖 tar",
                    Ok = hasTar,
                    Blocking = true,
                    Detail = hasTar ? "已安装" : "开了安装前快照但机器上没有 tar，无法备份",
                });
            }

            if (!string.IsNullOrWhiteSpace(cfg.HealthCheckUrl))
            {
                var hasCurl = Run(ssh, "command -v curl >/dev/null 2>&1 && echo TS_YES || echo TS_NO").Output.Contains("TS_YES");
                report.Items.Add(new DeployCheckItem
                {
                    Name = "健康检查依赖 curl",
                    Ok = hasCurl,
                    Blocking = true,
                    Detail = hasCurl ? "已安装" : "配置了健康检查 URL 但机器上没有 curl",
                });
            }

            // 4) 已有安装（记录，不阻断）
            var existing = Run(ssh, $"if [ -d {quoted} ]; then ls -A {quoted} 2>/dev/null | wc -l; else echo -1; fi");
            var count = int.TryParse(existing.Output.Trim(), out var n) ? n : -1;
            report.Items.Add(new DeployCheckItem
            {
                Name = "已有安装",
                Ok = true,
                Blocking = false,
                Detail = count switch
                {
                    < 0 => "安装目录不存在（首次安装）",
                    0 => "安装目录为空",
                    _ => $"目录下已有 {count} 项，本次将覆盖同名文件"
                         + (cfg.PreInstallBackup ? "（已开安装前快照）" : "（未开备份）"),
                },
            });

            // 5) 端口占用：装之前就有人监听 ⇒ 旧版本还在跑，装完大概率起不来
            var ports = ParsePorts(cfg.HealthCheckPorts);
            if (ports.Count > 0)
            {
                var busy = ports.Where(p => IsPortListening(ssh, p)).ToList();
                report.Items.Add(new DeployCheckItem
                {
                    Name = "目标端口",
                    Ok = busy.Count == 0,
                    Blocking = false,
                    Detail = busy.Count == 0
                        ? $"待用端口均空闲（{string.Join(",", ports)}）"
                        : $"端口已被占用：{string.Join(",", busy)} —— 可能是旧版本仍在运行，安装后可能端口冲突",
                });
            }

            // 6) 服务现状（记录基线；安装前 inactive 是正常）
            var services = ParseCsv(cfg.HealthCheckServices);
            if (services.Count > 0)
            {
                var states = services.Select(s => $"{s}={ServiceState(ssh, s)}");
                report.Items.Add(new DeployCheckItem
                {
                    Name = "服务现状",
                    Ok = true,
                    Blocking = false,
                    Detail = string.Join("，", states) + "（安装前基线，供装后对比）",
                });
            }
        }, cancellationToken).ConfigureAwait(false);

        return report;
    }

    /// <summary>
    /// 安装后健康检查：目录、服务、端口、HTTP。
    /// <para>只检查**配置里写了的**项；全绿才叫"部署成功"。</para>
    /// <para>★ 2026-11-20：带重试。服务刚起时 <c>activating</c>、端口还没监听是常态，
    /// 立刻判失败会误报；只有"可恢复"的项（服务/端口/HTTP）才重试，目录为空不重试。</para>
    /// </summary>
    public static async Task<DeployHealthReport> PostcheckAsync(
        SshClient ssh,
        HostTarget host,
        DeployConfig cfg,
        string installPath,
        CancellationToken cancellationToken,
        int maxAttempts = 1,
        int intervalSeconds = 30,
        Action<string>? log = null)
    {
        maxAttempts = Math.Clamp(maxAttempts, 1, 20);
        intervalSeconds = Math.Clamp(intervalSeconds, 5, 300);

        var report = new DeployHealthReport();

        for (var attempt = 1; attempt <= maxAttempts; attempt++)
        {
            report = await Task.Run(() => RunPostcheckOnce(ssh, cfg, installPath), cancellationToken).ConfigureAwait(false);
            report.Attempts = attempt;

            if (!report.HasBlockingFailure) break;

            // 等也不会变的不重试（目录为空 = 安装脚本没干活）
            if (!report.ShouldRetry) break;
            if (attempt == maxAttempts) break;

            log?.Invoke($"[健康检查] 第 {attempt}/{maxAttempts} 次未通过，{intervalSeconds}s 后重试（服务可能仍在启动）");
            await Task.Delay(TimeSpan.FromSeconds(intervalSeconds), cancellationToken).ConfigureAwait(false);
        }

        return report;
    }

    private static DeployHealthReport RunPostcheckOnce(SshClient ssh, DeployConfig cfg, string installPath)
    {
        var report = new DeployHealthReport();
        var quoted = RemotePathHelper.ShellQuote(installPath);

        // 1) 目录非空（等多久都不会变 ⇒ 不重试）
        var countRaw = Run(ssh, $"ls -A {quoted} 2>/dev/null | wc -l");
        var count = int.TryParse(countRaw.Output.Trim(), out var n) ? n : 0;
        report.Items.Add(new DeployCheckItem
        {
            Name = "安装目录内容",
            Ok = count > 0,
            Blocking = true,
            Retryable = false,
            Detail = count > 0 ? $"{count} 项" : "目录为空（安装脚本可能没真正解压/安装）",
        });

        // 2) 服务（可重试：刚起时可能是 activating）
        var services = ParseCsv(cfg.HealthCheckServices);
        if (services.Count > 0)
        {
            var states = services.Select(s => (Name: s, State: ServiceState(ssh, s))).ToList();
            var active = states.Count(x => x.State is "active" or "activating");
            report.Items.Add(new DeployCheckItem
            {
                Name = "服务状态",
                Ok = active == states.Count,
                Blocking = true,
                Retryable = true,
                Detail = string.Join("，", states.Select(x => $"{x.Name}={x.State}"))
                         + (active == states.Count ? "" : $"（{states.Count - active} 个未运行）"),
            });
        }

        // 3) 端口（可重试）
        var ports = ParsePorts(cfg.HealthCheckPorts);
        if (ports.Count > 0)
        {
            var listening = ports.Where(p => IsPortListening(ssh, p)).ToList();
            report.Items.Add(new DeployCheckItem
            {
                Name = "端口监听",
                Ok = listening.Count == ports.Count,
                Blocking = true,
                Retryable = true,
                Detail = listening.Count == 0
                    ? $"没有端口在监听（期望 {string.Join(",", ports)}）"
                    : $"已监听 {string.Join(",", listening)} / 期望 {string.Join(",", ports)}",
            });
        }

        // 4) HTTP 健康地址（可重试）
        if (!string.IsNullOrWhiteSpace(cfg.HealthCheckUrl))
        {
            var url = cfg.HealthCheckUrl.Trim();
            var http = Run(ssh, $"curl -fsS -m 8 -o /dev/null -w '%{{http_code}}' {RemotePathHelper.ShellQuote(url)} 2>/dev/null || echo 000", 15);
            var code = http.Output.Trim();
            var ok = code.Length == 3 && code[0] is '2' or '3';
            report.Items.Add(new DeployCheckItem
            {
                Name = "健康检查地址",
                Ok = ok,
                Blocking = true,
                Retryable = true,
                Detail = ok ? $"{url} → HTTP {code}" : $"{url} → HTTP {code}（期望 2xx/3xx）",
            });
        }

        // 5) 装后磁盘余量（告警，不重试）
        if (cfg.MinFreeDiskGb > 0)
        {
            var df = Run(ssh, $"df -Pk {quoted} 2>/dev/null | awk 'NR==2{{print $4}}'");
            if (long.TryParse(df.Output.Trim(), out var freeKb) && freeKb >= 0)
            {
                var warnBelow = Math.Max(1, cfg.MinFreeDiskGb / 2) * 1024 * 1024;
                report.Items.Add(new DeployCheckItem
                {
                    Name = "装后磁盘余量",
                    Ok = freeKb >= warnBelow,
                    Blocking = false,
                    Retryable = false,
                    Detail = $"剩余 {freeKb / 1024}MB",
                });
            }
        }

        return report;
    }

    private static string ServiceState(SshClient ssh, string service)
    {
        var r = Run(ssh, $"systemctl is-active {RemotePathHelper.ShellQuote(service)} 2>/dev/null || echo unknown");
        var state = r.Output.Split('\n').LastOrDefault(l => !string.IsNullOrWhiteSpace(l))?.Trim() ?? "unknown";
        return state.Length > 32 ? state[..32] : state;
    }

    private static bool IsPortListening(SshClient ssh, int port)
    {
        // ss 优先，netstat 兜底（老系统可能没有 ss）
        var r = Run(ssh,
            $"(ss -ltn 2>/dev/null || netstat -ltn 2>/dev/null) | awk '{{print $4}}' | grep -c ':{port}$'");
        return int.TryParse(r.Output.Trim(), out var c) && c > 0;
    }
}
