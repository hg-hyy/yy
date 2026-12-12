using Microsoft.Extensions.AI;

namespace Agent.Interfaces;

public interface IAgentToolProvider
{
    // 该工具集所属的分类（用于日志或提示词）
    string Category { get; }

    // 返回该提供者拥有的所有工具
    IEnumerable<AIFunction> GetTools();
}


public class SecurityToolProvider : IAgentToolProvider
{
    public string Category { get; set; }
    public IEnumerable<AIFunction> GetTools()
    {
        // 直接利用 AIFunctionFactory 导出

        var extraTools = new List<AIFunction>
        {

        };


        return extraTools;
    }
}