using Agent.Tools;
using Core.Enums;
using Core.Interfaces;
using Microsoft.Agents.AI;

namespace Agent.Providers;

public sealed class EngineStatusProvider : OnDemandContextProvider
{
    private readonly IEngineStatusInterface _engine;
    public EngineStatusProvider(IEngineStatusInterface engine) => _engine = engine;

    protected override string[][] TriggerGroups => IntentLexicon.Groups(IntentLexicon.CtxEngine);

    protected override ValueTask<AIContext> ProvideAIContextAsync(
        InvokingContext context, CancellationToken ct = default)
    {
        if (!IsTriggered(ExtractUserText(context)))
            return ValueTask.FromResult(new AIContext());

        // 引擎状态是动态的，每轮必须刷新，但格式要足够紧凑
        var status = _engine.CurrentStatus switch
        {
            EngineStatus.Idle => "空闲(可启动)",
            EngineStatus.Running => $"运行中[{_engine.RunningTaskName}](禁止重复启动)",
            EngineStatus.Paused => $"已暂停[{_engine.RunningTaskName}](可继续或终止)",
            _ => _engine.CurrentStatus.ToString()
        };

        return ValueTask.FromResult(new AIContext
        {
            Instructions = $"[引擎] {status}"
        });
    }

    protected override ValueTask StoreAIContextAsync(
    InvokedContext context, CancellationToken ct = default)
    => ValueTask.CompletedTask;
}

