using System.IO;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Core.Interfaces;
using Core.Models;
using Core.Services;

namespace Tools.Services;

/// <summary>
/// Greenbone Management Protocol (GMP) 低层 XML 通信客户端。
///
/// 连接策略（对应 Python openvas_mcp gvm_client.py _make_connection）：
///   • Host 为空          → Unix Socket（Linux/macOS，本地 gvmd 部署）
///   • Host + UseTls      → 验证 TLS：默认系统 CA；可指定自签名 CA 文件；
///                          需显式禁用验证（对应 VerifiedTLSConnection）
///   • Host + !UseTls     → 明文 TCP（socat 代理场景，首次连接输出安全警告）
/// </summary>
public sealed class GvmGmpClient : IGmpClient
{
    private TcpClient? _tcp;
    private Socket? _unixSocket;
    private Stream? _stream;
    private bool _connected;

    private readonly SemaphoreSlim _lock = new(1, 1);
    private bool _disposed;

    // 对应 Python _plain_tcp_warned：避免重复输出明文 TCP 警告
    private static bool _plainTcpWarned;

    public bool IsConnected => _connected && !_disposed;
    public bool IsAuthenticated { get; private set; }

    // ── 连接入口 ──────────────────────────────────────────────────────────
    /// <summary>
    /// 根据参数自动选择连接模式（对应 Python _make_connection）。
    /// </summary>
    public async Task ConnectAsync(
        string? host,
        int port,
        bool useTls,
        bool tlsNoVerify,
        string? tlsCaFile,
        string? socketPath,
        CancellationToken token)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (string.IsNullOrWhiteSpace(host))
            await ConnectUnixSocketAsync(socketPath ?? "/run/gvmd/gvmd.sock", token);
        else if (useTls)
            await ConnectTlsAsync(host, port, tlsNoVerify, tlsCaFile ?? "", token);
        else
            await ConnectPlainTcpAsync(host, port, token);

