using System.IO.Pipes;
using System.Text;
using Agent.Web;
using Core.Models;
using FluentAssertions;
using Newtonsoft.Json;
using Xunit;

namespace StudioTest;

/// <summary>
/// 协同执行的宿主侧（2026-11-22）。
///
/// <para>钉住三件必须分开的事，否则现场只会看到"点了没反应"：</para>
/// <list type="number">
/// <item>桌面没开 ⇒ 立刻说"桌面没在运行"，不许静默等到 90 秒；</item>
/// <item>桌面回了结果 ⇒ 条数/通过/失败原样带回（模型要靠它汇报）；</item>
/// <item>桌面接了但不回 ⇒ 说"已下发但没等到结果，去查状态"，不许让调用方以为失败重发。</item>
/// </list>
/// </summary>
public class PipeExecBackendTests
{
    private static string PipeName => RemoteExecPipe.Name;

    [Fact(DisplayName = "正常往返：请求带 id，响应字段原样回传")]
    public async Task RoundTrip_ReturnsServerResponse()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        var server = Task.Run(async () =>
        {
            using var pipe = new NamedPipeServerStream(PipeName, PipeDirection.InOut, 1,
                PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
            await pipe.WaitForConnectionAsync(cts.Token);

            using var reader = new StreamReader(pipe, Encoding.UTF8, leaveOpen: true);
            using var writer = new StreamWriter(pipe, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true };

            var line = await reader.ReadLineAsync(cts.Token);
            var request = JsonConvert.DeserializeObject<RemoteExecRequest>(line!)!;

            request.Op.Should().Be("run");
            request.Cases.Should().Equal("TC_001");

            await writer.WriteLineAsync(JsonConvert.SerializeObject(
                new RemoteExecResponse(request.Id, true, false, "跑完了：12 条，9 通过", 12, 9, 2, 1)));
        }, cts.Token);

        var backend = new PipeExecBackend(readTimeoutMs: 5000);
        var request = new RemoteExecRequest("abc123", "run", ["TC_001"], true, 10);

        var response = await backend.SendAsync(request);

        await server;
        response.Ok.Should().BeTrue();
        response.Id.Should().Be("abc123");
        response.Total.Should().Be(12);
        response.Passed.Should().Be(9);
        response.Failed.Should().Be(2);
        response.Skipped.Should().Be(1);
        response.Message.Should().Contain("9 通过");
    }

    [Fact(DisplayName = "桌面没开：明确说「产品没在运行」，而不是静默等到超时")]
    public async Task NoServer_ReportsDesktopNotRunning()
    {
        // 没有服务端在监听：连接会立刻失败（Windows 上 pipe not found）
        var backend = new PipeExecBackend(connectTimeoutMs: 800);
        var request = new RemoteExecRequest("nope", "run", null, true, 10);

        var sw = System.Diagnostics.Stopwatch.StartNew();
        var response = await backend.SendAsync(request);
        sw.Stop();

        response.Ok.Should().BeFalse();
        response.Message.Should().Contain("桌面产品没有在运行");
        sw.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(5), "连不上要立刻说清，不能等到 waitSeconds");
    }

    [Fact(DisplayName = "服务端接了不回：说「已下发，稍后查状态」，不当失败重发")]
    public async Task ServerSilent_ReportsPendingNotFailure()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        var server = Task.Run(async () =>
        {
            using var pipe = new NamedPipeServerStream(PipeName, PipeDirection.InOut, 1,
                PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
            await pipe.WaitForConnectionAsync(cts.Token);

            using var reader = new StreamReader(pipe, Encoding.UTF8, leaveOpen: true);
            await reader.ReadLineAsync(cts.Token);   // 收下请求，故意不回
            await Task.Delay(2000, cts.Token);
        }, cts.Token);

        var backend = new PipeExecBackend(readTimeoutMs: 500);   // 读超时 0.5s
        var response = await backend.SendAsync(new RemoteExecRequest("slow", "run", null, true, 10));

        await server;
        response.Ok.Should().BeFalse();
        response.Message.Should().Contain("已下发执行");
        response.Message.Should().Contain("不要重复启动");
    }
}
