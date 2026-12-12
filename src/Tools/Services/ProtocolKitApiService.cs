using System.Diagnostics;
using Core.Enums;
using Core.Models;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Core.Services;

namespace Tools.Services;

/// <summary>
/// 接口测试里的「ProtocolKit 协议」类请求：一个实现服务所有已注册协议。
/// 字段语义固定为 —— 方法＝协议的操作、URL＝点位地址、Body＝写入值、参数表＝连接参数（host/port/unitId…），
/// 键名与合法操作全部来自该协议的描述子，所以以后加协议只写 provider，这里和界面都不用改。
/// </summary>
public class ProtocolKitApiService : IProtocolService
{
    private readonly ProtocolStepRunner _runner = new("API 测试");

    public bool IsConnected => _runner.SessionKeys.Count > 0;

    public async Task ExecuteAsync(ApiRequestModel request, ApiResponseModel response, CancellationToken ct)
    {
        response.Status = ApiTestStatus.Running;
        response.AssertionResults.Clear();

        var args = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
        {
            ["protocol"] = request.ProtocolKey,
            ["operation"] = request.Method,
            ["connection"] = "api",
            ["address"] = request.Url?.Trim() ?? "",
            ["value"] = (request.Body ?? "").Trim(),
        };

        // 参数表＝连接参数：描述子里有默认值的键由 ProtocolCall 补齐，这里只传用户显式填的
        foreach (var p in request.Params ?? new())
        {
            if (p == null || !p.IsEnabled || string.IsNullOrWhiteSpace(p.Key)) continue;
            args[p.Key.Trim()] = p.Value ?? "";
        }

        var sw = Stopwatch.StartNew();
        var (ok, text, result) = await _runner.RunDetailedAsync(args, ct);
        sw.Stop();

        response.ElapsedMilliseconds = sw.ElapsedMilliseconds;
        response.StatusCode = ok ? 200 : 500;
        response.StatusDescription = text;
        response.RawBody = BuildBody(result);
        response.PrettyBody = response.RawBody;
        response.IsConnected = IsConnected;
        response.MessageStream.Add(new ApiMessageModel
        {
            Direction = MessageDirection.Outbound,
            Content = $"{request.ProtocolKey}.{request.Method} → {text}",
            Timestamp = DateTime.Now,
        });

        HttpService.RunAssertions(request, response);
        bool assertionsPassed = !response.AssertionResults.Any(a => !a.Passed);
        response.Status = ok && assertionsPassed ? ApiTestStatus.Success : ApiTestStatus.Failed;
    }

    /// <summary>把协议层的主值/原文/解码结果摊成 JSON，断言就能按 body 里的字段取。</summary>
    private static string BuildBody(ProtocolKit.ProtocolResult? r)
    {
        if (r == null) return "";
        if (r.Outputs.Count == 0) return r.Text;
        var obj = new JObject();
        foreach (var (k, v) in r.Outputs) obj[k] = v;
        return obj.ToString(Formatting.None);
    }

    public Task DisconnectAsync()
    {
        _runner.CloseSessions();
        return Task.CompletedTask;
    }

    public ValueTask DisposeAsync()
    {
        _runner.CloseSessions();
        return ValueTask.CompletedTask;
    }
}
