using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO.Compression;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;
using Core.Models;

namespace Tools.Services;

/// <summary>
/// SOS 线协议异常（连不上、帧异常、服务器回 4xx）
/// </summary>
public sealed class SosWireException : Exception
{
    /// <summary>服务器状态码（400/401/409…），0 表示本地失败</summary>
    public int Status { get; }

    /// <summary>服务器 Error-ID（头里带的时候才有）</summary>
    public string ErrorId { get; }

    public SosWireException(string message, int status = 0, string errorId = "") : base(message)
    {
        Status = status;
        ErrorId = errorId;
    }
}

/// <summary>一帧 SOS 报文：状态码 + 头 + 体（体已按 Use-Compression 解压）</summary>
public sealed class SosFrame
{
    public int Code { get; init; }
    public Dictionary<string, string> Headers { get; init; } = new(StringComparer.OrdinalIgnoreCase);
    public byte[] Body { get; init; } = Array.Empty<byte>();

    public string Header(string name) => Headers.TryGetValue(name, out var v) ? v : "";

    public bool IsSuccess => Code is >= 300 and < 400;

    public string Text(Encoding enc) => enc.GetString(Body);
}

/// <summary>201 目录树里的一行</summary>
public sealed class SosTreeNode
{
    public string Path { get; init; } = "";
    public string Name { get; init; } = "";
    public string Parent { get; init; } = "";
    public int Depth { get; init; }
}

/// <summary>202 文件清单里的一行</summary>
public sealed class SosFileRow
{
    public string Name { get; init; } = "";
    public string Version { get; init; } = "";
    public string Date { get; init; } = "";
    public string LockedBy { get; init; } = "";
}

/// <summary>204 版本历史里的一条</summary>
public sealed class SosHistoryRow
{
    public string Version { get; init; } = "";
    public string User { get; init; } = "";
    public string Date { get; init; } = "";
    public string Note { get; init; } = "";

    /// <summary>这一版被打了标签时是标签名（块首行非数字、下一行才是版本号），否则为空</summary>
    public string Label { get; init; } = "";
}

/// <summary>206 项目级历史里的一条：只有「项目 / 用户 / 日期」，没有版本号和备注</summary>
public sealed class SosProjectHistoryRow
{
    public string Project { get; init; } = "";
    public string User { get; init; } = "";
    public string Date { get; init; } = "";
}

/// <summary>范围搜索命中的一条</summary>
public sealed class SosSearchHit
{
    /// <summary>文件所在项目（目录）路径</summary>
    public string Project { get; init; } = "";
    public string File { get; init; } = "";
    /// <summary>完整路径 $/.../文件名</summary>
    public string Path { get; init; } = "";
    public string Version { get; init; } = "";
    public string Date { get; init; } = "";
    public string LockedBy { get; init; } = "";
}

/// <summary>范围搜索的整体结果，带「扫了多少、有没有扫完」的账，避免把没扫到的当成没有</summary>
public sealed class SosSearchOutcome
{
    public List<SosSearchHit> Hits { get; init; } = new();
    /// <summary>实际扫过的目录数</summary>
    public int Scanned { get; init; }
    /// <summary>范围内的目录总数（未截断时等于 Scanned）</summary>
    public int Total { get; init; }
    /// <summary>目录数超过上限，只扫了一部分</summary>
    public bool ProjectLimitHit { get; init; }
    /// <summary>时间预算用完，剩下没扫</summary>
    public bool TimedOut { get; init; }
    /// <summary>命中的文件数达到上限，结果被截断</summary>
    public bool HitLimitHit { get; init; }
    /// <summary>单个目录读取失败的原因（不影响其他目录）</summary>
    public List<string> Errors { get; init; } = new();
}

/// <summary>
/// SOS 4.x 线协议客户端（裸 socket，GBK 帧）—— 全仓唯一的协议实现。
///
/// 协议事实全部来自 192.168.126.134 测试服的旁路抓包（2026-10-31，见 docs/sos-wire-protocol.md）：
/// 帧 = "NNN\r\n" + Key:Value 头若干 + "\r\n" + Content-Length 字节体；头与文本体都是 GBK，冒号后不能带空格。
/// 请求体（AddFile/CheckInFile）是 zlib 流，另带 Original-Size；响应体头里 Use-Compression: yes 时同样是 zlib 流。
///
/// 一个实例 = 一条连接一次登录，用完即弃（不需要维护跨命令的会话状态；
/// 并发由调用方（SosViewModel 的信号量）控制）。
/// </summary>
public sealed class SosWireClient : IDisposable
{
    // ---- 请求码（抓包实测）----
    public const int CmdLogin = 100;
    public const int CmdGetProjectTree = 101;
    public const int CmdGetFileList = 102;
    public const int CmdCreateProject = 103;
    public const int CmdAddFile = 104;
    public const int CmdGetFile = 105;
    public const int CmdCheckOutFile = 106;
    public const int CmdUndoCheckOut = 107;
    public const int CmdGetFileHistory = 108;
    public const int CmdAddLabel = 109;
    public const int CmdCheckInFile = 110;
    public const int CmdGetProject = 111;
    public const int CmdGetFileInfo = 112;
    public const int CmdDelete = 113;
    public const int CmdRename = 114;
    public const int CmdShareFile = 116;
    public const int CmdProjectHistory = 117;
    public const int CmdShareProject = 125;
    public const int CmdGetDeletedFiles = 126;
    public const int CmdUndelete = 127;
    public const int CmdPurge = 128;
    public const int CmdLogout = 199;

