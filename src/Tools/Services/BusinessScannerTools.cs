using System.ComponentModel;

namespace Tools.Services;

/// <summary>
/// 商业扫描器（AWVS / AppScan）的**两个入口**（2026-11-19）。
///
/// <para><b>为什么不是 12 个工具</b>：把 <c>SecurityScanTools</c> 里的方法一个个挂成工具时，
/// 12 份 schema 约 2k token —— 而这些参数大半每轮都在重复（连接地址、扫描 ID、策略名）。
/// 实测痛点就是"安全扫描工具占用 token 太多"。这里收成 4 个：读 2 个（免审批）+ 写 2 个（逐次审批），
/// 每个用 <c>action</c> 分派，schema 压到原来的三分之一左右。</para>
///
/// <para><b>为什么读写要分开两个工具</b>：审批判据是**按工具名**做的（<c>ApprovalRequiredAIFunction</c>
/// 在装配期包上去），一个工具里混着"查进度"和"起扫"，只能整包审批 —— 查一次进度弹一次窗，
/// 用户很快就会把审批关掉，那才是真正的风险。分开之后：读的永远免审批，写的永远要确认。</para>
///
/// <para>本类只做分派，实现全在 <see cref="SecurityScanTools"/>（那边的方法还给界面用）。</para>
/// </summary>
public sealed class BusinessScannerTools
{
    private readonly SecurityScanTools _inner;

    public BusinessScannerTools(SecurityScanTools inner) => _inner = inner;

    // ── AWVS ────────────────────────────────────────────────────────────────

    [Description("AWVS(Acunetix) 只读查询。action=status（连接状态与已保存配置）|" +
                 "list（扫描任务列表）|progress（实时进度与漏洞计数）|report（漏洞摘要，需 scanId）。" +
                 "connect/start/stop 在 AwvsControl 里。")]
    public async Task<string> AwvsQuery(
        [Description("status | list | progress | report")] string action,
        [Description("扫描 ID（progress/report 用；progress 留空=最近一次）")] string scanId = "",
        [Description("report 返回前 N 条漏洞，默认 20")] int topN = 20)
    {
        switch ((action ?? "").Trim().ToLowerInvariant())
        {
            case "status":
            case "状态":
                return _inner.GetAwvsConnectionStatus();

            case "list":
            case "列表":
                return await _inner.ListAwvsScans();

            case "progress":
            case "进度":
                return await _inner.GetAwvsScanProgress(scanId);

            case "report":
            case "报告":
                if (string.IsNullOrWhiteSpace(scanId))
                    return "错误：report 需要 scanId。先用 action=list 拿 ID（刚扫完的也可以先用 progress 查最近一次）。";
                return await _inner.GetAwvsScanReport(scanId, topN <= 0 ? 20 : topN);

            default:
                return "未知 action：只支持 status / list / progress / report。要连接、起扫或停止请用 AwvsControl。";
        }
    }

    [Description("AWVS(Acunetix) 写操作（每次审批）。action=connect（连接，参数留空则用已保存配置）|" +
                 "start（对 target 起扫，默认全量方案、不等待）|stop（停止指定/最近一次扫描）。")]
    public async Task<string> AwvsControl(
        [Description("connect | start | stop")] string action,
        [Description("start：目标 URL，如 http://192.168.1.10:8080")] string target = "",
        [Description("start：方案名关键字，默认 Full Scan")] string profile = "Full Scan",
        [Description("start：是否阻塞等到扫描结束（默认 false，之后用 AwvsQuery(action=progress) 查）")] bool wait = false,
        [Description("stop：扫描 ID，留空=最近一次")] string scanId = "",
        [Description("connect：API 地址，留空用已保存配置")] string apiUrl = "",
        [Description("connect：API Key，留空用已保存配置")] string apiKey = "")
    {
        switch ((action ?? "").Trim().ToLowerInvariant())
        {
            case "connect":
            case "连接":
                return await _inner.ConnectAwvs(apiUrl, apiKey);

            case "start":
            case "起扫":
            case "扫描":
                if (string.IsNullOrWhiteSpace(target)) return "错误：start 需要 target（目标 URL）。";
                return await _inner.StartAwvsScan(target, "", profile, "Moderate", true, wait);

            case "stop":
            case "停止":
                return await _inner.StopAwvsScan(scanId);

            default:
                return "未知 action：只支持 connect / start / stop。查询请用 AwvsQuery。";
        }
    }

    // ── AppScan ─────────────────────────────────────────────────────────────

    [Description("HCL AppScan 只读查询。action=policies（可用测试策略）|progress（当前扫描进度）。" +
                 "connect/start/stop 在 AppScanControl 里。")]
    public async Task<string> AppScanQuery(
        [Description("policies | progress")] string action)
    {
        switch ((action ?? "").Trim().ToLowerInvariant())
        {
            case "policies":
            case "策略":
                return await _inner.ListAppScanPolicies();

            case "progress":
            case "进度":
                return await _inner.GetAppScanProgress();

            default:
                return "未知 action：只支持 policies / progress。要连接、起扫或停止请用 AppScanControl。";
        }
    }

    [Description("HCL AppScan 写操作（每次审批）。action=connect（远程 MCP 地址）|" +
                 "start（对 url 起扫，可选登录账号）|stop（停止当前扫描）。")]
    public async Task<string> AppScanControl(
        [Description("connect | start | stop")] string action,
        [Description("connect：MCP 服务器地址，如 http://192.168.1.100:5005/sse；留空用已保存配置")] string serverUrl = "",
        [Description("start：起始 URL")] string url = "",
        [Description("start：任务名称（留空自动按时间命名）")] string taskName = "",
        [Description("start：测试策略名，默认 Default")] string policy = "Default",
        [Description("start：登录用户名（可选）")] string user = "",
        [Description("start：登录密码（可选）")] string pass = "")
    {
        switch ((action ?? "").Trim().ToLowerInvariant())
        {
            case "connect":
            case "连接":
                return await _inner.ConnectAppScan(serverUrl);

            case "start":
            case "起扫":
            case "扫描":
                if (string.IsNullOrWhiteSpace(url)) return "错误：start 需要 url（起始地址）。";
                if (string.IsNullOrWhiteSpace(taskName)) taskName = $"AppScan_{DateTime.Now:MMdd_HHmm}";
                return await _inner.StartAppScan(url, taskName, policy, user, pass);

            case "stop":
            case "停止":
                return await _inner.StopAppScan();

            default:
                return "未知 action：只支持 connect / start / stop。查询请用 AppScanQuery。";
        }
    }

    /// <summary>写工具的 action 判据（供装配期与单测对齐）。</summary>
    public static IReadOnlySet<string> WriteToolNames { get; } = new HashSet<string>(StringComparer.Ordinal)
    {
        nameof(AwvsControl), nameof(AppScanControl),
    };
}
