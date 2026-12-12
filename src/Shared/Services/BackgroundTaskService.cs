using Core.Services;
using Core.Interfaces;
using Core.Models;
using System.Collections.ObjectModel;
using System.Windows;

namespace Shared.Services;

/// <summary>
/// <see cref="IBackgroundTaskService"/> 实现（单例）。
///
/// 关键取舍：
/// 1) 任务体在调用方的 UI 上下文中执行（不 Task.Run）：生成链内部大量
///    `IEventAggregator.Publish` / 集合写操作都假定 UI 线程，换线程会立刻炸
///    "调用线程无法访问此对象"。所谓"后台"= 非模态、不阻塞用户操作、可取消。
/// 2) 所有集合变更强制回 UI 线程：ObservableCollection 的 CollectionChanged
///    在非 UI 线程触发会抛异常（或静默不刷新）。
/// 3) 取消句柄集中在 _cancellations，任务结束时务必释放，否则长会话下泄漏。
/// </summary>
public sealed class BackgroundTaskService : IBackgroundTaskService
{
    private readonly Dictionary<string, CancellationTokenSource> _cancellations = new();

    public ObservableCollection<BackgroundTask> Tasks { get; } = new();

    public int RunningCount => Tasks.Count(t => t.State is BackgroundTaskState.Pending or BackgroundTaskState.Running);

    public bool HasRunning => RunningCount > 0;

    public event EventHandler? TasksChanged;

    public BackgroundTask Start(string title, string category, Func<BackgroundTask, CancellationToken, Task> work)
    {
        var task = new BackgroundTask(title, category);
        var cts = new CancellationTokenSource();
        _cancellations[task.Id] = cts;

        OnUi(() =>
        {
            Tasks.Insert(0, task);   // 新任务在最上面
            RaiseChanged();
        });

        task.StartedAt = DateTime.Now;
        task.State = BackgroundTaskState.Running;
        task.Detail = "正在执行…";
        RaiseChanged();

        // 故意不 await：调用方（对话框按钮）要立刻返回；异常由 RunAsync 内部消化
        _ = RunAsync(task, work, cts);

        return task;
    }

    private async Task RunAsync(BackgroundTask task, Func<BackgroundTask, CancellationToken, Task> work, CancellationTokenSource cts)
    {
        try
        {
            // 让出一拍：Start 的调用方（生成对话框）先把自己关掉再开跑，
            // 否则任务体里同步的前置工作（读 PDF/Excel）会把对话框卡在原地。
            await Task.Yield();

            await work(task, cts.Token);

            Finish(task, cts.IsCancellationRequested ? BackgroundTaskState.Cancelled : BackgroundTaskState.Succeeded);
        }
        catch (OperationCanceledException)
        {
            Finish(task, BackgroundTaskState.Cancelled);
        }
        catch (Exception ex)
        {
            task.Error = ex.Message;
            task.Detail = ex.Message;
            Finish(task, BackgroundTaskState.Failed);
        }
        finally
        {
            _cancellations.Remove(task.Id);
            cts.Dispose();
        }
    }

    private void Finish(BackgroundTask task, BackgroundTaskState state)
    {
        OnUi(() =>
        {
            task.CompletedAt = DateTime.Now;
            task.State = state;

            if (state == BackgroundTaskState.Cancelled && string.IsNullOrEmpty(task.Error))
                task.Detail = "已取消";

            RaiseChanged();
        });
    }

    public bool Cancel(string taskId)
    {
        if (!_cancellations.TryGetValue(taskId, out var cts)) return false;
        if (cts.IsCancellationRequested) return true;

        cts.Cancel();

        var task = Tasks.FirstOrDefault(t => t.Id == taskId);
        if (task is not null)
        {
            task.Detail = "正在取消…";
            RaiseChanged();
        }

        return true;
    }

    public void CancelAll()
    {
        foreach (var id in _cancellations.Keys.ToList())
            Cancel(id);
    }

    public bool Remove(string taskId)
    {
        var task = Tasks.FirstOrDefault(t => t.Id == taskId);
        if (task is null) return false;

        // 运行中的任务不允许直接移除，必须先取消——否则用户会以为"没了"但 AI 还在烧 token
        if (!task.IsFinished) return false;

        OnUi(() =>
        {
            Tasks.Remove(task);
            RaiseChanged();
        });

        return true;
    }

    public void ClearFinished()
    {
        OnUi(() =>
        {
            foreach (var task in Tasks.Where(t => t.IsFinished).ToList())
                Tasks.Remove(task);

            RaiseChanged();
        });
    }

    private void RaiseChanged() => TasksChanged?.Invoke(this, EventArgs.Empty);

    /// <summary>把操作切到 UI 线程（无 Application 时——单测/控制台——直接执行）。</summary>
    private static void OnUi(Action action)
    {
        var dispatcher = Application.Current?.Dispatcher;

        if (dispatcher is null || dispatcher.CheckAccess())
        {
            action();
            return;
        }

        dispatcher.Invoke(action);
    }
}