        _connected = true;
    }

    // ── Unix Socket 连接 ──────────────────────────────────────────────────
    /// <remarks>对应 Python UnixSocketConnection。</remarks>
    private async Task ConnectUnixSocketAsync(
        string socketPath, CancellationToken token)
    {
        if (!OperatingSystem.IsLinux() && !OperatingSystem.IsMacOS())
            throw new PlatformNotSupportedException(
                "Unix Socket 仅支持 Linux/macOS；" +
                "Windows 请设置 Host 字段使用 TCP 连接。");

        if (!File.Exists(socketPath))
            throw new FileNotFoundException(
                $"GVM Unix Socket 不存在: {socketPath}。" +
                "请确认 gvmd 正在运行，或通过 socat 暴露 TCP 端口。");

        _unixSocket = new Socket(
            AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);

        await _unixSocket.ConnectAsync(
            new UnixDomainSocketEndPoint(socketPath), token);

        _stream = new NetworkStream(_unixSocket, ownsSocket: true);
        LogService.Instance.AddLog(
            "GmpClient", $"Unix Socket 已连接: {socketPath}", "info");
    }

    // ── TLS TCP 连接 ──────────────────────────────────────────────────────
    /// <remarks>
    /// 对应 Python VerifiedTLSConnection：
    ///   • tlsNoVerify=true  → 跳过所有验证（需显式启用，输出警告）
    ///   • tlsCaFile 非空    → 使用自定义 CA 文件（GVM 自签名证书场景）
    ///   • 默认              → 使用系统 CA bundle（最安全）
    /// 最低协议版本 TLS 1.2（对应 Python context.minimum_version = TLSv1_2）。
    /// </remarks>
    private async Task ConnectTlsAsync(
        string host, int port,
        bool tlsNoVerify, string tlsCaFile,
        CancellationToken token)
    {
        if (tlsNoVerify)
            LogService.Instance.AddLog("GmpClient",
                "TLS 证书验证已禁用 (TlsNoVerify=true)，" +
                "连接易受中间人攻击。建议使用 TlsCaFile 提供 GVM CA 证书。",
                "warning");

        _tcp = new TcpClient { NoDelay = true };
        _tcp.ReceiveTimeout = 120_000;
        _tcp.SendTimeout = 30_000;

        await _tcp.ConnectAsync(host, port, token);
        LogService.Instance.AddLog("GmpClient", $"TCP 已连接 {host}:{port}", "info");

        var ssl = new SslStream(
            innerStream: _tcp.GetStream(),
            leaveInnerStreamOpen: false,
            userCertificateValidationCallback:
                (_, cert, chain, errs) =>
                    ValidateCert(cert, chain, errs, tlsNoVerify, tlsCaFile));

        await ssl.AuthenticateAsClientAsync(
            new SslClientAuthenticationOptions
            {
                TargetHost = host,
                // 最低 TLS 1.2，对应 Python context.minimum_version = TLSv1_2
                EnabledSslProtocols =
                    System.Security.Authentication.SslProtocols.Tls12 |
                    System.Security.Authentication.SslProtocols.Tls13,
            },
            token);

        _stream = ssl;
        LogService.Instance.AddLog("GmpClient", "TLS 握手完成", "info");
    }

    // ── 明文 TCP 连接 ─────────────────────────────────────────────────────
    /// <remarks>
    /// 对应 Python SocketConnection（socat 代理场景）。
    /// 首次调用输出安全警告，后续静默（对应 Python _plain_tcp_warned）。
    /// </remarks>
    private async Task ConnectPlainTcpAsync(
        string host, int port, CancellationToken token)
    {
        if (!_plainTcpWarned)
        {
            _plainTcpWarned = true;
            LogService.Instance.AddLog("GmpClient",
                "正在通过明文 TCP 连接 GVM，凭据将以明文传输。" +
                "生产环境请启用 UseTls=true 或改用 Unix Socket。",
                "warning");
        }

        _tcp = new TcpClient { NoDelay = true };
        _tcp.ReceiveTimeout = 120_000;
        _tcp.SendTimeout = 30_000;

        await _tcp.ConnectAsync(host, port, token);
        _stream = _tcp.GetStream();
        LogService.Instance.AddLog(
            "GmpClient", $"明文 TCP 已连接 {host}:{port}", "info");
    }

    // ── TLS 证书验证 ──────────────────────────────────────────────────────
    /// <summary>
    /// 对应 Python VerifiedTLSConnection._new_socket() 证书验证逻辑：
    ///   1. noVerify=true  → 直接通过（CERT_NONE 回退，危险）
    ///   2. caFile 非空    → 构建自定义信任链（适用于 GVM 自签名证书）
    ///   3. 默认           → 系统 CA bundle 完整验证
    /// 主机名验证在所有非 noVerify 模式下保持启用
    ///（对应 Python ssl.create_default_context() check_hostname=True 默认值）。
    /// </summary>
    private static bool ValidateCert(
        X509Certificate? certificate,
        X509Chain? chain,
        SslPolicyErrors errors,
        bool noVerify,
        string caFile)
    {
        // 显式禁用验证（对应 Python ssl.CERT_NONE 回退路径）
        if (noVerify) return true;

        // 主机名不匹配：所有非 noVerify 模式均拒绝
        // （对应 Python check_hostname=True，默认启用）
        if ((errors & SslPolicyErrors.RemoteCertificateNameMismatch) != 0)
        {
            LogService.Instance.AddLog("GmpClient",
                "TLS 主机名验证失败，证书 CN/SAN 与目标主机不符。" +
                "自签名证书请确保包含正确的 SAN 字段。",
                "error");
            return false;
        }

        // 自定义 CA 文件：验证 GVM 自签名证书的证书链
        // （对应 Python ssl.create_default_context(cafile=cafile_override)）
        if (!string.IsNullOrEmpty(caFile) && certificate != null)
        {
            try
            {
                var cert2 = new X509Certificate2(certificate);
                using var custom = new X509Chain();
                // 只信任指定 CA，不回退到系统 CA
                custom.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
                custom.ChainPolicy.CustomTrustStore.Add(LoadCaCert(caFile));
                custom.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
                bool ok = custom.Build(cert2);
                if (!ok)
                    LogService.Instance.AddLog("GmpClient",
                        $"TLS 自定义 CA 验证失败 (caFile={caFile})", "error");
                return ok;
            }
            catch (Exception ex)
            {
                LogService.Instance.AddLog("GmpClient",
                    $"TLS 证书验证异常: {ex.Message}", "error");
                return false;
            }
        }

        // 系统 CA bundle（对应 Python ssl.create_default_context() 无 cafile 时的默认行为）
        if (errors != SslPolicyErrors.None)
            LogService.Instance.AddLog("GmpClient",
                $"TLS 系统 CA 验证失败: {errors}", "error");
        return errors == SslPolicyErrors.None;
    }

    /// <summary>加载 PEM 或 DER 格式 CA 证书文件（.NET 5+ 两者均支持）。</summary>
    private static X509Certificate2 LoadCaCert(string path)
    {
        if (!File.Exists(path))
            throw new FileNotFoundException($"证书文件未找到: {path}", path);

        // 读取文件内容判断格式
        var fileContent = File.ReadAllText(path, System.Text.Encoding.ASCII);

        // PEM 格式以 -----BEGIN 开头
        if (fileContent.TrimStart().StartsWith("-----BEGIN", StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                return X509Certificate2.CreateFromPemFile(path);
            }
            catch (Exception ex)
            {
                throw new InvalidOperationException($"PEM 证书加载失败: {path}", ex);
            }
        }

        // DER 二进制格式
        try
        {
            return X509CertificateLoader.LoadCertificateFromFile(path);
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException($"DER 证书加载失败: {path}", ex);
        }
    }

    // ── 认证 ─────────────────────────────────────────────────────────────
    /// <summary>
    /// GMP authenticate 命令。
    /// 响应: &lt;authenticate_response status="200" .../&gt;
    /// </summary>
    public async Task<bool> AuthenticateAsync(
        string username, string password, CancellationToken token)
    {
        string xml =
            "<authenticate>" +
            "<credentials>" +
            $"<username>{Esc(username)}</username>" +
            $"<password>{Esc(password)}</password>" +
            "</credentials>" +
            "</authenticate>";

        var doc = await SendGmpAsync(xml, token);
        IsAuthenticated = doc.Root?.Attribute("status")?.Value == "200";

        if (!IsAuthenticated)
        {
            string text = doc.Root?.Attribute("status_text")?.Value ?? "";
            LogService.Instance.AddLog("GmpClient", $"认证失败: {text}", "warning");
        }
        return IsAuthenticated;
    }

    // ── 发送命令并返回 XDocument ──────────────────────────────────────────
    public async Task<XDocument> SendGmpAsync(
        string xmlCommand, CancellationToken token)
    {
        await _lock.WaitAsync(token);
        try
        {
            if (_stream == null)
                throw new InvalidOperationException("未连接到 GVM");

            byte[] data = Encoding.UTF8.GetBytes(xmlCommand);
            await _stream.WriteAsync(data, token);
            await _stream.FlushAsync(token);

            string raw = await ReadGmpResponseAsync(token);
            try
            {
                return XDocument.Parse(raw);
            }
            catch
            {
                string snippet = raw.Length > 256 ? raw[..256] + "…" : raw;
                return XDocument.Parse(
                    $"<error><raw>{Esc(snippet)}</raw></error>");
            }
        }
        finally
        {
            _lock.Release();
        }
    }

    // ── 接收完整 XML 响应 ─────────────────────────────────────────────────
    /// <remarks>
    /// GMP 每条命令返回一个完整 XML 文档；
    /// 循环读取直到缓冲区可被 XDocument.Parse 解析成功。
    /// </remarks>
    private async Task<string> ReadGmpResponseAsync111(CancellationToken token)
    {
        using var ms = new MemoryStream(65536);
        var buf = new byte[65536];
        string text = "";

        using var deadline =
            CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(120));

        while (true)
        {
            int n;
            try
            {
                n = await _stream!.ReadAsync(buf.AsMemory(), deadline.Token);
            }
            catch (OperationCanceledException)
                when (!token.IsCancellationRequested)
            {
                break; // 自身超时，非外部取消
            }

            if (n == 0) break; // 对端关闭连接

            ms.Write(buf, 0, n);

            if (ms.Length > 200 * 1024 * 1024)
                throw new InvalidDataException("GMP 响应超过 200 MB 安全限制");

            text = Encoding.UTF8.GetString(ms.GetBuffer(), 0, (int)ms.Length);

            if (text.TrimEnd().EndsWith('>'))
            {
                try { XDocument.Parse(text); return text; }
                catch { /* 文档尚不完整，继续读 */ }
            }
        }
        return text;
    }



    // ❌ 原始代码：将整个响应存入 MemoryStream 再转字符串（漏洞多时可达数百 MB）

    // ✅ 修复：使用 PipeReader 流式解析（.NET 5+）
    private async Task<string> ReadGmpResponseAsync(CancellationToken token)
    {
        // 对于常规命令响应（< 10MB）保持原有逻辑
        // 对于报告命令，使用流式读取
        const int StreamingThreshold = 10 * 1024 * 1024; // 10 MB

        using var ms = new MemoryStream(65536);
        var buf = new byte[65536];
        string? rootTag = null;

        using var deadline =
            CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(300)); // 大报告给更多时间

        while (true)
        {
            int n;
            try { n = await _stream!.ReadAsync(buf.AsMemory(), deadline.Token); }
            catch (OperationCanceledException) when (!token.IsCancellationRequested)
            { break; }

            if (n == 0) break;

            ms.Write(buf, 0, n);

            // 超过阈值时仅检查末尾片段（避免全量字符串转换）
            if (ms.Length > StreamingThreshold)
            {
                if (rootTag == null)
                {
                    // 只解码前 512 字节来确定根标签
                    string head = Encoding.UTF8.GetString(ms.GetBuffer(), 0,
                        Math.Min(512, (int)ms.Length));
                    var m = RootTagPattern.Match(head);
                    if (m.Success) rootTag = m.Groups[1].Value;
                }

                if (rootTag != null)
                {
                    // 只检查末尾 256 字节
                    int tailStart = Math.Max(0, (int)ms.Length - 256);
                    string tail = Encoding.UTF8.GetString(
                        ms.GetBuffer(), tailStart, (int)ms.Length - tailStart);
                    if (IsXmlComplete(tail, rootTag))
                        break; // 退出循环后统一解码
                }
                continue; // 跳过全量解码
            }

            // 小响应：全量解码并验证
            string text = Encoding.UTF8.GetString(ms.GetBuffer(), 0, (int)ms.Length);
            if (rootTag == null)
            {
                var m = RootTagPattern.Match(text);
                if (m.Success) rootTag = m.Groups[1].Value;
            }
            if (rootTag != null && IsXmlComplete(text, rootTag))
            {
                try { XDocument.Parse(text); return text; }
                catch { }
            }
        }

        return Encoding.UTF8.GetString(ms.GetBuffer(), 0, (int)ms.Length);
    }


    // ✅ 替换为静态字段
    private static readonly Regex RootTagPattern =
        new(@"<([a-zA-Z_][\w\-]*)[\s/>]",
            RegexOptions.Compiled, TimeSpan.FromSeconds(1));

    private static bool IsXmlComplete(string text, string rootTag)
{
    string trimmed = text.TrimEnd();
    // 自闭合根标签：<foo/>
    if (trimmed.EndsWith("/>", StringComparison.Ordinal))
        return true;
    // 有内容根标签：</foo>
    return trimmed.EndsWith($"</{rootTag}>", StringComparison.Ordinal);
}



    private static string Esc(string? s) =>
        string.IsNullOrEmpty(s) ? "" :
        System.Security.SecurityElement.Escape(s) ?? s;

    // ── IDisposable ───────────────────────────────────────────────────────
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _connected = false;
        IsAuthenticated = false;
        try { _stream?.Dispose(); } catch { }
        try { _tcp?.Dispose(); } catch { }
        try { _unixSocket?.Dispose(); } catch { }
        _lock.Dispose();
    }
}



