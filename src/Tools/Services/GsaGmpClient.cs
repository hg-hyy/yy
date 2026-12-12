using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Core.Interfaces;
using Core.Services;

namespace Tools.Services;

/// <summary>
/// **GSA（gsad）HTTP 传输**（2026-11-19）：OpenVAS 的第二种接入方式。
///
/// <para><b>为什么需要它</b>：gvmd 的 GMP 端口（9390）在多数企业部署里**只监听本机**，
/// 外部机器要连必须先 socat 转发，等于多养一个进程；而 gsad（9392）本来就对浏览器开着，
/// 账号口令直接复用 —— 客户只开 9392 时，这是唯一能连上的路。</para>
///
/// <para><b>四个实测约束</b>（照抄另一套部署的结论，写错就是"连上但命令全失败"）：</para>
/// <list type="number">
/// <item>登录：`POST cmd=login&login=…&password=…`（表单）→ 响应 `<token>` + Cookie `GSAD_SID`；</item>
/// <item>读：GET，token 放查询串 + `X-GVM-Token` 头；</item>
/// <item>写：**必须 multipart 表单**，token 作为字段一起提交，否则 gsad 根本不认；</item>
/// <item>`get_version` 在 gsad 24.16 上必回 400 ⇒ 版本从登录响应的 `<envelope><version>` 取，
/// 该命令由本类**本地应答**，不发网络。</item>
/// </list>
///
/// <para>另外两条运营细节：连续用错口令会**锁账号**（不做多口令轮询）；
/// 必须绕过本机系统代理，否则 gsad 回 406。</para>
/// </summary>
public sealed class GsaGmpClient : IGmpClient
{
    private HttpClient? _http;
    private CookieContainer? _cookies;

    /// <summary>
    /// 会话 SID（`GSAD_SID`），由登录响应的 `Set-Cookie` 解析后自己保管。
    /// <para>为什么不交给 CookieContainer：gsad 在 `/login` 上发的 cookie 带 `Path=/login`，
    /// 容器按 path 匹配就**不会**把它带到 `/gmp` ⇒ 每个命令都被判"未登录"。
    /// 更麻烦的是 `UseCookies=true` 时手动加的 `Cookie` 头会被忽略，两条路都堵死。
    /// 所以这里关掉容器，手动带 cookie（唯一可靠做法）。</para>
    /// </summary>
    private string _sid = "";
    private string _base = "";

    /// <summary>站点根（`https://host:9392`）。登录端点拼在它后面，而不是拼在 /gmp 后面。</summary>
    private string _origin = "";
    private string _token = "";
    private string _user = "";
    private string _pass = "";
    private bool _disposed;

    public bool IsConnected => _http is not null && !_disposed;

    public bool IsAuthenticated { get; private set; }

    /// <summary>当前会话 token（诊断/端到端测试用；业务代码不该读它）。</summary>
    internal string Token => _token;

    /// <summary>当前会话的 GSAD_SID（gsad 要求 cookie + token 双要素，缺一个就说"请重新登录"）。</summary>
    internal string SessionId => _sid;

    /// <summary>登录响应里的 GMP 协议版本（如 24.16.0），与 GMP 的 get_version 等价。</summary>
    public string ProtocolVersion { get; private set; } = "";

    public Task ConnectAsync(
        string? host, int port, bool useTls, bool tlsNoVerify, string? tlsCaFile, string? socketPath,
        CancellationToken token)
    {
        if (string.IsNullOrWhiteSpace(host))
            throw new InvalidOperationException(
                "GSA 模式需要主机地址（gsad 在远端机器上）；本地 Unix socket 只能用 GMP 直连。");

        int gsaPort = port > 0 && port != 9390 ? port : 9392;   // 传了 GMP 端口就按默认 GSA 端口走

        // ★ 2026-11-19：协议按 useTls 走，不再硬编码 https。
        //   实际意义：gsad 前面挂纯 HTTP 反向代理的现场（或压测桩）也能连；
        //   同时让这条链路可端到端测试（不再必须现造一张证书）。
        _origin = $"{(useTls ? "https" : "http")}://{host.Trim()}:{gsaPort}";
        _base = _origin + "/gmp";

        _cookies = new CookieContainer();
        var handler = new SocketsHttpHandler
        {
            // ★ 关掉自动 cookie：开着时手动 Cookie 头会被忽略，而容器又按 Set-Cookie 的
            //   Path（gsad 给的是 /login）漏发 —— 两条路都堵死。全部手动管。
            UseCookies = false,
            // ★ 绕过系统代理：走代理时 gsad 回 406（另一套部署实测）
            UseProxy = false,
            // ★★ 连接超时单独给短值：Auto 模式是"先 GSA 再 GMP"，
            //    若 9392 不通却按 300s 等下去，用户会以为产品卡死了。10s 足够判断"这个端口不通"。
            ConnectTimeout = TimeSpan.FromSeconds(10),
        };

        if (tlsNoVerify || !string.IsNullOrEmpty(tlsCaFile))
            handler.SslOptions.RemoteCertificateValidationCallback = (_, _, _, _) => true;

        // 整体超时留给长命令（get_reports 可能几十秒），连接超时已由 ConnectTimeout 兜住
        _http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(180) };
        _http.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", "TestStudio-GSA");

