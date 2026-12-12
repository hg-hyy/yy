using Core.Services;
using Core.Helpers;
using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using MEAI = Microsoft.Extensions.AI;

namespace Agent.Middlewares;

/// <summary>
/// 卡住检测的参数(<c>logs/stuck-detector.txt</c> 可覆盖,改文件即生效,不用重启).
/// </summary>
/// <param name="Enabled">总开关(<c>on/off</c>).默认开:它只增加一条提示,不拦调用.</param>
/// <param name="Window">只看最近多少次工具调用.默认 12 ≈ 一次完整工具循环的尾段.</param>
/// <param name="Repeat">同一"工具 + 同参"在窗口内出现几次算卡住.默认 3(与 run 预算的同参阈值同口径).</param>
/// <param name="FailRatio">失败占比阈值(0~1).默认 0.5.</param>
/// <param name="MaxNudges">同一次用户请求内最多提示几次.默认 2——提示第三次等于把上下文塞满唠叨.</param>
/// <param name="MinFailures">
/// ★ 2026-12-04：失败签名判据的最小样本量.窗口内失败少于这个数时不做"停滞率"统计
/// （2 次失败里有 1 次重复说明不了任何事）.
/// </param>
/// <param name="Stagnation">
/// ★ 2026-12-04：**停滞率阈值**——失败里"同一种失败"再次出现的比例.
/// 取 0.5 而不是 TE 的 0.20：TE 的样本是 20 轮编码循环，我们的窗口只有 12 次调用，
/// 低阈值在这么小的样本上会误报.
/// </param>
public sealed record StuckOptions(
    bool Enabled, int Window, int Repeat, double FailRatio, int MaxNudges,
    int MinFailures = 4, double Stagnation = 0.5)
{
    public static StuckOptions Default { get; } = new(true, 12, 3, 0.5, 2);

    private static readonly object Gate = new();
    private static StuckOptions _cached = Default;
    private static DateTime _stamp = DateTime.MinValue;

    /// <summary>读配置(按 mtime 缓存;文件不存在 = 默认值).</summary>
    public static StuckOptions Current
    {
        get
        {
            try
            {
                var path = Path.Combine(Core.Helpers.AppLogFiles.LogsDirectory, "stuck-detector.txt");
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
                return ApplyJson(Default);   // 读配置失败不能影响请求
            }
        }
    }

    /// <summary>
    /// ★ 2026-12-04（P1-9）：<c>agent-tuning.json</c> 覆盖 txt。
    ///
    /// <para>每次调用都算一遍（6 次字典查询 + <c>record with</c>，成本可忽略）——
    /// 这样 json 改了不必等 txt 的 mtime 变化才生效，两条配置源不会互相拖住。</para>
    /// </summary>
    private static StuckOptions ApplyJson(StuckOptions o)
    {
        double v;
        if (AgentTuning.TryGetNumber("stuck", "window", out v)) o = o with { Window = Math.Clamp((int)v, 4, 60) };
        if (AgentTuning.TryGetNumber("stuck", "repeat", out v)) o = o with { Repeat = Math.Clamp((int)v, 2, 10) };
        if (AgentTuning.TryGetNumber("stuck", "fails", out v)) o = o with { FailRatio = Math.Clamp(v > 1 ? v / 100 : v, 0.1, 1.0) };
        if (AgentTuning.TryGetNumber("stuck", "nudges", out v)) o = o with { MaxNudges = Math.Clamp((int)v, 0, 5) };
        if (AgentTuning.TryGetNumber("stuck", "minfailures", out v)) o = o with { MinFailures = Math.Clamp((int)v, 2, 20) };
        if (AgentTuning.TryGetNumber("stuck", "stagnation", out v)) o = o with { Stagnation = Math.Clamp(v > 1 ? v / 100 : v, 0.1, 1.0) };
        return o;
    }

    /// <summary>
    /// 解析配置文本.格式:一行 <c>key=value</c>,<c>#</c> 起注释.
    /// <para>非法值一律**忽略该项**(保留默认),不抛异常——这个文件是给排障时手改的.</para>
    /// </summary>
    public static StuckOptions Parse(string text)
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
                case "window" when int.TryParse(value, out var w):
                    o = o with { Window = Math.Clamp(w, 4, 60) };
                    break;
                case "repeat" when int.TryParse(value, out var r):
                    o = o with { Repeat = Math.Clamp(r, 2, 10) };
                    break;
                case "fails" when double.TryParse(value, out var f):
                    o = o with { FailRatio = Math.Clamp(f > 1 ? f / 100 : f, 0.1, 1.0) };   // 支持 50 或 0.5
                    break;
                case "nudges" when int.TryParse(value, out var n):
                    o = o with { MaxNudges = Math.Clamp(n, 0, 5) };
                    break;
                // ★ 2026-12-04：失败签名判据的两个旋钮
                case "minfailures" when int.TryParse(value, out var mf):
                    o = o with { MinFailures = Math.Clamp(mf, 2, 20) };
                    break;
                case "stagnation" when double.TryParse(value, out var st):
                    o = o with { Stagnation = Math.Clamp(st > 1 ? st / 100 : st, 0.1, 1.0) };
                    break;
            }
        }
        return o;
    }
}

