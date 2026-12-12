using Renci.SshNet;
using System.Globalization;
using System.IO;
using System.Text;
using System.Xml.Linq;
using Core.Models;
using Core.Interfaces;
using Core.Services;

namespace Tools.Services;

public class GvmLogStreamer : IDisposable
{
    private SshClient _sshClient;
    private SshCommand _sshCmd;
    private IAsyncResult _asyncResult;
    private CancellationTokenSource _cts;

    // 当有新日志行时触发
    public event Action<string> OnLogReceived;

    public async Task StartStreamingAsync(string host, string user, string pass, string logPath = "/var/log/gvm/ospd-openvas.log")
    {
        Stop(); // 确保之前没有运行的任务

        _sshClient = new SshClient(host, user, pass);
        await Task.Run(() => _sshClient.Connect());

        // 使用 tail -f 实时追踪文件。-n 50 表示先取最后 50 行
        _sshCmd = _sshClient.CreateCommand($"tail -f -n 50 {logPath}");
        _asyncResult = _sshCmd.BeginExecute();

        _cts = new CancellationTokenSource();

        // 在后台线程循环读取流
        _ = Task.Run(() =>
        {
            using (var reader = new StreamReader(_sshCmd.OutputStream, Encoding.UTF8))
            {
                // ★ 2026-11-20：**不能用 `reader.EndOfStream` 当循环条件**。
                //   它在 SSH 网络流上会"探测式读取"，某些实现下一次就返回 true，
                //   于是 tail -f 只读到启动时那 50 行历史就退出了（看起来"日志不更新"）。
                //   ReadLine() 在流结束/断开时返回 null，才是可靠信号。
                while (!_cts.IsCancellationRequested)
                {
                    string? line = reader.ReadLine();
                    if (line is null) break;          // 流结束或连接断开
                    if (line.Length > 0) OnLogReceived?.Invoke(line);
                }
            }
        }, _cts.Token);
    }

    public void Stop()
    {
        _cts?.Cancel();
        _sshCmd?.Dispose();
        if (_sshClient?.IsConnected == true) _sshClient.Disconnect();
        _sshClient?.Dispose();
    }

    public void Dispose() => Stop();
}


/// <summary>
/// IGvmService 实现，封装 GMP XML 协议交互。
/// 关键修复：
///   • CreateTargetAsync 添加 &lt;port_list&gt; 元素（GMP 必需）
///   • CreateTaskAsync   添加 &lt;scanner&gt; 元素（GMP 必需）
///   • ParseTask         使用 last_report 精确获取最新报告 ID
///   • ParseResult       兼容新旧 GMP 的 host 元素格式
/// </summary>
public class GvmService : IGvmService, IDisposable
{
    private IGmpClient? _client;
    public event Action<GvmScanTask>? OnTaskProgressUpdated;

    public bool IsConnected => _client?.IsConnected ?? false;
    public bool IsAuthenticated => _client?.IsAuthenticated ?? false;

    // ── 连接 & 认证 ──────────────────────────────────────────────────



    /// <summary>本次实际建立的接入方式（Auto 模式下可能是 GSA 也可能是 GMP）。</summary>
    public GvmAccessMode ActiveMode { get; private set; } = GvmAccessMode.Auto;

    /// <summary>
    /// 连接的**尝试顺序**（2026-11-19）。默认「GSA 为主、GMP 为备」：
    /// 企业里 9390 通常只监听本机，9092 那种情况只能靠 GSA；两者都试才不会到了现场才发现连不上。
    /// </summary>
    internal static IReadOnlyList<GvmAccessMode> PlanOrder(GvmAccessMode mode) => mode switch
    {
        GvmAccessMode.Gsa => [GvmAccessMode.Gsa],
        GvmAccessMode.Gmp => [GvmAccessMode.Gmp],
        // Auto：没有 Host（本地 socket）时 GMP 才是有意义的，GSA 需要远端地址
        _ => [GvmAccessMode.Gsa, GvmAccessMode.Gmp],
    };

    public async Task<(bool ok, string error)> ConnectAndAuthAsync(
    GvmConfig cfg, CancellationToken token)
    {
        // ★ 2026-11-19：**GSA 主 / GMP 备**。逐个尝试，成功即定；
        //   全失败时把两条路各自的失败原因一起回给用户（否则现场只知道"连不上"）。
        var errors = new List<string>();

        foreach (var mode in PlanOrder(cfg.AccessMode))
        {
            // 没有 Host 时 GSA 无从下手（gsad 在远端机器上），直接跳过
            if (mode == GvmAccessMode.Gsa && string.IsNullOrWhiteSpace(cfg.Host))
            {
                errors.Add("GSA：未配置主机地址（GSA 需要远端 gsad 地址）");
                continue;
            }

            try
            {
                _client?.Dispose();
                _client = mode == GvmAccessMode.Gsa
                    ? new GsaGmpClient()
                    : new GvmGmpClient();

                if (mode == GvmAccessMode.Gsa)
                {
                    // GSA 用自己的端口（默认 9392），不能沿用 GMP 的 9390
                    await _client.ConnectAsync(cfg.Host, cfg.GsaPort, true, cfg.TlsNoVerify,
                        cfg.TlsCaFile, cfg.SocketPath, token);
                }
                else
                {
                    await _client.ConnectAsync(cfg.Host, cfg.Port, cfg.UseTls, cfg.TlsNoVerify,
                        cfg.TlsCaFile, cfg.SocketPath, token);
                }

                bool auth = await _client.AuthenticateAsync(cfg.Username, cfg.Password, token);
                if (!auth)
                {
                    errors.Add($"{mode}：认证失败（用户名/口令？）");
                    _client.Dispose();
                    _client = null;
                    continue;
                }

                ActiveMode = mode;
                string connDesc = mode == GvmAccessMode.Gsa
                    ? $"GSA(gsad) https://{cfg.Host}:{cfg.GsaPort}/gmp"
                    : string.IsNullOrWhiteSpace(cfg.Host)
                        ? $"Unix Socket ({cfg.SocketPath})"
                        : cfg.UseTls ? $"GMP TLS {cfg.Host}:{cfg.Port}" : $"GMP 明文 {cfg.Host}:{cfg.Port}";

                LogService.Instance.AddLog("GvmService", $"GVM 连接成功 [{connDesc}]", "success");
                return (true, "");
            }
            catch (Exception ex)
            {
                errors.Add($"{mode}：{ex.Message}");
                try { _client?.Dispose(); } catch { }
                _client = null;
            }
        }

        string detail = string.Join("；", errors);
        LogService.Instance.AddLog("GvmService", $"连接失败: {detail}", "error");
        return (false, detail);
    }


