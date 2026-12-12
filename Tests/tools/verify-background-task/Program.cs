using Core.Models;
using Shared.Services;
using Core.Services;
using System.IO;

// ════════════════════════════════════════════════════════════════
// verify-background-task — 后台任务服务（BackgroundTaskService）回归验证
//
// 覆盖状态栏入口/任务面板依赖的全部语义：
//   1 成功完成      Start → Running → Succeeded，列表新增在首位
//   2 异常失败      work 抛异常 → Failed 且 Error 有值（不冒泡到调用方）
//   3 用户取消      Cancel → Cancelled，work 内的 ct 被触发
//   4 取消幂等/越界 已结束的任务 Cancel 返回 false；运行中的 Remove 被拒绝
//   5 清理          ClearFinished 只清已结束的
//   6 计数           RunningCount/HasRunning 随状态变化
//
// 说明：控制台环境 Application.Current 为 null，OnUi 直接执行——
//   正好可以验证"没有 WPF 应用时服务也不会炸"。
//
// 用法: dotnet run --project Tests/tools/verify-background-task
// 退出码: 0=全部通过  1=断言失败
// ════════════════════════════════════════════════════════════════

var stdout = new StreamWriter(Console.OpenStandardOutput()) { AutoFlush = true };
Console.SetOut(stdout);

int pass = 0, fail = 0;
void Check(bool ok, string name, string detail)
{
    Console.WriteLine($"  [{(ok ? "PASS" : "FAIL")}] {name} — {detail}");
    if (ok) pass++; else fail++;
}

static async Task WaitUntil(Func<bool> cond, int timeoutMs = 3000)
{
    var start = Environment.TickCount64;
    while (!cond())
    {
        if (Environment.TickCount64 - start > timeoutMs) return;
        await Task.Delay(20);
    }
}

var service = new BackgroundTaskService();
int changed = 0;
service.TasksChanged += (_, _) => changed++;

// ── 1 成功完成 ──────────────────────────────────────────────────
{
    Console.WriteLine("\n[1] 成功完成");
    var task = service.Start("生成测试用例", "生成", async (t, ct) =>
    {
        t.Detail = "调用 AI…";
        await Task.Delay(60, ct);
        t.Progress = 100;
    });

    Check(task.State == BackgroundTaskState.Running, "启动即 Running", task.State.ToString());
    Check(service.RunningCount == 1, "RunningCount=1", service.RunningCount.ToString());
    Check(service.Tasks[0] == task, "新任务插在列表首位", $"count={service.Tasks.Count}");

    await WaitUntil(() => task.IsFinished);

    Check(task.State == BackgroundTaskState.Succeeded, "完成后 Succeeded", task.State.ToString());
    Check(task.Progress == 100, "进度 100", task.Progress.ToString());
    Check(task.CompletedAt is not null, "记录完成时间", task.CompletedAt?.ToString("HH:mm:ss") ?? "null");
    Check(service.RunningCount == 0 && !service.HasRunning, "计数归零", service.RunningCount.ToString());
    Check(changed > 0, "TasksChanged 已触发", $"changed={changed}");
}

// ── 2 异常失败 ──────────────────────────────────────────────────
{
    Console.WriteLine("\n[2] 异常失败");
    var task = service.Start("生成测试报告", "生成", async (t, ct) =>
    {
        await Task.Delay(30, ct);
        throw new InvalidOperationException("AI 返回为空");
    });

    await WaitUntil(() => task.IsFinished);

    Check(task.State == BackgroundTaskState.Failed, "异常 → Failed", task.State.ToString());
    Check(task.Error == "AI 返回为空", "Error 记录异常消息", task.Error ?? "null");
}

// ── 3 用户取消 ──────────────────────────────────────────────────
{
    Console.WriteLine("\n[3] 用户取消");
    var ctObserved = false;

    var task = service.Start("生成测试方案", "生成", async (t, ct) =>
    {
        try
        {
            await Task.Delay(5000, ct);
        }
        catch (OperationCanceledException)
        {
            ctObserved = true;
            throw;
        }
    });

    await Task.Delay(50);
    var ok = service.Cancel(task.Id);
    await WaitUntil(() => task.IsFinished);

    Check(ok, "Cancel 返回 true", ok.ToString());
    Check(ctObserved, "work 内 token 被触发", ctObserved.ToString());
    Check(task.State == BackgroundTaskState.Cancelled, "状态 Cancelled", task.State.ToString());
    Check(!task.CanCancel, "已结束不可再取消", task.CanCancel.ToString());
    Check(!service.Cancel(task.Id), "重复 Cancel 返回 false", "false");
}

// ── 4 运行中不允许移除 ──────────────────────────────────────────
{
    Console.WriteLine("\n[4] 运行中不可移除");
    var gate = new TaskCompletionSource();
    var task = service.Start("执行测试", "执行", async (t, ct) => await gate.Task);

    Check(!service.Remove(task.Id), "运行中 Remove 被拒绝", "false");

    gate.SetResult();
    await WaitUntil(() => task.IsFinished);

    Check(service.Remove(task.Id), "结束后可移除", "true");
    Check(!service.Tasks.Contains(task), "已从列表移除", $"count={service.Tasks.Count}");
}

// ── 5 清理已完成 ────────────────────────────────────────────────
{
    Console.WriteLine("\n[5] ClearFinished");
    var before = service.Tasks.Count;
    var finished = service.Tasks.Count(t => t.IsFinished);

    service.ClearFinished();

    Check(service.Tasks.Count == before - finished, "只清已结束的任务",
        $"{before} → {service.Tasks.Count}（finished={finished}）");
    Check(service.Tasks.All(t => !t.IsFinished), "剩余全部未结束", "ok");
}

// ── 6 状态派生属性 ──────────────────────────────────────────────
{
    Console.WriteLine("\n[6] 状态派生属性");
    var task = new BackgroundTask("x", "y");
    var fired = new List<string>();
    task.PropertyChanged += (_, e) => { if (e.PropertyName is not null) fired.Add(e.PropertyName); };

    task.State = BackgroundTaskState.Failed;

    Check(fired.Contains(nameof(BackgroundTask.StateText)), "StateText 已通知", string.Join(",", fired));
    Check(fired.Contains(nameof(BackgroundTask.CanCancel)), "CanCancel 已通知", string.Join(",", fired));
    Check(task.StateColor == "#F44747", "失败色为红", task.StateColor);
}

Console.WriteLine($"\n═══ 结果：{pass} 通过 / {fail} 失败 ═══");
return fail == 0 ? 0 : 1;
