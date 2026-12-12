namespace Core.Interfaces;

/// <summary>
/// 测试执行上下文标记接口（由 Agent.Providers.TestProvider 实现）。
/// 用于让 AI 自愈 Agent 复用执行链上真实的 TestProvider 实例，
/// 避免工厂内部 new 一个空实例导致 AI 看不到当前步骤/失败原因/历史。
/// </summary>
public interface ITestAgentContext
{
}
