using AgentHost.Tui;
using FluentAssertions;
using Xunit;

namespace StudioTest;

/// <summary>
/// TUI 状态行 / 工具块的门禁（2026-12-09，P1：向 Claude Code 形态靠）。
///
/// <para><b>为什么用源码断言而不是单元测试</b>：<c>TuiStatus</c> 活在
/// <c>TestStudio.AgentHost</c>（一个 Exe，没有 InternalsVisibleTo），
/// 测试工程引用它会把整个宿主拉进测试进程；而这个文件的价值恰恰在"怎么画"——
/// 用哪种字符重绘、有没有偷用 ANSI、中断键文案对不对。这些用文本断言更直接，
/// 与本仓既有的 <c>TuiRewindTests</c> 同一路数。</para>
/// </summary>
public class TuiStatusRenderingTests
{
    private static string Read(params string[] parts)
        => File.ReadAllText(Path.Combine(new[] { TestRepo.Root(), "src", "AgentHost", "Tui" }.Concat(parts).ToArray()));

    /// <summary>
    /// 去掉注释后的源码。**必须去注释**：这些文件的注释里就写着"不用 \x1b[2K"，
    /// 直接对全文断言会把"解释为什么不用"误判成"用了"。
    /// </summary>
    private static string ReadCode(params string[] parts)
        => string.Join('\n', Read(parts)
            .Split('\n')
            .Where(line => !line.TrimStart().StartsWith("//"))
            .Select(line =>
            {
                var i = line.IndexOf("//", StringComparison.Ordinal);
                return i >= 0 && !line.Contains("://") ? line[..i] : line;
            }));

    [Fact]
    public void Status_line_redraws_with_carriage_return_not_ansi()
    {
        var src = ReadCode("TuiStatus.cs");

        src.Should().Contain("'\\r'", "旧路径仍靠回车覆写，老 conhost 不受影响");
        // 2026-12-10：固定底栏用 ANSI，但只在 Windows Terminal 默认开启，且可显式关掉。
        // 不是"随便偷用 ANSI"——门控必须留在源码里，否则老 conhost 会显示成乱码。
        src.Should().Contain("WT_SESSION", "ANSI 路径默认只在 Windows Terminal 启用");
        src.Should().Contain("TESTSTUDIO_TUI_PINNED", "必须能显式关掉固定底栏");
    }

    [Fact]
    public void Status_line_pads_to_erase_previous_frame()
    {
        var src = ReadCode("TuiStatus.cs");

        // 上一帧更长时必须补空格，否则会残留半截字符（这正是"不用 ANSI 清行"的代价）
        src.Should().Contain("_lastWidth", "要记住上一帧宽度才能补齐");
        src.Should().Contain("new string(' ', pad)", "变短时用空格覆盖残留");
    }

    [Fact]
    public void Status_line_stays_out_of_the_way_while_text_streams()
    {
        var src = ReadCode("TuiStatus.cs");

        // 光标不在行首（刚写了半行正文）时不能画状态行，否则会把正文盖掉
        src.Should().Contain("_atLineStart");
        // 2026-12-10：固定底栏在独立底行，保存/恢复光标即可安全重绘，不受半行正文影响；
        // 旧路径仍然必须让位。
        src.Should().Contain("if (!_pinned && !_atLineStart) return;");
    }

    [Fact]
    public void Redirected_output_never_draws_the_status_line()
    {
        var src = ReadCode("TuiStatus.cs");

        src.Should().Contain("Console.IsOutputRedirected",
            "管道 / CI / 重定向到文件时不能往日志里灌 \\r");
    }

    [Fact]
    public void Status_line_carries_no_key_hint_at_all()
    {
        // 状态行曾经写着 "(Ctrl+C 中断)"，两个问题：
        //   ① 占宽度（中文字符把擦除算错，尾巴会留在每行末尾）；
        //   ② 提示本该在 /help 里讲一次，不该常驻在每帧上刷。
        var src = ReadCode("TuiStatus.cs");

        src.Should().NotContain("中断");
        src.Should().NotContain("Esc", "TUI 只注册了 Console.CancelKeyPress，Esc 没有处理器");
    }

    [Fact]
    public void Help_documents_the_two_level_ctrl_c()
    {
        var src = ReadCode("TuiRunner.cs");

        src.Should().Contain("Ctrl+C", "中断语义要在 /help 里讲清楚");
        // ★ 2026-12-10：从"再按一次退出"改为时间窗口连按——agent 卡死时旧的
        //   turnCts==null 判据永远不满足，用户连按几十次都退不掉。新文案讲清"3 秒窗口"。
        src.Should().Contain("3 秒内再按一次强制退出");
    }