        return Task.CompletedTask;
    }

    public async Task<bool> AuthenticateAsync(string username, string password, CancellationToken token)
    {
        if (_http is null) throw new InvalidOperationException("GSA 未连接");

        _user = username ?? "";
        _pass = password ?? "";

        if (_user.Length == 0 || _pass.Length == 0)
        {
            LogService.Instance.AddLog("GsaClient", "GSA 登录失败：没有配置账号或口令", "warning");
            return false;
        }

        try
        {
            string lastBody = "";

            // ★★★ 2026-11-19（真机校准）：**登录端点在 gsad 27 挪到了 `/login`**。
            //   往 `/gmp` 发 cmd=login 时，27.x 会把它当成"没带 token 的普通命令"，
            //   回的是 `Token missing or bad. Please login again.` —— 看起来像"口令错"，
            //   实际是请求压根没进登录分支（这一条卡了很久）。
            //   所以两个端点都试：`/login`（27+）优先，`/gmp`（22/24 老版本）兜底。
            foreach (string url in new[] { _origin + "/login", _base })
            {
                using var form = new FormUrlEncodedContent(new Dictionary<string, string>
                {
                    ["cmd"] = "login",
                    ["login"] = _user,
                    ["password"] = _pass,
                });

                using var resp = await _http.PostAsync(url, form, token);
                string body = await resp.Content.ReadAsStringAsync(token);
                lastBody = body;

                var tokenMatch = Regex.Match(body, "<token>([^<]+)</token>");

                // ★ 自己解析 Set-Cookie（容器不再参与请求发送）
                string sid = "";
                if (resp.Headers.TryGetValues("Set-Cookie", out var setCookies))
                    foreach (string sc in setCookies)
                    {
                        var m2 = Regex.Match(sc, @"GSAD_SID=([^;,\s]+)");
                        if (m2.Success) { sid = m2.Groups[1].Value; break; }
                    }

                if (!string.IsNullOrEmpty(sid))
                {
                    _sid = sid;

                    // ★★★ 2026-11-19（真机校准，关键）：**按路径显式登记，不要指望容器泛化**。
                    //   gsad 在 `/login` 上发的 `Set-Cookie` 带 `Path=/login`，
                    //   容器就只对那个路径发它 ⇒ `/gmp` 的命令全被判"未登录"，
                    //   而错误表现是回一段 `<client_address>` 页面片段（HTTP 200），
                    //   既不是 401 也不是异常 —— 最容易被误读成"这台机器没有目标"。
                    foreach (string path in new[] { "/", "/gmp", "/login" })
                    {
                        try { _cookies!.Add(new Uri(_origin + path), new Cookie("GSAD_SID", sid)); }
                        catch { }
                    }
                }

                // 端点不对的特征：gsad 说"token 缺失"（它没把这次请求当登录）
                if (body.Contains("Token missing or bad", StringComparison.OrdinalIgnoreCase))
                    continue;

                if (!tokenMatch.Success || string.IsNullOrEmpty(sid) || body.Contains("Login failed"))
                {
                    // 端点对了但被拒（账号/口令）—— 换端点没有意义，直接报
                    LogService.Instance.AddLog("GsaClient",
                        $"GSA 登录被拒（{url}）：{body[..Math.Min(200, body.Length)]}", "warning");
                    IsAuthenticated = false;
                    return false;
                }

                _token = tokenMatch.Groups[1].Value;


                // gsad 24.16 不认 get_version；协议版本只能从登录响应里取
                var env = Regex.Match(body, "<envelope>[\\s\\S]*?<version>([^<]+)</version>");
                if (env.Success)
                    ProtocolVersion = Regex.Replace(env.Groups[1].Value, "~git.*$", "").Trim();

                IsAuthenticated = true;
                LogService.Instance.AddLog("GsaClient",
                    $"GSA 登录成功：{url}（协议 {ProtocolVersion}）", "success");
                return true;
            }

            LogService.Instance.AddLog("GsaClient",
                $"GSA 登录失败：两个登录端点都不认（{_origin}/login、{_base}）。"
                + $"最后一次响应：{lastBody[..Math.Min(200, lastBody.Length)]}", "warning");
            IsAuthenticated = false;
            return false;
        }
        catch (Exception ex)
        {
            LogService.Instance.AddLog("GsaClient", $"GSA 登录异常：{ex.Message}", "error");
            IsAuthenticated = false;
            return false;
        }
    }

    public async Task<XDocument> SendGmpAsync(string xmlCommand, CancellationToken token)
    {
        XElement root;
        try { root = XDocument.Parse(xmlCommand).Root!; }
        catch (Exception ex) { throw new InvalidOperationException($"GMP 命令不是合法 XML：{ex.Message}", ex); }

        // ★ 2026-11-19：**本地应答必须放在"未连接"检查之前**。
        //   原来先抛"GSA 未连接"，于是"连不上时问一下版本"得到的是连接异常 ——
        //   而这两个命令根本不需要网络（authenticate 走表单、get_version 用登录时拿到的版本）。
        //   连接失败后想报版本做诊断的场景，恰恰是这里最需要能答的时候。
        if (root.Name.LocalName == "authenticate")
            return XDocument.Parse(IsAuthenticated
                ? "<authenticate_response status=\"200\" status_text=\"OK\"/>"
                : "<authenticate_response status=\"401\" status_text=\"Unauthorized\"/>");

        // gsad 不支持 get_version（24.16 实测 400）：本地应答，别发网络
        if (root.Name.LocalName == "get_version")
            return XDocument.Parse(
                $"<get_version_response status=\"200\" status_text=\"OK\"><version>{ProtocolVersion}</version></get_version_response>");

        if (_http is null) throw new InvalidOperationException("GSA 未连接");

        var cmd = GsaCommand.FromXml(root);

        try
        {
            // ★★★ 2026-11-19（真机校准）：形式按**读写**分，两种都实测过。
            //   读：GET ?cmd=…（POST 表单会被 400，XML body 会被 406）
            //   写：POST multipart（老 gsad 的硬要求；27.x 也接受）
            //   任一路回"命令不认识"就换另一种 —— 兼顾不同版本。
            string body = cmd.IsWrite
                ? await PostFormAsync(cmd, token)
                : await GetAsync(cmd, token);

            // 换形式兜底：老 gsad 写操作只认 multipart（表单会被判"没收到 token"），
            // 新版反过来。任一路给出"命令不认识/令牌缺失"就换另一条。
            if (LooksLikeUnknownCommand(body) || LooksLikeTokenMissing(body))
                body = cmd.IsWrite
                    ? await PostMultipartAsync(cmd, token)
                    : await GetAsync(cmd, token);

            if (string.IsNullOrWhiteSpace(body))
                throw new InvalidOperationException($"GSA 命令 {cmd.Name} 返回空响应");

            var doc = NormalizeResponse(body);

            // ★ gsad 的错误回包：<gsad_response status="400"><message>…</message></gsad_response>
            //   （或 <*_response status="4xx">）。不识别就会"成功返回一个空结构"，
            //   上层把它读成"0 条" —— 又是那种不报错的错。
            if (doc.Root?.Name.LocalName == "gsad_response")
            {
                string msg = doc.Root.Element("message")?.Value ?? "（没有说明）";
                throw new InvalidOperationException($"gsad 拒绝执行 {cmd.Name}：{msg}");
            }

            return doc;
        }
        catch (HttpRequestException ex) when (ex.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
        {
            // token 过期：重登一次（口令已经在 AuthenticateAsync 里记住）
            LogService.Instance.AddLog("GsaClient", $"GSA token 失效，重登后重试 {cmd.Name}", "warning");
            if (!await AuthenticateAsync(_user, _pass, token))
                throw new InvalidOperationException("GSA 登录状态失效且重登失败", ex);

            string body = cmd.IsWrite
                ? await PostMultipartAsync(cmd, token)
                : await GetAsync(cmd, token);

            return NormalizeResponse(body);
        }
    }

    /// <summary>
    /// **剥掉 gsad 的 `&lt;envelope&gt;` 外壳**（2026-11-19 修）。
    ///
    /// <para><b>为什么这是必修的 bug</b>：gsad 的响应长这样 ——</para>
    /// <code>
    /// &lt;envelope&gt;
    ///   &lt;version&gt;22.4&lt;/version&gt;
    ///   &lt;get_tasks_response status="200"&gt;&lt;task id="t1"&gt;…&lt;/task&gt;&lt;/get_tasks_response&gt;
    /// &lt;/envelope&gt;
    /// </code>
    /// <para>而 <c>GvmService</c> 全部按 `doc.Root.Element("task")` / `doc.Root.Element("report")`
    /// 取值。不剥壳时 Root 是 `envelope`：轮询直接抛"任务不存在"，报告解析成 0 条 ——
    /// **两种都不报错**，一个看起来像任务丢了，一个看起来像这台机器很干净。
    /// 这正是"连得上但命令全失败"最坏的一种表现。</para>
    /// <para>选择规则：优先名字以 `_response` 结尾的子元素（gsad 真正的载荷），
    /// 没有才退回第一个子元素；不做深度改写，保持与 GMP 直连同形。</para>
    /// </summary>
    internal static XDocument NormalizeResponse(string body)
    {
        var doc = XDocument.Parse(body);
        var root = doc.Root;
        if (root is null) return doc;

        return new XDocument(Unwrap(root));

        // 递归剥壳。真机（gsad 27.2.0）的响应是**两层**：
        //   <envelope>…元数据…<get_targets><get_targets_response><target/>…</get_targets_response></get_targets></envelope>
        // 只剥一层会停在 <get_targets> 上，而调用方读的是 Root.Element("target") —— 又是 0 条。
        static XElement Unwrap(XElement e)
        {
            // ① envelope：优先 *_response；否则取"有子元素的"（元数据 client_address/i18n/token 都是叶子）
            if (e.Name.LocalName == "envelope")
            {
                var inner = e.Elements().FirstOrDefault(x =>
                                x.Name.LocalName.EndsWith("_response", StringComparison.OrdinalIgnoreCase))
                            ?? e.Elements().FirstOrDefault(x => x.HasElements)
                            ?? e.Elements().FirstOrDefault();

                return inner is null ? e : Unwrap(inner);
            }

            // ② <get_targets><get_targets_response><target/>…：response 里**有内容**才下钻。
            //   反例（实测）：<get_feeds><get_feeds_response status="200"/>
            //   <feed_owner_set/><feed>…</feed></get_feeds> —— response 是**空状态壳**，
            //   载荷在父元素自己身上。一律下钻会得到空壳，读成"没有漏洞库"。
            if (!e.Name.LocalName.EndsWith("_response", StringComparison.OrdinalIgnoreCase))
            {
                var kids = e.Elements().ToList();

                // 唯一子元素就是 *_response ⇒ 下钻。
                //   <get_targets><get_targets_response><target/>…</…></get_targets>   → 下钻
                //   <create_target><create_target_response status="201" id="…"/></create_target> → 下钻
                //   （注意第二种 response 是**空的**，只带属性 —— 用 HasElements 判会漏，
                //     结果 status/id 全读成空，报"创建目标失败 [status=]"，极难看出是结构问题）
                if (kids.Count == 1 &&
                    kids[0].Name.LocalName.EndsWith("_response", StringComparison.OrdinalIgnoreCase))
                    return Unwrap(kids[0]);

                // 多个兄弟元素 ⇒ 载荷在父层自己身上（<get_feeds> 就是这样），不下钻
            }

            return e;
        }
    }

    /// <summary>
    /// 手写的 `Cookie` 头（`GSAD_SID=…`）。
    /// <para>为什么不只靠 CookieContainer：登录 endpoint 是 `/login`，它发的 cookie
    /// Path 也可能带路径；靠容器自动匹配会漏发，而漏发的表现是"请重新登录" —
    /// 与令牌无关，极易误判成口令问题。这里显式带，保证每个 `/gmp` 请求都有。</para>
    /// </summary>
    private string CookieHeader => _sid.Length > 0 ? $"GSAD_SID={_sid}" : "";

    /// <summary>gsad 说"令牌/会话缺失"（多发生在发送形式不对时，不是真的没登录）。</summary>
    private static bool LooksLikeTokenMissing(string body)
        => body.Contains("Token missing or bad", StringComparison.OrdinalIgnoreCase)
           || body.Contains("Cookie missing or bad", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// **写命令的正确形式**（gsad 27 实测）：`POST /gmp` + `application/x-www-form-urlencoded`，
    /// 字段里带 `cmd=` 与 `token=`，同时带 `X-GVM-Token` 与 `Cookie`。
    /// <para>老版本要 multipart（见 <see cref="PostMultipartAsync"/>），两个都保留，
    /// 由 <see cref="SendGmpAsync"/> 按错误特征回退。</para>
    /// </summary>
    private async Task<string> PostFormAsync(GsaCommand cmd, CancellationToken token)
    {
        var form = new Dictionary<string, string>(cmd.Fields) { ["token"] = _token };

        using var req = new HttpRequestMessage(HttpMethod.Post, _base)
        {
            Content = new FormUrlEncodedContent(form)
        };
        req.Headers.TryAddWithoutValidation("X-GVM-Token", _token);
        if (CookieHeader.Length > 0)
            req.Headers.TryAddWithoutValidation("Cookie", CookieHeader);

        using var resp = await _http!.SendAsync(req, token);
        string body = await resp.Content.ReadAsStringAsync(token);

        if (!resp.IsSuccessStatusCode && string.IsNullOrWhiteSpace(body))
            resp.EnsureSuccessStatusCode();

        return body;
    }

    /// <summary>gsad 说"命令不认识"时的特征串（用于决定要不要换发送形式）。</summary>
    private static bool LooksLikeUnknownCommand(string body)
        => body.Contains("Unknown command", StringComparison.OrdinalIgnoreCase)
           || body.Contains("No valid command", StringComparison.OrdinalIgnoreCase);

    private async Task<string> GetAsync(GsaCommand cmd, CancellationToken token)
    {
        var query = new Dictionary<string, string>(cmd.Fields) { ["token"] = _token };
        string url = _base + "?" + string.Join("&", query.Select(kv =>
            $"{Uri.EscapeDataString(kv.Key)}={Uri.EscapeDataString(kv.Value ?? "")}"));

        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        req.Headers.TryAddWithoutValidation("X-GVM-Token", _token);
        if (CookieHeader.Length > 0)
            req.Headers.TryAddWithoutValidation("Cookie", CookieHeader);

        using var resp = await _http!.SendAsync(req, token);
        string body = await resp.Content.ReadAsStringAsync(token);

        if (!resp.IsSuccessStatusCode && string.IsNullOrWhiteSpace(body))
            resp.EnsureSuccessStatusCode();

        return body;
    }

    private async Task<string> PostMultipartAsync(GsaCommand cmd, CancellationToken token)
    {
        // ★ 写操作必须是 multipart，且 token 作为**表单字段**一起提交
        var form = new MultipartFormDataContent
        {
            { new StringContent(_token), "token" },
        };
        foreach (var (key, value) in cmd.Fields)
            form.Add(new StringContent(value ?? ""), key);

        using var req = new HttpRequestMessage(HttpMethod.Post, _base) { Content = form };
        req.Headers.TryAddWithoutValidation("X-GVM-Token", _token);
        if (CookieHeader.Length > 0)
            req.Headers.TryAddWithoutValidation("Cookie", CookieHeader);

        using var resp = await _http!.SendAsync(req, token);
        string body = await resp.Content.ReadAsStringAsync(token);

        if (!resp.IsSuccessStatusCode && string.IsNullOrWhiteSpace(body))
            resp.EnsureSuccessStatusCode();

        return body;
    }

    public void Dispose()
    {
        _disposed = true;
        try { _http?.Dispose(); } catch { }
        _http = null;
    }
}

/// <summary>
/// GMP 原始 XML → GSA 的 `cmd` + 表单字段（2026-11-19）。
///
/// <para>GMP 命令的形状很规整：根元素是命令名，参数要么是根上的属性
/// （<c>&lt;get_report report_id="x" format_id="y"/&gt;</c>），
/// 要么是带 <c>id</c> 属性的子元素（<c>&lt;config id="c1"/&gt;</c> → <c>config=c1</c>），
/// 要么是纯文本子元素（<c>&lt;name&gt;n&lt;/name&gt;</c> → <c>name=n</c>）。</para>
///
/// <para><b>为什么单独抽出来</b>：它是"连得上但命令全失败"的唯一风险点，而它不产生任何日志。
/// 做成纯函数才能用单测锁住（见 <c>GsaCommandTests</c>）。</para>
/// </summary>
public sealed record GsaCommand(string Name, Dictionary<string, string> Fields, bool IsWrite)
{
    public static GsaCommand FromXml(XElement root)
    {
        string name = root.Name.LocalName;
        var fields = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        // ★★★ 2026-11-19（真机校准，致命）：**必须把命令名本身放进去**。
        //   gsad 的 HTTP 入口靠 `cmd=<命令名>` 识别要执行什么；只发参数不发 cmd，
        //   它会回 `No valid command for gmp.` —— 看起来像"命令不存在"，
        //   实际是"你没告诉我要执行哪条命令"。
        //   之前一直是缺的：登录能成功（那条路径手写了 cmd=login），
        //   而 get_targets/get_tasks/get_reports **一条都发不出去**。
        //   假 gsad 的端到端测试没抓到，是因为桩不校验 cmd —— 桩也必须校验。
        fields["cmd"] = name;

        // 根上的属性就是参数
        foreach (var attr in root.Attributes())
            fields[attr.Name.LocalName] = attr.Value;

        foreach (var child in root.Elements())
        {
            string key = child.Name.LocalName;
            var idAttr = child.Attribute("id");

            if (idAttr is not null)
            {
                // ★★★ 2026-11-19（真机校准）：**`<x id="v"/>` 必须映射成 `x_id=v`**。
                //   gsad 的 cmd 表单接口用的是 GMP 参数名：`port_list_id` / `config_id` /
                //   `target_id` / `scanner_id`。映射成 `x` 会让服务端收到空的那个
                //   —— 报 `Given port_list_id was invalid`，看起来像"ID 不对"，
                //   实际是"根本没这个字段"。
                fields[key + "_id"] = idAttr.Value;               // <config id="c1"/> → config_id=c1
                continue;
            }

            if (child.HasElements)
            {
                // 深层嵌套：摊平成 key_subkey，避免静默丢参数（丢参数比报错更难查）
                foreach (var grand in child.Elements())
                    fields[$"{key}_{grand.Name.LocalName}"] =
                        grand.Attribute("id")?.Value
                        ?? grand.Attribute("task_id")?.Value
                        ?? grand.Value;
                continue;
            }

            // ★ 没有 id、也不是纯文本，但**带其它属性**（如 <tasks task_id="t9"/>）：
            //   旧写法只取 child.Value（空串），于是 task_id 被静默丢成空字段。
            var attrs = child.Attributes().ToList();
            if (attrs.Count > 0)
            {
                foreach (var attr in attrs)
                    fields[$"{key}_{attr.Name.LocalName}"] = attr.Value;
                if (!string.IsNullOrEmpty(child.Value))
                    fields[key] = child.Value;
                continue;
            }

            // ★★★ 2026-11-19（真机校准）：**空值字段不发送**。
            //   gsad 27 的 cmd 接口把 `exclude_hosts=`（空串）当成"给了个无效值"，
            //   报 `Given exclude_hosts was invalid` / `Given target_ssh_credential was invalid`
            //   —— 一个接一个地报，看起来像"参数全错"，实际是"别把空值当参数发"。
            if (child.Value.Length == 0) continue;

            fields[key] = child.Value;                            // <name>n</name> → name=n
        }

        // get_* 是读命令；其余（create_/start_/stop_/delete_/modify_…）一律按写操作走 multipart
        bool isWrite = !name.StartsWith("get_", StringComparison.OrdinalIgnoreCase);

        return new GsaCommand(name, fields, isWrite);
    }
}