    // ---- 本客户端未实现、但实测服务器确实支持的码（留给后续按需接入）----
    // 115 → 203 取文件（按标签/物理版），122 → 207 锁清单（"用户\r\n全路径" 重复）

    // ---- 响应码 ----
    public const int RespBanner = 200;
    public const int RespTree = 201;
    public const int RespFileList = 202;
    public const int RespFileData = 203;
    public const int RespHistory = 204;
    public const int RespFileInfo = 205;
    public const int RespProjectHistory = 206;
    public const int RespLockList = 207;
    public const int RespDeletedFiles = 208;
    public const int RespSuccess = 300;
    public const int RespCheckInOk = 301;
    public const int RespUndoCheckOutOk = 302;
    public const int RespAddOk = 303;
    public const int RespCheckOutOk = 304;

    /// <summary>服务器返回码 → 中文说明（抓包里 401/409/421 实测）</summary>
    public static readonly Dictionary<int, string> Codes = new()
    {
        { 300, "操作成功" }, { 301, "签入完成" }, { 302, "撤销签出完成" }, { 303, "添加完成" },
        { 304, "文件已被签出锁定" },
        { 400, "操作失败" }, { 401, "文件或项目不存在" }, { 402, "文件或项目未被锁定" },
        { 403, "用户名或密码验证失败" }, { 405, "无效的标签" }, { 409, "文件或项目已存在" },
        { 410, "文件已被其他人锁定" }, { 411, "未经授权的用户" },
        { 416, "数据库 INI 文件无效" }, { 420, "数据库打开失败" },
    };

    private readonly TcpClient _tcp;
    private NetworkStream? _stream;
    private readonly Encoding _gbk;
    private readonly bool _compress;
    private byte[] _rx = new byte[16 * 1024];
    private int _rxLen;
    private int _mid;
    private bool _disposed;

    public string Host { get; }
    public int Port { get; }
    public string Database { get; private set; } = "";
    public IReadOnlyList<string> Aliases { get; private set; } = Array.Empty<string>();
    public IReadOnlyList<string> DatabasePaths { get; private set; } = Array.Empty<string>();

