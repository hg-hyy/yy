using System.Diagnostics;
using System.Text;
using Newtonsoft.Json;

namespace Core.Services;

/// <summary>
/// Agent 控制台的轻量 Hooks（B 组，2026-11-29）。
///
/// <para>借鉴 Claude Code 的 8 事件 Hook 与 Codex 的生命周期挂点，但在本产品里做**最小可用**版本：
/// 配置驱动的 shell 命令，在 Agent 生命周期的 5 个挂点触发（UserPromptSubmit / PreToolUse /
/// PostToolUse / Stop / SessionStart）。不做模型判定、不做权限分类——那是另一层的事。</para>
///
/// <para><b>为什么放 Core 而不是 Agent</b>：挂点调用方是 AgentConsoleViewModel（LogModule），
/// 它引用 Core 但不引用 Agent；放 Core 才能让控制台直接用，且不引入循环依赖。</para>
///
/// <para><b>fail-safe 是硬要求</b>：Hook 是可选增强，写错命令 / 超时 / 崩溃都**绝不能**阻断对话。
/// 每个 hook 独立 try 包住，超时 Kill 整棵进程树，失败只把原因当结果返回，不抛给调用方。</para>
/// </summary>
public sealed class AgentHookEngine
{
    /// <summary>
    /// 支持的事件名（大小写不敏感）。
    ///
    /// <para>★ 2026-12-07（G6）：补齐 <c>SubagentStop</c> / <c>PreCompact</c> / <c>Notification</c>。
    /// 前 5 个与 Claude Code 同名同义（用户从那边迁过来不用重学），后 3 个是本产品自己的挂点：
    /// 子 Agent 跑完、上下文压缩前、需要提示用户时。</para>
    /// </summary>
    public static readonly string[] SupportedEvents =
    [
        "UserPromptSubmit", "PreToolUse", "PostToolUse", "Stop", "SessionStart",
        "SubagentStop", "PreCompact", "Notification",
    ];

    /// <summary>hook 配置文件位置（独立文件，不污染 Config.json）。</summary>
    public static string HooksPath => PathOverride ?? Path.Combine(DataRoot.Resolve(), "agent-hooks.json");

    /// <summary>测试用：把配置指向临时文件，避免污染用户数据根。生产调用方不传。</summary>
    internal static string? PathOverride { get; set; }

    private static readonly JsonSerializerSettings JsonSettings = new()
    {
        Formatting = Formatting.Indented,
        NullValueHandling = NullValueHandling.Ignore,
    };

    /// <summary>
    /// 加载全部 hook（坏文件当空表，不让 UI 起不来）。
    ///
    /// <para>★ 2026-12-07（G6）：加 mtime 缓存。<b>这不是优化，是接进主链的前提</b>——
    /// PreToolUse 每次工具调用都要问一遍，一轮几十次调用 = 几十次读文件 + 反序列化。
    /// 缓存命中时只剩一次 <c>GetLastWriteTimeUtc</c>，改文件仍即时生效（与各 <c>logs/*.txt</c> 同口径）。</para>
    /// </summary>
    public List<AgentHook> Load()
    {
        try
        {
            var path = HooksPath;
            var info = new FileInfo(path);
            if (!info.Exists)
            {
                lock (CacheGate) { _cache = (DateTime.MinValue, []); }
                return new List<AgentHook>();
            }

            lock (CacheGate)
            {
                if (info.LastWriteTimeUtc == _cache.Stamp && _cache.Stamp != DateTime.MinValue)
                    return _cache.Hooks;

                var json = File.ReadAllText(path, Encoding.UTF8);
                var list = JsonConvert.DeserializeObject<List<AgentHook>>(json) ?? new List<AgentHook>();
                var valid = list.Where(h => h != null && !string.IsNullOrWhiteSpace(h.Command)).ToList();
                _cache = (info.LastWriteTimeUtc, valid);
                return valid;
            }
        }
        catch { return new List<AgentHook>(); }
    }