    public async Task DisconnectAsync()
    {
        _client?.Dispose();
        _client = null;
        await Task.CompletedTask;
    }

    // ── 版本 ──────────────────────────────────────────────────────────
    /// <remarks>
    /// 命令: &lt;get_version/&gt;
    /// 响应: &lt;get_version_response status="200"&gt;&lt;version&gt;22.4&lt;/version&gt;...
    /// </remarks>
    public async Task<string> GetVersionAsync(CancellationToken token)
    {
        Ensure();
        var doc = await _client!.SendGmpAsync("<get_version/>", token);
        return doc.Root?.Element("version")?.Value ?? "Unknown";
    }

    // ── 扫描配置 ──────────────────────────────────────────────────────
    public async Task<List<GvmScanConfig>> GetScanConfigsAsync(CancellationToken token)
    {
        Ensure();
        // usages="0" 只获取可用（未绑定权限的）配置
        var doc = await _client!.SendGmpAsync(
            "<get_configs usage_type=\"scan\" filter=\"rows=-1\"/>", token);

        return doc.Root?.Elements("config")
            .Select(e => new GvmScanConfig
            {
                Id = e.Attribute("id")?.Value ?? "",
                Name = e.Element("name")?.Value ?? "",
                Comment = e.Element("comment")?.Value ?? ""
            }).ToList() ?? new();
    }

    // ── 扫描器 ────────────────────────────────────────────────────────
    /// <remarks>
    /// 命令: &lt;get_scanners/&gt;
    /// 只返回类型 2（OpenVAS）和类型 6（OSP Sensor）
    /// </remarks>
    public async Task<List<GvmScanner>> GetScannersAsync(CancellationToken token)
    {
        Ensure();
        var doc = await _client!.SendGmpAsync("<get_scanners filter=\"rows=-1\"/>", token);

        return doc.Root?.Elements("scanner")
            .Select(e => new GvmScanner
            {
                Id = e.Attribute("id")?.Value ?? "",
                Name = e.Element("name")?.Value ?? "",
                Type = e.Element("type")?.Value ?? "",
                Host = e.Element("host")?.Value ?? "",
                Port = int.TryParse(e.Element("port")?.Value, out int p) ? p : 0
            })
            // 过滤掉离线/CVE 扫描器（type != 3 不是 CVE Scanner）
            .Where(s => s.Type is "2" or "6" or "1")
            .ToList() ?? new();
    }

    // ── 端口列表 ──────────────────────────────────────────────────────
    public async Task<List<GvmPortList>> GetPortListsAsync(CancellationToken token)
    {
        Ensure();
        var doc = await _client!.SendGmpAsync("<get_port_lists filter=\"rows=-1\"/>", token);

        return doc.Root?.Elements("port_list")
            .Select(e => new GvmPortList
            {
                Id = e.Attribute("id")?.Value ?? "",
                Name = e.Element("name")?.Value ?? "",
                PortCount = int.TryParse(
                    e.Element("port_count")?.Element("all")?.Value, out int cnt)
                    ? cnt : 0
            }).ToList() ?? new();
    }

    // ── 目标 ──────────────────────────────────────────────────────────
    public async Task<List<GvmScanTarget>> GetTargetsAsync(CancellationToken token)
    {
        Ensure();
        // ★★★ 2026-11-19（真机校准）：**必须带 rows=-1**。
        //   GMP 默认只回 10 条，于是"刚建的目标/任务查不到"，表现为
        //   "Target exists already 但列表里没有" —— 让人以为服务端没保存。
        //   所有列表命令统一取消分页。
        var doc = await _client!.SendGmpAsync("<get_targets filter=\"rows=-1\"/>", token);

        return doc.Root?.Elements("target")
            .Select(e => new GvmScanTarget
            {
                Id = e.Attribute("id")?.Value ?? "",
                Name = e.Element("name")?.Value ?? "",
                Hosts = e.Element("hosts")?.Value ?? "",
                ExcludedHosts = e.Element("exclude_hosts")?.Value ?? "",
                PortListId = e.Element("port_list")?.Attribute("id")?.Value
                                ?? GvmPortList.BuiltIn.AllIanaTcp,
                Comment = e.Element("comment")?.Value ?? ""
            }).ToList() ?? new();
    }

