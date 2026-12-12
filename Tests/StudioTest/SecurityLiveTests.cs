using System.Text.Json;
using Core.Models;
using FluentAssertions;
using Tools.Services;
using Xunit;

namespace StudioTest;

/// <summary>
/// **真实环境连通性**（2026-11-19）。
///
/// <para><b>为什么要有这类测试</b>：GSA 的 envelope、AWVS 的账号口令登录、AppScan 的 MCP 握手 ——
/// 这三条都是"连得上才谈得上正确"的链路，纯单测只能证明解析逻辑对，证明不了协议对。
/// 这次现场给了三套真实服务，趁此把协议钉一遍。</para>
///
/// <para><b>凭据从哪来</b>：产品 bin 下的 `TestStudio/config.json`（运行时配置，不入 git）。
/// 代码里**不出现任何口令**；配置缺值时测试直接返回（换台机器不会红）。</para>
///
/// <para>这条不打 `[Collection]`：它自己起 HttpClient 与 MCP 客户端，不碰进程级静态表。</para>
/// </summary>
public class SecurityLiveTests
{
    private static readonly string ConfigPath = Path.Combine(
        AppContext.BaseDirectory, "..", "..", "..", "..", "..",
        "src", "TestStudio", "bin", "Debug", "net10.0-windows10.0.19041.0", "TestStudio", "config.json");

    /// <summary>读配置里的某一节；文件或节不存在时返回 null（测试据此跳过）。</summary>
    private static JsonElement? Section(string name)
    {
        try
        {
            string path = Path.GetFullPath(ConfigPath);
            if (!File.Exists(path)) return null;

            using var doc = JsonDocument.Parse(File.ReadAllText(path));
            return doc.RootElement.TryGetProperty(name, out var el) ? el.Clone() : null;
        }
        catch { return null; }
    }

    // ── GVM / GSA（192.168.3.38:9392）────────────────────────────────

    [Fact]
    public async Task Live_Gvm_Gsa_ConnectAndReadFeeds_AndTargets()
    {
        var el = Section("GvmConfig");
        if (el is null || string.IsNullOrWhiteSpace(el.Value.GetProperty("Host").GetString()))
            return;   // 没配环境：跳过

        var cfg = new GvmConfig
        {
            Host = el.Value.GetProperty("Host").GetString()!,
            Port = el.Value.GetProperty("Port").GetInt32(),
            Username = el.Value.GetProperty("Username").GetString() ?? "",
            Password = el.Value.GetProperty("Password").GetString() ?? "",
            TlsNoVerify = el.Value.TryGetProperty("TlsNoVerify", out var nv) && nv.GetBoolean(),
            AccessMode = (GvmAccessMode)el.Value.GetProperty("AccessMode").GetInt32(),
            GsaPort = el.Value.GetProperty("GsaPort").GetInt32(),
        };

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(120));
        var svc = new GvmService();

        var (ok, err) = await svc.ConnectAndAuthAsync(cfg, cts.Token);
        ok.Should().BeTrue($"GVM 连接失败：{err}");

        svc.ActiveMode.Should().Be(GvmAccessMode.Gsa, "配置指定 GSA，不该偷偷退回 GMP");

        // 这条验证的是"envelope 剥壳 + 版本解析"：gsad 27.x 只从登录响应给版本
        string version = await svc.GetVersionAsync(cts.Token);
        version.Should().NotBeNullOrWhiteSpace();
        Console.WriteLine($"[LIVE] GVM 已连接，协议版本 {version}，接入方式 {svc.ActiveMode}");

        // 漏洞库日期：报告里"库更新为 X"就是它
        string feed = await svc.GetFeedVersionAsync(cts.Token);
        Console.WriteLine($"[LIVE] NVT 漏洞库日期: {(feed.Length == 0 ? "(未取到)" : feed)}");

        // 目标与任务列表：验证 get_tasks/get_targets 的解析没被 envelope 弄空
        var targets = await svc.GetTargetsAsync(cts.Token);
        var tasks = await svc.GetTasksAsync(cts.Token);
        Console.WriteLine($"[LIVE] 目标 {targets.Count} 个，任务 {tasks.Count} 个");

        Console.WriteLine($"[LIVE] 目标清单已加载（含 192.168.3.246：{
            targets.Any(t => (t.Hosts ?? "").Contains("192.168.3.246"))}）");

        targets.Count.Should().BeGreaterThan(0, "现场已有扫描目标；为 0 说明 get_targets 解析空了");

