using System.Xml.Linq;

namespace Core.Interfaces;

/// <summary>
/// GVM 的**传输层**抽象（2026-11-19）。
///
/// <para><b>为什么抽这一层</b>：GVM 有两套互通但形态完全不同的接入方式 ——</para>
/// <list type="bullet">
/// <item><b>GMP 直连</b>（9390 TCP/TLS 或 Unix socket）：发原始 XML，字段最全；</item>
/// <item><b>GSA 网关</b>（gsad 9392 HTTPS）：浏览器登录用的那套 HTTP 接口，
/// 复用账号口令，但要 `cmd=` + 表单字段，写操作必须 multipart，`get_version` 还不支持。</item>
/// </list>
///
/// <para>两者的**命令语义是同一套 GMP**（`get_targets` / `create_task` / `start_task` …），
/// 差别只在"怎么把 XML 发出去"。把传输抽出来之后，<c>GvmService</c> 那二十个方法一行都不用改，
/// 主/备切换也只是换一个实现。</para>
/// </summary>
public interface IGmpClient : IDisposable
{
    bool IsConnected { get; }

    bool IsAuthenticated { get; }

    /// <summary>
    /// 建立传输（GSA 模式下只是准备 HTTP 客户端，真正的登录在 <see cref="AuthenticateAsync"/>）。
    /// </summary>
    Task ConnectAsync(
        string? host,
        int port,
        bool useTls,
        bool tlsNoVerify,
        string? tlsCaFile,
        string? socketPath,
        CancellationToken token);

    /// <summary>认证（GMP 发 &lt;authenticate&gt;；GSA 走表单登录换 token）。</summary>
    Task<bool> AuthenticateAsync(string username, string password, CancellationToken token);

    /// <summary>发一条 GMP 命令，返回响应 XML。</summary>
    Task<XDocument> SendGmpAsync(string xmlCommand, CancellationToken token);
}
