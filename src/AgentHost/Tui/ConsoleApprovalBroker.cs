using Core.Interfaces;
using Core.Models;
using Spectre.Console;

namespace AgentHost.Tui;

/// <summary>
/// 终端里的工具审批（2026-12-06）。
///
/// <para><b>为什么必须有</b>：没有审批出口时，需要审批的工具会被 fail-closed 静默拒绝，
/// 表现是"模型说了一堆，却什么都没做"——这种"看起来正常"的失败最难查。</para>
///
/// <para><b>fail-closed 的三种结局要分开</b>（见 <see cref="ToolApprovalOutcome"/>）：
/// 人点拒绝（Denied）、等到超时没人管（Timeout）、根本没有通道（NoChannel）。
/// 混成一个 <c>false</c>，排障时会把"前端没接上"当成"用户不批准"。</para>
///
/// <para><b>读输入必须走 <see cref="ConsoleInputPump"/></b>（2026-12-06 修复）：
/// 旧实现在这里 <c>Task.Run(Console.ReadLine)</c> 再 <c>Wait(超时)</c>，超时后那个 Task
/// 仍在阻塞读 —— 主循环的提问与它抢同一个 stdin，用户下一句会被吞掉（管道下就是脚本的下一行）。
/// 现在所有输入只有一个读者，超时也不消费队列。</para>
/// </summary>
internal sealed class ConsoleApprovalBroker : IToolApprovalBroker
{
    private static readonly SemaphoreSlim Gate = new(1, 1);

    private readonly ConsoleInputPump _input;

    /// <summary>本次会话里"已经选过全都允许"的工具名（2026-12-10）。</summary>
    private readonly HashSet<string> _sessionAllowed = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// 本项目内的放行规则（2026-12-10，持久化）。
    /// <para>与 <see cref="_sessionAllowed"/> 的区别：进程退出后仍有效，下次开 TUI 直接放行。
    /// 每条规则 = 工具名 + 可选命令前缀（<c>Prefix</c> 为空 = 该工具全放行；
    /// 非空 = 仅当 <see cref="ToolApprovalPrompt.Content"/> 以它开头时才放行，如 <c>git</c>）。
    /// 存 <c>{DataRoot}/.teststudio/approvals.json</c>，与 AGENTS.md / 工作记忆同源。</para>
    /// </summary>
    private readonly List<ApprovalRule> _projectRules = new();

    private static string ProjectApprovalsPath =>
        Path.Combine(Core.Services.DataRoot.Resolve(), ".teststudio", "approvals.json");

    public ConsoleApprovalBroker(ConsoleInputPump input)
    {
        _input = input;
        LoadProjectApprovals();
    }

    /// <summary>
    /// 自动模式（<c>/auto</c> 切换，2026-12-10）。
    ///
    /// <para>只作用于**审批这一层**：策略层已经判为 Prohibited 的工具根本不会走到这里
    /// （见 ToolAccessPolicy 的三级制），所以打开它不会把禁止项放行。</para>
    /// </summary>
    public bool AutoApprove { get; set; }

    /// <summary>会话级已放行的工具数（给 /auto 显示用）。</summary>
    public int SessionAllowedCount => _sessionAllowed.Count;

    /// <summary>项目级规则数（给 /auto 显示用）。</summary>
    public int ProjectAllowedCount => _projectRules.Count;

    /// <summary>项目级规则的只读快照（给 /auto 列出用）。</summary>
    public IReadOnlyList<ApprovalRule> ProjectRules => _projectRules;

    /// <summary>清空项目级白名单并落盘（/auto clear 用）。返回清掉的条数。</summary>
    public int ClearProjectApprovals()
    {
        var n = _projectRules.Count;
        _projectRules.Clear();
        SaveProjectApprovals();
        return n;
    }

    private bool IsProjectAllowed(ToolApprovalPrompt prompt)
    {
        foreach (var rule in _projectRules)
        {
            if (!string.Equals(rule.Tool, prompt.ToolName, StringComparison.OrdinalIgnoreCase)) continue;
            if (string.IsNullOrWhiteSpace(rule.Prefix)) return true;                       // 该工具全放行
            if (prompt.Content.StartsWith(rule.Prefix, StringComparison.OrdinalIgnoreCase)) return true;
        }
        return false;
    }