    /// <remarks>
    /// 【关键修复】GMP create_target 必须包含 &lt;port_list&gt; 元素，
    /// 否则 GVM 会返回 status="400 Bad Request"。
    /// </remarks>
    public async Task<string> CreateTargetAsync(GvmScanTarget t, CancellationToken token)
    {
        Ensure();

        // ★★★ 2026-11-19（真机校准，三个必填项，缺一个都是"命令执行了但被拒"）：
        //   ① `<target_source>manual</target_source>` —— 不传报 Given target_source was invalid
        //   ② `port_list_id` —— **必填且必须是服务端真实 ID**；硬编码内置 UUID 会报
        //      `Given port_list_id was invalid`，所以从 get_port_lists 取
        //   ③ `comment` —— **不能为空**，空则报 Given comment was invalid
        //   三者都不抛 HTTP 错误（返回 200/422 + action_result），只被 message 点出来。
        string portListId = t.PortListId ?? "";
        if (string.IsNullOrWhiteSpace(portListId))
        {
            try
            {
                var lists = await GetPortListsAsync(token);
                portListId =
                    lists.FirstOrDefault(p => p.Name.Contains("IANA", StringComparison.OrdinalIgnoreCase))?.Id
                    ?? lists.FirstOrDefault()?.Id
                    ?? "";
            }
            catch { portListId = ""; }
        }

        if (string.IsNullOrWhiteSpace(portListId))
            throw new Exception("创建目标失败：服务端没有可用的端口列表（get_port_lists 为空）。"
                              + "先在 GVM 里同步一次，或手动指定 PortListId。");

        string comment = string.IsNullOrWhiteSpace(t.Comment)
            ? $"{t.Name}（TestStudio 自动创建）"
            : t.Comment;

        string portListXml = $"""<port_list id="{portListId}"/>""";

        string cmd = $"""
            <create_target>
              <name>{X(t.Name)}</name>
              <target_source>manual</target_source>
              <hosts>{X(t.Hosts)}</hosts>
              {(!string.IsNullOrWhiteSpace(t.ExcludedHosts) ? $"<exclude_hosts>{X(t.ExcludedHosts)}</exclude_hosts>" : "")}
              {portListXml}
              <port>1-65535</port>
              <allow_simultaneous_ips>1</allow_simultaneous_ips>
              <reverse_lookup_only>0</reverse_lookup_only>
              <reverse_lookup_unify>0</reverse_lookup_unify>
              <alive_test>Scan Config Default</alive_test>
              <ssh_credential id="0"/>
              <smb_credential id="0"/>
              <esxi_credential id="0"/>
              <snmp_credential id="0"/>
              <comment>{X(comment)}</comment>
            </create_target>
            """;

        var doc = await _client!.SendGmpAsync(cmd, token);

        // ★★★ 2026-11-19（真机校准）：gsad 27 / GMP 22.5 起 `create_target` **必须带
        //   `<target_source>`**，缺了会回 `<action_result><message>Given target_source
        //   was invalid</message></action_result>` —— 状态码是 200 级别的"命令执行了但参数不对"，
        //   而旧代码只看 `status="201"`，报"创建目标失败 [status=]"，看不出是缺字段。
        string? actionError = doc.Root?.Name.LocalName == "action_result"
            ? doc.Root.Element("message")?.Value
            : doc.Root?.Element("action_result")?.Element("message")?.Value;

        // ★★★ 2026-11-19（真机校准）：gsad 27 的 `create_target` **不返回 status/id**，
        //   只回 `<action_result><message>OK, resource created</message></action_result>`。
        //   所以：① 以 "OK" 开头就是成功；② id 要**回查列表**拿；
        //   ③ "exists already" 同样是"目标已在那儿"，也走回查。
        bool created = actionError?.StartsWith("OK", StringComparison.OrdinalIgnoreCase) == true;
        bool alreadyExists = actionError?.Contains("exists already", StringComparison.OrdinalIgnoreCase) == true;

        if (created || alreadyExists)
        {
            var all = await GetTargetsAsync(token);
            var hit = all.FirstOrDefault(x => string.Equals((x.Name ?? "").Trim(), (t.Name ?? "").Trim(),
                                                            StringComparison.OrdinalIgnoreCase))
                      ?? all.FirstOrDefault(x => string.Equals((x.Hosts ?? "").Trim(), (t.Hosts ?? "").Trim(),
                                                               StringComparison.OrdinalIgnoreCase));

            if (hit is not null && !string.IsNullOrEmpty(hit.Id)) return hit.Id;

            // 建成功了却查不到：通常是列表缓存/可见性延迟，让上层用名字自己找
            throw new Exception($"目标已创建（服务端回：{actionError}）但列表里暂时查不到 id。"
                              + "稍后重试用 ListGvmTargets 确认；不要重复创建。");
        }

        if (!string.IsNullOrWhiteSpace(actionError))
            throw new Exception($"创建目标被拒绝：{actionError}（参数：name={t.Name} hosts={t.Hosts}）");

        // 老版本会回标准的 <create_target_response status="201" id="…"/>
        AssertStatus(doc, "201", "创建目标");
        return doc.Root!.Attribute("id")?.Value
               ?? throw new Exception("创建目标返回里没有 id（gsad 版本差异），请用 ListGvmTargets 确认。");
    }

    public async Task<bool> DeleteTargetAsync(string id, CancellationToken token)
    {
        Ensure();
        var doc = await _client!.SendGmpAsync(
            $"<delete_target target_id=\"{id}\" ultimate=\"0\"/>", token);
        return doc.Root?.Attribute("status")?.Value == "200";
    }

