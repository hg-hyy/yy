namespace Agent.Sandbox;

/// <summary>沙箱的文件效果档位(与 dsh 的 sandbox 三档同口径,便于日后对齐语义).</summary>
public enum SandboxMode
{
    /// <summary>只读:不允许写工作区(进程仍需可执行).</summary>
    ReadOnly,

    /// <summary>只能写工作区根目录及其子目录——默认档.</summary>
    WorkspaceWrite,

    /// <summary>不限制.仅用于用户明确授权,或工具本来就需要全盘访问的场景.</summary>
    DangerFullAccess,
}

/// <summary>
/// ★★★ 2026-11-15(借鉴 deepseek-harness 的 <c>dsh-sandbox</c> / <c>dsh-sandbox-policy</c>):
/// 一次调用的沙箱策略.**刻意分成"策略"与"执行器"两层**——dsh 的教训是:
/// 策略要能被每个工具共享(bash / pwsh / 文件 / 终端用同一档位),
/// 执行器则按平台各有实现(bwrap / Landlock / seatbelt / Windows ACL).
///
/// <para><b>当前档位的能力边界必须写清楚</b>:本类只描述意图与判据;
/// 真正能强制执行到什么程度,取决于挂在它后面的执行器.当前随包提供的
/// <see cref="JobObjectSandbox"/> 只做<b>进程树收容 + 资源上限</b>,
/// <b>不做文件系统隔离</b>——文件档位目前只用于"调用前预检"(见
/// <see cref="AllowsWrite"/> 的消费方).不要把它当成 ACL 沙箱.</para>
///
/// <para>配置:<c>logs/sandbox.txt</c>,键值对,缺省用默认值:
/// <c>mode=workspace-write</c> / <c>enforce=on</c> / <c>failclosed=on</c>
/// / <c>roots=D:\a;D:\b</c> / <c>memory=2048</c>(MB)/ <c>processes=64</c>.</para>
/// </summary>
public sealed record SandboxPolicy
{
    /// <summary>文件效果档位.</summary>
    public SandboxMode Mode { get; init; } = SandboxMode.WorkspaceWrite;

    /// <summary>是否真的挂执行器.关掉 = 纯观测(策略只用于日志与预检).</summary>
    public bool Enforce { get; init; } = true;

    /// <summary>
    /// 执行器不可用时是否**拒绝执行**.
    /// <para>dsh 的口径是"宁可不跑,也不要在无约束状态下跑"(<c>SANDBOX_UNAVAILABLE</c>).
    /// 这里默认同样为 true:沙箱失效必须是显式失败,而不是静默降级.</para>
    /// </summary>
    public bool FailClosed { get; init; } = true;

    /// <summary>可写根目录(绝对路径,已规范化).空 = 只允许当前工作目录与 Agent 临时目录.</summary>
    public IReadOnlyList<string> WorkspaceRoots { get; init; } = Array.Empty<string>();

    /// <summary>整个作业对象的内存上限(字节).0 = 不设.</summary>
    public long MaxJobMemoryBytes { get; init; } = 2L * 1024 * 1024 * 1024;

    /// <summary>作业对象内同时存活的进程数上限.0 = 不设.</summary>
    public int MaxActiveProcesses { get; init; } = 64;

    private static SandboxPolicy? _current;
    private static readonly object Gate = new();

    /// <summary>当前生效策略(首次访问读文件并缓存;改文件需重启或 <see cref="Reload"/>).</summary>
    public static SandboxPolicy Current
    {
        get { lock (Gate) return _current ??= LoadFromFile() ?? Default; }
    }

    public static readonly SandboxPolicy Default = new();

    public static void Reload()
    {
        lock (Gate) _current = LoadFromFile() ?? Default;
    }

    /// <summary>
    /// 该路径是否允许写入.**纯判据,不做 IO**.
    /// <para>用途:写文件类工具在执行前自检(T1 唯一能真正执行的约束),
    /// 以及日后接 ACL 执行器时的同一份真源——策略只写一次,两边共用.</para>
    /// </summary>
    public bool AllowsWrite(string? path)
    {
        if (Mode == SandboxMode.DangerFullAccess) return true;
        if (Mode == SandboxMode.ReadOnly) return false;
        if (string.IsNullOrWhiteSpace(path)) return false;

        var roots = EffectiveRoots();
        string full;
        try { full = Path.GetFullPath(path); }
        catch { return false; }

        foreach (var root in roots)
            if (IsUnder(full, root)) return true;
        return false;
    }

    /// <summary>只读档下连读也全禁(极端场景),其余档位读不受限.</summary>
    public bool AllowsRead(string? path) => Mode != SandboxMode.ReadOnly || !string.IsNullOrWhiteSpace(path);