    private void LoadProjectApprovals()
    {
        try
        {
            var path = ProjectApprovalsPath;
            if (!File.Exists(path)) return;
            var doc = System.Text.Json.JsonSerializer.Deserialize<ProjectApprovals>(File.ReadAllText(path));
            if (doc is null) return;

            // 新格式：Rules（工具 + 前缀）。旧格式：Tools（只工具名，全放行）—— 兼容读。
            foreach (var r in doc.Rules ?? [])
                if (!string.IsNullOrWhiteSpace(r.Tool)) _projectRules.Add(r);
            foreach (var t in doc.Tools ?? [])
                if (!string.IsNullOrWhiteSpace(t) && !_projectRules.Any(r => string.Equals(r.Tool, t, StringComparison.OrdinalIgnoreCase) && string.IsNullOrWhiteSpace(r.Prefix)))
                    _projectRules.Add(new ApprovalRule { Tool = t });
        }
        catch { /* 读失败退回逐次审批，不影响对话 */ }
    }

    private void SaveProjectApprovals()
    {
        try
        {
            var path = ProjectApprovalsPath;
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var doc = new ProjectApprovals
            {
                Rules = _projectRules
                    .OrderBy(r => r.Tool, StringComparer.OrdinalIgnoreCase)
                    .ThenBy(r => r.Prefix ?? "", StringComparer.OrdinalIgnoreCase)
                    .ToList(),
                // 兼容旧版读取：只把"全放行"的工具名写回 Tools
                Tools = _projectRules
                    .Where(r => string.IsNullOrWhiteSpace(r.Prefix))
                    .Select(r => r.Tool)
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .OrderBy(x => x, StringComparer.OrdinalIgnoreCase)
                    .ToList(),
                UpdatedAt = DateTimeOffset.Now,
            };
            var json = System.Text.Json.JsonSerializer.Serialize(doc,
                new System.Text.Json.JsonSerializerOptions { WriteIndented = true });
            Core.Helpers.AtomicFile.WriteAllText(path, json);
        }
        catch { /* 写失败不影响本次放行 */ }
    }

    /// <summary>项目级放行规则：工具名 + 可选命令前缀（空 = 该工具全放行）。</summary>
    public sealed class ApprovalRule
    {
        public string Tool { get; set; } = "";
        public string? Prefix { get; set; }
    }

    private sealed class ProjectApprovals
    {
        public List<ApprovalRule>? Rules { get; set; } = new();
        /// <summary>旧格式兼容字段（只工具名）。</summary>
        public List<string>? Tools { get; set; } = new();
        public DateTimeOffset UpdatedAt { get; set; }
    }

    public ToolApprovalOutcome LastOutcome { get; private set; } = ToolApprovalOutcome.NoChannel;

    public bool Ask(ToolApprovalPrompt prompt, int timeoutSeconds, CancellationToken ct = default)
        => AskCore(prompt, timeoutSeconds, ct);

    public Task<bool> AskAsync(ToolApprovalPrompt prompt, int timeoutSeconds, CancellationToken ct = default)
        => Task.Run(() => AskCore(prompt, timeoutSeconds, ct), CancellationToken.None);

