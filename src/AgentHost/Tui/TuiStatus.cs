using System.Diagnostics;
using Spectre.Console;

namespace AgentHost.Tui;

/// <summary>
/// 回合进行中的底部状态行（2026-12-09，P1：向 Claude Code 的形态靠）。
///
/// <para><b>它解决什么</b>：现在跑一轮时终端是"哑"的 —— 思考阶段什么都不显示，
/// 长工具调用期间整屏静止，用户不知道"还活着吗、跑了多久、调了几次"。桌面端有状态条，
/// 终端没有。</para>
///
/// <para><b>为什么不用 Spectre 的 <c>Live</c></b>：<c>Live</c> 要独占一块区域重绘，
/// 而我们的正文是**边流边写**到 stdout 的（要能滚回、能复制）。两者抢屏幕的结果是
/// 正文被反复擦掉。Claude Code 的做法是"正文照常滚，状态行在最底下单独一行"，
/// 这里照抄。</para>
///
/// <para><b>为什么不用 ANSI 清行（<c>\x1b[2K</c>）</b>：Windows 上要老 conhost 也正常，
/// 还得开 VT 模式。改用最原始的 <c>\r</c> + 空格覆写：任何终端都支持，
/// Windows Terminal 里更不会花屏。代价是只能单行、不能定位光标 —— 状态行本来也不需要。</para>
///
/// <para><b>并发</b>：<c>onChunk</c> 与 <c>onToolCall</c> 可能来自不同线程（见
/// <c>AgentService</c> 的并发说明），所有绘制都走 <c>_gate</c>。</para>
/// </summary>
internal sealed class TuiStatus : IDisposable
{
    /// <summary>
    /// 输出被重定向（管道 / CI / 重定向到文件）时不画状态行。
    ///
    /// <para><b>诊断开关</b>：<c>TESTSTUDIO_TUI_FORCE_STATUS=1</c> 可在重定向下强制绘制 ——
    /// 用来在 CI/脚本里核对"状态行确实在刷新、且不残留字符"（否则只能靠人肉看终端）。
    /// 它会把 <c>\r</c> 写进日志，正常跑批不要开。</para>
    /// </summary>
    private static readonly bool Interactive =
        !Console.IsOutputRedirected
        || Environment.GetEnvironmentVariable("TESTSTUDIO_TUI_FORCE_STATUS") == "1";

    private static readonly string[] Spinner = { "⠋", "⠙", "⠹", "⠸", "⠼", "⠴", "⠦", "⠧", "⠇", "⠏" };

    private readonly object _gate = new();
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private readonly Dictionary<string, (string Name, long StartedAt)> _running = new();
    private readonly Timer? _timer;

    private string _phase = "思考中";
    private int _tools;
    private int _frame;
    private bool _drawn;
    private bool _atLineStart = true;
    private int _lastWidth;
    private bool _paused;

    /// <summary>
    /// 当前正在画的那一个（2026-12-10）。
    ///
    /// <para><b>为什么要有全局指针</b>：审批/提问是在**另一个线程**上打印提示的，
    /// 而状态行每 120ms 就会 `\r` 重画一次 —— 提示刚打出来就被覆盖，用户看到的是
    /// "根本没有审批提示"。审批方拿不到 <see cref="TuiStatus"/> 实例，只能通过这里
    /// 让它先停手。</para>
    /// </summary>
    public static TuiStatus? Active { get; private set; }

    private readonly TextWriter _out;
    private readonly bool _interactive;

    /// <summary>
    /// 固定底栏（2026-12-10）：把滚动区域限制到倒数第二行，状态行常驻最后一行。
    ///
    /// <para><b>为什么默认只在 Windows Terminal 开</b>：这套做法依赖 ANSI 光标保存/恢复
    /// 与滚动区域设置，老 conhost 支持不稳。WT_SESSION 存在就一定是新版终端；
    /// 其余情况继续用 `\r` 覆写。可用 TESTSTUDIO_TUI_PINNED=0/1 强制覆盖。</para>
    /// </summary>
    private bool _pinned;
    private int _pinnedHeight;