    private static readonly object CacheGate = new();
    private static (DateTime Stamp, List<AgentHook> Hooks) _cache = (DateTime.MinValue, []);

    /// <summary>测试用：清掉 mtime 缓存（换文件后必须调，否则读到上一份）。</summary>
    internal static void ResetCacheForTests()
    {
        lock (CacheGate) { _cache = (DateTime.MinValue, []); }
    }

    /// <summary>原子写（tmp + Move 覆盖）——写一半崩溃会留下半截 JSON，下次全丢。</summary>
    public void Save(IReadOnlyList<AgentHook> hooks)
    {
        try
        {
            var dir = Path.GetDirectoryName(HooksPath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            var tmp = HooksPath + ".tmp";
            File.WriteAllText(tmp, JsonConvert.SerializeObject(hooks, JsonSettings), new UTF8Encoding(false));
            File.Move(tmp, HooksPath, overwrite: true);
        }
        catch { /* 配置写失败不能影响使用 */ }
    }

    /// <summary>
    /// 触发某事件的全部启用 hook。返回每条 hook 的输出（供 UI 显示）。
    /// <paramref name="context"/> 会作为环境变量 HOOK_CONTEXT 传给命令；
    /// toolName（PreToolUse/PostToolUse）用于 MatchTool 过滤。
    /// </summary>
    public async Task<List<AgentHookResult>> RunAsync(
        string eventName, string context, string? toolName = null, CancellationToken ct = default)
    {
        var results = new List<AgentHookResult>();
        List<AgentHook> hooks;
        try { hooks = Load(); } catch { return results; }

        foreach (var h in hooks)
        {
            if (ct.IsCancellationRequested) break;
            if (!h.Enabled) continue;
            if (!string.Equals(h.Event, eventName, StringComparison.OrdinalIgnoreCase)) continue;
            // MatchTool：为空＝所有工具；否则按名精确/通配（大小写不敏感）
            if (!string.IsNullOrWhiteSpace(h.MatchTool) && !string.IsNullOrWhiteSpace(toolName)
                && !MatchToolName(h.MatchTool!, toolName!)) continue;

            var result = await RunOneAsync(h, context, ct, toolName);
            results.Add(result);
        }
        return results;
    }

    /// <summary>
    /// 自测（2026-12-11）：对**每条配了 SelftestContext 的启用 hook**，喂样例文本跑一遍，
    /// 比对期望与实际的拦截结果。
    ///
    /// <para><b>它防什么</b>：规则写完、启用、看起来生效，实际因为一个引号/转义 bug 从来没拦住过。
    /// G6 的 <c>-Command 'exit 2'</c> 就是这个坑 —— 所有 deny 规则静默失效，不跑自测谁也发现不了。
    /// 和 rstack 的 guard selftest 同一个思路：每条规则自带"已知该拦的输入"，定期回放。</para>
    ///
    /// <para><b>为什么不真执行样例</b>：rstack 的样例是命令文本（<c>false &amp;&amp; ...</c> 短路保底）。
    /// 我们这里样例只是喂给 HOOK_CONTEXT 的**文本**，hook 脚本据此判断拦不拦；只要脚本不 eval
    /// 这个变量就不会有副作用。额外注入 <c>HOOK_SELFTEST=1</c>，让写日志的 hook 能标记
    /// "这是自测命中，不算真实命中"。</para>
    ///
    /// <para><b>期望失败也要报</b>：<c>pass</c> 期望的规则却拦了（误拦）和 block 期望却没拦
    /// （漏拦）同样值得发现 —— 自测是双向校验。</para>
    /// </summary>
    public async Task<List<HookSelftestResult>> SelftestAsync(CancellationToken ct = default)
    {
        var results = new List<HookSelftestResult>();
        List<AgentHook> hooks;
        try { hooks = Load(); } catch { return results; }

        foreach (var h in hooks)
        {
            if (ct.IsCancellationRequested) break;
            if (!h.Enabled) continue;
            if (string.IsNullOrWhiteSpace(h.SelftestContext)) continue;   // 没样例就跳过，不替它猜

            results.Add(await RunSelftestOneAsync(h, ct));
        }
        return results;
    }

    private static async Task<HookSelftestResult> RunSelftestOneAsync(AgentHook hook, CancellationToken ct)
    {
        var expectBlock = !string.Equals(hook.SelftestExpect, "pass", StringComparison.OrdinalIgnoreCase);
        var result = new HookSelftestResult
        {
            HookName = hook.Name,
            Event = hook.Event,
            ExpectedBlock = expectBlock,
        };

        // 走与真实触发完全相同的执行路径（含 exit 2 判定），只额外注入 HOOK_SELFTEST=1。
        // 路径一致才有意义：若自测另写一套判定，就把 G6 那类 bug 挡在自测之外了。
        var raw = await RunOneAsync(hook, hook.SelftestContext!, ct, selftest: true);
        result.ActualBlock = raw.Blocked;
        result.Ok = raw.Ok;
        result.Output = raw.Output;

        if (!raw.Ok && !raw.Blocked)
        {
            // hook 自己崩了/超时 —— 规则没跑起来，无论期望什么都不算通过
            result.Passed = false;
            result.Failure = "hook 执行异常（超时或崩溃），规则没能生效";
        }
        else if (expectBlock != raw.Blocked)
        {
            result.Passed = false;
            result.Failure = expectBlock
                ? $"期望拦住却放行了（exit 应为 2，实际未拦）—— 规则可能没生效"
                : "期望放行却拦住了（误拦）";
        }
        else
        {
            result.Passed = true;
        }
        return result;
    }

    private static bool MatchToolName(string pattern, string toolName)
    {
        if (pattern.Contains('*'))
        {
            var regex = "^" + System.Text.RegularExpressions.Regex.Escape(pattern)
                .Replace("\\*", ".*") + "$";
            return System.Text.RegularExpressions.Regex.IsMatch(
                toolName, regex, System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        }
        return string.Equals(pattern, toolName, StringComparison.OrdinalIgnoreCase);
    }

    private static async Task<AgentHookResult> RunOneAsync(
        AgentHook hook, string context, CancellationToken ct, string? toolName = null, bool selftest = false)
    {
        var result = new AgentHookResult { HookName = hook.Name, Event = hook.Event };
        Process? proc = null;
        try
        {
            var psi = BuildStartInfo(hook, context, toolName, selftest);

            var timeout = hook.TimeoutSeconds > 0 ? hook.TimeoutSeconds : 15;
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(timeout));

            proc = Process.Start(psi);
            if (proc == null)
            {
                result.Ok = false;
                result.Output = "无法启动 hook 进程";
                return result;
            }

            // 两个流同时开始读，否则长输出写满管道会死锁
            var stdoutTask = proc.StandardOutput.ReadToEndAsync();
            var stderrTask = proc.StandardError.ReadToEndAsync();
            try
            {
                await proc.WaitForExitAsync(timeoutCts.Token);
            }
            catch (OperationCanceledException)
            {
                try { proc.Kill(entireProcessTree: true); } catch { }
                result.Ok = false;
                result.Output = $"hook 超时（>{timeout}s），已终止";
                return result;
            }

            var stdout = await stdoutTask;
            var stderr = await stderrTask;

            // ★ 2026-12-07（G6）：exit 2 = 显式拒绝（Claude Code 约定）。
            //   ★ 判据只看退出码，不看输出内容——"输出里恰好有 deny 这个词"不能当拒绝，
            //     那会让一个正常打印日志的 hook 把工具调用掐死。
            if (proc.ExitCode == 2)
            {
                result.Ok = false;
                result.Blocked = true;
                var reason = stderr.Trim();
                if (reason.Length == 0) reason = stdout.Trim();
                result.DenyReason = reason.Length == 0 ? $"hook「{hook.Name}」拒绝执行（未给出理由）" : reason;
                result.Output = result.DenyReason!;
                return result;
            }

            result.Ok = proc.ExitCode == 0;
            var text = (stdout + stderr).Trim();
            result.Output = text.Length > 4000 ? text[..4000] + "…" : text;
        }
        catch (Exception ex)
        {
            result.Ok = false;
            result.Output = $"hook 执行失败：{ex.Message}";
        }
        finally
        {
            try { proc?.Dispose(); } catch { }
        }
        return result;
    }

    /// <summary>
    /// 按平台构造 hook 进程。
    ///
    /// <para>★★★ 2026-12-07（G6）：<b>此前硬编码 PowerShell</b>，而 AgentHost / TUI 是
    /// <c>net10.0</c> 的跨平台目标（Linux 是主要部署形态）。接进主链之前必须修 ——
    /// 否则 Linux 上每个 PreToolUse 都抛"找不到可执行文件"，而 fail-safe 会把异常吞成
    /// "hook 执行失败"，用户只看到一堆无意义的告警，还查不出原因。</para>
    ///
    /// <para>Windows 用 PowerShell（与已有配置兼容），其余平台用 <c>/bin/sh -c</c>。
    /// 两边的 <c>Command</c> 语法本来就该按平台写，不试图做语法翻译。</para>
    /// </summary>
    private static ProcessStartInfo BuildStartInfo(
        AgentHook hook, string context, string? toolName = null, bool selftest = false)
    {
        var psi = new ProcessStartInfo
        {
            WorkingDirectory = DataRoot.Resolve(),
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            // ★ 两端一致：中文 Windows 默认按 GBK 解码，UTF-8 字节会变乱码
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };

        if (OperatingSystem.IsWindows())
        {
            psi.FileName = "powershell.exe";

            // ★★★ 2026-12-07（G6）：用 -EncodedCommand（Base64 / UTF-16LE），**不要**用 -Command '...'。
            //
            //   旧实现是 `-Command 'exit 2'`。PowerShell 把 -Command 的参数当**脚本**解析，
            //   而单引号在脚本语法里是"字符串字面量" ⇒ 实际执行的是"求值 'exit 2'"，
            //   只把这六个字符打印出来，退出码 0。于是 hook 的 deny 永远拿不到 exit 2，
            //   而用户写 `exit 2` 自以为拦住了（实测：包装前后 executed 都是 true）。
            //
            //   -EncodedCommand 把脚本以 Base64(UTF-16LE) 传入，不经过命令行引号解析，
            //   多行脚本、中文、单双引号全部安全。PS 2.0+ 都支持。
            psi.Arguments = "-NoProfile -NonInteractive -EncodedCommand "
                            + Convert.ToBase64String(Encoding.Unicode.GetBytes(hook.Command ?? ""));
        }
        else
        {
            psi.FileName = "/bin/sh";
            psi.Arguments = "-c " + QuotePosix(hook.Command);
        }

        psi.Environment["HOOK_EVENT"] = hook.Event ?? "";
        psi.Environment["HOOK_CONTEXT"] = context ?? "";
        // ★ 2026-12-11：把工具名也传下去。此前只有配置里的 MatchTool 能用工具名过滤，
        //   脚本自身看不到"这次是哪个工具"——于是像 grill_gate 这种"按工具类别决定管不管"
        //   的规则只能靠宿主配置，一旦 MatchTool 写错就静默失效（G6 的同类坑）。
        //   空值也要显式写入：脚本读到空串即"未知工具"，不会误判成某个具体工具。
        psi.Environment["HOOK_TOOL"] = toolName ?? "";
        // ★ 2026-12-11：让写日志的 hook 能识别"自测命中"，不计入真实命中统计。
        //   只在自测时设 —— 正常触发时这个变量根本不存在（容易被脚本误判）。
        if (selftest) psi.Environment["HOOK_SELFTEST"] = "1";
        return psi;
    }

    /// <summary>POSIX shell 单引号字面量（内部单引号写成 <c>'\''</c>）。</summary>
    private static string QuotePosix(string command)
        => "'" + (command ?? "").Replace("'", "'\\''") + "'";
}

public sealed class AgentHook
{
    public string Name { get; set; } = "";
    public string Event { get; set; } = "";
    public string Command { get; set; } = "";
    public bool Enabled { get; set; } = true;
    public int TimeoutSeconds { get; set; } = 15;

