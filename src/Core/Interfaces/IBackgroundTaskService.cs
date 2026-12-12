using Core.Models;
using System.Collections.ObjectModel;

namespace Core.Interfaces;

/// <summary>
/// 后台任务调度服务。把"点了生成/执行后要跑几十秒"的长任务登记成可观察的条目，
/// 供状态栏角标与任务面板展示、取消。
///
/// 线程模型（重要）：
/// <see cref="Start"/> 必须在 UI 线程调用；任务体（work 委托）在该 UI 上下文中以 async 方式执行，
/// 与旧的 `_ = GenerateXxxAsync()` 完全一致——生成链里那些 `IEventAggregator.Publish`、
/// `StorageService.Save*` 都假定自己在 UI 线程，改用 Task.Run 会立刻炸跨线程 UI 更新。
/// "后台"在这里的语义是"不阻塞用户操作、非模态、可取消"，不是"换线程池"。
/// </summary>
public interface IBackgroundTaskService
{
    /// <summary>全部任务（新的在前）。绑定到 UI 时只读使用。</summary>
    ObservableCollection<BackgroundTask> Tasks { get; }

    /// <summary>运行中 + 排队中的任务数。</summary>
    int RunningCount { get; }

    /// <summary>是否还有未结束的任务。</summary>
    bool HasRunning { get; }

    /// <summary>任务集合或任一任务状态变化时触发（供角标刷新）。</summary>
    event EventHandler? TasksChanged;

    /// <summary>
    /// 登记并启动一个后台任务。
    /// </summary>
    /// <param name="title">任务标题（如"生成测试用例"）。</param>
    /// <param name="category">分类（如"生成"）。</param>
    /// <param name="work">
    /// 任务体。抛异常 → 任务标记失败并记录 Error；抛 OperationCanceledException → 标记已取消。
    /// 任务体应主动检查 <c>ct</c>，否则取消只能等到它自己结束。
    /// </param>
    BackgroundTask Start(string title, string category, Func<BackgroundTask, CancellationToken, Task> work);

    /// <summary>请求取消。返回 false 表示任务不存在或已结束。</summary>
    bool Cancel(string taskId);

    /// <summary>取消所有未结束的任务。</summary>
    void CancelAll();

    /// <summary>从列表移除（仅限已结束的任务）。</summary>
    bool Remove(string taskId);

    /// <summary>清空已结束的任务。</summary>
    void ClearFinished();
}
