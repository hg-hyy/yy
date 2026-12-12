using System.Runtime.Versioning;
using System.ServiceProcess;

namespace AgentHost;

/// <summary>
/// Windows 服务外壳（2026-11-21）。
///
/// <para>为什么内置服务支持而不是靠 NSSM：少一个外部依赖，而且 <c>sc.exe</c> 注册的
/// binPath 里能直接写 <c>--service</c>，参数与安装脚本一一对应，排查时只看注册表就知道怎么起的。</para>
///
/// <para>停止语义：<c>OnStop</c> 取消 token，等主流程把 Agent 实例释放完再返回；
/// 超过 20 秒就放手——服务管理器会认为它停了，但至少不会挂住整个 SCM。</para>
/// </summary>
// ★ 2026-12-06：整类都是 Windows 语义（ServiceBase / SCM）。标在类上，
//   否则 linux-x64 发布时 CA1416 会把每处 ServiceBase 成员都报一遍（实测 8 条），
//   而运行期在 Linux 上 `--service` 直接 PlatformNotSupportedException。
[SupportedOSPlatform("windows")]
internal sealed class AgentHostService : ServiceBase
{
    private readonly HostOptions _options;
    private readonly CancellationTokenSource _shutdown = new();
    private Task<int>? _running;

    public AgentHostService(HostOptions options)
    {
        _options = options;
        ServiceName = "TestStudioAgentHost";
        CanStop = true;
        CanShutdown = true;
        AutoLog = true;
    }

    protected override void OnStart(string[] args)
    {
        HostLog.Write("服务启动");

        // ★ 2026-11-22：等"真的在监听"再返回。
        //   原实现 Task.Run 后立刻返回 ⇒ 配置缺失/端口被占/初始化异常时服务仍显示
        //   "正在运行"，而端口上什么都没有 —— 现场表现是"服务在跑但网页打不开"，
        //   排查方向全错。SCM 只给 30 秒，这里最多等 25 秒，起不来就抛异常标记启动失败。
        var ready = new ManualResetEventSlim(false);
        _running = Task.Run(() => HostRunner.RunAsync(_options, _shutdown.Token, () => ready.Set()));

        if (!ready.Wait(TimeSpan.FromSeconds(25)))
        {
            var reason = _running.IsFaulted
                ? $"：{_running.Exception?.GetBaseException().Message}"
                : "（25 秒内未完成初始化与端口监听）";

            HostLog.Write($"服务启动失败{reason}");
            throw new InvalidOperationException($"TestStudio Agent Host 未能就绪{reason}");
        }

        HostLog.Write("服务已就绪");
    }

    protected override void OnStop()
    {
        HostLog.Write("服务停止：正在取消...");
        try
        {
            _shutdown.Cancel();
            _running?.Wait(TimeSpan.FromSeconds(20));
        }
        catch (Exception ex)
        {
            HostLog.Write($"停止时异常（已忽略）：{ex.Message}");
        }
    }

    protected override void OnShutdown()
    {
        // 机器关机：走同一条停止路径，避免 Agent 实例被硬切
        OnStop();
        base.OnShutdown();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _shutdown.Dispose();
        }
        base.Dispose(disposing);
    }
}