    /// <summary>PreToolUse / PostToolUse 的工具名过滤（支持 * 通配）；空＝不过滤。</summary>
    public string? MatchTool { get; set; }

    /// <summary>
    /// 自测样例上下文（2026-12-11）：跑 <c>/hooks selftest</c> 时喂给 HOOK_CONTEXT 的文本。
    /// <para>为空＝这条规则不参与自测（不能凭空替它猜样例）。写样例的原则：只放触发判断所需的
    /// 最小文本，且 <b>hook 脚本不要 Invoke-Expression / eval 这个变量</b> —— 它是待判断的文本，
    /// 不是待执行的命令。</para>
    /// </summary>
    public string? SelftestContext { get; set; }

    /// <summary>
    /// 自测期望：<c>block</c>（默认）＝该样例应被 exit 2 拦住；<c>pass</c>＝应放行。
    /// <para>默认 block 是因为自测主要用来抓「规则写了却没生效」——那正是
    /// G6 的 PowerShell 引号 bug 造成的静默失效。</para>
    /// </summary>
    public string? SelftestExpect { get; set; }
}

/// <summary>一条 hook 自测的结果（2026-12-11）。</summary>
public sealed class HookSelftestResult
{
    public string HookName { get; set; } = "";
    public string Event { get; set; } = "";

