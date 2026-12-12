using Core.Interfaces;
using Core.Models;
using Renci.SshNet;
using System.Diagnostics;

namespace Tools.Services;

/// <summary>一次远程命令执行的结构化结果：模型要能判断"到底成没成",不能只给一段文本。</summary>
public sealed record HostShellResult(
    string Host, int Port, string User, string Command,
    int ExitCode, string StdOut, string StdErr, long ElapsedMs)
{
    public bool Success => ExitCode == 0;
}

/// <summary>
/// 远程主机的一次性 shell 执行 + 文件传输（SSH.NET，凭据取自 <see cref="HostTarget"/>）。
///
/// <para><b>为什么不能只靠终端</b>：现有的 <c>ConnectHost → SendTerminalCommand</c> 是
/// "往终端面板里打字 + 刮输出"：拿不到 exit code、stdout/stderr 分不开、终端视图没建就
/// 完全没输出，而且每条命令都要求那个人工终端一直活着。只读排查（df / systemctl status /
/// tail 日志）用一次性通道更准，也不占界面。</para>
///
/// <para><b>边界</b>：非交互 —— 不能跑 top / vi / 需要 tty 的命令；超时由
/// <c>CommandTimeout</c> + 调用方 <see cref="CancellationToken"/> 双保险；凭据只在本进程内
/// 使用，绝不回传给模型（<see cref="HostTarget.Password"/> 不进任何返回值）。</para>
/// </summary>
public class HostShellService
{
    private readonly IStorageService _storage;

    public HostShellService(IStorageService storage) => _storage = storage;

    public IReadOnlyList<HostTarget> Hosts => _storage.ConfigModel.HostTargets.ToList();

    /// <summary>按 IP 或设备名找主机（大小写不敏感）。</summary>
    public HostTarget? Find(string ipOrName)
    {
        if (string.IsNullOrWhiteSpace(ipOrName)) return null;
        string key = ipOrName.Trim();

        return Hosts.FirstOrDefault(h => string.Equals(h.Ip?.Trim(), key, StringComparison.OrdinalIgnoreCase))
            ?? Hosts.FirstOrDefault(h => string.Equals(h.DeviceName?.Trim(), key, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>在远程主机上执行一条命令，返回 exit code / stdout / stderr / 耗时。</summary>
    public async Task<HostShellResult> ExecuteAsync(
        string ipOrName, string command, int timeoutSec = 60, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(command))
            throw new ArgumentException("命令不能为空。");

        var host = Find(ipOrName)
            ?? throw new InvalidOperationException(
                $"找不到主机 [{ipOrName}]。先用 RemoteHostList 看有哪些可用主机。");

        int port = host.Port > 0 ? host.Port : 22;
        int timeout = Math.Clamp(timeoutSec, 5, 1800);

        using var ssh = HostDeployService.CreateSshClient(host, ct);

        await Task.Run(ssh.Connect, ct).ConfigureAwait(false);

        using var cmd = ssh.CreateCommand(command);
        cmd.CommandTimeout = TimeSpan.FromSeconds(timeout);

        var sw = Stopwatch.StartNew();
        try
        {
            await Task.Run(cmd.Execute, ct).ConfigureAwait(false);
        }
        finally
        {
            sw.Stop();
        }

        return new HostShellResult(
            host.Ip ?? ipOrName, port, host.User ?? "", command,
            cmd.ExitStatus ?? -1, cmd.Result ?? "", cmd.Error ?? "", sw.ElapsedMilliseconds);
    }

    /// <summary>SFTP 上传：本地文件 → 远程路径。目标已存在会被覆盖（写前由调用方审批）。</summary>
    public async Task<string> UploadAsync(
        string ipOrName, string localPath, string remotePath, CancellationToken ct = default)
    {
        if (!File.Exists(localPath))
            throw new FileNotFoundException($"本地文件不存在：{localPath}");

        var host = RequireHost(ipOrName);
        long size = new FileInfo(localPath).Length;

        using var ssh = HostDeployService.CreateSshClient(host, ct);
        await Task.Run(ssh.Connect, ct).ConfigureAwait(false);

        using var sftp = new SftpClient(ssh.ConnectionInfo);
        await Task.Run(sftp.Connect, ct).ConfigureAwait(false);

        using var fs = File.OpenRead(localPath);
        await Task.Run(() => sftp.UploadFile(fs, remotePath, true), ct).ConfigureAwait(false);

        return $"已上传 {Path.GetFileName(localPath)}（{size / 1024} KB） → {host.Ip}:{remotePath}";
    }

    /// <summary>SFTP 下载：远程路径 → 本地文件。</summary>
    public async Task<string> DownloadAsync(
        string ipOrName, string remotePath, string localPath, CancellationToken ct = default)
    {
        var host = RequireHost(ipOrName);

        string? dir = Path.GetDirectoryName(Path.GetFullPath(localPath));
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

        using var ssh = HostDeployService.CreateSshClient(host, ct);
        await Task.Run(ssh.Connect, ct).ConfigureAwait(false);

        using var sftp = new SftpClient(ssh.ConnectionInfo);
        await Task.Run(sftp.Connect, ct).ConfigureAwait(false);

        using var fs = File.Create(localPath);
        await Task.Run(() => sftp.DownloadFile(remotePath, fs), ct).ConfigureAwait(false);

        long size = new FileInfo(localPath).Length;
        return $"已下载 {host.Ip}:{remotePath}（{size / 1024} KB） → {localPath}";
    }

    private HostTarget RequireHost(string ipOrName)
        => Find(ipOrName)
           ?? throw new InvalidOperationException(
               $"找不到主机 [{ipOrName}]。先用 RemoteHostList 看有哪些可用主机。");
}