    /// <summary>
    /// 空闲时这一行显示什么（2026-12-10，真·常驻底栏）。
    ///
    /// <para><b>为什么要有它</b>：pinned 底栏原来是**回合级**的（`using` 一结束就
    /// `ClearLine` + 恢复滚动区域），所以只在"正在跑"时存在，空闲时什么都没有 ——
    /// 用户看不见自己在哪个模型/工作区/模式里，也看不见上下文用了多少。
    /// 现在实例提到会话级，空闲时用这个 provider 产文本。</para>
    ///
    /// <para><b>为什么是委托而不是字段</b>：模型、工作区、上下文都会变（/model、/ws、
    /// 每轮结束后 LastPromptTokens 更新），120ms 重绘时现取一次最省心。</para>
    /// </summary>
    private Func<string>? _idleText;

    /// <summary>是否在回合中。false 且 provider 存在时画空闲内容。</summary>
    private bool _inTurn;

    /// <summary>
    /// 上一帧画过的空闲文本。空闲时内容几分钟不变，而定时器 120ms 就来一次 ——
    /// 不做这个比较的话，等于**持续往终端写同样的字节**（远程终端/录屏时尤其浪费）。
    /// </summary>
    private string? _lastIdleText;

    /// <param name="output">测试注入用；默认 <see cref="Console.Out"/>。</param>
    /// <param name="interactive">测试注入用；null 表示按"输出是否被重定向"判断。</param>
    public TuiStatus(TextWriter? output = null, bool? interactive = null)
    {
        _out = output ?? Console.Out;
        _interactive = interactive ?? Interactive;
        if (interactive is null) Active = this;
        if (!_interactive) return;

        // 测试注入的 interactive 一律走旧的 \r 路径（单测断言的就是那些字节）
        _pinned = ShouldPin(interactive is not null,
            Environment.GetEnvironmentVariable("WT_SESSION"),
            Environment.GetEnvironmentVariable("TESTSTUDIO_TUI_PINNED"));
        if (_pinned) InitPinned();
        // 120ms：肉眼看是连续转动，又不至于把 CPU 烧起来（重绘只是覆写一行）
        _timer = new Timer(_ => Tick(), null, 120, 120);
    }

    /// <summary>
    /// 暂停绘制并擦掉当前那一行。审批/提问这类**要独占一行**的输出前后调用。
    /// </summary>
    /// <summary>是否启用固定底栏（纯函数，便于钉死覆盖规则）。</summary>
    internal static bool ShouldPin(bool testInjected, string? wtSession, string? flag)
    {
        if (testInjected) return false;
        return flag switch
        {
            "0" => false,
            "1" => true,
            _ => !string.IsNullOrEmpty(wtSession),
        };
    }

    /// <summary>设置滚动区域。</summary>
    private void SetScrollRegion(int height) => _out.Write($"\x1b[1;{height - 1}r");

    private void InitPinned()
    {
        try
        {
            _pinnedHeight = Math.Max(6, Console.WindowHeight);
            SetScrollRegion(_pinnedHeight);
            _out.Write($"\x1b[{_pinnedHeight - 1};1H");   // 光标落在正文区
        }
        catch (Exception ex)
        {
            // 拿不到终端尺寸就退回旧路径（重定向/伪终端下 Console.WindowHeight 会抛）。
            // 留一条日志：用户问"底栏怎么没常驻"时，先看这里是不是早就降级了。
            _pinned = false;
            HostLog.Write($"[TuiStatus] 固定底栏初始化失败，退回 \\r 覆写：{ex.Message}");
        }
    }