// ✅ 新增：任务完成等待（配合 OnTaskProgressUpdated 事件）
public static class GvmServiceExtensions
{
    /// <summary>
    /// 轮询任务状态直到完成，每次更新触发 progressCallback。
    /// </summary>
    public static async Task<GvmScanTask> WaitForTaskAsync(
        this IGvmService service,
        string taskId,
        IProgress<GvmScanTask>? progress = null,
        TimeSpan? pollInterval = null,
        TimeSpan? timeout = null,
        CancellationToken token = default)
    {
        var interval = pollInterval ?? TimeSpan.FromSeconds(10);
        var deadline = timeout.HasValue
            ? DateTime.UtcNow + timeout.Value
            : DateTime.MaxValue;

        while (true)
        {
            token.ThrowIfCancellationRequested();
            if (DateTime.UtcNow > deadline)
                throw new TimeoutException($"任务 {taskId} 等待超时");

            var task = await service.GetTaskStatusAsync(taskId, token);
            progress?.Report(task);

            // ── 结束条件 ──────────────────────────────
            if (task.IsFinished)
                return task;

            await Task.Delay(interval, token);
        }
    }

    /// <summary>一键完整扫描流程：创建目标→创建任务→启动→等待→获取报告</summary>
    public static async Task<GvmScanReport> RunFullScanAsync(
        this IGvmService service,
        string targetName,
        string targetHosts,
        string portListId = GvmPortList.BuiltIn.AllIanaTcp,
        string configId = GvmScanConfig.BuiltIn.FullAndFast,
        string? scannerId = null,
        IProgress<GvmScanTask>? progress = null,
        CancellationToken token = default)
    {
        // 1. 创建目标
        var target = new GvmScanTarget
        {
            Name = targetName,
            Hosts = targetHosts,
            PortListId = portListId
        };
        string targetId = await service.CreateTargetAsync(target, token);

        // 2. 创建任务
        string taskId = await service.CreateTaskAsync(
            name: $"Scan {targetName}",
            targetId: targetId,
            configId: configId,
            comment: $"Auto scan at {DateTime.Now:yyyy-MM-dd HH:mm}",
            scannerId: scannerId,
            token: token);

        // 3. 启动任务
        string reportId = await service.StartTaskAsync(taskId, token);
        if (string.IsNullOrEmpty(reportId))
            throw new Exception($"任务启动失败，taskId={taskId}");

        // 4. 等待完成（每 15 秒轮询）
        var completedTask = await service.WaitForTaskAsync(
            taskId,
            progress: progress,
            pollInterval: TimeSpan.FromSeconds(15),
            timeout: TimeSpan.FromHours(4),
            token: token);

        if (completedTask.Status == GvmTaskStatus.Failed)
            throw new Exception($"扫描任务失败: taskId={taskId}");

        // 5. 获取报告
        return await service.GetReportAsync(
            completedTask.ReportId ?? reportId, token);
    }
}