/// <summary>
/// ★★★ 2026-11-17:**卡住检测**——不是"出错就停"(那会把正常的重试也掐掉),
/// 而是"三件事同时成立"才提示:
/// <list type="number">
///   <item><b>churn(有重复)</b>:同一"工具 + 同参"在最近窗口里出现 ≥ <c>repeat</c> 次.
///         单纯多调用不算——铺开找文件是正常劳动.</item>
///   <item><b>noisy(有失败)或 no-progress(没有新动作)</b>:失败占比过半,
///         或窗口内不同动作数不到 1/3.两条取"或":只重复但每次都成功的循环
///         是另一类问题(该复用结果),只失败但不重复的是环境问题(该换路子).</item>
///   <item><b>窗口够长</b>:少于 <c>repeat+2</c> 次调用的窗口不足以判断,
///         否则开局两次同名工具就会被误判.</item>
/// </list>
///
/// <para><b>它只加一条提示,不拦调用</b>:拦调用是 <see cref="RunBudgetGuard"/> 的职责
/// (它有硬上限).这里的目标是让模型**自己**换路子或如实汇报卡点——硬拦会把
/// "再试一次就好了"的正常情形也打死,而这类边界恰恰是最需要模型判断的地方.</para>
///
/// <para><b>为什么在"发请求前"扫消息,而不是在工具执行时记账</b>:消息列表才是模型
/// **下一轮真正看到的东西**(压缩/剪枝之后).按执行时记账会因为"模型看不到的历史"
/// 误判成卡住;而且扫消息对同步/异步,流式/非流式是同一条路径,不需要各处埋点.</para>
///
/// <para><b>提示节奏</b>:同一次用户请求内最多 <c>MaxNudges</c> 次(按 run id 计数).
/// 提示本身不进历史(只在这一次请求的消息副本上追加),下一轮若模型照旧,
/// 检测会重新命中并再提示一次——直到上限.</para>
/// </summary>
public static class StuckDetector
{
    /// <summary>一次工具调用的统计行.</summary>
    public readonly record struct CallStat(string Tool, string ArgsKey, bool Failed);

    /// <summary>判定结果(<c>Stuck=false</c> 时其余字段仅供日志).</summary>
    /// <param name="Stagnation">
    /// ★ 2026-12-04：失败停滞率 = 重复失败签名次数 / 失败总数.只在"失败签名判据"下有意义.
    /// </param>
    /// <param name="RepeatedFailures">重复出现的失败签名次数（同一签名第 2 次及以后）.</param>
    /// <param name="MetaLoop">★ 2026-12-10：是否属"工具发现空转"——提示要专门说"按名字直接调用"。</param>
    public readonly record struct Verdict(
        bool Stuck, string Reason, int Window, int Distinct, int MaxRepeat, double FailRatio, int Success, string TopCall,
        double Stagnation = 0, int RepeatedFailures = 0, bool MetaLoop = false)
    {
        public static Verdict Clean(int window, int distinct, int maxRepeat, double failRatio, int success)
            => new(false, "", window, distinct, maxRepeat, failRatio, success, "");
    }

