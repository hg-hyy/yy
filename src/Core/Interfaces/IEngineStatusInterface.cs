using Core.Enums;

namespace Core.Interfaces;

public interface IEngineStatusInterface
{
    EngineStatus CurrentStatus { get; }
    string RunningTaskName { get; }
}