    private bool AskCore(ToolApprovalPrompt prompt, int timeoutSeconds, CancellationToken ct)
    {
        // 自动模式 / 本会话已放行 / 本项目规则命中：不弹窗、不占闸门
        if (AutoApprove || _sessionAllowed.Contains(prompt.ToolName) || IsProjectAllowed(prompt))
        {
            LastOutcome = ToolApprovalOutcome.Approved;
            return true;
        }

        // ★ 2026-12-06：Gate 等待也要吞取消 —— 接口返回 bool，让 OCE 穿出去会让调用方
        //   在"用户按了 Ctrl+C"时收到一个与"拒绝"语义不同的异常。
        try
        {
            if (!Gate.Wait(TimeSpan.FromSeconds(Math.Max(1, timeoutSeconds)), ct))
            {
                LastOutcome = ToolApprovalOutcome.Timeout;
                return false;
            }
        }
        catch (OperationCanceledException)
        {
            LastOutcome = ToolApprovalOutcome.Cancelled;
            return false;
        }

        try
        {
            if (ct.IsCancellationRequested)
            {
                LastOutcome = ToolApprovalOutcome.Cancelled;
                return false;
            }

            // ★ 2026-12-10：生成期插话路由会让编辑器把读到的行塞进排队区。
            //   审批必须独占 stdin —— 否则用户按 "2" 批准工具会被当成插话排队。
            _input.EnterExclusive();

            // ★ 2026-12-10：状态行每 120ms 重绘一次，会把这里刚打的提示擦掉 ——
            //   用户看到的是"根本没有审批提示"。打印前先让状态行停手，答完再恢复。
            TuiStatus.Active?.Pause();

            AnsiConsole.WriteLine();
            AnsiConsole.MarkupLine($"[yellow]⚠ 需要批准[/] [bold]{Markup.Escape(prompt.ToolName)}[/]");
            if (!string.IsNullOrWhiteSpace(prompt.Warning))
                AnsiConsole.MarkupLine($"[red]{Markup.Escape(prompt.Warning)}[/]");

            if (!string.IsNullOrWhiteSpace(prompt.Content))
                WritePreview(prompt.Content);

            var answered = ReadWithTimeout(prompt, timeoutSeconds, ct, out var answer);
            if (!answered || answer is null)
            {
                LastOutcome = ct.IsCancellationRequested
                    ? ToolApprovalOutcome.Cancelled
                    : ToolApprovalOutcome.Timeout;
                AnsiConsole.MarkupLine("[grey]（未回答，按拒绝处理）[/]");
                return false;
            }

            // ★ 2026-12-10：判据必须只有 ParseAnswer 一处。之前这里另写了一套
            //   y/yes/是/允许，选 "2" 明明已经记了会话白名单，却被这里判成拒绝。
            var yes = IsApproval(answer);
            LastOutcome = yes ? ToolApprovalOutcome.Approved : ToolApprovalOutcome.Denied;
            AnsiConsole.MarkupLine(yes ? "[green]✓ 已允许[/]" : "[grey]✗ 已拒绝[/]");
            return yes;
        }
        finally
        {
            TuiStatus.Active?.Resume();
            _input.ExitExclusive();
            Gate.Release();
        }
    }

    /// <summary>
    /// 审批内容预览（2026-12-09，P3）。
    ///
    /// <para><b>为什么要分两路</b>：审批里最常见的是"要改这个文件"，而工具给的
    /// <c>Content</c> 有时是**完整新内容**、有时直接就是 **unified diff**。后者如果能按
    /// 增删着色，用户在按 y 之前就能一眼看出动了什么 —— 这比一整块灰底文本强得多。</para>
    ///
    /// <para>判据用"至少 3 行以 + / - / @@ 开头"，避免把普通文本里偶然的 <c>- </c> 列表
    /// 误判成 diff。</para>
    /// </summary>
    private static void WritePreview(string content)
    {
        var lines = content.Replace("\r", "").Split('\n');
        var diffish = lines.Count(l =>
            l.StartsWith("@@") || l.StartsWith("+++") || l.StartsWith("---")
            || (l.StartsWith("+") && !l.StartsWith("++")) || (l.StartsWith("-") && !l.StartsWith("--")));

        if (diffish < 3)
        {
            var body = content.Length > 2000 ? content[..2000] + "\n…（已截断）" : content;
            AnsiConsole.Write(new Panel(new Text(body))
                .Header("参数", Justify.Left)
                .BorderColor(Color.Grey)
                .Expand());
            return;
        }

        AnsiConsole.MarkupLine("[grey]变更预览（[green]+新增[/] / [red]-删除[/] / [aqua]@@位置[/]）[/]");

        const int maxLines = 60;
        var shown = 0;
        foreach (var line in lines)
        {
            if (shown++ >= maxLines)
            {
                AnsiConsole.MarkupLine($"[grey]…（还有 {lines.Length - maxLines} 行，已截断）[/]");
                break;
            }

            var text = Markup.Escape(line);
            if (line.StartsWith("@@")) AnsiConsole.MarkupLine($"[aqua]{text}[/]");
            else if (line.StartsWith("+++") || line.StartsWith("---")) AnsiConsole.MarkupLine($"[grey]{text}[/]");
            else if (line.StartsWith("+")) AnsiConsole.MarkupLine($"[green]{text}[/]");
            else if (line.StartsWith("-")) AnsiConsole.MarkupLine($"[red]{text}[/]");
            else AnsiConsole.MarkupLine($"[grey]{text}[/]");
        }
    }