    /// <summary>期望是否被拦（true=block）。</summary>
    public bool ExpectedBlock { get; set; }

    /// <summary>实际是否被拦（exit 2）。</summary>
    public bool ActualBlock { get; set; }

    /// <summary>命令是否正常跑完（非超时、非崩溃）。</summary>
    public bool Ok { get; set; }

    /// <summary>期望与实际是否相符，且命令本身执行正常。</summary>
    public bool Passed { get; set; }

    /// <summary>失败原因（人读）；通过时为 null。</summary>
    public string? Failure { get; set; }

    public string Output { get; set; } = "";
}

public sealed class AgentHookResult
{
    public string HookName { get; set; } = "";
    public string Event { get; set; } = "";
    public bool Ok { get; set; }
    public string Output { get; set; } = "";

    /// <summary>
    /// hook 要求**阻断**这次操作（进程退出码 2）。
    ///
    /// <para>★ 2026-12-07（G6）：沿用 Claude Code 的约定，用户从那边迁过来不用重学——</para>
    /// <list type="bullet">
    ///   <item><c>0</c> 成功：stdout 作为提示显示给**用户**；</item>
    ///   <item><c>2</c> 阻断：<see cref="DenyReason"/> 作为拒绝理由回给**模型**（它看得见，能改方案）；</item>
    ///   <item>其它 非阻断失败：只在日志/会话里提示**用户**，不影响这次调用。</item>
    /// </list>
    /// <para>为什么"非 0 一律阻断"不行：hook 脚本自己写崩了（比如少了个模块）就把所有工具调用掐死，
    /// 那是把"可选增强"变成"单点故障"。只有**显式** exit 2 才算拒绝。</para>
    /// </summary>
    public bool Blocked { get; set; }

    /// <summary>阻断理由（来自 stderr；为空时退回 stdout）。回给模型的就是这一段。</summary>
    public string? DenyReason { get; set; }
}
