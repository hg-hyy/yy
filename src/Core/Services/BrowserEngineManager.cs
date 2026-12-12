using System.Diagnostics;
using System.Net.Http;

namespace Core.Services;

/// <summary>执行段使用的浏览器引擎.</summary>
public enum BrowserEngineKind
{
    /// <summary>产品自带的内置浏览器(WebView2,CDP 9222).Windows 桌面默认.</summary>
    WebView2,

    /// <summary>外部无头引擎 moli(`moli serve`,同样听 9222).</summary>
    Moli,

    /// <summary>
    /// 自带的 Playwright Chromium(以 `--remote-debugging-port=9222` 起,由本类拉起与收掉).
    ///
    /// <para><b>为什么需要第三种</b>(2026-12-06):前两种在**无人值守/Linux** 上都不可用 ——
    /// WebView2 只有 Windows 有,而 TUI 部署里通常没有 moli.exe。
    /// 实测(128/openEuler):`Navigate` 要能用,9222 上必须有人;过去只能手工
    /// `chrome --headless=new --remote-debugging-port=9222`,重启一次就没了。</para>
    ///
    /// <para><b>非 Windows 上的默认值</b>:见 <see cref="BrowserEngineManager.Kind"/> ——
    /// WebView2 在 Linux/macOS 上根本不存在,配成它也只会空转,所以落到本值。</para>
    /// </summary>
    Chromium,
}

/// <summary>
/// 执行段浏览器引擎的"谁在提供 CDP 端点"(2026-11-18).
///
/// <para><b>为什么需要它</b>:执行链(<c>TestRunViewModel</c> / <c>run-sut-suite</c> /
/// <c>replay-live</c>)全部是 <c>ConnectOverCDP("http://127.0.0.1:9222")</c> —— 端点固定,
/// 而"谁在 9222 上"过去只有内置浏览器一个答案.要让无人值守在没有界面的进程里跑,
/// 就必须有人负责**把端点拉起来**,并且在结束时收掉.</para>
///
/// <para><b>默认不变</b>:没配置(或配成 <c>webview2</c>)时本类什么都不做,
/// 行为与旧实现逐字一致 —— 这条是硬要求,否则"装个新功能把老路径搞坏".</para>
///
/// <para><b>端口为什么固定 9222</b>:执行链里除了本类还有多处直接写 9222
/// (<c>run-sut-suite</c> 的预检,Lighthouse 的 <c>--port</c>,replay 工具).
/// 把端口做成可配而不改那些调用点,只会得到"一半连 A 一半连 B"的诡异状态.</para>
/// </summary>
public static class BrowserEngineManager
{
    /// <summary>CDP 端口(与执行链各处保持一致).</summary>
    public const int Port = 9222;

    /// <summary>
    /// moli 的**实测基准版本**（2026-12-02）。
    ///
    /// <para><c>docs/sut-gap-report-2026-11-18.md</c> 里的保真度结论
    /// （moli 48/51 = 94.1%）是**按 1.1.26 测出来的**。版本不同，那组数字就不再适用 ——
    /// 而现象只是"用例莫名其妙失败"，没人会往引擎版本上想。</para>
    ///
    /// <para>所以启动时探一次版本并写进日志：低于基准就明确提示"保真度结论不适用"，
    /// 而不是让它静默跑出一堆无法解释的失败。<b>不阻断执行</b>——阻断会让人没法排查。</para>
    /// </summary>
    public const string TestedMoliVersion = "1.1.26";

    /// <summary>最近一次探测到的 moli 版本（<c>1.1.26</c> 形态；null = 没探到/没跑 moli）。</summary>
    public static string? LastMoliVersion { get; private set; }

    /// <summary>执行链连接的端点.</summary>
    public static string Endpoint => $"http://127.0.0.1:{Port}";

    /// <summary>配置文件:<c>{程序目录}/TestStudio/logs/browser-engine.txt</c>(改完下一次执行生效).</summary>
    public static string ConfigPath =>
        Path.Combine(Core.Services.DataRoot.Resolve(), "logs", "browser-engine.txt");

    /// <summary>测试与门禁用:换掉配置路径(null = 用默认).</summary>
    public static string? ConfigPathOverride { get; set; }

    private static string EffectiveConfigPath => ConfigPathOverride ?? ConfigPath;

    /// <summary>我们自己拉起,因而需要负责收掉的进程(复用别人的实例时为空).</summary>
    private static Process? _owned;

    /// <summary>并发闸门:两次执行同时进来只起一个进程.</summary>
    private static readonly SemaphoreSlim Gate = new(1, 1);

    /// <summary>当前配置的引擎类型.</summary>
    public static BrowserEngineKind Kind
        => ResolveKind(ReadSetting("engine"), OperatingSystem.IsWindows());

