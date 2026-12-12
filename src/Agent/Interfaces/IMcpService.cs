using Core.Models;
using ModelContextProtocol.Client;

namespace Agent.Interfaces;

public interface IMcpService
{
    bool IsInitialized { get; }
    Task InitializeAsync(CancellationToken ct = default);

    // 单独控制
    Task StartServerAsync(SkillModel skill, CancellationToken ct = default);
    Task StopServerAsync(string skillId);

    IReadOnlyList<string> GetAllSkillIds();

    // ✅ 新增：查询单个服务器是否在运行
    bool IsServerRunning(string skillId);

    List<McpClientTool> GetMcpTools();
    List<McpClientTool> GetToolsForServer(string skillId); // ✅ 新增：按服务器查工具
    Task<string> ExecuteToolAsync(string toolName, string argsJson, CancellationToken ct = default);
    string GetToolsSummary();


    public string ResolveCommandPublic(string command);
            
   
}