    /// <summary>带超时读一行；超时或取消返回 false（那一行仍留在队列里）。</summary>
    private bool ReadWithTimeout(ToolApprovalPrompt prompt, int timeoutSeconds, CancellationToken ct, out string? answer)
    {
        // ★ 2026-12-10：空回车**不等于拒绝**。
        //   实测事故：用户没看到输入行，连按两次回车 —— 两个工具在 41ms 内被判"用户拒绝"，
        //   而人根本没表达过意见。空行应当是"我还在看"，继续等；只有明确的 n/no 才是拒绝。
        var deadline = DateTime.UtcNow.AddSeconds(Math.Max(1, timeoutSeconds));

        // ★ 2026-12-11：**不再改 _input.Prompt**。
        //   改提示符的写法有个无法消除的竞态：编辑器可能已经画完旧提示符、正在等你按键，
        //   这时换 Prompt 不会重画 —— 用户看到的是 `› `，回答落在旧行上，
        //   等编辑器进入下一轮才画出 `允许? … › `，于是同一次审批出现两行提示符。
        //   选项行（1) 允许一次 …）就印在读取之前、紧贴参数面板下方，已经足够指明怎么答。
        return ReadApprovalAnswer(prompt, deadline, timeoutSeconds, ct, out answer);
    }

    /// <summary>用户对审批的答复。</summary>
    internal enum ApprovalAnswer
    {
        /// <summary>空回车：人还在看，不是表态。</summary>
        Pending,

        /// <summary>允许这一次。</summary>
        Approve,

        /// <summary>本会话内同类工具都允许（按工具名记）。</summary>
        ApproveForSession,

        /// <summary>本项目内同类工具都允许（按工具名记，持久化到 .teststudio/approvals.json）。</summary>
        ApproveForProject,

        /// <summary>本项目内只允许**这个命令前缀**（如 git），持久化。只对命令行类工具有意义。</summary>
        ApproveForProjectPrefix,

        Deny,
    }

    /// <summary>
    /// 解析审批答复（2026-12-10）。抽成纯函数是因为这条判据出过一次真实事故：
    /// 空回车被当成"拒绝"，两个工具在 41ms 内被判"用户拒绝"，而人根本没表态。
    /// </summary>
    internal static ApprovalAnswer ParseAnswer(string? answer)
    {
        if (answer is null) return ApprovalAnswer.Deny;          // EOF：按拒绝处理，不能挂死

        var text = answer.Trim().ToLowerInvariant();
        if (text.Length == 0) return ApprovalAnswer.Pending;     // 空回车 ≠ 拒绝

        // 数字是主路径（提示里写的就是 1/2/3），字母是肌肉记忆兼容
        return text switch
        {
            "1" or "y" or "yes" or "是" or "允许" => ApprovalAnswer.Approve,
            "2" or "a" or "all" or "本会话" => ApprovalAnswer.ApproveForSession,
            "3" or "p" or "project" or "本项目" => ApprovalAnswer.ApproveForProject,
            "5" or "prefix" or "前缀" => ApprovalAnswer.ApproveForProjectPrefix,
            _ => ApprovalAnswer.Deny,
        };
    }

