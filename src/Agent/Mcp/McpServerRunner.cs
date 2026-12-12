using Core.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Agent.Mcp;

/// <summary>
/// 只读 MCP server 的启动器（2026-12-07，G8）。
///
/// <para><b>用法</b>：<c>TestStudio.AgentHost.exe mcp-serve [--data-root &lt;目录&gt;]</c>，
/// 走 stdio 传输。客户端配置（Cursor / Claude Desktop / Cline）里填这条命令即可，
/// 不需要写任何插件。</para>
///
/// <para><b>★ stdio 模式的第一铁律：stdout 是协议通道。</b>
/// 任何一行非 JSON-RPC 的内容写进 stdout，客户端就会解析失败、整个 server 判死，
/// 而且报错通常只有一句"invalid JSON"——极难定位。
/// 所以这里 <c>ClearProviders()</c> 把默认的 Console 日志（默认写 stdout）整个摘掉；
/// 要日志就显式写 stderr（<see cref="Trace"/>）。</para>
///
/// <para><b>为什么不做 HTTP</b>：MCP 客户端绝大多数用 stdio（它自己拉起子进程），
/// HTTP 传输的价值在"多客户端共享一个常驻服务"，那是部署形态问题，不是能力问题。
/// 先把 stdio 做对、拿真实客户端验证连通，比同时铺两种传输更有价值。</para>
/// </summary>
public static class McpServerRunner
{
    /// <summary>跑起来直到客户端断开 / Ctrl+C。返回进程退出码。</summary>
    public static async Task<int> RunAsync(string? dataRoot, CancellationToken ct)
    {
        if (!string.IsNullOrWhiteSpace(dataRoot))
            DataRoot.Override = dataRoot;

        // ★ 数据根要在建 host 之前定好：工具类里用 DataRoot.Resolve() 取它
        Trace($"data root = {DataRoot.Resolve()}");

        var builder = Host.CreateApplicationBuilder();

        // ★★★ 必须清掉默认日志提供程序：它默认写 stdout，而 stdout 是 JSON-RPC 通道。
        //   保留它会表现为"客户端连上了但所有工具都调不通"。
        builder.Logging.ClearProviders();

        builder.Services
            .AddMcpServer(o =>
            {
                o.ServerInfo = new()
                {
                    Name = "teststudio-readonly",
                    Version = typeof(McpServerRunner).Assembly.GetName().Version?.ToString() ?? "1.0.0",
                };
            })
            .WithStdioServerTransport()
            // 只挂这一个类型：WithToolsFromAssembly 会把程序集里所有 [McpServerToolType] 都收进来，
            // 将来别处再加工具类时会悄悄扩大暴露面（而这是"对外接口"，扩大要显式决定）。
            .WithTools<ReadOnlyMcpTools>();

        await builder.Build().RunAsync(ct);
        return 0;
    }

    /// <summary>
    /// 诊断输出。<b>只写 stderr</b> —— stdout 上出现任何非协议内容都会让客户端解析失败。
    /// </summary>
    private static void Trace(string message)
    {
        try { Console.Error.WriteLine($"[mcp-serve] {message}"); } catch { }
    }
}