    // ── 任务 ──────────────────────────────────────────────────────────
    public async Task<List<GvmScanTask>> GetTasksAsync(CancellationToken token)
    {
        Ensure();
        var doc = await _client!.SendGmpAsync(
            "<get_tasks usage_type=\"scan\" filter=\"rows=-1\"/>", token);
        return doc.Root?.Elements("task").Select(ParseTask).ToList() ?? new();
    }

    /// <remarks>
    /// 【关键修复】GMP create_task 必须包含 &lt;scanner&gt; 元素，
    /// 否则在部分 GVM 版本上返回 status="400"。
    /// 默认使用 OpenVAS Default Scanner。
    /// </remarks>
    public async Task<string> CreateTaskAsync(
        string name, string targetId, string configId,
        string comment, string? scannerId,
        CancellationToken token)
    {
        Ensure();
        string sid = string.IsNullOrEmpty(scannerId)
            ? GvmScanner.BuiltIn.OpenVas
            : scannerId;

        string cmd = $"""
            <create_task>
              <name>{X(name)}</name>
              <comment>{X(comment)}</comment>
              <config id="{configId}"/>
              <target id="{targetId}"/>
              <scanner id="{sid}"/>
            </create_task>
            """;

        var doc = await _client!.SendGmpAsync(cmd, token);
        AssertStatus(doc, "201", "创建任务");
        string taskId = doc.Root!.Attribute("id")!.Value;

        LogService.Instance.AddLog("GvmService",
            $"扫描任务已创建: {name} [id={taskId}]", "success");
        return taskId;
    }

    /// <returns>
    /// GMP start_task_response 中的 report_id（首次提交时 GVM 立刻分配）。
    /// 空字符串表示启动失败。
    /// </returns>
    /// <summary>启动前的 last_report_id（taskId → reportId）。用于识别"读到的还是上一轮的报告"。</summary>
    private readonly Dictionary<string, string> _prevReportOnStart = new(StringComparer.OrdinalIgnoreCase);

    public async Task<string> StartTaskAsync(string taskId, CancellationToken token)
    {
        Ensure();

        // ★ 先记下"启动前那个报告"。gsad 27 的 start_task 常常只回 action_result（没有 report_id），
        //   于是"这一轮跑完了吗"只能靠 last_report 变没变来判断。
        try
        {
            var before = await GetTaskStatusAsync(taskId, token);
            _prevReportOnStart[taskId] = before.ReportId ?? "";
        }
        catch { /* 取不到就算了，退化为"无法区分"，不影响起扫 */ }

        var doc = await _client!.SendGmpAsync(
            $"<start_task task_id=\"{taskId}\"/>", token);

        string status = doc.Root?.Attribute("status")?.Value ?? "";
        string reportId = doc.Root?.Element("report_id")?.Value ?? "";

        // gsad 27 用 action_result 表达结果："OK, ..." 即成功（没有 202）
        string? actionMsg = doc.Root?.Name.LocalName == "action_result"
            ? doc.Root.Element("message")?.Value
            : doc.Root?.Element("action_result")?.Element("message")?.Value;

        bool ok = status == "202"
                  || (status.Length == 3 && status[0] == '2')
                  || actionMsg?.StartsWith("OK", StringComparison.OrdinalIgnoreCase) == true;
        LogService.Instance.AddLog("GvmService",
            ok ? $"任务已启动 [taskId={taskId}, reportId={reportId}]"
               : $"启动失败 [status={status}]",
            ok ? "success" : "error");

        return ok ? reportId : "";
    }

    public async Task<bool> StopTaskAsync(string taskId, CancellationToken token)
    {
        Ensure();
        var doc = await _client!.SendGmpAsync(
            $"<stop_task task_id=\"{taskId}\"/>", token);
        return doc.Root?.Attribute("status")?.Value == "200";
    }

    public async Task<bool> DeleteTaskAsync(string taskId, CancellationToken token)
    {
        Ensure();
        var doc = await _client!.SendGmpAsync(
            $"<delete_task task_id=\"{taskId}\" ultimate=\"0\"/>", token);
        return doc.Root?.Attribute("status")?.Value == "200";
    }

    public async Task<GvmScanTask> GetTaskStatusAsync(string taskId, CancellationToken token)
    {
        Ensure();
        var doc = await _client!.SendGmpAsync(
            $"<get_tasks task_id=\"{taskId}\"/>", token);

        var taskEl = doc.Root?.Element("task")
            ?? throw new Exception($"任务不存在: {taskId}");

        var task = ParseTask(taskEl);

        // ★ 2026-11-19：**"已完成"可能是上一轮的**。起扫后立刻查，last_report 还挂着旧报告、
        //   status 也可能还是 done。若不标出来，用户问"进度如何"会得到
        //   "已完成 100%，报告 X" —— 而 X 是半个月前那次的结论。
        if (_prevReportOnStart.TryGetValue(taskId, out var prev))
        {
            if (!string.IsNullOrEmpty(task.ReportId) &&
                string.Equals(task.ReportId, prev, StringComparison.OrdinalIgnoreCase))
            {
                task.ReportIsFromPreviousRun = true;
            }
            else if (task.Status == GvmTaskStatus.Done)
            {
                _prevReportOnStart.Remove(taskId);   // 换新报告了：本次真的完成
            }
        }

        OnTaskProgressUpdated?.Invoke(task);
        return task;
    }

    // ── 报告 ──────────────────────────────────────────────────────────
    /// <remarks>
    /// GMP filter 语法参考文档 §7.3:
    ///   levels = c(critical) h(high) m(medium) l(low) g(log) f(false positive)
    ///   rows=-1 表示不分页，返回全部结果
    /// </remarks>
    public async Task<GvmScanReport> GetReportAsync(string reportId, CancellationToken token)
    {
        var doc = await GetReportXmlAsync(reportId, token);
        return ParseReport(doc, reportId);
    }