    static SosWireClient()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
    }

    private SosWireClient(string host, int port, int timeoutMs, bool compress)
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        _gbk = Encoding.GetEncoding(936);
        _compress = compress;
        Host = host;
        Port = port;
        _tcp = new TcpClient { NoDelay = true, ReceiveTimeout = timeoutMs, SendTimeout = timeoutMs };
    }

    /// <summary>连上并登录；失败抛 SosWireException（消息直接给用户看）</summary>
    public static SosWireClient Open(SosConfig cfg, int timeoutMs = 60000)
    {
        var (host, port) = SplitServer(cfg.Server);
        var client = new SosWireClient(host, port, timeoutMs, !cfg.NoCompress);
        try
        {
            client.ConnectTcp(timeoutMs);
            client.ReadBanner(timeoutMs);
            client.ResolveDatabase(cfg);
            client.Login(cfg.Name, cfg.Password);
            return client;
        }
        catch
        {
            client.Dispose();
            throw;
        }
    }

    /// <summary>只收横幅：查服务器上有哪些数据库（不需要账号密码）</summary>
    public static (IReadOnlyList<string> Aliases, IReadOnlyList<string> Paths) ReadBanner(string server, int timeoutMs = 15000)
    {
        var (host, port) = SplitServer(server);
        using var client = new SosWireClient(host, port, timeoutMs, true);
        client.ConnectTcp(timeoutMs);
        client.ReadBanner(timeoutMs);
        return (client.Aliases, client.DatabasePaths);
    }

    private static (string Host, int Port) SplitServer(string server)
    {
        var v = (server ?? "").Trim();
        if (v.StartsWith("http://", StringComparison.OrdinalIgnoreCase)) v = v[7..];
        if (v.StartsWith("https://", StringComparison.OrdinalIgnoreCase)) v = v[8..];
        var idx = v.LastIndexOf(':');
        if (idx <= 0 || !int.TryParse(v[(idx + 1)..], out var port))
            throw new SosWireException($"服务器地址需为「主机:端口」，收到 {server}");
        return (v[..idx], port);
    }

    // ================= 连接 / 登录 =================

    private void ConnectTcp(int timeoutMs)
    {
        try
        {
            // ★★★ 2026-11-14：连接 Task 必须在**所有路径**都有人观察它的最终异常。
            //   旧写法 `_tcp.ConnectAsync(Host, Port).Wait(timeoutMs)` 超时返回 false 时，
            //   底层连接仍在跑；Open() 的 catch 随后 Dispose() 关掉 socket，
            //   连接 Task 就以 SocketException(995) 结束。没人读它的 Exception ⇒
            //   finalizer 抛 UnobservedTaskException（线上每 19~39 秒刷一条，
            //   堆栈只有 TcpClient.CompleteConnectAsync）。
            //   ObserveFault 不吞业务错误：成功/失败仍由 Wait + GetResult 正常抛给调用方。
            var connectTask = _tcp.ConnectAsync(Host, Port);
            Core.Services.UnobservedTaskPolicy.ObserveFault(connectTask);

            if (!connectTask.Wait(timeoutMs))
                throw new SosWireException($"连接 SOS 服务器 {Host}:{Port} 超时（{timeoutMs}ms）");

            connectTask.GetAwaiter().GetResult();
            _stream = _tcp.GetStream();
        }
        catch (AggregateException e)
        {
            throw new SosWireException($"连不上 SOS 服务器 {Host}:{Port}：{e.InnerException?.Message ?? e.Message}");
        }
    }

    private void ReadBanner(int timeoutMs)
    {
        var frame = ReadFrame(timeoutMs);
        if (frame.Code != RespBanner)
            throw new SosWireException($"服务器没有先发登录横幅，收到 {frame.Code}");

        var aliases = frame.Header("Database Aliases")
            .Split(',', StringSplitOptions.RemoveEmptyEntries)
            .Select(x => x.Trim())
            .Where(x => x.Length > 0)
            .ToList();
        var paths = frame.Text(_gbk)
            .Split('\n')
            .Select(x => x.Trim())
            .Where(x => x.Length > 0 && !x.StartsWith("#"))
            .ToList();
        Aliases = aliases;
        DatabasePaths = paths;
    }

    private void ResolveDatabase(SosConfig cfg)
    {
        // 优先用库的 ini 路径，其次才用别名
        if (cfg.UsePath && !string.IsNullOrWhiteSpace(cfg.Database))
        {
            Database = cfg.Database.Trim();
            return;
        }
        var alias = (cfg.Alias ?? "").Trim();
        if (alias.Length == 0)
            throw new SosWireException("缺少数据库别名（-alias）");
        var idx = -1;
        for (var i = 0; i < Aliases.Count; i++)
        {
            if (string.Equals(Aliases[i], alias, StringComparison.OrdinalIgnoreCase)) { idx = i; break; }
        }
        if (idx < 0)
            throw new SosWireException($"别名 {alias} 不在服务器清单里：{string.Join("、", Aliases)}");
        if (idx >= DatabasePaths.Count)
            throw new SosWireException($"别名与库路径数量对不上（别名 {Aliases.Count} 个、路径 {DatabasePaths.Count} 个），无法定位数据库");
        Database = DatabasePaths[idx];
    }

    private void Login(string name, string password)
    {
        if (string.IsNullOrWhiteSpace(name)) throw new SosWireException("缺少 SOS 用户名（-name）");
        if (string.IsNullOrEmpty(password)) throw new SosWireException("缺少 SOS 密码");

        var headers = new Dictionary<string, string>
        {
            ["Protocol-Version"] = "2.0",
            ["Database"] = Database,
            ["Username"] = name.Trim(),
            ["Password"] = password,
        };
        var frame = CallSingle(CmdLogin, headers, null);
        if (frame.Code != RespSuccess)
            throw BuildError(frame, "登录");
    }

    // ================= 只读查询 =================

    /// <summary>101 目录树：返回子树（含根行）的直接子项，路径已拼全</summary>
    public List<SosTreeNode> GetProjectTree(string project)
    {
        var proj = CleanProject(project);
        var frame = CallSingle(CmdGetProjectTree, new Dictionary<string, string> { ["Project"] = proj }, null);
        if (frame.Code != RespTree) throw BuildError(frame, "读取目录树");
        return ParseTree(frame.Text(_gbk), proj);
    }

    /// <summary>102 文件清单：只列本项目本级文件（服务器不递归，子项目要自己展开）</summary>
    public List<SosFileRow> GetFileList(string project)
    {
        var proj = CleanProject(project);
        var frame = CallSingle(CmdGetFileList, new Dictionary<string, string> { ["Project"] = proj }, null);
        if (frame.Code != RespFileList) throw BuildError(frame, "读取文件清单");
        return ParseFiles(frame.Text(_gbk));
    }

    /// <summary>
    /// 在 SOS 服务器上按文件名搜索（协议没有搜索命令，只能自己遍历）。
    ///
    /// 做法：一次 101 拿到整棵子树（服务器的「目录树」本身就是递归返回的），
    /// 再按目录并发发 102 取各自的本级文件清单，在本地匹配。
    /// 三个闸门——目录数上限 / 命中数上限 / 时间预算——是为了不在超大库上把调用方卡死；
    /// 任何一个触发都会在返回结果里标出来，**绝不把「没扫到」当成「不存在」**。
    /// </summary>
    /// <param name="pattern">匹配式：含 * ? 按通配符；否则先按正则试，语法不合法就按字面包含</param>
    public static SosSearchOutcome SearchFiles(
        SosConfig cfg, string rootProject, string pattern,
        int maxProjects = 2000, int maxHits = 300, int workers = 6,
        int budgetSeconds = 90, CancellationToken ct = default)
    {
        var root = CleanProject(rootProject);
        var matcher = BuildMatcher(pattern);
        var sw = Stopwatch.StartNew();

        // 1) 一次 101 拿整棵子树
        List<SosTreeNode> tree;
        using (var c = Open(cfg))
            tree = c.GetProjectTree(root);

        var projects = new List<string> { root };
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { root };
        foreach (var n in tree)
            if (!string.IsNullOrEmpty(n.Path) && seen.Add(n.Path))
                projects.Add(n.Path);

        bool projectLimit = projects.Count > maxProjects;
        if (projectLimit) projects = projects.Take(maxProjects).ToList();

        // 2) 并发扫 102 —— 每个目录一条独立连接，单个失败只记账不拖垮整轮
        var hits = new ConcurrentBag<SosSearchHit>();
        var errors = new ConcurrentBag<string>();
        int scanned = 0, hitCount = 0;
        bool timedOut = false, hitLimit = false;

        var opts = new ParallelOptions
        {
            MaxDegreeOfParallelism = Math.Max(1, Math.Min(workers, 12)),
            CancellationToken = ct
        };

        try
        {
            Parallel.ForEach(projects, opts, (proj, state) =>
            {
                if (sw.Elapsed.TotalSeconds > budgetSeconds) { timedOut = true; state.Stop(); return; }
                if (Volatile.Read(ref hitCount) >= maxHits) { hitLimit = true; state.Stop(); return; }

                List<SosFileRow> rows;
                try
                {
                    using var c = Open(cfg);
                    rows = c.GetFileList(proj);
                }
                catch (Exception e)
                {
                    errors.Add($"{proj}：{e.Message}");
                    return;
                }

                Interlocked.Increment(ref scanned);
                foreach (var r in rows)
                {
                    if (Volatile.Read(ref hitCount) >= maxHits) { hitLimit = true; state.Stop(); return; }
                    if (!matcher(r.Name)) continue;

                    hits.Add(new SosSearchHit
                    {
                        Project = proj,
                        File = r.Name,
                        Path = proj.TrimEnd('/') + "/" + r.Name,
                        Version = r.Version,
                        Date = r.Date,
                        LockedBy = r.LockedBy,
                    });
                    Interlocked.Increment(ref hitCount);
                }
            });
        }
        finally
        {
            sw.Stop();
        }

        return new SosSearchOutcome
        {
            Hits = hits.OrderBy(h => h.Path, StringComparer.OrdinalIgnoreCase).ToList(),
            Scanned = Volatile.Read(ref scanned),
            Total = projects.Count,
            ProjectLimitHit = projectLimit,
            TimedOut = timedOut,
            HitLimitHit = hitLimit,
            Errors = errors.ToList(),
        };
    }

    /// <summary>含 * ? 走通配符；否则先按正则试，语法不合法就退化为字面包含。</summary>
    private static Func<string, bool> BuildMatcher(string pattern)
    {
        string p = (pattern ?? "").Trim();
        if (p.Length == 0) return _ => true;

        if (p.IndexOf('*') >= 0 || p.IndexOf('?') >= 0)
        {
            var sb = new StringBuilder("^");
            foreach (char ch in p)
            {
                if (ch == '*') sb.Append(".*");
                else if (ch == '?') sb.Append('.');
                else sb.Append(Regex.Escape(ch.ToString()));
            }
            sb.Append('$');
            var glob = new Regex(sb.ToString(), RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
            return name => glob.IsMatch(name);
        }

        try
        {
            var rx = new Regex(p, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
            return name => rx.IsMatch(name);
        }
        catch (ArgumentException)
        {
            return name => name.Contains(p, StringComparison.OrdinalIgnoreCase);
        }
    }

    /// <summary>105 取单个文件（version 为空取最新版）</summary>
    public (byte[] Data, SosFrame Frame) GetFile(string project, string file, string version = "")
    {
        var headers = new Dictionary<string, string>
        {
            ["Project"] = CleanProject(project),
            ["File"] = CleanFileName(file),
        };
        if (!string.IsNullOrWhiteSpace(version)) headers["Version"] = version.Trim();
        var frame = CallSingle(CmdGetFile, headers, null);
        if (frame.Code != RespFileData) throw BuildError(frame, $"取文件 {file}");
        return (frame.Body, frame);
    }

    /// <summary>108 版本历史</summary>
    public List<SosHistoryRow> GetFileHistory(string project, string file)
    {
        var headers = new Dictionary<string, string>
        {
            ["Project"] = CleanProject(project),
            ["File"] = CleanFileName(file),
        };
        var frame = CallSingle(CmdGetFileHistory, headers, null);
        if (frame.Code != RespHistory) throw BuildError(frame, $"读取 {file} 的历史");
        return ParseHistory(frame.Text(_gbk));
    }

    /// <summary>117 项目级历史：比 108 粗，只有「项目 / 用户 / 日期」，没有版本号和备注</summary>
    public List<SosProjectHistoryRow> GetProjectHistory(string project)
    {
        var headers = new Dictionary<string, string> { ["Project"] = CleanProject(project) };
        var frame = CallSingle(CmdProjectHistory, headers, null);
        if (frame.Code != RespProjectHistory) throw BuildError(frame, $"读取 {project} 的项目历史");
        return ParseProjectHistory(frame.Text(_gbk));
    }

    /// <summary>112 文件信息（版本/日期/锁定人都在头里）</summary>
    public SosFrame GetFileInfo(string project, string file)
    {
        var headers = new Dictionary<string, string>
        {
            ["Project"] = CleanProject(project),
            ["File"] = CleanFileName(file),
        };
        var frame = CallSingle(CmdGetFileInfo, headers, null);
        if (frame.Code != RespFileInfo) throw BuildError(frame, $"读取 {file} 的信息");
        return frame;
    }

    /// <summary>111 整项目取文件：一条请求连发多个 203，最后一枚 300 收尾</summary>
    public List<(string Project, string File, byte[] Data)> GetProject(string project, bool recursive)
    {
        var proj = CleanProject(project);
        var headers = new Dictionary<string, string> { ["Project"] = proj };
        if (recursive) headers["Recursive"] = "Yes";
        var frames = CallMulti(CmdGetProject, headers);
        var last = frames[^1];
        if (!last.IsSuccess) throw BuildError(last, "取项目文件");

        var rows = new List<(string, string, byte[])>();
        foreach (var f in frames.Take(frames.Count - 1))
        {
            if (f.Code != RespFileData) continue;
            rows.Add((f.Header("Project"), f.Header("File"), f.Body));
        }
        return rows;
    }

    // ================= 写操作 =================

    /// <summary>103 建项目（也用于建子目录）；409 = 已存在，按“警告不算失败”处理</summary>
    public SosFrame CreateProject(string project, string log = "")
    {
        var headers = new Dictionary<string, string> { ["Project"] = CleanProject(project) };
        if (!string.IsNullOrEmpty(log)) headers["Log"] = Sanitize(log);
        return CallSingle(CmdCreateProject, headers, null);
    }

    /// <summary>104 添加文件：文件名必须是裸名，体是文件内容（zlib）</summary>
    public SosFrame AddFile(string project, string fileName, byte[] data, string log = "")
    {
        var headers = new Dictionary<string, string>
        {
            ["Project"] = CleanProject(project),
            ["File"] = CleanFileName(fileName),
        };
        if (!string.IsNullOrEmpty(log)) headers["Log"] = Sanitize(log);
        return CallSingle(CmdAddFile, headers, data);
    }

    /// <summary>106 签出：只锁不取内容（取内容由调用方先发 105）</summary>
    public SosFrame CheckOutFile(string project, string file)
    {
        var headers = new Dictionary<string, string>
        {
            ["Project"] = CleanProject(project),
            ["File"] = CleanFileName(file),
        };
        return CallSingle(CmdCheckOutFile, headers, null);
    }

    /// <summary>107 撤销签出</summary>
    public SosFrame UndoCheckOut(string project, string file)
    {
        var headers = new Dictionary<string, string>
        {
            ["Project"] = CleanProject(project),
            ["File"] = CleanFileName(file),
        };
        return CallSingle(CmdUndoCheckOut, headers, null);
    }

    /// <summary>110 签入：体是本地文件内容（zlib）</summary>
    public SosFrame CheckInFile(string project, string fileName, byte[] data, string log = "")
    {
        var headers = new Dictionary<string, string>
        {
            ["Project"] = CleanProject(project),
            ["File"] = CleanFileName(fileName),
        };
        if (!string.IsNullOrEmpty(log)) headers["Log"] = Sanitize(log);
        return CallSingle(CmdCheckInFile, headers, data);
    }

    /// <summary>113 删除；permanent=true 时带 Permanent:Yes</summary>
    /// <summary>126 已删文件列表：响应 208，头带 Num-Files / Num-Deleted-Files，体是换行分隔的裸文件名</summary>
    public (List<string> Names, SosFrame Frame) GetDeletedFiles(string project)
    {
        var proj = CleanProject(project);
        var frame = CallSingle(CmdGetDeletedFiles, new Dictionary<string, string> { ["Project"] = proj }, null);
        if (frame.Code != RespDeletedFiles) throw BuildError(frame, "读取已删除文件列表");

        var names = new List<string>();
        foreach (var raw in frame.Text(_gbk).Replace("\r\n", "\n").Split('\n'))
        {
            var line = raw.Trim();
            if (line.Length > 0) names.Add(line);
        }
        return (names, frame);
    }

    /// <summary>
    /// 127 恢复（撤销删除）。
    /// **坑：服务器对 127 一律回 300** —— 文件不存在、项目名不存在照样 300（实测 2026-10-31），
    /// 直接信它就会"假成功"。所以先查一次 126 已删列表校验目标，不在列表就本地报 421 不发请求。
    /// </summary>
    public SosFrame Undelete(string project, string file)
    {
        var name = CleanFileName(file);
        var (names, _) = GetDeletedFiles(project);
        var hit = false;
        foreach (var n in names)
            if (string.Equals(n, name, StringComparison.OrdinalIgnoreCase)) { hit = true; break; }
        if (!hit)
            throw new SosWireException($"{name} 不在 {CleanProject(project)} 的已删列表中，无法恢复", 421);

        var headers = new Dictionary<string, string>
        {
            ["Project"] = CleanProject(project),
            ["File"] = name,
        };
        return CallSingle(CmdUndelete, headers, null);
    }

    /// <summary>128 彻底销毁：从已删列表里永久移除，不可恢复（目标不在列表时服务器回 421，判据可靠）</summary>
    public SosFrame Purge(string project, string file)
    {
        var headers = new Dictionary<string, string>
        {
            ["Project"] = CleanProject(project),
            ["File"] = CleanFileName(file),
        };
        return CallSingle(CmdPurge, headers, null);
    }

    /// <summary>
    /// 113 删除。permanent 时 = 先 113 软删再 128 彻底销毁：
    /// 128 只认已删列表里的文件（对在线文件直接回 421），而 113 对已删文件回 401，
    /// 所以两步串起来才能覆盖"在线文件直接永久删除"和"销毁回收站里的文件"两种情况。
    /// </summary>
    public SosFrame Delete(string project, string file, bool permanent)
    {
        var headers = new Dictionary<string, string> { ["Project"] = CleanProject(project) };
        if (!string.IsNullOrWhiteSpace(file)) headers["File"] = CleanFileName(file);
        var soft = CallSingle(CmdDelete, headers, null);

        if (!permanent) return soft;
        if (soft.Code == RespSuccess || soft.Code == 401) return Purge(project, file);
        return soft;   // 其它失败（409/410/411…）原样交给调用方
    }

    /// <summary>114 改名：Project 带的是**改名前完整路径**，新名字放 Name 头</summary>
    public SosFrame Rename(string fullPath, string newName)
    {
        var headers = new Dictionary<string, string>
        {
            ["Project"] = CleanProject(fullPath),
            ["Name"] = CleanFileName(newName),
        };
        return CallSingle(CmdRename, headers, null);
    }

    /// <summary>116 共享文件：目标是另外一个项目；响应 203 回的是共享后的副本内容</summary>
    public SosFrame ShareFile(string project, string file, string shareTo)
    {
        var headers = new Dictionary<string, string>
        {
            ["Project"] = CleanProject(project),
            ["File"] = CleanFileName(file),
            ["Share-Project"] = CleanProject(shareTo),
        };
        return CallSingle(CmdShareFile, headers, null);
    }

    /// <summary>125 共享项目：多个 203 + 一枚 300 收尾</summary>
    public SosFrame ShareProject(string project, string shareTo)
    {
        var headers = new Dictionary<string, string>
        {
            ["Project"] = CleanProject(project),
            ["Share-Project"] = CleanProject(shareTo),
        };
        var frames = CallMulti(CmdShareProject, headers);
        return frames[^1];
    }

    /// <summary>109 打标签</summary>
    public SosFrame AddLabel(string project, string label, string log = "")
    {
        var headers = new Dictionary<string, string>
        {
            ["Project"] = CleanProject(project),
            ["Label"] = Sanitize(label),
        };
        if (!string.IsNullOrEmpty(log)) headers["Log"] = Sanitize(log);
        return CallSingle(CmdAddLabel, headers, null);
    }

    // ================= 帧收发 =================

    private SosFrame CallSingle(int code, Dictionary<string, string> headers, byte[]? body)
    {
        var frames = Exchange(code, headers, body, multi: false);
        return frames[0];
    }

    private List<SosFrame> CallMulti(int code, Dictionary<string, string> headers, byte[]? body = null)
        => Exchange(code, headers, body, multi: true);

    private List<SosFrame> Exchange(int code, Dictionary<string, string> headers, byte[]? body, bool multi)
    {
        var mid = (++_mid).ToString();
        headers["Message-ID"] = mid;

        byte[] payload = Array.Empty<byte>();
        if (body is { Length: > 0 })
        {
            payload = _compress ? ZlibCompress(body) : body;
            if (_compress)
            {
                headers["Original-Size"] = body.Length.ToString();
                headers["Use-Compression"] = "YES";
            }
            headers["Content-Length"] = payload.Length.ToString();
        }
        else
        {
            if (_compress) headers["Use-Compression"] = "YES";
            headers["Content-Length"] = "0";
        }

        SendFrame(code, headers, payload);

        var result = new List<SosFrame>();
        while (true)
        {
            var frame = ReadFrame(_tcp.ReceiveTimeout <= 0 ? 60000 : Math.Max(_tcp.ReceiveTimeout, 5000));
            if (frame.Code == RespBanner && frame.Header("Response-To").Length == 0) continue; // 登录横幅，跳过
            if (frame.Header("Response-To") != mid) continue;                                   // 上一条请求的收尾帧
            result.Add(frame);
            if (!multi) break;
            if (frame.Code != RespFileData) break;   // 203 是数据帧，其余（300/4xx）是收尾
        }
        return result;
    }

    private void SendFrame(int code, Dictionary<string, string> headers, byte[] body)
    {
        var stream = _stream ?? throw new SosWireException("连接未建立");
        var sb = new StringBuilder();
        sb.Append(code).Append("\r\n");
        foreach (var kv in headers)
        {
            if (string.IsNullOrEmpty(kv.Key)) continue;
            sb.Append(kv.Key).Append(':').Append(kv.Value ?? "").Append("\r\n");
        }
        sb.Append("\r\n");
        var head = _gbk.GetBytes(sb.ToString());
        try
        {
            stream.Write(head, 0, head.Length);
            if (body.Length > 0) stream.Write(body, 0, body.Length);
            stream.Flush();
        }
        catch (IOException e)
        {
            throw new SosWireException($"发送失败：{e.Message}");
        }
    }

    private SosFrame ReadFrame(int timeoutMs)
    {
        var stream = _stream ?? throw new SosWireException("连接未建立");
        var deadline = Environment.TickCount64 + timeoutMs;
        while (true)
        {
            if (TryParseFrame(out var frame)) return frame;
            var remain = deadline - Environment.TickCount64;
            if (remain <= 0) throw new SosWireException($"等服务器响应超时（{timeoutMs}ms）");
            try
            {
                stream.ReadTimeout = (int)Math.Min(remain, int.MaxValue);
                if (_rxLen == _rx.Length) Array.Resize(ref _rx, _rx.Length * 2);
                var n = stream.Read(_rx, _rxLen, _rx.Length - _rxLen);
                if (n <= 0) throw new SosWireException("服务器关闭了连接");
                _rxLen += n;
            }
            catch (IOException e)
            {
                throw new SosWireException($"读取失败：{e.Message}");
            }
        }
    }

    private bool TryParseFrame(out SosFrame frame)
    {
        frame = null!;
        var span = new ReadOnlySpan<byte>(_rx, 0, _rxLen);

        // 1. 状态行 "NNN\r\n"
        var first = span.IndexOf("\r\n"u8);
        if (first < 3) return false;
        if (!int.TryParse(Encoding.ASCII.GetString(span[..3]), out var code)) return false;

        // 2. 头若干，直到空行
        var pos = first + 2;
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        while (true)
        {
            var eol = span[pos..].IndexOf("\r\n"u8);
            if (eol < 0) return false;
            if (eol == 0) { pos += 2; break; }
            var line = span.Slice(pos, eol);
            var colon = line.IndexOf((byte)':');
            if (colon > 0)
            {
                var key = Encoding.ASCII.GetString(line[..colon]);
                var val = _gbk.GetString(line[(colon + 1)..]);
                headers[key] = val;
            }
            pos += eol + 2;
        }

        // 3. 体
        var len = 0;
        var raw = headers.TryGetValue("Content-Length", out var cls) ? cls.Trim() : "0";
        if (raw.Length > 0 && !int.TryParse(raw, out len))
            throw new SosWireException($"Content-Length 不是数字：{raw}");
        if (_rxLen < pos + len) return false;

        var body = span.Slice(pos, len).ToArray();
        var consumed = pos + len;
        Buffer.BlockCopy(_rx, consumed, _rx, 0, _rxLen - consumed);
        _rxLen -= consumed;

        if (!_compress || !headers.TryGetValue("Use-Compression", out var uc) ||
            !uc.Equals("yes", StringComparison.OrdinalIgnoreCase))
        {
            frame = new SosFrame { Code = code, Headers = headers, Body = body };
            return true;
        }

        byte[] plain;
        try { plain = ZlibDecompress(body); }
        catch (Exception e) { throw new SosWireException($"压缩体解不开：{e.Message}", code); }

        if (headers.TryGetValue("Original-Size", out var os) &&
            int.TryParse(os.Trim(), out var want) && want != plain.Length)
        {
            throw new SosWireException($"解压后 {plain.Length} 字节，与 Original-Size {want} 对不上", code);
        }

        frame = new SosFrame { Code = code, Headers = headers, Body = plain };
        return true;
    }

    // ================= 解析 =================

    /// <summary>201 体：首行是根项目（裸名或全路径），之后每行一个裸名，空行 = 回上一层</summary>
    public static List<SosTreeNode> ParseTree(string text, string project)
    {
        var root = CleanProject(project);
        var lines = text.Replace("\r\n", "\n").Split('\n');
        var rows = new List<SosTreeNode>();

        var firstAt = Array.FindIndex(lines, x => x.Trim().Length > 0);
        if (firstAt < 0) return rows;

        var rootName = root == "$/" ? "$/" : root.TrimEnd('/').Split('/')[^1];
        var stack = new List<string> { root };

        foreach (var raw in lines[(firstAt + 1)..])
        {
            var name = raw.Trim();
            if (name.Length == 0)
            {
                if (stack.Count > 1) stack.RemoveAt(stack.Count - 1);
                continue;
            }
            var parent = stack[^1];
            var path = parent.TrimEnd('/') + "/" + name;
            rows.Add(new SosTreeNode { Name = name, Path = path, Parent = parent, Depth = stack.Count });
            stack.Add(path);
        }
        return rows;
    }

    /// <summary>202 体：每条记录「名字\r\n版本\r\n日期\r\n」，被签出时日期后多一行签出人</summary>
    public static List<SosFileRow> ParseFiles(string text)
    {
        var rows = new List<SosFileRow>();
        var recs = text.Replace("\r\n", "\n").Split("\n\n", StringSplitOptions.RemoveEmptyEntries);
        foreach (var rec in recs)
        {
            var parts = rec.Split('\n', StringSplitOptions.RemoveEmptyEntries)
                           .Select(x => x.Trim()).ToArray();
            if (parts.Length < 3) continue;
            if (!int.TryParse(parts[1], out _)) continue;
            rows.Add(new SosFileRow
            {
                Name = parts[0],
                Version = parts[1],
                Date = parts[2],
                LockedBy = parts.Length > 3 ? parts[3] : "",
            });
        }
        return rows.OrderBy(x => x.Name, StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <summary>204 体：按空行分块，每块「版本 / 用户 / 日期 / 备注」</summary>
    public static List<SosHistoryRow> ParseHistory(string text)
    {
        var rows = new List<SosHistoryRow>();
        foreach (var block in text.Replace("\r\n", "\n").Split("\n\n", StringSplitOptions.RemoveEmptyEntries))
        {
            var lines = block.Split('\n').Select(x => x.Trim())
                             .Where(x => x.Length > 0).ToList();
            if (lines.Count < 1) continue;
            var verAt = lines.FindIndex(x => int.TryParse(x, out _));
            if (verAt < 0) continue;
            rows.Add(new SosHistoryRow
            {
                // 版本号前面那几行是标签名（打标签产生的块），不是噪声
                Label = verAt >= 1 ? lines[0] : "",
                Version = lines[verAt],
                User = verAt + 1 < lines.Count ? lines[verAt + 1] : "",
                Date = verAt + 2 < lines.Count ? lines[verAt + 2] : "",
                Note = verAt + 3 < lines.Count ? string.Join(" / ", lines[(verAt + 3)..]) : "",
            });
        }
        return rows;
    }

    /// <summary>
    /// 206 项目级历史。体按空行分块，每块三行「项目名 / 用户 / 日期」。
    /// 注意与 204 的区别：**没有版本号那行**，所以不能复用 ParseHistory
    /// （那边靠"找到第一个纯数字行"来定位版本，这里会把日期里的数字误判）。
    /// </summary>
    public static List<SosProjectHistoryRow> ParseProjectHistory(string text)
    {
        var rows = new List<SosProjectHistoryRow>();
        foreach (var block in text.Replace("\r\n", "\n").Split("\n\n", StringSplitOptions.RemoveEmptyEntries))
        {
            var lines = block.Split('\n').Select(x => x.Trim())
                             .Where(x => x.Length > 0).ToList();
            if (lines.Count == 0) continue;
            rows.Add(new SosProjectHistoryRow
            {
                Project = lines[0],
                User = lines.Count > 1 ? lines[1] : "",
                Date = lines.Count > 2 ? lines[2] : "",
            });
        }
        return rows;
    }

    // ================= 工具 =================

    public static string CleanProject(string project)
    {
        var v = (project ?? "").Trim().Replace('\\', '/');
        if (v.Length == 0) throw new SosWireException("缺少项目路径（形如 $/PBC）");
        if (!v.StartsWith('$')) v = "$/" + v.TrimStart('/');
        if (v.Contains("..")) throw new SosWireException($"项目路径含非法字符：{v}");
        v = v.TrimEnd('/');
        return v.Length == 0 || v == "$" ? "$/" : v;
    }

    public static string CleanFileName(string name)
    {
        var v = (name ?? "").Trim();
        if (v.Length == 0 || v is "." or ".." || v.IndexOfAny(new[] { '\\', '/', ':', '*', '?', '"', '<', '>', '|' }) >= 0)
            throw new SosWireException($"文件名非法：{name}");
        return v;
    }

    private static string Sanitize(string v) => (v ?? "").Replace("\r", " ").Replace("\n", " ").Trim();

    private SosWireException BuildError(SosFrame frame, string action)
    {
        var eid = frame.Header("Error-ID");
        var msg = _gbk.GetString(frame.Body).Trim();
        var hint = Codes.TryGetValue(frame.Code, out var h) ? h : "";
        if (eid.Length > 0 && int.TryParse(eid, out var e) && Codes.TryGetValue(e, out var eh)) hint = eh;

        var parts = new List<string> { $"{action}失败：SOS 返回 {frame.Code}" };
        if (eid.Length > 0) parts.Add($"Error-ID {eid}");
        if (hint.Length > 0) parts.Add(hint);
        if (msg.Length > 0) parts.Add(msg);
        return new SosWireException(string.Join("，", parts), frame.Code, eid);
    }

    private static byte[] ZlibCompress(byte[] data)
    {
        using var outMs = new MemoryStream();
        using (var z = new ZLibStream(outMs, CompressionLevel.Optimal, leaveOpen: true))
            z.Write(data, 0, data.Length);
        return outMs.ToArray();
    }

    private static byte[] ZlibDecompress(byte[] data)
    {
        using var inMs = new MemoryStream(data);
        using var z = new ZLibStream(inMs, CompressionMode.Decompress);
        using var outMs = new MemoryStream();
        z.CopyTo(outMs);
        return outMs.ToArray();
    }

    public void Logout()
    {
        try
        {
            var headers = new Dictionary<string, string> { ["Message-ID"] = (++_mid).ToString(), ["Content-Length"] = "0" };
            SendFrame(CmdLogout, headers, Array.Empty<byte>());
        }
        catch
        {
            // 退出请求发不出去不影响结果：服务器收不到就当断链
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try { Logout(); } catch { /* ignore */ }
        try { _stream?.Dispose(); } catch { /* ignore */ }
        try { _tcp?.Dispose(); } catch { /* ignore */ }
    }
}