    /// <summary>可写根目录 + 两个兜底(当前目录,Agent 临时目录),已去重规范化.</summary>
    public IReadOnlyList<string> EffectiveRoots()
    {
        var list = new List<string>();
        void Add(string? p)
        {
            if (string.IsNullOrWhiteSpace(p)) return;
            try
            {
                var full = Path.GetFullPath(p).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                if (full.Length == 0) return;
                if (!list.Contains(full, StringComparer.OrdinalIgnoreCase)) list.Add(full);
            }
            catch { /* 非法路径忽略:策略加载不能因为一行坏配置就崩 */ }
        }

        foreach (var root in WorkspaceRoots) Add(root);
        Add(Directory.GetCurrentDirectory());

        // ★★★ 2026-12-07（G2）：**数据根必须可写**。
        //   本产品的"工作区"在 `<数据根>/Workspaces/<工作区>/<产品>/<版本>/…`，
        //   而数据根默认在 `%USERPROFILE%\TestStudio` —— 既不是进程当前目录，
        //   也不是临时目录。漏了它，`AllowsWrite` 一旦接上就会把**所有正常写盘**判成越界
        //   （而且症状是"AI 突然写不了文件"，很难联想到这里）。
        Add(Core.Services.DataRoot.Resolve());

        Add(AgentSandboxTemp.RootPath);
        return list;
    }

    /// <summary>给日志/提示词一行摘要.模型需要知道当前档位,否则会反复尝试被拒的操作.</summary>
    public string Describe()
        => $"mode={ModeToken(Mode)} enforce={(Enforce ? "on" : "off")} "
           + $"failclosed={(FailClosed ? "on" : "off")} roots={EffectiveRoots().Count} "
           + $"mem={(MaxJobMemoryBytes > 0 ? $"{MaxJobMemoryBytes / 1024 / 1024}MB" : "unlimited")} "
           + $"procs={(MaxActiveProcesses > 0 ? MaxActiveProcesses.ToString() : "unlimited")}";

    /// <summary>档位的配置写法(与 <c>logs/sandbox.txt</c> 的 mode 值同词,便于用户对照).</summary>
    public static string ModeToken(SandboxMode mode) => mode switch
    {
        SandboxMode.ReadOnly => "read-only",
        SandboxMode.DangerFullAccess => "danger-full-access",
        _ => "workspace-write",
    };

    private static bool IsUnder(string fullPath, string root)
    {
        if (string.Equals(fullPath, root, StringComparison.OrdinalIgnoreCase)) return true;
        var prefix = root.EndsWith(Path.DirectorySeparatorChar) ? root : root + Path.DirectorySeparatorChar;
        return fullPath.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
    }

    private static SandboxPolicy? LoadFromFile()
    {
        try
        {
            var path = Path.Combine(Core.Helpers.AppLogFiles.LogsDirectory, "sandbox.txt");
            if (!File.Exists(path)) return null;

            var policy = new SandboxPolicy();
            var roots = new List<string>();

            foreach (var raw in File.ReadAllLines(path))
            {
                var line = raw.Trim();
                if (line.Length == 0 || line.StartsWith('#')) continue;
                var idx = line.IndexOf('=');
                if (idx <= 0) continue;

                var key = line[..idx].Trim().ToLowerInvariant();
                var value = line[(idx + 1)..].Trim();

                switch (key)
                {
                    case "mode":
                        policy = policy with
                        {
                            Mode = value.ToLowerInvariant() switch
                            {
                                "read-only" or "readonly" => SandboxMode.ReadOnly,
                                "danger-full-access" or "danger" or "full" => SandboxMode.DangerFullAccess,
                                _ => SandboxMode.WorkspaceWrite,
                            },
                        };
                        break;

                    case "enforce": policy = policy with { Enforce = IsOn(value) }; break;
                    case "failclosed": policy = policy with { FailClosed = IsOn(value) }; break;

                    case "roots":
                        foreach (var r in value.Split(';', StringSplitOptions.RemoveEmptyEntries))
                            if (!string.IsNullOrWhiteSpace(r)) roots.Add(r.Trim());
                        break;

                    case "memory":
                        if (long.TryParse(value, out var mb) && mb >= 0)
                            policy = policy with { MaxJobMemoryBytes = mb * 1024 * 1024 };
                        break;

                    case "processes":
                        if (int.TryParse(value, out var procs) && procs >= 0)
                            policy = policy with { MaxActiveProcesses = procs };
                        break;
                }
            }

            return policy with { WorkspaceRoots = roots };
        }
        catch
        {
            return null;   // 配置读坏了退回默认:workspace-write + 强制 + 失败即拒
        }
    }