    /// <summary>
    /// 取报告的**原始 XML**（不解析）。
    /// <para>翻译（openvas_report_cn）与留档都要用它 —— 翻译器吃的是 GMP 原始 XML，
    /// 不能拿解析后的模型回序列化（会丢 nvt/refs/details）。</para>
    /// </summary>
    public async Task<XDocument> GetReportXmlAsync(string reportId, CancellationToken token)
    {
        Ensure();
        if (string.IsNullOrWhiteSpace(reportId))
            throw new ArgumentException("报告 ID 不能为空", nameof(reportId));

        // ★★★ 2026-11-20（真机实测，**这里是"报告数字全错"的根因**）：
        //
        //   ① **命令必须是 `get_report`（单数）**。用 `get_reports`（复数）时 gsad 27
        //      完全忽略 `report_id`，把**所有报告**列出来（实测 100 份、每份 10 条），
        //      而调用方取第一份解析 ⇒ 拿到的是"别的报告的前 10 条"。
        //   ② `details="1"` 才带结果明细；不带只有元信息。
        //   ③ `filter="rows=-1 min_qod=0"` 缺一不可：
        //      - 没有 rows=-1 → 默认分页 10 条；
        //      - 没有 min_qod=0 → 默认 QoD 门槛会把低置信度结果滤掉（34 条只剩 31）。
        //      ⚠ 注意 `levels=...` **不要加**：在复数命令上它会把明细压成 0 条。
        //
        //   实测这份报告：`get_report` + 上述参数 = 34 条 / full=34，耗时 1.5 秒；
        //   而原来的写法是 10 条 / full=367（错到离谱），还要 100 秒。
        string cmd = $"""
            <get_report
                report_id="{reportId}"
                filter="rows=-1 min_qod=0"
                details="1"/>
            """;

        XDocument doc;
        try
        {
            doc = await _client!.SendGmpAsync(cmd, token);
        }
        catch (InvalidOperationException ex) when (
            ex.Message.Contains("Unknown command", StringComparison.OrdinalIgnoreCase))
        {
            // 老版本 gsad 没有单数命令：退回复数（`report_id` 若被忽略，靠下面的"按 id 挑"兜住）
            LogService.Instance.AddLog("GvmService",
                "get_report 不被支持，退回 get_reports（结果可能含其它报告）", "warning");

            doc = await _client!.SendGmpAsync($"""
                <get_reports
                    report_id="{reportId}"
                    filter="rows=-1 min_qod=0"
                    details="1"/>
                """, token);
        }

        return doc;
    }

    /// <summary>
    /// 取 OpenVAS **NVT 漏洞库（feed）版本/日期**（2026-11-19）。
    /// <para>报告里那句"漏洞库更新为 X"必须是**这次扫描当时**的值，所以起扫时取一次、
    /// 随报告存下来；导出时不再现查（现查会把今天的库写到上个月的报告上）。</para>
    /// <para>取不到就返回空串，不抛 —— 库日期只是附加信息，不该让扫描失败。</para>
    /// </summary>
    public async Task<string> GetFeedVersionAsync(CancellationToken token = default)
    {
        try
        {
            Ensure();
            var doc = await _client!.SendGmpAsync("<get_feeds/>", token);

            // <get_feeds_response><feed><type>NVT</type><name>…</name>
            //   <update_time>2026-07-21T05:12:33Z</update_time></feed>…
            var feedHost = doc.Root?.Name.LocalName.EndsWith("response", StringComparison.OrdinalIgnoreCase) == true
                ? doc.Root
                : doc.Root?.Elements().FirstOrDefault(e =>
                      e.Name.LocalName.EndsWith("response", StringComparison.OrdinalIgnoreCase)) ?? doc.Root;

            var nvt = (feedHost ?? doc.Root)?.Elements("feed")
                .FirstOrDefault(f => f.Element("type")?.Value?
                    .Equals("NVT", StringComparison.OrdinalIgnoreCase) == true)
                ?? (feedHost ?? doc.Root)?.Element("feed");

            // 字段按可靠性排序（gsad 27 实测）：
            //   <update_time> 有就用；否则 <version> 是 yyyyMMddHHmm（202611180945）；
            //   再否则 <currently_syncing>；最后从 <name> 里抠日期。
            string when = nvt?.Element("update_time")?.Value ?? "";

            if (string.IsNullOrWhiteSpace(when))
            {
                string ver = nvt?.Element("version")?.Value ?? "";
                var vm = System.Text.RegularExpressions.Regex.Match(ver, @"^(20\d{2})(\d{2})(\d{2})");
                if (vm.Success) return $"{vm.Groups[1].Value}-{vm.Groups[2].Value}-{vm.Groups[3].Value}";
            }

            if (string.IsNullOrWhiteSpace(when))
                when = nvt?.Element("currently_syncing")?.Value ?? "";

            if (DateTime.TryParse(when, CultureInfo.InvariantCulture,
                    DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var dt))
                return dt.ToLocalTime().ToString("yyyy-MM-dd");

            // 有些版本只给 <name>20260721</name> 这种紧凑日期
            var m = System.Text.RegularExpressions.Regex.Match(when + " " + (nvt?.Element("name")?.Value ?? ""),
                @"(20\d{2})[-_]?(\d{2})[-_]?(\d{2})");
            return m.Success ? $"{m.Groups[1].Value}-{m.Groups[2].Value}-{m.Groups[3].Value}" : "";
        }
        catch (Exception ex)
        {
            LogService.Instance.AddLog("GvmService", $"取漏洞库版本失败（不影响扫描）: {ex.Message}", "warning");
            return "";
        }
    }

