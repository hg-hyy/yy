using Newtonsoft.Json;
using Core.Services;
using System.Net;
using System.Text;


namespace Tools.Services;

public class HttpServerService
{
    private readonly HttpListener _listener;
    private CancellationTokenSource _cts;

    public string Url { get; }

    public HttpServerService(string url = "http://127.0.0.1:5566/")
    {
        Url = url;
        _listener = new HttpListener();
        _listener.Prefixes.Add(url);
    }

    public void Start()
    {
        _cts = new CancellationTokenSource();
        _listener.Start();

        Task.Run(() => ListenLoop(_cts.Token));
        LogService.Instance.AddLog("HttpServer", $"Mock Server start at: {Url}", "notice");
    }

    public void Stop()
    {
        _cts.Cancel();
        _listener.Stop();
    }

    private async Task ListenLoop(CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            var context = await _listener.GetContextAsync();
            _ = Task.Run(() => HandleRequest(context));
        }
    }

    private async Task HandleRequest(HttpListenerContext context)
    {
        var request = context.Request;
        var response = context.Response;

        string result = "";

        try
        {
            var path = request.Url.AbsolutePath.ToLower();

            switch (path)
            {
                case "/login":
                    result = HandleLogin(request);
                    break;

                case "/balance":
                    result = HandleBalance(request);
                    break;

                case "/delete":
                    result = HandleDelete(request);
                    break;

                default:
                    response.StatusCode = 404;
                    result = JsonConvert.SerializeObject(new { message = "Not Found" });
                    break;
            }
        }
        catch (Exception ex)
        {
            response.StatusCode = 500;
            result = JsonConvert.SerializeObject(new { error = ex.Message });
        }

        var buffer = Encoding.UTF8.GetBytes(result);
        response.ContentType = "application/json";
        response.ContentLength64 = buffer.Length;

        await response.OutputStream.WriteAsync(buffer, 0, buffer.Length);
        response.Close();
    }

    // ================= 接口实现 =================
    private string HandleLogin(HttpListenerRequest request)
    {
        if (request.HttpMethod != "POST")
            return JsonConvert.SerializeObject(new { error = "Method Not Allowed" });

        // 模拟登录成功
        return JsonConvert.SerializeObject(new
        {
            code = 0,
            message = "登录成功",
            token = "mock-token-123"
        });
    }

    private string HandleBalance(HttpListenerRequest request)
    {
        if (request.HttpMethod != "GET")
            return JsonConvert.SerializeObject(new { error = "Method Not Allowed" });

        var auth = request.Headers["Authorization"];

        if (string.IsNullOrEmpty(auth))
        {
            return JsonConvert.SerializeObject(new
            {
                code = 401,
                message = "未授权"
            });
        }

        // 模拟余额
        return JsonConvert.SerializeObject(new
        {
            code = 0,
            balance = 100.50
        });
    }

    private string HandleDelete(HttpListenerRequest request)
    {
        if (request.HttpMethod != "DELETE")
            return JsonConvert.SerializeObject(new { error = "Method Not Allowed" });

        return JsonConvert.SerializeObject(new
        {
            code = 0,
            message = "删除成功"
        });
    }
}