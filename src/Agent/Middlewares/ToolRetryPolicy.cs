namespace Agent.Middlewares;

/// <summary>
/// 工具级重试参数(<c>logs/tool-retry.txt</c> 可覆盖,改文件即生效,不用重启).
/// </summary>
/// <param name="Enabled">总开关.关掉 = 失败一次就停手(死信照记).</param>
/// <param name="DelaysMs">每次失败后的等待.表长即"最多再试几次".</param>
/// <param name="MutatingRetry">有副作用的工具是否也退避重试.默认 <c>false</c>,理由见类注释.</param>
public sealed record RetryOptions(bool Enabled, int[] DelaysMs, bool MutatingRetry)
{
    public static RetryOptions Default { get; } = new(true, [1_000, 5_000, 30_000], false);

    private static readonly object Gate = new();
    private static RetryOptions _cached = Default;
    private static DateTime _stamp = DateTime.MinValue;

    /// <summary>读配置(按 mtime 缓存;文件不存在 = 默认值).</summary>
    public static RetryOptions Current
    {
        get
        {
            try
            {
                var path = Path.Combine(Core.Helpers.AppLogFiles.LogsDirectory, "tool-retry.txt");
                if (!File.Exists(path))
                {
                    lock (Gate) { _cached = Default; _stamp = DateTime.MinValue; }
                    return ApplyJson(Default);
                }

                var mtime = File.GetLastWriteTimeUtc(path);
                lock (Gate)
                {
                    if (mtime != _stamp)
                    {
                        _cached = Parse(File.ReadAllText(path));
                        _stamp = mtime;
                    }
                    return ApplyJson(_cached);
                }
            }
            catch
            {
                return ApplyJson(Default);   // 读配置失败不能影响工具调用
            }
        }
    }

    /// <summary>
    /// ★ 2026-12-04（P1-9）：<c>agent-tuning.json</c> 的 <c>toolRetry.attempts</c> 覆盖 txt。
    ///
    /// <para><b>只调表长，不改具体延迟值</b>：退避节奏（1s/5s/30s）是实测标定的，
    /// 配置能改的应该只是"试几次"。要更长就补最后一个值，要更短就截断 —— 两种都不破坏单调递增。</para>
    /// </summary>
    private static RetryOptions ApplyJson(RetryOptions o)
    {
        if (!AgentTuning.TryGetNumber("toolRetry", "attempts", out var v)) return o;

        var n = Math.Clamp((int)v, 1, 6);
        if (n == o.DelaysMs.Length) return o;

        var next = new int[n];
        for (var i = 0; i < n; i++)
            next[i] = i < o.DelaysMs.Length ? o.DelaysMs[i] : o.DelaysMs[^1];

        return o with { DelaysMs = next };
    }

    /// <summary>
    /// 解析配置文本:一行 <c>key=value</c>,<c>#</c> 起注释;<c>off</c> / <c>on</c> 单独成行.
    /// <para>非法值一律忽略该项(保留默认),不抛异常——这个文件是排障时手改的.</para>
    /// </summary>
    public static RetryOptions Parse(string text)
    {
        var o = Default;
        foreach (var raw in (text ?? "").Split('\n'))
        {
            var line = raw.Trim();
            if (line.Length == 0 || line.StartsWith('#')) continue;

            if (line.Equals("off", StringComparison.OrdinalIgnoreCase)) { o = o with { Enabled = false }; continue; }
            if (line.Equals("on", StringComparison.OrdinalIgnoreCase)) { o = o with { Enabled = true }; continue; }

            var idx = line.IndexOf('=');
            if (idx <= 0) continue;

            var key = line[..idx].Trim().ToLowerInvariant();
            var value = line[(idx + 1)..].Trim();

            switch (key)
            {
                case "delays":
                    // 逗号/空格/斜杠都接受:手写 1s,5s,30s 时不用先查格式
                    var parts = value.Split([',', ' ', '/', '，'], StringSplitOptions.RemoveEmptyEntries);
                    var delays = new List<int>();
                    foreach (var part in parts)
                    {
                        var ms = ParseMs(part);
                        if (ms >= 0) delays.Add(ms);
                    }
                    // 上限 4 档:再多就是"卡在这里硬等",不如停下来记死信
                    if (delays.Count > 0) o = o with { DelaysMs = delays.Take(4).ToArray() };
                    break;

                case "mutating":
                    o = o with { MutatingRetry = IsOn(value) };
                    break;
            }
        }

        return o;
    }

