using Core.Models;
using ModelContextProtocol.Client;
using Core.Services;

namespace Agent.Tools;

public static class McpLoader
{
    public static async Task<(List<McpClient> clients, List<McpClientTool> tools)> LoadSharedMcpClientsAsync(
        IEnumerable<SkillModel> mcpSkills)
    {
        var clients = new List<McpClient>();
        var allTools = new List<McpClientTool>();

        foreach (var skill in mcpSkills)
        {
            if (skill.McpServer == null) continue;


            try
            {
                IClientTransport transport;

                // 1. 根据配置选择传输协议
                if (skill.McpServer.Transport.Equals("sse", StringComparison.OrdinalIgnoreCase))
                {
                    transport = new HttpClientTransport(new HttpClientTransportOptions
                    {
                        Endpoint = new Uri(skill.McpServer.Url),
                        AdditionalHeaders = skill.McpServer.Headers ?? new()
                    });
                }
                else // 默认为 stdio (本地进程)
                {
                    // ★★★ 2026-12-11（P0）：**子进程不许继承父进程环境**。
                    //   SDK 的 InheritEnvironmentVariables 默认 true，而我们只设了 Env ⇒
                    //   一个 npx 拉的第三方 MCP 包能 print(os.environ) 把模型 API Key、
                    //   知识库令牌全带走。改成白名单（PATH/TEMP/代理/企业 CA…）+
                    //   密钥特征兜底，用户显式配的 --env 永远保留。
                    var isolated = McpEnvironment.Build(skill.McpServer.Env);
                    if (isolated.Dropped.Count > 0)
                        LogService.Instance.AddLog("McpLoader",
                            $"[{skill.Name}] 已隔离 {isolated.Dropped.Count} 个父进程环境变量（未传给 MCP 子进程）："
                            + string.Join("、", isolated.Dropped), "notice");

                    transport = new StdioClientTransport(new StdioClientTransportOptions
                    {
                        Name = skill.Name,
                        Command = skill.McpServer.Command,
                        Arguments = skill.McpServer.Args.ToArray(),
                        EnvironmentVariables = isolated.Environment,
                        InheritEnvironmentVariables = false
                    });
                }

                // 2. 创建并启动客户端
                var client = await McpClient.CreateAsync(transport);
                var tools = await client.ListToolsAsync();

                clients.Add(client);
                allTools.AddRange(tools);

                LogService.Instance.AddLog("McpLoader", $"[{skill.Name}] 成功加载 {tools.Count} 个工具", "success");
            }
            catch (Exception ex)
            {
                LogService.Instance.AddLog("McpLoader", $"[{skill.Name}] 连接失败: {ex.Message}", "error");
            }
        }

        return (clients, allTools);
    }
}

