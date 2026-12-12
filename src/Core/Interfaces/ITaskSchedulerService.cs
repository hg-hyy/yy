using Core.Models;

namespace Core.Interfaces;

public interface ITaskSchedulerService
{
    /// <param name="intervalMinutes">重复间隔（分钟）。0 = 单次（默认）；&gt;0 = 每 N 分钟重复，执行完自动排下一次。</param>
    string AddTask(string name, DateTime time, string toolName, object args, int intervalMinutes = 0);
    bool CancelTask(string taskId);
    List<ScheduledTask> GetTasks();
    void Start();
}