    private static bool IsOn(string value)
        => value.Equals("true", StringComparison.OrdinalIgnoreCase)
        || value.Equals("yes", StringComparison.OrdinalIgnoreCase)
        || value.Equals("on", StringComparison.OrdinalIgnoreCase)
        || value.Equals("1", StringComparison.Ordinal);

    /// <summary>"1500" / "1500ms" / "2s" 都认;非法返回 -1(忽略该项).</summary>
    private static int ParseMs(string part)
    {
        var text = part.Trim().ToLowerInvariant();
        try
        {
            if (text.EndsWith("ms")) return int.TryParse(text[..^2], out var ms) ? ms : -1;
            if (text.EndsWith("s")) return int.TryParse(text[..^1], out var s) ? s * 1000 : -1;
            return int.TryParse(text, out var raw) ? raw : -1;
        }
        catch { return -1; }
    }
}

/// <summary>
/// 工具级重试策略:**指数退避 + 次数上限**(2026-11-17,审计 P0-1 第二阶段).
///
/// <para><b>为什么要有上限</b>:旧实现是"失败一次就再试一次",两个极端都不对——
/// 只试一次,网络抖一下就放弃;无上限地重试,一个坏工具能把整轮对话停在这里烧光预算
/// (实测 rg 在慢盘上单次就要 4~16 秒).这里默认 1s / 5s / 30s 三档退避,退完还不行就停手.
/// 停手不是放弃,而是交给<b>死信队列</b>(<see cref="DeadLetterStore"/>)留痕,
/// 让后续轮次仍能捡回来.</para>
///
/// <para><b>为什么退避递增</b>:瞬时故障(超时,上游 5xx)的恢复时间分布是长尾的.
/// 固定间隔会在"还没恢复"时白试两次,在"立刻恢复"时又多等一轮;1/5/30 秒与
/// <c>ModelRetry</c> 的模型侧退避同量级,也低于用户手动干预的耐心阈值.</para>
///
/// <para><b>三条不可逾越的边界</b>(否则重试会变成新的故障源):
/// ① <b>有副作用的工具默认不自动重试</b>——超时恰恰是"命令已经跑了,回执没回来"的典型形态;
/// ② <b>取消后不再试</b>——用户点了停止,重试等于无视他;
/// ③ 只有 <see cref="Core.Models.ToolError.Retryable"/> 的类型才退避,
///    参数错 / 要登录 / 被限流这些重试只会放大问题.</para>
/// </summary>
public static class ToolRetryPolicy
{
    /// <summary>
    /// 测试用:把真实等待换掉.<b>必须提供</b>——否则测一次退避要跑 36 秒,
    /// 而 36 秒的用例最终会被注释掉,等于没测.
    /// </summary>
    internal static int[]? DelayOverrideForTests { get; set; }

    /// <summary>当前生效的退避表(测试覆盖优先于配置文件).</summary>
    public static int[] DelaysMs => DelayOverrideForTests ?? RetryOptions.Current.DelaysMs;

    /// <summary>总尝试次数(首次 + 每次退避后的一次).</summary>
    public static int MaxAttempts => Math.Max(1, DelaysMs.Length + 1);

    /// <summary>本次失败后应该等多久(毫秒).<paramref name="failedAttempt"/> 从 1 开始.</summary>
    public static int DelayMsFor(int failedAttempt)
    {
        var delays = DelaysMs;
        if (delays.Length == 0) return 0;

        var index = Math.Clamp(failedAttempt, 1, int.MaxValue) - 1;
        return delays[Math.Min(index, delays.Length - 1)];
    }

    /// <summary>退避等待.取消时抛 <see cref="OperationCanceledException"/>,由调用方决定怎么收尾.</summary>
    internal static Task DelayAsync(int failedAttempt, CancellationToken cancellationToken)
    {
        var ms = DelayMsFor(failedAttempt);
        return ms <= 0 ? Task.CompletedTask : Task.Delay(ms, cancellationToken);
    }

    /// <summary>给日志与提示文案用的一句话(别在别处重写这组数字).</summary>
    public static string Describe()
    {
        var delays = DelaysMs;
        if (!RetryOptions.Current.Enabled) return "已关闭（logs/tool-retry.txt off）";

        return string.Join("/", delays.Select(ms => ms >= 1000 && ms % 1000 == 0 ? $"{ms / 1000}s" : $"{ms}ms"))
               + $"（最多 {delays.Length + 1} 次）";
    }
}