    /// <summary>
    /// 同步固定底栏高度（2026-12-10，修"拖窗口重叠"）。
    ///
    /// <para><b>为什么必须在每个 pinned 操作前调</b>：旧实现只在 <see cref="DrawPinned"/> 里
    /// 检测高度变化，而 <see cref="ClearLine"/> 仍按 <c>_pinnedHeight</c>（旧行号）定位 ——
    /// 用户拖窗口变小后，清行/画行会落到屏幕外或错误行，表现为**状态行与正文重叠、残留**。
    /// 这里把"检测 + 重设滚动区域"收成一处，清行、画行、写正文前都先走一遍。</para>
    ///
    /// <para><b>不移动光标</b>：resize 后正文的重排由终端决定，强行把光标拉到某行会打断正文流；
    /// 只重设滚动区域，光标由调用方用 <c>\x1b[s</c>/<c>\x1b[u</c> 保存恢复。</para>
    ///
    /// <returns>true 表示高度变了（调用方可据此立即重画）。</returns>
    /// </summary>
    private bool SyncPinnedHeight()
    {
        if (!_pinned) return false;
        try
        {
            var h = Math.Max(6, Console.WindowHeight);
            if (h == _pinnedHeight) return false;

            // ★ 窗口**变高**时，旧状态行还留在原来的行上（屏幕中间），新状态行画到新底行 ⇒
            //   两条并存。先用**旧**行号把旧的擦掉，再重设滚动区域。
            //   窗口变矮时旧行已落到屏幕外，不需要（也不该）去擦——越界的 CUP 会钳到边界误删正文。
            if (_drawn && h > _pinnedHeight)
            {
                _out.Write("\x1b[s");
                _out.Write($"\x1b[{_pinnedHeight};1H");
                _out.Write("\x1b[2K");
                _out.Write("\x1b[u");
            }
            _drawn = false;

            _pinnedHeight = h;
            SetScrollRegion(h);
            return true;
        }
        catch { return false; }   // 尺寸拿不到就沿用上次的
    }

    private void DrawPinned(string text, int pad)
    {
        // 用户拖窗口后高度会变：滚动区域必须跟着重设，否则状态行会漂到中间
        SyncPinnedHeight();

        _out.Write("\x1b[s");                       // 保存正文光标
        _out.Write($"\x1b[{_pinnedHeight};1H");     // 移到底行
        _out.Write("\x1b[2K");                      // 清整行，长中文不留尾巴
        _out.Write(text);
        if (pad > 0) _out.Write(new string(' ', pad));
        _out.Write("\x1b[u");                       // 回正文
        _drawn = true;
        _lastWidth = 0;                              // pinned 清行用 2K，不记宽度
    }

    public void Pause()
    {
        if (!_interactive) return;
        lock (_gate)
        {
            _paused = true;
            ClearLine();
        }
    }

    /// <summary>恢复绘制（下一帧重新画状态行）。</summary>
    public void Resume()
    {
        if (!_interactive) return;
        lock (_gate)
        {
            _paused = false;
            _atLineStart = true;
            DrawLine();
        }
    }

    /// <summary>当前阶段文案（思考中 / 生成中 / 等待审批 …）。</summary>
    public void SetPhase(string phase)
    {
        lock (_gate) _phase = phase;
    }

    /// <summary>
    /// 设置空闲时底栏的内容（2026-12-10）。传 null 恢复旧行为（空闲不画）。
    /// <para>设置后立刻重画一次，用户不用等下一个 120ms 节拍。</para>
    /// </summary>
    public void SetIdleProvider(Func<string>? provider)
    {
        lock (_gate)
        {
            _idleText = provider;
            if (!_inTurn) DrawLine();
        }
    }

    /// <summary>
    /// 回合开始：重置计数与计时，切到"转圈"形态。
    ///
    /// <para><b>为什么必须重置计时</b>：实例从"每回合一个"变成"整个会话一个"，
    /// 不 <c>Restart</c> 的话第二轮显示的是"从开会话到现在"的累计秒数（越跑越离谱）。</para>
    /// </summary>
    public void BeginTurn()
    {
        lock (_gate)
        {
            _inTurn = true;
            _tools = 0;
            _running.Clear();
            _phase = "思考中";
            _frame = 0;
            _clock.Restart();
            // ★ 必须清：回合结束时如果还留着上一轮的空闲文本，而这一轮已经画过 spinner，
            //   EndTurn 的"内容没变就跳过"会误判成没变 —— 底栏就卡在转圈上不回来了。
            _lastIdleText = null;
        }
    }