    // ── XML 解析 ──────────────────────────────────────────────────────

    private static GvmScanTask ParseTask111(XElement e)
    {
        string statusStr = e.Element("status")?.Value ?? "new";
        string progressStr = e.Element("progress")?.Value ?? "-1";

        if (!int.TryParse(progressStr, out int prog) || prog < 0)
            prog = statusStr.Equals("done", StringComparison.OrdinalIgnoreCase) ? 100 : 0;

        // GMP 在 <last_report><report id="..."/> 中提供最新报告 ID
        string reportId =
            e.Element("last_report")?.Element("report")?.Attribute("id")?.Value
            ?? e.Descendants("report").FirstOrDefault()?.Attribute("id")?.Value
            ?? "";

        return new GvmScanTask
        {
            Id = e.Attribute("id")?.Value ?? "",
            Name = e.Element("name")?.Value ?? "",
            Status = ParseStatus(statusStr),
            Progress = prog,
            ReportId = reportId,
            TargetId = e.Element("target")?.Attribute("id")?.Value ?? "",
            TargetName = e.Element("target")?.Element("name")?.Value ?? "",
            ScanConfigId = e.Element("config")?.Attribute("id")?.Value ?? "",
            ScanConfigName = e.Element("config")?.Element("name")?.Value ?? "",
            ScannerId = e.Element("scanner")?.Attribute("id")?.Value ?? "",
            ScannerName = e.Element("scanner")?.Element("name")?.Value ?? "",
            Comment = e.Element("comment")?.Value ?? "",
        };
    }

    private static GvmScanTask ParseTask(XElement e)
    {
        string statusStr = e.Element("status")?.Value ?? "new";
        string progressStr = e.Element("progress")?.Value ?? "-1";

        if (!int.TryParse(progressStr, out int prog) || prog < 0)
            prog = statusStr.Equals("done", StringComparison.OrdinalIgnoreCase) ? 100 : 0;

        // GMP 在 <last_report><report id="..."/> 中提供最新报告 ID
        string reportId =
            e.Element("last_report")?.Element("report")?.Attribute("id")?.Value
            ?? e.Descendants("report").FirstOrDefault()?.Attribute("id")?.Value
            ?? "";

        // report_count 元素包含真实的报告总数
        // 结构: <report_count>3<finished>3</finished></report_count>
        int reportCount = 0;
        var reportCountEl = e.Element("report_count");
        if (reportCountEl != null)
        {
            // 直接取总数（包含所有状态的报告），与报告列表口径一致
            string countStr = reportCountEl.Nodes()
                .OfType<XText>().FirstOrDefault()?.Value?.Trim() ?? "0";
            int.TryParse(countStr, out reportCount);
        }

        return new GvmScanTask
        {
            Id = e.Attribute("id")?.Value ?? "",
            Name = e.Element("name")?.Value ?? "",
            Status = ParseStatus(statusStr),
            Progress = prog,
            ReportId = reportId,
            ReportCount = reportCount,  // 直接用 GMP 提供的数量
            TargetId = e.Element("target")?.Attribute("id")?.Value ?? "",
            TargetName = e.Element("target")?.Element("name")?.Value ?? "",
            ScanConfigId = e.Element("config")?.Attribute("id")?.Value ?? "",
            ScanConfigName = e.Element("config")?.Element("name")?.Value ?? "",
            ScannerId = e.Element("scanner")?.Attribute("id")?.Value ?? "",
            ScannerName = e.Element("scanner")?.Element("name")?.Value ?? "",
            Comment = e.Element("comment")?.Value ?? "",
        };
    }




    private static GvmTaskStatus ParseStatus(string s) =>
        s.Trim().ToLowerInvariant() switch
        {
            "new" => GvmTaskStatus.New,
            "queued" => GvmTaskStatus.Queued,
            "running" => GvmTaskStatus.Running,
            "done" => GvmTaskStatus.Done,
            "stopped" => GvmTaskStatus.Stopped,
            "failed" => GvmTaskStatus.Failed,
            "interrupted" => GvmTaskStatus.Interrupted,
            _ => GvmTaskStatus.Unknown
        };