    /// <summary>
    /// 闸门最终放行判据（2026-12-10）。
    ///
    /// <para>用户实测事故：输入 "2" 后已经打印「本会话内 WebSearch 不再询问」，
    /// 紧接着却显示「✗ 已拒绝」——因为 AskCore 另用一套 y/yes 判了一遍。
    /// 两个判据必须合并到 ParseAnswer，否则选项化就是假的。</para>
    /// </summary>
    internal static bool IsApproval(string? answer) =>
        ParseAnswer(answer) is ApprovalAnswer.Approve or ApprovalAnswer.ApproveForSession
            or ApprovalAnswer.ApproveForProject or ApprovalAnswer.ApproveForProjectPrefix;

    private bool ReadApprovalAnswer(ToolApprovalPrompt prompt, DateTime deadline, int timeoutSeconds, CancellationToken ct, out string? answer)
    {
        var toolName = prompt.ToolName;
        var prefix = ExtractCommandPrefix(prompt);

        while (true)
        {
            var left = deadline - DateTime.UtcNow;
            if (left <= TimeSpan.Zero) { answer = null; return false; }

            var hint = "  1) 允许一次    2) 本会话都允许这个工具    3) 本项目都允许这个工具    4) 拒绝";
            if (prefix is not null) hint += $"    5) 本项目只允许 {prefix} 开头的命令";
            AnsiConsole.MarkupLine("[grey]" + hint + "[/]");

            if (!_input.TryReadLine(left, ct, out answer)) return false;

            switch (ParseAnswer(answer))
            {
                case ApprovalAnswer.Pending:
                    continue;                                       // 空行：继续等，不算拒绝
                case ApprovalAnswer.Approve:
                    return true;

                case ApprovalAnswer.ApproveForSession:
                    _sessionAllowed.Add(toolName);
                    AnsiConsole.MarkupLine($"[grey]（本会话内 {Markup.Escape(toolName)} 不再询问）[/]");
                    return true;

                case ApprovalAnswer.ApproveForProject:
                    _projectRules.Add(new ApprovalRule { Tool = toolName });
                    SaveProjectApprovals();
                    AnsiConsole.MarkupLine($"[grey]（本项目内 {Markup.Escape(toolName)} 不再询问，已写入 .teststudio/approvals.json）[/]");
                    return true;

                case ApprovalAnswer.ApproveForProjectPrefix:
                    if (prefix is null)
                    {
                        // 非命令行（JSON 参数）：没有可用的前缀，退化成整工具放行
                        _projectRules.Add(new ApprovalRule { Tool = toolName });
                        SaveProjectApprovals();
                        AnsiConsole.MarkupLine($"[grey]（{Markup.Escape(toolName)} 不是命令行，按本项目全放行处理）[/]");
                    }
                    else
                    {
                        _projectRules.Add(new ApprovalRule { Tool = toolName, Prefix = prefix });
                        SaveProjectApprovals();
                        AnsiConsole.MarkupLine($"[grey]（本项目内 {Markup.Escape(toolName)} 只放行 {Markup.Escape(prefix)} 开头的命令）[/]");
                    }
                    return true;

                default:
                    return false;                                   // 明确拒绝或 EOF
            }
        }
    }

    /// <summary>
    /// 从命令内容里取"命令前缀"（第一个词），用于细粒度白名单。
    /// <para>只对 <see cref="ToolApprovalPrompt.IsCommand"/> 有意义；JSON 参数没有前缀。
    /// 长度限制 2..40：太短（如 <c>a</c>）不像命令，太长（整行）等于全放行。</para>
    /// </summary>
    private static string? ExtractCommandPrefix(ToolApprovalPrompt prompt)
    {
        if (!prompt.IsCommand) return null;
        var text = (prompt.Content ?? "").Trim();
        if (text.Length == 0) return null;
        var sp = text.IndexOfAny([' ', '\t', '\r', '\n']);
        var word = sp < 0 ? text : text[..sp];
        // 多命令（`a; b`）或管道（`a | b`）时第一个词会带尾部标点，去掉才是干净的前缀。
        word = word.TrimEnd(';', '&', '|', '(', ')', '{', '}');
        return word.Length is >= 2 and <= 40 ? word : null;
    }
}