    /// <summary>
    /// 回合结束：回到空闲形态（底栏继续常驻，显示模型/工作区/上下文）。
    /// <para>替代原来的 <see cref="Dispose"/> —— 会话级实例不能每回合销毁，
    /// 否则滚动区域被恢复、底栏消失，等于没做常驻。</para>
    ///
    /// <para><b>为什么非 pinned 时是"清掉"而不是"留下"</b>：<c>\r</c> 路径没有独立底行，
    /// 画完不换行的话，紧接着的正文（"· 9.0s"、折叠提示）会**粘在底栏后面**（实测就是这样）。
    /// 而 <c>\r</c> 路径本来也无法常驻——任何一次输出都会顶掉它。所以那种环境下保持旧行为
    /// （收尾清行），只在 pinned（Windows Terminal）下真正留下这一行。</para>
    /// </summary>
    public void EndTurn()
    {
        if (!_interactive) return;
        lock (_gate)
        {
            _inTurn = false;
            _running.Clear();
            _atLineStart = true;
            if (_pinned) DrawLine();   // 固定底行：留下，它就是常驻的那一行
            else ClearLine();          // 覆写路径：清掉，别粘到下一行正文
        }
    }

    /// <summary>写一段正文（流式）。状态行先让位，写完若在行首则立刻重画。</summary>
    public void WriteChunk(string chunk)
    {
        if (string.IsNullOrEmpty(chunk)) return;

        if (!_interactive)
        {
            _out.Write(chunk);
            return;
        }

        lock (_gate)
        {
            ClearLine();
            _out.Write(chunk);

            // 只有光标落在行首时才画状态行：否则会把刚写出的半行正文盖掉
            _atLineStart = chunk[^1] == '\n';
            if (_pinned || _atLineStart) DrawLine();
        }
    }

    /// <summary>
    /// 输出一整行 **Spectre markup**（Markdown 渲染结果）。会先清掉状态行，写完再画回来。
    ///
    /// <para>与 <see cref="EmitLine"/> 的区别：那个写纯文本（工具块里有路径/方括号，不能当 markup 解析），
    /// 这个交给 Spectre 解释颜色标记。因此它只能写到 <see cref="Console"/>（Spectre 自己的输出通道），
    /// 测试注入的 <c>_out</c> 对它无效 —— 单测只覆盖纯文本路径。</para>
    /// </summary>
    public void EmitMarkup(string markup)
    {
        if (!_interactive)
        {
            AnsiConsole.MarkupLine(markup);
            return;
        }

        lock (_gate)
        {
            ClearLine();
            AnsiConsole.MarkupLine(markup);
            _atLineStart = true;
            DrawLine();
        }
    }

    /// <summary>输出一整行（工具调用块等）。会先清掉状态行，写完再画回来。</summary>
    public void EmitLine(string text)
    {
        if (!_interactive)
        {
            _out.WriteLine(text);
            return;
        }

        lock (_gate)
        {
            ClearLine();
            _out.WriteLine(text);
            _atLineStart = true;
            DrawLine();
        }
    }

    /// <summary>工具开始：记下开始时间（用于算耗时），并把阶段切成"调用工具"。</summary>
    public void ToolStarted(string? callId, string name)
    {
        lock (_gate)
        {
            _tools++;
            _phase = "调用工具";
            if (!string.IsNullOrEmpty(callId)) _running[callId] = (name, _clock.ElapsedMilliseconds);
        }
    }

    /// <summary>工具结束：返回该次调用的耗时（秒）；没记录过返回 null。</summary>
    public double? ToolFinished(string? callId)
    {
        lock (_gate)
        {
            _phase = "生成中";
            if (string.IsNullOrEmpty(callId) || !_running.Remove(callId, out var started)) return null;
            return (_clock.ElapsedMilliseconds - started.StartedAt) / 1000.0;
        }
    }