    /// <summary>结果文本前多少字符参与"是不是错误"的判定(错误信息都在开头,全文扫描没意义).</summary>
    private const int FailProbeChars = 200;

    private static readonly string[] FailMarkers =
    [
        "错误", "失败", "异常", "未找到", "不存在", "超时", "被拒绝", "未执行", "中止",
        "error", "failed", "failure", "exception", "not found", "no such file",
        "timed out", "timeout", "denied", "invalid", "[run-budget]",
    ];

    /// <summary>
    /// ★★★ 2026-12-10：**工具发现类元工具**——只查/装载能力，本身不产生业务副作用。
    ///
    /// <para>为什么单列：它们反复被调时，参数常常**每次变体**（改 description 试探），
    /// "同参重复"判据永远到不了阈值；而它们又不推进任务，所以重复本身就是空转信号。
    /// 实测两次死循环（RequestTools 34 次 / 310 秒）正是这个形态，旧三条判据一条都抓不到。</para>
    /// </summary>
    internal static readonly string[] MetaTools =
        ["RequestTools", "FindTools", "DropTools", "GetActiveToolsList"];

    private static readonly ConcurrentDictionary<string, int> _nudges = new(StringComparer.Ordinal);

    private static readonly object LogGate = new();
    private static long _lastLogTicks;

    /// <summary>
    /// 工具发现空转判据（纯函数，可测）：窗口内**同一个**元工具出现 ≥ <paramref name="threshold"/> 次。
    ///
    /// <para>与 <see cref="Inspect"/> 里"同参重复"的区别：那个按"工具+参数"指纹计数，
    /// 模型每次改参数就能绕过；这个**只看工具名**，因为元工具无论参数怎么变都不推进任务。
    /// 正常场景里同一个元工具很少连调 3 次（FindTools 一次、RequestTools 一两次就够）。</para>
    /// </summary>
    /// <returns>命中时返回 (true, 工具名, 次数)；否则 (false, 出现最多的工具名或空, 0/次数)。</returns>
    internal static (bool Stuck, string Tool, int Count) DetectMetaLoop(
        IEnumerable<string> toolNamesInWindow, int threshold)
    {
        var counts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var t in toolNamesInWindow)
            if (MetaTools.Contains(t, StringComparer.OrdinalIgnoreCase))
                counts[t] = counts.TryGetValue(t, out var n) ? n + 1 : 1;

        if (counts.Count == 0) return (false, "", 0);

