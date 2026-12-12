using Agent.Providers;
using Core.Enums;
using Core.Interfaces;

namespace Agent.Services;

public  class EngineStatusService : IEngineStatusInterface
{
    private readonly TestBridgeProvider _bridge;

    public EngineStatusService(TestBridgeProvider bridge) => _bridge = bridge;

    public EngineStatus CurrentStatus =>
        _bridge.IsExecutionRunning ? EngineStatus.Running : EngineStatus.Idle;

    public string RunningTaskName =>
        _bridge.IsExecutionRunning ? "测试任务进行中" : "无测试任务";
}