    private static bool IsOn(string value)
        => !(value.Equals("off", StringComparison.OrdinalIgnoreCase)
             || value.Equals("false", StringComparison.OrdinalIgnoreCase)
             || value == "0");
}

/// <summary>Agent 自己的临时目录根(<see cref="SandboxPolicy"/> 的兜底可写根之一).</summary>
public static class AgentSandboxTemp
{
    public static string RootPath { get; } = Path.Combine(Path.GetTempPath(), "TestStudioSandbox");

    /// <summary>超过这么久的作用域视为陈旧（2026-11-29 提取具名常量，原为内联 24）。</summary>
    public const int StaleScopeHours = 24;
    /// <summary>
    /// 作用域目录数量上限（2026-11-29）：光靠时间不够——高频运行时 24h 内也能攒几十个
    /// 大目录；按数量上限删最旧的，保留最近这些个，避免长时间运行吃满系统盘。
    /// </summary>
    public const int MaxScopeDirs = 20;

    /// <summary>建一个本次调用专属的子目录(<c>RunPythonSandbox</c> 等使用).</summary>
    public static string CreateScope()
    {
        SweepOldScopes();

        var dir = Path.Combine(RootPath, Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(dir);
        return dir;
    }

    /// <summary>
    /// 顺手清掉陈旧作用域：① 超过 <see cref="StaleScopeHours"/> 小时的；
    /// ② 数量超过 <see cref="MaxScopeDirs"/> 时删最旧的（保留最近 MaxScopeDirs 个）。
    ///
    /// <para>★★ 2026-11-17:<c>CreateScope</c> 只负责建,从来没人删 —— 每跑一次
    /// <c>RunPythonSandbox</c> 就在 <c>%TEMP%\TestStudioSandbox</c> 下留一个目录,
    /// 里面是脚本产物(有的几十 MB).跑上几周能把系统盘吃掉一块,而且用户完全看不到它.</para>
    ///
    /// <para><b>为什么不删当前这次的目录</b>:工具返回值里明确给了"沙箱目录"路径,
    /// 模型随后会去读产物.删了等于给一个指向空目录的路径——那比多占几 MB 更糟.
    /// 这里时间阈 + 数量上限都只删**最旧的**,正在用 / 刚建的目录不会被动.</para>
    /// </summary>
    private static void SweepOldScopes()
    {
        try
        {
            if (!Directory.Exists(RootPath)) return;

            var dirs = Directory.GetDirectories(RootPath)
                .Select(p => new DirectoryInfo(p))
                .Where(d => d.Exists)
                .ToList();
            foreach (var dir in SelectScopesToDelete(dirs, DateTime.UtcNow))
            {
                try { dir.Delete(recursive: true); }
                catch { /* 正被占用 / 没权限:跳过,下一轮再试 */ }
            }
        }
        catch { /* 清理是旁路,绝不能挡住建作用域 */ }
    }

    /// <summary>
    /// 选出要删的目录：超过 StaleScopeHours 的 + 数量超上限时按创建时间最旧的那些。
    /// internal 供单测直验（不碰真实 %TEMP%）。
    /// </summary>
    internal static IReadOnlyList<DirectoryInfo> SelectScopesToDelete(
        IReadOnlyList<DirectoryInfo> dirs, DateTime now)
    {
        var ordered = dirs.OrderBy(d => SafeCreationUtc(d, now)).ToList();
        var cutoff = now.AddHours(-StaleScopeHours);
        var stale = ordered.Where(d => SafeCreationUtc(d, now) <= cutoff).ToHashSet();
        var keepNewest = ordered.TakeLast(MaxScopeDirs).ToHashSet();
        // 删除集合 = 陈旧的 ∪ (不在最近 MaxScopeDirs 内的) —— 都是最旧的，绝不碰新建的
        return ordered.Where(d => stale.Contains(d) || !keepNewest.Contains(d)).ToList();
    }

    private static DateTime SafeCreationUtc(DirectoryInfo dir, DateTime fallback)
    {
        try { return dir.CreationTimeUtc; } catch { return fallback; }
    }
}

/// <summary>
/// 沙箱无法强制执行时抛出(对应 dsh 的 <c>SANDBOX_UNAVAILABLE</c>).
/// <para>调用方必须把它翻译成"拒绝执行"的工具结果,而不是吞掉后照常跑——
/// 静默降级会让"以为有隔离"变成最危险的状态.</para>
/// </summary>
public sealed class SandboxUnavailableException : Exception
{
    public SandboxUnavailableException(string message) : base(message) { }
}