    [Fact]
    public void Pause_stops_the_status_line_so_a_prompt_can_own_the_row()
    {
        // 真实故障：审批提示打出来后，状态行 120ms 一次的重绘立刻把它擦掉，
        // 用户看到的是"根本没有审批提示"。
        var sw = new StringWriter();
        using var status = new TuiStatus(sw, interactive: true);

        status.EmitLine("hello");
        var afterLine = sw.ToString().Length;

        status.Pause();
        sw.ToString().Length.Should().BeGreaterThan(afterLine, "暂停时要先把这一行擦干净");

        var afterPause = sw.ToString().Length;
        status.Resume();
        sw.ToString().Length.Should().BeGreaterThan(afterPause, "恢复时要把状态行画回来");
    }

    [Theory]
    [InlineData("1", "Approve")]
    [InlineData("2", "ApproveForSession")]
    [InlineData("3", "ApproveForProject")]
    [InlineData("p", "ApproveForProject")]
    [InlineData("本项目", "ApproveForProject")]
    [InlineData("4", "Deny")]
    public void Approval_answer_maps_four_levels(string input, string expected)
    {
        // 2026-12-10：权限滑梯补第三档"本项目都允许"（持久化），对齐 Claude Code 的
        // 逐次 → 本会话 → 本项目。3 之前是"拒绝"，改档后必须仍能解析对。
        // 用 ToString() 比：ApprovalAnswer 是 internal，不能作 public 测试方法的参数类型。
        AgentHost.Tui.ConsoleApprovalBroker.ParseAnswer(input).ToString().Should().Be(expected);
    }

    [Fact]
    public void Plan_mode_can_be_toggled_from_tui()
    {
        // 2026-12-10：/plan 切换计划模式（对齐 Claude Code 的 plan mode）。
        // 之前 PlanTools 只在工具层，用户没有开关 —— 只能靠模型自己决定。
        var runner = ReadCode("TuiRunner.cs");
        runner.Should().Contain("AgentPlanMode.SetFor", "/plan 要能切计划模式");
        runner.Should().Contain("AgentPlanMode.IsActiveFor", "要读当前状态再翻转");

        // 状态行要带"计划"标记，否则用户忘了自己在计划模式里
        var status = ReadCode("TuiStatus.cs");
        status.Should().Contain("AgentPlanMode.IsActive", "状态行要显示计划模式");
    }

    [Fact]
    public void Doctor_command_checks_the_things_that_silently_break()
    {
        // 2026-12-10：/doctor 一键自检（对齐 Claude Code 的 /doctor）。纯本地只读，
        // 不调模型 —— 起不来的时候不该再花一轮 LLM。
        var runner = ReadCode("TuiRunner.cs");
        runner.Should().Contain("WriteDoctor", "/doctor 要有实现");
        runner.Should().Contain("ConfigModel.LastModelName", "要查 lastModelName 是否真在 aiModels 里");
        runner.Should().Contain("CurrentWorkspaceName", "要查工作区名是否真在 workspaces 里");
        runner.Should().Contain("LastEnabledTools", "要查工具是否挂载（0 个 = 只能空谈）");
        runner.Should().Contain("CountRecycleEntries", "要查回收站积压");
        runner.Should().Contain("ReadRecentErrors", "要报最近报错");
        runner.Should().Contain("LoadMcpState", "要区分'全部禁用'与'启用但没连上'");

        // 判据必须与 McpService 同源：状态文件为空 ⇒ 全启用；非空时未列出视为禁用。
        // 两边不一致会出现"诊断说没问题、实际一个都没起"。
        runner.Should().Contain("state.Count == 0 || state.GetValueOrDefault(id, false)",
            "MCP 启用判据要与 McpService.InitializeAsync 一致");

        // Tab 补全要能补到 /doctor，否则用户只能手打
        ReadCode("TuiLineEditor.cs").Should().Contain("/doctor", "Tab 补全要包含 /doctor");
    }

    [Fact]
    public void Model_and_workspace_can_be_switched_in_place()
    {
        // 2026-12-10：/model <名> 切模型、/ws <名> 切工作区，都不退出、不写 config.json；
        // 切换靠 hosted.Remove + CreateAgent 重建 agent 生效。
        var src = ReadCode("TuiRunner.cs");

        src.Should().Contain("AiModelResolver.Activate", "/model <名> 要能切模型");
        src.Should().Contain("CurrentWorkspaceName = wsName", "/ws <名> 要能切工作区");
        src.Should().Contain("hosted.Remove(key)", "切换后要重建 agent 才生效");
    }

    [Fact]
    public void Tui_sessions_are_registered_in_the_session_index()
    {
        // 2026-12-10：索引原先只由桌面端维护，TUI 会话只写 chat_history.db ⇒
        // /resume 与"启动自动继续"都看不到它们（实测索引里 0 个 tui-*）。
        var src = ReadCode("TuiRunner.cs");

        src.Should().Contain("TouchSession(sessionStore, key, current)", "每轮结束要登记到会话索引");
        src.Should().Contain("UpsertSession", "走 SessionStore 的登记入口");
        src.Should().Contain("ResolveSessionOnStart", "启动时自动继续最近会话");
    }