        await svc.DisconnectAsync();
    }

    // ── AWVS（192.168.3.40:3443，账号口令）───────────────────────────

    [Fact]
    public async Task Live_Awvs_PasswordLogin()
    {
        var el = Section("AwvsConfig");
        if (el is null || string.IsNullOrWhiteSpace(el.Value.GetProperty("User").GetString()))
            return;

        var cfg = new AwvsConfig
        {
            ApiUrl = el.Value.GetProperty("ApiUrl").GetString()!,
            ApiKey = el.Value.TryGetProperty("ApiKey", out var k) ? k.GetString() ?? "" : "",
            User = el.Value.GetProperty("User").GetString()!,
            Password = el.Value.GetProperty("Password").GetString()!,
            SkipCertVerify = true,
            TimeoutSeconds = 60,
        };

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var svc = new AwvsApiService();

        var (ok, error, version) = await svc.ConnectAsync(cfg, cts.Token);

        ok.Should().BeTrue($"AWVS 账号口令登录失败：{error}");
        version.Should().NotBeNullOrWhiteSpace();
        Console.WriteLine($"[LIVE] AWVS 已连接，版本 {version}（认证方式：账号口令）");
    }

    // ── AppScan（192.168.3.40:5008/sse，MCP）────────────────────────

    [Fact]
    public async Task Live_AppScan_McpHandshakeAndPolicyList()
    {
        var el = Section("AppScanConfig");
        string url = el?.GetProperty("McpServerUrl").GetString() ?? "";
        if (string.IsNullOrWhiteSpace(url)) return;

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(120));
        await using var svc = new Agent.Services.AppScanService(Core.Services.LogService.Instance, url);

        var (ok, error) = await svc.TryConnectAsync(url, cts.Token);

        // ★ 2026-12-07：**连不上就跳过，不是失败**。
        //   这条用例的目的是"接上之后协议对不对"，配置里留着一个本地/内网地址
        //   而该服务没起（换台机器、或人没开），把"连接被拒"判成失败等于让
        //   环境问题冒充缺陷 —— 与本文件其它 live 用例"配置缺值即返回"的口径一致。
        if (!ok && error is not null &&
            (error.Contains("拒绝", StringComparison.Ordinal)
             || error.Contains("refused", StringComparison.OrdinalIgnoreCase)
             || error.Contains("无法连接", StringComparison.Ordinal)
             || error.Contains("timed out", StringComparison.OrdinalIgnoreCase)
             || error.Contains("超时", StringComparison.Ordinal)))
        {
            Console.WriteLine($"[LIVE] 跳过 AppScan（服务不可达）：{url} — {error}");
            Assert.Skip($"AppScan MCP 不可达：{error}");
        }

        ok.Should().BeTrue($"AppScan MCP 连接失败：{error}");
        Console.WriteLine($"[LIVE] AppScan MCP 已连接：{url}（server {svc.Version}）");

        // policies 是"能不能真的起扫"的前置：连上但没策略等于没法扫
        var policies = await svc.GetAvailablePoliciesAsync(cts.Token);
        Console.WriteLine($"[LIVE] AppScan 策略 {policies.Count} 条：{string.Join(" / ", policies.Take(5))}");
        policies.Should().NotBeEmpty("MCP 握手成功但拿不到策略，说明工具名对不上");
    }

    // ── 扫描对象统一为 192.168.3.246（用户指定）──────────────────────

    /// <summary>
    /// 确保目标 192.168.3.246 存在、起一次扫描、并读一次进度。
    /// <para><b>幂等</b>：已有同 hosts 的目标就复用；同目标+配置已有任务就复用；
    /// 已有 Running/Queued 就不重复起扫（重复起扫会把队列占满）。</para>
    /// <para>这条同时是"轮询状态"的验收：能读到 Running + 进度百分比，说明
    /// get_tasks / get_task 的解析在真机上是通的。</para>
    /// </summary>
    [Fact]
    public async Task Live_Gvm_EnsureTarget_246_AndPollStatus()
    {
        const string TargetHost = "192.168.3.246";

        var el = Section("GvmConfig");
        if (el is null || string.IsNullOrWhiteSpace(el.Value.GetProperty("Host").GetString()))
            return;

        var cfg = new GvmConfig
        {
            Host = el.Value.GetProperty("Host").GetString()!,
            Port = el.Value.GetProperty("Port").GetInt32(),
            Username = el.Value.GetProperty("Username").GetString() ?? "",
            Password = el.Value.GetProperty("Password").GetString() ?? "",
            TlsNoVerify = true,
            AccessMode = (GvmAccessMode)el.Value.GetProperty("AccessMode").GetInt32(),
            GsaPort = el.Value.GetProperty("GsaPort").GetInt32(),
        };

        using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(6));
        var svc = new GvmService();
        var (ok, err) = await svc.ConnectAndAuthAsync(cfg, cts.Token);
        ok.Should().BeTrue($"GVM 连接失败：{err}");

        // 1) 目标：按 hosts 集合复用（与 GvmReusePolicy 同一口径）
        var targets = await svc.GetTargetsAsync(cts.Token);
        var target = Core.Models.GvmReusePolicy.FindTarget(targets, TargetHost);

        if (target is null)
        {
            string newId = await svc.CreateTargetAsync(new GvmScanTarget
            {
                // 名字带前缀：gvmd 按**名称**判重，直接用 IP 作名字会撞上
                // 别人（或历史）建的同名目标，报 "Target exists already" 却在本账号列表里看不到
                Name = $"TestStudio-{TargetHost}",
                Hosts = TargetHost,
                Comment = "TestStudio 统一扫描对象（2026-11-19）",
            }, cts.Token);

            newId.Should().NotBeNullOrWhiteSpace("创建目标失败，后面的起扫无从谈起");
            targets = await svc.GetTargetsAsync(cts.Token);
            target = Core.Models.GvmReusePolicy.FindTarget(targets, TargetHost);
            Console.WriteLine($"[LIVE] 已创建目标 {TargetHost}（id={newId}）");
        }
        else
        {
            Console.WriteLine($"[LIVE] 复用已有目标 {target.Name}（id={target.Id}）");
        }

        target.Should().NotBeNull();

        // 2) 任务：同 target + 同 config + 同 scanner 复用
        var configs = await svc.GetScanConfigsAsync(cts.Token);
        var scanners = await svc.GetScannersAsync(cts.Token);

        configs.Should().NotBeEmpty("拿不到扫描配置就起不了扫（通常是 NVT 未同步）");
        var config = configs.First(c => c.Name.Contains("Full and Fast", StringComparison.OrdinalIgnoreCase));
        var scanner = scanners.First(s2 => s2.Id == GvmScanner.BuiltIn.OpenVas);

        var tasks = await svc.GetTasksAsync(cts.Token);
        var reusable = Core.Models.GvmReusePolicy.FindReusableTask(
            tasks, target!.Id, config.Id, scanner.Id);

        string taskId;
        if (reusable is not null && Core.Models.GvmReusePolicy.IsBusy(reusable.Status))
        {
            taskId = reusable.Id;
            Console.WriteLine($"[LIVE] 已有进行中的任务，复用不新起：{reusable.Name}（{reusable.Progress}%）");
        }
        else if (reusable is not null)
        {
            taskId = reusable.Id;
            await svc.StartTaskAsync(taskId, cts.Token);
            Console.WriteLine($"[LIVE] 复用已有任务并重新起扫：{reusable.Name}（{taskId}）");
        }
        else
        {
            taskId = await svc.CreateTaskAsync(
                name: $"TestStudio-{TargetHost}",
                targetId: target.Id,
                configId: config.Id,
                comment: "TestStudio 统一扫描对象（2026-11-19）",
                scannerId: scanner.Id,
                token: cts.Token);

            await svc.StartTaskAsync(taskId, cts.Token);
            Console.WriteLine($"[LIVE] 已创建并起扫：{taskId}");
        }

        taskId.Should().NotBeNullOrWhiteSpace();

        // 3) 轮询一次：能读到状态与进度，就说明 get_tasks 的解析在真机上是对的
        await Task.Delay(TimeSpan.FromSeconds(5), cts.Token);
        var status = await svc.GetTaskStatusAsync(taskId, cts.Token);

        Console.WriteLine($"[LIVE] 任务状态：{status.StatusLabel}｜进度 {status.Progress}%｜报告 {status.ReportId}");
        status.Name.Should().NotBeNullOrWhiteSpace();

        // 4) 不该被误判成"已完成"（刚起扫 5 秒，除非目标极小）
        if (status.Status == GvmTaskStatus.Running || status.Status == GvmTaskStatus.Queued)
            status.ReportId.Length.Should().Be(0, "还在跑时不该已经有完成报告");

        await svc.DisconnectAsync();
    }
}