        var top = counts.OrderByDescending(kv => kv.Value).First();
        return (top.Value >= threshold, top.Key, top.Value);
    }

    /// <summary>扫一遍消息列表,判断是否卡住.</summary>
    public static Verdict Inspect(IReadOnlyList<MEAI.ChatMessage> messages, StuckOptions? options = null)
    {
        var o = options ?? StuckOptions.Current;
        if (o is { Enabled: false }) return Verdict.Clean(0, 0, 0, 0, 0);

        // ① 按出现顺序抽工具调用;结果用 CallId 回填(历史被裁剪时可能对不上,忽略即可)
        var order = new List<(string CallId, string Tool, string ArgsKey, string ArgsPreview)>();
        // ★ 2026-12-04：除了"是否失败"，还要记**失败的形状**（签名）——
        //   "找不到 a.txt" 和 "找不到 b.txt" 对模型是两件事，对"有没有进展"是一件事。
        var failed = new Dictionary<string, (bool Failed, string Sig)>(StringComparer.Ordinal);

        foreach (var m in messages)
        {
            foreach (var c in m.Contents)
            {
                switch (c)
                {
                    case MEAI.FunctionCallContent fc:
                        // ★★★ 2026-11-17(实测误报):把 AskUser 排除在"空转"统计之外.
                        //   事故:一次正常的方案访谈里连续 4 个**不同**问题(覆盖范围/环境/周期/交付),
                        //   被算成"同一调用重复 6 次 + 窗口内只有 4 种动作"⇒ 判卡住.
                        //   追问用户不是空转:每次问的是不同信息,而且缺信息时这是**正确动作**.
                        //   真正该判的是"反复撞同一堵墙",而墙不会因为提问而移动.
                        if (string.Equals(fc.Name, "AskUser", StringComparison.OrdinalIgnoreCase)) break;

                        var callId = fc.CallId ?? $"#{order.Count}";
                        var (key, preview) = ArgsOf(fc);
                        order.Add((callId, fc.Name ?? "?", key, preview));
                        break;
                    case MEAI.FunctionResultContent fr:
                        if (string.IsNullOrEmpty(fr.CallId)) break;
                        var resultText = fr.Result?.ToString();
                        var isFail = LooksFailed(resultText);
                        // 只有失败才需要签名（成功的输出本来就该各不相同）
                        failed[fr.CallId!] = (isFail, isFail ? FailureSignature(resultText) : "");
                        break;
                }
            }
        }

        if (order.Count == 0) return Verdict.Clean(0, 0, 0, 0, 0);

        var window = order.Skip(Math.Max(0, order.Count - o.Window)).ToList();

        // ② 统计
        var counts = new Dictionary<string, int>(StringComparer.Ordinal);
        var tools = new Dictionary<string, string>(StringComparer.Ordinal);
        var previews = new Dictionary<string, string>(StringComparer.Ordinal);
        var success = 0;
        var failedCount = 0;
        var failSigs = new List<string>();

        foreach (var (callId, tool, argsKey, argsPreview) in window)
        {
            counts[argsKey] = counts.TryGetValue(argsKey, out var n) ? n + 1 : 1;
            if (!tools.ContainsKey(argsKey)) { tools[argsKey] = tool; previews[argsKey] = argsPreview; }

            if (failed.TryGetValue(callId, out var fr) && fr.Failed)
            {
                failedCount++;
                if (fr.Sig.Length > 0) failSigs.Add(fr.Sig);
            }
            else success++;
        }

        var distinct = counts.Count;
        var maxRepeat = counts.Values.Max();
        var failRatio = window.Count == 0 ? 0 : failedCount / (double)window.Count;
        var topKey = counts.OrderByDescending(kv => kv.Value).First().Key;
        var topCall = $"{tools[topKey]}({previews[topKey]})";

        // ★★★ 2026-12-10：工具发现空转（今天两次死循环的形态）。
        //   同元工具参数每次变体 ⇒ 下面"同参重复"判据抓不到；但它不推进任务，重复即空转。
        //   放在窗口门槛**之前**：第 3 次 RequestTools 就该提示，而不是等 40 轮预算。
        var meta = DetectMetaLoop(window.Select(w => w.Tool), Math.Max(3, o.Repeat));
        if (meta.Stuck)
        {
            return new Verdict(true,
                $"同一工具发现调用「{meta.Tool}」在最近 {window.Count} 次里重复了 {meta.Count} 次——"
                + "工具发现本身不推进任务，说明在反复确认同一件事；"
                + "拿到「已挂载/已加载」的回执就按工具名直接调用，不要再请求",
                window.Count, distinct, maxRepeat, failRatio, success, topCall,
                MetaLoop: true);
        }

        // ③ 合取判定(三个条件全中才算卡住)
        if (window.Count < Math.Max(4, o.Repeat + 2))
            return Verdict.Clean(window.Count, distinct, maxRepeat, failRatio, success);

        var repeatHit = maxRepeat >= o.Repeat;
        var noProgress = distinct * 3 <= window.Count;
        var noisy = failRatio >= o.FailRatio;

        if (repeatHit && (noisy || noProgress))
        {
            var why = noisy ? $"其中 {failedCount}/{window.Count} 次返回失败" : $"窗口内只有 {distinct} 种不同动作";
            return new Verdict(true,
                $"同一调用「{topCall}」在最近 {window.Count} 次里重复了 {maxRepeat} 次，{why}",
                window.Count, distinct, maxRepeat, failRatio, success, topCall);
        }

        // 另一类:动作不重复,但**没有一次成功**(典型是环境/参数根本不对,换着花样试)
        if (window.Count >= 5 && success == 0)
        {
            return new Verdict(true,
                $"最近 {window.Count} 次工具调用全部失败（0 次成功），换着参数试也没有推进",
                window.Count, distinct, maxRepeat, failRatio, success, topCall);
        }

        // ③ ★★★ 2026-12-04（P1-7）：**失败签名停滞率**（借鉴 TokenEconomizer 的 loop guard）。
        //
        //   抓的是前两条都抓不到的形态：模型**一直在换参数/换文件**，每个工具只失败一次
        //   （`repeat` 永远到不了 3），但同样的失败反复回来 —— 从"调用次数"看它一直在干活，
        //   从"有没有进展"看它原地踏步。这是最贵的卡住形态。
        //
        //   判据：失败数够样本 ∧ 失败里"同一种失败再次出现"的比例 ≥ 阈值。
        //   签名算法见 FailureSignature：抹掉数字/路径/地址/引号内容后取哈希，
        //   于是"找不到 a.txt"与"找不到 b.txt"被认成同一种失败。
        if (failedCount >= o.MinFailures && failSigs.Count > 0)
        {
            var repeated = failSigs.Count - failSigs.Distinct(StringComparer.Ordinal).Count();
            var stagnation = repeated / (double)failSigs.Count;
            if (stagnation >= o.Stagnation)
            {
                return new Verdict(true,
                    $"最近 {window.Count} 次里有 {failedCount} 次失败，其中 {repeated} 次是**同一种**失败"
                    + $"（停滞率 {stagnation:P0}）——换参数没有改变结果，继续试下去大概率还是同一个原因",
                    window.Count, distinct, maxRepeat, failRatio, success, topCall, stagnation, repeated);
            }
        }

        return Verdict.Clean(window.Count, distinct, maxRepeat, failRatio, success);
    }

    /// <summary>
    /// 判定 + 追加提示.返**发给模型的**消息列表(不需要提示时返回原对象).
    /// </summary>
    public static IReadOnlyList<MEAI.ChatMessage> Apply(IReadOnlyList<MEAI.ChatMessage> messages, StuckOptions? options = null)
    {
        var o = options ?? StuckOptions.Current;
        if (o is { Enabled: false } || o.MaxNudges <= 0) return messages;

        var verdict = Inspect(messages, o);
        if (!verdict.Stuck) return messages;

        var runId = AgentRequestLog.CurrentRunId ?? "";
        if (!TryRegisterNudge(runId, o.MaxNudges)) return messages;

        var list = new List<MEAI.ChatMessage>(messages.Count + 1);
        list.AddRange(messages);
        list.Add(new MEAI.ChatMessage(MEAI.ChatRole.User, BuildNudge(verdict)));

        LogOnce(verdict);
        return list;
    }

    /// <summary>
    /// 提示正文.措辞三条纪律:
    /// <list type="number">
    ///   <item>先说**事实**(重复了几次,失败几次),不说"你卡住了"这种评价——评价会被当成噪音;</item>
    ///   <item>给**动作**(换路子 / 汇报三件事),不给"再试试"这种和现有行为无差别的建议;</item>
    ///   <item>明说它<b>不是用户的新指令</b>,否则模型会把这段当成用户改需求,开始解释而不是推进.</item>
    /// </list>
    /// </summary>
    public static string BuildNudge(Verdict v)
    {
        // ★★★ 2026-12-10：工具发现空转要用**对症**的提示——通用那套"换定位方式/换路径"
        //   对 RequestTools 空转毫无帮助（它不缺工具，是不知道该收手）。直接说"按名字调用"。
        if (v.MetaLoop)
        {
            return $"[stuck-check] 系统观测（不是用户的新指令，也不需要回应这段话）：{v.Reason}。\n"
                 + "工具发现/加载类的调用**不推进任务**，再请求一次不会得到新信息。请立刻：\n"
                 + "① 回执里若说「已挂载/已加载」，就按列出的工具名**直接调用**（如 CreateFile、EditFile），不要再 RequestTools；\n"
                 + "② 回执里若说「本次没有启用」，如实告诉用户去工具面板勾选，不要换个说法反复试；\n"
                 + "③ 若确实缺信息（不是缺工具），用文字问用户要那一条。\n"
                 + "不要用半成品冒充完成，也不要把这段提示当作用户改了需求。";
        }

        // ★ 2026-11-17(实测):重复的是 run_shell 全盘递归时,泛泛的"换定位方式"没用——
        //   模型连着做了 9 次 Get-ChildItem -Recurse(每次 4~16 秒,6 万字符),
        //   因为它手头没有更合适的工具,也不觉得这条路有问题.这里给一条**具体**的替代.
        var isShellSearch = v.TopCall.Contains("run_shell", StringComparison.OrdinalIgnoreCase)
                         || v.TopCall.Contains("RunShellCommand", StringComparison.OrdinalIgnoreCase)
                         || v.TopCall.Contains("Get-ChildItem", StringComparison.OrdinalIgnoreCase)
                         || v.TopCall.Contains("find ", StringComparison.OrdinalIgnoreCase);

        var alternative = isShellSearch
            ? "找文件/找内容用 SearchFiles(pattern, glob)（ripgrep，同步返回）；"
              + "若它没启用，就请用户在工具面板勾选，不要继续用 shell 全盘递归。\n"
            : "";

        return $"[stuck-check] 系统观测（不是用户的新指令，也不需要回应这段话）：{v.Reason}。\n"
             + "继续用同样的方式重试不会得到不同结果。请立刻做三件事之一：\n"
             + "① 换定位方式：换工具、换参数、换路径，或先读一次真实状态（文件是否存在 / 页面是否真的到了那一步）；\n"
             + alternative
             + "② 若缺信息而非缺工具，直接用文字问用户要那一条（说清要什么、为什么要）；\n"
             + "③ 若判断已经无法推进，停止调用工具，用文字汇报：已确认的事实（带文件路径/行号/命令输出）、"
             + "卡在哪一步、下一步只做哪一件事。\n"
             + "不要用半成品冒充完成，也不要把这段提示当作用户改了需求。";
    }

    /// <summary>清空提示计数(测试与"换会话"用).</summary>
    public static void ResetNudges()
    {
        _nudges.Clear();
        Interlocked.Exchange(ref _lastLogTicks, 0);
    }

    /// <summary>当前 run 已提示次数(测试用).</summary>
    public static int NudgeCount(string? runId) => _nudges.TryGetValue(runId ?? "", out var n) ? n : 0;

    private static bool TryRegisterNudge(string runId, int max)
    {
        // 进程内会长住:作业/会话多了要有上界.超了就把非当前 run 的清掉(只留正在跑的).
        if (_nudges.Count > 64)
        {
            foreach (var key in _nudges.Keys)
                if (!string.Equals(key, runId, StringComparison.Ordinal)) _nudges.TryRemove(key, out _);
        }

        while (true)
        {
            var current = _nudges.TryGetValue(runId, out var n) ? n : 0;
            if (current >= max) return false;
            if (_nudges.TryAdd(runId, current + 1)) return true;
            if (_nudges.TryUpdate(runId, current + 1, current)) return true;
        }
    }

    private static void LogOnce(Verdict v)
    {
        // ★★★ 2026-12-04（P1-7）：先落一行**结构化**记录，再做节流的文本日志。
        //   为什么不受 10 秒节流：调用次数已经被 MaxNudges（默认 2 次/run）限死，
        //   不会刷屏；而"卡住率 / 停滞率"要能被评测与门禁统计（jq 一行一条），
        //   节流会让样本凭空变少。与 ToolErrorLog 同口径：append-only、绝不抛。
        AppendStructured(v);

        var now = Environment.TickCount64;
        var last = Interlocked.Read(ref _lastLogTicks);
        if (now - last < 10_000) return;
        if (Interlocked.CompareExchange(ref _lastLogTicks, now, last) != last) return;

        try
        {
            Core.Helpers.AppLogFiles.AppendLine(
                Path.Combine("Stuck", $"{DateTime.Now:yyyyMMdd}.log"),
                $"{DateTime.Now:HH:mm:ss} [卡住检测] {v.Reason} | 窗口 {v.Window} 次 / 不同 {v.Distinct} 种 / 成功 {v.Success} 次 / 失败率 {v.FailRatio:P0}"
                + (v.RepeatedFailures > 0 ? $" / 停滞率 {v.Stagnation:P0}（重复失败 {v.RepeatedFailures} 次）" : ""));
        }
        catch { }

        try { Core.Services.LogService.Instance.AddLog("StuckDetector", v.Reason, "warn"); } catch { }
    }

    /// <summary>
    /// 结构化一行（<c>logs/stuck-detector.jsonl</c>）：评测与门禁靠它统计"卡住率 / 停滞率"，
    /// 而不是去正则解析给人看的文本日志。
    /// </summary>
    private static void AppendStructured(Verdict v)
    {
        try
        {
            var dir = Core.Helpers.AppLogFiles.LogsDirectory;
            Directory.CreateDirectory(dir);
            var line = System.Text.Json.JsonSerializer.Serialize(new
            {
                at = DateTimeOffset.Now,
                runId = AgentRequestLog.CurrentRunId,
                window = v.Window,
                distinct = v.Distinct,
                maxRepeat = v.MaxRepeat,
                failRatio = Math.Round(v.FailRatio, 3),
                success = v.Success,
                stagnation = Math.Round(v.Stagnation, 3),
                repeatedFailures = v.RepeatedFailures,
                reason = v.Reason,
            });
            File.AppendAllText(Path.Combine(dir, "stuck-detector.jsonl"), line + Environment.NewLine);
        }
        catch { /* 记账失败不能影响主流程 */ }
    }

    /// <summary>
    /// 参数 → (去空白归一化的哈希, 给人看的前缀).
    /// 哈希用于判"是不是同一组参数",前缀只用于提示里让用户一眼认出"在反复读同一个文件".
    /// </summary>
    private static (string Key, string Preview) ArgsOf(MEAI.FunctionCallContent? fc)
    {
        string json;
        try { json = Newtonsoft.Json.JsonConvert.SerializeObject(fc?.Arguments); }
        catch { json = fc?.Arguments?.ToString() ?? ""; }

        // 抹掉全部空白:同一组参数换个缩进不该被当成"换了路子"
        var normalized = string.Concat(json.Where(ch => !char.IsWhiteSpace(ch)));
        var preview = normalized.Length <= 60 ? normalized : normalized[..60] + "…";
        return (AgentRequestLog.Hash16(normalized), preview);
    }

    private static bool LooksFailed(string? result)
    {
        if (string.IsNullOrWhiteSpace(result)) return true;

        var head = result.Length <= FailProbeChars ? result : result[..FailProbeChars];
        foreach (var marker in FailMarkers)
            if (head.Contains(marker, StringComparison.OrdinalIgnoreCase)) return true;

        return false;
    }

    /// <summary>
    /// ★★★ 2026-12-04（P1-7）：失败的**形状**——抹掉可变部分后取哈希。
    ///
    /// <para><b>为什么要抹</b>：「文件 /a/x.txt 不存在」和「文件 /b/y.txt 不存在」对模型是两件事，
    /// 对"有没有进展"是同一件事。不抹的话每次签名都不同，停滞率恒为 0，判据形同虚设。</para>
    ///
    /// <para><b>抹什么</b>（照 TE 的 <c>_failure_sig</c>，补了本仓常见的时间戳与 Windows 路径）：
    /// hex、时间戳、纯数字、盘符路径、Unix 路径、引号内内容。</para>
    ///
    /// <para><b>只看前 <see cref="FailProbeChars"/> 字符</b>：错误信息都在开头，
    /// 后面常跟着整段 stdout，全文参与哈希会让签名随无关输出漂移。</para>
    /// </summary>
    internal static string FailureSignature(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return "";

        var probe = text.Length > FailProbeChars ? text[..FailProbeChars] : text;
        var normalized = VariableParts.Replace(probe, "·");
        normalized = WhitespaceRuns.Replace(normalized, " ").Trim();
        if (normalized.Length == 0) return "";

        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(normalized)))[..8];
    }

    /// <summary>签名前要抹掉的"可变部分"。顺序敏感：时间戳要在纯数字之前。</summary>
    private static readonly Regex VariableParts = new(
        @"0x[0-9a-fA-F]+|\d{4}-\d{2}-\d{2}[T ]\d{2}:\d{2}:\d{2}[^\s]*|\d+|[A-Za-z]:\\[^\s""']+|/[^\s""']+|""[^""]*""|'[^']*'",
        RegexOptions.Compiled);

    private static readonly Regex WhitespaceRuns = new(@"\s+", RegexOptions.Compiled);
}