    [Fact]
    public void Thinking_is_collapsed_by_default_with_think_toggle()
    {
        // 2026-12-10：思考默认折叠（对齐 Claude Code 的"折叠存根"），/think 展开。
        // 旧实现把 reasoning 全文平铺，一轮长思考就把屏幕刷满。
        var src = ReadCode("TuiRunner.cs");

        src.Should().Contain("if (!showThinking) continue", "折叠时不打印思考正文");
        src.Should().Contain("/think", "要能手动展开");
        src.Should().Contain("已折叠", "回合结束要提示有思考可看，否则用户不知道");
    }

    [Fact]
    public void Pinned_bar_resyncs_height_on_terminal_resize()
    {
        // 2026-12-10 实测：拖窗口时状态行与正文重叠——旧实现只在 DrawPinned 里检测高度，
        // 而 ClearLine 仍按旧行号定位，清/画都落到错误行。
        var src = ReadCode("TuiStatus.cs");

        src.Should().Contain("SyncPinnedHeight();",
            "清行/画行前必须统一同步高度，否则 resize 后按旧行号清到屏幕外");
        src.Should().Contain("h > _pinnedHeight",
            "窗口变高时旧状态行会留在中间，要先按旧行号擦掉");
    }

    [Fact]
    public void Banner_is_single_line_yy()
    {
        // ★ 2026-12-12：横幅从 Figlet 改成**单行**（方案 A）。
        //   理由不是审美：终端不会重排已打印的内容，启动时窗口窄、之后最大化，
        //   Figlet 会被折成碎片（实测截图：▐ / _ _ / \__/ 叠在一起）。
        var src = ReadCode("TuiRunner.cs");

        src.Should().Contain("[#D97757 bold]yy[/]", "banner 主体是 yy（陶土橙 #D97757）");
        src.Should().NotContain("FigletText", "单行横幅与终端宽度无关，不该再出现 Figlet");
    }

    [Fact]
    public void Unknown_slash_command_is_not_sent_to_model()
    {
        // 输错命令（/cst 想打 /cost）如果当消息发给模型，会白烧一轮 token 还答非所问。
        var src = ReadCode("TuiRunner.cs");

        src.Should().Contain("未知命令", "未识别的 / 命令要提示，不能落到'发给模型'那条路");
        src.Should().Contain("StartsWith('/')", "未识别命令的判据要在发消息之前拦下");
    }

    [Fact]
    public void Status_line_shows_current_tool_name_while_running()
    {
        // 长工具（跑用例、扫全盘）能挂十几秒，只写"调用工具 12.3s"用户不知道在跑什么。
        var sw = new StringWriter();
        using var status = new TuiStatus(sw, interactive: true);

        status.ToolStarted("c1", "RunSelectedTestCases");
        status.EmitLine("x");   // 触发一次 DrawLine

        sw.ToString().Should().Contain("RunSelectedTestCases",
            "工具执行时状态行要显示在调哪个工具");
    }

    [Fact]
    public void Approval_pauses_the_status_line_before_printing()
    {
        var broker = ReadCode("ConsoleApprovalBroker.cs");

        broker.Should().Contain("TuiStatus.Active?.Pause()",
            "审批提示必须独占一行，否则会被状态行重绘擦掉");
        broker.Should().Contain("TuiStatus.Active?.Resume()",
            "答完之后必须恢复，否则状态行永久消失");
    }

    [Theory]
    [InlineData("思考中 3.4s", 11)]          // 3 汉字(6) + 空格(1) + 3.4s(4)
    [InlineData("abc", 3)]
    [InlineData("⠋ 思考中", 8)]              // 盲文点(1) + 空格(1) + 3 汉字(6)
    [InlineData("", 0)]
    public void Display_width_counts_cjk_as_two_columns(string text, int expected)
    {
        TuiStatus.DisplayWidth(text).Should().Be(expected);
    }

    [Fact]
    public void Truncation_never_splits_a_wide_character()
    {
        // 宽度 5 时，「思考中」（6 列）只能留下两个字（4 列），不能留半个字
        var cut = TuiStatus.TruncateToWidth("思考中", 5);

        cut.Should().Be("思考");
        TuiStatus.DisplayWidth(cut).Should().BeLessThanOrEqualTo(5);
    }

    [Fact]
    public void Tool_calls_render_two_states_instead_of_one_line_per_callback()
    {
        var src = Read("TuiRunner.cs");

        // 旧实现忽略 trace.Phase：一次调用打两行（Call 带参数、Result 参数为空），
        // 看起来像"同一个工具被调了两次"。
        src.Should().Contain("AgentToolCallPhase.Call");
        src.Should().Contain("⏺", "调用开始要有一个可见的起点");
        src.Should().Contain("⎿", "结果要缩进挂在下面，而不是再起一行工具名");
    }
}
