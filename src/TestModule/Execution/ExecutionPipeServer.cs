using System.IO;
using System.IO.Pipes;
using System.Text;
using System.Windows;
using Core.Models;
using Newtonsoft.Json;
using Shared.Services;
using Core.Services;

namespace TestModule.Execution;

/// <summary>
/// 桌面产品侧的「协同执行后端」（2026-11-22）。
///
/// <para><b>为什么要它</b>：执行链在 <c>TestRunViewModel</c>（4907 行，与界面/失败放行/截图
/// 强耦合），独立 Agent 宿主里没有执行器。与其把执行器从 UI 里抽出来（3~5 人日，还要重新定义
/// 无人值守语义），不如让**开着的产品**当执行后端：网页发起 → 管道 → 这里 → 真实执行。</para>
///
/// <para><b>一次只处理一个连接</b>：跑用例本来就是独占资源（<c>ResourceArbiter</c> 的 test-exec），
/// 并发连接只会互相打断，不如让第二个请求老实排队等第一个跑完。</para>
/// </summary>
public static class ExecutionPipeServer
{
    private static CancellationTokenSource? _cts;
    private static Task? _loop;

    public static bool IsRunning => _loop is { IsCompleted: false };

    public static void Start()
    {
        if (IsRunning) return;

        _cts = new CancellationTokenSource();
        _loop = Task.Run(() => LoopAsync(_cts.Token));

        LogService.Instance.AddLog("ExecServer",
            $"协同执行后端已启动（命名管道 {RemoteExecPipe.Name}）：网页上的「跑用例」会转到这里执行", "notice");
    }

    public static void Stop()
    {
        try { _cts?.Cancel(); } catch { }
        _cts = null;
        _loop = null;
    }

