using Agent.Tools;
using Core.Interfaces;
using Microsoft.Agents.AI;

namespace Agent.Providers;

/// <summary>
/// 按需注入设置页配置的 UI 自动化偏好（工具 / 语言 / 设计模式 / 定位策略 / 缺陷系统）。
///
/// ★ 2026-10-31：**取消指纹去重**。
///   旧实现的注释是"偏好未变时跳过——LLM 已从上一轮回复中记住了这些设置"。
///   这个前提不成立：Instructions 不进历史，模型只有在**自己恰好复述过**的情况下
///   才记得，而复述与否完全不可控。于是同一句"给我写个 Playwright 脚本"，
///   第 1 轮按配置走、第 3 轮可能就开始自己编语言和定位策略。
///   偏好是硬约束，必须每轮在场。
/// </summary>
public sealed class AutomationPreferencesProvider : OnDemandContextProvider
{
    private readonly IStorageService _storage;
    public AutomationPreferencesProvider(IStorageService storage) => _storage = storage;

    protected override string[][] TriggerGroups => IntentLexicon.Groups(IntentLexicon.CtxAutomation);

    protected override ValueTask<AIContext> ProvideAIContextAsync(
        InvokingContext context, CancellationToken ct = default)
    {
        if (!IsTriggered(ExtractUserText(context)))
            return ValueTask.FromResult(new AIContext());

        var p = _storage.ConfigModel.AutomationPreferences;

        return ValueTask.FromResult(new AIContext
        {
            Instructions = $"[UI自动化] 工具:{p.TargetTool} 语言:{p.Language}" +
                           $" 模式:{p.DesignPattern} 定位:{p.LocatorStrategy}" +
                           $" 缺陷:{p.DefectManagement}"
        });
    }
}