    /// <summary>本回合工具调用次数。</summary>
    public int ToolCount { get { lock (_gate) return _tools; } }

    private void Tick()
    {
        // 拖窗口后 Spectre 的 Profile 宽度不会自己更新（首次使用时缓存），
        // 借这个 120ms 的节拍把真实宽度同步过去。
        TuiTerminal.SyncSpectreWidth();

        lock (_gate)
        {
            if (_paused) return;         // 审批/提问正占着这一行
            if (!_pinned && !_atLineStart) return;   // pinned 时底行独立，可安全重绘   // 正在写正文，别插进去
            DrawLine();
        }
    }

    private void DrawLine()
    {
        if (_paused) return;

        // ★ 2026-12-10：空闲时画"常驻摘要"（模型/工作区/上下文），回合中画转圈。
        //
        // ★★ 必须 `_pinned` 门控：`\r` 覆写路径**没有独立底行**，画完不换行的话，
        //   紧接着的任何输出（提示符 `›`、"再见"、命令响应）都会粘在底栏后面 ——
        //   实测得到 `yzs · test · 上下文 15,578› 再见。` 这种串行。
        //   而那条路径本来也无法常驻（任何一次输出都会顶掉它），所以干脆不画：
        //   非 pinned 下保持旧行为（只有回合状态行），与本次改动前完全一致。
        string text;
        if (!_inTurn && _idleText is not null)
        {
            // 非 pinned 没有独立底行：画出来会被下一条输出粘住（实测
            // `yzs · test · 上下文 15,578› 再见。`），而且本来也常驻不了。
            // 所以这条路径**什么都不画**，保持与本次改动前一致的观感。
            if (!_pinned) return;

            text = " " + SafeText(_idleText);

            // 内容没变就不重画：空闲时定时器每 120ms 来一次，写同样的字节纯属浪费。
            // 已经画过（_drawn）才算"没变"——Pause/清行之后必须重画。
            if (_drawn && text == _lastIdleText) return;
            _lastIdleText = text;
        }
        else
        {
            // 没有 provider（旧用法 / 单测注入）= 一直是回合形态，行为不变
            text = BuildTurnText();
        }

        // 终端宽度拿不到（部分伪终端）时给个保守值，别抛异常
        if (_pinned)
        {
            DrawPinned(text, Math.Max(0, _lastWidth - DisplayWidth(text)));
            return;
        }

        var width = Math.Max(20, TuiTerminal.Width - 1);

        if (DisplayWidth(text) > width) text = TruncateToWidth(text, width);

        // 上一帧更长时用空格补齐，避免残留字符（不用 ANSI 清行就是为了这个）。
        // ★ 只写一次：早先写成"写一遍再 \r 重写一遍"，管道/日志里每帧会翻倍，纯属浪费。
        var drawn = DisplayWidth(text);
        var pad = Math.Max(0, _lastWidth - drawn);
        _out.Write('\r');
        _out.Write(text);
        if (pad > 0) _out.Write(new string(' ', pad));

        _lastWidth = drawn + pad;
        _drawn = true;
    }

    /// <summary>provider 抛异常不能让底栏把整个 TUI 带崩（它每 120ms 调一次）。</summary>
    private static string SafeText(Func<string> provider)
    {
        try { return provider() ?? ""; }
        catch { return ""; }
    }

    /// <summary>回合中的状态行文本：<c>⠋ 思考中 3.2s · 2 次工具 · 计划</c>。</summary>
    private string BuildTurnText()
    {
        var spin = Spinner[_frame++ % Spinner.Length];
        var seconds = _clock.Elapsed.TotalSeconds;

        // ★ 2026-12-10：工具执行时把**当前工具名**带上。长工具（跑用例、扫全盘）能挂十几秒，
        //   只写"调用工具 12.3s"用户不知道在跑什么；带上名字（取最近开始的）一眼可见。
        //   工具名是纯文本，不解析 markup，方括号/下划线都安全。
        var phase = _phase;
        if (_running.Count > 0)
        {
            var current = _running.OrderByDescending(kv => kv.Value.StartedAt).First().Value.Name;
            if (!string.IsNullOrWhiteSpace(current)) phase = $"{_phase} {current}";
        }

        var text = $" {spin} {phase} {seconds:0.0}s";
        if (_tools > 0) text += $" · {_tools} 次工具";

        // ★ 2026-12-10：计划模式标记。状态行每 120ms 重画，这里读一次静态开关
        //   （ConcurrentDictionary 命中，开销可忽略）。否则用户忘了自己在"只出计划不动手"里。
        try
        {
            if (Core.Models.AgentPlanMode.IsActive) text += " · 计划";
        }
        catch { /* 开关读失败不影响状态行 */ }

        return text;
    }