    private static async Task LoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            NamedPipeServerStream? server = null;
            try
            {
                server = new NamedPipeServerStream(
                    RemoteExecPipe.Name,
                    PipeDirection.InOut,
                    NamedPipeServerStream.MaxAllowedServerInstances,
                    PipeTransmissionMode.Byte,
                    PipeOptions.Asynchronous);

                await server.WaitForConnectionAsync(ct).ConfigureAwait(false);

                // 交给处理函数，由它负责 Dispose（这里是"交出去"，不能再 using）
                var owned = server;
                server = null;
                await HandleAsync(owned, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex)
            {
                LogService.Instance.AddLog("ExecServer", $"管道服务异常：{ex.Message}", "warning");
                try { await Task.Delay(1000, ct).ConfigureAwait(false); } catch { break; }
            }
            finally
            {
                server?.Dispose();
            }
        }
    }

    private static async Task HandleAsync(NamedPipeServerStream server, CancellationToken ct)
    {
        using (server)
        {
            try
            {
                using var reader = new StreamReader(server, Encoding.UTF8, leaveOpen: true);
                using var writer = new StreamWriter(server, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true };

                using var readCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                readCts.CancelAfter(TimeSpan.FromSeconds(10));

                var line = await reader.ReadLineAsync(readCts.Token).ConfigureAwait(false);
                if (string.IsNullOrWhiteSpace(line)) return;

                RemoteExecRequest? request;
                try
                {
                    request = JsonConvert.DeserializeObject<RemoteExecRequest>(line);
                }
                catch (Exception ex)
                {
                    await writer.WriteLineAsync(SerializeForPipe(
                        RemoteExecResponse.Fail("?", $"请求不是合法 JSON：{ex.Message}"))).ConfigureAwait(false);
                    return;
                }

                if (request is null)
                {
                    await writer.WriteLineAsync(SerializeForPipe(
                        RemoteExecResponse.Fail("?", "请求为空"))).ConfigureAwait(false);
                    return;
                }

                var response = await DispatchAsync(request, ct).ConfigureAwait(false);
                await writer.WriteLineAsync(SerializeForPipe(response)).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                // 客户端断了不能把服务打停；记一条就继续接下一个
                LogService.Instance.AddLog("ExecServer", $"处理执行请求失败：{ex.Message}", "warning");
            }
        }
    }

    /// <summary>
    /// 管道是「一行一个 JSON」（<see cref="PipeExecBackend"/> 用 ReadLine）。
    /// ★★★ 必须显式 Formatting.None：产品的 JsonConvert.DefaultSettings 实测被设成 Indented，
    /// 用默认重载会写出多行 JSON —— 客户端只读到第一行 "{"，报
    /// "Unexpected end when reading JSON"，现象是"执行后端通信失败"但服务端日志干净。
    /// </summary>
    public static string SerializeForPipe(object value)
        => JsonConvert.SerializeObject(value, Formatting.None);

    private static async Task<RemoteExecResponse> DispatchAsync(RemoteExecRequest req, CancellationToken ct)
    {
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is null)
            return RemoteExecResponse.Fail(req.Id, "桌面产品没有 UI 线程，无法执行。");

        // ★ 2026-12-05（打开文件协同）：open 不依赖执行器 vm —— 打开文件是资源面板的事，
        //   用户没打开「功能测试」页也该能打开。所以放在下面的 vm 空检查之前。
        if ((req.Op ?? "").Trim().ToLowerInvariant() == "open")
        {
            if (string.IsNullOrWhiteSpace(req.FilePath))
                return RemoteExecResponse.Fail(req.Id, "open 请求缺少 FilePath。");

            if (!File.Exists(req.FilePath))
                return RemoteExecResponse.Fail(req.Id, $"文件不存在：{req.FilePath}");

            // 必须在 UI 线程发布：ExplorerPanelViewModel 的订阅者用 Dispatcher.InvokeAsync
            // 切回 UI 线程打开，这里同步等它把事件 Publish 出去即可。
            var opened = OnUi(dispatcher, () => TestRunHost.TryOpenFile(req.FilePath!));
            return opened
                ? new RemoteExecResponse(req.Id, true, false, $"已在桌面产品内置编辑器打开：{req.FilePath}")
                : RemoteExecResponse.Fail(req.Id,
                    "桌面产品的资源面板还没准备好（打开句柄未注册）：请先打开产品主窗口，再重试。");
        }

        var vm = TestRunHost.Current;
        if (vm is null)
            return RemoteExecResponse.Fail(req.Id,
                "桌面产品的「功能测试」页还没创建（执行器未就绪）：先在产品里打开该页面，再重试。");

        switch ((req.Op ?? "").Trim().ToLowerInvariant())
        {
            case "status":
            {
                var snap = OnUi(dispatcher, () => vm.CurrentRunSummary());
                return ToResponse(req.Id, snap);
            }

            case "stop":
            {
                OnUi(dispatcher, () => { vm.RequestStopForRemote(); return true; });
                return new RemoteExecResponse(req.Id, true, vm.IsRunning, "已发出停止指令（等待当前步骤结束）。");
            }

            case "run":
            {
                var tcs = new TaskCompletionSource<(bool Started, string Message, TestRunSummary? Summary)>(
                    TaskCreationOptions.RunContinuationsAsynchronously);

                // RunQueueAsync 内部有 Application.Current.Dispatcher.Invoke，
                // 必须从 UI 线程发起，否则死锁。
                dispatcher.BeginInvoke(new Action(async () =>
                {
                    try
                    {
                        tcs.TrySetResult(await vm.RunByNamesAsync(req.Cases, req.Unattended).ConfigureAwait(true));
                    }
                    catch (Exception ex)
                    {
                        tcs.TrySetException(ex);
                    }
                }));

                var wait = TimeSpan.FromSeconds(Math.Clamp(req.WaitSeconds, 10, 1800));
                var finished = await Task.WhenAny(tcs.Task, Task.Delay(wait, ct)).ConfigureAwait(false);

                if (finished == tcs.Task)
                {
                    var (started, message, summary) = await tcs.Task.ConfigureAwait(false);
                    if (!started) return RemoteExecResponse.Fail(req.Id, message);
                    return ToResponse(req.Id, summary);
                }

                // 超时 = 还没跑完，不是失败：回一份进度快照，让调用方去查状态而不是重发
                var running = OnUi(dispatcher, () => vm.CurrentRunSummary());
                var resp = ToResponse(req.Id, running);
                return resp with
                {
                    Running = true,
                    Message = $"{resp.Message}（已等待 {wait.TotalSeconds:F0}s 仍未结束，可用状态查询继续跟进）",
                };
            }

            default:
                return RemoteExecResponse.Fail(req.Id, $"不认识的操作 [{req.Op}]，支持 run / status / stop / open。");
        }
    }

    private static T OnUi<T>(System.Windows.Threading.Dispatcher dispatcher, Func<T> action)
        => dispatcher.CheckAccess() ? action() : dispatcher.Invoke(action);

    private static RemoteExecResponse ToResponse(string id, TestRunSummary? summary)
    {
        if (summary is null)
            return new RemoteExecResponse(id, true, false, "还没有执行记录。");

        return new RemoteExecResponse(
            id,
            true,
            summary.Running,
            summary.Describe(),
            summary.Total,
            summary.Passed,
            summary.Failed,
            summary.Skipped,
            summary.Completed);
    }
}