    internal static GvmScanReport ParseReport(XDocument doc, string reportId)
    {
        // 响应结构两种形态都要吃：
        //   <get_reports_response><report id="r1"><report>…真正内容…</report></report></get_reports_response>
        //   <get_reports_response><report id="r1">…真正内容…（新版没有内层）…</report></get_reports_response>
        //
        // ★ 2026-11-19：**不能再靠"取两层"蒙**。旧写法在只有一层时 inner 退化成外层，
        //   拿不到 results 就当 0 条 —— 报告看起来"很干净"，其实是解析错了。
        //   这里改成**找 results 所在的那一层**，只认一个有 results 或 scan_end 的节点。
        // ★ 2026-11-20：**按 id 精确挑**。复数命令会返回多份报告（实测 100 份），
        //   取第一份就是"别人的报告"。单数命令正常只 1 份，这里只做保险。
        var reports = doc.Root?.Elements("report").ToList() ?? [];
        var outer = reports.FirstOrDefault(r => string.Equals(
                            r.Attribute("id")?.Value, reportId, StringComparison.OrdinalIgnoreCase))
                    ?? reports.FirstOrDefault()
                    ?? doc.Root?.Element("report")
                    ?? doc.Root;
        var inner = outer?.Element("report")
                    ?? (outer?.Element("results") is not null || outer?.Element("scan_end") is not null
                        ? outer
                        : outer?.Descendants("report").FirstOrDefault(r => r.Element("results") is not null)
                          ?? outer);

        var report = new GvmScanReport
        {
            Id = outer?.Attribute("id")?.Value is { Length: > 0 } oid ? oid : reportId,
            TaskId = inner?.Element("task")?.Attribute("id")?.Value ?? "",
            TaskName = inner?.Element("task")?.Element("name")?.Value ?? "",
            // 台账按目标划范围：报告里 task/target 带 id，没有就退回任务名（由调用方兜底）
            TargetId = inner?.Element("task")?.Element("target")?.Attribute("id")?.Value
                       ?? inner?.Element("target")?.Attribute("id")?.Value
                       ?? "",
        };

        if (DateTime.TryParse(inner?.Element("scan_start")?.Value, out var st))
            report.ScanStart = st;
        if (DateTime.TryParse(inner?.Element("scan_end")?.Value, out var en))
            report.ScanEnd = en;

        // 扫描到的主机列表
        report.ScannedHosts = inner?.Elements("host")
            .Select(h => h.Element("ip")?.Value ?? h.Value.Trim())
            .Where(ip => !string.IsNullOrEmpty(ip))
            .Distinct()
            .OrderBy(ip => ip)
            .ToList() ?? new();

        // 漏洞结果：results 可能在 inner 自己身上，也可能再往下一层
        var resultsEl = inner?.Element("results")
                        ?? inner?.Descendants("results").FirstOrDefault();

        report.Results = resultsEl?.Elements("result")
            .Select(ParseResult)
            .ToList() ?? new();

        // 服务端声明的总数（<result_count><full>N</full>…</result_count>）。
        // 不读它就没有任何自证手段 —— 分页少给时报告会静默失真。
        var rc = inner?.Element("result_count") ?? doc.Descendants("result_count").FirstOrDefault();
        if (rc is not null)
        {
            string full = rc.Element("full")?.Value ?? "";
            if (!int.TryParse(full, out int expected))
            {
                // 老版本没有子元素，直接在元素文本里
                int.TryParse(rc.Value, out expected);
            }
            report.ExpectedResultCount = expected;
        }

        return report;
    }


    /// <summary>
    /// 获取指定任务的所有历史报告 ID。
    /// GMP get_tasks 只返回 last_report，必须通过 get_reports + filter 获取完整列表。
    /// </summary>
    public async Task<List<string>> GetTaskReportIdsAsync111(string taskId, CancellationToken token)
    {
        Ensure();
        // GMP filter: task_id= 精确匹配任务，rows=-1 不分页
        string cmd = $"""
        <get_reports filter="task_id={taskId} rows=-1 sort-reverse=date"/>
        """;

        var doc = await _client!.SendGmpAsync(cmd, token);

        // 响应结构: <get_reports_response><report id="xxx">...</report>...</get_reports_response>
        var reportIds = doc.Root?.Elements("report")
            .Select(r => r.Attribute("id")?.Value)
            .Where(id => !string.IsNullOrEmpty(id))
            .Distinct()
            .ToList() ?? new();

        return reportIds!;
    }

    public async Task<List<string>> GetTaskReportIdsAsync222(string taskId, CancellationToken token)
    {
        Ensure();
        // GMP filter 中 task_id 需要精确匹配，用 task_id= 并确保 UUID 格式正确
        string cmd = $"<get_reports filter=\"task_id={taskId} rows=-1 sort-reverse=date\"/>";

        var doc = await _client!.SendGmpAsync(cmd, token);

        // 从响应中过滤：只保留 task id 匹配的报告
        var reportIds = doc.Root?.Elements("report")
            .Where(r =>
            {
                // 外层 report 下可能有内层 report，内层包含 task 信息
                var inner = r.Element("report") ?? r;
                var tid = inner.Element("task")?.Attribute("id")?.Value;
                return string.Equals(tid, taskId, StringComparison.OrdinalIgnoreCase);
            })
            .Select(r => r.Attribute("id")?.Value)
            .Where(id => !string.IsNullOrEmpty(id))
            .Distinct()
            .ToList() ?? new();

        return reportIds!;
    }

    public async Task<List<string>> GetTaskReportIdsAsync(string taskId, CancellationToken token)
    {
        Ensure();
        string cmd = $"<get_reports filter=\"task_id={taskId} rows=-1 sort-reverse=date\"/>";

        var doc = await _client!.SendGmpAsync(cmd, token);

        var reportIds = doc.Root?.Elements("report")
            .Where(r =>
            {
                var inner = r.Element("report") ?? r;
                var tid = inner.Element("task")?.Attribute("id")?.Value;
                if (!string.Equals(tid, taskId, StringComparison.OrdinalIgnoreCase))
                    return false;

                // 只保留有实际结果的报告（排除启动后立即停止的空报告）
                var scanEnd = inner.Element("scan_end")?.Value;
                var resultCount = inner.Element("result_count");

                // 有 scan_end 表示扫描已结束（正常完成或停止后有结果）
                // 或者有结果数量 > 0
                if (!string.IsNullOrWhiteSpace(scanEnd))
                    return true;

                // 没有 scan_end 但有结果也保留
                if (resultCount != null && int.TryParse(resultCount.Value, out int cnt) && cnt > 0)
                    return true;

                return false;
            })
            .Select(r => r.Attribute("id")?.Value)
            .Where(id => !string.IsNullOrEmpty(id))
            .Distinct()
            .ToList() ?? new();

        return reportIds!;
    }