    /// <summary>
    /// 配置值 → 引擎类型（纯函数，便于钉住"非 Windows 不会落在 WebView2"这条）。
    ///
    /// <para><b>为什么非 Windows 上 <c>webview2</c> 要落到 Chromium</b>：WebView2 是 Windows 组件，
    /// Linux/macOS 上配它等于"什么都不做"——而 <c>EnsureConfigTemplate</c> 首次运行写下的模板里
    /// 恰好就是 <c>engine=webview2</c>（实测 128 的 <c>logs/browser-engine.txt</c> 就是这一份），
    /// 于是"装好就配错"。这里按平台纠正，而不是要求人先编辑配置文件才能跑。</para>
    ///
    /// <para>显式 <c>moli</c> 仍然优先：用户既然写了 moli，就按 moli 走，找不到再明确报错。</para>
    /// </summary>
    internal static BrowserEngineKind ResolveKind(string? configured, bool isWindows)
    {
        var v = (configured ?? "").Trim().ToLowerInvariant();

        return v switch
        {
            "moli" => BrowserEngineKind.Moli,
            "chromium" or "chrome" or "playwright" or "cdp" => BrowserEngineKind.Chromium,
            // webview2 / auto / 空：WebView2 只在 Windows 存在
            _ => isWindows ? BrowserEngineKind.WebView2 : BrowserEngineKind.Chromium,
        };
    }

    /// <summary>
    /// Chromium 是否无头运行（2026-12-10，<c>headless=off</c> 开关）。
    ///
    /// <para><b>为什么要有</b>：默认无头适合 CI/无人值守；用户想"看着浏览器在动"时需要弹出窗口。
    /// 这个键**只作用于 Chromium 分支** —— WebView2 是桌面产品自带的可见浏览器，moli 是外部
    /// 无头引擎，两者都不读它，所以不会影响 WPF / moli 的功能测试。</para>
    ///
    /// <para><b>headless shell 永远无头</b>：它是 Playwright 的专用无头内核，再传 <c>--headless</c>
    /// 会被拒，所以开关对它无效（保持无头）。</para>
    /// </summary>
    internal static bool ResolveHeadless(string? configured, bool headlessShell)
    {
        if (headlessShell) return true;

        var v = (configured ?? "").Trim().ToLowerInvariant();
        return v switch
        {
            "off" or "false" or "0" or "no" or "headed" or "window" or "show" => false,
            _ => true,   // 空 / on / true / auto：默认无头
        };
    }

    /// <summary>
    /// Chromium 是否忽略证书错误（2026-12-10，<c>ignoreCertErrors</c> 开关）。
    ///
    /// <para><b>为什么默认忽略</b>：内网 SUT 基本都是自签名证书，不忽略就
    /// <c>ERR_CERT_COMMON_NAME_INVALID</c> / <c>ERR_CERT_AUTHORITY_INVALID</c>，浏览器根本进不去。
    /// WebView2（<c>WebView2EnvironmentProvider</c>）与执行链（<c>FlowBrowserAutomation</c>）
    /// 早就加了 <c>--ignore-certificate-errors</c>，只有这里漏了 ⇒ 聊天链走 chromium 就进不去内网。</para>
    ///
    /// <para>写 <c>ignoreCertErrors=off</c> 可关闭（公网场景不想跳过证书校验时）。</para>
    /// </summary>
    internal static bool ResolveIgnoreCertErrors(string? configured)
    {
        var v = (configured ?? "").Trim().ToLowerInvariant();
        return v is not ("off" or "false" or "0" or "no");
    }

    // ── ★ 2026-12-02：moli 版本契约（探版本 / 解析 / 与实测基准比较）────────────

    /// <summary>
    /// 解析 <c>moli --version</c> 的输出里的三段版本号。
    /// <para>容忍 <c>moli 1.1.26</c> / <c>moli.exe v1.1.26</c> / 纯 <c>1.1.26</c>；
    /// 两段（<c>1.1</c>）按 patch=0 处理；认不出返回 null（**不抛**）。</para>
    /// </summary>
    public static (int Major, int Minor, int Patch)? ParseVersion(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;

        var match = System.Text.RegularExpressions.Regex.Match(
            text, @"(\d+)\.(\d+)(?:\.(\d+))?");

        if (!match.Success) return null;

        int major = int.Parse(match.Groups[1].Value);
        int minor = int.Parse(match.Groups[2].Value);
        int patch = match.Groups[3].Success ? int.Parse(match.Groups[3].Value) : 0;
        return (major, minor, patch);
    }

    /// <summary>这个版本是否**低于**实测基准（<see cref="TestedMoliVersion"/>）。</summary>
    public static bool IsBelowTested((int Major, int Minor, int Patch)? version)
    {
        if (version is not { } v) return false;
        if (ParseVersion(TestedMoliVersion) is not { } tested) return false;

        if (v.Major != tested.Major) return v.Major < tested.Major;
        if (v.Minor != tested.Minor) return v.Minor < tested.Minor;
        return v.Patch < tested.Patch;
    }