    /// <summary>
    /// 字符串在终端里占几列（东亚宽字符算 2）。
    ///
    /// <para><b>为什么必须算这个</b>：状态行是"回车 + 空格覆写"擦掉的，擦多少取决于上一帧
    /// 实际占了几列。用 <c>string.Length</c> 数会把「思考中」「次工具」这些中文算成 1 列，
    /// 擦除时短一截，终端上就留下尾巴 —— 实测现象是每行末尾都挂着半个状态行，
    /// 看起来像"输出被中断了"。</para>
    /// </summary>
    internal static int DisplayWidth(string text)
    {
        var width = 0;
        foreach (var ch in text)
        {
            if (char.IsLowSurrogate(ch)) continue;          // 代理对只算一次
            width += char.IsHighSurrogate(ch) || IsWide(ch) ? 2 : 1;
        }
        return width;
    }

    /// <summary>按显示宽度截断（不会把双宽字符劈成两半）。</summary>
    internal static string TruncateToWidth(string text, int maxWidth)
    {
        var width = 0;
        for (var i = 0; i < text.Length; i++)
        {
            var ch = text[i];
            var w = char.IsHighSurrogate(ch) || IsWide(ch) ? 2 : 1;
            if (width + w > maxWidth) return text[..i];
            width += w;
        }
        return text;
    }

    /// <summary>东亚宽字符（CJK / 假名 / 全角标点）。够用即可，不追 Unihan 全表。</summary>
    private static bool IsWide(char c)
        => c >= 0x1100 && (
               c <= 0x115F                       // 韩文字母
            || c == 0x2329 || c == 0x232A        // 〈 〉
            || (c >= 0x2E80 && c <= 0xA4CF && c != 0x303F)   // CJK 部首 ~ 彝文
            || (c >= 0xAC00 && c <= 0xD7A3)      // 韩文音节
            || (c >= 0xF900 && c <= 0xFAFF)      // CJK 兼容
            || (c >= 0xFE30 && c <= 0xFE6F)      // CJK 兼容标点
            || (c >= 0xFF00 && c <= 0xFF60)      // 全角
            || (c >= 0xFFE0 && c <= 0xFFE6));    // 全角符号

    private void ClearLine()
    {
        if (!_drawn) return;
        if (_pinned)
        {
            SyncPinnedHeight();   // ★ resize 后先重设滚动区域，否则按旧行号清到屏幕外 ⇒ 残留/重叠
            _out.Write("\x1b[s");
            _out.Write($"\x1b[{_pinnedHeight};1H");
            _out.Write("\x1b[2K");
            _out.Write("\x1b[u");
            _drawn = false;
            return;
        }
        _out.Write('\r');
        if (_lastWidth > 0) _out.Write(new string(' ', _lastWidth));
        _out.Write('\r');
        _drawn = false;
        _lastWidth = 0;
    }

    /// <summary>回合结束：清掉状态行，把光标留在行首。</summary>
    public void Dispose()
    {
        _timer?.Dispose();
        if (ReferenceEquals(Active, this)) Active = null;
        if (!_interactive) return;
        lock (_gate)
        {
            ClearLine();
            if (_pinned)
            {
                _out.Write("\x1b[r");                   // 恢复全屏滚动
                _out.Write($"\x1b[{_pinnedHeight};1H");
            }
            _atLineStart = true;
        }
    }
}