    private static GvmNvtResult ParseResult(XElement e)
    {
        var nvt = e.Element("nvt");

        float.TryParse(
            e.Element("severity")?.Value ?? "0",
            NumberStyles.Float,
            CultureInfo.InvariantCulture,
            out float score);

        int.TryParse(e.Element("qod")?.Element("value")?.Value, out int qod);

        var refs = nvt?.Element("refs")?.Elements("ref")
                   ?? Enumerable.Empty<XElement>();

        // 兼容新旧 GMP host 格式:
        //   旧: <host>192.168.1.1</host>
        //   新: <host>192.168.1.1<hostname>foo.local</hostname></host>
        string hostIp = ExtractHostIp(e.Element("host"));
        string hostname = e.Element("host")?.Element("hostname")?.Value ?? "";

        return new GvmNvtResult
        {
            Id = e.Attribute("id")?.Value ?? "",
            Host = hostIp,
            Hostname = hostname,
            Port = e.Element("port")?.Value ?? "",
            NvtOid = nvt?.Attribute("oid")?.Value ?? "",

            // ★★★ 2026-11-20：**名字要允许挂在 `<result>` 下**。
            //   新版 GMP 放 `<nvt><name>`，老版本/部分导出放在 `<result><name>`。
            //   只读 nvt 的话，老格式里漏洞名会是空串 —— 而**误报清单与漏洞台账
            //   全靠名称匹配**，名字为空等于这两套机制整体失效（还看不出来）。
            NvtName = nvt?.Element("name")?.Value ?? e.Element("name")?.Value ?? "",
            NvtFamily = nvt?.Element("family")?.Value ?? e.Element("family")?.Value ?? "",
            SeverityScore = score,
            Severity = ScoreToSeverity(score),
            CveIds = string.Join(", ", refs
                .Where(r => r.Attribute("type")?.Value
                              ?.Equals("cve", StringComparison.OrdinalIgnoreCase) == true)
                .Select(r => r.Attribute("id")?.Value ?? "")
                .Where(id => !string.IsNullOrEmpty(id))),
            CvssVector = nvt?.Element("severities")?
                                .Elements("severity")
                                .FirstOrDefault()
                                ?.Element("value")?.Value ?? "",
            Description = e.Element("description")?.Value?.Trim()
                          ?? nvt?.Element("description")?.Value?.Trim() ?? "",
            Solution = nvt?.Element("solution")?.Value?.Trim()
                       ?? e.Element("solution")?.Value?.Trim() ?? "",
            SolutionType = nvt?.Element("solution")?.Attribute("type")?.Value ?? "",
            Evidence = e.Element("detection")?.Element("result")?
                             .Element("details")?.Value?.Trim() ?? "",
            Qod = qod,
            // GMP 若把这条标成误报会带 <false_positive>；读不到就当 false（不臆造）。
            IsFalsePositive = e.Element("false_positive") is not null,
            DetectedAt = DateTime.Now,
            References = refs
                .Select(r =>
                    $"[{r.Attribute("type")?.Value?.ToUpper()}] {r.Attribute("id")?.Value}")
                .Where(s => s.Length > 4)
                .ToList()
        };
    }

    /// <summary>
    /// 从 host 元素中安全提取 IP 地址。
    /// 新版 GMP 的 host 元素含子元素 hostname，XElement.Value 会把子元素文本也拼入。
    /// </summary>
    private static string ExtractHostIp(XElement? hostEl)
    {
        if (hostEl == null) return "";

        // 如果有 <ip> 子元素（部分 GMP 版本）
        var ipEl = hostEl.Element("ip");
        if (ipEl != null) return ipEl.Value.Trim();

        // 只取直接文本节点（排除子元素内容）
        return string.Concat(
            hostEl.Nodes()
                  .OfType<XText>()
                  .Select(t => t.Value))
            .Trim();
    }

    private static GvmSeverity ScoreToSeverity(float score) => score switch
    {
        >= 9f => GvmSeverity.Critical,
        >= 7f => GvmSeverity.High,
        >= 4f => GvmSeverity.Medium,
        > 0f => GvmSeverity.Low,
        _ => GvmSeverity.Log
    };

    // ── 工具 ──────────────────────────────────────────────────────────
    private void Ensure()
    {
        if (_client == null || !_client.IsConnected)
            throw new InvalidOperationException("未连接到 GVM，请先点击「连接」。");
        if (!_client.IsAuthenticated)
            throw new InvalidOperationException("GVM 认证未完成，请重新连接。");
    }

    /// <summary>检查 GMP 响应状态码，不匹配时抛出异常。</summary>
    private static void AssertStatus(XDocument doc, string expected, string context)
    {
        string status = doc.Root?.Attribute("status")?.Value ?? "";

        // ★ 2026-11-19（真机校准）：gsad 27 / gvmd 22.5 的成功码既有 200 也有 201，
        //   而"只认 201"会让成功被当成失败 —— 上层重试一次就变成
        //   "Target exists already"，看起来像"目标怎么都建不了"。
        //   判据改成 2xx：命令成功就是成功，具体 200/201 是服务端语义差异。
        bool ok = status == expected
                  || (status.Length == 3 && status[0] == '2');

        if (!ok)
        {
            string text = doc.Root?.Attribute("status_text")?.Value ?? "";
            throw new Exception($"{context}失败 [status={status}]: {text}");
        }
    }

    private static string X(string? s) =>
        string.IsNullOrEmpty(s) ? "" :
        System.Security.SecurityElement.Escape(s) ?? s;

    public void Dispose() => _client?.Dispose();
}