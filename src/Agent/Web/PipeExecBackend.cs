using System.IO.Pipes;
using System.Text;
using Core.Interfaces;
using Core.Models;
using Newtonsoft.Json;

namespace Agent.Web;

/// <summary>
/// 通过命名管道调用桌面产品的执行后端（2026-11-22）。
///
/// <para><b>为什么不是 HTTP</b>：不占端口、不用配防火墙、不用管令牌；
/// 两个进程在同一台机器上，管道天然只有本机可连。</para>
///
/// <para><b>超时分两段</b>：连接 3 秒（桌面没开就该立刻说清），
/// 读响应 <c>waitSeconds + 60</c>（服务端会一直等到这轮跑完或超时）。
/// 混成一个超时的话，"桌面没开"要对着一分半的空白等，谁都以为是卡住了。</para>
/// </summary>
public sealed class PipeExecBackend : IRemoteExecBackend
{
    private readonly Action<string>? _log;
    private readonly int _connectTimeoutMs;
    private readonly int? _readTimeoutMs;

    /// <param name="log">可选日志。</param>
    /// <param name="connectTimeoutMs">连接超时（默认 3s：桌面没开就该立刻说清）。</param>
    /// <param name="readTimeoutMs">读响应超时覆盖值（不传＝按 <c>waitSeconds + 60</c>）；单测用。</param>
    public PipeExecBackend(Action<string>? log = null, int connectTimeoutMs = 3000, int? readTimeoutMs = null)
    {
        _log = log;
        _connectTimeoutMs = Math.Max(500, connectTimeoutMs);
        _readTimeoutMs = readTimeoutMs;
    }

    public string Name => "桌面产品（协同执行）";

    public async Task<RemoteExecResponse> SendAsync(RemoteExecRequest request, CancellationToken ct = default)
    {
        var id = request.Id;

        using var pipe = new NamedPipeClientStream(".", RemoteExecPipe.Name, PipeDirection.InOut, PipeOptions.Asynchronous);

        try
        {
            using (var connectCts = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                connectCts.CancelAfter(_connectTimeoutMs);
                await pipe.ConnectAsync(connectCts.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return RemoteExecResponse.Fail(id,
                "桌面产品没有在运行（协同执行需要先打开 TestStudio 产品窗口）。"
                + "本宿主自己没有执行引擎，无法在后台跑用例。");
        }
        catch (Exception ex)
        {
            return RemoteExecResponse.Fail(id, $"连接执行后端失败：{ex.Message}");
        }

        try
        {
            using var writer = new StreamWriter(pipe, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true };
            using var reader = new StreamReader(pipe, Encoding.UTF8, leaveOpen: true);

            await writer.WriteLineAsync(JsonConvert.SerializeObject(request)).ConfigureAwait(false);

            // 服务端可能一直等到这轮跑完：读的截止时间必须跟着 waitSeconds 走
            using var readCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            readCts.CancelAfter(_readTimeoutMs
                ?? (int)TimeSpan.FromSeconds(Math.Clamp(request.WaitSeconds, 10, 1800) + 60).TotalMilliseconds);

            var line = await reader.ReadLineAsync(readCts.Token).ConfigureAwait(false);

            if (string.IsNullOrWhiteSpace(line))
                return RemoteExecResponse.Fail(id, "执行后端没有返回内容（管道被提前关闭）。");

            var response = JsonConvert.DeserializeObject<RemoteExecResponse>(line);
            return response ?? RemoteExecResponse.Fail(id, "执行后端返回了无法解析的内容。");
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            _log?.Invoke($"[协同执行] {id} 等待响应超时（waitSeconds={request.WaitSeconds}）");
            return RemoteExecResponse.Fail(id,
                $"已下发执行，但 {request.WaitSeconds} 秒内没有收到结果。之后用 GetExecutionStatus 再查——不要重复启动同一批用例。");
        }
        catch (Exception ex)
        {
            return RemoteExecResponse.Fail(id, $"与执行后端通信失败：{ex.Message}");
        }
    }
}