    /// <summary>
    /// 跑一次 <c>moli --version</c>（3 秒超时）。探不到就返回 null ——
    /// 版本探测是**提示性**的，不能因为它挡住执行。
    /// </summary>
    public static async Task<string?> ProbeVersionAsync(string exe, CancellationToken ct = default)
    {
        try
        {
            var psi = new ProcessStartInfo(exe, "--version")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                WorkingDirectory = Path.GetDirectoryName(exe) ?? AppContext.BaseDirectory,
            };

            using var process = Process.Start(psi);
            if (process is null) return null;

            var stdout = process.StandardOutput.ReadToEndAsync();
            var stderr = process.StandardError.ReadToEndAsync();

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(3));

            var text = await stdout.WaitAsync(timeout.Token).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(text))
                text = await stderr.WaitAsync(timeout.Token).ConfigureAwait(false);

            try { if (!process.HasExited) process.Kill(entireProcessTree: true); } catch { }

            return string.IsNullOrWhiteSpace(text) ? null : text.Trim();
        }
        catch
        {
            return null;   // 超时 / 没有 --version / 权限：都当"探不到"
        }
    }

    /// <summary>
    /// 写相对 <c>moliPath</c> 时依次尝试的三个基点（**顺序即优先级**）。
    ///
    /// <para><b>为什么是三个</b>（2026-12-02 补）：路径铁律是"工具 exe 放 <c>TestStudio\Tools\</c>"，
    /// 但"哪个 TestStudio"在数据根迁移（2026-11-30，默认改到 <c>%USERPROFILE%\TestStudio</c>）之后
    /// 变成了两个不同的目录，而旧实现只认其中两个基点，**恰好漏掉了铁律那个**：</para>
    /// <list type="number">
    /// <item><c>&lt;程序目录&gt;</c> —— 便携分发时写 <c>tools/moli.exe</c>；</item>
    /// <item><c>&lt;程序目录&gt;/TestStudio</c> —— ★ 路径铁律的落点（发行资产：DefaultSkills、
    ///   DefaultAgents、Tools 都在这里）。<b>迁移前它就是数据根</b>，所以老代码里
    ///   "配置目录的上级" 恰好等于它；迁移后配置在 <c>%USERPROFILE%\TestStudio\logs</c>，
    ///   上级变成了用户数据根 ⇒ 这一层被静默吞掉（"配置写了 Tools/moli.exe 却报找不到"）；</item>
    /// <item><c>&lt;数据根&gt;</c> —— 用户自己把工具放在 <c>%USERPROFILE%\TestStudio\Tools</c> 时
    ///   仍然写 <c>Tools/moli.exe</c>。</item>
    /// </list>
    /// </summary>
    public static IReadOnlyList<string> RelativeMoliBases(string? baseDir = null, string? dataRoot = null)
    {
        var b = baseDir ?? AppDomain.CurrentDomain.BaseDirectory;
        var d = dataRoot ?? DataRoot.Resolve();

        return
        [
            b,
            Path.Combine(b, "TestStudio"),
            d,
        ];
    }

    /// <summary>
    /// 没配 <c>moliPath</c> 时按顺序找的默认位置（"放进 Tools 就能用"，不必写配置）。
    /// <para>顺序：铁律落点（发行资产）→ 用户数据根。抽成纯函数便于单测钉住顺序。</para>
    /// </summary>
    public static IReadOnlyList<string> DefaultMoliCandidates(string? baseDir = null, string? dataRoot = null)
    {
        var b = baseDir ?? AppDomain.CurrentDomain.BaseDirectory;
        var d = dataRoot ?? DataRoot.Resolve();

        return
        [
            Path.Combine(b, "TestStudio", "Tools", "moli.exe"),
            Path.Combine(d, "Tools", "moli.exe"),
        ];
    }

    /// <summary>
    /// 解析一个"用户填的路径"：绝对路径只看它自己；相对路径依次试 <paramref name="bases"/>。
    /// <para>抽成纯函数：路径解析写错的表现是"配置明明写了却报找不到"，而错误信息
    /// 不会提示基点不对 —— 只能靠单测钉住。</para>
    /// </summary>
    public static string? ResolveConfiguredPath(string? configured, IReadOnlyList<string> bases)
    {
        if (string.IsNullOrWhiteSpace(configured)) return null;

        if (Path.IsPathRooted(configured))
            return File.Exists(configured) ? configured : null;

        foreach (var b in bases)
        {
            try
            {
                var full = Path.GetFullPath(Path.Combine(b, configured));
                if (File.Exists(full)) return full;
            }
            catch { /* 非法路径组合：跳过这个基点 */ }
        }

        return null;
    }

    /// <summary>moli 可执行文件路径:配置优先,其次"放进 Tools"的默认位置,最后 PATH.</summary>
    public static string? ResolveMoliPath()
    {
        var configured = ReadSetting("moliPath");

        // ★ 2026-12-02：三个基点（含路径铁律的 <程序目录>/TestStudio）——
        //   旧实现只有两个，恰好漏掉铁律那层（见 RelativeMoliBases 的说明）。
        var byConfig = ResolveConfiguredPath(configured, RelativeMoliBases());
        if (byConfig is not null) return byConfig;

        // 配了却没找到 ⇒ 不再回落到"默认位置"：用户明确指了路径，静默换一个才是坑。
        if (!string.IsNullOrWhiteSpace(configured)) return null;

        // ★ 2026-12-02：没配置时按铁律位置找 —— "放进 Tools 就能用"才算铁律。
        foreach (var candidate in DefaultMoliCandidates())
            if (File.Exists(candidate)) return candidate;

        var env = Environment.GetEnvironmentVariable("MOLI_PATH");
        if (!string.IsNullOrWhiteSpace(env) && File.Exists(env)) return env;

        var onPath = FindOnPath("moli.exe");
        return onPath;
    }

    /// <summary>
    /// 确保端点可用.
    ///
    /// <para>三种情况:① 配的是内置浏览器 ⇒ 直接返回(调用方沿用旧路径);
    /// ② 已经有 moli 在 9222 上 ⇒ 复用(可能是上一次残留的实例,见 <see cref="Shutdown"/> 的备注);
    /// ③ 都没有 ⇒ 拉起一个,等它 ready.</para>
    /// </summary>
    public static async Task<(bool Ok, string Message)> EnsureReadyAsync(CancellationToken ct = default)
    {
        EnsureConfigTemplate();

        var kind = Kind;

        // 内置浏览器:调用方沿用旧路径,这里什么都不做(默认不变是硬要求)
        if (kind == BrowserEngineKind.WebView2)
            return (true, "内置浏览器（WebView2）");

        await Gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            return kind == BrowserEngineKind.Moli
                ? await EnsureMoliCoreAsync(ct).ConfigureAwait(false)
                : await EnsureChromiumCoreAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            Gate.Release();
        }
    }

    /// <summary>moli 分支:复用已在跑的实例,否则 `moli serve` 拉起来.</summary>
    private static async Task<(bool Ok, string Message)> EnsureMoliCoreAsync(CancellationToken ct)
    {
        {
            // ① 端口上已经有东西:是 moli 就复用,不是就明确报冲突(不要盲目 kill 别人)
            var probe = await ProbeAsync(ct).ConfigureAwait(false);
            if (probe.Reachable)
            {
                if (probe.IsMoli && ParseVersion(probe.Version) is { } reused)
                {
                    LastMoliVersion = $"{reused.Major}.{reused.Minor}.{reused.Patch}";
                }

                return probe.IsMoli
                    ? (true, $"复用已在运行的 moli（CDP {Port}"
                             + (LastMoliVersion is null ? "" : $"，v{LastMoliVersion}") + "）"
                             + (ParseVersion(probe.Version) is { } rv && IsBelowTested(rv)
                                 ? $"；⚠ moli 版本 v{LastMoliVersion} 低于实测基准 {TestedMoliVersion}"
                                 : ""))
                    : (false, $"CDP {Port} 已被其它程序占用（不是 moli）。请关闭内置浏览器的调试端口后重试，"
                              + "或把 browser-engine.txt 的 engine 改回 auto（Windows 上即内置浏览器）。");
            }

            // ② 找 moli
            var exe = ResolveMoliPath();
            if (exe is null)
            {
                return (false, $"配置要求用 moli 执行，但没找到 moli.exe。"
                               + $"请在 {EffectiveConfigPath} 里写 moliPath=... 或把 moli 放进 PATH，"
                               + "或把 engine 改回 auto。");
            }

            // ★ 2026-12-02：版本契约。探一次版本（3 秒超时，探不到不影响执行），
            //   低于实测基准就明说"保真度结论不适用" —— 不阻断，但绝不静默。
            var versionText = await ProbeVersionAsync(exe, ct).ConfigureAwait(false);
            var version = ParseVersion(versionText);
            LastMoliVersion = version is null ? null : $"{version.Value.Major}.{version.Value.Minor}.{version.Value.Patch}";
            var versionSuffix = LastMoliVersion is null ? "" : $"，v{LastMoliVersion}";
            var versionWarning = version is not null && IsBelowTested(version)
                ? $"；⚠ moli 版本 v{LastMoliVersion} 低于实测基准 {TestedMoliVersion}，"
                  + "docs/sut-gap-report-2026-11-18.md 的保真度结论（94.1%）不适用"
                : "";

            // ③ 拉起
            try
            {
                var args = $"serve --port {Port}"
                         + " --layout"                                  // 布局/截图/命中测试需要
                         + " --insecure-disable-tls-host-verification"   // 内网 SUT 基本都是自签证书
                         + " --remote-allow-origins *";                  // Playwright 的 CDP 握手带 Origin

                var psi = new ProcessStartInfo(exe, args)
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    WorkingDirectory = Path.GetDirectoryName(exe) ?? AppContext.BaseDirectory,
                };

                _owned = Process.Start(psi);
                if (_owned is null) return (false, "moli 进程启动失败（Process.Start 返回 null）。");

                // 不读走输出管道会写满阻塞(进程就"假死"了)
                _owned.OutputDataReceived += (_, _) => { };
                _owned.ErrorDataReceived += (_, _) => { };
                _owned.BeginOutputReadLine();
                _owned.BeginErrorReadLine();

                var deadline = DateTime.UtcNow.AddSeconds(20);
                while (DateTime.UtcNow < deadline)
                {
                    ct.ThrowIfCancellationRequested();

                    if (_owned.HasExited)
                        return (false, $"moli 启动后立即退出（exit={_owned.ExitCode}），参数或路径可能不对。");

                    var p2 = await ProbeAsync(ct).ConfigureAwait(false);
                    if (p2.Reachable)
                        return p2.IsMoli
                            ? (true, $"已启动 moli（pid={_owned.Id}，CDP {Port}{versionSuffix}）{versionWarning}")
                            : (false, $"CDP {Port} 上不是 moli —— 可能有别的浏览器抢先占用了端口。");

                    await Task.Delay(300, ct).ConfigureAwait(false);
                }

                return (false, $"moli 已启动（pid={_owned.Id}）但 {Port} 端口 20 秒内没就绪，请检查是否能直接运行 `moli serve`{versionSuffix}。");
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                return (false, "启动 moli 失败：" + ex.Message);
            }
        }
    }

    // ── Chromium 分支（2026-12-06：无人值守 / Linux 的默认引擎）──────────────────

    /// <summary>我们自己拉起的 Chromium（<see cref="Shutdown"/> 负责收掉）。</summary>
    private static Process? _ownedChromium;

    /// <summary>解析到的 Chromium 可执行文件；<c>HeadlessShell</c> 决定要不要传 <c>--headless=new</c>。</summary>
    public sealed record ChromiumBinary(string Path, bool HeadlessShell);

    /// <summary>
    /// Chromium 分支：9222 上已有浏览器就复用，否则用自带的 chromium 起一个 CDP 端点。
    ///
    /// <para><b>为什么用 <c>Process.Start</c> 而不是 Playwright 的 <c>LaunchAsync</c></b>：
    /// LaunchAsync 起出来的浏览器归 Playwright 所有（走 pipe），而我们要的是
    /// "一个任意 CDP 客户端都能连的端点"——产品里还有协同会话、执行链、Lighthouse 等
    /// 一堆 <c>ConnectOverCDP</c> 消费者。自己起进程 + <c>--remote-debugging-port</c> 才是这个语义。</para>
    /// </summary>
    private static async Task<(bool Ok, string Message)> EnsureChromiumCoreAsync(CancellationToken ct)
    {
        // ① 端口上已经有东西 ⇒ 直接复用（上次残留、用户手起的 Chrome、或 moli）
        var probe = await ProbeAsync(ct).ConfigureAwait(false);
        if (probe.Reachable)
        {
            if (probe.IsMoli && ParseVersion(probe.Version) is { } reused)
                LastMoliVersion = $"{reused.Major}.{reused.Minor}.{reused.Patch}";

            return (true, $"复用已在运行的浏览器（CDP {Port}"
                          + (probe.IsMoli ? $"，moli v{LastMoliVersion}" : "") + "）");
        }

        // ② 找 chromium
        var binary = ResolveChromiumPath();
        if (binary is null)
        {
            return (false,
                $"没找到可用的 Chromium。请在 {EffectiveConfigPath} 里写 chromiumPath=...，"
                + "或设置 TESTSTUDIO_CHROMIUM / PLAYWRIGHT_BROWSERS_PATH，"
                + "或执行 `npx playwright install chromium` 装一份内核。");
        }

        // ③ 起进程
        try
        {
            // 独立 profile：用系统默认 profile 会与用户已开的 Chromium 抢锁（"profile in use"）
            var profile = Path.Combine(Path.GetTempPath(), "teststudio-chromium-profile");
            Directory.CreateDirectory(profile);

            var args = new List<string>
            {
                $"--remote-debugging-port={Port}",
                "--remote-allow-origins=*",   // Playwright 的 CDP 握手带 Origin
                "--no-first-run",
                "--no-default-browser-check",
                "--disable-gpu",
                "--disable-dev-shm-usage",    // /dev/shm 小的容器里必加，否则随机崩
                "--disable-blink-features=AutomationControlled",
                $"--user-data-dir={profile}",
            };

            // ★ 2026-12-10：内网 SUT 多为自签名证书，不忽略就 ERR_CERT_COMMON_NAME_INVALID。
            //   与 WebView2 / 执行链保持一致（它们早就加了），默认开；ignoreCertErrors=off 关闭。
            if (ResolveIgnoreCertErrors(ReadSetting("ignoreCertErrors")))
                args.Add("--ignore-certificate-errors");

            // headless shell 本身只有无头形态，再传 --headless 会被拒；
            // ★ 2026-12-10：headless=off 时**不加** --headless，弹出真实窗口（用户想看着浏览器动）。
            //   只影响 Chromium 分支；WebView2 / moli 各有自己的启动方式，不读这个键。
            if (ResolveHeadless(ReadSetting("headless"), binary.HeadlessShell)) args.Add("--headless=new");

            // 容器/CI 常以 root 跑：不加 --no-sandbox 直接起不来（"Running as root without --no-sandbox"）
            if (!OperatingSystem.IsWindows() && Environment.IsPrivilegedProcess) args.Add("--no-sandbox");

            args.Add("about:blank");

            var psi = new ProcessStartInfo(binary.Path, string.Join(' ', args))
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                WorkingDirectory = Path.GetDirectoryName(binary.Path) ?? AppContext.BaseDirectory,
            };

            _ownedChromium = Process.Start(psi);
            if (_ownedChromium is null) return (false, "Chromium 进程启动失败（Process.Start 返回 null）。");

            // 不读走输出管道会写满阻塞（进程就"假死"了）
            _ownedChromium.OutputDataReceived += (_, _) => { };
            _ownedChromium.ErrorDataReceived += (_, _) => { };
            _ownedChromium.BeginOutputReadLine();
            _ownedChromium.BeginErrorReadLine();

            var deadline = DateTime.UtcNow.AddSeconds(20);
            while (DateTime.UtcNow < deadline)
            {
                ct.ThrowIfCancellationRequested();

                if (_ownedChromium.HasExited)
                    return (false, $"Chromium 启动后立即退出（exit={_ownedChromium.ExitCode}）：{binary.Path}");

                var p2 = await ProbeAsync(ct).ConfigureAwait(false);
                if (p2.Reachable)
                    return (true, $"已启动 Chromium（pid={_ownedChromium.Id}，CDP {Port}）：{binary.Path}");

                await Task.Delay(300, ct).ConfigureAwait(false);
            }

            return (false, $"Chromium 已启动（pid={_ownedChromium.Id}）但 {Port} 端口 20 秒内没就绪：{binary.Path}");
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            return (false, "启动 Chromium 失败：" + ex.Message);
        }
    }

    /// <summary>
    /// 找一份可用的 Chromium（只做 IO，不启动）。
    /// <para>顺序：显式配置 → 环境变量 → 已知的浏览器根目录（随产品分发 → Playwright 默认缓存）。</para>
    /// </summary>
    public static ChromiumBinary? ResolveChromiumPath(
        string? baseDir = null, string? envBrowsersPath = null)
    {
        var configured = ReadSetting("chromiumPath");
        var byConfig = ResolveConfiguredPath(configured, RelativeMoliBases(baseDir));
        if (byConfig is not null) return new ChromiumBinary(byConfig, false);

        // 配了却没找到 ⇒ 不再回落到自动查找：用户明确指了路径，静默换一个才是坑
        if (!string.IsNullOrWhiteSpace(configured)) return null;

        foreach (var key in new[] { "TESTSTUDIO_CHROMIUM", "PLAYWRIGHT_CHROMIUM_PATH" })
        {
            var value = Environment.GetEnvironmentVariable(key);
            if (!string.IsNullOrWhiteSpace(value) && File.Exists(value))
                return new ChromiumBinary(value, false);
        }

        foreach (var root in ChromiumSearchRoots(baseDir, envBrowsersPath))
        {
            var found = FindChromiumUnder(root);
            if (found is not null) return found;
        }

        return null;
    }

    /// <summary>
    /// 依次尝试的浏览器根目录（顺序即优先级）。
    /// <para>「随产品分发」那条是发布包的布局（<c>&lt;程序目录&gt;/.playwright/browsers</c>，
    /// 128 上就是它，里面是软链到共享目录的 <c>chromium-1254</c>）。</para>
    /// </summary>
    internal static IReadOnlyList<string> ChromiumSearchRoots(
        string? baseDir = null, string? envBrowsersPath = null)
    {
        var b = baseDir ?? AppDomain.CurrentDomain.BaseDirectory;
        var roots = new List<string>();

        void Add(string? path)
        {
            if (string.IsNullOrWhiteSpace(path)) return;
            try
            {
                if (Directory.Exists(path)
                    && !roots.Contains(path, StringComparer.OrdinalIgnoreCase))
                    roots.Add(path);
            }
            catch { /* 非法路径：跳过这个根 */ }
        }

        Add(envBrowsersPath ?? Environment.GetEnvironmentVariable("PLAYWRIGHT_BROWSERS_PATH"));
        Add(Path.Combine(b, ".playwright", "browsers"));
        Add(Path.Combine(b, "TestStudio", ".playwright", "browsers"));

        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (OperatingSystem.IsWindows())
            Add(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ms-playwright"));
        else if (OperatingSystem.IsMacOS())
            Add(Path.Combine(home, "Library", "Caches", "ms-playwright"));
        else
            Add(Path.Combine(home, ".cache", "ms-playwright"));

        return roots;
    }

    /// <summary>在一个浏览器根目录下挑最新的 chromium：优先完整版，其次 headless shell。</summary>
    internal static ChromiumBinary? FindChromiumUnder(string root)
    {
        try
        {
            if (!Directory.Exists(root)) return null;

            foreach (var (pattern, headlessShell) in new[]
                     {
                         ("chromium-*", false),
                         ("chromium_headless_shell-*", true),
                     })
            {
                var dirs = Directory.GetDirectories(root, pattern)
                    .OrderByDescending(RevisionOf);

                foreach (var dir in dirs)
                {
                    foreach (var rel in RelativeChromiumExecutables(headlessShell))
                    {
                        var candidate = Path.Combine(dir, rel.Replace('/', Path.DirectorySeparatorChar));
                        if (File.Exists(candidate)) return new ChromiumBinary(candidate, headlessShell);
                    }
                }
            }
        }
        catch { /* 权限/IO：当作没找到 */ }

        return null;

        // chromium-1254 → 1254（按名字排序会把 999 排到 1254 前面）
        static int RevisionOf(string dir)
        {
            var name = Path.GetFileName(dir);
            var dash = name.LastIndexOf('-');
            return dash >= 0 && int.TryParse(name[(dash + 1)..], out var n) ? n : 0;
        }
    }

    private static IEnumerable<string> RelativeChromiumExecutables(bool headlessShell)
    {
        if (headlessShell)
        {
            yield return "chrome-headless-shell-linux64/chrome-headless-shell";
            yield return "chrome-headless-shell-linux/chrome-headless-shell";
            yield return "chrome-headless-shell-win64/chrome-headless-shell.exe";
            yield return "chrome-headless-shell-mac64/chrome-headless-shell";
            yield break;
        }

        yield return "chrome-linux64/chrome";
        yield return "chrome-linux/chrome";
        // ★★★ 2026-12-10：新版 Playwright（chromium-12xx）在 Windows 上解到 chrome-win64/，
        //   旧实现只找 chrome-win/ ⇒ 本机明明装了 ms-playwright 的 chromium 也报"没找到"，
        //   engine=chromium 永远起不来。先找 64 位目录，再回退旧的 chrome-win。
        yield return "chrome-win64/chrome.exe";
        yield return "chrome-win/chrome.exe";
        yield return "chrome-mac/Chromium.app/Contents/MacOS/Chromium";
    }

    /// <summary>
    /// 收掉本类拉起的进程.
    ///
    /// <para><b>只收自己起的</b>:复用别人实例时不能杀 —— 那可能是用户手动开的,或另一个会话在用.</para>
    ///
    /// <para><b>产品被强杀时会残留</b>(没有 JobObject 收容).这不是致命问题:
    /// 下次 <see cref="EnsureReadyAsync"/> 会探测到并**直接复用**,不会起第二个实例撞端口.</para>
    /// </summary>
    public static void Shutdown()
    {
        var p = _owned;
        _owned = null;

        var c = _ownedChromium;
        _ownedChromium = null;

        Kill(p);
        Kill(c);

        // 只收自己起的；复用别人实例时不能杀 —— 那可能是用户手动开的，或另一个会话在用
        static void Kill(Process? process)
        {
            if (process is null) return;

            try
            {
                if (!process.HasExited) process.Kill(entireProcessTree: true);
            }
            catch { /* 已经退出 / 没权限：都不影响主流程 */ }
            finally
            {
                try { process.Dispose(); } catch { }
            }
        }
    }

    /// <summary>
    /// 首次运行写一份带注释的配置模板.
    ///
    /// <para><b>为什么值得</b>:能力藏在"用户不知道存在的文件"里等于没有 ——
    /// 模板让"可以换成 moli"这件事在磁盘上可见(打开文件就能看到两行说明).
    /// 写失败一律吞掉:配置文件是便利,不是执行前提.</para>
    /// </summary>
    private static void EnsureConfigTemplate()
    {
        try
        {
            var path = EffectiveConfigPath;
            if (File.Exists(path)) return;

            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path,
                "# 执行段浏览器引擎（改完下一次执行生效，不用重启产品）\n"
                + "#\n"
                + "# engine=auto      Windows 用内置浏览器、其它系统用自带 Chromium（默认，推荐）\n"
                + "# engine=webview2  用产品内置浏览器（需要先打开「功能测试」页把调试端口起起来）\n"
                + "# engine=chromium  用自带的 Playwright Chromium 起 CDP（无人值守 / Linux / 无界面）\n"
                + "# engine=moli      用外部无头引擎 moli（同样由产品自动拉起与收掉）\n"
                + "#\n"
                + "# moliPath=    moli.exe 的位置（留空 = 自动找：<程序目录>\\TestStudio\\Tools\\ 与\n"
                + "#              数据根（默认 %USERPROFILE%\\TestStudio）\\Tools\\，再找 PATH）\n"
                + "#              相对路径依次按 <程序目录> / <程序目录>\\TestStudio / 数据根 解析\n"
                + "#              随产品分发时 moli.exe 与 OpenCADStudio.exe 同放 TestStudio\\Tools\\，这里写 Tools/moli.exe\n"
                + "# chromiumPath=  chromium 可执行文件的位置（留空 = 自动找：<程序目录>\\.playwright\\browsers、\n"
                + "#              环境变量 TESTSTUDIO_CHROMIUM / PLAYWRIGHT_BROWSERS_PATH、Playwright 默认缓存）\n"
                + "# 注意：三种引擎都占 9222，切换前先确保端口上是同一类进程，否则会明确报冲突\n"
                + "#\n"
                + "# headless=on      Chromium 是否无头（默认 on）；写 off 弹出真实窗口，能看着浏览器动\n"
                + "#                  只影响 engine=chromium；WebView2（桌面自带）与 moli（外部无头）不读这个键\n"
                + "# ignoreCertErrors=on  Chromium 忽略 HTTPS 证书错误（默认 on）；内网自签名证书必须开，\n"
                + "#                  否则 ERR_CERT_COMMON_NAME_INVALID。公网场景可写 off 恢复校验\n"
                + "engine=auto\n"
                + "moliPath=\n"
                + "chromiumPath=\n"
                + "headless=on\n"
                + "ignoreCertErrors=on\n");
        }
        catch { /* 写不进配置目录不该挡住执行 */ }
    }

    /// <summary>
    /// 探一次 /json/version:是否可达、是不是 moli、**moli 的版本**。
    ///
    /// <para>★ 2026-12-02：复用已在运行的实例时拿不到 exe（没法跑 <c>--version</c>），
    /// 但 <c>/json/version</c> 里就带着 <c>Moli-Version</c> —— 版本契约不能只在"我们自己拉起"
    /// 那条路上生效，否则用户手动开的 moli 永远是"版本未知"。</para>
    /// </summary>
    private static async Task<(bool Reachable, bool IsMoli, string? Version)> ProbeAsync(CancellationToken ct)
    {
        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(3) };
            var body = await http.GetStringAsync($"http://127.0.0.1:{Port}/json/version", ct).ConfigureAwait(false);

            // moli 会在 /json/version 里报 Moli-Version(obscura 没有这个字段,靠它区分)
            bool isMoli = body.Contains("Moli-Version", StringComparison.OrdinalIgnoreCase);
            if (!isMoli) return (true, false, null);

            var match = System.Text.RegularExpressions.Regex.Match(
                body, "\"Moli-Version\"\\s*:\\s*\"([^\"]+)\"",
                System.Text.RegularExpressions.RegexOptions.IgnoreCase);

            return (true, true, match.Success ? match.Groups[1].Value : null);
        }
        catch
        {
            return (false, false, null);
        }
    }

    /// <summary>读一行 <c>key=value</c>(缺文件/缺键都返回空串).</summary>
    internal static string ReadSetting(string key)
    {
        try
        {
            var path = EffectiveConfigPath;
            if (!File.Exists(path)) return "";

            foreach (var raw in File.ReadAllLines(path))
            {
                var line = raw.Trim();
                if (line.Length == 0 || line.StartsWith("#", StringComparison.Ordinal)) continue;

                var i = line.IndexOf('=');
                if (i <= 0) continue;

                if (string.Equals(line[..i].Trim(), key, StringComparison.OrdinalIgnoreCase))
                    return line[(i + 1)..].Trim();
            }
        }
        catch { /* 配置读不出来不该挡住执行 */ }

        return "";
    }

    private static string? FindOnPath(string fileName)
    {
        var path = Environment.GetEnvironmentVariable("PATH");
        if (string.IsNullOrWhiteSpace(path)) return null;

        foreach (var dir in path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            try
            {
                var candidate = Path.Combine(dir.Trim(), fileName);
                if (File.Exists(candidate)) return candidate;
            }
            catch { }
        }

        return null;
    }
}
